using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.Map;
using Genelife.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Genelife.UnitTests.Endpoints.Wolverine;

/// <summary>
/// P4's live-restart acceptance (<c>docs/plans/worldgen-rewrite/README.md</c> §4): an edit applied through
/// <c>POST /api/map/edits</c> survives a process restart — the restarted host, a genuinely new service
/// provider over the same SQLite snapshot and Marten schema, serves the <b>same tiles</b> and the
/// <b>same chunk revision</b>. The old world was spec-only; this is the card that makes edits persist.
/// </summary>
[Trait("Category", "Integration")]
public sealed class MapPersistenceRestartTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private static HttpClient CreateClient(TestApplicationFactory factory, string token)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static string AdminToken(TestApplicationFactory factory) =>
        factory.Services.GetRequiredService<JwtTokenService>().CreateToken("admin-1", isAdmin: true).Token;

    private static string PlayerToken(TestApplicationFactory factory) =>
        factory.Services.GetRequiredService<JwtTokenService>().CreateToken("player-1", isAdmin: false).Token;

    [Fact]
    public async Task An_edit_survives_a_process_restart_with_the_same_tiles_and_revision()
    {
        // Shared storage across the "two processes": one snapshot file, one Marten schema.
        var snapshotPath = Path.Combine(Path.GetTempPath(), $"genelife-p4-restart-{Guid.NewGuid():N}.db");
        var schemaName = "test_" + Guid.NewGuid().ToString("N");

        MapChunkBatch beforeRestart;
        string specHash;
        int chunkRevisionAfterEdit;

        // ---------------------------------------------------------------- process 1
        using (var first = TestApplicationFactory.OverStorage(snapshotPath, schemaName, cleanup: false))
        {
            var admin = CreateClient(first, AdminToken(first));
            var start = await admin.PostAsync("/api/simulation/start", null, CancellationToken);
            Assert.True(start.IsSuccessStatusCode || start.StatusCode == HttpStatusCode.BadRequest,
                $"could not start simulation: {(int)start.StatusCode} {await start.Content.ReadAsStringAsync(CancellationToken)}");

            var created = await admin.PostAsJsonAsync(
                "/api/map/create",
                new CreateMapRequest(31, 128, 128, 0, 31, null, null, true),
                CancellationToken);
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);

            var player = CreateClient(first, PlayerToken(first));
            var manifest = await player.GetFromJsonAsync<MapManifest>("/api/map/manifest", CancellationToken);
            Assert.NotNull(manifest);
            specHash = manifest!.SpecHash;

            const string chunkQuery = "/api/map/chunks?cxMin=0&cyMin=0&cxMax=0&cyMax=0";

            // Paint a 5x5 inside chunk (0,0) — the 128x128 world's min corner is -64 on both axes.
            var edit = await admin.PostAsJsonAsync(
                "/api/map/edits",
                new MapEditRequest { MinX = -20, MinY = -20, MaxX = -16, MaxY = -16, Value = "pave" },
                CancellationToken);
            Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
            var editBody = await edit.Content.ReadFromJsonAsync<MapEditResponse>(CancellationToken);
            Assert.NotNull(editBody);
            Assert.True(editBody!.Accepted);
            Assert.True(editBody.EditRevision > 0);

            beforeRestart = (await player.GetFromJsonAsync<MapChunkBatch>(chunkQuery, CancellationToken))!;
            var chunk = beforeRestart.Chunks.Single(c => c.Cx == 0 && c.Cy == 0);
            chunkRevisionAfterEdit = chunk.Revision;
            Assert.Equal(editBody.EditRevision, chunkRevisionAfterEdit);

            // Explicit save, then the host is disposed like a process going away.
            var saved = await admin.PostAsync("/api/simulation/save", null, CancellationToken);
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        }

        Assert.True(File.Exists(snapshotPath), "the save did not write the snapshot file");

        // ---------------------------------------------------------------- process 2
        using (var second = TestApplicationFactory.OverStorage(snapshotPath, schemaName, cleanup: true))
        {
            var player = CreateClient(second, PlayerToken(second));

            // The restarted host restored at startup; the spec hash is the same world, not a fresh one.
            var manifest = await player.GetFromJsonAsync<MapManifest>("/api/map/manifest", CancellationToken);
            Assert.NotNull(manifest);
            Assert.Equal(specHash, manifest!.SpecHash);

            var afterRestart = (await player.GetFromJsonAsync<MapChunkBatch>(
                "/api/map/chunks?cxMin=0&cyMin=0&cxMax=0&cyMax=0", CancellationToken))!;

            var beforeChunk = beforeRestart.Chunks.Single(c => c.Cx == 0 && c.Cy == 0);
            var afterChunk = afterRestart.Chunks.Single(c => c.Cx == 0 && c.Cy == 0);

            // The raw payloads, so the equality is visible rather than inferred.
            Console.WriteLine($"[P4 before restart] specHash={beforeRestart.SpecHash} chunk=(0,0) revision={beforeChunk.Revision} tiles={DescribeTiles(beforeRestart, beforeChunk)}");
            Console.WriteLine($"[P4 after  restart] specHash={afterRestart.SpecHash} chunk=(0,0) revision={afterChunk.Revision} tiles={DescribeTiles(afterRestart, afterChunk)}");

            Assert.Equal(specHash, afterRestart.SpecHash);
            Assert.Equal(chunkRevisionAfterEdit, afterChunk.Revision);
            Assert.Equal(beforeChunk.Revision, afterChunk.Revision);
            Assert.Equal(
                JsonSerializer.Serialize(beforeChunk.Tiles),
                JsonSerializer.Serialize(afterChunk.Tiles));

            // And the painted tile itself decodes to the painted ground after the restart.
            Assert.Equal(TileFlags.Land | TileFlags.Road, FlagsAt(afterRestart, -20, -20));
        }
    }

    private static string DescribeTiles(MapChunkBatch batch, MapChunk chunk) =>
        string.Join("; ", chunk.Tiles
            .Where(run => batch.MinY + run.Y >= -20 && batch.MinY + run.Y <= -16)
            .Select(run => $"y={batch.MinY + run.Y} x={batch.MinX + run.X}+{run.Length}:{run.Flags}"));

    private static TileFlags ParseFlags(string text) =>
        Enum.TryParse<TileFlags>(text, ignoreCase: true, out var flags) ? flags : TileFlags.None;

    private static TileFlags FlagsAt(MapChunkBatch batch, int x, int y)
    {
        foreach (var run in batch.Chunks.SelectMany(chunk => chunk.Tiles))
        {
            var worldY = batch.MinY + run.Y;
            var worldX = batch.MinX + run.X;
            if (worldY == y && x >= worldX && x < worldX + run.Length)
                return ParseFlags(run.Flags);
        }

        return TileFlags.None;
    }
}

using Genelife.Api.Models;
using Genelife.Api.Persistence;
using Genelife.Api.Services;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Genelife.UnitTests.Marten;

/// <summary>
/// Backs the persistence card's acceptance: the Marten genos write path must not
/// deadlock (40P01) when the whole-map save and the event writer upsert the same
/// genos document rows concurrently.
///
/// The first test reproduces the fault deterministically against the real table
/// (a lock cycle is resolved immediately by Postgres, so it is not timing-lucky).
/// The second proves the coordinated service path survives the same contested,
/// opposite-order write pattern.
///
/// <para>
/// <b>Why the first test takes row locks with SQL.</b> It is not a query of Marten's tables — it reads
/// nothing, writes nothing and asserts nothing about their shape. It has to hold two transactions open and
/// interleave their row locks in opposite order, which is what produces the lock cycle; the document API has
/// no way to hold two sessions' locks open against named rows, so the reproduction has to be explicit. The
/// table name below is Marten's, written out because the point is the physical lock order; it is the only
/// place outside a comment where this repository names one of Marten's tables, and it takes no data from it.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class GenosWriteConcurrencyTests : IClassFixture<TestApplicationFactory>
{
    private readonly TestApplicationFactory factory;

    public GenosWriteConcurrencyTests(TestApplicationFactory fixture)
    {
        factory = fixture;
    }

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Opposite_order_upserts_of_the_same_genos_rows_deadlock()
    {
        var store = factory.Services.GetRequiredService<IDocumentStore>();
        var table = QualifiedGenosTable(store);
        var ids = await SeedGenosesAsync(store, 2);

        var connectionString = factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")!;
        await using var connectionA = new NpgsqlConnection(connectionString);
        await using var connectionB = new NpgsqlConnection(connectionString);
        await connectionA.OpenAsync(CancellationToken);
        await connectionB.OpenAsync(CancellationToken);

        // Each transaction locks its first row, then wants the other's first row.
        await ExecuteAsync(connectionA, $"BEGIN; UPDATE {table} SET data = data WHERE id = '{ids[0]}';");
        await ExecuteAsync(connectionB, $"BEGIN; UPDATE {table} SET data = data WHERE id = '{ids[1]}';");

        var aSecond = ExecuteAsync(connectionA, $"UPDATE {table} SET data = data WHERE id = '{ids[1]}';");
        var bSecond = ExecuteAsync(connectionB, $"UPDATE {table} SET data = data WHERE id = '{ids[0]}';");

        var sqlStates = new List<string>();
        foreach (var operation in new[] { aSecond, bSecond })
        {
            try
            {
                await operation;
            }
            catch (PostgresException ex)
            {
                sqlStates.Add(ex.SqlState);
            }
        }

        Assert.Contains("40P01", sqlStates);
    }

    [Fact]
    public async Task Coordinated_writers_survive_opposite_order_upserts_of_the_same_rows()
    {
        var store = factory.Services.GetRequiredService<IDocumentStore>();
        var service = new WorldSaveService(store, writeCoordinator: new DocumentWriteCoordinator());
        var ids = await SeedGenosesAsync(store, 400);
        var documents = await LoadDocumentsAsync(store, ids);

        // Ten rounds of the whole-map save racing an opposite-order upsert of the
        // exact same rows. Without the coordinator this pattern aborts with 40P01.
        for (var round = 0; round < 10; round++)
        {
            var ascending = service.SaveBatchAsync(Batch(documents, reverse: false));
            var descending = service.SaveBatchAsync(Batch(documents, reverse: true));
            await Task.WhenAll(ascending, descending);
        }

        await using var session = store.LightweightSession();
        var count = await session.Query<GenosDocument>().CountAsync(CancellationToken);
        Assert.True(count >= ids.Count, $"expected at least {ids.Count} genoses, found {count}");
    }

    /// <summary>
    /// The genos document table. Marten exposes no public way to ask a document mapping for its table name, so
    /// the name is written out — the schema still comes from the store, so a schema override keeps working.
    /// The test needs the physical table because it drives two explicit transactions into an opposite-order
    /// lock cycle (see the class comment), not because it wants to read Marten's rows.
    /// </summary>
    private static string QualifiedGenosTable(IDocumentStore store) =>
        $"\"{store.Options.DatabaseSchemaName}\".\"mt_doc_genosdocument\"";

    private static async Task<List<Guid>> SeedGenosesAsync(IDocumentStore store, int count)
    {
        var documents = Enumerable.Range(1, count).Select(index => new GenosDocument
        {
            Id = Guid.NewGuid(),
            NetworkId = 900_000 + index,
            Name = $"concurrency-genos-{index}",
            Age = 25,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        }).ToList();

        await using var session = store.LightweightSession();
        session.Store(documents.ToArray());
        await session.SaveChangesAsync(CancellationToken);
        return documents.Select(document => document.Id).ToList();
    }

    private static async Task<IReadOnlyList<GenosDocument>> LoadDocumentsAsync(IDocumentStore store, List<Guid> ids)
    {
        await using var session = store.LightweightSession();
        return await session.Query<GenosDocument>()
            .Where(document => ids.Contains(document.Id))
            .ToListAsync(CancellationToken);
    }

    private static WorldSaveBatch Batch(IReadOnlyList<GenosDocument> documents, bool reverse) =>
        new(reverse ? documents.Reverse().ToList() : documents.ToList(), Array.Empty<CompanyDocument>());

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}

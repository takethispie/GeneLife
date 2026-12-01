using Genelife.Api.Persistence;
using Genelife.Messages.Events;
using Genelife.TestSupport;
using JasperFx;
using Marten;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Genelife.UnitTests.Marten;

/// <summary>
/// The event-store retention POLICY (t_e2564c46), exercised end to end against the dedicated test
/// database: seed events, back-date one stream past the retention window, run one sweep, and
/// assert the aged rows and emptied stream are gone while the fresh rows survive. This is the
/// "evidence it runs" for the policy - not a one-off delete.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EventStoreRetentionTests
{
    private static IDocumentStore BuildStore(string schema) =>
        DocumentStore.For(opts =>
        {
            opts.Connection(TestApplicationFactory.TestConnectionString);
            opts.DatabaseSchemaName = schema;
            opts.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            opts.DisableNpgsqlLogging = true;
        });

    private static EventStoreMaintenanceService BuildService(IDocumentStore store, EventStoreMaintenanceOptions options) =>
        new(
            store,
            TestApplicationFactory.TestConnectionString,
            Options.Create(options),
            TimeProvider.System,
            NullLogger<EventStoreMaintenanceService>.Instance);

    [Fact]
    public async Task A_sweep_deletes_events_past_the_retention_window_and_keeps_fresh_ones()
    {
        var schema = NewSchema();
        var oldStream = Guid.NewGuid();
        var freshStream = Guid.NewGuid();

        await using var store = BuildStore(schema);

        await using (var session = store.LightweightSession())
        {
            session.Events.Append(oldStream, new GenosCreated(1, "Aged", 20));
            session.Events.Append(oldStream, new GenosCreated(2, "Aged", 21));
            session.Events.Append(freshStream, new GenosCreated(3, "Fresh", 22));
            await session.SaveChangesAsync();
        }

        // Back-date the aged stream - both its header and its events - past the window.
        await using (var connection = await OpenAsync())
        {
            await BackdateAsync(connection, schema, "mt_streams", "id", oldStream);
            await BackdateAsync(connection, schema, "mt_events", "stream_id", oldStream);
        }

        var options = new EventStoreMaintenanceOptions { RetentionDays = 7, DeleteBatchSize = 500 };
        var service = BuildService(store, options);

        await service.SweepOnceAsync();

        Assert.Equal(2, service.LastSweepDeletedEvents);
        Assert.Equal(1, service.LastSweepDeletedStreams);

        await using var verify = await OpenAsync();
        Assert.Equal(1L, await ScalarAsync(verify, $"SELECT count(*) FROM \"{schema}\".\"mt_events\""));
        Assert.Equal(1L, await ScalarAsync(verify, $"SELECT count(*) FROM \"{schema}\".\"mt_streams\""));

        await using (var survivor = verify.CreateCommand())
        {
            survivor.CommandText = $"SELECT stream_id FROM \"{schema}\".\"mt_events\"";
            Assert.Equal(freshStream, (Guid)(await survivor.ExecuteScalarAsync())!);
        }

        await DropSchemaAsync(schema);
    }

    [Fact]
    public async Task A_sweep_keeps_a_store_whose_events_are_inside_the_window()
    {
        var schema = NewSchema();

        await using var store = BuildStore(schema);

        await using (var session = store.LightweightSession())
        {
            session.Events.Append(Guid.NewGuid(), new GenosCreated(4, "Fresh", 23));
            await session.SaveChangesAsync();
        }

        var service = BuildService(store, new EventStoreMaintenanceOptions { RetentionDays = 7 });

        await service.SweepOnceAsync();

        Assert.Equal(0, service.LastSweepDeletedEvents);
        Assert.Equal(0, service.LastSweepDeletedStreams);

        await using var verify = await OpenAsync();
        Assert.Equal(1L, await ScalarAsync(verify, $"SELECT count(*) FROM \"{schema}\".\"mt_events\""));

        await DropSchemaAsync(schema);
    }

    private static string NewSchema() => "retention_" + Guid.NewGuid().ToString("N");

    private static async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(TestApplicationFactory.TestConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task BackdateAsync(
        NpgsqlConnection connection, string schema, string table, string keyColumn, Guid streamId)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE "{schema}"."{table}"
            SET timestamp = now() - interval '30 days'
            WHERE {keyColumn} = @stream
            """;
        command.Parameters.AddWithValue("stream", streamId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task DropSchemaAsync(string schema)
    {
        try
        {
            await using var connection = await OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await command.ExecuteNonQueryAsync();
        }
        catch
        {
            // Best effort cleanup.
        }
    }
}

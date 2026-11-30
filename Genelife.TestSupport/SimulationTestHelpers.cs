using System.Net;
using System.Net.Http.Json;

namespace Genelife.TestSupport;

/// <summary>
/// Shared helpers for bringing an API-hosted world to a runnable state.
/// </summary>
public static class SimulationTestHelpers
{
    /// <summary>
    /// Ensures the simulation is running with a non-empty world.
    /// <para>
    /// <c>POST /api/simulation/start</c> refuses a population-less world with
    /// <c>409 Conflict { code = "no_population" }</c> (t_7a75bd2a), because starting
    /// only builds a map and would leave <c>isRunning=true</c> with zero genoses. When
    /// that happens this helper creates a populated world via <c>POST /api/map/create</c>
    /// so the caller gets a running world with people in it — the reason they called
    /// start in the first place. A world that is already running (400) is accepted.
    /// </para>
    /// </summary>
    public static async Task EnsureSimulationRunningAsync(
        HttpClient client,
        CancellationToken cancellationToken = default)
    {
        var response = await client.PostAsync("/api/simulation/start", null, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var create = await client.PostAsJsonAsync(
                "/api/map/create",
                new
                {
                    // Match the engine's scaffold world (MapOptions.Scaffold, 256x256,
                    // seed 1) that POST /start used to build, so a created world has the
                    // same zoning — e.g. a "Central" lot for a company headquarters.
                    seed = 1,
                    width = 256,
                    height = 256,
                    population = 64,
                    populationSeed = 1,
                    adults = (int?)null,
                    children = (int?)null,
                    confirm = true
                },
                cancellationToken);

            if (!create.IsSuccessStatusCode)
            {
                var body = await create.Content.ReadAsStringAsync(cancellationToken);
                throw new InvalidOperationException(
                    $"Could not create a populated world: {(int)create.StatusCode} {body}");
            }

            return;
        }

        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.BadRequest)
        {
            throw new InvalidOperationException(
                $"Could not start simulation: {(int)response.StatusCode}");
        }
    }
}

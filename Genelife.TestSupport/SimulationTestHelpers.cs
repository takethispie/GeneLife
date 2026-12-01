using System.Net;

namespace Genelife.TestSupport;

/// <summary>
/// Shared helpers for bringing an API-hosted world to a runnable state.
/// </summary>
public static class SimulationTestHelpers
{
    /// <summary>
    /// Ensures the simulation is running with a non-empty world.
    /// <para>
    /// <c>POST /api/simulation/start</c> creates the world's content — the map AND its
    /// population (t_2f5f2dff) — so starting a fresh store is enough to get a running
    /// world with people in it. It used to refuse a population-less world with
    /// <c>409 Conflict { code = "no_population" }</c> (t_7a75bd2a); that refusal is gone
    /// and this helper no longer has to create a world itself. A world that is already
    /// running (400) is accepted.
    /// </para>
    /// </summary>
    public static async Task EnsureSimulationRunningAsync(
        HttpClient client,
        CancellationToken cancellationToken = default)
    {
        var response = await client.PostAsync("/api/simulation/start", null, cancellationToken);

        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.BadRequest)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException(
                $"Could not start simulation: {(int)response.StatusCode} {body}");
        }
    }
}

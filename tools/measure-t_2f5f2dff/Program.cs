using System.Diagnostics;
using Genelife.Api.Repositories;
using Genelife.Api.Services;
using Genelife.Map;

// Probe for card t_2f5f2dff.
//
// Question: POST /api/simulation/start now CREATES the world's population. On a fresh
// store the engine's configured world is MapOptions.Scaffold (256x256). The GDD (3.3)
// says that map is already too small for the intended population (5000 genoses => ~411
// buildings against ~400 lots), so a scaffold world populated with the default may have
// no free "Central" lot left for a company headquarters.
//
// This measures, for the scaffold and for the product's default extent (MapOptions.Default,
// 32000x32000):
//   generation ms, living genoses, and whether a company HQ can still be placed.
//
//   dotnet run -c Release --project tools/measure-t_2f5f2dff

static (bool Ok, string Message) TryCompany(SimulationEngine engine, string name)
{
    try
    {
        var repository = new CompanyRepository(
            engine.World!,
            engine.EmploymentIndex!,
            engine.NetworkIds,
            engine.Economy,
            map: engine.MapContext);
        var id = repository.Add(name);
        return (true, $"placed (networkId {id.Value})");
    }
    catch (Exception ex)
    {
        return (false, ex.Message);
    }
}

Console.WriteLine("=== t_2f5f2dff — does a created world have room for its people AND its HQ? ===");
Console.WriteLine();

foreach (var population in new[] { 0, 64, 500, 2000, 5000 })
{
    using var engine = new SimulationEngine { MapOptions = MapOptions.Scaffold, RandomSeed = 1 };
    engine.Initialize();
    if (population > 0)
        engine.GeneratePopulation(population, 1);

    var (ok, message) = TryCompany(engine, $"Scaffold{population}");
    Console.WriteLine(
        $"scaffold 256x256  population={population,5:N0}  living={engine.Economy!.Life.Index.TotalLiving,5:N0}  " +
        $"company HQ: {(ok ? "OK" : "FAILED")} — {message}");
}

Console.WriteLine();

foreach (var population in new[] { 5000 })
{
    using var engine = new SimulationEngine { MapOptions = MapOptions.Default, RandomSeed = 1 };

    var mapStart = Stopwatch.GetTimestamp();
    engine.Initialize();
    var mapMs = Stopwatch.GetElapsedTime(mapStart).TotalMilliseconds;

    var popStart = Stopwatch.GetTimestamp();
    engine.GeneratePopulation(population, 1);
    var popMs = Stopwatch.GetElapsedTime(popStart).TotalMilliseconds;

    var (ok, message) = TryCompany(engine, $"Default{population}");
    Console.WriteLine(
        $"default 32000x32000 population={population,5:N0}  living={engine.Economy!.Life.Index.TotalLiving,5:N0}  " +
        $"map={mapMs,9:N0} ms  population={popMs,9:N0} ms  tick={engine.CurrentTick}");
    Console.WriteLine($"  company HQ: {(ok ? "OK" : "FAILED")} — {message}");
}

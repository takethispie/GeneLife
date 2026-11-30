using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

// Probe for card t_2b3900e0.
//
// Question: the populated-world integration test crammed 5000 genoses into 256x256
// (a ~15,600x-real density) and then ticked it, producing 12,529-28,471ms overruns
// against a 50ms budget. The PO ruling keeps the 256x256 geometry and lowers the
// population to 500. Before trusting that, MEASURE world-creation time, memory and the
// tick distribution for both the pathological 5000 and the accepted 500, rather than
// assuming.
//
//   dotnet run -c Release --project tools/measure-t_2b3900e0 -- <width> <height> <population> <tickSeconds>
//
// The SimulationLoop logs `[metrics]` (p50/p95/p99/max tick ms) and `overran budget`
// warnings to the console; capture stdout to read them.

static long Ws()
{
    var p = Process.GetCurrentProcess();
    p.Refresh();
    return p.WorkingSet64;
}

static string Mb(long b) => $"{b / 1024.0 / 1024.0:F0} MB";

var width = args.Length > 0 ? int.Parse(args[0]) : 256;
var height = args.Length > 1 ? int.Parse(args[1]) : 256;
var population = args.Length > 2 ? int.Parse(args[2]) : 500;
var tickSeconds = args.Length > 3 ? int.Parse(args[3]) : 30;

var factory = new TestApplicationFactory();
var tokenService = factory.Services.GetRequiredService<JwtTokenService>();

var admin = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
admin.Timeout = TimeSpan.FromMinutes(30);
admin.DefaultRequestHeaders.Authorization =
    new AuthenticationHeaderValue("Bearer", tokenService.CreateToken("admin-1", isAdmin: true).Token);

await admin.PostAsync("/api/simulation/start", null);
Console.WriteLine($"baseline working set: {Mb(Ws())}");
Console.WriteLine($"=== {width}x{height}, population {population} ===");

var before = Ws();
var sw = Stopwatch.StartNew();
var created = await admin.PostAsJsonAsync(
    "/api/map/create",
    new CreateMapRequest(61, width, height, population, 61, null, null, true));
sw.Stop();
var after = Ws();
Console.WriteLine(
    $"[create] POST /api/map/create -> {(int)created.StatusCode} in {sw.ElapsedMilliseconds} ms; " +
    $"working set {Mb(before)} -> {Mb(after)} (delta {Mb(after - before)})");
Console.WriteLine($"         body: {await created.Content.ReadAsStringAsync()}");

Console.WriteLine($"[tick] running the real-time loop for {tickSeconds}s ...");
await Task.Delay(TimeSpan.FromSeconds(tickSeconds));

var data = await admin.GetFromJsonAsync<WorldDataStatus>("/api/data");
Console.WriteLine(
    $"[tick] after {tickSeconds}s: working set {Mb(Ws())}, genoses served {data?.Genoses.Count}, running {data?.IsRunning}");
Console.WriteLine("DONE");

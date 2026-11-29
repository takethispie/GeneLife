using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

static long Ws()
{
    var p = Process.GetCurrentProcess();
    p.Refresh();
    return p.WorkingSet64;
}

static string Mb(long b) => $"{b / 1024.0 / 1024.0:F0} MB";

var factory = new TestApplicationFactory();
var tokenService = factory.Services.GetRequiredService<JwtTokenService>();

HttpClient Client(string token)
{
    var c = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    c.Timeout = TimeSpan.FromMinutes(15);
    c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    return c;
}

var admin = Client(tokenService.CreateToken("admin-1", isAdmin: true).Token);
var player = Client(tokenService.CreateToken("player-1", isAdmin: false).Token);

await admin.PostAsync("/api/simulation/start", null);

Console.WriteLine($"baseline working set: {Mb(Ws())}");

// ---- 32000x32000 world (the card's measured extent) ----
var sw = Stopwatch.StartNew();
var created = await admin.PostAsJsonAsync(
    "/api/map/create",
    new CreateMapRequest(99, 32000, 32000, 0, 99, null, null, true));
sw.Stop();
Console.WriteLine($"[32000] POST /api/map/create -> {(int)created.StatusCode} in {sw.ElapsedMilliseconds} ms; working set {Mb(Ws())}");
Console.WriteLine($"        body: {await created.Content.ReadAsStringAsync()}");

var before = Ws();
sw.Restart();
var resp = await player.GetAsync("/api/map/snapshot");
sw.Stop();
var after = Ws();
var body = await resp.Content.ReadAsStringAsync();
Console.WriteLine($"[32000] GET /api/map/snapshot -> {(int)resp.StatusCode} in {sw.ElapsedMilliseconds} ms; body {body.Length} bytes");
Console.WriteLine($"        working set {Mb(before)} -> {Mb(after)} (delta {Mb(after - before)})");
Console.WriteLine($"        body: {body}");

// ---- 256x256 control: the whole-map path still materialises below the budget ----
var sw2 = Stopwatch.StartNew();
var created256 = await admin.PostAsJsonAsync(
    "/api/map/create",
    new CreateMapRequest(7, 256, 256, 0, 7, null, null, true));
sw2.Stop();
Console.WriteLine($"[256]   POST /api/map/create -> {(int)created256.StatusCode} in {sw2.ElapsedMilliseconds} ms");

var before256 = Ws();
sw2.Restart();
var resp256 = await player.GetAsync("/api/map/snapshot");
sw2.Stop();
var after256 = Ws();
var body256 = await resp256.Content.ReadAsStringAsync();
Console.WriteLine($"[256]   GET /api/map/snapshot -> {(int)resp256.StatusCode} in {sw2.ElapsedMilliseconds} ms; body {body256.Length} bytes");
Console.WriteLine($"        working set {Mb(before256)} -> {Mb(after256)} (delta {Mb(after256 - before256)})");

Console.WriteLine("DONE");

using System.Text.Json;
using Genelife.Api.Services;

// ─────────────────────────────────────────────────────────────────────────────
// Evidence helper for card t_41e218e0 (client renders the sim's land-use palette).
//
// Writes the EXACT camelCase JSON the world manifest serves under `palette` — the payload
// `SimulationEngine.BuildMapManifest()` attaches, built from `LandUsePalette.All` — so a headless
// client run (`--export-city --palette-file=<path>`) can photograph the GENERATOR's colours with no
// server running. The bytes are the sim's; the file is only how they reach the client on a machine
// where the API is not up.
//
//   dotnet run --project tools/dump-palette -- out/palette.json
// ─────────────────────────────────────────────────────────────────────────────

var path = args.Length > 0 ? args[0] : "palette.json";
var dir = Path.GetDirectoryName(Path.GetFullPath(path));
if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

var json = JsonSerializer.Serialize(
    MapPaletteSnapshot.Instance,
    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });

File.WriteAllText(path, json);

Console.WriteLine($"palette v{MapPaletteSnapshot.Instance.Version}: " +
                  $"{MapPaletteSnapshot.Instance.FillCount} fills across " +
                  $"{MapPaletteSnapshot.Instance.Fills.Select(f => f.Family).Distinct().Count()} families");
Console.WriteLine($"written: {Path.GetFullPath(path)} ({json.Length} bytes)");

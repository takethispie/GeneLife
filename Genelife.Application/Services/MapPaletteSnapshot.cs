using Genelife.Api.DTOs;
using Genelife.Map.Generation.Palette;

namespace Genelife.Api.Services;

/// <summary>
/// Builds the wire <see cref="MapPalette"/> the world manifest publishes from the generator's OWN
/// land-use palette (<see cref="LandUsePalette"/>), so a client's colours come from the generator
/// and not from a second, client-side table.
///
/// <para>The palette is a property of the generator <b>version</b>, not of a seed — every world the
/// same generator produces is coloured with the same fills — so the snapshot is built exactly once
/// and shared by every <see cref="SimulationEngine.BuildMapManifest"/> response. <see cref="Version"/>
/// is bumped by hand whenever a fill's colour or the family set changes, so a client can tell two
/// palettes apart without hashing the 49 fills. There is no colour cap (PO ruling 2026-11-30): the
/// table grows by appending, and this snapshot follows it automatically.</para>
/// </summary>
public static class MapPaletteSnapshot
{
    /// <summary>
    /// Version of the published palette table. Bump when a fill colour or the family set changes;
    /// the value rides <see cref="MapPalette.Version"/> and is the client's palette-identity key.
    /// </summary>
    public const int Version = 1;

    /// <summary>The one snapshot, built from <see cref="LandUsePalette.All"/> at type load.</summary>
    public static readonly MapPalette Instance = Build();

    private static MapPalette Build()
    {
        var all = LandUsePalette.All;
        var fills = new List<MapPaletteFill>(all.Count);

        for (var i = 0; i < all.Count; i++)
        {
            var f = all[i];
            fills.Add(new MapPaletteFill
            {
                Index = i,
                Family = f.Family.ToString(),
                Variant = f.Variant,
                Name = f.Name,
                Hex = f.Hex,
                Rgb = f.Rgb
            });
        }

        return new MapPalette
        {
            Version = Version,
            FillCount = fills.Count,
            Fills = fills
        };
    }
}

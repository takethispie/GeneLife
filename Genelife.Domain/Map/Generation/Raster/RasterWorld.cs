using Genelife.Map.Generation.Terrain;

namespace Genelife.Map.Generation.Raster;

/// <summary>Every field a rasterised tile carries, read as one record.</summary>
public readonly record struct RasterTile(
    RasterWater Water,
    int RiverId,
    byte Biome,
    short ElevationDm,
    byte Moisture,
    byte Slope,
    byte LandUse,
    byte Material,
    byte Variant);

/// <summary>
/// The rasteriser and dressing output over one tile region: every tile carries
/// its water class and river id, biome, elevation, moisture, slope, land-use
/// class, material and shade variant. The raw (pre-cleanup) water mask is kept
/// alongside the smoothed one so the invariant checks can show what smoothing
/// changed.
/// </summary>
public sealed class RasterWorld
{
    public RasterWorld(MapBounds bounds)
    {
        Bounds = bounds;
        Water = new byte[bounds.Area];
        RiverId = new int[bounds.Area];
        RawWater = new byte[bounds.Area];
        RawRiverId = new int[bounds.Area];
        Biome = new byte[bounds.Area];
        ElevationDm = new short[bounds.Area];
        Moisture = new byte[bounds.Area];
        Slope = new byte[bounds.Area];
        LandUse = new byte[bounds.Area];
        Material = new byte[bounds.Area];
        Variant = new byte[bounds.Area];
    }

    public MapBounds Bounds { get; }

    public byte[] Water { get; }
    public int[] RiverId { get; }
    public byte[] RawWater { get; }
    public int[] RawRiverId { get; }
    public byte[] Biome { get; }
    public short[] ElevationDm { get; }
    public byte[] Moisture { get; }
    public byte[] Slope { get; }
    public byte[] LandUse { get; }
    public byte[] Material { get; }
    public byte[] Variant { get; }

    public int Index(int x, int y) => (y - Bounds.MinY) * Bounds.Width + (x - Bounds.MinX);

    public bool Contains(int x, int y) => Bounds.Contains(new TileCoord(x, y));

    public RasterTile TileAt(int x, int y)
    {
        var index = Index(x, y);
        return new RasterTile(
            (RasterWater)Water[index],
            RiverId[index],
            Biome[index],
            ElevationDm[index],
            Moisture[index],
            Slope[index],
            LandUse[index],
            Material[index],
            Variant[index]);
    }

    /// <summary>The composite the client contract serves: water beats land.</summary>
    public TileFlags FlagsAt(int x, int y)
    {
        var index = Index(x, y);
        return Water[index] != (byte)RasterWater.Dry ? TileFlags.Water : TileFlags.Land;
    }

    /// <summary>Number of wet tiles in the smoothed mask.</summary>
    public int WetTileCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < Water.Length; i++)
            {
                if (Water[i] != (byte)RasterWater.Dry)
                    count++;
            }

            return count;
        }
    }

    /// <summary>Number of wet tiles in the raw mask, before the raster cleanup.</summary>
    public int RawWetTileCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < RawWater.Length; i++)
            {
                if (RawWater[i] != (byte)RasterWater.Dry)
                    count++;
            }

            return count;
        }
    }
}

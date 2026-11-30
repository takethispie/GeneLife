namespace Genelife.Map.Generation.Raster;

/// <summary>The water vocabulary of a rasterised tile.</summary>
public enum RasterWater : byte
{
    Dry = 0,
    River = 1,
    Lake = 2,
    Marsh = 3
}

/// <summary>
/// A dense water mask over one tile region. It is the intermediate the two
/// smoothing stages work on: the rasteriser stamps the raw bands, the cleanup
/// reads them, and the invariant validators measure the result.
/// </summary>
public sealed class RasterMask
{
    public RasterMask(MapBounds bounds)
    {
        Bounds = bounds;
        Water = new byte[bounds.Area];
        RiverId = new int[bounds.Area];
    }

    public MapBounds Bounds { get; }

    /// <summary>One <see cref="RasterWater"/> value per tile.</summary>
    public byte[] Water { get; }

    /// <summary>1-based river id per tile; 0 when dry or a lake.</summary>
    public int[] RiverId { get; }

    public int Index(int x, int y) => (y - Bounds.MinY) * Bounds.Width + (x - Bounds.MinX);

    public bool Contains(int x, int y) => Bounds.Contains(new TileCoord(x, y));

    public byte WaterAt(int x, int y) => Contains(x, y) ? Water[Index(x, y)] : (byte)RasterWater.Dry;

    public int RiverIdAt(int x, int y) => Contains(x, y) ? RiverId[Index(x, y)] : 0;

    public bool IsWater(int x, int y) => WaterAt(x, y) != (byte)RasterWater.Dry;

    public void Set(int x, int y, RasterWater water, int riverId = 0)
    {
        if (!Contains(x, y))
            return;
        var index = Index(x, y);
        Water[index] = (byte)water;
        RiverId[index] = riverId;
    }

    /// <summary>Number of wet 4-connected neighbours.</summary>
    public int WetNeighbours4(int x, int y)
    {
        var count = 0;
        if (IsWater(x - 1, y)) count++;
        if (IsWater(x + 1, y)) count++;
        if (IsWater(x, y - 1)) count++;
        if (IsWater(x, y + 1)) count++;
        return count;
    }

    /// <summary>Number of wet 8-connected neighbours.</summary>
    public int WetNeighbours8(int x, int y)
    {
        var count = 0;
        for (var dy = -1; dy <= 1; dy++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0)
                    continue;
                if (IsWater(x + dx, y + dy))
                    count++;
            }
        }

        return count;
    }

    /// <summary>
    /// The most common water kind among the wet 8-neighbours; used when a
    /// cleanup fills a notch so the filled tile inherits the bank it joins.
    /// </summary>
    public RasterWater MajorityWater(int x, int y, out int riverId)
    {
        var counts = new int[4];
        var ids = new int[4];
        for (var dy = -1; dy <= 1; dy++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0)
                    continue;
                if (!IsWater(x + dx, y + dy))
                    continue;
                var index = Index(x + dx, y + dy);
                var kind = Water[index];
                counts[kind]++;
                if (ids[kind] == 0)
                    ids[kind] = RiverId[index];
            }
        }

        var best = 0;
        for (var kind = 1; kind < counts.Length; kind++)
        {
            if (counts[kind] > counts[best])
                best = kind;
        }

        riverId = ids[best];
        return (RasterWater)best;
    }

    /// <summary>True when this tile is the only land tile in at least one 2×2 block.</summary>
    public bool IsLandSoleIn2x2(int x, int y)
    {
        for (var oy = -1; oy <= 0; oy++)
        {
            for (var ox = -1; ox <= 0; ox++)
            {
                var land = 0;
                var wet = 0;
                for (var by = 0; by < 2; by++)
                {
                    for (var bx = 0; bx < 2; bx++)
                    {
                        if (IsWater(x + ox + bx, y + oy + by))
                            wet++;
                        else
                            land++;
                    }
                }

                if (land == 1 && wet == 3)
                    return true;
            }
        }

        return false;
    }

    /// <summary>True when this tile is the only water tile in at least one 2×2 block.</summary>
    public bool IsWaterSoleIn2x2(int x, int y)
    {
        for (var oy = -1; oy <= 0; oy++)
        {
            for (var ox = -1; ox <= 0; ox++)
            {
                var land = 0;
                var wet = 0;
                for (var by = 0; by < 2; by++)
                {
                    for (var bx = 0; bx < 2; bx++)
                    {
                        if (IsWater(x + ox + bx, y + oy + by))
                            wet++;
                        else
                            land++;
                    }
                }

                if (wet == 1 && land == 3)
                    return true;
            }
        }

        return false;
    }
}

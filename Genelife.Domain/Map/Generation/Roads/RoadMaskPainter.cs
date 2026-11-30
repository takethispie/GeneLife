namespace Genelife.Map.Generation.Roads;

/// <summary>
/// A small band/rectangle painter for a <see cref="RoadMask"/>. It exists so a mask can be built by
/// hand for the validator's deliberate-violation tests and the measurement harness — the study's
/// itself is a throwaway Python rasteriser prototype (§ method note), and this is the C# equivalent.
/// It is <b>not</b> the production projection: that is <see cref="RoadNetworkModel.ClassAt"/>, which
/// the chunk pass and <see cref="RoadNetworkModel.Render"/> share.
/// </summary>
public static class RoadMaskPainter
{
    /// <summary>Paints a band, keeping the higher class where bands overlap (band union, §2.1).</summary>
    public static void FillBand(RoadMask mask, RoadBand band)
    {
        for (var y = band.MinY; y <= band.MaxY; y++)
        {
            for (var x = band.MinX; x <= band.MaxX; x++)
            {
                if (mask.Bounds.Contains(new TileCoord(x, y)))
                    SetMax(mask, x, y, band.Class);
            }
        }
    }

    /// <summary>Paints every band in order.</summary>
    public static void FillBands(RoadMask mask, IEnumerable<RoadBand> bands)
    {
        foreach (var band in bands)
            FillBand(mask, band);
    }

    /// <summary>Sets a rectangle to one class.</summary>
    public static void FillRect(RoadMask mask, int minX, int minY, int maxX, int maxY, RoadClass roadClass)
    {
        for (var y = minY; y <= maxY; y++)
        {
            for (var x = minX; x <= maxX; x++)
            {
                if (mask.Bounds.Contains(new TileCoord(x, y)))
                    mask[x, y] = (byte)((int)roadClass + 1);
            }
        }
    }

    /// <summary>Carves a rectangle back to non-road — how a median is painted (non-road) in §5.</summary>
    public static void ClearRect(RoadMask mask, int minX, int minY, int maxX, int maxY)
    {
        for (var y = minY; y <= maxY; y++)
        {
            for (var x = minX; x <= maxX; x++)
            {
                if (mask.Bounds.Contains(new TileCoord(x, y)))
                    mask[x, y] = 0;
            }
        }
    }

    private static void SetMax(RoadMask mask, int x, int y, RoadClass roadClass)
    {
        var value = (byte)((int)roadClass + 1);
        if (value > mask[x, y])
            mask[x, y] = value;
    }
}

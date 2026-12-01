namespace Genelife.Map.Generation.Palette;

/// <summary>
/// One land-use fill: a single sRGB colour, its family, and its position in that family's
/// ladder. This is the atom of the map — <b>one tile = one colour</b> (PO ruling 2026-11-30,
/// <c>06-colored-tile-style/README.md</c> §3).
///
/// <para>
/// Colour is specified in sRGB hex (the shipped form, §8.5 "keep one source of truth … hex
/// only") and the perceptual coordinates (L*, a*, b* in CIELAB D65) are derived from it, so
/// there is exactly one authored value per fill. The derived coordinates exist so that every
/// separation claim (<c>06</c> §4.5, §8.2, §9.1) can be <i>measured</i> rather than asserted.
/// </para>
/// </summary>
public readonly record struct PaletteFill(
    PaletteFamily Family,
    byte Variant,
    string Name,
    string Hex,
    byte R,
    byte G,
    byte B,
    double L,
    double A,
    double BStar)
{
    /// <summary>The fill's colour as a packed <c>0xRRGGBB</c> integer (the form a renderer uploads).</summary>
    public int Rgb => (R << 16) | (G << 8) | B;

    /// <summary>
    /// WCAG relative luminance — the greyscale channel. §8.2 and §9.1 measure separation in
    /// this space, because lightness survives every form of colour-vision deficiency and
    /// desaturation, which hue does not.
    /// </summary>
    public double RelativeLuminance => RelativeLuminanceOf(R, G, B);

    public override string ToString() => $"{Name} {Hex}";

    // ── colour science ──────────────────────────────────────────────────────

    /// <summary>sRGB (0..255) → CIELAB D65. The matrix and the f() knee are the CIE standard, not a tuning.</summary>
    public static (double L, double A, double B) ToLab(byte r, byte g, byte b)
    {
        var rl = SrgbToLinear(r);
        var gl = SrgbToLinear(g);
        var bl = SrgbToLinear(b);

        var x = rl * 0.4124564 + gl * 0.3575761 + bl * 0.1804375;
        var y = rl * 0.2126729 + gl * 0.7151522 + bl * 0.0721750;
        var z = rl * 0.0193339 + gl * 0.1191920 + bl * 0.9503041;

        var fx = F(x / 0.95047);
        var fy = F(y / 1.00000);
        var fz = F(z / 1.08883);

        return (116.0 * fy - 16.0, 500.0 * (fx - fy), 200.0 * (fy - fz));
    }

    /// <summary>WCAG relative luminance of an sRGB triple.</summary>
    public static double RelativeLuminanceOf(byte r, byte g, byte b) =>
        0.2126 * SrgbToLinear(r) + 0.7152 * SrgbToLinear(g) + 0.0722 * SrgbToLinear(b);

    /// <summary>sRGB channel → linear-light channel (the sRGB transfer function).</summary>
    public static double SrgbToLinear(byte channel)
    {
        var c = channel / 255.0;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    private static double F(double t) =>
        t > 0.008856 ? Math.Cbrt(t) : 7.787 * t + 16.0 / 116.0;
}

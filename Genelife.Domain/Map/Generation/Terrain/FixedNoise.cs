namespace Genelife.Map.Generation.Terrain;

/// <summary>
/// The terrain model's noise, in 16.16 fixed point over an integer hash lattice.
///
/// <para>
/// <c>docs/research/world-generation/04-minecraft-style-pipeline/README.md</c> §6.2
/// asks for the coarse value path to be integer-only: "Tier G fields are computed in
/// 32-bit fixed point (16.16) with an integer hash lattice and integer interpolation.
/// No <c>double</c> anywhere in the value path." This is that primitive. Every
/// operation is integer arithmetic over <see cref="SplitMix64"/>-mixed lattice
/// corners, so a field is bit-identical across processes, runtimes and CPU
/// architectures — the property the pass framework's determinism harness assumes.
/// </para>
///
/// <para>
/// One unit of the fixed point (1.0) is <see cref="One"/> = 65536. Coordinates are
/// also fixed point: a sample at <c>tile = 1000</c> on a field of wavelength
/// <c>12000</c> tiles is <c>ToNormalized(1000, 12000)</c>, so one lattice cell is one
/// base wavelength and octaves simply double the coordinate.
/// </para>
/// </summary>
internal static class FixedNoise
{
    /// <summary>1.0 in 16.16 fixed point.</summary>
    public const int One = 1 << 16;

    /// <summary>A uniform 16-bit lattice value in <c>[0, 65536)</c> for a cell.</summary>
    public static int Hash(ulong seed, uint channel, int x, int y)
    {
        var h = seed;
        h = SplitMix64.Mix(unchecked(h + 0x9E3779B97F4A7C15UL * channel));
        h = SplitMix64.Mix(unchecked(h + 0x9E3779B97F4A7C15UL * (uint)x));
        h = SplitMix64.Mix(unchecked(h + 0x9E3779B97F4A7C15UL * (uint)y));
        return (int)(h >> 48);
    }

    /// <summary>The fixed-point coordinate of a sample: <c>coordinate / wavelength</c> in 16.16.</summary>
    public static int ToNormalized(int coordinate, int wavelength) =>
        wavelength <= 0 ? 0 : (int)((long)coordinate * One / wavelength);

    /// <summary>One octave of value noise (bilinear over a smoothstepped integer lattice), 0..1.</summary>
    public static int Value(ulong seed, uint channel, int px, int py)
    {
        var ix = px >> 16;
        var fx = px & 0xFFFF;
        var iy = py >> 16;
        var fy = py & 0xFFFF;

        var sx = Smoothstep(fx);
        var sy = Smoothstep(fy);

        var v00 = Hash(seed, channel, ix, iy);
        var v10 = Hash(seed, channel, ix + 1, iy);
        var v01 = Hash(seed, channel, ix, iy + 1);
        var v11 = Hash(seed, channel, ix + 1, iy + 1);

        return Lerp(Lerp(v00, v10, sx), Lerp(v01, v11, sx), sy);
    }

    /// <summary>fBm over <see cref="Value"/> with gain 0.5 and lacunarity 2, normalised to 0..1.</summary>
    public static int Fbm(ulong seed, uint channel, int px, int py, int octaves)
    {
        long sum = 0;
        long amplitude = One;
        long norm = 0;
        var x = px;
        var y = py;

        for (var o = 0; o < octaves; o++)
        {
            sum += amplitude * Value(seed, channel + (uint)(o * 7919), x, y);
            norm += amplitude;
            amplitude >>= 1;
            x <<= 1;
            y <<= 1;
        }

        return (int)(sum / norm);
    }

    /// <summary>
    /// Ridged fBm: each octave is <c>1 − |2·v − 1|</c> so crests are sharp and valleys
    /// flat-floored, normalised to 0..1. This is the mountain field of §4.
    /// </summary>
    public static int Ridged(ulong seed, uint channel, int px, int py, int octaves)
    {
        long sum = 0;
        long amplitude = One;
        long norm = 0;
        var x = px;
        var y = py;

        for (var o = 0; o < octaves; o++)
        {
            var v = Value(seed, channel + (uint)(o * 7919), x, y);
            var ridge = One - Math.Abs(2 * v - One);
            sum += amplitude * ridge;
            norm += amplitude;
            amplitude >>= 1;
            x <<= 1;
            y <<= 1;
        }

        return (int)(sum / norm);
    }

    /// <summary>Hermite smoothstep on <c>[0, One]</c>.</summary>
    public static int Smoothstep(int t)
    {
        t = Math.Clamp(t, 0, One);
        var squared = (long)t * t >> 16;
        return (int)(squared * (3L * One - 2L * t) >> 16);
    }

    /// <summary>Linear interpolation, <c>t</c> in <c>[0, One]</c>.</summary>
    public static int Lerp(int a, int b, int t) => a + (int)(((long)(b - a) * t) >> 16);

    /// <summary>Maps <paramref name="v"/> from <c>[lo, hi]</c> into <c>[0, One]</c>, clamped, then smoothsteps it.</summary>
    public static int RampSmooth(int lo, int hi, int v)
    {
        if (hi <= lo)
            return v >= hi ? One : 0;

        var t = (int)Math.Clamp(((long)(v - lo) << 16) / (hi - lo), 0, One);
        return Smoothstep(t);
    }

    /// <summary>The quadratic redistribution that flattens valley floors (§4): <c>t²</c>, 0..1.</summary>
    public static int Flatten(int t)
    {
        t = Math.Clamp(t, 0, One);
        return (int)((long)t * t >> 16);
    }

    /// <summary>Multiplies two 16.16 values.</summary>
    public static int Mul(int a, int b) => (int)((long)a * b >> 16);
}

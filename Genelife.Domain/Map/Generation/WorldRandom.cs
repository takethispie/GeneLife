namespace Genelife.Map.Generation;

/// <summary>
/// The generator's only random number source.
///
/// <para>
/// <b>Why not <c>System.Random</c>:</b> Microsoft documents that its seeded
/// sequence is not guaranteed to stay the same across .NET versions, so a world
/// seed could stop reproducing its world after a runtime upgrade — the exact
/// failure this pipeline cannot absorb, because by then every cached chunk and
/// every player's map is derived from the old sequence. <c>string.GetHashCode</c>
/// is randomised per process and <c>Guid.NewGuid</c>/<c>object.GetHashCode</c>
/// are equally unusable. All of them are banned in the generator by review, not by a
/// test: the source-scanning guard that used to grep this folder was deleted under the
/// no-test-scans-source ruling.
/// </para>
///
/// <para>
/// <b>What is here instead</b> (see
/// <c>docs/archive/world-generation/05-csharp-libraries/README.md</c> §3):
/// SplitMix64 to expand one world seed into independent per-subsystem streams,
/// xoshiro256** for the hot stream, and a positional hash for per-tile draws.
/// Every algorithm is integer-only, so it is bit-identical across processes,
/// runtimes and CPU architectures; the pinned vectors in
/// <c>WorldRandomTests</c> are the actual guarantee.
/// </para>
/// </summary>
public static class WorldRandom
{
    /// <summary>
    /// The positional draw used inside a chunk pass:
    /// <c>Hash(seed, pass, purpose, x, y)</c> as specified in
    /// <c>docs/archive/world-generation/04-minecraft-style-pipeline/README.md</c>
    /// §6.1. It is a pure function of the coordinate — <b>never</b> a sequential
    /// stream — so a tile's value cannot depend on iteration order, parallelism,
    /// or chunk size. Every purpose (density, jitter, species, size…) gets its
    /// own <paramref name="purpose"/> salt, so two draws in the same cell do not
    /// correlate.
    /// </summary>
    public static ulong Positional(ulong seed, PassId pass, ushort purpose, int x, int y)
    {
        var h = seed;
        h = SplitMix64.Mix(unchecked(h + 0x9E3779B97F4A7C15UL * pass.Value));
        h = SplitMix64.Mix(unchecked(h + 0x9E3779B97F4A7C15UL * purpose));
        h = SplitMix64.Mix(unchecked(h + 0x9E3779B97F4A7C15UL * (uint)x));
        h = SplitMix64.Mix(unchecked(h + 0x9E3779B97F4A7C15UL * (uint)y));
        return h;
    }

    /// <summary>
    /// A positional draw mapped into <c>[0, 1)</c> using the top 53 bits — the
    /// exact construction the study specifies for <c>NextDouble()</c>, so a
    /// threshold comparison is reproducible on every platform.
    /// </summary>
    public static double Positional01(ulong seed, PassId pass, ushort purpose, int x, int y) =>
        (Positional(seed, pass, purpose, x, y) >> 11) * (1.0 / 9007199254740992.0);
}

/// <summary>
/// SplitMix64 (Steele, Lea &amp; Flood 2014) — a counter-based 64-bit generator.
/// Used to expand one world seed into independent streams and as the finalizer
/// behind <see cref="WorldRandom.Positional"/>.
/// </summary>
public sealed class SplitMix64
{
    private ulong state;

    public SplitMix64(ulong seed) => state = seed;

    /// <summary>Advances the 64-bit state and returns the mixed output.</summary>
    public ulong Next()
    {
        state = unchecked(state + 0x9E3779B97F4A7C15UL);
        return Finalize(state);
    }

    /// <summary>
    /// The SplitMix64 finalizer as a pure function, <b>including</b> the golden-ratio
    /// increment — this is the form the pipeline's positional hash
    /// (<see cref="WorldRandom.Positional"/>) is specified with, so its vectors are
    /// stable independently of this generator.
    /// </summary>
    public static ulong Mix(ulong z)
    {
        unchecked
        {
            z += 0x9E3779B97F4A7C15UL;
            return Finalize(z);
        }
    }

    /// <summary>The avalanche step alone. <see cref="Next"/> adds the increment through the state update, not here.</summary>
    private static ulong Finalize(ulong z)
    {
        unchecked
        {
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }
}

/// <summary>
/// xoshiro256** (Blackman &amp; Vigna) — the hot stream generator. State is
/// seeded from <see cref="SplitMix64"/>, which is the recommended seeding
/// procedure for the xoshiro family (the state must not be all zero).
/// </summary>
public sealed class Xoshiro256StarStar
{
    private ulong s0;
    private ulong s1;
    private ulong s2;
    private ulong s3;

    public Xoshiro256StarStar(ulong seed)
    {
        var seeder = new SplitMix64(seed);
        s0 = seeder.Next();
        s1 = seeder.Next();
        s2 = seeder.Next();
        s3 = seeder.Next();

        if ((s0 | s1 | s2 | s3) == 0)
            throw new InvalidOperationException("xoshiro256** state must not be all zero.");
    }

    public ulong Next()
    {
        unchecked
        {
            var result = RotateLeft(s1 * 5, 7) * 9;
            var t = s1 << 17;

            s2 ^= s0;
            s3 ^= s1;
            s1 ^= s2;
            s0 ^= s3;
            s2 ^= t;
            s3 = RotateLeft(s3, 45);

            return result;
        }
    }

    /// <summary>
    /// Uniform double in <c>[0, 1)</c> from the top 53 bits — the study's
    /// prescribed conversion. Never used for a per-tile decision (use
    /// <see cref="WorldRandom.Positional01"/>, which cannot depend on order).
    /// </summary>
    public double NextDouble() => (Next() >> 11) * (1.0 / 9007199254740992.0);

    /// <summary>A non-negative integer in <c>[0, bound)</c> by rejection-free modulo — fine for streams, not for tiles.</summary>
    public int NextInt(int bound)
    {
        if (bound <= 0)
            throw new ArgumentOutOfRangeException(nameof(bound), bound, "bound must be positive.");

        return (int)(Next() % (ulong)bound);
    }

    private static ulong RotateLeft(ulong value, int shift) => (value << shift) | (value >> (64 - shift));
}
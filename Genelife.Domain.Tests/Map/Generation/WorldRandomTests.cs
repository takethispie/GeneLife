using Genelife.Map.Generation;

namespace Genelife.UnitTests.Map.Generation;

/// <summary>
/// Pins the generator's PRNG to known-good vectors.
///
/// <para>
/// <b>Why these vectors and not a self-generated snapshot:</b> a vector captured
/// from the implementation proves only that the implementation agrees with
/// itself. The SplitMix64 vectors below are the algorithm's published outputs for
/// seed 0 (0xE220A8397B1DCDAF first), and the xoshiro256** outputs were derived
/// from the reference algorithm in
/// <c>docs/archive/world-generation/05-csharp-libraries/README.md</c> §3 with an
/// independent integer implementation. Together they make an accidental
/// "improvement" to the mixing visible in review.
/// </para>
///
/// <para>
/// This is the actual guarantee behind "same seed ⇒ same world": no
/// <c>System.Random</c>, no <c>string.GetHashCode</c>, no floating point inside a
/// decision. The generator's own use of an unstable source is not guarded by a source
/// scan any more — that guard was deleted under the no-test-scans-source ruling; what
/// remains is this behaviour: the same seed reproduces the same sequence, twice.
/// </para>
/// </summary>
public class WorldRandomTests
{
    private static readonly ulong[] SplitMix64SeedZero =
    [
        0xE220A8397B1DCDAFUL,
        0x6E789E6AA1B965F4UL,
        0x06C45D188009454FUL,
        0xF88BB8A8724C81ECUL,
        0x1B39896A51A8749BUL,
        0x53CB9F0C747EA2EAUL,
        0x2C829ABE1F4532E1UL,
        0xC584133AC916AB3CUL,
        0x3EE5789041C98AC3UL,
        0xF3B8488C368CB0A6UL,
        0x657EECDD3CB13D09UL,
        0xC2D326E0055BDEF6UL,
        0x8621A03FE0BBDB7BUL,
        0x8E1F7555983AA92FUL,
        0xB54E0F1600CC4D19UL,
        0x84BB3F97971D80ABUL
    ];

    private static readonly ulong[] XoshiroSeedZero =
    [
        0x99EC5F36CB75F2B4UL,
        0xBF6E1F784956452AUL,
        0x1A5F849D4933E6E0UL,
        0x6AA594F1262D2D2CUL,
        0xBBA5AD4A1F842E59UL,
        0xFFEF8375D9EBCACAUL,
        0x6C160DEED2F54C98UL,
        0x8920AD648FC30A3FUL,
        0xDB032C0BA7539731UL,
        0xEB3A475A3E749A3DUL,
        0x1D42993FA43F2A54UL,
        0x11361BF526A14BB5UL,
        0x1B4F07A5AB3D8E9CUL,
        0xA7A3257F6986DB7FUL,
        0x7EFDAA95605DFC9CUL,
        0x4BDE97C0A78EAAB8UL
    ];

    private static readonly ulong[] XoshiroSeedAbcd =
    [
        0xA2C2A42038D4EC3DUL,
        0x05FC25D0738E7B0FUL,
        0x625E7BFF938E701EUL,
        0x1BA4DDC6FE2B5726UL,
        0xDF0A2482AC9254CFUL,
        0x3939EDA866ABABE8UL,
        0xB59D922DB3F2DA81UL,
        0x80472EE13A970C2AUL,
        0xF609A9D5B1A9B93CUL,
        0x8CC9636B9188002EUL,
        0xF5EB31C838D22963UL,
        0xF88DD57849668D67UL,
        0xBD97A58361616EE0UL,
        0xC8E856D092AEB1BAUL,
        0x6B576AA9DF4B3A55UL,
        0xA34A8F605F735431UL
    ];

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void SplitMix64_reproduces_the_published_vectors_for_seed_zero()
    {
        var generator = new SplitMix64(0);

        for (var i = 0; i < SplitMix64SeedZero.Length; i++)
            Assert.Equal(SplitMix64SeedZero[i], generator.Next());
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Xoshiro256StarStar_reproduces_its_vectors_for_seed_zero()
    {
        var generator = new Xoshiro256StarStar(0);

        for (var i = 0; i < XoshiroSeedZero.Length; i++)
            Assert.Equal(XoshiroSeedZero[i], generator.Next());
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Xoshiro256StarStar_reproduces_its_vectors_for_a_full_width_seed()
    {
        var generator = new Xoshiro256StarStar(0x0123456789ABCDEFUL);

        for (var i = 0; i < XoshiroSeedAbcd.Length; i++)
            Assert.Equal(XoshiroSeedAbcd[i], generator.Next());
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Xoshiro256StarStar_next_double_is_the_top_53_bits_in_the_unit_interval()
    {
        var generator = new Xoshiro256StarStar(0);
        var expected = new Xoshiro256StarStar(0);

        for (var i = 0; i < 32; i++)
        {
            var value = generator.NextDouble();
            Assert.InRange(value, 0d, 0.9999999999999999d);
            Assert.Equal((expected.Next() >> 11) * (1.0 / 9007199254740992.0), value);
        }
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Xoshiro256StarStar_next_int_stays_inside_the_bound()
    {
        var generator = new Xoshiro256StarStar(0xDEADBEEFUL);

        for (var i = 0; i < 1000; i++)
            Assert.InRange(generator.NextInt(37), 0, 36);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Xoshiro256StarStar_rejects_a_non_positive_bound()
    {
        var generator = new Xoshiro256StarStar(1);

        Assert.Throws<ArgumentOutOfRangeException>(() => generator.NextInt(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => generator.NextInt(-1));
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(0UL, 8, (ushort)0, 0, 0, 0x11DA141D0CB163F3UL)]
    [InlineData(42UL, 8, (ushort)0, 0, 0, 0x6602EF7FF1C0DB64UL)]
    [InlineData(42UL, 8, (ushort)0, 1, 0, 0xAB9BE6A433355DDDUL)]
    [InlineData(42UL, 8, (ushort)0, 0, 1, 0x36DDEBFEA4011FFCUL)]
    [InlineData(42UL, 3, (ushort)1, 17, 23, 0x7B326093D744BEB2UL)]
    public void Positional_hash_matches_its_golden_vectors(
        ulong seed,
        byte pass,
        ushort purpose,
        int x,
        int y,
        ulong expected)
    {
        Assert.Equal(expected, WorldRandom.Positional(seed, new PassId(pass), purpose, x, y));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Positional_hash_is_keyed_by_every_input()
    {
        var baseline = WorldRandom.Positional(1, PassIds.Finish, 0, 10, 10);

        Assert.NotEqual(baseline, WorldRandom.Positional(2, PassIds.Finish, 0, 10, 10));
        Assert.NotEqual(baseline, WorldRandom.Positional(1, new PassId(7), 0, 10, 10));
        Assert.NotEqual(baseline, WorldRandom.Positional(1, PassIds.Finish, 1, 10, 10));
        Assert.NotEqual(baseline, WorldRandom.Positional(1, PassIds.Finish, 0, 11, 10));
        Assert.NotEqual(baseline, WorldRandom.Positional(1, PassIds.Finish, 0, 10, 11));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Positional_hash_does_not_collide_across_a_small_neighbourhood()
    {
        // The positional hash exists so neighbouring tiles are uncorrelated; a
        // weak mix would show up as collisions here long before it showed up in a
        // world. 65x65 draws, no duplicates expected.
        var seen = new HashSet<ulong>();

        for (var y = -32; y <= 32; y++)
        for (var x = -32; x <= 32; x++)
            Assert.True(seen.Add(WorldRandom.Positional(7, PassIds.Finish, 3, x, y)), $"collision at ({x},{y})");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Positional01_stays_in_the_unit_interval()
    {
        for (var x = -50; x <= 50; x++)
        {
            var value = WorldRandom.Positional01(3, PassIds.Finish, 0, x, -x);
            Assert.InRange(value, 0d, 0.9999999999999999d);
        }
    }
}
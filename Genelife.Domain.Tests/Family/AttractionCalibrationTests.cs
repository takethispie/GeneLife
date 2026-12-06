using Genelife.Components.Gen;
using Genelife.Family;

namespace Genelife.UnitTests.Family;

/// <summary>
/// The attraction scorer's own behaviour: the pinned coefficient set, the shape of a score, and the
/// symmetry of trait compatibility.
///
/// <para><b>What used to live here, and why it is gone.</b> Two tests read the repository instead of the
/// code: one compared <see cref="AttractionCoefficients.Default"/> against
/// <c>Genelife.Domain/Family/attraction-coefficients.json</c> by opening the file, and one asserted that
/// no runtime <c>.csproj</c> or <c>AttractionScorer.cs</c> mentions <c>Microsoft.ML</c>. Both scanned
/// source files to assert on code, which the owner's ruling forbids: deleted, not repointed. A
/// behavioural version of the second would be a package-reference check in the build (a
/// <c>Directory.Packages.props</c> allow-list or a NuGet audit rule), not a test that reads files.</para>
/// </summary>
public class AttractionCalibrationTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void DefaultCoefficientsMatchThePinnedRuntimeVersion()
    {
        var coefficients = AttractionCoefficients.Default;
        coefficients.Validate();

        Assert.Equal("v4-attraction-2", coefficients.Version);
        Assert.Equal(10_000, coefficients.ScoreScale);
        Assert.Equal(10_000, AttractionScorer.ScoreScale);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void ScoringIsIntegerAndReturnsTheComponentList()
    {
        var first = new Traits { EyeColor = EyeColor.Brown, Aptitude = Aptitude.Science };
        var second = new Traits { EyeColor = EyeColor.Brown, Aptitude = Aptitude.Science };

        var score = AttractionScorer.Score(
            first, 30, second, 31, proximityBasisPoints: 8_000,
            stabilityBasisPoints: 7_000, healthBasisPoints: 9_000, bothAvailable: true);

        Assert.InRange(score.Total, 0, AttractionScorer.ScoreScale);
        Assert.True(score.TraitCompatibility > 0);
        Assert.True(score.AgePreference > 0);
        Assert.True(score.Proximity > 0);
        Assert.True(score.Stability > 0);
        Assert.True(score.Health > 0);
        Assert.True(score.Availability > 0);
        Assert.Equal(
            score.Total,
            score.TraitCompatibility + score.AgePreference + score.Proximity +
            score.Stability + score.Health + score.Availability);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void TraitCompatibilityIsDeterministicAndSymmetric()
    {
        var first = new Traits { EyeColor = EyeColor.Brown, HeightPotential = HeightPotential.Tall };
        var second = new Traits { EyeColor = EyeColor.Brown, HeightPotential = HeightPotential.Short };

        var forward = AttractionScorer.TraitCompatibility(first, second);
        var reverse = AttractionScorer.TraitCompatibility(second, first);

        Assert.Equal(forward, reverse);
        Assert.InRange(forward, 0, AttractionCoefficients.Default.TraitCompatibility);
    }
}

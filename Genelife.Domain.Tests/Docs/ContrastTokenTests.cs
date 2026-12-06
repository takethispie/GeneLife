namespace Genelife.UnitTests.Docs;

/// <summary>
/// The WCAG 2.1 contrast arithmetic the "Civic Paper" accessibility rule (GDD chapter 07 §7.5.1,
/// acceptance check AC-6) is expressed in, exercised directly.
///
/// <para><b>What used to live here, and why it is gone.</b> The rest of this class read the design
/// language's stylesheet and pair table out of the repository
/// (<c>docs/GDD/mockups/assets/mockups.css</c>, <c>docs/GDD/mockups/assets/contrast-pairs.json</c>) and asserted
/// on their contents — a test that scanned the file system to assert on a document. The owner's ruling
/// is that no test does that: delete it, do not repoint it. The palette check itself is the designer's
/// script (<c>contrast_check.py</c>), which reads the same two files and belongs to the design
/// toolchain, not to the unit tier.</para>
///
/// <para>What is kept is behaviour, not a scan: the formula below is pure, and the pin on the v0.2
/// label colour is the one measurement that keeps the formula honest.</para>
/// </summary>
[Trait("Category", "Documentation")]
public class ContrastTokenTests
{
    /// <summary>The negative control that used to guard the palette scan, kept as a pin on the formula.</summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_check_can_fail()
    {
        // The light grey that shipped in chapter 07 v0.2 measured 3.23:1 on paper.
        var regression = ContrastRatio("#7D8794", "#F5F1E8");

        Assert.True(regression < 4.5,
            $"Expected the v0.2 label colour to fail the label threshold, but it measured {regression:0.00}:1.");
        Assert.InRange(regression, 3.0, 3.5);
    }

    private static double Luminance(string hex)
    {
        double Channel(int offset)
        {
            var value = Convert.ToInt32(hex.Substring(offset, 2), 16) / 255.0;
            return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(1)) + (0.7152 * Channel(3)) + (0.0722 * Channel(5));
    }

    /// <summary>WCAG 2.1 contrast ratio between two "#RRGGBB" colours.</summary>
    private static double ContrastRatio(string foreground, string background)
    {
        var a = Luminance(foreground);
        var b = Luminance(background);
        var (high, low) = a > b ? (a, b) : (b, a);
        return (high + 0.05) / (low + 0.05);
    }
}

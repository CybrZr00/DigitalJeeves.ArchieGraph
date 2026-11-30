namespace DigitalJeeves.ArchieGraph.Tests;

/// <summary>
/// Pins the numeric target-framework ordering and the variant-suffix extraction that the per-project
/// TFM choice depends on. Pure: it holds no Roslyn and needs no git, so it survives
/// <c>--filter "Category!=RequiresGit"</c> and runs on a machine that has never built a project.
/// </summary>
/// <remarks>
/// <see cref="TargetFrameworkName.Compare"/> is the only thing standing between a multi-target
/// project and "the highest framework" meaning <c>net48</c> because ordinal comparison puts
/// <c>net10.0</c> first. If this ordering regresses, every multi-target repository silently loads the
/// wrong variant, and nothing else in the suite can see it.
/// </remarks>
public sealed class TargetFrameworkNameTests
{
    /// <summary>
    /// A spread of monikers that all compare pairwise non-zero: identical spellings are excluded so a
    /// stable sort is also a deterministic one, which the two sort tests below rely on.
    /// </summary>
    private static readonly string?[] Monikers =
    {
        null,
        "garbage",
        "netstandard2.0",
        "net48",
        "net472",
        "net4.8",
        "net8.0",
        "net10.0",
        "net10.0-windows",
    };

    /// <summary>The trailing parenthesised suffix is the framework; everything else is the name.</summary>
    [Theory]
    [InlineData("Jackcess(net10.0)", "net10.0")]
    [InlineData("Jackcess.Tests(net48)", "net48")]
    [InlineData("Lib(net8.0-windows)", "net8.0-windows")]
    [InlineData("Lib(net8.0)(net10.0)", "net10.0")]
    public void FromProjectName_ReturnsTheTrailingSuffix(string projectName, string expected)
    {
        Assert.Equal(expected, TargetFrameworkName.FromProjectName(projectName));
    }

    /// <summary>A single-target project has no suffix, and that must not be mistaken for a variant.</summary>
    [Theory]
    [InlineData("Jackcess.Tests")]
    [InlineData("Jackcess")]
    [InlineData("A()")]
    [InlineData("A(B)c)")]
    [InlineData("A(B(C))")]
    [InlineData(")")]
    [InlineData("(")]
    public void FromProjectName_WithoutAVariant_ReturnsNull(string projectName)
    {
        Assert.Null(TargetFrameworkName.FromProjectName(projectName));
    }

    /// <summary>A null name is a programming error, not "no variant".</summary>
    [Fact]
    public void FromProjectName_Null_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => TargetFrameworkName.FromProjectName(null!));
    }

    /// <summary>The order a person reads: net48 &lt; net8.0 &lt; net10.0, and net472 &lt; net48.</summary>
    [Theory]
    [InlineData("net48", "net8.0")]
    [InlineData("net8.0", "net10.0")]
    [InlineData("net472", "net48")]
    [InlineData("net4.8.1", "net4.8.2")]
    [InlineData("netstandard2.0", "net48")]
    [InlineData("net48", "net10.0-windows")]
    public void Compare_OrdersLowerFrameworkBelowHigher(string lower, string higher)
    {
        Assert.True(
            TargetFrameworkName.Compare(lower, higher) < 0,
            lower + " should sort below " + higher);
        Assert.True(
            TargetFrameworkName.Compare(higher, lower) > 0,
            higher + " should sort above " + lower);
    }

    /// <summary>The same moniker compares equal, including the null (single-target) case.</summary>
    [Theory]
    [InlineData("net48", "net48")]
    [InlineData("net10.0", "net10.0")]
    [InlineData("net4.8.1", "net4.8.1")]
    public void Compare_IdenticalMonikers_AreEqual(string left, string right)
    {
        Assert.Equal(0, TargetFrameworkName.Compare(left, right));
        Assert.Equal(0, TargetFrameworkName.Compare(right, left));
    }

    /// <summary>Null sorts below everything: a single-target project is the oldest of all.</summary>
    [Fact]
    public void Compare_NullSortsLowest()
    {
        Assert.Equal(0, TargetFrameworkName.Compare(null, null));

        foreach (string? moniker in Monikers)
        {
            if (moniker == null)
            {
                continue;
            }

            Assert.True(TargetFrameworkName.Compare(null, moniker) < 0, "null should sort below " + moniker);
            Assert.True(TargetFrameworkName.Compare(moniker, null) > 0, moniker + " should sort above null");
        }
    }

    /// <summary>A value that is not a moniker sorts below every value that is, rather than throwing.</summary>
    [Fact]
    public void Compare_UnparsableSortsBelowEveryParsable()
    {
        string[] unparsable = { "garbage", "netstandard2.0", "", "net", "netx.y", "net-8.0" };
        string[] parsable = { "net48", "net472", "net4.8", "net8.0", "net10.0", "net10.0-windows" };

        foreach (string bad in unparsable)
        {
            foreach (string good in parsable)
            {
                Assert.True(TargetFrameworkName.Compare(bad, good) < 0, bad + " should sort below " + good);
                Assert.True(TargetFrameworkName.Compare(good, bad) > 0, good + " should sort above " + bad);
            }
        }
    }

    /// <summary>
    /// Compare must be a total order: the sign of the forward comparison is always the opposite of the
    /// reverse one, and every value compares equal to itself. Sorting a list twice must not depend on
    /// how the list arrived, or two emits of the same project could pick different variants.
    /// </summary>
    [Fact]
    public void Compare_IsTotalAndAntisymmetric()
    {
        foreach (string? left in Monikers)
        {
            Assert.Equal(0, Math.Sign(TargetFrameworkName.Compare(left, left)));

            foreach (string? right in Monikers)
            {
                int forward = Math.Sign(TargetFrameworkName.Compare(left, right));
                int reverse = Math.Sign(TargetFrameworkName.Compare(right, left));
                Assert.True(
                    forward == -reverse,
                    "Compare(" + (left ?? "null") + ", " + (right ?? "null") + ") = " + forward
                    + " but the reverse is " + reverse);
            }
        }

        // The empty string ranks with null; the sign must still mirror exactly.
        Assert.Equal(
            Math.Sign(TargetFrameworkName.Compare("", null)),
            -Math.Sign(TargetFrameworkName.Compare(null, "")));
    }

    /// <summary>Sorting is repeatable: two different input orders give the same output order.</summary>
    [Fact]
    public void Compare_SortingIsIndependentOfInputOrder()
    {
        IComparer<string?> comparer = Comparer<string?>.Create(TargetFrameworkName.Compare);

        string?[] ascending = Monikers.OrderBy(value => value, comparer).ToArray();
        string?[] descending = Monikers.Reverse().OrderBy(value => value, comparer).ToArray();
        string?[] shuffled = new[] { "net10.0", null, "net472", "net8.0", "garbage", "net48", "netstandard2.0" }
            .OrderBy(value => value, comparer)
            .ToArray();

        Assert.Equal(ascending, descending);

        // The highest framework is last and the null (single-target) project is first.
        Assert.Equal("net10.0-windows", ascending[^1]);
        Assert.Null(ascending[0]);

        // Sorting an already-sorted list changes nothing, so a second emit cannot reorder the variants.
        Assert.Equal(ascending, ascending.OrderBy(value => value, comparer).ToArray());

        // A subset given in a different input order sorts to the same relative order as the full list.
        string?[] sameValuesFromTheFullList = ascending.Where(value => shuffled.Contains(value)).ToArray();
        Assert.Equal(sameValuesFromTheFullList, shuffled);
    }
}

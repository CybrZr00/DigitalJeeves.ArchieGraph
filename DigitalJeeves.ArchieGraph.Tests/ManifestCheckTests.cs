using DigitalJeeves.ArchieGraph.Tests.TestSupport;

namespace DigitalJeeves.ArchieGraph.Tests;

public sealed class ManifestCheckTests
{
    private const string Kept = "src/Lib/Kept.cs";
    private const string Edited = "src/Lib/Edited.cs";
    private const string Gone = "src/Lib/Gone.cs";
    private const string Fresh = "tests/Lib.Tests/Fresh.cs";

    private static readonly string EditedOid = MapBuilder.Oid("edited, new contents");

    /// <summary>A map listing Kept, Edited and Gone at their default fake OIDs.</summary>
    private static ImplMapDocument Map()
    {
        return new MapBuilder().Source(Kept).Source(Edited).Source(Gone).Build();
    }

    /// <summary>A tree where Kept agrees, Edited changed, Gone was removed and Fresh was added.</summary>
    private static Dictionary<string, string> DriftedTree()
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Fresh] = MapBuilder.Oid(Fresh),
            [Kept] = MapBuilder.Oid(Kept),
            [Edited] = EditedOid,
        };
    }

    [Fact]
    public void Compare_AgreeingTree_ReturnsEmpty()
    {
        Dictionary<string, string> tree = new(StringComparer.Ordinal)
        {
            [Kept] = MapBuilder.Oid(Kept),
            [Edited] = MapBuilder.Oid(Edited),
            [Gone] = MapBuilder.Oid(Gone),
        };

        Assert.Empty(ManifestCheck.Compare(Map(), tree));
    }

    [Fact]
    public void Compare_EmptyMapAndTree_ReturnsEmpty()
    {
        Assert.Empty(ManifestCheck.Compare(new ImplMapDocument(), new Dictionary<string, string>()));
    }

    [Fact]
    public void Compare_ReportsAddedRemovedAndChangedWithOids()
    {
        IReadOnlyList<ManifestDrift> drift = ManifestCheck.Compare(Map(), DriftedTree());

        Assert.Equal(3, drift.Count);
        Assert.Contains(new ManifestDrift(Fresh, ManifestDriftKind.Added, null, MapBuilder.Oid(Fresh)), drift);
        Assert.Contains(new ManifestDrift(Gone, ManifestDriftKind.Removed, MapBuilder.Oid(Gone), null), drift);
        Assert.Contains(new ManifestDrift(Edited, ManifestDriftKind.Changed, MapBuilder.Oid(Edited), EditedOid), drift);
    }

    [Fact]
    public void Compare_ResultIsOrdinalByPath()
    {
        Dictionary<string, string> tree = DriftedTree();
        tree["src/Lib/edited.cs"] = MapBuilder.Oid("lowercase");
        tree["src/Lib/Zed.cs"] = MapBuilder.Oid("zed");

        IReadOnlyList<ManifestDrift> drift = ManifestCheck.Compare(Map(), tree);

        Assert.Equal(
            new[] { Edited, Gone, "src/Lib/Zed.cs", "src/Lib/edited.cs", Fresh },
            drift.Select(difference => difference.Path));
    }

    /// <summary>
    /// The one scope helper this class uses: a literal configuration whose only exclusion is the
    /// samples directory, so a test can tell an <c>exclude</c> glob decision from a file-kind one.
    /// </summary>
    private static SourceScope Scope()
    {
        return SourceScope.Parse("{\"exclude\": [\"samples/**\"]}", nameof(ManifestCheckTests));
    }

    [Theory]
    [InlineData(Fresh, ManifestDriftKind.Added)]
    [InlineData(Gone, ManifestDriftKind.Removed)]
    [InlineData(Edited, ManifestDriftKind.Changed)]
    public void Compare_WithOnly_ReportsOnlyThatPath(string only, ManifestDriftKind kind)
    {
        IReadOnlyList<ManifestDrift> drift = ManifestCheck.Compare(Map(), DriftedTree(), only, Scope());

        ManifestDrift difference = Assert.Single(drift);
        Assert.Equal(only, difference.Path);
        Assert.Equal(kind, difference.Kind);
    }

    [Fact]
    public void Compare_WithOnly_UndriftedPath_ReturnsEmpty()
    {
        Assert.Empty(ManifestCheck.Compare(Map(), DriftedTree(), Kept, Scope()));
    }

    [Fact]
    public void Compare_WithOnly_UnknownSourcePath_ReturnsEmpty()
    {
        Assert.Empty(ManifestCheck.Compare(Map(), DriftedTree(), "src/Lib/Unknown.cs", Scope()));
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("docs/impl-map.json")]
    [InlineData("samples/Generated.cs")]
    public void Compare_WithOutOfScopeOnly_ReturnsEmpty(string only)
    {
        // README.md and the map are not tracked file kinds; samples/Generated.cs is excluded by the
        // scope. A pre-commit hook that passes any of them must not fail the map check.
        Dictionary<string, string> tree = DriftedTree();
        tree[only] = MapBuilder.Oid(only);

        Assert.Empty(ManifestCheck.Compare(Map(), tree, only, Scope()));
    }

    [Fact]
    public void Compare_WithOnly_ToolsSourceIsInScopeAndReported()
    {
        // tools/Other.cs sits outside the old src/ and tests/ roots and is an ordinary source now.
        const string other = "tools/Other.cs";
        Dictionary<string, string> tree = DriftedTree();
        tree[other] = MapBuilder.Oid(other);

        ManifestDrift drift = Assert.Single(ManifestCheck.Compare(Map(), tree, other, Scope()));

        Assert.Equal(other, drift.Path);
        Assert.Equal(ManifestDriftKind.Added, drift.Kind);
    }

    [Fact]
    public void Compare_WithoutAScope_UsesTheShapeAndTrackableKindRule()
    {
        // The scope is optional: with none, the only filter still refuses a path that is not a
        // tracked file kind, and still accepts a canonical source path anywhere in the repository.
        Assert.Empty(ManifestCheck.Compare(Map(), DriftedTree(), "README.md"));

        Dictionary<string, string> tree = DriftedTree();
        tree["tools/Other.cs"] = MapBuilder.Oid("tools/Other.cs");
        Assert.Single(ManifestCheck.Compare(Map(), tree, "tools/Other.cs"));
    }

    [Fact]
    public void Compare_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => ManifestCheck.Compare(null!, DriftedTree()));
        Assert.Throws<ArgumentNullException>(() => ManifestCheck.Compare(Map(), null!));
    }

    [Fact]
    public void CountBehind_EqualsCompareCount()
    {
        ImplMapDocument map = Map();
        Dictionary<string, string> tree = DriftedTree();

        Assert.Equal(ManifestCheck.Compare(map, tree).Count, ManifestCheck.CountBehind(map, tree));
        Assert.Equal(3, ManifestCheck.CountBehind(map, tree));
    }

    [Fact]
    public void Describe_Added()
    {
        ManifestDrift drift = new("src/A.cs", ManifestDriftKind.Added, null, "1111111111111111111111111111111111111111");

        Assert.Equal("added:   src/A.cs is tracked but the map does not list it", drift.Describe());
    }

    [Fact]
    public void Describe_Removed()
    {
        ManifestDrift drift = new("src/A.cs", ManifestDriftKind.Removed, "1111111111111111111111111111111111111111", null);

        Assert.Equal("removed: src/A.cs is in the map but is no longer tracked", drift.Describe());
    }

    [Fact]
    public void Describe_Changed_NamesBothOids()
    {
        ManifestDrift drift = new(
            "src/A.cs",
            ManifestDriftKind.Changed,
            "1111111111111111111111111111111111111111",
            "2222222222222222222222222222222222222222");

        Assert.Equal(
            "changed: src/A.cs is 2222222222222222222222222222222222222222 in the tree but "
            + "1111111111111111111111111111111111111111 in the map",
            drift.Describe());
    }
}

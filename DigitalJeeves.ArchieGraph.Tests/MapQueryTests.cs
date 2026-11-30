using DigitalJeeves.ArchieGraph.Tests.TestSupport;

namespace DigitalJeeves.ArchieGraph.Tests;

public sealed class MapQueryTests
{
    private const string WidgetFile = "src/Lib/Widget.cs";
    private const string GadgetFile = "src/Lib/Gadget.cs";
    private const string TestFile = "tests/Lib.Tests/WidgetTests.cs";

    /// <summary>
    /// Widget.cs declares Widget and Widget+Part; Gadget.cs declares Gadget, WidgetFactory and
    /// Apartment. Widget has one outgoing inherits edge, three outgoing references, two incoming
    /// references, and two tests.
    /// </summary>
    private static ImplMapDocument Map()
    {
        return new MapBuilder()
            .FileNode(WidgetFile)
            .Type("Lib.Widget", WidgetFile, line: 10)
            .Type("Lib.Widget+Part", WidgetFile, line: 20, visibility: "internal")
            .Type("Lib.Gadget", GadgetFile, line: 5)
            .Type("Lib.WidgetFactory", GadgetFile, line: 30)
            .Type("Lib.Apartment", GadgetFile, line: 40)
            .Type("Lib.Tests.WidgetTests", TestFile, line: 8)
            .Edge("Lib.Widget", "inherits", "Lib.Apartment")
            .Edge("Lib.Widget", "references", "Lib.Gadget")
            .Edge("Lib.Widget", "references", "Lib.WidgetFactory")
            .Edge("Lib.Widget", "references", "Lib.Widget+Part")
            .Edge("Lib.Gadget", "references", "Lib.Widget")
            .Edge("Lib.Tests.WidgetTests", "references", "Lib.Widget")
            .Test("Lib.Tests.WidgetTests.Opens", TestFile, "Lib.Widget")
            .Test("Lib.Tests.WidgetTests.Closes", TestFile, "Lib.Gadget", "Lib.Widget")
            .Build();
    }

    [Fact]
    public void Map_IsValid()
    {
        Assert.Empty(ImplMap.Validate(Map()));
    }

    [Theory]
    // Rank 0: the exact id, or the name with its T:/F: prefix added.
    [InlineData("T:Lib.Widget", "T:Lib.Widget")]
    [InlineData("F:src/Lib/Widget.cs", "F:src/Lib/Widget.cs")]
    [InlineData("Lib.Widget", "T:Lib.Widget|T:Lib.Widget+Part|T:Lib.WidgetFactory")]
    [InlineData("  Lib.Widget  ", "T:Lib.Widget|T:Lib.Widget+Part|T:Lib.WidgetFactory")]
    // Rank 1: a type's declaring file path, after the file node itself (rank 0).
    [InlineData("src/Lib/Widget.cs", "F:src/Lib/Widget.cs|T:Lib.Widget|T:Lib.Widget+Part")]
    // Rank 2: dotted suffix, then the rank 3 contains matches ordinally, ahead of a smaller id.
    [InlineData("Widget", "T:Lib.Widget|F:src/Lib/Widget.cs|T:Lib.Tests.WidgetTests|T:Lib.Widget+Part|T:Lib.WidgetFactory")]
    // Rank 2: nested-type suffix beats the ordinally smaller rank 3 match.
    [InlineData("Part", "T:Lib.Widget+Part|T:Lib.Apartment")]
    // Rank 2: /file suffix; ties are ordinal by id.
    [InlineData("Widget.cs", "F:src/Lib/Widget.cs|T:Lib.Widget|T:Lib.Widget+Part")]
    // Rank 3: case-insensitive contains, on the name or the file.
    [InlineData("gadget", "T:Lib.Apartment|T:Lib.Gadget|T:Lib.WidgetFactory")]
    [InlineData("Nothing", "")]
    public void FindNodes_RanksExactThenNameThenSuffixThenContains(string symbol, string expected)
    {
        IReadOnlyList<ImplMapNode> matches = MapQuery.FindNodes(Map(), symbol);

        string[] expectedIds = expected.Length == 0 ? Array.Empty<string>() : expected.Split('|');
        Assert.Equal(expectedIds, matches.Select(node => node.Id));
    }

    [Fact]
    public void FindNodes_InvalidArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => MapQuery.FindNodes(null!, "Widget"));
        Assert.Throws<ArgumentNullException>(() => MapQuery.FindNodes(Map(), null!));
        Assert.Throws<ArgumentException>(() => MapQuery.FindNodes(Map(), "   "));
    }

    [Fact]
    public void Report_NoMatch_PointsAtCallers()
    {
        string report = MapQuery.Report(Map(), "Nothing", 20);

        Assert.StartsWith("codegraph: no node matches 'Nothing' in 3 source file(s).", report, StringComparison.Ordinal);
        Assert.Contains("`codegraph callers --symbol Nothing`", report, StringComparison.Ordinal);
        Assert.EndsWith(Environment.NewLine, report, StringComparison.Ordinal);
    }

    [Fact]
    public void Report_Type_WithLimitOne_TruncatesEverySection()
    {
        string report = MapQuery.Report(Map(), "Lib.Widget", 1);

        Assert.Equal(
            "(3 node matches; showing 1; raise --limit to see more)\n"
            + "T:Lib.Widget  src/Lib/Widget.cs:10  public\n"
            + "  -> (4)\n"
            + "    inherits: Lib.Apartment (src/Lib/Gadget.cs:40)\n"
            + "    references: Lib.Gadget (src/Lib/Gadget.cs:5) ... 2 more\n"
            + "  <- (2)\n"
            + "    references: Lib.Gadget (src/Lib/Gadget.cs:5) ... 1 more\n"
            + "  tests (2):\n"
            + "    tests/Lib.Tests/WidgetTests.cs  Lib.Tests.WidgetTests.Closes\n"
            + "    ... 1 more\n",
            report);
    }

    [Fact]
    public void Report_Type_GroupsEdgesByKindAndListsTests()
    {
        string report = MapQuery.Report(Map(), "T:Lib.Widget", 20);

        Assert.Equal(
            "T:Lib.Widget  src/Lib/Widget.cs:10  public\n"
            + "  -> (4)\n"
            + "    inherits: Lib.Apartment (src/Lib/Gadget.cs:40)\n"
            + "    references: Lib.Gadget (src/Lib/Gadget.cs:5), Lib.Widget+Part (src/Lib/Widget.cs:20), "
            + "Lib.WidgetFactory (src/Lib/Gadget.cs:30)\n"
            + "  <- (2)\n"
            + "    references: Lib.Gadget (src/Lib/Gadget.cs:5), Lib.Tests.WidgetTests (tests/Lib.Tests/WidgetTests.cs:8)\n"
            + "  tests (2):\n"
            + "    tests/Lib.Tests/WidgetTests.cs  Lib.Tests.WidgetTests.Closes\n"
            + "    tests/Lib.Tests/WidgetTests.cs  Lib.Tests.WidgetTests.Opens\n",
            report);
    }

    [Fact]
    public void Report_TypeWithoutEdgesOrTests_PrintsOnlyTheDeclaration()
    {
        ImplMapDocument map = new MapBuilder().Type("Lib.Lonely", "src/Lib/Lonely.cs", line: 2, visibility: "internal").Build();

        Assert.Equal("T:Lib.Lonely  src/Lib/Lonely.cs:2  internal\n", MapQuery.Report(map, "Lonely", 20));
    }

    [Fact]
    public void Report_FileNode_ListsDeclaredTypes()
    {
        string report = MapQuery.Report(Map(), "F:src/Lib/Widget.cs", 20);

        Assert.Equal(
            "F:src/Lib/Widget.cs  src/Lib/Widget.cs\n"
            + "  declares (2): Lib.Widget, Lib.Widget+Part\n",
            report);
    }

    [Fact]
    public void Report_FileNode_TruncatesDeclaredTypes()
    {
        string report = MapQuery.Report(Map(), "F:src/Lib/Widget.cs", 1);

        Assert.Equal(
            "F:src/Lib/Widget.cs  src/Lib/Widget.cs\n"
            + "  declares (2): Lib.Widget ... 1 more\n",
            report);
    }

    [Fact]
    public void Report_SeveralMatches_SeparatesThemWithABlankLine()
    {
        string report = MapQuery.Report(Map(), "Part", 20);

        Assert.DoesNotContain("node matches", report, StringComparison.Ordinal);
        Assert.StartsWith("T:Lib.Widget+Part  src/Lib/Widget.cs:20  internal\n", report, StringComparison.Ordinal);
        Assert.Contains("\n\nT:Lib.Apartment  src/Lib/Gadget.cs:40  public\n", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Report_InvalidArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => MapQuery.Report(null!, "Widget", 20));
        Assert.Throws<ArgumentNullException>(() => MapQuery.Report(Map(), null!, 20));
        Assert.Throws<ArgumentException>(() => MapQuery.Report(Map(), "", 20));
        Assert.Throws<ArgumentException>(() => MapQuery.Report(Map(), " \t", 20));
        Assert.Throws<ArgumentOutOfRangeException>(() => MapQuery.Report(Map(), "Widget", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => MapQuery.Report(Map(), "Widget", -1));
    }
}

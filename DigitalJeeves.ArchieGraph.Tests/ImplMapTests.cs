using DigitalJeeves.ArchieGraph.Tests.TestSupport;

namespace DigitalJeeves.ArchieGraph.Tests;

public sealed class ImplMapTests
{
    private const string AlphaFile = "src/A/Alpha.cs";
    private const string BetaFile = "src/A/Beta.cs";
    private const string TestFile = "tests/T/AlphaTests.cs";

    /// <summary>
    /// A small valid map: three sources, one file node, three type nodes, two edges and one test.
    /// Each Validate case below breaks exactly one invariant of it.
    /// </summary>
    private static ImplMapDocument ValidDocument()
    {
        return new MapBuilder()
            .FileNode(AlphaFile)
            .Type("A.Alpha", AlphaFile, line: 3)
            .Type("A.Beta", BetaFile, line: 5, visibility: "internal")
            .Type("T.AlphaTests", TestFile, line: 7)
            .Edge("A.Beta", "inherits", "A.Alpha")
            .Edge("T.AlphaTests", "references", "A.Alpha")
            .Test("T.AlphaTests.Opens", TestFile, "A.Alpha", "A.Beta")
            .Build();
    }

    [Theory]
    [InlineData("A.cs")]
    [InlineData("docs/A.cs")]
    [InlineData("src/A.cs")]
    [InlineData("tests/A.cs")]
    [InlineData("Src/A.cs")]
    [InlineData("srcx/A.cs")]
    [InlineData("src/A.csproj")]
    [InlineData("Directory.Build.props")]
    public void IsSourcePath_AcceptsCsAndProjectFilesAnywhere(string path)
    {
        Assert.True(ImplMap.IsSourcePath(path));
    }

    [Theory]
    [InlineData("A.txt")]
    [InlineData("A.CS")]
    [InlineData("A.cs.bak")]
    [InlineData("A")]
    [InlineData("")]
    public void IsSourcePath_RejectsOtherKinds(string path)
    {
        Assert.False(ImplMap.IsSourcePath(path));
    }

    [Fact]
    public void IsSourcePath_Null_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => ImplMap.IsSourcePath(null!));
    }

    [Theory]
    [InlineData("src/A.cs")]
    [InlineData("tests/Lib.Tests/WidgetTests.cs")]
    [InlineData("docs/A.cs")]
    [InlineData("src/A/A.csproj")]
    [InlineData("Directory.Build.props")]
    public void IsCanonicalSourcePath_AcceptsRelativeSlashPaths(string path)
    {
        Assert.True(ImplMap.IsCanonicalSourcePath(path));
    }

    [Theory]
    [InlineData("C:/src/A.cs")]
    [InlineData("/src/A.cs")]
    [InlineData("src/A\\B.cs")]
    [InlineData("src\\A.cs")]
    [InlineData("./src/A.cs")]
    [InlineData("src/../A.cs")]
    [InlineData("src/A/../B.cs")]
    [InlineData("src//A.cs")]
    [InlineData("A.txt")]
    [InlineData("")]
    public void IsCanonicalSourcePath_RejectsNonCanonicalPaths(string path)
    {
        Assert.False(ImplMap.IsCanonicalSourcePath(path));
    }

    [Fact]
    public void IsCanonicalSourcePath_Null_ReturnsFalse()
    {
        Assert.False(ImplMap.IsCanonicalSourcePath(null!));
    }

    [Fact]
    public void IsBlobOid_AcceptsLowercase40Hex()
    {
        Assert.True(ImplMap.IsBlobOid("0123456789abcdef0123456789abcdef01234567"));
        Assert.True(ImplMap.IsBlobOid(MapBuilder.Oid("anything")));
    }

    [Theory]
    [InlineData("0123456789ABCDEF0123456789abcdef01234567")]
    [InlineData("0123456789abcdef0123456789abcdef0123456")]
    [InlineData("0123456789abcdef0123456789abcdef012345678")]
    [InlineData("0123456789abcdef0123456789abcdef0123456g")]
    [InlineData("0123456789abcdef0123456789abcdef 1234567")]
    [InlineData("")]
    public void IsBlobOid_RejectsUppercaseWrongLengthAndNonHex(string oid)
    {
        Assert.False(ImplMap.IsBlobOid(oid));
    }

    [Fact]
    public void IsBlobOid_Null_ReturnsFalse()
    {
        Assert.False(ImplMap.IsBlobOid(null!));
    }

    [Fact]
    public void NodeIds_UseTypeAndFilePrefixes()
    {
        Assert.Equal("T:A.Alpha", ImplMap.TypeNodeId("A.Alpha"));
        Assert.Equal("F:src/A/Alpha.cs", ImplMap.FileNodeId("src/A/Alpha.cs"));
    }

    [Fact]
    public void Serialize_UsesLfOnlyAndEndsWithNewline()
    {
        string text = ImplMap.Serialize(ValidDocument());

        Assert.DoesNotContain('\r', text);
        Assert.EndsWith("}\n", text, StringComparison.Ordinal);
        Assert.StartsWith("{\n  \"schema\": 1,\n  \"tool\": \"codegraph/1.2.0\",\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Serialize_IsDeterministic()
    {
        string first = ImplMap.Serialize(ValidDocument());
        string second = ImplMap.Serialize(ValidDocument());

        Assert.Equal(first, second);
    }

    [Fact]
    public void Serialize_WritesOneRecordPerLine()
    {
        string text = ImplMap.Serialize(ValidDocument());

        Assert.Contains(
            "    {\"id\":\"F:src/A/Alpha.cs\",\"kind\":\"file\",\"file\":\"src/A/Alpha.cs\"},\n",
            text,
            StringComparison.Ordinal);
        Assert.Contains(
            "    {\"id\":\"T:A.Alpha\",\"kind\":\"type\",\"file\":\"src/A/Alpha.cs\",\"line\":3,\"visibility\":\"public\"},\n",
            text,
            StringComparison.Ordinal);
        Assert.Contains(
            "    {\"from\":\"T:A.Beta\",\"kind\":\"inherits\",\"to\":\"T:A.Alpha\"},\n",
            text,
            StringComparison.Ordinal);
        Assert.Contains(
            "    {\"test\":\"T.AlphaTests.Opens\",\"file\":\"tests/T/AlphaTests.cs\",\"exercises\":[\"T:A.Alpha\",\"T:A.Beta\"]}\n",
            text,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Serialize_SortsSourcesOrdinally()
    {
        ImplMapDocument document = new MapBuilder()
            .Source("src/b.cs")
            .Source("src/B.cs")
            .Source("src/a.cs")
            .Build();

        string text = ImplMap.Serialize(document);

        int upper = text.IndexOf("\"src/B.cs\"", StringComparison.Ordinal);
        int lowerA = text.IndexOf("\"src/a.cs\"", StringComparison.Ordinal);
        int lowerB = text.IndexOf("\"src/b.cs\"", StringComparison.Ordinal);
        Assert.True(upper < lowerA && lowerA < lowerB, text);
    }

    [Fact]
    public void Serialize_EmptyDocument_HasEmptySections()
    {
        string text = ImplMap.Serialize(new ImplMapDocument());

        Assert.Equal(
            "{\n  \"schema\": 1,\n  \"tool\": \"codegraph/1.2.0\",\n  \"sources\": {\n  },\n"
            + "  \"nodes\": [\n  ],\n  \"edges\": [\n  ],\n  \"tests\": [\n  ]\n}\n",
            text);
    }

    [Fact]
    public void SerializeDeserializeSerialize_RoundTripsByteForByte()
    {
        string first = ImplMap.Serialize(ValidDocument());

        ImplMapDocument parsed = ImplMap.Deserialize(first);
        string second = ImplMap.Serialize(parsed);

        Assert.Equal(first, second);
    }

    [Fact]
    public void ProjectFileSource_IsWellFormedAndRoundTrips()
    {
        // A project file is a tracked source now: editing it changes what the map should contain,
        // so it is drift rather than something the document may not name.
        const string project = "src/A/A.csproj";
        ImplMapDocument document = new MapBuilder()
            .Source(project)
            .Type("A.Alpha", "src/A/Alpha.cs", line: 3)
            .Build();

        Assert.Empty(ImplMap.Validate(document));

        string first = ImplMap.Serialize(document);
        Assert.Contains("\"src/A/A.csproj\"", first, StringComparison.Ordinal);
        Assert.Equal(first, ImplMap.Serialize(ImplMap.Deserialize(first)));
    }

    [Fact]
    public void Deserialize_AcceptsAMapWrittenByToolOnePointOh()
    {
        // Schema stays 1 because the document shape did not change, so an old map still loads.
        string text = ImplMap.Serialize(ValidDocument())
            .Replace("\"tool\": \"" + ImplMap.ToolId + "\"", "\"tool\": \"codegraph/1.0.0\"", StringComparison.Ordinal);

        ImplMapDocument parsed = ImplMap.Deserialize(text);

        Assert.Equal("codegraph/1.0.0", parsed.Tool);
        Assert.Equal(ImplMap.CurrentSchema, parsed.Schema);
    }

    [Fact]
    public void Deserialize_ReadsEveryField()
    {
        ImplMapDocument parsed = ImplMap.Deserialize(ImplMap.Serialize(ValidDocument()));

        Assert.Equal(ImplMap.CurrentSchema, parsed.Schema);
        Assert.Equal(ImplMap.ToolId, parsed.Tool);
        Assert.Equal(new[] { AlphaFile, BetaFile, TestFile }, ImplMap.SourcePaths(parsed));
        Assert.Equal(MapBuilder.Oid(AlphaFile), parsed.Sources[AlphaFile]);

        ImplMapNode beta = Assert.Single(parsed.Nodes, node => node.Id == "T:A.Beta");
        Assert.Equal("type", beta.Kind);
        Assert.Equal(BetaFile, beta.File);
        Assert.Equal(5, beta.Line);
        Assert.Equal("internal", beta.Visibility);

        ImplMapNode file = Assert.Single(parsed.Nodes, node => node.Kind == "file");
        Assert.Null(file.Line);
        Assert.Null(file.Visibility);

        Assert.Equal(2, parsed.Edges.Count);
        ImplMapTest test = Assert.Single(parsed.Tests);
        Assert.Equal(new[] { "T:A.Alpha", "T:A.Beta" }, test.Exercises);
    }

    [Fact]
    public void Deserialize_MalformedJson_ThrowsInvalidDataException()
    {
        InvalidDataException exception = Assert.Throws<InvalidDataException>(() => ImplMap.Deserialize("{ \"schema\": "));

        Assert.Contains("not valid JSON", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Deserialize_NullLiteral_ThrowsInvalidDataException()
    {
        InvalidDataException exception = Assert.Throws<InvalidDataException>(() => ImplMap.Deserialize("null"));

        Assert.Contains("empty", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Deserialize_StructurallyInvalidDocument_ThrowsAndListsProblems()
    {
        ImplMapDocument document = ValidDocument();
        document.Schema = 2;
        string text = ImplMap.Serialize(document);

        InvalidDataException exception = Assert.Throws<InvalidDataException>(() => ImplMap.Deserialize(text));

        Assert.Contains("not well formed", exception.Message, StringComparison.Ordinal);
        Assert.Contains("schema is 2", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Deserialize_Null_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => ImplMap.Deserialize(null!));
    }

    [Fact]
    public void Normalize_SortsNodesEdgesTestsAndExercisesOrdinally()
    {
        ImplMapDocument document = new();
        document.Nodes.Add(new ImplMapNode { Id = "T:b" });
        document.Nodes.Add(new ImplMapNode { Id = "T:B" });
        document.Nodes.Add(new ImplMapNode { Id = "F:a" });
        document.Edges.Add(new ImplMapEdge { From = "T:b", Kind = "references", To = "T:a" });
        document.Edges.Add(new ImplMapEdge { From = "T:a", Kind = "references", To = "T:c" });
        document.Edges.Add(new ImplMapEdge { From = "T:a", Kind = "references", To = "T:B" });
        document.Edges.Add(new ImplMapEdge { From = "T:a", Kind = "inherits", To = "T:z" });
        document.Tests.Add(new ImplMapTest { Test = "N.b", Exercises = { "T:b", "T:a", "T:B" } });
        document.Tests.Add(new ImplMapTest { Test = "N.B" });
        document.Tests.Add(new ImplMapTest { Test = "N.a" });

        ImplMap.Normalize(document);

        Assert.Equal(new[] { "F:a", "T:B", "T:b" }, document.Nodes.Select(node => node.Id));
        Assert.Equal(
            new[]
            {
                "T:a inherits T:z",
                "T:a references T:B",
                "T:a references T:c",
                "T:b references T:a",
            },
            document.Edges.Select(edge => edge.From + " " + edge.Kind + " " + edge.To));
        Assert.Equal(new[] { "N.B", "N.a", "N.b" }, document.Tests.Select(test => test.Test));
        Assert.Equal(new[] { "T:B", "T:a", "T:b" }, document.Tests[2].Exercises);
    }

    [Fact]
    public void Validate_ValidDocument_ReportsNothing()
    {
        Assert.Empty(ImplMap.Validate(ValidDocument()));
    }

    [Fact]
    public void Validate_Null_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => ImplMap.Validate(null!));
    }

    [Theory]
    [InlineData("schema", "schema is 2; this build understands 1")]
    [InlineData("tool", "tool must start with 'codegraph/' and name the tool version")]
    [InlineData("source-path", "sources: not a canonical tracked source path: 'src/A\\Gamma.cs'")]
    [InlineData("source-oid", "sources: 'src/A/Beta.cs' is not a lowercase 40-hex blob OID")]
    [InlineData("node-duplicate", "nodes: duplicate id T:A.Alpha")]
    [InlineData("node-unsorted", "nodes: not sorted by id at T:A.Alpha")]
    [InlineData("node-file", "nodes: T:A.Beta names a file that is not in sources: 'src/A/Gone.cs'")]
    [InlineData("node-no-line", "nodes: type node T:A.Beta has no declaration line")]
    [InlineData("node-zero-line", "nodes: type node T:A.Beta has no declaration line")]
    [InlineData("node-no-visibility", "nodes: type node T:A.Beta has no visibility")]
    [InlineData("file-node-line", "nodes: file node F:src/A/Alpha.cs must not carry a line or visibility")]
    [InlineData("file-node-visibility", "nodes: file node F:src/A/Alpha.cs must not carry a line or visibility")]
    [InlineData("node-kind-mismatch", "nodes: T:T.AlphaTests does not match its kind 'file'")]
    [InlineData("node-kind-unknown", "nodes: unknown kind 'method' on T:T.AlphaTests")]
    [InlineData("edge-kind", "edges: unknown kind 'calls'")]
    [InlineData("edge-missing-node", "edges: T:T.AlphaTests -references-> T:A.Gone names a missing node")]
    [InlineData("edge-self", "edges: self edge on T:T.AlphaTests")]
    [InlineData("edge-duplicate", "edges: duplicate T:A.Beta -inherits-> T:A.Alpha")]
    [InlineData("edge-unsorted", "edges: not sorted by (from, kind, to) at T:A.Beta -inherits-> T:A.Alpha")]
    [InlineData("test-duplicate", "tests: duplicate test T.AlphaTests.Opens")]
    [InlineData("test-unsorted", "tests: not sorted by test name at T.AlphaTests.Closes")]
    [InlineData("test-file", "tests: T.AlphaTests.Opens names a file that is not in sources: 'tests/T/Gone.cs'")]
    [InlineData("test-missing-type", "tests: T.AlphaTests.Opens exercises a missing type node T:A.Gone")]
    [InlineData("test-exercises-unsorted", "tests: T.AlphaTests.Opens lists exercises out of order")]
    public void Validate_ReportsEachBrokenInvariantExactlyOnce(string mutation, string expected)
    {
        ImplMapDocument document = ValidDocument();
        Break(document, mutation);

        IReadOnlyList<string> problems = ImplMap.Validate(document);

        Assert.Equal(expected, Assert.Single(problems));
    }

    private static void Break(ImplMapDocument document, string mutation)
    {
        ImplMapNode Node(string id) => document.Nodes.Single(node => node.Id == id);

        switch (mutation)
        {
            case "schema":
                document.Schema = 2;
                break;

            case "tool":
                document.Tool = "other/1.0.0";
                break;

            case "source-path":
                document.Sources["src/A\\Gamma.cs"] = MapBuilder.Oid("gamma");
                break;

            case "source-oid":
                document.Sources[BetaFile] = document.Sources[BetaFile].ToUpperInvariant();
                break;

            case "node-duplicate":
            {
                ImplMapNode alpha = Node("T:A.Alpha");
                document.Nodes.Insert(
                    document.Nodes.IndexOf(alpha) + 1,
                    new ImplMapNode { Id = alpha.Id, Kind = alpha.Kind, File = alpha.File, Line = alpha.Line, Visibility = alpha.Visibility });
                break;
            }

            case "node-unsorted":
            {
                int alpha = document.Nodes.IndexOf(Node("T:A.Alpha"));
                int beta = document.Nodes.IndexOf(Node("T:A.Beta"));
                (document.Nodes[alpha], document.Nodes[beta]) = (document.Nodes[beta], document.Nodes[alpha]);
                break;
            }

            case "node-file":
                Node("T:A.Beta").File = "src/A/Gone.cs";
                break;

            case "node-no-line":
                Node("T:A.Beta").Line = null;
                break;

            case "node-zero-line":
                Node("T:A.Beta").Line = 0;
                break;

            case "node-no-visibility":
                Node("T:A.Beta").Visibility = " ";
                break;

            case "file-node-line":
                Node("F:" + AlphaFile).Line = 1;
                break;

            case "file-node-visibility":
                Node("F:" + AlphaFile).Visibility = "public";
                break;

            case "node-kind-mismatch":
                Node("T:T.AlphaTests").Kind = "file";
                break;

            case "node-kind-unknown":
                Node("T:T.AlphaTests").Kind = "method";
                break;

            case "edge-kind":
                document.Edges.Single(edge => edge.From == "T:T.AlphaTests").Kind = "calls";
                break;

            case "edge-missing-node":
                document.Edges.Single(edge => edge.From == "T:T.AlphaTests").To = "T:A.Gone";
                break;

            case "edge-self":
                document.Edges.Single(edge => edge.From == "T:T.AlphaTests").To = "T:T.AlphaTests";
                break;

            case "edge-duplicate":
            {
                ImplMapEdge first = document.Edges[0];
                document.Edges.Insert(1, new ImplMapEdge { From = first.From, Kind = first.Kind, To = first.To });
                break;
            }

            case "edge-unsorted":
                document.Edges.Reverse();
                break;

            case "test-duplicate":
            {
                ImplMapTest test = document.Tests[0];
                document.Tests.Add(new ImplMapTest { Test = test.Test, File = test.File, Exercises = test.Exercises.ToList() });
                break;
            }

            case "test-unsorted":
                document.Tests.Add(new ImplMapTest { Test = "T.AlphaTests.Closes", File = TestFile });
                break;

            case "test-file":
                document.Tests[0].File = "tests/T/Gone.cs";
                break;

            case "test-missing-type":
                document.Tests[0].Exercises.Add("T:A.Gone");
                break;

            case "test-exercises-unsorted":
                document.Tests[0].Exercises.Reverse();
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(mutation), mutation, "unknown mutation");
        }
    }
}

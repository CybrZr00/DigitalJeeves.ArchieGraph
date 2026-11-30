/*
 * Copyright (c) 2026 Leo Burbridge and Mark Perry
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DigitalJeeves.ArchieGraph;

/// <summary>
/// The committed artifact: a type-level structural map of the tracked C# files and project files,
/// in canonical JSON form.
/// </summary>
/// <remarks>
/// <para>
/// The document deliberately holds no Roslyn types. The tool's extraction step produces one of
/// these; the tests link this file (and <see cref="ManifestCheck"/> and <see cref="GitBlobs"/>)
/// into the test project and never load Roslyn.
/// </para>
/// <para>
/// Canonical form: <c>sources</c> is sorted ordinally by path, <c>nodes</c> by id, <c>edges</c> by
/// (from, kind, to), <c>tests</c> by test name; two-space indentation with one record per line;
/// LF line endings; no timestamps and no absolute paths. Running <c>emit</c> twice on the same
/// tree must produce byte-identical output.
/// </para>
/// </remarks>
public static class ImplMap
{
    /// <summary>The schema version this build writes and understands.</summary>
    /// <remarks>
    /// Still 1 after the move to discovery: the document shape did not change, only which paths can
    /// appear in it, so a map written by <c>codegraph/1.0.0</c> still validates.
    /// </remarks>
    public const int CurrentSchema = 1;

    /// <summary>The value of the document's <c>tool</c> field; bump it with the extraction rules.</summary>
    public const string ToolId = "codegraph/1.2.0";

    /// <summary>The node id of a named type, for example <c>T:Jackcess.Impl.TableImpl</c>.</summary>
    /// <param name="displayName">The type's display name, including its namespace.</param>
    /// <returns>The node id.</returns>
    public static string TypeNodeId(string displayName) => "T:" + displayName;

    /// <summary>The node id of a source file, for example <c>F:src/Jackcess/Impl/TableImpl.cs</c>.</summary>
    /// <param name="relativePath">The repository-relative, slash-separated path.</param>
    /// <returns>The node id.</returns>
    public static string FileNodeId(string relativePath) => "F:" + relativePath;

    /// <summary>The edge kinds the map records.</summary>
    public static readonly IReadOnlyList<string> EdgeKinds = new[] { "implements", "inherits", "references" };

    /// <summary>The node kinds the map records.</summary>
    public static readonly IReadOnlyList<string> NodeKinds = new[] { "file", "type" };

    /// <summary>Returns <c>true</c> when <paramref name="path"/> is a file kind the map tracks.</summary>
    /// <param name="path">A repository-relative, slash-separated path.</param>
    /// <returns>
    /// <c>true</c> for a canonical C# file or project/build file at any depth: <c>A.cs</c>,
    /// <c>docs/A.cs</c>, <c>src/A.csproj</c>, <c>Directory.Build.props</c>.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The old rule here was a <c>src/</c> or <c>tests/</c> prefix test, which pinned the tool to one
    /// repository layout. The rule now has one home, <see cref="SourceScope"/>, so the document, the
    /// git reads and the drift check cannot disagree about what a source file is.
    /// </para>
    /// <para>
    /// This deliberately takes no <see cref="SourceScope"/>: a map is well formed regardless of the
    /// current <c>codegraph.json</c>, and <c>exclude</c> globs stay a check-time concern. A map that
    /// listed a now-excluded file would otherwise stop parsing, instead of reporting drift.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static bool IsSourcePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return SourceScope.HasCanonicalPathShape(path) && SourceScope.IsTrackableFile(path);
    }

    /// <summary>Serializes a document to its canonical text.</summary>
    /// <param name="document">The document to write.</param>
    /// <returns>Canonical JSON with LF line endings and a trailing newline.</returns>
    public static string Serialize(ImplMapDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        StringBuilder text = new();
        text.Append("{\n");
        text.Append("  \"schema\": ").Append(document.Schema.ToString(CultureInfo.InvariantCulture)).Append(",\n");
        text.Append("  \"tool\": ").Append(Quote(document.Tool)).Append(",\n");

        text.Append("  \"sources\": {\n");
        WriteKeyed(text, document.Sources.OrderBy(pair => pair.Key, StringComparer.Ordinal));
        text.Append("  },\n");

        text.Append("  \"nodes\": [\n");
        WriteRecords(text, document.Nodes);
        text.Append("  ],\n");

        text.Append("  \"edges\": [\n");
        WriteRecords(text, document.Edges);
        text.Append("  ],\n");

        text.Append("  \"tests\": [\n");
        WriteRecords(text, document.Tests);
        text.Append("  ]\n");

        text.Append("}\n");
        return text.ToString();
    }

    /// <summary>Parses the canonical text and verifies the invariants every consumer relies on.</summary>
    /// <param name="json">The committed JSON.</param>
    /// <returns>The parsed document.</returns>
    /// <exception cref="InvalidDataException">The text is not a valid, canonical-shaped map.</exception>
    public static ImplMapDocument Deserialize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        ImplMapDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<ImplMapDocument>(json, ReadOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("the implementation map is not valid JSON: " + exception.Message, exception);
        }

        if (document == null)
        {
            throw new InvalidDataException("the implementation map is empty");
        }

        IReadOnlyList<string> problems = Validate(document);
        if (problems.Count > 0)
        {
            throw new InvalidDataException(
                "the implementation map is not well formed:" + Environment.NewLine
                + string.Join(Environment.NewLine, problems.Select(problem => "  " + problem)));
        }

        return document;
    }

    /// <summary>Returns every invariant violation in <paramref name="document"/>, in ordinal order.</summary>
    /// <param name="document">The document to inspect.</param>
    /// <returns>The problems; empty when the document is canonical and referentially closed.</returns>
    public static IReadOnlyList<string> Validate(ImplMapDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        List<string> problems = new();

        if (document.Schema != CurrentSchema)
        {
            problems.Add("schema is " + document.Schema + "; this build understands " + CurrentSchema);
        }

        if (string.IsNullOrWhiteSpace(document.Tool) || !document.Tool.StartsWith("codegraph/", StringComparison.Ordinal))
        {
            problems.Add("tool must start with 'codegraph/' and name the tool version");
        }

        foreach ((string path, string oid) in document.Sources)
        {
            if (!IsCanonicalSourcePath(path))
            {
                problems.Add("sources: not a canonical tracked source path: '" + path + "'");
            }

            if (!IsBlobOid(oid))
            {
                problems.Add("sources: '" + path + "' is not a lowercase 40-hex blob OID");
            }
        }

        HashSet<string> nodeIds = new(StringComparer.Ordinal);
        HashSet<string> typeIds = new(StringComparer.Ordinal);
        string? previousNode = null;
        foreach (ImplMapNode node in document.Nodes)
        {
            if (!nodeIds.Add(node.Id))
            {
                problems.Add("nodes: duplicate id " + node.Id);
            }

            if (previousNode != null && string.CompareOrdinal(previousNode, node.Id) > 0)
            {
                problems.Add("nodes: not sorted by id at " + node.Id);
            }

            previousNode = node.Id;

            if (!IsCanonicalSourcePath(node.File) || !document.Sources.ContainsKey(node.File))
            {
                problems.Add("nodes: " + node.Id + " names a file that is not in sources: '" + node.File + "'");
            }

            switch (node.Kind)
            {
                case "type" when node.Id.StartsWith("T:", StringComparison.Ordinal):
                    typeIds.Add(node.Id);
                    if (node.Line is null or < 1)
                    {
                        problems.Add("nodes: type node " + node.Id + " has no declaration line");
                    }

                    if (string.IsNullOrWhiteSpace(node.Visibility))
                    {
                        problems.Add("nodes: type node " + node.Id + " has no visibility");
                    }

                    break;

                case "file" when node.Id == FileNodeId(node.File):
                    if (node.Line != null || node.Visibility != null)
                    {
                        problems.Add("nodes: file node " + node.Id + " must not carry a line or visibility");
                    }

                    break;

                case "type":
                case "file":
                    problems.Add("nodes: " + node.Id + " does not match its kind '" + node.Kind + "'");
                    break;

                default:
                    problems.Add("nodes: unknown kind '" + node.Kind + "' on " + node.Id);
                    break;
            }
        }

        string? previousEdge = null;
        HashSet<string> edgeKeys = new(StringComparer.Ordinal);
        foreach (ImplMapEdge edge in document.Edges)
        {
            string key = edge.From + "\n" + edge.Kind + "\n" + edge.To;
            if (!edgeKeys.Add(key))
            {
                problems.Add("edges: duplicate " + edge.From + " -" + edge.Kind + "-> " + edge.To);
            }

            if (previousEdge != null && string.CompareOrdinal(previousEdge, key) > 0)
            {
                problems.Add("edges: not sorted by (from, kind, to) at " + edge.From + " -" + edge.Kind + "-> " + edge.To);
            }

            previousEdge = key;

            if (!EdgeKinds.Contains(edge.Kind, StringComparer.Ordinal))
            {
                problems.Add("edges: unknown kind '" + edge.Kind + "'");
            }

            if (!nodeIds.Contains(edge.From) || !nodeIds.Contains(edge.To))
            {
                problems.Add("edges: " + edge.From + " -" + edge.Kind + "-> " + edge.To + " names a missing node");
            }

            if (string.Equals(edge.From, edge.To, StringComparison.Ordinal))
            {
                problems.Add("edges: self edge on " + edge.From);
            }
        }

        string? previousTest = null;
        HashSet<string> testNames = new(StringComparer.Ordinal);
        foreach (ImplMapTest test in document.Tests)
        {
            if (!testNames.Add(test.Test))
            {
                problems.Add("tests: duplicate test " + test.Test);
            }

            if (previousTest != null && string.CompareOrdinal(previousTest, test.Test) > 0)
            {
                problems.Add("tests: not sorted by test name at " + test.Test);
            }

            previousTest = test.Test;

            if (!IsCanonicalSourcePath(test.File) || !document.Sources.ContainsKey(test.File))
            {
                problems.Add("tests: " + test.Test + " names a file that is not in sources: '" + test.File + "'");
            }

            string? previousExercise = null;
            foreach (string exercise in test.Exercises)
            {
                if (!typeIds.Contains(exercise))
                {
                    problems.Add("tests: " + test.Test + " exercises a missing type node " + exercise);
                }

                if (previousExercise != null && string.CompareOrdinal(previousExercise, exercise) > 0)
                {
                    problems.Add("tests: " + test.Test + " lists exercises out of order");
                }

                previousExercise = exercise;
            }
        }

        return problems;
    }

    /// <summary>Returns the source-file paths of the map, ordinal by path.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The paths.</returns>
    public static IReadOnlyList<string> SourcePaths(ImplMapDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Sources.Keys.OrderBy(path => path, StringComparer.Ordinal).ToList();
    }

    /// <summary>Sorts every collection into canonical order, in place.</summary>
    /// <param name="document">The document to normalise.</param>
    public static void Normalize(ImplMapDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        document.Nodes.Sort(static (left, right) => string.CompareOrdinal(left.Id, right.Id));
        document.Edges.Sort(static (left, right) =>
        {
            int byFrom = string.CompareOrdinal(left.From, right.From);
            if (byFrom != 0)
            {
                return byFrom;
            }

            int byKind = string.CompareOrdinal(left.Kind, right.Kind);
            return byKind != 0 ? byKind : string.CompareOrdinal(left.To, right.To);
        });
        document.Tests.Sort(static (left, right) => string.CompareOrdinal(left.Test, right.Test));
        foreach (ImplMapTest test in document.Tests)
        {
            test.Exercises.Sort(StringComparer.Ordinal);
        }
    }

    /// <summary>Returns <c>true</c> when <paramref name="path"/> may appear in the map.</summary>
    /// <param name="path">The candidate path.</param>
    /// <returns><c>true</c> for a relative, slash-separated, tracked source or project file path.</returns>
    /// <remarks>
    /// Every shape rule the old version had is kept: no rooted path, no backslash, no <c>./</c>,
    /// <c>../</c> or <c>//</c>, because a map entry must not be able to name a file outside the
    /// repository. What widened is only which file kinds qualify: project and build files are
    /// tracked now, so <c>src/A/A.csproj</c> is a legal source.
    /// </remarks>
    public static bool IsCanonicalSourcePath(string path)
    {
        if (string.IsNullOrEmpty(path) || !SourceScope.HasCanonicalPathShape(path))
        {
            return false;
        }

        return SourceScope.IsTrackableFile(path);
    }

    /// <summary>Returns <c>true</c> when <paramref name="oid"/> is a lowercase 40-hex git blob OID.</summary>
    /// <param name="oid">The candidate.</param>
    /// <returns><c>true</c> for a sha1 object id.</returns>
    public static bool IsBlobOid(string oid)
    {
        if (string.IsNullOrEmpty(oid) || oid.Length != 40)
        {
            return false;
        }

        foreach (char character in oid)
        {
            if (character is (>= '0' and <= '9') or (>= 'a' and <= 'f'))
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static void WriteKeyed(StringBuilder text, IEnumerable<KeyValuePair<string, string>> map)
    {
        List<KeyValuePair<string, string>> entries = map.ToList();
        for (int index = 0; index < entries.Count; index++)
        {
            text.Append("    ").Append(Quote(entries[index].Key)).Append(": ")
                .Append(Quote(entries[index].Value));
            text.Append(index + 1 < entries.Count ? ",\n" : "\n");
        }
    }

    private static void WriteRecords<T>(StringBuilder text, IReadOnlyList<T> records)
    {
        for (int index = 0; index < records.Count; index++)
        {
            text.Append("    ").Append(JsonSerializer.Serialize(records[index], RecordOptions));
            text.Append(index + 1 < records.Count ? ",\n" : "\n");
        }
    }

    private static string Quote(string value) => JsonSerializer.Serialize(value, RecordOptions);

    private static readonly JsonSerializerOptions RecordOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}

/// <summary>One node of the map: a named type, or a source file that owns types.</summary>
public sealed class ImplMapNode
{
    /// <summary>The node id: <c>T:Namespace.Type</c> or <c>F:src/path/File.cs</c>.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary><c>type</c> or <c>file</c>.</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "type";

    /// <summary>The repository-relative source file that declares the type.</summary>
    [JsonPropertyName("file")]
    public string File { get; set; } = "";

    /// <summary>The 1-based declaration line; absent on a file node.</summary>
    [JsonPropertyName("line")]
    public int? Line { get; set; }

    /// <summary>The declared accessibility; absent on a file node.</summary>
    [JsonPropertyName("visibility")]
    public string? Visibility { get; set; }
}

/// <summary>One directed, distinct type-to-type relation.</summary>
public sealed class ImplMapEdge
{
    /// <summary>The owning type's node id.</summary>
    [JsonPropertyName("from")]
    public string From { get; set; } = "";

    /// <summary><c>references</c>, <c>implements</c> or <c>inherits</c>.</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";

    /// <summary>The referenced type's node id.</summary>
    [JsonPropertyName("to")]
    public string To { get; set; } = "";
}

/// <summary>
/// One fixture-style test method and the source types its body names. These are hints, not
/// coverage: a test that reaches a type only through a fixture or reflection names nothing here.
/// </summary>
public sealed class ImplMapTest
{
    /// <summary>The fully qualified method name, for example <c>Jackcess.Tests.TableTests.Open</c>.</summary>
    [JsonPropertyName("test")]
    public string Test { get; set; } = "";

    /// <summary>The repository-relative file that declares the test.</summary>
    [JsonPropertyName("file")]
    public string File { get; set; } = "";

    /// <summary>The source type node ids the test body names, ordinal.</summary>
    [JsonPropertyName("exercises")]
    public List<string> Exercises { get; set; } = new();
}

/// <summary>The parsed contents of the map document.</summary>
public sealed class ImplMapDocument
{
    /// <summary>The schema version; see <see cref="ImplMap.CurrentSchema"/>.</summary>
    [JsonPropertyName("schema")]
    public int Schema { get; set; } = ImplMap.CurrentSchema;

    /// <summary>The tool and extraction version that wrote the document.</summary>
    [JsonPropertyName("tool")]
    public string Tool { get; set; } = ImplMap.ToolId;

    /// <summary>
    /// The contract: every tracked source and project file mapped to its git blob OID, so a stale
    /// map is detectable without reading a single source file.
    /// </summary>
    [JsonPropertyName("sources")]
    public SortedDictionary<string, string> Sources { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Type and file nodes, ordinal by id.</summary>
    [JsonPropertyName("nodes")]
    public List<ImplMapNode> Nodes { get; set; } = new();

    /// <summary>Distinct type-to-type edges, ordinal by (from, kind, to).</summary>
    [JsonPropertyName("edges")]
    public List<ImplMapEdge> Edges { get; set; } = new();

    /// <summary>Fixture-style tests and the source types they name, ordinal by test name.</summary>
    [JsonPropertyName("tests")]
    public List<ImplMapTest> Tests { get; set; } = new();
}

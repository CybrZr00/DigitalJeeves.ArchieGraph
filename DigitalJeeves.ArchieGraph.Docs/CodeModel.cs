namespace DigitalJeeves.ArchieGraph.Docs;

/// <summary>A type as the documents see it: the map's node joined with its facts.</summary>
public sealed record ModelType(
    string Id,
    string Name,
    string Namespace,
    string Project,
    string Kind,
    string? Role,
    string? Summary,
    string File,
    int Line,
    string Visibility,
    IReadOnlyList<string> Members,
    bool IsTest);

/// <summary>A dependency between two groups, with the number of type-level edges behind it.</summary>
public sealed record GroupEdge(string From, string To, int Count);

/// <summary>
/// The joined view of a scan: types with their projects, the edges between them, the tests that name
/// them, and the methods with the calls they make.
/// </summary>
public sealed class CodeModel
{
    private static readonly IReadOnlyList<string> Nothing = [];

    private readonly Dictionary<string, ModelType> _types;
    private readonly Dictionary<string, List<string>> _incoming = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _outgoing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _tests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FactsMethod> _methods;

    private CodeModel(
        RepositorySnapshot snapshot,
        IReadOnlyList<ProjectInfo> projects,
        Dictionary<string, ModelType> types,
        IReadOnlyList<ImplMapEdge> edges)
    {
        Snapshot = snapshot;
        Projects = projects;
        _types = types;
        Types = types.Values.OrderBy(type => type.Id, StringComparer.Ordinal).ToList();
        Edges = edges;

        foreach (ImplMapEdge edge in edges)
        {
            Append(_outgoing, edge.From, edge.To);
            Append(_incoming, edge.To, edge.From);
        }

        foreach (ImplMapTest test in snapshot.Map.Tests)
        {
            foreach (string exercised in test.Exercises)
            {
                Append(_tests, exercised, test.Test);
            }
        }

        _methods = snapshot.Facts.Methods
            .Where(method => !IsExcluded(method.Project, projects, snapshot.Projects))
            .GroupBy(method => method.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        Methods = _methods.Values.OrderBy(method => method.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>The scan this model was built from.</summary>
    public RepositorySnapshot Snapshot { get; }

    /// <summary>The projects the document covers.</summary>
    public IReadOnlyList<ProjectInfo> Projects { get; }

    /// <summary>The types of those projects, ordinal by id.</summary>
    public IReadOnlyList<ModelType> Types { get; }

    /// <summary>The map's edges between those types.</summary>
    public IReadOnlyList<ImplMapEdge> Edges { get; }

    /// <summary>The methods of those projects, ordinal by id.</summary>
    public IReadOnlyList<FactsMethod> Methods { get; }

    /// <summary>The types of projects that are not tests.</summary>
    public IEnumerable<ModelType> SourceTypes => Types.Where(type => !type.IsTest);

    /// <summary>Joins a scan, leaving out the projects the caller excluded.</summary>
    public static CodeModel Build(RepositorySnapshot snapshot, IEnumerable<string>? excludedProjects = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        HashSet<string> excluded = new(excludedProjects ?? [], StringComparer.OrdinalIgnoreCase);
        List<ProjectInfo> projects = snapshot.Projects.Where(project => !excluded.Contains(project.Path)).ToList();

        Dictionary<string, FactsType> facts = snapshot.Facts.Types
            .GroupBy(type => type.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        Dictionary<string, ProjectInfo> byPath = snapshot.Projects
            .ToDictionary(project => project.Path, StringComparer.OrdinalIgnoreCase);

        // Longest directory first, so a project nested inside another claims its own files.
        List<(string Directory, ProjectInfo Project)> directories = snapshot.Projects
            .Select(project => (Directory: DirectoryOf(project.Path), Project: project))
            .OrderByDescending(entry => entry.Directory.Length)
            .ToList();

        Dictionary<string, ModelType> types = new(StringComparer.Ordinal);
        foreach (ImplMapNode node in snapshot.Map.Nodes.Where(node => node.Kind == "type"))
        {
            FactsType? described = facts.GetValueOrDefault(node.Id);
            ProjectInfo? project = described != null && byPath.TryGetValue(described.Project, out ProjectInfo? named)
                ? named
                : directories.FirstOrDefault(entry => node.File.StartsWith(entry.Directory, StringComparison.OrdinalIgnoreCase)).Project;
            if (project == null || excluded.Contains(project.Path))
            {
                continue;
            }

            (string space, string name) = described != null
                ? (described.Namespace, described.Name)
                : Split(node.Id[2..]);
            types[node.Id] = new ModelType(
                node.Id,
                name,
                space,
                project.Path,
                described?.Kind ?? "type",
                described?.Role,
                described?.Summary,
                node.File,
                node.Line ?? 1,
                node.Visibility ?? "default",
                described?.Members ?? [],
                project.IsTest);
        }

        List<ImplMapEdge> edges = snapshot.Map.Edges
            .Where(edge => types.ContainsKey(edge.From) && types.ContainsKey(edge.To))
            .ToList();
        return new CodeModel(snapshot, projects, types, edges);
    }

    /// <summary>The type with this id, or <c>null</c>.</summary>
    public ModelType? Type(string? id) => id == null ? null : _types.GetValueOrDefault(id);

    /// <summary>The method with this id, or <c>null</c>.</summary>
    public FactsMethod? Method(string? id) => id == null ? null : _methods.GetValueOrDefault(id);

    /// <summary>The project with this path, or <c>null</c>.</summary>
    public ProjectInfo? Project(string path) =>
        Projects.FirstOrDefault(project => string.Equals(project.Path, path, StringComparison.OrdinalIgnoreCase));

    /// <summary>The ids of types that use this one.</summary>
    public IReadOnlyList<string> Incoming(string id) => _incoming.TryGetValue(id, out List<string>? found) ? found : Nothing;

    /// <summary>The ids of types this one uses.</summary>
    public IReadOnlyList<string> Outgoing(string id) => _outgoing.TryGetValue(id, out List<string>? found) ? found : Nothing;

    /// <summary>The tests whose body names this type.</summary>
    public IReadOnlyList<string> TestsNaming(string id) => _tests.TryGetValue(id, out List<string>? found) ? found : Nothing;

    /// <summary>How many types outside test projects use this one.</summary>
    public int SourceFanIn(string id) => Incoming(id).Distinct().Count(from => Type(from) is { IsTest: false });

    /// <summary>Type-level dependencies rolled up to projects, ordinal.</summary>
    public IReadOnlyList<GroupEdge> ProjectEdges(bool includeTests)
    {
        return Roll(type => type.Project, includeTests);
    }

    /// <summary>Type-level dependencies rolled up to namespaces, ordinal. A blank namespace reads "(global)".</summary>
    public IReadOnlyList<GroupEdge> NamespaceEdges(bool includeTests)
    {
        return Roll(type => type.Namespace.Length == 0 ? "(global)" : type.Namespace, includeTests);
    }

    private List<GroupEdge> Roll(Func<ModelType, string> group, bool includeTests)
    {
        return Edges
            .Select(edge => (From: _types[edge.From], To: _types[edge.To]))
            .Where(pair => includeTests || (!pair.From.IsTest && !pair.To.IsTest))
            .Select(pair => (From: group(pair.From), To: group(pair.To)))
            .Where(pair => pair.From != pair.To)
            .GroupBy(pair => pair)
            .Select(found => new GroupEdge(found.Key.From, found.Key.To, found.Count()))
            .OrderBy(edge => edge.From, StringComparer.Ordinal)
            .ThenBy(edge => edge.To, StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsExcluded(string project, IReadOnlyList<ProjectInfo> kept, IReadOnlyList<ProjectInfo> all)
    {
        return all.Any(candidate => string.Equals(candidate.Path, project, StringComparison.OrdinalIgnoreCase))
            && !kept.Any(candidate => string.Equals(candidate.Path, project, StringComparison.OrdinalIgnoreCase));
    }

    private static void Append(Dictionary<string, List<string>> map, string key, string value)
    {
        if (!map.TryGetValue(key, out List<string>? list))
        {
            map[key] = list = new List<string>();
        }

        list.Add(value);
    }

    private static string DirectoryOf(string projectPath)
    {
        int slash = projectPath.LastIndexOf('/');
        return slash < 0 ? "" : projectPath[..(slash + 1)];
    }

    /// <summary>Splits <c>A.B.Outer&lt;X.Y&gt;</c> at the last dot outside angle brackets.</summary>
    internal static (string Namespace, string Name) Split(string display)
    {
        int depth = 0;
        for (int index = display.Length - 1; index >= 0; index--)
        {
            switch (display[index])
            {
                case '>':
                    depth++;
                    break;
                case '<':
                    depth--;
                    break;
                case '.' when depth == 0:
                    return (display[..index], display[(index + 1)..]);
            }
        }

        return ("", display);
    }
}

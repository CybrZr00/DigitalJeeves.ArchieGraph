namespace DigitalJeeves.ArchieGraph.Docs;

/// <summary>Everything read from a repository and its last scan.</summary>
/// <param name="Root">The repository root.</param>
/// <param name="Name">The solution name, or the folder name when there isn't one solution.</param>
/// <param name="Commit">The short id of HEAD, empty when there is no commit.</param>
/// <param name="Map">The map from the last scan.</param>
/// <param name="Facts">The facts from the last scan.</param>
/// <param name="Projects">The discovered projects.</param>
/// <param name="ChangedFiles">Files that differ from the ones the scan read.</param>
public sealed record RepositorySnapshot(
    string Root,
    string Name,
    string Commit,
    ImplMapDocument Map,
    FactsDocument Facts,
    IReadOnlyList<ProjectInfo> Projects,
    int ChangedFiles)
{
    /// <summary>Where a scan keeps its output, relative to the repository root.</summary>
    public const string MapPath = ".codegraph/map.json";

    /// <summary>The facts file of a scan, relative to the repository root.</summary>
    public const string FactsPath = ".codegraph/facts.json";

    /// <summary>Whether <see cref="Load"/> has a scan to read.</summary>
    public static bool HasScan(string root)
    {
        return File.Exists(Resolve(root, MapPath)) && File.Exists(Resolve(root, FactsPath));
    }

    /// <summary>
    /// Reads the last scan of a repository, covering the projects that scan loaded under the
    /// configuration it was given.
    /// </summary>
    /// <param name="root">The repository root.</param>
    /// <exception cref="InvalidOperationException">The repository has not been scanned.</exception>
    /// <exception cref="InvalidDataException">The scan or the configuration cannot be read.</exception>
    public static RepositorySnapshot Load(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (!HasScan(root))
        {
            throw new InvalidOperationException("this repository has not been scanned yet");
        }

        ImplMapDocument map = ImplMap.Deserialize(File.ReadAllText(Resolve(root, MapPath)));
        // Qualified because the record has a property of the same name.
        FactsDocument facts = DigitalJeeves.ArchieGraph.Facts.Deserialize(File.ReadAllText(Resolve(root, FactsPath)));

        // A configuration that has since been removed no longer narrows anything.
        string? config = facts.Config != null && File.Exists(Resolve(root, facts.Config)) ? facts.Config : null;
        SourceScope scope = SourceScope.Load(root, config);
        DiscoveryResult discovery = ProjectDiscovery.Discover(root, scope);
        List<DiscoveredProject> scanned = facts.Projects.Count == 0
            ? discovery.Projects.ToList()
            : facts.Projects
                .Where(path => File.Exists(Resolve(root, path)))
                .Select(path => discovery.Projects.FirstOrDefault(project =>
                        string.Equals(project.RelativePath, path, StringComparison.OrdinalIgnoreCase))
                    ?? ProjectDiscovery.Classify(root, path, scope))
                .ToList();

        GitProcessResult head = GitProcess.Run(root, "rev-parse", "--short", "HEAD");
        string name = discovery.Solutions.Count == 1
            ? Path.GetFileNameWithoutExtension(discovery.Solutions[0])
            : new DirectoryInfo(root).Name;

        return new RepositorySnapshot(
            root,
            name,
            head.ExitCode == 0 ? head.Output.Trim() : "",
            map,
            facts,
            ProjectCatalog.Read(root, scanned),
            ManifestCheck.Compare(map, GitBlobs.WorkingTree(root, scope), null, scope).Count);
    }

    private static string Resolve(string root, string relative)
    {
        return Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
    }
}

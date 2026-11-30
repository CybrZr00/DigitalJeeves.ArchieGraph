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
using System.Diagnostics;
using System.Text;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.MSBuild;

namespace DigitalJeeves.ArchieGraph;

/// <summary>One call site found by <c>codegraph callers</c>.</summary>
/// <param name="Depth">1 for a direct caller, 2 for a caller of a caller, and so on.</param>
/// <param name="File">The repository-relative file holding the call site.</param>
/// <param name="Line">The 1-based line of the call site.</param>
/// <param name="Caller">The display string of the calling symbol.</param>
/// <param name="Member">The display string of the member being called.</param>
public sealed record CallerSite(int Depth, string File, int Line, string Caller, string Member);

/// <summary>What one <c>emit</c> produced, including the numbers the acceptance gate records.</summary>
/// <param name="Document">The map to serialize.</param>
/// <param name="Duration">Wall time from project load to the finished document.</param>
/// <param name="TypeNodes">Type nodes.</param>
/// <param name="FileNodes">File nodes.</param>
/// <param name="AllEdges">Distinct edges before the cross-file filter.</param>
/// <param name="CrossFileEdges">Distinct edges kept by default.</param>
/// <param name="Tests">Fixture-style test methods.</param>
/// <param name="TestsWithTypes">Tests that name at least one mapped source type.</param>
/// <param name="TestTypePairs">Test to type attributions.</param>
/// <param name="CompilationErrors">Compilation errors across the scoped projects.</param>
/// <param name="CompilationErrorSamples">The first few error messages, for the refusal path.</param>
/// <param name="WorkspaceFailures">MSBuild workspace diagnostics and the projects that failed to load.</param>
/// <param name="TypesPerProject">Type nodes per loaded project, keyed by the repository-relative project path.</param>
/// <param name="PhaseSeconds">Wall seconds per extraction phase, for the measurement gate.</param>
public sealed record EmitResult(
    ImplMapDocument Document,
    TimeSpan Duration,
    int TypeNodes,
    int FileNodes,
    int AllEdges,
    int CrossFileEdges,
    int Tests,
    int TestsWithTypes,
    int TestTypePairs,
    int CompilationErrors,
    IReadOnlyList<string> CompilationErrorSamples,
    IReadOnlyList<string> WorkspaceFailures,
    IReadOnlyDictionary<string, int> TypesPerProject,
    IReadOnlyDictionary<string, double> PhaseSeconds);

/// <summary>What <see cref="CodeGraphSession.OpenAsync"/> may be told to do.</summary>
/// <param name="Tfm">
/// The target framework to keep when a project targets several, or <c>null</c> (the default) to keep
/// each project's highest. It is a preference, not a requirement: a project that does not target it
/// keeps its highest framework and records a warning.
/// </param>
/// <param name="Restore">
/// Whether a project with no <c>obj/project.assets.json</c> may be restored with
/// <c>dotnet restore</c> before loading. <c>false</c> turns the missing assets into an error instead,
/// which is what <c>--no-restore</c> asks for.
/// </param>
public sealed record SessionOptions(string? Tfm = null, bool Restore = true);

/// <summary>
/// A loaded Roslyn view of the discovered projects, with one target framework chosen per project.
/// </summary>
/// <remarks>
/// <para>
/// The projects come from <see cref="ProjectDiscovery"/>, so nothing here names a repository layout.
/// A multi-target <c>.csproj</c> loads once per target framework (<c>Lib(net10.0)</c>,
/// <c>Lib(net48)</c>). Keeping both halves doubles every node and duplicates every caller, so the
/// variants of one project file are grouped and exactly one is kept: the one whose suffix matches
/// <see cref="SessionOptions.Tfm"/> when the caller named a framework, otherwise the highest by
/// <see cref="TargetFrameworkName.Compare"/>. A single-target project carries no suffix and is left
/// alone, because requiring a suffix would silently drop every single-target project, tests included.
/// </para>
/// <para>
/// A project that fails to load is recorded in <see cref="WorkspaceFailures"/> and the run continues;
/// one broken project in a monorepo must not stop the map for the rest. Only loading nothing at all
/// is an error.
/// </para>
/// </remarks>
public sealed class CodeGraphSession : IDisposable
{
    /// <summary>The NuGet assets file MSBuild needs before a project can be loaded.</summary>
    private const string AssetsRelativePath = "obj/project.assets.json";

    private readonly MSBuildWorkspace _workspace;
    private readonly string _root;
    private readonly IReadOnlyList<DiscoveredProject> _projects;
    private readonly IReadOnlyList<DiscoveredProject> _loadedProjects;
    private readonly Dictionary<string, Compilation> _compilations = new(StringComparer.Ordinal);

    private CodeGraphSession(
        MSBuildWorkspace workspace,
        string root,
        Solution solution,
        IReadOnlyList<DiscoveredProject> projects,
        IReadOnlyList<DiscoveredProject> loadedProjects,
        IReadOnlyList<DiscoveredProject> restoredProjects,
        IReadOnlyList<DiscoveredProject> missingAssets,
        IReadOnlyList<string> failures,
        double loadSeconds)
    {
        _workspace = workspace;
        _root = root;
        _projects = projects;
        _loadedProjects = loadedProjects;
        RestoredProjects = restoredProjects;
        ProjectsMissingAssets = missingAssets;
        Solution = solution;
        WorkspaceFailures = failures;
        LoadSeconds = loadSeconds;
    }

    /// <summary>The solution after the target-framework and project-scope filters.</summary>
    public Solution Solution { get; }

    /// <summary>Seconds spent from <see cref="OpenAsync"/> entry to the filtered solution.</summary>
    public double LoadSeconds { get; }

    /// <summary>
    /// MSBuild workspace diagnostics and one entry per project that could not be loaded. Most of the
    /// entries are expected noise from removed projects; a load failure is worth reading.
    /// </summary>
    public IReadOnlyList<string> WorkspaceFailures { get; }

    /// <summary>
    /// The warnings this load produced, in the order they happened: the MSBuild diagnostics, the
    /// projects that failed to load, and each requested framework that no variant of a project targets.
    /// </summary>
    /// <remarks>
    /// It is the same list as <see cref="WorkspaceFailures"/>, under the name a caller that only prints
    /// what went wrong would look for.
    /// </remarks>
    public IReadOnlyList<string> Warnings => WorkspaceFailures;

    /// <summary>The discovered projects that actually loaded, ordinal by repository-relative path.</summary>
    public IReadOnlyList<DiscoveredProject> Projects => _loadedProjects;

    /// <summary>
    /// The discovered projects whose <c>obj/project.assets.json</c> was missing and which the automatic
    /// restore was run for, ordinal by path. Empty when nothing needed restoring.
    /// </summary>
    public IReadOnlyList<DiscoveredProject> RestoredProjects { get; }

    /// <summary>
    /// The discovered projects whose <c>obj/project.assets.json</c> was still missing after the restore
    /// attempt, ordinal by path. Empty when every project has assets.
    /// </summary>
    public IReadOnlyList<DiscoveredProject> ProjectsMissingAssets { get; }

    /// <summary>Loads the discovered projects, restoring missing assets and choosing one framework each.</summary>
    /// <param name="root">The repository root, absolute.</param>
    /// <param name="projects">The projects <see cref="ProjectDiscovery"/> found, with their roles.</param>
    /// <param name="options">The framework preference and the restore policy; the defaults are auto-select and restore.</param>
    /// <returns>The loaded session; dispose it when the query is finished.</returns>
    /// <exception cref="ArgumentException"><paramref name="root"/> is null or blank.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="projects"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// No project was discovered, a project has no <c>obj/project.assets.json</c> and restoring is not
    /// allowed, <c>dotnet restore</c> failed, or no project could be loaded at all.
    /// </exception>
    public static async Task<CodeGraphSession> OpenAsync(
        string root,
        IReadOnlyList<DiscoveredProject> projects,
        SessionOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(projects);
        options ??= new SessionOptions();

        if (projects.Count == 0)
        {
            throw new InvalidOperationException(
                "no projects were discovered; run `codegraph --list-projects` to see what discovery found "
                + "and which globs, if any, excluded everything");
        }

        string fullRoot = Path.GetFullPath(root);
        Stopwatch load = Stopwatch.StartNew();

        List<string> failures = new();
        List<ScopedProject> scoped = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (DiscoveredProject project in projects)
        {
            string absolute = Path.GetFullPath(
                Path.Combine(fullRoot, project.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!seen.Add(absolute))
            {
                continue;
            }

            scoped.Add(new ScopedProject(project, absolute));
        }

        scoped.Sort(static (left, right) =>
            string.CompareOrdinal(left.Discovered.RelativePath, right.Discovered.RelativePath));

        List<ScopedProject> present = new();
        foreach (ScopedProject project in scoped)
        {
            if (File.Exists(project.AbsolutePath))
            {
                present.Add(project);
            }
            else
            {
                failures.Add("project not found on disk: " + project.Discovered.RelativePath);
            }
        }

        RestoreOutcome restored = RestoreMissingAssets(fullRoot, present, options.Restore);

        if (!MSBuildLocator.IsRegistered)
        {
            MSBuildLocator.RegisterDefaults();
        }

        HashSet<string> scopedPaths = new(present.Select(project => project.AbsolutePath), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> properties = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Configuration"] = "Release",
        };

        MSBuildWorkspace workspace = MSBuildWorkspace.Create(properties);
        workspace.RegisterWorkspaceFailedHandler(
            eventArgs => failures.Add(
                eventArgs.Diagnostic.Kind + ": " + eventArgs.Diagnostic.Message));

        try
        {
            // A project that fails to load is a warning, not the end of the run: one broken project in
            // a monorepo must not cost the whole map.
            foreach (ScopedProject project in present)
            {
                try
                {
                    await workspace.OpenProjectAsync(project.AbsolutePath).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    failures.Add("could not load " + project.Discovered.RelativePath + ": " + exception.Message);
                }
            }
        }
        catch
        {
            workspace.Dispose();
            throw;
        }

        Solution solution = workspace.CurrentSolution;

        // 1. Keep one target-framework variant per project file, and only the projects discovery chose.
        //    A referenced project that discovery did not select (a tool or a sample the scope excluded)
        //    is not part of the map: it is removed here so none of its types can leak into the graph.
        List<Project> keep = new();
        List<Project> drop = new();
        foreach (Project project in solution.Projects)
        {
            if (project.FilePath != null && scopedPaths.Contains(Path.GetFullPath(project.FilePath)))
            {
                keep.Add(project);
            }
            else
            {
                drop.Add(project);
            }
        }

        drop.AddRange(ChooseVariants(keep, options.Tfm, failures));
        foreach (Project project in drop)
        {
            solution = solution.RemoveProject(project.Id);
        }

        if (!solution.Projects.Any())
        {
            workspace.Dispose();
            StringBuilder message = new("no projects could be loaded from the discovered set");
            if (failures.Count > 0)
            {
                message.Append(':').Append(Environment.NewLine);
                foreach (string failure in failures.Take(10))
                {
                    message.Append("  ").Append(failure).Append(Environment.NewLine);
                }
            }

            message.Append("run `codegraph --list-projects` to see what discovery found");
            throw new InvalidOperationException(message.ToString());
        }

        // The projects that are actually part of the map, ordinal by path: everything discovery asked
        // for that survived the load and the one-variant-per-project choice.
        HashSet<string> loadedRelative = new(StringComparer.OrdinalIgnoreCase);
        foreach (Project project in solution.Projects)
        {
            if (project.FilePath != null)
            {
                loadedRelative.Add(SourceScope.Relative(fullRoot, project.FilePath));
            }
        }

        List<DiscoveredProject> loadedProjects = scoped
            .Select(project => project.Discovered)
            .Where(project => loadedRelative.Contains(project.RelativePath))
            .ToList();

        CodeGraphSession session = new(
            workspace,
            fullRoot,
            solution,
            projects,
            loadedProjects,
            restored.Restored,
            restored.Missing,
            failures,
            load.Elapsed.TotalSeconds);
        foreach (Project project in solution.Projects)
        {
            Compilation? compilation = await project.GetCompilationAsync().ConfigureAwait(false);
            if (compilation != null && project.FilePath != null)
            {
                session._compilations[Path.GetFullPath(project.FilePath)] = compilation;
            }
        }

        return session;
    }

    /// <summary>
    /// The framework a caller falls back to when it names none. Empty means "let discovery choose each
    /// project's highest", which is what <see cref="SessionOptions"/> already does by default.
    /// </summary>
    /// <remarks>
    /// TRANSITIONAL: this member and the two overloads below exist only while a caller still on the
    /// pre-discovery signatures compiles against this file; they are removed as soon as that caller
    /// moves to <see cref="OpenAsync(string, IReadOnlyList{DiscoveredProject}, SessionOptions?)"/> and
    /// <c>EmitAsync(CodeGraphSession, string, SourceScope, bool)</c>. Nothing new should call them.
    /// </remarks>
    public const string DefaultTfm = "";

    /// <summary>
    /// Discovers the projects of <paramref name="root"/> and opens them, for a caller that does not run
    /// discovery itself.
    /// </summary>
    /// <param name="root">The repository root, absolute.</param>
    /// <param name="tfm">A framework to keep where a project targets several; blank means auto-select.</param>
    /// <returns>The loaded session, to be disposed when the query is finished.</returns>
    /// <remarks>TRANSITIONAL: prefer passing the <see cref="DiscoveredProject"/> list Program discovery produced.</remarks>
    public static Task<CodeGraphSession> OpenAsync(string root, string tfm)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        SourceScope scope = SourceScope.Load(root);
        return OpenAsync(
            root,
            ProjectDiscovery.Discover(root, scope).Projects,
            new SessionOptions(string.IsNullOrWhiteSpace(tfm) ? null : tfm));
    }

    /// <summary>Returns the scoped projects with their compilations, ordinal by project path.</summary>
    /// <returns>The loaded project pairs.</returns>
    public IReadOnlyList<(Project Project, Compilation Compilation)> GetCompilations()
    {
        List<(Project, Compilation)> compilations = new();
        foreach (Project project in Solution.Projects)
        {
            if (project.FilePath != null
                && _compilations.TryGetValue(Path.GetFullPath(project.FilePath), out Compilation? compilation))
            {
                compilations.Add((project, compilation));
            }
        }

        compilations.Sort(static (left, right) =>
        {
            int byFile = string.CompareOrdinal(left.Item1.FilePath ?? "", right.Item1.FilePath ?? "");
            return byFile != 0 ? byFile : string.CompareOrdinal(left.Item1.Name, right.Item1.Name);
        });

        return compilations;
    }

    /// <summary>
    /// Returns <c>true</c> when discovery classified <paramref name="project"/> as a test project.
    /// </summary>
    /// <param name="project">A project from <see cref="Solution"/>.</param>
    /// <returns><c>true</c> for a test project, and <c>false</c> for a source project or an unknown project.</returns>
    /// <remarks>
    /// The role comes from discovery, never from where the project file happens to live: a test project
    /// may sit anywhere, and a project in a directory called <c>tests</c> may be ordinary source.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    public bool IsTestProject(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (project.FilePath == null)
        {
            return false;
        }

        string relative = SourceScope.Relative(_root, project.FilePath);
        foreach (DiscoveredProject discovered in _projects)
        {
            if (string.Equals(discovered.RelativePath, relative, StringComparison.OrdinalIgnoreCase))
            {
                return discovered.IsTest;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <paramref name="path"/> relative to <paramref name="root"/>, slash-separated.
    /// </summary>
    /// <param name="root">The repository root.</param>
    /// <param name="path">An absolute path.</param>
    /// <returns>The relative path, or the slash-normalised input when it is not under the root.</returns>
    public static string RelativePath(string root, string path)
    {
        // One slash normaliser for the whole tool: a second copy would eventually disagree with the
        // paths git and the scope compare ordinally.
        return SourceScope.Relative(root, path);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _workspace.Dispose();
    }

    /// <summary>Keeps one variant per project file, warning when the requested framework is absent.</summary>
    private static List<Project> ChooseVariants(
        IReadOnlyList<Project> loaded,
        string? tfm,
        List<string> warnings)
    {
        List<Project> drop = new();
        IEnumerable<IGrouping<string, Project>> groups = loaded
            .GroupBy(project => Path.GetFullPath(project.FilePath!), StringComparer.OrdinalIgnoreCase);
        foreach (IGrouping<string, Project> group in groups)
        {
            List<Project> variants = group.OrderBy(project => project.Name, StringComparer.Ordinal).ToList();
            if (variants.Count < 2)
            {
                // Single-target projects carry no suffix and must stay exactly as they are.
                continue;
            }

            Project keep = PickVariant(variants, tfm, warnings);
            foreach (Project variant in variants)
            {
                if (!ReferenceEquals(variant, keep))
                {
                    drop.Add(variant);
                }
            }
        }

        return drop;
    }

    private static Project PickVariant(List<Project> variants, string? tfm, List<string> warnings)
    {
        if (!string.IsNullOrWhiteSpace(tfm))
        {
            foreach (Project variant in variants)
            {
                if (string.Equals(
                    TargetFrameworkName.FromProjectName(variant.Name),
                    tfm,
                    StringComparison.OrdinalIgnoreCase))
                {
                    return variant;
                }
            }

            Project highest = Highest(variants);
            warnings.Add(
                "no variant of " + Path.GetFileName(highest.FilePath) + " targets '" + tfm
                + "'; keeping " + highest.Name);
            return highest;
        }

        return Highest(variants);
    }

    private static Project Highest(List<Project> variants)
    {
        Project best = variants[0];
        for (int index = 1; index < variants.Count; index++)
        {
            int order = TargetFrameworkName.Compare(
                TargetFrameworkName.FromProjectName(variants[index].Name),
                TargetFrameworkName.FromProjectName(best.Name));
            if (order > 0)
            {
                best = variants[index];
            }
        }

        return best;
    }

    /// <summary>
    /// Restores every selected project that has no assets, one <c>dotnet restore</c> at a time, or refuses
    /// when told not to restore.
    /// </summary>
    /// <param name="root">The repository root; the restore runs there.</param>
    /// <param name="projects">The projects that exist on disk.</param>
    /// <param name="restore">Whether restoring is allowed.</param>
    /// <returns>
    /// The projects the restore was run for, and the projects whose assets file is still missing after
    /// it, each ordinal by path and empty when there was nothing to do.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// Assets are missing and <paramref name="restore"/> is <c>false</c>, or <c>dotnet restore</c> failed
    /// for at least one project; the message lists every project that failed.
    /// </exception>
    private static RestoreOutcome RestoreMissingAssets(
        string root,
        IReadOnlyList<ScopedProject> projects,
        bool restore)
    {
        List<ScopedProject> missing = new();
        foreach (ScopedProject project in projects)
        {
            if (!AssetsPresent(root, project.AbsolutePath))
            {
                missing.Add(project);
            }
        }

        if (missing.Count == 0)
        {
            return new RestoreOutcome(
                new List<DiscoveredProject>(),
                new List<DiscoveredProject>());
        }

        string names = string.Join(
            Environment.NewLine,
            missing.Select(project => "  " + project.Discovered.RelativePath));

        if (!restore)
        {
            throw new InvalidOperationException(
                missing.Count + " project(s) have no " + AssetsRelativePath
                + ", so MSBuild cannot load them:" + Environment.NewLine + names + Environment.NewLine
                + "run `dotnet restore <project>` for each of them, or rerun without --no-restore so "
                + "codegraph restores them for you");
        }

        Console.Error.WriteLine(
            "codegraph: " + missing.Count + " project(s) have no " + AssetsRelativePath
            + "; running `dotnet restore` for them, one project at a time:");
        foreach (ScopedProject project in missing)
        {
            Console.Error.WriteLine("  " + project.Discovered.RelativePath);
        }

        // `dotnet restore` accepts a single project. It restores that project's references too, so
        // check again before each run. A failure doesn't stop the loop: one run should name every
        // project that needs attention.
        List<string> restoreFailures = new();
        foreach (ScopedProject project in missing)
        {
            if (AssetsPresent(root, project.AbsolutePath))
            {
                continue;
            }

            string? failure = RunDotnetRestore(root, project.AbsolutePath);
            if (failure != null)
            {
                restoreFailures.Add(project.Discovered.RelativePath + " " + failure);
            }
        }

        if (restoreFailures.Count > 0)
        {
            throw new InvalidOperationException(
                "dotnet restore failed for " + restoreFailures.Count + " project(s):" + Environment.NewLine
                + string.Join(Environment.NewLine, restoreFailures));
        }

        // A restore can report success and still leave a project without assets (a target framework it
        // does not support, a private feed, a project outside the solution). Report that as a warning
        // rather than pretending the load will work, and let MSBuild fail those projects individually.
        List<DiscoveredProject> stillMissing = new();
        foreach (ScopedProject project in missing)
        {
            if (!AssetsPresent(root, project.AbsolutePath))
            {
                stillMissing.Add(project.Discovered);
            }
        }

        if (stillMissing.Count > 0)
        {
            Console.Error.WriteLine(
                "codegraph: `dotnet restore` left " + stillMissing.Count + " project(s) without "
                + AssetsRelativePath + ":");
            foreach (DiscoveredProject project in stillMissing)
            {
                Console.Error.WriteLine("  " + project.RelativePath);
            }

            Console.Error.WriteLine(
                "codegraph: run `dotnet restore <project>` for them yourself, or drop --no-restore to "
                + "let codegraph try again on the next run");
        }

        return new RestoreOutcome(missing.Select(project => project.Discovered).ToList(), stillMissing);
    }

    /// <summary>Returns <c>true</c> when the project beside <paramref name="absolutePath"/> has its assets file.</summary>
    private static bool AssetsPresent(string root, string absolutePath)
    {
        string? directory = Path.GetDirectoryName(absolutePath);
        string assets = Path.Combine(
            directory ?? root,
            AssetsRelativePath.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(assets);
    }

    /// <summary>Runs <c>dotnet restore</c> for one project.</summary>
    /// <returns><c>null</c> on success, otherwise the exit code followed by what the restore printed.</returns>
    /// <exception cref="InvalidOperationException">dotnet could not be started.</exception>
    private static string? RunDotnetRestore(string root, string projectPath)
    {
        // This is the one place outside git plumbing that starts a process: the restore must happen
        // before MSBuild loads anything, and `dotnet restore` is the only supported way to do it.
        ProcessStartInfo startInfo = new("dotnet")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        startInfo.ArgumentList.Add("restore");
        startInfo.ArgumentList.Add(projectPath);

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException(
                "dotnet could not be started, so the missing assets cannot be restored: " + exception.Message,
                exception);
        }

        if (process == null)
        {
            throw new InvalidOperationException(
                "dotnet could not be started, so the missing assets cannot be restored");
        }

        using (process)
        {
            Task<string> standardOutput = process.StandardOutput.ReadToEndAsync();
            Task<string> standardError = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            string output = standardOutput.GetAwaiter().GetResult();
            string error = standardError.GetAwaiter().GetResult();
            return process.ExitCode == 0
                ? null
                : "(exit code " + process.ExitCode + "):" + Environment.NewLine + (error + output).Trim();
        }
    }

    private sealed record ScopedProject(DiscoveredProject Discovered, string AbsolutePath);

    /// <summary>What the automatic restore did: the projects it ran for and the ones still without assets.</summary>
    private sealed record RestoreOutcome(
        IReadOnlyList<DiscoveredProject> Restored,
        IReadOnlyList<DiscoveredProject> Missing);
}


/// <summary>Builds the map from Roslyn's semantic model, and answers live caller queries.</summary>
public static class RoslynGraph
{
    /// <summary>Extracts the map from the working tree.</summary>
    /// <param name="session">The loaded session.</param>
    /// <param name="root">The repository root.</param>
    /// <param name="scope">The scope that decides which working-tree paths are part of the map.</param>
    /// <param name="allEdges">Keep intra-file edges as well as cross-file edges.</param>
    /// <returns>The document and the measurements the acceptance gate records.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> or <paramref name="scope"/> is null.</exception>
    public static async Task<EmitResult> EmitAsync(
        CodeGraphSession session,
        string root,
        SourceScope scope,
        bool allEdges)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(scope);
        Stopwatch duration = Stopwatch.StartNew();

        // The tracked tree, filtered by the scope the whole tool shares: discovery decided which
        // projects are real, the scope decides which files are. Project and build files are in
        // sources so that adding or editing one is drift, but they never become file nodes.
        IReadOnlyDictionary<string, string> sources = GitBlobs.WorkingTree(root, scope);
        ImplMapDocument document = new();
        foreach ((string path, string oid) in sources)
        {
            document.Sources[path] = oid;
        }

        // Nodes.
        Dictionary<INamedTypeSymbol, ImplMapNode> nodesBySymbol =
            new(SymbolEqualityComparer.Default);
        Dictionary<string, ImplMapNode> nodesById = new(StringComparer.Ordinal);

        // The types each assembly declares, so that a reference into a compiled copy of a mapped
        // library (one consumed as a NuGet package) can be traced back to its source.
        Dictionary<string, HashSet<string>> typeIdsByAssembly = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> seenTypeIds = new(StringComparer.Ordinal);
        Dictionary<string, int> typesPerProject = new(StringComparer.Ordinal);
        Dictionary<string, double> phases = new(StringComparer.Ordinal);
        List<string> compilationErrorSamples = new();

        // The types a test may be credited with exercising: the ones declared by a project discovery
        // classified as source. Nothing here looks at a path prefix, because a repository is free to
        // put its library and its tests wherever it likes.
        HashSet<string> sourceTypeIds = new(StringComparer.Ordinal);
        int compilationErrors = 0;

        Stopwatch phase = Stopwatch.StartNew();
        foreach ((Project project, Compilation compilation) in session.GetCompilations())
        {
            bool isTestProject = session.IsTestProject(project);
            int projectTypes = 0;
            foreach (INamedTypeSymbol type in SourceTypes(compilation.Assembly.GlobalNamespace))
            {
                string? file = PrimaryFile(root, type, sources);
                if (file == null)
                {
                    continue;
                }

                string typeId = ImplMap.TypeNodeId(type.ToDisplayString());
                if (!isTestProject)
                {
                    sourceTypeIds.Add(typeId);
                }

                string assembly = compilation.Assembly.Identity.Name;
                if (!typeIdsByAssembly.TryGetValue(assembly, out HashSet<string>? declared))
                {
                    typeIdsByAssembly[assembly] = declared = new HashSet<string>(StringComparer.Ordinal);
                }

                declared.Add(typeId);

                // One type can be declared twice in a single load: a repository that links shared
                // sources into its test project (the pattern this tool recommends) has the same source
                // file in two assemblies, so SymbolEqualityComparer sees two symbols carrying one id.
                // The id is what the map keys on, so the second declaration is pointed at the node
                // already built instead of adding a node that ImplMap.Validate would reject.
                if (!seenTypeIds.Add(typeId))
                {
                    if (nodesById.TryGetValue(typeId, out ImplMapNode? existing))
                    {
                        nodesBySymbol[type] = existing;
                    }

                    continue;
                }

                Location? location = PrimaryLocation(type, root, sources);
                ImplMapNode node = new()
                {
                    Id = typeId,
                    Kind = "type",
                    File = file,
                    Line = location == null ? 1 : location.GetLineSpan().StartLinePosition.Line + 1,
                    Visibility = VisibilityOf(type),
                };

                nodesBySymbol[type] = node;
                nodesById[typeId] = node;
                document.Nodes.Add(node);
                projectTypes++;
            }

            // Keyed by the repository-relative project file, so two projects that happen to share a
            // file name in different directories keep their counts apart.
            string projectKey = project.FilePath == null
                ? project.Name
                : CodeGraphSession.RelativePath(root, project.FilePath);
            typesPerProject[projectKey] = projectTypes;
            Stopwatch diagnostics = Stopwatch.StartNew();
            foreach (Diagnostic diagnostic in compilation.GetDiagnostics())
            {
                if (diagnostic.Severity != DiagnosticSeverity.Error)
                {
                    continue;
                }

                compilationErrors++;
                if (compilationErrorSamples.Count < 5)
                {
                    compilationErrorSamples.Add(diagnostic.ToString());
                }
            }

            diagnostics.Stop();
            phases["diagnostics"] = phases.GetValueOrDefault("diagnostics") + diagnostics.Elapsed.TotalSeconds;
        }

        phase.Stop();
        phases["nodes"] = phase.Elapsed.TotalSeconds - phases.GetValueOrDefault("diagnostics");

        foreach (string file in sources.Keys)
        {
            // Project and build files are tracked for drift only: a file node names C# that owns
            // types, so a .csproj here would inflate the graph with nodes nothing can point at.
            if (!SourceScope.IsCSharpFile(file))
            {
                continue;
            }

            document.Nodes.Add(new ImplMapNode
            {
                Id = ImplMap.FileNodeId(file),
                Kind = "file",
                File = file,
            });
        }

        HashSet<string> typeIds = new(
            document.Nodes.Where(node => node.Kind == "type").Select(node => node.Id),
            StringComparer.Ordinal);

        // Edges.
        phase.Restart();
        HashSet<string> allEdgeKeys = new(StringComparer.Ordinal);
        HashSet<string> crossFileKeys = new(StringComparer.Ordinal);
        foreach ((Project project, Compilation compilation) in session.GetCompilations())
        {
            foreach (Document document2 in project.Documents)
            {
                if (document2.FilePath == null)
                {
                    continue;
                }

                string relative = CodeGraphSession.RelativePath(root, document2.FilePath);
                if (!document.Sources.ContainsKey(relative))
                {
                    continue;
                }

                SyntaxTree? tree = await document2.GetSyntaxTreeAsync().ConfigureAwait(false);
                if (tree == null)
                {
                    continue;
                }

                SyntaxNode syntaxRoot = await tree.GetRootAsync().ConfigureAwait(false);
                SemanticModel model = compilation.GetSemanticModel(tree);
                foreach (SimpleNameSyntax name in syntaxRoot.DescendantNodes().OfType<SimpleNameSyntax>())
                {
                    if (model.GetSymbolInfo(name).Symbol is not INamedTypeSymbol target
                        || FindNode(nodesById, typeIdsByAssembly, target) is not ImplMapNode targetNode)
                    {
                        continue;
                    }

                    BaseTypeDeclarationSyntax? ownerDeclaration =
                        name.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault();
                    if (ownerDeclaration == null
                        || model.GetDeclaredSymbol(ownerDeclaration) is not INamedTypeSymbol owner
                        || !nodesBySymbol.TryGetValue(owner, out ImplMapNode? ownerNode))
                    {
                        continue;
                    }

                    if (string.Equals(ownerNode.Id, targetNode.Id, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string kind = KindOf(name, ownerDeclaration, target);
                    string key = ownerNode.Id + "\n" + kind + "\n" + targetNode.Id;
                    allEdgeKeys.Add(key);
                    if (!string.Equals(ownerNode.File, targetNode.File, StringComparison.Ordinal))
                    {
                        crossFileKeys.Add(key);
                    }
                }
            }
        }

        HashSet<string> kept = allEdges ? allEdgeKeys : crossFileKeys;
        foreach (string key in kept)
        {
            string[] parts = key.Split('\n');
            document.Edges.Add(new ImplMapEdge { From = parts[0], Kind = parts[1], To = parts[2] });
        }

        phase.Stop();
        phases["edges"] = phase.Elapsed.TotalSeconds;

        // Tests: the framework's test attributes on methods declared by a project discovery called a
        // test project, and the source types their bodies name. Hints, not coverage.
        phase.Restart();
        int testsWithTypes = 0;
        int testTypePairs = 0;
        foreach ((Project project, Compilation compilation) in session.GetCompilations())
        {
            if (!session.IsTestProject(project))
            {
                continue;
            }

            foreach (Document testDocument in project.Documents)
            {
                if (testDocument.FilePath == null)
                {
                    continue;
                }

                string relative = CodeGraphSession.RelativePath(root, testDocument.FilePath);
                if (!document.Sources.ContainsKey(relative))
                {
                    continue;
                }

                SyntaxTree? tree = await testDocument.GetSyntaxTreeAsync().ConfigureAwait(false);
                if (tree == null)
                {
                    continue;
                }

                SyntaxNode syntaxRoot = await tree.GetRootAsync().ConfigureAwait(false);
                SemanticModel model = compilation.GetSemanticModel(tree);
                foreach (MethodDeclarationSyntax method in syntaxRoot.DescendantNodes().OfType<MethodDeclarationSyntax>())
                {
                    if (model.GetDeclaredSymbol(method) is not IMethodSymbol symbol || !IsTestMethod(symbol))
                    {
                        continue;
                    }

                    SortedSet<string> exercises = new(StringComparer.Ordinal);
                    foreach (SimpleNameSyntax name in method.DescendantNodes().OfType<SimpleNameSyntax>())
                    {
                        if (model.GetSymbolInfo(name).Symbol is INamedTypeSymbol named
                            && FindNode(nodesById, typeIdsByAssembly, named) is ImplMapNode node
                            && sourceTypeIds.Contains(node.Id))
                        {
                            exercises.Add(node.Id);
                        }
                    }

                    document.Tests.Add(new ImplMapTest
                    {
                        Test = symbol.ContainingType.ToDisplayString() + "." + symbol.Name,
                        File = relative,
                        Exercises = exercises.ToList(),
                    });

                    testTypePairs += exercises.Count;
                    if (exercises.Count > 0)
                    {
                        testsWithTypes++;
                    }
                }
            }
        }

        // The map can only be canonical if the ids are unique and every edge closes.
        phase.Stop();
        phases["tests"] = phase.Elapsed.TotalSeconds;
        phase.Restart();
        ImplMap.Normalize(document);
        IReadOnlyList<string> problems = ImplMap.Validate(document);
        phase.Stop();
        phases["normalize"] = phase.Elapsed.TotalSeconds;
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "the extracted map is not well formed:" + Environment.NewLine
                + string.Join(Environment.NewLine, problems.Select(problem => "  " + problem)));
        }

        duration.Stop();
        return new EmitResult(
            document,
            duration.Elapsed,
            document.Nodes.Count(node => node.Kind == "type"),
            document.Nodes.Count(node => node.Kind == "file"),
            allEdgeKeys.Count,
            crossFileKeys.Count,
            document.Tests.Count,
            testsWithTypes,
            testTypePairs,
            compilationErrors,
            compilationErrorSamples,
            session.WorkspaceFailures,
            typesPerProject,
            phases);
    }

    /// <summary>
    /// Extracts the map from the working tree, loading the repository's scope itself.
    /// </summary>
    /// <param name="session">The loaded session.</param>
    /// <param name="root">The repository root.</param>
    /// <param name="allEdges">Keep intra-file edges as well as cross-file edges.</param>
    /// <returns>The document and the measurements the acceptance gate records.</returns>
    /// <remarks>TRANSITIONAL: prefer <c>EmitAsync(session, root, scope, allEdges)</c> with the scope Program already built.</remarks>
    public static Task<EmitResult> EmitAsync(CodeGraphSession session, string root, bool allEdges)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        return EmitAsync(session, root, SourceScope.Load(root), allEdges);
    }

    /// <summary>Finds the call sites of <paramref name="symbolText"/> up to <paramref name="depth"/> levels.</summary>
    /// <param name="session">The loaded session.</param>
    /// <param name="root">The repository root.</param>
    /// <param name="symbolText">A type name, a <c>Type.Member</c>, or a bare member name.</param>
    /// <param name="depth">1 for direct callers; N walks N levels.</param>
    /// <returns>The distinct call sites, ordinal by (depth, file, line, caller).</returns>
    /// <exception cref="InvalidOperationException">The symbol could not be resolved.</exception>
    public static async Task<IReadOnlyList<CallerSite>> FindCallersAsync(
        CodeGraphSession session,
        string root,
        string symbolText,
        int depth)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolText);

        IReadOnlyList<ISymbol> targets = ResolveTargets(session, symbolText);
        if (targets.Count == 0)
        {
            throw new InvalidOperationException("no type or member matched '" + symbolText + "' in the scoped projects");
        }

        List<CallerSite> sites = new();
        HashSet<string> seen = new(StringComparer.Ordinal);
        IReadOnlyList<ISymbol> current = targets;
        for (int level = 1; level <= Math.Max(1, depth); level++)
        {
            List<ISymbol> next = new();
            foreach (ISymbol target in current)
            {
                List<SymbolCallerInfo> callers = new();
                foreach (ISymbol candidate in WithPackagedCopies(session, target))
                {
                    callers.AddRange(await SymbolFinder
                        .FindCallersAsync(candidate, session.Solution)
                        .ConfigureAwait(false));
                }

                foreach (SymbolCallerInfo caller in callers)
                {
                    foreach (Location location in caller.Locations)
                    {
                        FileLinePositionSpan span = location.GetLineSpan();
                        string file = CodeGraphSession.RelativePath(root, span.Path);
                        int line = span.StartLinePosition.Line + 1;
                        string key = file + "\n" + line + "\n" + caller.CallingSymbol.ToDisplayString();
                        if (!seen.Add(key))
                        {
                            continue;
                        }

                        sites.Add(new CallerSite(
                            level,
                            file,
                            line,
                            caller.CallingSymbol.ToDisplayString(),
                            target.ToDisplayString()));
                    }

                    if (caller.CallingSymbol is IMethodSymbol method)
                    {
                        next.Add(method);
                    }
                }
            }

            current = next.Distinct(SymbolEqualityComparer.Default).ToList();
            if (current.Count == 0)
            {
                break;
            }
        }

        sites.Sort(static (left, right) =>
        {
            int byDepth = left.Depth.CompareTo(right.Depth);
            if (byDepth != 0)
            {
                return byDepth;
            }

            int byFile = string.CompareOrdinal(left.File, right.File);
            return byFile != 0 ? byFile : left.Line.CompareTo(right.Line);
        });

        return sites;
    }

    /// <summary>
    /// Returns <paramref name="symbol"/>, then the compiled copies of it that projects consuming its
    /// assembly as a package bind to. Their calls name the copy, so each one has to be searched too.
    /// </summary>
    private static IEnumerable<ISymbol> WithPackagedCopies(CodeGraphSession session, ISymbol symbol)
    {
        yield return symbol;

        string? id = DocumentationCommentId.CreateDeclarationId(symbol);
        string? assembly = symbol.ContainingAssembly?.Identity.Name;
        if (string.IsNullOrEmpty(id) || assembly == null)
        {
            yield break;
        }

        // One search per package version: consumers may reference different ones.
        HashSet<AssemblyIdentity> searched = new();
        foreach ((_, Compilation compilation) in session.GetCompilations())
        {
            foreach (ISymbol copy in DocumentationCommentId.GetSymbolsForDeclarationId(id, compilation))
            {
                if (copy.ContainingAssembly is IAssemblySymbol owner
                    && string.Equals(owner.Identity.Name, assembly, StringComparison.OrdinalIgnoreCase)
                    && !copy.Locations.Any(location => location.IsInSource)
                    && searched.Add(owner.Identity))
                {
                    yield return copy;
                }
            }
        }
    }

    /// <summary>Resolves a command-line symbol against the scoped compilations.</summary>
    /// <param name="session">The loaded session.</param>
    /// <param name="symbolText">A type name, <c>Type.Member</c>, or bare member name.</param>
    /// <returns>The matching members, or the type itself when no member is named.</returns>
    public static IReadOnlyList<ISymbol> ResolveTargets(CodeGraphSession session, string symbolText)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolText);

        List<INamedTypeSymbol> types = new();
        foreach ((_, Compilation compilation) in session.GetCompilations())
        {
            foreach (INamedTypeSymbol type in SourceTypes(compilation.Assembly.GlobalNamespace))
            {
                types.Add(type);
            }
        }

        // A bare type name first: `TableImpl`, `Jackcess.Impl.TableImpl`, or a nested suffix.
        List<INamedTypeSymbol> typeMatches = types
            .Where(type => Matches(type, symbolText))
            .ToList();
        if (typeMatches.Count > 0)
        {
            return typeMatches.Cast<ISymbol>().ToList();
        }

        // Then Type.Member, longest type prefix first so a dotted type name is not split too early.
        for (int dot = symbolText.LastIndexOf('.'); dot > 0; dot = symbolText.LastIndexOf('.', dot - 1))
        {
            string typeText = symbolText[..dot];
            string memberText = symbolText[(dot + 1)..];
            List<INamedTypeSymbol> owners = types.Where(type => Matches(type, typeText)).ToList();
            if (owners.Count == 0)
            {
                continue;
            }

            List<ISymbol> members = new();
            foreach (INamedTypeSymbol owner in owners)
            {
                members.AddRange(owner.GetMembers(memberText));
            }

            if (members.Count > 0)
            {
                return members;
            }
        }

        // Finally a bare member name across every scoped type.
        List<ISymbol> bare = new();
        foreach (INamedTypeSymbol type in types)
        {
            bare.AddRange(type.GetMembers(symbolText));
        }

        return bare;
    }

    private static bool Matches(INamedTypeSymbol type, string text)
    {
        return string.Equals(type.ToDisplayString(), text, StringComparison.Ordinal)
            || string.Equals(type.MetadataName, text, StringComparison.Ordinal)
            || string.Equals(type.Name, text, StringComparison.Ordinal)
            || type.ToDisplayString().EndsWith("." + text, StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="symbol"/> carries a test attribute from any of the
    /// three frameworks the map understands: xunit (<c>Fact</c>, <c>Theory</c>), NUnit (<c>Test</c>,
    /// <c>TestCase*</c>) or MSTest (<c>TestMethod*</c>, <c>DataTestMethod</c>).
    /// </summary>
    /// <remarks>
    /// The walk climbs each attribute's base types, so a custom attribute derived from
    /// <c>[Fact]</c> or <c>[TestMethod]</c> still counts and no framework assembly reference is needed.
    /// </remarks>
    internal static bool IsTestMethod(IMethodSymbol symbol)
    {
        foreach (AttributeData attribute in symbol.GetAttributes())
        {
            for (INamedTypeSymbol? current = attribute.AttributeClass; current != null; current = current.BaseType)
            {
                if (IsTestAttributeName(current.Name))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsTestAttributeName(string name)
    {
        return name is "FactAttribute" or "TheoryAttribute"
            or "TestAttribute" or "TestMethodAttribute" or "DataTestMethodAttribute"
            || name.StartsWith("TestCase", StringComparison.Ordinal);
    }

    /// <summary>Returns the node for a referenced type, or <c>null</c> when the map has none.</summary>
    /// <remarks>
    /// <para>
    /// The symbol a reference binds to is often not the one the node was built from. A constructed
    /// generic (<c>Repo&lt;Order&gt;</c>) differs from its definition, a type seen from a project with a
    /// different set of framework references arrives as a retargeted copy, and a library consumed as
    /// a NuGet package arrives from the compiled assembly. None of those compares equal, so the lookup
    /// goes through the definition's id, which is what the map keys on.
    /// </para>
    /// <para>
    /// A compiled type counts only when a loaded project with the same assembly name declares it:
    /// a framework or third-party type must not match a source type that happens to share its name.
    /// </para>
    /// </remarks>
    private static ImplMapNode? FindNode(
        IReadOnlyDictionary<string, ImplMapNode> nodesById,
        IReadOnlyDictionary<string, HashSet<string>> typeIdsByAssembly,
        INamedTypeSymbol symbol)
    {
        INamedTypeSymbol definition = symbol.OriginalDefinition;
        if (definition.Locations.Any(location => location.IsInSource))
        {
            return nodesById.GetValueOrDefault(ImplMap.TypeNodeId(definition.ToDisplayString()));
        }

        // The assembly is checked before the id is built: most references are to framework types.
        if (definition.ContainingAssembly is not IAssemblySymbol assembly
            || !typeIdsByAssembly.TryGetValue(assembly.Identity.Name, out HashSet<string>? declared))
        {
            return null;
        }

        string id = ImplMap.TypeNodeId(definition.ToDisplayString());
        return declared.Contains(id) ? nodesById.GetValueOrDefault(id) : null;
    }

    private static string KindOf(
        SimpleNameSyntax name,
        BaseTypeDeclarationSyntax ownerDeclaration,
        INamedTypeSymbol target)
    {
        bool inBaseList = name.Ancestors()
            .OfType<BaseTypeSyntax>()
            .Any(baseType => ownerDeclaration.Span.Contains(baseType.Span));
        if (!inBaseList)
        {
            return "references";
        }

        return target.TypeKind == TypeKind.Interface ? "implements" : "inherits";
    }

    internal static string VisibilityOf(INamedTypeSymbol symbol)
    {
        return symbol.DeclaredAccessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            Accessibility.Protected => "protected",
            Accessibility.Private => "private",
            Accessibility.ProtectedOrInternal => "protected internal",
            Accessibility.ProtectedAndInternal => "private protected",
            _ => "default",
        };
    }

    /// <summary>Returns the file that declares <paramref name="type"/>, or <c>null</c> when untracked.</summary>
    internal static string? PrimaryFile(
        string root,
        INamedTypeSymbol type,
        IReadOnlyDictionary<string, string> sources)
    {
        string? best = null;
        int bestLine = int.MaxValue;
        foreach (SyntaxReference reference in type.DeclaringSyntaxReferences)
        {
            string relative = CodeGraphSession.RelativePath(root, reference.SyntaxTree.FilePath);
            int line = reference.SyntaxTree.GetText().Lines.GetLineFromPosition(reference.Span.Start).LineNumber;
            if (!sources.ContainsKey(relative))
            {
                continue;
            }

            if (best == null || string.CompareOrdinal(relative, best) < 0
                || (string.Equals(relative, best, StringComparison.Ordinal) && line < bestLine))
            {
                best = relative;
                bestLine = line;
            }
        }

        return best;
    }

    private static Location? PrimaryLocation(
        INamedTypeSymbol type,
        string root,
        IReadOnlyDictionary<string, string> sources)
    {
        Location? best = null;
        string? bestFile = null;
        foreach (SyntaxReference reference in type.DeclaringSyntaxReferences)
        {
            string relative = CodeGraphSession.RelativePath(root, reference.SyntaxTree.FilePath);
            if (!sources.ContainsKey(relative))
            {
                continue;
            }

            Location candidate = reference.GetSyntax().GetLocation();
            if (best == null
                || string.CompareOrdinal(relative, bestFile) < 0
                || (string.Equals(relative, bestFile, StringComparison.Ordinal)
                    && candidate.GetLineSpan().StartLinePosition.Line
                        < best.GetLineSpan().StartLinePosition.Line))
            {
                best = candidate;
                bestFile = relative;
            }
        }

        return best;
    }

    internal static IEnumerable<INamedTypeSymbol> SourceTypes(INamespaceSymbol container)
    {
        foreach (INamespaceSymbol child in container.GetNamespaceMembers())
        {
            foreach (INamedTypeSymbol type in SourceTypes(child))
            {
                yield return type;
            }
        }

        foreach (INamedTypeSymbol type in container.GetTypeMembers())
        {
            foreach (INamedTypeSymbol found in SourceTypes(type))
            {
                yield return found;
            }
        }
    }

    private static IEnumerable<INamedTypeSymbol> SourceTypes(INamedTypeSymbol type)
    {
        if (type.DeclaringSyntaxReferences.Length > 0)
        {
            yield return type;
        }

        foreach (INamedTypeSymbol nested in type.GetTypeMembers())
        {
            foreach (INamedTypeSymbol found in SourceTypes(nested))
            {
                yield return found;
            }
        }
    }
}

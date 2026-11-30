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
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;

namespace DigitalJeeves.ArchieGraph;

/// <summary>Command line host for the implementation map.</summary>
public static class Program
{
    private const string Usage = """
        codegraph <command> [options]

          emit     [--out <path>] [--tfm <moniker>] [--all-edges] [--no-restore]
                   Discover the projects, load them and write canonical JSON. Refuses when a source
                   file the map tracks is untracked, because the map is built from the index and
                   would silently omit it: stage it or delete it. A scoped project without
                   obj/project.assets.json is restored once before loading (--no-restore opts out).

          check    [--staged | --head] [--file <path>] [--map <path>]
                   Compare the map with the staged index (--staged) or HEAD (--head, default).
                   Exit 0 = match, 1 = drift, 2 = usage or load error.

          status   [--map <path>]
                   Compare the on-disk map with the working tree. Prints "map is N files behind".

          query    <name> [--limit N] [--map <path>]
                   Read the map and report one type or file: declaration site, edges, tests.
                   No Roslyn, no project load. Use this instead of reading the JSON.

          callers  --symbol <name> [--depth N] [--tfm <moniker>] [--no-cache] [--no-restore]
                   Live query: who calls a type or member, with file:line. Depth 1 is direct.

          facts    [--out <path>] [--map-out <path>] [--tfm <moniker>] [--no-restore]
                   Write what a documentation draft needs beyond the map: summaries, entry points,
                   the calls each method makes and the databases, services and files it reaches.
                   Writes .codegraph/facts.json. --map-out also writes a map from the same load,
                   under .codegraph/. Compile errors and untracked files are recorded, not refused.

          --list-projects [--config <path>]
                   Print what discovery found - every project with its role and the evidence for it,
                   the projects it left out, the root solutions, any warnings and the configured
                   globs - then exit 0 without loading a project.

        Options:
          --config <path>   Read a configuration file other than codegraph.json. The default is
                            optional; a named file that exists nowhere is an error.
          --tfm <moniker>   Prefer this target framework for projects that multi-target. The default
                            is per project: the highest framework each project targets.
          --no-restore      Skip the automatic `dotnet restore` of projects without assets.

        Exit codes: 0 = match or write succeeded, 1 = drift or behind, 2 = usage or load error.
        """;

    /// <summary>Runs the tool.</summary>
    /// <param name="args">Command line arguments.</param>
    /// <returns>The process exit code.</returns>
    public static int Main(string[] args)
    {
        try
        {
            return RunAsync(args).GetAwaiter().GetResult();
        }
        catch (GitBlobs.GitException exception)
        {
            return Error(exception.Message);
        }
        catch (InvalidDataException exception)
        {
            return Error(exception.Message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Error(exception.GetType().Name + ": " + exception.Message);
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
        {
            Console.WriteLine(Usage);
            return 0;
        }

        // `codegraph --list-projects` names its work with an option rather than a command, so a
        // leading option is not a command name: the whole line is parsed as options instead.
        string command = args[0].StartsWith('-') ? string.Empty : args[0];
        string[] rest = command.Length == 0 ? args : args.Skip(1).ToArray();

        Options options;
        try
        {
            options = Options.Parse(rest);
        }
        catch (ArgumentException exception)
        {
            return UsageError(exception.Message);
        }

        if (options.Help)
        {
            Console.WriteLine(Usage);
            return 0;
        }

        string root;
        try
        {
            root = GitBlobs.FindRepositoryRoot(Directory.GetCurrentDirectory());
        }
        catch (GitBlobs.GitException exception)
        {
            return Error(exception.Message);
        }

        // The scope and the discovery are built exactly once, so every command in this run agrees
        // about which paths are mapped and which projects are loaded.
        SourceScope scope;
        try
        {
            string? config = options.Config == null
                ? null
                : InRepository(root, "--config", options.Config);
            scope = SourceScope.Load(root, config);
        }
        catch (ArgumentException exception)
        {
            return UsageError(exception.Message);
        }
        catch (InvalidDataException exception)
        {
            return Error(exception.Message);
        }

        DiscoveryResult discovery;
        try
        {
            discovery = ProjectDiscovery.Discover(root, scope);
        }
        catch (ArgumentException exception)
        {
            return UsageError(exception.Message);
        }

        if (options.ListProjects)
        {
            return ListProjects(scope, discovery, options);
        }

        // A degraded discovery is a warning on every command, not only on --list-projects: a root
        // solution that could not be parsed, or a solution line that pointed outside the repository,
        // changes which projects the map covers, and the user has to be told before reading the map.
        foreach (string warning in discovery.Warnings)
        {
            Console.Error.WriteLine("codegraph: warning: " + warning);
        }

        if (command.Length == 0)
        {
            return UsageError("no command given");
        }

        return command switch
        {
            "emit" => await EmitAsync(root, scope, discovery, options).ConfigureAwait(false),
            "check" => Check(root, scope, discovery, options),
            "status" => Status(root, scope, discovery, options),
            "query" => Query(root, scope, discovery, options),
            "callers" => await CallersAsync(root, scope, discovery, options).ConfigureAwait(false),
            "facts" => await FactsAsync(root, scope, discovery, options).ConfigureAwait(false),
            _ => UsageError("unknown command '" + command + "'"),
        };
    }

    /// <summary>
    /// Prints what discovery found, so a user can sanity-check the project set with no configuration
    /// at all. Nothing is loaded and MSBuild is never located, so this is safe in any repository.
    /// </summary>
    private static int ListProjects(SourceScope scope, DiscoveryResult discovery, Options options)
    {
        // Discovery needs no configuration, so "where did the scope come from" has to be legible: an
        // explicit --config, the optional codegraph.json, or neither. The hash distinguishes two
        // different codegraph.json files and the default in one line.
        string config = options.Config ?? "codegraph.json (optional)";

        Console.WriteLine("codegraph: scope");
        Console.WriteLine("  config:       " + config);
        Console.WriteLine("  map:          " + scope.MapPath);
        Console.WriteLine("  tfm:          " + (scope.Tfm ?? "(auto: the highest each project targets)"));
        Console.WriteLine("  exclude:      " + Join(scope.Exclude));
        Console.WriteLine("  include:      " + Join(scope.Include));
        Console.WriteLine("  testProjects: " + Join(scope.TestProjects));
        Console.WriteLine("  config hash:  " + scope.ConfigHash);
        Console.WriteLine();

        Console.WriteLine("codegraph: root solutions");
        if (discovery.Solutions.Count == 0)
        {
            Console.WriteLine("  (none, so every tracked project is used)");
        }
        else
        {
            foreach (string solution in discovery.Solutions)
            {
                Console.WriteLine("  " + solution);
            }

            if (discovery.Solutions.Count > 1)
            {
                Console.WriteLine(
                    "  (several, so every tracked project is used: there is no way to pick between them)");
            }
        }

        Console.WriteLine();
        Console.WriteLine("codegraph: " + discovery.Projects.Count + " project(s) to load");
        foreach (DiscoveredProject project in discovery.Projects)
        {
            Console.WriteLine(
                "  " + (project.IsTest ? "test   " : "source ") + project.RelativePath
                + "  (" + project.Reason + ")");
        }

        if (discovery.ExcludedProjects.Count > 0)
        {
            Console.WriteLine("codegraph: " + discovery.ExcludedProjects.Count + " tracked project(s) not loaded");
            foreach (string excluded in discovery.ExcludedProjects)
            {
                Console.WriteLine("  " + excluded);
            }
        }

        if (discovery.Warnings.Count > 0)
        {
            Console.WriteLine("codegraph: " + discovery.Warnings.Count + " warning(s)");
            foreach (string warning in discovery.Warnings)
            {
                Console.WriteLine("  " + warning);
            }
        }

        Console.WriteLine();
        Console.WriteLine(
            "codegraph: discovery needs no configuration; add codegraph.json for include, exclude, "
            + "testProjects, tfm or map.");
        return 0;
    }

    private static async Task<int> EmitAsync(
        string root,
        SourceScope scope,
        DiscoveryResult discovery,
        Options options)
    {
        if (discovery.Projects.Count == 0)
        {
            return Error(
                "no projects discovered under " + root + ", so there is nothing to map. Run "
                + "`codegraph --list-projects` to see what discovery looked at; add a codegraph.json "
                + "if the projects you want are excluded, or a root solution that lists them.");
        }

        // The map is built from the index. A new file that is still untracked would be missing
        // from it, and both emit and status would call the result current; the pre-commit hook
        // would then fail after a gate run. Refuse here instead, before any project loads.
        IReadOnlyList<string> untracked = GitBlobs.UntrackedSources(root, scope);
        if (untracked.Count > 0)
        {
            Console.Error.WriteLine(
                "codegraph: " + untracked.Count + " source file(s) are untracked and would be missing "
                + "from the map:");
            foreach (string file in untracked)
            {
                Console.Error.WriteLine("  " + file);
            }

            Console.Error.WriteLine(
                "codegraph: stage them (`git add <paths>`) and re-run, or delete them. The map is built "
                + "from the index, so a file you are not committing cannot be in it.");
            return 2;
        }

        string mapPath;
        try
        {
            mapPath = InRepository(root, "--out", options.Map ?? scope.MapPath);
        }
        catch (ArgumentException exception)
        {
            return UsageError(exception.Message);
        }

        string output = Path.Combine(root, mapPath.Replace('/', Path.DirectorySeparatorChar));
        Stopwatch wall = Stopwatch.StartNew();

        // Which projects were unrestored before the load, so a failure afterwards can say what the
        // automatic restore did rather than guessing.
        IReadOnlyList<string> missingBefore = ProjectsWithoutAssets(root, discovery.Projects);

        CodeGraphSession? opened;
        try
        {
            opened = await CodeGraphSession
                .OpenAsync(
                    root,
                    discovery.Projects,
                    new SessionOptions(options.Tfm ?? scope.Tfm, !options.NoRestore))
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            // Zero projects loaded, or assets missing under --no-restore: a load error, not a crash.
            // The session's message already names the projects and both remedies.
            return Error(exception.Message);
        }

        using CodeGraphSession session = opened;

        EmitResult result = await RoslynGraph
            .EmitAsync(session, root, scope, options.AllEdges)
            .ConfigureAwait(false);

        if (result.CompilationErrors > 0)
        {
            Console.Error.WriteLine(
                "codegraph: the loaded projects do not compile (" + result.CompilationErrors
                + " error(s)); refusing to write a map from an unresolved tree.");
            foreach (string sample in result.CompilationErrorSamples)
            {
                Console.Error.WriteLine("  " + sample);
            }

            ReportAssets(session, missingBefore, options.NoRestore);
            return 2;
        }

        string text = ImplMap.Serialize(result.Document);
        string? directory = Path.GetDirectoryName(output);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(output, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        wall.Stop();

        string framework = options.Tfm ?? scope.Tfm ?? "auto-selected per project";
        Console.WriteLine(
            "codegraph: " + session.Solution.Projects.Count() + " project(s) loaded, target framework "
            + framework + ", in " + session.LoadSeconds.ToString("F1") + " s");
        foreach ((string project, int types) in result.TypesPerProject.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            Console.WriteLine("  " + project + ": " + types + " type(s)");
        }

        Console.WriteLine(
            "codegraph: " + result.TypeNodes + " type node(s), " + result.FileNodes + " file node(s), "
            + result.AllEdges + " edge(s) all / " + result.CrossFileEdges + " cross-file, "
            + result.Tests + " test(s) (" + result.TestsWithTypes + " naming a mapped type, "
            + result.TestTypePairs + " pair(s))");
        Console.WriteLine(
            "codegraph: wrote " + mapPath + " (" + Encoding.UTF8.GetByteCount(text) + " bytes) in "
            + wall.Elapsed.TotalSeconds.ToString("F1") + " s");
        Console.WriteLine(
            "codegraph: phases: "
            + string.Join(", ", result.PhaseSeconds
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => pair.Key + " " + pair.Value.ToString("F1") + " s")));
        Console.WriteLine(
            "codegraph: " + result.CompilationErrors + " compilation error(s) in the loaded projects");

        if (result.WorkspaceFailures.Count > 0)
        {
            Console.Error.WriteLine(
                "codegraph: warning: " + result.WorkspaceFailures.Count + " workspace diagnostic(s); first 5:");
            foreach (string failure in result.WorkspaceFailures.Take(5))
            {
                Console.Error.WriteLine("  " + failure);
            }
        }

        return 0;
    }

    private static int Check(
        string root,
        SourceScope scope,
        DiscoveryResult discovery,
        Options options)
    {
        if (options.Staged && options.Head)
        {
            return UsageError("--staged and --head are mutually exclusive");
        }

        string mapPath;
        try
        {
            mapPath = InRepository(root, "--map", options.Map ?? scope.MapPath);
        }
        catch (ArgumentException exception)
        {
            return UsageError(exception.Message);
        }

        bool staged = options.Staged;
        string? text = staged
            ? GitBlobs.ReadFromIndex(root, mapPath)
            : GitBlobs.ReadAtHead(root, mapPath);

        if (text == null)
        {
            return Error(
                "no map at " + mapPath + " in " + (staged ? "the index" : "HEAD")
                + "; run: codegraph emit --out " + mapPath);
        }

        ImplMapDocument document;
        try
        {
            document = ImplMap.Deserialize(text);
        }
        catch (InvalidDataException exception)
        {
            return Error(mapPath + ": " + exception.Message);
        }

        IReadOnlyDictionary<string, string> tree = staged
            ? GitBlobs.Index(root, scope)
            : GitBlobs.TreeAtHead(root, scope);

        IReadOnlyList<ManifestDrift> drift = ManifestCheck.Compare(document, tree, options.File, scope);
        if (drift.Count == 0)
        {
            Console.WriteLine(
                "codegraph: map matches " + tree.Count + " source file(s) in "
                + (staged ? "the index" : "HEAD") + " across " + discovery.Projects.Count + " project(s)");
            return 0;
        }

        Console.Error.WriteLine(
            "codegraph: map is stale for " + (staged ? "this commit" : "HEAD")
            + " (" + drift.Count + " file(s) differ):");
        foreach (ManifestDrift difference in drift)
        {
            Console.Error.WriteLine("  " + difference.Describe());
        }

        Console.Error.WriteLine(
            "codegraph: regenerate with: codegraph emit --out " + mapPath);
        return 1;
    }

    private static int Status(
        string root,
        SourceScope scope,
        DiscoveryResult discovery,
        Options options)
    {
        string mapPath;
        try
        {
            mapPath = InRepository(root, "--map", options.Map ?? scope.MapPath);
        }
        catch (ArgumentException exception)
        {
            return UsageError(exception.Message);
        }

        string path = Path.Combine(root, mapPath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            return Error("no map at " + mapPath + "; run: codegraph emit");
        }

        ImplMapDocument document;
        try
        {
            document = ImplMap.Deserialize(File.ReadAllText(path));
        }
        catch (InvalidDataException exception)
        {
            return Error(mapPath + ": " + exception.Message);
        }

        IReadOnlyDictionary<string, string> tree = GitBlobs.WorkingTree(root, scope);
        IReadOnlyList<ManifestDrift> drift = ManifestCheck.Compare(document, tree, null, scope);
        IReadOnlyList<string> untracked = GitBlobs.UntrackedSources(root, scope);
        if (drift.Count == 0 && untracked.Count == 0)
        {
            Console.WriteLine(
                "codegraph: map is up to date with the working tree (" + tree.Count + " source file(s) in "
                + discovery.Projects.Count + " project(s))");
            return 0;
        }

        if (drift.Count == 0)
        {
            // The lies-by-omission case: the map matches every tracked file, and a new file is
            // simply not part of the comparison, so "up to date" would be true and useless.
            Console.WriteLine(
                "codegraph: map is up to date with the tracked tree (" + tree.Count
                + " source file(s)), but " + untracked.Count
                + " untracked source file(s) are not in it:");
        }
        else
        {
            Console.WriteLine(
                "codegraph: map is " + drift.Count + " file(s) behind the working tree "
                + "(this is normal while editing; do not trust a caller list from it):");
            foreach (ManifestDrift difference in drift)
            {
                Console.WriteLine("  " + difference.Describe());
            }

            if (untracked.Count > 0)
            {
                Console.WriteLine(
                    "codegraph: and " + untracked.Count + " untracked source file(s) are not in it:");
            }
        }

        foreach (string file in untracked)
        {
            Console.WriteLine("  untracked: " + file);
        }

        Console.WriteLine("codegraph: stage the new files (`git add <paths>`) and regenerate before committing: codegraph emit");
        return 1;
    }

    private static int Query(
        string root,
        SourceScope scope,
        DiscoveryResult discovery,
        Options options)
    {
        string? symbol = options.Symbol ?? options.Positional.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(symbol))
        {
            return UsageError("query requires a type or file name");
        }

        string mapPath;
        try
        {
            mapPath = InRepository(root, "--map", options.Map ?? scope.MapPath);
        }
        catch (ArgumentException exception)
        {
            return UsageError(exception.Message);
        }

        string path = Path.Combine(root, mapPath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            return Error("no map at " + mapPath + "; run: codegraph emit");
        }

        ImplMapDocument document;
        try
        {
            document = ImplMap.Deserialize(File.ReadAllText(path));
        }
        catch (InvalidDataException exception)
        {
            return Error(mapPath + ": " + exception.Message);
        }

        IReadOnlyList<ManifestDrift> drift = ManifestCheck.Compare(
            document,
            GitBlobs.WorkingTree(root, scope),
            null,
            scope);
        if (drift.Count > 0)
        {
            Console.WriteLine(
                "codegraph: note: map is " + drift.Count
                + " file(s) behind the working tree; a missing answer below is not evidence of absence.");
        }

        IReadOnlyList<ImplMapNode> matches = MapQuery.FindNodes(document, symbol);
        Console.Write(MapQuery.Report(document, symbol, options.Limit ?? 20));
        return matches.Count == 0 ? 1 : 0;
    }

    private static async Task<int> CallersAsync(
        string root,
        SourceScope scope,
        DiscoveryResult discovery,
        Options options)
    {
        if (string.IsNullOrWhiteSpace(options.Symbol))
        {
            return UsageError("callers requires --symbol <name>");
        }

        int depth = options.Depth ?? 1;
        if (depth < 1 || depth > 8)
        {
            return UsageError("--depth must be between 1 and 8");
        }

        if (discovery.Projects.Count == 0)
        {
            return Error(
                "no projects discovered, so there is nothing to search. Run "
                + "`codegraph --list-projects` to see what discovery looked at.");
        }

        string? requestedTfm = options.Tfm ?? scope.Tfm;
        string cacheKey = CallerCacheKey(root, scope, discovery.Projects, requestedTfm, options.Symbol, depth);
        string cachePath = Path.Combine(CallerCacheDirectory(), cacheKey + ".txt");

        if (!options.NoCache && File.Exists(cachePath))
        {
            Console.Write(File.ReadAllText(cachePath));
            Console.WriteLine("codegraph: cache hit (" + cachePath + ")");
            return 0;
        }

        Stopwatch wall = Stopwatch.StartNew();
        CodeGraphSession? opened;
        try
        {
            opened = await CodeGraphSession
                .OpenAsync(root, discovery.Projects, new SessionOptions(requestedTfm, !options.NoRestore))
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            return Error(exception.Message);
        }

        using CodeGraphSession session = opened;
        IReadOnlyList<CallerSite> sites = await RoslynGraph
            .FindCallersAsync(session, root, options.Symbol, depth)
            .ConfigureAwait(false);
        wall.Stop();

        IReadOnlyList<ISymbol> targets = RoslynGraph.ResolveTargets(session, options.Symbol);
        StringBuilder text = new();
        text.Append("targets: ")
            .Append(string.Join(", ", targets.Select(target => target.ToDisplayString())))
            .Append('\n');
        foreach (CallerSite site in sites)
        {
            text.Append(site.File).Append(':').Append(site.Line)
                .Append("  ").Append(site.Caller)
                .Append(site.Depth > 1 ? "  (depth " + site.Depth + ")" : "")
                .Append('\n');
        }

        text.Append(sites.Count).Append(" call site(s) in ")
            .Append(sites.Select(site => site.File).Distinct(StringComparer.Ordinal).Count())
            .Append(" file(s), depth ").Append(depth).Append(", ")
            .Append(wall.Elapsed.TotalSeconds.ToString("F1")).Append(" s\n");

        string rendered = text.ToString();
        Console.Write(rendered);

        if (!options.NoCache)
        {
            Directory.CreateDirectory(CallerCacheDirectory());

            // Write then rename: a second run reading the cache while this one writes must never see
            // half an entry and replay it as an answer.
            string temporary = cachePath + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temporary, rendered, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temporary, cachePath, overwrite: true);
        }

        return 0;
    }

    private static string CallerCacheDirectory()
    {
        return Path.Combine(Path.GetTempPath(), "codegraph-cache", "callers");
    }

    /// <summary>
    /// Keys the query cache on the extraction rules, the resolved scope, the discovered projects, the
    /// requested framework, the query, and the identity of every tracked source file as the working
    /// tree has it. A cache entry computed by older rules or under another scope, or answering for code
    /// that is gone, would be a lie.
    /// </summary>
    private static string CallerCacheKey(
        string root,
        SourceScope scope,
        IReadOnlyList<DiscoveredProject> projects,
        string? tfm,
        string symbol,
        int depth)
    {
        StringBuilder key = new();
        key.Append(ImplMap.ToolId).Append('\n')
            .Append(scope.ConfigHash).Append('\n')
            .Append(tfm ?? "(auto)").Append('\n')
            .Append(depth).Append('\n')
            .Append(symbol).Append('\n');

        foreach (DiscoveredProject project in projects)
        {
            key.Append(project.RelativePath)
                .Append(project.IsTest ? "=test\n" : "=source\n");
        }

        foreach (string path in GitBlobs.TrackedPaths(root, scope))
        {
            FileInfo info = new(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
            key.Append(path).Append('=')
                .Append(info.Exists ? info.Length : -1).Append(':')
                .Append(info.Exists ? info.LastWriteTimeUtc.Ticks : 0).Append('\n');
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private const string CacheDirectory = ".codegraph";

    /// <summary>
    /// Writes the facts a documentation draft is built from, and optionally a map from the same load.
    /// Unlike <c>emit</c> it carries on past compile errors and untracked files, recording both, so a
    /// draft can be made of a repository mid-change. That is why its map may only go in the cache.
    /// </summary>
    private static async Task<int> FactsAsync(
        string root,
        SourceScope scope,
        DiscoveryResult discovery,
        Options options)
    {
        if (discovery.Projects.Count == 0)
        {
            return Error(
                "no projects discovered, so there is nothing to describe. Run "
                + "`codegraph --list-projects` to see what discovery looked at.");
        }

        string factsPath;
        string? mapPath = null;
        try
        {
            factsPath = InRepository(root, "--out", options.Map ?? CacheDirectory + "/facts.json");
            if (options.MapOut != null)
            {
                mapPath = InRepository(root, "--map-out", options.MapOut);
                if (!mapPath.StartsWith(CacheDirectory + "/", StringComparison.Ordinal))
                {
                    return UsageError(
                        "--map-out must be under " + CacheDirectory + "/; use emit for a map you commit");
                }
            }
        }
        catch (ArgumentException exception)
        {
            return UsageError(exception.Message);
        }

        Stopwatch wall = Stopwatch.StartNew();
        CodeGraphSession? opened;
        try
        {
            opened = await CodeGraphSession
                .OpenAsync(root, discovery.Projects, new SessionOptions(options.Tfm ?? scope.Tfm, !options.NoRestore))
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            return Error(exception.Message);
        }

        using CodeGraphSession session = opened;
        Console.WriteLine(
            "codegraph: " + session.Solution.Projects.Count() + " project(s) loaded in "
            + session.LoadSeconds.ToString("F1") + " s; reading method bodies");
        FactsDocument facts = await FactsExtractor.ExtractAsync(session, root, scope).ConfigureAwait(false);
        facts.UntrackedFiles.AddRange(GitBlobs.UntrackedSources(root, scope));
        facts.Config = options.Config == null ? null : InRepository(root, "--config", options.Config);

        if (mapPath != null)
        {
            Console.WriteLine("codegraph: building the map");
            EmitResult result = await RoslynGraph.EmitAsync(session, root, scope, false).ConfigureAwait(false);
            facts.CompilationErrors = result.CompilationErrors;
            facts.CompilationErrorSamples.AddRange(result.CompilationErrorSamples);
            WriteOutput(root, mapPath, ImplMap.Serialize(result.Document));
            Console.WriteLine("codegraph: wrote " + mapPath);
        }
        else
        {
            foreach ((_, Compilation compilation) in session.GetCompilations())
            {
                foreach (Diagnostic diagnostic in compilation.GetDiagnostics()
                    .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
                {
                    facts.CompilationErrors++;
                    if (facts.CompilationErrorSamples.Count < 5)
                    {
                        facts.CompilationErrorSamples.Add(diagnostic.ToString());
                    }
                }
            }
        }

        WriteOutput(root, factsPath, Facts.Serialize(facts));
        Console.WriteLine(
            "codegraph: " + facts.Types.Count + " type(s), " + facts.Methods.Count + " method(s), "
            + facts.Methods.Count(method => method.Entry != null) + " entry point(s), "
            + facts.Methods.Sum(method => method.Steps.Count(step => step.External != null))
            + " call(s) leaving the process");
        Console.WriteLine(
            "codegraph: wrote " + factsPath + " in " + wall.Elapsed.TotalSeconds.ToString("F1") + " s");

        if (facts.CompilationErrors > 0)
        {
            Console.Error.WriteLine(
                "codegraph: warning: " + facts.CompilationErrors + " compilation error(s), so some calls "
                + "may be missing. The first: " + facts.CompilationErrorSamples[0]);
        }

        if (facts.UntrackedFiles.Count > 0)
        {
            Console.Error.WriteLine(
                "codegraph: warning: " + facts.UntrackedFiles.Count
                + " untracked source file(s) are left out; `git add` them to include them");
        }

        return 0;
    }

    /// <summary>Writes a file in the repository. The cache directory is kept out of git by itself.</summary>
    private static void WriteOutput(string root, string relativePath, string text)
    {
        string output = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        if (relativePath.StartsWith(CacheDirectory + "/", StringComparison.Ordinal))
        {
            string ignore = Path.Combine(root, CacheDirectory, ".gitignore");
            if (!File.Exists(ignore))
            {
                File.WriteAllText(ignore, "*\n");
            }
        }

        File.WriteAllText(output, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    /// <summary>Returns the discovered projects that have never been restored.</summary>
    /// <remarks>
    /// The session restores these itself; this list exists so the refusal path can name them instead
    /// of pointing at one repository's solution file.
    /// </remarks>
    private static IReadOnlyList<string> ProjectsWithoutAssets(
        string root,
        IReadOnlyList<DiscoveredProject> projects)
    {
        List<string> missing = new();
        foreach (DiscoveredProject project in projects)
        {
            string directory = Path.GetDirectoryName(project.RelativePath.Replace('/', Path.DirectorySeparatorChar))
                ?? string.Empty;
            string assets = Path.Combine(root, directory, "obj", "project.assets.json");
            if (!File.Exists(assets))
            {
                missing.Add(project.RelativePath);
            }
        }

        return missing;
    }

    /// <summary>
    /// Explains the restore state after a failed load, naming projects rather than one repository's
    /// solution file: which projects still have no <c>obj/project.assets.json</c> and what to do, or
    /// that the automatic restore ran and the failure is something else.
    /// </summary>
    private static void ReportAssets(
        CodeGraphSession session,
        IReadOnlyList<string> missingBefore,
        bool noRestore)
    {
        List<string> stillMissing = new();
        foreach (DiscoveredProject project in session.ProjectsMissingAssets)
        {
            stillMissing.Add(project.RelativePath);
        }

        if (stillMissing.Count == 0 && noRestore)
        {
            stillMissing.AddRange(missingBefore);
        }

        if (stillMissing.Count == 0)
        {
            if (missingBefore.Count > 0)
            {
                Console.Error.WriteLine(
                    "codegraph: `dotnet restore` was run for " + missingBefore.Count
                    + " project(s) that had no obj/project.assets.json before this run; if they still "
                    + "fail to load, the restore did not produce a usable build. Run "
                    + "`dotnet restore <project>` yourself to see why.");
            }

            return;
        }

        Console.Error.WriteLine(
            "codegraph: " + stillMissing.Count + " project(s) have no obj/project.assets.json:");
        foreach (string project in stillMissing)
        {
            Console.Error.WriteLine("  " + project);
        }

        Console.Error.WriteLine(noRestore
            ? "codegraph: run `dotnet restore <project>` for those, or re-run without --no-restore so "
                + "codegraph restores them automatically."
            : "codegraph: codegraph restored them on this run and they still have no assets, so run "
                + "`dotnet restore <project>` yourself to see the restore error.");
    }

    /// <summary>
    /// Resolves a command-line path against the repository root and refuses one that leaves it, so a
    /// run can never read or write outside the checkout it was started in.
    /// </summary>
    /// <exception cref="ArgumentException">The value is rooted or resolves outside the repository.</exception>
    private static string InRepository(string root, string option, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);

        if (Path.IsPathRooted(value) || value.StartsWith('/') || value.StartsWith('\\'))
        {
            throw new ArgumentException(
                option + " must be a repository-relative path, not '" + value + "'");
        }

        string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string full = Path.GetFullPath(Path.Combine(rootFull, value));
        if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException(option + " '" + value + "' resolves outside the repository");
        }

        return SourceScope.ToSlashPath(Path.GetRelativePath(rootFull, full));
    }

    private static string Join(IReadOnlyList<string> values)
    {
        return values.Count == 0 ? "(none)" : string.Join(", ", values);
    }

    private static int Error(string message)
    {
        Console.Error.WriteLine("codegraph: " + message);
        return 2;
    }

    private static int UsageError(string message)
    {
        Console.Error.WriteLine("codegraph: " + message);
        Console.Error.WriteLine();
        Console.Error.WriteLine(Usage);
        return 2;
    }

    private sealed class Options
    {
        public bool Help { get; private set; }

        public bool Staged { get; private set; }

        public bool Head { get; private set; }

        public bool AllEdges { get; private set; }

        public bool NoCache { get; private set; }

        public bool NoRestore { get; private set; }

        public bool ListProjects { get; private set; }

        public string? Map { get; private set; }

        public string? Config { get; private set; }

        public string? MapOut { get; private set; }

        public string? Tfm { get; private set; }

        public string? File { get; private set; }

        public string? Symbol { get; private set; }

        public int? Depth { get; private set; }

        public int? Limit { get; private set; }

        public List<string> Positional { get; } = new();

        public static Options Parse(string[] args)
        {
            Options options = new();
            for (int index = 0; index < args.Length; index++)
            {
                string argument = args[index];
                switch (argument)
                {
                    case "--help":
                    case "-h":
                        options.Help = true;
                        break;

                    case "--staged":
                        options.Staged = true;
                        break;

                    case "--head":
                        options.Head = true;
                        break;

                    case "--all-edges":
                        options.AllEdges = true;
                        break;

                    case "--no-cache":
                        options.NoCache = true;
                        break;

                    case "--no-restore":
                        options.NoRestore = true;
                        break;

                    case "--list-projects":
                        options.ListProjects = true;
                        break;

                    case "--out":
                    case "--map":
                    case "--map-out":
                    case "--config":
                    case "--tfm":
                    case "--file":
                    case "--symbol":
                    case "--depth":
                    case "--limit":
                        if (index + 1 >= args.Length)
                        {
                            throw new ArgumentException(argument + " requires a value");
                        }

                        string value = args[++index];
                        switch (argument)
                        {
                            case "--out":
                            case "--map":
                                options.Map = value;
                                break;

                            case "--config":
                                options.Config = value.Replace('\\', '/');
                                break;

                            case "--map-out":
                                options.MapOut = value;
                                break;

                            case "--tfm":
                                options.Tfm = value;
                                break;

                            case "--file":
                                options.File = value.Replace('\\', '/');
                                break;

                            case "--symbol":
                                options.Symbol = value;
                                break;

                            case "--limit":
                                if (!int.TryParse(value, out int limit) || limit < 1)
                                {
                                    throw new ArgumentException("--limit requires a positive integer");
                                }

                                options.Limit = limit;
                                break;

                            default:
                                if (!int.TryParse(value, out int depth))
                                {
                                    throw new ArgumentException("--depth requires an integer");
                                }

                                options.Depth = depth;
                                break;
                        }

                        break;

                    default:
                        if (argument.StartsWith('-'))
                        {
                            throw new ArgumentException("unknown option '" + argument + "'");
                        }

                        options.Positional.Add(argument);
                        break;
                }
            }

            return options;
        }
    }
}

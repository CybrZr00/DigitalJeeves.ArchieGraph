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
    private const string DefaultMapPath = "docs/impl-map.json";

    private const string Usage = """
        codegraph <command> [options]

          emit     [--out docs/impl-map.json] [--tfm net10.0] [--all-edges]
                   Build the map from the four projects and write canonical JSON. Refuses when a
                   source file under src/ or tests/ is untracked, because the map is built from the
                   index and would silently omit it: stage it or delete it.

          check    [--staged | --head] [--file <path>] [--map <path>]
                   Compare the map with the staged index (--staged) or HEAD (--head, default).
                   Exit 0 = match, 1 = drift, 2 = usage or load error.

          status   [--map <path>]
                   Compare the on-disk map with the working tree. Prints "map is N files behind".

          query    <name> [--limit N] [--map <path>]
                   Read the map and report one type or file: declaration site, edges, tests.
                   No Roslyn, no project load. Use this instead of reading the JSON.

          callers  --symbol <name> [--depth N] [--tfm net10.0] [--no-cache]
                   Live query: who calls a type or member, with file:line. Depth 1 is direct.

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
            Console.Error.WriteLine("codegraph: " + exception.Message);
            return 2;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Console.Error.WriteLine("codegraph: " + exception.GetType().Name + ": " + exception.Message);
            return 2;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
        {
            Console.WriteLine(Usage);
            return 0;
        }

        string command = args[0];
        Options options;
        try
        {
            options = Options.Parse(args.Skip(1).ToArray());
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
            Console.Error.WriteLine("codegraph: " + exception.Message);
            return 2;
        }

        return command switch
        {
            "emit" => await EmitAsync(root, options).ConfigureAwait(false),
            "check" => Check(root, options),
            "status" => Status(root, options),
            "query" => Query(root, options),
            "callers" => await CallersAsync(root, options).ConfigureAwait(false),
            _ => UsageError("unknown command '" + command + "'"),
        };
    }

    private static async Task<int> EmitAsync(string root, Options options)
    {
        // The map is built from the index. A new file that is still untracked would be missing
        // from it, and both emit and status would call the result current; the pre-commit hook
        // would then fail after a gate run. Refuse here instead, before any project loads.
        IReadOnlyList<string> untracked = GitBlobs.UntrackedSources(root);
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

        string mapPath = options.Map ?? DefaultMapPath;
        string output = Path.Combine(root, mapPath.Replace('/', Path.DirectorySeparatorChar));
        Stopwatch wall = Stopwatch.StartNew();

        using CodeGraphSession session = await CodeGraphSession
            .OpenAsync(root, options.Tfm ?? CodeGraphSession.DefaultTfm)
            .ConfigureAwait(false);

        EmitResult result = await RoslynGraph
            .EmitAsync(session, root, options.AllEdges)
            .ConfigureAwait(false);

        if (result.CompilationErrors > 0)
        {
            Console.Error.WriteLine(
                "codegraph: the scoped projects do not compile (" + result.CompilationErrors
                + " error(s)); refusing to write a map from an unresolved tree.");
            foreach (string sample in result.CompilationErrorSamples)
            {
                Console.Error.WriteLine("  " + sample);
            }

            Console.Error.WriteLine(
                "codegraph: run `dotnet restore Jackcess.slnx`, then retry. A fresh worktree without "
                + "obj/project.assets.json is the usual cause.");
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

        Console.WriteLine(
            "codegraph: " + session.Solution.Projects.Count() + " project(s), pinned to "
            + (options.Tfm ?? CodeGraphSession.DefaultTfm)
            + ", loaded in " + session.LoadSeconds.ToString("F1") + " s");
        foreach ((string project, int types) in result.TypesPerProject.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            Console.WriteLine("  " + project + ": " + types + " type(s)");
        }

        Console.WriteLine(
            "codegraph: " + result.TypeNodes + " type node(s), " + result.FileNodes + " file node(s), "
            + result.AllEdges + " edge(s) all / " + result.CrossFileEdges + " cross-file, "
            + result.Tests + " test(s) (" + result.TestsWithTypes + " naming a src/ type, "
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
            "codegraph: " + result.CompilationErrors + " compilation error(s) in the scoped projects");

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

    private static int Check(string root, Options options)
    {
        if (options.Staged && options.Head)
        {
            return UsageError("--staged and --head are mutually exclusive");
        }

        bool staged = options.Staged;
        string mapPath = options.Map ?? DefaultMapPath;
        string? text = staged
            ? GitBlobs.ReadFromIndex(root, mapPath)
            : GitBlobs.ReadAtHead(root, mapPath);

        if (text == null)
        {
            Console.Error.WriteLine(
                "codegraph: no map at " + mapPath + " in " + (staged ? "the index" : "HEAD")
                + "; run: codegraph emit --out " + mapPath);
            return 2;
        }

        ImplMapDocument document;
        try
        {
            document = ImplMap.Deserialize(text);
        }
        catch (InvalidDataException exception)
        {
            Console.Error.WriteLine("codegraph: " + mapPath + ": " + exception.Message);
            return 2;
        }

        IReadOnlyDictionary<string, string> tree = staged
            ? GitBlobs.Index(root)
            : GitBlobs.TreeAtHead(root);

        IReadOnlyList<ManifestDrift> drift = ManifestCheck.Compare(document, tree, options.File);
        if (drift.Count == 0)
        {
            Console.WriteLine(
                "codegraph: map matches " + tree.Count + " source file(s) in "
                + (staged ? "the index" : "HEAD"));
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

    private static int Status(string root, Options options)
    {
        string mapPath = options.Map ?? DefaultMapPath;
        string path = Path.Combine(root, mapPath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            Console.Error.WriteLine("codegraph: no map at " + mapPath + "; run: codegraph emit");
            return 2;
        }

        ImplMapDocument document;
        try
        {
            document = ImplMap.Deserialize(File.ReadAllText(path));
        }
        catch (InvalidDataException exception)
        {
            Console.Error.WriteLine("codegraph: " + mapPath + ": " + exception.Message);
            return 2;
        }

        IReadOnlyDictionary<string, string> tree = GitBlobs.WorkingTree(root);
        IReadOnlyList<ManifestDrift> drift = ManifestCheck.Compare(document, tree);
        IReadOnlyList<string> untracked = GitBlobs.UntrackedSources(root);
        if (drift.Count == 0 && untracked.Count == 0)
        {
            Console.WriteLine(
                "codegraph: map is up to date with the working tree (" + tree.Count + " source file(s))");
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

    private static int Query(string root, Options options)
    {
        string? symbol = options.Symbol ?? options.Positional.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(symbol))
        {
            return UsageError("query requires a type or file name");
        }

        string mapPath = options.Map ?? DefaultMapPath;
        string path = Path.Combine(root, mapPath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            Console.Error.WriteLine("codegraph: no map at " + mapPath + "; run: codegraph emit");
            return 2;
        }

        ImplMapDocument document;
        try
        {
            document = ImplMap.Deserialize(File.ReadAllText(path));
        }
        catch (InvalidDataException exception)
        {
            Console.Error.WriteLine("codegraph: " + mapPath + ": " + exception.Message);
            return 2;
        }

        IReadOnlyList<ManifestDrift> drift = ManifestCheck.Compare(document, GitBlobs.WorkingTree(root));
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

    private static async Task<int> CallersAsync(string root, Options options)    {
        if (string.IsNullOrWhiteSpace(options.Symbol))
        {
            return UsageError("callers requires --symbol <name>");
        }

        int depth = options.Depth ?? 1;
        if (depth < 1 || depth > 8)
        {
            return UsageError("--depth must be between 1 and 8");
        }

        string tfm = options.Tfm ?? CodeGraphSession.DefaultTfm;
        string cacheKey = CallerCacheKey(root, tfm, options.Symbol, depth);
        string cachePath = Path.Combine(CallerCacheDirectory(), cacheKey + ".txt");

        if (!options.NoCache && File.Exists(cachePath))
        {
            Console.Write(File.ReadAllText(cachePath));
            Console.WriteLine("codegraph: cache hit (" + cachePath + ")");
            return 0;
        }

        Stopwatch wall = Stopwatch.StartNew();
        using CodeGraphSession session = await CodeGraphSession.OpenAsync(root, tfm).ConfigureAwait(false);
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
            File.WriteAllText(cachePath, rendered, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        return 0;
    }

    private static string CallerCacheDirectory()
    {
        return Path.Combine(Path.GetTempPath(), "codegraph-cache", "callers");
    }

    /// <summary>
    /// Keys the query cache on the pinned framework, the query, and the identity of every tracked
    /// source file as the working tree has it. A stale cache would answer for code that is gone.
    /// </summary>
    private static string CallerCacheKey(string root, string tfm, string symbol, int depth)
    {
        StringBuilder key = new();
        key.Append(tfm).Append('\n').Append(depth).Append('\n').Append(symbol).Append('\n');
        foreach (string path in GitBlobs.TrackedPaths(root))
        {
            FileInfo info = new(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
            key.Append(path).Append('=')
                .Append(info.Exists ? info.Length : -1).Append(':')
                .Append(info.Exists ? info.LastWriteTimeUtc.Ticks : 0).Append('\n');
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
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

        public string? Map { get; private set; }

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

                    case "--out":
                    case "--map":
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

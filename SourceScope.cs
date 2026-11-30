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
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DigitalJeeves.ArchieGraph;

/// <summary>
/// Which repository paths the map tracks, and how projects are discovered: the optional
/// <c>codegraph.json</c> resolved once and handed to every command.
/// </summary>
/// <remarks>
/// <para>
/// This is the single answer to "is this path part of the map", replacing the hardcoded
/// <c>src/</c> and <c>tests/</c> prefix tests that used to live in <see cref="ImplMap.IsSourcePath"/>.
/// A path is in scope when it has a canonical shape, is a file kind the map tracks, and is not
/// excluded. Every match is ordinal and case-sensitive on slash-separated repository-relative paths,
/// so <c>Src/A.cs</c> and <c>src/A.cs</c> are different files, exactly as git treats them.
/// </para>
/// <para>
/// The tracked kinds are C# files (<c>*.cs</c>) and the project and build files whose contents change
/// what the map should contain: <c>*.csproj</c>, <c>*.sln</c>, <c>*.slnx</c>,
/// <c>Directory.Build.props</c> and <c>Directory.Packages.props</c>. Adding or editing a project is
/// therefore drift, not a silent no-op. Only C# files become file nodes; the project files are in the
/// drift set, not in the graph.
/// </para>
/// <para>
/// This file holds no Roslyn, so it is linked into the test project with <see cref="ImplMap"/>,
/// <see cref="ManifestCheck"/>, <see cref="MapQuery"/>, <see cref="GitBlobs"/>,
/// <see cref="GitProcess"/> and <see cref="ProjectDiscovery"/>.
/// </para>
/// </remarks>
public sealed class SourceScope
{
    /// <summary>The configuration file this scope is read from, repository-relative.</summary>
    public const string DefaultConfigPath = "codegraph.json";

    /// <summary>The map path used when neither the command line nor the configuration names one.</summary>
    public const string DefaultMapPath = "docs/impl-map.json";

    /// <summary>The largest configuration file that is read, in bytes. A bigger one is an error.</summary>
    public const int MaxConfigBytes = 64 * 1024;

    /// <summary>The configuration keys this build understands; every other key is an error.</summary>
    private static readonly string[] KnownKeys = { "exclude", "include", "testProjects", "tfm", "map" };

    /// <summary>The git pathspec prefilter; see <see cref="Pathspecs"/>.</summary>
    /// <remarks>
    /// Every entry starts with <c>*</c> on purpose. git matches a pathspec that contains no wildcard
    /// as a literal path (or a leading directory), so a bare <c>Directory.Build.props</c> would only
    /// ever find the root copy and a nested <c>src/Directory.Build.props</c> would silently vanish
    /// from the index read while still appearing at HEAD, which hashes its whole tree. A non-magic
    /// <c>*</c> matches across <c>/</c>, so this list finds the file at any depth.
    /// </remarks>
    private static readonly string[] PathspecList =
    {
        "*.cs",
        "*.csproj",
        "*.sln",
        "*.slnx",
        "*Directory.Build.props",
        "*Directory.Packages.props",
    };

    private readonly string? _tfm;
    private readonly string _mapPath;
    private readonly IReadOnlyList<string> _exclude;
    private readonly IReadOnlyList<string> _include;
    private readonly IReadOnlyList<string> _testProjects;
    private readonly IReadOnlyList<Glob> _excludeGlobs;
    private readonly IReadOnlyList<Glob> _includeGlobs;
    private readonly IReadOnlyList<Glob> _testProjectGlobs;
    private readonly string _configHash;

    /// <summary>Creates a scope. Use <see cref="Parse"/> or <see cref="Load"/>.</summary>
    private SourceScope(
        string? tfm,
        string mapPath,
        IReadOnlyList<string> exclude,
        IReadOnlyList<string> include,
        IReadOnlyList<string> testProjects,
        string configHash)
    {
        _tfm = tfm;
        _mapPath = mapPath;
        _exclude = exclude;
        _include = include;
        _testProjects = testProjects;
        _excludeGlobs = Compile(exclude);
        _includeGlobs = Compile(include);
        _testProjectGlobs = Compile(testProjects);
        _configHash = configHash;
    }

    /// <summary>The target framework to prefer, or <c>null</c> to let each project pick its highest.</summary>
    /// <remarks>From <c>--tfm</c> when the command line names one, otherwise from the configuration.</remarks>
    public string? Tfm => _tfm;

    /// <summary>The repository-relative map path from the configuration, or <see cref="DefaultMapPath"/>.</summary>
    public string MapPath => _mapPath;

    /// <summary>The <c>exclude</c> globs, ordinal by the order they appear in the configuration.</summary>
    public IReadOnlyList<string> Exclude => _exclude;

    /// <summary>The <c>include</c> globs that narrow project discovery; empty means every project.</summary>
    public IReadOnlyList<string> Include => _include;

    /// <summary>The <c>testProjects</c> globs that force a project to be a test project.</summary>
    public IReadOnlyList<string> TestProjects => _testProjects;

    /// <summary>
    /// A lowercase 64-hex SHA-256 of the exact configuration text this scope was parsed from, or of
    /// the empty string when no configuration file was found.
    /// </summary>
    /// <remarks>
    /// It keys the caller cache: a cache entry computed under one scope must not answer under
    /// another, and the resolved globs are not safe to embed in a file name.
    /// </remarks>
    public string ConfigHash => _configHash;

    /// <summary>
    /// The git pathspecs that prefilter every tree read: <c>*.cs</c> plus the project and build file
    /// names, each matching at any depth.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is a prefilter only. git's non-magic pathspecs match by prefix and treat a wildcard-free
    /// entry as a literal path, so every entry carries a leading <c>*</c> (which crosses <c>/</c>) to
    /// reach nested copies: <c>*Directory.Build.props</c> finds <c>src/Directory.Build.props</c>,
    /// which a bare <c>Directory.Build.props</c> would not.
    /// </para>
    /// <para>
    /// Because the match is a prefilter it is allowed to be too wide: <c>*Directory.Build.props</c>
    /// also matches <c>src/FooDirectory.Build.props</c>, and git knows nothing about <c>exclude</c>.
    /// The code filter (<see cref="IsSource"/>) is what decides. Both halves must agree, which is why
    /// this list and <see cref="IsTrackableFile"/> live in the same file.
    /// </para>
    /// </remarks>
    public IReadOnlyList<string> Pathspecs => PathspecList;

    /// <summary>Parses configuration text into a scope, without touching the file system.</summary>
    /// <param name="json">The text, for example the contents of <c>codegraph.json</c>.</param>
    /// <param name="sourceLabel">Where the text came from, for error messages: a path, or <c>--config</c>.</param>
    /// <returns>The parsed scope.</returns>
    /// <remarks>
    /// <para>
    /// Keys are <c>exclude</c>, <c>include</c>, <c>testProjects</c>, <c>tfm</c> and <c>map</c>, read
    /// case-insensitively and allowing comments and trailing commas, as the map reader does. An
    /// unknown key is an error, not something to ignore: <c>"excludes"</c> silently doing nothing
    /// would leave a user certain that a directory was out of scope when it was not.
    /// </para>
    /// <para>
    /// Glob syntax: <c>*</c> matches any run of characters except <c>/</c>, <c>**</c> matches any run
    /// including <c>/</c> (<c>**/</c> also matches zero directories), <c>?</c> matches one character
    /// except <c>/</c>, everything else is literal, and a trailing <c>/</c> means "this directory and
    /// everything under it" (<c>samples/</c> is <c>samples/**</c>). Matching is a hand-written
    /// single-pass match, not a regular expression, so a pathological glob cannot hang the tool.
    /// </para>
    /// <para>
    /// A bad glob is refused with a message naming it: empty or whitespace, rooted
    /// (<c>/src</c>), containing a backslash, containing <c>//</c>, or containing a <c>..</c>
    /// segment. <c>tfm</c> must be a non-blank moniker and <c>map</c> a canonical relative path.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidDataException">
    /// The text is not valid JSON, is <c>null</c>, holds an unknown key, or holds a value that is not
    /// a string, a string array, or a well-formed glob. The message lists every problem on its own
    /// line.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="sourceLabel"/> is null or blank.</exception>
    public static SourceScope Parse(string json, string sourceLabel)
    {
        if (string.IsNullOrWhiteSpace(sourceLabel))
        {
            throw new ArgumentException("the configuration source label is blank", nameof(sourceLabel));
        }

        if (json is null)
        {
            throw Problems(sourceLabel, new[] { "the configuration text is null" });
        }

        // The cap is checked before the parse, so a huge file is refused for its size rather than
        // for whatever the JSON reader makes of the first 64 KiB.
        if (Encoding.UTF8.GetByteCount(json) > MaxConfigBytes)
        {
            throw TooLarge(sourceLabel);
        }

        JsonDocument parsed;
        try
        {
            parsed = JsonDocument.Parse(json, ReadOptions);
        }
        catch (JsonException exception)
        {
            throw Problems(
                sourceLabel,
                new[] { "the text is not valid JSON: " + exception.Message });
        }

        using (parsed)
        {
            JsonElement root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw Problems(
                    sourceLabel,
                    new[] { "the configuration must be a JSON object, not " + Describe(root) });
            }

            List<string> problems = new();
            List<string> exclude = new();
            List<string> include = new();
            List<string> testProjects = new();
            string? tfm = null;
            string map = DefaultMapPath;

            foreach (JsonProperty property in root.EnumerateObject())
            {
                string key = property.Name;
                if (string.Equals(key, "exclude", StringComparison.OrdinalIgnoreCase))
                {
                    exclude = ReadGlobs(problems, "exclude", property.Value);
                }
                else if (string.Equals(key, "include", StringComparison.OrdinalIgnoreCase))
                {
                    include = ReadGlobs(problems, "include", property.Value);
                }
                else if (string.Equals(key, "testProjects", StringComparison.OrdinalIgnoreCase))
                {
                    testProjects = ReadGlobs(problems, "testProjects", property.Value);
                }
                else if (string.Equals(key, "tfm", StringComparison.OrdinalIgnoreCase))
                {
                    tfm = ReadString(problems, "tfm", property.Value);
                }
                else if (string.Equals(key, "map", StringComparison.OrdinalIgnoreCase))
                {
                    string? value = ReadString(problems, "map", property.Value);
                    if (value != null)
                    {
                        if (HasCanonicalPathShape(value))
                        {
                            map = value;
                        }
                        else
                        {
                            problems.Add(
                                "map: must be a canonical repository-relative path: '" + value + "'");
                        }
                    }
                }
                else
                {
                    problems.Add(
                        "unknown key '" + key + "' (known keys are "
                        + string.Join(", ", KnownKeys) + ")");
                }
            }

            if (problems.Count > 0)
            {
                throw Problems(sourceLabel, problems);
            }

            return new SourceScope(tfm, map, exclude, include, testProjects, HashText(json));
        }
    }

    /// <summary>
    /// Loads the scope for a repository, reading the configuration from the working tree, the index
    /// or <c>HEAD</c>, in that order.
    /// </summary>
    /// <param name="root">The repository root, absolute.</param>
    /// <param name="configPath">
    /// The repository-relative configuration path; <c>null</c> for <see cref="DefaultConfigPath"/>.
    /// Slashes are normalised, but a rooted path or one containing <c>..</c> is refused.
    /// </param>
    /// <returns>
    /// The configured scope, or a default scope when the default path is absent everywhere. Every
    /// command builds this once, so <c>emit</c>, <c>check --staged</c> and <c>check --head</c> all
    /// apply the same scope.
    /// </returns>
    /// <remarks>
    /// The three-source fallback is what makes the staged check meaningful: a repository that has
    /// committed its configuration but not yet checked it out still gets it. Reading the working tree
    /// first means an uncommitted edit to the configuration takes effect immediately, which is the
    /// behaviour a user editing globs expects; the more conservative order would make the file look
    /// ignored.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="root"/> is null or blank.</exception>
    /// <exception cref="InvalidDataException">
    /// An explicitly named <paramref name="configPath"/> exists nowhere, is larger than
    /// <see cref="MaxConfigBytes"/>, or does not parse.
    /// </exception>
    /// <exception cref="GitBlobs.GitException">git failed while reading the index or <c>HEAD</c>.</exception>
    public static SourceScope Load(string root, string? configPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);

        bool namedExplicitly = configPath != null;
        string relative;
        if (configPath == null)
        {
            relative = DefaultConfigPath;
        }
        else
        {
            relative = ToSlashPath(configPath.Trim());
            if (!HasCanonicalPathShape(relative))
            {
                throw Problems(
                    relative.Length == 0 ? "(empty)" : relative,
                    new[] { "the configuration path must be repository-relative and inside the repository" });
            }
        }

        string full = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

        // 1. The working tree: an uncommitted edit to the globs takes effect immediately.
        if (File.Exists(full))
        {
            // The length is checked before the read, so a 10 MB file is never loaded whole.
            if (new FileInfo(full).Length > MaxConfigBytes)
            {
                throw TooLarge(relative);
            }

            return Parse(File.ReadAllText(full, Encoding.UTF8), relative);
        }

        // 2. The index: a staged but uncommitted configuration still applies to `check --staged`.
        string? staged = GitBlobs.ReadFromIndex(root, relative);
        if (staged != null)
        {
            return Parse(Checked(relative, staged), relative);
        }

        // 3. HEAD: a configuration committed to the branch applies to `check --head` and to a clone
        // that has not checked it out yet.
        string? committed = GitBlobs.ReadAtHead(root, relative);
        if (committed != null)
        {
            return Parse(Checked(relative, committed), relative);
        }

        if (namedExplicitly)
        {
            throw Problems(
                relative,
                new[]
                {
                    "the named configuration does not exist in the working tree, the index or HEAD",
                });
        }

        return new SourceScope(
            null,
            DefaultMapPath,
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<string>(),
            HashText(""));
    }

    /// <summary>Returns <c>true</c> when <paramref name="path"/> has a canonical repository-relative shape.</summary>
    /// <param name="path">The candidate: relative, slash-separated, no <c>..</c>, no <c>//</c>.</param>
    /// <returns><c>false</c> for a rooted path, a backslash, <c>./</c>, <c>../</c>, <c>//</c> or an empty path.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    /// <remarks>
    /// The shape rules are unchanged from the old <see cref="ImplMap.IsCanonicalSourcePath"/>: what
    /// changed is only which files are eligible. A map is still rejected for naming a path that could
    /// escape the repository.
    /// </remarks>
    public static bool HasCanonicalPathShape(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (path.Length == 0
            || path.Contains('\\', StringComparison.Ordinal)
            || Path.IsPathRooted(path))
        {
            return false;
        }

        foreach (string segment in path.Split('/'))
        {
            // An empty segment covers "", "//", a leading "/" and a trailing "/"; the dotted
            // segments are the other two ways a path could escape the repository.
            if (segment.Length == 0
                || string.Equals(segment, ".", StringComparison.Ordinal)
                || string.Equals(segment, "..", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns <c>true</c> when <paramref name="path"/> ends with <c>.cs</c>, ordinal and case-sensitive.</summary>
    /// <param name="path">The candidate.</param>
    /// <returns><c>true</c> for <c>A.cs</c> and <c>src/A.cs</c>; <c>false</c> for <c>A.CS</c> and <c>A.csproj</c>.</returns>
    /// <remarks>Only these files become file nodes, tests and types; project files are drift only.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static bool IsCSharpFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.EndsWith(".cs", StringComparison.Ordinal);
    }

    /// <summary>Returns <c>true</c> when <paramref name="path"/> is a tracked project or build file.</summary>
    /// <param name="path">The candidate.</param>
    /// <returns>
    /// <c>true</c> when the file name ends with <c>.csproj</c>, <c>.sln</c> or <c>.slnx</c>, or is
    /// exactly <c>Directory.Build.props</c> or <c>Directory.Packages.props</c>, at any depth.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static bool IsProjectOrBuildFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        string name = path[(path.LastIndexOf('/') + 1)..];
        return name.EndsWith(".csproj", StringComparison.Ordinal)
            || name.EndsWith(".sln", StringComparison.Ordinal)
            || name.EndsWith(".slnx", StringComparison.Ordinal)
            || string.Equals(name, "Directory.Build.props", StringComparison.Ordinal)
            || string.Equals(name, "Directory.Packages.props", StringComparison.Ordinal);
    }

    /// <summary>Returns <c>true</c> when <paramref name="path"/> is either kind the map tracks.</summary>
    /// <param name="path">The candidate.</param>
    /// <returns><see cref="IsCSharpFile"/> or <see cref="IsProjectOrBuildFile"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static bool IsTrackableFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return IsCSharpFile(path) || IsProjectOrBuildFile(path);
    }

    /// <summary>Replaces every backslash with a slash, so the result can be compared ordinally.</summary>
    /// <param name="path">A path with either separator.</param>
    /// <returns>The same path, slash-separated.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static string ToSlashPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Replace('\\', '/');
    }

    /// <summary>Returns <paramref name="path"/> relative to <paramref name="root"/>, slash-separated.</summary>
    /// <param name="root">The repository root, absolute.</param>
    /// <param name="path">An absolute path, normally from MSBuild or a solution file.</param>
    /// <returns>
    /// The repository-relative path, or the slash-normalised input when it is not under the root (a
    /// referenced project outside the repository must not be mistaken for a tracked one).
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="root"/> or <paramref name="path"/> is null or blank.</exception>
    public static string Relative(string root, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        bool outside = relative.Equals("..", StringComparison.Ordinal)
            || relative.StartsWith("../", StringComparison.Ordinal)
            || relative.StartsWith("..\\", StringComparison.Ordinal)
            || Path.IsPathRooted(relative);
        return outside ? ToSlashPath(path) : ToSlashPath(relative);
    }

    /// <summary>Returns <c>true</c> when <paramref name="path"/> is part of the map under this scope.</summary>
    /// <param name="path">A repository-relative, slash-separated path.</param>
    /// <returns>
    /// <c>true</c> when the path has a canonical shape (when it is relative; an absolute input is
    /// refused), is a <see cref="IsTrackableFile"/>, and matches no <c>exclude</c> glob.
    /// </returns>
    /// <remarks>This is the predicate that replaces the <c>src/</c> and <c>tests/</c> prefix tests.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public bool IsSource(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        return HasCanonicalPathShape(path)
            && IsTrackableFile(path)
            && !IsExcluded(path);
    }

    /// <summary>Returns <c>true</c> when <paramref name="path"/> matches any <c>exclude</c> glob.</summary>
    /// <param name="path">A repository-relative, slash-separated path.</param>
    /// <returns><c>true</c> when excluded. It says nothing about the file kind.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public bool IsExcluded(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return MatchesAny(_excludeGlobs, path);
    }

    /// <summary>Returns <c>true</c> when discovery should load <paramref name="relativeProjectPath"/>.</summary>
    /// <param name="relativeProjectPath">The project path, repository-relative and slash-separated.</param>
    /// <returns>
    /// <c>false</c> when the project matches an <c>exclude</c> glob, or when <c>include</c> is
    /// non-empty and the project matches none of its globs; <c>true</c> otherwise.
    /// </returns>
    /// <remarks>
    /// <c>include</c> is the narrowing tool for a monorepo: listing <c>src/**</c> keeps the library
    /// projects and drops the samples without naming each sample.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="relativeProjectPath"/> is null.</exception>
    public bool IncludesProject(string relativeProjectPath)
    {
        ArgumentNullException.ThrowIfNull(relativeProjectPath);

        if (IsExcluded(relativeProjectPath))
        {
            // An exclude glob wins over include: it is the more specific and more dangerous of the
            // two, and a project outside the map must not be loaded through include.
            return false;
        }

        return _includeGlobs.Count == 0 || MatchesAny(_includeGlobs, relativeProjectPath);
    }

    /// <summary>Returns <c>true</c> when <c>testProjects</c> forces <paramref name="relativeProjectPath"/> to be a test project.</summary>
    /// <param name="relativeProjectPath">The project path, repository-relative and slash-separated.</param>
    /// <returns><c>true</c> when any <c>testProjects</c> glob matches it.</returns>
    /// <remarks>
    /// The override exists for a test project that has neither a test SDK package reference nor a
    /// <c>.Tests</c> suffix, which no heuristic can recognise.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="relativeProjectPath"/> is null.</exception>
    public bool ForcesTestProject(string relativeProjectPath)
    {
        ArgumentNullException.ThrowIfNull(relativeProjectPath);
        return MatchesAny(_testProjectGlobs, relativeProjectPath);
    }

    /// <summary>Compiles validated glob text into matchers, once per scope.</summary>
    /// <param name="globs">The globs from the configuration.</param>
    /// <returns>The matchers, in configuration order.</returns>
    private static IReadOnlyList<Glob> Compile(IReadOnlyList<string> globs)
    {
        List<Glob> compiled = new(globs.Count);
        foreach (string glob in globs)
        {
            compiled.Add(new Glob(glob));
        }

        return compiled;
    }

    /// <summary>Returns <c>true</c> when any matcher accepts <paramref name="path"/>.</summary>
    /// <param name="globs">The compiled matchers.</param>
    /// <param name="path">A repository-relative, slash-separated path.</param>
    /// <returns><c>true</c> on the first match.</returns>
    private static bool MatchesAny(IReadOnlyList<Glob> globs, string path)
    {
        foreach (Glob glob in globs)
        {
            if (glob.IsMatch(path))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Reads a <c>string[]</c> value and rejects each entry that is not a usable glob.</summary>
    /// <param name="problems">The problem list to append to.</param>
    /// <param name="key">The configuration key, for the message.</param>
    /// <param name="value">The JSON value.</param>
    /// <returns>The accepted globs, in order.</returns>
    private static List<string> ReadGlobs(List<string> problems, string key, JsonElement value)
    {
        List<string> globs = new();
        if (value.ValueKind != JsonValueKind.Array)
        {
            problems.Add(key + ": expected an array of glob strings, found " + Describe(value));
            return globs;
        }

        int index = 0;
        foreach (JsonElement element in value.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
            {
                problems.Add(
                    key + "[" + index + "]: expected a glob string, found " + Describe(element));
            }
            else
            {
                string glob = element.GetString()!;
                string? problem = GlobProblem(glob);
                if (problem == null)
                {
                    globs.Add(glob);
                }
                else
                {
                    problems.Add(key + "[" + index + "]: " + problem + ": '" + glob + "'");
                }
            }

            index++;
        }

        return globs;
    }

    /// <summary>Reads a non-blank string value.</summary>
    /// <param name="problems">The problem list to append to.</param>
    /// <param name="key">The configuration key, for the message.</param>
    /// <param name="value">The JSON value.</param>
    /// <returns>The trimmed value, or <c>null</c> when it is not a usable string.</returns>
    private static string? ReadString(List<string> problems, string key, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            problems.Add(key + ": expected a string, found " + Describe(value));
            return null;
        }

        string text = value.GetString()!;
        if (string.IsNullOrWhiteSpace(text))
        {
            problems.Add(key + ": must not be blank: '" + text + "'");
            return null;
        }

        return text.Trim();
    }

    /// <summary>Returns why <paramref name="glob"/> cannot be used, or <c>null</c> when it can.</summary>
    /// <param name="glob">The candidate glob.</param>
    /// <returns>The reason, phrased to finish the sentence "a glob ...".</returns>
    private static string? GlobProblem(string glob)
    {
        if (string.IsNullOrWhiteSpace(glob))
        {
            return "a glob must not be empty or whitespace";
        }

        if (glob.StartsWith('/'))
        {
            return "a glob must be relative; it must not start with '/'";
        }

        if (glob.Contains('\\', StringComparison.Ordinal))
        {
            return "a glob must separate with '/', not '\\'";
        }

        if (glob.Contains("//", StringComparison.Ordinal))
        {
            return "a glob must not contain '//'";
        }

        foreach (string segment in glob.Split('/'))
        {
            if (string.Equals(segment, "..", StringComparison.Ordinal))
            {
                return "a glob must not contain a '..' segment";
            }
        }

        return null;
    }

    /// <summary>Describes a JSON value's kind for an error message.</summary>
    /// <param name="value">The value.</param>
    /// <returns>A phrase such as "a number".</returns>
    private static string Describe(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => "a string",
        JsonValueKind.Number => "a number",
        JsonValueKind.True or JsonValueKind.False => "a boolean",
        JsonValueKind.Null => "null",
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "an array",
        _ => "nothing",
    };

    /// <summary>Builds the exception for one or more configuration problems.</summary>
    /// <param name="sourceLabel">Where the text came from.</param>
    /// <param name="problems">The problems, one per line in the message.</param>
    /// <returns>The exception to throw.</returns>
    private static InvalidDataException Problems(string sourceLabel, IReadOnlyList<string> problems)
    {
        return new InvalidDataException(
            sourceLabel + ": the configuration is not usable:" + Environment.NewLine
            + string.Join(Environment.NewLine, problems.Select(problem => "  " + problem)));
    }

    /// <summary>Builds the exception for a configuration over the size cap.</summary>
    /// <param name="sourceLabel">Where the text came from.</param>
    /// <returns>The exception to throw.</returns>
    private static InvalidDataException TooLarge(string sourceLabel)
    {
        return Problems(
            sourceLabel,
            new[]
            {
                "the configuration is larger than the " + MaxConfigBytes + "-byte cap ("
                + (MaxConfigBytes / 1024) + " KiB); only the keys exclude, include, testProjects, "
                + "tfm and map belong in it",
            });
    }

    /// <summary>Refuses a configuration read from git that is over the size cap.</summary>
    /// <param name="sourceLabel">Where the text came from.</param>
    /// <param name="text">The text git returned.</param>
    /// <returns>The text, when it is small enough.</returns>
    private static string Checked(string sourceLabel, string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > MaxConfigBytes)
        {
            throw TooLarge(sourceLabel);
        }

        return text;
    }

    /// <summary>Returns the lowercase 64-hex SHA-256 of <paramref name="text"/> as UTF-8.</summary>
    /// <param name="text">The configuration text, or the empty string for the default scope.</param>
    /// <returns>The hash.</returns>
    private static string HashText(string text)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// One validated glob, compiled into a token list and matched in a single pass. No regular
    /// expression is involved, so a hostile glob cannot backtrack and cannot overflow the stack.
    /// </summary>
    private sealed class Glob
    {
        private readonly IReadOnlyList<Token> _tokens;

        /// <summary>Compiles <paramref name="pattern"/>.</summary>
        /// <param name="pattern">A glob already accepted by <see cref="GlobProblem"/>.</param>
        public Glob(string pattern)
        {
            Pattern = pattern;
            _tokens = Tokenize(pattern);
        }

        /// <summary>The glob text, for diagnostics.</summary>
        public string Pattern { get; }

        /// <summary>Returns <c>true</c> when <paramref name="path"/> matches this glob.</summary>
        /// <param name="path">A repository-relative, slash-separated path.</param>
        /// <returns><c>true</c> on a match.</returns>
        public bool IsMatch(string path)
        {
            // A row of "tokens so far match path[0..j)" flags, one token at a time. Every token
            // update is a single left-to-right pass, so the cost is tokens × path length and
            // never exponential.
            bool[] previous = new bool[path.Length + 1];
            previous[0] = true;

            foreach (Token token in _tokens)
            {
                bool[] current = new bool[path.Length + 1];
                switch (token.Kind)
                {
                    case TokenKind.Chunk:
                        for (int end = token.Text.Length; end <= path.Length; end++)
                        {
                            int start = end - token.Text.Length;
                            current[end] = previous[start]
                                && string.CompareOrdinal(path, start, token.Text, 0, token.Text.Length) == 0;
                        }

                        break;

                    case TokenKind.Question:
                        for (int end = 1; end <= path.Length; end++)
                        {
                            current[end] = previous[end - 1] && path[end - 1] != '/';
                        }

                        break;

                    case TokenKind.Star:
                        // * matches any run of characters except the separator.
                        for (int end = 0; end <= path.Length; end++)
                        {
                            current[end] = previous[end]
                                || (end > 0 && current[end - 1] && path[end - 1] != '/');
                        }

                        break;

                    case TokenKind.DoubleStar:
                        // ** matches any run of characters, the separator included.
                        for (int end = 0; end <= path.Length; end++)
                        {
                            current[end] = previous[end] || (end > 0 && current[end - 1]);
                        }

                        break;

                    default:
                        // **/ matches zero or more whole directories, so it also matches nothing
                        // at all: src/**/A.cs matches src/A.cs as well as src/x/y/A.cs.
                        bool anyPrevious = false;
                        for (int end = 0; end <= path.Length; end++)
                        {
                            current[end] = previous[end]
                                || (end > 0 && path[end - 1] == '/' && anyPrevious);
                            if (previous[end])
                            {
                                anyPrevious = true;
                            }
                        }

                        break;
                }

                previous = current;
            }

            return previous[path.Length];
        }

        /// <summary>Splits a glob into literal runs, <c>*</c>, <c>**</c>, <c>**/</c> and <c>?</c>.</summary>
        /// <param name="pattern">The glob text.</param>
        /// <returns>The tokens in order.</returns>
        private static IReadOnlyList<Token> Tokenize(string pattern)
        {
            // A trailing "/" means the directory and everything under it.
            string text = pattern.EndsWith('/') ? pattern + "**" : pattern;

            List<Token> tokens = new();
            StringBuilder chunk = new();
            int index = 0;
            while (index < text.Length)
            {
                char character = text[index];
                if (character is '*' or '?')
                {
                    if (chunk.Length > 0)
                    {
                        tokens.Add(Token.Chunk(chunk.ToString()));
                        chunk.Clear();
                    }

                    if (character == '?')
                    {
                        tokens.Add(Token.Question);
                        index++;
                        continue;
                    }

                    int stars = 1;
                    while (index + stars < text.Length && text[index + stars] == '*')
                    {
                        stars++;
                    }

                    if (stars >= 2)
                    {
                        if (index + stars < text.Length && text[index + stars] == '/')
                        {
                            tokens.Add(Token.DirectoryWildcard);
                            index += stars + 1;
                        }
                        else
                        {
                            tokens.Add(Token.DoubleStar);
                            index += stars;
                        }
                    }
                    else
                    {
                        tokens.Add(Token.Star);
                        index++;
                    }

                    continue;
                }

                chunk.Append(character);
                index++;
            }

            if (chunk.Length > 0)
            {
                tokens.Add(Token.Chunk(chunk.ToString()));
            }

            return tokens;
        }
    }

    private enum TokenKind
    {
        /// <summary>A literal run of characters.</summary>
        Chunk,

        /// <summary><c>*</c>: any run that does not cross <c>/</c>.</summary>
        Star,

        /// <summary><c>**</c>: any run, crossing <c>/</c>.</summary>
        DoubleStar,

        /// <summary><c>**/</c>: zero or more whole directory prefixes.</summary>
        DirectoryWildcard,

        /// <summary><c>?</c>: one character that is not <c>/</c>.</summary>
        Question,
    }

    private readonly struct Token
    {
        private Token(TokenKind kind, string text)
        {
            Kind = kind;
            Text = text;
        }

        public TokenKind Kind { get; }

        public string Text { get; }

        public static Token Chunk(string text) => new(TokenKind.Chunk, text);

        public static Token Star => new(TokenKind.Star, "");

        public static Token DoubleStar => new(TokenKind.DoubleStar, "");

        public static Token DirectoryWildcard => new(TokenKind.DirectoryWildcard, "");

        public static Token Question => new(TokenKind.Question, "");
    }
}

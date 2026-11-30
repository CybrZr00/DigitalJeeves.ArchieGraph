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

    /// <summary>Creates a scope. Use <see cref="Parse"/> or <see cref="Load"/>.</summary>
    private SourceScope()
    {
    }

    /// <summary>The target framework to prefer, or <c>null</c> to let each project pick its highest.</summary>
    /// <remarks>From <c>--tfm</c> when the command line names one, otherwise from the configuration.</remarks>
    public string? Tfm
    {
        get => throw new NotImplementedException();
    }

    /// <summary>The repository-relative map path from the configuration, or <see cref="DefaultMapPath"/>.</summary>
    public string MapPath
    {
        get => throw new NotImplementedException();
    }

    /// <summary>The <c>exclude</c> globs, ordinal by the order they appear in the configuration.</summary>
    public IReadOnlyList<string> Exclude
    {
        get => throw new NotImplementedException();
    }

    /// <summary>The <c>include</c> globs that narrow project discovery; empty means every project.</summary>
    public IReadOnlyList<string> Include
    {
        get => throw new NotImplementedException();
    }

    /// <summary>The <c>testProjects</c> globs that force a project to be a test project.</summary>
    public IReadOnlyList<string> TestProjects
    {
        get => throw new NotImplementedException();
    }

    /// <summary>
    /// A lowercase 64-hex SHA-256 of the exact configuration text this scope was parsed from, or of
    /// the empty string when no configuration file was found.
    /// </summary>
    /// <remarks>
    /// It keys the caller cache: a cache entry computed under one scope must not answer under
    /// another, and the resolved globs are not safe to embed in a file name.
    /// </remarks>
    public string ConfigHash
    {
        get => throw new NotImplementedException();
    }

    /// <summary>
    /// The git pathspecs that prefilter every tree read: <c>*.cs</c> plus the five project and build
    /// file names, each matching at any depth.
    /// </summary>
    /// <remarks>
    /// This is a prefilter only. git's non-magic pathspecs match by prefix, so <c>Directory.Build.props</c>
    /// also matches longer names, and git knows nothing about <c>exclude</c>; the code filter
    /// (<see cref="IsSource"/>) is what decides. Both halves must agree, which is why this list and
    /// <see cref="IsTrackableFile"/> live in the same file.
    /// </remarks>
    public IReadOnlyList<string> Pathspecs
    {
        get => throw new NotImplementedException();
    }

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
        throw new NotImplementedException();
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
        throw new NotImplementedException();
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
        throw new NotImplementedException();
    }

    /// <summary>Returns <c>true</c> when <paramref name="path"/> ends with <c>.cs</c>, ordinal and case-sensitive.</summary>
    /// <param name="path">The candidate.</param>
    /// <returns><c>true</c> for <c>A.cs</c> and <c>src/A.cs</c>; <c>false</c> for <c>A.CS</c> and <c>A.csproj</c>.</returns>
    /// <remarks>Only these files become file nodes, tests and types; project files are drift only.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static bool IsCSharpFile(string path)
    {
        throw new NotImplementedException();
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
        throw new NotImplementedException();
    }

    /// <summary>Returns <c>true</c> when <paramref name="path"/> is either kind the map tracks.</summary>
    /// <param name="path">The candidate.</param>
    /// <returns><see cref="IsCSharpFile"/> or <see cref="IsProjectOrBuildFile"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static bool IsTrackableFile(string path)
    {
        throw new NotImplementedException();
    }

    /// <summary>Replaces every backslash with a slash, so the result can be compared ordinally.</summary>
    /// <param name="path">A path with either separator.</param>
    /// <returns>The same path, slash-separated.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static string ToSlashPath(string path)
    {
        throw new NotImplementedException();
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
        throw new NotImplementedException();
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
        throw new NotImplementedException();
    }

    /// <summary>Returns <c>true</c> when <paramref name="path"/> matches any <c>exclude</c> glob.</summary>
    /// <param name="path">A repository-relative, slash-separated path.</param>
    /// <returns><c>true</c> when excluded. It says nothing about the file kind.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public bool IsExcluded(string path)
    {
        throw new NotImplementedException();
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
        throw new NotImplementedException();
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
        throw new NotImplementedException();
    }
}

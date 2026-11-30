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
/// The git plumbing the map depends on: blob OIDs from the index, from <c>HEAD</c>, and from the
/// working tree. Every path here is repository-relative and slash-separated.
/// </summary>
/// <remarks>
/// <para>
/// Blob OIDs, never content hashes. <c>git hash-object --path</c> applies the same clean filters
/// and <c>.gitattributes</c> normalisation that <c>git add</c> does, so a raw sha256 of the bytes
/// would mark every file changed as soon as <c>core.autocrlf</c> differs from the checkout.
/// </para>
/// <para>
/// Every tree read takes the <see cref="SourceScope"/> and asks it twice: once as a git pathspec
/// prefilter (<see cref="SourceScope.Pathspecs"/>) so git does not have to report the whole tree,
/// and once as the code filter (<see cref="SourceScope.IsSource"/>) on each returned path, because
/// git's pathspec matching knows nothing about <c>exclude</c> globs and matches some names by
/// prefix. Out-of-scope paths therefore never escape this class.
/// </para>
/// <para>
/// git is launched through <see cref="GitProcess"/> and nowhere else, so the process convention
/// (no shell, verbatim arguments, UTF-8, <c>GIT_OPTIONAL_LOCKS=0</c>) has one home shared with
/// project discovery.
/// </para>
/// </remarks>
public static class GitBlobs
{
    /// <summary>Raised when a git command that must succeed fails.</summary>
    public sealed class GitException : Exception
    {
        /// <summary>Creates the exception.</summary>
        /// <param name="message">The message.</param>
        public GitException(string message)
            : base(message)
        {
        }
    }

    /// <summary>Returns the repository root that contains <paramref name="startDirectory"/>.</summary>
    /// <param name="startDirectory">A directory inside the working tree.</param>
    /// <returns>The absolute root, with native separators.</returns>
    /// <exception cref="GitException"><paramref name="startDirectory"/> is not in a git work tree.</exception>
    public static string FindRepositoryRoot(string startDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(startDirectory);

        GitProcessResult result = GitProcess.Run(startDirectory, "rev-parse", "--show-toplevel");
        if (result.ExitCode != 0)
        {
            throw new GitException(
                "not inside a git work tree: " + startDirectory + Environment.NewLine + result.Error.Trim());
        }

        return Path.GetFullPath(result.Output.Trim());
    }

    /// <summary>Returns every tracked source file in <c>HEAD</c>, with its blob OID.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="scope">The scope that says which paths are in the map.</param>
    /// <returns>Repository-relative path to 40-hex OID, for every in-scope blob at <c>HEAD</c>.</returns>
    /// <remarks>
    /// This is the one read with no pathspec prefilter: <c>git ls-tree</c> matches its pathspecs
    /// literally, so <c>*.cs</c> selects nothing and <c>:(glob)</c> magic is refused by the command
    /// ("pathspec magic not supported"), which would silently report an empty tree for every nested
    /// source file. The whole tree is cheap to walk, so <see cref="SourceScope.IsSource"/> is the
    /// only filter here.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> is null.</exception>
    /// <exception cref="GitException">The repository has no <c>HEAD</c> tree.</exception>
    public static IReadOnlyDictionary<string, string> TreeAtHead(string root, SourceScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);

        GitProcessResult result = GitProcess.Run(root, "ls-tree", "-r", "-z", "HEAD");
        if (result.ExitCode != 0)
        {
            throw new GitException("git ls-tree HEAD failed: " + result.Error.Trim());
        }

        Dictionary<string, string> tree = new(StringComparer.Ordinal);
        foreach (string record in GitProcess.SplitNul(result.Output))
        {
            // <mode> SP <type> SP <oid> TAB <path>
            int tab = record.IndexOf('\t');
            if (tab < 0)
            {
                continue;
            }

            string[] header = record[..tab].Split(' ');
            string path = record[(tab + 1)..];
            if (header.Length == 3 && header[1] == "blob" && scope.IsSource(path))
            {
                tree[path] = header[2];
            }
        }

        return tree;
    }

    /// <summary>Returns the in-scope source files everywhere in the repository that git does not track.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="scope">The scope that says which paths are in the map.</param>
    /// <returns>Repository-relative paths, ordinal.</returns>
    /// <remarks>
    /// The map is built from the index, so an untracked new file is invisible to <c>emit</c> and
    /// to <c>status</c>: both report a current map while the file is missing from it, and the
    /// failure only appears in the pre-commit hook, after a gate run. This is the check that
    /// turns that into a message at the moment the map is written.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> is null.</exception>
    /// <exception cref="GitException">git failed.</exception>
    public static IReadOnlyList<string> UntrackedSources(string root, SourceScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);

        GitProcessResult result = RunScoped(root, scope, "ls-files", "--others", "--exclude-standard", "-z");
        if (result.ExitCode != 0)
        {
            throw new GitException("git ls-files --others failed: " + result.Error.Trim());
        }

        List<string> untracked = new();
        foreach (string record in GitProcess.SplitNul(result.Output))
        {
            if (scope.IsSource(record))
            {
                untracked.Add(record);
            }
        }

        untracked.Sort(StringComparer.Ordinal);
        return untracked;
    }

    /// <summary>Returns every in-scope source file staged in the index, with its staged blob OID.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="scope">The scope that says which paths are in the map.</param>
    /// <returns>Repository-relative path to 40-hex OID.</returns>
    /// <remarks>Only stage 0 entries are read: an unmerged path has no single answer.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> is null.</exception>
    /// <exception cref="GitException">git failed.</exception>
    public static IReadOnlyDictionary<string, string> Index(string root, SourceScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);

        GitProcessResult result = RunScoped(root, scope, "ls-files", "-s", "-z");
        if (result.ExitCode != 0)
        {
            throw new GitException("git ls-files failed: " + result.Error.Trim());
        }

        Dictionary<string, string> index = new(StringComparer.Ordinal);
        foreach (string record in GitProcess.SplitNul(result.Output))
        {
            // <mode> SP <oid> SP <stage> TAB <path>
            int tab = record.IndexOf('\t');
            if (tab < 0)
            {
                continue;
            }

            string[] header = record[..tab].Split(' ');
            string path = record[(tab + 1)..];
            if (header.Length >= 3 && header[2] == "0" && scope.IsSource(path))
            {
                index[path] = header[1];
            }
        }

        return index;
    }

    /// <summary>Returns every tracked in-scope path in the index, ordinal.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="scope">The scope that says which paths are in the map.</param>
    /// <returns>Repository-relative, slash-separated paths.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> is null.</exception>
    /// <exception cref="GitException">git failed.</exception>
    public static IReadOnlyList<string> TrackedPaths(string root, SourceScope scope)
    {
        return Index(root, scope).Keys.OrderBy(path => path, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Returns every in-scope source file tracked in the index that is present on disk, with the OID
    /// git would record for its current contents. Files deleted from disk are omitted, so they read
    /// as removed; untracked files are omitted, because the map is a commit-scoped artifact.
    /// </summary>
    /// <param name="root">The repository root.</param>
    /// <param name="scope">The scope that says which paths are in the map.</param>
    /// <returns>Repository-relative path to 40-hex OID.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> is null.</exception>
    /// <exception cref="GitException">git failed.</exception>
    public static IReadOnlyDictionary<string, string> WorkingTree(string root, SourceScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);

        IReadOnlyDictionary<string, string> index = Index(root, scope);
        HashSet<string> modified = ModifiedPaths(root, scope);

        Dictionary<string, string> tree = new(StringComparer.Ordinal);
        foreach ((string path, string oid) in index)
        {
            bool exists = File.Exists(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
            if (!exists)
            {
                continue;
            }

            // Only files whose working copy differs from the index need hashing: an unmodified
            // file's OID is the index's, and 430 process launches are the difference between a
            // 12 s emit and a 45 s one.
            tree[path] = modified.Contains(path) ? HashObject(root, path) : oid;
        }

        return tree;
    }

    /// <summary>Returns the tracked in-scope paths whose working copy differs from the index.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="scope">The scope that says which paths are in the map.</param>
    /// <returns>The paths, slash-separated. No out-of-scope path is ever returned.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> is null.</exception>
    /// <exception cref="GitException">git failed.</exception>
    public static HashSet<string> ModifiedPaths(string root, SourceScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);

        GitProcessResult result = RunScoped(root, scope, "diff-files", "--name-only", "-z");
        if (result.ExitCode != 0)
        {
            throw new GitException("git diff-files failed: " + result.Error.Trim());
        }

        HashSet<string> modified = new(StringComparer.Ordinal);
        foreach (string record in GitProcess.SplitNul(result.Output))
        {
            if (scope.IsSource(record))
            {
                modified.Add(record);
            }
        }

        return modified;
    }

    /// <summary>Returns the blob OID git would record for the file as it is on disk.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="relativePath">The repository-relative path.</param>
    /// <returns>The 40-hex OID.</returns>
    /// <exception cref="GitException">git failed, or the file does not exist.</exception>
    public static string HashObject(string root, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        // --path makes the clean filters use the file's attributes, exactly as `git add` would.
        GitProcessResult result = GitProcess.Run(root, "hash-object", "--path=" + relativePath, "--", relativePath);
        if (result.ExitCode != 0)
        {
            throw new GitException(
                "git hash-object failed for " + relativePath + ": " + result.Error.Trim());
        }

        string oid = result.Output.Trim();
        if (!ImplMap.IsBlobOid(oid))
        {
            throw new GitException("git hash-object returned an unexpected value for " + relativePath + ": " + oid);
        }

        return oid;
    }

    /// <summary>Returns the committed text of <paramref name="relativePath"/>, or <c>null</c> when absent.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="relativePath">The repository-relative path.</param>
    /// <returns>The file's text at <c>HEAD</c>, or <c>null</c>.</returns>
    /// <exception cref="GitException">git failed for a reason other than the path being absent.</exception>
    public static string? ReadAtHead(string root, string relativePath)
    {
        return Read(root, "HEAD:" + relativePath);
    }

    /// <summary>Returns the staged text of <paramref name="relativePath"/>, or <c>null</c> when absent.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="relativePath">The repository-relative path.</param>
    /// <returns>The file's text in the index, or <c>null</c>.</returns>
    /// <exception cref="GitException">git failed for a reason other than the path being absent.</exception>
    public static string? ReadFromIndex(string root, string relativePath)
    {
        return Read(root, ":" + relativePath);
    }

    /// <summary>The characters that make git treat a pathspec as a wildcard match rather than a literal path.</summary>
    private static readonly char[] WildcardCharacters = { '*', '?', '[' };

    /// <summary>
    /// Runs one git command with the scope's pathspec prefilter after <c>--</c>, so git reports only
    /// the file kinds the map can hold.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only <c>git ls-files</c> and <c>git diff-files</c> take this form: both glob-match a wildcard
    /// pathspec at any depth. It is a prefilter only, never the rule, so an over-wide match is
    /// harmless.
    /// </para>
    /// <para>
    /// git matches a wildcard-free pathspec literally: <c>Directory.Build.props</c> selects the copy
    /// at the repository root and nothing deeper, so a nested <c>src/Directory.Build.props</c> would
    /// be missing from every prefilted command — the index read — while <see cref="TreeAtHead"/>
    /// (which has no pathspec) reported it. <c>check --staged</c> and <c>check --head</c> would then
    /// disagree about the same commit, and a nested build file could never be in the map. Each such
    /// pathspec therefore also gets a <c>*&#47;</c> form, which git's wildcard matcher applies at any
    /// depth because it lets <c>*</c> cross <c>/</c>.
    /// </para>
    /// </remarks>
    private static GitProcessResult RunScoped(string root, SourceScope scope, params string[] arguments)
    {
        List<string> all = new(arguments) { "--" };
        all.AddRange(Pathspecs(scope));
        return GitProcess.Run(root, all.ToArray());
    }

    /// <summary>Returns the scope's pathspecs plus the wildcard form of every literal one.</summary>
    /// <param name="scope">The scope that supplies the file kinds.</param>
    /// <returns>The pathspecs to pass after <c>--</c>.</returns>
    private static IReadOnlyList<string> Pathspecs(SourceScope scope)
    {
        List<string> specs = new(scope.Pathspecs);
        foreach (string spec in scope.Pathspecs)
        {
            if (spec.IndexOfAny(WildcardCharacters) < 0)
            {
                specs.Add("*/" + spec);
            }
        }

        return specs;
    }

    private static string? Read(string root, string spec)
    {
        GitProcessResult exists = GitProcess.Run(root, "cat-file", "-e", spec);
        if (exists.ExitCode != 0)
        {
            return null;
        }

        GitProcessResult result = GitProcess.Run(root, "show", spec);
        if (result.ExitCode != 0)
        {
            throw new GitException("git show " + spec + " failed: " + result.Error.Trim());
        }

        return result.Output;
    }

    // TRANSITIONAL: Program.cs and RoslynGraph.cs still call the scope-free forms while their owners
    // move to the scoped API above. Each one loads the repository's own configuration, which is what
    // those callers want; they are deleted as soon as the last scope-free call site is gone.
    private static SourceScope DefaultScope(string root) => SourceScope.Load(root);

    /// <inheritdoc cref="TreeAtHead(string, SourceScope)"/>
    public static IReadOnlyDictionary<string, string> TreeAtHead(string root) => TreeAtHead(root, DefaultScope(root));

    /// <inheritdoc cref="UntrackedSources(string, SourceScope)"/>
    public static IReadOnlyList<string> UntrackedSources(string root) => UntrackedSources(root, DefaultScope(root));

    /// <inheritdoc cref="Index(string, SourceScope)"/>
    public static IReadOnlyDictionary<string, string> Index(string root) => Index(root, DefaultScope(root));

    /// <inheritdoc cref="TrackedPaths(string, SourceScope)"/>
    public static IReadOnlyList<string> TrackedPaths(string root) => TrackedPaths(root, DefaultScope(root));

    /// <inheritdoc cref="WorkingTree(string, SourceScope)"/>
    public static IReadOnlyDictionary<string, string> WorkingTree(string root) => WorkingTree(root, DefaultScope(root));

    /// <inheritdoc cref="ModifiedPaths(string, SourceScope)"/>
    public static HashSet<string> ModifiedPaths(string root) => ModifiedPaths(root, DefaultScope(root));
}


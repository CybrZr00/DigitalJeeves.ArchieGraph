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

namespace DigitalJeeves.ArchieGraph;

/// <summary>
/// The git plumbing the map depends on: blob OIDs from the index, from <c>HEAD</c>, and from the
/// working tree. Every path here is repository-relative and slash-separated.
/// </summary>
/// <remarks>
/// Blob OIDs, never content hashes. <c>git hash-object --path</c> applies the same clean filters
/// and <c>.gitattributes</c> normalisation that <c>git add</c> does, so a raw sha256 of the bytes
/// would mark every file changed as soon as <c>core.autocrlf</c> differs from the checkout.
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

        GitResult result = Run(startDirectory, "rev-parse", "--show-toplevel");
        if (result.ExitCode != 0)
        {
            throw new GitException(
                "not inside a git work tree: " + startDirectory + Environment.NewLine + result.Error.Trim());
        }

        return Path.GetFullPath(result.Output.Trim());
    }

    /// <summary>Returns every tracked source file in <c>HEAD</c>, with its blob OID.</summary>
    /// <param name="root">The repository root.</param>
    /// <returns>Repository-relative path to 40-hex OID.</returns>
    /// <exception cref="GitException">The repository has no <c>HEAD</c> tree.</exception>
    public static IReadOnlyDictionary<string, string> TreeAtHead(string root)
    {
        GitResult result = Run(root, "ls-tree", "-r", "-z", "HEAD", "--", "src", "tests");
        if (result.ExitCode != 0)
        {
            throw new GitException("git ls-tree HEAD failed: " + result.Error.Trim());
        }

        Dictionary<string, string> tree = new(StringComparer.Ordinal);
        foreach (string record in SplitNul(result.Output))
        {
            // <mode> SP <type> SP <oid> TAB <path>
            int tab = record.IndexOf('\t');
            if (tab < 0)
            {
                continue;
            }

            string[] header = record[..tab].Split(' ');
            string path = record[(tab + 1)..];
            if (header.Length == 3 && header[1] == "blob" && ImplMap.IsSourcePath(path))
            {
                tree[path] = header[2];
            }
        }

        return tree;
    }

    /// <summary>Returns source files under <c>src/</c> or <c>tests/</c> that git does not track.</summary>
    /// <param name="root">The repository root.</param>
    /// <returns>Repository-relative paths, ordinal.</returns>
    /// <remarks>
    /// The map is built from the index, so an untracked new file is invisible to <c>emit</c> and
    /// to <c>status</c>: both report a current map while the file is missing from it, and the
    /// failure only appears in the pre-commit hook, after a gate run. This is the check that
    /// turns that into a message at the moment the map is written.
    /// </remarks>
    /// <exception cref="GitException">git failed.</exception>
    public static IReadOnlyList<string> UntrackedSources(string root)
    {
        GitResult result = Run(root, "ls-files", "--others", "--exclude-standard", "-z", "--", "src", "tests");
        if (result.ExitCode != 0)
        {
            throw new GitException("git ls-files --others failed: " + result.Error.Trim());
        }

        List<string> untracked = new();
        foreach (string record in SplitNul(result.Output))
        {
            if (ImplMap.IsSourcePath(record))
            {
                untracked.Add(record);
            }
        }

        untracked.Sort(StringComparer.Ordinal);
        return untracked;
    }

    /// <summary>Returns every source file staged in the index, with its staged blob OID.</summary>
    /// <param name="root">The repository root.</param>
    /// <returns>Repository-relative path to 40-hex OID.</returns>
    /// <exception cref="GitException">git failed.</exception>
    public static IReadOnlyDictionary<string, string> Index(string root)
    {
        GitResult result = Run(root, "ls-files", "-s", "-z", "--", "src", "tests");
        if (result.ExitCode != 0)
        {
            throw new GitException("git ls-files failed: " + result.Error.Trim());
        }

        Dictionary<string, string> index = new(StringComparer.Ordinal);
        foreach (string record in SplitNul(result.Output))
        {
            // <mode> SP <oid> SP <stage> TAB <path>
            int tab = record.IndexOf('\t');
            if (tab < 0)
            {
                continue;
            }

            string[] header = record[..tab].Split(' ');
            string path = record[(tab + 1)..];
            if (header.Length >= 3 && header[2] == "0" && ImplMap.IsSourcePath(path))
            {
                index[path] = header[1];
            }
        }

        return index;
    }

    /// <summary>Returns every tracked source path in the index, ordinal.</summary>
    /// <param name="root">The repository root.</param>
    /// <returns>Repository-relative, slash-separated paths.</returns>
    /// <exception cref="GitException">git failed.</exception>
    public static IReadOnlyList<string> TrackedPaths(string root)
    {
        return Index(root).Keys.OrderBy(path => path, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Returns every source file tracked in the index that is present on disk, with the OID git
    /// would record for its current contents. Files deleted from disk are omitted, so they read
    /// as removed; untracked files are omitted, because the map is a commit-scoped artifact.
    /// </summary>
    /// <param name="root">The repository root.</param>
    /// <returns>Repository-relative path to 40-hex OID.</returns>
    /// <exception cref="GitException">git failed.</exception>
    public static IReadOnlyDictionary<string, string> WorkingTree(string root)
    {
        IReadOnlyDictionary<string, string> index = Index(root);
        HashSet<string> modified = ModifiedPaths(root);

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

    /// <summary>Returns the tracked source paths whose working copy differs from the index.</summary>
    /// <param name="root">The repository root.</param>
    /// <returns>The paths, slash-separated.</returns>
    /// <exception cref="GitException">git failed.</exception>
    public static HashSet<string> ModifiedPaths(string root)
    {
        GitResult result = Run(root, "diff-files", "--name-only", "-z", "--", "src", "tests");
        if (result.ExitCode != 0)
        {
            throw new GitException("git diff-files failed: " + result.Error.Trim());
        }

        HashSet<string> modified = new(StringComparer.Ordinal);
        foreach (string record in SplitNul(result.Output))
        {
            modified.Add(record);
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
        GitResult result = Run(root, "hash-object", "--path=" + relativePath, "--", relativePath);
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

    private static string? Read(string root, string spec)
    {
        GitResult exists = Run(root, "cat-file", "-e", spec);
        if (exists.ExitCode != 0)
        {
            return null;
        }

        GitResult result = Run(root, "show", spec);
        if (result.ExitCode != 0)
        {
            throw new GitException("git show " + spec + " failed: " + result.Error.Trim());
        }

        return result.Output;
    }

    private static IEnumerable<string> SplitNul(string output)
    {
        foreach (string record in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (record.Length > 0)
            {
                yield return record;
            }
        }
    }

    private static GitResult Run(string workingDirectory, params string[] arguments)
    {
        ProcessStartInfo startInfo = new("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        // Read-only commands: never take index.lock or refresh the index as a side effect.
        startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception)
        {
            throw new GitException("git could not be started: " + exception.Message);
        }

        if (process == null)
        {
            throw new GitException("git could not be started");
        }

        using (process)
        {
            Task<string> standardOutput = process.StandardOutput.ReadToEndAsync();
            Task<string> standardError = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            return new GitResult(process.ExitCode, standardOutput.GetAwaiter().GetResult(), standardError.GetAwaiter().GetResult());
        }
    }

    private sealed record GitResult(int ExitCode, string Output, string Error);
}

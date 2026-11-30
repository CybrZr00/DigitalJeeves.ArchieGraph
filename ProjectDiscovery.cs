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
using System.Xml;
using System.Xml.Linq;

namespace DigitalJeeves.ArchieGraph;

/// <summary>One project discovery found, and why it was classified the way it was.</summary>
/// <param name="RelativePath">The project path, repository-relative and slash-separated.</param>
/// <param name="IsTest">Whether the project's types are tests rather than mapped source.</param>
/// <param name="Reason">
/// The classification evidence, in a form fit for <c>--list-projects</c>: <c>"PackageReference
/// Microsoft.NET.Test.Sdk"</c>, <c>"IsTestProject=true"</c>, <c>"name ends in .Tests"</c>,
/// <c>"testProjects glob 'tools/*.Tests.csproj'"</c>, or <c>"no test evidence"</c>.
/// </param>
public sealed record DiscoveredProject(string RelativePath, bool IsTest, string Reason);

/// <summary>Everything one discovery pass found, so <c>--list-projects</c> can be honest about what it left out.</summary>
/// <param name="Projects">The projects to load, ordinal by <see cref="DiscoveredProject.RelativePath"/>.</param>
/// <param name="ExcludedProjects">
/// Tracked projects that were not selected, ordinal: those the root solution omits, those no
/// <c>include</c> glob matches, and those an <c>exclude</c> glob covers.
/// </param>
/// <param name="Solutions">
/// The root-level <c>.sln</c> and <c>.slnx</c> files that were considered, ordinal. Zero or one
/// entry means the root solution (or the absence of one) decided the project set; two or more means
/// every tracked project was used, because there is no way to pick between them.
/// </param>
/// <param name="Warnings">
/// Problems that degraded discovery instead of failing it, for example a root solution that could not
/// be parsed or a solution entry pointing outside the repository.
/// </param>
public sealed record DiscoveryResult(
    IReadOnlyList<DiscoveredProject> Projects,
    IReadOnlyList<string> ExcludedProjects,
    IReadOnlyList<string> Solutions,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Finds the projects to load from the repository itself, so no layout has to be declared. Holds no
/// Roslyn, so it is linked into the test project and can be tested against a real throwaway
/// repository.
/// </summary>
/// <remarks>
/// <para>
/// Three steps: find (every tracked <c>*.csproj</c>, narrowed by a single root solution when there is
/// one), classify (test or source, by evidence rather than by folder name), and intersect with the
/// configured <see cref="SourceScope"/>.
/// </para>
/// <para>
/// Discovery reads git rather than the file system on purpose. <c>git ls-files</c> skips
/// <c>bin/</c>, <c>obj/</c> and anything <c>.gitignore</c>d, which is exactly the set a committed map
/// should describe, and it means a project that exists only as a build artifact is never loaded.
/// The working-tree copy of each <c>.csproj</c> is what gets classified, because an edit to
/// <c>IsTestProject</c> must take effect before it is committed.
/// </para>
/// </remarks>
public static class ProjectDiscovery
{
    /// <summary>Discovers and classifies the projects under <paramref name="root"/>.</summary>
    /// <param name="root">The repository root, absolute.</param>
    /// <param name="scope">The scope that supplies <c>include</c>, <c>exclude</c> and <c>testProjects</c>.</param>
    /// <returns>What to load, what was left out, which roots decided it, and what degraded.</returns>
    /// <remarks>
    /// <para>
    /// The project set is every tracked <c>*.csproj</c>, unless exactly one <c>.sln</c> or
    /// <c>.slnx</c> sits at the repository root: then it is exactly the projects that solution lists,
    /// and any tracked project the solution omits is reported in
    /// <see cref="DiscoveryResult.ExcludedProjects"/> rather than loaded. With zero or several root
    /// solutions every tracked project is used, because there is no defensible way to choose.
    /// </para>
    /// <para>
    /// A solution entry that is not a canonical repository-relative path, or that names a project
    /// that is not tracked, is dropped into <see cref="DiscoveryResult.Warnings"/> and never loaded:
    /// loading a project means executing its MSBuild imports, so a solution line must not be able to
    /// point at arbitrary code outside the checkout.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="root"/> is null or blank.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> is null.</exception>
    /// <exception cref="GitBlobs.GitException">git failed while listing tracked files.</exception>
    public static DiscoveryResult Discover(string root, SourceScope scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(scope);

        List<string> warnings = new();
        IReadOnlyList<string> trackedProjects = TrackedProjects(root);
        IReadOnlyList<string> solutions = RootSolutions(root);

        // Every tracked project is the starting point. A single root solution is the one thing that
        // is allowed to narrow it, because that file is the repository's own statement of "the
        // projects that make up this build". Zero or several root solutions say nothing usable.
        List<string> selected = new(trackedProjects);
        List<string> excluded = new();

        if (solutions.Count == 1)
        {
            string solution = solutions[0];
            IReadOnlyList<string> listed = Array.Empty<string>();
            bool narrow = false;
            try
            {
                listed = ReadSolutionEntries(root, solution, warnings);
                narrow = listed.Count > 0;
                if (!narrow)
                {
                    warnings.Add(solution + ": lists no project; using every tracked project instead");
                }
            }
            catch (InvalidDataException exception)
            {
                warnings.Add(exception.Message + "; using every tracked project instead");
            }

            if (narrow)
            {
                HashSet<string> tracked = new(trackedProjects, StringComparer.Ordinal);
                List<string> inSolution = new();
                foreach (string project in listed)
                {
                    if (!tracked.Contains(project))
                    {
                        warnings.Add(
                            solution + ": lists '" + project + "', which git does not track; not loaded");
                        continue;
                    }

                    inSolution.Add(project);
                }

                selected = inSolution;
                foreach (string project in trackedProjects)
                {
                    if (!inSolution.Contains(project, StringComparer.Ordinal))
                    {
                        excluded.Add(project);
                    }
                }
            }
        }

        List<DiscoveredProject> projects = new();
        foreach (string project in selected)
        {
            if (!scope.IncludesProject(project))
            {
                excluded.Add(project);
                continue;
            }

            projects.Add(Classify(root, project, scope));
        }

        projects.Sort((left, right) => string.CompareOrdinal(left.RelativePath, right.RelativePath));
        return new DiscoveryResult(projects, SortedDistinct(excluded), solutions, warnings);
    }

    /// <summary>Returns the project paths a solution file lists, repository-relative and slash-separated.</summary>
    /// <param name="root">The repository root, absolute.</param>
    /// <param name="relativeSolutionPath">The solution, repository-relative: <c>.slnx</c> or <c>.sln</c>.</param>
    /// <returns>The paths, ordinal, without duplicates and without any that leave the repository.</returns>
    /// <remarks>
    /// <para>
    /// A <c>.slnx</c> is XML: every <c>Project</c> element's <c>Path</c> attribute, at any depth.
    /// A <c>.sln</c> is a text format nobody should parse strictly: every <c>Project("{...}") = "name",
    /// "relative\path.csproj", "{...}"</c> line's second quoted field, with backslashes normalised.
    /// Both yield paths relative to the solution's own directory, which is the repository root.
    /// </para>
    /// <para>
    /// This is public so the parsing can be pinned by a test without a full repository, and because
    /// <c>--list-projects</c> reports what the solution said.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="root"/> or <paramref name="relativeSolutionPath"/> is null or blank.</exception>
    /// <exception cref="InvalidDataException">
    /// The file is unreadable, the XML is malformed, or the extension is neither <c>.sln</c> nor
    /// <c>.slnx</c>; the message names the file.
    /// </exception>
    public static IReadOnlyList<string> ProjectsInSolution(string root, string relativeSolutionPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeSolutionPath);

        // Entries that try to leave the repository are already dropped by the reader; there is no
        // caller to report them to here, so they simply do not appear.
        return ReadSolutionEntries(root, relativeSolutionPath, new List<string>());
    }

    /// <summary>Classifies one project as a test project or a source project, and says why.</summary>
    /// <param name="root">The repository root, absolute.</param>
    /// <param name="relativeProjectPath">The project, repository-relative and slash-separated.</param>
    /// <param name="scope">The scope that supplies <c>testProjects</c>.</param>
    /// <returns>
    /// A <see cref="DiscoveredProject"/> whose <see cref="DiscoveredProject.IsTest"/> is set by the
    /// first rule that fires, in this order: a <c>testProjects</c> glob; an <c>IsTestProject</c>
    /// property that evaluates to true; a <c>PackageReference</c> to <c>Microsoft.NET.Test.Sdk</c>,
    /// <c>xunit*</c>, <c>NUnit*</c> or <c>MSTest*</c>; finally a file name ending in <c>.Tests</c> or
    /// <c>.Test</c>.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The property and package checks read the working-tree <c>.csproj</c> as text, not as MSBuild:
    /// evaluating it would need MSBuild loaded, which the test project deliberately avoids. So the
    /// check is on the package and property names, and <c>Condition</c> attributes are ignored. A
    /// project whose file cannot be read is classified by its name alone, with that fact in
    /// <see cref="DiscoveredProject.Reason"/>.
    /// </para>
    /// <para>
    /// The name fallback is last on purpose. <c>Jackcess.Tests</c> is a test project by its SDK
    /// reference, and getting that right matters more than the suffix: a misclassification moves every
    /// type in the project to the other side of the map, and a test project's types would be offered as
    /// call targets.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="root"/> or <paramref name="relativeProjectPath"/> is null or blank.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> is null.</exception>
    public static DiscoveredProject Classify(string root, string relativeProjectPath, SourceScope scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeProjectPath);
        ArgumentNullException.ThrowIfNull(scope);

        string path = SourceScope.ToSlashPath(relativeProjectPath.Trim());
        if (scope.ForcesTestProject(path))
        {
            // The matching glob is the scope's private business; naming the key is enough for a
            // user to find it in codegraph.json.
            return new DiscoveredProject(path, true, "testProjects glob in codegraph.json");
        }

        string fileName = path[(path.LastIndexOf('/') + 1)..];
        string? nameReason = NameTestReason(fileName);

        string text;
        try
        {
            text = ReadText(root, path);
        }
        catch (InvalidDataException)
        {
            return new DiscoveredProject(
                path,
                nameReason != null,
                nameReason == null
                    ? "project file could not be read; no test evidence"
                    : "project file could not be read; " + nameReason);
        }

        if (PropertyIsTrue(text, "IsTestProject"))
        {
            return new DiscoveredProject(path, true, "IsTestProject=true");
        }

        string? package = TestPackageReference(text);
        if (package != null)
        {
            return new DiscoveredProject(path, true, "PackageReference " + package);
        }

        if (nameReason != null)
        {
            return new DiscoveredProject(path, true, nameReason);
        }

        return new DiscoveredProject(path, false, "no test evidence");
    }

    /// <summary>Returns every tracked project, ordinal: <c>git ls-files</c> already skips bin, obj and ignores.</summary>
    private static IReadOnlyList<string> TrackedProjects(string root)
    {
        return SortedDistinct(
            TrackedFiles(root, "*.csproj")
                .Where(path => path.EndsWith(".csproj", StringComparison.Ordinal)));
    }

    /// <summary>Returns the tracked solution files at the repository root, ordinal.</summary>
    /// <remarks>
    /// Only tracked files count, and only the root is considered. A solution somewhere else cannot
    /// describe this repository's build, and an untracked one is not part of the commit the map
    /// describes.
    /// </remarks>
    private static IReadOnlyList<string> RootSolutions(string root)
    {
        List<string> solutions = new();
        List<string> tracked = new();
        tracked.AddRange(TrackedFiles(root, "*.sln", "*.slnx"));
        foreach (string path in tracked)
        {
            if (path.Contains('/'))
            {
                continue;
            }

            if (path.EndsWith(".sln", StringComparison.Ordinal)
                || path.EndsWith(".slnx", StringComparison.Ordinal))
            {
                solutions.Add(path);
            }
        }

        solutions.Sort(StringComparer.Ordinal);
        return solutions;
    }

    private static IReadOnlyList<string> TrackedFiles(string root, params string[] pathspecs)
    {
        string[] arguments = new[] { "ls-files", "-z", "--" }.Concat(pathspecs).ToArray();
        GitProcessResult result = GitProcess.Run(root, arguments);
        if (result.ExitCode != 0)
        {
            throw new GitBlobs.GitException("git ls-files failed: " + result.Error.Trim());
        }

        return GitProcess.SplitNul(result.Output);
    }

    private static IReadOnlyList<string> SortedDistinct(IEnumerable<string> paths)
    {
        List<string> sorted = new(paths);
        sorted.Sort(StringComparer.Ordinal);

        List<string> distinct = new(sorted.Count);
        foreach (string path in sorted)
        {
            if (distinct.Count == 0 || !string.Equals(distinct[^1], path, StringComparison.Ordinal))
            {
                distinct.Add(path);
            }
        }

        return distinct;
    }

    /// <summary>Reads the project paths a solution lists, reporting the entries it had to drop.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="relativeSolutionPath">The solution, repository-relative.</param>
    /// <param name="dropped">Receives one message per entry that is not a repository-relative project path.</param>
    /// <exception cref="InvalidDataException">The file is unreadable or cannot be parsed.</exception>
    private static IReadOnlyList<string> ReadSolutionEntries(
        string root,
        string relativeSolutionPath,
        List<string> dropped)
    {
        string solution = SourceScope.ToSlashPath(relativeSolutionPath.Trim());

        IReadOnlyList<string> entries;
        if (solution.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            entries = ReadSlnxEntries(root, solution);
        }
        else if (solution.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
        {
            entries = ReadSlnEntries(root, solution);
        }
        else
        {
            throw new InvalidDataException(
                "'" + solution + "': not a solution file; expected a .sln or a .slnx");
        }

        int slash = solution.LastIndexOf('/');
        string directory = slash > 0 ? solution[..slash] : string.Empty;

        List<string> projects = new();
        foreach (string entry in entries)
        {
            if (!entry.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                // A .sln solution folder is a Project entry whose path is the folder itself.
                continue;
            }

            string? project = NormalizeSolutionEntry(directory, entry);
            if (project == null)
            {
                dropped.Add(
                    "'" + solution + "': entry '" + entry
                    + "' is not a repository-relative project path; not loaded");
                continue;
            }

            projects.Add(project);
        }

        return SortedDistinct(projects);
    }

    /// <summary>Resolves a solution entry against the solution's directory, or <c>null</c> when it escapes the repository.</summary>
    private static string? NormalizeSolutionEntry(string directory, string entry)
    {
        string value = SourceScope.ToSlashPath(entry.Trim());
        if (value.Length == 0 || value.StartsWith('/') || HasDrivePrefix(value))
        {
            return null;
        }

        string combined = directory.Length == 0 ? value : directory + "/" + value;
        List<string> segments = new();
        foreach (string segment in combined.Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    // No directory left to cancel: the entry points outside the checkout, and
                    // loading it would run MSBuild on code the map does not describe.
                    return null;
                }

                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return segments.Count == 0 ? null : string.Join('/', segments);
    }

    private static bool HasDrivePrefix(string slashNormalized)
    {
        return slashNormalized.Length >= 2 && slashNormalized[1] == ':' && char.IsLetter(slashNormalized[0]);
    }

    /// <summary>Reads every <c>Project</c> element's <c>Path</c> from a .slnx, at any depth.</summary>
    private static IReadOnlyList<string> ReadSlnxEntries(string root, string relativeSolutionPath)
    {
        string text = ReadText(root, relativeSolutionPath);

        XDocument document;
        try
        {
            document = XDocument.Parse(text);
        }
        catch (XmlException exception)
        {
            throw new InvalidDataException(
                "'" + relativeSolutionPath + "': malformed XML: " + exception.Message);
        }

        List<string> entries = new();
        foreach (XElement element in document.Descendants())
        {
            if (!string.Equals(element.Name.LocalName, "Project", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (XAttribute attribute in element.Attributes())
            {
                if (string.Equals(attribute.Name.LocalName, "Path", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(attribute.Value))
                {
                    entries.Add(attribute.Value.Trim());
                    break;
                }
            }
        }

        return entries;
    }

    /// <summary>Reads every <c>Project("...") = "name", "path", "{guid}"</c> line's path from a .sln.</summary>
    private static IReadOnlyList<string> ReadSlnEntries(string root, string relativeSolutionPath)
    {
        string text = ReadText(root, relativeSolutionPath);

        List<string> entries = new();
        foreach (string line in text.Split('\n'))
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith("Project(", StringComparison.Ordinal))
            {
                continue;
            }

            int equals = trimmed.IndexOf('=');
            if (equals < 0)
            {
                continue;
            }

            IReadOnlyList<string> fields = ReadQuotedFields(trimmed[(equals + 1)..]);
            if (fields.Count < 2)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(fields[1]))
            {
                entries.Add(fields[1].Trim());
            }
        }

        return entries;
    }

    /// <summary>Returns the double-quoted fields of a .sln line fragment, in order.</summary>
    private static IReadOnlyList<string> ReadQuotedFields(string text)
    {
        List<string> fields = new();
        int cursor = 0;
        while (cursor < text.Length)
        {
            if (text[cursor] != '"')
            {
                cursor++;
                continue;
            }

            int end = text.IndexOf('"', cursor + 1);
            if (end < 0)
            {
                break;
            }

            fields.Add(text[(cursor + 1)..end]);
            cursor = end + 1;
        }

        return fields;
    }

    private static string ReadText(string root, string relativePath)
    {
        string path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            throw new InvalidDataException(
                "'" + relativePath + "': cannot be read: " + exception.Message);
        }
    }

    /// <summary>Returns <c>true</c> when an MSBuild property is written as <c>true</c>, ignoring conditions.</summary>
    /// <remarks>
    /// A hand-written scan, not a regular expression: a csproj is arbitrary user input, and the
    /// property check must not be able to backtrack.
    /// </remarks>
    private static bool PropertyIsTrue(string projectText, string propertyName)
    {
        int index = 0;
        while ((index = projectText.IndexOf(propertyName, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int cursor = index + propertyName.Length;
            while (cursor < projectText.Length && char.IsWhiteSpace(projectText[cursor]))
            {
                cursor++;
            }

            if (cursor < projectText.Length && projectText[cursor] == '>')
            {
                int valueStart = cursor + 1;
                int valueEnd = projectText.IndexOf('<', valueStart);
                if (valueEnd > valueStart
                    && string.Equals(projectText[valueStart..valueEnd].Trim(), "true", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            index += propertyName.Length;
        }

        return false;
    }

    /// <summary>Returns the test-framework package a project references, or <c>null</c> when it references none.</summary>
    /// <remarks>
    /// Checks <c>Microsoft.NET.Test.Sdk</c> first, then xunit, NUnit and MSTest, so the reported
    /// evidence is stable when a project references several. A hand-written scan, for the same reason
    /// as <see cref="PropertyIsTrue"/>.
    /// </remarks>
    private static string? TestPackageReference(string projectText)
    {
        string? best = null;
        int bestRank = int.MaxValue;
        int index = 0;
        while ((index = projectText.IndexOf("PackageReference", index, StringComparison.Ordinal)) >= 0)
        {
            int tagEnd = projectText.IndexOf('>', index);
            int cursor = index + "PackageReference".Length;
            while (tagEnd >= 0 && cursor < tagEnd)
            {
                while (cursor < tagEnd && char.IsWhiteSpace(projectText[cursor]))
                {
                    cursor++;
                }

                if (cursor >= tagEnd || projectText[cursor] == '/' || projectText[cursor] == '=')
                {
                    break;
                }

                int nameStart = cursor;
                while (cursor < tagEnd && IsAttributeNameCharacter(projectText[cursor]))
                {
                    cursor++;
                }

                if (cursor == nameStart)
                {
                    cursor++;
                    continue;
                }

                string attributeName = projectText[nameStart..cursor];
                while (cursor < tagEnd && char.IsWhiteSpace(projectText[cursor]))
                {
                    cursor++;
                }

                if (cursor >= tagEnd || projectText[cursor] != '=')
                {
                    continue;
                }

                cursor++;
                while (cursor < tagEnd && char.IsWhiteSpace(projectText[cursor]))
                {
                    cursor++;
                }

                if (cursor >= tagEnd || (projectText[cursor] != '"' && projectText[cursor] != '\''))
                {
                    continue;
                }

                char quote = projectText[cursor];
                int valueStart = cursor + 1;
                int valueEnd = projectText.IndexOf(quote, valueStart);
                if (valueEnd < 0 || valueEnd > tagEnd)
                {
                    break;
                }

                string value = projectText[valueStart..valueEnd].Trim();
                cursor = valueEnd + 1;
                if (string.Equals(attributeName, "Include", StringComparison.OrdinalIgnoreCase))
                {
                    int rank = TestPackageRank(value);
                    if (rank < bestRank)
                    {
                        bestRank = rank;
                        best = value;
                    }

                    break;
                }
            }

            index += "PackageReference".Length;
        }

        return best;
    }

    private static bool IsAttributeNameCharacter(char value)
    {
        return char.IsLetterOrDigit(value) || value is '.' or '_' or '-' or ':';
    }

    /// <summary>Ranks a package id by how strongly it says "test project"; <see cref="int.MaxValue"/> means "not a test package".</summary>
    private static int TestPackageRank(string packageId)
    {
        if (string.Equals(packageId, "Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (packageId.StartsWith("xunit", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (packageId.StartsWith("NUnit", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (packageId.StartsWith("MSTest", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        return int.MaxValue;
    }

    /// <summary>Returns the "name ends in .Tests" evidence for a project file name, or <c>null</c>.</summary>
    private static string? NameTestReason(string fileName)
    {
        string name = fileName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^".csproj".Length]
            : fileName;

        if (name.EndsWith(".Tests", StringComparison.Ordinal))
        {
            return "name ends in .Tests";
        }

        if (name.EndsWith(".Test", StringComparison.Ordinal))
        {
            return "name ends in .Test";
        }

        return null;
    }
}

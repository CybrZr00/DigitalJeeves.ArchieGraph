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
        throw new NotImplementedException();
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
        throw new NotImplementedException();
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
        throw new NotImplementedException();
    }
}

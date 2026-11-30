using DigitalJeeves.ArchieGraph.Tests.TestSupport;

namespace DigitalJeeves.ArchieGraph.Tests;

/// <summary>
/// Runs <see cref="ProjectDiscovery"/> against real, throwaway repositories, so the layouts the tool
/// claims to support are proved rather than assumed: a flat project, the <c>src/</c> plus
/// <c>tests/</c> shape, a monorepo, and the ways a solution or a <c>codegraph.json</c> can narrow
/// discovery. Needs <c>git</c> on PATH; exclude with <c>--filter "Category!=RequiresGit"</c>.
/// </summary>
[Trait("Category", "RequiresGit")]
public sealed class ProjectDiscoveryTests : IDisposable
{
    /// <summary>A project with no test evidence at all.</summary>
    private const string PlainProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """;

    private const string TestSdkProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
          </ItemGroup>
        </Project>
        """;

    private const string XunitProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="xunit" Version="2.9.3" />
            <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
          </ItemGroup>
        </Project>
        """;

    private const string NUnitProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="NUnit" Version="4.2.2" />
          </ItemGroup>
        </Project>
        """;

    private const string MstestProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="MSTest.TestFramework" Version="3.6.4" />
          </ItemGroup>
        </Project>
        """;

    private const string IsTestProjectProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <IsTestProject>true</IsTestProject>
          </PropertyGroup>
        </Project>
        """;

    private readonly TempGitRepository _repo = new();

    /// <inheritdoc />
    public void Dispose()
    {
        _repo.Dispose();
    }

    /// <summary>The scope a repository with no <c>codegraph.json</c> gets.</summary>
    private static SourceScope DefaultScope => SourceScope.Parse("{}", SourceScope.DefaultConfigPath);

    private static SourceScope Scope(string json)
    {
        return SourceScope.Parse(json, SourceScope.DefaultConfigPath);
    }

    private static string[] Paths(IEnumerable<DiscoveredProject> projects)
    {
        return projects.Select(project => project.RelativePath).ToArray();
    }

    /// <summary>Commits what has been written so far, so discovery sees it as tracked.</summary>
    private void Commit(string message = "layout")
    {
        _repo.Add();
        _repo.Commit(message);
    }

    [Fact]
    public void Discover_RepositoryWithoutProjects_ReturnsNothing()
    {
        _repo.Write("README.md", "# repo\n");
        Commit();

        DiscoveryResult result = ProjectDiscovery.Discover(_repo.Root, DefaultScope);

        Assert.Empty(result.Projects);
        Assert.Empty(result.ExcludedProjects);
        Assert.Empty(result.Solutions);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Discover_FlatSingleProjectRepo_FindsTheOneProject()
    {
        _repo.Write("App.csproj", PlainProject);
        _repo.Write("Program.cs", "internal static class Program { }\n");
        Commit();

        DiscoveryResult result = ProjectDiscovery.Discover(_repo.Root, DefaultScope);

        DiscoveredProject project = Assert.Single(result.Projects);
        Assert.Equal("App.csproj", project.RelativePath);
        Assert.False(project.IsTest);
        Assert.Equal("no test evidence", project.Reason);
        Assert.Empty(result.ExcludedProjects);
        Assert.Empty(result.Solutions);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Discover_SrcAndTestsLayout_FindsTwoSourceAndTwoTestProjects()
    {
        // The Jackcess shape: no configuration, no solution at the root.
        _repo.Write("src/Lib/Lib.csproj", PlainProject);
        _repo.Write("src/Impl/Impl.csproj", PlainProject);
        _repo.Write("tests/Lib.Tests/Lib.Tests.csproj", TestSdkProject);
        _repo.Write("tests/Impl.Tests/Impl.Tests.csproj", XunitProject);
        _repo.Write("src/Lib/Widget.cs", "namespace Lib;\n\npublic class Widget { }\n");
        Commit();

        DiscoveryResult result = ProjectDiscovery.Discover(_repo.Root, DefaultScope);

        Assert.Equal(
            new[]
            {
                "src/Impl/Impl.csproj",
                "src/Lib/Lib.csproj",
                "tests/Impl.Tests/Impl.Tests.csproj",
                "tests/Lib.Tests/Lib.Tests.csproj",
            },
            Paths(result.Projects));
        Assert.Equal(new[] { false, false, true, true }, result.Projects.Select(project => project.IsTest));
        Assert.Equal(
            new[]
            {
                "no test evidence",
                "no test evidence",
                "PackageReference xunit",
                "PackageReference Microsoft.NET.Test.Sdk",
            },
            result.Projects.Select(project => project.Reason));
        Assert.Empty(result.ExcludedProjects);
        Assert.Empty(result.Solutions);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Discover_ProjectsAreOrdinalByPath()
    {
        _repo.Write("z/Z.csproj", PlainProject);
        _repo.Write("a/A.csproj", PlainProject);
        _repo.Write("m/M.csproj", PlainProject);
        Commit();

        DiscoveryResult result = ProjectDiscovery.Discover(_repo.Root, DefaultScope);

        Assert.Equal(new[] { "a/A.csproj", "m/M.csproj", "z/Z.csproj" }, Paths(result.Projects));
    }

    [Fact]
    public void Discover_SeveralRootSolutions_NarrowsToNeitherAndUsesEveryTrackedProject()
    {
        _repo.Write("first.sln", "Microsoft Visual Studio Solution File, Format Version 12.00\n");
        _repo.Write("second.slnx", "<Solution>\n  <Project Path=\"src/A/A.csproj\" />\n</Solution>\n");
        _repo.Write("src/A/A.csproj", PlainProject);
        _repo.Write("samples/S/S.csproj", PlainProject);
        Commit();

        DiscoveryResult result = ProjectDiscovery.Discover(_repo.Root, DefaultScope);

        Assert.Equal(new[] { "first.sln", "second.slnx" }, result.Solutions);
        Assert.Equal(new[] { "samples/S/S.csproj", "src/A/A.csproj" }, Paths(result.Projects));
        Assert.Empty(result.ExcludedProjects);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Discover_RootSolutionOmittingATrackedProject_ExcludesIt()
    {
        _repo.Write(
            "repo.slnx",
            """
            <Solution>
              <Folder Name="/src/">
                <Project Path="src/A/A.csproj" />
              </Folder>
            </Solution>
            """);
        _repo.Write("src/A/A.csproj", PlainProject);
        _repo.Write("src/B/B.csproj", PlainProject);
        Commit();

        DiscoveryResult result = ProjectDiscovery.Discover(_repo.Root, DefaultScope);

        Assert.Equal(new[] { "repo.slnx" }, result.Solutions);
        Assert.Equal(new[] { "src/A/A.csproj" }, Paths(result.Projects));
        Assert.Equal(new[] { "src/B/B.csproj" }, result.ExcludedProjects);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Discover_SolutionEntryEscapingTheRepository_IsDroppedWithAWarning()
    {
        _repo.Write(
            "repo.sln",
            """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{9A19103F-16F7-4E70-B0C4-2F2F0A0E0001}") = "Evil", "..\..\evil.csproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            Project("{9A19103F-16F7-4E70-B0C4-2F2F0A0E0002}") = "A", "src\A\A.csproj", "{22222222-2222-2222-2222-222222222222}"
            EndProject
            """);
        _repo.Write("src/A/A.csproj", PlainProject);
        Commit();

        DiscoveryResult result = ProjectDiscovery.Discover(_repo.Root, DefaultScope);

        Assert.Equal(new[] { "src/A/A.csproj" }, Paths(result.Projects));
        string warning = Assert.Single(result.Warnings);
        Assert.Contains("evil.csproj", warning, StringComparison.Ordinal);
        Assert.Contains("repo.sln", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Discover_SolutionEntryNamingAnUntrackedProject_WarnsAndIsNotLoaded()
    {
        _repo.Write(
            "repo.slnx",
            """
            <Solution>
              <Project Path="src/A/A.csproj" />
              <Project Path="src/B/B.csproj" />
            </Solution>
            """);
        _repo.Write("src/A/A.csproj", PlainProject);
        _repo.Write("src/B/B.csproj", PlainProject);
        _repo.Add("repo.slnx", "src/A/A.csproj");
        _repo.Commit("layout");

        DiscoveryResult result = ProjectDiscovery.Discover(_repo.Root, DefaultScope);

        Assert.Equal(new[] { "src/A/A.csproj" }, Paths(result.Projects));
        string warning = Assert.Single(result.Warnings);
        Assert.Contains("src/B/B.csproj", warning, StringComparison.Ordinal);
        Assert.Contains("does not track", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Discover_SolutionListingTheSameProjectTwice_YieldsOneProject()
    {
        _repo.Write(
            "repo.slnx",
            """
            <Solution>
              <Project Path="src/A/A.csproj" />
              <Folder Name="/again/">
                <Project Path="src/A/A.csproj" />
              </Folder>
            </Solution>
            """);
        _repo.Write("src/A/A.csproj", PlainProject);
        Commit();

        DiscoveryResult result = ProjectDiscovery.Discover(_repo.Root, DefaultScope);

        Assert.Equal(new[] { "src/A/A.csproj" }, Paths(result.Projects));
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Discover_MalformedRootSolution_WarnsAndFallsBackToEveryTrackedProject()
    {
        _repo.Write("broken.slnx", "<Solution>\n  <Project Path=\"src/A/A.csproj\"\n");
        _repo.Write("src/A/A.csproj", PlainProject);
        _repo.Write("src/B/B.csproj", PlainProject);
        Commit();

        DiscoveryResult result = ProjectDiscovery.Discover(_repo.Root, DefaultScope);

        Assert.Equal(new[] { "broken.slnx" }, result.Solutions);
        Assert.Equal(new[] { "src/A/A.csproj", "src/B/B.csproj" }, Paths(result.Projects));
        Assert.Empty(result.ExcludedProjects);
        string warning = Assert.Single(result.Warnings);
        Assert.Contains("broken.slnx", warning, StringComparison.Ordinal);
        Assert.Contains("every tracked project", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Discover_RootSolutionWithoutProjectLines_WarnsAndFallsBackToEveryTrackedProject()
    {
        _repo.Write("empty.sln", "Microsoft Visual Studio Solution File, Format Version 12.00\n");
        _repo.Write("src/A/A.csproj", PlainProject);
        Commit();

        DiscoveryResult result = ProjectDiscovery.Discover(_repo.Root, DefaultScope);

        Assert.Equal(new[] { "src/A/A.csproj" }, Paths(result.Projects));
        string warning = Assert.Single(result.Warnings);
        Assert.Contains("empty.sln", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Discover_IncludeGlobNarrowsToMatchingProjects()
    {
        _repo.Write("src/A/A.csproj", PlainProject);
        _repo.Write("tests/A.Tests/A.Tests.csproj", TestSdkProject);
        _repo.Write("samples/S/S.csproj", PlainProject);
        Commit();

        DiscoveryResult result = ProjectDiscovery.Discover(_repo.Root, Scope("""{ "include": ["src/**"] }"""));

        Assert.Equal(new[] { "src/A/A.csproj" }, Paths(result.Projects));
        Assert.Equal(new[] { "samples/S/S.csproj", "tests/A.Tests/A.Tests.csproj" }, result.ExcludedProjects);
    }

    [Fact]
    public void Discover_ExcludeGlobRemovesTheSubtree()
    {
        _repo.Write("src/A/A.csproj", PlainProject);
        _repo.Write("samples/S/S.csproj", PlainProject);
        Commit();

        DiscoveryResult result = ProjectDiscovery.Discover(_repo.Root, Scope("""{ "exclude": ["samples/"] }"""));

        Assert.Equal(new[] { "src/A/A.csproj" }, Paths(result.Projects));
        Assert.Equal(new[] { "samples/S/S.csproj" }, result.ExcludedProjects);
    }

    [Fact]
    public void Discover_IgnoredAndUntrackedProjects_AreNeverDiscovered()
    {
        _repo.Write(".gitignore", "bin/\nobj/\nscratch/\n");
        _repo.Write("src/A/A.csproj", PlainProject);
        _repo.Add();
        _repo.Commit("layout");

        // Build output and a local experiment, neither of which is part of the commit.
        _repo.Write("bin/Debug/Generated.csproj", PlainProject);
        _repo.Write("src/A/obj/Interim.csproj", PlainProject);
        _repo.Write("scratch/Experiment.csproj", PlainProject);

        DiscoveryResult result = ProjectDiscovery.Discover(_repo.Root, DefaultScope);

        Assert.Equal(new[] { "src/A/A.csproj" }, Paths(result.Projects));
        Assert.Empty(result.ExcludedProjects);
    }

    [Fact]
    public void Discover_UntrackedProjectInATrackedDirectory_IsNotDiscovered()
    {
        _repo.Write("src/A/A.csproj", PlainProject);
        _repo.Add();
        _repo.Commit("layout");
        _repo.Write("src/A/New.csproj", PlainProject);

        DiscoveryResult result = ProjectDiscovery.Discover(_repo.Root, DefaultScope);

        Assert.Equal(new[] { "src/A/A.csproj" }, Paths(result.Projects));
    }

    [Theory]
    [InlineData("tools/Specs.Tests/Specs.Tests.csproj", TestSdkProject, "PackageReference Microsoft.NET.Test.Sdk")]
    [InlineData("tools/Checks/Checks.csproj", XunitProject, "PackageReference xunit")]
    [InlineData("tools/Verify/Verify.csproj", NUnitProject, "PackageReference NUnit")]
    [InlineData("tools/Probe/Probe.csproj", MstestProject, "PackageReference MSTest.TestFramework")]
    [InlineData("tools/Helpers/Helpers.csproj", IsTestProjectProject, "IsTestProject=true")]
    [InlineData("tools/Integration.Tests/Integration.Tests.csproj", PlainProject, "name ends in .Tests")]
    [InlineData("tools/Unit.Test/Unit.Test.csproj", PlainProject, "name ends in .Test")]
    public void Classify_DetectsTestProjectsAndNamesTheEvidence(string projectPath, string projectText, string expected)
    {
        _repo.Write(projectPath, projectText);

        DiscoveredProject project = ProjectDiscovery.Classify(_repo.Root, projectPath, DefaultScope);

        Assert.Equal(projectPath, project.RelativePath);
        Assert.True(project.IsTest);
        Assert.Equal(expected, project.Reason);
    }

    [Fact]
    public void Classify_SourceProject_ReportsNoTestEvidence()
    {
        _repo.Write("src/B/B.csproj", PlainProject);

        DiscoveredProject project = ProjectDiscovery.Classify(_repo.Root, "src/B/B.csproj", DefaultScope);

        Assert.False(project.IsTest);
        Assert.Equal("no test evidence", project.Reason);
    }

    [Fact]
    public void Classify_TestProjectsGlob_ForcesATestProject()
    {
        _repo.Write("tools/Lib/Lib.csproj", PlainProject);

        DiscoveredProject project = ProjectDiscovery.Classify(
            _repo.Root,
            "tools/Lib/Lib.csproj",
            Scope("""{ "testProjects": ["tools/**"] }"""));

        Assert.True(project.IsTest);
        Assert.Contains("testProjects", project.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Classify_TestProjectsGlobThatDoesNotMatch_LeavesTheProjectAlone()
    {
        _repo.Write("src/Lib/Lib.csproj", PlainProject);

        DiscoveredProject project = ProjectDiscovery.Classify(
            _repo.Root,
            "src/Lib/Lib.csproj",
            Scope("""{ "testProjects": ["tools/**"] }"""));

        Assert.False(project.IsTest);
    }

    [Fact]
    public void Classify_UnreadableProjectFile_FallsBackToTheFileName()
    {
        // The file was never written: classification must degrade to the name, not throw.
        DiscoveredProject named = ProjectDiscovery.Classify(
            _repo.Root,
            "tools/Broken.Tests/Broken.Tests.csproj",
            DefaultScope);
        DiscoveredProject plain = ProjectDiscovery.Classify(
            _repo.Root,
            "tools/Broken/Broken.csproj",
            DefaultScope);

        Assert.True(named.IsTest);
        Assert.Contains("could not be read", named.Reason, StringComparison.Ordinal);
        Assert.Contains(".Tests", named.Reason, StringComparison.Ordinal);
        Assert.False(plain.IsTest);
        Assert.Contains("could not be read", plain.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Classify_BackslashesInThePath_AreNormalised()
    {
        _repo.Write("src/A/A.csproj", PlainProject);

        DiscoveredProject project = ProjectDiscovery.Classify(_repo.Root, @"src\A\A.csproj", DefaultScope);

        Assert.Equal("src/A/A.csproj", project.RelativePath);
    }

    [Fact]
    public void Classify_BlankArguments_Throw()
    {
        Assert.Throws<ArgumentException>(() => ProjectDiscovery.Classify(" ", "A.csproj", DefaultScope));
        Assert.Throws<ArgumentException>(() => ProjectDiscovery.Classify(_repo.Root, " ", DefaultScope));
        Assert.Throws<ArgumentNullException>(() => ProjectDiscovery.Classify(_repo.Root, "A.csproj", null!));
    }

    [Fact]
    public void Discover_BlankRootOrNullScope_Throws()
    {
        Assert.Throws<ArgumentException>(() => ProjectDiscovery.Discover(" ", DefaultScope));
        Assert.Throws<ArgumentNullException>(() => ProjectDiscovery.Discover(_repo.Root, null!));
    }

    [Fact]
    public void Discover_OutsideAGitRepository_ThrowsGitException()
    {
        using TempGitRepository outside = new(initialize: false);

        GitBlobs.GitException exception = Assert.Throws<GitBlobs.GitException>(
            () => ProjectDiscovery.Discover(outside.Root, DefaultScope));

        Assert.Contains("git ls-files failed", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ProjectsInSolution_Slnx_ReturnsEveryProjectPathOrdinalWithoutDuplicates()
    {
        _repo.Write(
            "repo.slnx",
            """
            <Solution>
              <Folder Name="/tests/">
                <Project Path="tests/B.Tests/B.Tests.csproj" />
              </Folder>
              <Project Path="src\A\A.csproj" />
              <Project Path="tests/B.Tests/B.Tests.csproj" />
            </Solution>
            """);

        IReadOnlyList<string> projects = ProjectDiscovery.ProjectsInSolution(_repo.Root, "repo.slnx");

        Assert.Equal(new[] { "src/A/A.csproj", "tests/B.Tests/B.Tests.csproj" }, projects);
    }

    [Fact]
    public void ProjectsInSolution_Sln_IgnoresSolutionFoldersAndNormalisesBackslashes()
    {
        _repo.Write(
            "repo.sln",
            """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{9A19103F-16F7-4E70-B0C4-2F2F0A0E0001}") = "A", "src\A\A.csproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            Project("{2150E333-8FDC-42A3-9474-1A3956D46DE8}") = "tests", "tests", "{22222222-2222-2222-2222-222222222222}"
            EndProject
            Project("{9A19103F-16F7-4E70-B0C4-2F2F0A0E0002}") = "B.Tests", "tests\B.Tests\B.Tests.csproj", "{33333333-3333-3333-3333-333333333333}"
            EndProject
            Global
            EndGlobal
            """);

        IReadOnlyList<string> projects = ProjectDiscovery.ProjectsInSolution(_repo.Root, "repo.sln");

        Assert.Equal(new[] { "src/A/A.csproj", "tests/B.Tests/B.Tests.csproj" }, projects);
    }

    [Fact]
    public void ProjectsInSolution_EntryLeavingTheRepository_IsNotReturned()
    {
        _repo.Write(
            "repo.slnx",
            """
            <Solution>
              <Project Path="../../evil.csproj" />
              <Project Path="C:\evil.csproj" />
              <Project Path="src/A/A.csproj" />
            </Solution>
            """);

        IReadOnlyList<string> projects = ProjectDiscovery.ProjectsInSolution(_repo.Root, "repo.slnx");

        Assert.Equal(new[] { "src/A/A.csproj" }, projects);
    }

    [Fact]
    public void ProjectsInSolution_MalformedXml_ThrowsNamingTheFile()
    {
        _repo.Write("broken.slnx", "<Solution><Project Path=\"a.csproj\">\n");

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => ProjectDiscovery.ProjectsInSolution(_repo.Root, "broken.slnx"));

        Assert.Contains("broken.slnx", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ProjectsInSolution_MissingFile_ThrowsNamingTheFile()
    {
        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => ProjectDiscovery.ProjectsInSolution(_repo.Root, "missing.slnx"));

        Assert.Contains("missing.slnx", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ProjectsInSolution_UnsupportedExtension_ThrowsNamingTheFile()
    {
        _repo.Write("solution.proj", "<Solution />\n");

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => ProjectDiscovery.ProjectsInSolution(_repo.Root, "solution.proj"));

        Assert.Contains("solution.proj", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ProjectsInSolution_BlankArguments_Throw()
    {
        Assert.Throws<ArgumentException>(() => ProjectDiscovery.ProjectsInSolution(" ", "repo.sln"));
        Assert.Throws<ArgumentException>(() => ProjectDiscovery.ProjectsInSolution(_repo.Root, " "));
    }

    [Fact]
    public void Discover_RootSolutionInASubdirectory_IsNotConsidered()
    {
        _repo.Write("build/repo.slnx", "<Solution>\n  <Project Path=\"src/A/A.csproj\" />\n</Solution>\n");
        _repo.Write("src/A/A.csproj", PlainProject);
        _repo.Write("src/B/B.csproj", PlainProject);
        Commit();

        DiscoveryResult result = ProjectDiscovery.Discover(_repo.Root, DefaultScope);

        Assert.Empty(result.Solutions);
        Assert.Equal(new[] { "src/A/A.csproj", "src/B/B.csproj" }, Paths(result.Projects));
        Assert.Empty(result.ExcludedProjects);
    }
}

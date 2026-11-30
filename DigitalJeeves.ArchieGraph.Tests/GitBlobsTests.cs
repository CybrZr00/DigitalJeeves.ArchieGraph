using DigitalJeeves.ArchieGraph.Tests.TestSupport;

namespace DigitalJeeves.ArchieGraph.Tests;

/// <summary>
/// Runs <see cref="GitBlobs"/> against a real, throwaway repository. Needs <c>git</c> on PATH;
/// exclude with <c>--filter "Category!=RequiresGit"</c> where it is not installed.
/// </summary>
/// <remarks>
/// Every call passes a scope, because the tree reads are scope-filtered now: the old
/// <c>-- src tests</c> pathspecs are gone and the scope alone decides what a source is.
/// </remarks>
[Trait("Category", "RequiresGit")]
public sealed class GitBlobsTests : IDisposable
{
    private const string Alpha = "src/Lib/Alpha.cs";
    private const string Beta = "src/Lib/Beta.cs";
    private const string AlphaTests = "tests/Lib.Tests/AlphaTests.cs";
    private const string Notes = "docs/Notes.cs";
    private const string Project = "src/Lib/Lib.csproj";
    private const string Solution = "Repo.sln";
    private const string SolutionXml = "src/Lib/Lib.slnx";
    private const string BuildProps = "Directory.Build.props";

    /// <summary>Everything the baseline commits that the map tracks, ordinal by path.</summary>
    private static readonly string[] BaselineSources =
    {
        BuildProps,
        Solution,
        Notes,
        Alpha,
        Beta,
        Project,
        SolutionXml,
        AlphaTests,
    };

    private readonly TempGitRepository _repo = new();

    public void Dispose()
    {
        _repo.Dispose();
    }

    /// <summary>
    /// The one scope helper this class uses: parsed from a literal, so no configuration file and no
    /// extra git read is involved in choosing what the assertions expect.
    /// </summary>
    private static SourceScope Scope(string json = "{}")
    {
        return SourceScope.Parse(json, nameof(GitBlobsTests));
    }

    /// <summary>
    /// Commits the baseline: two library sources, a test source, a C# file outside the old
    /// <c>src/</c>/<c>tests/</c> roots, a project file, both solution forms, a build file, and files
    /// the map must ignore (a Markdown file under <c>src/</c> and a root README).
    /// </summary>
    private void CommitBaseline()
    {
        _repo.Write(Alpha, "namespace Lib;\n\npublic class Alpha { }\n");
        _repo.Write(Beta, "namespace Lib;\n\npublic class Beta : Alpha { }\n");
        _repo.Write(AlphaTests, "namespace Lib.Tests;\n\npublic class AlphaTests { }\n");
        _repo.Write(Notes, "// declared outside src/ and tests/, and tracked all the same\n");
        _repo.Write(Project, "<Project Sdk=\"Microsoft.NET.Sdk\">\n</Project>\n");
        _repo.Write(Solution, "Microsoft Visual Studio Solution File, Format Version 12.00\n");
        _repo.Write(SolutionXml, "<Solution>\n  <Project Path=\"Lib.csproj\" />\n</Solution>\n");
        _repo.Write(BuildProps, "<Project>\n</Project>\n");
        _repo.Write("src/Lib/readme.md", "not mapped\n");
        _repo.Write("README.md", "# repo\n");
        _repo.Add();
        _repo.Commit("baseline");
    }

    private string RevParse(string spec)
    {
        return _repo.Git("rev-parse", spec).Trim();
    }

    [Fact]
    public void FindRepositoryRoot_FromSubdirectory_ReturnsRoot()
    {
        CommitBaseline();

        string root = GitBlobs.FindRepositoryRoot(Path.Combine(_repo.Root, "src", "Lib"));

        // Compare by identity rather than by string: the temp path may be an 8.3 short name.
        Assert.True(Path.IsPathRooted(root));
        Assert.Equal(_repo.Name, Path.GetFileName(root), ignoreCase: true);
        Assert.True(File.Exists(Path.Combine(root, "README.md")));
        if (Path.DirectorySeparatorChar == '\\')
        {
            Assert.DoesNotContain('/', root);
        }
    }

    [Fact]
    public void FindRepositoryRoot_OutsideRepository_ThrowsGitException()
    {
        using TempGitRepository outside = new(initialize: false);

        GitBlobs.GitException exception = Assert.Throws<GitBlobs.GitException>(
            () => GitBlobs.FindRepositoryRoot(outside.Root));

        Assert.Contains("not inside a git work tree", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FindRepositoryRoot_BlankDirectory_Throws()
    {
        Assert.Throws<ArgumentException>(() => GitBlobs.FindRepositoryRoot(" "));
    }

    [Fact]
    public void Index_ListsTrackedSourcesAndProjectFiles_WithStagedOids()
    {
        CommitBaseline();

        IReadOnlyDictionary<string, string> index = GitBlobs.Index(_repo.Root, Scope());

        Assert.Equal(BaselineSources, index.Keys.OrderBy(path => path, StringComparer.Ordinal));
        foreach ((string path, string oid) in index)
        {
            Assert.Equal(RevParse(":" + path), oid);
        }

        Assert.DoesNotContain("README.md", index.Keys);
        Assert.DoesNotContain("src/Lib/readme.md", index.Keys);
    }

    [Fact]
    public void Index_IncludesStagedButUncommittedFile()
    {
        CommitBaseline();
        _repo.Write("src/Lib/Gamma.cs", "class Gamma { }\n");
        _repo.Add("src/Lib/Gamma.cs");

        IReadOnlyDictionary<string, string> index = GitBlobs.Index(_repo.Root, Scope());

        Assert.Equal(RevParse(":src/Lib/Gamma.cs"), index["src/Lib/Gamma.cs"]);
        Assert.DoesNotContain("src/Lib/Gamma.cs", GitBlobs.TreeAtHead(_repo.Root, Scope()).Keys);
    }

    [Fact]
    public void Index_NullScope_Throws()
    {
        CommitBaseline();

        Assert.Throws<ArgumentNullException>(() => GitBlobs.Index(_repo.Root, null!));
        Assert.Throws<ArgumentNullException>(() => GitBlobs.TreeAtHead(_repo.Root, null!));
        Assert.Throws<ArgumentNullException>(() => GitBlobs.TrackedPaths(_repo.Root, null!));
        Assert.Throws<ArgumentNullException>(() => GitBlobs.UntrackedSources(_repo.Root, null!));
        Assert.Throws<ArgumentNullException>(() => GitBlobs.WorkingTree(_repo.Root, null!));
        Assert.Throws<ArgumentNullException>(() => GitBlobs.ModifiedPaths(_repo.Root, null!));
    }

    [Fact]
    public void TreeAtHead_ListsOnlyCommittedSourceFiles_WithHeadOids()
    {
        CommitBaseline();

        IReadOnlyDictionary<string, string> tree = GitBlobs.TreeAtHead(_repo.Root, Scope());

        Assert.Equal(BaselineSources, tree.Keys.OrderBy(path => path, StringComparer.Ordinal));
        foreach ((string path, string oid) in tree)
        {
            Assert.Equal(RevParse("HEAD:" + path), oid);
        }

        Assert.DoesNotContain("README.md", tree.Keys);
    }

    [Fact]
    public void TreeAtHead_NoCommits_ThrowsGitException()
    {
        _repo.Write(Alpha, "class Alpha { }\n");
        _repo.Add(Alpha);

        Assert.Throws<GitBlobs.GitException>(() => GitBlobs.TreeAtHead(_repo.Root, Scope()));
    }

    [Fact]
    public void TrackedPaths_IsTheIndexInOrdinalOrder()
    {
        CommitBaseline();

        Assert.Equal(BaselineSources, GitBlobs.TrackedPaths(_repo.Root, Scope()));
    }

    [Fact]
    public void UntrackedSources_ListsNewSourceFilesAnywhereInOrdinalOrder()
    {
        CommitBaseline();
        _repo.Write(".gitignore", "src/Lib/Ignored.cs\n");
        _repo.Write("src/Lib/Zeta.cs", "class Zeta { }\n");
        _repo.Write("src/Lib/New/Apple.cs", "class Apple { }\n");
        _repo.Write("tests/Other/OtherTests.cs", "class OtherTests { }\n");
        _repo.Write("src/Lib/Ignored.cs", "class Ignored { }\n");
        _repo.Write("src/Lib/notes.txt", "not a source\n");
        _repo.Write("docs/Extra.cs", "// no longer out of scope\n");
        _repo.Write("README-extra.md", "not a source\n");

        IReadOnlyList<string> untracked = GitBlobs.UntrackedSources(_repo.Root, Scope());

        Assert.Equal(
            new[] { "docs/Extra.cs", "src/Lib/New/Apple.cs", "src/Lib/Zeta.cs", "tests/Other/OtherTests.cs" },
            untracked);
    }

    [Fact]
    public void UntrackedSources_ListsAnUntrackedProjectFile()
    {
        CommitBaseline();
        _repo.Write("tools/New/New.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n</Project>\n");

        Assert.Equal(new[] { "tools/New/New.csproj" }, GitBlobs.UntrackedSources(_repo.Root, Scope()));
    }

    [Fact]
    public void UntrackedSources_CleanTree_ReturnsEmpty()
    {
        CommitBaseline();

        Assert.Empty(GitBlobs.UntrackedSources(_repo.Root, Scope()));
    }

    [Fact]
    public void WorkingTree_UsesHashObjectForModifiedFiles_AndOmitsDeletedOnes()
    {
        CommitBaseline();
        string betaIndexOid = RevParse(":" + Beta);
        _repo.Write(Alpha, "namespace Lib;\n\npublic class Alpha { public int Changed; }\n");
        _repo.Delete(AlphaTests);
        _repo.Write("src/Lib/Untracked.cs", "class Untracked { }\n");

        IReadOnlyDictionary<string, string> tree = GitBlobs.WorkingTree(_repo.Root, Scope());

        Assert.Equal(
            new[] { BuildProps, Solution, Notes, Alpha, Beta, Project, SolutionXml },
            tree.Keys.OrderBy(path => path, StringComparer.Ordinal));
        Assert.Equal(_repo.Git("hash-object", "--", Alpha).Trim(), tree[Alpha]);
        Assert.NotEqual(RevParse(":" + Alpha), tree[Alpha]);
        Assert.Equal(betaIndexOid, tree[Beta]);
    }

    [Fact]
    public void ModifiedPaths_AgreesWithGitDiffFiles()
    {
        CommitBaseline();
        _repo.Write(Alpha, "changed\n");
        _repo.Delete(AlphaTests);
        _repo.Write("README.md", "# changed, but not a source\n");
        _repo.Write("src/Lib/Untracked.cs", "class Untracked { }\n");

        HashSet<string> modified = GitBlobs.ModifiedPaths(_repo.Root, Scope());

        Assert.Equal(new[] { Alpha, AlphaTests }, modified.OrderBy(path => path, StringComparer.Ordinal));
    }

    [Fact]
    public void ModifiedPaths_IgnoresMarkdownAndTheMapItself()
    {
        CommitBaseline();
        _repo.Write("README.md", "# edited\n");
        _repo.Write("src/Lib/readme.md", "edited\n");
        _repo.Write("docs/impl-map.json", "{ \"schema\": 1 }\n");

        Assert.Empty(GitBlobs.ModifiedPaths(_repo.Root, Scope()));
    }

    [Fact]
    public void ModifiedPaths_ReportsAnEditedProjectFileAsDrift()
    {
        CommitBaseline();
        _repo.Write(Project, "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup />\n</Project>\n");

        IReadOnlyDictionary<string, string> tree = GitBlobs.WorkingTree(_repo.Root, Scope());

        Assert.Contains(Project, GitBlobs.ModifiedPaths(_repo.Root, Scope()));
        Assert.Equal(_repo.Git("hash-object", "--", Project).Trim(), tree[Project]);
        Assert.NotEqual(RevParse(":" + Project), tree[Project]);
    }

    [Fact]
    public void ModifiedPaths_CleanTree_ReturnsEmpty()
    {
        CommitBaseline();

        Assert.Empty(GitBlobs.ModifiedPaths(_repo.Root, Scope()));
    }

    /// <summary>
    /// A build file in a subdirectory, the shape a wildcard-free pathspec cannot reach: git matches
    /// such a pathspec literally, at the repository root only.
    /// </summary>
    private const string NestedBuildProps = "src/Lib/Directory.Build.props";

    /// <summary>A second nested build file, one directory above the first.</summary>
    private const string NestedPackages = "src/Directory.Packages.props";

    /// <summary>Commits both nested build files next to a C# source.</summary>
    private void CommitNestedBuildFiles()
    {
        _repo.Write(NestedBuildProps, "<Project>\n  <PropertyGroup />\n</Project>\n");
        _repo.Write(NestedPackages, "<Project>\n  <ItemGroup />\n</Project>\n");
        _repo.Add(NestedBuildProps);
        _repo.Add(NestedPackages);
        _repo.Commit("nested build files");
    }

    [Fact]
    public void NestedBuildFiles_AreInTheHeadAndIndexReadsAlike()
    {
        CommitBaseline();
        CommitNestedBuildFiles();
        string[] nested = { NestedPackages, NestedBuildProps };

        // The prefilted reads (the index) used to miss these while the unfiltered HEAD read returned
        // them, so `check --staged` and `check --head` disagreed about one commit: a nested build file
        // could never be in the map. Both reads must see the same set with the same OIDs.
        IReadOnlyDictionary<string, string> index = GitBlobs.Index(_repo.Root, Scope());
        IReadOnlyDictionary<string, string> head = GitBlobs.TreeAtHead(_repo.Root, Scope());
        IReadOnlyDictionary<string, string> tree = GitBlobs.WorkingTree(_repo.Root, Scope());
        foreach (string path in nested)
        {
            Assert.Equal(RevParse(":" + path), index[path]);
            Assert.Equal(RevParse("HEAD:" + path), head[path]);
            Assert.Equal(RevParse(":" + path), tree[path]);
            Assert.Contains(path, GitBlobs.TrackedPaths(_repo.Root, Scope()));
        }

        Assert.Equal(
            index.Keys.OrderBy(path => path, StringComparer.Ordinal),
            head.Keys.OrderBy(path => path, StringComparer.Ordinal));
        Assert.Empty(index.Keys.Except(tree.Keys));
    }

    [Fact]
    public void NestedBuildProps_EditIsReportedAsDrift()
    {
        CommitBaseline();
        CommitNestedBuildFiles();
        _repo.Write(NestedBuildProps, "<Project>\n  <PropertyGroup Changed=\"true\" />\n</Project>\n");

        Assert.Contains(NestedBuildProps, GitBlobs.ModifiedPaths(_repo.Root, Scope()));
        Assert.Equal(
            _repo.Git("hash-object", "--", NestedBuildProps).Trim(),
            GitBlobs.WorkingTree(_repo.Root, Scope())[NestedBuildProps]);
    }

    [Fact]
    public void ExcludeGlob_RemovesADirectoryFromEveryRead()
    {
        CommitBaseline();
        _repo.Write("docs/Another.cs", "// untracked, and excluded\n");
        _repo.Write(Notes, "// edited, and excluded\n");
        SourceScope scope = Scope("{\"exclude\": [\"docs/**\"]}");

        Assert.DoesNotContain(Notes, GitBlobs.Index(_repo.Root, scope).Keys);
        Assert.DoesNotContain(Notes, GitBlobs.TreeAtHead(_repo.Root, scope).Keys);
        Assert.DoesNotContain(Notes, GitBlobs.TrackedPaths(_repo.Root, scope));
        Assert.DoesNotContain(Notes, GitBlobs.WorkingTree(_repo.Root, scope).Keys);
        Assert.DoesNotContain(Notes, GitBlobs.ModifiedPaths(_repo.Root, scope));
        Assert.DoesNotContain("docs/Another.cs", GitBlobs.UntrackedSources(_repo.Root, scope));

        // Nothing else was removed: the exclusion is one directory, not the whole set.
        string[] remaining = { BuildProps, Solution, Alpha, Beta, Project, SolutionXml, AlphaTests };
        Assert.Equal(remaining, GitBlobs.TrackedPaths(_repo.Root, scope));
        Assert.Equal(remaining.Length, GitBlobs.Index(_repo.Root, scope).Count);
    }

    [Fact]
    public void ExcludeGlob_KeepsOtherDirectoriesUntrackedFiles()
    {
        CommitBaseline();
        _repo.Write("docs/Another.cs", "// excluded\n");
        _repo.Write("tools/Generated.cs", "// kept\n");
        SourceScope scope = Scope("{\"exclude\": [\"docs/**\"]}");

        Assert.Equal(new[] { "tools/Generated.cs" }, GitBlobs.UntrackedSources(_repo.Root, scope));
    }

    [Fact]
    public void HashObject_AgreesWithGit()
    {
        CommitBaseline();
        _repo.Write(Alpha, "namespace Lib;\n\npublic class Alpha { public int Changed; }\n");

        string oid = GitBlobs.HashObject(_repo.Root, Alpha);

        Assert.True(ImplMap.IsBlobOid(oid));
        Assert.Equal(_repo.Git("hash-object", "--", Alpha).Trim(), oid);
    }

    [Fact]
    public void HashObject_AppliesGitAttributesNormalisation()
    {
        CommitBaseline();
        _repo.Write(".gitattributes", "*.cs text\n");
        _repo.Write("src/Lib/Crlf.cs", "class A { }\r\nclass B { }\r\n");
        _repo.Write("src/Lib/Lf.cs", "class A { }\nclass B { }\n");

        Assert.Equal(
            GitBlobs.HashObject(_repo.Root, "src/Lib/Lf.cs"),
            GitBlobs.HashObject(_repo.Root, "src/Lib/Crlf.cs"));
    }

    [Fact]
    public void HashObject_MissingFile_ThrowsGitException()
    {
        CommitBaseline();

        Assert.Throws<GitBlobs.GitException>(() => GitBlobs.HashObject(_repo.Root, "src/Lib/Missing.cs"));
    }

    [Fact]
    public void HashObject_BlankPath_Throws()
    {
        Assert.Throws<ArgumentException>(() => GitBlobs.HashObject(_repo.Root, ""));
    }

    [Fact]
    public void ReadAtHead_ReturnsCommittedText()
    {
        CommitBaseline();
        _repo.Write(Alpha, "uncommitted edit\n");

        Assert.Equal("namespace Lib;\n\npublic class Alpha { }\n", GitBlobs.ReadAtHead(_repo.Root, Alpha));
    }

    [Fact]
    public void ReadAtHead_AbsentFile_ReturnsNull()
    {
        CommitBaseline();

        Assert.Null(GitBlobs.ReadAtHead(_repo.Root, "docs/impl-map.json"));
    }

    [Fact]
    public void ReadFromIndex_ReturnsStagedText_NotTheWorkingCopy()
    {
        CommitBaseline();
        _repo.Write(Alpha, "staged edit\n");
        _repo.Add(Alpha);
        _repo.Write(Alpha, "unstaged edit\n");

        Assert.Equal("staged edit\n", GitBlobs.ReadFromIndex(_repo.Root, Alpha));
    }

    [Fact]
    public void ReadFromIndex_AbsentFile_ReturnsNull()
    {
        CommitBaseline();

        Assert.Null(GitBlobs.ReadFromIndex(_repo.Root, "docs/impl-map.json"));
    }

    [Fact]
    public void StagedButNotCommittedFile_IsInTheIndexButNotAtHead()
    {
        CommitBaseline();
        _repo.Write("docs/impl-map.json", "{ \"schema\": 1 }\n");
        _repo.Add("docs/impl-map.json");

        Assert.Equal("{ \"schema\": 1 }\n", GitBlobs.ReadFromIndex(_repo.Root, "docs/impl-map.json"));
        Assert.Null(GitBlobs.ReadAtHead(_repo.Root, "docs/impl-map.json"));
    }
}

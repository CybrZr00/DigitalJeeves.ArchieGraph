using DigitalJeeves.ArchieGraph.Tests.TestSupport;

namespace DigitalJeeves.ArchieGraph.Tests;

/// <summary>
/// Runs <see cref="GitBlobs"/> against a real, throwaway repository. Needs <c>git</c> on PATH;
/// exclude with <c>--filter "Category!=RequiresGit"</c> where it is not installed.
/// </summary>
[Trait("Category", "RequiresGit")]
public sealed class GitBlobsTests : IDisposable
{
    private const string Alpha = "src/Lib/Alpha.cs";
    private const string Beta = "src/Lib/Beta.cs";
    private const string AlphaTests = "tests/Lib.Tests/AlphaTests.cs";

    private readonly TempGitRepository _repo = new();

    public void Dispose()
    {
        _repo.Dispose();
    }

    /// <summary>
    /// Commits three tracked sources plus files the map must ignore: a .cs outside src/ and tests/,
    /// a non-.cs file under src/, and a root README.
    /// </summary>
    private void CommitBaseline()
    {
        _repo.Write(Alpha, "namespace Lib;\n\npublic class Alpha { }\n");
        _repo.Write(Beta, "namespace Lib;\n\npublic class Beta : Alpha { }\n");
        _repo.Write(AlphaTests, "namespace Lib.Tests;\n\npublic class AlphaTests { }\n");
        _repo.Write("docs/Notes.cs", "// not mapped\n");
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
    public void Index_ListsOnlyTrackedSourceFiles_WithStagedOids()
    {
        CommitBaseline();

        IReadOnlyDictionary<string, string> index = GitBlobs.Index(_repo.Root);

        Assert.Equal(new[] { Alpha, Beta, AlphaTests }, index.Keys.OrderBy(path => path, StringComparer.Ordinal));
        foreach ((string path, string oid) in index)
        {
            Assert.Equal(RevParse(":" + path), oid);
        }
    }

    [Fact]
    public void Index_IncludesStagedButUncommittedFile()
    {
        CommitBaseline();
        _repo.Write("src/Lib/Gamma.cs", "class Gamma { }\n");
        _repo.Add("src/Lib/Gamma.cs");

        IReadOnlyDictionary<string, string> index = GitBlobs.Index(_repo.Root);

        Assert.Equal(RevParse(":src/Lib/Gamma.cs"), index["src/Lib/Gamma.cs"]);
        Assert.DoesNotContain("src/Lib/Gamma.cs", GitBlobs.TreeAtHead(_repo.Root).Keys);
    }

    [Fact]
    public void TreeAtHead_ListsOnlyCommittedSourceFiles_WithHeadOids()
    {
        CommitBaseline();

        IReadOnlyDictionary<string, string> tree = GitBlobs.TreeAtHead(_repo.Root);

        Assert.Equal(new[] { Alpha, Beta, AlphaTests }, tree.Keys.OrderBy(path => path, StringComparer.Ordinal));
        foreach ((string path, string oid) in tree)
        {
            Assert.Equal(RevParse("HEAD:" + path), oid);
        }
    }

    [Fact]
    public void TreeAtHead_NoCommits_ThrowsGitException()
    {
        _repo.Write(Alpha, "class Alpha { }\n");
        _repo.Add(Alpha);

        Assert.Throws<GitBlobs.GitException>(() => GitBlobs.TreeAtHead(_repo.Root));
    }

    [Fact]
    public void TrackedPaths_IsTheIndexInOrdinalOrder()
    {
        CommitBaseline();

        Assert.Equal(new[] { Alpha, Beta, AlphaTests }, GitBlobs.TrackedPaths(_repo.Root));
    }

    [Fact]
    public void UntrackedSources_ListsNewSourceFilesInOrdinalOrder()
    {
        CommitBaseline();
        _repo.Write(".gitignore", "src/Lib/Ignored.cs\n");
        _repo.Write("src/Lib/Zeta.cs", "class Zeta { }\n");
        _repo.Write("src/Lib/New/Apple.cs", "class Apple { }\n");
        _repo.Write("tests/Other/OtherTests.cs", "class OtherTests { }\n");
        _repo.Write("src/Lib/Ignored.cs", "class Ignored { }\n");
        _repo.Write("src/Lib/notes.txt", "not a source\n");
        _repo.Write("docs/Extra.cs", "// out of scope\n");

        IReadOnlyList<string> untracked = GitBlobs.UntrackedSources(_repo.Root);

        Assert.Equal(new[] { "src/Lib/New/Apple.cs", "src/Lib/Zeta.cs", "tests/Other/OtherTests.cs" }, untracked);
    }

    [Fact]
    public void UntrackedSources_CleanTree_ReturnsEmpty()
    {
        CommitBaseline();

        Assert.Empty(GitBlobs.UntrackedSources(_repo.Root));
    }

    [Fact]
    public void WorkingTree_UsesHashObjectForModifiedFiles_AndOmitsDeletedOnes()
    {
        CommitBaseline();
        string betaIndexOid = RevParse(":" + Beta);
        _repo.Write(Alpha, "namespace Lib;\n\npublic class Alpha { public int Changed; }\n");
        _repo.Delete(AlphaTests);
        _repo.Write("src/Lib/Untracked.cs", "class Untracked { }\n");

        IReadOnlyDictionary<string, string> tree = GitBlobs.WorkingTree(_repo.Root);

        Assert.Equal(new[] { Alpha, Beta }, tree.Keys.OrderBy(path => path, StringComparer.Ordinal));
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
        _repo.Write("README.md", "# changed, but out of scope\n");
        _repo.Write("src/Lib/Untracked.cs", "class Untracked { }\n");

        HashSet<string> modified = GitBlobs.ModifiedPaths(_repo.Root);

        Assert.Equal(new[] { Alpha, AlphaTests }, modified.OrderBy(path => path, StringComparer.Ordinal));
    }

    [Fact]
    public void ModifiedPaths_CleanTree_ReturnsEmpty()
    {
        CommitBaseline();

        Assert.Empty(GitBlobs.ModifiedPaths(_repo.Root));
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

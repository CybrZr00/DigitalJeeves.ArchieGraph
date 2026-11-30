using DigitalJeeves.ArchieGraph.Tests.TestSupport;

namespace DigitalJeeves.ArchieGraph.Tests;

/// <summary>
/// The process conventions of <see cref="GitProcess"/> that need no git: the NUL splitter and the
/// argument checks. Pure, so it runs under <c>--filter "Category!=RequiresGit"</c> on a machine
/// without git installed.
/// </summary>
public sealed class GitProcessContractTests
{
    /// <summary>NUL-separated output is split on NUL only: an empty record is dropped, a newline is kept.</summary>
    [Theory]
    [InlineData("", new string[] { })]
    [InlineData("a\0b\0", new string[] { "a", "b" })]
    [InlineData("a\0\0b", new string[] { "a", "b" })]
    [InlineData("a\0b", new string[] { "a", "b" })]
    [InlineData("\0\0\0", new string[] { })]
    [InlineData("a\nb\0c", new string[] { "a\nb", "c" })]
    [InlineData("a b'$(x).cs\0", new string[] { "a b'$(x).cs" })]
    public void SplitNul_ReturnsTheNonEmptyRecordsInOrder(string output, string[] expected)
    {
        Assert.Equal(expected, GitProcess.SplitNul(output));
    }

    /// <summary>A null output is a programming error, not "no records".</summary>
    [Fact]
    public void SplitNul_Null_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => GitProcess.SplitNul(null!));
    }

    /// <summary>A blank working directory cannot be "git's directory" by accident.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t")]
    public void Run_BlankWorkingDirectory_ThrowsArgumentException(string workingDirectory)
    {
        Assert.Throws<ArgumentException>(() => GitProcess.Run(workingDirectory, "status"));
    }

    /// <summary>A null working directory is reported as such, before any process is started.</summary>
    [Fact]
    public void Run_NullWorkingDirectory_Throws()
    {
        Assert.ThrowsAny<ArgumentException>(() => GitProcess.Run(null!, "status"));
    }

    /// <summary>A null argument array is refused rather than silently launching bare git.</summary>
    [Fact]
    public void Run_NullArguments_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => GitProcess.Run(Path.GetTempPath(), null!));
    }
}

/// <summary>
/// Drives <see cref="GitProcess"/> against a real, throwaway repository: the exit code comes back
/// instead of throwing, and an argument reaches git as one literal word however hostile it looks.
/// Needs <c>git</c> on PATH; exclude with <c>--filter "Category!=RequiresGit"</c>.
/// </summary>
[Trait("Category", "RequiresGit")]
public sealed class GitProcessTests : IDisposable
{
    private readonly TempGitRepository _repo = new();

    /// <inheritdoc />
    public void Dispose()
    {
        _repo.Dispose();
    }

    /// <summary>A successful command returns exit 0 and its standard output.</summary>
    [Fact]
    public void Run_SuccessfulCommand_ReturnsExitZeroAndOutput()
    {
        GitProcessResult result = GitProcess.Run(_repo.Root, "rev-parse", "--is-inside-work-tree");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("true", result.Output.Trim());
        Assert.DoesNotContain("fatal", result.Error, StringComparison.Ordinal);
    }

    /// <summary>A failing command returns a non-zero exit code and the text, and never throws.</summary>
    [Fact]
    public void Run_FailingCommand_ReturnsNonZeroAndError()
    {
        GitProcessResult result = GitProcess.Run(_repo.Root, "rev-parse", "--verify", "no-such-ref");

        Assert.NotEqual(0, result.ExitCode);
        Assert.NotEqual("", result.Error.Trim());
        Assert.Equal("", result.Output.Trim());
    }

    /// <summary>
    /// The argument-injection surface: a path with a space, a single quote, a newline and
    /// <c>$(touch pwned)</c> must reach git as one literal argument. If a shell ever saw it, the
    /// substitution would run and a file called <c>pwned</c> would appear in the repository.
    /// </summary>
    [Fact]
    public void Run_HostileArgument_IsPassedLiterallyAndRunsNothing()
    {
        string hostile = "a b'c\n$(touch pwned)`touch pwned`;touch pwned";

        GitProcessResult result = GitProcess.Run(_repo.Root, "rev-parse", "--verify", hostile);

        Assert.NotEqual(0, result.ExitCode);
        Assert.NotEqual("", result.Error.Trim());
        AssertNoFileNamed("pwned");
    }

    /// <summary>
    /// The same rule for a real path: a file whose name contains metacharacters can be staged and
    /// listed back byte for byte, which is what <see cref="GitProcess.SplitNul"/> exists for.
    /// </summary>
    [Fact]
    public void Run_FileNameWithMetacharacters_RoundTripsThroughLsFiles()
    {
        const string name = "a b'c$(touch pwned).cs";
        _repo.Write(name, "internal class Widget { }\n");

        GitProcessResult added = GitProcess.Run(_repo.Root, "add", "--", name);
        Assert.Equal(0, added.ExitCode);

        GitProcessResult listed = GitProcess.Run(_repo.Root, "ls-files", "-z", "--", "*.cs");
        Assert.Equal(0, listed.ExitCode);
        Assert.Contains(name, GitProcess.SplitNul(listed.Output));
        AssertNoFileNamed("pwned");
    }

    /// <summary>Fails if anything called <c>pwned</c> exists anywhere under the repository.</summary>
    private void AssertNoFileNamed(string fileName)
    {
        string[] found = Directory
            .EnumerateFiles(_repo.Root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetFileName(path))
            .Where(path => string.Equals(path, fileName, StringComparison.Ordinal))
            .ToArray();

        Assert.Empty(found);
    }
}

using DigitalJeeves.ArchieGraph.Tests.TestSupport;

namespace DigitalJeeves.ArchieGraph.Docs.Tests;

public sealed class InputTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "archiegraph-docs-tests", Guid.NewGuid().ToString("N"));

    public InputTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string path, string text)
    {
        string full = Path.Combine(_root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    [Fact]
    public void Catalog_ReadsKindFrameworkAndReferencesWithSharedProperties()
    {
        Write("Directory.Build.props", "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><OutputType>WinExe</OutputType><UseWPF>true</UseWPF></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Serilog" Version="4.0.0" />
                <ProjectReference Include="..\Core\Core.csproj" />
              </ItemGroup>
            </Project>
            """);
        Write("Core/Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
        Write("Broken/Broken.csproj", "<Project");

        IReadOnlyList<ProjectInfo> projects = ProjectCatalog.Read(_root,
        [
            new DiscoveredProject("App/App.csproj", false, ""),
            new DiscoveredProject("Core/Core.csproj", false, ""),
            new DiscoveredProject("Broken/Broken.csproj", false, ""),
        ]);

        ProjectInfo app = projects[0];
        Assert.Equal("desktop application", app.Kind);
        Assert.Equal(new[] { "net10.0" }, app.Frameworks);
        Assert.Equal(new PackageUse("Serilog", "4.0.0"), Assert.Single(app.Packages));
        Assert.Equal("Core/Core.csproj", Assert.Single(app.ProjectReferences));
        Assert.Equal("library", projects[1].Kind);
        Assert.Equal("web application", projects[2].Kind);
    }

    [Theory]
    [InlineData("/// <summary>Creates an <see cref=\"T:Shop.Order\"/>.</summary>", "Creates an Order.")]
    [InlineData("  /// <summary>\n  /// Saves <paramref name=\"id\"/>,\n  /// then logs.\n  /// </summary>\n  /// <returns>x</returns>", "Saves id, then logs.")]
    [InlineData("/// <summary>A &lt;b&gt; <c>tag</c></summary>", "A <b> tag")]
    [InlineData("/// <summary>Lists the <c>.bak</c> files (see <see cref=\"Backups\"/>) .</summary>", "Lists the .bak files (see Backups).")]
    [InlineData("// <summary>An ordinary comment.</summary>", null)]
    [InlineData("/// <summary></summary>", null)]
    public void Summary_ReadsDocumentationComments(string trivia, string? summary)
    {
        Assert.Equal(summary, DocComments.Summary(trivia));
    }

    [Theory]
    [InlineData("Microsoft.EntityFrameworkCore", "DbContext", "SaveChangesAsync", "database")]
    [InlineData("Microsoft.EntityFrameworkCore", "ModelBuilder", "Entity", null)]
    [InlineData("Microsoft.EntityFrameworkCore", "SqlServerDbContextOptionsExtensions", "UseSqlServer", null)]
    [InlineData("Dapper", "SqlMapper", "QueryAsync", "database")]
    [InlineData("System.Net.Http", "HttpClient", "PostAsync", "http")]
    [InlineData("System.Net.Http", "HttpClient", "GetHashCode", null)]
    [InlineData("System.Net.Http.Json", "HttpClientJsonExtensions", "GetFromJsonAsync", "http")]
    [InlineData("System.IO", "File", "ReadAllTextAsync", "file")]
    [InlineData("System.IO", "Path", "Combine", null)]
    [InlineData("System.IO", "MemoryStream", "Write", null)]
    [InlineData("System.Net.Mail", "SmtpClient", "SendMailAsync", "email")]
    [InlineData("System.Collections.Generic", "List", "Add", null)]
    public void Boundaries_AreWhereDataLeavesTheProcess(string space, string type, string member, string? kind)
    {
        Assert.Equal(kind, Boundaries.Classify(space, type, member));
    }

    [Fact]
    public void Facts_RoundTripAndRefuseAnotherSchema()
    {
        FactsDocument written = ShopScan.Build().Facts;

        FactsDocument read = Facts.Deserialize(Facts.Serialize(written));

        Assert.Equal(Facts.Serialize(written), Facts.Serialize(read));
        Assert.Throws<InvalidDataException>(() => Facts.Deserialize("{\"schema\": 2}"));
        Assert.Throws<InvalidDataException>(() => Facts.Deserialize("nonsense"));
        Assert.Empty(Facts.Deserialize("{\"schema\": 1, \"types\": null}").Types);
    }

    [Fact]
    public void Choices_AreSavedAndReadBack()
    {
        DocProject project = new() { Title = "Shop", Flows = [ShopScan.Create] };
        project.Items["asm:web"] = new ItemChoice { Status = DraftStatus.Rejected };

        project.Save(_root);
        DocProject read = DocProject.Load(_root);

        Assert.Equal("Shop", read.Title);
        Assert.Equal(DraftStatus.Rejected, read.Items["asm:web"].Status);
        Assert.Equal(ShopScan.Create, Assert.Single(read.Flows!));
        Assert.Contains("\"status\": \"rejected\"", File.ReadAllText(Path.Combine(_root, "docs", "docstudio.json")));
    }

    [Fact]
    public void Runner_PrefersTheToolShippedBesideTheApplication()
    {
        Assert.Equal("codegraph", ToolRunner.Locate(_root).Description);

        Write("tool/DigitalJeeves.ArchieGraph.dll", "");

        Assert.Equal("dotnet " + Path.Combine(_root, "tool", "DigitalJeeves.ArchieGraph.dll"), ToolRunner.Locate(_root).Description);
        Assert.Equal(
            new[] { "facts", "--out", ".codegraph/facts.json", "--map-out", ".codegraph/map.json", "--config", "codegraph/api.json" },
            ToolRunner.ScanArguments("codegraph/api.json"));
    }

    [Fact]
    public async Task Runner_ReportsOutputAndExitCode()
    {
        ScanResult version = await new ToolRunner("dotnet").RunAsync(_root, ["--version"]);
        ScanResult missing = await new ToolRunner("no-such-program-for-docs-tests").RunAsync(_root, []);

        Assert.True(version.Succeeded, version.Output);
        Assert.Matches("^\\d+\\.\\d+", version.Output);
        Assert.False(missing.Succeeded);
        Assert.Contains("Could not start", missing.Output);
    }

    [Fact]
    public async Task Runner_StopsWhenCancelled()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromMilliseconds(500));
        ToolRunner sleeper = OperatingSystem.IsWindows()
            ? new ToolRunner("ping", "-n", "30", "127.0.0.1")
            : new ToolRunner("sleep", "30");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sleeper.RunAsync(_root, [], cancel: cancel.Token));
    }

    [Fact]
    [Trait("Category", "RequiresGit")]
    public void Snapshot_CoversWhatTheScanLoadedUnderItsConfiguration()
    {
        using TempGitRepository repo = new();
        repo.Write(".gitignore", ".codegraph/\n");
        repo.Write("A/A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        repo.Write("B/B.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        repo.Write("B/B.cs", "class B { }");
        repo.Write("only-a.json", "{ \"include\": [\"A/**\"], \"exclude\": [\"B/\"] }");
        repo.Add();
        repo.Commit("start");
        SourceScope scope = SourceScope.Load(repo.Root, "only-a.json");
        ImplMapDocument map = new();
        foreach ((string path, string oid) in GitBlobs.WorkingTree(repo.Root, scope))
        {
            map.Sources[path] = oid;
        }

        repo.Write(".codegraph/map.json", ImplMap.Serialize(map));
        repo.Write(".codegraph/facts.json", Facts.Serialize(new FactsDocument
        {
            Config = "only-a.json",
            Projects = ["A/A.csproj"],
        }));

        RepositorySnapshot snapshot = RepositorySnapshot.Load(repo.Root);

        Assert.Equal("A/A.csproj", Assert.Single(snapshot.Projects).Path);
        Assert.Equal(0, snapshot.ChangedFiles);
        Assert.NotEmpty(snapshot.Commit);
    }

    [Fact]
    public void Snapshot_OfAnUnscannedRepositorySaysSo()
    {
        Assert.False(RepositorySnapshot.HasScan(_root));
        Assert.Throws<InvalidOperationException>(() => RepositorySnapshot.Load(_root));
    }
}

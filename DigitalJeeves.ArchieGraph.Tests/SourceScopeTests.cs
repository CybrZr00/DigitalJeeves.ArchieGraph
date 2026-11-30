using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DigitalJeeves.ArchieGraph.Tests.TestSupport;

namespace DigitalJeeves.ArchieGraph.Tests;

/// <summary>
/// Building a scope for a test without writing a configuration file: the JSON is serialised from an
/// anonymous object so a glob with a backslash in it stays readable.
/// </summary>
internal static class ScopeConfig
{
    /// <summary>The label used by every parsed-in-memory scope.</summary>
    public const string Label = "codegraph.json";

    /// <summary>Serialises <paramref name="value"/> and parses it, asserting it is accepted.</summary>
    public static SourceScope Parse(object value)
    {
        return SourceScope.Parse(JsonSerializer.Serialize(value), Label);
    }

    /// <summary>Parses <paramref name="json"/> text.</summary>
    public static SourceScope ParseText(string json) => SourceScope.Parse(json, Label);

    /// <summary>Parses the text and asserts it is refused.</summary>
    public static InvalidDataException Refuses(string json)
    {
        return Assert.Throws<InvalidDataException>(() => SourceScope.Parse(json, Label));
    }

    /// <summary>Builds a scope from the named keys only, so a test names just what it exercises.</summary>
    public static SourceScope Scoped(
        string[]? exclude = null,
        string[]? include = null,
        string[]? testProjects = null,
        string? tfm = null,
        string? map = null)
    {
        Dictionary<string, object> config = new(StringComparer.Ordinal);
        if (exclude != null)
        {
            config["exclude"] = exclude;
        }

        if (include != null)
        {
            config["include"] = include;
        }

        if (testProjects != null)
        {
            config["testProjects"] = testProjects;
        }

        if (tfm != null)
        {
            config["tfm"] = tfm;
        }

        if (map != null)
        {
            config["map"] = map;
        }

        return Parse(config);
    }

    /// <summary>The lowercase SHA-256 hex of <paramref name="text"/>, as the scope reports it.</summary>
    public static string HashOf(string text)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}

/// <summary>
/// The configuration reader: every key, every rejection and the size cap. Pure, so it runs on a
/// machine without git and survives <c>--filter "Category!=RequiresGit"</c>.
/// </summary>
public sealed class SourceScopeParseTests
{
    [Fact]
    public void Parse_ReadsEveryKey()
    {
        const string json = """
            {
              // narrowing, exclusions and the two overrides
              "exclude": ["samples/**", "obj/"],
              "include": ["src/**"],
              "testProjects": ["tools/*.Tests.csproj"],
              "tfm": "net8.0",
              "map": "docs/map.json",
            }
            """;

        SourceScope scope = ScopeConfig.ParseText(json);

        Assert.Equal(new[] { "samples/**", "obj/" }, scope.Exclude);
        Assert.Equal(new[] { "src/**" }, scope.Include);
        Assert.Equal(new[] { "tools/*.Tests.csproj" }, scope.TestProjects);
        Assert.Equal("net8.0", scope.Tfm);
        Assert.Equal("docs/map.json", scope.MapPath);
    }

    [Fact]
    public void Parse_KeysAreCaseInsensitive()
    {
        SourceScope scope = ScopeConfig.ParseText(
            "{ \"Exclude\": [\"obj/\"], \"INCLUDE\": [\"src/**\"], \"TestProjects\": [\"a.B.csproj\"], "
            + "\"Tfm\": \"net48\", \"Map\": \"m.json\" }");

        Assert.Equal(new[] { "obj/" }, scope.Exclude);
        Assert.Equal(new[] { "src/**" }, scope.Include);
        Assert.Equal(new[] { "a.B.csproj" }, scope.TestProjects);
        Assert.Equal("net48", scope.Tfm);
        Assert.Equal("m.json", scope.MapPath);
    }

    [Fact]
    public void Parse_EmptyObject_IsTheDefaultScope()
    {
        SourceScope scope = ScopeConfig.ParseText("{}");

        Assert.Null(scope.Tfm);
        Assert.Equal(SourceScope.DefaultMapPath, scope.MapPath);
        Assert.Equal("docs/impl-map.json", scope.MapPath);
        Assert.Empty(scope.Exclude);
        Assert.Empty(scope.Include);
        Assert.Empty(scope.TestProjects);
    }

    [Fact]
    public void Parse_UnknownKey_NamesTheKeyTheLabelAndTheKnownKeys()
    {
        InvalidDataException exception = ScopeConfig.Refuses("{ \"excludes\": [\"samples/**\"] }");

        Assert.Contains("unknown key", exception.Message, StringComparison.Ordinal);
        Assert.Contains("excludes", exception.Message, StringComparison.Ordinal);
        Assert.Contains(ScopeConfig.Label, exception.Message, StringComparison.Ordinal);
        Assert.Contains("testProjects", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_SeveralProblems_AreListedOnePerLine()
    {
        InvalidDataException exception = ScopeConfig.Refuses(
            "{ \"excludes\": [], \"include\": [\"/src\"], \"tfm\": 8 }");

        string[] problems = exception.Message
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith("  ", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(3, problems.Length);
        Assert.Contains(problems, line => line.Contains("excludes", StringComparison.Ordinal));
        Assert.Contains(problems, line => line.Contains("/src", StringComparison.Ordinal));
        Assert.Contains(problems, line => line.Contains("tfm", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("\"exclude\"")]
    public void Parse_NotAJsonObject_NamesTheLabel(string json)
    {
        InvalidDataException exception = ScopeConfig.Refuses(json);

        Assert.Contains(ScopeConfig.Label, exception.Message, StringComparison.Ordinal);
        Assert.Contains("the configuration", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_NullText_NamesTheLabel()
    {
        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => SourceScope.Parse(null!, ScopeConfig.Label));

        Assert.Contains(ScopeConfig.Label, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("exclude")]
    [InlineData("include")]
    [InlineData("testProjects")]
    [InlineData("tfm")]
    [InlineData("map")]
    public void Parse_WrongJsonType_NamesTheKey(string key)
    {
        // An object is a wrong type for every one of the five keys.
        InvalidDataException exception = ScopeConfig.Refuses("{ \"" + key + "\": { \"x\": 1 } }");

        Assert.Contains(key, exception.Message, StringComparison.Ordinal);
        Assert.Contains("an object", exception.Message, StringComparison.Ordinal);
        Assert.Contains(ScopeConfig.Label, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_ArrayElementOfTheWrongType_NamesTheKeyAndTheIndex()
    {
        InvalidDataException exception = ScopeConfig.Refuses("{ \"exclude\": [\"obj/\", 7] }");

        Assert.Contains("exclude[1]", exception.Message, StringComparison.Ordinal);
        Assert.Contains("a number", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_SingleStringInsteadOfArray_IsRefused()
    {
        InvalidDataException exception = ScopeConfig.Refuses("{ \"exclude\": \"obj/\" }");

        Assert.Contains("exclude", exception.Message, StringComparison.Ordinal);
        Assert.Contains("a string", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/src")]
    [InlineData("samples\\bin")]
    [InlineData("a//b")]
    [InlineData("../x")]
    [InlineData("a/../b")]
    public void Parse_BadGlob_NamesTheKeyAndTheGlob(string glob)
    {
        Dictionary<string, object> config = new(StringComparer.Ordinal) { ["exclude"] = new[] { glob } };

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => SourceScope.Parse(JsonSerializer.Serialize(config), ScopeConfig.Label));

        Assert.Contains("exclude", exception.Message, StringComparison.Ordinal);
        Assert.Contains(ScopeConfig.Label, exception.Message, StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(glob))
        {
            Assert.Contains(glob, exception.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("include")]
    [InlineData("testProjects")]
    public void Parse_BadGlobInAnyKey_IsRefused(string key)
    {
        Dictionary<string, object> config = new(StringComparer.Ordinal) { [key] = new[] { "/rooted" } };

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => SourceScope.Parse(JsonSerializer.Serialize(config), ScopeConfig.Label));

        Assert.Contains(key, exception.Message, StringComparison.Ordinal);
        Assert.Contains("/rooted", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("\t")]
    public void Parse_BlankTfm_IsRefused(string tfm)
    {
        Dictionary<string, object> config = new(StringComparer.Ordinal) { ["tfm"] = tfm };

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => SourceScope.Parse(JsonSerializer.Serialize(config), ScopeConfig.Label));

        Assert.Contains("tfm", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/etc/passwd")]
    [InlineData("../impl-map.json")]
    [InlineData("docs/../impl-map.json")]
    [InlineData("docs//impl-map.json")]
    [InlineData("docs\\impl-map.json")]
    public void Parse_NonCanonicalMap_IsRefused(string map)
    {
        Dictionary<string, object> config = new(StringComparer.Ordinal) { ["map"] = map };

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => SourceScope.Parse(JsonSerializer.Serialize(config), ScopeConfig.Label));

        Assert.Contains("map", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_TextOverTheCap_IsRefusedBeforeAnyParse()
    {
        // Not JSON at all: the size check has to win, or a 10 MB file would be reported as a syntax
        // error and a user would go looking in the wrong place.
        string json = new('x', SourceScope.MaxConfigBytes + 1);

        InvalidDataException exception = ScopeConfig.Refuses(json);

        Assert.Contains(
            SourceScope.MaxConfigBytes.ToString(CultureInfo.InvariantCulture),
            exception.Message,
            StringComparison.Ordinal);
        Assert.Contains(ScopeConfig.Label, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("not valid JSON", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_TextExactlyAtTheCap_IsAccepted()
    {
        string json = "{}" + new string(' ', SourceScope.MaxConfigBytes - 2);
        Assert.Equal(SourceScope.MaxConfigBytes, Encoding.UTF8.GetByteCount(json));

        Assert.Equal(SourceScope.DefaultMapPath, ScopeConfig.ParseText(json).MapPath);
    }

    [Fact]
    public void Parse_BlankSourceLabel_Throws()
    {
        Assert.Throws<ArgumentException>(() => SourceScope.Parse("{}", " "));
    }

    [Fact]
    public void ConfigHash_IsTheSha256OfTheText()
    {
        const string json = "{ \"tfm\": \"net8.0\" }";

        SourceScope scope = ScopeConfig.ParseText(json);

        Assert.Equal(ScopeConfig.HashOf(json), scope.ConfigHash);
        Assert.Equal(64, scope.ConfigHash.Length);
        Assert.All(scope.ConfigHash, character => Assert.True(character is (>= '0' and <= '9') or (>= 'a' and <= 'f')));
    }

    [Fact]
    public void ConfigHash_DiffersForDifferentText_AndMatchesEqualText()
    {
        SourceScope one = ScopeConfig.ParseText("{ \"tfm\": \"net8.0\" }");
        SourceScope same = ScopeConfig.ParseText("{ \"tfm\": \"net8.0\" }");
        SourceScope other = ScopeConfig.ParseText("{ \"tfm\": \"net9.0\" }");

        Assert.Equal(one.ConfigHash, same.ConfigHash);
        Assert.NotEqual(one.ConfigHash, other.ConfigHash);
        Assert.NotEqual(ScopeConfig.HashOf(""), one.ConfigHash);
    }

    [Fact]
    public void Pathspecs_AreTheWholeRepositoryPrefilter()
    {
        Assert.Equal(
            new[]
            {
                "*.cs",
                "*.csproj",
                "*.sln",
                "*.slnx",
                "*Directory.Build.props",
                "*Directory.Packages.props",
            },
            ScopeConfig.ParseText("{}").Pathspecs);
    }

    [Fact]
    public void Pathspecs_EveryEntryCarriesAWildcardSoNestedCopiesMatch()
    {
        // git treats a wildcard-free pathspec as a literal path, so a bare "Directory.Build.props"
        // would only ever select the root copy and a nested one would silently drop out of the
        // index read while still appearing at HEAD.
        Assert.All(
            ScopeConfig.ParseText("{}").Pathspecs,
            pathspec => Assert.Contains("*", pathspec, StringComparison.Ordinal));
    }
}

/// <summary>
/// Glob semantics and the source predicate: the rule that replaced the <c>src/</c> and <c>tests/</c>
/// prefix test. Pure, so it runs without git.
/// </summary>
public sealed class SourceScopeMatchTests
{
    [Theory]
    [InlineData("*.cs", "A.cs", true)]
    [InlineData("*.cs", "src/A.cs", false)]
    [InlineData("*.cs", "docs/Deep/A.cs", false)]
    [InlineData("**/*.cs", "A.cs", true)]
    [InlineData("**/*.cs", "src/A.cs", true)]
    [InlineData("**/*.cs", "a/b/c.cs", true)]
    [InlineData("src/*.cs", "src/A.cs", true)]
    [InlineData("src/*.cs", "src/deep/A.cs", false)]
    [InlineData("src/**.cs", "src/deep/A.cs", true)]
    [InlineData("src/**/A.cs", "src/A.cs", true)]
    [InlineData("src/**/A.cs", "src/x/y/A.cs", true)]
    [InlineData("?", "a", true)]
    [InlineData("?", "/", false)]
    [InlineData("A?.cs", "AB.cs", true)]
    [InlineData("A?.cs", "A/.cs", false)]
    [InlineData("samples/", "samples/A.cs", true)]
    [InlineData("samples/", "samples/deep/A.cs", true)]
    [InlineData("samples/", "samples", false)]
    [InlineData("samples/", "src/samples/A.cs", false)]
    [InlineData("Src/**", "src/A.cs", false)]
    [InlineData("*.CS", "A.cs", false)]
    [InlineData("src/Lib/Alpha.cs", "src/Lib/Alpha.cs", true)]
    [InlineData("src/Lib/Alpha.cs", "src/Lib/Beta.cs", false)]
    public void Glob_MatchingIsOrdinalAndGitStyle(string glob, string path, bool expected)
    {
        SourceScope scope = ScopeConfig.Scoped(exclude: new[] { glob });

        Assert.Equal(expected, scope.IsExcluded(path));
    }

    [Fact]
    public void Glob_ManyWildcardsOnALongPath_FinishesPromptly()
    {
        SourceScope scope = ScopeConfig.Scoped(exclude: new[] { "**a**a**a**a**a" });
        string path = new string('a', 10_000);

        Stopwatch stopwatch = Stopwatch.StartNew();
        bool excluded = scope.IsExcluded(path);
        stopwatch.Stop();

        Assert.True(excluded);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), "matching took " + stopwatch.Elapsed);
    }

    [Theory]
    [InlineData("A.cs")]
    [InlineData("docs/A.cs")]
    [InlineData("src/A.cs")]
    [InlineData("tests/A.cs")]
    [InlineData("Src/A.cs")]
    [InlineData("srcx/A.cs")]
    [InlineData("src/A.csproj")]
    [InlineData("nested/Directory.Build.props")]
    [InlineData("Directory.Packages.props")]
    [InlineData("A.sln")]
    [InlineData("A.slnx")]
    public void IsSource_AcceptsTrackedFilesAnywhere(string path)
    {
        Assert.True(ScopeConfig.ParseText("{}").IsSource(path));
    }

    [Theory]
    [InlineData("A.txt")]
    [InlineData("A.CS")]
    [InlineData("A.cs.bak")]
    [InlineData("README.md")]
    [InlineData("../A.cs")]
    [InlineData("/A.cs")]
    [InlineData("A\\B.cs")]
    [InlineData("./A.cs")]
    [InlineData("src//A.cs")]
    [InlineData("")]
    public void IsSource_RejectsOtherKindsAndShapes(string path)
    {
        Assert.False(ScopeConfig.ParseText("{}").IsSource(path));
    }

    [Theory]
    [InlineData("A.cs")]
    [InlineData("docs/A.cs")]
    [InlineData("src/A.csproj")]
    [InlineData("nested/Directory.Build.props")]
    public void IsSource_ExcludeGlobsWin(string path)
    {
        SourceScope scope = ScopeConfig.Scoped(exclude: new[] { "**/*" });

        Assert.False(scope.IsSource(path));
        Assert.True(scope.IsExcluded(path));
    }

    [Fact]
    public void Exclude_RemovesExactlyTheIntendedPaths()
    {
        SourceScope scope = ScopeConfig.Scoped(
            exclude: new[] { "**/Generated*.cs", "samples/**", "src/Lib/Old.cs" });

        // A g.cs-style pattern, which **/ makes match at the root too.
        Assert.False(scope.IsSource("src/GeneratedThing.cs"));
        Assert.False(scope.IsSource("src/Lib/GeneratedThing.cs"));
        Assert.False(scope.IsSource("GeneratedThing.cs"));

        // A directory subtree.
        Assert.False(scope.IsSource("samples/A.cs"));
        Assert.False(scope.IsSource("samples/deep/B.cs"));

        // A single file.
        Assert.False(scope.IsSource("src/Lib/Old.cs"));

        // Everything else stays.
        Assert.True(scope.IsSource("src/Lib/New.cs"));
        Assert.True(scope.IsSource("src/GeneratedThing.csproj"));

        // **/ matches zero or more directories, so the pattern is depth-independent: the same
        // generated name is excluded one level down and at the root alike...
        Assert.False(scope.IsSource("src1/GeneratedThing.cs"));

        // ...while a name the pattern does not cover is untouched, and a .bak is not a .cs.
        Assert.True(scope.IsSource("src1/HandWritten.cs"));
        Assert.False(scope.IsExcluded("src/Lib/GeneratedThing.cs.bak"));
    }

    [Theory]
    [InlineData("A.cs", true)]
    [InlineData("docs/A.cs", true)]
    [InlineData("src/A.csproj", false)]
    [InlineData("A.CS", false)]
    [InlineData("A.csproj", false)]
    [InlineData("A.txt", false)]
    [InlineData("A", false)]
    [InlineData("A.cs.bak", false)]
    public void IsCSharpFile_IsOrdinal(string path, bool expected)
    {
        Assert.Equal(expected, SourceScope.IsCSharpFile(path));
    }

    [Theory]
    [InlineData("A.csproj", true)]
    [InlineData("src/A.csproj", true)]
    [InlineData("A.sln", true)]
    [InlineData("A.slnx", true)]
    [InlineData("Directory.Build.props", true)]
    [InlineData("nested/Directory.Build.props", true)]
    [InlineData("Directory.Packages.props", true)]
    [InlineData("A.txt", false)]
    [InlineData("Directory.Build.targets", false)]
    [InlineData("src/A.cs", false)]
    [InlineData("A.CSProj", false)]
    public void IsProjectOrBuildFile_MatchesByNameAtAnyDepth(string path, bool expected)
    {
        Assert.Equal(expected, SourceScope.IsProjectOrBuildFile(path));
    }

    [Theory]
    [InlineData("A.cs", true)]
    [InlineData("src/A.csproj", true)]
    [InlineData("README.md", false)]
    [InlineData("notes.txt", false)]
    public void IsTrackableFile_CoversBothKinds(string path, bool expected)
    {
        Assert.Equal(expected, SourceScope.IsTrackableFile(path));
    }

    [Theory]
    [InlineData("A.cs", true)]
    [InlineData("docs/A.cs", true)]
    [InlineData("src/A.cs", true)]
    [InlineData("", false)]
    [InlineData("/A.cs", false)]
    [InlineData("A\\B.cs", false)]
    [InlineData("./A.cs", false)]
    [InlineData("../A.cs", false)]
    [InlineData("src/A/../B.cs", false)]
    [InlineData("src//A.cs", false)]
    [InlineData("src/A.cs/", false)]
    public void HasCanonicalPathShape_KeepsTheShapeRules(string path, bool expected)
    {
        Assert.Equal(expected, SourceScope.HasCanonicalPathShape(path));
    }

    [Fact]
    public void IncludesProject_EmptyIncludeIncludesEverything()
    {
        SourceScope scope = ScopeConfig.Scoped();

        Assert.True(scope.IncludesProject("src/Lib/Lib.csproj"));
        Assert.True(scope.IncludesProject("samples/Sample/Sample.csproj"));
    }

    [Fact]
    public void IncludesProject_NarrowsToTheMatchingProjects()
    {
        SourceScope scope = ScopeConfig.Scoped(include: new[] { "src/**" });

        Assert.True(scope.IncludesProject("src/Lib/Lib.csproj"));
        Assert.True(scope.IncludesProject("src/Deep/More.csproj"));
        Assert.False(scope.IncludesProject("samples/Sample/Sample.csproj"));
        Assert.False(scope.IncludesProject("tools/Tool.csproj"));
    }

    [Fact]
    public void IncludesProject_ExcludeWinsOverInclude()
    {
        SourceScope scope = ScopeConfig.Scoped(include: new[] { "src/**" }, exclude: new[] { "src/Samples/**" });

        Assert.True(scope.IncludesProject("src/Lib/Lib.csproj"));
        Assert.False(scope.IncludesProject("src/Samples/Sample.csproj"));
    }

    [Fact]
    public void IncludesProject_IsOrdinalAndCaseSensitive()
    {
        SourceScope scope = ScopeConfig.Scoped(include: new[] { "Src/**" });

        Assert.False(scope.IncludesProject("src/Lib/Lib.csproj"));
        Assert.True(scope.IncludesProject("Src/Lib/Lib.csproj"));
    }

    [Fact]
    public void ForcesTestProject_FiresOnlyForATestProjectsMatch()
    {
        SourceScope scope = ScopeConfig.Scoped(testProjects: new[] { "tools/*.Tests.csproj" });

        Assert.True(scope.ForcesTestProject("tools/Lib.Tests.csproj"));
        Assert.False(scope.ForcesTestProject("tools/Lib.csproj"));
        Assert.False(scope.ForcesTestProject("src/Lib.Tests.csproj"));
        Assert.False(scope.ForcesTestProject("tools/lib.tests.csproj"));
    }

    [Fact]
    public void ForcesTestProject_EmptyMeansNothingIsForced()
    {
        Assert.False(ScopeConfig.Scoped().ForcesTestProject("tools/Lib.Tests.csproj"));
    }

    [Theory]
    [InlineData("a\\b", "a/b")]
    [InlineData("a/b", "a/b")]
    [InlineData("\\", "/")]
    [InlineData("", "")]
    public void ToSlashPath_ReplacesBackslashes(string path, string expected)
    {
        Assert.Equal(expected, SourceScope.ToSlashPath(path));
    }

    [Fact]
    public void Relative_ReturnsTheRepositoryRelativeSlashPath()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "archiegraph-relative"));
        string path = Path.Combine(root, "src", "Lib", "Lib.csproj");

        Assert.Equal("src/Lib/Lib.csproj", SourceScope.Relative(root, path));
    }

    [Fact]
    public void Relative_OutsideTheRoot_ReturnsTheSlashNormalisedInput()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "archiegraph-relative"));
        string outside = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "archiegraph-elsewhere", "Lib.csproj"));

        Assert.Equal(SourceScope.ToSlashPath(outside), SourceScope.Relative(root, outside));
    }

    [Fact]
    public void StaticHelpers_RejectNull()
    {
        Assert.Throws<ArgumentNullException>(() => SourceScope.HasCanonicalPathShape(null!));
        Assert.Throws<ArgumentNullException>(() => SourceScope.IsCSharpFile(null!));
        Assert.Throws<ArgumentNullException>(() => SourceScope.IsProjectOrBuildFile(null!));
        Assert.Throws<ArgumentNullException>(() => SourceScope.IsTrackableFile(null!));
        Assert.Throws<ArgumentNullException>(() => SourceScope.ToSlashPath(null!));
        Assert.Throws<ArgumentException>(() => SourceScope.Relative(" ", "a"));
        Assert.Throws<ArgumentException>(() => SourceScope.Relative("a", " "));
    }

    [Fact]
    public void InstancePredicates_RejectNull()
    {
        SourceScope scope = ScopeConfig.Scoped();

        Assert.Throws<ArgumentNullException>(() => scope.IsSource(null!));
        Assert.Throws<ArgumentNullException>(() => scope.IsExcluded(null!));
        Assert.Throws<ArgumentNullException>(() => scope.IncludesProject(null!));
        Assert.Throws<ArgumentNullException>(() => scope.ForcesTestProject(null!));
    }
}

/// <summary>
/// The three-source fallback that makes <c>check --staged</c> and <c>check --head</c> apply the same
/// scope as <c>emit</c>: the working tree, then the index, then <c>HEAD</c>. Needs <c>git</c> on PATH.
/// </summary>
[Trait("Category", "RequiresGit")]
public sealed class SourceScopeLoadTests : IDisposable
{
    private const string ConfigPath = "codegraph.json";

    private readonly TempGitRepository _repo = new();

    public void Dispose()
    {
        _repo.Dispose();
    }

    private void CommitBaseline()
    {
        _repo.Write("A.cs", "namespace Lib;\n\npublic class A { }\n");
        _repo.Add();
        _repo.Commit("baseline");
    }

    private static string Config(string tfm) => JsonSerializer.Serialize(new { tfm });

    [Fact]
    public void Load_AbsentEverywhere_ReturnsTheDefaultScope()
    {
        CommitBaseline();

        SourceScope scope = SourceScope.Load(_repo.Root);

        Assert.Null(scope.Tfm);
        Assert.Equal(SourceScope.DefaultMapPath, scope.MapPath);
        Assert.Empty(scope.Exclude);
        Assert.Empty(scope.Include);
        Assert.Empty(scope.TestProjects);
        Assert.Equal(ScopeConfig.HashOf(""), scope.ConfigHash);
    }

    [Fact]
    public void Load_WorkingTreeBeatsIndexBeatsHead()
    {
        _repo.Write(ConfigPath, Config("net8.0"));
        _repo.Add();
        _repo.Commit("config");

        // Only the index disagrees with HEAD.
        _repo.Write(ConfigPath, Config("net9.0"));
        _repo.Add(ConfigPath);
        Assert.Equal("net9.0", SourceScope.Load(_repo.Root).Tfm);

        // The working tree wins over both.
        _repo.Write(ConfigPath, Config("net10.0"));
        Assert.Equal("net10.0", SourceScope.Load(_repo.Root).Tfm);

        // Gone from the working tree: the index answers.
        _repo.Delete(ConfigPath);
        Assert.Equal("net9.0", SourceScope.Load(_repo.Root).Tfm);

        // Gone from the index too: only HEAD is left.
        _repo.Git("rm", "--cached", "--quiet", "--", ConfigPath);
        Assert.Equal("net8.0", SourceScope.Load(_repo.Root).Tfm);
    }

    [Fact]
    public void Load_ConfigStagedButNotCommitted_Applies()
    {
        CommitBaseline();
        _repo.Write(ConfigPath, Config("net9.0"));
        _repo.Add(ConfigPath);
        _repo.Delete(ConfigPath);

        Assert.Equal("net9.0", SourceScope.Load(_repo.Root).Tfm);
    }

    [Fact]
    public void Load_ConfigOnlyAtHead_StillApplies()
    {
        _repo.Write(ConfigPath, Config("net8.0"));
        _repo.Add();
        _repo.Commit("config");
        _repo.Delete(ConfigPath);
        _repo.Git("rm", "--cached", "--quiet", "--", ConfigPath);

        Assert.Equal("net8.0", SourceScope.Load(_repo.Root).Tfm);
    }

    [Fact]
    public void Load_ConfiguredMapPath_IsUsed()
    {
        CommitBaseline();
        _repo.Write(ConfigPath, JsonSerializer.Serialize(new { map = "docs/graph.json" }));
        _repo.Add(ConfigPath);
        _repo.Commit("config");

        Assert.Equal("docs/graph.json", SourceScope.Load(_repo.Root).MapPath);
    }

    [Fact]
    public void Load_ExplicitConfigAbsentEverywhere_ThrowsNamingIt()
    {
        CommitBaseline();

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => SourceScope.Load(_repo.Root, "configs/codegraph.json"));

        Assert.Contains("configs/codegraph.json", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_ExplicitConfig_IsReadAndBackslashesAreNormalised()
    {
        CommitBaseline();
        _repo.Write("configs/codegraph.json", Config("net48"));
        _repo.Add("configs/codegraph.json");
        _repo.Commit("config");

        SourceScope forward = SourceScope.Load(_repo.Root, "configs/codegraph.json");
        SourceScope backslash = SourceScope.Load(_repo.Root, "configs\\codegraph.json");

        Assert.Equal("net48", forward.Tfm);
        Assert.Equal(forward.ConfigHash, backslash.ConfigHash);
    }

    [Theory]
    [InlineData("/etc/codegraph.json")]
    [InlineData("../codegraph.json")]
    [InlineData("")]
    public void Load_ConfigPathOutsideTheRepository_IsRefused(string configPath)
    {
        CommitBaseline();

        Assert.Throws<InvalidDataException>(() => SourceScope.Load(_repo.Root, configPath));
    }

    [Fact]
    public void Load_BiggerThanTheCap_IsRefusedNamingTheCap()
    {
        CommitBaseline();
        _repo.Write(
            ConfigPath,
            "{ \"tfm\": \"" + new string('x', SourceScope.MaxConfigBytes) + "\" }");

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => SourceScope.Load(_repo.Root));

        Assert.Contains(
            SourceScope.MaxConfigBytes.ToString(CultureInfo.InvariantCulture),
            exception.Message,
            StringComparison.Ordinal);
        Assert.Contains(ConfigPath, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_BadConfiguration_NamesTheFileAndTheKey()
    {
        CommitBaseline();
        _repo.Write(ConfigPath, "{ \"excludes\": [] }");
        _repo.Add(ConfigPath);
        _repo.Commit("bad config");

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => SourceScope.Load(_repo.Root));

        Assert.Contains("excludes", exception.Message, StringComparison.Ordinal);
        Assert.Contains(ConfigPath, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_BadConfigurationInTheIndex_NamesTheFile()
    {
        CommitBaseline();
        _repo.Write(ConfigPath, "{ \"exclude\": [\"a//b\"] }");
        _repo.Add(ConfigPath);
        _repo.Delete(ConfigPath);

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => SourceScope.Load(_repo.Root));

        Assert.Contains("a//b", exception.Message, StringComparison.Ordinal);
        Assert.Contains(ConfigPath, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_NestedBuildFiles_AppearInBothTheIndexReadAndHead()
    {
        // F3.15: a wildcard-free "Directory.Build.props" pathspec matches only the root copy, so a
        // nested copy appeared at HEAD (which hashes the whole tree) and vanished from the index
        // read. The two tree reads must agree, or every nested build file looks like drift.
        _repo.Write("Directory.Build.props", "<Project />\n");
        _repo.Write("src/Directory.Build.props", "<Project />\n");
        _repo.Write("src/Directory.Packages.props", "<Project />\n");
        _repo.Write("src/Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        _repo.Write("src/Lib/readme.md", "not mapped\n");
        _repo.Add();
        _repo.Commit("nested build files");

        SourceScope scope = SourceScope.Load(_repo.Root);

        string[] expected =
        {
            "Directory.Build.props",
            "src/Directory.Build.props",
            "src/Directory.Packages.props",
            "src/Lib/Lib.csproj",
        };

        Assert.Equal(
            expected,
            GitBlobs.Index(_repo.Root, scope).Keys.OrderBy(path => path, StringComparer.Ordinal));
        Assert.Equal(
            expected,
            GitBlobs.TreeAtHead(_repo.Root, scope).Keys.OrderBy(path => path, StringComparer.Ordinal));
        Assert.Equal(expected, GitBlobs.TrackedPaths(_repo.Root, scope));
    }

    [Fact]
    public void Load_BlankRoot_Throws()
    {
        Assert.Throws<ArgumentException>(() => SourceScope.Load(" "));
    }
}

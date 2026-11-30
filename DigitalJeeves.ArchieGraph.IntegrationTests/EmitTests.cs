using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using DigitalJeeves.ArchieGraph.Tests.TestSupport;

namespace DigitalJeeves.ArchieGraph.IntegrationTests;

/// <summary>Runs the built tool against a throwaway repository, loading real projects through MSBuild.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "RequiresGit")]
public sealed class EmitTests
{
    /// <summary>
    /// Three projects, none of them restored: a netstandard2.1 library, a net10.0 Razor library that
    /// uses it, and a test project. One run covers starting the tool, restoring several projects,
    /// loading the SDK's Razor generator and following references from one project into another.
    /// </summary>
    [Fact]
    public void Emit_OnAnUnrestoredRepository_MapsReferencesBetweenProjects()
    {
        using TempGitRepository repo = new();
        repo.Write(".gitignore", "bin/\nobj/\n");

        // netstandard2.1 on purpose: its types reach a net10.0 project as retargeted symbols.
        repo.Write("Core/Core.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>netstandard2.1</TargetFramework></PropertyGroup>
            </Project>
            """);
        repo.Write("Core/Types.cs", """
            namespace Core
            {
                public class Repo<T> { }
                public class Money { }
                public interface IClock { }
            }
            """);

        repo.Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.Razor">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <FrameworkReference Include="Microsoft.AspNetCore.App" />
                <ProjectReference Include="../Core/Core.csproj" />
              </ItemGroup>
            </Project>
            """);
        repo.Write("App/Order.cs", "namespace App { public class Order { } }\n");
        repo.Write("App/OrderRepo.cs", "namespace App { public class OrderRepo : Core.Repo<Order> { } }\n");
        repo.Write("App/Clock.cs", "namespace App { public class Clock : Core.IClock { public Core.Money Price; } }\n");

        // OrderView exists only if the Razor source generator ran.
        repo.Write("App/OrderView.razor", "<p>order</p>\n");
        repo.Write("App/ViewHost.cs", "namespace App { public class ViewHost { public System.Type View => typeof(OrderView); } }\n");

        repo.Write("App.Tests/App.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../App/App.csproj" /></ItemGroup>
            </Project>
            """);

        // The tool matches test attributes by name, so the fixture needs no test framework package.
        repo.Write("App.Tests/MoneyTests.cs", """
            namespace App.Tests
            {
                public sealed class FactAttribute : System.Attribute { }

                public class MoneyTests
                {
                    [Fact]
                    public void UsesCoreTypes()
                    {
                        object[] used = { new Core.Money(), new Core.Repo<int>() };
                    }
                }
            }
            """);
        repo.Add();

        (int exitCode, string output) = RunTool(repo.Root, "emit");

        Assert.True(exitCode == 0, output);
        (List<string> edges, List<string> exercises) = ReadMap(repo);
        Assert.Contains("T:App.OrderRepo inherits T:Core.Repo<T>", edges);
        Assert.Contains("T:App.Clock implements T:Core.IClock", edges);
        Assert.Contains("T:App.Clock references T:Core.Money", edges);
        Assert.Equal(new[] { "T:Core.Money", "T:Core.Repo<T>" }, exercises);
    }

    /// <summary>
    /// A library that lives in the repository but is consumed as a NuGet package. The consumer binds
    /// to types in the compiled assembly, and those have to lead back to the library's source.
    /// </summary>
    [Fact]
    public void EmitAndCallers_OnALibraryConsumedAsAPackage_FollowReferencesIntoItsSource()
    {
        using TempGitRepository repo = new();
        repo.Write(".gitignore", "bin/\nobj/\nfeed/\n.packages/\n");

        // The fixture's own feed and packages folder, so nothing reaches the machine's NuGet cache.
        repo.Write("NuGet.config", """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <config><add key="globalPackagesFolder" value=".packages" /></config>
              <packageSources>
                <clear />
                <add key="feed" value="feed" />
              </packageSources>
            </configuration>
            """);

        repo.Write("Shipping/Shipping.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        repo.Write("Shipping/Types.cs", """
            namespace Shipping
            {
                public class Parcel<T> { }
                public interface ICarrier { }
                public static class Rates { public static int For(int weight) => weight; }
            }
            """);

        repo.Write("Courier/Courier.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="Shipping" Version="1.0.0" /></ItemGroup>
            </Project>
            """);
        repo.Write("Courier/Van.cs", """
            namespace Courier
            {
                public class Van : Shipping.ICarrier
                {
                    public Shipping.Parcel<int> Load;

                    public int Price() => Shipping.Rates.For(2);
                }
            }
            """);

        repo.Write("Courier.Tests/Courier.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Courier/Courier.csproj" /></ItemGroup>
            </Project>
            """);
        repo.Write("Courier.Tests/VanTests.cs", """
            namespace Courier.Tests
            {
                public sealed class FactAttribute : System.Attribute { }

                public class VanTests
                {
                    [Fact]
                    public void Loads()
                    {
                        object[] used = { new Courier.Van(), new Shipping.Parcel<int>() };
                    }
                }
            }
            """);

        (int packExitCode, string packOutput) = RunDotnet(
            repo.Root, "pack", "Shipping/Shipping.csproj", "--output", "feed", "--disable-build-servers");
        Assert.True(packExitCode == 0, packOutput);
        repo.Add();

        (int exitCode, string output) = RunTool(repo.Root, "emit");

        Assert.True(exitCode == 0, output);
        (List<string> edges, List<string> exercises) = ReadMap(repo);
        Assert.Contains("T:Courier.Van implements T:Shipping.ICarrier", edges);
        Assert.Contains("T:Courier.Van references T:Shipping.Parcel<T>", edges);
        Assert.Contains("T:Courier.Van references T:Shipping.Rates", edges);
        Assert.Equal(new[] { "T:Courier.Van", "T:Shipping.Parcel<T>" }, exercises);

        (int callersExitCode, string callers) = RunTool(repo.Root, "callers", "--symbol", "Rates.For", "--no-cache");

        Assert.True(callersExitCode == 0, callers);
        Assert.Contains("Courier.Van.Price()", callers);
    }

    /// <summary>The map's edges as "from kind to", and what its single test exercises.</summary>
    private static (List<string> Edges, List<string> Exercises) ReadMap(TempGitRepository repo)
    {
        using JsonDocument map = JsonDocument.Parse(File.ReadAllText(repo.PathOf("docs/impl-map.json")));
        List<string> edges = map.RootElement.GetProperty("edges").EnumerateArray()
            .Select(edge => edge.GetProperty("from").GetString() + " " + edge.GetProperty("kind").GetString()
                + " " + edge.GetProperty("to").GetString())
            .ToList();
        JsonElement test = Assert.Single(map.RootElement.GetProperty("tests").EnumerateArray().ToList());
        List<string> exercises = test.GetProperty("exercises").EnumerateArray()
            .Select(item => item.GetString()!)
            .ToList();
        return (edges, exercises);
    }

    /// <summary>Runs the built tool in <paramref name="workingDirectory"/>, as a user would.</summary>
    internal static (int ExitCode, string Output) RunTool(string workingDirectory, params string[] arguments)
    {
        string tool = typeof(EmitTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "ToolAssembly")
            .Value!;
        return RunDotnet(workingDirectory, arguments.Prepend(Path.GetFullPath(tool)).ToArray());
    }

    private static (int ExitCode, string Output) RunDotnet(string workingDirectory, params string[] arguments)
    {
        ProcessStartInfo startInfo = new("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        // `dotnet test` exports its own MSBuild locations; the tool has to find MSBuild for itself.
        startInfo.Environment.Remove("MSBUILD_EXE_PATH");
        startInfo.Environment.Remove("MSBuildSDKsPath");
        startInfo.Environment.Remove("MSBuildExtensionsPath");

        // It would override the fixture's packages folder.
        startInfo.Environment.Remove("NUGET_PACKAGES");

        // On first use the SDK may install missing workload packs. A test must not change the machine.
        startInfo.Environment["DOTNET_SKIP_WORKLOAD_INTEGRITY_CHECK"] = "true";

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("dotnet could not be started");
        Task<string> standardOutput = process.StandardOutput.ReadToEndAsync();
        Task<string> standardError = process.StandardError.ReadToEndAsync();
        Task finished = Task.WhenAll(process.WaitForExitAsync(), standardOutput, standardError);
        if (!finished.Wait(TimeSpan.FromMinutes(3)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("dotnet " + string.Join(' ', arguments) + " did not finish within three minutes");
        }

        return (process.ExitCode, standardOutput.Result + standardError.Result);
    }
}

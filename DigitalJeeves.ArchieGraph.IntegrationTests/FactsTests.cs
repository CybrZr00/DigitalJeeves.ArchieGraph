using DigitalJeeves.ArchieGraph.Tests.TestSupport;

namespace DigitalJeeves.ArchieGraph.IntegrationTests;

/// <summary>Runs <c>codegraph facts</c> against a small web application.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "RequiresGit")]
public sealed class FactsTests
{
    [Fact]
    public void Facts_OnAWebApplication_RecordsEntryPointsCallsAndBoundaries()
    {
        using TempGitRepository repo = new();
        repo.Write(".gitignore", "bin/\nobj/\n");
        repo.Write("Shop/Shop.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
              <ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup>
            </Project>
            """);
        repo.Write("Shop/Program.cs", """
            using Microsoft.AspNetCore.Builder;

            var app = WebApplication.CreateBuilder(args).Build();
            var api = app.MapGroup("/api");
            api.MapGet("/ping", () => System.IO.File.ReadAllText("ping.txt"));
            app.Run();
            """);
        repo.Write("Shop/Orders.cs", """
            using Microsoft.AspNetCore.Mvc;

            namespace Shop
            {
                /// <summary>Takes <see cref="OrderService"/> requests.</summary>
                [ApiController]
                [Route("api/[controller]")]
                public class OrdersController : ControllerBase
                {
                    private readonly IOrderService _service;

                    public OrdersController(IOrderService service) => _service = service;

                    [HttpPost("{id}")]
                    public void Create(int id) => _service.Save(id);
                }

                public interface IOrderService { void Save(int id); }

                public class OrderService : IOrderService
                {
                    /// <summary>Stores the order, then tells the warehouse.</summary>
                    public void Save(int id)
                    {
                        System.IO.File.WriteAllText("order.txt", id.ToString());
                        new System.Net.Http.HttpClient().PostAsync("http://warehouse", null);
                    }
                }

                public class Sweeper : Microsoft.Extensions.Hosting.BackgroundService
                {
                    protected override System.Threading.Tasks.Task ExecuteAsync(System.Threading.CancellationToken token)
                    {
                        new OrderService().Save(0);
                        return System.Threading.Tasks.Task.CompletedTask;
                    }
                }
            }
            """);

        // A test double must not make the interface look as if it had two implementations.
        repo.Write("Shop.Tests/Shop.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Shop/Shop.csproj" /></ItemGroup>
            </Project>
            """);
        repo.Write("Shop.Tests/Fakes.cs", """
            namespace Shop.Tests
            {
                public class FakeOrders : Shop.IOrderService { public void Save(int id) { } }
            }
            """);
        repo.Add();

        (int exitCode, string output) = EmitTests.RunTool(
            repo.Root, "facts", "--map-out", ".codegraph/map.json");

        Assert.True(exitCode == 0, output);
        FactsDocument facts = Facts.Deserialize(File.ReadAllText(repo.PathOf(".codegraph/facts.json")));
        Assert.True(facts.CompilationErrors == 0, string.Join(Environment.NewLine, facts.CompilationErrorSamples));
        FactsType controller = Assert.Single(facts.Types, type => type.Id == "T:Shop.OrdersController");
        Assert.Equal("controller", controller.Role);
        Assert.Equal("Takes OrderService requests.", controller.Summary);

        FactsMethod create = Method(facts, "OrdersController.Create");
        Assert.Equal("http", create.Entry);
        Assert.Equal("POST /api/Orders/{id}", create.Route);
        FactsStep save = Assert.Single(create.Steps);
        Assert.Equal("OrderService.Save", save.Label);

        FactsMethod service = Assert.Single(facts.Methods, method => method.Id == save.Method);
        Assert.Equal("Stores the order, then tells the warehouse.", service.Summary);
        Assert.Equal(
            new[] { "file File.WriteAllText", "http HttpClient.PostAsync" },
            service.Steps.Select(step => step.External + " " + step.Label));

        FactsMethod sweeper = Method(facts, "Sweeper.ExecuteAsync");
        Assert.Equal("background", sweeper.Entry);
        Assert.Contains(sweeper.Steps, step => step.Method == service.Id);

        FactsMethod ping = Method(facts, "GET /api/ping");
        Assert.Equal("http", ping.Entry);
        Assert.Equal("File.ReadAllText", Assert.Single(ping.Steps).Label);

        FactsMethod startup = Method(facts, "Shop startup");
        Assert.Equal("main", startup.Entry);
        Assert.DoesNotContain(startup.Steps, step => step.External == "file");
        Assert.DoesNotContain(facts.Methods, method => method.Project.StartsWith("Shop.Tests", StringComparison.Ordinal));

        // The map came from the same load, and the cache keeps itself out of git.
        Assert.Contains("T:Shop.OrderService", File.ReadAllText(repo.PathOf(".codegraph/map.json")));
        Assert.DoesNotContain("??", repo.Git("status", "--porcelain"));

        (int refused, string message) = EmitTests.RunTool(repo.Root, "facts", "--map-out", "docs/impl-map.json");
        Assert.Equal(2, refused);
        Assert.Contains("--map-out must be under .codegraph/", message);
    }

    private static FactsMethod Method(FactsDocument facts, string name)
    {
        return Assert.Single(facts.Methods, method => method.Name == name);
    }
}

namespace DigitalJeeves.ArchieGraph.Docs.Tests;

/// <summary>A small scan built in memory: a web shop with a controller, a service and a sweeper.</summary>
internal static class ShopScan
{
    public const string Web = "Shop/Shop.csproj";
    public const string Core = "Shop.Core/Shop.Core.csproj";
    public const string Tests = "Shop.Tests/Shop.Tests.csproj";

    public const string Create = "M:Shop.OrdersController.Create(System.Int32)";
    public const string Save = "M:Shop.Core.OrderService.Save(System.Int32)";
    public const string Check = "M:Shop.Core.OrderService.Check(System.Int32)";
    public const string Sweep = "M:Shop.Sweeper.ExecuteAsync(System.Threading.CancellationToken)";

    public static RepositorySnapshot Build(string orderSummary = "A customer's request for goods.")
    {
        ImplMapDocument map = new();
        Add(map, "T:Shop.OrdersController", "Shop/OrdersController.cs");
        Add(map, "T:Shop.Sweeper", "Shop/Sweeper.cs");
        Add(map, "T:Shop.Core.OrderService", "Shop.Core/OrderService.cs");
        Add(map, "T:Shop.Core.IOrderService", "Shop.Core/IOrderService.cs");
        Add(map, "T:Shop.Core.Order", "Shop.Core/Order.cs");
        Add(map, "T:Shop.Tests.OrderServiceTests", "Shop.Tests/OrderServiceTests.cs");
        Edge(map, "T:Shop.OrdersController", "references", "T:Shop.Core.IOrderService");
        Edge(map, "T:Shop.Core.OrderService", "implements", "T:Shop.Core.IOrderService");
        Edge(map, "T:Shop.Core.OrderService", "references", "T:Shop.Core.Order");
        Edge(map, "T:Shop.Sweeper", "references", "T:Shop.Core.OrderService");
        Edge(map, "T:Shop.Tests.OrderServiceTests", "references", "T:Shop.Core.OrderService");
        map.Tests.Add(new ImplMapTest
        {
            Test = "Shop.Tests.OrderServiceTests.An_order_with_no_lines_is_refused",
            File = "Shop.Tests/OrderServiceTests.cs",
            Exercises = ["T:Shop.Core.OrderService"],
        });
        map.Tests.Add(new ImplMapTest
        {
            Test = "Shop.Tests.OrderServiceTests.Save_Works",
            File = "Shop.Tests/OrderServiceTests.cs",
            Exercises = ["T:Shop.Core.OrderService"],
        });

        FactsDocument facts = new()
        {
            Tool = "codegraph/test",
            Types =
            [
                Type("T:Shop.OrdersController", "Shop", "OrdersController", Web, "class", "controller"),
                Type("T:Shop.Sweeper", "Shop", "Sweeper", Web, "class", "background"),
                Type("T:Shop.Core.OrderService", "Shop.Core", "OrderService", Core, "class", null,
                    members: ["Save(int) : void", "Find(List<int>) : (int, string)"]),
                Type("T:Shop.Core.IOrderService", "Shop.Core", "IOrderService", Core, "interface", null),
                Type("T:Shop.Core.Order", "Shop.Core", "Order", Core, "record", null, orderSummary),
                Type("T:Shop.Tests.OrderServiceTests", "Shop.Tests", "OrderServiceTests", Tests, "class", null),
            ],
            Methods =
            [
                Method(Create, "T:Shop.OrdersController", Web, "OrdersController.Create", "http", "POST /api/orders",
                    new FactsStep { Method = Save, Label = "OrderService.Save" }),
                Method(Save, "T:Shop.Core.OrderService", Core, "OrderService.Save", null, null,
                    new FactsStep { Method = Check, Label = "OrderService.Check" },
                    new FactsStep { External = "database", Label = "ShopContext.SaveChangesAsync" },
                    new FactsStep { External = "http", Label = "HttpClient.PostAsync" }),
                Method(Check, "T:Shop.Core.OrderService", Core, "OrderService.Check", null, null,
                    new FactsStep { External = "database", Label = "ShopContext.FindAsync" }),
                Method(Sweep, "T:Shop.Sweeper", Web, "Sweeper.ExecuteAsync", "background", null,
                    new FactsStep { Method = Save, Label = "OrderService.Save" }),
            ],
        };

        List<ProjectInfo> projects =
        [
            new(Web, "Shop", false, ["net10.0"], "web application", [], [Core], []),
            new(Core, "Shop.Core", false, ["net10.0"], "library",
                [new PackageUse("Microsoft.EntityFrameworkCore.SqlServer", "10.0.0")], [], []),
            new(Tests, "Shop.Tests", true, ["net10.0"], "library", [new PackageUse("xunit", "2.9.3")], [Core], []),
        ];

        return new RepositorySnapshot("C:/shop", "Shop", "abc1234", map, facts, projects, 0);
    }

    private static void Add(ImplMapDocument map, string id, string file)
    {
        map.Nodes.Add(new ImplMapNode { Id = id, Kind = "type", File = file, Line = 3, Visibility = "public" });
    }

    private static void Edge(ImplMapDocument map, string from, string kind, string to)
    {
        map.Edges.Add(new ImplMapEdge { From = from, Kind = kind, To = to });
    }

    private static FactsType Type(
        string id, string space, string name, string project, string kind, string? role,
        string? summary = null, List<string>? members = null)
    {
        return new FactsType
        {
            Id = id, Namespace = space, Name = name, Project = project, Kind = kind, Role = role,
            Summary = summary, Members = members ?? [],
        };
    }

    private static FactsMethod Method(
        string id, string type, string project, string name, string? entry, string? route, params FactsStep[] steps)
    {
        return new FactsMethod
        {
            Id = id, Type = type, Project = project, Name = name, Entry = entry, Route = route,
            File = project.Split('/')[0] + "/" + name.Split('.')[0] + ".cs", Line = 10, Public = true,
            Steps = steps.ToList(),
        };
    }
}

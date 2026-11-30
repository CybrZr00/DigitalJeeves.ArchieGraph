namespace DigitalJeeves.ArchieGraph.Docs.Tests;

public sealed class DiagramTests
{
    private static CodeModel Model => CodeModel.Build(ShopScan.Build());

    [Fact]
    public void Escape_TurnsEveryCharacterMermaidReadsAsSyntaxIntoACode()
    {
        Assert.Equal(
            "a #quot;List#lt;T#gt;#quot;#59; #35;1 #124; #123;x#125;",
            Mermaid.Escape("a \"List<T>\"; #1 | {x}"));
        Assert.Equal("one two", Mermaid.Escape("one\ntwo"));
    }

    [Fact]
    public void Flow_FoldsCallsATypeMakesToItselfIntoTheCaller()
    {
        Flow flow = Flows.Build(Model, ShopScan.Create)!;

        // Check is OrderService calling itself: its database read appears, the self call does not.
        Assert.Equal(
            new[] { "POST /api/orders", "Save", "ShopContext.FindAsync", "ShopContext.SaveChangesAsync", "HttpClient.PostAsync" },
            flow.Messages.Select(message => message.Label));
        Assert.Equal(
            new[] { "Client", "OrdersController", "OrderService", "Database", "HTTP service" },
            flow.Participants.Select(participant => participant.Label));
        Assert.Equal(2, flow.Externals);
    }

    [Fact]
    public void DataFlow_DrawsAReadFromTheStoreAndAWriteTowardsIt()
    {
        Flow flow = Flows.Build(Model, ShopScan.Create)!;

        string source = Flows.DataFlow(flow, new Dictionary<string, string> { [ShopScan.Core] = "Shop.Core" }).Source;

        // d0 client, d1 controller, d2 service, d3 database.
        Assert.Contains("d3 -.->|\"3<br/>FindAsync\"| d2", source);
        Assert.Contains("d2 -->|\"4<br/>SaveChangesAsync\"| d3", source);
        Assert.Contains("d3[(\"Database\")]", source);
        Assert.Contains("subgraph g1[\"Shop.Core\"]", source);
    }

    [Fact]
    public void Describe_PutsEachStepInASentence()
    {
        IReadOnlyList<string> steps = Flows.Describe(Flows.Build(Model, ShopScan.Create)!);

        Assert.Equal("The client calls POST /api/orders on OrdersController.", steps[0]);
        Assert.Equal("OrdersController calls OrderService.Save.", steps[1]);
        Assert.Equal("OrderService reads from the database (ShopContext.FindAsync).", steps[2]);
        Assert.Equal("OrderService writes to the database (ShopContext.SaveChangesAsync).", steps[3]);
    }

    [Fact]
    public void Sequence_SplitsALongFlowIntoPartsThatKeepCounting()
    {
        List<FlowParticipant> participants = [new("actor", "Client"), new("a", "A"), new("b", "B")];
        List<FlowMessage> messages = Enumerable.Range(1, 45).Select(number => new FlowMessage("a", "b", "Step" + number)).ToList();
        Flow flow = new("id", "title", null, participants, messages, Truncated: true);

        IReadOnlyList<DiagramSource> parts = Flows.Sequence(flow, messagesPerPart: 20);

        Assert.Equal(3, parts.Count);
        Assert.Contains("autonumber 21", parts[1].Source);
        Assert.Contains("Part 3 of 3. The flow continues beyond what is drawn.", parts[2].Caption);
        Assert.DoesNotContain("Client", parts[0].Source);
    }

    [Fact]
    public void Sequence_StartsANewPartBeforeThereAreTooManyParticipants()
    {
        List<FlowParticipant> participants = Enumerable.Range(0, 12).Select(number => new FlowParticipant("p" + number, "P" + number)).ToList();
        List<FlowMessage> messages = Enumerable.Range(1, 11).Select(number => new FlowMessage("p0", "p" + number, "Go")).ToList();

        IReadOnlyList<DiagramSource> parts = Flows.Sequence(new Flow("id", "t", null, participants, messages, false), participantsPerPart: 5);

        Assert.All(parts, part => Assert.True(part.Source.Split("participant ").Length - 1 <= 5, part.Source));
        Assert.Equal(11, parts.Sum(part => part.Source.Split("->>").Length - 1));
    }

    [Fact]
    public void Flow_StopsOnRecursion()
    {
        RepositorySnapshot scan = ShopScan.Build();
        scan.Facts.Methods.Single(method => method.Id == ShopScan.Save).Steps.Add(
            new FactsStep { Method = ShopScan.Create, Label = "OrdersController.Create" });

        Flow flow = Flows.Build(CodeModel.Build(scan), ShopScan.Create)!;

        Assert.True(flow.Messages.Count < 20);
    }

    [Fact]
    public void Suggest_PrefersEntryPointsThatReachFurthestFromDifferentTypes()
    {
        IReadOnlyList<Flow> flows = Flows.Suggest(Model, 4);

        Assert.Equal(new[] { ShopScan.Create, ShopScan.Sweep }.Order(), flows.Select(flow => flow.EntryId).Order());
    }

    [Fact]
    public void DataFlow_LeavesOutCallsThatNeverLeaveTheCode()
    {
        RepositorySnapshot scan = ShopScan.Build();
        scan.Facts.Methods.Single(method => method.Id == ShopScan.Create).Steps.Add(
            new FactsStep { Method = ShopScan.Sweep, Label = "Sweeper.Tidy" });
        scan.Facts.Methods.Single(method => method.Id == ShopScan.Sweep).Steps.Clear();

        Flow flow = Flows.Build(CodeModel.Build(scan), ShopScan.Create)!;
        DiagramSource diagram = Flows.DataFlow(flow, new Dictionary<string, string>());

        Assert.Contains(flow.Participants, participant => participant.Label == "Sweeper");
        Assert.DoesNotContain("Sweeper", diagram.Source);
        Assert.Contains("Calls that never leave the code are not drawn.", diagram.Caption);
    }

    [Fact]
    public void Suggest_DrawsStartupOnlyWhenThereIsNothingElse()
    {
        RepositorySnapshot scan = ShopScan.Build();
        FactsMethod sweep = scan.Facts.Methods.Single(method => method.Id == ShopScan.Sweep);
        sweep.Entry = "main";

        Assert.Equal(ShopScan.Create, Assert.Single(Flows.Suggest(CodeModel.Build(scan), 4)).EntryId);

        scan.Facts.Methods.Single(method => method.Id == ShopScan.Create).Entry = null;
        Assert.Equal(ShopScan.Sweep, Assert.Single(Flows.Suggest(CodeModel.Build(scan), 4)).EntryId);
    }

    [Fact]
    public void ProjectOverview_GroupsFamiliesWhenThereAreTooManyProjects()
    {
        RepositorySnapshot scan = ShopScan.Build();
        List<ProjectInfo> many = scan.Projects.ToList();
        many.AddRange(Enumerable.Range(0, 30).Select(number => new ProjectInfo(
            "Tool" + number % 15 + ".Part" + number + "/p.csproj", "Tool" + number % 15 + ".Part" + number,
            false, ["net10.0"], "library", [], [], [])));
        CodeModel model = CodeModel.Build(scan with { Projects = many });

        string source = Mermaid.ProjectOverview(model).Source;

        Assert.Contains("Shop<br/><small>2 projects</small>", source);
        Assert.Contains("Other projects", source);
        Assert.True(source.Split("<small>").Length - 1 <= 12, source);

        DiagramSource shop = Mermaid.Dependencies(model, ShopScan.Web)!;
        Assert.Contains("Shop.Core", shop.Source);
        Assert.DoesNotContain("Tool0", shop.Source);
        Assert.Null(Mermaid.Dependencies(model, ShopScan.Core));
    }

    [Fact]
    public void Numbers_AreWrittenAsRanges()
    {
        RepositorySnapshot scan = ShopScan.Build();
        FactsMethod check = scan.Facts.Methods.Single(method => method.Id == ShopScan.Check);
        check.Steps.Add(new FactsStep { External = "database", Label = "ShopContext.CountAsync" });
        check.Steps.Add(new FactsStep { External = "database", Label = "ShopContext.AnyAsync" });

        string source = Flows.DataFlow(Flows.Build(CodeModel.Build(scan), ShopScan.Create)!, new Dictionary<string, string>()).Source;

        Assert.Contains("\"3-5<br/>FindAsync, CountAsync +1\"", source);
    }

    [Fact]
    public void ProjectOverview_ShowsDependenciesAndWhatLiesOutsideWithoutTestProjects()
    {
        string source = Mermaid.ProjectOverview(Model).Source;

        Assert.Contains("p0 -->|\"2\"| p1", source);
        Assert.Contains("x_database", source);
        Assert.DoesNotContain("Shop.Tests", source);
        Assert.Contains("Shop.Tests", Mermaid.ProjectOverview(Model, includeTests: true).Source);
    }

    [Fact]
    public void Classes_ShowsBaseTypesFirstAndWritesGenericsTheClassDiagramWay()
    {
        string source = Mermaid.Classes(Model, "T:Shop.Core.OrderService")!.Source;

        Assert.Contains("c0 ..|> c1", source);
        Assert.Contains("<<interface>> c1", source);
        Assert.Contains("c0 : +Find(List~int~) tuple", source);
        Assert.DoesNotContain("OrderServiceTests", source);
    }

    [Fact]
    public void Neighbourhood_OfAnUnknownTypeIsNothing()
    {
        Assert.Null(Mermaid.Neighbourhood(Model, "T:Shop.Missing"));
        Assert.Contains(":::focus", Mermaid.Neighbourhood(Model, "T:Shop.Core.Order")!.Source);
    }

    [Fact]
    public void Cycles_FindsEveryLoopAndNothingElse()
    {
        IReadOnlyList<IReadOnlyList<string>> cycles = Analysis.Cycles(
        [
            new("a", "b", 1), new("b", "c", 1), new("c", "a", 1),
            new("c", "d", 1), new("d", "e", 1), new("e", "d", 1),
            new("e", "f", 1),
        ]);

        Assert.Equal(new[] { "a,b,c", "d,e" }, cycles.Select(cycle => string.Join(',', cycle)));
    }

    [Fact]
    public void Cycles_HandlesAChainFarLongerThanTheCallStack()
    {
        List<GroupEdge> chain = Enumerable.Range(0, 100_000).Select(i => new GroupEdge("n" + i, "n" + (i + 1), 1)).ToList();
        chain.Add(new GroupEdge("n100000", "n0", 1));

        Assert.Equal(100_001, Assert.Single(Analysis.Cycles(chain)).Count);
    }

    [Fact]
    public void BundledMermaid_CanBePlacedInsideAScriptElement()
    {
        string script = HtmlExporter.MermaidScript();

        // Either of these would end or re-open the element part-way through the library.
        Assert.DoesNotContain("</script", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", script, StringComparison.OrdinalIgnoreCase);
    }
}

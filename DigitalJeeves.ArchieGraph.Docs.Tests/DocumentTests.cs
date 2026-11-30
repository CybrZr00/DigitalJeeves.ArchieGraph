namespace DigitalJeeves.ArchieGraph.Docs.Tests;

public sealed class DocumentTests
{
    private static DocumentDraft Compose(DocProject? project = null, RepositorySnapshot? scan = null)
    {
        return Composer.Compose(scan ?? ShopScan.Build(), project ?? new DocProject());
    }

    private static Section Section(DocumentDraft document, string id) => document.Sections.Single(section => section.Id == id);

    [Fact]
    public void Compose_GivesTheSameDocumentForTheSameScan()
    {
        Assert.Equal(MarkdownExporter.Render(Compose()), MarkdownExporter.Render(Compose()));
        Assert.Equal(HtmlExporter.Render(Compose()), HtmlExporter.Render(Compose()));
    }

    [Fact]
    public void Compose_StartsEverySectionAnAuthorStrugglesWith()
    {
        DocumentDraft document = Compose();

        Assert.Equal(
            new[]
            {
                "purpose", "overview", "requirements", "assumptions", "architecture", "entrypoints",
                "flows", "data", "types", "testing", "health", "glossary",
            },
            document.Sections.Select(section => section.Id));
        Assert.Contains("web application", ((Paragraph)Section(document, "purpose").Blocks[0]).Text);
        Assert.Contains("answers 1 HTTP route and runs 1 background task", ((Paragraph)Section(document, "purpose").Blocks[0]).Text);
    }

    [Fact]
    public void Requirements_ComeFromRoutesBackgroundTasksAndTestsNamedAsSentences()
    {
        IReadOnlyList<DraftItem> items = Section(Compose(), "requirements").Items;

        Assert.Contains(items, item => item.Text == "The system shall let a caller create orders.");
        Assert.Contains(items, item => item.Text == "The system shall run sweeper in the background.");
        Assert.Contains(items, item => item.Text == "An order with no lines is refused.");
        Assert.DoesNotContain(items, item => item.Evidence.Contains("Save_Works"));
        Assert.All(items, item => Assert.Equal(DraftStatus.Suggested, item.Status));
    }

    [Theory]
    [InlineData("OrdersController.BarcodesByStockId", "GET /api/barcodes", "The system shall return barcodes by stock id.")]
    [InlineData("OrdersController.BarcodeBatch", "POST /api/barcodes", "The system shall accept barcode batch.")]
    [InlineData("ContactController.GetAll", "GET /api/contact", "The system shall let a caller get all contacts.")]
    [InlineData("ContactController.SyncCustomersAsync", "GET /api/contact/sync", "The system shall let a caller sync customers.")]
    public void Requirements_ReadAsSentencesWithoutDocumentationComments(string name, string route, string text)
    {
        RepositorySnapshot scan = ShopScan.Build();
        FactsMethod method = scan.Facts.Methods.Single(candidate => candidate.Id == ShopScan.Create);
        method.Name = name;
        method.Route = route;

        Assert.Contains(Section(Compose(scan: scan), "requirements").Items, item => item.Text == text);
    }

    [Fact]
    public void Assumptions_SayWhatTheyWereInferredFrom()
    {
        IReadOnlyList<DraftItem> items = Section(Compose(), "assumptions").Items;

        DraftItem database = Assert.Single(items, item => item.Id == "asm:sqlserver");
        Assert.Equal("Shop.Core", database.Evidence);
        Assert.Contains(items, item => item.Id == "asm:http" && item.Evidence == "OrderService");
        Assert.DoesNotContain(items, item => item.Id == "asm:windows");
    }

    [Theory]
    [InlineData("Shop.Tests.X.An_order_with_no_lines_is_refused", "An order with no lines is refused.")]
    [InlineData("Shop.Tests.X.Emit_OnAnEmptyRepository_RefusesToWrite", "Emit, on an empty repository, refuses to write.")]
    [InlineData("Shop.Tests.X.Contact_GetMe_ByEmail_Propagates", "Contact, get me, by email, propagates.")]
    [InlineData("Shop.Tests.X.Save_Works", null)]
    [InlineData("Shop.Tests.X.TestSave", null)]
    public void Sentence_RewritesOnlyNamesThatSaySomething(string name, string? sentence)
    {
        Assert.Equal(sentence, Drafts.Sentence(name));
    }

    [Theory]
    [InlineData("Saves the order. Then it logs.", "Saves the order.")]
    [InlineData("Watches the queue for new work so nothing waits: it polls every minute and also wakes early when told to.", "Watches the queue for new work so nothing waits.")]
    [InlineData("one two three four five six seven eight nine ten eleven twelve thirteen", "one two three four five six seven eight ...")]
    public void Gist_KeepsADraftedStatementShort(string summary, string gist)
    {
        Assert.Equal(gist, Drafts.Gist(summary, summary.StartsWith("one", StringComparison.Ordinal) ? 40 : 60));
    }

    [Theory]
    [InlineData("GetOrderByID", "get order by ID")]
    [InlineData("HTTPClientFactory", "HTTP client factory")]
    [InlineData("order_lines2", "order lines 2")]
    public void Words_SplitsIdentifiers(string identifier, string words)
    {
        Assert.Equal(words, Drafts.Words(identifier));
    }

    [Fact]
    public void Decisions_SurviveANewScan()
    {
        DocumentDraft first = Compose();
        DraftItem refused = Section(first, "requirements").Items.Single(item => item.Text.StartsWith("An order", StringComparison.Ordinal));
        DraftItem background = Section(first, "requirements").Items.Single(item => item.Id.StartsWith("req:background:", StringComparison.Ordinal));
        DocProject project = new();
        project.Items[refused.Id] = new ItemChoice { Status = DraftStatus.Confirmed, Text = "Empty orders are refused." };
        project.Items[background.Id] = new ItemChoice { Status = DraftStatus.Rejected };
        project.Section("purpose").Answers["users"] = "Warehouse staff.";
        project.Section("glossary").Included = false;
        project.OwnItems.Add(new OwnItem { Section = "requirements", Id = "own:1", Text = "Pages load within two seconds." });

        // A later scan, reloaded from what was saved.
        DocumentDraft again = Compose(DocProject.Parse(project.Serialize()), ShopScan.Build("Changed."));

        Section requirements = Section(again, "requirements");
        Assert.Contains(requirements.Items, item => item.Text == "Empty orders are refused." && item.Status == DraftStatus.Confirmed);
        Assert.Contains(requirements.Items, item => item.Id == "own:1" && item.Authored);
        string page = HtmlExporter.Render(again, new HtmlOptions { MermaidUrl = "mermaid.min.js" });
        Assert.Contains("Empty orders are refused.", page);
        Assert.Contains("Warehouse staff.", page);
        Assert.DoesNotContain("run sweeper in the background", page);
        Assert.DoesNotContain("<section id=\"glossary\">", page);
    }

    [Fact]
    public void Export_CanLeaveOutUnreviewedSuggestionsAndOpenQuestions()
    {
        DocProject project = new() { IncludeSuggestions = false, IncludeOpenQuestions = false };

        string page = HtmlExporter.Render(Compose(project), new HtmlOptions { MermaidUrl = "mermaid.min.js" });

        Assert.DoesNotContain("An order with no lines is refused.", page);
        Assert.DoesNotContain("Still to write", page);
        Assert.Contains("Still to write", HtmlExporter.Render(Compose(project), new HtmlOptions { Preview = true }));
    }

    [Fact]
    public void Html_EscapesTextFromTheRepositoryAndTheAuthor()
    {
        DocProject project = new() { Title = "<b>Title</b>" };
        project.Section("purpose").Notes = "<img src=x onerror=alert(1)>";

        string page = HtmlExporter.Render(
            Compose(project, ShopScan.Build("<script>alert('x')</script>")),
            new HtmlOptions { MermaidUrl = "mermaid.min.js" });

        Assert.DoesNotContain("<script>alert", page);
        Assert.DoesNotContain("<img src=x", page);
        Assert.DoesNotContain("<b>Title</b>", page);
        Assert.Contains("&lt;script&gt;alert", page);
    }

    [Fact]
    public void Html_SentToSomeoneElse_FetchesNothing()
    {
        string standalone = HtmlExporter.Render(Compose());
        string markup = standalone.Replace(HtmlExporter.MermaidScript(), "", StringComparison.Ordinal);

        Assert.True(standalone.Length > 1_000_000, "the library should be inside the page");
        Assert.DoesNotContain(" src=", markup);
        Assert.DoesNotContain("href=\"http", markup);
        Assert.DoesNotContain("url(", markup);
        Assert.DoesNotContain("@import", markup);
    }

    [Fact]
    public void Licence_TravelsWithEveryCopyOfTheLibrary()
    {
        string licence = HtmlExporter.MermaidLicence().ReplaceLineEndings("\n").Trim();
        Assert.Contains("Permission is hereby granted", licence);

        // A page that carries the library carries its licence.
        Assert.Contains(licence, HtmlExporter.Render(Compose()));

        // So does an application built on this library: the file is copied beside it.
        string beside = Path.Combine(AppContext.BaseDirectory, "licences", "mermaid-LICENSE.txt");
        Assert.Equal(licence, File.ReadAllText(beside).ReplaceLineEndings("\n").Trim());
    }

    [Fact]
    public void Html_WithEveryDiagramDrawn_CarriesNoLibrary()
    {
        DocumentDraft document = Compose();
        Dictionary<string, string> drawn = document.Sections.SelectMany(section => section.Blocks)
            .OfType<DiagramBlock>()
            .ToDictionary(diagram => diagram.Id, diagram => "<svg id=\"" + diagram.Id + "\"></svg>");

        string page = HtmlExporter.Render(document, new HtmlOptions { Drawn = drawn });

        Assert.NotEmpty(drawn);
        Assert.True(page.Length < 200_000, page.Length.ToString());
        Assert.All(drawn.Values, svg => Assert.Contains(svg, page));
        Assert.DoesNotContain("<pre class=\"diagram\">", page);
    }

    [Fact]
    public void DiagramIds_AreUnique()
    {
        List<string> ids = Compose().Sections.SelectMany(section => section.Blocks).OfType<DiagramBlock>()
            .Select(diagram => diagram.Id).ToList();

        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Contains(ids, id => id.EndsWith("-data", StringComparison.Ordinal));
        Assert.Contains(ids, id => id.EndsWith("-sequence-1", StringComparison.Ordinal));
    }

    [Fact]
    public void Markdown_EscapesRepositoryTextButKeepsTheAuthorsMarkdown()
    {
        DocProject project = new();
        project.Section("purpose").Notes = "Read **this** first.";

        string text = MarkdownExporter.Render(Compose(project, ShopScan.Build("Uses *stars* and <tags> | pipes")));

        Assert.Contains("Read **this** first.", text);
        Assert.Contains("\\*stars\\* and &lt;tags&gt; \\| pipes", text);
        Assert.Contains("```mermaid\nflowchart LR", text);
        Assert.Contains("- [ ] What is deliberately outside its scope?", text);
    }

    [Fact]
    public void ExcludedProjects_AreLeftOutEverywhere()
    {
        DocProject project = new() { ExcludedProjects = [ShopScan.Web] };

        string text = MarkdownExporter.Render(Compose(project));

        Assert.DoesNotContain("OrdersController", text);
        Assert.DoesNotContain("Sweeper", text);
        Assert.Contains("OrderService", text);
    }

    [Fact]
    public void BrokenChoicesFile_IsReportedRatherThanReplaced()
    {
        InvalidDataException exception = Assert.Throws<InvalidDataException>(() => DocProject.Parse("{ not json"));

        Assert.Contains("nothing was changed", exception.Message);
    }
}

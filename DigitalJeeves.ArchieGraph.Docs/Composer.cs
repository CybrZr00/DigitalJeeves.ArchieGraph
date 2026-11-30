namespace DigitalJeeves.ArchieGraph.Docs;

/// <summary>
/// Builds the draft from a scan and the author's choices. The result depends on nothing else, so the
/// same inputs give the same document.
/// </summary>
public static class Composer
{
    private const int AutomaticFlows = 6;

    /// <summary>Composes the whole document, including sections the author has switched off.</summary>
    public static DocumentDraft Compose(RepositorySnapshot snapshot, DocProject project)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(project);
        CodeModel model = CodeModel.Build(snapshot, project.ExcludedProjects);

        List<Section> sections =
        [
            Make(project, "purpose", "Purpose and scope", Purpose(model),
                [
                    ("users", "Who uses this system, and what problem does it solve for them?"),
                    ("scope", "What is deliberately outside its scope?"),
                    ("reader", "Who is this document for, and what should they be able to do after reading it?"),
                ]),
            Make(project, "overview", "What is in the code", Overview(model, project.IncludeTestProjects),
                [("context", "How did the system come to be, and what is changing now?")]),
            Make(project, "requirements", "Requirements",
                [new Paragraph("Statements marked as drafts were inferred from routes, background services and test names.")],
                [
                    ("quality", "What must be true about speed, availability, security and how long data is kept?"),
                    ("missing", "What must the system do that the code does not show yet?"),
                ],
                Drafts.Requirements(model)),
            Make(project, "assumptions", "Assumptions and constraints", [],
                [("external", "What else must be true for this to work: accounts, network access, data quality, licences?")],
                Drafts.Assumptions(model)),
            Make(project, "architecture", "Architecture", Architecture(model, project.IncludeTestProjects),
                [("why", "Why is it divided this way? Name one decision a newcomer might question.")]),
            Make(project, "entrypoints", "Ways in", EntryPointBlocks(model),
                [("callers", "Who or what calls these, and how are they authenticated?")]),
            Make(project, "flows", "How data flows", FlowBlocks(model, project),
                [
                    ("critical", "Which of these flows does the business depend on most?"),
                    ("failure", "What happens when a step in that flow fails?"),
                ]),
            Make(project, "data", "Data and outside systems", DataBlocks(model),
                [("owners", "Who owns each outside system, and what happens when it is unavailable?")]),
            Make(project, "types", "Key types", KeyTypes(model, project), []),
            Make(project, "testing", "Testing", Testing(model),
                [
                    ("manual", "What is tested by hand, and when?"),
                    ("risk", "Which untested area worries you most?"),
                ]),
            Make(project, "health", "Risks and code health", Health(model),
                [("action", "Which of these findings will you act on, and which do you accept?")]),
            Make(project, "glossary", "Glossary",
                [new Paragraph("Terms taken from the names of the main types. Define the ones a reader needs.")],
                [],
                Drafts.Glossary(model)),
        ];

        List<string> basis =
        [
            snapshot.Name + (snapshot.Commit.Length > 0 ? " at commit " + snapshot.Commit : ""),
            Count(model.Projects.Count, "project") + ", " + Count(model.Types.Count, "type") + ", "
                + Count(model.Methods.Count, "method"),
            "Scanned with " + snapshot.Facts.Tool,
        ];
        if (snapshot.ChangedFiles > 0)
        {
            basis.Add(Count(snapshot.ChangedFiles, "file") + " changed since the scan");
        }

        return new DocumentDraft(
            string.IsNullOrWhiteSpace(project.Title) ? snapshot.Name + ": development document" : project.Title,
            project.Author ?? "",
            basis,
            sections,
            project.IncludeSuggestions,
            project.IncludeOpenQuestions);
    }

    private static Section Make(
        DocProject project,
        string id,
        string title,
        IReadOnlyList<Block> blocks,
        (string Id, string Question)[] prompts,
        IReadOnlyList<Suggestion>? suggestions = null)
    {
        SectionChoice? choice = project.Sections.GetValueOrDefault(id);
        List<DraftItem> items = (suggestions ?? [])
            .Select(suggestion =>
            {
                ItemChoice? decided = project.Items.GetValueOrDefault(suggestion.Id);
                bool reworded = !string.IsNullOrWhiteSpace(decided?.Text);
                return new DraftItem(
                    suggestion.Id,
                    reworded ? decided!.Text! : suggestion.Text,
                    suggestion.Evidence,
                    decided?.Status ?? DraftStatus.Suggested,
                    reworded);
            })
            .ToList();
        items.AddRange(project.OwnItems
            .Where(own => own.Section == id)
            .Select(own => new DraftItem(own.Id, own.Text, "Added by the author", DraftStatus.Confirmed, true)));

        return new Section(
            id,
            title,
            choice?.Included ?? true,
            choice?.Notes ?? "",
            prompts.Select(prompt => new Prompt(
                prompt.Id,
                prompt.Question,
                choice?.Answers.GetValueOrDefault(prompt.Id) ?? "")).ToList(),
            items,
            blocks);
    }

    private static List<Block> Purpose(CodeModel model)
    {
        List<ProjectInfo> source = model.Projects.Where(project => !project.IsTest).ToList();
        IReadOnlyList<FactsMethod> entries = Analysis.EntryPoints(model);
        List<string> parts = new();

        string applications = string.Join(", ", source
            .Where(project => project.Kind != "library")
            .GroupBy(project => project.Kind)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => Count(group.Count(), group.Key)));
        List<string> frameworks = Drafts.Frameworks(source);
        parts.Add(model.Snapshot.Name + " is made of "
            + (applications.Length > 0 ? applications : "libraries only")
            + (frameworks.Count > 0 ? ", targeting " + string.Join(", ", frameworks.Take(4)) : "") + ".");

        int routes = entries.Count(method => method.Entry == "http");
        int background = entries.Count(method => method.Entry == "background");
        int pages = entries.Count(method => method.Entry == "page");
        List<string> offers = new();
        if (routes > 0)
        {
            offers.Add("answers " + Count(routes, "HTTP route"));
        }

        if (pages > 0)
        {
            offers.Add("handles " + Count(pages, "page action"));
        }

        if (background > 0)
        {
            offers.Add("runs " + Count(background, "background task"));
        }

        if (offers.Count > 0)
        {
            parts.Add("It " + Join(offers) + ".");
        }

        List<string> reaches = model.Methods.SelectMany(method => method.Steps)
            .Where(step => step.External != null)
            .Select(step => step.External!)
            .Distinct()
            .OrderBy(kind => kind, StringComparer.Ordinal)
            .Select(kind => Boundaries.Names.GetValueOrDefault(kind, kind).ToLowerInvariant()
                .Replace("http", "HTTP", StringComparison.Ordinal))
            .ToList();
        if (reaches.Count > 0)
        {
            parts.Add("Outside its own code it uses: " + Join(reaches) + ".");
        }

        return [new Paragraph(string.Join(' ', parts))];
    }

    private static List<Block> Overview(CodeModel model, bool includeTests)
    {
        List<IReadOnlyList<string>> rows = model.Projects
            .Where(project => includeTests || !project.IsTest)
            .Select(project => (IReadOnlyList<string>)new[]
            {
                project.Name,
                project.IsTest ? "tests" : project.Kind,
                string.Join(", ", project.Frameworks),
                model.Types.Count(type => type.Project == project.Path).ToString(),
                string.Join(", ", project.Packages
                    .Where(package => !package.Id.StartsWith("Microsoft.NET.", StringComparison.OrdinalIgnoreCase))
                    .Take(5)
                    .Select(package => package.Id))
                    + (project.Packages.Count > 5 ? ", ..." : ""),
            })
            .ToList();
        int tests = model.Snapshot.Map.Tests.Count;
        return
        [
            new Paragraph(
                "The scan covers " + Count(model.Projects.Count(project => !project.IsTest), "source project")
                + " and " + Count(model.Projects.Count(project => project.IsTest), "test project") + ", with "
                + Count(model.SourceTypes.Count(), "source type") + " and " + Count(tests, "test") + "."),
            new TableBlock(["Project", "Kind", "Framework", "Types", "Main packages"], rows),
        ];
    }

    private static List<Block> Architecture(CodeModel model, bool includeTests)
    {
        List<Block> blocks =
        [
            new DiagramBlock("architecture-projects", Mermaid.ProjectOverview(model, includeTests)),
        ];

        // A grouped overview hides the detail, so open up the largest applications.
        if (model.Projects.Count(project => includeTests || !project.IsTest) > Mermaid.MaximumProjects)
        {
            foreach (ProjectInfo application in model.Projects
                .Where(project => !project.IsTest && project.Kind != "library")
                .OrderByDescending(project => model.Types.Count(type => type.Project == project.Path))
                .ThenBy(project => project.Path, StringComparer.Ordinal)
                .Take(3))
            {
                DiagramSource? dependencies = Mermaid.Dependencies(model, application.Path);
                if (dependencies != null)
                {
                    blocks.Add(new SubHeading("What " + application.Name + " is built from"));
                    blocks.Add(new DiagramBlock("depends-" + Slug(application.Path), dependencies));
                }
            }
        }

        foreach (ProjectInfo project in model.Projects
            .Where(project => !project.IsTest)
            .OrderByDescending(project => model.Types.Count(type => type.Project == project.Path))
            .ThenBy(project => project.Path, StringComparer.Ordinal)
            .Take(3))
        {
            DiagramSource? spaces = Mermaid.Namespaces(model, project.Path);
            if (spaces != null)
            {
                blocks.Add(new SubHeading("Inside " + project.Name));
                blocks.Add(new DiagramBlock("architecture-" + Slug(project.Path), spaces));
            }
        }

        return blocks;
    }

    private static List<Block> EntryPointBlocks(CodeModel model)
    {
        const int Maximum = 250;
        IReadOnlyList<FactsMethod> entries = Analysis.EntryPoints(model);
        if (entries.Count == 0)
        {
            return [new Paragraph("No entry points were found: this looks like a set of libraries.")];
        }

        List<IReadOnlyList<string>> rows = entries.Take(Maximum)
            .Select(method => (IReadOnlyList<string>)new[]
            {
                KindName(method.Entry!),
                method.Route ?? method.Name,
                method.Name,
                method.Summary == null ? "" : Drafts.Gist(method.Summary),
                method.File + ":" + method.Line,
            })
            .ToList();
        List<Block> blocks = [new TableBlock(["Kind", "Reached by", "Handled by", "What it does", "Where"], rows)];
        if (entries.Count > Maximum)
        {
            blocks.Add(new Paragraph("The first " + Maximum + " of " + entries.Count + " are listed."));
        }

        return blocks;
    }

    private static List<Block> FlowBlocks(CodeModel model, DocProject project)
    {
        List<Flow> flows = project.Flows == null
            ? Flows.Suggest(model, AutomaticFlows).ToList()
            : project.Flows.Select(id => Flows.Build(model, id)).OfType<Flow>().ToList();
        if (flows.Count == 0)
        {
            return [new Paragraph(project.Flows == null
                ? "No flow with more than one step was found from any entry point."
                : "No flows are selected.")];
        }

        return flows.SelectMany(flow => OneFlow(model, flow)).ToList();
    }

    /// <summary>
    /// One flow as it appears in the document: a data-flow picture when data leaves the code, the
    /// sequence, then the steps in words.
    /// </summary>
    public static IReadOnlyList<Block> OneFlow(CodeModel model, Flow flow)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(flow);
        Dictionary<string, string> names = model.Projects.ToDictionary(
            candidate => candidate.Path, candidate => candidate.Name, StringComparer.OrdinalIgnoreCase);
        string id = "flow-" + Slug(flow.EntryId);
        List<Block> blocks = [new SubHeading(flow.Title)];
        if (flow.Summary != null)
        {
            blocks.Add(new Paragraph(flow.Summary));
        }

        if (flow.Externals > 0)
        {
            blocks.Add(new DiagramBlock(id + "-data", Flows.DataFlow(flow, names)));
        }

        IReadOnlyList<DiagramSource> sequence = Flows.Sequence(flow);
        for (int part = 0; part < sequence.Count; part++)
        {
            blocks.Add(new DiagramBlock(id + "-sequence-" + (part + 1), sequence[part]));
        }

        blocks.Add(new ListBlock(Flows.Describe(flow), Numbered: true));
        return blocks;
    }

    private static List<Block> DataBlocks(CodeModel model)
    {
        List<(string Kind, string Label, string User)> uses = model.Methods
            .SelectMany(method => method.Steps
                .Where(step => step.External != null)
                .Select(step => (Kind: step.External!, step.Label, User: model.Type(method.Type)?.Name ?? method.Name)))
            .Distinct()
            .ToList();
        if (uses.Count == 0)
        {
            return [new Paragraph("No calls to databases, services, files or queues were found.")];
        }

        List<Block> blocks =
        [
            new TableBlock(
                ["Outside system", "Used by", "Operations seen"],
                uses.GroupBy(use => use.Kind)
                    .OrderByDescending(group => group.Count())
                    .ThenBy(group => group.Key, StringComparer.Ordinal)
                    .Select(group => (IReadOnlyList<string>)new[]
                    {
                        Boundaries.Names.GetValueOrDefault(group.Key, group.Key),
                        Limit(group.Select(use => use.User), 12),
                        Limit(group.Where(use => !use.Label.EndsWith(" table", StringComparison.Ordinal))
                            .Select(use => use.Label), 10),
                    })
                    .ToList()),
        ];

        List<IReadOnlyList<string>> tables = uses
            .Where(use => use.Label.EndsWith(" table", StringComparison.Ordinal))
            .GroupBy(use => use.Label[..^" table".Length])
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => (IReadOnlyList<string>)new[] { group.Key, Limit(group.Select(use => use.User), 12) })
            .ToList();
        if (tables.Count > 0)
        {
            blocks.Add(new SubHeading("Database tables seen through Entity Framework"));
            blocks.Add(new TableBlock(["Table (entity)", "Used by"], tables));
        }

        return blocks;
    }

    private static List<Block> KeyTypes(CodeModel model, DocProject project)
    {
        List<Block> blocks = new();
        List<string> chosen = Analysis.Hotspots(model, 5).Select(entry => entry.Type.Id)
            .Concat(project.ClassDiagrams)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (string id in chosen)
        {
            ModelType? type = model.Type(id);
            DiagramSource? diagram = Mermaid.Classes(model, id);
            if (type == null || diagram == null)
            {
                continue;
            }

            blocks.Add(new SubHeading(type.Name));
            blocks.Add(new Paragraph(
                (type.Summary == null ? "" : type.Summary.TrimEnd('.') + ". ")
                + "Declared in " + type.File + " and used by "
                + Count(model.SourceFanIn(id), "other type") + "."));
            blocks.Add(new DiagramBlock("class-" + Slug(id), diagram));
        }

        return blocks.Count > 0 ? blocks : [new Paragraph("No type is used widely enough to single out.")];
    }

    private static List<Block> Testing(CodeModel model)
    {
        HashSet<string> behaviour = Analysis.TypesWithBehaviour(model);
        List<IReadOnlyList<string>> rows = model.Projects
            .Where(project => !project.IsTest)
            .Select(project =>
            {
                List<ModelType> types = model.SourceTypes
                    .Where(type => type.Project == project.Path && behaviour.Contains(type.Id))
                    .ToList();
                int named = types.Count(type => model.TestsNaming(type.Id).Count > 0);
                return (project.Name, Total: types.Count, Named: named);
            })
            .Where(entry => entry.Total > 0)
            .Select(entry => (IReadOnlyList<string>)new[]
            {
                entry.Name,
                entry.Total.ToString(),
                entry.Named.ToString(),
                Math.Round(100.0 * entry.Named / entry.Total).ToString() + "%",
            })
            .ToList();

        List<Block> blocks =
        [
            new Paragraph(
                "The code has " + Count(model.Snapshot.Map.Tests.Count, "test") + ". The table counts types "
                + "with behaviour that some test names in its body. Naming a type is not the same as covering "
                + "it, and a type tested only through a helper counts as not named."),
        ];
        if (rows.Count > 0)
        {
            blocks.Add(new TableBlock(["Project", "Types with behaviour", "Named by a test", "Share"], rows));
        }

        List<IReadOnlyList<string>> untested = Analysis.Untested(model).Take(25)
            .Select(entry => (IReadOnlyList<string>)new[] { entry.Type.Name, entry.Users.ToString(), entry.Type.File })
            .ToList();
        if (untested.Count > 0)
        {
            blocks.Add(new SubHeading("Most used types that no test names"));
            blocks.Add(new TableBlock(["Type", "Used by", "File"], untested));
        }

        return blocks;
    }

    private static List<Block> Health(CodeModel model)
    {
        FactsDocument facts = model.Snapshot.Facts;
        List<Block> blocks = new();
        if (facts.CompilationErrors > 0)
        {
            blocks.Add(new Warning(
                "The scan met " + Count(facts.CompilationErrors, "compile error") + ", so some links and calls "
                + "may be missing. The first: " + facts.CompilationErrorSamples.FirstOrDefault()));
        }

        if (facts.UntrackedFiles.Count > 0)
        {
            blocks.Add(new Warning(
                Count(facts.UntrackedFiles.Count, "source file") + " not added to git were left out: "
                + Limit(facts.UntrackedFiles, 5) + "."));
        }

        if (model.Snapshot.ChangedFiles > 0)
        {
            blocks.Add(new Warning(
                Count(model.Snapshot.ChangedFiles, "file") + " changed after the scan. Scan again before relying on this."));
        }

        foreach ((string what, IReadOnlyList<GroupEdge> edges) in new[]
        {
            ("Namespaces", model.NamespaceEdges(includeTests: false)),
            ("Projects", model.ProjectEdges(includeTests: false)),
        })
        {
            IReadOnlyList<IReadOnlyList<string>> cycles = Analysis.Cycles(edges);
            if (cycles.Count > 0)
            {
                blocks.Add(new SubHeading(what + " that depend on each other in a loop"));
                blocks.Add(new ListBlock(cycles.Take(6)
                    .Select(cycle => Limit(cycle, 8))
                    .ToList()));
            }
        }

        List<IReadOnlyList<string>> central = Analysis.Hotspots(model, 10)
            .Select(entry => (IReadOnlyList<string>)new[] { entry.Type.Name, entry.Users.ToString(), model.TestsNaming(entry.Type.Id).Count.ToString() })
            .ToList();
        if (central.Count > 0)
        {
            blocks.Add(new SubHeading("Changes here travel furthest"));
            blocks.Add(new TableBlock(["Type", "Used by", "Tests naming it"], central));
        }

        List<IReadOnlyList<string>> busy = model.SourceTypes
            .Select(type => (Type: type, Uses: model.Outgoing(type.Id).Distinct().Count()))
            .Where(entry => entry.Uses >= 15)
            .OrderByDescending(entry => entry.Uses)
            .ThenBy(entry => entry.Type.Id, StringComparer.Ordinal)
            .Take(8)
            .Select(entry => (IReadOnlyList<string>)new[] { entry.Type.Name, entry.Uses.ToString(), entry.Type.File })
            .ToList();
        if (busy.Count > 0)
        {
            blocks.Add(new SubHeading("Types that depend on many others"));
            blocks.Add(new TableBlock(["Type", "Uses", "File"], busy));
        }

        IReadOnlyList<ModelType> unused = Analysis.Unreferenced(model);
        if (unused.Count > 0)
        {
            blocks.Add(new SubHeading("Types nothing appears to use"));
            blocks.Add(new Paragraph(
                Count(unused.Count, "type") + ". Reflection, serializers and configuration can use a type without "
                + "naming it, and extension methods are not counted as uses: check before deleting. "
                + Limit(unused.Select(type => type.Name), 20) + "."));
        }

        return blocks.Count > 0 ? blocks : [new Paragraph("No structural findings.")];
    }

    /// <summary>The name a document shows for a kind of entry point.</summary>
    public static string KindName(string entry)
    {
        return entry switch
        {
            "main" => "Startup",
            "http" => "HTTP",
            "page" => "Page",
            "hub" => "Real-time hub",
            "handler" => "Message handler",
            "background" => "Background task",
            _ => entry,
        };
    }

    /// <summary>A file-safe, stable fragment for an id.</summary>
    public static string Slug(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        // A readable tail plus a hash of the whole text, so that long or similar ids stay distinct.
        string readable = new(text.Select(character => char.IsAsciiLetterOrDigit(character) ? char.ToLowerInvariant(character) : '-').ToArray());
        string tail = readable.Trim('-');
        tail = tail.Length > 40 ? tail[^40..].Trim('-') : tail;
        uint hash = 2166136261;
        foreach (char character in text)
        {
            hash = unchecked((hash ^ character) * 16777619);
        }

        return tail + "-" + hash.ToString("x8");
    }

    private static string Limit(IEnumerable<string> values, int maximum)
    {
        List<string> distinct = values.Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToList();
        return string.Join(", ", distinct.Take(maximum))
            + (distinct.Count > maximum ? " and " + (distinct.Count - maximum) + " more" : "");
    }

    private static string Count(int number, string noun)
    {
        string plural = noun.EndsWith('y') ? noun[..^1] + "ies" : noun + "s";
        return number + " " + (number == 1 ? noun : plural);
    }

    private static string Join(IReadOnlyList<string> parts)
    {
        return parts.Count <= 1 ? string.Concat(parts) : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
    }
}

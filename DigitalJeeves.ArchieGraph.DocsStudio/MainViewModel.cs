using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Threading;
using DigitalJeeves.ArchieGraph.Docs;
using Microsoft.Win32;

namespace DigitalJeeves.ArchieGraph.DocsStudio;

/// <summary>The state of the main window: one repository, its scan and the document being written.</summary>
public sealed class MainViewModel : Observable
{
    private const string AutomaticConfig = "(automatic)";

    private readonly PreviewHost _preview;
    private readonly ToolRunner _runner;
    private readonly DispatcherTimer _refresh;
    private readonly DispatcherTimer _save;

    private RepositorySnapshot? _snapshot;
    private CodeModel? _model;
    private DocumentDraft? _draft;
    private DocProject _project = new();
    private bool _canSave;
    private bool _unsaved;
    private bool _loading;
    private int _composition;
    private CancellationTokenSource? _scan;

    private string _root = "";
    private string _config = AutomaticConfig;
    private string _status = "Open a repository to start.";
    private string _typeFilter = "";
    private string _flowFilter = "";
    private bool _busy;
    private bool _wholeDocument;
    private bool _twoSteps;
    private int _tab;
    private SectionViewModel? _section;
    private TypeViewModel? _type;
    private FlowViewModel? _flow;

    /// <summary>Creates the view model around the preview browser.</summary>
    public MainViewModel(PreviewHost preview)
    {
        _preview = preview;
        _runner = ToolRunner.Locate(AppContext.BaseDirectory);
        _refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _refresh.Tick += async (_, _) =>
        {
            _refresh.Stop();
            await Guard(RecomposeAsync);
        };
        _save = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _save.Tick += (_, _) =>
        {
            _save.Stop();
            Save();
        };

        Command Make(Func<object?, Task> run, Func<bool>? allowed = null) => new(run, Report, allowed);
        BrowseCommand = Make(_ => BrowseAsync(), () => !Busy);
        ScanCommand = Make(_ => ScanAsync(), () => !Busy && Root.Length > 0);
        CancelCommand = Make(_ => { _scan?.Cancel(); return Task.CompletedTask; }, () => _scan != null);
        ExportHtmlCommand = Make(_ => ExportWithDialogAsync("html", "Web page|*.html"), () => !Busy && HasDocument);
        ExportPdfCommand = Make(_ => ExportWithDialogAsync("pdf", "PDF|*.pdf"), () => !Busy && HasDocument);
        ExportMarkdownCommand = Make(_ => ExportWithDialogAsync("md", "Markdown|*.md"), () => !Busy && HasDocument);
        OverviewCommand = Make(_ => ShowProjectOverviewAsync(), () => HasDocument);
        ClassDiagramCommand = Make(_ => ShowClassDiagramAsync(), () => HasDocument && SelectedType != null);
        AddClassDiagramCommand = Make(_ => AddClassDiagramAsync(), () => HasDocument && SelectedType != null);
        AutomaticFlowsCommand = Make(_ => AutomaticFlowsAsync(), () => HasDocument);
        KeepAllCommand = Make(_ => { SelectedSection?.KeepAll(); return Task.CompletedTask; }, () => SelectedSection?.Unreviewed > 0);
        AddItemCommand = Make(_ => { SelectedSection?.AddOwn(); return Task.CompletedTask; }, () => SelectedSection?.CanAdd == true);
        NextCommand = Make(_ => { SelectNext(); return Task.CompletedTask; }, () => HasDocument);
    }

    /// <summary>Raised for each line of scan output.</summary>
    public event Action<string>? Logged;

    /// <summary>Whether the repository and configuration are remembered for next time.</summary>
    public bool Remembers { get; set; } = true;

    /// <summary>The sections of the document.</summary>
    public ObservableCollection<SectionViewModel> Sections { get; } = new();

    /// <summary>The configuration files found in the repository.</summary>
    public ObservableCollection<string> Configs { get; } = new() { AutomaticConfig };

    /// <summary>Types matching the graph filter.</summary>
    public ObservableCollection<TypeViewModel> Types { get; } = new();

    /// <summary>Entry points matching the flow filter.</summary>
    public ObservableCollection<FlowViewModel> FlowList { get; } = new();

    /// <summary>The scanned projects.</summary>
    public ObservableCollection<ProjectViewModel> Projects { get; } = new();

    private List<FlowViewModel> AllFlows { get; } = new();

    public Command BrowseCommand { get; }

    public Command ScanCommand { get; }

    public Command CancelCommand { get; }

    public Command ExportHtmlCommand { get; }

    public Command ExportPdfCommand { get; }

    public Command ExportMarkdownCommand { get; }

    public Command OverviewCommand { get; }

    public Command ClassDiagramCommand { get; }

    public Command AddClassDiagramCommand { get; }

    public Command AutomaticFlowsCommand { get; }

    public Command KeepAllCommand { get; }

    public Command AddItemCommand { get; }

    public Command NextCommand { get; }

    /// <summary>The repository folder.</summary>
    public string Root
    {
        get => _root;
        private set => Set(ref _root, value);
    }

    /// <summary>The configuration used for scans.</summary>
    public string SelectedConfig
    {
        get => _config;
        set => Set(ref _config, value ?? AutomaticConfig);
    }

    /// <summary>What is happening now.</summary>
    public string Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    /// <summary>Whether a scan, load or export is running.</summary>
    public bool Busy
    {
        get => _busy;
        private set
        {
            if (Set(ref _busy, value))
            {
                System.Windows.Input.CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    /// <summary>Whether there is a document to write and export.</summary>
    public bool HasDocument => _draft != null;

    /// <summary>The overall progress through the draft.</summary>
    public string Progress
    {
        get
        {
            if (!HasDocument)
            {
                return "";
            }

            List<SectionViewModel> included = Sections.Where(section => section.Included).ToList();
            int review = included.Sum(section => section.Unreviewed);
            int open = included.Sum(section => section.Unanswered);
            return review + open == 0
                ? "Everything is reviewed and answered."
                : review + " suggestions to review, " + open + " questions to answer.";
        }
    }

    /// <summary>The document title.</summary>
    public string Title
    {
        get => _project.Title ?? "";
        set
        {
            _project.Title = string.IsNullOrWhiteSpace(value) ? null : value;
            Raise();
            Changed();
        }
    }

    /// <summary>The author's name.</summary>
    public string Author
    {
        get => _project.Author ?? "";
        set
        {
            _project.Author = string.IsNullOrWhiteSpace(value) ? null : value;
            Raise();
            Changed();
        }
    }

    /// <summary>Whether unreviewed suggestions are exported.</summary>
    public bool IncludeSuggestions
    {
        get => _project.IncludeSuggestions;
        set
        {
            _project.IncludeSuggestions = value;
            Raise();
            Changed();
        }
    }

    /// <summary>Whether unanswered questions are exported.</summary>
    public bool IncludeOpenQuestions
    {
        get => _project.IncludeOpenQuestions;
        set
        {
            _project.IncludeOpenQuestions = value;
            Raise();
            Changed();
        }
    }

    /// <summary>Whether test projects appear in the overview and architecture.</summary>
    public bool IncludeTestProjects
    {
        get => _project.IncludeTestProjects;
        set
        {
            _project.IncludeTestProjects = value;
            Raise();
            Changed();
        }
    }

    /// <summary>Whether the preview shows everything or the selected section.</summary>
    public bool WholeDocument
    {
        get => _wholeDocument;
        set
        {
            if (Set(ref _wholeDocument, value))
            {
                _ = Guard(ShowSectionAsync);
            }
        }
    }

    /// <summary>The selected tab of the editor.</summary>
    public int Tab
    {
        get => _tab;
        set
        {
            if (Set(ref _tab, value) && value == 0)
            {
                _ = Guard(ShowSectionAsync);
            }
        }
    }

    /// <summary>The section being edited.</summary>
    public SectionViewModel? SelectedSection
    {
        get => _section;
        set
        {
            if (Set(ref _section, value) && !_loading)
            {
                if (_tab != 0)
                {
                    _tab = 0;
                    Raise(nameof(Tab));
                }

                _ = Guard(ShowSectionAsync);
            }
        }
    }

    /// <summary>The graph explorer's filter.</summary>
    public string TypeFilter
    {
        get => _typeFilter;
        set
        {
            if (Set(ref _typeFilter, value))
            {
                FillTypes();
            }
        }
    }

    /// <summary>Whether the graph shows two steps from the chosen type.</summary>
    public bool TwoSteps
    {
        get => _twoSteps;
        set
        {
            if (Set(ref _twoSteps, value))
            {
                _ = Guard(ShowNeighbourhoodAsync);
            }
        }
    }

    /// <summary>The type shown in the graph.</summary>
    public TypeViewModel? SelectedType
    {
        get => _type;
        set
        {
            if (Set(ref _type, value))
            {
                _ = Guard(ShowNeighbourhoodAsync);
            }
        }
    }

    /// <summary>The flow filter.</summary>
    public string FlowFilter
    {
        get => _flowFilter;
        set
        {
            if (Set(ref _flowFilter, value))
            {
                FillFlows();
            }
        }
    }

    /// <summary>The flow being previewed.</summary>
    public FlowViewModel? SelectedFlow
    {
        get => _flow;
        set
        {
            if (Set(ref _flow, value))
            {
                _ = Guard(ShowFlowAsync);
            }
        }
    }

    /// <summary>The start page, shown before a repository is open.</summary>
    public Task ShowWelcomeAsync()
    {
        Section welcome = new("welcome", "Start here", true, "", [], [],
        [
            new ListBlock(
            [
                "Open a repository. It is scanned straight away, which loads its projects and can take a few minutes.",
                "Work down the sections. Keep, reword or drop each suggestion and answer the questions that matter.",
                "Add or remove data flows on the Flows tab, and class diagrams from the Graph tab.",
                "Export to HTML, PDF or Markdown. Your writing is saved in docs/docstudio.json, so a new scan keeps it.",
            ], Numbered: true),
            new Warning("Scanning builds the projects' MSBuild files, which can run code. Only open repositories you trust."),
        ]);
        return ShowAsync("Docs Studio", welcome);
    }

    /// <summary>Opens a repository: loads its last scan, or scans it when there isn't one.</summary>
    /// <param name="folder">Any folder in the repository.</param>
    /// <param name="scanIfNeeded">Scan at once when there is no scan to load.</param>
    /// <param name="config">A repository-relative configuration for scans, overriding the remembered one.</param>
    public async Task OpenAsync(string folder, bool scanIfNeeded = true, string? config = null)
    {
        SaveNow();
        string root = Path.GetFullPath(GitBlobs.FindRepositoryRoot(folder));
        Clear();
        Root = root;
        FindConfigs();
        if (config != null)
        {
            if (!Configs.Contains(config))
            {
                Configs.Add(config);
            }

            SelectedConfig = config;
        }

        if (Remembers)
        {
            AppSettings.Remember(root);
        }

        // An explicit configuration asks for a scan under it, not for whatever was scanned before.
        if (RepositorySnapshot.HasScan(root) && config == null)
        {
            await LoadAsync();
        }
        else if (scanIfNeeded && (Configs.Count == 1 || SelectedConfig != AutomaticConfig))
        {
            await ScanAsync();
        }
        else if (scanIfNeeded)
        {
            // A repository with several configurations is usually too big to scan whole by accident.
            Status = "This repository has scan configurations. Choose one above, or leave it automatic, then press Scan.";
        }
        else
        {
            Status = "Not scanned yet.";
        }
    }

    /// <summary>Scans the repository and rebuilds the draft.</summary>
    public async Task ScanAsync()
    {
        SaveNow();
        _scan = new CancellationTokenSource();
        Busy = true;
        Status = "Scanning. Loading the projects can take a few minutes.";
        Log("Running " + _runner.Description + " in " + Root);
        try
        {
            Progress<string> progress = new(line =>
            {
                Log(line);
                if (line.StartsWith("codegraph: ", StringComparison.Ordinal))
                {
                    Status = line["codegraph: ".Length..];
                }
            });
            ScanResult result = await _runner.ScanAsync(Root, ConfigPath(), progress, _scan.Token);
            if (!result.Succeeded)
            {
                Log(result.Output);
                Status = "The scan failed. The Log tab says why.";
                Tab = 4;
                return;
            }

            await LoadAsync();
        }
        catch (OperationCanceledException)
        {
            Status = "Scan cancelled.";
        }
        finally
        {
            _scan.Dispose();
            _scan = null;
            Busy = false;
        }
    }

    /// <summary>Writes the document to <paramref name="path"/> in the format its extension names.</summary>
    public async Task ExportAsync(string path)
    {
        if (_snapshot == null)
        {
            throw new InvalidOperationException("There is no document to export yet.");
        }

        Busy = true;
        try
        {
            Status = "Exporting " + Path.GetFileName(path) + ".";
            RepositorySnapshot snapshot = _snapshot;
            DocProject choices = Copy();
            DocumentDraft draft = await Task.Run(() => Composer.Compose(snapshot, choices));
            string dated = "Exported " + DateTime.Now.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            string extension = Path.GetExtension(path).ToLowerInvariant();

            if (extension == ".md")
            {
                await File.WriteAllTextAsync(path, MarkdownExporter.Render(draft, dated), new UTF8Encoding(false));
            }
            else
            {
                DrawnDiagrams diagrams = await _preview.DrawAsync(
                    HtmlExporter.Render(draft, new HtmlOptions { MermaidUrl = PreviewHost.MermaidUrl, Dated = dated }),
                    TimeSpan.FromMinutes(5));
                foreach ((string id, string reason) in diagrams.Failed)
                {
                    Log("Diagram " + id + " could not be drawn: " + reason);
                }

                string page = HtmlExporter.Render(draft, new HtmlOptions { Drawn = diagrams.Drawn, Dated = dated });
                if (extension == ".pdf")
                {
                    await _preview.PrintAsync(page, Path.GetFullPath(path));
                }
                else
                {
                    await File.WriteAllTextAsync(path, page, new UTF8Encoding(false));
                }

                if (diagrams.Failed.Count > 0)
                {
                    Status = "Exported, but " + diagrams.Failed.Count + " diagram(s) could not be drawn; see the Log tab.";
                    await ShowSectionAsync();
                    return;
                }

                await ShowSectionAsync();
            }

            Status = "Exported to " + path;
        }
        finally
        {
            Busy = false;
        }
    }

    /// <summary>Saves anything not yet written.</summary>
    public void SaveNow()
    {
        _save.Stop();
        Save();
    }

    /// <summary>Records a failure where the user can see it.</summary>
    public void Report(Exception exception)
    {
        Status = exception.Message;
        Log(exception.ToString());
    }

    private async Task BrowseAsync()
    {
        OpenFolderDialog dialog = new() { Title = "Open a repository" };
        if (Root.Length > 0)
        {
            dialog.InitialDirectory = Root;
        }

        if (dialog.ShowDialog() == true)
        {
            await OpenAsync(dialog.FolderName);
        }
    }

    private async Task ExportWithDialogAsync(string extension, string filter)
    {
        string folder = Path.Combine(Root, "docs");
        Directory.CreateDirectory(folder);
        SaveFileDialog dialog = new()
        {
            Filter = filter,
            InitialDirectory = folder,
            FileName = _snapshot!.Name + "." + extension,
            DefaultExt = extension,
        };
        if (dialog.ShowDialog() == true)
        {
            await ExportAsync(dialog.FileName);
        }
    }

    private async Task LoadAsync()
    {
        Busy = true;
        try
        {
            Status = "Reading the scan.";
            string root = Root;
            _snapshot = await Task.Run(() => RepositorySnapshot.Load(root));

            // The next scan covers what this one did unless the author chooses otherwise.
            if (_snapshot.Facts.Config is { } scanned && Configs.Contains(scanned))
            {
                SelectedConfig = scanned;
            }
            try
            {
                _project = DocProject.Load(root);
                _canSave = true;
            }
            catch (InvalidDataException exception)
            {
                // Show the draft, but never write over a file that could not be read.
                _project = new DocProject();
                _canSave = false;
                Report(exception);
            }

            await RebuildAsync();
            Status = !_canSave
                ? "docs/docstudio.json could not be read, so changes will not be saved. See the Log tab."
                : _snapshot.ChangedFiles > 0
                    ? _snapshot.ChangedFiles + " file(s) changed since the last scan. Scan again to bring it up to date."
                    : "Ready. Start with the first section.";
        }
        finally
        {
            Busy = false;
        }
    }

    /// <summary>Composes the draft and replaces everything on screen with it.</summary>
    private async Task RebuildAsync()
    {
        RepositorySnapshot snapshot = _snapshot!;
        DocProject choices = Copy();
        (DocumentDraft draft, CodeModel model, HashSet<string> shown) = await Task.Run(() =>
        {
            CodeModel built = CodeModel.Build(snapshot, choices.ExcludedProjects);
            IEnumerable<string> flows = choices.Flows ?? Flows.Suggest(built, 6).Select(flow => flow.EntryId).ToList();
            return (Composer.Compose(snapshot, choices), built, flows.ToHashSet(StringComparer.Ordinal));
        });
        _draft = draft;
        _model = model;

        _loading = true;
        try
        {
            string? selected = _section?.Id;
            Sections.Clear();
            foreach (Section section in draft.Sections)
            {
                Sections.Add(new SectionViewModel(section, _project, Changed));
            }

            SelectedSection = Sections.FirstOrDefault(section => section.Id == selected) ?? Sections.FirstOrDefault();

            AllFlows.Clear();
            AllFlows.AddRange(Analysis.EntryPoints(model).Select(method => new FlowViewModel(
                method.Id, Flows.Title(method), Composer.KindName(method.Entry!), shown.Contains(method.Id), FlowsChosen)));
            FillFlows();
            FillTypes();

            Projects.Clear();
            foreach (ProjectInfo project in snapshot.Projects)
            {
                Projects.Add(new ProjectViewModel(
                    project.Path,
                    project.Name + (project.IsTest ? " (tests)" : ""),
                    !_project.ExcludedProjects.Contains(project.Path, StringComparer.OrdinalIgnoreCase),
                    ProjectsChosen));
            }
        }
        finally
        {
            _loading = false;
        }

        foreach (string name in new[]
        {
            nameof(HasDocument), nameof(Title), nameof(Author), nameof(IncludeSuggestions),
            nameof(IncludeOpenQuestions), nameof(IncludeTestProjects), nameof(Progress),
        })
        {
            Raise(name);
        }

        await ShowSectionAsync();
    }

    /// <summary>Recomposes after an edit, leaving the editor as the user has it.</summary>
    private async Task RecomposeAsync()
    {
        if (_snapshot == null)
        {
            return;
        }

        RepositorySnapshot snapshot = _snapshot;
        DocProject choices = Copy();
        int turn = ++_composition;
        DocumentDraft draft = await Task.Run(() => Composer.Compose(snapshot, choices));
        if (turn != _composition || snapshot != _snapshot)
        {
            return;
        }

        _draft = draft;
        if (Tab == 0 || Tab == 3)
        {
            await ShowSectionAsync();
        }
    }

    private void Changed()
    {
        if (_loading)
        {
            return;
        }

        _unsaved = true;
        Raise(nameof(Progress));
        _save.Stop();
        _save.Start();
        _refresh.Stop();
        _refresh.Start();
    }

    private void Save()
    {
        if (!_unsaved || !_canSave || Root.Length == 0)
        {
            return;
        }

        try
        {
            _project.Save(Root);
            _unsaved = false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Status = "Your changes could not be saved: " + exception.Message;
            Log(exception.ToString());
        }
    }

    private void FlowsChosen()
    {
        if (_loading)
        {
            return;
        }

        _project.Flows = AllFlows.Where(flow => flow.Included).Select(flow => flow.Id).ToList();
        Changed();
    }

    private void ProjectsChosen()
    {
        if (_loading)
        {
            return;
        }

        _project.ExcludedProjects = Projects.Where(project => !project.Included).Select(project => project.Path).ToList();
        Changed();
        _refresh.Stop();
        _ = Guard(RebuildAsync);
    }

    private async Task AutomaticFlowsAsync()
    {
        _project.Flows = null;
        Changed();
        _refresh.Stop();
        await RebuildAsync();
    }

    private void SelectNext()
    {
        int start = _section == null ? 0 : Sections.IndexOf(_section) + 1;
        SectionViewModel? next = Enumerable.Range(0, Sections.Count)
            .Select(offset => Sections[(start + offset) % Sections.Count])
            .FirstOrDefault(section => section.Included && section.Unreviewed + section.Unanswered > 0);
        if (next == null)
        {
            Status = "Nothing is left to review or answer.";
            return;
        }

        SelectedSection = next;
    }

    private void FillTypes()
    {
        Types.Clear();
        if (_model == null)
        {
            return;
        }

        foreach (ModelType type in _model.Types
            .Where(type => (!type.IsTest || _typeFilter.Length > 0)
                && (type.Name.Contains(_typeFilter, StringComparison.OrdinalIgnoreCase)
                    || type.Namespace.Contains(_typeFilter, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(type => _model.SourceFanIn(type.Id))
            .ThenBy(type => type.Name, StringComparer.OrdinalIgnoreCase)
            .Take(200))
        {
            Types.Add(new TypeViewModel(
                type.Id,
                type.Name,
                type.Namespace + "  (used by " + _model.SourceFanIn(type.Id) + ")"));
        }
    }

    private void FillFlows()
    {
        FlowList.Clear();
        foreach (FlowViewModel flow in AllFlows
            .Where(flow => flow.Title.Contains(_flowFilter, StringComparison.OrdinalIgnoreCase)
                || flow.Kind.Contains(_flowFilter, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(flow => flow.Included)
            .Take(400))
        {
            FlowList.Add(flow);
        }
    }

    private Task ShowSectionAsync()
    {
        if (_draft == null || _section == null)
        {
            return Task.CompletedTask;
        }

        return _preview.ShowAsync(HtmlExporter.Render(_draft, new HtmlOptions
        {
            MermaidUrl = PreviewHost.MermaidUrl,
            Preview = true,
            OnlySection = _wholeDocument ? null : _section.Id,
        }));
    }

    private Task ShowNeighbourhoodAsync()
    {
        if (_model == null || _type == null)
        {
            return Task.CompletedTask;
        }

        DiagramSource? diagram = Mermaid.Neighbourhood(_model, _type.Id, _twoSteps ? 2 : 1);
        return diagram == null
            ? Task.CompletedTask
            : ShowBlocksAsync("Around " + _type.Name, [new DiagramBlock("graph", diagram)]);
    }

    private Task ShowProjectOverviewAsync()
    {
        return ShowBlocksAsync(
            "Projects",
            [new DiagramBlock("graph", Mermaid.ProjectOverview(_model!, _project.IncludeTestProjects))]);
    }

    private Task ShowClassDiagramAsync()
    {
        DiagramSource? diagram = Mermaid.Classes(_model!, _type!.Id);
        return diagram == null
            ? Task.CompletedTask
            : ShowBlocksAsync("Classes around " + _type.Name, [new DiagramBlock("graph", diagram)]);
    }

    private async Task AddClassDiagramAsync()
    {
        if (!_project.ClassDiagrams.Contains(_type!.Id))
        {
            _project.ClassDiagrams.Add(_type.Id);
            Changed();
        }

        Status = "The class diagram of " + _type.Name + " is in the Key types section.";
        await ShowClassDiagramAsync();
    }

    private Task ShowFlowAsync()
    {
        if (_model == null || _flow == null)
        {
            return Task.CompletedTask;
        }

        Flow? flow = Flows.Build(_model, _flow.Id);
        return flow == null ? Task.CompletedTask : ShowBlocksAsync("Flow", Composer.OneFlow(_model, flow));
    }

    private Task ShowBlocksAsync(string title, IReadOnlyList<Block> blocks)
    {
        return ShowAsync(title, new Section("view", title, true, "", [], [], blocks));
    }

    private Task ShowAsync(string title, Section section)
    {
        DocumentDraft page = new(title, "", [], [section], true, false);
        return _preview.ShowAsync(HtmlExporter.Render(page, new HtmlOptions
        {
            MermaidUrl = PreviewHost.MermaidUrl,
            Preview = true,
            OnlySection = section.Id,
        }));
    }

    private async Task Guard(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception exception)
        {
            Report(exception);
        }
    }

    private DocProject Copy() => DocProject.Parse(_project.Serialize());

    private string? ConfigPath() => _config == AutomaticConfig ? null : _config;

    private void FindConfigs()
    {
        Configs.Clear();
        Configs.Add(AutomaticConfig);
        string folder = Path.Combine(Root, "codegraph");
        if (Directory.Exists(folder))
        {
            foreach (string file in Directory.GetFiles(folder, "*.json").Order(StringComparer.OrdinalIgnoreCase))
            {
                Configs.Add("codegraph/" + Path.GetFileName(file));
            }
        }

        string remembered = AppSettings.Load().Configs.GetValueOrDefault(Root) ?? AutomaticConfig;
        SelectedConfig = Configs.Contains(remembered) ? remembered : AutomaticConfig;
    }

    private void Clear()
    {
        _snapshot = null;
        _model = null;
        _draft = null;
        _project = new DocProject();
        _canSave = false;
        _unsaved = false;
        _loading = true;
        Sections.Clear();
        Types.Clear();
        FlowList.Clear();
        AllFlows.Clear();
        Projects.Clear();
        SelectedSection = null;
        _loading = false;
        Raise(nameof(HasDocument));
        Raise(nameof(Progress));
    }

    private void Log(string line) => Logged?.Invoke(line);

    /// <summary>Remembers which configuration this repository is scanned with.</summary>
    public void RememberConfig()
    {
        if (Remembers && Root.Length > 0)
        {
            AppSettings.Remember(Root, _config);
        }
    }
}

using System.Collections.ObjectModel;
using DigitalJeeves.ArchieGraph.Docs;

namespace DigitalJeeves.ArchieGraph.DocsStudio;

/// <summary>A question and the author's answer.</summary>
public sealed class PromptViewModel(Prompt prompt, Action<string> changed) : Observable
{
    private string _answer = prompt.Answer;

    /// <summary>The question.</summary>
    public string Question { get; } = prompt.Question;

    /// <summary>The answer.</summary>
    public string Answer
    {
        get => _answer;
        set
        {
            if (Set(ref _answer, value))
            {
                changed(value);
            }
        }
    }
}

/// <summary>A suggested statement under review.</summary>
public sealed class ItemViewModel : Observable
{
    private readonly Action<ItemViewModel> _changed;
    private readonly string _suggested;
    private string _text;
    private DraftStatus _status;

    /// <summary>Wraps one statement.</summary>
    public ItemViewModel(DraftItem item, Action<ItemViewModel> changed)
    {
        Id = item.Id;
        Evidence = item.Evidence;
        _text = item.Text;
        _suggested = item.Authored ? "" : item.Text;
        _status = item.Status;
        _changed = changed;
    }

    /// <summary>The statement's id.</summary>
    public string Id { get; }

    /// <summary>Why it was suggested.</summary>
    public string Evidence { get; }

    /// <summary>The author's own wording, or <c>null</c> while it is as suggested.</summary>
    public string? Reworded => _text == _suggested ? null : _text;

    /// <summary>The wording. Editing a suggestion accepts it.</summary>
    public string Text
    {
        get => _text;
        set
        {
            if (Set(ref _text, value))
            {
                if (_status == DraftStatus.Suggested)
                {
                    _status = DraftStatus.Confirmed;
                    Raise(nameof(Status));
                    Raise(nameof(State));
                }

                _changed(this);
            }
        }
    }

    /// <summary>The decision.</summary>
    public DraftStatus Status
    {
        get => _status;
        set
        {
            if (Set(ref _status, value))
            {
                Raise(nameof(State));
                _changed(this);
            }
        }
    }

    /// <summary>The decision in words.</summary>
    public string State => _status switch
    {
        DraftStatus.Confirmed => "Kept",
        DraftStatus.Rejected => "Dropped",
        _ => "To review",
    };
}

/// <summary>A section being written.</summary>
public sealed class SectionViewModel : Observable
{
    private readonly DocProject _project;
    private readonly Action _changed;
    private bool _included;
    private string _notes;
    private string _newItem = "";

    /// <summary>Wraps a composed section; edits go into <paramref name="project"/>.</summary>
    public SectionViewModel(Section section, DocProject project, Action changed)
    {
        _project = project;
        _changed = changed;
        Id = section.Id;
        Title = section.Title;
        _included = section.Included;
        _notes = section.Notes;
        foreach (Prompt prompt in section.Prompts)
        {
            Prompts.Add(new PromptViewModel(prompt, answer =>
            {
                _project.Section(Id).Answers[prompt.Id] = answer;
                Update();
            }));
        }

        foreach (DraftItem item in section.Items)
        {
            Items.Add(new ItemViewModel(item, Decide));
        }
    }

    /// <summary>The section id.</summary>
    public string Id { get; }

    /// <summary>The heading.</summary>
    public string Title { get; }

    /// <summary>The name a screen reader gives the list entry.</summary>
    public override string ToString() => Title;

    /// <summary>The questions.</summary>
    public ObservableCollection<PromptViewModel> Prompts { get; } = new();

    /// <summary>The statements.</summary>
    public ObservableCollection<ItemViewModel> Items { get; } = new();

    /// <summary>Whether the author can add statements of their own here.</summary>
    public bool CanAdd => Id is "requirements" or "assumptions" or "glossary";

    /// <summary>Whether there are statements to show.</summary>
    public bool HasStatements => CanAdd || Items.Count > 0;

    /// <summary>Whether the section is exported.</summary>
    public bool Included
    {
        get => _included;
        set
        {
            if (Set(ref _included, value))
            {
                _project.Section(Id).Included = value;
                Update();
            }
        }
    }

    /// <summary>The author's own text.</summary>
    public string Notes
    {
        get => _notes;
        set
        {
            if (Set(ref _notes, value))
            {
                _project.Section(Id).Notes = value;
                Update();
            }
        }
    }

    /// <summary>The statement being typed in.</summary>
    public string NewItem
    {
        get => _newItem;
        set => Set(ref _newItem, value);
    }

    /// <summary>What is left to do in this section.</summary>
    public string Badge
    {
        get
        {
            int review = Items.Count(item => item.Status == DraftStatus.Suggested);
            int open = Prompts.Count(prompt => string.IsNullOrWhiteSpace(prompt.Answer));
            return string.Join(", ", new[]
            {
                review > 0 ? review + " to review" : null,
                open > 0 ? open + " to answer" : null,
            }.Where(part => part != null));
        }
    }

    /// <summary>Suggestions not yet reviewed.</summary>
    public int Unreviewed => Items.Count(item => item.Status == DraftStatus.Suggested);

    /// <summary>Questions not yet answered.</summary>
    public int Unanswered => Prompts.Count(prompt => string.IsNullOrWhiteSpace(prompt.Answer));

    /// <summary>Keeps every statement that hasn't been decided.</summary>
    public void KeepAll()
    {
        foreach (ItemViewModel item in Items.Where(item => item.Status == DraftStatus.Suggested).ToList())
        {
            item.Status = DraftStatus.Confirmed;
        }
    }

    /// <summary>Adds the typed statement.</summary>
    public void AddOwn()
    {
        string text = NewItem.Trim();
        if (text.Length == 0)
        {
            return;
        }

        OwnItem own = new() { Section = Id, Id = "own:" + Guid.NewGuid().ToString("N"), Text = text };
        _project.OwnItems.Add(own);
        Items.Add(new ItemViewModel(
            new DraftItem(own.Id, text, "Added by the author", DraftStatus.Confirmed, true), Decide));
        NewItem = "";
        Update();
    }

    private void Decide(ItemViewModel item)
    {
        OwnItem? own = _project.OwnItems.FirstOrDefault(candidate => candidate.Id == item.Id);
        if (own != null)
        {
            // The author's own statement is simply edited, or removed when dropped.
            own.Text = item.Text;
            if (item.Status == DraftStatus.Rejected)
            {
                _project.OwnItems.Remove(own);
                Items.Remove(item);
            }
        }
        else
        {
            _project.Items[item.Id] = new ItemChoice { Status = item.Status, Text = item.Reworded };
        }

        Update();
    }

    private void Update()
    {
        Raise(nameof(Badge));
        _changed();
    }
}

/// <summary>A type offered in the graph explorer.</summary>
public sealed record TypeViewModel(string Id, string Name, string Detail)
{
    /// <summary>The name a screen reader gives the list entry.</summary>
    public override string ToString() => Name;
}

/// <summary>An entry point whose flow can be drawn.</summary>
public sealed class FlowViewModel(string id, string title, string kind, bool included, Action changed) : Observable
{
    private bool _included = included;

    /// <summary>The method id.</summary>
    public string Id { get; } = id;

    /// <summary>The flow's heading.</summary>
    public string Title { get; } = title;

    /// <summary>How the entry point is reached.</summary>
    public string Kind { get; } = kind;

    /// <summary>The name a screen reader gives the list entry.</summary>
    public override string ToString() => Title;

    /// <summary>Whether the flow is in the document.</summary>
    public bool Included
    {
        get => _included;
        set
        {
            if (Set(ref _included, value))
            {
                changed();
            }
        }
    }
}

/// <summary>A project that can be left out of the document.</summary>
public sealed class ProjectViewModel(string path, string name, bool included, Action changed) : Observable
{
    private bool _included = included;

    /// <summary>The project file.</summary>
    public string Path { get; } = path;

    /// <summary>The project name.</summary>
    public string Name { get; } = name;

    /// <summary>Whether the document covers it.</summary>
    public bool Included
    {
        get => _included;
        set
        {
            if (Set(ref _included, value))
            {
                changed();
            }
        }
    }
}

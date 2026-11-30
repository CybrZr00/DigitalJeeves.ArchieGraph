namespace DigitalJeeves.ArchieGraph.Docs;

/// <summary>One piece of generated content in a section.</summary>
public abstract record Block;

/// <summary>A heading inside a section.</summary>
public sealed record SubHeading(string Text) : Block;

/// <summary>A paragraph of plain text.</summary>
public sealed record Paragraph(string Text) : Block;

/// <summary>A list.</summary>
public sealed record ListBlock(IReadOnlyList<string> Items, bool Numbered = false) : Block;

/// <summary>A table of plain text cells.</summary>
public sealed record TableBlock(IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string>> Rows) : Block;

/// <summary>A diagram. The id is unique within the document.</summary>
public sealed record DiagramBlock(string Id, DiagramSource Diagram) : Block;

/// <summary>A warning the reader should see.</summary>
public sealed record Warning(string Text) : Block;

/// <summary>What the author has decided about a suggested statement.</summary>
public enum DraftStatus
{
    /// <summary>Inferred from the code and not yet reviewed.</summary>
    Suggested,

    /// <summary>Accepted by the author.</summary>
    Confirmed,

    /// <summary>Dropped by the author; kept so that it isn't suggested again.</summary>
    Rejected,
}

/// <summary>A statement the author reviews: a requirement, an assumption or a definition.</summary>
/// <param name="Id">Stable across scans, so a decision survives regeneration.</param>
/// <param name="Text">The wording, the author's if they changed it.</param>
/// <param name="Evidence">Why it was suggested.</param>
/// <param name="Status">The author's decision.</param>
/// <param name="Authored">Whether the author wrote or reworded it.</param>
public sealed record DraftItem(string Id, string Text, string Evidence, DraftStatus Status, bool Authored);

/// <summary>A question that helps the author write a section, with their answer.</summary>
public sealed record Prompt(string Id, string Question, string Answer);

/// <summary>A section of the document.</summary>
/// <param name="Id">A stable id such as <c>requirements</c>.</param>
/// <param name="Title">The heading.</param>
/// <param name="Included">Whether the author keeps it in the export.</param>
/// <param name="Notes">The author's own text.</param>
/// <param name="Prompts">Questions for the author.</param>
/// <param name="Items">Statements to review.</param>
/// <param name="Blocks">Generated content.</param>
public sealed record Section(
    string Id,
    string Title,
    bool Included,
    string Notes,
    IReadOnlyList<Prompt> Prompts,
    IReadOnlyList<DraftItem> Items,
    IReadOnlyList<Block> Blocks)
{
    /// <summary>Suggestions the author hasn't looked at yet.</summary>
    public int Unreviewed => Items.Count(item => item.Status == DraftStatus.Suggested);

    /// <summary>Questions without an answer.</summary>
    public int Unanswered => Prompts.Count(prompt => string.IsNullOrWhiteSpace(prompt.Answer));
}

/// <summary>The composed draft.</summary>
/// <param name="Title">The document title.</param>
/// <param name="Author">The author's name, if given.</param>
/// <param name="Basis">What the draft was generated from, one fact per line.</param>
/// <param name="Sections">Every section, including those the author left out.</param>
/// <param name="IncludeSuggestions">Whether unreviewed suggestions are exported.</param>
/// <param name="IncludeOpenQuestions">Whether unanswered questions are exported as items still to write.</param>
public sealed record DocumentDraft(
    string Title,
    string Author,
    IReadOnlyList<string> Basis,
    IReadOnlyList<Section> Sections,
    bool IncludeSuggestions,
    bool IncludeOpenQuestions);

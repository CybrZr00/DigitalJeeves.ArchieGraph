using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DigitalJeeves.ArchieGraph.Docs;

/// <summary>The author's choices for one section.</summary>
public sealed class SectionChoice
{
    /// <summary>Whether the section is exported; <c>null</c> keeps the default.</summary>
    public bool? Included { get; set; }

    /// <summary>The author's own text.</summary>
    public string? Notes { get; set; }

    /// <summary>Answers by prompt id.</summary>
    public SortedDictionary<string, string> Answers { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>The author's decision about one suggested statement.</summary>
public sealed class ItemChoice
{
    /// <summary>Accepted, dropped or still open.</summary>
    public DraftStatus Status { get; set; }

    /// <summary>The author's wording, <c>null</c> to keep the suggested one.</summary>
    public string? Text { get; set; }
}

/// <summary>A statement the author added.</summary>
public sealed class OwnItem
{
    /// <summary>The section it belongs to.</summary>
    public string Section { get; set; } = "";

    /// <summary>A stable id.</summary>
    public string Id { get; set; } = "";

    /// <summary>The statement.</summary>
    public string Text { get; set; } = "";
}

/// <summary>
/// Everything the author wrote or decided. It is kept in <c>docs/docstudio.json</c>, apart from the
/// scan, so regenerating the draft never loses it and it can be committed.
/// </summary>
public sealed class DocProject
{
    /// <summary>The file, relative to the repository root.</summary>
    public const string RelativePath = "docs/docstudio.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>The document title; <c>null</c> uses the repository's name.</summary>
    public string? Title { get; set; }

    /// <summary>The author's name.</summary>
    public string? Author { get; set; }

    /// <summary>Whether unreviewed suggestions are exported, marked as drafts.</summary>
    public bool IncludeSuggestions { get; set; } = true;

    /// <summary>Whether unanswered questions are exported as items still to write.</summary>
    public bool IncludeOpenQuestions { get; set; } = true;

    /// <summary>Whether test projects appear in the overview table and the architecture diagram.</summary>
    public bool IncludeTestProjects { get; set; }

    /// <summary>Repository-relative project files left out of the document.</summary>
    public List<string> ExcludedProjects { get; set; } = new();

    /// <summary>Choices by section id.</summary>
    public SortedDictionary<string, SectionChoice> Sections { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Decisions by statement id.</summary>
    public SortedDictionary<string, ItemChoice> Items { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Statements the author added.</summary>
    public List<OwnItem> OwnItems { get; set; } = new();

    /// <summary>The entry points whose flows are drawn; <c>null</c> picks them automatically.</summary>
    public List<string>? Flows { get; set; }

    /// <summary>Extra types to show as class diagrams.</summary>
    public List<string> ClassDiagrams { get; set; } = new();

    /// <summary>Reads the file, or returns an empty project when there isn't one.</summary>
    /// <exception cref="InvalidDataException">The file exists and cannot be read as choices.</exception>
    public static DocProject Load(string root)
    {
        string path = FullPath(root);
        return File.Exists(path) ? Parse(File.ReadAllText(path)) : new DocProject();
    }

    /// <summary>Reads choices from JSON.</summary>
    /// <exception cref="InvalidDataException">The text is not valid.</exception>
    public static DocProject Parse(string json)
    {
        try
        {
            DocProject project = JsonSerializer.Deserialize<DocProject>(json, Options) ?? new DocProject();
            project.ExcludedProjects ??= new();
            project.Sections ??= new(StringComparer.Ordinal);
            project.Items ??= new(StringComparer.Ordinal);
            project.OwnItems ??= new();
            project.ClassDiagrams ??= new();
            foreach (SectionChoice choice in project.Sections.Values)
            {
                choice.Answers ??= new(StringComparer.Ordinal);
            }

            return project;
        }
        catch (JsonException exception)
        {
            // Never carry on with an empty project: saving it would overwrite the author's writing.
            throw new InvalidDataException(
                RelativePath + " could not be read, so nothing was changed: " + exception.Message, exception);
        }
    }

    /// <summary>The JSON written by <see cref="Save"/>.</summary>
    public string Serialize()
    {
        return JsonSerializer.Serialize(this, Options).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    /// <summary>Writes the file, replacing it in one step so a failure cannot leave half of it.</summary>
    public void Save(string root)
    {
        string path = FullPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, Serialize(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>The choices for a section, created on first use.</summary>
    public SectionChoice Section(string id)
    {
        if (!Sections.TryGetValue(id, out SectionChoice? choice))
        {
            Sections[id] = choice = new SectionChoice();
        }

        return choice;
    }

    private static string FullPath(string root)
    {
        return Path.Combine(root, RelativePath.Replace('/', Path.DirectorySeparatorChar));
    }
}

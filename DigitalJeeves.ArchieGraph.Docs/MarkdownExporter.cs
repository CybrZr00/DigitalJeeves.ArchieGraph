using System.Text;

namespace DigitalJeeves.ArchieGraph.Docs;

/// <summary>
/// Writes the document as GitHub-flavoured Markdown with Mermaid blocks, which GitHub and Azure
/// DevOps draw. Text from the repository is escaped; the author's own text is left as written, so
/// they can use Markdown in it.
/// </summary>
public static class MarkdownExporter
{
    /// <summary>Renders the document.</summary>
    public static string Render(DocumentDraft document, string? dated = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        StringBuilder text = new();
        text.Append("# ").Append(Escape(document.Title)).Append("\n\n");
        foreach (string line in new[] { document.Author, dated ?? "" }
            .Concat(document.Basis)
            .Where(line => line.Length > 0))
        {
            text.Append(Escape(line)).Append("  \n");
        }

        foreach (Section section in HtmlExporter.Exported(document))
        {
            Write(text, document, section);
        }

        return text.ToString().TrimEnd() + "\n";
    }

    /// <summary>Escapes text so that Markdown shows it as it is.</summary>
    public static string Escape(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        StringBuilder escaped = new(value.Length);
        foreach (char character in value)
        {
            escaped.Append(character switch
            {
                '<' => "&lt;",
                '>' => "&gt;",
                '&' => "&amp;",
                '\\' or '`' or '*' or '_' or '[' or ']' or '|' or '#' or '~' => "\\" + character,
                '\r' => "",
                '\n' => " ",
                _ => character.ToString(),
            });
        }

        return escaped.ToString();
    }

    private static void Write(StringBuilder text, DocumentDraft document, Section section)
    {
        text.Append("\n## ").Append(Escape(section.Title)).Append("\n\n");
        if (!string.IsNullOrWhiteSpace(section.Notes))
        {
            text.Append(section.Notes.Trim()).Append("\n\n");
        }

        foreach (Prompt prompt in section.Prompts.Where(prompt => !string.IsNullOrWhiteSpace(prompt.Answer)))
        {
            text.Append("**").Append(Escape(prompt.Question)).Append("**\n\n").Append(prompt.Answer.Trim()).Append("\n\n");
        }

        IReadOnlyList<DraftItem> items = HtmlExporter.Shown(document, section);
        if (items.Count > 0)
        {
            for (int index = 0; index < items.Count; index++)
            {
                DraftItem item = items[index];
                text.Append(index + 1).Append(". ")
                    .Append(item.Authored ? item.Text.ReplaceLineEndings(" ") : Escape(item.Text))
                    .Append(item.Status == DraftStatus.Suggested ? " _(draft)_" : "")
                    .Append(" <sub>").Append(Escape(item.Evidence)).Append("</sub>\n");
            }

            text.Append('\n');
        }

        foreach (Block block in section.Blocks)
        {
            switch (block)
            {
                case SubHeading heading:
                    text.Append("### ").Append(Escape(heading.Text)).Append("\n\n");
                    break;

                case Paragraph paragraph:
                    text.Append(Escape(paragraph.Text)).Append("\n\n");
                    break;

                case Warning warning:
                    text.Append("> **Warning:** ").Append(Escape(warning.Text)).Append("\n\n");
                    break;

                case ListBlock list:
                    for (int index = 0; index < list.Items.Count; index++)
                    {
                        text.Append(list.Numbered ? (index + 1) + ". " : "- ").Append(Escape(list.Items[index])).Append('\n');
                    }

                    text.Append('\n');
                    break;

                case TableBlock table:
                    text.Append("| ").Append(string.Join(" | ", table.Headers.Select(Escape))).Append(" |\n");
                    text.Append('|').Append(string.Concat(table.Headers.Select(_ => " --- |"))).Append('\n');
                    foreach (IReadOnlyList<string> row in table.Rows)
                    {
                        text.Append("| ").Append(string.Join(" | ", row.Select(Escape))).Append(" |\n");
                    }

                    text.Append('\n');
                    break;

                case DiagramBlock diagram:
                    text.Append("```mermaid\n").Append(diagram.Diagram.Source.TrimEnd('\n')).Append("\n```\n\n")
                        .Append('_').Append(Escape(diagram.Diagram.Caption)).Append("_\n\n");
                    break;
            }
        }

        List<Prompt> open = section.Prompts.Where(prompt => string.IsNullOrWhiteSpace(prompt.Answer)).ToList();
        if (open.Count > 0 && document.IncludeOpenQuestions)
        {
            text.Append("**Still to write**\n\n");
            foreach (Prompt prompt in open)
            {
                text.Append("- [ ] ").Append(Escape(prompt.Question)).Append('\n');
            }

            text.Append('\n');
        }
    }
}

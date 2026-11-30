using System.Globalization;
using System.Net;
using System.Text;

namespace DigitalJeeves.ArchieGraph.Docs;

/// <summary>How the diagrams get into an HTML page.</summary>
public sealed record HtmlOptions
{
    /// <summary>
    /// Diagrams already drawn, by diagram id. A page with every diagram drawn needs no script to
    /// show them.
    /// </summary>
    public IReadOnlyDictionary<string, string> Drawn { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Where the page loads Mermaid from, for diagrams not in <see cref="Drawn"/>. <c>null</c> puts the
    /// whole library inside the page, which is what a file to be sent to someone needs.
    /// </summary>
    public string? MermaidUrl { get; init; }

    /// <summary>A date line for the heading, supplied by the caller so the output stays repeatable.</summary>
    public string? Dated { get; init; }

    /// <summary>Whether the page shows review marks and the questions still open, as a working preview.</summary>
    public bool Preview { get; init; }

    /// <summary>Only this section, or <c>null</c> for the whole document.</summary>
    public string? OnlySection { get; init; }
}

/// <summary>
/// Writes the document as one HTML page with nothing fetched from anywhere. Every string from the
/// repository or the author is escaped.
/// </summary>
public static class HtmlExporter
{
    /// <summary>The bundled Mermaid library's source.</summary>
    public static string MermaidScript() => Bundled("mermaid.min.js");

    /// <summary>The licence that has to accompany every copy of the bundled library.</summary>
    public static string MermaidLicence() => Bundled("mermaid.LICENSE");

    private static string Bundled(string name)
    {
        using Stream stream = typeof(HtmlExporter).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException("the bundled " + name + " is missing from this build");
        using StreamReader reader = new(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>The sections an export contains, in order.</summary>
    public static IReadOnlyList<Section> Exported(DocumentDraft document, HtmlOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Sections
            .Where(section => options?.OnlySection == null ? section.Included : section.Id == options.OnlySection)
            .ToList();
    }

    /// <summary>The statements of a section an export shows.</summary>
    public static IReadOnlyList<DraftItem> Shown(DocumentDraft document, Section section)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(section);
        return section.Items
            .Where(item => item.Status == DraftStatus.Confirmed
                || (item.Status == DraftStatus.Suggested && document.IncludeSuggestions))
            .OrderBy(item => item.Status != DraftStatus.Confirmed)
            .ToList();
    }

    /// <summary>Renders the page.</summary>
    public static string Render(DocumentDraft document, HtmlOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        options ??= new HtmlOptions();
        IReadOnlyList<Section> sections = Exported(document, options);
        bool whole = options.OnlySection == null;

        StringBuilder page = new();
        page.Append("<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n")
            .Append("<title>").Append(Text(document.Title)).Append("</title>\n<style>\n").Append(Style)
            .Append("</style>\n</head>\n<body>\n");

        if (whole)
        {
            page.Append("<nav>\n<input id=\"find\" type=\"search\" placeholder=\"Search\" aria-label=\"Search the document\">\n<ol>\n");
            foreach (Section section in sections)
            {
                page.Append("<li><a href=\"#").Append(section.Id).Append("\">").Append(Text(section.Title)).Append("</a></li>\n");
            }

            page.Append("</ol>\n</nav>\n");
        }

        page.Append("<main>\n");
        if (whole)
        {
            page.Append("<header>\n<h1>").Append(Text(document.Title)).Append("</h1>\n");
            List<string> lines = new();
            if (document.Author.Length > 0)
            {
                lines.Add(document.Author);
            }

            if (options.Dated != null)
            {
                lines.Add(options.Dated);
            }

            lines.AddRange(document.Basis);
            page.Append("<p class=\"basis\">").Append(string.Join("<br>", lines.Select(Text))).Append("</p>\n</header>\n");
        }

        foreach (Section section in sections)
        {
            Write(page, document, section, options);
        }

        page.Append("</main>\n");
        Scripts(page, sections, options, whole);
        page.Append("</body>\n</html>\n");
        return page.ToString();
    }

    private static void Write(StringBuilder page, DocumentDraft document, Section section, HtmlOptions options)
    {
        page.Append("<section id=\"").Append(section.Id).Append("\">\n<h2>").Append(Text(section.Title)).Append("</h2>\n");

        if (!string.IsNullOrWhiteSpace(section.Notes))
        {
            Paragraphs(page, section.Notes, "authored");
        }

        foreach (Prompt prompt in section.Prompts)
        {
            if (!string.IsNullOrWhiteSpace(prompt.Answer))
            {
                page.Append("<h3 class=\"question\">").Append(Text(prompt.Question)).Append("</h3>\n");
                Paragraphs(page, prompt.Answer, "authored");
            }
        }

        IReadOnlyList<DraftItem> items = Shown(document, section);
        if (items.Count > 0)
        {
            page.Append("<table class=\"statements\">\n<colgroup><col style=\"width:6%\"><col style=\"width:62%\"><col style=\"width:32%\"></colgroup>\n")
                .Append("<thead><tr><th>#</th><th>Statement</th><th>Basis</th></tr></thead>\n<tbody>\n");
            for (int index = 0; index < items.Count; index++)
            {
                DraftItem item = items[index];
                page.Append("<tr><td>").Append(index + 1).Append("</td><td>").Append(Text(item.Text));
                if (item.Status == DraftStatus.Suggested)
                {
                    page.Append(" <span class=\"draft\">draft</span>");
                }

                page.Append("</td><td class=\"evidence\">").Append(Text(item.Evidence)).Append("</td></tr>\n");
            }

            page.Append("</tbody>\n</table>\n");
        }

        foreach (Block block in section.Blocks)
        {
            Write(page, block, options);
        }

        List<Prompt> open = section.Prompts.Where(prompt => string.IsNullOrWhiteSpace(prompt.Answer)).ToList();
        if (open.Count > 0 && (document.IncludeOpenQuestions || options.Preview))
        {
            page.Append("<aside class=\"todo\">\n<strong>Still to write</strong>\n<ul>\n");
            foreach (Prompt prompt in open)
            {
                page.Append("<li>").Append(Text(prompt.Question)).Append("</li>\n");
            }

            page.Append("</ul>\n</aside>\n");
        }

        page.Append("</section>\n");
    }

    private static void Write(StringBuilder page, Block block, HtmlOptions options)
    {
        switch (block)
        {
            case SubHeading heading:
                page.Append("<h3>").Append(Text(heading.Text)).Append("</h3>\n");
                break;

            case Paragraph paragraph:
                page.Append("<p>").Append(Text(paragraph.Text)).Append("</p>\n");
                break;

            case Warning warning:
                page.Append("<aside class=\"warning\">").Append(Text(warning.Text)).Append("</aside>\n");
                break;

            case ListBlock list:
                string tag = list.Numbered ? "ol" : "ul";
                page.Append('<').Append(tag).Append(">\n");
                foreach (string item in list.Items)
                {
                    page.Append("<li>").Append(Text(item)).Append("</li>\n");
                }

                page.Append("</").Append(tag).Append(">\n");
                break;

            case TableBlock table:
                page.Append("<div class=\"scroll\"><table>\n<colgroup>");
                foreach (double width in ColumnWidths(table))
                {
                    page.Append("<col style=\"width:").Append(width.ToString("0.#", CultureInfo.InvariantCulture)).Append("%\">");
                }

                page.Append("</colgroup>\n<thead><tr>");
                foreach (string header in table.Headers)
                {
                    page.Append("<th>").Append(Text(header)).Append("</th>");
                }

                page.Append("</tr></thead>\n<tbody>\n");
                foreach (IReadOnlyList<string> row in table.Rows)
                {
                    page.Append("<tr>");
                    foreach (string cell in row)
                    {
                        page.Append("<td>").Append(Text(cell)).Append("</td>");
                    }

                    page.Append("</tr>\n");
                }

                page.Append("</tbody>\n</table></div>\n");
                break;

            case DiagramBlock diagram:
                page.Append("<figure data-diagram=\"").Append(Text(diagram.Id)).Append("\">\n");
                if (options.Drawn.TryGetValue(diagram.Id, out string? drawn))
                {
                    page.Append("<div class=\"drawing\">").Append(drawn).Append("</div>\n");
                }
                else
                {
                    page.Append("<pre class=\"diagram\">").Append(Text(diagram.Diagram.Source)).Append("</pre>\n");
                }

                page.Append("<figcaption>").Append(Text(diagram.Diagram.Caption)).Append("</figcaption>\n</figure>\n");
                break;
        }
    }

    /// <summary>
    /// Column widths in percent, in proportion to what each column typically holds. Fixed widths keep
    /// a table of long names and paths inside the printed page.
    /// </summary>
    private static IEnumerable<double> ColumnWidths(TableBlock table)
    {
        List<double> weights = table.Headers.Select((header, column) =>
        {
            double typical = table.Rows.Count == 0
                ? 0
                : table.Rows.Average(row => column < row.Count ? Math.Min(row[column].Length, 80) : 0);

            // Never so narrow that the heading, or a short word such as "Background", has to break.
            int word = table.Rows
                .SelectMany(row => column < row.Count ? row[column].Split(' ') : [])
                .Select(part => part.Length)
                .DefaultIfEmpty(0)
                .Max();
            return Math.Clamp(typical, Math.Max(header.Length + 3, Math.Min(word, 12) + 2), 55);
        }).ToList();
        double total = weights.Sum();
        return weights.Select(weight => 100 * weight / total);
    }

    private static void Paragraphs(StringBuilder page, string text, string style)
    {
        foreach (string paragraph in text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            page.Append("<p class=\"").Append(style).Append("\">")
                .Append(Text(paragraph.Trim()).Replace("\n", "<br>", StringComparison.Ordinal))
                .Append("</p>\n");
        }
    }

    private static void Scripts(StringBuilder page, IReadOnlyList<Section> sections, HtmlOptions options, bool whole)
    {
        if (whole)
        {
            page.Append("<script>\n").Append(SearchScript).Append("</script>\n");
        }

        bool undrawn = sections.SelectMany(section => section.Blocks).OfType<DiagramBlock>()
            .Any(diagram => !options.Drawn.ContainsKey(diagram.Id));
        if (!undrawn)
        {
            return;
        }

        if (options.MermaidUrl == null)
        {
            // The page is now a copy of the library, so its licence goes in with it.
            page.Append("<script>\n/*!\nMermaid\n\n")
                .Append(MermaidLicence().ReplaceLineEndings("\n").Replace("*/", "* /", StringComparison.Ordinal).TrimEnd())
                .Append("\n*/\n").Append(MermaidScript()).Append("\n</script>\n");
        }
        else
        {
            page.Append("<script src=\"").Append(Text(options.MermaidUrl)).Append("\"></script>\n");
        }

        page.Append("<script>\n").Append(DrawScript).Append("</script>\n");
    }

    private static string Text(string value) => WebUtility.HtmlEncode(value);

    private const string SearchScript = """
        (function () {
          var box = document.getElementById('find');
          if (!box) { return; }
          box.addEventListener('input', function () {
            var wanted = box.value.trim().toLowerCase();
            document.querySelectorAll('main section').forEach(function (section) {
              var heading = section.querySelector('h2').textContent.toLowerCase();
              var rows = section.querySelectorAll('tbody tr');
              var anyRow = false;
              rows.forEach(function (row) {
                var hit = !wanted || heading.indexOf(wanted) >= 0 || row.textContent.toLowerCase().indexOf(wanted) >= 0;
                row.hidden = !hit;
                anyRow = anyRow || hit;
              });
              section.hidden = !!wanted && !anyRow && section.textContent.toLowerCase().indexOf(wanted) < 0;
            });
          });
        })();

        """;

    // Draws each diagram on its own, so that one bad diagram does not blank the rest, then reports to
    // the Docs Studio when the page is open inside it.
    private const string DrawScript = """
        (async function () {
          var drawn = {}, failed = {};
          mermaid.initialize({
            startOnLoad: false, securityLevel: 'strict', theme: 'neutral',
            maxTextSize: 200000, maxEdges: 2000,
            flowchart: { useMaxWidth: true, wrappingWidth: 280 }, sequence: { useMaxWidth: true, wrap: false }
          });
          var figures = document.querySelectorAll('figure[data-diagram]');
          var number = 0;
          for (var figure of figures) {
            var source = figure.querySelector('pre.diagram');
            if (!source) { continue; }
            var id = figure.getAttribute('data-diagram');
            try {
              var result = await mermaid.render('drawing' + (number++), source.textContent);
              var holder = document.createElement('div');
              holder.className = 'drawing';
              holder.innerHTML = result.svg;
              source.replaceWith(holder);
              drawn[id] = holder.innerHTML;
            } catch (error) {
              failed[id] = String(error && error.message ? error.message : error);
              source.classList.add('failed');
              var left = document.getElementById('ddrawing' + (number - 1));
              if (left) { left.remove(); }
            }
          }
          document.body.setAttribute('data-drawn', Object.keys(drawn).length);
          document.body.setAttribute('data-failed', Object.keys(failed).length);
          window.drawing = { drawn: drawn, failed: failed };
          if (window.chrome && window.chrome.webview) {
            window.chrome.webview.postMessage({ type: 'drawn', drawn: drawn, failed: failed });
          }
        })();

        """;

    private const string Style = """
        :root { color-scheme: light; --ink: #1c2330; --muted: #5b6474; --line: #d9dde5; --accent: #22577a; }
        * { box-sizing: border-box; }
        body { margin: 0; display: flex; font: 15px/1.55 "Segoe UI", system-ui, sans-serif; color: var(--ink); background: #fff; }
        nav { position: sticky; top: 0; align-self: flex-start; width: 250px; height: 100vh; overflow: auto; padding: 20px 16px; border-right: 1px solid var(--line); background: #f7f8fa; }
        nav input { width: 100%; padding: 6px 8px; border: 1px solid var(--line); border-radius: 4px; font: inherit; }
        nav ol { padding-left: 20px; }
        nav a { color: var(--accent); text-decoration: none; }
        main { flex: 1; min-width: 0; max-width: 1100px; padding: 24px 40px 60px; }
        h1 { font-size: 28px; margin: 0 0 8px; }
        h2 { font-size: 21px; margin: 36px 0 12px; padding-bottom: 6px; border-bottom: 2px solid var(--accent); }
        h3 { font-size: 16px; margin: 24px 0 8px; }
        h3.question { color: var(--muted); font-weight: 600; font-size: 14px; }
        .basis, .evidence, figcaption { color: var(--muted); font-size: 13px; }
        .scroll { overflow-x: auto; }
        table { border-collapse: collapse; table-layout: fixed; width: 100%; margin: 8px 0 16px; font-size: 14px; }
        th, td { border: 1px solid var(--line); padding: 6px 9px; text-align: left; vertical-align: top; overflow-wrap: anywhere; }
        th { background: #eef2f6; overflow-wrap: break-word; }
        .draft { font-size: 11px; text-transform: uppercase; color: #7a5200; background: #fff1cc; border-radius: 3px; padding: 1px 5px; }
        aside { border-radius: 6px; padding: 10px 14px; margin: 12px 0; }
        aside.warning { background: #fdecea; border: 1px solid #f1b5ae; }
        aside.todo { background: #fff8e6; border: 1px dashed #d8b25a; }
        figure { margin: 14px 0 20px; }
        .drawing { overflow-x: auto; text-align: center; }
        .drawing svg { max-width: 100%; height: auto; }
        pre.diagram { background: #f7f8fa; border: 1px solid var(--line); border-radius: 6px; padding: 10px; overflow-x: auto; font-size: 12px; }
        pre.diagram.failed { border-color: #f1b5ae; }
        [hidden] { display: none !important; }
        @media (max-width: 800px) { body { display: block; } nav { position: static; width: auto; height: auto; } main { padding: 16px; } }
        @media print {
          body { display: block; font-size: 11pt; }
          nav { display: none; }
          main { max-width: none; padding: 0; }
          h2 { break-before: page; margin-top: 0; }
          section:first-of-type h2 { break-before: auto; }
          h2, h3 { break-after: avoid; }
          figure, tr, aside { break-inside: avoid; }
          table { font-size: 9pt; }
          th, td { padding: 3px 5px; }
          .scroll, .drawing { overflow: visible; }
          .drawing svg { max-height: 240mm; }
          * { -webkit-print-color-adjust: exact; print-color-adjust: exact; }
        }

        """;
}

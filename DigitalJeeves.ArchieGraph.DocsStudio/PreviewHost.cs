using System.IO;
using System.Text;
using System.Text.Json;
using DigitalJeeves.ArchieGraph.Docs;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace DigitalJeeves.ArchieGraph.DocsStudio;

/// <summary>Diagrams the browser drew, and those it could not.</summary>
public sealed record DrawnDiagrams(
    IReadOnlyDictionary<string, string> Drawn,
    IReadOnlyDictionary<string, string> Failed);

/// <summary>
/// Shows pages in the embedded browser, collects the diagrams it draws, and prints to PDF. Pages are
/// served from a private folder under an invented host name; nothing else can be navigated to.
/// </summary>
public sealed class PreviewHost : IDisposable
{
    private const string Host = "docs.studio.example";
    private const string Mermaid = "mermaid.min.js";

    private readonly WebView2 _view;
    private readonly string _data;
    private readonly string _pages;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private Task? _ready;
    private int _page;

    /// <summary>Wraps the control. Nothing is started until the first page.</summary>
    public PreviewHost(WebView2 view)
    {
        _view = view;
        _data = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DigitalJeeves", "DocsStudio");
        _pages = Path.Combine(_data, "pages", Environment.ProcessId.ToString());
    }

    /// <summary>The address Mermaid is served from inside the browser.</summary>
    public static string MermaidUrl => Mermaid;

    /// <summary>Shows a page.</summary>
    public async Task ShowAsync(string html)
    {
        await _turn.WaitAsync();
        try
        {
            await NavigateAsync(html);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>Loads a page, waits for its diagrams and returns them.</summary>
    /// <exception cref="TimeoutException">The browser did not finish drawing in time.</exception>
    public async Task<DrawnDiagrams> DrawAsync(string html, TimeSpan timeout)
    {
        await _turn.WaitAsync();
        try
        {
            await ReadyAsync();
            if (!html.Contains("<pre class=\"diagram\">", StringComparison.Ordinal))
            {
                return new DrawnDiagrams(new Dictionary<string, string>(), new Dictionary<string, string>());
            }

            TaskCompletionSource<DrawnDiagrams> drawn = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void Receive(object? sender, CoreWebView2WebMessageReceivedEventArgs message)
            {
                using JsonDocument json = JsonDocument.Parse(message.WebMessageAsJson);
                if (json.RootElement.TryGetProperty("type", out JsonElement type) && type.GetString() == "drawn")
                {
                    drawn.TrySetResult(new DrawnDiagrams(
                        Read(json.RootElement.GetProperty("drawn")),
                        Read(json.RootElement.GetProperty("failed"))));
                }
            }

            _view.CoreWebView2.WebMessageReceived += Receive;
            try
            {
                await NavigateAsync(html);
                return await drawn.Task.WaitAsync(timeout);
            }
            finally
            {
                _view.CoreWebView2.WebMessageReceived -= Receive;
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>Loads a page, whose diagrams are already drawn, and prints it to an A4 PDF.</summary>
    /// <exception cref="IOException">The PDF could not be written.</exception>
    public async Task PrintAsync(string html, string pdfPath)
    {
        await _turn.WaitAsync();
        try
        {
            await NavigateAsync(html);
            CoreWebView2PrintSettings settings = _view.CoreWebView2.Environment.CreatePrintSettings();
            settings.ShouldPrintBackgrounds = true;
            settings.ShouldPrintHeaderAndFooter = false;
            settings.PageWidth = 8.27;
            settings.PageHeight = 11.69;
            settings.MarginTop = settings.MarginBottom = 0.55;
            settings.MarginLeft = settings.MarginRight = 0.5;
            if (!await _view.CoreWebView2.PrintToPdfAsync(pdfPath, settings))
            {
                throw new IOException("The PDF could not be written to " + pdfPath + ". Is it open in another program?");
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_pages))
            {
                Directory.Delete(_pages, recursive: true);
            }
        }
        catch (IOException)
        {
            // The browser can still hold a page for a moment; it is only a temporary copy.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static Dictionary<string, string> Read(JsonElement values)
    {
        return values.EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.GetString() ?? "", StringComparer.Ordinal);
    }

    private Task ReadyAsync() => _ready ??= InitialiseAsync();

    private async Task InitialiseAsync()
    {
        Directory.CreateDirectory(_pages);
        await File.WriteAllTextAsync(
            Path.Combine(_pages, Mermaid), HtmlExporter.MermaidScript(), new UTF8Encoding(false));
        CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(
            null, Path.Combine(_data, "WebView2"));
        await _view.EnsureCoreWebView2Async(environment);
        CoreWebView2 core = _view.CoreWebView2;
        core.SetVirtualHostNameToFolderMapping(Host, _pages, CoreWebView2HostResourceAccessKind.DenyCors);
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.NewWindowRequested += (_, request) => request.Handled = true;
        core.NavigationStarting += (_, request) =>
            request.Cancel = !request.Uri.StartsWith("https://" + Host + "/", StringComparison.OrdinalIgnoreCase)
                && request.Uri != "about:blank";
    }

    private async Task NavigateAsync(string html)
    {
        await ReadyAsync();
        string name = "page" + ++_page + ".html";
        await File.WriteAllTextAsync(Path.Combine(_pages, name), html, new UTF8Encoding(false));

        TaskCompletionSource<bool> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong navigation = 0;
        void Starting(object? sender, CoreWebView2NavigationStartingEventArgs args) => navigation = args.NavigationId;
        void Completed(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.NavigationId == navigation)
            {
                done.TrySetResult(args.IsSuccess);
            }
        }

        _view.CoreWebView2.NavigationStarting += Starting;
        _view.CoreWebView2.NavigationCompleted += Completed;
        try
        {
            _view.CoreWebView2.Navigate("https://" + Host + "/" + name);
            if (!await done.Task.WaitAsync(TimeSpan.FromSeconds(60)))
            {
                throw new IOException("The page could not be shown.");
            }
        }
        finally
        {
            _view.CoreWebView2.NavigationStarting -= Starting;
            _view.CoreWebView2.NavigationCompleted -= Completed;
        }

        // The previous page is no longer needed.
        string old = Path.Combine(_pages, "page" + (_page - 1) + ".html");
        if (File.Exists(old))
        {
            File.Delete(old);
        }
    }
}

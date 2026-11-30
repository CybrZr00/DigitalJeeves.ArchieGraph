using System.IO;
using System.Windows;
using DigitalJeeves.ArchieGraph.Docs;

namespace DigitalJeeves.ArchieGraph.DocsStudio;

/// <summary>What the command line asked for.</summary>
/// <param name="Repository">A repository to open.</param>
/// <param name="Scan">Scan even when there is already a scan.</param>
/// <param name="Exports">Files to write; the extension picks the format.</param>
/// <param name="Exit">Close when done, without showing the window.</param>
/// <param name="Log">A file that receives what happens.</param>
public sealed record StartOptions(
    string? Repository,
    bool Scan,
    string? Config,
    IReadOnlyList<string> Exports,
    bool Exit,
    string? Log)
{
    /// <summary>How to call the application.</summary>
    public const string Usage =
        "DocsStudio [--repo <folder>] [--scan] [--config <repository-relative file>] "
        + "[--export <file.html|file.pdf|file.md>]... [--log <file>] [--exit]";

    /// <summary>Reads the arguments.</summary>
    /// <exception cref="ArgumentException">An argument is unknown or incomplete.</exception>
    public static StartOptions Parse(IReadOnlyList<string> arguments)
    {
        string? repository = null;
        string? config = null;
        string? log = null;
        bool scan = false;
        bool exit = false;
        List<string> exports = new();
        for (int index = 0; index < arguments.Count; index++)
        {
            string Value() => index + 1 < arguments.Count
                ? arguments[++index]
                : throw new ArgumentException(arguments[index] + " needs a value. " + Usage);

            switch (arguments[index])
            {
                case "--repo":
                    repository = Value();
                    break;
                case "--config":
                    config = Value().Replace('\\', '/');
                    scan = true;
                    break;
                case "--export":
                    exports.Add(Path.GetFullPath(Value()));
                    break;
                case "--log":
                    log = Path.GetFullPath(Value());
                    break;
                case "--scan":
                    scan = true;
                    break;
                case "--exit":
                    exit = true;
                    break;
                default:
                    throw new ArgumentException("Unknown argument " + arguments[index] + ". " + Usage);
            }
        }

        if (exit && repository == null)
        {
            throw new ArgumentException("--exit needs --repo. " + Usage);
        }

        return new StartOptions(repository, scan, config, exports, exit, log);
    }
}

/// <summary>The application.</summary>
public partial class App : Application
{
    /// <inheritdoc />
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        StartOptions options;
        try
        {
            options = StartOptions.Parse(e.Args);
        }
        catch (ArgumentException exception)
        {
            MessageBox.Show(exception.Message, "Docs Studio");
            Shutdown(2);
            return;
        }

        MainWindow window = new(options);
        MainWindow = window;
        if (options.Exit)
        {
            // The browser needs a real window to draw in, so it is shown where no one can see it.
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000;
            window.Top = -20000;
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
        }

        window.Show();
    }
}

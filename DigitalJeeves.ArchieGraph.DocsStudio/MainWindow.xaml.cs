using System.ComponentModel;
using System.IO;
using System.Windows;
using DigitalJeeves.ArchieGraph.Docs;

namespace DigitalJeeves.ArchieGraph.DocsStudio;

/// <summary>The main window. Behaviour lives in <see cref="MainViewModel"/>.</summary>
public partial class MainWindow : Window
{
    private const int MaximumLogLength = 400_000;

    private readonly StartOptions _options;
    private readonly PreviewHost _preview;
    private readonly MainViewModel _model;
    private StreamWriter? _log;

    /// <summary>Creates the window.</summary>
    public MainWindow(StartOptions options)
    {
        _options = options;
        InitializeComponent();
        _preview = new PreviewHost(Browser);
        _model = new MainViewModel(_preview);
        _model.Logged += Append;
        DataContext = _model;
        Loaded += Start;
    }

    /// <inheritdoc />
    protected override void OnClosing(CancelEventArgs e)
    {
        // A text box that commits on losing focus has to lose it before the last save.
        System.Windows.Input.Keyboard.ClearFocus();
        _model.CancelCommand.Execute(null);
        _model.RememberConfig();
        _model.SaveNow();
        base.OnClosing(e);
    }

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        Browser.Dispose();
        _preview.Dispose();
        _log?.Dispose();
        base.OnClosed(e);
    }

    private async void Start(object sender, RoutedEventArgs e)
    {
        int exitCode = 0;
        try
        {
            if (_options.Log != null)
            {
                _log = new StreamWriter(_options.Log) { AutoFlush = true };
            }

            _model.Remembers = !_options.Exit;
            await _model.ShowWelcomeAsync();
            if (_options.Repository == null)
            {
                // Pick up where the author left off, without starting a scan they didn't ask for.
                string? last = AppSettings.Load().LastRepository;
                if (last != null && Directory.Exists(last) && RepositorySnapshot.HasScan(last))
                {
                    await _model.OpenAsync(last, scanIfNeeded: false);
                }
            }
            else
            {
                await _model.OpenAsync(_options.Repository, scanIfNeeded: !_options.Scan, _options.Config);
                if (_options.Scan)
                {
                    await _model.ScanAsync();
                }

                if (_options.Exports.Count > 0 && !_model.HasDocument)
                {
                    throw new InvalidOperationException("Nothing was exported: " + _model.Status);
                }

                foreach (string path in _options.Exports)
                {
                    await _model.ExportAsync(path);
                    Append(_model.Status);
                }

                if (_options.Exit && !_model.HasDocument)
                {
                    throw new InvalidOperationException(_model.Status);
                }
            }
        }
        catch (Exception exception)
        {
            exitCode = 1;
            _model.Report(exception);
        }

        if (_options.Exit)
        {
            Application.Current.Shutdown(exitCode);
        }
    }

    private void Keep_Click(object sender, RoutedEventArgs e) => Decide(sender, DraftStatus.Confirmed);

    private void Drop_Click(object sender, RoutedEventArgs e) => Decide(sender, DraftStatus.Rejected);

    private static void Decide(object sender, DraftStatus status)
    {
        if (((FrameworkElement)sender).DataContext is ItemViewModel item)
        {
            item.Status = status;
        }
    }

    private void Append(string line)
    {
        _log?.WriteLine(line);
        if (LogBox.Text.Length > MaximumLogLength)
        {
            LogBox.Text = LogBox.Text[^(MaximumLogLength / 2)..];
        }

        LogBox.AppendText(line + Environment.NewLine);
        LogBox.ScrollToEnd();
    }
}

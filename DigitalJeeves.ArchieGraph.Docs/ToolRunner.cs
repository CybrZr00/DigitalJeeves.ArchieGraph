using System.Diagnostics;
using System.Text;

namespace DigitalJeeves.ArchieGraph.Docs;

/// <summary>How a scan ended.</summary>
/// <param name="Succeeded">Whether the tool wrote a map and facts.</param>
/// <param name="ExitCode">The tool's exit code, -1 when it never ran or was stopped.</param>
/// <param name="Output">Everything it printed.</param>
public sealed record ScanResult(bool Succeeded, int ExitCode, string Output);

/// <summary>
/// Runs the codegraph tool as a separate process, so MSBuild and Roslyn never load in the caller and
/// the repository's build logic runs outside it.
/// </summary>
public sealed class ToolRunner
{
    private const string ToolFile = "DigitalJeeves.ArchieGraph.dll";

    private readonly string _program;
    private readonly string[] _leading;

    /// <summary>Runs <paramref name="program"/> with <paramref name="leading"/> before the tool's own arguments.</summary>
    public ToolRunner(string program, params string[] leading)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(program);
        ArgumentNullException.ThrowIfNull(leading);
        _program = program;
        _leading = leading;
    }

    /// <summary>Longer than this and the scan is stopped.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>What will be run, for messages.</summary>
    public string Description => string.Join(' ', _leading.Prepend(_program));

    /// <summary>
    /// The copy of the tool shipped beside the application, or the <c>codegraph</c> command on the
    /// path when there isn't one.
    /// </summary>
    public static ToolRunner Locate(string applicationDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);
        string bundled = Path.Combine(applicationDirectory, "tool", ToolFile);
        return File.Exists(bundled) ? new ToolRunner("dotnet", bundled) : new ToolRunner("codegraph");
    }

    /// <summary>The arguments of a scan.</summary>
    public static IReadOnlyList<string> ScanArguments(string? configPath)
    {
        List<string> arguments =
        [
            "facts",
            "--out", RepositorySnapshot.FactsPath,
            "--map-out", RepositorySnapshot.MapPath,
        ];
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            arguments.Add("--config");
            arguments.Add(configPath);
        }

        return arguments;
    }

    /// <summary>Scans a repository, writing its map and facts under <c>.codegraph/</c>.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="configPath">A repository-relative configuration file, or <c>null</c>.</param>
    /// <param name="progress">Receives each line as the tool prints it.</param>
    /// <param name="cancel">Stops the tool and everything it started.</param>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    public async Task<ScanResult> ScanAsync(
        string root,
        string? configPath = null,
        IProgress<string>? progress = null,
        CancellationToken cancel = default)
    {
        ScanResult result = await RunAsync(root, ScanArguments(configPath), progress, cancel).ConfigureAwait(false);
        if (result.Succeeded && !RepositorySnapshot.HasScan(root))
        {
            return result with { Succeeded = false, Output = result.Output + "\nThe tool reported success but wrote no scan." };
        }

        // A tool from before 'facts' existed answers with a usage error.
        return result.Output.Contains("unknown command 'facts'", StringComparison.Ordinal)
            || result.Output.Contains("unknown option '--map-out'", StringComparison.Ordinal)
            ? result with { Output = result.Output + "\nThis codegraph is too old for Docs Studio: update it to 1.3.0 or later." }
            : result;
    }

    /// <summary>Runs the tool in a directory.</summary>
    public async Task<ScanResult> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        IProgress<string>? progress = null,
        CancellationToken cancel = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(arguments);
        cancel.ThrowIfCancellationRequested();

        ProcessStartInfo start = new(_program)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string argument in _leading.Concat(arguments))
        {
            start.ArgumentList.Add(argument);
        }

        // Whatever started this process may point MSBuild somewhere else; the tool must find its own.
        start.Environment.Remove("MSBUILD_EXE_PATH");
        start.Environment.Remove("MSBuildSDKsPath");
        start.Environment.Remove("MSBuildExtensionsPath");

        // Reading a repository must never lead the .NET SDK to install workload packs.
        start.Environment["DOTNET_SKIP_WORKLOAD_INTEGRITY_CHECK"] = "true";

        // Build helpers that outlive the scan would keep its output open and hold files in the repository.
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        StringBuilder output = new();
        object gate = new();
        void Take(string? line)
        {
            if (line == null)
            {
                return;
            }

            lock (gate)
            {
                output.Append(line).Append('\n');
            }

            progress?.Report(line);
        }

        using Process process = new() { StartInfo = start, EnableRaisingEvents = true };
        TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        process.Exited += (_, _) => exited.TrySetResult();
        process.OutputDataReceived += (_, data) => Take(data.Data);
        process.ErrorDataReceived += (_, data) => Take(data.Data);
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            return new ScanResult(false, -1,
                "Could not start '" + _program + "': " + exception.Message
                + "\nInstall the .NET 10 SDK, or the codegraph tool, and try again.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // Stops the tool during Cancel() itself: an application that is closing may not run another line.
        using CancellationTokenRegistration stopAtOnce = cancel.Register(() => Stop(process));
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(Timeout);
        try
        {
            await exited.Task.WaitAsync(limit.Token).ConfigureAwait(false);

            // Read the rest of the output, but don't wait on anything that inherited the pipes.
            await Task.WhenAny(process.WaitForExitAsync(limit.Token), Task.Delay(TimeSpan.FromSeconds(5), limit.Token))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Stop(process);
            cancel.ThrowIfCancellationRequested();
            Take("The scan was stopped after " + Timeout.TotalMinutes.ToString("0.#") + " minutes.");
            lock (gate)
            {
                return new ScanResult(false, -1, output.ToString());
            }
        }

        lock (gate)
        {
            return new ScanResult(process.ExitCode == 0, process.ExitCode, output.ToString());
        }
    }

    private static void Stop(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It ended by itself between the check and the kill.
        }
    }
}

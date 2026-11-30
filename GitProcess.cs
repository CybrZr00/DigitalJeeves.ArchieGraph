/*
 * Copyright (c) 2026 Leo Burbridge and Mark Perry
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */
using System.Diagnostics;
using System.Text;

namespace DigitalJeeves.ArchieGraph;

/// <summary>The exit code and captured streams of one git invocation.</summary>
/// <param name="ExitCode">The process exit code; 0 on success.</param>
/// <param name="Output">Everything git wrote to standard output, decoded as UTF-8.</param>
/// <param name="Error">Everything git wrote to standard error, decoded as UTF-8.</param>
public sealed record GitProcessResult(int ExitCode, string Output, string Error);

/// <summary>
/// The one way this tool launches git: no shell, <see cref="System.Diagnostics.ProcessStartInfo.ArgumentList"/>
/// for arguments, UTF-8 on both streams, and <c>GIT_OPTIONAL_LOCKS=0</c> so a read-only command never
/// takes <c>index.lock</c> or refreshes the index as a side effect.
/// </summary>
/// <remarks>
/// <para>
/// This file holds no Roslyn, so it is linked into the test project alongside
/// <see cref="GitBlobs"/>, <see cref="SourceScope"/> and <see cref="ProjectDiscovery"/>.
/// </para>
/// <para>
/// It exists so the git conventions above have exactly one home. <see cref="GitBlobs"/> and
/// <see cref="ProjectDiscovery"/> both need to run git, and two copies of this process launch would
/// drift apart (one of them would eventually forget <c>GIT_OPTIONAL_LOCKS</c>), with the discovery
/// tests exercising a second code path that production never takes.
/// </para>
/// <para>
/// The caller decides what a non-zero exit code means, because the right message differs per
/// command (<c>git ls-files failed</c>, <c>git ls-tree HEAD failed</c>). Only an inability to start
/// git at all is thrown from here.
/// </para>
/// </remarks>
public static class GitProcess
{
    /// <summary>Runs git in <paramref name="workingDirectory"/> and returns its exit code and streams.</summary>
    /// <param name="workingDirectory">The absolute directory to run in, normally the repository root.</param>
    /// <param name="arguments">The arguments, passed verbatim: no shell, no quoting, no word splitting.</param>
    /// <returns>The exit code and the captured UTF-8 output of both streams.</returns>
    /// <exception cref="ArgumentException"><paramref name="workingDirectory"/> is null or blank.</exception>
    /// <exception cref="GitBlobs.GitException">git could not be started: it is not on <c>PATH</c>.</exception>
    public static GitProcessResult Run(string workingDirectory, params string[] arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(arguments);

        ProcessStartInfo startInfo = new("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        // ArgumentList, never a command line string: a path with a space, a quote or $(...) has to
        // reach git as one literal argument, and no shell may see it at all.
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        // Read-only commands: never take index.lock or refresh the index as a side effect.
        startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception)
        {
            throw new GitBlobs.GitException("git could not be started: " + exception.Message);
        }

        if (process == null)
        {
            throw new GitBlobs.GitException("git could not be started");
        }

        using (process)
        {
            Task<string> standardOutput = process.StandardOutput.ReadToEndAsync();
            Task<string> standardError = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            return new GitProcessResult(
                process.ExitCode,
                standardOutput.GetAwaiter().GetResult(),
                standardError.GetAwaiter().GetResult());
        }
    }

    /// <summary>Returns the non-empty records of a NUL-separated git output, in the order git printed them.</summary>
    /// <param name="output">The captured output of a <c>-z</c> command.</param>
    /// <returns>The records, without the trailing NUL and without empty entries.</returns>
    /// <remarks>
    /// NUL-separated output is what makes a path with a space, a quote or a newline in it safe to
    /// parse; splitting on newlines would corrupt such a path silently.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="output"/> is null.</exception>
    public static IReadOnlyList<string> SplitNul(string output)
    {
        ArgumentNullException.ThrowIfNull(output);

        List<string> records = new();
        int start = 0;
        while (start <= output.Length)
        {
            int end = output.IndexOf('\0', start);
            if (end < 0)
            {
                end = output.Length;
            }

            if (end > start)
            {
                // A record is copied verbatim: a path with a newline in it must survive unchanged.
                records.Add(output[start..end]);
            }

            start = end + 1;
        }

        return records;
    }
}

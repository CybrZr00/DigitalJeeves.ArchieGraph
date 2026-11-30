using System.Diagnostics;
using System.Text;

namespace DigitalJeeves.ArchieGraph.Tests.TestSupport;

/// <summary>
/// A throwaway git repository under the temp directory, deleted on dispose. Git runs without a
/// shell, with local identity and line-ending settings, so the user's global configuration
/// (autocrlf, signing, hooks) cannot change what the tests see.
/// </summary>
internal sealed class TempGitRepository : IDisposable
{
    /// <summary>Creates the directory and, unless <paramref name="initialize"/> is false, runs <c>git init</c>.</summary>
    public TempGitRepository(bool initialize = true)
    {
        Name = "repo-" + Guid.NewGuid().ToString("N");
        Root = Path.Combine(Path.GetTempPath(), "archiegraph-tests", Name);
        Directory.CreateDirectory(Root);

        if (initialize)
        {
            Git("init", "--quiet");
            Git("config", "user.name", "ArchieGraph Tests");
            Git("config", "user.email", "tests@archiegraph.invalid");
            Git("config", "core.autocrlf", "false");
            Git("config", "core.safecrlf", "false");
            Git("config", "commit.gpgsign", "false");
            Git("config", "core.hooksPath", ".git/no-hooks");
        }
    }

    /// <summary>The unique directory name, the last segment of <see cref="Root"/>.</summary>
    public string Name { get; }

    /// <summary>The absolute repository root, with native separators.</summary>
    public string Root { get; }

    /// <summary>Returns the absolute path of a repository-relative, slash-separated path.</summary>
    public string PathOf(string relativePath)
    {
        return Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>Writes <paramref name="text"/> exactly as given (UTF-8, no BOM), creating directories.</summary>
    public string Write(string relativePath, string text)
    {
        string path = PathOf(relativePath);
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    /// <summary>Deletes a file from the working tree only.</summary>
    public void Delete(string relativePath)
    {
        File.Delete(PathOf(relativePath));
    }

    /// <summary>Stages the given paths, or everything when none are given.</summary>
    public void Add(params string[] relativePaths)
    {
        if (relativePaths.Length == 0)
        {
            Git("add", "--all");
            return;
        }

        Git(new[] { "add", "--" }.Concat(relativePaths).ToArray());
    }

    /// <summary>Commits the index.</summary>
    public void Commit(string message)
    {
        Git("commit", "--quiet", "--no-verify", "-m", message);
    }

    /// <summary>Runs git in <see cref="Root"/> and returns its standard output.</summary>
    /// <exception cref="InvalidOperationException">git exited with a non-zero code.</exception>
    public string Git(params string[] arguments)
    {
        ProcessStartInfo startInfo = new("git")
        {
            WorkingDirectory = Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("git could not be started");
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                "git " + string.Join(' ', arguments) + " exited with " + process.ExitCode + ": "
                + error.GetAwaiter().GetResult().Trim());
        }

        return output.GetAwaiter().GetResult();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!Directory.Exists(Root))
        {
            return;
        }

        // git writes its objects read-only, and Directory.Delete refuses read-only files on Windows.
        foreach (string file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
        {
            FileAttributes attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
        }

        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a scanner holding a handle must not fail the test that used the repo.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

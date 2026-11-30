using System.IO;
using System.Text.Json;

namespace DigitalJeeves.ArchieGraph.DocsStudio;

/// <summary>What the application remembers between runs, in the user's local application data.</summary>
public sealed class AppSettings
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DigitalJeeves", "DocsStudio", "settings.json");

    /// <summary>The repository opened last.</summary>
    public string? LastRepository { get; set; }

    /// <summary>The configuration chosen for each repository.</summary>
    public Dictionary<string, string> Configs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads the settings; anything unreadable is treated as no settings.</summary>
    public static AppSettings Load()
    {
        try
        {
            AppSettings? settings = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath))
                : null;
            if (settings == null)
            {
                return new AppSettings();
            }

            settings.Configs = new Dictionary<string, string>(settings.Configs ?? new(), StringComparer.OrdinalIgnoreCase);
            return settings;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return new AppSettings();
        }
    }

    /// <summary>Records the repository, and its configuration when given. Failures are ignored.</summary>
    public static void Remember(string repository, string? config = null)
    {
        AppSettings settings = Load();
        settings.LastRepository = repository;
        if (config != null)
        {
            settings.Configs[repository] = config;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Forgetting the last folder is not worth interrupting anyone for.
        }
    }
}

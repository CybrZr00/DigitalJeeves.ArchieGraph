using System.Xml.Linq;

namespace DigitalJeeves.ArchieGraph.Docs;

/// <summary>A package a project references.</summary>
public sealed record PackageUse(string Id, string? Version);

/// <summary>What a project file says about its project.</summary>
/// <param name="Path">The repository-relative project file.</param>
/// <param name="Name">The file name without its extension.</param>
/// <param name="IsTest">Whether discovery classified it as a test project.</param>
/// <param name="Frameworks">The target frameworks, highest detail the files give.</param>
/// <param name="Kind"><c>web application</c>, <c>desktop application</c>, <c>console application</c> or <c>library</c>.</param>
/// <param name="Packages">Direct package references, ordinal by id.</param>
/// <param name="ProjectReferences">Repository-relative paths of referenced projects.</param>
/// <param name="FrameworkReferences">Shared frameworks such as <c>Microsoft.AspNetCore.App</c>.</param>
public sealed record ProjectInfo(
    string Path,
    string Name,
    bool IsTest,
    IReadOnlyList<string> Frameworks,
    string Kind,
    IReadOnlyList<PackageUse> Packages,
    IReadOnlyList<string> ProjectReferences,
    IReadOnlyList<string> FrameworkReferences);

/// <summary>Reads project files without MSBuild: enough to describe a project, not to build it.</summary>
public static class ProjectCatalog
{
    /// <summary>Describes each discovered project. An unreadable project file yields an empty description.</summary>
    public static IReadOnlyList<ProjectInfo> Read(string root, IEnumerable<DiscoveredProject> projects)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(projects);
        return projects
            .Select(project => ReadOne(root, project))
            .OrderBy(project => project.Path, StringComparer.Ordinal)
            .ToList();
    }

    private static ProjectInfo ReadOne(string root, DiscoveredProject project)
    {
        string full = Path.Combine(root, project.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        XElement? xml = Load(full);
        XElement? shared = SharedProperties(root, Path.GetDirectoryName(full)!);

        string? Property(string name) =>
            Value(xml, name) ?? Value(shared, name);

        string frameworks = Property("TargetFrameworks") ?? Property("TargetFramework") ?? "";
        List<PackageUse> packages = Elements(xml, "PackageReference")
            .Select(element => new PackageUse(
                element.Attribute("Include")?.Value ?? "",
                element.Attribute("Version")?.Value ?? element.Elements().FirstOrDefault(
                    child => child.Name.LocalName == "Version")?.Value))
            .Where(package => package.Id.Length > 0)
            .OrderBy(package => package.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        List<string> frameworkReferences = Elements(xml, "FrameworkReference")
            .Select(element => element.Attribute("Include")?.Value ?? "")
            .Where(name => name.Length > 0)
            .ToList();

        string directory = Path.GetDirectoryName(full)!;
        List<string> references = Elements(xml, "ProjectReference")
            .Select(element => element.Attribute("Include")?.Value)
            .Where(include => !string.IsNullOrWhiteSpace(include) && !include!.Contains("$(", StringComparison.Ordinal))
            .Select(include => SourceScope.Relative(
                root,
                Path.GetFullPath(Path.Combine(directory, include!.Replace('\\', Path.DirectorySeparatorChar)))))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();

        string sdk = xml?.Attribute("Sdk")?.Value ?? "";
        string output = Property("OutputType") ?? "";
        bool desktop = IsTrue(Property("UseWPF")) || IsTrue(Property("UseWindowsForms")) || IsTrue(Property("UseMaui"));
        string kind = sdk.Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase)
            ? "web application"
            : desktop && output.EndsWith("Exe", StringComparison.OrdinalIgnoreCase)
                ? "desktop application"
                : output.EndsWith("Exe", StringComparison.OrdinalIgnoreCase)
                    ? "console application"
                    : sdk.Contains("Microsoft.NET.Sdk.Worker", StringComparison.OrdinalIgnoreCase)
                        ? "worker service"
                        : "library";

        return new ProjectInfo(
            project.RelativePath,
            Path.GetFileNameWithoutExtension(full),
            project.IsTest,
            frameworks.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            kind,
            packages,
            references,
            frameworkReferences);
    }

    private static XElement? Load(string path)
    {
        try
        {
            return File.Exists(path) ? XDocument.Load(path).Root : null;
        }
        catch (Exception exception) when (exception is System.Xml.XmlException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The nearest Directory.Build.props at or above the project, inside the repository.</summary>
    private static XElement? SharedProperties(string root, string directory)
    {
        string stop = Path.GetFullPath(root);
        for (DirectoryInfo? current = new(directory);
             current != null && current.FullName.Length >= stop.Length;
             current = current.Parent)
        {
            string candidate = Path.Combine(current.FullName, "Directory.Build.props");
            if (File.Exists(candidate))
            {
                return Load(candidate);
            }
        }

        return null;
    }

    private static IEnumerable<XElement> Elements(XElement? root, string name)
    {
        return root == null ? [] : root.Descendants().Where(element => element.Name.LocalName == name);
    }

    private static string? Value(XElement? root, string name)
    {
        string? value = Elements(root, name).FirstOrDefault()?.Value.Trim();
        return string.IsNullOrEmpty(value) || value.Contains("$(", StringComparison.Ordinal) ? null : value;
    }

    private static bool IsTrue(string? value)
    {
        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }
}

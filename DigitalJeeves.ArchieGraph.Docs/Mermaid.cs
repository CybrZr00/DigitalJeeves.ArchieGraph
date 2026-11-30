using System.Text;

namespace DigitalJeeves.ArchieGraph.Docs;

/// <summary>A diagram as Mermaid source, with what a reader needs to know to read it.</summary>
/// <param name="Source">The Mermaid text.</param>
/// <param name="Caption">One or two sentences under the diagram, including any key.</param>
public sealed record DiagramSource(string Source, string Caption);

/// <summary>
/// Writes the structural diagrams. Every name that comes from the repository is escaped, nodes carry
/// generated ids, and each diagram is capped so that it stays readable.
/// </summary>
public static class Mermaid
{
    /// <summary>Escapes text for use inside a label or a message.</summary>
    public static string Escape(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        StringBuilder escaped = new(text.Length);
        foreach (char character in text)
        {
            // Mermaid reads "#...;" as a character code, so '#' and ';' become codes themselves.
            escaped.Append(character switch
            {
                '#' => "#35;",
                ';' => "#59;",
                '"' => "#quot;",
                '<' => "#lt;",
                '>' => "#gt;",
                '&' => "#38;",
                '`' => "#96;",
                '|' => "#124;",
                '{' => "#123;",
                '}' => "#125;",
                '\r' or '\n' or '\t' => " ",
                _ => character.ToString(),
            });
        }

        return escaped.ToString();
    }

    /// <summary>The flowchart shape for a boundary kind, around an already escaped label.</summary>
    internal static string ExternalNode(string id, string kind, string label)
    {
        return kind switch
        {
            "database" or "cache" or "storage" => id + "[(\"" + label + "\")]",
            "http" => id + "{{\"" + label + "\"}}",
            "file" => id + "[/\"" + label + "\"/]",
            "queue" => id + "[[\"" + label + "\"]]",
            "email" => id + ">\"" + label + "\"]",
            _ => id + "[\\\"" + label + "\"\\]",
        };
    }

    /// <summary>Above this many projects, the overview draws families of projects instead.</summary>
    public const int MaximumProjects = 18;

    /// <summary>
    /// How the projects depend on each other, and which of them reach databases, services or files.
    /// A large repository is drawn as families of projects that share the first part of their name.
    /// </summary>
    public static DiagramSource ProjectOverview(CodeModel model, bool includeTests = false)
    {
        ArgumentNullException.ThrowIfNull(model);
        List<ProjectInfo> shown = model.Projects.Where(project => includeTests || !project.IsTest).ToList();
        if (shown.Count <= MaximumProjects)
        {
            return Projects(model, shown, includeTests);
        }

        // Families: "Shop.Api" and "Shop.Core" are both "Shop". The smallest share one box.
        List<IGrouping<string, ProjectInfo>> families = shown
            .GroupBy(project => project.Name.Split('.')[0], StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        const int MaximumFamilies = 12;
        Dictionary<string, string> familyOf = new(StringComparer.OrdinalIgnoreCase);
        List<(string Id, string Label, string Detail)> boxes = new();
        int kept = families.Count > MaximumFamilies ? MaximumFamilies - 1 : families.Count;
        for (int index = 0; index < kept; index++)
        {
            IGrouping<string, ProjectInfo> family = families[index];
            string id = "f" + index;
            foreach (ProjectInfo project in family)
            {
                familyOf[project.Path] = id;
            }

            boxes.Add(family.Count() == 1
                ? (id, family.First().Name, family.First().Kind)
                : (id, family.Key, family.Count() + " projects"));
        }

        List<ProjectInfo> rest = families.Skip(kept).SelectMany(family => family).ToList();
        if (rest.Count > 0)
        {
            foreach (ProjectInfo project in rest)
            {
                familyOf[project.Path] = "other";
            }

            boxes.Add(("other", "Other projects", rest.Count + " projects"));
        }

        StringBuilder text = new("flowchart LR\n");
        foreach ((string id, string label, string detail) in boxes)
        {
            text.Append("  ").Append(id).Append("[\"").Append(Escape(label)).Append("<br/><small>")
                .Append(Escape(detail)).Append("</small>\"]\n");
        }

        foreach ((string from, string to, int count) in model.ProjectEdges(includeTests)
            .Where(edge => familyOf.ContainsKey(edge.From) && familyOf.ContainsKey(edge.To))
            .GroupBy(edge => (From: familyOf[edge.From], To: familyOf[edge.To]))
            .Where(group => group.Key.From != group.Key.To)
            .Select(group => (group.Key.From, group.Key.To, group.Sum(edge => edge.Count)))
            .OrderBy(edge => edge.From, StringComparer.Ordinal)
            .ThenBy(edge => edge.To, StringComparer.Ordinal))
        {
            text.Append("  ").Append(from).Append(" -->|\"").Append(count).Append("\"| ").Append(to).Append('\n');
        }

        Externals(text, model, path => familyOf.GetValueOrDefault(path));
        Styles(text);
        return new DiagramSource(
            text.ToString(),
            "There are " + shown.Count + " projects, so those sharing the first part of their name are drawn "
            + "as one box. Arrows run towards what is used, numbered with the type-to-type links behind them. "
            + "Shaded shapes are things outside the code. The diagrams that follow open up the largest applications.");
    }

    /// <summary>One project and everything it is built from, or <c>null</c> when it depends on nothing.</summary>
    public static DiagramSource? Dependencies(CodeModel model, string projectPath, int maximum = MaximumProjects)
    {
        ArgumentNullException.ThrowIfNull(model);
        ProjectInfo? start = model.Project(projectPath);
        if (start == null)
        {
            return null;
        }

        IReadOnlyList<GroupEdge> edges = model.ProjectEdges(includeTests: false);
        List<ProjectInfo> chosen = [start];
        bool trimmed = false;
        for (int next = 0; next < chosen.Count; next++)
        {
            ProjectInfo current = chosen[next];
            foreach (ProjectInfo used in edges.Where(edge => edge.From == current.Path)
                .OrderByDescending(edge => edge.Count)
                .Select(edge => edge.To)
                .Concat(current.ProjectReferences)
                .Select(model.Project)
                .OfType<ProjectInfo>())
            {
                if (used.IsTest || chosen.Contains(used))
                {
                    continue;
                }

                if (chosen.Count >= maximum)
                {
                    trimmed = true;
                    break;
                }

                chosen.Add(used);
            }
        }

        if (chosen.Count < 2)
        {
            return null;
        }

        DiagramSource drawn = Projects(model, chosen.OrderBy(project => project.Path, StringComparer.Ordinal).ToList(), false);
        return drawn with
        {
            Caption = start.Name + " and what it is built from. " + drawn.Caption
                + (trimmed ? " Only the " + maximum + " most used are shown." : ""),
        };
    }

    private static DiagramSource Projects(CodeModel model, List<ProjectInfo> shown, bool includeTests)
    {
        Dictionary<string, string> ids = shown
            .Select((project, index) => (project.Path, Id: "p" + index))
            .ToDictionary(pair => pair.Path, pair => pair.Id, StringComparer.OrdinalIgnoreCase);

        StringBuilder text = new("flowchart LR\n");
        foreach (ProjectInfo project in shown)
        {
            text.Append("  ").Append(ids[project.Path]).Append("[\"").Append(Escape(project.Name))
                .Append("<br/><small>").Append(Escape(project.Kind)).Append("</small>\"]")
                .Append(project.IsTest ? ":::test" : project.Kind == "library" ? "" : ":::app")
                .Append('\n');
        }

        // Code dependencies, then declared project references that no edge explains.
        HashSet<(string, string)> linked = new();
        foreach (GroupEdge edge in model.ProjectEdges(includeTests))
        {
            if (ids.TryGetValue(edge.From, out string? from) && ids.TryGetValue(edge.To, out string? to))
            {
                linked.Add((edge.From, edge.To));
                text.Append("  ").Append(from).Append(" -->|\"").Append(edge.Count).Append("\"| ").Append(to).Append('\n');
            }
        }

        foreach (ProjectInfo project in shown)
        {
            foreach (string reference in project.ProjectReferences)
            {
                if (ids.TryGetValue(reference, out string? to) && !linked.Contains((project.Path, reference)))
                {
                    text.Append("  ").Append(ids[project.Path]).Append(" -.-> ").Append(to).Append('\n');
                }
            }
        }

        Externals(text, model, path => ids.GetValueOrDefault(path));
        Styles(text);
        return new DiagramSource(
            text.ToString(),
            "Arrows run from the project that uses to the project that is used; the number counts the "
            + "type-to-type links behind each arrow. A dotted arrow is a declared reference with no link "
            + "found. Thick borders are applications. Shaded shapes are things outside the code.");
    }

    /// <summary>Adds the databases, services and files each box reaches.</summary>
    private static void Externals(StringBuilder text, CodeModel model, Func<string, string?> boxOf)
    {
        List<(string Box, string Kind)> reaches = model.Methods
            .SelectMany(method => method.Steps
                .Where(step => step.External != null)
                .Select(step => (Box: boxOf(method.Project), Kind: step.External!)))
            .Where(pair => pair.Box != null)
            .Select(pair => (pair.Box!, pair.Kind))
            .Distinct()
            .OrderBy(pair => pair.Kind, StringComparer.Ordinal)
            .ThenBy(pair => pair.Item1, StringComparer.Ordinal)
            .ToList();
        foreach (string kind in reaches.Select(pair => pair.Kind).Distinct())
        {
            text.Append("  ")
                .Append(ExternalNode("x_" + kind, kind, Escape(Boundaries.Names.GetValueOrDefault(kind, kind))))
                .Append(":::external\n");
        }

        foreach ((string box, string kind) in reaches)
        {
            text.Append("  ").Append(box).Append(" --- x_").Append(kind).Append('\n');
        }
    }

    private static void Styles(StringBuilder text)
    {
        text.Append("  classDef app stroke-width:3px;\n")
            .Append("  classDef test stroke-dasharray:4 4;\n")
            .Append("  classDef external fill:#fff4d6,stroke:#9a6700,color:#3d2a00;\n");
    }

    /// <summary>How the namespaces of one project use each other.</summary>
    public static DiagramSource? Namespaces(CodeModel model, string projectPath, int maximum = 14)
    {
        ArgumentNullException.ThrowIfNull(model);
        List<ModelType> types = model.Types.Where(type => string.Equals(type.Project, projectPath, StringComparison.OrdinalIgnoreCase)).ToList();
        List<(string Namespace, int Count)> spaces = types
            .GroupBy(type => type.Namespace)
            .Select(group => (group.Key, group.Count()))
            .OrderByDescending(pair => pair.Item2)
            .ThenBy(pair => pair.Item1, StringComparer.Ordinal)
            .ToList();
        if (spaces.Count < 2)
        {
            return null;
        }

        const string Rest = "(other namespaces)";
        List<(string Namespace, int Count)> shown = spaces.Count > maximum ? spaces.Take(maximum - 1).ToList() : spaces;
        Dictionary<string, string> ids = shown
            .Select((pair, index) => (pair.Namespace, Id: "n" + index))
            .ToDictionary(pair => pair.Namespace, pair => pair.Id, StringComparer.Ordinal);
        if (shown.Count < spaces.Count)
        {
            ids[Rest] = "rest";
        }

        string Group(ModelType type) => ids.ContainsKey(type.Namespace) ? type.Namespace : Rest;

        // The shared prefix would repeat in every box and widen the diagram.
        string prefix = CommonPrefix(shown.Select(pair => pair.Namespace).ToList());
        StringBuilder text = new("flowchart LR\n");
        foreach ((string space, int count) in shown)
        {
            string label = space.Length == 0 ? "(global)" : space.Length > prefix.Length ? space[prefix.Length..] : space;
            text.Append("  ").Append(ids[space]).Append("[\"").Append(Escape(label)).Append("<br/><small>")
                .Append(count).Append(count == 1 ? " type" : " types").Append("</small>\"]\n");
        }

        if (ids.ContainsKey(Rest))
        {
            text.Append("  rest[\"").Append(spaces.Count - shown.Count).Append(" other namespaces\"]\n");
        }

        HashSet<string> inProject = types.Select(type => type.Id).ToHashSet(StringComparer.Ordinal);
        List<(string From, string To, int Count)> edges = model.Edges
            .Where(edge => inProject.Contains(edge.From) && inProject.Contains(edge.To))
            .Select(edge => (From: Group(model.Type(edge.From)!), To: Group(model.Type(edge.To)!)))
            .Where(pair => pair.From != pair.To)
            .GroupBy(pair => pair)
            .Select(group => (group.Key.From, group.Key.To, group.Count()))
            .OrderBy(edge => edge.From, StringComparer.Ordinal)
            .ThenBy(edge => edge.To, StringComparer.Ordinal)
            .ToList();

        // Beyond this many arrows the picture is a hairball; keep the strongest.
        const int MaximumArrows = 30;
        bool trimmed = edges.Count > MaximumArrows;
        foreach ((string from, string to, int count) in edges
            .OrderByDescending(edge => edge.Count).ThenBy(edge => edge.From, StringComparer.Ordinal)
            .ThenBy(edge => edge.To, StringComparer.Ordinal).Take(MaximumArrows))
        {
            text.Append("  ").Append(ids[from]).Append(" -->|\"").Append(count).Append("\"| ").Append(ids[to]).Append('\n');
        }

        return new DiagramSource(
            text.ToString(),
            "Namespaces of the project; arrows run towards what is used, numbered with the links behind them."
            + (prefix.Length > 0 ? " Names are shortened by the prefix " + prefix.TrimEnd('.') + "." : "")
            + (trimmed ? " Only the " + MaximumArrows + " strongest arrows are drawn." : ""));
    }

    /// <summary>The types around one type: what it uses and what uses it.</summary>
    public static DiagramSource? Neighbourhood(CodeModel model, string typeId, int depth = 1, int maximum = 30)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (model.Type(typeId) == null)
        {
            return null;
        }

        List<string> chosen = Around(model, typeId, depth, maximum, out bool trimmed);
        Dictionary<string, string> ids = chosen
            .Select((id, index) => (id, Node: "t" + index))
            .ToDictionary(pair => pair.id, pair => pair.Node, StringComparer.Ordinal);
        StringBuilder text = new("flowchart LR\n");
        foreach (string id in chosen)
        {
            ModelType type = model.Type(id)!;
            text.Append("  ").Append(ids[id]).Append("[\"").Append(Escape(type.Name)).Append("\"]")
                .Append(id == typeId ? ":::focus" : type.IsTest ? ":::test" : "").Append('\n');
        }

        foreach (ImplMapEdge edge in model.Edges.Where(edge => ids.ContainsKey(edge.From) && ids.ContainsKey(edge.To)))
        {
            // At depth one only the links through the focus type are the question being asked.
            if (depth == 1 && edge.From != typeId && edge.To != typeId)
            {
                continue;
            }

            text.Append("  ").Append(ids[edge.From])
                .Append(edge.Kind == "references" ? " --> " : " ==>|" + edge.Kind + "| ")
                .Append(ids[edge.To]).Append('\n');
        }

        text.Append("  classDef focus stroke-width:4px;\n  classDef test stroke-dasharray:4 4;\n");
        return new DiagramSource(
            text.ToString(),
            "Arrows run towards what is used. The thick border marks " + model.Type(typeId)!.Name + "."
            + (trimmed ? " Only the " + maximum + " closest types are shown." : ""));
    }

    /// <summary>A class diagram of one type and the types it is most closely tied to.</summary>
    public static DiagramSource? Classes(CodeModel model, string typeId, int maximum = 8, int members = 5)
    {
        ArgumentNullException.ThrowIfNull(model);
        ModelType? focus = model.Type(typeId);
        if (focus == null)
        {
            return null;
        }

        // Base types and interfaces first, then what the type uses, then its busiest users.
        List<string> chosen = new[] { typeId }
            .Concat(model.Edges.Where(edge => edge.From == typeId && edge.Kind != "references").Select(edge => edge.To))
            .Concat(model.Edges.Where(edge => edge.To == typeId && edge.Kind != "references").Select(edge => edge.From))
            .Concat(model.Outgoing(typeId).Where(id => model.Type(id) is { IsTest: false })
                .OrderByDescending(model.SourceFanIn).ThenBy(id => id, StringComparer.Ordinal))
            .Concat(model.Incoming(typeId).Where(id => model.Type(id) is { IsTest: false })
                .OrderByDescending(model.SourceFanIn).ThenBy(id => id, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Take(maximum)
            .ToList();
        Dictionary<string, string> ids = chosen
            .Select((id, index) => (id, Node: "c" + index))
            .ToDictionary(pair => pair.id, pair => pair.Node, StringComparer.Ordinal);

        // Left to right stacks the related types, which fits a page better than a long row of boxes.
        StringBuilder text = new("classDiagram\n  direction LR\n");
        foreach (string id in chosen)
        {
            ModelType type = model.Type(id)!;
            text.Append("  class ").Append(ids[id]).Append("[\"").Append(ClassLabel(type.Name)).Append("\"]\n");
            if (type.Kind is "interface" or "enum" or "record" or "struct")
            {
                text.Append("  <<").Append(type.Kind).Append(">> ").Append(ids[id]).Append('\n');
            }

            // Members only on the focus and its nearest two, or the boxes swamp the relations.
            if (id == typeId || chosen.IndexOf(id) < 3)
            {
                foreach (string member in type.Members.Take(members))
                {
                    text.Append("  ").Append(ids[id]).Append(" : +").Append(Member(member)).Append('\n');
                }
            }
        }

        foreach (ImplMapEdge edge in model.Edges.Where(edge => ids.ContainsKey(edge.From) && ids.ContainsKey(edge.To)))
        {
            if (edge.Kind == "references" && edge.From != typeId && edge.To != typeId)
            {
                continue;
            }

            string link = edge.Kind switch
            {
                "inherits" => " --|> ",
                "implements" => " ..|> ",
                _ => " --> ",
            };
            text.Append("  ").Append(ids[edge.From]).Append(link).Append(ids[edge.To]).Append('\n');
        }

        return new DiagramSource(
            text.ToString(),
            focus.Name + " and the types closest to it, with a few members of the nearest. A hollow triangle "
            + "points at a base class (solid line) or an interface (dashed line); a plain arrow points at "
            + "something used.");
    }

    private static List<string> Around(CodeModel model, string start, int depth, int maximum, out bool trimmed)
    {
        List<string> chosen = [start];
        HashSet<string> seen = new(StringComparer.Ordinal) { start };
        List<string> frontier = [start];
        trimmed = false;
        for (int level = 0; level < Math.Max(1, depth); level++)
        {
            List<string> next = frontier
                .SelectMany(id => model.Outgoing(id).Concat(model.Incoming(id)))
                .Distinct(StringComparer.Ordinal)
                .Where(id => !seen.Contains(id))
                .OrderBy(id => model.Type(id)!.IsTest)
                .ThenByDescending(model.SourceFanIn)
                .ThenBy(id => id, StringComparer.Ordinal)
                .ToList();
            foreach (string id in next)
            {
                if (chosen.Count >= maximum)
                {
                    trimmed = true;
                    return chosen;
                }

                seen.Add(id);
                chosen.Add(id);
            }

            frontier = next;
        }

        return chosen;
    }

    private static string CommonPrefix(IReadOnlyList<string> names)
    {
        string[] first = names[0].Split('.');
        int shared = first.Length - 1;
        foreach (string name in names)
        {
            string[] parts = name.Split('.');
            int match = 0;
            while (match < shared && match < parts.Length - 1 && parts[match] == first[match])
            {
                match++;
            }

            shared = match;
        }

        return shared == 0 ? "" : string.Join('.', first.Take(shared)) + ".";
    }

    /// <summary>A class name inside a quoted label, where generic brackets are shown as square ones.</summary>
    private static string ClassLabel(string name)
    {
        return name.Replace('<', '[').Replace('>', ']').Replace("\"", "'", StringComparison.Ordinal)
            .Replace("`", "'", StringComparison.Ordinal);
    }

    /// <summary>Turns <c>Name(Arg, List&lt;T&gt;) : Result</c> into a class diagram member line.</summary>
    private static string Member(string signature)
    {
        int split = signature.LastIndexOf(" : ", StringComparison.Ordinal);
        string head = split < 0 ? signature : signature[..split];
        string result = split < 0 ? "" : signature[(split + 3)..];
        if (result.StartsWith('('))
        {
            result = "tuple";
        }

        // A long argument list pushes the diagram off the page; the name says enough.
        const int Longest = 48;
        int open = head.IndexOf('(', StringComparison.Ordinal);
        if (open >= 0 && head.Length + result.Length > Longest)
        {
            head = head[..open] + "(...)";
        }

        if (head.Length + result.Length > Longest)
        {
            result = "";
        }

        // Class diagrams write generics as ~T~ and treat braces, colons and semicolons as syntax.
        StringBuilder clean = new();
        foreach (char character in head + (result.Length > 0 ? " " + result : ""))
        {
            clean.Append(character switch
            {
                '<' or '>' => "~",
                '{' or '}' or ';' or ':' or '"' or '`' or '\r' or '\n' => " ",
                _ => character.ToString(),
            });
        }

        string line = clean.ToString();
        return line.Length <= Longest + 12
            ? line
            : line[..Longest].Replace("~", "", StringComparison.Ordinal) + "...";
    }
}

using System.Text;

namespace DigitalJeeves.ArchieGraph.Docs;

/// <summary>Someone or something taking part in a flow.</summary>
/// <param name="Key">The type id, <c>x:kind</c> for something outside the code, or <c>actor</c>.</param>
/// <param name="Label">The name shown.</param>
/// <param name="Project">The declaring project, for code.</param>
/// <param name="External">The boundary kind, for something outside the code.</param>
public sealed record FlowParticipant(string Key, string Label, string? Project = null, string? External = null);

/// <summary>One step of a flow.</summary>
/// <param name="From">The participant key that acts.</param>
/// <param name="To">The participant key acted on.</param>
/// <param name="Label">The method or operation.</param>
/// <param name="Inbound">Whether data comes back from the target: a read rather than a write.</param>
public sealed record FlowMessage(string From, string To, string Label, bool Inbound = false);

/// <summary>What happens when one entry point is reached.</summary>
public sealed record Flow(
    string EntryId,
    string Title,
    string? Summary,
    IReadOnlyList<FlowParticipant> Participants,
    IReadOnlyList<FlowMessage> Messages,
    bool Truncated)
{
    /// <summary>The participant with this key.</summary>
    public FlowParticipant Participant(string key) => Participants.First(participant => participant.Key == key);

    /// <summary>How many kinds of thing outside the code the flow touches.</summary>
    public int Externals => Participants.Count(participant => participant.External != null);
}

/// <summary>
/// Follows the calls from an entry point and draws them. Readability rules: calls a type makes to
/// itself are folded into the caller, calls to simple data types are left out, the walk stops at a
/// fixed depth and length, and long sequences are split into numbered parts.
/// </summary>
public static class Flows
{
    private const string Actor = "actor";

    /// <summary>Walks the calls reachable from an entry point, or returns <c>null</c> if it is unknown.</summary>
    public static Flow? Build(CodeModel model, string entryId, int maximumDepth = 6, int maximumMessages = 60)
    {
        ArgumentNullException.ThrowIfNull(model);
        FactsMethod? entry = model.Method(entryId);
        if (entry == null)
        {
            return null;
        }

        Walk walk = new(model, maximumDepth, maximumMessages);
        FlowParticipant start = walk.Add(entry);
        string actor = entry.Entry switch
        {
            "http" or "hub" => "Client",
            "page" => "Browser",
            "handler" => "Message sender",
            "background" => "Host",
            "main" => "Operator",
            _ => "Caller",
        };
        walk.Participants.Insert(0, new FlowParticipant(Actor, actor));
        walk.Messages.Add(new FlowMessage(
            Actor,
            start.Key,
            entry.Entry switch
            {
                "http" => RequestLabel(entry.Route ?? MemberOf(entry.Name)),
                "main" => "start",
                _ => MemberOf(entry.Name),
            }));
        walk.Follow(entry, start.Key, 1);

        return new Flow(entry.Id, Title(entry), entry.Summary, walk.Participants, walk.Messages, walk.Truncated);
    }

    /// <summary>A heading for an entry point's flow.</summary>
    public static string Title(FactsMethod entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Entry switch
        {
            "http" => entry.Route == entry.Name ? entry.Name : entry.Route + " (" + entry.Name + ")",
            "background" => "Background task " + entry.Name,
            "main" => "Startup: " + entry.Name,
            "page" => "Page action " + entry.Name,
            "handler" => "Message handler " + entry.Name,
            "hub" => "Hub method " + entry.Name,
            _ => entry.Name,
        };
    }

    /// <summary>
    /// The flows most worth drawing: those that move data furthest while staying small enough to
    /// follow, spread across different kinds of entry point and different starting types. Startup
    /// code, which is mostly registration, is drawn only when there is nothing else.
    /// </summary>
    public static IReadOnlyList<Flow> Suggest(CodeModel model, int count)
    {
        ArgumentNullException.ThrowIfNull(model);
        List<(Flow Flow, FactsMethod Entry)> walked = Analysis.EntryPoints(model)
            .Select(entry => (Flow: Build(model, entry.Id)!, Entry: entry))
            .Where(pair => pair.Flow.Messages.Count > 1)
            .ToList();
        if (walked.Any(pair => pair.Entry.Entry != "main"))
        {
            walked.RemoveAll(pair => pair.Entry.Entry == "main");
        }

        List<(Flow Flow, FactsMethod Entry, int Score)> ranked = walked
            .Select(pair => (pair.Flow, pair.Entry,
                Score: (pair.Flow.Externals * 20) + (Math.Min(pair.Flow.Participants.Count, 8) * 4)
                    + Math.Min(pair.Flow.Messages.Count, 20)
                    - Math.Max(0, pair.Flow.Messages.Count - 25) - (pair.Flow.Truncated ? 10 : 0)))
            .OrderByDescending(entry => entry.Score)
            .ThenBy(entry => entry.Flow.EntryId, StringComparer.Ordinal)
            .ToList();

        List<Flow> chosen = new();
        HashSet<string> startingTypes = new(StringComparer.Ordinal);
        Dictionary<string, int> perKind = new(StringComparer.Ordinal);
        int kindLimit = Math.Max(2, (count * 2) / 3);

        foreach ((Flow flow, FactsMethod entry, _) in ranked)
        {
            if (chosen.Count >= count)
            {
                break;
            }

            if (startingTypes.Contains(entry.Type ?? entry.Id)
                || perKind.GetValueOrDefault(entry.Entry!) >= kindLimit)
            {
                continue;
            }

            startingTypes.Add(entry.Type ?? entry.Id);
            perKind[entry.Entry!] = perKind.GetValueOrDefault(entry.Entry!) + 1;
            chosen.Add(flow);
        }

        return chosen;
    }

    /// <summary>The flow as one or more sequence diagrams, each small enough to read.</summary>
    public static IReadOnlyList<DiagramSource> Sequence(Flow flow, int messagesPerPart = 20, int participantsPerPart = 7)
    {
        ArgumentNullException.ThrowIfNull(flow);
        List<(int First, List<FlowMessage> Messages)> parts = new();
        List<FlowMessage> current = new();
        HashSet<string> involved = new(StringComparer.Ordinal);
        int first = 1;
        for (int index = 0; index < flow.Messages.Count; index++)
        {
            FlowMessage message = flow.Messages[index];
            int added = new[] { message.From, message.To }.Distinct().Count(key => !involved.Contains(key));
            if (current.Count > 0
                && (current.Count >= messagesPerPart || involved.Count + added > participantsPerPart))
            {
                parts.Add((first, current));
                current = new List<FlowMessage>();
                involved.Clear();
                first = index + 1;
            }

            current.Add(message);
            involved.Add(message.From);
            involved.Add(message.To);
        }

        if (current.Count > 0)
        {
            parts.Add((first, current));
        }

        List<DiagramSource> diagrams = new();
        for (int part = 0; part < parts.Count; part++)
        {
            (int number, List<FlowMessage> messages) = parts[part];
            HashSet<string> used = messages.SelectMany(message => new[] { message.From, message.To })
                .ToHashSet(StringComparer.Ordinal);
            Dictionary<string, string> ids = flow.Participants
                .Where(participant => used.Contains(participant.Key))
                .Select((participant, index) => (participant.Key, Id: "a" + index))
                .ToDictionary(pair => pair.Key, pair => pair.Id, StringComparer.Ordinal);

            StringBuilder text = new("sequenceDiagram\n");
            text.Append("  autonumber ").Append(number).Append('\n');
            foreach (FlowParticipant participant in flow.Participants.Where(participant => used.Contains(participant.Key)))
            {
                text.Append("  ").Append(participant.Key == Actor ? "actor " : "participant ")
                    .Append(ids[participant.Key]).Append(" as ").Append(Mermaid.Escape(participant.Label)).Append('\n');
            }

            foreach (FlowMessage message in messages)
            {
                text.Append("  ").Append(ids[message.From])
                    .Append(flow.Participant(message.To).External != null ? "-)" : "->>")
                    .Append(ids[message.To]).Append(": ").Append(Mermaid.Escape(message.Label)).Append('\n');
            }

            string caption = "Read from top to bottom; the numbers match the steps listed below."
                + (parts.Count > 1 ? " Part " + (part + 1) + " of " + parts.Count + "." : "")
                + (flow.Truncated && part == parts.Count - 1
                    ? " The flow continues beyond what is drawn."
                    : "");
            diagrams.Add(new DiagramSource(text.ToString(), caption));
        }

        return diagrams;
    }

    /// <summary>
    /// Where the data goes: the code grouped by project, with arrows to and from what lies outside
    /// it. Only the paths that lead outside are drawn when there are any.
    /// </summary>
    public static DiagramSource DataFlow(Flow flow, IReadOnlyDictionary<string, string> projectNames, int maximumArrows = 16)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(projectNames);

        List<((string From, string To, bool Inbound) Pair, List<(int Number, string Label)> Steps)> arrows = flow.Messages
            .Select((message, index) => (Message: message, Number: index + 1))
            .GroupBy(entry => (entry.Message.From, entry.Message.To, entry.Message.Inbound))
            .Select(group => (group.Key, group.Select(entry => (entry.Number, entry.Message.Label)).ToList()))
            .ToList();

        bool pruned = false;
        if (flow.Externals > 0)
        {
            // Keep the arrows that lead, directly or through other code, to something outside it.
            HashSet<string> leads = flow.Participants.Where(participant => participant.External != null)
                .Select(participant => participant.Key).ToHashSet(StringComparer.Ordinal);
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (FlowMessage message in flow.Messages)
                {
                    grew |= leads.Contains(message.To) && leads.Add(message.From);
                }
            }

            int before = arrows.Count;
            arrows = arrows.Where(arrow => leads.Contains(arrow.Pair.To)).ToList();
            pruned = arrows.Count < before;
        }

        bool cut = arrows.Count > maximumArrows;
        arrows = arrows.Take(maximumArrows).ToList();

        HashSet<string> used = arrows.SelectMany(arrow => new[] { arrow.Pair.From, arrow.Pair.To })
            .ToHashSet(StringComparer.Ordinal);
        List<FlowParticipant> shown = flow.Participants.Where(participant => used.Contains(participant.Key)).ToList();
        Dictionary<string, string> ids = shown
            .Select((participant, index) => (participant.Key, Id: "d" + index))
            .ToDictionary(pair => pair.Key, pair => pair.Id, StringComparer.Ordinal);

        StringBuilder text = new("flowchart LR\n");
        foreach (FlowParticipant participant in shown.Where(participant => participant.Key == Actor))
        {
            text.Append("  ").Append(ids[participant.Key]).Append("([\"").Append(Mermaid.Escape(participant.Label)).Append("\"])\n");
        }

        int group = 0;
        foreach (IGrouping<string, FlowParticipant> project in shown
            .Where(participant => participant.Key != Actor && participant.External == null)
            .GroupBy(participant => participant.Project ?? ""))
        {
            string title = projectNames.GetValueOrDefault(project.Key, project.Key);
            bool boxed = title.Length > 0;
            if (boxed)
            {
                text.Append("  subgraph g").Append(group++).Append("[\"").Append(Mermaid.Escape(title)).Append("\"]\n");
            }

            foreach (FlowParticipant participant in project)
            {
                text.Append("    ").Append(ids[participant.Key]).Append("[\"").Append(Mermaid.Escape(participant.Label)).Append("\"]\n");
            }

            if (boxed)
            {
                text.Append("  end\n");
            }
        }

        foreach (FlowParticipant participant in shown.Where(participant => participant.External != null))
        {
            text.Append("  ")
                .Append(Mermaid.ExternalNode(ids[participant.Key], participant.External!, Mermaid.Escape(participant.Label)))
                .Append(":::external\n");
        }

        foreach (((string from, string to, bool inbound), List<(int Number, string Label)> steps) in arrows)
        {
            // The step numbers, then up to two operation names: the full list follows the diagram.
            List<string> operations = steps.Select(step => MemberOf(step.Label)).Distinct(StringComparer.Ordinal).ToList();
            string label = Numbers(steps.Select(step => step.Number)) + "<br/>"
                + Mermaid.Escape(string.Join(", ", operations.Take(2)))
                + (operations.Count > 2 ? " +" + (operations.Count - 2) : "");

            // A read is drawn from the source of the data to the code that receives it.
            text.Append("  ").Append(ids[inbound ? to : from])
                .Append(inbound ? " -.->|\"" : " -->|\"").Append(label).Append("\"| ")
                .Append(ids[inbound ? from : to]).Append('\n');
        }

        text.Append("  classDef external fill:#fff4d6,stroke:#9a6700,color:#3d2a00;\n");
        string caption = "Follow the data from left to right. Solid arrows send or write; dashed arrows bring "
            + "data back. Shaded shapes are outside the code. Numbers match the steps listed below."
            + (pruned ? " Calls that never leave the code are not drawn." : "")
            + (cut ? " Only the first " + maximumArrows + " connections are drawn." : "");
        return new DiagramSource(text.ToString(), caption);
    }

    /// <summary>The flow in plain sentences, one per step.</summary>
    public static IReadOnlyList<string> Describe(Flow flow)
    {
        ArgumentNullException.ThrowIfNull(flow);
        return flow.Messages.Select(message =>
        {
            FlowParticipant from = flow.Participant(message.From);
            FlowParticipant to = flow.Participant(message.To);
            if (message.From == Actor)
            {
                string actor = "The " + from.Label.ToLowerInvariant();
                return message.Label == "start"
                    ? actor + " starts " + to.Label + "."
                    : message.Label.EndsWith(" request", StringComparison.Ordinal)
                        ? actor + " sends a " + message.Label + " to " + to.Label + "."
                        : actor + " calls " + message.Label + " on " + to.Label + ".";
            }

            if (to.External == null)
            {
                return from.Label + " calls " + to.Label + "." + message.Label + ".";
            }

            string action = to.External switch
            {
                _ when message.Label.EndsWith(" table", StringComparison.Ordinal) =>
                    "uses the " + message.Label[..^" table".Length] + " table in the database",
                "database" => (message.Inbound ? "reads from" : "writes to") + " the database",
                "http" => "calls an HTTP service",
                "file" => message.Inbound ? "reads from the file system" : "writes to the file system",
                "email" => "sends an email",
                "cache" => message.Inbound ? "reads from the cache" : "updates the cache",
                "queue" => message.Inbound ? "receives a message from the queue" : "puts a message on the queue",
                "storage" => message.Inbound ? "reads from cloud storage" : "writes to cloud storage",
                _ => "starts another program",
            };
            return message.Label.EndsWith(" table", StringComparison.Ordinal)
                ? from.Label + " " + action + "."
                : from.Label + " " + action + " (" + message.Label + ").";
        }).ToList();
    }

    /// <summary>Whether a call outside the code brings data back rather than sending it.</summary>
    internal static bool IsRead(string kind, string label)
    {
        if (kind is "http" or "email" or "process" || label.EndsWith(" table", StringComparison.Ordinal))
        {
            return false;
        }

        string member = MemberOf(label);
        string[] reading =
        {
            "ToList", "ToArray", "ToDictionary", "ToHashSet", "First", "Single", "Last", "Any", "All", "Count",
            "LongCount", "Sum", "Max", "Min", "Average", "Find", "Query", "Read", "Enumerate", "GetFiles",
            "GetDirectories", "Get", "Receive", "Consume", "Download", "StringGet", "HashGet", "Load",
            "ExecuteReader", "ExecuteScalar", "FromSql", "OpenRead", "OpenText", "Contains",
        };
        return reading.Any(verb => member.StartsWith(verb, StringComparison.Ordinal));
    }

    /// <summary>
    /// The label of the arrow that starts an HTTP flow. A long route would stretch the diagram, and
    /// the heading already shows it, so then only the verb is kept.
    /// </summary>
    private static string RequestLabel(string route)
    {
        int space = route.IndexOf(' ', StringComparison.Ordinal);
        return route.Length <= 30 || space < 0 ? route : route[..space] + " request";
    }

    /// <summary>Writes ascending step numbers compactly: 1, 2, 3, 7 becomes "1-3, 7".</summary>
    internal static string Numbers(IEnumerable<int> numbers)
    {
        List<(int First, int Last)> ranges = new();
        foreach (int number in numbers)
        {
            if (ranges.Count > 0 && number == ranges[^1].Last + 1)
            {
                ranges[^1] = (ranges[^1].First, number);
            }
            else
            {
                ranges.Add((number, number));
            }
        }

        IEnumerable<string> written = ranges.Select(range => range.First == range.Last
            ? range.First.ToString()
            : range.First + (range.Last == range.First + 1 ? ", " : "-") + range.Last);
        return string.Join(", ", written.Take(5)) + (ranges.Count > 5 ? " ..." : "");
    }

    private static string MemberOf(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot < 0 ? name : name[(dot + 1)..];
    }

    private sealed class Walk
    {
        private const int MaximumVisits = 2000;

        private int _visits;
        private readonly CodeModel _model;
        private readonly int _maximumDepth;
        private readonly int _maximumMessages;
        private readonly HashSet<string> _entered = new(StringComparer.Ordinal);

        public Walk(CodeModel model, int maximumDepth, int maximumMessages)
        {
            _model = model;
            _maximumDepth = maximumDepth;
            _maximumMessages = maximumMessages;
        }

        public List<FlowParticipant> Participants { get; } = new();

        public List<FlowMessage> Messages { get; } = new();

        public bool Truncated { get; private set; }

        /// <summary>The participant standing for a method: its type, or itself for a route lambda.</summary>
        public FlowParticipant Add(FactsMethod method)
        {
            ModelType? type = _model.Type(method.Type);
            string key = method.Id.StartsWith("R:", StringComparison.Ordinal) ? method.Id : method.Type ?? method.Id;
            string label = method.Id.StartsWith("R:", StringComparison.Ordinal)
                ? "Route handler"
                : type?.Name ?? method.Name.Split('.')[0];
            return Add(new FlowParticipant(key, label, method.Project));
        }

        public void Follow(FactsMethod method, string participant, int depth)
        {
            // Methods that call each other heavily without adding a message would otherwise be walked
            // along every path between them.
            if (++_visits > MaximumVisits)
            {
                Truncated = true;
                return;
            }

            if (!_entered.Add(method.Id))
            {
                return;
            }

            foreach (FactsStep step in method.Steps)
            {
                if (Messages.Count >= _maximumMessages)
                {
                    Truncated = true;
                    break;
                }

                if (step.External != null)
                {
                    FlowParticipant outside = Add(new FlowParticipant(
                        "x:" + step.External,
                        Boundaries.Names.GetValueOrDefault(step.External, step.External),
                        External: step.External));
                    Append(new FlowMessage(participant, outside.Key, step.Label, IsRead(step.External, step.Label)));
                    continue;
                }

                FactsMethod? target = _model.Method(step.Method);
                if (target == null)
                {
                    // Declared in the repository but without a body here, such as a record's member.
                    continue;
                }

                ModelType? type = _model.Type(target.Type);
                if (target.Type == method.Type && target.Type != null)
                {
                    // A type calling itself adds boxes without adding information: fold it in.
                    Follow(target, participant, depth);
                    continue;
                }

                if (target.Steps.Count == 0 && type is { Kind: "record" or "struct" or "enum" })
                {
                    continue;
                }

                FlowParticipant called = Add(target);
                Append(new FlowMessage(participant, called.Key, MemberOf(step.Label.Split(' ')[0])));
                if (depth < _maximumDepth)
                {
                    Follow(target, called.Key, depth + 1);
                }
                else if (target.Steps.Count > 0)
                {
                    Truncated = true;
                }
            }

            // A method may be walked again from another caller, only not while it is already open.
            _entered.Remove(method.Id);
        }

        private FlowParticipant Add(FlowParticipant participant)
        {
            FlowParticipant? existing = Participants.FirstOrDefault(candidate => candidate.Key == participant.Key);
            if (existing != null)
            {
                return existing;
            }

            // Two types with one short name need their projects to tell them apart.
            if (participant.External == null && Participants.Any(other => other.Label == participant.Label))
            {
                participant = participant with
                {
                    Label = participant.Label + " (" + Path.GetFileNameWithoutExtension(participant.Project) + ")",
                };
            }

            Participants.Add(participant);
            return participant;
        }

        private void Append(FlowMessage message)
        {
            if (Messages.Count == 0 || Messages[^1] != message)
            {
                Messages.Add(message);
            }
        }
    }
}

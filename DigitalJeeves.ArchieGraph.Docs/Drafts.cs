using System.Text;
using System.Text.RegularExpressions;

namespace DigitalJeeves.ArchieGraph.Docs;

/// <summary>A statement inferred from the code, before the author has seen it.</summary>
public sealed record Suggestion(string Id, string Text, string Evidence);

/// <summary>
/// Turns what a scan found into first-draft statements. Each one says what it was inferred from,
/// because an inference is a starting point for the author, not a fact about their requirements.
/// </summary>
public static partial class Drafts
{
    /// <summary>Behaviour the system appears to offer: its routes, its background work and what its tests say.</summary>
    public static IReadOnlyList<Suggestion> Requirements(CodeModel model, int maximum = 60)
    {
        ArgumentNullException.ThrowIfNull(model);
        List<Suggestion> routes = Analysis.EntryPoints(model)
            .Where(method => method.Entry is "http" or "page" or "hub" or "handler")
            .Select(method => new Suggestion(
                "req:entry:" + method.Id,
                "The system shall " + Action(method) + ".",
                method.Entry == "http" ? "Route " + method.Route + " in " + method.Name : Flows.Title(method)))
            .ToList();

        List<Suggestion> background = Analysis.EntryPoints(model)
            .Where(method => method.Entry == "background")
            .Select(method =>
            {
                string? summary = method.Summary ?? model.Type(method.Type)?.Summary;
                return new Suggestion(
                    "req:background:" + method.Id,
                    "The system shall run " + Words(TypeName(method)) + " in the background"
                    + (summary == null ? "" : ": " + LowerFirst(Gist(summary).TrimEnd('.'))) + ".",
                    "Background service " + TypeName(method));
            })
            .ToList();

        // A test named as a sentence is a requirement someone has already written down.
        List<Suggestion> tests = model.Snapshot.Map.Tests
            .Select(test => (Test: test, Sentence: Sentence(test.Test)))
            .Where(pair => pair.Sentence != null
                && pair.Test.Exercises.Any(id => model.Type(id) is { IsTest: false }))
            .Select(pair => new Suggestion(
                "req:test:" + pair.Test.Test,
                pair.Sentence!,
                "Test " + pair.Test.Test))
            .GroupBy(suggestion => suggestion.Text, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(suggestion => suggestion.Id, StringComparer.Ordinal)
            .ToList();

        // Share the room between the kinds so that a large API doesn't crowd the rest out.
        List<Suggestion> chosen = new();
        chosen.AddRange(background.Take(maximum / 4));
        chosen.AddRange(Spread(routes, Math.Max(maximum / 2, maximum - chosen.Count - tests.Count), TypeOfEvidence));
        chosen.AddRange(Spread(tests, maximum - chosen.Count, suggestion => ClassOf(suggestion.Id)));
        return chosen;
    }

    /// <summary>Things the system appears to depend on: platform, data stores, services and packages.</summary>
    public static IReadOnlyList<Suggestion> Assumptions(CodeModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        List<ProjectInfo> projects = model.Projects.Where(project => !project.IsTest).ToList();
        List<Suggestion> found = new();

        void Add(string key, string text, IEnumerable<string> evidence)
        {
            List<string> names = evidence.Distinct().OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList();
            if (names.Count > 0)
            {
                found.Add(new Suggestion(
                    "asm:" + key,
                    text,
                    string.Join(", ", names.Take(5)) + (names.Count > 5 ? " and " + (names.Count - 5) + " more" : "")));
            }
        }

        List<string> frameworks = Frameworks(projects);
        if (frameworks.Count > 0)
        {
            Add("runtime", "The target machines provide the runtime for " + string.Join(", ", frameworks) + ".",
                projects.Where(project => project.Frameworks.Count > 0).Select(project => project.Name));
        }

        Add("windows", "The system runs on Windows.",
            projects.Where(project => project.Frameworks.Any(framework =>
                    framework.Contains("-windows", StringComparison.OrdinalIgnoreCase)))
                .Select(project => project.Name));
        Add("web", "A web server hosts the ASP.NET Core applications and users can reach it over the network.",
            projects.Where(project => project.Kind == "web application").Select(project => project.Name));

        IEnumerable<string> Using(params string[] prefixes) => projects
            .Where(project => project.Packages.Any(package => prefixes.Any(prefix =>
                package.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))))
            .Select(project => project.Name);

        Add("sqlserver", "A SQL Server database is available and its schema matches what the code expects.",
            Using("Microsoft.Data.SqlClient", "System.Data.SqlClient", "Microsoft.EntityFrameworkCore.SqlServer"));
        Add("sqlite", "The application can create and write a SQLite database file.",
            Using("Microsoft.Data.Sqlite", "Microsoft.EntityFrameworkCore.Sqlite", "System.Data.SQLite"));
        Add("postgres", "A PostgreSQL server is available.", Using("Npgsql"));
        Add("mysql", "A MySQL or MariaDB server is available.", Using("MySql", "Pomelo.EntityFrameworkCore.MySql"));
        Add("oracle", "An Oracle database is available.", Using("Oracle.ManagedDataAccess", "Oracle.EntityFrameworkCore"));
        Add("mongo", "A MongoDB server is available.", Using("MongoDB.Driver"));
        Add("litedb", "The application can create and write a LiteDB database file.", Using("LiteDB"));
        Add("oledb", "An OLE DB provider (for example for Microsoft Access files) is installed.", Using("System.Data.OleDb"));
        Add("redis", "A Redis server is available for caching.", Using("StackExchange.Redis", "Microsoft.Extensions.Caching.StackExchangeRedis"));
        Add("queue", "A message broker is available.", Using("Azure.Messaging", "RabbitMQ.Client", "MassTransit", "Confluent.Kafka"));
        Add("auth", "An identity provider or user store is configured for signing users in.",
            Using("Microsoft.AspNetCore.Authentication", "Microsoft.AspNetCore.Identity", "Duende.",
                "OpenIddict", "Microsoft.Identity.Web", "IdentityModel"));
        Add("windowsservice", "The host runs as a Windows service with an account that has the access it needs.",
            Using("Microsoft.Extensions.Hosting.WindowsServices", "Topshelf"));
        Add("telemetry", "Somewhere collects the logs, traces and metrics the system emits.",
            Using("Serilog.Sinks", "OpenTelemetry", "Sentry", "Microsoft.ApplicationInsights", "NLog"));

        IEnumerable<string> Reaching(string kind) => model.Methods
            .Where(method => method.Steps.Any(step => step.External == kind))
            .Select(method => model.Type(method.Type)?.Name ?? method.Name);

        Add("http", "The HTTP services the code calls are reachable and keep their contracts.", Reaching("http"));
        Add("files", "The account the code runs as can read and write the files and folders it uses.", Reaching("file"));
        Add("email", "An email server accepts mail from the system.", Reaching("email"));
        Add("storage", "The cloud storage accounts the code uses exist and are configured.", Reaching("storage"));
        Add("process", "The external programs the code starts are installed on the host.", Reaching("process"));
        return found;
    }

    /// <summary>The nouns of the system: likely domain types, for the author to define.</summary>
    public static IReadOnlyList<Suggestion> Glossary(CodeModel model, int maximum = 20)
    {
        ArgumentNullException.ThrowIfNull(model);
        string[] machinery =
        {
            "Service", "Controller", "Extensions", "Options", "Settings", "Configuration", "Handler", "Factory",
            "Helper", "Helpers", "Repository", "Provider", "Client", "Context", "Middleware", "Request", "Response",
            "Model", "Dto", "DTO", "Exception", "Attribute", "Builder", "Manager", "Converter", "Validator", "Result",
            "Mapper", "Profile", "Page", "View", "ViewModel", "Tool", "Utility", "Constants", "Component",
        };
        HashSet<string> tables = model.Methods
            .SelectMany(method => method.Steps)
            .Where(step => step.External == "database" && step.Label.EndsWith(" table", StringComparison.Ordinal))
            .Select(step => step.Label[..^" table".Length])
            .ToHashSet(StringComparer.Ordinal);

        return model.SourceTypes
            .Where(type => type.Role == null && type.Kind is "class" or "record" or "enum"
                && !type.Name.Contains('<') && !type.Name.Contains('.') && type.Name != "Program"
                && !machinery.Any(suffix => type.Name.EndsWith(suffix, StringComparison.Ordinal)))
            .OrderByDescending(type => tables.Contains(type.Name))
            .ThenByDescending(type => model.SourceFanIn(type.Id))
            .ThenBy(type => type.Id, StringComparer.Ordinal)
            .GroupBy(type => type.Name, StringComparer.Ordinal)
            .Select(group => group.First())
            .Take(maximum)
            .OrderBy(type => type.Name, StringComparer.OrdinalIgnoreCase)
            .Select(type => new Suggestion(
                "term:" + type.Id,
                Capitalise(Words(type.Name)) + ": " + (type.Summary == null ? "(add a definition)" : Gist(type.Summary)),
                tables.Contains(type.Name)
                    ? "Stored in a database table; type " + type.Name
                    : "Used by " + model.SourceFanIn(type.Id) + " types"))
            .ToList();
    }

    /// <summary>The target frameworks of some projects, newest first.</summary>
    public static List<string> Frameworks(IEnumerable<ProjectInfo> projects)
    {
        ArgumentNullException.ThrowIfNull(projects);
        List<string> found = projects.SelectMany(project => project.Frameworks)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        found.Sort((left, right) => TargetFrameworkName.Compare(right, left));
        return found;
    }

    /// <summary>Splits an identifier into words: <c>GetOrderByID</c> becomes <c>get order by ID</c>.</summary>
    public static string Words(string identifier)
    {
        ArgumentNullException.ThrowIfNull(identifier);
        IEnumerable<string> words = WordPattern().Matches(identifier).Select(match => match.Value);
        return string.Join(' ', words.Select(word =>
            word.Length > 1 && word.All(char.IsUpper) ? word : word.ToLowerInvariant()));
    }

    /// <summary>
    /// A test method name that reads as a sentence, rewritten as one, or <c>null</c> when it is only a
    /// label such as <c>Save_Works</c>.
    /// </summary>
    public static string? Sentence(string testName)
    {
        ArgumentNullException.ThrowIfNull(testName);
        string method = testName[(testName.LastIndexOf('.') + 1)..];
        string[] parts = method.Split('_', StringSplitOptions.RemoveEmptyEntries);
        // "An_order_is_refused" is a sentence already. "Save_NullOrder_Throws" is parts to be split up.
        bool sentence = parts.Length >= 4
            && parts.Count(part => part.Skip(1).Any(char.IsUpper) && part.Any(char.IsLower)) * 4 <= parts.Length;
        string words = sentence
            ? string.Join(' ', parts)
            : string.Join(parts.Length > 1 ? ", " : " ", parts.Select(Words));
        if (words.Split(' ').Length < 5)
        {
            return null;
        }

        return Capitalise(words) + ".";
    }

    /// <summary>
    /// The first sentence of a documentation summary, cut at a word when it runs long, so that a
    /// drafted statement stays a statement.
    /// </summary>
    public static string Gist(string summary, int maximum = 180)
    {
        ArgumentNullException.ThrowIfNull(summary);
        int end = summary.IndexOf(". ", StringComparison.Ordinal);
        string first = end < 0 ? summary : summary[..(end + 1)];

        // A colon usually introduces the detail; keep what leads up to it if that already says something.
        int colon = first.IndexOf(": ", StringComparison.Ordinal);
        if (first.Length > maximum && colon > 30 && colon < maximum)
        {
            return first[..colon] + ".";
        }

        if (first.Length <= maximum)
        {
            return first;
        }

        int space = first.LastIndexOf(' ', maximum);
        return first[..(space > 0 ? space : maximum)].TrimEnd(',', ';', ':', ' ') + " ...";
    }

    private static string Action(FactsMethod method)
    {
        if (!string.IsNullOrWhiteSpace(method.Summary))
        {
            // "Creates an order." reads as "The system shall create an order."
            string summary = LowerFirst(Gist(method.Summary).TrimEnd('.'));
            int space = summary.IndexOf(' ', StringComparison.Ordinal);
            string verb = space < 0 ? summary : summary[..space];
            if (verb.Length > 3 && verb.EndsWith('s') && !verb.EndsWith("ss", StringComparison.Ordinal))
            {
                verb = verb.EndsWith("ies", StringComparison.Ordinal) ? verb[..^3] + "y"
                    : verb.EndsWith("ches", StringComparison.Ordinal) || verb.EndsWith("shes", StringComparison.Ordinal)
                        || verb.EndsWith("sses", StringComparison.Ordinal) ? verb[..^2]
                    : verb[..^1];
                return verb + (space < 0 ? "" : summary[space..]);
            }

            return "support the following: " + summary;
        }

        // A route handled by a lambda has no method name to go on.
        if (method.Name.Contains(' '))
        {
            return "answer " + method.Name + " requests";
        }

        string name = method.Name[(method.Name.LastIndexOf('.') + 1)..];
        if (name.EndsWith("Async", StringComparison.Ordinal))
        {
            name = name[..^"Async".Length];
        }

        string subject = Words(TypeName(method).Replace("Controller", "", StringComparison.Ordinal)
            .Replace("Model", "", StringComparison.Ordinal));
        string action = Words(name.StartsWith("On", StringComparison.Ordinal) && method.Entry == "page" ? name[2..] : name);
        string[] words = action.Split(' ');
        if (!Verbs.Contains(words[0]))
        {
            // "BarcodesByStockId" names what comes back, so the HTTP verb supplies the action.
            string verb = (method.Route ?? "").Split(' ')[0] switch
            {
                "POST" => "accept",
                "PUT" or "PATCH" => "update",
                "DELETE" => "delete",
                _ => "return",
            };
            return verb + " " + action;
        }

        // "Create" and "GetAll" need the controller's name to say what they act on.
        if (words.Length == 1)
        {
            return "let a caller " + action + " " + subject;
        }

        return words[^1] == "all"
            ? "let a caller " + action + " " + (subject.EndsWith('s') ? subject : subject + "s")
            : "let a caller " + action;
    }

    private static readonly HashSet<string> Verbs = new(StringComparer.Ordinal)
    {
        "accept", "add", "apply", "approve", "archive", "arm", "assign", "authenticate", "build", "calculate",
        "cancel", "change", "check", "clear", "close", "complete", "confirm", "convert", "copy", "count", "create",
        "delete", "disable", "discard", "download", "edit", "enable", "execute", "export", "fetch", "find",
        "generate", "get", "import", "list", "load", "log", "login", "logout", "mark", "merge", "move", "notify",
        "open", "patch", "post", "preview", "process", "provision", "publish", "purge", "push", "put", "query",
        "queue", "read", "rebuild", "receive", "refresh", "register", "reject", "release", "reload", "remove",
        "rename", "repair", "report", "request", "reset", "resolve", "restart", "restore", "resume", "retry",
        "return", "revert", "revoke", "run", "save", "schedule", "search", "send", "set", "sign", "start",
        "stop", "submit", "sync", "test", "toggle", "trigger", "unlock", "update", "upgrade", "upload",
        "validate", "verify", "view", "write",
    };

    private static string TypeName(FactsMethod method)
    {
        int dot = method.Name.LastIndexOf('.');
        return dot < 0 ? method.Name : method.Name[..dot];
    }

    private static string TypeOfEvidence(Suggestion suggestion)
    {
        int open = suggestion.Id.IndexOf('(', StringComparison.Ordinal);
        string method = open < 0 ? suggestion.Id : suggestion.Id[..open];
        int dot = method.LastIndexOf('.');
        return dot < 0 ? method : method[..dot];
    }

    private static string ClassOf(string id)
    {
        int dot = id.LastIndexOf('.');
        return dot < 0 ? id : id[..dot];
    }

    /// <summary>Takes one from each group in turn, so the first few cover as many areas as possible.</summary>
    private static IEnumerable<Suggestion> Spread(
        IReadOnlyList<Suggestion> suggestions,
        int count,
        Func<Suggestion, string> group)
    {
        return suggestions
            .GroupBy(group)
            .SelectMany(found => found.Select((suggestion, index) => (suggestion, index, key: found.Key)))
            .OrderBy(entry => entry.index)
            .ThenBy(entry => entry.key, StringComparer.Ordinal)
            .Take(Math.Max(0, count))
            .Select(entry => entry.suggestion);
    }

    private static string Capitalise(string text)
    {
        return text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
    }

    private static string LowerFirst(string text)
    {
        // Leave acronyms and type names such as "HTTP" or "OAuth" as they are.
        return text.Length > 1 && char.IsUpper(text[1]) ? text
            : text.Length == 0 ? text
            : char.ToLowerInvariant(text[0]) + text[1..];
    }

    [GeneratedRegex("[A-Z]+(?=[A-Z][a-z]|[0-9]|\\b|_)|[A-Z]?[a-z]+|[A-Z]+|[0-9]+")]
    private static partial Regex WordPattern();
}

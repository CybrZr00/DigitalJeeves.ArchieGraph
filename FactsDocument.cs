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
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DigitalJeeves.ArchieGraph;

/// <summary>
/// The facts document: what a documentation draft needs beyond the map. It records type summaries,
/// entry points, the calls each method makes in the order it makes them, and the places where code
/// reaches outside the repository. This file holds no Roslyn, so the writer and every reader share it.
/// </summary>
public static class Facts
{
    /// <summary>The schema version this build writes and understands.</summary>
    public const int CurrentSchema = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    /// <summary>Writes the document as indented JSON with LF line endings.</summary>
    public static string Serialize(FactsDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return JsonSerializer.Serialize(document, Options).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    /// <summary>Reads a facts document.</summary>
    /// <exception cref="InvalidDataException">The text is not facts JSON, or another schema wrote it.</exception>
    public static FactsDocument Deserialize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        FactsDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<FactsDocument>(json, Options);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("the facts file is not valid JSON: " + exception.Message, exception);
        }

        if (document == null)
        {
            throw new InvalidDataException("the facts file is empty");
        }

        if (document.Schema != CurrentSchema)
        {
            throw new InvalidDataException(
                "the facts file uses schema " + document.Schema + " and this build reads schema "
                + CurrentSchema + "; use the same version of codegraph to write and read it");
        }

        // A hand-edited file can carry explicit nulls; readers should never have to check for them.
        document.Projects ??= new();
        document.Types ??= new();
        document.Methods ??= new();
        document.Warnings ??= new();
        document.CompilationErrorSamples ??= new();
        document.UntrackedFiles ??= new();
        foreach (FactsType type in document.Types)
        {
            type.Members ??= new();
        }

        foreach (FactsMethod method in document.Methods)
        {
            method.Steps ??= new();
        }

        return document;
    }
}

/// <summary>The parsed contents of a facts file.</summary>
public sealed class FactsDocument
{
    /// <summary>The schema version; see <see cref="Facts.CurrentSchema"/>.</summary>
    public int Schema { get; set; } = Facts.CurrentSchema;

    /// <summary>The tool and extraction version that wrote the document.</summary>
    public string Tool { get; set; } = "";

    /// <summary>The repository-relative configuration file the scan was given, if any.</summary>
    public string? Config { get; set; }

    /// <summary>The repository-relative project files that were loaded, ordinal.</summary>
    public List<string> Projects { get; set; } = new();

    /// <summary>The declared types, ordinal by id.</summary>
    public List<FactsType> Types { get; set; } = new();

    /// <summary>The methods of those types and the startup and route handlers, ordinal by id.</summary>
    public List<FactsMethod> Methods { get; set; } = new();

    /// <summary>MSBuild diagnostics and other things that make the facts less complete.</summary>
    public List<string> Warnings { get; set; } = new();

    /// <summary>Compile errors in the loaded projects. Above zero, calls may be missing.</summary>
    public int CompilationErrors { get; set; }

    /// <summary>The first few of those errors.</summary>
    public List<string> CompilationErrorSamples { get; set; } = new();

    /// <summary>Source files git does not track, which are left out of the map and the facts.</summary>
    public List<string> UntrackedFiles { get; set; } = new();
}

/// <summary>One declared type.</summary>
public sealed class FactsType
{
    /// <summary>The map's node id, for example <c>T:Shop.OrderService</c>.</summary>
    public string Id { get; set; } = "";

    /// <summary>The namespace, empty for the global namespace.</summary>
    public string Namespace { get; set; } = "";

    /// <summary>The name without its namespace, with generic parameters and containing types.</summary>
    public string Name { get; set; } = "";

    /// <summary><c>class</c>, <c>interface</c>, <c>record</c>, <c>struct</c>, <c>enum</c> or <c>delegate</c>.</summary>
    public string Kind { get; set; } = "class";

    /// <summary>The repository-relative project that declares it.</summary>
    public string Project { get; set; } = "";

    /// <summary>The text of the XML documentation summary.</summary>
    public string? Summary { get; set; }

    /// <summary>A recognised role such as <c>controller</c>, <c>background</c> or <c>dbContext</c>.</summary>
    public string? Role { get; set; }

    /// <summary>Short signatures of the public members, capped.</summary>
    public List<string> Members { get; set; } = new();
}

/// <summary>One method, or a synthetic one for startup code or a route lambda.</summary>
public sealed class FactsMethod
{
    /// <summary>The documentation comment id, for example <c>M:Shop.OrderService.Create(Shop.Order)</c>.</summary>
    public string Id { get; set; } = "";

    /// <summary>The node id of the declaring type, absent for a route lambda in startup code.</summary>
    public string? Type { get; set; }

    /// <summary>The repository-relative project that declares it.</summary>
    public string Project { get; set; } = "";

    /// <summary>A short display name such as <c>OrderService.Create</c> or <c>GET /orders</c>.</summary>
    public string Name { get; set; } = "";

    /// <summary>The repository-relative declaring file.</summary>
    public string File { get; set; } = "";

    /// <summary>The 1-based declaration line.</summary>
    public int Line { get; set; }

    /// <summary>The text of the XML documentation summary.</summary>
    public string? Summary { get; set; }

    /// <summary>
    /// How the method is reached from outside: <c>main</c>, <c>http</c>, <c>background</c>,
    /// <c>page</c>, <c>handler</c>, <c>hub</c> or <c>test</c>. Absent for an ordinary method.
    /// </summary>
    public string? Entry { get; set; }

    /// <summary>The verb and route of an HTTP entry point.</summary>
    public string? Route { get; set; }

    /// <summary>Whether the method is public.</summary>
    public bool Public { get; set; }

    /// <summary>What it calls, in evaluation order.</summary>
    public List<FactsStep> Steps { get; set; } = new();
}

/// <summary>One thing a method does: a call into the repository, or a reach outside it.</summary>
public sealed class FactsStep
{
    /// <summary>The called method's id, for a call into the repository.</summary>
    public string? Method { get; set; }

    /// <summary>The boundary kind, for a reach outside it; see <see cref="Boundaries"/>.</summary>
    public string? External { get; set; }

    /// <summary>What is called, as <c>Type.Member</c>.</summary>
    public string Label { get; set; } = "";

    /// <summary>The 1-based line of the call.</summary>
    public int Line { get; set; }
}

/// <summary>Recognises calls that leave the process or touch stored data.</summary>
public static class Boundaries
{
    /// <summary>Every boundary kind and the name a document shows for it.</summary>
    public static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["database"] = "Database",
        ["http"] = "HTTP service",
        ["file"] = "File system",
        ["email"] = "Email server",
        ["cache"] = "Cache",
        ["queue"] = "Message queue",
        ["storage"] = "Cloud storage",
        ["process"] = "External process",
    };

    /// <summary>Classifies a call into a library, by where the called member lives.</summary>
    /// <param name="space">The namespace of the type that declares the member.</param>
    /// <param name="type">That type's simple name.</param>
    /// <param name="member">The member's name.</param>
    /// <returns>A key of <see cref="Names"/>, or <c>null</c> for a call that stays inside the process.</returns>
    public static string? Classify(string space, string type, string member)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(member);

        if (Under(space, "Microsoft.EntityFrameworkCore"))
        {
            // Model building and service registration configure the context without touching data.
            bool configuration = Under(space, "Microsoft.EntityFrameworkCore.Metadata")
                || Under(space, "Microsoft.EntityFrameworkCore.Migrations")
                || type.Contains("Builder", StringComparison.Ordinal)
                || type.Contains("ServiceCollection", StringComparison.Ordinal);
            return !configuration && StartsWithAny(
                member, "SaveChanges", "ToList", "ToArray", "ToDictionary", "ToHashSet", "First", "Single",
                "Last", "Any", "All", "Count", "LongCount", "Sum", "Max", "Min", "Average", "Find",
                "ExecuteSql", "ExecuteDelete", "ExecuteUpdate", "ExecuteReader", "ExecuteScalar", "FromSql",
                "Load", "BeginTransaction", "Commit", "Migrate", "EnsureCreated", "Add", "Update", "Remove",
                "Attach", "Contains", "ForEachAsync")
                ? "database"
                : null;
        }

        if (Under(space, "Dapper"))
        {
            return StartsWithAny(member, "Query", "Execute", "Insert", "Update", "Delete", "Get") ? "database" : null;
        }

        if (Under(space, "System.Data") || Under(space, "Microsoft.Data") || Under(space, "Npgsql")
            || Under(space, "MySqlConnector") || Under(space, "Oracle.ManagedDataAccess"))
        {
            return StartsWithAny(member, "Execute", "Open", "Fill", "WriteToServer", "BeginTransaction", "Commit")
                ? "database"
                : null;
        }

        if (Under(space, "MongoDB") || Under(space, "LiteDB"))
        {
            return StartsWithAny(member, "Find", "Insert", "Update", "Delete", "Replace", "Aggregate", "Count",
                "Upsert", "Query", "BulkWrite")
                ? "database"
                : null;
        }

        if (Under(space, "System.Net.Http") || Under(space, "RestSharp") || Under(space, "Flurl.Http"))
        {
            bool client = type is "HttpClient" or "HttpMessageInvoker" or "RestClient" or "HttpClientJsonExtensions"
                or "RestClientExtensions" or "GeneratedExtensions";
            return client && (StartsWithAny(member, "Get", "Post", "Put", "Delete", "Patch", "Send", "Execute")
                    && member is not "GetHashCode" and not "GetType")
                ? "http"
                : null;
        }

        if (space == "System.IO")
        {
            bool touchesDisk = type is "File" or "Directory" or "FileInfo" or "DirectoryInfo" or "FileStream"
                or "StreamReader" or "StreamWriter";
            return touchesDisk && StartsWithAny(member, "Read", "Write", "Open", "Create", "Copy", "Move",
                "Delete", "Append", "Enumerate", "GetFiles", "GetDirectories", "Replace")
                ? "file"
                : null;
        }

        if (Under(space, "System.Net.Mail") || Under(space, "MailKit") || Under(space, "SendGrid"))
        {
            return member.StartsWith("Send", StringComparison.Ordinal) ? "email" : null;
        }

        if (Under(space, "StackExchange.Redis") || Under(space, "Microsoft.Extensions.Caching.Distributed"))
        {
            return StartsWithAny(member, "Get", "Set", "StringGet", "StringSet", "Hash", "Remove", "Publish",
                "KeyDelete") && member is not "GetHashCode" and not "GetType"
                ? "cache"
                : null;
        }

        if (Under(space, "Azure.Messaging") || Under(space, "RabbitMQ") || Under(space, "MassTransit"))
        {
            return StartsWithAny(member, "Send", "Publish", "Receive", "Consume", "BasicPublish", "BasicConsume")
                ? "queue"
                : null;
        }

        if (Under(space, "Azure.Storage") || Under(space, "Amazon.S3"))
        {
            return StartsWithAny(member, "Upload", "Download", "Delete", "Put", "Get", "Copy", "Open")
                && member is not "GetHashCode" and not "GetType"
                ? "storage"
                : null;
        }

        return space == "System.Diagnostics" && type == "Process" && member == "Start" ? "process" : null;
    }

    private static bool Under(string space, string root)
    {
        return space == root || space.StartsWith(root + ".", StringComparison.Ordinal);
    }

    private static bool StartsWithAny(string member, params string[] prefixes)
    {
        return prefixes.Any(prefix => member.StartsWith(prefix, StringComparison.Ordinal));
    }
}

/// <summary>Reads the summary out of a documentation comment's source text.</summary>
public static partial class DocComments
{
    private const int MaximumLength = 600;

    /// <summary>
    /// Returns the <c>summary</c> text from the trivia before a declaration, with tags removed, or
    /// <c>null</c> when there is none. It reads the comment text itself, because projects that don't
    /// generate documentation parse these comments as ordinary ones.
    /// </summary>
    public static string? Summary(string leadingTrivia)
    {
        ArgumentNullException.ThrowIfNull(leadingTrivia);
        StringBuilder text = new();
        foreach (string raw in leadingTrivia.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("///", StringComparison.Ordinal))
            {
                text.Append(line[3..]).Append(' ');
            }
        }

        Match match = SummaryElement().Match(text.ToString());
        if (!match.Success)
        {
            return null;
        }

        // <see cref="T:Shop.Order"/> and <paramref name="id"/> become the name they point at.
        string inner = Reference().Replace(match.Groups[1].Value, reference =>
        {
            string target = reference.Groups[1].Value;
            int parameters = target.IndexOf('(', StringComparison.Ordinal);
            target = parameters < 0 ? target : target[..parameters];
            int dot = target.LastIndexOf('.');
            return dot < 0 ? target.Replace('{', '<').Replace('}', '>') : target[(dot + 1)..];
        });
        inner = Tag().Replace(inner, " ");
        string plain = Whitespace().Replace(WebUtility.HtmlDecode(inner), " ").Trim();
        plain = SpaceBeforePunctuation().Replace(plain, "$1");
        if (plain.Length == 0)
        {
            return null;
        }

        return plain.Length <= MaximumLength ? plain : plain[..MaximumLength].TrimEnd() + "...";
    }

    [GeneratedRegex("<summary>(.*?)</summary>", RegexOptions.Singleline)]
    private static partial Regex SummaryElement();

    [GeneratedRegex("<(?:see|seealso|paramref|typeparamref)\\s+(?:cref|name|langword)=\"(?:[TMPFE]:)?([^\"]*)\"\\s*/>")]
    private static partial Regex Reference();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tag();

    [GeneratedRegex("\\s+")]
    private static partial Regex Whitespace();

    // Only punctuation that ends a word: the space before ".bak" has to stay.
    [GeneratedRegex(" ([.,;:)])(?= |$)")]
    private static partial Regex SpaceBeforePunctuation();
}

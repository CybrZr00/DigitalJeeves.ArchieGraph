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
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DigitalJeeves.ArchieGraph;

/// <summary>Builds the facts document from a loaded session.</summary>
public static class FactsExtractor
{
    private const int MaximumSteps = 80;
    private const int MaximumMembers = 20;

    private static readonly string[] RouteMaps = { "MapGet", "MapPost", "MapPut", "MapDelete", "MapPatch" };

    /// <summary>Extracts the facts from the tracked C# files of the loaded projects.</summary>
    /// <param name="session">The loaded session.</param>
    /// <param name="root">The repository root.</param>
    /// <param name="scope">The scope that decides which files count.</param>
    /// <returns>The document, ordinal throughout. Compile errors are left for the caller to fill in.</returns>
    public static async Task<FactsDocument> ExtractAsync(CodeGraphSession session, string root, SourceScope scope)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(scope);

        IReadOnlyDictionary<string, string> sources = GitBlobs.WorkingTree(root, scope);
        Catalog catalog = new();
        Dictionary<string, FactsType> types = new(StringComparer.Ordinal);
        Dictionary<string, FactsMethod> methods = new(StringComparer.Ordinal);

        // First pass: what the repository declares, and which method answers each interface or
        // abstract call. Calls are resolved against this in the second pass.
        foreach ((Project project, Compilation compilation) in session.GetCompilations())
        {
            string projectPath = ProjectPath(root, project);
            bool isTest = session.IsTestProject(project);
            foreach (INamedTypeSymbol type in RoslynGraph.SourceTypes(compilation.Assembly.GlobalNamespace))
            {
                if (RoslynGraph.PrimaryFile(root, type, sources) == null)
                {
                    continue;
                }

                string id = ImplMap.TypeNodeId(type.ToDisplayString());
                if (!types.ContainsKey(id))
                {
                    types[id] = DescribeType(id, projectPath, type);
                }

                catalog.Declare(compilation.Assembly.Identity.Name, type, isTest);
            }
        }

        // Second pass: method bodies.
        foreach ((Project project, Compilation compilation) in session.GetCompilations())
        {
            if (session.IsTestProject(project))
            {
                continue;
            }

            string projectPath = ProjectPath(root, project);
            IMethodSymbol? entryPoint = compilation.GetEntryPoint(CancellationToken.None);
            foreach (Document document in project.Documents)
            {
                if (document.FilePath == null)
                {
                    continue;
                }

                string file = CodeGraphSession.RelativePath(root, document.FilePath);
                if (!sources.ContainsKey(file))
                {
                    continue;
                }

                SyntaxTree? tree = await document.GetSyntaxTreeAsync().ConfigureAwait(false);
                if (tree == null)
                {
                    continue;
                }

                SyntaxNode syntaxRoot = await tree.GetRootAsync().ConfigureAwait(false);
                FileContext context = new(
                    catalog, compilation.GetSemanticModel(tree), projectPath, file, methods);

                if (syntaxRoot is CompilationUnitSyntax unit
                    && unit.Members.OfType<GlobalStatementSyntax>().Any())
                {
                    AddStartup(context, unit, compilation, entryPoint);
                }

                foreach (MethodDeclarationSyntax declaration in syntaxRoot.DescendantNodes().OfType<MethodDeclarationSyntax>())
                {
                    AddMethod(context, declaration, entryPoint);
                }
            }
        }

        FactsDocument result = new() { Tool = ImplMap.ToolId };
        result.Projects.AddRange(session.GetCompilations()
            .Select(pair => ProjectPath(root, pair.Project))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal));
        result.Types.AddRange(types.Values.OrderBy(type => type.Id, StringComparer.Ordinal));
        result.Methods.AddRange(methods.Values.OrderBy(method => method.Id, StringComparer.Ordinal));
        result.Warnings.AddRange(session.WorkspaceFailures
            .Where(failure => !failure.Contains("is already part of the workspace", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Take(50));
        return result;
    }

    private static string ProjectPath(string root, Project project)
    {
        return project.FilePath == null ? project.Name : CodeGraphSession.RelativePath(root, project.FilePath);
    }

    private static FactsType DescribeType(string id, string project, INamedTypeSymbol type)
    {
        string full = type.ToDisplayString();
        string space = type.ContainingNamespace is { IsGlobalNamespace: false } containing
            ? containing.ToDisplayString()
            : "";
        FactsType described = new()
        {
            Id = id,
            Namespace = space,
            Name = space.Length > 0 && full.StartsWith(space + ".", StringComparison.Ordinal)
                ? full[(space.Length + 1)..]
                : full,
            Kind = type.IsRecord ? "record" : type.TypeKind.ToString().ToLowerInvariant(),
            Project = project,
            Summary = SummaryOf(type),
            Role = RoleOf(type),
        };

        foreach (ISymbol member in type.GetMembers())
        {
            if (described.Members.Count >= MaximumMembers)
            {
                break;
            }

            if (member.DeclaredAccessibility != Accessibility.Public || member.IsImplicitlyDeclared)
            {
                continue;
            }

            if (member is IMethodSymbol { MethodKind: MethodKind.Ordinary } method)
            {
                described.Members.Add(
                    method.Name + "("
                    + string.Join(", ", method.Parameters.Select(parameter => Short(parameter.Type)))
                    + ") : " + Short(method.ReturnType));
            }
            else if (member is IPropertySymbol property && !property.IsIndexer)
            {
                described.Members.Add(property.Name + " : " + Short(property.Type));
            }
        }

        return described;
    }

    private static string Short(ITypeSymbol type)
    {
        return type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
    }

    private static string? SummaryOf(ISymbol symbol)
    {
        foreach (SyntaxReference reference in symbol.DeclaringSyntaxReferences)
        {
            string? summary = DocComments.Summary(reference.GetSyntax().GetLeadingTrivia().ToFullString());
            if (summary != null)
            {
                return summary;
            }
        }

        return null;
    }

    private static bool IsA(INamedTypeSymbol type, string baseName)
    {
        for (INamedTypeSymbol? current = type.BaseType; current != null; current = current.BaseType)
        {
            if (current.Name == baseName)
            {
                return true;
            }
        }

        return false;
    }

    private static bool Implements(INamedTypeSymbol type, params string[] interfaceNames)
    {
        return type.AllInterfaces.Any(candidate => interfaceNames.Contains(candidate.Name));
    }

    private static bool HasAttribute(ISymbol symbol, string attributeName)
    {
        return symbol.GetAttributes().Any(attribute => attribute.AttributeClass?.Name == attributeName);
    }

    private static bool IsController(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current != null; current = current.BaseType)
        {
            if (current.Name is "ControllerBase" or "Controller" || HasAttribute(current, "ApiControllerAttribute"))
            {
                return true;
            }
        }

        return false;
    }

    private static string? RoleOf(INamedTypeSymbol type)
    {
        if (type.TypeKind != TypeKind.Class)
        {
            return null;
        }

        if (IsController(type))
        {
            return "controller";
        }

        if (IsA(type, "BackgroundService") || Implements(type, "IHostedService"))
        {
            return "background";
        }

        if (IsA(type, "DbContext"))
        {
            return "dbContext";
        }

        if (IsA(type, "PageModel"))
        {
            return "page";
        }

        if (IsA(type, "Hub"))
        {
            return "hub";
        }

        if (IsA(type, "ComponentBase"))
        {
            return "component";
        }

        if (Implements(type, "IRequestHandler", "INotificationHandler", "IConsumer"))
        {
            return "handler";
        }

        return Implements(type, "IMiddleware") ? "middleware" : null;
    }

    private static string? EntryOf(IMethodSymbol method, IMethodSymbol? entryPoint)
    {
        INamedTypeSymbol type = method.ContainingType;
        if (SymbolEqualityComparer.Default.Equals(method, entryPoint))
        {
            return "main";
        }

        bool publicAction = method.DeclaredAccessibility == Accessibility.Public && !method.IsStatic
            && method.MethodKind == MethodKind.Ordinary;
        bool verb = method.GetAttributes().Any(attribute => VerbOf(attribute) != null);
        if (verb || (publicAction && !method.IsOverride && IsController(type)
            && !HasAttribute(method, "NonActionAttribute")))
        {
            return "http";
        }

        if ((method.Name == "ExecuteAsync" && IsA(type, "BackgroundService"))
            || (method.Name == "StartAsync" && !IsA(type, "BackgroundService") && Implements(type, "IHostedService")))
        {
            return "background";
        }

        if (publicAction && IsA(type, "PageModel")
            && new[] { "OnGet", "OnPost", "OnPut", "OnDelete" }
                .Any(prefix => method.Name.StartsWith(prefix, StringComparison.Ordinal)))
        {
            return "page";
        }

        if (publicAction && method.Name is "Handle" or "HandleAsync" or "Consume"
            && Implements(type, "IRequestHandler", "INotificationHandler", "IConsumer"))
        {
            return "handler";
        }

        return publicAction && !method.IsOverride && IsA(type, "Hub") ? "hub" : null;
    }

    private static string? VerbOf(AttributeData attribute)
    {
        string? name = attribute.AttributeClass?.Name;
        return name switch
        {
            "HttpGetAttribute" => "GET",
            "HttpPostAttribute" => "POST",
            "HttpPutAttribute" => "PUT",
            "HttpDeleteAttribute" => "DELETE",
            "HttpPatchAttribute" => "PATCH",
            "HttpHeadAttribute" => "HEAD",
            "HttpOptionsAttribute" => "OPTIONS",
            _ => null,
        };
    }

    private static string? Template(AttributeData attribute)
    {
        return attribute.ConstructorArguments.Length > 0
            ? attribute.ConstructorArguments[0].Value as string
            : null;
    }

    private static string RouteOf(IMethodSymbol method)
    {
        AttributeData? verbAttribute = method.GetAttributes().FirstOrDefault(attribute => VerbOf(attribute) != null);
        string verb = verbAttribute == null ? "ANY" : VerbOf(verbAttribute)!;
        string? own = verbAttribute == null ? null : Template(verbAttribute);
        own ??= method.GetAttributes()
            .Where(attribute => attribute.AttributeClass?.Name == "RouteAttribute")
            .Select(Template)
            .FirstOrDefault(template => template != null);

        string? prefix = null;
        for (INamedTypeSymbol? current = method.ContainingType; current != null && prefix == null; current = current.BaseType)
        {
            prefix = current.GetAttributes()
                .Where(attribute => attribute.AttributeClass?.Name == "RouteAttribute")
                .Select(Template)
                .FirstOrDefault(template => template != null);
        }

        string route = JoinRoute(prefix, own);
        string controller = method.ContainingType.Name.EndsWith("Controller", StringComparison.Ordinal)
            ? method.ContainingType.Name[..^"Controller".Length]
            : method.ContainingType.Name;
        route = route
            .Replace("[controller]", controller, StringComparison.OrdinalIgnoreCase)
            .Replace("[action]", method.Name, StringComparison.OrdinalIgnoreCase);

        // With no template anywhere, MVC routes by convention.
        return verb + " " + (route == "/" && prefix == null && own == null ? "/" + controller + "/" + method.Name : route);
    }

    private static string JoinRoute(string? prefix, string? own)
    {
        if (own != null && (own.StartsWith('/') || own.StartsWith("~/", StringComparison.Ordinal)))
        {
            return "/" + own.TrimStart('~', '/');
        }

        string joined = string.Join('/', new[] { prefix, own }
            .Where(part => !string.IsNullOrEmpty(part))
            .Select(part => part!.Trim('/')));
        return "/" + joined;
    }

    private static void AddMethod(FileContext context, MethodDeclarationSyntax declaration, IMethodSymbol? entryPoint)
    {
        if (context.Model.GetDeclaredSymbol(declaration) is not IMethodSymbol symbol
            || symbol.PartialImplementationPart != null)
        {
            return;
        }

        string? id = DocumentationCommentId.CreateDeclarationId(symbol);
        if (id == null || context.Methods.ContainsKey(id))
        {
            return;
        }

        string? entry = EntryOf(symbol, entryPoint);
        FactsMethod method = new()
        {
            Id = id,
            Type = ImplMap.TypeNodeId(symbol.ContainingType.ToDisplayString()),
            Project = context.Project,
            Name = symbol.ContainingType.Name + "."
                + (symbol.ExplicitInterfaceImplementations.Length > 0
                    ? symbol.ExplicitInterfaceImplementations[0].Name
                    : symbol.Name),
            File = context.File,
            Line = LineOf(declaration.Identifier),
            Summary = DocComments.Summary(declaration.GetLeadingTrivia().ToFullString()),
            Entry = entry,
            Route = entry == "http" ? RouteOf(symbol) : null,
            Public = symbol.DeclaredAccessibility == Accessibility.Public,
        };
        context.Methods[id] = method;

        SyntaxNode? body = (SyntaxNode?)declaration.Body ?? declaration.ExpressionBody;
        if (body != null)
        {
            new StepWalker(context, method).Visit(body);
        }
    }

    private static void AddStartup(
        FileContext context,
        CompilationUnitSyntax unit,
        Compilation compilation,
        IMethodSymbol? entryPoint)
    {
        string assembly = compilation.Assembly.Identity.Name;
        FactsMethod startup = new()
        {
            Id = "S:" + assembly,
            Type = entryPoint == null ? null : ImplMap.TypeNodeId(entryPoint.ContainingType.ToDisplayString()),
            Project = context.Project,
            Name = assembly + " startup",
            File = context.File,
            Line = LineOf(unit.Members.OfType<GlobalStatementSyntax>().First().GetFirstToken()),
            Entry = "main",
            Public = true,
        };
        context.Methods[startup.Id] = startup;

        StepWalker walker = new(context, startup);
        foreach (GlobalStatementSyntax statement in unit.Members.OfType<GlobalStatementSyntax>())
        {
            walker.Visit(statement);
        }
    }

    private static int LineOf(SyntaxToken token)
    {
        return token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    }

    /// <summary>What the repository declares, for resolving the calls its method bodies make.</summary>
    private sealed class Catalog
    {
        private readonly Dictionary<string, HashSet<string>> _methodsByAssembly =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, SortedDictionary<string, string>> _implementations =
            new(StringComparer.Ordinal);

        /// <summary>Records a type's methods and, outside tests, what they implement.</summary>
        public void Declare(string assembly, INamedTypeSymbol type, bool isTest)
        {
            if (!_methodsByAssembly.TryGetValue(assembly, out HashSet<string>? declared))
            {
                _methodsByAssembly[assembly] = declared = new HashSet<string>(StringComparer.Ordinal);
            }

            foreach (IMethodSymbol method in type.GetMembers().OfType<IMethodSymbol>())
            {
                string? id = DocumentationCommentId.CreateDeclarationId(method);
                if (id != null && !method.IsImplicitlyDeclared)
                {
                    declared.Add(id);
                }
            }

            // Test doubles would make every faked interface look as if it had several implementations.
            if (isTest || type.IsAbstract || type.TypeKind is not (TypeKind.Class or TypeKind.Struct))
            {
                return;
            }

            foreach (INamedTypeSymbol contract in type.AllInterfaces)
            {
                foreach (IMethodSymbol member in contract.GetMembers().OfType<IMethodSymbol>())
                {
                    if (type.FindImplementationForInterfaceMember(member) is IMethodSymbol implementation
                        && implementation.OriginalDefinition.Locations.Any(location => location.IsInSource))
                    {
                        AddImplementation(member, implementation);
                    }
                }
            }

            foreach (IMethodSymbol method in type.GetMembers().OfType<IMethodSymbol>())
            {
                for (IMethodSymbol? overridden = method.OverriddenMethod; overridden != null; overridden = overridden.OverriddenMethod)
                {
                    if (overridden.IsAbstract)
                    {
                        AddImplementation(overridden, method);
                    }
                }
            }
        }

        /// <summary>Whether the repository declares <paramref name="method"/>, in source or as a package.</summary>
        public bool Declares(IMethodSymbol method, string id)
        {
            return method.ContainingAssembly is IAssemblySymbol assembly
                && _methodsByAssembly.TryGetValue(assembly.Identity.Name, out HashSet<string>? declared)
                && declared.Contains(id);
        }

        /// <summary>The non-test implementations of an interface or abstract method: id to display name.</summary>
        public IReadOnlyDictionary<string, string>? Implementations(string id)
        {
            return _implementations.GetValueOrDefault(id);
        }

        private void AddImplementation(IMethodSymbol contract, IMethodSymbol implementation)
        {
            string? contractId = DocumentationCommentId.CreateDeclarationId(contract.OriginalDefinition);
            string? id = DocumentationCommentId.CreateDeclarationId(implementation.OriginalDefinition);
            if (contractId == null || id == null)
            {
                return;
            }

            if (!_implementations.TryGetValue(contractId, out SortedDictionary<string, string>? found))
            {
                _implementations[contractId] = found = new SortedDictionary<string, string>(StringComparer.Ordinal);
            }

            found[id] = implementation.ContainingType.Name + "." + contract.Name;
        }
    }

    private sealed record FileContext(
        Catalog Catalog,
        SemanticModel Model,
        string Project,
        string File,
        Dictionary<string, FactsMethod> Methods);

    /// <summary>Records one method body's calls in the order they would run.</summary>
    private sealed class StepWalker : CSharpSyntaxWalker
    {
        private readonly FileContext _context;
        private readonly FactsMethod _owner;
        private readonly HashSet<string> _tables = new(StringComparer.Ordinal);

        public StepWalker(FileContext context, FactsMethod owner)
        {
            _context = context;
            _owner = owner;
        }

        public override void VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            if (TryAddRoute(node))
            {
                return;
            }

            // The receiver and the arguments run before the call itself.
            base.VisitInvocationExpression(node);
            Record(node);
        }

        public override void VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
        {
            base.VisitMemberAccessExpression(node);
            RecordTable(node);
        }

        public override void VisitIdentifierName(IdentifierNameSyntax node)
        {
            // Inside a context class the tables are named without a receiver.
            if (node.Parent is not MemberAccessExpressionSyntax access || access.Expression == node)
            {
                RecordTable(node);
            }
        }

        private void RecordTable(ExpressionSyntax node)
        {
            if (_context.Model.GetSymbolInfo(node).Symbol is IPropertySymbol
                {
                    Type: INamedTypeSymbol { Name: "DbSet", TypeArguments.Length: 1 } set,
                }
                && set.ContainingNamespace.ToDisplayString().StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal))
            {
                string label = set.TypeArguments[0].Name + " table";
                if (_tables.Add(label))
                {
                    Add(new FactsStep { External = "database", Label = label, Line = LineOf(node.GetFirstToken()) });
                }
            }
        }

        private void Record(InvocationExpressionSyntax node)
        {
            SymbolInfo info = _context.Model.GetSymbolInfo(node);
            if ((info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is not IMethodSymbol called)
            {
                return;
            }

            IMethodSymbol definition = (called.ReducedFrom ?? called).OriginalDefinition;
            if (definition.MethodKind is MethodKind.LocalFunction or MethodKind.DelegateInvoke)
            {
                // A local function's body is already part of the method being walked.
                return;
            }

            int line = LineOf(node.GetFirstToken());
            string? id = DocumentationCommentId.CreateDeclarationId(definition);
            if (id != null && _context.Catalog.Declares(definition, id))
            {
                string label = definition.ContainingType.Name + "." + definition.Name;
                IReadOnlyDictionary<string, string>? found = definition.ContainingType.TypeKind == TypeKind.Interface
                    || definition.IsAbstract
                    ? _context.Catalog.Implementations(id)
                    : null;
                if (found is { Count: 1 })
                {
                    (id, label) = (found.Keys.First(), found.Values.First());
                }
                else if (found is { Count: > 1 })
                {
                    label += " (" + found.Count + " implementations)";
                }

                Add(new FactsStep { Method = id, Label = label, Line = line });
                return;
            }

            if (definition.ContainingType is not INamedTypeSymbol declaring)
            {
                return;
            }

            string? kind = Boundaries.Classify(
                declaring.ContainingNamespace.ToDisplayString(), declaring.Name, definition.Name);
            if (kind != null)
            {
                Add(new FactsStep { External = kind, Label = ReceiverName(node, declaring) + "." + definition.Name, Line = line });
            }
        }

        /// <summary>
        /// The type the call is made on when that says more than the declaring type: an
        /// <c>OrdersContext.SaveChangesAsync</c> rather than a <c>DbContext.SaveChangesAsync</c>.
        /// </summary>
        private string ReceiverName(InvocationExpressionSyntax node, INamedTypeSymbol declaring)
        {
            if (node.Expression is MemberAccessExpressionSyntax access
                && _context.Model.GetTypeInfo(access.Expression).Type is INamedTypeSymbol receiver
                && new[] { "Context", "Client", "Connection", "Command" }
                    .Any(suffix => receiver.Name.EndsWith(suffix, StringComparison.Ordinal)))
            {
                return receiver.Name;
            }

            return declaring.Name;
        }

        private void Add(FactsStep step)
        {
            FactsStep? last = _owner.Steps.Count > 0 ? _owner.Steps[^1] : null;
            bool repeat = last != null && last.Method == step.Method && last.External == step.External
                && last.Label == step.Label;
            if (!repeat && _owner.Steps.Count < MaximumSteps)
            {
                _owner.Steps.Add(step);
            }
        }

        /// <summary>
        /// A minimal API registration such as <c>app.MapGet("/orders", handler)</c> becomes an entry
        /// point of its own, so its handler's calls don't read as part of startup.
        /// </summary>
        private bool TryAddRoute(InvocationExpressionSyntax node)
        {
            if (node.Expression is not MemberAccessExpressionSyntax access
                || !RouteMaps.Contains(access.Name.Identifier.ValueText)
                || node.ArgumentList.Arguments.Count < 2
                || _context.Model.GetConstantValue(node.ArgumentList.Arguments[0].Expression).Value is not string template)
            {
                return false;
            }

            ExpressionSyntax handler = node.ArgumentList.Arguments[1].Expression;
            string verb = access.Name.Identifier.ValueText["Map".Length..].ToUpperInvariant();
            string route = verb + " " + JoinRoute(GroupPrefix(access.Expression), template.TrimStart('/'));
            int line = LineOf(access.Name.Identifier);
            FactsMethod endpoint = new()
            {
                Id = "R:" + route + "@" + _context.File + ":" + line,
                Project = _context.Project,
                Name = route,
                File = _context.File,
                Line = line,
                Entry = "http",
                Route = route,
                Public = true,
            };

            StepWalker walker = new(_context, endpoint);
            if (handler is AnonymousFunctionExpressionSyntax lambda)
            {
                walker.Visit(lambda.Body);
            }
            else
            {
                // A method group: the handler is the one call the route makes.
                SymbolInfo info = _context.Model.GetSymbolInfo(handler);
                if ((info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is not IMethodSymbol target
                    || DocumentationCommentId.CreateDeclarationId(target.OriginalDefinition) is not string id)
                {
                    return false;
                }

                walker.Add(new FactsStep
                {
                    Method = id,
                    Label = target.ContainingType.Name + "." + target.Name,
                    Line = line,
                });
            }

            _context.Methods.TryAdd(endpoint.Id, endpoint);
            Visit(access.Expression);
            return true;
        }

        /// <summary>The prefix of a route group, whether chained or held in a local.</summary>
        private string? GroupPrefix(ExpressionSyntax receiver)
        {
            if (receiver is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } call)
            {
                string? outer = GroupPrefix(access.Expression);
                if (access.Name.Identifier.ValueText == "MapGroup" && call.ArgumentList.Arguments.Count > 0
                    && _context.Model.GetConstantValue(call.ArgumentList.Arguments[0].Expression).Value is string own)
                {
                    return JoinRoute(outer, own.TrimStart('/'));
                }

                return outer;
            }

            return _context.Model.GetSymbolInfo(receiver).Symbol is ILocalSymbol local
                && local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax()
                    is VariableDeclaratorSyntax { Initializer.Value: InvocationExpressionSyntax initializer }
                && initializer.SyntaxTree == receiver.SyntaxTree
                ? GroupPrefix(initializer)
                : null;
        }
    }
}

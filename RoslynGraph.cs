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
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.MSBuild;

namespace DigitalJeeves.ArchieGraph;

/// <summary>One call site found by <c>codegraph callers</c>.</summary>
/// <param name="Depth">1 for a direct caller, 2 for a caller of a caller, and so on.</param>
/// <param name="File">The repository-relative file holding the call site.</param>
/// <param name="Line">The 1-based line of the call site.</param>
/// <param name="Caller">The display string of the calling symbol.</param>
/// <param name="Member">The display string of the member being called.</param>
public sealed record CallerSite(int Depth, string File, int Line, string Caller, string Member);

/// <summary>What one <c>emit</c> produced, including the numbers the acceptance gate records.</summary>
/// <param name="Document">The map to serialize.</param>
/// <param name="Duration">Wall time from project load to the finished document.</param>
/// <param name="TypeNodes">Type nodes.</param>
/// <param name="FileNodes">File nodes.</param>
/// <param name="AllEdges">Distinct edges before the cross-file filter.</param>
/// <param name="CrossFileEdges">Distinct edges kept by default.</param>
/// <param name="Tests">Fixture-style test methods.</param>
/// <param name="TestsWithTypes">Tests that name at least one <c>src/</c> type.</param>
/// <param name="TestTypePairs">Test to type attributions.</param>
/// <param name="CompilationErrors">Compilation errors across the scoped projects.</param>
/// <param name="CompilationErrorSamples">The first few error messages, for the refusal path.</param>
/// <param name="WorkspaceFailures">MSBuild workspace diagnostics.</param>
/// <param name="TypesPerProject">Type nodes per loaded project name.</param>
/// <param name="PhaseSeconds">Wall seconds per extraction phase, for the measurement gate.</param>
public sealed record EmitResult(
    ImplMapDocument Document,
    TimeSpan Duration,
    int TypeNodes,
    int FileNodes,
    int AllEdges,
    int CrossFileEdges,
    int Tests,
    int TestsWithTypes,
    int TestTypePairs,
    int CompilationErrors,
    IReadOnlyList<string> CompilationErrorSamples,
    IReadOnlyList<string> WorkspaceFailures,
    IReadOnlyDictionary<string, int> TypesPerProject,
    IReadOnlyDictionary<string, double> PhaseSeconds);

/// <summary>
/// A loaded Roslyn view of the four projects the map covers, with the target framework pinned.
/// </summary>
/// <remarks>
/// A multi-target <c>.csproj</c> loads once per target framework (<c>Jackcess(net10.0)</c>,
/// <c>Jackcess(net48)</c>). Keeping both halves doubles every node and duplicates every caller,
/// so the session drops the suffixed projects that do not match <c>tfm</c> and keeps the
/// unsuffixed single-target projects (the test projects carry no suffix; requiring one silently
/// loses them).
/// </remarks>
public sealed class CodeGraphSession : IDisposable
{
    /// <summary>The default pinned target framework.</summary>
    public const string DefaultTfm = "net10.0";

    /// <summary>The four projects the map covers, repository-relative.</summary>
    public static readonly IReadOnlyList<string> ScopeProjects = new[]
    {
        "src/Jackcess/Jackcess.csproj",
        "src/Jackcess.Data/Jackcess.Data.csproj",
        "tests/Jackcess.Tests/Jackcess.Tests.csproj",
        "tests/Jackcess.Data.Tests/Jackcess.Data.Tests.csproj",
    };

    private readonly MSBuildWorkspace _workspace;
    private readonly Dictionary<string, Compilation> _compilations = new(StringComparer.Ordinal);

    private CodeGraphSession(MSBuildWorkspace workspace, Solution solution, IReadOnlyList<string> failures, double loadSeconds)
    {
        _workspace = workspace;
        Solution = solution;
        WorkspaceFailures = failures;
        LoadSeconds = loadSeconds;
    }

    /// <summary>The solution after the target-framework and project-scope filters.</summary>
    public Solution Solution { get; }

    /// <summary>Seconds spent from <see cref="OpenAsync"/> entry to the filtered solution.</summary>
    public double LoadSeconds { get; }

    /// <summary>MSBuild workspace diagnostics, most of them expected noise from removed projects.</summary>
    public IReadOnlyList<string> WorkspaceFailures { get; }

    /// <summary>Loads the four projects and pins one target framework.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="tfm">The target framework to keep.</param>
    /// <returns>The loaded session; dispose it when the query is finished.</returns>
    /// <exception cref="InvalidOperationException">A scoped project could not be loaded.</exception>
    public static async Task<CodeGraphSession> OpenAsync(string root, string tfm)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(tfm);

        Stopwatch load = Stopwatch.StartNew();
        string[] scoped = ScopeProjects
            .Select(relative => Path.GetFullPath(Path.Combine(root, relative)))
            .ToArray();

        foreach (string project in scoped)
        {
            if (!File.Exists(project))
            {
                throw new InvalidOperationException("scoped project not found: " + project);
            }
        }

        MSBuildLocator.RegisterDefaults();

        List<string> failures = new();
        Dictionary<string, string> properties = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Configuration"] = "Release",
        };

        MSBuildWorkspace workspace = MSBuildWorkspace.Create(properties);
        workspace.RegisterWorkspaceFailedHandler(
            eventArgs => failures.Add(
                eventArgs.Diagnostic.Kind + ": " + eventArgs.Diagnostic.Message));

        try
        {
            foreach (string project in scoped)
            {
                await workspace.OpenProjectAsync(project).ConfigureAwait(false);
            }
        }
        catch
        {
            workspace.Dispose();
            throw;
        }

        Solution solution = workspace.CurrentSolution;

        // 1. Pin the TFM. Suffixed projects must match; unsuffixed (single-target) projects stay.
        List<Project> drop = solution.Projects
            .Where(project => project.Name.EndsWith(')')
                && !project.Name.EndsWith("(" + tfm + ")", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // 2. Scope to the four projects. A referenced project (tools/locksmoke) is not the map's.
        drop.AddRange(solution.Projects.Where(project =>
            !drop.Contains(project)
            && (project.FilePath == null
                || !scoped.Contains(Path.GetFullPath(project.FilePath), StringComparer.OrdinalIgnoreCase))));

        foreach (Project project in drop)
        {
            solution = solution.RemoveProject(project.Id);
        }

        CodeGraphSession session = new(workspace, solution, failures, load.Elapsed.TotalSeconds);
        foreach (Project project in solution.Projects)
        {
            Compilation? compilation = await project.GetCompilationAsync().ConfigureAwait(false);
            if (compilation != null && project.FilePath != null)
            {
                session._compilations[Path.GetFullPath(project.FilePath)] = compilation;
            }
        }

        return session;
    }

    /// <summary>Returns the scoped projects with their compilations, ordinal by name.</summary>
    /// <returns>The loaded project pairs.</returns>
    public IReadOnlyList<(Project Project, Compilation Compilation)> GetCompilations()
    {
        List<(Project, Compilation)> compilations = new();
        foreach (Project project in Solution.Projects)
        {
            if (project.FilePath != null
                && _compilations.TryGetValue(Path.GetFullPath(project.FilePath), out Compilation? compilation))
            {
                compilations.Add((project, compilation));
            }
        }

        compilations.Sort(static (left, right) => string.CompareOrdinal(left.Item1.Name, right.Item1.Name));
        return compilations;
    }

    /// <summary>
    /// Returns <paramref name="path"/> relative to <paramref name="root"/>, slash-separated.
    /// </summary>
    /// <param name="root">The repository root.</param>
    /// <param name="path">An absolute path.</param>
    /// <returns>The relative path, or the input when it is not under the root.</returns>
    public static string RelativePath(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        return relative.Replace('\\', '/');
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _workspace.Dispose();
    }
}

/// <summary>Builds the map from Roslyn's semantic model, and answers live caller queries.</summary>
public static class RoslynGraph
{
    /// <summary>Extracts the map from the working tree.</summary>
    /// <param name="session">The loaded session.</param>
    /// <param name="root">The repository root.</param>
    /// <param name="allEdges">Keep intra-file edges as well as cross-file edges.</param>
    /// <returns>The document and the measurements the acceptance gate records.</returns>
    public static async Task<EmitResult> EmitAsync(CodeGraphSession session, string root, bool allEdges)
    {
        ArgumentNullException.ThrowIfNull(session);
        Stopwatch duration = Stopwatch.StartNew();

        IReadOnlyDictionary<string, string> sources = GitBlobs.WorkingTree(root);
        ImplMapDocument document = new();
        foreach ((string path, string oid) in sources)
        {
            document.Sources[path] = oid;
        }

        // Nodes.
        Dictionary<INamedTypeSymbol, ImplMapNode> nodesBySymbol =
            new(SymbolEqualityComparer.Default);
        Dictionary<string, int> typesPerProject = new(StringComparer.Ordinal);
        Dictionary<string, double> phases = new(StringComparer.Ordinal);
        List<string> compilationErrorSamples = new();
        int compilationErrors = 0;

        Stopwatch phase = Stopwatch.StartNew();
        foreach ((Project project, Compilation compilation) in session.GetCompilations())
        {
            int projectTypes = 0;
            foreach (INamedTypeSymbol type in SourceTypes(compilation.Assembly.GlobalNamespace))
            {
                string? file = PrimaryFile(root, type, sources);
                if (file == null)
                {
                    continue;
                }

                Location? location = PrimaryLocation(type, root, sources);
                ImplMapNode node = new()
                {
                    Id = ImplMap.TypeNodeId(type.ToDisplayString()),
                    Kind = "type",
                    File = file,
                    Line = location == null ? 1 : location.GetLineSpan().StartLinePosition.Line + 1,
                    Visibility = VisibilityOf(type),
                };

                if (nodesBySymbol.ContainsKey(type))
                {
                    continue;
                }

                nodesBySymbol[type] = node;
                document.Nodes.Add(node);
                projectTypes++;
            }

            typesPerProject[project.Name] = projectTypes;
            Stopwatch diagnostics = Stopwatch.StartNew();
            foreach (Diagnostic diagnostic in compilation.GetDiagnostics())
            {
                if (diagnostic.Severity != DiagnosticSeverity.Error)
                {
                    continue;
                }

                compilationErrors++;
                if (compilationErrorSamples.Count < 5)
                {
                    compilationErrorSamples.Add(diagnostic.ToString());
                }
            }

            diagnostics.Stop();
            phases["diagnostics"] = phases.GetValueOrDefault("diagnostics") + diagnostics.Elapsed.TotalSeconds;
        }

        phase.Stop();
        phases["nodes"] = phase.Elapsed.TotalSeconds - phases.GetValueOrDefault("diagnostics");

        foreach (string file in sources.Keys)
        {
            document.Nodes.Add(new ImplMapNode
            {
                Id = ImplMap.FileNodeId(file),
                Kind = "file",
                File = file,
            });
        }

        HashSet<string> typeIds = new(
            document.Nodes.Where(node => node.Kind == "type").Select(node => node.Id),
            StringComparer.Ordinal);

        // Edges.
        phase.Restart();
        HashSet<string> allEdgeKeys = new(StringComparer.Ordinal);
        HashSet<string> crossFileKeys = new(StringComparer.Ordinal);
        foreach ((Project project, Compilation compilation) in session.GetCompilations())
        {
            foreach (Document document2 in project.Documents)
            {
                if (document2.FilePath == null)
                {
                    continue;
                }

                string relative = CodeGraphSession.RelativePath(root, document2.FilePath);
                if (!document.Sources.ContainsKey(relative))
                {
                    continue;
                }

                SyntaxTree? tree = await document2.GetSyntaxTreeAsync().ConfigureAwait(false);
                if (tree == null)
                {
                    continue;
                }

                SyntaxNode syntaxRoot = await tree.GetRootAsync().ConfigureAwait(false);
                SemanticModel model = compilation.GetSemanticModel(tree);
                foreach (SimpleNameSyntax name in syntaxRoot.DescendantNodes().OfType<SimpleNameSyntax>())
                {
                    if (model.GetSymbolInfo(name).Symbol is not INamedTypeSymbol target
                        || !nodesBySymbol.TryGetValue(target, out ImplMapNode? targetNode))
                    {
                        continue;
                    }

                    BaseTypeDeclarationSyntax? ownerDeclaration =
                        name.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault();
                    if (ownerDeclaration == null
                        || model.GetDeclaredSymbol(ownerDeclaration) is not INamedTypeSymbol owner
                        || !nodesBySymbol.TryGetValue(owner, out ImplMapNode? ownerNode))
                    {
                        continue;
                    }

                    if (string.Equals(ownerNode.Id, targetNode.Id, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string kind = KindOf(name, ownerDeclaration, target);
                    string key = ownerNode.Id + "\n" + kind + "\n" + targetNode.Id;
                    allEdgeKeys.Add(key);
                    if (!string.Equals(ownerNode.File, targetNode.File, StringComparison.Ordinal))
                    {
                        crossFileKeys.Add(key);
                    }
                }
            }
        }

        HashSet<string> kept = allEdges ? allEdgeKeys : crossFileKeys;
        foreach (string key in kept)
        {
            string[] parts = key.Split('\n');
            document.Edges.Add(new ImplMapEdge { From = parts[0], Kind = parts[1], To = parts[2] });
        }

        phase.Stop();
        phases["edges"] = phase.Elapsed.TotalSeconds;

        // Tests: [Fact]/[Theory] methods and the src/ types their bodies name. Hints, not coverage.
        phase.Restart();
        HashSet<string> sourceTypeIds = new(
            document.Nodes
                .Where(node => node.Kind == "type" && node.File.StartsWith("src/", StringComparison.Ordinal))
                .Select(node => node.Id),
            StringComparer.Ordinal);

        int testsWithTypes = 0;
        int testTypePairs = 0;
        foreach ((Project project, Compilation compilation) in session.GetCompilations())
        {
            if (project.FilePath == null
                || !CodeGraphSession.RelativePath(root, project.FilePath).StartsWith("tests/", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (Document testDocument in project.Documents)
            {
                if (testDocument.FilePath == null)
                {
                    continue;
                }

                string relative = CodeGraphSession.RelativePath(root, testDocument.FilePath);
                if (!document.Sources.ContainsKey(relative))
                {
                    continue;
                }

                SyntaxTree? tree = await testDocument.GetSyntaxTreeAsync().ConfigureAwait(false);
                if (tree == null)
                {
                    continue;
                }

                SyntaxNode syntaxRoot = await tree.GetRootAsync().ConfigureAwait(false);
                SemanticModel model = compilation.GetSemanticModel(tree);
                foreach (MethodDeclarationSyntax method in syntaxRoot.DescendantNodes().OfType<MethodDeclarationSyntax>())
                {
                    if (model.GetDeclaredSymbol(method) is not IMethodSymbol symbol || !IsTestMethod(symbol))
                    {
                        continue;
                    }

                    SortedSet<string> exercises = new(StringComparer.Ordinal);
                    foreach (SimpleNameSyntax name in method.DescendantNodes().OfType<SimpleNameSyntax>())
                    {
                        if (model.GetSymbolInfo(name).Symbol is INamedTypeSymbol named
                            && nodesBySymbol.TryGetValue(named, out ImplMapNode? node)
                            && sourceTypeIds.Contains(node.Id))
                        {
                            exercises.Add(node.Id);
                        }
                    }

                    document.Tests.Add(new ImplMapTest
                    {
                        Test = symbol.ContainingType.ToDisplayString() + "." + symbol.Name,
                        File = relative,
                        Exercises = exercises.ToList(),
                    });

                    testTypePairs += exercises.Count;
                    if (exercises.Count > 0)
                    {
                        testsWithTypes++;
                    }
                }
            }
        }

        // The map can only be canonical if the ids are unique and every edge closes.
        phase.Stop();
        phases["tests"] = phase.Elapsed.TotalSeconds;
        phase.Restart();
        ImplMap.Normalize(document);
        IReadOnlyList<string> problems = ImplMap.Validate(document);
        phase.Stop();
        phases["normalize"] = phase.Elapsed.TotalSeconds;
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "the extracted map is not well formed:" + Environment.NewLine
                + string.Join(Environment.NewLine, problems.Select(problem => "  " + problem)));
        }

        duration.Stop();
        return new EmitResult(
            document,
            duration.Elapsed,
            document.Nodes.Count(node => node.Kind == "type"),
            document.Nodes.Count(node => node.Kind == "file"),
            allEdgeKeys.Count,
            crossFileKeys.Count,
            document.Tests.Count,
            testsWithTypes,
            testTypePairs,
            compilationErrors,
            compilationErrorSamples,
            session.WorkspaceFailures,
            typesPerProject,
            phases);
    }

    /// <summary>Finds the call sites of <paramref name="symbolText"/> up to <paramref name="depth"/> levels.</summary>
    /// <param name="session">The loaded session.</param>
    /// <param name="root">The repository root.</param>
    /// <param name="symbolText">A type name, a <c>Type.Member</c>, or a bare member name.</param>
    /// <param name="depth">1 for direct callers; N walks N levels.</param>
    /// <returns>The distinct call sites, ordinal by (depth, file, line, caller).</returns>
    /// <exception cref="InvalidOperationException">The symbol could not be resolved.</exception>
    public static async Task<IReadOnlyList<CallerSite>> FindCallersAsync(
        CodeGraphSession session,
        string root,
        string symbolText,
        int depth)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolText);

        IReadOnlyList<ISymbol> targets = ResolveTargets(session, symbolText);
        if (targets.Count == 0)
        {
            throw new InvalidOperationException("no type or member matched '" + symbolText + "' in the scoped projects");
        }

        List<CallerSite> sites = new();
        HashSet<string> seen = new(StringComparer.Ordinal);
        IReadOnlyList<ISymbol> current = targets;
        for (int level = 1; level <= Math.Max(1, depth); level++)
        {
            List<ISymbol> next = new();
            foreach (ISymbol target in current)
            {
                IEnumerable<SymbolCallerInfo> callers = await SymbolFinder
                    .FindCallersAsync(target, session.Solution)
                    .ConfigureAwait(false);

                foreach (SymbolCallerInfo caller in callers)
                {
                    foreach (Location location in caller.Locations)
                    {
                        FileLinePositionSpan span = location.GetLineSpan();
                        string file = CodeGraphSession.RelativePath(root, span.Path);
                        int line = span.StartLinePosition.Line + 1;
                        string key = file + "\n" + line + "\n" + caller.CallingSymbol.ToDisplayString();
                        if (!seen.Add(key))
                        {
                            continue;
                        }

                        sites.Add(new CallerSite(
                            level,
                            file,
                            line,
                            caller.CallingSymbol.ToDisplayString(),
                            target.ToDisplayString()));
                    }

                    if (caller.CallingSymbol is IMethodSymbol method)
                    {
                        next.Add(method);
                    }
                }
            }

            current = next.Distinct(SymbolEqualityComparer.Default).ToList();
            if (current.Count == 0)
            {
                break;
            }
        }

        sites.Sort(static (left, right) =>
        {
            int byDepth = left.Depth.CompareTo(right.Depth);
            if (byDepth != 0)
            {
                return byDepth;
            }

            int byFile = string.CompareOrdinal(left.File, right.File);
            return byFile != 0 ? byFile : left.Line.CompareTo(right.Line);
        });

        return sites;
    }

    /// <summary>Resolves a command-line symbol against the scoped compilations.</summary>
    /// <param name="session">The loaded session.</param>
    /// <param name="symbolText">A type name, <c>Type.Member</c>, or bare member name.</param>
    /// <returns>The matching members, or the type itself when no member is named.</returns>
    public static IReadOnlyList<ISymbol> ResolveTargets(CodeGraphSession session, string symbolText)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolText);

        List<INamedTypeSymbol> types = new();
        foreach ((_, Compilation compilation) in session.GetCompilations())
        {
            foreach (INamedTypeSymbol type in SourceTypes(compilation.Assembly.GlobalNamespace))
            {
                types.Add(type);
            }
        }

        // A bare type name first: `TableImpl`, `Jackcess.Impl.TableImpl`, or a nested suffix.
        List<INamedTypeSymbol> typeMatches = types
            .Where(type => Matches(type, symbolText))
            .ToList();
        if (typeMatches.Count > 0)
        {
            return typeMatches.Cast<ISymbol>().ToList();
        }

        // Then Type.Member, longest type prefix first so a dotted type name is not split too early.
        for (int dot = symbolText.LastIndexOf('.'); dot > 0; dot = symbolText.LastIndexOf('.', dot - 1))
        {
            string typeText = symbolText[..dot];
            string memberText = symbolText[(dot + 1)..];
            List<INamedTypeSymbol> owners = types.Where(type => Matches(type, typeText)).ToList();
            if (owners.Count == 0)
            {
                continue;
            }

            List<ISymbol> members = new();
            foreach (INamedTypeSymbol owner in owners)
            {
                members.AddRange(owner.GetMembers(memberText));
            }

            if (members.Count > 0)
            {
                return members;
            }
        }

        // Finally a bare member name across every scoped type.
        List<ISymbol> bare = new();
        foreach (INamedTypeSymbol type in types)
        {
            bare.AddRange(type.GetMembers(symbolText));
        }

        return bare;
    }

    private static bool Matches(INamedTypeSymbol type, string text)
    {
        return string.Equals(type.ToDisplayString(), text, StringComparison.Ordinal)
            || string.Equals(type.MetadataName, text, StringComparison.Ordinal)
            || string.Equals(type.Name, text, StringComparison.Ordinal)
            || type.ToDisplayString().EndsWith("." + text, StringComparison.Ordinal);
    }

    private static bool IsTestMethod(IMethodSymbol symbol)
    {
        foreach (AttributeData attribute in symbol.GetAttributes())
        {
            for (INamedTypeSymbol? current = attribute.AttributeClass; current != null; current = current.BaseType)
            {
                if (current.Name is "FactAttribute" or "TheoryAttribute")
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string KindOf(
        SimpleNameSyntax name,
        BaseTypeDeclarationSyntax ownerDeclaration,
        INamedTypeSymbol target)
    {
        bool inBaseList = name.Ancestors()
            .OfType<BaseTypeSyntax>()
            .Any(baseType => ownerDeclaration.Span.Contains(baseType.Span));
        if (!inBaseList)
        {
            return "references";
        }

        return target.TypeKind == TypeKind.Interface ? "implements" : "inherits";
    }

    private static string VisibilityOf(INamedTypeSymbol symbol)
    {
        return symbol.DeclaredAccessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            Accessibility.Protected => "protected",
            Accessibility.Private => "private",
            Accessibility.ProtectedOrInternal => "protected internal",
            Accessibility.ProtectedAndInternal => "private protected",
            _ => "default",
        };
    }

    /// <summary>Returns the file that declares <paramref name="type"/>, or <c>null</c> when untracked.</summary>
    private static string? PrimaryFile(
        string root,
        INamedTypeSymbol type,
        IReadOnlyDictionary<string, string> sources)
    {
        string? best = null;
        int bestLine = int.MaxValue;
        foreach (SyntaxReference reference in type.DeclaringSyntaxReferences)
        {
            string relative = CodeGraphSession.RelativePath(root, reference.SyntaxTree.FilePath);
            int line = reference.SyntaxTree.GetText().Lines.GetLineFromPosition(reference.Span.Start).LineNumber;
            if (!sources.ContainsKey(relative))
            {
                continue;
            }

            if (best == null || string.CompareOrdinal(relative, best) < 0
                || (string.Equals(relative, best, StringComparison.Ordinal) && line < bestLine))
            {
                best = relative;
                bestLine = line;
            }
        }

        return best;
    }

    private static Location? PrimaryLocation(
        INamedTypeSymbol type,
        string root,
        IReadOnlyDictionary<string, string> sources)
    {
        Location? best = null;
        string? bestFile = null;
        foreach (SyntaxReference reference in type.DeclaringSyntaxReferences)
        {
            string relative = CodeGraphSession.RelativePath(root, reference.SyntaxTree.FilePath);
            if (!sources.ContainsKey(relative))
            {
                continue;
            }

            Location candidate = reference.GetSyntax().GetLocation();
            if (best == null
                || string.CompareOrdinal(relative, bestFile) < 0
                || (string.Equals(relative, bestFile, StringComparison.Ordinal)
                    && candidate.GetLineSpan().StartLinePosition.Line
                        < best.GetLineSpan().StartLinePosition.Line))
            {
                best = candidate;
                bestFile = relative;
            }
        }

        return best;
    }

    private static IEnumerable<INamedTypeSymbol> SourceTypes(INamespaceSymbol container)
    {
        foreach (INamespaceSymbol child in container.GetNamespaceMembers())
        {
            foreach (INamedTypeSymbol type in SourceTypes(child))
            {
                yield return type;
            }
        }

        foreach (INamedTypeSymbol type in container.GetTypeMembers())
        {
            foreach (INamedTypeSymbol found in SourceTypes(type))
            {
                yield return found;
            }
        }
    }

    private static IEnumerable<INamedTypeSymbol> SourceTypes(INamedTypeSymbol type)
    {
        if (type.DeclaringSyntaxReferences.Length > 0)
        {
            yield return type;
        }

        foreach (INamedTypeSymbol nested in type.GetTypeMembers())
        {
            foreach (INamedTypeSymbol found in SourceTypes(nested))
            {
                yield return found;
            }
        }
    }
}

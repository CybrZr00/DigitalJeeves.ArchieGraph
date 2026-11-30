namespace DigitalJeeves.ArchieGraph.Docs;

/// <summary>Structural findings over a <see cref="CodeModel"/>. Every result has a stable order.</summary>
public static class Analysis
{
    /// <summary>
    /// The groups of nodes that depend on each other in a loop (strongly connected components of more
    /// than one node), largest first.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> Cycles(IEnumerable<GroupEdge> edges)
    {
        ArgumentNullException.ThrowIfNull(edges);
        SortedDictionary<string, SortedSet<string>> graph = new(StringComparer.Ordinal);
        foreach (GroupEdge edge in edges)
        {
            Node(graph, edge.From).Add(edge.To);
            Node(graph, edge.To);
        }

        // Tarjan's algorithm with an explicit stack: a long chain of dependencies must not overflow.
        Dictionary<string, int> index = new(StringComparer.Ordinal);
        Dictionary<string, int> low = new(StringComparer.Ordinal);
        Stack<string> open = new();
        HashSet<string> onStack = new(StringComparer.Ordinal);
        List<IReadOnlyList<string>> found = new();
        int next = 0;

        foreach (string start in graph.Keys)
        {
            if (index.ContainsKey(start))
            {
                continue;
            }

            Stack<(string Node, IEnumerator<string> Targets)> work = new();
            Visit(start);
            while (work.Count > 0)
            {
                (string node, IEnumerator<string> targets) = work.Peek();
                if (targets.MoveNext())
                {
                    string target = targets.Current;
                    if (!index.TryGetValue(target, out int seen))
                    {
                        Visit(target);
                    }
                    else if (onStack.Contains(target))
                    {
                        low[node] = Math.Min(low[node], seen);
                    }

                    continue;
                }

                work.Pop();
                if (work.Count > 0)
                {
                    string parent = work.Peek().Node;
                    low[parent] = Math.Min(low[parent], low[node]);
                }

                if (low[node] == index[node])
                {
                    List<string> component = new();
                    string member;
                    do
                    {
                        member = open.Pop();
                        onStack.Remove(member);
                        component.Add(member);
                    }
                    while (member != node);

                    if (component.Count > 1)
                    {
                        component.Sort(StringComparer.Ordinal);
                        found.Add(component);
                    }
                }
            }

            void Visit(string node)
            {
                index[node] = low[node] = next++;
                open.Push(node);
                onStack.Add(node);
                work.Push((node, graph[node].GetEnumerator()));
            }
        }

        return found
            .OrderByDescending(component => component.Count)
            .ThenBy(component => component[0], StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The types most of the code depends on: a change to one of these travels furthest.</summary>
    public static IReadOnlyList<(ModelType Type, int Users)> Hotspots(CodeModel model, int count)
    {
        ArgumentNullException.ThrowIfNull(model);
        return model.SourceTypes
            .Select(type => (Type: type, Users: model.SourceFanIn(type.Id)))
            .Where(entry => entry.Users > 1)
            .OrderByDescending(entry => entry.Users)
            .ThenBy(entry => entry.Type.Id, StringComparer.Ordinal)
            .Take(count)
            .ToList();
    }

    /// <summary>The types with behaviour that no test names, most used first.</summary>
    public static IReadOnlyList<(ModelType Type, int Users)> Untested(CodeModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        HashSet<string> withBehaviour = TypesWithBehaviour(model);
        return model.SourceTypes
            .Where(type => withBehaviour.Contains(type.Id) && model.TestsNaming(type.Id).Count == 0)
            .Select(type => (Type: type, Users: model.SourceFanIn(type.Id)))
            .OrderByDescending(entry => entry.Users)
            .ThenBy(entry => entry.Type.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Classes with at least one method that calls something: the ones worth a test.</summary>
    public static HashSet<string> TypesWithBehaviour(CodeModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return model.Methods
            .Where(method => method.Type != null && method.Steps.Count > 0)
            .Select(method => method.Type!)
            .Where(id => model.Type(id) is { IsTest: false })
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Types nothing in the scan uses and that are not reached from outside: possibly dead, though
    /// reflection, configuration and serializers can use a type without naming it.
    /// </summary>
    public static IReadOnlyList<ModelType> Unreferenced(CodeModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        HashSet<string> entered = model.Methods
            .Where(method => method.Entry != null && method.Type != null)
            .Select(method => method.Type!)
            .ToHashSet(StringComparer.Ordinal);
        HashSet<string> called = model.Methods
            .SelectMany(method => method.Steps)
            .Select(step => model.Method(step.Method)?.Type)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        return model.SourceTypes
            .Where(type => type.Role == null && model.Incoming(type.Id).Count == 0
                && !entered.Contains(type.Id) && !called.Contains(type.Id)
                && !type.Name.EndsWith("Extensions", StringComparison.Ordinal)
                && type.Name != "Program")
            .ToList();
    }

    /// <summary>Entry points other than tests, grouped by how they are reached, then by name.</summary>
    public static IReadOnlyList<FactsMethod> EntryPoints(CodeModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        string[] order = ["main", "http", "page", "hub", "handler", "background"];
        return model.Methods
            .Where(method => method.Entry != null && method.Entry != "test")
            .OrderBy(method => Array.IndexOf(order, method.Entry))
            .ThenBy(method => method.Route ?? method.Name, StringComparer.Ordinal)
            .ThenBy(method => method.Id, StringComparer.Ordinal)
            .ToList();
    }

    private static SortedSet<string> Node(SortedDictionary<string, SortedSet<string>> graph, string key)
    {
        if (!graph.TryGetValue(key, out SortedSet<string>? targets))
        {
            graph[key] = targets = new SortedSet<string>(StringComparer.Ordinal);
        }

        return targets;
    }
}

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
using System.Text;

namespace DigitalJeeves.ArchieGraph;

/// <summary>
/// Answers questions from the committed map alone: no Roslyn, no project load. This is the path
/// agents should take, because the artifact is generated for machine consumption and is far too
/// large to read whole.
/// </summary>
public static class MapQuery
{
    /// <summary>Renders one type or file, its edges and its tests, within <paramref name="limit"/> rows per section.</summary>
    /// <param name="document">The map to read.</param>
    /// <param name="symbol">A type name, a dotted suffix, or a file path.</param>
    /// <param name="limit">The most rows to print per section.</param>
    /// <returns>A compact report; it names when a section was truncated.</returns>
    public static string Report(ImplMapDocument document, string symbol, int limit)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        IReadOnlyList<ImplMapNode> matches = FindNodes(document, symbol);
        if (matches.Count == 0)
        {
            return "codegraph: no node matches '" + symbol + "' in " + document.Sources.Count
                + " source file(s). The map is type-level: for a member name, use "
                + "`codegraph callers --symbol " + symbol + "`. If the type is new, regenerate "
                + "with: codegraph emit" + Environment.NewLine;
        }

        Dictionary<string, ImplMapNode> byId = document.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        Dictionary<string, List<ImplMapTest>> testsByType = new(StringComparer.Ordinal);
        foreach (ImplMapTest test in document.Tests)
        {
            foreach (string exercise in test.Exercises)
            {
                if (!testsByType.TryGetValue(exercise, out List<ImplMapTest>? list))
                {
                    list = new List<ImplMapTest>();
                    testsByType[exercise] = list;
                }

                list.Add(test);
            }
        }

        StringBuilder text = new();
        int shown = Math.Min(matches.Count, limit);
        if (matches.Count > shown)
        {
            text.Append("(").Append(matches.Count).Append(" node matches; showing ").Append(shown)
                .Append("; raise --limit to see more)").Append('\n');
        }

        for (int index = 0; index < shown; index++)
        {
            ImplMapNode node = matches[index];
            if (index > 0)
            {
                text.Append('\n');
            }

            text.Append(node.Id).Append("  ").Append(node.File);
            if (node.Line is int line)
            {
                text.Append(':').Append(line);
            }

            if (!string.IsNullOrEmpty(node.Visibility))
            {
                text.Append("  ").Append(node.Visibility);
            }

            text.Append('\n');

            if (node.Kind != "type")
            {
                AppendDeclaredTypes(text, document, node, limit);
                continue;
            }

            AppendEdges(text, document, byId, node.Id, outgoing: true, limit);
            AppendEdges(text, document, byId, node.Id, outgoing: false, limit);

            if (testsByType.TryGetValue(node.Id, out List<ImplMapTest>? tests))
            {
                text.Append("  tests (").Append(tests.Count).Append("):\n");
                foreach (ImplMapTest test in tests.Take(limit))
                {
                    text.Append("    ").Append(test.File).Append("  ").Append(test.Test).Append('\n');
                }

                if (tests.Count > limit)
                {
                    text.Append("    ... ").Append(tests.Count - limit).Append(" more\n");
                }
            }
        }

        return text.ToString();
    }

    /// <summary>Returns the nodes whose id or file matches <paramref name="symbol"/>, exact matches first.</summary>
    /// <param name="document">The map to search.</param>
    /// <param name="symbol">A type name, a dotted suffix, or a file path.</param>
    /// <returns>Ordinal by id after the exact matches.</returns>
    public static IReadOnlyList<ImplMapNode> FindNodes(ImplMapDocument document, string symbol)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);

        string trimmed = symbol.Trim();
        List<(int Rank, ImplMapNode Node)> ranked = new();
        foreach (ImplMapNode node in document.Nodes)
        {
            int rank = RankOf(node, trimmed);
            if (rank >= 0)
            {
                ranked.Add((rank, node));
            }
        }

        return ranked
            .OrderBy(item => item.Rank)
            .ThenBy(item => item.Node.Id, StringComparer.Ordinal)
            .Select(item => item.Node)
            .ToList();
    }

    private static int RankOf(ImplMapNode node, string symbol)
    {
        if (string.Equals(node.Id, symbol, StringComparison.Ordinal)
            || string.Equals(node.Id, "T:" + symbol, StringComparison.Ordinal)
            || string.Equals(node.Id, "F:" + symbol, StringComparison.Ordinal))
        {
            return 0;
        }

        string text = node.Id[2..];
        if (string.Equals(text, symbol, StringComparison.Ordinal)
            || string.Equals(node.File, symbol, StringComparison.Ordinal))
        {
            return 1;
        }

        if (text.EndsWith("." + symbol, StringComparison.Ordinal)
            || text.EndsWith("+" + symbol, StringComparison.Ordinal)
            || node.File.EndsWith("/" + symbol, StringComparison.Ordinal))
        {
            return 2;
        }

        return text.Contains(symbol, StringComparison.OrdinalIgnoreCase)
            || node.File.Contains(symbol, StringComparison.OrdinalIgnoreCase)
            ? 3
            : -1;
    }

    private static void AppendEdges(
        StringBuilder text,
        ImplMapDocument document,
        IReadOnlyDictionary<string, ImplMapNode> byId,
        string nodeId,
        bool outgoing,
        int limit)
    {
        List<ImplMapEdge> edges = document.Edges
            .Where(edge => string.Equals(outgoing ? edge.From : edge.To, nodeId, StringComparison.Ordinal))
            .OrderBy(edge => edge.Kind, StringComparer.Ordinal)
            .ThenBy(edge => outgoing ? edge.To : edge.From, StringComparer.Ordinal)
            .ToList();
        if (edges.Count == 0)
        {
            return;
        }

        text.Append(outgoing ? "  -> (" : "  <- (").Append(edges.Count).Append(")\n");
        foreach (IMapEdgeGroup group in Group(edges))
        {
            text.Append("    ").Append(group.Kind).Append(": ");
            List<string> labels = new();
            foreach (ImplMapEdge edge in group.Edges.Take(limit))
            {
                string other = outgoing ? edge.To : edge.From;
                labels.Add(Label(byId, other));
            }

            text.Append(string.Join(", ", labels));
            if (group.Edges.Count > limit)
            {
                text.Append(" ... ").Append(group.Edges.Count - limit).Append(" more");
            }

            text.Append('\n');
        }
    }

    private static void AppendDeclaredTypes(
        StringBuilder text,
        ImplMapDocument document,
        ImplMapNode fileNode,
        int limit)
    {
        List<ImplMapNode> types = document.Nodes
            .Where(node => node.Kind == "type" && string.Equals(node.File, fileNode.File, StringComparison.Ordinal))
            .ToList();
        text.Append("  declares (").Append(types.Count).Append("): ");
        text.Append(string.Join(", ", types.Take(limit).Select(type => type.Id[2..])));
        if (types.Count > limit)
        {
            text.Append(" ... ").Append(types.Count - limit).Append(" more");
        }

        text.Append('\n');
    }

    private static string Label(IReadOnlyDictionary<string, ImplMapNode> byId, string id)
    {
        return byId.TryGetValue(id, out ImplMapNode? node)
            ? node.Id[2..] + " (" + node.File + (node.Line is int line ? ":" + line : "") + ")"
            : id;
    }

    private static IEnumerable<IMapEdgeGroup> Group(IEnumerable<ImplMapEdge> edges)
    {
        List<IMapEdgeGroup> groups = new();
        foreach (ImplMapEdge edge in edges)
        {
            IMapEdgeGroup? last = groups.Count == 0 ? null : groups[^1];
            if (last == null || !string.Equals(last.Kind, edge.Kind, StringComparison.Ordinal))
            {
                last = new IMapEdgeGroup(edge.Kind);
                groups.Add(last);
            }

            last.Edges.Add(edge);
        }

        return groups;
    }

    private sealed class IMapEdgeGroup
    {
        public IMapEdgeGroup(string kind)
        {
            Kind = kind;
        }

        public string Kind { get; }

        public List<ImplMapEdge> Edges { get; } = new();
    }
}

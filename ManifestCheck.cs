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
namespace DigitalJeeves.ArchieGraph;

/// <summary>How a tracked source file differs from the map's <c>sources</c> contract.</summary>
public enum ManifestDriftKind
{
    /// <summary>The file is tracked in the selected tree but the map does not list it.</summary>
    Added,

    /// <summary>The map lists the file but the selected tree no longer tracks it.</summary>
    Removed,

    /// <summary>The file is in both, but its blob OID differs from the recorded one.</summary>
    Changed,
}

/// <summary>One file-level difference between the map and a tree.</summary>
/// <param name="Path">The repository-relative, slash-separated source path.</param>
/// <param name="Kind">Whether the file was added, removed or changed.</param>
/// <param name="MapOid">The OID recorded in the map, when it lists the file.</param>
/// <param name="TreeOid">The OID in the compared tree, when it tracks the file.</param>
public sealed record ManifestDrift(string Path, ManifestDriftKind Kind, string? MapOid, string? TreeOid)
{
    /// <summary>Returns a one-line description naming the file and what to do about it.</summary>
    /// <returns>A line suitable for stderr.</returns>
    public string Describe()
    {
        return Kind switch
        {
            ManifestDriftKind.Added =>
                "added:   " + Path + " is tracked but the map does not list it",
            ManifestDriftKind.Removed =>
                "removed: " + Path + " is in the map but is no longer tracked",
            _ =>
                "changed: " + Path + " is " + TreeOid + " in the tree but " + MapOid + " in the map",
        };
    }
}

/// <summary>
/// Compares a map's <c>sources</c> section with a set of tracked source files. This type holds no
/// git and no Roslyn: the caller supplies the OIDs, so "which tree" is a decision made elsewhere.
/// </summary>
public static class ManifestCheck
{
    /// <summary>
    /// Compares the map against <paramref name="tree"/>, optionally narrowed to one path. The
    /// result is ordinal by path, and empty when the two agree.
    /// </summary>
    /// <param name="document">The map to check.</param>
    /// <param name="tree">Repository-relative source path to blob OID, as the tree tracks it.</param>
    /// <param name="only">
    /// When set, only this path can drift. A path outside the scope reports nothing, so a hook that
    /// passes a changed file cannot fail on a file the map does not track.
    /// </param>
    /// <param name="scope">
    /// The scope that decides whether <paramref name="only"/> is a source. When it is <c>null</c> the
    /// shape-and-kind rule (<see cref="ImplMap.IsSourcePath"/>) is used instead, which is what every
    /// caller did before the scope existed: a path that is not a tracked file kind reports nothing
    /// either way, and only an <c>exclude</c> glob can differ between the two.
    /// </param>
    /// <returns>The differences, ordinal by path.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="document"/> or <paramref name="tree"/> is null.</exception>
    public static IReadOnlyList<ManifestDrift> Compare(
        ImplMapDocument document,
        IReadOnlyDictionary<string, string> tree,
        string? only = null,
        SourceScope? scope = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(tree);

        List<ManifestDrift> drift = new();
        if (only != null && !(scope?.IsSource(only) ?? ImplMap.IsSourcePath(only)))
        {
            return drift;
        }

        foreach ((string path, string oid) in tree)
        {
            if (only != null && !string.Equals(only, path, StringComparison.Ordinal))
            {
                continue;
            }

            if (!document.Sources.TryGetValue(path, out string? recorded))
            {
                drift.Add(new ManifestDrift(path, ManifestDriftKind.Added, null, oid));
            }
            else if (!string.Equals(recorded, oid, StringComparison.Ordinal))
            {
                drift.Add(new ManifestDrift(path, ManifestDriftKind.Changed, recorded, oid));
            }
        }

        foreach ((string path, string oid) in document.Sources)
        {
            if (only != null && !string.Equals(only, path, StringComparison.Ordinal))
            {
                continue;
            }

            if (!tree.ContainsKey(path))
            {
                drift.Add(new ManifestDrift(path, ManifestDriftKind.Removed, oid, null));
            }
        }

        drift.Sort(static (left, right) => string.CompareOrdinal(left.Path, right.Path));
        return drift;
    }

    /// <summary>Returns the number of distinct files that differ between the map and the tree.</summary>
    /// <param name="document">The map to check.</param>
    /// <param name="tree">Repository-relative source path to blob OID.</param>
    /// <returns>The count of drifted files.</returns>
    public static int CountBehind(ImplMapDocument document, IReadOnlyDictionary<string, string> tree)
    {
        return Compare(document, tree).Count;
    }
}

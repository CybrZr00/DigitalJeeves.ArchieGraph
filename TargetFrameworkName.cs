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

/// <summary>
/// Orders target-framework monikers the way a person reads them, so a multi-target project can pick
/// one variant without a pinned default.
/// </summary>
/// <remarks>
/// <para>
/// <c>MSBuildWorkspace</c> names each variant of a multi-target project <c>ProjectName(netX.Y)</c>,
/// and a single-target project has no suffix at all. Ordinal string comparison puts <c>net10.0</c>
/// below <c>net48</c>, which is wrong in both directions: <c>10.0</c> is newer than <c>4.8</c>, and
/// <c>net48</c> must decompose to 4.8 rather than to forty-eight.
/// </para>
/// <para>
/// This file holds no Roslyn, so it is linked into the test project: the ordering is pure and worth
/// pinning with a theory, and it cannot be tested through the session that consumes it.
/// </para>
/// </remarks>
public static class TargetFrameworkName
{
    /// <summary>
    /// Returns the target framework in an <c>MSBuildWorkspace</c> project name, or <c>null</c> when
    /// the name carries no variant suffix.
    /// </summary>
    /// <param name="projectName">A project name such as <c>Jackcess(net10.0)</c> or <c>Jackcess.Tests</c>.</param>
    /// <returns><c>net10.0</c> for the first example, <c>null</c> for the second.</returns>
    /// <remarks>
    /// Only a trailing parenthesised suffix counts, and the suffix must be non-empty: a project whose
    /// own name ends in <c>)</c> is not a variant. A single-target project must stay visible, because
    /// requiring a suffix would silently drop every single-target project, test projects included.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="projectName"/> is null.</exception>
    public static string? FromProjectName(string projectName)
    {
        ArgumentNullException.ThrowIfNull(projectName);

        if (!projectName.EndsWith(')'))
        {
            return null;
        }

        int open = projectName.LastIndexOf('(');
        if (open < 0)
        {
            return null;
        }

        string suffix = projectName[(open + 1)..^1];
        if (suffix.Length == 0
            || suffix.Contains('(', StringComparison.Ordinal)
            || suffix.Contains(')', StringComparison.Ordinal))
        {
            // A project whose own name ends in "()" or ")" is not a target-framework variant.
            return null;
        }

        return suffix;
    }

    /// <summary>Orders two monikers: <c>net48</c> &lt; <c>net8.0</c> &lt; <c>net10.0</c>.</summary>
    /// <param name="left">A moniker such as <c>net10.0</c>, or <c>null</c> for "no suffix".</param>
    /// <param name="right">The other moniker.</param>
    /// <returns>
    /// A negative number, zero, or a positive number, in the sense of <see cref="IComparer{T}"/>:
    /// components are compared numerically, a value that cannot be parsed sorts below every value
    /// that can, and the ordinal comparison breaks the remaining ties so the result is total and
    /// repeatable.
    /// </returns>
    /// <remarks>
    /// <para>
    /// A dotted moniker decomposes the way it is written: <c>net10.0</c> is 10.0, <c>net4.8.1</c> is
    /// 4.8.1. An undotted one decomposes the way the framework name does: <c>net48</c> is 4.8 and
    /// <c>net472</c> is 4.7.2, so a longer digit run is not a larger number.
    /// </para>
    /// <para>
    /// The comparison must be total: <c>Compare(a, b)</c> is the exact negation of
    /// <c>Compare(b, a)</c>, and equal-by-value monikers written differently do not throw.
    /// </para>
    /// </remarks>
    public static int Compare(string? left, string? right)
    {
        bool leftParsed = TryParse(left, out int[] leftComponents);
        bool rightParsed = TryParse(right, out int[] rightComponents);

        if (leftParsed && rightParsed)
        {
            int byComponent = CompareComponents(leftComponents, rightComponents);
            if (byComponent != 0)
            {
                return byComponent;
            }

            // net10.0 and net10.0-windows are the same version: break the tie ordinally so the
            // result stays total and repeatable. FromProjectName already returns a substring of
            // the original name, so the ordinal key is stable across runs.
            return string.CompareOrdinal(left, right);
        }

        if (leftParsed != rightParsed)
        {
            // An unparsable moniker (`netstandard2.0`, a name that is not a moniker at all) sorts
            // below every parsable one, and null sorts below everything unparsable.
            return leftParsed ? 1 : -1;
        }

        return string.CompareOrdinal(left ?? "", right ?? "");
    }

    /// <summary>Splits a moniker into numeric components, or reports that it is not one.</summary>
    /// <param name="moniker">For example <c>net48</c>, <c>net472</c>, <c>net10.0</c>.</param>
    /// <param name="components">The components in order.</param>
    /// <returns><c>true</c> when the moniker is a .NET target framework name.</returns>
    private static bool TryParse(string? moniker, out int[] components)
    {
        components = Array.Empty<int>();

        if (moniker == null || moniker.Length <= 3
            || !moniker.StartsWith("net", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string rest = moniker[3..];

        // A platform suffix (net10.0-windows) keeps the version that precedes it; the ordinal tie
        // break in Compare keeps the two written forms distinct and ordered.
        int dash = rest.IndexOf('-');
        if (dash >= 0)
        {
            rest = rest[..dash];
        }

        if (rest.Length == 0)
        {
            return false;
        }

        if (rest.Contains('.', StringComparison.Ordinal))
        {
            string[] parts = rest.Split('.');
            components = new int[parts.Length];
            for (int index = 0; index < parts.Length; index++)
            {
                // int.TryParse rejects an empty part, a sign, whitespace and an overflow: none of
                // them is a framework version component.
                if (parts[index].Length == 0
                    || !int.TryParse(parts[index], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out components[index]))
                {
                    components = Array.Empty<int>();
                    return false;
                }
            }

            return true;
        }

        // Undotted: the framework name writes one digit per component, so net472 is 4.7.2 and not
        // 472, and net48 is 4.8 rather than 48.
        components = new int[rest.Length];
        for (int index = 0; index < rest.Length; index++)
        {
            char character = rest[index];
            if (character is < '0' or > '9')
            {
                components = Array.Empty<int>();
                return false;
            }

            components[index] = character - '0';
        }

        return true;
    }

    /// <summary>Compares component lists numerically, treating a missing component as zero.</summary>
    /// <param name="left">The first list.</param>
    /// <param name="right">The second list.</param>
    /// <returns>The numeric comparison, or zero when the versions are equal.</returns>
    private static int CompareComponents(int[] left, int[] right)
    {
        int length = Math.Max(left.Length, right.Length);
        for (int index = 0; index < length; index++)
        {
            int leftValue = index < left.Length ? left[index] : 0;
            int rightValue = index < right.Length ? right[index] : 0;
            if (leftValue != rightValue)
            {
                return leftValue < rightValue ? -1 : 1;
            }
        }

        return 0;
    }
}

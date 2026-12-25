using SiftSync.Core.Models;

namespace SiftSync.Core.Services;

public static class SelectionResolver
{
    public static bool IsPathSelected(SyncProfile profile, string relativePath)
    {
        return IsPathSelected(relativePath, profile.IncludedPaths, profile.ExcludedPaths);
    }

    public static bool IsPathSelected(
        string relativePath,
        IReadOnlyCollection<string> includedPaths,
        IReadOnlyCollection<string> excludedPaths)
    {
        var normalized = PathNormalizer.NormalizeRelativePath(relativePath);
        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        var bestIncludeSpecificity = GetBestMatchSpecificity(normalized, includedPaths);
        if (bestIncludeSpecificity < 0)
        {
            return false;
        }

        var bestExcludeSpecificity = GetBestMatchSpecificity(normalized, excludedPaths);
        return bestIncludeSpecificity > bestExcludeSpecificity;
    }

    /// <summary>
    /// Updates profile's IncludedPaths and ExcludedPaths cleanly using longest-prefix-wins semantics.
    /// </summary>
    public static void SetSelection(SyncProfile profile, string relativePath, bool isSelected)
    {
        var normalized = PathNormalizer.NormalizeRelativePath(relativePath);
        if (string.IsNullOrEmpty(normalized))
        {
            return;
        }

        profile.IncludedPaths.RemoveAll(p => PathNormalizer.IsSameOrDescendantRelative(p, normalized));
        profile.ExcludedPaths.RemoveAll(p => PathNormalizer.IsSameOrDescendantRelative(p, normalized));

        var inheritedSelected = IsPathSelected(profile, normalized);

        if (isSelected && !inheritedSelected)
        {
            profile.IncludedPaths.Add(normalized);
        }
        else if (!isSelected && inheritedSelected)
        {
            profile.ExcludedPaths.Add(normalized);
        }

        NormalizeList(profile.IncludedPaths);
        NormalizeList(profile.ExcludedPaths);
    }

    public static void ClearAllSelections(SyncProfile profile)
    {
        profile.IncludedPaths.Clear();
        profile.ExcludedPaths.Clear();
    }

    private static int GetBestMatchSpecificity(string normalizedPath, IReadOnlyCollection<string> rulePaths)
    {
        var best = -1;
        foreach (var raw in rulePaths)
        {
            var rule = PathNormalizer.NormalizeRelativePath(raw);
            if (string.IsNullOrEmpty(rule))
            {
                continue;
            }

            if (rule == ".")
            {
                if (best < 0)
                {
                    best = 0;
                }
                continue;
            }

            if (PathNormalizer.IsSameOrDescendantRelative(normalizedPath, rule))
            {
                var specificity = rule.Length;
                if (specificity > best)
                {
                    best = specificity;
                }
            }
        }

        return best;
    }

    private static void NormalizeList(List<string> paths)
    {
        var unique = paths
            .Select(PathNormalizer.NormalizeRelativePath)
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        paths.Clear();
        paths.AddRange(unique);
    }
}

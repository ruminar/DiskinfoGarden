using DiskinfoGarden.Core.IO;

namespace DiskinfoGarden.Core.Duplicates;

public sealed record NormalizedTargetResult(
    IReadOnlyList<string> EffectivePaths,
    IReadOnlyList<string> RemovedContainedPaths);

public static class PathNormalizer
{
    public static NormalizedTargetResult DeduplicateAndPruneTargets(IEnumerable<string> rawPaths)
    {
        var normalizedUnique = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in rawPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var norm = LongPathHelper.NormalizeDirectoryPath(raw);
            if (seen.Add(norm))
            {
                normalizedUnique.Add(norm);
            }
        }

        // Sort shortest first so parent paths always come before child paths.
        normalizedUnique.Sort(static (a, b) =>
        {
            int lenCmp = a.Length.CompareTo(b.Length);
            return lenCmp != 0 ? lenCmp : StringComparer.OrdinalIgnoreCase.Compare(a, b);
        });

        var effective = new List<string>(normalizedUnique.Count);
        var removed = new List<string>();

        foreach (var candidate in normalizedUnique)
        {
            bool isContained = false;
            for (int i = 0; i < effective.Count; i++)
            {
                if (IsSameOrSubPath(effective[i], candidate))
                {
                    isContained = true;
                    break;
                }
            }

            if (isContained)
            {
                removed.Add(candidate);
            }
            else
            {
                effective.Add(candidate);
            }
        }

        return new NormalizedTargetResult(effective, removed);
    }

    public static bool IsSameOrSubPath(string parentNormalized, string candidateNormalized)
    {
        if (string.Equals(parentNormalized, candidateNormalized, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = parentNormalized.EndsWith(Path.DirectorySeparatorChar)
            ? parentNormalized
            : parentNormalized + Path.DirectorySeparatorChar;

        return candidateNormalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

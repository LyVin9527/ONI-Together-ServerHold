#nullable enable
using System;
using System.Collections.Generic;

namespace Shared.SharedUniverse
{
    /// <summary>A save the host may load instead of one that failed.</summary>
    public sealed class SaveCandidate
    {
        public string Path = string.Empty;
        public long WriteTimeUtcTicks;
        /// <summary>The colony id of the file's header; empty when the header cannot be read.</summary>
        public string ColonyId = string.Empty;
    }

    /// <summary>
    /// What happens after a save could not be loaded. Vanilla then starts a "new game" from whatever WorldGenDataSave.worldgen
    /// an earlier new game left on this machine; a host would open that unrelated map to its players.
    /// </summary>
    public static class SaveLoadRecoveryRules
    {
        /// <summary>
        /// True: do not start the leftover world, fail back to the main menu. A client's load of the host's save never may;
        /// a host or dedicated server may only when no save was asked for (a real new game).
        /// </summary>
        public static bool ShouldBlockWorldGenFallback(bool saveWasRequested, bool loadFailed, bool isClientLoad, bool willHost, bool isDedicated)
            => isClientLoad || (saveWasRequested && loadFailed && (willHost || isDedicated));

        /// <summary>
        /// The active save path after a load: the one the load was meant for when it was given (the game rewrites the path for a
        /// file whose header says autosave), else whatever the game set.
        /// </summary>
        public static string? ActivePathAfterLoad(string? expected, string? actual)
            => string.IsNullOrEmpty(expected) || string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase) ? actual : expected;

        /// <summary>
        /// The saves to try, newest first, without the ones that already failed. <paramref name="colonyId"/> is the failed
        /// save's colony (empty when its header is damaged too): only that colony's saves count. Without it the files of the
        /// colony's own folder count (<paramref name="ownFolder"/>); in a folder shared by several colonies nothing does.
        /// </summary>
        public static List<SaveCandidate> OrderCandidates(IEnumerable<SaveCandidate>? candidates, string? colonyId, bool ownFolder,
            ICollection<string>? failedPaths)
        {
            var result = new List<SaveCandidate>();
            if (candidates == null)
                return result;
            bool known = !string.IsNullOrEmpty(colonyId);
            foreach (var c in candidates)
            {
                if (c == null || string.IsNullOrEmpty(c.Path) || ContainsPath(failedPaths, c.Path))
                    continue;
                if (known ? !string.Equals(c.ColonyId, colonyId, StringComparison.OrdinalIgnoreCase) : !ownFolder)
                    continue;
                result.Add(c);
            }
            result.Sort((x, y) =>
            {
                int byTime = y.WriteTimeUtcTicks.CompareTo(x.WriteTimeUtcTicks);
                return byTime != 0 ? byTime : string.CompareOrdinal(y.Path, x.Path);
            });
            return result;
        }

        private static bool ContainsPath(ICollection<string>? paths, string path)
        {
            if (paths == null)
                return false;
            foreach (string p in paths)
                if (string.Equals(p, path, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
    }
}

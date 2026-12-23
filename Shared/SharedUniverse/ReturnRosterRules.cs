#nullable enable
using System.Collections.Generic;

namespace Shared.SharedUniverse
{
    /// <summary>Who did not come back after everybody had to load a save again.</summary>
    public static class ReturnRosterRules
    {
        /// <summary>Persistent keys follow a loading player across peer changes. Names and slots can be reused.</summary>
        public static bool MatchesLoad(string? key, string? pendingKey, bool legacyMatch)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(pendingKey))
                return legacyMatch;
            if (key == pendingKey)
                return true;
            return legacyMatch && !PlayerKey.IsPersistent(key) && !PlayerKey.IsPersistent(pendingKey);
        }

        /// <summary>
        /// The players of <paramref name="before"/> who are not <paramref name="here"/> again although the time to load is over.
        /// Empty until then: a slow computer is not a player who left, nor is one that is connected and still loading.
        /// </summary>
        public static List<string> ComputeNoShows(
            IEnumerable<string>? before,
            ICollection<string> here,
            double elapsedSeconds,
            double timeoutSeconds)
        {
            var missing = new List<string>();
            if (before == null || elapsedSeconds < timeoutSeconds)
                return missing;
            foreach (string key in before)
            {
                if (!string.IsNullOrEmpty(key) && !here.Contains(key))
                    missing.Add(key);
            }
            return missing;
        }
    }
}

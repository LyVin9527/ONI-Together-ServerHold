#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// Telemetry that shows a leak. The working set does not: the system takes the pages of an idle process away and gives them
    /// back (188 in one night: 0.9 to 6.3 GB, with 5.9 to 7.3 GB in use all the time).
    /// </summary>
    internal static class DedicatedMemory
    {
        private const int NewDayEvent = 631075836; // GameHashes.NewDay

        /// <summary>What the process has asked for; 0 when unknown.</summary>
        public static long PrivateMB()
        {
            try
            {
                using var process = Process.GetCurrentProcess();
                return process.PrivateMemorySize64 / (1024 * 1024);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>
        /// The collector's own figures of its last run, in MB; null on a runtime without them. By name: netstandard2.1 does not
        /// know GC.GetGCMemoryInfo, the server's runtime does.
        /// </summary>
        public static Dictionary<string, long>? GcInfo()
        {
            try
            {
                object? info = typeof(GC).GetMethod("GetGCMemoryInfo", Type.EmptyTypes)?.Invoke(null, null);
                if (info == null)
                    return null;
                var figures = new Dictionary<string, long>();
                foreach (string name in new[] { "HeapSizeBytes", "TotalCommittedBytes", "PromotedBytes", "FragmentedBytes" })
                {
                    if (info.GetType().GetProperty(name)?.GetValue(info) is long bytes)
                        figures[name.Replace("Bytes", "MB")] = bytes / (1024 * 1024);
                }
                return figures;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Name plates of duplicants and critters; as many as there are of these, or they are not cleaned up.</summary>
        public static int NamePlates() => NameDisplayScreen.Instance != null && NameDisplayScreen.Instance.entries != null ? NameDisplayScreen.Instance.entries.Count : 0;

        /// <summary>Objects on the clock's new-day list: the machines there are, and the destroyed ones nobody took off.</summary>
        public static int NewDayHandlers()
        {
            var clock = GameClock.Instance;
            return clock != null && clock.KObj != null && clock.KObj.GetEventSystem(out var events) && events.entryMap.TryGetValue(NewDayEvent, out var handlers)
                ? handlers.Count
                : 0;
        }
    }
}

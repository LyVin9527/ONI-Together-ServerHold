#nullable enable
using System;
using System.Collections.Generic;

namespace Shared.SharedUniverse
{
    public sealed class FlightClockEntry
    {
        public string RocketGuid { get; set; } = string.Empty;
        public int CabinWorldId { get; set; } = -1;
        public double ActiveSeconds { get; set; }
        public bool IsInFlight { get; set; }
        public bool IsPaused { get; set; }
        public double LastDepartureActiveSeconds { get; set; }

        public FlightClockEntry Clone() => new FlightClockEntry
        {
            RocketGuid = RocketGuid,
            CabinWorldId = CabinWorldId,
            ActiveSeconds = ActiveSeconds,
            IsInFlight = IsInFlight,
            IsPaused = IsPaused,
            LastDepartureActiveSeconds = LastDepartureActiveSeconds,
        };
    }

    public readonly struct FlightClockTransitionResult
    {
        /// <summary>Always true on launch/landing: caller must invoke WorldClockService.ResetBaselines(cabinId).</summary>
        public readonly bool RequiresResetBaselines;
        /// <summary>
        /// STRICT #70/#74 INVARIANT: ALWAYS 0.0 on launch/landing!
        /// Launch/landing transitions ONLY update Class B (day phase/schedule/UI clock) and MUST NEVER
        /// shift Class C global GameClock timestamps by inter-planet cycle skew.
        /// </summary>
        public readonly double ClassCGlobalShiftSeconds;
        public readonly double EffectivePhaseSeconds;

        public FlightClockTransitionResult(bool requiresResetBaselines, double effectivePhaseSeconds)
        {
            RequiresResetBaselines = requiresResetBaselines;
            ClassCGlobalShiftSeconds = 0.0;
            EffectivePhaseSeconds = effectivePhaseSeconds;
        }
    }

    public sealed class FlightClockSaveData
    {
        public List<string> RocketGuids = new List<string>();
        public List<int> CabinWorldIds = new List<int>();
        public List<double> ActiveSeconds = new List<double>();
        public List<bool> InFlight = new List<bool>();
        public List<bool> Paused = new List<bool>();
        public List<double> DepartureSeconds = new List<double>();
    }

    /// <summary>
    /// Independent per-<c>RocketGuid</c> <c>FlightClock(RA)</c> for Stage 2A:
    /// - Initialized from the departure planet's <c>ActiveSeconds</c> on launch (no sudden jump to global GameClock!).
    /// - Advances monotonically while in flight and unpaused.
    /// - Switches cleanly to the destination planet's Class B day phase on landing with <c>ResetBaselines</c>,
    ///   NEVER shifting Class C global timestamps by inter-planet cycle skew (#70/#74 invariant).
    /// </summary>
    public sealed class FlightClockModel
    {
        private readonly Dictionary<string, FlightClockEntry> _byGuid = new Dictionary<string, FlightClockEntry>(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, FlightClockEntry> Entries => _byGuid;

        public void Clear() => _byGuid.Clear();

        public FlightClockTransitionResult OnLaunch(string rocketGuid, int cabinWorldId, double departurePlanetActiveSeconds)
        {
            double cleanDep = CleanSeconds(departurePlanetActiveSeconds);
            string key = !string.IsNullOrEmpty(rocketGuid) ? rocketGuid : $"cabin-{cabinWorldId}";
            if (!_byGuid.TryGetValue(key, out var entry))
            {
                entry = new FlightClockEntry { RocketGuid = key };
                _byGuid[key] = entry;
            }
            entry.CabinWorldId = cabinWorldId;
            entry.ActiveSeconds = cleanDep;
            entry.LastDepartureActiveSeconds = cleanDep;
            entry.IsInFlight = true;
            entry.IsPaused = false;
            return new FlightClockTransitionResult(requiresResetBaselines: true, effectivePhaseSeconds: cleanDep);
        }

        public FlightClockTransitionResult OnLand(string rocketGuid, int cabinWorldId, double destinationPlanetActiveSeconds)
        {
            double cleanDest = CleanSeconds(destinationPlanetActiveSeconds);
            var entry = FindEntry(rocketGuid, cabinWorldId);
            if (entry != null)
            {
                entry.IsInFlight = false;
                entry.IsPaused = false;
                if (cabinWorldId >= 0)
                    entry.CabinWorldId = cabinWorldId;
            }
            return new FlightClockTransitionResult(requiresResetBaselines: true, effectivePhaseSeconds: cleanDest);
        }

        public void Tick(double dt, Func<FlightClockEntry, bool>? isPausedResolver = null)
        {
            if (dt <= 0.0 || double.IsNaN(dt) || double.IsInfinity(dt))
                return;
            foreach (var entry in _byGuid.Values)
            {
                if (!entry.IsInFlight)
                    continue;
                bool paused = isPausedResolver != null ? isPausedResolver(entry) : entry.IsPaused;
                entry.IsPaused = paused;
                if (!paused)
                    entry.ActiveSeconds += dt;
            }
        }

        public void SetPaused(string? rocketGuid, int cabinWorldId, bool paused)
        {
            var entry = FindEntry(rocketGuid, cabinWorldId);
            if (entry != null)
                entry.IsPaused = paused;
        }

        public bool TryGetActiveSecondsByCabin(int cabinWorldId, out double activeSeconds)
        {
            activeSeconds = 0.0;
            if (cabinWorldId < 0)
                return false;
            foreach (var entry in _byGuid.Values)
            {
                if (entry.IsInFlight && entry.CabinWorldId == cabinWorldId)
                {
                    activeSeconds = entry.ActiveSeconds;
                    return true;
                }
            }
            return false;
        }

        public bool TryGetActiveSecondsByGuid(string? rocketGuid, out double activeSeconds)
        {
            activeSeconds = 0.0;
            if (string.IsNullOrEmpty(rocketGuid) || !_byGuid.TryGetValue(rocketGuid!, out var entry))
                return false;
            activeSeconds = entry.ActiveSeconds;
            return true;
        }

        public List<int> GetActiveFlyingCabinIds(Func<int, bool>? isPausedWorld = null)
        {
            var list = new List<int>();
            foreach (var entry in _byGuid.Values)
            {
                if (!entry.IsInFlight || entry.CabinWorldId < 0)
                    continue;
                bool paused = isPausedWorld != null ? isPausedWorld(entry.CabinWorldId) : entry.IsPaused;
                if (!paused && !list.Contains(entry.CabinWorldId))
                    list.Add(entry.CabinWorldId);
            }
            list.Sort();
            return list;
        }

        public void RemoveByCabin(int cabinWorldId)
        {
            if (cabinWorldId < 0)
                return;
            string? toRemove = null;
            foreach (var kv in _byGuid)
            {
                if (kv.Value.CabinWorldId == cabinWorldId)
                {
                    toRemove = kv.Key;
                    break;
                }
            }
            if (toRemove != null)
                _byGuid.Remove(toRemove);
        }

        public void RemoveByGuid(string? rocketGuid)
        {
            if (!string.IsNullOrEmpty(rocketGuid))
                _byGuid.Remove(rocketGuid!);
        }

        public FlightClockEntry? FindEntry(string? rocketGuid, int cabinWorldId)
        {
            if (!string.IsNullOrEmpty(rocketGuid) && _byGuid.TryGetValue(rocketGuid!, out var byGuid))
                return byGuid;
            if (cabinWorldId >= 0)
            {
                foreach (var entry in _byGuid.Values)
                    if (entry.CabinWorldId == cabinWorldId)
                        return entry;
            }
            return null;
        }

        public FlightClockSaveData Capture()
        {
            var data = new FlightClockSaveData();
            var keys = new List<string>(_byGuid.Keys);
            keys.Sort(StringComparer.Ordinal);
            for (int i = 0; i < keys.Count; i++)
            {
                var e = _byGuid[keys[i]];
                data.RocketGuids.Add(e.RocketGuid);
                data.CabinWorldIds.Add(e.CabinWorldId);
                data.ActiveSeconds.Add(e.ActiveSeconds);
                data.InFlight.Add(e.IsInFlight);
                data.Paused.Add(e.IsPaused);
                data.DepartureSeconds.Add(e.LastDepartureActiveSeconds);
            }
            return data;
        }

        public void Restore(FlightClockSaveData? data)
        {
            Clear();
            if (data == null || data.RocketGuids == null)
                return;
            int n = data.RocketGuids.Count;
            for (int i = 0; i < n; i++)
            {
                string guid = data.RocketGuids[i];
                if (string.IsNullOrEmpty(guid))
                    continue;
                _byGuid[guid] = new FlightClockEntry
                {
                    RocketGuid = guid,
                    CabinWorldId = i < (data.CabinWorldIds?.Count ?? 0) ? data.CabinWorldIds![i] : -1,
                    ActiveSeconds = i < (data.ActiveSeconds?.Count ?? 0) ? CleanSeconds(data.ActiveSeconds![i]) : 0.0,
                    IsInFlight = i < (data.InFlight?.Count ?? 0) && data.InFlight![i],
                    IsPaused = i < (data.Paused?.Count ?? 0) && data.Paused![i],
                    LastDepartureActiveSeconds = i < (data.DepartureSeconds?.Count ?? 0) ? CleanSeconds(data.DepartureSeconds![i]) : 0.0,
                };
            }
        }

        public static FlightClockModel SpliceForWorlds(
            FlightClockModel live,
            FlightClockModel hist,
            IReadOnlyCollection<int> targetWorldIds)
        {
            var targets = new HashSet<int>(targetWorldIds);
            var merged = new FlightClockModel();
            foreach (var kv in live._byGuid)
            {
                if (kv.Value.CabinWorldId < 0 || !targets.Contains(kv.Value.CabinWorldId))
                    merged._byGuid[kv.Key] = kv.Value.Clone();
            }
            foreach (var kv in hist._byGuid)
            {
                if (kv.Value.CabinWorldId >= 0 && targets.Contains(kv.Value.CabinWorldId))
                    merged._byGuid[kv.Key] = kv.Value.Clone();
            }
            return merged;
        }

        private static double CleanSeconds(double seconds) =>
            double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0.0 ? 0.0 : seconds;
    }
}

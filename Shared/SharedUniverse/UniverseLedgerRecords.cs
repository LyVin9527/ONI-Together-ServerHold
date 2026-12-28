#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Shared.SharedUniverse
{
    public enum BarrierReason
    {
        None = 0,
        OfflineFloor = 1,
        RocketLaunch = 2,
        RocketLand = 3,
        CabinCreated = 4,
        CabinDestroyed = 5,
        RocketSelfDestruct = 6,
        HomeClaim = 7,
        SecondaryClaim = 8,
        SecondaryRelease = 9,
        RollbackExecuted = 10,
        DupePrinted = 11,
        CoverageGap = 12,
    }

    public enum LedgerEventKind
    {
        DupePrinted = 0,
        RocketLaunch = 1,
        RocketLand = 2,
        CabinCreated = 3,
        CabinDestroyed = 4,
        RocketSelfDestruct = 5,
        HomeClaim = 6,
        SecondaryClaim = 7,
        SecondaryRelease = 8,
        PlayerDisconnect = 9,
        PlayerReconnect = 10,
        RollbackExecuted = 11,
        BarrierCheckpoint = 12,
        CoverageGap = 13,
    }

    public sealed class OfflineFloorRecord
    {
        public string PlayerKey { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public long UtcTicks { get; set; }
        public double GameTime { get; set; }
        public string CheckpointFileName { get; set; } = string.Empty;
    }

    public sealed class UniverseLedgerEvent
    {
        public long Seq { get; set; }
        public long UtcTicks { get; set; }
        public double GameTime { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string ActorPlayerKey { get; set; } = string.Empty;
        public string ActorDisplayName { get; set; } = string.Empty;
        public int PrimaryWorldId { get; set; } = -1;
        public List<int> AffectedWorldIds { get; set; } = new List<int>();
        public int SubjectId { get; set; }
        public string CheckpointFile { get; set; } = string.Empty;
        public string Note { get; set; } = string.Empty;
        public bool CoverageGap { get; set; }

        public string ToJsonLine()
        {
            var sb = new StringBuilder(256);
            sb.Append('{');
            sb.Append("\"seq\":").Append(Seq.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"utcTicks\":").Append(UtcTicks.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"gameTime\":").Append(BarrierSidecarMeta.FormatDouble(GameTime));
            sb.Append(",\"kind\":"); BarrierSidecarMeta.AppendJsonString(sb, Kind);
            sb.Append(",\"actorPlayerKey\":"); BarrierSidecarMeta.AppendJsonString(sb, ActorPlayerKey);
            sb.Append(",\"actorDisplayName\":"); BarrierSidecarMeta.AppendJsonString(sb, ActorDisplayName);
            sb.Append(",\"primaryWorldId\":").Append(PrimaryWorldId.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"affectedWorldIds\":[");
            if (AffectedWorldIds != null)
            {
                for (int i = 0; i < AffectedWorldIds.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(AffectedWorldIds[i].ToString(CultureInfo.InvariantCulture));
                }
            }
            sb.Append(']');
            sb.Append(",\"subjectId\":").Append(SubjectId.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"checkpointFile\":"); BarrierSidecarMeta.AppendJsonString(sb, CheckpointFile);
            sb.Append(",\"note\":"); BarrierSidecarMeta.AppendJsonString(sb, Note);
            sb.Append(",\"coverageGap\":").Append(CoverageGap ? "true" : "false");
            sb.Append('}');
            return sb.ToString();
        }

        public static bool TryParseJsonLine(string? line, out UniverseLedgerEvent? ev)
        {
            ev = null;
            if (string.IsNullOrWhiteSpace(line))
                return false;
            try
            {
                string clean = BarrierSidecarMeta.StripUtf8Bom(line!.Trim());
                var parser = new BarrierSidecarMeta.MiniJsonParser(clean);
                if (!(parser.ParseValue() is Dictionary<string, object?> obj))
                    return false;
                var result = new UniverseLedgerEvent
                {
                    Seq = BarrierSidecarMeta.ReadLong(obj, "seq", 0L),
                    UtcTicks = BarrierSidecarMeta.ReadLong(obj, "utcTicks", 0L),
                    GameTime = BarrierSidecarMeta.ReadDouble(obj, "gameTime", 0.0),
                    Kind = BarrierSidecarMeta.ReadString(obj, "kind"),
                    ActorPlayerKey = BarrierSidecarMeta.ReadString(obj, "actorPlayerKey"),
                    ActorDisplayName = BarrierSidecarMeta.ReadString(obj, "actorDisplayName"),
                    PrimaryWorldId = BarrierSidecarMeta.ReadInt(obj, "primaryWorldId", -1),
                    SubjectId = BarrierSidecarMeta.ReadInt(obj, "subjectId", 0),
                    CheckpointFile = BarrierSidecarMeta.ReadString(obj, "checkpointFile"),
                    Note = BarrierSidecarMeta.ReadString(obj, "note"),
                    CoverageGap = BarrierSidecarMeta.ReadBool(obj, "coverageGap", false),
                };
                if (obj.TryGetValue("affectedWorldIds", out var wObj) && wObj is List<object?> wList)
                {
                    for (int i = 0; i < wList.Count; i++)
                    {
                        if (BarrierSidecarMeta.TryConvertLong(wList[i], out long wid))
                            result.AffectedWorldIds.Add((int)wid);
                    }
                }
                ev = result;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Pure in-memory host ledger state reconstructed from <c>UniverseLedger/events.jsonl</c> and barrier sidecars.
    /// Tracks verified dupe birth worlds, active per-player OfflineFloors (B4), boundary epochs, coverage gaps,
    /// and &lt;30s verified checkpoint reuse eligibility.
    /// </summary>
    public sealed class UniverseLedgerModel
    {
        public const string FolderName = "UniverseLedger";
        public const string EventsFileName = "events.jsonl";
        public const double DefaultCheckpointReuseWindowSeconds = 30.0;
        public const long DefaultRotateMaxBytes = 4L * 1024L * 1024L;
        public const int MaxRetainedRecentEvents = 512;

        public long LastSeq { get; private set; }
        public long CurrentEpochId { get; private set; }
        public int TopologyRevision { get; private set; }
        public string BranchId { get; set; } = "main";
        public long LastVerifiedCheckpointUtcTicks { get; private set; }
        public string LastVerifiedCheckpointPath { get; private set; } = string.Empty;
        public long LastVerifiedCheckpointEpochId { get; private set; }
        public bool HasConflictingEventSinceLastCheckpoint { get; private set; }

        public Dictionary<int, int> DupeBirthWorlds { get; } = new Dictionary<int, int>();
        public Dictionary<string, OfflineFloorRecord> ActiveOfflineFloors { get; } = new Dictionary<string, OfflineFloorRecord>(StringComparer.Ordinal);
        public List<UniverseLedgerEvent> RecentEvents { get; } = new List<UniverseLedgerEvent>();

        public void Clear()
        {
            LastSeq = 0;
            CurrentEpochId = 0;
            TopologyRevision = 0;
            BranchId = "main";
            LastVerifiedCheckpointUtcTicks = 0;
            LastVerifiedCheckpointPath = string.Empty;
            LastVerifiedCheckpointEpochId = 0;
            HasConflictingEventSinceLastCheckpoint = false;
            DupeBirthWorlds.Clear();
            ActiveOfflineFloors.Clear();
            RecentEvents.Clear();
        }

        public static bool ShouldRotateLog(long fileBytes, long maxBytes = DefaultRotateMaxBytes) =>
            maxBytes > 0 && fileBytes >= maxBytes;

        /// <summary>
        /// True when a verified checkpoint written within <paramref name="reuseWindowSeconds"/> (default 30s)
        /// has had NO intervening conflicting boundary mutation, so a barrier trigger can upgrade its sidecar
        /// instead of stalling the host main thread with a second full save.
        /// </summary>
        public static bool CanReuseRecentCheckpoint(
            long nowUtcTicks,
            long lastVerifiedUtcTicks,
            bool hasConflictingEvent,
            double reuseWindowSeconds = DefaultCheckpointReuseWindowSeconds)
        {
            if (lastVerifiedUtcTicks <= 0 || hasConflictingEvent || reuseWindowSeconds <= 0.0)
                return false;
            long delta = nowUtcTicks - lastVerifiedUtcTicks;
            if (delta < 0)
                return false;
            return delta <= (long)(reuseWindowSeconds * TimeSpan.TicksPerSecond);
        }

        /// <summary>
        /// B4 OfflineFloor MUST NEVER reuse a pre-disconnect checkpoint (which could lose up to 30s of normal building
        /// before disconnect). Other pre-mutation barriers may reuse a &lt;30s verified checkpoint with no conflicting event.
        /// </summary>
        public static bool AllowsCheckpointReuse(BarrierReason reason) =>
            reason != BarrierReason.OfflineFloor;

        public static bool IsProtectedBarrierSidecar(BarrierSidecarMeta? existing) =>
            existing != null && string.Equals(existing.BarrierReason, nameof(BarrierReason.OfflineFloor), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// When a non-OfflineFloor barrier reuses a &lt;30s checkpoint that already holds an OfflineFloor sidecar,
        /// preserve the OfflineFloor reason, actor, timestamp, and floor map (never clobbering B4 protection)
        /// while union-merging any newly affected worlds or known dupe birth worlds.
        /// </summary>
        public static BarrierSidecarMeta MergeReusedSidecar(BarrierSidecarMeta? existing, BarrierSidecarMeta incoming)
        {
            if (existing == null || !IsProtectedBarrierSidecar(existing))
                return incoming;

            var merged = new BarrierSidecarMeta
            {
                Version = existing.Version,
                CheckpointId = existing.CheckpointId,
                ColonyGuid = !string.IsNullOrEmpty(existing.ColonyGuid) ? existing.ColonyGuid : incoming.ColonyGuid,
                BranchId = existing.BranchId,
                BarrierReason = existing.BarrierReason,
                ActorPlayerKey = existing.ActorPlayerKey,
                UtcTicks = existing.UtcTicks > 0 ? existing.UtcTicks : incoming.UtcTicks,
                GameTime = existing.GameTime,
                EpochId = existing.EpochId,
                EventSeq = existing.EventSeq,
                TopologyRevision = existing.TopologyRevision,
                Coverage = existing.Coverage,
                CoverageGap = existing.CoverageGap,
                CoverageGapReason = existing.CoverageGapReason,
            };
            if (existing.AffectedWorldIds != null)
            {
                for (int i = 0; i < existing.AffectedWorldIds.Count; i++)
                    if (!merged.AffectedWorldIds.Contains(existing.AffectedWorldIds[i]))
                        merged.AffectedWorldIds.Add(existing.AffectedWorldIds[i]);
            }
            if (incoming.AffectedWorldIds != null)
            {
                for (int i = 0; i < incoming.AffectedWorldIds.Count; i++)
                    if (!merged.AffectedWorldIds.Contains(incoming.AffectedWorldIds[i]))
                        merged.AffectedWorldIds.Add(incoming.AffectedWorldIds[i]);
            }
            if (existing.OfflineFloors != null)
            {
                foreach (var kv in existing.OfflineFloors)
                    merged.OfflineFloors[kv.Key] = kv.Value;
            }
            if (incoming.OfflineFloors != null)
            {
                foreach (var kv in incoming.OfflineFloors)
                    if (!merged.OfflineFloors.ContainsKey(kv.Key))
                        merged.OfflineFloors[kv.Key] = kv.Value;
            }
            if (existing.KnownDupeBirthWorlds != null)
            {
                foreach (var kv in existing.KnownDupeBirthWorlds)
                    merged.KnownDupeBirthWorlds[kv.Key] = kv.Value;
            }
            if (incoming.KnownDupeBirthWorlds != null)
            {
                foreach (var kv in incoming.KnownDupeBirthWorlds)
                    merged.KnownDupeBirthWorlds[kv.Key] = kv.Value;
            }
            return merged;
        }

        public bool CanReuseLastCheckpoint(long nowUtcTicks, double reuseWindowSeconds = DefaultCheckpointReuseWindowSeconds) =>
            CanReuseLastCheckpoint(nowUtcTicks, BarrierReason.None, reuseWindowSeconds);

        public bool CanReuseLastCheckpoint(long nowUtcTicks, BarrierReason reason, double reuseWindowSeconds = DefaultCheckpointReuseWindowSeconds) =>
            AllowsCheckpointReuse(reason)
            && !string.IsNullOrEmpty(LastVerifiedCheckpointPath)
            && CanReuseRecentCheckpoint(nowUtcTicks, LastVerifiedCheckpointUtcTicks, HasConflictingEventSinceLastCheckpoint, reuseWindowSeconds);

        public void NoteVerifiedCheckpoint(string fullPath, long utcTicks)
        {
            LastVerifiedCheckpointPath = fullPath ?? string.Empty;
            LastVerifiedCheckpointUtcTicks = utcTicks;
            LastVerifiedCheckpointEpochId = CurrentEpochId;
            HasConflictingEventSinceLastCheckpoint = false;
        }

        public UniverseLedgerEvent AppendNewEvent(
            LedgerEventKind kind,
            long utcTicks,
            double gameTime,
            string? actorPlayerKey = null,
            string? actorDisplayName = null,
            int primaryWorldId = -1,
            IEnumerable<int>? affectedWorldIds = null,
            int subjectId = 0,
            string? checkpointFile = null,
            string? note = null,
            bool coverageGap = false)
        {
            var ev = new UniverseLedgerEvent
            {
                Seq = LastSeq + 1,
                UtcTicks = utcTicks,
                GameTime = gameTime,
                Kind = kind.ToString(),
                ActorPlayerKey = actorPlayerKey ?? string.Empty,
                ActorDisplayName = actorDisplayName ?? string.Empty,
                PrimaryWorldId = primaryWorldId,
                SubjectId = subjectId,
                CheckpointFile = checkpointFile ?? string.Empty,
                Note = note ?? string.Empty,
                CoverageGap = coverageGap,
            };
            if (affectedWorldIds != null)
            {
                foreach (int w in affectedWorldIds)
                {
                    if (w >= 0 && !ev.AffectedWorldIds.Contains(w))
                        ev.AffectedWorldIds.Add(w);
                }
            }
            if (primaryWorldId >= 0 && !ev.AffectedWorldIds.Contains(primaryWorldId))
                ev.AffectedWorldIds.Insert(0, primaryWorldId);
            ApplyEvent(ev);
            return ev;
        }

        public void ApplyEvent(UniverseLedgerEvent ev)
        {
            if (ev == null)
                return;
            if (ev.Seq > LastSeq)
                LastSeq = ev.Seq;

            RecentEvents.Add(ev);
            if (RecentEvents.Count > MaxRetainedRecentEvents)
                RecentEvents.RemoveAt(0);

            if (!Enum.TryParse<LedgerEventKind>(ev.Kind, ignoreCase: true, out var kind))
                return;

            switch (kind)
            {
                case LedgerEventKind.DupePrinted:
                    if (ev.SubjectId > 0 && ev.PrimaryWorldId >= 0)
                        DupeBirthWorlds[ev.SubjectId] = ev.PrimaryWorldId;
                    HasConflictingEventSinceLastCheckpoint = true;
                    break;

                case LedgerEventKind.CabinCreated:
                case LedgerEventKind.CabinDestroyed:
                case LedgerEventKind.RocketSelfDestruct:
                    TopologyRevision++;
                    CurrentEpochId++;
                    HasConflictingEventSinceLastCheckpoint = true;
                    break;

                case LedgerEventKind.RocketLaunch:
                case LedgerEventKind.RocketLand:
                case LedgerEventKind.HomeClaim:
                case LedgerEventKind.SecondaryClaim:
                case LedgerEventKind.SecondaryRelease:
                    CurrentEpochId++;
                    HasConflictingEventSinceLastCheckpoint = true;
                    break;

                case LedgerEventKind.RollbackExecuted:
                    CurrentEpochId++;
                    BranchId = $"b{LastSeq}";
                    HasConflictingEventSinceLastCheckpoint = true;
                    break;

                case LedgerEventKind.PlayerDisconnect:
                    if (!string.IsNullOrEmpty(ev.ActorPlayerKey) && ev.UtcTicks > 0)
                    {
                        ActiveOfflineFloors[ev.ActorPlayerKey] = new OfflineFloorRecord
                        {
                            PlayerKey = ev.ActorPlayerKey,
                            DisplayName = string.IsNullOrEmpty(ev.ActorDisplayName) ? ev.ActorPlayerKey : ev.ActorDisplayName,
                            UtcTicks = ev.UtcTicks,
                            GameTime = ev.GameTime,
                            CheckpointFileName = ev.CheckpointFile ?? string.Empty,
                        };
                    }
                    break;

                case LedgerEventKind.PlayerReconnect:
                    if (!string.IsNullOrEmpty(ev.ActorPlayerKey))
                        ActiveOfflineFloors.Remove(ev.ActorPlayerKey);
                    break;

                case LedgerEventKind.BarrierCheckpoint:
                    if (!string.IsNullOrEmpty(ev.CheckpointFile) && ev.UtcTicks > 0)
                    {
                        // Bind the freshly saved OfflineFloor checkpoint filename and never let its floor move backwards.
                        if (!string.IsNullOrEmpty(ev.ActorPlayerKey)
                            && string.Equals(ev.Note, nameof(BarrierReason.OfflineFloor), StringComparison.OrdinalIgnoreCase)
                            && ActiveOfflineFloors.TryGetValue(ev.ActorPlayerKey, out var floor))
                        {
                            floor.CheckpointFileName = ev.CheckpointFile;
                            if (ev.UtcTicks > floor.UtcTicks)
                                floor.UtcTicks = ev.UtcTicks;
                        }
                    }
                    break;

                case LedgerEventKind.CoverageGap:
                    CurrentEpochId++;
                    HasConflictingEventSinceLastCheckpoint = true;
                    break;
            }
        }

        /// <summary>
        /// Strict birth-world proof: returns true ONLY when the ledger (or checkpoint sidecar) recorded a verified
        /// <c>DupePrinted</c> event proving <paramref name="dupeInstanceId"/> was born on <paramref name="targetWorldId"/>.
        /// Pre-Stage1 unrecorded post-T0 duplicants ALWAYS return false (fail closed).
        /// </summary>
        public bool IsProvenBornInTargetWorld(int dupeInstanceId, int targetWorldId, BarrierSidecarMeta? historicalSidecar = null)
        {
            if (dupeInstanceId <= 0 || targetWorldId < 0)
                return false;
            if (DupeBirthWorlds.TryGetValue(dupeInstanceId, out int bornWorld))
                return bornWorld == targetWorldId;
            if (historicalSidecar?.KnownDupeBirthWorlds != null
                && historicalSidecar.KnownDupeBirthWorlds.TryGetValue(dupeInstanceId, out int sidecarBorn))
            {
                return sidecarBorn == targetWorldId;
            }
            return false;
        }

        /// <summary>
        /// Checks whether a topology/claim/cross-world boundary event affecting <paramref name="targetWorldId"/>
        /// occurred strictly after the historical checkpoint (by deterministic <paramref name="sinceEventSeq"/> when known,
        /// else <paramref name="sinceUtcTicks"/> or <paramref name="sinceGameTime"/>).
        /// </summary>
        public bool HasCrossEpochBoundaryForWorld(int targetWorldId, double sinceGameTime, long sinceUtcTicks = 0, long sinceEventSeq = 0)
        {
            for (int i = 0; i < RecentEvents.Count; i++)
            {
                var ev = RecentEvents[i];
                if (!IsAfterCheckpoint(ev, sinceGameTime, sinceUtcTicks, sinceEventSeq))
                    continue;
                if (!AffectsWorld(ev, targetWorldId))
                    continue;
                if (!Enum.TryParse<LedgerEventKind>(ev.Kind, ignoreCase: true, out var kind))
                    continue;
                if (kind == LedgerEventKind.CabinCreated
                    || kind == LedgerEventKind.CabinDestroyed
                    || kind == LedgerEventKind.RocketSelfDestruct
                    || kind == LedgerEventKind.SecondaryClaim
                    || kind == LedgerEventKind.SecondaryRelease)
                {
                    return true;
                }
            }
            return false;
        }

        public bool HasCoverageGapForWorld(int targetWorldId, double sinceGameTime, long sinceUtcTicks = 0, long sinceEventSeq = 0)
        {
            for (int i = 0; i < RecentEvents.Count; i++)
            {
                var ev = RecentEvents[i];
                if (!ev.CoverageGap && !string.Equals(ev.Kind, nameof(LedgerEventKind.CoverageGap), StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!IsAfterCheckpoint(ev, sinceGameTime, sinceUtcTicks, sinceEventSeq))
                    continue;
                if (ev.AffectedWorldIds.Count == 0 || AffectsWorld(ev, targetWorldId))
                    return true;
            }
            return false;
        }

        public HashSet<string> GetProtectedOfflineFloorFiles()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var floor in ActiveOfflineFloors.Values)
            {
                if (!string.IsNullOrEmpty(floor.CheckpointFileName))
                    set.Add(floor.CheckpointFileName);
            }
            return set;
        }

        public List<OfflinePlayerFloor> BuildOfflineFloorsForPlanner(IReadOnlyCollection<string>? currentlyOfflineKeys = null)
        {
            var result = new List<OfflinePlayerFloor>();
            HashSet<string>? filter = currentlyOfflineKeys != null
                ? new HashSet<string>(currentlyOfflineKeys, StringComparer.Ordinal)
                : null;
            foreach (var kv in ActiveOfflineFloors)
            {
                if (filter != null && !filter.Contains(kv.Key))
                    continue;
                if (kv.Value.UtcTicks <= 0)
                    continue;
                result.Add(new OfflinePlayerFloor
                {
                    PlayerKey = kv.Value.PlayerKey,
                    DisplayName = kv.Value.DisplayName,
                    OfflineFloorUtcTicks = kv.Value.UtcTicks,
                    CheckpointFileName = kv.Value.CheckpointFileName,
                    OfflineAtGameTime = kv.Value.GameTime,
                });
            }
            result.Sort((a, b) => string.CompareOrdinal(a.PlayerKey, b.PlayerKey));
            return result;
        }

        public Dictionary<string, long> SnapshotOfflineFloorTicks()
        {
            var map = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var kv in ActiveOfflineFloors)
            {
                if (kv.Value.UtcTicks > 0)
                    map[kv.Key] = kv.Value.UtcTicks;
            }
            return map;
        }

        private static bool IsAfterCheckpoint(UniverseLedgerEvent ev, double sinceGameTime, long sinceUtcTicks, long sinceEventSeq)
        {
            if (sinceEventSeq > 0 && ev.Seq > 0)
                return ev.Seq > sinceEventSeq;
            if (sinceUtcTicks > 0 && ev.UtcTicks > 0)
                return ev.UtcTicks > sinceUtcTicks;
            return ev.GameTime > sinceGameTime + 0.05;
        }

        private static bool AffectsWorld(UniverseLedgerEvent ev, int worldId)
        {
            if (ev.PrimaryWorldId == worldId)
                return true;
            for (int i = 0; i < ev.AffectedWorldIds.Count; i++)
            {
                if (ev.AffectedWorldIds[i] == worldId)
                    return true;
            }
            return false;
        }
    }
}

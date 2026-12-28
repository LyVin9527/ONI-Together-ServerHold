#nullable enable
using System;
using System.Collections.Generic;

namespace Shared.SharedUniverse
{
    public enum RocketDomainKind : byte
    {
        DockedOnWorld = 0,
        InFlight = 1,
    }

    public enum OutpostMode : byte
    {
        PublicFrontier = 0,
        ExclusiveOutpost = 1,
        CoOpOutpost = 2,
    }

    /// <summary>
    /// Composable pause reason flags for outposts and simulation domains.
    /// Clearing <see cref="AllMembersOffline"/> MUST NEVER clear <see cref="Manual"/>.
    /// </summary>
    [Flags]
    public enum PauseReasons : int
    {
        None = 0,
        Manual = 1 << 0,
        AllMembersOffline = 1 << 1,
        HostLock = 1 << 2,
        SwapLock = 1 << 3,
    }

    /// <summary>
    /// 5-dimensional permanent rocket identity separating permanent GUID, craft NetId, cabin slot + generation,
    /// construction origin, owner player, and current physical simulation domain (B2/B5).
    /// </summary>
    public sealed class RocketIdentityRecord
    {
        public string RocketGuid { get; set; } = string.Empty;
        public int CraftNetId { get; set; }
        public int CabinWorldId { get; set; } = -1;
        public int CabinGeneration { get; set; }
        public string OriginWorldKey { get; set; } = string.Empty;
        public string OwnerPlayerKey { get; set; } = string.Empty;
        public RocketDomainKind DomainKind { get; set; } = RocketDomainKind.DockedOnWorld;
        public int DockedWorldId { get; set; } = -1;
        public bool IsUnmannedRoboPilot { get; set; }
        public bool Retired { get; set; }

        public RocketIdentityRecord Clone() => new RocketIdentityRecord
        {
            RocketGuid = RocketGuid,
            CraftNetId = CraftNetId,
            CabinWorldId = CabinWorldId,
            CabinGeneration = CabinGeneration,
            OriginWorldKey = OriginWorldKey,
            OwnerPlayerKey = OwnerPlayerKey,
            DomainKind = DomainKind,
            DockedWorldId = DockedWorldId,
            IsUnmannedRoboPilot = IsUnmannedRoboPilot,
            Retired = Retired,
        };
    }

    /// <summary>
    /// Outpost governance record supporting PublicFrontier, ExclusiveOutpost, and CoOpOutpost (B3/B6)
    /// with composable <see cref="PauseReasons"/> and 5-minute CoOp manual pause leases.
    /// </summary>
    public sealed class OutpostRecord
    {
        public int WorldId { get; set; } = -1;
        public string WorldKey { get; set; } = string.Empty;
        public OutpostMode Mode { get; set; } = OutpostMode.PublicFrontier;
        public string PrimaryOwnerKey { get; set; } = string.Empty;
        public List<string> MemberPlayerKeys { get; set; } = new List<string>();
        public List<string> PendingInviteKeys { get; set; } = new List<string>();
        public PauseReasons PauseFlags { get; set; } = PauseReasons.None;
        public string ManualPauseActorKey { get; set; } = string.Empty;
        public long ManualPauseLeaseExpiresUtcTicks { get; set; }

        public bool IsPaused => PauseFlags != PauseReasons.None;

        public OutpostRecord Clone() => new OutpostRecord
        {
            WorldId = WorldId,
            WorldKey = WorldKey,
            Mode = Mode,
            PrimaryOwnerKey = PrimaryOwnerKey,
            MemberPlayerKeys = new List<string>(MemberPlayerKeys),
            PendingInviteKeys = new List<string>(PendingInviteKeys),
            PauseFlags = PauseFlags,
            ManualPauseActorKey = ManualPauseActorKey,
            ManualPauseLeaseExpiresUtcTicks = ManualPauseLeaseExpiresUtcTicks,
        };
    }

    public sealed class OutpostConnectivityDelta
    {
        public List<int> NewlyFrozenWorldIds { get; } = new List<int>();
        public List<int> ManualLeaseReleasedWorldIds { get; } = new List<int>();
    }

    public sealed class OutpostReconnectTransition
    {
        public int WorldId { get; set; }
        public OutpostMode Mode { get; set; }
        public bool ClearedAllMembersOffline { get; set; }
        public bool FirstReconnectManualTransition { get; set; }
        public bool StillPaused => CurrentPauseFlags != PauseReasons.None;
        public PauseReasons CurrentPauseFlags { get; set; }
    }

    /// <summary>Flat primitive-list DTO for crash-proof KSerialization in <c>UniverseAuthorityStateV1</c>.</summary>
    public sealed class UniverseAuthoritySaveData
    {
        public const char ListSeparator = '\u001F';

        public int SchemaVersion = UniverseAuthorityModel.CurrentSchemaVersion;

        public List<string> RocketGuids = new List<string>();
        public List<int> RocketCraftNetIds = new List<int>();
        public List<int> RocketCabinWorldIds = new List<int>();
        public List<int> RocketCabinGenerations = new List<int>();
        public List<string> RocketOriginWorldKeys = new List<string>();
        public List<string> RocketOwnerPlayerKeys = new List<string>();
        public List<int> RocketDomainKinds = new List<int>();
        public List<int> RocketDockedWorldIds = new List<int>();
        public List<bool> RocketIsUnmanned = new List<bool>();
        public List<bool> RocketRetired = new List<bool>();

        public List<int> OutpostWorldIds = new List<int>();
        public List<string> OutpostWorldKeys = new List<string>();
        public List<int> OutpostModes = new List<int>();
        public List<string> OutpostPrimaryOwners = new List<string>();
        public List<string> OutpostMembersPacked = new List<string>();
        public List<string> OutpostPendingInvitesPacked = new List<string>();
        public List<int> OutpostPauseFlags = new List<int>();
        public List<string> OutpostManualPauseActors = new List<string>();
        public List<long> OutpostManualPauseLeaseExpires = new List<long>();
    }

    /// <summary>
    /// Pure single source of truth for Stage 2A rocket permanent identity, outpost co-op governance (B3),
    /// composable <see cref="PauseReasons"/>, B6 first-reconnect-to-Manual transitions, 5-minute CoOp manual pause
    /// leases, and B2/B5 docked vs space rocket domain rules.
    /// </summary>
    public sealed class UniverseAuthorityModel
    {
        public const int CurrentSchemaVersion = 1;
        public const double DefaultManualPauseLeaseSeconds = 300.0;

        private readonly Dictionary<string, RocketIdentityRecord> _rocketsByGuid = new Dictionary<string, RocketIdentityRecord>(StringComparer.Ordinal);
        private readonly Dictionary<int, OutpostRecord> _outpostsByWorld = new Dictionary<int, OutpostRecord>();

        public int SchemaVersion { get; set; } = CurrentSchemaVersion;

        public IReadOnlyDictionary<string, RocketIdentityRecord> Rockets => _rocketsByGuid;
        public IReadOnlyDictionary<int, OutpostRecord> Outposts => _outpostsByWorld;

        public void Clear()
        {
            _rocketsByGuid.Clear();
            _outpostsByWorld.Clear();
        }

        public static string WorldKeyFor(int worldId) => worldId >= 0 ? $"w{worldId}" : string.Empty;

        public static bool TryParseWorldKey(string? worldKey, out int worldId)
        {
            worldId = -1;
            if (string.IsNullOrEmpty(worldKey) || worldKey!.Length < 2 || (worldKey[0] != 'w' && worldKey[0] != 'W'))
                return false;
            return int.TryParse(worldKey.Substring(1), out worldId) && worldId >= 0;
        }

        // ---- 5-Dimensional Rocket Identity (B2 / B5) ----

        public RocketIdentityRecord RegisterOrUpdateRocket(
            string? rocketGuid,
            int craftNetId,
            int cabinWorldId,
            string? originWorldKey,
            string? ownerPlayerKey,
            RocketDomainKind domainKind,
            int dockedWorldId,
            bool isUnmannedRoboPilot)
        {
            RocketIdentityRecord? rec = null;
            if (!string.IsNullOrEmpty(rocketGuid))
                _rocketsByGuid.TryGetValue(rocketGuid!, out rec);
            if (rec == null && craftNetId != 0)
                TryGetRocketByNetId(craftNetId, out rec);
            if (rec == null && cabinWorldId >= 0)
                TryGetRocketByCabinWorldId(cabinWorldId, out rec);

            if (rec == null)
            {
                string id = !string.IsNullOrEmpty(rocketGuid)
                    ? rocketGuid!
                    : (craftNetId != 0 ? $"r-net-{craftNetId}" : $"r-{Guid.NewGuid():N}");
                rec = new RocketIdentityRecord
                {
                    RocketGuid = id,
                    CraftNetId = craftNetId,
                    CabinWorldId = cabinWorldId,
                    CabinGeneration = cabinWorldId >= 0 ? 1 : 0,
                    OriginWorldKey = originWorldKey ?? string.Empty,
                    OwnerPlayerKey = ownerPlayerKey ?? string.Empty,
                    DomainKind = domainKind,
                    DockedWorldId = domainKind == RocketDomainKind.DockedOnWorld ? dockedWorldId : -1,
                    IsUnmannedRoboPilot = isUnmannedRoboPilot,
                    Retired = false,
                };
                _rocketsByGuid[rec.RocketGuid] = rec;
                return rec;
            }

            if (craftNetId != 0)
                rec.CraftNetId = craftNetId;

            // Preserve permanent OriginWorldKey & OwnerPlayerKey once established; never let docking on another
            // player's planet steal ownership or rewrite origin.
            if (string.IsNullOrEmpty(rec.OriginWorldKey) && !string.IsNullOrEmpty(originWorldKey))
                rec.OriginWorldKey = originWorldKey!;

            if (string.IsNullOrEmpty(rec.OwnerPlayerKey) && !string.IsNullOrEmpty(ownerPlayerKey))
                rec.OwnerPlayerKey = ownerPlayerKey!;

            // CabinGeneration bumps whenever a rocket attaches a cabin slot different from its current CabinWorldId
            // (works cleanly across save/reload: 0->1 first cabin, 1->2 after destroy (CabinWorldId=-1) & rebuild!).
            if (cabinWorldId >= 0 && rec.CabinWorldId != cabinWorldId)
            {
                rec.CabinGeneration++;
                rec.CabinWorldId = cabinWorldId;
            }

            rec.DomainKind = domainKind;
            rec.DockedWorldId = domainKind == RocketDomainKind.DockedOnWorld ? dockedWorldId : -1;
            rec.IsUnmannedRoboPilot = isUnmannedRoboPilot;
            rec.Retired = false;
            return rec;
        }

        public bool TransferRocketOwner(string? rocketGuid, string newOwnerPlayerKey)
        {
            if (string.IsNullOrEmpty(rocketGuid) || string.IsNullOrEmpty(newOwnerPlayerKey))
                return false;
            if (!_rocketsByGuid.TryGetValue(rocketGuid!, out var rec))
                return false;
            rec.OwnerPlayerKey = newOwnerPlayerKey;
            return true;
        }

        public RocketIdentityRecord? OnCabinCreated(string? rocketGuid, int craftNetId, int newCabinWorldId, string? originWorldKey = null, string? ownerPlayerKey = null)
        {
            if (newCabinWorldId < 0)
                return null;
            RocketIdentityRecord? rec = null;
            if (!string.IsNullOrEmpty(rocketGuid))
                _rocketsByGuid.TryGetValue(rocketGuid!, out rec);
            if (rec == null && craftNetId != 0)
                TryGetRocketByNetId(craftNetId, out rec);

            if (rec == null)
            {
                return RegisterOrUpdateRocket(
                    rocketGuid,
                    craftNetId,
                    newCabinWorldId,
                    originWorldKey,
                    ownerPlayerKey,
                    RocketDomainKind.DockedOnWorld,
                    TryParseWorldKey(originWorldKey, out int ow) ? ow : -1,
                    isUnmannedRoboPilot: false);
            }

            if (rec.CabinWorldId != newCabinWorldId)
            {
                rec.CabinGeneration++;
                rec.CabinWorldId = newCabinWorldId;
            }
            return rec;
        }

        public bool OnCabinDestroyed(int cabinWorldId, out RocketIdentityRecord? updated)
        {
            updated = null;
            if (cabinWorldId < 0 || !TryGetRocketByCabinWorldId(cabinWorldId, out var rec) || rec == null)
                return false;
            rec.CabinWorldId = -1;
            updated = rec;
            return true;
        }

        /// <summary>B2: Launching switches rocket immediately from DockedOnWorld to InFlight(OwnerPlayerKey).</summary>
        public RocketIdentityRecord? OnRocketLaunched(string? rocketGuid, int craftNetId, int cabinWorldId)
        {
            var rec = FindRocket(rocketGuid, craftNetId, cabinWorldId);
            if (rec == null)
                return null;
            rec.DomainKind = RocketDomainKind.InFlight;
            rec.DockedWorldId = -1;
            if (cabinWorldId >= 0)
                rec.CabinWorldId = cabinWorldId;
            if (craftNetId != 0)
                rec.CraftNetId = craftNetId;
            return rec;
        }

        /// <summary>B2: Landing switches rocket immediately from InFlight to DockedOnWorld(destinationWorldId).</summary>
        public RocketIdentityRecord? OnRocketLanded(string? rocketGuid, int craftNetId, int cabinWorldId, int destinationWorldId)
        {
            var rec = FindRocket(rocketGuid, craftNetId, cabinWorldId);
            if (rec == null)
                return null;
            rec.DomainKind = RocketDomainKind.DockedOnWorld;
            rec.DockedWorldId = destinationWorldId;
            if (cabinWorldId >= 0)
                rec.CabinWorldId = cabinWorldId;
            if (craftNetId != 0)
                rec.CraftNetId = craftNetId;
            return rec;
        }

        public bool RetireRocket(string? rocketGuid, int craftNetId = 0)
        {
            var rec = FindRocket(rocketGuid, craftNetId, -1);
            if (rec == null)
                return false;
            rec.Retired = true;
            rec.CabinWorldId = -1;
            rec.DockedWorldId = -1;
            return true;
        }

        public RocketIdentityRecord? FindRocket(string? rocketGuid, int craftNetId, int cabinWorldId)
        {
            if (!string.IsNullOrEmpty(rocketGuid) && _rocketsByGuid.TryGetValue(rocketGuid!, out var byGuid))
                return byGuid;
            if (craftNetId != 0 && TryGetRocketByNetId(craftNetId, out var byNet))
                return byNet;
            if (cabinWorldId >= 0 && TryGetRocketByCabinWorldId(cabinWorldId, out var byCabin))
                return byCabin;
            return null;
        }

        public bool TryGetRocketByGuid(string? rocketGuid, out RocketIdentityRecord? record)
        {
            record = null;
            return !string.IsNullOrEmpty(rocketGuid) && _rocketsByGuid.TryGetValue(rocketGuid!, out record);
        }

        public bool TryGetRocketByNetId(int craftNetId, out RocketIdentityRecord? record)
        {
            record = null;
            if (craftNetId == 0)
                return false;
            foreach (var r in _rocketsByGuid.Values)
            {
                if (!r.Retired && r.CraftNetId == craftNetId)
                {
                    record = r;
                    return true;
                }
            }
            return false;
        }

        public bool TryGetRocketByCabinWorldId(int cabinWorldId, out RocketIdentityRecord? record)
        {
            record = null;
            if (cabinWorldId < 0)
                return false;
            foreach (var r in _rocketsByGuid.Values)
            {
                if (!r.Retired && r.CabinWorldId == cabinWorldId)
                {
                    record = r;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// B5 (LOCKED): ALL rockets in space (both crewed AND unmanned RoboPilotModule) follow their owner's
        /// pause/freeze/resume state (while DedicatedTimelinePolicy still guarantees a 0-player dedicated server sleeps).
        /// B2 (LOCKED): Docked rockets obey the docked planet's pause/sim instead.
        /// </summary>
        public static bool ShouldSpaceRocketFollowOwnerPause(RocketIdentityRecord? rocket) =>
            rocket != null
            && !rocket.Retired
            && rocket.DomainKind == RocketDomainKind.InFlight
            && !string.IsNullOrEmpty(rocket.OwnerPlayerKey);

        public string? ResolveEffectivePauseOwner(int craftNetId, int cabinWorldId, Func<int, string?>? worldOwnerOf = null)
        {
            var rec = FindRocket(null, craftNetId, cabinWorldId);
            if (rec == null || rec.Retired)
                return null;
            if (rec.DomainKind == RocketDomainKind.DockedOnWorld && rec.DockedWorldId >= 0)
                return worldOwnerOf != null ? worldOwnerOf(rec.DockedWorldId) : null;
            return !string.IsNullOrEmpty(rec.OwnerPlayerKey) ? rec.OwnerPlayerKey : null;
        }

        public List<RocketIdentityRecord> GetInFlightRocketsOwnedBy(string playerKey)
        {
            var list = new List<RocketIdentityRecord>();
            if (string.IsNullOrEmpty(playerKey))
                return list;
            foreach (var r in _rocketsByGuid.Values)
            {
                if (!r.Retired
                    && r.DomainKind == RocketDomainKind.InFlight
                    && string.Equals(r.OwnerPlayerKey, playerKey, StringComparison.Ordinal))
                {
                    list.Add(r);
                }
            }
            return list;
        }

        // ---- Outpost Membership (B3) & Composable PauseReasons + B6 + 5-min Lease ----

        public OutpostRecord GetOrCreateOutpost(int worldId, string? worldKey = null)
        {
            if (_outpostsByWorld.TryGetValue(worldId, out var existing))
            {
                if (string.IsNullOrEmpty(existing.WorldKey))
                    existing.WorldKey = string.IsNullOrEmpty(worldKey) ? WorldKeyFor(worldId) : worldKey!;
                return existing;
            }
            var created = new OutpostRecord
            {
                WorldId = worldId,
                WorldKey = string.IsNullOrEmpty(worldKey) ? WorldKeyFor(worldId) : worldKey!,
                Mode = OutpostMode.PublicFrontier,
            };
            _outpostsByWorld[worldId] = created;
            return created;
        }

        public bool TryGetOutpost(int worldId, out OutpostRecord? record) =>
            _outpostsByWorld.TryGetValue(worldId, out record);

        public bool ClaimExclusiveOutpost(int worldId, string ownerKey, out string reason, string? worldKey = null)
        {
            reason = string.Empty;
            if (worldId < 0 || string.IsNullOrEmpty(ownerKey))
            {
                reason = "无效的星球或玩家标识。";
                return false;
            }
            var rec = GetOrCreateOutpost(worldId, worldKey);
            if (rec.Mode != OutpostMode.PublicFrontier && !string.Equals(rec.PrimaryOwnerKey, ownerKey, StringComparison.Ordinal))
            {
                reason = "该分星已被其他玩家认领。";
                return false;
            }
            rec.Mode = OutpostMode.ExclusiveOutpost;
            rec.PrimaryOwnerKey = ownerKey;
            rec.MemberPlayerKeys.Clear();
            rec.MemberPlayerKeys.Add(ownerKey);
            rec.PendingInviteKeys.Clear();
            return true;
        }

        /// <summary>B3: Explicit invite from an ExclusiveOutpost/CoOpOutpost member (or host) to upgrade/add a co-op member.</summary>
        public bool InviteToCoOpOutpost(int worldId, string inviterKey, string inviteeKey, bool isHost, out string reason)
        {
            reason = string.Empty;
            if (worldId < 0 || string.IsNullOrEmpty(inviteeKey))
            {
                reason = "无效的邀请参数。";
                return false;
            }
            if (!_outpostsByWorld.TryGetValue(worldId, out var rec) || rec.Mode == OutpostMode.PublicFrontier)
            {
                reason = "请先认领该分星再邀请共管成员。";
                return false;
            }
            if (!isHost && !IsOutpostMember(rec, inviterKey))
            {
                reason = "只有该分星现有成员或房主可以发起共管邀请。";
                return false;
            }
            if (IsOutpostMember(rec, inviteeKey))
            {
                reason = "该玩家已是此共管哨站的成员。";
                return false;
            }
            if (!rec.PendingInviteKeys.Contains(inviteeKey))
                rec.PendingInviteKeys.Add(inviteeKey);
            return true;
        }

        public bool AcceptCoOpInvite(int worldId, string inviteeKey, out string reason)
        {
            reason = string.Empty;
            if (worldId < 0 || string.IsNullOrEmpty(inviteeKey))
            {
                reason = "无效的接受邀请参数。";
                return false;
            }
            if (!_outpostsByWorld.TryGetValue(worldId, out var rec) || rec.Mode == OutpostMode.PublicFrontier)
            {
                reason = "目标分星不存在有效共管邀请。";
                return false;
            }
            if (!rec.PendingInviteKeys.Remove(inviteeKey))
            {
                reason = "未找到发给你的共管邀请。";
                return false;
            }
            if (!rec.MemberPlayerKeys.Contains(inviteeKey))
                rec.MemberPlayerKeys.Add(inviteeKey);
            rec.Mode = rec.MemberPlayerKeys.Count >= 2 ? OutpostMode.CoOpOutpost : OutpostMode.ExclusiveOutpost;
            return true;
        }

        public bool LeaveOutpost(int worldId, string playerKey, bool isHost, out string reason)
        {
            reason = string.Empty;
            if (!_outpostsByWorld.TryGetValue(worldId, out var rec) || rec.Mode == OutpostMode.PublicFrontier)
            {
                reason = "该星球当前为无主公地。";
                return false;
            }
            if (!isHost && !IsOutpostMember(rec, playerKey))
            {
                reason = "你不是该分星的成员。";
                return false;
            }
            rec.MemberPlayerKeys.Remove(playerKey);
            rec.PendingInviteKeys.Remove(playerKey);
            if (string.Equals(rec.ManualPauseActorKey, playerKey, StringComparison.Ordinal))
            {
                rec.PauseFlags &= ~PauseReasons.Manual;
                rec.ManualPauseActorKey = string.Empty;
                rec.ManualPauseLeaseExpiresUtcTicks = 0L;
            }

            if (rec.MemberPlayerKeys.Count == 0)
            {
                rec.Mode = OutpostMode.PublicFrontier;
                rec.PrimaryOwnerKey = string.Empty;
                rec.PendingInviteKeys.Clear();
                rec.PauseFlags &= ~(PauseReasons.Manual | PauseReasons.AllMembersOffline);
                rec.ManualPauseActorKey = string.Empty;
                rec.ManualPauseLeaseExpiresUtcTicks = 0L;
            }
            else if (rec.MemberPlayerKeys.Count == 1)
            {
                rec.Mode = OutpostMode.ExclusiveOutpost;
                rec.PrimaryOwnerKey = rec.MemberPlayerKeys[0];
            }
            else if (string.Equals(rec.PrimaryOwnerKey, playerKey, StringComparison.Ordinal))
            {
                rec.PrimaryOwnerKey = rec.MemberPlayerKeys[0];
            }
            return true;
        }

        public static bool IsOutpostMember(OutpostRecord? rec, string? playerKey)
        {
            if (rec == null || string.IsNullOrEmpty(playerKey))
                return false;
            if (string.Equals(rec.PrimaryOwnerKey, playerKey, StringComparison.Ordinal))
                return true;
            for (int i = 0; i < rec.MemberPlayerKeys.Count; i++)
            {
                if (string.Equals(rec.MemberPlayerKeys[i], playerKey, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        public bool CanControlOutpostPause(int worldId, string? actorKey, bool isHost)
        {
            if (isHost)
                return true;
            return _outpostsByWorld.TryGetValue(worldId, out var rec) && rec.Mode != OutpostMode.PublicFrontier && IsOutpostMember(rec, actorKey);
        }

        public List<int> GetOutpostWorldsForMember(string playerKey)
        {
            var result = new List<int>();
            if (string.IsNullOrEmpty(playerKey))
                return result;
            foreach (var rec in _outpostsByWorld.Values)
            {
                if (rec.Mode != OutpostMode.PublicFrontier && IsOutpostMember(rec, playerKey))
                    result.Add(rec.WorldId);
            }
            result.Sort();
            return result;
        }

        public bool ApplyManualPause(
            int worldId,
            string actorKey,
            bool isHost,
            long nowUtcTicks,
            out string reason,
            double leaseSeconds = DefaultManualPauseLeaseSeconds)
        {
            reason = string.Empty;
            if (!CanControlOutpostPause(worldId, actorKey, isHost))
            {
                reason = "只能暂停自己所属或共管的星球。";
                return false;
            }
            var rec = GetOrCreateOutpost(worldId);
            rec.PauseFlags |= PauseReasons.Manual;
            rec.ManualPauseActorKey = actorKey ?? string.Empty;
            if (rec.Mode == OutpostMode.CoOpOutpost && leaseSeconds > 0.0 && nowUtcTicks > 0)
                rec.ManualPauseLeaseExpiresUtcTicks = nowUtcTicks + (long)(leaseSeconds * TimeSpan.TicksPerSecond);
            else
                rec.ManualPauseLeaseExpiresUtcTicks = 0L;
            return true;
        }

        public bool ApplyManualResume(int worldId, string actorKey, bool isHost, out string reason)
        {
            reason = string.Empty;
            if (!CanControlOutpostPause(worldId, actorKey, isHost))
            {
                reason = "只能恢复自己所属或共管的星球。";
                return false;
            }
            var rec = GetOrCreateOutpost(worldId);
            if ((rec.PauseFlags & PauseReasons.SwapLock) != 0)
            {
                reason = "星球回档同步锁定中，暂不能恢复。";
                return false;
            }
            if (!isHost && (rec.PauseFlags & PauseReasons.HostLock) != 0)
            {
                reason = "该星球当前由房主锁定暂停。";
                return false;
            }
            rec.PauseFlags &= ~(PauseReasons.Manual | PauseReasons.AllMembersOffline);
            if (isHost)
                rec.PauseFlags &= ~PauseReasons.HostLock;
            rec.ManualPauseActorKey = string.Empty;
            rec.ManualPauseLeaseExpiresUtcTicks = 0L;
            return true;
        }

        public void SetLockFlag(int worldId, PauseReasons lockFlag, bool active)
        {
            var rec = GetOrCreateOutpost(worldId);
            if (active)
                rec.PauseFlags |= lockFlag;
            else
                rec.PauseFlags &= ~lockFlag;
        }

        /// <summary>
        /// Handles a member disconnecting:
        /// 1. On <see cref="OutpostMode.CoOpOutpost"/>, if the disconnecting player held the 5-min Manual pause lease
        ///    while another co-op member is STILL online, releases <see cref="PauseReasons.Manual"/> immediately!
        /// 2. If NO member remains online, sets <see cref="PauseReasons.AllMembersOffline"/> WITHOUT clearing any pre-existing Manual flag!
        /// </summary>
        public OutpostConnectivityDelta OnMemberDisconnected(
            string playerKey,
            IReadOnlyCollection<string>? remainingOnlinePlayerKeys,
            long nowUtcTicks)
        {
            var delta = new OutpostConnectivityDelta();
            if (string.IsNullOrEmpty(playerKey))
                return delta;
            var online = remainingOnlinePlayerKeys != null
                ? new HashSet<string>(remainingOnlinePlayerKeys, StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            online.Remove(playerKey);

            foreach (var rec in _outpostsByWorld.Values)
            {
                if (rec.Mode == OutpostMode.PublicFrontier || !IsOutpostMember(rec, playerKey))
                    continue;

                bool anyMemberOnline = HasAnyOnlineMember(rec, online);
                if (anyMemberOnline)
                {
                    // B3: Release CoOpOutpost manual pause lease immediately when the pausing actor disconnects!
                    if (rec.Mode == OutpostMode.CoOpOutpost
                        && (rec.PauseFlags & PauseReasons.Manual) != 0
                        && string.Equals(rec.ManualPauseActorKey, playerKey, StringComparison.Ordinal))
                    {
                        rec.PauseFlags &= ~PauseReasons.Manual;
                        rec.ManualPauseActorKey = string.Empty;
                        rec.ManualPauseLeaseExpiresUtcTicks = 0L;
                        delta.ManualLeaseReleasedWorldIds.Add(rec.WorldId);
                    }
                }
                else
                {
                    bool wasOffline = (rec.PauseFlags & PauseReasons.AllMembersOffline) != 0;
                    rec.PauseFlags |= PauseReasons.AllMembersOffline;
                    if (!wasOffline)
                        delta.NewlyFrozenWorldIds.Add(rec.WorldId);
                }
            }
            delta.NewlyFrozenWorldIds.Sort();
            delta.ManualLeaseReleasedWorldIds.Sort();
            return delta;
        }

        /// <summary>
        /// Handles a member reconnecting:
        /// - Clearing <see cref="PauseReasons.AllMembersOffline"/> NEVER clears pre-existing <see cref="PauseReasons.Manual"/>!
        /// - **B6 (LOCKED)**: On <see cref="OutpostMode.CoOpOutpost"/> (and <see cref="OutpostMode.ExclusiveOutpost"/>),
        ///   when <see cref="PauseReasons.AllMembersOffline"/> clears because the FIRST member reconnects, atomically adds
        ///   <see cref="PauseReasons.Manual"/> and marks <see cref="OutpostReconnectTransition.FirstReconnectManualTransition"/> = true
        ///   so the host notifies that player to press Space when ready!
        /// </summary>
        public List<OutpostReconnectTransition> OnMemberReconnected(
            string playerKey,
            long nowUtcTicks,
            double coOpLeaseSeconds = DefaultManualPauseLeaseSeconds)
        {
            var result = new List<OutpostReconnectTransition>();
            if (string.IsNullOrEmpty(playerKey))
                return result;

            foreach (var rec in _outpostsByWorld.Values)
            {
                if (rec.Mode == OutpostMode.PublicFrontier || !IsOutpostMember(rec, playerKey))
                    continue;

                bool hadOffline = (rec.PauseFlags & PauseReasons.AllMembersOffline) != 0;
                if (!hadOffline)
                    continue;

                bool hadManualBefore = (rec.PauseFlags & PauseReasons.Manual) != 0;
                rec.PauseFlags &= ~PauseReasons.AllMembersOffline;
                // B6: First member reconnecting to an offline-frozen outpost transitions AllMembersOffline -> Manual
                // so the outpost stays protected until the returning player presses Space!
                rec.PauseFlags |= PauseReasons.Manual;
                if (!hadManualBefore)
                {
                    rec.ManualPauseActorKey = playerKey;
                    rec.ManualPauseLeaseExpiresUtcTicks = rec.Mode == OutpostMode.CoOpOutpost && coOpLeaseSeconds > 0.0 && nowUtcTicks > 0
                        ? nowUtcTicks + (long)(coOpLeaseSeconds * TimeSpan.TicksPerSecond)
                        : 0L;
                }

                result.Add(new OutpostReconnectTransition
                {
                    WorldId = rec.WorldId,
                    Mode = rec.Mode,
                    ClearedAllMembersOffline = true,
                    FirstReconnectManualTransition = true,
                    CurrentPauseFlags = rec.PauseFlags,
                });
            }
            result.Sort((a, b) => a.WorldId.CompareTo(b.WorldId));
            return result;
        }

        /// <summary>
        /// B3: Expires 5-minute manual pause leases on <see cref="OutpostMode.CoOpOutpost"/>.
        /// Clears ONLY <see cref="PauseReasons.Manual"/>; never clears <see cref="PauseReasons.AllMembersOffline"/>,
        /// <see cref="PauseReasons.HostLock"/>, or <see cref="PauseReasons.SwapLock"/>.
        /// </summary>
        public List<int> TickManualPauseLeases(long nowUtcTicks)
        {
            var expired = new List<int>();
            if (nowUtcTicks <= 0)
                return expired;
            foreach (var rec in _outpostsByWorld.Values)
            {
                if (rec.Mode != OutpostMode.CoOpOutpost)
                    continue;
                if ((rec.PauseFlags & PauseReasons.Manual) == 0)
                    continue;
                if (rec.ManualPauseLeaseExpiresUtcTicks <= 0 || nowUtcTicks < rec.ManualPauseLeaseExpiresUtcTicks)
                    continue;
                rec.PauseFlags &= ~PauseReasons.Manual;
                rec.ManualPauseActorKey = string.Empty;
                rec.ManualPauseLeaseExpiresUtcTicks = 0L;
                expired.Add(rec.WorldId);
            }
            expired.Sort();
            return expired;
        }

        private static bool HasAnyOnlineMember(OutpostRecord rec, HashSet<string> online)
        {
            if (online.Count == 0)
                return false;
            for (int i = 0; i < rec.MemberPlayerKeys.Count; i++)
            {
                if (online.Contains(rec.MemberPlayerKeys[i]))
                    return true;
            }
            return !string.IsNullOrEmpty(rec.PrimaryOwnerKey) && online.Contains(rec.PrimaryOwnerKey);
        }

        // ---- Serialization & Single-World Splice ----

        public UniverseAuthoritySaveData Capture()
        {
            var data = new UniverseAuthoritySaveData { SchemaVersion = SchemaVersion };

            var rocketKeys = new List<string>(_rocketsByGuid.Keys);
            rocketKeys.Sort(StringComparer.Ordinal);
            for (int i = 0; i < rocketKeys.Count; i++)
            {
                var r = _rocketsByGuid[rocketKeys[i]];
                data.RocketGuids.Add(r.RocketGuid);
                data.RocketCraftNetIds.Add(r.CraftNetId);
                data.RocketCabinWorldIds.Add(r.CabinWorldId);
                data.RocketCabinGenerations.Add(r.CabinGeneration);
                data.RocketOriginWorldKeys.Add(r.OriginWorldKey);
                data.RocketOwnerPlayerKeys.Add(r.OwnerPlayerKey);
                data.RocketDomainKinds.Add((int)r.DomainKind);
                data.RocketDockedWorldIds.Add(r.DockedWorldId);
                data.RocketIsUnmanned.Add(r.IsUnmannedRoboPilot);
                data.RocketRetired.Add(r.Retired);
            }

            var outpostIds = new List<int>(_outpostsByWorld.Keys);
            outpostIds.Sort();
            for (int i = 0; i < outpostIds.Count; i++)
            {
                var o = _outpostsByWorld[outpostIds[i]];
                data.OutpostWorldIds.Add(o.WorldId);
                data.OutpostWorldKeys.Add(o.WorldKey);
                data.OutpostModes.Add((int)o.Mode);
                data.OutpostPrimaryOwners.Add(o.PrimaryOwnerKey);
                data.OutpostMembersPacked.Add(PackStrings(o.MemberPlayerKeys));
                data.OutpostPendingInvitesPacked.Add(PackStrings(o.PendingInviteKeys));
                data.OutpostPauseFlags.Add((int)o.PauseFlags);
                data.OutpostManualPauseActors.Add(o.ManualPauseActorKey);
                data.OutpostManualPauseLeaseExpires.Add(o.ManualPauseLeaseExpiresUtcTicks);
            }

            return data;
        }

        public void Restore(UniverseAuthoritySaveData? data)
        {
            Clear();
            if (data == null)
                return;

            SchemaVersion = data.SchemaVersion > 0 ? data.SchemaVersion : CurrentSchemaVersion;

            int rn = data.RocketGuids?.Count ?? 0;
            for (int i = 0; i < rn; i++)
            {
                string guid = data.RocketGuids![i];
                if (string.IsNullOrEmpty(guid))
                    continue;
                int restoredCabinId = i < (data.RocketCabinWorldIds?.Count ?? 0) ? data.RocketCabinWorldIds![i] : -1;
                var rec = new RocketIdentityRecord
                {
                    RocketGuid = guid,
                    CraftNetId = i < (data.RocketCraftNetIds?.Count ?? 0) ? data.RocketCraftNetIds![i] : 0,
                    CabinWorldId = restoredCabinId,
                    CabinGeneration = i < (data.RocketCabinGenerations?.Count ?? 0)
                        ? Math.Max(0, data.RocketCabinGenerations![i])
                        : (restoredCabinId >= 0 ? 1 : 0),
                    OriginWorldKey = i < (data.RocketOriginWorldKeys?.Count ?? 0) ? (data.RocketOriginWorldKeys![i] ?? string.Empty) : string.Empty,
                    OwnerPlayerKey = i < (data.RocketOwnerPlayerKeys?.Count ?? 0) ? (data.RocketOwnerPlayerKeys![i] ?? string.Empty) : string.Empty,
                    DomainKind = i < (data.RocketDomainKinds?.Count ?? 0) && data.RocketDomainKinds![i] == (int)RocketDomainKind.InFlight
                        ? RocketDomainKind.InFlight
                        : RocketDomainKind.DockedOnWorld,
                    DockedWorldId = i < (data.RocketDockedWorldIds?.Count ?? 0) ? data.RocketDockedWorldIds![i] : -1,
                    IsUnmannedRoboPilot = i < (data.RocketIsUnmanned?.Count ?? 0) && data.RocketIsUnmanned![i],
                    Retired = i < (data.RocketRetired?.Count ?? 0) && data.RocketRetired![i],
                };
                _rocketsByGuid[guid] = rec;
            }

            int on = data.OutpostWorldIds?.Count ?? 0;
            for (int i = 0; i < on; i++)
            {
                int wid = data.OutpostWorldIds![i];
                if (wid < 0)
                    continue;
                var rec = new OutpostRecord
                {
                    WorldId = wid,
                    WorldKey = i < (data.OutpostWorldKeys?.Count ?? 0) && !string.IsNullOrEmpty(data.OutpostWorldKeys![i])
                        ? data.OutpostWorldKeys![i]
                        : WorldKeyFor(wid),
                    Mode = i < (data.OutpostModes?.Count ?? 0) ? (OutpostMode)data.OutpostModes![i] : OutpostMode.PublicFrontier,
                    PrimaryOwnerKey = i < (data.OutpostPrimaryOwners?.Count ?? 0) ? (data.OutpostPrimaryOwners![i] ?? string.Empty) : string.Empty,
                    MemberPlayerKeys = i < (data.OutpostMembersPacked?.Count ?? 0) ? UnpackStrings(data.OutpostMembersPacked![i]) : new List<string>(),
                    PendingInviteKeys = i < (data.OutpostPendingInvitesPacked?.Count ?? 0) ? UnpackStrings(data.OutpostPendingInvitesPacked![i]) : new List<string>(),
                    PauseFlags = i < (data.OutpostPauseFlags?.Count ?? 0) ? (PauseReasons)data.OutpostPauseFlags![i] : PauseReasons.None,
                    ManualPauseActorKey = i < (data.OutpostManualPauseActors?.Count ?? 0) ? (data.OutpostManualPauseActors![i] ?? string.Empty) : string.Empty,
                    ManualPauseLeaseExpiresUtcTicks = i < (data.OutpostManualPauseLeaseExpires?.Count ?? 0) ? data.OutpostManualPauseLeaseExpires![i] : 0L,
                };
                _outpostsByWorld[wid] = rec;
            }
        }

        /// <summary>
        /// Splices <paramref name="live"/> and <paramref name="hist"/> for a Tier 1/2 single-world rollback:
        /// retains all non-target worlds' outposts and rockets from <paramref name="live"/>, and restores ONLY
        /// target-world outposts and rockets belonging to <paramref name="targetWorldIds"/> from <paramref name="hist"/>.
        /// </summary>
        public static UniverseAuthorityModel SpliceForWorlds(
            UniverseAuthorityModel live,
            UniverseAuthorityModel hist,
            IReadOnlyCollection<int> targetWorldIds)
        {
            var targets = new HashSet<int>(targetWorldIds);
            var merged = new UniverseAuthorityModel { SchemaVersion = live.SchemaVersion };

            // 1. Outposts: non-target from live, target from hist.
            foreach (var kv in live._outpostsByWorld)
            {
                if (!targets.Contains(kv.Key))
                    merged._outpostsByWorld[kv.Key] = kv.Value.Clone();
            }
            foreach (var kv in hist._outpostsByWorld)
            {
                if (targets.Contains(kv.Key))
                    merged._outpostsByWorld[kv.Key] = kv.Value.Clone();
            }

            // 2. Rockets: keep non-target rockets from live; replace target rockets from hist.
            bool TouchesTarget(RocketIdentityRecord r) =>
                (r.DockedWorldId >= 0 && targets.Contains(r.DockedWorldId))
                || (r.CabinWorldId >= 0 && targets.Contains(r.CabinWorldId));

            foreach (var kv in live._rocketsByGuid)
            {
                if (!TouchesTarget(kv.Value))
                    merged._rocketsByGuid[kv.Key] = kv.Value.Clone();
            }
            foreach (var kv in hist._rocketsByGuid)
            {
                if (TouchesTarget(kv.Value))
                    merged._rocketsByGuid[kv.Key] = kv.Value.Clone();
            }

            return merged;
        }

        private static string PackStrings(List<string>? items)
        {
            if (items == null || items.Count == 0)
                return string.Empty;
            return string.Join(UniverseAuthoritySaveData.ListSeparator.ToString(), items);
        }

        private static List<string> UnpackStrings(string? packed)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(packed))
                return list;
            string[] parts = packed!.Split(UniverseAuthoritySaveData.ListSeparator);
            for (int i = 0; i < parts.Length; i++)
            {
                if (!string.IsNullOrEmpty(parts[i]) && !list.Contains(parts[i]))
                    list.Add(parts[i]);
            }
            return list;
        }
    }
}

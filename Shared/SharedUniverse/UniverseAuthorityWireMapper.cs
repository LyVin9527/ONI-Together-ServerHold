#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;

namespace Shared.SharedUniverse
{
    /// <summary>
    /// Pure bidirectional mapper between Stage 2A domain models (<see cref="UniverseAuthorityModel"/>,
    /// <see cref="FlightClockModel"/>), Stage 2B UX DTOs (<see cref="CoSignPreviewSummary"/>,
    /// <see cref="CoSignStatusUpdate"/>, <see cref="OutpostStatusSummary"/>), and Stage 2B Protocol 41
    /// wire payloads (<see cref="UniverseAuthoritySnapshotData"/>, <see cref="RocketIdentityDeltaData"/>,
    /// <see cref="OutpostMembershipData"/>, <see cref="FlightClockSnapshotData"/>,
    /// <see cref="RollbackPreviewData"/>, <see cref="RollbackCoSignData"/>, <see cref="RollbackStatusData"/>).
    /// </summary>
    public static class UniverseAuthorityWireMapper
    {
        public static WireOutpostMode ToWireMode(OutpostMode mode) => mode switch
        {
            OutpostMode.ExclusiveOutpost => WireOutpostMode.ExclusiveOutpost,
            OutpostMode.CoOpOutpost => WireOutpostMode.CoOpOutpost,
            _ => WireOutpostMode.PublicFrontier,
        };

        public static OutpostMode FromWireMode(WireOutpostMode mode) => mode switch
        {
            WireOutpostMode.ExclusiveOutpost => OutpostMode.ExclusiveOutpost,
            WireOutpostMode.CoOpOutpost => OutpostMode.CoOpOutpost,
            _ => OutpostMode.PublicFrontier,
        };

        public static OutpostUxMode ToUxMode(OutpostMode mode) => mode switch
        {
            OutpostMode.ExclusiveOutpost => OutpostUxMode.ExclusiveOutpost,
            OutpostMode.CoOpOutpost => OutpostUxMode.CoOpOutpost,
            _ => OutpostUxMode.PublicFrontier,
        };

        public static OutpostMode FromUxMode(OutpostUxMode mode) => mode switch
        {
            OutpostUxMode.ExclusiveOutpost => OutpostMode.ExclusiveOutpost,
            OutpostUxMode.CoOpOutpost => OutpostMode.CoOpOutpost,
            _ => OutpostMode.PublicFrontier,
        };

        public static WirePauseReasons ToWirePauseReasons(PauseReasons reasons)
        {
            WirePauseReasons wire = WirePauseReasons.None;
            if ((reasons & PauseReasons.Manual) != 0) wire |= WirePauseReasons.Manual;
            if ((reasons & PauseReasons.AllMembersOffline) != 0) wire |= WirePauseReasons.AllMembersOffline;
            if ((reasons & PauseReasons.HostLock) != 0) wire |= WirePauseReasons.HostLock;
            if ((reasons & PauseReasons.SwapLock) != 0) wire |= WirePauseReasons.SwapLock;
            return wire;
        }

        public static PauseReasons FromWirePauseReasons(WirePauseReasons wire)
        {
            PauseReasons reasons = PauseReasons.None;
            if ((wire & WirePauseReasons.Manual) != 0) reasons |= PauseReasons.Manual;
            if ((wire & WirePauseReasons.AllMembersOffline) != 0) reasons |= PauseReasons.AllMembersOffline;
            if ((wire & WirePauseReasons.HostLock) != 0) reasons |= PauseReasons.HostLock;
            if ((wire & WirePauseReasons.SwapLock) != 0) reasons |= PauseReasons.SwapLock;
            return reasons;
        }

        public static WireRocketDomainKind ToWireDomainKind(RocketDomainKind domain, bool retired)
        {
            if (retired)
                return WireRocketDomainKind.Retired;
            return domain == RocketDomainKind.InFlight ? WireRocketDomainKind.InFlight : WireRocketDomainKind.DockedOnWorld;
        }

        public static RocketDomainKind FromWireDomainKind(WireRocketDomainKind domain) =>
            domain == WireRocketDomainKind.InFlight ? RocketDomainKind.InFlight : RocketDomainKind.DockedOnWorld;

        public static WireRocketIdentityEntry ToWireRocket(RocketIdentityRecord rec) => new WireRocketIdentityEntry
        {
            RocketGuid = rec.RocketGuid ?? string.Empty,
            CraftNetId = rec.CraftNetId,
            CabinWorldId = ClampWorldId(rec.CabinWorldId, allowUnset: true),
            CabinGeneration = Math.Max(0, rec.CabinGeneration),
            OriginWorldKey = rec.OriginWorldKey ?? string.Empty,
            OwnerPlayerKey = rec.OwnerPlayerKey ?? string.Empty,
            DomainKind = ToWireDomainKind(rec.DomainKind, rec.Retired),
            DockedWorldId = rec.DomainKind == RocketDomainKind.DockedOnWorld ? ClampWorldId(rec.DockedWorldId, allowUnset: true) : -1,
            IsUnmannedRoboPilot = rec.IsUnmannedRoboPilot,
        };

        public static WireWorldAuthorityEntry ToWireWorld(OutpostRecord rec, bool firstReconnectManual = false) => new WireWorldAuthorityEntry
        {
            WorldId = ClampWorldId(rec.WorldId, allowUnset: false),
            WorldKey = string.IsNullOrEmpty(rec.WorldKey) ? UniverseAuthorityModel.WorldKeyFor(rec.WorldId) : rec.WorldKey,
            Mode = ToWireMode(rec.Mode),
            PrimaryOwnerKey = rec.PrimaryOwnerKey ?? string.Empty,
            MemberPlayerKeys = new List<string>(rec.MemberPlayerKeys),
            PendingInviteKeys = new List<string>(rec.PendingInviteKeys),
            PauseReasons = ToWirePauseReasons(rec.PauseFlags),
            FirstReconnectManualTransition = firstReconnectManual,
            ManualPauseActorKey = rec.ManualPauseActorKey ?? string.Empty,
            ManualPauseLeaseExpiresUtcTicks = rec.ManualPauseLeaseExpiresUtcTicks,
        };

        public static WireFlightClockEntry ToWireFlightClock(FlightClockEntry entry, UniverseAuthorityModel? auth, long serverTick)
        {
            bool unmanned = false;
            if (auth != null && auth.TryGetRocketByGuid(entry.RocketGuid, out var rocket) && rocket != null)
                unmanned = rocket.IsUnmannedRoboPilot;
            return new WireFlightClockEntry
            {
                RocketGuid = entry.RocketGuid ?? string.Empty,
                CabinWorldId = ClampWorldId(entry.CabinWorldId, allowUnset: true),
                ActiveSeconds = Math.Max(0.0, entry.ActiveSeconds),
                PauseReasons = entry.IsPaused ? WirePauseReasons.Manual : WirePauseReasons.None,
                IsUnmannedRoboPilot = unmanned,
                SampleServerTick = serverTick,
            };
        }

        // ---- Snapshot & Delta conversions ----

        public static UniverseAuthoritySnapshotData ToWireSnapshot(
            UniverseAuthorityModel auth,
            FlightClockModel clocks,
            string universeGuid,
            string branchGuid,
            long revision,
            long ledgerAnchorSeq,
            long serverUtcTicks,
            long serverTick = 0,
            IReadOnlyCollection<int>? firstReconnectManualWorlds = null)
        {
            var firstSet = firstReconnectManualWorlds != null ? new HashSet<int>(firstReconnectManualWorlds) : null;
            var snap = new UniverseAuthoritySnapshotData
            {
                SchemaVersion = auth.SchemaVersion,
                UniverseGuid = universeGuid ?? string.Empty,
                BranchGuid = branchGuid ?? "main",
                Revision = revision,
                LedgerAnchorSeq = ledgerAnchorSeq,
                ServerUtcTicks = serverUtcTicks,
            };

            var worldIds = new List<int>(auth.Outposts.Keys);
            worldIds.Sort();
            for (int i = 0; i < worldIds.Count; i++)
            {
                int wid = worldIds[i];
                if (wid < 0 || wid >= UniverseAuthorityWireLimits.MaxWorldIdExclusive)
                    continue;
                snap.Worlds.Add(ToWireWorld(auth.Outposts[wid], firstSet != null && firstSet.Contains(wid)));
            }

            var rocketKeys = new List<string>(auth.Rockets.Keys);
            rocketKeys.Sort(StringComparer.Ordinal);
            for (int i = 0; i < rocketKeys.Count; i++)
            {
                var r = auth.Rockets[rocketKeys[i]];
                if (!r.Retired)
                    snap.Rockets.Add(ToWireRocket(r));
            }

            var clockKeys = new List<string>(clocks.Entries.Keys);
            clockKeys.Sort(StringComparer.Ordinal);
            for (int i = 0; i < clockKeys.Count; i++)
            {
                var c = clocks.Entries[clockKeys[i]];
                if (c.IsInFlight)
                    snap.FlightClocks.Add(ToWireFlightClock(c, auth, serverTick));
            }

            return snap;
        }

        public static void ApplyWireSnapshot(
            UniverseAuthoritySnapshotData data,
            UniverseAuthorityModel auth,
            FlightClockModel clocks,
            out List<int> firstReconnectManualWorlds)
        {
            firstReconnectManualWorlds = new List<int>();
            if (data == null)
                return;

            auth.Clear();
            auth.SchemaVersion = data.SchemaVersion > 0 ? data.SchemaVersion : UniverseAuthorityModel.CurrentSchemaVersion;

            if (data.Worlds != null)
            {
                for (int i = 0; i < data.Worlds.Count; i++)
                {
                    var w = data.Worlds[i];
                    if (w == null || w.WorldId < 0)
                        continue;
                    var rec = auth.GetOrCreateOutpost(w.WorldId, w.WorldKey);
                    rec.Mode = FromWireMode(w.Mode);
                    rec.PrimaryOwnerKey = w.PrimaryOwnerKey ?? string.Empty;
                    rec.MemberPlayerKeys.Clear();
                    if (w.MemberPlayerKeys != null)
                        rec.MemberPlayerKeys.AddRange(w.MemberPlayerKeys);
                    rec.PendingInviteKeys.Clear();
                    if (w.PendingInviteKeys != null)
                        rec.PendingInviteKeys.AddRange(w.PendingInviteKeys);
                    rec.PauseFlags = FromWirePauseReasons(w.PauseReasons);
                    rec.ManualPauseActorKey = w.ManualPauseActorKey ?? string.Empty;
                    rec.ManualPauseLeaseExpiresUtcTicks = w.ManualPauseLeaseExpiresUtcTicks;
                    if (w.FirstReconnectManualTransition)
                        firstReconnectManualWorlds.Add(w.WorldId);
                }
            }

            if (data.Rockets != null)
            {
                for (int i = 0; i < data.Rockets.Count; i++)
                {
                    var r = data.Rockets[i];
                    if (r == null || string.IsNullOrEmpty(r.RocketGuid))
                        continue;
                    bool retired = r.DomainKind == WireRocketDomainKind.Retired;
                    var rec = auth.RegisterOrUpdateRocket(
                        r.RocketGuid,
                        r.CraftNetId,
                        r.CabinWorldId,
                        r.OriginWorldKey,
                        r.OwnerPlayerKey,
                        FromWireDomainKind(r.DomainKind),
                        r.DockedWorldId,
                        r.IsUnmannedRoboPilot);
                    rec.CabinGeneration = Math.Max(0, r.CabinGeneration);
                    rec.Retired = retired;
                }
            }

            clocks.Clear();
            if (data.FlightClocks != null)
            {
                for (int i = 0; i < data.FlightClocks.Count; i++)
                {
                    var c = data.FlightClocks[i];
                    if (c == null || string.IsNullOrEmpty(c.RocketGuid))
                        continue;
                    clocks.OnLaunch(c.RocketGuid, c.CabinWorldId, c.ActiveSeconds);
                    clocks.SetPaused(c.RocketGuid, c.CabinWorldId, c.PauseReasons != WirePauseReasons.None);
                }
            }
        }

        public static RocketIdentityDeltaData ToWireRocketDelta(RocketIdentityRecord rec, WireRocketDeltaOp op, long revision, string reason = "") =>
            new RocketIdentityDeltaData
            {
                Revision = revision,
                Op = op,
                Rocket = ToWireRocket(rec),
                Reason = reason ?? string.Empty,
            };

        public static void ApplyWireRocketDelta(RocketIdentityDeltaData data, UniverseAuthorityModel auth)
        {
            if (data?.Rocket == null || string.IsNullOrEmpty(data.Rocket.RocketGuid))
                return;
            var r = data.Rocket;
            if (data.Op == WireRocketDeltaOp.Remove || r.DomainKind == WireRocketDomainKind.Retired)
            {
                auth.RetireRocket(r.RocketGuid, r.CraftNetId);
                return;
            }
            var rec = auth.RegisterOrUpdateRocket(
                r.RocketGuid,
                r.CraftNetId,
                r.CabinWorldId,
                r.OriginWorldKey,
                r.OwnerPlayerKey,
                FromWireDomainKind(r.DomainKind),
                r.DockedWorldId,
                r.IsUnmannedRoboPilot);
            rec.CabinGeneration = Math.Max(0, r.CabinGeneration);
            if (data.Op == WireRocketDeltaOp.TransferOwnership && !string.IsNullOrEmpty(r.OwnerPlayerKey))
                auth.TransferRocketOwner(r.RocketGuid, r.OwnerPlayerKey);
            if (r.CabinWorldId < 0)
                rec.CabinWorldId = -1;
        }

        public static FlightClockSnapshotData ToWireFlightClockSnapshot(
            FlightClockModel clocks,
            UniverseAuthorityModel? auth,
            long revision,
            long serverTick,
            long serverUtcTicks,
            bool fullSnapshot = true)
        {
            var data = new FlightClockSnapshotData
            {
                Revision = revision,
                SampleServerTick = serverTick,
                ServerUtcTicks = serverUtcTicks,
                FullSnapshot = fullSnapshot,
            };
            var keys = new List<string>(clocks.Entries.Keys);
            keys.Sort(StringComparer.Ordinal);
            for (int i = 0; i < keys.Count; i++)
            {
                var c = clocks.Entries[keys[i]];
                if (c.IsInFlight)
                    data.Clocks.Add(ToWireFlightClock(c, auth, serverTick));
            }
            return data;
        }

        /// <summary>Applies wire FlightClock samples into <paramref name="clocks"/> (strictly Class B only).</summary>
        public static List<int> ApplyWireFlightClockSnapshot(FlightClockSnapshotData data, FlightClockModel clocks)
        {
            var resetCabins = new List<int>();
            if (data == null)
                return resetCabins;
            var seenGuids = new HashSet<string>(StringComparer.Ordinal);
            if (data.Clocks != null)
            {
                for (int i = 0; i < data.Clocks.Count; i++)
                {
                    var c = data.Clocks[i];
                    if (c == null || string.IsNullOrEmpty(c.RocketGuid))
                        continue;
                    seenGuids.Add(c.RocketGuid);
                    bool existed = clocks.TryGetActiveSecondsByGuid(c.RocketGuid, out double prev);
                    var entry = clocks.FindEntry(c.RocketGuid, c.CabinWorldId);
                    bool wasInFlight = entry != null && entry.IsInFlight;
                    if (!wasInFlight)
                    {
                        clocks.OnLaunch(c.RocketGuid, c.CabinWorldId, c.ActiveSeconds);
                        if (c.CabinWorldId >= 0)
                            resetCabins.Add(c.CabinWorldId);
                    }
                    else if (entry != null)
                    {
                        entry.CabinWorldId = c.CabinWorldId;
                        double blended = WorldClockMath.BlendClient(prev, c.ActiveSeconds, entry.IsPaused != (c.PauseReasons != WirePauseReasons.None));
                        if (Math.Abs(blended - prev) > 1.5 && c.CabinWorldId >= 0)
                            resetCabins.Add(c.CabinWorldId);
                        entry.ActiveSeconds = blended;
                    }
                    clocks.SetPaused(c.RocketGuid, c.CabinWorldId, c.PauseReasons != WirePauseReasons.None);
                }
            }
            if (data.FullSnapshot)
            {
                var existing = new List<FlightClockEntry>(clocks.Entries.Values);
                for (int i = 0; i < existing.Count; i++)
                {
                    if (existing[i].IsInFlight && !seenGuids.Contains(existing[i].RocketGuid))
                    {
                        int cabin = existing[i].CabinWorldId;
                        clocks.OnLand(existing[i].RocketGuid, cabin, 0.0);
                        if (cabin >= 0 && !resetCabins.Contains(cabin))
                            resetCabins.Add(cabin);
                    }
                }
            }
            return resetCabins;
        }

        public static OutpostMembershipData ToWireOutpostMembership(
            OutpostRecord rec,
            WireOutpostMembershipOp op,
            long revision,
            string actorKey = "",
            string targetKey = "",
            bool firstReconnectManual = false,
            string reason = "") => new OutpostMembershipData
            {
                Revision = revision,
                Op = op,
                WorldId = ClampWorldId(rec.WorldId, allowUnset: true),
                WorldKey = string.IsNullOrEmpty(rec.WorldKey) ? UniverseAuthorityModel.WorldKeyFor(rec.WorldId) : rec.WorldKey,
                ActorPlayerKey = actorKey ?? string.Empty,
                TargetPlayerKey = targetKey ?? string.Empty,
                Mode = ToWireMode(rec.Mode),
                PrimaryOwnerKey = rec.PrimaryOwnerKey ?? string.Empty,
                MemberPlayerKeys = new List<string>(rec.MemberPlayerKeys),
                PendingInviteKeys = new List<string>(rec.PendingInviteKeys),
                PauseReasons = ToWirePauseReasons(rec.PauseFlags),
                FirstReconnectManualTransition = firstReconnectManual,
                ManualPauseActorKey = rec.ManualPauseActorKey ?? string.Empty,
                ManualPauseLeaseExpiresUtcTicks = rec.ManualPauseLeaseExpiresUtcTicks,
                Reason = reason ?? string.Empty,
            };

        public static void ApplyWireOutpostMembership(OutpostMembershipData data, UniverseAuthorityModel auth)
        {
            if (data == null || data.WorldId < 0)
                return;
            var rec = auth.GetOrCreateOutpost(data.WorldId, data.WorldKey);
            rec.Mode = FromWireMode(data.Mode);
            rec.PrimaryOwnerKey = data.PrimaryOwnerKey ?? string.Empty;
            rec.MemberPlayerKeys.Clear();
            if (data.MemberPlayerKeys != null)
                rec.MemberPlayerKeys.AddRange(data.MemberPlayerKeys);
            rec.PendingInviteKeys.Clear();
            if (data.PendingInviteKeys != null)
                rec.PendingInviteKeys.AddRange(data.PendingInviteKeys);
            rec.PauseFlags = FromWirePauseReasons(data.PauseReasons);
            rec.ManualPauseActorKey = data.ManualPauseActorKey ?? string.Empty;
            rec.ManualPauseLeaseExpiresUtcTicks = data.ManualPauseLeaseExpiresUtcTicks;
        }

        // ---- Rollback Preview & Status UX <-> Wire conversions ----

        public static WireRollbackTier ToWireTier(RollbackUiTier tier) => tier switch
        {
            RollbackUiTier.Tier1Hot => WireRollbackTier.Tier1LocalWorld,
            RollbackUiTier.Tier1Cold => WireRollbackTier.Tier1LocalWorld,
            RollbackUiTier.Tier2RocketCluster => WireRollbackTier.Tier2ClosedRocketCluster,
            RollbackUiTier.Tier3FullUniverse => WireRollbackTier.Tier3FullUniverse,
            RollbackUiTier.Blocked => WireRollbackTier.Blocked,
            _ => WireRollbackTier.None,
        };

        public static RollbackUiTier FromWireTier(WireRollbackTier tier) => tier switch
        {
            WireRollbackTier.Tier1LocalWorld => RollbackUiTier.Tier1Cold,
            WireRollbackTier.Tier2ClosedRocketCluster => RollbackUiTier.Tier2RocketCluster,
            WireRollbackTier.Tier3FullUniverse => RollbackUiTier.Tier3FullUniverse,
            WireRollbackTier.Blocked => RollbackUiTier.Blocked,
            _ => RollbackUiTier.Tier3FullUniverse,
        };

        public static WireRollbackCoSignDecision ToWireCoSignDecision(CoSignVoteDecision decision) =>
            decision == CoSignVoteDecision.Approve ? WireRollbackCoSignDecision.Approve : WireRollbackCoSignDecision.Decline;

        public static CoSignVoteDecision FromWireCoSignDecision(WireRollbackCoSignDecision decision) =>
            decision == WireRollbackCoSignDecision.Approve || decision == WireRollbackCoSignDecision.HostEmergencyOverride
                ? CoSignVoteDecision.Approve
                : CoSignVoteDecision.Decline;

        public static WireRollbackState ToWireState(CoSignSessionPhase phase) => phase switch
        {
            CoSignSessionPhase.AwaitingApprovals => WireRollbackState.AwaitingCoSign,
            CoSignSessionPhase.Approved => WireRollbackState.Approved,
            CoSignSessionPhase.Executing => WireRollbackState.Executing,
            CoSignSessionPhase.Completed => WireRollbackState.Succeeded,
            CoSignSessionPhase.Failed => WireRollbackState.Failed,
            CoSignSessionPhase.Declined => WireRollbackState.Rejected,
            CoSignSessionPhase.Expired => WireRollbackState.Expired,
            CoSignSessionPhase.Cancelled => WireRollbackState.Cancelled,
            CoSignSessionPhase.BlockedByOfflineFloor => WireRollbackState.Rejected,
            _ => WireRollbackState.Idle,
        };

        public static CoSignSessionPhase FromWireState(WireRollbackState state) => state switch
        {
            WireRollbackState.PreviewReady => CoSignSessionPhase.AwaitingApprovals,
            WireRollbackState.AwaitingCoSign => CoSignSessionPhase.AwaitingApprovals,
            WireRollbackState.Approved => CoSignSessionPhase.Approved,
            WireRollbackState.BackingUpPreSl => CoSignSessionPhase.Executing,
            WireRollbackState.Executing => CoSignSessionPhase.Executing,
            WireRollbackState.Succeeded => CoSignSessionPhase.Completed,
            WireRollbackState.Failed => CoSignSessionPhase.Failed,
            WireRollbackState.Rejected => CoSignSessionPhase.Declined,
            WireRollbackState.Expired => CoSignSessionPhase.Expired,
            WireRollbackState.Cancelled => CoSignSessionPhase.Cancelled,
            WireRollbackState.Superseded => CoSignSessionPhase.Cancelled,
            _ => CoSignSessionPhase.Idle,
        };

        public static RollbackPreviewData ToWirePreview(
            CoSignPreviewSummary summary,
            long checkpointUtcTicks,
            long expiresUtcTicks,
            string branchGuid = "main",
            int targetWorldId = -1)
        {
            var data = new RollbackPreviewData
            {
                PlanId = summary.PreviewId ?? string.Empty,
                PlanRevision = summary.PlanRevision,
                BranchGuid = branchGuid ?? "main",
                CheckpointFileName = summary.CheckpointFileName ?? string.Empty,
                CheckpointUtcTicks = checkpointUtcTicks,
                TargetWorldId = ClampWorldId(targetWorldId, allowUnset: true),
                TargetWorldKey = targetWorldId >= 0 ? UniverseAuthorityModel.WorldKeyFor(targetWorldId) : string.Empty,
                RequesterPlayerKey = summary.RequesterKey ?? string.Empty,
                Tier = ToWireTier(summary.Tier),
                ExpiresUtcTicks = expiresUtcTicks,
            };

            // Pack UI metadata stably in BoundarySummaries:
            // [0]=CheckpointLabel, [1]=Reason, [2]=RequesterName, [3]=RequesterIsHost, [4]=AffectedWorldNames, [5]=RemainingSeconds
            data.BoundarySummaries.Add(summary.CheckpointLabel ?? string.Empty);
            data.BoundarySummaries.Add(summary.Reason ?? string.Empty);
            data.BoundarySummaries.Add(summary.RequesterName ?? string.Empty);
            data.BoundarySummaries.Add(summary.RequesterIsHost ? "1" : "0");
            data.BoundarySummaries.Add(summary.AffectedWorldNames != null ? string.Join("、", summary.AffectedWorldNames) : string.Empty);
            double clampedRemaining = double.IsNaN(summary.RemainingSeconds) || double.IsInfinity(summary.RemainingSeconds)
                ? 0.0
                : Math.Max(0.0, summary.RemainingSeconds);
            data.BoundarySummaries.Add(((long)Math.Ceiling(clampedRemaining)).ToString(CultureInfo.InvariantCulture));

            if (summary.Impacts != null)
            {
                for (int i = 0; i < summary.Impacts.Count && i < UniverseAuthorityWireLimits.MaxWorlds; i++)
                {
                    var imp = summary.Impacts[i];
                    string worldsPacked = imp.AffectedWorldNames != null ? string.Join("、", imp.AffectedWorldNames) : string.Empty;
                    data.AffectedWorlds.Add(new WireRollbackAffectedWorld
                    {
                        WorldId = i,
                        WorldKey = (imp.IsOnline ? "1" : "0") + "|" + ((int)imp.Vote).ToString(),
                        WorldDisplayName = (imp.DisplayName ?? string.Empty) + "|" + worldsPacked,
                        OwnerPlayerKey = imp.Key ?? string.Empty,
                        ExpectedActiveSecondsLoss = Math.Max(0.0, imp.LostActiveSeconds),
                    });
                    if (imp.RequiresVote && !string.IsNullOrEmpty(imp.Key))
                        data.RequiredApproverKeys.Add(imp.Key);
                    if (imp.Vote == CoSignVoteState.Approved && !string.IsNullOrEmpty(imp.Key))
                        data.ApprovedPlayerKeys.Add(imp.Key);
                    else if (imp.Vote == CoSignVoteState.Declined && !string.IsNullOrEmpty(imp.Key))
                        data.DeclinedPlayerKeys.Add(imp.Key);
                }
            }

            if (summary.OfflineFloor != null)
            {
                data.EarliestSafeCheckpointFile = summary.OfflineFloor.EarliestSafeCheckpointFileName ?? string.Empty;
                data.BlockedByOfflineFloorForNonHost = summary.OfflineFloor.HasViolation && !summary.HostEmergencyOverride;
                if (summary.OfflineFloor.ProtectedPlayerNames != null)
                {
                    for (int i = 0; i < summary.OfflineFloor.ProtectedPlayerNames.Count; i++)
                    {
                        data.OfflineFloors.Add(new WireRollbackOfflineFloorEntry
                        {
                            PlayerDisplayName = summary.OfflineFloor.ProtectedPlayerNames[i] ?? string.Empty,
                            FloorCheckpointFile = summary.OfflineFloor.EarliestSafeCheckpointLabel ?? summary.OfflineFloor.EarliestSafeCheckpointFileName ?? string.Empty,
                            WouldLoseProgress = summary.OfflineFloor.HasViolation,
                        });
                    }
                }
            }
            if (summary.HostEmergencyOverride)
                data.HostEmergencyWarnings.Add("HOST_EMERGENCY_OVERRIDE");

            return data;
        }

        public static CoSignPreviewSummary FromWirePreview(RollbackPreviewData data, long nowUtcTicks)
        {
            double remainingSec;
            if (data.BoundarySummaries.Count > 5
                && double.TryParse(data.BoundarySummaries[5], NumberStyles.Float, CultureInfo.InvariantCulture, out double wireRemaining)
                && !double.IsNaN(wireRemaining)
                && !double.IsInfinity(wireRemaining)
                && wireRemaining >= 0.0)
            {
                remainingSec = wireRemaining;
            }
            else
            {
                remainingSec = data.ExpiresUtcTicks > nowUtcTicks
                    ? (data.ExpiresUtcTicks - nowUtcTicks) / (double)TimeSpan.TicksPerSecond
                    : 0.0;
            }

            string cpLabel = data.BoundarySummaries.Count > 0 ? data.BoundarySummaries[0] : data.CheckpointFileName;
            string reason = data.BoundarySummaries.Count > 1 ? data.BoundarySummaries[1] : string.Empty;
            string reqName = data.BoundarySummaries.Count > 2 ? data.BoundarySummaries[2] : data.RequesterPlayerKey;
            bool reqIsHost = data.BoundarySummaries.Count > 3 && data.BoundarySummaries[3] == "1";
            var affectedNames = new List<string>();
            if (data.BoundarySummaries.Count > 4 && !string.IsNullOrEmpty(data.BoundarySummaries[4]))
            {
                foreach (string w in data.BoundarySummaries[4].Split('、'))
                    if (!string.IsNullOrEmpty(w))
                        affectedNames.Add(w);
            }

            var reqSet = new HashSet<string>(data.RequiredApproverKeys, StringComparer.Ordinal);
            var appSet = new HashSet<string>(data.ApprovedPlayerKeys, StringComparer.Ordinal);
            var decSet = new HashSet<string>(data.DeclinedPlayerKeys, StringComparer.Ordinal);
            bool hostOverride = data.HostEmergencyWarnings != null && data.HostEmergencyWarnings.Count > 0;

            var summary = new CoSignPreviewSummary
            {
                PreviewId = data.PlanId ?? string.Empty,
                PlanRevision = data.PlanRevision,
                Tier = FromWireTier(data.Tier),
                Phase = CoSignSessionPhase.AwaitingApprovals,
                CheckpointFileName = data.CheckpointFileName ?? string.Empty,
                CheckpointLabel = cpLabel ?? string.Empty,
                RequesterKey = data.RequesterPlayerKey ?? string.Empty,
                RequesterName = reqName ?? string.Empty,
                RequesterIsHost = reqIsHost,
                Reason = reason ?? string.Empty,
                AffectedWorldNames = affectedNames,
                HostEmergencyOverride = hostOverride,
                RemainingSeconds = remainingSec,
            };

            for (int i = 0; i < data.AffectedWorlds.Count; i++)
            {
                var aw = data.AffectedWorlds[i];
                bool isOnline = true;
                CoSignVoteState vote = CoSignVoteState.NotRequired;
                if (!string.IsNullOrEmpty(aw.WorldKey))
                {
                    string[] meta = aw.WorldKey.Split('|');
                    if (meta.Length >= 1) isOnline = meta[0] == "1";
                    if (meta.Length >= 2 && int.TryParse(meta[1], out int vInt)) vote = (CoSignVoteState)vInt;
                }
                string displayName = aw.WorldDisplayName ?? string.Empty;
                var wNames = new List<string>();
                int sep = displayName.IndexOf('|');
                if (sep >= 0)
                {
                    string tail = displayName.Substring(sep + 1);
                    displayName = displayName.Substring(0, sep);
                    if (!string.IsNullOrEmpty(tail))
                    {
                        foreach (string wn in tail.Split('、'))
                            if (!string.IsNullOrEmpty(wn))
                                wNames.Add(wn);
                    }
                }
                string ownerKey = aw.OwnerPlayerKey ?? string.Empty;
                if (appSet.Contains(ownerKey)) vote = CoSignVoteState.Approved;
                else if (decSet.Contains(ownerKey)) vote = CoSignVoteState.Declined;

                summary.Impacts.Add(new CoSignUxPlayerImpact
                {
                    Key = ownerKey,
                    DisplayName = displayName,
                    IsOnline = isOnline,
                    LostActiveSeconds = aw.ExpectedActiveSecondsLoss,
                    AffectedWorldNames = wNames,
                    RequiresVote = reqSet.Contains(ownerKey),
                    Vote = vote,
                });
            }

            if (data.OfflineFloors.Count > 0 || !string.IsNullOrEmpty(data.EarliestSafeCheckpointFile) || data.BlockedByOfflineFloorForNonHost)
            {
                var floor = new CoSignOfflineFloorDetail
                {
                    HasViolation = data.BlockedByOfflineFloorForNonHost || hostOverride,
                    EarliestSafeCheckpointFileName = data.EarliestSafeCheckpointFile ?? string.Empty,
                    EarliestSafeCheckpointLabel = data.OfflineFloors.Count > 0
                        ? (data.OfflineFloors[0].FloorCheckpointFile ?? string.Empty)
                        : (data.EarliestSafeCheckpointFile ?? string.Empty),
                };
                for (int i = 0; i < data.OfflineFloors.Count; i++)
                {
                    if (data.OfflineFloors[i].WouldLoseProgress)
                        floor.HasViolation = true;
                    if (!string.IsNullOrEmpty(data.OfflineFloors[i].PlayerDisplayName))
                        floor.ProtectedPlayerNames.Add(data.OfflineFloors[i].PlayerDisplayName);
                }
                summary.OfflineFloor = floor;
            }

            return summary;
        }

        public static RollbackStatusData ToWireStatus(
            CoSignStatusUpdate update,
            string checkpointFileName,
            bool isHostEmergencyOverride,
            long updatedUtcTicks) => new RollbackStatusData
            {
                PlanId = update.PreviewId ?? string.Empty,
                Revision = update.PlanRevision,
                Tier = WireRollbackTier.Tier3FullUniverse,
                State = ToWireState(update.Phase),
                CheckpointFileName = checkpointFileName ?? string.Empty,
                TargetWorldId = -1,
                ApprovedCount = Math.Max(0, update.ApprovedCount),
                RequiredCount = Math.Max(0, update.RequiredCount),
                IsHostEmergencyOverride = isHostEmergencyOverride,
                Reason = update.Message ?? string.Empty,
                UpdatedUtcTicks = updatedUtcTicks,
            };

        public static CoSignStatusUpdate FromWireStatus(RollbackStatusData data, string? checkpointLabel = null) => new CoSignStatusUpdate
        {
            PreviewId = data.PlanId ?? string.Empty,
            PlanRevision = data.Revision,
            Phase = FromWireState(data.State),
            CheckpointLabel = !string.IsNullOrEmpty(checkpointLabel) ? checkpointLabel! : (data.CheckpointFileName ?? string.Empty),
            Message = data.Reason ?? string.Empty,
            ApprovedCount = data.ApprovedCount,
            RequiredCount = data.RequiredCount,
        };

        private static int ClampWorldId(int id, bool allowUnset)
        {
            if (id < 0)
                return allowUnset ? -1 : 0;
            return id >= UniverseAuthorityWireLimits.MaxWorldIdExclusive ? (allowUnset ? -1 : 0) : id;
        }
    }
}

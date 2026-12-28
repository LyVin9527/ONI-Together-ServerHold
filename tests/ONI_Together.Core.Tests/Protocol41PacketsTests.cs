using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Shared.SharedUniverse;
using static Shared.SharedUniverse.UniverseAuthorityWireLimits;

internal static class Protocol41PacketsTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("P41: authority snapshot preserves worlds, rockets and clocks together", AuthoritySnapshot),
        ("P41: all rocket deltas cover crewed and unmanned craft", RocketDeltas),
        ("P41: membership preserves lease, invites and reconnect transition", OutpostMembership),
        ("P41: full and incremental clocks preserve active seconds", FlightClocks),
        ("P41: rollback tiers carry offline floors and emergency warnings", RollbackPreviews),
        ("P41: co-sign decisions keep explicit host override", RollbackDecisions),
        ("P41: status carries progress and terminal states", RollbackStatuses),
        ("P41: UTF-8 fields clip only at code point boundaries", Utf8Boundaries),
        ("P41: empty and over-cap collections preserve framing", CollectionLimits),
        ("P41: invalid collection counts fail before reading elements", InvalidCounts),
        ("P41: bad string lengths and truncated fields are rejected", InvalidStrings),
        ("P41: every payload and entry rejects unsupported versions", InvalidVersions),
        ("P41: unknown enum values and pause bits are rejected", InvalidEnums),
        ("P41: world IDs respect bounds and operation-specific sentinels", WorldIds),
        ("P41: negative schema, generation and counts are rejected", NegativeScalars),
        ("P41: elapsed seconds and expected loss must be finite and nonnegative", InvalidSeconds),
    };

    private static readonly long Now = new System.DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc).Ticks;
    private static readonly long LeaseEnd = Now + 5 * TimeSpan.TicksPerMinute;

    private static WireRocketIdentityEntry Rocket(bool unmanned) => new WireRocketIdentityEntry
    {
        RocketGuid = unmanned ? "probe" : "lander",
        CraftNetId = unmanned ? 90 : 91,
        CabinWorldId = unmanned ? -1 : 255,
        CabinGeneration = unmanned ? 0 : 3,
        OriginWorldKey = "home",
        OwnerPlayerKey = "alice",
        OwnershipRevision = 5_000_000_001L,
        DomainKind = WireRocketDomainKind.InFlight,
        IsUnmannedRoboPilot = unmanned,
        CreatedEventSeq = 77
    };

    private static WireFlightClockEntry Clock(bool unmanned) => new WireFlightClockEntry
    {
        RocketGuid = unmanned ? "probe" : "lander",
        CabinWorldId = unmanned ? -1 : 255,
        DomainRevision = 16,
        ActiveSeconds = unmanned ? 0.125 : 4321.123456789,
        PauseReasons = unmanned ? WirePauseReasons.AllMembersOffline : WirePauseReasons.HostLock | WirePauseReasons.Loading,
        IsUnmannedRoboPilot = unmanned,
        ExpeditionMemberKeys = unmanned ? new List<string>() : new List<string> { "alice", "bob" },
        SampleServerTick = 8_000_000_123L
    };

    private static void AuthoritySnapshot()
    {
        var snapshot = new UniverseAuthoritySnapshotData
        {
            SchemaVersion = 2, UniverseGuid = "universe", BranchGuid = "branch",
            Revision = 6_000_000_123L, LedgerAnchorSeq = 110, ServerUtcTicks = Now,
            Worlds =
            {
                new WireWorldAuthorityEntry { WorldId = 0, WorldKey = "home", Mode = WireOutpostMode.Home },
                new WireWorldAuthorityEntry { WorldId = 1, WorldKey = "ice", Mode = WireOutpostMode.ExclusiveOutpost },
                new WireWorldAuthorityEntry
                {
                    WorldId = 2, WorldKey = "base", Mode = WireOutpostMode.CoOpOutpost,
                    PrimaryOwnerKey = "alice", MemberPlayerKeys = { "alice", "bob" }, PendingInviteKeys = { "cam" },
                    MembershipRevision = 47, Epoch = 3, PauseReasons = WirePauseReasons.Manual,
                    FirstReconnectManualTransition = true, ManualPauseActorKey = "bob",
                    ManualPauseLeaseExpiresUtcTicks = LeaseEnd
                }
            },
            Rockets = { Rocket(false), Rocket(true) },
            FlightClocks = { Clock(false), Clock(true) }
        };

        var copy = RoundTrip(snapshot.Write, UniverseAuthoritySnapshotData.Read);
        AssertEqual(2, copy.SchemaVersion);
        AssertEqual("universe", copy.UniverseGuid);
        AssertEqual("branch", copy.BranchGuid);
        AssertEqual(snapshot.Revision, copy.Revision);
        AssertEqual(110L, copy.LedgerAnchorSeq);
        AssertEqual(Now, copy.ServerUtcTicks);
        AssertEqual(3, copy.Worlds.Count);
        AssertEqual(WireOutpostMode.Home, copy.Worlds[0].Mode);
        AssertEqual(WireOutpostMode.ExclusiveOutpost, copy.Worlds[1].Mode);
        var world = copy.Worlds[2];
        AssertEqual(2, world.WorldId);
        AssertEqual("base", world.WorldKey);
        AssertEqual(WireOutpostMode.CoOpOutpost, world.Mode);
        AssertEqual("alice", world.PrimaryOwnerKey);
        AssertItems(world.MemberPlayerKeys, "alice", "bob");
        AssertItems(world.PendingInviteKeys, "cam");
        AssertEqual(47L, world.MembershipRevision);
        AssertEqual(3, world.Epoch);
        AssertEqual(WirePauseReasons.Manual, world.PauseReasons);
        AssertTrue(world.FirstReconnectManualTransition);
        AssertEqual("bob", world.ManualPauseActorKey);
        AssertEqual(LeaseEnd, world.ManualPauseLeaseExpiresUtcTicks);
        AssertEqual(2, copy.Rockets.Count);
        AssertEqual(2, copy.FlightClocks.Count);
        for (int i = 0; i < 2; i++)
        {
            AssertEqual(i == 1, copy.Rockets[i].IsUnmannedRoboPilot);
            AssertEqual(copy.Rockets[i].RocketGuid, copy.FlightClocks[i].RocketGuid);
            AssertEqual(copy.Rockets[i].CabinWorldId, copy.FlightClocks[i].CabinWorldId);
            AssertEqual(snapshot.FlightClocks[i].ActiveSeconds, copy.FlightClocks[i].ActiveSeconds);
        }
    }

    private static void RocketDeltas()
    {
        foreach (WireRocketDeltaOp op in Enum.GetValues(typeof(WireRocketDeltaOp)))
        foreach (bool unmanned in new[] { false, true })
        {
            var rocket = Rocket(unmanned);
            if (op == WireRocketDeltaOp.Remove)
            {
                rocket.DomainKind = WireRocketDomainKind.Retired;
                rocket.RetiredEventSeq = 108;
            }
            else if (op == WireRocketDeltaOp.DomainChanged)
            {
                rocket.DomainKind = WireRocketDomainKind.DockedOnWorld;
                rocket.DockedWorldId = 5;
            }
            else if (op == WireRocketDeltaOp.TransferOwnership)
            {
                rocket.OwnerPlayerKey = "bob";
                rocket.OwnershipRevision++;
            }
            var delta = new RocketIdentityDeltaData { Revision = 58, Op = op, Rocket = rocket, Reason = "update" };
            var copy = RoundTrip(delta.Write, RocketIdentityDeltaData.Read);
            AssertEqual(58L, copy.Revision);
            AssertEqual(op, copy.Op);
            AssertEqual("update", copy.Reason);
            AssertEqual(rocket.RocketGuid, copy.Rocket.RocketGuid);
            AssertEqual(rocket.CraftNetId, copy.Rocket.CraftNetId);
            AssertEqual(rocket.CabinWorldId, copy.Rocket.CabinWorldId);
            AssertEqual(rocket.CabinGeneration, copy.Rocket.CabinGeneration);
            AssertEqual("home", copy.Rocket.OriginWorldKey);
            AssertEqual(rocket.OwnerPlayerKey, copy.Rocket.OwnerPlayerKey);
            AssertEqual(rocket.OwnershipRevision, copy.Rocket.OwnershipRevision);
            AssertEqual(rocket.DomainKind, copy.Rocket.DomainKind);
            AssertEqual(rocket.DockedWorldId, copy.Rocket.DockedWorldId);
            AssertEqual(unmanned, copy.Rocket.IsUnmannedRoboPilot);
            AssertEqual(77L, copy.Rocket.CreatedEventSeq);
            AssertEqual(rocket.RetiredEventSeq, copy.Rocket.RetiredEventSeq);
        }
    }

    private static void OutpostMembership()
    {
        var data = new OutpostMembershipData
        {
            Revision = 123, WorldId = 255, WorldKey = "base",
            ActorPlayerKey = "bob", TargetPlayerKey = "cam", Mode = WireOutpostMode.CoOpOutpost,
            PrimaryOwnerKey = "alice", MemberPlayerKeys = { "alice", "bob" }, PendingInviteKeys = { "cam" },
            PauseReasons = WirePauseReasons.Manual | WirePauseReasons.AllMembersOffline,
            FirstReconnectManualTransition = true, ManualPauseActorKey = "bob",
            ManualPauseLeaseExpiresUtcTicks = LeaseEnd, Reason = "lease"
        };
        foreach (WireOutpostMembershipOp op in Enum.GetValues(typeof(WireOutpostMembershipOp)))
        {
            data.Op = op;
            var copy = RoundTrip(data.Write, OutpostMembershipData.Read);
            AssertEqual(123L, copy.Revision);
            AssertEqual(op, copy.Op);
            AssertEqual(255, copy.WorldId);
            AssertEqual("base", copy.WorldKey);
            AssertEqual("bob", copy.ActorPlayerKey);
            AssertEqual("cam", copy.TargetPlayerKey);
            AssertEqual(WireOutpostMode.CoOpOutpost, copy.Mode);
            AssertEqual("alice", copy.PrimaryOwnerKey);
            AssertItems(copy.MemberPlayerKeys, "alice", "bob");
            AssertItems(copy.PendingInviteKeys, "cam");
            AssertEqual(data.PauseReasons, copy.PauseReasons);
            AssertTrue(copy.FirstReconnectManualTransition);
            AssertEqual("bob", copy.ManualPauseActorKey);
            AssertEqual(5 * TimeSpan.TicksPerMinute, copy.ManualPauseLeaseExpiresUtcTicks - Now);
            AssertEqual("lease", copy.Reason);
        }
    }

    private static void FlightClocks()
    {
        foreach (bool full in new[] { true, false })
        {
            var data = new FlightClockSnapshotData
            {
                Revision = 92, SampleServerTick = 8_000_000_124L, ServerUtcTicks = Now,
                FullSnapshot = full, Clocks = { Clock(false), Clock(true) }
            };
            var copy = RoundTrip(data.Write, FlightClockSnapshotData.Read);
            AssertEqual(92L, copy.Revision);
            AssertEqual(data.SampleServerTick, copy.SampleServerTick);
            AssertEqual(Now, copy.ServerUtcTicks);
            AssertEqual(full, copy.FullSnapshot);
            AssertEqual(2, copy.Clocks.Count);
            for (int i = 0; i < 2; i++)
            {
                var clock = copy.Clocks[i];
                AssertEqual(data.Clocks[i].RocketGuid, clock.RocketGuid);
                AssertEqual(i == 1 ? -1 : 255, clock.CabinWorldId);
                AssertEqual(16L, clock.DomainRevision);
                AssertEqual(data.Clocks[i].ActiveSeconds, clock.ActiveSeconds);
                AssertEqual(data.Clocks[i].PauseReasons, clock.PauseReasons);
                AssertEqual(i == 1, clock.IsUnmannedRoboPilot);
                AssertEqual(8_000_000_123L, clock.SampleServerTick);
            }
            AssertItems(copy.Clocks[0].ExpeditionMemberKeys, "alice", "bob");
            AssertItems(copy.Clocks[1].ExpeditionMemberKeys);
        }
    }

    private static void RollbackPreviews()
    {
        foreach (var tier in new[] { WireRollbackTier.Tier1LocalWorld, WireRollbackTier.Tier2ClosedRocketCluster,
                                     WireRollbackTier.Tier3FullUniverse, WireRollbackTier.Blocked })
        {
            bool global = tier == WireRollbackTier.Tier3FullUniverse;
            bool blocked = tier == WireRollbackTier.Blocked;
            var preview = new RollbackPreviewData
            {
                PlanId = "plan", PlanRevision = 7, BranchGuid = "branch", CheckpointFileName = "old.sav",
                CheckpointUtcTicks = Now - TimeSpan.TicksPerHour, TargetWorldId = global ? -1 : 2,
                TargetWorldKey = global ? string.Empty : "base", RequesterPlayerKey = "alice", Tier = tier,
                AffectedWorlds =
                {
                    new WireRollbackAffectedWorld
                    {
                        WorldId = 2, WorldKey = "base", WorldDisplayName = "Station", OwnerPlayerKey = "bob",
                        ExpectedActiveSecondsLoss = 123.123456789, AffectedDuplicantCount = 2,
                        AffectedRocketCount = 1, CrossesTopologyBoundary = true
                    }
                },
                AffectedRocketGuids = { "lander" }, AffectedDuplicantNames = { "Ada", "Max" },
                RequiredApproverKeys = { "alice", "bob" }, ApprovedPlayerKeys = { "alice" },
                DeclinedPlayerKeys = { "bob" }, Blockers = { "declined" }, BoundarySummaries = { "launch" },
                OfflineFloors =
                {
                    new WireRollbackOfflineFloorEntry
                    {
                        PlayerKey = "cam", PlayerDisplayName = "Cam", FloorUtcTicks = Now - 10,
                        FloorCheckpointFile = "floor.sav", WouldLoseProgress = blocked
                    }
                },
                EarliestSafeCheckpointFile = "safe.sav", EarliestSafeCheckpointUtcTicks = Now - 5,
                BlockedByOfflineFloorForNonHost = blocked, HostEmergencyWarnings = { "lost progress" },
                ExpiresUtcTicks = Now + TimeSpan.TicksPerMinute
            };
            var copy = RoundTrip(preview.Write, RollbackPreviewData.Read);
            AssertEqual("plan", copy.PlanId);
            AssertEqual(7, copy.PlanRevision);
            AssertEqual("branch", copy.BranchGuid);
            AssertEqual("old.sav", copy.CheckpointFileName);
            AssertEqual(preview.CheckpointUtcTicks, copy.CheckpointUtcTicks);
            AssertEqual(preview.TargetWorldId, copy.TargetWorldId);
            AssertEqual(preview.TargetWorldKey, copy.TargetWorldKey);
            AssertEqual("alice", copy.RequesterPlayerKey);
            AssertEqual(tier, copy.Tier);
            AssertEqual(1, copy.AffectedWorlds.Count);
            var world = copy.AffectedWorlds[0];
            AssertEqual(2, world.WorldId);
            AssertEqual("base", world.WorldKey);
            AssertEqual("Station", world.WorldDisplayName);
            AssertEqual("bob", world.OwnerPlayerKey);
            AssertEqual(123.123456789, world.ExpectedActiveSecondsLoss);
            AssertEqual(2, world.AffectedDuplicantCount);
            AssertEqual(1, world.AffectedRocketCount);
            AssertTrue(world.CrossesTopologyBoundary);
            AssertItems(copy.AffectedRocketGuids, "lander");
            AssertItems(copy.AffectedDuplicantNames, "Ada", "Max");
            AssertItems(copy.RequiredApproverKeys, "alice", "bob");
            AssertItems(copy.ApprovedPlayerKeys, "alice");
            AssertItems(copy.DeclinedPlayerKeys, "bob");
            AssertItems(copy.Blockers, "declined");
            AssertItems(copy.BoundarySummaries, "launch");
            AssertEqual(1, copy.OfflineFloors.Count);
            var floor = copy.OfflineFloors[0];
            AssertEqual("cam", floor.PlayerKey);
            AssertEqual("Cam", floor.PlayerDisplayName);
            AssertEqual(Now - 10, floor.FloorUtcTicks);
            AssertEqual("floor.sav", floor.FloorCheckpointFile);
            AssertEqual(blocked, floor.WouldLoseProgress);
            AssertEqual("safe.sav", copy.EarliestSafeCheckpointFile);
            AssertEqual(Now - 5, copy.EarliestSafeCheckpointUtcTicks);
            AssertEqual(blocked, copy.BlockedByOfflineFloorForNonHost);
            AssertItems(copy.HostEmergencyWarnings, "lost progress");
            AssertEqual(preview.ExpiresUtcTicks, copy.ExpiresUtcTicks);
        }
    }

    private static void RollbackDecisions()
    {
        foreach (WireRollbackCoSignDecision decision in Enum.GetValues(typeof(WireRollbackCoSignDecision)))
        {
            var data = new RollbackCoSignData
            {
                PlanId = "vote", PlanRevision = 11, ActorPlayerKey = "alice", Decision = decision,
                IsHostEmergencyOverride = decision == WireRollbackCoSignDecision.HostEmergencyOverride,
                Reason = "decision"
            };
            var copy = RoundTrip(data.Write, RollbackCoSignData.Read);
            AssertEqual("vote", copy.PlanId);
            AssertEqual(11, copy.PlanRevision);
            AssertEqual("alice", copy.ActorPlayerKey);
            AssertEqual(decision, copy.Decision);
            AssertEqual(data.IsHostEmergencyOverride, copy.IsHostEmergencyOverride);
            AssertEqual("decision", copy.Reason);
        }
    }

    private static void RollbackStatuses()
    {
        foreach (WireRollbackState state in Enum.GetValues(typeof(WireRollbackState)))
        {
            var data = new RollbackStatusData
            {
                PlanId = "vote", Revision = 12, Tier = WireRollbackTier.Tier2ClosedRocketCluster, State = state,
                CheckpointFileName = "base.sav", TargetWorldId = 8, ApprovedCount = 1, RequiredCount = 3,
                IsHostEmergencyOverride = true, Reason = "override", UpdatedUtcTicks = Now
            };
            var copy = RoundTrip(data.Write, RollbackStatusData.Read);
            AssertEqual("vote", copy.PlanId);
            AssertEqual(12, copy.Revision);
            AssertEqual(data.Tier, copy.Tier);
            AssertEqual(state, copy.State);
            AssertEqual("base.sav", copy.CheckpointFileName);
            AssertEqual(8, copy.TargetWorldId);
            AssertEqual(1, copy.ApprovedCount);
            AssertEqual(3, copy.RequiredCount);
            AssertTrue(copy.IsHostEmergencyOverride);
            AssertEqual("override", copy.Reason);
            AssertEqual(Now, copy.UpdatedUtcTicks);
        }
    }

    private static void Utf8Boundaries()
    {
        const string rocket = "\U0001F680";
        const string chinese = "\u706b\u7bad\u57fa\u5730";
        string key = new string('k', MaxKeyBytes - 1);
        string name = new string('n', MaxNameBytes - 3);
        string message = new string('m', MaxMessageBytes - 2);
        string exactName = new string('x', MaxNameBytes - 4) + rocket;
        var preview = new RollbackPreviewData
        {
            PlanId = key + rocket, CheckpointFileName = name + rocket + ".sav",
            AffectedDuplicantNames = { chinese + rocket, exactName },
            Blockers = { message + chinese }, HostEmergencyWarnings = { rocket + chinese },
            EarliestSafeCheckpointFile = null!
        };
        var copy = RoundTrip(preview.Write, RollbackPreviewData.Read);
        AssertItems(copy.AffectedDuplicantNames, chinese + rocket, exactName);
        AssertItems(copy.HostEmergencyWarnings, rocket + chinese);
        AssertEqual(string.Empty, copy.EarliestSafeCheckpointFile);
        AssertClipped(key, copy.PlanId, MaxKeyBytes);
        AssertClipped(name, copy.CheckpointFileName, MaxNameBytes);
        AssertClipped(message, copy.Blockers[0], MaxMessageBytes);
    }

    private static void AssertClipped(string expected, string actual, int cap)
    {
        AssertFalse(actual.Contains('\uFFFD'));
        AssertTrue(Encoding.UTF8.GetByteCount(actual) <= cap);
        AssertEqual(expected, actual);
    }

    private static List<T> OverCap<T>(int cap, T item)
    {
        var list = new List<T>();
        for (int i = 0; i < cap + 10; i++)
            list.Add(item);
        return list;
    }

    private static void CollectionLimits()
    {
        var empty = RoundTrip(new UniverseAuthoritySnapshotData().Write, UniverseAuthoritySnapshotData.Read);
        AssertEqual(0, empty.Worlds.Count);
        AssertEqual(0, empty.Rockets.Count);
        AssertEqual(0, empty.FlightClocks.Count);
        var defaultDelta = RoundTrip(new RocketIdentityDeltaData { Rocket = null! }.Write, RocketIdentityDeltaData.Read);
        AssertEqual(string.Empty, defaultDelta.Rocket.RocketGuid);
        AssertEqual(-1, defaultDelta.Rocket.CabinWorldId);
        var defaultOutpost = RoundTrip(new OutpostMembershipData().Write, OutpostMembershipData.Read);
        AssertEqual(-1, defaultOutpost.WorldId);
        AssertEqual(0, defaultOutpost.MemberPlayerKeys.Count);
        var preview = RoundTrip(new RollbackPreviewData().Write, RollbackPreviewData.Read);
        AssertEqual(0, preview.OfflineFloors.Count);
        AssertItems(preview.RequiredApproverKeys);
        AssertItems(preview.HostEmergencyWarnings);

        var snapshot = new UniverseAuthoritySnapshotData
        {
            Worlds = OverCap(MaxWorlds, new WireWorldAuthorityEntry { WorldId = 0 }),
            Rockets = OverCap(MaxRockets, Rocket(true)),
            FlightClocks = OverCap(MaxFlightClocks, Clock(true))
        };
        snapshot.Worlds[0] = new WireWorldAuthorityEntry
        {
            WorldId = 1, MemberPlayerKeys = OverCap(MaxMembersPerOutpost, "member"),
            PendingInviteKeys = OverCap(MaxPendingInvitesPerOutpost, "invite")
        };
        snapshot.FlightClocks[0] = new WireFlightClockEntry
        {
            ExpeditionMemberKeys = OverCap(MaxExpeditionMembers, "crew")
        };
        var copy = RoundTrip(snapshot.Write, UniverseAuthoritySnapshotData.Read);
        AssertEqual(MaxWorlds, copy.Worlds.Count);
        AssertEqual(MaxRockets, copy.Rockets.Count);
        AssertEqual(MaxFlightClocks, copy.FlightClocks.Count);
        AssertEqual(MaxMembersPerOutpost, copy.Worlds[0].MemberPlayerKeys.Count);
        AssertEqual(MaxPendingInvitesPerOutpost, copy.Worlds[0].PendingInviteKeys.Count);
        AssertEqual(MaxExpeditionMembers, copy.FlightClocks[0].ExpeditionMemberKeys.Count);

        preview.AffectedWorlds = OverCap(MaxWorlds, new WireRollbackAffectedWorld { WorldId = 0 });
        preview.AffectedRocketGuids = OverCap(MaxRockets, "rocket");
        preview.AffectedDuplicantNames = OverCap(MaxSummaryItems, "name");
        preview.RequiredApproverKeys = OverCap(MaxApprovers, "required");
        preview.ApprovedPlayerKeys = OverCap(MaxApprovers, "yes");
        preview.DeclinedPlayerKeys = OverCap(MaxApprovers, "no");
        preview.Blockers = OverCap(MaxBlockers, "block");
        preview.BoundarySummaries = OverCap(MaxSummaryItems, "boundary");
        preview.OfflineFloors = OverCap(MaxOfflineFloors, new WireRollbackOfflineFloorEntry());
        preview.HostEmergencyWarnings = OverCap(MaxHostWarnings, "warning");
        var clipped = RoundTrip(preview.Write, RollbackPreviewData.Read);
        AssertEqual(MaxWorlds, clipped.AffectedWorlds.Count);
        AssertEqual(MaxRockets, clipped.AffectedRocketGuids.Count);
        AssertEqual(MaxSummaryItems, clipped.AffectedDuplicantNames.Count);
        AssertEqual(MaxApprovers, clipped.RequiredApproverKeys.Count);
        AssertEqual(MaxApprovers, clipped.ApprovedPlayerKeys.Count);
        AssertEqual(MaxApprovers, clipped.DeclinedPlayerKeys.Count);
        AssertEqual(MaxBlockers, clipped.Blockers.Count);
        AssertEqual(MaxSummaryItems, clipped.BoundarySummaries.Count);
        AssertEqual(MaxOfflineFloors, clipped.OfflineFloors.Count);
        AssertEqual(MaxHostWarnings, clipped.HostEmergencyWarnings.Count);
    }

    private static void InvalidCounts()
    {
        // No elements follow the count. A decoder that tries to read one would hit EOF instead.
        foreach (int count in new[] { MaxWorlds + 1, -1, int.MaxValue })
        {
            Reject(w =>
            {
                w.Write(UniverseAuthoritySnapshotData.FormatVersion);
                w.Write(1); // SchemaVersion
                w.Write(0); // UniverseGuid length
                w.Write(0); // BranchGuid length
                w.Write(1L); // Revision
                w.Write(2L); // LedgerAnchorSeq
                w.Write(Now);
                w.Write(count);
            }, UniverseAuthoritySnapshotData.Read);
        }

        Reject(w =>
        {
            w.Write(WireWorldAuthorityEntry.FormatVersion);
            w.Write(0); // WorldId
            w.Write(0); // WorldKey length
            w.Write((byte)WireOutpostMode.CoOpOutpost);
            w.Write(0); // PrimaryOwnerKey length
            w.Write(MaxMembersPerOutpost + 1);
        }, WireWorldAuthorityEntry.Read);
    }

    private static void InvalidStrings()
    {
        foreach (int length in new[] { MaxMessageBytes + 1, -1, int.MaxValue })
        {
            Reject(w =>
            {
                w.Write(RollbackCoSignData.FormatVersion);
                w.Write(0); // PlanId length
                w.Write(3); // PlanRevision
                w.Write(0); // ActorPlayerKey length
                w.Write((byte)WireRollbackCoSignDecision.Decline);
                w.Write(false);
                w.Write(length); // Reason length
            }, RollbackCoSignData.Read);
        }

        var data = new RollbackCoSignData { Reason = "short" };
        byte[] bytes = Encode(data.Write);
        using var reader = new BinaryReader(new MemoryStream(bytes, 0, bytes.Length - 1));
        AssertThrows<EndOfStreamException>(() => RollbackCoSignData.Read(reader));
    }

    private static void InvalidVersions()
    {
        Func<BinaryReader, object>[] readers =
        {
            UniverseAuthoritySnapshotData.Read, RocketIdentityDeltaData.Read, OutpostMembershipData.Read,
            FlightClockSnapshotData.Read, RollbackPreviewData.Read, RollbackCoSignData.Read, RollbackStatusData.Read,
            WireWorldAuthorityEntry.Read, WireRocketIdentityEntry.Read, WireFlightClockEntry.Read,
            WireRollbackAffectedWorld.Read, WireRollbackOfflineFloorEntry.Read
        };
        foreach (var read in readers)
        foreach (byte version in new byte[] { 0, 2, 255 })
            Reject(w => w.Write(version), read);
    }

    private static void InvalidEnums()
    {
        Reject(new WireWorldAuthorityEntry { WorldId = 1, Mode = (WireOutpostMode)4 }.Write, WireWorldAuthorityEntry.Read);
        Reject(new WireRocketIdentityEntry { DomainKind = (WireRocketDomainKind)3 }.Write, WireRocketIdentityEntry.Read);
        Reject(new RocketIdentityDeltaData { Op = (WireRocketDeltaOp)5 }.Write, RocketIdentityDeltaData.Read);
        Reject(new OutpostMembershipData { WorldId = 1, Op = (WireOutpostMembershipOp)11 }.Write, OutpostMembershipData.Read);
        Reject(new OutpostMembershipData { WorldId = 1, Mode = (WireOutpostMode)4 }.Write, OutpostMembershipData.Read);
        Reject(new RollbackPreviewData { Tier = (WireRollbackTier)5 }.Write, RollbackPreviewData.Read);
        Reject(new RollbackCoSignData { Decision = (WireRollbackCoSignDecision)5 }.Write, RollbackCoSignData.Read);
        Reject(new RollbackStatusData { Tier = (WireRollbackTier)5 }.Write, RollbackStatusData.Read);
        Reject(new RollbackStatusData { State = (WireRollbackState)12 }.Write, RollbackStatusData.Read);

        var clock = new WireFlightClockEntry { PauseReasons = (WirePauseReasons)0x7f };
        AssertEqual(WirePauseReasons.ValidMask, RoundTrip(clock.Write, WireFlightClockEntry.Read).PauseReasons);
        foreach (var flags in new[] { (WirePauseReasons)0x80, (WirePauseReasons)0xff })
        {
            Reject(new WireFlightClockEntry { PauseReasons = flags }.Write, WireFlightClockEntry.Read);
            Reject(new WireWorldAuthorityEntry { WorldId = 0, PauseReasons = flags }.Write, WireWorldAuthorityEntry.Read);
            Reject(new OutpostMembershipData { WorldId = 0, PauseReasons = flags }.Write, OutpostMembershipData.Read);
        }
    }

    private static void WorldIds()
    {
        foreach (int id in new[] { -2, 256 })
        {
            Reject(new WireWorldAuthorityEntry { WorldId = id }.Write, WireWorldAuthorityEntry.Read);
            Reject(new WireRollbackAffectedWorld { WorldId = id }.Write, WireRollbackAffectedWorld.Read);
            Reject(new WireRocketIdentityEntry { CabinWorldId = id }.Write, WireRocketIdentityEntry.Read);
            Reject(new WireRocketIdentityEntry { DockedWorldId = id }.Write, WireRocketIdentityEntry.Read);
            Reject(new WireFlightClockEntry { CabinWorldId = id }.Write, WireFlightClockEntry.Read);
            Reject(new RollbackPreviewData { TargetWorldId = id }.Write, RollbackPreviewData.Read);
            Reject(new RollbackStatusData { TargetWorldId = id }.Write, RollbackStatusData.Read);
            var query = new OutpostMembershipData { Op = WireOutpostMembershipOp.StatusQuery, WorldId = id };
            Reject(query.Write, OutpostMembershipData.Read);
        }

        Reject(new WireWorldAuthorityEntry { WorldId = -1 }.Write, WireWorldAuthorityEntry.Read);
        Reject(new WireRollbackAffectedWorld { WorldId = -1 }.Write, WireRollbackAffectedWorld.Read);
        foreach (WireOutpostMembershipOp op in Enum.GetValues(typeof(WireOutpostMembershipOp)))
        {
            var data = new OutpostMembershipData { Op = op, WorldId = -1 };
            AssertEqual(-1, RoundTrip(data.Write, OutpostMembershipData.Read).WorldId);
        }
        var global = new RollbackStatusData { Tier = WireRollbackTier.Tier3FullUniverse };
        AssertEqual(-1, RoundTrip(global.Write, RollbackStatusData.Read).TargetWorldId);
    }

    private static void NegativeScalars()
    {
        Reject(new UniverseAuthoritySnapshotData { SchemaVersion = -1 }.Write, UniverseAuthoritySnapshotData.Read);
        Reject(new WireRocketIdentityEntry { CabinGeneration = -1 }.Write, WireRocketIdentityEntry.Read);
        Reject(new WireRollbackAffectedWorld { WorldId = 0, AffectedDuplicantCount = -1 }.Write, WireRollbackAffectedWorld.Read);
        Reject(new WireRollbackAffectedWorld { WorldId = 0, AffectedRocketCount = -1 }.Write, WireRollbackAffectedWorld.Read);
        Reject(new RollbackStatusData { ApprovedCount = -1 }.Write, RollbackStatusData.Read);
        Reject(new RollbackStatusData { RequiredCount = -1 }.Write, RollbackStatusData.Read);
    }

    private static void InvalidSeconds()
    {
        foreach (double seconds in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, -0.001 })
        {
            Reject(new WireFlightClockEntry { ActiveSeconds = seconds }.Write, WireFlightClockEntry.Read);
            var world = new WireRollbackAffectedWorld { WorldId = 1, ExpectedActiveSecondsLoss = seconds };
            Reject(world.Write, WireRollbackAffectedWorld.Read);
        }
    }

    private static byte[] Encode(System.Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            write(writer);
        return stream.ToArray();
    }

    private static T RoundTrip<T>(System.Action<BinaryWriter> write, Func<BinaryReader, T> read)
    {
        byte[] bytes = Encode(write);
        AssertEqual((byte)1, bytes[0]);
        using var reader = new BinaryReader(new MemoryStream(bytes));
        T result = read(reader);
        AssertEqual(reader.BaseStream.Length, reader.BaseStream.Position);
        return result;
    }

    private static void Reject(System.Action<BinaryWriter> write, Func<BinaryReader, object> read)
    {
        using var reader = new BinaryReader(new MemoryStream(Encode(write)));
        AssertThrows<InvalidDataException>(() => read(reader));
    }

    private static void AssertItems(List<string> actual, params string[] expected)
    {
        AssertEqual(expected.Length, actual.Count);
        for (int i = 0; i < expected.Length; i++)
            AssertEqual(expected[i], actual[i]);
    }

    private static void AssertTrue(bool value)
    {
        if (!value)
            throw new InvalidOperationException("Expected true.");
    }

    private static void AssertFalse(bool value)
    {
        if (value)
            throw new InvalidOperationException("Expected false.");
    }

    private static void AssertEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected {expected}, got {actual}.");
    }

    private static void AssertThrows<TException>(System.Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }
}

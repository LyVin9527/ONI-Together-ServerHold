#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using Shared.SharedUniverse;

internal static class Stage2BIntegrationGuardTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("Stage2B WireMapper: UniverseAuthorityModel + FlightClockModel snapshot binary roundtrip", SnapshotWireRoundtrip),
        ("Stage2B WireMapper: RocketIdentityDelta + OutpostMembership + FlightClockSnapshot roundtrip", DeltaAndFlightClockWireRoundtrip),
        ("Stage2B WireMapper: RollbackPreview + RollbackStatus UX <-> Wire lossless roundtrip", RollbackPreviewAndStatusWireRoundtrip),
        ("Stage2B WireMapper: FromWirePreview immune to client wall-clock skew (+5m ahead) with legacy fallback", RollbackPreviewClockSkewImmunity),
        ("Stage2B Guardrails: Protocol 41 bump, 7 packets registered & scoped, bridge wired in lifecycle/chat/UI", Stage2BSourceIntegrationGuardrails),
    };

    private static void SnapshotWireRoundtrip()
    {
        var hostAuth = new UniverseAuthorityModel();
        hostAuth.ClaimExclusiveOutpost(2, "guid:alice", out _);
        hostAuth.InviteToCoOpOutpost(2, "guid:alice", "guid:bob", isHost: false, out _);
        hostAuth.AcceptCoOpInvite(2, "guid:bob", out _);
        long nowTicks = new DateTime(2026, 12, 28, 15, 0, 0, DateTimeKind.Utc).Ticks;
        hostAuth.ApplyManualPause(2, "guid:alice", isHost: false, nowTicks, out _);

        hostAuth.RegisterOrUpdateRocket("r-crewed", 101, 16, "w0", "guid:alice", RocketDomainKind.InFlight, -1, isUnmannedRoboPilot: false);
        hostAuth.OnCabinDestroyed(16, out _);
        hostAuth.OnCabinCreated("r-crewed", 101, 16); // CabinGeneration=2
        hostAuth.RegisterOrUpdateRocket("r-robo", 202, -1, "w1", "guid:bob", RocketDomainKind.InFlight, -1, isUnmannedRoboPilot: true);

        var hostClocks = new FlightClockModel();
        hostClocks.OnLaunch("r-crewed", 16, 443520.5);

        // Model -> Wire -> Binary -> Wire -> Client Model!
        var wireSnap = UniverseAuthorityWireMapper.ToWireSnapshot(
            hostAuth, hostClocks, "col-guid-99", "b4", revision: 7, ledgerAnchorSeq: 42,
            serverUtcTicks: nowTicks, serverTick: 999, firstReconnectManualWorlds: new[] { 2 });

        byte[] bytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            wireSnap.Write(bw);
            bytes = ms.ToArray();
        }

        UniverseAuthoritySnapshotData decoded;
        using (var ms = new MemoryStream(bytes))
        using (var br = new BinaryReader(ms))
            decoded = UniverseAuthoritySnapshotData.Read(br);

        var clientAuth = new UniverseAuthorityModel();
        var clientClocks = new FlightClockModel();
        UniverseAuthorityWireMapper.ApplyWireSnapshot(decoded, clientAuth, clientClocks, out var firstReconnectWorlds);

        AssertEqual(OutpostMode.CoOpOutpost, clientAuth.Outposts[2].Mode, "CoOpOutpost mode roundtrip");
        AssertTrue(clientAuth.Outposts[2].MemberPlayerKeys.Contains("guid:alice") && clientAuth.Outposts[2].MemberPlayerKeys.Contains("guid:bob"),
            "CoOpOutpost members roundtrip");
        AssertTrue((clientAuth.Outposts[2].PauseFlags & PauseReasons.Manual) != 0, "PauseReasons.Manual roundtrip");
        AssertTrue(firstReconnectWorlds.Contains(2), "B6 FirstReconnectManualTransition flag roundtrip");

        AssertTrue(clientAuth.TryGetRocketByGuid("r-crewed", out var rc) && rc != null, "crewed rocket roundtrip");
        AssertEqual(2, rc!.CabinGeneration, "CabinGeneration=2 roundtrip");
        AssertEqual("w0", rc.OriginWorldKey, "OriginWorldKey roundtrip");
        AssertEqual("guid:alice", rc.OwnerPlayerKey, "OwnerPlayerKey roundtrip");
        AssertTrue(clientAuth.TryGetRocketByGuid("r-robo", out var rr) && rr != null && rr.IsUnmannedRoboPilot,
            "B5 unmanned RoboPilotModule rocket roundtrip");

        AssertTrue(clientClocks.TryGetActiveSecondsByCabin(16, out double sec) && Math.Abs(sec - 443520.5) < 0.001,
            "FlightClock(RA) ActiveSeconds roundtrip");
    }

    private static void DeltaAndFlightClockWireRoundtrip()
    {
        var auth = new UniverseAuthorityModel();
        var rec = auth.RegisterOrUpdateRocket("r-1", 55, 18, "w0", "guid:alice", RocketDomainKind.InFlight, -1, false);

        var delta = UniverseAuthorityWireMapper.ToWireRocketDelta(rec, WireRocketDeltaOp.DomainChanged, revision: 12, "launch");
        var clientAuth = new UniverseAuthorityModel();
        UniverseAuthorityWireMapper.ApplyWireRocketDelta(delta, clientAuth);
        AssertTrue(clientAuth.TryGetRocketByGuid("r-1", out var cRec) && cRec != null && cRec.DomainKind == RocketDomainKind.InFlight,
            "RocketIdentityDelta applies cleanly on client");

        // FlightClockSnapshot landing detection (fullSnapshot omits landed rocket)
        var clientClocks = new FlightClockModel();
        clientClocks.OnLaunch("r-1", 18, 1200.0);
        var hostClocks = new FlightClockModel(); // landed -> empty active clocks
        var fcWire = UniverseAuthorityWireMapper.ToWireFlightClockSnapshot(hostClocks, auth, revision: 13, serverTick: 50, serverUtcTicks: 1000, fullSnapshot: true);
        var resetCabins = UniverseAuthorityWireMapper.ApplyWireFlightClockSnapshot(fcWire, clientClocks);
        AssertTrue(resetCabins.Contains(18), "landing clears FlightClock and requests Class B ResetBaselines");
        AssertTrue(!clientClocks.TryGetActiveSecondsByCabin(18, out _), "landed cabin removed from active FlightClock");

        // OutpostMembership sync roundtrip
        auth.ClaimExclusiveOutpost(3, "guid:bob", out _);
        var memWire = UniverseAuthorityWireMapper.ToWireOutpostMembership(auth.Outposts[3], WireOutpostMembershipOp.SnapshotSync, 14);
        UniverseAuthorityWireMapper.ApplyWireOutpostMembership(memWire, clientAuth);
        AssertEqual(OutpostMode.ExclusiveOutpost, clientAuth.Outposts[3].Mode, "OutpostMembership applies cleanly");
        AssertEqual("guid:bob", clientAuth.Outposts[3].PrimaryOwnerKey, "OutpostMembership primary owner preserved");
    }

    private static void RollbackPreviewAndStatusWireRoundtrip()
    {
        long nowTicks = new DateTime(2026, 12, 28, 16, 0, 0, DateTimeKind.Utc).Ticks;
        var summary = new CoSignPreviewSummary
        {
            PreviewId = "abc123",
            PlanRevision = 4,
            Tier = RollbackUiTier.Tier3FullUniverse,
            Phase = CoSignSessionPhase.AwaitingApprovals,
            CheckpointFileName = "cp_auto_test.sav",
            CheckpointLabel = "[自动] 第 50 周期 20%",
            RequesterKey = "guid:alice",
            RequesterName = "Alice",
            RequesterIsHost = true,
            Reason = "跨拓扑拆舱恢复",
            AffectedWorldNames = new List<string> { "主星", "外星C" },
            HostEmergencyOverride = true,
            RemainingSeconds = 55.0,
            Impacts = new List<CoSignUxPlayerImpact>
            {
                new CoSignUxPlayerImpact { Key = "guid:alice", DisplayName = "Alice", IsOnline = true, LostActiveSeconds = 120.0, AffectedWorldNames = new List<string> { "主星" }, RequiresVote = false, Vote = CoSignVoteState.Approved },
                new CoSignUxPlayerImpact { Key = "guid:bob", DisplayName = "Bob", IsOnline = true, LostActiveSeconds = 80.0, AffectedWorldNames = new List<string> { "外星C" }, RequiresVote = true, Vote = CoSignVoteState.Pending },
            },
            OfflineFloor = new CoSignOfflineFloorDetail
            {
                HasViolation = true,
                ProtectedPlayerNames = new List<string> { "Dave" },
                EarliestSafeCheckpointFileName = "cp_floor_dave.sav",
                EarliestSafeCheckpointLabel = "[自动] 第 51 周期 00%",
            },
        };

        var wire = UniverseAuthorityWireMapper.ToWirePreview(summary, nowTicks - 1000, nowTicks + TimeSpan.FromSeconds(55).Ticks);
        byte[] bytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            wire.Write(bw);
            bytes = ms.ToArray();
        }
        RollbackPreviewData decoded;
        using (var ms = new MemoryStream(bytes))
        using (var br = new BinaryReader(ms))
            decoded = RollbackPreviewData.Read(br);

        var roundtripped = UniverseAuthorityWireMapper.FromWirePreview(decoded, nowTicks);
        AssertEqual("abc123", roundtripped.PreviewId, "PreviewId roundtrip");
        AssertEqual(4, roundtripped.PlanRevision, "PlanRevision roundtrip");
        AssertEqual("[自动] 第 50 周期 20%", roundtripped.CheckpointLabel, "CheckpointLabel roundtrip");
        AssertEqual("Alice", roundtripped.RequesterName, "RequesterName roundtrip");
        AssertTrue(roundtripped.HostEmergencyOverride, "HostEmergencyOverride roundtrip");
        AssertEqual(2, roundtripped.Impacts.Count, "Impacts count roundtrip");
        AssertTrue(roundtripped.Impacts[1].RequiresVote && roundtripped.Impacts[1].DisplayName == "Bob", "Bob voter row roundtrip");
        AssertTrue(roundtripped.OfflineFloor != null && roundtripped.OfflineFloor.HasViolation && roundtripped.OfflineFloor.ProtectedPlayerNames.Contains("Dave"),
            "OfflineFloor detail roundtrip");

        var status = new CoSignStatusUpdate
        {
            PreviewId = "abc123",
            PlanRevision = 4,
            Phase = CoSignSessionPhase.Executing,
            ApprovedCount = 1,
            RequiredCount = 1,
            Message = "全部同意，开始重载",
        };
        var wireStatus = UniverseAuthorityWireMapper.ToWireStatus(status, "cp_auto_test.sav", isHostEmergencyOverride: true, updatedUtcTicks: nowTicks);
        var rtStatus = UniverseAuthorityWireMapper.FromWireStatus(wireStatus, "[自动] 第 50 周期 20%");
        AssertEqual(CoSignSessionPhase.Executing, rtStatus.Phase, "Status phase roundtrip");
        AssertEqual("全部同意，开始重载", rtStatus.Message, "Status message roundtrip");
    }

    private static void RollbackPreviewClockSkewImmunity()
    {
        long hostNowTicks = new DateTime(2026, 12, 28, 16, 0, 0, DateTimeKind.Utc).Ticks;
        var summary = new CoSignPreviewSummary
        {
            PreviewId = "skew01",
            PlanRevision = 9,
            Tier = RollbackUiTier.Tier3FullUniverse,
            Phase = CoSignSessionPhase.AwaitingApprovals,
            CheckpointFileName = "cp_skew.sav",
            CheckpointLabel = "[自动] 第 88 周期 50%",
            RequesterKey = "guid:alice",
            RequesterName = "Alice",
            RemainingSeconds = 55.0,
        };

        var wire = UniverseAuthorityWireMapper.ToWirePreview(summary, hostNowTicks - 1000, hostNowTicks + TimeSpan.FromSeconds(55).Ticks);
        // Simulate a client whose PC clock is +5 minutes ahead of the dedicated server!
        long clientSkewedNowTicks = hostNowTicks + TimeSpan.FromMinutes(5).Ticks;
        var skewed = UniverseAuthorityWireMapper.FromWirePreview(wire, clientSkewedNowTicks);
        AssertTrue(Math.Abs(skewed.RemainingSeconds - 55.0) < 0.001,
            $"FromWirePreview must preserve RemainingSeconds=55 under +5m client clock skew, got {skewed.RemainingSeconds}");

        // Legacy/minimal wire payload without BoundarySummaries[5] falls back cleanly to ExpiresUtcTicks - nowUtcTicks.
        wire.BoundarySummaries.RemoveAt(5);
        var fallback = UniverseAuthorityWireMapper.FromWirePreview(wire, hostNowTicks + TimeSpan.FromSeconds(15).Ticks);
        AssertTrue(Math.Abs(fallback.RemainingSeconds - 40.0) < 0.001,
            $"FromWirePreview fallback should yield 40s, got {fallback.RemainingSeconds}");
        var fallbackExpired = UniverseAuthorityWireMapper.FromWirePreview(wire, clientSkewedNowTicks);
        AssertEqual(0.0, fallbackExpired.RemainingSeconds, "FromWirePreview fallback clamps expired to 0");
    }

    private static void Stage2BSourceIntegrationGuardrails()
    {
        string proto = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "Networking", "ProtocolCompatibility.cs")));
        AssertTrue(proto.Contains("CurrentProtocolVersion = 41;"), "Protocol must be bumped to 41");

        string reg = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "Networking", "Packets", "Architecture", "PacketRegistry.cs")));
        string[] p41Packets =
        {
            "UniverseAuthoritySnapshotPacket",
            "RocketIdentityDeltaPacket",
            "OutpostMembershipPacket",
            "FlightClockSnapshotPacket",
            "RollbackPreviewPacket",
            "RollbackCoSignPacket",
            "RollbackStatusPacket",
        };
        foreach (string pkt in p41Packets)
        {
            AssertTrue(reg.Contains($"typeof({pkt})"), $"PacketRegistry must list {pkt}");
            AssertTrue(SwapPacketScopeRules.LetThrough.ContainsKey(pkt), $"SwapPacketScopeRules.LetThrough must include {pkt}");
        }

        string mod = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "MultiplayerMod.cs")));
        AssertTrue(mod.Contains("UniverseAuthorityNetworkBridge.EnsureWired()"), "MultiplayerMod must wire UniverseAuthorityNetworkBridge");

        string gamePatch = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "Patches", "GamePatches", "GamePatch.cs")));
        AssertTrue(gamePatch.Contains("UniverseAuthorityNetworkBridge.ResetOnLevelLoad()"), "GamePatch must reset bridge on level load");
        AssertTrue(gamePatch.Contains("UniverseAuthorityNetworkBridge.Tick()"), "GamePatch must tick bridge");

        string netCfg = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "Networking", "NetworkConfig.cs")));
        AssertTrue(netCfg.Contains("UniverseAuthorityNetworkBridge.OnSessionEnded()"), "NetworkConfig.Stop must notify bridge");

        string mpSess = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "Networking", "MultiplayerSession.cs")));
        AssertTrue(mpSess.Contains("UniverseAuthorityNetworkBridge.OnPlayerDisconnected("), "MultiplayerSession must notify bridge on disconnect");

        string cmd = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "ServerMode", "DedicatedCommandHandler.cs")));
        AssertTrue(cmd.Contains("RollbackCoSignService.TryHandleChatCommand(") && cmd.Contains("OutpostCoOpService.HostHandleChatCommand("),
            "DedicatedCommandHandler must dispatch /cosign, /rollback full, and /outpost");

        string screen = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "ServerMode", "QuickCheckpointScreen.cs")));
        AssertTrue(screen.Contains("UniverseAuthorityNetworkBridge.TryStartFullRollbackFromUi("),
            "QuickCheckpointScreen must route Tier 3 full rollback through co-sign + OfflineFloor");

        string bridge = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "SharedUniverse", "UniverseAuthorityNetworkBridge.cs")));
        AssertTrue(bridge.Contains("_suppressOutpostBroadcast = true;"),
            "SyncOutpostServiceFromAuthority must guard against re-entrant outpost broadcasts");
        AssertTrue(bridge.Contains("authorityAlreadyThawed: true"),
            "OnClientReady must avoid duplicate B6 thaw toast in OutpostCoOpService");
        AssertTrue(bridge.Contains("_activePreviewRequesterKey = requesterKey ?? string.Empty;"),
            "HostResolveCoSignPlan must prime _activePreviewFile/_activePreviewRequesterKey for instant-pass Tier 3");
        AssertTrue(bridge.Contains("QuickCheckpointService.ReloadCheckpoint(fullPath, actorKey"),
            "HostExecuteCoSignFullReload must pass actual requester actorKey rather than server LocalKey");
    }

    private static string FindRepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string path = Path.Combine(dir.FullName, relative);
            if (File.Exists(path))
                return path;
        }
        throw new FileNotFoundException(relative);
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{message}: expected <{expected}>, actual <{actual}>");
    }
}

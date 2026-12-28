#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Shared.Rockets;
using Shared.ServerMode;
using Shared.SharedUniverse;

internal static class Stage1ArchitectureBackboneTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("Stage1 Planner: Tier1 LiveSwap vs ColdSplice vs Tier2 ClusterSplice", PlannerTierSelection),
        ("Stage1 Planner: Foreign docked rocket SameStack() loophole escalates to Tier3", PlannerClosesForeignSameStackCargoLoophole),
        ("Stage1 Planner: All cross-world/topology/epoch/gap/mail/dupe disqualifiers escalate to Tier3", PlannerDisqualifiersEscalateToTier3),
        ("Stage1 Planner: Permission and lock gates return Blocked", PlannerBlockedGates),
        ("Stage1 B4 OfflineFloor: Non-host allowed >= maxFloor, blocked < maxFloor naming players", OfflineFloorNonHostRules),
        ("Stage1 B4 OfflineFloor: Host emergency override emits explicit warning and reconnect clears floor", OfflineFloorHostOverrideAndReconnect),
        ("Stage1 B4 OfflineFloor: Never reuses stale <30s checkpoint and resists sidecar clobber", OfflineFloorNoReuseAndSidecarProtection),
        ("Stage1 Sidecar: UTF-8 without BOM, Web Panel ba7af918 fields, BOM-safe parse, cleanup", BarrierSidecarFormatAndRoundtrip),
        ("Stage1 Ledger: JSONL roundtrip, <30s reuse, CoverageGap, rotation, protected floors", UniverseLedgerModelBehavior),
        ("Stage1 Ledger: DupePrinted birth-world proof succeeds for target world and fails closed for unknown", DupeBirthWorldProofAndFailClosed),
        ("Stage1 Ledger: Cross-epoch boundary detection by eventSeq/utcTicks scopes to world and topology", CrossEpochBoundaryDetection),
        ("Stage1 A-06: CraftRoster hot-join self-destruct retirement and Launching/Landing deferral", CraftRosterA06Rules),
        ("Stage1 Guardrails: P40 freeze, QuickCheckpointKind unchanged, A-09 echo, scenario_rocket fix", Stage1SourceGuardrails),
    };

    private static void PlannerTierSelection()
    {
        // Home world, zero rockets, LiveSwap enabled -> Tier 1 LiveSwap
        var homeLive = RollbackPlanner.Plan(new RollbackPlanRequest
        {
            TargetWorldId = 0,
            RequesterKey = "guid:p1",
            TargetWorldOwnerKey = "guid:p1",
            IsClaimableHomeWorld = true,
            LiveSwapEnabled = true,
        });
        AssertEqual(RollbackTier.Tier1LiveSwap, homeLive.Tier, "claimable home with 0 rockets should use Tier1LiveSwap");
        AssertTrue(homeLive.Allowed, "Tier1LiveSwap must be allowed");

        // Secondary world C, zero rockets -> Tier 1 ColdSplice (LiveSwap frozen to claimable homes)
        var secondary = RollbackPlanner.Plan(new RollbackPlanRequest
        {
            TargetWorldId = 2,
            RequesterKey = "guid:p1",
            TargetWorldOwnerKey = "guid:p1",
            IsClaimableHomeWorld = false,
            LiveSwapEnabled = true,
        });
        AssertEqual(RollbackTier.Tier1ColdSplice, secondary.Tier, "secondary world must not use LiveSwap");

        // Home world with LiveSwap disabled -> Tier 1 ColdSplice
        var liveOff = RollbackPlanner.Plan(new RollbackPlanRequest
        {
            TargetWorldId = 0,
            RequesterKey = "guid:p1",
            TargetWorldOwnerKey = "guid:p1",
            IsClaimableHomeWorld = true,
            LiveSwapEnabled = false,
        });
        AssertEqual(RollbackTier.Tier1ColdSplice, liveOff.Tier, "LiveSwap disabled should select Tier1ColdSplice");

        // Home world with closed owned rocket in same epoch -> Tier 2 ClusterSplice
        var ownedRocket = RollbackPlanner.Plan(new RollbackPlanRequest
        {
            TargetWorldId = 0,
            RequesterKey = "guid:p1",
            TargetWorldOwnerKey = "guid:p1",
            IsClaimableHomeWorld = true,
            HasOwnedRockets = true,
            HasAnyRocketOnTargetWorld = true,
        });
        AssertEqual(RollbackTier.Tier2ClusterSplice, ownedRocket.Tier, "closed owned rocket should select Tier2ClusterSplice");
    }

    private static void PlannerClosesForeignSameStackCargoLoophole()
    {
        // End-to-end check: Player B's rocket (from world 1) is docked on Player A's home (world 0)
        // with IDENTICAL module stack in both T0 and T1. OwnerCluster.Resolve marks HasForeignDockedRocket=true
        // instead of silently letting A roll back while B's visitor rocket unloaded/loaded cargo on A!
        var homeA = new WorldRect(0, 0, 0, 100, 100);
        var homeB = new WorldRect(1, 100, 0, 100, 100);
        var cabinB = new WorldRect(2, 200, 0, 32, 32);

        RocketSave MakeSave()
        {
            var s = new RocketSave();
            s.Worlds[0] = homeA;
            s.Worlds[1] = homeB;
            s.Worlds[2] = cabinB;
            s.Planets.Add(0);
            s.Planets.Add(1);
            var foreignCraft = new SavedRocket
            {
                Id = 500,
                NetId = 500,
                Dock = 0,          // parked on A's pad!
                Departure = 1,     // came from B!
                OriginWorld = 1,
                Interior = cabinB,
            };
            foreignCraft.LaunchWorlds.Add(1); // B's homeworld
            foreignCraft.Modules.Add(501);
            foreignCraft.Modules.Add(502);
            foreignCraft.Positions[501] = (10f, 10f, "KeroseneEngineClusterSmall");
            foreignCraft.Positions[502] = (10f, 14f, "HabitatModuleSmall");
            s.Crafts[500] = foreignCraft;
            return s;
        }

        string? OwnerOf(int w) => w == 0 ? "guid:A" : w == 1 ? "guid:B" : null;
        var cluster = OwnerCluster.Resolve(homeA, MakeSave(), MakeSave(), 300, 100, OwnerOf);
        AssertTrue(cluster.HasForeignDockedRocket, "OwnerCluster must flag HasForeignDockedRocket even when SameStack() holds");

        var plan = RollbackPlanner.Plan(new RollbackPlanRequest
        {
            TargetWorldId = 0,
            RequesterKey = "guid:A",
            TargetWorldOwnerKey = "guid:A",
            IsClaimableHomeWorld = true,
            HasOwnedRockets = cluster.HasRockets,
            HasForeignDockedRocket = cluster.HasForeignDockedRocket,
            HasAnyRocketOnTargetWorld = true,
        });
        AssertEqual(RollbackTier.Tier3FullUniverse, plan.Tier, "foreign docked visitor rocket must escalate to Tier3FullUniverse");
        AssertTrue(plan.Reason.Contains("访客火箭") || plan.Reason.Contains("全宇宙回档"), $"expected clear visitor escalation reason, got: {plan.Reason}");
    }

    private static void PlannerDisqualifiersEscalateToTier3()
    {
        System.Action<System.Action<RollbackPlanRequest>, string> assertTier3 = (mutate, label) =>
        {
            var req = new RollbackPlanRequest
            {
                TargetWorldId = 0,
                RequesterKey = "guid:p1",
                TargetWorldOwnerKey = "guid:p1",
                IsClaimableHomeWorld = true,
            };
            mutate(req);
            var dec = RollbackPlanner.Plan(req);
            AssertEqual(RollbackTier.Tier3FullUniverse, dec.Tier, $"{label} must escalate to Tier3FullUniverse");
            AssertTrue(!string.IsNullOrWhiteSpace(dec.Reason), $"{label} must include non-empty reason");
        };

        assertTier3(r => r.HasInTransitPodMail = true, "in-transit PodMail");
        assertTier3(r => r.HasCrossWorldDupeConflict = true, "cross-world/unproven post-T0 dupe");
        assertTier3(r => r.HasLayoutOrTopologyChange = true, "cabin topology change");
        assertTier3(r => r.HasNowDockOutsideHome = true, "rocket docked outside home at T1");
        assertTier3(r => r.HasForeignDockedRocket = true, "foreign docked rocket");
        assertTier3(r => r.HasCrossWorldCargoOrVisitorEvent = true, "A+B->C visitor cargo interaction");
        assertTier3(r => r.HasCrossEpochBoundary = true, "cross-epoch barrier");
        assertTier3(r => r.HasCoverageGap = true, "coverage gap");
        assertTier3(r => r.StructuralBlockReasons.Add("火箭结构发生变化"), "structural block reason");
    }

    private static void PlannerBlockedGates()
    {
        var unauth = RollbackPlanner.Plan(new RollbackPlanRequest
        {
            TargetWorldId = 0,
            RequesterKey = "guid:intruder",
            TargetWorldOwnerKey = "guid:owner",
            IsHost = false,
            IsClaimableHomeWorld = true,
        });
        AssertEqual(RollbackTier.Blocked, unauth.Tier, "non-owner non-host must be Blocked");
        AssertTrue(!unauth.Allowed, "Blocked decision Allowed must be false");

        var busy = RollbackPlanner.Plan(new RollbackPlanRequest
        {
            TargetWorldId = 0,
            RequesterKey = "guid:owner",
            TargetWorldOwnerKey = "guid:owner",
            IsHost = true,
            HasActiveReloadOrSwap = true,
        });
        AssertEqual(RollbackTier.Blocked, busy.Tier, "active reload/swap must be Blocked");

        var locked = RollbackPlanner.Plan(new RollbackPlanRequest
        {
            TargetWorldId = 0,
            RequesterKey = "guid:owner",
            TargetWorldOwnerKey = "guid:owner",
            IsHost = true,
            HasWorldSwapLock = true,
        });
        AssertEqual(RollbackTier.Blocked, locked.Tier, "world swap lock must be Blocked");
    }

    private static void OfflineFloorNonHostRules()
    {
        long t0 = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc).Ticks;
        long floorAlice = t0 + TimeSpan.FromMinutes(10).Ticks;
        long floorBob = t0 + TimeSpan.FromMinutes(20).Ticks;

        var floors = new List<OfflinePlayerFloor>
        {
            new OfflinePlayerFloor { PlayerKey = "guid:alice", DisplayName = "Alice", OfflineFloorUtcTicks = floorAlice, CheckpointFileName = "cp_auto_alice.sav" },
            new OfflinePlayerFloor { PlayerKey = "guid:bob", DisplayName = "Bob", OfflineFloorUtcTicks = floorBob, CheckpointFileName = "cp_auto_bob.sav" },
        };

        // Target >= max(OfflineFloor) -> non-host ALLOWED with zero offline loss!
        var safe = RollbackPlanner.Plan(new RollbackPlanRequest
        {
            FullUniverseRequested = true,
            RequesterKey = "guid:charlie",
            IsHost = false,
            TargetCheckpointUtcTicks = floorBob,
            CurrentlyOfflineFloors = floors,
        });
        AssertEqual(RollbackTier.Tier3FullUniverse, safe.Tier, "non-host full rollback >= maxFloor must be allowed");
        AssertTrue(safe.Allowed, "safe full rollback must be Allowed");
        AssertEqual(0, safe.OfflinePlayersImpacted.Count, "no offline player should be impacted at >= maxFloor");
        AssertTrue(!safe.RequiresHostEmergencyWarning, "zero-loss rollback must not emit emergency warning");

        // Target between floorAlice and floorBob -> Bob is impacted -> non-host BLOCKED!
        var mid = RollbackPlanner.Plan(new RollbackPlanRequest
        {
            FullUniverseRequested = true,
            RequesterKey = "guid:charlie",
            IsHost = false,
            TargetCheckpointUtcTicks = floorAlice + TimeSpan.FromMinutes(2).Ticks,
            CurrentlyOfflineFloors = floors,
        });
        AssertEqual(RollbackTier.Blocked, mid.Tier, "non-host rollback < maxFloor must be Blocked");
        AssertEqual(1, mid.OfflinePlayersImpacted.Count, "only Bob should be impacted");
        AssertEqual("Bob", mid.OfflinePlayersImpacted[0].DisplayName, "impacted player must be Bob");
        AssertEqual("cp_auto_bob.sav", mid.EarliestSafeCheckpoint, "earliest safe checkpoint must match max floor");
        AssertTrue(mid.Reason.Contains("Bob") && mid.Reason.Contains("cp_auto_bob.sav"), $"block reason should name Bob & earliest safe checkpoint: {mid.Reason}");

        // Target < both floors -> both Alice & Bob named in block reason!
        var early = RollbackPlanner.Plan(new RollbackPlanRequest
        {
            FullUniverseRequested = true,
            RequesterKey = "guid:charlie",
            IsHost = false,
            TargetCheckpointUtcTicks = t0,
            CurrentlyOfflineFloors = floors,
        });
        AssertEqual(RollbackTier.Blocked, early.Tier, "non-host rollback before all floors must be Blocked");
        AssertEqual(2, early.OfflinePlayersImpacted.Count, "both Alice and Bob should be impacted");
        AssertTrue(early.Reason.Contains("Alice") && early.Reason.Contains("Bob"), $"block reason must name both offline players: {early.Reason}");
    }

    private static void OfflineFloorHostOverrideAndReconnect()
    {
        long t0 = new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc).Ticks;
        long floorBob = t0 + TimeSpan.FromMinutes(15).Ticks;

        var ledger = new UniverseLedgerModel();
        ledger.AppendNewEvent(LedgerEventKind.PlayerDisconnect, floorBob, 1200.0, actorPlayerKey: "guid:bob", actorDisplayName: "Bob", primaryWorldId: 1);
        ledger.AppendNewEvent(LedgerEventKind.BarrierCheckpoint, floorBob, 1200.0, actorPlayerKey: "guid:bob", primaryWorldId: 1, checkpointFile: "cp_auto_floor_bob.sav", note: nameof(BarrierReason.OfflineFloor));

        // Host emergency override BEFORE Bob's floor: allowed WITH explicit HostEmergencyWarning!
        var hostEmergency = RollbackPlanner.Plan(new RollbackPlanRequest
        {
            FullUniverseRequested = true,
            RequesterKey = "guid:host",
            IsHost = true,
            TargetCheckpointUtcTicks = t0,
            CurrentlyOfflineFloors = ledger.BuildOfflineFloorsForPlanner(),
        });
        AssertEqual(RollbackTier.Tier3FullUniverse, hostEmergency.Tier, "host emergency rollback must be permitted");
        AssertTrue(hostEmergency.RequiresHostEmergencyWarning, "host rollback < maxFloor must require explicit warning");
        AssertTrue(hostEmergency.HostEmergencyWarning.Contains("Bob") && hostEmergency.HostEmergencyWarning.Contains("cp_auto_floor_bob.sav"),
            $"host warning must name Bob and earliest zero-loss checkpoint: {hostEmergency.HostEmergencyWarning}");

        // Bob reconnects -> OfflineFloor cleared! Non-host can now roll back to t0 without blocking.
        ledger.AppendNewEvent(LedgerEventKind.PlayerReconnect, floorBob + TimeSpan.FromMinutes(5).Ticks, 1500.0, actorPlayerKey: "guid:bob", actorDisplayName: "Bob");
        var afterReconnect = RollbackPlanner.Plan(new RollbackPlanRequest
        {
            FullUniverseRequested = true,
            RequesterKey = "guid:charlie",
            IsHost = false,
            TargetCheckpointUtcTicks = t0,
            CurrentlyOfflineFloors = ledger.BuildOfflineFloorsForPlanner(),
        });
        AssertEqual(RollbackTier.Tier3FullUniverse, afterReconnect.Tier, "after Bob reconnects, OfflineFloor is cleared");
        AssertEqual(0, afterReconnect.OfflinePlayersImpacted.Count, "no offline players remain impacted");
    }

    private static void OfflineFloorNoReuseAndSidecarProtection()
    {
        var model = new UniverseLedgerModel();
        long t0 = new DateTime(2026, 12, 28, 13, 0, 0, DateTimeKind.Utc).Ticks;

        // A verified checkpoint 5 seconds before disconnect MUST NOT be reused for BarrierReason.OfflineFloor!
        model.NoteVerifiedCheckpoint("/colony/oni_together_checkpoints/cp_auto_pre.sav", t0);
        long tDisc = t0 + TimeSpan.FromSeconds(5).Ticks;
        AssertTrue(!UniverseLedgerModel.AllowsCheckpointReuse(BarrierReason.OfflineFloor),
            "OfflineFloor must never allow reusing a pre-disconnect checkpoint");
        AssertTrue(!model.CanReuseLastCheckpoint(tDisc, BarrierReason.OfflineFloor),
            "CanReuseLastCheckpoint must return false for OfflineFloor even within 30s");
        AssertTrue(model.CanReuseLastCheckpoint(tDisc, BarrierReason.RocketLaunch),
            "non-OfflineFloor barrier may still reuse within 30s when no conflicting event occurred");

        // Conversely, when a subsequent <30s RocketLaunch reuses a freshly saved OfflineFloor checkpoint,
        // MergeReusedSidecar MUST preserve OfflineFloor reason/actor/timestamp/floors (no clobber!).
        var offlineSidecar = new BarrierSidecarMeta
        {
            CheckpointId = "cp_auto_offline.sav",
            ColonyGuid = "col-1",
            BarrierReason = nameof(BarrierReason.OfflineFloor),
            ActorPlayerKey = "guid:bob",
            AffectedWorldIds = new List<int> { 1 },
            UtcTicks = tDisc,
            EpochId = 5,
            EventSeq = 20,
            OfflineFloors = new Dictionary<string, long>(StringComparer.Ordinal) { ["guid:bob"] = tDisc },
            KnownDupeBirthWorlds = new Dictionary<int, int> { [101] = 1 },
        };
        var launchIncoming = new BarrierSidecarMeta
        {
            CheckpointId = "cp_auto_offline.sav",
            ColonyGuid = "col-1",
            BarrierReason = nameof(BarrierReason.RocketLaunch),
            ActorPlayerKey = "guid:alice",
            AffectedWorldIds = new List<int> { 0 },
            UtcTicks = tDisc + TimeSpan.FromSeconds(3).Ticks,
            EpochId = 6,
            EventSeq = 22,
            KnownDupeBirthWorlds = new Dictionary<int, int> { [102] = 0 },
        };
        var merged = UniverseLedgerModel.MergeReusedSidecar(offlineSidecar, launchIncoming);
        AssertEqual(nameof(BarrierReason.OfflineFloor), merged.BarrierReason, "OfflineFloor sidecar reason must not be clobbered by RocketLaunch");
        AssertEqual("guid:bob", merged.ActorPlayerKey, "OfflineFloor actor must remain preserved");
        AssertEqual(tDisc, merged.UtcTicks, "OfflineFloor timestamp must remain preserved");
        AssertEqual(tDisc, merged.OfflineFloors["guid:bob"], "OfflineFloors map must remain preserved");
        AssertTrue(merged.AffectedWorldIds.Contains(1) && merged.AffectedWorldIds.Contains(0), "merged sidecar should union AffectedWorldIds");
        AssertEqual(1, merged.KnownDupeBirthWorlds[101], "existing dupe birth proof preserved");
        AssertEqual(0, merged.KnownDupeBirthWorlds[102], "new dupe birth proof merged");
        AssertTrue(merged.ToJson().Contains("\"reason\":\"OfflineFloor\""), "Web Panel reason mirror must remain OfflineFloor");
    }

    private static void BarrierSidecarFormatAndRoundtrip()
    {
        string dir = Path.Combine(Path.GetTempPath(), "oni-stage1-sidecar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string savPath = Path.Combine(dir, "cp_auto_20261228_120000_c10_50.sav");
            var meta = new BarrierSidecarMeta
            {
                Version = 1,
                CheckpointId = Path.GetFileName(savPath),
                ColonyGuid = "colony-guid-42",
                BranchId = "b7",
                BarrierReason = nameof(BarrierReason.OfflineFloor),
                ActorPlayerKey = "guid:player-a",
                AffectedWorldIds = new List<int> { 0, 3 },
                UtcTicks = 639024960000000000L,
                GameTime = 6025.5,
                EpochId = 12,
                EventSeq = 88,
                TopologyRevision = 4,
                Coverage = "Full",
                CoverageGap = false,
                CoverageGapReason = string.Empty,
                OfflineFloors = new Dictionary<string, long>(StringComparer.Ordinal) { ["guid:player-a"] = 639024960000000000L },
                KnownDupeBirthWorlds = new Dictionary<int, int> { [1001] = 0, [1002] = 3 },
            };

            BarrierSidecarMeta.SaveSidecar(savPath, meta);
            string sidecarPath = BarrierSidecarMeta.SidecarPathFor(savPath);
            AssertTrue(File.Exists(sidecarPath), "sidecar file must exist");

            // MUST be UTF-8 WITHOUT BOM!
            byte[] rawBytes = File.ReadAllBytes(sidecarPath);
            AssertTrue(rawBytes.Length > 10 && rawBytes[0] == (byte)'{', $"sidecar must start with '{{' without UTF-8 BOM, got 0x{rawBytes[0]:X2}");

            // Check Web Panel ba7af918 fields are present in JSON text
            string json = Encoding.UTF8.GetString(rawBytes);
            foreach (string key in new[]
            {
                "\"version\"", "\"checkpointId\"", "\"colonyGuid\"", "\"branchId\"",
                "\"barrierReason\"", "\"reason\"", "\"actorPlayerKey\"", "\"affectedWorldIds\"",
                "\"utcTicks\"", "\"gameTime\"", "\"epochId\"", "\"eventSeq\"",
                "\"topologyRevision\"", "\"coverage\"", "\"coverageGap\"", "\"offlineFloors\"", "\"knownDupeBirthWorlds\""
            })
            {
                AssertTrue(json.Contains(key), $"sidecar JSON missing required field {key}");
            }

            // Roundtrip load
            AssertTrue(BarrierSidecarMeta.TryLoadSidecar(savPath, out var loaded) && loaded != null, "TryLoadSidecar must succeed");
            AssertEqual(meta.CheckpointId, loaded!.CheckpointId, "CheckpointId roundtrip");
            AssertEqual(meta.ColonyGuid, loaded.ColonyGuid, "ColonyGuid roundtrip");
            AssertEqual(meta.BranchId, loaded.BranchId, "BranchId roundtrip");
            AssertEqual(meta.BarrierReason, loaded.BarrierReason, "BarrierReason roundtrip");
            AssertEqual(meta.ActorPlayerKey, loaded.ActorPlayerKey, "ActorPlayerKey roundtrip");
            AssertEqual(2, loaded.AffectedWorldIds.Count, "AffectedWorldIds count");
            AssertEqual(meta.UtcTicks, loaded.UtcTicks, "UtcTicks roundtrip");
            AssertEqual(meta.EpochId, loaded.EpochId, "EpochId roundtrip");
            AssertEqual(meta.EventSeq, loaded.EventSeq, "EventSeq roundtrip");
            AssertEqual(meta.TopologyRevision, loaded.TopologyRevision, "TopologyRevision roundtrip");
            AssertEqual("Full", loaded.Coverage, "Coverage roundtrip");
            AssertEqual(639024960000000000L, loaded.OfflineFloors["guid:player-a"], "OfflineFloors roundtrip");
            AssertEqual(3, loaded.KnownDupeBirthWorlds[1002], "KnownDupeBirthWorlds roundtrip");

            // Defensive BOM-prefixed parse must also work
            AssertTrue(BarrierSidecarMeta.TryParseJson("\uFEFF" + json, out var bomLoaded) && bomLoaded != null && bomLoaded.EventSeq == 88,
                "BOM-prefixed sidecar JSON must parse cleanly");

            // Cleanup removes sidecars
            string stemPath = BarrierSidecarMeta.StemSidecarPathFor(savPath);
            File.WriteAllText(stemPath, json, BarrierSidecarMeta.Utf8NoBom);
            BarrierSidecarMeta.DeleteSidecars(savPath);
            AssertTrue(!File.Exists(sidecarPath) && !File.Exists(stemPath), "DeleteSidecars must remove both .sav.barrier.json and stem .barrier.json");
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    private static void UniverseLedgerModelBehavior()
    {
        var model = new UniverseLedgerModel();
        long t0 = new DateTime(2026, 12, 28, 14, 0, 0, DateTimeKind.Utc).Ticks;

        // Verified checkpoint recorded -> reusable within 30s if no conflicting mutation
        model.NoteVerifiedCheckpoint("/colony/oni_together_checkpoints/cp_auto_1.sav", t0);
        AssertTrue(model.CanReuseLastCheckpoint(t0 + TimeSpan.FromSeconds(15).Ticks), "must reuse within 30s without conflicting event");
        AssertTrue(model.CanReuseLastCheckpoint(t0 + TimeSpan.FromSeconds(30).Ticks), "must reuse right at 30s boundary");
        AssertTrue(!model.CanReuseLastCheckpoint(t0 + TimeSpan.FromSeconds(31).Ticks), "must not reuse after 30s");

        // OfflineFloor MUST NOT reuse a pre-disconnect checkpoint; normal disconnect must save fresh >= disconnectTicks.
        long tDisc = t0 + TimeSpan.FromSeconds(10).Ticks;
        var discEv = model.AppendNewEvent(LedgerEventKind.PlayerDisconnect, tDisc, 100.0,
            actorPlayerKey: "guid:p2", actorDisplayName: "P2", primaryWorldId: 2);
        AssertTrue(!model.CanReuseLastCheckpoint(tDisc, BarrierReason.OfflineFloor), "OfflineFloor must never reuse pre-disconnect checkpoint");
        AssertTrue(model.CanReuseLastCheckpoint(tDisc, BarrierReason.RocketLaunch), "other barriers may still reuse <30s verified checkpoint");

        // Fresh OfflineFloor checkpoint saved at tDisc+1s anchors filename and never moves floor backwards.
        long tFloorCp = tDisc + TimeSpan.FromSeconds(1).Ticks;
        model.AppendNewEvent(LedgerEventKind.BarrierCheckpoint, tFloorCp, 100.0,
            actorPlayerKey: "guid:p2", primaryWorldId: 2, checkpointFile: "cp_auto_floor_p2.sav", note: nameof(BarrierReason.OfflineFloor));
        AssertTrue(model.GetProtectedOfflineFloorFiles().Contains("cp_auto_floor_p2.sav"), "OfflineFloor checkpoint must be protected from auto-pruning");
        AssertEqual(tFloorCp, model.ActiveOfflineFloors["guid:p2"].UtcTicks, "fresh OfflineFloor must advance floor UtcTicks to checkpoint UtcTicks");

        // JSONL roundtrip with special characters
        var line = discEv.ToJsonLine();
        AssertTrue(UniverseLedgerEvent.TryParseJsonLine("\uFEFF" + line, out var parsed) && parsed != null, "JSONL line must roundtrip");
        AssertEqual(discEv.Seq, parsed!.Seq, "seq roundtrip");
        AssertEqual("guid:p2", parsed.ActorPlayerKey, "actor roundtrip");
        AssertEqual(2, parsed.PrimaryWorldId, "primaryWorldId roundtrip");

        // Conflicting mutation invalidates <30s reuse
        model.AppendNewEvent(LedgerEventKind.RocketLaunch, t0 + TimeSpan.FromSeconds(12).Ticks, 105.0,
            actorPlayerKey: "guid:p1", primaryWorldId: 0);
        AssertTrue(!model.CanReuseLastCheckpoint(t0 + TimeSpan.FromSeconds(13).Ticks), "conflicting event must disable <30s reuse");

        // CoverageGap recorded when VerifiedSave.Ready is false
        model.AppendNewEvent(LedgerEventKind.CoverageGap, t0 + TimeSpan.FromSeconds(20).Ticks, 110.0,
            actorPlayerKey: "guid:p1", primaryWorldId: 0, note: "CabinCreated:VerifiedSave.Ready=false", coverageGap: true);
        AssertTrue(model.HasCoverageGapForWorld(0, 100.0, t0), "world 0 must see post-checkpoint CoverageGap");
        AssertTrue(!model.HasCoverageGapForWorld(1, 100.0, t0), "unrelated world 1 must not see world-0-only CoverageGap");

        // Rotation threshold check
        AssertTrue(!UniverseLedgerModel.ShouldRotateLog(UniverseLedgerModel.DefaultRotateMaxBytes - 1), "below 4MB should not rotate");
        AssertTrue(UniverseLedgerModel.ShouldRotateLog(UniverseLedgerModel.DefaultRotateMaxBytes), "at 4MB should rotate");
    }

    private static void DupeBirthWorldProofAndFailClosed()
    {
        var model = new UniverseLedgerModel();
        long t0 = new DateTime(2026, 12, 28, 15, 0, 0, DateTimeKind.Utc).Ticks;

        // Pre-Stage1 unrecorded post-T0 dupe -> strictly FAIL CLOSED (false)!
        AssertTrue(!model.IsProvenBornInTargetWorld(9001, 0), "unrecorded post-T0 dupe must fail closed");

        // Stage 1 recorded DupePrinted on world 0 -> proven for world 0, false for world 1
        model.AppendNewEvent(LedgerEventKind.DupePrinted, t0, 500.0, actorPlayerKey: "guid:p1", primaryWorldId: 0, subjectId: 9001);
        AssertTrue(model.IsProvenBornInTargetWorld(9001, 0), "recorded DupePrinted must prove birth on world 0");
        AssertTrue(!model.IsProvenBornInTargetWorld(9001, 1), "dupe born on world 0 must NOT be proven for world 1");

        // Sidecar fallback when ledger hasn't seen the older dupe directly
        var sidecar = new BarrierSidecarMeta();
        sidecar.KnownDupeBirthWorlds[9002] = 2;
        AssertTrue(model.IsProvenBornInTargetWorld(9002, 2, sidecar), "sidecar birth proof must work for target world 2");
        AssertTrue(!model.IsProvenBornInTargetWorld(9002, 0, sidecar), "sidecar birth proof must reject wrong world 0");
    }

    private static void CrossEpochBoundaryDetection()
    {
        var model = new UniverseLedgerModel();
        long t0 = new DateTime(2026, 12, 28, 16, 0, 0, DateTimeKind.Utc).Ticks;

        // Normal rocket launch on world 0 is NOT a topology/claim cross-epoch block (Tier 2 supports same-epoch rockets).
        var launchEv = model.AppendNewEvent(LedgerEventKind.RocketLaunch, t0 + 1000, 100.0, primaryWorldId: 0);
        AssertTrue(!model.HasCrossEpochBoundaryForWorld(0, 90.0, t0, sinceEventSeq: 0), "normal RocketLaunch must not force Tier3 cross-epoch");

        // CabinCreated on world 0 after checkpoint seq=launchEv.Seq -> cross-epoch for world 0, NOT world 1!
        var cabinEv = model.AppendNewEvent(LedgerEventKind.CabinCreated, t0 + 2000, 105.0, primaryWorldId: 0, affectedWorldIds: new[] { 0, 5 });
        AssertTrue(model.HasCrossEpochBoundaryForWorld(0, 100.0, t0 + 1000, sinceEventSeq: launchEv.Seq), "CabinCreated after checkpoint must flag cross-epoch for world 0");
        AssertTrue(model.HasCrossEpochBoundaryForWorld(5, 100.0, t0 + 1000, sinceEventSeq: launchEv.Seq), "CabinCreated after checkpoint must flag cross-epoch for cabin world 5");
        AssertTrue(!model.HasCrossEpochBoundaryForWorld(1, 100.0, t0 + 1000, sinceEventSeq: launchEv.Seq), "unrelated world 1 must not be cross-epoch");

        // Checkpoint taken AT or AFTER cabinEv.Seq stays inside the new epoch!
        AssertTrue(!model.HasCrossEpochBoundaryForWorld(0, 105.0, t0 + 2000, sinceEventSeq: cabinEv.Seq), "checkpoint at/after CabinCreated must be same-epoch");
    }

    private static void CraftRosterA06Rules()
    {
        // Hot-join self-destruct: initial join roster omits ghost craft c42 (Grounded or InFlight, stackReady=true) -> retire immediately!
        AssertTrue(CraftRoster.ShouldRetireNow(42, CraftStatusCode.InFlight, previouslyKnownOrInitialJoinRoster: true, stillPresent: false, rosterCount: 1, stackReady: true, graceExpired: false),
            "departed InFlight craft on initial join roster must retire immediately");
        AssertTrue(CraftRoster.ShouldRetireNow(42, CraftStatusCode.Grounded, previouslyKnownOrInitialJoinRoster: true, stillPresent: false, rosterCount: 1, stackReady: true, graceExpired: false),
            "departed Grounded craft on initial join roster must retire immediately");

        // Transiently Launching/Landing or unsettled stack -> defer, do NOT retire prematurely
        AssertTrue(!CraftRoster.ShouldRetireNow(42, CraftStatusCode.Launching, previouslyKnownOrInitialJoinRoster: true, stillPresent: false, rosterCount: 1, stackReady: true, graceExpired: false),
            "Launching craft should defer retirement before grace expires");
        AssertTrue(CraftRoster.ShouldDeferRetire(42, CraftStatusCode.Launching, previouslyKnownOrInitialJoinRoster: true, stillPresent: false, rosterCount: 1, stackReady: true),
            "Launching departed craft must enter PendingRemovals");
        AssertTrue(CraftRoster.ShouldDeferRetire(42, CraftStatusCode.InFlight, previouslyKnownOrInitialJoinRoster: true, stillPresent: false, rosterCount: 1, stackReady: false),
            "unsettled stack departed craft must enter PendingRemovals");

        // Once grace expires and stack is ready -> retire
        AssertTrue(CraftRoster.ShouldRetireNow(42, CraftStatusCode.Landing, previouslyKnownOrInitialJoinRoster: true, stillPresent: false, rosterCount: 1, stackReady: true, graceExpired: true),
            "grace-expired departed craft must retire");

        // Still present on host -> never retire or defer
        AssertTrue(!CraftRoster.ShouldRetireNow(42, CraftStatusCode.InFlight, previouslyKnownOrInitialJoinRoster: true, stillPresent: true, rosterCount: 1, stackReady: true, graceExpired: true),
            "present craft must never retire");
        AssertTrue(!CraftRoster.ShouldDeferRetire(42, CraftStatusCode.Launching, previouslyKnownOrInitialJoinRoster: true, stillPresent: true, rosterCount: 1, stackReady: false),
            "present craft must never defer");
    }

    private static void Stage1SourceGuardrails()
    {
        // P40 wire enum QuickCheckpointKind must stay strictly 3 values (Auto=0, Manual=1, PreReload=2)
        var kinds = Enum.GetValues(typeof(QuickCheckpointKind)).Cast<QuickCheckpointKind>().ToArray();
        AssertEqual(3, kinds.Length, "QuickCheckpointKind must NOT gain new wire enum values in P40");
        AssertEqual(0, (int)QuickCheckpointKind.Auto, "Auto=0");
        AssertEqual(1, (int)QuickCheckpointKind.Manual, "Manual=1");
        AssertEqual(2, (int)QuickCheckpointKind.PreReload, "PreReload=2");

        string proto = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "Networking", "ProtocolCompatibility.cs")));
        AssertTrue(proto.Contains("CurrentProtocolVersion = 41;"), "ProtocolCompatibility.CurrentProtocolVersion must be 41");

        string handler = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "Networking", "Packets", "World", "Handlers", "InteractionAndDlcHandler.cs")));
        AssertTrue(handler.Contains("configHash == TemporalTearConsumeHash"), "A-09 TemporalTearConsumeHash must be in NeedsEchoToSender");

        if (TryFindRepoFile(Path.Combine("tools", "runtime-harness", "scenario_rocket.ps1"), out string scenarioPath))
        {
            string scenario = File.ReadAllText(scenarioPath);
            AssertTrue(scenario.Contains("$save -match '=> saved'"), "scenario_rocket.ps1 must match '=> saved'");
            AssertTrue(!scenario.Contains("$save -match '^saved'"), "scenario_rocket.ps1 must not retain broken '^saved' regex");
        }

        // Verify mid-OnSpawn / mid-OnCleanUp barrier saves are NEVER invoked inside RocketInteriorSync,
        // and pre-mutation cabin barriers are wired on Constructable.FinishConstruction & Deconstructable.OnCompleteWork.
        string interiorSync = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "Rockets", "RocketInteriorSync.cs")));
        AssertTrue(!interiorSync.Contains("SaveBarrierCheckpoint") && !interiorSync.Contains("OnCabinCreating") && !interiorSync.Contains("OnCabinDestroying"),
            "RocketInteriorSync must never save a barrier checkpoint mid-OnSpawn or mid-OnCleanUp");
        AssertTrue(interiorSync.Contains("RecordCabinCreated") && interiorSync.Contains("RecordCabinDestroyed"),
            "RocketInteriorSync must record CabinCreated/CabinDestroyed events");

        string rocketPatches = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "Rockets", "RocketSyncPatches.cs")));
        AssertTrue(rocketPatches.Contains("typeof(Constructable), \"FinishConstruction\"") && rocketPatches.Contains("PrepareCabinCreatedBarrier"),
            "RocketSyncPatches must hook Constructable.FinishConstruction for pre-mutation CabinCreated barrier");
        AssertTrue(rocketPatches.Contains("typeof(Deconstructable), \"OnCompleteWork\"") && rocketPatches.Contains("PrepareCabinDestroyedBarrier"),
            "RocketSyncPatches must hook Deconstructable.OnCompleteWork for pre-mutation CabinDestroyed barrier");
    }

    private static bool TryFindRepoFile(string relative, out string fullPath)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string path = Path.Combine(dir.FullName, relative);
            if (File.Exists(path))
            {
                fullPath = path;
                return true;
            }
        }
        fullPath = string.Empty;
        return false;
    }

    private static string FindRepoFile(string relative)
    {
        if (TryFindRepoFile(relative, out string path))
            return path;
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

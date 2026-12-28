#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Shared.ServerMode;
using Shared.SharedUniverse;

internal static class Stage2AModelAndGateTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("Stage2A Identity: 5-dim rocket identity, CabinGeneration bumps, B2 Docked<->InFlight domain switch", RocketIdentityAndCabinGeneration),
        ("Stage2A Identity (#106): OwnerPlayerKey preserved on A->B dock & CabinGeneration survives save/reload", OwnerPreservationAndCabinGenAcrossReload),
        ("Stage2A B3 Outpost: Exclusive -> Invite -> Accept -> CoOpOutpost -> Leave downgrade", CoOpOutpostMembershipLifecycle),
        ("Stage2A PauseReasons: Composable flags preserve Manual when AllMembersOffline clears", PauseReasonsFlagPreservation),
        ("Stage2A B6 Reconnect: CoOpOutpost first-member reconnect transitions AllMembersOffline -> Manual", CoOpFirstReconnectManualTransition),
        ("Stage2A B3 Lease: 5-min manual pause lease expiry & immediate release on pausing actor disconnect", CoOpManualPauseLeaseExpiryAndDisconnectRelease),
        ("Stage2A B5 Unmanned: RoboPilotModule in space follows owner pause without waking 0-player dedicated server", UnmannedSpaceRocketB5Rules),
        ("Stage2A FlightClock(RA): Monotonic flight clock and Class B only switch (zero Class C global shift)", FlightClockMonotonicAndClassBOnly),
        ("Stage2A CoSign: Online affected consensus, B4 OfflineFloor zero-loss bypass, non-host block, host emergency", RollbackCoSignModelRules),
        ("Stage2A Splice Gate: P40 hist + P41 live cross-schema splice REJECTED and escalated to Tier3", CrossSchemaP40P41SpliceGate),
        ("Stage2A Splice Model: UniverseAuthorityModel & FlightClockModel splice retains other worlds", AuthorityAndFlightClockModelSplice),
        ("Stage2A Guardrails: IsSplicingSave guard, schemaVersion at offset 0, SaveGame attach, P40 unchanged", Stage2ASourceGuardrails),
    };

    private static void RocketIdentityAndCabinGeneration()
    {
        var model = new UniverseAuthorityModel();

        // Register rocket built on Home A (w0)
        var r = model.RegisterOrUpdateRocket("guid-r1", craftNetId: 101, cabinWorldId: 16, originWorldKey: "w0",
            ownerPlayerKey: "guid:A", domainKind: RocketDomainKind.DockedOnWorld, dockedWorldId: 0, isUnmannedRoboPilot: false);
        AssertEqual("guid-r1", r.RocketGuid, "RocketGuid preserved");
        AssertEqual("w0", r.OriginWorldKey, "OriginWorldKey set");
        AssertEqual(1, r.CabinGeneration, "initial CabinGeneration=1");
        AssertEqual(RocketDomainKind.DockedOnWorld, r.DomainKind, "initially docked");
        AssertEqual(0, r.DockedWorldId, "docked on w0");

        // B2: Launch switches immediately to InFlight; OriginWorldKey & OwnerPlayerKey stay intact!
        model.OnRocketLaunched("guid-r1", 101, 16);
        AssertEqual(RocketDomainKind.InFlight, r.DomainKind, "Launch switches DomainKind to InFlight");
        AssertEqual(-1, r.DockedWorldId, "InFlight clears DockedWorldId");
        AssertEqual("w0", r.OriginWorldKey, "OriginWorldKey immutable across launch");
        AssertEqual("guid:A", r.OwnerPlayerKey, "OwnerPlayerKey immutable across launch");

        // B2: Land on B (w1) -> DockedOnWorld(w1), obeys B's pause domain; OriginWorldKey STILL w0!
        model.OnRocketLanded("guid-r1", 101, 16, destinationWorldId: 1);
        AssertEqual(RocketDomainKind.DockedOnWorld, r.DomainKind, "Land switches DomainKind to DockedOnWorld");
        AssertEqual(1, r.DockedWorldId, "DockedWorldId updated to destination w1");
        AssertEqual("w0", r.OriginWorldKey, "OriginWorldKey still w0 after landing on B");
        AssertEqual("guid:B", model.ResolveEffectivePauseOwner(101, 16, w => w == 1 ? "guid:B" : "guid:A"),
            "B2: docked rocket obeys docked planet B's pause domain");

        // Cabin destroyed & rebuilt (even reusing the exact same WorldId slot 16!) -> CabinGeneration bumps 1 -> 2!
        AssertTrue(model.OnCabinDestroyed(16, out var detached) && detached != null && detached.CabinWorldId == -1,
            "OnCabinDestroyed detaches cabin slot");
        var rebuilt = model.OnCabinCreated("guid-r1", 101, newCabinWorldId: 16);
        AssertTrue(rebuilt != null, "OnCabinCreated updates existing rocket");
        AssertEqual(2, rebuilt!.CabinGeneration, "rebuilding cabin on same slot 16 must bump CabinGeneration to 2");

        // SaveData roundtrip preserves all 5 dimensions
        var restored = new UniverseAuthorityModel();
        restored.Restore(model.Capture());
        AssertTrue(restored.TryGetRocketByGuid("guid-r1", out var r2) && r2 != null, "Restore finds RocketGuid");
        AssertEqual(2, r2!.CabinGeneration, "CabinGeneration roundtrip");
        AssertEqual("w0", r2.OriginWorldKey, "OriginWorldKey roundtrip");
        AssertEqual(1, r2.DockedWorldId, "DockedWorldId roundtrip");
    }

    private static void OwnerPreservationAndCabinGenAcrossReload()
    {
        var model = new UniverseAuthorityModel();

        // 3a: Rocket owned by A (w0) docks on B (w1) and syncs with fallback ownerPlayerKey="guid:B".
        // OwnerPlayerKey MUST remain "guid:A" (no ownership theft on A->B dock!).
        var r = model.RegisterOrUpdateRocket("guid-a-ship", craftNetId: 301, cabinWorldId: 18, originWorldKey: "w0",
            ownerPlayerKey: "guid:A", domainKind: RocketDomainKind.DockedOnWorld, dockedWorldId: 0, isUnmannedRoboPilot: false);
        AssertEqual("guid:A", r.OwnerPlayerKey, "initial owner A");
        AssertEqual(1, r.CabinGeneration, "initial generation 1");

        model.RegisterOrUpdateRocket("guid-a-ship", craftNetId: 301, cabinWorldId: 18, originWorldKey: "w1",
            ownerPlayerKey: "guid:B", domainKind: RocketDomainKind.DockedOnWorld, dockedWorldId: 1, isUnmannedRoboPilot: false);
        AssertEqual("guid:A", r.OwnerPlayerKey, "docking on B MUST NOT steal OwnerPlayerKey from A");
        AssertEqual("w0", r.OriginWorldKey, "docking on B MUST NOT overwrite OriginWorldKey");
        AssertEqual(1, r.DockedWorldId, "physical DockedWorldId updated to B (w1)");

        // Explicit transfer still works when requested intentionally
        AssertTrue(model.TransferRocketOwner("guid-a-ship", "guid:B"), "explicit TransferRocketOwner succeeds");
        AssertEqual("guid:B", r.OwnerPlayerKey, "explicit transfer updates OwnerPlayerKey");

        // 3b: Destroy cabin -> SAVE & RELOAD (Capture() -> Restore()) -> rebuild cabin on SAME slot 18 -> CabinGeneration MUST bump 1 -> 2!
        AssertTrue(model.OnCabinDestroyed(18, out var afterDestroy) && afterDestroy != null, "cabin destroyed");
        AssertEqual(-1, afterDestroy!.CabinWorldId, "CabinWorldId detached to -1");
        AssertEqual(1, afterDestroy.CabinGeneration, "CabinGeneration stays 1 after destroy");

        var saved = model.Capture();
        var reloaded = new UniverseAuthorityModel();
        reloaded.Restore(saved);
        AssertTrue(reloaded.TryGetRocketByGuid("guid-a-ship", out var rReloaded) && rReloaded != null, "rocket survived reload");
        AssertEqual(-1, rReloaded!.CabinWorldId, "detached CabinWorldId=-1 survived reload");
        AssertEqual(1, rReloaded.CabinGeneration, "CabinGeneration=1 survived reload");

        var rebuilt = reloaded.OnCabinCreated("guid-a-ship", 301, newCabinWorldId: 18);
        AssertTrue(rebuilt != null, "OnCabinCreated after reload succeeded");
        AssertEqual(2, rebuilt!.CabinGeneration, "rebuilding cabin on same slot 18 after save/reload MUST bump CabinGeneration to 2");

        // Unmanned rocket starts at CabinGeneration=0; adding a cabin for the first time bumps 0 -> 1.
        var robo = reloaded.RegisterOrUpdateRocket("guid-robo", craftNetId: 302, cabinWorldId: -1, originWorldKey: "w0",
            ownerPlayerKey: "guid:A", domainKind: RocketDomainKind.DockedOnWorld, dockedWorldId: 0, isUnmannedRoboPilot: true);
        AssertEqual(0, robo.CabinGeneration, "cabinless unmanned rocket starts at CabinGeneration=0");
        reloaded.OnCabinCreated("guid-robo", 302, newCabinWorldId: 19);
        AssertEqual(1, robo.CabinGeneration, "first cabin attached bumps 0 -> 1");
    }

    private static void CoOpOutpostMembershipLifecycle()
    {
        var model = new UniverseAuthorityModel();

        // A claims C (w2) as ExclusiveOutpost
        AssertTrue(model.ClaimExclusiveOutpost(2, "guid:A", out _), "A claims w2");
        AssertTrue(model.TryGetOutpost(2, out var c) && c != null && c.Mode == OutpostMode.ExclusiveOutpost, "w2 is ExclusiveOutpost");
        AssertTrue(model.CanControlOutpostPause(2, "guid:A", isHost: false), "A can pause ExclusiveOutpost");
        AssertTrue(!model.CanControlOutpostPause(2, "guid:B", isHost: false), "B cannot pause before joining CoOpOutpost");

        // Non-member B cannot invite C; A invites B; B accepts -> upgrades to CoOpOutpost!
        AssertTrue(!model.InviteToCoOpOutpost(2, "guid:B", "guid:C", isHost: false, out _), "non-member cannot invite");
        AssertTrue(model.InviteToCoOpOutpost(2, "guid:A", "guid:B", isHost: false, out _), "A invites B");
        AssertTrue(model.AcceptCoOpInvite(2, "guid:B", out _), "B accepts invite");
        AssertEqual(OutpostMode.CoOpOutpost, c!.Mode, "accepting invite upgrades to CoOpOutpost");
        AssertTrue(model.CanControlOutpostPause(2, "guid:B", isHost: false), "B can now control CoOpOutpost pause");

        // A leaves -> downgrades cleanly to ExclusiveOutpost(B); B leaves -> PublicFrontier!
        AssertTrue(model.LeaveOutpost(2, "guid:A", isHost: false, out _), "A leaves CoOpOutpost");
        AssertEqual(OutpostMode.ExclusiveOutpost, c.Mode, "1 member remaining downgrades to ExclusiveOutpost");
        AssertEqual("guid:B", c.PrimaryOwnerKey, "remaining member B becomes PrimaryOwnerKey");

        AssertTrue(model.LeaveOutpost(2, "guid:B", isHost: false, out _), "B leaves ExclusiveOutpost");
        AssertEqual(OutpostMode.PublicFrontier, c.Mode, "0 members downgrades to PublicFrontier");
        AssertEqual(string.Empty, c.PrimaryOwnerKey, "PublicFrontier has empty owner");
    }

    private static void PauseReasonsFlagPreservation()
    {
        var model = new UniverseAuthorityModel();
        long t0 = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc).Ticks;

        model.ClaimExclusiveOutpost(2, "guid:A", out _);
        AssertTrue(model.ApplyManualPause(2, "guid:A", isHost: false, t0, out _), "A applies Manual pause");
        model.SetLockFlag(2, PauseReasons.HostLock, true);

        // A disconnects -> AllMembersOffline added WITHOUT clearing Manual or HostLock!
        var delta = model.OnMemberDisconnected("guid:A", Array.Empty<string>(), t0 + 1000);
        AssertTrue(delta.NewlyFrozenWorldIds.Contains(2), "w2 freezes when all members offline");
        AssertTrue(model.TryGetOutpost(2, out var rec) && rec != null, "outpost exists");
        AssertTrue((rec!.PauseFlags & PauseReasons.Manual) != 0, "Manual preserved on disconnect");
        AssertTrue((rec.PauseFlags & PauseReasons.AllMembersOffline) != 0, "AllMembersOffline set");
        AssertTrue((rec.PauseFlags & PauseReasons.HostLock) != 0, "HostLock preserved");

        // A reconnects -> AllMembersOffline clears, Manual and HostLock BOTH preserved!
        var transitions = model.OnMemberReconnected("guid:A", t0 + 2000);
        AssertEqual(1, transitions.Count, "reconnect emits transition");
        AssertTrue((rec.PauseFlags & PauseReasons.AllMembersOffline) == 0, "AllMembersOffline cleared");
        AssertTrue((rec.PauseFlags & PauseReasons.Manual) != 0, "clearing AllMembersOffline NEVER clears Manual");
        AssertTrue((rec.PauseFlags & PauseReasons.HostLock) != 0, "HostLock still preserved");

        // Non-host cannot resume while HostLock is active; Host clears HostLock cleanly.
        AssertTrue(!model.ApplyManualResume(2, "guid:A", isHost: false, out _), "non-host blocked by HostLock");
        AssertTrue(model.ApplyManualResume(2, "guid:host", isHost: true, out _), "host clears HostLock + Manual");
        AssertEqual(PauseReasons.None, rec.PauseFlags, "all pause flags cleared after host resume");
    }

    private static void CoOpFirstReconnectManualTransition()
    {
        var model = new UniverseAuthorityModel();
        long t0 = new DateTime(2026, 12, 28, 11, 0, 0, DateTimeKind.Utc).Ticks;

        model.ClaimExclusiveOutpost(3, "guid:A", out _);
        model.InviteToCoOpOutpost(3, "guid:A", "guid:B", isHost: false, out _);
        model.AcceptCoOpInvite(3, "guid:B", out _);

        // A disconnects while B is online -> w3 does NOT freeze!
        var d1 = model.OnMemberDisconnected("guid:A", new[] { "guid:B" }, t0);
        AssertEqual(0, d1.NewlyFrozenWorldIds.Count, "CoOpOutpost must stay running while B is online");
        AssertTrue(!model.Outposts[3].IsPaused, "w3 still running");

        // Now B disconnects too -> ALL members offline -> w3 freezes with AllMembersOffline!
        var d2 = model.OnMemberDisconnected("guid:B", Array.Empty<string>(), t0 + TimeSpan.FromMinutes(1).Ticks);
        AssertTrue(d2.NewlyFrozenWorldIds.Contains(3), "w3 freezes once last member B disconnects");
        AssertEqual(PauseReasons.AllMembersOffline, model.Outposts[3].PauseFlags, "w3 paused solely by AllMembersOffline");

        // B6 (LOCKED): First member (A) reconnects -> AllMembersOffline clears AND Manual is atomically added!
        long tRe = t0 + TimeSpan.FromMinutes(10).Ticks;
        var transitions = model.OnMemberReconnected("guid:A", tRe);
        AssertEqual(1, transitions.Count, "B6 emits 1 reconnect transition");
        AssertTrue(transitions[0].ClearedAllMembersOffline, "AllMembersOffline cleared");
        AssertTrue(transitions[0].FirstReconnectManualTransition, "FirstReconnectManualTransition must be true so host notifies A");
        AssertEqual(PauseReasons.Manual, model.Outposts[3].PauseFlags, "w3 is now held in Manual pause until A presses Space");
        AssertEqual("guid:A", model.Outposts[3].ManualPauseActorKey, "A owns the transitional Manual pause lease");

        // Second member (B) reconnects while A still hasn't pressed Space -> no second FirstReconnectManualTransition!
        var secondTransitions = model.OnMemberReconnected("guid:B", tRe + TimeSpan.FromSeconds(30).Ticks);
        AssertEqual(0, secondTransitions.Count, "second reconnect does not re-trigger AllMembersOffline transition");
        AssertEqual(PauseReasons.Manual, model.Outposts[3].PauseFlags, "Manual pause preserved until someone resumes");
    }

    private static void CoOpManualPauseLeaseExpiryAndDisconnectRelease()
    {
        var model = new UniverseAuthorityModel();
        long t0 = new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc).Ticks;

        model.ClaimExclusiveOutpost(4, "guid:A", out _);
        model.InviteToCoOpOutpost(4, "guid:A", "guid:B", isHost: false, out _);
        model.AcceptCoOpInvite(4, "guid:B", out _);

        // 1. A manually pauses CoOpOutpost w4 -> 5-minute (300s) lease starts.
        AssertTrue(model.ApplyManualPause(4, "guid:A", isHost: false, t0, out _), "A pauses w4");
        AssertTrue((model.Outposts[4].PauseFlags & PauseReasons.Manual) != 0, "Manual flag active");
        AssertEqual(0, model.TickManualPauseLeases(t0 + TimeSpan.FromSeconds(299).Ticks).Count, "lease does not expire at 299s");

        // At 300s -> lease expires automatically and clears Manual!
        var expired = model.TickManualPauseLeases(t0 + TimeSpan.FromSeconds(300).Ticks);
        AssertTrue(expired.Contains(4), "lease expires at 300s");
        AssertEqual(PauseReasons.None, model.Outposts[4].PauseFlags, "Manual cleared on lease expiry");

        // 2. Lease expiry MUST NOT clear SwapLock / HostLock / AllMembersOffline!
        AssertTrue(model.ApplyManualPause(4, "guid:A", isHost: false, t0, out _), "A re-pauses w4");
        model.SetLockFlag(4, PauseReasons.SwapLock, true);
        var expWithLock = model.TickManualPauseLeases(t0 + TimeSpan.FromSeconds(301).Ticks);
        AssertTrue(expWithLock.Contains(4), "Manual lease expires");
        AssertEqual(PauseReasons.SwapLock, model.Outposts[4].PauseFlags, "SwapLock must remain intact after Manual lease expiry");
        model.SetLockFlag(4, PauseReasons.SwapLock, false);

        // 3. Pausing actor A disconnects while B is STILL online -> Manual lease releases IMMEDIATELY!
        AssertTrue(model.ApplyManualPause(4, "guid:A", isHost: false, t0, out _), "A pauses w4");
        var discDelta = model.OnMemberDisconnected("guid:A", new[] { "guid:B" }, t0 + TimeSpan.FromSeconds(10).Ticks);
        AssertTrue(discDelta.ManualLeaseReleasedWorldIds.Contains(4), "pausing actor disconnect releases CoOp Manual lease immediately");
        AssertEqual(PauseReasons.None, model.Outposts[4].PauseFlags, "B can continue playing unblocked");

        // 4. (#106 fix 2a/2d): HostLock MUST be preserved across BOTH non-host resume AND pausing actor disconnect!
        AssertTrue(model.ApplyManualPause(4, "guid:A", isHost: false, t0, out _), "A pauses w4");
        model.SetLockFlag(4, PauseReasons.HostLock, true);
        AssertTrue(!model.ApplyManualResume(4, "guid:B", isHost: false, out _), "non-host co-op member B cannot clear HostLock");
        AssertTrue((model.Outposts[4].PauseFlags & PauseReasons.HostLock) != 0, "HostLock still set after rejected non-host resume");
        var discWithHostLock = model.OnMemberDisconnected("guid:A", new[] { "guid:B" }, t0 + TimeSpan.FromSeconds(15).Ticks);
        AssertTrue(discWithHostLock.ManualLeaseReleasedWorldIds.Contains(4), "Manual lease cleared on A disconnect");
        AssertEqual(PauseReasons.HostLock, model.Outposts[4].PauseFlags, "HostLock remains set after A disconnect");
        AssertTrue(model.Outposts[4].IsPaused, "Outpost stays paused due to HostLock");
        AssertTrue(model.ApplyManualResume(4, "guid:host", isHost: true, out _), "Host can clear HostLock");
        AssertEqual(PauseReasons.None, model.Outposts[4].PauseFlags, "Host clears HostLock cleanly");
    }

    private static void UnmannedSpaceRocketB5Rules()
    {
        var model = new UniverseAuthorityModel();

        // Unmanned RoboPilotModule rocket in space follows OwnerPlayerKey (B5)
        var robo = model.RegisterOrUpdateRocket("guid-robo-1", craftNetId: 777, cabinWorldId: -1, originWorldKey: "w0",
            ownerPlayerKey: "guid:A", domainKind: RocketDomainKind.InFlight, dockedWorldId: -1, isUnmannedRoboPilot: true);
        AssertTrue(robo.IsUnmannedRoboPilot, "marked as unmanned RoboPilotModule");
        AssertTrue(UniverseAuthorityModel.ShouldSpaceRocketFollowOwnerPause(robo),
            "B5: unmanned RoboPilotModule in space MUST follow OwnerPlayerKey pause/freeze/resume");
        AssertEqual("guid:A", model.ResolveEffectivePauseOwner(777, -1), "unmanned rocket resolves OwnerPlayerKey");

        // Docked unmanned rocket obeys docked planet B (B2)
        model.OnRocketLanded("guid-robo-1", 777, -1, destinationWorldId: 1);
        AssertTrue(!UniverseAuthorityModel.ShouldSpaceRocketFollowOwnerPause(robo), "docked rocket does not use space pause rule");
        AssertEqual("guid:B", model.ResolveEffectivePauseOwner(777, -1, w => w == 1 ? "guid:B" : "guid:A"),
            "B2: docked unmanned rocket obeys docked planet B");

        // DedicatedTimelinePolicy B5: unmanned rocket NEVER wakes a 0-player dedicated server!
        AssertTrue(!DedicatedTimelinePolicy.ShouldUnmannedSpaceRocketRun(isDedicatedServer: true, onlineRemotePlayerCount: 0, ownerOfflineOrPaused: false),
            "0-player dedicated server must NEVER be woken by unmanned space rocket");
        AssertTrue(!DedicatedTimelinePolicy.ShouldUnmannedSpaceRocketRun(isDedicatedServer: true, onlineRemotePlayerCount: 2, ownerOfflineOrPaused: true),
            "B5: unmanned rocket pauses when its owner is offline/paused");
        AssertTrue(DedicatedTimelinePolicy.ShouldUnmannedSpaceRocketRun(isDedicatedServer: true, onlineRemotePlayerCount: 2, ownerOfflineOrPaused: false),
            "B5: unmanned rocket runs when server has players and owner is online & unpaused");

        // Double-check IsAllFrozen still pauses 0-player dedicated server even if a rocket is flying!
        var tl = new WorldTimelineModel();
        tl.EnsureWorlds(new[] { 0 }, 100.0);
        AssertTrue(DedicatedTimelinePolicy.IsAllFrozen(tl, new[] { 0 }, new[] { 0 }, Array.Empty<int>(),
            hasFlyingRocketInterior: true, isDedicatedServer: true, onlineRemotePlayerCount: 0),
            "0-player dedicated server must always be allFrozen");
    }

    private static void FlightClockMonotonicAndClassBOnly()
    {
        var clocks = new FlightClockModel();

        // Planet A is at C739 (443,400s), Global GameClock is C1062 (637,200s), Planet B is at C900 (540,000s)!
        double planetAActive = 739.0 * 600.0 + 120.0; // C739 + 120s
        double planetBActive = 900.0 * 600.0 + 45.0;  // C900 + 45s

        // Launch from A -> FlightClock(RA) inherits A's ActiveSeconds (NOT global C1062!), ClassCGlobalShiftSeconds == 0!
        var launchTr = clocks.OnLaunch("guid-r1", cabinWorldId: 16, departurePlanetActiveSeconds: planetAActive);
        AssertTrue(launchTr.RequiresResetBaselines, "Launch must request Class B ResetBaselines");
        AssertEqual(0.0, launchTr.ClassCGlobalShiftSeconds, "#70/#74: Launch MUST NEVER shift Class C global timestamps");
        AssertTrue(clocks.TryGetActiveSecondsByCabin(16, out double tAtLaunch), "FlightClock active for cabin 16");
        AssertEqual(planetAActive, tAtLaunch, "FlightClock starts at departure planet A's ActiveSeconds (C739 + 120s)");
        AssertEqual(739, WorldClockMath.GetCycleIndex(tAtLaunch), "crew stays on C739 instead of jumping to global C1062");

        // Monotonic advance while unpaused; frozen while paused!
        clocks.Tick(150.0, _ => false);
        AssertTrue(clocks.TryGetActiveSecondsByCabin(16, out double tAfterFlight), "FlightClock still active");
        AssertEqual(planetAActive + 150.0, tAfterFlight, "FlightClock advances monotonically while unpaused");

        clocks.Tick(90.0, _ => true);
        AssertTrue(clocks.TryGetActiveSecondsByCabin(16, out double tAfterPause), "FlightClock still active while paused");
        AssertEqual(planetAActive + 150.0, tAfterPause, "FlightClock holds steady while paused");

        // Land on B (C900) -> switches cleanly to B's Class B phase with ResetBaselines and ZERO Class C shift!
        var landTr = clocks.OnLand("guid-r1", cabinWorldId: 16, destinationPlanetActiveSeconds: planetBActive);
        AssertTrue(landTr.RequiresResetBaselines, "Land must request Class B ResetBaselines");
        AssertEqual(0.0, landTr.ClassCGlobalShiftSeconds, "#70/#74: Land MUST NEVER shift Class C global timestamps by cycle skew");
        AssertEqual(planetBActive, landTr.EffectivePhaseSeconds, "Land transitions Class B phase to destination planet B");
        AssertTrue(!clocks.TryGetActiveSecondsByCabin(16, out _), "Docked cabin no longer uses active FlightClock");
    }

    private static void RollbackCoSignModelRules()
    {
        var cosign = new RollbackCoSignModel();
        long t0 = new DateTime(2026, 12, 28, 14, 0, 0, DateTimeKind.Utc).Ticks;
        long floorOfflineDave = t0 + TimeSpan.FromMinutes(10).Ticks;
        long targetSafe = t0 + TimeSpan.FromMinutes(15).Ticks;
        long targetUnsafe = t0 + TimeSpan.FromMinutes(5).Ticks;

        var offlineFloors = new List<OfflinePlayerFloor>
        {
            new OfflinePlayerFloor { PlayerKey = "guid:dave", DisplayName = "Dave", OfflineFloorUtcTicks = floorOfflineDave, CheckpointFileName = "cp_floor_dave.sav" },
        };
        var impacts = new List<CoSignPlayerImpact>
        {
            new CoSignPlayerImpact { PlayerKey = "guid:alice", DisplayName = "Alice", IsOnline = true, LostActiveSeconds = 120.0, WorldIds = new List<int> { 0 } },
            new CoSignPlayerImpact { PlayerKey = "guid:bob", DisplayName = "Bob", IsOnline = true, LostActiveSeconds = 95.0, WorldIds = new List<int> { 1 } },
            new CoSignPlayerImpact { PlayerKey = "guid:carol", DisplayName = "Carol", IsOnline = true, LostActiveSeconds = 0.0, WorldIds = new List<int> { 2 } },
            new CoSignPlayerImpact { PlayerKey = "guid:dave", DisplayName = "Dave", IsOnline = false, LostActiveSeconds = 0.0, WorldIds = new List<int> { 3 } },
        };

        // 1. Safe target (>= Dave's OfflineFloor): Dave (offline) and Carol (0 loss) need NO co-sign; ONLY Bob must approve Alice's request!
        var s1 = cosign.CreateSession("prev-1", "cp_safe.sav", "guid:alice", isHost: false, isHostEmergencyOverride: false,
            targetSafe, t0 + TimeSpan.FromMinutes(20).Ticks, offlineFloors, impacts);
        AssertEqual(CoSignStatus.Pending, s1.Status, "session waits for affected online player Bob");
        AssertEqual(1, s1.RequiredApproverKeys.Count, "only Bob needs to approve (Dave covered by OfflineFloor, Carol unaffected)");
        AssertEqual("guid:bob", s1.RequiredApproverKeys[0], "Bob is required approver");
        AssertTrue(!cosign.CanExecute("prev-1", t0 + TimeSpan.FromMinutes(20).Ticks, out _), "cannot execute before Bob approves");

        AssertTrue(cosign.SubmitVote("prev-1", "guid:bob", approve: true, t0 + TimeSpan.FromMinutes(20).Ticks, out _), "Bob approves");
        AssertEqual(CoSignStatus.Approved, s1.Status, "consensus reached");
        AssertTrue(cosign.CanExecute("prev-1", t0 + TimeSpan.FromMinutes(20).Ticks, out _), "approved session can execute");

        // 2. Non-host requesting target BEFORE Dave's OfflineFloor -> BlockedByOfflineFloor immediately!
        var s2 = cosign.CreateSession("prev-2", "cp_unsafe.sav", "guid:alice", isHost: false, isHostEmergencyOverride: false,
            targetUnsafe, t0 + TimeSpan.FromMinutes(20).Ticks, offlineFloors, impacts);
        AssertEqual(CoSignStatus.BlockedByOfflineFloor, s2.Status, "non-host violating OfflineFloor must be blocked");
        AssertTrue(!cosign.CanExecute("prev-2", t0 + TimeSpan.FromMinutes(20).Ticks, out _), "blocked session cannot execute");

        // 3. Host emergency override -> Approved with explicit HostEmergencyWarning!
        var s3 = cosign.CreateSession("prev-3", "cp_unsafe.sav", "guid:host", isHost: true, isHostEmergencyOverride: true,
            targetUnsafe, t0 + TimeSpan.FromMinutes(20).Ticks, offlineFloors, impacts);
        AssertEqual(CoSignStatus.Approved, s3.Status, "host emergency override is approved");
        AssertTrue(s3.OfflineFloorResult.RequiresHostEmergencyWarning && s3.StatusReason.Contains("Dave"),
            "host emergency override carries explicit Dave warning");

        // 4. Online player decline + timeout expiry
        var s4 = cosign.CreateSession("prev-4", "cp_safe.sav", "guid:alice", isHost: false, isHostEmergencyOverride: false,
            targetSafe, t0 + TimeSpan.FromMinutes(20).Ticks, offlineFloors, impacts);
        AssertTrue(cosign.SubmitVote("prev-4", "guid:bob", approve: false, t0 + TimeSpan.FromMinutes(20).Ticks, out _, "我在忙着修管道"), "Bob declines");
        AssertEqual(CoSignStatus.Declined, s4.Status, "decline marks session Declined");

        var s5 = cosign.CreateSession("prev-5", "cp_safe.sav", "guid:alice", isHost: false, isHostEmergencyOverride: false,
            targetSafe, t0 + TimeSpan.FromMinutes(20).Ticks, offlineFloors, impacts, timeoutSeconds: 30.0);
        AssertTrue(!cosign.CanExecute("prev-5", t0 + TimeSpan.FromMinutes(21).Ticks, out _), "expired session cannot execute");
        AssertEqual(CoSignStatus.Expired, s5.Status, "expired session transitions to Expired");
    }

    private static void CrossSchemaP40P41SpliceGate()
    {
        SaveFileDocument MakeDoc(int? authoritySchemaVersion)
        {
            var sg = new SaveLoadRootRecord { PrefabTag = "SaveGame" };
            sg.Components.Add(new SaveComponentBlob
            {
                TypeName = "ONI_Together.SharedUniverse.WorldTimelineState",
                RawBytes = BitConverter.GetBytes(1),
            });
            if (authoritySchemaVersion.HasValue)
            {
                sg.Components.Add(new SaveComponentBlob
                {
                    TypeName = SingleWorldSaveSplicer.UniverseAuthorityComponentName,
                    RawBytes = BitConverter.GetBytes(authoritySchemaVersion.Value),
                });
            }
            return new SaveFileDocument
            {
                SimSave = new SimSaveSection { SimWidth = 10, SimHeight = 10 },
                Ksav = new KsavSection
                {
                    Groups = new List<KsavPrefabGroup>
                    {
                        new KsavPrefabGroup
                        {
                            PrefabTag = "SaveGame",
                            Records = new List<SaveLoadRootRecord> { sg },
                        },
                    },
                },
            };
        }

        var p40Hist = MakeDoc(authoritySchemaVersion: null);
        var p41Live = MakeDoc(authoritySchemaVersion: 1);
        var p41HistV1 = MakeDoc(authoritySchemaVersion: 1);
        var p41HistV2 = MakeDoc(authoritySchemaVersion: 2);

        // P41 live + P40 hist -> MUST REJECT (even with requireBothPresent=false!)
        AssertTrue(!SingleWorldSaveSplicer.CheckAuthoritySchemaCompatibleForSplice(p41Live, p40Hist, requireBothPresent: false, out string? err1),
            "P41 live + P40 hist must fail cross-schema gate");
        AssertTrue(!string.IsNullOrEmpty(err1) && err1!.Contains("Tier 3"), $"error should direct to Tier 3: {err1}");

        // SpliceDocuments itself MUST reject P41 live + P40 hist immediately!
        var spliceRes = SingleWorldSaveSplicer.SpliceDocuments(p41Live, p40Hist, new SingleWorldSpliceOptions
        {
            TargetWorld = new WorldRect(0, 0, 0, 8, 8),
        });
        AssertTrue(!spliceRes.Success && spliceRes.Error.Contains("UniverseAuthorityStateV1"),
            $"SpliceDocuments must refuse P40<->P41 cross-schema splice, got: {spliceRes.Error}");

        // P41 live (v1) + P41 hist (v2) -> MUST REJECT!
        AssertTrue(!SingleWorldSaveSplicer.CheckAuthoritySchemaCompatibleForSplice(p41Live, p41HistV2, requireBothPresent: true, out _),
            "v1 vs v2 schema version mismatch must fail gate");

        // P40 live + P40 hist with requireBothPresent=true -> MUST REJECT (runtime enforces v1!)
        AssertTrue(!SingleWorldSaveSplicer.CheckAuthoritySchemaCompatibleForSplice(p40Hist, p40Hist, requireBothPresent: true, out _),
            "requireBothPresent=true must reject when both lack UniverseAuthorityStateV1");

        // P41 live (v1) + P41 hist (v1) -> PASS!
        AssertTrue(SingleWorldSaveSplicer.CheckAuthoritySchemaCompatibleForSplice(p41Live, p41HistV1, requireBothPresent: true, out string? okErr) && okErr == null,
            "matching v1 live + v1 hist must pass cross-schema gate");

        // RollbackPlanner with HasAuthoritySchemaMismatch=true escalates cleanly to Tier 3 Full Universe!
        var plan = RollbackPlanner.Plan(new RollbackPlanRequest
        {
            TargetWorldId = 0,
            RequesterKey = "guid:A",
            TargetWorldOwnerKey = "guid:A",
            IsClaimableHomeWorld = true,
            HasAuthoritySchemaMismatch = true,
            AuthoritySchemaMismatchReason = err1!,
        });
        AssertEqual(RollbackTier.Tier3FullUniverse, plan.Tier, "cross-schema mismatch must escalate to Tier3FullUniverse");
        AssertTrue(plan.Reason.Contains("Tier 3") || plan.Reason.Contains("P40"), $"reason should explain cross-schema downgrade: {plan.Reason}");
    }

    private static void AuthorityAndFlightClockModelSplice()
    {
        var live = new UniverseAuthorityModel();
        live.ClaimExclusiveOutpost(2, "guid:B", out _);
        live.InviteToCoOpOutpost(2, "guid:B", "guid:C", isHost: false, out _);
        live.AcceptCoOpInvite(2, "guid:C", out _);
        live.RegisterOrUpdateRocket("r-live-w0", 10, 16, "w0", "guid:A", RocketDomainKind.DockedOnWorld, 0, false);
        live.RegisterOrUpdateRocket("r-live-w1", 20, 17, "w1", "guid:B", RocketDomainKind.DockedOnWorld, 1, false);

        var hist = new UniverseAuthorityModel();
        hist.ClaimExclusiveOutpost(2, "guid:B", out _); // older state of non-target w2 (MUST NOT overwrite live!)
        hist.RegisterOrUpdateRocket("r-hist-w0", 10, 16, "w0", "guid:A", RocketDomainKind.DockedOnWorld, 0, false);
        hist.RegisterOrUpdateRocket("r-hist-w1-old", 20, 17, "w1", "guid:B", RocketDomainKind.DockedOnWorld, 1, false);

        // Splice target worlds { 0, 16 }: w0's rocket comes from hist, while w1's rocket & w2's CoOpOutpost stay from live!
        var spliced = UniverseAuthorityModel.SpliceForWorlds(live, hist, new[] { 0, 16 });
        AssertTrue(spliced.TryGetRocketByGuid("r-hist-w0", out _), "target w0 rocket restored from hist");
        AssertTrue(!spliced.TryGetRocketByGuid("r-live-w0", out _), "live w0 rocket replaced");
        AssertTrue(spliced.TryGetRocketByGuid("r-live-w1", out _), "non-target w1 rocket kept from live");
        AssertTrue(!spliced.TryGetRocketByGuid("r-hist-w1-old", out _), "old non-target w1 rocket not restored");
        AssertEqual(OutpostMode.CoOpOutpost, spliced.Outposts[2].Mode, "non-target w2 CoOpOutpost preserved from live");

        // FlightClockModel.SpliceForWorlds preserves other worlds' flying cabins from live and restores target cabin from hist!
        var liveClocks = new FlightClockModel();
        liveClocks.OnLaunch("r-live-w0", 16, 5000.0);
        liveClocks.OnLaunch("r-live-w1", 17, 9000.0);
        var histClocks = new FlightClockModel();
        histClocks.OnLaunch("r-hist-w0", 16, 4000.0);
        var splicedClocks = FlightClockModel.SpliceForWorlds(liveClocks, histClocks, new[] { 0, 16 });
        AssertTrue(splicedClocks.TryGetActiveSecondsByCabin(16, out double c16) && c16 == 4000.0, "target cabin 16 FlightClock restored from hist");
        AssertTrue(splicedClocks.TryGetActiveSecondsByCabin(17, out double c17) && c17 == 9000.0, "non-target cabin 17 FlightClock kept from live");
    }

    private static void Stage2ASourceGuardrails()
    {
        // Protocol upgraded cleanly to 41 in Stage 2B!
        string proto = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "Networking", "ProtocolCompatibility.cs")));
        AssertTrue(proto.Contains("CurrentProtocolVersion = 41;"), "ProtocolCompatibility must be 41 in Stage 2B");

        // UniverseAuthorityStateV1 has mandatory IsSplicingSave guard in BOTH OnSerializing and OnDeserialized,
        // and schemaVersion is the VERY FIRST [Serialize] field (stripping // comments before matching)!
        string stateSrc = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "SharedUniverse", "UniverseAuthorityStateV1.cs")));
        string firstSerializeCodeLine = stateSrc
            .Split('\n')
            .Select(line =>
            {
                int idx = line.IndexOf("//", StringComparison.Ordinal);
                return (idx >= 0 ? line.Substring(0, idx) : line).Trim();
            })
            .FirstOrDefault(line => line.Contains("[Serialize]")) ?? string.Empty;
        AssertTrue(firstSerializeCodeLine.StartsWith("[Serialize] internal int schemaVersion;", StringComparison.Ordinal),
            $"schemaVersion must be the VERY FIRST [Serialize] field at offset 0 (found: '{firstSerializeCodeLine}')");

        int onDeser = stateSrc.IndexOf("private void OnDeserialized()", StringComparison.Ordinal);
        int onSer = stateSrc.IndexOf("private void OnSerializing()", StringComparison.Ordinal);
        AssertTrue(onDeser > 0 && onSer > onDeser, "OnDeserialized and OnSerializing must exist");
        AssertTrue(stateSrc.Substring(onDeser, onSer - onDeser).Contains("if (SingleWorldRollbackService.IsSplicingSave)"),
            "OnDeserialized MUST guard SingleWorldRollbackService.IsSplicingSave");
        AssertTrue(stateSrc.Substring(onSer, 240).Contains("if (SingleWorldRollbackService.IsSplicingSave)"),
            "OnSerializing MUST guard SingleWorldRollbackService.IsSplicingSave");

        // Attached to SaveGame in SharedUniversePatches.cs
        string patches = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "SharedUniverse", "SharedUniversePatches.cs")));
        AssertTrue(patches.Contains("AddOrGet<UniverseAuthorityStateV1>()"), "SharedUniversePatches must attach UniverseAuthorityStateV1 to SaveGame");

        // OnSerializing handles frame 0/1 saves before DeferredMigrationRoutine finishes
        AssertTrue(stateSrc.Substring(onSer, 420).Contains("EnsureMigratedFromLegacyP40()"),
            "OnSerializing must run EnsureMigratedFromLegacyP40 synchronously if frame 0/1 save occurs");

        // CraftModuleInterface.DoLaunch (real liftoff) hooks OnRocketLaunched, not Clustercraft.Launch (which can abort!)
        string flightPatches = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "Rockets", "RocketFlightPatches.cs")));
        AssertTrue(flightPatches.Contains("nameof(CraftModuleInterface.DoLaunch)") && flightPatches.Contains("OnRocketLaunched(craft, depWorld)"),
            "RocketFlightPatches must hook CraftModuleInterface.DoLaunch with actual CurrentPad departure world");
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

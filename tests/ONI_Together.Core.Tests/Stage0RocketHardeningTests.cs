#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Shared.Rockets;
using Shared.ServerMode;
using Shared.SharedUniverse;
using static Protocol28WorldTimelineTests;

/// <summary>Stage 0 (Protocol 40) rocket crash, sync, rollback conservation, pause and clock hardening tests.</summary>
internal static class Stage0RocketHardeningTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("Stage0 A-01/03/11: AxialI (Q,R) wire roundtrip preserves (r,q) without transposition", AxialWireRoundTrip),
        ("Stage0 A-01: non-assignable selector echo blocked while MissileLauncher INVALID clear stays allowed", DestinationAssignableGuard),
        ("Stage0 U60-764961: LaunchPad.AddBaseModule pre-check truth table", LaunchPadGuardTruthTable),
        ("Stage0 A-02: InteriorPlanner conflict bounded backoff retry respects door life and cap", InteriorConflictBackoffRetry),
        ("Stage0 6.1a: unlaunched rocket m_prevDestination=(0,0) never drifts to w0 owner P0", UnlaunchedRocketNeverDriftsToW0),
        ("Stage0 6.1b: OwnerCluster isolates Home A vs Secondary C owned by same player", OwnerClusterIsolatesPlayerWorlds),
        ("Stage0 6.1c: OwnerCluster forbids now.Dock != home unless untouched SameStack", OwnerClusterForbidsNowDockMismatch),
        ("Stage0 6.2: post-T0 unknown dupe in target world or cabin fails closed; dead-dupe rescue still succeeds", PostT0DupeConservationFailClosed),
        ("Stage0 6.2: BuildExpectedCrewAfterSplice refuses silent deletion unless birth proven", ExpectedCrewConservationRule),
        ("Stage0 6.4: ReleaseSecondary wakes associated paused flying interiors BEFORE removing claim", ReleaseSecondaryWakesBeforeDrop),
        ("Stage0 B5: unmanned RoboPilot craft follows owner pause world and never wakes 0-player dedicated server", UnmannedRocketPauseAndDedicatedIdle),
        ("Stage0 7b: Operational start timestamp shift clamps cleanly across pause, rollback and negative delta", OperationalTimestampShiftClamp),
        ("Stage0 rocket save quiescence: forbids Landing+off-grid and Launching barrier saves and guards SetupLanding", RocketSaveQuiescenceAndLandingGuard),
    };

    private static void AxialWireRoundTrip()
    {
        foreach (var (q, r) in new[] { (3, -5), (-7, 2), (0, 0), (12, 1), (-1, -1), (0, 9), (9, 0) })
        {
            string wire = AxialWireRules.FormatQR(q, r);
            Check(wire == $"{q},{r}", $"wire format must stay Q,R for P40 compatibility: {wire}");
            Check(AxialWireRules.TryParseQR(wire, out int parsedR, out int parsedQ), $"parse failed for {wire}");
            Check(parsedR == r && parsedQ == q, $"transposed! expected (r={r}, q={q}), got (r={parsedR}, q={parsedQ})");
        }
        // Asymmetric pair specifically guards against swapping r and q.
        Check(AxialWireRules.TryParseQR("7,2", out int ar, out int aq) && ar == 2 && aq == 7, "7,2 must decode to r=2, q=7");

        foreach (string? bad in new[] { null, "", "7", "7,", ",2", "a,2", "7,b", "7,2,3" })
            Check(!AxialWireRules.TryParseQR(bad, out _, out _), $"malformed '{bad}' must fail");
    }

    private static void DestinationAssignableGuard()
    {
        // EscapePod / RailGunPayload / MeteorShower / Demolior / DebrisPayload: assignable=false, not EntityClusterDestinationSelector.
        Check(!AxialWireRules.ShouldSyncDestination(assignable: false, isClearInvalid: false, isEntitySelector: false), "ballistic non-assignable must not echo");
        Check(!AxialWireRules.ShouldSyncDestination(assignable: false, isClearInvalid: true, isEntitySelector: false), "ballistic non-assignable INVALID must not echo");
        Check(!AxialWireRules.ShouldAcceptDestination(assignable: false, isClearInvalid: false, isEntitySelector: false), "host must refuse non-assignable destination");
        Check(!AxialWireRules.ShouldAcceptDestination(assignable: false, isClearInvalid: true, isEntitySelector: false), "host must refuse non-assignable INVALID");

        // RailGun (assignable=true): normal target and clear both sync.
        Check(AxialWireRules.ShouldSyncDestination(assignable: true, isClearInvalid: false, isEntitySelector: false), "RailGun set target");
        Check(AxialWireRules.ShouldAcceptDestination(assignable: true, isClearInvalid: false, isEntitySelector: false), "RailGun accept target");

        // MissileLauncher (EntityClusterDestinationSelector): dynamically toggles assignable with cosmic blast ammo.
        Check(AxialWireRules.ShouldSyncDestination(assignable: true, isClearInvalid: false, isEntitySelector: true), "MissileLauncher active set target");
        Check(AxialWireRules.ShouldSyncDestination(assignable: false, isClearInvalid: true, isEntitySelector: true), "MissileLauncher INVALID clear must still sync after assignable=false");
        Check(AxialWireRules.ShouldAcceptDestination(assignable: false, isClearInvalid: true, isEntitySelector: true), "host must accept MissileLauncher INVALID clear");
        Check(!AxialWireRules.ShouldSyncDestination(assignable: false, isClearInvalid: false, isEntitySelector: true), "MissileLauncher disabled non-INVALID must not sync");
        Check(!AxialWireRules.ShouldAcceptDestination(assignable: false, isClearInvalid: false, isEntitySelector: true), "host must refuse MissileLauncher disabled non-INVALID");
    }

    private static void LaunchPadGuardTruthTable()
    {
        // Happy path: valid pad/def/cell, no rocket, bottom cell free, valid placement.
        Check(LaunchPadGuardRules.CanAddBaseModule(true, true, true, false, false, false, true), "clear pad valid placement");
        // Instant/sandbox mode bypasses IsValidPlaceLocation, but STILL requires free pad & unoccupied bottom cell.
        Check(LaunchPadGuardRules.CanAddBaseModule(true, true, true, false, false, true, false), "instant mode on clear pad");

        // All blocking conditions:
        Check(!LaunchPadGuardRules.CanAddBaseModule(false, true, true, false, false, false, true), "null pad");
        Check(!LaunchPadGuardRules.CanAddBaseModule(true, false, true, false, false, false, true), "null def");
        Check(!LaunchPadGuardRules.CanAddBaseModule(true, true, false, false, false, false, true), "invalid bottom cell");
        Check(!LaunchPadGuardRules.CanAddBaseModule(true, true, true, true, false, false, true), "pad already has rocket");
        Check(!LaunchPadGuardRules.CanAddBaseModule(true, true, true, true, false, true, true), "pad has rocket even in instant mode");
        Check(!LaunchPadGuardRules.CanAddBaseModule(true, true, true, false, true, false, true), "bottom cell occupied (orphan module / building / launching rocket)");
        Check(!LaunchPadGuardRules.CanAddBaseModule(true, true, true, false, true, true, true), "bottom cell occupied even in instant mode");
        Check(!LaunchPadGuardRules.CanAddBaseModule(true, true, true, false, false, false, false), "non-instant blocked placement (e.g. ceiling/height obstruction)");
    }

    private static void InteriorConflictBackoffRetry()
    {
        // Existing ShouldRetry contract stays untouched.
        Check(!InteriorPlanner.ShouldRetry(InteriorAction.Conflict, 0), "ShouldRetry(Conflict) preserves existing contract");
        // Bounded conflict retry helper: retries up to MaxConflictRetries while door is alive.
        Check(!InteriorPlanner.ShouldRetryConflict(0, doorAlive: false), "dead door stops retrying immediately");
        for (int i = 0; i < InteriorPlanner.MaxConflictRetries; i++)
            Check(InteriorPlanner.ShouldRetryConflict(i, doorAlive: true), $"attempt {i} should retry");
        Check(!InteriorPlanner.ShouldRetryConflict(InteriorPlanner.MaxConflictRetries, doorAlive: true), "must stop at MaxConflictRetries");

        float prev = 0f;
        for (int attempt = 1; attempt <= InteriorPlanner.MaxConflictRetries; attempt++)
        {
            float delay = InteriorPlanner.ConflictRetryDelay(attempt);
            Check(delay >= prev && delay >= InteriorPlanner.RetrySeconds && delay <= 4f, $"bad backoff delay {delay} at attempt {attempt}");
            prev = delay;
        }
        Check(Math.Abs(InteriorPlanner.ConflictRetryDelay(1) - 0.25f) < 1e-5f, "attempt 1 delay = 0.25s");
        Check(Math.Abs(InteriorPlanner.ConflictRetryDelay(2) - 0.50f) < 1e-5f, "attempt 2 delay = 0.50s");
        Check(Math.Abs(InteriorPlanner.ConflictRetryDelay(5) - 4.00f) < 1e-5f, "attempt 5 delay caps at 4s");
        Check(Math.Abs(InteriorPlanner.ConflictRetryDelay(8) - 4.00f) < 1e-5f, "attempt 8 delay stays capped at 4s");
    }

    private static readonly WorldRect HomeA = new WorldRect(0, 0, 0, 8, 8);
    private static readonly WorldRect HomeB = new WorldRect(4, 8, 0, 8, 8);
    private static readonly WorldRect SecondaryC = new WorldRect(5, 16, 0, 8, 8);
    private static readonly WorldRect CabinA = new WorldRect(16, 24, 0, 8, 8);

    private static SaveLoadRootRecord Part(string tag, int id, int x, params string[] comps)
    {
        var rec = MakeEntity(tag, x, x < 0 ? -1 : 2, id);
        foreach (string c in comps)
            rec.Components.Add(new SaveComponentBlob { TypeName = c, RawBytes = BitConverter.GetBytes(1) });
        return rec;
    }

    private static SaveLoadRootRecord Dupe(int dupeId, float x, float y = 2f)
    {
        var rec = MakeEntity("Minion", x, y, dupeId);
        rec.Components.Add(new SaveComponentBlob { TypeName = "MinionIdentity", RawBytes = new byte[4] });
        return rec;
    }

    private static SaveLoadRootRecord Proxy(int proxyId, int targetDupeId)
    {
        var rec = MakeEntity("MinionAssignablesProxy", 0f, 0f, proxyId);
        rec.Components.Add(new SaveComponentBlob { TypeName = "MinionAssignablesProxy", RawBytes = BitConverter.GetBytes(targetDupeId) });
        return rec;
    }

    private static SaveLoadRootRecord StorageWithStoredMinion(int storageId, float x, int storedId)
    {
        var rec = MakeEntity("CryoTank", x, 2f, storageId);
        rec.Components.Add(new SaveComponentBlob { TypeName = "MinionStorage", RawBytes = BitConverter.GetBytes(storedId) });
        return rec;
    }

    private static SaveLoadRootRecord StoredMinion(int storedId)
    {
        var rec = MakeEntity("StoredMinion", 0f, 0f, storedId);
        rec.Components.Add(new SaveComponentBlob { TypeName = "StoredMinionIdentity", RawBytes = new byte[4] });
        return rec;
    }

    private static RocketSave BaseThreeWorldMap(bool withCabinA = false)
    {
        var map = new RocketSave();
        map.Planets.UnionWith(new[] { 0, 4, 5 });
        map.Worlds.Add(0, HomeA);
        map.Worlds.Add(4, HomeB);
        map.Worlds.Add(5, SecondaryC);
        if (withCabinA)
            map.Worlds.Add(16, CabinA);
        return map;
    }

    private static void UnlaunchedRocketNeverDriftsToW0()
    {
        // Pure guard: unlaunched rocket with default m_prevDestination=(0,0) has NO valid previous destination.
        Check(!FlyingInteriorRules.HasValidPreviousDestination(launchWorldCount: 0, hasPreviousPad: false, prevDestR: 0, prevDestQ: 0),
            "default (0,0) without launches or prevPad must NOT resolve to w0");
        Check(FlyingInteriorRules.HasValidPreviousDestination(launchWorldCount: 1, hasPreviousPad: false, prevDestR: 0, prevDestQ: 0),
            "launched from w0 at (0,0) keeps preferredLaunchPad proof");
        Check(FlyingInteriorRules.HasValidPreviousDestination(launchWorldCount: 0, hasPreviousPad: true, prevDestR: 0, prevDestQ: 0),
            "non-null prevPad ref is valid proof");
        Check(FlyingInteriorRules.HasValidPreviousDestination(launchWorldCount: 0, hasPreviousPad: false, prevDestR: 3, prevDestQ: -2),
            "non-zero PreviousDestination is valid proof");

        // End-to-end OwnerCluster: player builds a brand-new unlaunched robot rocket on unclaimed SecondaryC (w5) after T0.
        // P0 owns HomeA (w0 at AxialI(0,0)). Rolling back HomeA MUST NOT classify the rocket on unclaimed C as owned by w0!
        var hist = BaseThreeWorldMap();
        var live = BaseThreeWorldMap();
        var parts = new Dictionary<int, SaveLoadRootRecord>
        {
            [501] = Part("RoboPilotModule", 501, 18, "RoboPilotModule", "RocketModuleCluster"),
        };
        var unlaunchedOnC = new SavedRocket { Id = 500, Modules = { 501 } };
        // With HasValidPreviousDestination == false, previousPlanet passed to LinkRocket is -1 (never 0!).
        live.LinkRocket(unlaunchedOnC, parts, previousPad: -1, previousPlanet: -1);
        Check(unlaunchedOnC.Dock == 5 && unlaunchedOnC.Departure == -1 && unlaunchedOnC.OriginWorld == 5,
            $"unlaunched rocket on C must have Dock=5, Departure=-1, Origin=5; got Dock={unlaunchedOnC.Dock}, Dep={unlaunchedOnC.Departure}, Orig={unlaunchedOnC.OriginWorld}");

        string? OwnerOf(int wid) => wid == 0 ? "guid:p0" : (wid == 4 ? "guid:p1" : null);
        var plan = OwnerCluster.Resolve(HomeA, live, hist, 32, 8, OwnerOf);
        Check(!plan.HasRockets, "P0 rolling back w0 must NOT claim or silently delete unlaunched robot rocket on unclaimed C");
        Check(plan.Live.Rockets.TryGetValue(500, out bool owned) && !owned, "rocket 500 on unclaimed C must stay owned=false");
    }

    private static void OwnerClusterIsolatesPlayerWorlds()
    {
        // Player A owns BOTH HomeA (w0) and SecondaryC (w5)!
        string? OwnerOf(int wid) => (wid == 0 || wid == 5) ? "guid:alice" : (wid == 4 ? "guid:bob" : null);

        // Case 1: Rolling back SecondaryC (w5) while Player A built a brand-new robot rocket on HomeA (w0) after T0
        // and also has a crewed rocket R_A flying from HomeA (w0).
        var hist = BaseThreeWorldMap(withCabinA: true);
        var live = BaseThreeWorldMap(withCabinA: true);

        // Crewed rocket R_A (id 200, cabin 16) originated on HomeA (w0), docked on w0 at T0, flying at T1.
        var histParts = new Dictionary<int, SaveLoadRootRecord>
        {
            [201] = MakeRocketDoor("HabitatModuleMedium", 3, 2, 201, 16),
            [202] = Part("Engine", 202, 3, "RocketModuleCluster"),
        };
        histParts[201].Components.Add(new SaveComponentBlob { TypeName = "RocketModuleCluster", RawBytes = BitConverter.GetBytes(1) });
        var raHist = new SavedRocket { Id = 200, Interior = CabinA, Modules = { 201, 202 }, LaunchWorlds = { 0 } };
        hist.LinkRocket(raHist, histParts, -1, 0);

        var liveParts = new Dictionary<int, SaveLoadRootRecord>
        {
            [201] = MakeRocketDoor("HabitatModuleMedium", -1, -1, 201, 16),
            [202] = Part("Engine", 202, -1, "RocketModuleCluster"),
            [301] = Part("RoboPilotModule", 301, 2, "RoboPilotModule", "RocketModuleCluster"), // brand new on HomeA after T0!
        };
        liveParts[201].Components.Add(new SaveComponentBlob { TypeName = "RocketModuleCluster", RawBytes = BitConverter.GetBytes(2) });
        var raLive = new SavedRocket { Id = 200, Interior = CabinA, Modules = { 201, 202 }, LaunchWorlds = { 0 } };
        live.LinkRocket(raLive, liveParts, -1, 0);
        var newRoboOnA = new SavedRocket { Id = 300, Modules = { 301 } };
        live.LinkRocket(newRoboOnA, liveParts, -1, -1);

        var planC = OwnerCluster.Resolve(SecondaryC, live, hist, 32, 8, OwnerOf);
        Check(!planC.HasRockets, "rolling back SecondaryC must NOT merge HomeA's rockets even when same player owns both");
        Check(planC.Live.Rockets[200] == false && planC.Live.Rockets[300] == false, "HomeA rockets must stay untouched (owned=false) when rolling back C");
        Check(planC.Worlds.Count == 1 && planC.Worlds[0].WorldId == 5, "SecondaryC rollback scope must contain ONLY w5, not HomeA's cabin w16");

        // Case 2: Mirror — Player A builds a new robot rocket on SecondaryC (w5) after T0, then rolls back HomeA (w0).
        var hist2 = BaseThreeWorldMap();
        var live2 = BaseThreeWorldMap();
        var cParts = new Dictionary<int, SaveLoadRootRecord>
        {
            [401] = Part("RoboPilotModule", 401, 18, "RoboPilotModule", "RocketModuleCluster"),
        };
        var newRoboOnC = new SavedRocket { Id = 400, Modules = { 401 } };
        live2.LinkRocket(newRoboOnC, cParts, -1, -1);

        var planA = OwnerCluster.Resolve(HomeA, live2, hist2, 32, 8, OwnerOf);
        Check(!planA.HasRockets, "rolling back HomeA must NOT claim or delete robot rocket sitting on SecondaryC");
        Check(planA.Live.Rockets[400] == false, "SecondaryC rocket must remain owned=false during HomeA rollback");
    }

    private static void OwnerClusterForbidsNowDockMismatch()
    {
        // Rocket R_A originates from HomeA (w0): at T0 docked on HomeA (w0), at T1 docked on HomeB (w4)!
        // Rolling back HomeA MUST refuse Tier 2 splice instead of ripping R_A off HomeB's launchpad!
        var hist = BaseThreeWorldMap(withCabinA: true);
        var live = BaseThreeWorldMap(withCabinA: true);

        var histParts = new Dictionary<int, SaveLoadRootRecord>
        {
            [201] = MakeRocketDoor("HabitatModuleMedium", 3, 2, 201, 16),
            [202] = Part("Engine", 202, 3, "RocketModuleCluster"),
        };
        histParts[201].Components.Add(new SaveComponentBlob { TypeName = "RocketModuleCluster", RawBytes = BitConverter.GetBytes(1) });
        hist.LinkRocket(new SavedRocket { Id = 200, Interior = CabinA, Modules = { 201, 202 }, LaunchWorlds = { 0 } }, histParts, -1, 0);

        var liveOnBParts = new Dictionary<int, SaveLoadRootRecord>
        {
            [201] = MakeRocketDoor("HabitatModuleMedium", 10, 2, 201, 16), // x=10 is on HomeB (w4)!
            [202] = Part("Engine", 202, 10, "RocketModuleCluster"),
        };
        liveOnBParts[201].Components.Add(new SaveComponentBlob { TypeName = "RocketModuleCluster", RawBytes = BitConverter.GetBytes(2) });
        live.LinkRocket(new SavedRocket { Id = 200, Interior = CabinA, Modules = { 201, 202 }, LaunchWorlds = { 0 } }, liveOnBParts, -1, 0);

        Refused(() => OwnerCluster.Resolve(HomeA, live, hist, 32, 8), "T0 on A -> T1 docked on B must be refused");

        // Also: T0 flying in space (-1) -> T1 docked on HomeB (w4) must be refused!
        var histFlying = BaseThreeWorldMap(withCabinA: true);
        var flyingParts = new Dictionary<int, SaveLoadRootRecord>
        {
            [201] = MakeRocketDoor("HabitatModuleMedium", -1, -1, 201, 16),
            [202] = Part("Engine", 202, -1, "RocketModuleCluster"),
        };
        flyingParts[201].Components.Add(new SaveComponentBlob { TypeName = "RocketModuleCluster", RawBytes = BitConverter.GetBytes(1) });
        histFlying.LinkRocket(new SavedRocket { Id = 200, Interior = CabinA, Modules = { 201, 202 }, LaunchWorlds = { 0 } }, flyingParts, -1, 0);
        Refused(() => OwnerCluster.Resolve(HomeA, live, histFlying, 32, 8), "T0 flying -> T1 docked on B must be refused");

        // Untouched SameStack on HomeB across [T0, T1]: allowed, skipped (owned=false), rocket stays untouched on B!
        var histOnB = BaseThreeWorldMap(withCabinA: true);
        histOnB.LinkRocket(new SavedRocket { Id = 200, Interior = CabinA, Modules = { 201, 202 }, LaunchWorlds = { 0 } }, liveOnBParts, -1, 0);
        var skipped = OwnerCluster.Resolve(HomeA, live, histOnB, 32, 8);
        Check(!skipped.HasRockets && !skipped.Live.Rockets[200], "untouched rocket parked on B across [T0,T1] is skipped safely");
    }

    private static void PostT0DupeConservationFailClosed()
    {
        var w0 = new WorldRect(0, 0, 0, 8, 8);

        // 1. Living post-T0 dupe on target world (not present anywhere at T0 -> e.g. Player B's post-T0 dupe visiting w0)
        //    MUST be rejected (fail closed) unless proven born in target world!
        byte[] histBytes = BuildSyntheticSave(16, 8, 10, 20, entities: new[]
        {
            Dupe(5001, 2f),
            Proxy(6001, 5001),
        });
        byte[] liveWithPostT0Dupe = BuildSyntheticSave(16, 8, 11, 22, entities: new[]
        {
            Dupe(5001, 2f),
            Proxy(6001, 5001),
            Dupe(5099, 3f), // unknown post-T0 dupe on w0!
            Proxy(6099, 5099),
        });

        var refused = SingleWorldSaveSplicer.Splice(liveWithPostT0Dupe, histBytes, new SingleWorldSpliceOptions { TargetWorld = w0 });
        Check(!refused.Success && refused.ConflictReport.HasConflict, "unproven post-T0 living dupe on target world must fail closed");

        // 2. Stored post-T0 dupe inside MinionStorage on target world MUST also fail closed!
        List<int> FakeReader(byte[] dir, byte[] raw) => raw.Length >= 4 ? new List<int> { BitConverter.ToInt32(raw, 0) } : new List<int>();
        byte[] liveWithPostT0Stored = BuildSyntheticSave(16, 8, 11, 22, entities: new[]
        {
            Dupe(5001, 2f),
            Proxy(6001, 5001),
            StorageWithStoredMinion(8000, 4f, 8199),
            StoredMinion(8199),
            Proxy(8299, 8199),
        });
        var refusedStored = SingleWorldSaveSplicer.Splice(liveWithPostT0Stored, histBytes, new SingleWorldSpliceOptions
        {
            TargetWorld = w0,
            ReadMinionStorageTargetIds = FakeReader,
        });
        Check(!refusedStored.Success && refusedStored.ConflictReport.HasConflict, "unproven post-T0 stored dupe on target world must fail closed");

        // 3. Post-T0 unknown dupe standing inside an owned rocket cabin (w16) MUST also fail closed!
        var histMap = BaseThreeWorldMap(withCabinA: true);
        var liveMap = BaseThreeWorldMap(withCabinA: true);
        var cabinParts = new Dictionary<int, SaveLoadRootRecord>
        {
            [201] = MakeRocketDoor("HabitatModuleMedium", 3, 2, 201, 16),
            [202] = Part("Engine", 202, 3, "RocketModuleCluster"),
        };
        cabinParts[201].Components.Add(new SaveComponentBlob { TypeName = "RocketModuleCluster", RawBytes = BitConverter.GetBytes(1) });
        histMap.LinkRocket(new SavedRocket { Id = 200, Interior = CabinA, Modules = { 201, 202 }, LaunchWorlds = { 0 } }, cabinParts, -1, 0);
        liveMap.LinkRocket(new SavedRocket { Id = 200, Interior = CabinA, Modules = { 201, 202 }, LaunchWorlds = { 0 } }, cabinParts, -1, 0);
        var cabinCluster = OwnerCluster.Resolve(HomeA, liveMap, histMap, 32, 8);
        var shipHist = Part("Clustercraft", 200, 0, "Clustercraft", "WorldInventory", "RocketClusterDestinationSelector", "CraftModuleInterface");
        shipHist.Components.Add(new SaveComponentBlob { TypeName = "WorldContainer", RawBytes = BitConverter.GetBytes(16) });
        byte[] histCabinBytes = BuildSyntheticSave(32, 8, 10, 20, entities: new[] { shipHist, cabinParts[201], cabinParts[202], Dupe(5001, 2f), Proxy(6001, 5001) });
        byte[] liveCabinBytes = BuildSyntheticSave(32, 8, 11, 22, entities: new[] { shipHist, cabinParts[201], cabinParts[202], Dupe(5001, 2f), Proxy(6001, 5001), Dupe(5098, 26f), Proxy(6098, 5098) });
        var refusedCabin = SingleWorldSaveSplicer.Splice(liveCabinBytes, histCabinBytes, new SingleWorldSpliceOptions { TargetWorld = HomeA, Cluster = cabinCluster });
        Check(!refusedCabin.Success && refusedCabin.ConflictReport.HasConflict, "unproven post-T0 dupe inside owned cabin w16 must fail closed");

        // 4. Explicit birth proof allows the splice cleanly (Stage 1 hook).
        var proven = SingleWorldSaveSplicer.Splice(liveWithPostT0Dupe, histBytes, new SingleWorldSpliceOptions
        {
            TargetWorld = w0,
            IsProvenBornInTargetWorld = id => id == 5099,
        });
        Check(proven.Success, $"explicitly proven local post-T0 dupe should succeed: {proven.Error}");

        // 5. Dead-dupe rescue (dupe 5001 existed in w0 at T0, died before T1) MUST still succeed!
        byte[] liveDupeDied = BuildSyntheticSave(16, 8, 11, 22, entities: Array.Empty<SaveLoadRootRecord>());
        var rescue = SingleWorldSaveSplicer.Splice(liveDupeDied, histBytes, new SingleWorldSpliceOptions { TargetWorld = w0 });
        Check(rescue.Success, $"rescuing dead target dupe must remain allowed: {rescue.Error}");
    }

    private static void ExpectedCrewConservationRule()
    {
        // Post-T0 unproven dupe 5099 in liveTargetDupes -> MUST throw, never silently subtract!
        Refused(() => RocketSaveRules.BuildExpectedCrewAfterSplice(
            liveAllCrew: new[] { 5001, 5002, 5099 },
            liveTargetDupes: new[] { 5001, 5099 },
            histTargetDupes: new[] { 5001 }),
            "BuildExpectedCrewAfterSplice must reject unproven post-T0 dupe");

        // Dead target dupe 5003 restored cleanly while other world's 5002 is preserved.
        var rescued = RocketSaveRules.BuildExpectedCrewAfterSplice(
            liveAllCrew: new[] { 5001, 5002 },
            liveTargetDupes: new[] { 5001 },
            histTargetDupes: new[] { 5001, 5003 });
        Check(rescued.SetEquals(new[] { 5001, 5002, 5003 }), "dead target dupe 5003 must be restored without losing 5002");

        // Proven-born post-T0 dupe 5099 can be removed when explicitly proven.
        var proven = RocketSaveRules.BuildExpectedCrewAfterSplice(
            liveAllCrew: new[] { 5001, 5002, 5099 },
            liveTargetDupes: new[] { 5001, 5099 },
            histTargetDupes: new[] { 5001 },
            isProvenBornInTargetWorld: id => id == 5099);
        Check(proven.SetEquals(new[] { 5001, 5002 }), "proven local post-T0 dupe removed cleanly");
    }

    private static void ReleaseSecondaryWakesBeforeDrop()
    {
        const string alice = "guid:11111111111111111111111111111111";
        const string bob = "guid:22222222222222222222222222222222";
        var model = new WorldTimelineModel();
        Check(model.SecondaryClaims.TryClaim(alice, 5, isClaimableHome: false, isModuleInterior: false, out _), "alice claims w5");
        model.PauseWorld(17, WorldPauseReason.Player, globalTime: 100.0);

        // Unauthorized bob cannot release or wake w17.
        bool bobReleased = FlyingInteriorRules.ExecuteSecondaryRelease(
            model.SecondaryClaims, bob, 5, isHost: false,
            () => new[] { new FlyingInterior(17, null, null, model.SecondaryClaims.TryGetOwner(5, out var o) ? o : null) },
            id => model.ResumeWorld(id, WorldPauseReason.Player | WorldPauseReason.Offline | WorldPauseReason.Host, 200.0, out _),
            out _, out _);
        Check(!bobReleased && model.IsWorldPaused(17) && model.SecondaryClaims.TryGetOwner(5, out _), "unauthorized release must do nothing");

        // Simulate real RocketOwner lookup: dynamically reads SecondaryClaims for w5!
        // If SecondaryClaims.Release had run first, TryGetOwner(5) would already be false and w17 would stay frozen forever!
        bool claimStillPresentDuringCollect = false;
        bool claimStillPresentDuringResume = false;
        bool released = FlyingInteriorRules.ExecuteSecondaryRelease(
            model.SecondaryClaims, alice, 5, isHost: false,
            () =>
            {
                claimStillPresentDuringCollect = model.SecondaryClaims.TryGetOwner(5, out var owner);
                return new[] { new FlyingInterior(17, null, null, owner) };
            },
            id =>
            {
                claimStillPresentDuringResume = model.SecondaryClaims.TryGetOwner(5, out _);
                model.ResumeWorld(id, WorldPauseReason.Player | WorldPauseReason.Offline | WorldPauseReason.Host, 250.0, out _);
            },
            out string? prevOwner,
            out var resumed);

        Check(released, "alice release succeeds");
        Check(prevOwner == alice, "previousOwner is alice");
        Check(claimStillPresentDuringCollect, "collectFlying MUST run before claim removal");
        Check(claimStillPresentDuringResume, "resumeInterior MUST run before claim removal");
        Check(resumed.SequenceEqual(new[] { 17 }), "w17 must be found and resumed");
        Check(!model.IsWorldPaused(17), "C-origin paused rocket interior w17 must be awake after release");
        Check(!model.SecondaryClaims.TryGetOwner(5, out _), "w5 claim must be removed after waking interiors");

        // OP (isHost=true, requester=bob) releasing alice's secondary w6 must still wake alice's flying interior w18!
        Check(model.SecondaryClaims.TryClaim(alice, 6, false, false, out _), "alice claims w6");
        model.PauseWorld(18, WorldPauseReason.Offline, globalTime: 300.0);
        bool opReleased = FlyingInteriorRules.ExecuteSecondaryRelease(
            model.SecondaryClaims, bob, 6, isHost: true,
            () => new[] { new FlyingInterior(18, null, null, model.SecondaryClaims.TryGetOwner(6, out var o) ? o : null) },
            id => model.ResumeWorld(id, WorldPauseReason.Player | WorldPauseReason.Offline | WorldPauseReason.Host, 350.0, out _),
            out string? opPrevOwner,
            out var opResumed);
        Check(opReleased && opPrevOwner == alice && opResumed.SequenceEqual(new[] { 18 }) && !model.IsWorldPaused(18),
            "OP releasing alice's secondary must wake alice's paused flying interior w18");
    }

    private static void UnmannedRocketPauseAndDedicatedIdle()
    {
        // B5: unmanned RoboPilot rocket follows its owned origin planet when owned.
        Check(FlyingInteriorRules.ResolveUnmannedCraftPauseWorld(0, "guid:alice", "guid:alice", 0) == 0,
            "home-origin unmanned rocket follows home w0");
        Check(FlyingInteriorRules.ResolveUnmannedCraftPauseWorld(5, "guid:alice", "guid:alice", 0) == 5,
            "secondary-origin unmanned rocket follows secondary w5");
        // Launched from unclaimed/released w5 heading to alice's home w0 -> falls back to alice's home w0!
        Check(FlyingInteriorRules.ResolveUnmannedCraftPauseWorld(5, null, "guid:alice", 0) == 0,
            "unclaimed-origin unmanned rocket owned by alice follows alice's home w0");
        // Completely unowned unmanned rocket stays on origin w5.
        Check(FlyingInteriorRules.ResolveUnmannedCraftPauseWorld(5, null, null, -1) == 5,
            "unowned unmanned rocket stays on origin w5");

        // 0-player dedicated server NEVER wakes for either crewed or unmanned rockets!
        var model = new WorldTimelineModel();
        model.PauseWorld(0, WorldPauseReason.Offline, 100.0);
        Check(DedicatedTimelinePolicy.IsAllFrozen(
            model,
            discoveredWorldIds: new[] { 0, 5 },
            claimedHomeWorldIds: new[] { 0 },
            claimedSecondaryWorldIds: Array.Empty<int>(),
            hasFlyingRocketInterior: true,
            isDedicatedServer: true,
            onlineRemotePlayerCount: 0),
            "0-player dedicated server must stay frozen even with flying rockets");
    }

    private static void OperationalTimestampShiftClamp()
    {
        // Intra-cycle pause (400 -> 1000, delta=+600): activeStartTime=350 -> 950 (50s elapsed before pause preserved).
        Check(Math.Abs(WorldTimelineShiftRules.ShiftOperationalTimestamp(350f, 600f, 1000f) - 950f) < 1e-4f, "intra-cycle pause shift");
        // Rollback forward (T0=400, T1=1000, delta=+600): activeStartTime=400 -> 1000.
        Check(Math.Abs(WorldTimelineShiftRules.ShiftOperationalTimestamp(400f, 600f, 1000f) - 1000f) < 1e-4f, "rollback forward shift");
        // Already refreshed to maxNow=1000 -> must NOT overshoot into future 1600!
        Check(Math.Abs(WorldTimelineShiftRules.ShiftOperationalTimestamp(1000f, 600f, 1000f) - 1000f) < 1e-4f, "must clamp at maxNow");
        // Cross-timeline negative rollback (T0=1000, T1=400, delta=-600, maxNow=400): 1000 -> 400.
        Check(Math.Abs(WorldTimelineShiftRules.ShiftOperationalTimestamp(1000f, -600f, 400f) - 400f) < 1e-4f, "negative rollback shift");
        // Floor clamp at 0 when delta pushes below zero.
        Check(Math.Abs(WorldTimelineShiftRules.ShiftOperationalTimestamp(100f, -600f, 400f) - 0f) < 1e-4f, "floor clamp at 0");
    }

    private static void RocketSaveQuiescenceAndLandingGuard()
    {
        Check(RocketSaveQuiescenceRules.IsQuiescentForSave(CraftStatusCode.Grounded, anyModuleOffGrid: false), "Grounded on pad is quiescent");
        Check(RocketSaveQuiescenceRules.IsQuiescentForSave(CraftStatusCode.InFlight, anyModuleOffGrid: true), "InFlight off-grid is quiescent");
        Check(RocketSaveQuiescenceRules.IsQuiescentForSave(CraftStatusCode.Landing, anyModuleOffGrid: false), "Landing after MoveToPad is quiescent");
        Check(!RocketSaveQuiescenceRules.IsQuiescentForSave(CraftStatusCode.Landing, anyModuleOffGrid: true), "Landing + off-grid (-1,-1) must NOT be saved as barrier");
        Check(!RocketSaveQuiescenceRules.IsQuiescentForSave(CraftStatusCode.Launching, anyModuleOffGrid: false), "Launching mid-transition must NOT be saved as barrier");

        // Source guardrail: OnRocketLaunching/OnRocketLanding MUST be inside Clustercraft.Launch/Land (before SetCraftStatus),
        // NEVER inside CraftModuleInterface.DoLaunch/DoLand, and SetupLanding must carry the off-grid recovery patch.
        string root = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(root) && !File.Exists(Path.Combine(root, "ONI_Together", "ONI_Together.csproj")))
            root = Path.GetDirectoryName(root) ?? string.Empty;
        string fp = File.ReadAllText(Path.Combine(root, "ONI_Together", "Rockets", "RocketFlightPatches.cs"));
        int doLaunchIdx = fp.IndexOf("nameof(CraftModuleInterface.DoLaunch)", StringComparison.Ordinal);
        int doLandIdx = fp.IndexOf("nameof(CraftModuleInterface.DoLand)", StringComparison.Ordinal);
        int landIdx = fp.IndexOf("[HarmonyPatch(typeof(Clustercraft), \"Land\"", StringComparison.Ordinal);
        int launchIdx = fp.IndexOf("nameof(Clustercraft.Launch)", StringComparison.Ordinal);
        int onLaunchingIdx = fp.IndexOf("OnRocketLaunching(", StringComparison.Ordinal);
        int onLandingIdx = fp.IndexOf("OnRocketLanding(", StringComparison.Ordinal);
        Check(launchIdx >= 0 && onLaunchingIdx > launchIdx && onLaunchingIdx < doLaunchIdx,
            "OnRocketLaunching barrier save must run in Clustercraft.Launch Prefix BEFORE SetCraftStatus(Launching)");
        Check(landIdx >= 0 && onLandingIdx > landIdx && onLandingIdx < doLandIdx,
            "OnRocketLanding barrier save must run in Clustercraft.Land Prefix BEFORE SetCraftStatus(Landing)");
        Check(fp.Contains("nameof(LaunchableRocketCluster.StatesInstance.SetupLanding)"),
            "SetupLanding must have off-grid self-healing Prefix guard");
    }

    private static void Refused(System.Action act, string msg)
    {
        try { act(); }
        catch (InvalidDataException) { return; }
        throw new Exception(msg);
    }

    private static void Check(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }
}

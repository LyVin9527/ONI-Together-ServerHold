using System;
using System.IO;
using Shared.Sync;

internal static class ProdAudit20270102Tests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("prod-audit: ToggleableRefRules queue/unqueue delta", TestToggleableQueueDelta),
        ("prod-audit: ToggleableRefRules ToggleableChange pre-add compensation", TestToggleablePreHandleCompensation),
        ("prod-audit: ToggleableRefRules RemoveRef floor blocks <= 0", TestRemoveRefFloor),
        ("prod-audit: DehydratedStorageGuardRules covers add/remove/rehydrate", TestDehydratedGuardRules),
        ("prod-audit: StaticBuildingAnimRules skips ladders/backwalls/tiles but keeps doors/beds/logic/farm/storage", TestStaticBuildingAnimRules),
        ("prod-audit: RocketAssignmentGroupRules self-assign & @netid roundtrip", TestRocketAssignmentGroupRules),
        ("prod-audit: source wiring verification across all 6 fixes", TestSourceWiring),
    };

    private static void TestToggleableQueueDelta()
    {
        AssertEq(1, ToggleableRefRules.ComputeQueuePrioritizableDelta(true, false, true));
        AssertEq(-1, ToggleableRefRules.ComputeQueuePrioritizableDelta(true, true, false));
        AssertEq(0, ToggleableRefRules.ComputeQueuePrioritizableDelta(true, true, true));
        AssertEq(0, ToggleableRefRules.ComputeQueuePrioritizableDelta(true, false, false));
        AssertEq(0, ToggleableRefRules.ComputeQueuePrioritizableDelta(false, false, true));
        AssertEq(0, ToggleableRefRules.ComputeQueuePrioritizableDelta(false, true, false));
    }

    private static void TestToggleablePreHandleCompensation()
    {
        AssertTrue(ToggleableRefRules.NeedsPreHandleAddRef(isRefCountedHandler: true, hadLocalToggleRef: false));
        AssertFalse(ToggleableRefRules.NeedsPreHandleAddRef(isRefCountedHandler: true, hadLocalToggleRef: true));
        AssertFalse(ToggleableRefRules.NeedsPreHandleAddRef(isRefCountedHandler: false, hadLocalToggleRef: false));
        AssertFalse(ToggleableRefRules.NeedsPreHandleAddRef(isRefCountedHandler: false, hadLocalToggleRef: true));
    }

    private static void TestRemoveRefFloor()
    {
        AssertFalse(ToggleableRefRules.ShouldAllowRemoveRef(-2));
        AssertFalse(ToggleableRefRules.ShouldAllowRemoveRef(0));
        AssertTrue(ToggleableRefRules.ShouldAllowRemoveRef(1));
        AssertTrue(ToggleableRefRules.ShouldAllowRemoveRef(3));
    }

    private static void TestDehydratedGuardRules()
    {
        // Added inner food item (count == 1) -> tag as Dehydrated & suppress DevAssert
        AssertEq(DehydratedStorageChangeAction.DehydrateAndSkip,
            DehydratedStorageGuardRules.DecideClientStorageChange(itemStillInStorage: true, storageItemCount: 1));
        // Added while extra item present -> suppress DevAssert
        AssertEq(DehydratedStorageChangeAction.SkipAssert,
            DehydratedStorageGuardRules.DecideClientStorageChange(itemStillInStorage: true, storageItemCount: 2));
        // Removed during swap while another item remains -> suppress DevAssert
        AssertEq(DehydratedStorageChangeAction.SkipAssert,
            DehydratedStorageGuardRules.DecideClientStorageChange(itemStillInStorage: false, storageItemCount: 1));
        // Removed leaving storage empty -> real rehydration runs normally
        AssertEq(DehydratedStorageChangeAction.AllowRehydrate,
            DehydratedStorageGuardRules.DecideClientStorageChange(itemStillInStorage: false, storageItemCount: 0));
    }

    private static void TestStaticBuildingAnimRules()
    {
        // Pure Ladder / FirePole -> static
        AssertTrue(StaticBuildingAnimRules.IsStaticNonAnimatedStructure(true, false, false, false, false, false, false, false));
        // LadderBed (has Sleepable) -> keep animated!
        AssertFalse(StaticBuildingAnimRules.IsStaticNonAnimatedStructure(true, true, false, false, false, false, false, false));
        // ThermalBlock / ExteriorWall (Backwall without LogicPorts) -> static
        AssertTrue(StaticBuildingAnimRules.IsStaticNonAnimatedStructure(false, false, true, false, false, false, false, false));
        // PixelPack (Backwall WITH LogicPorts) -> keep animated!
        AssertFalse(StaticBuildingAnimRules.IsStaticNonAnimatedStructure(false, false, true, true, false, false, false, false));
        // Plain Tile / InsulationTile / MeshTile -> static
        AssertTrue(StaticBuildingAnimRules.IsStaticNonAnimatedStructure(false, false, false, false, true, false, false, false));
        // BunkerDoor (tile + door) -> keep animated!
        AssertFalse(StaticBuildingAnimRules.IsStaticNonAnimatedStructure(false, false, false, false, true, true, false, false));
        // FarmTile / HydroponicFarm (tile + PlantablePlot) -> keep animated!
        AssertFalse(StaticBuildingAnimRules.IsStaticNonAnimatedStructure(false, false, false, false, true, false, true, false));
        // StorageTile (tile + StorageTile) -> keep animated!
        AssertFalse(StaticBuildingAnimRules.IsStaticNonAnimatedStructure(false, false, false, false, true, false, false, true));
        // Normal machine -> keep animated!
        AssertFalse(StaticBuildingAnimRules.IsStaticNonAnimatedStructure(false, false, false, false, false, false, false, false));
    }

    private static void TestRocketAssignmentGroupRules()
    {
        AssertTrue(RocketAssignmentGroupRules.IsInstanceAssignmentGroup("HabitatModuleMedium_2073290_assignmentGroup"));
        AssertFalse(RocketAssignmentGroupRules.IsInstanceAssignmentGroup("public"));
        AssertFalse(RocketAssignmentGroupRules.IsInstanceAssignmentGroup(""));

        AssertTrue(RocketAssignmentGroupRules.IsOwnHabitatSelfAssign("HabitatModuleMedium_123_assignmentGroup", "HabitatModuleMedium_123_assignmentGroup"));
        AssertFalse(RocketAssignmentGroupRules.IsOwnHabitatSelfAssign("HabitatModuleMedium_123_assignmentGroup", "HabitatModuleMedium_456_assignmentGroup"));
        AssertFalse(RocketAssignmentGroupRules.IsOwnHabitatSelfAssign("public", null));

        string encoded = RocketAssignmentGroupRules.EncodeGroupId("HabitatModuleMedium_2073290_assignmentGroup", -1195054344);
        AssertEq("@netid:-1195054344", encoded);
        AssertTrue(RocketAssignmentGroupRules.TryParseNetIdGroup(encoded, out int parsed));
        AssertEq(-1195054344, parsed);

        AssertEq("public", RocketAssignmentGroupRules.EncodeGroupId("public", 42));
        AssertFalse(RocketAssignmentGroupRules.TryParseNetIdGroup("public", out _));
        AssertFalse(RocketAssignmentGroupRules.TryParseNetIdGroup("@netid:0", out _));
    }

    private static void TestSourceWiring()
    {
        string root = FindRepoRoot();

        string toggleHandler = File.ReadAllText(Path.Combine(root, "ONI_Together/Networking/Packets/World/Handlers/ToggleableHandler.cs"));
        AssertTrue(toggleHandler.Contains("ToggleableRefRules.ComputeQueuePrioritizableDelta"));
        AssertTrue(toggleHandler.Contains("ToggleableRefRules.NeedsPreHandleAddRef"));
        AssertTrue(toggleHandler.IndexOf("Prioritizable.AddRef(go)", StringComparison.Ordinal) < toggleHandler.IndexOf("toggleable.Toggle(targetIndex)", StringComparison.Ordinal));

        string prioPatch = File.ReadAllText(Path.Combine(root, "ONI_Together/Patches/World/PrioritizablePatch.cs"));
        AssertTrue(prioPatch.Contains("Prioritizable_RemoveRef_FloorPatch"));
        AssertTrue(prioPatch.Contains("ToggleableRefRules.ShouldAllowRemoveRef"));

        string guards2 = File.ReadAllText(Path.Combine(root, "ONI_Together/Patches/World/ClientSimWorldGuards2.cs"));
        AssertTrue(guards2.Contains("DehydratedFoodPackage_StorageChangeHandler_ClientPatch"));
        AssertTrue(guards2.Contains("DehydratedStorageGuardRules.DecideClientStorageChange"));

        string stor = File.ReadAllText(Path.Combine(root, "ONI_Together/Networking/Synchronization/StorageReconciler.cs"));
        AssertTrue(stor.Contains("go.GetComponent<SteamTurbine>() != null"));
        AssertTrue(stor.Contains("go.GetComponent<Geyser>() != null"));

        string anim = File.ReadAllText(Path.Combine(root, "ONI_Together/Networking/Components/AnimSyncEligibility.cs"));
        AssertTrue(anim.Contains("StaticBuildingAnimRules.IsStaticNonAnimatedStructure"));

        string access = File.ReadAllText(Path.Combine(root, "ONI_Together/Patches/World/SideScreen/AccessControlPatches.cs"));
        AssertTrue(access.Contains("__instance.GetSetPermission(key) != permission"));

        string tcp = File.ReadAllText(Path.Combine(root, "ONI_Together/Networking/Transfer/TcpFileTransferServer.cs"));
        AssertTrue(tcp.Contains("stream.ReadTimeout = 3000;"));
        AssertTrue(tcp.Contains("Unauthenticated probe closed:"));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "ONI_Together")) && Directory.Exists(Path.Combine(dir.FullName, "Shared")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not find repository root.");
    }

    private static void AssertTrue(bool cond) { if (!cond) throw new Exception("Expected true"); }
    private static void AssertFalse(bool cond) { if (cond) throw new Exception("Expected false"); }
    private static void AssertEq<T>(T expected, T actual)
    {
        if (!Equals(expected, actual))
            throw new Exception($"Expected {expected}, got {actual}");
    }
}

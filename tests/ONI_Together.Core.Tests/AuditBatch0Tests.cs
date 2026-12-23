#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using Shared.Commands;
using Shared.Perf;
using Shared.SharedUniverse;

/// <summary>Audit 2026-12-22, batch 0: saves during a live rollback, ownership of rockets and rail guns, swap commands, damaged saves.</summary>
internal static class AuditBatch0Tests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("AUD0 S1-03: the colony may be saved only while nothing reloads, hard-syncs, snapshots or swaps it", MaySaveNowTruthTable),
        ("AUD0 S1-01: a rocket on the planet rules out the in-place rollback", RocketRulesOutLiveSwap),
        ("AUD0 S1-01: the same docked rocket in both saves is reported although it is no conflict", DockedRocketIsReported),
        ("AUD0 S7-01: a rail gun belongs to its planet, a starmap craft with the same component does not", RailGunBelongsToItsPlanet),
        ("AUD0 S7-01: teardown and save must claim the same prefab counts", OwnershipMismatchIsDescribed),
        ("AUD0 S7-01: a stored duplicant and its proxy belong to the tank, not the origin", StoredProxyOwnership),
        ("AUD0 S1-04: commands on a planet being rolled back are refused, other planets are not", SwapGateRefusesOnlyThatPlanet),
        ("AUD0 S1-02: nothing enters the command pipeline from inside a swap or a correction", CaptureRules),
        ("AUD0 S7-04: a whole save verifies, a cut or altered one does not", SaveVerifierFindsDamage),
        ("AUD0 S7-15: a host never falls back to a leftover world after a failed load", WorldGenFallbackTruthTable),
        ("AUD0 S7-15: the next save to load is the newest one of the same colony that has not failed", RecoveryCandidatesInOrder),
        ("AUD0 S3-02: a rolled-back printing pod survives the next save only through the model", RolledBackPodGoesThroughTheModel),
    };

    private static void MaySaveNowTruthTable()
    {
        for (int bits = 0; bits < 16; bits++)
        {
            bool reloading = (bits & 1) != 0, hardSync = (bits & 2) != 0, snapshot = (bits & 4) != 0, swapping = (bits & 8) != 0;
            AssertEqual(bits == 0, HostSavePolicy.MaySaveNow(reloading, hardSync, snapshot, swapping));
        }
    }

    private static void RocketRulesOutLiveSwap()
    {
        AssertTrue(LiveWorldSwapRules.CanUseLiveSwap(isHomeWorld: true, isModuleInterior: false, hasCrossWorldConflicts: false,
            hasRocketOnWorld: false, liveSwapEnabled: true, hasActiveReloadOrSwap: false, out string none));
        AssertEqual("", none);
        AssertFalse(LiveWorldSwapRules.CanUseLiveSwap(isHomeWorld: true, isModuleInterior: false, hasCrossWorldConflicts: false,
            hasRocketOnWorld: true, liveSwapEnabled: true, hasActiveReloadOrSwap: false, out string reason));
        AssertEqual("rocket-on-world", reason);
    }

    private static void DockedRocketIsReported()
    {
        var w0 = new WorldRect(0, 0, 0, 8, 8);
        SaveFileDocument Doc(float x) => SingleWorldSaveSplicer.Parse(Protocol28WorldTimelineTests.BuildSyntheticSave(16, 8, 10, 20,
            new[] { Protocol28WorldTimelineTests.MakeRocketDoor("HabitatModuleMedium", x, 3f, id: 8001, targetWorldId: 7) }));

        var onPlanet = SingleWorldSaveSplicer.ValidateCrossWorldSafety(Doc(3f), Doc(3f), w0);
        AssertFalse(onPlanet.HasConflict);
        AssertTrue(onPlanet.LiveWorldRocketIds.Count > 0, "the live rocket must be reported");
        AssertTrue(onPlanet.HistoricalWorldRocketIds.Count > 0, "the checkpoint's rocket must be reported");

        var elsewhere = SingleWorldSaveSplicer.ValidateCrossWorldSafety(Doc(12f), Doc(12f), w0);
        AssertEqual(0, elsewhere.LiveWorldRocketIds.Count + elsewhere.HistoricalWorldRocketIds.Count);
    }

    private static SaveLoadRootRecord RailGun(float x, int id)
    {
        var rec = Protocol28WorldTimelineTests.MakeEntityWithInlineStorage("RailGun", x, 3f, id, id + 1);
        rec.Components.Add(new SaveComponentBlob { TypeName = "BuildingComplete", RawBytes = new byte[4] });
        rec.Components.Add(new SaveComponentBlob { TypeName = "ClusterDestinationSelector", RawBytes = new byte[8] });
        return rec;
    }

    private static SaveLoadRootRecord Craft(int id)
    {
        // At the origin like every starmap object, which lies inside world 0's rect.
        var rec = Protocol28WorldTimelineTests.MakeEntity("Clustercraft", 0f, 0f, id);
        rec.Components.Add(new SaveComponentBlob { TypeName = "Clustercraft", RawBytes = new byte[4] });
        rec.Components.Add(new SaveComponentBlob { TypeName = "ClusterDestinationSelector", RawBytes = new byte[8] });
        return rec;
    }

    private static void RailGunBelongsToItsPlanet()
    {
        var options = new SingleWorldSpliceOptions { TargetWorld = new WorldRect(0, 0, 0, 8, 8) };
        byte[] hist = Protocol28WorldTimelineTests.BuildSyntheticSave(16, 8, 10, 20, new[] { RailGun(3f, 700), Craft(900) });
        byte[] live = Protocol28WorldTimelineTests.BuildSyntheticSave(16, 8, 11, 22, new[] { RailGun(3f, 700), RailGun(11f, 710), Craft(900) });

        var extract = SingleWorldSaveSplicer.ExtractTargetWorldForLiveSwap(SingleWorldSaveSplicer.Parse(live), SingleWorldSaveSplicer.Parse(hist), options);
        var guns = extract.EntityGroups.Find(g => g.PrefabTag == "RailGun");
        AssertTrue(guns != null && guns.Records.Count == 1, "the checkpoint's rail gun is in the payload");
        AssertTrue(extract.EntityGroups.Find(g => g.PrefabTag == "Clustercraft") == null, "a starmap craft is never swapped");
        AssertEqual(1, extract.LiveOwnedPrefabCounts["RailGun"]); // the other planet's gun is not counted
        AssertFalse(extract.LiveOwnedPrefabCounts.ContainsKey("Clustercraft"));

        // The full splice: a gun torn down since the checkpoint comes back, the other planet's gun and the craft stay.
        byte[] torn = Protocol28WorldTimelineTests.BuildSyntheticSave(16, 8, 11, 22, new[] { RailGun(11f, 710), Craft(900) });
        var res = SingleWorldSaveSplicer.Splice(torn, hist, options);
        AssertTrue(res.Success, res.Error);
        var output = SingleWorldSaveSplicer.Parse(res.OutputSaveBytes!);
        AssertEqual(2, output.Ksav.Groups.Find(g => g.PrefabTag == "RailGun")?.Records.Count ?? 0);
        AssertEqual(1, output.Ksav.Groups.Find(g => g.PrefabTag == "Clustercraft")?.Records.Count ?? 0);
    }

    private static void StoredProxyOwnership()
    {
        var tank = Protocol28WorldTimelineTests.MakeEntity("CryoTank", 12f, 3f, 800);
        tank.Components.Add(new SaveComponentBlob { TypeName = "MinionStorage", RawBytes = BitConverter.GetBytes(801) });
        var stored = Protocol28WorldTimelineTests.MakeEntity("StoredMinion", 0f, 0f, 801);
        stored.Components.Add(new SaveComponentBlob { TypeName = "StoredMinionIdentity", RawBytes = new byte[4] });
        var proxy = Protocol28WorldTimelineTests.MakeEntity("MinionAssignablesProxy", 0f, 0f, 802);
        proxy.Components.Add(new SaveComponentBlob { TypeName = "MinionAssignablesProxy", RawBytes = BitConverter.GetBytes(801) });
        byte[] bytes = Protocol28WorldTimelineTests.BuildSyntheticSave(16, 8, 11, 22, new[] { tank, stored, proxy });
        foreach (int id in new[] { 0, 4 })
        {
            var options = new SingleWorldSpliceOptions
            {
                TargetWorld = new WorldRect(id, id == 0 ? 0 : 8, 0, 8, 8),
                ReadMinionStorageTargetIds = (_, raw) => new List<int> { BitConverter.ToInt32(raw, 0) },
            };
            var extract = SingleWorldSaveSplicer.ExtractTargetWorldForLiveSwap(
                SingleWorldSaveSplicer.Parse(bytes), SingleWorldSaveSplicer.Parse(bytes), options);
            foreach (string prefab in new[] { "StoredMinion", "MinionAssignablesProxy" })
            {
                AssertEqual(id == 4, extract.LiveOwnedPrefabCounts.ContainsKey(prefab));
                AssertEqual(id == 4, extract.EntityGroups.Exists(group => group.PrefabTag == prefab));
            }
        }
    }

    private static void OwnershipMismatchIsDescribed()
    {
        var a = new Dictionary<string, int> { ["Door"] = 2, ["RailGun"] = 1 };
        AssertEqual("", LiveWorldSwapRules.DescribeOwnershipMismatch(a, new Dictionary<string, int> { ["RailGun"] = 1, ["Door"] = 2 }));
        AssertEqual("", LiveWorldSwapRules.DescribeOwnershipMismatch(null, null));
        AssertEqual("", LiveWorldSwapRules.DescribeOwnershipMismatch(new Dictionary<string, int>(), new Dictionary<string, int> { ["Door"] = 0 }));
        AssertEqual("RailGun live=1 save=0", LiveWorldSwapRules.DescribeOwnershipMismatch(a, new Dictionary<string, int> { ["Door"] = 2 }));
        AssertEqual("Bed live=0 save=3, Door live=2 save=1", LiveWorldSwapRules.DescribeOwnershipMismatch(a,
            new Dictionary<string, int> { ["Door"] = 1, ["RailGun"] = 1, ["Bed"] = 3 }));

        var many = new Dictionary<string, int>();
        for (int i = 0; i < 12; i++) many["P" + i.ToString("00")] = 1;
        string text = LiveWorldSwapRules.DescribeOwnershipMismatch(many, null);
        AssertTrue(text.EndsWith("P07 live=1 save=0, and 4 more"), text);
    }

    private static void SwapGateRefusesOnlyThatPlanet()
    {
        AssertFalse(SwapCommandGate.ShouldRefuse(pendingAck: false, swapping: false, cellInRect: false));
        AssertFalse(SwapCommandGate.ShouldRefuse(pendingAck: false, swapping: false, cellInRect: true));
        AssertFalse(SwapCommandGate.ShouldRefuse(pendingAck: false, swapping: true, cellInRect: false)); // another planet stays playable
        AssertTrue(SwapCommandGate.ShouldRefuse(pendingAck: false, swapping: true, cellInRect: true));
        AssertTrue(SwapCommandGate.ShouldRefuse(pendingAck: true, swapping: false, cellInRect: false)); // done on the host, a client still loads it
    }

    private static void CaptureRules()
    {
        AssertTrue(CommandCaptureRules.MayCapture(inSwapScope: false, applying: false));
        AssertFalse(CommandCaptureRules.MayCapture(inSwapScope: true, applying: false));
        AssertFalse(CommandCaptureRules.MayCapture(inSwapScope: false, applying: true));
        AssertFalse(CommandCaptureRules.MayCapture(inSwapScope: true, applying: true));
    }

    private static void SaveVerifierFindsDamage()
    {
        byte[] whole = Protocol28WorldTimelineTests.BuildSyntheticSave(64, 64, 10, 20, new[] { RailGun(3f, 700) });
        AssertTrue(SaveFileVerifier.VerifySaveBytes(whole, out string ok), ok);
        AssertEqual("", ok);

        int headerSize = BitConverter.ToInt32(whole, 4);
        AssertDamaged(null);
        AssertDamaged(Array.Empty<byte>());
        AssertDamaged(Head(whole, 16));
        AssertDamaged(Head(whole, 16 + headerSize));          // header only, as a failed background write leaves it
        AssertDamaged(Head(whole, 16 + headerSize + 9));      // inside the directory
        AssertDamaged(Head(whole, whole.Length / 2));         // disk full half way
        AssertDamaged(Head(whole, whole.Length - 1));

        byte[] wrongSum = (byte[])whole.Clone();
        wrongSum[^1] ^= 0x5A;                                  // the Adler-32 at the end
        AssertDamaged(wrongSum);
        byte[] noZlib = (byte[])whole.Clone();
        noZlib[BodyStart(whole)] = 0;
        AssertDamaged(noZlib);
        byte[] wrongFlag = (byte[])whole.Clone();
        Array.Clear(wrongFlag, 12, 4);
        AssertDamaged(wrongFlag);

        var rawDoc = SingleWorldSaveSplicer.Parse(whole);
        rawDoc.IsCompressed = 0;
        using var prefix = new MemoryStream();
        using (var writer = new BinaryWriter(prefix, System.Text.Encoding.UTF8, leaveOpen: true))
            SingleWorldSaveSplicer.WriteKleiString(writer, "world");
        rawDoc.PrefixSection = prefix.ToArray();
        byte[] raw = SingleWorldSaveSplicer.Write(rawDoc);
        AssertTrue(SaveFileVerifier.VerifySaveBytes(raw, out string rawError), rawError);
        AssertDamaged(Head(raw, BodyStart(raw) + 1));
        AssertDamaged(Head(raw, BodyStart(raw) + 9));

        string path = Path.Combine(Path.GetTempPath(), "oni_together_verify_" + Guid.NewGuid().ToString("N") + ".sav");
        AssertFalse(SaveFileVerifier.VerifySaveFile(path, out string missing));
        AssertEqual("file not found", missing);
        try
        {
            File.WriteAllBytes(path, whole);
            AssertTrue(SaveFileVerifier.VerifySaveFile(path, out string file), file);
            File.WriteAllBytes(path, Head(whole, whole.Length / 2));
            AssertFalse(SaveFileVerifier.VerifySaveFile(path, out _));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void AssertDamaged(byte[]? data)
    {
        AssertFalse(SaveFileVerifier.VerifySaveBytes(data, out string error), $"a damaged save of {data?.Length ?? 0} bytes passed");
        AssertTrue(error.Length > 0, "no reason given");
    }

    private static byte[] Head(byte[] data, int count)
    {
        var part = new byte[count];
        Buffer.BlockCopy(data, 0, part, 0, count);
        return part;
    }

    private static int BodyStart(byte[] save)
    {
        using var ms = new MemoryStream(save, writable: false);
        using var r = new BinaryReader(ms);
        ms.Position = 16 + BitConverter.ToInt32(save, 4);
        SingleWorldSaveSplicer.ReadKSerializationDirectory(r);
        return (int)ms.Position;
    }

    private static void WorldGenFallbackTruthTable()
    {
        for (int bits = 0; bits < 32; bits++)
        {
            bool requested = (bits & 1) != 0, failed = (bits & 2) != 0, client = (bits & 4) != 0, host = (bits & 8) != 0, dedicated = (bits & 16) != 0;
            bool expected = client || (requested && failed && (host || dedicated));
            AssertEqual(expected, SaveLoadRecoveryRules.ShouldBlockWorldGenFallback(requested, failed, client, host, dedicated));
        }
        // A real new game (no save asked for) still generates its world, also on a host.
        AssertFalse(SaveLoadRecoveryRules.ShouldBlockWorldGenFallback(saveWasRequested: false, loadFailed: false, isClientLoad: false, willHost: true, isDedicated: true));
        // Single player keeps the game's own behaviour.
        AssertFalse(SaveLoadRecoveryRules.ShouldBlockWorldGenFallback(saveWasRequested: true, loadFailed: true, isClientLoad: false, willHost: false, isDedicated: false));
    }

    private static void RecoveryCandidatesInOrder()
    {
        static SaveCandidate C(string path, long time, string colony) => new SaveCandidate { Path = path, WriteTimeUtcTicks = time, ColonyId = colony };
        var all = new List<SaveCandidate>
        {
            C("a/X.sav.bak", 30, "id-1"),
            C("a/auto_save/X Cycle 5.sav", 50, "id-1"),
            C("a/Y.sav", 60, "id-2"),
            C("a/unreadable.sav", 70, ""),
            C("a/oni_together_checkpoints/cp_1.sav", 40, "ID-1"),
        };
        string Order(string? colony, bool ownFolder, params string[] failed)
            => string.Join("|", SaveLoadRecoveryRules.OrderCandidates(all, colony, ownFolder, failed).ConvertAll(c => c.Path));

        AssertEqual("a/auto_save/X Cycle 5.sav|a/oni_together_checkpoints/cp_1.sav|a/X.sav.bak", Order("id-1", ownFolder: false));
        AssertEqual("a/oni_together_checkpoints/cp_1.sav|a/X.sav.bak", Order("id-1", ownFolder: true, "A/AUTO_SAVE/x cycle 5.sav"));
        // The damaged file does not even tell its colony: its own folder counts, a folder shared by colonies does not.
        AssertEqual("a/unreadable.sav|a/Y.sav|a/auto_save/X Cycle 5.sav|a/oni_together_checkpoints/cp_1.sav|a/X.sav.bak", Order("", ownFolder: true));
        AssertEqual("", Order(null, ownFolder: false));
        AssertEqual(0, SaveLoadRecoveryRules.OrderCandidates(null, "id-1", true, null).Count);
    }

    private static void RolledBackPodGoesThroughTheModel()
    {
        var model = new WorldImmigrationModel { Mode = ImmigrationMode.PerWorld };
        model.Set(0, 900f, false, 4);
        model.Set(3, 0f, true, 7);

        // What the rollback does: the checkpoint's values go into the model, and the next save and load keep them.
        model.Set(3, 512.5f, false, 6);
        var loaded = new WorldImmigrationModel();
        AssertEqual(0, loaded.Restore(model.Capture()).Count);
        AssertEqual(512.5f, loaded.Find(3)!.TimeRemaining);
        AssertFalse(loaded.IsAvailable(3));
        AssertEqual(6, loaded.Find(3)!.SpawnIdx);
        AssertEqual(900f, loaded.Find(0)!.TimeRemaining);

        // What it did before: only the saved lists were changed. The model does not see that and overwrites them on the save.
        var lists = model.Capture();
        lists.TimeRemaining[lists.WorldIds.IndexOf(3)] = 100f;
        lists.AvailableWorldIds.Add(3);
        AssertEqual(512.5f, model.Find(3)!.TimeRemaining);
        AssertFalse(model.IsAvailable(3));
        var saved = model.Capture();
        AssertEqual(512.5f, saved.TimeRemaining[saved.WorldIds.IndexOf(3)]);
        AssertFalse(saved.AvailableWorldIds.Contains(3));
    }

    private static void AssertTrue(bool cond, string? msg = null) { if (!cond) throw new Exception(msg ?? "Expected true"); }
    private static void AssertFalse(bool cond, string? msg = null) { if (cond) throw new Exception(msg ?? "Expected false"); }
    private static void AssertEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"Expected '{expected}', got '{actual}'");
    }
}

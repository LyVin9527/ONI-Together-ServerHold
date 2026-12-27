#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Shared.ServerMode;
using Shared.SharedUniverse;
using Shared.Sync;

/// <summary>Audit 2026-12-22, batch 1: a live rollback keeps goods, ids, references and clocks right, and always has a way out.</summary>
internal static class AuditBatch1Tests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("R1-07: a deployed lander is not also restored inside its module", DeployedLander),
        ("AUD1 S7-02: goods sent away since the checkpoint are not restored a second time", GoodsSentAwayAreLeftOut),
        ("AUD1 S7-02: a pile of which only the rest was sent away comes back without that rest", RestOfAPileSentAway),
        ("AUD1 S7-02: goods brought in since the checkpoint are reported as lost", GoodsBroughtInAreReported),
        ("AUD1 S7-02: a landed payload emptied since the checkpoint comes back, one in space or still there does not", LandedPayloadComesBack),
        ("AUD1 S7-02: the mail ledger keeps the last 64 arrivals and finds those that crossed the planet's border", MailLedger),
        ("AUD1 S7-02: a consequence is explained once and confirmed by asking again in time", ConfirmByRepeating),
        ("AUD1 S1-08: a failed swap tries the splice, then the save before it, then holds the game", FallbackPlan),
        ("AUD1 S7-07: a planet's own buildings keep their NetIds, its loose items do not", BuildingsKeepTheirNetIds),
        ("AUD1 S7-08: a swap payload keeps its ids, so a planter still means its own plant", PayloadKeepsItsIds),
        ("AUD1 S7-08: a full splice refuses clashing buildings and renumbers clashing items", FullSpliceRefusesClashingIds),
        ("AUD1 S7-09: an id plan rewrites the keys of a door's permissions", PlanRewritesKeys),
        ("AUD1 S7-11: a full splice leaves no NetId twice", FullSpliceDeduplicatesNetIds),
        ("AUD1 S7-05: a spliced save is read back before it is used", SplicedSaveIsReadBack),
        ("AUD1 S7-05: work files of the checkpoint folder are told from checkpoints", WorkFilesAreRecognized),
        ("AUD1 S7-14: the active save path is set back only when a load was meant for another", ActivePathAfterLoad),
        ("AUD1 S3-06: morale stamps are moved before the expired ones go", ShiftBeforeExpiry),
        ("AUD1 S3-10: docked interiors move with a resume, not with a rollback", ShiftTargetsOfARollback),
        ("AUD1 S1-14: the host forgets the replaced world's logic senders", CollectorForgetsSwappedWorld),
        ("AUD1 S1-14: a restored duplicant goes back to its owner's schedule", SchedulePick),
        ("AUD1 S1-14: only a flood of spawn errors fails a swap", SpawnErrorThreshold),
    };

    // World 0 is x 0..7, world 1 is x 8..15 of a 16x8 grid.
    private static readonly WorldRect W0 = new WorldRect(0, 0, 0, 8, 8);

    private static SaveLoadRootRecord Entity(string tag, float x, int id, int netId, params string[] components)
    {
        var rec = Protocol28WorldTimelineTests.MakeEntity(tag, x, 2f, id);
        rec.Components.Add(new SaveComponentBlob { TypeName = SaveLoadRootRecord.NetworkIdentityTypeName, RawBytes = BitConverter.GetBytes(netId) });
        foreach (string c in components)
            rec.Components.Add(new SaveComponentBlob { TypeName = c, RawBytes = new byte[4] });
        return rec;
    }

    private static SaveLoadRootRecord Item(string tag, float x, int id, int netId = 1) => Entity(tag, x, id, netId, "Pickupable");

    private static SaveLoadRootRecord Locker(float x, int id, int storedId) => Protocol28WorldTimelineTests.MakeEntityWithInlineStorage("StorageLocker", x, 2f, id, storedId);

    private static byte[] Save(params SaveLoadRootRecord[] entities) => Protocol28WorldTimelineTests.BuildSyntheticSave(16, 8, 10, 20, entities);

    private static TargetWorldLiveSwapExtract Extract(byte[] live, byte[] hist, IEnumerable<int>? liveNetIds = null)
        => SingleWorldSaveSplicer.ExtractTargetWorldForLiveSwap(SingleWorldSaveSplicer.Parse(live), SingleWorldSaveSplicer.Parse(hist),
            new SingleWorldSpliceOptions { TargetWorld = W0 }, liveNetIds);

    private static SaveFileDocument SpliceOk(byte[] live, byte[] hist, out SingleWorldSpliceResult result)
    {
        result = SingleWorldSaveSplicer.Splice(live, hist, new SingleWorldSpliceOptions { TargetWorld = W0 });
        AssertTrue(result.Success, result.Error);
        return SingleWorldSaveSplicer.Parse(result.OutputSaveBytes);
    }

    private static List<SaveLoadRootRecord> Records(List<KsavPrefabGroup> groups, string tag) => groups.Find(g => g.PrefabTag == tag)?.Records ?? new List<SaveLoadRootRecord>();

    private static int IdOf(SaveLoadRootRecord rec) => rec.TryReadKPrefabInstanceId(out int id) ? id : 0;

    private static int NetIdOf(SaveLoadRootRecord rec) => rec.TryReadNetworkIdentityNetId(out int id) ? id : 0;

    private static int StoredCount(SaveLoadRootRecord locker) => BitConverter.ToInt32(locker.FindComponent("Storage")!.RawBytes, 10);

    private static void DeployedLander()
    {
        byte[] hist = Save(Protocol28WorldTimelineTests.MakeEntityWithInlineStorage("Module", 3f, 2f, 600, 601, "ScoutLander"));
        byte[] live = Save(Entity("ScoutLander", 10f, 601, 300));
        var extract = Extract(live, hist);
        AssertEqual(0, StoredCount(Records(extract.EntityGroups, "Module")[0]));
        var output = SpliceOk(live, hist, out var result);
        AssertEqual("ScoutLander", result.CrossedItems.LeftOut.Single());
        AssertEqual(0, StoredCount(Records(output.Ksav.Groups, "Module")[0]));
        AssertEqual(1, Records(output.Ksav.Groups, "ScoutLander").Count);
    }

    private static void GoodsSentAwayAreLeftOut()
    {
        // At the checkpoint: a loose suit, and a stack in a locker of world 0. Now both lie on world 1 (the locker there holds the stack).
        byte[] hist = Save(Item("Atmo_Suit", 2f, 500), Item("SandStone", 3f, 501), Locker(4f, 600, 601));
        byte[] live = Save(Item("Atmo_Suit", 10f, 500), Item("SandStone", 3f, 501), Locker(4f, 600, 777), Locker(12f, 610, 601));

        var extract = Extract(live, hist);
        AssertEqual(2, extract.CrossedItems.LeftOut.Count);
        AssertEqual(0, extract.CrossedItems.Vanishing.Count);
        AssertEqual(0, Records(extract.EntityGroups, "Atmo_Suit").Count);
        AssertEqual(1, Records(extract.EntityGroups, "SandStone").Count);
        AssertEqual(0, StoredCount(Records(extract.EntityGroups, "StorageLocker")[0]));

        var output = SpliceOk(live, hist, out var result);
        AssertEqual(2, result.CrossedItems.LeftOut.Count);
        AssertEqual(1, Records(output.Ksav.Groups, "Atmo_Suit").Count);
        AssertEqual(1, Records(output.Ksav.Groups, "StorageLocker").Sum(StoredCount));
    }

    /// <summary>PrimaryElement as the game writes it: its only serialized property, Units, comes last.</summary>
    private static SaveLoadRootRecord Pile(string tag, float x, int id, float units)
    {
        var rec = Item(tag, x, id);
        var raw = new byte[21];
        BitConverter.GetBytes(units).CopyTo(raw, 17);
        rec.Components.RemoveAll(c => c.TypeName == "PrimaryElement");
        rec.Components.Add(new SaveComponentBlob { TypeName = "PrimaryElement", RawBytes = raw });
        return rec;
    }

    private static float UnitsOf(SaveLoadRootRecord rec) => BitConverter.ToSingle(rec.FindComponent("PrimaryElement")!.RawBytes, 17);

    private static void RestOfAPileSentAway()
    {
        // 20 t at the checkpoint; 19 t were used up on world 0, and the last ton lies on world 1 under the pile's own id.
        byte[] hist = Save(Pile("SandStone", 2f, 500, 20000f), Pile("Dirt", 3f, 501, 5f));
        byte[] live = Save(Pile("SandStone", 10f, 500, 1000f), Pile("Dirt", 11f, 501, 8f)); // the dirt was merged into a larger pile there

        var extract = Extract(live, hist);
        var back = Records(extract.EntityGroups, "SandStone");
        AssertEqual(1, back.Count);
        AssertEqual(19000f, UnitsOf(back[0]));
        AssertEqual(500, IdOf(back[0])); // as everything in a payload; the ton on world 1 gets out of its way (PayloadKeepsItsIds)
        AssertEqual(0, Records(extract.EntityGroups, "Dirt").Count);
        AssertEqual("Dirt,SandStone", string.Join(",", extract.CrossedItems.LeftOut.OrderBy(t => t, StringComparer.Ordinal)));

        var output = SpliceOk(live, hist, out _);
        var both = Records(output.Ksav.Groups, "SandStone");
        AssertEqual(2, both.Count);
        AssertEqual(20000f, both.Sum(UnitsOf));
        AssertTrue(IdOf(both[0]) != IdOf(both[1]));
        AssertEqual(1, Records(output.Ksav.Groups, "Dirt").Count);
    }

    private static void GoodsBroughtInAreReported()
    {
        // At the checkpoint on world 1 (one loose, one stored), now on world 0: the rollback takes them away with the planet's state.
        byte[] hist = Save(Item("Atmo_Suit", 10f, 500), Locker(12f, 610, 601), Locker(4f, 600, 777));
        byte[] live = Save(Item("Atmo_Suit", 2f, 500), Locker(12f, 610, 888), Locker(4f, 600, 601));

        var extract = Extract(live, hist);
        AssertEqual(0, extract.CrossedItems.LeftOut.Count);
        AssertEqual("Atmo_Suit,SandStone", string.Join(",", extract.CrossedItems.Vanishing.OrderBy(t => t, StringComparer.Ordinal)));
        AssertEqual(1, StoredCount(Records(extract.EntityGroups, "StorageLocker")[0]));

        SpliceOk(live, hist, out var result);
        AssertEqual(2, result.CrossedItems.Vanishing.Count);
    }

    private static void LandedPayloadComesBack()
    {
        // Landed on world 0 and emptied since (700), landed and still there (701), in space at the checkpoint (702).
        byte[] hist = Save(Entity("RailGunPayload", 2f, 700, 1, "Pickupable"), Entity("RailGunPayload", 3f, 701, 2, "Pickupable"), Entity("RailGunPayload", -1f, 702, 3, "Pickupable"));
        byte[] live = Save(Entity("RailGunPayload", 3f, 701, 2, "Pickupable"));

        var restored = Records(Extract(live, hist).EntityGroups, "RailGunPayload");
        AssertEqual("700", string.Join(",", restored.Select(IdOf)));

        var output = Records(SpliceOk(live, hist, out _).Ksav.Groups, "RailGunPayload");
        AssertEqual("700,701", string.Join(",", output.Select(IdOf).OrderBy(i => i)));
    }

    private static void MailLedger()
    {
        var ledger = new PodMailLedger();
        for (int i = 1; i <= 70; i++)
            ledger.Add(new MailDelivery { Id = i, FromWorld = i % 2, ToWorld = 2, DeliveredAt = i * 10f, ItemCount = 1, Mass = 5f });
        AssertEqual(PodMailLedger.MaxEntries, ledger.Entries.Count);
        AssertEqual(7, ledger.Entries[0].Id);
        ledger.Add(new MailDelivery { Id = 71, FromWorld = 3, ToWorld = 3, DeliveredAt = 900f }); // back to its sender: nothing crossed

        AssertEqual("68,70", string.Join(",", ledger.CrossedSince(0, 670.0).Select(d => d.Id)));
        AssertEqual(4, ledger.CrossedSince(2, 660.0).Count);
        AssertEqual(0, ledger.CrossedSince(3, 0.0).Count);
        AssertEqual(0, ledger.CrossedSince(2, 700.0).Count); // delivered at the very time of the checkpoint: already in it

        var copy = new PodMailLedger();
        var e = ledger.Entries;
        copy.Restore(e.Select(d => d.Id).ToList(), e.Select(d => d.FromWorld).ToList(), e.Select(d => d.ToWorld).ToList(),
            e.Select(d => d.DeliveredAt).ToList(), e.Select(d => d.ItemCount).ToList(), e.Select(d => d.Mass).Take(e.Count - 1).ToList());
        AssertEqual(e.Count - 1, copy.Entries.Count); // lists of different length: the common part
        AssertEqual(e[5].DeliveredAt, copy.Entries[5].DeliveredAt);
        copy.Restore(null, null, null, null, null, null); // a save from before the ledger
        AssertEqual(0, copy.Entries.Count);

        string text = PodMailLedger.Describe(ledger.CrossedSince(2, 0.0), 2, w => "W" + w, maxLines: 2);
        AssertTrue(text.StartsWith("#8 W0→W2：1 件 5 kg，回档后会消失\n#9 W1→W2") && text.EndsWith("……另有 61 单"), text);
        AssertTrue(PodMailLedger.Describe(ledger.CrossedSince(0, 690.0), 0, w => "W" + w).EndsWith("两边各有一份"));
    }

    private static void ConfirmByRepeating()
    {
        var confirm = new RepeatConfirmation(60.0);
        AssertFalse(confirm.Confirm("a|w0|cp1", 100.0));
        AssertFalse(confirm.Confirm("a|w0|cp2", 101.0)); // another checkpoint is another question
        AssertTrue(confirm.Confirm("a|w0|cp1", 160.0));
        AssertFalse(confirm.Confirm("a|w0|cp1", 161.0)); // used up
        AssertFalse(confirm.Confirm("a|w0|cp1", 222.0)); // too late
        AssertTrue(confirm.Confirm("a|w0|cp1", 230.0));
        AssertFalse(confirm.Confirm("b|w0|cp1", 300.0));
        AssertFalse(confirm.Confirm("b|w0|cp1", 300.5)); // the panel sent it again after a timeout: nobody has read the answer
        AssertTrue(confirm.Confirm("b|w0|cp1", 310.0));
    }

    private static void FallbackPlan()
    {
        foreach (bool splice in new[] { false, true })
            foreach (bool pre in new[] { false, true })
                AssertEqual(SwapFallbackStep.Done, SwapFallbackPlan.Next(splice, reloadAccepted: true, pre));
        AssertEqual(SwapFallbackStep.LoadSplice, SwapFallbackPlan.Next(spliceOk: true, reloadAccepted: false, preReloadExists: true));
        AssertEqual(SwapFallbackStep.LoadSplice, SwapFallbackPlan.Next(spliceOk: true, reloadAccepted: false, preReloadExists: false));
        AssertEqual(SwapFallbackStep.LoadPreReload, SwapFallbackPlan.Next(spliceOk: false, reloadAccepted: false, preReloadExists: true));
        AssertEqual(SwapFallbackStep.HoldAndAlert, SwapFallbackPlan.Next(spliceOk: false, reloadAccepted: false, preReloadExists: false));
    }

    private static void BuildingsKeepTheirNetIds()
    {
        byte[] hist = Save(Entity("Door", 2f, 500, 1111, "BuildingComplete"), Item("SandStone", 3f, 501, 2222));
        byte[] live = Save(Entity("Door", 2f, 500, 1111, "BuildingComplete"), Item("SandStone", 3f, 501, 2222), Entity("Door", 10f, 502, 3333, "BuildingComplete"));

        // The registry of the running game holds every live NetId, the planet's own ones included.
        var extract = Extract(live, hist, new[] { 1111, 2222, 3333 });
        AssertEqual(1111, NetIdOf(Records(extract.EntityGroups, "Door")[0]));
        int stone = NetIdOf(Records(extract.EntityGroups, "SandStone")[0]);
        AssertTrue(stone != 0 && stone != 2222 && stone != 1111 && stone != 3333);
        AssertEqual(1, extract.DeduplicatedNetIds);

        // Somebody else holds the door's NetId: it has to change after all.
        byte[] taken = Save(Entity("Door", 2f, 500, 1111, "BuildingComplete"), Entity("Door", 10f, 502, 1111, "BuildingComplete"));
        AssertTrue(NetIdOf(Records(Extract(taken, hist, new[] { 1111 }).EntityGroups, "Door")[0]) != 1111);
    }

    private static void PayloadKeepsItsIds()
    {
        // The planter's plantRef is opaque bytes with its plant's id 500; in the live timeline 500 is a stone on world 1.
        var planter = Entity("PlanterBox", 2f, 499, 10, "BuildingComplete");
        planter.Components.Add(new SaveComponentBlob { TypeName = "PlantablePlot", RawBytes = BitConverter.GetBytes(500) });
        byte[] hist = Save(planter, Entity("PrickleFlower", 2f, 500, 11));
        byte[] live = Save(Item("SandStone", 10f, 500, 12));

        var extract = Extract(live, hist);
        AssertEqual(500, IdOf(Records(extract.EntityGroups, "PrickleFlower")[0]));
        AssertEqual(500, BitConverter.ToInt32(Records(extract.EntityGroups, "PlanterBox")[0].FindComponent("PlantablePlot")!.RawBytes, 0));
        AssertEqual(0, extract.DeduplicatedInstanceIds);

        // Every machine moves its own live object out of the way before the payload spawns.
        int next = 501;
        var plan = LiveWorldSwapRules.PlanClientKPrefabIdRelocations(new[] { 499, 500 }, new HashSet<int> { 500 }, ref next);
        AssertTrue(plan.Count == 1 && plan[500] > 501 && next > plan[500]);
    }

    private static void FullSpliceRefusesClashingIds()
    {
        byte[] live = Save(Item("SandStone", 10f, 500));
        var refused = SingleWorldSaveSplicer.Splice(live, Save(Entity("Ladder", 2f, 500, 5, "BuildingComplete")), new SingleWorldSpliceOptions { TargetWorld = W0 });
        AssertFalse(refused.Success);
        AssertTrue(refused.Error.Contains("另一条时间线"), refused.Error);

        // An item of another kind with the same id: nothing refers to it, it just gets a new one, above the running game's counter.
        var options = new SingleWorldSpliceOptions { TargetWorld = W0, MinNewInstanceId = 200000 };
        var renumbered = SingleWorldSaveSplicer.Splice(live, Save(Item("Dirt", 2f, 500)), options);
        AssertTrue(renumbered.Success, renumbered.Error);
        AssertEqual(1, renumbered.DeduplicatedInstanceIds);
        AssertEqual(200001, IdOf(Records(SingleWorldSaveSplicer.Parse(renumbered.OutputSaveBytes).Ksav.Groups, "Dirt")[0]));
    }

    private static void PlanRewritesKeys()
    {
        var permissions = new List<KeyValuePair<int, string>> { new(10, "Both"), new(11, "GoLeft"), new(12, "Neither") };
        var replaced = LiveWorldSwapRules.RemapKeys(permissions, new Dictionary<int, int> { [11] = 911, [99] = 999 });
        AssertEqual("11", string.Join(",", replaced));
        AssertEqual("10:Both 911:GoLeft 12:Neither", string.Join(" ", permissions.Select(p => p.Key + ":" + p.Value)));
        AssertEqual(0, LiveWorldSwapRules.RemapKeys<string>(null, new Dictionary<int, int> { [1] = 2 }).Count);

        var mail = new PodMailModel();
        mail.Add(2, 3, 0f, 100f, new[] { 11, 12 });
        AssertEqual(1, mail.RemapItems(new Dictionary<int, int> { [11] = 911 }));
        AssertEqual("911,12", string.Join(",", mail.Shipments[0].ItemIds));
    }

    private static void FullSpliceDeduplicatesNetIds()
    {
        // The same NetId on both planets: two things cannot share a registry slot after the load.
        byte[] hist = Save(Item("Dirt", 2f, 500, 4242), Entity("Door", 3f, 501, 4243, "BuildingComplete"));
        byte[] live = Save(Item("SandStone", 10f, 600, 4242), Entity("Door", 3f, 501, 4243, "BuildingComplete"));
        var output = SpliceOk(live, hist, out var result);
        AssertEqual(1, result.DeduplicatedNetIds);
        AssertEqual(4242, NetIdOf(Records(output.Ksav.Groups, "SandStone")[0]));
        AssertEqual(4243, NetIdOf(Records(output.Ksav.Groups, "Door")[0]));
        var netIds = output.Ksav.Groups.SelectMany(g => g.Records).Select(NetIdOf).Where(n => n != 0).ToList();
        AssertEqual(netIds.Count, netIds.Distinct().Count());
    }

    private static void SplicedSaveIsReadBack()
    {
        byte[] whole = Save(Item("SandStone", 2f, 500), Entity("Door", 3f, 501, 7, "BuildingComplete"));
        var written = SingleWorldSaveSplicer.Parse(whole);
        AssertTrue(SingleWorldSaveSplicer.CheckOutput(whole, written) == null);

        var cut = new byte[whole.Length / 2];
        Buffer.BlockCopy(whole, 0, cut, 0, cut.Length);
        AssertTrue(!string.IsNullOrEmpty(SingleWorldSaveSplicer.CheckOutput(cut, written)));
        AssertTrue(SingleWorldSaveSplicer.CheckOutput(Save(Item("SandStone", 2f, 500)), written)!.Contains("groups"));
        AssertTrue(SingleWorldSaveSplicer.CheckOutput(Protocol28WorldTimelineTests.BuildSyntheticSave(32, 8, 1, 1, Array.Empty<SaveLoadRootRecord>()), written)!.StartsWith("grid 32x8"));
    }

    private static void WorkFilesAreRecognized()
    {
        AssertTrue(QuickCheckpointRules.IsWorkFile("cp_splice_w0_20261222_101010.sav"));
        AssertTrue(QuickCheckpointRules.IsWorkFile("~adopt_0123.part"));
        AssertTrue(QuickCheckpointRules.IsWorkFile("cp_auto_20261222_101010_c0823_p10.sav.tmp"));
        AssertFalse(QuickCheckpointRules.IsWorkFile("cp_auto_20261222_101010_c0823_p10.sav"));
        AssertFalse(QuickCheckpointRules.IsWorkFile("cp_presl_20261222_101010_c0823_p10.sav.json"));
        AssertFalse(QuickCheckpointRules.IsWorkFile("至冬.sav"));
        AssertFalse(QuickCheckpointRules.IsWorkFile(null));
    }

    private static void ActivePathAfterLoad()
    {
        AssertEqual("a/b.sav", SaveLoadRecoveryRules.ActivePathAfterLoad("a/b.sav", "other/b.sav") ?? "");
        AssertEqual("A/B.sav", SaveLoadRecoveryRules.ActivePathAfterLoad("a/b.sav", "A/B.sav") ?? "");
        AssertEqual("other/b.sav", SaveLoadRecoveryRules.ActivePathAfterLoad(null, "other/b.sav") ?? "");
        AssertTrue(SaveLoadRecoveryRules.ActivePathAfterLoad(null, null) == null);
    }

    private static void ShiftBeforeExpiry()
    {
        // Stamps of the checkpoint (t = 1000), loaded at t = 4000 with a shift of 3000 and a bonus of 600 s.
        var times = new List<float> { 350f, 500f, 900f };
        AssertEqual(1, WorldTimelineShiftRules.ShiftThenExpire(times, shift: 3000f, now: 4000f, duration: 600f));
        AssertEqual("3500,3900", string.Join(",", times));
        // The old order dropped all of them before the shift.
        var unshifted = new List<float> { 350f, 500f, 900f };
        AssertEqual(3, WorldTimelineShiftRules.ShiftThenExpire(unshifted, shift: 0f, now: 4000f, duration: 600f));
    }

    private static void ShiftTargetsOfARollback()
    {
        AssertTrue(WorldTimelineShiftRules.ShiftTargets(4, new[] { 4, 17, 18 }, isRollback: false).SetEquals(new[] { 4, 17, 18 }));
        AssertTrue(WorldTimelineShiftRules.ShiftTargets(4, new[] { 4, 17, 18 }, isRollback: true).SetEquals(new[] { 4 }));
        AssertTrue(WorldTimelineShiftRules.ShiftTargets(4, null, isRollback: false).SetEquals(new[] { 4 }));
    }

    private static void CollectorForgetsSwappedWorld()
    {
        var collector = new LogicTickCollector<object>();
        object a = new object(), b = new object();
        int CellOf(object s) => ReferenceEquals(s, a) ? 3 : 60;
        collector.BeginTick(1);
        collector.Observe(a, 1, CellOf);
        collector.Observe(b, 1, CellOf);
        collector.EndTick();
        collector.ClearFrame();

        AssertEqual(1, collector.ForgetCells(cell => cell < 50));
        var keyframe = new List<LogicTickEntry>();
        collector.Snapshot(keyframe);
        AssertTrue(keyframe.Count == 1 && keyframe[0].Cell == 60, "the replaced world's old value must not go out with a keyframe");

        // The restored sender is a new object: its value goes out when its world runs again.
        collector.BeginTick(2);
        AssertTrue(collector.Observe(new object(), 0, _ => 3));
        AssertFalse(collector.Observe(b, 1, CellOf));
        collector.EndTick();
        AssertEqual(1, collector.FrameEntries.Count);
    }

    private static void SchedulePick()
    {
        var names = new List<string?> { "默认", "夜班", "默认", "默认" };
        var owners = new List<string?> { "guid:a", "guid:a", null, "guid:b" };
        AssertEqual(1, LiveWorldSwapRules.PickSchedule(1, "夜班", "guid:b", names, owners)); // place and name agree
        AssertEqual(3, LiveWorldSwapRules.PickSchedule(1, "默认", "guid:b", names, owners)); // the list was reordered: the owner's one
        AssertEqual(2, LiveWorldSwapRules.PickSchedule(1, "默认", "guid:c", names, owners)); // else a shared one
        AssertEqual(0, LiveWorldSwapRules.PickSchedule(1, "默认", null, names, null));        // no owners known: the first
        AssertEqual(1, LiveWorldSwapRules.PickSchedule(1, "已删除", "guid:b", names, owners)); // gone: the one at its place
        AssertEqual(-1, LiveWorldSwapRules.PickSchedule(9, "已删除", "guid:b", names, owners));
        AssertEqual(2, LiveWorldSwapRules.PickSchedule(2, "", "guid:b", names, owners));
    }

    private static void SpawnErrorThreshold()
    {
        AssertFalse(LiveWorldSwapRules.SpawnFailed(12500, 0));
        AssertFalse(LiveWorldSwapRules.SpawnFailed(100, 49));
        AssertFalse(LiveWorldSwapRules.SpawnFailed(12500, 1249));
        AssertTrue(LiveWorldSwapRules.SpawnFailed(12500, 1250));
        AssertTrue(LiveWorldSwapRules.SpawnFailed(100, 50));
    }

    private static void AssertTrue(bool cond, string? msg = null) { if (!cond) throw new Exception(msg ?? "Expected true"); }
    private static void AssertFalse(bool cond, string? msg = null) { if (cond) throw new Exception(msg ?? "Expected false"); }
    private static void AssertEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"Expected '{expected}', got '{actual}'");
    }
}

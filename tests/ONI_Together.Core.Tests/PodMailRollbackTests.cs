#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Shared.SharedUniverse;
using static Protocol28WorldTimelineTests;

internal static class PodMailRollbackTests
{
    internal static readonly (string Name, System.Action Run)[] All =
    {
        ("PodMail rollback Case A: same in-transit shipment preserved across rollback (offline receiver)", CaseA_SameInTransitPreserved),
        ("PodMail rollback Case B: post-T0 undelivered outgoing shipment cancelled cleanly", CaseB_PostT0OutgoingCancelled),
        ("PodMail rollback Case C: incoming in-transit shipment from another world preserved untouched", CaseC_IncomingPreserved),
        ("PodMail rollback Case D: already-delivered historical shipment stripped from Transit without resurrecting", CaseD_DeliveredHistTransitStripped),
        ("PodMail rollback Case E: incoming already-delivered shipment stays absent without blocking", CaseE_IncomingAlreadyDelivered),
        ("PodMail rollback NextId stays monotonic and multi-shipment mix handled cleanly", MultiShipmentMixAndNextId),
        ("PodMail cancel authorization allows host or sender-world owner only", CancelAuthorization),
        ("PodMail rollback ForceExcludeHistoricalItemIds strips delivered transit items in SingleWorldSaveSplicer", SplicerStripsForceExcludedStoredItem),
        ("PodMail rollback source guardrails: no blanket live/hist in-transit block, PodMailState spliced", SourceGuardrails),
    };

    private static MailSaveData MakeData(int nextId, params (int Id, int From, int To, float Dispatched, float Arrive, int[] Items)[] entries)
    {
        var d = new MailSaveData { Version = MailSaveData.CurrentVersion, NextId = nextId };
        foreach (var e in entries)
        {
            d.Ids.Add(e.Id);
            d.FromWorlds.Add(e.From);
            d.ToWorlds.Add(e.To);
            d.DispatchedAt.Add(e.Dispatched);
            d.ArriveAt.Add(e.Arrive);
            d.ItemCounts.Add(e.Items.Length);
            d.ItemIds.AddRange(e.Items);
        }
        return d;
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    private static void CaseA_SameInTransitPreserved()
    {
        // Exact 2026-12-28 scenario: shipment #14 w0->w4 sent at c1109, still waiting for paused w4 at c1118 (live & hist).
        var live = MakeData(15, (14, 0, 4, 665236f, 665536f, new[] { 90014 }));
        var hist = MakeData(15, (14, 0, 4, 665236f, 665536f, new[] { 90014 }));

        var plan = PodMailRollbackRules.BuildPlan(live, hist, new[] { 0 });
        Assert(plan.PreservedOutgoingShipmentIds.SequenceEqual(new[] { 14 }), "expected #14 preserved");
        Assert(plan.CancelledOutgoingShipmentIds.Count == 0, "expected 0 cancelled");
        Assert(plan.StrippedDeliveredOutgoingShipmentIds.Count == 0, "expected 0 stripped");
        Assert(plan.HistTransitItemIdsToStrip.Count == 0, "expected 0 stripped items");
        Assert(plan.TouchesSenderTransit, "expected TouchesSenderTransit=true");
        Assert(plan.MergedData.Ids.SequenceEqual(new[] { 14 }), "expected merged to keep #14");
        Assert(plan.MergedData.ItemIds.SequenceEqual(new[] { 90014 }), "expected merged to keep item 90014");
    }

    private static void CaseB_PostT0OutgoingCancelled()
    {
        // w0 sent #15 AFTER T0, still waiting in w0.Transit -> rolling back w0 to T0 cancels #15 cleanly.
        var live = MakeData(16, (15, 0, 4, 670000f, 670300f, new[] { 90015, 90016 }));
        var hist = MakeData(15);

        var plan = PodMailRollbackRules.BuildPlan(live, hist, new[] { 0 });
        Assert(plan.CancelledOutgoingShipmentIds.SequenceEqual(new[] { 15 }), "expected #15 cancelled");
        Assert(plan.PreservedOutgoingShipmentIds.Count == 0, "expected 0 preserved");
        Assert(plan.HistTransitItemIdsToStrip.Count == 0, "expected 0 stripped items");
        Assert(plan.TouchesSenderTransit, "expected TouchesSenderTransit=true");
        Assert(plan.MergedData.Ids.Count == 0, "expected merged to drop #15");
        Assert(plan.MergedData.NextId == 16, "expected NextId preserved at 16");
    }

    private static void CaseC_IncomingPreserved()
    {
        // w4 sent #16 to w0 after T0, still in w4.Transit -> rolling back w0 keeps #16 untouched & allows LiveWorldSwap!
        var live = MakeData(17, (16, 4, 0, 670100f, 670400f, new[] { 90020 }));
        var hist = MakeData(16);

        var plan = PodMailRollbackRules.BuildPlan(live, hist, new[] { 0 });
        Assert(!plan.TouchesSenderTransit, "incoming-only does not touch w0.Transit");
        Assert(plan.MergedData.Ids.SequenceEqual(new[] { 16 }), "expected #16 preserved");
        Assert(plan.HistTransitItemIdsToStrip.Count == 0, "expected 0 stripped items");
    }

    private static void CaseD_DeliveredHistTransitStripped()
    {
        // #14 was in w0.Transit at T0, then delivered to w4 before T1 (and maybe consumed on w4!).
        // Rolling back w0 to T0 MUST strip 90014 & 90015 from hist's w0.Transit so they never resurrect!
        var live = MakeData(15);
        var hist = MakeData(15, (14, 0, 4, 665236f, 665536f, new[] { 90014, 90015 }));

        var plan = PodMailRollbackRules.BuildPlan(live, hist, new[] { 0 });
        Assert(plan.StrippedDeliveredOutgoingShipmentIds.SequenceEqual(new[] { 14 }), "expected #14 marked stripped");
        Assert(plan.HistTransitItemIdsToStrip.SetEquals(new[] { 90014, 90015 }), "expected 90014,90015 stripped");
        Assert(plan.TouchesSenderTransit, "expected TouchesSenderTransit=true");
        Assert(plan.MergedData.Ids.Count == 0, "expected #14 not resurrected in PodMailState");
    }

    private static void CaseE_IncomingAlreadyDelivered()
    {
        // #17 w4->w0 was in transit at T0 and landed on w0 before T1.
        var live = MakeData(18);
        var hist = MakeData(18, (17, 4, 0, 665000f, 665300f, new[] { 90030 }));

        var plan = PodMailRollbackRules.BuildPlan(live, hist, new[] { 0 });
        Assert(!plan.TouchesSenderTransit, "w4->w0 does not touch w0.Transit");
        Assert(plan.HistTransitItemIdsToStrip.Count == 0, "item was in w4.Transit, not w0");
        Assert(plan.MergedData.Ids.Count == 0, "expected #17 stays absent");
    }

    private static void MultiShipmentMixAndNextId()
    {
        var live = MakeData(22,
            (14, 0, 4, 100f, 400f, new[] { 101 }),      // Case A: keep
            (18, 0, 4, 500f, 800f, new[] { 102 }),      // Case B: cancel
            (19, 4, 0, 510f, 810f, new[] { 103 }),      // Case C: keep
            (20, 4, 5, 520f, 820f, new[] { 104 }));     // Unrelated: keep
        var hist = MakeData(25, // higher NextId from another timeline still respected
            (12, 0, 4, 10f, 310f, new[] { 99, 100 }),   // Case D: strip 99, 100
            (14, 0, 4, 100f, 400f, new[] { 101 }));     // Case A match

        var plan = PodMailRollbackRules.BuildPlan(live, hist, new[] { 0 });
        Assert(plan.MergedData.Ids.SequenceEqual(new[] { 14, 19, 20 }), "expected merged IDs 14,19,20");
        Assert(plan.MergedData.NextId == 25, "expected NextId = max(22,25) = 25");
        Assert(plan.PreservedOutgoingShipmentIds.SequenceEqual(new[] { 14 }), "preserved #14");
        Assert(plan.CancelledOutgoingShipmentIds.SequenceEqual(new[] { 18 }), "cancelled #18");
        Assert(plan.StrippedDeliveredOutgoingShipmentIds.SequenceEqual(new[] { 12 }), "stripped #12");
        Assert(plan.HistTransitItemIdsToStrip.SetEquals(new[] { 99, 100 }), "strip IDs 99,100");
    }

    private static void CancelAuthorization()
    {
        Assert(PodMailRollbackRules.CanCancelShipment(true, "other", "ownerA", out _), "host can cancel");
        Assert(PodMailRollbackRules.CanCancelShipment(false, "ownerA", "ownerA", out _), "sender owner can cancel");
        Assert(!PodMailRollbackRules.CanCancelShipment(false, "ownerB", "ownerA", out string err) && err.Length > 0, "non-owner refused");
    }

    private static void SplicerStripsForceExcludedStoredItem()
    {
        // Build a synthetic Storage blob on w0 Headquarters containing TWO items:
        // item 7001 (delivered PodMail petroleum -> in ForceExcludeHistoricalItemIds, NOT present on w4 anymore!)
        // item 7002 (ordinary item -> must survive!).
        static byte[] MakeItemRecordBytes(string tag, int instanceId, float x, float y)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.UTF8, true);
            byte[] tagBytes = Encoding.UTF8.GetBytes(tag);
            w.Write(tagBytes.Length);
            w.Write(tagBytes);
            w.Write(x); w.Write(y); w.Write(0f);
            w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f);
            w.Write(1f); w.Write(1f); w.Write(1f);
            w.Write((byte)0);
            w.Write(1); // 1 component: KPrefabID
            byte[] kpName = Encoding.UTF8.GetBytes("KPrefabID");
            w.Write(kpName.Length); w.Write(kpName);
            w.Write(4); // 4 bytes: InstanceID
            w.Write(instanceId);
            w.Flush();
            return ms.ToArray();
        }

        static byte[] MakeStorageBytes(params (string Tag, int Id)[] items)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.UTF8, true);
            w.Write(new byte[10]); // 10-byte Storage+Workable KSerialization header
            w.Write(items.Length);
            foreach (var it in items)
                w.Write(MakeItemRecordBytes(it.Tag, it.Id, 5f, 5f));
            w.Flush();
            return ms.ToArray();
        }

        static byte[] MakeSaveBytes(bool hasTransitItems)
        {
            byte[] storageBlob = hasTransitItems
                ? MakeStorageBytes(("Petroleum", 7001), ("Sandstone", 7002))
                : MakeStorageBytes(("Sandstone", 7002));
            var podRec = MakeEntity("Headquarters", 5f, 5f, 500);
            podRec.Components.Add(new SaveComponentBlob { TypeName = "Storage", RawBytes = storageBlob });
            var w4Rec = MakeEntity("Headquarters", 15f, 5f, 600);
            return BuildSyntheticSave(20, 10, 1, 1, new[] { podRec, w4Rec });
        }

        byte[] liveBytes = MakeSaveBytes(hasTransitItems: false);
        byte[] histBytes = MakeSaveBytes(hasTransitItems: true);
        var opts = new SingleWorldSpliceOptions
        {
            TargetWorld = new WorldRect(0, 0, 0, 10, 10),
            ForceExcludeHistoricalItemIds = new HashSet<int> { 7001 },
        };
        var res = SingleWorldSaveSplicer.Splice(liveBytes, histBytes, opts);
        Assert(res.Success, "Splice failed: " + res.Error);
        var outDoc = SingleWorldSaveSplicer.Parse(res.OutputSaveBytes);
        var hqGroup = outDoc.Ksav.Groups.First(g => g.PrefabTag == "Headquarters");
        var w0Pod = hqGroup.Records.First(r => r.PosX < 10f);
        var stor = w0Pod.FindComponent("Storage")!;
        int count = BitConverter.ToInt32(stor.RawBytes, 10);
        Assert(count == 1, $"Expected 1 surviving stored item after force-excluding 7001, got {count}");
        Assert(res.CrossedItems.LeftOut.Contains("Petroleum"), "Expected Petroleum recorded in LeftOut");
    }

    private static void SourceGuardrails()
    {
        string root = FindRepoRoot();
        string rb = File.ReadAllText(Path.Combine(root, "ONI_Together", "SharedUniverse", "SingleWorldRollbackService.cs"));
        Assert(!rb.Contains("请等待包裹送达后再执行单星回档"), "Old blanket live in-transit PodMail block must be removed");
        Assert(!rb.Contains("请选择无在途包裹的检查点"), "Old blanket hist in-transit PodMail block must be removed");
        Assert(rb.Contains("PodMailRollbackRules.BuildPlan"), "SingleWorldRollbackService must use PodMailRollbackRules.BuildPlan");
        Assert(rb.Contains("SplicePodMailStateBlob"), "SingleWorldRollbackService must splice PodMailState");
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "ONI_Together", "ONI_Together.csproj")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }
        throw new DirectoryNotFoundException("Could not locate repo root");
    }
}

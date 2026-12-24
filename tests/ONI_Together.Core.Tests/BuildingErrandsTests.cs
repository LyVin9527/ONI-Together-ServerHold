using Shared.Sync;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

static class BuildingErrandsTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("building errands: U60 priority/rank/name/instance ordering", Ranking),
        ("building errands: substitutions, fetch details and change detection", Snapshot),
        ("building errands: counts and UTF-8 boundaries", Bounds),
        ("building errands: reject malformed lengths, ranks and truncation", Malformed)
    };

    private static void Ranking()
    {
        int successes = 0;
        Check.Equal(1, BuildingErrands.Rank(ref successes, true));
        Check.Equal(int.MaxValue, BuildingErrands.Rank(ref successes, false));
        Check.Equal(2, BuildingErrands.Rank(ref successes, true));
        var rows = new List<BuildingErrandRow>
        {
            new() { Priority = 4, Rank = 2, Name = "B", InstanceId = 4 },
            new() { Priority = 4, Rank = 2, Name = "A", InstanceId = 3 },
            new() { Priority = 5, Rank = int.MaxValue, InstanceId = 1 },
            new() { Priority = 4, Rank = 2, Name = "A", InstanceId = 2 },
            new() { Priority = 4, Rank = 3, InstanceId = 5 }
        };
        rows.Sort();
        for (int i = 0; i < rows.Count; i++) Check.Equal(i + 1, rows[i].InstanceId);
    }

    private static List<BuildingErrand> Read(byte[] bytes)
    {
        using var reader = new BinaryReader(new MemoryStream(bytes));
        return BuildingErrands.Decode(reader);
    }

    private static void Snapshot()
    {
        string reason = BuildingErrands.FormatReason("{Assignee} at {Selected}", "Ada", "Pump");
        Check.Equal("Ada at Pump", reason);
        Check.Equal("Pump", BuildingErrands.FormatReason("{Assignee}{Selected}", null, "Pump"));
        var entry = new BuildingErrand { TypeId = "Fetch", Label = "Deliver" };
        var row = new BuildingErrandRow
        {
            Name = "Bot", WorkerId = -13, Current = true, ContextType = "Area", Errand = "Supply",
            Priority = 3, Rank = 2, Personal = 4, TypePriority = 123, BestGroup = 1, BuildingPriority = 8
        };
        entry.Rows.Add(row);
        entry.Rows.Add(new BuildingErrandRow { Name = "Ada", Rank = int.MaxValue, Reason = reason });
        var entries = new List<BuildingErrand> { entry };
        var first = BuildingErrands.Encode(entries);
        var received = Read(first)[0].Rows;
        Check.Equal("Area", received[0].ContextType);
        Check.Equal(-13, received[0].WorkerId);
        Check.True(received[0].Current);
        Check.Equal(123, received[0].TypePriority);
        Check.Equal(reason, received[1].Reason);
        Check.True(BuildingErrands.Changed(null, first));
        Check.False(BuildingErrands.Changed(first, BuildingErrands.Encode(entries)));
        row.Rank++;
        Check.True(BuildingErrands.Changed(first, BuildingErrands.Encode(entries)));
        Check.True(BuildingErrands.Changed(first, BuildingErrands.Encode(new List<BuildingErrand>())));
    }

    private static void Bounds()
    {
        var entries = new List<BuildingErrand>();
        var entry = new BuildingErrand { Label = new string('a', BuildingErrands.MaxLabelBytes - 1) + "\U0001F680" };
        for (int i = 0; i <= BuildingErrands.MaxWorkers; i++)
            entry.Rows.Add(new BuildingErrandRow { Rank = 1, Name = new string('\u6c34', 200) });
        for (int i = 0; i <= BuildingErrands.MaxChores; i++) entries.Add(entry);
        var received = Read(BuildingErrands.Encode(entries));
        Check.Equal(BuildingErrands.MaxChores, received.Count);
        Check.Equal(BuildingErrands.MaxWorkers, received[0].Rows.Count);
        Check.Equal(BuildingErrands.MaxLabelBytes - 1, received[0].Label.Length);
        Check.Equal(BuildingErrands.MaxNameBytes, Encoding.UTF8.GetByteCount(received[0].Rows[0].Name));
        int total = 0;
        foreach (var item in received) total += item.Rows.Count;
        Check.Equal(BuildingErrands.MaxRows, total);
    }

    private static void Reject(byte[] bytes)
    {
        try { Read(bytes); }
        catch (InvalidDataException) { return; }
        catch (EndOfStreamException) { return; }
        catch (DecoderFallbackException) { return; }
        throw new InvalidOperationException("Expected malformed snapshot rejection");
    }

    private static void Malformed()
    {
        Reject(new byte[] { 255 });
        Reject(new byte[] { 1, 255, 255 });
        Reject(new byte[] { 1, 1, 0, 255 });
        Reject(new byte[] { 1, 0, 0, 0, 0, 255 });
        var entry = new BuildingErrand();
        entry.Rows.Add(new BuildingErrandRow { Rank = 0 });
        Reject(BuildingErrands.Encode(new List<BuildingErrand> { entry }));
        entry.Rows[0].Rank = 1;
        var truncated = BuildingErrands.Encode(new List<BuildingErrand> { entry });
        Array.Resize(ref truncated, truncated.Length - 1);
        Reject(truncated);
    }
}

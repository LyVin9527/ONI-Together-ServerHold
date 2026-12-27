#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Shared.SharedUniverse;

internal static class ScheduleAssignmentSplicerTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("ScheduleAssignmentSplicer restores owner assignments by name and keeps every other live schedule field", RestoresByNameAndPreservesLiveData),
        ("ScheduleAssignmentSplicer falls back to schedule index when names changed", FallsBackToIndex),
        ("ScheduleAssignmentSplicer resolves names before positional fallback", NamesAreMatchedBeforeFallback),
        ("ScheduleAssignmentSplicer preserves exact live bytes when there are no owner ids", NoOwnerIdsAreByteExact),
        ("ScheduleAssignmentSplicer rejects a truncated ScheduleManager blob", RejectsTruncatedBlob),
        ("ScheduleAssignmentSplicer rejects a schedule count larger than its payload", RejectsCountLargerThanPayload),
    };

    private sealed class ScheduleFixture
    {
        public string Name = string.Empty;
        public int[] Assignments = Array.Empty<int>();
        public string BlockName = string.Empty;
        public string BlockGroup = string.Empty;
        public bool Alarm;
        public int[] Tones = Array.Empty<int>();
        public bool DefaultForBionics;
        public int Progress;
    }

    private sealed class ParsedSchedule
    {
        public string? Name;
        public int[] Assignments = Array.Empty<int>();
        public string? FirstBlockName;
        public bool Alarm;
        public int[] Tones = Array.Empty<int>();
        public bool DefaultForBionics;
        public int Progress;
    }

    private static void RestoresByNameAndPreservesLiveData()
    {
        byte[] live = BuildManager(
            Schedule("Home", new[] { 1, -1, 900, 3 }, "live-home", "live-group", false, new[] { 7, 8 }, false, 3),
            Schedule("New", new[] { 3, 902 }, "live-new", "new-group", true, new[] { 4 }, true, 9));
        byte[] hist = BuildManager(
            Schedule("Other", new[] { 777 }, "history-other", "history-group", true, new[] { 1 }, false, 1),
            Schedule("Home", new[] { 2, 1, 901 }, "history-home", "history-group", true, new[] { 99 }, true, 11));

        byte[] output = ScheduleAssignmentSplicer.Splice(live, hist,
            new HashSet<int> { 1, 2, 3 }, new HashSet<int> { 1, 2 });
        List<ParsedSchedule> schedules = ReadSchedules(output);

        Sequence(new[] { 1, -1, 900, 2 }, schedules[0].Assignments);
        Sequence(new[] { 902 }, schedules[1].Assignments);
        Equal("live-home", schedules[0].FirstBlockName);
        Equal("Home", schedules[0].Name);
        Equal(false, schedules[0].Alarm);
        Sequence(new[] { 7, 8 }, schedules[0].Tones);
        Equal(false, schedules[0].DefaultForBionics);
        Equal(3, schedules[0].Progress);
        Equal("live-new", schedules[1].FirstBlockName);
        Sequence(new[] { 17, 23, 1 }, ReadManagerTail(output));
        Sequence(new[] { 17, 23, 1 }, ReadManagerTail(live));
    }

    private static void FallsBackToIndex()
    {
        byte[] live = BuildManager(Schedule("Renamed", new[] { 200, 700 }, "live", "live-group", false, new[] { 5 }, false, 2));
        byte[] hist = BuildManager(Schedule("Previous name", new[] { 100, 800 }, "history", "history-group", true, new[] { 6 }, true, 4));

        byte[] output = ScheduleAssignmentSplicer.Splice(live, hist,
            new HashSet<int> { 100, 200 }, new HashSet<int> { 100 });

        Sequence(new[] { 700, 100 }, ReadSchedules(output)[0].Assignments);
        Equal("live", ReadSchedules(output)[0].FirstBlockName);
    }

    private static void NoOwnerIdsAreByteExact()
    {
        byte[] live = BuildManager(Schedule("Live", new[] { 10, 20 }, "live", "live-group", false, new[] { 1, 2 }, false, 5));
        byte[] hist = BuildManager(Schedule("History", new[] { 20 }, "history", "history-group", true, new[] { 8 }, true, 1));

        byte[] output = ScheduleAssignmentSplicer.Splice(live, hist, new HashSet<int>(), new HashSet<int>());
        Sequence(live, output);
    }

    private static void NamesAreMatchedBeforeFallback()
    {
        byte[] live = BuildManager(
            Schedule("New", new[] { 200 }, "new-live", "group", false, Array.Empty<int>(), false, 0),
            Schedule("Home", new[] { 100, 700 }, "home-live", "group", false, Array.Empty<int>(), false, 0));
        byte[] hist = BuildManager(
            Schedule("Home", new[] { 100, 800 }, "home-history", "group", true, Array.Empty<int>(), true, 1));

        byte[] output = ScheduleAssignmentSplicer.Splice(live, hist,
            new HashSet<int> { 100, 200 }, new HashSet<int> { 100 });
        List<ParsedSchedule> schedules = ReadSchedules(output);

        Sequence(Array.Empty<int>(), schedules[0].Assignments);
        Sequence(new[] { 100, 700 }, schedules[1].Assignments);
    }

    private static void RejectsTruncatedBlob()
    {
        Throws<InvalidDataException>(() => ScheduleAssignmentSplicer.Splice(
            new byte[] { 0, 0, 0, 0 },
            BuildManager(Schedule("Home", Array.Empty<int>(), "home", "group", true, Array.Empty<int>(), false, 0)),
            new HashSet<int> { 1 },
            new HashSet<int> { 1 }));
    }

    private static void RejectsCountLargerThanPayload()
    {
        byte[] malformed = new byte[sizeof(int) * 2];
        BitConverter.GetBytes(int.MaxValue).CopyTo(malformed, sizeof(int));
        Throws<InvalidDataException>(() => ScheduleAssignmentSplicer.Splice(
            malformed,
            BuildManager(Schedule("Home", Array.Empty<int>(), "home", "group", true, Array.Empty<int>(), false, 0)),
            new HashSet<int> { 1 },
            new HashSet<int> { 1 }));
    }

    private static ScheduleFixture Schedule(
        string name,
        int[] assignments,
        string blockName,
        string blockGroup,
        bool alarm,
        int[] tones,
        bool defaultForBionics,
        int progress)
    {
        return new ScheduleFixture
        {
            Name = name,
            Assignments = assignments,
            BlockName = blockName,
            BlockGroup = blockGroup,
            Alarm = alarm,
            Tones = tones,
            DefaultForBionics = defaultForBionics,
            Progress = progress,
        };
    }

    private static byte[] BuildManager(params ScheduleFixture[] schedules)
    {
        byte[][] records = schedules.Select(BuildSchedule).ToArray();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        int listLength = records.Sum(record => sizeof(int) + record.Length);
        writer.Write(listLength);
        writer.Write(records.Length);
        for (int i = 0; i < records.Length; i++)
        {
            writer.Write(records[i].Length);
            writer.Write(records[i]);
        }
        writer.Write(17); // lastHour
        writer.Write(23); // scheduleNameIncrementor
        writer.Write((byte)1); // hasDeletedDefaultBionicSchedule
        return stream.ToArray();
    }

    private static byte[] BuildSchedule(ScheduleFixture fixture)
    {
        byte[] blocks = BuildScheduleBlockList(fixture.BlockName, fixture.BlockGroup);
        byte[] references = BuildReferenceList(fixture.Assignments);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(blocks);
        writer.Write(references);
        WriteString(writer, fixture.Name);
        writer.Write(fixture.Alarm ? (byte)1 : (byte)0);
        writer.Write(fixture.Tones.Length * sizeof(int));
        writer.Write(fixture.Tones.Length);
        for (int i = 0; i < fixture.Tones.Length; i++)
            writer.Write(fixture.Tones[i]);
        writer.Write(fixture.DefaultForBionics ? (byte)1 : (byte)0);
        writer.Write(fixture.Progress);
        return stream.ToArray();
    }

    private static byte[] BuildScheduleBlockList(string name, string group)
    {
        using var blockStream = new MemoryStream();
        using (var blockWriter = new BinaryWriter(blockStream, Encoding.UTF8, leaveOpen: true))
        {
            WriteString(blockWriter, name);
            WriteString(blockWriter, group);
        }
        byte[] block = blockStream.ToArray();

        using var listStream = new MemoryStream();
        using (var listWriter = new BinaryWriter(listStream, Encoding.UTF8, leaveOpen: true))
        {
            listWriter.Write(sizeof(int) + block.Length);
            listWriter.Write(1);
            listWriter.Write(block.Length);
            listWriter.Write(block);
        }
        return listStream.ToArray();
    }

    private static byte[] BuildReferenceList(int[] ids)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(ids.Length * (sizeof(int) * 2));
        writer.Write(ids.Length);
        for (int i = 0; i < ids.Length; i++)
        {
            writer.Write(sizeof(int));
            writer.Write(ids[i]);
        }
        return stream.ToArray();
    }

    private static List<ParsedSchedule> ReadSchedules(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        int listLength = reader.ReadInt32();
        int count = reader.ReadInt32();
        int listEnd = checked((int)stream.Position + listLength);
        var result = new List<ParsedSchedule>(count);
        for (int i = 0; i < count; i++)
        {
            int recordLength = reader.ReadInt32();
            int recordEnd = checked((int)stream.Position + recordLength);
            var schedule = new ParsedSchedule();

            schedule.FirstBlockName = ReadFirstBlockName(reader);
            reader.ReadInt32(); // assignment payload byte length
            int refCount = reader.ReadInt32();
            schedule.Assignments = new int[refCount];
            for (int r = 0; r < refCount; r++)
            {
                int refLength = reader.ReadInt32();
                schedule.Assignments[r] = refLength < sizeof(int) ? -1 : reader.ReadInt32();
                if (refLength > sizeof(int))
                    reader.ReadBytes(refLength - sizeof(int));
            }

            schedule.Name = ReadString(reader);
            schedule.Alarm = reader.ReadByte() != 0;
            int toneBytes = reader.ReadInt32();
            int toneCount = reader.ReadInt32();
            schedule.Tones = new int[toneCount];
            for (int tone = 0; tone < toneCount; tone++)
                schedule.Tones[tone] = reader.ReadInt32();
            if (toneBytes != toneCount * sizeof(int))
                throw new InvalidDataException("Bad fixture tone payload.");
            schedule.DefaultForBionics = reader.ReadByte() != 0;
            schedule.Progress = reader.ReadInt32();
            result.Add(schedule);
            stream.Position = recordEnd;
        }
        if ((int)stream.Position != listEnd)
            throw new InvalidDataException("Bad fixture ScheduleManager list length.");
        return result;
    }

    private static string? ReadFirstBlockName(BinaryReader reader)
    {
        int listLength = reader.ReadInt32();
        int count = reader.ReadInt32();
        if (count == -1)
            return null;
        long end = checked(reader.BaseStream.Position + listLength);
        string? firstBlockName = null;
        for (int i = 0; i < count; i++)
        {
            int length = reader.ReadInt32();
            if (length == -1)
                continue;
            long recordEnd = checked(reader.BaseStream.Position + length);
            string? blockName = ReadString(reader);
            ReadString(reader); // group id
            if (i == 0)
                firstBlockName = blockName;
            reader.BaseStream.Position = recordEnd;
        }
        if (reader.BaseStream.Position != end)
            throw new InvalidDataException("Bad fixture ScheduleBlock list length.");
        return firstBlockName;
    }

    private static int[] ReadManagerTail(byte[] bytes)
    {
        int listLength = BitConverter.ToInt32(bytes, 0);
        int offset = sizeof(int) * 2 + listLength;
        return new[] { BitConverter.ToInt32(bytes, offset), BitConverter.ToInt32(bytes, offset + sizeof(int)), bytes[offset + sizeof(int) * 2] };
    }

    private static string? ReadString(BinaryReader reader)
    {
        int length = reader.ReadInt32();
        if (length == -1)
            return null;
        if (length < 0)
            throw new InvalidDataException("Bad fixture string length.");
        return Encoding.UTF8.GetString(reader.ReadBytes(length));
    }

    private static void WriteString(BinaryWriter writer, string? value)
    {
        if (value == null)
        {
            writer.Write(-1);
            return;
        }
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static void Sequence<T>(IReadOnlyList<T> expected, IReadOnlyList<T> actual)
    {
        if (expected.Count != actual.Count)
            throw new Exception($"Expected sequence length {expected.Count}, got {actual.Count}.");
        for (int i = 0; i < expected.Count; i++)
            Equal(expected[i], actual[i]);
    }

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"Expected '{expected}', got '{actual}'.");
    }

    private static void Throws<TException>(System.Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        throw new Exception("Expected " + typeof(TException).Name + ".");
    }
}

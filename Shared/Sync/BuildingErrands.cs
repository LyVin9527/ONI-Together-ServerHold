#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Shared.Sync
{
    public sealed class BuildingErrand
    {
        public string TypeId = "", Label = "";
        public readonly List<BuildingErrandRow> Rows = new List<BuildingErrandRow>();
    }

    public sealed class BuildingErrandRow : IComparable<BuildingErrandRow>
    {
        public int WorkerId, FocusCell = -1, Priority, Rank;
        public string Name = "", Reason = "";
        public bool Current;
        // The matched FetchAreaChore can differ from the listed FetchChore.
        public string ContextType = "", Errand = "", Building = "";
        public int Personal, BuildingPriority, TypePriority, BestGroup = -1;
        public int InstanceId; // host-only last tie breaker

        public int CompareTo(BuildingErrandRow? other)
        {
            if (other == null) return 1;
            int order = other.Priority.CompareTo(Priority);
            if (order == 0) order = Rank.CompareTo(other.Rank);
            if (order == 0) order = Name.CompareTo(other.Name);
            return order != 0 ? order : InstanceId.CompareTo(other.InstanceId);
        }
    }

    public static class BuildingErrands
    {
        public const int MaxChores = 32, MaxWorkers = 64, MaxRows = 256;
        public const int MaxTypeBytes = 128, MaxNameBytes = 192, MaxLabelBytes = 384, MaxReasonBytes = 512;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        public static string FormatReason(string? description, string? assignee, string? selected) =>
            (description ?? "").Replace("{Assignee}", assignee ?? "").Replace("{Selected}", selected ?? "");

        // Only eligible contexts count, including successes for unrelated chores before the match.
        public static int Rank(ref int successes, bool potential) => potential ? ++successes : int.MaxValue;

        public static bool Changed(byte[]? previous, byte[] current) =>
            previous == null || !previous.AsSpan().SequenceEqual(current);

        public static byte[] Encode(List<BuildingErrand> entries)
        {
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer);
            int count = Math.Min(entries.Count, MaxChores), remaining = MaxRows;
            writer.Write((byte)count);
            for (int i = 0; i < count; i++)
            {
                var entry = entries[i];
                WriteText(writer, entry.TypeId, MaxTypeBytes);
                WriteText(writer, entry.Label, MaxLabelBytes);
                int rows = Math.Min(Math.Min(MaxWorkers, remaining), entry.Rows.Count);
                remaining -= rows;
                writer.Write((byte)rows);
                for (int j = 0; j < rows; j++)
                {
                    var row = entry.Rows[j];
                    writer.Write(row.WorkerId);
                    writer.Write(row.FocusCell);
                    writer.Write((byte)row.Priority);
                    writer.Write(row.Rank);
                    writer.Write(row.Current);
                    WriteText(writer, row.Name, MaxNameBytes);
                    WriteText(writer, row.Errand == entry.Label ? "" : row.Errand, MaxLabelBytes);
                    if (row.Rank == int.MaxValue)
                    {
                        WriteText(writer, row.Reason, MaxReasonBytes);
                        continue;
                    }
                    WriteText(writer, row.ContextType == entry.TypeId ? "" : row.ContextType, MaxTypeBytes);
                    WriteText(writer, row.Building, MaxNameBytes);
                    writer.Write((byte)row.Personal);
                    writer.Write(row.BuildingPriority);
                    writer.Write(row.TypePriority);
                    writer.Write(row.BestGroup);
                }
            }
            return buffer.ToArray();
        }

        public static List<BuildingErrand> Decode(BinaryReader reader)
        {
            int count = ReadCount(reader, MaxChores), remaining = MaxRows;
            var entries = new List<BuildingErrand>(count);
            for (int i = 0; i < count; i++)
            {
                var entry = new BuildingErrand
                {
                    TypeId = ReadText(reader, MaxTypeBytes),
                    Label = ReadText(reader, MaxLabelBytes)
                };
                int rows = ReadCount(reader, Math.Min(MaxWorkers, remaining));
                remaining -= rows;
                for (int j = 0; j < rows; j++)
                {
                    var row = new BuildingErrandRow
                    {
                        WorkerId = reader.ReadInt32(),
                        FocusCell = reader.ReadInt32(),
                        Priority = ReadCount(reader, 6),
                        Rank = reader.ReadInt32(),
                        Current = reader.ReadBoolean(),
                        Name = ReadText(reader, MaxNameBytes),
                        Errand = ReadText(reader, MaxLabelBytes)
                    };
                    if (row.Rank <= 0) throw new InvalidDataException("Invalid errand rank");
                    if (row.Errand.Length == 0) row.Errand = entry.Label;
                    if (row.Rank == int.MaxValue)
                        row.Reason = ReadText(reader, MaxReasonBytes);
                    else
                    {
                        row.ContextType = ReadText(reader, MaxTypeBytes);
                        if (row.ContextType.Length == 0) row.ContextType = entry.TypeId;
                        row.Building = ReadText(reader, MaxNameBytes);
                        row.Personal = ReadCount(reader, 6);
                        row.BuildingPriority = reader.ReadInt32();
                        row.TypePriority = reader.ReadInt32();
                        row.BestGroup = reader.ReadInt32();
                    }
                    entry.Rows.Add(row);
                }
                entries.Add(entry);
            }
            return entries;
        }

        private static int ReadCount(BinaryReader reader, int limit)
        {
            int value = reader.ReadByte();
            if (value > limit) throw new InvalidDataException("Building errands limit exceeded");
            return value;
        }

        private static void WriteText(BinaryWriter writer, string? text, int limit)
        {
            if (string.IsNullOrEmpty(text))
            {
                writer.Write((ushort)0);
                return;
            }
            // No UTF-8 code point needs fewer bytes than its UTF-16 length. Bound the temporary
            // allocation too, and never end a field in the middle of a multibyte character.
            int chars = Math.Min(text!.Length, limit);
            if (char.IsHighSurrogate(text[chars - 1])) chars--;
            byte[] bytes = Encoding.UTF8.GetBytes(text.Substring(0, chars));
            int size = Math.Min(limit, bytes.Length);
            while (size < bytes.Length && (bytes[size] & 0xc0) == 0x80) size--;
            writer.Write((ushort)size);
            writer.Write(bytes, 0, size);
        }

        private static string ReadText(BinaryReader reader, int limit)
        {
            int size = reader.ReadUInt16();
            if (size > limit) throw new InvalidDataException("Oversized building errands field");
            if (size == 0) return "";
            byte[] bytes = reader.ReadBytes(size);
            if (bytes.Length != size) throw new EndOfStreamException();
            return Utf8.GetString(bytes);
        }
    }
}

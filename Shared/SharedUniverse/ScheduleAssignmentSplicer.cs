#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Shared.SharedUniverse
{
    /// <summary>
    /// Restores only the ScheduleManager assignment references for the supplied duplicants.
    /// Reference ids are copied from serialized bytes; Ref.OnSerializing is never invoked.
    /// </summary>
    public static class ScheduleAssignmentSplicer
    {
        private sealed class ListRange
        {
            public int DataStart;
            public int DataEnd;
            public int Count;
            public bool IsNull => Count == -1;
        }

        private sealed class RefRecord
        {
            public byte[] Bytes = Array.Empty<byte>();
            public int Offset;
            public int Length;
            public int Id;
        }

        private sealed class ScheduleRecord
        {
            public byte[] Bytes = Array.Empty<byte>();
            public int RecordOffset;
            public int RecordEnd;
            public int ContentOffset;
            public int ContentEnd;
            public int AssignedHeaderOffset;
            public ListRange Assigned = new ListRange();
            public List<RefRecord> References = new List<RefRecord>();
            public string? Name;
            public bool IsNull;
        }

        private sealed class ManagerData
        {
            public ListRange Schedules = new ListRange();
            public List<ScheduleRecord> Records = new List<ScheduleRecord>();
        }

        /// <summary>
        /// Splices owner duplicant schedule memberships from the historical blob into the live blob.
        /// Non-owner references and every other serialized field remain byte-for-byte live.
        /// </summary>
        public static byte[] Splice(byte[] live, byte[] hist, HashSet<int> liveIds, HashSet<int> histIds)
        {
            if (live == null) throw new ArgumentNullException(nameof(live));
            if (hist == null) throw new ArgumentNullException(nameof(hist));
            if (liveIds == null) throw new ArgumentNullException(nameof(liveIds));
            if (histIds == null) throw new ArgumentNullException(nameof(histIds));

            var ownedIds = new HashSet<int>(liveIds);
            ownedIds.UnionWith(histIds);
            ownedIds.RemoveWhere(id => id <= 0);
            if (ownedIds.Count == 0)
                return (byte[])live.Clone();

            ManagerData liveManager = ParseManager(live);
            ManagerData histManager = ParseManager(hist);
            if (liveManager.Schedules.IsNull || liveManager.Records.Count == 0)
                return (byte[])live.Clone();

            int[] historicalMatches = MatchHistoricalSchedules(liveManager.Records, histManager.Records);
            var updatedRecords = new List<byte[]>();
            bool changed = false;

            for (int i = 0; i < liveManager.Records.Count; i++)
            {
                ScheduleRecord liveSchedule = liveManager.Records[i];
                if (liveSchedule.IsNull)
                {
                    updatedRecords.Add(CopyRange(live, liveSchedule.RecordOffset, liveSchedule.RecordEnd - liveSchedule.RecordOffset));
                    continue;
                }

                int histIndex = historicalMatches[i];
                ScheduleRecord? histSchedule = histIndex >= 0 ? histManager.Records[histIndex] : null;

                List<RefRecord> restoredReferences = BuildReferenceList(liveSchedule, histSchedule, ownedIds, histIds);
                byte[] updatedContent = BuildScheduleContent(liveSchedule, restoredReferences);
                if (BytesEqual(live, liveSchedule.ContentOffset, liveSchedule.ContentEnd - liveSchedule.ContentOffset, updatedContent))
                {
                    updatedRecords.Add(CopyRange(live, liveSchedule.RecordOffset, liveSchedule.RecordEnd - liveSchedule.RecordOffset));
                    continue;
                }

                changed = true;
                using var recordStream = new MemoryStream();
                using (var writer = new BinaryWriter(recordStream, Encoding.UTF8, leaveOpen: true))
                {
                    writer.Write(updatedContent.Length);
                    writer.Write(updatedContent);
                }
                updatedRecords.Add(recordStream.ToArray());
            }

            if (!changed)
                return (byte[])live.Clone();

            using var output = new MemoryStream();
            using (var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true))
            {
                int dataLength = 0;
                for (int i = 0; i < updatedRecords.Count; i++)
                    dataLength = checked(dataLength + updatedRecords[i].Length);

                writer.Write(dataLength);
                writer.Write(liveManager.Records.Count);
                for (int i = 0; i < updatedRecords.Count; i++)
                    writer.Write(updatedRecords[i]);

                int trailingStart = liveManager.Schedules.DataEnd;
                writer.Write(live, trailingStart, live.Length - trailingStart);
            }
            return output.ToArray();
        }

        private static List<RefRecord> BuildReferenceList(
            ScheduleRecord liveSchedule,
            ScheduleRecord? histSchedule,
            HashSet<int> ownedIds,
            HashSet<int> histIds)
        {
            var historicalById = new Dictionary<int, RefRecord>();
            var historicalOrder = new List<RefRecord>();
            if (histSchedule != null && !histSchedule.IsNull)
            {
                for (int i = 0; i < histSchedule.References.Count; i++)
                {
                    RefRecord reference = histSchedule.References[i];
                    if (reference.Id > 0 && histIds.Contains(reference.Id) && !historicalById.ContainsKey(reference.Id))
                    {
                        historicalById.Add(reference.Id, reference);
                        historicalOrder.Add(reference);
                    }
                }
            }

            var result = new List<RefRecord>();
            var emittedHistorical = new HashSet<int>();
            for (int i = 0; i < liveSchedule.References.Count; i++)
            {
                RefRecord liveReference = liveSchedule.References[i];
                if (!ownedIds.Contains(liveReference.Id))
                {
                    result.Add(liveReference);
                }
                else if (historicalById.TryGetValue(liveReference.Id, out RefRecord historicalReference)
                    && emittedHistorical.Add(liveReference.Id))
                {
                    result.Add(historicalReference);
                }
            }

            for (int i = 0; i < historicalOrder.Count; i++)
            {
                RefRecord historicalReference = historicalOrder[i];
                if (emittedHistorical.Add(historicalReference.Id))
                    result.Add(historicalReference);
            }
            return result;
        }

        private static int[] MatchHistoricalSchedules(
            List<ScheduleRecord> liveSchedules,
            List<ScheduleRecord> historicalSchedules)
        {
            var matches = new int[liveSchedules.Count];
            for (int i = 0; i < matches.Length; i++)
                matches[i] = -1;
            var usedHistorical = new HashSet<int>();

            // Resolve every stable name before positional fallback so a newly inserted live schedule
            // cannot claim the historical slot of a same-named schedule later in the live list.
            for (int liveIndex = 0; liveIndex < liveSchedules.Count; liveIndex++)
            {
                ScheduleRecord liveSchedule = liveSchedules[liveIndex];
                if (liveSchedule.IsNull || liveSchedule.Name == null)
                    continue;

                int match = -1;
                if (liveIndex < historicalSchedules.Count && !historicalSchedules[liveIndex].IsNull
                    && string.Equals(liveSchedule.Name, historicalSchedules[liveIndex].Name, StringComparison.Ordinal)
                    && !usedHistorical.Contains(liveIndex))
                    match = liveIndex;

                if (match < 0)
                {
                    for (int historicalIndex = 0; historicalIndex < historicalSchedules.Count; historicalIndex++)
                    {
                        ScheduleRecord candidate = historicalSchedules[historicalIndex];
                        if (!candidate.IsNull && !usedHistorical.Contains(historicalIndex)
                            && string.Equals(liveSchedule.Name, candidate.Name, StringComparison.Ordinal))
                        {
                            match = historicalIndex;
                            break;
                        }
                    }
                }

                if (match >= 0)
                {
                    matches[liveIndex] = match;
                    usedHistorical.Add(match);
                }
            }

            for (int liveIndex = 0; liveIndex < liveSchedules.Count; liveIndex++)
            {
                if (matches[liveIndex] >= 0 || liveSchedules[liveIndex].IsNull)
                    continue;
                if (liveIndex < historicalSchedules.Count && !usedHistorical.Contains(liveIndex))
                {
                    matches[liveIndex] = liveIndex;
                    usedHistorical.Add(liveIndex);
                }
            }
            return matches;
        }

        private static byte[] BuildScheduleContent(ScheduleRecord schedule, List<RefRecord> references)
        {
            if (schedule.Assigned.IsNull && references.Count == 0)
                return CopyRange(schedule.Bytes, schedule.ContentOffset, schedule.ContentEnd - schedule.ContentOffset);

            using var output = new MemoryStream();
            using (var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true))
            {
                int prefixLength = schedule.AssignedHeaderOffset - schedule.ContentOffset;
                writer.Write(schedule.Bytes, schedule.ContentOffset, prefixLength);

                int referenceDataLength = 0;
                for (int i = 0; i < references.Count; i++)
                    referenceDataLength = checked(referenceDataLength + references[i].Length);
                writer.Write(referenceDataLength);
                writer.Write(references.Count);
                for (int i = 0; i < references.Count; i++)
                {
                    RefRecord reference = references[i];
                    writer.Write(reference.Bytes, reference.Offset, reference.Length);
                }

                int suffixOffset = schedule.Assigned.DataEnd;
                writer.Write(schedule.Bytes, suffixOffset, schedule.ContentEnd - suffixOffset);
            }
            return output.ToArray();
        }

        private static ManagerData ParseManager(byte[] bytes)
        {
            var manager = new ManagerData();
            manager.Schedules = ReadListRange(bytes, 0, bytes.Length, "ScheduleManager.schedules");
            if (manager.Schedules.IsNull)
                return manager;

            int position = manager.Schedules.DataStart;
            for (int i = 0; i < manager.Schedules.Count; i++)
            {
                int recordOffset = position;
                int recordLength = ReadInt32(bytes, ref position, manager.Schedules.DataEnd, "Schedule record length");
                if (recordLength == -1)
                {
                    manager.Records.Add(new ScheduleRecord
                    {
                        Bytes = bytes,
                        RecordOffset = recordOffset,
                        RecordEnd = position,
                        IsNull = true,
                    });
                    continue;
                }
                if (recordLength < 0)
                    throw new InvalidDataException("Invalid Schedule record length.");

                int contentOffset = position;
                int contentEnd = CheckedEnd(position, recordLength, manager.Schedules.DataEnd, "Schedule record");
                manager.Records.Add(ParseSchedule(bytes, recordOffset, contentOffset, contentEnd));
                position = contentEnd;
            }

            if (position != manager.Schedules.DataEnd)
                throw new InvalidDataException("ScheduleManager.schedules length does not match its record count.");
            return manager;
        }

        private static ScheduleRecord ParseSchedule(byte[] bytes, int recordOffset, int contentOffset, int contentEnd)
        {
            var schedule = new ScheduleRecord
            {
                Bytes = bytes,
                RecordOffset = recordOffset,
                RecordEnd = contentEnd,
                ContentOffset = contentOffset,
                ContentEnd = contentEnd,
            };

            ListRange blocks = ReadListRange(bytes, contentOffset, contentEnd, "Schedule.blocks");
            ValidateRecordList(bytes, blocks, "Schedule.blocks");

            schedule.AssignedHeaderOffset = blocks.DataEnd;
            schedule.Assigned = ReadListRange(bytes, schedule.AssignedHeaderOffset, contentEnd, "Schedule.assigned");
            schedule.References = ReadReferences(bytes, schedule.Assigned, "Schedule.assigned");
            schedule.Name = ReadKleiString(bytes, schedule.Assigned.DataEnd, contentEnd, "Schedule.name");
            return schedule;
        }

        private static List<RefRecord> ReadReferences(byte[] bytes, ListRange range, string fieldName)
        {
            var references = new List<RefRecord>();
            if (range.IsNull)
                return references;

            int position = range.DataStart;
            for (int i = 0; i < range.Count; i++)
            {
                int recordOffset = position;
                int recordLength = ReadInt32(bytes, ref position, range.DataEnd, fieldName + " reference length");
                if (recordLength == -1)
                {
                    references.Add(new RefRecord { Bytes = bytes, Offset = recordOffset, Length = position - recordOffset, Id = -1 });
                    continue;
                }
                if (recordLength < sizeof(int))
                    throw new InvalidDataException("Invalid serialized Ref<Schedulable> length.");

                int recordEnd = CheckedEnd(position, recordLength, range.DataEnd, fieldName + " reference");
                int id = BitConverter.ToInt32(bytes, position);
                references.Add(new RefRecord { Bytes = bytes, Offset = recordOffset, Length = recordEnd - recordOffset, Id = id });
                position = recordEnd;
            }

            if (position != range.DataEnd)
                throw new InvalidDataException(fieldName + " length does not match its reference count.");
            return references;
        }

        private static void ValidateRecordList(byte[] bytes, ListRange range, string fieldName)
        {
            if (range.IsNull)
                return;

            int position = range.DataStart;
            for (int i = 0; i < range.Count; i++)
            {
                int recordLength = ReadInt32(bytes, ref position, range.DataEnd, fieldName + " item length");
                if (recordLength == -1)
                    continue;
                if (recordLength < 0)
                    throw new InvalidDataException("Invalid " + fieldName + " item length.");
                position = CheckedEnd(position, recordLength, range.DataEnd, fieldName + " item");
            }
            if (position != range.DataEnd)
                throw new InvalidDataException(fieldName + " length does not match its item count.");
        }

        private static ListRange ReadListRange(byte[] bytes, int offset, int bound, string fieldName)
        {
            int position = offset;
            int byteLength = ReadInt32(bytes, ref position, bound, fieldName + " byte length");
            int count = ReadInt32(bytes, ref position, bound, fieldName + " count");
            if (byteLength < 0 || count < -1)
                throw new InvalidDataException("Invalid " + fieldName + " list header.");
            if (count == -1 && byteLength != 0)
                throw new InvalidDataException("Null " + fieldName + " list has a non-empty payload.");
            if (count >= 0 && count > byteLength / sizeof(int))
                throw new InvalidDataException("Invalid " + fieldName + " item count.");

            int dataEnd = CheckedEnd(position, byteLength, bound, fieldName + " payload");
            return new ListRange { DataStart = position, DataEnd = dataEnd, Count = count };
        }

        private static string? ReadKleiString(byte[] bytes, int offset, int bound, string fieldName)
        {
            int position = offset;
            int length = ReadInt32(bytes, ref position, bound, fieldName + " length");
            if (length == -1)
                return null;
            if (length < 0)
                throw new InvalidDataException("Invalid " + fieldName + " length.");

            CheckedEnd(position, length, bound, fieldName);
            return Encoding.UTF8.GetString(bytes, position, length);
        }

        private static int ReadInt32(byte[] bytes, ref int position, int bound, string fieldName)
        {
            if (position < 0 || position > bound - sizeof(int) || bound > bytes.Length)
                throw new InvalidDataException("Truncated " + fieldName + ".");
            int value = BitConverter.ToInt32(bytes, position);
            position += sizeof(int);
            return value;
        }

        private static int CheckedEnd(int start, int length, int bound, string fieldName)
        {
            if (length < 0 || start < 0 || start > bound || length > bound - start)
                throw new InvalidDataException("Invalid or truncated " + fieldName + ".");
            return start + length;
        }

        private static byte[] CopyRange(byte[] bytes, int offset, int length)
        {
            var copy = new byte[length];
            Buffer.BlockCopy(bytes, offset, copy, 0, length);
            return copy;
        }

        private static bool BytesEqual(byte[] bytes, int offset, int length, byte[] other)
        {
            if (length != other.Length)
                return false;
            for (int i = 0; i < length; i++)
                if (bytes[offset + i] != other[i])
                    return false;
            return true;
        }
    }
}

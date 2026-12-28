#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Shared.SharedUniverse
{
    public static class RocketSaveRules
    {
        public static double Clock(SaveFileDocument doc)
        {
            foreach (var group in doc.Ksav.Groups)
            foreach (var record in group.Records)
            {
                var raw = record.FindComponent("GameClock")?.RawBytes;
                if (raw == null) continue;
                int time = SingleWorldSaveSplicer.ComputeFieldOffsetFromDirectory(doc.DirectoryTemplates, "GameClock", "timeSinceStartOfCycle", 8);
                int cycle = SingleWorldSaveSplicer.ComputeFieldOffsetFromDirectory(doc.DirectoryTemplates, "GameClock", "cycle", 12);
                if (Math.Max(time, cycle) + 4 > raw.Length) break;
                float seconds = BitConverter.ToSingle(raw, time);
                int cycles = BitConverter.ToInt32(raw, cycle);
                if (cycles >= 0 && seconds >= 0 && seconds < 600) return cycles * 600.0 + seconds;
            }
            throw new InvalidDataException("无法读取存档的游戏时间。");
        }

        public static string MinionName(SaveLoadRootRecord record)
        {
            // MinionIdentity starts with a length-prefixed Tag; StoredMinionIdentity starts with storedName.
            var living = record.FindComponent("MinionIdentity");
            var raw = (living ?? record.FindComponent("StoredMinionIdentity"))?.RawBytes;
            if (raw == null || raw.Length < 4) return record.PrefabTag;
            int offset = living == null ? 0 : 4 + BitConverter.ToInt32(raw, 0);
            if (offset < 0 || offset > raw.Length - 4) return record.PrefabTag;
            int size = BitConverter.ToInt32(raw, offset);
            return size > 0 && size <= raw.Length - offset - 4
                ? Encoding.UTF8.GetString(raw, offset + 4, size) : record.PrefabTag;
        }

        public static byte[] ActiveWorld(byte[] raw, int offset, ICollection<int> worlds, int home)
        {
            if (offset < 0 || offset > raw.Length - 4 || !worlds.Contains(home))
                throw new InvalidDataException("无法验证回档后的活动星球。");
            if (worlds.Contains(BitConverter.ToInt32(raw, offset))) return raw;
            var patched = (byte[])raw.Clone();
            Buffer.BlockCopy(BitConverter.GetBytes(home), 0, patched, offset, 4);
            return patched;
        }

        public static void SpliceOverworldCells<T>(List<T> live, List<T> history,
            IEnumerable<WorldRect> removed, IEnumerable<WorldRect> restored, Func<T, (float X, float Y)?> center)
        {
            // Ignore asteroid cells even if their shape crosses an interior's rectangle.
            foreach (var rect in removed)
                live.RemoveAll(cell =>
                {
                    var p = center(cell);
                    return p.HasValue && rect.ContainsPosition(p.Value.X, p.Value.Y);
                });
            foreach (var rect in restored)
            {
                int added = 0;
                foreach (var cell in history)
                {
                    var p = center(cell);
                    if (!p.HasValue || !rect.ContainsPosition(p.Value.X, p.Value.Y)) continue;
                    live.Add(cell);
                    added++;
                }
                if (added != 1) throw new InvalidDataException($"火箭内舱 w{rect.WorldId} 的分区数量异常：{added}。");
            }
        }

        public static HashSet<int> Crew(KsavSection records)
        {
            var crew = new HashSet<int>();
            foreach (var group in records.Groups)
            foreach (var record in group.Records)
                if ((record.FindComponent("MinionIdentity") != null || record.FindComponent("StoredMinionIdentity") != null)
                    && record.TryReadKPrefabInstanceId(out int id) && id > 0) crew.Add(id);
            return crew;
        }

        /// <summary>
        /// Computes the expected post-splice crew set with strict dupe conservation:
        /// - Historical target dupes that died before T1 are allowed to return (unioned into expected).
        /// - Any live dupe in the target world/cabins that did NOT exist in target world/cabins at T0
        ///   is NEVER silently subtracted/deleted unless explicitly proven born in target world (fail closed!).
        /// </summary>
        public static HashSet<int> BuildExpectedCrewAfterSplice(
            IEnumerable<int> liveAllCrew,
            IEnumerable<int> liveTargetDupes,
            IEnumerable<int> histTargetDupes,
            Func<int, bool>? isProvenBornInTargetWorld = null)
        {
            var expected = new HashSet<int>(liveAllCrew);
            var histSet = new HashSet<int>(histTargetDupes);
            foreach (int liveId in liveTargetDupes)
            {
                if (histSet.Contains(liveId))
                    continue;
                if (isProvenBornInTargetWorld != null && isProvenBornInTargetWorld(liveId))
                {
                    expected.Remove(liveId);
                    continue;
                }
                throw new InvalidDataException($"复制人 (ID={liveId}) 在检查点之后出现且无法确认仅属于本星，已中止单星回档以防误删，请使用全宇宙回档。");
            }
            expected.UnionWith(histSet);
            return expected;
        }

        public static void VerifyClosure(RocketSave map, KsavSection records, HashSet<int> expectedCrew)
        {
            var ids = new HashSet<int>();
            var modules = new HashSet<int>();
            var doors = new HashSet<int>();
            var targets = new HashSet<int>();
            var crew = Crew(records);
            if (!crew.SetEquals(expectedCrew)) throw new InvalidDataException("回档后的复制人名单不一致。");
            foreach (var world in map.Worlds.Values)
            foreach (var other in map.Worlds.Values)
                if (world.WorldId != other.WorldId && world.OffsetX < other.MaxXExclusive && other.OffsetX < world.MaxXExclusive
                    && world.OffsetY < other.MaxYExclusive && other.OffsetY < world.MaxYExclusive)
                    throw new InvalidDataException($"星球 w{world.WorldId} 与 w{other.WorldId} 网格重叠。");
            foreach (var group in records.Groups)
            foreach (var record in group.Records)
            {
                if (record.TryReadKPrefabInstanceId(out int id) && id > 0 && !ids.Add(id))
                    throw new InvalidDataException($"回档后的对象编号重复：{id}。");
                if (record.TryReadMinionProxyTargetId(out int target) && target > 0 && !crew.Contains(target))
                    throw new InvalidDataException($"复制人代理缺少目标：{target}。");
                if (record.FindComponent("RocketModuleCluster") != null && (id <= 0 || !modules.Add(id)))
                    throw new InvalidDataException($"火箭模块编号异常：{id}。");
                if (record.FindComponent("ClustercraftExteriorDoor") != null
                    && (!record.TryReadClustercraftExteriorDoorTargetWorldId(out int cabin) || !targets.Add(cabin)))
                    throw new InvalidDataException($"火箭外门目标异常：{id}。");
                if (record.PrefabTag == "ClustercraftInteriorDoor" || record.FindComponent("ClustercraftInteriorDoor") != null)
                {
                    int found = -1;
                    foreach (var rect in map.Worlds.Values)
                        if (!map.Planets.Contains(rect.WorldId) && rect.ContainsPosition(record.PosX, record.PosY)) found = rect.WorldId;
                    if (found < 0 || !doors.Add(found)) throw new InvalidDataException($"火箭内门位置异常：{id}。");
                }
            }
            foreach (var craft in map.Crafts.Values)
                foreach (int module in craft.Modules)
                    if (!modules.Remove(module)) throw new InvalidDataException($"火箭模块缺失或重复：{module}。");
            if (modules.Count != 0 || !targets.SetEquals(doors) || targets.Count != map.Worlds.Count - map.Planets.Count)
                throw new InvalidDataException("回档后的火箭模块、内舱或舱门未配对。");
        }
    }
}

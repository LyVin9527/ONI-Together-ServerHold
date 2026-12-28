using System;
using System.Collections.Generic;
using System.IO;

namespace Shared.SharedUniverse
{
    /// <summary>Detached save facts only. Never resolve a checkpoint Ref against the running KPrefabIDTracker.</summary>
    public sealed class SavedRocket
    {
        public int Id;
        public int NetId;
        public readonly Dictionary<int, (float X, float Y, string Tag)> Positions = new Dictionary<int, (float, float, string)>();
        public int OriginWorld = -1;
        public WorldRect? Interior;
        public readonly List<int> Modules = new List<int>();
        public readonly List<int> LaunchWorlds = new List<int>();
        public int Dock = -1;
        public int Departure = -1;
        public int Destination = -1;
    }

    public sealed class RocketSave
    {
        public readonly Dictionary<int, SavedRocket> Crafts = new Dictionary<int, SavedRocket>();
        public readonly Dictionary<int, WorldRect> Worlds = new Dictionary<int, WorldRect>();
        public readonly HashSet<int> Planets = new HashSet<int>();

        private int PlanetAt(SaveLoadRootRecord part)
        {
            foreach (int id in Planets)
                if (Worlds[id].ContainsPosition(part.PosX, part.PosY)) return id;
            return -1;
        }

        public void LinkRocket(SavedRocket craft, Dictionary<int, SaveLoadRootRecord> parts, int previousPad, int previousPlanet)
        {
            int door = -1;
            int dock = -1;
            foreach (int id in craft.Modules)
            {
                if (!parts.TryGetValue(id, out var part) || part.FindComponent("RocketModuleCluster") == null)
                    throw new InvalidDataException($"火箭 (ID={craft.Id}) 缺少模块 (ID={id})，请换用其他检查点。");
                if (part.TryReadClustercraftExteriorDoorTargetWorldId(out int cabin))
                {
                    if (door >= 0 && cabin != door)
                        throw new InvalidDataException($"火箭 (ID={craft.Id}) 的舱门指向不同内舱。");
                    door = cabin;
                }
                craft.Positions.Add(id, (part.PosX, part.PosY, part.PrefabTag));
                int planet = PlanetAt(part);
                if (planet < 0) continue;
                if (dock >= 0 && dock != planet)
                    throw new InvalidDataException($"火箭 (ID={craft.Id}) 的模块分布在不同星球，请换用其他检查点。");
                dock = planet;
            }
            if ((craft.Interior?.WorldId ?? -1) != door)
                throw new InvalidDataException($"火箭 (ID={craft.Id}) 与舱门编号不匹配，请换用其他检查点。");

            craft.Dock = dock;
            craft.Departure = previousPlanet;
            if (parts.TryGetValue(previousPad, out var pad) && pad.FindComponent("LaunchPad") != null)
                craft.Departure = PlanetAt(pad);
            craft.OriginWorld = FlyingInteriorRules.Origin(craft.LaunchWorlds, dock >= 0 ? dock : craft.Departure);
            Crafts.Add(craft.Id, craft);
        }
    }

    /// <summary>One selection per save: a flying module can have a meaningless transform, even (0,0) on w0.</summary>
    public sealed class OwnerWorlds
    {
        internal readonly List<WorldRect> Rects = new List<WorldRect>();
        internal readonly Dictionary<int, bool> Rockets = new Dictionary<int, bool>();
        internal bool HasRocket { get; private set; }
        internal int WorldId => Rects[0].WorldId;

        internal OwnerWorlds(WorldRect home) => Rects.Add(home);

        internal bool ContainsPosition(float x, float y)
        {
            foreach (var rect in Rects)
                if (rect.ContainsPosition(x, y)) return true;
            return false;
        }

        internal bool ContainsCell(int cell, int width)
        {
            foreach (var rect in Rects)
                if (rect.ContainsCell(cell, width)) return true;
            return false;
        }

        internal bool TryRocket(SaveLoadRootRecord record, out bool owned)
        {
            owned = false;
            return Rockets.Count != 0 && record.TryReadKPrefabInstanceId(out int id) && Rockets.TryGetValue(id, out owned);
        }

        internal void Add(int id, bool owned)
        {
            if (id <= 0 || Rockets.ContainsKey(id))
                throw new InvalidDataException($"火箭或模块编号无效或重复 (ID={id})。请换用其他检查点。");
            Rockets.Add(id, owned);
            HasRocket |= owned;
        }
    }

    public sealed class OwnerCluster
    {
        public OwnerWorlds Live { get; }
        public OwnerWorlds Historical { get; }
        public IReadOnlyList<WorldRect> Worlds => Live.Rects;
        public bool HasRockets => Live.HasRocket || Historical.HasRocket;
        /// <summary>True whenever any non-owned/foreign rocket is docked on the target world in T0 or T1 (even with SameStack).</summary>
        public bool HasForeignDockedRocket { get; private set; }
        public readonly HashSet<int> OutputWorldIds = new HashSet<int>();

        private OwnerCluster(WorldRect home)
        {
            Live = new OwnerWorlds(home);
            Historical = new OwnerWorlds(home);
        }

        public static OwnerCluster Resolve(WorldRect home, RocketSave live, RocketSave hist, int width, int height,
            Func<int, string?>? ownerOf = null)
        {
            var plan = new OwnerCluster(home);
            if (!live.Planets.Contains(home.WorldId) || !hist.Planets.Contains(home.WorldId))
                throw LayoutChanged(home.WorldId);
            ValidateWorld(home, live, hist, width, height);
            var ids = new SortedSet<int>(live.Crafts.Keys);
            ids.UnionWith(hist.Crafts.Keys);
            foreach (int id in ids)
            {
                live.Crafts.TryGetValue(id, out var now);
                hist.Crafts.TryGetValue(id, out var then);
                bool SameStack()
                {
                    if (now == null || then == null || now.Dock != then.Dock || now.Modules.Count != then.Modules.Count
                        || !Nullable.Equals(now.Interior, then.Interior) || !new HashSet<int>(now.Modules).SetEquals(then.Modules)) return false;
                    foreach (var module in now.Positions)
                        if (!then.Positions.TryGetValue(module.Key, out var other) || !other.Equals(module.Value)) return false;
                    return true;
                }

                // Scope owned rockets strictly to the target world (home.WorldId) — NEVER merge all rockets across
                // a player's other owned planets (e.g. rolling back secondary C must never touch or delete rockets on
                // Home A, and rolling back Home A must never touch rockets based on C).
                int Origin(SavedRocket? rocket) =>
                    rocket == null ? -1 : FlyingInteriorRules.Origin(rocket.LaunchWorlds, rocket.OriginWorld);

                int a = Origin(now), b = Origin(then);
                bool owned = a == home.WorldId || b == home.WorldId;
                bool atHome = now?.Dock == home.WorldId || then?.Dock == home.WorldId;
                if ((owned || atHome) && now != null && then != null && now.NetId != 0 && then.NetId != 0 && now.NetId != then.NetId)
                    throw new InvalidDataException($"火箭编号 (ID={id}) 已复用，请选择同一艘火箭的检查点。");
                if (!owned && atHome)
                {
                    if (!SameStack())
                        throw new InvalidDataException($"其他玩家的火箭 (ID={id}) 在本星的停靠位置或模块已变化，请换用其他检查点。");
                    plan.HasForeignDockedRocket = true;
                }
                if (owned)
                {
                    if ((a >= 0 && a != home.WorldId) || (b >= 0 && b != home.WorldId))
                        throw new InvalidDataException($"火箭 (ID={id}) 已在本星与其他星球之间转移。请改选转移后的检查点。");
                    if (then != null && then.Dock >= 0 && then.Dock != home.WorldId)
                    {
                        if (!SameStack())
                            throw new InvalidDataException($"检查点中的火箭 (ID={id}) 停在其他星球，请选择返航后的检查点。");
                        owned = false;
                    }
                    if (now != null && now.Dock >= 0 && now.Dock != home.WorldId)
                    {
                        if (!SameStack())
                            throw new InvalidDataException($"当前火箭 (ID={id}) 停在其他星球，无法安全单星回档，请先返航或使用全宇宙回档。");
                        owned = false;
                    }
                    if (!Nullable.Equals(now?.Interior, then?.Interior))
                        throw LayoutChanged(now?.Interior?.WorldId ?? then?.Interior?.WorldId ?? -1);
                    if (owned && now?.Interior is WorldRect interior)
                    {
                        if (live.Planets.Contains(interior.WorldId) || hist.Planets.Contains(interior.WorldId))
                            throw LayoutChanged(interior.WorldId);
                        ValidateWorld(interior, live, hist, width, height);
                        foreach (var existing in plan.Worlds)
                            if (existing.WorldId == interior.WorldId) throw LayoutChanged(interior.WorldId);
                        plan.Live.Rects.Add(interior);
                        plan.Historical.Rects.Add(interior);
                    }
                }
                Register(plan.Live, now, owned);
                Register(plan.Historical, then, owned);
            }
            plan.OutputWorldIds.UnionWith(live.Worlds.Keys);
            foreach (var rect in plan.Live.Rects) plan.OutputWorldIds.Remove(rect.WorldId);
            foreach (var rect in plan.Historical.Rects) plan.OutputWorldIds.Add(rect.WorldId);
            return plan;
        }

        private static void Register(OwnerWorlds side, SavedRocket? craft, bool owned)
        {
            if (craft == null) return;
            side.Add(craft.Id, owned);
            foreach (int module in craft.Modules) side.Add(module, owned);
        }

        private static InvalidDataException LayoutChanged(int id) => new InvalidDataException(
            $"星球或火箭内舱 w{id} 的编号或网格位置已变化。请选用火箭建造或拆除后、内舱布局相同的检查点，或由房主执行全宇宙回档。");

        private static void ValidateWorld(WorldRect rect, RocketSave live, RocketSave hist, int width, int height)
        {
            if (rect.Width <= 0 || rect.Height <= 0 || rect.OffsetX < 0 || rect.OffsetY < 0
                || rect.OffsetX > width - rect.Width || rect.OffsetY > height - rect.Height)
                throw LayoutChanged(rect.WorldId);
            Check(live);
            Check(hist);

            void Check(RocketSave save)
            {
                if (!save.Worlds.TryGetValue(rect.WorldId, out var saved) || !rect.Equals(saved))
                    throw LayoutChanged(rect.WorldId);
                foreach (var other in save.Worlds.Values)
                    if (other.WorldId != rect.WorldId
                        && other.OffsetX < rect.MaxXExclusive && other.MaxXExclusive > rect.OffsetX
                        && other.OffsetY < rect.MaxYExclusive && other.MaxYExclusive > rect.OffsetY)
                        throw LayoutChanged(rect.WorldId);
            }
        }

        internal void ValidateRockets(KsavSection live, KsavSection hist, CrossWorldConflictReport report)
        {
            var now = Classify(live, Live, report.LiveWorldRocketIds);
            var then = Classify(hist, Historical, report.HistoricalWorldRocketIds);
            foreach (var pair in now)
                if (then.TryGetValue(pair.Key, out bool previous) && pair.Value != previous)
                    report.Conflicts.Add($"火箭或模块 (ID={pair.Key}) 在本星与外部星球之间转移，无法安全回档。");

            Dictionary<int, bool> Classify(KsavSection ksav, OwnerWorlds side, List<int> ownedIds)
            {
                var seen = new Dictionary<int, bool>();
                foreach (var group in ksav.Groups)
                foreach (var record in group.Records)
                {
                    if (record.FindComponent("Clustercraft") == null && record.FindComponent("RocketModuleCluster") == null
                        && record.FindComponent("RoboPilotModule") == null && record.FindComponent("PassengerRocketModule") == null
                        && record.FindComponent("ClustercraftExteriorDoor") == null)
                    {
                        if (side.TryRocket(record, out _))
                            report.Conflicts.Add($"火箭编号被其他对象占用 ({record.PrefabTag})，请换用其他检查点。");
                        continue;
                    }
                    if (!record.TryReadKPrefabInstanceId(out int id) || id <= 0 || seen.ContainsKey(id))
                    {
                        report.Conflicts.Add($"无法确认火箭或模块编号 (ID={id})。");
                        continue;
                    }
                    if (!side.Rockets.TryGetValue(id, out bool owned))
                    {
                        owned = side.ContainsPosition(record.PosX, record.PosY);
                        if (record.FindComponent("Clustercraft") != null || record.TryReadClustercraftExteriorDoorTargetWorldId(out _))
                            report.Conflicts.Add($"火箭 (ID={id}) 的内舱或模块关联不完整，请换用其他检查点。");
                    }
                    if (owned) ownedIds.Add(id);
                    seen.Add(id, owned);
                }
                foreach (int id in side.Rockets.Keys)
                    if (!seen.ContainsKey(id))
                        report.Conflicts.Add($"存档缺少火箭或模块 (ID={id})，请换用其他检查点。");
                return seen;
            }
        }
    }
}

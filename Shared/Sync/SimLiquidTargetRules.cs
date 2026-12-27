using System;
using System.Collections.Generic;

namespace Shared.Sync
{
    /// <summary>The native sim consumes queued changes before the managed grid reflects them.</summary>
    public sealed class SimLiquidTargetRules
    {
        public const byte LiquidImpermeable = 0x02;

        private readonly Func<int, int> _world; // -1 outside the grid
        private readonly Func<int, bool> _solid;
        private readonly Func<int, bool> _impermeable;
        private readonly Func<int, ushort, bool> _vacuumOrSame;
        private readonly Dictionary<int, uint> _pendingSolid = new Dictionary<int, uint>();
        private readonly Dictionary<int, uint> _pendingImpermeable = new Dictionary<int, uint>();
        private readonly List<int> _settled = new List<int>();
        private uint _generation;

        public SimLiquidTargetRules(Func<int, int> world, Func<int, bool> solid,
            Func<int, bool> impermeable, Func<int, ushort, bool> vacuumOrSame)
        {
            _world = world;
            _solid = solid;
            _impermeable = impermeable;
            _vacuumOrSame = vacuumOrSame;
        }

        public void Replace(int cell, bool solid, float mass)
        {
            if (solid && mass > 0f) _pendingSolid[cell] = _generation;
            else _pendingSolid.Remove(cell);
        }

        public void Dig(int cell) => _pendingSolid.Remove(cell);

        public void ChangeProperties(int cell, byte properties, bool set)
        {
            if ((properties & LiquidImpermeable) == 0) return;
            if (set) _pendingImpermeable[cell] = _generation;
            else _pendingImpermeable.Remove(cell);
        }

        public void AfterFrame()
        {
            _generation++;
            Prune(_pendingSolid, _solid);
            Prune(_pendingImpermeable, _impermeable);
        }

        private void Prune(Dictionary<int, uint> pending, Func<int, bool> confirmed)
        {
            if (pending.Count == 0) return;
            foreach (var pair in pending)
                if (unchecked(_generation - pair.Value) >= 2 || _world(pair.Key) < 0 || confirmed(pair.Key))
                    _settled.Add(pair.Key);
            foreach (int cell in _settled) pending.Remove(cell);
            _settled.Clear();
        }

        public void Clear()
        {
            _pendingSolid.Clear();
            _pendingImpermeable.Clear();
            _settled.Clear();
            _generation = 0;
        }

        private bool IsBlockedForLiquid(int cell) =>
            _solid(cell) || _impermeable(cell) || _pendingSolid.ContainsKey(cell) || _pendingImpermeable.ContainsKey(cell);

        // FallingWater owns the particle until there is an upward landing in the same world.
        public int ResolveBlockedLiquidCell(int startCell, int width)
        {
            int world = _world(startCell);
            if (world < 0 || width <= 0) return -1;
            int cell = startCell;
            while (IsBlockedForLiquid(cell))
            {
                cell += width;
                if (_world(cell) != world) return -1;
            }
            return cell;
        }

        public int ResolveAddition(int startCell, int width, ushort element)
        {
            int cell = ResolveBlockedLiquidCell(startCell, width);
            if (cell >= 0) return cell;
            int world = _world(startCell);
            if (world < 0 || width <= 0) return -1;
            bool Accepts(int c) => _world(c) == world && !IsBlockedForLiquid(c) && _vacuumOrSame(c, element);
            // Above was already tried. Never wrap left/right across a grid row.
            int x = startCell % width;
            if (x > 0 && Accepts(startCell - 1)) return startCell - 1;
            if (x + 1 < width && Accepts(startCell + 1)) return startCell + 1;
            if (Accepts(startCell - width)) return startCell - width;
            return -1;
        }
    }
}

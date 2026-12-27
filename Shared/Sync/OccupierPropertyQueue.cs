using System;
using System.Collections.Generic;

namespace Shared.Sync
{
    /// <summary>Install dry barriers before displacing trapped liquid. Preserve order within each pass.</summary>
    public sealed class OccupierPropertyQueue
    {
        private readonly List<(int Cell, byte Properties, int Callback)> _pending = new();
        private readonly List<(int Cell, byte Properties, int Callback)> _wet = new();
        private bool _flushing;

        public bool TryBuffer(int cell, byte properties, int callback)
        {
            if (_flushing || (properties & SimLiquidTargetRules.LiquidImpermeable) == 0) return false;
            _pending.Add((cell, properties, callback));
            return true;
        }

        public void Flush(Func<int, bool> containsLiquid, System.Action<int, byte, int> send)
        {
            if (_flushing || _pending.Count == 0) return;
            _flushing = true;
            try
            {
                foreach (var entry in _pending)
                {
                    if (containsLiquid(entry.Cell)) _wet.Add(entry);
                    else send(entry.Cell, entry.Properties, entry.Callback);
                }
                foreach (var entry in _wet) send(entry.Cell, entry.Properties, entry.Callback);
            }
            finally
            {
                Clear();
                _flushing = false;
            }
        }

        public void Clear()
        {
            _pending.Clear();
            _wet.Clear();
        }
    }
}

#nullable enable
using System;
using System.Collections.Generic;

namespace Shared.Commands
{
    /// <summary>Things by the cell they are in. A cell can hold several; one that moves is put into its new cell.</summary>
    public sealed class CellIndex<T> where T : class
    {
        private readonly Dictionary<int, List<T>> _byCell = new Dictionary<int, List<T>>();
        private readonly Dictionary<T, int> _cellOf = new Dictionary<T, int>();

        /// <summary>Cells with at least one entry.</summary>
        public int Cells => _byCell.Count;

        public void Put(int cell, T thing)
        {
            if (_cellOf.TryGetValue(thing, out int old) && old == cell)
                return;
            Remove(thing);
            if (!_byCell.TryGetValue(cell, out var here))
                _byCell[cell] = here = new List<T>(1);
            here.Add(thing);
            _cellOf[thing] = cell;
        }

        public bool Remove(T thing)
        {
            if (!_cellOf.TryGetValue(thing, out int cell))
                return false;
            _cellOf.Remove(thing);
            var here = _byCell[cell];
            here.Remove(thing);
            if (here.Count == 0)
                _byCell.Remove(cell);
            return true;
        }

        /// <summary>A copy: the caller may remove what it finds.</summary>
        public T[] At(int cell) => _byCell.TryGetValue(cell, out var here) ? here.ToArray() : Array.Empty<T>();

        public void Clear()
        {
            _byCell.Clear();
            _cellOf.Clear();
        }
    }
}

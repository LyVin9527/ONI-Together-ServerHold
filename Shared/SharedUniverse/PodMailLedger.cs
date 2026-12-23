#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Shared.SharedUniverse
{
    /// <summary>One printing-pod shipment that arrived.</summary>
    public sealed class MailDelivery
    {
        public int Id;
        public int FromWorld = -1;
        public int ToWorld = -1;
        /// <summary>Game time of the arrival (GameClock seconds).</summary>
        public float DeliveredAt;
        public int ItemCount;
        public float Mass;
    }

    /// <summary>
    /// The last shipments that arrived (pure; the host writes it, a save component stores it). <see cref="PodMailModel"/>
    /// forgets a shipment on arrival, but rolling back only one of its two planets doubles the goods (sent from the
    /// planet: they are back in its pod and still at the destination) or loses them (sent to it: gone from both).
    /// </summary>
    public sealed class PodMailLedger
    {
        public const int MaxEntries = 64;

        private readonly List<MailDelivery> _entries = new List<MailDelivery>();

        /// <summary>Oldest first.</summary>
        public IReadOnlyList<MailDelivery> Entries => _entries;

        public void Add(MailDelivery delivery)
        {
            if (delivery == null)
                return;
            _entries.Add(delivery);
            if (_entries.Count > MaxEntries)
                _entries.RemoveRange(0, _entries.Count - MaxEntries);
        }

        /// <summary>Deliveries from or to <paramref name="world"/> after the checkpoint at <paramref name="checkpointTime"/>.</summary>
        public List<MailDelivery> CrossedSince(int world, double checkpointTime)
        {
            var result = new List<MailDelivery>();
            foreach (var d in _entries)
                if (d.DeliveredAt > checkpointTime && d.FromWorld != d.ToWorld && (d.FromWorld == world || d.ToWorld == world))
                    result.Add(d);
            return result;
        }

        /// <summary>Replaces the entries from saved lists; entries past the shortest list are dropped.</summary>
        public void Restore(List<int>? ids, List<int>? from, List<int>? to, List<float>? deliveredAt, List<int>? itemCounts, List<float>? masses)
        {
            _entries.Clear();
            if (ids == null || from == null || to == null || deliveredAt == null || itemCounts == null || masses == null)
                return;
            int n = Math.Min(Math.Min(Math.Min(ids.Count, from.Count), Math.Min(to.Count, deliveredAt.Count)), Math.Min(itemCounts.Count, masses.Count));
            for (int i = Math.Max(0, n - MaxEntries); i < n; i++)
                _entries.Add(new MailDelivery
                {
                    Id = ids[i], FromWorld = from[i], ToWorld = to[i], DeliveredAt = deliveredAt[i], ItemCount = itemCounts[i], Mass = masses[i],
                });
        }

        /// <summary>What a rollback of <paramref name="world"/> would do to these deliveries, one line each (at most <paramref name="maxLines"/>).</summary>
        public static string Describe(IReadOnlyList<MailDelivery> crossed, int world, Func<int, string> worldName, int maxLines = 5)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < crossed.Count && i < maxLines; i++)
            {
                var d = crossed[i];
                if (sb.Length > 0)
                    sb.Append('\n');
                sb.Append(string.Format(CultureInfo.InvariantCulture, "#{0} {1}→{2}：{3} 件 {4:0.#} kg，{5}",
                    d.Id, worldName(d.FromWorld), worldName(d.ToWorld), d.ItemCount, d.Mass,
                    d.FromWorld == world ? "回档后可能两边各有一份" : "回档后会消失"));
            }
            if (crossed.Count > maxLines)
                sb.Append(string.Format(CultureInfo.InvariantCulture, "\n……另有 {0} 单", crossed.Count - maxLines));
            return sb.ToString();
        }
    }
}

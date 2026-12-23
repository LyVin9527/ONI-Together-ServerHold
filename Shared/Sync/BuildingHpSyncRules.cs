#nullable enable
using System;

namespace Shared.Sync
{
    /// <summary>
    /// Events to fire on a client after applying host-authoritative BuildingHP hitpoints via SetHitPoints,
    /// because BuildingHP.SetHitPoints only assigns the field without firing GameHashes transitions.
    /// </summary>
    [Flags]
    public enum BuildingHpSyncEvents : byte
    {
        None = 0,
        ReceivedDamage = 1,
        PartiallyRepaired = 2,
        FullyRepaired = 4,
    }

    public static class BuildingHpSyncRules
    {
        public static int ClampHitPoints(float rawValue, int maxHitPoints, int fallbackHitPoints)
        {
            if (maxHitPoints <= 0)
                return 0;
            if (float.IsNaN(rawValue) || float.IsInfinity(rawValue))
                return ClampInt(fallbackHitPoints, 0, maxHitPoints);
            // Match Mathf.RoundToInt range safety without throwing on out-of-range floats.
            double rounded = Math.Round(rawValue);
            if (rounded <= 0.0)
                return 0;
            if (rounded >= maxHitPoints)
                return maxHitPoints;
            return (int)rounded;
        }

        public static BuildingHpSyncEvents GetEvents(int oldHitPoints, int newHitPoints, int maxHitPoints, bool isInHealthyPerfect)
        {
            if (newHitPoints < oldHitPoints)
                return BuildingHpSyncEvents.ReceivedDamage;

            if (newHitPoints > oldHitPoints)
            {
                var events = BuildingHpSyncEvents.PartiallyRepaired;
                if (newHitPoints >= maxHitPoints)
                    events |= BuildingHpSyncEvents.FullyRepaired;
                return events;
            }

            // Self-heal a client already at max HP whose BuildingHP state machine stayed stuck in imperfect/damaged.
            if (newHitPoints >= maxHitPoints && !isInHealthyPerfect)
                return BuildingHpSyncEvents.PartiallyRepaired | BuildingHpSyncEvents.FullyRepaired;

            return BuildingHpSyncEvents.None;
        }

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}

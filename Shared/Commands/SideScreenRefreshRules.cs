#nullable enable
using System.Collections.Generic;
using Shared.Helpers;

namespace Shared.Commands
{
    public enum SideScreenRefreshAction : byte
    {
        /// <summary>Leave the open panels alone.</summary>
        Skip = 0,
        /// <summary>The player is typing or dragging: when that is over.</summary>
        Later = 1,
        /// <summary>Storage filter: redraw its rows, show the object again in the other panels.</summary>
        RedrawFilter = 2,
        /// <summary>Geotuner: redraw its list of geysers.</summary>
        RedrawGeysers = 3,
        /// <summary>Show the object again in place.</summary>
        Refresh = 4,
    }

    /// <summary>
    /// What an open details panel does when the network changed a setting of its object. State the host reports while things run
    /// (a door on a busy corridor opens and closes every few seconds) is no setting: a panel that shows it listens to the object.
    /// </summary>
    public static class SideScreenRefreshRules
    {
        private static readonly HashSet<int> StateReports = new HashSet<int>
        {
            DeterministicHash.Hash32("DoorOpenState"),
            DeterministicHash.Hash32("DoorStateComplete"),
            DeterministicHash.Hash32("DoorLogicState"),
            DeterministicHash.Hash32("BuildingHitPoints"),
            DeterministicHash.Hash32("StateMachineState"),
            DeterministicHash.Hash32("GeoTunerTimer"),
            DeterministicHash.Hash32("GeoTunerWorked"),
        };

        public static bool IsStateReport(int configHash) => StateReports.Contains(configHash);

        /// <param name="configHash">The setting that changed; 0: something else (a name, a geyser analysed).</param>
        public static SideScreenRefreshAction Decide(int configHash, bool hasTreeFilter, bool isGeoTuner, bool textFocused, bool dragging)
        {
            if (IsStateReport(configHash))
                return SideScreenRefreshAction.Skip;
            if (textFocused || dragging)
                return SideScreenRefreshAction.Later;
            if (hasTreeFilter)
                return SideScreenRefreshAction.RedrawFilter;
            return isGeoTuner ? SideScreenRefreshAction.RedrawGeysers : SideScreenRefreshAction.Refresh;
        }
    }
}

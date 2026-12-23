#nullable enable
using System.Collections.Generic;
using System.Linq;
using Shared.Helpers;

namespace Shared.Commands
{
    /// <summary>
    /// Which setting of a building a change is about (the part of a <see cref="PendingCommandTable"/> entry). Of two changes of
    /// the same one the newer counts; changes of different ones have nothing to do with each other. Every tag of a storage filter
    /// is a setting of its own: with the filter as one, a teammate's change of one tag was lost for good on a client whose
    /// player had just changed another.
    /// </summary>
    public static class SettingParts
    {
        // One setting with several names: what sets it and what takes that back, and names for the same thing.
        private static readonly string[][] OneSetting =
        {
            new[] { "StorageFilterAdd", "StorageFilterRemove" },
            new[] { "FilterTag", "FilterTagString", "FilterElement" },
            new[] { "ThresholdDir", "ThresholdDirection" },
            new[] { "AccessControlMinion", "AccessControlClear" },
            new[] { "AccessControlRobot", "AccessControlRobotClear" },
            new[] { "UprootPlant", "CancelUprootPlant" },
            new[] { "ReconstructRequest", "ReconstructCancel" },
            new[] { "ReceptacleEntityTag", "ReceptacleCancelRequest" },
            new[] { "SuitLockerRequestSuit", "SuitLockerNoSuit" },
            new[] { "ArtableState", "ArtableDefault" },
            new[] { "AlarmName", "AlarmNotificationName" },
            new[] { "AlarmTooltip", "AlarmNotificationTooltip" },
            new[] { "AlarmType", "AlarmNotificationType" },
            new[] { "AlarmPause", "AlarmPauseOnNotify" },
            new[] { "AlarmZoom", "AlarmZoomOnNotify" },
        };

        // The text says which of several it is (a tag, a hex of the star map). In all others it is the value.
        private static readonly HashSet<int> ByText = Hashes(
            "StorageFilterAdd", "AccessControlDefault", "AccessControlRobot", "FlatTagFilter", "MissileLauncherAmmo",
            "GeneticSeedForbidden", "ClusterLocHex");

        // The index does (a duplicant, one of several switches, the pipe layer, one of several sliders).
        private static readonly HashSet<int> ByIndex = Hashes(
            "AccessControlMinion", "QueueToggleable", "EmptyConduitMarked", "Slider");

        private static readonly Dictionary<int, int> FirstName = OneSetting
            .SelectMany(names => names.Skip(1), (names, other) => (Other: DeterministicHash.Hash32(other), First: DeterministicHash.Hash32(names[0])))
            .ToDictionary(pair => pair.Other, pair => pair.First);

        private static HashSet<int> Hashes(params string[] names) => new HashSet<int>(names.Select(DeterministicHash.Hash32));

        /// <param name="configHash">BuildingConfigPacket.ConfigHash.</param>
        /// <param name="text">BuildingConfigPacket.StringValue.</param>
        /// <param name="index">BuildingConfigPacket.SliderIndex.</param>
        /// <returns>Never 0: that stands for every setting of the building.</returns>
        public static int Of(int configHash, string? text, int index)
        {
            int part = FirstName.TryGetValue(configHash, out int first) ? first : configHash;
            if (ByText.Contains(part))
                part = unchecked(part * 397) ^ DeterministicHash.Hash32(text);
            else if (ByIndex.Contains(part))
                part = unchecked(part * 397) ^ index;
            return part != 0 ? part : 1;
        }
    }
}

#nullable enable
using System.Collections.Generic;

namespace Shared.SharedUniverse
{
    /// <summary>
    /// Which planet a packet is about, while a client still has to take over a live rollback of one: what the host says of that
    /// planet is held back from it (LiveWorldSwapService.ShouldSuppressBroadcastToClient). The planet is that of the object or the
    /// cell the packet names. A core test holds the packets of the mod against these lists; a new one that fits none fails it.
    /// </summary>
    public static class SwapPacketScopeRules
    {
        /// <summary>Fields with the NetId of what the packet is about; the first one a packet has counts.</summary>
        public static readonly string[] NetIdFields =
        {
            "NetId", "NetID", "MinionNetId", "TargetNetId", "EntityNetId", "BuildingNetId", "ObjectNetId", "WorkerNetId",
            "ReceptacleNetId", "LauncherNetId", "TelescopeNetId", "DupeNetId",
        };

        /// <summary>Fields with the cell it happens in, for packets that name no object (or one with no NetId yet).</summary>
        public static readonly string[] CellFields = { "Cell", "LauncherCell", "TelescopeCell" };

        /// <summary>Packets the host looks into by type, because they name several objects.</summary>
        public static readonly HashSet<string> LookedInto = new HashSet<string>
        {
            "BuildingConfigPacket", "SyncVarPacket", "SyncVarBatchPacket", "ClientRpcPacket", "ToggleEffectPacket", "StorageItemPacket",
            "SuitTankSyncPacket", "SuitLockerEquipPacket", "AssignmentPacket", "EntityChunkStatePacket", "StorageChunkStatePacket",
        };

        private const string SeveralPlanets = "speaks of several planets; what it changes on the old one goes when the rollback replaces it";
        private const string OwnFilter = "its syncer leaves out the planets the client still waits for";
        private const string NoCells = "is about no planet's cells or objects";
        private const string ToHost = "is only sent to the host";

        /// <summary>Packets that go out all the same, and why that does no harm.</summary>
        public static readonly Dictionary<string, string> LetThrough = new Dictionary<string, string>
        {
            ["BuildingStatePacket"] = SeveralPlanets,
            ["BulkSenderPacket"] = "only wraps packets that were looked at one by one",
            ["CellDigestReplyPacket"] = ToHost,
            ["ChatHistorySyncPacket"] = NoCells,
            ["CheckpointListResponsePacket"] = NoCells,
            ["ChoreStatePacket"] = SeveralPlanets,
            ["ConduitContentsPacket"] = OwnFilter,
            ["CritterRemovedPacket"] = SeveralPlanets,
            ["DiggingStatePacket"] = SeveralPlanets,
            ["DisinfectStatePacket"] = SeveralPlanets,
            ["DuplicantDeathPacket"] = SeveralPlanets,
            ["EntityDigestPacket"] = SeveralPlanets,
            ["EntityResyncRequestPacket"] = ToHost,
            ["FallingParticlesBatchPacket"] = SeveralPlanets,
            ["FlightClockSnapshotPacket"] = NoCells,
            ["GameStateRequestPacket"] = NoCells,
            ["HomeClaimRequestPacket"] = ToHost,
            ["ImmigrantOptionsPacket"] = NoCells,
            ["InstantiationsPacket"] = SeveralPlanets,
            ["LogicTickBundlePacket"] = "a client that has taken over the rollback gets a fresh keyframe",
            ["OutpostMembershipPacket"] = NoCells,
            ["PlayerCommandAppliedPacket"] = SeveralPlanets,
            ["PodMailArrivalPacket"] = SeveralPlanets,
            ["PrioritizeStatePacket"] = SeveralPlanets,
            ["ResearchStatePacket"] = NoCells,
            ["RocketCraftStatePacket"] = NoCells,
            ["RocketFlightStatePacket"] = NoCells,
            ["RocketIdentityDeltaPacket"] = NoCells,
            ["RocketInteriorWorldPacket"] = "creates or removes the inside of a rocket, which is a world of its own",
            ["RollbackCoSignPacket"] = ToHost,
            ["RollbackPreviewPacket"] = NoCells,
            ["RollbackStatusPacket"] = NoCells,
            ["ScheduleAddPacket"] = NoCells,
            ["ScheduleRowPacket"] = NoCells,
            ["SolidConduitContentsPacket"] = OwnFilter,
            ["StorageDigestPacket"] = SeveralPlanets,
            ["StorageResyncRequestPacket"] = ToHost,
            ["ThermalSyncPacket"] = OwnFilter,
            ["TrailPointsPacket"] = NoCells,
            ["UniverseAuthoritySnapshotPacket"] = NoCells,
            ["UtilityBuildPacket"] = "carries a path; the host takes no orders of other players for a planet that is held",
            ["WorldDataPacket"] = "is the world itself",
            ["WorldUpdatePacket"] = OwnFilter,
        };
    }
}

#nullable enable
using System;
using System.Globalization;

namespace Shared.Sync
{
    /// <summary>
    /// Pure-managed decision rules for <c>ToggleableHandler</c> and <c>Prioritizable.RemoveRef</c>
    /// preventing negative <c>Prioritizable.refCount</c> drift when clients toggle buildings
    /// (<c>BuildingEnabledButton</c> / <c>ConnectionManager</c>).
    /// </summary>
    public static class ToggleableRefRules
    {
        /// <summary>
        /// Net <c>Prioritizable</c> refCount delta when syncing <c>QueueToggleable</c>:
        /// +1 when transitioning unqueued -&gt; queued on a ref-counted handler (must run BEFORE <c>Toggleable.Toggle</c>
        /// so the new <c>WorkChore&lt;Toggleable&gt;</c> subscribes to <c>Prioritizable.onPriorityChanged</c>),
        /// -1 when transitioning queued -&gt; unqueued, 0 otherwise.
        /// </summary>
        public static int ComputeQueuePrioritizableDelta(bool isRefCountedHandler, bool currentlyQueued, bool targetQueued)
        {
            if (!isRefCountedHandler || currentlyQueued == targetQueued)
                return 0;
            return targetQueued ? 1 : -1;
        }

        /// <summary>
        /// When <c>ToggleableChange</c> invokes <c>HandleToggle()</c> on a ref-counted handler whose queue
        /// was never locally tracked on this peer, <c>HandleToggle()</c> unconditionally calls
        /// <c>Prioritizable.RemoveRef</c>. Pre-adding 1 ref makes the call ref-neutral so it neither drives
        /// <c>refCount</c> negative nor steals another active chore's ref (such as <c>Deconstructable</c>).
        /// </summary>
        public static bool NeedsPreHandleAddRef(bool isRefCountedHandler, bool hadLocalToggleRef)
        {
            return isRefCountedHandler && !hadLocalToggleRef;
        }

        /// <summary>Guards <c>Prioritizable.RemoveRef</c> so refCount never drops below 0.</summary>
        public static bool ShouldAllowRemoveRef(int currentRefCount)
        {
            return currentRefCount > 0;
        }
    }

    /// <summary>
    /// Pure-managed decision rules for client-side <c>DehydratedFoodPackage.StorageChangeHandler</c>
    /// during replicated storage updates (<c>StorageReconciler</c> / <c>StorageItemPacket</c>).
    /// </summary>
    public enum DehydratedStorageChangeAction : byte
    {
        AllowRehydrate = 0,
        DehydrateAndSkip = 1,
        SkipAssert = 2,
    }

    public static class DehydratedStorageGuardRules
    {
        public static DehydratedStorageChangeAction DecideClientStorageChange(bool itemStillInStorage, int storageItemCount)
        {
            if (itemStillInStorage)
                return storageItemCount == 1 ? DehydratedStorageChangeAction.DehydrateAndSkip : DehydratedStorageChangeAction.SkipAssert;
            return storageItemCount == 0 ? DehydratedStorageChangeAction.AllowRehydrate : DehydratedStorageChangeAction.SkipAssert;
        }
    }

    /// <summary>
    /// Pure-managed filter for purely static 1-frame structural buildings (ladders, fire poles,
    /// passive backwalls, plain structural tiles) that inherit <c>Operational</c> from ONI's base
    /// building template but have no state-driven animation.
    /// </summary>
    public static class StaticBuildingAnimRules
    {
        public static bool IsStaticNonAnimatedStructure(
            bool isLadder,
            bool hasSleepable,
            bool isBackwallLayer,
            bool hasLogicPorts,
            bool isTilePiece,
            bool hasDoor,
            bool hasPlantablePlot,
            bool isStorageTile)
        {
            if (isLadder && !hasSleepable)
                return true;
            if (isBackwallLayer && !hasLogicPorts)
                return true;
            if (isTilePiece && !hasDoor && !hasPlantablePlot && !isStorageTile && !hasLogicPorts)
                return true;
            return false;
        }
    }

    /// <summary>
    /// Pure-managed encoding/decoding rules for rocket <c>AssignmentGroupController</c> group IDs
    /// (which vanilla formats with a process-local <c>KPrefabID.InstanceID</c>).
    /// </summary>
    public static class RocketAssignmentGroupRules
    {
        public const string NetIdGroupPrefix = "@netid:";
        private const string InstanceGroupSuffix = "_assignmentGroup";

        public static bool IsInstanceAssignmentGroup(string? groupId)
        {
            return !string.IsNullOrEmpty(groupId)
                && groupId!.EndsWith(InstanceGroupSuffix, StringComparison.Ordinal);
        }

        public static bool IsOwnHabitatSelfAssign(string? groupId, string? ownControllerGroupId)
        {
            return !string.IsNullOrEmpty(groupId)
                && !string.IsNullOrEmpty(ownControllerGroupId)
                && string.Equals(groupId, ownControllerGroupId, StringComparison.Ordinal);
        }

        public static string EncodeGroupId(string rawGroupId, int controllerNetId)
        {
            if (controllerNetId != 0 && IsInstanceAssignmentGroup(rawGroupId))
                return NetIdGroupPrefix + controllerNetId.ToString(CultureInfo.InvariantCulture);
            return rawGroupId ?? string.Empty;
        }

        public static bool TryParseNetIdGroup(string? groupId, out int controllerNetId)
        {
            controllerNetId = 0;
            if (string.IsNullOrEmpty(groupId) || !groupId!.StartsWith(NetIdGroupPrefix, StringComparison.Ordinal))
                return false;
            return int.TryParse(
                groupId.Substring(NetIdGroupPrefix.Length),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out controllerNetId) && controllerNetId != 0;
        }
    }
}

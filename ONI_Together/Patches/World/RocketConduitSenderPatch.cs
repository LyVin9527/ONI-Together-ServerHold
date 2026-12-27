using HarmonyLib;
using Shared.Profiling;

namespace ONI_Together.Patches.World
{
    [HarmonyPatch(typeof(RocketConduitSender), nameof(RocketConduitSender.FindPartner))]
    internal static class RocketConduitSenderPatch
    {
        public static bool Prefix(RocketConduitSender __instance)
        {
            using var _ = Profiler.Scope();

            if (__instance == null || __instance.gameObject == null || ClusterManager.Instance == null)
                return false;

            WorldContainer world = ClusterManager.Instance.GetWorld(__instance.gameObject.GetMyWorldId());
            if (world == null)
            {
                bool found = __instance.TryGetComponent<ClustercraftExteriorDoor>(out var door) && door != null;
                return Shared.Rockets.ConduitPartnerRules.MayFindOffGrid(found, found && door.HasTargetWorld());
            }

            if (world.IsModuleInterior)
            {
                var clustercraft = world.GetComponent<Clustercraft>();
                if (clustercraft?.ModuleInterface?.GetPassengerModule() == null)
                    return false;
            }
            else if (__instance.GetComponent<ClustercraftExteriorDoor>() == null)
            {
                return false;
            }

            return true;
        }
    }
}

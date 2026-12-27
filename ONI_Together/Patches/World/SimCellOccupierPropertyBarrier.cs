using System;
using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.SharedUniverse;
using Shared.Sync;

namespace ONI_Together.Patches.World
{
    internal static class SimCellOccupierPropertyBarrier
    {
        private static readonly OccupierPropertyQueue Pending = new();
        [ThreadStatic] private static bool _insideSpawn;
        private static bool _loadingHost;

        // SceneInitializerLoader clears isLoadingScene before Unity Start, and StartServer
        // can be delayed. Remember host intent until the first native frame.
        internal static void BeginLoad(bool willHost) => _loadingHost = willHost;

        internal static void ResetOnLevelLoad()
        {
            _loadingHost = false;
            _insideSpawn = false;
            Pending.Clear();
        }

        private static bool ContainsLiquid(int cell) =>
            Grid.Mass[cell] > 0f && Grid.Element[cell] != null && Grid.Element[cell].IsLiquid;

        internal static void FlushPending() => Pending.Flush(ContainsLiquid, SimMessages.SetCellProperties);

        [HarmonyPatch(typeof(SimCellOccupier), nameof(SimCellOccupier.OnSpawn))]
        private static class OnSpawn_Patch
        {
            private static void Prefix(SimCellOccupier __instance, out bool __state)
            {
                __state = _insideSpawn;
                // Includes tracked swap objects whose Start runs in the Phase 5 yield.
                _insideSpawn = _loadingHost
                    || (KMonoBehaviour.isLoadingScene && (MultiplayerSession.IsHost || MultiplayerSession.ShouldHostAfterLoad))
                    || (MultiplayerSession.IsHost && LiveWorldSwapGuard.IsSpawningSwapObject(__instance));
            }

            private static void Finalizer(bool __state) => _insideSpawn = __state;
        }

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.SetCellProperties))]
        private static class SetProperties_Patch
        {
            [HarmonyPriority(Priority.Last)]
            private static bool Prefix(int gameCell, byte properties, int callbackIdx) =>
                !_insideSpawn || !Grid.IsValidCell(gameCell) || !Pending.TryBuffer(gameCell, properties, callbackIdx);
        }

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.NewGameFrame))]
        private static class NewGameFrame_Patch
        {
            private static void Prefix()
            {
                _loadingHost = false;
                FlushPending();
            }
        }

        [HarmonyPatch(typeof(Game), nameof(Game.OnCleanUp))]
        private static class OnCleanUp_Patch
        {
            private static void Prefix() => ResetOnLevelLoad();
        }
    }
}

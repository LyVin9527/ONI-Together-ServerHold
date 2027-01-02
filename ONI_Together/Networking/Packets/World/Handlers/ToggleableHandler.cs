using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Shared.Profiling;
using Shared.Sync;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World.Handlers
{
    public class ToggleableHandler : IBuildingConfigHandler
    {

        static readonly AccessTools.FieldRef<Toggleable, List<KeyValuePair<IToggleHandler, Chore>>> TargetsRef =
            AccessTools.FieldRefAccess<Toggleable, List<KeyValuePair<IToggleHandler, Chore>>>("targets");

        static readonly AccessTools.FieldRef<BuildingEnabledButton, bool> BuildingQueuedToggleRef =
            AccessTools.FieldRefAccess<BuildingEnabledButton, bool>("queuedToggle");

        static readonly AccessTools.FieldRef<ConnectionManager, bool> ConnectionQueuedToggleRef =
            AccessTools.FieldRefAccess<ConnectionManager, bool>("toggleQueued");

        private static readonly int[] _hashes = new int[]
        {
            Shared.Helpers.DeterministicHash.Hash32("QueueToggleable"),
            Shared.Helpers.DeterministicHash.Hash32("ToggleableChange"),
        };

        public int[] SupportedConfigHashes => _hashes;

        private static bool IsRefCountedHandler(IToggleHandler handler, out BuildingEnabledButton beb, out ConnectionManager cm)
        {
            beb = handler as BuildingEnabledButton;
            cm = handler as ConnectionManager;
            return beb != null || cm != null;
        }

        public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
        {
            using var _ = Profiler.Scope();

            if (go == null)
            {
                //DebugConsole.LogError($"[ToggleableHandler] HUGE Nope!");
                return false;
            }

            Toggleable toggleable = go.GetComponent<Toggleable>();

            if (toggleable == null) {
                //DebugConsole.LogError($"[ToggleableHandler] Big Nope!");
                return false;
            }

            var targets = TargetsRef(toggleable);
            int targetIndex = (packet.SliderIndex >= 0 && packet.SliderIndex < targets.Count)
                ? packet.SliderIndex
                : targets.FindIndex(pair => pair.Key is Component c && c.gameObject == go);

            if (targetIndex == -1)
            {
                //DebugConsole.LogError($"[ToggleableHandler] Nope!");
                return false;
            }

            //DebugConsole.Log($"[ToggleableHandler] Handling Toggleable Change on {go.name} with Index {targetIndex}");

            bool targetState = packet.Value > 0.5f;

            if (packet.ConfigHash == Shared.Helpers.DeterministicHash.Hash32("QueueToggleable"))
            {
                //DebugConsole.Log($"[ToggleableHandler] Queue Toggleable Change current={toggleable.IsToggleQueued(targetIndex)} new={targetState}");

                // Check if we are already in our target state
                bool currentlyQueued = toggleable.IsToggleQueued(targetIndex);
                if (targetState != currentlyQueued)
                {
                    IToggleHandler handler = targets[targetIndex].Key;
                    bool isRefCounted = IsRefCountedHandler(handler, out var beb, out var cm);
                    int refDelta = ToggleableRefRules.ComputeQueuePrioritizableDelta(isRefCounted, currentlyQueued, targetState);

                    // Mirror BuildingEnabledButton.OnMenuToggle / ConnectionManager.OnMenuToggle:
                    // AddRef BEFORE Toggleable.Toggle so the new WorkChore<Toggleable> binds to Prioritizable,
                    // and keep queuedToggle/toggleQueued in sync so HandleToggle's RemoveRef never drives refCount < 0.
                    if (beb != null) BuildingQueuedToggleRef(beb) = targetState;
                    if (cm != null) ConnectionQueuedToggleRef(cm) = targetState;
                    if (refDelta > 0)
                        Prioritizable.AddRef(go);

                    toggleable.Toggle(targetIndex);

                    if (refDelta < 0 && go.TryGetComponent<Prioritizable>(out var prio) && prio != null && prio.IsPrioritizable())
                        Prioritizable.RemoveRef(go);
                    if (isRefCounted)
                        Game.Instance?.userMenu?.Refresh(go);
                }
                return true;
            }
            else if (packet.ConfigHash == Shared.Helpers.DeterministicHash.Hash32("ToggleableChange"))
            {
                IToggleHandler handler = targets[targetIndex].Key;
                //DebugConsole.Log($"[ToggleableHandler] Changing Toggleable State current={handler.IsHandlerOn()} new={targetState}");

                // Check if we are already in our target state
                if (targetState != handler.IsHandlerOn())
                {
                    bool isRefCounted = IsRefCountedHandler(handler, out var beb, out var cm);
                    bool hadLocalRef = targets[targetIndex].Value != null
                        || (beb != null && BuildingQueuedToggleRef(beb))
                        || (cm != null && ConnectionQueuedToggleRef(cm));

                    targets[targetIndex].Value?.Cancel("Host completed toggle");
                    targets[targetIndex] = new KeyValuePair<IToggleHandler, Chore>(handler, null);

                    // If this peer never held a local toggle ref, compensate before HandleToggle() so its
                    // unconditional Prioritizable.RemoveRef() neither drops refCount < 0 nor steals another chore's ref.
                    if (ToggleableRefRules.NeedsPreHandleAddRef(isRefCounted, hadLocalRef))
                        Prioritizable.AddRef(go);

                    handler.HandleToggle();
                    toggleable.GetComponent<KSelectable>()?.RemoveStatusItem(Db.Get().BuildingStatusItems.PendingSwitchToggle);
                }
                return true;
            }

            return false;
        }
    }
}

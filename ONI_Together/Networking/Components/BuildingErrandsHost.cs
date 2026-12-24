using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Chores;
using ONI_Together.Networking.States;
using Shared.Sync;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Networking.Components
{
    internal static class BuildingErrandsHost
    {
        private sealed class Viewer
        {
            public uint Request;
            public byte[] LastSent;
        }

        private sealed class Watch
        {
            public readonly Dictionary<ulong, Viewer> Viewers = new();
            public readonly BuildingErrandReader Reader = new();
            public byte[] Body;
        }

        private static readonly Dictionary<int, Watch> Watches = new();
        private static readonly Dictionary<ulong, int> Targets = new();

        // Context constructors also run on worker threads. Never read the subscription dictionaries
        // there. U60 moves IsMoreSatisfying from the early to the late check while this panel is open;
        // only the late failure counts as a potential success in BuildingChoresPanel.AddChoreEntry.
        [HarmonyPatch(typeof(RootMenu), nameof(RootMenu.IsBuildingChorePanelActive))]
        internal static class RemotePanel
        {
            internal static volatile bool Open;

            private static void Postfix(ref bool __result)
            {
                if (Open) __result = true;
            }
        }

        internal static void SetSubscription(ulong peer, int id, uint request, bool subscribe)
        {
            if (!subscribe)
            {
                if (Watches.TryGetValue(id, out var existing) && existing.Viewers.TryGetValue(peer, out var viewer)
                    && viewer.Request == request) ForgetPlayer(peer);
                return;
            }

            if (Game.Instance == null || peer == MultiplayerSession.HostUserID ||
                !MultiplayerSession.ConnectedPlayers.TryGetValue(peer, out var player) || player?.Connection == null ||
                !player.ProtocolVerified || player.readyState != ClientReadyState.Ready) return;

            ForgetPlayer(peer);
            if (!NetworkIdentityRegistry.Exists(id) || !NetworkIdentityRegistry.TryGetGameObject(id, out var target))
                return;

            bool start = !Watches.TryGetValue(id, out var watch);
            if (start) Watches[id] = watch = new Watch();
            Targets[peer] = id;
            RemotePanel.Open = true;
            watch.Viewers[peer] = new Viewer { Request = request };
            if (start) Game.Instance.StartCoroutine(Stream(id, target, watch));
        }

        internal static void ForgetPlayer(ulong peer)
        {
            if (!Targets.TryGetValue(peer, out int id)) return;
            Targets.Remove(peer);
            var watch = Watches[id];
            watch.Viewers.Remove(peer);
            if (watch.Viewers.Count == 0) Watches.Remove(id);
            RemotePanel.Open = Targets.Count != 0;
        }

        internal static void ResetOnLevelLoad()
        {
            Targets.Clear();
            Watches.Clear();
            RemotePanel.Open = false;
        }

        // No global Update hook or per-building component. The last unsubscribe retires this loop;
        // a new watch for the same deterministic NetId must not revive the old coroutine.
        private static IEnumerator Stream(int id, GameObject target, Watch watch)
        {
            yield return null;
            var wait = new WaitForSecondsRealtime(0.5f);
            bool warned = false;
            while (Watches.TryGetValue(id, out var live) && live == watch)
            {
                if (!MultiplayerSession.IsHostInSession || target.IsNullOrDestroyed() ||
                    !NetworkIdentityRegistry.Exists(id) || !NetworkIdentityRegistry.TryGetGameObject(id, out var current)
                    || current != target)
                {
                    foreach (ulong peer in watch.Viewers.Keys) Targets.Remove(peer);
                    Watches.Remove(id);
                    RemotePanel.Open = Targets.Count != 0;
                    yield break;
                }

                try
                {
                    if (GlobalChoreProvider.Instance != null)
                    {
                        var body = watch.Reader.Read(target);
                        if (BuildingErrands.Changed(watch.Body, body)) watch.Body = body;
                        foreach (var pair in watch.Viewers)
                        {
                            var viewer = pair.Value;
                            if (viewer.LastSent == watch.Body) continue;
                            var packet = new BuildingErrandsPacket { NetId = id, Request = viewer.Request, Body = watch.Body };
                            if (PacketSender.SendToPlayer(pair.Key, packet, PacketSendMode.Reliable))
                                viewer.LastSent = watch.Body;
                        }
                        warned = false;
                    }
                }
                catch (System.Exception ex)
                {
                    if (!warned) DebugConsole.LogWarning($"[BuildingErrands] {id}: {ex}");
                    warned = true;
                }
                yield return wait;
            }
        }
    }
}

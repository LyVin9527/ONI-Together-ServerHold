using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ONI_Together.Commands;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Tools.Build;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Packets.World.Handlers;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Protocol 30 P1-1: Synchronizes <see cref="Reconstructable"/> ("Change Material" button in DetailsScreenMaterialPanel).
	/// Without this, a client clicking Change Material sent a plain QueueDeconstruction packet so the host permanently
	/// demolished the building without rebuilding it, while host-triggered TryCommenceReconstruct placed a replacement
	/// construction site via BuildingDef.TryPlace bypassing BuildToolPatch.
	/// </summary>
	internal static class ReconstructablePatches
	{
		internal static bool SuppressDeconstructBroadcast;

		// HOST: replacement sites the game is about to place, (cell, building).
		private static readonly HashSet<(int Cell, string PrefabId)> _expectedSites = new HashSet<(int Cell, string PrefabId)>();

		public static void ResetOnLevelLoad() => _expectedSites.Clear();

		/// <summary>HOST: a rollback of these planets dropped what the game had scheduled there, replacement sites included.</summary>
		public static void ForgetSites(ICollection<int> worlds) =>
			_expectedSites.RemoveWhere(site => Grid.IsValidCell(site.Cell) && worlds.Contains(Grid.WorldIdx[site.Cell]));

		[HarmonyPatch(typeof(Reconstructable), nameof(Reconstructable.RequestReconstruct), new[] { typeof(Tag) })]
		internal static class Reconstructable_RequestReconstruct_Patch
		{
			static void Prefix(out bool __state)
			{
				__state = SuppressDeconstructBroadcast;
				SuppressDeconstructBroadcast = true;
			}

			static void Postfix(Reconstructable __instance, Tag newElement)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.InActiveSession || BuildingConfigPacket.IsApplyingPacket || __instance == null)
					return;

				var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
				if (identity.NetId == 0)
					identity.RegisterIdentity();
				if (identity.NetId == 0)
					return;

				var packet = new BuildingConfigPacket
				{
					NetId = identity.NetId,
					Cell = Grid.PosToCell(__instance.gameObject),
					ConfigHash = Shared.Helpers.DeterministicHash.Hash32(AuthoritativeStateHandler.ReconstructRequestKey),
					ConfigType = BuildingConfigType.String,
					Value = __instance.ReconstructRequested ? 1f : 0f,
					StringValue = newElement.IsValid ? newElement.Name : string.Empty
				};

				if (MultiplayerSession.IsHost)
					PacketSender.SendToAllClients(packet);
				else
					PacketSender.SendToHost(packet);
			}

			static void Finalizer(bool __state)
			{
				SuppressDeconstructBroadcast = __state;
			}
		}

		[HarmonyPatch(typeof(Reconstructable), nameof(Reconstructable.CancelReconstructOrder))]
		internal static class Reconstructable_CancelReconstructOrder_Patch
		{
			static void Prefix(out bool __state)
			{
				__state = SuppressDeconstructBroadcast;
				SuppressDeconstructBroadcast = true;
			}

			static void Postfix(Reconstructable __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.InActiveSession || BuildingConfigPacket.IsApplyingPacket || __instance == null)
					return;

				var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
				if (identity.NetId == 0)
					identity.RegisterIdentity();
				if (identity.NetId == 0)
					return;

				var packet = new BuildingConfigPacket
				{
					NetId = identity.NetId,
					Cell = Grid.PosToCell(__instance.gameObject),
					ConfigHash = Shared.Helpers.DeterministicHash.Hash32(AuthoritativeStateHandler.ReconstructCancelKey),
					ConfigType = BuildingConfigType.Boolean,
					Value = 0f
				};

				if (MultiplayerSession.IsHost)
					PacketSender.SendToAllClients(packet);
				else
					PacketSender.SendToHost(packet);
			}

			static void Finalizer(bool __state)
			{
				SuppressDeconstructBroadcast = __state;
			}
		}

		/// <summary>
		/// Never schedule local reconstruction closures on clients. On the host the game's closure places the replacement site on
		/// the next game tick (or when its paused planet runs again); <see cref="BuildingDef_TryPlace_ReplacementSitePatch"/>
		/// then tells the clients.
		/// </summary>
		[HarmonyPatch(typeof(Reconstructable), nameof(Reconstructable.TryCommenceReconstruct))]
		internal static class Reconstructable_TryCommenceReconstruct_ClientGuard
		{
			static bool Prefix(Reconstructable __instance)
			{
				if (MultiplayerSession.InActiveSession && MultiplayerSession.IsClient)
					return false;

				if (!MultiplayerSession.IsHostInSession || __instance == null || !__instance.ReconstructRequested)
					return true;

				try
				{
					var deconstructable = __instance.GetComponent<Deconstructable>();
					var building = __instance.GetComponent<Building>();
					if (deconstructable == null || !deconstructable.allowDeconstruction || building == null || building.Def == null)
						return true;

					int cell = Grid.PosToCell(building.transform.position);
					if (Grid.IsValidCell(cell))
						_expectedSites.Add((cell, building.Def.PrefabID));
				}
				catch (System.Exception ex)
				{
					DebugConsole.LogWarning($"[ReconstructablePatches] Failed to note a pending reconstruct: {ex.Message}");
				}
				return true;
			}
		}

		/// <summary>
		/// The site as TryPlace returns it is complete: rotation, materials, facade and priority are set. Looking it up in the
		/// grid afterwards missed everything that can be rotated (its cells are claimed in OnSpawn, a frame later) and all
		/// bridges (their center cell never is), and those sites stayed invisible to the clients.
		/// </summary>
		[HarmonyPatch(typeof(BuildingDef), nameof(BuildingDef.TryPlace), new[] { typeof(GameObject), typeof(Vector3), typeof(Orientation), typeof(IList<Tag>), typeof(string), typeof(bool), typeof(int) })]
		internal static class BuildingDef_TryPlace_ReplacementSitePatch
		{
			static void Postfix(BuildingDef __instance, Vector3 pos, GameObject __result)
			{
				if (_expectedSites.Count == 0)
					return;
				int cell = Grid.PosToCell(pos);
				if (!_expectedSites.Remove((cell, __instance.PrefabID)) || !MultiplayerSession.IsHostInSession)
					return;
				var site = __result != null ? __result.GetComponent<Constructable>() : null;
				if (site == null)
				{
					DebugConsole.LogWarning($"[ReconstructablePatches] No replacement site for {__instance.PrefabID} at {cell}: the place is not free.");
					return;
				}
				var order = SiteOrder.Of(site);
				PacketSender.SendToAllClients(new BuildPacket(order.PrefabId, cell, order.Orientation, order.Tags(), __instance.ObjectLayer,
					facadeID: order.Facade, priority: order.Priority));
				DebugConsole.Log($"[ReconstructablePatches] Host broadcast replacement site {order.PrefabId} at {cell} ({order.Orientation}, priority {order.Priority.priority_value})");
			}
		}
	}
}

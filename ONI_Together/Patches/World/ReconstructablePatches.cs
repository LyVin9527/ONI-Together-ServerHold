using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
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
		/// Never schedule local reconstruction closures on clients; on the host capture live building metadata
		/// before <c>Deconstructable.OnCompleteWork</c> destroys the wrapper and broadcast the replacement
		/// <see cref="BuildPacket"/> on the next game tick once <c>BuildingDef.TryPlace</c> creates the site
		/// (avoiding fragile compiler-generated <c>&lt;&gt;c__DisplayClass</c> field reflection).
		/// </summary>
		[HarmonyPatch(typeof(Reconstructable), nameof(Reconstructable.TryCommenceReconstruct))]
		internal static class Reconstructable_TryCommenceReconstruct_ClientGuard
		{
			internal struct PendingInfo
			{
				public bool Active;
				public BuildingDef Def;
				public int Cell;
				public Orientation Orientation;
				public Tag[] Elements;
				public string FacadeId;
			}

			static bool Prefix(Reconstructable __instance, out PendingInfo __state)
			{
				__state = default;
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
					if (!Grid.IsValidCell(cell))
						return true;

					var tags = __instance.selectedElementsTags;
					if (tags == null || tags.Length == 0)
						return true;

					var copyTags = new Tag[tags.Length];
					System.Array.Copy(tags, copyTags, tags.Length);

					__state = new PendingInfo
					{
						Active = true,
						Def = building.Def,
						Cell = cell,
						Orientation = building.Orientation,
						Elements = copyTags,
						FacadeId = building.GetComponent<BuildingFacade>()?.CurrentFacade ?? "DEFAULT_FACADE",
					};
				}
				catch (System.Exception ex)
				{
					DebugConsole.LogWarning($"[ReconstructablePatches] Failed to capture pending reconstruct: {ex.Message}");
				}
				return true;
			}

			static void Postfix(PendingInfo __state)
			{
				if (!__state.Active || !MultiplayerSession.IsHostInSession || GameScheduler.Instance == null)
					return;

				var info = __state;
				// FIFO ScheduleNextGameTick runs immediately after Klei's closure scheduled inside TryCommenceReconstruct.
				GameScheduler.Instance.ScheduleNextGameTick("ReconstructBroadcast", _ =>
				{
					if (!MultiplayerSession.IsHostInSession || info.Def == null || !Grid.IsValidCell(info.Cell))
						return;

					ObjectLayer siteLayer = info.Def.ObjectLayer;
					GameObject placedSite = Grid.Objects[info.Cell, (int)siteLayer];
					if ((placedSite == null || placedSite.GetComponent<Constructable>() == null)
						&& info.Def.ReplacementLayer != ObjectLayer.NumLayers)
					{
						siteLayer = info.Def.ReplacementLayer;
						placedSite = Grid.Objects[info.Cell, (int)siteLayer];
					}
					if ((placedSite == null || placedSite.GetComponent<Constructable>() == null)
						&& info.Def.TileLayer != ObjectLayer.NumLayers)
					{
						siteLayer = info.Def.TileLayer;
						placedSite = Grid.Objects[info.Cell, (int)siteLayer];
					}
					if (placedSite == null || placedSite.GetComponent<Constructable>() == null)
						return;

					var packet = new BuildPacket(
						info.Def.PrefabID,
						info.Cell,
						info.Orientation,
						info.Elements,
						info.Def.ObjectLayer,
						instantBuild: false,
						facadeID: info.FacadeId);
					PacketSender.SendToAllClients(packet);
					DebugConsole.Log($"[ReconstructablePatches] Host broadcast replacement BuildPacket for {info.Def.PrefabID} at cell {info.Cell} (layer={siteLayer})");
				});
			}
		}
	}
}

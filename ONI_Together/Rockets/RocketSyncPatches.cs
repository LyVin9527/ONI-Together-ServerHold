using System.Collections.Generic;
using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using Shared.Rockets;
using UnityEngine;

namespace ONI_Together.Rockets
{
	/// <summary>What a rocket op's prefix saw before the game's method ran (the target can move or go during the call).</summary>
	internal struct RocketOpState
	{
		public GameObject Target;
		public bool Instant;
		public int TargetNetId;
		public int TargetCell;

		public static RocketOpState Capture(RocketOpKind kind, GameObject target) => new RocketOpState
		{
			Target = target,
			Instant = RocketAssemblySync.LocalInstant(kind),
			TargetNetId = RocketAssemblySync.NetIdOf(target),
			TargetCell = target != null ? Grid.PosToCell(target) : -1,
		};
	}

	internal static class RocketSyncPatches
	{
		// --- craft identity: the Clustercraft carries a saved NetworkIdentity like buildings do ---

		[HarmonyPatch(typeof(Clustercraft), nameof(Clustercraft.OnPrefabInit))]
		internal static class Clustercraft_OnPrefabInit_Patch
		{
			public static void Postfix(Clustercraft __instance)
			{
				if (__instance != null)
					__instance.gameObject.AddOrGet<NetworkIdentity>();
			}
		}

		// Ensure rocket interior doors carry NetworkIdentity on prefab init so SaveLoadRoot preserves their NetId
		// across host+client save/reload and single-world rollback (fixes HostOnly ClustercraftInteriorDoor divergence).
		[HarmonyPatch(typeof(ClustercraftInteriorDoorConfig), nameof(ClustercraftInteriorDoorConfig.CreatePrefab))]
		internal static class ClustercraftInteriorDoorConfig_CreatePrefab_Patch
		{
			public static void Postfix(GameObject __result)
			{
				if (__result == null)
					return;
				var saveRoot = __result.GetComponent<SaveLoadRoot>();
				if (saveRoot != null)
					ONI_Together.Misc.Utils.TryDeclareOptionalComponent<NetworkIdentity>(saveRoot);
				__result.AddOrGet<NetworkIdentity>();
			}
		}

		// AddBaseModule activates the craft before linking the engine. Never inspect it synchronously.
		[HarmonyPatch(typeof(Clustercraft), nameof(Clustercraft.OnSpawn))]
		internal static class CheckEmptyCraft
		{
			public static void Postfix(Clustercraft __instance)
			{
				if (__instance == null)
					return;
				if (MultiplayerSession.IsHostInSession)
					SharedUniverse.UniverseAuthorityStateV1.Instance?.RegisterOrSyncCraft(__instance);
				if (__instance.ModuleInterface != null && __instance.ModuleInterface.ClusterModules?.Count == 0)
					__instance.StartCoroutine(DeleteIfStillEmpty(__instance));
			}

			private static System.Collections.IEnumerator DeleteIfStillEmpty(Clustercraft craft)
			{
				yield return null;
				yield return null;
				if (craft != null && craft.ModuleInterface != null && craft.ModuleInterface.ClusterModules?.Count == 0
					&& (craft.ModuleInterface.modules?.Count ?? 0) == 0 && craft.GetComponent<WorldContainer>() == null)
					craft.gameObject.DeleteObject();
			}
		}

		[HarmonyPatch(typeof(CraftModuleInterface), nameof(CraftModuleInterface.CompleteSelfDestruct))]
		internal static class CraftModuleInterface_CompleteSelfDestruct_Patch
		{
			public static void Prefix(CraftModuleInterface __instance, out int __state)
			{
				__state = 0;
				if (MultiplayerSession.IsHostInSession && __instance != null)
				{
					__state = RocketAssemblySync.NetIdOf(__instance.gameObject);
					ONI_Together.ServerMode.UniverseLedgerService.OnRocketSelfDestructing(__instance);
				}
			}

			public static void Postfix(int __state)
			{
				if (MultiplayerSession.IsHostInSession && __state != 0)
					SharedUniverse.UniverseAuthorityStateV1.Instance?.Model.RetireRocket(null, __state);
			}
		}

		// Pre-mutation CabinCreated barrier BEFORE Constructable.FinishConstruction spawns a new habitat module
		// (never save inside ClustercraftExteriorDoor.OnSpawn / MayCreate where targetWorldId == -1).
		[HarmonyPatch(typeof(Constructable), "FinishConstruction")]
		internal static class Constructable_FinishConstruction_CabinBarrier_Patch
		{
			public static void Prefix(Constructable __instance)
			{
				if (!MultiplayerSession.IsHostInSession || __instance == null)
					return;
				if (__instance.building?.Def?.BuildingComplete?.GetComponent<ClustercraftExteriorDoor>() != null)
					ONI_Together.ServerMode.UniverseLedgerService.PrepareCabinCreatedBarrier(__instance.gameObject);
			}
		}

		// Pre-mutation CabinDestroyed barrier BEFORE Deconstructable.OnCompleteWork destroys a habitat module
		// (never save inside ClustercraftExteriorDoor.OnCleanUp where SaveLoadRoot has already unregistered).
		[HarmonyPatch(typeof(Deconstructable), "OnCompleteWork")]
		internal static class Deconstructable_OnCompleteWork_CabinBarrier_Patch
		{
			public static void Prefix(Deconstructable __instance)
			{
				if (!MultiplayerSession.IsHostInSession || __instance == null)
					return;
				if (__instance.GetComponent<ClustercraftExteriorDoor>() != null)
					ONI_Together.ServerMode.UniverseLedgerService.PrepareCabinDestroyedBarrier(__instance.gameObject);
			}
		}

		// --- assembly: side-screen calls (client -> request, host -> broadcast) ---

		[HarmonyPatch(typeof(LaunchPad), nameof(LaunchPad.AddBaseModule))]
		internal static class LaunchPad_AddBaseModule_Patch
		{
			public static bool Prefix(LaunchPad __instance, BuildingDef moduleDefID, IList<Tag> elements, ref GameObject __result, out RocketOpState __state)
			{
				if (__instance == null) { __state = default; return false; }
				__state = RocketOpState.Capture(RocketOpKind.AddBase, __instance.gameObject);
				if (!RocketAssemblySync.ClientMustRedirect)
				{
					// U60-764961 LaunchPad.AddBaseModule lacks `if (gameObject == null) return null;` and instantiates
					// an empty Clustercraft + throws NRE whenever TryPlace fails (occupied cell, existing rocket, blocked space).
					if (!RocketAssemblySync.CanAddBaseModule(__instance, moduleDefID, __state.Instant, out string reason))
					{
						DebugTools.DebugConsole.LogWarning($"[Rockets] Blocked AddBaseModule({moduleDefID?.PrefabID}) on pad @{__state.TargetCell}: {reason}");
						__result = null;
						return false;
					}
					if (MultiplayerSession.IsHostInSession && __state.Instant && moduleDefID?.BuildingComplete?.GetComponent<ClustercraftExteriorDoor>() != null)
						ONI_Together.ServerMode.UniverseLedgerService.PrepareCabinCreatedBarrier(__instance.gameObject);
					return true;
				}
				RocketAssemblySync.Request(RocketOpKind.AddBase, __instance.gameObject, moduleDefID, elements);
				__result = null;
				return false;
			}

			public static void Postfix(LaunchPad __instance, BuildingDef moduleDefID, IList<Tag> elements, GameObject __result, RocketOpState __state)
			{
				if (__instance == null) return;
				RocketAssemblySync.OnHostApplied(RocketOpKind.AddBase, __state.TargetNetId, __state.TargetCell, __instance.gameObject, moduleDefID, elements, __result, __state.Instant);
			}
		}

		[HarmonyPatch(typeof(ReorderableBuilding), nameof(ReorderableBuilding.AddModule))]
		internal static class ReorderableBuilding_AddModule_Patch
		{
			public static bool Prefix(ReorderableBuilding __instance, BuildingDef def, IList<Tag> buildMaterials, ref GameObject __result, out RocketOpState __state)
			{
				if (__instance == null) { __state = default; return false; }
				__state = RocketOpState.Capture(RocketOpKind.Add, __instance.gameObject);
				if (!RocketAssemblySync.ClientMustRedirect)
				{
					if (MultiplayerSession.IsHostInSession && __state.Instant && def?.BuildingComplete?.GetComponent<ClustercraftExteriorDoor>() != null)
						ONI_Together.ServerMode.UniverseLedgerService.PrepareCabinCreatedBarrier(__instance.gameObject);
					return true;
				}
				RocketAssemblySync.Request(RocketOpKind.Add, __instance.gameObject, def, buildMaterials);
				__result = null;
				return false;
			}

			public static void Postfix(ReorderableBuilding __instance, BuildingDef def, IList<Tag> buildMaterials, GameObject __result, RocketOpState __state)
			{
				if (__instance == null) return;
				RocketAssemblySync.OnHostApplied(RocketOpKind.Add, __state.TargetNetId, __state.TargetCell, __instance.gameObject, def, buildMaterials, __result, __state.Instant);
			}
		}

		[HarmonyPatch(typeof(ReorderableBuilding), nameof(ReorderableBuilding.ConvertModule))]
		internal static class ReorderableBuilding_ConvertModule_Patch
		{
			public static bool Prefix(ReorderableBuilding __instance, BuildingDef toModule, IList<Tag> materials, ref GameObject __result, out RocketOpState __state)
			{
				if (__instance == null) { __state = default; return false; }
				__state = RocketOpState.Capture(RocketOpKind.Convert, __instance.gameObject);
				if (!RocketAssemblySync.ClientMustRedirect)
				{
					if (MultiplayerSession.IsHostInSession)
					{
						if (__instance.GetComponent<ClustercraftExteriorDoor>() != null)
							ONI_Together.ServerMode.UniverseLedgerService.PrepareCabinDestroyedBarrier(__instance.gameObject);
						if (__state.Instant && toModule?.BuildingComplete?.GetComponent<ClustercraftExteriorDoor>() != null)
							ONI_Together.ServerMode.UniverseLedgerService.PrepareCabinCreatedBarrier(__instance.gameObject);
					}
					RocketAssemblySync.OwnDestruction(__instance.gameObject);
					return true;
				}
				RocketAssemblySync.Request(RocketOpKind.Convert, __instance.gameObject, toModule, materials);
				__result = null;
				return false;
			}

			public static void Postfix(BuildingDef toModule, IList<Tag> materials, GameObject __result, RocketOpState __state)
			{
				if (__result == null && !__state.Instant && __state.Target != null)
					RocketAssemblySync.CancelDestruction(__state.Target);
				// A destroyed target still has an op to replay. Only a skipped capture has a CLR null.
				if (ReferenceEquals(__state.Target, null)) return;
				RocketAssemblySync.OnHostApplied(RocketOpKind.Convert, __state.TargetNetId, __state.TargetCell, __state.Target, toModule, materials, __result, __state.Instant);
			}
		}

		/// <summary>
		/// Prunes already-destroyed modules from ReorderableBuilding.toBeRemoved before Sort/RemoveModule runs;
		/// prevents OniMoono Component.ThrowDestroyed() NRE from aborting ProcessToBeRemoved before toBeRemoved.Clear().
		/// </summary>
		[HarmonyPatch(typeof(ReorderableBuilding), "ProcessToBeRemoved")]
		internal static class ReorderableBuilding_ProcessToBeRemoved_Patch
		{
			public static void Prefix()
			{
				var list = ReorderableBuilding.toBeRemoved;
				if (list == null || list.Count == 0)
					return;
				for (int i = list.Count - 1; i >= 0; i--)
				{
					if (list[i] == null)
						list.RemoveAt(i);
				}
			}

			private static float nextWarning;

			public static System.Exception Finalizer(System.Exception __exception)
			{
				if (__exception == null) return null;
				ReorderableBuilding.toBeRemoved?.Clear();
				if (Time.realtimeSinceStartup >= nextWarning)
				{
					nextWarning = Time.realtimeSinceStartup + 30f;
					DebugTools.DebugConsole.LogWarning($"[Rockets] Cleared broken removal queue: {__exception}");
				}
				return null;
			}
		}

		[HarmonyPatch(typeof(Game), nameof(Game.OnPrefabInit))]
		internal static class ResetRemovalQueue
		{
			public static void Prefix() => RocketAssemblySync.ResetRemovals();
		}

		[HarmonyPatch(typeof(ReorderableBuilding), "OnCancel")]
		internal static class RedirectCancel
		{
			public static bool Prefix() => !RocketAssemblySync.ClientMustRedirect;
		}

		[HarmonyPatch(typeof(ReorderableBuilding), nameof(ReorderableBuilding.OnCleanUp))]
		internal static class TrackCleanup
		{
			public static void Prefix() => RocketAssemblySync.InCleanUp++;
			public static void Finalizer() => RocketAssemblySync.InCleanUp--;
		}

		[HarmonyPatch(typeof(ReorderableBuilding), nameof(ReorderableBuilding.RemoveModule))]
		internal static class ReorderableBuilding_RemoveModule_Patch
		{
			public static bool Prefix(ReorderableBuilding __instance, out RocketOpState __state)
			{
				__state = default;
				if (__instance == null) return false;
				if (RocketAssemblySync.InCleanUp > 0 && RocketSyncSwitch.On &&
					(SharedUniverse.WorldImmigrationState.IsClientRoleNow() || RocketAssemblySync.OwnsDestruction(__instance.gameObject)))
					return false;
				__state = RocketOpState.Capture(RocketOpKind.Remove, __instance.gameObject);
				if (!RocketAssemblySync.ClientMustRedirect)
				{
					if (MultiplayerSession.IsHostInSession && __instance.GetComponent<ClustercraftExteriorDoor>() != null)
						ONI_Together.ServerMode.UniverseLedgerService.PrepareCabinDestroyedBarrier(__instance.gameObject);
					RocketAssemblySync.OwnDestruction(__instance.gameObject);
					return true;
				}
				RocketAssemblySync.Request(RocketOpKind.Remove, __instance.gameObject, null, null);
				return false;
			}

			public static void Postfix(RocketOpState __state)
			{
				if (ReferenceEquals(__state.Target, null)) return;
				RocketAssemblySync.OnHostApplied(RocketOpKind.Remove, __state.TargetNetId, __state.TargetCell, __state.Target, null, null, null, __state.Instant);
			}
		}

		[HarmonyPatch(typeof(ReorderableBuilding), nameof(ReorderableBuilding.SwapWithAbove))]
		internal static class ReorderableBuilding_SwapWithAbove_Patch
		{
			public static bool Prefix(ReorderableBuilding __instance, out RocketOpState __state)
			{
				if (__instance == null) { __state = default; return false; }
				__state = RocketOpState.Capture(RocketOpKind.SwapUp, __instance.gameObject);
				if (!RocketAssemblySync.ClientMustRedirect)
					return true;
				RocketAssemblySync.Request(RocketOpKind.SwapUp, __instance.gameObject, null, null);
				return false;
			}

			public static void Postfix(ReorderableBuilding __instance, RocketOpState __state)
			{
				if (__instance == null) return;
				RocketAssemblySync.OnHostApplied(RocketOpKind.SwapUp, __state.TargetNetId, __state.TargetCell, __instance.gameObject, null, null, null, __state.Instant);
			}
		}

		[HarmonyPatch(typeof(ReorderableBuilding), nameof(ReorderableBuilding.SwapWithBelow))]
		internal static class ReorderableBuilding_SwapWithBelow_Patch
		{
			public static bool Prefix(ReorderableBuilding __instance, out RocketOpState __state)
			{
				if (__instance == null) { __state = default; return false; }
				__state = RocketOpState.Capture(RocketOpKind.SwapDown, __instance.gameObject);
				if (!RocketAssemblySync.ClientMustRedirect)
					return true;
				RocketAssemblySync.Request(RocketOpKind.SwapDown, __instance.gameObject, null, null);
				return false;
			}

			public static void Postfix(ReorderableBuilding __instance, RocketOpState __state)
			{
				if (__instance == null) return;
				RocketAssemblySync.OnHostApplied(RocketOpKind.SwapDown, __state.TargetNetId, __state.TargetCell, __instance.gameObject, null, null, null, __state.Instant);
			}
		}

		/// <summary>The module calls place with the active-world rule; lifted for served requests and replays only.</summary>
		[HarmonyPatch(typeof(BuildingDef), nameof(BuildingDef.TryPlace), new[] { typeof(GameObject), typeof(Vector3), typeof(Orientation), typeof(IList<Tag>), typeof(string), typeof(bool), typeof(int) })]
		internal static class BuildingDef_TryPlace_Patch
		{
			public static void Prefix(ref bool restrictToActiveWorld)
			{
				if (RocketAssemblySync.AnyWorldPlacement)
					restrictToActiveWorld = false;
			}
		}

		/// <summary>Deconstruction refunds are the host's while a client replays a Convert.</summary>
		[HarmonyPatch(typeof(Deconstructable), nameof(Deconstructable.SpawnItemsFromConstruction), new[] { typeof(float), typeof(byte), typeof(int), typeof(WorkerBase) })]
		internal static class Deconstructable_SpawnItemsFromConstruction_Patch
		{
			public static bool Prefix(ref List<GameObject> __result)
			{
				if (RocketAssemblySync.NoRefunds == 0 || !MultiplayerSession.IsClient)
					return true;
				__result = new List<GameObject>();
				RocketInteriorSync.SkippedSpawns++;
				return false;
			}
		}

		[HarmonyPatch(typeof(CraftModuleInterface), nameof(CraftModuleInterface.AddModule))]
		internal static class CraftModuleInterface_AddModule_Patch
		{
			public static void Postfix(CraftModuleInterface __instance, [HarmonyArgument(0)] RocketModuleCluster newModule)
			{
				if (__instance == null)
					return;
				// RocketCommandConditions / RobotCommandConditions capture CraftInterface by value in OnSpawn;
				// if a module spawned before attachment, heal any null captured CraftInterface once linked.
				if (newModule != null)
				{
					var cc = newModule.GetComponent<CommandConditions>();
					if (cc != null && cc.onLaunchPad != null && cc.onLaunchPad.craftInterface == null)
						cc.onLaunchPad.craftInterface = __instance;
					if (cc is RobotCommandConditions rcc && rcc.robotPilotReady != null && rcc.robotPilotReady.craftInterface == null)
						rcc.robotPilotReady.craftInterface = __instance;
				}
				RocketCraftStateSync.MarkDirty(__instance.GetComponent<Clustercraft>());
			}
		}

		[HarmonyPatch(typeof(CraftModuleInterface), nameof(CraftModuleInterface.RemoveModule))]
		internal static class CraftModuleInterface_RemoveModule_Patch
		{
			public static void Postfix(CraftModuleInterface __instance)
			{
				if (__instance != null) RocketCraftStateSync.MarkDirty(__instance.GetComponent<Clustercraft>());
			}
		}

		// --- interior worlds ---

		[HarmonyPatch(typeof(TemplateLoader), nameof(TemplateLoader.PlaceOtherEntities))]
		internal static class TemplateLoader_PlaceOtherEntities_Patch
		{
			public static bool Prefix(TemplateClasses.Prefab prefab, int root_cell, ref GameObject __result)
			{
				if (prefab == null || prefab.id != ClustercraftInteriorDoorConfig.ID)
					return true;
				int cell = Grid.OffsetCell(root_cell, prefab.location_x, prefab.location_y);
				if (!RocketInteriorSync.TryReuseExistingHostDoor(cell, out var existing))
					return true;
				__result = existing;
				return false;
			}
		}

		[HarmonyPatch(typeof(ClustercraftExteriorDoor), "PairWithInteriorDoor")]
		internal static class PairWhenReady
		{
			public static bool Prefix(ClustercraftExteriorDoor __instance)
			{
				if (__instance == null) return false;
				int target = __instance.targetWorldId;
				bool client = SharedUniverse.WorldImmigrationState.IsClientRoleNow();
				if (InteriorPairRules.MayPairNow(client, target,
					client && target >= 0 && RocketInteriorSync.FindInteriorDoor(target) != null)) return true;
				// The template callback usually pairs these. A save-load spawn may have no callback.
				__instance.StartCoroutine(PairAfterSpawn(__instance, target));
				return false;
			}

			private static System.Collections.IEnumerator PairAfterSpawn(ClustercraftExteriorDoor door, int target)
			{
				float deadline = Time.realtimeSinceStartup + 5f;
				while (Time.realtimeSinceStartup < deadline)
				{
					yield return null;
					if (door == null || door.targetWorldId != target || door.HasTargetWorld()) yield break;
					if (RocketInteriorSync.FindInteriorDoor(target) == null) continue;
					door.PairWithInteriorDoor();
					yield break;
				}
			}
		}

		[HarmonyPatch(typeof(ClustercraftExteriorDoor), nameof(ClustercraftExteriorDoor.OnSpawn))]
		internal static class ClustercraftExteriorDoor_OnSpawn_Patch
		{
			public static void Prefix(ClustercraftExteriorDoor __instance) => RocketInteriorSync.CurrentDoor = __instance;

			/// <summary>On a client a habitat whose module has no craft (built without its site) used to throw here.</summary>
			public static System.Exception Finalizer(ClustercraftExteriorDoor __instance, System.Exception __exception)
			{
				RocketInteriorSync.CurrentDoor = null;
				if (__exception == null || !MultiplayerSession.IsClient)
					return __exception;
				RocketInteriorSync.DoorSpawnFailed(__instance, __exception);
				return null;
			}
		}

		[HarmonyPatch(typeof(ClusterManager), nameof(ClusterManager.CreateRocketInteriorWorld))]
		internal static class ClusterManager_CreateRocketInteriorWorld_Patch
		{
			public static bool Prefix(GameObject craft_go, string interiorTemplateName, System.Action callback, ref WorldContainer __result)
			{
				if (RocketInteriorSync.MayCreate(craft_go, interiorTemplateName, callback))
					return true;
				__result = null;
				return false;
			}

			public static void Postfix(GameObject craft_go, string interiorTemplateName, WorldContainer __result) =>
				RocketInteriorSync.AfterCreate(craft_go, interiorTemplateName, __result);

			/// <summary>A throw skips the postfix: the forced id and area must not leak into the next world the game makes.</summary>
			public static System.Exception Finalizer(System.Exception __exception)
			{
				if (__exception != null)
					RocketInteriorSync.AbortForcedInPlace();
				return __exception;
			}
		}

		[HarmonyPatch(typeof(ClusterManager), nameof(ClusterManager.GetNextWorldId))]
		internal static class ClusterManager_GetNextWorldId_Patch
		{
			public static bool Prefix(ref int __result)
			{
				if (!RocketInteriorSync.Forced.HasValue)
					return true;
				__result = RocketInteriorSync.Forced.Value.WorldId;
				return false;
			}
		}

		/// <summary>The game's free-space pick for a new interior; a client creating the host's world gets the host's area.</summary>
		[HarmonyPatch(typeof(BestFit), nameof(BestFit.GetGridOffset))]
		internal static class BestFit_GetGridOffset_Patch
		{
			public static bool Prefix(Vector2I newWorldSize, ref Vector2I newWorldOffset, ref Vector2I __result)
			{
				if (!RocketInteriorSync.Forced.HasValue)
					return true;
				var spec = RocketInteriorSync.Forced.Value;
				newWorldOffset = new Vector2I(spec.OffsetX, spec.OffsetY);
				// Same answer shape as the game's: the grid size the new world needs (the check above rejects a taller grid).
				__result = new Vector2I(Grid.WidthInCells, System.Math.Max(newWorldSize.y + spec.OffsetY, Grid.HeightInCells));
				if (newWorldSize.x != spec.Width || newWorldSize.y != spec.Height)
					RocketInteriorSync.Mismatched++;
				return false;
			}
		}

		[HarmonyPatch(typeof(ClusterManager), nameof(ClusterManager.DestoryRocketInteriorWorld))]
		internal static class ClusterManager_DestoryRocketInteriorWorld_Patch
		{
			/// <summary>
			/// Host: announce. Client: a habitat whose interior never came (removed before the announcement, or a door the
			/// guard above caught) has nothing to destroy; the game's LogError for that is a crash dialog, so skip it.
			/// </summary>
			public static bool Prefix(int world_id, ClustercraftExteriorDoor door)
			{
				RocketInteriorSync.OnHostDestroying(world_id, door);
				if (!MultiplayerSession.IsClient || ClusterManager.Instance == null)
					return true;
				var world = ClusterManager.Instance.GetWorld(world_id);
				return world != null && world.IsModuleInterior;
			}
		}

		// --- interior teardown on clients: the host's results arrive as entities ---

		[HarmonyPatch(typeof(WorldContainer), nameof(WorldContainer.SpacePodAllDupes))]
		internal static class WorldContainer_SpacePodAllDupes_Patch
		{
			public static bool Prefix(WorldContainer __instance, AxialI sourceLocation, SimHashes podElement, out EscapePodHostCapture.State __state)
			{
				__state = default;
				if (!SkipOnClient())
					return false;
				__state = EscapePodHostCapture.Begin(__instance, sourceLocation, podElement);
				return true;
			}

			public static void Postfix(EscapePodHostCapture.State __state)
			{
				EscapePodHostCapture.End(__state);
			}
		}

		[HarmonyPatch(typeof(WorldContainer), nameof(WorldContainer.TransferResourcesToParentWorld))]
		internal static class WorldContainer_TransferResourcesToParentWorld_Patch
		{
			public static bool Prefix() => SkipOnClient();
		}

		[HarmonyPatch(typeof(WorldContainer), nameof(WorldContainer.TransferResourcesToDebris))]
		internal static class WorldContainer_TransferResourcesToDebris_Patch
		{
			public static bool Prefix(WorldContainer __instance)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				if (__instance != null && GameScenePartitioner.Instance != null)
				{
					var entries = ListPool<ScenePartitionerEntry, WorldContainer>.Allocate();
					GameScenePartitioner.Instance.GatherEntries(
						(int)__instance.minimumBounds.x,
						(int)__instance.minimumBounds.y,
						__instance.Width,
						__instance.Height,
						GameScenePartitioner.Instance.pickupablesLayer,
						entries);
					for (int i = 0; i < entries.Count; i++)
					{
						if (entries[i].obj is Pickupable item && item != null && item.gameObject != null)
						{
							// Living duplicants stay intact for EscapePodBatchPacket to serialize into escape pods;
							// on the host SpacePodAllDupes already moved them out before TransferResourcesToDebris ran.
							if ((item.HasTag(GameTags.BaseMinion) || item.GetComponent<MinionIdentity>() != null)
								&& !item.HasTag(GameTags.Dead))
							{
								continue;
							}
							ONI_Together.Misc.Utils.DestroyReplicatedItem(item.gameObject);
						}
					}
					entries.Recycle();
				}
				return SkipOnClient();
			}
		}

		/// <summary>Interior buildings go without the refund spawn on clients (the host's refunds reach them as items).</summary>
		[HarmonyPatch(typeof(WorldContainer), nameof(WorldContainer.TransferBuildingMaterials))]
		internal static class WorldContainer_TransferBuildingMaterials_Patch
		{
			public static bool Prefix(WorldContainer __instance, ref HashSet<int> noRefundTiles)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				noRefundTiles = new HashSet<int>();
				RocketInteriorSync.DeleteBuildingsWithoutRefund(__instance);
				return false;
			}
		}

		// --- client crash guards: a habitat whose interior is not here (yet) is "not boarded", not an exception ---
		// Rocket conditions are evaluated every second on every machine (RocketProcessConditionDisplayTarget.Sim1000ms,
		// CraftModuleInterface.Sim4000ms) and any exception or logged error opens ONI's crash dialog. Without a paired
		// interior door ClustercraftExteriorDoor.TargetCell() throws; without an interior the control-station condition does.

		[HarmonyPatch(typeof(PassengerRocketModule), nameof(PassengerRocketModule.CheckPilotBoarded))]
		internal static class PassengerRocketModule_CheckPilotBoarded_Patch
		{
			public static bool Prefix(PassengerRocketModule __instance, ref bool __result) => NotBoardedWithoutInterior(__instance, ref __result);
		}

		[HarmonyPatch(typeof(PassengerRocketModule), nameof(PassengerRocketModule.CheckPassengersBoarded))]
		internal static class PassengerRocketModule_CheckPassengersBoarded_Patch
		{
			public static bool Prefix(PassengerRocketModule __instance, ref bool __result) => NotBoardedWithoutInterior(__instance, ref __result);
		}

		[HarmonyPatch(typeof(PassengerRocketModule), nameof(PassengerRocketModule.CheckExtraPassengers))]
		internal static class PassengerRocketModule_CheckExtraPassengers_Patch
		{
			public static bool Prefix(PassengerRocketModule __instance, ref bool __result) => NotBoardedWithoutInterior(__instance, ref __result);
		}

		[HarmonyPatch(typeof(PassengerRocketModule), nameof(PassengerRocketModule.GetCrewBoardedFraction))]
		internal static class PassengerRocketModule_GetCrewBoardedFraction_Patch
		{
			// The game's own global Tuple<T, U> (Assembly-CSharp-firstpass), not System.Tuple: with System.Tuple Harmony
			// refuses the prefix ("Cannot assign method return type") and PatchAll aborts the whole mod load.
			public static bool Prefix(PassengerRocketModule __instance, ref global::Tuple<int, int> __result)
			{
				if (!InteriorMissingOnClient(__instance))
					return true;
				__result = new global::Tuple<int, int>(0, 0);
				return false;
			}
		}

		/// <summary>Crew move orders and door permissions are the host's (duplicant AI); on clients they only threw.</summary>
		[HarmonyPatch(typeof(PassengerRocketModule), nameof(PassengerRocketModule.RefreshOrders))]
		internal static class PassengerRocketModule_RefreshOrders_Patch
		{
			public static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(ConditionHasControlStation), nameof(ConditionHasControlStation.EvaluateCondition))]
		internal static class ConditionHasControlStation_EvaluateCondition_Patch
		{
			public static bool Prefix(ConditionHasControlStation __instance, ref ProcessCondition.Status __result)
			{
				var craft = __instance != null && __instance.module != null ? __instance.module.CraftInterface : null;
				if (craft == null)
				{
					__result = ProcessCondition.Status.Failure;
					return false;
				}
				if (!MultiplayerSession.IsClient)
					return true;
				if (craft.GetComponent<WorldContainer>() != null)
					return true;
				__result = ProcessCondition.Status.Failure;
				return false;
			}
		}

		// --- orphan module CraftInterface == null crash guards (host & client) ---
		// If a RocketModuleCluster is ever detached from a Clustercraft (e.g. build/sync race), its CraftInterface
		// stays null and periodic 1s condition evaluation or cleanup would otherwise throw an unhandled NRE crash dialog.

		[HarmonyPatch(typeof(RocketProcessConditionDisplayTarget), nameof(RocketProcessConditionDisplayTarget.GetConditionSet))]
		internal static class RocketProcessConditionDisplayTarget_GetConditionSet_Patch
		{
			public static bool Prefix(RocketProcessConditionDisplayTarget __instance, ref List<ProcessCondition> __result)
			{
				if (__instance == null)
				{
					__result = new List<ProcessCondition>();
					return false;
				}
				if (__instance.craftModuleInterface != null)
					return true;
				var module = __instance.GetComponent<RocketModuleCluster>();
				if (module != null && module.CraftInterface != null)
					return true;
				__result = new List<ProcessCondition>();
				return false;
			}
		}

		[HarmonyPatch(typeof(RocketProcessConditionDisplayTarget), nameof(RocketProcessConditionDisplayTarget.PopulateConditionSet))]
		internal static class RocketProcessConditionDisplayTarget_PopulateConditionSet_Patch
		{
			public static bool Prefix(RocketProcessConditionDisplayTarget __instance, ref int __result)
			{
				if (__instance == null)
				{
					__result = 0;
					return false;
				}
				if (__instance.craftModuleInterface != null)
					return true;
				var module = __instance.GetComponent<RocketModuleCluster>();
				if (module != null && module.CraftInterface != null)
					return true;
				__result = 0;
				return false;
			}
		}

		[HarmonyPatch(typeof(ConditionOnLaunchPad), nameof(ConditionOnLaunchPad.EvaluateCondition))]
		internal static class ConditionOnLaunchPad_EvaluateCondition_Patch
		{
			public static bool Prefix(ConditionOnLaunchPad __instance, ref ProcessCondition.Status __result)
			{
				if (__instance != null && __instance.craftInterface != null)
					return true;
				__result = ProcessCondition.Status.Failure;
				return false;
			}
		}

		[HarmonyPatch(typeof(ConditionDestinationReachable), nameof(ConditionDestinationReachable.EvaluateCondition))]
		internal static class ConditionDestinationReachable_EvaluateCondition_Patch
		{
			public static bool Prefix(ConditionDestinationReachable __instance, ref ProcessCondition.Status __result)
			{
				if (__instance == null || __instance.module == null)
				{
					__result = ProcessCondition.Status.Failure;
					return false;
				}
				if (__instance.craftRegisterType != LaunchableRocketRegisterType.Clustercraft)
					return true;
				var rmc = __instance.module.GetComponent<RocketModuleCluster>();
				var craft = rmc != null ? rmc.CraftInterface : null;
				if (craft != null && craft.GetComponent<RocketClusterDestinationSelector>() != null)
					return true;
				__result = ProcessCondition.Status.Failure;
				return false;
			}
		}

		[HarmonyPatch(typeof(ConditionPilotOnBoard), nameof(ConditionPilotOnBoard.EvaluateCondition))]
		internal static class ConditionPilotOnBoard_EvaluateCondition_Patch
		{
			public static bool Prefix(ConditionPilotOnBoard __instance, ref ProcessCondition.Status __result)
			{
				if (__instance != null && __instance.module != null && __instance.rocketModule != null && __instance.rocketModule.CraftInterface != null)
					return true;
				__result = ProcessCondition.Status.Failure;
				return false;
			}
		}

		[HarmonyPatch(typeof(ConditionPilotOnBoard), nameof(ConditionPilotOnBoard.GetStatusMessage))]
		internal static class ConditionPilotOnBoard_GetStatusMessage_Patch
		{
			public static bool Prefix(ConditionPilotOnBoard __instance, ProcessCondition.Status status, ref string __result)
			{
				if (status != ProcessCondition.Status.Warning)
					return true;
				if (__instance != null && __instance.rocketModule != null && __instance.rocketModule.CraftInterface != null)
					return true;
				__result = global::STRINGS.UI.STARMAP.LAUNCHCHECKLIST.PILOT_BOARDED.FAILURE;
				return false;
			}
		}

		[HarmonyPatch(typeof(ConditionPilotOnBoard), nameof(ConditionPilotOnBoard.GetStatusTooltip))]
		internal static class ConditionPilotOnBoard_GetStatusTooltip_Patch
		{
			public static bool Prefix(ConditionPilotOnBoard __instance, ProcessCondition.Status status, ref string __result)
			{
				if (status != ProcessCondition.Status.Warning)
					return true;
				if (__instance != null && __instance.rocketModule != null && __instance.rocketModule.CraftInterface != null)
					return true;
				__result = global::STRINGS.UI.STARMAP.LAUNCHCHECKLIST.PILOT_BOARDED.TOOLTIP.FAILURE;
				return false;
			}
		}

		[HarmonyPatch(typeof(ConditionRocketHeight), nameof(ConditionRocketHeight.EvaluateCondition))]
		internal static class ConditionRocketHeight_EvaluateCondition_Patch
		{
			public static bool Prefix(ConditionRocketHeight __instance, ref ProcessCondition.Status __result)
			{
				var rmc = __instance != null && __instance.engine != null ? __instance.engine.GetComponent<RocketModuleCluster>() : null;
				if (rmc != null && rmc.CraftInterface != null)
					return true;
				__result = ProcessCondition.Status.Failure;
				return false;
			}
		}

		[HarmonyPatch(typeof(ConditionRobotPilotReady), nameof(ConditionRobotPilotReady.EvaluateCondition))]
		internal static class ConditionRobotPilotReady_EvaluateCondition_Patch
		{
			public static bool Prefix(ConditionRobotPilotReady __instance, ref ProcessCondition.Status __result)
			{
				if (__instance == null || __instance.module == null)
				{
					__result = ProcessCondition.Status.Failure;
					return false;
				}
				if (__instance.craftRegisterType != LaunchableRocketRegisterType.Clustercraft)
					return true;
				var rmc = __instance.module.GetComponent<RocketModuleCluster>();
				var craft = rmc != null ? rmc.CraftInterface : null;
				if (craft == null)
				{
					__result = ProcessCondition.Status.Failure;
					return false;
				}
				if (__instance.craftInterface == null)
					__instance.craftInterface = craft;
				if (craft.GetComponent<RocketClusterDestinationSelector>() == null)
				{
					__result = ProcessCondition.Status.Failure;
					return false;
				}
				return true;
			}
		}

		[HarmonyPatch(typeof(ConditionRobotPilotReady), nameof(ConditionRobotPilotReady.GetStatusTooltip))]
		internal static class ConditionRobotPilotReady_GetStatusTooltip_Patch
		{
			public static bool Prefix(ConditionRobotPilotReady __instance, ref string __result)
			{
				if (__instance == null || __instance.craftRegisterType != LaunchableRocketRegisterType.Clustercraft)
					return true;
				var rmc = __instance.module != null ? __instance.module.GetComponent<RocketModuleCluster>() : null;
				var craft = rmc != null ? rmc.CraftInterface : null;
				if (craft == null)
				{
					__result = global::STRINGS.UI.STARMAP.LAUNCHCHECKLIST.ROBOT_PILOT_DATA_REQUIREMENTS.TOOLTIP.FAILURE_NO_DESTINATION;
					return false;
				}
				if (__instance.craftInterface == null)
					__instance.craftInterface = craft;
				return true;
			}
		}

		[HarmonyPatch(typeof(RocketModuleCluster), nameof(RocketModuleCluster.OnCleanUp))]
		internal static class RocketModuleCluster_OnCleanUp_Patch
		{
			// Let base.OnCleanUp() run cleanly first; only swallow the NullReferenceException from CraftInterface.RemoveModule(this)
			// when tearing down an orphaned module whose CraftInterface is null.
			public static System.Exception Finalizer(RocketModuleCluster __instance, System.Exception __exception)
			{
				if (__exception is System.NullReferenceException && (__instance == null || __instance.CraftInterface == null))
					return null;
				return __exception;
			}
		}

		private static bool InteriorMissingOnClient(PassengerRocketModule module)
		{
			if (!MultiplayerSession.IsClient || module == null)
				return false;
			var door = module.GetComponent<ClustercraftExteriorDoor>();
			return door == null || !door.HasTargetWorld();
		}

		private static bool NotBoardedWithoutInterior(PassengerRocketModule module, ref bool result)
		{
			if (!InteriorMissingOnClient(module))
				return true;
			result = false;
			return false;
		}

		private static bool SkipOnClient()
		{
			if (!MultiplayerSession.IsClient)
				return true;
			RocketInteriorSync.SkippedSpawns++;
			return false;
		}
	}
}

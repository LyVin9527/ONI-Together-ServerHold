using HarmonyLib;
using ONI_Together.Networking;
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Protocol 27 P0 client-simulation guards: suppresses remaining client-side world/sim/storage/entity
	/// mutators across Duplicant/suit/bot respiration, buildings, storage drains/drops, world physics/landers,
	/// and critter/plant/food live mutators so the host remains 100% authoritative.
	/// Every Harmony target here is verified non-abstract (RVA != 0) against ONI U60 Assembly-CSharp.dll.
	/// </summary>
	internal static class ClientSimWorldGuards2
	{
		private static bool IsClientInSession() => MultiplayerSession.IsClientOrLoadingMultiplayer;

		// =====================================================================
		// A. Duplicant / Suit / Bot Respiration & Exhaust
		// =====================================================================

		[HarmonyPatch(typeof(GasBreatherFromWorldProvider), nameof(GasBreatherFromWorldProvider.ConsumeGas), new[] { typeof(OxygenBreather), typeof(float) })]
		internal static class GasBreatherFromWorldProvider_ConsumeGas_ClientPatch
		{
			private static bool Prefix(GasBreatherFromWorldProvider __instance, ref bool __result)
			{
				if (!IsClientInSession())
					return true;

				// Keep read-only breathability check alive so OxygenBreather.Sim200ms updates
				// dupe breath/suffocation status & anims without calling SimMessages.ConsumeMass.
				if (__instance == null || (__instance.nav != null && __instance.nav.CurrentNavType == NavType.Tube))
				{
					__result = false;
					return false;
				}

				__result = __instance.GetBestBreathableCellAtCurrentLocation().IsBreathable;
				return false;
			}
		}

		[HarmonyPatch(typeof(CO2Manager), nameof(CO2Manager.Sim33ms), new[] { typeof(float) })]
		internal static class CO2Manager_Sim33ms_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(CO2Manager), nameof(CO2Manager.SpawnCO2), new[] { typeof(Vector3), typeof(float), typeof(float), typeof(bool) })]
		internal static class CO2Manager_SpawnCO2_4_ClientPatch
		{
			private static bool Prefix(ref CO2 __result)
			{
				if (!IsClientInSession()) return true;
				__result = null;
				return false;
			}
		}

		[HarmonyPatch(typeof(CO2Manager), nameof(CO2Manager.SpawnCO2), new[] { typeof(Vector3), typeof(float), typeof(float), typeof(bool), typeof(float) })]
		internal static class CO2Manager_SpawnCO2_5_ClientPatch
		{
			private static bool Prefix(ref CO2 __result)
			{
				if (!IsClientInSession()) return true;
				__result = null;
				return false;
			}
		}

		[HarmonyPatch(typeof(CO2Manager), nameof(CO2Manager.SpawnExhaust), new[] { typeof(Vector3), typeof(Vector3), typeof(int), typeof(float), typeof(float) })]
		internal static class CO2Manager_SpawnExhaust_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(BubbleManager), nameof(BubbleManager.Sim33ms), new[] { typeof(float) })]
		internal static class BubbleManager_Sim33ms_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(BubbleManager), nameof(BubbleManager.SpawnBubble), new[] { typeof(SimHashes), typeof(Vector2), typeof(float), typeof(float), typeof(BubbleManager.Disease), typeof(Vector2?) })]
		internal static class BubbleManager_SpawnBubble_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(JetSuitMonitor), nameof(JetSuitMonitor.Emit), new[] { typeof(JetSuitMonitor.Instance), typeof(float) })]
		internal static class JetSuitMonitor_Emit_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(RobotExhaustPipe), nameof(RobotExhaustPipe.Sim4000ms), new[] { typeof(float) })]
		internal static class RobotExhaustPipe_Sim4000ms_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// =====================================================================
		// B. Building Sim Mutators
		// =====================================================================

		[HarmonyPatch(typeof(DirectVolumeHeater), "AddHeatToVolume", new[] { typeof(float) })]
		internal static class DirectVolumeHeater_AddHeatToVolume_ClientPatch
		{
			private static bool Prefix(ref float __result)
			{
				if (!IsClientInSession()) return true;
				__result = 0f;
				return false;
			}
		}

		[HarmonyPatch(typeof(LiquidHeaterBubbleEmitter), nameof(LiquidHeaterBubbleEmitter.Sim1000ms), new[] { typeof(float) })]
		internal static class LiquidHeaterBubbleEmitter_Sim1000ms_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(LiquidHeaterBubbleEmitter), "TryEmitOreByproduct")]
		internal static class LiquidHeaterBubbleEmitter_TryEmitOreByproduct_ClientPatch
		{
			// Returning false leaves the private EmitResult return value at default(EmitResult) == None.
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(EntityConduitConsumer), "Consume", new[] { typeof(float), typeof(ConduitFlow) })]
		internal static class EntityConduitConsumer_Consume_ClientPatch
		{
			private static bool Prefix(EntityConduitConsumer __instance, ConduitFlow conduit_mgr)
			{
				if (!IsClientInSession()) return true;
				if (__instance != null && conduit_mgr != null)
				{
					bool connected = __instance.IsConnected;
					__instance.IsSatisfied = connected && Grid.IsValidCell(__instance.utilityCell) && conduit_mgr.GetContents(__instance.utilityCell).mass > 0f;
					__instance.consumedLastTick = false;
				}
				return false;
			}
		}

		[HarmonyPatch(typeof(BreathingGeyser.Instance), nameof(BreathingGeyser.Instance.ExhaleUpdate), new[] { typeof(float) })]
		internal static class BreathingGeyser_ExhaleUpdate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(OilWellCap), nameof(OilWellCap.ReleaseGasPressure), new[] { typeof(float) })]
		internal static class OilWellCap_ReleaseGasPressure_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(OilWellCap), nameof(OilWellCap.AddGasPressure), new[] { typeof(float) })]
		internal static class OilWellCap_AddGasPressure_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(OilWellCap), "OnSpawn")]
		internal static class OilWellCap_OnSpawn_ClientMeterSyncPatch
		{
			private static void Postfix(OilWellCap __instance)
			{
				if (!IsClientInSession() || __instance == null)
					return;
				// AddGasPressure / ReleaseGasPressure are blocked on clients; subscribe to synced Storage
				// changes so pressureMeter and overpressure state self-heal immediately from host methane mass.
				__instance.Subscribe((int)GameHashes.OnStorageChange, _ =>
				{
					if (__instance != null && !__instance.IsNullOrDestroyed())
						__instance.UpdatePressurePercent();
				});
			}
		}

		[HarmonyPatch(typeof(LiquidCooledFan), "EmitContents")]
		internal static class LiquidCooledFan_EmitContents_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(LiquidCooledFan), "CoolContents", new[] { typeof(float) })]
		internal static class LiquidCooledFan_CoolContents_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(IceCooledFan), "DoCooling", new[] { typeof(float) })]
		internal static class IceCooledFan_DoCooling_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(VerticalWindTunnel), nameof(VerticalWindTunnel.SetGasWalls), new[] { typeof(bool) })]
		internal static class VerticalWindTunnel_SetGasWalls_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(VerticalWindTunnel), "OnElementConsumed", new[] { typeof(bool), typeof(Sim.ConsumedMassInfo) })]
		internal static class VerticalWindTunnel_OnElementConsumed_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(StructureTemperatureComponents), nameof(StructureTemperatureComponents.ExhaustHeat), new[] { typeof(Extents), typeof(float), typeof(float), typeof(float) })]
		internal static class StructureTemperatureComponents_ExhaustHeat_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(StructureTemperatureComponents), nameof(StructureTemperatureComponents.DoMelt), new[] { typeof(PrimaryElement) })]
		internal static class StructureTemperatureComponents_DoMelt_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SimTemperatureTransfer), nameof(SimTemperatureTransfer.DoOreMeltTransition), new[] { typeof(int) })]
		internal static class SimTemperatureTransfer_DoOreMeltTransition_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// Cleanly resolve Reactor.States meltdown comet/sim emission & venting Dumpable.Dump closures.
		[HarmonyPatch]
		internal static class Reactor_States_MeltdownAndDump_ClientPatch
		{
			private static IEnumerable<MethodBase> TargetMethods()
			{
				var nested = typeof(Reactor.States).GetNestedType("<>c", BindingFlags.NonPublic);
				if (nested == null) yield break;

				var dumpMethod = AccessTools.Method(nested, "<InitializeStates>b__14_8", new[] { typeof(Reactor.StatesInstance) });
				if (dumpMethod != null) yield return dumpMethod;

				var meltdownMethod = AccessTools.Method(nested, "<InitializeStates>b__14_13", new[] { typeof(Reactor.StatesInstance), typeof(float) });
				if (meltdownMethod != null) yield return meltdownMethod;
			}

			private static bool Prefix() => !IsClientInSession();
		}

		// =====================================================================
		// C. Building Storage Drains / Drops / Rocket Ports
		// =====================================================================

		[HarmonyPatch(typeof(RocketConduitStorageAccess), nameof(RocketConduitStorageAccess.Sim200ms), new[] { typeof(float) })]
		internal static class RocketConduitStorageAccess_Sim200ms_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(RailGun), "LaunchProjectile")]
		internal static class RailGun_LaunchProjectile_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(RailGunPayloadOpener), nameof(RailGunPayloadOpener.EmptyPayload))]
		internal static class RailGunPayloadOpener_EmptyPayload_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Chlorinator.StatesInstance), nameof(Chlorinator.StatesInstance.TryEmit), new Type[0])]
		internal static class Chlorinator_TryEmit0_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Chlorinator.StatesInstance), "TryEmit", new[] { typeof(int), typeof(Tag), typeof(float) })]
		internal static class Chlorinator_TryEmit3_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(MercuryLight.Instance), nameof(MercuryLight.Instance.ConsumeFuelUpdate), new[] { typeof(float) })]
		internal static class MercuryLight_ConsumeFuelUpdate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(IceMachine), "MakeIce", new[] { typeof(IceMachine.StatesInstance), typeof(float) })]
		internal static class IceMachine_MakeIce_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(AlgaeDistillery.StatesInstance), nameof(AlgaeDistillery.StatesInstance.TryEmit))]
		internal static class AlgaeDistillery_TryEmit_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(OxyliteRefinery.StatesInstance), nameof(OxyliteRefinery.StatesInstance.TryEmit))]
		internal static class OxyliteRefinery_TryEmit_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(UraniumCentrifuge), "DropEnrichedProducts", new[] { typeof(object) })]
		internal static class UraniumCentrifuge_DropEnrichedProducts_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(ObjectDispenser), nameof(ObjectDispenser.DropHeldItems))]
		internal static class ObjectDispenser_DropHeldItems_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(AutoStorageDropper.Instance), nameof(AutoStorageDropper.Instance.Drop))]
		internal static class AutoStorageDropper_Drop_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(HandSanitizer.SMInstance), nameof(HandSanitizer.SMInstance.DumpOutput))]
		internal static class HandSanitizer_DumpOutput_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(OreScrubber.SMInstance), nameof(OreScrubber.SMInstance.DumpOutput))]
		internal static class OreScrubber_DumpOutput_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(MilkSeparator.Instance), nameof(MilkSeparator.Instance.DropMilkFat))]
		internal static class MilkSeparator_DropMilkFat_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(MilkSeparator.Instance), nameof(MilkSeparator.Instance.SpawnCaviar), new[] { typeof(float) })]
		internal static class MilkSeparator_SpawnCaviar_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(HeatCompressor), nameof(HeatCompressor.EjectHeatCube))]
		internal static class HeatCompressor_EjectHeatCube_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(HotTub.StatesInstance), nameof(HotTub.StatesInstance.ConsumeBleachstone), new[] { typeof(float) })]
		internal static class HotTub_ConsumeBleachstone_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(JetSuitLocker), "FuelSuit", new[] { typeof(float) })]
		internal static class JetSuitLocker_FuelSuit_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(OxygenMask), nameof(OxygenMask.Sim200ms), new[] { typeof(float) })]
		internal static class OxygenMask_Sim200ms_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Durability), nameof(Durability.ConvertToWornObject))]
		internal static class Durability_ConvertToWornObject_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// Only suppress the state machine's toggle callbacks. The host snapshot and OnStop call the
		// Instance methods directly, even when the client is still playing the pre-animation.
		[HarmonyPatch(typeof(UnderwaterVentDrill), "CreateProgressBar", new[] { typeof(UnderwaterVentDrill.Instance) })]
		internal static class UnderwaterVentDrill_CreateBar_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(UnderwaterVentDrill), "ClearProgressBar", new[] { typeof(UnderwaterVentDrill.Instance) })]
		internal static class UnderwaterVentDrill_ClearBar_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(UnderwaterVentDrill.Instance), nameof(UnderwaterVentDrill.Instance.DrillUpdate), new[] { typeof(float) })]
		internal static class UnderwaterVentDrill_DrillUpdate_ClientPatch
		{
			private static bool Prefix(ref bool __result)
			{
				if (!IsClientInSession()) return true;
				__result = false;
				return false;
			}
		}

		[HarmonyPatch(typeof(Trampoline), "ConsumeRubber", new[] { typeof(Trampoline.Instance) })]
		internal static class Trampoline_ConsumeRubber_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(LitterBox.Instance), nameof(LitterBox.Instance.DropStorage))]
		internal static class LitterBox_DropStorage_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(GeoTuner), "DropStorage", new[] { typeof(GeoTuner.Instance) })]
		internal static class GeoTuner_DropStorage_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(GeoTuner), "DropStorageIfNotMatching", new[] { typeof(GeoTuner.Instance) })]
		internal static class GeoTuner_DropStorageIfNotMatching_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(IrrigationMonitor.Instance), nameof(IrrigationMonitor.Instance.DumpIncorrectFertilizers), new[] { typeof(Storage), typeof(GameObject) })]
		internal static class IrrigationMonitor_DumpIncorrectFertilizers_Go_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(IrrigationMonitor.Instance), "DumpIncorrectFertilizers", new[] { typeof(Storage), typeof(PlantElementAbsorber.ConsumeInfo[]), typeof(bool) })]
		internal static class IrrigationMonitor_DumpIncorrectFertilizers_Info_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Toilet), "SpawnMonster")]
		internal static class Toilet_SpawnMonster_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// =====================================================================
		// D. World Physics & Landers
		// =====================================================================

		[HarmonyPatch(typeof(EntombedItemManager), nameof(EntombedItemManager.Sim33ms), new[] { typeof(float) })]
		internal static class EntombedItemManager_Sim33ms_ClientPatch
		{
			private static bool Prefix(EntombedItemManager __instance)
			{
				if (!IsClientInSession()) return true;
				// Prevent queued pickupables from growing unboundedly while blocking local entombment.
				__instance?.pickupables?.Clear();
				return false;
			}
		}

		[HarmonyPatch(typeof(EntombedItemManager), "SpawnObjects", new[] { typeof(List<int>) })]
		internal static class EntombedItemManager_SpawnObjects_ClientPatch
		{
			private static bool Prefix(EntombedItemManager __instance, List<int> uncovered_item_indices)
			{
				if (!IsClientInSession()) return true;
				if (__instance == null || uncovered_item_indices == null || uncovered_item_indices.Count == 0)
					return false;

				// Clear the FXFront buried-object crack visualizer and local entombed record when the cell
				// is uncovered, while still suppressing local SpawnResource (the host sends the real ore drop).
				uncovered_item_indices.Sort();
				uncovered_item_indices.Reverse();
				var visualizer = Game.Instance != null ? Game.Instance.GetComponent<EntombedItemVisualizer>() : null;
				int prevIdx = int.MaxValue;
				for (int i = 0; i < uncovered_item_indices.Count; i++)
				{
					int idx = uncovered_item_indices[i];
					if (idx < 0 || idx >= __instance.cells.Count || idx == prevIdx)
						continue;
					prevIdx = idx;
					int cell = __instance.cells[idx];
					visualizer?.RemoveItem(cell);
					__instance.RemoveItem(idx);
				}
				return false;
			}
		}

		/// <summary>
		/// Fixes vanilla UnstableGroundManager pool leak (Update/ClearCell call ReleaseGO without returning to pool),
		/// guards null entries that would hang Update(), and skips headless-only sandPuff particles on dedicated server.
		/// </summary>
		internal static class UnstableGroundPoolFix
		{
			[ThreadStatic]
			private static bool _inReleaseFunc;
			private static readonly HashSet<int> PooledIds = new HashSet<int>();

			internal static void ResetOnLevelLoad() => PooledIds.Clear();

			internal static void ReturnToPool(UnstableGroundManager mgr, GameObject go)
			{
				if (mgr == null || go == null)
					return;
				if (go.TryGetComponent<UnstableGround>(out var ug)
					&& mgr.runtimeInfo != null
					&& mgr.runtimeInfo.TryGetValue(ug.element, out var info)
					&& info.pool != null
					&& PooledIds.Add(go.GetInstanceID()))
				{
					info.pool.ReleaseInstance(go);
				}
			}

			[HarmonyPatch(typeof(UnstableGroundManager), "OnPrefabInit")]
			internal static class OnPrefabInit_Patch
			{
				private static void Postfix(UnstableGroundManager __instance)
				{
					PooledIds.Clear();
					if (__instance?.runtimeInfo == null || __instance.runtimeInfo.Count == 0)
						return;
					var keys = new List<SimHashes>(__instance.runtimeInfo.Keys);
					for (int i = 0; i < keys.Count; i++)
					{
						var key = keys[i];
						var info = __instance.runtimeInfo[key];
						var pool = info.pool;
						var mgr = __instance;
						info.releaseFunc = go =>
						{
							if (go == null)
								return;
							_inReleaseFunc = true;
							try
							{
								mgr.ReleaseGO(go);
								if (pool != null && PooledIds.Add(go.GetInstanceID()))
									pool.ReleaseInstance(go);
							}
							finally
							{
								_inReleaseFunc = false;
							}
						};
						__instance.runtimeInfo[key] = info;
					}
				}
			}

			[HarmonyPatch(typeof(UnstableGroundManager), "Spawn", new[] { typeof(Vector3), typeof(Element), typeof(float), typeof(float), typeof(byte), typeof(int) })]
			internal static class SpawnInternal_Patch
			{
				private static void Postfix(KBatchedAnimController __result)
				{
					if (__result != null && __result.gameObject != null)
						PooledIds.Remove(__result.gameObject.GetInstanceID());
				}
			}

			[HarmonyPatch(typeof(UnstableGroundManager), "ReleaseGO", new[] { typeof(GameObject) })]
			internal static class ReleaseGO_Patch
			{
				private static void Postfix(UnstableGroundManager __instance, GameObject go)
				{
					if (_inReleaseFunc)
						return;
					ReturnToPool(__instance, go);
				}
			}

			[HarmonyPatch(typeof(UnstableGroundManager), "SpawnPuff")]
			internal static class SpawnPuff_DedicatedPatch
			{
				private static bool Prefix() => !MultiplayerSession.IsDedicatedServer;
			}

			[HarmonyPatch(typeof(UnstableGroundManager), "Update")]
			internal static class Update_NullCompact_Patch
			{
				[HarmonyPriority(Priority.First)]
				private static void Prefix(UnstableGroundManager __instance)
				{
					var list = __instance?.fallingObjects;
					if (list == null || list.Count == 0)
						return;
					for (int i = list.Count - 1; i >= 0; i--)
					{
						if (list[i] == null)
							list.RemoveAt(i);
					}
				}
			}
		}

		[HarmonyPatch(typeof(UnstableGroundManager), "Update")]
		internal static class UnstableGroundManager_Update_ClientPatch
		{
			private static bool Prefix(UnstableGroundManager __instance)
			{
				if (!IsClientInSession()) return true;
				if (__instance != null && __instance.fallingObjects != null && __instance.fallingObjects.Count > 0)
				{
					for (int i = __instance.fallingObjects.Count - 1; i >= 0; i--)
					{
						var go = __instance.fallingObjects[i];
						if (go != null)
							__instance.ReleaseGO(go);
					}
					__instance.fallingObjects.Clear();
				}
				return false;
			}
		}

		[HarmonyPatch(typeof(UnstableGroundManager), nameof(UnstableGroundManager.Spawn), new[] { typeof(int), typeof(Element), typeof(float), typeof(float), typeof(byte), typeof(int) })]
		internal static class UnstableGroundManager_Spawn_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(CargoLander.StatesInstance), nameof(CargoLander.StatesInstance.LandingUpdate), new[] { typeof(float) })]
		internal static class CargoLander_LandingUpdate_ClientPatch
		{
			private static bool Prefix(CargoLander.StatesInstance __instance, float dt)
			{
				if (!IsClientInSession()) return true;
				// Advance descent animation smoothly on client without emitting local SimMessages.EmitMass exhaust.
				if (__instance != null)
				{
					__instance.flightAnimOffset = Mathf.Max(__instance.flightAnimOffset - dt * __instance.topSpeed, 0f);
					__instance.ResetAnimPosition();
				}
				return false;
			}
		}

		[HarmonyPatch(typeof(CargoDropperStorage.StatesInstance), nameof(CargoDropperStorage.StatesInstance.JettisonCargo), new[] { typeof(object) })]
		internal static class CargoDropperStorage_JettisonCargo_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(MinionStorage), nameof(MinionStorage.DeserializeMinion), new[] { typeof(Guid), typeof(Vector3) })]
		internal static class MinionStorage_DeserializeMinion_Guid_ClientPatch
		{
			private static bool Prefix(ref GameObject __result)
			{
				if (!IsClientInSession() || ONI_Together.Rockets.DupeLanderSyncer.ClientReleasing || ONI_Together.Rockets.RocketSeatSyncer.ClientReleasing)
					return true;
				__result = null;
				return false;
			}
		}

		[HarmonyPatch(typeof(MinionStorage), nameof(MinionStorage.DeserializeMinion), new[] { typeof(GameObject), typeof(Vector3) })]
		internal static class MinionStorage_DeserializeMinion_Go_ClientPatch
		{
			private static bool Prefix(ref GameObject __result)
			{
				if (!IsClientInSession() || ONI_Together.Rockets.DupeLanderSyncer.ClientReleasing || ONI_Together.Rockets.RocketSeatSyncer.ClientReleasing)
					return true;
				__result = null;
				return false;
			}
		}

		[HarmonyPatch(typeof(ResearchClusterModule.Instance), nameof(ResearchClusterModule.Instance.DropInventory))]
		internal static class ResearchClusterModule_DropInventory_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SpecialCargoBayCluster.Instance), nameof(SpecialCargoBayCluster.Instance.DropInventory))]
		internal static class SpecialCargoBayCluster_DropInventory_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(RoboPilotModule), nameof(RoboPilotModule.ConsumeDataBanksInFlight))]
		internal static class RoboPilotModule_ConsumeDataBanksInFlight_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(RoboPilotModule), "OnRocketLanded", new[] { typeof(object) })]
		internal static class RoboPilotModule_OnRocketLanded_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// =====================================================================
		// E. Critter / Plant / Food Live Mutators
		// =====================================================================

		[HarmonyPatch(typeof(CreatureCalorieMonitor.Stomach), nameof(CreatureCalorieMonitor.Stomach.PoopInStorage), new[] { typeof(Storage), typeof(bool), typeof(Sprite), typeof(string) })]
		internal static class CreatureCalorieMonitor_PoopInStorage_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(CreaturePoopLoot), nameof(CreaturePoopLoot.RollForLoot), new[] { typeof(CreaturePoopLoot.Instance) })]
		internal static class CreaturePoopLoot_RollForLoot_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(TemperatureCookable), "Cook")]
		internal static class TemperatureCookable_Cook_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(TransformingPlant), "DoPlantTransform", new[] { typeof(object) })]
		internal static class TransformingPlant_DoPlantTransform_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(UnstableEntombDefense.Instance), nameof(UnstableEntombDefense.Instance.AttackUnstableCells))]
		internal static class UnstableEntombDefense_AttackUnstableCells_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(DiseaseDropper.Instance), nameof(DiseaseDropper.Instance.DropDisease), new[] { typeof(byte), typeof(int) })]
		internal static class DiseaseDropper_DropDisease_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(DiseaseEmitter), "SimModifyDiseaseEmitter", new[] { typeof(int), typeof(int) })]
		internal static class DiseaseEmitter_SimModifyDiseaseEmitter_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SapTree.StatesInstance), nameof(SapTree.StatesInstance.EatFoodItem), new[] { typeof(float) })]
		internal static class SapTree_EatFoodItem_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SapTree.StatesInstance), nameof(SapTree.StatesInstance.Ooze), new[] { typeof(float) })]
		internal static class SapTree_Ooze_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SpaceTreePlant.Instance), nameof(SpaceTreePlant.Instance.ProduceUpdate), new[] { typeof(float) })]
		internal static class SpaceTreePlant_ProduceUpdate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SpaceTreePlant.Instance), nameof(SpaceTreePlant.Instance.DropInventory))]
		internal static class SpaceTreePlant_DropInventory_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(PlantFiberProducer), "SpawnPlantFiber")]
		internal static class PlantFiberProducer_SpawnPlantFiber_ClientPatch
		{
			private static bool Prefix(ref GameObject __result)
			{
				if (!IsClientInSession()) return true;
				__result = null;
				return false;
			}
		}

		[HarmonyPatch(typeof(DecompositionMonitor.Instance), nameof(DecompositionMonitor.Instance.DirtyWater), new[] { typeof(int) })]
		internal static class DecompositionMonitor_DirtyWater_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch]
		internal static class DecompositionMonitor_SpawnGlom_ClientPatch
		{
			private static IEnumerable<MethodBase> TargetMethods()
			{
				var m = AccessTools.Method(typeof(DecompositionMonitor), "<InitializeStates>b__7_11", new[] { typeof(DecompositionMonitor.Instance) });
				if (m != null) yield return m;
			}

			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Stinky), "Emit", new[] { typeof(object) })]
		internal static class Stinky_Emit_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Bee), "OnDeath", new[] { typeof(object) })]
		internal static class Bee_OnDeath_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch]
		internal static class BeeHive_DeathDrop_ClientPatch
		{
			private static IEnumerable<MethodBase> TargetMethods()
			{
				var nested = typeof(BeeHive).GetNestedType("<>c", BindingFlags.NonPublic);
				if (nested == null) yield break;
				var m = AccessTools.Method(nested, "<InitializeStates>b__7_1", new[] { typeof(BeeHive.StatesInstance) });
				if (m != null) yield return m;
			}

			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Crop), nameof(Crop.SpawnAndGetSomeFruit), new[] { typeof(Tag), typeof(float) })]
		internal static class Crop_SpawnAndGetSomeFruit_ClientPatch
		{
			private static bool Prefix(ref GameObject __result)
			{
				if (!IsClientInSession()) return true;
				__result = null;
				return false;
			}
		}

		// =====================================================================
		// F. Wave 1 Audit Closures: Reachable Client Sim / Spawn / Kill / Reactable Guards
		// =====================================================================

		[HarmonyPatch(typeof(ReactionMonitor.Instance), nameof(ReactionMonitor.Instance.TryReact))]
		internal static class ReactionMonitor_TryReact_ClientPatch
		{
			private static bool Prefix(ref bool __result)
			{
				if (!IsClientInSession()) return true;
				// Clients disable ChoreDriver/ChoreConsumer/Sensors, but StateMachineController still ticks
				// ReactionMonitor, allowing WorkableReactable, MaskStation, SuitMarker, and StickerBombReactable
				// to mutate local workers/storage/prefabs. Host replicates all resulting anims and entities.
				__result = false;
				return false;
			}
		}

		[HarmonyPatch(typeof(SimulatedTemperatureAdjuster), "OnActivechanged", new[] { typeof(object) })]
		internal static class SimulatedTemperatureAdjuster_OnActivechanged_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Rottable), nameof(Rottable.InitializeStates))]
		internal static class Rottable_InitializeStates_ClientPatch
		{
			private static void Postfix(Rottable __instance)
			{
				var actions = __instance?.Spoiled?.enterActions;
				if (actions == null)
					return;

				for (int i = 0; i < actions.Count; i++)
				{
					var action = actions[i];
					if (action.callback is StateMachine<Rottable, Rottable.Instance, IStateMachineTarget, Rottable.Def>.State.Callback original)
					{
						var cb = original;
						action.callback = (StateMachine<Rottable, Rottable.Instance, IStateMachineTarget, Rottable.Def>.State.Callback)(smi =>
						{
							if (IsClientInSession())
								return;
							cb(smi);
						});
						actions[i] = action;
					}
				}
			}
		}

		[HarmonyPatch(typeof(AgeMonitor), "Die", new[] { typeof(AgeMonitor.Instance) })]
		internal static class AgeMonitor_Die_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(AquaticCreatureSuffocationMonitor), nameof(AquaticCreatureSuffocationMonitor.Kill), new[] { typeof(AquaticCreatureSuffocationMonitor.Instance) })]
		internal static class AquaticCreatureSuffocationMonitor_Kill_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(OilEater), nameof(OilEater.Exhaust), new[] { typeof(float) })]
		internal static class OilEater_Exhaust_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(EntityElementExchanger), "OnSimConsume", new[] { typeof(Sim.MassConsumedCallback) })]
		internal static class EntityElementExchanger_OnSimConsume_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Turbine), "Pump", new[] { typeof(float) })]
		internal static class Turbine_Pump_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(DevPump), nameof(DevPump.Sim1000ms), new[] { typeof(float) })]
		internal static class DevPump_Sim1000ms_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(DevLifeSupport), nameof(DevLifeSupport.Sim200ms), new[] { typeof(float) })]
		internal static class DevLifeSupport_Sim200ms_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(HeatBulb), nameof(HeatBulb.Sim200ms), new[] { typeof(float) })]
		internal static class HeatBulb_Sim200ms_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(DehydratedFoodPackage), "OnSpawn")]
		internal static class DehydratedFoodPackage_OnSpawn_ClientPatch
		{
			private static void Prefix(DehydratedFoodPackage __instance, out bool __state)
			{
				__state = IsClientInSession()
					&& __instance != null
					&& __instance.storage != null
					&& __instance.storage.items != null
					&& __instance.storage.items.Count == 0;
			}

			private static void Postfix(DehydratedFoodPackage __instance, bool __state)
			{
				// Let Workable.OnSpawn and StorageChangeHandler subscription run normally, then strip any
				// client-local Edible instantiated during OnSpawn (note: SetActive(true) runs before Store,
				// so PickupableOnSpawnPatch assigns a non-zero client-local NetId — because storage was empty
				// immediately before OnSpawn, every item now present is a client-local ghost awaiting host sync).
				if (!__state || __instance == null || __instance.storage == null || __instance.storage.items == null)
					return;
				for (int i = __instance.storage.items.Count - 1; i >= 0; i--)
				{
					var item = __instance.storage.items[i];
					if (item == null) continue;
					var id = item.GetComponent<ONI_Together.Networking.Components.NetworkIdentity>();
					if (id != null && id.NetId != 0)
						ONI_Together.Networking.NetworkIdentityRegistry.Unregister(id.NetId, id);
					__instance.storage.Remove(item, false);
					ONI_Together.Misc.Utils.DestroyReplicatedItem(item);
				}
			}
		}

		// Vanilla DehydratedFoodPackage.StorageChangeHandler DevAsserts on any post-OnSpawn Store and
		// treats every storage change as rehydration. During replicated host storage updates, tag the
		// received inner edible as Dehydrated and suppress the false-positive DevAsserts.
		[HarmonyPatch(typeof(DehydratedFoodPackage), "StorageChangeHandler")]
		internal static class DehydratedFoodPackage_StorageChangeHandler_ClientPatch
		{
			private static bool Prefix(DehydratedFoodPackage __instance, object obj)
			{
				if (!IsClientInSession())
					return true;
				if (ONI_Together.Networking.Synchronization.StorageReconciler.Applying <= 0
					&& !ONI_Together.Networking.Packets.World.StorageItemPacket.IsApplying)
					return true;
				if (__instance == null || __instance.storage == null || __instance.storage.items == null)
					return false;
				if (obj is not GameObject item)
					return false;

				var action = Shared.Sync.DehydratedStorageGuardRules.DecideClientStorageChange(
					__instance.storage.items.Contains(item),
					__instance.storage.items.Count);
				if (action == Shared.Sync.DehydratedStorageChangeAction.DehydrateAndSkip)
				{
					__instance.DehydrateItem(item);
					return false;
				}
				return action == Shared.Sync.DehydratedStorageChangeAction.AllowRehydrate;
			}
		}

		[HarmonyPatch(typeof(CryoTank), nameof(CryoTank.DropContents))]
		internal static class CryoTank_DropContents_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SetLocker), nameof(SetLocker.DropContents))]
		internal static class SetLocker_DropContents_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}
	}
}

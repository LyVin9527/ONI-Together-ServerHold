using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using Shared.Rockets;
using UnityEngine;

namespace ONI_Together.Rockets
{
	/// <summary>
	/// Slice 2: on clients the flight runs on the host only. UI calls become requests (<see cref="RocketFlightOps"/>);
	/// everything that moves, burns, harvests, reveals or picks a pad is skipped unless the client is applying the host's
	/// state (<see cref="RocketFlightSync.HostDirected"/>). Each prefix is a no-op on the host and offline, and on clients
	/// too while FeatureFlags.RocketSync is off (<see cref="RocketSyncSwitch"/>; the tanks' StorageSyncer stays).
	/// </summary>
	internal static class RocketFlightPatches
	{
		/// <summary>Client: inside LaunchPad.Sim1000ms (the pad's logic port launches and cancels; the host's own pad does that).</summary>
		internal static int LogicScope;

		/// <summary>Host-only, whatever the client is doing (its launch request field comes from the host's state).</summary>
		private static bool SkipOnClient()
		{
			if (!MultiplayerSession.IsClient || !RocketSyncSwitch.On)
				return true;
			RocketFlightSync.Blocked++;
			return false;
		}

		/// <summary>Prefix result of a host-only method: runs on the host, offline, and everywhere while rocket sync is off.</summary>
		private static bool HostOnly() => !MultiplayerSession.IsClient || !RocketSyncSwitch.On;

		private static bool Skip()
		{
			if (!RocketFlightSync.ClientMustNotRun)
				return true;
			RocketFlightSync.Blocked++;
			return false;
		}

		// --- launch: UI -> request, logic port and everything else -> host only ---

		[HarmonyPatch(typeof(CraftModuleInterface), nameof(CraftModuleInterface.TriggerLaunch))]
		internal static class CraftModuleInterface_TriggerLaunch_Patch
		{
			public static bool Prefix(CraftModuleInterface __instance, bool automated)
			{
				if (!RocketFlightSync.ClientMustNotRun)
					return true;
				if (LogicScope > 0 || automated)
					RocketFlightSync.Blocked++;
				else
					RocketFlightOps.Request(FlightOpKind.Launch, __instance.GetComponent<Clustercraft>());
				return false;
			}
		}

		[HarmonyPatch(typeof(CraftModuleInterface), nameof(CraftModuleInterface.CancelLaunch))]
		internal static class CraftModuleInterface_CancelLaunch_Patch
		{
			public static bool Prefix(CraftModuleInterface __instance)
			{
				if (!RocketFlightSync.ClientMustNotRun)
					return true;
				if (LogicScope > 0)
					RocketFlightSync.Blocked++;
				else
					RocketFlightOps.Request(FlightOpKind.CancelLaunch, __instance.GetComponent<Clustercraft>());
				return false;
			}
		}

		[HarmonyPatch(typeof(LaunchPad), nameof(LaunchPad.Sim1000ms))]
		internal static class LaunchPad_Sim1000ms_Patch
		{
			public static void Prefix(out bool __state)
			{
				__state = MultiplayerSession.IsClient;
				if (__state)
					LogicScope++;
			}

			public static System.Exception Finalizer(bool __state, System.Exception __exception)
			{
				if (__state)
					LogicScope--;
				return __exception;
			}
		}

		/// <summary>
		/// The launch button. CraftModuleInterface.TriggerLaunch / CancelLaunch are one-line forwards Mono may inline into
		/// this handler, so the Clustercraft methods behind them also turn into the request while the button runs.
		/// </summary>
		[HarmonyPatch(typeof(LaunchButtonSideScreen), nameof(LaunchButtonSideScreen.TriggerLaunch))]
		internal static class LaunchButtonSideScreen_TriggerLaunch_Patch
		{
			public static void Prefix(out bool __state)
			{
				__state = MultiplayerSession.IsClient;
				if (__state)
					UiScope++;
			}

			public static System.Exception Finalizer(bool __state, System.Exception __exception)
			{
				if (__state)
					UiScope--;
				return __exception;
			}
		}

		/// <summary>Client: inside a rocket side-screen handler whose game calls become requests.</summary>
		internal static int UiScope;

		[HarmonyPatch(typeof(Clustercraft), nameof(Clustercraft.RequestLaunch))]
		internal static class Clustercraft_RequestLaunch_Patch
		{
			public static bool Prefix(Clustercraft __instance, bool automated)
			{
				if (RocketFlightSync.ClientMustNotRun && UiScope > 0 && !automated && LogicScope == 0)
				{
					RocketFlightOps.Request(FlightOpKind.Launch, __instance);
					return false;
				}
				return SkipOnClient();
			}
		}

		/// <summary>Never on a client, not even while it applies the host's state (handlers of the events it raises could call it).</summary>
		[HarmonyPatch(typeof(Clustercraft), nameof(Clustercraft.Launch))]
		internal static class Clustercraft_Launch_Patch
		{
			public static bool Prefix(Clustercraft __instance, bool automated)
			{
				if (!SkipOnClient() || SharedUniverse.WorldTimelineService.LaunchBlocked(__instance))
					return false;
				// Save the pre-launch barrier checkpoint STRICTLY BEFORE SetCraftStatus(CraftStatus.Launching) mutates
				// the craft (saving inside CraftModuleInterface.DoLaunch froze Status=Launching before DoLaunch/Fuel/Path).
				if (MultiplayerSession.IsHostInSession && __instance != null && !__instance.HasTag(GameTags.RocketNotOnGround))
				{
					var cmi = __instance.ModuleInterface;
					var selector = cmi != null ? cmi.GetClusterDestinationSelector() : null;
					bool willLaunch = selector != null && !selector.IsAtDestination()
						&& ((DebugHandler.InstantBuildMode && !automated) || __instance.CheckReadyToLaunch())
						&& (!automated || cmi.CheckReadyForAutomatedLaunchCommand());
					if (willLaunch)
						ONI_Together.ServerMode.UniverseLedgerService.OnRocketLaunching(__instance);
				}
				return true;
			}
		}

		/// <summary>
		/// Runs ONLY on real liftoff (after Clustercraft.Launch validates CheckReadyToLaunch / destination / automated)
		/// for both crewed and unmanned RoboPilotModule rockets, while CurrentPad is still intact.
		/// Never calls SaveLoader.Save here (Status is already Launching).
		/// </summary>
		[HarmonyPatch(typeof(CraftModuleInterface), nameof(CraftModuleInterface.DoLaunch))]
		internal static class CraftModuleInterface_DoLaunch_Patch
		{
			public static void Prefix(CraftModuleInterface __instance)
			{
				if (!MultiplayerSession.IsHostInSession || __instance == null)
					return;
				var craft = __instance.GetComponent<Clustercraft>();
				var pad = RocketCraftStateSync.StackReady(__instance) ? __instance.CurrentPad : null;
				int depWorld = pad != null ? pad.GetMyWorldId() : -1;
				SharedUniverse.UniverseAuthorityStateV1.Instance?.OnRocketLaunched(craft, depWorld);
			}
		}

		/// <summary>
		/// Save the pre-landing barrier checkpoint STRICTLY BEFORE Clustercraft.Land mutates fuel, m_location, and
		/// SetCraftStatus(CraftStatus.Landing). Saving inside CraftModuleInterface.DoLand Prefix froze Status=Landing
		/// while modules were still at (-1,-1), crashing LaunchableRocketCluster.InitialFlightAnimOffsetForLanding on reload!
		/// </summary>
		[HarmonyPatch(typeof(Clustercraft), "Land", new[] { typeof(LaunchPad), typeof(bool) })]
		internal static class Clustercraft_Land_Patch
		{
			public static void Prefix(Clustercraft __instance, LaunchPad pad)
			{
				if (!MultiplayerSession.IsHostInSession || __instance == null || pad == null)
					return;
				if (__instance.CanLandAtPad(pad, out _) == Clustercraft.PadLandingStatus.CanLandImmediately)
					ONI_Together.ServerMode.UniverseLedgerService.OnRocketLanding(__instance, pad);
			}
		}

		[HarmonyPatch(typeof(CraftModuleInterface), nameof(CraftModuleInterface.DoLand))]
		internal static class CraftModuleInterface_DoLand_Patch
		{
			public static void Postfix(CraftModuleInterface __instance, LaunchPad pad)
			{
				if (MultiplayerSession.IsHostInSession && __instance != null)
				{
					var craft = __instance.GetComponent<Clustercraft>();
					SharedUniverse.UniverseAuthorityStateV1.Instance?.OnRocketLanded(craft, pad != null ? pad.GetMyWorldId() : -1);
					SharedUniverse.UniverseAuthorityNetworkBridge.OnRocketLandedArrival(craft, pad);
				}
			}
		}

		/// <summary>
		/// Self-healing load guard: if any pre-fix or corrupted save loads a rocket with Status=Landing while its
		/// modules are still off-grid at (-1,-1), vanilla SetupLanding -> InitialFlightAnimOffsetForLanding indexes
		/// Grid.WorldIdx[-1] and crashes both host and clients. Reposition the stack onto its landing pad before
		/// SetupLanding computes the offset (or safely revert to InFlight if no pad exists).
		/// </summary>
		[HarmonyPatch(typeof(LaunchableRocketCluster.StatesInstance), nameof(LaunchableRocketCluster.StatesInstance.SetupLanding))]
		internal static class LaunchableRocketCluster_SetupLanding_Patch
		{
			public static bool Prefix(LaunchableRocketCluster.StatesInstance __instance)
			{
				var master = __instance?.master;
				if (master == null || master.gameObject == null)
					return false;
				int cell = Grid.PosToCell(master.gameObject);
				if (Grid.IsValidCell(cell) && ClusterManager.Instance != null && ClusterManager.Instance.GetWorld(Grid.WorldIdx[cell]) != null)
					return true;

				var mod = master.GetComponent<RocketModuleCluster>();
				var cmi = mod != null ? mod.CraftInterface : null;
				var craft = cmi != null ? cmi.GetComponent<Clustercraft>() : null;
				var pad = ResolveRecoveryPad(cmi, craft);
				if (pad != null && cmi != null && Grid.IsValidCell(pad.RocketBottomPosition))
				{
					int curCell = pad.RocketBottomPosition;
					var mods = cmi.ClusterModules;
					if (mods != null)
					{
						for (int i = 0; i < mods.Count; i++)
						{
							var m = mods[i]?.Get();
							if (m == null) continue;
							m.MoveToPad(curCell);
							var bld = m.GetComponent<Building>();
							if (bld != null && bld.Def != null)
								curCell = Grid.OffsetCell(curCell, 0, bld.Def.HeightInCells);
						}
					}
					cmi.SetBottomModule();
					int healedCell = Grid.PosToCell(master.gameObject);
					if (Grid.IsValidCell(healedCell) && ClusterManager.Instance != null && ClusterManager.Instance.GetWorld(Grid.WorldIdx[healedCell]) != null)
					{
						DebugTools.DebugConsole.LogWarning($"[Rockets] Healed off-grid mid-landing rocket '{craft?.Name ?? master.name}' onto pad '{pad.GetProperName()}' at cell {pad.RocketBottomPosition} during SetupLanding.");
						return true;
					}
				}

				if (craft != null)
					craft.SetCraftStatus(Clustercraft.CraftStatus.InFlight);
				DebugTools.DebugConsole.LogWarning($"[Rockets] Prevented InitialFlightAnimOffsetForLanding crash for off-grid rocket '{craft?.Name ?? master.name}' (no valid landing pad found); reverted to InFlight.");
				__instance.GoTo(__instance.sm.not_grounded.space);
				return false;
			}

			private static LaunchPad ResolveRecoveryPad(CraftModuleInterface cmi, Clustercraft craft)
			{
				if (cmi == null) return null;
				if (cmi.CurrentPad != null) return cmi.CurrentPad;
				var sel = cmi.GetClusterDestinationSelector();
				var destPad = sel != null ? sel.GetDestinationPad() : null;
				if (destPad != null) return destPad;
				if (craft != null)
				{
					int worldAtLoc = ClusterUtil.GetAsteroidWorldIdAtLocation(craft.Location);
					if (worldAtLoc >= 0 && worldAtLoc != ClusterManager.INVALID_WORLD_IDX)
					{
						var pref = cmi.GetPreferredLaunchPadForWorld(worldAtLoc);
						if (pref != null) return pref;
					}
					if (cmi.preferredLaunchPad != null)
					{
						foreach (var kv in cmi.preferredLaunchPad)
						{
							var p = kv.Value != null ? kv.Value.Get() : null;
							if (p != null && (worldAtLoc < 0 || p.GetMyWorldId() == worldAtLoc))
								return p;
						}
					}
					if (global::Components.LaunchPads != null)
					{
						foreach (LaunchPad lp in global::Components.LaunchPads)
						{
							if (lp != null && lp.GetMyWorldLocation() == craft.Location && (!lp.HasRocket() || lp.LandedRocket?.CraftInterface == cmi))
								return lp;
						}
					}
				}
				return null;
			}
		}

		[HarmonyPatch(typeof(ClusterManager), nameof(ClusterManager.UnregisterWorldContainer))]
		internal static class UnregisterInterior
		{
			public static void Postfix(WorldContainer worldContainer)
			{
				if (worldContainer != null && worldContainer.IsModuleInterior)
					SharedUniverse.WorldTimelineService.ForgetInterior(worldContainer.id);
			}
		}

		[HarmonyPatch(typeof(ClustercraftExteriorDoor), "OnLand")]
		internal static class CabinLanded
		{
			public static bool Prefix(ClustercraftExteriorDoor __instance)
			{
				if (__instance == null)
					return false;
				// A-02: on a client whose exterior door has not finished pairing with its interior door yet,
				// ClustercraftExteriorDoor.OnLand calls GetTargetWorld() -> null targetDoor NRE inside a state-machine
				// Enter callback, which sets static StateMachine.Instance.error = true and halts all state machines.
				if (MultiplayerSession.IsClient && !__instance.HasTargetWorld())
				{
					var nav = __instance.GetComponent<NavTeleporter>();
					if (nav != null)
						nav.EnableTwoWayTarget(true);
					RocketInteriorSync.DoorGuards++;
					DebugTools.DebugConsole.LogWarning($"[Rockets] Skipped ClustercraftExteriorDoor.OnLand on client: unpaired door (targetWorldId={__instance.targetWorldId})");
					return false;
				}
				return true;
			}

			public static void Postfix(ClustercraftExteriorDoor __instance)
			{
				if (__instance != null && __instance.HasTargetWorld())
					SharedUniverse.WorldTimelineService.OnCabinFlightChanged(__instance.GetTargetWorld(), false);
			}
		}

		[HarmonyPatch(typeof(ClustercraftExteriorDoor), "OnLaunch")]
		internal static class CabinLaunched
		{
			public static bool Prefix(ClustercraftExteriorDoor __instance, out int __state)
			{
				__state = -1;
				if (__instance == null)
					return false;
				if (MultiplayerSession.IsClient && !__instance.HasTargetWorld())
				{
					var nav = __instance.GetComponent<NavTeleporter>();
					if (nav != null)
					{
						nav.EnableTwoWayTarget(false);
						nav.Deregister();
					}
					RocketInteriorSync.DoorGuards++;
					DebugTools.DebugConsole.LogWarning($"[Rockets] Skipped ClustercraftExteriorDoor.OnLaunch on client: unpaired door (targetWorldId={__instance.targetWorldId})");
					return false;
				}
				// Capture the departure planet BEFORE OnLaunch overwrites targetWorld.ParentWorldId with targetWorld.id!
				if (__instance.HasTargetWorld())
				{
					var target = __instance.GetTargetWorld();
					if (target != null && target.ParentWorldId >= 0 && target.ParentWorldId != target.id && target.ParentWorldId != ClusterManager.INVALID_WORLD_IDX)
						__state = target.ParentWorldId;
				}
				if (__state < 0)
				{
					int doorWorld = __instance.GetMyWorldId();
					if (doorWorld >= 0 && doorWorld != ClusterManager.INVALID_WORLD_IDX)
						__state = doorWorld;
				}
				return true;
			}

			public static void Postfix(ClustercraftExteriorDoor __instance, int __state)
			{
				if (__instance != null && __instance.HasTargetWorld())
					SharedUniverse.WorldTimelineService.OnCabinFlightChanged(__instance.GetTargetWorld(), true, __state);
			}
		}

		[HarmonyPatch(typeof(Clustercraft), nameof(Clustercraft.CancelLaunch))]
		internal static class Clustercraft_CancelLaunch_Patch
		{
			public static bool Prefix(Clustercraft __instance)
			{
				if (RocketFlightSync.ClientMustNotRun && UiScope > 0 && LogicScope == 0)
				{
					RocketFlightOps.Request(FlightOpKind.CancelLaunch, __instance);
					return false;
				}
				return SkipOnClient();
			}
		}

		// --- flight: travel, arrival, fuel, world damage ---

		private static bool IsClientBlockedHazardTraveler(ClusterTraveler traveler) =>
			MultiplayerSession.IsClient
			&& !ONI_Together.Networking.Packets.World.ClusterMapHazardPacket.IsApplying
			&& traveler != null
			&& (traveler.GetSMI<ClusterMapMeteorShower.Instance>() != null
				|| traveler.GetSMI<ClusterMapLargeImpactor.Instance>() != null
				|| traveler.GetSMI<ClusterMapLongRangeMissile.StatesInstance>() != null);

		/// <summary>Hex travel (speed x local frame time) is the host's; clients get the hex and interpolate the progress.</summary>
		[HarmonyPatch(typeof(ClusterTraveler), nameof(ClusterTraveler.Sim200ms))]
		internal static class ClusterTraveler_Sim200ms_Patch
		{
			public static bool Prefix(ClusterTraveler __instance) =>
				__instance != null && !IsClientBlockedHazardTraveler(__instance)
				&& (HostOnly() || (__instance.GetComponent<Clustercraft>() == null && __instance.GetSMI<RailGunPayload.StatesInstance>() == null));
		}

		/// <summary>
		/// With stopAndNotifyWhenPathChanges (rockets) a changed path sets the destination back to the craft's hex; on a
		/// client that would ask the host to stop the rocket. The client's path is display only.
		/// </summary>
		[HarmonyPatch(typeof(ClusterTraveler), nameof(ClusterTraveler.RevalidatePath))]
		internal static class ClusterTraveler_RevalidatePath_Patch
		{
			public static bool Prefix(ClusterTraveler __instance) =>
				__instance != null && !IsClientBlockedHazardTraveler(__instance)
				&& (HostOnly() || (__instance.GetComponent<Clustercraft>() == null && __instance.GetSMI<RailGunPayload.StatesInstance>() == null));
		}

		/// <summary>The engine's exhaust (SimMessages.EmitMass, heat, pad germs) during launch and landing: cells come from the host.</summary>
		[HarmonyPatch(typeof(RocketEngineCluster.StatesInstance), nameof(RocketEngineCluster.StatesInstance.DoBurn))]
		internal static class RocketEngineCluster_DoBurn_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		/// <summary>Arrival lands the rocket (Land, FindValidLandingPad on local cells): host only, also when applying its hex.</summary>
		[HarmonyPatch(typeof(Clustercraft), nameof(Clustercraft.OnClusterDestinationReached))]
		internal static class Clustercraft_OnClusterDestinationReached_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		[HarmonyPatch(typeof(Clustercraft), nameof(Clustercraft.Sim4000ms))]
		internal static class Clustercraft_Sim4000ms_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		/// <summary>Fuel and oxidizer masses reach clients through the tanks' storage sync.</summary>
		[HarmonyPatch(typeof(Clustercraft), nameof(Clustercraft.BurnFuelForTravel))]
		internal static class Clustercraft_BurnFuelForTravel_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		/// <summary>Launch / landing damage digs cells and drops random debris: cells and items come from the host.</summary>
		[HarmonyPatch(typeof(LaunchableRocketCluster.States), nameof(LaunchableRocketCluster.States.DoWorldDamage))]
		internal static class LaunchableRocketCluster_DoWorldDamage_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		// --- destination, landing pad, round trip ---

		[HarmonyPatch(typeof(RocketClusterDestinationSelector), nameof(RocketClusterDestinationSelector.SetDestination))]
		internal static class RocketClusterDestinationSelector_SetDestination_Patch
		{
			public static bool Prefix(RocketClusterDestinationSelector __instance, AxialI location)
			{
				if (!RocketFlightSync.ClientMustNotRun)
					return true;
				RocketFlightOps.Request(FlightOpKind.SetDestination, __instance.GetComponent<Clustercraft>(), op =>
				{
					op.Q = location.Q;
					op.R = location.R;
				});
				return false;
			}
		}

		[HarmonyPatch(typeof(RocketClusterDestinationSelector), nameof(RocketClusterDestinationSelector.SetDestinationPad))]
		internal static class RocketClusterDestinationSelector_SetDestinationPad_Patch
		{
			public static bool Prefix(RocketClusterDestinationSelector __instance, LaunchPad pad)
			{
				if (!RocketFlightSync.ClientMustNotRun)
					return true;
				if (pad == null)
				{
					RocketFlightSync.Blocked++;
					return false;
				}
				RocketFlightOps.Request(FlightOpKind.SetDestinationPad, __instance.GetComponent<Clustercraft>(), op =>
				{
					op.PadNetId = RocketAssemblySync.NetIdOf(pad.gameObject);
					op.PadCell = Grid.PosToCell(pad);
				});
				return false;
			}
		}

		[HarmonyPatch(typeof(RocketClusterDestinationSelector), nameof(RocketClusterDestinationSelector.Repeat), MethodType.Setter)]
		internal static class RocketClusterDestinationSelector_Repeat_Patch
		{
			public static bool Prefix(RocketClusterDestinationSelector __instance, bool value)
			{
				if (!RocketFlightSync.ClientMustNotRun)
					return true;
				RocketFlightOps.Request(FlightOpKind.SetRepeat, __instance.GetComponent<Clustercraft>(), op => op.Flag = value);
				return false;
			}
		}

		/// <summary>The round-trip button (the Repeat setter is a one-line property Mono may inline here).</summary>
		[HarmonyPatch(typeof(ClusterDestinationSideScreen), nameof(ClusterDestinationSideScreen.OnRepeatClicked))]
		internal static class ClusterDestinationSideScreen_OnRepeatClicked_Patch
		{
			public static bool Prefix(ClusterDestinationSideScreen __instance)
			{
				var selector = __instance.targetRocketSelector;
				if (!RocketFlightSync.ClientMustNotRun || selector == null)
					return true;
				bool wanted = !selector.Repeat;
				RocketFlightOps.Request(FlightOpKind.SetRepeat, selector.GetComponent<Clustercraft>(), op => op.Flag = wanted);
				return false;
			}
		}

		/// <summary>Round trips and POI waits change the destination fields directly: host only (clients get the fields).</summary>
		[HarmonyPatch(typeof(RocketClusterDestinationSelector), nameof(RocketClusterDestinationSelector.SetUpReturnTrip))]
		internal static class RocketClusterDestinationSelector_SetUpReturnTrip_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		[HarmonyPatch(typeof(RocketClusterDestinationSelector), nameof(RocketClusterDestinationSelector.WaitForPOIHarvest))]
		internal static class RocketClusterDestinationSelector_WaitForPOIHarvest_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		[HarmonyPatch(typeof(RocketClusterDestinationSelector), nameof(RocketClusterDestinationSelector.CheckAndReturnRocketIfHarvestingEnded))]
		internal static class RocketClusterDestinationSelector_CheckAndReturn_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		// --- crew ---

		/// <summary>The crew-summon button; the request state itself is mirrored from the host's flight state.</summary>
		[HarmonyPatch(typeof(SummonCrewSideScreen), nameof(SummonCrewSideScreen.ToggleCrewRequestState))]
		internal static class SummonCrewSideScreen_ToggleCrewRequestState_Patch
		{
			public static bool Prefix(SummonCrewSideScreen __instance)
			{
				if (!RocketFlightSync.ClientMustNotRun || __instance.craftModuleInterface == null)
					return true;
				var passenger = __instance.craftModuleInterface.GetPassengerModule();
				if (passenger == null)
					return true;
				int wanted = passenger.PassengersRequested == PassengerRocketModule.RequestCrewState.Request ? 0 : 1;
				RocketFlightOps.Request(FlightOpKind.RequestCrew, __instance.craftModuleInterface.GetComponent<Clustercraft>(), op => op.Value = wanted);
				return false;
			}
		}

		/// <summary>Other callers (the RocketOnGround tag handler) run on the host; the client gets the field.</summary>
		[HarmonyPatch(typeof(PassengerRocketModule), nameof(PassengerRocketModule.RequestCrewBoard))]
		internal static class PassengerRocketModule_RequestCrewBoard_Patch
		{
			public static bool Prefix() => Skip();
		}

		[HarmonyPatch(typeof(AssignmentGroupController), nameof(AssignmentGroupController.SetMember))]
		internal static class AssignmentGroupController_SetMember_Patch
		{
			public static bool Prefix(AssignmentGroupController __instance, MinionAssignablesProxy minion, bool isAllowed)
			{
				if (!RocketFlightSync.ClientMustNotRun)
					return true;
				var craft = RocketFlightOps.CraftOfObject(__instance.gameObject);
				var target = minion != null ? minion.GetTargetGameObject() : null;
				int netId = RocketAssemblySync.NetIdOf(target);
				if (craft == null || netId == 0)
					return true;
				RocketFlightOps.Request(FlightOpKind.SetCrewMember, craft, op =>
				{
					op.Value = netId;
					op.Flag = isAllowed;
				});
				return false;
			}
		}

		// --- harvesting, collecting, loading, scanning: host only (results reach clients as storage and space state) ---

		[HarmonyPatch(typeof(ResourceHarvestModule.StatesInstance), nameof(ResourceHarvestModule.StatesInstance.HarvestFromPOI))]
		internal static class ResourceHarvestModule_HarvestFromPOI_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		[HarmonyPatch(typeof(ArtifactHarvestModule.StatesInstance), nameof(ArtifactHarvestModule.StatesInstance.HarvestFromHexCell))]
		internal static class ArtifactHarvestModule_HarvestFromHexCell_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		[HarmonyPatch(typeof(RocketModuleHexCellCollector), nameof(RocketModuleHexCellCollector.CollectUpdate))]
		internal static class RocketModuleHexCellCollector_CollectUpdate_Patch
		{
			public static bool Prefix(ref bool __result)
			{
				if (HostOnly())
					return true;
				__result = false;
				return false;
			}
		}

		[HarmonyPatch(typeof(LaunchPadMaterialDistributor.Instance), nameof(LaunchPadMaterialDistributor.Instance.EmptyRocket))]
		internal static class LaunchPadMaterialDistributor_EmptyRocket_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		[HarmonyPatch(typeof(LaunchPadMaterialDistributor.Instance), nameof(LaunchPadMaterialDistributor.Instance.FillRocket))]
		internal static class LaunchPadMaterialDistributor_FillRocket_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		[HarmonyPatch(typeof(ScannerModule.Instance), nameof(ScannerModule.Instance.Scan))]
		internal static class ScannerModule_Scan_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		// --- fog of war and space POIs (host state arrives through SpaceStateSync) ---

		[HarmonyPatch(typeof(ClusterFogOfWarManager.Instance), nameof(ClusterFogOfWarManager.Instance.RevealLocation))]
		internal static class ClusterFogOfWarManager_RevealLocation_Patch
		{
			public static bool Prefix() => HostOnly() || SpaceStateSync.HostDirected > 0;
		}

		[HarmonyPatch(typeof(ClusterFogOfWarManager.Instance), nameof(ClusterFogOfWarManager.Instance.EarnRevealPointsForLocation))]
		internal static class ClusterFogOfWarManager_EarnRevealPoints_Patch
		{
			public static bool Prefix(ref bool __result)
			{
				if (HostOnly() || SpaceStateSync.HostDirected > 0)
					return true;
				__result = false;
				return false;
			}
		}

		[HarmonyPatch(typeof(HarvestablePOIStates.Instance), nameof(HarvestablePOIStates.Instance.RechargePOI))]
		internal static class HarvestablePOIStates_RechargePOI_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		[HarmonyPatch(typeof(HarvestablePOIStates.Instance), nameof(HarvestablePOIStates.Instance.DeltaPOICapacity))]
		internal static class HarvestablePOIStates_DeltaPOICapacity_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		[HarmonyPatch(typeof(ArtifactPOIStates.Instance), nameof(ArtifactPOIStates.Instance.RechargePOI))]
		internal static class ArtifactPOIStates_RechargePOI_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		/// <summary>The artifact (and its pick, UnityEngine.Random) is the host's; it reaches clients in the hex inventory.</summary>
		[HarmonyPatch(typeof(ArtifactPOIStates.Instance), nameof(ArtifactPOIStates.Instance.SpawnArtifactOnHexCell))]
		internal static class ArtifactPOIStates_SpawnArtifactOnHexCell_Patch
		{
			public static bool Prefix() => HostOnly();
		}

		/// <summary>A spent one-off artifact POI goes when the host's space state no longer lists it.</summary>
		[HarmonyPatch(typeof(ArtifactPOIStates), nameof(ArtifactPOIStates.SelfDestroy))]
		internal static class ArtifactPOIStates_SelfDestroy_Patch
		{
			public static bool Prefix() => HostOnly() || SpaceStateSync.HostDirected > 0;
		}

		// --- fuel and oxidizer: the tanks' storage follows the host like cargo bays do ---

		[HarmonyPatch(typeof(FuelTank), nameof(FuelTank.OnSpawn))]
		internal static class FuelTank_OnSpawn_Patch
		{
			public static void Postfix(FuelTank __instance)
			{
				if (__instance != null && __instance.gameObject != null)
					__instance.gameObject.AddOrGet<StorageSyncer>();
			}
		}

		[HarmonyPatch(typeof(OxidizerTank), nameof(OxidizerTank.OnSpawn))]
		internal static class OxidizerTank_OnSpawn_Patch
		{
			public static void Postfix(OxidizerTank __instance)
			{
				if (__instance != null && __instance.gameObject != null)
					__instance.gameObject.AddOrGet<StorageSyncer>();
			}
		}

		[HarmonyPatch(typeof(RoboPilotModule), "OnSpawn")]
		internal static class RoboPilotModule_OnSpawn_Patch
		{
			public static void Postfix(RoboPilotModule __instance)
			{
				if (__instance != null && __instance.gameObject != null)
					__instance.gameObject.AddOrGet<StorageSyncer>();
			}
		}

		[HarmonyPatch(typeof(RocketModuleCluster), "OnSpawn")]
		internal static class RocketModuleCluster_OnSpawn_CompletenessPatch
		{
			public static void Postfix(RocketModuleCluster __instance)
			{
				if (__instance == null || __instance.gameObject == null)
					return;
				var go = __instance.gameObject;
				if (go.GetDef<ResourceHarvestModule.Def>() != null)
					go.AddOrGet<StorageSyncer>();
				if (go.GetDef<JettisonableCargoModule.Def>() != null)
					go.AddOrGet<LanderDeploySyncer>();
			}
		}

		[HarmonyPatch(typeof(BaseModularLaunchpadPortConfig), nameof(BaseModularLaunchpadPortConfig.ConfigureBuildingTemplate))]
		internal static class BaseModularLaunchpadPortConfig_StorageSync_Patch
		{
			public static void Postfix(GameObject go)
			{
				if (go != null)
					go.AddOrGet<StorageSyncer>();
			}
		}
	}
}

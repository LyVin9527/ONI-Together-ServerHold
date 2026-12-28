using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Klei.AI;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Patches;
using ONI_Together.ServerMode;
using Shared.ServerMode;
using Shared.SharedUniverse;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Runtime fast-path registry, native conduit temperature freeze manager, unfreeze/rollback timestamp compensator,
	/// Spacebar / offline auto-freeze controller, and TestHarness command handler for per-planet pause &amp; timeline.
	/// </summary>
	internal static class WorldTimelineService
	{
		private const int MaxWorldSlots = 256;

		// Hot-path zero-allocation lookup tables (indexed by worldId 0..255).
		private static readonly bool[] _pausedWorlds = new bool[MaxWorldSlots];
		private static readonly Dictionary<int, double> _rocketFlightPauseStartedAt = new Dictionary<int, double>();
		private static volatile bool _hasAnyPausedWorld;
		private static volatile bool _featureActive;

		// Bypass flag so Host HUD "Global Pause" button / Ctrl+Space does not self-hijack into single-world pause.
		internal static bool SuppressSpacebarIntercept;

		// Pause duration already flushed into persisted components (Geyser/Durability/etc.) during Save-While-Paused,
		// kept purely in RAM so in-memory GameScheduler still receives the full shift on live resume without double-shifting on reload.
		private static readonly Dictionary<int, double> _flushedSchedulerDebtByWorld = new Dictionary<int, double>();

		// Components/SMIs whose rollback shift was already applied pre-StartSM() during OnSpawn/StartSM.
		private static readonly HashSet<object> _preShiftedOnSpawn = new HashSet<object>();

		// Bagged critters (KPrefabID.InstanceID) whose escape timer is still in the saved state machine data: it is only read when
		// their chore starts again, long after the rollback. Seconds to add then.
		private static readonly Dictionary<int, double> _baggedShiftOwed = new Dictionary<int, double>();

		// Cached FieldInfo[] for compiler-generated closure types inspected by TryResolveSchedulerEntryWorldId.
		private static readonly Dictionary<Type, System.Reflection.FieldInfo[]> _closureFieldCache = new Dictionary<Type, System.Reflection.FieldInfo[]>();

		// Suspended GameScheduler entries belonging to paused worlds, restored cleanly on unfreeze.
		private sealed class SuspendedSchedulerItem
		{
			public SchedulerEntry Entry;
			public double OriginalTime;
			public double RemainingSeconds;
			public bool IsRelativeDelay;
		}

		private static readonly Dictionary<int, List<SuspendedSchedulerItem>> _suspendedSchedulerByWorld = new Dictionary<int, List<SuspendedSchedulerItem>>();

		/// <summary>Timers of paused planets that wait here (telemetry).</summary>
		public static int SuspendedTimerCount
		{
			get
			{
				int count = 0;
				foreach (var list in _suspendedSchedulerByWorld.Values)
					count += list.Count;
				return count;
			}
		}

		// Tracks whether global pause was auto-engaged solely because every active world became paused (synced Host -> Clients).
		private static bool _autoGlobalPauseFromAllWorlds;
		private static bool _manualGlobalPauseByOp;
		private static bool _manualGlobalPauseByClient;
		private static bool _coldBootAppliedForCurrentLoad;
		private static bool _isHotReloadTransition;
		private static int _currentTargetFrameRate;
		private static readonly DiagnosticLogRateLimiter<(ulong Peer, WorldPauseOpKind Op, int WorldId)> _opRefusalLogLimiter =
			new DiagnosticLogRateLimiter<(ulong, WorldPauseOpKind, int)>(128);

		// The temporary swap lock applies to both peers, independently of the player pause policy.
		public static bool HasAnyPausedWorld => LiveWorldSwapGuard.IsSwapping || (_hasAnyPausedWorld && MultiplayerSession.InActiveSession);

		public static bool IsPerWorldPauseActive => _featureActive && MultiplayerSession.InActiveSession;

		public static bool IsManualGlobalPauseByOp => _manualGlobalPauseByOp;

		public static bool IsManualGlobalPauseByClient => _manualGlobalPauseByClient;

		public static void SetManualGlobalPauseByClient(bool paused)
		{
			_manualGlobalPauseByClient = paused;
		}

		public static int ClaimedHomeCount => SharedUniverseState.Instance?.Model.Claims.GetClaims().Count ?? 0;

		public static bool IsHotReloadTransition => _isHotReloadTransition;

		public static int CurrentTargetFrameRate => _currentTargetFrameRate;

		public static void MarkHotReloadTransition()
		{
			_isHotReloadTransition = true;
		}

		public static void ClearHotReloadTransition()
		{
			_isHotReloadTransition = false;
		}

		public static bool AutoGlobalPauseFromAllWorlds
		{
			get => _autoGlobalPauseFromAllWorlds;
			internal set => _autoGlobalPauseFromAllWorlds = value;
		}

		public static void ResetRuntimeCaches()
		{
			Array.Clear(_pausedWorlds, 0, _pausedWorlds.Length);
			_rocketFlightPauseStartedAt.Clear();
			_hasAnyPausedWorld = false;
			_featureActive = false;
			SuppressSpacebarIntercept = false;
			_flushedSchedulerDebtByWorld.Clear();
			_preShiftedOnSpawn.Clear();
			_baggedShiftOwed.Clear();
			_suspendedSchedulerByWorld.Clear();
			_autoGlobalPauseFromAllWorlds = false;
			_manualGlobalPauseByOp = false;
			_manualGlobalPauseByClient = false;
			_coldBootAppliedForCurrentLoad = false;
			_opRefusalLogLimiter.Clear();
			WorldTimelineSimPatches.ClearStaticBuffers();
		}

		/// <summary>Counts up whenever the set of paused planets may have changed.</summary>
		public static int PauseVersion { get; private set; }

		public static void RebuildFastLookupFromModel(WorldTimelineModel model, bool enabled)
		{
			PauseVersion++;
			bool any = false;
			_featureActive = enabled;
			double realtimeNow = Time.timeSinceLevelLoad;
			for (int id = 0; id < MaxWorldSlots; id++)
			{
				bool paused = enabled && model != null && model.IsWorldPaused(id);
				if (paused && !_pausedWorlds[id])
				{
					_rocketFlightPauseStartedAt[id] = realtimeNow;
				}
				else if (!paused && _pausedWorlds[id])
					ResumeRocketFlightWorld(id, realtimeNow);

				_pausedWorlds[id] = paused;
				any |= paused;
			}
			_hasAnyPausedWorld = any;
		}

		private static void ResumeRocketFlightWorld(int worldId, double realtimeNow)
		{
			if (!_rocketFlightPauseStartedAt.TryGetValue(worldId, out double pausedAt))
				return;
			_rocketFlightPauseStartedAt.Remove(worldId);

			double pausedSeconds = realtimeNow - pausedAt;
			if (pausedSeconds <= 0.0)
				return;

			var world = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(worldId) : null;
			if (world == null || !world.TryGetComponent<Clustercraft>(out var craft) || craft == null)
				return;

			craft.LastTimeFlightBegan = FlyingInteriorRules.ShiftFlightTimestamp(craft.LastTimeFlightBegan, pausedSeconds);
			craft.LastTimeFlightStopped = FlyingInteriorRules.ShiftFlightTimestamp(craft.LastTimeFlightStopped, pausedSeconds);
		}

		public static bool IsWorldPaused(int worldId)
		{
			if (LiveWorldSwapGuard.IsSwapping && worldId == LiveWorldSwapGuard.SwappingWorldId)
				return true;
			if (!_hasAnyPausedWorld || !MultiplayerSession.InActiveSession)
				return false;
			if (worldId < 0 || worldId >= MaxWorldSlots)
				return false;
			if (_pausedWorlds[worldId])
				return true;
			// Docked rocket interior inherits pause state of its parent landed asteroid.
			var cm = ClusterManager.Instance;
			if (cm != null)
			{
				var w = cm.GetWorld(worldId);
				if (w != null && w.IsModuleInterior && w.ParentWorldId >= 0 && w.ParentWorldId < MaxWorldSlots && w.ParentWorldId != worldId)
					return _pausedWorlds[w.ParentWorldId];
			}
			return false;
		}

		/// <summary>Checks the interior's own world id, including while its craft is in starmap space.</summary>
		public static bool IsRocketInteriorPaused(Clustercraft craft)
		{
			if (!HasAnyPausedWorld || craft == null)
				return false;
			if (craft.TryGetComponent<WorldContainer>(out var interior) && interior != null)
				return IsWorldPaused(interior.id);
			return IsComponentPaused(craft);
		}

		public static bool ShouldRunRocketSimulation(Clustercraft craft) =>
			craft != null && FlyingInteriorRules.ShouldRunRocketSimulation(IsRocketInteriorPaused(craft));

		public static bool IsCellPaused(int cell)
		{
			if (!HasAnyPausedWorld || !Grid.IsValidCell(cell))
				return false;
			if (LiveWorldSwapGuard.ShouldSuppressCell(cell))
				return true;
			int wid = Grid.WorldIdx[cell];
			return wid != ClusterManager.INVALID_WORLD_IDX && IsWorldPaused(wid);
		}

		public static bool IsPositionPaused(Vector2 pos)
		{
			if (!HasAnyPausedWorld)
				return false;
			int cell = Grid.PosToCell(pos);
			return IsCellPaused(cell);
		}

		public static bool IsPositionPaused(Vector3 pos)
		{
			if (!HasAnyPausedWorld)
				return false;
			int cell = Grid.PosToCell(pos);
			return IsCellPaused(cell);
		}

		private static bool IsGlobalManagerObject(GameObject go)
		{
			if (go == null)
				return true;
			if (Game.Instance != null && ReferenceEquals(go, Game.Instance.gameObject))
				return true;
			if (SaveGame.Instance != null && ReferenceEquals(go, SaveGame.Instance.gameObject))
				return true;
			if (GameClock.Instance != null && ReferenceEquals(go, GameClock.Instance.gameObject))
				return true;
			if (ClusterManager.Instance != null && ReferenceEquals(go, ClusterManager.Instance.gameObject))
				return true;
			if (global::World.Instance != null && ReferenceEquals(go, global::World.Instance.gameObject))
				return true;
			if (SpeedControlScreen.Instance != null && ReferenceEquals(go, SpeedControlScreen.Instance.gameObject))
				return true;
			if (GameScheduler.Instance != null && ReferenceEquals(go, GameScheduler.Instance.gameObject))
				return true;
			if (Global.Instance != null && ReferenceEquals(go, Global.Instance.gameObject))
				return true;
			if (CameraController.Instance != null && ReferenceEquals(go, CameraController.Instance.gameObject))
				return true;
			// The base-game starmap has its own identity on a child of SpacecraftManager.
			if (ONI_Together.Rockets.StarmapSyncer.Instance != null && ReferenceEquals(go, ONI_Together.Rockets.StarmapSyncer.Instance.gameObject))
				return true;
			return false;
		}

		private static int TryGetOwnerHomeWorld(string playerKey)
		{
			if (string.IsNullOrEmpty(playerKey))
				return -1;
			if (!WorldImmigrationState.IsClientRoleNow())
			{
				var claims = SharedUniverseState.Instance?.Model.Claims;
				if (claims != null && claims.TryGetHome(playerKey, out int home) && home >= 0)
					return home;
			}
			else
			{
				var info = HomeClaimClient.State.Info;
				if (info != null)
				{
					foreach (var h in info.Homes)
					{
						if (h.IsClaimed && string.Equals(h.OwnerKey, playerKey, StringComparison.Ordinal))
							return h.WorldId;
					}
				}
			}
			var owned = GetOwnedWorldIds(playerKey);
			return owned.Count > 0 ? owned[0] : -1;
		}

		private static string UnmannedRocketOwner(CraftModuleInterface link, int origin)
		{
			string originOwner = origin >= 0 ? PerPlayerOwnership.OwnerOfWorld(origin) : null;
			if (!string.IsNullOrEmpty(originOwner))
				return originOwner;
			if (link == null || !link.TryGetComponent<RocketClusterDestinationSelector>(out var trip) || trip == null)
				return null;
			int launchCount = link.preferredLaunchPad?.Count ?? 0;
			bool hasPrevPad = trip.m_prevLaunchPad?.Get() != null;
			string fromOwner = FlyingInteriorRules.HasValidPreviousDestination(
				launchCount, hasPrevPad, trip.m_prevDestination.r, trip.m_prevDestination.q)
				? OwnerOfPlanetAt(trip.m_prevDestination)
				: null;
			string toOwner = OwnerOfPlanetAt(trip.GetDestination());
			return FlyingInteriorRules.OwnerOf(new FlyingInterior(-1, fromOwner, toOwner, originOwner));
		}

		private static int WorldOfCraftInSpace(CraftModuleInterface link)
		{
			if (link == null) return -1;
			if (link.TryGetComponent<WorldContainer>(out var cabin) && cabin != null) return cabin.id;
			// Stage 2A B5: consult permanent RocketIdentityRecord first so unmanned RoboPilotModule rockets
			// in space reliably follow their OwnerPlayerKey without relying on m_prevDestination heuristics.
			var auth = UniverseAuthorityStateV1.Instance;
			if (auth != null)
			{
				int netId = ONI_Together.Rockets.RocketAssemblySync.NetIdOf(link.gameObject);
				if (netId != 0 && auth.Model.TryGetRocketByNetId(netId, out var rec) && rec != null
					&& UniverseAuthorityModel.ShouldSpaceRocketFollowOwnerPause(rec))
				{
					int authHome = TryGetOwnerHomeWorld(rec.OwnerPlayerKey);
					if (authHome >= 0)
						return authHome;
				}
			}
			int origin = FlyingInteriorRules.Origin(link.preferredLaunchPad?.Keys);
			string originOwner = origin >= 0 ? PerPlayerOwnership.OwnerOfWorld(origin) : null;
			string owner = UnmannedRocketOwner(link, origin);
			int ownerHome = !string.IsNullOrEmpty(owner) && string.IsNullOrEmpty(originOwner) ? TryGetOwnerHomeWorld(owner) : -1;
			return FlyingInteriorRules.ResolveUnmannedCraftPauseWorld(origin, originOwner, owner, ownerHome);
		}

		internal static bool LaunchBlocked(Clustercraft craft)
		{
			if (!HasAnyPausedWorld || craft == null) return false;
			if (!Rockets.RocketCraftStateSync.StackReady(craft.ModuleInterface)) return true;
			var pad = craft.ModuleInterface.CurrentPad;
			return pad != null ? IsComponentPaused(pad) : IsRocketInteriorPaused(craft);
		}

		/// <summary>Resolve physical, carried and off-grid objects without treating manager positions as w0.</summary>
		public static int TryResolveGameObjectWorldId(GameObject go, int depth = 0)
		{
			if (go == null || depth > 3)
				return -1;

			// SaveGame can be inside a real asteroid. Its colony-wide SMIs (including ColonyRationMonitor)
			// must run even when that asteroid is paused. Screen coordinates are not world positions either.
			if (go.transform is RectTransform || IsGlobalManagerObject(go))
				return -1;

			// Only shortcut known physical objects. A nonzero position does not establish ownership.
			if (go.TryGetComponent<Building>(out _) || go.TryGetComponent<MinionIdentity>(out _))
			{
				int physicalWorld = PhysicalWorldId(go);
				// MoveToSpace parks the whole stack at (-1,-1). Its harvest/collector state machines
				// still tick there, so resolve them through the craft instead of treating them as global.
				if ((physicalWorld < 0 || physicalWorld == ClusterManager.INVALID_WORLD_IDX)
					&& go.TryGetComponent<RocketModuleCluster>(out var module) && module != null)
					return WorldOfCraftInSpace(module.CraftInterface);
				return physicalWorld;
			}

			// 1. A craft with an interior also carries its WorldContainer. Its id follows the parent while docked.
			if (go.TryGetComponent<WorldContainer>(out var wc))
				return wc.id;

			// 2. Starmap positions (including -1,0) are not planet cells.
			if (go.TryGetComponent<ClusterGridEntity>(out var cge))
			{
				if (cge is Clustercraft craft)
				{
					if (craft.Status == Clustercraft.CraftStatus.Grounded)
					{
						var interior = craft.ModuleInterface?.GetInteriorWorld();
						if (interior != null && interior.ParentWorldId >= 0 && interior.ParentWorldId != interior.id && interior.ParentWorldId != ClusterManager.INVALID_WORLD_IDX)
							return interior.ParentWorldId;
						if (ClusterGrid.Instance != null)
						{
							var asteroid = ClusterGrid.Instance.GetVisibleEntityOfLayerAtCell(craft.Location, EntityLayer.Asteroid);
							if (asteroid != null && asteroid.TryGetComponent<WorldContainer>(out var landedWc))
								return landedWc.id;
						}
					}
					return WorldOfCraftInSpace(craft.ModuleInterface);
				}

				var meteor = go.GetSMI<ClusterMapMeteorShower.Instance>();
				if (meteor != null)
					return meteor.DestinationWorldID;

				// Non-Clustercraft ClusterTraveler hazards (e.g. Demolior / resource meteor) bind to destination asteroid;
				// RailGunPayload & static POIs stay unpaused in space.
				if (go.TryGetComponent<ClusterTraveler>(out var traveler) && go.GetSMI<RailGunPayload.StatesInstance>() == null)
				{
					int destWid = traveler.GetDestinationWorldID();
					if (destWid >= 0 && destWid != ClusterManager.INVALID_WORLD_IDX)
						return destWid;
				}
				return -1;
			}

			// 3. MinionAssignablesProxy sits at (0,0,0) -> delegate to actual duplicant GameObject.
			if (go.TryGetComponent<MinionAssignablesProxy>(out var proxy))
			{
				var target = proxy.GetTargetGameObject();
				if (target != null && !ReferenceEquals(target, go))
					return TryResolveGameObjectWorldId(target, depth + 1);
				return -1;
			}

			// 4. Equipment.Equip parents worn gear to the proxy. An assignment alone does not move a loose suit.
			if (go.TryGetComponent<Equippable>(out var eq) && eq.isEquipped)
			{
				var parent = go.transform.parent;
				if (parent != null && parent.TryGetComponent<MinionAssignablesProxy>(out var wearer))
					return TryResolveGameObjectWorldId(wearer.GetTargetGameObject(), depth + 1);
				// Loaded but not re-parented yet. A proxy without a target cannot safely call GetSoleOwner().
				if (eq.assignee is MinionAssignablesProxy assigned)
					return TryResolveGameObjectWorldId(assigned.GetTargetGameObject(), depth + 1);
				return eq.assignee is Component owner && owner != null
					? TryResolveGameObjectWorldId(owner.gameObject, depth + 1) : -1;
			}

			// 5. StoredMinionIdentity (cryotank / rocket capsule) sits at (0,0,0) when detached -> never falsely bind to World 0.
			if (go.TryGetComponent<StoredMinionIdentity>(out _))
				return -1;

			// Storage parks off-grid cargo at cell zero. Its owner is the container, not w0.
			if (Grid.PosToCell(go) < Grid.WidthInCells && go.TryGetComponent<Pickupable>(out var item)
				&& item.storage != null && item.storage.gameObject != go)
				return TryResolveGameObjectWorldId(item.storage.gameObject, depth + 1);
			int wid = PhysicalWorldId(go);
			return wid == ClusterManager.INVALID_WORLD_IDX ? -1 : wid;
		}

		// During teardown the cell may temporarily have no world id. Only use position
		// on the physical paths above, never for managers, off-grid craft or proxies.
		private static int PhysicalWorldId(GameObject go) =>
			LiveWorldSwapGuard.IsSwapping && LiveWorldSwapGuard.ShouldSuppressCell(Grid.PosToCell(go))
				? LiveWorldSwapGuard.SwappingWorldId : go.GetMyWorldId();

		public static bool IsComponentPaused(Component component)
		{
			if (!HasAnyPausedWorld || component == null)
				return false;
			if (component is GameClock || component is Game || component is Immigration || component is SaveGame
				|| component is ClusterManager || component is ScheduleManager || component is Research
				|| component is GlobalChoreProvider || component is FetchManager || component is TimeOfDay
				|| component is GameplayEventManager || component is ColonyDiagnosticUtility || component is ReportManager
				|| component is WorldInventory || component is ClusterGrid || component is GameScheduler
				|| component is WorldTimelineState || component is PodMailState || component is WorldImmigrationState)
				return false;
			int wid = TryResolveGameObjectWorldId(component.gameObject);
			return wid >= 0 && IsWorldPaused(wid);
		}

		public static bool IsGameObjectPaused(GameObject go)
		{
			if (!HasAnyPausedWorld || go == null)
				return false;
			int wid = TryResolveGameObjectWorldId(go);
			return wid >= 0 && IsWorldPaused(wid);
		}

		public static bool IsObjectPaused(object obj)
		{
			if (!HasAnyPausedWorld || obj == null)
				return false;
			if (obj is RoomProber || obj is ScenePartitioner || obj is SpaceScannerNetworkManager)
				return false;
			if (obj is Component comp)
				return IsComponentPaused(comp);
			if (obj is GameObject go)
				return IsGameObjectPaused(go);
			if (obj is StateMachine.Instance smi)
				return IsStateMachinePaused(smi);
			if (obj is AmountInstance ai)
				return ai.gameObject != null && IsGameObjectPaused(ai.gameObject);
			return false;
		}

		private static GameObject SafeGetSmiGameObject(StateMachine.Instance smi)
		{
			if (smi == null)
				return null;
			try
			{
				var master = smi.GetMaster();
				if (master == null || master.isNull)
					return null;
				var go = smi.gameObject;
				return go != null ? go : null;
			}
			catch
			{
				return null;
			}
		}

		public static bool IsStateMachinePaused(StateMachine.Instance smi)
		{
			if (!HasAnyPausedWorld || smi == null)
				return false;
			if (smi is ClusterMapMeteorShower.Instance meteor)
				return IsWorldPaused(meteor.DestinationWorldID);
			// A shower that is raining runs on the save's GameplayEventManager, which is on no planet; its meteors fall on this one.
			if (smi is Klei.AI.MeteorShowerEvent.StatesInstance shower)
				return shower.eventInstance != null && IsWorldPaused(shower.eventInstance.worldId);

			var go = SafeGetSmiGameObject(smi);
			if (go == null)
				return false;
			int wid = TryResolveGameObjectWorldId(go);
			return wid >= 0 && IsWorldPaused(wid);
		}

		public static int TryResolveWorldId(object obj)
		{
			if (obj == null)
				return -1;
			if (obj is Component comp)
				return comp != null ? TryResolveGameObjectWorldId(comp.gameObject) : -1;
			if (obj is GameObject go)
				return go != null ? TryResolveGameObjectWorldId(go) : -1;
			if (obj is StateMachine.Instance smi)
			{
				if (smi is ClusterMapMeteorShower.Instance meteor)
					return meteor.DestinationWorldID;
				var smiGo = SafeGetSmiGameObject(smi);
				return smiGo != null ? TryResolveGameObjectWorldId(smiGo) : -1;
			}
			if (obj is AmountInstance ai)
				return ai.gameObject != null ? TryResolveGameObjectWorldId(ai.gameObject) : -1;
			if (obj is IStateMachineTarget target)
				return !target.isNull && target.gameObject != null ? TryResolveGameObjectWorldId(target.gameObject) : -1;
			if (obj is Chore chore)
				return chore.target != null && !chore.target.isNull && chore.gameObject != null ? TryResolveGameObjectWorldId(chore.gameObject) : -1;
			return -1;
		}

		private static int TryResolveClosureWorldId(object target, int depth = 0)
		{
			if (target == null || depth > 2)
				return -1;
			int direct = TryResolveWorldId(target);
			if (direct >= 0)
				return direct;

			var type = target.GetType();
			if (!type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)
				&& !type.Name.Contains("DisplayClass"))
				return -1;

			if (!_closureFieldCache.TryGetValue(type, out var fields))
			{
				var all = type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
				var relevant = new List<System.Reflection.FieldInfo>(all.Length);
				for (int i = 0; i < all.Length; i++)
				{
					var ft = all[i].FieldType;
					if (typeof(Component).IsAssignableFrom(ft)
						|| ft == typeof(GameObject)
						|| typeof(StateMachine.Instance).IsAssignableFrom(ft)
						|| typeof(AmountInstance).IsAssignableFrom(ft)
						|| typeof(IStateMachineTarget).IsAssignableFrom(ft)
						|| typeof(Chore).IsAssignableFrom(ft)
						|| ft.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)
						|| ft.Name.Contains("DisplayClass"))
					{
						relevant.Add(all[i]);
					}
				}
				fields = relevant.ToArray();
				_closureFieldCache[type] = fields;
			}

			for (int i = 0; i < fields.Length; i++)
			{
				object val = fields[i].GetValue(target);
				if (val == null)
					continue;
				int wid = TryResolveClosureWorldId(val, depth + 1);
				if (wid >= 0)
					return wid;
			}
			return -1;
		}

		public static int TryResolveSchedulerEntryWorldId(SchedulerEntry entry)
		{
			if (entry.details == null)
				return -1;
			try
			{
				int wid = TryResolveWorldId(entry.details.callbackData);
				if (wid >= 0)
					return wid;
				var cb = entry.details.callback;
				if (cb != null && cb.Target != null)
					return TryResolveClosureWorldId(cb.Target);
			}
			catch
			{
				return -1;
			}
			return -1;
		}

		internal static bool IsCarePackageSchedulerEntry(SchedulerEntry entry)
		{
			if (entry.details == null)
				return false;
			if (entry.details.callbackData is CarePackage || entry.details.callbackData is CarePackage.SMInstance)
				return true;
			var target = entry.details.callback?.Target;
			return target is CarePackage || target is CarePackage.SMInstance;
		}

		public static void SuspendSchedulerEntry(int worldId, SchedulerEntry entry, double originalTime)
		{
			if (!_suspendedSchedulerByWorld.TryGetValue(worldId, out var list))
			{
				list = new List<SuspendedSchedulerItem>();
				_suspendedSchedulerByWorld[worldId] = list;
			}
			list.Add(new SuspendedSchedulerItem
			{
				Entry = entry,
				OriginalTime = originalTime,
				RemainingSeconds = 0.0,
				IsRelativeDelay = false,
			});
		}

		/// <summary>
		/// Parks a newly-scheduled <c>GameScheduler</c> callback targeting an already-paused world
		/// using its relative delay so prior accrued pause debt never shifts it into the far future.
		/// </summary>
		public static void SuspendNewSchedulerEntry(int worldId, SchedulerEntry entry, double remainingSeconds)
		{
			if (!_suspendedSchedulerByWorld.TryGetValue(worldId, out var list))
			{
				list = new List<SuspendedSchedulerItem>();
				_suspendedSchedulerByWorld[worldId] = list;
			}
			list.Add(new SuspendedSchedulerItem
			{
				Entry = entry,
				OriginalTime = entry.time,
				RemainingSeconds = Math.Max(0.0, remainingSeconds),
				IsRelativeDelay = true,
			});
		}

		// ---- Ownership helpers (home + secondary asteroids) ------------------------------------------------

		public static List<int> GetOwnedWorldIds(string playerKey)
		{
			var result = new List<int>();
			if (string.IsNullOrEmpty(playerKey))
				return result;

			if (!WorldImmigrationState.IsClientRoleNow())
			{
				var claims = SharedUniverseState.Instance?.Model.Claims;
				if (claims != null && claims.TryGetHome(playerKey, out int home) && home >= 0)
					result.Add(home);
			}
			else
			{
				var info = HomeClaimClient.State.Info;
				if (info != null)
				{
					foreach (var h in info.Homes)
					{
						if (h.IsClaimed && string.Equals(h.OwnerKey, playerKey, StringComparison.Ordinal))
						{
							result.Add(h.WorldId);
							break;
						}
					}
				}
			}

			var timeline = WorldTimelineState.Instance;
			if (timeline != null)
			{
				foreach (int sec in timeline.Model.SecondaryClaims.GetWorldsOwnedBy(playerKey))
				{
					var wc = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(sec) : null;
					if (wc != null && !wc.IsModuleInterior && !result.Contains(sec))
						result.Add(sec);
				}
			}
			var auth = UniverseAuthorityStateV1.Instance;
			if (auth != null)
			{
				foreach (int coopWorld in auth.Model.GetOutpostWorldsForMember(playerKey))
				{
					var wc = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(coopWorld) : null;
					if (wc != null && !wc.IsModuleInterior && !result.Contains(coopWorld))
						result.Add(coopWorld);
				}
			}
			result.Sort();
			return result;
		}

		private static bool IsFlyingInterior(WorldContainer world)
		{
			// ClustercraftExteriorDoor.OnLaunch makes the interior its own parent.
			return world != null && world.IsModuleInterior
				&& (world.ParentWorldId == world.id || world.ParentWorldId == ClusterManager.INVALID_WORLD_IDX);
		}

		/// <summary>Resolves the owning player key of a flying rocket interior (usable on both host and client).</summary>
		public static string TryGetFlyingInteriorOwner(int worldId)
		{
			var world = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(worldId) : null;
			if (!IsFlyingInterior(world))
				return null;

			return RocketOwner(world);
		}

		internal static string RocketOwner(WorldContainer world)
		{
			if (world == null || !world.IsModuleInterior) return null;
			if (WorldImmigrationState.IsClientRoleNow())
			{
				string authoritative = TryGetSecondaryOwner(world.id);
				if (!string.IsNullOrEmpty(authoritative)) return authoritative;
			}
			var auth = UniverseAuthorityStateV1.Instance;
			if (auth != null && auth.Model.TryGetRocketByCabinWorldId(world.id, out var rec) && rec != null && !string.IsNullOrEmpty(rec.OwnerPlayerKey))
				return rec.OwnerPlayerKey;
			var link = world.GetComponent<CraftModuleInterface>();
			bool flying = IsFlyingInterior(world);
			int origin = FlyingInteriorRules.Origin(link != null ? link.preferredLaunchPad?.Keys : null,
				flying ? -1 : world.ParentWorldId);
			string owner = origin >= 0 && origin != world.id ? PerPlayerOwnership.OwnerOfWorld(origin) : null;
			if (!string.IsNullOrEmpty(owner) || !world.TryGetComponent<RocketClusterDestinationSelector>(out var trip))
				return owner;
			int launchCount = link != null && link.preferredLaunchPad != null ? link.preferredLaunchPad.Count : 0;
			bool hasPrevPad = trip.m_prevLaunchPad?.Get() != null;
			string fromOwner = FlyingInteriorRules.HasValidPreviousDestination(
				launchCount, hasPrevPad, trip.m_prevDestination.r, trip.m_prevDestination.q)
				? OwnerOfPlanetAt(trip.m_prevDestination)
				: null;
			string toOwner = flying ? OwnerOfPlanetAt(trip.GetDestination()) : null;
			return FlyingInteriorRules.OwnerOf(new FlyingInterior(world.id, fromOwner, toOwner));
		}

		internal static void ForgetInterior(int id)
		{
			var state = WorldTimelineState.Instance;
			if (state == null) return;
			state.Model.Forget(id);
			_suspendedSchedulerByWorld.Remove(id);
			_flushedSchedulerDebtByWorld.Remove(id);
			_rocketFlightPauseStartedAt.Remove(id);
			RebuildFastLookupFromModel(state.Model, state.IsEnabled);
			state.MarkDirty();
		}

		internal static void OnCabinFlightChanged(WorldContainer cabin, bool launching, int departureWorldId = -1)
		{
			var state = WorldTimelineState.Instance;
			if (cabin == null || state == null || !MultiplayerSession.IsHost) return;
			if (!launching)
			{
				int destWorld = cabin.ParentWorldId >= 0 && cabin.ParentWorldId != cabin.id && cabin.ParentWorldId != ClusterManager.INVALID_WORLD_IDX
					? cabin.ParentWorldId : -1;
				UniverseAuthorityStateV1.Instance?.OnRocketLanded(cabin.GetComponent<Clustercraft>(), destWorld);
				WorldClockService.ResetBaselines(cabin.id);
				if (state.Model.IsWorldPaused(cabin.id) && GameClock.Instance != null
					&& state.Model.ResumeWorld(cabin.id, WorldPauseReason.Player | WorldPauseReason.Host | WorldPauseReason.Offline,
						GameClock.Instance.GetTimeAsDouble(), out double shift))
				{
					RebuildFastLookupFromModel(state.Model, state.IsEnabled);
					ApplyTimeShiftToWorld(cabin.id, shift);
				}
				ForgetInterior(cabin.id);
				return;
			}
			if (!state.IsEnabled) return;
			// A-05: on launch, check ONLY the departure world's pause state (never every planet the owner holds,
			// or launching from a running home while a secondary asteroid is paused immediately freezes the rocket).
			int depWorld = departureWorldId;
			if ((depWorld < 0 || depWorld == cabin.id) && cabin.TryGetComponent<RocketClusterDestinationSelector>(out var trip))
			{
				var prevPad = trip.m_prevLaunchPad?.Get();
				if (prevPad != null)
					depWorld = prevPad.GetMyWorldId();
				else if (trip.PreviousDestination != AxialI.ZERO && ClusterGrid.Instance != null)
					depWorld = ClusterUtil.GetAsteroidWorldIdAtLocation(trip.PreviousDestination);
			}
			// Stage 2A FlightClock(RA): seed from departure planet ActiveSeconds + Class B ResetBaselines ONLY (zero Class C shift!).
			UniverseAuthorityStateV1.Instance?.OnRocketLaunched(cabin.GetComponent<Clustercraft>(), depWorld);
			WorldClockService.ResetBaselines(cabin.id);
			if (depWorld >= 0 && depWorld != cabin.id && state.Model.IsWorldPaused(depWorld))
			{
				ApplySingleWorldPauseHost(state.Model, cabin.id, true, WorldPauseReason.Player, GameClock.Instance.GetTime());
				AfterHostPauseMutation(state, state.Model);
				return;
			}
			state.MarkDirty();
		}

		/// <summary>HOST: pauses flying rocket interiors owned by <paramref name="ownerKey"/> when their player pauses a planet.</summary>
		private static void PauseFlyingInteriorsOf(WorldTimelineModel model, string ownerKey, WorldPauseReason flag, double now)
		{
			if (string.IsNullOrEmpty(ownerKey))
				return;
			var ids = FlyingInteriorRules.PauseWith(ownerKey, CollectFlyingInteriors());
			for (int i = 0; i < ids.Count; i++)
			{
				if (!model.IsWorldPaused(ids[i]) && ApplySingleWorldPauseHost(model, ids[i], targetPaused: true, flag, now))
					DebugConsole.Log($"[WorldTimeline] Rocket interior w{ids[i]} ({PodMailState.WorldName(ids[i])}) paused with its owner's planet.");
			}
		}

		/// <summary>HOST: rocket interiors in flight with the owners of the planet they left and the one they fly to.</summary>
		internal static List<FlyingInterior> CollectFlyingInteriors()
		{
			var result = new List<FlyingInterior>();
			var worlds = ClusterManager.Instance?.WorldContainers;
			if (worlds == null)
				return result;
			for (int i = 0; i < worlds.Count; i++)
			{
				var world = worlds[i];
				// The interior's WorldContainer sits on the craft itself.
				if (!IsFlyingInterior(world) || !world.TryGetComponent<Clustercraft>(out var craft)
					|| craft.Status == Clustercraft.CraftStatus.Grounded)
					continue;
				result.Add(new FlyingInterior(world.id, null, null, RocketOwner(world)));
			}
			return result;
		}

		private static string OwnerOfPlanetAt(AxialI location)
		{
			if (ClusterGrid.Instance == null || !ClusterGrid.Instance.IsValidCell(location))
				return null;
			int worldId = ClusterUtil.GetAsteroidWorldIdAtLocation(location);
			return worldId >= 0 ? PerPlayerOwnership.OwnerOfWorld(worldId) : null;
		}

		/// <summary>HOST: rockets that were frozen in flight when this player left fly on with the first planet of theirs that runs again.</summary>
		private static void ResumeInteriorsOf(WorldTimelineModel model, int resumedWorld, string ownerKey, double now)
		{
			var ids = FlyingInteriorRules.ResumeWith(ownerKey, CollectFlyingInteriors());
			for (int i = 0; i < ids.Count; i++)
			{
				if (model.IsWorldPaused(ids[i]) && ApplySingleWorldPauseHost(model, ids[i], targetPaused: false, WorldPauseReason.Offline, now))
					DebugConsole.Log($"[WorldTimeline] Rocket interior w{ids[i]} ({PodMailState.WorldName(ids[i])}) flies on with its owner's planet.");
			}
		}

		public static string TryGetSecondaryOwner(int worldId)
		{
			var timeline = WorldTimelineState.Instance;
			if (timeline == null)
				return null;
			return timeline.Model.SecondaryClaims.TryGetOwner(worldId, out string owner) ? owner : null;
		}

		public static bool IsClaimableHomeWorld(int worldId)
		{
			if (!WorldImmigrationState.IsClientRoleNow())
			{
				var claims = SharedUniverseState.Instance?.Model.Claims;
				return claims != null && claims.IsClaimable(worldId);
			}
			var info = HomeClaimClient.State.Info;
			return info?.Find(worldId) != null;
		}

		// ---- Stateless Native ConduitTemperatureManager Sync (SimDLL mass=0, T preserved) ------------------

		/// <summary>
		/// Pushes every pipe's current contents through <see cref="ConduitTemperatureManager.SetData"/> so
		/// <see cref="WorldTimelineSimPatches.ConduitTemperatureManager_SetData_Patch"/> atomically writes
		/// (mass=0, T=preserved) for paused cells (including docked rocket interiors) and real (mass, T) for
		/// running cells. Completely stateless: immune to RebuildConnections, EndFrame, SaveLoader.Save, and tooltips.
		/// </summary>
		public static void SyncNativeConduitFreezeState(int onlyWorldId = -1)
		{
			var game = Game.Instance;
			var ctm = game?.conduitTemperatureManager;
			if (ctm == null)
				return;

			HashSet<int> filterWorlds = onlyWorldId >= 0 ? GetWorldWithDockedInteriors(onlyWorldId) : null;
			ResyncFlowConduits(game.gasConduitFlow, ctm, filterWorlds);
			ResyncFlowConduits(game.liquidConduitFlow, ctm, filterWorlds);
		}

		public static void SyncNativeConduitFreezeStateForFlow(ConduitFlow flow)
		{
			var ctm = Game.Instance?.conduitTemperatureManager;
			if (ctm == null || flow == null)
				return;
			ResyncFlowConduits(flow, ctm, null);
		}

		private static void ResyncFlowConduits(ConduitFlow flow, ConduitTemperatureManager ctm, HashSet<int> filterWorlds)
		{
			var soa = flow?.soaInfo;
			if (soa == null || soa.cells == null || soa.temperatureHandles == null)
				return;
			int count = Math.Min(soa.NumEntries, Math.Min(soa.cells.Count, soa.temperatureHandles.Count));
			for (int i = 0; i < count; i++)
			{
				int cell = soa.GetCell(i);
				if (!Grid.IsValidCell(cell))
					continue;
				if (filterWorlds != null && !filterWorlds.Contains(Grid.WorldIdx[cell]))
					continue;
				var tempHandle = soa.temperatureHandles[i];
				if (!tempHandle.IsValid())
					continue;
				var contents = flow.grid[cell].contents;
				if (contents.mass <= 0f)
					continue;
				float cachedTemp = ctm.GetTemperature(tempHandle);
				if (cachedTemp > 0f)
					contents.temperature = cachedTemp;
				if (contents.temperature <= 0f)
					continue;
				// Note: SetData Prefix handles paused cells by writing (mass=0f, temperature=T) to SimDLL without touching contents.mass.
				ctm.SetData(tempHandle, ref contents);
			}
		}

		// ---- Save-While-Paused & Pre-Spawn Rollback Helpers ------------------------------------------------

		public static HashSet<int> GetWorldWithDockedInteriors(int worldId)
		{
			var set = new HashSet<int> { worldId };
			var cm = ClusterManager.Instance;
			if (cm?.WorldContainers != null)
			{
				for (int i = 0; i < cm.WorldContainers.Count; i++)
				{
					var w = cm.WorldContainers[i];
					if (w != null && w.IsModuleInterior && w.ParentWorldId == worldId && w.ParentWorldId != w.id)
						set.Add(w.id);
				}
			}
			return set;
		}

		/// <summary>
		/// Called from SaveLoader.Save Prefix on Host: flushes accrued pause time into persisted fields
		/// (Geyser.serializedTimeShift, Durability, RecreationTimeMonitor, etc.) BEFORE serialization so
		/// reloading a save taken while paused never desyncs Geysers/Morale or double-shifts on resume.
		/// </summary>
		public static void OnBeforeSaveFlushPausedWorlds()
		{
			if (SingleWorldRollbackService.IsSplicingSave)
				return;
			if (!MultiplayerSession.IsHost || !IsPerWorldPauseActive || !HasAnyPausedWorld)
				return;
			var state = WorldTimelineState.Instance;
			if (state == null || GameClock.Instance == null)
				return;

			double now = GameClock.Instance.GetTime();
			var flushed = state.Model.FlushPausedWorldsAtSave(now);
			if (flushed.Count == 0)
				return;

			for (int i = 0; i < flushed.Count; i++)
			{
				var (wid, accrued) = flushed[i];
				ApplyTimeShiftToWorld(wid, accrued, shiftScheduler: false, shiftPersisted: true, isRollback: false);
				AddFlushedSchedulerDebt(wid, accrued);
				DebugConsole.Log($"[WorldTimeline] Pre-save flushed +{accrued:F1}s paused debt for w{wid}.");
			}
			state.MarkDirty();
		}

		public static void ApplyClientFlushedPauseDebt(int worldId, double accruedSeconds)
		{
			if (worldId < 0 || accruedSeconds <= 0.01)
				return;
			ApplyTimeShiftToWorld(worldId, accruedSeconds, shiftScheduler: false, shiftPersisted: true, isRollback: false);
			AddFlushedSchedulerDebt(worldId, accruedSeconds);
		}

		private static void AddFlushedSchedulerDebt(int worldId, double accrued)
		{
			if (accrued <= 0.0)
				return;
			if (_flushedSchedulerDebtByWorld.TryGetValue(worldId, out double existing))
				_flushedSchedulerDebtByWorld[worldId] = existing + accrued;
			else
				_flushedSchedulerDebtByWorld[worldId] = accrued;
		}

		private static double TakeFlushedSchedulerDebt(int worldId)
		{
			if (_flushedSchedulerDebtByWorld.TryGetValue(worldId, out double debt))
			{
				_flushedSchedulerDebtByWorld.Remove(worldId);
				return debt;
			}
			return 0.0;
		}

		/// <summary>
		/// Allows Geyser.OnSpawn() and RecreationTimeMonitor.Instance.RefreshTimes() Prefixes to apply a pending
		/// single-world rollback time shift BEFORE StartSM()/RefreshTimes() runs, preventing morale purge and
		/// wrong geyser schedules during the initial load frame. Each restored interior carries its own pending shift.
		/// </summary>
		public static bool TryTakePreSpawnRollbackShift(object target, int worldId, out double shiftSeconds)
		{
			shiftSeconds = 0.0;
			if (target == null || worldId < 0)
				return false;
			var state = WorldTimelineState.Instance;
			if (state == null)
				return false;
			if (!state.Model.TryGetEntry(worldId, out var entry) || entry == null || Math.Abs(entry.PendingTimeShiftSeconds) <= 0.01)
				return false;
			if (!_preShiftedOnSpawn.Add(target))
				return false;
			shiftSeconds = entry.PendingTimeShiftSeconds;
			return true;
		}

		public static void ClearPreShiftedOnSpawn() => _preShiftedOnSpawn.Clear();

		/// <summary>
		/// A critter that was rolled back while it was starving: its saved starvation time is moved before the first look at how
		/// long it has left, or it would starve on the spot (the time of the whole rolled-back stretch counts as hunger).
		/// </summary>
		public static void PreShiftStarvation(CreatureCalorieMonitor.Instance smi)
		{
			var start = smi?.sm?.starvationStartTime;
			if (start == null || start.Get(smi) <= 0f)
				return;
			if (TryTakePreSpawnRollbackShift(smi, TryResolveWorldId(smi), out double shift))
				start.Set(start.Get(smi) + (float)shift, smi);
		}

		/// <summary>The same for a bagged critter's escape timer, which is read when its chore starts again.</summary>
		public static void PreShiftBaggedTime(BaggedStates.Instance smi)
		{
			if (smi == null || smi.baggedTime <= 0f || GameClock.Instance == null)
				return;
			var id = smi.gameObject != null ? smi.gameObject.GetComponent<KPrefabID>() : null;
			double owed = 0.0;
			if (id != null && _baggedShiftOwed.TryGetValue(id.InstanceID, out owed))
				_baggedShiftOwed.Remove(id.InstanceID);
			else if (!TryTakePreSpawnRollbackShift(smi, TryResolveWorldId(smi), out owed))
				return;
			smi.baggedTime = (float)WorldTimelineShiftRules.ShiftRestoredStamp(smi.baggedTime, owed, GameClock.Instance.GetTime());
		}

		/// <summary>
		/// Purges suspended GameScheduler entries and flushed scheduler debt for a planet undergoing
		/// live in-place rollback so stale T1 timers never fire after T0 entities respawn.
		/// </summary>
		public static void PurgeWorldSchedulerState(int worldId)
		{
			if (worldId < 0)
				return;
			var targetWorlds = WorldTimelineShiftRules.ShiftTargets(worldId, null, isRollback: true);
			foreach (int wid in targetWorlds)
			{
				_suspendedSchedulerByWorld.Remove(wid);
				_flushedSchedulerDebtByWorld.Remove(wid);
			}
			ONI_Together.Patches.World.ReconstructablePatches.ForgetSites(targetWorlds);
			try
			{
				var sched = GameScheduler.Instance?.GetScheduler();
				if (sched != null && sched.entries != null && sched.entries.Count > 0)
				{
					var kept = new List<KeyValuePair<double, SchedulerEntry>>(sched.entries.Count);
					while (sched.entries.Count > 0)
					{
						var top = sched.entries.Dequeue();
						int ew = TryResolveSchedulerEntryWorldId(top.Value);
						if (ew >= 0 && targetWorlds.Contains(ew))
							continue;
						kept.Add(top);
					}
					for (int i = 0; i < kept.Count; i++)
						sched.entries.Enqueue(kept[i].Key, kept[i].Value);
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[WorldTimeline] PurgeWorldSchedulerState for w{worldId} failed: {ex.Message}");
			}
		}


		private static bool HasSuspendedSchedulerEntries(HashSet<int> targetWorlds)
		{
			foreach (int wid in targetWorlds)
			{
				if (_suspendedSchedulerByWorld.TryGetValue(wid, out var list) && list != null && list.Count > 0)
					return true;
			}
			return false;
		}

		// ---- Complete Unfreeze / Rollback Timestamp Compensation (~10 absolute-GameClock consumers) --------

		public static void ApplyTimeShiftToWorld(
			int worldId,
			double deltaSeconds,
			bool shiftScheduler = true,
			bool shiftPersisted = true,
			bool isRollback = false)
		{
			if (worldId < 0 || double.IsNaN(deltaSeconds) || double.IsInfinity(deltaSeconds))
				return;

			var docked = isRollback ? null : GetWorldWithDockedInteriors(worldId);
			// One that is still paused on its own (landed while its owner is away) is moved when that ends, by all of its pause.
			var timeline = WorldTimelineState.Instance;
			if (docked != null && timeline != null)
				docked.RemoveWhere(id => id != worldId && timeline.Model.IsWorldPaused(id));
			var targetWorlds = WorldTimelineShiftRules.ShiftTargets(worldId, docked, isRollback);
			bool allowSchedulerShift = shiftScheduler && !isRollback;
			double flushedDebt = allowSchedulerShift ? TakeFlushedSchedulerDebt(worldId) : 0.0;
			double schedDelta = WorldTimelineShiftRules.ComputeSchedulerShiftDelta(deltaSeconds, flushedDebt, shiftScheduler, isRollback);
			bool doPersisted = shiftPersisted && Math.Abs(deltaSeconds) > 0.01;
			bool doScheduler = WorldTimelineShiftRules.ShouldShiftScheduler(shiftScheduler, isRollback, schedDelta, HasSuspendedSchedulerEntries(targetWorlds));
			if (!doPersisted && !doScheduler)
				return;

			float deltaF = (float)deltaSeconds;
			float deltaCycles = (float)(deltaSeconds / WorldTimelineModel.SecondsPerCycle);
			int shiftedSuits = 0, shiftedGeysers = 0, shiftedCritters = 0, shiftedDupes = 0, shiftedOps = 0, shiftedScheduler = 0, shiftedLiveScheduler = 0, resumedSuspendedScheduler = 0, shiftedSeasons = 0;

			if (doPersisted)
			{
				try
				{
					// 1. Durability (Atmo/Jet/Lead Suits, Masks): walk LiveMinionIdentities AND MinionStorages on targetWorlds
					//    (incl. docked interiors) and check Durability.isEquipped — worn Equippables live at (0,0,0) under
					//    MinionAssignablesProxy! Stored minions in cryotanks/landers/escape pods keep their worn suits
					//    equipped on StoredMinionIdentity.assignableProxy and would otherwise decay on unfreeze/rollback.
					//    Host is the single authority for Durability.TimeEquipped (pushed via SuitTankSyncPacket); skip on clients
					//    to prevent transient double-shifting when a save-flush packet races with SuitTankSyncPacket.
					if (!MultiplayerSession.IsClient)
					{
						foreach (int wid in targetWorlds)
						{
							var dupes = global::Components.LiveMinionIdentities.GetWorldItems(wid);
							if (dupes == null)
								continue;
							for (int i = 0; i < dupes.Count; i++)
							{
								var mi = dupes[i];
								if (mi == null)
									continue;
								var eq = mi.GetEquipment();
								if (eq?.Slots == null)
									continue;
								for (int s = 0; s < eq.Slots.Count; s++)
								{
									var assignable = eq.Slots[s]?.assignable;
									if (assignable != null && assignable.TryGetComponent<Durability>(out var durable) && durable.isEquipped)
									{
										durable.TimeEquipped += deltaCycles;
										shiftedSuits++;
									}
								}
							}
						}

						var minionStorages = global::Components.MinionStorages.Items;
						for (int i = 0; i < minionStorages.Count; i++)
						{
							var storage = minionStorages[i];
							if (storage == null)
								continue;
							int sw = TryResolveGameObjectWorldId(storage.gameObject);
							if (!targetWorlds.Contains(sw))
								continue;
							var storedInfos = storage.GetStoredMinionInfo();
							if (storedInfos == null)
								continue;
							for (int j = 0; j < storedInfos.Count; j++)
							{
								var kpid = storedInfos[j].serializedMinion != null ? storedInfos[j].serializedMinion.Get() : null;
								if (kpid == null || !kpid.TryGetComponent<StoredMinionIdentity>(out var stored) || stored == null)
									continue;
								var proxy = stored.assignableProxy != null ? stored.assignableProxy.Get() : null;
								var eq = proxy != null ? proxy.GetComponent<Equipment>() : null;
								if (eq?.Slots == null)
									continue;
								for (int s = 0; s < eq.Slots.Count; s++)
								{
									var assignable = eq.Slots[s]?.assignable;
									if (assignable != null && assignable.TryGetComponent<Durability>(out var durable) && durable.isEquipped)
									{
										durable.TimeEquipped += deltaCycles;
										shiftedSuits++;
									}
								}
							}
						}
					}
				}
				catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Durability shift error on w{worldId}: {ex.Message}"); }

				try
				{
					// 2. Geysers (including buried Uncoverable geysers): directly accumulate timeShift + serializedTimeShift
					//    WITHOUT calling AlterTime() (avoids false erupt.overpressure / post_erupt cascades!).
					float minShift = GameClock.Instance != null ? -GameClock.Instance.GetTime() : float.NegativeInfinity;
					foreach (int wid in targetWorlds)
					{
						var geysers = global::Components.Geysers.GetItems(wid);
						if (geysers == null)
							continue;
						for (int i = 0; i < geysers.Count; i++)
						{
							var geyser = geysers[i];
							if (geyser == null || (isRollback && _preShiftedOnSpawn.Contains(geyser)))
								continue;
							float nextShift = Mathf.Max(geyser.timeShift - deltaF, minShift);
							if (isRollback)
							{
								// Rare fallback if a Geyser somehow spawned before WorldTimelineState deserialized:
								// rollback does not shift load-time GameScheduler entries, so AlterTime reschedules
								// the state machine & ScheduleGoTo timer to match nextShift.
								geyser.AlterTime(nextShift, shouldSurviveSaveLoad: true);
							}
							else
							{
								geyser.timeShift = nextShift;
								geyser.serializedTimeShift = nextShift;
							}
							shiftedGeysers++;
						}
					}
				}
				catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Geyser shift error on w{worldId}: {ex.Message}"); }

				try
				{
					// 3. Critters: starvationStartTime & BaggedStates escape timer (NOT lastMealOrPoopTime which uses Time.time!).
					foreach (var brain in global::Components.Brains.Items)
					{
						if (brain == null)
							continue;
						int bw = TryResolveGameObjectWorldId(brain.gameObject);
						if (!targetWorlds.Contains(bw))
							continue;
						var calSmi = brain.GetSMI<CreatureCalorieMonitor.Instance>();
						if (calSmi != null)
						{
							if (calSmi.sm?.starvationStartTime != null && !(isRollback && _preShiftedOnSpawn.Contains(calSmi)))
							{
								float starv = calSmi.sm.starvationStartTime.Get(calSmi);
								if (starv > 0f)
									calSmi.sm.starvationStartTime.Set(starv + deltaF, calSmi);
							}
							shiftedCritters++;
						}
						var bagSmi = brain.GetSMI<BaggedStates.Instance>();
						if (bagSmi != null && bagSmi.baggedTime > 0f)
						{
							if (!(isRollback && _preShiftedOnSpawn.Contains(bagSmi)))
								bagSmi.baggedTime += deltaF;
						}
						else if (brain.TryGetComponent<KPrefabID>(out var critterId) && critterId.HasTag(GameTags.Creatures.Bagged)
							&& (isRollback || _baggedShiftOwed.ContainsKey(critterId.InstanceID)))
						{
							_baggedShiftOwed.TryGetValue(critterId.InstanceID, out double owed);
							_baggedShiftOwed[critterId.InstanceID] = owed + deltaSeconds;
						}
					}
				}
				catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Critter shift error on w{worldId}: {ex.Message}"); }

				try
				{
					// 4. Duplicants: RecreationTimeMonitor morale timestamps & GermExposureMonitor.lastExposureTime.
					foreach (int wid in targetWorlds)
					{
						var dupes = global::Components.LiveMinionIdentities.GetWorldItems(wid);
						if (dupes == null)
							continue;
						for (int i = 0; i < dupes.Count; i++)
						{
							var mi = dupes[i];
							if (mi == null)
								continue;
							var recSmi = mi.GetSMI<RecreationTimeMonitor.Instance>();
							if (recSmi?.moraleAddedTimes != null && !(isRollback && _preShiftedOnSpawn.Contains(recSmi)))
							{
								for (int k = 0; k < recSmi.moraleAddedTimes.Count; k++)
									recSmi.moraleAddedTimes[k] += deltaF;
								shiftedDupes++;
							}
							// Joy reactions: how long the duplicant stays overjoyed, the balloon it carries, its next sticker.
							var joySmi = mi.GetSMI<JoyBehaviourMonitor.Instance>();
							if (joySmi != null && joySmi.transitionTime > 0f)
								joySmi.transitionTime += deltaF;
							// (The game does not save the last one: after a rollback it counts from now already.)
							var stickerSmi = mi.GetSMI<StickerBomber.Instance>();
							if (!isRollback && stickerSmi != null && stickerSmi.nextStickerBomb > 0f)
								stickerSmi.nextStickerBomb += deltaF;
							var worn = mi.GetEquipment()?.Slots;
							for (int s = 0; worn != null && s < worn.Count; s++)
							{
								var item = worn[s]?.assignable;
								if (item != null && item.TryGetComponent<EquippableBalloon>(out var balloon) && balloon.smi != null)
									balloon.smi.transitionTime += deltaF;
							}
							var germSmi = mi.GetSMI<GermExposureMonitor.Instance>();
							if (germSmi?.lastExposureTime != null && germSmi.lastExposureTime.Count > 0)
							{
								var keys = new List<HashedString>(germSmi.lastExposureTime.Keys);
								for (int k = 0; k < keys.Count; k++)
								{
									var key = keys[k];
									if (germSmi.lastExposureTime[key] > 0f)
										germSmi.lastExposureTime[key] += deltaF;
								}
							}
						}
					}
				}
				catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Dupe morale/germ shift error on w{worldId}: {ex.Message}"); }

				try
				{
					// Stickers on the walls (a loaded one has the time from the save).
					var lists = SaveLoader.Instance != null && SaveLoader.Instance.saveManager != null ? SaveLoader.Instance.saveManager.GetLists() : null;
					if (lists != null && lists.TryGetValue(new Tag("StickerBomb"), out var stickers) && stickers != null)
					{
						for (int i = 0; i < stickers.Count; i++)
						{
							var root = stickers[i];
							if (root != null && root.TryGetComponent<StickerBomb>(out var sticker) && sticker.smi != null
								&& targetWorlds.Contains(TryResolveGameObjectWorldId(root.gameObject)))
								sticker.smi.destroyTime += deltaF;
						}
					}
				}
				catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Sticker shift error on w{worldId}: {ex.Message}"); }

				try
				{
					// Operational uptime timestamps (activeStartTime & inactiveStartTime) are anchored to global
					// GameClock.GetTime(); shift both on unfreeze & rollback so intra-cycle pauses and single-world
					// rollbacks never corrupt GetCurrentCycleUptime().
					float maxNow = GameClock.Instance != null ? GameClock.Instance.GetTime() : float.PositiveInfinity;
					var buildings = global::Components.BuildingCompletes.Items;
					for (int i = 0; i < buildings.Count; i++)
					{
						var bc = buildings[i];
						if (bc == null)
							continue;
						int bw = TryResolveGameObjectWorldId(bc.gameObject);
						if (!targetWorlds.Contains(bw))
							continue;
						if (bc.TryGetComponent<Operational>(out var op) && op != null)
						{
							op.activeStartTime = WorldTimelineShiftRules.ShiftOperationalTimestamp(op.activeStartTime, deltaF, maxNow);
							op.inactiveStartTime = WorldTimelineShiftRules.ShiftOperationalTimestamp(op.inactiveStartTime, deltaF, maxNow);
							shiftedOps++;
						}
					}
				}
				catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Operational shift error on w{worldId}: {ex.Message}"); }

				if (!isRollback)
				{
					try
					{
						// 6. GameplaySeasonInstance (ONLY nextPeriodTime — randomizedNextTime is relative jitter!) & incoming meteor showers.
						//    Skipped on single-world rollback because Asteroid/Starmap entities stayed at live T1!
						var cm = ClusterManager.Instance;
						var world = cm != null ? cm.GetWorld(worldId) : null;
						if (world != null)
						{
							var seasonsSmi = world.GetSMI<GameplaySeasonManager.Instance>();
							if (seasonsSmi?.activeSeasons != null)
							{
								for (int i = 0; i < seasonsSmi.activeSeasons.Count; i++)
								{
									var s = seasonsSmi.activeSeasons[i];
									if (s != null && s.nextPeriodTime > 0f)
									{
										s.nextPeriodTime += deltaCycles;
										shiftedSeasons++;
									}
								}
							}
						}

						// The space scanner counts a shower that is on its way from when its event started.
						var events = GameplayEventManager.Instance != null ? GameplayEventManager.Instance.activeEvents : null;
						for (int i = 0; events != null && i < events.Count; i++)
						{
							var started = events[i];
							if (started != null && started.worldId == worldId)
								started.eventStartTime = (float)WorldTimelineShiftRules.ShiftCycleStamp(started.eventStartTime, deltaSeconds);
						}

						if (ClusterGrid.Instance?.cellContents != null)
						{
							foreach (var list in ClusterGrid.Instance.cellContents.Values)
							{
								if (list == null)
									continue;
								for (int i = 0; i < list.Count; i++)
								{
									var entity = list[i];
									if (entity == null)
										continue;
									var shower = entity.GetSMI<ClusterMapMeteorShower.Instance>();
									if (shower != null && shower.DestinationWorldID == worldId)
									{
										shower.ArrivalTime += deltaF;
										shiftedSeasons++;
									}
									// ClusterMapResourceMeteor also freezes with its destination world; shift ArrivalTime
									// (never Speed, which stays constant over the paused interval).
									var resourceMeteor = entity.GetSMI<ClusterMapResourceMeteor.Instance>();
									if (resourceMeteor != null)
									{
										int destWid = entity.TryGetComponent<ClusterTraveler>(out var rt)
											? rt.GetDestinationWorldID()
											: ClusterUtil.GetAsteroidWorldIdAtLocation(resourceMeteor.Destination);
										if (destWid == worldId)
										{
											resourceMeteor.ArrivalTime += deltaF;
											shiftedSeasons++;
										}
									}
								}
							}
						}
					}
					catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Season/Meteor shift error on w{worldId}: {ex.Message}"); }
				}
			}

			if (doScheduler)
			{
				try
				{
					// 5. GameScheduler (STRICT TWO-PHASE ORDER):
					//    Pass 1: Shift pre-existing live scheduler.entries for targetWorlds by +schedDelta FIRST.
					//    Pass 2: Re-insert _suspendedSchedulerByWorld entries ONCE AFTER Pass 1 so suspended
					//            timers (e.g. Door.Controller.closedelay 0.5s ScheduleGoTo) are NEVER double-shifted!
					var scheduler = GameScheduler.Instance?.GetScheduler();
					if (scheduler != null)
					{
						if (schedDelta > 0.0 && scheduler.entries != null && scheduler.entries.Count > 0)
						{
							var temp = new List<KeyValuePair<double, SchedulerEntry>>(scheduler.entries.Count);
							while (scheduler.entries.Count > 0)
								temp.Add(scheduler.entries.Dequeue());
							int resolveErrors = 0;
							for (int i = 0; i < temp.Count; i++)
							{
								var kv = temp[i];
								double key = kv.Key;
								var entry = kv.Value;
								int entryWid = -1;
								try
								{
									entryWid = TryResolveSchedulerEntryWorldId(entry);
								}
								catch
								{
									resolveErrors++;
								}
								if (entryWid >= 0 && targetWorlds.Contains(entryWid) && !IsCarePackageSchedulerEntry(entry))
								{
									key += schedDelta;
									entry.time += schedDelta;
									shiftedLiveScheduler++;
								}
								scheduler.entries.Enqueue(key, entry);
							}
							if (resolveErrors > 0)
								DebugConsole.LogWarning($"[WorldTimeline] Skipped world-resolve for {resolveErrors} scheduler entries on w{worldId} (all {temp.Count} entries safely preserved).");
						}

						double resumeNow = scheduler.clock != null
							? scheduler.clock.GetTimeAsDouble()
							: (GameClock.Instance != null ? GameClock.Instance.GetTimeAsDouble() : 0.0);

						foreach (int wid in targetWorlds)
						{
							if (_suspendedSchedulerByWorld.TryGetValue(wid, out var held))
							{
								for (int i = 0; i < held.Count; i++)
								{
									var item = held[i];
									if (item.Entry.details == null || item.Entry.details.callback == null)
										continue;
									var shifted = item.Entry;
									shifted.time = WorldTimelineShiftRules.ComputeSuspendedResumeTime(
										item.OriginalTime,
										item.RemainingSeconds,
										item.IsRelativeDelay,
										resumeNow,
										schedDelta,
										IsCarePackageSchedulerEntry(shifted));
									scheduler.entries.Enqueue(shifted.time, shifted);
									resumedSuspendedScheduler++;
								}
								_suspendedSchedulerByWorld.Remove(wid);
							}
						}

						shiftedScheduler = shiftedLiveScheduler + resumedSuspendedScheduler;
					}
				}
				catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Scheduler shift error on w{worldId}: {ex.Message}"); }
			}

			DebugConsole.Log($"[WorldTimeline] Shifted w{worldId} timestamps (persisted={doPersisted}:+{deltaSeconds:F1}s, sched={doScheduler}:+{schedDelta:F1}s, rollback={isRollback}; suits={shiftedSuits}, geysers={shiftedGeysers}, critters={shiftedCritters}, dupes={shiftedDupes}, ops={shiftedOps}, schedEntries={shiftedScheduler}[live={shiftedLiveScheduler},susp={resumedSuspendedScheduler}], seasons={shiftedSeasons}).");
		}

		// ---- High-level User / Network / Offline Actions ---------------------------------------------------

		/// <summary>
		/// Handles Spacebar / SpeedControlScreen.TogglePause when Per-Planet Pause is active.
		/// Returns true if intercepted as a per-planet pause toggle (suppresses vanilla global TogglePause).
		/// </summary>
		public static bool TryInterceptSpacebarToggle()
		{
			if (!IsPerWorldPauseActive || SuppressSpacebarIntercept)
				return false;
			if (SpeedControlScreen_SendSpeedPacketPatch.IsSyncing)
				return false;
			if (QuickCheckpointScreen.IsOpen)
				return true;
			if (MultiplayerSession.IsClient && GameClient.State != Networking.States.ClientState.InGame)
				return false;

			var speed = SpeedControlScreen.Instance;

			// Ctrl+Space executes Global Server Pause (Host only; clients are blocked with toast).
			bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
			if (ctrl)
			{
				if (!MultiplayerSession.IsHost)
				{
					ShowLocalToast("仅房主可以切换全服总暂停（Ctrl+空格）。");
					return true;
				}
				if (speed != null && speed.IsPaused && _autoGlobalPauseFromAllWorlds)
				{
					ShowLocalToast("所有星球均已暂停，请先按空格恢复本星或点击「恢复我全部星球」。");
					return true;
				}
				_autoGlobalPauseFromAllWorlds = false;
				return false;
			}

			// P0-3 (a): In a 0-claimed-home universe (before any player has claimed a planet), allow Space to pass
			// through to GameSpeedSyncer so players on a dedicated server are not deadlocked by per-world pause
			// (listen servers and OP-paused dedicated servers still enforce global pause authority in CmdSetSpeed).
			if (ClaimedHomeCount == 0)
				return false;

			// If the entire server is currently globally paused (e.g. startup/load or manual global pause)
			// and NOT auto-paused solely because all worlds are paused, let Host unpause global first;
			// clients see a toast instead of accidentally unpausing a Host manual global pause.
			if (speed != null && speed.IsPaused && !_autoGlobalPauseFromAllWorlds)
			{
				if (!MultiplayerSession.IsHost)
				{
					ShowLocalToast("当前为全服暂停状态，仅房主可恢复全服运行。");
					return true;
				}
				return false;
			}

			int activeWorld = ClusterManager.Instance != null ? ClusterManager.Instance.activeWorldId : -1;
			activeWorld = PerPlayerOwnership.HomeWorldOf(activeWorld);
			string localKey = PerPlayerOwnership.LocalKey;
			string owner = PerPlayerOwnership.OwnerOfWorld(activeWorld);

			int targetWorld = activeWorld;
			if (!WorldTimelineModel.CanControlWorldPause(localKey, owner, MultiplayerSession.IsHost))
			{
				if (ClusterManager.Instance != null && IsFlyingInterior(ClusterManager.Instance.GetWorld(activeWorld)))
				{
					ShowLocalToast("无法暂停这枚火箭，请由所属玩家操作或先认领出发星球。");
					return true;
				}
				// Fall back to player's own homeworld if they are spectating another player's planet.
				var owned = GetOwnedWorldIds(localKey);
				if (owned.Count > 0)
				{
					targetWorld = owned[0];
				}
				else
				{
					ShowLocalToast("你尚未认领星球，无法单独暂停当前视角星球。");
					return true;
				}
			}

			RequestWorldOp(WorldPauseOpKind.ToggleWorld, targetWorld);
			return true;
		}

		public static void RequestWorldOp(WorldPauseOpKind op, int worldId = -1)
		{
			if (!MultiplayerSession.InActiveSession)
				return;

			if (MultiplayerSession.IsHost)
			{
				ExecuteHostOp(MultiplayerSession.HostUserID, PerPlayerOwnership.LocalKey, Utils.GetLocalPlayerName(), op, worldId, isHost: true);
			}
			else
			{
				PacketSender.SendToHost(new WorldPauseRequestPacket
				{
					SenderId = MultiplayerSession.LocalUserID,
					Op = op,
					WorldId = worldId,
				});
			}
		}

		public static void OnHostReceivedPauseRequest(WorldPauseRequestPacket packet)
		{
			if (!MultiplayerSession.IsHost || packet == null)
				return;

			ulong peerId = NetStats.CurrentRxPeer != 0 ? NetStats.CurrentRxPeer : packet.SenderId;
			if (peerId == 0 || peerId == MultiplayerSession.HostUserID)
			{
				DebugConsole.LogWarning($"[WorldTimeline] Rejected spoofed/invalid pause request from peer={NetStats.CurrentRxPeer}, packetSender={packet.SenderId}.");
				return;
			}
			PlayerIdentityService.TryGetPlayerKey(peerId, out string key);
			string name = Utils.GetPlayerDisplayName(peerId);
			ExecuteHostOp(peerId, key, name, packet.Op, packet.WorldId, isHost: false);
		}

		public static string ExecuteHostOp(ulong requesterConnId, string requesterKey, string requesterName, WorldPauseOpKind op, int worldId, bool isHost)
		{
			var state = WorldTimelineState.Instance;
			if (state == null || !state.IsEnabled)
				return "per-world pause disabled";

			state.EnsureDiscoveredWorldsTracked();
			double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			var model = state.Model;

			switch (op)
			{
				case WorldPauseOpKind.ToggleGlobalPause:
				{
					if (!isHost)
					{
						if (_opRefusalLogLimiter.ShouldEmit((requesterConnId, op, -1), MonotonicClock.Seconds, 5.0, out int sup))
							DebugConsole.LogWarning($"[WorldTimeline] Refused op={op} actor={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} reason=not_host{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(sup)}");
						return "only host can toggle global pause";
					}
					var speed = SpeedControlScreen.Instance;
					if (speed != null && speed.IsPaused && _autoGlobalPauseFromAllWorlds)
					{
						SendToast(requesterConnId, "所有星球均已暂停，请先按空格恢复本星或点击「恢复我全部星球」。");
						return "all worlds paused";
					}
					bool wasPaused = speed != null && speed.IsPaused;
					_autoGlobalPauseFromAllWorlds = false;
					if (speed != null)
					{
						SuppressSpacebarIntercept = true;
						try
						{
							using (DedicatedPauseGuard.AuthorizedScope())
								speed.TogglePause();
						}
						finally { SuppressSpacebarIntercept = false; }
					}
					bool nowPaused = speed != null && speed.IsPaused;
					DebugConsole.Log($"[WorldTimeline] Global pause toggled by={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)}: {wasPaused} -> {nowPaused}");
					state.BroadcastNow();
					WorldTimelineUi.MarkDirty();
					return "global toggled";
				}
				case WorldPauseOpKind.ClaimSecondary:
				{
					var w = ClusterManager.Instance?.GetWorld(worldId);
					if (w == null)
						return "world not found";
					bool ok = model.SecondaryClaims.TryClaim(requesterKey, worldId, IsClaimableHomeWorld(worldId), w.IsModuleInterior, out string reason);
					if (!ok)
					{
						if (_opRefusalLogLimiter.ShouldEmit((requesterConnId, op, worldId), MonotonicClock.Seconds, 5.0, out int sup))
							DebugConsole.Log($"[WorldTimeline] Secondary claim refused: actor={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} w{worldId} reason={reason}{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(sup)}");
						SendToast(requesterConnId, $"无法认领分星：{reason}");
						return $"claim refused: {reason}";
					}
					PerPlayerOwnership.NotifyOwnershipChanged();
					UniverseAuthorityStateV1.Instance?.Model.ClaimExclusiveOutpost(worldId, requesterKey, out _, UniverseAuthorityModel.WorldKeyFor(worldId));
					UniverseAuthorityNetworkBridge.SyncSingleOutpostFromAuthority(worldId);
					UniverseAuthorityNetworkBridge.BroadcastOutpostUpdate(worldId, WireOutpostMembershipOp.SnapshotSync);
					UniverseAuthorityNetworkBridge.OnWorldTopologyOrOwnershipChanged($"分星 w{worldId} 认领状态变更");
					state.BroadcastNow();
					WorldTimelineUi.MarkDirty();
					DebugConsole.Log($"[WorldTimeline] Secondary world claimed: w{worldId} ({PodMailState.WorldName(worldId)}) by={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)}");
					OxySyncChat.AddSystemMessage($"{requesterName} 认领了分星 {PodMailState.WorldName(worldId)}。");
					UniverseLedgerService.OnSecondaryClaimed(worldId, requesterKey);
					return $"claimed secondary w{worldId}";
				}
				case WorldPauseOpKind.ReleaseSecondary:
				{
					// Releasing a claim also resumes the world and any associated paused flying interiors.
					// Wake/resume associated flying interiors BEFORE removing SecondaryClaims so RocketOwner
					// still resolves the releasing owner (otherwise C-origin paused rockets are orphaned frozen!).
					if (LiveWorldSwapService.IsWorldLockedForSwap(worldId))
					{
						SendToast(requesterConnId, "星球回档正在同步，请稍后再放弃此分星。");
						return $"swap syncing w{worldId}";
					}

					// Stage 2A (#106 fix 5): When a member leaves a CoOpOutpost while other member(s) remain,
					// transfer SecondaryClaims to the new PrimaryOwnerKey instead of dropping the world to unclaimed!
					var releaseAuth = UniverseAuthorityStateV1.Instance;
					if (releaseAuth != null && releaseAuth.Model.TryGetOutpost(worldId, out var coopRec) && coopRec != null && coopRec.Mode == OutpostMode.CoOpOutpost)
					{
						if (!releaseAuth.Model.LeaveOutpost(worldId, requesterKey, isHost, out string leaveReason))
						{
							if (_opRefusalLogLimiter.ShouldEmit((requesterConnId, op, worldId), MonotonicClock.Seconds, 5.0, out int sup))
								DebugConsole.Log($"[WorldTimeline] CoOp outpost leave refused: actor={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} w{worldId} reason={leaveReason}{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(sup)}");
							SendToast(requesterConnId, $"无法退出共管哨站：{leaveReason}");
							return "release refused";
						}
						if (coopRec.Mode != OutpostMode.PublicFrontier && !string.IsNullOrEmpty(coopRec.PrimaryOwnerKey))
						{
							model.SecondaryClaims.SetDirect(worldId, coopRec.PrimaryOwnerKey);
							if (!coopRec.IsPaused && model.IsWorldPaused(worldId)
								&& ApplySingleWorldPauseHost(model, worldId, targetPaused: false, WorldPauseReason.Player, now))
							{
								AfterHostPauseMutation(state, model);
							}
							PerPlayerOwnership.NotifyOwnershipChanged();
							UniverseAuthorityNetworkBridge.SyncSingleOutpostFromAuthority(worldId);
							UniverseAuthorityNetworkBridge.BroadcastOutpostUpdate(worldId, WireOutpostMembershipOp.LeaveOutpost);
							UniverseAuthorityNetworkBridge.OnWorldTopologyOrOwnershipChanged($"共管哨站 w{worldId} 成员变更");
							state.BroadcastNow();
							WorldTimelineUi.MarkDirty();
							string wName = PodMailState.WorldName(worldId);
							DebugConsole.Log($"[WorldTimeline] CoOpOutpost member left: w{worldId} ({wName}) by={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} newPrimary={PlayerKey.Abbreviate(coopRec.PrimaryOwnerKey)} mode={coopRec.Mode}");
							OxySyncChat.AddSystemMessage($"{requesterName} 退出了共管哨站 {wName}，由剩余成员继续管理。");
							UniverseLedgerService.OnSecondaryReleased(worldId, requesterKey);
							return $"left coop outpost w{worldId}";
						}
					}

					string previousOwner = PerPlayerOwnership.OwnerOfWorld(worldId);
					int resumedInteriors = 0;
					bool released = FlyingInteriorRules.ExecuteSecondaryRelease(
						model.SecondaryClaims,
						requesterKey,
						worldId,
						isHost,
						CollectFlyingInteriors,
						interiorId =>
						{
							if (model.IsWorldPaused(interiorId)
								&& ApplySingleWorldPauseHost(model, interiorId, targetPaused: false, WorldPauseReason.Offline, now))
							{
								resumedInteriors++;
								DebugConsole.Log($"[WorldTimeline] Rocket interior w{interiorId} ({PodMailState.WorldName(interiorId)}) resumed before releasing secondary w{worldId}.");
							}
						},
						out _,
						out _);
					if (!released)
					{
						if (_opRefusalLogLimiter.ShouldEmit((requesterConnId, op, worldId), MonotonicClock.Seconds, 5.0, out int sup))
							DebugConsole.Log($"[WorldTimeline] Secondary release refused: actor={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} w{worldId} reason=not_owner{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(sup)}");
						SendToast(requesterConnId, "无法放弃此分星（非你所有）。");
						return "release refused";
					}
					// If the secondary world itself was paused, unfreeze it cleanly when released.
					bool unfrozen = false;
					if (model.ResumeWorld(worldId, WorldPauseReason.Player | WorldPauseReason.Offline | WorldPauseReason.Host, now, out double shift))
					{
						unfrozen = true;
						RebuildFastLookupFromModel(model, true);
						SyncNativeConduitFreezeState(worldId);
						ApplyTimeShiftToWorld(worldId, shift);
						ONI_Together.Networking.Synchronization.CellDeltaSyncer.OnWorldUnfrozen(worldId);
						PodMailState.Instance?.DeliverDue("world released");
					}
					if (unfrozen || resumedInteriors > 0)
					{
						RebuildFastLookupFromModel(model, true);
						SyncNativeConduitFreezeState();
						SyncAutoGlobalPauseWhenAllWorldsFrozen(model);
						GameSpeedSyncer.ReevaluateDedicatedSpeed();
					}
					PerPlayerOwnership.NotifyOwnershipChanged();
					UniverseAuthorityStateV1.Instance?.Model.LeaveOutpost(worldId, requesterKey, isHost, out _);
					OutpostCoOpService.HostRemoveWorld(worldId);
					UniverseAuthorityNetworkBridge.BroadcastOutpostUpdate(worldId, WireOutpostMembershipOp.LeaveOutpost);
					UniverseAuthorityNetworkBridge.OnWorldTopologyOrOwnershipChanged($"分星 w{worldId} 已放弃");
					state.BroadcastNow();
					WorldTimelineUi.MarkDirty();
					DebugConsole.Log($"[WorldTimeline] Secondary world released: w{worldId} ({PodMailState.WorldName(worldId)}) by={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} unfrozen={unfrozen} resumedInteriors={resumedInteriors}");
					OxySyncChat.AddSystemMessage($"{requesterName} 放弃了分星 {PodMailState.WorldName(worldId)}。");
					UniverseLedgerService.OnSecondaryReleased(worldId, !string.IsNullOrEmpty(previousOwner) ? previousOwner : requesterKey);
					return $"released secondary w{worldId}";
				}
				case WorldPauseOpKind.PauseAllMine:
				case WorldPauseOpKind.ResumeAllMine:
				{
					var owned = GetOwnedWorldIds(requesterKey);
					if (owned.Count == 0)
					{
						if (_opRefusalLogLimiter.ShouldEmit((requesterConnId, op, -1), MonotonicClock.Seconds, 5.0, out int sup))
							DebugConsole.Log($"[WorldTimeline] Refused op={op} actor={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} reason=no_owned_worlds{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(sup)}");
						SendToast(requesterConnId, "你尚未认领任何星球。");
						return "no owned worlds";
					}
					bool doPause = op == WorldPauseOpKind.PauseAllMine;
					// A player can have paused just a cabin via Space, with no paused planets.
					int planetCount = owned.Count;
					owned.AddRange(FlyingInteriorRules.PauseWith(requesterKey, CollectFlyingInteriors()));
					int changed = 0;
					int blockedSwap = 0;
					int blockedHostLock = 0;
					var batchAuth = UniverseAuthorityStateV1.Instance;
					for (int i = 0; i < owned.Count; i++)
					{
						int targetWid = owned[i];
						if (!doPause && LiveWorldSwapService.IsWorldLockedForSwap(targetWid))
						{
							blockedSwap++;
							continue;
						}
						var flagForWorld = isHost ? WorldPauseReason.Host : WorldPauseReason.Player;
						if (batchAuth != null && batchAuth.Model.TryGetOutpost(targetWid, out var batchOutpost) && batchOutpost != null && batchOutpost.Mode != OutpostMode.PublicFrontier)
						{
							if (doPause)
							{
								if (isHost && !UniverseAuthorityModel.IsOutpostMember(batchOutpost, requesterKey))
									batchAuth.Model.SetLockFlag(targetWid, PauseReasons.HostLock, true);
								else
								{
									batchAuth.Model.ApplyManualPause(targetWid, requesterKey, isHost, System.DateTime.UtcNow.Ticks, out _);
									flagForWorld = WorldPauseReason.Player;
								}
							}
							else
							{
								if (!batchAuth.Model.ApplyManualResume(targetWid, requesterKey, isHost, out _))
								{
									blockedHostLock++;
									continue;
								}
								if (batchOutpost.IsPaused)
									continue;
							}
						}
						if (ApplySingleWorldPauseHost(model, targetWid, doPause, flagForWorld, now))
							changed++;
					}
					AfterHostPauseMutation(state, model);
					if (changed > 0)
						DebugConsole.Log($"[WorldTimeline] Batch transition op={op} by={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} changed={changed}/{owned.Count} worlds=[{string.Join(",", owned)}] autoGlobal={_autoGlobalPauseFromAllWorlds}");
					if (blockedSwap > 0)
						SendToast(requesterConnId, $"有 {blockedSwap} 颗星球正在热回档同步中，完成后再按空格恢复运行。");
					else if (blockedHostLock > 0)
						SendToast(requesterConnId, $"有 {blockedHostLock} 颗共管哨站正由房主锁定暂停，无法批量恢复。");
					else
						SendToast(requesterConnId, doPause ? $"已暂停你的全部 {planetCount} 颗星球。" : $"已恢复你的全部 {planetCount} 颗星球。");
					return $"{op} changed={changed}/{owned.Count} blockedSwap={blockedSwap} blockedHostLock={blockedHostLock}";
				}
				case WorldPauseOpKind.ToggleWorld:
				case WorldPauseOpKind.PauseWorld:
				case WorldPauseOpKind.ResumeWorld:
				{
					int resolvedWorld = PerPlayerOwnership.HomeWorldOf(worldId);
					string owner = PerPlayerOwnership.OwnerOfWorld(resolvedWorld);
					var auth = UniverseAuthorityStateV1.Instance;
					bool canControl = WorldTimelineModel.CanControlWorldPause(requesterKey, owner, isHost)
						|| (auth != null && auth.Model.CanControlOutpostPause(resolvedWorld, requesterKey, isHost));
					if (!canControl)
					{
						if (_opRefusalLogLimiter.ShouldEmit((requesterConnId, op, resolvedWorld), MonotonicClock.Seconds, 5.0, out int sup))
							DebugConsole.Log($"[WorldTimeline] Pause op refused: actor={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} op={op} w{resolvedWorld} owner={(string.IsNullOrEmpty(owner) ? "unowned" : PlayerKey.Abbreviate(owner))} reason=not_owner{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(sup)}");
						SendToast(requesterConnId, "只能暂停/恢复自己所属或共管的星球。");
						return $"forbidden w{resolvedWorld}";
					}
					bool currentlyPaused = model.IsWorldPaused(resolvedWorld);
					bool targetPaused = op == WorldPauseOpKind.ToggleWorld ? !currentlyPaused : op == WorldPauseOpKind.PauseWorld;
					if (!targetPaused && LiveWorldSwapService.IsWorldLockedForSwap(resolvedWorld))
					{
						SendToast(requesterConnId, "星球热回档正在同步完成中，完成后即可按空格恢复运行。");
						return $"swap syncing w{resolvedWorld}";
					}
					var reasonFlag = isHost && !string.Equals(requesterKey, owner, StringComparison.Ordinal)
						? WorldPauseReason.Host
						: WorldPauseReason.Player;
					if (auth != null && auth.Model.TryGetOutpost(resolvedWorld, out var outpost) && outpost != null && outpost.Mode != OutpostMode.PublicFrontier)
					{
						if (targetPaused)
						{
							if (reasonFlag == WorldPauseReason.Host && !UniverseAuthorityModel.IsOutpostMember(outpost, requesterKey))
								auth.Model.SetLockFlag(resolvedWorld, PauseReasons.HostLock, true);
							else
							{
								auth.Model.ApplyManualPause(resolvedWorld, requesterKey, isHost, System.DateTime.UtcNow.Ticks, out _);
								reasonFlag = WorldPauseReason.Player;
							}
						}
						else
						{
							if (!auth.Model.ApplyManualResume(resolvedWorld, requesterKey, isHost, out string authErr))
							{
								SendToast(requesterConnId, authErr);
								return $"blocked w{resolvedWorld}";
							}
							if (outpost.IsPaused)
							{
								SendToast(requesterConnId, "该星球仍有其他锁定暂停条件未解除。");
								return $"locked w{resolvedWorld}";
							}
						}
					}
					bool changed = ApplySingleWorldPauseHost(model, resolvedWorld, targetPaused, reasonFlag, now);
					AfterHostPauseMutation(state, model);

					string wName = PodMailState.WorldName(resolvedWorld);
					string msg = targetPaused
						? $"已暂停星球「{wName}」（其他星球与全局时钟继续运行）"
						: $"已恢复星球「{wName}」运行";
					SendToast(requesterConnId, msg);
					if (changed)
						DebugConsole.Log($"[WorldTimeline] State transition w{resolvedWorld} ({wName}): paused {currentlyPaused} -> {targetPaused} by={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} flag={reasonFlag} autoGlobal={_autoGlobalPauseFromAllWorlds}");
					return $"w{resolvedWorld} paused={targetPaused}";
				}
				default:
					return "unknown op";
			}
		}

		private static bool IsCoOpOutpostWorld(int worldId)
		{
			var auth = UniverseAuthorityStateV1.Instance;
			return auth != null && auth.Model.TryGetOutpost(worldId, out var rec) && rec != null && rec.Mode == OutpostMode.CoOpOutpost;
		}

		private static bool ApplySingleWorldPauseHost(WorldTimelineModel model, int worldId, bool targetPaused, WorldPauseReason flag, double now)
		{
			bool isCoOpOutpost = IsCoOpOutpostWorld(worldId);
			if (targetPaused)
			{
				bool newlyPaused = model.PauseWorld(worldId, flag, now, now);
				if (newlyPaused)
				{
					ONI_Together.Networking.Synchronization.CellDeltaSyncer.OnWorldFrozen(worldId);
					if ((flag & WorldPauseReason.Offline) == 0 && !isCoOpOutpost)
					{
						var pausedWc = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(worldId) : null;
						if (pausedWc == null || !pausedWc.IsModuleInterior)
							PauseFlyingInteriorsOf(model, PerPlayerOwnership.OwnerOfWorld(worldId), flag, now);
					}
				}
				return newlyPaused;
			}
			else
			{
				// Manual resume clears Player + Offline + Host flags on that world.
				if (model.ResumeWorld(worldId, WorldPauseReason.Player | WorldPauseReason.Offline | WorldPauseReason.Host, now, out double shift))
				{
					RebuildFastLookupFromModel(model, true);
					SyncNativeConduitFreezeState();
					ApplyTimeShiftToWorld(worldId, shift);
					ONI_Together.Networking.Synchronization.CellDeltaSyncer.OnWorldUnfrozen(worldId);
					// Deliver any PodMail shipments that arrived while this world was frozen!
					PodMailState.Instance?.DeliverDue("world resumed");
					// Stage 2A (#106 fix 2c): Never cascade CoOpOutpost resume to primary owner's flying rockets
					// (otherwise teammate B resuming a CoOpOutpost would unfreeze offline player A's flying rocket!).
					if (!isCoOpOutpost)
					{
						var resumed = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(worldId) : null;
						if (resumed == null || !resumed.IsModuleInterior) // an interior wakes no others
							ResumeInteriorsOf(model, worldId, PerPlayerOwnership.OwnerOfWorld(worldId), now);
					}
					return true;
				}
				return false;
			}
		}

		private static void AfterHostPauseMutation(WorldTimelineState state, WorldTimelineModel model)
		{
			RebuildFastLookupFromModel(model, true);
			SyncNativeConduitFreezeState();
			SyncAutoGlobalPauseWhenAllWorldsFrozen(model);
			GameSpeedSyncer.ReevaluateDedicatedSpeed();
			state.BroadcastNow();
			WorldTimelineUi.MarkDirty();
		}

		/// <summary>
		/// Called when Dedicated Server starts hosting a loaded world: applies Cold Boot offline-freeze
		/// (unless this load was a Hot Reload / Single-World Rollback / QuickSL transition) and syncs
		/// global pause + adaptive 12/64 FPS sleep.
		/// </summary>
		public static void OnDedicatedServerStarted()
		{
			if (!MultiplayerSession.IsDedicatedServer)
				return;
			var state = WorldTimelineState.Instance;
			if (state == null || !state.IsEnabled)
			{
				PollDedicatedIdleCheck();
				return;
			}

			state.EnsureDiscoveredWorldsTracked();
			EnsureDedicatedColdBootApplied(state.Model);
			RebuildFastLookupFromModel(state.Model, true);
			SyncNativeConduitFreezeState();
			SyncAutoGlobalPauseWhenAllWorldsFrozen(state.Model);
			state.BroadcastNow();
		}

		/// <summary>
		/// Idempotently freezes all claimed homes (and claimed secondary worlds) with <see cref="WorldPauseReason.Offline"/>
		/// on a Cold Boot. Skips freezing on Hot Reload / Single-World Rollback / QuickSL so online players stay running.
		/// </summary>
		public static void EnsureDedicatedColdBootApplied(WorldTimelineModel model)
		{
			if (_coldBootAppliedForCurrentLoad || model == null || !MultiplayerSession.IsDedicatedServer)
				return;

			var state = WorldTimelineState.Instance;
			if (state == null || !state.IsEnabled)
				return;

			_coldBootAppliedForCurrentLoad = true;
			bool wasHotReload = _isHotReloadTransition;
			_isHotReloadTransition = false;

			CollectClaimedWorldIds(model, out var claimedHomes, out var claimedSecondaries);
			// Nobody is here yet: a rocket in flight between the players' planets waits for its owner like the planets do.
			foreach (var interior in CollectFlyingInteriors())
			{
				if (interior.HasOwner)
					claimedSecondaries.Add(interior.WorldId);
			}
			var freezeTargets = DedicatedTimelinePolicy.ComputeColdBootFreezeTargets(
				claimedHomes,
				claimedSecondaries,
				isDedicatedServer: true,
				isHotReloadTransition: wasHotReload);

			if (freezeTargets.Count > 0)
			{
				double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
				var newlyPaused = model.FreezePlayerOffline(freezeTargets, now, now);
				RebuildFastLookupFromModel(model, true);
				SyncNativeConduitFreezeState();
				state.MarkDirty();
				DebugConsole.Log($"[WorldTimeline] Dedicated Cold Boot froze {freezeTargets.Count} claimed world(s) with Offline (newlyPaused={newlyPaused.Count}).");
			}
			else if (wasHotReload)
			{
				DebugConsole.Log("[WorldTimeline] Dedicated Hot Reload transition preserved online players' running state.");
			}
		}

		/// <summary>Raises dedicated frame rate to ActiveFrameRate immediately while a transient operational hold or transfer is running.</summary>
		public static void WakeDedicatedForOperationalHold()
		{
			if (!MultiplayerSession.IsDedicatedServer)
				return;
			ApplyDedicatedFrameRate(DedicatedServerConfig.Current.ActiveFrameRate, wakeSleep: true);
		}

		/// <summary>1 Hz check on Dedicated Server so a landing rocket transitions back to 12 FPS idle sleep.</summary>
		public static void PollDedicatedIdleCheck()
		{
			if (!MultiplayerSession.IsDedicatedServer || !MultiplayerSession.IsHostInSession)
				return;
			var state = WorldTimelineState.Instance;
			if (state != null && state.IsEnabled)
			{
				SyncAutoGlobalPauseWhenAllWorldsFrozen(state.Model);
				return;
			}

			// Classic non-Shared-Universe fallback: still apply Idle/Active FPS caps based on pause state.
			var cfg = DedicatedServerConfig.Current;
			bool paused = SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused;
			bool busyJoining = MultiplayerPauseHold.HasTransientOperationalHold
				|| ONI_Together.Networking.Packets.World.SaveFileRequestPacket.IsSnapshotInProgress
				|| JoinReplayManager.HasActiveSessions
				|| (NetworkConfig.TransportServer?.HasPendingLoadingClients() ?? false);
			ApplyDedicatedFrameRate((paused && !busyJoining) ? cfg.IdleFrameRate : cfg.ActiveFrameRate, wakeSleep: busyJoining);
		}

		/// <summary>OP <c>/pause</c> / <c>/unpause</c> global pause control.</summary>
		public static void SetManualGlobalPauseByOp(bool paused)
		{
			if (!MultiplayerSession.IsHost)
				return;

			bool prev = _manualGlobalPauseByOp;
			_manualGlobalPauseByOp = paused;
			var speed = SpeedControlScreen.Instance;
			var state = WorldTimelineState.Instance;
			if (paused)
			{
				_autoGlobalPauseFromAllWorlds = false;
				if (speed != null && !speed.IsPaused)
				{
					SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = true;
					try
					{
						using (DedicatedPauseGuard.AuthorizedScope())
							speed.Pause(false);
					}
					finally { SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = false; }
				}
				ApplyDedicatedFrameRate(DedicatedServerConfig.Current.IdleFrameRate, wakeSleep: false);
				GameSpeedSyncer.Instance?.ApplyHostSpeed(GameSpeedSyncer.SpeedState.Paused);
				state?.BroadcastNow();
				if (prev != paused)
					DebugConsole.Log($"[WorldTimeline] Manual global pause by OP: {prev} -> true (speedPaused={speed?.IsPaused ?? false}, targetFps={_currentTargetFrameRate})");
				return;
			}

			_manualGlobalPauseByClient = false;
			if (state != null && state.IsEnabled)
			{
				SyncAutoGlobalPauseWhenAllWorldsFrozen(state.Model);
				state.BroadcastNow();
			}
			else if (speed != null && speed.IsPaused && !MultiplayerPauseHold.HasTransientOperationalHold)
			{
				SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = true;
				try
				{
					int guard = 0;
					while (speed.IsPaused && guard++ < DedicatedTimelinePolicy.MaxDrainUnpauseSteps)
						speed.Unpause(false);
				}
				finally { SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = false; }
				ApplyDedicatedFrameRate(DedicatedServerConfig.Current.ActiveFrameRate, wakeSleep: true);
				GameSpeedSyncer.ReevaluateDedicatedSpeed(forceBroadcast: true);
			}
			if (prev != paused)
				DebugConsole.Log($"[WorldTimeline] Manual global pause by OP: {prev} -> false (speedPaused={speed?.IsPaused ?? false}, autoGlobal={_autoGlobalPauseFromAllWorlds}, targetFps={_currentTargetFrameRate})");
		}

		/// <summary>
		/// OP <c>/unpause all</c>: clears pause flags on all paused worlds, except the ones a live rollback still holds
		/// (<paramref name="locked"/>).
		/// </summary>
		public static int ResumeAllPausedWorldsForOp(out List<int> locked)
		{
			locked = new List<int>();
			var state = WorldTimelineState.Instance;
			if (!MultiplayerSession.IsHost || state == null || !state.IsEnabled)
				return 0;

			double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			var pausedIds = WorldTimelineModel.ResumableWorlds(state.Model.GetPausedWorldIds(), LiveWorldSwapService.IsWorldLockedForSwap, out locked);
			int resumed = 0;
			for (int i = 0; i < pausedIds.Count; i++)
			{
				// A rocket interior may already fly on together with its owner's planet.
				if (ApplySingleWorldPauseHost(state.Model, pausedIds[i], targetPaused: false, WorldPauseReason.Host, now)
					|| !state.Model.IsWorldPaused(pausedIds[i]))
					resumed++;
			}
			if (resumed > 0)
			{
				AfterHostPauseMutation(state, state.Model);
				DebugConsole.Log($"[WorldTimeline] OP resumed all paused worlds: resumed={resumed}/{pausedIds.Count} worlds=[{string.Join(",", pausedIds)}] lockedForSwap=[{string.Join(",", locked)}]");
			}
			return resumed;
		}

		/// <summary>
		/// HOST: the session ends and the colony goes on without it. Nothing holds a planet then, so every paused one is resumed
		/// properly first: its time stamps move past the pause and its waiting timers go back to the scheduler, before
		/// <see cref="ResetRuntimeCaches"/> forgets them.
		/// </summary>
		public static void ResumeAllBeforeSessionEnds()
		{
			var state = WorldTimelineState.Instance;
			if (!MultiplayerSession.IsHost || state == null || !HasAnyPausedWorld || GameClock.Instance == null)
				return;
			try
			{
				double now = GameClock.Instance.GetTime();
				var pausedIds = state.Model.GetPausedWorldIds();
				for (int i = 0; i < pausedIds.Count; i++)
					ApplySingleWorldPauseHost(state.Model, pausedIds[i], targetPaused: false, WorldPauseReason.Host, now);
				DebugConsole.Log($"[WorldTimeline] Session ends in the running game: resumed paused world(s) [{string.Join(",", pausedIds)}].");
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[WorldTimeline] Resuming paused worlds at the end of the session failed: {ex.Message}");
			}
		}

		private static void CollectClaimedWorldIds(WorldTimelineModel model, out List<int> claimedHomes, out List<int> claimedSecondaries)
		{
			claimedHomes = new List<int>();
			claimedSecondaries = new List<int>();

			var claims = SharedUniverseState.Instance?.Model.Claims;
			if (claims != null)
			{
				foreach (var kv in claims.GetClaims())
				{
					if (kv.Key >= 0)
						claimedHomes.Add(kv.Key);
				}
			}

			if (model != null)
			{
				foreach (var kv in model.SecondaryClaims.GetAll())
				{
					if (kv.Key >= 0)
						claimedSecondaries.Add(kv.Key);
				}
			}

			var auth = UniverseAuthorityStateV1.Instance;
			if (auth != null)
			{
				foreach (var kv in auth.Model.Outposts)
				{
					if (kv.Key >= 0 && kv.Value.Mode != OutpostMode.PublicFrontier && !claimedSecondaries.Contains(kv.Key))
						claimedSecondaries.Add(kv.Key);
				}
			}
		}

		private static void ApplyDedicatedFrameRate(int targetFps, bool wakeSleep)
		{
			if (!MultiplayerSession.IsDedicatedServer)
				return;

			int clamped = Math.Max(1, targetFps);
			int prev = _currentTargetFrameRate;
			if (_currentTargetFrameRate != clamped || Application.targetFrameRate != clamped)
			{
				QualitySettings.vSyncCount = 0;
				Application.targetFrameRate = clamped;
				_currentTargetFrameRate = clamped;
				if (prev != clamped)
					DebugConsole.Log($"[WorldTimeline] Dedicated targetFps changed: {prev} -> {clamped} (wakeSleep={wakeSleep}, autoGlobalPaused={_autoGlobalPauseFromAllWorlds}, manualOpPause={_manualGlobalPauseByOp})");
			}
			if (wakeSleep)
				MoonoDedicatedBridge.WakeFrameSleep();
		}

		/// <summary>
		/// Guards ONI's SimMessages.NewGameFrame assertion (<c>activeRegions.Count &gt; 0</c>) and
		/// implements Dedicated Server P0-1 (A3 unclaimed-world rule, cold-boot deadlock fix,
		/// clean stacked-pause drain, and adaptive 12/64 FPS sleep/wake).
		/// </summary>
		public static void SyncAutoGlobalPauseWhenAllWorldsFrozen(WorldTimelineModel model)
		{
			if (!MultiplayerSession.IsHost || model == null)
				return;
			var cm = ClusterManager.Instance;
			var speed = SpeedControlScreen.Instance;
			if (cm == null || speed == null || cm.WorldContainers == null)
				return;

			var discovered = new List<int>(cm.WorldContainers.Count);
			bool hasFlyingRocketInterior = false;
			for (int i = 0; i < cm.WorldContainers.Count; i++)
			{
				var w = cm.WorldContainers[i];
				if (w == null || !w.IsDiscovered)
					continue;
				if (w.IsModuleInterior)
				{
					// One that is frozen with its owner's planets keeps nothing awake.
					if (IsFlyingInterior(w) && !model.IsWorldPaused(w.id))
						hasFlyingRocketInterior = true;
					continue;
				}
				discovered.Add(w.id);
			}

			bool dedicated = MultiplayerSession.IsDedicatedServer;
			CollectClaimedWorldIds(model, out var claimedHomes, out var claimedSecondaries);
			int readyRemotePlayers = MultiplayerSession.ReadyRemotePlayerCount;
			if (claimedHomes.Count > 0 || claimedSecondaries.Count > 0 || readyRemotePlayers <= 0)
				_manualGlobalPauseByClient = false;

			bool allFrozen = DedicatedTimelinePolicy.IsAllFrozen(
				model,
				discovered,
				claimedHomes,
				claimedSecondaries,
				hasFlyingRocketInterior,
				dedicated,
				readyRemotePlayers);

			var cfg = DedicatedServerConfig.Current;
			var decision = DedicatedTimelinePolicy.EvaluateGlobalPauseTransition(
				allFrozen: allFrozen,
				currentlyAutoGlobalPaused: _autoGlobalPauseFromAllWorlds,
				speedCurrentlyPaused: speed.IsPaused,
				hasTransientOperationalHold: MultiplayerPauseHold.HasTransientOperationalHold,
				manualGlobalPauseByOp: _manualGlobalPauseByOp,
				isDedicatedServer: dedicated,
				activeFrameRate: cfg.ActiveFrameRate,
				idleFrameRate: cfg.IdleFrameRate,
				manualGlobalPauseByClient: _manualGlobalPauseByClient);

			bool autoFlagChanged = _autoGlobalPauseFromAllWorlds != decision.NextAutoGlobalPauseFromAllWorlds;
			_autoGlobalPauseFromAllWorlds = decision.NextAutoGlobalPauseFromAllWorlds;

			if (decision.Transition == GlobalPauseTransition.EngageAutoPause)
			{
				SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = true;
				try
				{
					using (DedicatedPauseGuard.AuthorizedScope())
						speed.Pause(false);
				}
				finally { SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = false; }
				GameSpeedSyncer.Instance?.ApplyHostSpeed(GameSpeedSyncer.SpeedState.Paused);
				DebugConsole.Log($"[WorldTimeline] All active worlds frozen -> auto-engaged global sim pause (dedicated={dedicated}, targetFps={decision.TargetFrameRate}).");
			}
			else if (decision.Transition == GlobalPauseTransition.ReleaseAutoPauseAndDrain)
			{
				SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = true;
				try
				{
					int guard = 0;
					while (speed.IsPaused && guard++ < DedicatedTimelinePolicy.MaxDrainUnpauseSteps)
						speed.Unpause(false);
				}
				finally { SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = false; }

				ApplyDedicatedFrameRate(decision.TargetFrameRate, decision.ShouldWakeFrameSleep);
				if (dedicated)
					GameSpeedSyncer.ReevaluateDedicatedSpeed(forceBroadcast: true);
				else
					GameSpeedSyncer.Instance?.ApplyHostSpeed((GameSpeedSyncer.SpeedState)speed.GetSpeed());

				DebugConsole.Log($"[WorldTimeline] At least one world resumed -> drained global pause and woke sim (dedicated={dedicated}, targetFps={decision.TargetFrameRate}).");
				return;
			}

			if (dedicated)
			{
				bool busyJoining = ONI_Together.Networking.Packets.World.SaveFileRequestPacket.IsSnapshotInProgress
					|| JoinReplayManager.HasActiveSessions
					|| (NetworkConfig.TransportServer?.HasPendingLoadingClients() ?? false);
				int effectiveTargetFps = (decision.AllFrozen && busyJoining) ? cfg.ActiveFrameRate : decision.TargetFrameRate;
				bool shouldWake = decision.ShouldWakeFrameSleep || (decision.AllFrozen && busyJoining);
				ApplyDedicatedFrameRate(effectiveTargetFps, shouldWake);
				if (autoFlagChanged && decision.AllFrozen)
				{
					WorldTimelineState.Instance?.MarkDirty();
					DebugConsole.Log($"[WorldTimeline] Cold-boot/all-frozen latch set _autoGlobalPauseFromAllWorlds=true (targetFps={effectiveTargetFps}).");
				}
			}
		}

		/// <summary>
		/// Stage 2B hook for <see cref="OutpostCoOpService.ApplyOutpostManualPause"/>: sets or clears
		/// Manual pause on a CoOpOutpost without cascading to offline owner's flying rockets and while preserving HostLock/SwapLock.
		/// </summary>
		internal static void ApplyCoOpOutpostPauseFromService(int worldId, bool paused, string actorKey)
		{
			var state = WorldTimelineState.Instance;
			if (!MultiplayerSession.IsHost || state == null || !state.IsEnabled || worldId < 0)
				return;
			double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			var auth = UniverseAuthorityStateV1.Instance;
			if (paused)
			{
				auth?.Model.ApplyManualPause(worldId, actorKey, isHost: false, System.DateTime.UtcNow.Ticks, out _);
				if (ApplySingleWorldPauseHost(state.Model, worldId, targetPaused: true, WorldPauseReason.Player, now))
					AfterHostPauseMutation(state, state.Model);
			}
			else
			{
				if (LiveWorldSwapService.IsWorldLockedForSwap(worldId))
					return;
				if (auth != null && auth.Model.TryGetOutpost(worldId, out var rec) && rec != null)
				{
					rec.PauseFlags &= ~PauseReasons.Manual;
					rec.ManualPauseActorKey = string.Empty;
					rec.ManualPauseLeaseExpiresUtcTicks = 0L;
					if (rec.IsPaused)
						return; // HostLock / SwapLock / AllMembersOffline still holds this world paused!
				}
				if (state.Model.IsWorldPaused(worldId)
					&& ApplySingleWorldPauseHost(state.Model, worldId, targetPaused: false, WorldPauseReason.Player, now))
				{
					AfterHostPauseMutation(state, state.Model);
				}
			}
		}

		/// <summary>
		/// Stage 2A B3: Called when 5-minute manual pause leases on one or more <c>CoOpOutpost</c> worlds expire.
		/// Resumes any expired world that has no remaining pause flags (<c>AllMembersOffline</c>/<c>HostLock</c>/<c>SwapLock</c>).
		/// </summary>
		internal static void OnCoOpManualPauseLeasesExpired(List<int> expiredWorldIds)
		{
			var state = WorldTimelineState.Instance;
			var auth = UniverseAuthorityStateV1.Instance;
			if (!MultiplayerSession.IsHost || state == null || !state.IsEnabled || expiredWorldIds == null || expiredWorldIds.Count == 0)
				return;

			double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			int resumed = 0;
			for (int i = 0; i < expiredWorldIds.Count; i++)
			{
				int wid = expiredWorldIds[i];
				if (LiveWorldSwapService.IsWorldLockedForSwap(wid))
					continue;
				if (auth != null && auth.Model.TryGetOutpost(wid, out var rec) && rec != null && rec.IsPaused)
					continue;
				if (state.Model.IsWorldPaused(wid)
					&& ApplySingleWorldPauseHost(state.Model, wid, targetPaused: false, WorldPauseReason.Player, now))
				{
					resumed++;
					string wName = PodMailState.WorldName(wid);
					DebugConsole.Log($"[WorldTimeline] CoOpOutpost w{wid} ({wName}) manual pause lease expired; resumed.");
					try { OxySyncChat.AddSystemMessage($"共管哨站「{wName}」的 5 分钟手动暂停租约已到期，已自动恢复运行。"); }
					catch { }
				}
			}
			if (resumed > 0)
				AfterHostPauseMutation(state, state.Model);
		}

		/// <summary>
		/// HOST: called when a remote player disconnects mid-game.
		/// In Per-Planet Pause mode, freezes ONLY that player's owned planets instead of pausing the entire server!
		/// Returns true if handled via per-planet offline freeze (so caller skips global PauseSimOnPlayerLeft).
		/// </summary>
		public static bool TryFreezeDisconnectedPlayer(string playerKey, string playerName)
		{
			var state = WorldTimelineState.Instance;
			if (!MultiplayerSession.IsHost || state == null || !state.IsEnabled)
				return false;

			string who = string.IsNullOrWhiteSpace(playerName) ? "玩家" : playerName.Trim();
			var owned = GetOwnedWorldIds(playerKey);

			// Stage 2A B3: CoOpOutpost stays running while ANY member remains online; if the disconnecting
			// player held the 5-min manual pause lease while teammates are online, release that lease immediately!
			var auth = UniverseAuthorityStateV1.Instance;
			if (auth != null)
			{
				var coopDelta = auth.OnPlayerDisconnectedHost(playerKey);
				for (int i = owned.Count - 1; i >= 0; i--)
				{
					int wid = owned[i];
					if (auth.Model.TryGetOutpost(wid, out var rec) && rec != null && rec.Mode == OutpostMode.CoOpOutpost
						&& (rec.PauseFlags & PauseReasons.AllMembersOffline) == 0)
					{
						owned.RemoveAt(i);
					}
				}
				if (coopDelta.ManualLeaseReleasedWorldIds.Count > 0)
				{
					double leaseNow = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
					for (int i = 0; i < coopDelta.ManualLeaseReleasedWorldIds.Count; i++)
					{
						int wid = coopDelta.ManualLeaseReleasedWorldIds[i];
						// Preserve HostLock / SwapLock / any remaining PauseReasons flag when releasing Manual lease!
						if (auth.Model.TryGetOutpost(wid, out var rec) && rec != null && rec.IsPaused)
							continue;
						if (!LiveWorldSwapService.IsWorldLockedForSwap(wid) && state.Model.IsWorldPaused(wid))
							ApplySingleWorldPauseHost(state.Model, wid, targetPaused: false, WorldPauseReason.Player, leaseNow);
					}
					AfterHostPauseMutation(state, state.Model);
				}
			}

			// The rockets of this player that are under way stop too: with the home frozen they could not land, and their crew
			// would use up its air and food with nobody there to help.
			int planets = owned.Count;
			owned.AddRange(FlyingInteriorRules.FreezeWith(playerKey, CollectFlyingInteriors()));
			if (owned.Count == 0)
			{
				DebugConsole.Log($"[WorldTimeline] Player '{who}' ({playerKey}) disconnected with no owned worlds; re-evaluating idle/speed.");
				SyncAutoGlobalPauseWhenAllWorldsFrozen(state.Model);
				GameSpeedSyncer.ReevaluateDedicatedSpeed();
				UniverseLedgerService.OnPlayerDisconnected(playerKey, who, owned);
				return true;
			}

			double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			var newlyPaused = state.Model.FreezePlayerOffline(owned, now, now);
			for (int i = 0; i < newlyPaused.Count; i++)
				ONI_Together.Networking.Synchronization.CellDeltaSyncer.OnWorldFrozen(newlyPaused[i]);
			AfterHostPauseMutation(state, state.Model);

			var names = new List<string>(owned.Count);
			for (int i = 0; i < owned.Count; i++)
				names.Add(PodMailState.WorldName(owned[i]));

			string what = owned.Count > planets ? "星球和飞行中的火箭" : "星球";
			string msg = $"玩家 {who} 已离线，已自动冻结其{what}（{string.Join("、", names)}），其他星球继续运行。";
			var worlds = ClusterManager.Instance?.WorldContainers;
			if (worlds != null)
				foreach (var cabin in worlds)
				{
					if (cabin == null || !cabin.IsModuleInterior || IsFlyingInterior(cabin) || owned.Contains(cabin.ParentWorldId)) continue;
					if (!string.Equals(RocketOwner(cabin), playerKey, StringComparison.Ordinal)) continue;
					msg += $" 火箭「{PodMailState.WorldName(cabin.id)}」随停靠星球运行，如需离线保护请先返航或认领该星球。";
				}
			DebugConsole.Log($"[WorldTimeline] {msg} (newlyPaused={newlyPaused.Count})");
			try { OxySyncChat.AddSystemMessage(msg); }
			catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Offline freeze chat failed: {ex.Message}"); }
			UniverseLedgerService.OnPlayerDisconnected(playerKey, who, owned);
			return true;
		}

		public static void SendToast(ulong connId, string text)
		{
			if (string.IsNullOrEmpty(text))
				return;
			if (!MultiplayerSession.IsHost || connId == MultiplayerSession.HostUserID)
			{
				ShowLocalToast(text);
				return;
			}
			try
			{
				PacketSender.SendToPlayer(connId, new WorldTimelineNoticePacket { Message = text });
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[WorldTimeline] SendToast failed: {ex.Message}");
			}
		}

		public static void ShowLocalToast(string text)
		{
			if (string.IsNullOrEmpty(text))
				return;
			try
			{
				OxySyncChat.AddSystemMessage(text);
			}
			catch
			{
				DebugConsole.Log($"[WorldTimeline] {text}");
			}
		}

		// ---- TestHarness: worldpause [status|pause W|resume W|toggle W|claim W|release W|pauseall|resumeall|offline KEY] ----

		public static string Command(string[] a, Func<string, object, string> writeJson)
		{
			string sub = a.Length > 1 ? a[1].ToLowerInvariant() : "status";
			var state = WorldTimelineState.Instance;
			if (state == null)
				return "no WorldTimelineState";

			switch (sub)
			{
				case "status":
				{
					var entries = state.Model.GetAllEntries();
					var sb = new StringBuilder();
					sb.Append($"enabled={state.IsEnabled} active={IsPerWorldPauseActive} anyPaused={HasAnyPausedWorld} autoGlobal={_autoGlobalPauseFromAllWorlds} worlds=[");
					for (int i = 0; i < entries.Count; i++)
					{
						if (i > 0) sb.Append(',');
						var e = entries[i];
						sb.Append(string.Format(CultureInfo.InvariantCulture, "w{0}:p={1}({2})/t={3:F1}/c={4}.{5:D2}",
							e.WorldId, e.IsPaused, e.PauseReason, e.ActiveSeconds, e.ActiveCycle, e.ActiveCyclePercent));
					}
					sb.Append(']');
					return sb.ToString();
				}
				case "pause":
				case "resume":
				case "toggle":
				case "claim":
				case "release":
				{
					int wid = a.Length > 2 && int.TryParse(a[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
						? parsed
						: (ClusterManager.Instance != null ? ClusterManager.Instance.activeWorldId : 0);
					var op = sub switch
					{
						"pause" => WorldPauseOpKind.PauseWorld,
						"resume" => WorldPauseOpKind.ResumeWorld,
						"claim" => WorldPauseOpKind.ClaimSecondary,
						"release" => WorldPauseOpKind.ReleaseSecondary,
						_ => WorldPauseOpKind.ToggleWorld,
					};
					RequestWorldOp(op, wid);
					return $"requested {op} w{wid} pausedNow={IsWorldPaused(wid)}";
				}
				case "pauseall":
					RequestWorldOp(WorldPauseOpKind.PauseAllMine, -1);
					return "requested PauseAllMine";
				case "resumeall":
					RequestWorldOp(WorldPauseOpKind.ResumeAllMine, -1);
					return "requested ResumeAllMine";
				case "global":
					RequestWorldOp(WorldPauseOpKind.ToggleGlobalPause, -1);
					return $"requested ToggleGlobalPause globalPaused={(SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused)}";
				case "probe":
					return HandleProbeCommand(a);
				default:
					return "usage: worldpause [status|pause W|resume W|toggle W|claim W|release W|pauseall|resumeall|global|probe setup|check|rebuild]";
			}
		}

		private static string HandleProbeCommand(string[] a)
		{
			string action = a.Length > 2 ? a[2].ToLowerInvariant() : "check";
			int wid = a.Length > 3 && int.TryParse(a[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedWid) ? parsedWid : 0;

			if (action == "rebuild")
			{
				Game.Instance?.liquidConduitSystem?.ForceRebuildNetworks();
				Game.Instance?.liquidConduitSystem?.Update();
				Game.Instance?.gasConduitSystem?.ForceRebuildNetworks();
				Game.Instance?.gasConduitSystem?.Update();
				return "rebuilt liquid+gas conduit connections";
			}

			if (action == "setup")
			{
				var dupes = global::Components.LiveMinionIdentities.GetWorldItems(wid);
				if (dupes == null || dupes.Count == 0)
					return $"probe setup failed: no live dupes on w{wid}";
				var dupe = dupes[0];
				int baseCell = Grid.PosToCell(dupe.transform.GetPosition());
				int pipeCell = baseCell;
				if (!Grid.IsValidCell(pipeCell))
					return $"probe setup failed: invalid cell on w{wid}";

				// 1. Build 2-cell connected liquid pipe segment and inject 10kg @ 340K Water.
				var def = Assets.GetBuildingDef("LiquidConduit");
				if (def != null)
				{
					int c2 = Grid.CellRight(pipeCell);
					var mat = new List<Tag> { SimHashes.IgneousRock.CreateTag() };
					if (Grid.Objects[pipeCell, (int)ObjectLayer.LiquidConduit] == null)
						def.Build(pipeCell, Orientation.Neutral, null, mat, 293.15f, playsound: false, GameClock.Instance.GetTime());
					if (Grid.IsValidCell(c2) && Grid.Objects[c2, (int)ObjectLayer.LiquidConduit] == null)
						def.Build(c2, Orientation.Neutral, null, mat, 293.15f, playsound: false, GameClock.Instance.GetTime());
					var sys = Game.Instance.liquidConduitSystem;
					if (sys != null)
					{
						sys.SetConnections(UtilityConnections.Right, pipeCell, is_physical_building: false);
						if (Grid.IsValidCell(c2))
							sys.SetConnections(UtilityConnections.Left, c2, is_physical_building: false);
						sys.ForceRebuildNetworks();
						sys.Update();
					}
					Game.Instance.liquidConduitFlow?.AddElement(pipeCell, SimHashes.Water, 10f, 340f, byte.MaxValue, 0);
				}

				// 2. Equip a fresh Atmo_Suit onto dupe (lives at (0,0,0) under MinionAssignablesProxy!), in the order of
				// SuitStateApplier.EquipOn: spawned and assigned first. Equippable.OnSpawn (a frame later) takes a suit that is
				// equipped but not assigned off again and leaves its gas provider behind.
				var suitPrefab = Assets.GetPrefab("Atmo_Suit");
				bool equipped = false;
				var equipment = dupe.GetEquipment();
				if (suitPrefab != null && equipment != null)
				{
					bool alreadyWorn = false;
					if (equipment.Slots != null)
					{
						for (int s = 0; s < equipment.Slots.Count; s++)
						{
							var existing = equipment.Slots[s]?.assignable;
							if (existing != null && existing.TryGetComponent<Durability>(out var exDur) && exDur.isEquipped)
							{
								alreadyWorn = true;
								equipped = true;
								break;
							}
						}
					}
					if (!alreadyWorn)
					{
						var suitGo = Util.KInstantiate(suitPrefab, dupe.transform.GetPosition());
						suitGo.SetActive(true);
						var eq = suitGo.GetComponent<Equippable>();
						if (eq != null)
						{
							if (!eq.isSpawned)
								eq.Spawn();
							var wearer = equipment.GetComponent<IAssignableIdentity>();
							if (wearer != null && eq.assignee != wearer)
								eq.Assign(wearer);
							if (!eq.isEquipped)
								equipment.Equip(eq);
							equipped = eq.isEquipped;
						}
					}
				}

				// 3. Ensure at least one Geyser exists on wid so Save-While-Paused & unfreeze shift verify Geyser.serializedTimeShift.
				var geysers = global::Components.Geysers.GetItems(wid);
				if (geysers == null || geysers.Count == 0)
				{
					var geyserPrefab = Assets.GetPrefab("GeyserGeneric_steam") ?? Assets.GetPrefab("GeyserGeneric_hot_water");
					int gCell = Grid.CellLeft(pipeCell);
					if (geyserPrefab != null && Grid.IsValidCell(gCell))
					{
						var gGo = Util.KInstantiate(geyserPrefab, Grid.CellToPosCBC(gCell, Grid.SceneLayer.BuildingBack));
						gGo.SetActive(true);
					}
				}
				return string.Format(CultureInfo.InvariantCulture, "probe setup w{0} pipeCell={1} suitEquipped={2} {3}", wid, pipeCell, equipped, DescribeWorldProbe(wid, pipeCell));
			}

			int checkCell = a.Length > 4 && int.TryParse(a[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pc) ? pc : -1;
			return DescribeWorldProbe(wid, checkCell);
		}

		private static string DescribeWorldProbe(int wid, int pipeCell)
		{
			float pipeMass = -1f, pipeTemp = -1f;
			if (pipeCell >= 0 && Grid.IsValidCell(pipeCell) && Game.Instance?.liquidConduitFlow != null)
			{
				var c = Game.Instance.liquidConduitFlow.GetContents(pipeCell);
				pipeMass = c.mass;
				pipeTemp = c.temperature;
			}

			int suitCount = 0;
			float suitTimeEq = -1f;
			var dupes = global::Components.LiveMinionIdentities.GetWorldItems(wid);
			if (dupes != null)
			{
				for (int i = 0; i < dupes.Count; i++)
				{
					var eq = dupes[i]?.GetEquipment();
					if (eq?.Slots == null) continue;
					for (int s = 0; s < eq.Slots.Count; s++)
					{
						var a = eq.Slots[s]?.assignable;
						if (a != null && a.TryGetComponent<Durability>(out var d) && d.isEquipped)
						{
							suitCount++;
							if (suitTimeEq < 0f) suitTimeEq = d.TimeEquipped;
						}
					}
				}
			}

			var geysers = global::Components.Geysers.GetItems(wid);
			int geyserCount = geysers != null ? geysers.Count : 0;
			float geyserShift = geyserCount > 0 && geysers[0] != null ? geysers[0].timeShift : 0f;
			float geyserSerShift = geyserCount > 0 && geysers[0] != null ? geysers[0].serializedTimeShift : 0f;

			return string.Format(
				CultureInfo.InvariantCulture,
				"w={0} pipeCell={1} pipeMass={2:F2} pipeTemp={3:F2} suitCount={4} suitTimeEq={5:F4} geyserCount={6} geyserShift={7:F2} geyserSerShift={8:F2}",
				wid, pipeCell, pipeMass, pipeTemp, suitCount, suitTimeEq, geyserCount, geyserShift, geyserSerShift);
		}
	}
}

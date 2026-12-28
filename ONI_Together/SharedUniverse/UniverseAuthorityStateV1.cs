using System;
using System.Collections.Generic;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Rockets;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Stage 2A persisted authoritative state attached to <c>SaveGame</c>:
	/// stores 5-dimensional permanent rocket identity (<c>RocketGuid</c>, <c>OriginWorldKey</c>, <c>CabinGeneration</c>,
	/// <c>DomainKind</c>, <c>IsUnmannedRoboPilot</c>), <c>CoOpOutpost</c> membership &amp; composable <c>PauseReasons</c>
	/// with 5-minute manual pause leases, and independent per-<c>RocketGuid</c> <c>FlightClock(RA)</c>.
	/// Uses flat primitive lists for rock-solid KSerialization and guards all serialization callbacks with
	/// <see cref="SingleWorldRollbackService.IsSplicingSave"/>.
	/// </summary>
	[SerializationConfig(MemberSerialization.OptIn)]
	public class UniverseAuthorityStateV1 : KMonoBehaviour
	{
		public static UniverseAuthorityStateV1 Instance { get; private set; }

		// IMPORTANT: schemaVersion MUST remain the VERY FIRST [Serialize] field (byte offset 0)
		// so SingleWorldSaveSplicer.TryReadAuthoritySchemaVersion can inspect it directly from raw KSAV bytes!
		[Serialize] internal int schemaVersion;

		// Rocket identity parallel lists
		[Serialize] internal List<string> rocketGuids = new List<string>();
		[Serialize] internal List<int> rocketCraftNetIds = new List<int>();
		[Serialize] internal List<int> rocketCabinWorldIds = new List<int>();
		[Serialize] internal List<int> rocketCabinGenerations = new List<int>();
		[Serialize] internal List<string> rocketOriginWorldKeys = new List<string>();
		[Serialize] internal List<string> rocketOwnerPlayerKeys = new List<string>();
		[Serialize] internal List<int> rocketDomainKinds = new List<int>();
		[Serialize] internal List<int> rocketDockedWorldIds = new List<int>();
		[Serialize] internal List<bool> rocketIsUnmanned = new List<bool>();
		[Serialize] internal List<bool> rocketRetired = new List<bool>();

		// Outpost governance parallel lists
		[Serialize] internal List<int> outpostWorldIds = new List<int>();
		[Serialize] internal List<string> outpostWorldKeys = new List<string>();
		[Serialize] internal List<int> outpostModes = new List<int>();
		[Serialize] internal List<string> outpostPrimaryOwners = new List<string>();
		[Serialize] internal List<string> outpostMembersPacked = new List<string>();
		[Serialize] internal List<string> outpostPendingInvitesPacked = new List<string>();
		[Serialize] internal List<int> outpostPauseFlags = new List<int>();
		[Serialize] internal List<string> outpostManualPauseActors = new List<string>();
		[Serialize] internal List<long> outpostManualPauseLeaseExpires = new List<long>();

		// FlightClock(RA) parallel lists
		[Serialize] internal List<string> flightClockRocketGuids = new List<string>();
		[Serialize] internal List<int> flightClockCabinWorldIds = new List<int>();
		[Serialize] internal List<double> flightClockActiveSeconds = new List<double>();
		[Serialize] internal List<bool> flightClockInFlight = new List<bool>();
		[Serialize] internal List<bool> flightClockPaused = new List<bool>();
		[Serialize] internal List<double> flightClockDepartureSeconds = new List<double>();

		public UniverseAuthorityModel Model { get; } = new UniverseAuthorityModel();
		public FlightClockModel FlightClocks { get; } = new FlightClockModel();
		public RollbackCoSignModel CoSign { get; } = new RollbackCoSignModel();

		private bool _migratedThisLoad;

		public override void OnPrefabInit()
		{
			base.OnPrefabInit();
			Instance = this;
		}

		[System.Runtime.Serialization.OnDeserialized]
		private void OnDeserialized()
		{
			if (SingleWorldRollbackService.IsSplicingSave)
				return;
			RestoreModelsFromFields();
			DebugConsole.Log($"[UniverseAuthority] Deserialized schema=v{schemaVersion}, rockets={Model.Rockets.Count}, outposts={Model.Outposts.Count}, flightClocks={FlightClocks.Entries.Count}.");
		}

		[System.Runtime.Serialization.OnSerializing]
		private void OnSerializing()
		{
			if (SingleWorldRollbackService.IsSplicingSave)
				return;
			// Handle frame 0/1 saves before DeferredMigrationRoutine runs: migrate synchronously so we never write
			// schemaVersion=1 with empty rockets/outposts/flightClocks!
			if (!_migratedThisLoad && schemaVersion <= 0)
				EnsureMigratedFromLegacyP40();
			if (schemaVersion <= 0)
				schemaVersion = UniverseAuthorityModel.CurrentSchemaVersion;
			CaptureModelsToFields();
		}

		public override void OnSpawn()
		{
			base.OnSpawn();
			_migratedThisLoad = false;
			CoSign.Clear();
			StartCoroutine(DeferredMigrationRoutine());
		}

		private System.Collections.IEnumerator DeferredMigrationRoutine()
		{
			// Wait two frames so SharedUniverseState, WorldTimelineState, ClusterManager, and Clustercrafts finish OnSpawn.
			yield return null;
			yield return null;
			if (this == null || Instance != this)
				yield break;
			EnsureMigratedFromLegacyP40();
		}

		public override void OnCleanUp()
		{
			if (Instance == this)
				Instance = null;
			base.OnCleanUp();
		}

		public override void OnForcedCleanUp()
		{
			if (Instance == this)
				Instance = null;
			base.OnForcedCleanUp();
		}

		internal void RestoreModelsFromFields()
		{
			Model.Restore(ReadAuthorityData(this));
			FlightClocks.Restore(ReadFlightClockData(this));
		}

		internal void CaptureModelsToFields()
		{
			WriteAuthorityData(this, Model.Capture());
			WriteFlightClockData(this, FlightClocks.Capture());
		}

		internal static UniverseAuthoritySaveData ReadAuthorityData(UniverseAuthorityStateV1 state) => new UniverseAuthoritySaveData
		{
			SchemaVersion = state.schemaVersion > 0 ? state.schemaVersion : UniverseAuthorityModel.CurrentSchemaVersion,
			RocketGuids = state.rocketGuids ?? new List<string>(),
			RocketCraftNetIds = state.rocketCraftNetIds ?? new List<int>(),
			RocketCabinWorldIds = state.rocketCabinWorldIds ?? new List<int>(),
			RocketCabinGenerations = state.rocketCabinGenerations ?? new List<int>(),
			RocketOriginWorldKeys = state.rocketOriginWorldKeys ?? new List<string>(),
			RocketOwnerPlayerKeys = state.rocketOwnerPlayerKeys ?? new List<string>(),
			RocketDomainKinds = state.rocketDomainKinds ?? new List<int>(),
			RocketDockedWorldIds = state.rocketDockedWorldIds ?? new List<int>(),
			RocketIsUnmanned = state.rocketIsUnmanned ?? new List<bool>(),
			RocketRetired = state.rocketRetired ?? new List<bool>(),
			OutpostWorldIds = state.outpostWorldIds ?? new List<int>(),
			OutpostWorldKeys = state.outpostWorldKeys ?? new List<string>(),
			OutpostModes = state.outpostModes ?? new List<int>(),
			OutpostPrimaryOwners = state.outpostPrimaryOwners ?? new List<string>(),
			OutpostMembersPacked = state.outpostMembersPacked ?? new List<string>(),
			OutpostPendingInvitesPacked = state.outpostPendingInvitesPacked ?? new List<string>(),
			OutpostPauseFlags = state.outpostPauseFlags ?? new List<int>(),
			OutpostManualPauseActors = state.outpostManualPauseActors ?? new List<string>(),
			OutpostManualPauseLeaseExpires = state.outpostManualPauseLeaseExpires ?? new List<long>(),
		};

		internal static void WriteAuthorityData(UniverseAuthorityStateV1 state, UniverseAuthoritySaveData data)
		{
			state.schemaVersion = data.SchemaVersion > 0 ? data.SchemaVersion : UniverseAuthorityModel.CurrentSchemaVersion;
			state.rocketGuids = data.RocketGuids;
			state.rocketCraftNetIds = data.RocketCraftNetIds;
			state.rocketCabinWorldIds = data.RocketCabinWorldIds;
			state.rocketCabinGenerations = data.RocketCabinGenerations;
			state.rocketOriginWorldKeys = data.RocketOriginWorldKeys;
			state.rocketOwnerPlayerKeys = data.RocketOwnerPlayerKeys;
			state.rocketDomainKinds = data.RocketDomainKinds;
			state.rocketDockedWorldIds = data.RocketDockedWorldIds;
			state.rocketIsUnmanned = data.RocketIsUnmanned;
			state.rocketRetired = data.RocketRetired;
			state.outpostWorldIds = data.OutpostWorldIds;
			state.outpostWorldKeys = data.OutpostWorldKeys;
			state.outpostModes = data.OutpostModes;
			state.outpostPrimaryOwners = data.OutpostPrimaryOwners;
			state.outpostMembersPacked = data.OutpostMembersPacked;
			state.outpostPendingInvitesPacked = data.OutpostPendingInvitesPacked;
			state.outpostPauseFlags = data.OutpostPauseFlags;
			state.outpostManualPauseActors = data.OutpostManualPauseActors;
			state.outpostManualPauseLeaseExpires = data.OutpostManualPauseLeaseExpires;
		}

		internal static FlightClockSaveData ReadFlightClockData(UniverseAuthorityStateV1 state) => new FlightClockSaveData
		{
			RocketGuids = state.flightClockRocketGuids ?? new List<string>(),
			CabinWorldIds = state.flightClockCabinWorldIds ?? new List<int>(),
			ActiveSeconds = state.flightClockActiveSeconds ?? new List<double>(),
			InFlight = state.flightClockInFlight ?? new List<bool>(),
			Paused = state.flightClockPaused ?? new List<bool>(),
			DepartureSeconds = state.flightClockDepartureSeconds ?? new List<double>(),
		};

		internal static void WriteFlightClockData(UniverseAuthorityStateV1 state, FlightClockSaveData data)
		{
			state.flightClockRocketGuids = data.RocketGuids;
			state.flightClockCabinWorldIds = data.CabinWorldIds;
			state.flightClockActiveSeconds = data.ActiveSeconds;
			state.flightClockInFlight = data.InFlight;
			state.flightClockPaused = data.Paused;
			state.flightClockDepartureSeconds = data.DepartureSeconds;
		}

		/// <summary>
		/// Clean P40 -&gt; P41 migration: when loading a save where <see cref="UniverseAuthorityStateV1"/> was absent
		/// (<c>schemaVersion == 0</c>), populates <see cref="Model"/> and <see cref="FlightClocks"/> from existing
		/// <see cref="SharedUniverseState"/>, <see cref="WorldTimelineState"/> SecondaryClaims, and live <see cref="Clustercraft"/>s
		/// (without ever falling back to unlaunched <c>m_prevDestination=(0,0)</c> drift).
		/// </summary>
		public void EnsureMigratedFromLegacyP40()
		{
			if (_migratedThisLoad)
				return;
			_migratedThisLoad = true;

			if (schemaVersion >= UniverseAuthorityModel.CurrentSchemaVersion)
			{
				SyncLiveRocketsPass();
				UniverseAuthorityNetworkBridge.EnsureWired();
				UniverseAuthorityNetworkBridge.SyncOutpostServiceFromAuthority();
				return;
			}

			int migratedOutposts = 0;
			var timeline = WorldTimelineState.Instance;
			if (timeline != null)
			{
				foreach (var kv in timeline.Model.SecondaryClaims.GetAll())
				{
					int wid = kv.Key;
					string owner = kv.Value;
					if (wid < 0 || string.IsNullOrEmpty(owner))
						continue;
					if (Model.ClaimExclusiveOutpost(wid, owner, out _, UniverseAuthorityModel.WorldKeyFor(wid)))
					{
						if (timeline.Model.TryGetEntry(wid, out var entry) && entry != null && entry.IsPaused)
						{
							if (Model.TryGetOutpost(wid, out var rec) && rec != null)
							{
								if ((entry.PauseReason & WorldPauseReason.Offline) != 0)
									rec.PauseFlags |= PauseReasons.AllMembersOffline;
								if ((entry.PauseReason & WorldPauseReason.Player) != 0)
								{
									rec.PauseFlags |= PauseReasons.Manual;
									rec.ManualPauseActorKey = owner;
								}
								if ((entry.PauseReason & WorldPauseReason.Host) != 0)
									rec.PauseFlags |= PauseReasons.HostLock;
							}
						}
						migratedOutposts++;
					}
				}
			}

			int migratedRockets = SyncLiveRocketsPass();
			schemaVersion = UniverseAuthorityModel.CurrentSchemaVersion;
			Model.SchemaVersion = schemaVersion;
			UniverseAuthorityNetworkBridge.EnsureWired();
			UniverseAuthorityNetworkBridge.SyncOutpostServiceFromAuthority();
			DebugConsole.Log($"[UniverseAuthority] Migrated P40 -> v{schemaVersion}: outposts={migratedOutposts}, rockets={migratedRockets}, flightClocks={FlightClocks.Entries.Count}.");
		}

		private int SyncLiveRocketsPass()
		{
			int synced = 0;
			var items = global::Components.Clustercrafts?.Items;
			if (items == null)
				return 0;
			for (int i = 0; i < items.Count; i++)
			{
				var craft = items[i];
				if (craft == null)
					continue;
				RegisterOrSyncCraft(craft);
				synced++;
			}
			return synced;
		}

		public RocketIdentityRecord RegisterOrSyncCraft(Clustercraft craft)
		{
			if (craft == null)
				return null;

			int netId = RocketAssemblySync.NetIdOf(craft.gameObject);
			var interior = craft.GetComponent<WorldContainer>();
			int cabinId = interior != null && interior.IsModuleInterior ? interior.id : -1;
			bool grounded = craft.Status == Clustercraft.CraftStatus.Grounded;

			int dockedWorld = ResolveDockedWorldId(craft, interior, grounded);
			int originWorld = ResolveOriginWorldIdWithoutZeroDrift(craft, dockedWorld);
			string originKey = originWorld >= 0 ? UniverseAuthorityModel.WorldKeyFor(originWorld) : string.Empty;
			string ownerKey = ResolveCraftOwnerKey(craft, interior, originWorld, dockedWorld);
			bool isUnmanned = HasRoboPilotModuleSafe(craft.ModuleInterface) && cabinId < 0;

			string fallbackGuid = null;
			var kpid = craft.GetComponent<KPrefabID>();
			if (netId != 0)
				fallbackGuid = $"r-net-{netId}";
			else if (kpid != null && kpid.InstanceID > 0)
				fallbackGuid = $"r-inst-{kpid.InstanceID}";

			var rec = Model.RegisterOrUpdateRocket(
				rocketGuid: fallbackGuid,
				craftNetId: netId,
				cabinWorldId: cabinId,
				originWorldKey: originKey,
				ownerPlayerKey: ownerKey,
				domainKind: grounded ? RocketDomainKind.DockedOnWorld : RocketDomainKind.InFlight,
				dockedWorldId: grounded ? dockedWorld : -1,
				isUnmannedRoboPilot: isUnmanned);

			// If this craft is already in flight with a cabin and lacks an active FlightClock, seed from origin/global cleanly.
			if (!grounded && cabinId >= 0 && !FlightClocks.TryGetActiveSecondsByCabin(cabinId, out _))
			{
				double seedSec = originWorld >= 0
					? WorldClockService.SecondsOf(originWorld)
					: (GameClock.Instance != null ? GameClock.Instance.GetTimeAsDouble() : 0.0);
				FlightClocks.OnLaunch(rec.RocketGuid, cabinId, seedSec);
			}
			return rec;
		}

		public void OnCabinCreatedHost(GameObject craftGo, WorldContainer interiorWorld)
		{
			if (craftGo == null || interiorWorld == null)
				return;
			var craft = craftGo.GetComponent<Clustercraft>();
			int netId = RocketAssemblySync.NetIdOf(craftGo);
			int dockedWorld = craft != null ? ResolveDockedWorldId(craft, interiorWorld, craft.Status == Clustercraft.CraftStatus.Grounded) : -1;
			int originWorld = craft != null ? ResolveOriginWorldIdWithoutZeroDrift(craft, dockedWorld) : dockedWorld;
			string originKey = originWorld >= 0 ? UniverseAuthorityModel.WorldKeyFor(originWorld) : string.Empty;
			string ownerKey = originWorld >= 0 ? PerPlayerOwnership.OwnerOfWorld(originWorld) : string.Empty;
			var updated = Model.OnCabinCreated(null, netId, interiorWorld.id, originKey, ownerKey);
			UniverseAuthorityNetworkBridge.BroadcastRocketDelta(updated, WireRocketDeltaOp.CabinRebuilt, "cabin_created");
			UniverseAuthorityNetworkBridge.OnWorldTopologyOrOwnershipChanged($"火箭内舱 w{interiorWorld.id} 已创建");
		}

		public void OnCabinDestroyedHost(int interiorWorldId)
		{
			if (interiorWorldId < 0)
				return;
			Model.OnCabinDestroyed(interiorWorldId, out var updated);
			FlightClocks.RemoveByCabin(interiorWorldId);
			WorldClockService.ResetBaselines(interiorWorldId);
			UniverseAuthorityNetworkBridge.BroadcastRocketDelta(updated, WireRocketDeltaOp.CabinRebuilt, "cabin_destroyed");
			UniverseAuthorityNetworkBridge.OnWorldTopologyOrOwnershipChanged($"火箭内舱 w{interiorWorldId} 已拆除");
		}

		public void OnRocketLaunched(Clustercraft craft, int departureWorldId = -1)
		{
			if (craft == null)
				return;
			var rec = RegisterOrSyncCraft(craft);
			if (rec == null)
				return;
			var interior = craft.GetComponent<WorldContainer>();
			int cabinId = interior != null && interior.IsModuleInterior ? interior.id : rec.CabinWorldId;
			Model.OnRocketLaunched(rec.RocketGuid, rec.CraftNetId, cabinId);

			int depWorld = departureWorldId;
			if (depWorld < 0 || depWorld == cabinId)
				depWorld = ResolveOriginWorldIdWithoutZeroDrift(craft, -1);

			if (cabinId >= 0)
			{
				double depActiveSec = depWorld >= 0
					? WorldClockService.SecondsOf(depWorld)
					: (GameClock.Instance != null ? GameClock.Instance.GetTimeAsDouble() : 0.0);
				var transition = FlightClocks.OnLaunch(rec.RocketGuid, cabinId, depActiveSec);
				// STRICT #70/#74 INVARIANT: Class B ResetBaselines ONLY — NEVER shift Class C global GameClock timestamps!
				if (transition.RequiresResetBaselines)
					WorldClockService.ResetBaselines(cabinId);
			}
			UniverseAuthorityNetworkBridge.BroadcastRocketDelta(rec, WireRocketDeltaOp.DomainChanged, "launch");
			UniverseAuthorityNetworkBridge.BroadcastFlightClocks(fullSnapshot: true);
		}

		public void OnRocketLanded(Clustercraft craft, int destinationWorldId)
		{
			if (craft == null)
				return;
			var rec = RegisterOrSyncCraft(craft);
			if (rec == null)
				return;
			var interior = craft.GetComponent<WorldContainer>();
			int cabinId = interior != null && interior.IsModuleInterior ? interior.id : rec.CabinWorldId;
			Model.OnRocketLanded(rec.RocketGuid, rec.CraftNetId, cabinId, destinationWorldId);

			if (cabinId >= 0)
			{
				double destActiveSec = destinationWorldId >= 0
					? WorldClockService.SecondsOf(destinationWorldId)
					: (GameClock.Instance != null ? GameClock.Instance.GetTimeAsDouble() : 0.0);
				var transition = FlightClocks.OnLand(rec.RocketGuid, cabinId, destActiveSec);
				// STRICT #70/#74 INVARIANT: Class B ResetBaselines ONLY — NEVER shift Class C global GameClock timestamps!
				if (transition.RequiresResetBaselines)
					WorldClockService.ResetBaselines(cabinId);
			}
			UniverseAuthorityNetworkBridge.BroadcastRocketDelta(rec, WireRocketDeltaOp.DomainChanged, "land");
			UniverseAuthorityNetworkBridge.BroadcastFlightClocks(fullSnapshot: true);
		}

		public void HostTickFlightClocks(double dt, Func<int, bool> isWorldPaused)
		{
			FlightClocks.Tick(dt, entry => entry.CabinWorldId >= 0 && isWorldPaused != null && isWorldPaused(entry.CabinWorldId));
		}

		public void ClientTickFlightClocks(double dt, Func<int, bool> isWorldPaused)
		{
			FlightClocks.Tick(dt, entry => entry.CabinWorldId >= 0 && isWorldPaused != null && isWorldPaused(entry.CabinWorldId));
		}

		/// <summary>
		/// Host periodic tick: expires any 5-minute CoOpOutpost manual pause leases and resumes those worlds cleanly
		/// if no other pause flag (<c>AllMembersOffline</c>/<c>HostLock</c>/<c>SwapLock</c>) remains active.
		/// </summary>
		public List<int> TickManualPauseLeasesHost()
		{
			if (!MultiplayerSession.IsHostInSession)
				return null;
			var expired = Model.TickManualPauseLeases(System.DateTime.UtcNow.Ticks);
			return expired.Count > 0 ? expired : null;
		}

		public OutpostConnectivityDelta OnPlayerDisconnectedHost(string playerKey)
		{
			if (!MultiplayerSession.IsHostInSession || string.IsNullOrEmpty(playerKey))
				return new OutpostConnectivityDelta();
			var onlineKeys = CollectOnlinePlayerKeys(excludeKey: playerKey);
			return Model.OnMemberDisconnected(playerKey, onlineKeys, System.DateTime.UtcNow.Ticks);
		}

		public List<OutpostReconnectTransition> OnPlayerReconnectedHost(string playerKey)
		{
			if (!MultiplayerSession.IsHostInSession || string.IsNullOrEmpty(playerKey))
				return new List<OutpostReconnectTransition>();
			return Model.OnMemberReconnected(playerKey, System.DateTime.UtcNow.Ticks);
		}

		public static List<string> CollectOnlinePlayerKeys(string excludeKey = null)
		{
			var keys = new List<string>();
			foreach (var p in PlayerIdentityService.Registry.Snapshot())
			{
				if (p.IsOnline && !string.IsNullOrEmpty(p.Key) && !string.Equals(p.Key, excludeKey, StringComparison.Ordinal))
					keys.Add(p.Key);
			}
			if (!MultiplayerSession.IsDedicatedServer)
			{
				string localKey = PerPlayerOwnership.LocalKey;
				if (!string.IsNullOrEmpty(localKey) && !string.Equals(localKey, excludeKey, StringComparison.Ordinal) && !keys.Contains(localKey))
					keys.Add(localKey);
			}
			return keys;
		}

		private static bool HasRoboPilotModuleSafe(CraftModuleInterface mi)
		{
			var stack = mi?.ClusterModules;
			if (stack == null || stack.Count == 0)
				return false;
			for (int i = 0; i < stack.Count; i++)
			{
				var mod = stack[i]?.Get();
				if (mod != null && mod.GetComponent<RoboPilotModule>() != null)
					return true;
			}
			return false;
		}

		private static int ResolveDockedWorldId(Clustercraft craft, WorldContainer interior, bool grounded)
		{
			if (!grounded || craft == null)
				return -1;
			if (interior != null && interior.ParentWorldId >= 0 && interior.ParentWorldId != interior.id && interior.ParentWorldId != ClusterManager.INVALID_WORLD_IDX)
				return interior.ParentWorldId;
			if (RocketCraftStateSync.StackReady(craft.ModuleInterface))
			{
				var pad = craft.ModuleInterface.CurrentPad;
				if (pad != null)
				{
					int pw = pad.GetMyWorldId();
					if (pw >= 0 && pw != ClusterManager.INVALID_WORLD_IDX)
						return pw;
				}
			}
			if (ClusterGrid.Instance != null && ClusterGrid.Instance.IsValidCell(craft.Location))
			{
				int asteroid = ClusterUtil.GetAsteroidWorldIdAtLocation(craft.Location);
				if (asteroid >= 0 && asteroid != ClusterManager.INVALID_WORLD_IDX)
					return asteroid;
			}
			return -1;
		}

		private static int ResolveOriginWorldIdWithoutZeroDrift(Clustercraft craft, int dockedWorld)
		{
			if (craft == null)
				return dockedWorld;
			var link = craft.ModuleInterface;
			int fromPads = FlyingInteriorRules.Origin(link?.preferredLaunchPad?.Keys, dockedWorld);
			if (fromPads >= 0)
				return fromPads;
			if (craft.TryGetComponent<RocketClusterDestinationSelector>(out var trip) && trip != null)
			{
				var prevPad = trip.m_prevLaunchPad?.Get();
				if (prevPad != null)
				{
					int pw = prevPad.GetMyWorldId();
					if (pw >= 0 && pw != ClusterManager.INVALID_WORLD_IDX)
						return pw;
				}
				int launchCount = link?.preferredLaunchPad?.Count ?? 0;
				if (FlyingInteriorRules.HasValidPreviousDestination(launchCount, prevPad != null, trip.m_prevDestination.r, trip.m_prevDestination.q)
					&& ClusterGrid.Instance != null && ClusterGrid.Instance.IsValidCell(trip.m_prevDestination))
				{
					int prevWorld = ClusterUtil.GetAsteroidWorldIdAtLocation(trip.m_prevDestination);
					if (prevWorld >= 0 && prevWorld != ClusterManager.INVALID_WORLD_IDX)
						return prevWorld;
				}
			}
			return dockedWorld;
		}

		private static string ResolveCraftOwnerKey(Clustercraft craft, WorldContainer interior, int originWorld, int dockedWorld)
		{
			if (originWorld >= 0)
			{
				string o = PerPlayerOwnership.OwnerOfWorld(originWorld);
				if (!string.IsNullOrEmpty(o))
					return o;
			}
			if (dockedWorld >= 0)
			{
				string d = PerPlayerOwnership.OwnerOfWorld(dockedWorld);
				if (!string.IsNullOrEmpty(d))
					return d;
			}
			if (interior != null && interior.IsModuleInterior)
				return WorldTimelineService.RocketOwner(interior) ?? string.Empty;
			return string.Empty;
		}
	}
}

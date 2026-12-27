#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.OxySync.Packets;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.DuplicantActions;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Synchronization;
using ONI_Together.ServerMode;
using Shared.Interfaces.Networking;
using Shared.OxySync;
using Shared.SharedUniverse;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Zero-disruption live in-place Home Planet rollback engine executed symmetrically on Host and
	/// every connected Client via a 5-phase multi-frame coroutine:
	///   Phase 1: Clean teardown of live Planet W (chores, conduits, storages, entities, per-world caches)
	///   Phase 2: 2-frame Unity OnDestroy/SimDLL drain + Grid flag scrub for W
	///   Phase 3: Apply historical SIMSAVE (Main/Disease/Backwall/Radiation) + Prefix (Visible/Spawnable/Damage) + 1-frame SimDLL drain
	///   Phase 4: Single-frame SaveLoadRoot.Load respawn of W's Pass 1 (SimCellOccupier) + Pass 2 entities with canonical InstanceID &amp; NetId
	///   Phase 5: 1-frame OnSpawn() yield + utility/conduit/entombed/spawner/fallingWater/bubble/unstableGround/spaceScanner/schedule/timeline/nav/room/renderer rebuild
	///
	/// Other planets (W_other) NEVER pause, NEVER reload, and online players on W_other experience
	/// zero disconnects, zero overlays, and zero interruption! Any exception on Host triggers immediate
	/// atomic fallback to <see cref="QuickCheckpointService.ReloadSplicedCheckpoint"/>; any failure on a
	/// Client triggers a solo zero-pause Hot-Join recovery for ONLY that client.
	/// </summary>
	internal static class LiveWorldSwapService
	{
		private static int _nextSwapId = 1;
		private static bool _isSwapRunning;
		private static readonly Queue<LiveWorldSwapPayload> _pendingClientSwaps = new Queue<LiveWorldSwapPayload>();

		// Host ACK tracking: briefly prevents unpausing planet W for up to MaxAckWaitSeconds while
		// connected clients receive & apply W's swap payload (other planets stay 100% unaffected).
		private sealed class PendingHostAckState
		{
			public int SwapId;
			public int WorldId;
			public WorldRect Rect;
			public double StartedAt;
			public HashSet<ulong> PendingClients = new HashSet<ulong>();
		}

		private const double MaxAckWaitSeconds = 60.0;
		private static readonly Dictionary<int, PendingHostAckState> _pendingAcksByWorld = new Dictionary<int, PendingHostAckState>();

		// Cached reflection accessors (resolved once, safe on both Moono .NET 10 and Mono).
		private static readonly AccessTools.FieldRef<SimCellOccupier, bool>? SimCellOccupierCallDestroyRef =
			TryFieldRef<SimCellOccupier, bool>("callDestroy");
		private static readonly MethodInfo? ConduitThresholdUpdateMethod =
			typeof(ConduitThresholdSensor).GetMethod("ConduitUpdate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(float) }, null);
		private static readonly MethodInfo? ConduitElementUpdateMethod =
			typeof(ConduitElementSensor).GetMethod("ConduitUpdate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(float) }, null);
		private static readonly MethodInfo? LogicPropagateSignalsMethod =
			typeof(LogicCircuitManager).GetMethod("PropagateSignals", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(bool) }, null);
		private static readonly FieldInfo? LogicTempDirtyField = typeof(LogicTemperatureSensor).GetField("dirty", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly FieldInfo? LogicTempSamplesField = typeof(LogicTemperatureSensor).GetField("temperatures", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly FieldInfo? LogicTempCounterField = typeof(LogicTemperatureSensor).GetField("simUpdateCounter", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly FieldInfo? LogicElemSamplesField = typeof(LogicElementSensor).GetField("samples", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly FieldInfo? LogicElemIdxField = typeof(LogicElementSensor).GetField("sampleIdx", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly FieldInfo? LogicElemDesiredField = typeof(LogicElementSensor).GetField("desiredElementIdx", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly FieldInfo? LogicPressSamplesField = typeof(LogicPressureSensor).GetField("samples", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly FieldInfo? LogicPressIdxField = typeof(LogicPressureSensor).GetField("sampleIdx", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly FieldInfo? GeoTunerSwitchChoreField = typeof(GeoTuner.Instance).GetField("switchGeyserChore", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly FieldInfo? LogicOpInfoStatusItemField = typeof(LogicOperationalController).GetField("infoStatusItem", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly MethodInfo? EntombedRemoveItemMethod =
			typeof(EntombedItemManager).GetMethod("RemoveItem", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly MethodInfo? WorldGenAddSpawnableMethod =
			typeof(WorldGenSpawner).GetMethod("AddSpawnable", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly MethodInfo? UnstableGroundSpawnOldMethod =
			typeof(UnstableGroundManager).GetMethod("SpawnOld", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly FieldInfo? FallingWaterInstanceField =
			typeof(FallingWater).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly FieldInfo? StandardWorkerPasserbyReactableField =
			typeof(StandardWorker).GetField("passerbyReactable", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly FieldInfo? RepairableStorageProxyField =
			typeof(Repairable).GetField("storageProxy", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

		private static bool _membersChecked;

		/// <summary>
		/// A game update can rename a private member that is reached by name here; its use is then skipped without a trace.
		/// Names the missing ones once per process, before the first swap.
		/// </summary>
		private static void CheckReflectionMembers()
		{
			if (_membersChecked)
				return;
			_membersChecked = true;
			var missing = new List<string>();
			void Need(object? member, string name)
			{
				if (member == null)
					missing.Add(name);
			}
			Need(SimCellOccupierCallDestroyRef, "SimCellOccupier.callDestroy");
			Need(ConduitThresholdUpdateMethod, "ConduitThresholdSensor.ConduitUpdate");
			Need(ConduitElementUpdateMethod, "ConduitElementSensor.ConduitUpdate");
			Need(LogicPropagateSignalsMethod, "LogicCircuitManager.PropagateSignals");
			Need(LogicTempDirtyField, "LogicTemperatureSensor.dirty");
			Need(LogicTempSamplesField, "LogicTemperatureSensor.temperatures");
			Need(LogicTempCounterField, "LogicTemperatureSensor.simUpdateCounter");
			Need(LogicElemSamplesField, "LogicElementSensor.samples");
			Need(LogicElemIdxField, "LogicElementSensor.sampleIdx");
			Need(LogicElemDesiredField, "LogicElementSensor.desiredElementIdx");
			Need(LogicPressSamplesField, "LogicPressureSensor.samples");
			Need(LogicPressIdxField, "LogicPressureSensor.sampleIdx");
			Need(GeoTunerSwitchChoreField, "GeoTuner.Instance.switchGeyserChore");
			Need(LogicOpInfoStatusItemField, "LogicOperationalController.infoStatusItem");
			Need(EntombedRemoveItemMethod, "EntombedItemManager.RemoveItem");
			Need(WorldGenAddSpawnableMethod, "WorldGenSpawner.AddSpawnable");
			Need(UnstableGroundSpawnOldMethod, "UnstableGroundManager.SpawnOld");
			Need(FallingWaterInstanceField, "FallingWater._instance");
			Need(StandardWorkerPasserbyReactableField, "StandardWorker.passerbyReactable");
			Need(RepairableStorageProxyField, "Repairable.storageProxy");
			if (missing.Count > 0)
				DebugConsole.LogError($"[LiveWorldSwap] This game build lacks {missing.Count} member(s) the live rollback uses ({string.Join(", ", missing)}); the parts that need them are skipped.");
		}

		// Errors the game logged while the restored objects spawned (KMonoBehaviour.Spawn catches them and goes on).
		private static int _spawnErrors;

		private static void CountSpawnErrors(bool on)
		{
			Application.logMessageReceived -= OnLogDuringSpawn;
			if (on)
			{
				_spawnErrors = 0;
				Application.logMessageReceived += OnLogDuringSpawn;
			}
		}

		private static void OnLogDuringSpawn(string message, string stackTrace, LogType type)
		{
			if (type == LogType.Exception || type == LogType.Error)
				_spawnErrors++;
		}

		public static bool IsSwapInProgress => _isSwapRunning || LiveWorldSwapGuard.IsSwapping;

		// Host: a swap failed after it had started to take a planet apart. That planet stays empty until a reload replaces the world.
		private static bool _worldBroken;
		private static int _brokenWorldId = -1; // set when no reload could be started either: the planet must not be resumed

		/// <summary>
		/// The running world is not whole (a planet is being replaced in place, or that failed): it must not be saved. The mod's
		/// save entry points ask this; the game's own saves wait for the save blocker the host swap holds.
		/// </summary>
		public static bool SavesBlocked => IsSwapInProgress || _worldBroken;

		/// <summary>What a player who wants to save is told while <see cref="SavesBlocked"/>.</summary>
		public static string SavesBlockedText => _worldBroken && !IsSwapInProgress
			? "有一颗星球回档失败，现在存盘会把这颗星写坏。请重新载入最近的检查点或存档。"
			: "有星球正在回档，存档会不完整，请稍候几秒再试。";

		public static int AllocateSwapId() => System.Threading.Interlocked.Increment(ref _nextSwapId);

		public static void ResetOnLevelLoad()
		{
			_isSwapRunning = false;
			_worldBroken = false;
			_brokenWorldId = -1;
			CountSpawnErrors(false);
			_pendingClientSwaps.Clear();
			_pendingAcksByWorld.Clear();
			LiveWorldSwapGuard.EndSwap();
		}

		public static bool HasAnyPendingClientAcks => _pendingAcksByWorld.Count > 0;

		internal static void ForgetPlayer(ulong clientId)
		{
			foreach (var state in _pendingAcksByWorld.Values)
				state.PendingClients.Remove(clientId);
		}

		/// <summary>A client still has to confirm a swap; confirmations that never come are given up after MaxAckWaitSeconds.</summary>
		public static bool IsAnyClientApplyingSwap()
		{
			if (_pendingAcksByWorld.Count == 0)
				return false;
			bool any = false;
			foreach (int world in new List<int>(_pendingAcksByWorld.Keys))
				any |= IsWorldWaitingForClientAcks(world);
			return any;
		}

		public static bool IsClientPendingSwapForWorld(ulong clientId, int worldId)
		{
			if (_pendingAcksByWorld.Count == 0 || worldId < 0)
				return false;
			if (!_pendingAcksByWorld.TryGetValue(worldId, out var state))
				return false;
			if (state.PendingClients.Count == 0 || MonotonicClock.Seconds - state.StartedAt > MaxAckWaitSeconds)
			{
				_pendingAcksByWorld.Remove(worldId);
				return false;
			}
			return state.PendingClients.Contains(clientId);
		}

		public static bool IsClientPendingSwapForCell(ulong clientId, int cell)
		{
			if (_pendingAcksByWorld.Count == 0 || !Grid.IsValidCell(cell))
				return false;
			int worldId = Grid.WorldIdx[cell];
			return worldId != byte.MaxValue && IsClientPendingSwapForWorld(clientId, worldId);
		}

		public static bool IsClientPendingSwapForChunk(ulong clientId, int chunk, int gridWidth)
		{
			if (_pendingAcksByWorld.Count == 0 || chunk < 0 || gridWidth <= 0)
				return false;
			double now = MonotonicClock.Seconds;
			foreach (var kv in _pendingAcksByWorld)
			{
				var state = kv.Value;
				if (state.PendingClients.Count == 0 || now - state.StartedAt > MaxAckWaitSeconds)
					continue;
				if (state.PendingClients.Contains(clientId) && state.Rect.IntersectsChunk(chunk, gridWidth))
					return true;
			}
			return false;
		}

		// What a packet type names (SwapPacketScopeRules): the NetId of an object, a cell, or neither.
		private static readonly Dictionary<Type, (Func<object, int>? NetId, Func<object, int>? Cell)> PacketScopeGetters =
			new Dictionary<Type, (Func<object, int>? NetId, Func<object, int>? Cell)>();
		private static readonly HashSet<Type> ReportedUnknownScopes = new HashSet<Type>();

		private static (Func<object, int>? NetId, Func<object, int>? Cell) PacketScopeOf(IPacket packet)
		{
			var type = packet.GetType();
			if (!PacketScopeGetters.TryGetValue(type, out var scope))
				PacketScopeGetters[type] = scope = (IntFieldGetter(type, SwapPacketScopeRules.NetIdFields), IntFieldGetter(type, SwapPacketScopeRules.CellFields));
			return scope;
		}

		private static Func<object, int>? IntFieldGetter(Type type, string[] names)
		{
			for (int i = 0; i < names.Length; i++)
			{
				var field = type.GetField(names[i], BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
				if (field == null || field.FieldType != typeof(int))
					continue;
				try
				{
					// Asked for every packet and client while one is waited for: compiled, it does not box the value.
					var packet = System.Linq.Expressions.Expression.Parameter(typeof(object), "packet");
					var read = System.Linq.Expressions.Expression.Field(System.Linq.Expressions.Expression.Convert(packet, type), field);
					return System.Linq.Expressions.Expression.Lambda<Func<object, int>>(read, packet).Compile();
				}
				catch (Exception)
				{
					return packet => (int)field.GetValue(packet);
				}
			}
			return null;
		}

		private static int TryResolveEntityWorldId(GameObject? go)
		{
			var cur = go;
			for (int hop = 0; hop < 4 && cur != null && !cur.IsNullOrDestroyed(); hop++)
			{
				if (cur.TryGetComponent<ClusterGridEntity>(out _))
					return -1; // on the star map (its position says cell 0): a rollback of a planet leaves it alone
				if (cur.TryGetComponent<MinionAssignablesProxy>(out var proxy) && proxy != null)
				{
					var target = proxy.GetTargetGameObject();
					if (target != null && !target.IsNullOrDestroyed() && !ReferenceEquals(target, cur))
					{
						cur = target;
						continue;
					}
					return -1;
				}
				if (cur.TryGetComponent<Equippable>(out var eq) && eq != null && AssigneeOf(eq) is KMonoBehaviour owner)
				{
					var ownerGo = owner != null ? owner.gameObject : null;
					if (ownerGo != null && !ownerGo.IsNullOrDestroyed() && !ReferenceEquals(ownerGo, cur))
					{
						cur = ownerGo;
						continue;
					}
					return -1;
				}
				if (cur.TryGetComponent<Pickupable>(out var pick) && pick != null && pick.storage != null && !pick.storage.IsNullOrDestroyed())
				{
					var stGo = pick.storage.gameObject;
					if (stGo != null && !stGo.IsNullOrDestroyed() && !ReferenceEquals(stGo, cur))
					{
						cur = stGo;
						continue;
					}
					return -1;
				}

				return WorldTimelineService.TryResolveGameObjectWorldId(cur);
			}
			return -1;
		}

		public static bool IsClientPendingSwapForNetId(ulong clientId, int netId)
		{
			if (_pendingAcksByWorld.Count == 0 || netId == 0)
				return false;
			if (!NetworkIdentityRegistry.TryGetQuiet(netId, out var identity))
			{
				// During host swap phases (teardown or Phase 4/5 OnSpawn before NetworkIdentity.OnSpawn registers),
				// an unregistered NetId belongs to the swapping world; hold it for clients pending that world's swap.
				return LiveWorldSwapGuard.IsSwapping
					&& IsClientPendingSwapForWorld(clientId, LiveWorldSwapGuard.SwappingWorldId);
			}
			int worldId = TryResolveEntityWorldId(identity.gameObject);
			return worldId >= 0 && IsClientPendingSwapForWorld(clientId, worldId);
		}

		/// <summary>
		/// Protocol 38: suppresses host broadcasts targeting a planet undergoing LiveWorldSwap strictly for
		/// clients that have not yet ACKed that planet's swap payload. Other planets (W_other) and control
		/// packets remain completely unaffected. Post-ACK catch-up refreshes the client immediately on ACK.
		/// </summary>
		public static bool ShouldSuppressBroadcastToClient(ulong clientId, IPacket? packet, int groupId = -1)
		{
			if (_pendingAcksByWorld.Count == 0 || packet == null)
				return false;
			if (packet is IAllowedWithoutWorldPacket || LiveWorldSwapGuard.IsControlPacketAllowedDuringSyncScope(packet))
				return false;
			if (groupId != -1 && InterestGroupIds.TryUnpack(groupId, out int groupWorld, out _, out _))
				return IsClientPendingSwapForWorld(clientId, groupWorld);
			if (packet is BuildingConfigPacket bcp)
				return IsClientPendingSwapForCell(clientId, bcp.Cell) || IsClientPendingSwapForNetId(clientId, bcp.NetId);
			if (packet is SyncVarPacket svp)
				return IsClientPendingSwapForNetId(clientId, svp.NetId);
			if (packet is SyncVarBatchPacket svbp)
				return IsClientPendingSwapForNetId(clientId, svbp.NetId);
			if (packet is ClientRpcPacket rpc)
			{
				// PlantLifecycleSyncer is global. Its NetId says nothing about the world of the plant.
				if (PlantLifecycleSyncer.TryGetPlantCell(rpc.NetId, rpc.MethodHash, rpc.Args, out int plantCell))
					return IsClientPendingSwapForCell(clientId, plantCell);
				return IsClientPendingSwapForNetId(clientId, rpc.NetId);
			}
			if (packet is ToggleEffectPacket tep)
				return IsClientPendingSwapForNetId(clientId, tep.MinionNetId);
			if (packet is StorageItemPacket sip)
				return IsClientPendingSwapForNetId(clientId, sip.StorageNetId) || IsClientPendingSwapForNetId(clientId, sip.NetId);
			if (packet is SuitTankSyncPacket stsp)
				return IsClientPendingSwapForNetId(clientId, stsp.NetId) || IsClientPendingSwapForNetId(clientId, stsp.LocationNetId);
			if (packet is SuitLockerEquipPacket slep)
				return IsClientPendingSwapForNetId(clientId, slep.LockerNetId)
					|| IsClientPendingSwapForNetId(clientId, slep.MinionNetId)
					|| IsClientPendingSwapForNetId(clientId, slep.SuitNetId);
			if (packet is AssignmentPacket ap)
				return IsClientPendingSwapForCell(clientId, ap.Cell)
					|| IsClientPendingSwapForNetId(clientId, ap.BuildingNetId)
					|| IsClientPendingSwapForNetId(clientId, ap.AssigneeNetId);
			if (packet is EntityChunkStatePacket ecsp)
				return IsClientPendingSwapForChunk(clientId, ecsp.Chunk, ecsp.GridWidth);
			if (packet is StorageChunkStatePacket scsp)
				return IsClientPendingSwapForChunk(clientId, scsp.Chunk, scsp.GridWidth);
			if (packet is IViewportCullable vp)
				return IsClientPendingSwapForCell(clientId, vp.GetViewportCell());
			var scope = PacketScopeOf(packet);
			int netId = scope.NetId != null ? scope.NetId(packet) : 0;
			// The object decides where it is known; its cell is for an object without a NetId, or one that is gone already.
			if (netId != 0 && (scope.Cell == null || NetworkIdentityRegistry.Exists(netId)))
				return IsClientPendingSwapForNetId(clientId, netId);
			if (scope.Cell != null)
			{
				int cell = scope.Cell(packet);
				return cell > 0 && IsClientPendingSwapForCell(clientId, cell); // 0: not filled in
			}
			if (scope.NetId == null && TestHarness.Enabled && !SwapPacketScopeRules.LetThrough.ContainsKey(packet.GetType().Name) && ReportedUnknownScopes.Add(packet.GetType()))
				DebugConsole.Log($"[LiveWorldSwap] {packet.GetType().Name} goes to a client that still has the old planet: it names no object and no cell (told once per type).");
			return false;
		}

		public static bool IsWorldLockedForSwap(int worldId)
		{
			if (worldId < 0)
				return false;
			if (IsSwapInProgress && (LiveWorldSwapGuard.SwappingWorldId < 0 || LiveWorldSwapGuard.SwappingWorldId == worldId))
				return true;
			if (worldId == _brokenWorldId)
				return true;
			return IsWorldWaitingForClientAcks(worldId);
		}

		public static bool IsWorldWaitingForClientAcks(int worldId)
		{
			if (!_pendingAcksByWorld.TryGetValue(worldId, out var state))
				return false;
			if (state.PendingClients.Count == 0 || MonotonicClock.Seconds - state.StartedAt > MaxAckWaitSeconds)
			{
				_pendingAcksByWorld.Remove(worldId);
				return false;
			}
			// Drop any clients that disconnected meanwhile.
			var gone = new List<ulong>();
			foreach (ulong cid in state.PendingClients)
			{
				if (!MultiplayerSession.ConnectedPlayers.TryGetValue(cid, out var p) || p?.Connection == null)
					gone.Add(cid);
			}
			for (int i = 0; i < gone.Count; i++)
				state.PendingClients.Remove(gone[i]);
			if (state.PendingClients.Count == 0)
			{
				_pendingAcksByWorld.Remove(worldId);
				return false;
			}
			return true;
		}

		/// <param name="savedPrefabCounts">The planet's records in the save the payload was made from, per save group
		/// (<see cref="TargetWorldLiveSwapExtract.LiveOwnedPrefabCounts"/>).</param>
		/// <param name="preReloadPath">The save made right before the rollback: the second way out when the swap fails.</param>
		public static bool TryStartHostLiveSwap(
			LiveWorldSwapPayload payload,
			IReadOnlyDictionary<string, int>? savedPrefabCounts,
			Func<string?> buildFallbackSplicedSavePath,
			string preReloadPath,
			string overlayLabel,
			out string error)
		{
			error = string.Empty;
			if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || !Utils.IsInGame())
			{
				error = "not hosting in game";
				return false;
			}
			if (IsSwapInProgress || QuickCheckpointService.IsReloading || GameServerHardSync.IsHardSyncInProgress)
			{
				error = "swap or reload already in progress";
				return false;
			}
			if (payload == null)
			{
				error = "null payload";
				return false;
			}
			if (HasRocketOnWorld(payload.Rect, out string rocketName))
			{
				error = $"rocket '{rocketName}' stands on this planet";
				return false;
			}
			// Nothing has been touched yet: what the teardown would destroy must be what the save handed over, prefab by prefab.
			string mismatch = LiveWorldSwapRules.DescribeOwnershipMismatch(CountOwnedSaveRoots(payload.Rect), savedPrefabCounts);
			if (mismatch.Length > 0)
			{
				error = $"live objects and save records of this planet differ: {mismatch}";
				return false;
			}

			CheckReflectionMembers();
			_isSwapRunning = true;
			CoroutineRunner.RunOne(ExecuteHostSwapCoroutine(payload, buildFallbackSplicedSavePath, preReloadPath, overlayLabel));
			return true;
		}

		/// <summary>
		/// A rocket stands on the planet (one of its modules is inside the rect). Its modules cannot be destroyed and
		/// respawned one by one: their cleanup deletes the interior world and then the craft itself, and only a full load
		/// links modules to a craft again.
		/// </summary>
		internal static bool HasRocketOnWorld(WorldRect rect, out string rocketName)
		{
			rocketName = string.Empty;
			var crafts = global::Components.Clustercrafts?.Items;
			if (crafts == null)
				return false;
			var world = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(rect.WorldId) : null;
			var asteroid = world != null ? world.GetComponent<AsteroidGridEntity>() : null;
			for (int i = 0; i < crafts.Count; i++)
			{
				var craft = crafts[i];
				if (craft == null || craft.ModuleInterface == null)
					continue;
				if (craft.Status == Clustercraft.CraftStatus.InFlight && asteroid != null)
				{
					var route = craft.GetComponent<RocketClusterDestinationSelector>();
					var pads = craft.ModuleInterface.preferredLaunchPad;
					if ((route != null && route.PreviousDestination == asteroid.Location)
						|| (pads != null && pads.Count == 1 && pads.ContainsKey(rect.WorldId)))
					{
						rocketName = craft.Name;
						return true;
					}
					continue;
				}
				var modules = craft.ModuleInterface.ClusterModules;
				if (modules == null)
					continue;
				for (int m = 0; m < modules.Count; m++)
				{
					var module = modules[m]?.Get();
					if (module == null)
						continue;
					var pos = module.transform.position;
					if (!rect.ContainsPosition(pos.x, pos.y))
						continue;
					rocketName = craft.Name;
					return true;
				}
			}
			return false;
		}

		/// <summary>The saved top-level objects the teardown would take, per save group (the counterpart of the save's own records).</summary>
		private static Dictionary<string, int> CountOwnedSaveRoots(WorldRect rect)
		{
			var owned = new HashSet<int>();
			foreach (var go in CollectLiveWorldEntities(rect))
				owned.Add(go.GetInstanceID());

			var counts = new Dictionary<string, int>(StringComparer.Ordinal);
			var saveLists = SaveLoader.Instance?.saveManager?.GetLists();
			if (saveLists == null)
				return counts;
			foreach (var kv in saveLists)
			{
				if (kv.Value == null)
					continue;
				int n = 0;
				for (int i = 0; i < kv.Value.Count; i++)
				{
					var root = kv.Value[i];
					if (root != null && owned.Contains(root.gameObject.GetInstanceID()))
						n++;
				}
				if (n > 0)
					counts[kv.Key.Name] = n;
			}
			return counts;
		}

		public static void EnqueueClientLiveSwap(LiveWorldSwapPayload payload)
		{
			if (payload == null || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || !Utils.IsInGame())
				return;

			CheckReflectionMembers();
			_pendingClientSwaps.Enqueue(payload);
			if (!_isSwapRunning)
			{
				_isSwapRunning = true;
				CoroutineRunner.RunOne(DrainClientSwapQueueCoroutine());
			}
		}

		public static void ReportClientSwapOutcome(int swapId, int worldId, bool success, string? error)
		{
			if (MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			try
			{
				PacketSender.SendToHost(new SingleWorldSwapAckPacket
				{
					SwapId = swapId,
					WorldId = worldId,
					Success = success,
					Error = error ?? string.Empty,
				}, PacketSendMode.ReliableImmediatePriority);
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] Failed to send ACK for swap #{swapId} w{worldId}: {ex.Message}");
			}
		}

		public static void OnHostReceivedClientAck(ulong peerId, int swapId, int worldId, bool success, string error)
		{
			WorldRect? ackRect = null;
			if (!_pendingAcksByWorld.TryGetValue(worldId, out var state))
			{
				// Slower than the host waits. Its buildings still have no states: they do not ask for them after a rollback.
				var world = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(worldId) : null;
				if (world != null)
					ackRect = new WorldRect(worldId, world.WorldOffset.x, world.WorldOffset.y, world.WorldSize.x, world.WorldSize.y);
			}
			else
			{
				if (state.SwapId != swapId || !state.PendingClients.Remove(peerId))
					return; // a stale failure must not start a rejoin during a newer rollback
				ackRect = state.Rect;
				if (state.PendingClients.Count == 0)
					_pendingAcksByWorld.Remove(worldId);
			}

			string actor = DedicatedDiagnostics.FormatActor(peerId);
			if (success)
			{
				DebugConsole.Log($"[LiveWorldSwap] Client {actor} completed live swap #{swapId} on w{worldId}.");
				try
				{
					OxySyncManager.SendDirtyCatchUpToPlayer(peerId);
					Networking.Synchronization.LogicTickBundleSync.OnLiveSwapAck(peerId); // Slice 4: a fresh logic keyframe
					if (ackRect.HasValue)
					{
						ONI_Together.Networking.Packets.World.Buildings.RequestOperationalStatePacket.SendWorldToPlayer(peerId, ackRect.Value);
						ONI_Together.Networking.Packets.World.FogRevealSyncManager.SendWorldEmitterRevealsToPlayer(peerId, ackRect.Value);
					}
					ConduitFlowSyncer.ForceRefreshForPlayer(peerId);
					SolidConduitSyncer.ForceRefreshForPlayer(peerId);
					CellDeltaSyncer.ForceViewportCatchUpForPlayer(peerId);
					SuitTankSyncManager.SendJoinSnapshot(peerId);
				}
				catch (Exception ex)
				{
					DebugConsole.LogWarning($"[LiveWorldSwap] Post-ACK catch-up for {actor} failed: {ex.Message}");
				}
			}
			else
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] Client {actor} reported live swap #{swapId} w{worldId} failure ('{error}'); triggering solo zero-pause Hot-Join recovery for ONLY this client.");
				if (MultiplayerSession.ConnectedPlayers.TryGetValue(peerId, out var player) && player?.Connection != null)
				{
					ReadyManager.SetPlayerReadyState(player, Networking.States.ClientReadyState.Loading);
					NetworkConfig.TransportServer?.MarkClientLoading(peerId, player.PlayerName);
					SaveFileRequestPacket.SendSaveFile(peerId, forceStandardPause: false);
				}
			}
		}

		// ---- Host & Client Coroutine Drivers ----------------------------------------------------------------

		private static IEnumerator ExecuteHostSwapCoroutine(
			LiveWorldSwapPayload payload,
			Func<string?> buildFallbackSplicedSavePath,
			string preReloadPath,
			string overlayLabel)
		{
			// While the planet is taken apart and rebuilt (over several frames) no save may start: the game's own ones wait for
			// this blocker, the mod's ask SavesBlocked. The finally also covers an exception outside the guarded phases.
			var cluster = ClusterManager.Instance;
			int saveBlocker = cluster != null ? cluster.AddSaveBlocker("LiveWorldSwap") : 0;
			try
			{
				var steps = RunHostSwap(payload, buildFallbackSplicedSavePath, preReloadPath, overlayLabel);
				while (steps.MoveNext())
					yield return steps.Current;
			}
			finally
			{
				LiveWorldSwapGuard.EndSwap();
				_isSwapRunning = false;
				if (saveBlocker != 0 && cluster != null && !_worldBroken)
					cluster.RemoveSaveBlocker(saveBlocker);
			}
		}

		private static IEnumerator RunHostSwap(
			LiveWorldSwapPayload payload,
			Func<string?> buildFallbackSplicedSavePath,
			string preReloadPath,
			string overlayLabel)
		{
			var sw = Stopwatch.StartNew();
			byte[]? compressedPayload = null;
			uint adler32 = 0;
			Exception? failure = null;

			try
			{
				compressedPayload = payload.ToCompressedBytes();
				if (compressedPayload.Length > LiveWorldSwapRules.MaxWireCompressedBytes)
					throw new InvalidOperationException($"Compressed swap payload ({compressedPayload.Length} B) exceeds limit.");
				adler32 = SingleWorldSaveSplicer.ComputeAdler32(compressedPayload);
			}
			catch (Exception ex)
			{
				failure = ex;
			}

			// Collect currently ready remote clients and arm the per-world ACK broadcast hold BEFORE
			// Phase 1 starts so mid-swap/OnSpawn broadcasts for W never leak to clients still running old W.
			var initialClients = CollectReadyRemoteClients();
			if (initialClients.Count > 0)
			{
				_pendingAcksByWorld[payload.WorldId] = new PendingHostAckState
				{
					SwapId = payload.SwapId,
					WorldId = payload.WorldId,
					Rect = payload.Rect,
					StartedAt = MonotonicClock.Seconds,
					PendingClients = new HashSet<ulong>(initialClients),
				};
			}

			if (failure == null)
			{
				var swapEnum = ExecuteFivePhaseSwapCore(payload, isHost: true, err => failure = err);
				while (failure == null)
				{
					bool hasNext;
					try { hasNext = swapEnum.MoveNext(); }
					catch (Exception ex)
					{
						failure = ex;
						break;
					}
					if (!hasNext)
						break;
					yield return swapEnum.Current;
				}
			}

			bool worldTouched = LiveWorldSwapGuard.IsSwapping; // Phase 1 has begun
			LiveWorldSwapGuard.EndSwap();
			_isSwapRunning = false;

			if (failure != null)
			{
				_worldBroken = worldTouched; // keeps every save out until the fallback's reload replaced this world
				_pendingAcksByWorld.Remove(payload.WorldId);
				DebugConsole.LogError($"[LiveWorldSwap] Host live swap #{payload.SwapId} on w{payload.WorldId} failed ({failure.GetType().Name}: {failure.Message}); replacing the world by a reload.\n{failure}");
				JoinReplayManager.InvalidateAll("live-swap-fallback-reload");
				LoadFallback(payload, worldTouched, buildFallbackSplicedSavePath, preReloadPath, overlayLabel);
				yield break;
			}

			// Invalidate any in-flight hot-join sessions whose snapshot predates this swap (they will
			// cleanly retry a fresh zero-pause snapshot on Ready without pausing teammates).
			JoinReplayManager.InvalidateAll($"live-world-swap-w{payload.WorldId}");

			// Refresh ready remote clients after the 5-phase swap and reset StartedAt so the ACK timeout starts at stream time.
			var targetClients = CollectReadyRemoteClients();

			DebugConsole.Log(string.Format(
				CultureInfo.InvariantCulture,
				"[LiveWorldSwap] Host completed live swap #{0} on w{1} ('{2}') in {3:F1} ms (payload={4:F1} KiB compressed, targets={5}, timeShift=+{6:F1}s).",
				payload.SwapId,
				payload.WorldId,
				payload.WorldName,
				sw.Elapsed.TotalMilliseconds,
				(compressedPayload?.Length ?? 0) / 1024.0,
				targetClients.Count,
				payload.TimeDeltaT1MinusT0));

			try
			{
				OxySyncChat.AddSystemMessage($"{payload.RequesterName} 已无感热回档星球「{payload.WorldName}」至 {payload.CheckpointLabel}（其他星球零中断，按空格即可恢复运行）。");
			}
			catch { }

			if (targetClients.Count > 0 && compressedPayload != null && compressedPayload.Length > 0)
			{
				_pendingAcksByWorld[payload.WorldId] = new PendingHostAckState
				{
					SwapId = payload.SwapId,
					WorldId = payload.WorldId,
					Rect = payload.Rect,
					StartedAt = MonotonicClock.Seconds,
					PendingClients = new HashSet<ulong>(targetClients),
				};
				CoroutineRunner.RunOne(StreamSwapPayloadToClientsCoroutine(payload.SwapId, payload.WorldId, compressedPayload, adler32, targetClients));
			}
			else
			{
				_pendingAcksByWorld.Remove(payload.WorldId);
			}
		}

		/// <summary>
		/// Host: the swap failed. Loads the spliced save, else the save from right before the rollback; when neither can be
		/// loaded, the world stays paused and unsaved (SavesBlocked, the save blocker) and the players are told what to do.
		/// When the swap had not begun to change the planet, only the spliced save is of use: the world is as it was.
		/// </summary>
		private static void LoadFallback(LiveWorldSwapPayload payload, bool worldTouched, Func<string?> buildSplicedSave, string preReloadPath, string overlayLabel)
		{
			string? splicedPath = null;
			try { splicedPath = buildSplicedSave != null ? buildSplicedSave() : null; }
			catch (Exception ex) { DebugConsole.LogError($"[LiveWorldSwap] Building the fallback save failed: {ex}"); }
			bool spliceLeft = !string.IsNullOrEmpty(splicedPath) && File.Exists(splicedPath);
			bool preReloadLeft = worldTouched && !string.IsNullOrEmpty(preReloadPath) && File.Exists(preReloadPath);
			bool accepted = false;
			while (true)
			{
				string error;
				switch (SwapFallbackPlan.Next(spliceLeft, accepted, preReloadLeft))
				{
					case SwapFallbackStep.LoadSplice:
						spliceLeft = false;
						accepted = QuickCheckpointService.ReloadSplicedCheckpoint(splicedPath!, overlayLabel, out error);
						if (!accepted)
							DebugConsole.LogError($"[LiveWorldSwap] Loading the spliced save failed: {error}");
						break;
					case SwapFallbackStep.LoadPreReload:
						preReloadLeft = false;
						accepted = QuickCheckpointService.ReloadSplicedCheckpoint(preReloadPath, $"「{payload.WorldName}」回档失败，恢复到回档前", out error, keepSource: true);
						if (!accepted)
							DebugConsole.LogError($"[LiveWorldSwap] Loading the save from before the rollback failed: {error}");
						break;
					case SwapFallbackStep.HoldAndAlert when !worldTouched:
						DedicatedCommandHandler.BroadcastSystemNotice($"星球「{payload.WorldName}」没有回档成功，也没有任何改动，可以继续玩。请换一个检查点再试。");
						return;
					case SwapFallbackStep.HoldAndAlert:
						_brokenWorldId = payload.WorldId;
						MultiplayerPauseHold.Acquire(Shared.ServerMode.PauseHoldReason.HardSync, "live rollback failed");
						DebugConsole.LogError($"[LiveWorldSwap] w{payload.WorldId} is incomplete and no save could be loaded: the game is paused and will not be saved. Load a checkpoint (Ctrl+F9) or restart the server.");
						DedicatedCommandHandler.BroadcastSystemNotice($"严重：星球「{payload.WorldName}」回档失败，也无法自动读档。该星球现在不完整，已全局暂停并停止存档。请整服读取一个检查点（房主按 Ctrl+F9），或重启服务器（会载入上次的完整存档）。");
						return;
					default:
						return;
				}
			}
		}

		private static List<ulong> CollectReadyRemoteClients()
		{
			var targetClients = new List<ulong>();
			ulong hostId = MultiplayerSession.HostUserID;
			foreach (var kv in MultiplayerSession.ConnectedPlayers)
			{
				if (kv.Key != hostId && kv.Value?.Connection != null && kv.Value.ProtocolVerified
					&& kv.Value.readyState == Networking.States.ClientReadyState.Ready)
				{
					targetClients.Add(kv.Key);
				}
			}
			return targetClients;
		}

		private static IEnumerator StreamSwapPayloadToClientsCoroutine(
			int swapId,
			int worldId,
			byte[] compressed,
			uint adler32,
			List<ulong> clients)
		{
			const int chunkSize = LiveWorldSwapRules.DefaultChunkBytes;
			int totalChunks = (compressed.Length + chunkSize - 1) / chunkSize;
			var packets = new SingleWorldSwapChunkPacket[totalChunks];
			for (int idx = 0; idx < totalChunks; idx++)
			{
				int offset = idx * chunkSize;
				byte[] slice = new byte[Math.Min(chunkSize, compressed.Length - offset)];
				Buffer.BlockCopy(compressed, offset, slice, 0, slice.Length);
				packets[idx] = new SingleWorldSwapChunkPacket
				{
					SwapId = swapId,
					WorldId = worldId,
					ChunkIndex = idx,
					TotalChunks = totalChunks,
					TotalCompressedBytes = compressed.Length,
					Adler32 = adler32,
					Data = slice,
				};
			}

			// Channel 2 (BulkTransfer): up to 128 KiB a frame for a client in this network, a share of the upload for the others.
			double startedAt = MonotonicClock.Seconds;
			var paced = clients.ConvertAll(id => !Networking.Transfer.TcpFileTransferServer.IsLanClient(id)).ToArray();
			var schedule = new SwapUploadSchedule(totalChunks, paced, HighTickSettings.TotalServerUploadCapBytesPerSecond, startedAt);
			var failedSince = new double?[clients.Count];
			while (true)
			{
				if (!MultiplayerSession.IsHostInSession
					|| !_pendingAcksByWorld.TryGetValue(worldId, out var waiting) || waiting.SwapId != swapId)
					yield break;
				double now = MonotonicClock.Seconds;
				schedule.Frame(now, (client, chunk) =>
				{
					ulong cid = clients[client];
					if (!waiting.PendingClients.Contains(cid)
						|| !MultiplayerSession.ConnectedPlayers.TryGetValue(cid, out var p) || p?.Connection == null)
						return -1;
					if (!PacketSender.SendToPlayer(cid, packets[chunk], PacketSendMode.ReliableImmediateBulkTransfer))
					{
						// A missing piece leaves the client on the old planet forever: no complete assembly, no ACK.
						double firstFailure = failedSince[client] ?? now;
						failedSince[client] = firstFailure;
						if (now - firstFailure < 5.0)
							return SwapUploadSchedule.RetryNextFrame;
						OnHostReceivedClientAck(cid, swapId, worldId, success: false, error: "chunk-send-failed");
						return -1;
					}
					failedSince[client] = null;
					return packets[chunk].Data.Length;
				});
				// The wait for the clients' answers begins with the last piece.
				waiting.StartedAt = now;
				if (schedule.Done)
					break;
				yield return null;
			}

			DebugConsole.Log($"[LiveWorldSwap] Streamed swap #{swapId} w{worldId} ({totalChunks} chunks, {compressed.Length / 1024.0:F1} KiB) to {clients.Count} client(s) on Channel 2 in {MonotonicClock.Seconds - startedAt:F1}s.");
		}

		private static IEnumerator DrainClientSwapQueueCoroutine()
		{
			try
			{
				while (_pendingClientSwaps.Count > 0)
				{
					var payload = _pendingClientSwaps.Dequeue();
					var sw = Stopwatch.StartNew();
					Exception? failure = null;

					var swapEnum = ExecuteFivePhaseSwapCore(payload, isHost: false, err => failure = err);
					while (failure == null)
					{
						bool hasNext;
						try { hasNext = swapEnum.MoveNext(); }
						catch (Exception ex)
						{
							failure = ex;
							break;
						}
						if (!hasNext)
							break;
						yield return swapEnum.Current;
					}

					LiveWorldSwapGuard.EndSwap();

					if (failure != null)
					{
						DebugConsole.LogError($"[LiveWorldSwap] Client live swap #{payload.SwapId} on w{payload.WorldId} failed: {failure}");
						ReportClientSwapOutcome(payload.SwapId, payload.WorldId, success: false, $"{failure.GetType().Name}: {failure.Message}");
					}
					else
					{
						DebugConsole.Log(string.Format(
							CultureInfo.InvariantCulture,
							"[LiveWorldSwap] Client completed live swap #{0} on w{1} ('{2}') in {3:F1} ms.",
							payload.SwapId,
							payload.WorldId,
							payload.WorldName,
							sw.Elapsed.TotalMilliseconds));
						ReportClientSwapOutcome(payload.SwapId, payload.WorldId, success: true, null);
						if (ClusterManager.Instance != null && ClusterManager.Instance.activeWorldId == payload.WorldId)
							WorldTimelineService.ShowLocalToast($"星球「{payload.WorldName}」已完成无感热回档（按空格恢复运行）。");
					}
				}
			}
			finally
			{
				LiveWorldSwapGuard.EndSwap();
				_isSwapRunning = false;
			}
		}

		// ---- Shared 5-Phase Multi-Frame Swap Engine (Host & Client Identical) -------------------------------

		private static IEnumerator ExecuteFivePhaseSwapCore(
			LiveWorldSwapPayload payload,
			bool isHost,
			Action<Exception> onError)
		{
			int worldId = payload.WorldId;
			WorldRect rect = payload.Rect;
			if (Grid.WidthInCells != payload.GridWidth || Grid.HeightInCells != payload.GridHeight)
			{
				onError(new InvalidOperationException($"Grid size mismatch during live swap: live={Grid.WidthInCells}x{Grid.HeightInCells}, payload={payload.GridWidth}x{payload.GridHeight}."));
				yield break;
			}

			var world = ClusterManager.Instance?.GetWorld(worldId);
			if (world == null || world.IsModuleInterior)
			{
				onError(new InvalidOperationException($"Invalid target WorldContainer w{worldId}."));
				yield break;
			}
			if (HasRocketOnWorld(rect, out string rocketName))
			{
				onError(new InvalidOperationException($"Rocket '{rocketName}' stands on w{worldId}; swapping the planet in place would delete it with its interior."));
				yield break;
			}

			// ==================== PHASE 1: CLEAN TEARDOWN OF PLANET W ====================
			var crossRefs = LiveWorldSwapCrossRefs.Capture(rect);
			LiveWorldSwapGuard.BeginSwap(worldId, rect);
			LiveWorldSwapGuard.SetSyncWorkScope(true);
			try
			{
				Phase1TeardownWorld(world, worldId, rect, isHost);
			}
			catch (Exception ex)
			{
				LiveWorldSwapGuard.SetSyncWorkScope(false);
				onError(ex);
				yield break;
			}
			LiveWorldSwapGuard.SetSyncWorkScope(false);

			// ==================== PHASE 2: DRAIN DESTROYED OBJECTS & SCRUB GRID ====================
			// Yield 2 frames so Unity finishes all OnDestroy/OnCleanUp callbacks and SimDLL drains native handle removals
			// while other planets (W_other) keep running smoothly at full frame rate!
			yield return null;
			yield return null;

			LiveWorldSwapGuard.SetSyncWorkScope(true);
			try
			{
				Phase2ScrubGridAfterDrain(rect);
			}
			catch (Exception ex)
			{
				LiveWorldSwapGuard.SetSyncWorkScope(false);
				onError(ex);
				yield break;
			}
			LiveWorldSwapGuard.SetSyncWorkScope(false);

			// ==================== PHASE 3: APPLY HISTORICAL SIMSAVE + PREFIX ====================
			LiveWorldSwapGuard.SetSyncWorkScope(true);
			try
			{
				Phase3ApplyHistoricalSimAndPrefix(payload);
				FlushSimMessagesZeroDt(rect);
			}
			catch (Exception ex)
			{
				LiveWorldSwapGuard.SetSyncWorkScope(false);
				onError(ex);
				yield break;
			}
			LiveWorldSwapGuard.SetSyncWorkScope(false);

			// Yield 1 frame so native SimDLL commits all ModifyCell / SetBackwallData / Radiation messages
			// with dt=0f, then pump GameDataUpdate* into Grid BEFORE Phase 4 spawns entities & Phase 5 WorldGenSpawner.
			yield return null;
			PumpSimDataToGridZeroDt();

			// ==================== PHASE 4: DESERIALIZE HISTORICAL W ENTITIES (1 FRAME) ====================
			LiveWorldSwapGuard.SetSyncWorkScope(true);
			LiveWorldSwapGuard.SetSpawningPhase(true);
			CountSpawnErrors(true);
			var restored = new List<GameObject>();
			try
			{
				Phase4DeserializeHistoricalEntities(payload, isHost, restored);
			}
			catch (Exception ex)
			{
				CountSpawnErrors(false);
				LiveWorldSwapGuard.SetSpawningPhase(false);
				LiveWorldSwapGuard.SetSyncWorkScope(false);
				onError(ex);
				yield break;
			}
			LiveWorldSwapGuard.SetSpawningPhase(false);
			LiveWorldSwapGuard.SetSyncWorkScope(false);

			// ==================== PHASE 5: YIELD FOR OnSpawn() & REBUILD DERIVED STATE ====================
			// Yield 1 frame so Unity executes Start() -> KMonoBehaviour.OnSpawn() on every deserialized entity
			// (SimCellOccupier, MinionAssignablesProxy, Geyser, Conduit, SolidConduit, BuildingComplete, NetworkIdentity).
			yield return null;

			CountSpawnErrors(false);
			if (_spawnErrors > 0)
				DebugConsole.LogWarning($"[LiveWorldSwap] The game logged {_spawnErrors} error(s) while {restored.Count} restored objects of w{worldId} spawned (see above).");
			if (LiveWorldSwapRules.SpawnFailed(restored.Count, _spawnErrors))
			{
				onError(new InvalidOperationException($"{_spawnErrors} errors while {restored.Count} objects of w{worldId} spawned; the planet cannot be trusted."));
				yield break;
			}

			LiveWorldSwapGuard.SetSyncWorkScope(true);
			try
			{
				Phase5RebuildDerivedSystems(payload, world, isHost, restored);
				crossRefs.Restore(worldId);
				LiveWorldSwapCrossRefs.RepairWarpConduits(rect);
				ONI_Together.Patches.World.SimCellOccupierPropertyBarrier.FlushPending();
				FlushSimMessagesZeroDt(rect);
			}
			catch (Exception ex)
			{
				LiveWorldSwapGuard.SetSyncWorkScope(false);
				onError(ex);
				yield break;
			}
			LiveWorldSwapGuard.SetSyncWorkScope(false);

			// Final zero-dt SimDLL pump so Phase 5 SimCellOccupier tile registrations are committed even while paused.
			yield return null;
			PumpSimDataToGridZeroDt();
		}

		private static void FlushSimMessagesZeroDt(WorldRect rect)
		{
			try
			{
				if (Grid.Visible == null || Grid.Visible.Length == 0)
					return;
				int minX = Math.Max(0, rect.OffsetX);
				int minY = Math.Max(0, rect.OffsetY);
				int maxX = Math.Min(Grid.WidthInCells, Math.Max(minX + 1, rect.MaxXExclusive));
				int maxY = Math.Min(Grid.HeightInCells - 1, Math.Max(minY + 1, rect.MaxYExclusive));
				var regions = new List<Game.SimActiveRegion>(1)
				{
					new Game.SimActiveRegion
					{
						region = new Pair<Vector2I, Vector2I>(new Vector2I(minX, minY), new Vector2I(maxX, maxY)),
						currentSunlightIntensity = 0f,
						currentCosmicRadiationIntensity = 0f,
					}
				};
				SimMessages.NewGameFrame(0f, regions);
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] FlushSimMessagesZeroDt warning: {ex.Message}");
			}
		}

		private static unsafe void PumpSimDataToGridZeroDt()
		{
			try
			{
				var game = Game.Instance;
				if (game == null)
					return;
				Sim.GameDataUpdate* update = game.StepTheSim(0f);
				if (update == null || update->numFramesProcessed <= 0)
					return;
				// As Game.UnsafeSim200ms after its own step: this step's liquid and surface changes of every planet are in this
				// update only. Unread, a machine elsewhere that was flooded in just this step would never notice.
				game.gameSolidInfo.AddRange(game.solidInfo);
				game.world.UpdateCellInfo(game.gameSolidInfo, game.callbackInfo, update->numSolidSubstanceChangeInfo, update->solidSubstanceChangeInfo,
					update->numLiquidChangeInfo, update->liquidChangeInfo);
				game.gameSolidInfo.Clear();
				game.solidInfo.Clear();
				game.callbackInfo.Clear();
				game.callbackManagerManuallyReleasedHandles.Clear();
				Pathfinding.Instance.UpdateNavGrids();
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] PumpSimDataToGridZeroDt warning: {ex.Message}");
			}
		}

		private static void Phase1TeardownWorld(WorldContainer world, int worldId, WorldRect rect, bool isHost)
		{
			// 1. Ensure planet W is frozen immediately (never touches W_other!).
			var timeline = WorldTimelineState.Instance;
			if (timeline != null)
			{
				double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
				timeline.Model.PauseWorld(worldId, WorldPauseReason.Player, now, now);
				WorldTimelineService.RebuildFastLookupFromModel(timeline.Model, timeline.IsEnabled);
			}

			// 2. Deselect ONLY if local player currently selected an entity inside W (never disturbs W_other!).
			if (SelectTool.Instance != null && SelectTool.Instance.selected != null)
			{
				int selWorld = WorldTimelineService.TryResolveGameObjectWorldId(SelectTool.Instance.selected.gameObject);
				if (selWorld == worldId)
					SelectTool.Instance.Select(null, true);
			}

			// 3. Cancel chores and purge GameScheduler timers for W.
			try { world.CancelChores(); }
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] CancelChores(w{worldId}) warning: {ex.Message}"); }
			WorldTimelineService.PurgeWorldSchedulerState(worldId);

			// 4. Empty all gas/liquid/solid conduits inside W BEFORE destroying conduit buildings so OnCleanUp spills ZERO matter!
			var game = Game.Instance;
			if (game != null)
			{
				int width = Grid.WidthInCells;
				int minX = Math.Max(0, rect.OffsetX);
				int maxX = Math.Min(Grid.WidthInCells, rect.MaxXExclusive);
				int minY = Math.Max(0, rect.OffsetY);
				int maxY = Math.Min(Grid.HeightInCells, rect.MaxYExclusive);

				if (!isHost)
					SolidConduitSyncer.OnWorldLiveSwapped(rect, clearClientVisualsInRect: true);

				for (int y = minY; y < maxY; y++)
				{
					int row = y * width;
					for (int x = minX; x < maxX; x++)
					{
						int cell = row + x;
						if (game.gasConduitFlow != null)
							game.gasConduitFlow.SetContents(cell, ConduitFlow.ConduitContents.Empty);
						if (game.liquidConduitFlow != null)
							game.liquidConduitFlow.SetContents(cell, ConduitFlow.ConduitContents.Empty);
						if (game.solidConduitFlow != null)
						{
							var scContents = game.solidConduitFlow.GetContents(cell);
							if (scContents.pickupableHandle.IsValid())
							{
								var p = game.solidConduitFlow.RemovePickupable(cell);
								if (p != null && p.gameObject != null && !p.gameObject.IsNullOrDestroyed())
								{
									LiveWorldSwapGuard.TrackDestroying(p.gameObject);
									Util.KDestroyGameObject(p.gameObject);
								}
							}
						}
					}
				}
			}

			// 5. Collect EVERY live SaveLoadRoot belonging to W (matching SingleWorldSaveSplicer ownership rules!).
			var targetObjects = CollectLiveWorldEntities(rect);

			// 6. Prepare teardown suppression on all collected entities (prevent SimCellOccupier vacuum replace,
			//    KAnimGraphTileVisualizer cleanup churn, Assignment unassign spam, Equipment.UnequipAll, and Storage.DropAll spills).
			//    Destroy order: (1) Equippables & stored Pickupables first, (2) buildings/dupes/world objects, (3) MinionAssignablesProxy last.
			var equipAndItemsFirst = new List<GameObject>();
			var primaryToDestroy = new List<GameObject>(targetObjects.Count);
			var proxiesToDestroyLast = new List<GameObject>();
			bool prevAssignApplying = ONI_Together.Networking.Packets.World.AssignmentPacket.IsApplying;
			ONI_Together.Networking.Packets.World.AssignmentPacket.IsApplying = true;
			try
			{
				var kpidTracker = KPrefabIDTracker.Get();
				for (int i = 0; i < targetObjects.Count; i++)
				{
					var go = targetObjects[i];
					if (go == null || go.IsNullOrDestroyed())
						continue;

					LiveWorldSwapGuard.TrackDestroying(go);

					// StandardWorker does not override OnCleanUp(), so its passerbyReactable survives teardown in
					// GameScenePartitioner and later invokes GetReactionEffect on a destroyed component (ThrowDestroyed NRE).
					if (StandardWorkerPasserbyReactableField != null && go.TryGetComponent<StandardWorker>(out var worker) && worker != null)
					{
						try
						{
							if (StandardWorkerPasserbyReactableField.GetValue(worker) is Reactable reactable)
								reactable.Cleanup();
							StandardWorkerPasserbyReactableField.SetValue(worker, null);
						}
						catch { }
					}

					// Explicitly unregister every torn-down entity (including inactive Storage items whose Awake/OnDestroy
					// may never run) so no zombie destroyed KPrefabID remains in KPrefabIDTracker before Phase 4.
					if (kpidTracker != null && go.TryGetComponent<KPrefabID>(out var tearKpid) && tearKpid != null && tearKpid.InstanceID != -1)
						kpidTracker.Unregister(tearKpid);

					if (go.TryGetComponent<SimCellOccupier>(out var sco) && sco != null && SimCellOccupierCallDestroyRef != null)
						SimCellOccupierCallDestroyRef(sco) = false;

					if (go.TryGetComponent<KAnimGraphTileVisualizer>(out var tileVis) && tileVis != null)
						tileVis.skipCleanup = true;

					var storages = go.GetComponents<Storage>();
					if (storages != null)
					{
						for (int s = 0; s < storages.Length; s++)
						{
							var st = storages[s];
							if (st == null || st.items == null || st.items.Count == 0)
								continue;
							for (int k = st.items.Count - 1; k >= 0; k--)
							{
								var item = st.items[k];
								if (item != null && !item.IsNullOrDestroyed())
									LiveWorldSwapGuard.TrackDestroying(item);
							}
							st.items.Clear();
						}
					}

					if (go.GetComponent<MinionAssignablesProxy>() != null)
						proxiesToDestroyLast.Add(go);
					else if (go.GetComponent<Equippable>() != null || go.GetComponent<Pickupable>() != null)
						equipAndItemsFirst.Add(go);
					else
						primaryToDestroy.Add(go);
				}

				for (int i = 0; i < equipAndItemsFirst.Count; i++)
				{
					var go = equipAndItemsFirst[i];
					if (go != null && !go.IsNullOrDestroyed())
						Util.KDestroyGameObject(go);
				}

				for (int i = 0; i < primaryToDestroy.Count; i++)
				{
					var go = primaryToDestroy[i];
					if (go != null && !go.IsNullOrDestroyed())
						Util.KDestroyGameObject(go);
				}

				for (int i = 0; i < proxiesToDestroyLast.Count; i++)
				{
					var go = proxiesToDestroyLast[i];
					if (go != null && !go.IsNullOrDestroyed())
						Util.KDestroyGameObject(go);
				}

				// Purge destroyed/stale Schedulable refs from all schedules immediately so Phase 5 RestoreSchedulesForWorld
				// never leaves ghost entries pointing at old pre-swap duplicants (a duplicant is a Pickupable: it is not in primaryToDestroy).
				ScrubDestroyedScheduleRefs(targetObjects);
			}
			finally
			{
				ONI_Together.Networking.Packets.World.AssignmentPacket.IsApplying = prevAssignApplying;
			}

			// 7. Clear W entries from global scene managers (EntombedItemManager, WorldGenSpawner, FallingWater, BubbleManager, UnstableGroundManager).
			ClearLiveGlobalManagersForWorld(worldId, rect);

			// 8. Clear mod-side syncers/caches for W.
			EntityReconciler.OnWorldLiveSwapped();
			StorageReconciler.OnWorldLiveSwapped();
		}

		/// <summary>
		/// Who an equippable belongs to. After a load the game sets the assignee again only for worn equipment; for the rest
		/// (and in the save) it is the stored reference.
		/// </summary>
		private static IAssignableIdentity? AssigneeOf(Equippable equippable)
		{
			if (equippable.assignee != null)
				return equippable.assignee;
			var stored = equippable.assignee_identityRef?.Get();
			return stored != null ? stored.GetComponent<IAssignableIdentity>() : null;
		}

		private static List<GameObject> CollectLiveWorldEntities(WorldRect rect)
		{
			var result = new List<GameObject>(1024);
			var seenIds = new HashSet<int>();
			var targetDupeInstanceIds = new HashSet<int>();
			var targetProxyInstanceIds = new HashSet<int>();
			var targetStoredMinionInstanceIds = new HashSet<int>();
			var protectedPrefabIds = BuildProtectedPrefabIdSet();

			// Collect ONLY live registered scene instances from SaveManager.GetLists() (+ live minion/proxy registries).
			// CRITICAL: NEVER use Unity FindObjectsByType<SaveLoadRoot>(FindObjectsInactive.Include) — inactive prefab
			// templates in Assets.Prefabs sit at (0,0,0) inside world 0's bounding box and would be destroyed when
			// rolling back w0!
			var allRoots = new List<SaveLoadRoot>(4096);
			var seenRootIds = new HashSet<int>();
			void AddRootCandidate(SaveLoadRoot? slr)
			{
				if (slr == null || slr.gameObject == null || slr.gameObject.IsNullOrDestroyed())
					return;
				if (IsProtectedSingletonOrStarmap(slr.gameObject, protectedPrefabIds))
					return;
				if (seenRootIds.Add(slr.gameObject.GetInstanceID()))
					allRoots.Add(slr);
			}

			var saveLists = SaveLoader.Instance?.saveManager?.GetLists();
			if (saveLists != null)
			{
				foreach (var kv in saveLists)
				{
					var list = kv.Value;
					if (list == null)
						continue;
					for (int i = 0; i < list.Count; i++)
						AddRootCandidate(list[i]);
				}
			}

			// TryPlant activates the plant immediately, but SaveLoadRoot registers only in Start.
			// Util.KInstantiate already registered its id. Include that frame's plants in teardown
			// (not the preflight save counts) before they can start in the replacement world.
			if (LiveWorldSwapGuard.IsSwapping && LiveWorldSwapGuard.TryGetKPrefabIdMap(KPrefabIDTracker.Get()) is { } tracked)
			{
				foreach (var id in tracked.Values)
				{
					if (id == null || !id.HasTag(GameTags.Plant) || !id.gameObject.activeInHierarchy)
						continue;
					if (id.TryGetComponent<SaveLoadRoot>(out var root) && root != null && !root.isSpawned)
						AddRootCandidate(root);
				}
			}

			// Belt-and-suspenders: also scan live minion/proxy component registries in case any instance was unregistered.
			var proxies = global::Components.MinionAssignablesProxy?.Items;
			if (proxies != null)
			{
				for (int i = 0; i < proxies.Count; i++)
				{
					var p = proxies[i];
					if (p != null && p.TryGetComponent<SaveLoadRoot>(out var slr))
						AddRootCandidate(slr);
				}
			}
			var storedMinions = global::Components.StoredMinionIdentities?.Items;
			if (storedMinions != null)
			{
				for (int i = 0; i < storedMinions.Count; i++)
				{
					var sm = storedMinions[i];
					if (sm != null && sm.TryGetComponent<SaveLoadRoot>(out var slr))
						AddRootCandidate(slr);
				}
			}

			// First pass: identify dupes & StoredMinionIdentity IDs inside W.
			for (int i = 0; i < allRoots.Count; i++)
			{
				var slr = allRoots[i];
				var go = slr.gameObject;

				var pos = go.transform.position;
				if (!rect.ContainsPosition(pos.x, pos.y))
					continue;

				if (go.GetComponent<MinionIdentity>() != null && go.TryGetComponent<KPrefabID>(out var dk) && dk != null && dk.InstanceID != 0)
					targetDupeInstanceIds.Add(dk.InstanceID);

				if (go.TryGetComponent<MinionStorage>(out var ms) && ms != null && ms.serializedMinions != null)
				{
					for (int k = 0; k < ms.serializedMinions.Count; k++)
					{
						var r = ms.serializedMinions[k].serializedMinion;
						if (r != null && r.id > 0)
						{
							targetStoredMinionInstanceIds.Add(r.id);
							targetDupeInstanceIds.Add(r.id);
						}
					}
				}
			}

			// Second pass: collect MinionAssignablesProxy IDs belonging to W's dupes.
			for (int i = 0; i < allRoots.Count; i++)
			{
				var go = allRoots[i].gameObject;
				if (go.TryGetComponent<MinionAssignablesProxy>(out var proxy) && proxy != null)
				{
					// MinionStorage creates all stored identities at Vector3.zero, even on other planets.
					// The first pass already included the ids held by this planet's storage.
					if (targetDupeInstanceIds.Contains(proxy.target_instance_id)
						&& go.TryGetComponent<KPrefabID>(out var pk) && pk != null && pk.InstanceID != 0)
						targetProxyInstanceIds.Add(pk.InstanceID);
				}
			}

			// Third pass: collect all live roots owned by W.
			for (int i = 0; i < allRoots.Count; i++)
			{
				var go = allRoots[i].gameObject;

				bool owned = false;
				if (go.TryGetComponent<MinionAssignablesProxy>(out var proxy) && proxy != null)
				{
					owned = go.TryGetComponent<KPrefabID>(out var pk) && pk != null && targetProxyInstanceIds.Contains(pk.InstanceID);
				}
				else if (go.GetComponent<StoredMinionIdentity>() != null)
				{
					owned = go.TryGetComponent<KPrefabID>(out var sk) && sk != null && targetStoredMinionInstanceIds.Contains(sk.InstanceID);
				}
				else if (go.TryGetComponent<Equippable>(out var eq) && eq != null && AssigneeOf(eq) is KMonoBehaviour assignee)
				{
					// Match the saved assignee reference directly. A public group has no such reference;
					// GetSoleOwner can name its only member or dereference a proxy whose target is gone.
					owned = assignee != null && assignee.TryGetComponent<KPrefabID>(out var ok) && ok != null
						&& (targetProxyInstanceIds.Contains(ok.InstanceID) || targetDupeInstanceIds.Contains(ok.InstanceID));
				}
				else if (go.TryGetComponent<Pickupable>(out var pick) && pick != null && pick.storage != null)
				{
					// Stored items are owned through their container Storage (fourth-pass BFS), never by raw (0,0,0) coordinates!
					owned = false;
				}
				else
				{
					var pos = go.transform.position;
					if (pos.x == 0f && pos.y == 0f && pos.z == 0f
						&& go.GetComponent<PrimaryElement>() == null
						&& go.GetComponent<BuildingComplete>() == null
						&& go.GetComponent<BuildingUnderConstruction>() == null
						&& go.GetComponent<MinionIdentity>() == null
						&& go.GetComponent<Equippable>() == null
						&& go.GetComponent<Pickupable>() == null
						&& go.GetComponent<Diggable>() == null)
					{
						owned = false;
					}
					else
					{
						owned = rect.ContainsPosition(pos.x, pos.y);
					}
				}

				if (owned && seenIds.Add(go.GetInstanceID()))
					result.Add(go);
			}

			// Fourth pass (BFS closure): recursively include EVERY item inside Storage.items, Equipment.Slots,
			// and child SaveLoadRoot transforms owned by W's collected objects (e.g. worn Atmo Suit internal O2/CO2
			// canisters positioned at (0,0,0) under MinionAssignablesProxy!). Prevents ANY stored/worn item from
			// escaping teardown and spilling into world 0 at (0,0,0).
			var queue = new Queue<GameObject>(result);
			while (queue.Count > 0)
			{
				var cur = queue.Dequeue();
				if (cur == null || cur.IsNullOrDestroyed())
					continue;

				var storages = cur.GetComponents<Storage>();
				if (storages != null)
				{
					for (int s = 0; s < storages.Length; s++)
					{
						var st = storages[s];
						if (st == null || st.items == null)
							continue;
						for (int k = 0; k < st.items.Count; k++)
						{
							var item = st.items[k];
							if (item != null && !item.IsNullOrDestroyed() && !IsProtectedSingletonOrStarmap(item, protectedPrefabIds) && seenIds.Add(item.GetInstanceID()))
							{
								result.Add(item);
								queue.Enqueue(item);
							}
						}
					}
				}

				if (cur.TryGetComponent<Repairable>(out var rep) && rep != null)
				{
					var proxy = RepairableStorageProxyField?.GetValue(rep) as Storage;
					if (proxy != null && proxy.gameObject != null && !proxy.gameObject.IsNullOrDestroyed()
						&& !IsProtectedSingletonOrStarmap(proxy.gameObject, protectedPrefabIds)
						&& seenIds.Add(proxy.gameObject.GetInstanceID()))
					{
						result.Add(proxy.gameObject);
						queue.Enqueue(proxy.gameObject);
					}
				}

				if (cur.TryGetComponent<Equipment>(out var equip) && equip != null && equip.Slots != null)
				{
					for (int s = 0; s < equip.Slots.Count; s++)
					{
						var a = equip.Slots[s]?.assignable;
						if (a != null && a.gameObject != null && !a.gameObject.IsNullOrDestroyed()
							&& !IsProtectedSingletonOrStarmap(a.gameObject, protectedPrefabIds) && seenIds.Add(a.gameObject.GetInstanceID()))
						{
							result.Add(a.gameObject);
							queue.Enqueue(a.gameObject);
						}
					}
				}

				var tr = cur.transform;
				if (tr != null)
				{
					int childCount = tr.childCount;
					for (int c = 0; c < childCount; c++)
					{
						var childTr = tr.GetChild(c);
						if (childTr == null || childTr.gameObject == null || childTr.gameObject.IsNullOrDestroyed())
							continue;
						var childGo = childTr.gameObject;
						if ((childGo.GetComponent<SaveLoadRoot>() != null || childGo.GetComponent<Pickupable>() != null || childGo.GetComponent<Equippable>() != null)
							&& !IsProtectedSingletonOrStarmap(childGo, protectedPrefabIds) && seenIds.Add(childGo.GetInstanceID()))
						{
							result.Add(childGo);
							queue.Enqueue(childGo);
						}
					}
				}
			}

			return result;
		}

		private static HashSet<int> BuildProtectedPrefabIdSet()
		{
			var set = new HashSet<int>();
			try
			{
				var prefabs = Assets.Prefabs;
				if (prefabs != null)
				{
					for (int i = 0; i < prefabs.Count; i++)
					{
						var kp = prefabs[i];
						if (kp != null && kp.gameObject != null)
							set.Add(kp.gameObject.GetInstanceID());
					}
				}
			}
			catch { }
			return set;
		}

		private static bool IsProtectedSingletonOrStarmap(GameObject go, HashSet<int>? protectedPrefabIds = null)
		{
			if (go == null)
				return true;
			if (!go.scene.IsValid())
				return true;
			if (protectedPrefabIds != null && protectedPrefabIds.Contains(go.GetInstanceID()))
				return true;
			if (go.TryGetComponent<KPrefabID>(out var kpid) && kpid != null)
			{
				var sm = SaveLoader.Instance?.saveManager;
				if (sm != null && ReferenceEquals(sm.GetPrefab(kpid.PrefabTag), go))
					return true;
				if (ReferenceEquals(Assets.GetPrefab(kpid.PrefabTag), go))
					return true;
			}
			if (SaveGame.Instance != null && ReferenceEquals(go, SaveGame.Instance.gameObject))
				return true;
			if (Game.Instance != null && ReferenceEquals(go, Game.Instance.gameObject))
				return true;
			if (ClusterManager.Instance != null && ReferenceEquals(go, ClusterManager.Instance.gameObject))
				return true;
			if (Assets.instance != null && ReferenceEquals(go, Assets.instance.gameObject))
				return true;
			if (go.GetComponent<WorldContainer>() != null
				|| go.GetComponent<ClusterGridEntity>() != null
				|| go.GetComponent<Clustercraft>() != null
				|| go.GetComponent<ClusterTraveler>() != null
				|| go.GetComponent<StarmapHexCellInventory>() != null)
			{
				return true;
			}
			return false;
		}

		private static void ClearLiveGlobalManagersForWorld(int worldId, WorldRect rect)
		{
			int gridWidth = Grid.WidthInCells;

			// 1. EntombedItemManager
			try
			{
				var eim = SaveGame.Instance != null ? SaveGame.Instance.GetComponent<EntombedItemManager>() : null;
				var glints = Game.Instance != null ? Game.Instance.GetComponent<EntombedItemVisualizer>() : null;
				if (eim != null && eim.cells != null)
				{
					for (int i = eim.cells.Count - 1; i >= 0; i--)
					{
						if (rect.ContainsCell(eim.cells[i], gridWidth))
						{
							if (glints != null)
								glints.RemoveItem(eim.cells[i]); // the manager does not tell it
							if (EntombedRemoveItemMethod != null)
								EntombedRemoveItemMethod.Invoke(eim, new object[] { i });
							else
							{
								eim.cells.RemoveAt(i);
								if (i < eim.elementIds.Count) eim.elementIds.RemoveAt(i);
								if (i < eim.masses.Count) eim.masses.RemoveAt(i);
								if (i < eim.temperatures.Count) eim.temperatures.RemoveAt(i);
								if (i < eim.diseaseIndices.Count) eim.diseaseIndices.RemoveAt(i);
								if (i < eim.diseaseCounts.Count) eim.diseaseCounts.RemoveAt(i);
							}
						}
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Clear EntombedItemManager w{worldId} warning: {ex.Message}"); }

			// 2. WorldGenSpawner
			try
			{
				var wgs = SaveGame.Instance != null ? SaveGame.Instance.worldGenSpawner : null;
				if (wgs != null && wgs.spawnables != null)
				{
					for (int i = wgs.spawnables.Count - 1; i >= 0; i--)
					{
						var sp = wgs.spawnables[i];
						if (sp != null && rect.ContainsCell(sp.cell, gridWidth))
						{
							try { sp.FreeResources(); } catch { }
							wgs.spawnables.RemoveAt(i);
						}
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Clear WorldGenSpawner w{worldId} warning: {ex.Message}"); }

			// 3. FallingWater
			try
			{
				var fw = GetFallingWaterInstance();
				if (fw != null && fw.physics != null && fw.particleProperties != null)
				{
					for (int i = fw.physics.Count - 1; i >= 0; i--)
					{
						var pos = fw.physics[i].position;
						if (rect.ContainsPosition(pos.x, pos.y))
						{
							fw.physics.RemoveAt(i);
							if (i < fw.particleProperties.Count)
								fw.particleProperties.RemoveAt(i);
						}
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Clear FallingWater w{worldId} warning: {ex.Message}"); }

			// 4. BubbleManager
			try
			{
				var bm = BubbleManager.instance;
				if (bm != null && bm.bubbles != null)
				{
					var toRemove = new List<BubbleManager.WorldArchetype>();
					foreach (var kv in bm.bubbles)
					{
						if (kv.Key.worldIdx == worldId)
							toRemove.Add(kv.Key);
					}
					for (int i = 0; i < toRemove.Count; i++)
						bm.bubbles.Remove(toRemove[i]);
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Clear BubbleManager w{worldId} warning: {ex.Message}"); }

			// 5. UnstableGroundManager
			try
			{
				var ugm = GetUnstableGroundManager();
				if (ugm != null)
				{
					if (ugm.fallingObjects != null)
					{
						for (int i = ugm.fallingObjects.Count - 1; i >= 0; i--)
						{
							var fo = ugm.fallingObjects[i];
							if (fo == null || fo.IsNullOrDestroyed() || rect.ContainsPosition(fo.transform.position.x, fo.transform.position.y))
							{
								ugm.fallingObjects.RemoveAt(i);
								if (fo != null && !fo.IsNullOrDestroyed())
								{
									LiveWorldSwapGuard.TrackDestroying(fo);
									Util.KDestroyGameObject(fo);
								}
							}
						}
					}
					if (ugm.pendingCells != null)
					{
						for (int i = ugm.pendingCells.Count - 1; i >= 0; i--)
						{
							if (rect.ContainsCell(ugm.pendingCells[i], gridWidth))
								ugm.pendingCells.RemoveAt(i);
						}
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Clear UnstableGroundManager w{worldId} warning: {ex.Message}"); }
		}

		private static void Phase2ScrubGridAfterDrain(WorldRect rect)
		{
			// The name displays of the destroyed duplicants and critters hold their navigators with their path grids; the game
			// drops them in NameDisplayScreen.LateUpdate, which a dedicated server skips.
			if (NameDisplayScreen.Instance != null)
				NameDisplayScreen.Instance.RemoveDestroyedEntries();

			NetworkIdentityRegistry.PurgeDestroyedEntries();
			int purgedKpids = LiveWorldSwapGuard.PurgeDestroyedKPrefabIdEntries();
			if (purgedKpids > 0)
				DebugConsole.Log($"[LiveWorldSwap] Phase 2 purged {purgedKpids} destroyed KPrefabIDTracker entry(s).");
			int purgedDayHandlers = PurgeDestroyedNewDayHandlers();
			if (purgedDayHandlers > 0)
				DebugConsole.Log($"[LiveWorldSwap] Phase 2 purged {purgedDayHandlers} new-day handler(s) of destroyed objects.");

			int width = Grid.WidthInCells;
			int minX = Math.Max(0, rect.OffsetX);
			int maxX = Math.Min(Grid.WidthInCells, rect.MaxXExclusive);
			int minY = Math.Max(0, rect.OffsetY);
			int maxY = Math.Min(Grid.HeightInCells, rect.MaxYExclusive);
			int numLayers = (int)ObjectLayer.NumLayers;
			var solidDestroyEvent = CellEventLogger.Instance != null ? CellEventLogger.Instance.SimCellOccupierDestroy : default;
			var game = Game.Instance;

			for (int y = minY; y < maxY; y++)
			{
				int row = y * width;
				for (int x = minX; x < maxX; x++)
				{
					int cell = row + x;
					Grid.Foundation[cell] = false;
					Grid.RenderedByWorld[cell] = true;
					Grid.HasDoor[cell] = false;
					Grid.HasLadder[cell] = false;
					Grid.HasPole[cell] = false;
					Grid.HasTube[cell] = false;
					Grid.HasNavTeleporter[cell] = false;
					Grid.HasTubeEntrance[cell] = false;
					Grid.HasSuitMarker[cell] = false;
					Grid.PreventIdleTraversal[cell] = false;
					Grid.BuildMasks[cell] &= ~Grid.BuildFlags.FakeFloor;
					Grid.DupePassable[cell] = false;
					Grid.DupeImpassable[cell] = false;
					Grid.CritterImpassable[cell] = false;
					Grid.IsTileUnderConstruction[cell] = false;
					// Normally cleared by the cancelled errands and the doors themselves; an exception on the way would leave them.
					Grid.Reserved[cell] = false;
					if (Grid.HasAccessDoor[cell])
						Grid.UnregisterRestriction(cell);
					game?.RemoveSolidChangedFilter(cell);
					Grid.SetSolid(cell, false, solidDestroyEvent);

					for (int layer = 0; layer < numLayers; layer++)
					{
						var existing = Grid.Objects[cell, layer];
						if (existing != null && !IsProtectedSingletonOrStarmap(existing))
							Grid.Objects[cell, layer] = null;
					}

					SimMessages.ClearCellProperties(cell, 0xFF);
					SimMessages.SetInsulation(cell, 1f);
					SimMessages.SetStrength(cell, 1, 1f);
				}
			}

			// Scrub all 6 UtilityNetworkManagers for rect so ZERO stale endpoints/items survive into Phase 4.
			ScrubAllUtilityNetworkManagersForRect(rect);
		}

		private static void ScrubAllUtilityNetworkManagersForRect(WorldRect rect)
		{
			var game = Game.Instance;
			if (game == null)
				return;

			ScrubUtilityNetworkManagerForRect(game.gasConduitSystem, rect);
			ScrubUtilityNetworkManagerForRect(game.liquidConduitSystem, rect);
			ScrubUtilityNetworkManagerForRect(game.solidConduitSystem, rect);
			ScrubUtilityNetworkManagerForRect(game.electricalConduitSystem, rect);
			ScrubUtilityNetworkManagerForRect(game.logicCircuitSystem, rect);
			ScrubUtilityNetworkManagerForRect(game.travelTubeSystem, rect);
		}

		private static void ScrubUtilityNetworkManagerForRect(IUtilityNetworkMgr? mgr, WorldRect rect)
		{
			if (mgr == null)
				return;
			try
			{
				int width = Grid.WidthInCells;
				var type = mgr.GetType();
				const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

				void RemoveDictEntries(string fieldName, bool isEndpoint)
				{
					var dict = type.GetField(fieldName, flags)?.GetValue(mgr) as IDictionary;
					if (dict == null || dict.Count == 0)
						return;
					var doomed = new List<KeyValuePair<int, object?>>();
					foreach (DictionaryEntry de in dict)
					{
						if (de.Key is int cell && rect.ContainsCell(cell, width))
							doomed.Add(new KeyValuePair<int, object?>(cell, de.Value));
					}
					for (int i = 0; i < doomed.Count; i++)
					{
						int cell = doomed[i].Key;
						try { mgr.RemoveFromNetworks(cell, doomed[i].Value, isEndpoint); }
						catch { }
						if (dict.Contains(cell))
							dict.Remove(cell);
					}
				}

				RemoveDictEntries("endpoints", isEndpoint: true);
				RemoveDictEntries("items", isEndpoint: false);

				void ClearNodeSet(string fieldName, bool isPhysical)
				{
					var nodes = type.GetField(fieldName, flags)?.GetValue(mgr) as HashSet<int>;
					if (nodes == null || nodes.Count == 0)
						return;
					var doomed = new List<int>();
					foreach (int cell in nodes)
					{
						if (rect.ContainsCell(cell, width))
							doomed.Add(cell);
					}
					for (int i = 0; i < doomed.Count; i++)
					{
						try { mgr.ClearCell(doomed[i], isPhysical); }
						catch { }
					}
				}

				ClearNodeSet("physicalNodes", isPhysical: true);
				ClearNodeSet("visualNodes", isPhysical: false);

				mgr.ForceRebuildNetworks();
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] ScrubUtilityNetworkManagerForRect({mgr.GetType().Name}) warning: {ex.Message}");
			}
		}

		private static void Phase3ApplyHistoricalSimAndPrefix(LiveWorldSwapPayload payload)
		{
			WorldRect rect = payload.Rect;
			int w = rect.Width;
			int h = rect.Height;
			int gridWidth = Grid.WidthInCells;
			int minX = Math.Max(0, rect.OffsetX);
			int maxX = Math.Min(Grid.WidthInCells, rect.MaxXExclusive);
			int minY = Math.Max(0, rect.OffsetY);
			int maxY = Math.Min(Grid.HeightInCells, rect.MaxYExclusive);

			byte[] mainRect = payload.SimMainRect;
			byte[] diseaseRect = payload.SimDiseaseRect;
			byte[] backwallRect = payload.SimBackwallRect;
			byte[] visRect = payload.GridVisibleRect;
			byte[] spawnRect = payload.GridSpawnableRect;
			byte[] dmgRect = payload.GridDamageRect;

			bool hasVis = visRect != null && visRect.Length == w * h;
			bool hasSpawn = spawnRect != null && spawnRect.Length == w * h;
			bool hasDmg = dmgRect != null && dmgRect.Length == w * h * 4;
			bool hasBackwall = backwallRect != null && backwallRect.Length == w * h * SimSaveSection.BytesPerCellBackwall;

			var diseases = Db.Get()?.Diseases;
			var worldDamage = WorldDamage.Instance;
			ushort vacuumIdx = ElementLoader.GetElementIndex(SimHashes.Vacuum);

			// Cache hash -> Element & diseaseHash -> byte index so inner loop is allocation-free & ultra-fast.
			var elemByHash = new Dictionary<int, Element>(ElementLoader.elements.Count);
			for (int i = 0; i < ElementLoader.elements.Count; i++)
			{
				var el = ElementLoader.elements[i];
				if (el != null)
					elemByHash[(int)el.id] = el;
			}

			var diseaseIdxByHash = new Dictionary<int, byte>();
			byte ResolveDiseaseIdx(int hash)
			{
				if (hash == 0 || hash == -1 || diseases == null)
					return byte.MaxValue;
				if (diseaseIdxByHash.TryGetValue(hash, out byte cached))
					return cached;
				byte idx = diseases.GetIndex(hash);
				diseaseIdxByHash[hash] = idx;
				return idx;
			}

			bool prevBackwallApplying = BackwallSyncPacket.IsApplying;
			BackwallSyncPacket.IsApplying = true;
			try
			{
				for (int y = minY; y < maxY; y++)
				{
					int gridRow = y * gridWidth;
					int localRow = (y - rect.OffsetY) * w;
					for (int x = minX; x < maxX; x++)
					{
						int cell = gridRow + x;
						int localIdx = localRow + (x - rect.OffsetX);

						int mOff = localIdx * SimSaveSection.BytesPerCellMain;
						int elemHash = BitConverter.ToInt32(mainRect, mOff);
						float rawTemp = BitConverter.ToSingle(mainRect, mOff + 4);
						float rawMass = BitConverter.ToSingle(mainRect, mOff + 8);
						float rawRad = BitConverter.ToSingle(mainRect, mOff + 12);

						Element? elem = elemByHash.TryGetValue(elemHash, out var resolvedEl) ? resolvedEl : null;
						ushort elemIdx = elem != null ? elem.idx : vacuumIdx;
						float mass = (rawMass < 0f || float.IsNaN(rawMass) || float.IsInfinity(rawMass)) ? 0f : rawMass;
						bool isZeroTempAllowed = elem != null
							&& (elem.id == SimHashes.Unobtanium || elem.id == SimHashes.Vacuum || elem.id == SimHashes.Void);
						float defaultTemp = elem != null ? elem.defaultValues.temperature : Shared.Sync.CellSyncSanitizer.FallbackTemperatureK;
						float temp = Shared.Sync.CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowed, mass, rawTemp, defaultTemp);

						int dOff = localIdx * SimSaveSection.BytesPerCellDisease;
						int disHash = BitConverter.ToInt32(diseaseRect, dOff);
						int disCount = BitConverter.ToInt32(diseaseRect, dOff + 4);
						byte disIdx = disCount > 0 ? ResolveDiseaseIdx(disHash) : byte.MaxValue;
						if (disIdx == byte.MaxValue)
							disCount = 0;

						if (!Shared.Sync.CellSyncSanitizer.ShouldSkipUnchangedZeroKPositiveMassCell(
							isZeroTempAllowed,
							Grid.ElementIdx[cell],
							elemIdx,
							Grid.Mass[cell],
							mass,
							Grid.Temperature[cell],
							temp))
						{
							SimMessages.ModifyCell(
								cell,
								elemIdx,
								temp,
								mass,
								disIdx,
								disCount,
								SimMessages.ReplaceType.Replace,
								do_vertical_solid_displacement: false,
								callbackIdx: -1);
						}

						// Restore Grid.Solid immediately from SIMSAVE so Phase 4 Pickupable.OnSpawn and Phase 5
						// WorldGenSpawner.AddSpawnable see exact historical solid tiles even while globally paused!
						Grid.SetSolid(cell, elem != null && elem.IsSolid, CellEventLogger.Instance != null ? CellEventLogger.Instance.SimMessagesSolid : default);

						if (!float.IsNaN(rawRad) && !float.IsInfinity(rawRad))
						{
							float radDelta = rawRad - Grid.Radiation[cell];
							if (Mathf.Abs(radDelta) > 0.01f)
								SimMessages.ModifyRadiationOnCell(cell, radDelta);
						}

						if (hasBackwall)
						{
							int bOff = localIdx * SimSaveSection.BytesPerCellBackwall;
							int bwHash = BitConverter.ToInt32(backwallRect, bOff);
							float bwMass = BitConverter.ToSingle(backwallRect, bOff + 4);
							float bwTemp = BitConverter.ToSingle(backwallRect, bOff + 8);
							if (bwMass < 0f || float.IsNaN(bwMass) || float.IsInfinity(bwMass))
								bwMass = 0f;
							ushort bwElemIdx = bwMass > 0f && elemByHash.TryGetValue(bwHash, out var bwEl) ? bwEl.idx : vacuumIdx;
							if (bwMass > 0f && (bwTemp <= 1f || float.IsNaN(bwTemp) || float.IsInfinity(bwTemp)))
								bwTemp = 293.15f;
							else if (bwMass <= 0f)
								bwTemp = 0f;
							SimMessages.SetBackwallData(cell, bwElemIdx, bwMass, bwTemp);
						}

						if (hasVis && Grid.Visible != null && cell < Grid.Visible.Length)
						{
							byte vis = visRect[localIdx];
							Grid.Visible[cell] = vis;
							// Grid.Revealed marks cells that already triggered GridVisibility.Reveal() as an origin,
							// not whether the cell is visible. Vanilla SaveLoader.Load starts with all false; marking
							// vis > 0 poisoned previously-visible halo cells so duplicants could never extend fog past them.
							Grid.Revealed[cell] = false;
						}

						if (hasSpawn && Grid.Spawnable != null && cell < Grid.Spawnable.Length)
							Grid.Spawnable[cell] = spawnRect[localIdx];

						if (hasDmg && worldDamage != null && Grid.Damage != null && cell < Grid.Damage.Length)
						{
							float dmg = BitConverter.ToSingle(dmgRect, localIdx * 4);
							if (float.IsNaN(dmg) || float.IsInfinity(dmg) || dmg < 0f)
								dmg = 0f;
							else if (dmg >= 1f)
								dmg = 0.9999f;
							// RestoreDamageToValue only decreases damage; live rollback must also restore higher historical damage.
							if (Mathf.Abs(Grid.Damage[cell] - dmg) > 0.0001f)
								Grid.Damage[cell] = dmg;
						}
					}
				}
			}
			finally
			{
				BackwallSyncPacket.IsApplying = prevBackwallApplying;
			}
		}

		private const int NewDayEvent = 631075836; // GameHashes.NewDay

		/// <summary>
		/// Operational subscribes to the clock's new-day event and never unsubscribes: every machine that was ever destroyed
		/// stays on that list. A rollback destroys thousands at once, so they are taken off here.
		/// </summary>
		private static int PurgeDestroyedNewDayHandlers()
		{
			try
			{
				var clock = GameClock.Instance;
				if (clock == null || clock.KObj == null || !clock.KObj.GetEventSystem(out var events) || !events.entryMap.TryGetValue(NewDayEvent, out var handlers))
					return 0;
				var dead = new List<int>();
				for (int i = 0; i < handlers.Count; i++)
				{
					var entry = handlers[i];
					if (entry.handler != null && entry.handler.Target is UnityEngine.Object target && target == null)
						dead.Add(entry.id);
				}
				for (int i = 0; i < dead.Count; i++)
					events.Unsubscribe(dead[i]);
				return dead.Count;
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] Purging new-day handlers failed: {ex.Message}");
				return 0;
			}
		}

		/// <summary>Adds the top-level objects it creates to <paramref name="restored"/>.</summary>
		private static void Phase4DeserializeHistoricalEntities(LiveWorldSwapPayload payload, bool isHost, List<GameObject> restored)
		{
			// 1. Load merged KSerialization directory (strict superset of live templates!).
			if (payload.MergedKSerializationDirectory != null && payload.MergedKSerializationDirectory.Length > 0)
				KSerialization.Manager.DeserializeDirectory(new FastReader(payload.MergedKSerializationDirectory));

			// 1b. Live KPrefabID collision avoidance. A long-running client allocates local KPrefabIDs (TargetLocator,
			//     EntityReconciler, StorageReconciler, etc.) independently of the host; on the host a checkpoint of another timeline
			//     (from before a full rollback) can hold ids given out again since. Instead of mutating the serialized payload
			//     (which would break opaque internal Ref<T> fields inside Geyser/StateMachine/planters/etc.), relocate any
			//     colliding already-live KPrefabID to a fresh ID above both spaces — live Ref<T>s on W_other already hold
			//     direct C# object references and read InstanceID dynamically via UpdateID().
			int effectiveMaxInstanceId = RelocateCollidingLiveIds(payload, isHost);

			// 2. Bump KPrefabID.NextUniqueID strictly above all deduplicated/relocated IDs so future runtime spawns never collide.
			int minNext = effectiveMaxInstanceId + 256;
			if (KPrefabID.NextUniqueID < minNext)
				KPrefabID.NextUniqueID = minNext;

			// 3. Stage WorldTimelineState entry + PendingTimeShiftSeconds BEFORE spawning so Geyser.OnSpawn() and
			//    RecreationTimeMonitor.RefreshTimes() pre-shift automatically on Frame 5, before old stamps are dropped!
			var timeline = WorldTimelineState.Instance;
			if (timeline != null)
			{
				double liveNow = GameClock.Instance != null ? GameClock.Instance.GetTime() : payload.GlobalTimeAtSwap;
				var entry = timeline.Model.GetOrCreate(payload.WorldId, payload.TargetActiveSeconds);
				entry.ActiveSeconds = payload.TargetActiveSeconds;
				entry.TotalPausedSeconds = payload.TargetTotalPausedSeconds;
				entry.PauseReason = WorldPauseReason.Player;
				entry.PausedSinceGlobalTime = liveNow;
				entry.PendingTimeShiftSeconds = payload.TimeDeltaT1MinusT0;
				WorldTimelineService.RebuildFastLookupFromModel(timeline.Model, timeline.IsEnabled);
			}

			// 4. Spawn Pass 1 (SimCellOccupier) + Pass 2 (Minion -> Proxy -> Regular/Equippable -> Sticker -> UnderConstruction)
			//    in ONE frame via Klei's native SaveLoadRoot.Load(prefab, reader).
			var saveManager = SaveLoader.Instance?.saveManager;
			using var recMs = new MemoryStream(4096);
			using var recW = new BinaryWriter(recMs, Encoding.UTF8, leaveOpen: true);

			int skippedMissingPrefab = 0;
			for (int g = 0; g < payload.EntityGroups.Count; g++)
			{
				var group = payload.EntityGroups[g];
				if (group.Records == null || group.Records.Count == 0)
					continue;

				Tag tag = TagManager.Create(group.PrefabTag);
				GameObject? prefab = saveManager != null ? saveManager.GetPrefab(tag) : null;
				if (prefab == null)
					prefab = Assets.GetPrefab(tag);
				if (prefab == null)
				{
					skippedMissingPrefab += group.Records.Count;
					DebugConsole.LogWarning($"[LiveWorldSwap] Missing prefab '{group.PrefabTag}' ({group.Records.Count} record(s) skipped).");
					continue;
				}

				for (int i = 0; i < group.Records.Count; i++)
				{
					recMs.SetLength(0);
					SingleWorldSaveSplicer.WriteSaveLoadRoot(recW, group.Records[i]);
					recW.Flush();

					var reader = new FastReader(recMs.ToArray());
					var root = SaveLoadRoot.Load(prefab, reader);
					if (root != null && root.gameObject != null)
					{
						TrackSpawningWithContents(root.gameObject);
						restored.Add(root.gameObject);
					}
				}
			}

			int totalExpected = restored.Count + skippedMissingPrefab;
			DebugConsole.Log($"[LiveWorldSwap] Phase 4 deserialized {restored.Count} entities on w{payload.WorldId} (missingPrefabs={skippedMissingPrefab}).");
			if (totalExpected > 0 && (restored.Count == 0 || skippedMissingPrefab * 4 >= totalExpected))
			{
				throw new InvalidOperationException($"Phase 4 aborted: too many missing prefabs ({skippedMissingPrefab}/{totalExpected}) on w{payload.WorldId}.");
			}
		}

		/// <summary>
		/// A restored object and everything stored in it. The stored items spawn a frame later as well, when the spawning phase is
		/// over; without their entry they would count as unknown to the clients, and taking one out would not be announced.
		/// </summary>
		private static void TrackSpawningWithContents(GameObject go)
		{
			LiveWorldSwapGuard.TrackSpawning(go);
			var storages = go.GetComponents<Storage>();
			for (int s = 0; s < storages.Length; s++)
			{
				var items = storages[s].items;
				for (int i = 0; items != null && i < items.Count; i++)
				{
					if (items[i] != null)
						TrackSpawningWithContents(items[i]);
				}
			}
		}

		/// <summary>
		/// Gives every live object whose id the payload also uses a fresh one, with the places that store the bare number.
		/// Returns the highest id taken by the payload or handed out here.
		/// </summary>
		private static int RelocateCollidingLiveIds(LiveWorldSwapPayload payload, bool isHost)
		{
			int maxId = payload.OutputMaxInstanceId;
			var incomingIds = SingleWorldSaveSplicer.CollectPayloadInstanceIds(payload, out int payloadMaxId);
			if (payloadMaxId > maxId)
				maxId = payloadMaxId;
			var liveIds = LiveWorldSwapGuard.SnapshotLiveKPrefabIds();
			var kpidMap = LiveWorldSwapGuard.TryGetKPrefabIdMap(KPrefabIDTracker.Get());
			if (liveIds.Count == 0 || kpidMap == null)
				return maxId;

			int nextId = Math.Max(KPrefabID.NextUniqueID, maxId + 1);
			var plan = LiveWorldSwapRules.PlanClientKPrefabIdRelocations(incomingIds, liveIds, ref nextId);
			if (plan.Count == 0)
				return maxId;

			int moved = 0;
			foreach (var kv in plan)
			{
				int oldId = kv.Key;
				int freshId = kv.Value;
				if (!kpidMap.TryGetValue(oldId, out var existing))
					continue;
				kpidMap.Remove(oldId);
				if (existing != null && !existing.IsNullOrDestroyed())
				{
					ChangeInstanceId(existing, freshId);
					kpidMap[freshId] = existing;
					moved++;
				}
			}
			var proxies = global::Components.MinionAssignablesProxy?.Items;
			if (proxies != null)
			{
				for (int p = 0; p < proxies.Count; p++)
				{
					var proxy = proxies[p];
					if (proxy != null && plan.TryGetValue(proxy.target_instance_id, out int newTid))
						proxy.target_instance_id = newTid;
				}
			}
			int doors = RemapDoorPermissions(plan);
			if (isHost)
				PodMailState.Instance?.Model.RemapItems(plan);
			if (moved > 0)
				DebugConsole.Log($"[LiveWorldSwap] {(isHost ? "Host" : "Client")} relocated {moved} colliding live KPrefabID(s) before w{payload.WorldId} swap (nextId={nextId}, door permissions={doors}).");
			return Math.Max(maxId, nextId);
		}

		/// <summary>
		/// The once-a-second updaters of plants and critters keep an object in one of their lists, chosen by its id, and look in
		/// that list again when it goes. With a new id it would stay in the old one for good, and every later update of the
		/// destroyed object would fail and stop the simulation of everything behind it. So it leaves before and joins after.
		/// </summary>
		private static void ChangeInstanceId(KPrefabID prefabId, int freshId)
		{
			var temperature = LeaveSlicedUpdates<TemperatureVulnerable>(prefabId);
			var pressure = LeaveSlicedUpdates<PressureVulnerable>(prefabId);
			var drowning = LeaveSlicedUpdates<DrowningMonitor>(prefabId);
			prefabId.InstanceID = freshId;
			JoinSlicedUpdates(temperature);
			JoinSlicedUpdates(pressure);
			JoinSlicedUpdates(drowning);
		}

		private static T? LeaveSlicedUpdates<T>(KPrefabID prefabId) where T : KMonoBehaviour, ISlicedSim1000ms
		{
			var updater = SlicedUpdaterSim1000ms<T>.instance;
			if (updater == null || !prefabId.TryGetComponent<T>(out var member) || !member.isSpawned)
				return null;
			updater.UnregisterUpdate1000ms(member);
			return member;
		}

		private static void JoinSlicedUpdates<T>(T? member) where T : KMonoBehaviour, ISlicedSim1000ms
		{
			if (member != null)
				SlicedUpdaterSim1000ms<T>.instance.RegisterUpdate1000ms(member);
		}

		/// <summary>Doors keep the permission of a single duplicant under its proxy's bare id, in their list and in the grid.</summary>
		private static int RemapDoorPermissions(Dictionary<int, int> plan)
		{
			int doors = 0;
			var buildings = global::Components.BuildingCompletes.Items;
			for (int i = 0; i < buildings.Count; i++)
			{
				var building = buildings[i];
				if (building == null || !building.TryGetComponent<AccessControl>(out var access))
					continue;
				var remapped = LiveWorldSwapRules.RemapKeys(access.savedPermissionsById, plan);
				if (remapped.Count == 0)
					continue;
				doors++;
				var cells = access.registeredBuildingCells;
				for (int c = 0; cells != null && c < cells.Length; c++)
				{
					if (!Grid.HasAccessDoor[cells[c]])
						continue;
					for (int r = 0; r < remapped.Count; r++)
						Grid.ClearRestriction(cells[c], remapped[r]);
				}
				access.RestorePermissions();
			}
			return doors;
		}

		private static void Phase5RebuildDerivedSystems(LiveWorldSwapPayload payload, WorldContainer world, bool isHost, List<GameObject> restored)
		{
			int worldId = payload.WorldId;
			WorldRect rect = payload.Rect;
			var game = Game.Instance;

			// 0. Slice 4 (Slice 3 review): before the logic networks are rebuilt, a client drops W's pre-swap host logic
			//    values and door stamps (the rebuild would write them over the restored senders); the host sends this
			//    client a fresh logic keyframe once it ACKs (OnHostReceivedClientAck).
			Networking.Synchronization.LogicTickBundleSync.OnWorldLiveSwapped(worldId, rect, isHost);

			// 1. Rebuild utility & conduit networks, restore gas/liquid/solid conduit contents FIRST, then
			//    flush conduit/world sensors and rebuild logicCircuitSystem LAST so no stale dirty sensor lets
			//    wrong-temperature liquid (e.g. cold DirtyWater into a LiquidConditioner) slip through on resume tick 0!
			if (game != null)
			{
				game.gasConduitSystem?.ForceRebuildNetworks();
				game.liquidConduitSystem?.ForceRebuildNetworks();
				game.solidConduitSystem?.ForceRebuildNetworks();
				game.electricalConduitSystem?.ForceRebuildNetworks();
				game.travelTubeSystem?.ForceRebuildNetworks();

				if (game.gasConduitFlow != null)
				{
					game.gasConduitFlow.ForceRebuildNetworks();
					ApplySwappedConduitCells(game.gasConduitFlow, payload.GasConduitsForW);
				}
				if (game.liquidConduitFlow != null)
				{
					game.liquidConduitFlow.ForceRebuildNetworks();
					ApplySwappedConduitCells(game.liquidConduitFlow, payload.LiquidConduitsForW);
				}
				if (game.solidConduitFlow != null)
				{
					game.solidConduitFlow.ForceRebuildNetworks();
					ApplySwappedSolidConduits(game.solidConduitFlow, payload.SolidConduitEntriesForW);
				}

				// Refresh conduit & world sensors against the newly restored SIMSAVE + ConduitFlow values BEFORE
				// rebuilding & propagating the logic circuit network.
				RefreshRestoredSensorsAndLogic(game, restored, worldId, isHost);
			}

			// Ensure any GeoTuner with a saved FutureGeyser != AssignedGeyser keeps a live switch chore after swap.
			if (isHost)
				RefreshGeoTunerSwitchChores(worldId);

			// Re-apply stateless ConduitTemperatureManager freeze for all paused worlds (including W and any other paused worlds).
			WorldTimelineService.SyncNativeConduitFreezeState();

			// 2. Restore EntombedItemManager, WorldGenSpawner, FallingWater, BubbleManager, UnstableGroundManager, SpaceScannerNetworkManager.
			RestoreGlobalManagersForWorld(payload);

			// 3. Restore W's printing pod timer.
			if (payload.HasImmigrationData && WorldImmigrationState.Instance != null)
				WorldImmigrationState.Instance.RestoreRolledBackWorld(worldId, payload.ImmigrationTimeRemaining, payload.ImmigrationAvailable, payload.ImmigrationSpawnIdx);

			// 4. Rebind restored W duplicants to their historical schedules without touching W_other schedules!
			RestoreSchedulesForWorld(worldId, payload.ScheduleBindingsForW);

			// 4b. Re-register respawned W duplicants' Equipment with NameDisplayScreen now that MinionAssignablesProxy.OnSpawn()
			//     has resolved RestoreTargetFromInstanceID() (skipped in Phase 4 before deserialization).
			try
			{
				var nds = NameDisplayScreen.Instance;
				if (nds != null)
				{
					var dupes = global::Components.LiveMinionIdentities.GetWorldItems(worldId);
					if (dupes != null)
					{
						for (int i = 0; i < dupes.Count; i++)
						{
							var mi = dupes[i];
							if (mi == null || mi.gameObject == null)
								continue;
							var eq = mi.GetEquipment();
							if (eq != null)
								nds.RegisterComponent(mi.gameObject, eq, force_new_entry: false);
						}
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] NameDisplayScreen Equipment re-register warning on w{worldId}: {ex.Message}");
			}

			// 5. Apply remaining post-rollback timestamp shift (Geysers & RecreationTimeMonitor already pre-shifted pre-StartSM!).
			var timeline = WorldTimelineState.Instance;
			if (timeline != null && timeline.Model.TryGetEntry(worldId, out var entry) && entry != null)
			{
				double shift = entry.PendingTimeShiftSeconds;
				entry.PendingTimeShiftSeconds = 0.0;
				if (Math.Abs(shift) > 0.01)
					WorldTimelineService.ApplyTimeShiftToWorld(worldId, shift, shiftScheduler: false, shiftPersisted: true, isRollback: true);
				WorldTimelineService.ClearPreShiftedOnSpawn();
				WorldClockService.ResetBaselines(worldId);
				timeline.MarkDirty();
				if (isHost)
				{
					WorldTimelineService.SyncAutoGlobalPauseWhenAllWorldsFrozen(timeline.Model);
					timeline.BroadcastNow();
				}
				WorldTimelineUi.MarkDirty();
			}

			// 6. Refresh visual chunks, tile meshes, nav grid, rooms, and WorldInventory for W.
			RefreshWorldVisualsAndNavigation(rect, world);

			// 7. Reset mod syncer shadows for W. Protocol 39: W's cell packets get the swap's epoch (host), and the
			// client drops the ones from before the swap and starts W's per-cell order over.
			CellOrder.OnWorldLiveSwapped(worldId, payload.SwapId, rect, isHost);
			if (isHost)
			{
				CellDeltaSyncer.OnWorldLiveSwapped(worldId);
				ONI_Together.Networking.Packets.World.FogRevealSyncManager.OnWorldLiveSwapped(rect.OffsetX, rect.OffsetY, rect.MaxXExclusive, rect.MaxYExclusive);
			}
			else
			{
				ONI_Together.Networking.Packets.World.ClusterHazardSyncManager.PurgeClientLocalComets(rect);
			}
			ConduitFlowSyncer.OnWorldLiveSwapped(worldId);
			SuitTankSyncManager.OnWorldLiveSwapped(worldId, isHost);
			Networking.Synchronization.ThermalSync.OnWorldLiveSwapped(worldId, rect, isHost); // ---- Slice 4b: thermal streams ----
			SolidConduitSyncer.OnWorldLiveSwapped(rect, clearClientVisualsInRect: false);
			EntityReconciler.OnWorldLiveSwapped();
			StorageReconciler.OnWorldLiveSwapped();
		}

		/// <summary>True when the object is a sensor of pipes or of its cell; it then shows what the restored cell or pipe holds.</summary>
		private static bool RefreshSensor(GameObject go)
		{
			int cell = Grid.PosToCell(go);
			if (go.TryGetComponent<ConduitThresholdSensor>(out var threshold)) // temperature, germs
			{
				if (ConduitThresholdUpdateMethod == null)
					return false;
				ConduitThresholdUpdateMethod.Invoke(threshold, new object[] { 0f });
				return true;
			}
			if (go.TryGetComponent<ConduitElementSensor>(out var pipeElement))
			{
				if (ConduitElementUpdateMethod == null)
					return false;
				ConduitElementUpdateMethod.Invoke(pipeElement, new object[] { 0f });
				return true;
			}
			if (go.TryGetComponent<LogicTemperatureSensor>(out var temperature))
			{
				if (Grid.Mass[cell] <= 0f)
					return false;
				if (LogicTempSamplesField?.GetValue(temperature) is float[] samples)
				{
					float temp = Grid.Temperature[cell];
					for (int k = 0; k < samples.Length; k++) samples[k] = temp;
				}
				LogicTempCounterField?.SetValue(temperature, 8);
				LogicTempDirtyField?.SetValue(temperature, false);
				temperature.Sim200ms(0f);
				return true;
			}
			if (go.TryGetComponent<LogicElementSensor>(out var element))
			{
				ushort desired = LogicElemDesiredField != null ? (ushort)LogicElemDesiredField.GetValue(element) : ushort.MaxValue;
				bool match = Grid.ElementIdx[cell] == desired;
				if (LogicElemSamplesField?.GetValue(element) is bool[] samples)
				{
					for (int k = 0; k < samples.Length; k++) samples[k] = match;
				}
				LogicElemIdxField?.SetValue(element, 8);
				element.Sim200ms(0f);
				return true;
			}
			if (go.TryGetComponent<LogicPressureSensor>(out var pressure))
			{
				float mass = Grid.Element[cell].IsState(pressure.desiredState) ? Grid.Mass[cell] : 0f;
				if (LogicPressSamplesField?.GetValue(pressure) is float[] samples)
				{
					for (int k = 0; k < samples.Length; k++) samples[k] = mass;
				}
				LogicPressIdxField?.SetValue(pressure, 8);
				pressure.Sim200ms(0f);
				return true;
			}
			return false;
		}

		/// <param name="restored">The planet's new objects: looking for its sensors in the whole scene took a search per kind.</param>
		private static void RefreshRestoredSensorsAndLogic(Game game, List<GameObject> restored, int worldId, bool isHost)
		{
			if (isHost)
			{
				int sensorCount = 0;
				for (int i = 0; i < restored.Count; i++)
				{
					var go = restored[i];
					if (go == null || !Grid.IsValidCell(Grid.PosToCell(go))) continue;
					try
					{
						if (RefreshSensor(go)) sensorCount++;
					}
					catch { }
				}
				if (sensorCount > 0)
					DebugConsole.Log($"[LiveWorldSwap] Refreshed {sensorCount} restored conduit/world logic sensor(s) on w{worldId}.");
			}

			// Rebuild & propagate logic networks strictly AFTER conduit contents & sensors match the restored save.
			// Bypass per-world pause ONLY for worldId (never unpausing or propagating other paused worlds), run 2 passes
			// so sensor -> gate (e.g. NOT) -> receiver (e.g. LiquidVent) settles before resume, then refresh every
			// LogicOperationalController in rect so none stays stuck on unNetworkedValue = 1 (Open).
			try
			{
				game.logicCircuitSystem?.ForceRebuildNetworks();
				using (WorldTimelineSimPatches.LogicCircuitManager_PropagateSignals_Patch.ScopeWorldBypass(worldId))
				{
					game.logicCircuitSystem?.Update();
					if (game.logicCircuitManager != null && LogicPropagateSignalsMethod != null)
					{
						LogicPropagateSignalsMethod.Invoke(game.logicCircuitManager, new object[] { true });
						LogicPropagateSignalsMethod.Invoke(game.logicCircuitManager, new object[] { true });
					}
				}

				if (isHost)
				{
					int locRefreshed = 0;
					var infoItem = LogicOpInfoStatusItemField?.GetValue(null) as StatusItem;
					for (int i = 0; i < restored.Count; i++)
					{
						if (restored[i] == null || !restored[i].TryGetComponent<LogicOperationalController>(out var c)) continue;
						try
						{
							var net = c.CheckWireState();
							if (infoItem != null && c.TryGetComponent<KSelectable>(out var sel) && sel != null)
								sel.ToggleStatusItem(infoItem, net != null, c);
							locRefreshed++;
						}
						catch { }
					}
					if (locRefreshed > 0)
						DebugConsole.Log($"[LiveWorldSwap] Refreshed {locRefreshed} LogicOperationalController(s) on w{worldId}.");
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] Post-restore logic propagate warning on w{worldId}: {ex.Message}");
			}
		}

		internal static void RefreshGeoTunerSwitchChoresAllWorlds()
		{
			try
			{
				var worlds = ClusterManager.Instance?.WorldContainers;
				if (worlds == null)
					return;
				for (int i = 0; i < worlds.Count; i++)
				{
					var w = worlds[i];
					if (w != null && !w.IsModuleInterior && w.IsDiscovered)
						RefreshGeoTunerSwitchChores(w.id);
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] RefreshGeoTunerSwitchChoresAllWorlds warning: {ex.Message}");
			}
		}

		internal static void RefreshGeoTunerSwitchChores(int worldId)
		{
			try
			{
				var tuners = global::Components.GeoTuners?.GetItems(worldId);
				if (tuners == null)
					return;
				int restored = 0;
				for (int i = 0; i < tuners.Count; i++)
				{
					var smi = tuners[i];
					if (smi == null || smi.gameObject == null || smi.gameObject.IsNullOrDestroyed())
						continue;
					var future = smi.GetFutureGeyser();
					var assigned = smi.GetAssignedGeyser();
					if (future != assigned && GeoTunerSwitchChoreField?.GetValue(smi) == null)
					{
						smi.AssignFutureGeyser(future);
						restored++;
					}
				}
				if (restored > 0)
					DebugConsole.Log($"[LiveWorldSwap] Restored {restored} missing GeoTuner switch chore(s) on w{worldId}.");
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] RefreshGeoTunerSwitchChores(w{worldId}) warning: {ex.Message}");
			}
		}

		private static void ApplySwappedConduitCells(ConduitFlow flow, List<SwappedConduitCell> cells)
		{
			if (flow == null || cells == null || cells.Count == 0)
				return;
			var diseases = Db.Get()?.Diseases;
			for (int i = 0; i < cells.Count; i++)
			{
				var c = cells[i];
				if (!Grid.IsValidCell(c.Cell) || c.Mass <= 0f)
					continue;
				byte disIdx = (c.DiseaseCount > 0 && c.DiseaseHash != 0 && c.DiseaseHash != -1 && diseases != null)
					? diseases.GetIndex(c.DiseaseHash)
					: byte.MaxValue;
				int disCnt = disIdx == byte.MaxValue ? 0 : c.DiseaseCount;
				var contents = new ConduitFlow.ConduitContents((SimHashes)c.ElementHash, c.Mass, c.Temperature, disIdx, disCnt);
				flow.SetContents(c.Cell, contents);
			}
		}

		private static void ApplySwappedSolidConduits(SolidConduitFlow flow, byte[] rawEntries)
		{
			if (flow == null || rawEntries == null || rawEntries.Length < 4)
				return;
			var saveManager = SaveLoader.Instance?.saveManager;
			var entries = SingleWorldSaveSplicer.ReadSolidConduitEntries(rawEntries);
			using var ms = new MemoryStream(2048);
			using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

			for (int i = 0; i < entries.Count; i++)
			{
				var (cell, tagStr, rootRec) = entries[i];
				if (!Grid.IsValidCell(cell))
					continue;
				Tag tag = TagManager.Create(tagStr);
				GameObject? prefab = saveManager != null ? saveManager.GetPrefab(tag) : Assets.GetPrefab(tag);
				if (prefab == null)
					continue;

				ms.SetLength(0);
				SingleWorldSaveSplicer.WriteSaveLoadRoot(w, rootRec);
				w.Flush();

				var root = SaveLoadRoot.Load(prefab, new FastReader(ms.ToArray()));
				if (root != null && root.TryGetComponent<Pickupable>(out var pickupable) && pickupable != null)
				{
					LiveWorldSwapGuard.TrackSpawning(root.gameObject);
					flow.SetContents(cell, pickupable);
				}
			}
		}

		private static void RestoreGlobalManagersForWorld(LiveWorldSwapPayload payload)
		{
			var diseases = Db.Get()?.Diseases;

			// 1. EntombedItemManager
			try
			{
				var eim = SaveGame.Instance != null ? SaveGame.Instance.GetComponent<EntombedItemManager>() : null;
				var glints = Game.Instance != null ? Game.Instance.GetComponent<EntombedItemVisualizer>() : null;
				if (eim != null && payload.EntombedItemsForW != null && payload.EntombedItemsForW.Count > 0)
				{
					for (int i = 0; i < payload.EntombedItemsForW.Count; i++)
					{
						var e = payload.EntombedItemsForW[i];
						byte disIdx = (e.DiseaseCount > 0 && e.DiseaseHash != 0 && e.DiseaseHash != -1 && diseases != null)
							? diseases.GetIndex(e.DiseaseHash)
							: byte.MaxValue;
						eim.cells.Add(e.Cell);
						eim.elementIds.Add(e.ElementId);
						eim.masses.Add(e.Mass);
						eim.temperatures.Add(e.Temperature);
						eim.diseaseIndices.Add(disIdx);
						eim.diseaseCounts.Add(disIdx == byte.MaxValue ? 0 : e.DiseaseCount);
						// Only this planet's glints: the manager's own refresh would count every other planet's items once more.
						if (glints != null)
							glints.AddItem(e.Cell);
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Restore EntombedItemManager warning: {ex.Message}"); }

			// 2. WorldGenSpawner
			try
			{
				var wgs = SaveGame.Instance != null ? SaveGame.Instance.worldGenSpawner : null;
				if (wgs != null && payload.WorldGenSpawnersForW != null && payload.WorldGenSpawnersForW.Length > 0 && WorldGenAddSpawnableMethod != null)
				{
					bool prevSplicing = SingleWorldRollbackService.IsSplicingSave;
					SingleWorldRollbackService.IsSplicingSave = true;
					try
					{
						var temp = (WorldGenSpawner)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(WorldGenSpawner));
						Deserializer.DeserializeTypeless(typeof(WorldGenSpawner), temp, new FastReader(payload.WorldGenSpawnersForW));
						if (temp.spawnInfos != null)
						{
							for (int i = 0; i < temp.spawnInfos.Length; i++)
							{
								if (temp.spawnInfos[i] != null)
									WorldGenAddSpawnableMethod.Invoke(wgs, new object[] { temp.spawnInfos[i] });
							}
						}
					}
					finally
					{
						SingleWorldRollbackService.IsSplicingSave = prevSplicing;
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Restore WorldGenSpawner warning: {ex.Message}"); }

			// 3. FallingWater
			try
			{
				var fw = GetFallingWaterInstance();
				if (fw != null && payload.FallingWaterForW != null && payload.FallingWaterForW.Count > 0)
				{
					for (int i = 0; i < payload.FallingWaterForW.Count; i++)
					{
						var f = payload.FallingWaterForW[i];
						ushort elemIdx = ElementLoader.GetElementIndex((SimHashes)f.ElementHash);
						byte disIdx = (f.DiseaseCount > 0 && f.DiseaseHash != 0 && f.DiseaseHash != -1 && diseases != null)
							? diseases.GetIndex(f.DiseaseHash)
							: byte.MaxValue;
						int before = fw.physics != null ? fw.physics.Count : -1;
						fw.AddParticle(
							new Vector2(f.PosX, f.PosY),
							elemIdx,
							f.Mass,
							f.Temperature,
							disIdx,
							disIdx == byte.MaxValue ? 0 : f.DiseaseCount,
							skip_sound: true,
							skip_decor: true,
							debug_track: false,
							disable_randomness: true);
						if (before >= 0 && fw.physics != null && fw.physics.Count > before)
						{
							float vx = (float.IsNaN(f.VelX) || float.IsInfinity(f.VelX)) ? 0f : f.VelX;
							float vy = (float.IsNaN(f.VelY) || float.IsInfinity(f.VelY)) ? 0f : f.VelY;
							var vel = new Vector2(vx, vy);
							int added = fw.physics.Count - before;
							bool canPinPos = false;
							var savedPos = new Vector2(f.PosX, f.PosY);
							if (added == 1 && !float.IsNaN(f.PosX) && !float.IsInfinity(f.PosX) && !float.IsNaN(f.PosY) && !float.IsInfinity(f.PosY))
							{
								int pinCell = Grid.PosToCell(savedPos);
								canPinPos = Grid.IsValidCell(pinCell)
									&& (Grid.Element[pinCell].state & Element.State.Solid) != Element.State.Solid
									&& (Grid.Properties[pinCell] & 2) == 0;
							}
							for (int p = before; p < fw.physics.Count; p++)
							{
								var ph = fw.physics[p];
								if (canPinPos)
									ph.position = savedPos;
								ph.velocity = vel;
								fw.physics[p] = ph;
							}
						}
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Restore FallingWater warning: {ex.Message}"); }

			// 4. BubbleManager
			try
			{
				var bm = BubbleManager.instance;
				if (bm != null && payload.BubbleManagerForW != null && payload.BubbleManagerForW.Length > 0)
				{
					bool prevSplicing = SingleWorldRollbackService.IsSplicingSave;
					SingleWorldRollbackService.IsSplicingSave = true;
					try
					{
						var temp = (BubbleManager)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(BubbleManager));
						Deserializer.DeserializeTypeless(typeof(BubbleManager), temp, new FastReader(payload.BubbleManagerForW));
						if (temp.bubbles != null)
						{
							foreach (var kv in temp.bubbles)
							{
								if (kv.Key.worldIdx != payload.WorldId)
									continue;
								bm.bubbles[kv.Key] = kv.Value;
								if (bm.archetypes != null && temp.archetypes != null
									&& !bm.archetypes.ContainsKey(kv.Key.archetype)
									&& temp.archetypes.TryGetValue(kv.Key.archetype, out var arch))
								{
									bm.archetypes[kv.Key.archetype] = arch;
								}
							}
						}
					}
					finally
					{
						SingleWorldRollbackService.IsSplicingSave = prevSplicing;
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Restore BubbleManager warning: {ex.Message}"); }

			// 5. UnstableGroundManager
			try
			{
				var ugm = GetUnstableGroundManager();
				if (ugm != null && payload.UnstableGroundForW != null && payload.UnstableGroundForW.Count > 0 && UnstableGroundSpawnOldMethod != null)
				{
					for (int i = 0; i < payload.UnstableGroundForW.Count; i++)
					{
						var u = payload.UnstableGroundForW[i];
						var el = ElementLoader.FindElementByHash((SimHashes)u.ElementHash);
						if (el == null)
							continue;
						byte disIdx = (u.DiseaseCount > 0 && u.DiseaseHash != 0 && u.DiseaseHash != -1 && diseases != null)
							? diseases.GetIndex(u.DiseaseHash)
							: byte.MaxValue;
						UnstableGroundSpawnOldMethod.Invoke(ugm, new object[]
						{
							new Vector3(u.PosX, u.PosY, u.PosZ),
							el,
							u.Mass,
							u.Temperature,
							disIdx,
							disIdx == byte.MaxValue ? 0 : u.DiseaseCount
						});
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Restore UnstableGroundManager warning: {ex.Message}"); }

			// 6. SpaceScannerNetworkManager
			try
			{
				var ssnm = Game.Instance?.spaceScannerNetworkManager;
				if (ssnm != null)
				{
					if (payload.SpaceScannerForW != null && payload.SpaceScannerForW.Length > 0)
					{
						bool prevSplicing = SingleWorldRollbackService.IsSplicingSave;
						SingleWorldRollbackService.IsSplicingSave = true;
						try
						{
							var temp = (SpaceScannerNetworkManager)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(SpaceScannerNetworkManager));
							Deserializer.DeserializeTypeless(typeof(SpaceScannerNetworkManager), temp, new FastReader(payload.SpaceScannerForW));
							if (temp.worldIdToDataMap != null && temp.worldIdToDataMap.TryGetValue(payload.WorldId, out var data))
								ssnm.worldIdToDataMap[payload.WorldId] = data;
							else
								ssnm.worldIdToDataMap?.Remove(payload.WorldId);
						}
						finally
						{
							SingleWorldRollbackService.IsSplicingSave = prevSplicing;
						}
					}
					else
					{
						ssnm.worldIdToDataMap?.Remove(payload.WorldId);
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Restore SpaceScannerNetworkManager warning: {ex.Message}"); }
		}

		private static void ScrubDestroyedScheduleRefs(List<GameObject> destroyedObjects)
		{
			var schedules = ScheduleManager.Instance?.GetSchedules();
			if (schedules == null || schedules.Count == 0 || destroyedObjects == null || destroyedObjects.Count == 0)
				return;

			var doomed = new HashSet<int>();
			for (int i = 0; i < destroyedObjects.Count; i++)
			{
				var go = destroyedObjects[i];
				if (go != null && go.GetComponent<Schedulable>() != null)
					doomed.Add(go.GetInstanceID());
			}
			if (doomed.Count == 0)
				return;

			for (int s = 0; s < schedules.Count; s++)
			{
				var assigned = schedules[s]?.GetAssigned();
				if (assigned == null || assigned.Count == 0)
					continue;
				bool changed = false;
				for (int i = assigned.Count - 1; i >= 0; i--)
				{
					var d = assigned[i]?.Get();
					if (d == null || d.IsNullOrDestroyed() || doomed.Contains(d.gameObject.GetInstanceID()))
					{
						assigned.RemoveAt(i);
						changed = true;
					}
				}
				if (changed)
					schedules[s].Changed();
			}
		}

		private static void RestoreSchedulesForWorld(int worldId, List<SwappedScheduleBinding> bindings)
		{
			if (bindings == null || bindings.Count == 0 || ScheduleManager.Instance == null)
				return;

			var schedules = ScheduleManager.Instance.GetSchedules();
			if (schedules == null || schedules.Count == 0)
				return;

			var tracker = KPrefabIDTracker.Get();
			if (tracker == null)
				return;

			var names = new List<string?>(schedules.Count);
			for (int s = 0; s < schedules.Count; s++)
				names.Add(schedules[s].name);
			var owners = PlayerScheduleState.Instance != null ? PlayerScheduleState.Instance.OwnersByIndex() : null;
			string? homeOwner = PerPlayerOwnership.OwnerOfWorld(worldId);

			for (int i = 0; i < bindings.Count; i++)
			{
				var b = bindings[i];
				var kpid = tracker.GetInstance(b.DupeInstanceId);
				if (kpid == null || !kpid.TryGetComponent<Schedulable>(out var schedulable) || schedulable == null)
					continue;

				int pick = LiveWorldSwapRules.PickSchedule(b.ScheduleIndex, b.ScheduleName, homeOwner, names, owners);
				if (pick >= 0)
					PlayerScheduleState.AssignExclusive(schedulable, schedules[pick], broadcast: false);
			}
		}

		private static void RefreshWorldVisualsAndNavigation(WorldRect rect, WorldContainer world)
		{
			int width = Grid.WidthInCells;
			int minX = Math.Max(0, rect.OffsetX);
			int maxX = Math.Min(Grid.WidthInCells, rect.MaxXExclusive);
			int minY = Math.Max(0, rect.OffsetY);
			int maxY = Math.Min(Grid.HeightInCells, rect.MaxYExclusive);

			var groundRenderer = global::World.Instance?.groundRenderer;
			var blockTileRenderer = global::World.Instance?.blockTileRenderer;
			var pathfinding = Pathfinding.Instance;

			for (int y = minY; y < maxY; y++)
			{
				int row = y * width;
				for (int x = minX; x < maxX; x++)
				{
					int cell = row + x;
					groundRenderer?.MarkDirty(cell);
					if (blockTileRenderer != null && Grid.Objects[cell, (int)ObjectLayer.FoundationTile] != null)
						blockTileRenderer.Rebuild(ObjectLayer.FoundationTile, cell);
					pathfinding?.AddDirtyNavGridCell(cell);
				}
			}

			try { pathfinding?.UpdateNavGrids(update_all: false); }
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] UpdateNavGrids warning: {ex.Message}"); }

			try { Game.Instance?.roomProber?.Refresh(); }
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] RoomProber.Refresh warning: {ex.Message}"); }

			try
			{
				if (world.worldInventory != null)
					world.worldInventory.StartCoroutine("InitialRefresh");
			}
			catch { }
		}

		/// <summary>The falling sand and dirt of all planets: a component of the World object, not of Game.</summary>
		private static UnstableGroundManager? GetUnstableGroundManager()
		{
			var world = global::World.Instance;
			var manager = world != null ? world.GetComponent<UnstableGroundManager>() : null;
			if (manager == null)
				DebugConsole.LogWarning("[LiveWorldSwap] UnstableGroundManager not found: falling sand is neither removed nor restored.");
			return manager;
		}

		private static FallingWater? GetFallingWaterInstance()
		{
			try
			{
				if (FallingWaterInstanceField != null)
					return FallingWaterInstanceField.GetValue(null) as FallingWater;
			}
			catch { }
			return Game.Instance != null ? Game.Instance.GetComponent<FallingWater>() : null;
		}

		private static AccessTools.FieldRef<T, F>? TryFieldRef<T, F>(string fieldName)
		{
			try { return AccessTools.FieldRefAccess<T, F>(fieldName); }
			catch { return null; }
		}
	}
}

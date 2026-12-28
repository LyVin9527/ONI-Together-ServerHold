using System;
using System.Collections.Generic;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.SharedUniverse;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.ServerMode
{
	/// <summary>
	/// Host-private Stage 1 universe ledger and automatic barrier checkpoint coordinator.
	/// Persists append-only JSONL records to <c>&lt;colonyDir&gt;/UniverseLedger/events.jsonl</c> (UTF-8 without BOM,
	/// bounded 4 MB rotation) and produces <c>&lt;checkpoint&gt;.sav.barrier.json</c> sidecars compatible with Web Panel.
	/// Strictly host-private: never sent over the Protocol 40 wire and never adds <c>[Serialize]</c> save fields.
	/// </summary>
	public static class UniverseLedgerService
	{
		private static readonly UniverseLedgerModel _model = new UniverseLedgerModel();
		private static string _loadedLedgerPath;
		private static bool _inBarrier;
		private static long _lastPreCabinCreateBarrierTicks;
		private static long _lastPreCabinDestroyBarrierTicks;
		private const long PreBarrierWindowTicks = 5L * TimeSpan.TicksPerSecond;

		internal static UniverseLedgerModel Model => _model;

		public static string GetLedgerDir()
		{
			string cpDir = QuickCheckpointService.GetCheckpointDir();
			if (string.IsNullOrEmpty(cpDir))
				return null;
			string colonyDir = Path.GetDirectoryName(cpDir);
			if (string.IsNullOrEmpty(colonyDir))
				return null;
			return Path.Combine(colonyDir, UniverseLedgerModel.FolderName);
		}

		public static string GetEventsPath()
		{
			string dir = GetLedgerDir();
			return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, UniverseLedgerModel.EventsFileName);
		}

		public static void OnWorldSpawned(bool loaded)
		{
			_model.Clear();
			_loadedLedgerPath = null;
			_inBarrier = false;
			_lastPreCabinCreateBarrierTicks = 0L;
			_lastPreCabinDestroyBarrierTicks = 0L;
			if (!loaded || MultiplayerSession.IsClient)
				return;
			EnsureLoaded();
		}

		public static void OnSessionEnded(bool isReloading)
		{
			_inBarrier = false;
			_lastPreCabinCreateBarrierTicks = 0L;
			_lastPreCabinDestroyBarrierTicks = 0L;
			if (!isReloading)
			{
				_model.Clear();
				_loadedLedgerPath = null;
			}
		}

		private static void EnsureLoaded()
		{
			if (MultiplayerSession.IsClient)
				return;
			string eventsPath = GetEventsPath();
			if (string.IsNullOrEmpty(eventsPath))
				return;
			if (string.Equals(_loadedLedgerPath, eventsPath, StringComparison.OrdinalIgnoreCase))
				return;

			_model.Clear();
			_loadedLedgerPath = eventsPath;
			string dir = Path.GetDirectoryName(eventsPath);
			if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
				return;

			// Replay rotated archives oldest-first so dupe birth proofs and active OfflineFloors survive rotation.
			string[] files =
			{
				Path.Combine(dir, "events.2.jsonl"),
				Path.Combine(dir, "events.1.jsonl"),
				eventsPath,
			};
			int loaded = 0;
			for (int f = 0; f < files.Length; f++)
			{
				if (!File.Exists(files[f]))
					continue;
				try
				{
					foreach (string line in File.ReadLines(files[f], System.Text.Encoding.UTF8))
					{
						if (UniverseLedgerEvent.TryParseJsonLine(line, out var ev) && ev != null)
						{
							_model.ApplyEvent(ev);
							loaded++;
						}
					}
				}
				catch (Exception ex)
				{
					DebugConsole.LogWarning($"[UniverseLedger] Reading {Path.GetFileName(files[f])} failed: {ex.Message}");
				}
			}

			if (loaded > 0)
				DebugConsole.Log($"[UniverseLedger] Replayed {loaded} ledger event(s) (seq={_model.LastSeq}, epoch={_model.CurrentEpochId}, topo={_model.TopologyRevision}, knownBirths={_model.DupeBirthWorlds.Count}, offlineFloors={_model.ActiveOfflineFloors.Count}).");
		}

		private static bool CanRecordHostEvent =>
			MultiplayerSession.IsHostInSession && Utils.IsInGame() && !App.IsExiting && !Game.IsQuitting();

		private static double CurrentGameTime() =>
			GameClock.Instance != null ? GameClock.Instance.GetTimeAsDouble() : 0.0;

		private static string GetColonyGuid()
		{
			try
			{
				if (SaveLoader.Instance != null)
					return SaveGame.GetSaveUniqueID(SaveLoader.Instance.GameInfo) ?? string.Empty;
			}
			catch { }
			return string.Empty;
		}

		private static UniverseLedgerEvent AppendEvent(
			LedgerEventKind kind,
			string actorPlayerKey = null,
			string actorDisplayName = null,
			int primaryWorldId = -1,
			IEnumerable<int> affectedWorldIds = null,
			int subjectId = 0,
			string checkpointFile = null,
			string note = null,
			bool coverageGap = false,
			long? explicitUtcTicks = null)
		{
			if (!MultiplayerSession.IsHost)
				return null;
			EnsureLoaded();

			long utcTicks = explicitUtcTicks ?? System.DateTime.UtcNow.Ticks;
			double gameTime = CurrentGameTime();
			var ev = _model.AppendNewEvent(
				kind,
				utcTicks,
				gameTime,
				actorPlayerKey,
				actorDisplayName,
				primaryWorldId,
				affectedWorldIds,
				subjectId,
				checkpointFile,
				note,
				coverageGap);

			try
			{
				string path = GetEventsPath();
				if (string.IsNullOrEmpty(path))
					return ev;
				string dir = Path.GetDirectoryName(path);
				if (!string.IsNullOrEmpty(dir))
					Directory.CreateDirectory(dir);

				RotateIfNeeded(dir, path);

				using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
				using (var sw = new StreamWriter(fs, BarrierSidecarMeta.Utf8NoBom))
				{
					sw.Write(ev.ToJsonLine());
					sw.Write('\n');
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[UniverseLedger] Appending {kind} event failed: {ex.Message}");
			}
			return ev;
		}

		private static void RotateIfNeeded(string dir, string activePath)
		{
			try
			{
				if (!File.Exists(activePath))
					return;
				long size = new FileInfo(activePath).Length;
				if (!UniverseLedgerModel.ShouldRotateLog(size))
					return;

				string rot1 = Path.Combine(dir, "events.1.jsonl");
				string rot2 = Path.Combine(dir, "events.2.jsonl");
				if (File.Exists(rot2))
					File.Delete(rot2);
				if (File.Exists(rot1))
					File.Move(rot1, rot2);
				File.Move(activePath, rot1);
				DebugConsole.Log($"[UniverseLedger] Rotated events.jsonl ({size / 1024} KB -> events.1.jsonl).");
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[UniverseLedger] Log rotation failed: {ex.Message}");
			}
		}

		// ---- Checkpoint reuse & barrier sidecar helpers ----

		internal static void RecordVerifiedCheckpoint(string fullPath, long utcTicks)
		{
			if (!MultiplayerSession.IsHost || string.IsNullOrEmpty(fullPath))
				return;
			EnsureLoaded();
			_model.NoteVerifiedCheckpoint(fullPath, utcTicks);
		}

		internal static bool TryGetReusableCheckpoint(long nowUtcTicks, BarrierReason reason, out string fullPath, out long checkpointUtcTicks)
		{
			fullPath = null;
			checkpointUtcTicks = 0L;
			if (!MultiplayerSession.IsHost || !UniverseLedgerModel.AllowsCheckpointReuse(reason))
				return false;
			EnsureLoaded();
			if (!_model.CanReuseLastCheckpoint(nowUtcTicks, reason))
				return false;
			string candidate = _model.LastVerifiedCheckpointPath;
			if (string.IsNullOrEmpty(candidate) || !File.Exists(candidate))
				return false;
			fullPath = candidate;
			checkpointUtcTicks = _model.LastVerifiedCheckpointUtcTicks;
			return true;
		}

		internal static BarrierSidecarMeta BuildBarrierSidecar(
			string savePath,
			BarrierReason reason,
			string actorKey,
			IReadOnlyCollection<int> affectedWorldIds,
			long? explicitUtcTicks = null,
			bool coverageGap = false,
			string coverageGapReason = null)
		{
			EnsureLoaded();
			var worlds = new List<int>();
			if (affectedWorldIds != null)
			{
				foreach (int w in affectedWorldIds)
				{
					if (w >= 0 && !worlds.Contains(w))
						worlds.Add(w);
				}
			}
			return new BarrierSidecarMeta
			{
				Version = BarrierSidecarMeta.CurrentVersion,
				CheckpointId = Path.GetFileName(savePath ?? string.Empty),
				ColonyGuid = GetColonyGuid(),
				BranchId = _model.BranchId,
				BarrierReason = reason.ToString(),
				ActorPlayerKey = actorKey ?? string.Empty,
				AffectedWorldIds = worlds,
				UtcTicks = explicitUtcTicks ?? System.DateTime.UtcNow.Ticks,
				GameTime = CurrentGameTime(),
				EpochId = _model.CurrentEpochId,
				EventSeq = _model.LastSeq,
				TopologyRevision = _model.TopologyRevision,
				Coverage = coverageGap ? "Gap" : "Full",
				CoverageGap = coverageGap,
				CoverageGapReason = coverageGapReason ?? string.Empty,
				OfflineFloors = _model.SnapshotOfflineFloorTicks(),
				KnownDupeBirthWorlds = new Dictionary<int, int>(_model.DupeBirthWorlds),
			};
		}

		internal static void RecordBarrierCheckpointWritten(
			BarrierReason reason,
			string actorKey,
			IReadOnlyCollection<int> affectedWorldIds,
			string checkpointFullPath,
			long checkpointUtcTicks,
			bool reused)
		{
			if (!MultiplayerSession.IsHost)
				return;
			AppendEvent(
				LedgerEventKind.BarrierCheckpoint,
				actorPlayerKey: actorKey,
				primaryWorldId: FirstWorld(affectedWorldIds),
				affectedWorldIds: affectedWorldIds,
				checkpointFile: Path.GetFileName(checkpointFullPath ?? string.Empty),
				note: reason.ToString(),
				explicitUtcTicks: checkpointUtcTicks);
			if (!reused)
				_model.NoteVerifiedCheckpoint(checkpointFullPath, checkpointUtcTicks);
		}

		internal static void RecordCoverageGap(
			BarrierReason reason,
			string actorKey,
			IReadOnlyCollection<int> affectedWorldIds,
			string why)
		{
			if (!MultiplayerSession.IsHost)
				return;
			AppendEvent(
				LedgerEventKind.CoverageGap,
				actorPlayerKey: actorKey,
				primaryWorldId: FirstWorld(affectedWorldIds),
				affectedWorldIds: affectedWorldIds,
				note: $"{reason}:{why}",
				coverageGap: true);
			DebugConsole.LogWarning($"[UniverseLedger] Recorded CoverageGap for barrier {reason} ({why}).");
		}

		// ---- Query APIs consumed by RollbackPlanner / QuickCheckpointService / SingleWorldRollbackService ----

		public static bool IsProvenBornInTargetWorld(int dupeInstanceId, int targetWorldId, string historicalCheckpointPath)
		{
			if (!MultiplayerSession.IsHost)
				return false;
			EnsureLoaded();
			BarrierSidecarMeta sidecar = null;
			if (!string.IsNullOrEmpty(historicalCheckpointPath))
				BarrierSidecarMeta.TryLoadSidecar(historicalCheckpointPath, out sidecar);
			return _model.IsProvenBornInTargetWorld(dupeInstanceId, targetWorldId, sidecar);
		}

		public static bool HasCrossEpochBoundaryForWorld(int targetWorldId, double histGameTime, string historicalCheckpointPath)
		{
			if (!MultiplayerSession.IsHost)
				return false;
			EnsureLoaded();
			long utcTicks = 0L;
			long eventSeq = 0L;
			if (!string.IsNullOrEmpty(historicalCheckpointPath))
			{
				if (BarrierSidecarMeta.TryLoadSidecar(historicalCheckpointPath, out var sidecar) && sidecar != null)
				{
					utcTicks = sidecar.UtcTicks;
					eventSeq = sidecar.EventSeq;
				}
				else if (File.Exists(historicalCheckpointPath))
				{
					utcTicks = File.GetLastWriteTimeUtc(historicalCheckpointPath).Ticks;
				}
			}
			return _model.HasCrossEpochBoundaryForWorld(targetWorldId, histGameTime, utcTicks, eventSeq);
		}

		public static bool HasCoverageGapForWorld(int targetWorldId, double histGameTime, string historicalCheckpointPath)
		{
			if (!MultiplayerSession.IsHost)
				return false;
			EnsureLoaded();
			long utcTicks = 0L;
			long eventSeq = 0L;
			if (!string.IsNullOrEmpty(historicalCheckpointPath))
			{
				if (BarrierSidecarMeta.TryLoadSidecar(historicalCheckpointPath, out var sidecar) && sidecar != null)
				{
					if (sidecar.CoverageGap)
						return true;
					utcTicks = sidecar.UtcTicks;
					eventSeq = sidecar.EventSeq;
				}
				else if (File.Exists(historicalCheckpointPath))
				{
					utcTicks = File.GetLastWriteTimeUtc(historicalCheckpointPath).Ticks;
				}
			}
			return _model.HasCoverageGapForWorld(targetWorldId, histGameTime, utcTicks, eventSeq);
		}

		public static long ResolveCheckpointUtcTicks(string checkpointPath)
		{
			if (string.IsNullOrEmpty(checkpointPath))
				return 0L;
			if (BarrierSidecarMeta.TryLoadSidecar(checkpointPath, out var sidecar) && sidecar != null && sidecar.UtcTicks > 0)
				return sidecar.UtcTicks;
			try
			{
				if (File.Exists(checkpointPath))
					return File.GetLastWriteTimeUtc(checkpointPath).Ticks;
			}
			catch { }
			return 0L;
		}

		public static List<OfflinePlayerFloor> GetActiveOfflineFloors()
		{
			if (!MultiplayerSession.IsHost)
				return new List<OfflinePlayerFloor>();
			EnsureLoaded();

			var onlineKeys = new HashSet<string>(StringComparer.Ordinal);
			foreach (var p in PlayerIdentityService.Registry.Snapshot())
			{
				if (p.IsOnline && !string.IsNullOrEmpty(p.Key))
					onlineKeys.Add(p.Key);
			}
			if (!MultiplayerSession.IsDedicatedServer)
			{
				string localKey = PerPlayerOwnership.LocalKey;
				if (!string.IsNullOrEmpty(localKey))
					onlineKeys.Add(localKey);
			}

			var offlineKeys = new List<string>();
			foreach (var kv in _model.ActiveOfflineFloors)
			{
				if (!onlineKeys.Contains(kv.Key))
					offlineKeys.Add(kv.Key);
			}
			return _model.BuildOfflineFloorsForPlanner(offlineKeys);
		}

		public static HashSet<string> GetProtectedOfflineFloorFiles()
		{
			if (!MultiplayerSession.IsHost)
				return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			EnsureLoaded();

			var onlineKeys = new HashSet<string>(StringComparer.Ordinal);
			foreach (var p in PlayerIdentityService.Registry.Snapshot())
			{
				if (p.IsOnline && !string.IsNullOrEmpty(p.Key))
					onlineKeys.Add(p.Key);
			}
			var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var kv in _model.ActiveOfflineFloors)
			{
				if (!onlineKeys.Contains(kv.Key) && !string.IsNullOrEmpty(kv.Value.CheckpointFileName))
					set.Add(kv.Value.CheckpointFileName);
			}
			return set;
		}

		// ---- Automatic Stage 1 Barrier & Event Hooks ----

		public static void RecordDupePrinted(int kpidInstanceId, int worldId, string ownerKey = null)
		{
			if (!CanRecordHostEvent || kpidInstanceId <= 0 || worldId < 0)
				return;
			AppendEvent(
				LedgerEventKind.DupePrinted,
				actorPlayerKey: ownerKey ?? PerPlayerOwnership.OwnerOfWorld(worldId),
				primaryWorldId: worldId,
				affectedWorldIds: new[] { worldId },
				subjectId: kpidInstanceId);
		}

		public static void OnPlayerDisconnected(string playerKey, string playerName, IReadOnlyCollection<int> ownedWorldIds)
		{
			if (!CanRecordHostEvent || QuickCheckpointService.IsReloading || string.IsNullOrEmpty(playerKey))
				return;
			if (!MultiplayerSession.IsDedicatedServer && string.Equals(playerKey, PerPlayerOwnership.LocalKey, StringComparison.Ordinal))
				return;

			var worlds = ownedWorldIds != null ? new List<int>(ownedWorldIds) : WorldTimelineService.GetOwnedWorldIds(playerKey);
			AppendEvent(
				LedgerEventKind.PlayerDisconnect,
				actorPlayerKey: playerKey,
				actorDisplayName: playerName,
				primaryWorldId: FirstWorld(worlds),
				affectedWorldIds: worlds);

			TrySaveBarrier(BarrierReason.OfflineFloor, playerKey, worlds);
		}

		public static void OnPlayerReconnected(string playerKey, string playerName = null)
		{
			if (!MultiplayerSession.IsHost || string.IsNullOrEmpty(playerKey))
				return;
			EnsureLoaded();
			if (!_model.ActiveOfflineFloors.ContainsKey(playerKey))
				return;
			AppendEvent(
				LedgerEventKind.PlayerReconnect,
				actorPlayerKey: playerKey,
				actorDisplayName: playerName);
		}

		public static void OnRocketLaunching(Clustercraft craft)
		{
			if (!CanRecordHostEvent || QuickCheckpointService.IsReloading || craft == null)
				return;
			var worlds = CollectCraftWorlds(craft, null);
			string owner = ResolveCraftOwner(craft, worlds);
			TrySaveBarrier(BarrierReason.RocketLaunch, owner, worlds);
			AppendEvent(LedgerEventKind.RocketLaunch, actorPlayerKey: owner, primaryWorldId: FirstWorld(worlds), affectedWorldIds: worlds, note: craft.Name);
		}

		public static void OnRocketLanding(Clustercraft craft, LaunchPad pad)
		{
			if (!CanRecordHostEvent || QuickCheckpointService.IsReloading || craft == null)
				return;
			var worlds = CollectCraftWorlds(craft, pad);
			string owner = ResolveCraftOwner(craft, worlds);
			TrySaveBarrier(BarrierReason.RocketLand, owner, worlds);
			AppendEvent(LedgerEventKind.RocketLand, actorPlayerKey: owner, primaryWorldId: FirstWorld(worlds), affectedWorldIds: worlds, note: craft.Name);
		}

		/// <summary>
		/// Pre-mutation host barrier BEFORE a habitat/exterior door begins spawning (Constructable.FinishConstruction
		/// or instant ReorderableBuilding Add/Convert / LaunchPad AddBase). Safe: world &amp; SaveLoadRoot are intact.
		/// </summary>
		public static void PrepareCabinCreatedBarrier(GameObject contextGo)
		{
			if (!CanRecordHostEvent || QuickCheckpointService.IsReloading || contextGo == null)
				return;
			var worlds = CollectContextWorlds(contextGo);
			string owner = ResolveContextOwner(contextGo, worlds);
			// Mark handled whether a barrier saved or SaveBarrierCheckpoint already recorded CoverageGap.
			_lastPreCabinCreateBarrierTicks = System.DateTime.UtcNow.Ticks;
			TrySaveBarrier(BarrierReason.CabinCreated, owner, worlds);
		}

		/// <summary>
		/// Pre-mutation host barrier BEFORE a habitat/exterior door starts destruction (Deconstructable.OnCompleteWork,
		/// ReorderableBuilding Remove/Convert, TemporalTear ConsumeCraft). Safe: SaveLoadRoot is still registered.
		/// </summary>
		public static void PrepareCabinDestroyedBarrier(GameObject contextGo)
		{
			if (!CanRecordHostEvent || QuickCheckpointService.IsReloading || contextGo == null)
				return;
			var worlds = CollectContextWorlds(contextGo);
			string owner = ResolveContextOwner(contextGo, worlds);
			_lastPreCabinDestroyBarrierTicks = System.DateTime.UtcNow.Ticks;
			TrySaveBarrier(BarrierReason.CabinDestroyed, owner, worlds);
		}

		/// <summary>
		/// Records CabinCreated inside ClusterManager.CreateRocketInteriorWorld Prefix WITHOUT saving a checkpoint
		/// mid-OnSpawn (saving there would write targetWorldId=-1 half-spawned state). If no pre-mutation hook saved
		/// a barrier checkpoint right before this spawn, records a CoverageGap so RollbackPlanner still fails closed.
		/// </summary>
		public static void RecordCabinCreated(GameObject craftGo)
		{
			if (!CanRecordHostEvent || QuickCheckpointService.IsReloading || craftGo == null)
				return;
			var craft = craftGo.GetComponent<Clustercraft>();
			var worlds = CollectCraftWorlds(craft, null);
			string owner = ResolveCraftOwner(craft, worlds);
			long nowTicks = System.DateTime.UtcNow.Ticks;
			bool covered = _lastPreCabinCreateBarrierTicks > 0 && (nowTicks - _lastPreCabinCreateBarrierTicks) <= PreBarrierWindowTicks;
			_lastPreCabinCreateBarrierTicks = 0L;
			if (!covered)
				RecordCoverageGap(BarrierReason.CabinCreated, owner, worlds, "no_pre_spawn_barrier");
			AppendEvent(LedgerEventKind.CabinCreated, actorPlayerKey: owner, primaryWorldId: FirstWorld(worlds), affectedWorldIds: worlds, note: craft != null ? craft.Name : craftGo.name);
		}

		/// <summary>
		/// Records CabinDestroyed inside ClusterManager.DestoryRocketInteriorWorld Prefix WITHOUT saving a checkpoint
		/// mid-OnCleanUp (in U60 SaveLoadRoot.OnCleanUp has already unregistered the habitat before ClustercraftExteriorDoor.OnCleanUp!).
		/// If no pre-mutation hook covered this destruction, records a CoverageGap so RollbackPlanner still fails closed.
		/// </summary>
		public static void RecordCabinDestroyed(int interiorWorldId, ClustercraftExteriorDoor door)
		{
			if (!CanRecordHostEvent || QuickCheckpointService.IsReloading)
				return;
			var worlds = new List<int>();
			if (interiorWorldId >= 0)
				worlds.Add(interiorWorldId);
			var world = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(interiorWorldId) : null;
			if (world != null && world.ParentWorldId >= 0 && world.ParentWorldId != ClusterManager.INVALID_WORLD_IDX && !worlds.Contains(world.ParentWorldId))
				worlds.Add(world.ParentWorldId);
			if (door != null)
			{
				int doorWorld = door.GetMyWorldId();
				if (doorWorld >= 0 && doorWorld != ClusterManager.INVALID_WORLD_IDX && !worlds.Contains(doorWorld))
					worlds.Add(doorWorld);
			}
			string owner = world != null ? WorldTimelineService.RocketOwner(world) : null;
			if (string.IsNullOrEmpty(owner) && worlds.Count > 0)
				owner = PerPlayerOwnership.OwnerOfWorld(worlds[worlds.Count - 1]);
			long nowTicks = System.DateTime.UtcNow.Ticks;
			bool covered = _lastPreCabinDestroyBarrierTicks > 0 && (nowTicks - _lastPreCabinDestroyBarrierTicks) <= PreBarrierWindowTicks;
			_lastPreCabinDestroyBarrierTicks = 0L;
			if (!covered)
				RecordCoverageGap(BarrierReason.CabinDestroyed, owner, worlds, "no_pre_destroy_barrier");
			AppendEvent(LedgerEventKind.CabinDestroyed, actorPlayerKey: owner, primaryWorldId: FirstWorld(worlds), affectedWorldIds: worlds);
		}

		public static void OnRocketSelfDestructing(CraftModuleInterface moduleInterface)
		{
			if (!CanRecordHostEvent || QuickCheckpointService.IsReloading || moduleInterface == null)
				return;
			var craft = moduleInterface.GetComponent<Clustercraft>();
			var worlds = CollectCraftWorlds(craft, null);
			string owner = ResolveCraftOwner(craft, worlds);
			_lastPreCabinDestroyBarrierTicks = System.DateTime.UtcNow.Ticks;
			TrySaveBarrier(BarrierReason.RocketSelfDestruct, owner, worlds);
			AppendEvent(LedgerEventKind.RocketSelfDestruct, actorPlayerKey: owner, primaryWorldId: FirstWorld(worlds), affectedWorldIds: worlds, note: craft != null ? craft.Name : string.Empty);
		}

		public static void OnHomeClaimed(int worldId, string playerKey)
		{
			if (!CanRecordHostEvent || QuickCheckpointService.IsReloading || worldId < 0)
				return;
			var worlds = new[] { worldId };
			AppendEvent(LedgerEventKind.HomeClaim, actorPlayerKey: playerKey, primaryWorldId: worldId, affectedWorldIds: worlds);
			TrySaveBarrier(BarrierReason.HomeClaim, playerKey, worlds);
		}

		public static void OnSecondaryClaimed(int worldId, string playerKey)
		{
			if (!CanRecordHostEvent || QuickCheckpointService.IsReloading || worldId < 0)
				return;
			var worlds = new[] { worldId };
			AppendEvent(LedgerEventKind.SecondaryClaim, actorPlayerKey: playerKey, primaryWorldId: worldId, affectedWorldIds: worlds);
			TrySaveBarrier(BarrierReason.SecondaryClaim, playerKey, worlds);
		}

		public static void OnSecondaryReleased(int worldId, string previousOwnerKey)
		{
			if (!CanRecordHostEvent || QuickCheckpointService.IsReloading || worldId < 0)
				return;
			var worlds = new[] { worldId };
			AppendEvent(LedgerEventKind.SecondaryRelease, actorPlayerKey: previousOwnerKey, primaryWorldId: worldId, affectedWorldIds: worlds);
			TrySaveBarrier(BarrierReason.SecondaryRelease, previousOwnerKey, worlds);
		}

		public static void RecordRollbackExecuted(RollbackTier tier, int targetWorldId, string checkpointFile, string actorKey)
		{
			if (!MultiplayerSession.IsHost)
				return;
			var worlds = targetWorldId >= 0 ? new[] { targetWorldId } : Array.Empty<int>();
			AppendEvent(
				LedgerEventKind.RollbackExecuted,
				actorPlayerKey: actorKey,
				primaryWorldId: targetWorldId,
				affectedWorldIds: worlds,
				checkpointFile: Path.GetFileName(checkpointFile ?? string.Empty),
				note: tier.ToString());
		}

		private static bool TrySaveBarrier(BarrierReason reason, string actorKey, IReadOnlyCollection<int> affectedWorldIds)
		{
			if (_inBarrier || !CanRecordHostEvent || QuickCheckpointService.IsReloading)
				return false;
			_inBarrier = true;
			try
			{
				return QuickCheckpointService.SaveBarrierCheckpoint(reason, actorKey, affectedWorldIds) != null;
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[UniverseLedger] Barrier checkpoint ({reason}) failed: {ex.Message}");
				return false;
			}
			finally
			{
				_inBarrier = false;
			}
		}

		private static List<int> CollectContextWorlds(GameObject contextGo)
		{
			var worlds = new List<int>();
			if (contextGo == null)
				return worlds;
			int myWorld = contextGo.GetMyWorldId();
			if (myWorld >= 0 && myWorld != ClusterManager.INVALID_WORLD_IDX)
				worlds.Add(myWorld);
			var door = contextGo.GetComponent<ClustercraftExteriorDoor>();
			if (door != null && door.HasTargetWorld())
			{
				var target = door.GetTargetWorld();
				if (target != null && target.id >= 0 && !worlds.Contains(target.id))
					worlds.Add(target.id);
			}
			var craft = contextGo.GetComponent<Clustercraft>() ?? ONI_Together.Rockets.RocketAssemblySync.CraftOf(contextGo);
			if (craft != null)
			{
				var craftWorlds = CollectCraftWorlds(craft, null);
				for (int i = 0; i < craftWorlds.Count; i++)
					if (!worlds.Contains(craftWorlds[i]))
						worlds.Add(craftWorlds[i]);
			}
			return worlds;
		}

		private static string ResolveContextOwner(GameObject contextGo, List<int> worlds)
		{
			if (contextGo != null)
			{
				var craft = contextGo.GetComponent<Clustercraft>() ?? ONI_Together.Rockets.RocketAssemblySync.CraftOf(contextGo);
				if (craft != null)
					return ResolveCraftOwner(craft, worlds);
			}
			for (int i = 0; i < worlds.Count; i++)
			{
				string owner = PerPlayerOwnership.OwnerOfWorld(worlds[i]);
				if (!string.IsNullOrEmpty(owner))
					return owner;
			}
			return string.Empty;
		}

		private static List<int> CollectCraftWorlds(Clustercraft craft, LaunchPad pad)
		{
			var worlds = new List<int>();
			if (pad != null)
			{
				int padWorld = pad.GetMyWorldId();
				if (padWorld >= 0 && padWorld != ClusterManager.INVALID_WORLD_IDX)
					worlds.Add(padWorld);
			}
			if (craft != null)
			{
				var mi = craft.ModuleInterface;
				if (mi != null)
				{
					var currentPad = ONI_Together.Rockets.RocketCraftStateSync.StackReady(mi) ? mi.CurrentPad : null;
					if (currentPad != null)
					{
						int cw = currentPad.GetMyWorldId();
						if (cw >= 0 && cw != ClusterManager.INVALID_WORLD_IDX && !worlds.Contains(cw))
							worlds.Add(cw);
					}
					var interior = craft.GetComponent<WorldContainer>();
					if (interior != null && interior.IsModuleInterior)
					{
						if (interior.ParentWorldId >= 0 && interior.ParentWorldId != interior.id
							&& interior.ParentWorldId != ClusterManager.INVALID_WORLD_IDX && !worlds.Contains(interior.ParentWorldId))
							worlds.Add(interior.ParentWorldId);
						if (!worlds.Contains(interior.id))
							worlds.Add(interior.id);
					}
				}
			}
			return worlds;
		}

		private static string ResolveCraftOwner(Clustercraft craft, List<int> worlds)
		{
			if (craft != null)
			{
				var interior = craft.GetComponent<WorldContainer>();
				if (interior != null && interior.IsModuleInterior)
				{
					string owner = WorldTimelineService.RocketOwner(interior);
					if (!string.IsNullOrEmpty(owner))
						return owner;
				}
			}
			for (int i = 0; i < worlds.Count; i++)
			{
				string owner = PerPlayerOwnership.OwnerOfWorld(worlds[i]);
				if (!string.IsNullOrEmpty(owner))
					return owner;
			}
			return string.Empty;
		}

		private static int FirstWorld(IReadOnlyCollection<int> worlds)
		{
			if (worlds == null)
				return -1;
			foreach (int w in worlds)
				if (w >= 0)
					return w;
			return -1;
		}
	}
}

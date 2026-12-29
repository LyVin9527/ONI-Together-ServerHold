using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Menus;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Core;
using Shared.ServerMode;
using Shared.Time;
using UnityEngine;
using UnityEngine.EventSystems;
using SM = ONI_Together.STRINGS.UI.SERVER_MODE;

namespace ONI_Together.ServerMode
{
	/// <summary>
	/// Host-side Quick SL (checkpoint save/load) service.
	/// Saves full .sav snapshots into &lt;colony_dir&gt;/oni_together_checkpoints/ without touching
	/// SaveLoader's active save pointer or taking timelapse screenshots, prunes old checkpoints
	/// by kind, and coordinates full host+client rollback reloads.
	/// </summary>
	public static class QuickCheckpointService
	{
		public static bool IsReloading { get; private set; }

		private static readonly QuickCheckpointScheduler Scheduler = new QuickCheckpointScheduler();

		public static QuickCheckpointInterval CurrentInterval
		{
			get => Configuration.Instance?.Host?.Server?.QuickCheckpointInterval ?? QuickCheckpointInterval.CycleFull;
			set
			{
				var cfg = Configuration.Instance;
				if (cfg?.Host?.Server == null)
					return;
				cfg.Host.Server.QuickCheckpointInterval = value;
				cfg.Save();
				DebugConsole.Log($"[QuickSL] Auto-checkpoint interval set to {value}");
			}
		}

		public static int MaxAutoCount =>
			Mathf.Clamp(Configuration.Instance?.Host?.Server?.QuickCheckpointMaxCount ?? QuickCheckpointRules.DefaultMaxAuto, 2, 20);

		/// <summary>A spliced rollback save, copied over the active save: kept until the game has loaded that copy.</summary>
		private static string _deleteWhenLoaded;

		/// <param name="loaded">The save was loaded (false: SaveLoader is on its way back to the main menu).</param>
		public static void OnWorldSpawned(bool loaded = true)
		{
			if (loaded && _deleteWhenLoaded != null)
				VerifiedSave.TryDelete(_deleteWhenLoaded);
			_deleteWhenLoaded = null;
			IsReloading = false;
			_reusable = null;
			float gameTime = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0f;
			Scheduler.Reset(gameTime);
			UniverseLedgerService.OnWorldSpawned(loaded);
		}

		public static void OnSessionEnded()
		{
			if (!IsReloading)
				ReturningPlayers.Clear();
			_reusable = null;
			Scheduler.Clear();
			UniverseLedgerService.OnSessionEnded(IsReloading);
		}

		public static string GetCheckpointDir()
		{
			string active = DedicatedServerConfig.GetActiveSavePath();
			return string.IsNullOrWhiteSpace(active) ? null
				: HostLoadRecovery.Resolve(active, SaveLoader.Instance != null ? SaveLoader.Instance.GameInfo : default).CheckpointDir;
		}

		internal static string FindCheckpoint(string fileName) =>
			ListCheckpoints().Find(cp => string.Equals(cp.FileName, fileName, System.StringComparison.OrdinalIgnoreCase))?.FullPath;

		public static List<QuickCheckpointMeta> ListCheckpoints(bool includeLegacy = true)
		{
			var result = new List<QuickCheckpointMeta>();
			try
			{
				string dir = GetCheckpointDir();
				if (string.IsNullOrEmpty(dir)) return result;
				var files = new List<string>();
				if (Directory.Exists(dir)) files.AddRange(Directory.GetFiles(dir, "cp_*.sav"));
				if (includeLegacy && SaveLoader.Instance != null)
					files.AddRange(HostLoadRecovery.LegacyCheckpoints(dir, SaveLoader.Instance.GameInfo));
				var sizes = new Dictionary<string, long>(System.StringComparer.OrdinalIgnoreCase);
				foreach (string file in files)
				{
					string name = Path.GetFileName(file);
					if (!QuickCheckpointRules.TryParseFileName(name, out var meta) || meta == null)
						continue;
					meta.FullPath = file;
					try { meta.FileSizeBytes = new FileInfo(file).Length; }
					catch { meta.FileSizeBytes = 0; }
					if (sizes.TryGetValue(name, out long size))
					{
						if (size != meta.FileSizeBytes) DebugConsole.LogWarning($"[QuickSL] Conflicting legacy checkpoint ignored: {file}");
						continue;
					}
					sizes.Add(name, meta.FileSizeBytes);
					result.Add(meta);
				}
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[QuickSL] Listing checkpoints failed: {ex.Message}");
			}
			return QuickCheckpointRules.SortNewestFirst(result);
		}

		/// <param name="prune">False: the caller decides later whether this one counts (<see cref="PruneAfter"/>) or goes again (<see cref="Discard"/>).</param>
		public static QuickCheckpointMeta SaveCheckpoint(QuickCheckpointKind kind, bool silent = false, string protectedPath = null, bool prune = true)
		{
			if (!MultiplayerSession.IsHost || !Utils.IsInGame() || SaveLoader.Instance == null)
				return null;
			if (IsReloading && kind != QuickCheckpointKind.PreReload)
				return null;
			if (ONI_Together.SharedUniverse.LiveWorldSwapService.SavesBlocked)
			{
				// The planet being rolled back in place is empty right now; so would be this checkpoint.
				DebugConsole.LogWarning($"[QuickSL] {kind} checkpoint refused: a live world rollback is running.");
				if (!silent && kind == QuickCheckpointKind.Manual)
					NotifyChat(ONI_Together.SharedUniverse.LiveWorldSwapService.SavesBlockedText);
				return null;
			}

			try
			{
				string dir = GetCheckpointDir();
				if (string.IsNullOrEmpty(dir))
				{
					DebugConsole.LogWarning("[QuickSL] Cannot save checkpoint: active save path is empty.");
					return null;
				}
				Directory.CreateDirectory(dir);

				int cycle = GameClock.Instance != null ? GameClock.Instance.GetCycle() + 1 : 1;
				int pct = GameClock.Instance != null
					? Mathf.Clamp(Mathf.FloorToInt(GameClock.Instance.GetCurrentCycleAsPercentage() * 100f), 0, 99)
					: 0;
				var now = System.DateTime.Now;
				string fileName = QuickCheckpointRules.FormatFileName(kind, now, cycle, pct);
				string fullPath = Path.Combine(dir, fileName);

				// Handle same-second back-to-back saves cleanly (looping so 3+ saves in 1s never overwrite).
				int bumpGuard = 0;
				while (File.Exists(fullPath) && bumpGuard < 120)
				{
					bumpGuard++;
					now = now.AddSeconds(1);
					fileName = QuickCheckpointRules.FormatFileName(kind, now, cycle, pct);
					fullPath = Path.Combine(dir, fileName);
				}

				double t0 = MonotonicClock.Seconds;
				// Not an autosave (no Klei autosave pruning) and the active save pointer stays on the real colony save.
				bool written = VerifiedSave.Write(fullPath, keepBackup: false, out string writeError);
				double elapsedMs = (MonotonicClock.Seconds - t0) * 1000.0;

				if (GameClock.Instance != null)
					Scheduler.Reset(GameClock.Instance.GetTime());
				if (!written)
				{
					// No sidecar and no pruning: a failed checkpoint must not cost a good one.
					DebugConsole.LogError($"[QuickSL] {kind} checkpoint {fileName} failed: {writeError}");
					NotifyChat($"检查点保存失败，已有的检查点都保留着：{writeError}");
					return null;
				}

				long bytes = File.Exists(fullPath) ? new FileInfo(fullPath).Length : 0;
				var meta = new QuickCheckpointMeta
				{
					FileName = fileName,
					FullPath = fullPath,
					Kind = kind,
					TimestampLocal = now,
					Cycle = cycle,
					CyclePercent = pct,
					FileSizeBytes = bytes,
				};

				try
				{
					var timelineMeta = ONI_Together.SharedUniverse.SingleWorldRollbackService.BuildTimelineMetaForCurrentState(meta);
					Shared.SharedUniverse.CheckpointTimelineMeta.SaveSidecar(fullPath, timelineMeta);
				}
				catch (System.Exception sideEx)
				{
					DebugConsole.LogWarning($"[QuickSL] Saving timeline sidecar for {fileName} failed: {sideEx.Message}");
				}

				if (kind != QuickCheckpointKind.PreReload)
					UniverseLedgerService.RecordVerifiedCheckpoint(fullPath, now.ToUniversalTime().Ticks);

				if (prune)
					PruneOldCheckpoints(protectedPath);
				DebugConsole.Log($"[QuickSL] Saved {kind} checkpoint {fileName} ({bytes / 1024} KB) in {elapsedMs:F0} ms");

				if (!silent)
				{
					string chatText = kind == QuickCheckpointKind.Manual
						? string.Format(SM.QUICK_SL_SAVED_MANUAL, cycle, pct)
						: string.Format(SM.QUICK_SL_SAVED_AUTO, cycle, pct);
					try { OxySyncChat.AddSystemMessage(chatText); }
					catch (System.Exception ex) { DebugConsole.LogWarning($"[QuickSL] Chat notify failed: {ex.Message}"); }
				}

				return meta;
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[QuickSL] SaveCheckpoint({kind}) failed: {ex}");
				return null;
			}
		}

		/// <summary>
		/// Stage 1 automatic barrier checkpoint. Reuses an existing verified checkpoint within 30 seconds when no
		/// conflicting mutation occurred (avoiding a second full save stall), guards <see cref="VerifiedSave.Ready"/>
		/// (recording a <c>CoverageGap</c> instead of failing silently), and writes <c>&lt;checkpoint&gt;.sav.barrier.json</c>
		/// while keeping <see cref="QuickCheckpointKind.Auto"/> on the Protocol 40 wire.
		/// </summary>
		public static Shared.SharedUniverse.BarrierSidecarMeta SaveBarrierCheckpoint(
			Shared.SharedUniverse.BarrierReason reason,
			string actorKey,
			IReadOnlyCollection<int> affectedWorldIds,
			bool silent = true)
		{
			if (!MultiplayerSession.IsHostInSession || !Utils.IsInGame() || SaveLoader.Instance == null)
				return null;
			if (IsReloading || ONI_Together.SharedUniverse.LiveWorldSwapService.SavesBlocked)
			{
				UniverseLedgerService.RecordCoverageGap(reason, actorKey, affectedWorldIds, IsReloading ? "IsReloading" : "SavesBlocked");
				return null;
			}

			long nowUtcTicks = System.DateTime.UtcNow.Ticks;
			if (Shared.SharedUniverse.UniverseLedgerModel.AllowsCheckpointReuse(reason)
				&& UniverseLedgerService.TryGetReusableCheckpoint(nowUtcTicks, reason, out string reusePath, out long reuseUtcTicks))
			{
				try
				{
					var reuseSidecar = UniverseLedgerService.BuildBarrierSidecar(
						reusePath,
						reason,
						actorKey,
						affectedWorldIds,
						explicitUtcTicks: reuseUtcTicks);
					// Never clobber an existing OfflineFloor sidecar's reason or B4 protection when another barrier reuses it.
					Shared.SharedUniverse.BarrierSidecarMeta.TryLoadSidecar(reusePath, out var existingSidecar);
					var finalSidecar = Shared.SharedUniverse.UniverseLedgerModel.MergeReusedSidecar(existingSidecar, reuseSidecar);
					Shared.SharedUniverse.BarrierSidecarMeta.SaveSidecar(reusePath, finalSidecar);
					UniverseLedgerService.RecordBarrierCheckpointWritten(reason, actorKey, affectedWorldIds, reusePath, reuseUtcTicks, reused: true);
					DebugConsole.Log($"[QuickSL] Reused recent verified checkpoint {Path.GetFileName(reusePath)} for barrier {reason} (sidecarReason={finalSidecar.BarrierReason}).");
					return finalSidecar;
				}
				catch (System.Exception ex)
				{
					DebugConsole.LogWarning($"[QuickSL] Upgrading reused barrier sidecar ({reason}) failed: {ex.Message}");
				}
			}

			if (!VerifiedSave.Ready || VerifiedSave.HasMidTransitionRocket())
			{
				UniverseLedgerService.RecordCoverageGap(reason, actorKey, affectedWorldIds,
					!VerifiedSave.Ready ? "VerifiedSave.Ready=false" : "MidTransitionRocket");
				return null;
			}

			var cp = SaveCheckpoint(QuickCheckpointKind.Auto, silent: silent, protectedPath: null, prune: false);
			if (cp == null || string.IsNullOrEmpty(cp.FullPath))
			{
				UniverseLedgerService.RecordCoverageGap(reason, actorKey, affectedWorldIds, "SaveCheckpoint failed");
				return null;
			}

			long cpUtcTicks = cp.TimestampLocal.ToUniversalTime().Ticks;
			var sidecar = UniverseLedgerService.BuildBarrierSidecar(
				cp.FullPath,
				reason,
				actorKey,
				affectedWorldIds,
				explicitUtcTicks: cpUtcTicks);
			try
			{
				Shared.SharedUniverse.BarrierSidecarMeta.SaveSidecar(cp.FullPath, sidecar);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[QuickSL] Saving barrier sidecar for {cp.FileName} failed: {ex.Message}");
			}
			UniverseLedgerService.RecordBarrierCheckpointWritten(reason, actorKey, affectedWorldIds, cp.FullPath, cpUtcTicks, reused: false);
			PruneOldCheckpoints(cp.FullPath);
			return sidecar;
		}

		/// <summary>A checkpoint saved with prune: false is kept: the oldest ones over the limit go now.</summary>
		internal static void PruneAfter(string protectedPath) => PruneOldCheckpoints(protectedPath);

		/// <summary>A checkpoint saved with prune: false was for nothing (the rollback it was made for was refused).</summary>
		internal static void Discard(QuickCheckpointMeta checkpoint)
		{
			if (checkpoint == null || string.IsNullOrEmpty(checkpoint.FullPath))
				return;
			VerifiedSave.TryDelete(checkpoint.FullPath);
			VerifiedSave.TryDelete(Shared.SharedUniverse.CheckpointTimelineMeta.SidecarPathFor(checkpoint.FullPath));
			Shared.SharedUniverse.BarrierSidecarMeta.DeleteSidecars(checkpoint.FullPath);
			DebugConsole.Log($"[QuickSL] Discarded {checkpoint.FileName}: the rollback it was saved for was refused.");
		}

		// Everyone gets it: a dedicated server has nobody in front of its own chat box.
		private static void NotifyChat(string text) => DedicatedCommandHandler.BroadcastSystemNotice(text);

		private static void PruneOldCheckpoints(string protectedPath = null)
		{
			try
			{
				string normalizedProtected = !string.IsNullOrEmpty(protectedPath) ? Path.GetFullPath(protectedPath) : null;
				var protectedOffline = UniverseLedgerService.GetProtectedOfflineFloorFiles();
				var all = ListCheckpoints(includeLegacy: false);
				var toDelete = QuickCheckpointRules.SelectToPrune(
					all,
					maxAuto: MaxAutoCount,
					maxManual: QuickCheckpointRules.DefaultMaxManual,
					maxPreReload: QuickCheckpointRules.DefaultMaxPreReload);
				foreach (var item in toDelete)
				{
					try
					{
						if (string.IsNullOrEmpty(item.FullPath))
							continue;
						if (normalizedProtected != null && string.Equals(Path.GetFullPath(item.FullPath), normalizedProtected, System.StringComparison.OrdinalIgnoreCase))
							continue;
						if (protectedOffline.Contains(item.FileName))
							continue;
						if (File.Exists(item.FullPath))
							File.Delete(item.FullPath);
						string sidecar = Shared.SharedUniverse.CheckpointTimelineMeta.SidecarPathFor(item.FullPath);
						if (File.Exists(sidecar))
							File.Delete(sidecar);
						Shared.SharedUniverse.BarrierSidecarMeta.DeleteSidecars(item.FullPath);
					}
					catch (System.Exception ex)
					{
						DebugConsole.LogWarning($"[QuickSL] Deleting old checkpoint {item.FileName} failed: {ex.Message}");
					}
				}
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[QuickSL] PruneOldCheckpoints failed: {ex.Message}");
			}
			DeleteStaleWorkFiles();
		}

		/// <summary>Files a rollback or a checkpoint copy left behind when it was cut off: no list shows them and nothing else removes them.</summary>
		private static void DeleteStaleWorkFiles()
		{
			try
			{
				string dir = GetCheckpointDir();
				if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
					return;
				var before = System.DateTime.UtcNow.AddDays(-1);
				foreach (string file in Directory.GetFiles(dir))
				{
					if (QuickCheckpointRules.IsWorkFile(Path.GetFileName(file)) && File.GetLastWriteTimeUtc(file) < before)
						VerifiedSave.TryDelete(file);
				}
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[QuickSL] Removing stale work files failed: {ex.Message}");
			}
		}

		// ---- Copying a recent colony save in as the automatic checkpoint (no second save stall) ----

		/// <summary>The newest finished colony save, with the world timeline captured when it finished (main thread).</summary>
		private sealed class ReusableSave
		{
			public string Path;
			public double EndSeconds;
			public System.DateTime TimestampLocal;
			public int Cycle;
			public int CyclePercent;
			public Shared.SharedUniverse.CheckpointTimelineMeta Timeline;
		}

		private sealed class AdoptResult
		{
			public bool Ok;
			public string Source;
			public string FileName;
			public string FullPath;
			public long UtcTicks;
			public long Bytes;
			public double Ms;
			public int Cycle;
			public int CyclePercent;
			public string Error;
		}

		private static ReusableSave _reusable;
		private static volatile bool _adoptInFlight;
		private static volatile AdoptResult _adoptDone;

		private static void CurrentCycle(out int cycle, out int pct)
		{
			cycle = GameClock.Instance != null ? GameClock.Instance.GetCycle() + 1 : 1;
			pct = GameClock.Instance != null
				? Mathf.Clamp(Mathf.FloorToInt(GameClock.Instance.GetCurrentCycleAsPercentage() * 100f), 0, 99)
				: 0;
		}

		/// <summary>
		/// SaveLoader.Save finished (SaveLoader_Save_Timing_Patch, main thread). A colony save is remembered with the
		/// world timeline as it is now (= the save's content), so a checkpoint coming due within the gap can copy it.
		/// A checkpoint covers everything saved before it.
		/// </summary>
		internal static void OnSaveFinished(string path, bool isAutoSave, double endSeconds, bool failed)
		{
			if (failed)
				return;
			DedicatedServerConfig.PinFirstSavePath(path, isAutoSave, SaveLoader.GetActiveSaveFilePath());
			if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || !Utils.IsInGame())
				return;
			string name = Path.GetFileName(path ?? string.Empty) ?? string.Empty;
			if (name.StartsWith(Shared.Perf.HostSavePolicy.CheckpointFilePrefix, System.StringComparison.OrdinalIgnoreCase))
			{
				_reusable = null;
				return;
			}
			if (CurrentInterval == QuickCheckpointInterval.Off
				|| !Shared.Perf.HostSavePolicy.IsReusableSave(path, isAutoSave, DedicatedServerConfig.GetActiveSavePath()))
				return;

			CurrentCycle(out int cycle, out int pct);
			var now = System.DateTime.Now;
			var cp = new QuickCheckpointMeta { Kind = QuickCheckpointKind.Auto, TimestampLocal = now, Cycle = cycle, CyclePercent = pct };
			_reusable = new ReusableSave
			{
				Path = path,
				EndSeconds = endSeconds,
				TimestampLocal = now,
				Cycle = cycle,
				CyclePercent = pct,
				Timeline = ONI_Together.SharedUniverse.SingleWorldRollbackService.BuildTimelineMetaForCurrentState(cp),
			};
		}

		/// <summary>
		/// Main thread: waits for a background save (dedicated server) to finish writing, then copies the file on a
		/// worker thread. False: nothing started (the caller counts this checkpoint as skipped).
		/// </summary>
		private static bool StartAdopt(ReusableSave save)
		{
			_reusable = null; // one attempt per save
			if (save == null || string.IsNullOrEmpty(save.Path))
				return false;
			string dir = GetCheckpointDir();
			if (string.IsNullOrEmpty(dir))
				return false;
			Directory.CreateDirectory(dir);

			try { MoonoDedicatedBridge.WaitAllBackgroundSaves(); }
			catch (System.Exception) { }
			var source = new FileInfo(save.Path);
			if (!source.Exists || source.Length <= 0)
			{
				DebugConsole.LogWarning($"[QuickSL] Recent save {Path.GetFileName(save.Path)} is gone; skipping this auto checkpoint.");
				return false;
			}
			long length = source.Length;
			System.DateTime writeTime = source.LastWriteTimeUtc;

			var stamp = save.TimestampLocal;
			string fileName = QuickCheckpointRules.FormatFileName(QuickCheckpointKind.Auto, stamp, save.Cycle, save.CyclePercent);
			for (int guard = 0; File.Exists(Path.Combine(dir, fileName)) && guard < 120; guard++)
			{
				stamp = stamp.AddSeconds(1);
				fileName = QuickCheckpointRules.FormatFileName(QuickCheckpointKind.Auto, stamp, save.Cycle, save.CyclePercent);
			}
			string finalPath = Path.Combine(dir, fileName);
			var timeline = save.Timeline;
			if (timeline != null)
			{
				timeline.FileName = fileName;
				timeline.FileSizeBytes = length;
				timeline.TimestampLocalTicks = stamp.Ticks;
			}

			_adoptInFlight = true;
			System.Threading.Tasks.Task.Run(() => CopyIn(save, dir, finalPath, fileName, length, writeTime, timeline));
			return true;
		}

		/// <summary>Worker thread: plain file I/O only; the result goes back to the main thread.</summary>
		private static void CopyIn(ReusableSave save, string dir, string finalPath, string fileName, long length,
			System.DateTime writeTime, Shared.SharedUniverse.CheckpointTimelineMeta timeline)
		{
			string part = Path.Combine(dir, "~adopt_" + System.Guid.NewGuid().ToString("N") + ".part");
			var result = new AdoptResult
			{
				Source = Path.GetFileName(save.Path),
				FileName = fileName,
				FullPath = finalPath,
				UtcTicks = writeTime.Ticks,
				Bytes = length,
				Cycle = save.Cycle,
				CyclePercent = save.CyclePercent,
			};
			long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
			try
			{
				// Share everything: a save that starts meanwhile must not fail; a rewritten source is detected below.
				using (var src = new FileStream(save.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20))
				using (var dst = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
					src.CopyTo(dst, 1 << 20);
				var after = new FileInfo(save.Path);
				if (!after.Exists || after.Length != length || after.LastWriteTimeUtc != writeTime || new FileInfo(part).Length != length)
					throw new IOException("the save was rewritten while it was copied");
				if (!Shared.SharedUniverse.SaveFileVerifier.VerifySaveFile(part, out string damage))
					throw new IOException("the recent save is damaged: " + damage);
				if (timeline != null)
					Shared.SharedUniverse.CheckpointTimelineMeta.SaveSidecar(finalPath, timeline);
				File.Move(part, finalPath);
				result.Ok = true;
			}
			catch (System.Exception ex)
			{
				result.Error = ex.Message;
				try { if (File.Exists(part)) File.Delete(part); } catch { }
				try
				{
					string sidecar = Shared.SharedUniverse.CheckpointTimelineMeta.SidecarPathFor(finalPath);
					if (!File.Exists(finalPath) && File.Exists(sidecar))
						File.Delete(sidecar);
					if (!File.Exists(finalPath))
						Shared.SharedUniverse.BarrierSidecarMeta.DeleteSidecars(finalPath);
				}
				catch { }
			}
			result.Ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			_adoptDone = result;
			_adoptInFlight = false;
		}

		/// <summary>Main thread: log, prune and announce a finished copy; a failed copy falls back to a normal save.</summary>
		private static void ConsumeAdoptResult()
		{
			var done = _adoptDone;
			if (done == null)
				return;
			_adoptDone = null;
			if (done.Ok)
			{
				ONI_Together.DebugTools.NetPerf.CheckpointsAdopted++;
				UniverseLedgerService.RecordVerifiedCheckpoint(done.FullPath, done.UtcTicks);
				PruneOldCheckpoints();
				DebugConsole.Log($"[QuickSL] Saved Auto checkpoint {done.FileName} by copying the recent save {done.Source} ({done.Bytes / 1024} KB) in {done.Ms:F0} ms off the main thread");
				try { OxySyncChat.AddSystemMessage(string.Format(SM.QUICK_SL_SAVED_AUTO, done.Cycle, done.CyclePercent)); }
				catch (System.Exception ex) { DebugConsole.LogWarning($"[QuickSL] Chat notify failed: {ex.Message}"); }
				return;
			}
			DebugConsole.LogWarning($"[QuickSL] Copying the recent save {done.Source} as a checkpoint failed ({done.Error}); saving a checkpoint instead.");
			if (!IsReloading && !GameServerHardSync.IsHardSyncInProgress)
				SaveCheckpoint(QuickCheckpointKind.Auto);
		}

		/// <summary>Fallback reset when returning to the main menu after an aborted or failed async load.</summary>
		public static void ResetReloadState()
		{
			IsReloading = false;
			MultiplayerPauseHold.Release(PauseHoldReason.HardSync);
		}

		public static bool ReloadCheckpoint(string checkpointPath, out string error) =>
			ReloadCheckpoint(checkpointPath, ONI_Together.SharedUniverse.PerPlayerOwnership.LocalKey, isHost: true, out error);

		public static bool ReloadCheckpoint(string checkpointPath, string requesterKey, bool isHost, out string error)
		{
			error = string.Empty;
			if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || !Utils.IsInGame())
			{
				error = "not hosting in game";
				return false;
			}
			if (IsReloading || GameServerHardSync.IsHardSyncInProgress)
			{
				error = "a reload or hard sync is already in progress";
				return false;
			}
			if (ONI_Together.SharedUniverse.LiveWorldSwapService.IsSwapInProgress)
			{
				error = "a live world rollback is running";
				return false;
			}
			if (string.IsNullOrEmpty(checkpointPath) || !File.Exists(checkpointPath))
			{
				error = "checkpoint file not found";
				return false;
			}

			// Stage 1 B4 OfflineFloor enforcement via unified RollbackPlanner.
			var plan = Shared.SharedUniverse.RollbackPlanner.Plan(new Shared.SharedUniverse.RollbackPlanRequest
			{
				FullUniverseRequested = true,
				RequesterKey = requesterKey ?? string.Empty,
				IsHost = isHost,
				TargetCheckpointUtcTicks = UniverseLedgerService.ResolveCheckpointUtcTicks(checkpointPath),
				LiveGameTime = GameClock.Instance != null ? GameClock.Instance.GetTimeAsDouble() : 0.0,
				CurrentlyOfflineFloors = UniverseLedgerService.GetActiveOfflineFloors(),
			});
			if (!plan.Allowed)
			{
				error = plan.Reason;
				DebugConsole.LogWarning($"[QuickSL] Full-universe rollback blocked by OfflineFloor: {plan.Reason}");
				return false;
			}
			if (plan.RequiresHostEmergencyWarning && !string.IsNullOrEmpty(plan.HostEmergencyWarning))
			{
				DebugConsole.LogWarning($"[QuickSL] {plan.HostEmergencyWarning}");
				NotifyChat(plan.HostEmergencyWarning);
			}

			string activeSave = DedicatedServerConfig.GetActiveSavePath();
			if (string.IsNullOrEmpty(activeSave))
			{
				error = "active save path is empty";
				return false;
			}

			IsReloading = true;
			QuickCheckpointScreen.Close("reload");
			PauseScreen.Instance?.Show(false);
			CoroutineRunner.RunOne(ReloadHostCoroutine(checkpointPath, activeSave, savePreReloadBackup: true, customLabel: null, deleteSourceAfterCopy: false));
			// As below: the checks and the copy ran at once.
			if (!IsReloading)
			{
				error = "the save could not be put in place (see the log)";
				return false;
			}
			UniverseLedgerService.RecordRollbackExecuted(Shared.SharedUniverse.RollbackTier.Tier3FullUniverse, -1, checkpointPath, requesterKey);
			return true;
		}

		/// <summary>
		/// Executes the battle-tested Quick SL host+client reload for a pre-spliced single-world rollback save.
		/// Caller (<see cref="ONI_Together.SharedUniverse.SingleWorldRollbackService"/>) has already captured the PreReload backup L (T1).
		/// </summary>
		/// <param name="keepSource">The file is a checkpoint of its own, not a spliced work file to delete after the load.</param>
		public static bool ReloadSplicedCheckpoint(string splicedPath, string overlayLabel, out string error, bool keepSource = false)
		{
			error = string.Empty;
			if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || !Utils.IsInGame())
			{
				error = "not hosting in game";
				return false;
			}
			if (IsReloading || GameServerHardSync.IsHardSyncInProgress)
			{
				error = "a reload or hard sync is already in progress";
				return false;
			}
			if (ONI_Together.SharedUniverse.LiveWorldSwapService.IsSwapInProgress)
			{
				error = "a live world rollback is running";
				return false;
			}
			if (string.IsNullOrEmpty(splicedPath) || !File.Exists(splicedPath))
			{
				error = "spliced checkpoint file not found";
				return false;
			}

			string activeSave = DedicatedServerConfig.GetActiveSavePath();
			if (string.IsNullOrEmpty(activeSave))
			{
				error = "active save path is empty";
				return false;
			}

			IsReloading = true;
			QuickCheckpointScreen.Close("single-world-reload");
			PauseScreen.Instance?.Show(false);
			CoroutineRunner.RunOne(ReloadHostCoroutine(splicedPath, activeSave, savePreReloadBackup: false, customLabel: overlayLabel, deleteSourceAfterCopy: !keepSource));
			// The checks and the copy ran at once; when they failed, no reload is coming.
			if (!IsReloading)
			{
				error = "the save could not be put in place (see the log)";
				return false;
			}
			return true;
		}

		private static IEnumerator ReloadHostCoroutine(string checkpointPath, string activeSavePath, bool savePreReloadBackup, string customLabel, bool deleteSourceAfterCopy)
		{
			string fileName = Path.GetFileName(checkpointPath);
			string fullSrc = Path.GetFullPath(checkpointPath);
			string fullDst = Path.GetFullPath(activeSavePath);
			DebugConsole.Log($"[QuickSL] Starting multiplayer rollback reload to {fileName} (preBackup={savePreReloadBackup})...");

			JoinReplayManager.InvalidateAll("world-transition");
			MultiplayerPauseHold.Acquire(PauseHoldReason.HardSync, "quick sl reload");
			try
			{
				// Validate and copy BEFORE notifying/disconnecting clients so a missing/locked/damaged file never kicks players.
				if (!File.Exists(fullSrc))
					throw new FileNotFoundException($"Checkpoint file missing before reload: {fullSrc}", fullSrc);
				if (!Shared.SharedUniverse.SaveFileVerifier.VerifySaveFile(fullSrc, out string damage))
					throw new IOException($"{fileName} is damaged: {damage}");
				// ReloadCheckpoint rejects an active swap. After a failed swap the colony itself
				// is incomplete: never save it, but still allow the operator's recovery load.
				bool needBackup = savePreReloadBackup && !ONI_Together.SharedUniverse.LiveWorldSwapService.SavesBlocked;
				if (needBackup && SaveCheckpoint(QuickCheckpointKind.PreReload, silent: true, prune: false) == null)
					throw new IOException("无法保存读档前的检查点，已取消读档。");
				MoonoDedicatedBridge.WaitAllBackgroundSaves(); // a save still being written must not land on top of the copy

				if (!string.Equals(fullSrc, fullDst, System.StringComparison.OrdinalIgnoreCase))
				{
					string dstDir = Path.GetDirectoryName(fullDst);
					if (!string.IsNullOrEmpty(dstDir))
						Directory.CreateDirectory(dstDir);
					// Beside the active save first, then in its place in one step: a full disk or a crash leaves the old save.
					string incoming = fullDst + VerifiedSave.TempSuffix;
					VerifiedSave.TryDelete(incoming);
					try
					{
						File.Copy(fullSrc, incoming);
						File.SetLastWriteTimeUtc(incoming, System.DateTime.UtcNow);
						VerifiedSave.MoveIntoPlace(incoming, fullDst, keepBackup: true);
					}
					finally
					{
						VerifiedSave.TryDelete(incoming);
					}
					if (deleteSourceAfterCopy)
						_deleteWhenLoaded = fullSrc;
				}

				if (needBackup)
					PruneAfter(fullSrc);
				string label = !string.IsNullOrEmpty(customLabel) ? customLabel : FormatLabel(checkpointPath);
				string clientMsg = string.Format(SM.QUICK_SL_CLIENT_WAITING, label);
				string hostMsg = string.Format(SM.QUICK_SL_HOST_RELOADING, label);

				MultiplayerOverlay.Show(hostMsg);
				ReturningPlayers.ExpectEverybodyBack();
				PacketSender.SendToAllClients(new HostReloadingPacket(clientMsg));
			}
			catch (System.Exception ex)
			{
				IsReloading = false;
				ReturningPlayers.Clear();
				_deleteWhenLoaded = null;
				MultiplayerPauseHold.Release(PauseHoldReason.HardSync);
				MultiplayerOverlay.Close();
				DebugConsole.LogError($"[QuickSL] Pre-reload prepare failed: {ex}");
				NotifyChat($"读档没有开始：{ex.Message}");
				yield break;
			}

			// Give the transport time to flush HostReloadingPacket to all connected clients.
			yield return new WaitForSecondsRealtime(0.45f);

			try
			{
				ONI_Together.SharedUniverse.WorldTimelineService.MarkHotReloadTransition();
				MultiplayerSession.ShouldHostAfterLoad = true;
				NetworkConfig.Stop();
				NetworkIdentityRegistry.Clear();
				MultiplayerSession.PlayerCursors.Clear();
				SaveHelper.CloseWorldUiBeforeReload();

				// A checkpoint copied from an autosave says so in its header, and the game then moves the active save path to
				// save_files/<colony name>/; the colony keeps saving where it did.
				HostLoadRecovery.ExpectedActivePath = fullDst;
				DebugConsole.Log($"[QuickSL] Calling LoadScreen.DoLoad({fullDst})");
				LoadScreen.DoLoad(fullDst);
			}
			catch (System.Exception ex)
			{
				HostLoadRecovery.ExpectedActivePath = null;
				ONI_Together.SharedUniverse.WorldTimelineService.ClearHotReloadTransition();
				MultiplayerSession.ShouldHostAfterLoad = false;
				IsReloading = false;
				ReturningPlayers.Clear();
				MultiplayerPauseHold.Release(PauseHoldReason.HardSync);
				MultiplayerOverlay.Close();
				DebugConsole.LogWarning($"[QuickSL] Reload failed: {ex}");
			}
		}

		internal static void TickFromBehaviour()
		{
			if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || !Utils.IsInGame())
				return;
			if (IsReloading || GameServerHardSync.IsHardSyncInProgress)
				return;
			HostLoadRecovery.PostNoticeIfDue();
			ReturningPlayers.Tick();
			ONI_Together.Networking.Synchronization.ReliableBacklogGuard.Tick();

			// Auto-checkpoint cadence check (not while a planet is being rolled back in place: it stays due)
			var clock = GameClock.Instance;
			var speed = SpeedControlScreen.Instance;
			if (clock != null && speed != null && !ONI_Together.SharedUniverse.LiveWorldSwapService.SavesBlocked)
			{
				ConsumeAdoptResult();
				if (!_adoptInFlight && Scheduler.ShouldAutoSave(CurrentInterval, clock.GetTime(), Time.unscaledDeltaTime, speed.IsPaused))
				{
					// perf/net M7: another save within the last 5 real minutes already covers the rollback window, so
					// do not stall the host for a second full save. A colony save (Klei autosave, active save) is copied
					// in as this checkpoint; after a checkpoint (or a save that cannot be copied) this one is skipped.
					var recent = _reusable;
					var action = Shared.Perf.HostSavePolicy.DecideAutoCheckpoint(MonotonicClock.Seconds,
						ONI_Together.Patches.GamePatches.SaveLoader_Save_Timing_Patch.LastSaveEndSeconds,
						recent != null, recent?.EndSeconds ?? 0);
					switch (action)
					{
						case Shared.Perf.AutoCheckpointAction.SaveNew:
							SaveCheckpoint(QuickCheckpointKind.Auto);
							break;
						case Shared.Perf.AutoCheckpointAction.WaitForRecent:
							break; // still due next frame
						case Shared.Perf.AutoCheckpointAction.AdoptRecent:
							Scheduler.Reset(clock.GetTime());
							bool started = false;
							try { started = StartAdopt(recent); }
							catch (System.Exception ex) { DebugConsole.LogWarning($"[QuickSL] Starting the checkpoint copy failed: {ex.Message}"); }
							if (!started)
								ONI_Together.DebugTools.NetPerf.CheckpointsSkipped++;
							break;
						default:
							Scheduler.Reset(clock.GetTime());
							ONI_Together.DebugTools.NetPerf.CheckpointsSkipped++;
							break;
					}
				}
			}

			// Host hotkeys: Ctrl+F5 (Quick Save), Ctrl+F9 (Quick Load dialog)
			bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
			if (!ctrl || IsTextInputFocused())
				return;

			if (Input.GetKeyDown(KeyCode.F5))
			{
				SaveCheckpoint(QuickCheckpointKind.Manual);
			}
			else if (Input.GetKeyDown(KeyCode.F9))
			{
				QuickCheckpointScreen.Toggle();
			}
		}

		private static bool IsTextInputFocused()
		{
			return ONI_Together.Misc.Utils.IsAnyTextInputFocused();
		}

		public static string FormatLabel(string path)
		{
			string name = Path.GetFileName(path);
			if (QuickCheckpointRules.TryParseFileName(name, out var meta) && meta != null)
				return FormatLabel(meta);
			return name;
		}

		public static string FormatLabel(QuickCheckpointMeta meta)
		{
			string kind = KindLabel(meta.Kind);
			return string.Format(CultureInfo.InvariantCulture, "[{0}] 第 {1} 周期 {2:D2}% ({3:HH:mm:ss})", kind, meta.Cycle, meta.CyclePercent, meta.TimestampLocal);
		}

		public static string KindLabel(QuickCheckpointKind kind) => kind switch
		{
			QuickCheckpointKind.Manual => SM.QUICK_SL_KIND_MANUAL,
			QuickCheckpointKind.PreReload => SM.QUICK_SL_KIND_PRERELOAD,
			_ => SM.QUICK_SL_KIND_AUTO,
		};

		public static string IntervalLabel(QuickCheckpointInterval interval) => interval switch
		{
			QuickCheckpointInterval.Off => SM.QUICK_SL_INT_OFF,
			QuickCheckpointInterval.CycleQuarter => SM.QUICK_SL_INT_QUARTER,
			QuickCheckpointInterval.CycleHalf => SM.QUICK_SL_INT_HALF,
			QuickCheckpointInterval.CycleFull => SM.QUICK_SL_INT_FULL,
			QuickCheckpointInterval.Real3Min => SM.QUICK_SL_INT_3M,
			QuickCheckpointInterval.Real5Min => SM.QUICK_SL_INT_5M,
			_ => SM.QUICK_SL_INT_HALF,
		};

		// ---- TestHarness: sl [list NAME|save [auto|manual]|load [latest|INDEX]|interval VALUE|open|close] ----
		public static string Command(string[] a, System.Func<string, object, string> writeJson)
		{
			string sub = a.Length > 1 ? a[1].ToLowerInvariant() : "list";
			switch (sub)
			{
				case "list":
				{
					var list = ListCheckpoints();
					var rows = new List<object>(list.Count);
					for (int i = 0; i < list.Count; i++)
					{
						var m = list[i];
						rows.Add(new Dictionary<string, object>
						{
							["index"] = i,
							["file"] = m.FileName,
							["kind"] = m.Kind.ToString(),
							["cycle"] = m.Cycle,
							["percent"] = m.CyclePercent,
							["bytes"] = m.FileSizeBytes,
							["time"] = m.TimestampLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
						});
					}
					var payload = new Dictionary<string, object>
					{
						["interval"] = CurrentInterval.ToString(),
						["maxAuto"] = MaxAutoCount,
						["reloading"] = IsReloading,
						["count"] = list.Count,
						["checkpoints"] = rows,
					};
					string name = a.Length > 2 ? a[2] : "list";
					return writeJson("sl_" + name, payload) + $" interval={CurrentInterval} count={list.Count} reloading={IsReloading}";
				}
				case "save":
				{
					var kind = a.Length > 2 && a[2].ToLowerInvariant() == "auto"
						? QuickCheckpointKind.Auto
						: QuickCheckpointKind.Manual;
					var saved = SaveCheckpoint(kind);
					return saved != null
						? $"saved {saved.FileName} cycle={saved.Cycle} pct={saved.CyclePercent} bytes={saved.FileSizeBytes}"
						: "save failed";
				}
				case "load":
				{
					var list = ListCheckpoints();
					if (list.Count == 0) return "load failed: no checkpoints";
					int idx = 0;
					if (a.Length > 2 && a[2].ToLowerInvariant() != "latest")
					{
						if (!int.TryParse(a[2], NumberStyles.None, CultureInfo.InvariantCulture, out idx) || idx < 0 || idx >= list.Count)
							return $"load failed: invalid index '{a[2]}' (count={list.Count})";
					}
					var target = list[idx];
					if (!ReloadCheckpoint(target.FullPath, out string err))
						return $"load failed: {err}";
					return $"reloading {target.FileName} cycle={target.Cycle} pct={target.CyclePercent}";
				}
				case "interval":
				{
					if (a.Length < 3) return $"interval={CurrentInterval}";
					if (!QuickCheckpointRules.TryParseInterval(a[2], out var parsed))
						return $"interval failed: unknown '{a[2]}'";
					CurrentInterval = parsed;
					return $"interval={CurrentInterval}";
				}
				case "world":
				{
					if (a.Length < 3 || !int.TryParse(a[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int targetWorld))
						return "usage: sl world <worldId> [latest|INDEX|FILENAME]";
					string selector = a.Length > 3 ? a[3] : "latest";
					if (!MultiplayerSession.IsHost)
					{
						PacketSender.SendToHost(new ONI_Together.SharedUniverse.SingleWorldRollbackRequestPacket
						{
							SenderId = MultiplayerSession.LocalUserID,
							WorldId = targetWorld,
							CheckpointFileName = selector,
						});
						return $"requested client single-world rollback w{targetWorld} -> {selector}";
					}

					string targetFile = selector;
					if (selector.Equals("latest", System.StringComparison.OrdinalIgnoreCase)
						|| int.TryParse(selector, NumberStyles.None, CultureInfo.InvariantCulture, out _))
					{
						var list = ListCheckpoints();
						if (list.Count == 0)
							return "world rollback failed: no checkpoints";
						int idx = 0;
						if (!selector.Equals("latest", System.StringComparison.OrdinalIgnoreCase))
							idx = int.Parse(selector, CultureInfo.InvariantCulture);
						if (idx < 0 || idx >= list.Count)
							return $"world rollback failed: invalid index {idx} (count={list.Count})";
						targetFile = list[idx].FileName;
					}

					bool ok = ONI_Together.SharedUniverse.SingleWorldRollbackService.TryRollbackSingleWorld(
						targetWorld,
						targetFile,
						ONI_Together.SharedUniverse.PerPlayerOwnership.LocalKey,
						Utils.GetLocalPlayerName(),
						isHost: true,
						out string msg);
					return ok ? $"splicing w{targetWorld} -> {targetFile}: {msg}" : $"world rollback failed: {msg}";
				}
				case "open":
					QuickCheckpointScreen.Open();
					return $"open={QuickCheckpointScreen.IsOpen}";
				case "close":
					QuickCheckpointScreen.Close("harness");
					return $"open={QuickCheckpointScreen.IsOpen}";
				default:
					return "usage: sl [list NAME|save [auto|manual]|load [latest|INDEX]|world WORLDID [latest|INDEX|FILE]|interval off|quarter|half|full|3m|5m|open|close]";
			}
		}
	}

	internal sealed class QuickCheckpointBehaviour : MonoBehaviour
	{
		private void Update()
		{
			try
			{
				QuickCheckpointService.TickFromBehaviour();
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[QuickSL] Behaviour update failed: {ex.Message}");
			}
		}
	}
}

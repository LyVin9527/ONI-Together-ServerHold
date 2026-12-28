using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using HarmonyLib;
using Klei;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.ServerMode;
using Shared.ServerMode;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Host-side single-planet independent rollback orchestrator:
	/// snapshots live state L (T1), validates ownership &amp; cross-world duplicant/rocket invariants against
	/// historical checkpoint H (T0), splices the planet and matched rocket interiors via <see cref="SingleWorldSaveSplicer"/> + Klei's
	/// own <see cref="Deserializer"/>/<see cref="Serializer"/> (with <see cref="IsSplicingSave"/> isolating
	/// scene-dependent [OnSerializing]/[OnDeserialized] callbacks), injects <c>PendingTimeShiftSeconds = T1 - T0</c>
	/// for World X, and triggers the battle-tested <see cref="QuickCheckpointService"/> cluster reload.
	/// </summary>
	internal static class SingleWorldRollbackService
	{
		internal const string SplicedFilePrefix = "cp_splice_";

		/// <summary>
		/// True ONLY during the ~5ms off-scene KSerialization splice on Host: skips Klei scene-dependent
		/// [OnSerializing]/[OnSerialized]/[OnDeserialized] hooks on detached deserialized save objects.
		/// </summary>
		internal static volatile bool IsSplicingSave;

		public static CheckpointTimelineMeta BuildTimelineMetaForCurrentState(QuickCheckpointMeta cp)
		{
			double globalTime = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			var meta = new CheckpointTimelineMeta
			{
				FileName = cp.FileName,
				Kind = cp.Kind,
				FileSizeBytes = cp.FileSizeBytes,
				TimestampLocalTicks = cp.TimestampLocal.Ticks,
				GlobalTimeSeconds = globalTime,
				GlobalCycle = cp.Cycle,
				GlobalCyclePercent = cp.CyclePercent,
			};

			var cm = ClusterManager.Instance;
			var timeline = WorldTimelineState.Instance;
			if (cm?.WorldContainers != null)
			{
				for (int i = 0; i < cm.WorldContainers.Count; i++)
				{
					var w = cm.WorldContainers[i];
					if (w == null || w.IsModuleInterior)
						continue;
					string ownerKey = PerPlayerOwnership.OwnerOfWorld(w.id) ?? string.Empty;
					string ownerName = ownerKey.Length > 0 ? PerPlayerOwnership.NameOf(ownerKey) : string.Empty;
					double activeSec = globalTime;
					bool paused = false;
					if (timeline != null && timeline.Model.TryGetEntry(w.id, out var entry) && entry != null)
					{
						activeSec = entry.ActiveSeconds;
						paused = entry.IsPaused;
					}
					meta.Worlds.Add(new CheckpointWorldEntry
					{
						WorldId = w.id,
						WorldName = PodMailState.WorldName(w.id),
						OwnerKey = ownerKey,
						OwnerName = ownerName,
						ActiveSeconds = activeSec,
						ActiveCycle = WorldTimelineModel.CycleNumber(activeSec),
						ActiveCyclePercent = WorldTimelineModel.CyclePercent(activeSec),
						IsPaused = paused,
					});
				}
			}
			return meta;
		}

		public static List<CheckpointTimelineMeta> ListCheckpointsWithTimeline()
		{
			var raw = QuickCheckpointService.ListCheckpoints();
			var list = new List<CheckpointTimelineMeta>(raw.Count);
			for (int i = 0; i < raw.Count; i++)
			{
				var cp = raw[i];
				if (CheckpointTimelineMeta.TryLoadSidecar(cp.FullPath, out var sidecar) && sidecar != null)
				{
					sidecar.FileName = cp.FileName;
					sidecar.FileSizeBytes = cp.FileSizeBytes;
					list.Add(sidecar);
				}
				else
				{
					list.Add(new CheckpointTimelineMeta
					{
						FileName = cp.FileName,
						Kind = cp.Kind,
						FileSizeBytes = cp.FileSizeBytes,
						TimestampLocalTicks = cp.TimestampLocal.Ticks,
						GlobalTimeSeconds = Math.Max(0, cp.Cycle - 1) * 600.0 + cp.CyclePercent * 6.0,
						GlobalCycle = cp.Cycle,
						GlobalCyclePercent = cp.CyclePercent,
					});
				}
			}
			return list;
		}

		public static void HandleCheckpointListRequest(ulong requesterConnId)
		{
			if (!MultiplayerSession.IsHostInSession)
				return;
			var list = ListCheckpointsWithTimeline();
			PacketSender.SendToPlayer(requesterConnId, new CheckpointListResponsePacket { Checkpoints = list });
		}

		public static void HandleClientRollbackRequest(SingleWorldRollbackRequestPacket packet)
		{
			if (!MultiplayerSession.IsHostInSession || packet == null)
				return;

			ulong peerId = NetStats.CurrentRxPeer != 0 ? NetStats.CurrentRxPeer : packet.SenderId;
			if (peerId == 0 || peerId == MultiplayerSession.HostUserID)
			{
				DebugConsole.LogWarning($"[WorldRollback] Rejected spoofed/invalid rollback request from peer={NetStats.CurrentRxPeer}, packetSender={packet.SenderId}.");
				return;
			}

			PlayerIdentityService.TryGetPlayerKey(peerId, out string key);
			string requesterName = Utils.GetPlayerDisplayName(peerId);

			string targetFile = packet.CheckpointFileName ?? string.Empty;
			if (targetFile.Equals("latest", StringComparison.OrdinalIgnoreCase)
				|| int.TryParse(targetFile, NumberStyles.None, CultureInfo.InvariantCulture, out _))
			{
				var list = QuickCheckpointService.ListCheckpoints();
				if (list.Count > 0)
				{
					int idx = targetFile.Equals("latest", StringComparison.OrdinalIgnoreCase)
						? 0
						: int.Parse(targetFile, CultureInfo.InvariantCulture);
					if (idx >= 0 && idx < list.Count)
						targetFile = list[idx].FileName;
				}
			}

			bool ok = TryRollbackSingleWorld(packet.WorldId, targetFile, key, requesterName, isHost: false, out string message);
			PacketSender.SendToPlayer(peerId, new SingleWorldRollbackResultPacket
			{
				Accepted = ok,
				WorldId = packet.WorldId,
				Message = message,
			});
		}

		// Rollbacks refused once because mail crossed planets since the checkpoint; asking again confirms them.
		private static readonly RepeatConfirmation MailConfirmations = new RepeatConfirmation();

		public static bool TryRollbackSingleWorld(
			int worldId,
			string checkpointFileName,
			string requesterKey,
			string requesterName,
			bool isHost,
			out string message)
		{
			bool accepted = false;
			QuickCheckpointMeta backup = null;
			try
			{
				accepted = TryRollbackCore(worldId, checkpointFileName, requesterKey, requesterName, isHost, out message, ref backup);
				return accepted;
			}
			finally
			{
				// The save made for this rollback counts (and pushes out an old one) only when the rollback went ahead.
				if (backup != null && accepted)
					QuickCheckpointService.PruneAfter(Path.Combine(Path.GetDirectoryName(backup.FullPath) ?? string.Empty, Path.GetFileName(checkpointFileName ?? string.Empty)));
				else if (backup != null)
					QuickCheckpointService.Discard(backup);
			}
		}

		private static bool TryRollbackCore(
			int worldId,
			string checkpointFileName,
			string requesterKey,
			string requesterName,
			bool isHost,
			out string message,
			ref QuickCheckpointMeta liveBackup)
		{
			message = string.Empty;
			if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || !Utils.IsInGame())
			{
				message = "仅在联机对局主机上可执行单星回档。";
				return false;
			}
			if (QuickCheckpointService.IsReloading || GameServerHardSync.IsHardSyncInProgress || LiveWorldSwapService.IsSwapInProgress)
			{
				message = "当前正在执行读档、硬同步或热回档，请稍候。";
				return false;
			}

			int resolvedWorld = worldId;
			var requested = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(worldId) : null;
			if (requested != null && requested.IsModuleInterior)
			{
				string key = WorldTimelineService.RocketOwner(requested);
				var claims = SharedUniverseState.Instance?.Model.Claims;
				if (string.IsNullOrEmpty(key) || claims == null || !claims.TryGetHome(key, out resolvedWorld))
				{
					message = $"无法确定火箭 w{worldId} 的母星。请先认领出发星球。";
					return false;
				}
			}
			// The host finishes before the paced upload. A second swap would replace
			// the first ACK set and the smaller payload could finish first.
			if (LiveWorldSwapService.IsWorldLockedForSwap(resolvedWorld))
			{
				message = "该星球的上一次回档尚未同步完成，请稍后再试。";
				return false;
			}
			var cm = ClusterManager.Instance;
			var world = cm != null ? cm.GetWorld(resolvedWorld) : null;
			if (world == null || world.IsModuleInterior)
			{
				message = $"无效的目标星球 w{worldId}。";
				return false;
			}

			string owner = PerPlayerOwnership.OwnerOfWorld(resolvedWorld);
			if (!WorldTimelineModel.CanRollbackWorld(requesterKey, owner, isHost))
			{
				message = "只能独立回档自己所属的星球（房主可回档任意星球）。";
				return false;
			}

			string cpDir = QuickCheckpointService.GetCheckpointDir();
			if (string.IsNullOrEmpty(cpDir))
			{
				message = "存档检查点目录不可用。";
				return false;
			}

			string safeName = Path.GetFileName(checkpointFileName ?? string.Empty);
			string histPath = QuickCheckpointService.FindCheckpoint(safeName);
			if (string.IsNullOrEmpty(safeName) || !File.Exists(histPath))
			{
				message = $"未找到目标检查点文件：{safeName}";
				return false;
			}

			// 0. Fast in-memory pre-validation BEFORE saving PreReload (avoids wasting disk or pruning older checkpoints on rejected requests!).
			byte[] histBytes;
			SaveFileDocument histDoc;
			try
			{
				histBytes = File.ReadAllBytes(histPath);
				histDoc = SingleWorldSaveSplicer.Parse(histBytes);
				if (histDoc.SimSave.GridWidth != Grid.WidthInCells || histDoc.SimSave.GridHeight != Grid.HeightInCells)
				{
					message = $"历史检查点网格尺寸 ({histDoc.SimSave.GridWidth}x{histDoc.SimSave.GridHeight}) 与当前存档 ({Grid.WidthInCells}x{Grid.HeightInCells}) 不一致。";
					return false;
				}
			}
			catch (Exception ex)
			{
				message = $"历史检查点读取/校验失败：{ex.Message}";
				return false;
			}

			// In-transit PodMail is reconciled cleanly by PodMailRollbackRules.BuildPlan (Case A: kept untouched
			// when identical across T0..T1; Case B: post-T0 undelivered outgoing cancelled; Case C: incoming untouched;
			// Case D: already-delivered hist transit items stripped from restored Transit storage). No blanket block!

			CheckpointTimelineMeta.TryLoadSidecar(histPath, out var histMeta);
			double histGlobalTime;
			try { histGlobalTime = RocketSaveRules.Clock(histDoc); }
			catch (InvalidDataException ex)
			{
				message = ex.Message;
				return false;
			}

			// Fast Stage 2A P40<->P41 cross-schema splice gate BEFORE saving PreReload:
			// Refuse local splice immediately when historical checkpoint lacks UniverseAuthorityStateV1 or has mismatched SchemaVersion.
			int liveExpectedAuthVersion = UniverseAuthorityStateV1.Instance != null
				? Math.Max(UniverseAuthorityModel.CurrentSchemaVersion, UniverseAuthorityStateV1.Instance.schemaVersion)
				: UniverseAuthorityModel.CurrentSchemaVersion;
			bool histHasAuth = SingleWorldSaveSplicer.TryReadAuthoritySchemaVersion(histDoc, out int histAuthVersion);
			if (!histHasAuth || histAuthVersion != liveExpectedAuthVersion)
			{
				string schemaReason = !histHasAuth
					? $"当前存档使用宇宙权威架构 v{liveExpectedAuthVersion}，但目标历史检查点属于旧版架构（P40，缺少 UniverseAuthorityStateV1），禁止跨版本局部拼接，请使用 Tier 3 全宇宙回档。"
					: $"当前存档宇宙权威架构版本 (v{liveExpectedAuthVersion}) 与历史检查点 (v{histAuthVersion}) 不一致，禁止跨版本局部拼接，请使用 Tier 3 全宇宙回档。";
				var schemaPlan = RollbackPlanner.Plan(new RollbackPlanRequest
				{
					FullUniverseRequested = false,
					TargetWorldId = resolvedWorld,
					TargetWorldName = PodMailState.WorldName(resolvedWorld),
					RequesterKey = requesterKey ?? string.Empty,
					TargetWorldOwnerKey = owner,
					IsHost = isHost,
					HasAuthoritySchemaMismatch = true,
					AuthoritySchemaMismatchReason = schemaReason,
					TargetCheckpointUtcTicks = UniverseLedgerService.ResolveCheckpointUtcTicks(histPath),
					TargetCheckpointGameTime = histGlobalTime,
					CurrentlyOfflineFloors = UniverseLedgerService.GetActiveOfflineFloors(),
				});
				message = $"单星回档被安全校验拦截：\n{schemaPlan.Reason}";
				DebugConsole.LogWarning($"[WorldRollback] Cross-schema P40<->P41 gate refused w{resolvedWorld} -> {safeName}: {schemaPlan.Reason}");
				return false;
			}

			// Fast Stage 1 planner pre-check BEFORE saving PreReload: avoid creating/discarding a snapshot when
			// ledger already proves a cross-epoch topology boundary or coverage gap for this world.
			bool hasCrossEpochBoundary = UniverseLedgerService.HasCrossEpochBoundaryForWorld(resolvedWorld, histGlobalTime, histPath);
			bool hasCoverageGap = UniverseLedgerService.HasCoverageGapForWorld(resolvedWorld, histGlobalTime, histPath);
			if (hasCrossEpochBoundary || hasCoverageGap)
			{
				var earlyPlan = RollbackPlanner.Plan(new RollbackPlanRequest
				{
					FullUniverseRequested = false,
					TargetWorldId = resolvedWorld,
					TargetWorldName = PodMailState.WorldName(resolvedWorld),
					RequesterKey = requesterKey ?? string.Empty,
					TargetWorldOwnerKey = owner,
					IsHost = isHost,
					HasCrossEpochBoundary = hasCrossEpochBoundary,
					HasCoverageGap = hasCoverageGap,
					TargetCheckpointUtcTicks = UniverseLedgerService.ResolveCheckpointUtcTicks(histPath),
					TargetCheckpointGameTime = histGlobalTime,
					CurrentlyOfflineFloors = UniverseLedgerService.GetActiveOfflineFloors(),
				});
				message = $"单星回档被安全校验拦截：\n{earlyPlan.Reason}";
				DebugConsole.LogWarning($"[WorldRollback] Early planner refused w{resolvedWorld} -> {safeName} (crossEpoch={hasCrossEpochBoundary}, coverageGap={hasCoverageGap}): {earlyPlan.Reason}");
				return false;
			}

			// Mail that arrived since the checkpoint is on both sides of this planet's border: the other planet keeps its state, so
			// what was sent comes back here a second time and what was received is gone. Say so once; asking again goes ahead.
			var mailCrossed = PodMailLedgerState.Instance != null
				? PodMailLedgerState.Instance.Ledger.CrossedSince(resolvedWorld, histGlobalTime)
				: new List<MailDelivery>();
			if (mailCrossed.Count > 0 && !MailConfirmations.Confirm($"{requesterKey}|{resolvedWorld}|{safeName}", Shared.Time.MonotonicClock.Seconds))
			{
				message = $"该检查点之后有 {mailCrossed.Count} 单打印舱邮包进出过本星，单星回档无法把它们一起撤回：\n"
					+ PodMailLedger.Describe(mailCrossed, resolvedWorld, PodMailState.WorldName)
					+ $"\n仍要回档，请在 {RepeatConfirmation.DefaultWindowSeconds:0} 秒内对同一检查点再操作一次。";
				return false;
			}

			// 1. Save live PreReload snapshot L (T1) right now so every other player's planet stays at exact live T1!
			liveBackup = QuickCheckpointService.SaveCheckpoint(QuickCheckpointKind.PreReload, silent: true, protectedPath: histPath, prune: false);
			if (liveBackup == null || !File.Exists(liveBackup.FullPath))
			{
				message = "保存当前实时快照失败，单星回档已中止（未改动任何数据）。";
				return false;
			}

			try
			{
				byte[] liveBytes = File.ReadAllBytes(liveBackup.FullPath);

				var rect = new WorldRect(
					resolvedWorld,
					world.WorldOffset.x,
					world.WorldOffset.y,
					world.WorldSize.x,
					world.WorldSize.y);

				int gridWidth = Grid.WidthInCells;
				var liveDoc = SingleWorldSaveSplicer.Parse(liveBytes);
				if (liveDoc.SimSave.GridWidth != gridWidth || liveDoc.SimSave.GridHeight != Grid.HeightInCells)
					throw new InvalidDataException("当前快照与游戏网格尺寸不一致。");
				double liveGlobalTime = RocketSaveRules.Clock(liveDoc);
				double timeDeltaT1MinusT0 = liveGlobalTime - histGlobalTime;
				OwnerCluster cluster = null;
				string clusterBlockReason = null;
				if (HasRocketRecords(liveDoc) || HasRocketRecords(histDoc))
				{
					IsSplicingSave = true;
					try
					{
						cluster = OwnerCluster.Resolve(rect, ReadRocketSave(liveDoc), ReadRocketSave(histDoc), gridWidth, Grid.HeightInCells, PerPlayerOwnership.OwnerOfWorld);
					}
					catch (InvalidDataException ex)
					{
						clusterBlockReason = ex.Message;
					}
					finally
					{
						IsSplicingSave = false;
						LoadKSerializationDirectory(liveDoc.DirectoryRawBytes);
					}
				}

				bool isHomeWorld = WorldTimelineService.IsClaimableHomeWorld(resolvedWorld);
				bool hasAnyRocketOnTargetWorld = cluster?.HasRockets == true
					|| cluster?.HasForeignDockedRocket == true
					|| LiveWorldSwapService.HasRocketOnWorld(rect, out _);
				bool authSchemaCompatible = SingleWorldSaveSplicer.CheckAuthoritySchemaCompatibleForSplice(
					liveDoc, histDoc, requireBothPresent: true, out string authSchemaErr);

				var planReq = new RollbackPlanRequest
				{
					FullUniverseRequested = false,
					TargetWorldId = resolvedWorld,
					TargetWorldName = PodMailState.WorldName(resolvedWorld),
					RequesterKey = requesterKey ?? string.Empty,
					TargetWorldOwnerKey = owner,
					IsHost = isHost,
					IsClaimableHomeWorld = isHomeWorld,
					IsModuleInterior = world.IsModuleInterior,
					LiveSwapEnabled = true,
					HasActiveReloadOrSwap = QuickCheckpointService.IsReloading || GameServerHardSync.IsHardSyncInProgress || LiveWorldSwapService.IsSwapInProgress,
					HasWorldSwapLock = LiveWorldSwapService.IsWorldLockedForSwap(resolvedWorld),
					HasOwnedRockets = cluster?.HasRockets == true,
					HasAnyRocketOnTargetWorld = hasAnyRocketOnTargetWorld,
					HasForeignDockedRocket = cluster?.HasForeignDockedRocket == true,
					HasCrossEpochBoundary = hasCrossEpochBoundary,
					HasCoverageGap = hasCoverageGap,
					HasAuthoritySchemaMismatch = !authSchemaCompatible,
					AuthoritySchemaMismatchReason = authSchemaErr ?? string.Empty,
					TargetCheckpointUtcTicks = UniverseLedgerService.ResolveCheckpointUtcTicks(histPath),
					TargetCheckpointGameTime = histGlobalTime,
					LiveGameTime = liveGlobalTime,
					CurrentlyOfflineFloors = UniverseLedgerService.GetActiveOfflineFloors(),
				};
				if (!string.IsNullOrEmpty(clusterBlockReason))
					planReq.StructuralBlockReasons.Add(clusterBlockReason);

				var plan = RollbackPlanner.Plan(planReq);
				if (plan.Tier == RollbackTier.Blocked || plan.Tier == RollbackTier.Tier3FullUniverse)
				{
					message = $"单星回档被安全校验拦截：\n{plan.Reason}";
					DebugConsole.LogWarning($"[WorldRollback] Planner refused single-world rollback for w{resolvedWorld} -> {safeName} (tier={plan.Tier}): {plan.Reason}");
					return false;
				}

				IReadOnlyList<WorldRect> worlds = cluster?.Worlds ?? new[] { rect };
				if (resolvedWorld != worldId)
				{
					bool included = false;
					foreach (var selected in worlds)
						if (selected.WorldId == worldId) included = true;
					if (!included)
					{
						message = $"火箭内舱 w{worldId} 不在本次母星回档范围内，请确认停靠位置并换用其他检查点。";
						return false;
					}
				}

				var liveSgForMail = FindSaveGameRootRecord(liveDoc.Ksav);
				var histSgForMail = FindSaveGameRootRecord(histDoc.Ksav);
				var liveMailBytesForPlan = liveSgForMail?.FindComponent(typeof(PodMailState).FullName)?.RawBytes;
				var histMailBytesForPlan = histSgForMail?.FindComponent(typeof(PodMailState).FullName)?.RawBytes;
				var targetWorldIdsForMail = new List<int>(worlds.Count);
				for (int wi = 0; wi < worlds.Count; wi++)
					targetWorldIdsForMail.Add(worlds[wi].WorldId);
				var podMailPlan = BuildPodMailRollbackPlanWithKlei(
					liveDoc.DirectoryRawBytes, histDoc.DirectoryRawBytes, liveMailBytesForPlan, histMailBytesForPlan, targetWorldIdsForMail);
				if (podMailPlan.TouchesSenderTransit)
				{
					DebugConsole.Log($"[WorldRollback] PodMail transit plan for w{resolvedWorld}: preserved=[{string.Join(",", podMailPlan.PreservedOutgoingShipmentIds)}] cancelled=[{string.Join(",", podMailPlan.CancelledOutgoingShipmentIds)}] strippedDelivered=[{string.Join(",", podMailPlan.StrippedDeliveredOutgoingShipmentIds)}] stripItems={podMailPlan.HistTransitItemIdsToStrip.Count} (using cold splice reload).");
				}

				var options = new SingleWorldSpliceOptions
				{
					TargetWorld = rect,
					Cluster = cluster,
					WorldNameAt = (x, y) =>
					{
						int cell = Grid.XYToCell((int)x, (int)y);
						return Grid.IsValidCell(cell) && Grid.WorldIdx[cell] != byte.MaxValue
							? PodMailState.WorldName(Grid.WorldIdx[cell]) : "星图";
					},
					MinNewInstanceId = KPrefabID.NextUniqueID,
					IsSimCellOccupierPrefab = tag => Assets.GetPrefab(tag)?.GetComponent<SimCellOccupier>() != null,
					IsClusterGridEntityPrefab = tag => Assets.GetPrefab(tag)?.GetComponent<ClusterGridEntity>() != null,
					IsProvenBornInTargetWorld = dupeId => UniverseLedgerService.IsProvenBornInTargetWorld(dupeId, resolvedWorld, histPath),
					RequireAuthoritySchemaMatch = true,
					ReadMinionStorageTargetIds = ReadMinionStorageTargetIdsWithKlei,
					ValidatePodMailConflict = ValidatePodMailConflictWithKlei,
					ForceExcludeHistoricalItemIds = podMailPlan.HistTransitItemIdsToStrip.Count > 0 ? podMailPlan.HistTransitItemIdsToStrip : null,
					SplicePrefixSectionWithMinUniqueId = (liveDir, histDir, livePrefix, histPrefix, minNextUniqueId) =>
						SplicePrefixWithKlei(liveDir, histDir, livePrefix, histPrefix, worlds, gridWidth, minNextUniqueId),
					SpliceGameSaveDataSection = (liveDir, histDir, liveGsd, histGsd) =>
						SpliceGameSaveDataWithKlei(liveDir, histDir, liveGsd, histGsd, worlds, gridWidth),
					SpliceSaveGameComponent = (liveDir, histDir, compName, liveComp, histComp) =>
						SpliceSaveGameComponentWithKlei(liveDir, histDir, compName, liveComp, histComp, worlds, gridWidth, timeDeltaT1MinusT0, histGlobalTime),
					GetExtraDirectoryBytes = CaptureCurrentKSerializationDirectory,
				};

				string worldName = PodMailState.WorldName(resolvedWorld);
				string cpLabel = histMeta != null
					? histMeta.FormatForWorld(resolvedWorld, QuickCheckpointService.KindLabel(histMeta.Kind))
					: QuickCheckpointService.FormatLabel(histPath);
				string subject = $"「{worldName}」(w{resolvedWorld})" + (cluster?.HasRockets == true ? "及关联火箭" : string.Empty);
				if (resolvedWorld != worldId) subject += $"（含内舱 w{worldId}）";
				string overlayLabel = $"单星回档{subject} → {cpLabel}（其他星球保留）";

				// Fast-path check for zero-disruption live in-place Home Planet rollback (governed by unified RollbackPlanner):
				// SKIP the expensive ~5.5s full-cluster Splice() & disk write on the hot path! Validate cross-world
				// invariants + build ONLY Planet W's compact payload directly, and run Splice() lazily ONLY if an
				// emergency fallback reload is ever required.
				// When target world's own PodMailbox.Transit storage is affected (Cases A/B/D), route through cold
				// spliced reload so PodMailbox.Transit + PodMailState reconcile atomically without LiveSwap races.
				bool eligibleForLiveSwap = plan.Tier == RollbackTier.Tier1LiveSwap && !podMailPlan.TouchesSenderTransit;
				string liveFallbackReason = plan.Reason;

				if (eligibleForLiveSwap)
				{
					float t0Fast = Time.realtimeSinceStartup;
					var conflict = SingleWorldSaveSplicer.ValidateCrossWorldSafety(
						liveDoc,
						histDoc,
						options.TargetWorld,
						options.LiveInteriorParentByWorld,
						options.HistoricalInteriorParentByWorld,
						options.ReadMinionStorageTargetIds, cluster, options.WorldNameAt,
						options.IsProvenBornInTargetWorld);

					if (options.ValidatePodMailConflict != null)
					{
						var liveSg = FindSaveGameRootRecord(liveDoc.Ksav);
						var histSg = FindSaveGameRootRecord(histDoc.Ksav);
						var liveMailBytes = liveSg?.FindComponent(typeof(PodMailState).FullName)?.RawBytes;
						var histMailBytes = histSg?.FindComponent(typeof(PodMailState).FullName)?.RawBytes;
						string mailErr = options.ValidatePodMailConflict(liveDoc.DirectoryRawBytes, histDoc.DirectoryRawBytes, liveMailBytes, histMailBytes, resolvedWorld);
						if (!string.IsNullOrEmpty(mailErr))
							conflict.Conflicts.Add(mailErr);
					}

					if (conflict.HasConflict)
					{
						string conflictText = string.Join("\n", conflict.Conflicts);
						message = $"单星回档被安全校验拦截：\n{conflictText}";
						DebugConsole.LogWarning($"[WorldRollback] Blocked w{resolvedWorld} live rollback to {safeName}: {conflictText}");
						return false;
					}

					try
					{
						// A rocket in either save (the same one, else it was a conflict above): only a full load puts it back together.
						if (conflict.LiveWorldRocketIds.Count + conflict.HistoricalWorldRocketIds.Count > 0)
							throw new InvalidOperationException("a rocket stands on this planet");

						var swapPayload = BuildLiveWorldSwapPayloadFromDocs(
							liveDoc,
							histDoc,
							options,
							rect,
							gridWidth,
							Grid.HeightInCells,
							liveGlobalTime,
							timeDeltaT1MinusT0,
							histGlobalTime,
							worldName,
							cpLabel,
							requesterName,
							out var extract);

						float prepMs = (Time.realtimeSinceStartup - t0Fast) * 1000f;
						DebugConsole.Log($"[WorldRollback] Prepared live swap payload for w{resolvedWorld} ('{worldName}') from {safeName} in {prepMs:F0} ms (timeShift=+{swapPayload.TimeDeltaT1MinusT0:F1}s, skipped full-cluster splice).");

						Func<string> lazyBuildFallbackSplicedSave = () =>
						{
							SingleWorldSpliceResult fbRes;
							IsSplicingSave = true;
							try { fbRes = SingleWorldSaveSplicer.Splice(liveBytes, histBytes, options); }
							finally { IsSplicingSave = false; }
							if (!fbRes.Success || fbRes.OutputSaveBytes == null)
								return null;
							string fbPath = Path.Combine(cpDir, $"{SplicedFilePrefix}w{resolvedWorld}_{System.DateTime.Now:yyyyMMdd_HHmmss}.sav");
							File.WriteAllBytes(fbPath, fbRes.OutputSaveBytes);
							return fbPath;
						};

						if (LiveWorldSwapService.TryStartHostLiveSwap(swapPayload, extract.LiveOwnedPrefabCounts, lazyBuildFallbackSplicedSave, liveBackup.FullPath, overlayLabel, out string swapErr))
						{
							UniverseLedgerService.RecordRollbackExecuted(RollbackTier.Tier1LiveSwap, resolvedWorld, safeName, requesterKey);
							message = $"正在无感热回档母星「{worldName}」（其他星球不受影响）...";
							AnnounceCrossedItems(extract.CrossedItems, worldName);
							return true;
						}
						DebugConsole.LogWarning($"[WorldRollback] Live swap declined for w{resolvedWorld} ({swapErr}); falling back to full spliced reload.");
					}
					catch (Exception swapEx)
					{
						DebugConsole.LogWarning($"[WorldRollback] Building live swap payload for w{resolvedWorld} failed ({swapEx.Message}); falling back to full spliced reload.");
					}
				}
				else
				{
					DebugConsole.Log($"[WorldRollback] Using full spliced reload for w{resolvedWorld} (liveSwap skipped: {liveFallbackReason}).");
				}

				float t0 = Time.realtimeSinceStartup;
				SingleWorldSpliceResult spliceResult;
				IsSplicingSave = true;
				try
				{
					// A failed live extract can already have rewritten historical records; only reuse pristine docs.
					spliceResult = eligibleForLiveSwap
						? SingleWorldSaveSplicer.Splice(liveBytes, histBytes, options)
						: SingleWorldSaveSplicer.SpliceDocuments(liveDoc, histDoc, options);
					if (spliceResult.Success && cluster?.HasRockets == true)
					{
						var expected = RocketSaveRules.BuildExpectedCrewAfterSplice(
							RocketSaveRules.Crew(liveDoc.Ksav),
							spliceResult.ConflictReport.LiveWorldDupeIds,
							spliceResult.ConflictReport.HistoricalWorldDupeIds,
							options.IsProvenBornInTargetWorld);
						var output = SingleWorldSaveSplicer.Parse(spliceResult.OutputSaveBytes);
						var map = ReadRocketSave(output);
						if (!cluster.OutputWorldIds.SetEquals(map.Worlds.Keys))
							throw new InvalidDataException("回档后世界编号不一致。");
						RocketSaveRules.VerifyClosure(map, output.Ksav, expected);
					}
				}
				finally
				{
					IsSplicingSave = false;
					LoadKSerializationDirectory(liveDoc.DirectoryRawBytes);
				}
				float spliceMs = (Time.realtimeSinceStartup - t0) * 1000f;

				if (!spliceResult.Success)
				{
					message = $"单星回档被安全校验拦截：\n{spliceResult.Error}";
					DebugConsole.LogWarning($"[WorldRollback] Blocked w{resolvedWorld} rollback to {safeName}: {spliceResult.Error}");
					return false;
				}

				string splicedPath = Path.Combine(cpDir, $"{SplicedFilePrefix}w{resolvedWorld}_{System.DateTime.Now:yyyyMMdd_HHmmss}.sav");
				File.WriteAllBytes(splicedPath, spliceResult.OutputSaveBytes);

				DebugConsole.Log($"[WorldRollback] Spliced w{resolvedWorld} ('{worldName}') from {safeName} in {spliceMs:F0} ms " +
					$"(simCells={spliceResult.SplicedSimCells}, replacedEnts={spliceResult.ReplacedEntityCount}, keptOther={spliceResult.KeptOtherWorldEntityCount}, " +
					$"dedupIds={spliceResult.DeduplicatedInstanceIds}, maxId={spliceResult.OutputMaxInstanceId}, timeShift=+{timeDeltaT1MinusT0:F1}s)");

				try
				{
					OxySyncChat.AddSystemMessage($"{requesterName} 发起独立回档：{subject}回到 {cpLabel}（全员短暂重载，其他星球保留当前进度）。");
				}
				catch { }

				JoinReplayManager.InvalidateAll("world-transition");
				if (!QuickCheckpointService.ReloadSplicedCheckpoint(splicedPath, overlayLabel, out string reloadErr))
				{
					try { if (File.Exists(splicedPath)) File.Delete(splicedPath); } catch { }
					message = $"启动拼接存档重载失败：{reloadErr}";
					return false;
				}

				UniverseLedgerService.RecordRollbackExecuted(
					cluster?.HasRockets == true ? RollbackTier.Tier2ClusterSplice : RollbackTier.Tier1ColdSplice,
					resolvedWorld,
					safeName,
					requesterKey);
				AnnounceCrossedItems(spliceResult.CrossedItems, worldName);
				message = $"已开始回档{subject}，全员预计重载约 5 秒。";
				return true;
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[WorldRollback] Single-world splice failed for w{resolvedWorld}: {ex}");
				message = $"单星拼接异常：{ex.Message}";
				return false;
			}
		}

		/// <summary>
		/// Tells the players which goods crossed the planet's border since the checkpoint and what became of them. The rollback has
		/// been started by now: whatever goes wrong here must not look like a failure of it.
		/// </summary>
		private static void AnnounceCrossedItems(CrossedItems crossed, string worldName)
		{
			if (crossed == null)
				return;
			try
			{
				if (crossed.LeftOut.Count > 0)
					DedicatedCommandHandler.BroadcastSystemNotice($"检查点之后已有 {crossed.LeftOut.Count} 件物资从「{worldName}」运到其他星球，回档没有再恢复一份（{SummarizeItems(crossed.LeftOut)}）。");
				if (crossed.Vanishing.Count > 0)
					DedicatedCommandHandler.BroadcastSystemNotice($"检查点之后从其他星球运到「{worldName}」的 {crossed.Vanishing.Count} 件物资随回档消失（{SummarizeItems(crossed.Vanishing)}）。");
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[WorldRollback] Telling the players about goods that crossed the border failed: {ex.Message}");
			}
		}

		private static string SummarizeItems(List<string> prefabTags)
		{
			const int maxKinds = 5;
			var counts = new Dictionary<string, int>();
			foreach (string tag in prefabTags)
			{
				counts.TryGetValue(tag, out int n);
				counts[tag] = n + 1;
			}
			var parts = new List<string>();
			foreach (var kv in counts)
			{
				if (parts.Count == maxKinds)
				{
					parts.Add("等");
					break;
				}
				var prefab = Assets.GetPrefab(kv.Key);
				parts.Add($"{(prefab != null ? prefab.GetProperName() : kv.Key)}×{kv.Value}");
			}
			return string.Join("、", parts);
		}

		private static bool HasRocketRecords(SaveFileDocument doc)
		{
			foreach (var group in doc.Ksav.Groups)
			{
				if (group.Records.Count == 0) continue;
				var first = group.Records[0];
				if (group.PrefabTag == "Clustercraft" || first.FindComponent("Clustercraft") != null
					|| first.FindComponent("RocketModuleCluster") != null || first.FindComponent("PassengerRocketModule") != null
					|| first.FindComponent("ClustercraftExteriorDoor") != null || first.FindComponent("RoboPilotModule") != null)
					return true;
			}
			return false;
		}

		// U60: WorldContainer.ParentWorldId is rebuilt on spawn, not saved. A docked module has a physical
		// tile; MoveToSpace parks every module at (-1,-1). A flight's previous pad/hex gives its departure
		// world, not its destination (which could belong to a completely different player).
		private static RocketSave ReadRocketSave(SaveFileDocument doc)
		{
			LoadKSerializationDirectory(doc.DirectoryRawBytes);
			var save = new RocketSave();
			var asteroids = new Dictionary<AxialI, int>();
			var interiors = new Dictionary<SaveLoadRootRecord, WorldRect>();
			var parts = new Dictionary<int, SaveLoadRootRecord>();
			var craftRoots = new List<SaveLoadRootRecord>();
			foreach (var group in doc.Ksav.Groups)
			foreach (var record in group.Records)
			{
				var worldBlob = record.FindComponent("WorldContainer");
				if (worldBlob != null)
				{
					var wc = DeserializeTypelessBlob<WorldContainer>(worldBlob.RawBytes);
					var rect = new WorldRect(wc.id, wc.WorldOffset.x, wc.WorldOffset.y, wc.WorldSize.x, wc.WorldSize.y);
					save.Worlds.Add(wc.id, rect);
					var asteroid = record.FindComponent("AsteroidGridEntity");
					if (wc.IsModuleInterior)
						interiors.Add(record, rect);
					else if (asteroid != null)
					{
						save.Planets.Add(wc.id);
						asteroids.Add(DeserializeTypelessBlob<AsteroidGridEntity>(asteroid.RawBytes).Location, wc.id);
					}
				}
				if (record.FindComponent("Clustercraft") != null)
					craftRoots.Add(record);
				if (record.FindComponent("RocketModuleCluster") != null || record.FindComponent("LaunchPad") != null)
				{
					if (!record.TryReadKPrefabInstanceId(out int id) || id <= 0)
						throw new InvalidDataException("火箭或发射台缺少存档编号，请换用其他检查点。");
					parts.Add(id, record);
				}
			}

			foreach (var root in craftRoots)
			{
				var link = root.FindComponent("CraftModuleInterface");
				var trip = root.FindComponent("RocketClusterDestinationSelector");
				if (link == null || trip == null || !root.TryReadKPrefabInstanceId(out int id))
					throw new InvalidDataException("火箭存档缺少模块关联或航线，请换用其他检查点。");
				root.TryReadNetworkIdentityNetId(out int netId);
				var craft = new SavedRocket { Id = id, NetId = netId };
				var modules = DeserializeTypelessBlob<CraftModuleInterface>(link.RawBytes);
				var selector = DeserializeTypelessBlob<RocketClusterDestinationSelector>(trip.RawBytes);
				if (modules.preferredLaunchPad != null)
					craft.LaunchWorlds.AddRange(modules.preferredLaunchPad.Keys);
				if (asteroids.TryGetValue(selector.m_destination, out int destination)) craft.Destination = destination;
				if (modules.modules != null)
					foreach (var legacy in modules.modules) craft.Modules.Add(legacy?.id ?? -1);
				if (modules.ClusterModules != null)
					foreach (var module in modules.ClusterModules) craft.Modules.Add(module?.id ?? -1);
				if (craft.Modules.Count == 0 && !interiors.ContainsKey(root))
				{
					foreach (var group in doc.Ksav.Groups)
						if (group.Records.Remove(root)) break;
					continue;
				}
				if (interiors.TryGetValue(root, out var cabinRect))
				{
					if (root.FindComponent("WorldInventory") == null)
						throw new InvalidDataException($"火箭 (ID={id}) 的内舱不完整，请选用建造或拆除完成后的检查点。");
					craft.Interior = cabinRect;
				}
				int prevPadId = selector.m_prevLaunchPad?.id ?? -1;
				int prevPlanet = FlyingInteriorRules.HasValidPreviousDestination(
					craft.LaunchWorlds.Count,
					prevPadId > 0,
					selector.PreviousDestination.r,
					selector.PreviousDestination.q)
					&& asteroids.TryGetValue(selector.PreviousDestination, out int departure)
					? departure : -1;
				save.LinkRocket(craft, parts, prevPadId, prevPlanet);
			}
			return save;
		}

		private static List<int> ReadMinionStorageTargetIdsWithKlei(byte[] dirBytes, byte[] compRawBytes)
		{
			var result = new List<int>();
			if (compRawBytes == null || compRawBytes.Length == 0)
				return result;
			try
			{
				LoadKSerializationDirectory(dirBytes);
				var ms = DeserializeTypelessBlob<MinionStorage>(compRawBytes);
				if (!ReferenceEquals(ms, null) && ms.serializedMinions != null)
				{
					for (int i = 0; i < ms.serializedMinions.Count; i++)
					{
						var r = ms.serializedMinions[i].serializedMinion;
						if (r != null && r.id > 0)
							result.Add(r.id);
					}
				}
			}
			catch (Exception ex)
			{
				throw new InvalidDataException("无法核对休眠复制人的归属，请换用其他检查点。", ex);
			}
			return result;
		}

		private static MailSaveData ReadPodMailSaveData(byte[] dir, byte[] blob)
		{
			if (blob == null || blob.Length == 0)
				return new MailSaveData();
			LoadKSerializationDirectory(dir);
			var pm = DeserializeTypelessBlob<PodMailState>(blob);
			if (ReferenceEquals(pm, null))
				return new MailSaveData();
			return new MailSaveData
			{
				Version = pm.dataVersion,
				NextId = pm.nextId,
				Ids = pm.ids ?? new List<int>(),
				FromWorlds = pm.fromWorlds ?? new List<int>(),
				ToWorlds = pm.toWorlds ?? new List<int>(),
				DispatchedAt = pm.dispatchedAt ?? new List<float>(),
				ArriveAt = pm.arriveAt ?? new List<float>(),
				ItemCounts = pm.itemCounts ?? new List<int>(),
				ItemIds = pm.itemIds ?? new List<int>(),
			};
		}

		private static PodMailRollbackPlan BuildPodMailRollbackPlanWithKlei(
			byte[] liveDir, byte[] histDir, byte[] liveBlob, byte[] histBlob, IEnumerable<int> targetWorldIds)
		{
			try
			{
				var liveData = ReadPodMailSaveData(liveDir, liveBlob);
				var histData = ReadPodMailSaveData(histDir, histBlob);
				return PodMailRollbackRules.BuildPlan(liveData, histData, targetWorldIds);
			}
			finally
			{
				LoadKSerializationDirectory(liveDir);
			}
		}

		private static string ValidatePodMailConflictWithKlei(byte[] liveDir, byte[] histDir, byte[] liveBlob, byte[] histBlob, int worldId)
		{
			try
			{
				// All valid in-transit PodMail states (Cases A/B/C/D/E) are safely reconciled by PodMailRollbackRules
				// + SplicePodMailStateBlob + ForceExcludeHistoricalItemIds. Only block if a blob is unreadable/corrupt.
				_ = ReadPodMailSaveData(liveDir, liveBlob);
				_ = ReadPodMailSaveData(histDir, histBlob);
				return null;
			}
			catch (Exception ex)
			{
				return $"无法读取打印舱邮包状态（w{worldId}）：{ex.Message}";
			}
			finally
			{
				LoadKSerializationDirectory(liveDir);
			}
		}

		// ---- Typed Klei KSerialization Splicers (exact Serialize vs SerializeTypeless wire match!) ---------

		private static byte[] SplicePrefixWithKlei(
			byte[] liveDir, byte[] histDir, byte[] livePrefix, byte[] histPrefix, IReadOnlyList<WorldRect> worlds, int gridWidth, int minNextUniqueId)
		{
			try
			{
				LoadKSerializationDirectory(liveDir);
				if (!TryReadPrefixObjects(livePrefix, out var liveRoot, out var liveSettings))
					throw new InvalidDataException("无法解析当前存档的 world 前缀段。");

				LoadKSerializationDirectory(histDir);
				if (!TryReadPrefixObjects(histPrefix, out var histRoot, out var histSettings))
					throw new InvalidDataException("无法解析历史检查点的 world 前缀段。");

				LoadKSerializationDirectory(liveDir);

				// 1. Splice GridVisible (byte[W*H]), GridSpawnable (byte[W*H]), GridDamage (float[W*H] = 4B/cell).
				foreach (var rect in worlds)
				{
					SpliceStreamedGridBytes(liveRoot.streamed, histRoot.streamed, "GridVisible", 1, rect, gridWidth);
					SpliceStreamedGridBytes(liveRoot.streamed, histRoot.streamed, "GridSpawnable", 1, rect, gridWidth);
					SpliceStreamedGridBytes(liveRoot.streamed, histRoot.streamed, "GridDamage", 4, rect, gridWidth);
				}

				// 2. Align Game.Settings.nextUniqueID strictly above BOTH saves AND any deduplicated InstanceIDs!
				int maxBase = Math.Max(Math.Max(liveSettings.nextUniqueID, histSettings.nextUniqueID), minNextUniqueId);
				liveSettings.nextUniqueID = checked(maxBase + 256);

				using var ms = new MemoryStream(livePrefix.Length + 256);
				using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
				w.WriteKleiString("world");
				Serializer.Serialize(liveRoot, w);
				Serializer.Serialize(liveSettings, w);
				w.Flush();
				return ms.ToArray();
			}
			finally
			{
				LoadKSerializationDirectory(liveDir);
			}
		}

		private static void LoadKSerializationDirectory(byte[] dirRawBytes)
		{
			if (dirRawBytes == null || dirRawBytes.Length == 0)
				return;
			KSerialization.Manager.DeserializeDirectory(new FastReader(dirRawBytes));
		}

		private static byte[] CaptureCurrentKSerializationDirectory()
		{
			using var ms = new MemoryStream(32768);
			using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
			KSerialization.Manager.SerializeDirectory(w);
			w.Flush();
			return ms.ToArray();
		}

		private static bool TryReadPrefixObjects(byte[] raw, out SaveFileRoot root, out Game.Settings settings)
		{
			root = null;
			settings = null;
			var reader = new FastReader(raw);
			string worldTag = reader.ReadKleiString();
			if (worldTag != "world")
				return false;
			root = new SaveFileRoot();
			if (!Deserializer.Deserialize(root, reader)) return false;
			settings = new Game.Settings();
			return Deserializer.Deserialize(settings, reader);
		}

		private static void SpliceStreamedGridBytes(
			Dictionary<string, byte[]> liveStreamed,
			Dictionary<string, byte[]> histStreamed,
			string key,
			int strideBytes,
			WorldRect rect,
			int gridWidth)
		{
			if (liveStreamed == null || histStreamed == null || !liveStreamed.TryGetValue(key, out byte[] liveArr)
				|| !histStreamed.TryGetValue(key, out byte[] histArr) || liveArr == null || histArr == null
				|| liveArr.Length != histArr.Length || liveArr.Length != gridWidth * Grid.HeightInCells * strideBytes)
				throw new InvalidDataException($"存档网格 {key} 缺失或尺寸不匹配。");

			int totalCells = liveArr.Length / strideBytes;
			int gridHeight = gridWidth > 0 ? totalCells / gridWidth : 0;
			int minX = Math.Max(0, rect.OffsetX);
			int maxX = Math.Min(gridWidth, rect.MaxXExclusive);
			int minY = Math.Max(0, rect.OffsetY);
			int maxY = Math.Min(gridHeight, rect.MaxYExclusive);
			int rowBytes = Math.Max(0, maxX - minX) * strideBytes;
			if (rowBytes <= 0 || maxY <= minY)
				return;

			for (int y = minY; y < maxY; y++)
			{
				int byteOff = (y * gridWidth + minX) * strideBytes;
				Buffer.BlockCopy(histArr, byteOff, liveArr, byteOff, rowBytes);
			}
		}

		private static (float X, float Y)? RocketCellCenter(WorldDetailSave.OverworldCell cell)
		{
			if (cell == null || cell.zoneType != ProcGen.SubWorld.ZoneType.RocketInterior) return null;
			var points = cell.poly?.Vertices;
			if (points == null || points.Count < 3) throw new InvalidDataException("无效的火箭内舱分区。");
			double x = 0, y = 0;
			foreach (var point in points) { x += point.x; y += point.y; }
			return ((float)(x / points.Count), (float)(y / points.Count));
		}

		private static byte[] SpliceGameSaveDataWithKlei(
			byte[] liveDir, byte[] histDir, byte[] liveBytes, byte[] histBytes, IReadOnlyList<WorldRect> worlds, int gridWidth)
		{
			try
			{
				LoadKSerializationDirectory(liveDir);
				var liveReader = new FastReader(liveBytes);
				var liveData = new Game.GameSaveData();
				if (!Deserializer.Deserialize(liveData, liveReader)) throw new InvalidDataException("当前存档 GameSaveData 无法读取。");

				LoadKSerializationDirectory(histDir);
				var histReader = new FastReader(histBytes);
				var histData = new Game.GameSaveData();
				if (!Deserializer.Deserialize(histData, histReader)) throw new InvalidDataException("历史存档 GameSaveData 无法读取。");

				LoadKSerializationDirectory(liveDir);

				if (worlds.Count > 1)
				{
					// Allocation changes remain refused: the removal and restoration rectangles coincide.
					var cabins = new List<WorldRect>(worlds);
					cabins.RemoveAt(0);
					RocketSaveRules.SpliceOverworldCells(liveData.worldDetail.overworldCells, histData.worldDetail.overworldCells,
						cabins, cabins, RocketCellCenter);
				}

				foreach (var rect in worlds)
				{
					SpliceConduitFlowData(liveData.gasConduitFlow, histData.gasConduitFlow, rect, gridWidth);
					SpliceConduitFlowData(liveData.liquidConduitFlow, histData.liquidConduitFlow, rect, gridWidth);
					SpliceFallingWaterData(liveData.fallingWater, histData.fallingWater, rect);
					SpliceBubbleManagerData(liveData.bubbleManager, histData.bubbleManager, rect.WorldId);
					SpliceUnstableGroundData(liveData.unstableGround, histData.unstableGround, rect);
					SpliceSpaceScannerData(liveData.spaceScannerNetworkManager, histData.spaceScannerNetworkManager, rect.WorldId);
				}

				using var ms = new MemoryStream(liveBytes.Length + 1024);
				using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
				Serializer.Serialize(liveData, w);
				w.Flush();
				return ms.ToArray();
			}
			finally
			{
				LoadKSerializationDirectory(liveDir);
			}
		}

		private static void SpliceBubbleManagerData(BubbleManager live, BubbleManager hist, int worldId)
		{
			if (ReferenceEquals(live, null) || ReferenceEquals(hist, null))
				return;
			if (live.bubbles == null)
				return;
			var toRemove = new List<BubbleManager.WorldArchetype>();
			foreach (var kv in live.bubbles)
			{
				if (kv.Key.worldIdx == worldId)
					toRemove.Add(kv.Key);
			}
			for (int i = 0; i < toRemove.Count; i++)
				live.bubbles.Remove(toRemove[i]);

			if (hist.bubbles != null)
			{
				foreach (var kv in hist.bubbles)
				{
					if (kv.Key.worldIdx != worldId)
						continue;
					live.bubbles[kv.Key] = kv.Value;
					if (live.archetypes != null && hist.archetypes != null
						&& !live.archetypes.ContainsKey(kv.Key.archetype)
						&& hist.archetypes.TryGetValue(kv.Key.archetype, out var arch))
					{
						live.archetypes[kv.Key.archetype] = arch;
					}
				}
			}
		}

		private static void SpliceSpaceScannerData(SpaceScannerNetworkManager live, SpaceScannerNetworkManager hist, int worldId)
		{
			if (ReferenceEquals(live, null) || ReferenceEquals(hist, null))
				return;
			if (live.worldIdToDataMap == null)
				return;
			if (hist.worldIdToDataMap != null && hist.worldIdToDataMap.TryGetValue(worldId, out var histWorldData))
				live.worldIdToDataMap[worldId] = histWorldData;
			else
				live.worldIdToDataMap.Remove(worldId);
		}

		private static void SpliceConduitFlowData(ConduitFlow live, ConduitFlow hist, WorldRect rect, int gridWidth)
		{
			if (live == null || hist == null)
				return;
			var outIdx = new List<int>();
			var outContents = new List<ConduitFlow.SerializedContents>();

			if (live.serializedIdx != null && live.versionedSerializedContents != null)
			{
				int n = Math.Min(live.serializedIdx.Length, live.versionedSerializedContents.Length);
				for (int i = 0; i < n; i++)
				{
					if (!rect.ContainsCell(live.serializedIdx[i], gridWidth))
					{
						outIdx.Add(live.serializedIdx[i]);
						outContents.Add(live.versionedSerializedContents[i]);
					}
				}
			}
			if (hist.serializedIdx != null && hist.versionedSerializedContents != null)
			{
				int n = Math.Min(hist.serializedIdx.Length, hist.versionedSerializedContents.Length);
				for (int i = 0; i < n; i++)
				{
					if (rect.ContainsCell(hist.serializedIdx[i], gridWidth))
					{
						outIdx.Add(hist.serializedIdx[i]);
						outContents.Add(hist.versionedSerializedContents[i]);
					}
				}
			}

			if (outIdx.Count == 0)
			{
				live.serializedIdx = null;
				live.versionedSerializedContents = null;
			}
			else
			{
				live.serializedIdx = outIdx.ToArray();
				live.versionedSerializedContents = outContents.ToArray();
			}
		}

		private static void SpliceFallingWaterData(FallingWater live, FallingWater hist, WorldRect rect)
		{
			if (ReferenceEquals(live, null) || ReferenceEquals(hist, null))
				return;
			var outPhys = new List<FallingWater.ParticlePhysics>();
			var outProps = new List<FallingWater.SerializedParticleProperties>();

			int ln = Math.Min(live.physics?.Count ?? 0, live.serializedParticleProperties?.Count ?? 0);
			for (int i = 0; i < ln; i++)
			{
				var pos = live.physics[i].position;
				if (!rect.ContainsPosition(pos.x, pos.y))
				{
					outPhys.Add(live.physics[i]);
					outProps.Add(live.serializedParticleProperties[i]);
				}
			}
			if (hist.physics != null && hist.serializedParticleProperties != null)
			{
				int hn = Math.Min(hist.physics.Count, hist.serializedParticleProperties.Count);
				for (int i = 0; i < hn; i++)
				{
					var pos = hist.physics[i].position;
					if (rect.ContainsPosition(pos.x, pos.y))
					{
						outPhys.Add(hist.physics[i]);
						outProps.Add(hist.serializedParticleProperties[i]);
					}
				}
			}
			live.physics = outPhys;
			live.serializedParticleProperties = outProps;
		}

		private static void SpliceUnstableGroundData(UnstableGroundManager live, UnstableGroundManager hist, WorldRect rect)
		{
			if (ReferenceEquals(live, null) || ReferenceEquals(hist, null))
				return;
			var merged = new List<UnstableGroundManager.SerializedInfo>();
			for (int i = 0; i < (live.serializedInfo?.Count ?? 0); i++)
			{
				var pos = live.serializedInfo[i].position;
				if (!rect.ContainsPosition(pos.x, pos.y))
					merged.Add(live.serializedInfo[i]);
			}
			if (hist.serializedInfo != null)
			{
				for (int i = 0; i < hist.serializedInfo.Count; i++)
				{
					var pos = hist.serializedInfo[i].position;
					if (rect.ContainsPosition(pos.x, pos.y))
						merged.Add(hist.serializedInfo[i]);
				}
			}
			live.serializedInfo = merged;
		}

		private static byte[] SpliceSaveGameComponentWithKlei(
			byte[] liveDir,
			byte[] histDir,
			string compName,
			byte[] liveBytes,
			byte[] histBytes,
			IReadOnlyList<WorldRect> worlds,
			int gridWidth,
			double timeDeltaT1MinusT0,
			double histGlobalTime)
		{
			try
			{
				if (compName == typeof(UniverseAuthorityStateV1).FullName && liveBytes != null && histBytes != null)
					return SpliceUniverseAuthorityStateBlob(liveDir, histDir, liveBytes, histBytes, worlds);
				if (compName == typeof(PodMailState).FullName && liveBytes != null)
					return SplicePodMailStateBlob(liveDir, histDir, liveBytes, histBytes, worlds);

				foreach (var rect in worlds)
				{
					if (compName == "SolidConduitSerializer")
						liveBytes = SingleWorldSaveSplicer.SpliceSolidConduitSerializerBlob(liveBytes, histBytes, rect, gridWidth);
					else if (compName == "EntombedItemManager" && liveBytes != null && histBytes != null)
						liveBytes = SpliceEntombedItems(liveDir, histDir, liveBytes, histBytes, rect, gridWidth);
					else if (compName == "WorldGenSpawner" && liveBytes != null && histBytes != null)
						liveBytes = SpliceWorldGenSpawner(liveDir, histDir, liveBytes, histBytes, rect);
					else if (compName == typeof(WorldTimelineState).FullName && liveBytes != null)
						liveBytes = SpliceWorldTimelineStateBlob(liveDir, histDir, liveBytes, histBytes, rect.WorldId, timeDeltaT1MinusT0, histGlobalTime);
					else if (compName == typeof(WorldImmigrationState).FullName && liveBytes != null && histBytes != null)
						liveBytes = SpliceWorldImmigrationStateBlob(liveDir, histDir, liveBytes, histBytes, rect.WorldId);
				}
				return liveBytes;
			}
			finally
			{
				LoadKSerializationDirectory(liveDir);
			}
		}

		private static byte[] SpliceUniverseAuthorityStateBlob(
			byte[] liveDir,
			byte[] histDir,
			byte[] liveBytes,
			byte[] histBytes,
			IReadOnlyList<WorldRect> worlds)
		{
			LoadKSerializationDirectory(liveDir);
			var live = DeserializeTypelessBlob<UniverseAuthorityStateV1>(liveBytes);
			LoadKSerializationDirectory(histDir);
			var hist = DeserializeTypelessBlob<UniverseAuthorityStateV1>(histBytes);
			LoadKSerializationDirectory(liveDir);
			if (ReferenceEquals(live, null) || ReferenceEquals(hist, null))
				return liveBytes;

			var targetIds = new List<int>(worlds.Count);
			for (int i = 0; i < worlds.Count; i++)
				targetIds.Add(worlds[i].WorldId);

			var liveAuth = new UniverseAuthorityModel();
			liveAuth.Restore(UniverseAuthorityStateV1.ReadAuthorityData(live));
			var histAuth = new UniverseAuthorityModel();
			histAuth.Restore(UniverseAuthorityStateV1.ReadAuthorityData(hist));
			var mergedAuth = UniverseAuthorityModel.SpliceForWorlds(liveAuth, histAuth, targetIds);

			var liveClocks = new FlightClockModel();
			liveClocks.Restore(UniverseAuthorityStateV1.ReadFlightClockData(live));
			var histClocks = new FlightClockModel();
			histClocks.Restore(UniverseAuthorityStateV1.ReadFlightClockData(hist));
			var mergedClocks = FlightClockModel.SpliceForWorlds(liveClocks, histClocks, targetIds);

			UniverseAuthorityStateV1.WriteAuthorityData(live, mergedAuth.Capture());
			UniverseAuthorityStateV1.WriteFlightClockData(live, mergedClocks.Capture());
			return SerializeTypelessBlob(live);
		}

		private static byte[] SplicePodMailStateBlob(
			byte[] liveDir,
			byte[] histDir,
			byte[] liveBytes,
			byte[] histBytes,
			IReadOnlyList<WorldRect> worlds)
		{
			LoadKSerializationDirectory(liveDir);
			var live = DeserializeTypelessBlob<PodMailState>(liveBytes);
			if (ReferenceEquals(live, null))
				return liveBytes;
			var targetIds = new List<int>(worlds.Count);
			for (int i = 0; i < worlds.Count; i++)
				targetIds.Add(worlds[i].WorldId);
			var liveData = ReadPodMailSaveData(liveDir, liveBytes);
			var histData = ReadPodMailSaveData(histDir, histBytes);
			LoadKSerializationDirectory(liveDir);

			var plan = PodMailRollbackRules.BuildPlan(liveData, histData, targetIds);
			var merged = plan.MergedData;
			live.dataVersion = merged.Version;
			live.nextId = merged.NextId;
			live.ids = merged.Ids;
			live.fromWorlds = merged.FromWorlds;
			live.toWorlds = merged.ToWorlds;
			live.dispatchedAt = merged.DispatchedAt;
			live.arriveAt = merged.ArriveAt;
			live.itemCounts = merged.ItemCounts;
			live.itemIds = merged.ItemIds;
			return SerializeTypelessBlob(live);
		}

		private static byte[] SpliceEntombedItems(byte[] liveDir, byte[] histDir, byte[] liveBytes, byte[] histBytes, WorldRect rect, int gridWidth)
		{
			LoadKSerializationDirectory(liveDir);
			var live = DeserializeTypelessBlob<EntombedItemManager>(liveBytes);
			LoadKSerializationDirectory(histDir);
			var hist = DeserializeTypelessBlob<EntombedItemManager>(histBytes);
			LoadKSerializationDirectory(liveDir);
			if (ReferenceEquals(live, null) || ReferenceEquals(hist, null))
				return liveBytes;

			var cells = new List<int>();
			var elems = new List<int>();
			var masses = new List<float>();
			var temps = new List<float>();
			var disIdx = new List<byte>();
			var disCnt = new List<int>();
			var disHash = new List<int>();

			void CopyFrom(EntombedItemManager src, bool wantInside)
			{
				int n = src.cells?.Count ?? 0;
				for (int i = 0; i < n; i++)
				{
					bool inside = rect.ContainsCell(src.cells[i], gridWidth);
					if (inside != wantInside)
						continue;
					cells.Add(src.cells[i]);
					elems.Add(src.elementIds[i]);
					masses.Add(src.masses[i]);
					temps.Add(src.temperatures[i]);
					disIdx.Add(src.diseaseIndices[i]);
					disCnt.Add(src.diseaseCounts[i]);
					if (src.diseaseHash != null && i < src.diseaseHash.Count)
						disHash.Add(src.diseaseHash[i]);
				}
			}

			CopyFrom(live, wantInside: false);
			CopyFrom(hist, wantInside: true);

			live.cells = cells;
			live.elementIds = elems;
			live.masses = masses;
			live.temperatures = temps;
			live.diseaseIndices = disIdx;
			live.diseaseCounts = disCnt;
			live.diseaseHash = disHash;
			return SerializeTypelessBlob(live);
		}

		private static byte[] SpliceWorldGenSpawner(byte[] liveDir, byte[] histDir, byte[] liveBytes, byte[] histBytes, WorldRect rect)
		{
			LoadKSerializationDirectory(liveDir);
			var live = DeserializeTypelessBlob<WorldGenSpawner>(liveBytes);
			LoadKSerializationDirectory(histDir);
			var hist = DeserializeTypelessBlob<WorldGenSpawner>(histBytes);
			LoadKSerializationDirectory(liveDir);
			if (ReferenceEquals(live, null) || ReferenceEquals(hist, null))
				return liveBytes;

			var merged = new List<TemplateClasses.Prefab>();
			if (live.spawnInfos != null)
			{
				for (int i = 0; i < live.spawnInfos.Length; i++)
				{
					var p = live.spawnInfos[i];
					if (p == null || !rect.ContainsTile(p.location_x, p.location_y))
						merged.Add(p);
				}
			}
			if (hist.spawnInfos != null)
			{
				for (int i = 0; i < hist.spawnInfos.Length; i++)
				{
					var p = hist.spawnInfos[i];
					if (p != null && rect.ContainsTile(p.location_x, p.location_y))
						merged.Add(p);
				}
			}
			live.spawnInfos = merged.ToArray();
			return SerializeTypelessBlob(live);
		}

		private static byte[] SpliceWorldTimelineStateBlob(
			byte[] liveDir, byte[] histDir, byte[] liveBytes, byte[] histBytes, int worldId, double pendingShiftSeconds, double histGlobalTime)
		{
			LoadKSerializationDirectory(liveDir);
			var live = DeserializeTypelessBlob<WorldTimelineState>(liveBytes);
			if (ReferenceEquals(live, null))
				return liveBytes;

			var liveModel = new WorldTimelineModel();
			liveModel.Restore(ReadTimelineData(live));
			double prevActive = liveModel.TryGetEntry(worldId, out var prevEntry) && prevEntry != null ? prevEntry.ActiveSeconds : -1.0;
			double liveNow = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			bool applied = false;

			if (histBytes != null)
			{
				LoadKSerializationDirectory(histDir);
				var hist = DeserializeTypelessBlob<WorldTimelineState>(histBytes);
				LoadKSerializationDirectory(liveDir);
				if (!ReferenceEquals(hist, null))
				{
					var histModel = new WorldTimelineModel();
					histModel.Restore(ReadTimelineData(hist));
					if (histModel.TryGetEntry(worldId, out var histEntry) && histEntry != null)
					{
						// Fold any un-flushed historical pause duration from T0 so no pre-T0 pause debt is lost!
						double histPauseDebt = 0.0;
						if (histEntry.IsPaused && histEntry.PausedSinceGlobalTime >= 0.0 && histGlobalTime > histEntry.PausedSinceGlobalTime)
							histPauseDebt = histGlobalTime - histEntry.PausedSinceGlobalTime;

						var target = liveModel.GetOrCreate(worldId, histEntry.ActiveSeconds);
						target.ActiveSeconds = histEntry.ActiveSeconds;
						target.TotalPausedSeconds = histEntry.TotalPausedSeconds + histPauseDebt;
						target.PauseReason = WorldPauseReason.Player;
						target.PausedSinceGlobalTime = liveNow;
						target.PendingTimeShiftSeconds = pendingShiftSeconds + histPauseDebt + histEntry.PendingTimeShiftSeconds;
						applied = true;
						DebugConsole.Log($"[WorldRollback] Timeline spliced for w{worldId}: active {prevActive:F1}s -> {target.ActiveSeconds:F1}s, paused=Player, pendingShift=+{target.PendingTimeShiftSeconds:F1}s (histDebt=+{histPauseDebt:F1}s).");
					}
				}
			}

			// Also handles worlds discovered after T0 (histBytes != null but missing worldId)!
			if (!applied)
			{
				var target = liveModel.GetOrCreate(worldId, histGlobalTime);
				target.ActiveSeconds = Math.Max(0.0, histGlobalTime);
				target.PauseReason = WorldPauseReason.Player;
				target.PausedSinceGlobalTime = liveNow;
				target.PendingTimeShiftSeconds = pendingShiftSeconds;
			}

			WriteTimelineData(live, liveModel.Capture());
			return SerializeTypelessBlob(live);
		}

		private static byte[] SpliceWorldImmigrationStateBlob(byte[] liveDir, byte[] histDir, byte[] liveBytes, byte[] histBytes, int worldId)
		{
			LoadKSerializationDirectory(liveDir);
			var live = DeserializeTypelessBlob<WorldImmigrationState>(liveBytes);
			LoadKSerializationDirectory(histDir);
			var hist = DeserializeTypelessBlob<WorldImmigrationState>(histBytes);
			LoadKSerializationDirectory(liveDir);
			if (ReferenceEquals(live, null) || ReferenceEquals(hist, null))
				return liveBytes;

			var liveIds = live.worldIds;
			var histIds = hist.worldIds;
			if (liveIds != null && histIds != null)
			{
				int hIdx = histIds.IndexOf(worldId);
				int lIdx = liveIds.IndexOf(worldId);
				if (hIdx >= 0 && lIdx >= 0 && hIdx < hist.timeRemaining.Count && lIdx < live.timeRemaining.Count)
				{
					live.timeRemaining[lIdx] = hist.timeRemaining[hIdx];
					if (hIdx < hist.spawnIdx.Count && lIdx < live.spawnIdx.Count)
						live.spawnIdx[lIdx] = hist.spawnIdx[hIdx];
				}
			}

			// Sync availableWorldIds so pending printable care-package / dupe availability matches T0!
			live.availableWorldIds ??= new List<int>();
			bool histAvail = hist.availableWorldIds != null && hist.availableWorldIds.Contains(worldId);
			bool liveAvail = live.availableWorldIds.Contains(worldId);
			if (histAvail && !liveAvail)
				live.availableWorldIds.Add(worldId);
			else if (!histAvail && liveAvail)
				live.availableWorldIds.Remove(worldId);

			return SerializeTypelessBlob(live);
		}

		private static WorldTimelineSaveData ReadTimelineData(WorldTimelineState comp) => new WorldTimelineSaveData
		{
			Version = comp.dataVersion,
			WorldIds = comp.worldIds,
			PauseReasons = comp.pauseReasons,
			ActiveSeconds = comp.activeSeconds,
			TotalPausedSeconds = comp.totalPausedSeconds,
			PausedSinceGlobalTimes = comp.pausedSinceGlobalTimes,
			PendingTimeShiftSeconds = comp.pendingTimeShiftSeconds,
			SecondaryWorldIds = comp.secondaryWorldIds,
			SecondaryOwnerKeys = comp.secondaryOwnerKeys,
		};

		private static void WriteTimelineData(WorldTimelineState comp, WorldTimelineSaveData data)
		{
			comp.dataVersion = data.Version;
			comp.worldIds = data.WorldIds;
			comp.pauseReasons = data.PauseReasons;
			comp.activeSeconds = data.ActiveSeconds;
			comp.totalPausedSeconds = data.TotalPausedSeconds;
			comp.pausedSinceGlobalTimes = data.PausedSinceGlobalTimes;
			comp.pendingTimeShiftSeconds = data.PendingTimeShiftSeconds;
			comp.secondaryWorldIds = data.SecondaryWorldIds;
			comp.secondaryOwnerKeys = data.SecondaryOwnerKeys;
		}

		private static T DeserializeTypelessBlob<T>(byte[] raw) where T : class
		{
			var instance = (T)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(T));
			var reader = new FastReader(raw);
			Deserializer.DeserializeTypeless(typeof(T), instance, reader);
			return instance;
		}

		private static byte[] SerializeTypelessBlob(object instance)
		{
			using var ms = new MemoryStream(512);
			using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
			Serializer.SerializeTypeless(instance, w);
			w.Flush();
			return ms.ToArray();
		}

		// ---- Live In-Place Home Planet Swap Payload Builder ------------------------------------------------

		private static SaveLoadRootRecord FindSaveGameRootRecord(KsavSection ksav)
		{
			if (ksav?.Groups == null)
				return null;
			for (int i = 0; i < ksav.Groups.Count; i++)
			{
				if (string.Equals(ksav.Groups[i].PrefabTag, "SaveGame", StringComparison.Ordinal) && ksav.Groups[i].Records.Count > 0)
					return ksav.Groups[i].Records[0];
			}
			return null;
		}

		private static LiveWorldSwapPayload BuildLiveWorldSwapPayloadFromDocs(
			SaveFileDocument liveDoc,
			SaveFileDocument histDoc,
			SingleWorldSpliceOptions options,
			WorldRect rect,
			int gridWidth,
			int gridHeight,
			double liveGlobalTime,
			double timeDeltaT1MinusT0,
			double histGlobalTime,
			string worldName,
			string cpLabel,
			string requesterName,
			out TargetWorldLiveSwapExtract extract)
		{
			var mergedTemplates = SingleWorldSaveSplicer.MergeDirectories(
				liveDoc.DirectoryTemplates,
				histDoc.DirectoryTemplates,
				strictSchemaCheck: true);

			SingleWorldSaveSplicer.ExtractSimSaveRect(
				histDoc.SimSave,
				rect,
				out byte[] simMainRect,
				out byte[] simDiseaseRect,
				out byte[] simBackwallRect);

			var liveNetIds = NetworkIdentityRegistry.SnapshotLiveNetIds();
			extract = SingleWorldSaveSplicer.ExtractTargetWorldForLiveSwap(liveDoc, histDoc, options, liveNetIds);

			var payload = new LiveWorldSwapPayload
			{
				SwapId = LiveWorldSwapService.AllocateSwapId(),
				WorldId = rect.WorldId,
				Rect = rect,
				GridWidth = gridWidth,
				GridHeight = gridHeight,
				GlobalTimeAtSwap = liveGlobalTime,
				TimeDeltaT1MinusT0 = timeDeltaT1MinusT0,
				TargetActiveSeconds = Math.Max(0.0, histGlobalTime),
				TargetTotalPausedSeconds = 0.0,
				OutputMaxInstanceId = extract.OutputMaxInstanceId,
				WorldName = worldName ?? string.Empty,
				CheckpointLabel = cpLabel ?? string.Empty,
				RequesterName = requesterName ?? string.Empty,
				SimMainRect = simMainRect,
				SimDiseaseRect = simDiseaseRect,
				SimBackwallRect = simBackwallRect,
				EntityGroups = extract.EntityGroups,
				SolidConduitEntriesForW = extract.SolidConduitEntriesForTarget,
			};

			IsSplicingSave = true;
			try
			{
				// 1. Extract Prefix grid rects (GridVisible, GridSpawnable, GridDamage) from historical save.
				LoadKSerializationDirectory(histDoc.DirectoryRawBytes);
				if (TryReadPrefixObjects(histDoc.PrefixSection, out var histRoot, out var histSettings) && histRoot?.streamed != null)
				{
					payload.GridVisibleRect = ExtractStreamedGridRect(histRoot.streamed, "GridVisible", 1, rect, gridWidth);
					payload.GridSpawnableRect = ExtractStreamedGridRect(histRoot.streamed, "GridSpawnable", 1, rect, gridWidth);
					payload.GridDamageRect = ExtractStreamedGridRect(histRoot.streamed, "GridDamage", 4, rect, gridWidth);
					if (histSettings != null && histSettings.nextUniqueID > payload.OutputMaxInstanceId)
						payload.OutputMaxInstanceId = histSettings.nextUniqueID;
				}

				// 2. Extract GameSaveData slices for W (gas/liquid conduits, fallingWater, bubbleManager, unstableGround, spaceScanner).
				if (histDoc.GameSaveDataSection != null && histDoc.GameSaveDataSection.Length > 0)
				{
					var histGsd = new Game.GameSaveData();
					Deserializer.Deserialize(histGsd, new FastReader(histDoc.GameSaveDataSection));
					ExtractConduitCellsForRect(histGsd.gasConduitFlow, rect, gridWidth, payload.GasConduitsForW);
					ExtractConduitCellsForRect(histGsd.liquidConduitFlow, rect, gridWidth, payload.LiquidConduitsForW);
					ExtractFallingWaterForRect(histGsd.fallingWater, rect, payload.FallingWaterForW);
					payload.BubbleManagerForW = ExtractBubbleManagerForWorld(histGsd.bubbleManager, rect.WorldId);
					ExtractUnstableGroundForRect(histGsd.unstableGround, rect, payload.UnstableGroundForW);
					payload.SpaceScannerForW = ExtractSpaceScannerForWorld(histGsd.spaceScannerNetworkManager, rect.WorldId);
				}

				// 3. Extract SaveGame singleton components for W (EntombedItemManager, WorldGenSpawner, ScheduleManager, WorldTimelineState, WorldImmigrationState).
				SaveLoadRootRecord histSaveGame = null;
				for (int g = 0; g < histDoc.Ksav.Groups.Count; g++)
				{
					if (histDoc.Ksav.Groups[g].PrefabTag == "SaveGame" && histDoc.Ksav.Groups[g].Records.Count > 0)
					{
						histSaveGame = histDoc.Ksav.Groups[g].Records[0];
						break;
					}
				}

				if (histSaveGame != null)
				{
					var eimBlob = histSaveGame.FindComponent("EntombedItemManager");
					if (eimBlob != null && eimBlob.RawBytes.Length > 0)
					{
						var histEim = DeserializeTypelessBlob<EntombedItemManager>(eimBlob.RawBytes);
						if (!ReferenceEquals(histEim, null) && histEim.cells != null)
						{
							int n = histEim.cells.Count;
							for (int i = 0; i < n; i++)
							{
								if (!rect.ContainsCell(histEim.cells[i], gridWidth))
									continue;
								int dHash = (histEim.diseaseHash != null && i < histEim.diseaseHash.Count) ? histEim.diseaseHash[i] : 0;
								int dCnt = (histEim.diseaseCounts != null && i < histEim.diseaseCounts.Count) ? histEim.diseaseCounts[i] : 0;
								payload.EntombedItemsForW.Add(new SwappedEntombedItem(
									histEim.cells[i],
									histEim.elementIds[i],
									histEim.masses[i],
									histEim.temperatures[i],
									dHash,
									dCnt));
							}
						}
					}

					var wgsBlob = histSaveGame.FindComponent("WorldGenSpawner");
					if (wgsBlob != null && wgsBlob.RawBytes.Length > 0)
					{
						var histWgs = DeserializeTypelessBlob<WorldGenSpawner>(wgsBlob.RawBytes);
						if (!ReferenceEquals(histWgs, null) && histWgs.spawnInfos != null)
						{
							var targetInfos = new List<TemplateClasses.Prefab>();
							for (int i = 0; i < histWgs.spawnInfos.Length; i++)
							{
								var p = histWgs.spawnInfos[i];
								if (p != null && rect.ContainsTile(p.location_x, p.location_y))
									targetInfos.Add(p);
							}
							if (targetInfos.Count > 0)
							{
								histWgs.spawnInfos = targetInfos.ToArray();
								payload.WorldGenSpawnersForW = SerializeTypelessBlob(histWgs);
							}
						}
					}

					var schedBlob = histSaveGame.FindComponent("ScheduleManager");
					if (schedBlob != null && schedBlob.RawBytes.Length > 0)
					{
						var histSched = DeserializeTypelessBlob<ScheduleManager>(schedBlob.RawBytes);
						if (!ReferenceEquals(histSched, null) && histSched.schedules != null)
						{
							for (int s = 0; s < histSched.schedules.Count; s++)
							{
								var sch = histSched.schedules[s];
								if (sch?.assigned == null)
									continue;
								for (int k = 0; k < sch.assigned.Count; k++)
								{
									var r = sch.assigned[k];
									if (r == null || r.id <= 0)
										continue;
									if (!extract.TargetHistoricalDupeOriginalIds.Contains(r.id))
										continue;
									int finalId = extract.RemappedInstanceIds.TryGetValue(r.id, out int mapped) ? mapped : r.id;
									payload.ScheduleBindingsForW.Add(new SwappedScheduleBinding(finalId, sch.name ?? string.Empty, s));
								}
							}
						}
					}

					var wtBlob = histSaveGame.FindComponent(typeof(WorldTimelineState).FullName);
					if (wtBlob != null && wtBlob.RawBytes.Length > 0)
					{
						var histWt = DeserializeTypelessBlob<WorldTimelineState>(wtBlob.RawBytes);
						if (!ReferenceEquals(histWt, null))
						{
							var histModel = new WorldTimelineModel();
							histModel.Restore(ReadTimelineData(histWt));
							if (histModel.TryGetEntry(rect.WorldId, out var he) && he != null)
							{
								double histPauseDebt = 0.0;
								if (he.IsPaused && he.PausedSinceGlobalTime >= 0.0 && histGlobalTime > he.PausedSinceGlobalTime)
									histPauseDebt = histGlobalTime - he.PausedSinceGlobalTime;
								payload.TargetActiveSeconds = he.ActiveSeconds;
								payload.TargetTotalPausedSeconds = he.TotalPausedSeconds + histPauseDebt;
								payload.TimeDeltaT1MinusT0 = timeDeltaT1MinusT0 + histPauseDebt + he.PendingTimeShiftSeconds;
							}
						}
					}

					var immBlob = histSaveGame.FindComponent(typeof(WorldImmigrationState).FullName);
					if (immBlob != null && immBlob.RawBytes.Length > 0)
					{
						var histImm = DeserializeTypelessBlob<WorldImmigrationState>(immBlob.RawBytes);
						if (!ReferenceEquals(histImm, null) && histImm.worldIds != null)
						{
							int hIdx = histImm.worldIds.IndexOf(rect.WorldId);
							if (hIdx >= 0 && histImm.timeRemaining != null && hIdx < histImm.timeRemaining.Count)
							{
								payload.HasImmigrationData = true;
								payload.ImmigrationTimeRemaining = histImm.timeRemaining[hIdx];
								payload.ImmigrationSpawnIdx = (histImm.spawnIdx != null && hIdx < histImm.spawnIdx.Count) ? histImm.spawnIdx[hIdx] : 0;
								payload.ImmigrationAvailable = histImm.availableWorldIds != null && histImm.availableWorldIds.Contains(rect.WorldId);
							}
						}
					}
				}

				// Capture any extra runtime KSerialization templates registered while serializing WorldGenSpawner/Bubble/SpaceScanner blobs.
				byte[] extraDir = CaptureCurrentKSerializationDirectory();
				if (extraDir != null && extraDir.Length >= 4)
				{
					using var ems = new MemoryStream(extraDir, writable: false);
					using var er = new BinaryReader(ems, Encoding.UTF8, leaveOpen: true);
					var extraTemplates = SingleWorldSaveSplicer.ReadKSerializationDirectory(er);
					mergedTemplates = SingleWorldSaveSplicer.MergeDirectories(mergedTemplates, extraTemplates, strictSchemaCheck: false);
				}
				payload.MergedKSerializationDirectory = SingleWorldSaveSplicer.WriteKSerializationDirectory(mergedTemplates);
			}
			finally
			{
				LoadKSerializationDirectory(liveDoc.DirectoryRawBytes);
				IsSplicingSave = false;
			}

			return payload;
		}

		private static byte[] ExtractStreamedGridRect(
			Dictionary<string, byte[]> streamed,
			string key,
			int strideBytes,
			WorldRect rect,
			int gridWidth)
		{
			if (streamed == null || !streamed.TryGetValue(key, out byte[] arr) || arr == null || arr.Length == 0)
				return Array.Empty<byte>();
			int totalCells = arr.Length / strideBytes;
			int gridHeight = gridWidth > 0 ? totalCells / gridWidth : 0;
			int w = Math.Max(0, rect.Width);
			int h = Math.Max(0, rect.Height);
			byte[] output = new byte[w * h * strideBytes];
			int minX = Math.Max(0, rect.OffsetX);
			int maxX = Math.Min(gridWidth, rect.MaxXExclusive);
			int minY = Math.Max(0, rect.OffsetY);
			int maxY = Math.Min(gridHeight, rect.MaxYExclusive);
			int rowBytes = Math.Max(0, maxX - minX) * strideBytes;
			if (rowBytes <= 0 || maxY <= minY)
				return output;

			for (int y = minY; y < maxY; y++)
			{
				int srcOff = (y * gridWidth + minX) * strideBytes;
				int dstOff = ((y - rect.OffsetY) * w + (minX - rect.OffsetX)) * strideBytes;
				if (srcOff >= 0 && srcOff + rowBytes <= arr.Length && dstOff >= 0 && dstOff + rowBytes <= output.Length)
					Buffer.BlockCopy(arr, srcOff, output, dstOff, rowBytes);
			}
			return output;
		}

		private static void ExtractConduitCellsForRect(ConduitFlow flow, WorldRect rect, int gridWidth, List<SwappedConduitCell> dest)
		{
			if (flow == null || flow.serializedIdx == null || flow.versionedSerializedContents == null)
				return;
			int n = Math.Min(flow.serializedIdx.Length, flow.versionedSerializedContents.Length);
			for (int i = 0; i < n; i++)
			{
				int cell = flow.serializedIdx[i];
				if (!rect.ContainsCell(cell, gridWidth))
					continue;
				var c = flow.versionedSerializedContents[i];
				if (c.mass <= 0f)
					continue;
				dest.Add(new SwappedConduitCell(cell, (int)c.element, c.mass, c.temperature, c.diseaseHash, c.diseaseCount));
			}
		}

		private static void ExtractFallingWaterForRect(FallingWater fw, WorldRect rect, List<SwappedFallingWaterParticle> dest)
		{
			if (ReferenceEquals(fw, null) || fw.physics == null || fw.serializedParticleProperties == null)
				return;
			int n = Math.Min(fw.physics.Count, fw.serializedParticleProperties.Count);
			for (int i = 0; i < n; i++)
			{
				var ph = fw.physics[i];
				if (!rect.ContainsPosition(ph.position.x, ph.position.y))
					continue;
				var pr = fw.serializedParticleProperties[i];
				dest.Add(new SwappedFallingWaterParticle(
					ph.position.x, ph.position.y, ph.velocity.x, ph.velocity.y, ph.worldIdx,
					(int)pr.elementID, pr.diseaseID.HashValue, pr.mass, pr.temperature, pr.diseaseCount));
			}
		}

		private static byte[] ExtractBubbleManagerForWorld(BubbleManager bm, int worldId)
		{
			if (ReferenceEquals(bm, null) || bm.bubbles == null || bm.bubbles.Count == 0)
				return Array.Empty<byte>();
			var filteredBubbles = new Dictionary<BubbleManager.WorldArchetype, BubbleManager.InstanceData>();
			var filteredArch = new Dictionary<BubbleManager.Archetype.Id, BubbleManager.Archetype>();
			foreach (var kv in bm.bubbles)
			{
				if (kv.Key.worldIdx != worldId)
					continue;
				filteredBubbles[kv.Key] = kv.Value;
				if (bm.archetypes != null && bm.archetypes.TryGetValue(kv.Key.archetype, out var arch))
					filteredArch[kv.Key.archetype] = arch;
			}
			if (filteredBubbles.Count == 0)
				return Array.Empty<byte>();
			bm.bubbles.Clear();
			foreach (var kv in filteredBubbles)
				bm.bubbles[kv.Key] = kv.Value;
			if (bm.archetypes != null)
			{
				bm.archetypes.Clear();
				foreach (var kv in filteredArch)
					bm.archetypes[kv.Key] = kv.Value;
			}
			return SerializeTypelessBlob(bm);
		}

		private static void ExtractUnstableGroundForRect(UnstableGroundManager ugm, WorldRect rect, List<SwappedUnstableGround> dest)
		{
			if (ReferenceEquals(ugm, null) || ugm.serializedInfo == null)
				return;
			for (int i = 0; i < ugm.serializedInfo.Count; i++)
			{
				var s = ugm.serializedInfo[i];
				if (!rect.ContainsPosition(s.position.x, s.position.y))
					continue;
				dest.Add(new SwappedUnstableGround(
					s.position.x, s.position.y, s.position.z,
					(int)s.element, s.mass, s.temperature, s.diseaseID, s.diseaseCount));
			}
		}

		private static byte[] ExtractSpaceScannerForWorld(SpaceScannerNetworkManager ssnm, int worldId)
		{
			if (ReferenceEquals(ssnm, null) || ssnm.worldIdToDataMap == null || !ssnm.worldIdToDataMap.TryGetValue(worldId, out var data))
				return Array.Empty<byte>();
			ssnm.worldIdToDataMap.Clear();
			ssnm.worldIdToDataMap[worldId] = data;
			return SerializeTypelessBlob(ssnm);
		}
	}

	/// <summary>
	/// Skips Klei scene-dependent [OnSerializing]/[OnSerialized]/[OnDeserialized] callbacks ONLY during the
	/// ~5ms off-scene single-world .sav splice on Host so detached deserialized save structs round-trip cleanly.
	/// All targets are non-generic concrete methods (100% Moono .NET 10 safe).
	/// </summary>
	internal static class SingleWorldSpliceCallbackGuards
	{
		private static bool SkipDuringSplice() => !SingleWorldRollbackService.IsSplicingSave;

		[HarmonyPatch(typeof(ConduitFlow), "OnSerializing")]
		internal static class ConduitFlow_OnSerializing_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(ConduitFlow), "OnSerialized")]
		internal static class ConduitFlow_OnSerialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(ConduitFlow), "OnDeserialized")]
		internal static class ConduitFlow_OnDeserialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(FallingWater), "OnSerializing")]
		internal static class FallingWater_OnSerializing_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(FallingWater), "OnSerialized")]
		internal static class FallingWater_OnSerialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(BubbleManager), "OnDeserialized")]
		internal static class BubbleManager_OnDeserialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(BubbleManager.InstanceData), "OnSerializing")]
		internal static class BubbleManager_InstanceData_OnSerializing_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(BubbleManager.InstanceData), "OnDeserialized")]
		internal static class BubbleManager_InstanceData_OnDeserialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(CustomGameSettings), "OnDeserialized")]
		internal static class CustomGameSettings_OnDeserialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(UnstableGroundManager), "OnSerializing")]
		internal static class UnstableGround_OnSerializing_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(UnstableGroundManager), "OnSerialized")]
		internal static class UnstableGround_OnSerialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(UnstableGroundManager), "OnDeserialized")]
		internal static class UnstableGround_OnDeserialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(EntombedItemManager), "OnSerializing")]
		internal static class EntombedItem_OnSerializing_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(EntombedItemManager), "OnSerialized")]
		internal static class EntombedItem_OnSerialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(EntombedItemManager), "OnDeserialized")]
		internal static class EntombedItem_OnDeserialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(WorldGenSpawner), "OnSerializing")]
		internal static class WorldGenSpawner_OnSerializing_Guard { private static bool Prefix() => SkipDuringSplice(); }
	}
}

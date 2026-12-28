#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Shared.SharedUniverse
{
    public enum RollbackTier
    {
        Tier1LiveSwap = 0,
        Tier1ColdSplice = 1,
        Tier2ClusterSplice = 2,
        Tier3FullUniverse = 3,
        Blocked = 4,
    }

    public sealed class OfflinePlayerFloor
    {
        public string PlayerKey { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public long OfflineFloorUtcTicks { get; set; }
        public string CheckpointFileName { get; set; } = string.Empty;
        public double OfflineAtGameTime { get; set; }
    }

    public sealed class OfflineLossSummary
    {
        public string PlayerKey { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public long OfflineFloorUtcTicks { get; set; }
        public string EarliestSafeCheckpoint { get; set; } = string.Empty;
        public double LostRealSeconds { get; set; }
    }

    public sealed class RollbackPlanRequest
    {
        public bool FullUniverseRequested { get; set; }
        public int TargetWorldId { get; set; } = -1;
        public string TargetWorldName { get; set; } = string.Empty;
        public string RequesterKey { get; set; } = string.Empty;
        public string? TargetWorldOwnerKey { get; set; }
        public bool IsHost { get; set; }

        // Target world & LiveSwap eligibility
        public bool IsClaimableHomeWorld { get; set; }
        public bool IsModuleInterior { get; set; }
        public bool LiveSwapEnabled { get; set; } = true;
        public bool HasActiveReloadOrSwap { get; set; }
        public bool HasWorldSwapLock { get; set; }

        // Closure, topology & cross-world interaction facts
        public bool HasOwnedRockets { get; set; }
        public bool HasAnyRocketOnTargetWorld { get; set; }
        /// <summary>True whenever any non-owned/foreign rocket is docked on target world (closes SameStack() cargo loophole).</summary>
        public bool HasForeignDockedRocket { get; set; }
        public bool HasCrossWorldCargoOrVisitorEvent { get; set; }
        public bool HasNowDockOutsideHome { get; set; }
        public bool HasLayoutOrTopologyChange { get; set; }
        public bool HasCrossEpochBoundary { get; set; }
        public bool HasCoverageGap { get; set; }
        public bool HasCrossWorldDupeConflict { get; set; }
        public bool HasInTransitPodMail { get; set; }
        /// <summary>
        /// Stage 2A P40&lt;-&gt;P41 cross-schema splice gate: true when live and historical SaveGame roots disagree on
        /// <c>UniverseAuthorityStateV1</c> presence or <c>SchemaVersion</c> (forbids Tier 1/2 local splice -> Tier 3).
        /// </summary>
        public bool HasAuthoritySchemaMismatch { get; set; }
        public string AuthoritySchemaMismatchReason { get; set; } = string.Empty;

        public List<string> StructuralBlockReasons { get; set; } = new List<string>();
        public List<int> AffectedWorldIds { get; set; } = new List<int>();
        public List<string> AffectedPlayerKeys { get; set; } = new List<string>();

        // Locked User Decision B4 (OfflineFloor) inputs
        public long TargetCheckpointUtcTicks { get; set; }
        public double TargetCheckpointGameTime { get; set; }
        public double LiveGameTime { get; set; }
        public List<OfflinePlayerFloor> CurrentlyOfflineFloors { get; set; } = new List<OfflinePlayerFloor>();
    }

    public sealed class RollbackPlanDecision
    {
        public RollbackTier Tier { get; set; }
        public bool Allowed => Tier != RollbackTier.Blocked;
        public bool RequiresHostEmergencyWarning { get; set; }
        public string Reason { get; set; } = string.Empty;
        public string HostEmergencyWarning { get; set; } = string.Empty;
        public long MaxOfflineFloorUtcTicks { get; set; }
        public string EarliestSafeCheckpoint { get; set; } = string.Empty;
        public List<int> AffectedWorldIds { get; set; } = new List<int>();
        public List<string> AffectedPlayerKeys { get; set; } = new List<string>();
        public List<OfflineLossSummary> OfflinePlayersImpacted { get; set; } = new List<OfflineLossSummary>();
    }

    /// <summary>
    /// Single authoritative rollback tier planner unifying LiveSwap (Tier 1), Cold Splice (Tier 1),
    /// Closed Cluster Splice (Tier 2), Full Universe Reload (Tier 3), and B4 OfflineFloor protection.
    /// </summary>
    public static class RollbackPlanner
    {
        public static List<OfflineLossSummary> EvaluateOfflineFloors(
            long targetCheckpointUtcTicks,
            IReadOnlyList<OfflinePlayerFloor>? offlineFloors,
            out long maxOfflineFloorUtcTicks,
            out string earliestSafeCheckpoint)
        {
            maxOfflineFloorUtcTicks = 0L;
            earliestSafeCheckpoint = string.Empty;
            var impacted = new List<OfflineLossSummary>();
            if (offlineFloors == null || offlineFloors.Count == 0)
                return impacted;

            for (int i = 0; i < offlineFloors.Count; i++)
            {
                var floor = offlineFloors[i];
                if (floor == null || floor.OfflineFloorUtcTicks <= 0)
                    continue;
                if (floor.OfflineFloorUtcTicks > maxOfflineFloorUtcTicks)
                {
                    maxOfflineFloorUtcTicks = floor.OfflineFloorUtcTicks;
                    earliestSafeCheckpoint = floor.CheckpointFileName ?? string.Empty;
                }
            }

            if (targetCheckpointUtcTicks <= 0 || maxOfflineFloorUtcTicks <= 0)
                return impacted;

            for (int i = 0; i < offlineFloors.Count; i++)
            {
                var floor = offlineFloors[i];
                if (floor == null || floor.OfflineFloorUtcTicks <= 0)
                    continue;
                if (targetCheckpointUtcTicks < floor.OfflineFloorUtcTicks)
                {
                    double lostSec = (floor.OfflineFloorUtcTicks - targetCheckpointUtcTicks) / (double)TimeSpan.TicksPerSecond;
                    impacted.Add(new OfflineLossSummary
                    {
                        PlayerKey = floor.PlayerKey ?? string.Empty,
                        DisplayName = string.IsNullOrEmpty(floor.DisplayName) ? (floor.PlayerKey ?? "离线玩家") : floor.DisplayName,
                        OfflineFloorUtcTicks = floor.OfflineFloorUtcTicks,
                        EarliestSafeCheckpoint = floor.CheckpointFileName ?? string.Empty,
                        LostRealSeconds = Math.Max(0.0, lostSec),
                    });
                }
            }
            return impacted;
        }

        public static RollbackPlanDecision Plan(RollbackPlanRequest request)
        {
            if (request == null)
                return new RollbackPlanDecision { Tier = RollbackTier.Blocked, Reason = "缺少回档请求参数。" };

            var decision = new RollbackPlanDecision();
            if (request.AffectedWorldIds != null)
                decision.AffectedWorldIds.AddRange(request.AffectedWorldIds);
            if (request.TargetWorldId >= 0 && !decision.AffectedWorldIds.Contains(request.TargetWorldId))
                decision.AffectedWorldIds.Insert(0, request.TargetWorldId);
            if (request.AffectedPlayerKeys != null)
                decision.AffectedPlayerKeys.AddRange(request.AffectedPlayerKeys);
            if (!string.IsNullOrEmpty(request.TargetWorldOwnerKey) && !decision.AffectedPlayerKeys.Contains(request.TargetWorldOwnerKey!))
                decision.AffectedPlayerKeys.Add(request.TargetWorldOwnerKey!);

            // Always evaluate B4 OfflineFloor so both Tier 3 requests and Tier 3 escalations report exact offline impact.
            var impacted = EvaluateOfflineFloors(
                request.TargetCheckpointUtcTicks,
                request.CurrentlyOfflineFloors,
                out long maxFloorTicks,
                out string earliestSafe);
            decision.MaxOfflineFloorUtcTicks = maxFloorTicks;
            decision.EarliestSafeCheckpoint = earliestSafe;
            decision.OfflinePlayersImpacted.AddRange(impacted);
            for (int i = 0; i < impacted.Count; i++)
            {
                if (!string.IsNullOrEmpty(impacted[i].PlayerKey) && !decision.AffectedPlayerKeys.Contains(impacted[i].PlayerKey))
                    decision.AffectedPlayerKeys.Add(impacted[i].PlayerKey);
            }

            if (request.HasActiveReloadOrSwap)
            {
                decision.Tier = RollbackTier.Blocked;
                decision.Reason = "当前正在执行读档、硬同步或热回档，请稍候。";
                return decision;
            }

            if (!request.FullUniverseRequested && request.HasWorldSwapLock)
            {
                decision.Tier = RollbackTier.Blocked;
                decision.Reason = "该星球的上一次回档尚未同步完成，请稍后再试。";
                return decision;
            }

            if (request.FullUniverseRequested)
                return EvaluateFullUniverseTier(request, decision);

            // Single-world permission gate.
            if (!WorldTimelineModel.CanRollbackWorld(request.RequesterKey, request.TargetWorldOwnerKey, request.IsHost))
            {
                decision.Tier = RollbackTier.Blocked;
                decision.Reason = "只能独立回档自己所属的星球（房主可回档任意星球）。";
                return decision;
            }

            // Collect ALL Tier 1/2 disqualifiers (fail closed -> escalate to Tier 3 Full Universe).
            var escalations = new List<string>();
            if (request.HasAuthoritySchemaMismatch)
                escalations.Add(string.IsNullOrEmpty(request.AuthoritySchemaMismatchReason)
                    ? "当前存档与历史检查点的宇宙权威架构版本不一致（P40/P41 跨版本），禁止局部拼接，请使用全宇宙回档。"
                    : request.AuthoritySchemaMismatchReason);
            if (request.HasInTransitPodMail)
                escalations.Add("存在与本星相关的打印舱邮寄包裹仍在传输中，请等待送达或改用全宇宙回档。");
            if (request.HasCrossWorldDupeConflict)
                escalations.Add("存在跨星迁移或检查点后新增且无法证明仅属于本星的复制人，无法安全局部拼接，请使用全宇宙回档。");
            if (request.HasLayoutOrTopologyChange)
                escalations.Add("目标星球或火箭内舱发生了建舱、拆舱、自毁或槽位变更（跨拓扑），请使用全宇宙回档。");
            if (request.HasNowDockOutsideHome)
                escalations.Add("关联火箭当前停靠在其他星球，无法在局部回档中安全抽离，请先返航或使用全宇宙回档。");
            if (request.HasForeignDockedRocket)
                escalations.Add("当前有其他星球/访客火箭停靠于本星（模块相同不代表货舱与燃料未交互），为防止刷物资或状态不一致，请先撤离访客火箭或使用全宇宙回档。");
            if (request.HasCrossWorldCargoOrVisitorEvent)
                escalations.Add("检查点之后本星发生了跨星访问或物资装卸交互，无法证明局部封闭，请使用全宇宙回档。");
            if (request.HasCrossEpochBoundary)
                escalations.Add("检查点跨越了本星的纪元屏障（内舱拓扑、自毁或认领变更），请改选屏障之后的检查点或使用全宇宙回档。");
            if (request.HasCoverageGap)
                escalations.Add("检查点之后存在屏障记录覆盖缺口（保存时世界正忙），保守起见请改选其后的检查点或使用全宇宙回档。");
            if (request.StructuralBlockReasons != null)
            {
                for (int i = 0; i < request.StructuralBlockReasons.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(request.StructuralBlockReasons[i]))
                        escalations.Add(request.StructuralBlockReasons[i]);
                }
            }

            if (escalations.Count > 0)
            {
                decision.Tier = RollbackTier.Tier3FullUniverse;
                decision.Reason = string.Join("\n", escalations);
                if (impacted.Count > 0)
                {
                    if (request.IsHost)
                    {
                        decision.RequiresHostEmergencyWarning = true;
                        decision.HostEmergencyWarning = FormatHostEmergencyWarning(impacted, earliestSafe);
                    }
                    else
                    {
                        decision.Reason += "\n" + FormatNonHostOfflineFloorBlock(impacted, earliestSafe);
                    }
                }
                return decision;
            }

            // Target cluster is provably closed in the same epoch! Select exact local tier.
            if (request.HasOwnedRockets)
            {
                decision.Tier = RollbackTier.Tier2ClusterSplice;
                decision.Reason = "目标星球及其封闭关联火箭满足同纪元闭包条件，可执行 Tier 2 局部拼接重载。";
                return decision;
            }

            bool canLiveSwap = LiveWorldSwapRules.CanUseLiveSwap(
                isHomeWorld: request.IsClaimableHomeWorld,
                isModuleInterior: request.IsModuleInterior,
                hasCrossWorldConflicts: false,
                hasRocketOnWorld: request.HasAnyRocketOnTargetWorld,
                liveSwapEnabled: request.LiveSwapEnabled,
                hasActiveReloadOrSwap: false,
                out string fallbackReason);

            if (canLiveSwap)
            {
                decision.Tier = RollbackTier.Tier1LiveSwap;
                decision.Reason = "目标母星零火箭且完全封闭，可执行 Tier 1 无感热回档。";
                return decision;
            }

            decision.Tier = RollbackTier.Tier1ColdSplice;
            decision.Reason = $"目标星球零火箭且完全封闭（不适用热回档：{fallbackReason}），可执行 Tier 1 独立拼接重载。";
            return decision;
        }

        private static RollbackPlanDecision EvaluateFullUniverseTier(RollbackPlanRequest request, RollbackPlanDecision decision)
        {
            if (decision.OfflinePlayersImpacted.Count == 0)
            {
                decision.Tier = RollbackTier.Tier3FullUniverse;
                decision.Reason = decision.MaxOfflineFloorUtcTicks > 0
                    ? "目标检查点不早于所有离线玩家的离线安全底线（OfflineFloor），离线玩家零进度损失，可执行全宇宙回档。"
                    : "当前无受影响的离线玩家，可执行 Tier 3 全宇宙回档。";
                return decision;
            }

            if (!request.IsHost)
            {
                decision.Tier = RollbackTier.Blocked;
                decision.Reason = FormatNonHostOfflineFloorBlock(decision.OfflinePlayersImpacted, decision.EarliestSafeCheckpoint);
                return decision;
            }

            decision.Tier = RollbackTier.Tier3FullUniverse;
            decision.RequiresHostEmergencyWarning = true;
            decision.HostEmergencyWarning = FormatHostEmergencyWarning(decision.OfflinePlayersImpacted, decision.EarliestSafeCheckpoint);
            decision.Reason = decision.HostEmergencyWarning;
            return decision;
        }

        public static string FormatDuration(double seconds)
        {
            if (seconds < 1.0)
                return "<1 秒";
            int total = (int)Math.Round(seconds);
            int hours = total / 3600;
            int mins = (total % 3600) / 60;
            int secs = total % 60;
            if (hours > 0)
                return string.Format(CultureInfo.InvariantCulture, "{0} 小时 {1} 分 {2} 秒", hours, mins, secs);
            if (mins > 0)
                return string.Format(CultureInfo.InvariantCulture, "{0} 分 {1} 秒", mins, secs);
            return string.Format(CultureInfo.InvariantCulture, "{0} 秒", secs);
        }

        private static string FormatNonHostOfflineFloorBlock(List<OfflineLossSummary> impacted, string earliestSafe)
        {
            var sb = new StringBuilder();
            sb.Append("无法执行全宇宙回档：该检查点早于已离线玩家的离线安全底线（OfflineFloor），会导致以下离线玩家进度回退：");
            for (int i = 0; i < impacted.Count; i++)
            {
                if (i > 0) sb.Append("、");
                sb.Append(impacted[i].DisplayName)
                  .Append("（约损失 ")
                  .Append(FormatDuration(impacted[i].LostRealSeconds))
                  .Append("）");
            }
            if (!string.IsNullOrEmpty(earliestSafe))
                sb.Append("。最早安全检查点：").Append(earliestSafe);
            sb.Append("。如需强制回档，请由房主执行紧急恢复。");
            return sb.ToString();
        }

        private static string FormatHostEmergencyWarning(List<OfflineLossSummary> impacted, string earliestSafe)
        {
            var sb = new StringBuilder();
            sb.Append("【房主紧急全宇宙回档警告】该检查点早于已离线玩家的离线安全底线（OfflineFloor），以下离线玩家将损失进度：");
            for (int i = 0; i < impacted.Count; i++)
            {
                if (i > 0) sb.Append("、");
                sb.Append(impacted[i].DisplayName)
                  .Append("（约损失 ")
                  .Append(FormatDuration(impacted[i].LostRealSeconds))
                  .Append("）");
            }
            if (!string.IsNullOrEmpty(earliestSafe))
                sb.Append("；最早零损失检查点为 ").Append(earliestSafe);
            sb.Append("。");
            return sb.ToString();
        }
    }
}

#nullable enable
using System;
using System.Collections.Generic;

namespace Shared.SharedUniverse
{
    public enum CoSignStatus : byte
    {
        Pending = 0,
        Approved = 1,
        Declined = 2,
        Expired = 3,
        Executed = 4,
        BlockedByOfflineFloor = 5,
        Cancelled = 6,
    }

    public sealed class CoSignPlayerImpact
    {
        public string PlayerKey { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public bool IsOnline { get; set; }
        public double LostActiveSeconds { get; set; }
        public List<int> WorldIds { get; set; } = new List<int>();
    }

    public sealed class RollbackCoSignSession
    {
        public string PreviewId { get; set; } = string.Empty;
        public string CheckpointFile { get; set; } = string.Empty;
        public string RequesterKey { get; set; } = string.Empty;
        public long CreatedUtcTicks { get; set; }
        public long ExpiresUtcTicks { get; set; }
        public List<string> RequiredApproverKeys { get; set; } = new List<string>();
        public HashSet<string> ApprovedKeys { get; } = new HashSet<string>(StringComparer.Ordinal);
        public HashSet<string> DeclinedKeys { get; } = new HashSet<string>(StringComparer.Ordinal);
        public RollbackPlanDecision OfflineFloorResult { get; set; } = new RollbackPlanDecision();
        public bool IsHostEmergencyOverride { get; set; }
        public CoSignStatus Status { get; set; } = CoSignStatus.Pending;
        public string StatusReason { get; set; } = string.Empty;
        public List<CoSignPlayerImpact> PlayerImpacts { get; set; } = new List<CoSignPlayerImpact>();
    }

    /// <summary>
    /// Pure Tier 3 Full-Universe Rollback preview and co-sign consensus state machine.
    /// Integrates Locked Decision B4 (<c>OfflineFloor</c>):
    /// - Offline players covered by <c>targetUtc &gt;= OfflineFloor</c> suffer zero loss and need NO co-sign.
    /// - Offline players with <c>targetUtc &lt; OfflineFloor</c> block non-host sessions immediately; Host may
    ///   invoke explicit emergency override with warning.
    /// - All online affected players (other than the requester) must approve before execution.
    /// </summary>
    public sealed class RollbackCoSignModel
    {
        public const double DefaultSessionTimeoutSeconds = 90.0;

        private readonly Dictionary<string, RollbackCoSignSession> _sessions = new Dictionary<string, RollbackCoSignSession>(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, RollbackCoSignSession> Sessions => _sessions;

        public void Clear() => _sessions.Clear();

        public RollbackCoSignSession CreateSession(
            string previewId,
            string checkpointFile,
            string requesterKey,
            bool isHost,
            bool isHostEmergencyOverride,
            long targetCheckpointUtcTicks,
            long nowUtcTicks,
            IReadOnlyList<OfflinePlayerFloor>? currentlyOfflineFloors,
            IReadOnlyList<CoSignPlayerImpact>? playerImpacts,
            double timeoutSeconds = DefaultSessionTimeoutSeconds)
        {
            string id = string.IsNullOrEmpty(previewId) ? Guid.NewGuid().ToString("N") : previewId;
            bool effectiveEmergency = isHost && isHostEmergencyOverride;

            var offlineDecision = RollbackPlanner.Plan(new RollbackPlanRequest
            {
                FullUniverseRequested = true,
                RequesterKey = requesterKey ?? string.Empty,
                IsHost = effectiveEmergency,
                TargetCheckpointUtcTicks = targetCheckpointUtcTicks,
                CurrentlyOfflineFloors = currentlyOfflineFloors != null
                    ? new List<OfflinePlayerFloor>(currentlyOfflineFloors)
                    : new List<OfflinePlayerFloor>(),
            });

            var session = new RollbackCoSignSession
            {
                PreviewId = id,
                CheckpointFile = checkpointFile ?? string.Empty,
                RequesterKey = requesterKey ?? string.Empty,
                CreatedUtcTicks = nowUtcTicks,
                ExpiresUtcTicks = nowUtcTicks + (long)(Math.Max(5.0, timeoutSeconds) * TimeSpan.TicksPerSecond),
                OfflineFloorResult = offlineDecision,
                IsHostEmergencyOverride = effectiveEmergency,
            };

            if (playerImpacts != null)
            {
                for (int i = 0; i < playerImpacts.Count; i++)
                    session.PlayerImpacts.Add(playerImpacts[i]);
            }

            // B4 gate: if any offline player's floor is violated and host did NOT invoke emergency override, block immediately!
            if (offlineDecision.OfflinePlayersImpacted.Count > 0 && !effectiveEmergency)
            {
                session.Status = CoSignStatus.BlockedByOfflineFloor;
                session.StatusReason = offlineDecision.Reason;
                _sessions[id] = session;
                return session;
            }

            if (!string.IsNullOrEmpty(requesterKey))
                session.ApprovedKeys.Add(requesterKey);

            // Collect ONLY online affected players (other than requester).
            // Offline players covered by OfflineFloor (>= maxFloor) have zero loss and require NO co-sign!
            if (playerImpacts != null)
            {
                for (int i = 0; i < playerImpacts.Count; i++)
                {
                    var p = playerImpacts[i];
                    if (p == null || string.IsNullOrEmpty(p.PlayerKey))
                        continue;
                    if (!p.IsOnline || p.LostActiveSeconds <= 0.0)
                        continue;
                    if (string.Equals(p.PlayerKey, requesterKey, StringComparison.Ordinal))
                        continue;
                    if (!session.RequiredApproverKeys.Contains(p.PlayerKey))
                        session.RequiredApproverKeys.Add(p.PlayerKey);
                }
            }

            if (effectiveEmergency && offlineDecision.OfflinePlayersImpacted.Count > 0)
            {
                session.Status = CoSignStatus.Approved;
                session.StatusReason = offlineDecision.HostEmergencyWarning;
            }
            else if (session.RequiredApproverKeys.Count == 0)
            {
                session.Status = CoSignStatus.Approved;
                session.StatusReason = "无其他在线玩家受损且满足离线安全底线，可直接执行全宇宙回档。";
            }
            else
            {
                session.Status = CoSignStatus.Pending;
                session.StatusReason = $"等待 {session.RequiredApproverKeys.Count} 名受影响的在线玩家联签确认。";
            }

            _sessions[id] = session;
            return session;
        }

        public bool SubmitVote(string previewId, string voterKey, bool approve, long nowUtcTicks, out RollbackCoSignSession? session, string? declineReason = null)
        {
            session = null;
            if (string.IsNullOrEmpty(previewId) || string.IsNullOrEmpty(voterKey) || !_sessions.TryGetValue(previewId, out session))
                return false;

            if (session.Status != CoSignStatus.Pending)
                return false;

            if (nowUtcTicks >= session.ExpiresUtcTicks)
            {
                session.Status = CoSignStatus.Expired;
                session.StatusReason = "联签会话已超时失效。";
                return false;
            }

            if (!session.RequiredApproverKeys.Contains(voterKey) && !string.Equals(voterKey, session.RequesterKey, StringComparison.Ordinal))
                return false;

            if (!approve)
            {
                session.DeclinedKeys.Add(voterKey);
                session.Status = CoSignStatus.Declined;
                session.StatusReason = string.IsNullOrEmpty(declineReason) ? $"玩家 {voterKey} 拒绝了本次全宇宙回档。" : declineReason!;
                return true;
            }

            session.ApprovedKeys.Add(voterKey);
            bool allApproved = true;
            for (int i = 0; i < session.RequiredApproverKeys.Count; i++)
            {
                if (!session.ApprovedKeys.Contains(session.RequiredApproverKeys[i]))
                {
                    allApproved = false;
                    break;
                }
            }
            if (allApproved)
            {
                session.Status = CoSignStatus.Approved;
                session.StatusReason = "全部受影响的在线玩家已联签同意。";
            }
            return true;
        }

        public bool CanExecute(string previewId, long nowUtcTicks, out string reason)
        {
            reason = string.Empty;
            if (!_sessions.TryGetValue(previewId, out var session))
            {
                reason = "未找到对应的回档预览会话。";
                return false;
            }
            if (session.Status == CoSignStatus.Pending && nowUtcTicks >= session.ExpiresUtcTicks)
            {
                session.Status = CoSignStatus.Expired;
                session.StatusReason = "联签会话已超时失效。";
            }
            if (session.Status == CoSignStatus.Approved)
                return true;
            reason = string.IsNullOrEmpty(session.StatusReason) ? $"当前联签状态不允许执行：{session.Status}" : session.StatusReason;
            return false;
        }

        public bool MarkExecuted(string previewId)
        {
            if (!_sessions.TryGetValue(previewId, out var session))
                return false;
            session.Status = CoSignStatus.Executed;
            return true;
        }

        public int ExpireSessions(long nowUtcTicks)
        {
            int expired = 0;
            foreach (var s in _sessions.Values)
            {
                if (s.Status == CoSignStatus.Pending && nowUtcTicks >= s.ExpiresUtcTicks)
                {
                    s.Status = CoSignStatus.Expired;
                    s.StatusReason = "联签会话已超时失效。";
                    expired++;
                }
            }
            return expired;
        }
    }
}

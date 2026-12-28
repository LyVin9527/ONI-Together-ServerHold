#nullable enable
using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.ServerMode;
using Shared.SharedUniverse;
using Shared.Time;

namespace ONI_Together.SharedUniverse
{
    /// <summary>What the planner knows about loading one checkpoint; see <see cref="RollbackCoSignService.ResolvePlan"/>.</summary>
    public sealed class CoSignPlanInput
    {
        /// <summary>Set when the checkpoint cannot be used at all; shown to the requester, nothing else is read then.</summary>
        public string? Error { get; set; }
        public int PlanRevision { get; set; }
        public string CheckpointLabel { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public List<string> AffectedWorldNames { get; set; } = new List<string>();
        /// <summary>Every known player whose worlds the rollback touches, online or not.</summary>
        public List<CoSignUxPlayerImpact> Impacts { get; set; } = new List<CoSignUxPlayerImpact>();
        public CoSignOfflineFloorDetail? OfflineFloor { get; set; }
    }

    /// <summary>
    /// Tier 3 rollback co-sign (Protocol 41): the host runs the session (<see cref="CoSignSessionTracker"/>) and tells everyone,
    /// a client keeps the current preview and sends its vote. Packets, planner and reload are wired through the hooks below.
    /// Main thread only.
    /// </summary>
    public static class RollbackCoSignService
    {
        private const double TickIntervalSeconds = 1.0;
        /// <summary>How long a client keeps a preview past its end when the host's last word did not arrive.</summary>
        private const double ClientPreviewGraceSeconds = 5.0;

        // ---- hooks -----------------------------------------------------------------------------

        /// <summary>HOST: sends the preview (with the votes so far) to every client.</summary>
        public static System.Action<CoSignPreviewSummary>? SendPreview;

        /// <summary>CLIENT: sends (preview id, plan revision, vote) to the host.</summary>
        public static System.Action<string, int, CoSignVoteDecision>? SendCoSign;

        /// <summary>HOST: sends a session step to every client.</summary>
        public static System.Action<CoSignStatusUpdate>? SendStatus;

        /// <summary>
        /// HOST: (checkpoint file name, requester key) to losses and offline floor. Without it <c>/rollback full</c> is refused:
        /// nobody could tell who has to sign.
        /// </summary>
        public static System.Func<string, string, CoSignPlanInput?>? ResolvePlan;

        /// <summary>
        /// HOST: (checkpoint file name, host override) starts the reload; null on success, else the error. Without it the
        /// checkpoint goes through Quick SL, which makes the Pre-SL backup.
        /// </summary>
        public static System.Func<string, bool, string?>? ExecuteFullReload;

        /// <summary>HOST: (preview id) asked right before the reload; false cancels it because the plan is out of date.</summary>
        public static System.Func<string, bool>? ValidatePlanStillCurrent;

        /// <summary>The local player's preview appeared, changed or went away (null).</summary>
        public static System.Action<CoSignPreviewSummary?>? OnClientPreviewChanged;

        public static System.Action<CoSignStatusUpdate>? OnClientStatusChanged;

        // ---- state -----------------------------------------------------------------------------

        private static readonly CoSignSessionTracker Tracker = new CoSignSessionTracker();
        private static double _nextTickAt;
        private static double _clientPreviewAt;

        /// <summary>The preview the local player sees; null when no rollback waits for signatures.</summary>
        public static CoSignPreviewSummary? ClientActivePreview { get; private set; }

        public static CoSignStatusUpdate? ClientLastStatus { get; private set; }

        /// <summary>Seconds left to vote by the local clock.</summary>
        public static double ClientRemainingSeconds => ClientActivePreview == null
            ? 0.0
            : System.Math.Max(0.0, ClientActivePreview.RemainingSeconds - (MonotonicClock.Seconds - _clientPreviewAt));

        /// <summary>HOST: a rollback waits for signatures or is about to run.</summary>
        public static bool HasActiveSession => Tracker.IsActive;

        /// <summary>The local player's own row of the current preview, if any.</summary>
        public static CoSignUxPlayerImpact? FindLocalImpact()
        {
            var preview = ClientActivePreview;
            string local = PerPlayerOwnership.LocalKey;
            if (preview == null || string.IsNullOrEmpty(local))
                return null;
            return preview.Impacts.Find(impact => string.Equals(impact.Key, local, System.StringComparison.Ordinal));
        }

        public static bool IsLocalRequester()
        {
            var preview = ClientActivePreview;
            string local = PerPlayerOwnership.LocalKey;
            return preview != null && !string.IsNullOrEmpty(local) && string.Equals(preview.RequesterKey, local, System.StringComparison.Ordinal);
        }

        // ---- host ------------------------------------------------------------------------------

        /// <summary>
        /// HOST: starts a full rollback. It runs at once when no other online player loses progress, otherwise everyone gets the
        /// preview. False with a reason in <paramref name="message"/> when it was refused or the reload could not start.
        /// </summary>
        /// <param name="requesterIsHost">The listen host, an OP or the server console.</param>
        public static bool HostTryStart(string checkpointFileName, string requesterKey, string requesterName, bool requesterIsHost, bool forceHostOverride, CoSignPlanInput plan, out string message)
        {
            if (!MultiplayerSession.IsHostInSession)
            {
                message = "只有联机中的主机可以执行全宇宙回档。";
                return false;
            }
            if (QuickCheckpointService.IsReloading)
            {
                message = "正在重载存档，请稍后再试。";
                return false;
            }
            if (plan == null || !string.IsNullOrEmpty(plan.Error))
            {
                message = plan?.Error ?? "无法评估这次回档的影响，请稍后再试。";
                return false;
            }

            double now = MonotonicClock.Seconds;
            bool started = Tracker.TryStartSession(
                System.Guid.NewGuid().ToString("N").Substring(0, 6), plan.PlanRevision,
                checkpointFileName, plan.CheckpointLabel,
                requesterKey, requesterName, requesterIsHost, forceHostOverride,
                plan.Impacts, plan.OfflineFloor,
                now, CoSignSessionTracker.DefaultTimeoutSeconds,
                out _, out var status, out bool instantExecute, out message);
            string actor = PlayerKey.Abbreviate(requesterKey);
            if (!started)
            {
                DebugConsole.Log($"[CoSign] Full rollback to '{checkpointFileName}' by {actor} refused ({status.Phase}).");
                return false;
            }

            Tracker.AttachContext(plan.Reason, plan.AffectedWorldNames);
            DebugConsole.Log($"[CoSign] Full rollback {Tracker.PreviewId} to '{checkpointFileName}' by {actor}: approvals needed={Tracker.RequiredCount} hostOverride={Tracker.HostEmergencyOverride}.");
            if (instantExecute)
            {
                DedicatedCommandHandler.BroadcastSystemNotice(message);
                return ExecuteApproved(out message);
            }

            var preview = Tracker.GetCurrentPreviewSnapshot(now);
            if (preview != null)
                DedicatedCommandHandler.BroadcastSystemNotice(RollbackCoSignRules.FormatImpactSummary(preview));
            PublishPreview();
            return true;
        }

        /// <summary>HOST: a client's vote packet arrived.</summary>
        public static void HostReceiveVote(ulong connectionId, string previewId, int planRevision, CoSignVoteDecision decision)
        {
            if (!MultiplayerSession.IsHostInSession)
                return;
            ResolveSender(connectionId, null, null, out string key, out string name);
            HostRecordVote(key, name, previewId, planRevision, decision, out string reply);
            WorldTimelineService.SendToast(connectionId, reply);
        }

        /// <summary>HOST: counts a vote; the last approval starts the reload.</summary>
        public static bool HostRecordVote(string voterKey, string voterName, string? previewId, int? planRevision, CoSignVoteDecision decision, out string reply)
        {
            if (!MultiplayerSession.IsHostInSession)
            {
                reply = "只有联机中的主机可以处理联签。";
                return false;
            }

            var phaseBefore = Tracker.Phase;
            int approvedBefore = Tracker.ApprovedCount;
            bool counted = Tracker.TryRecordVote(voterKey, voterName, previewId, planRevision, decision, MonotonicClock.Seconds,
                out var status, out bool readyToExecute, out reply);
            if (counted)
                DebugConsole.Log($"[CoSign] {status.PreviewId}: {PlayerKey.Abbreviate(voterKey)} voted {decision} ({Tracker.ApprovedCount}/{Tracker.RequiredCount}, {Tracker.Phase}).");

            if (readyToExecute)
            {
                if (!ExecuteApproved(out string failure))
                    reply = failure;
            }
            else if (Tracker.Phase != phaseBefore)
            {
                PublishStatus(status, chat: true); // declined, cancelled or expired
            }
            else if (Tracker.ApprovedCount != approvedBefore)
            {
                PublishPreview();
                PublishStatus(status, chat: true);
            }
            return counted;
        }

        /// <summary>HOST: a player left; a session they take part in ends, so that their new offline floor counts.</summary>
        public static void HostOnPlayerDisconnected(string playerKey, string displayName)
        {
            if (Tracker.OnPlayerDisconnected(playerKey, displayName, out var cancelled) && cancelled != null)
                PublishStatus(cancelled, chat: true);
        }

        /// <summary>HOST: rocket interiors, world ownership or outpost members changed while players were signing.</summary>
        public static void HostInvalidate(string reason)
        {
            if (Tracker.Invalidate(reason, out var cancelled) && cancelled != null)
                PublishStatus(cancelled, chat: true);
        }

        private static bool ExecuteApproved(out string message)
        {
            string file = Tracker.CheckpointFileName;
            bool hostOverride = Tracker.HostEmergencyOverride;
            if (!IsPlanStillCurrent(Tracker.PreviewId))
            {
                message = "联签期间星球、火箭或成员有变化，回档预览已过期，请重新发起。";
                HostInvalidate(message);
                return false;
            }

            var step = Tracker.MarkExecuting();
            PublishStatus(step, chat: true);
            string? error;
            try
            {
                error = ExecuteFullReload != null ? ExecuteFullReload(file, hostOverride) : ReloadThroughQuickSl(file);
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogWarning($"[CoSign] Starting the full reload failed: {ex}");
                error = "启动重载时出错，详情见日志。";
            }

            if (error != null)
            {
                var failed = Tracker.MarkFailed(error);
                PublishStatus(failed, chat: true);
                message = RollbackCoSignRules.FormatSessionOutcome(failed);
                return false;
            }
            // The clients already got "executing" and are on their way into the reload, which may have reset the session here.
            Tracker.MarkCompleted(string.Empty);
            step.Phase = CoSignSessionPhase.Completed;
            message = RollbackCoSignRules.FormatSessionOutcome(step);
            DebugConsole.Log($"[CoSign] Full reload to '{file}' started (hostOverride={hostOverride}).");
            return true;
        }

        private static string? ReloadThroughQuickSl(string fileName)
        {
            string path = QuickCheckpointService.FindCheckpoint(fileName);
            if (string.IsNullOrEmpty(path))
                return "找不到检查点文件，可能已被自动清理。";
            return QuickCheckpointService.ReloadCheckpoint(path, out string error) ? null : $"无法开始重载（{error}）。";
        }

        private static bool IsPlanStillCurrent(string previewId)
        {
            if (ValidatePlanStillCurrent == null)
                return true;
            try
            {
                return ValidatePlanStillCurrent(previewId);
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogWarning($"[CoSign] Checking the rollback plan failed: {ex}");
                return false;
            }
        }

        private static void PublishPreview()
        {
            var preview = Tracker.GetCurrentPreviewSnapshot(MonotonicClock.Seconds);
            if (preview == null)
                return;
            Guard("sending the preview", () => SendPreview?.Invoke(preview));
            if (!DedicatedServerConfig.IsDedicatedProcess)
                ClientReceivePreview(preview);
        }

        private static void PublishStatus(CoSignStatusUpdate status, bool chat)
        {
            Guard("sending the status", () => SendStatus?.Invoke(status));
            if (chat)
                DedicatedCommandHandler.BroadcastSystemNotice(RollbackCoSignRules.FormatSessionOutcome(status));
            if (!DedicatedServerConfig.IsDedicatedProcess)
                ClientReceiveStatus(status);
        }

        // ---- chat commands ---------------------------------------------------------------------

        /// <summary>
        /// HOST: handles <c>/cosign ...</c> and <c>/rollback full ...</c>; false for everything else, including the other
        /// <c>/rollback</c> forms. <paramref name="reply"/> goes to the sender only.
        /// </summary>
        /// <param name="hasHostAuthority">The listen host, an OP or the server console: may use <c>--force</c>.</param>
        public static bool TryHandleChatCommand(ulong senderConnectionId, string? senderKey, string? senderName, string? message, bool hasHostAuthority, bool isConsole, out string reply)
        {
            reply = string.Empty;
            bool isCoSign = RollbackCoSignRules.LooksLikeCoSignCommand(message, isConsole);
            if (!isCoSign && !RollbackCoSignRules.LooksLikeRollbackFullCommand(message, isConsole))
                return false;

            string key = string.Empty;
            string name = "服务器控制台";
            if (!isConsole)
                ResolveSender(senderConnectionId, senderKey, senderName, out key, out name);
            reply = isCoSign
                ? HandleCoSign(RollbackCoSignRules.ParseCoSign(message, isConsole), key, name, hasHostAuthority, isConsole)
                : HandleRollbackFull(RollbackCoSignRules.ParseRollbackFull(message, isConsole), key, name, hasHostAuthority || isConsole);
            return true;
        }

        private static string HandleCoSign(ParsedCoSignCommand command, string key, string name, bool hasHostAuthority, bool isConsole)
        {
            switch (command.Kind)
            {
                case CoSignCommandKind.Status:
                    var preview = Tracker.GetCurrentPreviewSnapshot(MonotonicClock.Seconds);
                    return preview != null
                        ? RollbackCoSignRules.FormatImpactSummary(preview) + "\n" + RollbackCoSignRules.FormatCoSignProgress(preview)
                        : "当前没有进行中的全宇宙回档联签。\n" + RollbackCoSignRules.BuildCoSignHelpText(hasHostAuthority || isConsole);
                case CoSignCommandKind.Yes:
                case CoSignCommandKind.No:
                    if (isConsole)
                    {
                        if (command.Kind == CoSignCommandKind.Yes)
                            return "服务器控制台不参与联签。输入 cosign no 可以取消当前的回档。";
                        if (!Tracker.IsActive)
                            return "当前没有等待联签的全宇宙回档。";
                        HostInvalidate("服务器控制台取消了回档。");
                        return "已取消当前的全宇宙回档。";
                    }
                    var decision = command.Kind == CoSignCommandKind.Yes ? CoSignVoteDecision.Approve : CoSignVoteDecision.Decline;
                    HostRecordVote(key, name, command.PreviewId, null, decision, out string reply);
                    return reply;
                default:
                    return $"{command.ParseError}{command.UsageHint}";
            }
        }

        private static string HandleRollbackFull(ParsedRollbackFullCommand command, string key, string name, bool hasHostAuthority)
        {
            if (command.ParseError != null)
                return command.ParseError + command.UsageHint;

            string fileName = command.CheckpointQuery;
            if (command.IsLatest)
            {
                var checkpoints = QuickCheckpointService.ListCheckpoints();
                if (checkpoints == null || checkpoints.Count == 0)
                    return "当前没有可用的检查点。";
                fileName = checkpoints[0].FileName;
            }
            else if (string.IsNullOrEmpty(QuickCheckpointService.FindCheckpoint(fileName)))
            {
                return $"找不到检查点“{fileName}”。输入 /rollback full latest 可以使用最新的检查点。";
            }

            if (ResolvePlan == null)
            {
                DebugConsole.LogWarning("[CoSign] /rollback full refused: RollbackCoSignService.ResolvePlan is not wired.");
                return "暂时无法评估全宇宙回档对各玩家的影响，已拒绝执行。";
            }
            CoSignPlanInput? plan;
            try
            {
                plan = ResolvePlan(fileName, key);
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogWarning($"[CoSign] Planning the rollback to '{fileName}' failed: {ex}");
                return "评估回档影响时出错，已拒绝执行，详情见日志。";
            }
            HostTryStart(fileName, key, name, hasHostAuthority, command.Force, plan ?? new CoSignPlanInput { Error = "该检查点无法用于全宇宙回档。" }, out string message);
            return message;
        }

        /// <summary>Key and name of a chat or packet sender, from the registry; the listen host falls back to the local key.</summary>
        internal static void ResolveSender(ulong connectionId, string? senderKey, string? senderName, out string key, out string name)
        {
            key = senderKey ?? string.Empty;
            if (key.Length == 0 && PlayerIdentityService.TryGetPlayerKey(connectionId, out string known) && !string.IsNullOrEmpty(known))
                key = known;
            if (key.Length == 0 && connectionId == MultiplayerSession.HostUserID && !DedicatedServerConfig.IsDedicatedProcess)
                key = PerPlayerOwnership.LocalKey;
            name = senderName != null && senderName.Trim().Length > 0 ? senderName.Trim() : PerPlayerOwnership.NameOf(key);
        }

        // ---- client (and the listen host's own screen) --------------------------------------------

        /// <summary>The host's preview arrived. The dialog opens by itself only for those who asked or have to sign.</summary>
        public static void ClientReceivePreview(CoSignPreviewSummary preview)
        {
            if (preview == null)
                return;
            bool isNew = ClientActivePreview == null || ClientActivePreview.PreviewId != preview.PreviewId;
            _clientPreviewAt = MonotonicClock.Seconds;
            SetClientPreview(preview);
            if (DedicatedServerConfig.IsDedicatedProcess)
                return;
            var own = FindLocalImpact();
            if (isNew && (IsLocalRequester() || (own != null && own.RequiresVote)))
                RollbackCoSignDialog.ShowCoSignPreview();
            else
                RollbackCoSignDialog.Refresh();
        }

        /// <summary>The host's session step arrived; every end takes the preview away. The text itself comes through chat.</summary>
        public static void ClientReceiveStatus(CoSignStatusUpdate status)
        {
            if (status == null)
                return;
            ClientLastStatus = status;
            Guard("the status listener", () => OnClientStatusChanged?.Invoke(status));
            bool waiting = status.Phase == CoSignSessionPhase.AwaitingApprovals || status.Phase == CoSignSessionPhase.Approved;
            if (waiting || ClientActivePreview == null || ClientActivePreview.PreviewId != status.PreviewId)
                return;
            SetClientPreview(null);
            if (!DedicatedServerConfig.IsDedicatedProcess)
                RollbackCoSignDialog.Refresh();
        }

        /// <summary>The local player signs or declines the preview on screen. False when the vote could not be sent or counted.</summary>
        public static bool ClientSubmitVote(CoSignVoteDecision decision)
        {
            var preview = ClientActivePreview;
            if (preview == null || DedicatedServerConfig.IsDedicatedProcess)
                return false;

            if (MultiplayerSession.IsHost)
            {
                bool counted = HostRecordVote(PerPlayerOwnership.LocalKey, Utils.GetLocalPlayerName(), preview.PreviewId, preview.PlanRevision, decision, out string reply);
                WorldTimelineService.ShowLocalToast(reply);
                return counted;
            }

            string typed = decision == CoSignVoteDecision.Approve ? "/cosign yes" : "/cosign no";
            if (SendCoSign == null)
            {
                WorldTimelineService.ShowLocalToast($"按钮暂时不可用，请在聊天框输入 {typed}。");
                return false;
            }
            try
            {
                SendCoSign(preview.PreviewId, preview.PlanRevision, decision);
                return true;
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogWarning($"[CoSign] Sending the vote failed: {ex.Message}");
                WorldTimelineService.ShowLocalToast($"投票没有发出，请在聊天框输入 {typed}。");
                return false;
            }
        }

        private static void SetClientPreview(CoSignPreviewSummary? preview)
        {
            ClientActivePreview = preview;
            Guard("the preview listener", () => OnClientPreviewChanged?.Invoke(preview));
        }

        // ---- lifecycle -------------------------------------------------------------------------

        /// <summary>Host and client: call every frame; works once a second. Also drives <see cref="RollbackCoSignDialog"/>.</summary>
        public static void Tick()
        {
            double now = MonotonicClock.Seconds;
            if (now < _nextTickAt)
                return;
            _nextTickAt = now + TickIntervalSeconds;

            if (MultiplayerSession.IsHostInSession)
            {
                if (Tracker.Tick(now, out var expired) && expired != null)
                    PublishStatus(expired, chat: true);
            }
            else if (ClientActivePreview != null && now - _clientPreviewAt > ClientActivePreview.RemainingSeconds + ClientPreviewGraceSeconds)
            {
                SetClientPreview(null);
                RollbackCoSignDialog.Refresh();
            }
            RollbackCoSignDialog.Tick();
        }

        public static void OnSessionEnded()
        {
            Reset();
            RollbackCoSignDialog.OnSessionEnded();
        }

        /// <summary>Forgets the session and the local preview; the hooks stay wired.</summary>
        public static void Reset()
        {
            Tracker.Reset();
            ClientLastStatus = null;
            _nextTickAt = 0.0;
            if (ClientActivePreview != null)
                SetClientPreview(null);
        }

        private static void Guard(string what, System.Action run)
        {
            try
            {
                run();
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogWarning($"[CoSign] {what} failed: {ex.Message}");
            }
        }
    }
}

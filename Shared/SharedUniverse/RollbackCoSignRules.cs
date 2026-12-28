#nullable enable
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Shared.SharedUniverse
{
    /// <summary>What a rollback costs, as shown to players.</summary>
    public enum RollbackUiTier
    {
        Blocked = 0,
        /// <summary>One planet swapped in place; nobody reloads.</summary>
        Tier1Hot = 1,
        /// <summary>One planet spliced into the live save; everyone reloads once.</summary>
        Tier1Cold = 2,
        /// <summary>One owner's planets together with their rockets.</summary>
        Tier2RocketCluster = 3,
        /// <summary>Every planet; needs the consent of each online player who loses progress.</summary>
        Tier3FullUniverse = 4,
    }

    public enum CoSignCommandKind
    {
        /// <summary>Not a <c>/cosign</c> command at all.</summary>
        None = 0,
        Yes,
        No,
        Status,
        Invalid,
    }

    public enum CoSignVoteDecision
    {
        Approve = 0,
        Decline = 1,
    }

    /// <summary>How one player's row reads in the preview.</summary>
    public enum CoSignVoteState
    {
        Pending = 0,
        Approved,
        Declined,
        /// <summary>Online, loses nothing: no signature needed.</summary>
        NotRequired,
        /// <summary>Offline; the offline floor keeps the player's progress, so no signature is needed.</summary>
        OfflineProtected,
        /// <summary>Offline and rolled back all the same: the host overrode the offline floor.</summary>
        OfflineOverridden,
    }

    public enum CoSignSessionPhase
    {
        Idle = 0,
        AwaitingApprovals,
        Approved,
        Executing,
        Completed,
        Failed,
        Declined,
        Expired,
        Cancelled,
        /// <summary>Never became a session: the checkpoint is older than an offline player's floor.</summary>
        BlockedByOfflineFloor,
    }

    /// <summary>Result of <see cref="RollbackCoSignRules.ParseCoSign"/>.</summary>
    public sealed class ParsedCoSignCommand
    {
        public CoSignCommandKind Kind { get; set; } = CoSignCommandKind.None;
        public string RawInput { get; set; } = string.Empty;
        /// <summary>Null when the player did not name one (the current preview is meant).</summary>
        public string? PreviewId { get; set; }
        public string? ParseError { get; set; }
        public string UsageHint { get; set; } = string.Empty;
    }

    /// <summary>Result of <see cref="RollbackCoSignRules.ParseRollbackFull"/>.</summary>
    public sealed class ParsedRollbackFullCommand
    {
        /// <summary>False for every other <c>/rollback</c> form: the caller hands those to the single-world handler.</summary>
        public bool IsRollbackFull { get; set; }
        public string RawInput { get; set; } = string.Empty;
        /// <summary>A bare checkpoint file name, or <c>latest</c>.</summary>
        public string CheckpointQuery { get; set; } = string.Empty;
        public bool Force { get; set; }
        public string? ParseError { get; set; }
        public string UsageHint { get; set; } = string.Empty;
        public bool IsLatest => string.Equals(CheckpointQuery, RollbackCoSignRules.LatestKeyword, System.StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>One player's row: what the rollback takes from them and how they voted.</summary>
    public sealed class CoSignUxPlayerImpact
    {
        public string Key { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public bool IsOnline { get; set; }
        /// <summary>Simulated seconds of the player's own worlds that the rollback discards.</summary>
        public double LostActiveSeconds { get; set; }
        public List<string> AffectedWorldNames { get; set; } = new List<string>();
        /// <summary>Set by <see cref="CoSignSessionTracker"/>: another online player who loses progress.</summary>
        public bool RequiresVote { get; set; }
        public CoSignVoteState Vote { get; set; } = CoSignVoteState.NotRequired;

        public CoSignUxPlayerImpact Clone() => new CoSignUxPlayerImpact
        {
            Key = Key,
            DisplayName = DisplayName,
            IsOnline = IsOnline,
            LostActiveSeconds = LostActiveSeconds,
            AffectedWorldNames = new List<string>(AffectedWorldNames),
            RequiresVote = RequiresVote,
            Vote = Vote,
        };
    }

    /// <summary>
    /// B4: offline players do not vote; instead no checkpoint older than the one stamped when they left may be loaded.
    /// </summary>
    public sealed class CoSignOfflineFloorDetail
    {
        /// <summary>The target checkpoint is older than <c>max(OfflineFloor)</c> of the players who are offline now.</summary>
        public bool HasViolation { get; set; }
        /// <summary>Display names of the offline players the target checkpoint would roll back.</summary>
        public List<string> ProtectedPlayerNames { get; set; } = new List<string>();
        public string EarliestSafeCheckpointFileName { get; set; } = string.Empty;
        public string EarliestSafeCheckpointLabel { get; set; } = string.Empty;

        public CoSignOfflineFloorDetail Clone() => new CoSignOfflineFloorDetail
        {
            HasViolation = HasViolation,
            ProtectedPlayerNames = new List<string>(ProtectedPlayerNames),
            EarliestSafeCheckpointFileName = EarliestSafeCheckpointFileName,
            EarliestSafeCheckpointLabel = EarliestSafeCheckpointLabel,
        };
    }

    /// <summary>Everything a player sees before signing a rollback.</summary>
    public sealed class CoSignPreviewSummary
    {
        public string PreviewId { get; set; } = string.Empty;
        /// <summary>Bumped by the planner when the plan behind the same id changed; votes for an older one are refused.</summary>
        public int PlanRevision { get; set; }
        public RollbackUiTier Tier { get; set; } = RollbackUiTier.Tier3FullUniverse;
        public CoSignSessionPhase Phase { get; set; } = CoSignSessionPhase.Idle;
        public string CheckpointFileName { get; set; } = string.Empty;
        public string CheckpointLabel { get; set; } = string.Empty;
        public string RequesterKey { get; set; } = string.Empty;
        public string RequesterName { get; set; } = string.Empty;
        public bool RequesterIsHost { get; set; }
        public string Reason { get; set; } = string.Empty;
        public List<string> AffectedWorldNames { get; set; } = new List<string>();
        public List<CoSignUxPlayerImpact> Impacts { get; set; } = new List<CoSignUxPlayerImpact>();
        public CoSignOfflineFloorDetail? OfflineFloor { get; set; }
        /// <summary>The host forced a rollback below the offline floor.</summary>
        public bool HostEmergencyOverride { get; set; }
        public double RemainingSeconds { get; set; }

        /// <summary>The checkpoint's label, or its file name when it has none.</summary>
        public string DisplayCheckpoint => string.IsNullOrWhiteSpace(CheckpointLabel) ? CheckpointFileName : CheckpointLabel;

        public CoSignPreviewSummary Clone()
        {
            var copy = (CoSignPreviewSummary)MemberwiseClone();
            copy.AffectedWorldNames = new List<string>(AffectedWorldNames);
            copy.Impacts = new List<CoSignUxPlayerImpact>(Impacts.Count);
            foreach (var impact in Impacts)
                copy.Impacts.Add(impact.Clone());
            copy.OfflineFloor = OfflineFloor?.Clone();
            return copy;
        }
    }

    /// <summary>One step of a co-sign session, for chat, packets and the dialog.</summary>
    public sealed class CoSignStatusUpdate
    {
        public string PreviewId { get; set; } = string.Empty;
        public int PlanRevision { get; set; }
        public CoSignSessionPhase Phase { get; set; } = CoSignSessionPhase.Idle;
        public string CheckpointLabel { get; set; } = string.Empty;
        /// <summary>Who caused this step (voter, canceller, leaver); empty when nobody did.</summary>
        public string ActorName { get; set; } = string.Empty;
        /// <summary>Reason or detail; <see cref="RollbackCoSignRules.FormatSessionOutcome"/> adds the phase around it.</summary>
        public string Message { get; set; } = string.Empty;
        public int ApprovedCount { get; set; }
        public int RequiredCount { get; set; }
        public List<string> PendingNames { get; set; } = new List<string>();
        public double RemainingSeconds { get; set; }
    }

    /// <summary>Splits a chat command into words; quotes (ASCII or Chinese) keep spaces together.</summary>
    internal static class CoSignCommandTokens
    {
        /// <summary>
        /// False when the text is no command: empty, a lone slash, or without the slash that chat needs
        /// (the server console may leave it out).
        /// </summary>
        public static bool TrySplit(string? input, bool allowMissingLeadingSlash, out List<string> tokens)
        {
            tokens = new List<string>();
            if (string.IsNullOrWhiteSpace(input))
                return false;

            string text = input!.Trim();
            if (text[0] == '/')
            {
                text = text.Substring(1);
                if (text.Length == 0 || char.IsWhiteSpace(text[0]))
                    return false;
            }
            else if (!allowMissingLeadingSlash)
            {
                return false;
            }

            var word = new StringBuilder();
            bool inQuotes = false;
            bool started = false;
            foreach (char ch in text)
            {
                if (ch == '"' || ch == '\u201C' || ch == '\u201D')
                {
                    inQuotes = !inQuotes;
                    started = true; // "" is an (empty) word of its own
                }
                else if (!inQuotes && char.IsWhiteSpace(ch))
                {
                    if (started)
                        tokens.Add(word.ToString());
                    word.Clear();
                    started = false;
                }
                else
                {
                    word.Append(ch);
                    started = true;
                }
            }
            if (started)
                tokens.Add(word.ToString());
            return tokens.Count > 0;
        }

        public static bool IsWord(string token, string word) =>
            string.Equals(token.Trim(), word, System.StringComparison.OrdinalIgnoreCase);

        /// <summary>A user-typed word, short enough to quote back in an error.</summary>
        public static string Clip(string token)
        {
            string text = token.Trim();
            return text.Length <= 32 ? text : text.Substring(0, char.IsHighSurrogate(text[31]) ? 31 : 32) + "…";
        }
    }

    /// <summary>
    /// Pure rules of the Tier 3 rollback co-sign (Protocol 41): the <c>/cosign</c> and <c>/rollback full</c> parsers and
    /// every Chinese text about them. The session itself is <see cref="CoSignSessionTracker"/>.
    /// </summary>
    public static class RollbackCoSignRules
    {
        public const string LatestKeyword = "latest";
        public const string CoSignUsage = "用法: /cosign <yes|no|status>";
        public const string RollbackFullUsage = "用法: /rollback full <检查点文件名|latest> [--force]";
        private const double SecondsPerCycle = 600.0;

        // ---- commands --------------------------------------------------------------------------

        public static bool LooksLikeCoSignCommand(string? input, bool allowMissingLeadingSlash = false) =>
            CoSignCommandTokens.TrySplit(input, allowMissingLeadingSlash, out var tokens)
            && CoSignCommandTokens.IsWord(tokens[0], "cosign");

        /// <summary><c>/cosign yes|no [previewId]</c> and <c>/cosign status</c>.</summary>
        public static ParsedCoSignCommand ParseCoSign(string? input, bool allowMissingLeadingSlash = false)
        {
            var parsed = new ParsedCoSignCommand { RawInput = input ?? string.Empty };
            if (!CoSignCommandTokens.TrySplit(input, allowMissingLeadingSlash, out var tokens)
                || !CoSignCommandTokens.IsWord(tokens[0], "cosign"))
                return parsed;

            parsed.UsageHint = CoSignUsage;
            if (tokens.Count < 2)
                return InvalidCoSign(parsed, "缺少联签选项。");

            switch (tokens[1].Trim().ToLowerInvariant())
            {
                case "yes":
                case "y":
                case "agree":
                case "approve":
                case "同意":
                    parsed.Kind = CoSignCommandKind.Yes;
                    break;
                case "no":
                case "n":
                case "decline":
                case "reject":
                case "cancel":
                case "拒绝":
                    parsed.Kind = CoSignCommandKind.No;
                    break;
                case "status":
                case "s":
                case "info":
                case "状态":
                    parsed.Kind = CoSignCommandKind.Status;
                    return parsed;
                default:
                    return InvalidCoSign(parsed, $"无法识别的联签选项“{CoSignCommandTokens.Clip(tokens[1])}”。");
            }

            if (tokens.Count > 3)
                return InvalidCoSign(parsed, "参数过多，联签选项后面最多跟一个联签编号。");
            if (tokens.Count == 3)
            {
                string id = tokens[2].Trim();
                if (!IsWellFormedPreviewId(id))
                    return InvalidCoSign(parsed, "联签编号无效。");
                parsed.PreviewId = id;
            }
            return parsed;
        }

        public static bool LooksLikeRollbackFullCommand(string? input, bool allowMissingLeadingSlash = false) =>
            CoSignCommandTokens.TrySplit(input, allowMissingLeadingSlash, out var tokens) && IsRollbackFull(tokens);

        /// <summary>
        /// <c>/rollback full &lt;checkpoint|latest&gt; [--force|-f]</c>, the flag on either side of the checkpoint. Any other
        /// <c>/rollback</c> comes back with <see cref="ParsedRollbackFullCommand.IsRollbackFull"/> false and no error.
        /// </summary>
        public static ParsedRollbackFullCommand ParseRollbackFull(string? input, bool allowMissingLeadingSlash = false)
        {
            var parsed = new ParsedRollbackFullCommand { RawInput = input ?? string.Empty };
            if (!CoSignCommandTokens.TrySplit(input, allowMissingLeadingSlash, out var tokens) || !IsRollbackFull(tokens))
                return parsed;

            parsed.IsRollbackFull = true;
            parsed.UsageHint = RollbackFullUsage;
            string? checkpoint = null;
            for (int i = 2; i < tokens.Count; i++)
            {
                string token = tokens[i].Trim();
                if (CoSignCommandTokens.IsWord(token, "--force") || CoSignCommandTokens.IsWord(token, "-f"))
                {
                    parsed.Force = true;
                }
                else if (token.StartsWith("-", System.StringComparison.Ordinal))
                {
                    parsed.ParseError = $"无法识别的参数“{CoSignCommandTokens.Clip(token)}”。";
                    return parsed;
                }
                else if (checkpoint != null)
                {
                    parsed.ParseError = "只能指定一个检查点。";
                    return parsed;
                }
                else
                {
                    checkpoint = token;
                }
            }

            if (string.IsNullOrEmpty(checkpoint))
                parsed.ParseError = "缺少检查点文件名。";
            else if (!IsBareFileName(checkpoint!))
                parsed.ParseError = "非法检查点文件名（仅允许文件名或 latest）。";
            else
                parsed.CheckpointQuery = checkpoint!;
            return parsed;
        }

        private static bool IsRollbackFull(List<string> tokens) =>
            tokens.Count >= 2
            && CoSignCommandTokens.IsWord(tokens[0], "rollback")
            && CoSignCommandTokens.IsWord(tokens[1], "full");

        private static bool IsBareFileName(string name)
        {
            foreach (char ch in name)
                if (ch == '/' || ch == '\\' || ch == ':' || char.IsControl(ch))
                    return false;
            return !name.Contains("..");
        }

        private static bool IsWellFormedPreviewId(string id)
        {
            if (id.Length == 0 || id.Length > 64)
                return false;
            foreach (char ch in id)
                if (ch <= ' ' || ch > '~')
                    return false;
            return true;
        }

        private static ParsedCoSignCommand InvalidCoSign(ParsedCoSignCommand parsed, string error)
        {
            parsed.Kind = CoSignCommandKind.Invalid;
            parsed.ParseError = error;
            return parsed;
        }

        // ---- texts -----------------------------------------------------------------------------

        public static string FormatTierBadge(RollbackUiTier tier)
        {
            switch (tier)
            {
                case RollbackUiTier.Tier1Hot: return "【Tier 1 · 无缝热回档】";
                case RollbackUiTier.Tier1Cold: return "【Tier 1 · 单星冷回档】";
                case RollbackUiTier.Tier2RocketCluster: return "【Tier 2 · 单主火箭簇回档】";
                case RollbackUiTier.Tier3FullUniverse: return "【Tier 3 · 全宇宙联签回档】";
                default: return "【已拦截 · 无法回档】";
            }
        }

        public static string FormatTierDescription(RollbackUiTier tier)
        {
            switch (tier)
            {
                case RollbackUiTier.Tier1Hot:
                    return "只替换目标星球，无需重载，其他星球照常运行。";
                case RollbackUiTier.Tier1Cold:
                    return "只回退目标星球，其他星球保留当前进度；全员需要重载一次。";
                case RollbackUiTier.Tier2RocketCluster:
                    return "目标星球和同一主人的关联火箭、内舱一起回退，其他玩家的星球保留当前进度；全员需要重载一次。";
                case RollbackUiTier.Tier3FullUniverse:
                    return "所有星球一起回到该检查点并全员重载，有进度损失的在线玩家都要同意。\n检查点之后新建、拆除或自毁过火箭内舱，或内舱位置被重新占用时，只能这样回档。";
                default:
                    return "当前条件下无法回到该检查点，请改选其他检查点。";
            }
        }

        public static string FormatVoteState(CoSignVoteState vote)
        {
            switch (vote)
            {
                case CoSignVoteState.Approved: return "已同意";
                case CoSignVoteState.Declined: return "已拒绝";
                case CoSignVoteState.NotRequired: return "无损失免签";
                case CoSignVoteState.OfflineProtected: return "离线保护";
                case CoSignVoteState.OfflineOverridden: return "离线，将被越权回档";
                default: return "待确认";
            }
        }

        /// <summary>How much simulated time a player loses; whole cycles from 600 s up.</summary>
        public static string FormatLostDuration(double lostActiveSeconds)
        {
            if (double.IsNaN(lostActiveSeconds) || double.IsInfinity(lostActiveSeconds) || lostActiveSeconds <= 0.0)
                return "无模拟进度损失";

            long total = System.Math.Max(1L, (long)System.Math.Floor(System.Math.Min(lostActiveSeconds, 1e12)));
            if (total < 60)
                return string.Format(CultureInfo.InvariantCulture, "{0} 秒", total);
            string clock = string.Format(CultureInfo.InvariantCulture, "{0} 分 {1:D2} 秒", total / 60, total % 60);
            const long cycle = (long)SecondsPerCycle;
            return total < cycle
                ? clock
                : string.Format(CultureInfo.InvariantCulture, "{0} 周期 {1:D2}% ({2})", total / cycle, total % cycle * 100 / cycle, clock);
        }

        /// <summary>Seconds left to vote, rounded up so that the last second still shows 1.</summary>
        public static string FormatCountdown(double remainingSeconds)
        {
            double left = double.IsNaN(remainingSeconds) ? 0.0 : System.Math.Min(System.Math.Max(0.0, remainingSeconds), 86400.0);
            return string.Format(CultureInfo.InvariantCulture, "{0} 秒", (long)System.Math.Ceiling(left));
        }

        /// <summary>One player's row, as in the chat summary and the dialog.</summary>
        public static string FormatImpactRow(CoSignUxPlayerImpact impact)
        {
            if (impact == null)
                return string.Empty;
            string worlds = impact.AffectedWorldNames.Count > 0 ? $"（{string.Join("、", impact.AffectedWorldNames)}）" : string.Empty;
            return $"{NameOf(impact)}{worlds}：{FormatLostDuration(impact.LostActiveSeconds)} · {FormatVoteState(impact.Vote)}";
        }

        /// <summary>The whole preview as chat text.</summary>
        public static string FormatImpactSummary(CoSignPreviewSummary preview)
        {
            if (preview == null)
                return string.Empty;

            var sb = new StringBuilder();
            sb.Append(FormatTierBadge(preview.Tier)).Append("目标检查点：").Append(CheckpointOr(preview.DisplayCheckpoint));
            sb.Append("\n发起人：").Append(FormatRequester(preview));
            if (!string.IsNullOrWhiteSpace(preview.Reason))
                sb.Append("\n原因：").Append(preview.Reason.Trim());
            if (preview.AffectedWorldNames.Count > 0)
                sb.Append("\n影响星球：").Append(string.Join("、", preview.AffectedWorldNames));

            sb.Append("\n玩家进度损失：");
            if (preview.Impacts.Count == 0)
                sb.Append("无");
            foreach (var impact in preview.Impacts)
                sb.Append("\n· ").Append(FormatImpactRow(impact));

            var floor = preview.OfflineFloor;
            if (floor != null && floor.HasViolation)
                sb.Append('\n').Append(preview.HostEmergencyOverride
                    ? FormatHostEmergencyWarning(floor, preview.DisplayCheckpoint)
                    : FormatOfflineFloorBlocked(floor));

            if (preview.Phase == CoSignSessionPhase.AwaitingApprovals)
            {
                sb.Append("\n剩余确认时间：").Append(FormatCountdown(preview.RemainingSeconds));
                sb.Append("。输入 /cosign yes 同意，/cosign no 拒绝。");
            }
            return sb.ToString();
        }

        public static string FormatRequester(CoSignPreviewSummary preview)
        {
            string name = string.IsNullOrWhiteSpace(preview.RequesterName) ? "服务器控制台" : preview.RequesterName;
            return preview.RequesterIsHost ? name + "（房主）" : name;
        }

        /// <summary>B4: why a player who is not the host cannot load this checkpoint, and what to do instead.</summary>
        public static string FormatOfflineFloorBlocked(CoSignOfflineFloorDetail floor)
        {
            if (floor == null)
                return string.Empty;
            return $"【离线保护】该检查点早于{ProtectedPlayers(floor)}离线时的存档。离线玩家无法联签，为保证他们零进度损失，已拦截这次全宇宙回档。\n"
                + (HasSafeCheckpoint(floor)
                    ? $"最早可用的安全检查点：{SafeCheckpoint(floor)}。请改选它或更新的检查点，"
                    : "目前没有可用的安全检查点。请等这些玩家上线后再发起，")
                + "也可以请房主使用 --force 紧急越权执行。";
        }

        /// <summary>B4: what the host's <c>--force</c> does to the players who are offline.</summary>
        public static string FormatHostEmergencyWarning(CoSignOfflineFloorDetail floor, string checkpointLabel)
        {
            if (floor == null)
                return string.Empty;
            return $"【房主紧急越权警告】回档到 {CheckpointOr(checkpointLabel)} 会把{ProtectedPlayers(floor)}的进度一起回退，"
                + "他们目前离线，没有机会确认。执行前会自动创建 Pre-SL 备份，可以用它恢复当前进度。"
                + (HasSafeCheckpoint(floor) ? $"\n不影响离线玩家的最早检查点：{SafeCheckpoint(floor)}。" : string.Empty);
        }

        public static string FormatInstantPassNotice(string requesterName, string checkpointLabel)
        {
            string name = string.IsNullOrWhiteSpace(requesterName) ? "服务器控制台" : requesterName;
            return $"【免联签】{name} 发起全宇宙回档到 {CheckpointOr(checkpointLabel)}。其他在线玩家都没有进度损失，立即执行。";
        }

        /// <summary>"Signed 1/2, waiting for ..." for the current session.</summary>
        public static string FormatCoSignProgress(CoSignPreviewSummary preview)
        {
            if (preview == null)
                return string.Empty;
            int approved = 0;
            int needed = 0;
            var pending = new List<string>();
            foreach (var impact in preview.Impacts)
            {
                if (!impact.RequiresVote)
                    continue;
                needed++;
                if (impact.Vote == CoSignVoteState.Approved)
                    approved++;
                else if (impact.Vote == CoSignVoteState.Pending)
                    pending.Add(NameOf(impact));
            }
            return ProgressText(preview.DisplayCheckpoint, approved, needed, pending, preview.RemainingSeconds);
        }

        /// <summary>One line for chat about where the session stands or how it ended.</summary>
        public static string FormatSessionOutcome(CoSignStatusUpdate status)
        {
            if (status == null)
                return string.Empty;
            string label = CheckpointOr(status.CheckpointLabel);
            string detail = status.Message.Trim();
            switch (status.Phase)
            {
                case CoSignSessionPhase.AwaitingApprovals:
                    return ProgressText(status.CheckpointLabel, status.ApprovedCount, status.RequiredCount, status.PendingNames, status.RemainingSeconds);
                case CoSignSessionPhase.Approved:
                    return $"【联签通过】即将回档全宇宙到 {label}。";
                case CoSignSessionPhase.Executing:
                    return $"【正在回档】正在创建 Pre-SL 备份并回档全宇宙到 {label}，全员会自动重载，请稍候。";
                case CoSignSessionPhase.Completed:
                    return $"【回档已开始】全宇宙正在重载到 {label}。{detail}";
                case CoSignSessionPhase.Failed:
                    return $"【回档失败】未能回档到 {label}，当前进度没有改变。{detail}";
                case CoSignSessionPhase.Declined:
                    return $"【回档已取消】{(status.ActorName.Length > 0 ? status.ActorName : "有玩家")} 拒绝了回档到 {label}。{detail}";
                case CoSignSessionPhase.Expired:
                    return $"【回档已失效】确认时间已到，回档到 {label} 还缺{(status.PendingNames.Count > 0 ? " " + string.Join("、", status.PendingNames) + " 的" : "")}同意。{detail}";
                case CoSignSessionPhase.Cancelled:
                    return $"【回档已取消】回档到 {label} 的联签已取消。{detail}";
                case CoSignSessionPhase.BlockedByOfflineFloor:
                    return detail;
                default:
                    return "当前没有进行中的全宇宙回档联签。";
            }
        }

        public static string BuildCoSignHelpText(bool includeAdmin)
        {
            string text = "/cosign yes 同意当前的全宇宙回档，/cosign no 拒绝（发起人用它取消），/cosign status 查看进度。\n"
                + "/rollback full <检查点文件名|latest> 发起全宇宙回档，有进度损失的在线玩家需在 60 秒内全部同意。";
            return includeAdmin
                ? text + "\n房主可以加 --force 越过离线保护，离线玩家的进度会一起回退；执行前自动创建 Pre-SL 备份。"
                : text;
        }

        private static string ProgressText(string label, int approved, int needed, List<string> pending, double remainingSeconds)
        {
            string progress = string.Format(CultureInfo.InvariantCulture, "{0}/{1}", approved, needed);
            string waiting = pending.Count > 0 ? $"，待确认：{string.Join("、", pending)}" : string.Empty;
            return $"【等待联签】回档全宇宙到 {CheckpointOr(label)}，已同意 {progress}{waiting}。剩余 {FormatCountdown(remainingSeconds)}。";
        }

        internal static string NameOf(CoSignUxPlayerImpact impact) =>
            string.IsNullOrWhiteSpace(impact.DisplayName) ? PlayerKey.Abbreviate(impact.Key) : impact.DisplayName;

        private static string CheckpointOr(string label) => string.IsNullOrWhiteSpace(label) ? "所选检查点" : $"「{label.Trim()}」";

        private static string ProtectedPlayers(CoSignOfflineFloorDetail floor) =>
            floor.ProtectedPlayerNames.Count == 0 ? "离线玩家" : $"「{string.Join("」「", floor.ProtectedPlayerNames)}」";

        private static bool HasSafeCheckpoint(CoSignOfflineFloorDetail floor) =>
            !string.IsNullOrWhiteSpace(floor.EarliestSafeCheckpointLabel) || !string.IsNullOrWhiteSpace(floor.EarliestSafeCheckpointFileName);

        private static string SafeCheckpoint(CoSignOfflineFloorDetail floor)
        {
            string label = floor.EarliestSafeCheckpointLabel.Trim();
            string file = floor.EarliestSafeCheckpointFileName.Trim();
            if (label.Length == 0)
                return file;
            return file.Length == 0 || file == label ? label : $"{label}（{file}）";
        }
    }

    /// <summary>
    /// The host's one co-sign session (pure state machine; the caller passes the monotonic clock). Every other online player
    /// who loses progress has to approve; offline players never vote, their floor decides instead (B4).
    /// </summary>
    public sealed class CoSignSessionTracker
    {
        public const double DefaultTimeoutSeconds = 60.0;

        private readonly HashSet<string> _required = new HashSet<string>(System.StringComparer.Ordinal);
        private readonly HashSet<string> _approved = new HashSet<string>(System.StringComparer.Ordinal);
        private CoSignPreviewSummary? _preview;

        public CoSignSessionPhase Phase { get; private set; } = CoSignSessionPhase.Idle;
        public double ExpiresAtMonotonic { get; private set; }
        public int ApprovedCount => _approved.Count;
        public int RequiredCount => _required.Count;
        public string PreviewId => _preview?.PreviewId ?? string.Empty;
        public string CheckpointFileName => _preview?.CheckpointFileName ?? string.Empty;
        public string RequesterKey => _preview?.RequesterKey ?? string.Empty;
        public bool HostEmergencyOverride => _preview != null && _preview.HostEmergencyOverride;

        /// <summary>A session is waiting for votes or about to run; no second one may start.</summary>
        public bool IsActive => Phase == CoSignSessionPhase.AwaitingApprovals
            || Phase == CoSignSessionPhase.Approved
            || Phase == CoSignSessionPhase.Executing;

        /// <summary>
        /// Starts a Tier 3 co-sign. False when it was refused: <paramref name="message"/> says why, and for the offline floor
        /// <paramref name="preview"/> carries the details. With <paramref name="instantExecute"/> nobody has to sign.
        /// </summary>
        public bool TryStartSession(
            string previewId,
            int planRevision,
            string checkpointFileName,
            string checkpointLabel,
            string requesterKey,
            string requesterName,
            bool requesterIsHost,
            bool forceHostOverride,
            IReadOnlyList<CoSignUxPlayerImpact> impacts,
            CoSignOfflineFloorDetail? offlineFloor,
            double nowMonotonicSeconds,
            double timeoutSeconds,
            out CoSignPreviewSummary? preview,
            out CoSignStatusUpdate status,
            out bool instantExecute,
            out string message)
        {
            preview = null;
            instantExecute = false;
            if (IsActive && !IsLapsed(nowMonotonicSeconds))
            {
                message = "已有一个全宇宙回档在进行，请等它结束，或输入 /cosign status 查看进度。";
                status = BuildStatus(message, string.Empty, nowMonotonicSeconds);
                return false;
            }

            Reset();
            if (string.IsNullOrWhiteSpace(previewId) || string.IsNullOrWhiteSpace(checkpointFileName))
            {
                message = "无法发起全宇宙回档：缺少联签编号或检查点文件名。";
                status = new CoSignStatusUpdate { Phase = CoSignSessionPhase.Cancelled, CheckpointLabel = checkpointLabel ?? string.Empty, Message = message };
                return false;
            }

            string requester = NormalizeKey(requesterKey);
            var rows = MergeImpacts(impacts);
            var floor = offlineFloor?.Clone() ?? FloorFromImpacts(rows, requester);
            bool violatesFloor = floor != null && floor.HasViolation;
            var summary = new CoSignPreviewSummary
            {
                PreviewId = previewId.Trim(),
                PlanRevision = planRevision,
                Tier = RollbackUiTier.Tier3FullUniverse,
                CheckpointFileName = checkpointFileName.Trim(),
                CheckpointLabel = (checkpointLabel ?? string.Empty).Trim(),
                RequesterKey = requester,
                RequesterName = (requesterName ?? string.Empty).Trim(),
                RequesterIsHost = requesterIsHost,
                Impacts = rows,
                OfflineFloor = floor,
                HostEmergencyOverride = violatesFloor && requesterIsHost && forceHostOverride,
            };
            foreach (var row in rows)
            {
                foreach (string world in row.AffectedWorldNames)
                    if (!summary.AffectedWorldNames.Contains(world))
                        summary.AffectedWorldNames.Add(world);
                MarkRow(row, requester, summary.HostEmergencyOverride);
            }

            if (violatesFloor && !summary.HostEmergencyOverride)
            {
                summary.Phase = CoSignSessionPhase.BlockedByOfflineFloor;
                if (requesterIsHost)
                {
                    message = RollbackCoSignRules.FormatHostEmergencyWarning(floor!, summary.DisplayCheckpoint)
                        + $"\n确认仍要执行，请输入：/rollback full {summary.CheckpointFileName} --force";
                }
                else
                {
                    summary.Tier = RollbackUiTier.Blocked;
                    message = RollbackCoSignRules.FormatOfflineFloorBlocked(floor!);
                }
                preview = summary;
                status = new CoSignStatusUpdate
                {
                    PreviewId = summary.PreviewId,
                    PlanRevision = planRevision,
                    Phase = CoSignSessionPhase.BlockedByOfflineFloor,
                    CheckpointLabel = summary.DisplayCheckpoint,
                    ActorName = summary.RequesterName,
                    Message = message,
                };
                return false;
            }

            foreach (var row in rows)
                if (row.RequiresVote)
                    _required.Add(row.Key);
            _preview = summary;
            instantExecute = _required.Count == 0;
            Phase = instantExecute ? CoSignSessionPhase.Approved : CoSignSessionPhase.AwaitingApprovals;
            ExpiresAtMonotonic = nowMonotonicSeconds + (timeoutSeconds > 0.0 && !double.IsInfinity(timeoutSeconds) ? timeoutSeconds : DefaultTimeoutSeconds);

            preview = GetCurrentPreviewSnapshot(nowMonotonicSeconds)!;
            message = instantExecute
                ? RollbackCoSignRules.FormatInstantPassNotice(summary.RequesterName, summary.DisplayCheckpoint)
                : RollbackCoSignRules.FormatCoSignProgress(preview);
            if (summary.HostEmergencyOverride)
                message = RollbackCoSignRules.FormatHostEmergencyWarning(floor!, summary.DisplayCheckpoint) + "\n" + message;
            status = BuildStatus(string.Empty, summary.RequesterName, nowMonotonicSeconds);
            return true;
        }

        /// <summary>Adds what the planner knows beyond the per-player losses to the running session's preview.</summary>
        public void AttachContext(string? reason, IEnumerable<string>? affectedWorldNames)
        {
            if (_preview == null)
                return;
            _preview.Reason = (reason ?? string.Empty).Trim();
            if (affectedWorldNames == null)
                return;
            foreach (string world in affectedWorldNames)
                if (!string.IsNullOrWhiteSpace(world) && !_preview.AffectedWorldNames.Contains(world))
                    _preview.AffectedWorldNames.Add(world);
        }

        /// <summary>
        /// Counts one vote. <paramref name="previewId"/> and <paramref name="planRevision"/> may be null (typed command: the
        /// current preview is meant). <paramref name="readyToExecute"/> is true once, for the vote that completes the session.
        /// </summary>
        public bool TryRecordVote(
            string voterKey,
            string voterName,
            string? previewId,
            int? planRevision,
            CoSignVoteDecision decision,
            double nowMonotonicSeconds,
            out CoSignStatusUpdate status,
            out bool readyToExecute,
            out string reply)
        {
            readyToExecute = false;
            if (_preview == null || Phase != CoSignSessionPhase.AwaitingApprovals)
            {
                reply = Phase == CoSignSessionPhase.Approved || Phase == CoSignSessionPhase.Executing
                    ? "联签已经通过，正在执行全宇宙回档。"
                    : "当前没有等待联签的全宇宙回档。";
                status = BuildStatus(reply, string.Empty, nowMonotonicSeconds);
                return false;
            }
            if (Tick(nowMonotonicSeconds, out var expired))
            {
                status = expired!;
                reply = "确认时间已到，这次全宇宙回档已失效。";
                return false;
            }

            string voter = NormalizeKey(voterKey);
            string name = string.IsNullOrWhiteSpace(voterName) ? PlayerKey.Abbreviate(voter) : voterName.Trim();
            bool isRequester = voter.Length > 0 && voter == _preview.RequesterKey;
            string? refusal = null;
            if (!string.IsNullOrWhiteSpace(previewId) && !CoSignCommandTokens.IsWord(previewId!, _preview.PreviewId))
                refusal = "联签编号与当前的回档不一致，请重新查看预览后再确认。";
            else if (planRevision.HasValue && planRevision.Value != _preview.PlanRevision)
                refusal = "回档预览已更新，请查看最新的损失后再确认。";
            else if (voter.Length == 0)
                refusal = "无法识别你的玩家身份，这次投票没有计入。";
            else if (!isRequester && !_required.Contains(voter))
                refusal = "你在这次回档中没有进度损失，不需要联签。";
            if (refusal != null)
            {
                reply = refusal;
                status = BuildStatus(refusal, name, nowMonotonicSeconds);
                return false;
            }

            if (isRequester)
            {
                if (decision == CoSignVoteDecision.Approve)
                {
                    reply = "你是发起人，已经自动同意。";
                    status = BuildStatus(reply, name, nowMonotonicSeconds);
                    return true;
                }
                reply = "你已取消这次全宇宙回档。";
                status = Finish(CoSignSessionPhase.Cancelled, $"发起人 {name} 取消了回档。", name, nowMonotonicSeconds);
                return true;
            }

            var row = FindRow(voter);
            if (decision == CoSignVoteDecision.Decline)
            {
                _approved.Remove(voter);
                if (row != null)
                    row.Vote = CoSignVoteState.Declined;
                reply = "你已拒绝，这次全宇宙回档已取消。";
                status = Finish(CoSignSessionPhase.Declined, string.Empty, name, nowMonotonicSeconds);
                return true;
            }

            if (!_approved.Add(voter))
            {
                reply = "你已经同意过了，正在等待其他玩家。";
                status = BuildStatus(reply, name, nowMonotonicSeconds);
                return true;
            }
            if (row != null)
                row.Vote = CoSignVoteState.Approved;
            readyToExecute = _approved.Count == _required.Count;
            if (readyToExecute)
                Phase = CoSignSessionPhase.Approved;
            reply = readyToExecute ? "你已同意。所有人都已同意，即将回档。" : "你已同意，正在等待其他玩家。";
            status = BuildStatus(string.Empty, name, nowMonotonicSeconds);
            return true;
        }

        /// <summary>Expires a session whose time is up; true (with the status to announce) only for the call that does it.</summary>
        public bool Tick(double nowMonotonicSeconds, out CoSignStatusUpdate? expiredStatus)
        {
            expiredStatus = null;
            if (!IsLapsed(nowMonotonicSeconds))
                return false;
            expiredStatus = Finish(CoSignSessionPhase.Expired, string.Empty, string.Empty, nowMonotonicSeconds);
            return true;
        }

        /// <summary>
        /// Cancels the waiting session when its requester or one of its approvers leaves. That includes an approver who had
        /// already signed: leaving stamps a new offline floor, which the target checkpoint is older than (B4).
        /// </summary>
        public bool OnPlayerDisconnected(string playerKey, string displayName, out CoSignStatusUpdate? cancelledStatus)
        {
            cancelledStatus = null;
            string key = NormalizeKey(playerKey);
            if (_preview == null || Phase != CoSignSessionPhase.AwaitingApprovals || key.Length == 0)
                return false;
            bool isRequester = key == _preview.RequesterKey;
            if (!isRequester && !_required.Contains(key))
                return false;

            var row = FindRow(key);
            if (row != null)
                row.IsOnline = false;
            string name = string.IsNullOrWhiteSpace(displayName) ? PlayerKey.Abbreviate(key) : displayName.Trim();
            string why = isRequester
                ? $"发起人 {name} 已离线。"
                : $"需要联签的玩家 {name} 已离线，其进度从现在起受离线保护，请重新选择检查点。";
            cancelledStatus = Finish(CoSignSessionPhase.Cancelled, why, name, double.NaN);
            return true;
        }

        /// <summary>The plan no longer holds (rocket interiors, world ownership or members changed): cancels before it runs.</summary>
        public bool Invalidate(string reason, out CoSignStatusUpdate? cancelledStatus)
        {
            cancelledStatus = null;
            if (Phase != CoSignSessionPhase.AwaitingApprovals && Phase != CoSignSessionPhase.Approved)
                return false;
            string why = string.IsNullOrWhiteSpace(reason) ? "回档条件已改变，请重新发起。" : reason.Trim();
            cancelledStatus = Finish(CoSignSessionPhase.Cancelled, why, string.Empty, double.NaN);
            return true;
        }

        /// <summary>The approved rollback starts now.</summary>
        public CoSignStatusUpdate MarkExecuting()
        {
            if (Phase == CoSignSessionPhase.Approved)
                Phase = CoSignSessionPhase.Executing;
            return BuildStatus(string.Empty, string.Empty, double.NaN);
        }

        /// <summary>The reload is under way; a new session may start again.</summary>
        public CoSignStatusUpdate MarkCompleted(string message) => MarkEnded(CoSignSessionPhase.Completed, message);

        /// <summary>The reload could not start; nothing was rolled back.</summary>
        public CoSignStatusUpdate MarkFailed(string message) => MarkEnded(CoSignSessionPhase.Failed, message);

        public void Reset()
        {
            _preview = null;
            _required.Clear();
            _approved.Clear();
            ExpiresAtMonotonic = 0.0;
            Phase = CoSignSessionPhase.Idle;
        }

        /// <summary>A copy of the active session's preview with its votes and time left; null when none is active.</summary>
        public CoSignPreviewSummary? GetCurrentPreviewSnapshot(double nowMonotonicSeconds)
        {
            if (_preview == null || !IsActive)
                return null;
            var copy = _preview.Clone();
            copy.Phase = Phase;
            copy.RemainingSeconds = Remaining(nowMonotonicSeconds);
            return copy;
        }

        private bool IsLapsed(double now) => Phase == CoSignSessionPhase.AwaitingApprovals && now >= ExpiresAtMonotonic;

        private double Remaining(double now) =>
            Phase != CoSignSessionPhase.AwaitingApprovals || double.IsNaN(now) ? 0.0 : System.Math.Max(0.0, ExpiresAtMonotonic - now);

        private CoSignStatusUpdate MarkEnded(CoSignSessionPhase phase, string message)
        {
            if (Phase == CoSignSessionPhase.Approved || Phase == CoSignSessionPhase.Executing)
                Phase = phase;
            return BuildStatus(message ?? string.Empty, string.Empty, double.NaN);
        }

        private CoSignStatusUpdate Finish(CoSignSessionPhase phase, string message, string actorName, double now)
        {
            Phase = phase;
            return BuildStatus(message, actorName, now);
        }

        private CoSignStatusUpdate BuildStatus(string message, string actorName, double now)
        {
            var status = new CoSignStatusUpdate
            {
                PreviewId = PreviewId,
                PlanRevision = _preview?.PlanRevision ?? 0,
                Phase = Phase,
                CheckpointLabel = _preview?.DisplayCheckpoint ?? string.Empty,
                ActorName = actorName,
                Message = message,
                ApprovedCount = _approved.Count,
                RequiredCount = _required.Count,
                RemainingSeconds = Remaining(now),
            };
            if (_preview != null)
                foreach (var row in _preview.Impacts)
                    if (row.RequiresVote && row.Vote == CoSignVoteState.Pending)
                        status.PendingNames.Add(RollbackCoSignRules.NameOf(row));
            return status;
        }

        private CoSignUxPlayerImpact? FindRow(string key)
        {
            if (_preview != null)
                foreach (var row in _preview.Impacts)
                    if (row.Key == key)
                        return row;
            return null;
        }

        private static void MarkRow(CoSignUxPlayerImpact row, string requester, bool overridden)
        {
            bool loses = row.LostActiveSeconds > 0.0;
            row.RequiresVote = false;
            if (requester.Length > 0 && row.Key == requester)
                row.Vote = CoSignVoteState.Approved;
            else if (!row.IsOnline)
                row.Vote = overridden && loses ? CoSignVoteState.OfflineOverridden : CoSignVoteState.OfflineProtected;
            else if (!loses)
                row.Vote = CoSignVoteState.NotRequired;
            else
            {
                row.Vote = CoSignVoteState.Pending;
                row.RequiresVote = true;
            }
        }

        /// <summary>
        /// No floor came with the plan although an offline player loses progress: nothing shows that the checkpoint is safe for
        /// them, so it counts as below their floor.
        /// </summary>
        private static CoSignOfflineFloorDetail? FloorFromImpacts(List<CoSignUxPlayerImpact> rows, string requester)
        {
            CoSignOfflineFloorDetail? floor = null;
            foreach (var row in rows)
            {
                if (row.IsOnline || !(row.LostActiveSeconds > 0.0) || (requester.Length > 0 && row.Key == requester))
                    continue;
                floor ??= new CoSignOfflineFloorDetail { HasViolation = true };
                floor.ProtectedPlayerNames.Add(RollbackCoSignRules.NameOf(row));
            }
            return floor;
        }

        /// <summary>One row per player; a player listed twice keeps the larger loss.</summary>
        private static List<CoSignUxPlayerImpact> MergeImpacts(IReadOnlyList<CoSignUxPlayerImpact> impacts)
        {
            var rows = new List<CoSignUxPlayerImpact>();
            if (impacts == null)
                return rows;
            foreach (var impact in impacts)
            {
                if (impact == null)
                    continue;
                var row = impact.Clone();
                row.Key = NormalizeKey(row.Key);
                var known = row.Key.Length == 0 ? null : rows.Find(r => r.Key == row.Key);
                if (known == null)
                {
                    rows.Add(row);
                    continue;
                }
                known.IsOnline |= row.IsOnline;
                known.LostActiveSeconds = System.Math.Max(known.LostActiveSeconds, row.LostActiveSeconds);
                foreach (string world in row.AffectedWorldNames)
                    if (!known.AffectedWorldNames.Contains(world))
                        known.AffectedWorldNames.Add(world);
            }
            return rows;
        }

        private static string NormalizeKey(string? raw) =>
            PlayerKey.TryNormalize(raw, out string? key) ? key : (raw ?? string.Empty).Trim();
    }
}

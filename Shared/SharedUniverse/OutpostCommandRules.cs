#nullable enable
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace Shared.SharedUniverse
{
    public enum OutpostCommandKind
    {
        /// <summary>Not an <c>/outpost</c> command at all.</summary>
        None = 0,
        Invite,
        Accept,
        Leave,
        Status,
        Invalid,
    }

    /// <summary>Who runs an outer planet, as shown to players.</summary>
    public enum OutpostUxMode
    {
        PublicFrontier = 0,
        ExclusiveOutpost = 1,
        /// <summary>B3: several players run it together; it stops only while all of them are offline.</summary>
        CoOpOutpost = 2,
    }

    public enum OutpostArrivalPromptKind
    {
        /// <summary>To the owner: a visitor arrived, invite them with one click.</summary>
        OwnerInviteVisitor = 0,
        /// <summary>To the invited player: accept with one click.</summary>
        VisitorAcceptInvite = 1,
    }

    /// <summary>Why a manual pause lease ended.</summary>
    public enum OutpostLeaseReleaseReason
    {
        ManualResume = 0,
        Expired,
        ActorDisconnected,
        MemberLeft,
        HostOverride,
    }

    /// <summary>Result of <see cref="OutpostCommandRules.Parse"/>.</summary>
    public sealed class ParsedOutpostCommand
    {
        public OutpostCommandKind Kind { get; set; } = OutpostCommandKind.None;
        public string RawInput { get; set; } = string.Empty;
        /// <summary>Player name or key as typed (<c>invite</c> only).</summary>
        public string TargetPlayer { get; set; } = string.Empty;
        /// <summary>Null when the player named no planet.</summary>
        public int? WorldId { get; set; }
        public string? ParseError { get; set; }
        public string UsageHint { get; set; } = string.Empty;
    }

    /// <summary>B3: one member's manual pause of a co-op outpost; it ends by itself so nobody can lock the others out.</summary>
    public sealed class OutpostPauseLeaseSummary
    {
        public int WorldId { get; set; }
        public string WorldName { get; set; } = string.Empty;
        public string ActorKey { get; set; } = string.Empty;
        public string ActorName { get; set; } = string.Empty;
        public double RemainingSeconds { get; set; }
        /// <summary>The same member already held the lease and started it over.</summary>
        public bool IsRenewal { get; set; }
    }

    public sealed class OutpostStatusSummary
    {
        public int WorldId { get; set; }
        public string WorldName { get; set; } = string.Empty;
        public OutpostUxMode Mode { get; set; } = OutpostUxMode.PublicFrontier;
        public string PrimaryOwnerKey { get; set; } = string.Empty;
        public string PrimaryOwnerName { get; set; } = string.Empty;
        /// <summary>Includes the primary owner; same order as <see cref="MemberNames"/>.</summary>
        public List<string> MemberKeys { get; set; } = new List<string>();
        public List<string> MemberNames { get; set; } = new List<string>();
        public List<string> PendingInviteKeys { get; set; } = new List<string>();
        public List<string> PendingInviteNames { get; set; } = new List<string>();
        public bool IsAllMembersOfflinePaused { get; set; }
        public OutpostPauseLeaseSummary? PauseLease { get; set; }
        public int MembershipRevision { get; set; }
    }

    /// <summary>A one-click prompt for one player (<see cref="RecipientKey"/>).</summary>
    public sealed class OutpostArrivalPrompt
    {
        public OutpostArrivalPromptKind Kind { get; set; }
        public int WorldId { get; set; }
        public string WorldName { get; set; } = string.Empty;
        public string OwnerKey { get; set; } = string.Empty;
        public string OwnerName { get; set; } = string.Empty;
        public string VisitorKey { get; set; } = string.Empty;
        public string VisitorName { get; set; } = string.Empty;
        /// <summary>The visitor's crew left the rocket (otherwise only the rocket landed).</summary>
        public bool IsDisembarked { get; set; }

        public string RecipientKey => Kind == OutpostArrivalPromptKind.OwnerInviteVisitor ? OwnerKey : VisitorKey;
    }

    /// <summary>Pure rules of the co-op outposts (Protocol 41): the <c>/outpost</c> parser and every Chinese text about them.</summary>
    public static class OutpostCommandRules
    {
        /// <summary>B3: a member's manual pause lasts five real minutes unless renewed.</summary>
        public const double DefaultManualPauseLeaseSeconds = 300.0;

        public const string VerbInvite = "invite";
        public const string VerbAccept = "accept";
        public const string VerbLeave = "leave";
        public const string VerbStatus = "status";
        public const string Usage = "用法: /outpost <invite|accept|leave|status>";
        public const string InviteUsage = "用法: /outpost invite <玩家名> [w<星球编号>]，名字带空格时请加引号";

        // World ids are bytes in the simulation; 255 means "no world".
        private const int MaxWorldId = 254;

        // ---- command ---------------------------------------------------------------------------

        public static bool LooksLikeOutpostCommand(string? input, bool allowMissingLeadingSlash = false) =>
            CoSignCommandTokens.TrySplit(input, allowMissingLeadingSlash, out var tokens)
            && CoSignCommandTokens.IsWord(tokens[0], "outpost");

        /// <summary>
        /// <c>/outpost invite &lt;player&gt; [world]</c>, <c>accept [world]</c>, <c>leave [world]</c>, <c>status [world]</c>;
        /// a world is <c>w3</c> or <c>3</c>.
        /// </summary>
        public static ParsedOutpostCommand Parse(string? input, bool allowMissingLeadingSlash = false)
        {
            var parsed = new ParsedOutpostCommand { RawInput = input ?? string.Empty };
            if (!CoSignCommandTokens.TrySplit(input, allowMissingLeadingSlash, out var tokens)
                || !CoSignCommandTokens.IsWord(tokens[0], "outpost"))
                return parsed;

            parsed.UsageHint = Usage;
            if (tokens.Count < 2)
                return Invalid(parsed, "缺少子命令。");

            int worldAt = 2;
            switch (tokens[1].Trim().ToLowerInvariant())
            {
                case VerbInvite:
                case "邀请":
                    parsed.Kind = OutpostCommandKind.Invite;
                    parsed.UsageHint = InviteUsage;
                    parsed.TargetPlayer = tokens.Count > 2 ? tokens[2].Trim() : string.Empty;
                    if (parsed.TargetPlayer.Length == 0)
                        return Invalid(parsed, "缺少要邀请的玩家名。");
                    worldAt = 3;
                    break;
                case VerbAccept:
                case "接受":
                    parsed.Kind = OutpostCommandKind.Accept;
                    break;
                case VerbLeave:
                case "退出":
                    parsed.Kind = OutpostCommandKind.Leave;
                    break;
                case VerbStatus:
                case "状态":
                    parsed.Kind = OutpostCommandKind.Status;
                    break;
                default:
                    return Invalid(parsed, $"无法识别的子命令“{CoSignCommandTokens.Clip(tokens[1])}”。");
            }

            if (tokens.Count > worldAt + 1)
                return Invalid(parsed, "参数过多。");
            if (tokens.Count > worldAt)
            {
                if (!TryParseWorld(tokens[worldAt], out int world))
                    return Invalid(parsed, $"无效的星球编号“{CoSignCommandTokens.Clip(tokens[worldAt])}”，应为 w3 或 3 这样的编号。");
                parsed.WorldId = world;
            }
            return parsed;
        }

        private static bool TryParseWorld(string token, out int world)
        {
            string digits = token.Trim();
            if (digits.StartsWith("w", System.StringComparison.OrdinalIgnoreCase))
                digits = digits.Substring(1);
            return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out world) && world <= MaxWorldId;
        }

        private static ParsedOutpostCommand Invalid(ParsedOutpostCommand parsed, string error)
        {
            parsed.Kind = OutpostCommandKind.Invalid;
            parsed.ParseError = error;
            return parsed;
        }

        // ---- texts -----------------------------------------------------------------------------

        public static string FormatModeLabel(OutpostUxMode mode)
        {
            switch (mode)
            {
                case OutpostUxMode.ExclusiveOutpost: return "独占哨站";
                case OutpostUxMode.CoOpOutpost: return "多人共管哨站";
                default: return "无主公地";
            }
        }

        /// <summary>Time left on a pause lease, rounded up to whole seconds.</summary>
        public static string FormatLeaseDuration(double remainingSeconds)
        {
            if (double.IsNaN(remainingSeconds) || remainingSeconds <= 0.0)
                return "已到期";
            long total = (long)System.Math.Ceiling(System.Math.Min(remainingSeconds, 1e9));
            long minutes = total / 60;
            long seconds = total % 60;
            if (minutes == 0)
                return string.Format(CultureInfo.InvariantCulture, "{0} 秒", seconds);
            return seconds == 0
                ? string.Format(CultureInfo.InvariantCulture, "{0} 分钟", minutes)
                : string.Format(CultureInfo.InvariantCulture, "{0} 分 {1:D2} 秒", minutes, seconds);
        }

        public static string FormatPauseLeaseStatus(OutpostPauseLeaseSummary lease)
        {
            if (lease == null)
                return string.Empty;
            if (!(lease.RemainingSeconds > 0.0))
                return $"{World(lease.WorldName)}的手动暂停已到期，即将恢复运行。";
            string what = lease.IsRenewal
                ? $"{World(lease.WorldName)}的手动暂停已由 {Player(lease.ActorName)} 续期"
                : $"{World(lease.WorldName)}已由 {Player(lease.ActorName)} 手动暂停";
            return $"{what}，剩余 {FormatLeaseDuration(lease.RemainingSeconds)}，到期自动恢复。"
                + "任意成员都可以提前恢复；再次暂停会重新计时。";
        }

        /// <param name="actorName">The member who had paused the outpost.</param>
        public static string FormatPauseLeaseReleased(string worldName, string actorName, OutpostLeaseReleaseReason reason)
        {
            string world = World(worldName);
            string actor = Player(actorName);
            switch (reason)
            {
                case OutpostLeaseReleaseReason.Expired:
                    return $"{world}已恢复运行：{actor} 的手动暂停已满 {FormatLeaseDuration(DefaultManualPauseLeaseSeconds)}，自动到期。需要继续暂停请再次暂停。";
                case OutpostLeaseReleaseReason.ActorDisconnected:
                    return $"{world}已恢复运行：暂停它的 {actor} 已离线，手动暂停自动解除。";
                case OutpostLeaseReleaseReason.MemberLeft:
                    return $"{world}已恢复运行：{actor} 已退出共管，其手动暂停一并解除。";
                case OutpostLeaseReleaseReason.HostOverride:
                    return $"{world}已恢复运行：房主解除了 {actor} 的手动暂停。";
                default:
                    return $"{world}已恢复运行：{actor} 的手动暂停已由成员提前解除。";
            }
        }

        public static string FormatOutpostStatus(OutpostStatusSummary status)
        {
            if (status == null)
                return string.Empty;
            var sb = new StringBuilder();
            sb.Append(World(status.WorldName))
                .Append(string.Format(CultureInfo.InvariantCulture, "（w{0}）", status.WorldId))
                .Append(FormatModeLabel(status.Mode));
            if (status.Mode == OutpostUxMode.PublicFrontier)
                return sb.Append("\n目前没有主人，认领后才能邀请其他玩家共管。").ToString();

            sb.Append("\n主人：").Append(Player(status.PrimaryOwnerName));
            if (status.Mode == OutpostUxMode.CoOpOutpost)
                sb.Append("\n共管成员：").Append(string.Join("、", status.MemberNames));
            if (status.PendingInviteNames.Count > 0)
                sb.Append("\n等待接受邀请：").Append(string.Join("、", status.PendingInviteNames));

            sb.Append('\n');
            if (status.IsAllMembersOfflinePaused)
                sb.Append("全员离线，已冻结。首位成员上线后转为手动暂停。");
            else if (status.PauseLease != null)
                sb.Append(FormatPauseLeaseStatus(status.PauseLease));
            else if (status.Mode == OutpostUxMode.CoOpOutpost)
                sb.Append("只要有一名成员在线就不会冻结，全员离线才冻结。");
            else
                sb.Append("主人离线时冻结。输入 /outpost invite <玩家名> 可邀请其他玩家共管。");
            return sb.ToString();
        }

        /// <summary>B2: a docked rocket and its crew live by the clock of the planet they are on, not by their owner's.</summary>
        public static string FormatDockedVisitorAdvisory(string visitorName, string worldName, string hostOwnerName, bool isDisembarked)
        {
            string host = Player(hostOwnerName);
            string what = isDisembarked ? "你的复制人已在" : "你的火箭已停靠在";
            return $"【访客提示】{Player(visitorName)}，{what}{World(worldName)}（主人：{host}）。\n"
                + "火箭和复制人在这里跟随该星球的运行与暂停。你离线后该星球不会冻结，他们会继续消耗氧气和食物。\n"
                + $"下线前请召回船员并返航，或先与 {host} 商量好。";
        }

        public static string FormatPublicFrontierArrivalNotice(string worldName)
        {
            return $"【到达无主公地】{World(worldName)}目前没有主人。认领后它会成为你的独占哨站，之后可以邀请其他玩家共管。\n"
                + "认领之前，你离线不会冻结这个星球，留在这里的火箭和复制人会继续运行。";
        }

        public static string FormatArrivalPromptTitle(OutpostArrivalPrompt prompt)
        {
            if (prompt == null)
                return string.Empty;
            return prompt.Kind == OutpostArrivalPromptKind.OwnerInviteVisitor
                ? $"邀请 {Player(prompt.VisitorName)} 共管{World(prompt.WorldName)}？"
                : $"{Player(prompt.OwnerName)} 邀请你共管{World(prompt.WorldName)}";
        }

        public static string FormatArrivalPromptBody(OutpostArrivalPrompt prompt)
        {
            if (prompt == null)
                return string.Empty;
            const string rules = "只要有一名成员在线，星球就不会冻结；全员离线才冻结。\n任意成员都可以手动暂停，每次最长 5 分钟，其他成员可以提前恢复。";
            if (prompt.Kind == OutpostArrivalPromptKind.OwnerInviteVisitor)
            {
                string arrival = prompt.IsDisembarked ? "的复制人已到达" : "的火箭已降落在";
                return $"{Player(prompt.VisitorName)} {arrival}{World(prompt.WorldName)}。对方接受邀请后，这里会升级为多人共管哨站，你仍是主人。\n"
                    + rules + "\n不邀请则保持独占，所有权不变。";
            }
            return $"接受后，你会成为{World(prompt.WorldName)}的共管成员，{Player(prompt.OwnerName)} 仍是主人。\n" + rules;
        }

        /// <summary>The chat command that does the same as the prompt's button.</summary>
        public static string FormatPromptCommand(OutpostArrivalPrompt prompt)
        {
            if (prompt == null)
                return string.Empty;
            string world = prompt.WorldId.ToString(CultureInfo.InvariantCulture);
            return prompt.Kind == OutpostArrivalPromptKind.OwnerInviteVisitor
                ? $"/outpost invite \"{prompt.VisitorName}\" w{world}"
                : $"/outpost accept w{world}";
        }

        /// <summary>B6: the first member is back; the outpost waits for them instead of running at once.</summary>
        public static string FormatFirstReconnectManualToast(string worldName, string reconnectingPlayerName)
        {
            return $"{Player(reconnectingPlayerName)}，欢迎回来。{World(worldName)}在全员离线期间已冻结，现在转为手动暂停。"
                + "准备好后，请切换到该星球并按空格键（Space）恢复运行。";
        }

        public static string BuildOutpostHelpText()
        {
            return "/outpost invite <玩家名> [w<编号>] 邀请玩家共管哨站，/outpost accept [w<编号>] 接受邀请，"
                + "/outpost leave [w<编号>] 退出共管，/outpost status [w<编号>] 查看状态。\n"
                + "不写编号时使用当前查看的星球；名字带空格时请加引号。";
        }

        private static string World(string name) => string.IsNullOrWhiteSpace(name) ? "该星球" : $"「{name.Trim()}」";

        private static string Player(string name) => string.IsNullOrWhiteSpace(name) ? "玩家" : name.Trim();
    }

    /// <summary>
    /// The host's outposts: members, invites, manual pause leases and the all-members-offline freeze (pure state machine; the
    /// caller passes the monotonic clock and who is online). Homes are not outposts and are never registered here.
    /// </summary>
    public sealed class OutpostCoOpTracker
    {
        private sealed class Outpost
        {
            public OutpostUxMode Mode;
            /// <summary>The primary owner first.</summary>
            public readonly List<string> Members = new List<string>();
            public readonly List<string> PendingInvites = new List<string>();
            public string? LeaseActor;
            public double LeaseExpiresAt;
            public bool AllMembersOffline;
            public int Revision;

            public string PrimaryOwner => Members.Count > 0 ? Members[0] : string.Empty;
        }

        private const string UnknownWorld = "该星球不是哨站，不能在这里管理共管成员。";
        private const string NotAMember = "你不是该星球的主人或共管成员。";

        private readonly SortedDictionary<int, Outpost> _outposts = new SortedDictionary<int, Outpost>();

        /// <summary>
        /// Takes over the authoritative state of one outer planet; invites, the lease and the offline freeze stay as far as they
        /// still fit. Returns true when mode or members changed.
        /// </summary>
        public bool RegisterWorld(int worldId, OutpostUxMode mode, string? primaryOwnerKey, IEnumerable<string>? members = null)
        {
            var wanted = new List<string>();
            if (mode != OutpostUxMode.PublicFrontier)
            {
                AddKey(wanted, primaryOwnerKey);
                if (members != null && (mode == OutpostUxMode.CoOpOutpost || wanted.Count == 0))
                    foreach (string member in members)
                        AddKey(wanted, member);
                if (mode == OutpostUxMode.ExclusiveOutpost && wanted.Count > 1)
                    wanted.RemoveRange(1, wanted.Count - 1);
                if (wanted.Count == 0)
                    mode = OutpostUxMode.PublicFrontier;
            }

            bool known = _outposts.TryGetValue(worldId, out var outpost);
            if (outpost == null)
                _outposts[worldId] = outpost = new Outpost();
            if (known && outpost.Mode == mode && SameKeys(outpost.Members, wanted))
                return false;

            outpost.Mode = mode;
            outpost.Members.Clear();
            outpost.Members.AddRange(wanted);
            outpost.PendingInvites.RemoveAll(key => outpost.Members.Contains(key));
            if (mode == OutpostUxMode.PublicFrontier)
                outpost.PendingInvites.Clear();
            if (mode != OutpostUxMode.CoOpOutpost)
                outpost.AllMembersOffline = false;
            if (mode != OutpostUxMode.CoOpOutpost || (outpost.LeaseActor != null && !outpost.Members.Contains(outpost.LeaseActor)))
                outpost.LeaseActor = null;
            outpost.Revision++;
            return true;
        }

        /// <summary>The planet is gone or became someone's home.</summary>
        public bool RemoveWorld(int worldId) => _outposts.Remove(worldId);

        public void Reset() => _outposts.Clear();

        public bool TryGetMode(int worldId, out OutpostUxMode mode)
        {
            bool found = _outposts.TryGetValue(worldId, out var outpost);
            mode = found ? outpost!.Mode : OutpostUxMode.PublicFrontier;
            return found;
        }

        public bool IsMember(int worldId, string? playerKey) =>
            _outposts.TryGetValue(worldId, out var outpost) && outpost.Members.Contains(NormalizeKey(playerKey));

        public bool HasPendingInvite(int worldId, string? playerKey) =>
            _outposts.TryGetValue(worldId, out var outpost) && outpost.PendingInvites.Contains(NormalizeKey(playerKey));

        public bool IsAllMembersOffline(int worldId) =>
            _outposts.TryGetValue(worldId, out var outpost) && outpost.AllMembersOffline;

        /// <summary>Outposts the player owns or co-manages, by id.</summary>
        public List<int> WorldsOf(string? playerKey) => Where(outpost => outpost.Members.Contains(NormalizeKey(playerKey)));

        /// <summary>Outposts the player was invited to and has not joined, by id.</summary>
        public List<int> InvitesOf(string? playerKey) => Where(outpost => outpost.PendingInvites.Contains(NormalizeKey(playerKey)));

        /// <summary>The state of one outpost with names filled in; null for a planet that is no outpost.</summary>
        public OutpostStatusSummary? BuildStatus(int worldId, string worldName, System.Func<string, string> resolveName, double nowMonotonic)
        {
            if (!_outposts.TryGetValue(worldId, out var outpost))
                return null;
            var status = new OutpostStatusSummary
            {
                WorldId = worldId,
                WorldName = worldName,
                Mode = outpost.Mode,
                PrimaryOwnerKey = outpost.PrimaryOwner,
                PrimaryOwnerName = outpost.PrimaryOwner.Length > 0 ? resolveName(outpost.PrimaryOwner) : string.Empty,
                IsAllMembersOfflinePaused = outpost.AllMembersOffline,
                MembershipRevision = outpost.Revision,
            };
            foreach (string key in outpost.Members)
            {
                status.MemberKeys.Add(key);
                status.MemberNames.Add(resolveName(key));
            }
            foreach (string key in outpost.PendingInvites)
            {
                status.PendingInviteKeys.Add(key);
                status.PendingInviteNames.Add(resolveName(key));
            }
            if (outpost.LeaseActor != null)
                status.PauseLease = new OutpostPauseLeaseSummary
                {
                    WorldId = worldId,
                    WorldName = worldName,
                    ActorKey = outpost.LeaseActor,
                    ActorName = resolveName(outpost.LeaseActor),
                    RemainingSeconds = System.Math.Max(0.0, outpost.LeaseExpiresAt - nowMonotonic),
                };
            return status;
        }

        // ---- members ---------------------------------------------------------------------------

        /// <summary>An owner, a member or the host invites a player. Inviting twice is fine; joining takes the player's own accept.</summary>
        public bool TryInvite(int worldId, string actorKey, string targetKey, bool actorIsHost, out string error)
        {
            string target = NormalizeKey(targetKey);
            error = string.Empty;
            if (!_outposts.TryGetValue(worldId, out var outpost))
                error = UnknownWorld;
            else if (outpost.Mode == OutpostUxMode.PublicFrontier)
                error = "该星球目前没有主人，请先认领再邀请其他玩家。";
            else if (!actorIsHost && !outpost.Members.Contains(NormalizeKey(actorKey)))
                error = NotAMember + "只有他们可以邀请其他玩家。";
            else if (!PlayerKey.IsPersistent(target))
                error = "对方没有可保存的玩家身份，无法成为共管成员。请让对方重新连接后再试。";
            else if (outpost.Members.Contains(target))
                error = "对方已经是该星球的成员。";
            if (error.Length > 0)
                return false;
            if (!outpost!.PendingInvites.Contains(target))
                outpost.PendingInvites.Add(target);
            return true;
        }

        /// <summary>The only way into a co-op outpost: an invited player accepts. The primary owner stays the owner.</summary>
        public bool TryAccept(int worldId, string actorKey, out bool upgradedToCoOp, out string error)
        {
            upgradedToCoOp = false;
            string actor = NormalizeKey(actorKey);
            error = string.Empty;
            if (!_outposts.TryGetValue(worldId, out var outpost))
                error = UnknownWorld;
            else if (outpost.Members.Contains(actor))
                error = "你已经是该星球的成员。";
            else if (!outpost.PendingInvites.Contains(actor))
                error = "你没有该星球的共管邀请，请先让主人或成员邀请你。";
            if (error.Length > 0)
                return false;

            outpost!.PendingInvites.Remove(actor);
            outpost.Members.Add(actor);
            upgradedToCoOp = outpost.Mode != OutpostUxMode.CoOpOutpost;
            outpost.Mode = OutpostUxMode.CoOpOutpost;
            outpost.Revision++;
            return true;
        }

        /// <summary>
        /// A member leaves; the next member becomes the primary owner when that was the leaver. One member left makes it an
        /// exclusive outpost again, none makes it public. A lease the last member holds turns into their own ordinary pause.
        /// </summary>
        public bool TryLeave(int worldId, string actorKey, out OutpostUxMode newMode, out bool leaseReleased, out string error)
        {
            leaseReleased = false;
            string actor = NormalizeKey(actorKey);
            if (!_outposts.TryGetValue(worldId, out var outpost))
            {
                newMode = OutpostUxMode.PublicFrontier;
                error = UnknownWorld;
                return false;
            }
            newMode = outpost.Mode;
            if (!outpost.Members.Remove(actor))
            {
                error = NotAMember;
                return false;
            }

            error = string.Empty;
            leaseReleased = outpost.LeaseActor == actor;
            if (outpost.Members.Count < 2)
            {
                outpost.Mode = outpost.Members.Count == 1 ? OutpostUxMode.ExclusiveOutpost : OutpostUxMode.PublicFrontier;
                outpost.AllMembersOffline = false;
            }
            if (leaseReleased || outpost.Mode != OutpostUxMode.CoOpOutpost)
                outpost.LeaseActor = null;
            if (outpost.Mode == OutpostUxMode.PublicFrontier)
                outpost.PendingInvites.Clear();
            outpost.Revision++;
            newMode = outpost.Mode;
            return true;
        }

        // ---- manual pause lease ----------------------------------------------------------------

        /// <summary>
        /// A member pauses a co-op outpost for <paramref name="leaseSeconds"/>, or starts the time over. The last member to
        /// pause holds the lease, so the pause ends when that member leaves.
        /// </summary>
        public bool TryStartManualPauseLease(int worldId, string actorKey, double nowMonotonic, double leaseSeconds, out OutpostPauseLeaseSummary? lease, out string error)
        {
            lease = null;
            string actor = NormalizeKey(actorKey);
            error = string.Empty;
            if (!_outposts.TryGetValue(worldId, out var outpost))
                error = UnknownWorld;
            else if (outpost.Mode != OutpostUxMode.CoOpOutpost)
                error = "该星球不是多人共管哨站，手动暂停没有时限。";
            else if (!outpost.Members.Contains(actor))
                error = NotAMember;
            if (error.Length > 0)
                return false;

            double seconds = leaseSeconds > 0.0 && !double.IsInfinity(leaseSeconds) ? leaseSeconds : OutpostCommandRules.DefaultManualPauseLeaseSeconds;
            bool renewal = outpost!.LeaseActor == actor;
            outpost.LeaseActor = actor;
            outpost.LeaseExpiresAt = nowMonotonic + seconds;
            lease = new OutpostPauseLeaseSummary { WorldId = worldId, ActorKey = actor, RemainingSeconds = seconds, IsRenewal = renewal };
            return true;
        }

        /// <summary>Any member or the host ends the lease early; <paramref name="previousActorKey"/> is the member who had paused.</summary>
        public bool TryReleaseManualPauseLease(int worldId, string actorKey, bool actorIsHost, OutpostLeaseReleaseReason reason, out string? previousActorKey, out string error)
        {
            previousActorKey = null;
            error = string.Empty;
            // The host's own bookkeeping (expiry, disconnect) acts for nobody in particular.
            bool automatic = reason == OutpostLeaseReleaseReason.Expired || reason == OutpostLeaseReleaseReason.ActorDisconnected;
            if (!_outposts.TryGetValue(worldId, out var outpost))
                error = UnknownWorld;
            else if (!automatic && !actorIsHost && !outpost.Members.Contains(NormalizeKey(actorKey)))
                error = NotAMember;
            else if (outpost.LeaseActor == null)
                error = "该星球目前没有手动暂停租约。";
            if (error.Length > 0)
                return false;
            previousActorKey = outpost!.LeaseActor;
            outpost.LeaseActor = null;
            return true;
        }

        /// <summary>Ends the leases whose time is up and returns them once.</summary>
        public List<(int WorldId, string PreviousActorKey)> TickLeases(double nowMonotonic)
        {
            var expired = new List<(int WorldId, string PreviousActorKey)>();
            foreach (var entry in _outposts)
            {
                var outpost = entry.Value;
                if (outpost.LeaseActor == null || nowMonotonic < outpost.LeaseExpiresAt)
                    continue;
                expired.Add((entry.Key, outpost.LeaseActor));
                outpost.LeaseActor = null;
            }
            return expired;
        }

        // ---- presence --------------------------------------------------------------------------

        /// <summary>
        /// A player left. Their lease ends at once while another member is online; with no member online the co-op outpost
        /// freezes instead (the freeze replaces the lease). Returns only the outposts where something changed.
        /// </summary>
        /// <param name="isOnline">May still report the leaver as online; they are not counted.</param>
        public List<(int WorldId, bool LeaseAutoReleased, bool BecameAllMembersOffline)> OnPlayerDisconnected(string playerKey, System.Func<string, bool> isOnline)
        {
            var changes = new List<(int WorldId, bool LeaseAutoReleased, bool BecameAllMembersOffline)>();
            string leaver = NormalizeKey(playerKey);
            foreach (var entry in _outposts)
            {
                var outpost = entry.Value;
                if (outpost.Mode != OutpostUxMode.CoOpOutpost || !outpost.Members.Contains(leaver))
                    continue;
                if (MarkFrozenIfAllOffline(outpost, key => key != leaver && isOnline(key)))
                {
                    changes.Add((entry.Key, false, true));
                }
                else if (!outpost.AllMembersOffline && outpost.LeaseActor == leaver)
                {
                    outpost.LeaseActor = null;
                    changes.Add((entry.Key, true, false));
                }
            }
            return changes;
        }

        /// <summary>Freezes a co-op outpost that nobody runs any more, e.g. after its only online member left it.</summary>
        public bool TryMarkAllMembersOffline(int worldId, System.Func<string, bool> isOnline) =>
            _outposts.TryGetValue(worldId, out var outpost)
            && outpost.Mode == OutpostUxMode.CoOpOutpost
            && MarkFrozenIfAllOffline(outpost, isOnline);

        /// <summary>
        /// B6: a player is back. Returns the co-op outposts that were frozen with all members offline: the caller turns that
        /// into a manual pause and tells the player. The second member to return finds nothing to do.
        /// </summary>
        public List<int> OnPlayerReconnected(string playerKey)
        {
            var thawed = new List<int>();
            string player = NormalizeKey(playerKey);
            foreach (var entry in _outposts)
            {
                var outpost = entry.Value;
                if (outpost.Mode != OutpostUxMode.CoOpOutpost || !outpost.AllMembersOffline || !outpost.Members.Contains(player))
                    continue;
                outpost.AllMembersOffline = false;
                thawed.Add(entry.Key);
            }
            return thawed;
        }

        // ---- arrival ---------------------------------------------------------------------------

        /// <summary>
        /// A visitor's rocket landed on an outpost, or their crew left it. <paramref name="visitorAdvisoryToast"/> is for the
        /// visitor (B2); the prompt, when there is one, for its <see cref="OutpostArrivalPrompt.RecipientKey"/> (B3). Arriving
        /// alone changes neither owner nor members. Returns true when there is a prompt.
        /// </summary>
        public bool TryBuildArrivalPrompt(
            int worldId,
            string worldName,
            string visitorKey,
            string visitorName,
            bool isDisembarked,
            System.Func<string, string> resolveName,
            System.Func<string, bool> isOnline,
            [NotNullWhen(true)] out OutpostArrivalPrompt? prompt,
            out string? visitorAdvisoryToast)
        {
            prompt = null;
            visitorAdvisoryToast = null;
            string visitor = NormalizeKey(visitorKey);
            if (!_outposts.TryGetValue(worldId, out var outpost) || outpost.Members.Contains(visitor))
                return false;
            if (outpost.Mode == OutpostUxMode.PublicFrontier)
            {
                visitorAdvisoryToast = OutpostCommandRules.FormatPublicFrontierArrivalNotice(worldName);
                return false;
            }

            string owner = outpost.PrimaryOwner;
            string ownerName = resolveName(owner);
            visitorAdvisoryToast = OutpostCommandRules.FormatDockedVisitorAdvisory(visitorName, worldName, ownerName, isDisembarked);

            OutpostArrivalPromptKind kind;
            if (outpost.PendingInvites.Contains(visitor))
                kind = OutpostArrivalPromptKind.VisitorAcceptInvite;
            else if (outpost.Mode == OutpostUxMode.ExclusiveOutpost && PlayerKey.IsPersistent(visitor))
                kind = OutpostArrivalPromptKind.OwnerInviteVisitor;
            else
                return false;
            if (!isOnline(kind == OutpostArrivalPromptKind.OwnerInviteVisitor ? owner : visitor))
                return false;

            prompt = new OutpostArrivalPrompt
            {
                Kind = kind,
                WorldId = worldId,
                WorldName = worldName,
                OwnerKey = owner,
                OwnerName = ownerName,
                VisitorKey = visitor,
                VisitorName = visitorName,
                IsDisembarked = isDisembarked,
            };
            return true;
        }

        // ---- helpers ---------------------------------------------------------------------------

        private static bool MarkFrozenIfAllOffline(Outpost outpost, System.Func<string, bool> isOnline)
        {
            if (outpost.AllMembersOffline)
                return false;
            foreach (string member in outpost.Members)
                if (isOnline(member))
                    return false;
            outpost.AllMembersOffline = true;
            outpost.LeaseActor = null;
            return true;
        }

        private List<int> Where(System.Predicate<Outpost> match)
        {
            var worlds = new List<int>();
            foreach (var entry in _outposts)
                if (match(entry.Value))
                    worlds.Add(entry.Key);
            return worlds;
        }

        private static void AddKey(List<string> keys, string? raw)
        {
            string key = NormalizeKey(raw);
            if (key.Length > 0 && !keys.Contains(key))
                keys.Add(key);
        }

        /// <summary>Same primary owner and the same members; the order of the others does not matter.</summary>
        private static bool SameKeys(List<string> current, List<string> wanted)
        {
            if (current.Count != wanted.Count || (current.Count > 0 && current[0] != wanted[0]))
                return false;
            foreach (string key in wanted)
                if (!current.Contains(key))
                    return false;
            return true;
        }

        private static string NormalizeKey(string? raw) =>
            PlayerKey.TryNormalize(raw, out string? key) ? key : (raw ?? string.Empty).Trim();
    }
}

#nullable enable
using System.Collections.Generic;
using System.Globalization;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.ServerMode;
using Shared.SharedUniverse;
using Shared.Time;

namespace ONI_Together.SharedUniverse
{
    /// <summary>
    /// Co-op outposts (Protocol 41): the host keeps members, invites and pause leases (<see cref="OutpostCoOpTracker"/>), greets
    /// visitors and answers <c>/outpost</c>; a client shows the one prompt it got. Storage, packets and the actual world pause
    /// are wired through the hooks below. Main thread only.
    /// </summary>
    public static class OutpostCoOpService
    {
        private const double TickIntervalSeconds = 1.0;
        /// <summary>The same visitor on the same planet is greeted again after this long at the earliest.</summary>
        private const double ArrivalCooldownSeconds = 120.0;
        private const double PromptLifetimeSeconds = 120.0;

        // ---- hooks -----------------------------------------------------------------------------

        /// <summary>
        /// HOST: members, invites, lease or offline freeze of an outpost changed. The authority stores the members from here and
        /// sends them to the clients; <see cref="OutpostStatusSummary.IsAllMembersOfflinePaused"/> asks it to freeze the world.
        /// </summary>
        public static System.Action<OutpostStatusSummary>? BroadcastOutpostMembership;

        /// <summary>HOST: (connection, prompt) shows a one-click prompt on a client. Without it the player gets the command as text.</summary>
        public static System.Action<ulong, OutpostArrivalPrompt>? SendArrivalPromptToPeer;

        /// <summary>
        /// CLIENT: (verb, world, player key) sends the prompt's answer to <see cref="HostReceiveCommand"/>. The verb is one of
        /// <c>OutpostCommandRules.Verb*</c>, the key the invited player for <c>invite</c> and empty otherwise.
        /// </summary>
        public static System.Action<string, int, string>? ClientSendOutpostCommand;

        /// <summary>HOST: (world, paused, player key) sets or clears the Manual pause of a co-op outpost.</summary>
        public static System.Action<int, bool, string>? ApplyOutpostManualPause;

        public static System.Func<int, string?>? ResolveWorldName;

        /// <summary>HOST: by player key; the registry answers when this is not set.</summary>
        public static System.Func<string, bool>? IsPlayerOnline;

        /// <summary>HOST: connection of an online player key; the registry answers when this is not set.</summary>
        public static System.Func<string, ulong?>? TryResolvePlayerConnection;

        /// <summary>The local player's prompt appeared or went away (null).</summary>
        public static System.Action<OutpostArrivalPrompt?>? OnLocalPromptChanged;

        // ---- state -----------------------------------------------------------------------------

        private static readonly OutpostCoOpTracker Tracker = new OutpostCoOpTracker();
        private static readonly Dictionary<(string Visitor, int World, bool Disembarked), double> LastGreetedAt = new Dictionary<(string, int, bool), double>();
        private static double _nextTickAt;
        private static double _promptExpiresAt;

        /// <summary>The prompt the local player has not answered yet.</summary>
        public static OutpostArrivalPrompt? LocalPendingPrompt { get; private set; }

        // ---- host: state -----------------------------------------------------------------------

        /// <summary>
        /// HOST: takes over the authoritative state of an outer planet (load, claim, release). An accepted invite reaches the
        /// authority through <see cref="BroadcastOutpostMembership"/>; it must be stored before the next call for that planet,
        /// or this call puts the old members back.
        /// </summary>
        public static void HostSyncWorldState(int worldId, OutpostUxMode mode, string? primaryOwnerKey, IEnumerable<string>? members = null)
        {
            if (!MultiplayerSession.IsHost || worldId < 0)
                return;
            if (!Tracker.RegisterWorld(worldId, mode, primaryOwnerKey, members))
                return;
            // After a load nobody may be back yet: the first member to return then gets the manual pause (B6).
            Tracker.TryMarkAllMembersOffline(worldId, IsOnline);
            PublishMembership(worldId);
        }

        /// <summary>HOST: the planet is gone or became a home.</summary>
        public static void HostRemoveWorld(int worldId) => Tracker.RemoveWorld(worldId);

        /// <summary>HOST: names, members, invites and lease of an outpost; null for a planet that is no outpost.</summary>
        public static OutpostStatusSummary? HostGetStatus(int worldId) =>
            Tracker.BuildStatus(worldId, WorldName(worldId), NameOf, MonotonicClock.Seconds);

        // ---- host: arrivals --------------------------------------------------------------------

        /// <summary>
        /// HOST: a visitor's rocket landed, or their crew left it. Sends the docking advice (B2) and the one-click prompt (B3).
        /// Safe to call often: each visitor, planet and kind of arrival is handled once per two minutes.
        /// </summary>
        public static void HostOnRocketLandedOrDisembarked(int worldId, string visitorKey, bool isDisembarked)
        {
            if (!MultiplayerSession.IsHostInSession || !PlayerKey.TryNormalize(visitorKey, out string? visitor))
                return;
            int world = PerPlayerOwnership.HomeWorldOf(worldId);
            if (world < 0 || !IsOnline(visitor))
                return;

            double now = MonotonicClock.Seconds;
            var arrival = (visitor, world, isDisembarked);
            if (LastGreetedAt.TryGetValue(arrival, out double greetedAt) && now - greetedAt < ArrivalCooldownSeconds)
                return;
            LastGreetedAt[arrival] = now;

            string worldName = WorldName(world);
            string visitorName = NameOf(visitor);
            OutpostArrivalPrompt? prompt = null;
            string? advisory;
            if (Tracker.TryGetMode(world, out _))
            {
                Tracker.TryBuildArrivalPrompt(world, worldName, visitor, visitorName, isDisembarked, NameOf, IsOnline, out prompt, out advisory);
            }
            else
            {
                // A home, or an outer planet nobody registered: advice only.
                string owner = PerPlayerOwnership.OwnerOfWorld(world);
                if (string.IsNullOrEmpty(owner))
                    advisory = OutpostCommandRules.FormatPublicFrontierArrivalNotice(worldName);
                else if (string.Equals(owner, visitor, System.StringComparison.Ordinal))
                    advisory = null;
                else
                    advisory = OutpostCommandRules.FormatDockedVisitorAdvisory(visitorName, worldName, NameOf(owner), isDisembarked);
            }

            if (!string.IsNullOrEmpty(advisory))
                ToastTo(visitor, advisory!);
            if (prompt != null)
                DeliverPrompt(prompt);
        }

        private static void DeliverPrompt(OutpostArrivalPrompt prompt)
        {
            string recipient = prompt.RecipientKey;
            if (IsLocalPlayer(recipient))
            {
                ClientReceivePrompt(prompt);
                return;
            }
            ulong? connection = ConnectionOf(recipient);
            if (connection == null)
                return;
            ToastTo(recipient, $"{OutpostCommandRules.FormatArrivalPromptTitle(prompt)}\n也可以在聊天框输入：{OutpostCommandRules.FormatPromptCommand(prompt)}");
            Guard("sending the prompt", () => SendArrivalPromptToPeer?.Invoke(connection.Value, prompt));
        }

        // ---- host: commands --------------------------------------------------------------------

        /// <summary>HOST: handles <c>/outpost ...</c>; false for everything else. <paramref name="reply"/> goes to the sender only.</summary>
        /// <param name="activeWorldId">The planet the sender is looking at, used when the command names none.</param>
        /// <param name="hasHostAuthority">The listen host or an OP: may invite to outposts of others.</param>
        public static bool HostHandleChatCommand(ulong senderConnectionId, string? senderKey, string? senderName, string? message, int? activeWorldId, bool hasHostAuthority, bool isConsole, out string reply)
        {
            reply = string.Empty;
            if (!OutpostCommandRules.LooksLikeOutpostCommand(message, isConsole))
                return false;

            var command = OutpostCommandRules.Parse(message, isConsole);
            if (command.Kind == OutpostCommandKind.Invalid)
            {
                reply = command.ParseError + command.UsageHint;
                return true;
            }

            string key = string.Empty;
            string name = "服务器控制台";
            if (!isConsole)
                RollbackCoSignService.ResolveSender(senderConnectionId, senderKey, senderName, out key, out name);
            reply = Execute(command.Kind, key, name, command.TargetPlayer, command.WorldId, activeWorldId, hasHostAuthority || isConsole);
            return true;
        }

        /// <summary>HOST: a client answered its prompt (see <see cref="ClientSendOutpostCommand"/>). Pass <c>worldId &lt; 0</c> to auto-select.</summary>
        public static void HostReceiveCommand(ulong connectionId, string verb, int worldId, string targetKey, bool actorIsHost = false)
        {
            OutpostCommandKind kind;
            switch (verb)
            {
                case OutpostCommandRules.VerbInvite: kind = OutpostCommandKind.Invite; break;
                case OutpostCommandRules.VerbAccept: kind = OutpostCommandKind.Accept; break;
                case OutpostCommandRules.VerbLeave: kind = OutpostCommandKind.Leave; break;
                case OutpostCommandRules.VerbStatus: kind = OutpostCommandKind.Status; break;
                default: return;
            }
            RollbackCoSignService.ResolveSender(connectionId, null, null, out string key, out string name);
            int? namedWorld = worldId >= 0 ? (int?)worldId : null;
            WorldTimelineService.SendToast(connectionId, Execute(kind, key, name, targetKey ?? string.Empty, namedWorld, null, actorIsHost));
        }

        private static string Execute(OutpostCommandKind kind, string actorKey, string actorName, string targetPlayer, int? namedWorld, int? activeWorld, bool actorIsHost)
        {
            if (!MultiplayerSession.IsHostInSession)
                return "只有联机中的主机可以处理哨站命令。";
            if (!TryPickWorld(kind, actorKey, namedWorld, activeWorld, out int world, out string error))
                return error;

            string worldName = WorldName(world);
            switch (kind)
            {
                case OutpostCommandKind.Invite:
                    if (!TryFindPlayer(targetPlayer, out string target, out error) || !Tracker.TryInvite(world, actorKey, target, actorIsHost, out error))
                        return error;
                    Log($"{PlayerKey.Abbreviate(actorKey)} invited {PlayerKey.Abbreviate(target)} to w{world}");
                    PublishMembership(world);
                    DeliverInvite(world, target);
                    return IsOnline(target)
                        ? $"已邀请 {NameOf(target)} 共管「{worldName}」，等待对方接受。"
                        : $"已邀请 {NameOf(target)} 共管「{worldName}」。对方目前离线，上线后会收到提示。";

                case OutpostCommandKind.Accept:
                    if (!Tracker.TryAccept(world, actorKey, out bool upgraded, out error))
                        return error;
                    Log($"{PlayerKey.Abbreviate(actorKey)} joined w{world} (upgraded={upgraded})");
                    if (Tracker.IsAllMembersOffline(world))
                        ThawFor(actorKey, actorName); // everyone else is offline: the newcomer is the first one back
                    else
                        PublishMembership(world);
                    DedicatedCommandHandler.BroadcastSystemNotice(upgraded
                        ? $"「{worldName}」已升级为多人共管哨站，{actorName} 加入共管，原主人不变。"
                        : $"{actorName} 已加入「{worldName}」的共管。");
                    return $"你已成为「{worldName}」的共管成员。";

                case OutpostCommandKind.Leave:
                    if (!Tracker.TryLeave(world, actorKey, out var newMode, out bool leaseReleased, out error))
                        return error;
                    bool frozen = Tracker.TryMarkAllMembersOffline(world, IsOnline);
                    Log($"{PlayerKey.Abbreviate(actorKey)} left w{world} (now {newMode}, frozen={frozen})");
                    PublishMembership(world);
                    if (leaseReleased && !frozen)
                        ResumeAfterLease(world, actorKey, OutpostLeaseReleaseReason.MemberLeft);
                    DedicatedCommandHandler.BroadcastSystemNotice($"{actorName} 已退出「{worldName}」，该星球现在是{OutpostCommandRules.FormatModeLabel(newMode)}。");
                    return $"你已退出「{worldName}」。";

                case OutpostCommandKind.Status:
                    var status = HostGetStatus(world);
                    return status != null ? OutpostCommandRules.FormatOutpostStatus(status) : $"「{worldName}」不是哨站。";

                default:
                    return OutpostCommandRules.BuildOutpostHelpText();
            }
        }

        /// <summary>The named planet, else the one on screen, else the only one that fits the command.</summary>
        private static bool TryPickWorld(OutpostCommandKind kind, string actorKey, int? named, int? active, out int world, out string error)
        {
            error = string.Empty;
            if (named.HasValue)
            {
                world = PerPlayerOwnership.HomeWorldOf(named.Value);
                return true;
            }

            var fitting = kind == OutpostCommandKind.Accept ? Tracker.InvitesOf(actorKey) : Tracker.WorldsOf(actorKey);
            // Leaving an exclusive outpost gives it up, so that one has to be named.
            if (kind == OutpostCommandKind.Leave)
                fitting.RemoveAll(id => !Tracker.TryGetMode(id, out var mode) || mode != OutpostUxMode.CoOpOutpost);
            world = active.HasValue ? PerPlayerOwnership.HomeWorldOf(active.Value) : -1;
            if (fitting.Contains(world) || (kind == OutpostCommandKind.Status && Tracker.TryGetMode(world, out _)))
                return true;
            if (fitting.Count == 1)
            {
                world = fitting[0];
                return true;
            }

            world = -1;
            if (fitting.Count > 1)
                error = "请写明星球编号：" + string.Join("、", fitting.ConvertAll(id => $"w{id.ToString(CultureInfo.InvariantCulture)}「{WorldName(id)}」"));
            else if (kind == OutpostCommandKind.Accept)
                error = "你目前没有待接受的共管邀请。";
            else if (kind == OutpostCommandKind.Leave)
                error = "你目前没有共管的哨站。要放弃独占哨站，请写明星球编号，例如 /outpost leave w3。";
            else
                error = "没有找到你的哨站，请写明星球编号，例如 w3。";
            return false;
        }

        /// <summary>A known player by key or by exact name; one who is online wins over an offline namesake.</summary>
        private static bool TryFindPlayer(string query, out string key, out string error)
        {
            key = string.Empty;
            error = string.Empty;
            var registry = PlayerIdentityService.Registry;
            if (PlayerKey.TryNormalize(query, out string? typed) && registry.IsKnown(typed))
            {
                key = typed;
                return true;
            }

            string name = query.Trim();
            var matches = registry.Snapshot().FindAll(player => string.Equals(player.DisplayName, name, System.StringComparison.OrdinalIgnoreCase));
            var online = matches.FindAll(player => player.IsOnline);
            if (online.Count > 0)
                matches = online;
            if (matches.Count == 1)
            {
                key = matches[0].Key;
                return true;
            }
            error = matches.Count == 0
                ? $"找不到玩家“{name}”，请检查名字；带空格的名字需要加引号。"
                : $"有 {matches.Count.ToString(CultureInfo.InvariantCulture)} 位玩家都叫“{name}”，请让对方改名后重连，或改用玩家标识（如 steam:…）。";
            return false;
        }

        private static void DeliverInvite(int world, string invitedKey)
        {
            var status = HostGetStatus(world);
            if (status == null)
                return;
            DeliverPrompt(new OutpostArrivalPrompt
            {
                Kind = OutpostArrivalPromptKind.VisitorAcceptInvite,
                WorldId = world,
                WorldName = status.WorldName,
                OwnerKey = status.PrimaryOwnerKey,
                OwnerName = status.PrimaryOwnerName,
                VisitorKey = invitedKey,
                VisitorName = NameOf(invitedKey),
            });
        }

        // ---- host: pause lease and presence ------------------------------------------------------

        /// <summary>HOST: a member pauses a co-op outpost, or starts the five minutes over. False (with a reason) for other planets.</summary>
        public static bool HostStartManualPauseLease(int worldId, string actorKey, out string message, double leaseSeconds = OutpostCommandRules.DefaultManualPauseLeaseSeconds)
        {
            if (!MultiplayerSession.IsHostInSession)
            {
                message = "只有联机中的主机可以暂停哨站。";
                return false;
            }
            if (!Tracker.TryStartManualPauseLease(worldId, actorKey, MonotonicClock.Seconds, leaseSeconds, out var lease, out message) || lease == null)
                return false;
            lease.WorldName = WorldName(worldId);
            lease.ActorName = NameOf(lease.ActorKey);
            message = OutpostCommandRules.FormatPauseLeaseStatus(lease);
            Log($"w{worldId} paused by {PlayerKey.Abbreviate(lease.ActorKey)} for {leaseSeconds.ToString("0", CultureInfo.InvariantCulture)} s (renewal={lease.IsRenewal})");
            SetManualPause(worldId, true, lease.ActorKey);
            PublishMembership(worldId);
            DedicatedCommandHandler.BroadcastSystemNotice(message);
            return true;
        }

        /// <summary>
        /// HOST: a member or the host resumes a co-op outpost early. False when no lease runs, e.g. for the manual pause after
        /// everyone was offline (B6): that one has no time limit and resumes like any other planet.
        /// </summary>
        public static bool HostReleaseManualPauseLease(int worldId, string actorKey, bool actorIsHost, out string message)
        {
            if (!MultiplayerSession.IsHostInSession)
            {
                message = "只有联机中的主机可以恢复哨站。";
                return false;
            }
            var reason = actorIsHost && !Tracker.IsMember(worldId, actorKey) ? OutpostLeaseReleaseReason.HostOverride : OutpostLeaseReleaseReason.ManualResume;
            if (!Tracker.TryReleaseManualPauseLease(worldId, actorKey, actorIsHost, reason, out string? pausedBy, out message))
                return false;
            PublishMembership(worldId);
            message = ResumeAfterLease(worldId, pausedBy ?? string.Empty, reason);
            return true;
        }

        /// <summary>
        /// HOST: a player left. Their pause leases end at once while another member is online. The returned outposts with
        /// <c>BecameAllMembersOffline</c> have no member online any more; the authority freezes them.
        /// </summary>
        public static List<(int WorldId, bool LeaseAutoReleased, bool BecameAllMembersOffline)> HostOnPlayerDisconnected(string playerKey)
        {
            var changes = Tracker.OnPlayerDisconnected(playerKey, IsOnline);
            foreach (var change in changes)
            {
                Log($"w{change.WorldId}: {PlayerKey.Abbreviate(playerKey)} left (leaseReleased={change.LeaseAutoReleased}, allOffline={change.BecameAllMembersOffline})");
                PublishMembership(change.WorldId);
                if (change.LeaseAutoReleased)
                    ResumeAfterLease(change.WorldId, playerKey, OutpostLeaseReleaseReason.ActorDisconnected);
            }
            return changes;
        }

        /// <summary>HOST: a player is back in the game: turns the freeze of their outposts into a manual pause (B6) and repeats open invites.</summary>
        public static void HostOnPlayerConnected(string playerKey, bool authorityAlreadyThawed = false)
        {
            if (!MultiplayerSession.IsHostInSession || string.IsNullOrEmpty(playerKey))
                return;
            if (authorityAlreadyThawed)
                Tracker.OnPlayerReconnected(playerKey);
            else
                ThawFor(playerKey, NameOf(playerKey));
            foreach (int world in Tracker.InvitesOf(playerKey))
                DeliverInvite(world, playerKey);
        }

        private static void ThawFor(string playerKey, string playerName)
        {
            foreach (int world in Tracker.OnPlayerReconnected(playerKey))
            {
                Log($"w{world}: first member {PlayerKey.Abbreviate(playerKey)} is back, all-offline freeze becomes a manual pause");
                SetManualPause(world, true, playerKey); // before the freeze goes, so that the world does not run in between
                PublishMembership(world);
                ToastTo(playerKey, OutpostCommandRules.FormatFirstReconnectManualToast(WorldName(world), playerName));
            }
        }

        private static string ResumeAfterLease(int world, string pausedByKey, OutpostLeaseReleaseReason reason)
        {
            SetManualPause(world, false, pausedByKey);
            string notice = OutpostCommandRules.FormatPauseLeaseReleased(WorldName(world), NameOf(pausedByKey), reason);
            Log($"w{world} pause lease of {PlayerKey.Abbreviate(pausedByKey)} ended ({reason})");
            DedicatedCommandHandler.BroadcastSystemNotice(notice);
            return notice;
        }

        private static void SetManualPause(int world, bool paused, string playerKey)
        {
            if (ApplyOutpostManualPause == null)
                DebugConsole.LogWarning($"[Outpost] w{world} pause={paused} has no effect: OutpostCoOpService.ApplyOutpostManualPause is not wired.");
            else
                Guard("setting the manual pause", () => ApplyOutpostManualPause?.Invoke(world, paused, playerKey));
        }

        private static void PublishMembership(int world)
        {
            var status = HostGetStatus(world);
            if (status != null)
                Guard("publishing the members", () => BroadcastOutpostMembership?.Invoke(status));
        }

        // ---- client (and the listen host's own screen) --------------------------------------------

        /// <summary>The host's prompt for the local player arrived; a newer one replaces it (the commands still work).</summary>
        public static void ClientReceivePrompt(OutpostArrivalPrompt prompt)
        {
            if (prompt == null || DedicatedServerConfig.IsDedicatedProcess)
                return;
            _promptExpiresAt = MonotonicClock.Seconds + PromptLifetimeSeconds;
            SetLocalPrompt(prompt);
            RollbackCoSignDialog.ShowOutpostPrompt();
        }

        /// <summary>"Not now": nothing changes, and the invite stays open for <c>/outpost accept</c>.</summary>
        public static void ClientDismissPrompt()
        {
            if (LocalPendingPrompt == null)
                return;
            SetLocalPrompt(null);
            RollbackCoSignDialog.Refresh();
        }

        /// <summary>The prompt's main button: invite the visitor, or accept the invite. False when it could not be sent.</summary>
        public static bool ClientAcceptPrompt()
        {
            var prompt = LocalPendingPrompt;
            if (prompt == null || DedicatedServerConfig.IsDedicatedProcess)
                return false;

            bool inviting = prompt.Kind == OutpostArrivalPromptKind.OwnerInviteVisitor;
            string target = inviting ? prompt.VisitorKey : string.Empty;
            bool sent = false;
            if (MultiplayerSession.IsHost)
            {
                string reply = Execute(inviting ? OutpostCommandKind.Invite : OutpostCommandKind.Accept,
                    PerPlayerOwnership.LocalKey, Utils.GetLocalPlayerName(), target, prompt.WorldId, null, false);
                WorldTimelineService.ShowLocalToast(reply);
                sent = true;
            }
            else if (ClientSendOutpostCommand != null)
            {
                sent = Guard("sending the prompt's answer", () =>
                    ClientSendOutpostCommand?.Invoke(inviting ? OutpostCommandRules.VerbInvite : OutpostCommandRules.VerbAccept, prompt.WorldId, target));
            }
            if (!sent)
                WorldTimelineService.ShowLocalToast($"没有发送成功，请在聊天框输入：{OutpostCommandRules.FormatPromptCommand(prompt)}");
            ClientDismissPrompt();
            return sent;
        }

        private static void SetLocalPrompt(OutpostArrivalPrompt? prompt)
        {
            LocalPendingPrompt = prompt;
            Guard("the prompt listener", () => OnLocalPromptChanged?.Invoke(prompt));
        }

        // ---- lifecycle -------------------------------------------------------------------------

        /// <summary>Host and client: call every frame; works once a second (lease and prompt expiry).</summary>
        public static void Tick()
        {
            double now = MonotonicClock.Seconds;
            if (now < _nextTickAt)
                return;
            _nextTickAt = now + TickIntervalSeconds;

            if (MultiplayerSession.IsHostInSession)
                foreach (var (world, pausedBy) in Tracker.TickLeases(now))
                {
                    PublishMembership(world);
                    ResumeAfterLease(world, pausedBy, OutpostLeaseReleaseReason.Expired);
                }
            if (LocalPendingPrompt != null && now >= _promptExpiresAt)
                ClientDismissPrompt();
        }

        public static void OnSessionEnded()
        {
            Reset();
            RollbackCoSignDialog.OnSessionEnded();
        }

        /// <summary>Forgets every outpost and the local prompt; the hooks stay wired.</summary>
        public static void Reset()
        {
            Tracker.Reset();
            LastGreetedAt.Clear();
            _nextTickAt = 0.0;
            if (LocalPendingPrompt != null)
                SetLocalPrompt(null);
        }

        // ---- helpers ---------------------------------------------------------------------------

        private static bool IsLocalPlayer(string playerKey) =>
            !DedicatedServerConfig.IsDedicatedProcess
            && !string.IsNullOrEmpty(playerKey)
            && string.Equals(playerKey, PerPlayerOwnership.LocalKey, System.StringComparison.Ordinal);

        private static bool IsOnline(string playerKey) => IsPlayerOnline != null
            ? IsPlayerOnline(playerKey)
            : IsLocalPlayer(playerKey) || PlayerIdentityService.Registry.TryGetConnection(playerKey, out _);

        private static ulong? ConnectionOf(string playerKey)
        {
            if (TryResolvePlayerConnection != null)
                return TryResolvePlayerConnection(playerKey);
            return PlayerIdentityService.Registry.TryGetConnection(playerKey, out ulong connection) ? connection : (ulong?)null;
        }

        private static void ToastTo(string playerKey, string text)
        {
            if (IsLocalPlayer(playerKey))
            {
                WorldTimelineService.ShowLocalToast(text);
                return;
            }
            ulong? connection = ConnectionOf(playerKey);
            if (connection != null)
                WorldTimelineService.SendToast(connection.Value, text);
        }

        private static string WorldName(int world)
        {
            string? name = ResolveWorldName?.Invoke(world);
            return string.IsNullOrEmpty(name) ? PodMailState.WorldName(world) : name!;
        }

        private static string NameOf(string playerKey) => PerPlayerOwnership.NameOf(playerKey);

        private static void Log(string text) => DebugConsole.Log("[Outpost] " + text);

        private static bool Guard(string what, System.Action run)
        {
            try
            {
                run();
                return true;
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogWarning($"[Outpost] {what} failed: {ex.Message}");
                return false;
            }
        }
    }
}

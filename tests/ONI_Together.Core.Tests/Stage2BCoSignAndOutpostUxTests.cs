#nullable enable
using System;
using System.Collections.Generic;
using Shared.SharedUniverse;

/// <summary>
/// Protocol 41 Stage 2B: <c>/cosign</c>, <c>/rollback full</c> and <c>/outpost</c>, their Chinese texts, the Tier 3 co-sign
/// session (Shared/SharedUniverse/RollbackCoSignRules.cs) and the co-op outposts (Shared/SharedUniverse/OutpostCommandRules.cs).
/// </summary>
internal static class Stage2BCoSignAndOutpostUxTests
{
	public static readonly (string Name, System.Action Run)[] All =
	{
		("cosign cmd: yes / no / status with aliases and any case", CoSignParsesOptions),
		("cosign cmd: preview id, spaces and quotes", CoSignParsesPreviewId),
		("cosign cmd: chat needs the slash, the console does not", CoSignSlashRules),
		("cosign cmd: missing, unknown and extra words are invalid", CoSignRejectsBadInput),
		("rollback full cmd: --force / -f on either side", RollbackFullParsesForce),
		("rollback full cmd: paths, unknown flags and a missing checkpoint are refused", RollbackFullRejectsBadInput),
		("rollback full cmd: other /rollback forms pass through without an error", RollbackFullLeavesOthersAlone),
		("outpost cmd: invite with quoted names and w3 / 3", OutpostParsesInvite),
		("outpost cmd: accept / leave / status with an optional planet", OutpostParsesOthers),
		("outpost cmd: missing player, bad planet and extra words are invalid", OutpostRejectsBadInput),
		("cosign text: tier badges and descriptions", TierTexts),
		("cosign text: lost duration boundaries", LostDurationTexts),
		("cosign text: full impact summary", ImpactSummaryText),
		("cosign floor: a player is blocked and told who and which checkpoint", FloorBlocksPlayer),
		("cosign floor: the host needs --force and sees the warning", FloorHostOverride),
		("cosign floor: an offline loss without floor data counts as a violation", FloorMissingDataBlocks),
		("cosign: instant pass when nobody else online loses progress", InstantPass),
		("cosign: everyone who loses progress has to approve", ConsensusApproval),
		("cosign: one decline cancels", DeclineCancels),
		("cosign: the requester can cancel", RequesterCancels),
		("cosign: refuses strangers, wrong ids and old revisions", VoteRefusals),
		("cosign: expires after 60 s", SessionExpires),
		("cosign: a leaving requester or approver cancels", DisconnectCancels),
		("cosign: invalidation cancels, also after the last approval", InvalidationCancels),
		("cosign: one session at a time, and a new one after the end", OneSessionAtATime),
		("outpost arrival: docked visitor advice and public frontier notice", ArrivalAdvice),
		("outpost arrival: prompt for the owner, for an invitee, or for nobody", ArrivalPrompts),
		("outpost members: arriving never upgrades, accepting an invite does", InviteAcceptUpgrades),
		("outpost members: invites are checked", InviteRefusals),
		("outpost members: leaving demotes step by step", LeaveDemotes),
		("outpost lease: start, renew, hand over and texts", LeaseStartAndRenew),
		("outpost lease: ends by itself after 300 s", LeaseExpires),
		("outpost lease: ends when the pausing member disconnects", LeaseEndsOnDisconnect),
		("outpost lease: another member or the host may end it", LeaseReleasedByOthers),
		("outpost offline: only the first member back turns the freeze into a manual pause", FirstReconnectManual),
		("outpost sync: the authority's state replaces members and keeps what fits", RegisterKeepsState),
	};

	private static readonly string Alice = "guid:" + new string('a', 32);
	private static readonly string Bob = "guid:" + new string('b', 32);
	private static readonly string Carol = "guid:" + new string('c', 32);
	private static readonly string Dave = "steam:76561198000000004";

	private static void Expect(bool condition, string what)
	{
		if (!condition)
			throw new Exception(what);
	}

	private static void ExpectText(string text, params string[] parts)
	{
		foreach (string part in parts)
			Expect(text.Contains(part), $"'{part}' missing in: {text}");
	}

	private static string NameOf(string key) =>
		key == Alice ? "Alice" : key == Bob ? "Bob" : key == Carol ? "Carol" : key == Dave ? "Dave" : key;

	private static Func<string, bool> Online(params string[] keys) => key => Array.IndexOf(keys, key) >= 0;

	// ---- commands ------------------------------------------------------------------------------

	private static void ExpectCoSign(string input, CoSignCommandKind kind)
	{
		Expect(RollbackCoSignRules.LooksLikeCoSignCommand(input), $"{input}: looks like /cosign");
		var parsed = RollbackCoSignRules.ParseCoSign(input);
		Expect(parsed.Kind == kind, $"{input}: {parsed.Kind}");
		Expect(parsed.ParseError == null, $"{input}: no error ({parsed.ParseError})");
		Expect(parsed.PreviewId == null, $"{input}: no preview id");
	}

	private static void CoSignParsesOptions()
	{
		foreach (string word in new[] { "yes", "y", "agree", "approve", "同意", "YES", "Approve" })
			ExpectCoSign("/cosign " + word, CoSignCommandKind.Yes);
		foreach (string word in new[] { "no", "n", "decline", "reject", "cancel", "拒绝", "No" })
			ExpectCoSign("/cosign " + word, CoSignCommandKind.No);
		foreach (string word in new[] { "status", "s", "info", "状态", "STATUS" })
			ExpectCoSign("/cosign " + word, CoSignCommandKind.Status);
		ExpectCoSign("/CoSign yes", CoSignCommandKind.Yes);
	}

	private static void CoSignParsesPreviewId()
	{
		var parsed = RollbackCoSignRules.ParseCoSign("   /cosign \t yes    ab12cd  ");
		Expect(parsed.Kind == CoSignCommandKind.Yes && parsed.PreviewId == "ab12cd", $"spaces: {parsed.Kind} {parsed.PreviewId}");
		parsed = RollbackCoSignRules.ParseCoSign("/cosign no \"ab12cd\"");
		Expect(parsed.Kind == CoSignCommandKind.No && parsed.PreviewId == "ab12cd", $"quotes: {parsed.Kind} {parsed.PreviewId}");
	}

	private static void CoSignSlashRules()
	{
		Expect(!RollbackCoSignRules.LooksLikeCoSignCommand("cosign yes"), "chat text");
		Expect(RollbackCoSignRules.ParseCoSign("cosign yes").Kind == CoSignCommandKind.None, "chat text is no command");
		Expect(RollbackCoSignRules.ParseCoSign("cosign yes", allowMissingLeadingSlash: true).Kind == CoSignCommandKind.Yes, "console form");
		Expect(RollbackCoSignRules.ParseCoSign("/cosign yes", allowMissingLeadingSlash: true).Kind == CoSignCommandKind.Yes, "console with slash");
		foreach (string? other in new[] { null, "", "   ", "/", "/ cosign yes", "/cosigned yes", "/checkpoint" })
		{
			Expect(!RollbackCoSignRules.LooksLikeCoSignCommand(other), $"'{other}' is not /cosign");
			Expect(RollbackCoSignRules.ParseCoSign(other).Kind == CoSignCommandKind.None, $"'{other}' parses to None");
		}
	}

	private static void CoSignRejectsBadInput()
	{
		foreach (string input in new[] { "/cosign", "/cosign maybe", "/cosign yes id1 id2", "/cosign yes \"a b\"", "/cosign yes \"\"" })
		{
			var parsed = RollbackCoSignRules.ParseCoSign(input);
			Expect(parsed.Kind == CoSignCommandKind.Invalid, $"{input}: {parsed.Kind}");
			Expect(!string.IsNullOrEmpty(parsed.ParseError), $"{input}: has an error");
			Expect(parsed.UsageHint == "用法: /cosign <yes|no|status>", $"{input}: usage '{parsed.UsageHint}'");
		}
	}

	private static void RollbackFullParsesForce()
	{
		foreach (string input in new[]
		{
			"/rollback full cp_a.sav --force", "/rollback full --force cp_a.sav", "/rollback full -f cp_a.sav",
			"/rollback full cp_a.sav -F", "/ROLLBACK Full \"cp_a.sav\" --FORCE",
		})
		{
			var parsed = RollbackCoSignRules.ParseRollbackFull(input);
			Expect(parsed.IsRollbackFull && parsed.Force && parsed.CheckpointQuery == "cp_a.sav" && parsed.ParseError == null,
				$"{input}: {parsed.IsRollbackFull} {parsed.Force} '{parsed.CheckpointQuery}' {parsed.ParseError}");
		}
		var latest = RollbackCoSignRules.ParseRollbackFull("/rollback full Latest");
		Expect(latest.IsRollbackFull && !latest.Force && latest.IsLatest, "latest without force");
		Expect(RollbackCoSignRules.ParseRollbackFull("rollback full latest", allowMissingLeadingSlash: true).IsLatest, "console form");
		Expect(!RollbackCoSignRules.ParseRollbackFull("rollback full latest").IsRollbackFull, "chat needs the slash");
	}

	private static void RollbackFullRejectsBadInput()
	{
		foreach (string input in new[]
		{
			"/rollback full", "/rollback full --force", "/rollback full a.sav b.sav", "/rollback full a.sav --now",
			"/rollback full ../a.sav", "/rollback full sub/a.sav", "/rollback full sub\\a.sav", "/rollback full a..sav", "/rollback full C:a.sav",
		})
		{
			Expect(RollbackCoSignRules.LooksLikeRollbackFullCommand(input), $"{input}: is /rollback full");
			var parsed = RollbackCoSignRules.ParseRollbackFull(input);
			Expect(parsed.IsRollbackFull && !string.IsNullOrEmpty(parsed.ParseError), $"{input}: has an error");
			Expect(parsed.CheckpointQuery.Length == 0, $"{input}: no checkpoint ({parsed.CheckpointQuery})");
			ExpectText(parsed.UsageHint, "/rollback full", "--force");
		}
	}

	private static void RollbackFullLeavesOthersAlone()
	{
		foreach (string input in new[] { "/rollback", "/rollback list", "/rollback w0 cp.sav", "/rollback 3 latest", "/rollbackfull x", "hello" })
		{
			Expect(!RollbackCoSignRules.LooksLikeRollbackFullCommand(input), $"{input}: not /rollback full");
			var parsed = RollbackCoSignRules.ParseRollbackFull(input);
			Expect(!parsed.IsRollbackFull && parsed.ParseError == null, $"{input}: passes through ({parsed.ParseError})");
		}
	}

	private static void OutpostParsesInvite()
	{
		var parsed = OutpostCommandRules.Parse("/outpost invite \"Player One\" w3");
		Expect(parsed.Kind == OutpostCommandKind.Invite && parsed.TargetPlayer == "Player One" && parsed.WorldId == 3, $"quoted: {parsed.TargetPlayer} {parsed.WorldId}");
		parsed = OutpostCommandRules.Parse("/outpost invite “玩家 一” 12");
		Expect(parsed.Kind == OutpostCommandKind.Invite && parsed.TargetPlayer == "玩家 一" && parsed.WorldId == 12, $"Chinese quotes: {parsed.TargetPlayer} {parsed.WorldId}");
		parsed = OutpostCommandRules.Parse("/OUTPOST Invite Bob");
		Expect(parsed.Kind == OutpostCommandKind.Invite && parsed.TargetPlayer == "Bob" && parsed.WorldId == null, "no planet");
		Expect(OutpostCommandRules.Parse("outpost invite Bob", allowMissingLeadingSlash: true).Kind == OutpostCommandKind.Invite, "console form");
		Expect(OutpostCommandRules.Parse("outpost invite Bob").Kind == OutpostCommandKind.None, "chat needs the slash");
	}

	private static void OutpostParsesOthers()
	{
		foreach (var (word, kind) in new[] { ("accept", OutpostCommandKind.Accept), ("leave", OutpostCommandKind.Leave), ("status", OutpostCommandKind.Status) })
		{
			var bare = OutpostCommandRules.Parse("/outpost " + word);
			Expect(bare.Kind == kind && bare.WorldId == null && bare.ParseError == null, $"{word}: {bare.Kind} {bare.WorldId}");
			Expect(OutpostCommandRules.Parse($"/outpost {word} w0").WorldId == 0, $"{word} w0");
			Expect(OutpostCommandRules.Parse($"/outpost {word} W7").WorldId == 7, $"{word} W7");
			Expect(OutpostCommandRules.Parse($"/outpost {word} 254").WorldId == 254, $"{word} 254");
		}
	}

	private static void OutpostRejectsBadInput()
	{
		foreach (string input in new[]
		{
			"/outpost", "/outpost join", "/outpost invite", "/outpost invite \"\"", "/outpost invite Bob planet", "/outpost invite Bob w3 w4",
			"/outpost accept w", "/outpost accept -1", "/outpost leave w255", "/outpost leave 99999999999", "/outpost status w3 w4",
		})
		{
			var parsed = OutpostCommandRules.Parse(input);
			Expect(parsed.Kind == OutpostCommandKind.Invalid, $"{input}: {parsed.Kind}");
			Expect(!string.IsNullOrEmpty(parsed.ParseError), $"{input}: has an error");
			ExpectText(parsed.UsageHint, "用法: /outpost");
			Expect(parsed.WorldId == null, $"{input}: no planet");
		}
		Expect(!OutpostCommandRules.LooksLikeOutpostCommand("/outposts status"), "/outposts is another command");
	}

	// ---- co-sign texts ---------------------------------------------------------------------------

	private static void TierTexts()
	{
		Expect(RollbackCoSignRules.FormatTierBadge(RollbackUiTier.Tier1Hot) == "【Tier 1 · 无缝热回档】", "tier 1 hot");
		Expect(RollbackCoSignRules.FormatTierBadge(RollbackUiTier.Tier1Cold) == "【Tier 1 · 单星冷回档】", "tier 1 cold");
		Expect(RollbackCoSignRules.FormatTierBadge(RollbackUiTier.Tier2RocketCluster) == "【Tier 2 · 单主火箭簇回档】", "tier 2");
		Expect(RollbackCoSignRules.FormatTierBadge(RollbackUiTier.Tier3FullUniverse) == "【Tier 3 · 全宇宙联签回档】", "tier 3");
		Expect(RollbackCoSignRules.FormatTierBadge(RollbackUiTier.Blocked) == "【已拦截 · 无法回档】", "blocked");
		var seen = new HashSet<string>();
		foreach (RollbackUiTier tier in Enum.GetValues(typeof(RollbackUiTier)))
			Expect(seen.Add(RollbackCoSignRules.FormatTierDescription(tier)), $"{tier}: own description");
		ExpectText(RollbackCoSignRules.FormatTierDescription(RollbackUiTier.Tier3FullUniverse), "同意", "火箭内舱", "自毁");
	}

	private static void LostDurationTexts()
	{
		foreach (double none in new[] { 0.0, -5.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
			Expect(RollbackCoSignRules.FormatLostDuration(none) == "无模拟进度损失", $"{none}");
		foreach (var (seconds, text) in new[]
		{
			(0.2, "1 秒"), (45.9, "45 秒"), (59.99, "59 秒"), (60.0, "1 分 00 秒"), (125.0, "2 分 05 秒"), (599.0, "9 分 59 秒"),
			(600.0, "1 周期 00% (10 分 00 秒)"), (930.0, "1 周期 55% (15 分 30 秒)"), (6060.0, "10 周期 10% (101 分 00 秒)"),
		})
			Expect(RollbackCoSignRules.FormatLostDuration(seconds) == text, $"{seconds}: {RollbackCoSignRules.FormatLostDuration(seconds)}");
	}

	private static CoSignUxPlayerImpact Impact(string key, double lost, bool online = true, string? world = null)
	{
		var impact = new CoSignUxPlayerImpact { Key = key, DisplayName = NameOf(key), IsOnline = online, LostActiveSeconds = lost };
		if (world != null)
			impact.AffectedWorldNames.Add(world);
		return impact;
	}

	private static void ImpactSummaryText()
	{
		var tracker = new CoSignSessionTracker();
		Start(tracker, Alice, new[] { Impact(Alice, 700, world: "甲星"), Impact(Bob, 125, world: "乙星"), Impact(Carol, 0), Impact(Dave, 0, online: false) });
		tracker.AttachContext("误拆了反应堆", new[] { "甲星", "丙星" });
		var preview = tracker.GetCurrentPreviewSnapshot(110.0)!;
		string text = RollbackCoSignRules.FormatImpactSummary(preview);
		ExpectText(text, "【Tier 3 · 全宇宙联签回档】", "第 12 周期", "发起人：Alice", "原因：误拆了反应堆", "影响星球：甲星、乙星、丙星",
			"Alice（甲星）：1 周期 16% (11 分 40 秒) · 已同意", "Bob（乙星）：2 分 05 秒 · 待确认", "Carol：无模拟进度损失 · 无损失免签",
			"Dave：无模拟进度损失 · 离线保护", "剩余确认时间：50 秒", "/cosign yes");
		Expect(!text.Contains("警告"), "no floor, no warning");
		ExpectText(RollbackCoSignRules.FormatCoSignProgress(preview), "0/1", "待确认：Bob", "50 秒");
	}

	// ---- co-sign session ---------------------------------------------------------------------------

	private const double T0 = 100.0;

	private sealed class StartResult
	{
		public bool Started;
		public bool Instant;
		public CoSignPreviewSummary? Preview;
		public CoSignStatusUpdate Status = new CoSignStatusUpdate();
		public string Message = string.Empty;
	}

	private static StartResult Start(CoSignSessionTracker tracker, string requester, CoSignUxPlayerImpact[] impacts,
		bool isHost = false, bool force = false, CoSignOfflineFloorDetail? floor = null, double now = T0, int revision = 7)
	{
		var result = new StartResult();
		result.Started = tracker.TryStartSession("ab12cd", revision, "cp_12.sav", "第 12 周期", requester, NameOf(requester), isHost, force, impacts, floor,
			now, CoSignSessionTracker.DefaultTimeoutSeconds, out result.Preview, out result.Status, out result.Instant, out result.Message);
		return result;
	}

	private static bool Vote(CoSignSessionTracker tracker, string voter, CoSignVoteDecision decision, out CoSignStatusUpdate status, out bool ready, out string reply,
		double now = T0 + 5, string? previewId = null, int? revision = null) =>
		tracker.TryRecordVote(voter, NameOf(voter), previewId, revision, decision, now, out status, out ready, out reply);

	private static CoSignOfflineFloorDetail BelowFloorOf(params string[] names) => new CoSignOfflineFloorDetail
	{
		HasViolation = true,
		ProtectedPlayerNames = new List<string>(names),
		EarliestSafeCheckpointFileName = "cp_15.sav",
		EarliestSafeCheckpointLabel = "第 15 周期",
	};

	private static void FloorBlocksPlayer()
	{
		var tracker = new CoSignSessionTracker();
		foreach (bool force in new[] { false, true })
		{
			var start = Start(tracker, Alice, new[] { Impact(Alice, 700), Impact(Dave, 300, online: false) }, force: force, floor: BelowFloorOf("Dave"));
			Expect(!start.Started && !start.Instant && !tracker.IsActive, $"force={force}: not started");
			Expect(start.Status.Phase == CoSignSessionPhase.BlockedByOfflineFloor, $"force={force}: {start.Status.Phase}");
			ExpectText(start.Message, "离线", "「Dave」", "零进度损失", "第 15 周期", "cp_15.sav", "--force");
			Expect(start.Preview != null && start.Preview.Tier == RollbackUiTier.Blocked && !start.Preview.HostEmergencyOverride, "blocked preview");
			ExpectText(RollbackCoSignRules.FormatImpactSummary(start.Preview!), "【已拦截 · 无法回档】", "【离线保护】");
		}
	}

	private static void FloorHostOverride()
	{
		var tracker = new CoSignSessionTracker();
		var impacts = new[] { Impact(Alice, 700), Impact(Bob, 60), Impact(Carol, 0, online: false), Impact(Dave, 300, online: false) };
		var asked = Start(tracker, Alice, impacts, isHost: true, floor: BelowFloorOf("Dave"));
		Expect(!asked.Started && !tracker.IsActive && asked.Status.Phase == CoSignSessionPhase.BlockedByOfflineFloor, "without --force: refused");
		ExpectText(asked.Message, "【房主紧急越权警告】", "「Dave」", "Pre-SL 备份", "/rollback full cp_12.sav --force");

		var forced = Start(tracker, Alice, impacts, isHost: true, force: true, floor: BelowFloorOf("Dave"));
		Expect(forced.Started && !forced.Instant && forced.Preview!.HostEmergencyOverride, "with --force: started, Bob still signs");
		Expect(tracker.HostEmergencyOverride && tracker.RequiredCount == 1, $"one approver ({tracker.RequiredCount})");
		ExpectText(forced.Message, "【房主紧急越权警告】", "「Dave」", "Pre-SL 备份");
		string summary = RollbackCoSignRules.FormatImpactSummary(forced.Preview!);
		ExpectText(summary, "发起人：Alice（房主）", "【房主紧急越权警告】", "Carol：无模拟进度损失 · 离线保护", "Dave：5 分 00 秒 · 离线，将被越权回档");
	}

	private static void FloorMissingDataBlocks()
	{
		var tracker = new CoSignSessionTracker();
		var impacts = new[] { Impact(Alice, 700), Impact(Dave, 300, online: false) };
		var start = Start(tracker, Alice, impacts);
		Expect(!start.Started && start.Status.Phase == CoSignSessionPhase.BlockedByOfflineFloor, "no floor data: blocked");
		ExpectText(start.Message, "「Dave」", "没有可用的安全检查点");
		Expect(Start(tracker, Alice, impacts, floor: new CoSignOfflineFloorDetail()).Instant, "the planner cleared the floor: offline players do not sign");
	}

	private static void InstantPass()
	{
		var tracker = new CoSignSessionTracker();
		var start = Start(tracker, Alice, new[] { Impact(Alice, 700), Impact(Bob, 0), Impact(Carol, 0, online: false) });
		Expect(start.Started && start.Instant && tracker.Phase == CoSignSessionPhase.Approved, $"approved at once ({tracker.Phase})");
		ExpectText(start.Message, "【免联签】", "Alice", "第 12 周期");
		Expect(tracker.MarkExecuting().Phase == CoSignSessionPhase.Executing, "executing");
		var done = tracker.MarkCompleted(string.Empty);
		Expect(done.Phase == CoSignSessionPhase.Completed && !tracker.IsActive, "completed");
		ExpectText(RollbackCoSignRules.FormatSessionOutcome(done), "第 12 周期", "重载");
		Expect(tracker.GetCurrentPreviewSnapshot(T0) == null, "no preview after the end");
	}

	private static void ConsensusApproval()
	{
		var tracker = new CoSignSessionTracker();
		var start = Start(tracker, Alice, new[] { Impact(Alice, 700), Impact(Bob, 60), Impact(Carol, 0.5), Impact(Dave, 0) });
		Expect(start.Started && !start.Instant && start.Status.RequiredCount == 2, $"Bob and Carol sign ({start.Status.RequiredCount})");

		Expect(Vote(tracker, Bob, CoSignVoteDecision.Approve, out var status, out bool ready, out _, previewId: "AB12CD", revision: 7), "Bob approves");
		Expect(!ready && status.ApprovedCount == 1 && string.Join(",", status.PendingNames) == "Carol", $"waits for {string.Join(",", status.PendingNames)}");
		Expect(Vote(tracker, Bob, CoSignVoteDecision.Approve, out status, out ready, out string reply), "Bob again is fine");
		Expect(!ready && status.ApprovedCount == 1, "a second vote does not count twice");
		ExpectText(reply, "已经同意");
		Expect(Vote(tracker, Alice, CoSignVoteDecision.Approve, out _, out ready, out _) && !ready, "the requester already agreed");

		Expect(Vote(tracker, Carol, CoSignVoteDecision.Approve, out status, out ready, out _) && ready, "Carol completes it");
		Expect(status.Phase == CoSignSessionPhase.Approved && status.PendingNames.Count == 0, $"{status.Phase}");
		Expect(!Vote(tracker, Carol, CoSignVoteDecision.Approve, out _, out ready, out _) && !ready, "ready only once");
	}

	private static void DeclineCancels()
	{
		var tracker = new CoSignSessionTracker();
		Start(tracker, Alice, new[] { Impact(Alice, 700), Impact(Bob, 60), Impact(Carol, 60) });
		Vote(tracker, Carol, CoSignVoteDecision.Approve, out _, out _, out _);
		Expect(Vote(tracker, Bob, CoSignVoteDecision.Decline, out var status, out bool ready, out _) && !ready, "Bob declines");
		Expect(status.Phase == CoSignSessionPhase.Declined && !tracker.IsActive, $"{status.Phase}");
		ExpectText(RollbackCoSignRules.FormatSessionOutcome(status), "【回档已取消】", "Bob");
		Expect(!Vote(tracker, Bob, CoSignVoteDecision.Approve, out _, out _, out string reply), "too late to change");
		ExpectText(reply, "当前没有");
	}

	private static void RequesterCancels()
	{
		var tracker = new CoSignSessionTracker();
		Start(tracker, Alice, new[] { Impact(Alice, 700), Impact(Bob, 60) });
		Expect(Vote(tracker, Alice, CoSignVoteDecision.Decline, out var status, out _, out _), "Alice cancels");
		Expect(status.Phase == CoSignSessionPhase.Cancelled && !tracker.IsActive, $"{status.Phase}");
		ExpectText(RollbackCoSignRules.FormatSessionOutcome(status), "发起人 Alice");
	}

	private static void VoteRefusals()
	{
		var tracker = new CoSignSessionTracker();
		Expect(!Vote(tracker, Bob, CoSignVoteDecision.Approve, out _, out _, out string reply), "no session");
		ExpectText(reply, "当前没有");
		Start(tracker, Alice, new[] { Impact(Alice, 700), Impact(Bob, 60), Impact(Carol, 0), Impact(Dave, 0, online: false) });
		Expect(!Vote(tracker, Carol, CoSignVoteDecision.Decline, out _, out _, out reply), "Carol loses nothing: no veto");
		ExpectText(reply, "不需要联签");
		Expect(!Vote(tracker, Dave, CoSignVoteDecision.Decline, out _, out _, out _), "Dave was offline");
		Expect(!Vote(tracker, "", CoSignVoteDecision.Approve, out _, out _, out reply), "no identity");
		ExpectText(reply, "身份");
		Expect(!Vote(tracker, Bob, CoSignVoteDecision.Approve, out _, out _, out reply, previewId: "zz"), "another preview");
		ExpectText(reply, "编号");
		Expect(!Vote(tracker, Bob, CoSignVoteDecision.Approve, out _, out _, out reply, revision: 6), "an older plan");
		ExpectText(reply, "已更新");
		Expect(tracker.Phase == CoSignSessionPhase.AwaitingApprovals && tracker.ApprovedCount == 0, "nothing counted");
	}

	private static void SessionExpires()
	{
		var tracker = new CoSignSessionTracker();
		Start(tracker, Alice, new[] { Impact(Alice, 700), Impact(Bob, 60) });
		Expect(!tracker.Tick(T0 + 59.9, out var expired) && expired == null, "59.9 s: still open");
		Expect(tracker.Tick(T0 + 60.0, out expired) && expired!.Phase == CoSignSessionPhase.Expired, "60 s: expired");
		ExpectText(RollbackCoSignRules.FormatSessionOutcome(expired!), "已失效", "Bob");
		Expect(!tracker.Tick(T0 + 61.0, out expired) && expired == null, "announced once");

		Start(tracker, Alice, new[] { Impact(Alice, 700), Impact(Bob, 60) });
		Expect(!Vote(tracker, Bob, CoSignVoteDecision.Approve, out var status, out bool ready, out _, now: T0 + 60.0), "a late vote");
		Expect(!ready && status.Phase == CoSignSessionPhase.Expired, $"expires instead of passing ({status.Phase})");
	}

	private static void DisconnectCancels()
	{
		var impacts = new[] { Impact(Alice, 700), Impact(Bob, 60), Impact(Carol, 60), Impact(Dave, 0) };
		foreach (string leaver in new[] { Alice, Bob, Carol })
		{
			var tracker = new CoSignSessionTracker();
			Start(tracker, Alice, impacts);
			Vote(tracker, Carol, CoSignVoteDecision.Approve, out _, out _, out _);
			Expect(tracker.OnPlayerDisconnected(leaver, NameOf(leaver), out var cancelled) && cancelled!.Phase == CoSignSessionPhase.Cancelled, $"{NameOf(leaver)} leaves: cancelled");
			ExpectText(RollbackCoSignRules.FormatSessionOutcome(cancelled!), NameOf(leaver), "离线");
			Expect(!tracker.IsActive, "a new session may start");
		}
		var other = new CoSignSessionTracker();
		Start(other, Alice, impacts);
		Expect(!other.OnPlayerDisconnected(Dave, "Dave", out var none) && none == null && other.IsActive, "Dave has nothing to sign");
	}

	private static void InvalidationCancels()
	{
		var tracker = new CoSignSessionTracker();
		Expect(!tracker.Invalidate("x", out _), "nothing to cancel");
		Start(tracker, Alice, new[] { Impact(Alice, 700), Impact(Bob, 60) });
		Expect(tracker.Invalidate("火箭内舱有变化。", out var cancelled) && cancelled!.Phase == CoSignSessionPhase.Cancelled, "while signing");
		ExpectText(RollbackCoSignRules.FormatSessionOutcome(cancelled!), "【回档已取消】", "火箭内舱有变化。");

		Expect(Start(tracker, Alice, new[] { Impact(Alice, 700) }).Instant, "approved at once");
		Expect(tracker.Invalidate("", out cancelled) && !tracker.IsActive, "approved but not running yet");
		Start(tracker, Alice, new[] { Impact(Alice, 700) });
		tracker.MarkExecuting();
		Expect(!tracker.Invalidate("x", out _), "too late once it runs");
		var failed = tracker.MarkFailed("磁盘已满");
		Expect(failed.Phase == CoSignSessionPhase.Failed && !tracker.IsActive, "failed");
		ExpectText(RollbackCoSignRules.FormatSessionOutcome(failed), "【回档失败】", "磁盘已满");
	}

	private static void OneSessionAtATime()
	{
		var tracker = new CoSignSessionTracker();
		var impacts = new[] { Impact(Alice, 700), Impact(Bob, 60) };
		Start(tracker, Alice, impacts);
		var second = Start(tracker, Bob, impacts, now: T0 + 10);
		Expect(!second.Started && tracker.RequesterKey == Alice, "the first one goes on");
		ExpectText(second.Message, "/cosign status");
		Expect(Start(tracker, Bob, impacts, now: T0 + 60).Started && tracker.RequesterKey == Bob, "a lapsed one makes room");
		tracker.Reset();
		Expect(tracker.Phase == CoSignSessionPhase.Idle && tracker.PreviewId.Length == 0, "reset");
		Expect(!tracker.TryStartSession("", 0, "cp.sav", "", Alice, "Alice", false, false, impacts, null, T0, 60, out _, out _, out _, out _), "no id: refused");
	}

	// ---- outposts ----------------------------------------------------------------------------------

	private const int C = 5;

	private static OutpostCoOpTracker Exclusive()
	{
		var tracker = new OutpostCoOpTracker();
		tracker.RegisterWorld(C, OutpostUxMode.ExclusiveOutpost, Alice);
		return tracker;
	}

	private static OutpostCoOpTracker CoOp(params string[] members)
	{
		var tracker = new OutpostCoOpTracker();
		tracker.RegisterWorld(C, OutpostUxMode.CoOpOutpost, members[0], members);
		return tracker;
	}

	private static OutpostUxMode ModeOf(OutpostCoOpTracker tracker)
	{
		Expect(tracker.TryGetMode(C, out var mode), "registered");
		return mode;
	}

	private static bool Arrive(OutpostCoOpTracker tracker, string visitor, Func<string, bool> isOnline, out OutpostArrivalPrompt? prompt, out string? advice, bool disembarked = false) =>
		tracker.TryBuildArrivalPrompt(C, "丙星", visitor, NameOf(visitor), disembarked, NameOf, isOnline, out prompt, out advice);

	private static void ArrivalAdvice()
	{
		string docked = OutpostCommandRules.FormatDockedVisitorAdvisory("Bob", "乙星", "Alice", isDisembarked: false);
		string onFoot = OutpostCommandRules.FormatDockedVisitorAdvisory("Bob", "乙星", "Alice", isDisembarked: true);
		foreach (string text in new[] { docked, onFoot })
			ExpectText(text, "Bob", "「乙星」", "主人：Alice", "运行与暂停", "你离线后该星球不会冻结", "召回船员");
		ExpectText(docked, "火箭已停靠");
		ExpectText(onFoot, "复制人已在");
		ExpectText(OutpostCommandRules.FormatPublicFrontierArrivalNotice("丙星"), "「丙星」", "没有主人", "认领");

		var tracker = new OutpostCoOpTracker();
		Expect(!Arrive(tracker, Bob, Online(Alice, Bob), out _, out string? advice) && advice == null, "not an outpost: nothing");
		tracker.RegisterWorld(C, OutpostUxMode.PublicFrontier, null);
		Expect(!Arrive(tracker, Bob, Online(Alice, Bob), out _, out advice), "public: no prompt");
		ExpectText(advice!, "无主公地");
	}

	private static void ArrivalPrompts()
	{
		var tracker = Exclusive();
		Expect(Arrive(tracker, Bob, Online(Alice, Bob), out var prompt, out string? advice, disembarked: true), "owner online: prompt");
		Expect(prompt!.Kind == OutpostArrivalPromptKind.OwnerInviteVisitor && prompt.RecipientKey == Alice && prompt.VisitorKey == Bob && prompt.WorldId == C, "for the owner");
		ExpectText(OutpostCommandRules.FormatArrivalPromptTitle(prompt), "Bob", "「丙星」", "共管");
		ExpectText(OutpostCommandRules.FormatArrivalPromptBody(prompt), "Bob", "多人共管哨站", "你仍是主人", "5 分钟", "所有权不变");
		Expect(OutpostCommandRules.FormatPromptCommand(prompt) == "/outpost invite \"Bob\" w5", OutpostCommandRules.FormatPromptCommand(prompt));
		ExpectText(advice!, "主人：Alice");

		Expect(!Arrive(tracker, Bob, Online(Bob), out prompt, out advice) && prompt == null && advice != null, "owner offline: advice only");
		Expect(!Arrive(tracker, "conn:9", Online(Alice, "conn:9"), out prompt, out _), "a session-only key cannot join");
		Expect(!Arrive(tracker, Alice, Online(Alice), out prompt, out advice) && advice == null, "the owner needs no advice");

		Expect(tracker.TryInvite(C, Alice, Bob, false, out string error), error);
		Expect(Arrive(tracker, Bob, Online(Bob), out prompt, out _), "already invited: prompt");
		Expect(prompt!.Kind == OutpostArrivalPromptKind.VisitorAcceptInvite && prompt.RecipientKey == Bob, "for the visitor");
		ExpectText(OutpostCommandRules.FormatArrivalPromptTitle(prompt), "Alice 邀请你共管", "「丙星」");
		ExpectText(OutpostCommandRules.FormatArrivalPromptBody(prompt), "接受后", "Alice 仍是主人");
		Expect(OutpostCommandRules.FormatPromptCommand(prompt) == "/outpost accept w5", OutpostCommandRules.FormatPromptCommand(prompt));
	}

	private static void InviteAcceptUpgrades()
	{
		var tracker = Exclusive();
		for (int i = 0; i < 3; i++)
			Arrive(tracker, Bob, Online(Alice, Bob), out _, out _);
		Expect(ModeOf(tracker) == OutpostUxMode.ExclusiveOutpost && !tracker.IsMember(C, Bob), "arriving changes nothing");
		Expect(tracker.TryInvite(C, Alice, Bob, false, out string error), error);
		Expect(ModeOf(tracker) == OutpostUxMode.ExclusiveOutpost && tracker.HasPendingInvite(C, Bob), "an invite alone changes nothing");
		int before = tracker.BuildStatus(C, "丙星", NameOf, 0)!.MembershipRevision;

		Expect(tracker.TryAccept(C, Bob, out bool upgraded, out error) && upgraded, "Bob accepts: upgraded");
		var status = tracker.BuildStatus(C, "丙星", NameOf, 0)!;
		Expect(status.Mode == OutpostUxMode.CoOpOutpost && status.PrimaryOwnerKey == Alice, "Alice stays the owner");
		Expect(string.Join(",", status.MemberNames) == "Alice,Bob" && status.PendingInviteKeys.Count == 0, string.Join(",", status.MemberNames));
		Expect(status.MembershipRevision > before, "revision goes up");
		ExpectText(OutpostCommandRules.FormatOutpostStatus(status), "「丙星」（w5）多人共管哨站", "主人：Alice", "共管成员：Alice、Bob", "全员离线才冻结");

		Expect(tracker.TryInvite(C, Bob, Carol, false, out error), "a member may invite too: " + error);
		ExpectText(OutpostCommandRules.FormatOutpostStatus(tracker.BuildStatus(C, "丙星", NameOf, 0)!), "等待接受邀请：Carol");
		Expect(tracker.TryAccept(C, Carol, out upgraded, out _) && !upgraded, "already co-op: joins without an upgrade");
		Expect(OutpostCommandRules.FormatModeLabel(OutpostUxMode.PublicFrontier) == "无主公地"
			&& OutpostCommandRules.FormatModeLabel(OutpostUxMode.ExclusiveOutpost) == "独占哨站"
			&& OutpostCommandRules.FormatModeLabel(OutpostUxMode.CoOpOutpost) == "多人共管哨站", "mode labels");
	}

	private static void InviteRefusals()
	{
		var tracker = Exclusive();
		Expect(!tracker.TryInvite(99, Alice, Bob, false, out string error) && error.Length > 0, "unknown planet");
		Expect(!tracker.TryInvite(C, Carol, Bob, false, out error) && error.Length > 0, "a stranger may not invite");
		Expect(tracker.TryInvite(C, Carol, Bob, true, out error), "the host may: " + error);
		Expect(tracker.TryInvite(C, Alice, Bob, false, out _) && tracker.InvitesOf(Bob).Count == 1, "inviting twice is one invite");
		Expect(!tracker.TryInvite(C, Alice, "conn:9", false, out error) && error.Length > 0, "a session-only key");
		Expect(!tracker.TryInvite(C, Alice, Alice, false, out error) && error.Length > 0, "already a member");
		Expect(!tracker.TryAccept(C, Carol, out _, out error) && error.Length > 0, "Carol was not invited");
		tracker.RegisterWorld(C + 1, OutpostUxMode.PublicFrontier, null);
		Expect(!tracker.TryInvite(C + 1, Alice, Bob, true, out error), "nobody owns it yet");
		ExpectText(error, "没有主人");
	}

	private static void LeaveDemotes()
	{
		var tracker = CoOp(Alice, Bob, Carol);
		Expect(!tracker.TryLeave(C, Dave, out _, out _, out string error) && error.Length > 0, "not a member");
		Expect(tracker.TryLeave(C, Alice, out var mode, out bool leaseReleased, out _) && mode == OutpostUxMode.CoOpOutpost && !leaseReleased, "two left: still co-op");
		Expect(tracker.BuildStatus(C, "丙星", NameOf, 0)!.PrimaryOwnerKey == Bob, "the next member owns it");

		Expect(tracker.TryStartManualPauseLease(C, Carol, T0, 300, out _, out _), "Carol pauses");
		Expect(tracker.TryLeave(C, Carol, out mode, out leaseReleased, out _) && mode == OutpostUxMode.ExclusiveOutpost && leaseReleased, "one left: exclusive, her pause ends");
		Expect(tracker.IsMember(C, Bob), "Bob keeps it");
		Expect(tracker.TryLeave(C, Bob, out mode, out _, out _) && mode == OutpostUxMode.PublicFrontier && ModeOf(tracker) == mode, "nobody left: public");
		Expect(tracker.WorldsOf(Bob).Count == 0, "no owner");
	}

	private static void LeaseStartAndRenew()
	{
		Expect(OutpostCommandRules.DefaultManualPauseLeaseSeconds == 300.0, "five minutes");
		foreach (var (seconds, text) in new[] { (300.0, "5 分钟"), (299.2, "5 分钟"), (270.0, "4 分 30 秒"), (65.0, "1 分 05 秒"), (12.0, "12 秒"), (0.0, "已到期"), (-1.0, "已到期"), (double.NaN, "已到期") })
			Expect(OutpostCommandRules.FormatLeaseDuration(seconds) == text, $"{seconds}: {OutpostCommandRules.FormatLeaseDuration(seconds)}");

		Expect(!Exclusive().TryStartManualPauseLease(C, Alice, T0, 300, out var lease, out string error) && lease == null && error.Length > 0, "exclusive: no lease");
		var tracker = CoOp(Alice, Bob);
		Expect(!tracker.TryStartManualPauseLease(C, Carol, T0, 300, out _, out _), "not a member");
		Expect(tracker.TryStartManualPauseLease(C, Alice, T0, 300, out lease, out _) && lease!.RemainingSeconds == 300 && !lease.IsRenewal, "Alice pauses");

		var status = tracker.BuildStatus(C, "丙星", NameOf, T0 + 30)!;
		Expect(status.PauseLease != null && status.PauseLease.ActorKey == Alice, "lease in the status");
		ExpectText(OutpostCommandRules.FormatPauseLeaseStatus(status.PauseLease!), "「丙星」", "Alice", "4 分 30 秒", "自动恢复", "任意成员");
		ExpectText(OutpostCommandRules.FormatOutpostStatus(status), "4 分 30 秒");

		Expect(tracker.TryStartManualPauseLease(C, Alice, T0 + 200, double.NaN, out lease, out _) && lease!.IsRenewal, "Alice renews");
		Expect(tracker.TickLeases(T0 + 499).Count == 0, "renewed: runs until 500 s");
		Expect(tracker.TryStartManualPauseLease(C, Bob, T0 + 499, 300, out lease, out _) && !lease!.IsRenewal, "Bob takes over");
		Expect(tracker.OnPlayerDisconnected(Alice, Online(Bob)).Count == 0, "Alice no longer holds it");
	}

	private static void LeaseExpires()
	{
		var tracker = CoOp(Alice, Bob);
		tracker.TryStartManualPauseLease(C, Alice, T0, OutpostCommandRules.DefaultManualPauseLeaseSeconds, out _, out _);
		Expect(tracker.TickLeases(T0 + 299.9).Count == 0, "299.9 s: still paused");
		var expired = tracker.TickLeases(T0 + 300.0);
		Expect(expired.Count == 1 && expired[0].WorldId == C && expired[0].PreviousActorKey == Alice, "300 s: expired");
		Expect(tracker.TickLeases(T0 + 301.0).Count == 0, "reported once");
		ExpectText(OutpostCommandRules.FormatPauseLeaseReleased("丙星", "Alice", OutpostLeaseReleaseReason.Expired), "「丙星」", "Alice", "5 分钟", "到期");
		var seen = new HashSet<string>();
		foreach (OutpostLeaseReleaseReason reason in Enum.GetValues(typeof(OutpostLeaseReleaseReason)))
			Expect(seen.Add(OutpostCommandRules.FormatPauseLeaseReleased("丙星", "Alice", reason)), $"{reason}: own notice");
	}

	private static void LeaseEndsOnDisconnect()
	{
		var tracker = CoOp(Alice, Bob);
		tracker.TryStartManualPauseLease(C, Alice, T0, 300, out _, out _);
		Expect(tracker.OnPlayerDisconnected(Bob, Online(Alice, Bob)).Count == 0, "Bob leaves: the pause of Alice stays");
		// The registry may still list the leaver.
		var changes = tracker.OnPlayerDisconnected(Alice, Online(Alice, Bob));
		Expect(changes.Count == 1 && changes[0] == (C, true, false), $"released at once ({changes.Count})");
		Expect(tracker.TickLeases(T0 + 1000).Count == 0, "no lease left");
		ExpectText(OutpostCommandRules.FormatPauseLeaseReleased("丙星", "Alice", OutpostLeaseReleaseReason.ActorDisconnected), "Alice 已离线", "自动解除");

		tracker.TryStartManualPauseLease(C, Alice, T0, 300, out _, out _);
		changes = tracker.OnPlayerDisconnected(Alice, Online());
		Expect(changes.Count == 1 && changes[0] == (C, false, true), "nobody else online: the freeze replaces the pause");
		Expect(tracker.TickLeases(T0 + 1000).Count == 0, "the old lease cannot thaw it");
	}

	private static void LeaseReleasedByOthers()
	{
		var tracker = CoOp(Alice, Bob);
		Expect(!tracker.TryReleaseManualPauseLease(C, Bob, false, OutpostLeaseReleaseReason.ManualResume, out _, out string error) && error.Length > 0, "nothing to release");
		tracker.TryStartManualPauseLease(C, Alice, T0, 300, out _, out _);
		Expect(!tracker.TryReleaseManualPauseLease(C, Carol, false, OutpostLeaseReleaseReason.ManualResume, out _, out _), "a stranger may not");
		Expect(tracker.TryReleaseManualPauseLease(C, Bob, false, OutpostLeaseReleaseReason.ManualResume, out string? pausedBy, out _) && pausedBy == Alice, "Bob may");
		tracker.TryStartManualPauseLease(C, Alice, T0, 300, out _, out _);
		Expect(tracker.TryReleaseManualPauseLease(C, Carol, true, OutpostLeaseReleaseReason.HostOverride, out pausedBy, out _) && pausedBy == Alice, "the host may");
		Expect(tracker.TickLeases(T0 + 1000).Count == 0, "no lease left");
	}

	private static void FirstReconnectManual()
	{
		var tracker = CoOp(Alice, Bob);
		Expect(tracker.OnPlayerDisconnected(Alice, Online(Bob)).Count == 0 && !tracker.IsAllMembersOffline(C), "Bob keeps it running");
		Expect(tracker.OnPlayerReconnected(Alice).Count == 0, "it never froze: nothing to do");
		tracker.OnPlayerDisconnected(Alice, Online(Bob));
		var changes = tracker.OnPlayerDisconnected(Bob, Online(Carol));
		Expect(changes.Count == 1 && changes[0] == (C, false, true) && tracker.IsAllMembersOffline(C), "all members offline: frozen");
		ExpectText(OutpostCommandRules.FormatOutpostStatus(tracker.BuildStatus(C, "丙星", NameOf, 0)!), "全员离线，已冻结");
		Expect(!tracker.TryMarkAllMembersOffline(C, Online()), "already frozen");

		Expect(tracker.OnPlayerReconnected(Carol).Count == 0, "Carol is no member");
		var thawed = tracker.OnPlayerReconnected(Bob);
		Expect(thawed.Count == 1 && thawed[0] == C && !tracker.IsAllMembersOffline(C), "Bob is the first one back");
		Expect(tracker.OnPlayerReconnected(Alice).Count == 0, "Alice is the second: not again");
		ExpectText(OutpostCommandRules.FormatFirstReconnectManualToast("丙星", "Bob"), "Bob", "「丙星」", "手动暂停", "空格键", "Space");
	}

	private static void RegisterKeepsState()
	{
		var tracker = CoOp(Alice, Bob);
		tracker.TryStartManualPauseLease(C, Bob, T0, 300, out _, out _);
		tracker.TryInvite(C, Alice, Carol, false, out _);
		Expect(!tracker.RegisterWorld(C, OutpostUxMode.CoOpOutpost, Alice, new[] { Bob, Alice }), "same members: no change");
		Expect(tracker.RegisterWorld(C, OutpostUxMode.CoOpOutpost, Alice, new[] { Bob, Dave }), "Dave was added");
		var status = tracker.BuildStatus(C, "丙星", NameOf, T0)!;
		Expect(status.PauseLease != null && status.PendingInviteKeys.Count == 1 && status.MemberKeys.Count == 3, "lease and invite stay");
		Expect(tracker.RegisterWorld(C, OutpostUxMode.CoOpOutpost, Alice, new[] { Carol }), "Bob is out, Carol is in");
		status = tracker.BuildStatus(C, "丙星", NameOf, T0)!;
		Expect(status.PauseLease == null && status.PendingInviteKeys.Count == 0, "Bob's lease and Carol's invite are gone");
		Expect(tracker.RegisterWorld(C, OutpostUxMode.PublicFrontier, Alice), "released");
		Expect(tracker.WorldsOf(Alice).Count == 0 && ModeOf(tracker) == OutpostUxMode.PublicFrontier, "a public planet has no owner");
	}
}

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.SharedUniverse;
using ONI_Together.ServerMode;
using Shared.SharedUniverse;
using Shared.Time;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Stage 2B Protocol 41 integration hub wiring the 7 authority/co-sign/flight-clock packets,
	/// <see cref="RollbackCoSignService"/>, <see cref="OutpostCoOpService"/>, <see cref="RollbackCoSignDialog"/>,
	/// <see cref="UniverseAuthorityStateV1"/>, <see cref="WorldTimelineService"/>, and <see cref="QuickCheckpointService"/>.
	/// </summary>
	internal static class UniverseAuthorityNetworkBridge
	{
		private const double FlightClockHeartbeatSeconds = 2.0;

		private static bool _wired;
		private static long _authorityRevision;
		private static int _planRevision;
		private static double _nextFlightClockSyncAt;
		private static string _activePreviewFile = string.Empty;
		private static string _activePreviewRequesterKey = string.Empty;
		private static bool _activePreviewHostOverride;
		private static long _activePreviewAuthorityRevision;
		private static bool _suppressOutpostBroadcast;

		public static void EnsureWired()
		{
			if (_wired)
				return;
			_wired = true;

			// ---- 7 Protocol 41 Packet Delegates ----
			UniverseAuthoritySnapshotPacket.OnClientReceived = OnClientReceivedSnapshot;
			RocketIdentityDeltaPacket.OnClientReceived = OnClientReceivedRocketDelta;
			OutpostMembershipPacket.OnHostReceived = OnHostReceivedOutpostMembership;
			OutpostMembershipPacket.OnClientReceived = OnClientReceivedOutpostMembership;
			FlightClockSnapshotPacket.OnClientReceived = OnClientReceivedFlightClockSnapshot;
			RollbackPreviewPacket.OnClientReceived = OnClientReceivedRollbackPreview;
			RollbackCoSignPacket.OnHostReceived = OnHostReceivedRollbackCoSign;
			RollbackStatusPacket.OnClientReceived = OnClientReceivedRollbackStatus;

			// ---- RollbackCoSignService Hooks ----
			RollbackCoSignService.SendPreview = HostBroadcastPreview;
			RollbackCoSignService.SendCoSign = ClientSendCoSignVote;
			RollbackCoSignService.SendStatus = HostBroadcastStatus;
			RollbackCoSignService.ResolvePlan = HostResolveCoSignPlan;
			RollbackCoSignService.ExecuteFullReload = HostExecuteCoSignFullReload;
			RollbackCoSignService.ValidatePlanStillCurrent = HostValidateCoSignPlanCurrent;
			RollbackCoSignService.OnClientPreviewChanged = _ => RollbackCoSignDialog.Refresh();
			RollbackCoSignService.OnClientStatusChanged = _ => RollbackCoSignDialog.Refresh();

			// ---- OutpostCoOpService Hooks ----
			OutpostCoOpService.BroadcastOutpostMembership = HostSyncAndBroadcastOutpostStatus;
			OutpostCoOpService.SendArrivalPromptToPeer = HostSendArrivalPromptPacket;
			OutpostCoOpService.ClientSendOutpostCommand = ClientSendOutpostCommandPacket;
			OutpostCoOpService.ApplyOutpostManualPause = WorldTimelineService.ApplyCoOpOutpostPauseFromService;
			OutpostCoOpService.ResolveWorldName = PodMailState.WorldName;
			OutpostCoOpService.OnLocalPromptChanged = _ => RollbackCoSignDialog.Refresh();
		}

		// ---- Lifecycle ----

		public static void Tick()
		{
			if (!MultiplayerSession.InActiveSession || !Utils.IsInGame())
				return;
			EnsureWired();
			RollbackCoSignService.Tick();
			OutpostCoOpService.Tick();

			if (MultiplayerSession.IsHostInSession)
			{
				double now = MonotonicClock.Seconds;
				if (now >= _nextFlightClockSyncAt)
				{
					_nextFlightClockSyncAt = now + FlightClockHeartbeatSeconds;
					var auth = UniverseAuthorityStateV1.Instance;
					if (auth != null && auth.FlightClocks.GetActiveFlyingCabinIds().Count > 0)
						BroadcastFlightClocks(fullSnapshot: true);
				}
			}
		}

		public static void ResetOnLevelLoad()
		{
			_nextFlightClockSyncAt = 0.0;
			_activePreviewFile = string.Empty;
			_activePreviewRequesterKey = string.Empty;
			_activePreviewHostOverride = false;
			_activePreviewAuthorityRevision = 0;
			_suppressOutpostBroadcast = false;
			RollbackCoSignService.OnSessionEnded();
			OutpostCoOpService.OnSessionEnded();
			RollbackCoSignDialog.OnSessionEnded();
		}

		public static void OnSessionEnded()
		{
			ResetOnLevelLoad();
		}

		public static void OnPlayerDisconnected(string playerKey, string? playerName)
		{
			if (!MultiplayerSession.IsHostInSession || string.IsNullOrEmpty(playerKey))
				return;
			EnsureWired();
			string display = !string.IsNullOrWhiteSpace(playerName) ? playerName!.Trim() : PerPlayerOwnership.NameOf(playerKey);
			RollbackCoSignService.HostOnPlayerDisconnected(playerKey, display);
			OutpostCoOpService.HostOnPlayerDisconnected(playerKey);
		}

		public static void OnWorldTopologyOrOwnershipChanged(string reason)
		{
			if (!MultiplayerSession.IsHostInSession)
				return;
			_authorityRevision++;
			RollbackCoSignService.HostInvalidate(reason);
		}

		// ---- Host Authority Broadcasts & Join ----

		public static void SyncOutpostServiceFromAuthority()
		{
			if (!MultiplayerSession.IsHost)
				return;
			EnsureWired();
			var auth = UniverseAuthorityStateV1.Instance;
			if (auth == null)
				return;
			_suppressOutpostBroadcast = true;
			try
			{
				foreach (var kv in auth.Model.Outposts)
				{
					var rec = kv.Value;
					if (rec.WorldId < 0)
						continue;
					if (rec.Mode == OutpostMode.PublicFrontier)
						OutpostCoOpService.HostRemoveWorld(rec.WorldId);
					else
						OutpostCoOpService.HostSyncWorldState(rec.WorldId, UniverseAuthorityWireMapper.ToUxMode(rec.Mode), rec.PrimaryOwnerKey, rec.MemberPlayerKeys);
				}
			}
			finally
			{
				_suppressOutpostBroadcast = false;
			}
		}

		public static void SyncSingleOutpostFromAuthority(int worldId)
		{
			if (!MultiplayerSession.IsHost || worldId < 0)
				return;
			EnsureWired();
			var auth = UniverseAuthorityStateV1.Instance;
			if (auth == null)
				return;
			_suppressOutpostBroadcast = true;
			try
			{
				if (auth.Model.TryGetOutpost(worldId, out var rec) && rec != null && rec.Mode != OutpostMode.PublicFrontier)
					OutpostCoOpService.HostSyncWorldState(rec.WorldId, UniverseAuthorityWireMapper.ToUxMode(rec.Mode), rec.PrimaryOwnerKey, rec.MemberPlayerKeys);
				else
					OutpostCoOpService.HostRemoveWorld(worldId);
			}
			finally
			{
				_suppressOutpostBroadcast = false;
			}
		}

		public static void OnClientReady(ulong connectionId, IReadOnlyCollection<int>? firstReconnectManualWorlds = null)
		{
			if (!MultiplayerSession.IsHostInSession)
				return;
			EnsureWired();
			var auth = UniverseAuthorityStateV1.Instance;
			if (auth == null)
				return;

			auth.EnsureMigratedFromLegacyP40();
			var snap = BuildSnapshotPayload(auth, firstReconnectManualWorlds);
			PacketSender.SendToPlayer(connectionId, new UniverseAuthoritySnapshotPacket(snap));

			var clocks = BuildFlightClockPayload(auth, fullSnapshot: true);
			PacketSender.SendToPlayer(connectionId, new FlightClockSnapshotPacket(clocks));

			if (PlayerIdentityService.TryGetPlayerKey(connectionId, out string playerKey) && !string.IsNullOrEmpty(playerKey))
				OutpostCoOpService.HostOnPlayerConnected(playerKey, authorityAlreadyThawed: true);
		}

		public static void BroadcastAuthoritySnapshot(IReadOnlyCollection<int>? firstReconnectManualWorlds = null)
		{
			if (!MultiplayerSession.IsHostInSession)
				return;
			var auth = UniverseAuthorityStateV1.Instance;
			if (auth == null)
				return;
			_authorityRevision++;
			var snap = BuildSnapshotPayload(auth, firstReconnectManualWorlds);
			PacketSender.SendToAllClients(new UniverseAuthoritySnapshotPacket(snap));
		}

		public static void BroadcastRocketDelta(RocketIdentityRecord? rec, WireRocketDeltaOp op, string reason = "")
		{
			if (!MultiplayerSession.IsHostInSession || rec == null)
				return;
			_authorityRevision++;
			var delta = UniverseAuthorityWireMapper.ToWireRocketDelta(rec, op, _authorityRevision, reason);
			PacketSender.SendToAllClients(new RocketIdentityDeltaPacket(delta));
		}

		public static void BroadcastFlightClocks(bool fullSnapshot = true)
		{
			if (!MultiplayerSession.IsHostInSession)
				return;
			var auth = UniverseAuthorityStateV1.Instance;
			if (auth == null)
				return;
			var payload = BuildFlightClockPayload(auth, fullSnapshot);
			PacketSender.SendToAllClients(new FlightClockSnapshotPacket(payload));
		}

		public static void BroadcastOutpostUpdate(int worldId, WireOutpostMembershipOp op = WireOutpostMembershipOp.SnapshotSync, bool firstReconnectManual = false, string reason = "")
		{
			if (!MultiplayerSession.IsHostInSession || worldId < 0)
				return;
			var auth = UniverseAuthorityStateV1.Instance;
			if (auth == null || !auth.Model.TryGetOutpost(worldId, out var rec) || rec == null)
				return;
			_authorityRevision++;
			var data = UniverseAuthorityWireMapper.ToWireOutpostMembership(rec, op, _authorityRevision, firstReconnectManual: firstReconnectManual, reason: reason);
			PacketSender.SendToAllClients(new OutpostMembershipPacket(data, MultiplayerSession.HostUserID));
		}

		/// <summary>Host: called on real rocket touchdown (CraftModuleInterface.DoLand) for B2 advisory + B3 arrival prompt.</summary>
		public static void OnRocketLandedArrival(Clustercraft? craft, LaunchPad? pad)
		{
			if (!MultiplayerSession.IsHostInSession || craft == null || pad == null)
				return;
			EnsureWired();
			int destWorld = pad.GetMyWorldId();
			if (destWorld < 0 || destWorld == ClusterManager.INVALID_WORLD_IDX)
				return;
			var auth = UniverseAuthorityStateV1.Instance;
			int netId = ONI_Together.Rockets.RocketAssemblySync.NetIdOf(craft.gameObject);
			string visitorKey = string.Empty;
			if (auth != null && auth.Model.TryGetRocketByNetId(netId, out var rec) && rec != null)
				visitorKey = rec.OwnerPlayerKey;
			if (string.IsNullOrEmpty(visitorKey))
			{
				var interior = craft.GetComponent<WorldContainer>();
				if (interior != null && interior.IsModuleInterior)
					visitorKey = WorldTimelineService.RocketOwner(interior) ?? string.Empty;
			}
			if (!string.IsNullOrEmpty(visitorKey))
				OutpostCoOpService.HostOnRocketLandedOrDisembarked(destWorld, visitorKey, isDisembarked: false);
		}

		/// <summary>Host UI entry point (QuickCheckpointScreen Tier 3 button): routes full reload through Co-Sign + B4 OfflineFloor.</summary>
		public static bool TryStartFullRollbackFromUi(string checkpointFileName, bool forceHostOverride, out string message, out bool needsForceOverride)
		{
			EnsureWired();
			needsForceOverride = false;
			string localKey = PerPlayerOwnership.LocalKey;
			string localName = Utils.GetLocalPlayerName();
			var plan = HostResolveCoSignPlan(checkpointFileName, localKey);
			if (plan == null)
			{
				message = "无法评估全宇宙回档影响。";
				return false;
			}
			if (plan.OfflineFloor != null && plan.OfflineFloor.HasViolation && !forceHostOverride)
				needsForceOverride = true;
			if (!RollbackCoSignService.HasActiveSession)
				_activePreviewHostOverride = forceHostOverride;
			return RollbackCoSignService.HostTryStart(
				checkpointFileName,
				localKey,
				localName,
				requesterIsHost: true,
				forceHostOverride: forceHostOverride,
				plan: plan,
				out message);
		}

		// ---- Packet Handlers (Client) ----

		private static void OnClientReceivedSnapshot(UniverseAuthoritySnapshotData data)
		{
			var auth = UniverseAuthorityStateV1.Instance;
			if (auth == null || data == null)
				return;
			UniverseAuthorityWireMapper.ApplyWireSnapshot(data, auth.Model, auth.FlightClocks, out var firstReconnectWorlds);
			foreach (var cabin in auth.FlightClocks.GetActiveFlyingCabinIds())
				WorldClockService.ResetBaselines(cabin);

			string localKey = PerPlayerOwnership.LocalKey;
			string localName = Utils.GetLocalPlayerName();
			for (int i = 0; i < firstReconnectWorlds.Count; i++)
			{
				int wid = firstReconnectWorlds[i];
				if (auth.Model.TryGetOutpost(wid, out var rec) && rec != null && UniverseAuthorityModel.IsOutpostMember(rec, localKey))
					WorldTimelineService.ShowLocalToast(OutpostCommandRules.FormatFirstReconnectManualToast(PodMailState.WorldName(wid), localName));
			}
			PerPlayerOwnership.NotifyOwnershipChanged();
			WorldTimelineUi.MarkDirty();
		}

		private static void OnClientReceivedRocketDelta(RocketIdentityDeltaData data)
		{
			var auth = UniverseAuthorityStateV1.Instance;
			if (auth == null || data == null)
				return;
			UniverseAuthorityWireMapper.ApplyWireRocketDelta(data, auth.Model);
		}

		private static void OnClientReceivedFlightClockSnapshot(FlightClockSnapshotData data)
		{
			var auth = UniverseAuthorityStateV1.Instance;
			if (auth == null || data == null)
				return;
			var resetCabins = UniverseAuthorityWireMapper.ApplyWireFlightClockSnapshot(data, auth.FlightClocks);
			for (int i = 0; i < resetCabins.Count; i++)
				WorldClockService.ResetBaselines(resetCabins[i]);
		}

		private static void OnClientReceivedOutpostMembership(OutpostMembershipData data)
		{
			if (data == null)
				return;
			// Dedicated arrival/invite 1-click prompt delivery from HostSendArrivalPromptPacket!
			if (data.Op == WireOutpostMembershipOp.PromoteCoOp && data.Reason.StartsWith("PROMPT|", StringComparison.Ordinal))
			{
				string[] parts = data.Reason.Split('|');
				var kind = parts.Length > 1 && int.TryParse(parts[1], out int k)
					? (OutpostArrivalPromptKind)k
					: OutpostArrivalPromptKind.VisitorAcceptInvite;
				bool disembarked = parts.Length > 2 && parts[2] == "1";
				OutpostCoOpService.ClientReceivePrompt(new OutpostArrivalPrompt
				{
					Kind = kind,
					WorldId = data.WorldId,
					WorldName = PodMailState.WorldName(data.WorldId),
					OwnerKey = data.ActorPlayerKey,
					OwnerName = PerPlayerOwnership.NameOf(data.ActorPlayerKey),
					VisitorKey = data.TargetPlayerKey,
					VisitorName = PerPlayerOwnership.NameOf(data.TargetPlayerKey),
					IsDisembarked = disembarked,
				});
				return;
			}

			var auth = UniverseAuthorityStateV1.Instance;
			if (auth != null)
				UniverseAuthorityWireMapper.ApplyWireOutpostMembership(data, auth.Model);

			if (data.FirstReconnectManualTransition && data.WorldId >= 0)
			{
				string localKey = PerPlayerOwnership.LocalKey;
				if (data.MemberPlayerKeys.Contains(localKey) || string.Equals(data.PrimaryOwnerKey, localKey, StringComparison.Ordinal))
					WorldTimelineService.ShowLocalToast(OutpostCommandRules.FormatFirstReconnectManualToast(PodMailState.WorldName(data.WorldId), Utils.GetLocalPlayerName()));
			}
			PerPlayerOwnership.NotifyOwnershipChanged();
			WorldTimelineUi.MarkDirty();
		}

		private static void OnClientReceivedRollbackPreview(RollbackPreviewData data)
		{
			if (data == null)
				return;
			var summary = UniverseAuthorityWireMapper.FromWirePreview(data, System.DateTime.UtcNow.Ticks);
			RollbackCoSignService.ClientReceivePreview(summary);
		}

		private static void OnClientReceivedRollbackStatus(RollbackStatusData data)
		{
			if (data == null)
				return;
			var update = UniverseAuthorityWireMapper.FromWireStatus(data, RollbackCoSignService.ClientActivePreview?.CheckpointLabel);
			RollbackCoSignService.ClientReceiveStatus(update);
		}

		// ---- Packet Handlers (Host) ----

		private static void OnHostReceivedOutpostMembership(ulong peerId, OutpostMembershipData data)
		{
			if (!MultiplayerSession.IsHostInSession || data == null)
				return;
			string verb;
			switch (data.Op)
			{
				case WireOutpostMembershipOp.InviteMember: verb = OutpostCommandRules.VerbInvite; break;
				case WireOutpostMembershipOp.AcceptInvite: verb = OutpostCommandRules.VerbAccept; break;
				case WireOutpostMembershipOp.LeaveOutpost: verb = OutpostCommandRules.VerbLeave; break;
				case WireOutpostMembershipOp.StatusQuery: verb = OutpostCommandRules.VerbStatus; break;
				case WireOutpostMembershipOp.PauseWithLease:
				case WireOutpostMembershipOp.RenewPauseLease:
				{
					PlayerIdentityService.TryGetPlayerKey(peerId, out string pKey);
					OutpostCoOpService.HostStartManualPauseLease(data.WorldId, pKey ?? string.Empty, out string msg);
					WorldTimelineService.SendToast(peerId, msg);
					return;
				}
				case WireOutpostMembershipOp.ReleasePauseLease:
				{
					PlayerIdentityService.TryGetPlayerKey(peerId, out string pKey);
					OutpostCoOpService.HostReleaseManualPauseLease(data.WorldId, pKey ?? string.Empty, actorIsHost: false, out string msg);
					WorldTimelineService.SendToast(peerId, msg);
					return;
				}
				default:
					return;
			}
			OutpostCoOpService.HostReceiveCommand(peerId, verb, data.WorldId, data.TargetPlayerKey, actorIsHost: false);
		}

		private static void OnHostReceivedRollbackCoSign(ulong peerId, RollbackCoSignData data)
		{
			if (!MultiplayerSession.IsHostInSession || data == null)
				return;
			var decision = UniverseAuthorityWireMapper.FromWireCoSignDecision(data.Decision);
			RollbackCoSignService.HostReceiveVote(peerId, data.PlanId, data.PlanRevision, decision);
		}

		// ---- RollbackCoSignService Delegates ----

		private static void HostBroadcastPreview(CoSignPreviewSummary summary)
		{
			if (!MultiplayerSession.IsHostInSession || summary == null)
				return;
			_activePreviewFile = summary.CheckpointFileName ?? string.Empty;
			_activePreviewRequesterKey = summary.RequesterKey ?? string.Empty;
			_activePreviewHostOverride = summary.HostEmergencyOverride;
			_activePreviewAuthorityRevision = _authorityRevision;

			string fullPath = QuickCheckpointService.FindCheckpoint(summary.CheckpointFileName);
			long cpUtc = UniverseLedgerService.ResolveCheckpointUtcTicks(fullPath);
			long expiresUtc = System.DateTime.UtcNow.Ticks + (long)(Math.Max(1.0, summary.RemainingSeconds) * TimeSpan.TicksPerSecond);
			var wire = UniverseAuthorityWireMapper.ToWirePreview(summary, cpUtc, expiresUtc, UniverseLedgerService.Model.BranchId);
			PacketSender.SendToAllClients(new RollbackPreviewPacket(wire));
		}

		private static void ClientSendCoSignVote(string previewId, int planRevision, CoSignVoteDecision decision)
		{
			if (!MultiplayerSession.IsClient || !MultiplayerSession.InActiveSession)
				return;
			var data = new RollbackCoSignData
			{
				PlanId = previewId ?? string.Empty,
				PlanRevision = planRevision,
				ActorPlayerKey = PerPlayerOwnership.LocalKey,
				Decision = UniverseAuthorityWireMapper.ToWireCoSignDecision(decision),
			};
			PacketSender.SendToHost(new RollbackCoSignPacket(data, MultiplayerSession.LocalUserID));
		}

		private static void HostBroadcastStatus(CoSignStatusUpdate status)
		{
			if (!MultiplayerSession.IsHostInSession || status == null)
				return;
			var wire = UniverseAuthorityWireMapper.ToWireStatus(status, _activePreviewFile, _activePreviewHostOverride, System.DateTime.UtcNow.Ticks);
			PacketSender.SendToAllClients(new RollbackStatusPacket(wire));
		}

		private static CoSignPlanInput? HostResolveCoSignPlan(string checkpointFileName, string requesterKey)
		{
			string fullPath = QuickCheckpointService.FindCheckpoint(checkpointFileName);
			if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
				return new CoSignPlanInput { Error = $"找不到检查点文件“{checkpointFileName}”。" };

			long targetUtc = UniverseLedgerService.ResolveCheckpointUtcTicks(fullPath);
			var offlineFloors = UniverseLedgerService.GetActiveOfflineFloors();
			var floorImpacted = RollbackPlanner.EvaluateOfflineFloors(targetUtc, offlineFloors, out _, out string earliestSafe);

			CheckpointTimelineMeta.TryLoadSidecar(fullPath, out var histMeta);
			string cpLabel = histMeta != null
				? QuickCheckpointService.FormatLabel(fullPath)
				: checkpointFileName;

			var input = new CoSignPlanInput
			{
				PlanRevision = ++_planRevision,
				CheckpointLabel = cpLabel,
				Reason = "Tier 3 全宇宙完整检查点恢复",
			};

			// Compute per-player simulated active-seconds loss across all known players
			var timeline = WorldTimelineState.Instance;
			var histByWorld = new Dictionary<int, double>();
			if (histMeta?.Worlds != null)
			{
				for (int i = 0; i < histMeta.Worlds.Count; i++)
					histByWorld[histMeta.Worlds[i].WorldId] = histMeta.Worlds[i].ActiveSeconds;
			}
			double liveGlobal = GameClock.Instance != null ? GameClock.Instance.GetTimeAsDouble() : 0.0;
			double histGlobal = histMeta != null ? histMeta.GlobalTimeSeconds : 0.0;

			var affectedWorldSet = new HashSet<string>(StringComparer.Ordinal);
			var players = PlayerIdentityService.Registry.Snapshot();
			for (int i = 0; i < players.Count; i++)
			{
				var p = players[i];
				if (string.IsNullOrEmpty(p.Key))
					continue;
				bool isOnline = p.IsOnline || (!MultiplayerSession.IsDedicatedServer && string.Equals(p.Key, PerPlayerOwnership.LocalKey, StringComparison.Ordinal));
				var owned = WorldTimelineService.GetOwnedWorldIds(p.Key);
				double lostSec = 0.0;
				var pWorlds = new List<string>();
				for (int w = 0; w < owned.Count; w++)
				{
					int wid = owned[w];
					string wName = PodMailState.WorldName(wid);
					pWorlds.Add(wName);
					affectedWorldSet.Add(wName);
					double liveActive = liveGlobal;
					if (timeline != null && timeline.Model.TryGetEntry(wid, out var entry) && entry != null)
						liveActive = entry.ActiveSeconds;
					double histActive = histByWorld.TryGetValue(wid, out double ha) ? ha : histGlobal;
					if (liveActive > histActive)
						lostSec += (liveActive - histActive);
				}
				input.Impacts.Add(new CoSignUxPlayerImpact
				{
					Key = p.Key,
					DisplayName = p.DisplayName,
					IsOnline = isOnline,
					LostActiveSeconds = lostSec,
					AffectedWorldNames = pWorlds,
				});
			}
			input.AffectedWorldNames.AddRange(affectedWorldSet);

			if (floorImpacted.Count > 0 || !string.IsNullOrEmpty(earliestSafe))
			{
				var names = new List<string>(floorImpacted.Count);
				for (int i = 0; i < floorImpacted.Count; i++)
					names.Add(floorImpacted[i].DisplayName);
				string safePath = !string.IsNullOrEmpty(earliestSafe) ? QuickCheckpointService.FindCheckpoint(earliestSafe) : string.Empty;
				input.OfflineFloor = new CoSignOfflineFloorDetail
				{
					HasViolation = floorImpacted.Count > 0,
					ProtectedPlayerNames = names,
					EarliestSafeCheckpointFileName = earliestSafe,
					EarliestSafeCheckpointLabel = !string.IsNullOrEmpty(safePath) ? QuickCheckpointService.FormatLabel(safePath) : earliestSafe,
				};
			}

			if (!RollbackCoSignService.HasActiveSession)
			{
				_activePreviewFile = checkpointFileName;
				_activePreviewRequesterKey = requesterKey ?? string.Empty;
				_activePreviewHostOverride = false;
				_activePreviewAuthorityRevision = _authorityRevision;
			}

			return input;
		}

		private static string? HostExecuteCoSignFullReload(string checkpointFileName, bool hostOverride)
		{
			_activePreviewHostOverride = hostOverride;
			string fullPath = QuickCheckpointService.FindCheckpoint(checkpointFileName);
			if (string.IsNullOrEmpty(fullPath))
				return "找不到检查点文件，可能已被自动清理。";
			string actorKey = !string.IsNullOrEmpty(_activePreviewRequesterKey)
				? _activePreviewRequesterKey
				: PerPlayerOwnership.LocalKey;
			// Defense-in-depth: only bypass OfflineFloor inside QuickCheckpointService when hostOverride is true.
			return QuickCheckpointService.ReloadCheckpoint(fullPath, actorKey, isHost: hostOverride, out string err)
				? null
				: err;
		}

		private static bool HostValidateCoSignPlanCurrent(string previewId)
		{
			if (string.IsNullOrEmpty(_activePreviewFile))
				return false;
			if (_authorityRevision != _activePreviewAuthorityRevision)
				return false;
			string fullPath = QuickCheckpointService.FindCheckpoint(_activePreviewFile);
			return !string.IsNullOrEmpty(fullPath) && File.Exists(fullPath);
		}

		// ---- OutpostCoOpService Delegates ----

		private static void HostSyncAndBroadcastOutpostStatus(OutpostStatusSummary summary)
		{
			if (_suppressOutpostBroadcast || !MultiplayerSession.IsHostInSession || summary == null || summary.WorldId < 0)
				return;
			var auth = UniverseAuthorityStateV1.Instance;
			if (auth == null)
				return;

			var rec = auth.Model.GetOrCreateOutpost(summary.WorldId);
			rec.Mode = UniverseAuthorityWireMapper.FromUxMode(summary.Mode);
			rec.PrimaryOwnerKey = summary.PrimaryOwnerKey ?? string.Empty;
			rec.MemberPlayerKeys.Clear();
			if (summary.MemberKeys != null)
				rec.MemberPlayerKeys.AddRange(summary.MemberKeys);
			rec.PendingInviteKeys.Clear();
			if (summary.PendingInviteKeys != null)
				rec.PendingInviteKeys.AddRange(summary.PendingInviteKeys);

			if (summary.IsAllMembersOfflinePaused)
				rec.PauseFlags |= PauseReasons.AllMembersOffline;
			else
				rec.PauseFlags &= ~PauseReasons.AllMembersOffline;

			if (summary.PauseLease != null && summary.PauseLease.RemainingSeconds > 0.0)
			{
				rec.PauseFlags |= PauseReasons.Manual;
				rec.ManualPauseActorKey = summary.PauseLease.ActorKey ?? string.Empty;
				rec.ManualPauseLeaseExpiresUtcTicks = System.DateTime.UtcNow.Ticks + (long)(summary.PauseLease.RemainingSeconds * TimeSpan.TicksPerSecond);
			}

			// Keep SecondaryClaims synchronized with PrimaryOwnerKey for CoOp/Exclusive outposts.
			var timeline = WorldTimelineState.Instance;
			if (timeline != null)
			{
				if (rec.Mode != OutpostMode.PublicFrontier && !string.IsNullOrEmpty(rec.PrimaryOwnerKey))
					timeline.Model.SecondaryClaims.SetDirect(rec.WorldId, rec.PrimaryOwnerKey);
				else if (rec.Mode == OutpostMode.PublicFrontier && timeline.Model.SecondaryClaims.TryGetOwner(rec.WorldId, out string cur))
					timeline.Model.SecondaryClaims.Release(cur, rec.WorldId, isHost: true, out _);
			}

			PerPlayerOwnership.NotifyOwnershipChanged();
			BroadcastOutpostUpdate(rec.WorldId, WireOutpostMembershipOp.SnapshotSync);
		}

		private static void HostSendArrivalPromptPacket(ulong connectionId, OutpostArrivalPrompt prompt)
		{
			if (!MultiplayerSession.IsHostInSession || prompt == null)
				return;
			var data = new OutpostMembershipData
			{
				Revision = ++_authorityRevision,
				Op = WireOutpostMembershipOp.PromoteCoOp,
				WorldId = prompt.WorldId,
				WorldKey = UniverseAuthorityModel.WorldKeyFor(prompt.WorldId),
				ActorPlayerKey = prompt.OwnerKey ?? string.Empty,
				TargetPlayerKey = prompt.VisitorKey ?? string.Empty,
				Reason = $"PROMPT|{(int)prompt.Kind}|{(prompt.IsDisembarked ? "1" : "0")}",
			};
			PacketSender.SendToPlayer(connectionId, new OutpostMembershipPacket(data, MultiplayerSession.HostUserID));
		}

		private static void ClientSendOutpostCommandPacket(string verb, int worldId, string targetKey)
		{
			if (!MultiplayerSession.IsClient || !MultiplayerSession.InActiveSession)
				return;
			WireOutpostMembershipOp op;
			switch (verb)
			{
				case OutpostCommandRules.VerbInvite: op = WireOutpostMembershipOp.InviteMember; break;
				case OutpostCommandRules.VerbAccept: op = WireOutpostMembershipOp.AcceptInvite; break;
				case OutpostCommandRules.VerbLeave: op = WireOutpostMembershipOp.LeaveOutpost; break;
				case OutpostCommandRules.VerbStatus: op = WireOutpostMembershipOp.StatusQuery; break;
				default: return;
			}
			var data = new OutpostMembershipData
			{
				Op = op,
				WorldId = worldId,
				WorldKey = worldId >= 0 ? UniverseAuthorityModel.WorldKeyFor(worldId) : string.Empty,
				ActorPlayerKey = PerPlayerOwnership.LocalKey,
				TargetPlayerKey = targetKey ?? string.Empty,
			};
			PacketSender.SendToHost(new OutpostMembershipPacket(data, MultiplayerSession.LocalUserID));
		}

		// ---- Payload Builders ----

		private static UniverseAuthoritySnapshotData BuildSnapshotPayload(UniverseAuthorityStateV1 auth, IReadOnlyCollection<int>? firstReconnectManualWorlds)
		{
			string colonyGuid = string.Empty;
			try
			{
				if (SaveLoader.Instance != null)
					colonyGuid = SaveGame.GetSaveUniqueID(SaveLoader.Instance.GameInfo) ?? string.Empty;
			}
			catch { }
			return UniverseAuthorityWireMapper.ToWireSnapshot(
				auth.Model,
				auth.FlightClocks,
				colonyGuid,
				UniverseLedgerService.Model.BranchId,
				_authorityRevision,
				UniverseLedgerService.Model.LastSeq,
				System.DateTime.UtcNow.Ticks,
				serverTick: UnityEngine.Time.frameCount,
				firstReconnectManualWorlds: firstReconnectManualWorlds);
		}

		private static FlightClockSnapshotData BuildFlightClockPayload(UniverseAuthorityStateV1 auth, bool fullSnapshot) =>
			UniverseAuthorityWireMapper.ToWireFlightClockSnapshot(
				auth.FlightClocks,
				auth.Model,
				_authorityRevision,
				serverTick: UnityEngine.Time.frameCount,
				serverUtcTicks: System.DateTime.UtcNow.Ticks,
				fullSnapshot: fullSnapshot);
	}
}

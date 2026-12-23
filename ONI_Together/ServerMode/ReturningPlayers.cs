using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.States;
using ONI_Together.SharedUniverse;
using Shared.SharedUniverse;
using Shared.Time;

namespace ONI_Together.ServerMode
{
	/// <summary>
	/// HOST: players who left only to load a save (quick load, rollback with a reload, hard sync, recovery of one client) and
	/// are expected back. Leaving that way does not freeze their planets, so when somebody never returns (crash, game closed,
	/// no network) this freezes them once the time to load is over, as a normal disconnect would have done.
	/// </summary>
	internal static class ReturningPlayers
	{
		// Everybody who was connected when the host loaded another save: player key -> name.
		private static readonly Dictionary<string, string> _expected = new Dictionary<string, string>();
		// Clients the transport waited for in vain.
		private static readonly List<KeyValuePair<string, string>> _timedOut = new List<KeyValuePair<string, string>>();
		private static double _hostUpSince = -1.0;
		private static double _nextCheck;

		/// <summary>Right before the clients are told that the host reloads (they disconnect on their own then).</summary>
		public static void ExpectEverybodyBack()
		{
			_expected.Clear();
			_hostUpSince = -1.0;
			foreach (var entry in MultiplayerSession.ConnectedPlayers)
			{
				if (entry.Key == MultiplayerSession.HostUserID || entry.Value == null)
					continue;
				if (PlayerIdentityService.TryGetPlayerKey(entry.Key, out string key) && !string.IsNullOrEmpty(key))
					_expected[key] = entry.Value.PlayerName;
			}
		}

		/// <summary>The transport gave up waiting for a client that had left to load. Handled on the next tick, never inside its lists.</summary>
		public static void TimedOut(string playerKey, string playerName)
		{
			if (!string.IsNullOrEmpty(playerKey))
				_timedOut.Add(new KeyValuePair<string, string>(playerKey, playerName));
		}

		public static void Clear()
		{
			_expected.Clear();
			_timedOut.Clear();
			_hostUpSince = -1.0;
		}

		/// <summary>Every frame while hosting a loaded world.</summary>
		public static void Tick()
		{
			if (_expected.Count == 0 && _timedOut.Count == 0)
				return;
			double now = MonotonicClock.Seconds;
			if (_hostUpSince < 0.0)
				_hostUpSince = now;
			else if (now < _nextCheck)
				return;
			_nextCheck = now + 1.0;

			var ready = new HashSet<string>();
			var here = new HashSet<string>(); // connected, but perhaps still loading
			foreach (var entry in MultiplayerSession.ConnectedPlayers)
			{
				if (entry.Value == null || entry.Value.Connection == null
					|| !PlayerIdentityService.TryGetPlayerKey(entry.Key, out string key) || string.IsNullOrEmpty(key))
					continue;
				here.Add(key);
				if (entry.Value.readyState == ClientReadyState.Ready)
					ready.Add(key);
			}
			// Back once is back: leaving again later is a normal disconnect.
			foreach (string key in ready)
				_expected.Remove(key);

			// Somebody has left to load the world again right now: the transport has a time limit of its own for that.
			bool loading = NetworkConfig.TransportServer?.HasPendingLoadingClients() ?? false;
			var missing = new List<KeyValuePair<string, string>>(_timedOut);
			_timedOut.Clear();
			if (!loading)
			{
				foreach (string key in ReturnRosterRules.ComputeNoShows(_expected.Keys, here, now - _hostUpSince, DedicatedServerConfig.Current.LoadingClientTimeoutSeconds))
					missing.Add(new KeyValuePair<string, string>(key, _expected[key]));
			}
			foreach (var player in missing)
			{
				_expected.Remove(player.Key);
				if (ready.Contains(player.Key))
					continue;
				if (here.Contains(player.Key))
				{
					_expected[player.Key] = player.Value; // slow, not gone
					continue;
				}
				DebugConsole.LogWarning($"[ReturningPlayers] {DedicatedDiagnostics.FormatActor(0, player.Value, player.Key)} left to load the save and did not come back: treated as disconnected.");
				WorldTimelineService.TryFreezeDisconnectedPlayer(player.Key, player.Value);
			}
		}
	}
}

using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.States;
using ONI_Together.ServerMode;
using ONI_Together.SharedUniverse;
using Shared.Perf;
using Shared.Time;

namespace ONI_Together.Networking.Synchronization
{
	/// <summary>
	/// HOST: a client whose line takes less than the world produces falls further and further behind and plays in the past until
	/// it reconnects on its own. It gets what a client gets whose live rollback failed: a fresh copy of the world, for it alone.
	/// </summary>
	internal static class ReliableBacklogGuard
	{
		/// <summary>A line that is simply too slow would otherwise load the world over and over.</summary>
		private const double RepeatSeconds = 600.0;

		private static readonly Dictionary<ulong, ReliableBacklogWatch> Watches = new Dictionary<ulong, ReliableBacklogWatch>();
		private static readonly Dictionary<string, double> RefreshedAt = new Dictionary<string, double>();
		private static readonly List<KeyValuePair<ulong, int>> Behind = new List<KeyValuePair<ulong, int>>();
		private static double _nextAt;

		internal static void ForgetPlayer(ulong id) => Watches.Remove(id);

		internal static void Reset()
		{
			Watches.Clear();
			RefreshedAt.Clear();
			Behind.Clear();
			_nextAt = 0.0;
		}

		/// <summary>Every frame while hosting a loaded world; looks once a second.</summary>
		public static void Tick()
		{
			double now = MonotonicClock.Seconds;
			if (now < _nextAt)
				return;
			_nextAt = now + 1.0;
			var transport = NetworkConfig.TransportServer;
			if (transport == null)
				return;

			Behind.Clear();
			foreach (var entry in MultiplayerSession.ConnectedPlayers)
			{
				ulong id = entry.Key;
				if (id == MultiplayerSession.HostUserID)
					continue;
				if (entry.Value == null || entry.Value.readyState != ClientReadyState.Ready || !transport.TryGetChannelQueueDepth(id, 0, out int waiting))
				{
					Watches.Remove(id);
					continue;
				}
				if (!Watches.TryGetValue(id, out var watch))
					Watches[id] = watch = new ReliableBacklogWatch();
				transport.TryGetSilenceSeconds(id, out double silent);
				if (watch.Observe(waiting, silent, now))
					Behind.Add(new KeyValuePair<ulong, int>(id, waiting));
			}
			foreach (var client in Behind)
				Refresh(client.Key, client.Value, now);
		}

		private static void Refresh(ulong id, int waiting, double now)
		{
			Watches.Remove(id);
			string who = PlayerIdentityService.TryGetPlayerKey(id, out string key) && !string.IsNullOrEmpty(key) ? key : id.ToString();
			if (RefreshedAt.TryGetValue(who, out double last) && now - last < RepeatSeconds)
				return;
			RefreshedAt[who] = now;
			// Anywhere else a fresh copy means a pause for everybody: not every ten minutes for the sake of one line.
			bool alone = SaveFileRequestPacket.CanRefreshOneClient;
			DebugConsole.LogWarning($"[Backlog] {DedicatedDiagnostics.FormatActor(id)} is {waiting} reliable packets behind and does not catch up: " + (alone
				? $"it gets a fresh copy of the world (at most every {RepeatSeconds / 60.0:F0} min)."
				: "its line is too slow for this world, and it plays in the past until it joins again."));
			if (alone)
				SaveFileRequestPacket.SendSaveFile(id);
		}
	}
}

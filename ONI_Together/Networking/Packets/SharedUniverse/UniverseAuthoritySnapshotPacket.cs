#nullable enable
using System;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using Shared.SharedUniverse;

namespace ONI_Together.Networking.Packets.SharedUniverse
{
	/// <summary>Host to client: world authority, rocket identities and flight clocks at one revision.</summary>
	public class UniverseAuthoritySnapshotPacket : IPacket
	{
		public const string LogName = "UniverseAuthoritySnapshotPacket";

		public UniverseAuthoritySnapshotData? Payload = new UniverseAuthoritySnapshotData();
		private bool _valid = true;
		public bool IsValid => _valid;

		internal static System.Action<UniverseAuthoritySnapshotData>? OnClientReceived;

		internal static void ResetHandlers() => OnClientReceived = null;

		public UniverseAuthoritySnapshotPacket() { }

		public UniverseAuthoritySnapshotPacket(UniverseAuthoritySnapshotData payload)
		{
			Payload = payload;
		}

		public void Serialize(BinaryWriter writer)
		{
			(Payload ?? new UniverseAuthoritySnapshotData()).Write(writer);
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Payload = UniverseAuthoritySnapshotData.Read(reader);
				_valid = true;
			}
			catch (Exception ex)
			{
				_valid = false;
				Payload = null;
				DebugConsole.LogWarning($"[Protocol41] Dropped malformed {LogName}: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (!_valid || Payload == null || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;

			OnClientReceived?.Invoke(Payload);
		}
	}
}

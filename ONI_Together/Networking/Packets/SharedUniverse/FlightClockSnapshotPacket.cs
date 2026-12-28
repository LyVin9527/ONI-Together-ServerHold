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
	/// <summary>Host to client: full or incremental samples for flying rockets.</summary>
	public class FlightClockSnapshotPacket : IPacket
	{
		public const string LogName = "FlightClockSnapshotPacket";

		public FlightClockSnapshotData? Payload = new FlightClockSnapshotData();
		private bool _valid = true;
		public bool IsValid => _valid;

		internal static System.Action<FlightClockSnapshotData>? OnClientReceived;

		internal static void ResetHandlers() => OnClientReceived = null;

		public FlightClockSnapshotPacket() { }

		public FlightClockSnapshotPacket(FlightClockSnapshotData payload)
		{
			Payload = payload;
		}

		public void Serialize(BinaryWriter writer)
		{
			(Payload ?? new FlightClockSnapshotData()).Write(writer);
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Payload = FlightClockSnapshotData.Read(reader);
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

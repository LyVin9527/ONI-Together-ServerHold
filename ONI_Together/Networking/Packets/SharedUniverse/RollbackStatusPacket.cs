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
	/// <summary>Host to client: rollback progress or terminal result.</summary>
	public class RollbackStatusPacket : IPacket, IPriorityPacket
	{
		public const string LogName = "RollbackStatusPacket";

		public RollbackStatusData? Payload = new RollbackStatusData();
		private bool _valid = true;
		public bool IsValid => _valid;

		internal static System.Action<RollbackStatusData>? OnClientReceived;

		internal static void ResetHandlers() => OnClientReceived = null;

		public RollbackStatusPacket() { }

		public RollbackStatusPacket(RollbackStatusData payload)
		{
			Payload = payload;
		}

		public void Serialize(BinaryWriter writer)
		{
			(Payload ?? new RollbackStatusData()).Write(writer);
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Payload = RollbackStatusData.Read(reader);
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

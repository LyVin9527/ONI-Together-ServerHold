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
	/// <summary>Host to client: rollback scope, approval requirements and offline progress warnings.</summary>
	public class RollbackPreviewPacket : IPacket, IPriorityPacket
	{
		public const string LogName = "RollbackPreviewPacket";

		public RollbackPreviewData? Payload = new RollbackPreviewData();
		private bool _valid = true;
		public bool IsValid => _valid;

		internal static System.Action<RollbackPreviewData>? OnClientReceived;

		internal static void ResetHandlers() => OnClientReceived = null;

		public RollbackPreviewPacket() { }

		public RollbackPreviewPacket(RollbackPreviewData payload)
		{
			Payload = payload;
		}

		public void Serialize(BinaryWriter writer)
		{
			(Payload ?? new RollbackPreviewData()).Write(writer);
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Payload = RollbackPreviewData.Read(reader);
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

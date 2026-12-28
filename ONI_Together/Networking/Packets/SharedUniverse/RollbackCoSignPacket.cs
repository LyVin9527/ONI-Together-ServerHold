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
	/// <summary>Client to host: a decision for a specific rollback plan revision.</summary>
	public class RollbackCoSignPacket : IPacket, IPriorityPacket
	{
		public const string LogName = "RollbackCoSignPacket";

		public ulong SenderId;
		public RollbackCoSignData? Payload = new RollbackCoSignData();
		private bool _valid = true;
		public bool IsValid => _valid;

		internal static System.Action<ulong, RollbackCoSignData>? OnHostReceived;

		internal static void ResetHandlers() => OnHostReceived = null;

		public RollbackCoSignPacket() { }

		public RollbackCoSignPacket(RollbackCoSignData payload, ulong senderId = 0)
		{
			Payload = payload;
			SenderId = senderId;
		}

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(SenderId);
			(Payload ?? new RollbackCoSignData()).Write(writer);
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				SenderId = reader.ReadUInt64();
				Payload = RollbackCoSignData.Read(reader);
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

			if (!_valid || Payload == null || !MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;

			ulong peerId = NetStats.CurrentRxPeer != 0 ? NetStats.CurrentRxPeer : SenderId;
			OnHostReceived?.Invoke(peerId, Payload);
		}
	}
}

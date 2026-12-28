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
	/// <summary>Client requests go to the host; authoritative membership and lease updates go to clients.</summary>
	public class OutpostMembershipPacket : IPacket
	{
		public const string LogName = "OutpostMembershipPacket";

		public ulong SenderId;
		public OutpostMembershipData? Payload = new OutpostMembershipData();
		private bool _valid = true;
		public bool IsValid => _valid;

		internal static System.Action<ulong, OutpostMembershipData>? OnHostReceived;
		internal static System.Action<OutpostMembershipData>? OnClientReceived;

		internal static void ResetHandlers()
		{
			OnHostReceived = null;
			OnClientReceived = null;
		}

		public OutpostMembershipPacket() { }

		public OutpostMembershipPacket(OutpostMembershipData payload, ulong senderId = 0)
		{
			Payload = payload;
			SenderId = senderId;
		}

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(SenderId);
			(Payload ?? new OutpostMembershipData()).Write(writer);
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				SenderId = reader.ReadUInt64();
				Payload = OutpostMembershipData.Read(reader);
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

			if (!_valid || Payload == null || !MultiplayerSession.InActiveSession)
				return;

			if (MultiplayerSession.IsHost)
			{
				ulong peerId = NetStats.CurrentRxPeer != 0 ? NetStats.CurrentRxPeer : SenderId;
				OnHostReceived?.Invoke(peerId, Payload);
			}
			else
			{
				OnClientReceived?.Invoke(Payload);
			}
		}
	}
}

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
	/// <summary>Host to client: a single rocket identity or domain change.</summary>
	public class RocketIdentityDeltaPacket : IPacket
	{
		public const string LogName = "RocketIdentityDeltaPacket";

		public RocketIdentityDeltaData? Payload = new RocketIdentityDeltaData();
		private bool _valid = true;
		public bool IsValid => _valid;

		internal static System.Action<RocketIdentityDeltaData>? OnClientReceived;

		internal static void ResetHandlers() => OnClientReceived = null;

		public RocketIdentityDeltaPacket() { }

		public RocketIdentityDeltaPacket(RocketIdentityDeltaData payload)
		{
			Payload = payload;
		}

		public void Serialize(BinaryWriter writer)
		{
			(Payload ?? new RocketIdentityDeltaData()).Write(writer);
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Payload = RocketIdentityDeltaData.Read(reader);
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

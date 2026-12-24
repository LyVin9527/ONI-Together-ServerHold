using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Sync;
using System.Collections.Generic;
using System.IO;

namespace ONI_Together.Networking.Packets.Chores
{
    public sealed class BuildingErrandsSubscribePacket : IPacket
    {
        public int NetId;
        public uint Request;
        public ulong Sender;
        public bool Subscribe;

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(NetId);
            writer.Write(Request);
            writer.Write(Sender);
            writer.Write(Subscribe);
        }

        public void Deserialize(BinaryReader reader)
        {
            NetId = reader.ReadInt32();
            Request = reader.ReadUInt32();
            Sender = reader.ReadUInt64();
            Subscribe = reader.ReadBoolean();
        }

        public void OnDispatched()
        {
            if (MultiplayerSession.IsHostInSession && NetId != 0)
                BuildingErrandsHost.SetSubscription(NetStats.CurrentRxPeer != 0 ? NetStats.CurrentRxPeer : Sender,
                    NetId, Request, Subscribe);
        }
    }

    public sealed class BuildingErrandsPacket : IPacket
    {
        public int NetId;
        public uint Request;
        public byte[] Body;
        private List<BuildingErrand> _entries;

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(NetId);
            writer.Write(Request);
            writer.Write(Body ?? BuildingErrands.Encode(_entries ?? new List<BuildingErrand>()));
        }

        public void Deserialize(BinaryReader reader)
        {
            NetId = reader.ReadInt32();
            Request = reader.ReadUInt32();
            _entries = BuildingErrands.Decode(reader);
        }

        public void OnDispatched()
        {
            if (MultiplayerSession.IsClient)
                BuildingErrandsClient.Receive(NetId, Request, _entries);
        }
    }
}

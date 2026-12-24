using ONI_Together.Networking.Packets.Chores;
using Shared.Sync;
using Shared.Time;
using System.Collections.Generic;

namespace ONI_Together.Networking.Components
{
    internal static class BuildingErrandsClient
    {
        private static int _target;
        private static uint _request;
        private static double _retryAt;
        internal static List<BuildingErrand> Entries { get; private set; }

        internal static void Select(int id)
        {
            if (id != _target)
            {
                Close();
                _target = id;
                _request++;
            }
            if (_target == 0 || Entries != null || MonotonicClock.Seconds < _retryAt) return;
            _retryAt = MonotonicClock.Seconds + 2;
            Send(true);
        }

        private static void Send(bool subscribe)
        {
            PacketSender.SendToHost(new BuildingErrandsSubscribePacket
            {
                NetId = _target, Request = _request, Sender = MultiplayerSession.LocalUserID, Subscribe = subscribe
            }, PacketSendMode.Reliable);
        }

        internal static void Receive(int id, uint request, List<BuildingErrand> entries)
        {
            if (id != 0 && id == _target && request == _request) Entries = entries;
        }

        internal static void Close()
        {
            if (_target != 0 && MultiplayerSession.IsClient) Send(false);
            ResetOnLevelLoad();
        }

        internal static void ResetOnLevelLoad()
        {
            _target = 0;
            Entries = null;
            _retryAt = 0;
        }
    }
}

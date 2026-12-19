using System;
using Genesis.Contracts;
using LiteNetLib;

namespace Genesis.Transport
{
    public sealed class GameClient : IDisposable
    {
        private readonly NetManager manager;
        private readonly Func<object, string> serialize;
        private NetPeer peer;
        private string sessionId, matchId, contentHash;
        private Wire.SnapshotAssembler snapshots = new Wire.SnapshotAssembler();
        private int levelInstanceId;
        private DateTime nextResync;

        public GameClient(Func<object, string> serialize)
        {
            this.serialize = serialize;
            var listener = new EventBasedNetListener();
            manager = new NetManager(listener)
            {
                AutoRecycle = true,
                IPv6Enabled = false,
                ChannelsCount = Wire.Channels,
                MtuOverride = Wire.Mtu,
                DisconnectTimeout = 6000
            };
            listener.PeerConnectedEvent += connected =>
            {
                peer = connected;
                Send("JoinHello", new JoinHello { contentHash = contentHash });
            };
            listener.PeerDisconnectedEvent += (disconnected, info) =>
            {
                if (peer != disconnected)
                    return;
                peer = null;
                Disconnected?.Invoke(info.Reason.ToString());
            };
            listener.NetworkReceiveEvent += (from, reader, _, _) =>
            {
                if (from != peer || !Wire.TryRead(reader, out var packet)
                    || packet.SessionId != sessionId || packet.MatchId != matchId || packet.LevelInstanceId < levelInstanceId)
                    return;

                if (Wire.IsFrame(packet.Type))
                {
                    bool delta = packet.Type == "WorldDeltaPart";
                    packet = snapshots.Add(packet);
                    if (packet == null)
                    {
                        if (snapshots.NeedsBaseline && DateTime.UtcNow >= nextResync && Send("ResyncRequest"))
                        {
                            SnapshotResyncRequests++;
                            nextResync = DateTime.UtcNow.AddMilliseconds(500);
                        }
                        return;
                    }
                    if (delta)
                        DeltaFrames++;
                }
                if (packet.Type == "MatchInfo" || packet.Type == "JoinAccepted")
                    levelInstanceId = packet.LevelInstanceId;
                Received?.Invoke(packet);
            };
        }

        public event Action<WireMessage> Received;
        public event Action<string> Disconnected;
        public bool Connected => peer != null && peer.ConnectionState == ConnectionState.Connected;
        public int SnapshotResyncRequests { get; private set; }
        public int DeltaFrames { get; private set; }
        public int PingMs => peer?.Ping ?? 0;
        public int LevelInstanceId => levelInstanceId;

        public void Connect(string host, int port, string ticket, string sessionId, string matchId, string contentHash)
        {
            manager.Stop();
            peer = null;
            this.sessionId = sessionId;
            this.matchId = matchId;
            this.contentHash = contentHash;
            levelInstanceId = 0;
            nextResync = DateTime.MinValue;
            SnapshotResyncRequests = DeltaFrames = 0;
            snapshots = new Wire.SnapshotAssembler();
            if (!manager.Start())
                throw new InvalidOperationException("Не удалось открыть UDP-сокет");
            peer = manager.Connect(host, port, ticket);
        }

        public void Poll() => manager.PollEvents();

        public bool Send(string type, object payload = null, string requestId = null)
        {
            if (!Connected)
                return false;
            return Wire.Send(peer, type, sessionId, matchId, levelInstanceId,
                requestId ?? Guid.NewGuid().ToString("N"), payload == null ? "{}" : serialize(payload));
        }

        public void Dispose()
        {
            manager.Stop();
            peer = null;
        }
    }
}

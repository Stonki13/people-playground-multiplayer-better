// In-memory SteamNetworkingSockets API for deterministic transport tests. Excluded from the plugin build.
using System.Runtime.InteropServices;
using Steamworks;
using Steamworks.Data;
using PlayLink;
using UnityEngine;
public static class SteamworksInitialiser
{
    public static bool IsInitialised = true;
}
namespace UnityEngine
{
    public static class Time
    {
        public static float realtimeSinceStartup;
    }
}
namespace Steamworks.Data
{
    public struct Socket
    {
        public uint Id;
        public static implicit operator uint(Socket s) => s.Id;
    }
    public struct NetIdentity
    {
        public bool IsSteamId;
        public SteamId SteamId;
    }
    public struct ConnectionInfo
    {
        public NetIdentity Identity;
    }
    [Flags]
    public enum SendType
    {
        Unreliable = 0,
        NoNagle = 1,
        NoDelay = 4,
        Reliable = 8
    }
    public struct Connection
    {
        public uint Id { get; set; }
        public Result Accept() => SteamNetworkingSockets.AcceptConnection(Id);
        public bool Close(bool linger, int reasonCode, string debugString) =>
            SteamNetworkingSockets.CloseConnection(Id);
        public Result SendMessage(byte[] data, SendType sendType, ushort laneIndex) =>
            SteamNetworkingSockets.Send(Id, data, sendType);
    }
    public struct Lobby
    {
        public SteamId Id => 99;
        public Friend Owner => new Friend(1);
        public IEnumerable<Friend> Members => new[] { new Friend(1), new Friend(2) };
        public bool SetPrivate() => true;
        public bool SetJoinable(bool b) => true;
        public bool InviteFriend(ulong id) => true;
        public bool SetData(string key, string value)
        {
            metadata = value;
            return true;
        }
        static string metadata;
        public string GetData(string key) => metadata;
        public void Leave()
        {
        }
    }
}
namespace Steamworks
{
    public enum Result
    {
        OK = 1,
        Fail = 2
    }
    public readonly record struct SteamId(ulong Value)
    {
        public static implicit operator SteamId(ulong v) => new SteamId(v);
        public static implicit operator ulong(SteamId id) => id.Value;
    }
    public record struct Friend(SteamId Id)
    {
        public string Name => "Peer";
    }
    public interface ISocketManager
    {
        void OnConnecting(Connection connection, ConnectionInfo info);
        void OnConnected(Connection connection, ConnectionInfo info);
        void OnDisconnected(Connection connection, ConnectionInfo info);
        void OnMessage(Connection connection, NetIdentity identity, IntPtr data, int size, long messageNum,
                       long recvTime, int channel);
    }
    public interface IConnectionManager
    {
        void OnConnecting(ConnectionInfo info);
        void OnConnected(ConnectionInfo info);
        void OnDisconnected(ConnectionInfo info);
        void OnMessage(IntPtr data, int size, long messageNum, long recvTime, int channel);
    }
    public class SocketManager
    {
        public Socket Socket { get; set; }
        public ISocketManager Interface { get; set; }
        public bool Close()
        {
            SteamNetworkingSockets.CloseSocket(Socket.Id);
            return true;
        }
        public int Receive(int bufferSize, bool receiveToEnd) =>
            SteamNetworkingSockets.DrainHost(Socket.Id, Interface, bufferSize);
    }
    public class ConnectionManager
    {
        public Connection Connection;
        public IConnectionManager Interface { get; set; }
        public void Close(bool linger, int reasonCode, string debugString) =>
            Connection.Close(linger, reasonCode, debugString);
        public int Receive(int bufferSize, bool receiveToEnd) =>
            SteamNetworkingSockets.DrainClient(Connection.Id, Interface, bufferSize);
    }
    public static class SteamClient
    {
        public static bool IsValid = true, IsLoggedOn = true;
        public static SteamId SteamId = 1;
    }
    public static class SteamFriends
    {
        public static void OpenGameInviteOverlay(SteamId id)
        {
        }
        public static bool RequestUserInformation(SteamId id, bool nameOnly) => false;
    }
    public static class SteamMatchmaking
    {
        public static Task<Lobby?> CreateLobbyAsync(int n) => Task.FromResult<Lobby?>(new Lobby());
        public static Task<Lobby?> JoinLobbyAsync(ulong id) => CreateLobbyAsync(2);
    }
    public static class SteamNetworkingUtils
    {
        public static int RelayInitCount;
        public static int SendBufferSize { get; set; } = 524288;
        public static void InitRelayNetworkAccess() => RelayInitCount++;
    }
    public static class SteamNetworkingSockets
    {
        public sealed class QueuedPacket
        {
            public SteamId Sender;
            public byte[] Data;
            public SendType Flags;
            public uint ConnectionId;
        }
        sealed class Channel
        {
            public uint Id;
            public uint PeerConnId;
            public SteamId LocalId, RemoteId;
            public bool IsHostSide, Accepted, Closed;
            public readonly Queue<QueuedPacket> Inbox = new();
        }
        static uint nextId = 1;
        static SocketManager hostSocket;
        static readonly Dictionary<uint, Channel> channels = new();
        public static readonly List<SendType> SentFlags = new();
        public static readonly List<uint> ClosedIds = new();
        public static readonly List<uint> AcceptedIds = new();
        public static SocketManager CreateRelaySocket(int virtualport, ISocketManager iface)
        {
            hostSocket = new SocketManager { Socket = new Socket { Id = nextId++ }, Interface = iface };
            return hostSocket;
        }
        public static ConnectionManager ConnectRelay(SteamId serverId, int virtualport, IConnectionManager iface)
        {
            var clientConn = new Channel { Id = nextId++, LocalId = SteamClient.SteamId, RemoteId = serverId,
                                           IsHostSide = false };
            var hostConn = new Channel { Id = nextId++, LocalId = serverId, RemoteId = SteamClient.SteamId,
                                         IsHostSide = true, PeerConnId = clientConn.Id };
            clientConn.PeerConnId = hostConn.Id;
            channels[clientConn.Id] = clientConn;
            channels[hostConn.Id] = hostConn;
            var mgr = new ConnectionManager { Connection = new Connection { Id = clientConn.Id },
                                              Interface = iface };
            hostSocket.Interface.OnConnecting(new Connection { Id = hostConn.Id },
                                              new ConnectionInfo { Identity = new NetIdentity {
                                                  IsSteamId = true, SteamId = clientConn.LocalId
                                              } });
            return mgr;
        }
        public static Result AcceptConnection(uint id)
        {
            if (!channels.TryGetValue(id, out var ch) || ch.Closed)
                return Result.Fail;
            ch.Accepted = true;
            AcceptedIds.Add(id);
            if (ch.IsHostSide && hostSocket != null)
            {
                hostSocket.Interface.OnConnected(new Connection { Id = ch.Id },
                                                 new ConnectionInfo { Identity = new NetIdentity {
                                                     IsSteamId = true, SteamId = ch.RemoteId
                                                 } });
                var peer = channels[ch.PeerConnId];
                peer.Accepted = true;
                activeClientMgr?.Interface.OnConnected(new ConnectionInfo { Identity = new NetIdentity {
                    IsSteamId = true, SteamId = peer.RemoteId
                } });
            }
            return Result.OK;
        }
        public static ConnectionManager activeClientMgr;
        public static void RegisterClient(ConnectionManager mgr) => activeClientMgr = mgr;
        public static bool CloseConnection(uint id)
        {
            if (channels.TryGetValue(id, out var ch) && !ch.Closed)
            {
                ch.Closed = true;
                ClosedIds.Add(id);
                if (ch.PeerConnId != 0 && channels.TryGetValue(ch.PeerConnId, out var peer) && !peer.Closed)
                {
                    if (peer.IsHostSide)
                        hostSocket?.Interface.OnDisconnected(
                            new Connection { Id = peer.Id },
                            new ConnectionInfo { Identity = new NetIdentity {
                                IsSteamId = true, SteamId = peer.RemoteId
                            } });
                    else
                        activeClientMgr?.Interface.OnDisconnected(
                            new ConnectionInfo { Identity = new NetIdentity {
                                IsSteamId = true, SteamId = peer.RemoteId
                            } });
                }
            }
            return true;
        }
        public static void CloseSocket(uint id)
        {
            if (hostSocket != null && hostSocket.Socket.Id == id)
                hostSocket = null;
        }
        public static Result Send(uint id, byte[] data, SendType flags)
        {
            if (!channels.TryGetValue(id, out var ch) || ch.Closed)
                return Result.Fail;
            SentFlags.Add(flags);
            if (channels.TryGetValue(ch.PeerConnId, out var peer) && !peer.Closed)
            {
                var copy = new byte[data.Length];
                Buffer.BlockCopy(data, 0, copy, 0, data.Length);
                peer.Inbox.Enqueue(new QueuedPacket { Sender = ch.LocalId, Data = copy, Flags = flags,
                                                      ConnectionId = peer.Id });
            }
            return Result.OK;
        }
        public static void InjectRaw(bool toHost, SteamId sender, byte[] data)
        {
            var ch = channels.Values.First(c => c.IsHostSide == toHost && c.Accepted && !c.Closed);
            ch.Inbox.Enqueue(new QueuedPacket { Sender = sender, Data = data, Flags = SendType.Reliable,
                                                ConnectionId = ch.Id });
        }
        public static uint InjectForeignConnect(SteamId foreignId)
        {
            var ch = new Channel { Id = nextId++, LocalId = 1, RemoteId = foreignId, IsHostSide = true };
            channels[ch.Id] = ch;
            hostSocket.Interface.OnConnecting(new Connection { Id = ch.Id },
                                              new ConnectionInfo { Identity = new NetIdentity {
                                                  IsSteamId = true, SteamId = foreignId
                                              } });
            return ch.Id;
        }
        public static int DrainHost(uint socketId, ISocketManager iface, int max)
        {
            int count = 0;
            foreach (var ch in channels.Values.Where(c => c.IsHostSide && !c.Closed).ToArray())
            {
                while (count < max && ch.Inbox.TryDequeue(out var pkt))
                {
                    var ptr = Marshal.AllocHGlobal(pkt.Data.Length);
                    try
                    {
                        Marshal.Copy(pkt.Data, 0, ptr, pkt.Data.Length);
                        iface.OnMessage(new Connection { Id = ch.Id },
                                        new NetIdentity { IsSteamId = true, SteamId = pkt.Sender }, ptr,
                                        pkt.Data.Length, count, 0, 0);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(ptr);
                    }
                    count++;
                }
            }
            return count;
        }
        public static int DrainClient(uint connId, IConnectionManager iface, int max)
        {
            if (!channels.TryGetValue(connId, out var ch) || ch.Closed)
                return 0;
            int count = 0;
            while (count < max && ch.Inbox.TryDequeue(out var pkt))
            {
                var ptr = Marshal.AllocHGlobal(pkt.Data.Length);
                try
                {
                    Marshal.Copy(pkt.Data, 0, ptr, pkt.Data.Length);
                    iface.OnMessage(ptr, pkt.Data.Length, count, 0, 0);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
                count++;
            }
            return count;
        }
        public static void TriggerHostDisconnect()
        {
            var ch = channels.Values.First(c => c.IsHostSide && c.Accepted && !c.Closed);
            hostSocket?.Interface.OnDisconnected(new Connection { Id = ch.Id },
                                                 new ConnectionInfo { Identity = new NetIdentity {
                                                     IsSteamId = true, SteamId = ch.RemoteId
                                                 } });
        }
    }
}
class Check
{
    static void Assert(bool ok, string label)
    {
        if (!ok)
            throw new Exception(label);
        Console.WriteLine("PASS " + label);
    }
    static void Main()
    {
        Assert(Link.Newer(0, uint.MaxValue) && !Link.Newer(99, 100) && !Link.Newer(101, 101),
               "cursor wrap, stale and duplicate sequences");
        using var host = new Link();
        using var client = new Link();
        host.OpenSteam(0, "1.28.81");
        Assert(SteamNetworkingUtils.RelayInitCount >= 1, "relay network access initialized");
        host.Pump();
        SteamClient.SteamId = 2;
        using (var mismatch = new Link())
        {
            mismatch.OpenSteam(99, "1.27.0");
            Assert(mismatch.Closed, "version mismatch");
        }
        client.OpenSteam(99, "1.28.81");
        client.Pump();
        SteamNetworkingSockets.activeClientMgr =
            (ConnectionManager)typeof(Link)
                .GetField("client",
                          System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .GetValue(client);
        // Simulate a foreign peer trying to connect to the host's relay socket.
        uint foreignConn = SteamNetworkingSockets.InjectForeignConnect(3);
        SteamClient.SteamId = 1;
        host.Pump();
        Assert(SteamNetworkingSockets.ClosedIds.Contains(foreignConn) &&
                   !SteamNetworkingSockets.AcceptedIds.Contains(foreignConn),
               "foreign connection rejected and closed");
        // Now accept the real client and complete Hello/Welcome handshake.
        SteamClient.SteamId = 2;
        client.Pump();
        SteamClient.SteamId = 1;
        host.Pump();
        SteamClient.SteamId = 2;
        client.Pump();
        Assert(host.Ready && client.Ready, "lobby handshake");
        // Inject foreign sender and wrong lobby id packets onto the active connection.
        var bad = new byte[9];
        bad[0] = 99;
        bad[8] = 2;
        SteamNetworkingSockets.InjectRaw(true, 3, bad);
        bad = new byte[9];
        bad[0] = 98;
        bad[8] = 2;
        SteamNetworkingSockets.InjectRaw(true, 2, bad);
        SteamClient.SteamId = 1;
        host.Pump();
        Assert(!host.Receive(out _), "foreign peer and stale lobby ignored");
        SteamNetworkingSockets.SentFlags.Clear();
        for (int i = 0; i < 20; i++)
            host.Send(new byte[] { 3, (byte)i }, true);
        host.Send(new byte[] { 4, 17 }, true);
        host.Send(new byte[] { 1, 42 });
        Assert(SteamNetworkingSockets.SentFlags.Contains(SendType.Unreliable | SendType.NoDelay |
                                                         SendType.NoNagle),
               "cursor uses unreliable nodelay");
        Assert(SteamNetworkingSockets.SentFlags.Contains(SendType.Reliable | SendType.NoNagle),
               "events and snapshots use reliable nonagle");
        SteamClient.SteamId = 2;
        client.Pump();
        int n = 0;
        bool sawCursor = false;
        while (client.Receive(out var frame))
        {
            if (frame[0] == 4)
                sawCursor = frame[1] == 17;
            else if (frame[0] == 3)
                n++;
            else
                Assert(frame[1] == 42, "event survives backpressure");
        }
        Assert(sawCursor, "cursor bypasses physics backlog");
        Assert(n == 8, "bounded outstanding frames");
        Assert(host.SteamCongested, "congestion reported when outstanding frames high");
        SteamClient.SteamId = 1;
        host.Pump();
        Assert(!host.SteamCongested, "congestion clears after ACKs");
        host.Send(new byte[] { 3, 50 }, true);
        SteamClient.SteamId = 2;
        client.Pump();
        Assert(client.Receive(out var f) && f[1] == 50, "ACK resumes snapshots");
        // Verify MapSync (35), MapReady (36), and KeepAlive (37) keep lobby alive past 20s timeout.
        host.Send(new byte[] { 35, 1, 0, 0, 0 });
        SteamClient.SteamId = 2;
        client.Pump();
        Assert(client.Receive(out var ms) && ms[0] == 35, "MapSync (35) delivered");
        client.Send(new byte[] { 36, 1, 0, 0, 0 });
        SteamClient.SteamId = 1;
        host.Pump();
        Assert(host.Receive(out var mr) && mr[0] == 36, "MapReady (36) delivered");
        for (int step = 1; step <= 12; step++)
        {
            Time.realtimeSinceStartup = step * 2f;
            host.Send(new byte[] { 37 });
            client.Send(new byte[] { 37 });
            SteamClient.SteamId = 2;
            client.Pump();
            while (client.Receive(out _)) { }
            SteamClient.SteamId = 1;
            host.Pump();
            while (host.Receive(out _)) { }
        }
        Assert(!host.Closed && !client.Closed && host.Ready && client.Ready,
               "KeepAlive (37) prevents 20s lobby timeout");
        // Verify AudioLoop (38), Drive (39), and WallBloodFx (40) deliver cleanly.
        host.Send(new byte[] { 38, 1, 0 });
        SteamClient.SteamId = 2;
        client.Pump();
        Assert(client.Receive(out var al) && al[0] == 38, "AudioLoop (38) delivered");
        client.Send(new byte[] { 39, 1, 0, 0, 0 });
        SteamClient.SteamId = 1;
        host.Pump();
        Assert(host.Receive(out var dr) && dr[0] == 39, "Drive (39) delivered");
        host.Send(new byte[] { 40, 1, 0 });
        SteamClient.SteamId = 2;
        client.Pump();
        Assert(client.Receive(out var wb) && wb[0] == 40, "WallBloodFx (40) delivered");
        SteamNetworkingSockets.TriggerHostDisconnect();
        SteamClient.SteamId = 1;
        host.Pump();
        Assert(host.Closed, "OnDisconnected closes link");
    }
}

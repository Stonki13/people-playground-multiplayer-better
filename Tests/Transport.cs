// In-memory SteamNetworkingSockets API + real loopback LAN TCP tests for PlayLink 12-player transport.
// Excluded from the plugin build.
using System.Diagnostics;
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
    public struct ConnectionStatus
    {
        public int Ping { get; set; }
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
        public ConnectionStatus QuickStatus() => new ConnectionStatus { Ping = 17 };
    }
    public struct Lobby
    {
        public static int LastCreatedMaxMembers;
        public static List<Friend> ActiveMembers = new();
        static string metadata;

        public SteamId Id => 99;
        public Friend Owner => new Friend(1, "HostSteam");
        public IEnumerable<Friend> Members => ActiveMembers.ToArray();
        public bool SetPrivate() => true;
        public bool SetJoinable(bool b) => true;
        public bool InviteFriend(ulong id) => true;
        public bool SetData(string key, string value)
        {
            metadata = value;
            return true;
        }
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
        Fail = 2,
        NoConnection = 3,
        InvalidParam = 8,
        Busy = 10,
        InvalidState = 11,
        LimitExceeded = 25,
        Ignored = 41
    }
    public readonly record struct SteamId(ulong Value)
    {
        public static implicit operator SteamId(ulong v) => new SteamId(v);
        public static implicit operator ulong(SteamId id) => id.Value;
    }
    public record struct Friend(SteamId Id, string DisplayName = "Peer")
    {
        public string Name => DisplayName;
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
        public static string Name = "HostSteam";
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
        public static Task<Lobby?> CreateLobbyAsync(int n)
        {
            Lobby.LastCreatedMaxMembers = n;
            return Task.FromResult<Lobby?>(new Lobby());
        }
        public static Task<Lobby?> JoinLobbyAsync(ulong id) => Task.FromResult<Lobby?>(new Lobby());
    }
    public static class SteamNetworkingUtils
    {
        public static int RelayInitCount;
        public static int SendBufferSize { get; set; } = 524288;
        public static int SendRateMin { get; set; } = 131072;
        public static int SendRateMax { get; set; } = 524288;
        public static int NagleTime { get; set; } = 5000;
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
        static readonly Dictionary<uint, ConnectionManager> clientMgrs = new();
        public static readonly List<SendType> SentFlags = new();
        public static readonly List<uint> ClosedIds = new();
        public static readonly List<uint> AcceptedIds = new();
        public static Result NextSendResult = Result.OK;

        public static void Reset()
        {
            nextId = 1;
            hostSocket = null;
            channels.Clear();
            clientMgrs.Clear();
            SentFlags.Clear();
            ClosedIds.Clear();
            AcceptedIds.Clear();
            NextSendResult = Result.OK;
        }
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
            clientMgrs[clientConn.Id] = mgr;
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
                if (clientMgrs.TryGetValue(peer.Id, out var mgr))
                    mgr.Interface.OnConnected(new ConnectionInfo { Identity = new NetIdentity {
                        IsSteamId = true, SteamId = peer.RemoteId
                    } });
            }
            return Result.OK;
        }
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
                    else if (clientMgrs.TryGetValue(peer.Id, out var mgr))
                        mgr.Interface.OnDisconnected(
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
            if (NextSendResult != Result.OK)
            {
                var r = NextSendResult;
                NextSendResult = Result.OK;
                return r;
            }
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
        public static void TriggerHostDisconnect(SteamId remoteId)
        {
            var ch = channels.Values.First(c => c.IsHostSide && c.Accepted && !c.Closed &&
                                                c.RemoteId == remoteId);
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

    static bool WaitUntil(Func<bool> pred, int timeoutMs = 4000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (pred())
                return true;
            Thread.Sleep(10);
        }
        return pred();
    }

    static void PumpAll(Link host, params (SteamId id, Link link)[] guests)
    {
        SteamClient.SteamId = 1;
        host.Pump();
        foreach (var g in guests)
        {
            if (g.link != null && !g.link.Closed)
            {
                SteamClient.SteamId = g.id;
                g.link.Pump();
            }
        }
        SteamClient.SteamId = 1;
        host.Pump();
        foreach (var g in guests)
        {
            if (g.link != null && !g.link.Closed)
            {
                SteamClient.SteamId = g.id;
                g.link.Pump();
            }
        }
    }

    static List<(int peerId, byte[] frame)> DrainAll(Link link)
    {
        var list = new List<(int, byte[])>();
        while (link.Receive(out int pid, out var f))
            list.Add((pid, f));
        return list;
    }

    static void TestSteamMultiPeer()
    {
        SteamNetworkingSockets.Reset();
        Lobby.ActiveMembers = new List<Friend>
        {
            new Friend(1, "HostSteam"),
            new Friend(2, "Alice"),
            new Friend(3, "Bob"),
            new Friend(4, "Carol"),
            new Friend(5, "Dave")
        };
        Time.realtimeSinceStartup = 0f;

        using var host = new Link();
        SteamClient.SteamId = 1;
        SteamClient.Name = "HostSteam";
        host.OpenSteam(0, "1.28.81", "HostSteam");
        Assert(Lobby.LastCreatedMaxMembers == 12 && Link.MaxPlayers == 12, "Steam lobby created with 12 slots");
        Assert(SteamNetworkingUtils.RelayInitCount >= 1, "relay network access initialized");
        Assert(SteamNetworkingUtils.SendRateMax >= 4194304 && SteamNetworkingUtils.NagleTime == 0,
               "Steam send rate raised and Nagle disabled");
        host.Pump();

        SteamClient.SteamId = 2;
        using (var mismatch = new Link())
        {
            mismatch.OpenSteam(99, "1.27.0");
            Assert(mismatch.Closed, "version mismatch");
        }

        // Foreign peer (not in Lobby.ActiveMembers) must be rejected and closed.
        uint foreignConn = SteamNetworkingSockets.InjectForeignConnect(999);
        SteamClient.SteamId = 1;
        host.Pump();
        Assert(SteamNetworkingSockets.ClosedIds.Contains(foreignConn) &&
                   !SteamNetworkingSockets.AcceptedIds.Contains(foreignConn),
               "foreign connection rejected and closed");

        using var g1 = new Link();
        using var g2 = new Link();
        using var g3 = new Link();
        SteamClient.SteamId = 2; g1.OpenSteam(99, "1.28.81", "Alice");
        SteamClient.SteamId = 3; g2.OpenSteam(99, "1.28.81", "Bob");
        SteamClient.SteamId = 4; g3.OpenSteam(99, "1.28.81", "Carol");
        PumpAll(host, (2, g1), (3, g2), (4, g3));
        PumpAll(host, (2, g1), (3, g2), (4, g3));

        Assert(host.Ready && g1.Ready && g2.Ready && g3.Ready, "Steam 3-guest lobby handshake");
        Assert(host.LocalPeerId == 0 && host.PeerCount == 3, "Steam host peer count is 3");
        var peerIds = new[] { g1.LocalPeerId, g2.LocalPeerId, g3.LocalPeerId };
        Assert(peerIds.Distinct().Count() == 3 && peerIds.All(id => id >= 1 && id <= 11),
               "Steam guests assigned unique peerIds 1..11");
        var joined = new List<int>();
        while (host.DequeuePeerJoined(out int j)) joined.Add(j);
        Assert(joined.Count == 3 && joined.OrderBy(x => x).SequenceEqual(peerIds.OrderBy(x => x)),
               "Steam DequeuePeerJoined emitted all 3 guests");

        // Inject foreign sender and wrong lobby id packets.
        var bad = new byte[9]; bad[0] = 99; bad[8] = 2;
        SteamNetworkingSockets.InjectRaw(true, 999, bad);
        bad = new byte[9]; bad[0] = 98; bad[8] = 2;
        SteamNetworkingSockets.InjectRaw(true, 2, bad);
        SteamClient.SteamId = 1; host.Pump();
        Assert(!host.Receive(out _), "foreign peer and stale lobby ignored");

        // Test Send (broadcast), SendTo, and SendExcept on Steam.
        host.Send(new byte[] { 10, 1 });
        host.SendTo(g2.LocalPeerId, new byte[] { 10, 2 });
        host.SendExcept(g2.LocalPeerId, new byte[] { 10, 3 });
        PumpAll(host, (2, g1), (3, g2), (4, g3));
        var r1 = DrainAll(g1); var r2 = DrainAll(g2); var r3 = DrainAll(g3);
        Assert(r1.Select(x => x.frame[1]).SequenceEqual(new byte[] { 1, 3 }) &&
                   r2.Select(x => x.frame[1]).SequenceEqual(new byte[] { 1, 2 }) &&
                   r3.Select(x => x.frame[1]).SequenceEqual(new byte[] { 1, 3 }),
               "Steam SendAll / SendTo / SendExcept routing");

        // Congestion, unreliable cursor/pointer flags, and ACK isolation on Steam.
        SteamNetworkingSockets.SentFlags.Clear();
        for (int i = 0; i < 20; i++)
            host.SendTo(g1.LocalPeerId, new byte[] { 3, (byte)i }, true);
        host.SendTo(g1.LocalPeerId, new byte[] { 4, 17 }, true);
        host.SendTo(g1.LocalPeerId, new byte[] { 5, 19 }, true);
        host.SendTo(g1.LocalPeerId, new byte[] { 49, 11 }, true);
        g1.Send(new byte[] { 50, 12 }, true);
        host.SendTo(g1.LocalPeerId, new byte[] { 1, 42 });
        host.SendTo(g2.LocalPeerId, new byte[] { 3, 77 }, true);
        Assert(SteamNetworkingSockets.SentFlags.Contains(SendType.Unreliable | SendType.NoDelay |
                                                         SendType.NoNagle),
               "cursor/pointer use unreliable nodelay");
        Assert(SteamNetworkingSockets.SentFlags.Contains(SendType.Unreliable | SendType.NoNagle),
               "StateU/StateAck use unreliable without nodelay");
        Assert(SteamNetworkingSockets.SentFlags.Contains(SendType.Reliable | SendType.NoNagle),
               "events and snapshots use reliable nonagle");
        Assert(host.IsPeerCongested(g1.LocalPeerId) && !host.IsPeerCongested(g2.LocalPeerId),
               "Steam congestion isolated per peer");
        Assert(host.SteamCongested, "congestion reported when any peer outstanding high");

        SteamClient.SteamId = 2; g1.Pump();
        int n = 0; bool sawCursor = false, sawPointer = false, sawStateU = false;
        while (g1.Receive(out var frame))
        {
            if (frame[0] == 4) sawCursor = frame[1] == 17;
            else if (frame[0] == 5) sawPointer = frame[1] == 19;
            else if (frame[0] == 49) sawStateU = frame[1] == 11;
            else if (frame[0] == 3) n++;
            else Assert(frame[1] == 42, "event survives backpressure");
        }
        Assert(sawCursor && sawPointer && sawStateU, "cursor, pointer, and StateU bypass physics backlog");
        Assert(n == 8, "bounded outstanding frames");
        SteamClient.SteamId = 1; host.Pump();
        var ackCheck = DrainAll(host);
        Assert(ackCheck.Any(x => x.frame[0] == 50 && x.frame[1] == 12), "StateAck delivered unreliably");
        SteamClient.SteamId = 3; g2.Pump();
        Assert(g2.Receive(out var g2s) && g2s[0] == 3 && g2s[1] == 77,
               "uncongested peer still receives snapshots");

        SteamClient.SteamId = 1; host.Pump();
        Assert(!host.SteamCongested, "congestion clears after ACKs");
        host.SendTo(g1.LocalPeerId, new byte[] { 3, 50 }, true);
        SteamClient.SteamId = 2; g1.Pump();
        Assert(g1.Receive(out var f) && f[1] == 50, "ACK resumes snapshots");

        // Verify transient LimitExceeded skips snapshot without disconnecting peer, while NoConnection closes.
        int g1Id = g1.LocalPeerId;
        SteamNetworkingSockets.NextSendResult = Result.LimitExceeded;
        host.SendTo(g1Id, new byte[] { 3, 51 }, true);
        Assert(host.Peers().Any(p => p.Id == g1Id), "transient LimitExceeded does not disconnect peer");
        using (var gDrop = new Link())
        {
            Lobby.ActiveMembers.Add(new Friend(6, "DropMe"));
            SteamClient.SteamId = 6;
            gDrop.OpenSteam(99, "1.28.81", "DropMe");
            PumpAll(host, (2, g1), (3, g2), (4, g3), (6, gDrop));
            PumpAll(host, (2, g1), (3, g2), (4, g3), (6, gDrop));
            DrainAll(host); DrainAll(gDrop);
            int dropId = gDrop.LocalPeerId;
            Assert(host.Peers().Any(p => p.Id == dropId), "drop guest connected");
            SteamNetworkingSockets.NextSendResult = Result.NoConnection;
            host.SendTo(dropId, new byte[] { 3, 52 }, true);
            Assert(!host.Peers().Any(p => p.Id == dropId), "NoConnection disconnects peer");
            Lobby.ActiveMembers.RemoveAll(fr => fr.Id == 6);
            SteamClient.SteamId = 1; host.Pump();
            DrainAll(host);
            while (host.DequeuePeerJoined(out _)) { }
            while (host.DequeuePeerLeft(out _)) { }
        }

        // Verify opcodes 35..42 and KeepAlive preventing 20s timeout.
        host.SendTo(g1.LocalPeerId, new byte[] { 35, 1, 0, 0, 0 });
        SteamClient.SteamId = 2; g1.Pump();
        Assert(g1.Receive(out var ms) && ms[0] == 35, "MapSync (35) delivered");

        // Verify 200 KB PasteChunk (op 48) reliable frame arrives intact on Steam.
        var bigChunk = new byte[200 * 1024];
        bigChunk[0] = 48;
        bigChunk[1] = 0x5A;
        bigChunk[bigChunk.Length - 1] = 0xA5;
        SteamClient.SteamId = 2;
        g1.Send(bigChunk, false);
        PumpAll(host, (2, g1), (3, g2), (4, g3));
        var bigRecv = DrainAll(host);
        Assert(bigRecv.Any(x => x.peerId == g1.LocalPeerId && x.frame.Length == bigChunk.Length &&
                                x.frame[0] == 48 && x.frame[1] == 0x5A &&
                                x.frame[x.frame.Length - 1] == 0xA5),
               "Steam 200 KB PasteChunk (48) delivered intact");
        g1.Send(new byte[] { 36, 1, 0, 0, 0 });
        SteamClient.SteamId = 1; host.Pump();
        Assert(host.Receive(out int mrPeer, out var mr) && mrPeer == g1.LocalPeerId && mr[0] == 36,
               "MapReady (36) delivered with peerId");

        for (int step = 1; step <= 12; step++)
        {
            Time.realtimeSinceStartup = step * 2f;
            host.Send(new byte[] { 37 });
            g1.Send(new byte[] { 37 });
            g2.Send(new byte[] { 37 });
            g3.Send(new byte[] { 37 });
            PumpAll(host, (2, g1), (3, g2), (4, g3));
            DrainAll(host); DrainAll(g1); DrainAll(g2); DrainAll(g3);
        }
        Assert(!host.Closed && !g1.Closed && !g2.Closed && !g3.Closed,
               "KeepAlive (37) prevents 20s lobby timeout across 3 guests");

        host.SendTo(g1.LocalPeerId, new byte[] { 38, 1, 0 });
        host.SendTo(g1.LocalPeerId, new byte[] { 40, 1, 0 });
        host.SendTo(g1.LocalPeerId, new byte[] { 41, 1, 0 });
        host.SendTo(g1.LocalPeerId, new byte[] { 42, 1, 0 });
        host.SendTo(g1.LocalPeerId, new byte[] { 44, 1, 0 });
        host.SendTo(g1.LocalPeerId, new byte[] { 45, 1, 0 });
        host.SendTo(g1.LocalPeerId, new byte[] { 47, 1, 0 });
        g1.Send(new byte[] { 39, 1, 0, 0, 0 });
        g1.Send(new byte[] { 43, 1, 0, 0, 0 });
        g1.Send(new byte[] { 46, 1, 0, 0, 0 });
        PumpAll(host, (2, g1), (3, g2), (4, g3));
        var ops = DrainAll(g1).Select(x => x.frame[0]).ToHashSet();
        Assert(ops.Contains(38) && ops.Contains(40) && ops.Contains(41) && ops.Contains(42),
               "AudioLoop (38), WallBloodFx (40), PermsSync (41), ModList (42) delivered");
        Assert(ops.Contains(44) && ops.Contains(45) && ops.Contains(47),
               "LiquidFx (44), DisplaySync (45), ChatOp (47) delivered");
        var hostOps = DrainAll(host).Select(x => x.frame[0]).ToHashSet();
        Assert(hostOps.Contains(39) && hostOps.Contains(43) && hostOps.Contains(46),
               "Drive (39), PowerOp (43), DialogSync (46) delivered");

        // Kick g2 while g1 and g3 stay connected.
        int kickedId = g2.LocalPeerId;
        host.Kick(kickedId, "steam kick");
        PumpAll(host, (2, g1), (3, g2), (4, g3));
        Assert(g2.Closed && g2.Status.Contains("steam kick"), "Steam Kick disconnects target with reason");
        Assert(host.DequeuePeerLeft(out int leftId) && leftId == kickedId, "Steam DequeuePeerLeft emitted");
        Assert(host.PeerCount == 2 && host.Ready && !g1.Closed && !g3.Closed,
               "Steam host and remaining guests stay connected after Kick");

        // Late joiner (Dave) joins after kick.
        using var g4 = new Link();
        SteamClient.SteamId = 5; g4.OpenSteam(99, "1.28.81", "Dave");
        PumpAll(host, (2, g1), (4, g3), (5, g4));
        PumpAll(host, (2, g1), (4, g3), (5, g4));
        Assert(g4.Ready && host.PeerCount == 3 && g4.LocalPeerId == kickedId,
               "Steam late joiner connects and reuses freed peerId");
        Assert(host.DequeuePeerJoined(out int lateJoined) && lateJoined == g4.LocalPeerId,
               "Steam DequeuePeerJoined emitted for late joiner");

        // Disconnect one peer does not close host lobby.
        SteamNetworkingSockets.TriggerHostDisconnect(2);
        PumpAll(host, (2, g1), (4, g3), (5, g4));
        Assert(!host.Closed && host.PeerCount == 2 && host.Ready,
               "Steam single peer disconnect keeps host lobby alive");
        // Disconnect remaining peers leaves host lobby open with Ready = false.
        SteamNetworkingSockets.TriggerHostDisconnect(4);
        SteamNetworkingSockets.TriggerHostDisconnect(5);
        PumpAll(host, (2, g1), (4, g3), (5, g4));
        Assert(!host.Closed && host.PeerCount == 0 && !host.Ready,
               "Steam all peers left sets Ready=false without closing host");
    }

    static void TestLanMultiPeer()
    {
        const string ver = "1.28.81";
        using var host = new Link();
        host.Start("127.0.0.1", ver, true, "LanHost");
        Assert(host.LocalPeerId == 0 && !host.Ready && host.PeerCount == 0,
               "LAN host starts with peerId=0 and Ready=false");

        // Wrong invite token rejected cleanly without closing host.
        using (var badInvite = new Link())
        {
            badInvite.Start("127.0.0.1/" + new string('0', 32), ver, false, "Intruder");
            Assert(WaitUntil(() => badInvite.Closed), "LAN wrong invite rejected");
        }
        Assert(!host.Closed && host.PeerCount == 0, "LAN host unaffected by rejected invite");

        using var c1 = new Link();
        using var c2 = new Link();
        using var c3 = new Link();
        c1.Start(host.Code, ver, false, "Alice");
        c2.Start(host.Code, ver, false, "Bob");
        c3.Start(host.Code, ver, false, "Carol");

        Assert(WaitUntil(() => c1.Ready && c2.Ready && c3.Ready && host.PeerCount == 3),
               "LAN 3 concurrent clients connected");
        Assert(host.Ready, "LAN host Ready=true when PeerCount > 0");
        var ids = new[] { c1.LocalPeerId, c2.LocalPeerId, c3.LocalPeerId };
        Assert(ids.Distinct().Count() == 3 && ids.All(i => i >= 1 && i <= 11),
               "LAN clients assigned unique peerIds 1..11");
        var peers = host.Peers();
        Assert(peers.Length == 3 &&
                   peers.Select(p => p.Name).OrderBy(n => n).SequenceEqual(new[] { "Alice", "Bob", "Carol" }),
               "LAN host Peers() snapshot contains all 3 named guests");

        var joined = new List<int>();
        while (host.DequeuePeerJoined(out int j)) joined.Add(j);
        Assert(joined.Count == 3, "LAN DequeuePeerJoined emitted 3 guests");

        // Verify Receive(out int peerId, out byte[] frame) identifies sender.
        c1.Send(new byte[] { 20, 11 });
        c2.Send(new byte[] { 20, 22 });
        c3.Send(new byte[] { 20, 33 });
        var fromHost = new Dictionary<int, byte>();
        Assert(WaitUntil(() =>
        {
            while (host.Receive(out int pid, out var f))
                fromHost[pid] = f[1];
            return fromHost.Count == 3;
        }), "LAN host Receive(out peerId, out frame) got all 3 senders");
        Assert(fromHost[c1.LocalPeerId] == 11 && fromHost[c2.LocalPeerId] == 22 &&
                   fromHost[c3.LocalPeerId] == 33,
               "LAN sender peerIds match exact client LocalPeerIds");

        // Verify Send (all), SendTo, SendExcept.
        host.Send(new byte[] { 21, 1 });
        host.SendTo(c2.LocalPeerId, new byte[] { 21, 2 });
        host.SendExcept(c2.LocalPeerId, new byte[] { 21, 3 });
        var l1 = new List<byte>(); var l2 = new List<byte>(); var l3 = new List<byte>();
        Assert(WaitUntil(() =>
        {
            while (c1.Receive(out var f)) l1.Add(f[1]);
            while (c2.Receive(out var f)) l2.Add(f[1]);
            while (c3.Receive(out var f)) l3.Add(f[1]);
            return l1.Count == 2 && l2.Count == 2 && l3.Count == 2;
        }), "LAN SendAll / SendTo / SendExcept delivered");
        Assert(l1.SequenceEqual(new byte[] { 1, 3 }) && l2.SequenceEqual(new byte[] { 1, 2 }) &&
                   l3.SequenceEqual(new byte[] { 1, 3 }),
               "LAN SendAll / SendTo / SendExcept exact routing");

        // Kick c2 while c1 and c3 stay connected.
        int kickedId = c2.LocalPeerId;
        host.Kick(kickedId, "lan kick test");
        Assert(WaitUntil(() => c2.Closed), "LAN kicked client disconnected");
        Assert(c2.Status.Contains("lan kick test"), "LAN kicked client received kick reason");
        Assert(host.DequeuePeerLeft(out int left) && left == kickedId, "LAN DequeuePeerLeft emitted");
        Assert(host.PeerCount == 2 && host.Ready && !c1.Closed && !c3.Closed,
               "LAN remaining clients stay connected after Kick");

        // Remaining clients still talk to host.
        host.Send(new byte[] { 22, 99 });
        Assert(WaitUntil(() =>
        {
            bool ok1 = false, ok3 = false;
            while (c1.Receive(out var f)) if (f[1] == 99) ok1 = true;
            while (c3.Receive(out var f)) if (f[1] == 99) ok3 = true;
            return ok1 || ok3;
        }), "LAN traffic continues after Kick");

        // Verify 200 KB PasteChunk (op 48) reliable frame arrives intact on LAN.
        var lanChunk = new byte[200 * 1024];
        lanChunk[0] = 48;
        lanChunk[1] = 0x3C;
        lanChunk[lanChunk.Length - 1] = 0xC3;
        c1.Send(lanChunk, false);
        Assert(WaitUntil(() => DrainAll(host).Any(x => x.peerId == c1.LocalPeerId &&
                                                       x.frame.Length == lanChunk.Length &&
                                                       x.frame[0] == 48 && x.frame[1] == 0x3C &&
                                                       x.frame[x.frame.Length - 1] == 0xC3)),
               "LAN 200 KB PasteChunk (48) delivered intact");

        // Late joiner connects AFTER kick and reuses freed peerId.
        using var late = new Link();
        late.Start(host.Code, ver, false, "Dave");
        Assert(WaitUntil(() => late.Ready && host.PeerCount == 3), "LAN late joiner connected");
        Assert(late.LocalPeerId == kickedId, "LAN late joiner reused freed peerId");
        Assert(host.DequeuePeerJoined(out int lateId) && lateId == late.LocalPeerId,
               "LAN DequeuePeerJoined emitted for late joiner");

        // Verify full 12-player capacity (11 LAN guests + 1 host), and 12th guest rejected cleanly.
        var extras = new List<Link>();
        try
        {
            for (int i = 0; i < 8; i++)
            {
                var ex = new Link();
                ex.Start(host.Code, ver, false, "Extra" + i);
                extras.Add(ex);
            }
            Assert(WaitUntil(() => extras.All(x => x.Ready) && host.PeerCount == 11, 6000),
                   "LAN full 12-player lobby (host + 11 guests)");
            using var overflow = new Link();
            overflow.Start(host.Code, ver, false, "TooMany");
            Assert(WaitUntil(() => overflow.Closed) && overflow.Status.Contains("full"),
                   "LAN 12th guest rejected with lobby full");
            Assert(host.PeerCount == 11 && !c1.Closed && !c3.Closed && !late.Closed,
                   "LAN all 11 guests unaffected by overflow rejection");
        }
        finally
        {
            foreach (var ex in extras)
                ex.Dispose();
        }
    }

    static void Main()
    {
        Assert(Link.Newer(0, uint.MaxValue) && !Link.Newer(99, 100) && !Link.Newer(101, 101),
               "cursor wrap, stale and duplicate sequences");
        TestSteamMultiPeer();
        TestLanMultiPeer();
        Console.WriteLine("ALL 12-PLAYER TRANSPORT TESTS PASSED");
    }
}

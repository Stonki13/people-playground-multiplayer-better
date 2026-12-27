using System;
using System.Linq;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

using Steamworks;
using Steamworks.Data;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Link
    {
        const int VirtualPort = 172;
        const byte Hello = 240, Welcome = 241, Ack = 242, Bye = 243;
        // Steam is initialized and pumped by People Playground. Never initialize or shut down its client
        // here.
        Lobby lobby;
        SocketManager socket;
        ConnectionManager client;
        Connection activeConnection;
        ulong peerId;
        bool joined, helloSent, transportConnected, nameRequested;
        string version;
        float deadline, lastMessage, pumpNow;
        // Cap reliable frames in flight so that a slow connection drops intermediate poses.
        int outstanding;
        struct IncomingConn
        {
            public Connection connection;
            public ulong sender;
        }
        readonly ConcurrentQueue<IncomingConn> incomingQueue = new ConcurrentQueue<IncomingConn>();
        readonly ConcurrentQueue<Connection> connectedQueue = new ConcurrentQueue<Connection>(),
                                             disconnectedQueue = new ConcurrentQueue<Connection>();
        volatile bool clientConnectedEvent, clientDisconnectedEvent;
        public bool Steam { get; private set; }
        public bool InLobby => joined;
        internal bool SteamCongested => Steam && outstanding >= 4;
        public bool InviteFriend(ulong id) => joined && Host && lobby.InviteFriend(id);
        public void Invite()
        {
            if (joined && Host)
                SteamFriends.OpenGameInviteOverlay(lobby.Id);
        }
        sealed class HostSocket : ISocketManager
        {
            readonly Link link;
            public HostSocket(Link link) => this.link = link;
            public void OnConnecting(Connection connection, ConnectionInfo info)
            {
                if (link.stopped)
                    return;
                ulong sender = info.Identity.IsSteamId ? (ulong)info.Identity.SteamId : 0UL;
                if (link.incomingQueue.Count < 16)
                    link.incomingQueue.Enqueue(new IncomingConn { connection = connection, sender = sender });
                else
                    link.disconnectedQueue.Enqueue(connection);
            }
            public void OnConnected(Connection connection, ConnectionInfo info)
            {
                if (!link.stopped)
                    link.connectedQueue.Enqueue(connection);
            }
            public void OnDisconnected(Connection connection, ConnectionInfo info)
            {
                link.disconnectedQueue.Enqueue(connection);
            }
            public void OnMessage(Connection connection, NetIdentity identity, IntPtr data, int size,
                                  long messageNum, long recvTime, int channel)
            {
                if (link.stopped || connection.Id != link.activeConnection.Id || !identity.IsSteamId ||
                    (ulong)identity.SteamId != link.peerId || size < 9 || size > Max + 8)
                    return;
                var raw = new byte[size];
                Marshal.Copy(data, raw, 0, size);
                link.HandleSteamPacket(raw, link.pumpNow);
            }
        }
        sealed class ClientConnection : IConnectionManager
        {
            readonly Link link;
            public ClientConnection(Link link) => this.link = link;
            public void OnConnecting(ConnectionInfo info)
            {
            }
            public void OnConnected(ConnectionInfo info)
            {
                if (!link.stopped)
                    link.clientConnectedEvent = true;
            }
            public void OnDisconnected(ConnectionInfo info)
            {
                link.clientDisconnectedEvent = true;
            }
            public void OnMessage(IntPtr data, int size, long messageNum, long recvTime, int channel)
            {
                if (link.stopped || size < 9 || size > Max + 8)
                    return;
                var raw = new byte[size];
                Marshal.Copy(data, raw, 0, size);
                link.HandleSteamPacket(raw, link.pumpNow);
            }
        }
        public void OpenSteam(ulong id, string gameVersion)
        {
            if (!SteamworksInitialiser.IsInitialised || !SteamClient.IsLoggedOn)
                throw new Exception("Sign in to Steam first");
            SteamNetworkingUtils.InitRelayNetworkAccess();
            try
            {
                if (SteamNetworkingUtils.SendBufferSize < 1048576)
                    SteamNetworkingUtils.SendBufferSize = 1048576;
            }
            catch
            {
            }
            Steam = true;
            Host = id == 0;
            version = "PL10|" + gameVersion;
            deadline = Time.realtimeSinceStartup + 45;
            Status = Host ? "Creating Steam lobby" : "Joining Steam lobby";
            Open(id);
        }
        async void Open(ulong id)
        {
            try
            {
                Lobby? result = Host ? await SteamMatchmaking.CreateLobbyAsync(2)
                                     : await SteamMatchmaking.JoinLobbyAsync(id);
                if (!result.HasValue)
                    throw new Exception("Steam lobby unavailable");
                lobby = result.Value;
                if (stopped)
                {
                    lobby.Leave();
                    return;
                }
                joined = true;
                Code = ((ulong)lobby.Id).ToString();
                if (Host)
                {
                    if (!lobby.SetPrivate() || !lobby.SetData("playlink", version) ||
                        !lobby.SetJoinable(true))
                        throw new Exception("Steam lobby setup failed");
                    Status = "Invite a Steam friend";
                }
                else
                {
                    if ((ulong)lobby.Id != id || !lobby.Members.Any(f => f.Id == SteamClient.SteamId))
                        throw new Exception("Invite expired or lobby full");
                    if (lobby.GetData("playlink") != version)
                        throw new Exception("Game or PlayLink version mismatch");
                    peerId = lobby.Owner.Id;
                    if (peerId == 0 || peerId == (ulong)SteamClient.SteamId)
                        throw new Exception("Host left");
                    RequestName();
                    Status = "Contacting Steam host";
                }
            }
            catch (Exception e)
            {
                Fail(e.Message);
            }
        }
        void RequestName()
        {
            if (nameRequested || peerId == 0)
                return;
            nameRequested = true;
            try
            {
                SteamFriends.RequestUserInformation(peerId, true);
            }
            catch
            {
            }
        }
        bool Member(ulong id) => id != 0 && id != (ulong)SteamClient.SteamId
                                 && lobby.Members.Any(f => (ulong)f.Id == id);
        public string PeerName =>
            joined ? lobby.Members.FirstOrDefault(f => (ulong)f.Id == peerId).Name : null;
        bool Packet(byte[] body, bool fast = false)
        {
            var conn = Host ? activeConnection : (client != null ? client.Connection : default);
            if (stopped || !transportConnected || conn.Id == 0)
                return false;
            var data = new byte[body.Length + 8];
            BitConverter.GetBytes((ulong)lobby.Id).CopyTo(data, 0);
            Buffer.BlockCopy(body, 0, data, 8, body.Length);
            SendType flags = fast ? (SendType.Unreliable | SendType.NoDelay | SendType.NoNagle)
                                  : (SendType.Reliable | SendType.NoNagle);
            return conn.SendMessage(data, flags, 0) == Result.OK;
        }
        void SteamSend(byte[] bytes, bool transient)
        {
            if (bytes[0] == 4 && transient)
            {
                Packet(bytes, true);
                return;
            }
            if (transient && outstanding >= 8)
                return;
            if (!Packet(bytes, false))
            {
                Fail("Steam send failed");
                return;
            }
            if (bytes[0] == 3)
                outstanding++;
        }
        void HandleSteamPacket(byte[] data, float now)
        {
            if (data.Length < 9 || data.Length > Max + 8 ||
                BitConverter.ToUInt64(data, 0) != (ulong)lobby.Id)
                return;
            lastMessage = now;
            byte op = data[8];
            if (op == Bye)
            {
                Fail("Friend disconnected");
                return;
            }
            if (!Ready)
            {
                if (op != (Host ? Hello : Welcome))
                    return;
                if (Host && !Packet(new[] { Welcome }))
                {
                    Fail("Steam handshake failed");
                    return;
                }
                Ready = true;
                Status = "Steam connected";
                return;
            }
            if (op == Ack)
            {
                if (outstanding > 0)
                    outstanding--;
                return;
            }
            if (op == 3)
                Packet(new[] { Ack });
            if (inbox.Count >= 512)
            {
                Fail("Steam queue full");
                return;
            }
            var body = new byte[data.Length - 8];
            Buffer.BlockCopy(data, 8, body, 0, body.Length);
            inbox.Enqueue(body);
        }
        public void Pump()
        {
            if (!Steam || stopped)
                return;
            pumpNow = Time.realtimeSinceStartup;
            if ((!Ready && (!Host || !joined || peerId != 0) && pumpNow > deadline) ||
                (Ready && pumpNow - lastMessage > 20))
            {
                Fail("Steam connection timed out");
                return;
            }
            if (!joined)
                return;
            if (peerId != 0 && !Member(peerId))
            {
                Fail("Friend left the lobby");
                return;
            }
            if (Host)
            {
                if (socket == null)
                {
                    socket = SteamNetworkingSockets.CreateRelaySocket(VirtualPort, new HostSocket(this));
                    if (socket == null || (uint)socket.Socket == 0)
                    {
                        Fail("Steam relay socket unavailable");
                        return;
                    }
                }
                if (peerId == 0)
                {
                    foreach (var friend in lobby.Members)
                    {
                        if (friend.Id == SteamClient.SteamId)
                            continue;
                        peerId = friend.Id;
                        deadline = pumpNow + 35;
                        RequestName();
                        Status = "Waiting for handshake";
                        break;
                    }
                }
                while (incomingQueue.TryDequeue(out var item))
                {
                    if (item.sender != 0 && Member(item.sender) &&
                        (peerId == 0 || peerId == item.sender) && activeConnection.Id == 0)
                    {
                        if (peerId == 0)
                        {
                            peerId = item.sender;
                            deadline = pumpNow + 35;
                            RequestName();
                            Status = "Waiting for handshake";
                        }
                        if (item.connection.Accept() == Result.OK)
                            activeConnection = item.connection;
                        else
                            item.connection.Close(false, 0, "Accept failed");
                    }
                    else
                    {
                        item.connection.Close(false, 0, "Rejected");
                    }
                }
                while (connectedQueue.TryDequeue(out var conn))
                {
                    if (conn.Id == activeConnection.Id)
                        transportConnected = true;
                }
                while (disconnectedQueue.TryDequeue(out var conn))
                {
                    conn.Close(false, 0, "Disconnected");
                    if (conn.Id == activeConnection.Id)
                    {
                        activeConnection = default;
                        transportConnected = false;
                        Fail(Ready ? "Friend disconnected" : "Steam connection failed");
                        return;
                    }
                }
                socket.Receive(256, false);
            }
            else
            {
                if (peerId == 0)
                    return;
                if (client == null)
                {
                    client = SteamNetworkingSockets.ConnectRelay(peerId, VirtualPort,
                                                                 new ClientConnection(this));
                    if (client == null || client.Connection.Id == 0)
                    {
                        Fail("Steam relay connect failed");
                        return;
                    }
                }
                if (clientDisconnectedEvent)
                {
                    clientDisconnectedEvent = false;
                    Fail(Ready ? "Friend disconnected" : "Steam connection failed");
                    return;
                }
                if (clientConnectedEvent)
                {
                    clientConnectedEvent = false;
                    transportConnected = true;
                    if (!helloSent)
                    {
                        helloSent = true;
                        if (!Packet(new[] { Hello }))
                        {
                            Fail("Steam handshake failed");
                            return;
                        }
                    }
                }
                client.Receive(256, false);
            }
        }
        void CloseSteam()
        {
            if (!SteamClient.IsValid)
                return;
            while (incomingQueue.TryDequeue(out var pending))
                pending.connection.Close(false, 0, "Closed");
            if (Host)
            {
                if (activeConnection.Id != 0)
                {
                    if (Ready && transportConnected)
                        Packet(new[] { Bye });
                    activeConnection.Close(Ready, 0, "Closed");
                    activeConnection = default;
                }
                if (socket != null)
                {
                    socket.Close();
                    socket = null;
                }
            }
            else if (client != null)
            {
                if (Ready && transportConnected)
                    Packet(new[] { Bye });
                client.Close(Ready, 0, "Closed");
                client = null;
            }
            transportConnected = false;
            if (joined)
            {
                lobby.Leave();
                joined = false;
            }
        }
    }
}

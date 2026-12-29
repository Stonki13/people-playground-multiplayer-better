using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.InteropServices;

using Steamworks;
using Steamworks.Data;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Link
    {
        const int VirtualPort = 172;
        // Steam is initialized and pumped by People Playground. Never initialize or shut down its client here.
        Lobby lobby;
        SocketManager socket;
        ConnectionManager client;

        sealed class SteamPeer
        {
            public int id = -1;
            public ulong steamId;
            public Connection connection;
            public string name;
            public bool transportConnected;
            public bool ready;
            public bool wasReady;
            public int closed;
            public int outstanding;
            public int pingMs = -1;
            public float deadline;
            public float lastMessage;
        }

        readonly Dictionary<uint, SteamPeer> steamByConn = new Dictionary<uint, SteamPeer>();
        readonly Dictionary<ulong, SteamPeer> steamByUser = new Dictionary<ulong, SteamPeer>();
        readonly Dictionary<int, SteamPeer> steamById = new Dictionary<int, SteamPeer>();
        readonly HashSet<ulong> namesRequested = new HashSet<ulong>();

        bool joined, helloSent, transportConnected;
        string version;
        float deadline, lastMessage, pumpNow, nextPingPoll;
        // Per-guest reliable snapshot window on Guest side (Host tracks per SteamPeer.outstanding).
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
        internal bool SteamCongested
        {
            get
            {
                if (!Steam)
                    return false;
                if (!Host)
                    return outstanding >= 4;
                lock (peersLock)
                {
                    foreach (var p in steamById.Values)
                    {
                        if (p.ready && p.closed == 0 && p.outstanding >= 4)
                            return true;
                    }
                    return false;
                }
            }
        }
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
                if (link.incomingQueue.Count < 32)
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
                if (link.stopped || !identity.IsSteamId || size < 9 || size > Max + 8)
                    return;
                ulong sender = (ulong)identity.SteamId;
                SteamPeer peer;
                lock (link.peersLock)
                {
                    if (!link.steamByConn.TryGetValue(connection.Id, out peer) ||
                        peer.closed != 0 || peer.steamId != sender)
                        return;
                }
                var raw = new byte[size];
                Marshal.Copy(data, raw, 0, size);
                link.HandleHostSteamPacket(peer, raw, link.pumpNow);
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
                link.HandleGuestSteamPacket(raw, link.pumpNow);
            }
        }

        public void OpenSteam(ulong id, string gameVersion)
        {
            OpenSteam(id, gameVersion, null);
        }
        public void OpenSteam(ulong id, string gameVersion, string displayName)
        {
            if (!SteamworksInitialiser.IsInitialised || !SteamClient.IsLoggedOn)
                throw new Exception("Sign in to Steam first");
            SteamNetworkingUtils.InitRelayNetworkAccess();
            try
            {
                if (SteamNetworkingUtils.SendBufferSize < 2097152)
                    SteamNetworkingUtils.SendBufferSize = 2097152;
                if (SteamNetworkingUtils.SendRateMin < 524288)
                    SteamNetworkingUtils.SendRateMin = 524288;
                if (SteamNetworkingUtils.SendRateMax < 4194304)
                    SteamNetworkingUtils.SendRateMax = 4194304;
                SteamNetworkingUtils.NagleTime = 0;
            }
            catch
            {
            }
            Steam = true;
            Host = id == 0;
            LocalPeerId = Host ? 0 : -1;
            string steamName = null;
            try
            {
                steamName = SteamClient.Name;
            }
            catch
            {
            }
            LocalName = CleanName(displayName ?? steamName, Host ? "Host" : "Guest");
            hostName = Host ? LocalName : "Host";
            version = "PL12|" + gameVersion;
            deadline = Time.realtimeSinceStartup + 45;
            Status = Host ? "Creating Steam lobby" : "Joining Steam lobby";
            Open(id);
        }

        async void Open(ulong id)
        {
            try
            {
                Lobby? result = Host ? await SteamMatchmaking.CreateLobbyAsync(MaxPlayers)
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
                    hostSteamId = lobby.Owner.Id;
                    if (hostSteamId == 0 || hostSteamId == (ulong)SteamClient.SteamId)
                        throw new Exception("Host left");
                    RequestName(hostSteamId);
                    hostName = CleanName(LookupLobbyName(hostSteamId), "Host");
                    Status = "Contacting Steam host";
                }
            }
            catch (Exception e)
            {
                Fail(e.Message);
            }
        }

        void RequestName(ulong steamId)
        {
            if (steamId == 0 || !namesRequested.Add(steamId))
                return;
            try
            {
                SteamFriends.RequestUserInformation(steamId, true);
            }
            catch
            {
            }
        }
        string LookupLobbyName(ulong steamId)
        {
            if (!joined || steamId == 0)
                return null;
            foreach (var f in lobby.Members)
            {
                if ((ulong)f.Id == steamId)
                    return f.Name;
            }
            return null;
        }
        bool Member(ulong id) => id != 0 && id != (ulong)SteamClient.SteamId
                                 && lobby.Members.Any(f => (ulong)f.Id == id);

        public string PeerName
        {
            get
            {
                if (!Host)
                    return !string.IsNullOrEmpty(hostName) ? hostName : LookupLobbyName(hostSteamId);
                lock (peersLock)
                {
                    for (int id = 1; id <= MaxGuests; id++)
                    {
                        SteamPeer sp;
                        if (steamById.TryGetValue(id, out sp) && sp.ready && sp.closed == 0)
                            return sp.name;
                    }
                    if (!Steam)
                    {
                        for (int id = 1; id <= MaxGuests; id++)
                        {
                            LanPeer lp;
                            if (lanPeers.TryGetValue(id, out lp) && lp.ready && lp.closed == 0)
                                return lp.name;
                        }
                    }
                }
                return null;
            }
        }

        Result PacketToResult(Connection conn, byte[] body, SendType flags)
        {
            if (stopped || conn.Id == 0)
                return Result.NoConnection;
            var data = new byte[body.Length + 8];
            BitConverter.GetBytes((ulong)lobby.Id).CopyTo(data, 0);
            Buffer.BlockCopy(body, 0, data, 8, body.Length);
            return conn.SendMessage(data, flags, 0);
        }
        bool PacketTo(Connection conn, byte[] body, bool fast = false)
        {
            SendType flags = fast ? FastFlags(body[0]) : (SendType.Reliable | SendType.NoNagle);
            return PacketToResult(conn, body, flags) == Result.OK;
        }
        static SendType FastFlags(byte op) => (op == 49 || op == 50 || op == 51)
                                                  ? (SendType.Unreliable | SendType.NoNagle)
                                                  : (SendType.Unreliable | SendType.NoDelay | SendType.NoNagle);
        static bool IsTransientSendError(Result res) =>
            res == Result.LimitExceeded || res == Result.Busy || res == Result.Ignored;
        bool IsUnreliableOp(byte op, bool transient) => transient && (op == 4 || op == 5 || op == 49 || op == 50 || op == 51);

        void SteamSendAll(byte[] bytes, bool transient)
        {
            if (!Host)
            {
                if (!Ready || !transportConnected || client == null)
                    return;
                if (IsUnreliableOp(bytes[0], transient))
                {
                    PacketToResult(client.Connection, bytes, FastFlags(bytes[0]));
                    return;
                }
                if (transient && outstanding >= 8)
                    return;
                Result res = PacketToResult(client.Connection, bytes, SendType.Reliable | SendType.NoNagle);
                if (res != Result.OK)
                {
                    if (transient && IsTransientSendError(res))
                        return;
                    Fail("Steam send failed (" + res + ")");
                    return;
                }
                if (bytes[0] == 3)
                    outstanding++;
                return;
            }
            SteamPeer[] targets;
            lock (peersLock)
            {
                if (steamById.Count == 0)
                    return;
                targets = new SteamPeer[steamById.Count];
                steamById.Values.CopyTo(targets, 0);
            }
            for (int i = 0; i < targets.Length; i++)
                SteamSendToPeer(targets[i], bytes, transient);
        }
        void SteamSendTo(int peerId, byte[] bytes, bool transient)
        {
            if (!Host)
            {
                if (peerId == 0)
                    SteamSendAll(bytes, transient);
                return;
            }
            SteamPeer target;
            lock (peersLock)
            {
                if (!steamById.TryGetValue(peerId, out target))
                    return;
            }
            SteamSendToPeer(target, bytes, transient);
        }
        void SteamSendExcept(int excludePeerId, byte[] bytes, bool transient)
        {
            if (!Host)
            {
                if (excludePeerId != 0)
                    SteamSendAll(bytes, transient);
                return;
            }
            SteamPeer[] targets;
            lock (peersLock)
            {
                if (steamById.Count == 0)
                    return;
                targets = new SteamPeer[steamById.Count];
                steamById.Values.CopyTo(targets, 0);
            }
            for (int i = 0; i < targets.Length; i++)
            {
                if (targets[i].id != excludePeerId)
                    SteamSendToPeer(targets[i], bytes, transient);
            }
        }
        void SteamSendToPeer(SteamPeer p, byte[] bytes, bool transient)
        {
            if (p == null || !p.ready || !p.transportConnected || p.closed != 0)
                return;
            if (IsUnreliableOp(bytes[0], transient))
            {
                PacketToResult(p.connection, bytes, FastFlags(bytes[0]));
                return;
            }
            if (transient && p.outstanding >= 8)
                return;
            Result res = PacketToResult(p.connection, bytes, SendType.Reliable | SendType.NoNagle);
            if (res != Result.OK)
            {
                if (transient && IsTransientSendError(res))
                    return;
                CloseSteamPeer(p, true, "Steam send failed (" + res + ")");
                return;
            }
            if (bytes[0] == 3)
                p.outstanding++;
        }

        void HandleHostSteamPacket(SteamPeer p, byte[] data, float now)
        {
            if (data.Length < 9 || data.Length > Max + 8 ||
                BitConverter.ToUInt64(data, 0) != (ulong)lobby.Id)
                return;
            p.lastMessage = now;
            byte op = data[8];
            if (op == Bye)
            {
                CloseSteamPeer(p, true, "Player disconnected");
                return;
            }
            if (!p.ready)
            {
                if (op != Hello)
                    return;
                string guestName = CleanName(
                    ReadControlText(data, 9, data.Length - 9, LookupLobbyName(p.steamId) ?? "Player"),
                    "Player");
                int assignedId;
                lock (peersLock)
                {
                    if (stopped || p.closed != 0)
                        return;
                    assignedId = AllocatePeerIdLocked();
                    if (assignedId < 0)
                    {
                        PacketTo(p.connection, MakeControl(Bye, "Lobby full"), false);
                        CloseSteamPeer(p, false, "Lobby full");
                        return;
                    }
                    p.id = assignedId;
                    p.name = guestName;
                    steamById[assignedId] = p;
                }
                var hostNameBytes = System.Text.Encoding.UTF8.GetBytes(LocalName);
                var welcome = new byte[2 + hostNameBytes.Length];
                welcome[0] = Welcome;
                welcome[1] = (byte)assignedId;
                Buffer.BlockCopy(hostNameBytes, 0, welcome, 2, hostNameBytes.Length);
                if (!PacketTo(p.connection, welcome, false))
                {
                    CloseSteamPeer(p, false, "Steam handshake failed");
                    return;
                }
                lock (peersLock)
                {
                    p.ready = true;
                    p.wasReady = true;
                    UpdateHostReadyLocked();
                }
                peerJoined.Enqueue(assignedId);
                return;
            }
            if (op == Ack)
            {
                if (p.outstanding > 0)
                    p.outstanding--;
                return;
            }
            if (op == 3)
                PacketTo(p.connection, new[] { Ack }, false);
            if (inbox.Count >= 1024 && (op == 4 || op == 5 || op == 49 || op == 50 || op == 51))
                return;
            if (inbox.Count >= 2048)
            {
                CloseSteamPeer(p, true, "Steam queue full");
                return;
            }
            var body = new byte[data.Length - 8];
            Buffer.BlockCopy(data, 8, body, 0, body.Length);
            inbox.Enqueue(new IncomingFrame { peerId = p.id, data = body });
        }

        void HandleGuestSteamPacket(byte[] data, float now)
        {
            if (data.Length < 9 || data.Length > Max + 8 ||
                BitConverter.ToUInt64(data, 0) != (ulong)lobby.Id)
                return;
            lastMessage = now;
            byte op = data[8];
            if (op == Bye)
            {
                string reason = ReadControlText(data, 9, data.Length - 9, "Host disconnected");
                Fail(reason);
                return;
            }
            if (!Ready)
            {
                if (op != Welcome || data.Length < 10)
                    return;
                int assignedId = data[9];
                if (assignedId < 1 || assignedId > MaxGuests)
                {
                    Fail("Invalid peer id from host");
                    return;
                }
                LocalPeerId = assignedId;
                hostName = CleanName(
                    ReadControlText(data, 10, data.Length - 10, LookupLobbyName(hostSteamId) ?? "Host"),
                    "Host");
                Ready = true;
                Status = "Connected";
                return;
            }
            if (op == Ack)
            {
                if (outstanding > 0)
                    outstanding--;
                return;
            }
            if (op == 3 && client != null)
                PacketTo(client.Connection, new[] { Ack }, false);
            if (inbox.Count >= 256 && (op == 4 || op == 5 || op == 49 || op == 50 || op == 51))
                return;
            if (inbox.Count >= 512)
            {
                Fail("Steam queue full");
                return;
            }
            var body = new byte[data.Length - 8];
            Buffer.BlockCopy(data, 8, body, 0, body.Length);
            inbox.Enqueue(new IncomingFrame { peerId = 0, data = body });
        }

        void CloseSteamPeer(SteamPeer p, bool notifyLeft, string reason)
        {
            if (p == null || System.Threading.Interlocked.Exchange(ref p.closed, 1) != 0)
                return;
            p.ready = false;
            p.transportConnected = false;
            bool shouldNotify = false;
            lock (peersLock)
            {
                SteamPeer cur;
                if (steamByConn.TryGetValue(p.connection.Id, out cur) && cur == p)
                    steamByConn.Remove(p.connection.Id);
                if (steamByUser.TryGetValue(p.steamId, out cur) && cur == p)
                    steamByUser.Remove(p.steamId);
                if (p.id >= 1 && steamById.TryGetValue(p.id, out cur) && cur == p)
                {
                    steamById.Remove(p.id);
                    shouldNotify = notifyLeft && p.wasReady;
                }
                UpdateHostReadyLocked();
            }
            try
            {
                if (p.connection.Id != 0)
                    p.connection.Close(p.wasReady, 0, reason ?? "Closed");
            }
            catch
            {
            }
            if (shouldNotify)
                peerLeft.Enqueue(p.id);
        }

        void SteamKick(int peerId, string reason)
        {
            SteamPeer p;
            lock (peersLock)
            {
                if (!steamById.TryGetValue(peerId, out p))
                    return;
            }
            try
            {
                if (p.transportConnected && p.connection.Id != 0)
                    PacketTo(p.connection, MakeControl(Bye, reason), false);
            }
            catch
            {
            }
            CloseSteamPeer(p, true, reason);
        }

        public void Pump()
        {
            if (!Steam || stopped)
                return;
            pumpNow = Time.realtimeSinceStartup;
            if (!Host && ((!Ready && pumpNow > deadline) || (Ready && pumpNow - lastMessage > 20)))
            {
                Fail("Steam connection timed out");
                return;
            }
            if (!joined)
                return;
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
                while (incomingQueue.TryDequeue(out var item))
                {
                    if (item.sender == 0 || !Member(item.sender))
                    {
                        item.connection.Close(false, 0, "Rejected");
                        continue;
                    }
                    SteamPeer existing = null;
                    int activeCount = 0;
                    lock (peersLock)
                    {
                        steamByUser.TryGetValue(item.sender, out existing);
                        activeCount = steamByUser.Count;
                    }
                    if (existing != null && existing.closed == 0)
                    {
                        if (!existing.ready || pumpNow - existing.lastMessage > 8f)
                        {
                            CloseSteamPeer(existing, true, "Replaced");
                            activeCount--;
                        }
                        else
                        {
                            item.connection.Close(false, 0, "Duplicate");
                            continue;
                        }
                    }
                    if (activeCount >= MaxGuests)
                    {
                        item.connection.Close(false, 0, "Lobby full");
                        continue;
                    }
                    RequestName(item.sender);
                    var sp = new SteamPeer
                    {
                        steamId = item.sender,
                        connection = item.connection,
                        name = CleanName(LookupLobbyName(item.sender), "Player"),
                        deadline = pumpNow + 35f,
                        lastMessage = pumpNow
                    };
                    lock (peersLock)
                    {
                        steamByConn[item.connection.Id] = sp;
                        steamByUser[item.sender] = sp;
                    }
                    if (item.connection.Accept() != Result.OK)
                        CloseSteamPeer(sp, false, "Accept failed");
                }
                while (connectedQueue.TryDequeue(out var conn))
                {
                    lock (peersLock)
                    {
                        SteamPeer sp;
                        if (steamByConn.TryGetValue(conn.Id, out sp) && sp.closed == 0)
                        {
                            sp.transportConnected = true;
                            sp.lastMessage = pumpNow;
                        }
                    }
                }
                while (disconnectedQueue.TryDequeue(out var conn))
                {
                    SteamPeer sp = null;
                    lock (peersLock)
                        steamByConn.TryGetValue(conn.Id, out sp);
                    if (sp != null)
                        CloseSteamPeer(sp, true, "Disconnected");
                    else
                        conn.Close(false, 0, "Disconnected");
                }
                if (!SteamClient.IsValid)
                    return;
                socket.Receive(256, false);

                // Check per-peer timeouts, lobby membership, and poll ping.
                bool pollPing = pumpNow >= nextPingPoll;
                if (pollPing)
                    nextPingPoll = pumpNow + 0.5f;
                SteamPeer[] snapshot;
                lock (peersLock)
                {
                    snapshot = new SteamPeer[steamByConn.Count];
                    steamByConn.Values.CopyTo(snapshot, 0);
                }
                for (int i = 0; i < snapshot.Length; i++)
                {
                    var sp = snapshot[i];
                    if (sp.closed != 0)
                        continue;
                    if (!Member(sp.steamId))
                    {
                        CloseSteamPeer(sp, true, "Left lobby");
                        continue;
                    }
                    if (!sp.ready && pumpNow > sp.deadline)
                    {
                        CloseSteamPeer(sp, false, "Handshake timed out");
                        continue;
                    }
                    if (sp.ready && pumpNow - sp.lastMessage > 20f)
                    {
                        CloseSteamPeer(sp, true, "Timed out");
                        continue;
                    }
                    if (pollPing && sp.ready && sp.transportConnected)
                    {
                        try
                        {
                            int ping = sp.connection.QuickStatus().Ping;
                            if (ping >= 0)
                                sp.pingMs = ping;
                        }
                        catch
                        {
                        }
                        string freshName = LookupLobbyName(sp.steamId);
                        if (!string.IsNullOrEmpty(freshName) && sp.name == "Player")
                            sp.name = CleanName(freshName, sp.name);
                    }
                }
            }
            else
            {
                if (hostSteamId == 0)
                    return;
                if (!Member(hostSteamId))
                {
                    Fail("Host left the lobby");
                    return;
                }
                if (client == null)
                {
                    client = SteamNetworkingSockets.ConnectRelay(hostSteamId, VirtualPort,
                                                                 new ClientConnection(this));
                    if (client == null || client.Connection.Id == 0)
                    {
                        Fail("Steam relay connect failed");
                        return;
                    }
                }
                if (clientConnectedEvent)
                {
                    clientConnectedEvent = false;
                    transportConnected = true;
                    lastMessage = pumpNow;
                    if (!helloSent)
                    {
                        helloSent = true;
                        if (!PacketTo(client.Connection, MakeControl(Hello, LocalName), false))
                        {
                            Fail("Steam handshake failed");
                            return;
                        }
                    }
                }
                if (!SteamClient.IsValid)
                    return;
                client.Receive(256, false);
                if (stopped)
                    return;
                if (clientDisconnectedEvent)
                {
                    clientDisconnectedEvent = false;
                    Fail(Ready ? "Host disconnected" : "Steam connection failed");
                    return;
                }
                if (Ready && transportConnected && pumpNow >= nextPingPoll)
                {
                    nextPingPoll = pumpNow + 0.5f;
                    try
                    {
                        int ping = client.Connection.QuickStatus().Ping;
                        if (ping >= 0)
                            hostPingMs = ping;
                    }
                    catch
                    {
                    }
                }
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
                SteamPeer[] peers;
                lock (peersLock)
                {
                    peers = new SteamPeer[steamByConn.Count];
                    steamByConn.Values.CopyTo(peers, 0);
                    steamByConn.Clear();
                    steamByUser.Clear();
                    steamById.Clear();
                }
                for (int i = 0; i < peers.Length; i++)
                {
                    var p = peers[i];
                    if (p == null || System.Threading.Interlocked.Exchange(ref p.closed, 1) != 0)
                        continue;
                    if (p.ready && p.transportConnected && p.connection.Id != 0)
                        PacketTo(p.connection, MakeControl(Bye, "Host closed lobby"), false);
                    try
                    {
                        if (p.connection.Id != 0)
                            p.connection.Close(p.ready, 0, "Closed");
                    }
                    catch
                    {
                    }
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
                    PacketTo(client.Connection, MakeControl(Bye, "Left lobby"), false);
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

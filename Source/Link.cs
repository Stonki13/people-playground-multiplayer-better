using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Text;

namespace PlayLink
{
    public sealed class PeerInfo
    {
        public int Id;
        public ulong SteamId;
        public string Name;
        public bool Ready;
        public int PingMs;
        public bool Congested;
    }

    public sealed partial class Link : IDisposable
    {
        public const int MaxPlayers = 12, MaxGuests = 11;
        const int Port = 28172, Max = 262144, MaxNameBytes = 32;
        const byte Hello = 240, Welcome = 241, Ack = 242, Bye = 243, Ping = 244, Pong = 245;
        const int PingIntervalMs = 2000;

        struct IncomingFrame
        {
            public int peerId;
            public byte[] data;
        }

        sealed class LanPeer
        {
            public int id;
            public string name;
            public TcpClient client;
            public NetworkStream stream;
            public readonly object writeLock = new object();
            public readonly ConcurrentQueue<byte[]> outbox = new ConcurrentQueue<byte[]>();
            public readonly AutoResetEvent signal = new AutoResetEvent(false);
            public volatile bool ready;
            public volatile bool closing;
            public volatile byte[] byeFrame;
            public volatile int pingMs = -1;
            public int closed;
            public bool wasReady;
            public long lastPingSentMs;
        }

        readonly ConcurrentQueue<IncomingFrame> inbox = new ConcurrentQueue<IncomingFrame>();
        readonly ConcurrentQueue<int> peerJoined = new ConcurrentQueue<int>(),
                                      peerLeft = new ConcurrentQueue<int>();
        readonly object peersLock = new object();
        readonly Dictionary<int, LanPeer> lanPeers = new Dictionary<int, LanPeer>();
        LanPeer guestPeer;
        TcpListener server;
        volatile bool stopped;
        public volatile bool Ready;
        public volatile string Status = "Connecting";
        public string Code;
        public bool Host;
        public int LocalPeerId { get; private set; } = -1;
        public string LocalName { get; private set; }
        string hostName = "Host";
        ulong hostSteamId;
        volatile int hostPingMs = -1;

        static readonly Stopwatch clock = Stopwatch.StartNew();
        static long NowMs => clock.ElapsedMilliseconds;

        static void Run(ThreadStart fn)
        {
            new Thread(fn) { IsBackground = true }.Start();
        }
        internal static bool Newer(uint sequence, uint last) => unchecked((int)(sequence - last)) > 0;
        public static bool Private(IPAddress ip)
        {
            var a = ip.GetAddressBytes();
            return a.Length == 4 &&
                   (a[0] == 10 || a[0] == 127 || (a[0] == 192 && a[1] == 168) ||
                    (a[0] == 172 && a[1] >= 16 && a[1] <= 31) || (a[0] == 100 && a[1] >= 64 && a[1] <= 127));
        }
        static string CleanName(string raw, string fallback)
        {
            if (string.IsNullOrEmpty(raw))
                return fallback;
            var sb = new StringBuilder(Math.Min(raw.Length, MaxNameBytes));
            for (int i = 0; i < raw.Length && sb.Length < MaxNameBytes; i++)
            {
                char c = raw[i];
                if (c == '|' || char.IsControl(c))
                    continue;
                sb.Append(c);
            }
            string s = sb.ToString().Trim();
            if (s.Length == 0)
                return fallback;
            while (Encoding.UTF8.GetByteCount(s) > MaxNameBytes && s.Length > 0)
                s = s.Substring(0, s.Length - 1);
            return s.Length > 0 ? s : fallback;
        }
        static byte[] MakeControl(byte op, string text)
        {
            if (string.IsNullOrEmpty(text))
                return new[] { op };
            var tb = Encoding.UTF8.GetBytes(text);
            int len = Math.Min(tb.Length, 128);
            var b = new byte[1 + len];
            b[0] = op;
            Buffer.BlockCopy(tb, 0, b, 1, len);
            return b;
        }
        static string ReadControlText(byte[] data, int offset, int length, string fallback)
        {
            if (length <= 0)
                return fallback;
            try
            {
                string s = Encoding.UTF8.GetString(data, offset, length).Trim();
                return s.Length > 0 ? s : fallback;
            }
            catch
            {
                return fallback;
            }
        }
        static byte[] MakePing(byte op, int stampMs)
        {
            var b = new byte[5];
            b[0] = op;
            Buffer.BlockCopy(BitConverter.GetBytes(stampMs), 0, b, 1, 4);
            return b;
        }
        int AllocatePeerIdLocked()
        {
            for (int id = 1; id <= MaxGuests; id++)
            {
                if (Steam)
                {
                    if (!steamById.ContainsKey(id))
                        return id;
                }
                else
                {
                    if (!lanPeers.ContainsKey(id))
                        return id;
                }
            }
            return -1;
        }
        void UpdateHostReadyLocked()
        {
            int count = 0;
            if (Steam)
            {
                foreach (var p in steamById.Values)
                {
                    if (p.ready && p.closed == 0)
                        count++;
                }
            }
            else
            {
                foreach (var p in lanPeers.Values)
                {
                    if (p.ready && p.closed == 0)
                        count++;
                }
            }
            Ready = count > 0;
            if (count > 0)
                Status = "Connected";
            else if (!stopped)
                Status = Steam ? (joined ? "Invite a Steam friend" : "Creating Steam lobby")
                               : "Waiting for players";
        }
        public int PeerCount
        {
            get
            {
                if (stopped)
                    return 0;
                if (!Host)
                    return Ready ? 1 : 0;
                lock (peersLock)
                {
                    int count = 0;
                    if (Steam)
                    {
                        foreach (var p in steamById.Values)
                        {
                            if (p.ready && p.closed == 0)
                                count++;
                        }
                    }
                    else
                    {
                        foreach (var p in lanPeers.Values)
                        {
                            if (p.ready && p.closed == 0)
                                count++;
                        }
                    }
                    return count;
                }
            }
        }
        public PeerInfo[] Peers()
        {
            if (stopped)
                return new PeerInfo[0];
            if (!Host)
            {
                if (!Ready)
                    return new PeerInfo[0];
                return new[]
                {
                    new PeerInfo
                    {
                        Id = 0,
                        SteamId = hostSteamId,
                        Name = !string.IsNullOrEmpty(hostName) ? hostName : "Host",
                        Ready = true,
                        PingMs = hostPingMs,
                        Congested = SteamCongested
                    }
                };
            }
            lock (peersLock)
            {
                var list = new List<PeerInfo>();
                if (Steam)
                {
                    foreach (var p in steamById.Values)
                    {
                        if (!p.ready || p.closed != 0)
                            continue;
                        list.Add(new PeerInfo
                        {
                            Id = p.id,
                            SteamId = p.steamId,
                            Name = p.name,
                            Ready = true,
                            PingMs = p.pingMs,
                            Congested = p.outstanding >= 4
                        });
                    }
                }
                else
                {
                    foreach (var p in lanPeers.Values)
                    {
                        if (!p.ready || p.closed != 0)
                            continue;
                        list.Add(new PeerInfo
                        {
                            Id = p.id,
                            SteamId = 0UL,
                            Name = p.name,
                            Ready = true,
                            PingMs = p.pingMs,
                            Congested = p.outbox.Count > 4
                        });
                    }
                }
                list.Sort((a, b) => a.Id.CompareTo(b.Id));
                return list.ToArray();
            }
        }
        public string GetPeerName(int peerId)
        {
            if (peerId == LocalPeerId)
                return !string.IsNullOrEmpty(LocalName) ? LocalName : (Host ? "Host" : "Player " + peerId);
            if (!Host)
            {
                if (peerId == 0)
                    return !string.IsNullOrEmpty(hostName) ? hostName : "Host";
                return "Player " + peerId;
            }
            lock (peersLock)
            {
                if (Steam)
                {
                    SteamPeer sp;
                    if (steamById.TryGetValue(peerId, out sp) && !string.IsNullOrEmpty(sp.name))
                        return sp.name;
                }
                else
                {
                    LanPeer lp;
                    if (lanPeers.TryGetValue(peerId, out lp) && !string.IsNullOrEmpty(lp.name))
                        return lp.name;
                }
            }
            return peerId == 0 ? "Host" : "Player " + peerId;
        }
        public bool IsPeerCongested(int peerId)
        {
            if (!Steam)
            {
                if (!Host)
                    return guestPeer != null && guestPeer.outbox.Count > 4;
                lock (peersLock)
                {
                    LanPeer lp;
                    return lanPeers.TryGetValue(peerId, out lp) && lp.outbox.Count > 4;
                }
            }
            if (!Host)
                return outstanding >= 4;
            lock (peersLock)
            {
                SteamPeer sp;
                return steamById.TryGetValue(peerId, out sp) && sp.outstanding >= 4;
            }
        }
        public void Start(string address, string version, bool host)
        {
            Start(address, version, host, null);
        }
        public void Start(string address, string version, bool host, string displayName)
        {
            Host = host;
            LocalPeerId = host ? 0 : -1;
            LocalName = CleanName(displayName, host ? "Host" : "Guest");
            hostName = host ? LocalName : "Host";
            var parts = address.Trim().Split('/');
            IPAddress ip;
            if (!IPAddress.TryParse(parts[0], out ip) || !Private(ip) ||
                (!host && (parts.Length != 2 || parts[1].Length != 32)))
                throw new Exception("Invalid private address or invite");
            Code = ip + "/" + (host ? Guid.NewGuid().ToString("N") : parts[1]);
            if (host)
            {
                var helloPrefix = Encoding.UTF8.GetBytes("PL11|" + Code + "|" + version + "|");
                server = new TcpListener(ip, Port);
                server.Start(MaxPlayers);
                Status = "Waiting for players";
                Run(() => AcceptLoop(helloPrefix));
            }
            else
            {
                var hello = Encoding.UTF8.GetBytes("PL11|" + Code + "|" + version + "|" + LocalName);
                Run(() => GuestLoop(ip, hello));
            }
        }
        void AcceptLoop(byte[] helloPrefix)
        {
            try
            {
                while (!stopped)
                {
                    TcpClient client;
                    try
                    {
                        client = server.AcceptTcpClient();
                    }
                    catch
                    {
                        if (stopped)
                            return;
                        throw;
                    }
                    if (stopped)
                    {
                        client.Close();
                        return;
                    }
                    Run(() => HandleIncomingLan(client, helloPrefix));
                }
            }
            catch
            {
                if (!stopped)
                    Fail("Listener closed");
            }
        }
        void HandleIncomingLan(TcpClient client, byte[] helloPrefix)
        {
            LanPeer peer = null;
            try
            {
                Prepare(client);
                var stream = client.GetStream();
                var hello = Read(stream);
                if (hello.Length < helloPrefix.Length || !EqualPrefix(hello, helloPrefix))
                {
                    TryWriteReject(stream, "Rejected invite or version mismatch");
                    client.Close();
                    if (!Ready)
                        Status = "Rejected invite or version mismatch";
                    return;
                }
                string guestName = CleanName(
                    ReadControlText(hello, helloPrefix.Length, hello.Length - helloPrefix.Length, "Guest"),
                    "Guest");
                int assignedId;
                lock (peersLock)
                {
                    if (stopped)
                    {
                        client.Close();
                        return;
                    }
                    assignedId = AllocatePeerIdLocked();
                    if (assignedId < 0)
                    {
                        TryWriteReject(stream, "Lobby full");
                        client.Close();
                        return;
                    }
                    peer = new LanPeer
                    {
                        id = assignedId,
                        name = guestName,
                        client = client,
                        stream = stream,
                        lastPingSentMs = NowMs
                    };
                    lanPeers[assignedId] = peer;
                }
                var nameBytes = Encoding.UTF8.GetBytes(LocalName);
                var welcome = new byte[2 + nameBytes.Length];
                welcome[0] = 1;
                welcome[1] = (byte)assignedId;
                Buffer.BlockCopy(nameBytes, 0, welcome, 2, nameBytes.Length);
                lock (peer.writeLock)
                    Write(stream, welcome);
                lock (peersLock)
                {
                    if (stopped || peer.closed != 0)
                    {
                        CloseLanPeer(peer, false);
                        return;
                    }
                    peer.ready = true;
                    peer.wasReady = true;
                    UpdateHostReadyLocked();
                }
                peerJoined.Enqueue(assignedId);
                Run(() => LanWriterLoop(peer, true));
                LanReaderLoop(peer, true);
            }
            catch
            {
                if (peer != null)
                    CloseLanPeer(peer, true);
                else
                {
                    try
                    {
                        client.Close();
                    }
                    catch
                    {
                    }
                }
            }
        }
        static void TryWriteReject(Stream s, string reason)
        {
            try
            {
                Write(s, MakeControl(0, reason));
            }
            catch
            {
            }
        }
        void GuestLoop(IPAddress ip, byte[] hello)
        {
            try
            {
                var client = new TcpClient();
                var peer = new LanPeer { id = 0, name = "Host", client = client, lastPingSentMs = NowMs };
                guestPeer = peer;
                if (stopped)
                {
                    client.Close();
                    return;
                }
                client.Connect(ip, Port);
                Prepare(client);
                var stream = client.GetStream();
                peer.stream = stream;
                Write(stream, hello);
                var reply = Read(stream);
                if (reply.Length < 2 || reply[0] != 1)
                {
                    string reason = reply.Length > 1 && reply[0] == 0
                        ? ReadControlText(reply, 1, reply.Length - 1, "Rejected invite or version mismatch")
                        : "Link closed • check invite and version";
                    Fail(reason);
                    return;
                }
                int assignedId = reply[1];
                if (assignedId < 1 || assignedId > MaxGuests)
                {
                    Fail("Invalid peer id from host");
                    return;
                }
                hostName = CleanName(ReadControlText(reply, 2, reply.Length - 2, "Host"), "Host");
                peer.name = hostName;
                if (stopped)
                    return;
                LocalPeerId = assignedId;
                peer.ready = true;
                peer.wasReady = true;
                Status = "Connected";
                Ready = true;
                Run(() => LanWriterLoop(peer, false));
                LanReaderLoop(peer, false);
            }
            catch
            {
                if (!stopped)
                    Fail("Link closed • check invite and version");
            }
        }
        void LanWriterLoop(LanPeer p, bool isHost)
        {
            try
            {
                while (!stopped && p.closed == 0)
                {
                    if (p.closing)
                    {
                        var bye = p.byeFrame;
                        if (bye != null)
                        {
                            lock (p.writeLock)
                                Write(p.stream, bye);
                        }
                        CloseLanPeer(p, isHost);
                        return;
                    }
                    byte[] data;
                    if (p.outbox.TryDequeue(out data))
                    {
                        lock (p.writeLock)
                            Write(p.stream, data);
                        continue;
                    }
                    long now = NowMs;
                    if (now - p.lastPingSentMs >= PingIntervalMs)
                    {
                        p.lastPingSentMs = now;
                        lock (p.writeLock)
                            Write(p.stream, MakePing(Ping, unchecked((int)now)));
                    }
                    p.signal.WaitOne(500);
                }
            }
            catch
            {
                if (isHost)
                    CloseLanPeer(p, true);
                else if (!stopped)
                    Fail("Send failed");
            }
        }
        void LanReaderLoop(LanPeer p, bool isHost)
        {
            try
            {
                while (!stopped && p.closed == 0)
                {
                    var frame = Read(p.stream);
                    byte op = frame[0];
                    if (op == Bye)
                    {
                        string reason = ReadControlText(frame, 1, frame.Length - 1,
                            isHost ? "Player disconnected" : "Disconnected by host");
                        if (isHost)
                            CloseLanPeer(p, true);
                        else
                            Fail(reason);
                        return;
                    }
                    if (op == Ping && frame.Length == 5)
                    {
                        var pong = new byte[5];
                        pong[0] = Pong;
                        Buffer.BlockCopy(frame, 1, pong, 1, 4);
                        lock (p.writeLock)
                            Write(p.stream, pong);
                        continue;
                    }
                    if (op == Pong && frame.Length == 5)
                    {
                        int sent = BitConverter.ToInt32(frame, 1);
                        int rtt = unchecked((int)NowMs - sent);
                        if (rtt >= 0 && rtt < 60000)
                        {
                            p.pingMs = rtt;
                            if (!isHost)
                                hostPingMs = rtt;
                        }
                        continue;
                    }
                    if (p.closing)
                        return;
                    int cap = isHost ? 2048 : 512;
                    if (inbox.Count >= cap)
                        throw new IOException();
                    inbox.Enqueue(new IncomingFrame { peerId = p.id, data = frame });
                }
            }
            catch
            {
                if (isHost)
                    CloseLanPeer(p, true);
                else if (!stopped)
                    Fail("Link closed");
            }
        }
        void CloseLanPeer(LanPeer p, bool notifyLeft)
        {
            if (p == null || Interlocked.Exchange(ref p.closed, 1) != 0)
                return;
            p.ready = false;
            bool shouldNotify = false;
            if (Host)
            {
                lock (peersLock)
                {
                    LanPeer cur;
                    if (lanPeers.TryGetValue(p.id, out cur) && cur == p)
                    {
                        lanPeers.Remove(p.id);
                        shouldNotify = notifyLeft && p.wasReady;
                    }
                    UpdateHostReadyLocked();
                }
            }
            p.signal.Set();
            try
            {
                p.client?.Close();
            }
            catch
            {
            }
            if (shouldNotify)
                peerLeft.Enqueue(p.id);
        }
        static bool EqualPrefix(byte[] data, byte[] prefix)
        {
            if (data.Length < prefix.Length)
                return false;
            int n = 0;
            for (int i = 0; i < prefix.Length; i++)
                n |= data[i] ^ prefix[i];
            return n == 0;
        }
        static void Prepare(TcpClient c)
        {
            c.NoDelay = true;
            c.ReceiveTimeout = 10000;
            c.SendTimeout = 5000;
        }
        static byte[] Take(Stream s, int size)
        {
            var b = new byte[size];
            int i = 0;
            while (i < size)
            {
                int n = s.Read(b, i, size - i);
                if (n == 0)
                    throw new EndOfStreamException();
                i += n;
            }
            return b;
        }
        public static byte[] Read(Stream s)
        {
            int n = BitConverter.ToInt32(Take(s, 4), 0);
            if (n < 1 || n > Max)
                throw new InvalidDataException();
            return Take(s, n);
        }
        static void Write(Stream s, byte[] data)
        {
            var packet = new byte[data.Length + 4];
            Buffer.BlockCopy(BitConverter.GetBytes(data.Length), 0, packet, 0, 4);
            Buffer.BlockCopy(data, 0, packet, 4, data.Length);
            s.Write(packet, 0, packet.Length);
        }
        public bool Receive(out byte[] data)
        {
            int peerId;
            return Receive(out peerId, out data);
        }
        public bool Receive(out int peerId, out byte[] frame)
        {
            IncomingFrame item;
            if (inbox.TryDequeue(out item))
            {
                peerId = item.peerId;
                frame = item.data;
                return true;
            }
            peerId = -1;
            frame = null;
            return false;
        }
        public bool DequeuePeerJoined(out int peerId) => peerJoined.TryDequeue(out peerId);
        public bool DequeuePeerLeft(out int peerId) => peerLeft.TryDequeue(out peerId);
        public bool Closed => stopped;
        public void Send(byte[] data, bool transient = false)
        {
            if (stopped || data == null || data.Length == 0 || data.Length > Max)
                return;
            if (Steam)
            {
                SteamSendAll(data, transient);
                return;
            }
            if (!Host)
            {
                LanSendToPeer(guestPeer, data, transient, false);
                return;
            }
            LanPeer[] targets;
            lock (peersLock)
            {
                if (lanPeers.Count == 0)
                    return;
                targets = new LanPeer[lanPeers.Count];
                lanPeers.Values.CopyTo(targets, 0);
            }
            for (int i = 0; i < targets.Length; i++)
                LanSendToPeer(targets[i], data, transient, true);
        }
        public void SendTo(int peerId, byte[] data, bool transient = false)
        {
            if (stopped || data == null || data.Length == 0 || data.Length > Max)
                return;
            if (Steam)
            {
                SteamSendTo(peerId, data, transient);
                return;
            }
            if (!Host)
            {
                if (peerId == 0)
                    LanSendToPeer(guestPeer, data, transient, false);
                return;
            }
            LanPeer target;
            lock (peersLock)
            {
                if (!lanPeers.TryGetValue(peerId, out target))
                    return;
            }
            LanSendToPeer(target, data, transient, true);
        }
        public void SendExcept(int excludePeerId, byte[] data, bool transient = false)
        {
            if (stopped || data == null || data.Length == 0 || data.Length > Max)
                return;
            if (Steam)
            {
                SteamSendExcept(excludePeerId, data, transient);
                return;
            }
            if (!Host)
            {
                if (excludePeerId != 0)
                    LanSendToPeer(guestPeer, data, transient, false);
                return;
            }
            LanPeer[] targets;
            lock (peersLock)
            {
                if (lanPeers.Count == 0)
                    return;
                targets = new LanPeer[lanPeers.Count];
                lanPeers.Values.CopyTo(targets, 0);
            }
            for (int i = 0; i < targets.Length; i++)
            {
                if (targets[i].id != excludePeerId)
                    LanSendToPeer(targets[i], data, transient, true);
            }
        }
        void LanSendToPeer(LanPeer p, byte[] data, bool transient, bool isHost)
        {
            if (p == null || !p.ready || p.closing || p.closed != 0)
                return;
            if (transient && p.outbox.Count > 4)
                return;
            if (p.outbox.Count >= 128)
            {
                if (isHost)
                    CloseLanPeer(p, true);
                else
                    Fail("Link overloaded");
                return;
            }
            p.outbox.Enqueue(data);
            p.signal.Set();
        }
        public void Kick(int peerId, string reason = "Kicked by host")
        {
            if (!Host || stopped || peerId < 1 || peerId > MaxGuests)
                return;
            string msg = string.IsNullOrEmpty(reason) ? "Kicked by host" : reason;
            if (Steam)
            {
                SteamKick(peerId, msg);
                return;
            }
            LanPeer target;
            lock (peersLock)
            {
                if (!lanPeers.TryGetValue(peerId, out target))
                    return;
            }
            if (target.closing || target.closed != 0)
                return;
            target.byeFrame = MakeControl(Bye, msg);
            target.closing = true;
            target.ready = false;
            target.signal.Set();
            // Detach immediately so callers see updated PeerCount/Ready and PeerLeft right away;
            // writer loop flushes the Bye frame before closing the socket.
            bool shouldNotify = false;
            lock (peersLock)
            {
                LanPeer cur;
                if (lanPeers.TryGetValue(peerId, out cur) && cur == target)
                {
                    lanPeers.Remove(peerId);
                    shouldNotify = target.wasReady;
                }
                UpdateHostReadyLocked();
            }
            if (shouldNotify)
                peerLeft.Enqueue(peerId);
        }
        void Fail(string reason)
        {
            if (!stopped)
                Status = reason;
            Dispose();
        }
        public void Dispose()
        {
            if (Steam && !stopped)
                CloseSteam();
            stopped = true;
            Ready = false;
            try
            {
                server?.Stop();
            }
            catch
            {
            }
            LanPeer[] toClose;
            lock (peersLock)
            {
                toClose = new LanPeer[lanPeers.Count];
                lanPeers.Values.CopyTo(toClose, 0);
                lanPeers.Clear();
            }
            for (int i = 0; i < toClose.Length; i++)
            {
                var p = toClose[i];
                if (p == null)
                    continue;
                p.ready = false;
                if (Interlocked.Exchange(ref p.closed, 1) == 0)
                {
                    p.signal.Set();
                    try
                    {
                        p.client?.Close();
                    }
                    catch
                    {
                    }
                }
            }
            var gp = guestPeer;
            if (gp != null)
            {
                gp.ready = false;
                if (Interlocked.Exchange(ref gp.closed, 1) == 0)
                {
                    gp.signal.Set();
                    try
                    {
                        gp.client?.Close();
                    }
                    catch
                    {
                    }
                }
            }
        }
    }
}

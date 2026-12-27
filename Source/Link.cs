using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Collections.Concurrent;
using System.Threading;
using System.Text;

namespace PlayLink
{
    public sealed partial class Link : IDisposable
    {
        const int Port = 28172, Max = 262144;
        readonly ConcurrentQueue<byte[]> inbox = new ConcurrentQueue<byte[]>(),
                                         outbox = new ConcurrentQueue<byte[]>();
        readonly AutoResetEvent signal = new AutoResetEvent(false);
        volatile TcpClient peer;
        TcpListener server;
        volatile bool stopped;
        public volatile bool Ready;
        public volatile string Status = "Connecting";
        public string Code;
        public bool Host;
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
        public void Start(string address, string version, bool host)
        {
            Host = host;
            var parts = address.Trim().Split('/');
            IPAddress ip;
            if (!IPAddress.TryParse(parts[0], out ip) || !Private(ip) ||
                (!host && (parts.Length != 2 || parts[1].Length != 32)))
                throw new Exception("Invalid private address or invite");
            Code = ip + "/" + (host ? Guid.NewGuid().ToString("N") : parts[1]);
            var hello = Encoding.UTF8.GetBytes("PL10|" + Code + "|" + version);
            if (host)
            {
                server = new TcpListener(ip, Port);
                server.Start(2);
                Status = "Waiting for friend";
            }
            Run(() =>
                {
                    try
                    {
                        if (host)
                        {
                            while (!stopped)
                            {
                                var client = server.AcceptTcpClient();
                                peer = client;
                                if (stopped)
                                {
                                    client.Close();
                                    return;
                                }
                                try
                                {
                                    Prepare(client);
                                    var stream = client.GetStream();
                                    if (!Equal(Read(stream), hello))
                                        throw new IOException();
                                    Write(stream, new byte[] { 1 });
                                    break;
                                }
                                catch
                                {
                                    client.Close();
                                    Status = "Rejected invite or version mismatch";
                                }
                            }
                            server.Stop();
                        }
                        else
                        {
                            var client = new TcpClient();
                            peer = client;
                            if (stopped)
                            {
                                client.Close();
                                return;
                            }
                            client.Connect(ip, Port);
                            Prepare(client);
                            Write(client.GetStream(), hello);
                            if (!Equal(Read(client.GetStream()), new byte[] { 1 }))
                                throw new IOException();
                        }
                        if (stopped)
                            return;
                        var socket = peer.GetStream();
                        Status = "Connected";
                        Ready = true;
                        Run(() =>
                            {
                                try
                                {
                                    while (!stopped)
                                    {
                                        byte[] data;
                                        if (outbox.TryDequeue(out data))
                                            Write(socket, data);
                                        else
                                            signal.WaitOne(500);
                                    }
                                }
                                catch
                                {
                                    Fail("Send failed");
                                }
                            });
                        while (!stopped)
                        {
                            var frame = Read(socket);
                            if (inbox.Count >= 256)
                                throw new IOException();
                            inbox.Enqueue(frame);
                        }
                    }
                    catch
                    {
                        Fail("Link closed • check invite and version");
                    }
                });
        }
        static bool Equal(byte[] a, byte[] b)
        {
            if (a.Length != b.Length)
                return false;
            int n = 0;
            for (int i = 0; i < a.Length; i++)
                n |= a[i] ^ b[i];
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
        public bool Receive(out byte[] data) => inbox.TryDequeue(out data);
        public bool Closed => stopped;
        public void Send(byte[] data, bool transient = false)
        {
            if (!Ready || stopped || (transient && outbox.Count > 4))
                return;
            if (data.Length > Max || outbox.Count >= 128)
            {
                Fail("Link overloaded");
                return;
            }
            if (Steam)
            {
                SteamSend(data, transient);
                return;
            }
            outbox.Enqueue(data);
            signal.Set();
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
            signal.Set();
            try
            {
                server?.Stop();
            }
            catch
            {
            }
            try
            {
                peer?.Close();
            }
            catch
            {
            }
        }
    }
}

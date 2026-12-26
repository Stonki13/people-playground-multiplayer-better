// In-memory Steam API for deterministic transport tests. Excluded from the plugin build.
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
    public readonly record struct SteamId(ulong Value)
    {
        public static implicit operator SteamId(ulong v) => new SteamId(v);
        public static implicit operator ulong(SteamId id) => id.Value;
    }
    public record struct Friend(SteamId Id)
    {
        public string Name => "Peer";
    }
    public enum P2PSessionError
    {
        Failed
    }
    public enum P2PSend
    {
        UnreliableNoDelay,
        Reliable
    }
    public struct Packet
    {
        public SteamId SteamId;
        public byte[] Data;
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
    }
    public static class SteamMatchmaking
    {
        public static Task<Lobby?> CreateLobbyAsync(int n) => Task.FromResult<Lobby?>(new Lobby());
        public static Task<Lobby?> JoinLobbyAsync(ulong id) => CreateLobbyAsync(2);
    }
    public static class SteamNetworking
    {
        public static Action<SteamId> OnP2PSessionRequest;
        public static Action<SteamId, P2PSessionError> OnP2PConnectionFailed;
        public static void AllowP2PPacketRelay(bool b)
        {
        }
        public static void AcceptP2PSessionWithUser(ulong id)
        {
        }
        public static void CloseP2PSessionWithUser(ulong id)
        {
        }
        static readonly Queue<Packet>[] queues = { new(), new(), new() };
        public static bool SendP2PPacket(ulong to, byte[] data, int size, int channel, P2PSend mode)
        {
            queues[to].Enqueue(new Packet { SteamId = SteamClient.SteamId, Data = data });
            return true;
        }
        public static Packet? ReadP2PPacket(int channel) =>
            queues[SteamClient.SteamId.Value].TryDequeue(out var p) ? p : null;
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
        host.OpenSteam(0, "Default");
        host.Pump();
        SteamClient.SteamId = 2;
        using (var mismatch = new Link())
        {
            mismatch.OpenSteam(99, "Abyss");
            Assert(mismatch.Closed, "map mismatch");
        }
        client.OpenSteam(99, "Default");
        client.Pump();
        SteamClient.SteamId = 1;
        host.Pump();
        SteamClient.SteamId = 2;
        client.Pump();
        Assert(host.Ready && client.Ready, "lobby handshake");
        SteamClient.SteamId = 3;
        var packet = new byte[9];
        packet[0] = 99;
        packet[8] = 2;
        SteamNetworking.SendP2PPacket(1, packet, 9, 172, P2PSend.Reliable);
        SteamClient.SteamId = 2;
        packet = new byte[9];
        packet[0] = 98;
        packet[8] = 2;
        SteamNetworking.SendP2PPacket(1, packet, 9, 172, P2PSend.Reliable);
        SteamClient.SteamId = 1;
        host.Pump();
        Assert(!host.Receive(out _), "foreign peer and stale lobby ignored");
        for (int i = 0; i < 20; i++)
            host.Send(new byte[] { 3, (byte)i }, true);
        host.Send(new byte[] { 4, 17 }, true);
        host.Send(new byte[] { 1, 42 });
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
        Assert(n == 5, "bounded outstanding frames");
        SteamClient.SteamId = 1;
        host.Pump();
        host.Send(new byte[] { 3, 50 }, true);
        SteamClient.SteamId = 2;
        client.Pump();
        Assert(client.Receive(out var f) && f[1] == 50, "ACK resumes snapshots");
        client.Dispose();
        SteamClient.SteamId = 1;
        host.Pump();
        Assert(host.Closed, "disconnect");
    }
}

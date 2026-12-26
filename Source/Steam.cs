using System;
using System.Linq;
using System.Collections.Generic;
using System.Collections.Concurrent;

using Steamworks;
using Steamworks.Data;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Link
    {
        const int Channel = 172;
        const byte Hello = 240, Welcome = 241, Ack = 242, Bye = 243;
        // Steam is initialized and pumped by People Playground. Never initialize or shut down its client
        // here.
        Lobby lobby;
        ulong peerId;
        bool joined, helloSent;
        string version;
        float deadline, lastMessage;
        // Cap reliable frames in flight so that a slow connection drops intermediate poses.
        int outstanding;
        readonly ConcurrentQueue<ulong> requests = new ConcurrentQueue<ulong>();
        public bool Steam { get; private set; }
        public bool InLobby => joined;
        public bool InviteFriend(ulong id) => joined && Host && lobby.InviteFriend(id);
        public void Invite()
        {
            if (joined && Host)
                SteamFriends.OpenGameInviteOverlay(lobby.Id);
        }
        public void OpenSteam(ulong id, string map)
        {
            if (!SteamworksInitialiser.IsInitialised || !SteamClient.IsLoggedOn)
                throw new Exception("Sign in to Steam first");
            Steam = true;
            Host = id == 0;
            version = "PL5|" + map;
            deadline = Time.realtimeSinceStartup + 45;
            Status = Host ? "Creating Steam lobby" : "Joining Steam lobby";
            SteamNetworking.AllowP2PPacketRelay(true);
            SteamNetworking.OnP2PSessionRequest += OnRequest;
            SteamNetworking.OnP2PConnectionFailed += OnFailure;
            Open(id);
        }
        void OnRequest(SteamId id)
        {
            if (!stopped && requests.Count < 16)
                requests.Enqueue(id);
        }
        volatile bool failed;
        void OnFailure(SteamId id, P2PSessionError error)
        {
            if ((ulong)id == peerId)
                failed = true;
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
                        throw new Exception("Check map, game and mod versions");
                    peerId = lobby.Owner.Id;
                    if (peerId == 0 || peerId == (ulong)SteamClient.SteamId)
                        throw new Exception("Host left");
                    Status = "Contacting Steam host";
                }
            }
            catch (Exception e)
            {
                Fail(e.Message);
            }
        }
        bool Member(ulong id) => id != 0 && id != (ulong)SteamClient.SteamId
                                 && lobby.Members.Any(f => (ulong)f.Id == id);
        public string PeerName =>
            joined ? lobby.Members.FirstOrDefault(f => (ulong)f.Id == peerId).Name : null;
        bool Packet(byte[] body, bool fast = false)
        {
            if (peerId == 0 || stopped)
                return false;
            var data = new byte[body.Length + 8];
            BitConverter.GetBytes((ulong)lobby.Id).CopyTo(data, 0);
            Buffer.BlockCopy(body, 0, data, 8, body.Length);
            return SteamNetworking.SendP2PPacket(peerId, data, data.Length, Channel,
                                                 fast ? P2PSend.UnreliableNoDelay : P2PSend.Reliable);
        }
        void SteamSend(byte[] bytes, bool transient)
        {
            if (bytes[0] == 4 && transient)
            {
                Packet(bytes, true);
                return;
            }
            if (transient && outstanding >= 5)
                return;
            if (!Packet(bytes))
            {
                Fail("Steam send failed");
                return;
            }
            if (bytes[0] == 3)
                outstanding++;
        }
        public void Pump()
        {
            if (!Steam || stopped)
                return;
            float now = Time.realtimeSinceStartup;
            if (failed || (!Ready && (!Host || !joined || peerId != 0) && now > deadline) ||
                (Ready && now - lastMessage > 20))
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
            if (Host && peerId == 0)
            {
                foreach (var friend in lobby.Members)
                {
                    if (friend.Id == SteamClient.SteamId)
                        continue;
                    peerId = friend.Id;
                    deadline = now + 35;
                    Status = "Waiting for handshake";
                    break;
                }
            }
            while (requests.TryDequeue(out var sender))
            {
                if (sender == peerId && Member(sender))
                    SteamNetworking.AcceptP2PSessionWithUser(sender);
            }
            if (peerId == 0)
                return;
            if (!helloSent)
            {
                helloSent = true;
                SteamNetworking.AcceptP2PSessionWithUser(peerId);
                if (!Host && !Packet(new[] { Hello }))
                {
                    Fail("Steam handshake failed");
                    return;
                }
            }
            for (int i = 0; i < 160 && !stopped; i++)
            {
                var packet = SteamNetworking.ReadP2PPacket(Channel);
                if (!packet.HasValue)
                    break;
                var data = packet.Value.Data;
                if ((ulong)packet.Value.SteamId != peerId || data.Length < 9 || data.Length > Max + 8 ||
                    BitConverter.ToUInt64(data, 0) != (ulong)lobby.Id)
                    continue;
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
                        continue;
                    if (Host && !Packet(new[] { Welcome }))
                    {
                        Fail("Steam handshake failed");
                        return;
                    }
                    Ready = true;
                    Status = "Steam connected";
                    continue;
                }
                if (op == Ack)
                {
                    if (outstanding > 0)
                        outstanding--;
                    continue;
                }
                if (op == 3)
                    Packet(new[] { Ack });
                if (inbox.Count >= 256)
                {
                    Fail("Steam queue full");
                    return;
                }
                var body = new byte[data.Length - 8];
                Buffer.BlockCopy(data, 8, body, 0, body.Length);
                inbox.Enqueue(body);
            }
        }
        void CloseSteam()
        {
            SteamNetworking.OnP2PSessionRequest -= OnRequest;
            SteamNetworking.OnP2PConnectionFailed -= OnFailure;
            if (!SteamClient.IsValid)
                return;
            if (peerId != 0)
            {
                if (Ready)
                    Packet(new[] { Bye });
                SteamNetworking.CloseP2PSessionWithUser(peerId);
            }
            if (joined)
                lobby.Leave();
            joined = false;
        }
    }
}

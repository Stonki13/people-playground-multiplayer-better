using System;
using System.IO;
using System.Collections.Generic;
using UnityEngine;

namespace PlayLink
{
    [Flags]
    public enum HostPerms : uint
    {
        None = 0u,
        AllowSpawn = 1u << 0,
        AllowContraptions = 1u << 1,
        AllowPause = 1u << 2,
        AllowSlowMo = 1u << 3,
        AllowClear = 1u << 4,
        AllowDelete = 1u << 5,
        AllowExplosives = 1u << 6,
        AllowEnvironment = 1u << 7,
        AllowWires = 1u << 8,
        AllowVehicles = 1u << 9,
        AllowContextActions = 1u << 10,
        AllowPowers = 1u << 11,
        All = AllowSpawn | AllowContraptions | AllowPause | AllowSlowMo | AllowClear | AllowDelete |
              AllowExplosives | AllowEnvironment | AllowWires | AllowVehicles | AllowContextActions |
              AllowPowers
    }

    public struct PermRow
    {
        public readonly HostPerms Flag;
        public readonly string Label;
        public readonly bool Enabled;

        public PermRow(HostPerms flag, string label, bool enabled)
        {
            Flag = flag;
            Label = label;
            Enabled = enabled;
        }
    }

    public struct ChatMessage
    {
        public readonly int PeerId;
        public readonly string Sender;
        public readonly string Text;
        public readonly float Time;
        public readonly bool IsSystem;

        public ChatMessage(int peerId, string sender, string text, float time, bool isSystem = false)
        {
            PeerId = peerId;
            Sender = sender;
            Text = text;
            Time = time;
            IsSystem = isSystem;
        }
    }

    public sealed partial class Session
    {
        const byte PermsSync = 41, ChatOp = 47;
        const int MaxChatMessages = 50, MaxChatLength = 160;
        const float ChatCooldownSeconds = 0.4f;

        static readonly KeyValuePair<HostPerms, string>[] PermDefinitions =
        {
            new KeyValuePair<HostPerms, string>(HostPerms.AllowSpawn, "Spawn"),
            new KeyValuePair<HostPerms, string>(HostPerms.AllowContraptions, "Contraptions"),
            new KeyValuePair<HostPerms, string>(HostPerms.AllowPause, "Pause"),
            new KeyValuePair<HostPerms, string>(HostPerms.AllowSlowMo, "Slow Mo"),
            new KeyValuePair<HostPerms, string>(HostPerms.AllowClear, "Clear Map"),
            new KeyValuePair<HostPerms, string>(HostPerms.AllowDelete, "Delete / Undo"),
            new KeyValuePair<HostPerms, string>(HostPerms.AllowExplosives, "Explosives"),
            new KeyValuePair<HostPerms, string>(HostPerms.AllowEnvironment, "Environment"),
            new KeyValuePair<HostPerms, string>(HostPerms.AllowWires, "Wires"),
            new KeyValuePair<HostPerms, string>(HostPerms.AllowVehicles, "Vehicles"),
            new KeyValuePair<HostPerms, string>(HostPerms.AllowContextActions, "Context Menu"),
            new KeyValuePair<HostPerms, string>(HostPerms.AllowPowers, "Powers")
        };

        HostPerms hostPerms = HostPerms.All;
        readonly Dictionary<int, HostPerms> peerPermOverrides = new Dictionary<int, HostPerms>();
        readonly HashSet<int> mutedPeers = new HashSet<int>();
        readonly Dictionary<int, float> chatCooldowns = new Dictionary<int, float>();
        readonly List<ChatMessage> chatMessages = new List<ChatMessage>(MaxChatMessages);
        int unreadChatCount;
        float localChatCooldownUntil;
        readonly Dictionary<long, float> denyCooldowns = new Dictionary<long, float>();
        static readonly Dictionary<int, bool> explosiveAssetCache = new Dictionary<int, bool>();

        public HostPerms CurrentPerms => hostPerms;
        public int UnreadChatCount => unreadChatCount;

        public HostPerms GetEffectivePerms(int peerId)
        {
            if (peerId <= 0)
                return hostPerms;
            return peerPermOverrides.TryGetValue(peerId, out var custom) ? custom : hostPerms;
        }

        public bool HasPeerPermOverride(int peerId) =>
            peerId > 0 && peerPermOverrides.ContainsKey(peerId);

        public bool GetPerm(HostPerms flag) => (hostPerms & flag) == flag;

        // Returns the active permission flag value (on Host checks activePeerId override if set; on Guest reflects host mirror).
        public bool HasPerm(HostPerms flag)
        {
            HostPerms effective = Host && activePeerId > 0 ? GetEffectivePerms(activePeerId) : hostPerms;
            return (effective & flag) == flag;
        }

        public void SetPerm(HostPerms flag, bool enabled)
        {
            if (link != null && Guest)
                return;
            HostPerms next = enabled
                                 ? (hostPerms | (flag & HostPerms.All))
                                 : (hostPerms & ~(flag & HostPerms.All));
            if (next == hostPerms)
                return;
            hostPerms = next;
            BroadcastPerms();
        }

        public void TogglePerm(HostPerms flag)
        {
            SetPerm(flag, !GetPerm(flag));
        }

        public void ApplyPreset(bool allOn)
        {
            if (link != null && Guest)
                return;
            HostPerms next = allOn ? HostPerms.All : HostPerms.None;
            if (next == hostPerms)
                return;
            hostPerms = next;
            BroadcastPerms();
        }

        public void SetPeerPerm(int peerId, HostPerms flag, bool enabled)
        {
            if (link != null && Guest)
                return;
            if (peerId <= 0)
            {
                SetPerm(flag, enabled);
                return;
            }
            HostPerms cur = GetEffectivePerms(peerId);
            HostPerms next = enabled
                                 ? (cur | (flag & HostPerms.All))
                                 : (cur & ~(flag & HostPerms.All));
            if (peerPermOverrides.ContainsKey(peerId) && next == cur)
                return;
            peerPermOverrides[peerId] = next;
            SyncPermsTo(peerId);
        }

        public void TogglePeerPerm(int peerId, HostPerms flag)
        {
            if (peerId <= 0)
            {
                TogglePerm(flag);
                return;
            }
            SetPeerPerm(peerId, flag, (GetEffectivePerms(peerId) & flag) != flag);
        }

        public void ApplyPeerPreset(int peerId, bool allOn)
        {
            if (link != null && Guest)
                return;
            if (peerId <= 0)
            {
                ApplyPreset(allOn);
                return;
            }
            HostPerms next = allOn ? HostPerms.All : HostPerms.None;
            if (peerPermOverrides.TryGetValue(peerId, out var cur) && cur == next)
                return;
            peerPermOverrides[peerId] = next;
            SyncPermsTo(peerId);
        }

        public void ResetPeerPerms(int peerId)
        {
            if (link != null && Guest)
                return;
            if (peerId <= 0 || !peerPermOverrides.Remove(peerId))
                return;
            SyncPermsTo(peerId);
        }

        public bool IsPeerMuted(int peerId) => peerId > 0 && mutedPeers.Contains(peerId);

        public void SetPeerMuted(int peerId, bool muted)
        {
            if (link != null && Guest || peerId <= 0)
                return;
            if (muted)
                mutedPeers.Add(peerId);
            else
                mutedPeers.Remove(peerId);
        }

        public void TogglePeerMuted(int peerId)
        {
            SetPeerMuted(peerId, !IsPeerMuted(peerId));
        }

        public PermRow[] GetPermRows() => BuildPermRows(hostPerms);

        public PermRow[] GetPermRowsFor(int peerId) =>
            peerId <= 0 ? BuildPermRows(hostPerms) : BuildPermRows(GetEffectivePerms(peerId));

        static PermRow[] BuildPermRows(HostPerms mask)
        {
            var rows = new PermRow[PermDefinitions.Length];
            for (int i = 0; i < PermDefinitions.Length; i++)
            {
                var def = PermDefinitions[i];
                rows[i] = new PermRow(def.Key, def.Value, (mask & def.Key) == def.Key);
            }
            return rows;
        }

        byte[] BuildPermsPacket(HostPerms mask)
        {
            using (var ms = new MemoryStream(5)) using (var w = new BinaryWriter(ms))
            {
                w.Write(PermsSync);
                w.Write((uint)(mask & HostPerms.All));
                return ms.ToArray();
            }
        }

        internal void SyncPermsTo(int peerId)
        {
            if (!Host || link == null || peerId <= 0)
                return;
            try
            {
                link.SendTo(peerId, BuildPermsPacket(GetEffectivePerms(peerId)), false);
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink SyncPermsTo failed: " + e.Message);
            }
        }

        internal void BroadcastPerms()
        {
            if (!Host || link == null || !link.Ready)
                return;
            try
            {
                var connected = link.Peers();
                for (int i = 0; i < connected.Length; i++)
                {
                    int pid = connected[i].Id;
                    link.SendTo(pid, BuildPermsPacket(GetEffectivePerms(pid)), false);
                }
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink BroadcastPerms failed: " + e.Message);
            }
        }

        internal void ReadPerms(BinaryReader r)
        {
            if (!Guest)
                return;
            try
            {
                uint raw = r.ReadUInt32();
                hostPerms = (HostPerms)(raw & (uint)HostPerms.All);
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink bad PermsSync packet: " + e.Message);
            }
        }

        internal void ClearPeerPerms(int peerId)
        {
            if (peerId <= 0)
                return;
            peerPermOverrides.Remove(peerId);
            mutedPeers.Remove(peerId);
            chatCooldowns.Remove(peerId);
        }

        internal void ResetPerms()
        {
            hostPerms = HostPerms.All;
            peerPermOverrides.Clear();
            mutedPeers.Clear();
            chatCooldowns.Clear();
            chatMessages.Clear();
            unreadChatCount = 0;
            localChatCooldownUntil = 0f;
            denyCooldowns.Clear();
            explosiveAssetCache.Clear();
        }

        static string SanitizeChatText(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return "";
            var sb = new System.Text.StringBuilder(Math.Min(raw.Length, MaxChatLength));
            bool prevSpace = false;
            for (int i = 0; i < raw.Length && sb.Length < MaxChatLength; i++)
            {
                char c = raw[i];
                if (c == '\r' || c == '\n' || c == '\t')
                    c = ' ';
                else if (char.IsControl(c))
                    continue;
                if (c == ' ')
                {
                    if (prevSpace || sb.Length == 0)
                        continue;
                    prevSpace = true;
                }
                else
                {
                    prevSpace = false;
                }
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        void AppendChatMessage(int peerId, string sender, string text, bool isSystem)
        {
            if (string.IsNullOrEmpty(text))
                return;
            if (string.IsNullOrEmpty(sender))
                sender = isSystem ? "System" : (peerId == 0 ? "Host" : ("Player " + peerId));
            if (chatMessages.Count >= MaxChatMessages)
                chatMessages.RemoveAt(0);
            chatMessages.Add(new ChatMessage(peerId, sender, text, Time.realtimeSinceStartup, isSystem));
            if (!isSystem && (link == null || peerId != link.LocalPeerId))
                unreadChatCount++;
        }

        void BroadcastChatPacket(int senderPeerId, string senderName, string text, bool isSystem)
        {
            if (!Host || link == null || !link.Ready)
                return;
            Send(ChatOp, w =>
            {
                w.Write(senderPeerId);
                w.Write(senderName ?? "");
                w.Write(text ?? "");
                w.Write(isSystem);
            });
        }

        internal void AddSystemChat(string text, bool broadcast = false)
        {
            string clean = SanitizeChatText(text);
            if (string.IsNullOrEmpty(clean))
                return;
            AppendChatMessage(-1, "System", clean, true);
            if (broadcast && Host && link != null && link.Ready)
                BroadcastChatPacket(-1, "System", clean, true);
        }

        public void SendChat(string text)
        {
            string clean = SanitizeChatText(text);
            if (string.IsNullOrEmpty(clean))
                return;
            float now = Time.realtimeSinceStartup;
            if (now < localChatCooldownUntil)
                return;
            localChatCooldownUntil = now + ChatCooldownSeconds;
            if (link == null)
            {
                AppendChatMessage(0, "Local", clean, false);
                return;
            }
            if (Host)
            {
                string sender = link.GetPeerName(0);
                if (string.IsNullOrEmpty(sender))
                    sender = "Host";
                AppendChatMessage(0, sender, clean, false);
                if (link.Ready)
                    BroadcastChatPacket(0, sender, clean, false);
                return;
            }
            if (!link.Ready)
                return;
            Send(ChatOp, w => w.Write(clean));
        }

        public ChatMessage[] GetChatMessages() => chatMessages.ToArray();

        public void MarkChatRead() => unreadChatCount = 0;

        internal void ReadChat(int fromPeerId, BinaryReader r)
        {
            if (Host)
            {
                if (fromPeerId <= 0)
                    return;
                string raw = r.ReadString();
                if (IsPeerMuted(fromPeerId))
                {
                    TellPeer(fromPeerId, "You are muted by the host");
                    return;
                }
                float now = Time.realtimeSinceStartup;
                if (chatCooldowns.TryGetValue(fromPeerId, out float until) && now < until)
                    return;
                chatCooldowns[fromPeerId] = now + ChatCooldownSeconds;
                string clean = SanitizeChatText(raw);
                if (string.IsNullOrEmpty(clean))
                    return;
                string sender = link != null ? link.GetPeerName(fromPeerId) : ("Player " + fromPeerId);
                if (string.IsNullOrEmpty(sender))
                    sender = "Player " + fromPeerId;
                AppendChatMessage(fromPeerId, sender, clean, false);
                BroadcastChatPacket(fromPeerId, sender, clean, false);
                return;
            }
            if (Guest)
            {
                int senderPeerId = r.ReadInt32();
                string senderName = r.ReadString();
                string text = SanitizeChatText(r.ReadString());
                bool isSystem = r.BaseStream.Position < r.BaseStream.Length && r.ReadBoolean();
                if (senderName.Length > 40)
                    senderName = senderName.Substring(0, 40);
                AppendChatMessage(senderPeerId, senderName, text, isSystem);
            }
        }

        // Sends a targeted Notice to ONLY peerId (never broadcasts to other players).
        internal void DenyGuest(int peerId, string label)
        {
            string safeLabel = string.IsNullOrEmpty(label) ? "Action" : label;
            string msg = "Host disabled " + safeLabel;
            if (msg.Length > 120)
                msg = msg.Substring(0, 120);

            if (!Host || link == null)
            {
                Notify(msg);
                return;
            }
            if (peerId <= 0)
                return;

            long cooldownKey = ((long)peerId << 32) ^ (uint)safeLabel.GetHashCode();
            float now = Time.realtimeSinceStartup;
            if (denyCooldowns.TryGetValue(cooldownKey, out float until) && now < until)
                return;
            if (denyCooldowns.Count > 128)
                denyCooldowns.Clear();
            denyCooldowns[cooldownKey] = now + 1.0f;

            try
            {
                using (var ms = new MemoryStream()) using (var w = new BinaryWriter(ms))
                {
                    w.Write(Notice);
                    w.Write(msg);
                    link.SendTo(peerId, ms.ToArray(), false);
                }
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink DenyGuest failed: " + e.Message);
            }
        }

        static readonly string[] ExplosiveNameTokens =
        {
            "bomb", "nuke", "nuclear", "grenade", "dynamite", "tnt", "c4", "explosive",
            "missile", "rocket", "firework", "mortar", "landmine", "sticky"
        };

        public static bool IsExplosiveAsset(SpawnableAsset asset)
        {
            if (!asset)
                return false;
            int id = asset.GetInstanceID();
            if (explosiveAssetCache.TryGetValue(id, out bool cached))
                return cached;

            bool explosive = ComputeIsExplosiveAsset(asset);
            explosiveAssetCache[id] = explosive;
            return explosive;
        }

        static bool ComputeIsExplosiveAsset(SpawnableAsset asset)
        {
            if (asset.Category && !string.IsNullOrEmpty(asset.Category.name))
            {
                if (asset.Category.name.IndexOf("explosive", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            if (asset.Prefab)
            {
                var p = asset.Prefab;
#pragma warning disable 0612, 0618
                if (p.GetComponentInChildren<ExplosiveBehaviour>(true) ||
                    p.GetComponentInChildren<AtomBombBehaviour>(true) ||
                    p.GetComponentInChildren<AtomBombExplosionBehaviour>(true) ||
                    p.GetComponentInChildren<NewAtomBombExplosionBehaviour>(true) ||
#pragma warning restore 0612, 0618
                    p.GetComponentInChildren<OnlyExplosionBehaviour>(true) ||
                    p.GetComponentInChildren<SeismicChargeExplosionBehaviour>(true) ||
                    p.GetComponentInChildren<StickyGrenadeBehaviour>(true) ||
                    p.GetComponentInChildren<SpikeGrenadeBehaviour>(true) ||
                    p.GetComponentInChildren<RocketLauncherBehaviour>(true) ||
                    p.GetComponentInChildren<LaunchedRocketBehaviour>(true) ||
                    p.GetComponentInChildren<JavelinMissileBehaviour>(true) ||
                    p.GetComponentInChildren<FireworksBehaviour>(true) ||
                    p.GetComponentInChildren<ExplosiveAttachmentBehaviour>(true) ||
                    p.GetComponentInChildren<UnderwaterExplosionBehaviour>(true) ||
                    p.GetComponentInChildren<DecimatorBehaviour>(true) ||
                    p.GetComponentInChildren<GasTankBehaviour>(true))
                    return true;
                return false;
            }

            // Fallback name token match only for prefab-less (InstantiateOverride-only) assets.
            string name = (asset.name ?? "").ToLowerInvariant();
            for (int i = 0; i < ExplosiveNameTokens.Length; i++)
            {
                if (MatchesWordToken(name, ExplosiveNameTokens[i]))
                    return true;
            }
            return false;
        }

        static bool MatchesWordToken(string text, string token)
        {
            int idx = 0;
            while ((idx = text.IndexOf(token, idx, StringComparison.Ordinal)) >= 0)
            {
                bool leftOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
                int end = idx + token.Length;
                bool rightOk = end >= text.Length || !char.IsLetterOrDigit(text[end]);
                if (leftOk && rightOk)
                    return true;
                idx = end;
            }
            return false;
        }
    }
}

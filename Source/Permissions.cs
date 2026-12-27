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
        All = AllowSpawn | AllowContraptions | AllowPause | AllowSlowMo | AllowClear | AllowDelete |
              AllowExplosives | AllowEnvironment | AllowWires | AllowVehicles | AllowContextActions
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

    public sealed partial class Session
    {
        const byte PermsSync = 41;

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
            new KeyValuePair<HostPerms, string>(HostPerms.AllowContextActions, "Context Menu")
        };

        HostPerms hostPerms = HostPerms.All;
        readonly Dictionary<long, float> denyCooldowns = new Dictionary<long, float>();
        static readonly Dictionary<int, bool> explosiveAssetCache = new Dictionary<int, bool>();

        public HostPerms CurrentPerms => hostPerms;

        public bool GetPerm(HostPerms flag) => (hostPerms & flag) == flag;

        // Returns the active permission flag value (on Host used to enforce guest actions; on Guest reflects host mirror).
        public bool HasPerm(HostPerms flag) => (hostPerms & flag) == flag;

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

        public PermRow[] GetPermRows()
        {
            var rows = new PermRow[PermDefinitions.Length];
            for (int i = 0; i < PermDefinitions.Length; i++)
            {
                var def = PermDefinitions[i];
                rows[i] = new PermRow(def.Key, def.Value, (hostPerms & def.Key) == def.Key);
            }
            return rows;
        }

        byte[] BuildPermsPacket()
        {
            using (var ms = new MemoryStream(5)) using (var w = new BinaryWriter(ms))
            {
                w.Write(PermsSync);
                w.Write((uint)(hostPerms & HostPerms.All));
                return ms.ToArray();
            }
        }

        internal void SyncPermsTo(int peerId)
        {
            if (!Host || link == null || peerId <= 0)
                return;
            try
            {
                link.SendTo(peerId, BuildPermsPacket(), false);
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
                link.Send(BuildPermsPacket(), false);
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

        internal void ResetPerms()
        {
            hostPerms = HostPerms.All;
            denyCooldowns.Clear();
            explosiveAssetCache.Clear();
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

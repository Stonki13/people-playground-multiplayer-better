using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Collections.Generic;
using UnityEngine;
using HarmonyLib;

namespace PlayLink
{
    public enum ModMatchStatus
    {
        Matched = 0,
        MissingFromGuest = 1,
        ExtraOnGuest = 2
    }

    public sealed class ModEntry
    {
        public string Id = "";
        public string Name = "";
        public string WorkshopId = "";
        public string Author = "";
        public string Version = "";
        public ModMatchStatus Status = ModMatchStatus.Matched;

        public bool IsWorkshop => !string.IsNullOrEmpty(WorkshopId);
        public string WorkshopUrl => IsWorkshop ? Session.GetWorkshopUrl(WorkshopId) : "";

        public ModEntry Clone(ModMatchStatus status)
        {
            return new ModEntry
            {
                Id = Id ?? "",
                Name = Name ?? "",
                WorkshopId = WorkshopId ?? "",
                Author = Author ?? "",
                Version = Version ?? "",
                Status = status
            };
        }
    }

    public sealed class ModSyncSummary
    {
        public ModEntry[] HostMods = Array.Empty<ModEntry>();
        public ModEntry[] LocalMods = Array.Empty<ModEntry>();
        public ModEntry[] Matched = Array.Empty<ModEntry>();
        public ModEntry[] MissingFromGuest = Array.Empty<ModEntry>();
        public ModEntry[] ExtraOnGuest = Array.Empty<ModEntry>();

        public bool HasMissing => MissingFromGuest.Length > 0;
        public bool AllMatched => MissingFromGuest.Length == 0 && ExtraOnGuest.Length == 0;
    }

    public sealed partial class Session
    {
        const byte ModList = 42;
        const int MaxModManifestEntries = 128;
        const int MaxModIdLength = 128;
        const int MaxModNameLength = 128;
        const int MaxModWorkshopIdLength = 32;
        const int MaxModAuthorLength = 96;
        const int MaxModVersionLength = 32;

        static readonly FieldInfo catalogSpawnableByModField =
            AccessTools.Field(typeof(CatalogBehaviour), "spawnableByMod");
        static readonly FieldInfo catalogBeforeSpawnField =
            AccessTools.Field(typeof(CatalogBehaviour), "beforeSpawnByAsset");
        static readonly FieldInfo catalogAfterSpawnField =
            AccessTools.Field(typeof(CatalogBehaviour), "afterSpawnByAsset");
        static readonly FieldInfo spawnableModMetadataField =
            AccessTools.Field(typeof(SpawnableAsset), "RelevantModMetadata");

        bool workshopPatched;
        ModEntry[] localModsCache = Array.Empty<ModEntry>();
        ModEntry[] hostModsCache = Array.Empty<ModEntry>();
        ModSyncSummary modSummaryCache = new ModSyncSummary();
        readonly Dictionary<int, ModEntry[]> peerMods = new Dictionary<int, ModEntry[]>();
        readonly HashSet<string> warnedMissingAssets = new HashSet<string>(StringComparer.Ordinal);
        bool localModsDirty = true;
        bool hasAnyActiveModsCache;
        float lastModScanTime = -999f;

        public ModSyncSummary ModSummary
        {
            get
            {
                EnsureLocalModsFresh();
                return modSummaryCache;
            }
        }

        public ModEntry[] HostMods
        {
            get
            {
                EnsureLocalModsFresh();
                return Host ? localModsCache : hostModsCache;
            }
        }

        public ModEntry[] LocalMods
        {
            get
            {
                EnsureLocalModsFresh();
                return localModsCache;
            }
        }

        public int MissingModCount
        {
            get
            {
                EnsureLocalModsFresh();
                return modSummaryCache.MissingFromGuest.Length;
            }
        }

        public ModEntry[] GetModRows()
        {
            var s = ModSummary;
            if (Host || link == null)
                return s.LocalMods;
            var rows = new ModEntry[s.MissingFromGuest.Length + s.Matched.Length + s.ExtraOnGuest.Length];
            int idx = 0;
            Array.Copy(s.MissingFromGuest, 0, rows, idx, s.MissingFromGuest.Length);
            idx += s.MissingFromGuest.Length;
            Array.Copy(s.Matched, 0, rows, idx, s.Matched.Length);
            idx += s.Matched.Length;
            Array.Copy(s.ExtraOnGuest, 0, rows, idx, s.ExtraOnGuest.Length);
            return rows;
        }

        public static string SanitizeWorkshopId(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return "";
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length && sb.Length < MaxModWorkshopIdLength; i++)
            {
                char c = raw[i];
                if (c >= '0' && c <= '9')
                    sb.Append(c);
            }
            string digits = sb.ToString();
            if (digits.Length < 4 || digits == "0000")
                return "";
            return digits;
        }

        public static string GetWorkshopUrl(string workshopId)
        {
            string digits = SanitizeWorkshopId(workshopId);
            return digits.Length > 0
                       ? "https://steamcommunity.com/sharedfiles/filedetails/?id=" + digits
                       : "";
        }

        public static void OpenWorkshopPage(string workshopId)
        {
            string url = GetWorkshopUrl(workshopId);
            if (url.Length == 0)
                return;
            try
            {
                if (SteamworksInitialiser.IsInitialised && Steamworks.SteamClient.IsLoggedOn)
                {
                    Steamworks.SteamFriends.OpenWebOverlay(url);
                    return;
                }
            }
            catch
            {
            }
            try
            {
                Application.OpenURL(url);
            }
            catch (Exception e)
            {
                Debug.LogWarning("PlayLink failed to open Workshop page: " + e.Message);
            }
        }

        void PatchWorkshopMods(Harmony patch)
        {
            if (workshopPatched)
                return;
            workshopPatched = true;
            try
            {
                ModLoaderRegistry.OnModLoaded.AddListener(OnLocalModsChanged);
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink ModLoaderRegistry hook: " + e.Message);
            }
#pragma warning disable 0612, 0618
            try
            {
                ModLoader.ModListChanged += OnLegacyModListChanged;
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink legacy ModLoader hook: " + e.Message);
            }
#pragma warning restore 0612, 0618
            RefreshLocalMods();
        }

        void OnLocalModsChanged()
        {
            localModsDirty = true;
            RefreshLocalMods();
            if (Host && link != null && link.Ready)
                BroadcastModList();
        }

        void OnLegacyModListChanged(object sender, EventArgs e)
        {
            OnLocalModsChanged();
        }

        void EnsureLocalModsFresh()
        {
            if (localModsDirty || Time.realtimeSinceStartup - lastModScanTime > 10f)
                RefreshLocalMods();
        }

        internal void RefreshLocalMods()
        {
            localModsDirty = false;
            lastModScanTime = Time.realtimeSinceStartup;
            localModsCache = CollectLocalMods();
            hasAnyActiveModsCache = localModsCache.Length > 0;
            RebuildModSummary();
        }

        static string ClampModString(string value, int maxLen)
        {
            if (string.IsNullOrEmpty(value))
                return "";
            string trimmed = value.Trim();
            return trimmed.Length > maxLen ? trimmed.Substring(0, maxLen) : trimmed;
        }

        static string ModDedupKey(ModEntry e)
        {
            if (e == null)
                return "";
            if (!string.IsNullOrEmpty(e.WorkshopId))
                return "ugc:" + e.WorkshopId;
            if (!string.IsNullOrEmpty(e.Id))
                return "id:" + e.Id.ToLowerInvariant();
            return "name:" + (e.Name ?? "").ToLowerInvariant() + "|" + (e.Author ?? "").ToLowerInvariant();
        }

        static bool ModEntriesMatch(ModEntry a, ModEntry b)
        {
            if (a == null || b == null)
                return false;
            if (!string.IsNullOrEmpty(a.WorkshopId) && !string.IsNullOrEmpty(b.WorkshopId))
                return string.Equals(a.WorkshopId, b.WorkshopId, StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(a.Id) && !string.IsNullOrEmpty(b.Id))
                return string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(a.Name) && !string.IsNullOrEmpty(b.Name))
                return string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return false;
        }

        static ulong TryFindUgcId(Mod mod, List<ModSteamSource> steamSources)
        {
            if (mod == null)
                return 0UL;
            if (mod.Source is ModSteamSource direct && direct.TryGetUgcIdentity(mod, out ulong directId) &&
                directId > 0UL)
                return directId;
            for (int i = 0; i < steamSources.Count; i++)
            {
                if (steamSources[i].TryGetUgcIdentity(mod, out ulong id) && id > 0UL)
                    return id;
            }
            return 0UL;
        }

        static ModEntry[] CollectLocalMods()
        {
            var results = new List<ModEntry>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var steamSources = new List<ModSteamSource>();

            try
            {
                foreach (var src in ModLoaderRegistry.Sources)
                {
                    if (src is ModSteamSource ss)
                        steamSources.Add(ss);
                }
            }
            catch
            {
            }

            try
            {
                foreach (var mod in ModLoaderRegistry.Mods)
                {
                    if (mod == null || mod.Info == null || !mod.IsEnabled || mod.HasErrors)
                        continue;
                    ulong ugcId = TryFindUgcId(mod, steamSources);
                    string author = "";
                    if (mod.Info.Authors != null && mod.Info.Authors.Length > 0)
                        author = string.Join(", ", mod.Info.Authors.Where(a => !string.IsNullOrWhiteSpace(a)));
                    var entry = new ModEntry
                    {
                        Id = ClampModString(mod.Info.Identifier, MaxModIdLength),
                        Name = ClampModString(mod.Info.Name, MaxModNameLength),
                        WorkshopId = ugcId > 0UL ? SanitizeWorkshopId(ugcId.ToString()) : "",
                        Author = ClampModString(author, MaxModAuthorLength),
                        Version = ClampModString(mod.Info.Version, MaxModVersionLength),
                        Status = ModMatchStatus.Matched
                    };
                    if (entry.Name.Length == 0 && entry.Id.Length == 0)
                        continue;
                    if (entry.Name.Length == 0)
                        entry.Name = entry.Id;
                    string key = ModDedupKey(entry);
                    if (seen.Add(key) && results.Count < MaxModManifestEntries)
                        results.Add(entry);
                }
            }
            catch
            {
            }

#pragma warning disable 0612, 0618
            try
            {
                if (ModLoader.LoadedMods != null)
                {
                    for (int i = 0; i < ModLoader.LoadedMods.Count; i++)
                    {
                        var meta = ModLoader.LoadedMods[i];
                        if (meta == null || !meta.Active || meta.HasErrors)
                            continue;
                        string wsId = SanitizeWorkshopId(meta.UGCIdentity);
                        string id = wsId.Length > 0
                                        ? wsId
                                        : ClampModString(
                                              !string.IsNullOrWhiteSpace(meta.CreatorUGCIdentity)
                                                  ? meta.CreatorUGCIdentity
                                                  : ((meta.Author ?? "").Trim() + "-" +
                                                     (meta.Name ?? "").Trim() + "-local"),
                                              MaxModIdLength);
                        var entry = new ModEntry
                        {
                            Id = ClampModString(id, MaxModIdLength),
                            Name = ClampModString(meta.Name, MaxModNameLength),
                            WorkshopId = wsId,
                            Author = ClampModString(meta.Author, MaxModAuthorLength),
                            Version = ClampModString(meta.ModVersion, MaxModVersionLength),
                            Status = ModMatchStatus.Matched
                        };
                        if (entry.Name.Length == 0 && entry.Id.Length == 0)
                            continue;
                        if (entry.Name.Length == 0)
                            entry.Name = entry.Id;
                        string key = ModDedupKey(entry);
                        if (seen.Add(key) && results.Count < MaxModManifestEntries)
                            results.Add(entry);
                    }
                }
            }
            catch
            {
            }
#pragma warning restore 0612, 0618

            results.Sort((a, b) =>
                             string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            return results.ToArray();
        }

        static ModSyncSummary ComputeModSummary(ModEntry[] hostList, ModEntry[] localList)
        {
            hostList = hostList ?? Array.Empty<ModEntry>();
            localList = localList ?? Array.Empty<ModEntry>();

            var matched = new List<ModEntry>();
            var missing = new List<ModEntry>();
            var extra = new List<ModEntry>();
            var localMatched = new bool[localList.Length];

            for (int i = 0; i < hostList.Length; i++)
            {
                var h = hostList[i];
                if (h == null)
                    continue;
                int found = -1;
                for (int j = 0; j < localList.Length; j++)
                {
                    if (!localMatched[j] && ModEntriesMatch(h, localList[j]))
                    {
                        found = j;
                        break;
                    }
                }
                if (found >= 0)
                {
                    localMatched[found] = true;
                    matched.Add(h.Clone(ModMatchStatus.Matched));
                }
                else
                {
                    missing.Add(h.Clone(ModMatchStatus.MissingFromGuest));
                }
            }

            for (int j = 0; j < localList.Length; j++)
            {
                if (!localMatched[j] && localList[j] != null)
                    extra.Add(localList[j].Clone(ModMatchStatus.ExtraOnGuest));
            }

            var hostCopy = new ModEntry[hostList.Length];
            for (int i = 0; i < hostList.Length; i++)
                hostCopy[i] = hostList[i].Clone(ModMatchStatus.Matched);

            var localCopy = new ModEntry[localList.Length];
            for (int i = 0; i < localList.Length; i++)
                localCopy[i] = localList[i].Clone(ModMatchStatus.Matched);

            return new ModSyncSummary
            {
                HostMods = hostCopy,
                LocalMods = localCopy,
                Matched = matched.ToArray(),
                MissingFromGuest = missing.ToArray(),
                ExtraOnGuest = extra.ToArray()
            };
        }

        void RebuildModSummary()
        {
            if (Host || link == null)
                modSummaryCache = ComputeModSummary(localModsCache, localModsCache);
            else
                modSummaryCache = ComputeModSummary(hostModsCache, localModsCache);
        }

        byte[] BuildModListPacket()
        {
            RefreshLocalMods();
            var list = localModsCache;
            using (var ms = new MemoryStream()) using (var w = new BinaryWriter(ms))
            {
                w.Write(ModList);
                int count = Math.Min(list.Length, MaxModManifestEntries);
                w.Write(count);
                for (int i = 0; i < count; i++)
                {
                    var m = list[i];
                    w.Write(ClampModString(m.Id, MaxModIdLength));
                    w.Write(ClampModString(m.Name, MaxModNameLength));
                    w.Write(SanitizeWorkshopId(m.WorkshopId));
                    w.Write(ClampModString(m.Author, MaxModAuthorLength));
                    w.Write(ClampModString(m.Version, MaxModVersionLength));
                }
                return ms.ToArray();
            }
        }

        internal void SendModListTo(int peerId)
        {
            if (link == null)
                return;
            try
            {
                byte[] pkt = BuildModListPacket();
                if (Host)
                {
                    if (peerId > 0)
                        link.SendTo(peerId, pkt, false);
                }
                else if (link.Ready)
                {
                    link.Send(pkt, false);
                }
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink SendModListTo failed: " + e.Message);
            }
        }

        internal void BroadcastModList()
        {
            if (!Host || link == null || !link.Ready)
                return;
            try
            {
                link.Send(BuildModListPacket(), false);
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink BroadcastModList failed: " + e.Message);
            }
        }

        internal void ReadModList(BinaryReader r)
        {
            ReadModList(0, r);
        }

        internal void ReadModList(int peerId, BinaryReader r)
        {
            try
            {
                int count = r.ReadInt32();
                if (count < 0 || count > MaxModManifestEntries)
                    throw new InvalidDataException("Invalid mod manifest count");
                var entries = new ModEntry[count];
                for (int i = 0; i < count; i++)
                {
                    string id = ClampModString(r.ReadString(), MaxModIdLength);
                    string name = ClampModString(r.ReadString(), MaxModNameLength);
                    string wsId = SanitizeWorkshopId(r.ReadString());
                    string author = ClampModString(r.ReadString(), MaxModAuthorLength);
                    string version = ClampModString(r.ReadString(), MaxModVersionLength);
                    if (name.Length == 0)
                        name = id.Length > 0 ? id : "Unknown Mod";
                    entries[i] = new ModEntry
                    {
                        Id = id,
                        Name = name,
                        WorkshopId = wsId,
                        Author = author,
                        Version = version,
                        Status = ModMatchStatus.Matched
                    };
                }

                RefreshLocalMods();
                if (Guest)
                {
                    hostModsCache = entries;
                    RebuildModSummary();
                    if (modSummaryCache.MissingFromGuest.Length > 0)
                    {
                        int n = modSummaryCache.MissingFromGuest.Length;
                        string names = string.Join(", ",
                                                   modSummaryCache.MissingFromGuest.Take(3).Select(m => m.Name));
                        Logger.LogWarning("PlayLink missing " + n + " host mod(s): " + names);
                        Notify("Missing " + n + " host mod(s) - check F4 Mods");
                    }
                    // Send guest's active mod manifest back once so Host can inspect mismatches.
                    SendModListTo(0);
                }
                else if (Host && peerId > 0)
                {
                    peerMods[peerId] = entries;
                    var peerSummary = ComputeModSummary(localModsCache, entries);
                    if (peerSummary.MissingFromGuest.Length > 0)
                    {
                        string who = link != null ? link.GetPeerName(peerId) : ("Player " + peerId);
                        Logger.LogWarning("PlayLink peer " + who + " missing " +
                                          peerSummary.MissingFromGuest.Length + " mod(s): " +
                                          string.Join(", ",
                                                      peerSummary.MissingFromGuest.Take(4)
                                                          .Select(m => m.Name)));
                    }
                }
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink bad ModList packet: " + e.Message);
            }
        }

        public ModSyncSummary GetPeerModSummary(int peerId)
        {
            EnsureLocalModsFresh();
            if (!Host || !peerMods.TryGetValue(peerId, out var remote))
                return null;
            return ComputeModSummary(localModsCache, remote);
        }

        internal void ClearPeerMods(int peerId)
        {
            peerMods.Remove(peerId);
        }

        internal void ResetWorkshopMods()
        {
            hostModsCache = Array.Empty<ModEntry>();
            peerMods.Clear();
            warnedMissingAssets.Clear();
            localModsDirty = true;
            RebuildModSummary();
        }

        internal void ClearMissingAssetWarnings()
        {
            warnedMissingAssets.Clear();
        }

        internal bool WarnMissingAsset(string key)
        {
            if (string.IsNullOrEmpty(key))
                return false;
            if (!warnedMissingAssets.Add(key))
                return false;
            string shortKey = key.Length > 48 ? key.Substring(0, 48) : key;
            Logger.LogWarning("PlayLink skipped missing/modded item: " + shortKey);
            Notify("Missing mod item: " + shortKey);
            return true;
        }

        internal static bool IsModdedAsset(SpawnableAsset asset)
        {
            if (!asset)
                return false;
            if (asset.InstantiateOverride != null)
                return true;
            try
            {
                if (spawnableModMetadataField != null && spawnableModMetadataField.GetValue(asset) != null)
                    return true;
                var cat = CatalogBehaviour.Main;
                if (cat && catalogSpawnableByModField != null)
                {
                    var dict = catalogSpawnableByModField.GetValue(cat)
                                   as Dictionary<SpawnableAsset, IModInfo>;
                    if (dict != null && dict.ContainsKey(asset))
                        return true;
                }
            }
            catch
            {
            }
            return false;
        }

        internal static string GetAssetModName(SpawnableAsset asset)
        {
            if (!asset)
                return "";
            try
            {
                if (spawnableModMetadataField != null &&
                    spawnableModMetadataField.GetValue(asset) is IModInfo directInfo &&
                    !string.IsNullOrEmpty(directInfo.Name))
                    return directInfo.Name;
                var cat = CatalogBehaviour.Main;
                if (cat && catalogSpawnableByModField != null)
                {
                    var dict = catalogSpawnableByModField.GetValue(cat)
                                   as Dictionary<SpawnableAsset, IModInfo>;
                    if (dict != null && dict.TryGetValue(asset, out var modInfo) && modInfo != null &&
                        !string.IsNullOrEmpty(modInfo.Name))
                        return modInfo.Name;
                }
            }
            catch
            {
            }
            return "";
        }

        // Supports BOTH vanilla and Workshop modded items, including InstantiateOverride != null.
        // Set allowHiddenOrLocked=true when resolving host-spawned world items (e.g. keypad easter eggs).
        internal static SpawnableAsset LookupSpawnable(string key, bool allowHiddenOrLocked = false)
        {
            if (string.IsNullOrEmpty(key) || key.Length > 160)
                return null;
            var cat = CatalogBehaviour.Main;
            if (!cat)
                return null;
            SpawnableAsset asset = null;
            try
            {
                asset = cat.GetSpawnable(key);
                if (!asset)
                    asset = ModdingApi.FindSpawnable(key);
                if (!asset && allowHiddenOrLocked && cat.Catalog != null && cat.Catalog.Items != null)
                {
                    var all = cat.Catalog.Items;
                    for (int i = 0; i < all.Length; i++)
                        if (all[i] && string.Equals(all[i].name, key, StringComparison.Ordinal))
                        {
                            asset = all[i];
                            break;
                        }
                }
            }
            catch
            {
                return null;
            }
            if (!asset)
                return null;
            if (!allowHiddenOrLocked && (!asset.VisibleInCatalog || asset.IsLocked))
                return null;
            if (!asset.Prefab && asset.InstantiateOverride == null)
                return null;
            return asset;
        }

        static Action<GameObject> GetSpawnHook(FieldInfo field, SpawnableAsset asset)
        {
            if (field == null || !asset)
                return null;
            var cat = CatalogBehaviour.Main;
            if (!cat)
                return null;
            try
            {
                var dict = field.GetValue(cat) as Dictionary<SpawnableAsset, Action<GameObject>>;
                if (dict != null && dict.TryGetValue(asset, out var hook))
                    return hook;
            }
            catch
            {
            }
            return null;
        }

        // Safely executes PPG's real InstantiateOverride + post-spawn pipeline for vanilla & modded items.
        internal static GameObject CreateSpawnable(SpawnableAsset asset, Vector2 p, bool flip)
        {
            if (!asset)
                return null;

            bool flipped = flip;
            GameObject root = null;
            bool modded = IsModdedAsset(asset);
            bool notifyModEvents = modded || (Main && Main.hasAnyActiveModsCache);

            if (asset.InstantiateOverride != null)
            {
                try
                {
                    root = asset.InstantiateOverride((Vector3)p, ref flipped);
                }
                catch (Exception e)
                {
                    string modName = GetAssetModName(asset);
                    Debug.LogWarning("PlayLink InstantiateOverride error for '" + asset.name + "'" +
                                     (modName.Length > 0 ? " (" + modName + ")" : "") + ": " + e.Message);
                    root = null;
                }
            }

            if (!root)
            {
                if (!asset.Prefab)
                    return null;
                try
                {
                    root = UnityEngine.Object.Instantiate(asset.Prefab, (Vector3)p, Quaternion.identity);
                }
                catch (Exception e)
                {
                    Debug.LogWarning("PlayLink Instantiate error for '" + asset.name + "': " + e.Message);
                    return null;
                }
            }

            if (!root)
                return null;

            if (flipped)
            {
                var scale = root.transform.localScale;
                scale.x *= -1f;
                root.transform.localScale = scale;
            }

            root.name = asset.name;
            if (!root.GetComponent<DeregisterBehaviour>())
                root.AddComponent<DeregisterBehaviour>();
            if (!root.GetComponent<TexturePackApplier>())
                root.AddComponent<TexturePackApplier>();
            if (!root.GetComponent<AudioSourceTimeScaleBehaviour>())
                root.AddComponent<AudioSourceTimeScaleBehaviour>();
            var serialInfo = root.GetComponent<SerialiseInstructions>();
            if (!serialInfo)
                serialInfo = root.AddComponent<SerialiseInstructions>();
            serialInfo.OriginalSpawnableAsset = asset;

            if (!CatalogBehaviour.SpawnedGameObjects.Contains(root))
                CatalogBehaviour.SpawnedGameObjects.Add(root);

            if (notifyModEvents)
            {
                var beforeHook = GetSpawnHook(catalogBeforeSpawnField, asset);
                if (beforeHook != null)
                {
                    try
                    {
                        beforeHook(root);
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning("PlayLink BeforeSpawn error for '" + asset.name + "': " +
                                         e.Message);
                    }
                }
                var afterHook = GetSpawnHook(catalogAfterSpawnField, asset);
                if (afterHook != null)
                {
                    try
                    {
                        afterHook(root);
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning("PlayLink AfterSpawn error for '" + asset.name + "': " +
                                         e.Message);
                    }
                }
                try
                {
                    ModdingApi.Events.OnItemSpawned.Invoke(new UserSpawnEventArgs(root, asset));
                }
                catch (Exception e)
                {
                    Debug.LogWarning("PlayLink OnItemSpawned error for '" + asset.name + "': " + e.Message);
                }
            }

            return root;
        }
    }
}

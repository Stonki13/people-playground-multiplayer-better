using System;
using System.IO;
using System.IO.Compression;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using UnityEngine;
using HarmonyLib;
using BepInEx;

[assembly:System.Reflection.AssemblyVersion("3.2.4.0")]
namespace PlayLink
{
    [BepInPlugin("playlink.coop", "PlayLink", "3.2.4")]
    public sealed partial class Session : BaseUnityPlugin
    {
        internal static Session Main;
        internal const int MaxWorldItems = 1024;
        const byte PasteChunk = 48, StateU = 49, StateAck = 50;
        const int SnapRingSize = 128, MaxUnreliableStateBytes = 12000;
        internal Link link;
        struct BodySnap
        {
            public bool exists;
            public bool hasLimb;
            public float x, y;
            public ushort rotQ;
            public byte mask;
            public float sx, sy, charge, burn, intensity, temp, health;
            public byte bleedByte, flowByte, intBleedByte, physFlags, limbFlags;
        }
        class Item
        {
            public GameObject root;
            public Rigidbody2D[] bodies;
            public PhysicalBehaviour[] parts;
            public LimbBehaviour[] limbs;
            public PersonBehaviour person;
            public SpawnableAsset asset;
            public string spawnKey;
            public GameObject prefab;
            public bool isDebris;
            public bool[] removed;
            public bool repair;
            public FirearmBehaviour[] guns;
            public ProjectileLauncherBehaviour[] launchers;
            public JavelinBehaviour[] javelins;
            public LaserBehaviour[] lasers;
            public int[] damage;
            public bool first = true;
            public View[] views;
            // Host: what the last snapshot said, and the snapshot in which each state last changed.
            public BodySnap[] lastBodies;
            public uint[] stateSeq;
            public ItemSnap last;
            public uint personSeq;
            // Guest: what is drawn now, how fast it moves, and the correction still being blended in.
            public Vector3[] drawn, speed, error;
            public float[] radius;
            public bool still;
        }
        readonly Dictionary<int, Item> items = new Dictionary<int, Item>();
        readonly Dictionary<GameObject, int> ids = new Dictionary<GameObject, int>();
        int serial, held = -1, part, consecutiveStateErrors;
        Vector2 cursor, offset;
        float next, lastDrag;
        readonly Queue<byte[]> commands = new Queue<byte[]>();
        readonly Dictionary<PhysicalBehaviour, float> continuousTargets =
            new Dictionary<PhysicalBehaviour, float>();
        bool fixedStepped;
        sealed class PeerState
        {
            public readonly int id;
            public bool mapReady;
            public int mapSessionId;
            public bool paused;
            public bool slowMo;
            public int drivingItemId = -1;
            public int drivingPart = -1;
            public readonly HashSet<DrivableBehaviour> driving = new HashSet<DrivableBehaviour>();
            public byte driveHeld;
            public readonly Dictionary<DrivableBehaviour, byte> pendingDriveDown =
                new Dictionary<DrivableBehaviour, byte>();
            public readonly Dictionary<DrivableBehaviour, byte> pendingDriveUp =
                new Dictionary<DrivableBehaviour, byte>();
            public readonly HashSet<Rigidbody2D> dragGroup = new HashSet<Rigidbody2D>();
            public uint groupGesture;
            public ObjectState[] copied;
            public readonly Dictionary<uint, PasteTransfer> pasteTransfers =
                new Dictionary<uint, PasteTransfer>();
            public readonly Queue<byte[]> commands = new Queue<byte[]>();
            public bool warnedBusy;
            public uint ackSeq;
            public float lastAckAt;
            public float lastFallbackAt;
            public uint lastKeyframeSeq;
            public uint firstSeq;
            public float lastKeyframeAt;
            public PeerState(int id)
            {
                this.id = id;
            }
        }
        readonly Dictionary<int, PeerState> peers = new Dictionary<int, PeerState>();
        readonly HashSet<int> skippedItemIds = new HashSet<int>();
        int activePeerId, sendOverridePeer = -1;
        PeerState GetPeer(int peerId)
        {
            if (!peers.TryGetValue(peerId, out var state))
                peers[peerId] = state = new PeerState(peerId);
            return state;
        }
        void RefreshPeerMapReady()
        {
            bool any = false;
            foreach (var p in peers.Values)
            {
                if (p.mapReady)
                {
                    any = true;
                    break;
                }
            }
            peerMapReady = any;
        }
        // Preserve guest command ordering while draining immediately without artificial throttling.
        void Incoming(int fromPeerId, byte[] frame)
        {
            int prevPeer = activePeerId;
            activePeerId = fromPeerId;
            try
            {
                byte op = frame[0];
                if (op == KeepAlive)
                    return;
                if (Host && op == StateAck)
                {
                    if (frame.Length >= 5 && peers.TryGetValue(fromPeerId, out var ackPeer))
                    {
                        uint ack = BitConverter.ToUInt32(frame, 1);
                        // Acks from before this map was loaded name snapshots the guest no longer has.
                        if (ack != 0 && !Link.Newer(ack, snapshotSeq) && !Link.Newer(ackPeer.firstSeq, ack) &&
                            (ackPeer.ackSeq == 0 || Link.Newer(ack, ackPeer.ackSeq)))
                        {
                            ackPeer.ackSeq = ack;
                            ackPeer.lastAckAt = Time.unscaledTime;
                        }
                    }
                    return;
                }
                if (op == MapSync || op == MapReady || op == Notice || op == PermsSync || op == ModList ||
                    op == PointerOp || op == ChatOp)
                {
                    Read(frame);
                    return;
                }
                if (!started || !InMap)
                    return;
                if (Host && (op == Spawn || op == Activate || op == Connect || op == Paste ||
                             op == PasteChunk || op == Cut || op == Edit || op == Remove || op == Drive ||
                             op == DialogSync))
                {
                    var peer = GetPeer(fromPeerId);
                    if (peer.commands.Count < 128)
                        peer.commands.Enqueue(frame);
                    else if (!peer.warnedBusy)
                    {
                        TellPeer(fromPeerId, "Host action queue full. Slow down.");
                        peer.warnedBusy = true;
                    }
                    return;
                }
                Read(frame);
            }
            finally
            {
                activePeerId = prevPeer;
            }
        }
        void ProcessActions()
        {
            if (peers.Count == 0)
                return;
            int prevPeer = activePeerId;
            try
            {
                int processed = 0;
                bool anyQueued;
                do
                {
                    anyQueued = false;
                    foreach (var pair in peers)
                    {
                        var peer = pair.Value;
                        if (peer.commands.Count == 0)
                        {
                            peer.warnedBusy = false;
                            continue;
                        }
                        anyQueued = true;
                        var cmd = peer.commands.Dequeue();
                        activePeerId = peer.id;
                        try
                        {
                            Read(cmd);
                        }
                        catch (Exception e)
                        {
                            Logger.LogWarning("PlayLink skipped bad host action peer=" + peer.id + " op=" +
                                              (cmd != null && cmd.Length > 0 ? cmd[0].ToString() : "?") +
                                              ": " + e.Message);
                        }
                        if (peer.commands.Count == 0)
                            peer.warnedBusy = false;
                        if (++processed >= 16)
                            return;
                    }
                } while (anyQueued && processed < 16);
            }
            finally
            {
                activePeerId = prevPeer;
            }
        }
        bool started, show = false, remotePaused, blocked, clearingAll;
        bool peerMapReady, lobbyLinked;
        int mapSessionId, loadingMapSession, loadingReadyFrames;
        string activeMapId = "", activeMapName = "", loadingMapId, loadingMapName;
        string status = "Ready in Main Menu", toast;
        float switchStartTime, keepAliveDue, toastUntil;
        Global activeGlobal, switchingFromGlobal, loadingPrevGlobal, blockedGlobal;
        string[] addresses;
        int address;
        Rect panel = new Rect(-1, 58, MenuWidth, 284);
        const byte Spawn = 1, Remove = 2, State = 3, Move = 4, Activate = 6, Repair = 17;
        const byte MapSync = 35, MapReady = 36, KeepAlive = 37;
        bool Host => link != null && link.Host;
        bool Guest => link != null && !link.Host;
        bool InMap => Global.main && MapLoaderBehaviour.CurrentMap && CatalogBehaviour.Main;
        internal int Count => items.Count;
        internal GameObject Root(int id) => items[id].root;

        static void Notify(string text)
        {
            if (string.IsNullOrEmpty(text))
                return;
            if (Global.main)
            {
                NotificationControllerBehaviour.Show(text);
                return;
            }
            if (Main)
            {
                Main.toast = text;
                Main.toastUntil = Time.realtimeSinceStartup + 3.5f;
                if (Main.link == null)
                    Main.status = text;
            }
        }
        void Awake()
        {
            Main = this;
            Steamworks.SteamFriends.OnGameLobbyJoinRequested += Invited;
            Steamworks.SteamMatchmaking.OnLobbyInvite += Offered;
            try
            {
                if (SteamworksInitialiser.IsInitialised && Steamworks.SteamClient.IsLoggedOn)
                    Steamworks.SteamNetworkingUtils.InitRelayNetworkAccess();
            }
            catch
            {
            }
            Application.runInBackground = true;
            var patch = new Harmony("playlink.coop");
            PatchMainMenu(patch);
            PatchWorkshopMods(patch);
            PatchWorld(patch);
            PatchAudio(patch);
            PatchWallBlood(patch);
            PatchPowers(patch);
            PatchLiquidsDisplays(patch);
            patch.Patch(AccessTools.Method(typeof(CatalogBehaviour), "Spawn",
                                           new[] { typeof(SpawnableAsset), typeof(bool) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(Intercept)));
            patch.Patch(AccessTools.Method(typeof(CatalogBehaviour), "Spawn",
                                           new[] { typeof(Contraption), typeof(bool) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(InterceptPaste)));
            var passive = new HarmonyMethod(typeof(Session), nameof(HostDecides));
            patch.Patch(AccessTools.Method(typeof(FirearmBehaviour), "Shoot"),
                        prefix: passive,
                        postfix: new HarmonyMethod(typeof(Session), nameof(Fired)));
            var shootContinuous = AccessTools.Method(typeof(FirearmBehaviour), "ShootContinuous");
            if (shootContinuous != null)
                patch.Patch(shootContinuous, prefix: passive);
            patch.Patch(AccessTools.Method(typeof(ProjectileLauncherBehaviour), "Launch"), prefix: passive);
            patch.Patch(AccessTools.Method(typeof(LimbBehaviour), "BreakBone"), prefix: passive);
            patch.Patch(AccessTools.Method(typeof(LimbBehaviour), "Slice"), prefix: passive);
            patch.Patch(AccessTools.Method(typeof(LimbBehaviour), "HealBone"), prefix: passive);
            patch.Patch(AccessTools.Method(typeof(SkinMaterialHandler), "InternalAddDamagePoint"),
                        prefix: passive);
            patch.Patch(AccessTools.Method(typeof(SkinMaterialHandler), "RegenerateWounds"), prefix: passive);
            patch.Patch(AccessTools.Method(typeof(PhysicalBehaviour), "IgniteInternal"), prefix: passive);
            try
            {
                addresses = NetworkInterface.GetAllNetworkInterfaces()
                                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                                .Select(a => a.Address)
                                .Where(a => Link.Private(a) && !IPAddress.IsLoopback(a))
                                .Select(a => a.ToString())
                                .Distinct()
                                .ToArray();
            }
            catch
            {
                addresses = new string[0];
            }
            if (addresses.Length == 0)
                addresses = new[] { "127.0.0.1" };
            status = "Ready in Main Menu";
        }
        bool applying;
        // Replicas still run the game's own scripts. Left alone they strain joints, heal wounds and spread
        // fire by themselves, which creates injuries and flames that only exist on the guest.
        static bool HostDecides() => !Main || !Main.Guest || !Main.started || Main.applying;
        static bool Intercept(SpawnableAsset __0, bool __1)
        {
            if (!Main || !Main.Guest)
                return true;
            if (Main.started && __0)
                Main.Request(__0.name, Global.main.MousePosition, __1);
            return false;
        }
        internal void Request(string key, Vector2 point, bool flip)
        {
            Send(Spawn, w =>
                        {
                            w.Write(key);
                            Point(w, point);
                            w.Write(flip);
                        });
        }
        // The network format changes between releases, so both players need the same game and the same mod.
        string BothVersions => Application.version + "+" + Info.Metadata.Version;
        internal void Begin(bool hosting, string text)
        {
            End("Offline");
            pending = null;
            link = new Link();
            try
            {
                link.Start(text, BothVersions, hosting);
            }
            catch (Exception e)
            {
                End(e.Message);
            }
        }
        static string CurrentMapLabel()
        {
            if (!MapLoaderBehaviour.CurrentMap)
                return null;
            string name = MapLoaderBehaviour.CurrentMap.name;
            if (string.IsNullOrWhiteSpace(name))
                name = MapLoaderBehaviour.CurrentMap.UniqueIdentity;
            if (string.IsNullOrWhiteSpace(name))
                return "Map";
            name = name.Trim();
            return name.Length > 22 ? name.Substring(0, 22) : name;
        }
        static Map FindMap(string mapId, string mapName)
        {
            if (string.IsNullOrEmpty(mapId))
                return null;
            if (MapRegistry.TryGetMap(mapId, out var target) && target)
                return target;
            foreach (var m in MapRegistry.GetAllMaps())
            {
                if (!m)
                    continue;
                if (m.UniqueIdentity == mapId || (!string.IsNullOrEmpty(mapName) && m.name == mapName))
                    return m;
            }
            return null;
        }
        void SendMapSync()
        {
            if (link == null || !link.Ready || !Host)
                return;
            Send(MapSync, w =>
            {
                w.Write(mapSessionId);
                w.Write(activeMapId ?? "");
                w.Write(activeMapName ?? "");
            });
        }
        void SendMapSyncTo(int peerId)
        {
            if (link == null || !Host || peerId <= 0)
                return;
            SendTo(peerId, MapSync, w =>
            {
                w.Write(mapSessionId);
                w.Write(activeMapId ?? "");
                w.Write(activeMapName ?? "");
            });
        }
        void SyncHostMap(bool force)
        {
            bool inMap = InMap;
            string curMap = inMap ? (MapLoaderBehaviour.CurrentMap.UniqueIdentity ?? "") : "";
            if (switchingFromGlobal)
            {
                if (inMap && Global.main == switchingFromGlobal &&
                    Time.realtimeSinceStartup - switchStartTime < 5f)
                    return;
                switchingFromGlobal = null;
            }
            if (!inMap)
            {
                if (force || !string.IsNullOrEmpty(activeMapId) || activeGlobal)
                {
                    ResetMapSession();
                    activeGlobal = null;
                    activeMapId = "";
                    activeMapName = "";
                    mapSessionId = 0;
                    show = true;
                    SendMapSync();
                }
                return;
            }
            bool mapChanged = curMap != activeMapId;
            bool sceneChanged = activeGlobal != Global.main;
            if (mapChanged && !sceneChanged && activeGlobal != null)
            {
                ResetMapSession();
                switchingFromGlobal = activeGlobal;
                switchStartTime = Time.realtimeSinceStartup;
                activeGlobal = null;
                activeMapId = "";
                activeMapName = "";
                return;
            }
            if (force || mapChanged || sceneChanged)
            {
                ResetMapSession();
                activeGlobal = Global.main;
                activeMapId = curMap;
                activeMapName = CurrentMapLabel() ?? curMap;
                mapSessionId++;
                SendMapSync();
            }
        }
        void LoadGuestMap(Map targetMap, int sessId, string mapId, string mapName)
        {
            loadingMapId = mapId;
            loadingMapName = string.IsNullOrEmpty(mapName) ? mapId : mapName;
            loadingMapSession = sessId;
            loadingPrevGlobal = Global.main;
            loadingReadyFrames = 0;
            MapLoaderBehaviour.CurrentMap = targetMap;
            MapLoaderBehaviour.SelectedMap = targetMap;
            try
            {
                if (Global.main)
                    Global.main.ClosePauseMenu();
            }
            catch
            {
            }
            loadingByHost = true;
            try
            {
                UnityEngine.SceneManagement.SceneManager.LoadScene(1);
            }
            finally
            {
                loadingByHost = false;
            }
        }
        internal void RejoinHostMap()
        {
            if (!Guest || link == null || !link.Ready || string.IsNullOrEmpty(activeMapId) ||
                mapSessionId <= 0)
                return;
            var target = FindMap(activeMapId, activeMapName);
            if (!target)
            {
                status = "Missing map: " + (string.IsNullOrEmpty(activeMapName) ? activeMapId : activeMapName);
                return;
            }
            ResetMapSession();
            LoadGuestMap(target, mapSessionId, activeMapId, activeMapName);
        }
        void HandleMapSync(int sessId, string mapId, string mapName)
        {
            ResetMapSession();
            activeGlobal = null;
            mapSessionId = sessId;
            activeMapId = mapId ?? "";
            activeMapName = string.IsNullOrEmpty(mapName) ? activeMapId : mapName;
            if (string.IsNullOrEmpty(activeMapId) || sessId <= 0)
            {
                loadingMapId = null;
                loadingMapName = null;
                loadingMapSession = 0;
                loadingPrevGlobal = null;
                loadingReadyFrames = 0;
                status = "Waiting for host to choose a map";
                Notify("Waiting for host to choose a map");
                return;
            }
            var target = FindMap(activeMapId, activeMapName);
            if (!target)
            {
                loadingMapId = null;
                loadingMapName = null;
                loadingMapSession = 0;
                loadingPrevGlobal = null;
                loadingReadyFrames = 0;
                status = "Missing map: " + activeMapName;
                show = true;
                Tell("Friend is missing map: " + activeMapName);
                return;
            }
            if (InMap && MapLoaderBehaviour.CurrentMap.UniqueIdentity == activeMapId &&
                !CatalogBehaviour.SpawnedGameObjects.Any(x => x))
            {
                loadingMapId = null;
                loadingMapName = null;
                loadingMapSession = 0;
                loadingPrevGlobal = null;
                loadingReadyFrames = 0;
                activeGlobal = Global.main;
                started = true;
                EnterWorld();
                show = false;
                Send(MapReady, w =>
                {
                    w.Write(sessId);
                    w.Write(activeMapId);
                });
                return;
            }
            LoadGuestMap(target, sessId, activeMapId, activeMapName);
        }
        void HandleMapReady(int peerId, int sessId, string mapId)
        {
            var peer = GetPeer(peerId);
            if (sessId == 0)
            {
                peer.mapReady = false;
                peer.mapSessionId = 0;
                OnPeerLeftDrag(peerId);
                ReleasePeerDrive(peerId);
                RefreshPeerMapReady();
                return;
            }
            if (sessId == mapSessionId && mapId == activeMapId && InMap &&
                Global.main != switchingFromGlobal)
            {
                if (!started)
                {
                    started = true;
                    EnterWorld();
                    show = false;
                }
                // Scan before marking peer mapReady so newly spawned items only go to already-ready peers.
                Scan();
                peer.mapReady = true;
                peer.mapSessionId = sessId;
                RefreshPeerMapReady();
                SendFullWorldTo(peerId);
            }
        }
        readonly Dictionary<string, GameObject> debrisPrefabByKey =
            new Dictionary<string, GameObject>(StringComparer.Ordinal);
        readonly Dictionary<GameObject, string> debrisKeyByPrefab = new Dictionary<GameObject, string>();
        int debrisRegistryCatalogCount = -1;
        readonly Dictionary<PhysicalBehaviour, int> partToItemId = new Dictionary<PhysicalBehaviour, int>();

        void EnsureDebrisRegistry()
        {
            var catalog = CatalogBehaviour.Main ? CatalogBehaviour.Main.Catalog : null;
            int count = catalog != null && catalog.Items != null ? catalog.Items.Length : 0;
            if (debrisRegistryCatalogCount == count && debrisPrefabByKey.Count > 0)
                return;
            debrisRegistryCatalogCount = count;
            debrisPrefabByKey.Clear();
            debrisKeyByPrefab.Clear();
            if (catalog != null && catalog.Items != null)
            {
                var sorted = catalog.Items.Where(a => a && a.Prefab && !string.IsNullOrEmpty(a.name))
                                 .OrderBy(a => a.name, StringComparer.Ordinal)
                                 .ToArray();
                var queue = new Queue<KeyValuePair<GameObject, string>>();
                for (int i = 0; i < sorted.Length; i++)
                    queue.Enqueue(new KeyValuePair<GameObject, string>(sorted[i].Prefab, sorted[i].name));
                while (queue.Count > 0)
                {
                    var cur = queue.Dequeue();
                    var prefab = cur.Key;
                    var prefix = cur.Value;
                    var dests = prefab.GetComponentsInChildren<DestroyableBehaviour>(true);
                    for (int i = 0; i < dests.Length; i++)
                    {
                        var dp = dests[i] ? dests[i].DebrisPrefab : null;
                        if (!dp || debrisKeyByPrefab.ContainsKey(dp))
                            continue;
                        string key = "debris:" + prefix + "#" + i;
                        debrisKeyByPrefab[dp] = key;
                        debrisPrefabByKey[key] = dp;
                        queue.Enqueue(new KeyValuePair<GameObject, string>(dp, prefix + "#" + i));
                    }
                }
            }
            var sentryDebris = Resources.Load<GameObject>("Prefabs/SentryTurretDebris");
            if (sentryDebris && !debrisKeyByPrefab.ContainsKey(sentryDebris))
            {
                debrisKeyByPrefab[sentryDebris] = "debris:res/Prefabs/SentryTurretDebris";
                debrisPrefabByKey["debris:res/Prefabs/SentryTurretDebris"] = sentryDebris;
            }
        }

        bool TryGetDebrisKey(GameObject prefab, out string key)
        {
            key = null;
            if (!prefab)
                return false;
            EnsureDebrisRegistry();
            return debrisKeyByPrefab.TryGetValue(prefab, out key);
        }

        GameObject LookupDebrisPrefab(string key)
        {
            if (string.IsNullOrEmpty(key))
                return null;
            EnsureDebrisRegistry();
            return debrisPrefabByKey.TryGetValue(key, out var go) ? go : null;
        }

        void TrackAndSpawnDebris(GameObject debrisGo, string spawnKey, GameObject prefab)
        {
            if (!Host || !started || !debrisGo || string.IsNullOrEmpty(spawnKey) ||
                ids.ContainsKey(debrisGo) || items.Count >= MaxWorldItems)
                return;
            debrisGo.GetOrAddComponent<DebrisComponent>();
            var x = Track(++serial, debrisGo, null, spawnKey, prefab, true);
            int id = serial;
            Send(Spawn, w => WriteSpawnItem(w, id, x));
        }

        GameObject InstantiateDebrisReplica(GameObject prefab, Vector2 pos, float angle, Vector2 scale)
        {
            bool prev = applying;
            applying = true;
            try
            {
                var go = Instantiate(prefab, (Vector3)pos, Quaternion.Euler(0, 0, angle));
                go.GetOrAddComponent<DebrisComponent>();
                go.transform.localScale = new Vector3(scale.x, scale.y, go.transform.localScale.z);
                return go;
            }
            finally
            {
                applying = prev;
            }
        }

        void UnregisterItemParts(Item x, int id)
        {
            if (x == null || x.parts == null)
                return;
            for (int i = 0; i < x.parts.Length; i++)
            {
                var p = x.parts[i];
                if (p != null && partToItemId.TryGetValue(p, out int mapped) && mapped == id)
                    partToItemId.Remove(p);
            }
        }

        static bool AllBodiesGone(Item x)
        {
            if (x == null || x.bodies == null || x.bodies.Length == 0)
                return true;
            for (int i = 0; i < x.bodies.Length; i++)
                if (x.bodies[i])
                    return false;
            return true;
        }

        void WriteSpawnItem(BinaryWriter w, int id, Item x)
        {
            w.Write(id);
            w.Write(!string.IsNullOrEmpty(x.spawnKey) ? x.spawnKey : (x.asset ? x.asset.name : ""));
            Point(w, x.root.transform.position);
            w.Write(Finite(x.root.transform.localScale.x));
            w.Write(Finite(x.root.transform.localScale.y));
            w.Write(Finite(x.root.transform.eulerAngles.z, 360f));
            w.Write(x.bodies.Length);
        }
        void SendAllViewsTo(int peerId)
        {
            using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
            {
                w.Write(Appearance);
                foreach (var pair in items)
                {
                    var x = pair.Value;
                    if (!x.root || x.views == null)
                        continue;
                    var views = x.views;
                    for (int i = 0; i < views.Length; i++)
                    {
                        var v = views[i];
                        var s = v.renderer;
                        if (!s)
                        {
                            if (v.ready && (v.flags & 1) == 0)
                            {
                                if (stream.Length > 48000)
                                {
                                    link.SendTo(peerId, stream.ToArray(), false);
                                    stream.SetLength(0);
                                    w.Write(Appearance);
                                }
                                w.Write(pair.Key);
                                w.Write((byte)i);
                                w.Write((byte)0);
                                w.Write(v.layer);
                                w.Write((short)v.order);
                                w.Write(1f);
                                w.Write(1f);
                                w.Write(1f);
                                w.Write(1f);
                            }
                            continue;
                        }
                        if (stream.Length > 48000)
                        {
                            link.SendTo(peerId, stream.ToArray(), false);
                            stream.SetLength(0);
                            w.Write(Appearance);
                        }
                        var curSprite = s.sprite;
                        bool hasCustomSprite = curSprite && curSprite != v.prefabSprite;
                        byte flags = (byte)((s.enabled && s.gameObject.activeInHierarchy ? 1 : 0) |
                                            (s.flipX ? 2 : 0) | (s.flipY ? 4 : 0) |
                                            (hasCustomSprite ? 8 : 0));
                        w.Write(pair.Key);
                        w.Write((byte)i);
                        w.Write(flags);
                        w.Write(s.sortingLayerID);
                        w.Write((short)s.sortingOrder);
                        w.Write(s.color.r);
                        w.Write(s.color.g);
                        w.Write(s.color.b);
                        w.Write(s.color.a);
                        if (hasCustomSprite)
                            w.Write(curSprite.name ?? "");
                    }
                }
                if (stream.Length > 1)
                    link.SendTo(peerId, stream.ToArray(), false);
            }
        }
        void SendAllWoundsTo(int peerId)
        {
            foreach (var pair in items)
            {
                var x = pair.Value;
                if (!x.root || x.limbs == null)
                    continue;
                for (int i = 0; i < x.limbs.Length; i++)
                {
                    var limb = x.limbs[i];
                    if (!limb || !limb.SkinMaterialHandler)
                        continue;
                    var skin = limb.SkinMaterialHandler;
                    int count = Math.Min(255, Math.Min(skin.currentDamagePointCount, skin.damagePoints.Length));
                    byte acid = (byte)Mathf.Clamp(Mathf.RoundToInt(skin.AcidProgress * 255f), 0, 255);
                    byte rot = (byte)Mathf.Clamp(Mathf.RoundToInt(skin.RottenProgress * 255f), 0, 255);
                    if (count == 0 && acid == 0 && rot == 0)
                        continue;
                    SendTo(peerId, Damage, w =>
                    {
                        w.Write(pair.Key);
                        w.Write(i);
                        w.Write((byte)count);
                        for (int j = 0; j < count; j++)
                        {
                            var v = skin.damagePoints[j];
                            w.Write(Finite(v.x));
                            w.Write(Finite(v.y));
                            w.Write(Finite(v.z));
                            w.Write(Finite(v.w));
                        }
                        w.Write(acid);
                        w.Write(rot);
                    });
                }
            }
        }
        void SendFullWorldTo(int peerId)
        {
            if (!Host || !InMap || peerId <= 0 || link == null)
                return;
            int prevOverride = sendOverridePeer;
            sendOverridePeer = peerId;
            try
            {
                foreach (var pair in items.OrderBy(p => p.Key))
                {
                    var x = pair.Value;
                    if (!x.root || (string.IsNullOrEmpty(x.spawnKey) && !x.asset))
                        continue;
                    int id = pair.Key;
                    SendTo(peerId, Spawn, w => WriteSpawnItem(w, id, x));
                }
                var kfSnap = CaptureWorldSnap(false);
                byte[] kfFrame = BuildStateFrame(State, kfSnap, null, true, out _);
                link.SendTo(peerId, kfFrame, false);
                var joinedPeer = GetPeer(peerId);
                joinedPeer.ackSeq = 0;
                joinedPeer.lastAckAt = Time.unscaledTime;
                joinedPeer.lastFallbackAt = 0f;
                joinedPeer.lastKeyframeSeq = kfSnap.seq;
                joinedPeer.firstSeq = kfSnap.seq;
                joinedPeer.lastKeyframeAt = Time.unscaledTime;
                SendAllViewsTo(peerId);
                SendAllWoundsTo(peerId);
                SendAllLiquidsDisplaysTo(peerId);
                // Snapshot/clear FX caches so active FX emit cleanly to only this late-joining peer.
                var savedFxStates = new Dictionary<Component, FxToggleState>(fxStates);
                var savedItemFx = new Dictionary<int, ItemFxCache>(itemFxCaches);
                float savedFxDue = fxStateDue, savedItemDue = itemFxDue;
                try
                {
                    fxStates.Clear();
                    itemFxCaches.Clear();
                    fxStateDue = 0f;
                    itemFxDue = 0f;
                    WatchFxStates();
                    WatchItemParticles();
                    SendAllGoreStringsTo();
                }
                catch (Exception e)
                {
                    Logger.LogWarning("PlayLink SendFullWorldTo FX peer=" + peerId + ": " + e.Message);
                }
                finally
                {
                    fxStates.Clear();
                    foreach (var kv in savedFxStates)
                        fxStates[kv.Key] = kv.Value;
                    itemFxCaches.Clear();
                    foreach (var kv in savedItemFx)
                        itemFxCaches[kv.Key] = kv.Value;
                    fxStateDue = savedFxDue;
                    itemFxDue = savedItemDue;
                }
            }
            finally
            {
                sendOverridePeer = prevOverride;
            }
        }
        void HandlePeerJoined(int peerId)
        {
            if (!Host || peerId <= 0)
                return;
            peers[peerId] = new PeerState(peerId);
            SyncPermsTo(peerId);
            SendModListTo(peerId);
            SendMapSyncTo(peerId);
            Notify(link.GetPeerName(peerId) + " joined");
        }
        void HandlePeerLeft(int peerId)
        {
            if (!Host || peerId <= 0)
                return;
            string name = link != null ? link.GetPeerName(peerId) : ("Player " + peerId);
            OnPeerLeftDrag(peerId);
            ReleasePeerDrive(peerId);
            ClearPeerMods(peerId);
            ClearPeerPerms(peerId);
            if (peers.TryGetValue(peerId, out var leaving))
                leaving.pasteTransfers.Clear();
            peers.Remove(peerId);
            RefreshPeerMapReady();
            Notify(name + " left");
        }
        sealed class ItemSnap
        {
            public Vector2 rootPos, rootScale;
            public float rootRot;
            public bool hasPerson;
            public byte pFlags, conscious;
            public int overridePose;
            public float walkDir;
            public BodySnap[] bodies;
            public uint[] stateSeq;
            public uint personSeq;
        }
        sealed class WorldSnap
        {
            public uint seq;
            public int liveCount;
            public int totalBodies;
            public readonly Dictionary<int, ItemSnap> items = new Dictionary<int, ItemSnap>();
        }
        uint snapshotSeq, latestGuestSeq, latestGuestWireSeq;
        readonly WorldSnap[] snapRing = new WorldSnap[SnapRingSize];
        readonly uint[] guestRingSeqs = new uint[SnapRingSize];
        readonly Dictionary<int, Vector3[]>[] guestRingPoses =
            new Dictionary<int, Vector3[]>[SnapRingSize];
        readonly Dictionary<ulong, byte[]> tickFrameCache = new Dictionary<ulong, byte[]>();
        readonly Dictionary<ulong, int> tickChangedCache = new Dictionary<ulong, int>();
        readonly List<PeerState> readyPeerBuf = new List<PeerState>(12);
        readonly List<ulong> readyPeerKeys = new List<ulong>(12);
        readonly List<int> snapStaleKeys = new List<int>(64);
        readonly HashSet<int> draggedItemIds = new HashSet<int>();
        float nextExactSnapAt;
        bool lastSnapshotWasReliable;
        int lastSnapshotBytes;
        int lastDeltaChangedItems;
        int lastBroadcastMissileSig;
        uint lastWireChangeSeq;
        int lastPhysWorldCount = -1;
        float nextPhysWorldScan;
        const int MaxStateDecompressedBytes = 2 * 1024 * 1024;
        readonly MemoryStream stateRawBuf = new MemoryStream(4096);
        readonly MemoryStream stateCompBuf = new MemoryStream(4096);
        readonly MemoryStream stateDecompBuf = new MemoryStream(4096);
        readonly byte[] stateDecompIOBuf = new byte[8192];
        readonly List<int> dirtyBodyIdxBuf = new List<int>(64);
        int lastTotalBodies;
        readonly Dictionary<int, Vector3[]> lastAppliedPoses = new Dictionary<int, Vector3[]>();
        readonly List<KeyValuePair<int, Vector3[]>> pendingPoseUpdates =
            new List<KeyValuePair<int, Vector3[]>>(64);
        void ResetMapSession()
        {
            try
            {
                LeaveWorld();
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink ResetMapSession LeaveWorld: " + e.Message);
            }
            repairs = 0;
            try
            {
                ReleaseDragger();
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink ResetMapSession ReleaseDragger: " + e.Message);
            }
            try
            {
                ResetPointers();
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink ResetMapSession ResetPointers: " + e.Message);
            }
            dragGroup.Clear();
            gesture = activeGesture = groupGesture = 0;
            try
            {
                ClearExtras();
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink ResetMapSession ClearExtras: " + e.Message);
            }
            try
            {
                ClearWeapons();
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink ResetMapSession ClearWeapons: " + e.Message);
            }
            try
            {
                ClearAudio();
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink ResetMapSession ClearAudio: " + e.Message);
            }
            try
            {
                ResetWallBlood();
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink ResetMapSession ResetWallBlood: " + e.Message);
            }
            try
            {
                ResetDialogs();
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink ResetMapSession ResetDialogs: " + e.Message);
            }
            try
            {
                ResetPowers();
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink ResetMapSession ResetPowers: " + e.Message);
            }
            try
            {
                ResetLiquidsDisplays();
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink ResetMapSession ResetLiquidsDisplays: " + e.Message);
            }
            try
            {
                if (Guest && Global.main)
                    foreach (var x in items.Values)
                        if (x.root)
                            Erase(x.root);
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink ResetMapSession Erase: " + e.Message);
            }
            items.Clear();
            ids.Clear();
            partToItemId.Clear();
            skippedItemIds.Clear();
            commands.Clear();
            continuousTargets.Clear();
            ClearMissingAssetWarnings();
            foreach (var p in peers.Values)
            {
                p.mapReady = false;
                p.mapSessionId = 0;
                p.dragGroup.Clear();
                p.groupGesture = 0;
                p.copied = null;
                p.pasteTransfers.Clear();
                p.commands.Clear();
                p.warnedBusy = false;
                p.ackSeq = 0;
                p.lastAckAt = 0f;
                p.lastFallbackAt = 0f;
                p.lastKeyframeSeq = 0;
                p.firstSeq = 0;
                p.lastKeyframeAt = 0f;
            }
            snapshotSeq = 0;
            latestGuestSeq = 0;
            latestGuestWireSeq = 0;
            Array.Clear(snapRing, 0, snapRing.Length);
            Array.Clear(guestRingSeqs, 0, guestRingSeqs.Length);
            Array.Clear(guestRingPoses, 0, guestRingPoses.Length);
            tickFrameCache.Clear();
            tickChangedCache.Clear();
            readyPeerBuf.Clear();
            readyPeerKeys.Clear();
            snapStaleKeys.Clear();
            draggedItemIds.Clear();
            nextExactSnapAt = 0f;
            lastSnapshotWasReliable = false;
            ResetGuestDrive();
            ClearTimeline();
            started = false;
            peerMapReady = false;
            clearingAll = false;
            applying = false;
            consecutiveStateErrors = 0;
            held = -1;
            serial = 0;
            lastSnapshotBytes = 0;
            lastDeltaChangedItems = 0;
            lastBroadcastMissileSig = 0;
            lastWireChangeSeq = 0;
            lastPhysWorldCount = -1;
            nextPhysWorldScan = 0f;
            lastAppliedPoses.Clear();
            pendingPoseUpdates.Clear();
            fixedStepped = false;
            try
            {
                if (Global.main)
                {
                    SelectionController.Main?.ClearSelection();
                    if (SelectionBoxBehaviour.Main)
                        SelectionBoxBehaviour.Main.Hide();
                    var tools = FindObjectOfType<ToolControllerBehaviour>();
                    if (tools)
                    {
                        AccessTools.Field(typeof(ToolControllerBehaviour), "isSelecting")
                            ?.SetValue(tools, false);
                        AccessTools.Field(typeof(ToolControllerBehaviour), "isCurrentlyHolding")
                            ?.SetValue(tools, false);
                        if (tools.CurrentTool)
                            tools.CurrentTool.ActiveSingleSelected = null;
                    }
                }
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink ResetMapSession Tools: " + e.Message);
            }
        }
        void End(string message)
        {
            ResetMapSession();
            try
            {
                link?.Dispose();
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink End Dispose: " + e.Message);
            }
            link = null;
            peers.Clear();
            skippedItemIds.Clear();
            activePeerId = 0;
            sendOverridePeer = -1;
            ResetWorkshopMods();
            ResetPerms();
            friends = null;
            lobbyLinked = false;
            mapSessionId = 0;
            activeMapId = "";
            activeMapName = "";
            loadingMapId = null;
            loadingMapName = null;
            loadingMapSession = 0;
            loadingPrevGlobal = null;
            loadingReadyFrames = 0;
            activeGlobal = null;
            switchingFromGlobal = null;
            keepAliveDue = 0f;
            try
            {
                if (blocked && Global.main && blockedGlobal == Global.main)
                    Global.main.RemoveUiBlocker();
            }
            catch (Exception e)
            {
                Logger.LogWarning("PlayLink End UiBlocker: " + e.Message);
            }
            blocked = false;
            blockedGlobal = null;
            status = message;
        }
        void OnDestroy()
        {
            Steamworks.SteamMatchmaking.OnLobbyInvite -= Offered;
            Steamworks.SteamFriends.OnGameLobbyJoinRequested -= Invited;
            End("Closed");
            ClearMenuAssets();
        }
        static void Erase(GameObject root)
        {
            CatalogBehaviour.SpawnedGameObjects.Remove(root);
            Destroy(root);
        }
        // Shards leave their parent as soon as they appear, so erasing the root alone would leave them behind.
        static void EraseReplica(Item x)
        {
            foreach (var body in x.bodies)
                if (body && (!x.root || !body.transform.IsChildOf(x.root.transform)))
                    Destroy(body.gameObject);
            if (x.root)
                Erase(x.root);
        }
        static float Finite(float v, float max = 100000f) =>
            float.IsNaN(v) || float.IsInfinity(v) ? 0f : Mathf.Clamp(v, -max, max);
        static void Point(BinaryWriter w, Vector2 p)
        {
            w.Write(Finite(p.x));
            w.Write(Finite(p.y));
        }
        static float Number(BinaryReader r, float max = 100000)
        {
            float v = r.ReadSingle();
            if (float.IsNaN(v) || float.IsInfinity(v))
                return 0f;
            return Mathf.Clamp(v, -max, max);
        }
        static Vector2 Point(BinaryReader r) => new Vector2(Number(r), Number(r));
        static bool IsLobbyOp(byte op) =>
            op == MapSync || op == MapReady || op == KeepAlive || op == Notice || op == Move ||
            op == PointerOp || op == PermsSync || op == ModList || op == ChatOp;
        void Send(byte type, Action<BinaryWriter> payload, bool transient = false)
        {
            if (link == null)
                return;
            byte[] data;
            using (var s = new MemoryStream()) using (var w = new BinaryWriter(s))
            {
                w.Write(type);
                payload(w);
                data = s.ToArray();
            }
            if (Host && type == State && sendOverridePeer <= 0)
                lastSnapshotBytes = data.Length;
            if (Host && sendOverridePeer > 0)
            {
                link.SendTo(sendOverridePeer, data, transient);
                return;
            }
            if (Host && !IsLobbyOp(type))
            {
                var readyPeers = link.Peers();
                if (readyPeers.Length == 0)
                    return;
                bool allReady = true;
                for (int i = 0; i < readyPeers.Length; i++)
                {
                    if (!peers.TryGetValue(readyPeers[i].Id, out var st) || !st.mapReady)
                    {
                        allReady = false;
                        break;
                    }
                }
                if (allReady)
                {
                    link.Send(data, transient);
                    return;
                }
                for (int i = 0; i < readyPeers.Length; i++)
                {
                    int pid = readyPeers[i].Id;
                    if (peers.TryGetValue(pid, out var st) && st.mapReady)
                        link.SendTo(pid, data, transient);
                }
                return;
            }
            link.Send(data, transient);
        }
        void SendTo(int peerId, byte type, Action<BinaryWriter> payload, bool transient = false)
        {
            if (link == null || peerId <= 0)
                return;
            using (var s = new MemoryStream()) using (var w = new BinaryWriter(s))
            {
                w.Write(type);
                payload(w);
                link.SendTo(peerId, s.ToArray(), transient);
            }
        }
        static SpawnableAsset Lookup(string key) => LookupSpawnable(key);
        static SpawnableAsset LookupAny(string key) => LookupSpawnable(key, true);
        internal static GameObject Create(SpawnableAsset asset, Vector2 p, bool flip) =>
            CreateSpawnable(asset, p, flip);
        Item Track(int id, GameObject root, SpawnableAsset asset = null, string spawnKey = null,
                   GameObject prefab = null, bool isDebris = false)
        {
            var bodies = root.GetComponentsInChildren<Rigidbody2D>(true);
            var x = new Item { root = root, bodies = bodies,
                               parts = bodies.Select(b => b.GetComponent<PhysicalBehaviour>()).ToArray() };
            x.limbs = bodies.Select(b => b.GetComponent<LimbBehaviour>()).ToArray();
            x.person = root.GetComponent<PersonBehaviour>();
            x.javelins = root.GetComponentsInChildren<JavelinBehaviour>(true);
            x.lasers = root.GetComponentsInChildren<LaserBehaviour>(true);
            x.removed = new bool[bodies.Length];
            if (!asset && !isDebris)
            {
                var si = root.GetComponent<SerialiseInstructions>();
                asset = si ? si.OriginalSpawnableAsset : null;
            }
            x.asset = asset;
            x.isDebris = isDebris;
            x.spawnKey = !string.IsNullOrEmpty(spawnKey) ? spawnKey : (asset ? asset.name : "");
            x.prefab = prefab ? prefab : (asset ? asset.Prefab : null);
            Arm(x);
            x.views = Views(x);
            x.damage = new int[bodies.Length];
            x.lastBodies = new BodySnap[bodies.Length];
            x.stateSeq = new uint[bodies.Length];
            items.Add(id, x);
            ids.Add(root, id);
            for (int i = 0; i < x.parts.Length; i++)
                if (x.parts[i])
                    partToItemId[x.parts[i]] = id;
            if (Guest)
                foreach (var b in bodies)
                    b.simulated = false;
            return x;
        }
        void Scan()
        {
            List<int> dead = null;
            foreach (var pair in items)
                if (!pair.Value.root || (pair.Value.isDebris && AllBodiesGone(pair.Value)))
                    (dead ?? (dead = new List<int>())).Add(pair.Key);
            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++)
                {
                    int id = dead[i];
                    var gone = items[id];
                    Send(Remove, w => w.Write(id));
                    Disarm(gone);
                    UnregisterItemParts(gone, id);
                    if (gone.root)
                    {
                        ids.Remove(gone.root);
                        if (gone.isDebris)
                            Destroy(gone.root);
                    }
                    items.Remove(id);
                }
            }
            foreach (var root in CatalogBehaviour.SpawnedGameObjects)
                TryTrackSpawnedRoot(root);
            if (Global.main && Global.main.PhysicalObjectsInWorld != null)
            {
                var physList = Global.main.PhysicalObjectsInWorld;
                if (physList.Count != lastPhysWorldCount || Time.unscaledTime >= nextPhysWorldScan)
                {
                    lastPhysWorldCount = physList.Count;
                    nextPhysWorldScan = Time.unscaledTime + 0.2f;
                    for (int i = 0; i < physList.Count; i++)
                    {
                        var p = physList[i];
                        if (p && p.transform)
                            TryTrackSpawnedRoot(p.transform.root.gameObject);
                    }
                }
            }
        }
        void TryTrackSpawnedRoot(GameObject root)
        {
            if (!root || ids.ContainsKey(root) || items.Count >= MaxWorldItems)
                return;
            var info = root.GetComponent<SerialiseInstructions>();
            if (!info || !info.OriginalSpawnableAsset)
                return;
            var orig = info.OriginalSpawnableAsset;
            var a = LookupAny(orig.name);
            if (!a && (orig.Prefab || orig.InstantiateOverride != null))
                a = orig;
            if (!a)
                return;
            var x = Track(++serial, root, a);
            Send(Spawn, w =>
                        {
                            w.Write(serial);
                            w.Write(a.name);
                            Point(w, root.transform.position);
                            w.Write(Finite(root.transform.localScale.x));
                            w.Write(Finite(root.transform.localScale.y));
                            w.Write(Finite(root.transform.eulerAngles.z, 360f));
                            w.Write(x.bodies.Length);
                        });
        }
        internal int repairs;
        Item RestoreItem(int id, Item old, Vector2 position, Vector2 scale, float angle)
        {
            Disarm(old);
            UnregisterItemParts(old, id);
            lastAppliedPoses.Remove(id);
            if (old.root)
                ids.Remove(old.root);
            items.Remove(id);
            EraseReplica(old);
            GameObject replica;
            if (old.asset)
            {
                replica = Create(old.asset, position, false);
                replica.transform.localScale = new Vector3(scale.x, scale.y, replica.transform.localScale.z);
                replica.transform.rotation = Quaternion.Euler(0, 0, angle);
            }
            else if (old.prefab)
            {
                replica = InstantiateDebrisReplica(old.prefab, position, angle, scale);
            }
            else
            {
                replica = new GameObject("PlayLinkShatter");
                replica.GetOrAddComponent<DebrisComponent>();
            }
            var x = Track(id, replica, old.asset, old.spawnKey, old.prefab, old.isDebris);
            if (x.bodies.Length != old.bodies.Length)
                Logger.LogWarning("PlayLink restored item " + id + " with body count " + x.bodies.Length +
                                  " (was " + old.bodies.Length + ")");
            repairs++;
            Send(Repair, w => w.Write(id));
            return x;
        }
        static readonly System.Reflection.MethodInfo syncDismemberMethod =
            AccessTools.Method(typeof(LimbBehaviour), "SynchroniseDismemberment",
                               new[] { typeof(LimbBehaviour) });
        static readonly System.Reflection.FieldInfo personDeadField =
            AccessTools.Field(typeof(PersonBehaviour), "dead");
        static void DisconnectGuestLimb(LimbBehaviour limb)
        {
            if (!limb)
                return;
            LimbBehaviour parent = null;
            if (limb.Joint && limb.Joint.connectedBody)
                parent = limb.Joint.connectedBody.GetComponent<LimbBehaviour>();
            var node = limb.NodeBehaviour;
            if (node)
            {
                if (parent && parent.NodeBehaviour)
                    node.DisconnectFrom(parent.NodeBehaviour);
                if (limb.ConnectedLimbs != null)
                    for (int i = 0; i < limb.ConnectedLimbs.Count; i++)
                    {
                        var other = limb.ConnectedLimbs[i];
                        if (other && other.NodeBehaviour &&
                            (!other.HasJoint || !other.Joint ||
                             other.Joint.connectedBody != limb.PhysicalBehaviour.rigidbody))
                            node.DisconnectFrom(other.NodeBehaviour);
                    }
            }
            var circ = limb.CirculationBehaviour;
            if (circ && limb.ConnectedLimbs != null)
            {
                for (int i = 0; i < limb.ConnectedLimbs.Count; i++)
                {
                    var other = limb.ConnectedLimbs[i];
                    if (other && other.CirculationBehaviour &&
                        other.CirculationBehaviour.Source == circ &&
                        (!other.HasJoint || !other.Joint ||
                         other.Joint.connectedBody != limb.PhysicalBehaviour.rigidbody))
                        other.CirculationBehaviour.Source = null;
                }
            }
            limb.IsDismembered = true;
            syncDismemberMethod?.Invoke(limb, new object[] { parent });
            if (circ)
                circ.IsDisconnected = true;
        }
        static byte Quantize(float value, float scale)
        {
            if (float.IsNaN(value) || value <= 0f)
                return 0;
            float scaled = value * scale;
            return scaled >= 255f ? (byte)255 : (byte)Mathf.RoundToInt(scaled);
        }
        BodySnap ReadBodySnap(Item x, int i)
        {
            var b = x.bodies[i];
            if (!b)
                return default;
            bool useTransform = Global.main.Paused ||
                                (b.bodyType == RigidbodyType2D.Dynamic &&
                                 b.interpolation != RigidbodyInterpolation2D.None);
            Vector2 pos = useTransform ? (Vector2)b.transform.position : b.position;
            float rot = Finite(Mathf.Repeat(useTransform ? b.transform.eulerAngles.z : b.rotation, 360f), 360f);
            var p = x.parts[i];
            var limb = x.limbs[i];
            var circ = limb ? limb.CirculationBehaviour : null;
            float sx = Finite(b.transform.localScale.x);
            float sy = Finite(b.transform.localScale.y);
            float charge = p ? Finite(p.Charge, 1e15f) : 0f;
            float burn = p ? Finite(p.BurnProgress) : 0f;
            float intensity = p ? Finite(p.BurnIntensity) : 0f;
            float temp = p ? Finite(p.Temperature, 1e12f) : 0f;
            byte physFlags = (byte)(p ? ((p.OnFire ? 1 : 0) | (p.isDisintegrated ? 2 : 0) |
                                         (p.TryGetComponent<FreezeBehaviour>(out _) ? 4 : 0) |
                                         (p.IsWeightless ? 8 : 0) |
                                         (p.gameObject.layer == 10 ? 16 : 0))
                                      : 0);
            byte limbFlags = (byte)(limb ? ((limb.Broken ? 1 : 0) | (limb.IsDismembered ? 2 : 0)) : 0);
            byte bleedByte = 0, flowByte = 255, intBleedByte = 0;
            if (circ)
            {
                bleedByte = circ.ScaledLiquidAmount <= 0.05f ? (byte)0
                                                             : Quantize(circ.BleedingRate, 25f);
                flowByte = Quantize(circ.BloodFlow, 255f);
                intBleedByte = Quantize(circ.InternalBleedingIntensity, 255f);
            }
            bool hasScale = Mathf.Abs(sx - 1f) > 0.0005f || Mathf.Abs(sy - 1f) > 0.0005f;
            bool hasCharge = Mathf.Abs(charge) > 0.0005f;
            bool hasBurn = burn > 0.0005f || intensity > 0.0005f;
            bool hasTemp = p && Mathf.Abs(temp - PhysicalBehaviour.AmbientTemperature) > 0.25f;
            bool hasCircData = circ && (bleedByte != 0 || flowByte != 255 || intBleedByte != 0);
            byte mask = (byte)((hasScale ? 1 : 0) | (hasCharge ? 2 : 0) | (hasBurn ? 4 : 0) |
                               (hasTemp ? 8 : 0) | (limb ? 16 : 0) | (hasCircData ? 32 : 0) |
                               (physFlags != 0 ? 64 : 0) | (limbFlags != 0 ? 128 : 0));
            return new BodySnap
            {
                exists = true,
                hasLimb = limb != null,
                x = Mathf.Round(Mathf.Clamp(Finite(pos.x), -16000f, 16000f) * 1024f) * (1f / 1024f),
                y = Mathf.Round(Mathf.Clamp(Finite(pos.y), -16000f, 16000f) * 1024f) * (1f / 1024f),
                rotQ = (ushort)(Mathf.RoundToInt(rot * (65536f / 360f)) & 0xFFFF),
                mask = mask,
                sx = sx,
                sy = sy,
                charge = charge,
                burn = burn,
                intensity = intensity,
                temp = temp,
                health = limb ? Finite(limb.Health, 1e12f) : 0f,
                bleedByte = bleedByte,
                flowByte = flowByte,
                intBleedByte = intBleedByte,
                physFlags = physFlags,
                limbFlags = limbFlags
            };
        }
        // Keeps values the last snapshot already described well enough, so that both sides agree exactly on every
        // snapshot. Comparing with tolerances against the guest's older snapshot instead would lose each small
        // step of a slow movement, and the guest's copy would drift away. Returns true if the state changed.
        static bool Settle(ref BodySnap cur, in BodySnap last, bool coarse)
        {
            if (!cur.exists || !last.exists)
                return cur.exists != last.exists;
            int turn = Math.Abs(cur.rotQ - last.rotQ);
            if (turn > 32768)
                turn = 65536 - turn;
            float near = coarse ? .004f : .0008f;
            if (Mathf.Abs(cur.x - last.x) <= near && Mathf.Abs(cur.y - last.y) <= near && turn <= (coarse ? 8 : 1))
            {
                cur.x = last.x;
                cur.y = last.y;
                cur.rotQ = last.rotQ;
            }
            if (Mathf.Abs(cur.sx - last.sx) <= .0005f && Mathf.Abs(cur.sy - last.sy) <= .0005f)
            {
                cur.sx = last.sx;
                cur.sy = last.sy;
            }
            if (Mathf.Abs(cur.charge - last.charge) <= .001f)
                cur.charge = last.charge;
            if (Mathf.Abs(cur.burn - last.burn) <= .001f && Mathf.Abs(cur.intensity - last.intensity) <= .001f)
            {
                cur.burn = last.burn;
                cur.intensity = last.intensity;
            }
            if (Mathf.Abs(cur.temp - last.temp) <= .25f)
                cur.temp = last.temp;
            if (Mathf.Abs(cur.health - last.health) <= .01f)
                cur.health = last.health;
            return StateChanged(in cur, in last);
        }
        static bool StateChanged(in BodySnap a, in BodySnap b)
        {
            byte m = a.mask;
            return m != b.mask || ((m & 1) != 0 && (a.sx != b.sx || a.sy != b.sy)) ||
                   ((m & 2) != 0 && a.charge != b.charge) ||
                   ((m & 4) != 0 && (a.burn != b.burn || a.intensity != b.intensity)) ||
                   ((m & 8) != 0 && a.temp != b.temp) || ((m & 16) != 0 && a.health != b.health) ||
                   ((m & 32) != 0 && (a.bleedByte != b.bleedByte || a.flowByte != b.flowByte ||
                                      a.intBleedByte != b.intBleedByte)) ||
                   a.physFlags != b.physFlags || a.limbFlags != b.limbFlags;
        }
        static bool BodyChanged(in BodySnap a, in BodySnap b) => a.exists != b.exists ||
                                                                 (a.exists &&
                                                                  (a.x != b.x || a.y != b.y || a.rotQ != b.rotQ ||
                                                                   StateChanged(in a, in b)));
        static void WriteBodySnap(BinaryWriter w, ref BodySnap s, bool allowRelative, in BodySnap prev,
                                  bool stateChanged = true)
        {
            if (!s.exists)
            {
                w.Write((byte)0);
                return;
            }
            bool useRel = allowRelative && prev.exists &&
                          Mathf.Abs(s.x - prev.x) < 31f && Mathf.Abs(s.y - prev.y) < 31f;
            if (useRel)
            {
                short dxQ = (short)Mathf.RoundToInt((s.x - prev.x) * 1024f);
                short dyQ = (short)Mathf.RoundToInt((s.y - prev.y) * 1024f);
                w.Write((byte)2);
                w.Write(dxQ);
                w.Write(dyQ);
            }
            else
            {
                w.Write((byte)1);
                w.Write(s.x);
                w.Write(s.y);
            }
            w.Write(s.rotQ);
            bool includeHealth = s.hasLimb && (!allowRelative || !prev.exists || stateChanged ||
                                               s.health != prev.health);
            byte wireMask = includeHealth ? s.mask : (byte)(s.mask & ~16);
            w.Write(wireMask);
            if ((wireMask & 1) != 0)
            {
                w.Write(s.sx);
                w.Write(s.sy);
            }
            if ((wireMask & 2) != 0)
                w.Write(s.charge);
            if ((wireMask & 4) != 0)
            {
                w.Write(s.burn);
                w.Write(s.intensity);
            }
            if ((wireMask & 8) != 0)
                w.Write(s.temp);
            if ((wireMask & 16) != 0)
                w.Write(s.health);
            if ((wireMask & 32) != 0)
            {
                w.Write(s.bleedByte);
                w.Write(s.flowByte);
                w.Write(s.intBleedByte);
            }
            if ((wireMask & 64) != 0)
                w.Write(s.physFlags);
            if ((wireMask & 128) != 0)
                w.Write(s.limbFlags);
        }
        WorldSnap CaptureWorldSnap(bool allowCoarse)
        {
            uint seq = ++snapshotSeq;
            if (seq == 0)
                seq = ++snapshotSeq;
            int slot = (int)(seq % SnapRingSize);
            var snap = snapRing[slot] ?? (snapRing[slot] = new WorldSnap());
            snap.seq = seq;
            int liveCount = 0;
            int totalBodies = 0;
            foreach (var pair in items)
            {
                var x = pair.Value;
                if (!x.root)
                    continue;
                liveCount++;
                int bodyCount = Math.Min(x.bodies.Length, ushort.MaxValue);
                totalBodies += bodyCount;
                var root = x.root.transform;
                var person = x.person;
                bool hasPerson = person;
                byte pFlags = 0, consciousByte = 255;
                int overridePose = -1;
                float walkDir = 0f;
                if (hasPerson)
                {
                    bool isDead = personDeadField != null && (bool)personDeadField.GetValue(person);
                    bool hasPose = person.OverridePoseIndex != -1;
                    bool hasWalk = Mathf.Abs(person.DesiredWalkingDirection) > 0.01f;
                    pFlags = (byte)((isDead ? 1 : 0) | (person.Braindead ? 2 : 0) |
                                    (hasPose ? 4 : 0) | (hasWalk ? 8 : 0));
                    consciousByte = Quantize(person.Consciousness, 255f);
                    if (hasPose)
                        overridePose = Mathf.Clamp(person.OverridePoseIndex, -1, 127);
                    if (hasWalk)
                        walkDir = Finite(person.DesiredWalkingDirection, 100f);
                }
                bool coarse = allowCoarse && !draggedItemIds.Contains(pair.Key);
                if (!snap.items.TryGetValue(pair.Key, out var it))
                    snap.items[pair.Key] = it = new ItemSnap();
                if (it.bodies == null || it.bodies.Length != bodyCount)
                    it.bodies = new BodySnap[bodyCount];
                for (int i = 0; i < bodyCount; i++)
                {
                    var body = ReadBodySnap(x, i);
                    if (Settle(ref body, in x.lastBodies[i], coarse))
                        x.stateSeq[i] = seq;
                    it.bodies[i] = x.lastBodies[i] = body;
                }
                it.stateSeq = x.stateSeq;
                it.rootPos = root.position;
                it.rootScale = root.localScale;
                it.rootRot = Finite(root.eulerAngles.z, 360f);
                it.hasPerson = hasPerson;
                it.pFlags = pFlags;
                it.conscious = consciousByte;
                it.overridePose = overridePose;
                it.walkDir = walkDir;
                if (x.last == null)
                {
                    x.last = new ItemSnap();
                    x.personSeq = seq;
                }
                else
                {
                    if ((it.rootPos - x.last.rootPos).sqrMagnitude < 1e-6f)
                        it.rootPos = x.last.rootPos;
                    if ((it.rootScale - x.last.rootScale).sqrMagnitude < 2.5e-7f)
                        it.rootScale = x.last.rootScale;
                    if (Mathf.Abs(Mathf.DeltaAngle(it.rootRot, x.last.rootRot)) < .02f)
                        it.rootRot = x.last.rootRot;
                    if (Mathf.Abs(it.walkDir - x.last.walkDir) < .005f)
                        it.walkDir = x.last.walkDir;
                    if (PersonChanged(it, x.last))
                        x.personSeq = seq;
                }
                it.personSeq = x.personSeq;
                x.last.rootPos = it.rootPos;
                x.last.rootScale = it.rootScale;
                x.last.rootRot = it.rootRot;
                x.last.pFlags = it.pFlags;
                x.last.conscious = it.conscious;
                x.last.overridePose = it.overridePose;
                x.last.walkDir = it.walkDir;
            }
            if (snap.items.Count != liveCount)
            {
                snapStaleKeys.Clear();
                foreach (var k in snap.items.Keys)
                    if (!items.TryGetValue(k, out var existing) || !existing.root)
                        snapStaleKeys.Add(k);
                for (int i = 0; i < snapStaleKeys.Count; i++)
                    snap.items.Remove(snapStaleKeys[i]);
            }
            snap.liveCount = liveCount;
            snap.totalBodies = totalBodies;
            lastTotalBodies = totalBodies;
            return snap;
        }
        static bool PersonChanged(ItemSnap a, ItemSnap b) => a.pFlags != b.pFlags || a.conscious != b.conscious ||
                                                             a.overridePose != b.overridePose ||
                                                             a.walkDir != b.walkDir;
        byte[] BuildStateFrame(byte op, WorldSnap cur, WorldSnap baseSnap, bool includeWires,
                               out int changedItems)
        {
            stateRawBuf.SetLength(0);
            using (var w = new BinaryWriter(stateRawBuf, System.Text.Encoding.UTF8, true))
            {
                w.Write(cur.seq);
                w.Write(baseSnap != null ? baseSnap.seq : 0u);
                w.Write(Finite(Time.unscaledTime, 1e9f));
                WriteWires(w, includeWires, true);
                WriteMissiles(w);
                WriteWorld(w);
                bool isDelta = baseSnap != null;
                w.Write((byte)(isDelta ? 1 : 0));
                w.Write(cur.liveCount);
                if (!isDelta)
                {
                    changedItems = cur.liveCount;
                    foreach (var pair in cur.items)
                    {
                        var it = pair.Value;
                        w.Write(pair.Key);
                        Point(w, it.rootPos);
                        Point(w, it.rootScale);
                        w.Write(it.rootRot);
                        w.Write((ushort)it.bodies.Length);
                        w.Write(it.hasPerson);
                        if (it.hasPerson)
                        {
                            w.Write(it.pFlags);
                            w.Write(it.conscious);
                            if ((it.pFlags & 4) != 0)
                                w.Write((sbyte)it.overridePose);
                            if ((it.pFlags & 8) != 0)
                                w.Write(it.walkDir);
                        }
                        w.Write(true); // itemFull
                        for (int i = 0; i < it.bodies.Length; i++)
                        {
                            BodySnap bs = it.bodies[i];
                            WriteBodySnap(w, ref bs, false, default);
                        }
                    }
                }
                else
                {
                    long countPos = w.BaseStream.Position;
                    w.Write(0);
                    int changed = 0;
                    foreach (var pair in cur.items)
                    {
                        var it = pair.Value;
                        if (!baseSnap.items.TryGetValue(pair.Key, out var prevIt) ||
                            prevIt.bodies.Length != it.bodies.Length)
                        {
                            changed++;
                            w.Write(pair.Key);
                            Point(w, it.rootPos);
                            Point(w, it.rootScale);
                            w.Write(it.rootRot);
                            w.Write((ushort)it.bodies.Length);
                            w.Write(it.hasPerson);
                            if (it.hasPerson)
                            {
                                w.Write(it.pFlags);
                                w.Write(it.conscious);
                                if ((it.pFlags & 4) != 0)
                                    w.Write((sbyte)it.overridePose);
                                if ((it.pFlags & 8) != 0)
                                    w.Write(it.walkDir);
                            }
                            w.Write(true); // itemFull
                            for (int i = 0; i < it.bodies.Length; i++)
                            {
                                BodySnap bs = it.bodies[i];
                                WriteBodySnap(w, ref bs, false, default);
                            }
                            continue;
                        }
                        bool rootChanged = it.rootPos != prevIt.rootPos || it.rootScale != prevIt.rootScale ||
                                           it.rootRot != prevIt.rootRot;
                        // A state that changed and changed back since the guest's snapshot looks the same as it
                        // did then, but the guest has already applied what was in between.
                        bool personChanged = it.hasPerson && (Link.Newer(it.personSeq, baseSnap.seq) ||
                                                              PersonChanged(it, prevIt));
                        dirtyBodyIdxBuf.Clear();
                        for (int i = 0; i < it.bodies.Length; i++)
                            if (Link.Newer(it.stateSeq[i], baseSnap.seq) ||
                                BodyChanged(in it.bodies[i], in prevIt.bodies[i]))
                                dirtyBodyIdxBuf.Add(i);
                        if (!rootChanged && !personChanged && dirtyBodyIdxBuf.Count == 0)
                            continue;
                        changed++;
                        w.Write(pair.Key);
                        Point(w, it.rootPos);
                        Point(w, it.rootScale);
                        w.Write(it.rootRot);
                        w.Write((ushort)it.bodies.Length);
                        w.Write(it.hasPerson);
                        if (it.hasPerson)
                        {
                            w.Write(it.pFlags);
                            w.Write(it.conscious);
                            if ((it.pFlags & 4) != 0)
                                w.Write((sbyte)it.overridePose);
                            if ((it.pFlags & 8) != 0)
                                w.Write(it.walkDir);
                        }
                        w.Write(false); // itemFull
                        w.Write((ushort)dirtyBodyIdxBuf.Count);
                        for (int k = 0; k < dirtyBodyIdxBuf.Count; k++)
                        {
                            int bi = dirtyBodyIdxBuf[k];
                            w.Write((ushort)bi);
                            BodySnap bs = it.bodies[bi];
                            WriteBodySnap(w, ref bs, true, in prevIt.bodies[bi],
                                          Link.Newer(it.stateSeq[bi], baseSnap.seq));
                        }
                    }
                    long endPos = w.BaseStream.Position;
                    w.BaseStream.Position = countPos;
                    w.Write(changed);
                    w.BaseStream.Position = endPos;
                    changedItems = changed;
                }
            }
            int rawLen = (int)stateRawBuf.Length;
            byte[] rawBytes = stateRawBuf.GetBuffer();
            if (rawLen > 512)
            {
                stateCompBuf.SetLength(0);
                using (var def = new DeflateStream(stateCompBuf,
                                                   System.IO.Compression.CompressionLevel.Fastest, true))
                    def.Write(rawBytes, 0, rawLen);
                int compLen = (int)stateCompBuf.Length;
                if (compLen + 16 < rawLen)
                {
                    var outComp = new byte[2 + compLen];
                    outComp[0] = op;
                    outComp[1] = 1;
                    Buffer.BlockCopy(stateCompBuf.GetBuffer(), 0, outComp, 2, compLen);
                    return outComp;
                }
            }
            var outRaw = new byte[2 + rawLen];
            outRaw[0] = op;
            outRaw[1] = 0;
            Buffer.BlockCopy(rawBytes, 0, outRaw, 2, rawLen);
            return outRaw;
        }
        void FindDraggedItems()
        {
            draggedItemIds.Clear();
            foreach (var slot in dragSlots.Values)
                if (slot.held >= 0)
                    draggedItemIds.Add(slot.held);
            foreach (var peer in peers.Values)
                foreach (var rb in peer.dragGroup)
                    if (rb && rb.TryGetComponent<PhysicalBehaviour>(out var pb) &&
                        Identify(pb, out int pid, out _))
                        draggedItemIds.Add(pid);
            if (InputSystem.Held("drag") && SelectionController.Main != null)
            {
                var sel = SelectionController.Main.SelectedObjects;
                for (int i = 0; i < sel.Count; i++)
                    if (sel[i] && Identify(sel[i], out int sid, out _))
                        draggedItemIds.Add(sid);
            }
        }
        void BroadcastSnapshots()
        {
            bool exactSnap = Time.unscaledTime >= nextExactSnapAt;
            if (exactSnap)
                nextExactSnapAt = Time.unscaledTime + 0.5f;
            bool allowCoarse = lastTotalBodies > 120 && !exactSnap;
            if (allowCoarse)
                FindDraggedItems();
            var cur = CaptureWorldSnap(allowCoarse);
            CollectWires();
            float now = Time.unscaledTime;
            int missileSig = missiles.Count * 1009;
            foreach (var mk in missiles.Keys)
                unchecked { missileSig ^= mk * 73856093; }
            bool missileChanged = missileSig != lastBroadcastMissileSig;
            if (forceFullWires)
                lastWireChangeSeq = cur.seq;
            bool needReliableWires = forceFullWires || missileChanged;
            bool hasAnyWires = wires.Count > 0 || deviceLinks.Count > 0 || pins.Count > 0 || belts.Count > 0;
            bool anyPeerNeedsWires = false;
            if (lastWireChangeSeq != 0)
            {
                foreach (var kv in peers)
                    if (kv.Value.mapReady &&
                        (kv.Value.ackSeq == 0 || Link.Newer(lastWireChangeSeq, kv.Value.ackSeq)))
                    {
                        anyPeerNeedsWires = true;
                        break;
                    }
            }
            bool includeWires = forceFullWires || anyPeerNeedsWires ||
                                (hasAnyWires && now >= nextWireSnapshotAt);
            var allPeers = link.Peers();
            readyPeerBuf.Clear();
            readyPeerKeys.Clear();
            bool allReady = allPeers.Length > 0;
            for (int i = 0; i < allPeers.Length; i++)
            {
                if (peers.TryGetValue(allPeers[i].Id, out var st) && st.mapReady)
                    readyPeerBuf.Add(st);
                else
                    allReady = false;
            }
            if (readyPeerBuf.Count == 0)
                return;
            tickFrameCache.Clear();
            tickChangedCache.Clear();
            bool sameKey = allReady;
            ulong firstKey = 0;
            int maxChanged = 0;
            int lastSize = 0;
            bool anyReliable = false;
            for (int i = 0; i < readyPeerBuf.Count; i++)
            {
                var p = readyPeerBuf[i];
                if (p.lastAckAt <= 0f)
                    p.lastAckAt = now;
                WorldSnap baseSnap = null;
                if (p.ackSeq != 0)
                {
                    var cand = snapRing[p.ackSeq % SnapRingSize];
                    if (cand != null && cand.seq == p.ackSeq)
                        baseSnap = cand;
                }
                if (baseSnap == null && p.lastKeyframeSeq != 0 && now - p.lastKeyframeAt < 1.0f)
                {
                    var kf = snapRing[p.lastKeyframeSeq % SnapRingSize];
                    if (kf != null && kf.seq == p.lastKeyframeSeq)
                        baseSnap = kf;
                }
                bool ackStalled = baseSnap != null && (now - p.lastAckAt > 0.6f) &&
                                  (now - p.lastFallbackAt > 0.6f);
                byte op = (baseSnap == null || needReliableWires || ackStalled) ? State : StateU;
                if (ackStalled)
                    p.lastFallbackAt = now;
                uint bSeq = baseSnap != null ? baseSnap.seq : 0u;
                ulong key = ((ulong)op << 32) | bSeq;
                readyPeerKeys.Add(key);
                if (i == 0)
                    firstKey = key;
                else if (key != firstKey)
                    sameKey = false;
                if (baseSnap == null)
                {
                    p.lastKeyframeSeq = cur.seq;
                    p.lastKeyframeAt = now;
                }
                if (!tickFrameCache.TryGetValue(key, out var pkt))
                {
                    pkt = BuildStateFrame(op, cur, baseSnap, includeWires, out int chg);
                    if (op == StateU && pkt.Length > MaxUnreliableStateBytes)
                        pkt[0] = State;
                    tickFrameCache[key] = pkt;
                    tickChangedCache[key] = chg;
                }
                if (pkt[0] == State)
                    anyReliable = true;
                if (tickChangedCache[key] > maxChanged)
                    maxChanged = tickChangedCache[key];
                lastSize = pkt.Length;
            }
            if (sameKey)
                link.Send(tickFrameCache[firstKey], true);
            else
                for (int i = 0; i < readyPeerBuf.Count; i++)
                    link.SendTo(readyPeerBuf[i].id, tickFrameCache[readyPeerKeys[i]], true);
            lastSnapshotBytes = lastSize;
            lastDeltaChangedItems = maxChanged;
            lastSnapshotWasReliable = anyReliable;
            if (!link.SteamCongested)
                lastBroadcastMissileSig = missileSig;
            if (includeWires)
            {
                forceFullWires = false;
                int totalWires = wires.Count + deviceLinks.Count + pins.Count + belts.Count;
                float wireInterval = (lastDeltaChangedItems == 0 && belts.Count == 0)
                                         ? (totalWires > 80 ? 0.50f : 0.25f)
                                         : (totalWires > 120 ? 0.35f
                                          : totalWires > 48  ? 0.20f
                                          : totalWires > 24  ? 0.12f
                                                             : 0.06f);
                nextWireSnapshotAt = now + wireInterval;
            }
        }
        static void SkipBody(BinaryReader r, byte mode)
        {
            if (mode == 1)
                Point(r);
            else if (mode == 2)
            {
                r.ReadInt16();
                r.ReadInt16();
            }
            else
                throw new IOException("Bad body mode");
            r.ReadUInt16();
            byte mask = r.ReadByte();
            if ((mask & 1) != 0)
            {
                Number(r);
                Number(r);
            }
            if ((mask & 2) != 0)
                Number(r, 1e15f);
            if ((mask & 4) != 0)
            {
                Number(r);
                Number(r);
            }
            if ((mask & 8) != 0)
                Number(r, 1e12f);
            if ((mask & 16) != 0)
                Number(r, float.MaxValue);
            if ((mask & 32) != 0)
            {
                r.ReadByte();
                r.ReadByte();
                r.ReadByte();
            }
            if ((mask & 64) != 0)
                r.ReadByte();
            if ((mask & 128) != 0)
                r.ReadByte();
        }
        void ApplyBody(Item x, Vector3[] poses, int i, BinaryReader r)
        {
            byte mode = r.ReadByte();
            if (mode == 0)
            {
                if (i < x.bodies.Length)
                {
                    if (i < x.parts.Length && x.parts[i] && SelectionController.Main != null &&
                        SelectionController.Main.SelectedObjects.Contains(x.parts[i]))
                        SelectionController.Main.Deselect(x.parts[i]);
                    x.removed[i] = true;
                    if (x.bodies[i])
                        Destroy(x.bodies[i].gameObject);
                }
                return;
            }
            Vector2 p;
            if (mode == 1)
            {
                p = Point(r);
            }
            else if (mode == 2)
            {
                short dxQ = r.ReadInt16(), dyQ = r.ReadInt16();
                Vector2 basePos = i < poses.Length ? new Vector2(poses[i].x, poses[i].y) : Vector2.zero;
                p = new Vector2(Finite(basePos.x + dxQ * (1f / 1024f)),
                                Finite(basePos.y + dyQ * (1f / 1024f)));
            }
            else
            {
                throw new IOException("Bad body mode");
            }
            float angle = r.ReadUInt16() * (360f / 65536f);
            byte mask = r.ReadByte();
            float sx = 1f, sy = 1f;
            if ((mask & 1) != 0)
            {
                sx = Number(r);
                sy = Number(r);
            }
            float charge = (mask & 2) != 0 ? Number(r, 1e15f) : 0f;
            float burn = 0f, intensity = 0f;
            if ((mask & 4) != 0)
            {
                burn = Number(r);
                intensity = Number(r);
            }
            bool hasTemp = (mask & 8) != 0;
            float temp = hasTemp ? Number(r, 1e12f) : 0f;
            bool hasHealth = (mask & 16) != 0;
            float health = hasHealth ? Number(r, float.MaxValue) : 0f;
            bool hasCircData = (mask & 32) != 0;
            byte bleedByte = 0, flowByte = 255, intBleedByte = 0;
            if (hasCircData)
            {
                bleedByte = r.ReadByte();
                flowByte = r.ReadByte();
                intBleedByte = r.ReadByte();
            }
            byte physFlags = (mask & 64) != 0 ? r.ReadByte() : (byte)0;
            byte limbFlags = (mask & 128) != 0 ? r.ReadByte() : (byte)0;
            if (i >= x.bodies.Length)
                return;
            var b = x.bodies[i];
            var pose = new Vector3(p.x, p.y, angle);
            poses[i] = pose;
            if (!b)
            {
                x.repair = true;
                return;
            }
            if (!IsResizingLocally(b))
                b.transform.localScale = new Vector3(sx, sy, b.transform.localScale.z);
            if (x.first)
            {
                b.position = p;
                b.rotation = angle;
            }
            var phys = x.parts[i];
            if (phys)
            {
                if ((physFlags & 2) != 0 && !phys.isDisintegrated)
                    phys.Disintegrate();
                bool hasFreeze = phys.TryGetComponent<FreezeBehaviour>(out var freeze);
                if (!hasFreeze && (physFlags & 4) != 0)
                    phys.gameObject.AddComponent<FreezeBehaviour>();
                else if (hasFreeze && (physFlags & 4) == 0)
                    Destroy(freeze);
                phys.IsWeightless = (physFlags & 8) != 0;
                if ((physFlags & 16) != 0)
                {
                    if (phys.gameObject.layer != 10)
                        Utils.SetLayer(phys.gameObject, 10, true);
                }
                else if (phys.gameObject.layer == 10)
                {
                    Utils.SetLayer(phys.gameObject, 9, true);
                }
                phys.Charge = charge;
                phys.BurnProgress = burn;
                phys.Temperature = hasTemp ? temp : PhysicalBehaviour.AmbientTemperature;
                if ((physFlags & 1) != 0 && !phys.OnFire)
                {
                    applying = true;
                    try
                    {
                        phys.Ignite(true);
                    }
                    finally
                    {
                        applying = false;
                    }
                }
                if ((physFlags & 1) == 0 && phys.OnFire)
                    phys.Extinguish();
                phys.BurnIntensity = intensity;
            }
            var limb = x.limbs[i];
            if (limb)
            {
                if (hasHealth)
                    limb.Health = health;
                limb.Broken = (limbFlags & 1) != 0;
                bool dismembered = (limbFlags & 2) != 0;
                if (dismembered && (!limb.IsDismembered || limb.HasJoint || limb.Joint))
                    DisconnectGuestLimb(limb);
                else if (!dismembered)
                    limb.IsDismembered = false;
                if (limb.CirculationBehaviour)
                {
                    var circ = limb.CirculationBehaviour;
                    circ.BleedingRate = bleedByte / 25f;
                    circ.BloodFlow = flowByte / 255f;
                    circ.InternalBleedingIntensity = intBleedByte / 255f;
                    circ.IsDisconnected = dismembered || (phys && phys.isDisintegrated);
                    if (circ.BleedingRate <= 0.01f && circ.BleedingPointCount > 0)
                        circ.HealBleeding();
                }
            }
        }
        void Apply(BinaryReader r, bool unreliable)
        {
            uint seq = r.ReadUInt32();
            uint baseSeq = r.ReadUInt32();
            if (unreliable && latestGuestSeq != 0 && !Link.Newer(seq, latestGuestSeq))
                return;
            var frame = BeginFrame(r);
            if (frame == null)
            {
                if (!unreliable && (latestGuestWireSeq == 0 || Link.Newer(seq, latestGuestWireSeq)))
                {
                    if (ReadWires(r))
                        latestGuestWireSeq = seq;
                }
                if (latestGuestSeq != 0)
                    Send(StateAck, w => w.Write(latestGuestSeq), true);
                return;
            }
            if (ReadWires(r) && (latestGuestWireSeq == 0 || Link.Newer(seq, latestGuestWireSeq)))
                latestGuestWireSeq = seq;
            ReadMissiles(r, frame, seq);
            ReadWorld(r);
            byte stateFlags = r.ReadByte();
            bool isDelta = (stateFlags & 1) != 0;
            int totalLive = r.ReadInt32();
            if (totalLive == 0)
                clearingAll = false;
            if (totalLive != items.Count + skippedItemIds.Count)
            {
                timeline.Remove(frame);
                if (unreliable)
                    return;
                if (++consecutiveStateErrors >= 15)
                    throw new IOException("World changed");
                Logger.LogWarning("PlayLink skipped transient snapshot count mismatch (host=" + totalLive +
                                  ", local=" + items.Count + ", skipped=" + skippedItemIds.Count + ", " +
                                  consecutiveStateErrors + "/15)");
                return;
            }
            Dictionary<int, Vector3[]> basePoses = null;
            if (isDelta)
            {
                if (baseSeq != 0 && guestRingSeqs[baseSeq % SnapRingSize] == baseSeq)
                    basePoses = guestRingPoses[baseSeq % SnapRingSize];
                if (basePoses == null)
                {
                    // Without the snapshot this one builds on, every position in it would be wrong.
                    timeline.Remove(frame);
                    if (latestGuestSeq != 0)
                        Send(StateAck, w => w.Write(latestGuestSeq), true);
                    return;
                }
            }
            int itemLoops = isDelta ? r.ReadInt32() : totalLive;
            if (itemLoops < 0 || itemLoops > MaxWorldItems)
                throw new IOException("Bad state count");
            if (isDelta)
                foreach (var kv in basePoses)
                    frame.poses[kv.Key] = kv.Value;
            pendingPoseUpdates.Clear();
            for (int j = 0; j < itemLoops; j++)
            {
                int id = r.ReadInt32();
                Vector2 pos = Point(r), scale = Point(r);
                float facing = Number(r);
                int sentBodies = r.ReadUInt16();
                bool hasPerson = r.ReadBoolean();
                byte pFlags = 0, consciousByte = 255;
                int overridePose = -1;
                float walkDir = 0f;
                if (hasPerson)
                {
                    pFlags = r.ReadByte();
                    consciousByte = r.ReadByte();
                    if ((pFlags & 4) != 0)
                        overridePose = r.ReadSByte();
                    if ((pFlags & 8) != 0)
                        walkDir = Number(r, 100f);
                }
                bool itemFull = r.ReadBoolean();
                if (skippedItemIds.Contains(id))
                {
                    if (itemFull)
                    {
                        for (int i = 0; i < sentBodies; i++)
                        {
                            byte mode = r.ReadByte();
                            if (mode != 0)
                                SkipBody(r, mode);
                        }
                    }
                    else
                    {
                        int cb = r.ReadUInt16();
                        for (int k = 0; k < cb; k++)
                        {
                            r.ReadUInt16();
                            byte mode = r.ReadByte();
                            if (mode != 0)
                                SkipBody(r, mode);
                        }
                    }
                    continue;
                }
                if (!items.TryGetValue(id, out var x))
                {
                    timeline.Remove(frame);
                    if (unreliable)
                        return;
                    if (++consecutiveStateErrors >= 15)
                        throw new IOException("Missing item " + id);
                    Logger.LogWarning("PlayLink skipped transient snapshot missing id=" + id + " (" +
                                      consecutiveStateErrors + "/15)");
                    return;
                }
                if (clearingAll && !x.root)
                {
                    if (itemFull)
                    {
                        for (int i = 0; i < sentBodies; i++)
                        {
                            byte mode = r.ReadByte();
                            if (mode != 0)
                                SkipBody(r, mode);
                        }
                    }
                    else
                    {
                        int cb = r.ReadUInt16();
                        for (int k = 0; k < cb; k++)
                        {
                            r.ReadUInt16();
                            byte mode = r.ReadByte();
                            if (mode != 0)
                                SkipBody(r, mode);
                        }
                    }
                    continue;
                }
                if (!x.root || x.repair)
                    x = RestoreItem(id, x, pos, scale, facing);
                var root = x.root.transform;
                if (!root.TryGetComponent<Rigidbody2D>(out _))
                {
                    root.localScale = new Vector3(scale.x, scale.y, root.localScale.z);
                    root.SetPositionAndRotation(new Vector3(pos.x, pos.y, root.position.z),
                                                Quaternion.Euler(0, 0, facing));
                }
                if (hasPerson && x.person)
                {
                    personDeadField?.SetValue(x.person, (pFlags & 1) != 0);
                    x.person.Braindead = (pFlags & 2) != 0;
                    x.person.Consciousness = consciousByte / 255f;
                    x.person.OverridePoseIndex = overridePose;
                    x.person.DesiredWalkingDirection = walkDir;
                }
                var poses = new Vector3[x.bodies.Length];
                if (!itemFull)
                {
                    Vector3[] prevPoses = null;
                    if (basePoses != null && basePoses.TryGetValue(id, out prevPoses) &&
                        prevPoses.Length == poses.Length)
                    {
                        Array.Copy(prevPoses, poses, prevPoses.Length);
                    }
                    else if (lastAppliedPoses.TryGetValue(id, out prevPoses) &&
                             prevPoses.Length == poses.Length)
                    {
                        Array.Copy(prevPoses, poses, prevPoses.Length);
                    }
                    else
                    {
                        for (int i = 0; i < x.bodies.Length; i++)
                        {
                            var b = x.bodies[i];
                            if (b)
                                poses[i] = new Vector3(b.transform.position.x, b.transform.position.y,
                                                       b.transform.eulerAngles.z);
                        }
                    }
                }
                if (itemFull)
                {
                    for (int i = 0; i < sentBodies; i++)
                        ApplyBody(x, poses, i, r);
                }
                else
                {
                    int changedBodies = r.ReadUInt16();
                    for (int k = 0; k < changedBodies; k++)
                    {
                        int bi = r.ReadUInt16();
                        ApplyBody(x, poses, bi, r);
                    }
                }
                frame.poses[id] = poses;
                pendingPoseUpdates.Add(new KeyValuePair<int, Vector3[]>(id, poses));
                x.first = false;
            }
            if (!isDelta)
                lastAppliedPoses.Clear();
            for (int k = 0; k < pendingPoseUpdates.Count; k++)
                lastAppliedPoses[pendingPoseUpdates[k].Key] = pendingPoseUpdates[k].Value;
            if (isDelta && !clearingAll)
            {
                List<int> needRepair = null;
                foreach (var kv in items)
                    if ((!kv.Value.root || kv.Value.repair) && !skippedItemIds.Contains(kv.Key))
                        (needRepair ?? (needRepair = new List<int>())).Add(kv.Key);
                if (needRepair != null)
                {
                    for (int ri = 0; ri < needRepair.Count; ri++)
                    {
                        int rid = needRepair[ri];
                        var rx = items[rid];
                        Vector2 rPos = Vector2.zero;
                        float rAng = 0f;
                        if (frame.poses.TryGetValue(rid, out var rp) && rp.Length > 0)
                        {
                            rPos = new Vector2(rp[0].x, rp[0].y);
                            rAng = rp[0].z;
                        }
                        else if (lastAppliedPoses.TryGetValue(rid, out rp) && rp.Length > 0)
                        {
                            rPos = new Vector2(rp[0].x, rp[0].y);
                            rAng = rp[0].z;
                        }
                        var restored = RestoreItem(rid, rx, rPos, Vector2.one, rAng);
                        restored.first = true;
                    }
                }
            }
            guestRingSeqs[seq % SnapRingSize] = seq;
            guestRingPoses[seq % SnapRingSize] = frame.poses;
            if (seq != 0 && (latestGuestSeq == 0 || Link.Newer(seq, latestGuestSeq)))
                latestGuestSeq = seq;
            Send(StateAck, w => w.Write(seq), true);
            consecutiveStateErrors = 0;
        }
        void Read(byte[] data)
        {
            using (var r = new BinaryReader(new MemoryStream(data)))
            {
                byte op = r.ReadByte();
                if (op == KeepAlive)
                    return;
                if (op == Notice)
                {
                    string msg = r.ReadString();
                    if (msg.Length > 120)
                        msg = msg.Substring(0, 120);
                    Notify(msg);
                    return;
                }
                if (op == PermsSync && Guest)
                {
                    ReadPerms(r);
                    return;
                }
                if (op == ModList)
                {
                    ReadModList(activePeerId, r);
                    return;
                }
                if (op == PointerOp)
                {
                    ReadPointerRelay(activePeerId, r);
                    return;
                }
                if (op == ChatOp)
                {
                    ReadChat(activePeerId, r);
                    return;
                }
                if (op == MapSync && Guest)
                {
                    HandleMapSync(r.ReadInt32(), r.ReadString(), r.ReadString());
                    return;
                }
                if (op == MapReady && Host)
                {
                    HandleMapReady(activePeerId, r.ReadInt32(), r.ReadString());
                    return;
                }
                if (!started || !InMap || (Host && (!peerMapReady ||
                    (activePeerId > 0 && (!peers.TryGetValue(activePeerId, out var senderPeer) || !senderPeer.mapReady)))))
                    return;
                if (Host && op == DragSet)
                {
                    ReadGroup(activePeerId, r);
                    return;
                }
                if (Host && op == WeatherEdit)
                {
                    SetEnvironment(activePeerId, r);
                    return;
                }
                if (Host && (op == Arrange || op == Resize))
                {
                    ReceiveTargets(activePeerId, op, r);
                    return;
                }
                if (op == Edit && Host)
                {
                    ApplyEdit(activePeerId, r);
                    return;
                }
                if (op == DialogSync && Host)
                {
                    ApplyDialogSync(activePeerId, r);
                    return;
                }
                if (IsPowerOp(op))
                {
                    ReadPower(r);
                    return;
                }
                if (op == Drive && Host)
                {
                    ApplyDrive(activePeerId, r);
                    return;
                }
                if (op == Cleared && Guest)
                {
                    RunClear((ActionId)r.ReadByte());
                    return;
                }
                if (op == Move)
                {
                    ReadPointer(activePeerId, r);
                    return;
                }
                if (Guest)
                {
                    if (op == DragEcho)
                    {
                        ReadDragEcho(r);
                        return;
                    }
                    if (op == DragWith)
                    {
                        ReadDragGroup(r);
                        return;
                    }
                    if (op == Appearance)
                    {
                        ReadViews(r);
                        return;
                    }
                    if (op == State || op == StateU)
                    {
                        bool unreliableState = op == StateU;
                        byte enc = r.ReadByte();
                        if (enc == 0)
                        {
                            Apply(r, unreliableState);
                        }
                        else if (enc == 1)
                        {
                            stateDecompBuf.SetLength(0);
                            using (var def = new DeflateStream(r.BaseStream, CompressionMode.Decompress, true))
                            {
                                int total = 0, read;
                                while ((read = def.Read(stateDecompIOBuf, 0, stateDecompIOBuf.Length)) > 0)
                                {
                                    total += read;
                                    if (total > MaxStateDecompressedBytes)
                                        throw new IOException("State exceeds decompressed limit");
                                    stateDecompBuf.Write(stateDecompIOBuf, 0, read);
                                }
                            }
                            stateDecompBuf.Position = 0;
                            using (var dr = new BinaryReader(stateDecompBuf, System.Text.Encoding.UTF8, true))
                                Apply(dr, unreliableState);
                        }
                        else
                        {
                            throw new IOException("Bad state encoding");
                        }
                        return;
                    }
                    if (IsEffectOp(op))
                    {
                        ReadEffect(op, r);
                        return;
                    }
                    if (IsAudioOp(op))
                    {
                        ReadAudio(op, r);
                        return;
                    }
                    if (IsWallBloodOp(op))
                    {
                        ReadWallBlood(op, r);
                        return;
                    }
                    if (IsLiquidDisplayOp(op))
                    {
                        ReadLiquidsDisplays(op, r);
                        return;
                    }
                    if (op >= Shot && op <= Damage)
                    {
                        Weapon(op, r);
                        return;
                    }
                    int id = r.ReadInt32();
                    if (op == Remove)
                    {
                        skippedItemIds.Remove(id);
                        lastAppliedPoses.Remove(id);
                        if (intent == id)
                            intent = -1;
                        if (!items.TryGetValue(id, out var removed))
                            return;
                        var root = removed.root;
                        if (SelectionController.Main != null && removed.parts != null)
                            for (int i = 0; i < removed.parts.Length; i++)
                                if (removed.parts[i] &&
                                    SelectionController.Main.SelectedObjects.Contains(removed.parts[i]))
                                    SelectionController.Main.Deselect(removed.parts[i]);
                        UnregisterItemParts(removed, id);
                        if (root)
                            ids.Remove(root);
                        items.Remove(id);
                        EraseReplica(removed);
                        return;
                    }
                    // The world comes twice if the host's map message did. An id always means the same object.
                    if (op == Spawn && items.ContainsKey(id))
                        return;
                    if (op != Spawn || items.Count >= MaxWorldItems)
                        throw new IOException();
                    clearingAll = false;
                    string spawnKey = r.ReadString();
                    var pos = Point(r);
                    float sx = Number(r), sy = Number(r), angle = Number(r);
                    if (spawnKey.StartsWith("debris:", StringComparison.Ordinal))
                    {
                        var dp = LookupDebrisPrefab(spawnKey);
                        if (!dp)
                        {
                            skippedItemIds.Add(id);
                            WarnMissingAsset(spawnKey);
                            return;
                        }
                        skippedItemIds.Remove(id);
                        var debReplica = InstantiateDebrisReplica(dp, pos, angle, new Vector2(sx, sy));
                        var debItem = Track(id, debReplica, null, spawnKey, dp, true);
                        int debSentBodies = r.ReadInt32();
                        if (debItem.bodies.Length != debSentBodies)
                            Logger.LogWarning("PlayLink debris body count diff for " + spawnKey +
                                              ": local=" + debItem.bodies.Length + " host=" + debSentBodies);
                        return;
                    }
                    if (spawnKey.StartsWith("shatter:", StringComparison.Ordinal))
                    {
                        var shatterReplica = InstantiateShatterReplica(spawnKey);
                        if (!shatterReplica)
                        {
                            skippedItemIds.Add(id);
                            return;
                        }
                        skippedItemIds.Remove(id);
                        var shatterItem = Track(id, shatterReplica, null, spawnKey, null, true);
                        int shatterSentBodies = r.ReadInt32();
                        if (shatterItem.bodies.Length != shatterSentBodies)
                            Logger.LogWarning("PlayLink shatter body count diff for " + spawnKey +
                                              ": local=" + shatterItem.bodies.Length + " host=" +
                                              shatterSentBodies);
                        return;
                    }
                    var a = LookupAny(spawnKey);
                    if (!a)
                    {
                        skippedItemIds.Add(id);
                        WarnMissingAsset(spawnKey);
                        return;
                    }
                    skippedItemIds.Remove(id);
                    var replica = Create(a, pos, false);
                    replica.transform.localScale = new Vector3(sx, sy, replica.transform.localScale.z);
                    replica.transform.rotation = Quaternion.Euler(0, 0, angle);
                    var item = Track(id, replica, a);
                    int sentBodyCount = r.ReadInt32();
                    if (item.bodies.Length != sentBodyCount)
                        Logger.LogWarning("PlayLink body count diff for " + a.name + ": local=" +
                                          item.bodies.Length + " host=" + sentBodyCount);
                    return;
                }
                if (op == Repair)
                {
                    if (peers.TryGetValue(activePeerId, out var rp))
                    {
                        rp.ackSeq = 0;
                        rp.lastKeyframeAt = 0f;
                    }
                    if (items.TryGetValue(r.ReadInt32(), out var repaired))
                    {
                        Array.Clear(repaired.damage, 0, repaired.damage.Length);
                        // The rebuilt copy starts out undamaged, so describe its whole state again.
                        for (int i = 0; i < repaired.stateSeq.Length; i++)
                            repaired.stateSeq[i] = snapshotSeq + 1;
                        repaired.personSeq = snapshotSeq + 1;
                        foreach (var v in repaired.views)
                            v.ready = false;
                    }
                    return;
                }
                if (op == Connect || op == Paste || op == PasteChunk || op == Cut)
                {
                    if (op == Paste)
                    {
                        PasteSelected(activePeerId, r);
                        return;
                    }
                    if (op == PasteChunk)
                    {
                        ReadPasteChunk(activePeerId, r);
                        return;
                    }
                    if (!HasPerm(HostPerms.AllowWires))
                    {
                        DenyGuest(activePeerId, "Wires");
                        return;
                    }
                    if (op == Connect)
                        BuildWire(r);
                    else
                        CutWire(r.ReadInt32());
                    return;
                }
                if (op == Spawn)
                {
                    if (!HasPerm(HostPerms.AllowSpawn))
                    {
                        DenyGuest(activePeerId, "Spawn");
                        return;
                    }
                    if (items.Count >= MaxWorldItems)
                    {
                        TellPeer(activePeerId, "Object limit reached");
                        return;
                    }
                    var asset = Lookup(r.ReadString());
                    var pos = Point(r);
                    bool flip = r.ReadBoolean();
                    if (asset && IsExplosiveAsset(asset) && !HasPerm(HostPerms.AllowExplosives))
                    {
                        DenyGuest(activePeerId, "Explosives");
                        return;
                    }
                    if (asset)
                        UndoControllerBehaviour.RegisterAction(
                            new ObjectCreationAction(Create(asset, pos, flip)));
                    return;
                }
                int key = r.ReadInt32(), index = r.ReadInt32();
                if (!items.TryGetValue(key, out var target) || index < 0 || index >= target.bodies.Length)
                    return;
                var body = target.bodies[index];
                if (!body)
                    return;
                if (op == Repeat)
                {
                    AutoFire(target, body);
                    var partPhys = target.parts[index];
                    if (partPhys && !body.GetComponent<FirearmBehaviour>() &&
                        !body.GetComponent<ProjectileLauncherBehaviour>())
                    {
                        continuousTargets[partPhys] = Time.unscaledTime + .14f;
                        SendContinuousPulse(partPhys);
                    }
                    return;
                }
                if (op == Activate)
                {
                    var gun = body.GetComponent<FirearmBehaviour>();
                    var launcher = body.GetComponent<ProjectileLauncherBehaviour>();
                    if (gun)
                    {
                        gun.Shoot();
                        nextAuto = Time.time + gun.AutomaticFireInterval;
                    }
                    else if (launcher)
                    {
                        launcher.Launch();
                        nextAuto = Time.time + launcher.AutomaticInterval;
                    }
                    else if (target.parts[index])
                        SendDirectUse(target.parts[index]);
                }
                else if (op == Remove)
                {
                    if (!HasPerm(HostPerms.AllowDelete))
                    {
                        DenyGuest(activePeerId, "Delete");
                        return;
                    }
                    var p = target.parts[index];
                    if (p && !p.Deletable)
                        return;
                    target.root.SendMessage("OnUserDelete", SendMessageOptions.DontRequireReceiver);
                    Erase(target.root);
                }
            }
        }
        internal void Command(int id, int index, Vector2 p, string action)
        {
            if (action == "grab")
            {
                if (!Body(id, index, out var target))
                    return;
                GroupGrab();
                grabAngle = target.transform.eulerAngles.z;
                grabOffset = Vector2.ClampMagnitude((Vector2)target.transform.InverseTransformPoint(p), 50f);
                rotRamp = 1f;
                controlRot = false;
                intent = id;
                intentPart = index;
                FlushGrabPointer(p);
                return;
            }
            Send(action == "delete" ? Remove : Activate, w =>
                                                         {
                                                             w.Write(id);
                                                             w.Write(index);
                                                         });
        }
        void OnApplicationFocus(bool focused)
        {
            if (!focused)
            {
                intent = startId = -1;
                if (Guest)
                    CancelBoxSelection();
                StopGuestDriveInput();
                if (started && Global.main)
                    SendPointer(Global.main.MousePosition, Away, -1, 0, true);
            }
        }
        static void SendContinuousPulse(PhysicalBehaviour p)
        {
            if (!p || p.isDisintegrated)
                return;
            var prop = new ActivationPropagation(true, 0, p.gameObject) { Target = p.gameObject };
            Utils.Activations.SendContinuous(prop, p);
            p.gameObject.BroadcastMessage("UseContinuous", prop, SendMessageOptions.DontRequireReceiver);
        }
        void TickContinuousTargets()
        {
            if (continuousTargets.Count == 0)
                return;
            float now = Time.unscaledTime;
            List<PhysicalBehaviour> expired = null;
            foreach (var pair in continuousTargets)
            {
                if (!pair.Key || pair.Key.isDisintegrated || now > pair.Value)
                    (expired ?? (expired = new List<PhysicalBehaviour>())).Add(pair.Key);
                else
                    SendContinuousPulse(pair.Key);
            }
            if (expired != null)
                for (int i = 0; i < expired.Count; i++)
                    continuousTargets.Remove(expired[i]);
        }
        void FixedUpdate()
        {
            if (Host && started && InMap)
            {
                fixedStepped = true;
                if (!Global.main.Paused)
                {
                    FixedDragger();
                    MarkUsedSamples();
                }
            }
        }
        void Update()
        {
            if (Input.GetKeyDown(KeyCode.F4))
                show = !show;
            if (offerPrompt)
            {
                offerPrompt = false;
                if (link == null)
                    show = true;
            }
            if (pending != null && link == null && !lan && ulong.TryParse(pending, out var invite))
            {
                pending = null;
                show = true;
                SteamStart(invite);
            }
            panel.width = MenuWidth;
            panel.height = MenuHeight();
            if (panel.x < 0)
                panel.x = Mathf.Max(0, (Screen.width - panel.width) * .5f);
            panel.x = Mathf.Clamp(panel.x, 0, Mathf.Max(0, Screen.width - panel.width));
            panel.y = Mathf.Clamp(panel.y, 0, Mathf.Max(0, Screen.height - panel.height));
            if (blocked && (!Global.main || blockedGlobal != Global.main))
            {
                blocked = false;
                blockedGlobal = null;
            }
            Vector2 mp = Input.mousePosition;
            mp.y = Screen.height - mp.y;
            bool over = Global.main && show && panel.Contains(mp);
            if (over != blocked && Global.main)
            {
                if (over)
                {
                    if (Guest)
                        CancelBoxSelection();
                    Global.main.AddUiBlocker();
                    blockedGlobal = Global.main;
                }
                else
                {
                    Global.main.RemoveUiBlocker();
                    blockedGlobal = null;
                }
                blocked = over;
            }
            if (link == null)
                return;
            if (link.Steam)
            {
                try
                {
                    link.Pump();
                }
                catch (Exception e)
                {
                    Logger.LogError(e);
                    End("Steam unavailable");
                    return;
                }
            }
            if (link.Closed)
            {
                End(link.Status);
                return;
            }
            if (Host)
            {
                while (link.DequeuePeerJoined(out int joinedId))
                    HandlePeerJoined(joinedId);
                while (link.DequeuePeerLeft(out int leftId))
                    HandlePeerLeft(leftId);
                SyncHostMap(false);
            }
            if (!link.Ready)
                return;
            try
            {
                if (!lobbyLinked)
                {
                    lobbyLinked = true;
                    friends = null;
                    keepAliveDue = Time.realtimeSinceStartup + 2f;
                    if (Host && !InMap)
                        show = true;
                    if (Host)
                        SyncHostMap(true);
                }
                if (!started && Time.realtimeSinceStartup >= keepAliveDue)
                {
                    keepAliveDue = Time.realtimeSinceStartup + 2f;
                    Send(KeepAlive, _ => { });
                }
                if (Guest && loadingMapId != null)
                {
                    if (InMap && Global.main != loadingPrevGlobal &&
                        MapLoaderBehaviour.CurrentMap.UniqueIdentity == loadingMapId)
                    {
                        if (++loadingReadyFrames >= 2)
                        {
                            int readySess = loadingMapSession;
                            string readyMap = loadingMapId;
                            loadingMapId = null;
                            loadingMapName = null;
                            loadingPrevGlobal = null;
                            loadingReadyFrames = 0;
                            activeGlobal = Global.main;
                            started = true;
                            EnterWorld();
                            show = false;
                            Send(MapReady, w =>
                            {
                                w.Write(readySess);
                                w.Write(readyMap);
                            });
                        }
                    }
                    else
                    {
                        loadingReadyFrames = 0;
                    }
                }
                else if (Guest && started)
                {
                    if (!InMap || Global.main != activeGlobal ||
                        MapLoaderBehaviour.CurrentMap.UniqueIdentity != activeMapId)
                    {
                        ResetMapSession();
                        activeGlobal = null;
                        Notify("Returned to Main Menu — waiting for host");
                        Send(MapReady, w =>
                        {
                            w.Write(0);
                            w.Write("");
                        });
                    }
                }
                for (int i = 0; i < 256 && link.Receive(out int fromPeer, out var frame); i++)
                {
                    if (frame == null || frame.Length == 0)
                        continue;
                    byte op = frame[0];
                    if (op == Spawn || op == Remove || op == State || op == StateU)
                    {
                        try
                        {
                            Incoming(fromPeer, frame);
                        }
                        catch (Exception e)
                        {
                            if (op == StateU)
                                continue;
                            if (++consecutiveStateErrors >= 15)
                                throw;
                            Logger.LogWarning("PlayLink transient state error op=" + op + " (" +
                                              consecutiveStateErrors + "/15): " + e.Message);
                        }
                    }
                    else
                    {
                        try
                        {
                            Incoming(fromPeer, frame);
                        }
                        catch (Exception e)
                        {
                            Logger.LogWarning("PlayLink skipped bad packet op=" + op + ": " + e.Message);
                        }
                    }
                }
                TickPointer();
                AnimatePointer();
                if (!started || !InMap || (Host && (!peerMapReady ||
                    (activePeerId > 0 && (!peers.TryGetValue(activePeerId, out var senderPeer) || !senderPeer.mapReady)))))
                    return;
                if (Host)
                {
                    ProcessActions();
                    if (Global.main.Paused)
                        MoveHeld(true);
                    else
                    {
                        UpdateDragger();
                        TickContinuousTargets();
                    }
                }
                if (Guest)
                {
                    Controls();
                    TickGuestDrive();
                }
                WeatherEffects();
                TickAudio();
                TickWallBlood();
                TickPowers();
                TickLiquidsDisplays();
            }
            catch (Exception e)
            {
                Logger.LogError(e);
                End("Sync failed • reconnect from Main Menu");
            }
        }
        void LateUpdate()
        {
            if (!started || !InMap)
                return;
            if (Host && peerMapReady)
            {
                if (Time.frameCount == clearedFrame)
                    return;
                bool paused = Global.main.Paused;
                float now = Time.unscaledTime;
                if (now < next)
                    return;
                // Sample after Update + FixedUpdate + Rigidbody2D interpolation so moving objects
                // carry smoothly interpolated render poses aligned to Time.unscaledTime (no 50-vs-60 Hz
                // beat-frequency micro-stutter).
                bool activeDrag = IsAnyPeerDragging || InputSystem.Held("drag");
                float interval;
                if (!link.Steam)
                    interval = lastSnapshotBytes > 16384 ? 1f / 60f : 1f / 120f;
                else if (link.SteamCongested)
                    interval = lastSnapshotBytes > 8192 ? 1f / 20f : 1f / 30f;
                else if (lastSnapshotWasReliable && lastSnapshotBytes > 4096)
                    interval = lastSnapshotBytes > 12288 ? 1f / 25f : 1f / 35f;
                else
                    interval = lastSnapshotBytes > 16384 ? 1f / 35f
                             : lastSnapshotBytes > 8192  ? 1f / 50f
                                                         : 1f / 65f;
                if (paused && !activeDrag && !fixedStepped && now < next + 0.05f)
                    return;
                fixedStepped = false;
                // Keep the average rate steady when frames do not line up with it.
                next = Mathf.Max(next + interval, now + interval * .5f);
                try
                {
                    Scan();
                    RestoreRefused();
                    WatchGuns();
                    SendViews();
                    WatchWounds();
                    BroadcastSnapshots();
                    SendDragEchoes(now);
                    SendDragGroups(now);
                }
                catch (Exception e)
                {
                    Logger.LogError(e);
                    End("Sync failed • reconnect from Main Menu");
                }
                return;
            }
            if (Guest)
            {
                RenderWorld();
                DrawViews();
                RenderWires();
                DrawEffects();
                WirePreview();
            }
        }
        volatile string pending, offer;
        volatile bool offerPrompt;
        void Offered(Steamworks.Friend friend, Steamworks.Data.Lobby lobby)
        {
            offer = ((ulong)lobby.Id).ToString();
            offerPrompt = true;
        }
        Steamworks.Friend[] friends;
        bool lan;
        void Invited(Steamworks.Data.Lobby lobby, Steamworks.SteamId sender)
        {
            pending = ((ulong)lobby.Id).ToString();
        }
        internal void SteamStart(ulong id)
        {
            End("Offline");
            link = new Link();
            try
            {
                link.OpenSteam(id, BothVersions);
                pending = offer = null;
            }
            catch (Exception e)
            {
                End(e.Message);
            }
        }
    }
}

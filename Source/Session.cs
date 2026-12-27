using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using UnityEngine;
using HarmonyLib;
using BepInEx;

[assembly:System.Reflection.AssemblyVersion("2.10.0.0")]
namespace PlayLink
{
    [BepInPlugin("playlink.coop", "PlayLink", "2.10.0")]
    public sealed partial class Session : BaseUnityPlugin
    {
        internal static Session Main;
        internal Link link;
        class Item
        {
            public GameObject root;
            public Rigidbody2D[] bodies;
            public PhysicalBehaviour[] parts;
            public LimbBehaviour[] limbs;
            public PersonBehaviour person;
            public SpawnableAsset asset;
            public bool[] removed;
            public bool repair;
            public FirearmBehaviour[] guns;
            public ProjectileLauncherBehaviour[] launchers;
            public int[] damage;
            public bool first = true;
            public View[] views;
        }
        readonly Dictionary<int, Item> items = new Dictionary<int, Item>();
        readonly Dictionary<GameObject, int> ids = new Dictionary<GameObject, int>();
        int serial, held = -1, part, consecutiveStateErrors;
        Vector2 cursor, offset;
        float next, lastDrag;
        readonly Queue<byte[]> commands = new Queue<byte[]>();
        readonly Dictionary<PhysicalBehaviour, float> continuousTargets =
            new Dictionary<PhysicalBehaviour, float>();
        bool warnedBusy, fixedStepped;
        // Preserve guest command ordering while draining immediately without artificial throttling.
        void Incoming(byte[] frame)
        {
            byte op = frame[0];
            if (op == KeepAlive)
                return;
            if (op == MapSync || op == MapReady || op == Notice)
            {
                Read(frame);
                return;
            }
            if (!started || !InMap)
                return;
            if (Host && (op == Spawn || op == Activate || op == Connect || op == Paste || op == Cut ||
                         op == Edit || op == Remove || op == Drive))
            {
                if (commands.Count < 64)
                    commands.Enqueue(frame);
                else if (!warnedBusy)
                {
                    Tell("Host action queue full. Slow down.");
                    warnedBusy = true;
                }
                return;
            }
            Read(frame);
        }
        void ProcessActions()
        {
            if (commands.Count == 0)
            {
                warnedBusy = false;
                return;
            }
            for (int i = 0; i < 16 && commands.Count > 0; i++)
            {
                var cmd = commands.Dequeue();
                try
                {
                    Read(cmd);
                }
                catch (Exception e)
                {
                    Logger.LogWarning("PlayLink skipped bad host action op=" +
                                      (cmd != null && cmd.Length > 0 ? cmd[0].ToString() : "?") + ": " +
                                      e.Message);
                }
            }
            if (commands.Count == 0)
                warnedBusy = false;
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
            PatchWorld(patch);
            PatchAudio(patch);
            PatchWallBlood(patch);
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
        internal void Begin(bool hosting, string text)
        {
            End("Offline");
            pending = null;
            link = new Link();
            try
            {
                link.Start(text, Application.version, hosting);
            }
            catch (Exception e)
            {
                End(e.Message);
            }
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
            UnityEngine.SceneManagement.SceneManager.LoadScene(1);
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
                show = true;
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
        void HandleMapReady(int sessId, string mapId)
        {
            if (sessId == 0)
            {
                if (started)
                    ResetMapSession();
                return;
            }
            if (sessId == mapSessionId && mapId == activeMapId && InMap &&
                Global.main != switchingFromGlobal)
            {
                if (started)
                    ResetMapSession();
                peerMapReady = true;
                started = true;
                EnterWorld();
                show = false;
            }
        }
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
            commands.Clear();
            continuousTargets.Clear();
            ResetGuestDrive();
            ClearTimeline();
            started = false;
            peerMapReady = false;
            clearingAll = false;
            applying = false;
            consecutiveStateErrors = 0;
            held = -1;
            serial = 0;
            warnedBusy = false;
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
        void Send(byte type, Action<BinaryWriter> payload, bool transient = false)
        {
            using (var s = new MemoryStream()) using (var w = new BinaryWriter(s))
            {
                w.Write(type);
                payload(w);
                link.Send(s.ToArray(), transient);
            }
        }
        static SpawnableAsset Lookup(string key)
        {
            if (key.Length > 160)
                return null;
            var asset = CatalogBehaviour.Main.GetSpawnable(key);
            return asset && asset.VisibleInCatalog && !asset.IsLocked && asset.Prefab &&
                           asset.InstantiateOverride == null
                       ? asset
                       : null;
        }
        internal static GameObject Create(SpawnableAsset asset, Vector2 p, bool flip)
        {
            var root = Instantiate(asset.Prefab, (Vector3)p, Quaternion.identity);
            if (flip)
            {
                var scale = root.transform.localScale;
                scale.x *= -1;
                root.transform.localScale = scale;
            }
            root.name = asset.name;
            root.AddComponent<DeregisterBehaviour>();
            root.AddComponent<TexturePackApplier>();
            root.AddComponent<AudioSourceTimeScaleBehaviour>();
            root.AddComponent<SerialiseInstructions>().OriginalSpawnableAsset = asset;
            CatalogBehaviour.SpawnedGameObjects.Add(root);
            return root;
        }
        Item Track(int id, GameObject root)
        {
            var bodies = root.GetComponentsInChildren<Rigidbody2D>(true);
            var x = new Item { root = root, bodies = bodies,
                               parts = bodies.Select(b => b.GetComponent<PhysicalBehaviour>()).ToArray() };
            x.limbs = bodies.Select(b => b.GetComponent<LimbBehaviour>()).ToArray();
            x.person = root.GetComponent<PersonBehaviour>();
            x.removed = new bool[bodies.Length];
            x.asset = root.GetComponent<SerialiseInstructions>().OriginalSpawnableAsset;
            Arm(x);
            x.views = Views(x);
            x.damage = new int[bodies.Length];
            items.Add(id, x);
            ids.Add(root, id);
            if (Guest)
                foreach (var b in bodies)
                    b.simulated = false;
            return x;
        }
        void Scan()
        {
            List<int> dead = null;
            foreach (var pair in items)
                if (!pair.Value.root)
                    (dead ?? (dead = new List<int>())).Add(pair.Key);
            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++)
                {
                    int id = dead[i];
                    var gone = items[id];
                    Send(Remove, w => w.Write(id));
                    Disarm(gone);
                    ids.Remove(gone.root);
                    items.Remove(id);
                }
            }
            foreach (var root in CatalogBehaviour.SpawnedGameObjects)
            {
                if (!root || ids.ContainsKey(root) || items.Count >= 256)
                    continue;
                var info = root.GetComponent<SerialiseInstructions>();
                if (!info || !info.OriginalSpawnableAsset)
                    continue;
                var a = Lookup(info.OriginalSpawnableAsset.name);
                if (!a)
                    continue;
                var x = Track(++serial, root);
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
        }
        internal int repairs;
        Item RestoreItem(int id, Item old, Vector2 position, Vector2 scale, float angle)
        {
            Disarm(old);
            ids.Remove(old.root);
            items.Remove(id);
            if (old.root)
                Erase(old.root);
            var replica = Create(old.asset, position, false);
            replica.transform.localScale = new Vector3(scale.x, scale.y, replica.transform.localScale.z);
            replica.transform.rotation = Quaternion.Euler(0, 0, angle);
            var x = Track(id, replica);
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
        void Snapshot(BinaryWriter w)
        {
            w.Write(Finite(Time.unscaledTime, 1e9f));
            WriteWires(w);
            WriteMissiles(w);
            WriteWorld(w);
            int liveCount = 0;
            foreach (var pair in items)
                if (pair.Value.root)
                    liveCount++;
            w.Write(liveCount);
            foreach (var pair in items)
            {
                var x = pair.Value;
                if (!x.root)
                    continue;
                w.Write(pair.Key);
                var root = x.root.transform;
                Point(w, root.position);
                Point(w, root.localScale);
                w.Write(Finite(root.eulerAngles.z, 360f));
                int bodyCount = Math.Min(x.bodies.Length, ushort.MaxValue);
                w.Write((ushort)bodyCount);
                var person = x.person;
                w.Write((bool)person);
                if (person)
                {
                    bool isDead = personDeadField != null && (bool)personDeadField.GetValue(person);
                    bool hasPose = person.OverridePoseIndex != -1;
                    bool hasWalk = Mathf.Abs(person.DesiredWalkingDirection) > 0.01f;
                    byte pFlags = (byte)((isDead ? 1 : 0) | (person.Braindead ? 2 : 0) |
                                         (hasPose ? 4 : 0) | (hasWalk ? 8 : 0));
                    w.Write(pFlags);
                    w.Write(Quantize(person.Consciousness, 255f));
                    if (hasPose)
                        w.Write((sbyte)Mathf.Clamp(person.OverridePoseIndex, -1, 127));
                    if (hasWalk)
                        w.Write(Finite(person.DesiredWalkingDirection, 100f));
                }
                for (int i = 0; i < bodyCount; i++)
                {
                    var b = x.bodies[i];
                    w.Write((bool)b);
                    if (!b)
                        continue;
                    bool useTransform = !x.first && !Global.main.Paused &&
                                        b.bodyType == RigidbodyType2D.Dynamic &&
                                        b.interpolation != RigidbodyInterpolation2D.None;
                    Point(w, useTransform ? (Vector2)b.transform.position : b.position);
                    w.Write(Finite(Mathf.Repeat(useTransform ? b.transform.eulerAngles.z : b.rotation, 360f),
                                   360f));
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
                                                 (p.GetComponent<FreezeBehaviour>() ? 4 : 0) |
                                                 (p.IsWeightless ? 8 : 0) |
                                                 (p.gameObject.layer == 10 ? 16 : 0))
                                              : 0);
                    byte limbFlags = (byte)(limb ? ((limb.Broken ? 1 : 0) | (limb.IsDismembered ? 2 : 0))
                                                 : 0);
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
                    w.Write(mask);
                    if (hasScale)
                    {
                        w.Write(sx);
                        w.Write(sy);
                    }
                    if (hasCharge)
                        w.Write(charge);
                    if (hasBurn)
                    {
                        w.Write(burn);
                        w.Write(intensity);
                    }
                    if (hasTemp)
                        w.Write(temp);
                    if (limb)
                        w.Write(Finite(limb.Health, 1e12f));
                    if (hasCircData)
                    {
                        w.Write(bleedByte);
                        w.Write(flowByte);
                        w.Write(intBleedByte);
                    }
                    if (physFlags != 0)
                        w.Write(physFlags);
                    if (limbFlags != 0)
                        w.Write(limbFlags);
                }
            }
        }
        static void SkipBody(BinaryReader r)
        {
            Point(r);
            Number(r);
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
        void Apply(BinaryReader r)
        {
            var frame = BeginFrame(r);
            if (frame == null)
                return;
            ReadWires(r);
            ReadMissiles(r, frame);
            ReadWorld(r);
            int n = r.ReadInt32();
            if (n == 0)
                clearingAll = false;
            if (n != items.Count)
            {
                timeline.Remove(frame);
                if (++consecutiveStateErrors >= 15)
                    throw new IOException("World changed");
                Logger.LogWarning("PlayLink skipped transient snapshot count mismatch (host=" + n +
                                  ", local=" + items.Count + ", " + consecutiveStateErrors + "/15)");
                return;
            }
            for (int j = 0; j < n; j++)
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
                if (!items.TryGetValue(id, out var x))
                {
                    timeline.Remove(frame);
                    if (++consecutiveStateErrors >= 15)
                        throw new IOException("Missing item " + id);
                    Logger.LogWarning("PlayLink skipped transient snapshot missing id=" + id + " (" +
                                      consecutiveStateErrors + "/15)");
                    return;
                }
                if (clearingAll && !x.root)
                {
                    for (int i = 0; i < sentBodies; i++)
                        if (r.ReadBoolean())
                            SkipBody(r);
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
                var poses = frame.poses[id] = new Vector3[x.bodies.Length];
                for (int i = 0; i < sentBodies; i++)
                {
                    if (!r.ReadBoolean())
                    {
                        if (i < x.bodies.Length)
                        {
                            x.removed[i] = true;
                            if (x.bodies[i])
                                Destroy(x.bodies[i].gameObject);
                        }
                        continue;
                    }
                    var p = Point(r);
                    float angle = Number(r);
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
                        continue;
                    var b = x.bodies[i];
                    var pose = new Vector3(p.x, p.y, angle);
                    poses[i] = pose;
                    if (!b)
                    {
                        x.repair = true;
                        continue;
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
                        var freeze = phys.GetComponent<FreezeBehaviour>();
                        if (!freeze && (physFlags & 4) != 0)
                            phys.gameObject.AddComponent<FreezeBehaviour>();
                        else if (freeze && (physFlags & 4) == 0)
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
                x.first = false;
            }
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
                if (op == MapSync && Guest)
                {
                    HandleMapSync(r.ReadInt32(), r.ReadString(), r.ReadString());
                    return;
                }
                if (op == MapReady && Host)
                {
                    HandleMapReady(r.ReadInt32(), r.ReadString());
                    return;
                }
                if (!started || !InMap || (Host && !peerMapReady))
                    return;
                if (Host && op == DragSet)
                {
                    ReadGroup(r);
                    return;
                }
                if (Host && op == WeatherEdit)
                {
                    SetEnvironment(r);
                    return;
                }
                if (Host && (op == Arrange || op == Resize))
                {
                    ReceiveTargets(op, r);
                    return;
                }
                if (op == Edit && Host)
                {
                    ApplyEdit(r);
                    return;
                }
                if (op == Drive && Host)
                {
                    ApplyDrive(r);
                    return;
                }
                if (op == Cleared && Guest)
                {
                    RunClear((ActionId)r.ReadByte());
                    return;
                }
                if (op == Move)
                {
                    ReadPointer(r);
                    return;
                }
                if (Guest)
                {
                    if (op == Appearance)
                    {
                        ReadViews(r);
                        return;
                    }
                    if (op == State)
                    {
                        Apply(r);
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
                    if (op >= Shot && op <= Damage)
                    {
                        Weapon(op, r);
                        return;
                    }
                    int id = r.ReadInt32();
                    if (op == Remove)
                    {
                        if (intent == id)
                            intent = -1;
                        if (!items.TryGetValue(id, out var removed))
                            return;
                        var root = removed.root;
                        ids.Remove(root);
                        items.Remove(id);
                        if (root)
                            Erase(root);
                        return;
                    }
                    if (op != Spawn || items.ContainsKey(id) || items.Count >= 256)
                        throw new IOException();
                    clearingAll = false;
                    var a = Lookup(r.ReadString());
                    var pos = Point(r);
                    float sx = Number(r), sy = Number(r), angle = Number(r);
                    if (!a)
                        throw new IOException("Catalog mismatch");
                    var replica = Create(a, pos, false);
                    replica.transform.localScale = new Vector3(sx, sy, replica.transform.localScale.z);
                    replica.transform.rotation = Quaternion.Euler(0, 0, angle);
                    var item = Track(id, replica);
                    int sentBodyCount = r.ReadInt32();
                    if (item.bodies.Length != sentBodyCount)
                        Logger.LogWarning("PlayLink body count diff for " + a.name + ": local=" +
                                          item.bodies.Length + " host=" + sentBodyCount);
                    return;
                }
                if (op == Repair)
                {
                    if (items.TryGetValue(r.ReadInt32(), out var repaired))
                    {
                        Array.Clear(repaired.damage, 0, repaired.damage.Length);
                        foreach (var v in repaired.views)
                            v.ready = false;
                    }
                    return;
                }
                if (op == Connect || op == Paste || op == Cut)
                {
                    if (op == Connect)
                        BuildWire(r);
                    else if (op == Paste)
                        PasteSelected(r);
                    else
                        CutWire(r.ReadInt32());
                    return;
                }
                if (op == Spawn)
                {
                    if (items.Count >= 256)
                    {
                        Tell("Object limit reached");
                        return;
                    }
                    var asset = Lookup(r.ReadString());
                    var pos = Point(r);
                    bool flip = r.ReadBoolean();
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
                    FixedDragger();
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
            if (!link.Ready)
                return;
            try
            {
                if (!lobbyLinked)
                {
                    lobbyLinked = true;
                    friends = null;
                    keepAliveDue = Time.realtimeSinceStartup + 2f;
                    if (!InMap)
                        show = true;
                    if (Host)
                        SyncHostMap(true);
                }
                if (!started && Time.realtimeSinceStartup >= keepAliveDue)
                {
                    keepAliveDue = Time.realtimeSinceStartup + 2f;
                    Send(KeepAlive, _ => { });
                }
                if (Host)
                    SyncHostMap(false);
                else if (loadingMapId != null)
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
                else if (started)
                {
                    if (!InMap || Global.main != activeGlobal ||
                        MapLoaderBehaviour.CurrentMap.UniqueIdentity != activeMapId)
                    {
                        ResetMapSession();
                        activeGlobal = null;
                        show = true;
                        Send(MapReady, w =>
                        {
                            w.Write(0);
                            w.Write("");
                        });
                    }
                }
                for (int i = 0; i < 256 && link.Receive(out var frame); i++)
                {
                    if (frame == null || frame.Length == 0)
                        continue;
                    byte op = frame[0];
                    if (op == Spawn || op == Remove || op == State)
                    {
                        try
                        {
                            Incoming(frame);
                        }
                        catch (Exception e)
                        {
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
                            Incoming(frame);
                        }
                        catch (Exception e)
                        {
                            Logger.LogWarning("PlayLink skipped bad packet op=" + op + ": " + e.Message);
                        }
                    }
                }
                if (!started || !InMap || (Host && !peerMapReady))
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
                TickPointer();
                TickAudio();
                TickWallBlood();
                AnimatePointer();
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
                bool activeDrag = held >= 0;
                float interval = link.SteamCongested ? 1f / 30f
                               : (!link.Steam ? 1f / 120f : 1f / 65f);
                if (paused && !activeDrag && !fixedStepped && now < next + 0.05f)
                    return;
                fixedStepped = false;
                next = now + interval;
                try
                {
                    Scan();
                    WatchGuns();
                    SendViews();
                    WatchWounds();
                    Send(State, Snapshot, true);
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
        Vector2 scroll;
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
                link.OpenSteam(id, Application.version);
                pending = offer = null;
            }
            catch (Exception e)
            {
                End(e.Message);
            }
        }
    }
}

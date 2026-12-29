using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using HarmonyLib;

namespace PlayLink
{
    public sealed partial class Session
    {
        const byte Connect = 13, Cut = 14, Paste = 15, Notice = 16;
        internal const int MaxWorldWires = 2048, MaxWorldLinks = 1024, MaxWorldPins = 1024,
                           MaxWorldBelts = 512;
        // Keep indices 0..9 identical for NetworkLab compatibility.
        static readonly Type[] Tools = {
            typeof(CableWireTool),              // 0
            typeof(RigidWireTool),              // 1
            typeof(FixedCableTool),             // 2
            typeof(UseWireTool),                // 3
            typeof(EnergyWireTool),             // 4
            typeof(SpringWireTool),             // 5
            typeof(BlueUseWireTool),            // 6
            typeof(RedUseWireTool),             // 7
            typeof(BloodWireTool),              // 8
            typeof(CopperWireTool),             // 9
            typeof(SteelBindingTool),           // 10
            typeof(WoodenBindingTool),          // 11
            typeof(ChainWireTool),              // 12
            typeof(RopeTool),                   // 13
            typeof(WoodStrutTool),              // 14
            typeof(HeatPipeTool),               // 15
            typeof(BandageWireTool),            // 16
            typeof(StrongSpringWireTool),       // 17
            typeof(DestructibleSpringWireTool), // 18
            typeof(DestructibleUseWireTool),    // 19
            typeof(DestructibleBlueUseWireTool),// 20
            typeof(DestructibleRedUseWireTool), // 21
            typeof(PhaseLinkTool),              // 22
            typeof(ActivationLinkTool),         // 23
            typeof(PinTool),                    // 24
            typeof(WoodPinTool),                // 25
            typeof(SerpentineBeltTool),         // 26
#pragma warning disable 0612, 0618
            typeof(SliderTool)                  // 27
#pragma warning restore 0612, 0618
        };
        static readonly string[] Names = {
            "Cable",        "Rigid",          "Fixed",       "Activation",     "Power",
            "Spring",       "Blue",           "Red",         "Blood",          "Copper",
            "Steel Binding","Wood Binding",   "Chain",       "Rope",           "Wood Strut",
            "Heat Pipe",    "Bandage",        "Strong Spring","Destr. Spring", "Destr. Activation",
            "Destr. Blue",  "Destr. Red",     "Phase Link",  "Activation Link","Pin",
            "Wood Pin",     "Belt",           "Slider"
        };

        readonly Dictionary<int, LineRenderer> lines = new Dictionary<int, LineRenderer>();
        readonly Dictionary<int, WireBehaviour> wires = new Dictionary<int, WireBehaviour>();
        readonly List<WireBehaviour> found = new List<WireBehaviour>();

        sealed class LinkVisual
        {
            public LineRenderer line;
            public GameObject fromGo, toGo;
            public SpriteRenderer fromSr, toSr;
            public string spritePath;
        }
        readonly Dictionary<int, LineRenderer> deviceLines = new Dictionary<int, LineRenderer>();
        readonly Dictionary<int, LinkVisual> deviceVisuals = new Dictionary<int, LinkVisual>();
        readonly Dictionary<int, LinkDeviceBehaviour> deviceLinks = new Dictionary<int, LinkDeviceBehaviour>();
        readonly Dictionary<int, PathSample> devicePaths = new Dictionary<int, PathSample>();
        readonly List<LinkDeviceBehaviour> foundDevices = new List<LinkDeviceBehaviour>();

        sealed class PinVisual
        {
            public GameObject go;
            public SpriteRenderer sr;
            public Attachment attach;
            public string spritePath;
            public float rotZ;
            public bool invisible;
        }
        readonly Dictionary<int, PinVisual> pinVisuals = new Dictionary<int, PinVisual>();
        readonly Dictionary<int, PinBehaviour> pins = new Dictionary<int, PinBehaviour>();
        readonly List<PinBehaviour> foundPins = new List<PinBehaviour>();
        readonly Dictionary<string, Sprite> pinSprites = new Dictionary<string, Sprite>(StringComparer.Ordinal);

        sealed class BeltSample
        {
            public readonly Vector2[] vertices = new Vector2[64];
            public int samples;
            public bool invisible;
        }
        readonly Dictionary<int, LineRenderer> beltLines = new Dictionary<int, LineRenderer>();
        readonly Dictionary<int, BeltSample> beltPaths = new Dictionary<int, BeltSample>();
        readonly Dictionary<int, SerpentineBeltBehaviour> belts =
            new Dictionary<int, SerpentineBeltBehaviour>();
        readonly List<SerpentineBeltBehaviour> foundBelts = new List<SerpentineBeltBehaviour>();

        static readonly System.Reflection.FieldInfo
            linkLineField = AccessTools.Field(typeof(LinkDeviceBehaviour), "lineRenderer"),
            linkInitialMatField = AccessTools.Field(typeof(LinkDeviceBehaviour), "initialMaterial"),
            linkFromSrField = AccessTools.Field(typeof(LinkDeviceBehaviour), "fromSpriteRenderer"),
            linkToSrField = AccessTools.Field(typeof(LinkDeviceBehaviour), "toSpriteRenderer"),
            beltPositionsField = AccessTools.Field(typeof(SerpentineBeltBehaviour), "linePositionBuffer");
        static readonly int screenUiLayer = LayerMask.NameToLayer("ScreenUI");
        Material lineMaterial, deleteWireMat;
        LineRenderer preview;
        MaterialPropertyBlock previewProps;
        int previewMode = -2, hoveredWire;
        int mode = -1, startId = -1, startPart;
        Vector2 startAnchor, startWorldAnchor;
        float refresh;
        internal int WireCount => Host ? wires.Count : lines.Count;

        static bool IsFixedTool(Type t) => typeof(FixedWireTool).IsAssignableFrom(t);
        static bool IsSpringTool(Type t) => typeof(SpringJointWireTool).IsAssignableFrom(t);
#pragma warning disable 0612, 0618
        static bool IsSliderTool(Type t) => typeof(SliderTool).IsAssignableFrom(t);
        static readonly System.Reflection.FieldInfo
            sliderWireColorField = AccessTools.Field(typeof(SliderTool), "WireColor"),
            sliderWireMaterialField = AccessTools.Field(typeof(SliderTool), "WireMaterial"),
            sliderWireWidthField = AccessTools.Field(typeof(SliderTool), "WireWidth");
#pragma warning restore 0612, 0618
        static bool IsLinkDeviceTool(Type t) => typeof(LinkDeviceTool).IsAssignableFrom(t);
        static bool IsPinTool(Type t) => typeof(PinTool).IsAssignableFrom(t);
        static bool IsBeltTool(Type t) => typeof(SerpentineBeltTool).IsAssignableFrom(t);
        static bool IsBandageTool(Type t) => typeof(BandageWireTool).IsAssignableFrom(t);
        static bool RequiresSecondBody(Type t) =>
            IsLinkDeviceTool(t) || IsBeltTool(t) || typeof(UseWireTool).IsAssignableFrom(t) ||
            typeof(BloodWireTool).IsAssignableFrom(t);

        static string CleanMaterialName(Material m) => m ? m.name.Replace(" (Instance)", "") : "";
        static bool IsInvisibleToolViewOn() =>
            ToolWheelBehaviour.Instance && ToolWheelBehaviour.Instance.ToolVisibility == Visibility.Invisible;
        bool IsDetailLinkViewOn() =>
            (Global.main && Global.main.ShowLimbStatus) ||
            (mode >= 0 && mode < Tools.Length && IsLinkDeviceTool(Tools[mode]));
        Material DeleteWireMat()
        {
            if (Global.main && Global.main.DeleteWireMaterial)
                return Global.main.DeleteWireMaterial;
            if (!deleteWireMat)
                deleteWireMat = WireStyle("DeleteWire");
            return deleteWireMat;
        }

        LineRenderer NewLine(string name)
        {
            if (!lineMaterial)
                lineMaterial = new Material(Shader.Find("Sprites/Default"));
            var line = new GameObject(name).AddComponent<LineRenderer>();
            line.sharedMaterial = lineMaterial;
            line.useWorldSpace = true;
            line.sortingLayerName = "Top";
            line.sortingOrder = -2;
            line.numCapVertices = 3;
            return line;
        }

        Sprite ResolvePinSprite(string path, string fallback = "Sprites/Pin")
        {
            if (string.IsNullOrEmpty(path) || path.Length > 128)
                path = fallback;
            if (pinSprites.TryGetValue(path, out var s) && s)
                return s;
            s = Resources.Load<Sprite>(path);
            if (!s && path != fallback)
                s = Resources.Load<Sprite>(fallback);
            pinSprites[path] = s;
            return s;
        }

        void CollectWires()
        {
            if (Time.unscaledTime < refresh)
                return;
            refresh = Time.unscaledTime + .12f;
            wires.Clear();
            deviceLinks.Clear();
            pins.Clear();
            belts.Clear();
            foreach (var x in items.Values)
            {
                if (!x.root)
                    continue;
                if (wires.Count < MaxWorldWires)
                {
                    x.root.GetComponentsInChildren(false, found);
                    foreach (var wire in found)
                    {
                        if (!wire || !wire.lineRenderer || wire.lineRenderer.positionCount < 2)
                            continue;
                        wires[wire.GetInstanceID()] = wire;
                        if (wires.Count >= MaxWorldWires)
                            break;
                    }
                }
                if (deviceLinks.Count < MaxWorldLinks)
                {
                    x.root.GetComponentsInChildren(false, foundDevices);
                    foreach (var dev in foundDevices)
                    {
                        if (!dev || !dev.Other)
                            continue;
                        deviceLinks[dev.GetInstanceID()] = dev;
                        if (deviceLinks.Count >= MaxWorldLinks)
                            break;
                    }
                }
                if (pins.Count < MaxWorldPins)
                {
                    x.root.GetComponentsInChildren(false, foundPins);
                    foreach (var pin in foundPins)
                    {
                        if (!pin)
                            continue;
                        pins[pin.GetInstanceID()] = pin;
                        if (pins.Count >= MaxWorldPins)
                            break;
                    }
                }
                if (belts.Count < MaxWorldBelts)
                {
                    x.root.GetComponentsInChildren(false, foundBelts);
                    foreach (var belt in foundBelts)
                    {
                        if (!belt || !belt.Self || !belt.Other)
                            continue;
                        belts[belt.GetInstanceID()] = belt;
                        if (belts.Count >= MaxWorldBelts)
                            break;
                    }
                }
            }
            if (fixedWallEndpoints.Count > wires.Count + 16)
            {
                List<FixedJointWireBehaviour> stale = null;
                foreach (var fw in fixedWallEndpoints.Keys)
                    if (!fw)
                        (stale ?? (stale = new List<FixedJointWireBehaviour>())).Add(fw);
                if (stale != null)
                    for (int i = 0; i < stale.Count; i++)
                        fixedWallEndpoints.Remove(stale[i]);
            }
            int sig = unchecked(wires.Count * 1009 ^ deviceLinks.Count * 1013 ^
                                pins.Count * 1019 ^ belts.Count * 1021);
            foreach (var k in wires.Keys)
                sig = unchecked(sig * 397 ^ k);
            foreach (var k in deviceLinks.Keys)
                sig = unchecked(sig * 397 ^ k);
            foreach (var k in pins.Keys)
                sig = unchecked(sig * 397 ^ k);
            foreach (var k in belts.Keys)
                sig = unchecked(sig * 397 ^ k);
            if (sig != lastWireSignature)
            {
                lastWireSignature = sig;
                forceFullWires = true;
            }
        }

        // Send the attachment in body space. The sampled path preserves sag and shape,
        // but the joint endpoints must follow the poses actually drawn on the guest.
        struct Attachment
        {
            public int id, index;
            public Vector2 local;
            public Vector2 Resolve(Session session, Vector2 fallback)
            {
                return id != 0 && session.Body(id, index, out var b)
                           ? (Vector2)b.transform.TransformPoint(local)
                           : fallback;
            }
        }
        sealed class PathSample
        {
            public Attachment a, b;
            public readonly Vector2[] vertices = new Vector2[16];
            public int samples;
            public string style;
            public float pulse;
            public MaterialPropertyBlock block;
            public bool visible = true;
            public bool invisible;
        }
        readonly Dictionary<int, PathSample> paths = new Dictionary<int, PathSample>();
        readonly Dictionary<Rigidbody2D, Attachment> bodyRefs = new Dictionary<Rigidbody2D, Attachment>();
        readonly Dictionary<FixedJointWireBehaviour, Vector2> fixedWallEndpoints =
            new Dictionary<FixedJointWireBehaviour, Vector2>();
        bool forceFullWires = true;
        float nextWireSnapshotAt;
        int lastWireSignature;
        readonly List<KeyValuePair<int, WireBehaviour>> liveWireBuf =
            new List<KeyValuePair<int, WireBehaviour>>();
        readonly List<KeyValuePair<int, LinkDeviceBehaviour>> liveDeviceBuf =
            new List<KeyValuePair<int, LinkDeviceBehaviour>>();
        readonly List<KeyValuePair<int, PinBehaviour>> livePinBuf =
            new List<KeyValuePair<int, PinBehaviour>>();
        readonly List<KeyValuePair<int, SerpentineBeltBehaviour>> liveBeltBuf =
            new List<KeyValuePair<int, SerpentineBeltBehaviour>>();

        static void BeforeFixedWireUpdate(FixedJointWireBehaviour __instance)
        {
            if (!Online || IsReplica || !__instance || !__instance.untypedJoint ||
                __instance.untypedJoint.connectedBody)
                return;
            if (!Main.fixedWallEndpoints.TryGetValue(__instance, out Vector2 wallWorld))
            {
                Main.fixedWallEndpoints[__instance] =
                    __instance.transform.TransformPoint(__instance.localRenderEndpoint);
            }
            else
            {
                __instance.localRenderEndpoint = __instance.transform.InverseTransformPoint(wallWorld);
            }
        }

        static void AfterFixedWireFlip(FixedJointWireBehaviour __instance, Vector3 __0)
        {
            if (!Online || IsReplica || !__instance)
                return;
            if (Main.fixedWallEndpoints.TryGetValue(__instance, out Vector2 w))
            {
                w.x = __0.x - (w.x - __0.x);
                Main.fixedWallEndpoints[__instance] = w;
                __instance.localRenderEndpoint = __instance.transform.InverseTransformPoint(w);
            }
        }

        static void AfterWireDestroy(WireBehaviour __instance)
        {
            if (Main && __instance is FixedJointWireBehaviour fw)
                Main.fixedWallEndpoints.Remove(fw);
        }

        void WriteAttachment(BinaryWriter w, Rigidbody2D body, Vector2 local)
        {
            if (!body || !bodyRefs.TryGetValue(body, out var value))
            {
                w.Write(0);
                return;
            }
            w.Write(value.id);
            w.Write(value.index);
            Point(w, local);
        }
        static Attachment ReadAttachment(BinaryReader r)
        {
            int id = r.ReadInt32();
            return id == 0 ? default : new Attachment { id = id, index = r.ReadInt32(), local = Point(r) };
        }

        void RenderLineSet(Dictionary<int, LineRenderer> set, Dictionary<int, PathSample> sampleMap,
                           bool showGroup)
        {
            foreach (var pair in set)
            {
                var line = pair.Value;
                if (!line || !sampleMap.TryGetValue(pair.Key, out var path))
                    continue;
                bool visible = showGroup && path.visible;
                line.enabled = visible;
                if (!visible || line.positionCount < 2 || path.samples < 2)
                    continue;
                int last = line.positionCount - 1;
                int sampleLast = path.samples - 1;
                Vector2 a = path.a.Resolve(this, path.vertices[0]),
                        b = path.b.Resolve(this, path.vertices[sampleLast]);
                line.SetPosition(0, a);
                for (int j = 1; j < last; j++)
                {
                    float f = (float)j / last;
                    int lower = Math.Min((int)(f * sampleLast), sampleLast - 1);
                    var point =
                        Vector2.Lerp(path.vertices[lower], path.vertices[lower + 1], f * sampleLast - lower);
                    line.SetPosition(
                        j, point + Vector2.Lerp(a - path.vertices[0], b - path.vertices[sampleLast], f));
                }
                line.SetPosition(last, b);
            }
        }

        void ApplyHoverVisual(int key, bool hovered)
        {
            if (key == 0)
                return;
            if (lines.TryGetValue(key, out var line) && line && paths.TryGetValue(key, out var path))
            {
                line.sharedMaterial = hovered ? DeleteWireMat() : WireStyle(path.style);
                line.gameObject.layer = hovered ? screenUiLayer : 0;
                return;
            }
            if (deviceVisuals.TryGetValue(key, out var lv) && lv.line &&
                devicePaths.TryGetValue(key, out var dpath))
            {
                lv.line.sharedMaterial = hovered ? DeleteWireMat() : WireStyle(dpath.style);
                lv.line.gameObject.layer = hovered ? screenUiLayer : 0;
                Color tint = hovered ? Color.red : Color.white;
                if (lv.fromSr)
                {
                    lv.fromSr.color = tint;
                    lv.fromGo.layer = hovered ? screenUiLayer : 0;
                }
                if (lv.toSr)
                {
                    lv.toSr.color = tint;
                    lv.toGo.layer = hovered ? screenUiLayer : 0;
                }
                return;
            }
            if (pinVisuals.TryGetValue(key, out var pv) && pv.sr)
            {
                if (hovered)
                {
                    pv.sr.sharedMaterial = DeleteWireMat();
                    pv.go.layer = screenUiLayer;
                }
                else
                {
                    pv.sr.sharedMaterial = lineMaterial;
                    pv.go.layer = 0;
                }
                return;
            }
            if (beltLines.TryGetValue(key, out var belt) && belt)
            {
                belt.sharedMaterial = hovered ? DeleteWireMat() : ResolveBeltMaterial();
                belt.gameObject.layer = hovered ? screenUiLayer : 0;
            }
        }

        Material ResolveBeltMaterial()
        {
            if (!beltMaterial)
            {
                var prefab = Resources.Load<GameObject>("Prefabs/SerpentineBelt");
                var lr = prefab ? prefab.GetComponent<LineRenderer>() : null;
                beltMaterial = lr && lr.sharedMaterial ? lr.sharedMaterial : WireStyle("Wire");
            }
            return beltMaterial ? beltMaterial : lineMaterial;
        }
        Material beltMaterial;

        int FindHoverWire(Vector2 point)
        {
            if (Global.main.GetPausedMenu() || Global.ActiveUiBlock || DialogBox.IsAnyDialogboxOpen ||
                !UserPreferenceManager.Current.ShowOutlines)
                return 0;
            float best = 0.25f;
            int key = 0;
            CheckLineSetTight(lines, point, false, ref best, ref key);
            CheckLineSetTight(deviceLines, point, false, ref best, ref key);
            CheckLineSetTight(beltLines, point, true, ref best, ref key);
            foreach (var pair in pinVisuals)
            {
                var pv = pair.Value;
                if (!pv.go || !pv.sr || !pv.sr.enabled)
                    continue;
                float dist = Vector2.Distance(point, pv.go.transform.position);
                if (dist <= 0.08f && dist < best)
                {
                    key = pair.Key;
                    best = dist;
                }
            }
            return key;
        }

        static void CheckLineSetTight(Dictionary<int, LineRenderer> set, Vector2 point, bool loop,
                                      ref float best, ref int key)
        {
            foreach (var pair in set)
            {
                var line = pair.Value;
                if (!line || !line.enabled || line.positionCount < 2)
                    continue;
                float threshold = Mathf.Max(0.06f, line.widthMultiplier + 0.02f);
                int count = line.positionCount;
                int segments = loop ? count : count - 1;
                for (int i = 0; i < segments; i++)
                {
                    Vector2 a = line.GetPosition(i);
                    Vector2 b = line.GetPosition((i + 1) % count);
                    Vector2 delta = b - a;
                    float dist = Vector2.Distance(
                        point, a + delta * Mathf.Clamp01(Vector2.Dot(point - a, delta) /
                                                         Mathf.Max(.000001f, delta.sqrMagnitude)));
                    if (dist <= threshold && dist < best)
                    {
                        key = pair.Key;
                        best = dist;
                    }
                }
            }
        }

        void RenderWires()
        {
            bool showInvisible = IsInvisibleToolViewOn();
            bool showDetail = IsDetailLinkViewOn();

            foreach (var pair in paths)
                pair.Value.visible = !pair.Value.invisible || showInvisible;
            RenderLineSet(lines, paths, true);

            RenderLineSet(deviceLines, devicePaths, showDetail);
            foreach (var pair in deviceVisuals)
            {
                var lv = pair.Value;
                if (!devicePaths.TryGetValue(pair.Key, out var path))
                    continue;
                if (lv.fromGo && lv.fromSr)
                {
                    lv.fromGo.SetActive(showDetail);
                    if (showDetail)
                    {
                        if (path.a.id != 0 && Body(path.a.id, path.a.index, out var bodyA))
                        {
                            lv.fromGo.transform.SetPositionAndRotation(
                                bodyA.transform.TransformPoint(path.a.local), bodyA.transform.rotation);
                            lv.fromGo.transform.localScale = bodyA.transform.lossyScale;
                        }
                        else
                        {
                            lv.fromGo.transform.SetPositionAndRotation(path.vertices[0], Quaternion.identity);
                            lv.fromGo.transform.localScale = Vector3.one;
                        }
                    }
                }
                if (lv.toGo && lv.toSr)
                {
                    lv.toGo.SetActive(showDetail);
                    if (showDetail)
                    {
                        Vector2 fallbackB = path.vertices[Math.Max(0, path.samples - 1)];
                        if (path.b.id != 0 && Body(path.b.id, path.b.index, out var bodyB))
                        {
                            lv.toGo.transform.SetPositionAndRotation(
                                bodyB.transform.TransformPoint(path.b.local), bodyB.transform.rotation);
                            lv.toGo.transform.localScale = bodyB.transform.lossyScale;
                        }
                        else
                        {
                            lv.toGo.transform.SetPositionAndRotation(fallbackB, Quaternion.identity);
                            lv.toGo.transform.localScale = Vector3.one;
                        }
                    }
                }
            }

            foreach (var pair in pinVisuals)
            {
                var pv = pair.Value;
                if (!pv.go || !pv.sr)
                    continue;
                if ((!pv.invisible || showInvisible) && pv.attach.id != 0 &&
                    Body(pv.attach.id, pv.attach.index, out var pinBody))
                {
                    pv.go.SetActive(true);
                    pv.sr.enabled = true;
                    pv.go.transform.SetPositionAndRotation(pinBody.transform.TransformPoint(pv.attach.local),
                                                           pinBody.transform.rotation);
                }
                else
                {
                    pv.go.SetActive(false);
                }
            }

            foreach (var pair in beltLines)
            {
                var line = pair.Value;
                if (!line || !beltPaths.TryGetValue(pair.Key, out var bp))
                    continue;
                bool visible = (!bp.invisible || showInvisible) && bp.samples >= 3;
                line.enabled = visible;
            }

            int nextHover = FindHoverWire(Global.main.MousePosition);
            if (nextHover != hoveredWire)
            {
                ApplyHoverVisual(hoveredWire, false);
                hoveredWire = nextHover;
                ApplyHoverVisual(hoveredWire, true);
            }
        }

        readonly Dictionary<string, Material> styles = new Dictionary<string, Material>();
        MaterialPropertyBlock wireProperties;
        Material WireStyle(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 64 ||
                name.Any(c => !char.IsLetterOrDigit(c) && c != ' ' && c != '_' && c != '-'))
                return lineMaterial;
            if (!styles.TryGetValue(name, out var mat) && styles.Count < 64)
                styles[name] = mat = Resources.Load<Material>("Materials/" + name);
            return mat ? mat : lineMaterial;
        }
        void WriteStyle(BinaryWriter w, WireBehaviour wire, LineRenderer line)
        {
            string name = CleanMaterialName(wire.WireMaterial);
            if (name.Length == 0 || name == "DeleteWire")
                name = string.IsNullOrEmpty(wire.WireMaterialName) ? "" : wire.WireMaterialName;
            if (name.Length == 0 || name == "DeleteWire")
                name = CleanMaterialName(line.sharedMaterial);
            if (name == "DeleteWire")
                name = "";
            if (wire is SpringCableBehaviour && name.Length == 0)
                name = "SpringCable";
            w.Write(name);
            w.Write((byte)line.textureMode);
            w.Write((byte)Math.Min(12, line.numCapVertices));
            w.Write((byte)Math.Min(128, line.positionCount));

            var logic = wire as UseWireBehaviour;
            var pipe = wire as HeatPipeBehaviour;
            var blood = wire as BloodWireBehaviour;
            byte flags = 0;
            if (wire.Invisible)
                flags |= 1;
            if (logic)
                flags |= 2;
            if (pipe)
                flags |= 4;
            if (blood)
                flags |= 8;
            w.Write(flags);
            if ((flags & (2 | 4 | 8)) == 0)
                return;
            if (wireProperties == null)
                wireProperties = new MaterialPropertyBlock();
            line.GetPropertyBlock(wireProperties);
            if (logic)
            {
                // Preserve HDR glow values (e.g. 11f on green/blue/red logic wires).
                w.Write(Finite(logic.Color.r, 20f));
                w.Write(Finite(logic.Color.g, 20f));
                w.Write(Finite(logic.Color.b, 20f));
                w.Write(Finite(wireProperties.GetFloat("_Timestamp"), 1e9f));
            }
            if (pipe)
                w.Write(Mathf.Clamp01(Finite(wireProperties.GetFloat("_Progress"), 1f)));
            if (blood)
            {
                w.Write(Mathf.Clamp(Finite(wireProperties.GetFloat("_Flow"), 1f), -1f, 1f));
                Color bc = wireProperties.GetColor("_BloodColor");
                w.Write(Finite(bc.r, 2f));
                w.Write(Finite(bc.g, 2f));
                w.Write(Finite(bc.b, 2f));
                w.Write(Finite(bc.a, 2f));
            }
        }
        void ReadStyle(BinaryReader r, LineRenderer line, PathSample path, int samples, bool isHovered)
        {
            string name = r.ReadString();
            int texture = r.ReadByte(), caps = r.ReadByte(), segments = r.ReadByte();
            byte flags = r.ReadByte();
            path.invisible = (flags & 1) != 0;
            if (path.style != name)
            {
                line.sharedMaterial = isHovered ? DeleteWireMat() : WireStyle(name);
                line.alignment = LineAlignment.TransformZ;
                line.SetPropertyBlock(null);
                path.block = null;
                path.style = name;
            }
            line.textureMode = (LineTextureMode)Math.Min(texture, 3);
            line.numCapVertices = Math.Min(12, caps);
            line.positionCount = line.textureMode == LineTextureMode.RepeatPerSegment
                                     ? Mathf.Clamp(segments, samples, 128)
                                     : samples;
            if ((flags & (2 | 4 | 8)) == 0)
                return;
            if (path.block == null)
                path.block = new MaterialPropertyBlock();
            if ((flags & 2) != 0)
            {
                path.block.SetColor("_GlowColour",
                                    new Color(Number(r, 20f), Number(r, 20f), Number(r, 20f)));
                float stamp = Number(r, 1e9f);
                if (stamp > 0 && stamp != path.pulse)
                    path.block.SetFloat("_Timestamp", Time.timeSinceLevelLoad);
                path.pulse = stamp;
            }
            if ((flags & 4) != 0)
                path.block.SetFloat("_Progress", Mathf.Clamp01(Number(r, 1f)));
            if ((flags & 8) != 0)
            {
                path.block.SetFloat("_Flow", Mathf.Clamp(Number(r, 1f), -1f, 1f));
                path.block.SetColor("_BloodColor",
                                    new Color(Number(r, 2f), Number(r, 2f), Number(r, 2f), Number(r, 2f)));
            }
            line.SetPropertyBlock(path.block);
        }

        void RebuildBodyRefs()
        {
            bodyRefs.Clear();
            foreach (var item in items)
                for (int i = 0; i < item.Value.bodies.Length; i++)
                {
                    var body = item.Value.bodies[i];
                    if (body)
                        bodyRefs[body] = new Attachment { id = item.Key, index = i };
                }
        }

        void WriteWires(BinaryWriter w, bool forceInclude = false, bool deferClear = false)
        {
            CollectWires();
            bool hasAny = wires.Count > 0 || deviceLinks.Count > 0 || pins.Count > 0 || belts.Count > 0;
            bool sendFull = forceInclude || forceFullWires || sendOverridePeer > 0 ||
                            (hasAny && Time.unscaledTime >= nextWireSnapshotAt);
            if (!sendFull)
            {
                w.Write(false);
                return;
            }
            w.Write(true);
            if (!deferClear && sendOverridePeer <= 0)
            {
                forceFullWires = false;
                float wireInterval = (lastDeltaChangedItems == 0 && belts.Count == 0)
                                         ? 0.25f
                                         : (wires.Count > 24 ? 0.10f : 0.06f);
                nextWireSnapshotAt = Time.unscaledTime + wireInterval;
            }
            liveWireBuf.Clear();
            foreach (var p in wires)
                if (p.Value && p.Value.lineRenderer && p.Value.lineRenderer.positionCount >= 2)
                    liveWireBuf.Add(p);
            liveDeviceBuf.Clear();
            foreach (var p in deviceLinks)
                if (p.Value && p.Value.Other)
                    liveDeviceBuf.Add(p);
            livePinBuf.Clear();
            foreach (var p in pins)
                if (p.Value)
                    livePinBuf.Add(p);
            liveBeltBuf.Clear();
            foreach (var p in belts)
                if (p.Value && p.Value.Self && p.Value.Other && p.Value.LineRenderer &&
                    p.Value.LineRenderer.positionCount >= 3)
                    liveBeltBuf.Add(p);

            if (liveWireBuf.Count > 0 || liveDeviceBuf.Count > 0 || livePinBuf.Count > 0)
                RebuildBodyRefs();

            // 1. WireBehaviour entries
            w.Write(liveWireBuf.Count);
            for (int wi = 0; wi < liveWireBuf.Count; wi++)
            {
                var p = liveWireBuf[wi];
                var line = p.Value.lineRenderer;
                w.Write(p.Key);
                int n = Math.Min(line.positionCount, 8);
                w.Write((byte)n);
                Color32 color = line.startColor;
                WriteStyle(w, p.Value, line);
                w.Write(line.sortingLayerID);
                w.Write((short)line.sortingOrder);
                w.Write(color.r);
                w.Write(color.g);
                w.Write(color.b);
                w.Write(color.a);
                w.Write(Finite(line.widthMultiplier, 2f));
                var joint = p.Value.untypedJoint;
                bool fixedWall = false;
                Vector2 fixedWallWorld = Vector2.zero;
                if (joint)
                {
                    WriteAttachment(w, joint.attachedRigidbody, joint.anchor);
                    if (p.Value is FixedJointWireBehaviour fixedWire)
                    {
                        if (joint.connectedBody)
                        {
                            WriteAttachment(w, joint.connectedBody, fixedWire.localRenderEndpoint);
                        }
                        else
                        {
                            fixedWall = true;
                            if (!fixedWallEndpoints.TryGetValue(fixedWire, out fixedWallWorld))
                            {
                                fixedWallWorld =
                                    fixedWire.transform.TransformPoint(fixedWire.localRenderEndpoint);
                                fixedWallEndpoints[fixedWire] = fixedWallWorld;
                            }
                            else
                            {
                                fixedWire.localRenderEndpoint =
                                    fixedWire.transform.InverseTransformPoint(fixedWallWorld);
                            }
                            WriteAttachment(w, null, Vector2.zero);
                        }
                    }
                    else
                    {
                        WriteAttachment(w, joint.connectedBody, joint.connectedAnchor);
                    }
                }
                else
                {
                    w.Write(0);
                    w.Write(0);
                }
                if (fixedWall && joint.attachedRigidbody)
                {
                    Vector2 worldA = joint.attachedRigidbody.transform.TransformPoint(joint.anchor);
                    for (int i = 0; i < n; i++)
                        Point(w, Vector2.Lerp(worldA, fixedWallWorld, n > 1 ? (float)i / (n - 1) : 1f));
                }
                else
                {
                    for (int i = 0; i < n; i++)
                    {
                        var v = line.GetPosition(i * (line.positionCount - 1) / (n - 1));
                        Point(w, line.useWorldSpace ? v : line.transform.TransformPoint(v));
                    }
                }
            }

            // 2. LinkDeviceBehaviour entries (PhaseLink, ActivationLink)
            w.Write(liveDeviceBuf.Count);
            for (int di = 0; di < liveDeviceBuf.Count; di++)
            {
                var p = liveDeviceBuf[di];
                var dev = p.Value;
                var line = linkLineField?.GetValue(dev) as LineRenderer;
                var initialMat = linkInitialMatField?.GetValue(dev) as Material;
                var fromSr = linkFromSrField?.GetValue(dev) as SpriteRenderer;
                var toSr = linkToSrField?.GetValue(dev) as SpriteRenderer;
                byte linkKind = dev is PhaseLinkBehaviour        ? (byte)1
                                : dev is ActivationLinkBehaviour ? (byte)2
                                                                 : (byte)0;
                w.Write(p.Key);
                w.Write(linkKind);
                string matName = CleanMaterialName(initialMat);
                if (matName.Length == 0 || matName == "DeleteWire")
                    matName = CleanMaterialName(line ? line.sharedMaterial : null);
                if (matName.Length == 0 || matName == "DeleteWire")
                    matName = linkKind == 1 ? "PhaseLink" : linkKind == 2 ? "ActivationLink" : "";
                w.Write(matName);
                w.Write(line ? line.sortingLayerID : 0);
                w.Write((short)(line ? line.sortingOrder : 0));
                Color32 color = line ? (Color32)line.startColor
                                     : (linkKind == 2 ? (Color32)Color.green : (Color32)Color.white);
                w.Write(color.r);
                w.Write(color.g);
                w.Write(color.b);
                w.Write(color.a);
                float defaultWidth = linkKind == 1 ? 0.08f : 0.06f;
                w.Write(Finite(line ? line.widthMultiplier : defaultWidth, 2f));
                string spritePath = linkKind == 1 ? "Sprites/PhaseLink"
                                    : linkKind == 2 ? "Sprites/ActivationLink"
                                                    : "";
                w.Write(spritePath);
                var bodySrA = dev.GetComponent<SpriteRenderer>();
                var bodySrB = dev.Other.GetComponent<SpriteRenderer>();
                w.Write(fromSr ? fromSr.sortingLayerID : (bodySrA ? bodySrA.sortingLayerID : 0));
                w.Write((short)(fromSr ? fromSr.sortingOrder : (bodySrA ? bodySrA.sortingOrder + 1 : 1)));
                w.Write(toSr ? toSr.sortingLayerID : (bodySrB ? bodySrB.sortingLayerID : 0));
                w.Write((short)(toSr ? toSr.sortingOrder : (bodySrB ? bodySrB.sortingOrder + 1 : 1)));
                float pulse = 0f;
                if (linkKind == 2 && line)
                {
                    if (wireProperties == null)
                        wireProperties = new MaterialPropertyBlock();
                    line.GetPropertyBlock(wireProperties);
                    pulse = Finite(wireProperties.GetFloat("_Timestamp"), 1e9f);
                }
                w.Write(pulse);
                var bodyA = dev.GetComponent<Rigidbody2D>();
                var bodyB = dev.Other.GetComponent<Rigidbody2D>();
                WriteAttachment(w, bodyA, dev.LocalOffset);
                WriteAttachment(w, bodyB, dev.OtherLocalOffset);
                Vector2 worldA = dev.transform.TransformPoint(dev.LocalOffset);
                Vector2 worldB = dev.Other.transform.TransformPoint(dev.OtherLocalOffset);
                Point(w, worldA);
                Point(w, worldB);
            }

            // 3. PinBehaviour entries (Pin, WoodPin)
            w.Write(livePinBuf.Count);
            for (int pi = 0; pi < livePinBuf.Count; pi++)
            {
                var p = livePinBuf[pi];
                var pin = p.Value;
                w.Write(p.Key);
                var body = pin.GetComponent<Rigidbody2D>();
                WriteAttachment(w, body, pin.LocalAnchor);
                w.Write(string.IsNullOrEmpty(pin.PinSpritePath) ? "Sprites/Pin" : pin.PinSpritePath);
                var sr = pin.SpriteRenderer;
                w.Write(sr ? sr.sortingLayerID : 0);
                w.Write((short)(sr ? sr.sortingOrder : 10));
                w.Write(pin.Invisible);
                w.Write(Finite(pin.SpriteChild ? pin.SpriteChild.eulerAngles.z : 0f, 3600f));
                Vector3 ls = pin.SpriteChild ? pin.SpriteChild.lossyScale : Vector3.one;
                w.Write(Finite(ls.x, 10f));
                w.Write(Finite(ls.y, 10f));
            }

            // 4. SerpentineBeltBehaviour entries
            w.Write(liveBeltBuf.Count);
            for (int bi = 0; bi < liveBeltBuf.Count; bi++)
            {
                var p = liveBeltBuf[bi];
                var belt = p.Value;
                var line = belt.LineRenderer;
                w.Write(p.Key);
                w.Write(belt.Invisible);
                w.Write(line.sortingLayerID);
                w.Write((short)line.sortingOrder);
                Color32 color = line.startColor;
                w.Write(color.r);
                w.Write(color.g);
                w.Write(color.b);
                w.Write(color.a);
                w.Write(Finite(line.widthMultiplier, 2f));
                int srcCount = line.positionCount;
                int n = Math.Min(srcCount, 64);
                w.Write((byte)n);
                var buf = beltPositionsField?.GetValue(belt) as Vector3[];
                for (int i = 0; i < n; i++)
                {
                    int idx = i * srcCount / n;
                    Vector3 v = (buf != null && idx < buf.Length) ? buf[idx] : line.GetPosition(idx);
                    Point(w, line.useWorldSpace ? v : line.transform.TransformPoint(v));
                }
            }
        }

        bool ReadWires(BinaryReader r)
        {
            if (!r.ReadBoolean())
                return false;
            // 1. WireBehaviour entries
            var stale = new HashSet<int>(lines.Keys);
            int count = r.ReadInt32();
            if (count < 0 || count > MaxWorldWires)
                throw new IOException();
            for (int i = 0; i < count; i++)
            {
                int id = r.ReadInt32(), n = r.ReadByte();
                if (n < 2 || n > 16)
                    throw new IOException();
                if (!lines.TryGetValue(id, out var line))
                    lines[id] = line = NewLine("Remote wire");
                stale.Remove(id);
                if (!paths.TryGetValue(id, out var path))
                    paths[id] = path = new PathSample();
                path.samples = n;
                ReadStyle(r, line, path, n, id == hoveredWire);
                int layer = r.ReadInt32();
                if (SortingLayer.IsValid(layer))
                    line.sortingLayerID = layer;
                line.sortingOrder = r.ReadInt16();
                line.startColor = line.endColor =
                    new Color32(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte());
                line.widthMultiplier = Mathf.Clamp(Number(r), .015f, 2);
                path.a = ReadAttachment(r);
                path.b = ReadAttachment(r);
                for (int j = 0; j < n; j++)
                    path.vertices[j] = Point(r);
            }
            foreach (int id in stale)
            {
                if (hoveredWire == id)
                    hoveredWire = 0;
                if (lines[id])
                    Destroy(lines[id].gameObject);
                lines.Remove(id);
                paths.Remove(id);
            }

            if (r.BaseStream.Position >= r.BaseStream.Length)
                return true;

            // 2. LinkDeviceBehaviour entries (PhaseLink, ActivationLink)
            var staleDev = new HashSet<int>(deviceLines.Keys);
            int devCount = r.ReadInt32();
            if (devCount < 0 || devCount > MaxWorldLinks)
                throw new IOException();
            for (int i = 0; i < devCount; i++)
            {
                int id = r.ReadInt32();
                byte linkKind = r.ReadByte();
                string matName = r.ReadString();
                int layer = r.ReadInt32();
                short order = r.ReadInt16();
                var color = new Color32(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte());
                float width = Mathf.Clamp(Number(r), .01f, 2f);
                string spritePath = r.ReadString();
                int fromLayer = r.ReadInt32();
                short fromOrder = r.ReadInt16();
                int toLayer = r.ReadInt32();
                short toOrder = r.ReadInt16();
                float pulse = Number(r, 1e9f);
                var attachA = ReadAttachment(r);
                var attachB = ReadAttachment(r);
                var worldA = Point(r);
                var worldB = Point(r);
                if (!deviceVisuals.TryGetValue(id, out var lv))
                {
                    var line = NewLine("Remote link");
                    // Match PPG LinkDeviceBehaviour.Start() defaults.
                    line.numCapVertices = 0;
                    line.textureMode = LineTextureMode.Stretch;
                    line.alignment = LineAlignment.View;
                    line.positionCount = 2;
                    var fromGo = new GameObject("Remote link source");
                    var fromSr = fromGo.AddComponent<SpriteRenderer>();
                    var toGo = new GameObject("Remote link target");
                    var toSr = toGo.AddComponent<SpriteRenderer>();
                    lv = new LinkVisual { line = line, fromGo = fromGo, fromSr = fromSr, toGo = toGo,
                                          toSr = toSr };
                    deviceVisuals[id] = lv;
                    deviceLines[id] = line;
                }
                staleDev.Remove(id);
                if (!devicePaths.TryGetValue(id, out var path))
                    devicePaths[id] = path = new PathSample();
                path.visible = true;
                path.samples = 2;
                if (path.style != matName)
                {
                    lv.line.sharedMaterial = id == hoveredWire ? DeleteWireMat() : WireStyle(matName);
                    lv.line.alignment = LineAlignment.View;
                    lv.line.SetPropertyBlock(null);
                    path.block = null;
                    path.style = matName;
                }
                if (SortingLayer.IsValid(layer))
                    lv.line.sortingLayerID = layer;
                lv.line.sortingOrder = order;
                lv.line.startColor = lv.line.endColor = color;
                lv.line.widthMultiplier = width;
                lv.line.numCapVertices = 0;
                lv.line.textureMode = LineTextureMode.Stretch;
                lv.line.positionCount = 2;
                if (linkKind == 2)
                {
                    if (path.block == null)
                        path.block = new MaterialPropertyBlock();
                    if (pulse > 0 && pulse != path.pulse)
                        path.block.SetFloat("_Timestamp", Time.timeSinceLevelLoad);
                    path.pulse = pulse;
                    lv.line.SetPropertyBlock(path.block);
                }
                if (lv.spritePath != spritePath)
                {
                    lv.spritePath = spritePath;
                    Sprite sp = string.IsNullOrEmpty(spritePath)
                                    ? null
                                    : ResolvePinSprite(spritePath, spritePath);
                    if (lv.fromSr)
                        lv.fromSr.sprite = sp;
                    if (lv.toSr)
                        lv.toSr.sprite = sp;
                }
                if (lv.fromSr)
                {
                    if (SortingLayer.IsValid(fromLayer))
                        lv.fromSr.sortingLayerID = fromLayer;
                    lv.fromSr.sortingOrder = fromOrder;
                }
                if (lv.toSr)
                {
                    if (SortingLayer.IsValid(toLayer))
                        lv.toSr.sortingLayerID = toLayer;
                    lv.toSr.sortingOrder = toOrder;
                }
                path.a = attachA;
                path.b = attachB;
                path.vertices[0] = worldA;
                path.vertices[1] = worldB;
            }
            foreach (int id in staleDev)
            {
                if (hoveredWire == id)
                    hoveredWire = 0;
                if (deviceVisuals.TryGetValue(id, out var lv))
                {
                    if (lv.line)
                        Destroy(lv.line.gameObject);
                    if (lv.fromGo)
                        Destroy(lv.fromGo);
                    if (lv.toGo)
                        Destroy(lv.toGo);
                    deviceVisuals.Remove(id);
                }
                else if (deviceLines[id])
                    Destroy(deviceLines[id].gameObject);
                deviceLines.Remove(id);
                devicePaths.Remove(id);
            }

            if (r.BaseStream.Position >= r.BaseStream.Length)
                return true;

            // 3. PinBehaviour entries
            var stalePins = new HashSet<int>(pinVisuals.Keys);
            int pinCount = r.ReadInt32();
            if (pinCount < 0 || pinCount > MaxWorldPins)
                throw new IOException();
            for (int i = 0; i < pinCount; i++)
            {
                int id = r.ReadInt32();
                var attach = ReadAttachment(r);
                string spritePath = r.ReadString();
                int layer = r.ReadInt32();
                short order = r.ReadInt16();
                bool invisible = r.ReadBoolean();
                float rotZ = Number(r, 3600f);
                float sx = Mathf.Clamp(Number(r, 10f), -10f, 10f);
                float sy = Mathf.Clamp(Number(r, 10f), -10f, 10f);
                if (!pinVisuals.TryGetValue(id, out var pv))
                {
                    var go = new GameObject("Remote pin");
                    var sr = go.AddComponent<SpriteRenderer>();
                    if (!lineMaterial)
                        lineMaterial = new Material(Shader.Find("Sprites/Default"));
                    sr.sharedMaterial = lineMaterial;
                    pv = new PinVisual { go = go, sr = sr };
                    pinVisuals[id] = pv;
                }
                stalePins.Remove(id);
                pv.attach = attach;
                pv.invisible = invisible;
                pv.rotZ = rotZ;
                if (pv.spritePath != spritePath)
                {
                    pv.spritePath = spritePath;
                    pv.sr.sprite = ResolvePinSprite(spritePath);
                }
                if (SortingLayer.IsValid(layer))
                    pv.sr.sortingLayerID = layer;
                pv.sr.sortingOrder = order;
                if (Mathf.Abs(sx) > 0.001f && Mathf.Abs(sy) > 0.001f)
                    pv.go.transform.localScale = new Vector3(sx, sy, 1f);
            }
            foreach (int id in stalePins)
            {
                if (hoveredWire == id)
                    hoveredWire = 0;
                if (pinVisuals[id].go)
                    Destroy(pinVisuals[id].go);
                pinVisuals.Remove(id);
            }

            if (r.BaseStream.Position >= r.BaseStream.Length)
                return true;

            // 4. SerpentineBeltBehaviour entries
            var staleBelts = new HashSet<int>(beltLines.Keys);
            int beltCount = r.ReadInt32();
            if (beltCount < 0 || beltCount > MaxWorldBelts)
                throw new IOException();
            for (int i = 0; i < beltCount; i++)
            {
                int id = r.ReadInt32();
                bool invisible = r.ReadBoolean();
                int layer = r.ReadInt32();
                short order = r.ReadInt16();
                var color = new Color32(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte());
                float width = Mathf.Clamp(Number(r), .01f, 2f);
                int n = r.ReadByte();
                if (n < 3 || n > 64)
                    throw new IOException();
                if (!beltLines.TryGetValue(id, out var line))
                {
                    line = NewLine("Remote belt");
                    line.sharedMaterial = ResolveBeltMaterial();
                    line.loop = true;
                    beltLines[id] = line;
                }
                staleBelts.Remove(id);
                if (!beltPaths.TryGetValue(id, out var bp))
                    beltPaths[id] = bp = new BeltSample();
                bp.invisible = invisible;
                bp.samples = n;
                if (id != hoveredWire)
                    line.sharedMaterial = ResolveBeltMaterial();
                line.loop = true;
                if (SortingLayer.IsValid(layer))
                    line.sortingLayerID = layer;
                line.sortingOrder = order;
                line.startColor = line.endColor = color;
                line.widthMultiplier = width;
                line.positionCount = n;
                for (int j = 0; j < n; j++)
                {
                    var v = Point(r);
                    bp.vertices[j] = v;
                    line.SetPosition(j, v);
                }
            }
            foreach (int id in staleBelts)
            {
                if (hoveredWire == id)
                    hoveredWire = 0;
                if (beltLines[id])
                    Destroy(beltLines[id].gameObject);
                beltLines.Remove(id);
                beltPaths.Remove(id);
            }
            return true;
        }

        internal void RequestWire(int type, int a, int ai, Vector2 anchor, int b, int bi, Vector2 other)
        {
            Send(Connect, w =>
                          {
                              w.Write(type);
                              w.Write(a);
                              w.Write(ai);
                              Point(w, anchor);
                              w.Write(b);
                              w.Write(bi);
                              Point(w, other);
                          });
        }
        bool Body(int id, int index, out Rigidbody2D body)
        {
            body = null;
            if (!items.TryGetValue(id, out var x) || index < 0 || index >= x.bodies.Length)
                return false;
            body = x.bodies[index];
            return body;
        }
        void BuildWire(BinaryReader r)
        {
            int kind = r.ReadInt32(), a = r.ReadInt32(), ai = r.ReadInt32();
            var anchor = Point(r);
            int b = r.ReadInt32(), bi = r.ReadInt32();
            var end = Point(r);
            if (kind < 0 || kind >= Tools.Length || !Body(a, ai, out var from) || anchor.magnitude > 50)
                return;
            Type toolType = Tools[kind];
            if (IsPinTool(toolType))
            {
                if (pins.Count >= MaxWorldPins)
                    return;
                AttachPin(toolType, from, anchor);
                return;
            }
            if (IsLinkDeviceTool(toolType))
            {
                if (deviceLinks.Count >= MaxWorldLinks || b == -1 || !Body(b, bi, out var target) || target == from ||
                    end.magnitude > 50)
                    return;
                AttachLinkDevice(toolType, from, anchor, target, end);
                return;
            }
            if (IsBeltTool(toolType))
            {
                if (belts.Count >= MaxWorldBelts || b == -1 || !Body(b, bi, out var target) || target == from)
                    return;
                AttachBelt(from, target);
                return;
            }
            if (wires.Count >= MaxWorldWires)
                return;
            Rigidbody2D to = null;
            if (b != -1 && (!Body(b, bi, out to) || (to == from && !IsBandageTool(toolType)) ||
                            end.magnitude > 50))
                return;
            if (!to && RequiresSecondBody(toolType))
                return;
            Attach(kind, from, anchor, to, end);
        }

        void AttachBelt(Rigidbody2D from, Rigidbody2D to)
        {
            var physA = from.GetComponent<PhysicalBehaviour>();
            var physB = to.GetComponent<PhysicalBehaviour>();
            if (!physA || !physB)
                return;
            try
            {
                var belt = physA.gameObject.AddComponent<SerpentineBeltBehaviour>();
                belt.Invisible = ToolWheelBehaviour.Instance &&
                                 ToolWheelBehaviour.Instance.ToolVisibility == Visibility.Invisible;
                belt.Self = physA;
                belt.Other = physB;
                UndoControllerBehaviour.RegisterAction(new ObjectCreationAction(belt, "mechanical belt"));
                refresh = 0;
                forceFullWires = true;
            }
            catch (Exception e)
            {
                Logger.LogWarning(e);
                Tell("Belt creation failed");
            }
        }

        void AttachPin(Type toolType, Rigidbody2D from, Vector2 anchor)
        {
            var physA = from.GetComponent<PhysicalBehaviour>();
            if (!physA)
                return;
            var toolObject = new GameObject("PlayLink pin tool");
            try
            {
                var tool = (PinTool)toolObject.AddComponent(toolType);
                Vector2 worldPos = from.transform.TransformPoint(anchor);
                PhysicalBehaviour physB = null;
                var hits = Physics2D.OverlapPointAll(worldPos);
                for (int i = 0; i < hits.Length; i++)
                {
                    var h = hits[i];
                    if (!h || !h.attachedRigidbody || h.attachedRigidbody == from)
                        continue;
                    var candidate = h.attachedRigidbody.GetComponent<PhysicalBehaviour>();
                    if (candidate && candidate.Selectable && !candidate.isDisintegrated &&
                        !candidate.gameObject.HasComponent<Optout>())
                    {
                        physB = candidate;
                        break;
                    }
                }
                float breakThreshold =
                    (float)AccessTools.Method(toolType, "GetBreakingThreshold").Invoke(tool, null);
                tool.CreatePin(anchor, physA, physB, breakThreshold);
                refresh = 0;
                forceFullWires = true;
            }
            catch (Exception e)
            {
                Logger.LogWarning(e);
                Tell("Pin placement failed");
            }
            finally
            {
                Destroy(toolObject);
            }
        }

        void AttachLinkDevice(Type toolType, Rigidbody2D from, Vector2 anchor, Rigidbody2D to, Vector2 end)
        {
            var physA = from.GetComponent<PhysicalBehaviour>();
            var physB = to.GetComponent<PhysicalBehaviour>();
            if (!physA || !physB)
                return;
            var toolObject = new GameObject("PlayLink link tool");
            try
            {
                var tool = toolObject.AddComponent(toolType);
                var method = AccessTools.Method(toolType, "OnLinkCreate");
                method.Invoke(tool, new object[] { anchor, end, physA, physB });
                refresh = 0;
                forceFullWires = true;
            }
            catch (Exception e)
            {
                Logger.LogWarning(e);
                Tell("Link creation failed");
            }
            finally
            {
                Destroy(toolObject);
            }
        }

        void Attach(int kind, Rigidbody2D from, Vector2 anchor, Rigidbody2D to, Vector2 end,
                    float distance = 0, float strength = 2)
        {
            var toolType = Tools[kind];
            var toolObject = new GameObject("PlayLink wire tool");
            AnchoredJoint2D joint = null;
            try
            {
                var tool = toolObject.AddComponent(toolType);
                bool isFixed = IsFixedTool(toolType);
                bool isSpring = IsSpringTool(toolType);
                bool isSlider = IsSliderTool(toolType);
                if (isFixed)
                    joint = from.gameObject.AddComponent<FixedJoint2D>();
                else if (isSpring)
                    joint = from.gameObject.AddComponent<SpringJoint2D>();
                else if (isSlider)
                    joint = from.gameObject.AddComponent<SliderJoint2D>();
                else
                    joint = from.gameObject.AddComponent<DistanceJoint2D>();

                Vector2 world = to ? (Vector2)to.transform.TransformPoint(end) : end;
                float length = Vector2.Distance(from.transform.TransformPoint(anchor), world);

                joint.anchor = anchor;
                joint.enableCollision = true;
                if (isFixed)
                {
                    // Exact match to PPG FixedWireTool.OnDeselect: auto-configure connectedAnchor
                    // for both body-to-body and body-to-world FixedJoint2Ds so Box2D locks the
                    // current offset instead of yanking the object onto `end`, and so
                    // FixedJointWireBehaviour.OnChangePause can re-bake after paused drags.
                    joint.autoConfigureConnectedAnchor = true;
                    joint.connectedBody = to;
                }
                else
                {
                    joint.autoConfigureConnectedAnchor = false;
                    joint.connectedBody = to;
                    joint.connectedAnchor = end;
                }

                if (joint is DistanceJoint2D d)
                {
                    if (distance > 0)
                    {
                        d.autoConfigureDistance = false;
                        d.distance = Mathf.Clamp(distance, .001f, 128);
                    }
                    else
                    {
                        d.autoConfigureDistance = true;
                    }
                    d.maxDistanceOnly = true;
                }
                if (joint is SpringJoint2D s)
                {
                    s.autoConfigureDistance = false;
                    s.distance = length;
                    s.frequency = 3;
                }
                if (joint is SliderJoint2D slider)
                {
                    slider.autoConfigureAngle = true;
                    slider.useLimits = false;
                    sliderWireColorField?.SetValue(tool, Color.white);
                    if (sliderWireMaterialField != null && !(sliderWireMaterialField.GetValue(tool) as Material))
                        sliderWireMaterialField.SetValue(tool, Resources.Load<Material>("Materials/SlidePiston"));
                    sliderWireWidthField?.SetValue(tool, 0.1f);
                }
                var method = AccessTools.Method(toolType, "OnJointCreate");
                method.Invoke(tool, isFixed ? new object[] { joint, world } : new object[] { joint });
                if (isFixed && !to)
                {
                    var addedFixed = from.GetComponents<FixedJointWireBehaviour>();
                    for (int i = 0; i < addedFixed.Length; i++)
                        if (addedFixed[i] && addedFixed[i].untypedJoint == joint)
                        {
                            fixedWallEndpoints[addedFixed[i]] = world;
                            break;
                        }
                }
                if (isSpring && distance > 0 && joint is SpringJoint2D spring)
                {
                    spring.distance = Mathf.Clamp(distance, .001f, 128);
                    var cables = from.GetComponents<SpringCableBehaviour>();
                    foreach (var cable in cables)
                        if (cable.typedJoint == spring)
                            cable.SpringStrength = Mathf.Clamp(strength, 0, 100);
                }
                refresh = 0;
                forceFullWires = true;
            }
            catch (Exception e)
            {
                if (joint)
                    Destroy(joint);
                Logger.LogWarning(e);
                Tell("Wire creation failed");
            }
            finally
            {
                Destroy(toolObject);
            }
        }

        static void CheckLineSet(Dictionary<int, LineRenderer> set, Vector2 point, bool loop, ref float best,
                                 ref int key)
        {
            foreach (var pair in set)
            {
                var line = pair.Value;
                if (!line || !line.enabled || line.positionCount < 2)
                    continue;
                int count = line.positionCount;
                int segments = loop ? count : count - 1;
                for (int i = 0; i < segments; i++)
                {
                    Vector2 a = line.GetPosition(i),
                            delta = (Vector2)line.GetPosition((i + 1) % count) - a;
                    float dist = Vector2.Distance(
                        point, a + delta * Mathf.Clamp01(Vector2.Dot(point - a, delta) /
                                                         Mathf.Max(.000001f, delta.sqrMagnitude)));
                    if (dist < best)
                    {
                        key = pair.Key;
                        best = dist;
                    }
                }
            }
        }

        internal int FindWireAt(Vector2 point, float maxDist = .3f)
        {
            float best = maxDist;
            int key = 0;
            CheckLineSet(lines, point, false, ref best, ref key);
            CheckLineSet(deviceLines, point, false, ref best, ref key);
            CheckLineSet(beltLines, point, true, ref best, ref key);
            foreach (var pair in pinVisuals)
            {
                var pv = pair.Value;
                if (!pv.go || !pv.go.activeSelf)
                    continue;
                float dist = Vector2.Distance(point, pv.go.transform.position);
                if (dist < best)
                {
                    key = pair.Key;
                    best = dist;
                }
            }
            return key;
        }
        internal void CutAt(Vector2 point)
        {
            int key = FindWireAt(point);
            if (key != 0)
                Send(Cut, w => w.Write(key));
        }
        internal void CutWire(int id)
        {
            if (wires.TryGetValue(id, out var wire) && wire)
            {
                wire.OnUserDelete();
                Destroy(wire);
                wires.Remove(id);
                refresh = 0;
                forceFullWires = true;
                return;
            }
            if (deviceLinks.TryGetValue(id, out var dev) && dev)
            {
                dev.OnUserDelete();
                Destroy(dev);
                deviceLinks.Remove(id);
                refresh = 0;
                forceFullWires = true;
                return;
            }
            if (pins.TryGetValue(id, out var pin) && pin)
            {
                pin.OnUserDelete();
                Destroy(pin);
                pins.Remove(id);
                refresh = 0;
                forceFullWires = true;
                return;
            }
            if (belts.TryGetValue(id, out var belt) && belt)
            {
                belt.OnUserDelete();
                Destroy(belt);
                belts.Remove(id);
                refresh = 0;
                forceFullWires = true;
            }
        }

        void ConfigurePreview(int toolMode)
        {
            string matName = "Cable";
            float width = 0.05f;
            Color color = Color.white;
            LineTextureMode texMode = LineTextureMode.Tile;
            int caps = 6, order = 2;
            bool hasGlow = false, isBlood = false;
            Color glow = Color.white;
            switch (toolMode)
            {
            case 0:
                matName = "Cable";
                break;
            case 1:
                matName = "RigidWire";
                width = 0.08f;
                break;
            case 2:
                matName = "FixedCable";
                width = 0.06f;
                break;
            case 3:
                matName = "LogicWire";
                hasGlow = true;
                glow = new Color(1f, 11f, 0f);
                break;
            case 4:
                matName = "Wire";
                color = new Color(0f, 0f, 0.03f);
                break;
            case 5:
                matName = "SpringCable";
                width = 0.2f;
                texMode = LineTextureMode.Stretch;
                caps = 0;
                break;
            case 6:
                matName = "LogicWire";
                hasGlow = true;
                glow = new Color(0f, 1f, 11f);
                break;
            case 7:
                matName = "LogicWire";
                hasGlow = true;
                glow = new Color(11f, 1f, 0f);
                break;
            case 8:
                matName = "BloodWire";
                isBlood = true;
                break;
            case 9:
                matName = "CopperWire";
                break;
            case 10:
                matName = "SteelBinding";
                width = 0.1f;
                break;
            case 11:
                matName = "WoodenBinding";
                width = 0.1f;
                break;
            case 12:
                matName = "ChainWire";
                width = 0.1f;
                break;
            case 13:
                matName = "Rope";
                break;
            case 14:
                matName = "WoodStrut";
                width = 0.08f;
                caps = 0;
                break;
            case 15:
                matName = "HeatPipe";
                width = 0.1f;
                break;
            case 16:
                matName = "BandageWire";
                width = 0.07f;
                caps = 0;
                order = 3;
                break;
            case 17:
                matName = "StrongSpringCable";
                width = 0.2f;
                texMode = LineTextureMode.Stretch;
                caps = 0;
                break;
            case 18:
                matName = "DestructibleSpringCable";
                width = 0.2f;
                texMode = LineTextureMode.Stretch;
                caps = 0;
                break;
            case 19:
                matName = "DestructibleLogicWire";
                hasGlow = true;
                glow = new Color(1f, 11f, 0f);
                break;
            case 20:
                matName = "DestructibleLogicWire";
                hasGlow = true;
                glow = new Color(0f, 1f, 11f);
                break;
            case 21:
                matName = "DestructibleLogicWire";
                hasGlow = true;
                glow = new Color(11f, 1f, 0f);
                break;
            case 22:
                matName = "PhaseLink";
                width = 0.08f;
                break;
            case 23:
                matName = "ActivationLink";
                width = 0.06f;
                color = Color.green;
                break;
            case 26:
                matName = "Wire";
                width = 0.03f;
                color = SerpentineBeltTool.WireColor;
                break;
            case 27:
                matName = "SlidePiston";
                width = 0.1f;
                texMode = LineTextureMode.Stretch;
                caps = 0;
                break;
            }
            preview.sharedMaterial = WireStyle(matName);
            preview.startColor = preview.endColor = color;
            preview.widthMultiplier = width;
            preview.textureMode = texMode;
            preview.numCapVertices = caps;
            preview.sortingLayerName = "Top";
            preview.sortingOrder = order;
            preview.alignment = LineAlignment.TransformZ;
            if (hasGlow || isBlood)
            {
                if (previewProps == null)
                    previewProps = new MaterialPropertyBlock();
                previewProps.Clear();
                if (hasGlow)
                    previewProps.SetColor("_GlowColour", glow);
                if (isBlood)
                    previewProps.SetFloat("_Flow", 0f);
                preview.SetPropertyBlock(previewProps);
            }
            else
            {
                preview.SetPropertyBlock(null);
            }
        }

        void WirePreview()
        {
            Rigidbody2D from = null;
            bool worldStart = startId == -2;
            if (!started || !Guest || mode < 0 || mode >= Tools.Length || IsPinTool(Tools[mode]) || blocked ||
                !InputSystem.Held("drag") || (!worldStart && !Body(startId, startPart, out from)))
            {
                if (preview)
                    preview.enabled = false;
                return;
            }
            if (!preview)
            {
                preview = NewLine("Wire preview");
                preview.positionCount = 2;
                previewMode = -2;
            }
            if (previewMode != mode)
            {
                previewMode = mode;
                ConfigurePreview(mode);
            }
            preview.enabled = true;
            Vector2 startWorld = worldStart ? startWorldAnchor : (Vector2)from.transform.TransformPoint(startAnchor);
            Vector2 endWorld =
                WireSnapController.GetTransformedWorldEndPoint(Global.main.MousePosition, startWorld);
            preview.SetPosition(0, startWorld);
            preview.SetPosition(1, endWorld);
        }
        void WireInput(Vector2 mouse, int id, int index)
        {
            if (InputSystem.Down("delete"))
            {
                CutAt(mouse);
                return;
            }
            if (mode >= 0 && mode < Tools.Length && IsPinTool(Tools[mode]))
            {
                if (InputSystem.Down("drag") && Body(id, index, out var pinBody))
                {
                    Vector2 pinAnchor = pinBody.transform.InverseTransformPoint(mouse);
                    RequestWire(mode, id, index, pinAnchor, -1, -1, Vector2.zero);
                }
                return;
            }
            if (InputSystem.Down("drag"))
            {
                if (Body(id, index, out var a))
                {
                    startId = id;
                    startPart = index;
                    startAnchor = a.transform.InverseTransformPoint(mouse);
                }
                else if (!RequiresSecondBody(Tools[mode]))
                {
                    startId = -2;
                    startPart = -1;
                    startWorldAnchor = mouse;
                }
            }
            if (InputSystem.Up("drag") && startId != -1)
            {
                if (startId == -2)
                {
                    Vector2 endWorld = WireSnapController.GetTransformedWorldEndPoint(mouse, startWorldAnchor);
                    if (id < 0)
                        Identify(Pick(endWorld), out id, out index);
                    if (Body(id, index, out var target))
                    {
                        Vector2 endAnchor = target.transform.InverseTransformPoint(endWorld);
                        RequestWire(mode, id, index, endAnchor, -1, -1, startWorldAnchor);
                    }
                    startId = -1;
                    return;
                }
                Vector2 endWorld2 = mouse;
                if (Body(startId, startPart, out var startBody))
                    endWorld2 = WireSnapController.GetTransformedWorldEndPoint(
                        mouse, startBody.transform.TransformPoint(startAnchor));
                if (id < 0)
                    Identify(Pick(endWorld2), out id, out index);
                Vector2 end =
                    Body(id, index, out var b) ? (Vector2)b.transform.InverseTransformPoint(endWorld2)
                                               : endWorld2;
                RequestWire(mode, startId, startPart, startAnchor, id, index, end);
                startId = -1;
            }
        }
        void Tell(string text)
        {
            Send(Notice, w => w.Write(text));
        }
        void ClearExtras()
        {
            if (preview)
                Destroy(preview.gameObject);
            previewMode = -2;
            previewProps = null;
            hoveredWire = 0;
            foreach (var x in items.Values)
                Disarm(x);
            foreach (var line in lines.Values)
                if (line)
                    Destroy(line.gameObject);
            foreach (var lv in deviceVisuals.Values)
            {
                if (lv.line)
                    Destroy(lv.line.gameObject);
                if (lv.fromGo)
                    Destroy(lv.fromGo);
                if (lv.toGo)
                    Destroy(lv.toGo);
            }
            foreach (var pv in pinVisuals.Values)
                if (pv.go)
                    Destroy(pv.go);
            foreach (var line in beltLines.Values)
                if (line)
                    Destroy(line.gameObject);
            if (Guest)
                foreach (var m in missiles.Values)
                    if (m)
                        Destroy(m);
            missiles.Clear();
            missileBorn.Clear();
            missileIds.Clear();
            wires.Clear();
            lines.Clear();
            paths.Clear();
            deviceLinks.Clear();
            deviceVisuals.Clear();
            deviceLines.Clear();
            devicePaths.Clear();
            pins.Clear();
            pinVisuals.Clear();
            pinSprites.Clear();
            belts.Clear();
            beltLines.Clear();
            beltPaths.Clear();
            bodyRefs.Clear();
            fixedWallEndpoints.Clear();
            liveWireBuf.Clear();
            liveDeviceBuf.Clear();
            livePinBuf.Clear();
            liveBeltBuf.Clear();
            forceFullWires = true;
            nextWireSnapshotAt = 0f;
            lastWireSignature = 0;
            hits.Clear();
            resizingBodies.Clear();
            contextWire = 0;
            shots = impacts = 0;
            mode = startId = -1;
            refresh = nextAuto = repeatAt = woundsDue = 0;
        }
    }
}

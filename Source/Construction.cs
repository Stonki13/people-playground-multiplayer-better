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
            typeof(WoodPinTool)                 // 25
        };
        static readonly string[] Names = {
            "Cable",        "Rigid",          "Fixed",       "Activation",     "Power",
            "Spring",       "Blue",           "Red",         "Blood",          "Copper",
            "Steel Binding","Wood Binding",   "Chain",       "Rope",           "Wood Strut",
            "Heat Pipe",    "Bandage",        "Strong Spring","Destr. Spring", "Destr. Activation",
            "Destr. Blue",  "Destr. Red",     "Phase Link",  "Activation Link","Pin",
            "Wood Pin"
        };

        readonly Dictionary<int, LineRenderer> lines = new Dictionary<int, LineRenderer>();
        readonly Dictionary<int, WireBehaviour> wires = new Dictionary<int, WireBehaviour>();
        readonly List<WireBehaviour> found = new List<WireBehaviour>();

        readonly Dictionary<int, LineRenderer> deviceLines = new Dictionary<int, LineRenderer>();
        readonly Dictionary<int, LinkDeviceBehaviour> deviceLinks = new Dictionary<int, LinkDeviceBehaviour>();
        readonly Dictionary<int, PathSample> devicePaths = new Dictionary<int, PathSample>();
        readonly List<LinkDeviceBehaviour> foundDevices = new List<LinkDeviceBehaviour>();

        sealed class PinVisual
        {
            public GameObject go;
            public SpriteRenderer sr;
            public Attachment attach;
            public string spritePath;
        }
        readonly Dictionary<int, PinVisual> pinVisuals = new Dictionary<int, PinVisual>();
        readonly Dictionary<int, PinBehaviour> pins = new Dictionary<int, PinBehaviour>();
        readonly List<PinBehaviour> foundPins = new List<PinBehaviour>();
        readonly Dictionary<string, Sprite> pinSprites = new Dictionary<string, Sprite>(StringComparer.Ordinal);

        static readonly System.Reflection.FieldInfo
            linkLineField = AccessTools.Field(typeof(LinkDeviceBehaviour), "lineRenderer");
        Material lineMaterial;
        LineRenderer preview;
        int mode = -1, startId = -1, startPart;
        Vector2 startAnchor;
        float refresh;
        internal int WireCount => Host ? wires.Count : lines.Count;

        static bool IsFixedTool(Type t) => typeof(FixedWireTool).IsAssignableFrom(t);
        static bool IsSpringTool(Type t) => typeof(SpringJointWireTool).IsAssignableFrom(t);
        static bool IsLinkDeviceTool(Type t) => typeof(LinkDeviceTool).IsAssignableFrom(t);
        static bool IsPinTool(Type t) => typeof(PinTool).IsAssignableFrom(t);
        static bool RequiresSecondBody(Type t) =>
            IsLinkDeviceTool(t) || typeof(UseWireTool).IsAssignableFrom(t) ||
            typeof(EnergyWireTool).IsAssignableFrom(t) || typeof(BloodWireTool).IsAssignableFrom(t) ||
            typeof(CopperWireTool).IsAssignableFrom(t) || typeof(HeatPipeTool).IsAssignableFrom(t);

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

        Sprite ResolvePinSprite(string path)
        {
            if (string.IsNullOrEmpty(path))
                path = "Sprites/Pin";
            if (path.Length > 128)
                path = "Sprites/Pin";
            if (pinSprites.TryGetValue(path, out var s) && s)
                return s;
            s = Resources.Load<Sprite>(path);
            if (!s && path != "Sprites/Pin")
                s = Resources.Load<Sprite>("Sprites/Pin");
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
            foreach (var x in items.Values)
            {
                if (!x.root)
                    continue;
                if (wires.Count < 512)
                {
                    x.root.GetComponentsInChildren(false, found);
                    foreach (var wire in found)
                    {
                        if (!wire || !wire.lineRenderer || !wire.lineRenderer.enabled)
                            continue;
                        wires[wire.GetInstanceID()] = wire;
                        if (wires.Count >= 512)
                            break;
                    }
                }
                if (deviceLinks.Count < 256)
                {
                    x.root.GetComponentsInChildren(false, foundDevices);
                    foreach (var dev in foundDevices)
                    {
                        if (!dev || !dev.Other)
                            continue;
                        deviceLinks[dev.GetInstanceID()] = dev;
                        if (deviceLinks.Count >= 256)
                            break;
                    }
                }
                if (pins.Count < 256)
                {
                    x.root.GetComponentsInChildren(false, foundPins);
                    foreach (var pin in foundPins)
                    {
                        if (!pin)
                            continue;
                        pins[pin.GetInstanceID()] = pin;
                        if (pins.Count >= 256)
                            break;
                    }
                }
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
        }
        readonly Dictionary<int, PathSample> paths = new Dictionary<int, PathSample>();
        readonly Dictionary<Rigidbody2D, Attachment> bodyRefs = new Dictionary<Rigidbody2D, Attachment>();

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

        void RenderLineSet(Dictionary<int, LineRenderer> set, Dictionary<int, PathSample> sampleMap)
        {
            foreach (var pair in set)
            {
                var line = pair.Value;
                if (!line || !sampleMap.TryGetValue(pair.Key, out var path))
                    continue;
                line.enabled = path.visible;
                if (!path.visible || line.positionCount < 2 || path.samples < 2)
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

        void RenderWires()
        {
            RenderLineSet(lines, paths);
            RenderLineSet(deviceLines, devicePaths);
            foreach (var pair in pinVisuals)
            {
                var pv = pair.Value;
                if (!pv.go || !pv.sr)
                    continue;
                if (pv.attach.id != 0 && Body(pv.attach.id, pv.attach.index, out var b))
                {
                    pv.go.SetActive(true);
                    pv.go.transform.position = b.transform.TransformPoint(pv.attach.local);
                }
                else
                {
                    pv.go.SetActive(false);
                }
            }
        }

        readonly Dictionary<string, Material> styles = new Dictionary<string, Material>();
        MaterialPropertyBlock wireProperties;
        Material WireStyle(string name)
        {
            if (name.Length == 0 || name.Length > 64 ||
                name.Any(c => !char.IsLetterOrDigit(c) && c != ' ' && c != '_' && c != '-'))
                return lineMaterial;
            if (!styles.TryGetValue(name, out var mat) && styles.Count < 64)
                styles[name] = mat = Resources.Load<Material>("Materials/" + name);
            return mat ? mat : lineMaterial;
        }
        void WriteStyle(BinaryWriter w, WireBehaviour wire, LineRenderer line)
        {
            string name = line.sharedMaterial ? line.sharedMaterial.name.Replace(" (Instance)", "") : "";
            if (wire is SpringCableBehaviour && name.Length == 0)
                name = "SpringCable";
            w.Write(name);
            w.Write((byte)line.textureMode);
            w.Write((byte)Math.Min(12, line.numCapVertices));
            w.Write((byte)Math.Min(128, line.positionCount));
            var logic = wire as UseWireBehaviour;
            w.Write((bool)logic);
            if (!logic)
                return;
            w.Write(Finite(logic.Color.r, 2f));
            w.Write(Finite(logic.Color.g, 2f));
            w.Write(Finite(logic.Color.b, 2f));
            if (wireProperties == null)
                wireProperties = new MaterialPropertyBlock();
            line.GetPropertyBlock(wireProperties);
            w.Write(Finite(wireProperties.GetFloat("_Timestamp"), 1e9f));
        }
        void ReadStyle(BinaryReader r, LineRenderer line, PathSample path, int samples)
        {
            string name = r.ReadString();
            int texture = r.ReadByte(), caps = r.ReadByte(), segments = r.ReadByte();
            if (path.style != name)
            {
                line.sharedMaterial = WireStyle(name);
                line.alignment = LineAlignment.TransformZ;
                line.SetPropertyBlock(null);
                path.style = name;
            }
            line.textureMode = (LineTextureMode)Math.Min(texture, 3);
            line.numCapVertices = Math.Min(12, caps);
            line.positionCount = line.textureMode == LineTextureMode.RepeatPerSegment
                                     ? Mathf.Clamp(segments, samples, 128)
                                     : samples;
            if (!r.ReadBoolean())
                return;
            if (path.block == null)
                path.block = new MaterialPropertyBlock();
            path.block.SetColor("_GlowColour", new Color(Number(r), Number(r), Number(r)));
            float stamp = Number(r, 1e9f);
            if (stamp > 0 && stamp != path.pulse)
                path.block.SetFloat("_Timestamp", Time.timeSinceLevelLoad);
            path.pulse = stamp;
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

        void WriteWires(BinaryWriter w)
        {
            CollectWires();
            var live = wires
                           .Where(p => p.Value && p.Value.lineRenderer && p.Value.lineRenderer.enabled &&
                                       p.Value.lineRenderer.positionCount >= 2)
                           .ToArray();
            var liveDevices = deviceLinks
                                  .Where(p => p.Value && p.Value.Other)
                                  .ToArray();
            var livePins = pins.Where(p => p.Value).ToArray();

            if (live.Length > 0 || liveDevices.Length > 0 || livePins.Length > 0)
                RebuildBodyRefs();

            // 1. WireBehaviour entries
            w.Write(live.Length);
            foreach (var p in live)
            {
                var line = p.Value.lineRenderer;
                w.Write(p.Key);
                int n = Math.Min(line.positionCount, 16);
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
                if (joint)
                {
                    WriteAttachment(w, joint.attachedRigidbody, joint.anchor);
                    if (p.Value is FixedJointWireBehaviour fixedWire)
                        WriteAttachment(w,
                                        joint.connectedBody ? joint.connectedBody : joint.attachedRigidbody,
                                        fixedWire.localRenderEndpoint);
                    else
                        WriteAttachment(w, joint.connectedBody, joint.connectedAnchor);
                }
                else
                {
                    w.Write(0);
                    w.Write(0);
                }
                for (int i = 0; i < n; i++)
                {
                    var v = line.GetPosition(i * (line.positionCount - 1) / (n - 1));
                    Point(w, line.useWorldSpace ? v : line.transform.TransformPoint(v));
                }
            }

            // 2. LinkDeviceBehaviour entries (PhaseLink, ActivationLink)
            w.Write(liveDevices.Length);
            foreach (var p in liveDevices)
            {
                var dev = p.Value;
                var line = linkLineField?.GetValue(dev) as LineRenderer;
                w.Write(p.Key);
                bool visible = line && line.enabled && line.positionCount >= 2;
                w.Write(visible);
                string matName = line && line.sharedMaterial
                                     ? line.sharedMaterial.name.Replace(" (Instance)", "")
                                     : "";
                w.Write(matName);
                w.Write(line ? line.sortingLayerID : 0);
                w.Write((short)(line ? line.sortingOrder : 0));
                Color32 color = line ? (Color32)line.startColor : new Color32(255, 255, 255, 255);
                w.Write(color.r);
                w.Write(color.g);
                w.Write(color.b);
                w.Write(color.a);
                w.Write(Finite(line ? line.widthMultiplier : 0.05f, 2f));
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
            w.Write(livePins.Length);
            foreach (var p in livePins)
            {
                var pin = p.Value;
                w.Write(p.Key);
                var body = pin.GetComponent<Rigidbody2D>();
                WriteAttachment(w, body, pin.LocalAnchor);
                w.Write(string.IsNullOrEmpty(pin.PinSpritePath) ? "Sprites/Pin" : pin.PinSpritePath);
                var sr = pin.SpriteRenderer;
                w.Write(sr ? sr.sortingLayerID : 0);
                w.Write((short)(sr ? sr.sortingOrder : 10));
                w.Write(sr ? sr.enabled : true);
                Vector3 ls = pin.SpriteChild ? pin.SpriteChild.lossyScale : Vector3.one;
                w.Write(Finite(ls.x, 10f));
                w.Write(Finite(ls.y, 10f));
            }
        }

        void ReadWires(BinaryReader r)
        {
            // 1. WireBehaviour entries
            var stale = new HashSet<int>(lines.Keys);
            int count = r.ReadInt32();
            if (count < 0 || count > 512)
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
                path.visible = true;
                ReadStyle(r, line, path, n);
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
                if (lines[id])
                    Destroy(lines[id].gameObject);
                lines.Remove(id);
                paths.Remove(id);
            }

            if (r.BaseStream.Position >= r.BaseStream.Length)
                return;

            // 2. LinkDeviceBehaviour entries
            var staleDev = new HashSet<int>(deviceLines.Keys);
            int devCount = r.ReadInt32();
            if (devCount < 0 || devCount > 256)
                throw new IOException();
            for (int i = 0; i < devCount; i++)
            {
                int id = r.ReadInt32();
                bool visible = r.ReadBoolean();
                string matName = r.ReadString();
                int layer = r.ReadInt32();
                short order = r.ReadInt16();
                var color = new Color32(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte());
                float width = Mathf.Clamp(Number(r), .01f, 2f);
                var attachA = ReadAttachment(r);
                var attachB = ReadAttachment(r);
                var worldA = Point(r);
                var worldB = Point(r);
                if (!deviceLines.TryGetValue(id, out var line))
                {
                    line = NewLine("Remote link");
                    line.positionCount = 2;
                    deviceLines[id] = line;
                }
                staleDev.Remove(id);
                if (!devicePaths.TryGetValue(id, out var path))
                    devicePaths[id] = path = new PathSample();
                path.visible = visible;
                path.samples = 2;
                if (path.style != matName)
                {
                    line.sharedMaterial = WireStyle(matName);
                    path.style = matName;
                }
                if (SortingLayer.IsValid(layer))
                    line.sortingLayerID = layer;
                line.sortingOrder = order;
                line.startColor = line.endColor = color;
                line.widthMultiplier = width;
                line.positionCount = 2;
                path.a = attachA;
                path.b = attachB;
                path.vertices[0] = worldA;
                path.vertices[1] = worldB;
            }
            foreach (int id in staleDev)
            {
                if (deviceLines[id])
                    Destroy(deviceLines[id].gameObject);
                deviceLines.Remove(id);
                devicePaths.Remove(id);
            }

            if (r.BaseStream.Position >= r.BaseStream.Length)
                return;

            // 3. PinBehaviour entries
            var stalePins = new HashSet<int>(pinVisuals.Keys);
            int pinCount = r.ReadInt32();
            if (pinCount < 0 || pinCount > 256)
                throw new IOException();
            for (int i = 0; i < pinCount; i++)
            {
                int id = r.ReadInt32();
                var attach = ReadAttachment(r);
                string spritePath = r.ReadString();
                int layer = r.ReadInt32();
                short order = r.ReadInt16();
                bool enabled = r.ReadBoolean();
                float sx = Mathf.Clamp(Number(r, 10f), -10f, 10f);
                float sy = Mathf.Clamp(Number(r, 10f), -10f, 10f);
                if (!pinVisuals.TryGetValue(id, out var pv))
                {
                    var go = new GameObject("Remote pin");
                    var sr = go.AddComponent<SpriteRenderer>();
                    pv = new PinVisual { go = go, sr = sr };
                    pinVisuals[id] = pv;
                }
                stalePins.Remove(id);
                pv.attach = attach;
                if (pv.spritePath != spritePath)
                {
                    pv.spritePath = spritePath;
                    pv.sr.sprite = ResolvePinSprite(spritePath);
                }
                if (SortingLayer.IsValid(layer))
                    pv.sr.sortingLayerID = layer;
                pv.sr.sortingOrder = order;
                pv.sr.enabled = enabled;
                if (Mathf.Abs(sx) > 0.001f && Mathf.Abs(sy) > 0.001f)
                    pv.go.transform.localScale = new Vector3(sx, sy, 1f);
            }
            foreach (int id in stalePins)
            {
                if (pinVisuals[id].go)
                    Destroy(pinVisuals[id].go);
                pinVisuals.Remove(id);
            }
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
                if (pins.Count >= 256)
                    return;
                AttachPin(toolType, from, anchor);
                return;
            }
            if (IsLinkDeviceTool(toolType))
            {
                if (deviceLinks.Count >= 256 || b == -1 || !Body(b, bi, out var target) || target == from ||
                    end.magnitude > 50)
                    return;
                AttachLinkDevice(toolType, from, anchor, target, end);
                return;
            }
            if (wires.Count >= 512)
                return;
            Rigidbody2D to = null;
            if (b != -1 && (!Body(b, bi, out to) || to == from || end.magnitude > 50))
                return;
            if (!to && RequiresSecondBody(toolType))
                return;
            Attach(kind, from, anchor, to, end);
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
                    if (candidate && candidate.Selectable && !candidate.isDisintegrated)
                    {
                        physB = candidate;
                        break;
                    }
                }
                float breakThreshold =
                    (float)AccessTools.Method(toolType, "GetBreakingThreshold").Invoke(tool, null);
                tool.CreatePin(anchor, physA, physB, breakThreshold);
                refresh = 0;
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
                if (isFixed)
                    joint = from.gameObject.AddComponent<FixedJoint2D>();
                else if (isSpring)
                    joint = from.gameObject.AddComponent<SpringJoint2D>();
                else
                    joint = from.gameObject.AddComponent<DistanceJoint2D>();

                Vector2 world = to ? (Vector2)to.transform.TransformPoint(end) : end;
                float length = Vector2.Distance(from.transform.TransformPoint(anchor), world);

                joint.anchor = anchor;
                joint.enableCollision = true;
                if (isFixed && to)
                {
                    // Exact match to PPG FixedWireTool.OnDeselect: auto-configure connectedAnchor
                    // BEFORE assigning connectedBody so Box2D locks the current relative offset
                    // instead of teleporting the object onto body B's anchor!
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
                    d.autoConfigureDistance = false;
                    d.distance = distance > 0 ? Mathf.Clamp(distance, .001f, 128) : length;
                    d.maxDistanceOnly = true;
                }
                if (joint is SpringJoint2D s)
                {
                    s.autoConfigureDistance = false;
                    s.distance = length;
                    s.frequency = 3;
                }
                var method = AccessTools.Method(toolType, "OnJointCreate");
                method.Invoke(tool, isFixed ? new object[] { joint, world } : new object[] { joint });
                if (isSpring && distance > 0 && joint is SpringJoint2D spring)
                {
                    spring.distance = Mathf.Clamp(distance, .001f, 128);
                    var cables = from.GetComponents<SpringCableBehaviour>();
                    foreach (var cable in cables)
                        if (cable.typedJoint == spring)
                            cable.SpringStrength = Mathf.Clamp(strength, 0, 100);
                }
                refresh = 0;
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

        static void CheckLineSet(Dictionary<int, LineRenderer> set, Vector2 point, ref float best, ref int key)
        {
            foreach (var pair in set)
            {
                var line = pair.Value;
                if (!line || !line.enabled)
                    continue;
                for (int i = 1; i < line.positionCount; i++)
                {
                    Vector2 a = line.GetPosition(i - 1), delta = (Vector2)line.GetPosition(i) - a;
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
            CheckLineSet(lines, point, ref best, ref key);
            CheckLineSet(deviceLines, point, ref best, ref key);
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
                return;
            }
            if (deviceLinks.TryGetValue(id, out var dev) && dev)
            {
                dev.OnUserDelete();
                Destroy(dev);
                deviceLinks.Remove(id);
                refresh = 0;
                return;
            }
            if (pins.TryGetValue(id, out var pin) && pin)
            {
                pin.OnUserDelete();
                Destroy(pin);
                pins.Remove(id);
                refresh = 0;
            }
        }
        void WirePreview()
        {
            if (!started || !Guest || mode < 0 || mode >= Tools.Length || IsPinTool(Tools[mode]) || blocked ||
                !InputSystem.Held("drag") || !Body(startId, startPart, out var from))
            {
                if (preview)
                    preview.enabled = false;
                return;
            }
            if (!preview)
            {
                preview = NewLine("Wire preview");
                preview.positionCount = 2;
                preview.widthMultiplier = .035f;
                preview.startColor = preview.endColor = new Color(.2f, 1f, .77f, .9f);
            }
            preview.enabled = true;
            if (IsSpringTool(Tools[mode]))
            {
                preview.sharedMaterial = WireStyle("SpringCable");
                preview.startColor = preview.endColor = Color.white;
                preview.widthMultiplier = .2f;
                preview.textureMode = LineTextureMode.Tile;
            }
            else
            {
                preview.sharedMaterial = lineMaterial;
                preview.widthMultiplier = .035f;
                preview.startColor = preview.endColor = new Color(.2f, 1f, .77f, .9f);
                preview.textureMode = LineTextureMode.Stretch;
            }
            preview.SetPosition(0, from.transform.TransformPoint(startAnchor));
            preview.SetPosition(1, Global.main.MousePosition);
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
            if (InputSystem.Down("drag") && Body(id, index, out var a))
            {
                startId = id;
                startPart = index;
                startAnchor = a.transform.InverseTransformPoint(mouse);
            }
            if (InputSystem.Up("drag") && startId >= 0)
            {
                Vector2 end =
                    Body(id, index, out var b) ? (Vector2)b.transform.InverseTransformPoint(mouse) : mouse;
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
            foreach (var x in items.Values)
                Disarm(x);
            foreach (var line in lines.Values)
                if (line)
                    Destroy(line.gameObject);
            foreach (var line in deviceLines.Values)
                if (line)
                    Destroy(line.gameObject);
            foreach (var pv in pinVisuals.Values)
                if (pv.go)
                    Destroy(pv.go);
            if (Guest)
                foreach (var m in missiles.Values)
                    if (m)
                        Destroy(m);
            missiles.Clear();
            wires.Clear();
            lines.Clear();
            paths.Clear();
            deviceLinks.Clear();
            deviceLines.Clear();
            devicePaths.Clear();
            pins.Clear();
            pinVisuals.Clear();
            pinSprites.Clear();
            bodyRefs.Clear();
            hits.Clear();
            resizingBodies.Clear();
            contextWire = 0;
            shots = impacts = 0;
            mode = startId = -1;
            refresh = nextAuto = repeatAt = woundsDue = 0;
        }
    }
}

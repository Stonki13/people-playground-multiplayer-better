using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using UnityEngine;
using HarmonyLib;

namespace PlayLink
{
    public sealed partial class Session
    {
        const byte Connect = 13, Cut = 14, Paste = 15, Notice = 16;
        static readonly Type[] Tools = { typeof(CableWireTool),   typeof(RigidWireTool),
                                         typeof(FixedCableTool),  typeof(UseWireTool),
                                         typeof(EnergyWireTool),  typeof(SpringWireTool),
                                         typeof(BlueUseWireTool), typeof(RedUseWireTool),
                                         typeof(BloodWireTool),   typeof(CopperWireTool) };
        static readonly string[] Names = { "Cable",  "Rigid", "Fixed", "Activation", "Power",
                                           "Spring", "Blue",  "Red",   "Blood",      "Copper" };
        readonly Dictionary<int, LineRenderer> lines = new Dictionary<int, LineRenderer>();
        readonly Dictionary<int, WireBehaviour> wires = new Dictionary<int, WireBehaviour>();
        readonly List<WireBehaviour> found = new List<WireBehaviour>();
        Material lineMaterial;
        LineRenderer preview;
        int mode = -1, startId = -1, startPart;
        Vector2 startAnchor;
        float refresh;
        internal int WireCount => Host ? wires.Count : lines.Count;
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
        void CollectWires()
        {
            if (Time.unscaledTime < refresh)
                return;
            refresh = Time.unscaledTime + .12f;
            wires.Clear();
            foreach (var x in items.Values)
            {
                if (!x.root)
                    continue;
                x.root.GetComponentsInChildren(false, found);
                foreach (var wire in found)
                {
                    if (!wire || !wire.lineRenderer || !wire.lineRenderer.enabled)
                        continue;
                    wires[wire.GetInstanceID()] = wire;
                    if (wires.Count >= 512)
                        return;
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
        void RenderWires()
        {
            foreach (var pair in lines)
            {
                var line = pair.Value;
                if (!line || !paths.TryGetValue(pair.Key, out var path))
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
            w.Write(logic.Color.r);
            w.Write(logic.Color.g);
            w.Write(logic.Color.b);
            if (wireProperties == null)
                wireProperties = new MaterialPropertyBlock();
            line.GetPropertyBlock(wireProperties);
            w.Write(wireProperties.GetFloat("_Timestamp"));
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
        void WriteWires(BinaryWriter w)
        {
            CollectWires();
            var live = wires
                           .Where(p => p.Value && p.Value.lineRenderer && p.Value.lineRenderer.enabled &&
                                       p.Value.lineRenderer.positionCount >= 2)
                           .ToArray();
            w.Write(live.Length);
            if (live.Length == 0)
                return;
            bodyRefs.Clear();
            foreach (var item in items)
                for (int i = 0; i < item.Value.bodies.Length; i++)
                {
                    var body = item.Value.bodies[i];
                    if (body)
                        bodyRefs[body] = new Attachment { id = item.Key, index = i };
                }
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
                w.Write(line.widthMultiplier);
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
        }
        void ReadWires(BinaryReader r)
        {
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
                Destroy(lines[id].gameObject);
                lines.Remove(id);
                paths.Remove(id);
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
            if (kind < 0 || kind >= Tools.Length || wires.Count >= 512 || !Body(a, ai, out var from) ||
                anchor.magnitude > 50)
                return;
            Rigidbody2D to = null;
            if (b != -1 && (!Body(b, bi, out to) || to == from || end.magnitude > 50))
                return;
            if (!to && (kind == 3 || kind == 4 || kind >= 6))
                return;
            Attach(kind, from, anchor, to, end);
        }
        void Attach(int kind, Rigidbody2D from, Vector2 anchor, Rigidbody2D to, Vector2 end,
                    float distance = 0, float strength = 2)
        {
            var toolObject = new GameObject("PlayLink wire tool");
            AnchoredJoint2D joint = null;
            try
            {
                var tool = toolObject.AddComponent(Tools[kind]);
                if (kind == 2)
                    joint = from.gameObject.AddComponent<FixedJoint2D>();
                else if (kind == 5)
                    joint = from.gameObject.AddComponent<SpringJoint2D>();
                else
                    joint = from.gameObject.AddComponent<DistanceJoint2D>();
                joint.autoConfigureConnectedAnchor = false;
                joint.anchor = anchor;
                joint.connectedBody = to;
                joint.connectedAnchor = end;
                joint.enableCollision = true;
                Vector2 world = to ? (Vector2)to.transform.TransformPoint(end) : end;
                float length = Vector2.Distance(from.transform.TransformPoint(anchor), world);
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
                var method = AccessTools.Method(Tools[kind], "OnJointCreate");
                method.Invoke(tool, kind == 2 ? new object[] { joint, world } : new object[] { joint });
                if (kind == 5 && distance > 0 && joint is SpringJoint2D spring)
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
        internal int FindWireAt(Vector2 point, float maxDist = .3f)
        {
            float best = maxDist;
            int key = 0;
            foreach (var pair in lines)
            {
                var line = pair.Value;
                if (!line)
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
            if (!wires.TryGetValue(id, out var wire) || !wire)
                return;
            wire.OnUserDelete();
            Destroy(wire);
            wires.Remove(id);
            refresh = 0;
        }
        void WirePreview()
        {
            if (!started || !Guest || mode < 0 || blocked || !InputSystem.Held("drag") ||
                !Body(startId, startPart, out var from))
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
            if (mode == 5)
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
            if (Guest)
                foreach (var m in missiles.Values)
                    if (m)
                        Destroy(m);
            missiles.Clear();
            wires.Clear();
            lines.Clear();
            paths.Clear();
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

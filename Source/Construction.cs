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
                Vector2 a = path.a.Resolve(this, path.vertices[0]),
                        b = path.b.Resolve(this, path.vertices[last]);
                line.SetPosition(0, a);
                for (int j = 1; j < last; j++)
                {
                    var delta = Vector2.Lerp(a - path.vertices[0], b - path.vertices[last], (float)j / last);
                    line.SetPosition(j, path.vertices[j] + delta);
                }
                line.SetPosition(last, b);
            }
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
                if (p.Value is UseWireBehaviour logic)
                    color = logic.Color;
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
                line.positionCount = n;
                line.startColor = line.endColor =
                    new Color32(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte());
                line.widthMultiplier = Mathf.Clamp(Number(r), .015f, 2);
                if (!paths.TryGetValue(id, out var path))
                    paths[id] = path = new PathSample();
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
                    d.distance = length;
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
        internal void CutAt(Vector2 point)
        {
            float best = .25f;
            int key = 0;
            foreach (var pair in lines)
            {
                var line = pair.Value;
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
            if (key != 0)
                Send(Cut, w => w.Write(key));
        }
        void WirePreview()
        {
            if (!started || !Guest || mode < 0 || blocked || !Input.GetMouseButton(0) ||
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
            preview.SetPosition(0, from.transform.TransformPoint(startAnchor));
            preview.SetPosition(1, Global.main.MousePosition);
        }
        void WireInput(Vector2 mouse, int id, int index)
        {
            if (Input.GetKeyDown(KeyCode.Delete))
            {
                CutAt(mouse);
                return;
            }
            if (Input.GetMouseButtonDown(0) && Body(id, index, out var a))
            {
                startId = id;
                startPart = index;
                startAnchor = a.transform.InverseTransformPoint(mouse);
            }
            if (Input.GetMouseButtonUp(0) && startId >= 0)
            {
                Vector2 end =
                    Body(id, index, out var b) ? (Vector2)b.transform.InverseTransformPoint(mouse) : mouse;
                RequestWire(mode, startId, startPart, startAnchor, id, index, end);
                startId = -1;
            }
        }
        static string SelectedHash()
        {
            var meta = CatalogBehaviour.Main.SelectedContraptionMetaData;
            if (meta == null || !File.Exists(meta.PathToDataFile))
                return "";
            using (var file = File.OpenRead(meta.PathToDataFile)) using (
                var hash = SHA256.Create()) return Convert.ToBase64String(hash.ComputeHash(file));
        }
        static bool InterceptPaste(Contraption __0, bool __1)
        {
            if (!Main || !Main.Guest)
                return true;
            if (!Main.started)
                return false;
            try
            {
                string hash = SelectedHash();
                if (hash == "")
                {
                    NotificationControllerBehaviour.Show("Select a saved contraption first");
                    return false;
                }
                Main.Send(Paste, w =>
                                 {
                                     w.Write(hash);
                                     Point(w, Global.main.MousePosition);
                                     w.Write(__1);
                                 });
            }
            catch (Exception e)
            {
                Main.Logger.LogWarning(e);
            }
            return false;
        }
        void Tell(string text)
        {
            Send(Notice, w => w.Write(text));
        }
        void PasteSelected(BinaryReader r)
        {
            string hash = r.ReadString();
            var pos = Point(r);
            bool flip = r.ReadBoolean();
            var local = CatalogBehaviour.Main.SelectedContraption;
            if (local == null || hash.Length != 44 || hash != SelectedHash())
            {
                Tell("Host must select the same saved contraption");
                return;
            }
            if (local.ObjectStates.Length + items.Count > 256)
            {
                Tell("Contraption exceeds 256 objects");
                return;
            }
            if (local.ObjectStates.Any(o => !Lookup(o.SpawnableAssetName)))
            {
                Tell("Unsupported catalog item in contraption");
                return;
            }
            ObjectStateConverter.Convert(local.ObjectStates, pos, flip);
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
            shots = impacts = 0;
            mode = startId = -1;
            refresh = nextAuto = repeatAt = woundsDue = 0;
        }
    }
}

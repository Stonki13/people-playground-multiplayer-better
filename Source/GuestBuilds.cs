using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        // Only catalog identifiers, poses, fixed flags and a closed set of joints cross the network.
        // The game's object deserializer is used only for a matching file from the host's own catalog.
        class Part
        {
            public string name;
            public TransformPrototype pose;
            public bool frozen;
            public MonoBehaviourPrototype[] data;
            public int root;
            public Transform target;
            public SpawnableAsset asset;
        }
        class Connection
        {
            public int a, b, kind;
            public Vector2 from, to;
            public float distance, strength;
        }
        static string FileId(ContraptionMetaData meta)
        {
            if (meta == null || !File.Exists(meta.PathToDataFile))
                return "";
            using (var file = File.OpenRead(meta.PathToDataFile)) using (
                var hash = SHA256.Create()) return Convert.ToBase64String(hash.ComputeHash(file));
        }
        static T Stored<T>(MonoBehaviourPrototype m, string key, T fallback)
        {
            if (m != null && m.storedFields != null && m.storedFields.TryGetValue(key, out var v) &&
                v is T value)
                return value;
            return fallback;
        }
        static int ConnectionType(MonoBehaviourPrototype c)
        {
            var t = c.Type;
            if (t == typeof(CableBehaviour))
                return 0;
            if (t == typeof(RigidWireBehaviour))
                return 1;
            if (t == typeof(FixedCableBehaviour))
                return 2;
            if (t == typeof(UseWireBehaviour))
            {
                var color = Stored(c, "Color", Color.green);
                return color.b > color.g && color.b > color.r   ? 6
                       : color.r > color.g && color.r > color.b ? 7
                                                                : 3;
            }
            if (t == typeof(EnergyWireBehaviour))
                return 4;
            if (t == typeof(SpringCableBehaviour))
                return 5;
            if (t == typeof(BloodWireBehaviour))
                return 8;
            if (t == typeof(CopperWireBehaviour))
                return 9;
            return -1;
        }
        static void WriteBuild(BinaryWriter w, Contraption build, Vector2 point, bool flipped)
        {
            var parts = new List<Part>();
            var joints = new List<Connection>();
            var identities = new Dictionary<Guid, int>();
            int skipped = 0;
            if (build?.ObjectStates == null || build.ObjectStates.Length < 1 ||
                build.ObjectStates.Length > 256)
                throw new InvalidDataException("Choose a build with 1 to 256 objects");
            foreach (var state in build.ObjectStates)
            {
                int root = parts.Count;
                parts.Add(new Part { name = state.SpawnableAssetName, pose = state.Root, root = root,
                                     data = state.RootComponentData });
                foreach (var pair in state.Children)
                {
                    state.ChildComponentData.TryGetValue(pair.Key, out var data);
                    if (data == null ||
                        !data.Any(m => m != null &&
                                       (m.Type == typeof(PhysicalBehaviour) ||
                                        (m.Type != null && typeof(WireBehaviour).IsAssignableFrom(m.Type)))))
                        continue;
                    parts.Add(new Part { name = pair.Key, pose = pair.Value, root = root, data = data });
                }
            }
            if (parts.Count > 2048)
                throw new InvalidDataException("Too many child parts");
            for (int i = 0; i < parts.Count; i++)
                foreach (var m in parts[i].data ?? Array.Empty<MonoBehaviourPrototype>())
                {
                    if (m == null)
                        continue;
                    if (m.Type == typeof(SerialisableIdentity))
                    {
                        var id = Stored(m, "UniqueIdentity", Guid.Empty);
                        if (id != Guid.Empty)
                            identities[id] = i;
                    }
                    if (m.Type == typeof(FreezeSerialisationHelper))
                        parts[i].frozen = Stored(m, "IsFrozen", false);
                }
            for (int i = 0; i < parts.Count; i++)
                foreach (var m in parts[i].data ?? Array.Empty<MonoBehaviourPrototype>())
                {
                    if (m?.Type == null || !typeof(WireBehaviour).IsAssignableFrom(m.Type))
                        continue;
                    int kind = ConnectionType(m), b = -1;
                    if (kind < 0)
                    {
                        skipped++;
                        continue;
                    }
                    if (m.storedReferenceFields != null &&
                        m.storedReferenceFields.TryGetValue("otherPhysicalBehaviour", out var dest) &&
                        !identities.TryGetValue(dest.UniqueIdentity, out b))
                    {
                        skipped++;
                        continue;
                    }
                    joints.Add(new Connection {
                        a = i, b = b, kind = kind, from = Stored(m, "currentAnchor", Vector2.zero),
                        to = Stored(m, kind == 2 ? "localRenderEndpoint" : "currentConnectedAnchor",
                                    Vector2.zero),
                        distance = Stored(m, "targetDistance", Stored(m, "currentDistance", 0f)),
                        strength = Stored(m, "SpringStrength", 2f)
                    });
                }
            if (joints.Count > 512)
                throw new InvalidDataException("Too many wires");
            var meta = CatalogBehaviour.Main.SelectedContraptionMetaData;
            w.Write(FileId(meta));
            w.Write(meta?.Name ?? "");
            Point(w, point);
            w.Write(flipped);
            w.Write(parts.Count);
            foreach (var part in parts)
            {
                w.Write(part.root);
                w.Write(part.name);
                Point(w, part.pose.RelativePosition);
                w.Write(part.pose.RelativeRotation);
                Point(w, part.pose.LocalScale);
                w.Write(part.frozen);
            }
            w.Write(joints.Count);
            w.Write(skipped);
            foreach (var j in joints)
            {
                w.Write(j.a);
                w.Write(j.b);
                w.Write(j.kind);
                Point(w, j.from);
                Point(w, j.to);
                w.Write(j.distance);
                w.Write(j.strength);
            }
        }
        static bool InterceptPaste(Contraption __0, bool __1)
        {
            if (!Main || !Main.Guest)
                return true;
            if (!Main.started)
                return false;
            try
            {
                using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
                {
                    w.Write(Paste);
                    WriteBuild(w, __0, Global.main.MousePosition, __1);
                    if (stream.Length > 245760)
                        throw new InvalidDataException("Build exceeds packet limit");
                    Main.link.Send(stream.ToArray());
                }
            }
            catch (Exception e)
            {
                Main.Logger.LogWarning(e);
                NotificationControllerBehaviour.Show(
                    "Cannot send this build. Check the object and wire limits.");
            }
            return false;
        }
        static Contraption MatchingBuild(string hash, string name)
        {
            if (hash.Length != 44 || name.Length > 180)
                return null;
            var cat = CatalogBehaviour.Main;
            if (cat.SelectedContraption != null && hash == FileId(cat.SelectedContraptionMetaData))
                return cat.SelectedContraption;
            foreach (var meta in ContraptionSerialiser.GetAllContraptions()
                         .Where(m => m != null && m.Name == name)
                         .Take(8))
            {
                if (hash == FileId(meta))
                    return ContraptionSerialiser.LoadContraption(meta);
            }
            return null;
        }
        void PasteSelected(BinaryReader r)
        {
            var created = new List<GameObject>();
            try
            {
                string hash = r.ReadString(), name = r.ReadString();
                var origin = Point(r);
                bool flip = r.ReadBoolean();
                int n = r.ReadInt32(), roots = 0;
                if (n < 1 || n > 2048)
                    throw new InvalidDataException();
                var parts = new Part[n];
                for (int i = 0; i < n; i++)
                {
                    int root = r.ReadInt32();
                    string key = r.ReadString();
                    if (root < 0 || root > i || (root < i && parts[root].root != root) || key.Length > 256)
                        throw new InvalidDataException();
                    var pos = Point(r);
                    float angle = Number(r);
                    var scale = Point(r);
                    if (Mathf.Abs(scale.x) > 100 || Mathf.Abs(scale.y) > 100)
                        throw new InvalidDataException();
                    var p = parts[i] = new Part { root = root, name = key, frozen = r.ReadBoolean(),
                                                  pose = new TransformPrototype(
                                                      pos, angle, new Vector3(scale.x, scale.y, 1)) };
                    if (root == i)
                    {
                        roots++;
                        p.asset = Lookup(key);
                        if (!p.asset)
                        {
                            Tell("Build contains an unavailable catalog item");
                            return;
                        }
                    }
                }
                int count = r.ReadInt32(), skipped = r.ReadInt32();
                if (count < 0 || count > 512 || roots > 256 || roots + items.Count > 256 ||
                    count + wires.Count > 512)
                {
                    Tell("Build exceeds world limits");
                    return;
                }
                var connections = new Connection[count];
                for (int i = 0; i < count; i++)
                {
                    int a = r.ReadInt32(), b = r.ReadInt32(), kind = r.ReadInt32();
                    if (a < 0 || a >= n || b < -1 || b >= n || b == a || kind < 0 || kind >= Tools.Length)
                        throw new InvalidDataException();
                    connections[i] = new Connection { a = a,
                                                      b = b,
                                                      kind = kind,
                                                      from = Point(r),
                                                      to = Point(r),
                                                      distance = Number(r),
                                                      strength = Number(r) };
                }
                Contraption local = null;
                try
                {
                    local = MatchingBuild(hash, name);
                }
                catch (Exception e)
                {
                    Logger.LogWarning(e.Message);
                }
                if (local?.ObjectStates != null && local.ObjectStates.Length == roots &&
                    local.ObjectStates.All(o => Lookup(o.SpawnableAssetName)))
                {
                    Remember(ObjectStateConverter.Convert(local.ObjectStates, origin, flip));
                    Tell("Placed matching local build");
                    return;
                }
                for (int i = 0; i < n; i++)
                {
                    var p = parts[i];
                    var pose = p.pose;
                    if (p.root == i)
                    {
                        var relative = pose.RelativePosition;
                        if (flip)
                            relative.x *= -1;
                        var obj = Create(p.asset, origin + relative, false);
                        created.Add(obj);
                        p.target = obj.transform;
                        p.target.rotation =
                            Quaternion.Euler(0, 0, flip ? -pose.RelativeRotation : pose.RelativeRotation);
                        p.target.localScale = pose.LocalScale;
                    }
                    else
                    {
                        var parent = parts[p.root].target;
                        p.target = parent.Find(p.name);
                        if (!p.target || !p.target.GetComponent<Rigidbody2D>())
                        {
                            p.target = null;
                            skipped++;
                            continue;
                        }
                        p.target.position = parent.TransformPoint(pose.RelativePosition);
                        p.target.rotation = parent.rotation * Quaternion.Euler(0, 0, pose.RelativeRotation);
                        p.target.localScale = pose.LocalScale;
                    }
                    if (p.frozen && p.target.GetComponent<Rigidbody2D>() &&
                        !p.target.GetComponent<FreezeBehaviour>())
                        p.target.gameObject.AddComponent<FreezeBehaviour>();
                }
                if (flip)
                    foreach (var obj in created)
                    {
                        var scale = obj.transform.localScale;
                        scale.x *= -1;
                        obj.transform.localScale = scale;
                    }
                foreach (var j in connections)
                {
                    var a = parts[j.a];
                    var b = j.b < 0 ? null : parts[j.b];
                    var from = a.target ? a.target.GetComponent<Rigidbody2D>() : null;
                    var to = b != null && b.target ? b.target.GetComponent<Rigidbody2D>() : null;
                    if (!from || (b != null && !to) || (!to && (j.kind == 3 || j.kind == 4 || j.kind >= 6)))
                    {
                        skipped++;
                        continue;
                    }
                    Vector2 end = to ? j.to : (Vector2)parts[a.root].target.TransformPoint(j.to);
                    Attach(j.kind, from, j.from, to, end, j.distance, j.strength);
                }
                Remember(created);
                Tell("Placed " + roots + " parts in shared mode. Custom settings may differ." +
                     (skipped > 0 ? " Skipped " + skipped + " connections or children." : ""));
            }
            catch (Exception e)
            {
                foreach (var root in created)
                    if (root)
                        Erase(root);
                Logger.LogWarning(e);
                Tell("Unable to place this build");
            }
        }
    }
}

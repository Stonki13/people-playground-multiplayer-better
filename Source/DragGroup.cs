using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PlayLink
{
    // Everything that moves together with a held body, and a private physics scene in which a guest repeats the
    // host's last steps with it. Nothing in there is visible or touches the real map.
    sealed class DragGroup
    {
        internal const int MaxBodies = 64, MaxJoints = 128;
        internal struct Part
        {
            public Rigidbody2D real;
            public int id, index;
            public float mass, gravity, drag, angularDrag;
            public bool held;
        }
        internal struct Tie
        {
            // 1 hinge, 2 fixed, 3 distance, 4 spring, 5 slider
            public byte kind;
            public int a, b;
            public Vector2 anchor, other;
            public float x, y, z, w;
            // The angle between the two bodies when the joint was made. Limits count from there.
            public float rest;
            public bool on, only, touch;
        }
        internal readonly List<Part> parts = new List<Part>();
        internal readonly List<Tie> ties = new List<Tie>();

        // Follows the joints from one body. Things that cannot move are included but not followed further.
        internal static DragGroup Collect(Rigidbody2D start, Dictionary<Rigidbody2D, KeyValuePair<int, int>> refs)
        {
            var all = new List<Joint2D>();
            var own = new List<Joint2D>();
            foreach (var body in refs.Keys)
                if (body)
                {
                    body.GetComponents(own);
                    all.AddRange(own);
                }
            var group = new DragGroup();
            var at = new Dictionary<Rigidbody2D, int>();
            group.Add(start, refs, at);
            var used = new HashSet<Joint2D>();
            for (int i = 0; i < group.parts.Count; i++)
            {
                if (group.parts[i].held)
                    continue;
                var body = group.parts[i].real;
                foreach (var joint in all)
                {
                    if (!joint || !joint.enabled || used.Contains(joint))
                        continue;
                    var from = joint.attachedRigidbody;
                    var to = joint.connectedBody;
                    if (from != body && to != body)
                        continue;
                    used.Add(joint);
                    if ((to && !refs.ContainsKey(to)) || !Describe(joint, out var tie))
                        continue;
                    tie.a = group.Add(from, refs, at);
                    tie.b = to ? group.Add(to, refs, at) : -1;
                    group.ties.Add(tie);
                    if (group.parts.Count > MaxBodies || group.ties.Count > MaxJoints)
                        return null;
                }
            }
            return group;
        }
        int Add(Rigidbody2D body, Dictionary<Rigidbody2D, KeyValuePair<int, int>> refs, Dictionary<Rigidbody2D, int> at)
        {
            if (at.TryGetValue(body, out int i))
                return i;
            var key = refs[body];
            at[body] = parts.Count;
            parts.Add(new Part { real = body, id = key.Key, index = key.Value, mass = body.mass,
                                 gravity = body.gravityScale, drag = body.drag, angularDrag = body.angularDrag,
                                 held = body.bodyType != RigidbodyType2D.Dynamic ||
                                        body.TryGetComponent<FreezeBehaviour>(out _) });
            return parts.Count - 1;
        }
        static bool Describe(Joint2D joint, out Tie tie)
        {
            tie = new Tie { touch = joint.enableCollision };
            if (joint is AnchoredJoint2D anchored)
            {
                tie.anchor = anchored.anchor;
                tie.other = anchored.connectedAnchor;
            }
            if (joint is HingeJoint2D hinge)
            {
                tie.kind = 1;
                tie.rest = hinge.referenceAngle;
                tie.on = hinge.useMotor;
                tie.only = hinge.useLimits;
                tie.x = hinge.limits.min;
                tie.y = hinge.limits.max;
                tie.z = hinge.motor.motorSpeed;
                tie.w = hinge.motor.maxMotorTorque;
            }
            else if (joint is FixedJoint2D rigid)
            {
                tie.kind = 2;
                tie.rest = rigid.referenceAngle;
                tie.x = rigid.dampingRatio;
                tie.y = rigid.frequency;
            }
            else if (joint is DistanceJoint2D rope)
            {
                tie.kind = 3;
                tie.x = rope.distance;
                tie.only = rope.maxDistanceOnly;
            }
            else if (joint is SpringJoint2D spring)
            {
                tie.kind = 4;
                tie.x = spring.distance;
                tie.y = spring.frequency;
                tie.z = spring.dampingRatio;
            }
            else if (joint is SliderJoint2D slider)
            {
                tie.kind = 5;
                tie.rest = slider.referenceAngle;
                tie.x = slider.angle;
                tie.only = slider.useLimits;
                tie.y = slider.limits.min;
                tie.z = slider.limits.max;
            }
            else
                return false;
            return true;
        }

        internal void Write(BinaryWriter w)
        {
            w.Write((byte)parts.Count);
            foreach (var p in parts)
            {
                w.Write(p.id);
                w.Write((ushort)p.index);
                w.Write(p.mass);
                w.Write(p.gravity);
                w.Write(p.drag);
                w.Write(p.angularDrag);
                w.Write(p.held);
            }
            w.Write((byte)ties.Count);
            foreach (var t in ties)
            {
                w.Write(t.kind);
                w.Write((byte)t.a);
                w.Write((byte)(t.b < 0 ? 255 : t.b));
                foreach (float v in new[] { t.anchor.x, t.anchor.y, t.other.x, t.other.y, t.x, t.y, t.z, t.w, t.rest })
                    w.Write(v);
                w.Write((byte)((t.on ? 1 : 0) | (t.only ? 2 : 0) | (t.touch ? 4 : 0)));
            }
        }
        static float Safe(BinaryReader r, float most)
        {
            float v = r.ReadSingle();
            return float.IsNaN(v) || float.IsInfinity(v) ? 0 : Mathf.Clamp(v, -most, most);
        }
        internal static DragGroup Read(BinaryReader r)
        {
            var group = new DragGroup();
            int n = r.ReadByte();
            if (n > MaxBodies)
                throw new IOException();
            for (int i = 0; i < n; i++)
                group.parts.Add(new Part { id = r.ReadInt32(), index = r.ReadUInt16(),
                                           mass = Mathf.Max(.0001f, Safe(r, 1e6f)), gravity = Safe(r, 100),
                                           drag = Mathf.Abs(Safe(r, 1e4f)), angularDrag = Mathf.Abs(Safe(r, 1e4f)),
                                           held = r.ReadBoolean() });
            int m = r.ReadByte();
            if (m > MaxJoints)
                throw new IOException();
            for (int i = 0; i < m; i++)
            {
                var t = new Tie { kind = r.ReadByte(), a = r.ReadByte(), b = r.ReadByte() };
                t.anchor = new Vector2(Safe(r, 1e4f), Safe(r, 1e4f));
                t.other = new Vector2(Safe(r, 1e5f), Safe(r, 1e5f));
                t.x = Safe(r, 1e6f);
                t.y = Safe(r, 1e6f);
                t.z = Safe(r, 1e6f);
                t.w = Safe(r, 1e6f);
                t.rest = Safe(r, 1e6f);
                int flags = r.ReadByte();
                t.on = (flags & 1) != 0;
                t.only = (flags & 2) != 0;
                t.touch = (flags & 4) != 0;
                if (t.b == 255)
                    t.b = -1;
                if (t.kind < 1 || t.kind > 5 || t.a >= n || t.b >= n)
                    throw new IOException();
                group.ties.Add(t);
            }
            return group;
        }
        // Poses only tell angles within a full turn. Joints also care about whole turns, so give joined bodies
        // angles that are less than half a turn away from the rest angle of their joint.
        internal void Unwind(Vector3[] poses)
        {
            var known = new bool[parts.Count];
            known[0] = true;
            foreach (var t in ties)
            {
                if (t.kind == 3 || t.kind == 4)
                    continue;
                if (t.b < 0)
                {
                    if (!known[t.a])
                        poses[t.a].z = Mathf.DeltaAngle(-t.rest, poses[t.a].z) - t.rest;
                    known[t.a] = true;
                }
                else if (!known[t.b])
                {
                    float at = poses[t.a].z + t.rest;
                    poses[t.b].z = at + Mathf.DeltaAngle(at, poses[t.b].z);
                    known[t.a] = known[t.b] = true;
                }
                else if (!known[t.a])
                {
                    float at = poses[t.b].z - t.rest;
                    poses[t.a].z = at + Mathf.DeltaAngle(at, poses[t.a].z);
                    known[t.a] = true;
                }
            }
        }
        internal bool SameShape(DragGroup other)
        {
            if (other == null || other.parts.Count != parts.Count || other.ties.Count != ties.Count)
                return false;
            for (int i = 0; i < parts.Count; i++)
                if (parts[i].id != other.parts[i].id || parts[i].index != other.parts[i].index ||
                    parts[i].held != other.parts[i].held)
                    return false;
            for (int i = 0; i < ties.Count; i++)
                if (ties[i].kind != other.ties[i].kind || ties[i].a != other.ties[i].a || ties[i].b != other.ties[i].b ||
                    ties[i].anchor != other.ties[i].anchor)
                    return false;
            return true;
        }
    }

    sealed class DragScene
    {
        static Scene scene;
        static PhysicsScene2D physics;
        static GameObject map;
        internal DragGroup group;
        internal Rigidbody2D[] bodies;
        Joint2D[] joints;
        Rigidbody2D hand;
        HingeJoint2D grip;
        int held;
        readonly List<KeyValuePair<Rigidbody2D, GameObject>> walls = new List<KeyValuePair<Rigidbody2D, GameObject>>();
        readonly List<Vector3> wallPoses = new List<Vector3>();
        // Where everything was before the last step, to show moments between two steps.
        internal Vector3[] before;

        static bool Prepare()
        {
            if (scene.IsValid() && scene.isLoaded && map)
                return true;
            if (!scene.IsValid() || !scene.isLoaded)
                scene = SceneManager.CreateScene("PlayLink drag " + Time.frameCount,
                                                 new CreateSceneParameters(LocalPhysicsMode.Physics2D));
            physics = scene.GetPhysicsScene2D();
            if (!physics.IsValid())
                return false;
            map = new GameObject("Map");
            SceneManager.MoveGameObjectToScene(map, scene);
            foreach (var c in Object.FindObjectsOfType<Collider2D>())
                if (c.enabled && !c.isTrigger && c.gameObject.scene != scene && !c.usedByComposite &&
                    (!c.attachedRigidbody || c.attachedRigidbody.bodyType != RigidbodyType2D.Dynamic) &&
                    !Session.Main.Tracked(c.transform))
                {
                    var copy = new GameObject(c.name) { layer = c.gameObject.layer };
                    copy.transform.SetParent(map.transform, false);
                    Pose(copy.transform, c.transform);
                    Copy(c, copy);
                }
            return true;
        }
        internal static void ForgetMap()
        {
            if (map)
                Object.Destroy(map);
            map = null;
        }
        static void Pose(Transform to, Transform from)
        {
            to.SetPositionAndRotation(from.position, from.rotation);
            to.localScale = from.lossyScale;
        }
        static Collider2D Copy(Collider2D c, GameObject to)
        {
            Collider2D made = null;
            if (c is BoxCollider2D box)
            {
                var n = to.AddComponent<BoxCollider2D>();
                n.size = box.size;
                n.edgeRadius = box.edgeRadius;
                made = n;
            }
            else if (c is CircleCollider2D circle)
            {
                var n = to.AddComponent<CircleCollider2D>();
                n.radius = circle.radius;
                made = n;
            }
            else if (c is CapsuleCollider2D capsule)
            {
                var n = to.AddComponent<CapsuleCollider2D>();
                n.size = capsule.size;
                n.direction = capsule.direction;
                made = n;
            }
            else if (c is EdgeCollider2D edge)
            {
                var n = to.AddComponent<EdgeCollider2D>();
                n.points = edge.points;
                n.edgeRadius = edge.edgeRadius;
                made = n;
            }
            else if (c is PolygonCollider2D polygon)
            {
                var n = to.AddComponent<PolygonCollider2D>();
                n.pathCount = polygon.pathCount;
                for (int i = 0; i < polygon.pathCount; i++)
                    n.SetPath(i, polygon.GetPath(i));
                made = n;
            }
            else if (c is CompositeCollider2D composite)
            {
                var n = to.AddComponent<PolygonCollider2D>();
                n.pathCount = composite.pathCount;
                for (int i = 0; i < composite.pathCount; i++)
                {
                    var path = new Vector2[composite.GetPathPointCount(i)];
                    composite.GetPath(i, path);
                    n.SetPath(i, path);
                }
                made = n;
            }
            if (made)
            {
                made.offset = c.offset;
                // Friction and bounce come from the body if the collider has none of its own.
                var body = c.attachedRigidbody;
                made.sharedMaterial = c.sharedMaterial ? c.sharedMaterial : body ? body.sharedMaterial : null;
            }
            return made;
        }

        internal static DragScene Create(DragGroup group, Vector3[] poses, int held, Vector2 grab)
        {
            if (!Prepare())
                return null;
            int n = group.parts.Count;
            var made = new DragScene { group = group, bodies = new Rigidbody2D[n], before = new Vector3[n], held = held,
                                       joints = new Joint2D[group.ties.Count] };
            var real = new List<Collider2D>();
            var copies = new List<Collider2D>();
            var owners = new List<int>();
            var own = new List<Collider2D>();
            for (int i = 0; i < n; i++)
            {
                var from = group.parts[i].real;
                var go = new GameObject("Held " + from.name) { layer = from.gameObject.layer };
                SceneManager.MoveGameObjectToScene(go, scene);
                go.transform.SetPositionAndRotation(poses[i], Quaternion.Euler(0, 0, poses[i].z));
                go.transform.position = (Vector2)poses[i];
                go.transform.localScale = from.transform.lossyScale;
                var body = go.AddComponent<Rigidbody2D>();
                // Without this a thin object that is pulled at the floor ends up behind it.
                body.collisionDetectionMode = CollisionDetectionMode2D.Continuous;
                from.GetAttachedColliders(own);
                if (own.Count == 0)
                    from.GetComponentsInChildren(own);
                foreach (var c in own)
                {
                    if (!c || c.isTrigger || !c.enabled || c.usedByComposite)
                        continue;
                    var holder = go;
                    if (c.transform != from.transform)
                    {
                        holder = new GameObject(c.name) { layer = c.gameObject.layer };
                        holder.transform.SetParent(go.transform, false);
                        holder.transform.localPosition = from.transform.InverseTransformPoint(c.transform.position);
                        holder.transform.localRotation = Quaternion.Inverse(from.transform.rotation) * c.transform.rotation;
                    }
                    var copy = Copy(c, holder);
                    if (!copy)
                        continue;
                    real.Add(c);
                    copies.Add(copy);
                    owners.Add(group.parts[i].id);
                }
                made.bodies[i] = body;
            }
            for (int i = 0; i < copies.Count; i++)
                for (int j = 0; j < i; j++)
                    if (owners[i] == owners[j] && Physics2D.GetIgnoreCollision(real[i], real[j]))
                        Physics2D.IgnoreCollision(copies[i], copies[j]);
            for (int i = 0; i < group.ties.Count; i++)
                made.joints[i] = made.Join(group.ties[i]);
            var handObject = new GameObject("Hand");
            SceneManager.MoveGameObjectToScene(handObject, scene);
            made.hand = handObject.AddComponent<Rigidbody2D>();
            made.hand.gravityScale = 0;
            made.hand.drag = made.hand.angularDrag = 150;
            made.hand.freezeRotation = true;
            handObject.transform.position = made.bodies[held].transform.TransformPoint(grab);
            made.grip = handObject.AddComponent<HingeJoint2D>();
            made.grip.autoConfigureConnectedAnchor = false;
            made.grip.anchor = Vector2.zero;
            made.grip.connectedAnchor = grab;
            made.grip.connectedBody = made.bodies[held];
            made.Update(group);
            return made;
        }
        Joint2D Join(DragGroup.Tie t)
        {
            var go = bodies[t.a].gameObject;
            Joint2D joint = t.kind == 1   ? go.AddComponent<HingeJoint2D>()
                            : t.kind == 2 ? go.AddComponent<FixedJoint2D>()
                            : t.kind == 3 ? go.AddComponent<DistanceJoint2D>()
                            : t.kind == 4 ? (Joint2D)go.AddComponent<SpringJoint2D>()
                                          : go.AddComponent<SliderJoint2D>();
            // The new joint takes the present angle between the bodies as its rest angle.
            float turned = bodies[t.a].rotation;
            if (t.kind == 1 || t.kind == 2 || t.kind == 5)
                bodies[t.a].rotation = (t.b < 0 ? 0 : bodies[t.b].rotation) - t.rest;
            joint.enableCollision = t.touch;
            joint.connectedBody = t.b < 0 ? null : bodies[t.b];
            var anchored = (AnchoredJoint2D)joint;
            anchored.autoConfigureConnectedAnchor = false;
            anchored.anchor = t.anchor;
            anchored.connectedAnchor = t.other;
            bodies[t.a].rotation = turned;
            return joint;
        }
        // Takes over masses, muscles and rope lengths that changed since.
        internal void Update(DragGroup from)
        {
            for (int i = 0; i < bodies.Length; i++)
            {
                var p = from.parts[i];
                var body = bodies[i];
                body.bodyType = p.held ? RigidbodyType2D.Static : RigidbodyType2D.Dynamic;
                if (p.held)
                    continue;
                body.mass = p.mass;
                body.gravityScale = p.gravity;
                body.drag = p.drag;
                body.angularDrag = p.angularDrag;
                body.sleepMode = RigidbodySleepMode2D.NeverSleep;
            }
            for (int i = 0; i < joints.Length; i++)
            {
                var t = from.ties[i];
                if (joints[i] is HingeJoint2D hinge)
                {
                    hinge.limits = new JointAngleLimits2D { min = t.x, max = t.y };
                    hinge.useLimits = t.only;
                    hinge.motor = new JointMotor2D { motorSpeed = t.z, maxMotorTorque = t.w };
                    hinge.useMotor = t.on;
                }
                else if (joints[i] is FixedJoint2D rigid)
                {
                    rigid.dampingRatio = Mathf.Clamp01(t.x);
                    rigid.frequency = Mathf.Max(0, t.y);
                }
                else if (joints[i] is DistanceJoint2D rope)
                {
                    rope.autoConfigureDistance = false;
                    rope.distance = Mathf.Max(.001f, t.x);
                    rope.maxDistanceOnly = t.only;
                }
                else if (joints[i] is SpringJoint2D spring)
                {
                    spring.autoConfigureDistance = false;
                    spring.distance = Mathf.Max(.001f, t.x);
                    spring.frequency = Mathf.Max(0, t.y);
                    spring.dampingRatio = Mathf.Clamp01(t.z);
                }
                else if (joints[i] is SliderJoint2D slider)
                {
                    slider.autoConfigureAngle = false;
                    slider.angle = t.x;
                    slider.limits = new JointTranslationLimits2D { min = t.y, max = t.z };
                    slider.useLimits = t.only;
                }
            }
            hand.mass = Mathf.Max(.01f, bodies[held].mass * 10);
        }
        internal void Place(int i, Vector3 pose, Vector2 speed, float spin)
        {
            var body = bodies[i];
            body.transform.SetPositionAndRotation((Vector2)pose, Quaternion.Euler(0, 0, pose.z));
            body.position = pose;
            body.rotation = pose.z;
            if (body.bodyType != RigidbodyType2D.Dynamic)
                return;
            body.velocity = speed;
            body.angularVelocity = spin;
        }
        // The host's hand is ahead of the held point while something holds that back.
        internal void Hold(Vector2 grab, Vector2 ahead, Vector2 speed)
        {
            Vector2 at = (Vector2)bodies[held].transform.TransformPoint(grab) + ahead;
            hand.transform.position = at;
            hand.position = at;
            hand.velocity = speed;
        }
        // Frozen things are walls. They are not part of the map and can be let loose at any time.
        internal void AddWalls(IEnumerable<Rigidbody2D> frozen)
        {
            var own = new List<Collider2D>();
            foreach (var body in frozen)
            {
                if (walls.Count >= 64)
                    return;
                var go = new GameObject("Wall") { layer = body.gameObject.layer };
                SceneManager.MoveGameObjectToScene(go, scene);
                body.GetAttachedColliders(own);
                if (own.Count == 0)
                    body.GetComponentsInChildren(own);
                foreach (var c in own)
                {
                    if (!c || c.isTrigger || !c.enabled || c.usedByComposite)
                        continue;
                    var holder = new GameObject(c.name) { layer = c.gameObject.layer };
                    holder.transform.SetParent(go.transform, false);
                    Pose(holder.transform, c.transform);
                    Copy(c, holder);
                }
                walls.Add(new KeyValuePair<Rigidbody2D, GameObject>(body, go));
                wallPoses.Add(body.transform.position);
            }
        }
        internal void DropLooseWalls()
        {
            for (int i = walls.Count - 1; i >= 0; i--)
            {
                var body = walls[i].Key;
                if (body && body.TryGetComponent<FreezeBehaviour>(out _) &&
                    (body.transform.position - wallPoses[i]).sqrMagnitude < 1e-4f)
                    continue;
                if (walls[i].Value)
                    Object.Destroy(walls[i].Value);
                walls.RemoveAt(i);
                wallPoses.RemoveAt(i);
            }
        }
        internal Vector3 Now(int i)
        {
            var body = bodies[i];
            return new Vector3(body.position.x, body.position.y, body.rotation);
        }
        internal void Step(bool pull, Vector2 target, bool turning, float turn, float dt)
        {
            for (int i = 0; i < bodies.Length; i++)
                before[i] = Now(i);
            if (hand.simulated != pull)
                hand.simulated = grip.enabled = pull;
            if (pull)
                Session.Pull(hand, grip, bodies[held], target, false, turning, turn, dt);
            physics.Simulate(dt);
        }
        internal void Destroy()
        {
            foreach (var body in bodies)
                if (body)
                    Object.Destroy(body.gameObject);
            if (hand)
                Object.Destroy(hand.gameObject);
            foreach (var wall in walls)
                if (wall.Value)
                    Object.Destroy(wall.Value);
        }
    }
}

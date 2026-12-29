using System;
using System.IO;
using System.Collections.Generic;
using UnityEngine;

namespace PlayLink
{
    // Chooses which moment of the host's clock the guest shows: the one a typical packet describes when it
    // arrives, so the guest is behind by the network delay and nothing else. Packets that come later than that,
    // and the gaps between them, are covered by predicting where everything is heading.
    internal sealed class Playback
    {
        const int Window = 60;
        // Longest gap between snapshots that is predicted. Objects wait after that.
        internal const float Reach = .1f;
        const float Usual = 1f / 60;
        readonly float[] late = new float[Window], sorted = new float[Window];
        int count, slot;
        float offset, lastHostTime, interval = Usual;
        public bool Started { get; private set; }
        public float Head { get; private set; }
        // How far the picture is behind the newest snapshot (positive) or ahead of it (negative).
        public float Delay => Started ? lastHostTime - Head : 0;
        // Time in which a wrong prediction is blended away. Rare snapshots need gentler corrections.
        public float Blend => Mathf.Clamp(.03f + .5f * interval, .035f, .08f);
        public void Reset()
        {
            count = slot = 0;
            offset = lastHostTime = Head = 0;
            interval = Usual;
            Started = false;
        }
        public void Arrived(float hostTime, float now)
        {
            if (Started)
                interval = Mathf.Lerp(interval, Mathf.Clamp(hostTime - lastHostTime, 0, .3f), .1f);
            lastHostTime = hostTime;
            late[slot] = now - hostTime;
            slot = (slot + 1) % Window;
            count = Math.Min(count + 1, Window);
            Array.Copy(late, sorted, count);
            Array.Sort(sorted, 0, count);
            offset = sorted[(count - 1) / 2];
            if (Started)
                return;
            Started = true;
            Head = now - offset;
        }
        public void Advance(float now, float elapsed)
        {
            if (!Started)
                return;
            elapsed = Mathf.Max(0, elapsed);
            float error = now - offset - (Head + elapsed);
            // Follow small changes in the network delay by running slightly faster or slower.
            Head += elapsed + (Mathf.Abs(error) > .3f ? error
                                                      : Mathf.Clamp(error, -.25f * elapsed, .25f * elapsed));
        }
    }

    public sealed partial class Session
    {
        sealed class Frame
        {
            public float time;
            public readonly Dictionary<int, Vector3[]> poses = new Dictionary<int, Vector3[]>();
            public readonly Dictionary<int, Vector3> missiles = new Dictionary<int, Vector3>();
        }
        readonly List<Frame> timeline = new List<Frame>();
        readonly Playback playback = new Playback();
        internal float PlaybackDelay => playback.Delay;
        bool newFrame;

        Frame BeginFrame(BinaryReader r)
        {
            // Unscaled time keeps running while the host is paused or in slow motion.
            float time = Number(r, 1e9f);
            if (timeline.Count > 0 && time < timeline[timeline.Count - 1].time)
                return null;
            var frame = new Frame { time = time };
            timeline.Add(frame);
            newFrame = true;
            playback.Arrived(time, Time.unscaledTime);
            return frame;
        }
        void ClearTimeline()
        {
            timeline.Clear();
            ResetDragAhead();
            playback.Reset();
            latestGuestWireSeq = 0;
        }
        // Moves further than this between two snapshots are teleports and must not be drawn as a slide.
        static bool Teleported(Vector3 a, Vector3 b) => ((Vector2)(a - b)).sqrMagnitude > 36;
        static Vector3 Blend(Vector3 a, Vector3 b, float t)
        {
            if (Teleported(a, b))
                return b;
            return new Vector3(Mathf.Lerp(a.x, b.x, t), Mathf.Lerp(a.y, b.y, t),
                               Mathf.LerpAngle(a.z, b.z, t));
        }
        static Vector3 Speed(Vector3 a, Vector3 b, float gap)
        {
            if (gap <= 0 || Teleported(a, b))
                return Vector3.zero;
            Vector2 move = b - a;
            float turn = Mathf.DeltaAngle(a.z, b.z);
            // Steps this small are mostly rounding. Taking them for movement would make resting objects tremble.
            return new Vector3(move.x, move.y) * (Mathf.Clamp01((move.magnitude - .002f) / .008f) / gap) +
                   Vector3.forward * (turn * Mathf.Clamp01((Mathf.Abs(turn) - .05f) / .3f) / gap);
        }
        readonly RaycastHit2D[] mapHits = new RaycastHit2D[4];
        // Stops a predicted object at floors and walls. Replicas take no part in the guest's physics, so only the
        // map itself is hit.
        Vector2 KeepOutOfMap(Vector2 from, Vector2 move, float radius)
        {
            float length = move.magnitude;
            var filter = new ContactFilter2D { useTriggers = false };
            int n = Physics2D.CircleCast(from, radius, move / length, filter, mapHits, length);
            for (int i = 0; i < n; i++)
            {
                var hit = mapHits[i];
                // Something it already touches must not hold it back from sliding along.
                if (hit.distance <= 0 || (hit.rigidbody && hit.rigidbody.bodyType != RigidbodyType2D.Static))
                    continue;
                Vector2 rest = move * (1 - hit.distance / length);
                move -= Mathf.Min(0, Vector2.Dot(rest, hit.normal)) * hit.normal;
                break;
            }
            return from + move;
        }
        static float Radius(Rigidbody2D body)
        {
            var sprite = body && body.TryGetComponent<SpriteRenderer>(out var r) ? r.sprite : null;
            if (!sprite)
                return .1f;
            Vector2 size = Vector2.Scale(sprite.bounds.extents, body.transform.lossyScale);
            return Mathf.Clamp(Mathf.Min(Mathf.Abs(size.x), Mathf.Abs(size.y)) * .9f, .02f, 5f);
        }
        void RenderWorld()
        {
            if (timeline.Count == 0)
                return;
            float elapsed = Time.unscaledDeltaTime;
            playback.Advance(Time.unscaledTime, elapsed);
            float head = playback.Head;
            // Two snapshots around the shown moment, or the last two if it is still ahead of them. The older of
            // those must be far enough back to tell a speed.
            int last = timeline.Count - 1, at = last;
            while (at > 1 && timeline[at - 1].time > head)
                at--;
            int before = Math.Max(0, at - 1);
            while (at == last && before > 0 && timeline[at].time - timeline[before].time < .012f)
                before--;
            timeline.RemoveRange(0, Math.Max(0, before - 2));
            at -= Math.Max(0, before - 2);
            before = Math.Min(before, 2);
            Frame a = timeline[before], b = timeline[at], latest = timeline[timeline.Count - 1];
            float gap = b.time - a.time;
            float t = gap > 0 ? Mathf.Clamp01((head - a.time) / gap) : 1;
            // Nothing moves on its own while the host is paused.
            float ahead = remotePaused || gap > .4f ? 0 : Mathf.Clamp(head - b.time, 0, Playback.Reach);
            float fade = Mathf.Exp(-elapsed / playback.Blend);
            bool fresh = newFrame;
            newFrame = false;
            foreach (var pair in items)
            {
                if (!b.poses.TryGetValue(pair.Key, out var to) &&
                    !latest.poses.TryGetValue(pair.Key, out to))
                    continue;
                if (!a.poses.TryGetValue(pair.Key, out var from) || from.Length != to.Length)
                    from = to;
                var x = pair.Value;
                if (x.still && !fresh)
                    continue;
                var bodies = x.bodies;
                bool first = x.drawn == null;
                if (first)
                {
                    x.drawn = new Vector3[bodies.Length];
                    x.speed = new Vector3[bodies.Length];
                    x.error = new Vector3[bodies.Length];
                    x.radius = new float[bodies.Length];
                }
                bool still = true;
                for (int i = 0; i < bodies.Length && i < to.Length; i++)
                {
                    var body = bodies[i];
                    if (!body)
                        continue;
                    if (body.simulated)
                        body.simulated = false;
                    // PPG's PhysicalBehaviour.Start and Global.set_Paused enable RigidbodyInterpolation2D.
                    // Disable it on guest replicas so Unity never fights LateUpdate transforms.
                    if (body.interpolation != RigidbodyInterpolation2D.None)
                        body.interpolation = RigidbodyInterpolation2D.None;
                    if (IsResizingLocally(body))
                    {
                        still = false;
                        continue;
                    }
                    var speed = from[i] == to[i] ? Vector3.zero : Speed(from[i], to[i], gap);
                    var pose = Blend(from[i], to[i], t);
                    if (ahead > 0 && speed != Vector3.zero)
                    {
                        Vector2 move = speed * ahead;
                        if (move.sqrMagnitude > .0025f)
                        {
                            if (x.radius[i] <= 0)
                                x.radius[i] = Radius(body);
                            pose = (Vector3)KeepOutOfMap(pose, move, x.radius[i]) + Vector3.forward * pose.z;
                        }
                        else
                            pose += (Vector3)move;
                        pose.z += speed.z * ahead;
                    }
                    // Large corrections, as after an outage, take longer so that they glide instead of leaping.
                    float size = ((Vector2)x.error[i]).magnitude;
                    var error = x.error[i] * (size > .3f ? Mathf.Exp(-elapsed / (playback.Blend + .06f * size)) : fade);
                    if (fresh && !first)
                    {
                        // The new snapshot changes the prediction. Start from where the old one would be now.
                        error = x.drawn[i] + x.speed[i] * elapsed - pose;
                        error.z = Mathf.DeltaAngle(0, error.z);
                        if (((Vector2)error).sqrMagnitude > 9)
                            error = Vector3.zero;
                    }
                    if (((Vector2)error).sqrMagnitude < 1e-6f && Mathf.Abs(error.z) < .05f)
                        error = Vector3.zero;
                    x.error[i] = error;
                    x.speed[i] = speed;
                    pose += error;
                    still &= speed == Vector3.zero && error == Vector3.zero;
                    x.drawn[i] = pose;
                    var tr = body.transform;
                    tr.SetPositionAndRotation(new Vector3(pose.x, pose.y, tr.position.z),
                                              Quaternion.Euler(0, 0, pose.z));
                }
                x.still = still;
            }
            foreach (var pair in missiles)
            {
                if (!pair.Value || !b.missiles.TryGetValue(pair.Key, out var to))
                    continue;
                if (!a.missiles.TryGetValue(pair.Key, out var from))
                    from = to;
                var pose = Blend(from, to, t) + Speed(from, to, gap) * ahead;
                pair.Value.transform.SetPositionAndRotation(new Vector3(pose.x, pose.y, 0),
                                                            Quaternion.Euler(0, 0, pose.z));
            }
            ApplyDragPrediction();
            ApplyDragLead(elapsed, head, fresh);
        }
        void ApplyDragPrediction()
        {
            if (!Global.main || !remotePaused)
                return;
            bool canPredict = intent >= 0 && InputSystem.Held("drag") && !blocked &&
                              Application.isFocused && !Global.main.GetPausedMenu() &&
                              !Global.ActiveUiBlock && !DialogBox.IsAnyDialogboxOpen;
            if (!canPredict || !Body(intent, intentPart, out var pauseBody) || !pauseBody)
                return;
            if (pauseBody.TryGetComponent<PhysicalBehaviour>(out var pausePhys) &&
                (!pausePhys.PauseDragOverride || pausePhys.TryGetComponent<FreezeBehaviour>(out _)))
                return;
            Vector2 target = InputSystem.Held("snap")
                                 ? (Vector2)(Utils.Snap(Global.main.MousePosition + WorldGridOffset.Offset,
                                                        1.2136364f * UserPreferenceManager.Current.GridSnap) -
                                             WorldGridOffset.Offset)
                                 : (Vector2)Global.main.MousePosition;
            Vector2 grabWorld = pauseBody.transform.TransformPoint(grabOffset);
            Vector2 delta = target - grabWorld;
            if (delta.sqrMagnitude <= 1e-8f || delta.sqrMagnitude >= 10000f)
                return;
            pauseBody.transform.position += (Vector3)delta;
            items[intent].still = false;
            if (sendingGroup && SelectionController.Main != null &&
                SelectionController.Main.SelectedObjects.Count > 1)
            {
                var sel = SelectionController.Main.SelectedObjects;
                for (int i = 0; i < sel.Count; i++)
                {
                    var sp = sel[i];
                    if (!sp || !sp.PauseDragOverride || sp.TryGetComponent<FreezeBehaviour>(out _))
                        continue;
                    var sb = sp.rigidbody;
                    if (!sb || sb == pauseBody)
                        continue;
                    sb.transform.position += (Vector3)delta;
                    if (Identify(sp, out int sid, out _))
                        items[sid].still = false;
                }
            }
        }
    }
}

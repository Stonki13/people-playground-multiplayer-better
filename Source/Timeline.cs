using System;
using System.IO;
using System.Collections.Generic;
using UnityEngine;

namespace PlayLink
{
    // Chooses which moment of the host's clock the guest shows. Packets arrive in bursts, so drawing each
    // snapshot on arrival makes objects stop and leap. Showing the world slightly late, by about as much as
    // packets are currently delayed, keeps the motion the host actually produced.
    internal sealed class Playback
    {
        const int Window = 60;
        const float MinDelay = .012f, MaxSpacing = .028f, Cushion = .004f, Most = .12f;
        readonly float[] late = new float[Window], sorted = new float[Window];
        int count, slot;
        bool hasLast;
        float offset, lastHostTime, avgInterval = 1f / 60, delay = MinDelay + Cushion,
                                    averageFrame = 1f / 60;
        public bool Started { get; private set; }
        public float Head { get; private set; }
        public float Delay => delay;
        public void Reset()
        {
            count = slot = 0;
            hasLast = false;
            offset = lastHostTime = Head = 0;
            avgInterval = averageFrame = 1f / 60;
            delay = MinDelay + Cushion;
            Started = false;
        }
        public void Arrived(float hostTime, float now)
        {
            if (hasLast)
            {
                float dt = hostTime - lastHostTime;
                if (dt > 0.002f && dt < 0.08f)
                    avgInterval = Mathf.Lerp(avgInterval, dt, dt < avgInterval ? .2f : .08f);
            }
            hasLast = true;
            lastHostTime = hostTime;
            late[slot] = now - hostTime;
            slot = (slot + 1) % Window;
            count = Math.Min(count + 1, Window);
            Array.Copy(late, sorted, count);
            Array.Sort(sorted, 0, count);
            // The quickest recent packet sets the clock. Smooth upward transitions when an old
            // minimum expires so playback head doesn't twitch every window cycle.
            float targetOffset = sorted[0];
            offset = !Started || targetOffset < offset ? targetOffset
                                                       : Mathf.Lerp(offset, targetOffset, .1f);
            // Cover 95th-percentile jitter + measured host snapshot spacing + small phase cushion
            // so moving objects almost never underrun and freeze on the newest sample.
            float usual = sorted[(count - 1) * 95 / 100] - offset;
            float spacing = Mathf.Clamp(avgInterval, MinDelay, MaxSpacing);
            float targetDelay = Mathf.Clamp(spacing + usual + Cushion, MinDelay, Most);
            delay = !Started || targetDelay >= delay ? targetDelay : Mathf.Lerp(delay, targetDelay, .12f);
            if (Started)
                return;
            Started = true;
            Head = hostTime;
        }
        public void Advance(float now, float elapsed, float newest)
        {
            if (!Started)
                return;
            float target = now - offset - delay, error = target - Head;
            // Hold exact 1.0x speed inside a ±4 ms deadband so tiny arrival jitter never pulses
            // velocity; outside it, correct gently through playback speed.
            float rate = 1f;
            if (error > .004f)
                rate = 1f + Mathf.Min((error - .004f) * 4f, 2f);
            else if (error < -.004f)
                rate = Mathf.Max(1f + (error + .004f) * 4f, .7f);
            // A single long render frame during catch-up must not spend the entire queued delay.
            // Adapt to sustained low frame rates, but spread isolated stalls over several paints.
            averageFrame = Mathf.Lerp(averageFrame, Mathf.Clamp(elapsed, .003f, .15f), .06f);
            float budget = Mathf.Max(.018f, averageFrame * 1.65f);
            float step = Mathf.Min(Mathf.Max(0, elapsed) * rate, budget);
            Head = error > 1.5f ? Math.Max(Head, target) : Head + step;
            Head = Math.Min(Head, newest);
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

        Frame BeginFrame(BinaryReader r)
        {
            // Unscaled time keeps running while the host is paused or in slow motion.
            float time = Number(r, 1e9f);
            if (timeline.Count > 0 && time < timeline[timeline.Count - 1].time)
                return null;
            var frame = new Frame { time = time };
            timeline.Add(frame);
            playback.Arrived(time, Time.unscaledTime);
            return frame;
        }
        void ClearTimeline()
        {
            timeline.Clear();
            playback.Reset();
        }
        // Moves further than this between two snapshots are teleports and must not be drawn as a slide.
        static Vector3 Blend(Vector3 a, Vector3 b, float t)
        {
            if (((Vector2)(a - b)).sqrMagnitude > 36)
                return b;
            return new Vector3(Mathf.Lerp(a.x, b.x, t), Mathf.Lerp(a.y, b.y, t),
                               Mathf.LerpAngle(a.z, b.z, t));
        }
        void RenderWorld()
        {
            if (timeline.Count == 0)
                return;
            playback.Advance(Time.unscaledTime, Time.unscaledDeltaTime, timeline[timeline.Count - 1].time);
            int passed = 0;
            while (passed + 2 < timeline.Count && timeline[passed + 1].time <= playback.Head)
                passed++;
            timeline.RemoveRange(0, passed);
            Frame a = timeline[0], b = timeline[Math.Min(1, timeline.Count - 1)];
            Frame latest = timeline[timeline.Count - 1];
            float t = b.time > a.time ? Mathf.Clamp01((playback.Head - a.time) / (b.time - a.time)) : 1;
            // Interpolate absolute world poses across the full world so dragged items, dismembered
            // limbs, attached wires, frozen anchors and multi-selected groups stay strictly aligned
            // with host physics (no fake translation lead that shifts detached sibling bodies).
            foreach (var pair in items)
            {
                if (!b.poses.TryGetValue(pair.Key, out var to) &&
                    !latest.poses.TryGetValue(pair.Key, out to))
                    continue;
                if (!a.poses.TryGetValue(pair.Key, out var from))
                    from = to;
                var bodies = pair.Value.bodies;
                for (int i = 0; i < bodies.Length && i < from.Length && i < to.Length; i++)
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
                        continue;
                    var pose = Blend(from[i], to[i], t);
                    var tr = body.transform;
                    tr.SetPositionAndRotation(new Vector3(pose.x, pose.y, tr.position.z),
                                              Quaternion.Euler(0, 0, pose.z));
                }
            }
            foreach (var pair in missiles)
            {
                if (!pair.Value || !b.missiles.TryGetValue(pair.Key, out var to))
                    continue;
                if (!a.missiles.TryGetValue(pair.Key, out var from))
                    from = to;
                var pose = Blend(from, to, t);
                pair.Value.transform.SetPositionAndRotation(new Vector3(pose.x, pose.y, 0),
                                                            Quaternion.Euler(0, 0, pose.z));
            }
        }
    }
}

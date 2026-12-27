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
        const float Least = .018f, Most = .12f;
        readonly float[] late = new float[Window], sorted = new float[Window];
        int count, slot;
        float offset, delay = Least, averageFrame = 1f / 60;
        public bool Started { get; private set; }
        public float Head { get; private set; }
        public float Delay => delay;
        public void Reset()
        {
            count = slot = 0;
            offset = Head = 0;
            delay = Least;
            averageFrame = 1f / 60;
            Started = false;
        }
        public void Arrived(float hostTime, float now)
        {
            late[slot] = now - hostTime;
            slot = (slot + 1) % Window;
            count = Math.Min(count + 1, Window);
            Array.Copy(late, sorted, count);
            Array.Sort(sorted, 0, count);
            // The quickest recent packet sets the clock. Older samples expire, which covers drift and new
            // routes.
            offset = sorted[0];
            float usual = sorted[(count - 1) * 80 / 100] - offset;
            delay = Mathf.Clamp(usual + Least, Least, Most);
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
            // Correct through playback speed. After a stall this replays the missed motion quickly.
            float rate = error > 0 ? 1 + Mathf.Min(error * 4, 2) : Mathf.Max(1 + error * 4, .7f);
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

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
        const float MinDelay = .012f, Cushion = .004f;
        // Most covers network jitter. A slow host adds its own frame time on top, up to MaxSpacing.
        const float Most = .12f, MaxSpacing = .3f, Usual = 1f / 60;
        readonly float[] late = new float[Window], wait = new float[Window], sorted = new float[Window];
        int count, slot;
        bool hasLast;
        float offset, lastHostTime, avgInterval = Usual, delay = MinDelay + Cushion,
                                    averageFrame = Usual;
        public bool Dragging;
        public bool Started { get; private set; }
        public float Head { get; private set; }
        public float Delay => delay;
        public void Reset()
        {
            count = slot = 0;
            hasLast = false;
            offset = lastHostTime = Head = 0;
            avgInterval = averageFrame = Usual;
            delay = MinDelay + Cushion;
            Started = false;
        }
        public void Arrived(float hostTime, float now)
        {
            float gap = hasLast ? Mathf.Clamp(hostTime - lastHostTime, 0, MaxSpacing) : 0;
            if (gap > .002f)
                avgInterval = Mathf.Lerp(avgInterval, gap, gap < avgInterval ? .2f : .08f);
            hasLast = true;
            lastHostTime = hostTime;
            late[slot] = now - hostTime;
            // How far behind the host the guest had to be to still have motion left when this arrived.
            wait[slot] = late[slot] + gap;
            slot = (slot + 1) % Window;
            count = Math.Min(count + 1, Window);
            Array.Copy(late, sorted, count);
            Array.Sort(sorted, 0, count);
            // The quickest recent packet sets the clock. Smooth upward transitions when an old
            // minimum expires so playback head doesn't twitch every window cycle.
            float targetOffset = sorted[0];
            offset = !Started || targetOffset < offset ? targetOffset
                                                       : Mathf.Lerp(offset, targetOffset, .1f);
            // Cover the wait for all but the slowest 5% of snapshots, so moving objects almost never
            // run out of motion and freeze, whether the network or the host's frame rate is slow.
            Array.Copy(wait, sorted, count);
            Array.Sort(sorted, 0, count);
            float needed = sorted[(count - 1) * 95 / 100] - offset + Cushion;
            float maxDelay = Dragging ? (0.055f + 1.0f * Mathf.Max(0, avgInterval - Usual))
                                      : (Most + 1.35f * Mathf.Max(0, avgInterval - Usual));
            float targetDelay = Mathf.Clamp(needed, MinDelay, maxDelay);
            delay = !Started || targetDelay >= delay
                        ? targetDelay
                        : Mathf.Lerp(delay, targetDelay, Dragging ? .24f : .12f);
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
                rate = 1f + Mathf.Min((error - .004f) * 4.5f, 1.5f);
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
        Vector2 dragPredOffset;
        int dragPredItem = -1;
        internal float PlaybackDelay => playback.Delay;

        Frame BeginFrame(BinaryReader r)
        {
            // Unscaled time keeps running while the host is paused or in slow motion.
            float time = Number(r, 1e9f);
            if (timeline.Count > 0 && time < timeline[timeline.Count - 1].time)
                return null;
            var frame = new Frame { time = time };
            timeline.Add(frame);
            playback.Dragging = intent >= 0;
            playback.Arrived(time, Time.unscaledTime);
            return frame;
        }
        void ClearTimeline()
        {
            timeline.Clear();
            playback.Reset();
            lastRenderedPoses.Clear();
            dragPredOffset = Vector2.zero;
            dragPredItem = -1;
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
                bool samePose = ReferenceEquals(from, to) && !pair.Value.first;
                if (samePose && lastRenderedPoses.TryGetValue(pair.Key, out var drawn) &&
                    ReferenceEquals(drawn, to))
                    continue;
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
                if (samePose)
                    lastRenderedPoses[pair.Key] = to;
                else
                    lastRenderedPoses.Remove(pair.Key);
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
            ApplyDragPrediction();
        }
        void ApplyDragPrediction()
        {
            if (!Global.main)
                return;
            // Only predict when the user is actively holding the real drag input (never pull toward
            // an unrelated MousePosition when automated tests drive SendPointer directly).
            bool canPredict = intent >= 0 && InputSystem.Held("drag") && !blocked &&
                              Application.isFocused && !Global.main.GetPausedMenu() &&
                              !Global.ActiveUiBlock && !DialogBox.IsAnyDialogboxOpen;
            if (remotePaused)
            {
                dragPredOffset = Vector2.zero;
                dragPredItem = -1;
                if (!canPredict || !Body(intent, intentPart, out var pauseBody) || !pauseBody)
                    return;
                if (pauseBody.TryGetComponent<PhysicalBehaviour>(out var pausePhys) &&
                    !pausePhys.PauseDragOverride)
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
                lastRenderedPoses.Remove(intent);
                if (sendingGroup && SelectionController.Main != null &&
                    SelectionController.Main.SelectedObjects.Count > 1)
                {
                    var sel = SelectionController.Main.SelectedObjects;
                    for (int i = 0; i < sel.Count; i++)
                    {
                        var sp = sel[i];
                        if (!sp || !sp.PauseDragOverride)
                            continue;
                        var sb = sp.rigidbody;
                        if (!sb || sb == pauseBody)
                            continue;
                        sb.transform.position += (Vector3)delta;
                        if (Identify(sp, out int sid, out _))
                            lastRenderedPoses.Remove(sid);
                    }
                }
                return;
            }
            float dt = Mathf.Clamp(Time.unscaledDeltaTime, 0.001f, 0.05f);
            if (canPredict && items.TryGetValue(intent, out var dragItem) &&
                intentPart >= 0 && intentPart < dragItem.bodies.Length)
            {
                var heldBody = dragItem.bodies[intentPart];
                var heldPhys = dragItem.parts[intentPart];
                if (heldBody && (!heldPhys || !heldPhys.TryGetComponent<FreezeBehaviour>(out _)))
                {
                    if (dragPredItem != intent)
                    {
                        dragPredItem = intent;
                        dragPredOffset = Vector2.zero;
                    }
                    Vector2 worldGrab = heldBody.transform.TransformPoint(grabOffset);
                    Vector2 rawPull = (Vector2)Global.main.MousePosition - worldGrab;
                    bool single = dragItem.bodies.Length == 1;
                    float gain = single ? 0.55f : 0.25f;
                    float maxLead = single ? 2.0f : 0.35f;
                    Vector2 desired = Vector2.ClampMagnitude(rawPull * gain, maxLead);
                    dragPredOffset = Vector2.Lerp(dragPredOffset, desired, 1f - Mathf.Exp(-24f * dt));
                }
                else
                {
                    dragPredOffset = Vector2.Lerp(dragPredOffset, Vector2.zero, 1f - Mathf.Exp(-22f * dt));
                }
            }
            else
            {
                dragPredOffset = Vector2.Lerp(dragPredOffset, Vector2.zero, 1f - Mathf.Exp(-22f * dt));
                if (dragPredOffset.sqrMagnitude < 1e-6f)
                {
                    dragPredOffset = Vector2.zero;
                    dragPredItem = -1;
                }
            }
            if (dragPredItem >= 0 && dragPredOffset.sqrMagnitude >= 1e-6f &&
                items.TryGetValue(dragPredItem, out var predItem) && predItem.root)
            {
                Vector3 shift = (Vector3)dragPredOffset;
                for (int i = 0; i < predItem.bodies.Length; i++)
                {
                    var pb = predItem.bodies[i];
                    if (!pb)
                        continue;
                    if (predItem.bodies.Length > 1)
                    {
                        var pp = predItem.parts[i];
                        if (pp && pp.TryGetComponent<FreezeBehaviour>(out _))
                            continue;
                        var pl = predItem.limbs[i];
                        if (pl && pl.IsDismembered && i != intentPart)
                            continue;
                    }
                    pb.transform.position += shift;
                }
                lastRenderedPoses.Remove(dragPredItem);
            }
        }
    }
}

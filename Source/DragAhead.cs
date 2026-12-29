using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace PlayLink
{
    // What a guest drags follows the guest's own mouse at once instead of after a round trip. The host stays in
    // charge: it says which mouse sample its physics has used, and the guest repeats the pull of all newer samples
    // from the last pose the host confirmed, with the same spring the host uses.
    public sealed partial class Session
    {
        struct DragSample
        {
            public float time;
            public Vector2 target;
            public bool held, turning;
            public float turn;
        }
        struct DragGuess
        {
            public float time;
            public Vector2 from, to;
        }
        const byte DragEcho = 51, DragWith = 52;
        const float DragMemory = 1.5f;
        readonly List<DragSample> dragInputs = new List<DragSample>();
        readonly List<DragGuess> guesses = new List<DragGuess>();
        readonly float[] pointerSent = new float[256];
        readonly float[] echoes = new float[31], echoSort = new float[31];
        int echoCount, echoSlot;
        float handTime;
        Vector2 handAhead, handSpeed;
        // Add this to a time on the host to get the moment on the guest whose mouse position had been used by then.
        float inputOffset;
        int leadItem = -1, leadPart;
        Vector2 leadGrab;
        float leadBack, followed, expected, lastGuess, replayCost;
        bool tooHeavy;
        internal float ReplayCost => replay == null ? 0 : replayCost;
        bool leadFresh;
        DragScene replay;
        DragGroup toldGroup;
        // What is on screen for every body in the replay, how fast it goes, and the correction still being blended.
        Vector3[] shown, shownSpeed, shownError, start, startSpeed;
        internal float DragTrust => expected > 0 ? Mathf.Clamp01(followed / expected) : 0;

        void ResetDragAhead()
        {
            dragInputs.Clear();
            guesses.Clear();
            echoCount = echoSlot = 0;
            inputOffset = handTime = 0;
            DropLead();
            DragScene.ForgetMap();
        }

        // Host: tell every guest which of their samples the picture now being sent already contains.
        void SendDragEchoes(float time)
        {
            // Sending can end a connection and with it a slot.
            RefreshDragSlotKeys();
            foreach (int key in dragSlotKeys.ToArray())
            {
                if (!dragSlots.TryGetValue(key, out var slot))
                    continue;
                if (slot.usedSeq == 0 || (slot.held < 0 && time < slot.echoDue))
                    continue;
                slot.echoDue = time + .1f;
                uint seq = slot.usedSeq;
                float age = Mathf.Max(0, (Time.time - slot.usedAt) / Mathf.Max(.01f, Time.timeScale));
                Vector2 ahead = Vector2.zero, speed = Vector2.zero;
                if (slot.dragBody && slot.draggerBody)
                {
                    ahead = slot.draggerBody.position -
                            slot.dragBody.GetRelativePoint(
                                Vector2.Scale(slot.offset, slot.dragBody.transform.lossyScale));
                    speed = slot.draggerBody.velocity;
                }
                if (age < 1)
                    SendTo(slot.peerId, DragEcho,
                           w =>
                           {
                               w.Write(Finite(time, 1e9f));
                               w.Write(seq);
                               w.Write(age);
                               Point(w, ahead);
                               Point(w, speed);
                           },
                           true);
            }
        }
        void MarkUsedSamples()
        {
            foreach (var slot in dragSlots.Values)
                if (slot.usedSeq != slot.seq)
                {
                    slot.usedSeq = slot.seq;
                    slot.usedAt = Time.fixedTime;
                }
        }
        readonly Dictionary<Rigidbody2D, KeyValuePair<int, int>> groupRefs =
            new Dictionary<Rigidbody2D, KeyValuePair<int, int>>();
        internal bool Tracked(Transform t)
        {
            for (; t; t = t.parent)
                if (ids.ContainsKey(t.gameObject))
                    return true;
            return false;
        }
        DragGroup CollectGroup(Rigidbody2D body)
        {
            groupRefs.Clear();
            foreach (var pair in items)
                for (int i = 0; i < pair.Value.bodies.Length; i++)
                    if (pair.Value.bodies[i])
                        groupRefs[pair.Value.bodies[i]] = new KeyValuePair<int, int>(pair.Key, i);
            return groupRefs.ContainsKey(body) ? DragGroup.Collect(body, groupRefs) : null;
        }
        // Host: what the held body is joined to. Ropes, fixed joints and muscles are only known here.
        void SendDragGroups(float now)
        {
            RefreshDragSlotKeys();
            foreach (int key in dragSlotKeys.ToArray())
            {
                if (!dragSlots.TryGetValue(key, out var slot))
                    continue;
                if (!slot.dragBody || now < slot.groupDue)
                    continue;
                var group = CollectGroup(slot.dragBody);
                slot.groupDue = now + .1f + .02f * (group == null ? 45 : group.parts.Count);
                uint gesture = slot.activeGesture;
                SendTo(slot.peerId, DragWith,
                       w =>
                       {
                           w.Write(gesture);
                           (group ?? new DragGroup()).Write(w);
                       });
            }
        }
        void ReadDragGroup(BinaryReader r)
        {
            uint told = r.ReadUInt32();
            var group = DragGroup.Read(r);
            if (told != gesture || leadItem < 0)
                return;
            toldGroup = group;
        }
        void ReadDragEcho(BinaryReader r)
        {
            float time = Number(r, 1e9f);
            uint seq = r.ReadUInt32();
            float age = Number(r);
            Vector2 ahead = Point(r), speed = Point(r);
            if (time >= handTime)
            {
                handTime = time;
                handAhead = Vector2.ClampMagnitude(ahead, 80);
                handSpeed = speed;
            }
            if (outgoing - seq >= (uint)pointerSent.Length || age < 0 || age > 1)
                return;
            echoes[echoSlot] = pointerSent[seq % 256] + age - time;
            echoSlot = (echoSlot + 1) % echoes.Length;
            echoCount = Math.Min(echoCount + 1, echoes.Length);
            Array.Copy(echoes, echoSort, echoCount);
            Array.Sort(echoSort, 0, echoCount);
            inputOffset = echoSort[(echoCount - 1) / 2];
            leadFresh = true;
        }

        // Called on every frame with what the mouse is doing, whether or not a packet is due.
        void TrackDrag(Vector2 target, bool held, bool turning, float turn)
        {
            float now = Time.unscaledTime;
            bool wasHeld = dragInputs.Count > 0 && dragInputs[dragInputs.Count - 1].held;
            if (!held && !wasHeld && leadItem < 0)
            {
                dragInputs.Clear();
                return;
            }
            if (held && (!wasHeld || leadItem != intent || leadPart != intentPart))
                BeginLead();
            dragInputs.Add(new DragSample { time = now, target = target, held = held, turning = turning,
                                            turn = turn });
            int old = 0;
            while (old + 1 < dragInputs.Count && dragInputs[old + 1].time < now - DragMemory)
                old++;
            dragInputs.RemoveRange(0, old);
        }
        void BeginLead()
        {
            DropLead();
            dragInputs.Clear();
            guesses.Clear();
            toldGroup = null;
            if (!items.TryGetValue(intent, out var x) || intentPart < 0 || intentPart >= x.bodies.Length ||
                !x.bodies[intentPart])
                return;
            leadItem = intent;
            leadPart = intentPart;
            leadGrab = grabOffset;
            leadBack = 0;
            handAhead = handSpeed = Vector2.zero;
            replayCost = 0;
            tooHeavy = false;
            // Start from the assumption that it can follow, and let the host's answers correct that.
            expected = followed = .02f;
            // Copies have no ropes or joints to other things. If there are any, wait for the host to describe them.
            foreach (var path in paths.Values)
                if (path.a.id == leadItem || path.b.id == leadItem)
                    return;
            foreach (var pin in pinVisuals.Values)
                if (pin.attach.id == leadItem)
                    return;
            toldGroup = CollectGroup(x.bodies[leadPart]);
        }
        IEnumerable<Rigidbody2D> FrozenNear(DragGroup group, Vector2 place)
        {
            foreach (var x in items.Values)
                foreach (var b in x.bodies)
                    if (b && ((Vector2)b.transform.position - place).sqrMagnitude < 900 &&
                        b.TryGetComponent<FreezeBehaviour>(out _) && !group.parts.Exists(p => p.real == b))
                        yield return b;
        }
        bool GroupPose(Frame frame, DragGroup.Part part, out Vector3 pose)
        {
            pose = Vector3.zero;
            if (!frame.poses.TryGetValue(part.id, out var poses) || part.index >= poses.Length)
                return false;
            pose = poses[part.index];
            return true;
        }
        // Builds the replay, or takes over new values if nothing was joined or cut since.
        bool PrepareReplay(Frame latest)
        {
            if (tooHeavy)
                return false;
            if (toldGroup == null)
                return replay != null;
            var group = toldGroup;
            toldGroup = null;
            if (replay != null && replay.group.SameShape(group))
            {
                replay.Update(group);
                leadFresh = true;
                return true;
            }
            int n = group.parts.Count, holding = -1;
            var poses = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                var part = group.parts[i];
                if (!Body(part.id, part.index, out part.real) || !GroupPose(latest, part, out poses[i]))
                    return replay != null;
                group.parts[i] = part;
                if (part.id == leadItem && part.index == leadPart)
                    holding = i;
            }
            if (holding < 0 || group.parts[holding].held)
            {
                // Too much to repeat on every frame, or it cannot move at all: show what the host shows.
                EndReplay();
                return false;
            }
            var old = replay;
            // Something that is no longer part of it goes back to the host's picture.
            if (old != null)
                foreach (var part in old.group.parts)
                    if (!group.parts.Exists(p => p.real == part.real))
                        HandBack(part);
            var oldShown = shown;
            var oldSpeed = shownSpeed;
            replay = DragScene.Create(group, poses, holding, leadGrab);
            if (replay == null)
            {
                replay = old;
                EndReplay();
                return false;
            }
            replay.AddWalls(FrozenNear(group, poses[holding]));
            shown = new Vector3[n];
            shownSpeed = new Vector3[n];
            shownError = new Vector3[n];
            start = new Vector3[n];
            startSpeed = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                var part = group.parts[i];
                var t = part.real.transform;
                shown[i] = new Vector3(t.position.x, t.position.y, t.eulerAngles.z);
                if (old != null)
                    for (int j = 0; j < old.group.parts.Count; j++)
                        if (old.group.parts[j].real == part.real)
                        {
                            shown[i] = oldShown[j];
                            shownSpeed[i] = oldSpeed[j];
                        }
            }
            old?.Destroy();
            leadFresh = true;
            return true;
        }
        // Passes what is still displaced to the normal correction, so that nothing jumps.
        void HandBack(DragGroup.Part part)
        {
            if (!part.real || !items.TryGetValue(part.id, out var x) || x.drawn == null ||
                part.index >= x.drawn.Length || x.bodies[part.index] != part.real)
                return;
            for (int j = 0; j < shown.Length; j++)
                if (replay.group.parts[j].real == part.real)
                {
                    var gap = shown[j] - x.drawn[part.index];
                    gap.z = Mathf.DeltaAngle(0, gap.z);
                    if (((Vector2)gap).sqrMagnitude < 36)
                    {
                        x.error[part.index] += gap;
                        x.drawn[part.index] += gap;
                        var t = part.real.transform;
                        t.SetPositionAndRotation(new Vector3(shown[j].x, shown[j].y, t.position.z),
                                                 Quaternion.Euler(0, 0, shown[j].z));
                    }
                    x.still = false;
                }
        }
        void EndReplay()
        {
            if (replay == null)
                return;
            foreach (var part in replay.group.parts)
                HandBack(part);
            replay.Destroy();
            replay = null;
        }
        void DropLead()
        {
            EndReplay();
            leadItem = -1;
        }

        // How much of the movement seen here at once did the host's physics really make later? Things that are
        // blocked by something this replay does not know are not led.
        void CheckGuesses(DragGroup.Part part, Frame latest)
        {
            float time = latest.time + inputOffset;
            int next = 0;
            while (next < guesses.Count && guesses[next].time <= time)
                next++;
            if (next == 0)
                return;
            var guess = guesses[next - 1];
            guesses.RemoveRange(0, next);
            if (!GroupPose(latest, part, out var pose) || time - guess.time > .05f)
                return;
            Vector2 want = guess.to - guess.from;
            Vector2 real = (Vector2)pose - guess.from;
            // Old evidence fades towards "it can follow", so that something that comes loose is led again soon.
            float keep = Mathf.Exp(-(time - lastGuess) / .12f);
            lastGuess = time;
            expected = Mathf.Lerp(.002f, expected, keep) + want.sqrMagnitude;
            followed = Mathf.Lerp(.002f, followed, keep) +
                       Mathf.Clamp(Vector2.Dot(want, real), -.2f * want.sqrMagnitude, want.sqrMagnitude);
        }

        void ApplyDragLead(float elapsed, float head, bool fresh)
        {
            if (leadItem < 0)
                return;
            if (remotePaused || echoCount == 0 || dragInputs.Count == 0 || !Body(leadItem, leadPart, out _))
            {
                DropLead();
                return;
            }
            int last = timeline.Count - 1, before = last;
            while (before > 0 && timeline[last].time - timeline[before].time < .012f)
                before--;
            Frame latest = timeline[last], older = timeline[before];
            if (!PrepareReplay(latest))
                return;
            var group = replay.group;
            int n = group.parts.Count, main = -1;
            for (int i = 0; i < n; i++)
            {
                var part = group.parts[i];
                if (!part.real || !GroupPose(latest, part, out start[i]))
                {
                    EndReplay();
                    return;
                }
                startSpeed[i] = GroupPose(older, part, out var was) ? Speed(was, start[i], latest.time - older.time)
                                                                    : Vector3.zero;
                if (part.id == leadItem && part.index == leadPart)
                    main = i;
            }
            if (fresh)
                CheckGuesses(group.parts[main], latest);

            bool holding = dragInputs[dragInputs.Count - 1].held;
            // After letting go, the picture returns from "now" to what the host has shown so far.
            if (!holding)
                leadBack += elapsed * .4f;
            float to = Time.unscaledTime - leadBack, from = latest.time + inputOffset;
            if (!holding && to <= head + inputOffset)
            {
                DropLead();
                return;
            }
            group.Unwind(start);
            float dt = Time.fixedDeltaTime, step = dt / Mathf.Max(.01f, Time.timeScale), rest = 1;
            // Never repeat more than a second, whatever the connection does.
            from = Mathf.Max(from, to - 50 * step);
            for (int i = 0; i < n; i++)
            {
                replay.Place(i, start[i], startSpeed[i], startSpeed[i].z);
                replay.before[i] = start[i];
            }
            replay.Hold(leadGrab, handAhead, handSpeed);
            if (fresh)
                replay.DropLooseWalls();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int rounds = Physics2D.velocityIterations, moves = Physics2D.positionIterations;
            Physics2D.velocityIterations = Math.Min(rounds, 48);
            Physics2D.positionIterations = Math.Min(moves, 48);
            try
            {
                int at = 0;
                for (float t = from; t < to; t += step)
                {
                    while (at + 1 < dragInputs.Count && dragInputs[at + 1].time <= t)
                        at++;
                    var input = dragInputs[at];
                    replay.Step(input.held, input.target, input.turning, input.turn, dt);
                    rest = Mathf.Min(1, (to - t) / step);
                }
            }
            finally
            {
                Physics2D.velocityIterations = rounds;
                Physics2D.positionIterations = moves;
            }
            // A single long frame says nothing about the work, so it only counts for a part.
            replayCost = Mathf.Lerp(replayCost, Mathf.Min(20, (float)watch.Elapsed.TotalMilliseconds), .1f);
            if (replayCost > 5)
            {
                // Too heavy for this computer. Smooth frames matter more than an early picture.
                EndReplay();
                tooHeavy = true;
                return;
            }
            float trust = DragTrust;
            for (int i = 0; i < n; i++)
            {
                var part = group.parts[i];
                if (part.held || !items.TryGetValue(part.id, out var x) || x.drawn == null ||
                    part.index >= x.drawn.Length)
                    continue;
                Vector3 a = replay.before[i], b = to > from ? replay.Now(i) : start[i];
                var pose = Vector3.Lerp(a, b, rest);
                var speed = (b - a) / step;
                if (to < from)
                    pose += startSpeed[i] * (to - from);
                var host = x.drawn[part.index];
                if (i == main && fresh)
                    guesses.Add(new DragGuess { time = to, from = host, to = pose });
                pose.z = host.z + Mathf.DeltaAngle(host.z, pose.z);
                pose = Vector3.Lerp(host, pose, trust);
                if (fresh || leadFresh)
                {
                    var error = shown[i] + shownSpeed[i] * elapsed - pose;
                    error.z = Mathf.DeltaAngle(0, error.z);
                    shownError[i] = ((Vector2)error).sqrMagnitude > 36 ? Vector3.zero : error;
                }
                shownError[i] *= Mathf.Exp(-elapsed / (.05f + .06f * ((Vector2)shownError[i]).magnitude));
                pose += shownError[i];
                shown[i] = pose;
                shownSpeed[i] = Vector3.ClampMagnitude(speed, 1e4f) * trust;
                var body = part.real.transform;
                body.SetPositionAndRotation(new Vector3(pose.x, pose.y, body.position.z), Quaternion.Euler(0, 0, pose.z));
                x.still = false;
            }
            leadFresh = false;
        }
    }
}

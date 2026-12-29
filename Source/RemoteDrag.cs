using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        sealed class DragSlot
        {
            public readonly int peerId;
            public GameObject draggerObj;
            public Rigidbody2D draggerBody, dragBody, pauseDragBody;
            public readonly List<Rigidbody2D> pauseDragGroup = new List<Rigidbody2D>();
            public HingeJoint2D dragJoint;
            public uint dragGesture, activeGesture;
            // The newest sample received, and the newest one that physics has used and since when.
            public uint seq, usedSeq;
            public float usedAt, echoDue, groupDue;
            public bool pauseDragNotified, pauseSnapInit, waitingForGroup, remoteControlRot;
            public float pauseTargetAngle, lastDrag, anchorAngle, turnSpeed;
            public int held = -1, part;
            public byte buttons;
            public Vector2 cursor, offset;

            public DragSlot(int peerId)
            {
                this.peerId = peerId;
            }
        }

        readonly Dictionary<int, DragSlot> dragSlots = new Dictionary<int, DragSlot>();
        readonly List<int> dragSlotKeys = new List<int>();

        DragSlot GetOrCreateDragSlot(int peerId)
        {
            if (peerId <= 0)
                peerId = 1;
            if (!dragSlots.TryGetValue(peerId, out var slot))
            {
                slot = new DragSlot(peerId);
                dragSlots[peerId] = slot;
            }
            return slot;
        }

        void RefreshDragSlotKeys()
        {
            dragSlotKeys.Clear();
            foreach (var k in dragSlots.Keys)
                dragSlotKeys.Add(k);
            dragSlotKeys.Sort();
        }

        const float DragTimeout = .85f;
        internal bool IsAnyPeerDragging
        {
            get
            {
                foreach (var slot in dragSlots.Values)
                    if (slot.held >= 0)
                        return true;
                return false;
            }
        }

        // Keep legacy single-peer fields synced with the lowest-peerId active drag
        // so Session.cs, GuestTools.cs, and NetworkLab (RemoteHold / RemotePosition) work unchanged.
        void SyncLegacyDragFields()
        {
            DragSlot primary = null;
            int bestId = int.MaxValue;
            foreach (var slot in dragSlots.Values)
            {
                if (slot.held >= 0 && slot.peerId < bestId)
                {
                    bestId = slot.peerId;
                    primary = slot;
                }
            }
            if (primary != null)
            {
                held = primary.held;
                part = primary.part;
                cursor = primary.cursor;
                offset = primary.offset;
                lastDrag = primary.lastDrag;
                activeGesture = primary.activeGesture;
                waitingForGroup = primary.waitingForGroup;
                anchorAngle = primary.anchorAngle;
                turnSpeed = primary.turnSpeed;
                remoteControlRot = primary.remoteControlRot;
            }
            else
            {
                held = -1;
                part = 0;
                remoteControlRot = false;
                turnSpeed = 0f;
            }
        }

        bool IsOtherSlotHolding(int excludePeerId, Rigidbody2D b)
        {
            if (!b)
                return false;
            foreach (var slot in dragSlots.Values)
            {
                if (slot.peerId == excludePeerId)
                    continue;
                if (slot.dragBody == b || slot.pauseDragBody == b || slot.pauseDragGroup.Contains(b))
                    return true;
            }
            return false;
        }

        bool CanDrag(DragSlot slot, out Rigidbody2D b)
        {
            b = null;
            if (!Host || !started || slot == null || slot.held < 0 ||
                Time.unscaledTime - slot.lastDrag > DragTimeout ||
                !Body(slot.held, slot.part, out b) || !b || !b.gameObject.activeInHierarchy ||
                b.GetComponentInChildren<Undraggable>())
                return false;
            if (b.TryGetComponent<PhysicalBehaviour>(out var phys) && phys.isDisintegrated)
                return false;
            return true;
        }

        void ReleasePhysicsDragger(DragSlot slot)
        {
            if (slot == null)
                return;
            if (slot.dragJoint)
            {
                slot.dragJoint.enabled = false;
                slot.dragJoint.connectedBody = null;
                Destroy(slot.dragJoint);
                slot.dragJoint = null;
            }
            if (slot.draggerBody)
            {
                slot.draggerBody.simulated = false;
                slot.draggerBody = null;
            }
            if (slot.draggerObj)
            {
                Destroy(slot.draggerObj);
                slot.draggerObj = null;
            }
            if (slot.dragBody)
            {
                var prev = slot.dragBody;
                slot.dragBody = null;
                if (!IsOtherSlotHolding(slot.peerId, prev))
                    prev.BroadcastMessage("OnPlayerDragEnd", SendMessageOptions.DontRequireReceiver);
            }
            slot.dragGesture = 0;
        }

        void ReleasePauseDrag(DragSlot slot)
        {
            if (slot == null || (!slot.pauseDragNotified && slot.pauseDragGroup.Count == 0))
                return;
            var prev = slot.pauseDragBody;
            slot.pauseDragNotified = false;
            slot.pauseDragBody = null;
            slot.pauseSnapInit = false;
            Rigidbody2D[] groupCopy = slot.pauseDragGroup.Count > 0 ? slot.pauseDragGroup.ToArray() : null;
            slot.pauseDragGroup.Clear();
            if (prev && !IsOtherSlotHolding(slot.peerId, prev))
                prev.BroadcastMessage("OnPlayerDragEnd", SendMessageOptions.DontRequireReceiver);
            if (groupCopy != null)
            {
                for (int i = 0; i < groupCopy.Length; i++)
                {
                    var gb = groupCopy[i];
                    if (gb && gb != prev && !IsOtherSlotHolding(slot.peerId, gb))
                        gb.BroadcastMessage("OnPlayerDragEnd", SendMessageOptions.DontRequireReceiver);
                }
            }
        }

        internal void ReleaseAllPauseDrags()
        {
            RefreshDragSlotKeys();
            for (int i = 0; i < dragSlotKeys.Count; i++)
                if (dragSlots.TryGetValue(dragSlotKeys[i], out var slot))
                    ReleasePauseDrag(slot);
        }

        internal Vector2 GetPeerCursor(int peerId)
        {
            if (peerCursors.TryGetValue(peerId, out var pc) && pc.hasData && !pc.inMenu)
                return pc.pos;
            if (dragSlots.TryGetValue(peerId, out var slot))
                return slot.cursor;
            return cursor;
        }

        internal uint GetPeerActiveGesture(int peerId)
        {
            return dragSlots.TryGetValue(peerId, out var slot) ? slot.activeGesture : activeGesture;
        }

        internal void ReleasePeerDrag(int peerId)
        {
            if (dragSlots.TryGetValue(peerId, out var slot))
            {
                slot.held = -1;
                slot.remoteControlRot = false;
                slot.turnSpeed = 0f;
                ReleasePhysicsDragger(slot);
                ReleasePauseDrag(slot);
                dragSlots.Remove(peerId);
            }
            SyncLegacyDragFields();
        }

        internal void ReleaseDragger()
        {
            RefreshDragSlotKeys();
            for (int i = 0; i < dragSlotKeys.Count; i++)
            {
                if (dragSlots.TryGetValue(dragSlotKeys[i], out var slot))
                {
                    ReleasePhysicsDragger(slot);
                    ReleasePauseDrag(slot);
                }
            }
            dragSlots.Clear();
            SyncLegacyDragFields();
        }

        void AttachDragger(DragSlot slot, Rigidbody2D b)
        {
            bool alreadyHolding = IsOtherSlotHolding(slot.peerId, b);
            ReleasePhysicsDragger(slot);
            ReleasePauseDrag(slot);

            Vector2 worldAnchor = b.transform.TransformPoint(slot.offset);
            slot.draggerObj = new GameObject("PlayLinkRemoteDragger_" + slot.peerId);
            slot.draggerObj.transform.position = new Vector3(worldAnchor.x, worldAnchor.y, 0f);
            slot.draggerObj.transform.rotation = Quaternion.identity;

            bool gentle = (slot.buttons & GentleDrag) != 0;
            var rb = slot.draggerObj.AddComponent<Rigidbody2D>();
            rb.bodyType = RigidbodyType2D.Dynamic;
            rb.gravityScale = 0f;
            rb.drag = gentle ? 15f : 150f;
            rb.angularDrag = gentle ? 15f : 150f;
            rb.freezeRotation = true;
            rb.interpolation = RigidbodyInterpolation2D.None;
            rb.mass = gentle ? 0.01f : Mathf.Max(0.01f, b.mass * 10f);
            rb.position = worldAnchor;
            rb.velocity = Vector2.zero;
            rb.angularVelocity = 0f;
            slot.draggerBody = rb;

            var joint = slot.draggerObj.AddComponent<HingeJoint2D>();
            joint.useMotor = false;
            joint.autoConfigureConnectedAnchor = false;
            joint.anchor = Vector2.zero;
            joint.connectedAnchor = slot.offset;
            joint.connectedBody = b;
            slot.dragJoint = joint;

            b.WakeUp();
            slot.dragBody = b;
            slot.dragGesture = slot.activeGesture;
            slot.groupDue = 0;
            if (!alreadyHolding)
                b.BroadcastMessage("OnPlayerDragStart", SendMessageOptions.DontRequireReceiver);
        }

        // Matches PPG DragTool.MoveToMouse() and GentleDragTool.MoveToMouse() time-integrated pull
        // strength 1:1 in FixedUpdate (sum(Time.deltaTime) == Time.fixedDeltaTime, including in Slow
        // Motion since Unity scales FixedUpdate step count by Time.timeScale), while avoiding
        // Update()-stacking force spikes and interpolation phase lag.
        void ApplyDraggerForce(DragSlot slot, Rigidbody2D b)
        {
            if (!slot.draggerBody || !slot.dragJoint)
                return;
            bool gentle = (slot.buttons & GentleDrag) != 0;
            float targetDrag = gentle ? 15f : 150f;
            if (slot.draggerBody.drag != targetDrag)
            {
                slot.draggerBody.drag = targetDrag;
                slot.draggerBody.angularDrag = targetDrag;
            }
            slot.draggerBody.mass = gentle ? 0.01f : Mathf.Max(0.01f, b.mass * 10f);
            Pull(slot.draggerBody, slot.dragJoint, b, slot.cursor, gentle, slot.remoteControlRot, slot.turnSpeed,
                 Time.fixedDeltaTime);
        }
        // One physics step of the hand. A guest repeats the same steps for its own drags, so keep them in here.
        internal static void Pull(Rigidbody2D hand, HingeJoint2D grip, Rigidbody2D b, Vector2 target, bool gentle,
                                  bool turning, float turn, float dt)
        {
            b.WakeUp();
            Vector2 rawDelta = target - hand.position;
            float stepScale = dt * 60f;
            Vector2 force;
            if (gentle)
            {
                // GentleDragTool: maxForce = 0.5f, DragStrengthFunction() = 0.008f,
                // coeff = 0.0001f * 19500000f * 0.008f = 1950f * 0.008f.
                Vector2 clamped = Vector2.ClampMagnitude(rawDelta, 0.5f);
                force = stepScale * (1950f * 0.008f) * clamped;
            }
            else
            {
                Vector2 clamped = Vector2.ClampMagnitude(rawDelta, 80f);
                force = 1950f * stepScale * hand.mass * clamped;
            }
            if (!float.IsNaN(force.x) && !float.IsInfinity(force.x) &&
                !float.IsNaN(force.y) && !float.IsInfinity(force.y))
                hand.AddForce(force);
            if (rawDelta.sqrMagnitude < 1f)
                hand.velocity *= gentle ? 0.2f : 0.9f;
            if (turning)
            {
                var motor = grip.motor;
                motor.maxMotorTorque = 1000f;
                motor.motorSpeed = turn;
                grip.motor = motor;
                grip.useMotor = true;
            }
            else
            {
                if (grip.useMotor)
                    grip.useMotor = false;
                if (rawDelta.sqrMagnitude < 0.25f && hand.velocity.sqrMagnitude < 1f)
                    b.angularVelocity *= Mathf.Exp(-8f * dt);
            }
        }

        internal void UpdateDragger()
        {
            if (!Host || !started || !Global.main || Global.main.Paused)
            {
                RefreshDragSlotKeys();
                for (int i = 0; i < dragSlotKeys.Count; i++)
                    if (dragSlots.TryGetValue(dragSlotKeys[i], out var s))
                        ReleasePhysicsDragger(s);
                return;
            }
            RefreshDragSlotKeys();
            for (int i = 0; i < dragSlotKeys.Count; i++)
            {
                if (!dragSlots.TryGetValue(dragSlotKeys[i], out var slot))
                    continue;
                ReleasePauseDrag(slot);
                if (!CanDrag(slot, out var b) || b.bodyType != RigidbodyType2D.Dynamic)
                {
                    ReleasePhysicsDragger(slot);
                    continue;
                }
                if (slot.dragBody != b || !slot.dragJoint || !slot.draggerBody ||
                    slot.dragGesture != slot.activeGesture)
                    AttachDragger(slot, b);
            }
        }

        internal void FixedDragger()
        {
            if (!Host || !started || !Global.main || Global.main.Paused)
                return;
            RefreshDragSlotKeys();
            for (int i = 0; i < dragSlotKeys.Count; i++)
            {
                if (!dragSlots.TryGetValue(dragSlotKeys[i], out var slot))
                    continue;
                if (!CanDrag(slot, out var b) || b.bodyType != RigidbodyType2D.Dynamic)
                {
                    ReleasePhysicsDragger(slot);
                    continue;
                }
                if (slot.dragBody != b || !slot.dragJoint || !slot.draggerBody ||
                    slot.dragGesture != slot.activeGesture)
                    AttachDragger(slot, b);
                ApplyDraggerForce(slot, b);
            }
        }

        void MoveHeld(bool paused)
        {
            if (!paused)
                return;
            RefreshDragSlotKeys();
            for (int i = 0; i < dragSlotKeys.Count; i++)
            {
                if (!dragSlots.TryGetValue(dragSlotKeys[i], out var slot))
                    continue;
                ReleasePhysicsDragger(slot);
                if (!CanDrag(slot, out var b) ||
                    (b.TryGetComponent<PhysicalBehaviour>(out var bp) && !bp.PauseDragOverride))
                {
                    ReleasePauseDrag(slot);
                    continue;
                }
                if (slot.waitingForGroup && !HasGroupForPeer(slot.peerId, slot.activeGesture))
                    continue;
                if (peers.TryGetValue(slot.peerId, out var checkPeer) &&
                    checkPeer.groupGesture != slot.activeGesture && checkPeer.dragGroup.Count > 0)
                    checkPeer.dragGroup.Clear();
                if (!slot.pauseDragNotified || slot.pauseDragBody != b)
                {
                    bool alreadyHolding = IsOtherSlotHolding(slot.peerId, b);
                    ReleasePauseDrag(slot);
                    slot.pauseDragBody = b;
                    slot.pauseDragNotified = true;
                    slot.pauseTargetAngle = b.transform.eulerAngles.z;
                    slot.pauseSnapInit = false;
                    if (!alreadyHolding)
                        b.BroadcastMessage("OnPlayerDragStart", SendMessageOptions.DontRequireReceiver);
                }
                if (peers.TryGetValue(slot.peerId, out var pausePeer) &&
                    pausePeer.groupGesture == slot.activeGesture && pausePeer.dragGroup.Count > 0)
                {
                    foreach (var gb in pausePeer.dragGroup)
                    {
                        if (!gb || gb == b ||
                            (gb.TryGetComponent<PhysicalBehaviour>(out var gbp) && !gbp.PauseDragOverride) ||
                            slot.pauseDragGroup.Contains(gb))
                            continue;
                        bool otherHolding = IsOtherSlotHolding(slot.peerId, gb);
                        slot.pauseDragGroup.Add(gb);
                        if (!otherHolding)
                            gb.BroadcastMessage("OnPlayerDragStart", SendMessageOptions.DontRequireReceiver);
                    }
                }
                float rotation;
                int angleSnap = (slot.buttons & SnapAngle) != 0 && UserPreferenceManager.Current != null
                                    ? UserPreferenceManager.Current.AngleSnap
                                    : 0;
                if (angleSnap > 0)
                {
                    if (!slot.pauseSnapInit)
                    {
                        slot.pauseTargetAngle = b.transform.eulerAngles.z;
                        float snapped = Utils.Snap(slot.pauseTargetAngle, angleSnap);
                        rotation = Mathf.DeltaAngle(slot.pauseTargetAngle, snapped);
                        slot.pauseTargetAngle = snapped;
                        slot.pauseSnapInit = true;
                    }
                    else
                    {
                        float nextAngleTarget = slot.pauseTargetAngle + slot.turnSpeed * Time.unscaledDeltaTime;
                        rotation = Mathf.DeltaAngle(Utils.Snap(slot.pauseTargetAngle, angleSnap),
                                                    Utils.Snap(nextAngleTarget, angleSnap));
                        slot.pauseTargetAngle = nextAngleTarget;
                    }
                }
                else
                {
                    slot.pauseSnapInit = false;
                    rotation = slot.turnSpeed * Time.unscaledDeltaTime;
                    slot.pauseTargetAngle = b.transform.eulerAngles.z + rotation;
                }
                Vector2 grabWorld = b.transform.TransformPoint(slot.offset);
                Vector2 movedPos = (Vector2)b.transform.position + (slot.cursor - grabWorld);
                Vector2 goal = slot.cursor + (Vector2)(Quaternion.Euler(0, 0, rotation) * (movedPos - slot.cursor));
                activeGesture = slot.activeGesture;
                MoveGroup(slot.peerId, b, goal, rotation);
                float nextAngle = b.transform.eulerAngles.z + rotation;
                b.transform.SetPositionAndRotation(new Vector3(goal.x, goal.y, b.transform.position.z),
                                                   Quaternion.Euler(0, 0, nextAngle));
            }
        }
    }
}

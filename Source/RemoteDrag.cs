using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        GameObject draggerObj;
        Rigidbody2D draggerBody, dragBody, pauseDragBody;
        HingeJoint2D dragJoint;
        uint dragGesture;
        bool pauseDragNotified, pauseSnapInit;
        float pauseTargetAngle;

        bool CanDrag(out Rigidbody2D b)
        {
            b = null;
            if (!Host || !started || held < 0 || Time.unscaledTime - lastDrag > .45f ||
                !Body(held, part, out b) || !b || !b.gameObject.activeInHierarchy ||
                b.GetComponentInChildren<Undraggable>())
                return false;
            if (b.TryGetComponent<PhysicalBehaviour>(out var phys) && phys.isDisintegrated)
                return false;
            return true;
        }
        void ReleasePhysicsDragger()
        {
            if (dragJoint)
            {
                dragJoint.enabled = false;
                dragJoint.connectedBody = null;
                Destroy(dragJoint);
                dragJoint = null;
            }
            if (draggerBody)
            {
                draggerBody.simulated = false;
                draggerBody = null;
            }
            if (draggerObj)
            {
                Destroy(draggerObj);
                draggerObj = null;
            }
            if (dragBody)
            {
                dragBody.BroadcastMessage("OnPlayerDragEnd", SendMessageOptions.DontRequireReceiver);
                dragBody = null;
            }
            dragGesture = 0;
        }
        void ReleasePauseDrag()
        {
            if (!pauseDragNotified)
                return;
            if (pauseDragBody)
                pauseDragBody.BroadcastMessage("OnPlayerDragEnd", SendMessageOptions.DontRequireReceiver);
            pauseDragNotified = false;
            pauseDragBody = null;
            pauseSnapInit = false;
        }
        internal void ReleaseDragger()
        {
            ReleasePhysicsDragger();
            ReleasePauseDrag();
        }
        void AttachDragger(Rigidbody2D b)
        {
            ReleaseDragger();
            Vector2 worldAnchor = b.transform.TransformPoint(offset);
            draggerObj = new GameObject("PlayLinkRemoteDragger");
            draggerObj.transform.position = new Vector3(worldAnchor.x, worldAnchor.y, 0f);
            draggerObj.transform.rotation = Quaternion.identity;
            draggerBody = draggerObj.AddComponent<Rigidbody2D>();
            draggerBody.bodyType = RigidbodyType2D.Dynamic;
            draggerBody.gravityScale = 0f;
            draggerBody.drag = 150f;
            draggerBody.angularDrag = 150f;
            draggerBody.freezeRotation = true;
            draggerBody.mass = Mathf.Max(0.01f, b.mass * 10f);
            draggerBody.position = worldAnchor;
            draggerBody.velocity = Vector2.zero;
            draggerBody.angularVelocity = 0f;
            dragJoint = draggerObj.AddComponent<HingeJoint2D>();
            dragJoint.autoConfigureConnectedAnchor = false;
            dragJoint.anchor = Vector2.zero;
            dragJoint.connectedAnchor = offset;
            dragJoint.connectedBody = b;
            dragJoint.useMotor = false;
            b.WakeUp();
            dragBody = b;
            dragGesture = activeGesture;
            b.BroadcastMessage("OnPlayerDragStart", SendMessageOptions.DontRequireReceiver);
        }
        void ApplyDraggerForce(Rigidbody2D b)
        {
            if (!draggerBody || !dragJoint)
                return;
            draggerBody.mass = Mathf.Max(0.01f, b.mass * 10f);
            b.WakeUp();
            Vector2 delta = Vector2.ClampMagnitude(cursor - draggerBody.position, 80f);
            // Match PPG DragTool.MoveToMouse (Time.deltaTime * 60f * 1950f * mass * delta) at any fixedDeltaTime.
            float stepScale = Mathf.Clamp(Time.fixedDeltaTime * 60f, 0.5f, 1.5f);
            draggerBody.AddForce(1950f * stepScale * draggerBody.mass * delta);
            if (delta.sqrMagnitude < 1f)
                draggerBody.velocity *= 0.9f;
        }
        // Matches PPG DragTool unpaused physics so dragging, A/D rotation and gun recoil behave natively.
        internal void UpdateDragger()
        {
            if (!Host || !started || !Global.main || Global.main.Paused)
            {
                ReleasePhysicsDragger();
                return;
            }
            ReleasePauseDrag();
            if (!CanDrag(out var b) || b.bodyType != RigidbodyType2D.Dynamic)
            {
                ReleasePhysicsDragger();
                return;
            }
            if (dragBody != b || !dragJoint || !draggerBody || dragGesture != activeGesture)
                AttachDragger(b);
        }
        internal void FixedDragger()
        {
            if (!Host || !started || !Global.main || Global.main.Paused)
                return;
            if (!CanDrag(out var b) || b.bodyType != RigidbodyType2D.Dynamic)
            {
                ReleasePhysicsDragger();
                return;
            }
            if (dragBody != b || !dragJoint || !draggerBody || dragGesture != activeGesture)
                AttachDragger(b);
            ApplyDraggerForce(b);
            Vector2 delta = Vector2.ClampMagnitude(cursor - draggerBody.position, 80f);
            if (remoteControlRot)
            {
                var motor = dragJoint.motor;
                motor.maxMotorTorque = 1000f;
                motor.motorSpeed = turnSpeed;
                dragJoint.motor = motor;
                dragJoint.useMotor = true;
            }
            else
            {
                if (dragJoint.useMotor)
                    dragJoint.useMotor = false;
                if (delta.sqrMagnitude < 0.25f && draggerBody.velocity.sqrMagnitude < 1f)
                    b.angularVelocity *= Mathf.Exp(-8f * Time.fixedDeltaTime);
            }
        }
        void MoveHeld(bool paused)
        {
            if (!paused)
                return;
            ReleasePhysicsDragger();
            if (!CanDrag(out var b) ||
                (b.TryGetComponent<PhysicalBehaviour>(out var bp) && !bp.PauseDragOverride))
            {
                ReleasePauseDrag();
                return;
            }
            // Fast cursor samples can overtake the reliable selection list.
            if (waitingForGroup && groupGesture != activeGesture)
                return;
            if (!pauseDragNotified || pauseDragBody != b)
            {
                ReleasePauseDrag();
                pauseDragBody = b;
                pauseDragNotified = true;
                pauseTargetAngle = b.transform.eulerAngles.z;
                pauseSnapInit = false;
                b.BroadcastMessage("OnPlayerDragStart", SendMessageOptions.DontRequireReceiver);
            }
            float rotation;
            int angleSnap = (buttons & SnapAngle) != 0 && UserPreferenceManager.Current != null
                                ? UserPreferenceManager.Current.AngleSnap
                                : 0;
            if (angleSnap > 0)
            {
                if (!pauseSnapInit)
                {
                    pauseTargetAngle = b.transform.eulerAngles.z;
                    float snapped = Utils.Snap(pauseTargetAngle, angleSnap);
                    rotation = Mathf.DeltaAngle(pauseTargetAngle, snapped);
                    pauseTargetAngle = snapped;
                    pauseSnapInit = true;
                }
                else
                {
                    float nextAngleTarget = pauseTargetAngle + turnSpeed * Time.unscaledDeltaTime;
                    rotation = Mathf.DeltaAngle(Utils.Snap(pauseTargetAngle, angleSnap),
                                                Utils.Snap(nextAngleTarget, angleSnap));
                    pauseTargetAngle = nextAngleTarget;
                }
            }
            else
            {
                pauseSnapInit = false;
                rotation = turnSpeed * Time.unscaledDeltaTime;
                pauseTargetAngle = b.transform.eulerAngles.z + rotation;
            }
            Vector2 grabWorld = b.transform.TransformPoint(offset);
            Vector2 movedPos = (Vector2)b.transform.position + (cursor - grabWorld);
            Vector2 goal = cursor + (Vector2)(Quaternion.Euler(0, 0, rotation) * (movedPos - cursor));
            MoveGroup(b, goal, rotation);
            float nextAngle = b.transform.eulerAngles.z + rotation;
            b.rotation = nextAngle;
            b.position = goal;
            b.transform.SetPositionAndRotation(new Vector3(goal.x, goal.y, b.transform.position.z),
                                               Quaternion.Euler(0, 0, nextAngle));
        }
    }
}

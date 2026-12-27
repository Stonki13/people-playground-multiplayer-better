using System;
using System.IO;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        const byte Down = 1, Right = 2, Using = 4, Away = 8, LockAngle = 16, SnapAngle = 32;
        static readonly Color Mint = new Color(.2f, 1f, .77f), Amber = new Color(1f, .67f, .23f);
        Texture2D arrow, ring;
        GUIStyle caption;
        bool hasRemote;
        uint outgoing, incoming;
        int intent = -1, intentPart, remoteTool = -1, previousIntent = -1, previousIntentPart,
            previousTool = -1;
        byte buttons, previousButtons;
        float pointerDue, dragMoveDue, lastSeen, clickAt = -1, nameDue;
        Vector2 shownCursor, grabOffset, lastSentTarget;
        float turnSpeed, grabAngle, anchorAngle, turn, lastSentTurn, rotRamp = 1f;
        bool controlRot, remoteControlRot;
        sbyte previousTurnDir;
        string remoteName;
        internal Vector2 RemotePosition => cursor;
        internal int RemoteHold => held;
        internal uint PointerCount => incoming;

        void ResetPointers()
        {
            turn = turnSpeed = lastSentTurn = 0;
            rotRamp = 1f;
            controlRot = remoteControlRot = false;
            previousTurnDir = 0;
            hasRemote = false;
            incoming = outgoing = 0;
            pointerDue = dragMoveDue = next = nameDue = 0;
            grabOffset = lastSentTarget = Vector2.zero;
            intent = previousIntent = held = remoteTool = previousTool = -1;
            intentPart = previousIntentPart = 0;
            clickAt = -1;
            buttons = previousButtons = 0;
            remoteName = null;
            cursor = shownCursor = Vector2.zero;
        }
        internal void FlushGrabPointer(Vector2 p)
        {
            if (intent < 0 || !Global.main || !Application.isFocused || blocked ||
                Global.main.GetPausedMenu() || Global.ActiveUiBlock || DialogBox.IsAnyDialogboxOpen)
                return;
            byte bits = Down;
            if (InputSystem.Held("context"))
                bits |= Right;
            if (InputSystem.Held("activateDirect"))
                bits |= Using;
            if (InputSystem.Held("snap"))
                bits |= SnapAngle;
            Vector2 target = InputSystem.Held("snap")
                                 ? (Vector2)(Utils.Snap((Vector3)p + WorldGridOffset.Offset,
                                                        1.2136364f * UserPreferenceManager.Current.GridSnap) -
                                             WorldGridOffset.Offset)
                                 : p;
            previousButtons = bits;
            previousIntent = intent;
            previousIntentPart = intentPart;
            previousTool = mode;
            previousTurnDir = 0;
            lastSentTarget = target;
            lastSentTurn = 0;
            dragMoveDue = Time.unscaledTime + .0075f;
            pointerDue = Time.unscaledTime + 1f / 60;
            SendPointer(target, bits, intent, intentPart, true);
        }
        void TickPointer()
        {
            if (remoteName == null && Time.unscaledTime >= nameDue)
            {
                nameDue = Time.unscaledTime + .5f;
                string name = link.Steam ? link.PeerName : null;
                if (!link.Steam)
                {
                    remoteName = Host ? "GUEST" : "HOST";
                }
                else if (!string.IsNullOrWhiteSpace(name))
                {
                    remoteName = name.Replace("\n", " ").Replace("\r", " ");
                    if (remoteName.Length > 22)
                        remoteName = remoteName.Substring(0, 22);
                }
            }
            byte bits = 0;
            if (!Application.isFocused || blocked || Global.main.GetPausedMenu() || Global.ActiveUiBlock ||
                DialogBox.IsAnyDialogboxOpen)
                bits = Away;
            else
            {
                if (InputSystem.Held("drag"))
                    bits |= Down;
                if (InputSystem.Held("context"))
                    bits |= Right;
                if (InputSystem.Held("activateDirect"))
                    bits |= Using;
            }
            if ((bits & Down) == 0 || mode >= 0)
            {
                intent = -1;
                if ((bits & Down) == 0)
                    startId = -1;
            }
            sbyte turnDir = 0;
            if (intent >= 0 && (bits & Away) == 0)
            {
                bool leftDown = InputSystem.Down("left"), rightDown = InputSystem.Down("right");
                bool leftHeld = InputSystem.Held("left"), rightHeld = InputSystem.Held("right");
                if (leftDown || rightDown)
                    rotRamp = 1f;
                if (leftHeld || rightHeld)
                {
                    rotRamp = Mathf.Min(rotRamp + Time.unscaledDeltaTime * 15f, 40f);
                    controlRot = true;
                }
                int dir = (leftHeld ? 1 : 0) - (rightHeld ? 1 : 0);
                bool fast = InputSystem.Held("fast");
                turn = dir * (fast ? 1000f : 250f) * rotRamp * 0.1f;
                turnDir = (sbyte)(dir * (fast ? 2 : 1));
                if (controlRot)
                    bits |= LockAngle;
                if (InputSystem.Held("snap"))
                    bits |= SnapAngle;
            }
            else
            {
                rotRamp = 1f;
                controlRot = false;
                turn = 0;
            }
            bool edge = bits != previousButtons || previousIntent != intent ||
                        previousIntentPart != intentPart || previousTool != mode ||
                        turnDir != previousTurnDir;
            bool dragging = intent >= 0 && (bits & Down) != 0 && (bits & Away) == 0;
            Vector2 target = Global.main.MousePosition;
            if (intent >= 0 && InputSystem.Held("snap"))
                target = Utils.Snap((Vector3)target + WorldGridOffset.Offset,
                                    1.2136364f * UserPreferenceManager.Current.GridSnap) -
                         WorldGridOffset.Offset;
            bool moved = dragging && ((target - lastSentTarget).sqrMagnitude > 1e-6f ||
                                      Mathf.Abs(turn - lastSentTurn) > 1e-2f);
            if (!edge && !moved && Time.unscaledTime < pointerDue)
                return;
            if (!edge && moved && Time.unscaledTime < dragMoveDue)
                return;
            float period = (bits & Away) != 0 ? .15f : 1f / 60;
            dragMoveDue = Time.unscaledTime + .0075f;
            pointerDue = edge || moved ? Time.unscaledTime + period
                                       : Mathf.Max(Time.unscaledTime, pointerDue + period);
            previousButtons = bits;
            previousIntent = intent;
            previousIntentPart = intentPart;
            previousTool = mode;
            previousTurnDir = turnDir;
            lastSentTarget = target;
            lastSentTurn = turn;
            SendPointer(target, bits, intent, intentPart, edge);
        }
        // Reliable edges and fresh samples carry the same complete intent. Reordering cannot resurrect a
        // grab.
        internal void SendPointer(Vector2 p, byte bits, int id, int index, bool edge)
        {
            Send(Move,
                 w =>
                 {
                     w.Write(++outgoing);
                     Point(w, p);
                     w.Write(bits);
                     w.Write((sbyte)mode);
                     w.Write(id);
                     w.Write(index);
                     // Even a later motion sample may be the first packet received after a stall.
                     Point(w, id >= 0 ? grabOffset : Vector2.zero);
                     w.Write(gesture);
                     w.Write(sendingGroup);
                     w.Write(grabAngle);
                     w.Write(turn);
                 },
                 !edge);
        }
        void ReadPointer(BinaryReader r)
        {
            uint sequence = r.ReadUInt32();
            if (hasRemote && !Link.Newer(sequence, incoming))
                return;
            Vector2 point = Point(r);
            byte bits = r.ReadByte();
            int tool = r.ReadSByte(), id = r.ReadInt32(), index = r.ReadInt32();
            var anchor = Vector2.ClampMagnitude(Point(r), 50f);
            if ((bits & ~buttons & (Down | Right | Using)) != 0)
                clickAt = Time.unscaledTime;
            if (!hasRemote || Time.unscaledTime - lastSeen > .35f || (point - cursor).sqrMagnitude > 100)
                shownCursor = point;
            hasRemote = true;
            lastSeen = Time.unscaledTime;
            incoming = sequence;
            cursor = point;
            buttons = bits;
            remoteTool = tool >= 0 && tool < Names.Length ? tool : -1;
            if (!Host)
                return;
            if ((bits & (Away | Down)) != Down || remoteTool >= 0 || !Body(id, index, out var body))
            {
                held = -1;
                remoteControlRot = false;
                turnSpeed = 0;
                ReleaseDragger();
                return;
            }
            activeGesture = r.ReadUInt32();
            waitingForGroup = r.ReadBoolean();
            anchorAngle = Number(r);
            turnSpeed = Mathf.Clamp(Number(r), -4000, 4000);
            remoteControlRot = (bits & LockAngle) != 0 || turnSpeed != 0;
            offset = anchor;
            held = id;
            part = index;
            lastDrag = lastSeen;
        }
        void AnimatePointer()
        {
            if (held >= 0 && (Time.unscaledTime - lastDrag > .45f || !Body(held, part, out _)))
            {
                held = -1;
                remoteControlRot = false;
                turnSpeed = 0;
                ReleaseDragger();
            }
            shownCursor = Vector2.Lerp(shownCursor, cursor, 1 - Mathf.Exp(-80 * Time.unscaledDeltaTime));
        }

        // Pixel coverage is generated once. The arrow's upper left corner is its world-space hot spot.
        static Texture2D Icon(bool circle)
        {
            const int n = 64;
            var tex = new Texture2D(n, n, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            var shape = new Vector2[] { new Vector2(2, 2),   new Vector2(49, 33), new Vector2(30, 36),
                                        new Vector2(42, 56), new Vector2(31, 62), new Vector2(20, 40),
                                        new Vector2(6, 54) };
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    var p = new Vector2(x + .5f, y + .5f);
                    float alpha;
                    if (circle)
                        alpha =
                            Mathf.Clamp01(2.5f - Mathf.Abs(Vector2.Distance(p, new Vector2(32, 32)) - 28));
                    else
                    {
                        bool inside = false;
                        for (int i = 0, j = shape.Length - 1; i < shape.Length; j = i++)
                        {
                            var a = shape[i];
                            var b = shape[j];
                            if ((a.y > p.y) != (b.y > p.y) &&
                                p.x < (b.x - a.x) * (p.y - a.y) / (b.y - a.y) + a.x)
                                inside = !inside;
                        }
                        alpha = inside ? 1 : 0;
                    }
                    tex.SetPixel(x, n - 1 - y, new Color(1, 1, 1, alpha));
                }
            tex.Apply(false, true);
            return tex;
        }
        void PaintPointers()
        {
            if (Event.current.type != EventType.Repaint || !Global.main.camera)
                return;
            if (!arrow)
            {
                arrow = Icon(false);
                ring = Icon(true);
            }
            if (caption == null)
                caption = new GUIStyle(
                    GUI.skin.label) { fontStyle = FontStyle.Bold, fontSize = 11, richText = false,
                                      alignment = TextAnchor.MiddleCenter, padding = new RectOffset() };
            var color = GUI.color;
            int depth = GUI.depth;
            GUI.depth = -200;
            if (hasRemote && Time.unscaledTime - lastSeen < 2)
            {
                Vector3 p =
                    Global.main.camera.WorldToScreenPoint(new Vector3(shownCursor.x, shownCursor.y, 0));
                string label = remoteName ?? (Host ? "GUEST" : "HOST");
                if (Time.unscaledTime - lastSeen > .5f)
                    label += "  ·  LAG";
                else if ((buttons & Away) != 0)
                    label += "  ·  AWAY";
                else if (remoteTool >= 0)
                    label += "  ·  " + Names[remoteTool];
                else if ((buttons & Using) != 0)
                    label += "  ·  F";
                else if ((buttons & Right) != 0)
                    label += "  ·  RMB";
                DrawPointer(new Vector2(p.x, Screen.height - p.y), Host ? Amber : Mint, buttons, clickAt,
                            label);
            }

            GUI.color = color;
            GUI.depth = depth;
        }
        void DrawPointer(Vector2 p, Color accent, byte flags, float click, string name)
        {
            var clipped = new Vector2(Mathf.Clamp(p.x, 14, Screen.width - 29),
                                      Mathf.Clamp(p.y, 14, Screen.height - 31));
            bool edge = name != null && (p.x < 0 || p.y < 0 || p.x > Screen.width || p.y > Screen.height);
            Matrix4x4 original = GUI.matrix;
            if (edge)
            {
                var dir = p - clipped;
                p = clipped;
                GUIUtility.RotateAroundPivot(Mathf.Atan2(dir.y, dir.x) * Mathf.Rad2Deg + 120, p);
            }
            if ((flags & Away) != 0)
                accent = Color.Lerp(accent, Color.gray, .72f);
            float age = Time.unscaledTime - click;
            if (age < .20f && name != null)
            {
                float radius = 12 + age * 52;
                GUI.color = accent;
                GUI.DrawTexture(new Rect(p.x - radius, p.y - radius, radius * 2, radius * 2), ring);
            }
            float size = ((flags & Down) != 0 ? 18 : 21) * Mathf.Clamp(Screen.height / 1080f, 1, 1.45f);
            GUI.color = new Color(.035f, .055f, .09f, .95f);
            GUI.DrawTexture(new Rect(p.x - 2, p.y - 2, size + 5, size + 5), arrow);
            GUI.color = accent;
            GUI.DrawTexture(new Rect(p.x, p.y, size, size), arrow);
            GUI.matrix = original;
            if (name == null)
                return;
            var text = new GUIContent(name);
            float width = caption.CalcSize(text).x + 14;
            var rect = new Rect(Mathf.Clamp(p.x + size * .7f, 3, Screen.width - width - 3),
                                p.y > Screen.height - 48 ? p.y - 23 : p.y + size * .75f, width, 19);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = Color.black;
            GUI.Label(rect, text, caption);
        }
    }
}

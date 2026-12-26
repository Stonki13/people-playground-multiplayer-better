using System;
using System.IO;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        const byte Down = 1, Right = 2, Using = 4, Away = 8;
        static readonly Color Mint = new Color(.2f, 1f, .77f), Amber = new Color(1f, .67f, .23f);
        Texture2D arrow, ring;
        GUIStyle caption;
        bool ownsCursor, previousVisible, hasRemote;
        uint outgoing, incoming;
        int intent = -1, intentPart, remoteTool = -1, previousIntent = -1, previousTool = -1;
        byte buttons, previousButtons;
        float pointerDue, lastSeen, clickAt = -1, localClick = -1;
        Vector2 shownCursor, grabOffset;
        string remoteName;
        internal Vector2 RemotePosition => cursor;
        internal int RemoteHold => held;
        internal uint PointerCount => incoming;

        void ResetPointers()
        {
            RestoreMouse();
            hasRemote = false;
            incoming = outgoing = 0;
            pointerDue = next = 0;
            grabOffset = Vector2.zero;
            intent = previousIntent = held = remoteTool = previousTool = -1;
            clickAt = localClick = -1;
            buttons = previousButtons = 0;
            remoteName = null;
            cursor = shownCursor = Vector2.zero;
        }
        void RestoreMouse()
        {
            if (ownsCursor)
                Cursor.visible = previousVisible;
            ownsCursor = false;
        }
        void OnDisable()
        {
            RestoreMouse();
        }
        void LocalMouse()
        {
            if (!started || !Application.isFocused || blocked || Global.main.GetPausedMenu() ||
                Global.ActiveUiBlock)
            {
                RestoreMouse();
                return;
            }
            if (!ownsCursor)
            {
                previousVisible = Cursor.visible;
                ownsCursor = true;
            }
            Cursor.visible = false;
        }
        void TickPointer()
        {
            LocalMouse();
            if (remoteName == null)
            {
                string name = link.Steam ? link.PeerName : null;
                remoteName = string.IsNullOrWhiteSpace(name) ? (Host ? "GUEST" : "HOST")
                                                             : name.Replace("\n", " ").Replace("\r", " ");
                if (remoteName.Length > 22)
                    remoteName = remoteName.Substring(0, 22);
            }
            byte bits = 0;
            if (!Application.isFocused || blocked || Global.main.GetPausedMenu() || Global.ActiveUiBlock)
                bits = Away;
            else
            {
                if (Input.GetMouseButton(0))
                    bits |= Down;
                if (Input.GetMouseButton(1))
                    bits |= Right;
                if (Input.GetKey(KeyCode.F))
                    bits |= Using;
            }
            if ((bits & Down) == 0 || mode >= 0)
            {
                intent = -1;
                if ((bits & Down) == 0)
                    startId = -1;
            }
            if ((bits & ~previousButtons & (Down | Right | Using)) != 0)
                localClick = Time.unscaledTime;
            bool edge = bits != previousButtons || previousIntent != intent || previousTool != mode;
            if (!edge && Time.unscaledTime < pointerDue)
                return;
            float period = (bits & Away) != 0 ? .15f : 1f / 60;
            pointerDue = Mathf.Max(Time.unscaledTime, pointerDue + period);
            if (edge)
                pointerDue = Time.unscaledTime + period;
            previousButtons = bits;
            previousIntent = intent;
            previousTool = mode;
            SendPointer(Global.main.MousePosition, bits, intent, intentPart, edge);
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
            var anchor = Vector2.ClampMagnitude(Point(r), 1.5f);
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
                return;
            }
            offset = anchor;
            held = id;
            part = index;
            lastDrag = lastSeen;
        }
        void AnimatePointer()
        {
            if (held >= 0 && (Time.unscaledTime - lastDrag > .45f || !Body(held, part, out _)))
                held = -1;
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
            if (ownsCursor)
                DrawPointer(new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y),
                            Host ? Mint : Amber, previousButtons, localClick, null);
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
            if (age < .28f || (flags & (Down | Right | Using)) != 0)
            {
                float radius = age < .28f ? 12 + age * 52 : 12;
                GUI.color = accent;
                GUI.DrawTexture(new Rect(p.x - radius, p.y - radius, radius * 2, radius * 2), ring);
            }
            float size = ((flags & Down) != 0 ? 23 : 27) * Mathf.Clamp(Screen.height / 1080f, 1, 1.45f);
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

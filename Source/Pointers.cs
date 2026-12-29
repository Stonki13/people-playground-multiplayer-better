using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        const byte PointerOp = 5;
        const byte Down = 1, Right = 2, Using = 4, Away = 8, LockAngle = 16, SnapAngle = 32, InMenu = 64,
                   GentleDrag = 128;

        // Subtle, high-contrast PPG-compatible palette (no neon slabs).
        static readonly Color[] PeerPalette = new Color[]
        {
            new Color(0.847f, 0.635f, 0.290f), // 0 Host  - warm brass
            new Color(0.357f, 0.659f, 0.608f), // 1       - muted teal
            new Color(0.416f, 0.608f, 0.820f), // 2       - steel blue
            new Color(0.769f, 0.431f, 0.431f), // 3       - muted coral
            new Color(0.561f, 0.710f, 0.420f), // 4       - sage green
            new Color(0.651f, 0.510f, 0.741f), // 5       - dusty violet
            new Color(0.788f, 0.549f, 0.369f), // 6       - copper
            new Color(0.404f, 0.690f, 0.769f), // 7       - slate cyan
            new Color(0.769f, 0.706f, 0.353f), // 8       - ochre
            new Color(0.722f, 0.478f, 0.620f), // 9       - mauve
            new Color(0.494f, 0.659f, 0.553f), // 10      - eucalyptus
            new Color(0.659f, 0.659f, 0.698f), // 11      - silver slate
        };

        internal static Color PeerColor(int peerId)
        {
            if (peerId < 0)
                return PeerPalette[0];
            return PeerPalette[peerId % PeerPalette.Length];
        }

        sealed class PeerCursor
        {
            public int peerId;
            public uint seq;
            public bool hasData;
            public bool inMenu;
            public byte buttons;
            public int tool = -1;
            public float lastSeen;
            public float clickAt = -1f;
            public Vector2 pos;
            public Vector2 shown;
            public string name;
        }

        readonly Dictionary<int, PeerCursor> peerCursors = new Dictionary<int, PeerCursor>();
        readonly List<int> peerCursorKeys = new List<int>();
        Texture2D arrow, ring;
        GUIStyle caption;
        bool hasRemote;
        uint outgoing, incoming, relayOutgoing;
        int intent = -1, intentPart, remoteTool = -1, previousIntent = -1, previousIntentPart,
            previousTool = -1;
        byte buttons, previousButtons, previousMenuButtons;
        float pointerDue, dragMoveDue, lastSeen, clickAt = -1, nameDue, menuPointerDue, menuMoveDue;
        Vector2 shownCursor, grabOffset, lastSentTarget, lastSentMenuPos;
        float turnSpeed, grabAngle, anchorAngle, turn, lastSentTurn, rotRamp = 1f;
        bool controlRot, remoteControlRot, hadMenuSent;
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
            // Clear only in-game world cursors / drags; keep menu cursor state cleanly refreshed.
            peerCursorKeys.Clear();
            foreach (var k in peerCursors.Keys)
                peerCursorKeys.Add(k);
            for (int i = 0; i < peerCursorKeys.Count; i++)
            {
                var pc = peerCursors[peerCursorKeys[i]];
                if (!pc.inMenu)
                    peerCursors.Remove(peerCursorKeys[i]);
            }
        }

        internal void OnPeerLeftDrag(int peerId)
        {
            peerCursors.Remove(peerId);
            ReleasePeerDrag(peerId);
        }

        static string SanitizeCursorName(string raw, int peerId)
        {
            string s = string.IsNullOrWhiteSpace(raw) ? (peerId == 0 ? "HOST" : "P" + peerId) : raw;
            s = s.Replace("\n", " ").Replace("\r", " ").Trim();
            if (s.Length > 22)
                s = s.Substring(0, 22);
            return s.Length == 0 ? (peerId == 0 ? "HOST" : "P" + peerId) : s;
        }

        string ResolvePeerName(int peerId)
        {
            if (link != null)
            {
                string n = link.GetPeerName(peerId);
                if (!string.IsNullOrWhiteSpace(n))
                    return SanitizeCursorName(n, peerId);
            }
            return peerId == 0 ? "HOST" : "P" + peerId;
        }

        string LocalCursorName()
        {
            if (link != null && !string.IsNullOrWhiteSpace(link.LocalName))
                return SanitizeCursorName(link.LocalName, link.LocalPeerId);
            try
            {
                if (SteamworksInitialiser.IsInitialised && Steamworks.SteamClient.IsLoggedOn)
                {
                    string n = Steamworks.SteamClient.Name;
                    if (!string.IsNullOrWhiteSpace(n))
                        return SanitizeCursorName(n, link != null ? link.LocalPeerId : 0);
                }
            }
            catch
            {
            }
            return Host ? "HOST" : "P" + (link != null ? link.LocalPeerId : 1);
        }

        byte[] BuildPointerRelayPacket(int senderId, uint seq, byte flags, sbyte tool, Vector2 pos, string name)
        {
            using (var s = new MemoryStream(64))
            using (var w = new BinaryWriter(s))
            {
                w.Write(PointerOp);
                w.Write((byte)Mathf.Clamp(senderId, 0, 255));
                w.Write(seq);
                w.Write(flags);
                w.Write(tool);
                Point(w, pos);
                w.Write(SanitizeCursorName(name, senderId));
                return s.ToArray();
            }
        }

        void UpdatePeerCursor(int peerId, uint seq, Vector2 point, byte flags, int tool, string name,
                              bool checkSeq)
        {
            if (peerId < 0 || peerId >= Link.MaxPlayers)
                return;
            if (!peerCursors.TryGetValue(peerId, out var pc))
            {
                pc = new PeerCursor { peerId = peerId };
                peerCursors[peerId] = pc;
            }
            bool wasInMenu = pc.inMenu;
            bool nowInMenu = (flags & InMenu) != 0;
            if (checkSeq && pc.hasData && wasInMenu == nowInMenu && !Link.Newer(seq, pc.seq))
                return;
            if ((flags & ~pc.buttons & (Down | Right | Using)) != 0)
                pc.clickAt = Time.unscaledTime;
            float snapSq = nowInMenu ? 0.35f : 100f;
            if (!pc.hasData || wasInMenu != nowInMenu || Time.unscaledTime - pc.lastSeen > .35f ||
                (point - pc.pos).sqrMagnitude > snapSq)
                pc.shown = point;
            pc.hasData = true;
            pc.inMenu = nowInMenu;
            pc.seq = seq;
            pc.pos = point;
            pc.buttons = flags;
            pc.tool = tool >= 0 && tool < Names.Length ? tool : -1;
            pc.lastSeen = Time.unscaledTime;
            if (!string.IsNullOrWhiteSpace(name))
                pc.name = SanitizeCursorName(name, peerId);
            else if (string.IsNullOrEmpty(pc.name))
                pc.name = ResolvePeerName(peerId);

            // Keep legacy single-peer fields synced for compatibility.
            if (peerId == (Host ? 1 : 0) || !hasRemote)
            {
                hasRemote = true;
                incoming = seq;
                lastSeen = pc.lastSeen;
                buttons = flags;
                remoteTool = pc.tool;
                remoteName = pc.name;
                clickAt = pc.clickAt;
                if (!nowInMenu)
                {
                    cursor = point;
                    shownCursor = pc.shown;
                }
            }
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
            if (Global.main.ToolControllerBehaviour &&
                Global.main.ToolControllerBehaviour.CurrentTool is GentleDragTool)
                bits |= GentleDrag;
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
            TrackDrag(target, (bits & GentleDrag) == 0, false, 0);
            SendPointer(target, bits, intent, intentPart, true);
        }

        void TickMenuPointer()
        {
            if (link == null || !link.Ready)
                return;
            byte bits = InMenu;
            if (!Application.isFocused)
                bits |= Away;
            else
            {
                if (Input.GetMouseButton(0))
                    bits |= Down;
                if (Input.GetMouseButton(1))
                    bits |= Right;
            }
            float w = Mathf.Max(1f, Screen.width);
            float h = Mathf.Max(1f, Screen.height);
            Vector2 norm = new Vector2(Mathf.Clamp01(Input.mousePosition.x / w),
                                       Mathf.Clamp01((h - Input.mousePosition.y) / h));
            bool edge = !hadMenuSent || bits != previousMenuButtons;
            bool moved = (norm - lastSentMenuPos).sqrMagnitude > 1e-6f;
            float now = Time.unscaledTime;
            if (!edge && !moved && now < menuPointerDue)
                return;
            if (!edge && moved && now < menuMoveDue)
                return;
            menuMoveDue = now + 1f / 45f;
            menuPointerDue = now + ((bits & Away) != 0 ? .25f : .2f);
            previousMenuButtons = bits;
            lastSentMenuPos = norm;
            hadMenuSent = true;
            byte[] pkt = BuildPointerRelayPacket(link.LocalPeerId, ++relayOutgoing, bits, -1, norm,
                                                 LocalCursorName());
            link.Send(pkt, !edge);
        }

        void TickPointer()
        {
            if (link == null || !link.Ready)
                return;
            if (!InMap || !started || !Global.main)
            {
                TickMenuPointer();
                return;
            }
            hadMenuSent = false;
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
                    remoteName = SanitizeCursorName(name, Host ? 1 : 0);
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
                if (Global.main.ToolControllerBehaviour &&
                    Global.main.ToolControllerBehaviour.CurrentTool is GentleDragTool)
                    bits |= GentleDrag;
            }
            if ((bits & Down) == 0 || mode >= 0)
            {
                intent = -1;
                // Keep startId alive through the mouse-up frame so Controls() -> WireInput() can complete the wire.
                if ((bits & Away) != 0 || mode < 0 || ((bits & Down) == 0 && !InputSystem.Up("drag")))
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
            if (Guest)
                TrackDrag(target, dragging && (bits & GentleDrag) == 0, controlRot, turn);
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
            if (Host)
            {
                byte[] pkt = BuildPointerRelayPacket(0, ++relayOutgoing, bits, (sbyte)mode, target,
                                                     LocalCursorName());
                link.Send(pkt, !edge);
            }
            else
            {
                SendPointer(target, bits, intent, intentPart, edge);
            }
        }

        // Reliable edges and fresh samples carry the same complete intent. Reordering cannot resurrect a grab.
        internal void SendPointer(Vector2 p, byte bits, int id, int index, bool edge)
        {
            pointerSent[++outgoing % 256] = Time.unscaledTime;
            Send(Move,
                 w =>
                 {
                     w.Write(outgoing);
                     Point(w, p);
                     w.Write(bits);
                     w.Write((sbyte)mode);
                     w.Write(id);
                     w.Write(index);
                     Point(w, id >= 0 ? grabOffset : Vector2.zero);
                     w.Write(gesture);
                     w.Write(sendingGroup);
                     w.Write(grabAngle);
                     w.Write(turn);
                 },
                 !edge);
        }

        internal void ReadPointerRelay(int senderPeerId, BinaryReader r)
        {
            if (link == null)
                return;
            int claimedPeer = r.ReadByte();
            uint seq = r.ReadUInt32();
            byte flags = r.ReadByte();
            sbyte tool = r.ReadSByte();
            Vector2 pos = Point(r);
            string name = r.ReadString();

            int peerId = Host ? senderPeerId : claimedPeer;
            if (peerId < 0 || peerId >= Link.MaxPlayers || peerId == link.LocalPeerId)
                return;
            if ((flags & InMenu) != 0)
            {
                pos.x = Mathf.Clamp01(pos.x);
                pos.y = Mathf.Clamp01(pos.y);
            }
            string cleanName = SanitizeCursorName(Host ? ResolvePeerName(peerId) : name, peerId);
            UpdatePeerCursor(peerId, seq, pos, flags, tool, cleanName, true);

            if (Host)
            {
                // Always overwrite peerId & name authoritatively before relaying to all other peers.
                byte[] relay = BuildPointerRelayPacket(peerId, seq, flags, tool, pos, cleanName);
                link.SendExcept(senderPeerId, relay, true);
            }
        }

        void ReadPointer(BinaryReader r)
        {
            ReadPointer(Host ? 1 : 0, r);
        }

        void ReadPointer(int peerId, BinaryReader r)
        {
            uint sequence = r.ReadUInt32();
            if (peerCursors.TryGetValue(peerId, out var existing) && existing.hasData &&
                !existing.inMenu && !Link.Newer(sequence, existing.seq))
                return;
            Vector2 point = Point(r);
            byte bits = (byte)(r.ReadByte() & ~InMenu);
            int tool = r.ReadSByte(), id = r.ReadInt32(), index = r.ReadInt32();
            var anchor = Vector2.ClampMagnitude(Point(r), 50f);
            bool isEdge = existing == null || existing.buttons != bits || existing.tool != tool;
            string pName = ResolvePeerName(peerId);
            UpdatePeerCursor(peerId, sequence, point, bits, tool, pName, false);

            if (!Host)
                return;

            // Relay in-game pointer sample to all other connected guests (0 extra packets in 2-player mode).
            if (link != null && link.PeerCount > 1)
            {
                byte[] relay = BuildPointerRelayPacket(peerId, sequence, bits, (sbyte)tool, point, pName);
                link.SendExcept(peerId, relay, !isEdge);
            }

            var slot = GetOrCreateDragSlot(peerId);
            slot.seq = sequence;
            slot.buttons = bits;
            slot.cursor = point;
            int validTool = tool >= 0 && tool < Names.Length ? tool : -1;
            if ((bits & (Away | Down)) != Down || validTool >= 0 || !Body(id, index, out _))
            {
                slot.held = -1;
                slot.remoteControlRot = false;
                slot.turnSpeed = 0f;
                ReleasePhysicsDragger(slot);
                ReleasePauseDrag(slot);
                SyncLegacyDragFields();
                return;
            }
            slot.activeGesture = r.ReadUInt32();
            slot.waitingForGroup = r.ReadBoolean();
            slot.anchorAngle = Number(r);
            slot.turnSpeed = Mathf.Clamp(Number(r), -4000f, 4000f);
            slot.remoteControlRot = (bits & LockAngle) != 0 || slot.turnSpeed != 0f;
            slot.offset = anchor;
            slot.held = id;
            slot.part = index;
            slot.lastDrag = Time.unscaledTime;
            SyncLegacyDragFields();
        }

        void AnimatePointer()
        {
            if (Host)
            {
                bool changed = false;
                RefreshDragSlotKeys();
                for (int i = 0; i < dragSlotKeys.Count; i++)
                {
                    if (!dragSlots.TryGetValue(dragSlotKeys[i], out var slot))
                        continue;
                    if (slot.held >= 0 && (Time.unscaledTime - slot.lastDrag > DragTimeout ||
                                           !Body(slot.held, slot.part, out _)))
                    {
                        slot.held = -1;
                        slot.remoteControlRot = false;
                        slot.turnSpeed = 0f;
                        ReleasePhysicsDragger(slot);
                        ReleasePauseDrag(slot);
                        changed = true;
                    }
                }
                if (changed)
                    SyncLegacyDragFields();
            }
            float lerp = 1f - Mathf.Exp(-80f * Time.unscaledDeltaTime);
            peerCursorKeys.Clear();
            foreach (var k in peerCursors.Keys)
                peerCursorKeys.Add(k);
            for (int i = 0; i < peerCursorKeys.Count; i++)
            {
                var pc = peerCursors[peerCursorKeys[i]];
                pc.shown = Vector2.Lerp(pc.shown, pc.pos, lerp);
            }
            shownCursor = Vector2.Lerp(shownCursor, cursor, lerp);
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

        void EnsureCursorAssets()
        {
            if (!arrow)
            {
                arrow = Icon(false);
                ring = Icon(true);
            }
            if (caption == null)
                caption = new GUIStyle(GUI.skin.label)
                {
                    fontStyle = FontStyle.Normal,
                    fontSize = 11,
                    richText = false,
                    alignment = TextAnchor.MiddleLeft,
                    padding = new RectOffset(6, 6, 0, 0)
                };
        }

        string CursorLabel(PeerCursor pc)
        {
            string label = pc.name ?? ResolvePeerName(pc.peerId);
            if (Time.unscaledTime - pc.lastSeen > .75f)
                label += "  LAG";
            else if ((pc.buttons & Away) != 0)
                label += "  AWAY";
            else if (!pc.inMenu)
            {
                if (pc.tool >= 0)
                    label += "  " + Names[pc.tool];
                else if ((pc.buttons & Using) != 0)
                    label += "  F";
                else if ((pc.buttons & Right) != 0)
                    label += "  RMB";
            }
            return label;
        }

        void PaintPointers()
        {
            if (Event.current.type != EventType.Repaint || !Global.main || !Global.main.camera)
                return;
            EnsureCursorAssets();
            var color = GUI.color;
            int depth = GUI.depth;
            GUI.depth = -200;
            float now = Time.unscaledTime;
            peerCursorKeys.Clear();
            foreach (var k in peerCursors.Keys)
                peerCursorKeys.Add(k);
            peerCursorKeys.Sort();
            for (int i = 0; i < peerCursorKeys.Count; i++)
            {
                var pc = peerCursors[peerCursorKeys[i]];
                if (!pc.hasData || pc.inMenu || now - pc.lastSeen >= 2f)
                    continue;
                Vector3 p = Global.main.camera.WorldToScreenPoint(new Vector3(pc.shown.x, pc.shown.y, 0));
                DrawPointer(new Vector2(p.x, Screen.height - p.y), PeerColor(pc.peerId), pc.buttons,
                            pc.clickAt, CursorLabel(pc), true);
            }
            GUI.color = color;
            GUI.depth = depth;
        }

        internal void RenderMainMenuCursors()
        {
            if (Event.current.type != EventType.Repaint || link == null || (!link.Ready && link.PeerCount == 0))
                return;
            EnsureCursorAssets();
            var color = GUI.color;
            int depth = GUI.depth;
            GUI.depth = -220;
            float now = Time.unscaledTime;
            peerCursorKeys.Clear();
            foreach (var k in peerCursors.Keys)
                peerCursorKeys.Add(k);
            peerCursorKeys.Sort();
            for (int i = 0; i < peerCursorKeys.Count; i++)
            {
                var pc = peerCursors[peerCursorKeys[i]];
                if (!pc.hasData || now - pc.lastSeen >= 2.5f)
                    continue;
                if (!pc.inMenu)
                    continue;
                Vector2 screenPos = new Vector2(pc.shown.x * Screen.width, pc.shown.y * Screen.height);
                DrawPointer(screenPos, PeerColor(pc.peerId), pc.buttons, pc.clickAt, CursorLabel(pc), false);
            }
            GUI.color = color;
            GUI.depth = depth;
        }

        void DrawPointer(Vector2 p, Color accent, byte flags, float click, string name, bool allowEdgeArrow)
        {
            var clipped = new Vector2(Mathf.Clamp(p.x, 14, Screen.width - 29),
                                      Mathf.Clamp(p.y, 14, Screen.height - 31));
            bool edge = allowEdgeArrow && name != null &&
                        (p.x < 0 || p.y < 0 || p.x > Screen.width || p.y > Screen.height);
            Matrix4x4 original = GUI.matrix;
            if (edge)
            {
                var dir = p - clipped;
                p = clipped;
                GUIUtility.RotateAroundPivot(Mathf.Atan2(dir.y, dir.x) * Mathf.Rad2Deg + 120, p);
            }
            if ((flags & Away) != 0)
                accent = Color.Lerp(accent, Color.gray, .68f);
            float age = Time.unscaledTime - click;
            if (age >= 0f && age < .20f && name != null)
            {
                float radius = 10 + age * 46;
                GUI.color = new Color(accent.r, accent.g, accent.b, 1f - age / .20f);
                GUI.DrawTexture(new Rect(p.x - radius, p.y - radius, radius * 2, radius * 2), ring);
            }
            float size = ((flags & Down) != 0 ? 16 : 19) * Mathf.Clamp(Screen.height / 1080f, 1, 1.35f);
            GUI.color = new Color(0.05f, 0.05f, 0.05f, 0.92f);
            GUI.DrawTexture(new Rect(p.x - 1.5f, p.y - 1.5f, size + 3.5f, size + 3.5f), arrow);
            GUI.color = accent;
            GUI.DrawTexture(new Rect(p.x, p.y, size, size), arrow);
            GUI.matrix = original;
            if (name == null)
                return;
            var text = new GUIContent(name);
            float width = caption.CalcSize(text).x + 6;
            var rect = new Rect(Mathf.Clamp(p.x + size * .72f, 3, Screen.width - width - 3),
                                p.y > Screen.height - 44 ? p.y - 21 : p.y + size * .72f, width, 18);
            // Crisp matte dark PPG tag with 1px border and left peer-color accent bar.
            GUI.color = new Color(0.227f, 0.227f, 0.227f, 0.95f); // #3A3A3A
            GUI.DrawTexture(new Rect(rect.x - 1, rect.y - 1, rect.width + 2, rect.height + 2),
                            Texture2D.whiteTexture);
            GUI.color = new Color(0.078f, 0.078f, 0.078f, 0.94f); // #141414
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = accent;
            GUI.DrawTexture(new Rect(rect.x, rect.y, 2f, rect.height), Texture2D.whiteTexture);
            GUI.color = (flags & Away) != 0 ? new Color(0.55f, 0.55f, 0.55f) : new Color(0.91f, 0.91f, 0.91f);
            GUI.Label(new Rect(rect.x + 2f, rect.y, rect.width - 2f, rect.height), text, caption);
        }
    }
}

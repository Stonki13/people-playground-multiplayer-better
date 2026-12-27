using System;
using System.IO;
using System.Linq;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        const float MenuWidth = 396f;
        const float HeaderHeight = 30f;
        const float Pad = 8f;
        const float Gap = 6f;
        const float ChatMaxWidth = 360f;
        const float ChatInputHeight = 24f;
        const float ChatVisibleSeconds = 8f;
        const float ChatFadeDuration = 1.5f;
        const int ChatMaxVisibleLines = 8;
        const string ChatControlName = "PlayLinkChatInput";

        enum MenuTab { Lobby = 0, Players = 1, Permissions = 2, Mods = 3 }
        MenuTab menuTab = MenuTab.Lobby;
        Vector2 listScroll;
        int permTargetPeerId;

        bool chatOpen, chatFocusPending, chatBlocked;
        int chatOpenFrame = -1, chatUnblockFrame = -1;
        string chatDraft = "";
        Global chatBlockedGlobal;

        Texture2D texBg, texPanel, texRowAlt, texBtn, texBtnHover, texBtnActive, texBtnPrimary;
        Texture2D texBorder, texBorderStrong, texDotOk, texDanger, texTextMain;
        Texture2D texChatBg, texChatInput;
        GUIStyle stWindow, stHeaderTitle, stHint, stStatus, stLabel, stLabelMuted, stLabelSmall;
        GUIStyle stBtn, stBtnSmall, stBtnSmallPrimary, stBtnSmallDanger, stBtnPrimary, stBtnDanger, stBtnToggleOn, stBtnToggleOff;
        GUIStyle stTab, stTabActive, stTabAlert, stCloseBtn, stWireBar, stBadge;
        GUIStyle stCornerBtn, stCornerActive;
        GUIStyle stChatInput, stChatText, stChatHint;

        static readonly Color ColBg = new Color(17f / 255f, 17f / 255f, 17f / 255f, 0.96f),
                              ColPanel = new Color(25f / 255f, 25f / 255f, 25f / 255f, 1f),
                              ColRowAlt = new Color(21f / 255f, 21f / 255f, 21f / 255f, 1f),
                              ColBtn = new Color(34f / 255f, 34f / 255f, 34f / 255f, 1f),
                              ColBtnPrimary = new Color(42f / 255f, 42f / 255f, 42f / 255f, 1f),
                              ColBtnHover = new Color(45f / 255f, 45f / 255f, 45f / 255f, 1f),
                              ColBtnActive = new Color(28f / 255f, 28f / 255f, 28f / 255f, 1f),
                              ColBorder = new Color(58f / 255f, 58f / 255f, 58f / 255f, 1f),
                              ColBorderStrong = new Color(92f / 255f, 92f / 255f, 92f / 255f, 1f),
                              ColText = new Color(232f / 255f, 232f / 255f, 232f / 255f, 1f),
                              ColMuted = new Color(136f / 255f, 136f / 255f, 136f / 255f, 1f),
                              ColDotOk = new Color(74f / 255f, 222f / 255f, 128f / 255f, 1f),
                              ColDanger = new Color(224f / 255f, 82f / 255f, 82f / 255f, 1f),
                              ColChatBg = new Color(17f / 255f, 17f / 255f, 17f / 255f, 0.80f),
                              ColChatInput = new Color(20f / 255f, 20f / 255f, 20f / 255f, 0.96f);

        static Texture2D Swatch(Color color)
        {
            var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            tex.SetPixel(0, 0, color);
            tex.Apply(false, true);
            return tex;
        }

        void EnsureMenuStyles()
        {
            if (texBg)
                return;
            texBg = Swatch(ColBg);
            texPanel = Swatch(ColPanel);
            texRowAlt = Swatch(ColRowAlt);
            texBtn = Swatch(ColBtn);
            texBtnPrimary = Swatch(ColBtnPrimary);
            texBtnHover = Swatch(ColBtnHover);
            texBtnActive = Swatch(ColBtnActive);
            texBorder = Swatch(ColBorder);
            texBorderStrong = Swatch(ColBorderStrong);
            texDotOk = Swatch(ColDotOk);
            texDanger = Swatch(ColDanger);
            texTextMain = Swatch(ColText);
            texChatBg = Swatch(ColChatBg);
            texChatInput = Swatch(ColChatInput);

            stWindow = new GUIStyle
            {
                normal = { background = texBg, textColor = ColText },
                padding = new RectOffset(0, 0, 0, 0),
                border = new RectOffset(0, 0, 0, 0)
            };
            stHeaderTitle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = ColText },
                padding = new RectOffset(0, 0, 0, 0)
            };
            stHint = new GUIStyle(GUI.skin.label)
            {
                fontSize = 10,
                alignment = TextAnchor.MiddleRight,
                normal = { textColor = ColMuted },
                padding = new RectOffset(0, 0, 0, 0)
            };
            stStatus = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = ColText },
                padding = new RectOffset(0, 0, 0, 0),
                clipping = TextClipping.Clip
            };
            stLabel = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = ColText },
                padding = new RectOffset(0, 0, 0, 0),
                clipping = TextClipping.Clip
            };
            stLabelMuted = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = ColMuted },
                padding = new RectOffset(0, 0, 0, 0),
                clipping = TextClipping.Clip
            };
            stLabelSmall = new GUIStyle(GUI.skin.label)
            {
                fontSize = 10,
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = ColMuted },
                padding = new RectOffset(0, 0, 0, 0),
                clipping = TextClipping.Clip
            };
            stBadge = new GUIStyle(GUI.skin.label)
            {
                fontSize = 10,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleRight,
                normal = { textColor = ColMuted },
                padding = new RectOffset(0, 0, 0, 0)
            };
            stBtn = new GUIStyle(GUI.skin.button)
            {
                fontSize = 11,
                alignment = TextAnchor.MiddleCenter,
                normal = { background = texBtn, textColor = ColText },
                hover = { background = texBtnHover, textColor = ColText },
                active = { background = texBtnActive, textColor = ColText },
                focused = { background = texBtn, textColor = ColText },
                padding = new RectOffset(6, 6, 0, 0),
                margin = new RectOffset(0, 0, 0, 0),
                border = new RectOffset(0, 0, 0, 0)
            };
            stBtnSmall = new GUIStyle(stBtn)
            {
                fontSize = 10,
                padding = new RectOffset(2, 2, 0, 0)
            };
            stBtnSmallPrimary = new GUIStyle(stBtnSmall)
            {
                fontStyle = FontStyle.Bold,
                normal = { background = texBtnPrimary, textColor = ColText },
                hover = { background = texBtnHover, textColor = ColText },
                active = { background = texBtnActive, textColor = ColText },
                focused = { background = texBtnPrimary, textColor = ColText }
            };
            stBtnSmallDanger = new GUIStyle(stBtnSmall)
            {
                normal = { background = texBtn, textColor = ColDanger },
                hover = { background = texBtnHover, textColor = ColDanger },
                active = { background = texBtnActive, textColor = ColDanger },
                focused = { background = texBtn, textColor = ColDanger }
            };
            stBtnPrimary = new GUIStyle(stBtn)
            {
                fontStyle = FontStyle.Bold,
                normal = { background = texBtnPrimary, textColor = ColText },
                hover = { background = texBtnHover, textColor = ColText },
                active = { background = texBtnActive, textColor = ColText },
                focused = { background = texBtnPrimary, textColor = ColText }
            };
            stBtnDanger = new GUIStyle(stBtn)
            {
                normal = { background = texBtn, textColor = ColDanger },
                hover = { background = texBtnHover, textColor = ColDanger },
                active = { background = texBtnActive, textColor = ColDanger },
                focused = { background = texBtn, textColor = ColDanger }
            };
            stBtnToggleOn = new GUIStyle(stBtn)
            {
                fontSize = 10,
                fontStyle = FontStyle.Bold,
                normal = { background = texBtnPrimary, textColor = ColText },
                hover = { background = texBtnHover, textColor = ColText },
                active = { background = texBtnActive, textColor = ColText },
                focused = { background = texBtnPrimary, textColor = ColText }
            };
            stBtnToggleOff = new GUIStyle(stBtn)
            {
                fontSize = 10,
                fontStyle = FontStyle.Bold,
                normal = { background = texPanel, textColor = ColDanger },
                hover = { background = texBtnHover, textColor = ColDanger },
                active = { background = texBtnActive, textColor = ColDanger },
                focused = { background = texPanel, textColor = ColDanger }
            };
            stTab = new GUIStyle(stBtn)
            {
                fontSize = 10,
                normal = { background = texPanel, textColor = ColMuted },
                hover = { background = texBtn, textColor = ColText },
                active = { background = texBtnHover, textColor = ColText },
                focused = { background = texPanel, textColor = ColMuted },
                padding = new RectOffset(2, 2, 0, 0)
            };
            stTabActive = new GUIStyle(stTab)
            {
                fontStyle = FontStyle.Bold,
                normal = { background = texBtnHover, textColor = ColText },
                hover = { background = texBtnHover, textColor = ColText },
                active = { background = texBtnHover, textColor = ColText },
                focused = { background = texBtnHover, textColor = ColText }
            };
            stTabAlert = new GUIStyle(stTab)
            {
                normal = { background = texPanel, textColor = ColDanger },
                hover = { background = texBtn, textColor = ColDanger },
                active = { background = texBtnHover, textColor = ColDanger },
                focused = { background = texPanel, textColor = ColDanger }
            };
            stCloseBtn = new GUIStyle(stBtn)
            {
                fontSize = 12,
                normal = { background = texPanel, textColor = ColMuted },
                hover = { background = texBtnHover, textColor = ColText },
                active = { background = texBtnActive, textColor = ColText },
                padding = new RectOffset(0, 0, 0, 1)
            };
            stWireBar = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = ColText },
                padding = new RectOffset(8, 8, 0, 0)
            };
            stCornerBtn = new GUIStyle(stBtn)
            {
                fontSize = 11,
                normal = { background = texPanel, textColor = ColText },
                hover = { background = texBtnHover, textColor = ColText },
                active = { background = texBtnActive, textColor = ColText },
                focused = { background = texPanel, textColor = ColText },
                padding = new RectOffset(10, 8, 0, 0)
            };
            stCornerActive = new GUIStyle(stCornerBtn)
            {
                fontStyle = FontStyle.Bold,
                padding = new RectOffset(18, 8, 0, 0)
            };
            stChatInput = new GUIStyle(GUI.skin.textField)
            {
                fontSize = 11,
                alignment = TextAnchor.MiddleLeft,
                normal = { background = texChatInput, textColor = ColText },
                hover = { background = texChatInput, textColor = ColText },
                focused = { background = texChatInput, textColor = ColText },
                active = { background = texChatInput, textColor = ColText },
                padding = new RectOffset(8, 8, 0, 0),
                margin = new RectOffset(0, 0, 0, 0),
                border = new RectOffset(0, 0, 0, 0),
                clipping = TextClipping.Clip
            };
            stChatText = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                richText = false,
                wordWrap = true,
                alignment = TextAnchor.UpperLeft,
                normal = { textColor = ColText },
                padding = new RectOffset(0, 0, 0, 0),
                margin = new RectOffset(0, 0, 0, 0)
            };
            stChatHint = new GUIStyle(GUI.skin.label)
            {
                fontSize = 10,
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = ColMuted },
                padding = new RectOffset(8, 8, 0, 0)
            };
        }

        void ClearMenuAssets()
        {
            ForceReleaseChatBlocker();
            Texture2D[] all = {
                texBg, texPanel, texRowAlt, texBtn, texBtnPrimary, texBtnHover, texBtnActive,
                texBorder, texBorderStrong, texDotOk, texDanger, texTextMain,
                texChatBg, texChatInput
            };
            for (int i = 0; i < all.Length; i++)
                if (all[i])
                    Destroy(all[i]);
            texBg = texPanel = texRowAlt = texBtn = texBtnPrimary = texBtnHover = texBtnActive = null;
            texBorder = texBorderStrong = texDotOk = texDanger = texTextMain = null;
            texChatBg = texChatInput = null;
        }

        void DrawFrame(Rect r, Texture2D fill, Texture2D borderTex = null)
        {
            if (fill)
                GUI.DrawTexture(r, fill);
            var b = borderTex ? borderTex : texBorder;
            GUI.DrawTexture(new Rect(r.x, r.y, r.width, 1f), b);
            GUI.DrawTexture(new Rect(r.x, r.yMax - 1f, r.width, 1f), b);
            GUI.DrawTexture(new Rect(r.x, r.y, 1f, r.height), b);
            GUI.DrawTexture(new Rect(r.xMax - 1f, r.y, 1f, r.height), b);
        }

        bool FlatButton(Rect r, string label, GUIStyle style, bool strongBorder = false)
        {
            bool clicked = GUI.Button(r, label, style);
            var b = strongBorder ? texBorderStrong : texBorder;
            GUI.DrawTexture(new Rect(r.x, r.y, r.width, 1f), b);
            GUI.DrawTexture(new Rect(r.x, r.yMax - 1f, r.width, 1f), b);
            GUI.DrawTexture(new Rect(r.x, r.y, 1f, r.height), b);
            GUI.DrawTexture(new Rect(r.xMax - 1f, r.y, 1f, r.height), b);
            return clicked;
        }

        static string ClipName(string text, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(text))
                return "";
            text = text.Replace("\n", " ").Replace("\r", " ").Trim();
            return text.Length > maxLen ? text.Substring(0, maxLen) : text;
        }

        void OpenManager()
        {
            try
            {
                var game = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                var manager = Path.Combine(game, @"Mods\PlayLink\PlayLink-Manager.exe");
                if (!File.Exists(manager))
                    throw new FileNotFoundException();
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    manager, "/game=\"" + game + "\"") { UseShellExecute = false });
            }
            catch (Exception)
            {
                Notify("Open PlayLink-Manager.exe to manage updates.");
            }
        }

        float MenuHeight()
        {
            if (link == null)
                return 170f;

            // Header(30) + border(1) + gap(6) + status(22) + gap(6) + tabs(24) + pad(8) = 97
            const float top = 97f;
            if (menuTab == MenuTab.Lobby)
            {
                if (friends != null && Host && link.InLobby)
                    return top + 188f + Pad;
                if (Host && link.Steam && link.InLobby)
                    return top + 116f + Pad;
                if (Host && !link.Steam)
                    return top + 84f + Pad;
                if (!Host && !started && !string.IsNullOrEmpty(activeMapId) &&
                    (status == null || !status.StartsWith("Missing map:")))
                    return top + 84f + Pad;
                if (!Host && !started && InMap)
                    return top + 84f + Pad;
                return top + 56f + Pad;
            }
            if (menuTab == MenuTab.Players)
                return top + 194f + Pad;
            if (menuTab == MenuTab.Permissions)
            {
                int rowCount = GetPermRowsFor(Host ? permTargetPeerId : 0).Length;
                float rowsH = rowCount * 21f + 2f;
                return top + (Host ? (22f + Gap + 22f + Gap + rowsH) : (16f + rowsH)) + Pad;
            }
            return top + 188f + Pad;
        }

        void DrawMainMenuCornerButton()
        {
            string label;
            bool showDot = false;
            float width;

            if (link == null && offer != null)
            {
                label = "PlayLink Invite";
                showDot = true;
                width = 112f;
            }
            else if (link != null && Host && link.InLobby)
            {
                label = "Lobby " + (1 + link.PeerCount) + "/" + Link.MaxPlayers;
                showDot = link.Ready;
                width = showDot ? 104f : 94f;
            }
            else if (link != null && link.Ready)
            {
                label = "Lobby";
                showDot = true;
                width = 76f;
            }
            else if (link != null)
            {
                label = Host ? "Lobby" : "Joining";
                width = 74f;
            }
            else
            {
                label = "PlayLink";
                width = 76f;
            }

            var rect = new Rect(Screen.width - width - 12f, 12f, width, 26f);
            if (FlatButton(rect, label, showDot ? stCornerActive : stCornerBtn, showDot))
                show = true;
            if (showDot)
                GUI.DrawTexture(new Rect(rect.x + 8f, rect.y + 10f, 6f, 6f), texDotOk);
        }

        void AcquireChatBlocker()
        {
            if (chatBlocked || !Global.main)
                return;
            Global.main.AddUiBlocker();
            chatBlockedGlobal = Global.main;
            chatBlocked = true;
        }

        void ForceReleaseChatBlocker()
        {
            chatOpen = false;
            chatFocusPending = false;
            chatDraft = "";
            chatOpenFrame = -1;
            chatUnblockFrame = -1;
            if (chatBlocked)
            {
                try
                {
                    if (Global.main && chatBlockedGlobal == Global.main)
                        Global.main.RemoveUiBlocker();
                }
                catch
                {
                }
                chatBlocked = false;
                chatBlockedGlobal = null;
            }
        }

        void CloseChatInput()
        {
            if (!chatOpen)
                return;
            chatOpen = false;
            chatFocusPending = false;
            chatDraft = "";
            chatOpenFrame = -1;
            chatUnblockFrame = Time.frameCount + 1;
            GUIUtility.keyboardControl = 0;
        }

        void TickChatOverlayState()
        {
            if (chatBlocked && (!Global.main || chatBlockedGlobal != Global.main))
            {
                chatOpen = false;
                chatFocusPending = false;
                chatDraft = "";
                chatBlocked = false;
                chatBlockedGlobal = null;
                chatUnblockFrame = -1;
            }
            if (link == null || !started || !InMap)
            {
                if (chatOpen || chatBlocked)
                    ForceReleaseChatBlocker();
                return;
            }
            if (!chatOpen && chatBlocked && chatUnblockFrame >= 0 &&
                Time.frameCount >= chatUnblockFrame && !Input.GetKey(KeyCode.Escape))
            {
                ForceReleaseChatBlocker();
            }
        }

        void DrawChatOverlay()
        {
            if (link == null || !started || !Global.main || !InMap)
                return;

            var ev = Event.current;
            float width = Mathf.Min(ChatMaxWidth, Mathf.Max(200f, Screen.width - 24f));
            float x = 12f;
            float inputY = Screen.height - 16f - ChatInputHeight;
            var inputRect = new Rect(x, inputY, width, ChatInputHeight);

            if (!chatOpen && ev.type == EventType.KeyDown &&
                (ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter) &&
                !Global.ActiveUiBlock && !DialogBox.IsAnyDialogboxOpen && !Global.main.GetPausedMenu())
            {
                chatOpen = true;
                chatFocusPending = true;
                chatOpenFrame = Time.frameCount;
                chatDraft = "";
                chatUnblockFrame = -1;
                AcquireChatBlocker();
                MarkChatRead();
                ev.Use();
            }

            if (chatOpen)
            {
                if (ev.type == EventType.KeyDown)
                {
                    if (ev.keyCode == KeyCode.Escape)
                    {
                        CloseChatInput();
                        ev.Use();
                    }
                    else if (ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter)
                    {
                        if (Time.frameCount > chatOpenFrame)
                        {
                            string text = (chatDraft ?? "").Trim();
                            if (text.Length > 0)
                                SendChat(text);
                            CloseChatInput();
                        }
                        ev.Use();
                    }
                    else if (ev.character == '\n' || ev.character == '\r')
                    {
                        ev.Use();
                    }
                }
                else if (ev.type == EventType.MouseDown && !inputRect.Contains(ev.mousePosition))
                {
                    CloseChatInput();
                }
            }

            var messages = GetChatMessages();
            float now = Time.realtimeSinceStartup;
            float cursorY = inputY - 6f;
            int drawn = 0;

            if (messages != null)
            {
                for (int i = messages.Length - 1; i >= 0 && drawn < ChatMaxVisibleLines; i--)
                {
                    var msg = messages[i];
                    float alpha = 1f;
                    if (!chatOpen)
                    {
                        float age = now - msg.Time;
                        if (age >= ChatVisibleSeconds)
                            continue;
                        if (age > ChatVisibleSeconds - ChatFadeDuration)
                            alpha = Mathf.Clamp01((ChatVisibleSeconds - age) / ChatFadeDuration);
                    }

                    string sender = msg.IsSystem ? "System" : ClipName(msg.Sender, 20);
                    string line = msg.IsSystem ? msg.Text : (sender + ": " + msg.Text);
                    var content = new GUIContent(line);
                    float textX = x + 16f;
                    float textW = width - 22f;
                    float textH = Mathf.Max(14f, stChatText.CalcHeight(content, textW));
                    float rowH = textH + 6f;
                    float rowY = cursorY - rowH;
                    if (rowY < 12f)
                        break;

                    var rowRect = new Rect(x, rowY, width, rowH);
                    var prevGuiColor = GUI.color;
                    GUI.color = new Color(1f, 1f, 1f, alpha);
                    GUI.DrawTexture(rowRect, texChatBg);
                    GUI.color = new Color(ColBorder.r, ColBorder.g, ColBorder.b, alpha * 0.5f);
                    GUI.DrawTexture(new Rect(rowRect.x, rowRect.y, 1f, rowRect.height), texTextMain);

                    Color dotColor = (msg.IsSystem || msg.PeerId < 0) ? ColMuted : PeerColor(msg.PeerId);
                    GUI.color = new Color(dotColor.r, dotColor.g, dotColor.b, alpha);
                    GUI.DrawTexture(new Rect(x + 6f, rowY + 7f, 6f, 6f), texTextMain);

                    GUI.color = new Color(1f, 1f, 1f, alpha);
                    var prevTextCol = stChatText.normal.textColor;
                    stChatText.normal.textColor = msg.IsSystem ? ColMuted : ColText;
                    GUI.Label(new Rect(textX, rowY + 3f, textW, textH), content, stChatText);
                    stChatText.normal.textColor = prevTextCol;
                    GUI.color = prevGuiColor;

                    cursorY = rowY - 2f;
                    drawn++;
                }
            }

            if (chatOpen)
            {
                DrawFrame(inputRect, texChatInput, texBorderStrong);
                GUI.SetNextControlName(ChatControlName);
                chatDraft = GUI.TextField(inputRect, chatDraft, 160, stChatInput);
                if (string.IsNullOrEmpty(chatDraft))
                    GUI.Label(inputRect, "Message (Enter to send, Esc to cancel)", stChatHint);
                if (chatFocusPending)
                {
                    GUI.FocusControl(ChatControlName);
                    if (ev.type == EventType.Repaint && GUI.GetNameOfFocusedControl() == ChatControlName)
                        chatFocusPending = false;
                }
            }
        }

        void OnGUI()
        {
            if (Global.main && started)
                PaintPointers();
            if (link != null && link.Ready && !InMap)
                RenderMainMenuCursors();
            EnsureMenuStyles();
            TickChatOverlayState();
            DrawChatOverlay();
            if (!show)
            {
                if (Global.main && started && mode >= 0 && Guest)
                {
                    var bar = new Rect(Screen.width * .5f - 175f, 10f, 350f, 24f);
                    DrawFrame(bar, texBg);
                    GUI.Label(bar, Names[mode] + " Wire   B: Next   Backspace: Drag   Del: Cut", stWireBar);
                }
                else if (!Global.main)
                {
                    DrawMainMenuCornerButton();
                }
                return;
            }
            if (link == null && menuTab != MenuTab.Lobby)
                menuTab = MenuTab.Lobby;
            panel.width = MenuWidth;
            panel.height = MenuHeight();
            panel = GUI.Window(189274, panel, Window, GUIContent.none, stWindow);
        }

        void DrawStatusLine(float y)
        {
            var rect = new Rect(Pad, y, MenuWidth - Pad * 2f, 22f);
            DrawFrame(rect, texPanel);

            bool connected = link != null && link.Ready;
            bool danger = false;
            string text;

            if (toast != null && Time.realtimeSinceStartup < toastUntil)
            {
                text = toast;
            }
            else if (started)
            {
                string role = Host ? "Host" : "Guest";
                string net = link.Steam ? "Steam" : "LAN";
                string count = Host ? ((1 + link.PeerCount) + "/" + Link.MaxPlayers + "  ") : "";
                text = role + "  " + net + "  " + count + items.Count + " obj  " + WireCount + " wires";
                if (Guest && remotePaused)
                    text += "  PAUSED";
            }
            else if (connected)
            {
                if (Host)
                {
                    if (!InMap)
                        text = "Select a map  (" + (1 + link.PeerCount) + "/" + Link.MaxPlayers + ")";
                    else
                        text = "Waiting for players on " +
                               (string.IsNullOrEmpty(activeMapName) ? "map" : ClipName(activeMapName, 18));
                }
                else if (loadingMapId != null)
                {
                    text = "Loading " +
                           (string.IsNullOrEmpty(loadingMapName) ? "map" : ClipName(loadingMapName, 20));
                }
                else if (!string.IsNullOrEmpty(activeMapId))
                {
                    if (status != null && status.StartsWith("Missing map:"))
                    {
                        text = status;
                        danger = true;
                    }
                    else
                    {
                        text = "Host map: " + ClipName(activeMapName, 20);
                    }
                }
                else
                {
                    text = "Waiting for host map";
                }
            }
            else if (link != null)
            {
                text = string.IsNullOrEmpty(link.Status) ? "Connecting" : link.Status;
            }
            else
            {
                bool hasAlert = !string.IsNullOrEmpty(status) &&
                                status != "Ready in Main Menu" &&
                                status != "Choose a map to play" &&
                                status != "Offline";
                text = hasAlert ? status : "Offline";
                danger = hasAlert;
            }

            float textX = rect.x + 8f;
            if (connected)
            {
                GUI.DrawTexture(new Rect(rect.x + 7f, rect.y + 8f, 6f, 6f), texDotOk);
                textX = rect.x + 19f;
            }
            var prev = stStatus.normal.textColor;
            stStatus.normal.textColor = danger ? ColDanger : (connected ? ColText : ColMuted);
            GUI.Label(new Rect(textX, rect.y, rect.xMax - textX - 6f, rect.height), text, stStatus);
            stStatus.normal.textColor = prev;
        }

        void DrawTabs(float y)
        {
            float inner = MenuWidth - Pad * 2f;
            float w = inner * 0.25f;
            int missing = MissingModCount;
            string[] names = {
                "Lobby",
                "Players",
                "Permissions",
                missing > 0 ? ("Mods (" + missing + ")") : "Mods"
            };
            for (int i = 0; i < 4; i++)
            {
                var r = new Rect(Pad + i * w, y, i == 3 ? inner - w * 3f : w + 1f, 24f);
                bool active = (int)menuTab == i;
                var style = active ? stTabActive : (i == 3 && missing > 0 ? stTabAlert : stTab);
                if (FlatButton(r, names[i], style))
                {
                    if (menuTab != (MenuTab)i)
                    {
                        menuTab = (MenuTab)i;
                        listScroll = Vector2.zero;
                        if (menuTab != MenuTab.Lobby)
                            friends = null;
                    }
                }
                if (active)
                    GUI.DrawTexture(new Rect(r.x + 1f, r.yMax - 2f, r.width - 2f, 2f), texTextMain);
            }
        }

        void DrawOffline(float y)
        {
            float inner = MenuWidth - Pad * 2f;
            float half = (inner - Gap) * 0.5f;

            if (!lan)
            {
                if (FlatButton(new Rect(Pad, y, inner, 30f), "Host Lobby (12 Slots)", stBtnPrimary, true))
                    SteamStart(0);
                y += 30f + Gap;

                bool hasOffer = offer != null;
                if (FlatButton(new Rect(Pad, y, inner, 28f),
                               hasOffer ? "Accept Invite" : "Join Lobby ID (Clipboard)",
                               hasOffer ? stBtnPrimary : stBtn, hasOffer))
                {
                    if (ulong.TryParse(offer ?? GUIUtility.systemCopyBuffer, out var id) && id != 0)
                        SteamStart(id);
                    else
                        status = "Copy a lobby ID or accept a Steam invite";
                }
                y += 28f + Gap;

                if (FlatButton(new Rect(Pad, y, half, 26f), "LAN", stBtn))
                    lan = true;
                if (FlatButton(new Rect(Pad + half + Gap, y, half, 26f), "Updates", stBtn))
                    OpenManager();
            }
            else
            {
                if (FlatButton(new Rect(Pad, y, inner, 26f), "IP: " + addresses[address], stBtn))
                    address = (address + 1) % addresses.Length;
                y += 26f + Gap;

                if (FlatButton(new Rect(Pad, y, half, 30f), "Host LAN", stBtnPrimary, true))
                    Begin(true, addresses[address]);
                if (FlatButton(new Rect(Pad + half + Gap, y, half, 30f), "Join Clipboard", stBtn))
                    Begin(false, GUIUtility.systemCopyBuffer);
                y += 30f + Gap;

                if (FlatButton(new Rect(Pad, y, half, 26f), "Steam", stBtn))
                    lan = false;
                if (FlatButton(new Rect(Pad + half + Gap, y, half, 26f), "Updates", stBtn))
                    OpenManager();
            }
        }

        void DrawFriendsPicker(float y)
        {
            float inner = MenuWidth - Pad * 2f;
            GUI.Label(new Rect(Pad, y, inner - 64f, 22f), "Online Friends", stLabel);
            if (FlatButton(new Rect(MenuWidth - Pad - 58f, y, 58f, 22f), "Back", stBtn))
            {
                friends = null;
                return;
            }
            y += 22f + Gap;

            float frameH = 128f;
            var frame = new Rect(Pad, y, inner, frameH);
            DrawFrame(frame, texPanel);

            float rowH = 24f;
            float contentH = Math.Max(frameH - 2f, friends.Length * rowH);
            listScroll = GUI.BeginScrollView(new Rect(frame.x + 1f, frame.y + 1f, frame.width - 2f, frameH - 2f),
                                             listScroll, new Rect(0f, 0f, frame.width - 18f, contentH));
            if (friends.Length == 0)
            {
                GUI.Label(new Rect(8f, 8f, frame.width - 24f, 20f), "No online Steam friends", stLabelMuted);
            }
            for (int i = 0; i < friends.Length; i++)
            {
                float ry = i * rowH;
                if ((i & 1) == 1)
                    GUI.DrawTexture(new Rect(0f, ry, frame.width - 18f, rowH), texRowAlt);
                GUI.Label(new Rect(8f, ry, frame.width - 80f, rowH), ClipName(friends[i].Name, 26), stLabel);
                if (FlatButton(new Rect(frame.width - 70f, ry + 3f, 52f, 18f), "Invite", stBtn))
                {
                    bool ok = link.InviteFriend(friends[i].Id);
                    Notify(ok ? "Invite sent" : "Invite failed");
                    friends = null;
                    break;
                }
            }
            GUI.EndScrollView();

            y += frameH + Gap;
            DrawLobbyFooter(y);
        }

        void DrawLobbyFooter(float y)
        {
            float inner = MenuWidth - Pad * 2f;
            float third = (inner - Gap * 2f) / 3f;
            if (FlatButton(new Rect(Pad, y, third, 26f), "Hide", stBtn))
                show = false;
            string quitLabel = link != null && link.Ready ? "Disconnect" : "Cancel";
            if (FlatButton(new Rect(Pad + third + Gap, y, third, 26f), quitLabel, stBtnDanger))
            {
                friends = null;
                End("Offline");
            }
            if (FlatButton(new Rect(Pad + (third + Gap) * 2f, y, inner - (third + Gap) * 2f, 26f), "Updates", stBtn))
                OpenManager();
        }

        void DrawLobbyTab(float y)
        {
            float inner = MenuWidth - Pad * 2f;
            float half = (inner - Gap) * 0.5f;

            if (friends != null && Host && link.InLobby)
            {
                DrawFriendsPicker(y);
                return;
            }

            if (Host && link.Steam && link.InLobby)
            {
                if (FlatButton(new Rect(Pad, y, inner, 28f), "Invite Friend", stBtnPrimary, true))
                {
                    friends = Steamworks.SteamFriends.GetFriends()
                                  .Where(f => f.IsOnline)
                                  .OrderBy(f => f.Name)
                                  .ToArray();
                    listScroll = Vector2.zero;
                }
                y += 28f + Gap;

                if (FlatButton(new Rect(Pad, y, half, 26f), "Steam Overlay", stBtn))
                    link.Invite();
                if (FlatButton(new Rect(Pad + half + Gap, y, half, 26f), "Copy ID", stBtn))
                {
                    GUIUtility.systemCopyBuffer = link.Code;
                    Notify("Lobby ID copied");
                }
                y += 26f + Gap;

                string hint = !link.Ready ? "Waiting for players"
                                          : (InMap ? "Session active" : "Select a map");
                GUI.Label(new Rect(Pad, y, inner, 18f), hint, stLabelSmall);
                y += 18f + Gap;
            }
            else if (Host && !link.Steam)
            {
                if (FlatButton(new Rect(Pad, y, inner, 28f),
                               "Copy LAN Invite (" + addresses[address] + ")", stBtnPrimary, true))
                {
                    GUIUtility.systemCopyBuffer = link.Code;
                    Notify("LAN invite copied");
                }
                y += 28f + Gap;

                string hint = !link.Ready ? "Listening on LAN"
                                          : (InMap ? "Session active" : "Select a map");
                GUI.Label(new Rect(Pad, y, inner, 18f), hint, stLabelSmall);
                y += 18f + Gap;
            }
            else if (!Host && !started && !string.IsNullOrEmpty(activeMapId) &&
                     (status == null || !status.StartsWith("Missing map:")))
            {
                if (FlatButton(new Rect(Pad, y, inner, 28f), "Rejoin " + ClipName(activeMapName, 24), stBtnPrimary, true))
                    RejoinHostMap();
                y += 28f + Gap;
                GUI.Label(new Rect(Pad, y, inner, 18f), "Host is in map", stLabelSmall);
                y += 18f + Gap;
            }
            else if (!Host && !started && InMap)
            {
                if (FlatButton(new Rect(Pad, y, inner, 28f), "Return to Main Menu", stBtn))
                    UnityEngine.SceneManagement.SceneManager.LoadScene(0);
                y += 28f + Gap;
                GUI.Label(new Rect(Pad, y, inner, 18f), "Waiting for host map", stLabelSmall);
                y += 18f + Gap;
            }
            else
            {
                string hint = !link.Ready ? "Connecting"
                                          : (started ? "Session active"
                                                     : (loadingMapId != null ? "Loading map" : "Waiting for host map"));
                GUI.Label(new Rect(Pad, y, inner, 24f), hint, stLabelMuted);
                y += 24f + Gap;
            }

            DrawLobbyFooter(y);
        }

        void DrawPlayersTab(float y)
        {
            float inner = MenuWidth - Pad * 2f;
            float ox = Pad + 1f;
            GUI.Label(new Rect(ox + 20f, y, 114f, 16f), "PLAYER", stLabelSmall);
            GUI.Label(new Rect(ox + 138f, y, 42f, 16f), "ROLE", stLabelSmall);
            GUI.Label(new Rect(ox + 182f, y, 38f, 16f), "PING", stLabelSmall);
            y += 18f;

            var peers = link.Peers();
            int totalRows = 1 + peers.Length;
            float frameH = 152f;
            var frame = new Rect(Pad, y, inner, frameH);
            DrawFrame(frame, texPanel);

            float rowH = 24f;
            float viewW = frame.width - 2f;
            bool needScroll = totalRows * rowH > frameH - 2f;
            float contentW = needScroll ? viewW - 15f : viewW;
            listScroll = GUI.BeginScrollView(new Rect(frame.x + 1f, frame.y + 1f, viewW, frameH - 2f),
                                             listScroll, new Rect(0f, 0f, contentW, Math.Max(frameH - 2f, totalRows * rowH)));

            // Local player row
            int localId = link.LocalPeerId >= 0 ? link.LocalPeerId : (Host ? 0 : 1);
            string localName = string.IsNullOrWhiteSpace(link.LocalName)
                                   ? (Host ? "Host" : "Player " + localId)
                                   : ClipName(link.LocalName, 16);
            DrawPlayerRow(0f, contentW, rowH, 0, localId, localName, Host ? "Host" : "You", -1, false);

            for (int i = 0; i < peers.Length; i++)
            {
                var p = peers[i];
                string role = p.Id == 0 ? "Host" : (p.Ready ? "Guest" : "Joining");
                string pName = string.IsNullOrWhiteSpace(p.Name)
                                   ? (p.Id == 0 ? "Host" : "Player " + p.Id)
                                   : ClipName(p.Name, 16);
                bool canManage = Host && p.Id > 0;
                DrawPlayerRow((i + 1) * rowH, contentW, rowH, i + 1, p.Id, pName, role, p.PingMs, canManage);
            }
            GUI.EndScrollView();

            y += frameH + Gap;
            string slotsText = Host ? ((1 + peers.Length) + " / " + Link.MaxPlayers + " players")
                                    : (link.Ready ? "Connected" : "Connecting");
            GUI.Label(new Rect(Pad, y, inner, 18f), slotsText, stLabelSmall);
        }

        void DrawPlayerRow(float ry, float w, float h, int rowIndex, int peerId, string name,
                           string role, int pingMs, bool canManage)
        {
            if ((rowIndex & 1) == 1)
                GUI.DrawTexture(new Rect(0f, ry, w, h), texRowAlt);
            GUI.DrawTexture(new Rect(0f, ry + h - 1f, w, 1f), texBorder);

            var prevColor = GUI.color;
            GUI.color = PeerColor(peerId);
            GUI.DrawTexture(new Rect(7f, ry + 8f, 8f, 8f), texTextMain);
            GUI.color = prevColor;

            GUI.Label(new Rect(20f, ry, 114f, h), name, stLabel);
            GUI.Label(new Rect(138f, ry, 42f, h), role, stLabelMuted);
            GUI.Label(new Rect(182f, ry, 38f, h), pingMs >= 0 ? (pingMs + "ms") : "--", stLabelMuted);

            if (canManage)
            {
                bool hasCustom = HasPeerPermOverride(peerId);
                if (FlatButton(new Rect(w - 140f, ry + 3f, 42f, 18f), "Perms",
                               hasCustom ? stBtnSmallPrimary : stBtnSmall, hasCustom))
                {
                    permTargetPeerId = peerId;
                    menuTab = MenuTab.Permissions;
                    listScroll = Vector2.zero;
                }
                bool muted = IsPeerMuted(peerId);
                if (FlatButton(new Rect(w - 95f, ry + 3f, 48f, 18f), muted ? "Unmute" : "Mute",
                               muted ? stBtnToggleOff : stBtnSmall))
                    TogglePeerMuted(peerId);
                if (FlatButton(new Rect(w - 44f, ry + 3f, 38f, 18f), "Kick", stBtnSmallDanger))
                {
                    if (permTargetPeerId == peerId)
                        permTargetPeerId = 0;
                    link.Kick(peerId, "Kicked by host");
                }
            }
        }

        string ResolvePermTargetName(out bool targetValid)
        {
            targetValid = false;
            if (!Host || permTargetPeerId <= 0 || link == null)
            {
                permTargetPeerId = 0;
                return "Global";
            }
            var peers = link.Peers();
            for (int i = 0; i < peers.Length; i++)
            {
                if (peers[i].Id == permTargetPeerId)
                {
                    targetValid = true;
                    return string.IsNullOrWhiteSpace(peers[i].Name)
                               ? ("Player " + permTargetPeerId)
                               : ClipName(peers[i].Name, 18);
                }
            }
            permTargetPeerId = 0;
            return "Global";
        }

        void CyclePermTarget()
        {
            if (!Host || link == null)
            {
                permTargetPeerId = 0;
                return;
            }
            var peers = link.Peers().Where(p => p.Id > 0).ToArray();
            if (peers.Length == 0)
            {
                permTargetPeerId = 0;
                return;
            }
            if (permTargetPeerId <= 0)
            {
                permTargetPeerId = peers[0].Id;
                return;
            }
            for (int i = 0; i < peers.Length; i++)
            {
                if (peers[i].Id == permTargetPeerId)
                {
                    permTargetPeerId = (i + 1 < peers.Length) ? peers[i + 1].Id : 0;
                    return;
                }
            }
            permTargetPeerId = 0;
        }

        void DrawPermissionsTab(float y)
        {
            float inner = MenuWidth - Pad * 2f;
            float half = (inner - Gap) * 0.5f;

            int activeTarget = 0;
            if (Host)
            {
                string targetName = ResolvePermTargetName(out bool targetValid);
                activeTarget = targetValid ? permTargetPeerId : 0;
                bool hasOverride = activeTarget > 0 && HasPeerPermOverride(activeTarget);

                float scopeW = activeTarget > 0 ? (hasOverride ? inner - 108f : inner - 56f) : inner;
                if (FlatButton(new Rect(Pad, y, scopeW, 22f),
                               "Target: " + targetName,
                               activeTarget > 0 ? stBtnPrimary : stBtn, activeTarget > 0))
                    CyclePermTarget();

                if (activeTarget > 0)
                {
                    if (hasOverride && FlatButton(new Rect(Pad + inner - 104f, y, 50f, 22f), "Reset", stBtnSmall))
                        ResetPeerPerms(activeTarget);
                    if (FlatButton(new Rect(Pad + inner - 50f, y, 50f, 22f), "Global", stBtnSmall))
                        permTargetPeerId = 0;
                }
                y += 22f + Gap;

                if (FlatButton(new Rect(Pad, y, half, 22f), "Allow All", stBtn))
                {
                    if (activeTarget > 0)
                        ApplyPeerPreset(activeTarget, true);
                    else
                        ApplyPreset(true);
                }
                if (FlatButton(new Rect(Pad + half + Gap, y, half, 22f), "Lock Down", stBtnDanger))
                {
                    if (activeTarget > 0)
                        ApplyPeerPreset(activeTarget, false);
                    else
                        ApplyPreset(false);
                }
                y += 22f + Gap;
            }
            else
            {
                GUI.Label(new Rect(Pad, y, inner, 16f), "Host controlled", stLabelSmall);
                y += 16f;
            }

            var rows = GetPermRowsFor(activeTarget);
            float rowH = 21f;
            float frameH = rows.Length * rowH + 2f;
            var frame = new Rect(Pad, y, inner, frameH);
            DrawFrame(frame, texPanel);

            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                float ry = frame.y + 1f + i * rowH;
                if ((i & 1) == 1)
                    GUI.DrawTexture(new Rect(frame.x + 1f, ry, frame.width - 2f, rowH), texRowAlt);
                if (i < rows.Length - 1)
                    GUI.DrawTexture(new Rect(frame.x + 1f, ry + rowH - 1f, frame.width - 2f, 1f), texBorder);

                GUI.Label(new Rect(frame.x + 8f, ry, frame.width - 66f, rowH), row.Label,
                          row.Enabled ? stLabel : stLabelMuted);

                var toggleRect = new Rect(frame.xMax - 52f, ry + 2f, 46f, 17f);
                var toggleStyle = row.Enabled ? stBtnToggleOn : stBtnToggleOff;
                string toggleText = row.Enabled ? "ON" : "OFF";
                if (Host)
                {
                    if (FlatButton(toggleRect, toggleText, toggleStyle))
                    {
                        if (activeTarget > 0)
                            TogglePeerPerm(activeTarget, row.Flag);
                        else
                            TogglePerm(row.Flag);
                    }
                }
                else
                {
                    DrawFrame(toggleRect, row.Enabled ? texBtnPrimary : texPanel);
                    var prev = stBadge.normal.textColor;
                    stBadge.normal.textColor = row.Enabled ? ColText : ColDanger;
                    stBadge.alignment = TextAnchor.MiddleCenter;
                    GUI.Label(toggleRect, toggleText, stBadge);
                    stBadge.alignment = TextAnchor.MiddleRight;
                    stBadge.normal.textColor = prev;
                }
            }
        }

        void DrawModsTab(float y)
        {
            float inner = MenuWidth - Pad * 2f;
            var rows = GetModRows();
            int missing = MissingModCount;

            string summary = rows.Length == 0 ? "No active mods"
                                              : (missing > 0 ? (missing + " missing") : (rows.Length + " synced"));
            GUI.Label(new Rect(Pad, y, inner, 16f), summary, missing > 0 ? stLabel : stLabelSmall);
            y += 18f;

            float frameH = 170f;
            var frame = new Rect(Pad, y, inner, frameH);
            DrawFrame(frame, texPanel);

            float rowH = 26f;
            float viewW = frame.width - 2f;
            bool needScroll = rows.Length * rowH > frameH - 2f;
            float contentW = needScroll ? viewW - 15f : viewW;
            listScroll = GUI.BeginScrollView(new Rect(frame.x + 1f, frame.y + 1f, viewW, frameH - 2f),
                                             listScroll, new Rect(0f, 0f, contentW, Math.Max(frameH - 2f, rows.Length * rowH)));

            if (rows.Length == 0)
            {
                GUI.Label(new Rect(8f, 8f, contentW - 16f, 20f), "No Workshop mods loaded", stLabelMuted);
            }
            for (int i = 0; i < rows.Length; i++)
            {
                var mod = rows[i];
                float ry = i * rowH;
                if ((i & 1) == 1)
                    GUI.DrawTexture(new Rect(0f, ry, contentW, rowH), texRowAlt);
                GUI.DrawTexture(new Rect(0f, ry + rowH - 1f, contentW, 1f), texBorder);

                bool isMissing = mod.Status == ModMatchStatus.MissingFromGuest;
                bool hasWorkshop = isMissing && mod.IsWorkshop;
                float nameW = hasWorkshop ? contentW - 140f : contentW - 70f;

                GUI.Label(new Rect(8f, ry, nameW, rowH), ClipName(mod.Name, hasWorkshop ? 24 : 34),
                          isMissing ? stLabelMuted : stLabel);

                string badgeText = isMissing ? "Missing"
                                             : (mod.Status == ModMatchStatus.ExtraOnGuest ? "Extra" : "OK");
                Color badgeCol = isMissing ? ColDanger
                                           : (mod.Status == ModMatchStatus.ExtraOnGuest ? ColMuted : ColDotOk);
                var prev = stBadge.normal.textColor;
                stBadge.normal.textColor = badgeCol;
                GUI.Label(new Rect(contentW - (hasWorkshop ? 128f : 58f), ry, 50f, rowH), badgeText, stBadge);
                stBadge.normal.textColor = prev;

                if (hasWorkshop && FlatButton(new Rect(contentW - 72f, ry + 4f, 66f, 18f), "Workshop", stBtn))
                    OpenWorkshopPage(mod.WorkshopId);
            }
            GUI.EndScrollView();
        }

        void Window(int n)
        {
            DrawFrame(new Rect(0f, 0f, MenuWidth, panel.height), texBg);
            GUI.DrawTexture(new Rect(1f, 1f, MenuWidth - 2f, HeaderHeight - 1f), texPanel);
            GUI.DrawTexture(new Rect(1f, HeaderHeight, MenuWidth - 2f, 1f), texBorder);

            GUI.Label(new Rect(10f, 0f, 180f, HeaderHeight), "PLAYLINK " + Info.Metadata.Version, stHeaderTitle);
            GUI.Label(new Rect(MenuWidth - 58f, 0f, 24f, HeaderHeight), "F4", stHint);
            if (FlatButton(new Rect(MenuWidth - 26f, 5f, 20f, 20f), "x", stCloseBtn))
                show = false;

            float y = HeaderHeight + 1f + Gap;
            DrawStatusLine(y);
            y += 22f + Gap;

            if (link == null)
            {
                DrawOffline(y);
            }
            else
            {
                DrawTabs(y);
                y += 24f + Pad;

                if (menuTab == MenuTab.Lobby)
                    DrawLobbyTab(y);
                else if (menuTab == MenuTab.Players)
                    DrawPlayersTab(y);
                else if (menuTab == MenuTab.Permissions)
                    DrawPermissionsTab(y);
                else
                    DrawModsTab(y);
            }

            GUI.DragWindow(new Rect(0f, 0f, MenuWidth - 30f, HeaderHeight));
        }
    }
}

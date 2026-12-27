using System;
using System.IO;
using System.Linq;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        const float MenuWidth = 368f;
        Texture2D texBg, texHeader, texCard, texCardHover, texCardActive, texBorder;
        Texture2D texMint, texMintHover, texMintActive, texMintDark;
        Texture2D texWarmDark, texWarmHover;
        GUIStyle stWindow, stTitle, stHint, stBanner, stBody, stCardTitle, stCheat;
        GUIStyle stPrimary, stSecondary, stWarmBtn, stCloseBtn, stFooter, stWireBar;

        static readonly Color ColInk = new Color(15f / 255f, 20f / 255f, 30f / 255f, 0.97f),
                              ColHeader = new Color(22f / 255f, 29f / 255f, 40f / 255f, 1f),
                              ColCard = new Color(28f / 255f, 36f / 255f, 49f / 255f, 1f),
                              ColCardHover = new Color(38f / 255f, 50f / 255f, 69f / 255f, 1f),
                              ColCardActive = new Color(24f / 255f, 31f / 255f, 43f / 255f, 1f),
                              ColBorder = new Color(46f / 255f, 59f / 255f, 79f / 255f, 1f),
                              ColMint = new Color(85f / 255f, 240f / 255f, 194f / 255f, 1f),
                              ColMintHover = new Color(118f / 255f, 245f / 255f, 207f / 255f, 1f),
                              ColMintActive = new Color(58f / 255f, 216f / 255f, 169f / 255f, 1f),
                              ColMintDark = new Color(22f / 255f, 54f / 255f, 50f / 255f, 1f),
                              ColWarm = new Color(255f / 255f, 185f / 255f, 104f / 255f, 1f),
                              ColWarmDark = new Color(58f / 255f, 42f / 255f, 24f / 255f, 1f),
                              ColWarmHover = new Color(76f / 255f, 55f / 255f, 32f / 255f, 1f),
                              ColGray = new Color(175f / 255f, 189f / 255f, 208f / 255f, 1f),
                              ColMuted = new Color(124f / 255f, 140f / 255f, 162f / 255f, 1f),
                              ColLight = new Color(224f / 255f, 234f / 255f, 246f / 255f, 1f);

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
            texBg = Swatch(ColInk);
            texHeader = Swatch(ColHeader);
            texCard = Swatch(ColCard);
            texCardHover = Swatch(ColCardHover);
            texCardActive = Swatch(ColCardActive);
            texBorder = Swatch(ColBorder);
            texMint = Swatch(ColMint);
            texMintHover = Swatch(ColMintHover);
            texMintActive = Swatch(ColMintActive);
            texMintDark = Swatch(ColMintDark);
            texWarmDark = Swatch(ColWarmDark);
            texWarmHover = Swatch(ColWarmHover);

            stWindow = new GUIStyle
            {
                normal = { background = texBg, textColor = Color.white },
                padding = new RectOffset(0, 0, 0, 0),
                border = new RectOffset(0, 0, 0, 0)
            };
            stTitle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = Color.white },
                padding = new RectOffset(0, 0, 0, 0)
            };
            stHint = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleRight,
                normal = { textColor = ColMuted },
                padding = new RectOffset(0, 0, 0, 0)
            };
            stBanner = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = true,
                padding = new RectOffset(10, 10, 4, 4),
                normal = { textColor = Color.white }
            };
            stBody = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                alignment = TextAnchor.UpperLeft,
                wordWrap = true,
                normal = { textColor = ColGray },
                padding = new RectOffset(0, 0, 0, 0)
            };
            stCardTitle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 10,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = ColMint },
                padding = new RectOffset(0, 0, 0, 0)
            };
            stCheat = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                alignment = TextAnchor.UpperLeft,
                wordWrap = true,
                normal = { textColor = ColLight },
                padding = new RectOffset(0, 0, 0, 0)
            };
            stFooter = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = ColMuted },
                padding = new RectOffset(0, 0, 0, 0)
            };
            stPrimary = new GUIStyle(GUI.skin.button)
            {
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { background = texMint, textColor = ColInk },
                hover = { background = texMintHover, textColor = ColInk },
                active = { background = texMintActive, textColor = ColInk },
                focused = { background = texMint, textColor = ColInk },
                padding = new RectOffset(10, 10, 4, 4)
            };
            stSecondary = new GUIStyle(GUI.skin.button)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { background = texCard, textColor = Color.white },
                hover = { background = texCardHover, textColor = Color.white },
                active = { background = texCardActive, textColor = Color.white },
                focused = { background = texCard, textColor = Color.white },
                padding = new RectOffset(8, 8, 4, 4)
            };
            stWarmBtn = new GUIStyle(GUI.skin.button)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { background = texWarmDark, textColor = ColWarm },
                hover = { background = texWarmHover, textColor = ColWarm },
                active = { background = texWarmDark, textColor = ColWarm },
                focused = { background = texWarmDark, textColor = ColWarm },
                padding = new RectOffset(8, 8, 4, 4)
            };
            stCloseBtn = new GUIStyle(GUI.skin.button)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { background = texCard, textColor = ColGray },
                hover = { background = texCardHover, textColor = Color.white },
                active = { background = texCardActive, textColor = Color.white },
                padding = new RectOffset(0, 0, 0, 1)
            };
            stWireBar = new GUIStyle(GUI.skin.box)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { background = texBg, textColor = ColMint },
                padding = new RectOffset(12, 12, 4, 4)
            };
        }

        void ClearMenuAssets()
        {
            Texture2D[] all = {
                texBg, texHeader, texCard, texCardHover, texCardActive, texBorder,
                texMint, texMintHover, texMintActive, texMintDark, texWarmDark, texWarmHover
            };
            for (int i = 0; i < all.Length; i++)
                if (all[i])
                    Destroy(all[i]);
            texBg = texHeader = texCard = texCardHover = texCardActive = texBorder = null;
            texMint = texMintHover = texMintActive = texMintDark = texWarmDark = texWarmHover = null;
        }

        float MenuHeight()
        {
            if (link == null)
                return lan ? 292f : 284f;
            if (friends != null && Host && link.InLobby && !started)
                return 316f;
            if (started)
                return Guest ? 276f : 216f;
            if (Host && link.Steam)
                return link.InLobby ? 286f : 204f;
            if (Host)
                return 224f;
            return 192f;
        }

        static string CurrentMapLabel()
        {
            if (!MapLoaderBehaviour.CurrentMap)
                return null;
            string name = MapLoaderBehaviour.CurrentMap.name;
            if (string.IsNullOrWhiteSpace(name))
                name = MapLoaderBehaviour.CurrentMap.UniqueIdentity;
            if (string.IsNullOrWhiteSpace(name))
                return "Map";
            name = name.Trim();
            return name.Length > 22 ? name.Substring(0, 22) : name;
        }

        void DrawBoxBorder(Rect r, Texture2D fill)
        {
            GUI.DrawTexture(r, fill);
            GUI.DrawTexture(new Rect(r.x, r.y, r.width, 1), texBorder);
            GUI.DrawTexture(new Rect(r.x, r.yMax - 1, r.width, 1), texBorder);
            GUI.DrawTexture(new Rect(r.x, r.y, 1, r.height), texBorder);
            GUI.DrawTexture(new Rect(r.xMax - 1, r.y, 1, r.height), texBorder);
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
                NotificationControllerBehaviour.Show("Open PlayLink-Manager.exe to manage updates.");
            }
        }

        void OnGUI()
        {
            if (!Global.main)
                return;
            if (started)
                PaintPointers();
            EnsureMenuStyles();
            if (!show)
            {
                if (started && mode >= 0 && Guest)
                {
                    var bar = new Rect(Screen.width * .5f - 210f, 12f, 420f, 28f);
                    DrawBoxBorder(bar, texBg);
                    GUI.Label(bar, Names[mode] + " Wire   •   B: Next   •   Backspace: Drag   •   Del: Cut",
                              stWireBar);
                }
                return;
            }
            panel.width = MenuWidth;
            panel.height = MenuHeight();
            panel = GUI.Window(189274, panel, Window, GUIContent.none, stWindow);
        }

        void DrawStatusBanner()
        {
            string text;
            Texture2D fill = texCard;
            Color textColor = ColGray;

            if (started)
            {
                fill = texMintDark;
                textColor = ColMint;
                text = (Host ? "HOST" : "GUEST") + "  •  " + (link.Steam ? "Steam" : "LAN") +
                       "  •  " + items.Count + " obj  •  " + WireCount + " wires";
                if (Guest && remotePaused)
                    text += "  •  PAUSED";
            }
            else if (link != null)
            {
                fill = texWarmDark;
                textColor = ColWarm;
                text = link.Status;
            }
            else
            {
                string mapName = CurrentMapLabel();
                bool ready = Global.main && MapLoaderBehaviour.CurrentMap && CatalogBehaviour.Main;
                bool hasAlert = !string.IsNullOrEmpty(status) &&
                                status != "Choose a map to play" &&
                                status != "Open the same empty map on both PCs" &&
                                status != "Offline";
                if (!ready)
                {
                    fill = texWarmDark;
                    textColor = ColWarm;
                    text = "Open a map first to host or join co-op";
                }
                else if (hasAlert)
                {
                    fill = texWarmDark;
                    textColor = ColWarm;
                    text = status;
                }
                else
                {
                    fill = texMintDark;
                    textColor = ColMint;
                    text = "Ready on " + mapName + "  •  Offline";
                }
            }

            var rect = new Rect(14f, 46f, MenuWidth - 28f, 34f);
            DrawBoxBorder(rect, fill);
            var prev = stBanner.normal.textColor;
            stBanner.normal.textColor = textColor;
            GUI.Label(rect, text, stBanner);
            stBanner.normal.textColor = prev;
        }

        void Friends()
        {
            GUI.Label(new Rect(14f, 92f, 240f, 24f), "Online Steam Friends", stTitle);
            if (GUI.Button(new Rect(MenuWidth - 94f, 90f, 80f, 26f), "← Back", stSecondary))
            {
                friends = null;
                return;
            }
            var listFrame = new Rect(14f, 124f, MenuWidth - 28f, 142f);
            DrawBoxBorder(listFrame, texHeader);
            scroll = GUI.BeginScrollView(new Rect(18f, 128f, MenuWidth - 36f, 134f), scroll,
                                         new Rect(0f, 0f, MenuWidth - 56f,
                                                  Math.Max(130f, friends.Length * 34f)));
            if (friends.Length == 0)
                GUI.Label(new Rect(8f, 10f, MenuWidth - 72f, 36f),
                          "No Steam friends currently online.\nUse Steam Overlay or Copy Lobby ID instead.",
                          stBody);
            for (int i = 0; i < friends.Length; i++)
            {
                if (!GUI.Button(new Rect(0f, i * 34f, MenuWidth - 58f, 30f),
                                "Invite  •  " + friends[i].Name, stSecondary))
                    continue;
                bool ok = link.InviteFriend(friends[i].Id);
                NotificationControllerBehaviour.Show(ok ? "Steam invite sent" : "Invite failed");
                friends = null;
                break;
            }
            GUI.EndScrollView();

            float half = (MenuWidth - 36f) * 0.5f;
            if (GUI.Button(new Rect(14f, 274f, half, 30f), "Cancel Lobby", stWarmBtn))
                End("Offline");
            if (GUI.Button(new Rect(22f + half, 274f, half, 30f), "Manage Updates", stSecondary))
                OpenManager();
        }

        void Window(int n)
        {
            float inner = MenuWidth - 28f;
            float half = (inner - 8f) * 0.5f;

            // Outer border + header bar
            DrawBoxBorder(new Rect(0f, 0f, MenuWidth, panel.height), texBg);
            GUI.DrawTexture(new Rect(1f, 1f, MenuWidth - 2f, 36f), texHeader);
            GUI.DrawTexture(new Rect(1f, 37f, MenuWidth - 2f, 1f), texBorder);
            GUI.Label(new Rect(14f, 1f, 240f, 36f), "PLAYLINK 2.7  •  CO-OP", stTitle);
            GUI.Label(new Rect(270f, 1f, 56f, 36f), "F4", stHint);
            if (GUI.Button(new Rect(MenuWidth - 34f, 7f, 24f, 24f), "×", stCloseBtn))
                show = false;

            DrawStatusBanner();

            if (friends != null && Host && link != null && link.InLobby && !started)
            {
                Friends();
                GUI.DragWindow(new Rect(0f, 0f, MenuWidth - 38f, 37f));
                return;
            }

            if (link == null)
            {
                if (!lan)
                {
                    GUI.Label(new Rect(14f, 88f, inner, 34f),
                              "Both players open the same map first.\nLeave the guest's map empty before joining.",
                              stBody);
                    if (GUI.Button(new Rect(14f, 128f, inner, 40f), "Host Co-op Lobby", stPrimary))
                        SteamStart(0);

                    bool hasOffer = offer != null;
                    if (GUI.Button(new Rect(14f, 176f, inner, 36f),
                                   hasOffer ? "Accept Steam Invite" : "Join Lobby ID (Clipboard)",
                                   hasOffer ? stPrimary : stSecondary))
                    {
                        if (ulong.TryParse(offer ?? GUIUtility.systemCopyBuffer, out var id) && id != 0)
                            SteamStart(id);
                        else
                            status = "Accept a Steam invite or copy a lobby ID first";
                    }

                    if (GUI.Button(new Rect(14f, 222f, half, 30f), "Switch to LAN", stSecondary))
                        lan = true;
                    if (GUI.Button(new Rect(22f + half, 222f, half, 30f), "Manage Updates", stSecondary))
                        OpenManager();

                    GUI.Label(new Rect(14f, 258f, inner, 18f),
                              "Steam SDR relay — no port forwarding or VPN needed.", stFooter);
                }
                else
                {
                    GUI.Label(new Rect(14f, 88f, inner, 34f),
                              "Direct LAN on TCP port 28172 (trusted local network).\nBoth players must open the same map first.",
                              stBody);
                    if (GUI.Button(new Rect(14f, 128f, inner, 32f),
                                   "Network IP:  " + addresses[address] + "   ▸", stSecondary))
                        address = (address + 1) % addresses.Length;
                    if (GUI.Button(new Rect(14f, 168f, half, 38f), "Host LAN", stPrimary))
                        Begin(true, addresses[address]);
                    if (GUI.Button(new Rect(22f + half, 168f, half, 38f), "Join from Clipboard", stSecondary))
                        Begin(false, GUIUtility.systemCopyBuffer);
                    if (GUI.Button(new Rect(14f, 216f, half, 30f), "Back to Steam", stSecondary))
                        lan = false;
                    if (GUI.Button(new Rect(22f + half, 216f, half, 30f), "Manage Updates", stSecondary))
                        OpenManager();
                    GUI.Label(new Rect(14f, 254f, inner, 28f),
                              "After hosting, copy the LAN invite and share it privately.", stFooter);
                }
            }
            else if (!started)
            {
                if (Host && link.Steam)
                {
                    GUI.Label(new Rect(14f, 88f, inner, 34f),
                              "Have your friend open the same empty map,\nthen accept your Steam invite.",
                              stBody);
                    if (link.InLobby)
                    {
                        if (GUI.Button(new Rect(14f, 128f, inner, 38f), "Invite Steam Friend", stPrimary))
                            friends = Steamworks.SteamFriends.GetFriends()
                                          .Where(f => f.IsOnline)
                                          .OrderBy(f => f.Name)
                                          .ToArray();
                        if (GUI.Button(new Rect(14f, 174f, half, 32f), "Steam Overlay", stSecondary))
                            link.Invite();
                        if (GUI.Button(new Rect(22f + half, 174f, half, 32f), "Copy Lobby ID", stSecondary))
                        {
                            GUIUtility.systemCopyBuffer = link.Code;
                            NotificationControllerBehaviour.Show("Lobby ID copied to clipboard");
                        }
                        if (GUI.Button(new Rect(14f, 216f, half, 32f), "Cancel Lobby", stWarmBtn))
                            End("Offline");
                        if (GUI.Button(new Rect(22f + half, 216f, half, 32f), "Manage Updates", stSecondary))
                            OpenManager();
                        GUI.Label(new Rect(14f, 256f, inner, 20f), "Waiting for your friend to join…",
                                  stFooter);
                    }
                    else
                    {
                        if (GUI.Button(new Rect(14f, 134f, half, 32f), "Cancel", stWarmBtn))
                            End("Offline");
                        if (GUI.Button(new Rect(22f + half, 134f, half, 32f), "Manage Updates", stSecondary))
                            OpenManager();
                        GUI.Label(new Rect(14f, 174f, inner, 20f), "Creating private Steam lobby…", stFooter);
                    }
                }
                else if (Host)
                {
                    GUI.Label(new Rect(14f, 88f, inner, 34f),
                              "Share your LAN invite privately with your friend\non the same local network.",
                              stBody);
                    if (GUI.Button(new Rect(14f, 128f, inner, 38f),
                                   "Copy LAN Invite  (" + addresses[address] + ")", stPrimary))
                    {
                        GUIUtility.systemCopyBuffer = link.Code;
                        NotificationControllerBehaviour.Show("LAN invite copied to clipboard");
                    }
                    if (GUI.Button(new Rect(14f, 176f, half, 32f), "Cancel Host", stWarmBtn))
                        End("Offline");
                    if (GUI.Button(new Rect(22f + half, 176f, half, 32f), "Manage Updates", stSecondary))
                        OpenManager();
                }
                else
                {
                    GUI.Label(new Rect(14f, 88f, inner, 40f),
                              "Connecting to host…\nMake sure your map is empty and matches the host.",
                              stBody);
                    if (GUI.Button(new Rect(14f, 140f, half, 32f), "Cancel", stWarmBtn))
                        End("Offline");
                    if (GUI.Button(new Rect(22f + half, 140f, half, 32f), "Manage Updates", stSecondary))
                        OpenManager();
                }
            }
            else
            {
                float btnY;
                if (Guest)
                {
                    var card = new Rect(14f, 90f, inner, 122f);
                    DrawBoxBorder(card, texCard);
                    GUI.Label(new Rect(24f, 97f, inner - 20f, 16f), "GUEST CONTROLS", stCardTitle);
                    GUI.Label(new Rect(24f, 117f, inner - 20f, 90f),
                              "Drag: LMB   •   Rotate: A / D  (+Shift fast)\n" +
                              "Fire / Use: F   •   Wires: B   •   Cut wire: RMB → Delete\n" +
                              "Right-click: Walk, Freeze, Resize & Context menu\n" +
                              "Spawn: Q / E   •   Undo: Z   •   Hide menu: F4",
                              stCheat);
                    btnY = 224f;
                }
                else
                {
                    var card = new Rect(14f, 90f, inner, 64f);
                    DrawBoxBorder(card, texCard);
                    GUI.Label(new Rect(24f, 97f, inner - 20f, 16f), "HOST SESSION ACTIVE", stCardTitle);
                    GUI.Label(new Rect(24f, 117f, inner - 20f, 34f),
                              "You run physics & saves. Use your normal controls.\nPress F4 anytime to hide or reopen this menu.",
                              stCheat);
                    btnY = 166f;
                }

                float third = (inner - 12f) / 3f;
                if (GUI.Button(new Rect(14f, btnY, third, 34f), "Hide (F4)", stSecondary))
                    show = false;
                if (GUI.Button(new Rect(20f + third, btnY, third, 34f), "Disconnect", stWarmBtn))
                    End("Offline");
                if (GUI.Button(new Rect(26f + third * 2f, btnY, third, 34f), "Updates", stSecondary))
                    OpenManager();
            }

            GUI.DragWindow(new Rect(0f, 0f, MenuWidth - 38f, 37f));
        }
    }
}

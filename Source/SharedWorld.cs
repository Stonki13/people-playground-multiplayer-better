using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        static bool Online => Main && Main.started;
        static bool IsReplica => Online && Main.Guest;
        static readonly System.Reflection.FieldInfo speedField =
            AccessTools.Field(typeof(Global), "timeScaleTarget");
        bool previousPause, previousSlow;
        bool loadingByHost;
        float guestMapNoticeAt;
        Global guestGame;
        static readonly System.Reflection.PropertyInfo pauseProperty =
                                                           AccessTools.Property(typeof(Global), "Paused"),
                                                       slowProperty =
                                                           AccessTools.Property(typeof(Global), "SlowMotion");
        float remoteSpeed = 1;
        EnvironmentalSettings savedWeather;
        MapConfig savedMap;
        WeatherLightningBehaviour storm;

        void PatchMainMenu(Harmony patch)
        {
            var playBtn = AccessTools.Method(typeof(PlayMapButtonBehaviour), "Switch");
            if (playBtn != null)
                patch.Patch(playBtn, prefix: new HarmonyMethod(typeof(Session), nameof(BlockGuestPlayButton)));
            var sceneSwitch = AccessTools.Method(typeof(SceneSwitchBehaviour), "Switch");
            if (sceneSwitch != null)
                patch.Patch(sceneSwitch, prefix: new HarmonyMethod(typeof(Session), nameof(BlockGuestSceneSwitch)));
            var mapSelect = AccessTools.Method(typeof(MapViewBehaviour), "Select");
            if (mapSelect != null)
                patch.Patch(mapSelect, prefix: new HarmonyMethod(typeof(Session), nameof(BlockGuestMapSelect)));
        }
        static bool GuestBlocksMapLaunch() =>
            Main && Main.Guest && Main.link != null && Main.link.Ready && !Main.loadingByHost;
        static void NotifyHostChoosesMap()
        {
            if (!Main || Time.realtimeSinceStartup < Main.guestMapNoticeAt)
                return;
            Main.guestMapNoticeAt = Time.realtimeSinceStartup + 1.5f;
            Notify("Host chooses the map");
        }
        static bool BlockGuestPlayButton()
        {
            if (!GuestBlocksMapLaunch())
                return true;
            NotifyHostChoosesMap();
            return false;
        }
        static bool BlockGuestSceneSwitch(SceneSwitchBehaviour __instance)
        {
            if (!GuestBlocksMapLaunch())
                return true;
            if (__instance && string.Equals(__instance.SceneName, "Menu", StringComparison.OrdinalIgnoreCase))
                return true;
            NotifyHostChoosesMap();
            return false;
        }
        static bool BlockGuestMapSelect(ref float ___lastClickTime)
        {
            if (!GuestBlocksMapLaunch())
                return true;
            if (Main.InMap)
            {
                NotifyHostChoosesMap();
                return false;
            }
            if (Time.realtimeSinceStartup - ___lastClickTime < 0.2f)
            {
                ___lastClickTime = Time.realtimeSinceStartup;
                NotifyHostChoosesMap();
                return false;
            }
            return true;
        }

        void PatchWorld(Harmony patch)
        {
            PatchTools(patch);
            PatchEditors(patch);
            foreach (var name in new[] { "HandleIndirectInteraction", "FixedUpdate" })
                patch.Patch(AccessTools.Method(typeof(ToolControllerBehaviour), name),
                            prefix: new HarmonyMethod(typeof(Session), nameof(LocalTools)));
            patch.Patch(AccessTools.Method(typeof(ToolControllerBehaviour), "SetTool"),
                        postfix: new HarmonyMethod(typeof(Session), nameof(SelectedTool)));
            patch.Patch(AccessTools.Method(typeof(Global), "Update"),
                        transpiler: new HarmonyMethod(typeof(Session), nameof(MenuClock)));
            patch.Patch(AccessTools.PropertySetter(typeof(Global), "Paused"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeforeSetPaused)));
            patch.Patch(AccessTools.Method(typeof(Global), "OnGameOverlayActivated"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(Overlay)));

            patch.Patch(AccessTools.Method(typeof(WeatherLightningBehaviour), "Update"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(LocalTools)));
            PatchIfFound(patch, AccessTools.Method(typeof(FixedJointWireBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeFixedWireUpdate)));
            PatchIfFound(patch, AccessTools.Method(typeof(FixedJointWireBehaviour), "OnFlip",
                                                   new[] { typeof(Vector3) }),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterFixedWireFlip)));
            PatchIfFound(patch, AccessTools.Method(typeof(WireBehaviour), "OnDestroy"),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterWireDestroy)));
            PatchEffects(patch);
        }
        static bool LocalTools() => !IsReplica;
        static void BeforeSetPaused(bool value)
        {
            if (Online && Main.Host && !value && Global.main && Global.main.Paused)
                Main.ReleaseAllPauseDrags();
        }
        static bool Overlay() => !Online;
        static void SelectedTool(ToolControllerBehaviour __instance)
        {
            if (!IsReplica || !__instance.CurrentTool)
                return;
            Main.CancelBoxSelection();
            Main.intent = Main.startId = -1;
            Main.mode = Array.IndexOf(Tools, __instance.CurrentTool.GetType());
            if (Main.mode >= 0 || !(__instance.CurrentTool is DragTool))
                SelectionController.Main?.ClearSelection();
        }
        static bool MenuStopsClock(Global game) => !Online && game.GetPausedMenu();
        static float GameSpeed(float speed) => IsReplica ? (Main.remotePaused ? 0 : Main.remoteSpeed) : speed;

        // Change only the time calculation. Other GetPausedMenu checks must still block local shortcuts.
        static IEnumerable<CodeInstruction> MenuClock(IEnumerable<CodeInstruction> code)
        {
            var list = code.ToList();
            var menu = AccessTools.Method(typeof(Global), "GetPausedMenu");
            for (int i = 3; i < list.Count; i++)
            {
                if (!Equals(list[i].operand, speedField) || list[i].opcode != OpCodes.Ldfld ||
                    !Equals(list[i - 3].operand, menu))
                    continue;
                list[i - 3].opcode = OpCodes.Call;
                list[i - 3].operand = AccessTools.Method(typeof(Session), nameof(MenuStopsClock));
                list.Insert(i + 1, new CodeInstruction(
                                       OpCodes.Call, AccessTools.Method(typeof(Session), nameof(GameSpeed))));
                return list;
            }
            Debug.LogWarning("PlayLink: game clock layout changed. Leaving menu behavior unchanged.");
            return list;
        }
        void EnterWorld()
        {
            if (!Guest)
                return;
            if (SelectionBoxBehaviour.Main)
                SelectionBoxBehaviour.Main.Hide();
            SelectionController.Main?.ClearSelection();
            var tools = FindObjectOfType<ToolControllerBehaviour>();
            if (tools)
            {
                AccessTools.Field(typeof(ToolControllerBehaviour), "isSelecting").SetValue(tools, false);
                AccessTools.Field(typeof(ToolControllerBehaviour), "isCurrentlyHolding")
                    .SetValue(tools, false);
                SelectedTool(tools);
            }
            guestGame = Global.main;
            previousPause = guestGame.Paused;
            previousSlow = guestGame.SlowMotion;
            if (MapConfig.Instance && MapConfig.Instance.Settings != null)
            {
                savedMap = MapConfig.Instance;
                savedWeather = new EnvironmentalSettings();
                savedMap.Settings.CopyTo(savedWeather);
            }
        }
        void LeaveWorld()
        {
            copied = null;
            if (guestGame && guestGame == Global.main)
            {
                if (guestGame.Paused != previousPause)
                    pauseProperty.SetValue(guestGame, previousPause);
                if (guestGame.SlowMotion != previousSlow)
                    slowProperty.SetValue(guestGame, previousSlow);
                SelectionController.Main?.ClearSelection();
                if (guestGame.ToolControllerBehaviour && guestGame.ToolControllerBehaviour.CurrentTool)
                    guestGame.ToolControllerBehaviour.CurrentTool.ActiveSingleSelected = null;
            }
            guestGame = null;
            remotePaused = false;
            remoteSpeed = 1;
            if (savedMap && savedMap == MapConfig.Instance && savedWeather != null && Global.main)
                savedMap.ApplySettings(savedWeather);
            savedMap = null;
            savedWeather = null;
            if (storm && Guest)
            {
                storm.LineRenderer.enabled = false;
                storm.LightSprite.enabled = false;
            }
            storm = null;
            ClearEffects();
        }
        void WriteWorld(BinaryWriter w)
        {
            w.Write(Global.main.Paused);
            w.Write(Global.main.SlowMotion);
            w.Write((float)speedField.GetValue(Global.main));
            var env = MapConfig.Instance ? MapConfig.Instance.Settings : null;
            w.Write(env != null);
            if (env == null)
                return;
            w.Write(env.Floodlights);
            w.Write(env.Rain);
            w.Write(env.Snow);
            w.Write(env.Fog);
            w.Write(env.Gravity);
            w.Write(env.Ambient_temperature);
            w.Write(env.Lightning_chance);
        }
        void ReadWorld(BinaryReader r)
        {
            remotePaused = r.ReadBoolean();
            bool slow = r.ReadBoolean();
            if (Global.main.Paused != remotePaused)
                pauseProperty.SetValue(Global.main, remotePaused);
            if (Global.main.SlowMotion != slow)
                slowProperty.SetValue(Global.main, slow);
            remoteSpeed = Mathf.Clamp(Number(r), 0, 10);
            if (Global.main)
                speedField.SetValue(Global.main, remoteSpeed);
            if (!r.ReadBoolean())
                return;
            bool lights = r.ReadBoolean(), rain = r.ReadBoolean(), snow = r.ReadBoolean(),
                 fog = r.ReadBoolean();
            float gravity = Number(r), temp = Number(r), chance = Number(r);
            var config = MapConfig.Instance;
            if (!config || config.Settings == null)
                return;
            if (savedWeather != null && !savedMap)
                savedMap = config;
            var env = config.Settings;
            if (env.Floodlights == lights && env.Rain == rain && env.Snow == snow && env.Fog == fog &&
                env.Gravity == gravity && env.Ambient_temperature == temp && env.Lightning_chance == chance)
                return;
            config.ApplySettings(
                new EnvironmentalSettings { Floodlights = lights, Rain = rain, Snow = snow, Fog = fog,
                                            Gravity = Mathf.Clamp(gravity, -200, 200),
                                            Ambient_temperature = Mathf.Clamp(temp, -100, 9000),
                                            Lightning_chance = Mathf.Clamp(chance, 0, 100) });
        }
    }
}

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
        float remoteSpeed = 1;
        EnvironmentalSettings savedWeather;
        MapConfig savedMap;
        WeatherLightningBehaviour storm;

        void PatchWorld(Harmony patch)
        {
            foreach (var name in new[] { "HandleTools", "HandleIndirectInteraction", "FixedUpdate",
                                         "StartSelectionDrag", "UpdateSelectionBox" })
                patch.Patch(AccessTools.Method(typeof(ToolControllerBehaviour), name),
                            prefix: new HarmonyMethod(typeof(Session), nameof(LocalTools)));
            patch.Patch(AccessTools.Method(typeof(ToolControllerBehaviour), "SetTool"),
                        postfix: new HarmonyMethod(typeof(Session), nameof(SelectedTool)));
            patch.Patch(AccessTools.Method(typeof(Global), "Update"),
                        transpiler: new HarmonyMethod(typeof(Session), nameof(MenuClock)));
            patch.Patch(AccessTools.Method(typeof(Global), "OnGameOverlayActivated"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(Overlay)));
            foreach (var name in new[] { "TogglePaused", "ToggleSlowmotion" })
                patch.Patch(AccessTools.Method(typeof(Global), name),
                            prefix: new HarmonyMethod(typeof(Session), nameof(LocalTools)));
            patch.Patch(AccessTools.Method(typeof(WeatherLightningBehaviour), "Update"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(LocalTools)));
            PatchEffects(patch);
        }
        static bool LocalTools() => !IsReplica;
        static bool Overlay() => !Online;
        static void SelectedTool(ToolControllerBehaviour __instance)
        {
            if (!IsReplica || !__instance.CurrentTool)
                return;
            Main.intent = Main.startId = -1;
            Main.mode = Array.IndexOf(Tools, __instance.CurrentTool.GetType());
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
            if (Global.main.Paused)
                AccessTools.Property(typeof(Global), "Paused").SetValue(Global.main, false);
            if (MapConfig.Instance && MapConfig.Instance.Settings != null)
            {
                savedMap = MapConfig.Instance;
                savedWeather = new EnvironmentalSettings();
                savedMap.Settings.CopyTo(savedWeather);
            }
        }
        void LeaveWorld()
        {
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
            remoteSpeed = Mathf.Clamp(Number(r), 0, 10);
            if (!r.ReadBoolean())
                return;
            bool lights = r.ReadBoolean(), rain = r.ReadBoolean(), snow = r.ReadBoolean(),
                 fog = r.ReadBoolean();
            float gravity = Number(r), temp = Number(r), chance = Number(r);
            var config = MapConfig.Instance;
            if (!config || config.Settings == null)
                return;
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

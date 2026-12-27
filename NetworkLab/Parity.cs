using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using HarmonyLib;
using Log = UnityEngine.Debug;

public partial class Lab
{
    IEnumerator Parity()
    {
        if (host)
            Global.main.TogglePaused();
        yield return Wait(35);
        bool restored = Time.timeScale > .9f;
        Global.main.OpenPauseMenu();
        yield return Wait(36);
        bool menu = Global.main.GetPausedMenu() && Time.timeScale > .9f;
        Global.main.ClosePauseMenu();
        bool native = false, material = false;
        if (!host)
        {
            var tool = UnityEngine.Object.FindObjectOfType<ToolControllerBehaviour>();
            AccessTools.Method(typeof(ToolControllerBehaviour), "StartSelectionDrag").Invoke(tool, null);
            native = !(bool)AccessTools.Field(typeof(ToolControllerBehaviour), "isSelecting").GetValue(tool);
            var lines = (Dictionary<int, LineRenderer>)Field("lines");
            material =
                lines.Values.Any(line => line.sharedMaterial && line.sharedMaterial.name == "SpringCable" &&
                                         line.textureMode == LineTextureMode.RepeatPerSegment);
        }
        Log.Log("LAB menu live=" + menu + " resumed=" + restored + " nativeBlocked=" + native +
                " spring=" + material);
        int blast = (int)Field("blasts"), prior = (int)Prop("Count"), wires = (int)Prop("WireCount");
        if (host)
        {
            var env = new EnvironmentalSettings();
            MapConfig.Instance.Settings.CopyTo(env);
            env.Rain = true;
            env.Fog = true;
            env.Floodlights = false;
            env.Ambient_temperature = 23;
            MapConfig.Instance.ApplySettings(env);
            ExplosionCreator.CreatePulseExplosion(new Vector3(3, 30, 0), .1f, 1, true, false);
        }
        else
        {
            var asset = CatalogBehaviour.Main.GetSpawnable("Pistol");
            var a = Place(asset, new Vector2(-14, 12));
            var b = Place(asset, new Vector2(-11, 12));
            Call("Attach", 5, a, Vector2.zero, b, Vector2.zero, 3f, 2f);
            yield return new WaitForSecondsRealtime(.35f);
            var states = ObjectStateConverter.Convert(new GameObject[] { a.gameObject, b.gameObject },
                                                      new Vector3(-14, 12, 0));
            var meta = ContraptionSerialiser.SaveContraption("GuestSpring", states);
            var cat = CatalogBehaviour.Main;
            cat.SelectedContraptionMetaData = meta;
            cat.SelectedContraption = ContraptionSerialiser.LoadContraption(meta);
            Call("Erase", a.gameObject);
            Call("Erase", b.gameObject);
            Global.main.MousePosition = new Vector3(-5, 12, 0);
            AccessTools.Method(typeof(CatalogBehaviour), "Spawn", new[] { typeof(Contraption), typeof(bool) })
                .Invoke(cat, new object[] { cat.SelectedContraption, true });
        }
        yield return Wait(40);
        var weather = MapConfig.Instance.Settings;
        bool envOK = weather.Rain && weather.Fog && !weather.Floodlights && weather.Ambient_temperature == 23;
        var pasted =
            Items.Keys.Cast<int>().OrderByDescending(id => id).Take(2).Select(id => Root(id)).ToArray();
        bool linked = pasted.All(obj => obj && obj.transform.localScale.x < 0);
        if (host)
            linked &= pasted.SelectMany(obj => obj.GetComponents<SpringJoint2D>())
                          .Any(j => j.connectedBody && pasted.Contains(j.connectedBody.gameObject));
        Log.Log("LAB linked=" + linked);
        Log.Log("LAB parity parts=" + ((int)Prop("Count") - prior) +
                " wires=" + ((int)Prop("WireCount") - wires) + " blasts=" + ((int)Field("blasts") - blast) +
                " env=" + envOK);
        yield return Wait(41);
    }
}

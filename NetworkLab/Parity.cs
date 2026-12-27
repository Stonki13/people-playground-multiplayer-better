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
            var physical = Root(Gun).GetComponent<PhysicalBehaviour>();
            Global.main.MousePosition = physical.transform.position;
            bool hit = Call("Pick", (Vector2)physical.transform.position) != null;
            SelectionController.Main.SetHovering(physical);
            SelectionController.Main.Select(physical);
            tool.CurrentTool.ActiveSingleSelected = physical;
            tool.CurrentTool.OnSelect();
            SelectionController.Main.RefreshOutlines();
            AccessTools.Method(typeof(ToolControllerBehaviour), "StartSelectionDrag").Invoke(tool, null);
            native = !(bool)AccessTools.Field(typeof(ToolControllerBehaviour), "isSelecting").GetValue(tool);
            native &= hit && !physical.ShowOutline && (int)Field("intent") == Gun;
            Log.Log("LAB hover=" + hit + " outline=" + physical.ShowOutline +
                    " tool=" + tool.CurrentTool.GetType().Name + " intent=" + Field("intent"));
            tool.CurrentTool.OnDeselect();
            tool.CurrentTool.ActiveSingleSelected = null;
            SelectionController.Main.ClearSelection();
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
            var look = Root(Gun).GetComponent<SpriteRenderer>();
            look.sortingOrder = 74;
            look.color = new Color(.37f, .59f, .93f);
            look.flipY = true;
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
        var actual = Root(Gun).GetComponent<SpriteRenderer>();
        bool appearance =
            actual.sortingOrder == 74 && Mathf.Abs(actual.color.r - .37f) < .001f && actual.flipY;
        Log.Log("LAB appearance=" + appearance);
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
        if (!host)
        {
            SelectionController.Main.Select(pasted[0].GetComponent<PhysicalBehaviour>());
            var menuCtrl = Global.main.ToolControllerBehaviour.contextMenu;
            menuCtrl.Show(Vector2.zero);
            menuCtrl.FreezeAction();
            Global.main.TogglePaused();
            var phys = pasted[0].GetComponent<PhysicalBehaviour>();
            phys.transform.localScale = new Vector3(-1.5f, 1.5f, 1);
            var resizeGo = new GameObject("PlayLink resize test");
            resizeGo.SetActive(false);
            var handles = resizeGo.AddComponent<ResizeHandles>();
            handles.Targets = new[] { phys };
            AccessTools.Field(st, "resizeDue").SetValue(s, Time.unscaledTime + 10f);
            AccessTools.Method(st, "ResizeSelection").Invoke(null, new object[] { handles, false });
            UnityEngine.Object.Destroy(resizeGo);
            var field = typeof(EnvironmentalSettings).GetField("Ambient_temperature");
            AccessTools.Method(typeof(EnvironmentSettingsController), "SetValue")
                .Invoke(EnvironmentSettingsController.Main, new object[] { field, 31f });
        }
        yield return Wait(44);
        Log.Log("LAB resize=" + (Mathf.Abs(pasted[0].transform.localScale.x + 1.5f) < .001f) +
                " temperature=" + MapConfig.Instance.Settings.Ambient_temperature);
        bool frozen = pasted[0].GetComponent<FreezeBehaviour>() && Time.timeScale < .01f;
        if (!host)
        {
            Global.main.TogglePaused();
            UndoControllerBehaviour.Undo();
        }
        yield return Wait(47);
        bool undone = (int)Prop("Count") == prior;
        if (!host)
            Resources.FindObjectsOfTypeAll<ClearButtonBehaviour>()
                .First(x => x.gameObject.scene.isLoaded)
                .ClearEverything();
        yield return Wait(50);
        bool cleared = (int)Prop("Count") == 0 && (int)Prop("WireCount") == 0;
        if (!host)
            Call("Request", "Pistol", new Vector2(0, 6), false);
        yield return Wait(53);
        Log.Log("LAB edits frozen=" + frozen + " undone=" + undone + " cleared=" + cleared +
                " respawn=" + Prop("Count"));
        yield return Wait(54);
        var last = Root(Items.Keys.Cast<int>().Max());
        if (!host)
        {
            Global.main.TogglePaused();
            SelectionController.Main.Select(last.GetComponent<PhysicalBehaviour>());
            ClipboardControllerBehaviour.Main.ObjectStateInClipboard =
                new Clipboard(SelectionController.Main.SelectedObjects, last.transform.position);
        }
        yield return Wait(56);
        if (!host)
        {
            var clip = ClipboardControllerBehaviour.Main.ObjectStateInClipboard;
            ObjectStateConverter.Convert(clip.States, new Vector3(3, 8, 0));
            Call("Command", Items.Keys.Cast<int>().Max(), 0, (Vector2)last.transform.position, "grab");
            AccessTools.Field(st, "turn").SetValue(s, 90f);
        }
        yield return Wait(59);
        Log.Log("LAB copy=" + Prop("Count") +
                " moved=" + (Vector2.Distance(last.transform.position, new Vector2(-4, 7)) < .05f) +
                " rotated=" + (Mathf.Abs(Mathf.DeltaAngle(last.transform.eulerAngles.z, 0)) > 10));
        yield return Wait(60);
        var other = Root(Items.Keys.Cast<int>().Max());
        Vector2 diff = other.transform.position - last.transform.position;
        if (!host)
        {
            SelectionController.Main.Select(
                new PhysicalBehaviour[] { last.GetComponent<PhysicalBehaviour>(),
                                          other.GetComponent<PhysicalBehaviour>() },
                false);
            Call("Command", Items.Keys.Cast<int>().Max(), 0, (Vector2)other.transform.position, "grab");
            AccessTools.Field(st, "turn").SetValue(s, 0f);
        }
        yield return Wait(64);
        bool together = Vector2.Distance(other.transform.position, new Vector2(6, 10)) < .05f &&
                        Vector2.Distance(diff, other.transform.position - last.transform.position) < .05f;
        Log.Log("LAB separation start=" + diff +
                " final=" + (other.transform.position - last.transform.position) +
                " target=" + other.transform.position + " gesture=" + Field("groupGesture"));
        Log.Log("LAB group=" + together);
        yield return Wait(65);
        // PlayLink 3.1.1 hotfix checks:
        // 1) FixedCableTool to wall must not yank the body onto the wall anchor.
        // 2) Paused drag on a FixedCableTool+CableWireTool body must stay where dragged after unpause.
        // 3) Slow Motion client motion must interpolate smoothly instead of staircase-freezing.
        if (!host)
            Global.main.TogglePaused();
        yield return Wait(65.8);
        if (!host)
            Resources.FindObjectsOfTypeAll<ClearButtonBehaviour>()
                .First(x => x.gameObject.scene.isLoaded)
                .ClearEverything();
        double clearDeadline = 68.0;
        while ((int)Prop("Count") != 0 && clock < clearDeadline)
            yield return null;
        if (host)
        {
            var pistol = CatalogBehaviour.Main.GetSpawnable("Pistol");
            Vector2[] spots = { new Vector2(-6, 6), new Vector2(0, 6), new Vector2(2, 6), new Vector2(8, 12) };
            for (int i = 0; i < spots.Length; i++)
            {
                var go = (GameObject)Call("Create", pistol, spots[i], false);
                var rb = go.GetComponent<Rigidbody2D>();
                rb.bodyType = RigidbodyType2D.Dynamic;
                rb.gravityScale = 0f;
                rb.velocity = Vector2.zero;
                rb.angularVelocity = 0f;
                Log.Log(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                      "LAB hotspawn i={0} name={1} req=({2:0.00},{3:0.00}) actual=({4:0.000},{5:0.000})",
                                      i, go.name, spots[i].x, spots[i].y, go.transform.position.x,
                                      go.transform.position.y));
            }
        }
        double spawnDeadline = 69.6;
        while ((int)Prop("Count") < 4 && clock < spawnDeadline)
            yield return null;
        var hotIds = Items.Keys.Cast<int>().OrderBy(id => id).ToArray();
        if (hotIds.Length < 4)
        {
            Log.Log("LAB hotfix wallStay=False stretchStay=False slowSmooth=False count=" + hotIds.Length);
            yield break;
        }
        int idWall = hotIds[0], idA = hotIds[1], idB = hotIds[2], idSlow = hotIds[3];
        const double baseT = 70.0;
        yield return Wait(baseT);
        Vector2 wallStart = Root(idWall).transform.position;
        if (!host)
        {
            Call("RequestWire", 2, idWall, 0, Vector2.zero, -1, -1, new Vector2(-2, 6));
            Call("RequestWire", 2, idA, 0, Vector2.zero, idB, 0, Vector2.zero);
            Call("RequestWire", 0, idA, 0, Vector2.zero, idB, 0, Vector2.zero);
        }
        yield return Wait(baseT + 1.1);
        Vector2 wallNow = Root(idWall).transform.position;
        float wallDist = Vector2.Distance(wallNow, new Vector2(-6, 6));
        float wallShift = Vector2.Distance(wallNow, wallStart);
        bool wallStay = wallShift < 0.10f;
        string fjDiag = "";
        if (host)
        {
            var fjs = Root(idWall).GetComponentsInChildren<FixedJoint2D>(true);
            var wbs = Root(idWall).GetComponentsInChildren<WireBehaviour>(true);
            if (fjs.Length > 0)
            {
                var fj = fjs[0];
                fjDiag = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                       " fjCount={0} wbCount={1} fjAuto={2} fjConn=({3:0.000},{4:0.000})",
                                       fjs.Length, wbs.Length, fj.autoConfigureConnectedAnchor,
                                       fj.connectedAnchor.x, fj.connectedAnchor.y);
            }
            else
            {
                fjDiag = " fjCount=0 wbCount=" + wbs.Length +
                         " idWall=" + idWall + " name=" + Root(idWall).name;
            }
        }
        if (!host)
            Global.main.TogglePaused();
        yield return Wait(baseT + 2.1);
        hotfixDragStart = baseT + 2.1;
        if (!host)
            Call("Command", idA, 0, (Vector2)Root(idA).transform.position, "grab");
        yield return Wait(baseT + 4.3);
        if (!host)
            Global.main.TogglePaused();
        yield return Wait(baseT + 5.5);
        float stretchDist = Vector2.Distance(Root(idA).transform.position, new Vector2(0, 9));
        bool stretchStay = stretchDist < 0.35f;
        int hotWires = (int)Prop("WireCount");
        if (host)
        {
            var srb = Root(idSlow).GetComponent<Rigidbody2D>();
            srb.gravityScale = 0f;
            srb.velocity = new Vector2(3f, 0f);
        }
        else
        {
            Global.main.ToggleSlowmotion();
        }
        yield return Wait(baseT + 6.5);
        var slowXs = new List<float>();
        while (clock < baseT + 7.7)
        {
            yield return new WaitForEndOfFrame();
            if (Root(idSlow))
                slowXs.Add(Root(idSlow).transform.position.x);
        }
        float slowDx = slowXs.Count > 1 ? slowXs[slowXs.Count - 1] - slowXs[0] : 0f;
        int slowMoving = 0;
        float slowMaxJump = 0f;
        for (int i = 1; i < slowXs.Count; i++)
        {
            float d = Mathf.Abs(slowXs[i] - slowXs[i - 1]);
            if (d > 1e-4f)
                slowMoving++;
            if (d > slowMaxJump)
                slowMaxJump = d;
        }
        float slowRatio = slowXs.Count > 1 ? (float)slowMoving / (slowXs.Count - 1) : 0f;
        bool slowSmooth = slowDx > 0.3f && slowRatio >= 0.45f && slowMaxJump < 0.08f;
        Log.Log(string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "LAB hotfix wallStay={0} stretchStay={1} slowSmooth={2} wallDist={3:0.000} wallShift={11:0.000} " +
                "wallStart=({12:0.000},{13:0.000}) wallNow=({14:0.000},{15:0.000}){16} stretchDist={4:0.000} " +
                "wires={5} slowDx={6:0.000} slowRatio={7:0.000} slowMaxJump={8:0.000} slowSamples={9} ts={10:0.000}",
            wallStay, stretchStay, slowSmooth, wallDist, stretchDist, hotWires, slowDx, slowRatio,
            slowMaxJump, slowXs.Count, Time.timeScale, wallShift, wallStart.x, wallStart.y, wallNow.x,
            wallNow.y, fjDiag));
        yield return Wait(baseT + 8.0);
    }
}

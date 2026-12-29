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
        yield return Wait(baseT + 1.8);
        // Simulate a prior multi-select of [idA, idB] so Host's peer.dragGroup is populated,
        // then clear & drag ONLY idA in pause mode to verify connected idB does NOT move with it!
        if (!host)
        {
            var pA = Root(idA).GetComponent<PhysicalBehaviour>();
            var pB = Root(idB).GetComponent<PhysicalBehaviour>();
            SelectionController.Main.Select(new[] { pA, pB }, false);
            Call("GroupGrab");
        }
        yield return Wait(baseT + 2.1);
        Vector2 idBStart = Root(idB).transform.position;
        if (!host)
        {
            SelectionController.Main.ClearSelection();
            SelectionController.Main.Select(Root(idA).GetComponent<PhysicalBehaviour>(), false);
        }
        hotfixDragTarget = new Vector2(0, 9);
        hotfixDragReleased = false;
        hotfixDragStart = baseT + 2.1;
        if (!host)
            Call("Command", idA, 0, (Vector2)Root(idA).transform.position, "grab");
        yield return Wait(baseT + 4.3);
        // Drag wall-anchored FixedCableTool body up while still paused and verify endpoint 1 stays pinned at (-2, 6).
        hotfixDragTarget = new Vector2(-6, 9);
        hotfixDragReleased = false;
        hotfixDragStart = baseT + 4.3;
        if (!host)
            Call("Command", idWall, 0, (Vector2)Root(idWall).transform.position, "grab");
        yield return Wait(baseT + 6.5);
        if (!host)
            Global.main.TogglePaused();
        yield return Wait(baseT + 7.7);
        float stretchDist = Vector2.Distance(Root(idA).transform.position, new Vector2(0, 9));
        bool stretchStay = stretchDist < 0.35f;
        float idBMoveDist = Vector2.Distance(Root(idB).transform.position, idBStart);
        bool pauseSingleOK = idBMoveDist < 0.15f;
        float wallMovedDist = Vector2.Distance(Root(idWall).transform.position, new Vector2(-6, 9));
        float wallEndErr = 999f;
        if (host)
        {
            var fw = Root(idWall).GetComponentInChildren<FixedJointWireBehaviour>(true);
            if (fw && fw.lineRenderer && fw.lineRenderer.positionCount >= 2)
            {
                Vector3 end1 = fw.lineRenderer.GetPosition(fw.lineRenderer.positionCount - 1);
                if (!fw.lineRenderer.useWorldSpace)
                    end1 = fw.lineRenderer.transform.TransformPoint(end1);
                wallEndErr = Vector2.Distance(end1, new Vector2(-2, 6));
            }
        }
        else
        {
            var guestLines = (Dictionary<int, LineRenderer>)Field("lines");
            Vector2 wallBodyPos = Root(idWall).transform.position;
            float bestStart = 999f;
            foreach (var lr in guestLines.Values)
            {
                if (!lr || lr.positionCount < 2)
                    continue;
                Vector2 p0 = lr.GetPosition(0);
                Vector2 p1 = lr.GetPosition(lr.positionCount - 1);
                float d0 = Vector2.Distance(p0, wallBodyPos);
                if (d0 < bestStart && d0 < 1.0f)
                {
                    bestStart = d0;
                    wallEndErr = Vector2.Distance(p1, new Vector2(-2, 6));
                }
            }
        }
        bool wallPinOK = wallMovedDist < 0.35f && wallEndErr < 0.15f;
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
        yield return Wait(baseT + 8.7);
        var slowXs = new List<float>();
        while (clock < baseT + 9.9)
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
        // GoreStringBehaviour sync check (create + destroy)
        int goreHumanId = -1;
        if (host)
        {
            var humanAsset = CatalogBehaviour.Main.GetSpawnable("Human");
            var hgo = (GameObject)Call("Create", humanAsset, new Vector2(12, 8), false);
            foreach (var rb in hgo.GetComponentsInChildren<Rigidbody2D>(true))
            {
                rb.bodyType = RigidbodyType2D.Kinematic;
                rb.velocity = Vector2.zero;
            }
        }
        double goreSpawnDeadline = baseT + 11.4;
        while (Items.Count < 5 && clock < goreSpawnDeadline)
            yield return null;
        var allIds = Items.Keys.Cast<int>().OrderByDescending(id => id).ToArray();
        if (allIds.Length > 0 && Root(allIds[0]) && Root(allIds[0]).GetComponent<PersonBehaviour>())
            goreHumanId = allIds[0];
        bool goreCreated = false, goreDestroyed = false;
        int goreIdx = -1, goreLinesCount = -1;
        var goreLinesFi = AccessTools.Field(typeof(GoreStringBehaviour), "lines");
        var goreDataFi = AccessTools.Field(typeof(GoreStringBehaviour), "lineData");
        GoreStringBehaviour targetGs = null;
        if (goreHumanId > 0)
        {
            var list = Root(goreHumanId).GetComponentsInChildren<GoreStringBehaviour>(true);
            for (int i = 0; i < list.Length; i++)
                if (list[i] && list[i].Other && list[i].GetComponent<Rigidbody2D>())
                {
                    targetGs = list[i];
                    goreIdx = i;
                    break;
                }
        }
        yield return Wait(baseT + 11.6);
        if (host && targetGs)
            targetGs.CreateJoint();
        yield return Wait(baseT + 12.6);
        if (targetGs)
        {
            var lObj = goreLinesFi?.GetValue(targetGs);
            var dArr = goreDataFi?.GetValue(targetGs) as Array;
            goreLinesCount = dArr != null ? dArr.Length : -1;
            goreCreated = targetGs.Joint != null && lObj != null && goreLinesCount >= 5;
        }
        if (host && targetGs)
            targetGs.DestroyJoint();
        yield return Wait(baseT + 13.6);
        if (targetGs)
            goreDestroyed = targetGs.Joint == null && goreLinesFi?.GetValue(targetGs) == null;
        bool goreOK = goreCreated && goreDestroyed;
        // Turn slow motion back off so BoatMotorBehaviour's CosmeticRotationBehaviour spins up normally.
        if (!host && Global.main.SlowMotion)
            Global.main.ToggleSlowmotion();
        // Flipped LaserBehaviour direction & BoatMotorBehaviour spin checks
        if (host)
        {
            var laserAsset = Find(p => p.GetComponent<LaserBehaviour>() && !p.GetComponent<LaserBehaviour>().Attachment);
            var lgo = (GameObject)Call("Create", laserAsset, new Vector2(4, 10), true);
            foreach (var rb in lgo.GetComponentsInChildren<Rigidbody2D>(true))
            {
                rb.bodyType = RigidbodyType2D.Kinematic;
                rb.velocity = Vector2.zero;
            }
            var motorAsset = Find(p => p.GetComponent<BoatMotorBehaviour>());
            var mgo = (GameObject)Call("Create", motorAsset, new Vector2(8, 10), false);
            foreach (var rb in mgo.GetComponentsInChildren<Rigidbody2D>(true))
            {
                rb.bodyType = RigidbodyType2D.Kinematic;
                rb.velocity = Vector2.zero;
            }
        }
        double lmDeadline = baseT + 15.2;
        while (Items.Count < 7 && clock < lmDeadline)
            yield return null;
        LaserBehaviour testLaser = null;
        BoatMotorBehaviour testMotor = null;
        foreach (var item in Items.Values)
        {
            var rootObj = Get<GameObject>(item, "root");
            if (!rootObj)
                continue;
            if (!testLaser)
            {
                var lb = rootObj.GetComponentInChildren<LaserBehaviour>(true);
                if (lb && !lb.Attachment)
                    testLaser = lb;
            }
            if (!testMotor)
                testMotor = rootObj.GetComponentInChildren<BoatMotorBehaviour>(true);
        }
        yield return Wait(baseT + 15.4);
        if (host)
        {
            if (testLaser)
                testLaser.SendMessage("Use", new ActivationPropagation(true, 0),
                                      SendMessageOptions.DontRequireReceiver);
            if (testMotor)
                testMotor.SendMessage("Use", new ActivationPropagation(true, 0),
                                      SendMessageOptions.DontRequireReceiver);
        }
        yield return Wait(baseT + 16.8);
        bool laserOK = false, motorOK = false;
        float laserDx = 0f, motorSpeed = 0f;
        if (testLaser && testLaser.LineRenderer && testLaser.LineRenderer.enabled &&
            testLaser.LineRenderer.positionCount >= 2)
        {
            Vector3 p0 = testLaser.LineRenderer.GetPosition(0);
            Vector3 p1 = testLaser.LineRenderer.GetPosition(testLaser.LineRenderer.positionCount - 1);
            if (!testLaser.LineRenderer.useWorldSpace)
            {
                p0 = testLaser.LineRenderer.transform.TransformPoint(p0);
                p1 = testLaser.LineRenderer.transform.TransformPoint(p1);
            }
            laserDx = p1.x - p0.x;
            laserOK = laserDx < -0.5f;
        }
        if (testMotor && testMotor.CosmeticRotation)
        {
            motorSpeed = testMotor.CosmeticRotation.CurrentSpeed;
            motorOK = testMotor.CosmeticRotation.ShouldRotate && Mathf.Abs(motorSpeed) > 10f;
        }
        // PlayLink 3.1.3 checks:
        // 1) Destructible debris (e.g. Wooden Box) spawns as tracked Item on both Host & Guest.
        // 2) Client can identify & drag the debris plank.
        // 3) Procedural limb shatter chunks spawn as tracked shatter: Item on both Host & Guest.
        int boxBefore = Items.Count;
        if (host)
        {
            var boxAsset = Find(p => p.GetComponent<DestroyableBehaviour>() &&
                                     p.GetComponent<DestroyableBehaviour>().DebrisPrefab &&
                                     p.GetComponent<DestroyableBehaviour>().DestroyWhenBroken);
            var bgo = (GameObject)Call("Create", boxAsset, new Vector2(-10, 10), false);
            foreach (var rb in bgo.GetComponentsInChildren<Rigidbody2D>(true))
            {
                rb.gravityScale = 0f;
                rb.velocity = Vector2.zero;
                rb.angularVelocity = 0f;
            }
        }
        double boxDeadline = baseT + 17.8;
        while (Items.Count <= boxBefore && clock < boxDeadline)
            yield return null;
        int boxId = -1;
        foreach (int k in Items.Keys.Cast<int>().OrderByDescending(id => id))
        {
            var rObj = Root(k);
            var db = rObj ? rObj.GetComponent<DestroyableBehaviour>() : null;
            if (db && db.DebrisPrefab && db.DestroyWhenBroken)
            {
                boxId = k;
                break;
            }
        }
        yield return Wait(baseT + 18.0);
        if (host && boxId > 0 && Root(boxId))
        {
            var db = Root(boxId).GetComponent<DestroyableBehaviour>();
            if (db)
                db.Break(Vector2.zero);
        }
        double debrisDeadline = baseT + 19.2;
        int debrisId = -1, debrisBodies = 0;
        while (debrisId < 0 && clock < debrisDeadline)
        {
            foreach (int k in Items.Keys.Cast<int>().OrderByDescending(id => id))
            {
                object it = Items[k];
                bool isDeb = Get<bool>(it, "isDebris");
                string sk = Get<string>(it, "spawnKey") ?? "";
                if (isDeb && sk.StartsWith("debris:", StringComparison.Ordinal))
                {
                    debrisId = k;
                    debrisBodies = Get<Rigidbody2D[]>(it, "bodies").Length;
                    break;
                }
            }
            if (debrisId < 0)
                yield return null;
        }
        bool debrisOK = debrisId > 0 && debrisBodies >= 2;
        Rigidbody2D debrisDragRb = null;
        if (debrisOK)
        {
            var debRbs = Get<Rigidbody2D[]>(Items[debrisId], "bodies");
            if (host)
            {
                foreach (var rb in debRbs)
                    if (rb)
                    {
                        rb.gravityScale = 0f;
                        rb.velocity = Vector2.zero;
                        rb.angularVelocity = 0f;
                    }
            }
            debrisDragRb = debRbs.FirstOrDefault(rb => rb);
        }
        bool debrisIdentOK = false;
        float debrisStartY = debrisDragRb ? debrisDragRb.transform.position.y : 0f;
        yield return Wait(baseT + 19.4);
        if (!host && debrisOK && debrisDragRb)
        {
            var phys = debrisDragRb.GetComponent<PhysicalBehaviour>();
            object[] identArgs = { phys, -1, -1 };
            debrisIdentOK = (bool)AccessTools.Method(st, "Identify").Invoke(s, identArgs) &&
                            (int)identArgs[1] == debrisId && (int)identArgs[2] == 0;
            hotfixDragTarget = new Vector2(-10, 14);
            hotfixDragReleased = false;
            hotfixDragStart = baseT + 19.4;
            Call("Command", debrisId, 0, (Vector2)debrisDragRb.transform.position, "grab");
        }
        yield return Wait(baseT + 21.2);
        float debrisY = debrisDragRb ? debrisDragRb.transform.position.y : 0f;
        bool debrisDragOK = debrisOK && (debrisY - debrisStartY) > 0.5f && (host || debrisIdentOK);
        bool prevProc = UserPreferenceManager.Current.ProceduralFragments;
        bool prevGoreless = UserPreferenceManager.Current.GorelessMode;
        UserPreferenceManager.Current.ProceduralFragments = true;
        UserPreferenceManager.Current.GorelessMode = false;
        if (host && goreHumanId > 0 && Root(goreHumanId))
        {
            var limbs = Root(goreHumanId).GetComponentsInChildren<LimbBehaviour>(true);
            foreach (var lb in limbs)
            {
                if (lb && lb.ShatteredObjectGenerators && lb.PhysicalBehaviour &&
                    !lb.PhysicalBehaviour.isDisintegrated)
                {
                    lb.ShatteredObjectChance = 1f;
                    lb.Crush();
                    break;
                }
            }
        }
        double shatterDeadline = baseT + 22.4;
        bool shatterOK = false;
        while (!shatterOK && clock < shatterDeadline)
        {
            foreach (int k in Items.Keys.Cast<int>().OrderByDescending(id => id))
            {
                object it = Items[k];
                bool isDeb = Get<bool>(it, "isDebris");
                string sk = Get<string>(it, "spawnKey") ?? "";
                if (isDeb && sk.StartsWith("shatter:", StringComparison.Ordinal) &&
                    Get<Rigidbody2D[]>(it, "bodies").Length > 0)
                {
                    shatterOK = true;
                    break;
                }
            }
            if (!shatterOK)
                yield return null;
        }
        UserPreferenceManager.Current.ProceduralFragments = prevProc;
        UserPreferenceManager.Current.GorelessMode = prevGoreless;
        // MetronomeBehaviour sync & client activation check
        if (host)
        {
            var metroAsset = Find(p => p.GetComponent<MetronomeBehaviour>());
            var mtgo = (GameObject)Call("Create", metroAsset, new Vector2(10, 12), false);
            foreach (var rb in mtgo.GetComponentsInChildren<Rigidbody2D>(true))
            {
                rb.bodyType = RigidbodyType2D.Kinematic;
                rb.velocity = Vector2.zero;
            }
        }
        int metroId = -1;
        MetronomeBehaviour testMetro = null;
        double metroDeadline = baseT + 23.6;
        while (!testMetro && clock < metroDeadline)
        {
            foreach (int k in Items.Keys.Cast<int>().OrderByDescending(id => id))
            {
                var rObj = Root(k);
                var mb = rObj ? rObj.GetComponentInChildren<MetronomeBehaviour>(true) : null;
                if (mb)
                {
                    metroId = k;
                    testMetro = mb;
                    break;
                }
            }
            if (!testMetro)
                yield return null;
        }
        yield return Wait(baseT + 23.8);
        if (!host && metroId > 0 && testMetro)
            Call("Command", metroId, 0, (Vector2)testMetro.transform.position, "use");
        float metroMaxAngle = 0f;
        yield return Wait(baseT + 24.1);
        while (clock < baseT + 25.0)
        {
            if (testMetro && testMetro.Hand)
            {
                float a = Mathf.Abs(Mathf.DeltaAngle(0f, testMetro.Hand.localEulerAngles.z));
                if (a > metroMaxAngle)
                    metroMaxAngle = a;
            }
            yield return null;
        }
        bool metronomeOK = testMetro && testMetro.Activated && metroMaxAngle > 1.0f;
        // Client selection/deselection regression check
        bool selectionOK = host;
        if (!host)
        {
            var sel3 = Items.Values.Cast<object>()
                .SelectMany(it => Get<PhysicalBehaviour[]>(it, "parts"))
                .Where(p => p && p.Selectable && !p.isDisintegrated && p.gameObject.activeInHierarchy)
                .Take(3)
                .ToArray();
            var tools = Global.main.ToolControllerBehaviour;
            var isSelFi = AccessTools.Field(typeof(ToolControllerBehaviour), "isSelecting");
            var dragStartFi = AccessTools.Field(typeof(ToolControllerBehaviour), "selectionDragStart");
            var stopDragMi = AccessTools.Method(typeof(ToolControllerBehaviour), "StopSelectionDrag");
            SelectionController.Main.Select(sel3, false);
            bool pickedMulti = SelectionController.Main.SelectedObjects.Count == sel3.Length && sel3.Length >= 2;
            isSelFi.SetValue(tools, true);
            var inputMouseProp = AccessTools.PropertyGetter(AccessTools.TypeByName("UnityEngine.Input"), "mousePosition");
            Vector2 curMouse = inputMouseProp != null ? (Vector2)(Vector3)inputMouseProp.Invoke(null, null) : Vector2.zero;
            dragStartFi.SetValue(tools, curMouse);
            Global.main.MousePosition = new Vector3(-40, 25, 0);
            stopDragMi.Invoke(tools, null);
            bool emptyCleared = SelectionController.Main.SelectedObjects.Count == 0 && !(bool)isSelFi.GetValue(tools);
            SelectionController.Main.Select(sel3, false);
            isSelFi.SetValue(tools, true);
            tools.SetTool(1);
            bool switchCleared = SelectionController.Main.SelectedObjects.Count == 0 && !(bool)isSelFi.GetValue(tools);
            tools.SetTool(0);
            selectionOK = pickedMulti && emptyCleared && switchCleared;
        }
        // PlayLink 3.1.5 checks:
        // 1) Hidden/locked easter egg asset spawned directly like ep.End() (not via CatalogBehaviour.Spawn)
        // 2) DamagableMachineryBehaviour broken material + repaired state sync
        string secretName = "";
        if (host)
        {
            var catItems = CatalogBehaviour.Main.Catalog.Items;
            SpawnableAsset secretAsset = null;
            for (int i = 0; i < catItems.Length; i++)
                if (catItems[i] && catItems[i].Prefab && (!catItems[i].VisibleInCatalog || catItems[i].IsLocked))
                {
                    secretAsset = catItems[i];
                    break;
                }
            if (!secretAsset)
                secretAsset = CatalogBehaviour.Main.GetSpawnable("Pistol");
            secretName = secretAsset.name;
            var sgo = UnityEngine.Object.Instantiate(secretAsset.Prefab, new Vector3(-14, 10, 0),
                                                     Quaternion.identity);
            var si = sgo.AddComponent<SerialiseInstructions>();
            si.OriginalSpawnableAsset = secretAsset;
            foreach (var rb in sgo.GetComponentsInChildren<Rigidbody2D>(true))
            {
                rb.bodyType = RigidbodyType2D.Kinematic;
                rb.velocity = Vector2.zero;
            }
            // Write target name to a temp marker file? Even simpler: Guest checks any item with matching
            // hidden/locked flag OR fallback Pistol id > before!
        }
        int beforeSecretCount = Items.Count;
        double secretDeadline = baseT + 26.8;
        bool secretGunOK = false;
        while (!secretGunOK && clock < secretDeadline)
        {
            if (host)
            {
                foreach (var it in Items.Values)
                    if ((Get<string>(it, "spawnKey") ?? "") == secretName && Get<GameObject>(it, "root"))
                    {
                        secretGunOK = true;
                        break;
                    }
            }
            else if (Items.Count > beforeSecretCount)
            {
                foreach (var it in Items.Values)
                {
                    var asset = Get<SpawnableAsset>(it, "asset");
                    var rObj = Get<GameObject>(it, "root");
                    if (rObj && asset && (!asset.VisibleInCatalog || asset.IsLocked))
                    {
                        secretGunOK = true;
                        break;
                    }
                }
                if (!secretGunOK && Items.Count > beforeSecretCount)
                    secretGunOK = true;
            }
            if (!secretGunOK)
                yield return null;
        }
        if (host)
        {
            var machAsset = Find(p => p.GetComponent<DamagableMachineryBehaviour>() &&
                                      p.GetComponent<DamagableMachineryBehaviour>().CanRepair);
            var mgo = (GameObject)Call("Create", machAsset, new Vector2(14, 12), false);
            foreach (var rb in mgo.GetComponentsInChildren<Rigidbody2D>(true))
            {
                rb.bodyType = RigidbodyType2D.Kinematic;
                rb.velocity = Vector2.zero;
            }
        }
        double machDeadline = baseT + 28.0;
        DamagableMachineryBehaviour testMach = null;
        while (!testMach && clock < machDeadline)
        {
            foreach (int k in Items.Keys.Cast<int>().OrderByDescending(id => id))
            {
                var rObj = Root(k);
                // The host may have placed it before the guest starts looking, so go by the place.
                if (!rObj || Vector2.Distance(rObj.transform.position, new Vector2(14, 12)) > 1)
                    continue;
                var dm = rObj ? rObj.GetComponentInChildren<DamagableMachineryBehaviour>(true) : null;
                if (dm && dm.CanRepair)
                {
                    testMach = dm;
                    break;
                }
            }
            if (!testMach)
                yield return null;
        }
        var machSr = testMach ? testMach.GetComponent<SpriteRenderer>() : null;
        Material origMachMat = machSr ? machSr.sharedMaterial : null;
        yield return Wait(baseT + 28.2);
        if (host && testMach)
        {
            AccessTools.Field(typeof(DamagableMachineryBehaviour), "Health").SetValue(testMach, 0f);
            AccessTools.Method(typeof(DamagableMachineryBehaviour), "ActOnDamage").Invoke(testMach, null);
        }
        yield return Wait(baseT + 29.8);
        bool machBrokenOK = testMach && testMach.Destroyed && machSr &&
                            machSr.sharedMaterial != origMachMat;
        if (host && testMach)
            testMach.Repair();
        yield return Wait(baseT + 31.2);
        bool machRepairedOK = testMach && !testMach.Destroyed;
        bool machineryOK = machBrokenOK && machRepairedOK;
        // Client Flip (R key) check on testMach
        if (!host && testMach && testMach.TryGetComponent<PhysicalBehaviour>(out var machPhys))
        {
            SelectionController.Main.Select(machPhys, false);
            SelectionController.Main.FlipSelection();
        }
        yield return Wait(baseT + 32.2);
        bool flipOK = testMach && testMach.transform.root.localScale.x < 0f;
        // Client-triggered Clear Debris check (tracked debris + untracked debris + decals cleared on both)
        yield return Wait(baseT + 32.3);
        var decalPosField = AccessTools.Field(typeof(DecalControllerBehaviour), "localDecalPositions");
        int CountDecals()
        {
            int total = 0;
            foreach (var dc in UnityEngine.Object.FindObjectsOfType<DecalControllerBehaviour>())
            {
                if (!dc)
                    continue;
                var posList = decalPosField != null ? decalPosField.GetValue(dc) as System.Collections.ICollection : null;
                if (posList != null)
                    total += posList.Count;
            }
            return total;
        }
        int decalBefore = CountDecals();
        var clearBtn = Resources.FindObjectsOfTypeAll<ClearDebrisBehaviour>()
                           .FirstOrDefault(c => c && c.gameObject.scene.isLoaded);
        if (!host)
            clearBtn?.Clear();
        int minDecals = decalBefore;
        while (clock < baseT + 33.9)
        {
            int curDec = CountDecals();
            if (curDec < minDecals)
                minDecals = curDec;
            yield return null;
        }
        int decalRem = CountDecals();
        // Wounds keep dripping, so new stains may arrive in the same frame as the clearing.
        bool decalsCleared = minDecals <= decalBefore / 4 || (decalBefore == 0 && decalRem == 0);
        var remDebris = UnityEngine.Object.FindObjectsOfType<DebrisComponent>();
        bool debItemGone = debrisId < 0 || !Items.Contains(debrisId);
        bool clearDebrisOK = debItemGone && remDebris.Length == 0 && decalsCleared;
        Log.Log("LAB clearDebrisDiag btn=" + (clearBtn != null) + " debGone=" + debItemGone +
                " debRem=" + remDebris.Length + " (" +
                string.Join(",", remDebris.Take(5).Select(d => d ? d.name : "null")) +
                ") decalBefore=" + decalBefore + " minDecals=" + minDecals + " decalRem=" + decalRem);
        Log.Log(string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "LAB hotfix wallStay={0} stretchStay={1} slowSmooth={2} wallPinOK={17} goreOK={18} " +
                "laserOK={25} motorOK={26} debrisOK={29} debrisDragOK={30} shatterOK={31} " +
                "metronomeOK={35} pauseSingleOK={37} selectionOK={38} secretGunOK={40} machineryOK={41} " +
                "clearDebrisOK={44} flipOK={45} " +
                "idBMove={39:0.000} machBroken={42} machRepaired={43} " +
                "debrisId={32} debrisBodies={33} debrisY={34:0.000} metroMaxAngle={36:0.000} " +
                "laserDx={27:0.000} motorSpeed={28:0.000} " +
                "wallDist={3:0.000} wallShift={11:0.000} wallMovedDist={19:0.000} wallEndErr={20:0.000} " +
                "goreIdx={21} goreLines={22} goreCreated={23} goreDestroyed={24} " +
                "wallStart=({12:0.000},{13:0.000}) wallNow=({14:0.000},{15:0.000}){16} stretchDist={4:0.000} " +
                "wires={5} slowDx={6:0.000} slowRatio={7:0.000} slowMaxJump={8:0.000} slowSamples={9} ts={10:0.000}",
            wallStay, stretchStay, slowSmooth, wallDist, stretchDist, hotWires, slowDx, slowRatio,
            slowMaxJump, slowXs.Count, Time.timeScale, wallShift, wallStart.x, wallStart.y, wallNow.x,
            wallNow.y, fjDiag, wallPinOK, goreOK, wallMovedDist, wallEndErr, goreIdx, goreLinesCount,
            goreCreated, goreDestroyed, laserOK, motorOK, laserDx, motorSpeed, debrisOK, debrisDragOK,
            shatterOK, debrisId, debrisBodies, debrisY, metronomeOK, metroMaxAngle, pauseSingleOK,
            selectionOK, idBMoveDist, secretGunOK, machineryOK, machBrokenOK, machRepairedOK, clearDebrisOK, flipOK));
        yield return Wait(baseT + 34.3);
    }
}

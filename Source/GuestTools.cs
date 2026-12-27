using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using HarmonyLib;

namespace PlayLink
{
    public sealed partial class Session
    {
        const byte Edit = 21, Cleared = 22;
        enum ActionId : byte
        {
            All,
            Debris,
            Living,
            Pause,
            Slow,
            Undo,
            Freeze,
            Ignite,
            Weightless,
            Collision,
            Flip,
            Delete,
            Use,
            Copy,
            PasteCopy,
            ContextOption,
            Amalgamate
        }
        int contextWire;
        static void PatchTools(Harmony patch)
        {
            void Hook(Type t, string name, string fn) =>
                patch.Patch(AccessTools.Method(t, name), prefix: new HarmonyMethod(typeof(Session), fn));
            Hook(typeof(ToolControllerBehaviour), "HandleTools", nameof(UseNativeSelection));
            Hook(typeof(ToolControllerBehaviour), "DetermineHovering", nameof(HoverReplica));
            Hook(typeof(ToolControllerBehaviour), "StopSelectionDrag", nameof(FinishBox));
            Hook(typeof(ToolControllerBehaviour), "StartSelectionDrag", nameof(AllowBox));
            Hook(typeof(DragTool), "OnSelect", nameof(BeginHold));
            Hook(typeof(DragTool), "OnHold", nameof(LocalTools));
            Hook(typeof(DragTool), "OnDeselect", nameof(EndHold));
            Hook(typeof(SelectionController), "UserDeleteSelection", nameof(DeleteSelected));
            Hook(typeof(SelectionController), "FlipSelection", nameof(FlipSelected));
            Hook(typeof(ClearButtonBehaviour), "ClearEverything", nameof(ClearEverything));
            Hook(typeof(ClearDebrisBehaviour), "Clear", nameof(ClearDebris));
            Hook(typeof(ClearLivingBehaviour), "Clear", nameof(ClearLiving));
            Hook(typeof(Global), "TogglePaused", nameof(PauseGame));
            Hook(typeof(Global), "ToggleSlowmotion", nameof(SlowGame));
            Hook(typeof(UndoControllerBehaviour), "Undo", nameof(UndoEdit));
            foreach (var name in new[] { "FreezeAction", "IgniteAction", "WeightlessAction",
                                         "NoCollideAction", "ActivateAction", "AmalgamateAction" })
                Hook(typeof(ContextMenuBehaviour), name, nameof(ContextAction));
            patch.Patch(AccessTools.Method(typeof(ContextMenuBehaviour), "Show", new[] { typeof(Vector2) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(PrepareContextMenu)),
                        postfix: new HarmonyMethod(typeof(Session), nameof(FinishContextMenu)));
            patch.Patch(AccessTools.PropertyGetter(typeof(ContextMenuBehaviour), "CanDelete"),
                        postfix: new HarmonyMethod(typeof(Session), nameof(CanDeleteWire)));
            Hook(typeof(ContextMenuBehaviour), "DeleteAction", nameof(DeleteContextAction));
            patch.Patch(AccessTools.Method(typeof(ContextMenuBehaviour), "Hide"),
                        postfix: new HarmonyMethod(typeof(Session), nameof(ClearContextWire)));
            patch.Patch(AccessTools.Method(typeof(ContextMenuBehaviour), "CreateButton",
                                           new[] { typeof(ContextMenuButton) }),
                        postfix: new HarmonyMethod(typeof(Session), nameof(BindDynamicButton)));
            patch.Patch(
                AccessTools.Constructor(typeof(Clipboard),
                                        new[] { typeof(IEnumerable<PhysicalBehaviour>), typeof(Vector3) }),
                postfix: new HarmonyMethod(typeof(Session), nameof(CopyOnHost)));
            patch.Patch(
                AccessTools.Method(typeof(ObjectStateConverter), "Convert",
                                   new[] { typeof(IEnumerable<ObjectState>), typeof(Vector3), typeof(bool) }),
                prefix: new HarmonyMethod(typeof(Session), nameof(PasteOnHost)));
        }
        static bool UseNativeSelection(ToolControllerBehaviour __instance) =>
            !IsReplica || (Main.mode < 0 && __instance.CurrentTool is DragTool);
        static bool AllowBox() =>
            !IsReplica || (Main.intent < 0 &&
                           (!Global.main.ResizeHandles || !Global.main.ResizeHandles.IsHovering));
        static bool HoverReplica(ref PhysicalBehaviour ___currentlyHovering)
        {
            if (!IsReplica)
                return true;
            var p = Main.Pick(Global.main.MousePosition);
            ___currentlyHovering = p;
            if (SelectionController.Main.CurrentlyUnderMouse != p)
                SelectionController.Main.SetHovering(p);
            return false;
        }
        // Replica bodies do not participate in Physics2D queries. Test local sprite bounds and
        // use the same priority, area, mass and draw-order preferences as the native picker.
        PhysicalBehaviour Pick(Vector2 mouse)
        {
            PhysicalBehaviour best = null;
            float score = float.NegativeInfinity;
            var pref = UserPreferenceManager.Current.ToolSelectionMode;
            foreach (var item in items.Values)
                foreach (var p in item.parts)
                {
                    if (!p || !p.Selectable || p.isDisintegrated || !p.gameObject.activeInHierarchy)
                        continue;
                    var sr = p.spriteRenderer;
                    if (!sr || !sr.enabled || !sr.sprite)
                        continue;
                    var bounds = sr.bounds;
                    if (!bounds.Contains(new Vector3(mouse.x, mouse.y, bounds.center.z)))
                        continue;
                    var local = (Vector2)sr.transform.InverseTransformPoint(mouse);
                    if (sr.flipX)
                        local.x = -local.x;
                    if (sr.flipY)
                        local.y = -local.y;
                    if (sr.drawMode == SpriteDrawMode.Simple)
                    {
                        if (!sr.sprite.bounds.Contains(local))
                            continue;
                    }
                    else if (Mathf.Abs(local.x) > sr.size.x * 0.5f || Mathf.Abs(local.y) > sr.size.y * 0.5f)
                    {
                        continue;
                    }
                    float value =
                        pref == ToolControllerBehaviour.ToolSelectionMode.Depth
                            ? SortingLayer.GetLayerValueFromID(sr.sortingLayerID) * 65536f + sr.sortingOrder
                        : pref == ToolControllerBehaviour.ToolSelectionMode.Mass ? -p.InitialMass
                                                                                 : -p.ObjectAreaByMass;
                    if (!best ||
                        (p.SelectionPriority != best.SelectionPriority
                             ? p.SelectionPriority && !best.SelectionPriority
                             : value > score))
                    {
                        best = p;
                        score = value;
                    }
                }
            return best;
        }
        static bool FinishBox(ref bool ___isSelecting, Vector2 ___selectionDragStart)
        {
            if (!IsReplica || !___isSelecting)
                return true;
            ___isSelecting = false;
            SelectionBoxBehaviour.Main.Hide();
            if (((Vector2)Input.mousePosition - ___selectionDragStart).sqrMagnitude < 200)
                return false;
            Vector2 a = Global.main.camera.ScreenToWorldPoint(___selectionDragStart),
                    b = Global.main.MousePosition;
            var area = new Bounds((a + b) * .5f, new Vector3(Mathf.Abs(a.x - b.x), Mathf.Abs(a.y - b.y), 2));
            SelectionController.Main.Select(Main.items.Values.SelectMany(x => x.parts)
                                                .Where(p => p && p.Selectable && !p.isDisintegrated &&
                                                            p.spriteRenderer &&
                                                            area.Intersects(p.spriteRenderer.bounds)),
                                            InputSystem.Held("fast"));
            return false;
        }
        bool Identify(PhysicalBehaviour p, out int id, out int index)
        {
            id = index = -1;
            return p && ids.TryGetValue(p.transform.root.gameObject, out id) &&
                   items.TryGetValue(id, out var item) && (index = Array.IndexOf(item.parts, p)) >= 0;
        }
        static bool BeginHold(DragTool __instance)
        {
            if (!IsReplica)
                return true;
            if (Global.main.ResizeHandles && Global.main.ResizeHandles.IsHovering)
                return false;
            var p = __instance.ActiveSingleSelected;
            if (Main.Identify(p, out int id, out int index) && !p.isDisintegrated &&
                !p.GetComponentInChildren<Undraggable>())
            {
                Main.Command(id, index, Global.main.MousePosition, "grab");
                p.ShowOutline = false;
            }
            return false;
        }
        static bool EndHold()
        {
            if (!IsReplica)
                return true;
            Main.intent = -1;
            return false;
        }
        void Controls()
        {
            if (!Application.isFocused || blocked || Global.main.GetPausedMenu() || Global.ActiveUiBlock ||
                DialogBox.IsAnyDialogboxOpen)
                return;
            if (Input.GetKeyDown(KeyCode.Backspace))
            {
                mode = startId = -1;
                Global.main.ToolControllerBehaviour.SetTool(0);
            }
            if (Input.GetKeyDown(KeyCode.B))
            {
                mode = mode + 1 >= Tools.Length ? -1 : mode + 1;
                startId = -1;
                if (mode < 0)
                    Global.main.ToolControllerBehaviour.SetTool(0);
            }
            bool fire = InputSystem.Down("activateDirect"), del = InputSystem.Down("delete");
            bool repeat = InputSystem.Held("activateDirect") && Time.unscaledTime >= repeatAt;
            if (mode < 0 && !fire && !del && !repeat)
                return;
            Vector2 mouse = Global.main.MousePosition;
            var p = Pick(mouse);
            Identify(p, out int id, out int index);
            if (mode >= 0)
            {
                WireInput(mouse, id, index);
                return;
            }
            if (intent >= 0)
            {
                id = intent;
                index = intentPart;
            }
            if (del && SelectionController.Main.SelectedObjects.Count > 0)
            {
                DeleteSelected();
                return;
            }
            if (del && SelectionController.Main.SelectedObjects.Count == 0 && id < 0)
            {
                CutAt(mouse);
                return;
            }
            if (fire && intent >= 0 && SelectionController.Main.SelectedObjects.Count > 1)
            {
                RequestEdit(ActionId.Use);
                return;
            }
            if (id < 0 || index < 0)
                return;
            if (fire || del)
                Command(id, index, mouse, del ? "delete" : "use");
            else if (repeat)
            {
                repeatAt = Time.unscaledTime + .035f;
                Send(Repeat, w =>
                             {
                                 w.Write(id);
                                 w.Write(index);
                             });
            }
        }
        static bool PauseGame() => Forward(ActionId.Pause);
        static bool SlowGame() => Forward(ActionId.Slow);
        static bool UndoEdit() => Forward(ActionId.Undo);
        static bool DeleteSelected() => Forward(ActionId.Delete);
        static bool FlipSelected() => Forward(ActionId.Flip);
        static bool Forward(ActionId kind)
        {
            if (!IsReplica)
                return true;
            Main.RequestEdit(kind);
            return false;
        }
        static void PrepareContextMenu()
        {
            if (!IsReplica)
                return;
            var hov = Main.Pick(Global.main.MousePosition);
            if (hov && !SelectionController.Main.SelectedObjects.Contains(hov))
                SelectionController.Main.Select(hov, InputSystem.Held("fast"));
            Main.contextWire = UserPreferenceManager.Current.DeleteWireByContextMenu
                                   ? Main.FindWireAt(Global.main.MousePosition, .3f)
                                   : 0;
        }
        // Clear stale Hover.CurrentlyHovering when not deleting a wire so ContextMenuBehaviour.HasObject
        // stays true and object buttons (Disable collision, Freeze, Ignite, Weightless, etc.) work reliably.
        static void FinishContextMenu(ref Hover ___priorSelectedToolBehaviour)
        {
            if (IsReplica && Main.contextWire == 0)
                ___priorSelectedToolBehaviour = null;
        }
        static void CanDeleteWire(ref bool __result)
        {
            if (IsReplica && Main.contextWire != 0)
                __result = true;
        }
        static bool DeleteContextAction(ContextMenuBehaviour __instance)
        {
            if (!IsReplica)
                return true;
            if (!__instance.isOpen)
                return false;
            if (Main.contextWire != 0)
            {
                int id = Main.contextWire;
                Main.contextWire = 0;
                Main.Send(Cut, w => w.Write(id));
                __instance.Hide();
                return false;
            }
            if (SelectionController.Main.SelectedObjects.Count > 0)
            {
                Main.RequestEdit(ActionId.Delete);
                __instance.Hide();
            }
            return false;
        }
        static void ClearContextWire()
        {
            if (IsReplica)
                Main.contextWire = 0;
        }
        static void BindDynamicButton(ContextMenuBehaviour __instance, ContextMenuButton __0,
                                      List<GameObject> ___dynamicButtons)
        {
            if (!IsReplica || ___dynamicButtons == null || ___dynamicButtons.Count == 0 ||
                string.IsNullOrEmpty(__0.Identity) || __0.Identity == "inspectLimb")
                return;
            var go = ___dynamicButtons[___dynamicButtons.Count - 1];
            if (!go)
                return;
            var btn = go.GetComponentInChildren<UnityEngine.UI.Button>();
            if (!btn)
                return;
            string identity = __0.Identity;
            btn.onClick.RemoveAllListeners();
            btn.onClick.AddListener(() =>
                                    {
                                        Main.RequestContextOption(identity);
                                        __instance.Hide();
                                    });
        }
        static bool ContextAction(ContextMenuBehaviour __instance, MethodBase __originalMethod)
        {
            if (!IsReplica)
                return true;
            if (__instance.isOpen && SelectionController.Main.SelectedObjects.Any(x => x))
            {
                switch (__originalMethod.Name)
                {
                case "FreezeAction":
                    Main.RequestEdit(ActionId.Freeze);
                    break;
                case "WeightlessAction":
                    Main.RequestEdit(ActionId.Weightless);
                    break;
                case "NoCollideAction":
                    Main.RequestEdit(ActionId.Collision);
                    break;
                case "IgniteAction":
                    Main.RequestEdit(ActionId.Ignite);
                    break;
                case "ActivateAction":
                    Main.RequestEdit(ActionId.Use);
                    break;
                case "AmalgamateAction":
                    Main.RequestEdit(ActionId.Amalgamate);
                    break;
                }
                __instance.Hide();
            }
            return false;
        }
        ObjectState[] copied;
        static void CopyOnHost(IEnumerable<PhysicalBehaviour> __0, Vector3 __1)
        {
            if (IsReplica)
                Main.RequestEdit(ActionId.Copy, __1, __0);
        }
        static bool PasteOnHost(IEnumerable<ObjectState> __0, Vector3 __1, bool __2, ref GameObject[] __result)
        {
            if (!IsReplica || !ClipboardControllerBehaviour.Main ||
                !ReferenceEquals(__0, ClipboardControllerBehaviour.Main.ObjectStateInClipboard?.States))
                return true;
            Main.RequestEdit(ActionId.PasteCopy, __1, null, __2);
            __result = Array.Empty<GameObject>();
            return false;
        }
        const byte DragSet = 27;
        uint gesture, groupGesture, activeGesture;
        bool sendingGroup, waitingForGroup;
        readonly HashSet<Rigidbody2D> dragGroup = new HashSet<Rigidbody2D>();
        void GroupGrab()
        {
            ++gesture;
            var selection = SelectionController.Main.SelectedObjects;
            sendingGroup = selection.Count >= 2 && selection.Count <= 2048;
            if (!sendingGroup)
                return;
            Send(DragSet, w =>
                          {
                              w.Write(gesture);
                              foreach (var p in selection)
                                  if (Identify(p, out var key, out var i))
                                  {
                                      w.Write(key);
                                      w.Write(i);
                                  }
                          });
        }
        void ReadGroup(BinaryReader r)
        {
            groupGesture = r.ReadUInt32();
            dragGroup.Clear();
            for (int i = 0; i < 2048 && r.BaseStream.Position < r.BaseStream.Length; i++)
            {
                if (Body(r.ReadInt32(), r.ReadInt32(), out var b) &&
                    b.TryGetComponent<PhysicalBehaviour>(out var p) && p.Selectable &&
                    !p.isDisintegrated && !b.GetComponentInChildren<Undraggable>())
                    dragGroup.Add(b);
            }
        }
        void MoveGroup(Rigidbody2D primary, Vector2 goal, float rotation)
        {
            if (groupGesture != activeGesture || !dragGroup.Contains(primary))
                return;
            var q = Quaternion.Euler(0, 0, rotation);
            foreach (var b in dragGroup)
            {
                if (!b || b == primary)
                    continue;
                if (b.TryGetComponent<PhysicalBehaviour>(out var bp) && !bp.PauseDragOverride)
                    continue;
                var parent = b.transform.parent;
                if (parent && dragGroup.Contains(parent.GetComponentInParent<Rigidbody2D>()))
                    continue;
                Vector2 nextPos = goal + (Vector2)(q * (b.position - primary.position));
                float nextAngle = b.rotation + rotation;
                b.position = nextPos;
                b.rotation = nextAngle;
                // Paused physics does not advance interpolation. Update the host renderer as well.
                b.transform.SetPositionAndRotation(new Vector3(nextPos.x, nextPos.y, b.transform.position.z),
                                                  Quaternion.Euler(0, 0, nextAngle));
            }
        }
        bool mirroringClear;
        int clearedFrame = -1;
        static bool ClearEverything() => ClearCommand(ActionId.All);
        static bool ClearLiving() => ClearCommand(ActionId.Living);
        static bool ClearDebris() => ClearCommand(ActionId.Debris);
        static bool ClearCommand(ActionId kind)
        {
            if (!Online || Main.mirroringClear)
                return true;
            if (IsReplica)
            {
                Main.RequestEdit(kind);
                return false;
            }
            Main.Send(Cleared, w => w.Write((byte)kind));
            Main.BeforeClear(kind);
            return true;
        }
        void BeforeClear(ActionId kind)
        {
            // Unity delays Destroy until end of frame. Do not send a snapshot of objects queued for removal.
            clearedFrame = Time.frameCount;
            if (kind != ActionId.All)
                return;
            intent = startId = held = -1;
            contextWire = 0;
            resizingBodies.Clear();
            continuousTargets.Clear();
            SelectionController.Main.ClearSelection();
            SelectionController.Main.SetHovering(null);
            ClearEffects();
            if (Guest)
            {
                clearingAll = true;
                ClearTimeline();
                savedMap = null;
            }
        }
        static T Button<T>()
            where T : Component => Resources.FindObjectsOfTypeAll<T>().FirstOrDefault(c => c && c.gameObject.scene.isLoaded);
        void RunClear(ActionId kind)
        {
            if (Guest)
                BeforeClear(kind);
            mirroringClear = Guest;
            try
            {
                if (kind == ActionId.All)
                    Button<ClearButtonBehaviour>()?.ClearEverything();
                else if (kind == ActionId.Debris)
                    Button<ClearDebrisBehaviour>()?.Clear();
                else if (kind == ActionId.Living)
                    Button<ClearLivingBehaviour>()?.Clear();
            }
            finally
            {
                mirroringClear = false;
            }
        }
        void RequestContextOption(string identity)
        {
            if (string.IsNullOrEmpty(identity) || identity.Length > 128)
                return;
            var targets = new List<int>();
            foreach (var p in SelectionController.Main.SelectedObjects)
            {
                if (!Identify(p, out int key, out int part))
                    continue;
                targets.Add(key);
                targets.Add(part);
            }
            if (targets.Count == 0 || targets.Count > 4096)
                return;
            int pose = identity == "clearOverride"    ? -1
                       : identity == "startProtect"   ? 1
                       : identity == "startStumbling" ? 3
                       : identity == "startWalking"   ? 6
                       : identity == "startSit"       ? 7
                       : identity == "startPetrified" ? 8
                                                      : -2;
            if (pose != -2)
                foreach (var p in SelectionController.Main.SelectedObjects)
                    if (p && p.TryGetComponent<LimbBehaviour>(out var limb) && limb.Person)
                        limb.Person.OverridePoseIndex = pose;
            Send(Edit, w =>
                       {
                           w.Write((byte)ActionId.ContextOption);
                           Point(w, Vector2.zero);
                           w.Write(identity);
                           w.Write(targets.Count / 2);
                           foreach (int i in targets)
                               w.Write(i);
                       });
        }
        void RequestEdit(ActionId kind, Vector2 point = default,
                         IEnumerable<PhysicalBehaviour> explicitTargets = null, bool flip = false)
        {
            var targets = new List<int>();
            if (kind >= ActionId.Freeze && kind != ActionId.PasteCopy)
            {
                var source = explicitTargets ?? SelectionController.Main.SelectedObjects;
                foreach (var p in source)
                {
                    if (!Identify(p, out int key, out int part))
                        continue;
                    targets.Add(key);
                    targets.Add(part);
                }
                if (targets.Count == 0 || targets.Count > 4096)
                    return;
            }
            Send(Edit, w =>
                       {
                           w.Write((byte)kind);
                           Point(w, point);
                           if (kind == ActionId.PasteCopy)
                               w.Write(flip);
                           w.Write(targets.Count / 2);
                           foreach (int i in targets)
                               w.Write(i);
                       });
        }
        static void Remember(IEnumerable<GameObject> roots)
        {
            var list = roots.Where(r => r).ToArray();
            if (list.Length > 0)
                UndoControllerBehaviour.RegisterAction(new PasteLoadAction(list, "Guest build"));
        }
        void ApplyEdit(BinaryReader r)
        {
            var kind = (ActionId)r.ReadByte();
            var point = Point(r);
            bool flip = kind == ActionId.PasteCopy && r.BaseStream.Position < r.BaseStream.Length &&
                        r.ReadBoolean();
            string option = kind == ActionId.ContextOption ? r.ReadString() : null;
            if (option != null && option.Length > 128)
                throw new IOException();
            int count = r.ReadInt32();
            if (count < 0 || count > 2048 || kind > ActionId.Amalgamate)
                throw new IOException();
            var group = new List<PhysicalBehaviour>();
            for (int i = 0; i < count; i++)
            {
                int id = r.ReadInt32(), index = r.ReadInt32();
                if (Body(id, index, out var body) && body.TryGetComponent<PhysicalBehaviour>(out var p) &&
                    p.Selectable && !group.Contains(p))
                    group.Add(p);
            }
            if (kind <= ActionId.Living)
            {
                RunClear(kind);
                return;
            }
            if (kind == ActionId.Pause)
            {
                Global.main.TogglePaused();
                return;
            }
            if (kind == ActionId.Slow)
            {
                Global.main.ToggleSlowmotion();
                return;
            }
            if (kind == ActionId.Undo)
            {
                UndoControllerBehaviour.Undo();
                return;
            }
            if (kind == ActionId.PasteCopy)
            {
                if (copied != null && copied.Length + items.Count <= 256)
                    Remember(ObjectStateConverter.Convert(copied, point, flip));
                else
                    Tell("Copy a selection in this session first or check the object limit");
                return;
            }
            if (kind == ActionId.Copy)
                copied = null;
            if (group.Count == 0)
                return;
            if (kind == ActionId.Copy)
            {
                copied = ObjectStateConverter.Convert(group.Select(p => p.gameObject).ToArray(), point);
                return;
            }
            // Reuse native selection operations without mutating the host's selection or opening its menu.
            var selection = SelectionController.Main;
            var field = AccessTools.Field(typeof(SelectionController), "rawSelection");
            var raw = (List<PhysicalBehaviour>)field.GetValue(selection);
            var saved = raw.ToArray();
            try
            {
                raw.Clear();
                raw.AddRange(group);
                if (kind == ActionId.Flip)
                {
                    selection.FlipSelection();
                    return;
                }
                if (kind == ActionId.Delete)
                {
                    selection.UserDeleteSelection();
                    return;
                }
                if (kind == ActionId.Amalgamate)
                {
#pragma warning disable 612
                    PhysicalObjectGrouper.Group(group);
#pragma warning restore 612
                    return;
                }
                if (kind == ActionId.ContextOption)
                {
                    if (string.IsNullOrEmpty(option) || option == "inspectLimb")
                        return;
                    var seen = new HashSet<UnityEngine.Events.UnityAction>();
                    var actions = new List<UnityEngine.Events.UnityAction>();
                    foreach (var p in group)
                    {
                        var opts = p.ContextMenuOptions;
                        if (!opts || opts.Buttons == null)
                            continue;
                        foreach (var b in opts.Buttons)
                        {
                            if (b.Identity != option || b.Actions == null)
                                continue;
                            try
                            {
                                if (b.Condition != null && !b.Condition())
                                    continue;
                            }
                            catch (Exception e)
                            {
                                Logger.LogWarning(e);
                                continue;
                            }
                            foreach (var act in b.Actions)
                                if (act != null && seen.Add(act))
                                    actions.Add(act);
                        }
                    }
                    foreach (var act in actions)
                    {
                        try
                        {
                            act();
                        }
                        catch (Exception e)
                        {
                            Logger.LogWarning(e);
                        }
                    }
                    return;
                }
                bool frozen = group.Any(p => p.GetComponent<FreezeBehaviour>());
                bool weightless = group.All(p => p.IsWeightless), burning = group.All(p => p.OnFire),
                     noclip = group.All(p => p.gameObject.layer == 10);
                foreach (var p in group)
                {
                    switch (kind)
                    {
                    case ActionId.Freeze:
                        var f = p.GetComponent<FreezeBehaviour>();
                        if (!frozen)
                        {
                            if (p.PlaySliderSound && p.slidingAudioSource)
                                p.slidingAudioSource.Stop();
                            p.gameObject.AddComponent<FreezeBehaviour>();
                        }
                        else if (f)
                            Destroy(f);
                        p.BroadcastMessage(frozen ? "OnUserUnfreeze" : "OnUserFreeze",
                                           SendMessageOptions.DontRequireReceiver);
                        break;
                    case ActionId.Use:
                        p.ForceSendUse();
                        break;
                    case ActionId.Ignite:
                        if (p.FinalFlammability <= float.Epsilon)
                            break;
                        if (burning)
                            p.Extinguish();
                        else
                            p.Ignite(true, p.transform.position);
                        p.BurnIntensity = burning ? 0 : 1;
                        break;
                    case ActionId.Weightless:
                        if (weightless)
                            p.MakeWeightful();
                        else
                            p.MakeWeightless();
                        break;
                    case ActionId.Collision:
                        int layer = noclip ? 9 : 10;
                        Utils.SetLayer(p.gameObject, layer, true);
                        var serial = p.GetComponent<LayerSerialisationBehaviour>();
                        if (!serial)
                            serial = p.gameObject.AddComponent<LayerSerialisationBehaviour>();
                        serial.Layer = layer;
                        break;
                    }
                }
            }
            finally
            {
                raw.Clear();
                raw.AddRange(saved.Where(p => p));
                selection.RefreshOutlines();
            }
        }
    }
}

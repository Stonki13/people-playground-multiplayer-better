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
        const byte Edit = 21, Cleared = 22, Drive = 39, DialogSync = 46;
        enum DialogValueKind : byte
        {
            Text = 0,
            Float = 1,
            Int = 2,
            KeyCode = 3,
            Color = 4
        }
        sealed class PendingDialogCapture
        {
            public string identity;
            public readonly List<int> targets = new List<int>();
            public bool openedDialog;
        }
        sealed class HostDialogInjection
        {
            public bool suppressOnly;
            public DialogValueKind kind;
            public string textVal = "";
            public KeyCode keyVal = KeyCode.None;
            public Color colorVal = Color.white;
            public UnityEngine.Events.UnityAction[] deferredTextActions;
            public UnityEngine.Events.UnityAction[] deferredKeyActions;
            public ColorpickerDialogBehaviour colorTarget;
            public UnityEngine.Events.UnityEvent<Color> savedOnApply;
            public UnityEngine.Events.UnityEvent savedOnCancel;
            public UnityEngine.Events.UnityEvent<Color> tempOnApply;
            public bool applied;
        }
        static readonly HashSet<string> DialogButtonIds = new HashSet<string>(StringComparer.Ordinal)
        {
            "couplerStickDistance", "setLoudness", "setBulbColour", "setCounterWrap",
            "setDetectorRange", "changeDisplayText", "setEditableTint", "setColour",
            "setGateMaxPower", "setGateThreshold",
            "heatingElementThingWhateverWhoCaresAtThisPoint", "setHoverThrusterRange",
            "changeKeyTrigger", "changeKeyTriggerDescription", "setLagboxDelay",
            "setLaserColour", "setLiquidGateThreshold", "setMetronomeFrequency",
            "servoSetDelta", "servoSetSpeed", "setAngle", "setTemperature",
            "pointerSetSpeed", "rotorSetSpeed", "setPhase", "setSpeed",
            "setTimedGateDuration", "changeRadioChannel", "winchSetLower", "winchSetUpper"
        };
        static PendingDialogCapture activeGuestDialog;
        static PendingDialogCapture activeGuestColorDialog;
        static HostDialogInjection activeHostDialog;
        static GameObject hostDialogStubGo;
        static DialogBox hostDialogStub;
        static readonly FieldInfo dialogTextMeshField = AccessTools.Field(typeof(DialogBox), "TextMesh");
        static readonly FieldInfo dialogInputFieldField = AccessTools.Field(typeof(DialogBox), "InputField");
        static readonly Type tmpTextType = AccessTools.TypeByName("TMPro.TextMeshProUGUI");
        static readonly Type tmpInputFieldType = AccessTools.TypeByName("TMPro.TMP_InputField");
        static readonly PropertyInfo tmpInputTextProp =
            tmpInputFieldType != null ? AccessTools.Property(tmpInputFieldType, "text") : null;
        static readonly PropertyInfo tmpInputContentTypeProp =
            tmpInputFieldType != null ? AccessTools.Property(tmpInputFieldType, "contentType") : null;
        static readonly PropertyInfo tmpInputTextCompProp =
            tmpInputFieldType != null ? AccessTools.Property(tmpInputFieldType, "textComponent") : null;
        static readonly PropertyInfo tmpInputPlaceholderProp =
            tmpInputFieldType != null ? AccessTools.Property(tmpInputFieldType, "placeholder") : null;
        static void SetDialogInputText(DialogBox dialog, string text)
        {
            if (!dialog || dialogInputFieldField == null || tmpInputTextProp == null)
                return;
            var input = dialogInputFieldField.GetValue(dialog);
            if (input != null)
                tmpInputTextProp.SetValue(input, text ?? "", null);
        }
        static string GetDialogInputText(DialogBox dialog)
        {
            if (!dialog)
                return "";
            if (dialogInputFieldField != null && tmpInputTextProp != null)
            {
                var input = dialogInputFieldField.GetValue(dialog);
                if (input != null)
                    return tmpInputTextProp.GetValue(input, null) as string ?? "";
            }
            return dialog.EnteredText ?? "";
        }
        static int GetDialogInputContentType(DialogBox dialog)
        {
            if (!dialog || dialogInputFieldField == null || tmpInputContentTypeProp == null)
                return 0;
            var input = dialogInputFieldField.GetValue(dialog);
            if (input == null)
                return 0;
            var val = tmpInputContentTypeProp.GetValue(input, null);
            return val != null ? Convert.ToInt32(val) : 0;
        }
        static readonly string[] driveActions = {
            "driveLeft", "driveRight", "driveShoot",
            "driveExtra1", "driveExtra2", "driveExtra3", "driveExtra4"
        };
        readonly HashSet<DrivableBehaviour> guestDriving = new HashSet<DrivableBehaviour>();
        readonly Dictionary<DrivableBehaviour, byte> pendingDriveDown =
            new Dictionary<DrivableBehaviour, byte>();
        readonly Dictionary<DrivableBehaviour, byte> pendingDriveUp =
            new Dictionary<DrivableBehaviour, byte>();
        byte guestSentDriveHeld;
        bool suppressDriveSync;
        static bool inGuestDriveTick;
        static DrivableBehaviour activeGuestDrivable;
        static PeerState activeGuestDrivePeer;
        struct DriveScope
        {
            public bool active, mouse;
            public bool prevIn;
            public DrivableBehaviour prevDriv;
            public PeerState prevPeer;
            public Vector3 prevMouse;
        }
        static readonly FieldInfo carDrivableField = AccessTools.Field(typeof(CarBehaviour), "Drivable"),
                                  vehicleDrivableField =
                                      AccessTools.Field(typeof(VehicleBehaviour), "Drivable"),
                                  ebikeDrivableField = AccessTools.Field(typeof(EBikeBehaviour), "Drivable"),
                                  hovercarDrivableField =
                                      AccessTools.Field(typeof(HovercarBehaviour), "Drivable"),
                                  tankDrivableField =
                                      AccessTools.Field(typeof(TankBarrelBehaviour), "Drivable"),
                                  ceilingDrivableField =
                                      AccessTools.Field(typeof(CeilingTurretBehaviour), "Drivable"),
                                  gatlingDrivableField =
                                      AccessTools.Field(typeof(GatlingTurretBehaviour), "Drivable"),
                                  laserDrivableField =
                                      AccessTools.Field(typeof(LaserTurretBehaviour), "Drivable"),
                                  sentryDrivableField =
                                      AccessTools.Field(typeof(SentryTurretBehaviour), "Drivable"),
                                  sentryGunBehaviourField =
                                      AccessTools.Field(typeof(SentryTurretGunBehaviour), "sentryBehaviour"),
                                  pointerDrivableField =
                                      AccessTools.Field(typeof(PointerBehaviour), "Drivable");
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
            patch.Patch(AccessTools.Method(typeof(ThermalVisionBehaviour), "Update"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeforeThermalVisionUpdate)));
            patch.Patch(AccessTools.Method(typeof(ThermalVisionTempDisplayBehaviour), "Update"),
                        postfix: new HarmonyMethod(typeof(Session), nameof(AfterThermalTempDisplayUpdate)));
            PatchDialogs(patch);
            PatchDriving(patch);
        }
        static readonly FieldInfo thermalTexField = AccessTools.Field(typeof(ThermalVisionBehaviour), "tex"),
                                  thermalTField = AccessTools.Field(typeof(ThermalVisionBehaviour), "t"),
                                  thermalDataField = AccessTools.Field(typeof(ThermalVisionBehaviour), "data");
        static readonly MethodInfo
            thermalSetupMethod = AccessTools.Method(typeof(ThermalVisionBehaviour), "SetupTexture"),
            thermalCelsiusMethod = AccessTools.Method(typeof(ThermalVisionBehaviour), "CelsiusToData"),
            thermalSetHeatMethod = AccessTools.Method(typeof(ThermalVisionBehaviour), "SetHeatAt"),
            thermalSetAlphaMethod = AccessTools.Method(typeof(ThermalVisionBehaviour), "SetAlphaAt"),
            thermalGetAlphaMethod = AccessTools.Method(typeof(ThermalVisionBehaviour), "GetAlphaFor"),
            thermalSetTextMethod = AccessTools.Method(typeof(ThermalVisionTempDisplayBehaviour), "SetText");
        static bool BeforeThermalVisionUpdate(ThermalVisionBehaviour __instance)
        {
            if (!IsReplica || !__instance)
                return true;
            if (!DialogBox.IsAnyDialogboxOpen && !Global.ActiveUiBlock &&
                InputSystem.Up("toggleThermalVision"))
                __instance.ToggleThermalVision();
            if (!__instance.ThermalVisionEnabled)
                return false;
            var tex = thermalTexField?.GetValue(__instance) as Texture2D;
            if (!tex && thermalSetupMethod != null)
            {
                thermalSetupMethod.Invoke(__instance, null);
                tex = thermalTexField?.GetValue(__instance) as Texture2D;
            }
            float acc = thermalTField != null ? (float)thermalTField.GetValue(__instance) : 0f;
            acc += Time.unscaledDeltaTime;
            int rate = Mathf.Max(1, UserPreferenceManager.Current.ThermalVisionUpdateRate);
            if (acc <= 1f / rate)
            {
                thermalTField?.SetValue(__instance, acc);
                return false;
            }
            var data = thermalDataField?.GetValue(__instance) as byte[];
            if (tex && data != null && thermalCelsiusMethod != null && thermalSetHeatMethod != null &&
                thermalSetAlphaMethod != null && thermalGetAlphaMethod != null)
            {
                var tr = __instance.transform;
                var map = Global.main.PhysicalObjectsInWorldByTransform;
                bool useGrid = UserPreferenceManager.Current.AmbientTemperatureTransfer &&
                               AmbientTemperatureGridBehaviour.Instance;
                float ambient = PhysicalBehaviour.AmbientTemperature;
                var mask = (int)__instance.ToRead;
                int idx = 0;
                for (int y = 0; y < 64; y++)
                {
                    float vy = y / 63f - 0.5f;
                    for (int x = 0; x < 64; x++, idx++)
                    {
                        Vector2 wp = tr.TransformPoint(x / 63f - 0.5f, vy, 0f);
                        if (LavaBehaviour.TryGetLavaAtPoint(wp, out var lava) && lava)
                        {
                            byte heat = (byte)thermalCelsiusMethod.Invoke(__instance, new object[] { lava.LavaTemperature });
                            thermalSetHeatMethod.Invoke(__instance, new object[] { idx, heat });
                            thermalSetAlphaMethod.Invoke(__instance, new object[] { idx, (byte)255 });
                            continue;
                        }
                        PhysicalBehaviour phys = null;
                        var hit = Physics2D.OverlapPoint(wp, mask);
                        if (hit && hit.transform)
                            map.TryGetValue(hit.transform, out phys);
                        if (!phys)
                            phys = Main.Pick(wp);
                        if (phys)
                        {
                            float temp = phys.SimulateTemperature ? phys.Temperature : ambient;
                            byte heat = (byte)thermalCelsiusMethod.Invoke(__instance, new object[] { temp });
                            byte alpha = (byte)thermalGetAlphaMethod.Invoke(null, new object[] { temp, 1f });
                            thermalSetHeatMethod.Invoke(__instance, new object[] { idx, heat });
                            thermalSetAlphaMethod.Invoke(__instance, new object[] { idx, alpha });
                        }
                        else if (useGrid)
                        {
                            float gt = AmbientTemperatureGridBehaviour.Instance.GetTemperatureAtPoint(wp);
                            byte heat = (byte)thermalCelsiusMethod.Invoke(__instance, new object[] { gt });
                            byte alpha = (byte)thermalGetAlphaMethod.Invoke(null, new object[] { gt, 0.5f });
                            thermalSetHeatMethod.Invoke(__instance, new object[] { idx, heat });
                            thermalSetAlphaMethod.Invoke(__instance, new object[] { idx, alpha });
                        }
                        else
                        {
                            byte heat = (byte)thermalCelsiusMethod.Invoke(__instance, new object[] { ambient });
                            thermalSetHeatMethod.Invoke(__instance, new object[] { idx, heat });
                            thermalSetAlphaMethod.Invoke(__instance, new object[] { idx, (byte)0 });
                        }
                    }
                }
                tex.SetPixelData(data, 0, 0);
                tex.Apply(false);
            }
            thermalTField?.SetValue(__instance, 0f);
            return false;
        }
        static void AfterThermalTempDisplayUpdate(ThermalVisionTempDisplayBehaviour __instance)
        {
            if (!IsReplica || !__instance || !ThermalVisionBehaviour.Instance ||
                !ThermalVisionBehaviour.Instance.ThermalVisionEnabled || thermalSetTextMethod == null)
                return;
            Vector2 mouse = Global.main.MousePosition;
            if (Physics2D.OverlapPoint(mouse, __instance.ToRead))
                return;
            var phys = Main.Pick(mouse);
            if (phys)
            {
                float temp = phys.SimulateTemperature ? phys.Temperature : PhysicalBehaviour.AmbientTemperature;
                thermalSetTextMethod.Invoke(__instance, new object[] { temp });
            }
        }
        static void PatchDriving(Harmony patch)
        {
            var driveSync = new HarmonyMethod(typeof(Session), nameof(OnGuestDriveChanged));
            patch.Patch(AccessTools.Method(typeof(DrivableManager), "StartDriving"), postfix: driveSync);
            patch.Patch(AccessTools.Method(typeof(DrivableManager), "StopDriving"), postfix: driveSync);
            patch.Patch(AccessTools.Method(typeof(DrivableManager), "StopDrivingAll"), postfix: driveSync);
            patch.Patch(AccessTools.PropertyGetter(typeof(DrivableBehaviour), "IsBeingDriven"),
                        postfix: new HarmonyMethod(typeof(Session), nameof(GuestIsDriving)));
            patch.Patch(AccessTools.PropertyGetter(typeof(DrivableBehaviour), "ShouldRespondToInput"),
                        postfix: new HarmonyMethod(typeof(Session), nameof(GuestShouldRespond)));
            patch.Patch(AccessTools.PropertyGetter(typeof(DrivableInput), "IsHeld"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(GuestDriveIsHeld)));
            patch.Patch(AccessTools.PropertyGetter(typeof(DrivableInput), "IsPressed"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(GuestDriveIsPressed)));
            patch.Patch(AccessTools.PropertyGetter(typeof(DrivableInput), "IsReleased"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(GuestDriveIsReleased)));
            var enterDrive = new HarmonyMethod(typeof(Session), nameof(EnterDriveScope));
            var exitDrive = new HarmonyMethod(typeof(Session), nameof(ExitDriveScope));
            var enterAimDrive = new HarmonyMethod(typeof(Session), nameof(EnterAimDriveScope));
            void HookDrive(Type t, string method, bool aim = false)
            {
                var m = AccessTools.Method(t, method);
                if (m != null)
                    patch.Patch(m, prefix: aim ? enterAimDrive : enterDrive, finalizer: exitDrive);
            }
            HookDrive(typeof(CarBehaviour), "Update");
            HookDrive(typeof(CarBehaviour), "FixedUpdate");
            HookDrive(typeof(VehicleBehaviour), "Update");
            HookDrive(typeof(VehicleBehaviour), "FixedUpdate");
            HookDrive(typeof(EBikeBehaviour), "FixedUpdate");
            HookDrive(typeof(HovercarBehaviour), "RespondToDriver");
            HookDrive(typeof(TankBarrelBehaviour), "Update", true);
            HookDrive(typeof(TankBarrelBehaviour), "FixedUpdate", true);
            HookDrive(typeof(CeilingTurretBehaviour), "Update", true);
            HookDrive(typeof(GatlingTurretBehaviour), "Update", true);
            HookDrive(typeof(LaserTurretBehaviour), "Update", true);
            HookDrive(typeof(LaserTurretBehaviour), "FixedUpdate", true);
            HookDrive(typeof(SentryTurretBehaviour), "FixedUpdate", true);
            HookDrive(typeof(SentryTurretGunBehaviour), "Update", true);
            HookDrive(typeof(SentryTurretGunBehaviour), "FixedUpdate", true);
            HookDrive(typeof(PointerBehaviour), "FixedUpdate", true);
        }
        static DrivableBehaviour ExtractDrivable(object instance)
        {
            if (instance is CarBehaviour)
                return (DrivableBehaviour)carDrivableField.GetValue(instance);
            if (instance is VehicleBehaviour)
                return (DrivableBehaviour)vehicleDrivableField.GetValue(instance);
            if (instance is EBikeBehaviour)
                return (DrivableBehaviour)ebikeDrivableField.GetValue(instance);
            if (instance is HovercarBehaviour)
                return (DrivableBehaviour)hovercarDrivableField.GetValue(instance);
            if (instance is TankBarrelBehaviour)
                return (DrivableBehaviour)tankDrivableField.GetValue(instance);
            if (instance is CeilingTurretBehaviour)
                return (DrivableBehaviour)ceilingDrivableField.GetValue(instance);
            if (instance is GatlingTurretBehaviour)
                return (DrivableBehaviour)gatlingDrivableField.GetValue(instance);
            if (instance is LaserTurretBehaviour)
                return (DrivableBehaviour)laserDrivableField.GetValue(instance);
            if (instance is SentryTurretBehaviour)
                return (DrivableBehaviour)sentryDrivableField.GetValue(instance);
            if (instance is SentryTurretGunBehaviour)
            {
                var sentry = (SentryTurretBehaviour)sentryGunBehaviourField.GetValue(instance);
                return sentry ? (DrivableBehaviour)sentryDrivableField.GetValue(sentry) : null;
            }
            if (instance is PointerBehaviour)
                return (DrivableBehaviour)pointerDrivableField.GetValue(instance);
            return null;
        }
        bool HostIsDriving(DrivableBehaviour d) =>
            d && Global.main && Global.main.DrivableManager != null &&
            Global.main.DrivableManager.IsDriving(d);
        PeerState PeerForDrivable(DrivableBehaviour d)
        {
            if (!d)
                return null;
            foreach (var p in peers.Values)
                if (p.driving.Contains(d))
                    return p;
            return null;
        }
        bool AnyGuestDriving(DrivableBehaviour d) => PeerForDrivable(d) != null;
        bool AnyGuestDrivingAny()
        {
            foreach (var p in peers.Values)
                if (p.driving.Count > 0)
                    return true;
            return false;
        }
        static int DriveBit(string actionKey) => Array.IndexOf(driveActions, actionKey);
        static void GuestIsDriving(DrivableBehaviour __instance, ref bool __result)
        {
            if (!__result && Online && Main.Host && Main.AnyGuestDriving(__instance))
                __result = true;
        }
        static void GuestShouldRespond(DrivableBehaviour __instance, ref bool __result)
        {
            if (!__result && Online && Main.Host && Main.AnyGuestDriving(__instance) &&
                !Main.HostIsDriving(__instance))
                __result = true;
        }
        static bool GuestDriveIsHeld(ref DrivableInput __instance, ref bool __result)
        {
            if (!inGuestDriveTick)
                return true;
            int bit = DriveBit(__instance.ActionKey);
            __result = bit >= 0 && activeGuestDrivePeer != null &&
                       (activeGuestDrivePeer.driveHeld & (1 << bit)) != 0;
            return false;
        }
        static bool GuestDriveIsPressed(ref DrivableInput __instance, ref bool __result)
        {
            if (!inGuestDriveTick)
                return true;
            int bit = DriveBit(__instance.ActionKey);
            if (bit < 0 || !activeGuestDrivable || activeGuestDrivePeer == null ||
                !activeGuestDrivePeer.pendingDriveDown.TryGetValue(activeGuestDrivable, out byte mask))
            {
                __result = false;
                return false;
            }
            byte flag = (byte)(1 << bit);
            if ((mask & flag) == 0)
            {
                __result = false;
                return false;
            }
            activeGuestDrivePeer.pendingDriveDown[activeGuestDrivable] = (byte)(mask & ~flag);
            __result = true;
            return false;
        }
        static bool GuestDriveIsReleased(ref DrivableInput __instance, ref bool __result)
        {
            if (!inGuestDriveTick)
                return true;
            int bit = DriveBit(__instance.ActionKey);
            if (bit < 0 || !activeGuestDrivable || activeGuestDrivePeer == null ||
                !activeGuestDrivePeer.pendingDriveUp.TryGetValue(activeGuestDrivable, out byte mask))
            {
                __result = false;
                return false;
            }
            byte flag = (byte)(1 << bit);
            if ((mask & flag) == 0)
            {
                __result = false;
                return false;
            }
            activeGuestDrivePeer.pendingDriveUp[activeGuestDrivable] = (byte)(mask & ~flag);
            __result = true;
            return false;
        }
        static void EnterDriveScope(object __instance, out DriveScope __state) =>
            EnterDriveScopeInternal(__instance, false, out __state);
        static void EnterAimDriveScope(object __instance, out DriveScope __state) =>
            EnterDriveScopeInternal(__instance, true, out __state);
        static void EnterDriveScopeInternal(object __instance, bool aim, out DriveScope state)
        {
            state = default;
            if (!Online || !Main.Host || !Main.AnyGuestDrivingAny())
                return;
            var d = ExtractDrivable(__instance);
            if (!d || Main.HostIsDriving(d))
                return;
            var driver = Main.PeerForDrivable(d);
            if (driver == null)
                return;
            state.active = true;
            state.prevIn = inGuestDriveTick;
            state.prevDriv = activeGuestDrivable;
            state.prevPeer = activeGuestDrivePeer;
            inGuestDriveTick = true;
            activeGuestDrivable = d;
            activeGuestDrivePeer = driver;
            if (aim && Global.main && Main.hasRemote)
            {
                state.mouse = true;
                state.prevMouse = Global.main.MousePosition;
                Vector2 aimPos = Main.GetPeerCursor(driver.id);
                Global.main.MousePosition = new Vector3(aimPos.x, aimPos.y, state.prevMouse.z);
            }
        }
        static Exception ExitDriveScope(DriveScope __state, Exception __exception)
        {
            if (__state.active)
            {
                if (__state.mouse && Global.main)
                    Global.main.MousePosition = __state.prevMouse;
                inGuestDriveTick = __state.prevIn;
                activeGuestDrivable = __state.prevDriv;
                activeGuestDrivePeer = __state.prevPeer;
            }
            return __exception;
        }
        static void OnGuestDriveChanged()
        {
            if (!IsReplica || Main.suppressDriveSync || Main.link == null || !Main.link.Ready)
                return;
            Main.SyncGuestDrivables();
        }
        void SyncGuestDrivables()
        {
            if (!Guest || !started || link == null || !link.Ready || !Global.main ||
                Global.main.DrivableManager == null)
                return;
            var list = new List<int>();
            foreach (var d in Global.main.DrivableManager.CurrentlyDriving)
            {
                if (!d)
                    continue;
                var p = d.GetComponent<PhysicalBehaviour>() ?? d.GetComponentInChildren<PhysicalBehaviour>();
                if (Identify(p, out int id, out int index))
                {
                    list.Add(id);
                    list.Add(index);
                }
                if (list.Count >= 256)
                    break;
            }
            if (list.Count == 0)
                guestSentDriveHeld = 0;
            Send(Drive, w =>
                        {
                            w.Write((byte)0);
                            w.Write((ushort)(list.Count / 2));
                            for (int i = 0; i < list.Count; i++)
                                w.Write(list[i]);
                        });
        }
        void TickGuestDrive()
        {
            if (!Guest || !Global.main || Global.main.DrivableManager == null ||
                Global.main.DrivableManager.DrivingCount == 0)
                return;
            byte heldMask = 0, downMask = 0;
            bool allow = Application.isFocused && !blocked && !Global.main.GetPausedMenu() &&
                         !Global.ActiveUiBlock && !DialogBox.IsAnyDialogboxOpen;
            if (allow)
            {
                for (int i = 0; i < driveActions.Length; i++)
                {
                    byte bit = (byte)(1 << i);
                    if (InputSystem.Held(driveActions[i]))
                        heldMask |= bit;
                    if (InputSystem.Down(driveActions[i]))
                        downMask |= bit;
                }
            }
            if (heldMask == guestSentDriveHeld && downMask == 0)
                return;
            byte upMask = (byte)(guestSentDriveHeld & ~heldMask);
            guestSentDriveHeld = heldMask;
            Send(Drive, w =>
                        {
                            w.Write((byte)1);
                            w.Write(heldMask);
                            w.Write(downMask);
                            w.Write(upMask);
                        });
        }
        void StopGuestDriveInput()
        {
            if (!Guest || guestSentDriveHeld == 0 || link == null || !link.Ready)
                return;
            byte upMask = guestSentDriveHeld;
            guestSentDriveHeld = 0;
            Send(Drive, w =>
                        {
                            w.Write((byte)1);
                            w.Write((byte)0);
                            w.Write((byte)0);
                            w.Write(upMask);
                        });
        }
        void ApplyDrive(BinaryReader r) => ApplyDrive(activePeerId, r);
        void ApplyDrive(int peerId, BinaryReader r)
        {
            var peer = GetPeer(peerId);
            byte sub = r.ReadByte();
            if (sub == 0)
            {
                int count = r.ReadUInt16();
                if (count > 128)
                    throw new IOException();
                if (count > 0 && !HasPerm(HostPerms.AllowVehicles))
                {
                    DenyGuest(peerId, "Vehicles");
                    ReleasePeerDrive(peerId);
                    return;
                }
                var nextSet = new HashSet<DrivableBehaviour>();
                int firstItem = -1, firstPart = -1;
                for (int i = 0; i < count; i++)
                {
                    int id = r.ReadInt32(), index = r.ReadInt32();
                    if (!Body(id, index, out var body))
                        continue;
                    var d = body.GetComponent<DrivableBehaviour>() ??
                            body.GetComponentInParent<DrivableBehaviour>();
                    if (d)
                    {
                        nextSet.Add(d);
                        if (firstItem < 0)
                        {
                            firstItem = id;
                            firstPart = index;
                        }
                    }
                }
                peer.drivingItemId = firstItem;
                peer.drivingPart = firstPart;
                List<DrivableBehaviour> removed = null;
                foreach (var d in peer.driving)
                    if (!d || !nextSet.Contains(d))
                        (removed ?? (removed = new List<DrivableBehaviour>())).Add(d);
                if (removed != null)
                {
                    for (int i = 0; i < removed.Count; i++)
                    {
                        var d = removed[i];
                        peer.driving.Remove(d);
                        peer.pendingDriveDown.Remove(d);
                        peer.pendingDriveUp.Remove(d);
                        if (d && !HostIsDriving(d) && !AnyGuestDriving(d))
                            d.OnDriveEnd?.Invoke();
                    }
                }
                foreach (var d in nextSet)
                {
                    bool alreadyDriven = HostIsDriving(d) || AnyGuestDriving(d);
                    if (!peer.driving.Add(d))
                        continue;
                    if (!alreadyDriven)
                        d.OnDriveStart?.Invoke();
                }
                if (peer.driving.Count == 0)
                {
                    peer.driveHeld = 0;
                    peer.pendingDriveDown.Clear();
                    peer.pendingDriveUp.Clear();
                    peer.drivingItemId = -1;
                    peer.drivingPart = -1;
                }
                return;
            }
            if (sub == 1)
            {
                if (!HasPerm(HostPerms.AllowVehicles))
                {
                    ReleasePeerDrive(peerId);
                    return;
                }
                byte heldMask = r.ReadByte();
                byte downMask = r.ReadByte();
                byte upMask = r.BaseStream.Position < r.BaseStream.Length ? r.ReadByte() : (byte)0;
                peer.driveHeld = heldMask;
                if (downMask != 0 || upMask != 0)
                {
                    foreach (var d in peer.driving)
                    {
                        if (!d)
                            continue;
                        if (downMask != 0)
                        {
                            peer.pendingDriveDown.TryGetValue(d, out byte curDown);
                            peer.pendingDriveDown[d] = (byte)(curDown | downMask);
                        }
                        if (upMask != 0)
                        {
                            peer.pendingDriveUp.TryGetValue(d, out byte curUp);
                            peer.pendingDriveUp[d] = (byte)(curUp | upMask);
                        }
                    }
                }
            }
        }
        void ReleasePeerDrive(int peerId)
        {
            if (!peers.TryGetValue(peerId, out var peer) || peer.driving.Count == 0)
            {
                if (peer != null)
                {
                    peer.driveHeld = 0;
                    peer.drivingItemId = -1;
                    peer.drivingPart = -1;
                    peer.pendingDriveDown.Clear();
                    peer.pendingDriveUp.Clear();
                }
                return;
            }
            var prev = peer.driving.ToArray();
            peer.driving.Clear();
            peer.driveHeld = 0;
            peer.drivingItemId = -1;
            peer.drivingPart = -1;
            peer.pendingDriveDown.Clear();
            peer.pendingDriveUp.Clear();
            for (int i = 0; i < prev.Length; i++)
            {
                var d = prev[i];
                if (d && !HostIsDriving(d) && !AnyGuestDriving(d))
                    d.OnDriveEnd?.Invoke();
            }
        }
        void ResetGuestDrive()
        {
            if (Guest && Global.main && Global.main.DrivableManager != null)
            {
                suppressDriveSync = true;
                try
                {
                    Global.main.DrivableManager.StopDrivingAll();
                }
                finally
                {
                    suppressDriveSync = false;
                }
            }
            guestSentDriveHeld = 0;
            inGuestDriveTick = false;
            activeGuestDrivable = null;
            activeGuestDrivePeer = null;
            pendingDriveDown.Clear();
            pendingDriveUp.Clear();
            guestDriving.Clear();
            foreach (var peer in peers.Values)
            {
                if (peer.driving.Count == 0)
                {
                    peer.driveHeld = 0;
                    peer.drivingItemId = -1;
                    peer.drivingPart = -1;
                    peer.pendingDriveDown.Clear();
                    peer.pendingDriveUp.Clear();
                    continue;
                }
                var prev = peer.driving.ToArray();
                peer.driving.Clear();
                peer.driveHeld = 0;
                peer.drivingItemId = -1;
                peer.drivingPart = -1;
                peer.pendingDriveDown.Clear();
                peer.pendingDriveUp.Clear();
                for (int i = 0; i < prev.Length; i++)
                {
                    var d = prev[i];
                    if (d && !HostIsDriving(d) && !AnyGuestDriving(d))
                        d.OnDriveEnd?.Invoke();
                }
            }
        }
        // Match ToolControllerBehaviour.HandleIndirectInteraction and DragTool.OnHold: send only
        // direct channel 0 (Green). Calling ForceSendUse blasts AllChannels {0, 1, 2}, which turns
        // CarBehaviour ON (0), reverses gear (1), and immediately turns it right back OFF (2).
        static void SendDirectUse(PhysicalBehaviour p)
        {
            if (!p || p.isDisintegrated)
                return;
            var prop = new ActivationPropagation(true, ActivationPropagation.Green, p.gameObject)
            {
                Target = p.gameObject
            };
            Utils.Activations.SendOnce(prop, p);
            p.gameObject.BroadcastMessage("Use", prop, SendMessageOptions.DontRequireReceiver);
        }
        static readonly FieldInfo toolIsSelectingField =
            AccessTools.Field(typeof(ToolControllerBehaviour), "isSelecting");
        static readonly FieldInfo toolIsHoldingField =
            AccessTools.Field(typeof(ToolControllerBehaviour), "isCurrentlyHolding");

        void CancelBoxSelection()
        {
            if (SelectionBoxBehaviour.Main)
                SelectionBoxBehaviour.Main.Hide();
            var tools = Global.main ? Global.main.ToolControllerBehaviour : null;
            if (tools)
            {
                toolIsSelectingField?.SetValue(tools, false);
                toolIsHoldingField?.SetValue(tools, false);
            }
        }

        static bool SpriteIntersectsRect(SpriteRenderer sr, Vector2 min, Vector2 max)
        {
            var worldBounds = sr.bounds;
            if (worldBounds.max.x < min.x || worldBounds.min.x > max.x ||
                worldBounds.max.y < min.y || worldBounds.min.y > max.y)
                return false;
            var localBounds = sr.drawMode == SpriteDrawMode.Simple
                                  ? sr.sprite.bounds
                                  : new Bounds(Vector3.zero, sr.size);
            float lxMin = localBounds.min.x, lxMax = localBounds.max.x;
            float lyMin = localBounds.min.y, lyMax = localBounds.max.y;
            if (sr.flipX)
            {
                float t = -lxMin;
                lxMin = -lxMax;
                lxMax = t;
            }
            if (sr.flipY)
            {
                float t = -lyMin;
                lyMin = -lyMax;
                lyMax = t;
            }
            Transform tr = sr.transform;
            Vector3 c0 = tr.TransformPoint(new Vector3(lxMin, lyMin, 0f));
            Vector3 c1 = tr.TransformPoint(new Vector3(lxMax, lyMin, 0f));
            Vector3 c2 = tr.TransformPoint(new Vector3(lxMax, lyMax, 0f));
            Vector3 c3 = tr.TransformPoint(new Vector3(lxMin, lyMax, 0f));
            Vector3 wc = tr.TransformPoint(new Vector3((lxMin + lxMax) * 0.5f, (lyMin + lyMax) * 0.5f, 0f));
            if (InRect(c0, min, max) || InRect(c1, min, max) ||
                InRect(c2, min, max) || InRect(c3, min, max) || InRect(wc, min, max))
                return true;
            Vector2 rc = (min + max) * 0.5f;
            return PointInLocal(tr, new Vector2(min.x, min.y), lxMin, lxMax, lyMin, lyMax) ||
                   PointInLocal(tr, new Vector2(max.x, min.y), lxMin, lxMax, lyMin, lyMax) ||
                   PointInLocal(tr, new Vector2(max.x, max.y), lxMin, lxMax, lyMin, lyMax) ||
                   PointInLocal(tr, new Vector2(min.x, max.y), lxMin, lxMax, lyMin, lyMax) ||
                   PointInLocal(tr, rc, lxMin, lxMax, lyMin, lyMax);
        }
        static bool InRect(Vector3 p, Vector2 min, Vector2 max) =>
            p.x >= min.x && p.x <= max.x && p.y >= min.y && p.y <= max.y;
        static bool PointInLocal(Transform tr, Vector2 worldPt, float lxMin, float lxMax,
                                 float lyMin, float lyMax)
        {
            Vector3 lp = tr.InverseTransformPoint(worldPt);
            return lp.x >= lxMin && lp.x <= lxMax && lp.y >= lyMin && lp.y <= lyMax;
        }

        static bool UseNativeSelection(ToolControllerBehaviour __instance) =>
            !IsReplica || (Main.mode < 0 && __instance.CurrentTool is DragTool);
        static bool AllowBox() =>
            !IsReplica || (Main.mode < 0 && Main.intent < 0 && !Main.blocked &&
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
            {
                if (!InputSystem.Held("fast") && !Main.Pick(Global.main.MousePosition))
                    SelectionController.Main.ClearSelection();
                return false;
            }
            Vector2 a = Global.main.camera.ScreenToWorldPoint(___selectionDragStart),
                    b = Global.main.MousePosition;
            Vector2 min = Vector2.Min(a, b), max = Vector2.Max(a, b);
            bool additive = InputSystem.Held("fast");
            var matches = Main.items.Values.SelectMany(x => x.parts)
                .Where(p => p && p.Selectable && !p.isDisintegrated &&
                            p.gameObject.activeInHierarchy &&
                            p.spriteRenderer && p.spriteRenderer.enabled && p.spriteRenderer.sprite &&
                            SpriteIntersectsRect(p.spriteRenderer, min, max))
                .ToArray();
            if (!additive)
                SelectionController.Main.ClearSelection();
            if (matches.Length > 0)
                SelectionController.Main.Select(matches, additive);
            return false;
        }
        bool Identify(PhysicalBehaviour p, out int id, out int index)
        {
            id = index = -1;
            if (!p)
                return false;
            if (!ids.TryGetValue(p.transform.root.gameObject, out id) &&
                !partToItemId.TryGetValue(p, out id))
                return false;
            return items.TryGetValue(id, out var item) && (index = Array.IndexOf(item.parts, p)) >= 0;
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
        int lastFlipFrame = -1;
        void RequestFlip()
        {
            if (!IsReplica || lastFlipFrame == Time.frameCount)
                return;
            IEnumerable<PhysicalBehaviour> targets = null;
            if (SelectionController.Main != null && SelectionController.Main.SelectedObjects.Count > 0)
            {
                targets = SelectionController.Main.SelectedObjects;
            }
            else if (intent >= 0 && Body(intent, intentPart, out var heldRb) && heldRb &&
                     heldRb.TryGetComponent<PhysicalBehaviour>(out var heldPhys))
            {
                targets = new[] { heldPhys };
            }
            else
            {
                var hov = Pick(Global.main.MousePosition);
                if (hov)
                    targets = new[] { hov };
            }
            if (targets == null)
                return;
            lastFlipFrame = Time.frameCount;
            if (intent >= 0)
                grabOffset.x = -grabOffset.x;
            RequestEdit(ActionId.Flip, default, targets);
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
            bool flipKey = InputSystem.Down("flip");
            bool emptyClearClick = mode < 0 && InputSystem.Down("drag") &&
                                   SelectionController.Main.SelectedObjects.Count > 0 &&
                                   !(Global.main.ToolControllerBehaviour.CurrentTool is DragTool);
            if (mode < 0 && !fire && !del && !repeat && !flipKey && !emptyClearClick)
                return;
            if (flipKey)
            {
                RequestFlip();
                if (!fire && !del && !repeat && mode < 0 && !emptyClearClick)
                    return;
            }
            Vector2 mouse = Global.main.MousePosition;
            var p = Pick(mouse);
            Identify(p, out int id, out int index);
            if (InputSystem.Down("drag") && id < 0 && !InputSystem.Held("fast") &&
                SelectionController.Main.SelectedObjects.Count > 0 &&
                (mode >= 0 || !(Global.main.ToolControllerBehaviour.CurrentTool is DragTool)))
            {
                SelectionController.Main.ClearSelection();
                if (emptyClearClick && !fire && !del && !repeat)
                    return;
            }
            if (mode >= 0)
            {
                WireInput(mouse, id, index);
                // Allow pressing/holding F (activateDirect) even while a wire/cable tool is selected.
                if (!fire && !repeat)
                    return;
                del = false;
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
        static bool FlipSelected()
        {
            if (!IsReplica)
                return true;
            Main.RequestFlip();
            return false;
        }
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
            {
                Main.contextWire = 0;
                var es = Global.main ? Global.main.eventSystem : UnityEngine.EventSystems.EventSystem.current;
                var cm = Global.main && Global.main.ToolControllerBehaviour
                             ? Global.main.ToolControllerBehaviour.contextMenu
                             : null;
                if (es && cm && es.currentSelectedGameObject &&
                    es.currentSelectedGameObject.transform.IsChildOf(cm.transform))
                    es.SetSelectedGameObject(null);
            }
        }
        static void PatchDialogs(Harmony patch)
        {
            var textEntry = AccessTools.Method(
                typeof(DialogBoxManager), "TextEntry",
                new[] { typeof(string), typeof(string), typeof(DialogButton[]) });
            if (textEntry != null)
                patch.Patch(textEntry,
                            prefix: new HarmonyMethod(typeof(Session), nameof(BeforeDialogTextEntry)),
                            postfix: new HarmonyMethod(typeof(Session), nameof(AfterDialogTextEntry)));
            var keyEntry = AccessTools.Method(
                typeof(DialogBoxManager), "KeyEntry",
                new[] { typeof(string), typeof(KeyCode), typeof(DialogButton[]) });
            if (keyEntry != null)
                patch.Patch(keyEntry,
                            prefix: new HarmonyMethod(typeof(Session), nameof(BeforeDialogKeyEntry)),
                            postfix: new HarmonyMethod(typeof(Session), nameof(AfterDialogKeyEntry)));
            var colorOpen = AccessTools.Method(typeof(ColorpickerDialogBehaviour), "Open",
                                               new[] { typeof(Color) });
            if (colorOpen != null)
                patch.Patch(colorOpen,
                            prefix: new HarmonyMethod(typeof(Session), nameof(BeforeColorpickerOpen)));
            var colorApply = AccessTools.Method(typeof(ColorpickerDialogBehaviour), "Apply");
            if (colorApply != null)
                patch.Patch(colorApply,
                            prefix: new HarmonyMethod(typeof(Session), nameof(BeforeColorpickerApply)));
            var colorCancel = AccessTools.Method(typeof(ColorpickerDialogBehaviour), "Cancel");
            if (colorCancel != null)
                patch.Patch(colorCancel,
                            postfix: new HarmonyMethod(typeof(Session), nameof(AfterColorpickerCancel)));
        }
        static DialogBox EnsureHostDialogStub(bool keyBox)
        {
            if (!hostDialogStubGo)
            {
                hostDialogStubGo = new GameObject("PlayLinkHostDialogStub");
                hostDialogStubGo.SetActive(false);
                DontDestroyOnLoad(hostDialogStubGo);
                hostDialogStub = hostDialogStubGo.AddComponent<DialogBox>();
                var titleGo = new GameObject("Title");
                titleGo.transform.SetParent(hostDialogStubGo.transform, false);
                if (tmpTextType != null && dialogTextMeshField != null)
                    dialogTextMeshField.SetValue(hostDialogStub, titleGo.AddComponent(tmpTextType));
                var inputGo = new GameObject("Input");
                inputGo.transform.SetParent(hostDialogStubGo.transform, false);
                if (tmpInputFieldType != null && dialogInputFieldField != null)
                {
                    var input = inputGo.AddComponent(tmpInputFieldType);
                    dialogInputFieldField.SetValue(hostDialogStub, input);
                    if (tmpTextType != null)
                    {
                        var textGo = new GameObject("Text");
                        textGo.transform.SetParent(inputGo.transform, false);
                        tmpInputTextCompProp?.SetValue(input, textGo.AddComponent(tmpTextType), null);
                        var phGo = new GameObject("Placeholder");
                        phGo.transform.SetParent(inputGo.transform, false);
                        tmpInputPlaceholderProp?.SetValue(input, phGo.AddComponent(tmpTextType), null);
                    }
                }
                var keyGo = new GameObject("Key");
                keyGo.transform.SetParent(hostDialogStubGo.transform, false);
                hostDialogStub.KeyField = keyGo.AddComponent<KeyTriggerEditor>();
            }
            hostDialogStub.ShowTextBox = !keyBox;
            hostDialogStub.ShowKeyBox = keyBox;
            return hostDialogStub;
        }
        static UnityEngine.Events.UnityAction[] FindApplyActions(DialogButton[] buttons)
        {
            if (buttons == null || buttons.Length == 0)
                return null;
            for (int i = 0; i < buttons.Length; i++)
            {
                string label = buttons[i].Label;
                if (string.Equals(label, "Apply", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(label, "OK", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(label, "Set", StringComparison.OrdinalIgnoreCase))
                    return buttons[i].Actions;
            }
            return buttons[0].Actions;
        }
        static bool BeforeDialogTextEntry(DialogButton[] __2, ref DialogBox __result)
        {
            if (activeHostDialog == null)
                return true;
            var stub = EnsureHostDialogStub(false);
            if (!activeHostDialog.suppressOnly)
            {
                SetDialogInputText(stub, activeHostDialog.textVal);
                activeHostDialog.deferredTextActions = FindApplyActions(__2);
            }
            __result = stub;
            return false;
        }
        static void AfterDialogTextEntry(DialogBox __result)
        {
            if (!IsReplica || activeGuestDialog == null || !__result || __result.Buttons == null)
                return;
            var cap = activeGuestDialog;
            cap.openedDialog = true;
            WrapGuestDialogApply(__result, cap, false);
        }
        static bool BeforeDialogKeyEntry(DialogButton[] __2, ref DialogBox __result)
        {
            if (activeHostDialog == null)
                return true;
            var stub = EnsureHostDialogStub(true);
            if (!activeHostDialog.suppressOnly)
            {
                stub.KeyField.SetKey = activeHostDialog.keyVal;
                activeHostDialog.deferredKeyActions = FindApplyActions(__2);
            }
            __result = stub;
            return false;
        }
        static void AfterDialogKeyEntry(DialogBox __result)
        {
            if (!IsReplica || activeGuestDialog == null || !__result || __result.Buttons == null)
                return;
            var cap = activeGuestDialog;
            cap.openedDialog = true;
            WrapGuestDialogApply(__result, cap, true);
        }
        static void WrapGuestDialogApply(DialogBox dialog, PendingDialogCapture cap, bool isKey)
        {
            int targetIdx = -1;
            for (int i = 0; i < dialog.Buttons.Length; i++)
            {
                string label = dialog.Buttons[i].Label;
                if (string.Equals(label, "Apply", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(label, "OK", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(label, "Set", StringComparison.OrdinalIgnoreCase))
                {
                    targetIdx = i;
                    break;
                }
            }
            if (targetIdx < 0)
                return;
            var btn = dialog.Buttons[targetIdx];
            var orig = btn.Actions ?? Array.Empty<UnityEngine.Events.UnityAction>();
            var wrapped = new UnityEngine.Events.UnityAction[orig.Length + 1];
            wrapped[0] = () =>
            {
                if (!IsReplica || !Main || !dialog)
                    return;
                if (isKey)
                {
                    Main.SendDialogSync(cap, DialogValueKind.KeyCode, "", 0f, 0, (int)dialog.InputKey,
                                        Color.white);
                    return;
                }
                string raw = GetDialogInputText(dialog);
                if (raw.Length > 256)
                    raw = raw.Substring(0, 256);
                int ct = GetDialogInputContentType(dialog);
                if (ct == 2) // TMP_InputField.ContentType.IntegerNumber
                {
                    if (int.TryParse(raw, System.Globalization.NumberStyles.Integer,
                                     System.Globalization.CultureInfo.CurrentCulture, out int iv) ||
                        int.TryParse(raw, System.Globalization.NumberStyles.Integer,
                                     System.Globalization.CultureInfo.InvariantCulture, out iv))
                        Main.SendDialogSync(cap, DialogValueKind.Int, "", 0f, iv, 0, Color.white);
                }
                else if (ct == 3) // TMP_InputField.ContentType.DecimalNumber
                {
                    if (float.TryParse(raw, System.Globalization.NumberStyles.Float,
                                       System.Globalization.CultureInfo.CurrentCulture, out float fv) ||
                        float.TryParse(raw, System.Globalization.NumberStyles.Float,
                                       System.Globalization.CultureInfo.InvariantCulture, out fv))
                        Main.SendDialogSync(cap, DialogValueKind.Float, "", fv, 0, 0, Color.white);
                }
                else
                {
                    Main.SendDialogSync(cap, DialogValueKind.Text, raw, 0f, 0, 0, Color.white);
                }
            };
            Array.Copy(orig, 0, wrapped, 1, orig.Length);
            btn.Actions = wrapped;
            dialog.Buttons[targetIdx] = btn;
        }
        static bool BeforeColorpickerOpen(ColorpickerDialogBehaviour __instance)
        {
            if (activeHostDialog != null)
            {
                if (!activeHostDialog.suppressOnly && __instance)
                {
                    activeHostDialog.colorTarget = __instance;
                    activeHostDialog.savedOnApply = __instance.OnApply;
                    activeHostDialog.savedOnCancel = __instance.OnCancel;
                    activeHostDialog.tempOnApply = new UnityEngine.Events.UnityEvent<Color>();
                    __instance.OnApply = activeHostDialog.tempOnApply;
                    __instance.OnCancel = new UnityEngine.Events.UnityEvent();
                }
                return false;
            }
            if (IsReplica && activeGuestDialog != null)
            {
                activeGuestDialog.openedDialog = true;
                activeGuestColorDialog = activeGuestDialog;
            }
            return true;
        }
        static void BeforeColorpickerApply(ColorpickerDialogBehaviour __instance)
        {
            if (!IsReplica || activeGuestColorDialog == null || !__instance)
                return;
            var cap = activeGuestColorDialog;
            activeGuestColorDialog = null;
            Main.SendDialogSync(cap, DialogValueKind.Color, "", 0f, 0, 0, __instance.RGB);
        }
        static void AfterColorpickerCancel()
        {
            if (IsReplica)
                activeGuestColorDialog = null;
        }
        void SendDialogSync(PendingDialogCapture cap, DialogValueKind kind, string textVal, float floatVal,
                            int intVal, int keyVal, Color colorVal)
        {
            if (!Guest || !started || link == null || !link.Ready || cap == null ||
                string.IsNullOrEmpty(cap.identity) || cap.targets.Count < 2)
                return;
            Send(DialogSync, w =>
            {
                w.Write(cap.targets[0]);
                w.Write(cap.targets[1]);
                w.Write(cap.identity);
                w.Write((byte)kind);
                switch (kind)
                {
                case DialogValueKind.Text:
                    w.Write(textVal ?? "");
                    break;
                case DialogValueKind.Float:
                    w.Write(Finite(floatVal, 1e12f));
                    break;
                case DialogValueKind.Int:
                    w.Write(intVal);
                    break;
                case DialogValueKind.KeyCode:
                    w.Write(keyVal);
                    break;
                case DialogValueKind.Color:
                    w.Write(Mathf.Clamp01(colorVal.r));
                    w.Write(Mathf.Clamp01(colorVal.g));
                    w.Write(Mathf.Clamp01(colorVal.b));
                    w.Write(Mathf.Clamp01(colorVal.a));
                    break;
                }
                int extraPairs = Math.Min(255, (cap.targets.Count - 2) / 2);
                w.Write(extraPairs);
                for (int i = 0; i < extraPairs; i++)
                {
                    w.Write(cap.targets[2 + i * 2]);
                    w.Write(cap.targets[3 + i * 2]);
                }
            });
        }
        static void RestoreHostColorpicker(HostDialogInjection inj)
        {
            if (inj != null && inj.colorTarget)
            {
                if (inj.savedOnApply != null)
                    inj.colorTarget.OnApply = inj.savedOnApply;
                if (inj.savedOnCancel != null)
                    inj.colorTarget.OnCancel = inj.savedOnCancel;
                inj.colorTarget = null;
                inj.savedOnApply = null;
                inj.savedOnCancel = null;
                inj.tempOnApply = null;
            }
        }
        void ApplyDialogSync(int peerId, BinaryReader r)
        {
            if (!Host)
                return;
            if (!HasPerm(HostPerms.AllowContextActions))
            {
                DenyGuest(peerId, "Context Menu");
                return;
            }
            int primaryItem = r.ReadInt32();
            int primaryPart = r.ReadInt32();
            string identity = r.ReadString();
            if (string.IsNullOrEmpty(identity) || identity.Length > 128)
                throw new IOException();
            var kind = (DialogValueKind)r.ReadByte();
            string textVal = "";
            float floatVal = 0f;
            int intVal = 0, keyVal = 0;
            Color colorVal = Color.white;
            switch (kind)
            {
            case DialogValueKind.Text:
                textVal = r.ReadString() ?? "";
                if (textVal.Length > 256)
                    textVal = textVal.Substring(0, 256);
                break;
            case DialogValueKind.Float:
                floatVal = Number(r, 1e12f);
                textVal = floatVal.ToString("R", System.Globalization.CultureInfo.CurrentCulture);
                break;
            case DialogValueKind.Int:
                intVal = r.ReadInt32();
                textVal = intVal.ToString(System.Globalization.CultureInfo.InvariantCulture);
                break;
            case DialogValueKind.KeyCode:
                keyVal = r.ReadInt32();
                if (!Enum.IsDefined(typeof(KeyCode), keyVal))
                    return;
                break;
            case DialogValueKind.Color:
                colorVal = new Color(Mathf.Clamp01(Number(r, 1f)), Mathf.Clamp01(Number(r, 1f)),
                                     Mathf.Clamp01(Number(r, 1f)), Mathf.Clamp01(Number(r, 1f)));
                break;
            default:
                throw new IOException();
            }
            int extraPairs = r.BaseStream.Position < r.BaseStream.Length ? r.ReadInt32() : 0;
            if (extraPairs < 0 || extraPairs > 256)
                throw new IOException();
            var group = new List<PhysicalBehaviour>();
            if (Body(primaryItem, primaryPart, out var pBody) &&
                pBody.TryGetComponent<PhysicalBehaviour>(out var pPhys) && pPhys.Selectable)
                group.Add(pPhys);
            for (int i = 0; i < extraPairs; i++)
            {
                int eid = r.ReadInt32(), epart = r.ReadInt32();
                if (Body(eid, epart, out var eb) && eb.TryGetComponent<PhysicalBehaviour>(out var ep) &&
                    ep.Selectable && !group.Contains(ep))
                    group.Add(ep);
            }
            if (group.Count == 0)
                return;
            var selection = SelectionController.Main;
            var field = AccessTools.Field(typeof(SelectionController), "rawSelection");
            var raw = (List<PhysicalBehaviour>)field.GetValue(selection);
            var saved = raw.ToArray();
            var prevHostDialog = activeHostDialog;
            var inj = new HostDialogInjection
            {
                kind = kind,
                textVal = textVal,
                keyVal = (KeyCode)keyVal,
                colorVal = colorVal
            };
            activeHostDialog = inj;
            try
            {
                raw.Clear();
                raw.AddRange(group);
                var seen = new HashSet<UnityEngine.Events.UnityAction>();
                foreach (var p in group)
                {
                    var opts = p.ContextMenuOptions;
                    if (!opts || opts.Buttons == null)
                        continue;
                    foreach (var b in opts.Buttons)
                    {
                        if (b.Identity != identity || b.Actions == null)
                            continue;
                        foreach (var act in b.Actions)
                        {
                            if (act == null || !seen.Add(act))
                                continue;
                            inj.deferredTextActions = null;
                            inj.deferredKeyActions = null;
                            try
                            {
                                act();
                                if (inj.deferredTextActions != null)
                                {
                                    var deferred = inj.deferredTextActions;
                                    inj.deferredTextActions = null;
                                    if (hostDialogStub)
                                        SetDialogInputText(hostDialogStub, inj.textVal);
                                    for (int d = 0; d < deferred.Length; d++)
                                        deferred[d]?.Invoke();
                                    inj.applied = true;
                                }
                                if (inj.deferredKeyActions != null)
                                {
                                    var deferred = inj.deferredKeyActions;
                                    inj.deferredKeyActions = null;
                                    if (hostDialogStub && hostDialogStub.KeyField)
                                        hostDialogStub.KeyField.SetKey = inj.keyVal;
                                    for (int d = 0; d < deferred.Length; d++)
                                        deferred[d]?.Invoke();
                                    inj.applied = true;
                                }
                                if (inj.tempOnApply != null)
                                {
                                    var ev = inj.tempOnApply;
                                    RestoreHostColorpicker(inj);
                                    ev.Invoke(inj.colorVal);
                                    inj.applied = true;
                                }
                            }
                            catch (Exception e)
                            {
                                Logger.LogWarning("PlayLink DialogSync failed id=" + identity + ": " +
                                                  e.Message);
                            }
                            finally
                            {
                                RestoreHostColorpicker(inj);
                            }
                            if (kind == DialogValueKind.Color && inj.applied)
                                return;
                        }
                    }
                }
            }
            finally
            {
                RestoreHostColorpicker(inj);
                activeHostDialog = prevHostDialog;
                raw.Clear();
                raw.AddRange(saved.Where(p => p));
                selection.RefreshOutlines();
            }
        }
        internal void ResetDialogs()
        {
            activeGuestDialog = null;
            activeGuestColorDialog = null;
            if (activeHostDialog != null)
            {
                RestoreHostColorpicker(activeHostDialog);
                activeHostDialog = null;
            }
            if (hostDialogStubGo)
            {
                Destroy(hostDialogStubGo);
                hostDialogStubGo = null;
                hostDialogStub = null;
            }
        }
        static void BindDynamicButton(ContextMenuBehaviour __instance, ContextMenuButton __0,
                                      List<GameObject> ___dynamicButtons)
        {
            if (!IsReplica || ___dynamicButtons == null || ___dynamicButtons.Count == 0 ||
                string.IsNullOrEmpty(__0.Identity) || __0.Identity == "inspectLimb" ||
                __0.Identity == "drive")
                return;
            var go = ___dynamicButtons[___dynamicButtons.Count - 1];
            if (!go)
                return;
            var btn = go.GetComponentInChildren<UnityEngine.UI.Button>();
            if (!btn)
                return;
            string identity = __0.Identity;
            if (DialogButtonIds.Contains(identity) && __0.Actions != null && __0.Actions.Count > 0)
            {
                var origActions = __0.Actions.ToArray();
                btn.onClick.RemoveAllListeners();
                btn.onClick.AddListener(() =>
                {
                    var cap = new PendingDialogCapture { identity = identity };
                    foreach (var p in SelectionController.Main.SelectedObjects)
                    {
                        if (!Main.Identify(p, out int key, out int part))
                            continue;
                        cap.targets.Add(key);
                        cap.targets.Add(part);
                    }
                    if (cap.targets.Count == 0 || cap.targets.Count > 512)
                    {
                        __instance.Hide();
                        return;
                    }
                    activeGuestDialog = cap;
                    try
                    {
                        for (int i = 0; i < origActions.Length; i++)
                        {
                            try
                            {
                                origActions[i]?.Invoke();
                            }
                            catch (Exception e)
                            {
                                Main.Logger.LogWarning("PlayLink dialog open failed id=" + identity + ": " +
                                                       e.Message);
                            }
                        }
                    }
                    finally
                    {
                        activeGuestDialog = null;
                    }
                    if (!cap.openedDialog)
                        Main.RequestContextOption(identity);
                    __instance.Hide();
                });
                return;
            }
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
            int valid = 0;
            for (int k = 0; k < selection.Count; k++)
            {
                var p = selection[k];
                if (p && p.gameObject.activeInHierarchy && !p.isDisintegrated && Identify(p, out _, out _))
                    valid++;
            }
            sendingGroup = valid >= 2 && valid <= 2048;
            if (!sendingGroup)
                return;
            Send(DragSet, w =>
                          {
                              w.Write(gesture);
                              foreach (var p in selection)
                                  if (p && p.gameObject.activeInHierarchy && !p.isDisintegrated &&
                                      Identify(p, out var key, out var i))
                                  {
                                      w.Write(key);
                                      w.Write(i);
                                  }
                          });
        }
        void ReadGroup(BinaryReader r) => ReadGroup(activePeerId > 0 ? activePeerId : 1, r);
        void ReadGroup(int peerId, BinaryReader r)
        {
            uint g = r.ReadUInt32();
            var peer = GetPeer(peerId);
            peer.groupGesture = g;
            peer.dragGroup.Clear();
            groupGesture = g;
            dragGroup.Clear();
            for (int i = 0; i < 2048 && r.BaseStream.Position < r.BaseStream.Length; i++)
            {
                if (Body(r.ReadInt32(), r.ReadInt32(), out var b) &&
                    b.TryGetComponent<PhysicalBehaviour>(out var p) && p.Selectable &&
                    !p.isDisintegrated && !b.GetComponentInChildren<Undraggable>())
                {
                    peer.dragGroup.Add(b);
                    dragGroup.Add(b);
                }
            }
        }
        void MoveGroup(Rigidbody2D primary, Vector2 goal, float rotation)
        {
            PeerState owner = null;
            foreach (var p in peers.Values)
            {
                if (p.dragGroup.Contains(primary))
                {
                    owner = p;
                    break;
                }
            }
            if (owner != null)
            {
                MoveGroup(owner.id, primary, goal, rotation);
                return;
            }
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
                Vector2 nextPos =
                    goal + (Vector2)(q * ((Vector2)b.transform.position - (Vector2)primary.transform.position));
                float nextAngle = b.transform.eulerAngles.z + rotation;
                // Paused physics does not advance interpolation. Update the host transform only so
                // Box2D auto-reconfiguring joints match vanilla PPG DragTool.OnHold.
                b.transform.SetPositionAndRotation(new Vector3(nextPos.x, nextPos.y, b.transform.position.z),
                                                  Quaternion.Euler(0, 0, nextAngle));
            }
        }
        internal bool HasGroupForPeer(int peerId, uint gesture) =>
            peers.TryGetValue(peerId, out var peer) && peer.groupGesture == gesture &&
            peer.dragGroup.Count > 0;
        void MoveGroup(int peerId, Rigidbody2D primary, Vector2 goal, float rotation)
        {
            if (!peers.TryGetValue(peerId, out var peer) || peer.groupGesture != activeGesture ||
                !peer.dragGroup.Contains(primary))
                return;
            var q = Quaternion.Euler(0, 0, rotation);
            foreach (var b in peer.dragGroup)
            {
                if (!b || b == primary)
                    continue;
                if (b.TryGetComponent<PhysicalBehaviour>(out var bp) && !bp.PauseDragOverride)
                    continue;
                var parent = b.transform.parent;
                if (parent && peer.dragGroup.Contains(parent.GetComponentInParent<Rigidbody2D>()))
                    continue;
                Vector2 nextPos =
                    goal + (Vector2)(q * ((Vector2)b.transform.position - (Vector2)primary.transform.position));
                float nextAngle = b.transform.eulerAngles.z + rotation;
                // Paused physics does not advance interpolation. Update the host transform only so
                // Box2D auto-reconfiguring joints match vanilla PPG DragTool.OnHold.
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
            if (kind == ActionId.Debris || kind == ActionId.All)
            {
                wbPending.Clear();
                wbRecentDecals.Clear();
            }
            if (kind != ActionId.All)
                return;
            intent = startId = held = -1;
            contextWire = 0;
            resizingBodies.Clear();
            continuousTargets.Clear();
            ResetGuestDrive();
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
                {
                    if (Guest)
                    {
                        foreach (var decal in FindObjectsOfType<DecalControllerBehaviour>())
                            if (decal)
                                decal.Clear();
                        foreach (var dc in FindObjectsOfType<DebrisComponent>())
                            if (dc && !ids.ContainsKey(dc.gameObject) &&
                                !ids.ContainsKey(dc.transform.root.gameObject))
                                Destroy(dc.gameObject);
                        NotificationControllerBehaviour.Show("Cleared debris");
                    }
                    else
                    {
                        var btn = Button<ClearDebrisBehaviour>();
                        if (btn)
                        {
                            btn.Clear();
                        }
                        else
                        {
                            Send(Cleared, w => w.Write((byte)ActionId.Debris));
                            BeforeClear(ActionId.Debris);
                            foreach (var decal in FindObjectsOfType<DecalControllerBehaviour>())
                                if (decal)
                                    decal.Clear();
                            foreach (var dc in FindObjectsOfType<DebrisComponent>())
                            {
                                if (!dc)
                                    continue;
                                Destroy(dc.gameObject);
                                if (UndoControllerBehaviour.FindRelevantAction(dc.gameObject, out var act))
                                    UndoControllerBehaviour.DeregisterAction(act);
                            }
                            NotificationControllerBehaviour.Show("Cleared debris");
                        }
                    }
                }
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
        void ApplyEdit(BinaryReader r) => ApplyEdit(activePeerId, r);
        void ApplyEdit(int peerId, BinaryReader r)
        {
            var peer = GetPeer(peerId);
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
                if (!HasPerm(HostPerms.AllowClear))
                {
                    DenyGuest(peerId, "Clear Map");
                    return;
                }
                RunClear(kind);
                return;
            }
            if (kind == ActionId.Pause)
            {
                if (!HasPerm(HostPerms.AllowPause))
                {
                    DenyGuest(peerId, "Pause");
                    return;
                }
                Global.main.TogglePaused();
                peer.paused = Global.main.Paused;
                return;
            }
            if (kind == ActionId.Slow)
            {
                if (!HasPerm(HostPerms.AllowSlowMo))
                {
                    DenyGuest(peerId, "Slow Mo");
                    return;
                }
                Global.main.ToggleSlowmotion();
                peer.slowMo = Global.main.SlowMotion;
                return;
            }
            if (kind == ActionId.Undo)
            {
                if (!HasPerm(HostPerms.AllowDelete))
                {
                    DenyGuest(peerId, "Undo / Delete");
                    return;
                }
                UndoControllerBehaviour.Undo();
                return;
            }
            if (kind == ActionId.PasteCopy)
            {
                if (!HasPerm(HostPerms.AllowSpawn))
                {
                    DenyGuest(peerId, "Spawn");
                    return;
                }
                var source = peer.copied ?? copied;
                if (source != null && !HasPerm(HostPerms.AllowExplosives) &&
                    source.Any(x => IsExplosiveAsset(LookupAny(x.SpawnableAssetName))))
                {
                    DenyGuest(peerId, "Explosives");
                    return;
                }
                if (source != null && source.Length + items.Count <= MaxWorldItems)
                    Remember(ObjectStateConverter.Convert(source, point, flip));
                else
                    TellPeer(peerId, "Copy a selection in this session first or check the object limit");
                return;
            }
            if (kind == ActionId.Copy)
                peer.copied = null;
            if (group.Count == 0)
                return;
            if (kind == ActionId.Copy)
            {
                peer.copied = ObjectStateConverter.Convert(group.Select(p => p.gameObject).ToArray(), point);
                copied = peer.copied;
                return;
            }
            if (kind == ActionId.Delete && !HasPerm(HostPerms.AllowDelete))
            {
                DenyGuest(peerId, "Delete");
                return;
            }
            if ((kind == ActionId.Freeze || kind == ActionId.Ignite || kind == ActionId.Weightless ||
                 kind == ActionId.Collision || kind == ActionId.Amalgamate ||
                 kind == ActionId.ContextOption) &&
                !HasPerm(HostPerms.AllowContextActions))
            {
                DenyGuest(peerId, "Context Menu");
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
                    if (dragSlots.TryGetValue(peerId, out var slot) && slot.dragBody &&
                        group.Any(g => g && g.transform.root == slot.dragBody.transform.root))
                    {
                        slot.offset.x = -slot.offset.x;
                        if (slot.dragJoint)
                            slot.dragJoint.connectedAnchor = slot.offset;
                    }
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
                    var prevHostDialog = activeHostDialog;
                    var guard = new HostDialogInjection { suppressOnly = true };
                    activeHostDialog = guard;
                    try
                    {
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
                    }
                    finally
                    {
                        activeHostDialog = prevHostDialog;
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
                        SendDirectUse(p);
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

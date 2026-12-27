using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        const byte PowerOp = 43;
        const byte PowerSubInput = 0;
        const byte PowerSubVisual = 1;
        const byte PowerSubPyroBlast = 2;
        const byte PowerSubLightningBolt = 3;

        enum PowerKind : byte
        {
            None = 0,
            Push = 1,
            Pull = 2,
            Lift = 3,
            Pyro = 4,
            Lightning = 5
        }

        sealed class RemotePowerSlot
        {
            public readonly int peerId;
            public PowerKind kind;
            public bool holding;
            public Vector2 pos;
            public Vector2 oldAoePos;
            public Vector2 oldPyroPos;
            public Vector2 oldBoltPos;
            public bool posInit;
            public bool boltPosInit;
            public bool blastSoundAvailable = true;
            public float lightningCooldown;
            public float lastSeen;
            public float lastBlastSent;
            public bool pyroVisualHolding;
            public bool lightningVisualHolding;
            public PowerKind aoeVisualKind;
            public bool aoeVisualHolding;
            public GameObject aoeGo;
            public ParticleSystem aoePs;
            public GameObject pyroGo;
            public PyroPowerToolEntity pyroEntity;
            public GameObject lightningGo;
            public LightningToolEntityBehaviour lightningEntity;

            public RemotePowerSlot(int peerId)
            {
                this.peerId = peerId;
            }
        }

        readonly Dictionary<int, RemotePowerSlot> remotePowers = new Dictionary<int, RemotePowerSlot>();
        readonly List<int> remotePowerKeys = new List<int>();
        static readonly HashSet<PyroPowerToolEntity> remotePyroEntities = new HashSet<PyroPowerToolEntity>();
        static readonly HashSet<LightningToolEntityBehaviour> remoteLightningEntities =
            new HashSet<LightningToolEntityBehaviour>();
        static readonly Collider2D[] powerOverlapBuf = new Collider2D[256];
        static int powerAoeLayers;
        static int powerLightningLayers;
        static int powerPyroLayers;

        static readonly FieldInfo
            pyroBlastAvailField = AccessTools.Field(typeof(PyroPowerToolEntity), "blastSoundAvailable"),
            pyroMouseMoveField = AccessTools.Field(typeof(PyroPowerToolEntity), "mouseMovement"),
            pyroIsHeldField = AccessTools.Field(typeof(PyroPowerToolEntity), "isHeld"),
            pyroEntityField = AccessTools.Field(typeof(PyroPowerTool), "pyroEntity"),
            aoeEffectField = AccessTools.Field(typeof(AOEPowerTool), "effect"),
            lightningEntityField = AccessTools.Field(typeof(LightningTool), "lightningEntity"),
            lightningDeltaField = AccessTools.Field(typeof(LightningToolEntityBehaviour), "delta"),
            lightningCooldownField = AccessTools.Field(typeof(LightningToolEntityBehaviour), "cooldown"),
            lightningToolVerticesField = AccessTools.Field(typeof(LightningToolEntityBehaviour), "vertices"),
            lightningIsHeldField = AccessTools.Field(typeof(LightningToolEntityBehaviour), "isHeld");

        // Local outgoing power tracking
        PowerKind sentPowerKind;
        bool sentPowerHolding;
        Vector2 sentPowerPos;
        float powerSendDue;
        AOEPowerTool localGuestAoeTool;
        bool localGuestAoePlaying;

        // Host local pyro blast detection
        static bool hostPyroBlastAvailBefore;
        static Vector2 hostPyroMoveBefore;
        static Vector2 hostPyroOriginBefore;

        static GameObject cachedPushPrefab, cachedPullPrefab, cachedLiftPrefab;
        static GameObject cachedPyroPrefab, cachedLightningPrefabPower;

        static bool IsPowerOp(byte op) => op == PowerOp;

        static PowerKind ClassifyPower(ToolBehaviour tool)
        {
            if (tool is PushPowerTool)
                return PowerKind.Push;
            if (tool is PullPowerTool)
                return PowerKind.Pull;
            if (tool is LiftPowerTool)
                return PowerKind.Lift;
            if (tool is PyroPowerTool)
                return PowerKind.Pyro;
            if (tool is LightningTool)
                return PowerKind.Lightning;
            return PowerKind.None;
        }

        static bool EnsurePowerLayers()
        {
            if (powerAoeLayers == 0)
                powerAoeLayers = LayerMask.GetMask("Debris", "Objects", "CollidingDebris");
            if (powerLightningLayers == 0)
                powerLightningLayers = LayerMask.GetMask("Objects", "Bounds");
            if (powerPyroLayers == 0)
                powerPyroLayers = LayerMask.GetMask("Debris", "Objects", "CollidingDebris");
            return true;
        }

        static void PatchPowers(Harmony patch)
        {
            var fixedHold = AccessTools.Method(typeof(ToolControllerBehaviour), "FixedUpdate");
            if (fixedHold != null)
                patch.Patch(fixedHold, postfix: new HarmonyMethod(typeof(Session), nameof(AfterToolFixedUpdate)));

            // Gate local power tools on Guest when Host disables AllowPowers
            var aoeSelect = AccessTools.Method(typeof(AOEPowerTool), "OnSelect");
            if (aoeSelect != null)
                patch.Patch(aoeSelect, prefix: new HarmonyMethod(typeof(Session), nameof(BeforeLocalAoeSelect)));

            // PyroPowerTool / PyroPowerToolEntity
            var pyroUpdate = AccessTools.Method(typeof(PyroPowerTool), "Update");
            if (pyroUpdate != null)
                patch.Patch(pyroUpdate, prefix: new HarmonyMethod(typeof(Session), nameof(BeforePyroToolUpdate)));

            var pyroStart = AccessTools.Method(typeof(PyroPowerToolEntity), "StartHold");
            if (pyroStart != null)
                patch.Patch(pyroStart, prefix: new HarmonyMethod(typeof(Session), nameof(BeforePyroStartHold)));

            var pyroSetFire = AccessTools.Method(typeof(PyroPowerToolEntity), "SetFire");
            if (pyroSetFire != null)
                patch.Patch(pyroSetFire,
                            prefix: new HarmonyMethod(typeof(Session), nameof(BeforePyroSetFire)),
                            postfix: new HarmonyMethod(typeof(Session), nameof(AfterPyroSetFire)));

            // LightningTool / LightningToolEntityBehaviour
            var lightUpdate = AccessTools.Method(typeof(LightningTool), "Update");
            if (lightUpdate != null)
                patch.Patch(lightUpdate, prefix: new HarmonyMethod(typeof(Session), nameof(BeforeLightningToolUpdate)));

            var lightStart = AccessTools.Method(typeof(LightningToolEntityBehaviour), "StartHold");
            if (lightStart != null)
                patch.Patch(lightStart, prefix: new HarmonyMethod(typeof(Session), nameof(BeforeLightningStartHold)));

            var lightEntityUpdate = AccessTools.Method(typeof(LightningToolEntityBehaviour), "Update");
            if (lightEntityUpdate != null)
                patch.Patch(lightEntityUpdate,
                            prefix: new HarmonyMethod(typeof(Session), nameof(BeforeLightningEntityUpdate)));

            var lightFireBolt = AccessTools.Method(typeof(LightningToolEntityBehaviour), "FireBolt");
            if (lightFireBolt != null)
                patch.Patch(lightFireBolt,
                            prefix: new HarmonyMethod(typeof(Session), nameof(BeforeLightningFireBolt)));
        }

        static void AfterToolFixedUpdate()
        {
            if (Main)
                Main.TickPowersFixed();
        }

        static bool BeforeLocalAoeSelect()
        {
            if (!IsReplica)
                return true;
            if (!Main.HasPerm(HostPerms.AllowPowers))
            {
                Main.NotifyPowerDeniedLocal();
                return false;
            }
            return true;
        }

        static bool BeforePyroToolUpdate(PyroPowerTool __instance)
        {
            if (!IsReplica)
                return true;
            if (!Main.HasPerm(HostPerms.AllowPowers))
            {
                var ent = pyroEntityField?.GetValue(__instance) as PyroPowerToolEntity;
                if (ent && ent.IsCurrentTool)
                {
                    bool held = pyroIsHeldField != null && (bool)pyroIsHeldField.GetValue(ent);
                    if (held)
                        ent.StopHold();
                    if (InputSystem.Down("drag"))
                        Main.NotifyPowerDeniedLocal();
                }
                return false;
            }
            return true;
        }

        static bool BeforePyroStartHold(PyroPowerToolEntity __instance)
        {
            if (!IsReplica || remotePyroEntities.Contains(__instance))
                return true;
            if (!Main.HasPerm(HostPerms.AllowPowers))
            {
                Main.NotifyPowerDeniedLocal();
                return false;
            }
            return true;
        }

        static bool BeforePyroSetFire(PyroPowerToolEntity __instance)
        {
            if (!Online)
                return true;
            // Remote visual entities never run SetFire directly.
            if (remotePyroEntities.Contains(__instance))
                return false;
            // Guests never run local pyro fire/damage/ignition; Host runs it authoritatively.
            if (IsReplica)
                return false;
            if (Main.Host)
            {
                hostPyroBlastAvailBefore =
                    pyroBlastAvailField != null && (bool)pyroBlastAvailField.GetValue(__instance);
                hostPyroMoveBefore =
                    pyroMouseMoveField != null ? (Vector2)pyroMouseMoveField.GetValue(__instance) : Vector2.zero;
                hostPyroOriginBefore = __instance.transform.position;
            }
            return true;
        }

        static void AfterPyroSetFire(PyroPowerToolEntity __instance)
        {
            if (!Online || !Main.Host || !Main.started || remotePyroEntities.Contains(__instance))
                return;
            bool availAfter = pyroBlastAvailField != null && (bool)pyroBlastAvailField.GetValue(__instance);
            float range = Mathf.Min(hostPyroMoveBefore.sqrMagnitude, __instance.Range);
            if (range < __instance.MinRange)
                return;
            bool withSound = hostPyroBlastAvailBefore && !availAfter;
            var slot = Main.GetOrCreatePowerSlot(0);
            float now = Time.unscaledTime;
            if (!withSound && now - slot.lastBlastSent < 0.065f)
                return;
            slot.lastBlastSent = now;
            Vector2 dir = hostPyroMoveBefore.sqrMagnitude > 0.0001f ? hostPyroMoveBefore.normalized : Vector2.right;
            LayerMask layers = __instance.Layers;
            int rayCount = Mathf.Clamp(__instance.RayCount, 1, 64);
            var hits = new List<Vector2>(Math.Min(rayCount, 32));
            for (int i = 0; i < rayCount; i++)
            {
                Vector2 rayDir = PyroRayDir(dir, i, rayCount, __instance.RayAngle);
                var hit = Physics2D.Raycast(hostPyroOriginBefore, rayDir, range, layers);
                if (hit.transform && Global.main.PhysicalObjectsInWorldByTransform.ContainsKey(hit.transform))
                {
                    hits.Add(hit.point);
                    if (hits.Count >= 32)
                        break;
                }
            }
            Main.BroadcastPyroBlast(0, hostPyroOriginBefore, dir, range, withSound, hits);
        }

        static bool BeforeLightningToolUpdate(LightningTool __instance)
        {
            if (!IsReplica)
                return true;
            if (!Main.HasPerm(HostPerms.AllowPowers))
            {
                var ent = lightningEntityField?.GetValue(__instance) as LightningToolEntityBehaviour;
                if (ent && ent.gameObject.activeSelf)
                {
                    bool held = lightningIsHeldField != null && (bool)lightningIsHeldField.GetValue(ent);
                    if (held)
                        ent.StopHold();
                    if (InputSystem.Down("drag"))
                        Main.NotifyPowerDeniedLocal();
                }
                return false;
            }
            return true;
        }

        static bool BeforeLightningStartHold(LightningToolEntityBehaviour __instance)
        {
            if (!IsReplica || remoteLightningEntities.Contains(__instance))
                return true;
            if (!Main.HasPerm(HostPerms.AllowPowers))
            {
                Main.NotifyPowerDeniedLocal();
                return false;
            }
            return true;
        }

        static bool BeforeLightningEntityUpdate(LightningToolEntityBehaviour __instance)
        {
            // Never run local lightning Update() on remote visual clones or on Guest replicas
            // (Guests only play holding sparks/audio; Host runs charge, raycast, explosion, and bolts).
            if (remoteLightningEntities.Contains(__instance))
                return false;
            if (IsReplica)
                return false;
            return true;
        }

        static bool BeforeLightningFireBolt(LightningToolEntityBehaviour __instance, ref IEnumerator __result)
        {
            if (!Online || !Main.Host || !Main.started || remoteLightningEntities.Contains(__instance))
                return true;
            Vector3 delta = lightningDeltaField != null
                                ? (Vector3)lightningDeltaField.GetValue(__instance)
                                : Vector3.right;
            __result = Main.RunLightningBoltAuthoritative(__instance, 0, delta);
            return false;
        }

        float lastLocalPowerDenyNotice;
        void NotifyPowerDeniedLocal()
        {
            float now = Time.realtimeSinceStartup;
            if (now < lastLocalPowerDenyNotice)
                return;
            lastLocalPowerDenyNotice = now + 1.0f;
            Notify("Host disabled Powers");
        }

        RemotePowerSlot GetOrCreatePowerSlot(int peerId)
        {
            if (!remotePowers.TryGetValue(peerId, out var slot))
            {
                slot = new RemotePowerSlot(peerId);
                remotePowers[peerId] = slot;
            }
            return slot;
        }

        void ClearPowerSlotVisuals(RemotePowerSlot slot)
        {
            if (slot == null)
                return;
            if (slot.aoeGo)
            {
                Destroy(slot.aoeGo);
                slot.aoeGo = null;
                slot.aoePs = null;
            }
            slot.aoeVisualKind = PowerKind.None;
            slot.aoeVisualHolding = false;
            if (slot.pyroEntity)
                remotePyroEntities.Remove(slot.pyroEntity);
            if (slot.pyroGo)
            {
                Destroy(slot.pyroGo);
                slot.pyroGo = null;
                slot.pyroEntity = null;
            }
            slot.pyroVisualHolding = false;
            if (slot.lightningEntity)
                remoteLightningEntities.Remove(slot.lightningEntity);
            if (slot.lightningGo)
            {
                Destroy(slot.lightningGo);
                slot.lightningGo = null;
                slot.lightningEntity = null;
            }
            slot.lightningVisualHolding = false;
        }

        void ResetPowers()
        {
            remotePowerKeys.Clear();
            foreach (var k in remotePowers.Keys)
                remotePowerKeys.Add(k);
            for (int i = 0; i < remotePowerKeys.Count; i++)
                ClearPowerSlotVisuals(remotePowers[remotePowerKeys[i]]);
            remotePowers.Clear();
            remotePyroEntities.Clear();
            remoteLightningEntities.Clear();
            sentPowerKind = PowerKind.None;
            sentPowerHolding = false;
            sentPowerPos = Vector2.zero;
            powerSendDue = 0f;
            lastLocalPowerDenyNotice = 0f;
            StopLocalAoeEffect();
        }

        void StopLocalAoeEffect()
        {
            if (localGuestAoeTool && localGuestAoePlaying)
            {
                var ps = aoeEffectField?.GetValue(localGuestAoeTool) as ParticleSystem;
                if (ps)
                    ps.Stop();
            }
            localGuestAoeTool = null;
            localGuestAoePlaying = false;
        }

        void UpdateLocalGuestAoeEffect(ToolBehaviour currentTool, PowerKind curKind, bool curHolding)
        {
            bool isAoe = curKind == PowerKind.Push || curKind == PowerKind.Pull || curKind == PowerKind.Lift;
            var aoe = isAoe ? currentTool as AOEPowerTool : null;
            if (localGuestAoeTool && localGuestAoeTool != aoe)
                StopLocalAoeEffect();
            if (!aoe)
                return;
            localGuestAoeTool = aoe;
            if (curHolding != localGuestAoePlaying)
            {
                var ps = aoeEffectField?.GetValue(aoe) as ParticleSystem;
                if (ps)
                {
                    if (curHolding)
                        ps.Play();
                    else
                        ps.Stop();
                }
                localGuestAoePlaying = curHolding;
            }
        }

        static bool CanUsePowerInput()
        {
            return Application.isFocused && Main && !Main.blocked && Global.main &&
                   !Global.main.GetPausedMenu() && !Global.ActiveUiBlock && !DialogBox.IsAnyDialogboxOpen &&
                   !Global.main.UILock && !TriggerEditorBehaviour.IsBeingEdited;
        }

        void TickPowers()
        {
            if (!started || !InMap || link == null || !link.Ready || !Global.main)
                return;

            PowerKind curKind = PowerKind.None;
            bool curHolding = false;
            Vector2 curPos = Global.main.MousePosition;

            ToolBehaviour curTool = null;
            if (Global.main.ToolControllerBehaviour && Global.main.ToolControllerBehaviour.CurrentTool)
            {
                curTool = Global.main.ToolControllerBehaviour.CurrentTool;
                curKind = ClassifyPower(curTool);
                if (curKind != PowerKind.None)
                {
                    bool canHold = CanUsePowerInput() && (!Guest || HasPerm(HostPerms.AllowPowers));
                    curHolding = canHold && InputSystem.Held("drag");
                }
            }

            if (Guest)
                UpdateLocalGuestAoeEffect(curTool, curKind, curHolding);

            float now = Time.unscaledTime;
            bool edge = curKind != sentPowerKind || curHolding != sentPowerHolding;
            bool moved = curKind != PowerKind.None && (curPos - sentPowerPos).sqrMagnitude > 1e-4f;
            float interval = curHolding ? (link.Steam ? 1f / 35f : 1f / 60f) : 0.1f;

            if (edge || (moved && now >= powerSendDue) || (curHolding && now >= powerSendDue))
            {
                sentPowerKind = curKind;
                sentPowerHolding = curHolding;
                sentPowerPos = curPos;
                powerSendDue = now + interval;

                if (Guest)
                {
                    Send(PowerOp, w =>
                    {
                        w.Write(PowerSubInput);
                        w.Write((byte)curKind);
                        w.Write(curHolding);
                        Point(w, curPos);
                    }, !edge);
                }
                else if (Host)
                {
                    BroadcastPowerVisual(0, curKind, curHolding, curPos, -1, !edge);
                }
            }

            // Timeout stale remote power slots & update visual transforms
            int localPeerId = link.LocalPeerId;
            remotePowerKeys.Clear();
            foreach (var k in remotePowers.Keys)
                remotePowerKeys.Add(k);
            for (int i = 0; i < remotePowerKeys.Count; i++)
            {
                var slot = remotePowers[remotePowerKeys[i]];
                if (slot.peerId == localPeerId)
                    continue;
                if (slot.holding && now - slot.lastSeen > 0.65f)
                {
                    slot.holding = false;
                    slot.blastSoundAvailable = true;
                    slot.boltPosInit = false;
                    if (Host)
                        BroadcastPowerVisual(slot.peerId, slot.kind, false, slot.pos, -1, false);
                }
                if (Host && slot.holding && slot.kind != PowerKind.None &&
                    (GetEffectivePerms(slot.peerId) & HostPerms.AllowPowers) != HostPerms.AllowPowers)
                {
                    slot.kind = PowerKind.None;
                    slot.holding = false;
                    slot.blastSoundAvailable = true;
                    slot.boltPosInit = false;
                    BroadcastPowerVisual(slot.peerId, PowerKind.None, false, slot.pos, -1, false);
                }
                if (Host && slot.peerId > 0 && (link == null || !HasConnectedPeer(slot.peerId)))
                {
                    ClearPowerSlotVisuals(slot);
                    remotePowers.Remove(slot.peerId);
                    continue;
                }
                UpdateRemotePowerVisuals(slot);
            }
        }

        bool HasConnectedPeer(int peerId)
        {
            if (link == null || peerId <= 0)
                return false;
            var list = link.Peers();
            if (list == null)
                return false;
            for (int i = 0; i < list.Length; i++)
                if (list[i] != null && list[i].Id == peerId)
                    return true;
            return false;
        }

        void TickPowersFixed()
        {
            if (!Online || !Host || !started || !InMap || !Global.main || Global.main.Paused)
                return;
            EnsurePowerLayers();

            remotePowerKeys.Clear();
            foreach (var k in remotePowers.Keys)
                remotePowerKeys.Add(k);

            float now = Time.unscaledTime;
            float dt = Time.fixedDeltaTime;
            for (int i = 0; i < remotePowerKeys.Count; i++)
            {
                var slot = remotePowers[remotePowerKeys[i]];
                if (slot.peerId <= 0)
                    continue;
                if (slot.kind == PowerKind.None || !slot.holding || now - slot.lastSeen > 0.65f)
                {
                    slot.posInit = false;
                    slot.boltPosInit = false;
                    slot.blastSoundAvailable = true;
                    continue;
                }
                if ((GetEffectivePerms(slot.peerId) & HostPerms.AllowPowers) != HostPerms.AllowPowers)
                    continue;

                switch (slot.kind)
                {
                case PowerKind.Push:
                case PowerKind.Pull:
                case PowerKind.Lift:
                    StepGuestAoePower(slot);
                    break;
                case PowerKind.Pyro:
                    StepGuestPyroPower(slot, dt);
                    break;
                case PowerKind.Lightning:
                    StepGuestLightningPower(slot, dt);
                    break;
                }
            }
        }

        void StepGuestAoePower(RemotePowerSlot slot)
        {
            if (!slot.posInit)
            {
                slot.oldAoePos = slot.pos;
                slot.posInit = true;
            }
            // Exact match to AOEPowerTool: MouseMoveInfluence=45, Radius=15, DampeningRadius=5,
            // Force=550, MaxForce=150.
            Vector2 mouseMovement = 45f * (slot.pos - slot.oldAoePos);
            slot.oldAoePos = slot.pos;

            int count = Physics2D.OverlapCircleNonAlloc(slot.pos, 15f, powerOverlapBuf, powerAoeLayers);
            var map = Global.main.PhysicalObjectsInWorldByTransform;
            for (int i = 0; i < count; i++)
            {
                var col = powerOverlapBuf[i];
                if (!col || !map.TryGetValue(col.transform, out var phys) || !phys || !phys.rigidbody)
                    continue;
                Vector2 vector = slot.pos - (Vector2)phys.transform.position;
                float sqr = vector.sqrMagnitude;
                if (sqr < 0.0001f)
                    sqr = 0.0001f;
                float dist = Mathf.Max(0.25f, vector.magnitude);

                Vector2 dir;
                if (slot.kind == PowerKind.Push)
                {
                    if (dist < 5f)
                    {
                        phys.rigidbody.velocity *= 0.95f;
                        phys.rigidbody.angularVelocity *= 0.95f;
                    }
                    dir = -vector / dist;
                }
                else if (slot.kind == PowerKind.Pull)
                {
                    if (dist < 5f)
                    {
                        phys.rigidbody.velocity *= 0.92f;
                        phys.rigidbody.angularVelocity *= 0.92f;
                    }
                    dir = vector / dist;
                }
                else
                {
                    dir = Vector2.up;
                }

                float falloff = Mathf.Min(150f, 4f * 550f / sqr + mouseMovement.sqrMagnitude * 0.05f);
                float moveFalloff = Mathf.Min(1f, 4f * 1f / sqr + mouseMovement.sqrMagnitude * 0.05f);
                Vector2 force = (falloff * dir + moveFalloff * mouseMovement) * phys.rigidbody.mass;
                if (!float.IsNaN(force.x) && !float.IsInfinity(force.x) &&
                    !float.IsNaN(force.y) && !float.IsInfinity(force.y))
                    phys.rigidbody.AddForce(force, ForceMode2D.Force);
            }
        }

        void StepGuestPyroPower(RemotePowerSlot slot, float dt)
        {
            UpdateRemotePowerVisuals(slot);
            var entity = slot.pyroEntity;
            if (!slot.posInit)
            {
                slot.oldPyroPos = slot.pos;
                slot.posInit = true;
            }
            Vector2 mouseMovement = 1.5f * (slot.pos - slot.oldPyroPos);
            slot.oldPyroPos = slot.pos;

            float radius = entity ? entity.Radius : 1f;
            float minRange = entity ? entity.MinRange : 1f;
            float maxRange = entity ? entity.Range : 20f;
            float rayAngle = entity ? entity.RayAngle : 25f;
            int rayCount = entity ? Mathf.Clamp(entity.RayCount, 1, 64) : 32;
            float forceMag = entity ? entity.Force : 1f;
            int layers = entity ? (int)entity.Layers : powerPyroLayers;

            float burnStep = dt * 0.1f;
            var map = Global.main.PhysicalObjectsInWorldByTransform;
            int count = Physics2D.OverlapCircleNonAlloc(slot.pos, radius, powerOverlapBuf, layers);
            for (int i = 0; i < count; i++)
            {
                var col = powerOverlapBuf[i];
                if (!col || !map.TryGetValue(col.transform, out var phys) || !phys)
                    continue;
                phys.Ignite(true);
                phys.BurnProgress += burnStep;
                if (phys.SimulateTemperature && phys.Temperature < 400f)
                    phys.Temperature += 40f;
            }

            float range = Mathf.Min(mouseMovement.sqrMagnitude, maxRange);
            if (range < minRange)
            {
                slot.blastSoundAvailable = true;
                return;
            }

            Vector2 dir = mouseMovement.normalized;
            bool withSound = false;
            if (slot.blastSoundAvailable)
            {
                slot.blastSoundAvailable = false;
                withSound = true;
                if (CameraShakeBehaviour.main)
                    CameraShakeBehaviour.main.Shake(5f, slot.pos, 0.8f);
                if (entity && entity.AudioSourceBlast && entity.AudioSourceBlast.clip)
                    entity.AudioSourceBlast.PlayOneShot(entity.AudioSourceBlast.clip);
            }

            if (entity && entity.DirectionalPuff)
                EmitPyroCone(entity, slot.pos, dir, range);

            var hitPoints = new List<Vector2>(Math.Min(rayCount, 32));
            for (int i = 0; i < rayCount; i++)
            {
                Vector2 rayDir = PyroRayDir(dir, i, rayCount, rayAngle);
                var hit = Physics2D.Raycast(slot.pos, rayDir, range, layers);
                if (hit.transform && map.TryGetValue(hit.transform, out var phys) && phys)
                {
                    if (entity && entity.LargePuff)
                        entity.LargePuff.Emit(new ParticleSystem.EmitParams { position = hit.point }, 1);
                    if (phys.rigidbody)
                        phys.rigidbody.AddForce(forceMag * Mathf.Sqrt(phys.rigidbody.mass) * range * rayDir);
                    phys.Ignite(true);
                    phys.BurnProgress += 0.2f;
                    phys.burnIntensity = 1f;
                    if (hitPoints.Count < 32)
                        hitPoints.Add(hit.point);
                }
            }

            float now = Time.unscaledTime;
            if (withSound || now - slot.lastBlastSent >= 0.065f)
            {
                slot.lastBlastSent = now;
                BroadcastPyroBlast(slot.peerId, slot.pos, dir, range, withSound, hitPoints);
            }
        }

        void StepGuestLightningPower(RemotePowerSlot slot, float dt)
        {
            UpdateRemotePowerVisuals(slot);
            var entity = slot.lightningEntity;
            if (!entity)
                return;

            var map = Global.main.PhysicalObjectsInWorldByTransform;
            int count = Physics2D.OverlapCircleNonAlloc(slot.pos, entity.Radius, powerOverlapBuf);
            for (int i = 0; i < count; i++)
            {
                var col = powerOverlapBuf[i];
                if (!col || !map.TryGetValue(col.transform, out var phys) || !phys)
                    continue;
                phys.Charge += 2f * dt;
            }

            if (!slot.boltPosInit)
            {
                slot.oldBoltPos = slot.pos;
                slot.boltPosInit = true;
                return;
            }

            float pxPerUnit = Global.main.camera && Global.main.camera.orthographicSize > 0.01f
                                  ? Mathf.Clamp(Screen.height / (2f * Global.main.camera.orthographicSize), 10f, 300f)
                                  : 54f;
            Vector2 delta = (slot.pos - slot.oldBoltPos) * pxPerUnit * (dt * 19f);
            slot.oldBoltPos = slot.pos;

            if (slot.lightningCooldown > 0f)
            {
                slot.lightningCooldown -= dt;
                return;
            }

            if (delta.sqrMagnitude > entity.BoltThreshold)
            {
                slot.lightningCooldown = entity.CooldownTime;
                StartCoroutine(RunLightningBoltAuthoritative(entity, slot.peerId, delta));
            }
        }

        IEnumerator RunLightningBoltAuthoritative(LightningToolEntityBehaviour entity, int ownerPeerId,
                                                  Vector3 delta)
        {
            if (!entity)
                yield break;
            EnsurePowerLayers();
            Vector3 origin = entity.transform.position;
            RaycastHit2D hit = Physics2D.Raycast(origin, delta, 5000f, powerLightningLayers);
            if (!hit)
                yield break;

            if (ownerPeerId == 0 && lightningCooldownField != null)
                lightningCooldownField.SetValue(entity, entity.CooldownTime);

            int seed = NextFxSeed();
            int flashes;
            Vector3[] verts = BuildLightningVertices(entity, origin, hit.point, seed, out flashes);
            if (entity.SingleBolt && verts != null)
                entity.SingleBolt.SetPositions(verts);

            if (entity.AudioSource && entity.Thunder != null && entity.Thunder.Length > 0)
            {
                var clip = entity.Thunder[UnityEngine.Random.Range(0, entity.Thunder.Length)];
                if (clip)
                    entity.AudioSource.PlayOneShot(clip);
            }

#pragma warning disable 0612, 0618
            ExplosionCreator.CreateExplosionWithWater(
                WaterBehaviour.IsPointUnderWater(hit.point),
                new ExplosionCreator.ExplosionParameters(8u, hit.point, 15f, 8f, createFx: true, big: true));
#pragma warning restore 0612, 0618
            if (Global.main &&
                Global.main.PhysicalObjectsInWorldByTransform.TryGetValue(hit.transform, out var hitPhys) &&
                hitPhys)
                hitPhys.Charge += 150f;

            BroadcastLightningBolt(ownerPeerId, origin, hit.point, seed, (byte)flashes);

            for (int j = 0; j < flashes; j++)
            {
                if (!entity)
                    yield break;
                if (entity.SingleBolt)
                    entity.SingleBolt.enabled = true;
                if (entity.LargeFlashLight)
                    entity.LargeFlashLight.enabled = true;
                yield return new WaitForSeconds(0.032f);
                if (!entity)
                    yield break;
                if (entity.SingleBolt)
                    entity.SingleBolt.enabled = false;
                if (entity.LargeFlashLight)
                    entity.LargeFlashLight.enabled = false;
                yield return new WaitForSeconds(UnityEngine.Random.Range(0.032f, 0.3f));
            }
        }

        IEnumerator RunLightningBoltVisual(LightningToolEntityBehaviour entity, Vector2 origin,
                                           Vector2 hitPoint, int seed, int flashes)
        {
            if (!entity)
                yield break;
            int unused;
            Vector3[] verts = BuildLightningVertices(entity, origin, hitPoint, seed, out unused);
            if (entity.SingleBolt && verts != null)
                entity.SingleBolt.SetPositions(verts);
            if (entity.AudioSource && entity.Thunder != null && entity.Thunder.Length > 0)
            {
                var clip = entity.Thunder[Mathf.Abs(seed) % entity.Thunder.Length];
                if (clip)
                    entity.AudioSource.PlayOneShot(clip);
            }
            for (int j = 0; j < flashes; j++)
            {
                if (!entity)
                    yield break;
                if (entity.SingleBolt)
                    entity.SingleBolt.enabled = true;
                if (entity.LargeFlashLight)
                    entity.LargeFlashLight.enabled = true;
                yield return new WaitForSeconds(0.032f);
                if (!entity)
                    yield break;
                if (entity.SingleBolt)
                    entity.SingleBolt.enabled = false;
                if (entity.LargeFlashLight)
                    entity.LargeFlashLight.enabled = false;
                yield return new WaitForSeconds(0.08f);
            }
        }

        static Vector3[] BuildLightningVertices(LightningToolEntityBehaviour entity, Vector3 origin,
                                                Vector3 hitPoint, int seed, out int flashes)
        {
            var prev = UnityEngine.Random.state;
            UnityEngine.Random.InitState(seed);
            try
            {
                flashes = UnityEngine.Random.Range(2, 5);
                var verts = lightningToolVerticesField?.GetValue(entity) as Vector3[];
                int count = entity.SingleBolt ? entity.SingleBolt.positionCount : 0;
                if (verts == null || verts.Length != count)
                {
                    verts = new Vector3[Math.Max(2, count)];
                    if (entity.SingleBolt && lightningToolVerticesField != null)
                        lightningToolVerticesField.SetValue(entity, verts);
                }
                float x = UnityEngine.Random.value * 10000f;
                float dist = Mathf.Max(0.01f, Vector3.Distance(origin, hitPoint)) * 0.2f;
                int len = verts.Length;
                for (int i = 0; i < len; i++)
                {
                    float t = (float)i / len;
                    float env = 1f - Mathf.Abs(2f * t - 1f);
                    Vector3 n = (Utils.GetPerlin2Mapped(x, t / dist * 19f) +
                                 (Vector3)UnityEngine.Random.insideUnitCircle * 0.2f) * env;
                    verts[i] = Vector3.Lerp(origin, hitPoint, t) + dist * n;
                }
                return verts;
            }
            finally
            {
                UnityEngine.Random.state = prev;
            }
        }

        static Vector2 PyroRayDir(Vector2 initial, int index, int rayCount, float rayAngle)
        {
            float denom = Math.Max(1f, rayCount - 1f);
            float f = Mathf.Atan2(initial.y, initial.x) +
                      (Mathf.Lerp(0f, rayAngle, index / denom) - rayAngle * 0.5f) * Mathf.Deg2Rad;
            return new Vector2(Mathf.Cos(f), Mathf.Sin(f));
        }

        static void EmitPyroCone(PyroPowerToolEntity entity, Vector2 origin, Vector2 dir, float range)
        {
            if (!entity || !entity.DirectionalPuff)
                return;
            float baseAngle = Mathf.Atan2(dir.y, dir.x);
            float rot = Mathf.Atan2(-dir.y, dir.x) * Mathf.Rad2Deg + 90f;
            float rangeSq = Mathf.Max(0.0001f, range * range);
            float halfAngle = entity.RayAngle * 0.5f;
            for (int j = 0; j < 50; j++)
            {
                float a = baseAngle + (Mathf.Lerp(0f, entity.RayAngle, UnityEngine.Random.value) - halfAngle) *
                                          Mathf.Deg2Rad;
                Vector2 offset = new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * UnityEngine.Random.value * range;
                entity.DirectionalPuff.Emit(new ParticleSystem.EmitParams
                {
                    position = origin + offset,
                    rotation = rot,
                    startColor = Color.Lerp(Color.gray, new Color(0f, 0f, 0f, 0f),
                                            offset.sqrMagnitude / rangeSq)
                }, 1);
            }
        }

        static GameObject GetAoePrefab(PowerKind kind)
        {
            switch (kind)
            {
            case PowerKind.Push:
                if (!cachedPushPrefab)
                    cachedPushPrefab = Resources.Load<GameObject>("Prefabs/Push tool effect");
                return cachedPushPrefab;
            case PowerKind.Pull:
                if (!cachedPullPrefab)
                    cachedPullPrefab = Resources.Load<GameObject>("Prefabs/Pull tool effect");
                return cachedPullPrefab;
            case PowerKind.Lift:
                if (!cachedLiftPrefab)
                    cachedLiftPrefab = Resources.Load<GameObject>("Prefabs/Lift tool effect");
                return cachedLiftPrefab;
            default:
                return null;
            }
        }

        PyroPowerToolEntity EnsureRemotePyro(RemotePowerSlot slot)
        {
            if (slot.pyroEntity)
                return slot.pyroEntity;
            if (!cachedPyroPrefab)
                cachedPyroPrefab = Resources.Load<GameObject>("Prefabs/PyroPowerEntity");
            if (!cachedPyroPrefab)
                return null;
            slot.pyroGo = Instantiate(cachedPyroPrefab, slot.pos, Quaternion.identity);
            slot.pyroGo.name = "PlayLinkRemotePyro_" + slot.peerId;
            slot.pyroEntity = slot.pyroGo.GetComponent<PyroPowerToolEntity>();
            if (slot.pyroEntity)
            {
                slot.pyroEntity.IsCurrentTool = false;
                remotePyroEntities.Add(slot.pyroEntity);
            }
            return slot.pyroEntity;
        }

        LightningToolEntityBehaviour EnsureRemoteLightning(RemotePowerSlot slot)
        {
            if (slot.lightningEntity)
                return slot.lightningEntity;
            if (!cachedLightningPrefabPower)
                cachedLightningPrefabPower = Resources.Load<GameObject>("Prefabs/LightningToolEntity");
            if (!cachedLightningPrefabPower)
                return null;
            slot.lightningGo = Instantiate(cachedLightningPrefabPower, slot.pos, Quaternion.identity);
            slot.lightningGo.name = "PlayLinkRemoteLightning_" + slot.peerId;
            slot.lightningEntity = slot.lightningGo.GetComponent<LightningToolEntityBehaviour>();
            if (slot.lightningEntity)
                remoteLightningEntities.Add(slot.lightningEntity);
            return slot.lightningEntity;
        }

        void UpdateRemotePowerVisuals(RemotePowerSlot slot)
        {
            if (slot == null)
                return;
            bool isAoe = slot.kind == PowerKind.Push || slot.kind == PowerKind.Pull || slot.kind == PowerKind.Lift;
            if (isAoe)
            {
                if (slot.aoeVisualKind != slot.kind || !slot.aoeGo)
                {
                    if (slot.aoeGo)
                        Destroy(slot.aoeGo);
                    var prefab = GetAoePrefab(slot.kind);
                    slot.aoeGo = prefab ? Instantiate(prefab, slot.pos, Quaternion.identity) : null;
                    slot.aoePs = slot.aoeGo ? slot.aoeGo.GetComponent<ParticleSystem>() : null;
                    if (slot.aoeGo)
                        slot.aoeGo.name = "PlayLinkRemoteAoe_" + slot.peerId;
                    slot.aoeVisualKind = slot.kind;
                    slot.aoeVisualHolding = false;
                }
                if (slot.aoeGo)
                    slot.aoeGo.transform.position = slot.pos;
                if (slot.aoePs && slot.holding != slot.aoeVisualHolding)
                {
                    slot.aoeVisualHolding = slot.holding;
                    if (slot.holding)
                        slot.aoePs.Play();
                    else
                        slot.aoePs.Stop();
                }
            }
            else if (slot.aoeGo)
            {
                if (slot.aoePs && slot.aoeVisualHolding)
                    slot.aoePs.Stop();
                slot.aoeVisualHolding = false;
            }

            if (slot.kind == PowerKind.Pyro)
            {
                var ent = EnsureRemotePyro(slot);
                if (ent)
                {
                    ent.transform.position = slot.pos;
                    if (slot.holding != slot.pyroVisualHolding)
                    {
                        slot.pyroVisualHolding = slot.holding;
                        if (slot.holding)
                            ent.StartHold();
                        else
                            ent.StopHold();
                    }
                }
            }
            else if (slot.pyroEntity && slot.pyroVisualHolding)
            {
                slot.pyroVisualHolding = false;
                slot.pyroEntity.StopHold();
            }

            if (slot.kind == PowerKind.Lightning)
            {
                var ent = EnsureRemoteLightning(slot);
                if (ent)
                {
                    ent.gameObject.SetActive(true);
                    ent.transform.position = slot.pos;
                    if (slot.holding != slot.lightningVisualHolding)
                    {
                        slot.lightningVisualHolding = slot.holding;
                        if (slot.holding)
                            ent.StartHold();
                        else
                            ent.StopHold();
                    }
                }
            }
            else if (slot.lightningEntity)
            {
                if (slot.lightningVisualHolding)
                {
                    slot.lightningVisualHolding = false;
                    slot.lightningEntity.StopHold();
                }
                if (slot.lightningGo)
                    slot.lightningGo.SetActive(false);
            }
        }

        void BroadcastPowerVisual(int ownerPeerId, PowerKind kind, bool holding, Vector2 pos,
                                  int exceptPeerId, bool unreliable)
        {
            if (!Host || link == null || !link.Ready)
                return;
            using (var ms = new MemoryStream(24))
            using (var w = new BinaryWriter(ms))
            {
                w.Write(PowerOp);
                w.Write(PowerSubVisual);
                w.Write((byte)Mathf.Clamp(ownerPeerId, 0, 255));
                w.Write((byte)kind);
                w.Write(holding);
                Point(w, pos);
                byte[] pkt = ms.ToArray();
                if (exceptPeerId >= 0)
                    link.SendExcept(exceptPeerId, pkt, unreliable);
                else
                    link.Send(pkt, unreliable);
            }
        }

        void BroadcastPyroBlast(int ownerPeerId, Vector2 origin, Vector2 dir, float range, bool withSound,
                                List<Vector2> hits)
        {
            if (!Host || link == null || !link.Ready)
                return;
            int hitCount = hits != null ? Math.Min(hits.Count, 32) : 0;
            using (var ms = new MemoryStream(32 + hitCount * 8))
            using (var w = new BinaryWriter(ms))
            {
                w.Write(PowerOp);
                w.Write(PowerSubPyroBlast);
                w.Write((byte)Mathf.Clamp(ownerPeerId, 0, 255));
                Point(w, origin);
                Point(w, dir);
                w.Write(Finite(range, 100f));
                w.Write(withSound);
                w.Write((byte)hitCount);
                for (int i = 0; i < hitCount; i++)
                    Point(w, hits[i]);
                link.Send(ms.ToArray(), !withSound);
            }
        }

        void BroadcastLightningBolt(int ownerPeerId, Vector2 origin, Vector2 hitPoint, int seed, byte flashes)
        {
            if (!Host || link == null || !link.Ready)
                return;
            using (var ms = new MemoryStream(32))
            using (var w = new BinaryWriter(ms))
            {
                w.Write(PowerOp);
                w.Write(PowerSubLightningBolt);
                w.Write((byte)Mathf.Clamp(ownerPeerId, 0, 255));
                Point(w, origin);
                Point(w, hitPoint);
                w.Write(seed);
                w.Write(flashes);
                link.Send(ms.ToArray(), false);
            }
        }

        void ReadPower(BinaryReader r)
        {
            byte sub = r.ReadByte();
            if (Host)
            {
                if (sub != PowerSubInput)
                    return;
                int peerId = activePeerId;
                if (peerId <= 0 || peerId >= Link.MaxPlayers)
                    return;
                byte rawKind = r.ReadByte();
                bool holding = r.ReadBoolean();
                Vector2 pos = Point(r);
                if (rawKind > (byte)PowerKind.Lightning)
                    return;
                var kind = (PowerKind)rawKind;

                if (kind != PowerKind.None && !HasPerm(HostPerms.AllowPowers))
                {
                    if (holding)
                        DenyGuest(peerId, "Powers");
                    if (remotePowers.TryGetValue(peerId, out var deniedSlot))
                    {
                        deniedSlot.kind = PowerKind.None;
                        deniedSlot.holding = false;
                        deniedSlot.posInit = false;
                        deniedSlot.boltPosInit = false;
                        UpdateRemotePowerVisuals(deniedSlot);
                    }
                    SendTo(peerId, PowerOp, w =>
                    {
                        w.Write(PowerSubVisual);
                        w.Write((byte)peerId);
                        w.Write((byte)PowerKind.None);
                        w.Write(false);
                        Point(w, pos);
                    });
                    BroadcastPowerVisual(peerId, PowerKind.None, false, pos, peerId, false);
                    return;
                }

                var slot = GetOrCreatePowerSlot(peerId);
                bool edge = slot.kind != kind || slot.holding != holding;
                slot.kind = kind;
                slot.holding = kind != PowerKind.None && holding;
                slot.pos = pos;
                slot.lastSeen = Time.unscaledTime;
                if (!slot.holding)
                {
                    slot.posInit = false;
                    slot.boltPosInit = false;
                    slot.blastSoundAvailable = true;
                }
                UpdateRemotePowerVisuals(slot);
                BroadcastPowerVisual(peerId, slot.kind, slot.holding, slot.pos, peerId, !edge);
                return;
            }

            if (!Guest)
                return;

            if (sub == PowerSubVisual)
            {
                int owner = r.ReadByte();
                byte rawKind = r.ReadByte();
                bool holding = r.ReadBoolean();
                Vector2 pos = Point(r);
                if (owner >= Link.MaxPlayers || rawKind > (byte)PowerKind.Lightning)
                    return;
                if (link != null && owner == link.LocalPeerId)
                {
                    // Host-forced stop when powers are revoked.
                    if (!holding)
                        StopLocalGuestPowerHold();
                    return;
                }
                var slot = GetOrCreatePowerSlot(owner);
                slot.kind = (PowerKind)rawKind;
                slot.holding = slot.kind != PowerKind.None && holding;
                slot.pos = pos;
                slot.lastSeen = Time.unscaledTime;
                UpdateRemotePowerVisuals(slot);
                return;
            }

            if (sub == PowerSubPyroBlast)
            {
                int owner = r.ReadByte();
                Vector2 origin = Point(r);
                Vector2 dir = Point(r);
                float range = Mathf.Clamp(Number(r, 100f), 0f, 100f);
                bool withSound = r.ReadBoolean();
                int hitCount = r.ReadByte();
                if (hitCount > 32)
                    throw new IOException("Invalid pyro hit count");
                var hits = new Vector2[hitCount];
                for (int i = 0; i < hitCount; i++)
                    hits[i] = Point(r);
                if (owner >= Link.MaxPlayers)
                    return;
                var slot = GetOrCreatePowerSlot(owner);
                slot.pos = origin;
                var ent = EnsureRemotePyro(slot);
                if (!ent)
                    return;
                if (withSound)
                {
                    if (CameraShakeBehaviour.main)
                        CameraShakeBehaviour.main.Shake(5f, origin, 0.8f);
                    if (ent.AudioSourceBlast && ent.AudioSourceBlast.clip)
                        ent.AudioSourceBlast.PlayOneShot(ent.AudioSourceBlast.clip);
                }
                if (dir.sqrMagnitude > 0.0001f)
                    EmitPyroCone(ent, origin, dir.normalized, range);
                if (ent.LargePuff)
                {
                    for (int i = 0; i < hitCount; i++)
                        ent.LargePuff.Emit(new ParticleSystem.EmitParams { position = hits[i] }, 1);
                }
                return;
            }

            if (sub == PowerSubLightningBolt)
            {
                int owner = r.ReadByte();
                Vector2 origin = Point(r);
                Vector2 hitPoint = Point(r);
                int seed = r.ReadInt32();
                int flashes = Mathf.Clamp(r.ReadByte(), 1, 6);
                if (owner >= Link.MaxPlayers)
                    return;
                var slot = GetOrCreatePowerSlot(owner);
                slot.pos = origin;
                var ent = EnsureRemoteLightning(slot);
                if (!ent)
                    return;
                ent.gameObject.SetActive(true);
                StartCoroutine(RunLightningBoltVisual(ent, origin, hitPoint, seed, flashes));
            }
        }

        void StopLocalGuestPowerHold()
        {
            StopLocalAoeEffect();
            if (!Global.main || !Global.main.ToolControllerBehaviour)
                return;
            var tool = Global.main.ToolControllerBehaviour.CurrentTool;
            if (tool is PyroPowerTool pyro)
            {
                var ent = pyroEntityField?.GetValue(pyro) as PyroPowerToolEntity;
                if (ent)
                    ent.StopHold();
            }
            else if (tool is LightningTool light)
            {
                var ent = lightningEntityField?.GetValue(light) as LightningToolEntityBehaviour;
                if (ent)
                    ent.StopHold();
            }
        }
    }
}

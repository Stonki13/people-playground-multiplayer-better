using System;
using System.IO;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using HarmonyLib;

namespace PlayLink
{
    public sealed partial class Session
    {
        const byte Shot = 8, Launch = 9, Impact = 10, Damage = 11, Repeat = 12;

        // Sub-kinds for Impact (opcode 10)
        const byte ImpactHitOnly = 0;       // increments impacts++; NO tracer (used when host has tracers OFF or live tracer handles visual)
        const byte ImpactHitWithTracer = 1; // legacy/fallback: increments impacts++ and shows a single short tracer flash
        const byte ImpactTracerStart = 2;   // begins a live host-synced tracer from BulletTracerPool
        const byte ImpactTracerStep = 3;    // updates position/direction/length/speed/visibility of a live tracer
        const byte ImpactTracerEnd = 4;     // stops a live tracer at its final position and returns it to the pool
        const byte ImpactBlasterShot = 5;   // BlasterBehaviour muzzle flash + visual-only bolt
        const byte ImpactLaserTurret = 6;   // LaserTurretBehaviour muzzle flash + visual-only bolt
        const byte ImpactRicochet = 7;      // FirearmBehaviour Prefabs/Ricochet spark prefab

        static GameObject cachedRicochetPrefab;

        const int MaxClientTracers = 192;
        const int MaxClientBolts = 96;
        const float MaxTracerLifetime = 4f;
        const float MaxTracerDistance = 1200f;
        const float MinHitFlashDuration = 0.035f;

        internal int shots, impacts;
        float repeatAt, nextAuto;
        int weaponEpoch;
        int nextTracerId = 1;

        sealed class EmitTracker
        {
            public BallisticsEmitter emitter;
            public Vector2 origin;
            public Vector2 dir;
            public LineRenderer tracer;
            public float width;
            public float maxRange;
            public float dropMul;
            public bool hit;
            public Vector2 hitPos;
        }

        sealed class ClientTracer
        {
            public int id;
            public int gen;
            public int epoch;
            public GameObject go;
            public LineRenderer lr;
            public Vector2 pos;
            public Vector2 dir;
            public float len;
            public float width;
            public float speed;
            public float dropMul;
            public bool visible;
            public bool ended;
            public float elapsedUnscaled;
            public float activeAge;
            public float traveled;
        }

        sealed class ClientBolt
        {
            public int epoch;
            public GameObject go;
            public TrailRenderer trail;
            public Vector2 pos;
            public Vector2 dir;
            public float speed;
            public LayerMask layers;
            public float age;
        }

        readonly Stack<EmitTracker> emitStack = new Stack<EmitTracker>();
        readonly Dictionary<BallisticsEmitter, Component> trackedEmitters =
            new Dictionary<BallisticsEmitter, Component>();
        readonly Dictionary<SkinMaterialHandler, int> skinStatusCache =
            new Dictionary<SkinMaterialHandler, int>();
        readonly Dictionary<GameObject, int> tracerGen = new Dictionary<GameObject, int>();
        readonly Dictionary<int, ClientTracer> clientTracers = new Dictionary<int, ClientTracer>();
        readonly List<ClientBolt> clientBolts = new List<ClientBolt>();
        readonly Dictionary<int, GameObject> missiles = new Dictionary<int, GameObject>();
        // The last snapshot taken before each launch. Those up to it cannot know the projectile.
        readonly Dictionary<int, uint> missileBorn = new Dictionary<int, uint>();
        readonly Dictionary<GameObject, int> missileIds = new Dictionary<GameObject, int>();
        readonly Dictionary<FirearmBehaviour,
                            UnityEngine.Events.UnityAction<BallisticsEmitter.CallbackParams>> hits =
            new Dictionary<FirearmBehaviour,
                           UnityEngine.Events.UnityAction<BallisticsEmitter.CallbackParams>>();

        static bool hasBlasterRandom, hasTurretRandom;
        static UnityEngine.Random.State blasterRandomState, turretRandomState;
        static float turretLastShotBefore;

        static readonly System.Reflection.FieldInfo
            gunFlashField = AccessTools.Field(typeof(FirearmBehaviour), "flash"),
            gunMuzzleField = AccessTools.Field(typeof(FirearmBehaviour), "muzzleTransform"),
            gunCasingField = AccessTools.Field(typeof(FirearmBehaviour), "bulletCasing"),
            emitterTracersField = AccessTools.Field(typeof(BallisticsEmitter), "tracers"),
            turretLastShotField = AccessTools.Field(typeof(LaserTurretBehaviour), "lastTimeShot");

        void PatchWeapons(Harmony patch)
        {
            // Block replica FirearmBehaviour.Use/Fire in addition to Session.cs's Shoot/ShootContinuous
            // so DelayedShot trigger coroutines and direct Fire() calls cannot run on replicas.
            PatchIfFound(patch, AccessTools.Method(typeof(FirearmBehaviour), "Use",
                                                   new[] { typeof(ActivationPropagation) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(HostDecidesWeapon)));
            PatchIfFound(patch, AccessTools.Method(typeof(FirearmBehaviour), "Fire"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(HostDecidesWeapon)));
            PatchIfFound(patch, AccessTools.Method(typeof(FirearmBehaviour), "OnRicochet",
                                                   new[] { typeof(BallisticsEmitter.CallbackParams) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeFirearmRicochet)));

            patch.Patch(AccessTools.Method(typeof(BallisticsEmitter), "Emit",
                                           new[] { typeof(Vector2), typeof(Vector2) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeforeBallisticEmit)),
                        postfix: new HarmonyMethod(typeof(Session), nameof(AfterBallisticEmit)),
                        finalizer: new HarmonyMethod(typeof(Session), nameof(FinalizeBallisticEmit)));
            var createTracer = AccessTools.Method(typeof(BallisticsEmitter), "CreateTracer",
                                                  new[] { typeof(Vector2), typeof(Vector2) });
            if (createTracer != null)
                patch.Patch(createTracer,
                            postfix: new HarmonyMethod(typeof(Session), nameof(AfterCreateTracer)));

            PatchIfFound(patch, AccessTools.Method(typeof(MachineGunBehaviour), "Shoot"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeMachineGunShoot)),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterMachineGunShoot)));
            PatchIfFound(patch, AccessTools.Method(typeof(MachineGunBehaviour), "OnEntry"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeMgEntry)));
            PatchIfFound(patch, AccessTools.Method(typeof(MachineGunBehaviour), "OnExit"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeMgExit)));
            PatchIfFound(patch, AccessTools.Method(typeof(MachineGunBehaviour), "OnRicochet"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeMgRicochet)));

            // Blaster & LaserTurret: block local replica shots and mirror visual muzzle + bolt.
            PatchIfFound(patch, AccessTools.Method(typeof(BlasterBehaviour), "Shoot"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeBlasterShoot)),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterBlasterShoot)));
            PatchIfFound(patch, AccessTools.Method(typeof(BlasterboltBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeBlasterBoltUpdate)));
            PatchIfFound(patch, AccessTools.Method(typeof(LaserTurretBehaviour), "Shoot"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeLaserTurretShoot)),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterLaserTurretShoot)));

            // Prevent all other ranged/beam weapons from firing phantom shots on replicas.
            PatchIfFound(patch, AccessTools.Method(typeof(RailgunBehaviour), "Shoot"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(HostDecidesWeapon)));
            PatchIfFound(patch, AccessTools.Method(typeof(BeamCannonBehaviour), "Shoot"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(HostDecidesWeapon)));
            PatchIfFound(patch, AccessTools.Method(typeof(BeamRepeaterBehaviour), "Shoot"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(HostDecidesWeapon)));
            PatchIfFound(patch, AccessTools.Method(typeof(BeamRepeaterBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(HostDecidesWeapon)));
            PatchIfFound(patch, AccessTools.Method(typeof(BeamformerBehaviour), "Shoot"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(HostDecidesWeapon)));
            PatchIfFound(patch, AccessTools.Method(typeof(RayCannonBehaviour), "Shoot"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(HostDecidesWeapon)));
            PatchIfFound(patch, AccessTools.Method(typeof(AcceleratorGunBehaviour), "ShootLowPower"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(HostDecidesWeapon)));
            PatchIfFound(patch, AccessTools.Method(typeof(AcceleratorGunBehaviour), "ShootFullPower"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(HostDecidesWeapon)));
            PatchIfFound(patch, AccessTools.Method(typeof(GenericScifiWeapon40Behaviour), "Fire"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(HostDecidesWeapon)));
        }

        static bool HostDecidesWeapon() => HostDecides();

        static bool BeforeMachineGunShoot() => HostDecides();

        static bool BeforeFirearmRicochet(BallisticsEmitter.CallbackParams __0)
        {
            if (IsReplica)
                return false;
            if (Online && Main.Host && Main.started && Main.FxBudget())
            {
                Vector2 pos = __0.Position;
                float stamp = Finite(Time.unscaledTime, 1e9f);
                Main.Send(Impact, w =>
                                  {
                                      w.Write(stamp);
                                      w.Write(ImpactRicochet);
                                      Point(w, pos);
                                  });
            }
            return true;
        }

        static bool BeforeBlasterBoltUpdate() => !IsReplica;

        static bool BeforeBlasterShoot(BlasterBehaviour __instance)
        {
            if (!HostDecides())
                return false;
            hasBlasterRandom = false;
            if (Online && Main.Host && !Main.applying && __instance && __instance.enabled)
            {
                blasterRandomState = UnityEngine.Random.state;
                hasBlasterRandom = true;
            }
            return true;
        }

        static void AfterBlasterShoot(BlasterBehaviour __instance)
        {
            bool hadState = hasBlasterRandom;
            hasBlasterRandom = false;
            if (!Online || !Main.Host || Main.applying || !__instance || !__instance.enabled || !__instance.Bolt)
                return;
            if (!Main.TryLocateChildComponent(__instance, out int id, out int index))
                return;
            Vector2 pos = __instance.BarrelPosition;
            Vector2 dir = __instance.BarrelDirection;
            if (hadState)
            {
                var saved = UnityEngine.Random.state;
                UnityEngine.Random.state = blasterRandomState;
                dir += __instance.InaccuracyMultiplier * UnityEngine.Random.insideUnitCircle;
                UnityEngine.Random.state = saved;
            }
            if (dir.sqrMagnitude <= 1e-6f)
                dir = Vector2.right;
            else
                dir.Normalize();
            var boltComp = __instance.Bolt.GetComponent<BlasterboltBehaviour>();
            float speed = boltComp ? Mathf.Clamp(boltComp.Speed, 1f, 1000f) : 80f;
            float shake = Mathf.Clamp(0.5f * __instance.ScreenShakeMultiplier, 0f, 20f);
            float stamp = Finite(Time.unscaledTime, 1e9f);
            Main.Send(Impact, w =>
                              {
                                  w.Write(stamp);
                                  w.Write(ImpactBlasterShot);
                                  w.Write(id);
                                  w.Write(index);
                                  Point(w, pos);
                                  Point(w, dir);
                                  w.Write(speed);
                                  w.Write(shake);
                              });
        }

        static bool BeforeLaserTurretShoot(LaserTurretBehaviour __instance)
        {
            if (!HostDecides())
                return false;
            hasTurretRandom = false;
            if (Online && Main.Host && !Main.applying && __instance && turretLastShotField != null)
            {
                turretLastShotBefore = (float)turretLastShotField.GetValue(__instance);
                turretRandomState = UnityEngine.Random.state;
                hasTurretRandom = true;
            }
            return true;
        }

        static void AfterLaserTurretShoot(LaserTurretBehaviour __instance)
        {
            bool hadState = hasTurretRandom;
            hasTurretRandom = false;
            if (!Online || !Main.Host || Main.applying || !__instance || !__instance.projectile ||
                turretLastShotField == null)
                return;
            float after = (float)turretLastShotField.GetValue(__instance);
            if (!hadState || Mathf.Approximately(after, turretLastShotBefore))
                return;
            if (!Main.TryLocateChildComponent(__instance, out int id, out int index))
                return;
            Vector2 pos = __instance.BarrelPosition;
            Vector2 dir = __instance.BarrelDirection;
            var saved = UnityEngine.Random.state;
            UnityEngine.Random.state = turretRandomState;
            dir += UnityEngine.Random.insideUnitCircle * __instance.inaccuracy;
            UnityEngine.Random.state = saved;
            if (dir.sqrMagnitude <= 1e-6f)
                dir = Vector2.right;
            else
                dir.Normalize();
            float stamp = Finite(Time.unscaledTime, 1e9f);
            Main.Send(Impact, w =>
                              {
                                  w.Write(stamp);
                                  w.Write(ImpactLaserTurret);
                                  w.Write(id);
                                  w.Write(index);
                                  Point(w, pos);
                                  Point(w, dir);
                              });
        }

        static bool BeforeMgEntry(MachineGunBehaviour __instance, BallisticsEmitter.CallbackParams __0)
        {
            if (IsReplica)
                return false;
            if (Online && Main.Host && __instance)
            {
                if (Main.FxBudget() && Main.TryLocateChildComponent(__instance, out int id, out int index))
                    Main.EmitMgImpact(id, index, 0, __0.Position, __0.Direction);
                var emitter = __instance.BallisticsEmitter;
                Vector2 from = __instance.BarrelPosition;
                if (Main.emitStack.Count > 0 && emitter != null && Main.emitStack.Peek().emitter == emitter)
                {
                    var tracker = Main.emitStack.Peek();
                    tracker.hit = true;
                    tracker.hitPos = __0.Position;
                    from = tracker.origin;
                }
                float width = emitter != null ? Mathf.Clamp(emitter.TracerWidth, 0.004f, 1f) : 0.1f;
                Main.impacts++;
                Main.SendImpactHitOnly(from, __0.Position, width);
            }
            return true;
        }

        static bool BeforeMgExit(MachineGunBehaviour __instance, BallisticsEmitter.CallbackParams __0)
        {
            if (IsReplica)
                return false;
            if (Online && Main.Host && __instance && Main.FxBudget() &&
                Main.TryLocateChildComponent(__instance, out int id, out int index))
                Main.EmitMgImpact(id, index, 1, __0.Position, __0.Direction);
            return true;
        }

        static bool BeforeMgRicochet(MachineGunBehaviour __instance, BallisticsEmitter.CallbackParams __0)
        {
            if (IsReplica)
                return false;
            if (Online && Main.Host && __instance && Main.FxBudget() &&
                Main.TryLocateChildComponent(__instance, out int id, out int index))
                Main.EmitMgImpact(id, index, 2, __0.Position, __0.Direction);
            return true;
        }

        void EmitMgImpact(int id, int index, byte sub, Vector2 pos, Vector2 dir)
        {
            Send(DebrisFx, w =>
                           {
                               w.Write(Finite(Time.unscaledTime, 1e9f));
                               w.Write((byte)22);
                               w.Write(id);
                               w.Write(index);
                               w.Write(sub);
                               Point(w, pos);
                               Point(w, dir);
                           });
        }

        static void AfterMachineGunShoot(MachineGunBehaviour __instance)
        {
            if (!Online || !Main.Host || Main.applying || !__instance)
                return;
            if (!Main.TryLocateChildComponent(__instance, out int id, out int index))
                return;
            Vector2 pos = __instance.BarrelPosition;
            float shake = __instance.ShockwaveIntensity;
            Main.Send(Damage, w =>
                              {
                                  w.Write(id);
                                  w.Write(-1 - index); // sentinel: MachineGunBehaviour muzzle flash
                                  Point(w, pos);
                                  w.Write(Finite(shake, 100f));
                              });
        }

        void SendImpactHitOnly(Vector2 from, Vector2 to, float width)
        {
            Send(Impact, w =>
                         {
                             w.Write(Finite(Time.unscaledTime, 1e9f));
                             w.Write(ImpactHitOnly);
                             Point(w, from);
                             Point(w, to);
                             w.Write(Finite(width, 2f));
                         });
        }

        void SendTracerStart(int id, Vector2 pos, Vector2 dir, float len, float width, float speed,
                             float dropMul, bool visible)
        {
            Send(Impact, w =>
                         {
                             w.Write(Finite(Time.unscaledTime, 1e9f));
                             w.Write(ImpactTracerStart);
                             w.Write(id);
                             Point(w, pos);
                             Point(w, dir);
                             w.Write(Finite(Mathf.Clamp(len, 0f, 1000f), 1000f));
                             w.Write(Finite(Mathf.Clamp(width, 0.004f, 1f), 2f));
                             w.Write(Finite(Mathf.Clamp(speed, 0f, 5000f), 5000f));
                             w.Write(Finite(Mathf.Clamp(dropMul, 0f, 10f), 10f));
                             w.Write(visible);
                         });
        }

        void SendTracerStep(int id, Vector2 pos, Vector2 dir, float len, float speed, bool visible)
        {
            Send(Impact, w =>
                         {
                             w.Write(Finite(Time.unscaledTime, 1e9f));
                             w.Write(ImpactTracerStep);
                             w.Write(id);
                             Point(w, pos);
                             Point(w, dir);
                             w.Write(Finite(Mathf.Clamp(len, 0f, 1000f), 1000f));
                             w.Write(Finite(Mathf.Clamp(speed, 0f, 5000f), 5000f));
                             w.Write(visible);
                         });
        }

        void SendTracerEnd(int id, Vector2 pos, Vector2 dir, float len)
        {
            Send(Impact, w =>
                         {
                             w.Write(Finite(Time.unscaledTime, 1e9f));
                             w.Write(ImpactTracerEnd);
                             w.Write(id);
                             Point(w, pos);
                             Point(w, dir);
                             w.Write(Finite(Mathf.Clamp(len, 0f, 1000f), 1000f));
                         });
        }

        static bool BeforeBallisticEmit(BallisticsEmitter __instance, Vector2 __0, Vector2 __1)
        {
            if (!HostDecides())
                return false;
            if (Online && Main.Host && !Main.applying && __instance != null &&
                Main.trackedEmitters.ContainsKey(__instance))
            {
                Vector2 dir = __1.sqrMagnitude > 1e-6f ? __1.normalized : Vector2.right;
                Main.emitStack.Push(new EmitTracker
                {
                    emitter = __instance,
                    origin = __0,
                    dir = dir,
                    width = Mathf.Clamp(__instance.TracerWidth, 0.004f, 1f),
                    maxRange = Mathf.Max(0.1f, __instance.MaxRange),
                    dropMul = Mathf.Clamp(__instance.BulletDropMultiplier, 0f, 10f)
                });
            }
            return true;
        }

        static void AfterCreateTracer(BallisticsEmitter __instance, LineRenderer __result)
        {
            if (!Online || !Main.Host || !__result || Main.emitStack.Count == 0)
                return;
            var tracker = Main.emitStack.Peek();
            if (tracker.emitter == __instance)
                tracker.tracer = __result;
        }

        static void AfterBallisticEmit(BallisticsEmitter __instance)
        {
            if (!Main || Main.emitStack.Count == 0)
                return;
            if (Main.emitStack.Peek().emitter != __instance)
                return;
            var tracker = Main.emitStack.Pop();
            if (!Online || !Main.Host || Main.applying || !tracker.tracer)
                return;
            if (!Main.IsTracerOwnedBy(tracker.emitter, tracker.tracer))
                return;
            Main.StartCoroutine(Main.TrackRealTracer(tracker));
        }

        static void FinalizeBallisticEmit(BallisticsEmitter __instance)
        {
            if (Main && Main.emitStack.Count > 0 && Main.emitStack.Peek().emitter == __instance)
                Main.emitStack.Pop();
        }

        bool IsTracerOwnedBy(BallisticsEmitter emitter, LineRenderer lr)
        {
            if (!lr || !lr.gameObject.activeInHierarchy || emitter == null)
                return false;
            var activeTracers = emitterTracersField?.GetValue(emitter) as HashSet<LineRenderer>;
            return activeTracers != null && activeTracers.Contains(lr);
        }

        // Follows the host's actual BallisticsEmitter LineRenderer across its entire flight
        // (full map travel, bullet drop, penetration hide/reappear, ricochets, and final impact).
        IEnumerator TrackRealTracer(EmitTracker tracker)
        {
            var session = link;
            int epoch = weaponEpoch;
            var emitter = tracker.emitter;
            var lr = tracker.tracer;
            if (!IsTracerOwnedBy(emitter, lr))
                yield break;

            int tracerId = nextTracerId++;
            if (nextTracerId == int.MaxValue)
                nextTracerId = 1;

            bool lastVisible = lr.enabled;
            Vector2 lastPos = lastVisible ? (Vector2)lr.transform.position : tracker.origin;
            Vector2 lastDir = lastVisible && ((Vector2)lr.transform.right).sqrMagnitude > 1e-6f
                ? ((Vector2)lr.transform.right).normalized
                : tracker.dir;
            float lastLen = lastVisible ? Mathf.Clamp(lr.GetPosition(1).magnitude, 0f, 1000f) : 0f;
            float lastSpeed = tracker.hit ? 0f : tracker.maxRange * 60f;
            bool speedMeasured = tracker.hit;

            Vector2 estPos = lastPos;
            Vector2 estDir = lastDir;
            float estSpeed = lastSpeed;
            float lastSentAt = Time.unscaledTime;
            float activeAge = 0f;
            float unscaledAge = 0f;
            float lastFrameAt = Time.time;

            SendTracerStart(tracerId, lastPos, lastDir, lastLen, tracker.width, lastSpeed,
                            tracker.dropMul, lastVisible);

            while (link == session && epoch == weaponEpoch && Host && started &&
                   activeAge < MaxTracerLifetime && unscaledAge < 60f)
            {
                float stepStartUnscaled = Time.unscaledTime;
                yield return null;
                if (link != session || epoch != weaponEpoch || !Host || !started)
                    yield break;
                if (!IsTracerOwnedBy(emitter, lr))
                    break;

                bool paused = Global.main && Global.main.Paused;
                float nowTime = Time.time;
                float dt = paused ? 0f : Mathf.Max(0f, nowTime - lastFrameAt);
                lastFrameAt = nowTime;
                activeAge += dt;
                unscaledAge += Mathf.Max(0f, Time.unscaledTime - stepStartUnscaled);

                if (dt > 0f && estSpeed > 0f)
                {
                    estPos += estDir * (estSpeed * dt);
                    if (tracker.dropMul > 0f)
                        estDir = Vector2.Lerp(estDir, Vector2.down,
                                              (1f - Mathf.Pow(0.999f, dt * 60f)) * tracker.dropMul * 0.7f)
                                     .normalized;
                }

                bool visible = lr.enabled;
                Vector2 pos = visible ? (Vector2)lr.transform.position : lastPos;
                Vector2 dir = visible && ((Vector2)lr.transform.right).sqrMagnitude > 1e-6f
                    ? ((Vector2)lr.transform.right).normalized
                    : lastDir;
                float len = visible ? Mathf.Clamp(lr.GetPosition(1).magnitude, 0f, 1000f) : 0f;

                float moved = (pos - lastPos).magnitude;
                float measuredSpeed = dt > 1e-4f ? moved / dt : lastSpeed;

                bool visChanged = visible != lastVisible;
                bool dirChanged = visible && Vector2.Angle(dir, lastDir) > 2f;
                bool speedChanged = visible && !speedMeasured && dt > 1e-4f && moved > 0.05f &&
                                    Mathf.Abs(measuredSpeed - estSpeed) > Mathf.Max(10f, estSpeed * 0.25f);
                bool drifted = visible && (pos - estPos).sqrMagnitude > 6.25f; // > 2.5 units off
                bool resumed = visible && lastSpeed <= 0.01f && moved > 0.05f;
                bool heartbeat = visible && !paused && Time.unscaledTime - lastSentAt >= 0.1f &&
                                 (moved > 0.05f || Mathf.Abs(len - lastLen) > 0.5f);

                if (visChanged || dirChanged || resumed || speedChanged || drifted ||
                    (heartbeat && FxBudget()))
                {
                    float sendSpeed = visible ? (moved > 0.05f && dt > 1e-4f ? measuredSpeed : estSpeed) : 0f;
                    if (moved > 0.05f && dt > 1e-4f)
                        speedMeasured = true;
                    SendTracerStep(tracerId, pos, dir, len, sendSpeed, visible);
                    estPos = pos;
                    estDir = dir;
                    estSpeed = sendSpeed;
                    lastSentAt = Time.unscaledTime;
                }

                lastVisible = visible;
                lastPos = pos;
                lastDir = dir;
                lastLen = len;
                lastSpeed = estSpeed;
            }

            if (link == session && epoch == weaponEpoch && Host && started)
                SendTracerEnd(tracerId, lastPos, lastDir, lastLen);
        }

        void ClearWeapons()
        {
            weaponEpoch++;
            emitStack.Clear();
            trackedEmitters.Clear();
            skinStatusCache.Clear();
            hasBlasterRandom = false;
            hasTurretRandom = false;
            foreach (var t in clientTracers.Values)
            {
                if (t.go && BulletTracerPool.Instance)
                    BulletTracerPool.Instance.Return(t.go);
            }
            clientTracers.Clear();
            tracerGen.Clear();
            for (int i = 0; i < clientBolts.Count; i++)
            {
                if (clientBolts[i].go)
                    Destroy(clientBolts[i].go);
            }
            clientBolts.Clear();
        }

        static void Fired(FirearmBehaviour __instance)
        {
            if (!Main || !Main.Host || !Main.started || !__instance || !__instance.enabled ||
                __instance.BallisticsEmitter == null || __instance.BulletsPerShot <= 0)
                return;
            foreach (var pair in Main.items)
            {
                int index = Array.IndexOf(pair.Value.guns, __instance);
                if (index < 0)
                    continue;
                Main.shots++;
                Main.Send(Shot, w =>
                                {
                                    w.Write(Time.unscaledTime);
                                    w.Write(pair.Key);
                                    w.Write(index);
                                    Point(w, __instance.BarrelPosition);
                                    Point(w, __instance.BarrelDirection);
                                });
                break;
            }
        }

        void Arm(Item x)
        {
            x.guns = x.root.GetComponentsInChildren<FirearmBehaviour>(true);
            x.launchers = x.root.GetComponentsInChildren<ProjectileLauncherBehaviour>(true);
            if (Host)
                foreach (var launcher in x.launchers)
                    launcher.OnLaunch += Launched;
        }

        void WatchGuns()
        {
            foreach (var pair in items)
            {
                foreach (var gun in pair.Value.guns)
                {
                    if (!gun || gun.BallisticsEmitter == null || hits.ContainsKey(gun))
                        continue;
                    var emitter = gun.BallisticsEmitter;
                    trackedEmitters[emitter] = gun;
                    UnityEngine.Events.UnityAction<BallisticsEmitter.CallbackParams> hit = p =>
                    {
                        if (!Host || !started || !gun)
                            return;
                        Vector2 from = gun.BarrelPosition;
                        if (emitStack.Count > 0 && emitStack.Peek().emitter == emitter)
                        {
                            var tracker = emitStack.Peek();
                            tracker.hit = true;
                            tracker.hitPos = p.Position;
                            from = tracker.origin;
                        }
                        impacts++;
                        float width = Mathf.Clamp(emitter.TracerWidth, 0.004f, 1f);
                        SendImpactHitOnly(from, p.Position, width);
                    };
                    emitter.BulletEntryEvent.AddListener(hit);
                    hits[gun] = hit;
                }

                if (pair.Value.root)
                {
                    var mgs = pair.Value.root.GetComponentsInChildren<MachineGunBehaviour>(true);
                    for (int i = 0; i < mgs.Length; i++)
                    {
                        var mg = mgs[i];
                        if (mg && mg.BallisticsEmitter != null && !trackedEmitters.ContainsKey(mg.BallisticsEmitter))
                            trackedEmitters[mg.BallisticsEmitter] = mg;
                    }
                }
            }
        }

        void Disarm(Item x)
        {
            foreach (var launcher in x.launchers)
                if (launcher)
                    launcher.OnLaunch -= Launched;
            foreach (var gun in x.guns)
                if (hits.TryGetValue(gun, out var hit))
                {
                    if (gun && gun.BallisticsEmitter != null)
                    {
                        gun.BallisticsEmitter.BulletEntryEvent.RemoveListener(hit);
                        trackedEmitters.Remove(gun.BallisticsEmitter);
                    }
                    hits.Remove(gun);
                }
            if (x.root)
            {
                var mgs = x.root.GetComponentsInChildren<MachineGunBehaviour>(true);
                for (int i = 0; i < mgs.Length; i++)
                {
                    if (mgs[i] && mgs[i].BallisticsEmitter != null)
                        trackedEmitters.Remove(mgs[i].BallisticsEmitter);
                }
            }
        }

        void Launched(object source, GameObject missile)
        {
            if (!Host || !started || !missile || missiles.Count >= 128)
                return;
            foreach (var pair in items)
            {
                int idx = Array.IndexOf(pair.Value.launchers, source as ProjectileLauncherBehaviour);
                if (idx < 0)
                    continue;
                int id = ++serial;
                missiles[id] = missile;
                missileIds[missile] = id;
                Send(Launch, w =>
                             {
                                 w.Write(pair.Key);
                                 w.Write(idx);
                                 w.Write(id);
                                 Point(w, missile.transform.position);
                                 w.Write(snapshotSeq);
                             });
                break;
            }
        }

        bool TryLocateMissile(GameObject root, out int missileId)
        {
            if (root && missileIds.TryGetValue(root, out missileId))
                return true;
            missileId = 0;
            return false;
        }

        static void DetachMissileTrails(GameObject go)
        {
            if (!go)
                return;
            var systems = go.GetComponentsInChildren<ParticleSystem>(false);
            for (int i = 0; i < systems.Length; i++)
            {
                var ps = systems[i];
                if (!ps || (!ps.isPlaying && !ps.isEmitting && ps.particleCount == 0))
                    continue;
                ps.transform.SetParent(null, true);
                ps.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                var del = ps.gameObject.GetComponent<DeleteAfterTime>() ?? ps.gameObject.AddComponent<DeleteAfterTime>();
                del.Life = 5f;
            }
        }

        void WriteMissiles(BinaryWriter w)
        {
            foreach (int id in missiles.Where(p => !p.Value).Select(p => p.Key).ToArray())
                missiles.Remove(id);
            foreach (var k in missileIds.Where(p => !p.Key).Select(p => p.Key).ToArray())
                missileIds.Remove(k);
            w.Write(missiles.Count);
            foreach (var pair in missiles)
            {
                w.Write(pair.Key);
                Point(w, pair.Value.transform.position);
                w.Write(Finite(pair.Value.transform.eulerAngles.z, 360f));
            }
        }

        void ReadMissiles(BinaryReader r, Frame frame, uint seq)
        {
            var remaining = new HashSet<int>(missiles.Keys);
            int n = r.ReadInt32();
            if (n < 0 || n > 128)
                throw new IOException();
            for (int i = 0; i < n; i++)
            {
                int id = r.ReadInt32();
                Vector2 p = Point(r);
                float a = Number(r);
                remaining.Remove(id);
                frame.missiles[id] = new Vector3(p.x, p.y, a);
            }
            foreach (int id in remaining)
            {
                if (missileBorn.TryGetValue(id, out uint born) && !Link.Newer(seq, born))
                    continue;
                missileBorn.Remove(id);
                var gone = missiles[id];
                DetachMissileTrails(gone);
                Destroy(gone);
                missiles.Remove(id);
            }
        }

        static void ApplyTracerTransform(LineRenderer lr, Vector2 pos, Vector2 dir, float len, float width,
                                         bool visible)
        {
            if (!lr)
                return;
            if (dir.sqrMagnitude <= 1e-6f)
                dir = Vector2.right;
            else
                dir.Normalize();
            lr.positionCount = 2;
            lr.SetPosition(0, Vector3.zero);
            lr.SetPosition(1, Vector3.right * Mathf.Max(0f, len));
            lr.widthMultiplier = Mathf.Clamp(width, 0.004f, 1f);
            lr.transform.position = pos;
            lr.transform.right = dir;
            lr.enabled = visible;
        }

        void StartClientTracer(int id, Vector2 pos, Vector2 dir, float len, float width, float speed,
                               float dropMul, bool visible)
        {
            if (!BulletTracerPool.Instance)
                return;
            if (clientTracers.TryGetValue(id, out var existing))
                ReturnClientTracer(existing);
            if (clientTracers.Count >= MaxClientTracers)
                return;
            var go = BulletTracerPool.Instance.Request(pos);
            if (!go)
                return;
            var lr = go.GetComponent<LineRenderer>();
            if (!lr)
            {
                BulletTracerPool.Instance.Return(go);
                return;
            }
            int gen = tracerGen.TryGetValue(go, out int cur) ? cur + 1 : 1;
            tracerGen[go] = gen;
            if (dir.sqrMagnitude <= 1e-6f)
                dir = Vector2.right;
            else
                dir.Normalize();
            ApplyTracerTransform(lr, pos, dir, len, width, visible);
            var ct = new ClientTracer
            {
                id = id,
                gen = gen,
                epoch = weaponEpoch,
                go = go,
                lr = lr,
                pos = pos,
                dir = dir,
                len = len,
                width = width,
                speed = speed,
                dropMul = dropMul,
                visible = visible
            };
            clientTracers[id] = ct;
            StartCoroutine(AnimateClientTracer(ct));
        }

        void StepClientTracer(int id, Vector2 pos, Vector2 dir, float len, float speed, bool visible)
        {
            if (!clientTracers.TryGetValue(id, out var ct) || ct.ended)
                return;
            if (dir.sqrMagnitude <= 1e-6f)
                dir = ct.dir;
            else
                dir.Normalize();
            ct.pos = pos;
            ct.dir = dir;
            ct.len = len;
            ct.speed = speed;
            ct.visible = visible;
            ApplyTracerTransform(ct.lr, ct.pos, ct.dir, ct.len, ct.width, ct.visible);
        }

        void EndClientTracer(int id, Vector2 pos, Vector2 dir, float len)
        {
            if (!clientTracers.TryGetValue(id, out var ct))
                return;
            ct.ended = true;
            ct.speed = 0f;
            if (dir.sqrMagnitude > 1e-6f)
                ct.dir = dir.normalized;
            ct.pos = pos;
            ct.len = len;
            if (ct.visible && ct.len > 0.01f && ct.elapsedUnscaled < MinHitFlashDuration)
            {
                ApplyTracerTransform(ct.lr, ct.pos, ct.dir, ct.len, ct.width, true);
            }
            else
            {
                ReturnClientTracer(ct);
            }
        }

        void ReturnClientTracer(ClientTracer ct)
        {
            if (clientTracers.TryGetValue(ct.id, out var cur) && cur == ct)
                clientTracers.Remove(ct.id);
            ct.ended = true;
            if (ct.go && BulletTracerPool.Instance &&
                tracerGen.TryGetValue(ct.go, out int gen) && gen == ct.gen)
            {
                if (ct.lr)
                    ct.lr.enabled = false;
                BulletTracerPool.Instance.Return(ct.go);
            }
        }

        IEnumerator AnimateClientTracer(ClientTracer ct)
        {
            while (ct.epoch == weaponEpoch && ct.go && ct.lr && ct.go.activeSelf &&
                   tracerGen.TryGetValue(ct.go, out int curGen) && curGen == ct.gen)
            {
                yield return null;
                if (ct.epoch != weaponEpoch || !ct.go || !ct.lr ||
                    !tracerGen.TryGetValue(ct.go, out curGen) || curGen != ct.gen)
                    yield break;

                ct.elapsedUnscaled += Time.unscaledDeltaTime;
                if (ct.ended)
                {
                    if (!ct.visible || ct.len <= 0.01f || ct.elapsedUnscaled >= MinHitFlashDuration)
                        break;
                    continue;
                }
                bool paused = Global.main && Global.main.Paused;
                float dt = paused ? 0f : Time.deltaTime;
                ct.activeAge += dt;
                if (ct.activeAge >= MaxTracerLifetime || ct.elapsedUnscaled >= 60f ||
                    ct.traveled >= MaxTracerDistance)
                    break;
                if (dt > 0f && ct.speed > 0f)
                {
                    float step = ct.speed * dt;
                    ct.pos += ct.dir * step;
                    ct.traveled += step;
                    if (ct.dropMul > 0f)
                        ct.dir = Vector2.Lerp(ct.dir, Vector2.down,
                                              (1f - Mathf.Pow(0.999f, dt * 60f)) * ct.dropMul * 0.7f)
                                     .normalized;
                    ApplyTracerTransform(ct.lr, ct.pos, ct.dir, ct.len, ct.width, ct.visible);
                }
            }
            if (ct.epoch == weaponEpoch)
                ReturnClientTracer(ct);
        }

        void SpawnRealTracer(Vector2 from, Vector2 to, float width, bool isHit)
        {
            if (!BulletTracerPool.Instance)
                return;
            Vector2 delta = to - from;
            float dist = delta.magnitude;
            if (dist <= 0.001f)
                return;
            var go = BulletTracerPool.Instance.Request(from);
            if (!go)
                return;
            var tracer = go.GetComponent<LineRenderer>();
            if (!tracer)
            {
                BulletTracerPool.Instance.Return(go);
                return;
            }
            Vector2 dir = delta / dist;
            int gen = tracerGen.TryGetValue(go, out int cur) ? cur + 1 : 1;
            tracerGen[go] = gen;
            ApplyTracerTransform(tracer, from, dir, dist, width, true);
            StartCoroutine(ReturnTracerAfter(go, gen, 0.045f));
        }

        IEnumerator ReturnTracerAfter(GameObject go, int gen, float delay)
        {
            yield return new WaitForSecondsRealtime(delay);
            if (go && BulletTracerPool.Instance && tracerGen.TryGetValue(go, out int cur) && cur == gen)
                BulletTracerPool.Instance.Return(go);
        }

        void SpawnClientBolt(GameObject prefab, Vector2 pos, Vector2 dir, float speed)
        {
            if (!prefab || clientBolts.Count >= MaxClientBolts)
                return;
            if (dir.sqrMagnitude <= 1e-6f)
                dir = Vector2.right;
            else
                dir.Normalize();
            var go = Instantiate(prefab, (Vector3)pos, Quaternion.identity);
            go.transform.right = dir;
            LayerMask layers = LayerMask.GetMask("Bounds", "Objects", "CollidingDebris");
            TrailRenderer trail = null;
            var bb = go.GetComponent<BlasterboltBehaviour>();
            if (bb)
            {
                speed = Mathf.Clamp(bb.Speed, 1f, 1000f);
                layers = bb.layers;
                trail = bb.Trail;
                bb.enabled = false;
                Destroy(bb);
            }
            else
            {
                trail = go.GetComponentInChildren<TrailRenderer>();
            }
            var bolt = new ClientBolt
            {
                epoch = weaponEpoch,
                go = go,
                trail = trail,
                pos = pos,
                dir = dir,
                speed = Mathf.Clamp(speed, 1f, 1000f),
                layers = layers
            };
            clientBolts.Add(bolt);
            StartCoroutine(AnimateClientBolt(bolt));
        }

        IEnumerator AnimateClientBolt(ClientBolt bolt)
        {
            bool closing = false;
            while (bolt.epoch == weaponEpoch && bolt.go)
            {
                yield return null;
                if (bolt.epoch != weaponEpoch || !bolt.go)
                    yield break;
                if (Global.main && Global.main.Paused)
                    continue;
                bolt.age += Time.deltaTime;
                if (bolt.age >= 3f)
                    break;
                if (closing)
                {
                    if (bolt.trail)
                        bolt.trail.autodestruct = true;
                    else
                        break;
                    continue;
                }
                float step = bolt.speed * Time.deltaTime;
                Utils.LaserHit lh = Utils.MaterialAwareRaycast(dir: bolt.dir, origin: bolt.pos,
                                                               maxDistance: step, layers: bolt.layers);
                if (lh.hit.HasValue)
                {
                    RaycastHit2D hit = lh.hit.Value;
                    var phys = lh.physicalBehaviour;
                    bool energy = Global.main && Global.main.EnergyLayers.HasLayer(hit.collider.gameObject.layer);
                    if ((phys && phys.ReflectsLasers) || energy)
                    {
                        bolt.dir = Vector2.Reflect(bolt.dir, hit.normal).normalized;
                        bolt.pos = hit.point;
                        bolt.go.transform.position = bolt.pos;
                        bolt.go.transform.right = bolt.dir;
                    }
                    else
                    {
                        bolt.pos = hit.point;
                        bolt.go.transform.position = bolt.pos;
                        closing = true;
                    }
                }
                else
                {
                    bolt.pos += bolt.dir * step;
                    bolt.go.transform.position = bolt.pos;
                }
            }
            clientBolts.Remove(bolt);
            if (bolt.go)
                Destroy(bolt.go);
        }

        void Weapon(byte op, BinaryReader r)
        {
            if (op == Impact)
            {
                float stamp = Number(r, 1e9f);
                byte kind = r.ReadByte();
                if (kind == ImpactHitOnly)
                {
                    Point(r); // from
                    Point(r); // to
                    Number(r, 2f); // width
                    impacts++;
                    return;
                }
                if (kind == ImpactHitWithTracer)
                {
                    var from = Point(r);
                    var to = Point(r);
                    float width = Number(r, 2f);
                    impacts++;
                    QueueFx(stamp, () => SpawnRealTracer(from, to, width, true));
                    return;
                }
                if (kind == ImpactTracerStart)
                {
                    int tid = r.ReadInt32();
                    var fxPos = Point(r);
                    var dir = Point(r);
                    float len = Number(r, 1000f);
                    float width = Number(r, 2f);
                    float speed = Number(r, 5000f);
                    float dropMul = Number(r, 10f);
                    bool visible = r.ReadBoolean();
                    QueueFx(stamp, () => StartClientTracer(tid, fxPos, dir, len, width, speed, dropMul, visible));
                    return;
                }
                if (kind == ImpactTracerStep)
                {
                    int tid = r.ReadInt32();
                    var fxPos = Point(r);
                    var dir = Point(r);
                    float len = Number(r, 1000f);
                    float speed = Number(r, 5000f);
                    bool visible = r.ReadBoolean();
                    QueueFx(stamp, () => StepClientTracer(tid, fxPos, dir, len, speed, visible));
                    return;
                }
                if (kind == ImpactTracerEnd)
                {
                    int tid = r.ReadInt32();
                    var fxPos = Point(r);
                    var dir = Point(r);
                    float len = Number(r, 1000f);
                    QueueFx(stamp, () => EndClientTracer(tid, fxPos, dir, len));
                    return;
                }
                if (kind == ImpactBlasterShot)
                {
                    int itemId = r.ReadInt32();
                    int compIdx = r.ReadInt32();
                    var fxPos = Point(r);
                    var dir = Point(r);
                    float speed = Number(r, 1000f);
                    float shake = Number(r, 20f);
                    QueueFx(stamp, () =>
                    {
                        if (!items.TryGetValue(itemId, out var item) || !item.root || compIdx < 0)
                            return;
                        var blasters = item.root.GetComponentsInChildren<BlasterBehaviour>(true);
                        if (compIdx >= blasters.Length || !blasters[compIdx])
                            return;
                        var b = blasters[compIdx];
                        if (b.Muzzleflash)
                            b.Muzzleflash.Play();
                        if (CameraShakeBehaviour.main && shake > 0.001f)
                            CameraShakeBehaviour.main.Shake(shake, fxPos);
                        if (b.Bolt)
                            SpawnClientBolt(b.Bolt, fxPos, dir, speed);
                    });
                    return;
                }
                if (kind == ImpactLaserTurret)
                {
                    int itemId = r.ReadInt32();
                    int compIdx = r.ReadInt32();
                    var fxPos = Point(r);
                    var dir = Point(r);
                    QueueFx(stamp, () =>
                    {
                        if (!items.TryGetValue(itemId, out var item) || !item.root || compIdx < 0)
                            return;
                        var turrets = item.root.GetComponentsInChildren<LaserTurretBehaviour>(true);
                        if (compIdx >= turrets.Length || !turrets[compIdx])
                            return;
                        var t = turrets[compIdx];
                        if (t.muzzleFlash)
                            t.muzzleFlash.Play();
                        if (CameraShakeBehaviour.main)
                            CameraShakeBehaviour.main.Shake(4f, t.transform.position);
                        if (t.projectile)
                            SpawnClientBolt(t.projectile, fxPos, dir, 80f);
                    });
                    return;
                }
                if (kind == ImpactRicochet)
                {
                    var fxPos = Point(r);
                    QueueFx(stamp, () =>
                    {
                        if (!cachedRicochetPrefab)
                            cachedRicochetPrefab = Resources.Load<GameObject>("Prefabs/Ricochet");
                        if (cachedRicochetPrefab)
                            Instantiate(cachedRicochetPrefab, (Vector3)fxPos, Quaternion.identity);
                    });
                    return;
                }
                return;
            }
            float firedAt = op == Shot ? Number(r, 1e9f) : 0;
            if (!items.TryGetValue(r.ReadInt32(), out var x))
                return;
            int i = r.ReadInt32();
            if (op == Damage)
            {
                if (i < 0)
                {
                    int mgIdx = -1 - i;
                    var mgPos = Point(r);
                    float shake = Number(r, 100f);
                    if (x.root && mgIdx >= 0)
                    {
                        var mgs = x.root.GetComponentsInChildren<MachineGunBehaviour>(true);
                        if (mgIdx < mgs.Length && mgs[mgIdx])
                        {
                            if (mgs[mgIdx].Effect)
                                mgs[mgIdx].Effect.Play(true);
                            if (CameraShakeBehaviour.main && shake > 0.001f)
                                CameraShakeBehaviour.main.Shake(shake, mgPos);
                        }
                    }
                    return;
                }
                if (i >= x.limbs.Length)
                    return;
                var limb = x.limbs[i];
                int count = r.ReadByte();
                if (!limb || !limb.SkinMaterialHandler)
                    return;
                var skin = limb.SkinMaterialHandler;
                if (count > skin.damagePoints.Length)
                    return;
                skin.currentDamagePointCount = count;
                for (int j = 0; j < count; j++)
                {
                    skin.damagePoints[j] = new Vector4(Number(r), Number(r), Number(r), Number(r));
                    if (skin.damagePointTimeStamps != null && j < skin.damagePointTimeStamps.Length)
                        skin.damagePointTimeStamps[j] = Time.time;
                }
                if (r.BaseStream.Position + 2 <= r.BaseStream.Length)
                {
                    skin.AcidProgress = r.ReadByte() / 255f;
                    skin.RottenProgress = r.ReadByte() / 255f;
                }
                skin.Sync();
                return;
            }
            if (op == Shot)
            {
                if (i < 0 || i >= x.guns.Length)
                    return;
                var gun = x.guns[i];
                if (!gun)
                    return;
                shots++;
                var p = Point(r);
                var d = Point(r);
                // Audio (exact clip, volume, pitch, distant sound) is synced by Audio.cs (#72).
                QueueFx(firedAt,
                        () =>
                        {
                            if (!gun)
                                return;

                            if (!gun.MuzzleFlashEffectOverride)
                            {
                                var muzzle = gunMuzzleField.GetValue(gun) as Transform;
                                var flash = gunFlashField.GetValue(gun) as ParticleSystem;
                                if (muzzle)
                                {
                                    float damage = gun.Cartridge ? gun.Cartridge.Damage : 1f;
                                    float scale = Mathf.Clamp(
                                        Mathf.Pow(Mathf.Max(0.01f, damage * gun.BulletsPerShot), 0.6f) / 4f,
                                        0.5f, 2.5f);
                                    muzzle.localScale = new Vector3(
                                        (gun.transform.lossyScale.x < 0f ? -1f : 1f) * scale, scale, scale);
                                    muzzle.right = d;
                                    muzzle.position = p;
                                }
                                if (CameraShakeBehaviour.main && gun.Cartridge)
                                {
                                    CameraShakeBehaviour.main.Shake(
                                        gun.Cartridge.ImpactForce * 0.8f * gun.BulletsPerShot / 0.9f *
                                            gun.ScreenShakeMultiplier,
                                        p);
                                }
                                if (flash)
                                    flash.Play(true);
                            }
                            else
                            {
                                var fx = Instantiate(gun.MuzzleFlashEffectOverride, (Vector3)p,
                                                     gun.transform.rotation);
                                if (fx)
                                {
                                    fx.transform.right = d;
                                    fx.transform.position = p;
                                }
                            }

                            var casing = gunCasingField.GetValue(gun) as ParticleSystem;
                            if (gun.EjectShells && casing)
                            {
                                Vector3 up = gun.transform.up;
                                Vector2 vel = gun.Phys && gun.Phys.rigidbody
                                    ? gun.Phys.rigidbody.velocity * 0.5f
                                    : Vector2.zero;
                                var emitParams = new ParticleSystem.EmitParams
                                {
                                    position = gun.CasingPosition,
                                    rotation = Mathf.Atan2(up.y, up.x) * -57.29578f +
                                               90f * Mathf.Sign(gun.transform.localScale.x),
                                    velocity = gun.CasingDirection *
                                               (UnityEngine.Random.Range(6f, 8f) *
                                                gun.CaseEjectionForceMultiplier) + vel
                                };
                                casing.Emit(emitParams, 1);
                            }
                        });
                return;
            }
            if (i < 0 || i >= x.launchers.Length)
                return;
            var launcher = x.launchers[i];
            int id = r.ReadInt32();
            Vector2 pos = Point(r);
            uint born = r.ReadUInt32();
            if (!launcher || missiles.Count >= 128 || missiles.ContainsKey(id))
                return;
            missileBorn[id] = born;
            var model =
                launcher.projectileAsset ? launcher.projectileAsset.Prefab : launcher.projectilePrefab;
            GameObject go;
            var javPrefab = model ? model.GetComponentInChildren<JavelinMissileBehaviour>(true) : null;
            if (javPrefab != null)
            {
                go = Instantiate(model, (Vector3)pos, Quaternion.identity);
                foreach (var rb in go.GetComponentsInChildren<Rigidbody2D>(true))
                {
                    rb.simulated = false;
                    rb.interpolation = RigidbodyInterpolation2D.None;
                }
                foreach (var col in go.GetComponentsInChildren<Collider2D>(true))
                    col.enabled = false;
                foreach (var src in go.GetComponentsInChildren<AudioSource>(true))
                {
                    src.Stop();
                    src.mute = true;
                    src.enabled = false;
                }
                foreach (var phys in go.GetComponentsInChildren<PhysicalBehaviour>(true))
                    phys.enabled = false;
                foreach (var proj in go.GetComponentsInChildren<ProjectileBehaviour>(true))
                    proj.enabled = false;
                foreach (var deb in go.GetComponentsInChildren<DebrisComponent>(true))
                    deb.enabled = false;
                var jav = go.GetComponentInChildren<JavelinMissileBehaviour>(true);
                if (jav)
                {
                    if (jav.ExplosionEffect)
                        cachedJavelinExplosionPrefab = jav.ExplosionEffect;
                    if (jav.SparkPrefab)
                        cachedJavelinSparkPrefab = jav.SparkPrefab;
                    if (jav.TrailParticleEffect)
                        jav.TrailParticleEffect.gameObject.SetActive(false);
                    if (jav.Glow)
                        jav.Glow.SetActive(false);
                }
            }
            else if (model && (model.GetComponentInChildren<ParticleSystem>(true) ||
                               model.GetComponentInChildren<TrailRenderer>(true)))
            {
                go = Instantiate(model, (Vector3)pos, Quaternion.identity);
                foreach (var rb in go.GetComponentsInChildren<Rigidbody2D>(true))
                {
                    rb.simulated = false;
                    rb.interpolation = RigidbodyInterpolation2D.None;
                }
                foreach (var col in go.GetComponentsInChildren<Collider2D>(true))
                    col.enabled = false;
                foreach (var src in go.GetComponentsInChildren<AudioSource>(true))
                {
                    src.Stop();
                    src.mute = true;
                    src.enabled = false;
                }
                foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true))
                    mb.enabled = false;
            }
            else
            {
                go = new GameObject("Remote projectile");
                go.transform.position = pos;
                var sprite = model ? model.GetComponentInChildren<SpriteRenderer>() : null;
                if (sprite)
                {
                    var sr = go.AddComponent<SpriteRenderer>();
                    sr.sprite = sprite.sprite;
                    sr.color = sprite.color;
                    sr.sortingLayerID = sprite.sortingLayerID;
                    go.transform.localScale = sprite.transform.lossyScale;
                }
            }
            missiles[id] = go;
            if (launcher.muzzleFlashPrefab)
                Instantiate(launcher.muzzleFlashPrefab, (Vector3)pos, launcher.transform.rotation)
                    .transform.right = launcher.GetBarrelDirection();
            // Launch audio is synced by Audio.cs (#72) with the exact host clip.
        }

        float woundsDue;
        void WatchWounds()
        {
            if (Time.unscaledTime < woundsDue)
                return;
            woundsDue = Time.unscaledTime + .08f;
            foreach (var pair in items)
                Wounds(pair.Key, pair.Value);
        }

        // Repeated hits and healing change existing wounds without changing how many there are.
        static int Fingerprint(Vector4[] points, int count)
        {
            if (count == 0)
                return 0;
            unchecked
            {
                int hash = count;
                for (int i = 0; i < count; i++)
                {
                    var p = points[i];
                    hash = (hash * 397) ^ p.x.GetHashCode();
                    hash = (hash * 397) ^ p.y.GetHashCode();
                    hash = (hash * 397) ^
                           (Global.main.Paused ? p.z.GetHashCode()
                                               : Mathf.RoundToInt(Mathf.Clamp(p.z, -1000, 1000) * 20));
                    hash = (hash * 397) ^ p.w.GetHashCode();
                }
                return hash == 0 ? 1 : hash;
            }
        }

        void Wounds(int key, Item x)
        {
            for (int i = 0; i < x.limbs.Length; i++)
            {
                var limb = x.limbs[i];
                if (!limb || !limb.SkinMaterialHandler)
                    continue;
                var skin = limb.SkinMaterialHandler;
                int count = Math.Min(255, Math.Min(skin.currentDamagePointCount, skin.damagePoints.Length));
                int state = Fingerprint(skin.damagePoints, count);
                byte acid = (byte)Mathf.Clamp(Mathf.RoundToInt(skin.AcidProgress * 255f), 0, 255);
                byte rot = (byte)Mathf.Clamp(Mathf.RoundToInt(skin.RottenProgress * 255f), 0, 255);
                int statusPack = (acid << 8) | rot;
                bool statusChanged = !skinStatusCache.TryGetValue(skin, out int prevStatus) ||
                                     prevStatus != statusPack;
                if (state == x.damage[i] && !statusChanged)
                    continue;
                x.damage[i] = state;
                skinStatusCache[skin] = statusPack;
                Send(Damage, w =>
                             {
                                 w.Write(key);
                                 w.Write(i);
                                 w.Write((byte)count);
                                 for (int j = 0; j < count; j++)
                                 {
                                     var v = skin.damagePoints[j];
                                     w.Write(Finite(v.x));
                                     w.Write(Finite(v.y));
                                     w.Write(Finite(v.z));
                                     w.Write(Finite(v.w));
                                 }
                                 w.Write(acid);
                                 w.Write(rot);
                             });
            }
        }

        void AutoFire(Item x, Rigidbody2D body)
        {
            if (Time.time < nextAuto || Global.main.Paused)
                return;
            var gun = body.GetComponent<FirearmBehaviour>();
            if (gun && gun.Automatic)
            {
                nextAuto = Time.time + Mathf.Max(.035f, gun.AutomaticFireInterval);
                gun.Shoot();
                return;
            }
            var launcher = body.GetComponent<ProjectileLauncherBehaviour>();
            if (launcher && launcher.IsAutomatic)
            {
                nextAuto = Time.time + Mathf.Max(.05f, launcher.AutomaticInterval);
                launcher.Launch();
            }
        }
    }
}

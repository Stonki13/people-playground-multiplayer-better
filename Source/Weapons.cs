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
        internal int shots, impacts;
        float repeatAt, nextAuto;
        sealed class EmitTracker
        {
            public BallisticsEmitter emitter;
            public Vector2 dir;
            public LineRenderer tracer;
            public bool hit;
        }
        EmitTracker activeEmit;
        readonly Dictionary<BallisticsEmitter, FirearmBehaviour> trackedEmitters =
            new Dictionary<BallisticsEmitter, FirearmBehaviour>();
        readonly Dictionary<BallisticsEmitter, List<EmitTracker>> pendingEmits =
            new Dictionary<BallisticsEmitter, List<EmitTracker>>();
        readonly Dictionary<SkinMaterialHandler, int> skinStatusCache =
            new Dictionary<SkinMaterialHandler, int>();
        readonly Dictionary<GameObject, int> tracerGen = new Dictionary<GameObject, int>();
        readonly Dictionary<int, GameObject> missiles = new Dictionary<int, GameObject>();
        readonly Dictionary<FirearmBehaviour,
                            UnityEngine.Events.UnityAction<BallisticsEmitter.CallbackParams>> hits =
            new Dictionary<FirearmBehaviour,
                           UnityEngine.Events.UnityAction<BallisticsEmitter.CallbackParams>>();

        static readonly System.Reflection.FieldInfo
            gunAudioField = AccessTools.Field(typeof(FirearmBehaviour), "audioSource"),
            gunFlashField = AccessTools.Field(typeof(FirearmBehaviour), "flash"),
            gunMuzzleField = AccessTools.Field(typeof(FirearmBehaviour), "muzzleTransform"),
            gunCasingField = AccessTools.Field(typeof(FirearmBehaviour), "bulletCasing"),
            emitterTracersField = AccessTools.Field(typeof(BallisticsEmitter), "tracers");

        void PatchWeapons(Harmony patch)
        {
            patch.Patch(AccessTools.Method(typeof(BallisticsEmitter), "Emit",
                                           new[] { typeof(Vector2), typeof(Vector2) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeforeBallisticEmit)),
                        postfix: new HarmonyMethod(typeof(Session), nameof(AfterBallisticEmit)));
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
        }

        static bool BeforeMachineGunShoot() => HostDecides();

        static bool BeforeMgEntry(MachineGunBehaviour __instance, BallisticsEmitter.CallbackParams __0)
        {
            if (IsReplica)
                return false;
            if (Online && Main.Host && __instance && Main.FxBudget() &&
                Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                Main.EmitMgImpact(id, index, 0, __0.Position, __0.Direction);
                Main.Send(Impact, w =>
                                  {
                                      w.Write(Finite(Time.unscaledTime, 1e9f));
                                      Point(w, __instance.BarrelPosition);
                                      Point(w, __0.Position);
                                      w.Write(0.04f);
                                      w.Write(true);
                                  });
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

        static bool BeforeBallisticEmit(BallisticsEmitter __instance, Vector2 __0, Vector2 __1)
        {
            if (!HostDecides())
                return false;
            if (Online && Main.Host && !Main.applying && __instance != null &&
                Main.trackedEmitters.TryGetValue(__instance, out var gun) && gun)
            {
                Vector2 dir = __1.sqrMagnitude > 1e-6f ? __1.normalized : Vector2.right;
                Main.activeEmit = new EmitTracker { emitter = __instance, dir = dir };
            }
            else if (Main)
            {
                Main.activeEmit = null;
            }
            return true;
        }

        static void AfterCreateTracer(BallisticsEmitter __instance, LineRenderer __result)
        {
            if (!Online || !Main.Host || !__result)
                return;
            var tracker = Main.activeEmit;
            if (tracker != null && tracker.emitter == __instance)
                tracker.tracer = __result;
        }

        static void AfterBallisticEmit(BallisticsEmitter __instance)
        {
            if (!Main)
                return;
            var tracker = Main.activeEmit;
            Main.activeEmit = null;
            if (!Online || !Main.Host || Main.applying || tracker == null || tracker.emitter != __instance ||
                tracker.hit || !tracker.tracer)
                return;
            Vector2 start = tracker.tracer.transform.position;
            Vector2 end = tracker.tracer.transform.TransformPoint(tracker.tracer.GetPosition(1));
            float width = Mathf.Clamp(__instance.TracerWidth, 0.004f, 1f);
            if (!Main.pendingEmits.TryGetValue(__instance, out var list))
                Main.pendingEmits[__instance] = list = new List<EmitTracker>();
            if (list.Count < 32)
                list.Add(tracker);
            Main.StartCoroutine(Main.CaptureMissTracer(tracker, start, end, width));
        }

        IEnumerator CaptureMissTracer(EmitTracker tracker, Vector2 start, Vector2 initialEnd, float width)
        {
            var session = link;
            yield return null;
            if (pendingEmits.TryGetValue(tracker.emitter, out var list))
            {
                list.Remove(tracker);
                if (list.Count == 0)
                    pendingEmits.Remove(tracker.emitter);
            }
            if (link != session || !Host || !started || tracker.hit)
                yield break;
            Vector2 end = initialEnd;
            if (tracker.tracer && tracker.tracer.gameObject.activeInHierarchy)
            {
                var activeTracers =
                    emitterTracersField?.GetValue(tracker.emitter) as HashSet<LineRenderer>;
                if (activeTracers == null || activeTracers.Contains(tracker.tracer))
                    end = tracker.tracer.transform.TransformPoint(tracker.tracer.GetPosition(1));
            }
            if ((end - start).sqrMagnitude <= 1e-6f || !FxBudget())
                yield break;
            Send(Impact, w =>
                         {
                             w.Write(Finite(Time.unscaledTime, 1e9f));
                             Point(w, start);
                             Point(w, end);
                             w.Write(Finite(width, 2f));
                             w.Write(false); // miss/flying tracer: do not increment impacts
                         });
        }

        void ClearWeapons()
        {
            activeEmit = null;
            trackedEmitters.Clear();
            pendingEmits.Clear();
            skinStatusCache.Clear();
            tracerGen.Clear();
        }

        static void Fired(FirearmBehaviour __instance)
        {
            if (!Main || !Main.Host || !Main.started || !__instance.enabled)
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
                        if (activeEmit != null && activeEmit.emitter == emitter)
                            activeEmit.hit = true;
                        else if (pendingEmits.TryGetValue(emitter, out var pending))
                        {
                            for (int k = 0; k < pending.Count; k++)
                                if (!pending[k].hit)
                                {
                                    pending[k].hit = true;
                                    break;
                                }
                        }
                        impacts++;
                        float width = Mathf.Clamp(emitter.TracerWidth, 0.004f, 1f);
                        Send(Impact, w =>
                                     {
                                         w.Write(Finite(Time.unscaledTime, 1e9f));
                                         Point(w, gun.BarrelPosition);
                                         Point(w, p.Position);
                                         w.Write(Finite(width, 2f));
                                         w.Write(true);
                                     });
                    };
                    emitter.BulletEntryEvent.AddListener(hit);
                    hits[gun] = hit;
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
                        pendingEmits.Remove(gun.BallisticsEmitter);
                    }
                    hits.Remove(gun);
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
                Send(Launch, w =>
                             {
                                 w.Write(pair.Key);
                                 w.Write(idx);
                                 w.Write(id);
                                 Point(w, missile.transform.position);
                             });
                break;
            }
        }

        void WriteMissiles(BinaryWriter w)
        {
            foreach (int id in missiles.Where(p => !p.Value).Select(p => p.Key).ToArray())
                missiles.Remove(id);
            w.Write(missiles.Count);
            foreach (var pair in missiles)
            {
                w.Write(pair.Key);
                Point(w, pair.Value.transform.position);
                w.Write(Finite(pair.Value.transform.eulerAngles.z, 360f));
            }
        }

        void ReadMissiles(BinaryReader r, Frame frame)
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
                Destroy(missiles[id]);
                missiles.Remove(id);
            }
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
            tracer.enabled = true;
            tracer.widthMultiplier = Mathf.Clamp(width, 0.004f, 1f);
            tracer.transform.position = from;
            tracer.transform.right = dir;
            if (isHit || dist <= 8f)
            {
                tracer.SetPosition(1, Vector3.right * dist);
                StartCoroutine(ReturnTracerAfter(go, gen, 0.045f));
            }
            else
            {
                StartCoroutine(AnimateTracer(go, gen, tracer, from, dir, dist));
            }
        }

        IEnumerator ReturnTracerAfter(GameObject go, int gen, float delay)
        {
            yield return new WaitForSecondsRealtime(delay);
            if (go && BulletTracerPool.Instance && tracerGen.TryGetValue(go, out int cur) && cur == gen)
                BulletTracerPool.Instance.Return(go);
        }

        IEnumerator AnimateTracer(GameObject go, int gen, LineRenderer tracer, Vector2 start, Vector2 dir,
                                  float dist)
        {
            float traveled = 0f;
            float speed = Mathf.Max(140f, dist / 0.12f);
            float segLen = Mathf.Min(6.5f, dist);
            while (traveled < dist && go && tracer && go.activeSelf &&
                   tracerGen.TryGetValue(go, out int cur) && cur == gen)
            {
                float len = Mathf.Min(segLen, dist - traveled);
                tracer.transform.position = start + dir * traveled;
                tracer.transform.right = dir;
                tracer.SetPosition(1, Vector3.right * len);
                yield return null;
                traveled += speed * Mathf.Max(Time.unscaledDeltaTime, 0.008f);
            }
            if (go && BulletTracerPool.Instance && tracerGen.TryGetValue(go, out int endCur) &&
                endCur == gen)
                BulletTracerPool.Instance.Return(go);
        }

        void Weapon(byte op, BinaryReader r)
        {
            if (op == Impact)
            {
                float stamp = Number(r, 1e9f);
                var from = Point(r);
                var to = Point(r);
                float width = Number(r, 2f);
                bool isHit = r.ReadBoolean();
                if (isHit)
                    impacts++;
                QueueFx(stamp, () => SpawnRealTracer(from, to, width, isHit));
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
                QueueFx(firedAt,
                        () =>
                        {
                            if (!gun)
                                return;
                            if (!gun.Muted)
                            {
                                var audio = gunAudioField.GetValue(gun) as AudioSource;
                                if (gun.ShotSounds?.Length > 0)
                                {
                                    var sound = gun.ShotSounds[UnityEngine.Random.Range(0, gun.ShotSounds.Length)];
                                    if (sound)
                                    {
                                        if (audio)
                                        {
                                            audio.enabled = true;
                                            audio.volume =
                                                gun.GetComponent<RotatingSoundBehaviour>() ? 0f : 1f;
                                            audio.PlayOneShot(sound, gun.ShotVolume);
                                        }
                                        else
                                        {
                                            PlayPooledSfx(sound, p, gun.ShotVolume, 1f, 1f);
                                        }
                                    }
                                }
                                if (UserPreferenceManager.Current.DistantSoundEffects &&
                                    gun.DistantSound != DistantSoundBehaviour.SoundType.None &&
                                    DistantSoundBehaviour.Instance)
                                {
                                    inDistantSound++;
                                    try
                                    {
                                        DistantSoundBehaviour.Instance.Play(gun.DistantSound, p, 0.5f);
                                    }
                                    finally
                                    {
                                        inDistantSound--;
                                    }
                                }
                            }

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
                                fx.transform.right = d;
                                fx.transform.position = p;
                            }

                            var casing = gunCasingField.GetValue(gun) as ParticleSystem;
                            if (gun.EjectShells && casing)
                            {
                                Vector3 up = gun.transform.up;
                                var emitParams = new ParticleSystem.EmitParams
                                {
                                    position = gun.CasingPosition,
                                    rotation = Mathf.Atan2(up.y, up.x) * -57.29578f +
                                               90f * Mathf.Sign(gun.transform.localScale.x),
                                    velocity = gun.CasingDirection *
                                               (UnityEngine.Random.Range(6f, 8f) *
                                                gun.CaseEjectionForceMultiplier)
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
            if (!launcher || missiles.Count >= 128 || missiles.ContainsKey(id))
                return;
            var model =
                launcher.projectileAsset ? launcher.projectileAsset.Prefab : launcher.projectilePrefab;
            var go = new GameObject("Remote projectile");
            missiles[id] = go;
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
            if (launcher.muzzleFlashPrefab)
                Instantiate(launcher.muzzleFlashPrefab, (Vector3)pos, launcher.transform.rotation)
                    .transform.right = launcher.GetBarrelDirection();
            var launchSound = launcher.launchSound ? launcher.launchSound : launcher.LaunchClips?.FirstOrDefault();
            if (launchSound && !launcher.Muted)
                PlayPooledSfx(launchSound, pos, 1f, 1f, 1f);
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

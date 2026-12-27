using System;
using System.IO;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        const byte Blast = 18, BloodHit = 19, Bolt = 20;
        const byte ImpactFx = 28, BleedPoint = 29, DismemberFx = 30, DecalFx = 31, DebrisFx = 34;
        int blasts, bloodHits, bolts;
        bool lit;
        float effectsDue, fxDue, thunderDue, decalCacheDue;
        int effectBudget, fxBudget;
        readonly Queue<KeyValuePair<float, Action>> pendingFx = new Queue<KeyValuePair<float, Action>>();
        readonly Dictionary<string, DecalDescriptor> decalCache =
            new Dictionary<string, DecalDescriptor>(StringComparer.Ordinal);
        readonly Dictionary<long, float> recentDecals = new Dictionary<long, float>();
        static readonly System.Reflection.FieldInfo balloonPoppedField =
            AccessTools.Field(typeof(BalloonBehaviour), "popped");

        static bool IsEffectOp(byte op) =>
            (op >= Blast && op <= Bolt) || (op >= ImpactFx && op <= DecalFx) || op == DebrisFx;

        void PatchEffects(Harmony patch)
        {
            var explosion = typeof(ExplosionCreator);
            var args = typeof(ExplosionCreator.ExplosionParameters);
            patch.Patch(AccessTools.Method(explosion, "CreateFragmentationExplosion", new[] { args }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(Fragment)));
            patch.Patch(AccessTools.Method(explosion, "CreatePulseExplosion"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(Pulse)));
            patch.Patch(AccessTools.Method(explosion, "CreateUnderwaterExplosionEffect",
                                           new[] { args, typeof(bool) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(WaterBlast)));
            patch.Patch(AccessTools.Method(typeof(PoolGenerator), "RequestPrefab"),
                        postfix: new HarmonyMethod(typeof(Session), nameof(ImpactPrefab)));

            // Real blood, gore, impacts, and decals
            patch.Patch(AccessTools.Method(typeof(PhysicalBehaviour), "CreateImpactEffect",
                                           new[] { typeof(Vector2), typeof(Vector2), typeof(float) }),
                        postfix: new HarmonyMethod(typeof(Session), nameof(OnImpactEffect)));
            patch.Patch(AccessTools.Method(typeof(CirculationBehaviour), "CreateBleedingParticle",
                                           new[] { typeof(Vector2), typeof(Vector2), typeof(float), typeof(bool) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeforeBleedingParticle)),
                        postfix: new HarmonyMethod(typeof(Session), nameof(OnBleedingParticle)));
            patch.Patch(AccessTools.Method(typeof(CirculationBehaviour), "CreateDismembermentBloodParticle"),
                        postfix: new HarmonyMethod(typeof(Session), nameof(OnDismembermentBlood)));
            patch.Patch(AccessTools.Method(typeof(LimbBehaviour), "Crush"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(OnLimbCrush)));
            patch.Patch(AccessTools.Method(typeof(PhysicalBehaviour), "Decal",
                                           new[] { typeof(DecalInstruction) }),
                        postfix: new HarmonyMethod(typeof(Session), nameof(OnPhysicalDecal)));

            // Destructible debris & shattering props
            patch.Patch(AccessTools.Method(typeof(DestroyableBehaviour), "Break", new[] { typeof(Vector2) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaBreak)));
            patch.Patch(AccessTools.Method(typeof(DestroyableBehaviour), "OnDebrisCreated",
                                           new[] { typeof(GameObject), typeof(Vector2) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(OnDestroyableDebris)));
            patch.Patch(AccessTools.Method(typeof(BulbBehaviour), "Break", new[] { typeof(Vector2) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(OnBulbBreak)));
            patch.Patch(AccessTools.Method(typeof(BalloonBehaviour), "Pop"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(OnBalloonPop)));
            patch.Patch(AccessTools.Method(typeof(CarWindowBehaviour), "BreakWindow", new[] { typeof(bool) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(OnCarWindowBreak)));
            patch.Patch(AccessTools.Method(typeof(GlowtubeBehaviour), "Break", new[] { typeof(Vector2) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(OnGlowtubeBreak)));
            patch.Patch(AccessTools.Method(typeof(CathodeLightBehaviour), "Break", new[] { typeof(Vector2) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(OnCathodeBreak)));
            patch.Patch(AccessTools.Method(typeof(SyringeBehaviour), "BreakSyringe"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(OnSyringeBreak)));

            PatchWeapons(patch);
        }

        bool Budget()
        {
            if (Time.unscaledTime >= effectsDue)
            {
                effectsDue = Time.unscaledTime + .1f;
                effectBudget = 40;
            }
            return effectBudget-- > 0;
        }

        bool FxBudget()
        {
            if (Time.unscaledTime >= fxDue)
            {
                fxDue = Time.unscaledTime + .1f;
                fxBudget = 40;
            }
            return fxBudget-- > 0;
        }

        bool TryLocatePart(PhysicalBehaviour phys, out int id, out int index)
        {
            id = -1;
            index = -1;
            if (!phys)
                return false;
            var root = phys.transform.root.gameObject;
            if (ids.TryGetValue(root, out int foundId) && items.TryGetValue(foundId, out var foundItem))
            {
                int idx = Array.IndexOf(foundItem.parts, phys);
                if (idx >= 0)
                {
                    id = foundId;
                    index = idx;
                    return true;
                }
            }
            foreach (var pair in items)
            {
                int idx = Array.IndexOf(pair.Value.parts, phys);
                if (idx >= 0)
                {
                    id = pair.Key;
                    index = idx;
                    return true;
                }
            }
            return false;
        }

        bool TryLocateLimb(LimbBehaviour limb, out int id, out int index)
        {
            id = -1;
            index = -1;
            if (!limb)
                return false;
            var root = limb.transform.root.gameObject;
            if (ids.TryGetValue(root, out int foundId) && items.TryGetValue(foundId, out var foundItem))
            {
                int idx = Array.IndexOf(foundItem.limbs, limb);
                if (idx >= 0)
                {
                    id = foundId;
                    index = idx;
                    return true;
                }
            }
            foreach (var pair in items)
            {
                int idx = Array.IndexOf(pair.Value.limbs, limb);
                if (idx >= 0)
                {
                    id = pair.Key;
                    index = idx;
                    return true;
                }
            }
            return false;
        }

        bool TryLocateComponent(Component c, out int id, out int index)
        {
            id = -1;
            index = -1;
            if (!c)
                return false;
            var phys = c.GetComponent<PhysicalBehaviour>();
            if (phys && TryLocatePart(phys, out id, out index))
                return true;
            var body = c.GetComponent<Rigidbody2D>();
            if (!body)
                return false;
            var root = c.transform.root.gameObject;
            if (ids.TryGetValue(root, out int foundId) && items.TryGetValue(foundId, out var foundItem))
            {
                int idx = Array.IndexOf(foundItem.bodies, body);
                if (idx >= 0)
                {
                    id = foundId;
                    index = idx;
                    return true;
                }
            }
            foreach (var pair in items)
            {
                int idx = Array.IndexOf(pair.Value.bodies, body);
                if (idx >= 0)
                {
                    id = pair.Key;
                    index = idx;
                    return true;
                }
            }
            return false;
        }

        DecalDescriptor ResolveDecal(string name)
        {
            if (string.IsNullOrEmpty(name))
                return null;
            if (decalCache.TryGetValue(name, out var desc) && desc)
                return desc;
            if (Time.unscaledTime < decalCacheDue)
                return null;
            decalCacheDue = Time.unscaledTime + 2f;
            var all = Resources.FindObjectsOfTypeAll<DecalDescriptor>();
            for (int i = 0; i < all.Length; i++)
            {
                var d = all[i];
                if (d && !string.IsNullOrEmpty(d.name) && !decalCache.ContainsKey(d.name))
                    decalCache[d.name] = d;
            }
            return decalCache.TryGetValue(name, out desc) && desc ? desc : null;
        }

        static bool Fragment(ExplosionCreator.ExplosionParameters __0)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (__0.CreateParticlesAndSound)
                Main.EmitBlast(__0.Position, (byte)__0.EffectSize, __0.FragmentForce, __0.Range);
            return true;
        }

        static bool Pulse(Vector3 __0, float __1, float __2, bool __3)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (__3)
                Main.EmitBlast(__0, 0, __1 * __2 * 2, __2);
            return true;
        }

        bool echoWater;
        static bool WaterBlast(ExplosionCreator.ExplosionParameters __0, bool __1)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return Main.echoWater;
            Main.EmitBlast(__0.Position, __1 ? (byte)3 : (byte)4, __0.FragmentForce, __0.Range);
            return true;
        }

        void EmitBlast(Vector2 point, byte kind, float shake, float range)
        {
            if (!Budget())
                return;
            Send(Blast, w =>
                        {
                            w.Write(Time.unscaledTime);
                            Point(w, point);
                            w.Write(kind);
                            w.Write(Mathf.Clamp(shake, 0, 500));
                            w.Write(Mathf.Clamp(range, 0, 250));
                        });
            blasts++;
        }

        static void ImpactPrefab(GameObject __0, Vector2 __1, GameObject __result)
        {
            if (!Online || !Main.Host || !__result || !__0)
                return;
            foreach (var entry in Main.items)
            {
                var limbs = entry.Value.limbs;
                for (int i = 0; i < limbs.Length; i++)
                {
                    var limb = limbs[i];
                    if (!limb || !limb.Person || limb.Person.PoolableImpactEffect != __0)
                        continue;
                    if (Main.Budget())
                        Main.StartCoroutine(Main.EmitBlood(entry.Key, i, __1, __result));
                    return;
                }
            }
        }

        System.Collections.IEnumerator EmitBlood(int id, int index, Vector2 point, GameObject effect)
        {
            var session = link;
            yield return null;
            if (link != session || !Host || !started || !effect)
                yield break;
            Send(BloodHit, w =>
                           {
                               w.Write(Time.unscaledTime);
                               w.Write(id);
                               w.Write(index);
                               Point(w, point);
                               Point(w, effect.transform.right);
                           });
            bloodHits++;
        }

        static void OnImpactEffect(PhysicalBehaviour __instance, Vector2 __0, Vector2 __1, float __2)
        {
            if (!Online || !Main.Host || Main.applying || !__instance)
                return;
            if (__1.sqrMagnitude <= float.Epsilon || float.IsNaN(__2))
                return;
            if (!Main.TryLocatePart(__instance, out int id, out int index))
                return;
            if (!Main.FxBudget())
                return;
            float size = Mathf.Clamp(__2, 0.05f, 10f);
            Main.Send(ImpactFx, w =>
                                {
                                    w.Write(Time.unscaledTime);
                                    w.Write(id);
                                    w.Write(index);
                                    Point(w, __0);
                                    Point(w, __1);
                                    w.Write(size);
                                });
        }

        static void BeforeBleedingParticle(CirculationBehaviour __instance, out byte __state)
        {
            __state = __instance ? __instance.BleedingPointCount : (byte)255;
        }

        static void OnBleedingParticle(CirculationBehaviour __instance, Vector2 __0, Vector2 __1,
                                       float __2, bool __3, byte __state)
        {
            if (!Online || !Main.Host || Main.applying || !__instance || !__instance.Limb)
                return;
            if (__instance.BleedingPointCount <= __state)
                return;
            if (!Main.TryLocateLimb(__instance.Limb, out int id, out int index))
                return;
            if (!Main.FxBudget())
                return;
            var t = __instance.transform;
            Vector2 localPos = t.InverseTransformPoint(__0);
            Vector2 localDir = t.InverseTransformDirection(__1);
            float laminarity = Mathf.Clamp(__2, 0f, 10f);
            Main.Send(BleedPoint, w =>
                                  {
                                      w.Write(Time.unscaledTime);
                                      w.Write(id);
                                      w.Write(index);
                                      Point(w, localPos);
                                      Point(w, localDir);
                                      w.Write(laminarity);
                                      w.Write(__3);
                                  });
        }

        static void OnDismembermentBlood(CirculationBehaviour __instance)
        {
            if (!Online || !Main.Host || Main.applying || !__instance || !__instance.Limb)
                return;
            if (__instance.Limb.IsAndroid || !__instance.Limb.HasJoint)
                return;
            if (!Main.TryLocateLimb(__instance.Limb, out int id, out int index))
                return;
            Main.Send(DismemberFx, w =>
                                   {
                                       w.Write(Time.unscaledTime);
                                       w.Write(id);
                                       w.Write(index);
                                       w.Write((byte)0);
                                   });
        }

        static bool OnLimbCrush(LimbBehaviour __instance)
        {
            if (IsReplica)
                return Main.applying;
            if (!Online || !Main.Host || Main.applying || !__instance || !__instance.PhysicalBehaviour)
                return true;
            if (__instance.PhysicalBehaviour.isDisintegrated || __instance.ImmuneToDamage)
                return true;
            if (!Main.TryLocateLimb(__instance, out int id, out int index))
                return true;
            Vector2 worldPos = __instance.transform.position;
            Main.Send(DismemberFx, w =>
                                   {
                                       w.Write(Time.unscaledTime);
                                       w.Write(id);
                                       w.Write(index);
                                       w.Write((byte)1);
                                       Point(w, worldPos);
                                   });
            return true;
        }

        static void OnPhysicalDecal(PhysicalBehaviour __instance, DecalInstruction __0)
        {
            if (!Online || !Main.Host || Main.applying || !__instance || !__instance.DisplayBloodDecals)
                return;
            if (!__0.type || string.IsNullOrEmpty(__0.type.name))
                return;
            if (!Main.TryLocatePart(__instance, out int id, out int index))
                return;
            long key = ((long)id << 16) | (uint)(index & 0xFFFF);
            float now = Time.unscaledTime;
            if (Main.recentDecals.TryGetValue(key, out float last) && now - last < 0.04f)
                return;
            if (!Main.FxBudget())
                return;
            if (Main.recentDecals.Count > 256)
                Main.recentDecals.Clear();
            Main.recentDecals[key] = now;
            Vector2 localPos = __instance.transform.InverseTransformPoint(__0.globalPosition);
            float size = Mathf.Clamp(__0.size, 0.05f, 10f);
            Color color = __0.colourMultiplier;
            string name = __0.type.name;
            Main.Send(DecalFx, w =>
                               {
                                   w.Write(now);
                                   w.Write(id);
                                   w.Write(index);
                                   w.Write(name);
                                   Point(w, localPos);
                                   w.Write(size);
                                   w.Write(color.r);
                                   w.Write(color.g);
                                   w.Write(color.b);
                                   w.Write(color.a);
                               });
        }

        static bool BlockReplicaBreak() => !IsReplica || Main.applying;

        static void OnDestroyableDebris(DestroyableBehaviour __instance, Vector2 __1)
        {
            if (!Online || !Main.Host || Main.applying || !__instance || !__instance.DebrisPrefab)
                return;
            if (!Main.TryLocateComponent(__instance, out int id, out int index))
                return;
            var t = __instance.transform;
            Vector2 pos = t.position;
            float rot = t.eulerAngles.z;
            Vector3 scale = t.lossyScale;
            var ancestor = __instance.VelocityAncestor;
            Vector2 vel = ancestor ? ancestor.velocity : Vector2.zero;
            float angVel = ancestor ? ancestor.angularVelocity : 0f;
            Main.Send(DebrisFx, w =>
                                {
                                    w.Write(Time.unscaledTime);
                                    w.Write((byte)0);
                                    w.Write(id);
                                    w.Write(index);
                                    Point(w, pos);
                                    w.Write(rot);
                                    w.Write(scale.x);
                                    w.Write(scale.y);
                                    Point(w, vel);
                                    w.Write(angVel);
                                    Point(w, __1);
                                });
        }

        static bool OnBulbBreak(BulbBehaviour __instance, Vector2 __0)
        {
            if (IsReplica)
                return Main.applying;
            if (!Online || !Main.Host || Main.applying || !__instance || __instance.Broken)
                return true;
            if (Main.TryLocateComponent(__instance, out int id, out int index))
            {
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Time.unscaledTime);
                                        w.Write((byte)1);
                                        w.Write(id);
                                        w.Write(index);
                                        Point(w, __0);
                                    });
            }
            return true;
        }

        static bool OnBalloonPop(BalloonBehaviour __instance)
        {
            if (IsReplica)
                return Main.applying;
            if (!Online || !Main.Host || Main.applying || !__instance)
                return true;
            if (balloonPoppedField != null && (bool)balloonPoppedField.GetValue(__instance))
                return true;
            if (Main.TryLocateComponent(__instance, out int id, out int index))
            {
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Time.unscaledTime);
                                        w.Write((byte)2);
                                        w.Write(id);
                                        w.Write(index);
                                    });
            }
            return true;
        }

        static bool OnCarWindowBreak(CarWindowBehaviour __instance, bool __0)
        {
            if (IsReplica)
                return Main.applying;
            if (!Online || !Main.Host || Main.applying || !__instance || __instance.IsBroken || !__0)
                return true;
            if (Main.TryLocateComponent(__instance, out int id, out int index))
            {
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Time.unscaledTime);
                                        w.Write((byte)3);
                                        w.Write(id);
                                        w.Write(index);
                                    });
            }
            return true;
        }

        static bool OnGlowtubeBreak(GlowtubeBehaviour __instance)
        {
            if (IsReplica)
                return Main.applying;
            if (!Online || !Main.Host || Main.applying || !__instance || __instance.Broken)
                return true;
            if (Main.TryLocateComponent(__instance, out int id, out int index))
            {
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Time.unscaledTime);
                                        w.Write((byte)4);
                                        w.Write(id);
                                        w.Write(index);
                                    });
            }
            return true;
        }

        static bool OnCathodeBreak(CathodeLightBehaviour __instance)
        {
            if (IsReplica)
                return Main.applying;
            if (!Online || !Main.Host || Main.applying || !__instance || __instance.Broken ||
                __instance.Indestructible)
                return true;
            if (Main.TryLocateComponent(__instance, out int id, out int index))
            {
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Time.unscaledTime);
                                        w.Write((byte)5);
                                        w.Write(id);
                                        w.Write(index);
                                    });
            }
            return true;
        }

        static bool OnSyringeBreak(SyringeBehaviour __instance)
        {
            if (IsReplica)
                return Main.applying;
            if (!Online || !Main.Host || Main.applying || !__instance)
                return true;
            if (__instance.TotalLiquidAmount <= float.Epsilon || __instance.LiquidDistribution.Count == 0)
                return true;
            if (Main.TryLocateComponent(__instance, out int id, out int index))
            {
                Vector2 pos = __instance.transform.position;
                Color col = __instance.GetComputedColor();
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Time.unscaledTime);
                                        w.Write((byte)6);
                                        w.Write(id);
                                        w.Write(index);
                                        Point(w, pos);
                                        w.Write(col.r);
                                        w.Write(col.g);
                                        w.Write(col.b);
                                        w.Write(col.a);
                                    });
            }
            return true;
        }

        void WeatherEffects()
        {
            if (!storm && MapConfig.Instance)
                storm = MapConfig.Instance.GetComponentInChildren<WeatherLightningBehaviour>(true);
            if (!storm || !storm.LineRenderer)
                return;
            bool active = storm.LineRenderer.enabled && storm.LightSprite && storm.LightSprite.enabled;
            if (Host && active != lit)
            {
                lit = active;
                Send(Bolt, w =>
                           {
                               w.Write(Time.unscaledTime);
                               w.Write(active);
                               if (!active)
                                   return;
                               Point(w, storm.LightSprite.transform.position);
                               var line = storm.LineRenderer;
                               int n = Math.Min(512, line.positionCount);
                               w.Write(n);
                               for (int j = 0; j < n; j++)
                                   Point(w,
                                         line.GetPosition(j * (line.positionCount - 1) / Math.Max(1, n - 1)));
                           });
            }
        }

        void QueueFx(float time, Action effect)
        {
            if (pendingFx.Count < 1024)
                pendingFx.Enqueue(new KeyValuePair<float, Action>(time, effect));
        }

        void DrawEffects()
        {
            while (pendingFx.Count > 0 && playback.Started && pendingFx.Peek().Key <= playback.Head + .001f)
            {
                try
                {
                    pendingFx.Dequeue().Value();
                }
                catch (Exception e)
                {
                    Logger.LogWarning(e.Message);
                }
            }
        }

        void ClearEffects()
        {
            pendingFx.Clear();
            recentDecals.Clear();
            decalCache.Clear();
            blasts = bloodHits = bolts = effectBudget = fxBudget = 0;
            effectsDue = fxDue = thunderDue = decalCacheDue = 0;
            lit = false;
        }

        void ReadEffect(byte op, BinaryReader r)
        {
            float time = Number(r, 1e9f);
            if (op == Blast)
            {
                var point = Point(r);
                byte kind = r.ReadByte();
                float shake = Number(r, 500), range = Number(r, 250);
                QueueFx(time, () =>
                              {
                                  if (kind < 3)
                                  {
                                      var prefab = ExplosionCreator.GetEffectPrefabForSize(
                                          (ExplosionCreator.EffectSize)kind);
                                      if (prefab)
                                          Instantiate(prefab, (Vector3)point, Quaternion.identity);
                                  }
                                  else
                                  {
                                      echoWater = true;
                                      try
                                      {
                                          ExplosionCreator.CreateUnderwaterExplosionEffect(
                                              new ExplosionCreator.ExplosionParameters { Position = point,
                                                                                         Range = range },
                                              kind == 3);
                                      }
                                      finally
                                      {
                                          echoWater = false;
                                      }
                                  }
                                  if (CameraShakeBehaviour.main)
                                      CameraShakeBehaviour.main.Shake(shake, point);
                                  blasts++;
                              });
            }
            else if (op == BloodHit)
            {
                int id = r.ReadInt32(), index = r.ReadInt32();
                var point = Point(r);
                var dir = Point(r);
                QueueFx(time,
                        () =>
                        {
                            if (UserPreferenceManager.Current.GorelessMode ||
                                !UserPreferenceManager.Current.ChunkyShotParticles ||
                                !items.TryGetValue(id, out var x) || index < 0 || index >= x.limbs.Length)
                                return;
                            var limb = x.limbs[index];
                            if (!limb || !limb.Person || !limb.Person.PoolableImpactEffect ||
                                !PoolGenerator.Instance)
                                return;
                            var fx =
                                PoolGenerator.Instance.RequestPrefab(limb.Person.PoolableImpactEffect, point);
                            if (fx)
                            {
                                fx.transform.right = dir;
                                bloodHits++;
                            }
                        });
            }
            else if (op == Bolt)
            {
                bool active = r.ReadBoolean();
                Vector2 point = active ? Point(r) : Vector2.zero;
                int n = active ? r.ReadInt32() : 0;
                if (n < 0 || n > 512)
                    throw new IOException();
                var vertices = new Vector3[n];
                for (int i = 0; i < n; i++)
                    vertices[i] = Point(r);
                QueueFx(time, () =>
                              {
                                  if (!storm)
                                      return;
                                  storm.LineRenderer.enabled = storm.LightSprite.enabled = active;
                                  if (!active)
                                      return;
                                  storm.LineRenderer.positionCount = n;
                                  storm.LineRenderer.SetPositions(vertices);
                                  storm.LightSprite.transform.position = point;
                                  bolts++;
                                  if (Time.unscaledTime > thunderDue && storm.AudioSource &&
                                      storm.Thunder?.Length > 0)
                                  {
                                      thunderDue = Time.unscaledTime + .9f;
                                      storm.AudioSource.PlayOneShot(storm.Thunder[0]);
                                  }
                              });
            }
            else if (op == ImpactFx)
            {
                int id = r.ReadInt32(), index = r.ReadInt32();
                var pos = Point(r);
                var dir = Point(r);
                float size = Number(r, 20f);
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x) || index < 0 || index >= x.parts.Length)
                                      return;
                                  var phys = x.parts[index];
                                  if (!phys || !phys.Properties || !phys.Properties.ShotImpact)
                                      return;
                                  if (phys.Properties.ShotImpact.CompareTag("Poolable") &&
                                      !PoolGenerator.Instance)
                                      return;
                                  applying = true;
                                  try
                                  {
                                      phys.CreateImpactEffect(pos, dir, size);
                                  }
                                  finally
                                  {
                                      applying = false;
                                  }
                              });
            }
            else if (op == BleedPoint)
            {
                int id = r.ReadInt32(), index = r.ReadInt32();
                var localPos = Point(r);
                var localDir = Point(r);
                float laminarity = Number(r, 20f);
                bool makeSound = r.ReadBoolean();
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x) || index < 0 || index >= x.limbs.Length)
                                      return;
                                  var limb = x.limbs[index];
                                  var circ = limb ? limb.CirculationBehaviour : null;
                                  if (!circ)
                                      return;
                                  Vector2 worldPos = circ.transform.TransformPoint(localPos);
                                  Vector2 worldDir = circ.transform.TransformDirection(localDir);
                                  applying = true;
                                  try
                                  {
                                      circ.CreateBleedingParticle(worldPos, worldDir, laminarity, makeSound);
                                  }
                                  finally
                                  {
                                      applying = false;
                                  }
                              });
            }
            else if (op == DismemberFx)
            {
                int id = r.ReadInt32(), index = r.ReadInt32();
                byte kind = r.ReadByte();
                Vector2 worldPos = kind == 1 ? Point(r) : Vector2.zero;
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x) || index < 0 || index >= x.limbs.Length)
                                      return;
                                  var limb = x.limbs[index];
                                  if (!limb)
                                      return;
                                  if (kind == 0)
                                  {
                                      var circ = limb.CirculationBehaviour;
                                      if (!circ || !limb.HasJoint || !limb.Joint || !limb.Joint.connectedBody)
                                          return;
                                      var existing = limb.Joint.connectedBody.GetComponentsInChildren<BleedingParticleBehaviour>(true);
                                      for (int i = 0; i < existing.Length; i++)
                                          if (existing[i] && existing[i].PushingTo == circ)
                                              return;
                                      applying = true;
                                      try
                                      {
                                          circ.CreateDismembermentBloodParticle();
                                      }
                                      finally
                                      {
                                          applying = false;
                                      }
                                  }
                                  else if (kind == 1)
                                  {
                                      if (UserPreferenceManager.Current.GorelessMode)
                                          return;
                                      if (!limb.Person || !limb.Person.BloodExplosionPrefab)
                                          return;
                                      var fx = Instantiate(limb.Person.BloodExplosionPrefab,
                                                           (Vector3)worldPos, Quaternion.identity);
                                      if (fx && !limb.IsAndroid && limb.CirculationBehaviour)
                                      {
                                          var beh = fx.GetComponentInChildren<BloodExplosionBehaviour>();
                                          if (beh)
                                              beh.SetColor(limb.CirculationBehaviour.GetComputedColor(
                                                  limb.GetOriginalBloodType().Color));
                                      }
                                  }
                              });
            }
            else if (op == DecalFx)
            {
                int id = r.ReadInt32(), index = r.ReadInt32();
                string descName = r.ReadString();
                if (descName.Length > 160)
                    throw new IOException();
                var localPos = Point(r);
                float size = Number(r, 20f);
                var color = new Color(Number(r, 2f), Number(r, 2f), Number(r, 2f), Number(r, 2f));
                QueueFx(time, () =>
                              {
                                  if (!UserPreferenceManager.Current.Decals)
                                      return;
                                  if (!items.TryGetValue(id, out var x) || index < 0 || index >= x.parts.Length)
                                      return;
                                  var phys = x.parts[index];
                                  if (!phys || !phys.DisplayBloodDecals)
                                      return;
                                  var desc = ResolveDecal(descName);
                                  if (!desc)
                                      return;
                                  Vector2 worldPos = phys.transform.TransformPoint(localPos);
                                  var instruction = new DecalInstruction(desc, worldPos, color, size);
                                  applying = true;
                                  try
                                  {
                                      phys.gameObject.SendMessage("Decal", instruction,
                                                                  SendMessageOptions.DontRequireReceiver);
                                  }
                                  finally
                                  {
                                      applying = false;
                                  }
                              });
            }
            else if (op == DebrisFx)
            {
                ReadDebrisEffect(time, r);
            }
        }

        void ReadDebrisEffect(float time, BinaryReader r)
        {
            byte kind = r.ReadByte();
            int id = r.ReadInt32(), index = r.ReadInt32();
            if (kind == 0)
            {
                var pos = Point(r);
                float rot = Number(r);
                float sx = Number(r), sy = Number(r);
                var vel = Point(r);
                float angVel = Number(r);
                var impactVel = Point(r);

                // Capture prefab and state synchronously BEFORE a subsequent Remove packet destroys x.root!
                GameObject debrisPrefab = null;
                Sprite vaseSprite = null;
                float burn = 0f, burnIntensity = 0f, charge = 0f, temp = 0f;
                bool onFire = false, simTemp = false;
                if (items.TryGetValue(id, out var x) && index >= 0 && index < x.bodies.Length)
                {
                    var b = x.bodies[index];
                    var phys = index < x.parts.Length ? x.parts[index] : null;
                    var dest = b ? b.GetComponent<DestroyableBehaviour>() : null;
                    if (dest)
                    {
                        debrisPrefab = dest.DebrisPrefab;
                        if (dest is VaseBehaviour && phys && phys.spriteRenderer)
                            vaseSprite = phys.spriteRenderer.sprite;
                    }
                    if (phys)
                    {
                        burn = phys.BurnProgress;
                        burnIntensity = phys.BurnIntensity;
                        charge = phys.Charge;
                        temp = phys.Temperature;
                        onFire = phys.OnFire;
                        simTemp = phys.SimulateTemperature;
                    }
                }
                if (!debrisPrefab)
                    return;

                QueueFx(time, () =>
                              {
                                  if (!debrisPrefab)
                                      return;
                                  applying = true;
                                  try
                                  {
                                      var debris = Instantiate(debrisPrefab, (Vector3)pos,
                                                               Quaternion.Euler(0, 0, rot));
                                      debris.GetOrAddComponent<DebrisComponent>();
                                      debris.transform.localScale =
                                          new Vector3(sx, sy, debris.transform.localScale.z);
                                      if (vaseSprite)
                                      {
                                          var vb = debris.GetComponent<VaseDebrisBehaviour>();
                                          if (vb)
                                              vb.SetSprite(vaseSprite);
                                      }
                                      var bodies = debris.GetComponentsInChildren<Rigidbody2D>();
                                      float angRad = angVel * Mathf.Deg2Rad;
                                      float maxSpeed = vel.magnitude;
                                      for (int i = 0; i < bodies.Length; i++)
                                      {
                                          var rb = bodies[i];
                                          if (!rb)
                                              continue;
                                          Vector2 rel = (Vector2)rb.transform.position - pos;
                                          Vector2 pointVel =
                                              vel + new Vector2(-angRad * rel.y, angRad * rel.x);
                                          rb.velocity = maxSpeed > 0.01f
                                                            ? Vector2.ClampMagnitude(pointVel + impactVel,
                                                                                     maxSpeed)
                                                            : Vector2.ClampMagnitude(impactVel, 8f);
                                          rb.angularVelocity = angVel * 0.2f;
                                          if (!rb.GetComponent<AudioSourceTimeScaleBehaviour>())
                                              rb.gameObject.AddComponent<AudioSourceTimeScaleBehaviour>();
                                      }
                                      var parts = debris.GetComponentsInChildren<PhysicalBehaviour>();
                                      for (int i = 0; i < parts.Length; i++)
                                      {
                                          var p = parts[i];
                                          if (!p)
                                              continue;
                                          p.BurnProgress = burn;
                                          if (onFire)
                                              p.Ignite(true);
                                          p.Charge = charge / Mathf.Max(1, parts.Length / 4);
                                          p.BurnIntensity = burnIntensity / Mathf.Max(1, parts.Length);
                                          if (p.SimulateTemperature && simTemp)
                                              p.Temperature = temp;
                                      }
                                  }
                                  finally
                                  {
                                      applying = false;
                                  }
                              });
            }
            else if (kind == 1)
            {
                var vel = Point(r);
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x) || index < 0 || index >= x.bodies.Length)
                                      return;
                                  var b = x.bodies[index];
                                  var bulb = b ? b.GetComponent<BulbBehaviour>() : null;
                                  if (!bulb || bulb.Broken)
                                      return;
                                  applying = true;
                                  try
                                  {
                                      bulb.Break(vel);
                                  }
                                  finally
                                  {
                                      applying = false;
                                  }
                              });
            }
            else if (kind == 2)
            {
                // Detach PoppedEffect synchronously before Remove destroys x.root!
                GameObject poppedFx = null;
                Texture2D balloonTex = null;
                Vector3 popPos = Vector3.zero;
                if (items.TryGetValue(id, out var x) && index >= 0 && index < x.bodies.Length)
                {
                    var b = x.bodies[index];
                    var balloon = b ? b.GetComponent<BalloonBehaviour>() : null;
                    if (balloon && balloon.PoppedEffect)
                    {
                        poppedFx = balloon.PoppedEffect;
                        popPos = balloon.transform.position;
                        var sr = balloon.GetComponent<SpriteRenderer>();
                        if (sr && sr.sprite)
                            balloonTex = sr.sprite.texture;
                        poppedFx.transform.SetParent(null, true);
                        poppedFx.SetActive(false);
                    }
                }
                if (!poppedFx)
                    return;
                QueueFx(time, () =>
                              {
                                  if (!poppedFx)
                                      return;
                                  poppedFx.transform.position = popPos;
                                  poppedFx.GetOrAddComponent<DebrisComponent>();
                                  poppedFx.SetActive(true);
                                  var ps = poppedFx.GetComponent<ParticleSystem>();
                                  if (ps && balloonTex)
                                  {
                                      var shape = ps.shape;
                                      shape.texture = balloonTex;
                                  }
                                  Destroy(poppedFx, 5f);
                              });
            }
            else if (kind == 3)
            {
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x) || index < 0 || index >= x.bodies.Length)
                                      return;
                                  var b = x.bodies[index];
                                  var win = b ? b.GetComponent<CarWindowBehaviour>() : null;
                                  if (!win || win.IsBroken)
                                      return;
                                  applying = true;
                                  try
                                  {
                                      win.BreakWindow(true);
                                  }
                                  finally
                                  {
                                      applying = false;
                                  }
                              });
            }
            else if (kind == 4 || kind == 5)
            {
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x) || index < 0 || index >= x.bodies.Length)
                                      return;
                                  var b = x.bodies[index];
                                  if (!b)
                                      return;
                                  applying = true;
                                  try
                                  {
                                      if (kind == 4)
                                      {
                                          var tube = b.GetComponent<GlowtubeBehaviour>();
                                          if (tube && !tube.Broken)
                                              tube.Break(Vector2.zero);
                                      }
                                      else
                                      {
                                          var cathode = b.GetComponent<CathodeLightBehaviour>();
                                          if (cathode && !cathode.Broken)
                                              cathode.Break(Vector2.zero);
                                      }
                                  }
                                  finally
                                  {
                                      applying = false;
                                  }
                              });
            }
            else if (kind == 6)
            {
                var pos = Point(r);
                var col = new Color(Number(r, 2f), Number(r, 2f), Number(r, 2f), Number(r, 2f));
                QueueFx(time, () =>
                              {
                                  var prefab = Resources.Load<GameObject>("Prefabs/SyringeExplosion");
                                  if (!prefab)
                                      return;
                                  var go = Instantiate(prefab, (Vector3)pos, Quaternion.identity);
                                  var exp = go ? go.GetComponent<SyringeExplosionBehaviour>() : null;
                                  if (exp)
                                  {
                                      exp.Colour = col;
                                      exp.Liquids = Array.Empty<Liquid>();
                                      exp.Amount = 0f;
                                  }
                              });
            }
        }
    }
}

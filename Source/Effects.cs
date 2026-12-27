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
        int blasts, bloodHits, bolts;
        bool lit;
        float effectsDue, thunderDue;
        int effectBudget;
        readonly Queue<KeyValuePair<float, Action>> pendingFx = new Queue<KeyValuePair<float, Action>>();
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
        }
        bool Budget()
        {
            if (Time.unscaledTime >= effectsDue)
            {
                effectsDue = Time.unscaledTime + .1f;
                effectBudget = 20;
            }
            return effectBudget-- > 0;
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
            if (pendingFx.Count < 512)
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
            blasts = bloodHits = bolts = effectBudget = 0;
            effectsDue = thunderDue = 0;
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
            else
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
        }
    }
}

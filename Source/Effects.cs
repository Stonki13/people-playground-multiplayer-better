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
        float effectsDue, fxDue, decalDue, thunderDue, decalCacheDue;
        int effectBudget, fxBudget, decalBudget, fxSeedCounter;
        readonly Queue<KeyValuePair<float, Action>> pendingFx = new Queue<KeyValuePair<float, Action>>();
        readonly Dictionary<string, DecalDescriptor> decalCache =
            new Dictionary<string, DecalDescriptor>(StringComparer.Ordinal);
        readonly Dictionary<long, float> recentDecals = new Dictionary<long, float>();
        DecalControllerBehaviour[] mapDecals;
        readonly Dictionary<DecalControllerBehaviour, int> mapDecalIndex =
            new Dictionary<DecalControllerBehaviour, int>();
#pragma warning disable 612
        DecalRenderer[] wallDecals;
        readonly Dictionary<DecalRenderer, int> wallDecalIndex =
            new Dictionary<DecalRenderer, int>();
#pragma warning restore 612
        string mapDecalsId;
        static readonly System.Reflection.FieldInfo
            balloonPoppedField = AccessTools.Field(typeof(BalloonBehaviour), "popped"),
            decalPositionsField = AccessTools.Field(typeof(DecalControllerBehaviour), "localDecalPositions"),
#pragma warning disable 612
            decalRendererLoopField = AccessTools.Field(typeof(DecalRenderer), "LoopIndex"),
            decalRendererCountField = AccessTools.Field(typeof(DecalRenderer), "CurrentDecalAmount");
#pragma warning restore 612

        struct FxSeedState
        {
            public bool seeded;
            public UnityEngine.Random.State prevState;
            public int seed;
            public byte extra;
            public int prevCount;
        }

        int NextFxSeed()
        {
            unchecked
            {
                int n = ++fxSeedCounter;
                int s = (n * 73856093) ^ (Time.frameCount * 19349663) ^ 0x5A17D3;
                return s == 0 ? 1 : s;
            }
        }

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
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeforeImpactEffect)),
                        postfix: new HarmonyMethod(typeof(Session), nameof(OnImpactEffect)));
            patch.Patch(AccessTools.Method(typeof(CirculationBehaviour), "CreateBleedingParticle",
                                           new[] { typeof(Vector2), typeof(Vector2), typeof(float), typeof(bool) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeforeBleedingParticle)),
                        postfix: new HarmonyMethod(typeof(Session), nameof(OnBleedingParticle)));
            patch.Patch(AccessTools.Method(typeof(CirculationBehaviour), "CreateDismembermentBloodParticle"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeforeDismembermentBlood)),
                        postfix: new HarmonyMethod(typeof(Session), nameof(OnDismembermentBlood)));
            patch.Patch(AccessTools.Method(typeof(LimbBehaviour), "Crush"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(OnLimbCrush)),
                        postfix: new HarmonyMethod(typeof(Session), nameof(AfterLimbCrush)));
            patch.Patch(AccessTools.Method(typeof(PhysicalBehaviour), "Decal",
                                           new[] { typeof(DecalInstruction) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaDecal)));
            patch.Patch(AccessTools.Method(typeof(DecalControllerBehaviour), "Decal",
                                           new[] { typeof(DecalInstruction) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeforeDecalController)),
                        postfix: new HarmonyMethod(typeof(Session), nameof(AfterDecalController)));
#pragma warning disable 612
            patch.Patch(AccessTools.Method(typeof(DecalRenderer), "Decal",
                                           new[] { typeof(DecalInstruction) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeforeWallDecal)),
                        postfix: new HarmonyMethod(typeof(Session), nameof(AfterWallDecal)));
#pragma warning restore 612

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

        bool DecalBudget()
        {
            if (Time.unscaledTime >= decalDue)
            {
                decalDue = Time.unscaledTime + .1f;
                decalBudget = 64;
            }
            return decalBudget-- > 0;
        }

        static string TransformPath(Transform t)
        {
            if (!t)
                return "";
            var stack = new List<string>(8);
            for (var cur = t; cur != null; cur = cur.parent)
                stack.Add(cur.name);
            stack.Reverse();
            return string.Join("/", stack.ToArray());
        }

        void EnsureMapDecals()
        {
            string current = MapLoaderBehaviour.CurrentMap ? MapLoaderBehaviour.CurrentMap.UniqueIdentity : null;
            if (string.IsNullOrEmpty(current) ||
                (mapDecalsId == current && mapDecals != null && wallDecals != null))
                return;
            mapDecalsId = current;
            mapDecalIndex.Clear();
            wallDecalIndex.Clear();
            var all = UnityEngine.Object.FindObjectsOfType<DecalControllerBehaviour>();
            var list = new List<KeyValuePair<string, DecalControllerBehaviour>>();
            for (int i = 0; i < all.Length; i++)
            {
                var c = all[i];
                if (!c || c.GetComponentInParent<SerialiseInstructions>() ||
                    c.GetComponentInParent<DebrisComponent>() || ids.ContainsKey(c.transform.root.gameObject))
                    continue;
                var pos = c.transform.position;
                string desc = c.DecalDescriptor ? c.DecalDescriptor.name : "";
                string sortKey = TransformPath(c.transform) + "|" +
                                 Mathf.RoundToInt(pos.x * 100f).ToString(
                                     System.Globalization.CultureInfo.InvariantCulture) + "|" +
                                 Mathf.RoundToInt(pos.y * 100f).ToString(
                                     System.Globalization.CultureInfo.InvariantCulture) + "|" + desc;
                list.Add(new KeyValuePair<string, DecalControllerBehaviour>(sortKey, c));
            }
            list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            mapDecals = new DecalControllerBehaviour[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                mapDecals[i] = list[i].Value;
                mapDecalIndex[list[i].Value] = i;
            }

#pragma warning disable 612
            var allWalls = UnityEngine.Object.FindObjectsOfType<DecalRenderer>();
            var wallList = new List<KeyValuePair<string, DecalRenderer>>();
            for (int i = 0; i < allWalls.Length; i++)
            {
                var w = allWalls[i];
                if (!w || w.GetComponentInParent<SerialiseInstructions>() ||
                    w.GetComponentInParent<DebrisComponent>() || ids.ContainsKey(w.transform.root.gameObject))
                    continue;
                var pos = w.transform.position;
                string desc = w.DecalType ? w.DecalType.name : "";
                string sortKey = TransformPath(w.transform) + "|" +
                                 Mathf.RoundToInt(pos.x * 100f).ToString(
                                     System.Globalization.CultureInfo.InvariantCulture) + "|" +
                                 Mathf.RoundToInt(pos.y * 100f).ToString(
                                     System.Globalization.CultureInfo.InvariantCulture) + "|" + desc;
                wallList.Add(new KeyValuePair<string, DecalRenderer>(sortKey, w));
            }
            wallList.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            wallDecals = new DecalRenderer[wallList.Count];
            for (int i = 0; i < wallList.Count; i++)
            {
                wallDecals[i] = wallList[i].Value;
                wallDecalIndex[wallList[i].Value] = i;
            }
#pragma warning restore 612
        }

        bool TryLocateChildComponent<T>(T comp, out int id, out int childIndex) where T : Component
        {
            id = -1;
            childIndex = -1;
            if (!comp)
                return false;
            var root = comp.transform.root.gameObject;
            if (!ids.TryGetValue(root, out id) || !items.TryGetValue(id, out var item) || !item.root)
                return false;
            childIndex = Array.IndexOf(item.root.GetComponentsInChildren<T>(true), comp);
            return childIndex >= 0;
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

        static void BeforeImpactEffect(PhysicalBehaviour __instance, Vector2 __0, Vector2 __1, float __2,
                                       out FxSeedState __state)
        {
            __state = default;
            if (!Online || !Main.Host || Main.applying || !__instance)
                return;
            if (__1.sqrMagnitude <= float.Epsilon || float.IsNaN(__2))
                return;
            __state.prevState = UnityEngine.Random.state;
            __state.seed = Main.NextFxSeed();
            __state.seeded = true;
            UnityEngine.Random.InitState(__state.seed);
        }

        static void OnImpactEffect(PhysicalBehaviour __instance, Vector2 __0, Vector2 __1, float __2,
                                   FxSeedState __state)
        {
            if (__state.seeded)
                UnityEngine.Random.state = __state.prevState;
            if (!Online || !Main.Host || Main.applying || !__instance)
                return;
            if (__1.sqrMagnitude <= float.Epsilon || float.IsNaN(__2))
                return;
            if (!Main.TryLocatePart(__instance, out int id, out int index))
                return;
            if (!Main.FxBudget())
                return;
            float size = Mathf.Clamp(__2, 0.05f, 10f);
            int seed = __state.seeded ? __state.seed : Main.NextFxSeed();
            Main.Send(ImpactFx, w =>
                                {
                                    w.Write(Finite(Time.unscaledTime, 1e9f));
                                    w.Write(id);
                                    w.Write(index);
                                    Point(w, __0);
                                    Point(w, __1);
                                    w.Write(Finite(size, 20f));
                                    w.Write(seed);
                                });
        }

        static void BeforeBleedingParticle(CirculationBehaviour __instance, out FxSeedState __state)
        {
            __state = default;
            __state.extra = __instance ? __instance.BleedingPointCount : (byte)255;
            if (!Online || !Main.Host || Main.applying || !__instance || !__instance.Limb)
                return;
            __state.prevState = UnityEngine.Random.state;
            __state.seed = Main.NextFxSeed();
            __state.seeded = true;
            UnityEngine.Random.InitState(__state.seed);
        }

        static void OnBleedingParticle(CirculationBehaviour __instance, Vector2 __0, Vector2 __1,
                                       float __2, bool __3, FxSeedState __state)
        {
            if (__state.seeded)
                UnityEngine.Random.state = __state.prevState;
            if (!Online || !Main.Host || Main.applying || !__instance || !__instance.Limb)
                return;
            if (__instance.BleedingPointCount <= __state.extra)
                return;
            if (!Main.TryLocateLimb(__instance.Limb, out int id, out int index))
                return;
            if (!Main.FxBudget())
                return;
            var t = __instance.transform;
            Vector2 localPos = t.InverseTransformPoint(__0);
            Vector2 localDir = t.InverseTransformDirection(__1);
            float laminarity = Mathf.Clamp(__2, 0f, 10f);
            int seed = __state.seeded ? __state.seed : Main.NextFxSeed();
            Main.Send(BleedPoint, w =>
                                  {
                                      w.Write(Finite(Time.unscaledTime, 1e9f));
                                      w.Write(id);
                                      w.Write(index);
                                      Point(w, localPos);
                                      Point(w, localDir);
                                      w.Write(Finite(laminarity, 20f));
                                      w.Write(__3);
                                      w.Write(seed);
                                  });
        }

        static void BeforeDismembermentBlood(CirculationBehaviour __instance, out FxSeedState __state)
        {
            __state = default;
            if (!Online || !Main.Host || Main.applying || !__instance || !__instance.Limb)
                return;
            if (__instance.Limb.IsAndroid || !__instance.Limb.HasJoint)
                return;
            __state.prevState = UnityEngine.Random.state;
            __state.seed = Main.NextFxSeed();
            __state.seeded = true;
            UnityEngine.Random.InitState(__state.seed);
        }

        static void OnDismembermentBlood(CirculationBehaviour __instance, FxSeedState __state)
        {
            if (__state.seeded)
                UnityEngine.Random.state = __state.prevState;
            if (!Online || !Main.Host || Main.applying || !__instance || !__instance.Limb)
                return;
            if (__instance.Limb.IsAndroid || !__instance.Limb.HasJoint)
                return;
            if (!Main.TryLocateLimb(__instance.Limb, out int id, out int index))
                return;
            int seed = __state.seeded ? __state.seed : Main.NextFxSeed();
            Main.Send(DismemberFx, w =>
                                   {
                                       w.Write(Finite(Time.unscaledTime, 1e9f));
                                       w.Write(id);
                                       w.Write(index);
                                       w.Write((byte)0);
                                       w.Write(seed);
                                   });
        }

        static bool OnLimbCrush(LimbBehaviour __instance, out FxSeedState __state)
        {
            __state = default;
            if (IsReplica)
                return Main.applying;
            if (!Online || !Main.Host || Main.applying || !__instance || !__instance.PhysicalBehaviour)
                return true;
            if (__instance.PhysicalBehaviour.isDisintegrated || __instance.ImmuneToDamage)
                return true;
            if (!Main.TryLocateLimb(__instance, out int id, out int index))
                return true;
            __state.prevState = UnityEngine.Random.state;
            __state.seed = Main.NextFxSeed();
            __state.seeded = true;
            UnityEngine.Random.InitState(__state.seed);
            Vector2 worldPos = __instance.transform.position;
            int seed = __state.seed;
            Main.Send(DismemberFx, w =>
                                   {
                                       w.Write(Finite(Time.unscaledTime, 1e9f));
                                       w.Write(id);
                                       w.Write(index);
                                       w.Write((byte)1);
                                       Point(w, worldPos);
                                       w.Write(seed);
                                   });
            return true;
        }

        static void AfterLimbCrush(FxSeedState __state)
        {
            if (__state.seeded)
                UnityEngine.Random.state = __state.prevState;
        }

        static bool BlockReplicaDecal() => !IsReplica || Main.applying;

        static bool BeforeDecalController(DecalControllerBehaviour __instance, DecalInstruction __0,
                                          out FxSeedState __state)
        {
            __state = default;
            if (IsReplica)
                return Main.applying;
            if (!Online || !Main.Host || Main.applying || !__instance || !__0.type ||
                string.IsNullOrEmpty(__0.type.name))
                return true;
            if (!UserPreferenceManager.Current.Decals || __instance.DecalDescriptor != __0.type)
                return true;
            var list = decalPositionsField?.GetValue(__instance) as List<Vector2>;
            __state.prevCount = list != null ? list.Count : -1;
            __state.prevState = UnityEngine.Random.state;
            __state.seed = Main.NextFxSeed();
            __state.seeded = true;
            UnityEngine.Random.InitState(__state.seed);
            return true;
        }

        static void AfterDecalController(DecalControllerBehaviour __instance, DecalInstruction __0,
                                         FxSeedState __state)
        {
            if (!__state.seeded)
                return;
            UnityEngine.Random.state = __state.prevState;
            if (!Online || !Main.Host || Main.applying || !__instance || !__0.type ||
                string.IsNullOrEmpty(__0.type.name))
                return;
            var list = decalPositionsField?.GetValue(__instance) as List<Vector2>;
            if (list != null && __state.prevCount >= 0 && list.Count <= __state.prevCount)
                return;

            byte targetKind;
            int idOrMapIdx, partIdx;
            Vector2 localPos;
            var phys = __instance.GetComponent<PhysicalBehaviour>();
            if (phys && Main.TryLocatePart(phys, out int id, out int idx))
            {
                if (!phys.DisplayBloodDecals)
                    return;
                targetKind = 0;
                idOrMapIdx = id;
                partIdx = idx;
                localPos = phys.transform.InverseTransformPoint(__0.globalPosition);
            }
            else
            {
                Main.EnsureMapDecals();
                if (!Main.mapDecalIndex.TryGetValue(__instance, out int mapIdx))
                    return;
                targetKind = 1;
                idOrMapIdx = mapIdx;
                partIdx = 0;
                localPos = __instance.transform.InverseTransformPoint(__0.globalPosition);
            }

            int qx = Mathf.RoundToInt(Finite(localPos.x, 10000f) * 20f);
            int qy = Mathf.RoundToInt(Finite(localPos.y, 10000f) * 20f);
            long key = ((long)targetKind << 60) ^ ((long)(idOrMapIdx & 0xFFFFF) << 40) ^
                       ((long)(partIdx & 0xFFF) << 28) ^ ((long)(qx & 0x3FFF) << 14) ^ (uint)(qy & 0x3FFF);
            float now = Time.unscaledTime;
            if (Main.recentDecals.TryGetValue(key, out float last) && now - last < 0.01f)
                return;
            if (!Main.DecalBudget())
                return;
            if (Main.recentDecals.Count > 512)
                Main.recentDecals.Clear();
            Main.recentDecals[key] = now;

            float size = Mathf.Clamp(Finite(__0.size, 10f), 0.05f, 10f);
            Color color = __0.colourMultiplier;
            string name = __0.type.name;
            int seed = __state.seed;
            Main.Send(DecalFx, w =>
                               {
                                   w.Write(Finite(now, 1e9f));
                                   w.Write(targetKind);
                                   w.Write(idOrMapIdx);
                                   w.Write(partIdx);
                                   w.Write(name);
                                   Point(w, localPos);
                                   w.Write(size);
                                   w.Write(Finite(color.r, 2f));
                                   w.Write(Finite(color.g, 2f));
                                   w.Write(Finite(color.b, 2f));
                                   w.Write(Finite(color.a, 2f));
                                   w.Write(seed);
                               });
        }

#pragma warning disable 612
        static bool BeforeWallDecal(DecalRenderer __instance, DecalInstruction __0, out FxSeedState __state)
#pragma warning restore 612
        {
            __state = default;
            if (IsReplica)
                return Main.applying;
            if (!Online || !Main.Host || Main.applying || !__instance || !__0.type ||
                string.IsNullOrEmpty(__0.type.name))
                return true;
            if (__instance.DecalType != __0.type)
                return true;
            int prevLoop = decalRendererLoopField != null ? (int)decalRendererLoopField.GetValue(__instance) : -1;
            int prevCount = decalRendererCountField != null ? (int)decalRendererCountField.GetValue(__instance) : -1;
            __state.prevCount = (prevCount << 16) ^ (prevLoop & 0xFFFF);
            __state.prevState = UnityEngine.Random.state;
            __state.seed = Main.NextFxSeed();
            __state.seeded = true;
            UnityEngine.Random.InitState(__state.seed);
            return true;
        }

#pragma warning disable 612
        static void AfterWallDecal(DecalRenderer __instance, DecalInstruction __0, FxSeedState __state)
#pragma warning restore 612
        {
            if (!__state.seeded)
                return;
            UnityEngine.Random.state = __state.prevState;
            if (!Online || !Main.Host || Main.applying || !__instance || !__0.type ||
                string.IsNullOrEmpty(__0.type.name))
                return;
            int curLoop = decalRendererLoopField != null ? (int)decalRendererLoopField.GetValue(__instance) : -1;
            int curCount = decalRendererCountField != null ? (int)decalRendererCountField.GetValue(__instance) : -1;
            if (((curCount << 16) ^ (curLoop & 0xFFFF)) == __state.prevCount)
                return;

            Main.EnsureMapDecals();
            if (!Main.wallDecalIndex.TryGetValue(__instance, out int wallIdx))
                return;

            Vector2 worldPos = __0.globalPosition;
            int qx = Mathf.RoundToInt(Finite(worldPos.x, 10000f) * 20f);
            int qy = Mathf.RoundToInt(Finite(worldPos.y, 10000f) * 20f);
            long key = (2L << 60) ^ ((long)(wallIdx & 0xFFFFF) << 40) ^ ((long)(qx & 0x3FFF) << 14) ^
                       (uint)(qy & 0x3FFF);
            float now = Time.unscaledTime;
            if (Main.recentDecals.TryGetValue(key, out float last) && now - last < 0.01f)
                return;
            if (!Main.DecalBudget())
                return;
            if (Main.recentDecals.Count > 512)
                Main.recentDecals.Clear();
            Main.recentDecals[key] = now;

            float size = Mathf.Clamp(Finite(__0.size, 10f), 0.05f, 10f);
            Color color = __0.colourMultiplier;
            string name = __0.type.name;
            int seed = __state.seed;
            Main.Send(DecalFx, w =>
                               {
                                   w.Write(Finite(now, 1e9f));
                                   w.Write((byte)2);
                                   w.Write(wallIdx);
                                   w.Write(0);
                                   w.Write(name);
                                   Point(w, worldPos);
                                   w.Write(size);
                                   w.Write(Finite(color.r, 2f));
                                   w.Write(Finite(color.g, 2f));
                                   w.Write(Finite(color.b, 2f));
                                   w.Write(Finite(color.a, 2f));
                                   w.Write(seed);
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
            if (Main.TryLocateChildComponent(__instance, out int id, out int index))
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
            if (Main.TryLocateChildComponent(__instance, out int id, out int index))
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
            if (!Online || !Main.Host || Main.applying || !__instance || __instance.IsBroken)
                return true;
            if (Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Time.unscaledTime);
                                        w.Write((byte)3);
                                        w.Write(id);
                                        w.Write(index);
                                        w.Write(__0);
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
            if (Main.TryLocateChildComponent(__instance, out int id, out int index))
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
            if (Main.TryLocateChildComponent(__instance, out int id, out int index))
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
            if (Main.TryLocateChildComponent(__instance, out int id, out int index))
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
            mapDecals = null;
            mapDecalIndex.Clear();
            wallDecals = null;
            wallDecalIndex.Clear();
            mapDecalsId = null;
            blasts = bloodHits = bolts = effectBudget = fxBudget = decalBudget = fxSeedCounter = 0;
            effectsDue = fxDue = decalDue = thunderDue = decalCacheDue = 0;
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
                            applying = true;
                            try
                            {
                                var fx = PoolGenerator.Instance.RequestPrefab(
                                    limb.Person.PoolableImpactEffect, point);
                                if (fx)
                                {
                                    fx.transform.right = dir;
                                    bloodHits++;
                                }
                            }
                            finally
                            {
                                applying = false;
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
                int seed = r.ReadInt32();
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
                                  var prevState = UnityEngine.Random.state;
                                  UnityEngine.Random.InitState(seed);
                                  applying = true;
                                  try
                                  {
                                      phys.CreateImpactEffect(pos, dir, size);
                                  }
                                  finally
                                  {
                                      applying = false;
                                      UnityEngine.Random.state = prevState;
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
                int seed = r.ReadInt32();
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
                                  var prevState = UnityEngine.Random.state;
                                  UnityEngine.Random.InitState(seed);
                                  applying = true;
                                  try
                                  {
                                      circ.CreateBleedingParticle(worldPos, worldDir, laminarity, makeSound);
                                  }
                                  finally
                                  {
                                      applying = false;
                                      UnityEngine.Random.state = prevState;
                                  }
                              });
            }
            else if (op == DismemberFx)
            {
                int id = r.ReadInt32(), index = r.ReadInt32();
                byte kind = r.ReadByte();
                Vector2 worldPos = kind == 1 ? Point(r) : Vector2.zero;
                int seed = r.ReadInt32();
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
                                      var prevState = UnityEngine.Random.state;
                                      UnityEngine.Random.InitState(seed);
                                      applying = true;
                                      try
                                      {
                                          circ.CreateDismembermentBloodParticle();
                                      }
                                      finally
                                      {
                                          applying = false;
                                          UnityEngine.Random.state = prevState;
                                      }
                                  }
                                  else if (kind == 1)
                                  {
                                      if (UserPreferenceManager.Current.GorelessMode)
                                          return;
                                      if (!limb.Person || !limb.Person.BloodExplosionPrefab)
                                          return;
                                      var prevState = UnityEngine.Random.state;
                                      UnityEngine.Random.InitState(seed);
                                      applying = true;
                                      try
                                      {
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
                                      finally
                                      {
                                          applying = false;
                                          UnityEngine.Random.state = prevState;
                                      }
                                  }
                              });
            }
            else if (op == DecalFx)
            {
                byte targetKind = r.ReadByte();
                int idOrMapIdx = r.ReadInt32(), partIdx = r.ReadInt32();
                string descName = r.ReadString();
                if (descName.Length > 160)
                    return;
                var localPos = Point(r);
                float size = Number(r, 20f);
                var color = new Color(Number(r, 2f), Number(r, 2f), Number(r, 2f), Number(r, 2f));
                int seed = r.ReadInt32();
                QueueFx(time, () =>
                              {
                                  if (!UserPreferenceManager.Current.Decals)
                                      return;
                                  var desc = ResolveDecal(descName);
                                  if (!desc)
                                      return;
                                  if (targetKind == 0)
                                  {
                                      if (!items.TryGetValue(idOrMapIdx, out var x) || partIdx < 0 ||
                                          partIdx >= x.parts.Length)
                                          return;
                                      var phys = x.parts[partIdx];
                                      if (!phys || !phys.DisplayBloodDecals)
                                          return;
                                      Vector2 worldPos = phys.transform.TransformPoint(localPos);
                                      var instruction = new DecalInstruction(desc, worldPos, color, size);
                                      var prevState = UnityEngine.Random.state;
                                      UnityEngine.Random.InitState(seed);
                                      applying = true;
                                      try
                                      {
                                          phys.gameObject.SendMessage("Decal", instruction,
                                                                      SendMessageOptions.DontRequireReceiver);
                                      }
                                      finally
                                      {
                                          applying = false;
                                          UnityEngine.Random.state = prevState;
                                      }
                                  }
                                  else if (targetKind == 1)
                                  {
                                      EnsureMapDecals();
                                      if (mapDecals == null || idOrMapIdx < 0 || idOrMapIdx >= mapDecals.Length)
                                          return;
                                      var ctrl = mapDecals[idOrMapIdx];
                                      if (!ctrl)
                                          return;
                                      Vector2 worldPos = ctrl.transform.TransformPoint(localPos);
                                      var instruction = new DecalInstruction(desc, worldPos, color, size);
                                      var prevState = UnityEngine.Random.state;
                                      UnityEngine.Random.InitState(seed);
                                      applying = true;
                                      try
                                      {
                                          ctrl.Decal(instruction);
                                      }
                                      finally
                                      {
                                          applying = false;
                                          UnityEngine.Random.state = prevState;
                                      }
                                  }
                                  else if (targetKind == 2)
                                  {
                                      EnsureMapDecals();
                                      if (wallDecals == null || idOrMapIdx < 0 || idOrMapIdx >= wallDecals.Length)
                                          return;
                                      var wall = wallDecals[idOrMapIdx];
                                      if (!wall)
                                          return;
                                      var instruction = new DecalInstruction(desc, localPos, color, size);
                                      var prevState = UnityEngine.Random.state;
                                      UnityEngine.Random.InitState(seed);
                                      applying = true;
                                      try
                                      {
                                          wall.Decal(instruction);
                                      }
                                      finally
                                      {
                                          applying = false;
                                          UnityEngine.Random.state = prevState;
                                      }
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
                                  if (!items.TryGetValue(id, out var x) || !x.root || index < 0)
                                      return;
                                  var bulbs = x.root.GetComponentsInChildren<BulbBehaviour>(true);
                                  if (index >= bulbs.Length)
                                      return;
                                  var bulb = bulbs[index];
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
                if (items.TryGetValue(id, out var x) && x.root && index >= 0)
                {
                    var balloons = x.root.GetComponentsInChildren<BalloonBehaviour>(true);
                    var balloon = index < balloons.Length ? balloons[index] : null;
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
                bool withEffects = r.BaseStream.Position < r.BaseStream.Length ? r.ReadBoolean() : true;
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x) || !x.root || index < 0)
                                      return;
                                  var windows = x.root.GetComponentsInChildren<CarWindowBehaviour>(true);
                                  if (index >= windows.Length)
                                      return;
                                  var win = windows[index];
                                  if (!win || win.IsBroken)
                                      return;
                                  applying = true;
                                  try
                                  {
                                      win.BreakWindow(withEffects);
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
                                  if (!items.TryGetValue(id, out var x) || !x.root || index < 0)
                                      return;
                                  applying = true;
                                  try
                                  {
                                      if (kind == 4)
                                      {
                                          var tubes = x.root.GetComponentsInChildren<GlowtubeBehaviour>(true);
                                          if (index < tubes.Length && tubes[index] && !tubes[index].Broken)
                                              tubes[index].Break(Vector2.zero);
                                      }
                                      else
                                      {
                                          var cathodes =
                                              x.root.GetComponentsInChildren<CathodeLightBehaviour>(true);
                                          if (index < cathodes.Length && cathodes[index] &&
                                              !cathodes[index].Broken)
                                              cathodes[index].Break(Vector2.zero);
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

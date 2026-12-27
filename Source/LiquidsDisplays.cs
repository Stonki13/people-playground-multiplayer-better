using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        const byte LiquidFx = 44;
        const byte DisplaySync = 45;

        const byte LiquidKindContainer = 1;
        const byte LiquidKindCtrl = 2;
        const byte LiquidKindHoles = 3;

        const byte DisplayKindTmp = 1;
        const byte DisplayKindNixie = 2;
        const byte DisplayKindReactor = 3;

        const int MaxContainersPerItem = 64;
        const int MaxCtrlsPerItem = 32;
        const int MaxLeaksPerItem = 32;
        const int MaxHolesPerLeak = 32;
        const int MaxTmpPerItem = 32;
        const int MaxNixiesPerItem = 16;
        const int MaxNixieDigits = 16;
        const int MaxReactorsPerItem = 8;
        const int MaxDisplayTextLen = 1024;
        const int MaxLiquidDisplayPacketBytes = 40000;

        static bool IsLiquidDisplayOp(byte op) => op == LiquidFx || op == DisplaySync;

        static bool applyingLiquidSync;
        static bool applyingDisplaySync;

        // Cached reflection for TMPro.TMP_Text (Unity.TextMeshPro.dll is not referenced at compile time).
        static Type ldTmpTextType;
        static PropertyInfo ldTmpTextProp, ldTmpColorProp, ldTmpEnabledProp, ldTmpRichTextProp;

        // Cached reflection for BloodContainer internals.
        static FieldInfo bcColorCachedField;
        static FieldInfo bcCachedColorField;
        static MethodInfo bcTotalSetter;

        // Cached reflection for LiquidContainerLeakingBehaviour internals.
        static FieldInfo leakHolesField;
        static MethodInfo leakCreateHoleMethod;

        // Cached reflection for ReactorA5DisplayBehaviour internals.
        static FieldInfo[] reactorColorFields;

        // Cached reflection for GaugeBehaviour.GaugeCenter (skip static gauge dial labels).
        static FieldInfo gaugeCenterField;

        static bool nixiePropReady;
        static int nixieDigitPropId;
        static MaterialPropertyBlock nixieBlock;

        static readonly Dictionary<NixieTubeBehaviour, int> nixieLastHostValue =
            new Dictionary<NixieTubeBehaviour, int>();

        static void EnsureNixieProp()
        {
            if (nixiePropReady)
                return;
            nixiePropReady = true;
            nixieDigitPropId = ShaderProperties.Get("_DigitIndex");
            nixieBlock = new MaterialPropertyBlock();
        }

        void PatchLiquidsDisplays(Harmony patch)
        {
            ldTmpTextType = AccessTools.TypeByName("TMPro.TMP_Text");
            if (ldTmpTextType != null)
            {
                ldTmpTextProp = AccessTools.Property(ldTmpTextType, "text");
                ldTmpColorProp = AccessTools.Property(ldTmpTextType, "color");
                ldTmpEnabledProp = AccessTools.Property(ldTmpTextType, "enabled");
                ldTmpRichTextProp = AccessTools.Property(ldTmpTextType, "richText");
            }

            bcColorCachedField = AccessTools.Field(typeof(BloodContainer), "isComputedColourCached");
            bcCachedColorField = AccessTools.Field(typeof(BloodContainer), "cachedComputedColour");
            var totalProp = AccessTools.Property(typeof(BloodContainer), "TotalLiquidAmount");
            bcTotalSetter = totalProp != null ? totalProp.GetSetMethod(true) : null;

            leakHolesField = AccessTools.Field(typeof(LiquidContainerLeakingBehaviour), "holes");
            leakCreateHoleMethod = AccessTools.Method(typeof(LiquidContainerLeakingBehaviour), "CreateHole",
                                                      new[] { typeof(Vector2), typeof(Vector2), typeof(float) });

            reactorColorFields = new[]
            {
                AccessTools.Field(typeof(ReactorA5DisplayBehaviour), "wire1Col"),
                AccessTools.Field(typeof(ReactorA5DisplayBehaviour), "wire2Col"),
                AccessTools.Field(typeof(ReactorA5DisplayBehaviour), "wire3Col"),
                AccessTools.Field(typeof(ReactorA5DisplayBehaviour), "wire4Col"),
                AccessTools.Field(typeof(ReactorA5DisplayBehaviour), "vacuumChamberCol"),
                AccessTools.Field(typeof(ReactorA5DisplayBehaviour), "connectorCol"),
                AccessTools.Field(typeof(ReactorA5DisplayBehaviour), "baseCol")
            };

            gaugeCenterField = AccessTools.Field(typeof(GaugeBehaviour), "GaugeCenter");

            // Block unsynced local liquid mutations/draining on Guest replicas (skip CirculationBehaviour).
            TryPatch(patch, AccessTools.Method(typeof(BloodContainer), "AddLiquid",
                                               new[] { typeof(Liquid), typeof(float) }),
                     nameof(BeforeReplicaLiquidFloatOp));
            TryPatch(patch, AccessTools.Method(typeof(BloodContainer), "RemoveLiquid",
                                               new[] { typeof(Liquid), typeof(float) }),
                     nameof(BeforeReplicaLiquidFloatOp));
            TryPatch(patch, AccessTools.Method(typeof(BloodContainer), "Drain", new[] { typeof(float) }),
                     nameof(BeforeReplicaLiquidVoidOp));
            TryPatch(patch, AccessTools.Method(typeof(BloodContainer), "DeleteEmptyLiquidEntries"),
                     nameof(BeforeReplicaLiquidVoidOp));

            // Block unsynced leaking hole creation/repair/draining on Guest; keep hole visuals running.
            TryPatch(patch, AccessTools.Method(typeof(LiquidContainerLeakingBehaviour), "Shot"),
                     nameof(BeforeReplicaLeakOp));
            TryPatch(patch, AccessTools.Method(typeof(LiquidContainerLeakingBehaviour), "ExitShot"),
                     nameof(BeforeReplicaLeakOp));
            TryPatch(patch, AccessTools.Method(typeof(LiquidContainerLeakingBehaviour), "Unstabbed"),
                     nameof(BeforeReplicaLeakOp));
            TryPatch(patch, leakCreateHoleMethod, nameof(BeforeReplicaLeakOp));
            TryPatch(patch, AccessTools.Method(typeof(LiquidContainerLeakingBehaviour), "Repair"),
                     nameof(BeforeReplicaLeakOp));
            TryPatch(patch, AccessTools.Method(typeof(LiquidContainerHoleBehaviour), "FixedUpdate"),
                     nameof(BeforeReplicaHoleFixedUpdate));
            TryPatch(patch, AccessTools.Method(typeof(LiquidContainerHoleBehaviour), "OnParticleCollide"),
                     nameof(BeforeReplicaBlock));
            TryPatch(patch, AccessTools.Method(typeof(BloodTankBehaviour), "OnParticleCollide"),
                     nameof(BeforeReplicaBlock));
            TryPatch(patch, AccessTools.Method(typeof(LiquidOutletBehaviour), "OnParticleCollide"),
                     nameof(BeforeReplicaBlock));

            // Suppress divergent local display overwrites on Guest replicas.
            TryPatch(patch, AccessTools.Method(typeof(SpeedometerBehaviour), "SetText"),
                     nameof(BeforeReplicaDisplayBlock));
            TryPatch(patch, AccessTools.Method(typeof(ThermometerBehaviour), "FixedUpdate"),
                     nameof(BeforeReplicaDisplayBlock));
            TryPatch(patch, AccessTools.Method(typeof(LiquidentifierBehaviour), "Update"),
                     nameof(BeforeReplicaDisplayBlock));
            TryPatch(patch, AccessTools.Method(typeof(LiquidentifierBehaviour), "IdentificationRoutine"),
                     nameof(BeforeReplicaDisplayBlock));
            TryPatch(patch, AccessTools.Method(typeof(LiquidentifierBehaviour), "FlushRoutine"),
                     nameof(BeforeReplicaDisplayBlock));
            TryPatch(patch, AccessTools.Method(typeof(LiquidCanisterBehaviour), "UpdateText"),
                     nameof(BeforeReplicaDisplayBlock));
            TryPatch(patch, AccessTools.Method(typeof(CardiopulmonaryBypassMachineBehaviour), "UpdateStatusText"),
                     nameof(BeforeReplicaDisplayBlock));
            TryPatch(patch, AccessTools.Method(typeof(DisplayBehaviour), "OnWillRenderObject"),
                     nameof(BeforeReplicaDisplayBlock));
            TryPatch(patch, AccessTools.Method(typeof(DisplayBehaviour), "UpdateDisplay"),
                     nameof(BeforeReplicaDisplayBlock));
            TryPatch(patch, AccessTools.Method(typeof(DisplayBehaviour), "UpdateActivation"),
                     nameof(BeforeReplicaDisplayBlock));
            TryPatch(patch, AccessTools.Method(typeof(KeyTriggerBehaviour), "UpdateKey"),
                     nameof(BeforeReplicaDisplayBlock));
            TryPatch(patch, AccessTools.Method(typeof(ReactorA5DisplayBehaviour), "Update"),
                     nameof(BeforeReplicaDisplayBlock));

            var nixieSet = AccessTools.Method(typeof(NixieTubeBehaviour), "SetValue", new[] { typeof(int) });
            if (nixieSet != null)
            {
                patch.Patch(nixieSet,
                            prefix: new HarmonyMethod(typeof(Session), nameof(BeforeReplicaDisplayBlock)),
                            postfix: new HarmonyMethod(typeof(Session), nameof(AfterNixieSetValue)));
            }
        }

        static void TryPatch(Harmony patch, MethodBase target, string prefixName)
        {
            if (target != null)
                patch.Patch(target, prefix: new HarmonyMethod(typeof(Session), prefixName));
        }

        static bool BeforeReplicaLiquidFloatOp(BloodContainer __instance, ref float __result)
        {
            if (IsReplica && !applyingLiquidSync && __instance && !(__instance is CirculationBehaviour))
            {
                __result = 0f;
                return false;
            }
            return true;
        }

        static bool BeforeReplicaLiquidVoidOp(BloodContainer __instance)
        {
            if (IsReplica && !applyingLiquidSync && __instance && !(__instance is CirculationBehaviour))
                return false;
            return true;
        }

        static bool BeforeReplicaLeakOp()
        {
            return !(IsReplica && !applyingLiquidSync);
        }

        static bool BeforeReplicaBlock()
        {
            return !IsReplica;
        }

        static bool BeforeReplicaDisplayBlock()
        {
            return !(IsReplica && !applyingDisplaySync);
        }

        static void AfterNixieSetValue(NixieTubeBehaviour __instance, int number)
        {
            if (!Online || !Main.Host || !__instance)
                return;
            nixieLastHostValue[__instance] = number;
        }

        // Visual-only leaking stream update on Guest (no Source.Drain).
        static bool BeforeReplicaHoleFixedUpdate(LiquidContainerHoleBehaviour __instance)
        {
            if (!IsReplica)
                return true;
            if (!__instance || !__instance.Source)
                return false;
            var src = __instance.Source;
            float speed = src.MeasuredPressure * __instance.ForceMultiplier + 0.5f;
            if (__instance.PhysicalParticles)
                __instance.PhysicalParticles.SpawningChance = 0f;
            bool submerged = __instance.WaterPuffParticles &&
                             WaterBehaviour.IsPointUnderWater(__instance.WaterPuffParticles.transform.position);
            bool hasLiquid = src.TotalLiquidAmount > __instance.DrainRate;
            Color col = src.GetComputedColor(Color.clear);

            if (submerged)
            {
                if (__instance.WaterPuffParticles)
                {
                    var em = __instance.WaterPuffParticles.emission;
                    var main = __instance.WaterPuffParticles.main;
                    main.startColor = col;
                    em.rateOverTimeMultiplier = hasLiquid ? 1f : 0f;
                    em.rateOverDistanceMultiplier = hasLiquid ? 3f : 0f;
                    if (!__instance.WaterPuffParticles.isPlaying)
                        __instance.WaterPuffParticles.Play();
                }
                if (__instance.LiquidParticles && __instance.LiquidParticles.isPlaying)
                    __instance.LiquidParticles.Stop();
            }
            else
            {
                if (__instance.LiquidParticles)
                {
                    var em = __instance.LiquidParticles.emission;
                    var main = __instance.LiquidParticles.main;
                    main.startColor = col;
                    main.startSpeedMultiplier = speed;
                    em.rateOverTimeMultiplier = hasLiquid ? 16f : 0f;
                    if (!__instance.LiquidParticles.isPlaying)
                        __instance.LiquidParticles.Play();
                }
                if (__instance.PhysicalParticles)
                {
                    __instance.PhysicalParticles.DecalColourMultiplier = col;
                    __instance.PhysicalParticles.EjectionForce = new Vector2(0.25f, 0.3f) * speed;
                    if (hasLiquid)
                        __instance.PhysicalParticles.CreateParticle();
                }
                if (__instance.WaterPuffParticles && __instance.WaterPuffParticles.isPlaying)
                    __instance.WaterPuffParticles.Stop();
            }
            return false;
        }

        // ---- Caches ----

        sealed class ContainerState
        {
            public BloodContainer container;
            public SyringeBehaviour syringe;
            public BloodTankBehaviour tank;
            public LiquidContainerController linkedCtrl;
            public bool sent;
            public float totalAmount;
            public float scaledAmount;
            public byte r, g, b, a;
            public byte flags;
            public byte pressureMode;
            public byte finite;
            public byte tankMode;
            public bool hasSynced;
        }

        sealed class StandaloneCtrlState
        {
            public LiquidContainerController ctrl;
            public bool sent;
            public float fill;
            public byte r, g, b, a;
        }

        struct HoleSnapshot
        {
            public Vector2 pos;
            public Vector2 dir;
            public float intensity;
        }

        sealed class LeakState
        {
            public LiquidContainerLeakingBehaviour leak;
            public bool sent;
            public HoleSnapshot[] lastHoles;
        }

        sealed class LiquidItemCache
        {
            public GameObject root;
            public ContainerState[] containers;
            public StandaloneCtrlState[] ctrls;
            public LeakState[] leaks;
            public bool hasAny;
        }

        sealed class TmpState
        {
            public Component comp;
            public bool isKeyDesc;
            public bool isBellLabel;
            public bool sent;
            public bool hasSynced;
            public byte flags;
            public string text;
            public byte r, g, b, a;
        }

        sealed class NixieState
        {
            public NixieTubeBehaviour nixie;
            public bool sent;
            public bool hasSynced;
            public int value;
            public byte[] digits;
        }

        sealed class ReactorState
        {
            public ReactorA5DisplayBehaviour reactor;
            public bool sent;
            public byte[] colors; // 7 * 4 RGBA bytes
        }

        sealed class DisplayItemCache
        {
            public GameObject root;
            public TmpState[] tmps;
            public NixieState[] nixies;
            public ReactorState[] reactors;
            public bool hasAny;
        }

        readonly Dictionary<int, LiquidItemCache> liquidCaches = new Dictionary<int, LiquidItemCache>();
        readonly Dictionary<int, DisplayItemCache> displayCaches = new Dictionary<int, DisplayItemCache>();
        float nextLiquidSync, nextDisplaySync, nextLiquidDisplayPrune;

        static bool IsUnderGaugeCenter(Transform t, HashSet<Transform> gaugeCenters)
        {
            if (gaugeCenters == null || gaugeCenters.Count == 0)
                return false;
            for (var p = t.parent; p; p = p.parent)
                if (gaugeCenters.Contains(p))
                    return true;
            return false;
        }

        static LiquidContainerController FindLinkedController(BloodContainer bc)
        {
            if (bc is BloodTankBehaviour bt && bt.LiquidContainer)
                return bt.LiquidContainer;
            if (bc is LiquidentifierBehaviour lq && lq.LiquidContainer)
                return lq.LiquidContainer;
            if (bc is FlaskBehaviour fb && fb.LiquidContainer)
                return fb.LiquidContainer;
            if (bc is LiquidDuplicatorBehaviour ld && ld.LiquidContainer)
                return ld.LiquidContainer;
            return null;
        }

        LiquidItemCache GetLiquidCache(int id, Item item)
        {
            if (!item.root)
                return null;
            if (liquidCaches.TryGetValue(id, out var cache) && cache.root == item.root)
                return cache;

            var allBc = item.root.GetComponentsInChildren<BloodContainer>(true);
            var containers = new List<ContainerState>();
            var linkedCtrls = new HashSet<LiquidContainerController>();
            for (int i = 0; i < allBc.Length && containers.Count < MaxContainersPerItem; i++)
            {
                var bc = allBc[i];
                if (!bc || bc is CirculationBehaviour)
                    continue;
                var linked = FindLinkedController(bc);
                if (linked)
                    linkedCtrls.Add(linked);
                containers.Add(new ContainerState
                {
                    container = bc,
                    syringe = bc as SyringeBehaviour,
                    tank = bc as BloodTankBehaviour,
                    linkedCtrl = linked
                });
            }

            var allCtrls = item.root.GetComponentsInChildren<LiquidContainerController>(true);
            var standalone = new List<StandaloneCtrlState>();
            for (int i = 0; i < allCtrls.Length && standalone.Count < MaxCtrlsPerItem; i++)
            {
                var ctrl = allCtrls[i];
                if (!ctrl || linkedCtrls.Contains(ctrl))
                    continue;
                standalone.Add(new StandaloneCtrlState { ctrl = ctrl });
            }

            var allLeaks = item.root.GetComponentsInChildren<LiquidContainerLeakingBehaviour>(true);
            int leakCount = Math.Min(allLeaks.Length, MaxLeaksPerItem);
            var leaks = new LeakState[leakCount];
            for (int i = 0; i < leakCount; i++)
                leaks[i] = new LeakState { leak = allLeaks[i] };

            cache = new LiquidItemCache
            {
                root = item.root,
                containers = containers.ToArray(),
                ctrls = standalone.ToArray(),
                leaks = leaks,
                hasAny = containers.Count > 0 || standalone.Count > 0 || leakCount > 0
            };
            liquidCaches[id] = cache;
            return cache;
        }

        DisplayItemCache GetDisplayCache(int id, Item item)
        {
            if (!item.root)
                return null;
            if (displayCaches.TryGetValue(id, out var cache) && cache.root == item.root)
                return cache;

            var tmpList = new List<TmpState>();
            if (ldTmpTextType != null)
            {
                var gaugeCenters = new HashSet<Transform>();
                var gauges = item.root.GetComponentsInChildren<GaugeBehaviour>(true);
                if (gaugeCenterField != null)
                {
                    for (int i = 0; i < gauges.Length; i++)
                    {
                        var gc = gaugeCenterField.GetValue(gauges[i]) as Transform;
                        if (gc)
                            gaugeCenters.Add(gc);
                    }
                }

                var keyDescSet = new HashSet<Component>();
                var kts = item.root.GetComponentsInChildren<KeyTriggerBehaviour>(true);
                var ktDescField = AccessTools.Field(typeof(KeyTriggerBehaviour), "DescriptionGizmo");
                if (ktDescField != null)
                {
                    for (int i = 0; i < kts.Length; i++)
                    {
                        var d = ktDescField.GetValue(kts[i]) as Component;
                        if (d)
                            keyDescSet.Add(d);
                    }
                }

                var bellLabelSet = new HashSet<Component>();
                var bells = item.root.GetComponentsInChildren<UniversalBellBehaviour>(true);
                var bellLabelField = AccessTools.Field(typeof(UniversalBellBehaviour), "DetailViewLabel");
                if (bellLabelField != null)
                {
                    for (int i = 0; i < bells.Length; i++)
                    {
                        var d = bellLabelField.GetValue(bells[i]) as Component;
                        if (d)
                            bellLabelSet.Add(d);
                    }
                }

                var foundTmps = item.root.GetComponentsInChildren(ldTmpTextType, true);
                for (int i = 0; i < foundTmps.Length && tmpList.Count < MaxTmpPerItem; i++)
                {
                    var comp = foundTmps[i];
                    if (!comp || IsUnderGaugeCenter(comp.transform, gaugeCenters))
                        continue;
                    tmpList.Add(new TmpState
                    {
                        comp = comp,
                        isKeyDesc = keyDescSet.Contains(comp),
                        isBellLabel = bellLabelSet.Contains(comp)
                    });
                }
            }

            var foundNixies = item.root.GetComponentsInChildren<NixieTubeBehaviour>(true);
            int nixieCount = Math.Min(foundNixies.Length, MaxNixiesPerItem);
            var nixies = new NixieState[nixieCount];
            for (int i = 0; i < nixieCount; i++)
                nixies[i] = new NixieState { nixie = foundNixies[i] };

            var foundReactors = item.root.GetComponentsInChildren<ReactorA5DisplayBehaviour>(true);
            int reactorCount = Math.Min(foundReactors.Length, MaxReactorsPerItem);
            var reactors = new ReactorState[reactorCount];
            for (int i = 0; i < reactorCount; i++)
                reactors[i] = new ReactorState { reactor = foundReactors[i], colors = new byte[28] };

            cache = new DisplayItemCache
            {
                root = item.root,
                tmps = tmpList.ToArray(),
                nixies = nixies,
                reactors = reactors,
                hasAny = tmpList.Count > 0 || nixieCount > 0 || reactorCount > 0
            };
            displayCaches[id] = cache;
            return cache;
        }

        void PruneLiquidDisplayCaches()
        {
            if (Time.unscaledTime < nextLiquidDisplayPrune)
                return;
            nextLiquidDisplayPrune = Time.unscaledTime + 2f;
            List<int> stale = null;
            foreach (var pair in liquidCaches)
            {
                if (!items.TryGetValue(pair.Key, out var it) || !it.root || pair.Value.root != it.root)
                {
                    if (stale == null) stale = new List<int>();
                    stale.Add(pair.Key);
                }
            }
            if (stale != null)
                for (int i = 0; i < stale.Count; i++)
                    liquidCaches.Remove(stale[i]);

            stale = null;
            foreach (var pair in displayCaches)
            {
                if (!items.TryGetValue(pair.Key, out var it) || !it.root || pair.Value.root != it.root)
                {
                    if (stale == null) stale = new List<int>();
                    stale.Add(pair.Key);
                }
            }
            if (stale != null)
                for (int i = 0; i < stale.Count; i++)
                    displayCaches.Remove(stale[i]);

            if (nixieLastHostValue.Count > 0)
            {
                List<NixieTubeBehaviour> staleNix = null;
                foreach (var key in nixieLastHostValue.Keys)
                {
                    if (!key)
                    {
                        if (staleNix == null) staleNix = new List<NixieTubeBehaviour>();
                        staleNix.Add(key);
                    }
                }
                if (staleNix != null)
                    for (int i = 0; i < staleNix.Count; i++)
                        nixieLastHostValue.Remove(staleNix[i]);
            }
        }

        void ResetLiquidsDisplays()
        {
            liquidCaches.Clear();
            displayCaches.Clear();
            nixieLastHostValue.Clear();
            nextLiquidSync = 0f;
            nextDisplaySync = 0f;
            nextLiquidDisplayPrune = 0f;
            applyingLiquidSync = false;
            applyingDisplaySync = false;
            ResetItemVisuals();
        }

        static byte QColor(float v) => (byte)Mathf.Clamp(Mathf.RoundToInt(v * 255f), 0, 255);
        static Color UnQColor(byte r, byte g, byte b, byte a) =>
            new Color(r / 255f, g / 255f, b / 255f, a / 255f);

        void FlushOpStream(MemoryStream stream, BinaryWriter w, byte op, int peerId)
        {
            if (stream.Length <= 1 || link == null)
                return;
            var data = stream.ToArray();
            if (peerId > 0)
                link.SendTo(peerId, data, false);
            else
                link.Send(data);
            stream.SetLength(0);
            w.Write(op);
        }

        static bool HolesMatch(HoleSnapshot[] a, List<LiquidContainerLeakingBehaviour.Hole> b)
        {
            int bCount = b != null ? Math.Min(b.Count, MaxHolesPerLeak) : 0;
            int aCount = a != null ? a.Length : 0;
            if (aCount != bCount)
                return false;
            for (int i = 0; i < bCount; i++)
            {
                var h = b[i];
                if (Mathf.Abs(a[i].pos.x - h.LocalPos.x) > 0.002f ||
                    Mathf.Abs(a[i].pos.y - h.LocalPos.y) > 0.002f ||
                    Mathf.Abs(a[i].dir.x - h.LocalDir.x) > 0.01f ||
                    Mathf.Abs(a[i].dir.y - h.LocalDir.y) > 0.01f ||
                    Mathf.Abs(a[i].intensity - h.Intensity) > 0.01f)
                    return false;
            }
            return true;
        }

        static HoleSnapshot[] SnapshotHoles(List<LiquidContainerLeakingBehaviour.Hole> list)
        {
            int count = list != null ? Math.Min(list.Count, MaxHolesPerLeak) : 0;
            var arr = new HoleSnapshot[count];
            for (int i = 0; i < count; i++)
            {
                var h = list[i];
                arr[i] = new HoleSnapshot { pos = h.LocalPos, dir = h.LocalDir, intensity = h.Intensity };
            }
            return arr;
        }

        static byte[] ReadNixieDigits(NixieTubeBehaviour nixie)
        {
            EnsureNixieProp();
            if (!nixie || nixie.DigitRenderers == null)
                return new byte[0];
            int count = Math.Min(nixie.DigitRenderers.Length, MaxNixieDigits);
            var digits = new byte[count];
            for (int i = 0; i < count; i++)
            {
                var sr = nixie.DigitRenderers[i];
                if (!sr)
                    continue;
                sr.GetPropertyBlock(nixieBlock);
                digits[i] = (byte)Mathf.Clamp(Mathf.RoundToInt(nixieBlock.GetFloat(nixieDigitPropId)), 0, 9);
            }
            return digits;
        }

        static void ApplyNixieState(NixieTubeBehaviour nixie, int value, byte[] digits)
        {
            EnsureNixieProp();
            if (!nixie || nixie.DigitRenderers == null)
                return;
            int count = Math.Min(nixie.DigitRenderers.Length, digits != null ? digits.Length : 0);
            for (int i = 0; i < count; i++)
            {
                var sr = nixie.DigitRenderers[i];
                if (!sr)
                    continue;
                sr.GetPropertyBlock(nixieBlock);
                nixieBlock.SetFloat(nixieDigitPropId, digits[i]);
                sr.SetPropertyBlock(nixieBlock);
            }
        }

        static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i])
                    return false;
            return true;
        }

        static string ClampDisplayText(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            return s.Length > MaxDisplayTextLen ? s.Substring(0, MaxDisplayTextLen) : s;
        }

        void SendLiquids(int peerId, bool forceAll)
        {
            if (!Host || link == null)
                return;
            using (var stream = new MemoryStream())
            using (var w = new BinaryWriter(stream))
            {
                w.Write(LiquidFx);
                foreach (var pair in items)
                {
                    var cache = GetLiquidCache(pair.Key, pair.Value);
                    if (cache == null || !cache.hasAny)
                        continue;
                    int id = pair.Key;

                    for (int i = 0; i < cache.containers.Length; i++)
                    {
                        var st = cache.containers[i];
                        var bc = st.container;
                        if (!bc)
                            continue;
                        float total = Finite(bc.TotalLiquidAmount, 1e6f);
                        float scaled = Mathf.Clamp01(Finite(bc.ScaledLiquidAmount, 100f));
                        bool hasLiquid = total > 0.0005f;
                        Color col = hasLiquid ? bc.GetComputedColor(Color.clear) : Color.clear;
                        byte r = QColor(col.r), g = QColor(col.g), b = QColor(col.b), a = QColor(col.a);
                        byte flags = (byte)((hasLiquid ? 1 : 0) | (hasLiquid ? 2 : 0) |
                                            (st.syringe ? 4 : 0) | (st.tank ? 8 : 0));
                        byte pm = st.syringe ? (byte)st.syringe.PressureMode : (byte)0;
                        byte fin = st.syringe ? (byte)(st.syringe.Finite ? 1 : 0) : (byte)0;
                        byte tm = st.tank ? (byte)st.tank.Mode : (byte)0;

                        if (!forceAll && st.sent && st.flags == flags &&
                            Mathf.Abs(st.totalAmount - total) <= 0.002f &&
                            Mathf.Abs(st.scaledAmount - scaled) <= 0.002f &&
                            st.r == r && st.g == g && st.b == b && st.a == a &&
                            st.pressureMode == pm && st.finite == fin && st.tankMode == tm)
                            continue;

                        if (forceAll && !hasLiquid && !st.syringe && !st.tank)
                            continue;

                        if (stream.Length > MaxLiquidDisplayPacketBytes)
                            FlushOpStream(stream, w, LiquidFx, peerId);

                        if (!forceAll)
                        {
                            st.sent = true;
                            st.flags = flags;
                            st.totalAmount = total;
                            st.scaledAmount = scaled;
                            st.r = r;
                            st.g = g;
                            st.b = b;
                            st.a = a;
                            st.pressureMode = pm;
                            st.finite = fin;
                            st.tankMode = tm;
                        }

                        w.Write(LiquidKindContainer);
                        w.Write(id);
                        w.Write((byte)i);
                        w.Write(flags);
                        w.Write(scaled);
                        if (hasLiquid)
                        {
                            w.Write(total);
                            w.Write(r);
                            w.Write(g);
                            w.Write(b);
                            w.Write(a);
                        }
                        if (st.syringe)
                        {
                            w.Write(pm);
                            w.Write(fin);
                        }
                        if (st.tank)
                            w.Write(tm);
                    }

                    for (int i = 0; i < cache.ctrls.Length; i++)
                    {
                        var st = cache.ctrls[i];
                        var ctrl = st.ctrl;
                        if (!ctrl)
                            continue;
                        float fill = Mathf.Clamp01(Finite(ctrl.FillPercentage, 100f));
                        Color col = ctrl.Color;
                        byte r = QColor(col.r), g = QColor(col.g), b = QColor(col.b), a = QColor(col.a);
                        if (!forceAll && st.sent && Mathf.Abs(st.fill - fill) <= 0.002f &&
                            st.r == r && st.g == g && st.b == b && st.a == a)
                            continue;
                        if (forceAll && fill <= 0.0005f)
                            continue;
                        if (stream.Length > MaxLiquidDisplayPacketBytes)
                            FlushOpStream(stream, w, LiquidFx, peerId);
                        if (!forceAll)
                        {
                            st.sent = true;
                            st.fill = fill;
                            st.r = r;
                            st.g = g;
                            st.b = b;
                            st.a = a;
                        }
                        w.Write(LiquidKindCtrl);
                        w.Write(id);
                        w.Write((byte)i);
                        w.Write(fill);
                        w.Write(r);
                        w.Write(g);
                        w.Write(b);
                        w.Write(a);
                    }

                    for (int i = 0; i < cache.leaks.Length; i++)
                    {
                        var st = cache.leaks[i];
                        if (!st.leak || leakHolesField == null)
                            continue;
                        var holeList = leakHolesField.GetValue(st.leak) as List<LiquidContainerLeakingBehaviour.Hole>;
                        int count = holeList != null ? Math.Min(holeList.Count, MaxHolesPerLeak) : 0;
                        if (!forceAll && st.sent && HolesMatch(st.lastHoles, holeList))
                            continue;
                        if (forceAll && count == 0)
                            continue;
                        if (stream.Length > MaxLiquidDisplayPacketBytes)
                            FlushOpStream(stream, w, LiquidFx, peerId);
                        if (!forceAll)
                        {
                            st.sent = true;
                            st.lastHoles = SnapshotHoles(holeList);
                        }
                        w.Write(LiquidKindHoles);
                        w.Write(id);
                        w.Write((byte)i);
                        w.Write((byte)count);
                        for (int h = 0; h < count; h++)
                        {
                            var hole = holeList[h];
                            w.Write(Finite(hole.LocalPos.x));
                            w.Write(Finite(hole.LocalPos.y));
                            w.Write(Finite(hole.LocalDir.x));
                            w.Write(Finite(hole.LocalDir.y));
                            w.Write(Finite(Mathf.Max(0.1f, hole.Intensity)));
                        }
                    }
                }
                FlushOpStream(stream, w, LiquidFx, peerId);
            }
        }

        void SendDisplays(int peerId, bool forceAll)
        {
            if (!Host || link == null)
                return;
            using (var stream = new MemoryStream())
            using (var w = new BinaryWriter(stream))
            {
                w.Write(DisplaySync);
                foreach (var pair in items)
                {
                    var cache = GetDisplayCache(pair.Key, pair.Value);
                    if (cache == null || !cache.hasAny)
                        continue;
                    int id = pair.Key;

                    if (ldTmpTextType != null && ldTmpTextProp != null && ldTmpColorProp != null && ldTmpEnabledProp != null)
                    {
                        for (int i = 0; i < cache.tmps.Length; i++)
                        {
                            var st = cache.tmps[i];
                            var comp = st.comp;
                            if (!comp)
                                continue;
                            bool enabled = (bool)ldTmpEnabledProp.GetValue(comp, null);
                            bool active = comp.gameObject.activeSelf;
                            bool rich = ldTmpRichTextProp != null && (bool)ldTmpRichTextProp.GetValue(comp, null);
                            byte flags = (byte)((enabled ? 1 : 0) | (active ? 2 : 0) | (rich ? 4 : 0));
                            string text = ClampDisplayText(ldTmpTextProp.GetValue(comp, null) as string);
                            Color col = (Color)ldTmpColorProp.GetValue(comp, null);
                            byte r = QColor(col.r), g = QColor(col.g), b = QColor(col.b), a = QColor(col.a);

                            if (!forceAll && st.sent && st.flags == flags &&
                                st.r == r && st.g == g && st.b == b && st.a == a &&
                                string.Equals(st.text, text, StringComparison.Ordinal))
                                continue;

                            if (stream.Length > MaxLiquidDisplayPacketBytes)
                                FlushOpStream(stream, w, DisplaySync, peerId);

                            if (!forceAll)
                            {
                                st.sent = true;
                                st.flags = flags;
                                st.text = text;
                                st.r = r;
                                st.g = g;
                                st.b = b;
                                st.a = a;
                            }

                            w.Write(DisplayKindTmp);
                            w.Write(id);
                            w.Write((byte)i);
                            w.Write(flags);
                            w.Write(text);
                            w.Write(r);
                            w.Write(g);
                            w.Write(b);
                            w.Write(a);
                        }
                    }

                    for (int i = 0; i < cache.nixies.Length; i++)
                    {
                        var st = cache.nixies[i];
                        var nx = st.nixie;
                        if (!nx)
                            continue;
                        int val = 0;
                        nixieLastHostValue.TryGetValue(nx, out val);
                        var digits = ReadNixieDigits(nx);
                        if (!forceAll && st.sent && st.value == val && BytesEqual(st.digits, digits))
                            continue;
                        if (stream.Length > MaxLiquidDisplayPacketBytes)
                            FlushOpStream(stream, w, DisplaySync, peerId);
                        if (!forceAll)
                        {
                            st.sent = true;
                            st.value = val;
                            st.digits = digits;
                        }
                        w.Write(DisplayKindNixie);
                        w.Write(id);
                        w.Write((byte)i);
                        w.Write(val);
                        w.Write((byte)digits.Length);
                        w.Write(digits, 0, digits.Length);
                    }

                    for (int i = 0; i < cache.reactors.Length; i++)
                    {
                        var st = cache.reactors[i];
                        var rx = st.reactor;
                        if (!rx || reactorColorFields == null)
                            continue;
                        bool changed = !st.sent || forceAll;
                        for (int c = 0; c < 7; c++)
                        {
                            var fi = reactorColorFields[c];
                            Color col = fi != null ? (Color)fi.GetValue(rx) : Color.white;
                            byte r = QColor(col.r), g = QColor(col.g), b = QColor(col.b), a = QColor(col.a);
                            int off = c * 4;
                            if (st.colors[off] != r || st.colors[off + 1] != g ||
                                st.colors[off + 2] != b || st.colors[off + 3] != a)
                            {
                                changed = true;
                                if (!forceAll)
                                {
                                    st.colors[off] = r;
                                    st.colors[off + 1] = g;
                                    st.colors[off + 2] = b;
                                    st.colors[off + 3] = a;
                                }
                            }
                        }
                        if (!changed)
                            continue;
                        if (stream.Length > MaxLiquidDisplayPacketBytes)
                            FlushOpStream(stream, w, DisplaySync, peerId);
                        if (!forceAll)
                            st.sent = true;
                        w.Write(DisplayKindReactor);
                        w.Write(id);
                        w.Write((byte)i);
                        for (int c = 0; c < 7; c++)
                        {
                            var fi = reactorColorFields[c];
                            Color col = fi != null ? (Color)fi.GetValue(rx) : Color.white;
                            w.Write(QColor(col.r));
                            w.Write(QColor(col.g));
                            w.Write(QColor(col.b));
                            w.Write(QColor(col.a));
                        }
                    }
                }
                FlushOpStream(stream, w, DisplaySync, peerId);
            }
        }

        void SendAllLiquidsDisplaysTo(int peerId)
        {
            if (!Host || !InMap || peerId <= 0 || link == null)
                return;
            SendAllCarSkinsTo(peerId);
            SendLiquids(peerId, true);
            SendDisplays(peerId, true);
        }

        void TickLiquidsDisplays()
        {
            if (!started || !InMap)
                return;
            PruneLiquidDisplayCaches();
            if (Host && peerMapReady)
            {
                float now = Time.unscaledTime;
                if (now >= nextLiquidSync)
                {
                    nextLiquidSync = now + 0.10f;
                    SendLiquids(0, false);
                }
                if (now >= nextDisplaySync)
                {
                    nextDisplaySync = now + 0.11f;
                    SendDisplays(0, false);
                }
                return;
            }
            if (Guest)
                ReassertGuestDisplays();
        }

        void ReassertGuestDisplays()
        {
            if (ldTmpTextType == null || ldTmpTextProp == null || ldTmpColorProp == null || ldTmpEnabledProp == null)
                return;
            applyingDisplaySync = true;
            try
            {
                foreach (var pair in displayCaches)
                {
                    var cache = pair.Value;
                    if (!cache.root)
                        continue;
                    for (int i = 0; i < cache.tmps.Length; i++)
                    {
                        var st = cache.tmps[i];
                        if (!st.hasSynced || !st.comp)
                            continue;
                        ApplyTmpState(st);
                    }
                    for (int i = 0; i < cache.nixies.Length; i++)
                    {
                        var st = cache.nixies[i];
                        if (!st.hasSynced || !st.nixie)
                            continue;
                        ApplyNixieState(st.nixie, st.value, st.digits);
                    }
                }
            }
            finally
            {
                applyingDisplaySync = false;
            }
        }

        static void ApplyTmpState(TmpState st)
        {
            var comp = st.comp;
            if (!comp)
                return;
            bool wantEnabled = (st.flags & 1) != 0;
            bool wantActive = (st.flags & 2) != 0;
            bool wantRich = (st.flags & 4) != 0;

            if (comp.gameObject.activeSelf != wantActive)
                comp.gameObject.SetActive(wantActive);
            if ((bool)ldTmpEnabledProp.GetValue(comp, null) != wantEnabled)
                ldTmpEnabledProp.SetValue(comp, wantEnabled, null);
            if (ldTmpRichTextProp != null && (bool)ldTmpRichTextProp.GetValue(comp, null) != wantRich)
                ldTmpRichTextProp.SetValue(comp, wantRich, null);
            string curText = ldTmpTextProp.GetValue(comp, null) as string ?? string.Empty;
            if (!string.Equals(curText, st.text ?? string.Empty, StringComparison.Ordinal))
                ldTmpTextProp.SetValue(comp, st.text ?? string.Empty, null);
            Color wantCol = UnQColor(st.r, st.g, st.b, st.a);
            Color curCol = (Color)ldTmpColorProp.GetValue(comp, null);
            if (curCol != wantCol)
                ldTmpColorProp.SetValue(comp, wantCol, null);
            if (st.isKeyDesc || st.isBellLabel)
                comp.transform.eulerAngles = Vector3.zero;
        }

        void ReadLiquidsDisplays(byte op, BinaryReader r)
        {
            if (op == LiquidFx)
                ReadLiquidFx(r);
            else if (op == DisplaySync)
                ReadDisplaySync(r);
        }

        void ReadLiquidFx(BinaryReader r)
        {
            applyingLiquidSync = true;
            try
            {
                while (r.BaseStream.Position < r.BaseStream.Length)
                {
                    byte kind = r.ReadByte();
                    if (kind == LiquidKindContainer)
                    {
                        int id = r.ReadInt32();
                        byte idx = r.ReadByte();
                        byte flags = r.ReadByte();
                        float scaled = Mathf.Clamp01(Number(r, 100f));
                        bool hasLiquid = (flags & 1) != 0;
                        float total = hasLiquid ? Number(r, 1e6f) : 0f;
                        byte cr = 0, cg = 0, cb = 0, ca = 0;
                        if ((flags & 2) != 0)
                        {
                            cr = r.ReadByte();
                            cg = r.ReadByte();
                            cb = r.ReadByte();
                            ca = r.ReadByte();
                        }
                        byte pm = 0, fin = 0, tm = 0;
                        if ((flags & 4) != 0)
                        {
                            pm = r.ReadByte();
                            fin = r.ReadByte();
                        }
                        if ((flags & 8) != 0)
                            tm = r.ReadByte();

                        if (!items.TryGetValue(id, out var item) || !item.root)
                            continue;
                        var cache = GetLiquidCache(id, item);
                        if (cache == null || idx >= cache.containers.Length)
                            continue;
                        var st = cache.containers[idx];
                        var bc = st.container;
                        if (!bc)
                            continue;

                        st.hasSynced = true;
                        bc.LiquidDistribution.Clear();
                        bcTotalSetter?.Invoke(bc, new object[] { total });
                        bc.MeasuredPressure = scaled;
                        Color col = (flags & 2) != 0 ? UnQColor(cr, cg, cb, ca) : Color.clear;
                        bcCachedColorField?.SetValue(bc, col);
                        bcColorCachedField?.SetValue(bc, (flags & 2) != 0);

                        if (st.linkedCtrl)
                        {
                            st.linkedCtrl.FillPercentage = scaled;
                            st.linkedCtrl.Color = col;
                        }
                        if (st.syringe)
                        {
                            st.syringe.PressureMode = (BloodContainer.PressureDirection)Mathf.Clamp(pm, 0, 2);
                            st.syringe.Finite = fin != 0;
                        }
                        if (st.tank)
                        {
                            var newMode = (BloodTankBehaviour.TankMode)Mathf.Clamp(tm, 0, 3);
                            if (st.tank.Mode != newMode)
                                st.tank.Mode = newMode;
                        }
                    }
                    else if (kind == LiquidKindCtrl)
                    {
                        int id = r.ReadInt32();
                        byte idx = r.ReadByte();
                        float fill = Mathf.Clamp01(Number(r, 100f));
                        byte cr = r.ReadByte(), cg = r.ReadByte(), cb = r.ReadByte(), ca = r.ReadByte();
                        if (!items.TryGetValue(id, out var item) || !item.root)
                            continue;
                        var cache = GetLiquidCache(id, item);
                        if (cache == null || idx >= cache.ctrls.Length)
                            continue;
                        var ctrl = cache.ctrls[idx].ctrl;
                        if (!ctrl)
                            continue;
                        ctrl.FillPercentage = fill;
                        ctrl.Color = UnQColor(cr, cg, cb, ca);
                    }
                    else if (kind == LiquidKindHoles)
                    {
                        int id = r.ReadInt32();
                        byte idx = r.ReadByte();
                        int count = r.ReadByte();
                        if (count > MaxHolesPerLeak)
                            count = MaxHolesPerLeak;
                        var incoming = new HoleSnapshot[count];
                        for (int h = 0; h < count; h++)
                        {
                            incoming[h] = new HoleSnapshot
                            {
                                pos = new Vector2(Number(r, 1e3f), Number(r, 1e3f)),
                                dir = new Vector2(Number(r, 100f), Number(r, 100f)),
                                intensity = Mathf.Clamp(Number(r, 100f), 0.1f, 50f)
                            };
                        }
                        if (!items.TryGetValue(id, out var item) || !item.root)
                            continue;
                        var cache = GetLiquidCache(id, item);
                        if (cache == null || idx >= cache.leaks.Length)
                            continue;
                        var leak = cache.leaks[idx].leak;
                        if (!leak)
                            continue;
                        leak.Repair();
                        if (leakCreateHoleMethod != null)
                        {
                            for (int h = 0; h < count; h++)
                            {
                                leakCreateHoleMethod.Invoke(leak, new object[]
                                {
                                    incoming[h].pos, incoming[h].dir, incoming[h].intensity
                                });
                            }
                        }
                    }
                    else
                    {
                        break;
                    }
                }
            }
            finally
            {
                applyingLiquidSync = false;
            }
        }

        void ReadDisplaySync(BinaryReader r)
        {
            applyingDisplaySync = true;
            try
            {
                while (r.BaseStream.Position < r.BaseStream.Length)
                {
                    byte kind = r.ReadByte();
                    if (kind == DisplayKindTmp)
                    {
                        int id = r.ReadInt32();
                        byte idx = r.ReadByte();
                        byte flags = r.ReadByte();
                        string text = ClampDisplayText(r.ReadString());
                        byte cr = r.ReadByte(), cg = r.ReadByte(), cb = r.ReadByte(), ca = r.ReadByte();

                        if (ldTmpTextType == null || !items.TryGetValue(id, out var item) || !item.root)
                            continue;
                        var cache = GetDisplayCache(id, item);
                        if (cache == null || idx >= cache.tmps.Length)
                            continue;
                        var st = cache.tmps[idx];
                        st.hasSynced = true;
                        st.flags = flags;
                        st.text = text;
                        st.r = cr;
                        st.g = cg;
                        st.b = cb;
                        st.a = ca;
                        ApplyTmpState(st);
                    }
                    else if (kind == DisplayKindNixie)
                    {
                        int id = r.ReadInt32();
                        byte idx = r.ReadByte();
                        int val = r.ReadInt32();
                        int dCount = r.ReadByte();
                        if (dCount > MaxNixieDigits)
                            dCount = MaxNixieDigits;
                        var digits = r.ReadBytes(dCount);

                        if (!items.TryGetValue(id, out var item) || !item.root)
                            continue;
                        var cache = GetDisplayCache(id, item);
                        if (cache == null || idx >= cache.nixies.Length)
                            continue;
                        var st = cache.nixies[idx];
                        st.hasSynced = true;
                        st.value = val;
                        st.digits = digits;
                        ApplyNixieState(st.nixie, val, digits);
                    }
                    else if (kind == DisplayKindReactor)
                    {
                        int id = r.ReadInt32();
                        byte idx = r.ReadByte();
                        var cols = new Color[7];
                        for (int c = 0; c < 7; c++)
                            cols[c] = UnQColor(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte());

                        if (!items.TryGetValue(id, out var item) || !item.root)
                            continue;
                        var cache = GetDisplayCache(id, item);
                        if (cache == null || idx >= cache.reactors.Length)
                            continue;
                        var rx = cache.reactors[idx].reactor;
                        if (!rx || reactorColorFields == null)
                            continue;
                        for (int c = 0; c < 7; c++)
                            reactorColorFields[c]?.SetValue(rx, cols[c]);
                    }
                    else
                    {
                        break;
                    }
                }
            }
            finally
            {
                applyingDisplaySync = false;
            }
        }
    }
}

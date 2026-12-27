using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        // DebrisFx (op 34) sub-kinds reserved for ItemParticles.cs: 30..46
        const byte ItemFxAtomBomb = 30;
        const byte ItemFxExplosiveVfx = 31;
        const byte ItemFxSpikeGrenadeVfx = 32;
        const byte ItemFxSeismicCharge = 33;
        const byte ItemFxDecimatorBlackHole = 34;
        const byte ItemFxDecimatorDelete = 35;
        const byte ItemFxMachineryExplosion = 36;
        const byte ItemFxMachinerySpark = 37;
        const byte ItemFxRocketHit = 38;
        const byte ItemFxJavelinExplode = 39;
        const byte ItemFxJavelinEmp = 40;
        const byte ItemFxFireworkUse = 41;
        const byte ItemFxFireworkBurst = 42;
        const byte ItemFxFlareLit = 43;
        const byte ItemFxMisc = 44;
        const byte ItemFxJetIntensity = 45;
        const byte ItemFxGenericState = 46;
        const byte ItemFxLineState = 47;
        const byte ItemFxAcceleratorBall = 48;
        const byte ItemFxBeamFlash = 49;
        const byte ItemFxJavelinTakeOff = 50;

        // Sub-types for ItemFxMisc (kind 44)
        const byte MiscTankShot = 0;
        const byte MiscRayCannonBlast = 1;
        const byte MiscPowerHammerHit = 3;
        const byte MiscExcaliburCast = 4;
        const byte MiscRaygunBlast = 7;
        const byte MiscSentryExplode = 8;
        const byte MiscLavaSplash = 9;
        const byte MiscStickyArm = 10;
        const byte MiscSpikeIgnite = 11;
        const byte MiscRocketLaunch = 14;
        const byte MiscFireballProjHit = 15;
        const byte MiscLaserTurretBreak = 16;
        const byte MiscEffectGunShot = 17;
        const byte MiscWhOpening = 18;

        // Generic per-item child state cache (zero idle traffic)
        sealed class ItemFxCache
        {
            public ParticleSystem[] systems;
            public byte[] systemStates;
            public TrailRenderer[] trails;
            public byte[] trailStates;
            public Light[] lights;
            public uint[] lightStates;
            public LightSprite[] lightSprites;
            public byte[] lightSpriteStates;
            public LineRenderer[] lines;
            public int[] lineHashes;
            public FlareBehaviour[] flares;
            public bool[] flareStates;
            public JetEngineBehaviour[] jets;
            public byte[] jetStates;
            public bool initialized;
        }

        readonly Dictionary<int, ItemFxCache> itemFxCaches = new Dictionary<int, ItemFxCache>();
        readonly HashSet<int> replicaAccelBolts = new HashSet<int>();
        sealed class BeamFlash
        {
            public LineRenderer line;
            public SpriteRenderer glow;
            public float until;
        }
        readonly List<BeamFlash> beamFlashes = new List<BeamFlash>();
        readonly Dictionary<JavelinBehaviour, float> javelinLastLengths =
            new Dictionary<JavelinBehaviour, float>();
        readonly Dictionary<LaserBehaviour, float> laserLastLengths =
            new Dictionary<LaserBehaviour, float>();
        static readonly System.Reflection.FieldInfo
            javelinCoroThisField = AccessTools.Field(
                AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(JavelinMissileBehaviour), "TakeOff"))
                    ?.DeclaringType,
                "<>8__1"),
            beamRepeaterCoroThisField = AccessTools.Field(
                AccessTools.EnumeratorMoveNext(
                    AccessTools.Method(typeof(BeamRepeaterBehaviour), "FireCoroutine"))
                    ?.DeclaringType,
                "<>4__this"),
            beamformerCoroThisField = AccessTools.Field(
                AccessTools.EnumeratorMoveNext(
                    AccessTools.Method(typeof(BeamformerBehaviour), "BeamRenderRoutine"))
                    ?.DeclaringType,
                "<>4__this");
        static readonly System.Reflection.MethodInfo
            beamCannonSetupGlowMethod =
                AccessTools.Method(typeof(BeamCannonBehaviour), "SetupGlowSprite", new[] { typeof(float) });

        readonly Dictionary<GameObject, int> hostRocketIds = new Dictionary<GameObject, int>();
        readonly Dictionary<int, GameObject> replicaRockets = new Dictionary<int, GameObject>();
        readonly Dictionary<GameObject, int> hostFireballIds = new Dictionary<GameObject, int>();
        readonly Dictionary<int, GameObject> replicaFireballs = new Dictionary<int, GameObject>();
        float itemFxDue;
        int itemProjSerial;
        int itemGenericBudget;
        float itemGenericBudgetDue;

        static int activeRocketSeed;
        static GameObject activeRocketObj;
        static RayCannonBehaviour activeRayCannon;
        static Vector2 activeRayCannonPos;
        static bool activeRayCannonHit;
        static readonly System.Reflection.FieldInfo
            rocketSeedField = AccessTools.Field(typeof(LaunchedRocketBehaviour), "Seed"),
            rocketFField = AccessTools.Field(typeof(LaunchedRocketBehaviour), "f"),
            rocketSystemField = AccessTools.Field(typeof(LaunchedRocketBehaviour), "relevantSystem"),
            javelinExplodedField = AccessTools.Field(typeof(JavelinMissileBehaviour), "exploded"),
            javelinTakenOffField = AccessTools.Field(typeof(JavelinMissileBehaviour), "takenOff"),
            javelinBrokenField = AccessTools.Field(typeof(JavelinMissileBehaviour), "broken"),
            fireballHitOnceField = AccessTools.Field(typeof(FireballBehaviour), "hitOnce"),
            machineryDestroyedField = AccessTools.Field(typeof(DamagableMachineryBehaviour), "Destroyed"),
            machineryHealthField = AccessTools.Field(typeof(DamagableMachineryBehaviour), "Health"),
            sentryExplodedField = AccessTools.Field(typeof(SentryTurretBehaviour), "exploded"),
#pragma warning disable 612
            raygunTargetPosField = AccessTools.Field(typeof(RaygunBehaviour), "targetPosition"),
            raygunTimeField = AccessTools.Field(typeof(RaygunBehaviour), "t"),
            raygunTargetRootField = AccessTools.Field(typeof(RaygunBehaviour), "targetRoot"),
#pragma warning restore 612
            jetPlasmaField = AccessTools.Field(typeof(JetEngineBehaviour), "PlasmaJet"),
            explosivePhysicalField = AccessTools.Field(typeof(ExplosiveBehaviour), "physicalBehaviour"),
            explosiveCoroThisField = AccessTools.Field(
                AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(ExplosiveBehaviour), "Explode"))?.DeclaringType,
                "<>4__this"),
            explosiveCoroStateField = AccessTools.Field(
                AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(ExplosiveBehaviour), "Explode"))?.DeclaringType,
                "<>1__state"),
            spikeCoroThisField = AccessTools.Field(
                AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(SpikeGrenadeBehaviour), "IgniteRoutine"))?.DeclaringType,
                "<>4__this"),
            spikeCoroStateField = AccessTools.Field(
                AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(SpikeGrenadeBehaviour), "IgniteRoutine"))?.DeclaringType,
                "<>1__state"),
            rayCannonCoroThisField = AccessTools.Field(
                AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(RayCannonBehaviour), "ShootRoutine"))?.DeclaringType,
                "<>4__this"),
            rayCannonCoroStateField = AccessTools.Field(
                AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(RayCannonBehaviour), "ShootRoutine"))?.DeclaringType,
                "<>1__state");
        static readonly System.Reflection.MethodInfo
            jetSetIntensityMethod = AccessTools.Method(typeof(JetEngineBehaviour), "SetVisualJetIntensity",
                                                       new[] { typeof(float) });

        static IEnumerator EmptyRoutine()
        {
            yield break;
        }

        void PatchItemParticles(Harmony patch)
        {
            // Bombs, nukes, explosives & shockwaves
            PatchIfFound(patch, AccessTools.Method(typeof(AtomBombBehaviour), "Use",
                                                   new[] { typeof(ActivationPropagation) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeAtomBombUse)));
            PatchIfFound(patch, AccessTools.Method(typeof(NewAtomBombExplosionBehaviour), "Start"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
#pragma warning disable 612
            PatchIfFound(patch, AccessTools.Method(typeof(AtomBombExplosionBehaviour), "Start"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(AtomBombExplosionBehaviour), "OnTriggerEnter2D",
                                                   new[] { typeof(Collider2D) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
#pragma warning restore 612
            PatchIfFound(patch, AccessTools.Method(typeof(SeismicChargeBehaviour), "Use",
                                                   new[] { typeof(ActivationPropagation) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeSeismicChargeUse)));
            PatchIfFound(patch, AccessTools.Method(typeof(SeismicChargeExplosionBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeSeismicExplosionFixed)));
            PatchIfFound(patch, AccessTools.Method(typeof(BlackHoleBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeBlackHoleFixed)));
            PatchIfFound(patch, AccessTools.Method(typeof(OnlyExplosionBehaviour), "Explode"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaUnlessApplying)));
            PatchIfFound(patch, AccessTools.Method(typeof(ReactorMeltdownBehaviour), "Explode"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeReactorMeltdown)));
            PatchIfFound(patch, AccessTools.Method(typeof(WhOpening), "End"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeWhOpeningEnd)));

            // ExplosiveBehaviour (dynamite, C4, grenades, landmines, barrels, VFXOverride bombs)
            PatchIfFound(patch, AccessTools.Method(typeof(ExplosiveBehaviour), "Use",
                                                   new[] { typeof(ActivationPropagation) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(ExplosiveBehaviour), "Activate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaUnlessApplying)));
            PatchIfFound(patch, AccessTools.Method(typeof(ExplosiveBehaviour), "ForceImmediateExplosion"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaUnlessApplying)));
            PatchIfFound(patch, AccessTools.Method(typeof(ExplosiveBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(ExplosiveBehaviour), "Shot", new[] { typeof(Shot) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(ExplosiveBehaviour), "OnCollisionEnter2D",
                                                   new[] { typeof(Collision2D) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(ExplosiveBehaviour), "OnFragmentHit",
                                                   new[] { typeof(float) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.EnumeratorMoveNext(
                             AccessTools.Method(typeof(ExplosiveBehaviour), "Explode",
                                                new[] { typeof(float), typeof(bool) })),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeExplosiveMoveNext)),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterExplosiveMoveNext)));

            // Spike & Sticky grenades
            PatchIfFound(patch, AccessTools.Method(typeof(SpikeGrenadeBehaviour), "Ignite"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeSpikeGrenadeIgnite)));
            PatchIfFound(patch, AccessTools.EnumeratorMoveNext(
                             AccessTools.Method(typeof(SpikeGrenadeBehaviour), "IgniteRoutine")),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeSpikeMoveNext)),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterSpikeMoveNext)));
            PatchIfFound(patch, AccessTools.Method(typeof(StickyGrenadeBehaviour), "StartBlinking"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeStickyStartBlinking)));
            PatchIfFound(patch, AccessTools.Method(typeof(StickyGrenadeBehaviour), "OnCollisionEnter2D",
                                                   new[] { typeof(Collision2D) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));

            // Rockets & Guided Javelin Missiles
            PatchIfFound(patch, AccessTools.Method(typeof(LaunchedRocketBehaviour), "Awake"),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterRocketAwake)));
            PatchIfFound(patch, AccessTools.Method(typeof(LaunchedRocketBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeRocketUpdate)),
                         finalizer: new HarmonyMethod(typeof(Session), nameof(AfterRocketUpdate)));
            PatchIfFound(patch, AccessTools.Method(typeof(JavelinMissileBehaviour), "TakeOff"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeJavelinTakeOff)));
            PatchIfFound(patch,
                         AccessTools.EnumeratorMoveNext(
                             AccessTools.Method(typeof(JavelinMissileBehaviour), "TakeOff")),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeJavelinTakeOffStep)),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterJavelinTakeOffStep)));
            PatchIfFound(patch, AccessTools.Method(typeof(AcceleratorGunBehaviour), "SpawnProjectile",
                                                   new[] { typeof(float), typeof(float), typeof(float),
                                                           typeof(float) }),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterAcceleratorSpawn)));
            PatchIfFound(patch, AccessTools.Method(typeof(AcceleratorBoltBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeReplicaAccelFixed)));
            PatchIfFound(patch, AccessTools.Method(typeof(AcceleratorBoltBehaviour), "OnLightningHit",
                                                   new[] { typeof(Vector2) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeReplicaAccelLightning)));
            PatchIfFound(patch, AccessTools.Method(typeof(AcceleratorBoltBehaviour), "OnHit",
                                                   new[] { typeof(RaycastHit2D) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeReplicaAccelHit)));
            PatchIfFound(patch,
                         AccessTools.Method(typeof(BeamCannonBehaviour), "SetupGlowSprite",
                                            new[] { typeof(float) }),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterBeamCannonGlow)));
            PatchIfFound(patch,
                         AccessTools.EnumeratorMoveNext(
                             AccessTools.Method(typeof(BeamRepeaterBehaviour), "FireCoroutine")),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterBeamRepeaterStep)));
            PatchIfFound(patch,
                         AccessTools.EnumeratorMoveNext(
                             AccessTools.Method(typeof(BeamformerBehaviour), "BeamRenderRoutine")),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterBeamformerStep)));
            PatchIfFound(patch, AccessTools.Method(typeof(RailgunBehaviour), "GenerateShot",
                                                   new[] { typeof(Vector2), typeof(Vector2), typeof(float) }),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterRailgunShot)));
            PatchIfFound(patch, AccessTools.Method(typeof(JavelinMissileBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(JavelinMissileBehaviour), "OnCollisionEnter2D",
                                                   new[] { typeof(Collision2D) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(JavelinMissileBehaviour), "Shot", new[] { typeof(Shot) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(JavelinMissileBehaviour), "Explode"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeJavelinExplode)));
            PatchIfFound(patch, AccessTools.Method(typeof(JavelinMissileBehaviour), "OnEMPHit"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeJavelinEmp)));

            // Fireworks & Signal Flares
            PatchIfFound(patch, AccessTools.Method(typeof(FireworksBehaviour), "Use",
                                                   new[] { typeof(ActivationPropagation) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeFireworkUse)));
            PatchIfFound(patch, AccessTools.Method(typeof(FireworksBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(FireworksBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(FireworksBehaviour), "Shot", new[] { typeof(Shot) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(FireworksBehaviour), "Explode"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeFireworkExplode)));
            PatchIfFound(patch, AccessTools.Method(typeof(FlareBehaviour), "Use",
                                                   new[] { typeof(ActivationPropagation) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeFlareUse)));
            PatchIfFound(patch, AccessTools.Method(typeof(TorchBehaviour), "OnEnable"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(TorchBehaviour), "OnCollisionEnter2D",
                                                   new[] { typeof(Collision2D) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(TorchBehaviour), "OnCollisionExit2D",
                                                   new[] { typeof(Collision2D) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(TorchBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));

            // Other effect-producing items & projectiles
            PatchIfFound(patch, AccessTools.Method(typeof(DecimatorBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeDecimatorFixed)));
            PatchIfFound(patch, AccessTools.Method(typeof(DecimatorBehaviour), "OnTriggerEnter2D",
                                                   new[] { typeof(Collider2D) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeDecimatorTrigger)));
            PatchIfFound(patch, AccessTools.Method(typeof(DamagableMachineryBehaviour), "ActOnDamage"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeMachineryActOnDamage)));
            PatchIfFound(patch, AccessTools.Method(typeof(DamagableMachineryBehaviour), "OnEMPHit"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeMachineryEmp)));
            PatchIfFound(patch, AccessTools.Method(typeof(DamagableMachineryBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(DamagableMachineryBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(TankBarrelBehaviour), "Shoot"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeTankBarrelShoot)));
            PatchIfFound(patch, AccessTools.EnumeratorMoveNext(
                             AccessTools.Method(typeof(RayCannonBehaviour), "ShootRoutine")),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeRayCannonMoveNext)),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterRayCannonMoveNext)),
                         finalizer: new HarmonyMethod(typeof(Session), nameof(FinalizeRayCannonMoveNext)));
            PatchIfFound(patch, AccessTools.Method(typeof(FireballBehaviour), "OnCollisionEnter2D",
                                                   new[] { typeof(Collision2D) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeFireballHit)));
            PatchIfFound(patch, AccessTools.Method(typeof(PowerHammerBehaviour), "OnCollisionEnter2D",
                                                   new[] { typeof(Collision2D) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforePowerHammerHit)));
            PatchIfFound(patch, AccessTools.Method(typeof(ExcaliburBehaviour), "CastSpell"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeExcaliburCast)));
            PatchIfFound(patch, AccessTools.Method(typeof(ExcaliburBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(EnergyVesselLightningBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
#pragma warning disable 612
            PatchIfFound(patch, AccessTools.Method(typeof(RaygunBehaviour), "Burn"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeRaygunBurn)));
#pragma warning restore 612
            PatchIfFound(patch, AccessTools.Method(typeof(JetEngineBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(JetEngineBehaviour), "Use",
                                                   new[] { typeof(ActivationPropagation) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(LaserTurretBehaviour), "SetAsBroken"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeLaserTurretBreak)));
            PatchIfFound(patch, AccessTools.Method(typeof(EffectGunBehaviour), "Shoot"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeEffectGunShoot)));
            PatchIfFound(patch, AccessTools.Method(typeof(LavaBehaviour), "DoSplash",
                                                   new[] { typeof(Vector2), typeof(float) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeLavaSplash)));
            PatchIfFound(patch, AccessTools.Method(typeof(SentryTurretBehaviour), "Explode"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeSentryExplode)));
            PatchIfFound(patch, AccessTools.Method(typeof(EmitParticlesOnShakeBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(ParticleMachineBehaviour), "Use",
                                                   new[] { typeof(ActivationPropagation) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(JavelinBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(JavelinBehaviour), "OnEnable"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(ScherbewerferBehaviour), "Launch"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
        }

        static bool BlockReplicaOnly() => !IsReplica;
        static bool BlockReplicaUnlessApplying() => !IsReplica || Main.applying;

        // Disables physics/damage/vaporisation components on replica-spawned explosion prefabs
        // while keeping 100% of their visual sprites, shockwaves, particles, sounds & camera shake.
        static void MarkReplicaExplosionVisuals(GameObject go)
        {
            if (!go)
                return;
            var newAtom = go.GetComponentsInChildren<NewAtomBombExplosionBehaviour>(true);
            for (int i = 0; i < newAtom.Length; i++)
            {
                var n = newAtom[i];
                if (!n)
                    continue;
                if (n.PointEffector)
                    n.PointEffector.enabled = false;
                if (n.ShockwaveCollider)
                    n.ShockwaveCollider.enabled = false;
            }
#pragma warning disable 612
            var oldAtom = go.GetComponentsInChildren<AtomBombExplosionBehaviour>(true);
#pragma warning restore 612
            for (int i = 0; i < oldAtom.Length; i++)
            {
                var o = oldAtom[i];
                if (!o)
                    continue;
                if (o.ShockwaveCollider)
                    o.ShockwaveCollider.enabled = false;
            }
            var effectors = go.GetComponentsInChildren<PointEffector2D>(true);
            for (int i = 0; i < effectors.Length; i++)
                if (effectors[i])
                    effectors[i].enabled = false;
            var explosives = go.GetComponentsInChildren<ExplosiveBehaviour>(true);
            for (int i = 0; i < explosives.Length; i++)
                if (explosives[i])
                    explosives[i].enabled = false;
            var onlyExps = go.GetComponentsInChildren<OnlyExplosionBehaviour>(true);
            for (int i = 0; i < onlyExps.Length; i++)
                if (onlyExps[i])
                    onlyExps[i].enabled = false;
            var seismic = go.GetComponentsInChildren<SeismicChargeExplosionBehaviour>(true);
            for (int i = 0; i < seismic.Length; i++)
                if (seismic[i] && seismic[i].Magnet)
                    seismic[i].Magnet.enabled = false;
        }

        // ---- Bombs, Nukes & Shockwaves ----

        static bool BeforeAtomBombUse(AtomBombBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && __instance.enabled && __instance.ExplosionPrefab &&
                Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                Vector2 pos = __instance.transform.position;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxAtomBomb);
                                        w.Write(id);
                                        w.Write(index);
                                        Point(w, pos);
                                    });
            }
            return true;
        }

        static bool BeforeSeismicChargeUse(SeismicChargeBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && __instance.enabled && __instance.ExplosionPrefab &&
                Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                Vector2 pos = __instance.transform.position;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxSeismicCharge);
                                        w.Write(id);
                                        w.Write(index);
                                        Point(w, pos);
                                    });
            }
            return true;
        }

        static bool BeforeSeismicExplosionFixed(SeismicChargeExplosionBehaviour __instance)
        {
            if (!IsReplica || !__instance)
                return true;
            // Suppress physics force/charge/fragment while still shutting down bolts and shaking camera.
            if (__instance.Magnet)
                __instance.Magnet.enabled = false;
            return false;
        }

        static bool BeforeBlackHoleFixed(BlackHoleBehaviour __instance)
        {
            if (!IsReplica || !__instance)
                return true;
            if (CameraShakeBehaviour.main)
                CameraShakeBehaviour.main.Shake(0.5f, __instance.transform.position, 0.5f);
            return false;
        }

        static bool BeforeReactorMeltdown(ReactorMeltdownBehaviour __instance)
        {
            if (!IsReplica || !__instance)
                return true;
            __instance.MeltdownActive = true;
            if (CameraShakeBehaviour.main)
                CameraShakeBehaviour.main.Shake(3000f, __instance.transform.position, 0.1f);
            var lights = __instance.transform.root.GetComponentsInChildren<MapLightBehaviour>();
            for (int i = 0; i < lights.Length; i++)
            {
                if (!lights[i])
                    continue;
                lights[i].DeactivateInstantly();
                lights[i].gameObject.SetActive(false);
            }
            return false;
        }

        static bool BeforeWhOpeningEnd(WhOpening __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                Vector2 pos = __instance.transform.position;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxMisc);
                                        w.Write(id);
                                        w.Write(index);
                                        w.Write(MiscWhOpening);
                                        Point(w, pos);
                                    });
            }
            return true;
        }

        struct CoroStepState
        {
            public object self;
            public int state;
        }

        static void BeforeExplosiveMoveNext(object __instance, out CoroStepState __state)
        {
            __state = default;
            if (explosiveCoroStateField != null && __instance != null)
            {
                __state.state = (int)explosiveCoroStateField.GetValue(__instance);
                __state.self = explosiveCoroThisField?.GetValue(__instance);
            }
        }

        static void AfterExplosiveMoveNext(bool __result, CoroStepState __state)
        {
            if (!Online || !Main.Host || __result || __state.state != 2)
                return;
            var exp = __state.self as ExplosiveBehaviour;
            if (!exp || !exp.VFXOverride)
                return;
            var phys = explosivePhysicalField?.GetValue(exp) as PhysicalBehaviour;
            bool underWater = (phys && phys.IsUnderWater) || WaterBehaviour.IsPointUnderWater(exp.transform.position);
            if (underWater)
                return;
            if (!Main.TryLocateChildComponent(exp, out int id, out int index))
                return;
            Vector2 pos = exp.transform.position;
            Main.Send(DebrisFx, w =>
                                {
                                    w.Write(Finite(Time.unscaledTime, 1e9f));
                                    w.Write(ItemFxExplosiveVfx);
                                    w.Write(id);
                                    w.Write(index);
                                    Point(w, pos);
                                });
        }

        static bool BeforeSpikeGrenadeIgnite(SpikeGrenadeBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && !__instance.Ignited &&
                Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxMisc);
                                        w.Write(id);
                                        w.Write(index);
                                        w.Write(MiscSpikeIgnite);
                                    });
            }
            return true;
        }

        static void BeforeSpikeMoveNext(object __instance, out CoroStepState __state)
        {
            __state = default;
            if (spikeCoroStateField != null && __instance != null)
            {
                __state.state = (int)spikeCoroStateField.GetValue(__instance);
                __state.self = spikeCoroThisField?.GetValue(__instance);
            }
        }

        static void AfterSpikeMoveNext(bool __result, CoroStepState __state)
        {
            if (!Online || !Main.Host || __result || __state.state != 1)
                return;
            var spike = __state.self as SpikeGrenadeBehaviour;
            if (!spike || !spike.Ignited || !spike.ExplosionVFX)
                return;
            if (!Main.TryLocateChildComponent(spike, out int id, out int index))
                return;
            Vector2 pos = spike.transform.position;
            Main.Send(DebrisFx, w =>
                                {
                                    w.Write(Finite(Time.unscaledTime, 1e9f));
                                    w.Write(ItemFxSpikeGrenadeVfx);
                                    w.Write(id);
                                    w.Write(index);
                                    Point(w, pos);
                                });
        }

        static bool BeforeStickyStartBlinking(StickyGrenadeBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return Main.applying;
            if (Main.Host && __instance && Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxMisc);
                                        w.Write(id);
                                        w.Write(index);
                                        w.Write(MiscStickyArm);
                                    });
            }
            return true;
        }

        // ---- Rockets & Guided Missiles ----

        // Called from Effects.cs BeforeRocketUse so RocketLauncherBehaviour spawns a tracked visual rocket.
        bool TryEmitRocketLaunch(RocketLauncherBehaviour rl)
        {
            if (!Host || !rl || !rl.enabled || !rl.Projectile)
                return false;
            if (!TryLocateChildComponent(rl, out int id, out int index))
                return false;
            Vector2 pos = rl.BarrelPosition;
            Vector2 dir = rl.BarrelDirection;
            float shake = rl.ScreenShakeIntensity;
            int projId = ++itemProjSerial;
            int seed = NextFxSeed();
            activeRocketSeed = seed;
            // Launch the rocket right now or capture in AfterRocketAwake.
            activeRocketObj = null;
            Send(DebrisFx, w =>
                           {
                               w.Write(Finite(Time.unscaledTime, 1e9f));
                               w.Write(ItemFxMisc);
                               w.Write(id);
                               w.Write(index);
                               w.Write(MiscRocketLaunch);
                               w.Write(projId);
                               Point(w, pos);
                               Point(w, dir);
                               w.Write(Finite(shake, 100f));
                               w.Write(seed);
                           });
            if (hostRocketIds.Count > 128)
                hostRocketIds.Clear();
            // Store pending projId in activeRocketSeed? Better: RocketLauncherBehaviour.Use calls Instantiate synchronously right after BeforeRocketUse!
            pendingHostRocketId = projId;
            return true;
        }

        static int pendingHostRocketId;

        static void AfterRocketAwake(LaunchedRocketBehaviour __instance)
        {
            if (!Online || !__instance)
                return;
            if (Main.Host && pendingHostRocketId != 0)
            {
                int pid = pendingHostRocketId;
                pendingHostRocketId = 0;
                Main.hostRocketIds[__instance.gameObject] = pid;
                if (activeRocketSeed != 0 && rocketSeedField != null)
                {
                    rocketSeedField.SetValue(__instance, (float)(Mathf.Abs(activeRocketSeed) % 100000) * 0.01f);
                    activeRocketSeed = 0;
                }
            }
        }

        static bool BeforeRocketUpdate(LaunchedRocketBehaviour __instance)
        {
            if (!Online || !__instance)
                return true;
            if (IsReplica)
            {
                // Keep visual rocket flying smoothly with wobble using host Seed, without doing raycast damage/destroy!
                // If host destroys/hits it, ItemFxRocketHit snaps, detaches trail, and destroys it.
                float seed = rocketSeedField != null ? (float)rocketSeedField.GetValue(__instance) : 0f;
                float elapsed = rocketFField != null ? (float)rocketFField.GetValue(__instance) : 0f;
                Vector3 right = __instance.transform.right;
                if (__instance.WobbleIntensity > float.Epsilon)
                {
                    right += 0.25f * __instance.WobbleIntensity * new Vector3(
                        Mathf.PerlinNoise(0f, 2f * Time.time + seed) * 2f - 1f,
                        Mathf.PerlinNoise(2f * Time.time - seed, 5f) * 2f - 1f, 0f);
                    right.Normalize();
                }
                float waterMul = WaterBehaviour.IsPointUnderWater(__instance.transform.position)
                                     ? __instance.WaterSlowdown
                                     : 1f;
                float step = Mathf.Min(__instance.MaxSpeed,
                                       (__instance.UnitsPerSecond + __instance.AccelerationPerSecond * elapsed) *
                                       waterMul) * Time.deltaTime;
                __instance.transform.position += right * step;
                if (rocketFField != null)
                    rocketFField.SetValue(__instance, elapsed + Time.deltaTime);
                return false;
            }
            if (Main.Host && Main.hostRocketIds.ContainsKey(__instance.gameObject))
                activeRocketObj = __instance.gameObject;
            return true;
        }

        static void AfterRocketUpdate(LaunchedRocketBehaviour __instance)
        {
            if (!Online || !Main.Host || !__instance)
                return;
            if (activeRocketObj == __instance.gameObject)
            {
                activeRocketObj = null;
                // LaunchedRocketBehaviour calls Object.Destroy(gameObject) on hit; check if relevantSystem was detached!
                var ps = rocketSystemField?.GetValue(__instance) as ParticleSystem;
                if (ps && ps.transform.parent == null &&
                    Main.hostRocketIds.TryGetValue(__instance.gameObject, out int projId))
                {
                    Main.hostRocketIds.Remove(__instance.gameObject);
                    Vector2 pos = __instance.transform.position;
                    Main.Send(DebrisFx, w =>
                                        {
                                            w.Write(Finite(Time.unscaledTime, 1e9f));
                                            w.Write(ItemFxRocketHit);
                                            w.Write(projId);
                                            w.Write(0);
                                            Point(w, pos);
                                        });
                }
            }
        }

        static bool BeforeJavelinTakeOff(ref IEnumerator __result)
        {
            if (!IsReplica)
                return true;
            __result = EmptyRoutine();
            return false;
        }

        static System.Reflection.FieldInfo javelinHoistedThisField;
        static JavelinMissileBehaviour GetJavelinFromTakeOffCoro(object coro)
        {
            if (coro == null || javelinCoroThisField == null)
                return null;
            var hoisted = javelinCoroThisField.GetValue(coro);
            if (hoisted == null)
                return null;
            if (javelinHoistedThisField == null)
                javelinHoistedThisField = AccessTools.Field(hoisted.GetType(), "<>4__this");
            return javelinHoistedThisField?.GetValue(hoisted) as JavelinMissileBehaviour;
        }
        static void BeforeJavelinTakeOffStep(object __instance, out bool __state)
        {
            __state = false;
            if (!Online || !Main.Host)
                return;
            var jav = GetJavelinFromTakeOffCoro(__instance);
            if (jav && javelinTakenOffField != null)
                __state = (bool)javelinTakenOffField.GetValue(jav);
        }
        static void AfterJavelinTakeOffStep(object __instance, bool __state)
        {
            if (!Online || !Main.Host || __state)
                return;
            var jav = GetJavelinFromTakeOffCoro(__instance);
            if (!jav || javelinTakenOffField == null || !(bool)javelinTakenOffField.GetValue(jav))
                return;
            if (Main.TryLocateChildComponent(jav, out int id, out int index))
            {
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxJavelinTakeOff);
                                        w.Write(id);
                                        w.Write(index);
                                    });
            }
        }

        static void AfterAcceleratorSpawn(AcceleratorGunBehaviour __instance, float __0, float __1,
                                          float __2, float __3)
        {
            if (!Online || !Main.Host || !__instance ||
                !Main.TryLocateChildComponent(__instance, out int id, out int index))
                return;
            Vector2 pos = __instance.BarrelPosition;
            Vector2 dir = __instance.BarrelDirection;
            float energy = Finite(__0, 1e6f), radius = Finite(__1, 100f),
                  speed = Finite(__2, 500f), size = Finite(__3, 20f);
            Main.Send(DebrisFx, w =>
                                {
                                    w.Write(Finite(Time.unscaledTime, 1e9f));
                                    w.Write(ItemFxAcceleratorBall);
                                    w.Write(id);
                                    w.Write(index);
                                    Point(w, pos);
                                    Point(w, dir);
                                    w.Write(energy);
                                    w.Write(radius);
                                    w.Write(speed);
                                    w.Write(size);
                                });
        }
        static bool BeforeReplicaAccelFixed(AcceleratorBoltBehaviour __instance)
        {
            if (!Main || !__instance || !Main.replicaAccelBolts.Contains(__instance.GetInstanceID()))
                return true;
            if (CameraShakeBehaviour.main)
                CameraShakeBehaviour.main.Shake(__instance.CameraShakeAmount, __instance.transform.position, 1f);
            return false;
        }
        static bool BeforeReplicaAccelLightning(AcceleratorBoltBehaviour __instance)
        {
            return !Main || !__instance || !Main.replicaAccelBolts.Contains(__instance.GetInstanceID());
        }
        static bool BeforeReplicaAccelHit(AcceleratorBoltBehaviour __instance, RaycastHit2D __0)
        {
            if (!Main || !__instance || !Main.replicaAccelBolts.Contains(__instance.GetInstanceID()))
                return true;
            var prefab = __instance.EnergyLevel > 100f ? __instance.LargeImpactEffect : __instance.ImpactEffect;
            if (prefab)
            {
                var fx = Instantiate(prefab, (Vector3)__0.point, Quaternion.identity);
                fx.transform.up = __0.normal;
            }
            Main.replicaAccelBolts.Remove(__instance.GetInstanceID());
            Destroy(__instance.gameObject);
            return false;
        }

        static void SendBeamFlash(byte sub, int id, int index, LineRenderer lr, float duration, float extra)
        {
            if (!lr || lr.positionCount < 2)
                return;
            int n = Math.Min(12, lr.positionCount);
            bool world = lr.useWorldSpace;
            float width = Finite(lr.widthMultiplier, 50f);
            Color sc = lr.startColor, ec = lr.endColor;
            var pts = new Vector2[n];
            for (int i = 0; i < n; i++)
            {
                int src = n == 1 ? 0 : i * (lr.positionCount - 1) / (n - 1);
                pts[i] = lr.GetPosition(src);
            }
            Main.Send(DebrisFx, w =>
                                {
                                    w.Write(Finite(Time.unscaledTime, 1e9f));
                                    w.Write(ItemFxBeamFlash);
                                    w.Write(id);
                                    w.Write(index);
                                    w.Write(sub);
                                    w.Write(duration);
                                    w.Write(extra);
                                    w.Write(world);
                                    w.Write(width);
                                    w.Write(Finite(sc.r, 20f));
                                    w.Write(Finite(sc.g, 20f));
                                    w.Write(Finite(sc.b, 20f));
                                    w.Write(Finite(sc.a, 2f));
                                    w.Write(Finite(ec.r, 20f));
                                    w.Write(Finite(ec.g, 20f));
                                    w.Write(Finite(ec.b, 20f));
                                    w.Write(Finite(ec.a, 2f));
                                    w.Write((byte)n);
                                    for (int i = 0; i < n; i++)
                                        Point(w, pts[i]);
                                });
        }
        static void AfterBeamCannonGlow(BeamCannonBehaviour __instance, float __0)
        {
            if (!Online || !Main.Host || !__instance || !__instance.LineRenderer ||
                !Main.TryLocateChildComponent(__instance, out int id, out int index))
                return;
            SendBeamFlash(0, id, index, __instance.LineRenderer, 0.14f, Finite(__0, 2000f));
        }
        static void AfterBeamRepeaterStep(object __instance)
        {
            if (!Online || !Main.Host || __instance == null || beamRepeaterCoroThisField == null)
                return;
            var gun = beamRepeaterCoroThisField.GetValue(__instance) as BeamRepeaterBehaviour;
            if (!gun || !gun.LaserRenderer || !gun.LaserRenderer.enabled ||
                gun.LaserRenderer.positionCount < 2)
                return;
            if (Main.TryLocateChildComponent(gun, out int id, out int index))
                SendBeamFlash(1, id, index, gun.LaserRenderer, 0.06f, gun.ScreenShake);
        }
        static void AfterBeamformerStep(object __instance)
        {
            if (!Online || !Main.Host || __instance == null || beamformerCoroThisField == null)
                return;
            var gun = beamformerCoroThisField.GetValue(__instance) as BeamformerBehaviour;
            if (!gun || !gun.BeamLineRenderer || !gun.BeamLineRenderer.enabled ||
                gun.BeamLineRenderer.positionCount < 2)
                return;
            if (Main.TryLocateChildComponent(gun, out int id, out int index))
                SendBeamFlash(2, id, index, gun.BeamLineRenderer, 0.18f, 0f);
        }
        static void AfterRailgunShot(RailgunBehaviour __instance)
        {
            if (!Online || !Main.Host || !__instance || !__instance.TrailRenderer ||
                !Main.TryLocateChildComponent(__instance, out int id, out int index))
                return;
            SendBeamFlash(3, id, index, __instance.TrailRenderer, 0.25f, __instance.ScreenShake);
        }

        static bool BeforeJavelinExplode(JavelinMissileBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance)
            {
                bool exploded = javelinExplodedField != null && (bool)javelinExplodedField.GetValue(__instance);
                bool takenOff = javelinTakenOffField == null || (bool)javelinTakenOffField.GetValue(__instance);
                if (!exploded && takenOff && Main.TryLocateChildComponent(__instance, out int id, out int index))
                {
                    Vector2 pos = __instance.transform.position;
                    Main.Send(DebrisFx, w =>
                                        {
                                            w.Write(Finite(Time.unscaledTime, 1e9f));
                                            w.Write(ItemFxJavelinExplode);
                                            w.Write(id);
                                            w.Write(index);
                                            Point(w, pos);
                                        });
                }
            }
            return true;
        }

        static bool BeforeJavelinEmp(JavelinMissileBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance)
            {
                bool broken = javelinBrokenField != null && (bool)javelinBrokenField.GetValue(__instance);
                if (!broken && Main.TryLocateChildComponent(__instance, out int id, out int index))
                {
                    Vector2 pos = __instance.transform.position;
                    Main.Send(DebrisFx, w =>
                                        {
                                            w.Write(Finite(Time.unscaledTime, 1e9f));
                                            w.Write(ItemFxJavelinEmp);
                                            w.Write(id);
                                            w.Write(index);
                                            Point(w, pos);
                                        });
                }
            }
            return true;
        }

        // ---- Fireworks & Signal Flares ----

        static bool BeforeFireworkUse(FireworksBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && !__instance.Activated &&
                Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxFireworkUse);
                                        w.Write(id);
                                        w.Write(index);
                                    });
            }
            return true;
        }

        static bool BeforeFireworkExplode(FireworksBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (!Main.Host || !__instance)
                return true;

            float scale = Mathf.Abs(__instance.transform.lossyScale.x * __instance.transform.lossyScale.y);
            GameObject prefab = null;
            int burstIdx = -1;
            if (scale > 60f)
            {
                prefab = __instance.FireworksNuke;
                burstIdx = -1;
            }
            else
            {
                bool lowChance = __instance.LowChanceBursts != null &&
                                 __instance.LowChanceBursts.Length > 0 && UnityEngine.Random.value > 0.999;
                if (lowChance)
                {
                    int pick = UnityEngine.Random.Range(0, __instance.LowChanceBursts.Length);
                    prefab = __instance.LowChanceBursts[pick];
                    burstIdx = 1000 + pick;
                }
                else if (__instance.Bursts != null && __instance.Bursts.Length > 0)
                {
                    int pick = UnityEngine.Random.Range(0, __instance.Bursts.Length);
                    prefab = __instance.Bursts[pick];
                    burstIdx = pick;
                }
            }

            Vector3 pos = __instance.transform.position;
            if (prefab)
            {
                var obj = Instantiate(prefab, pos, Quaternion.identity);
                if (scale <= 60f && obj)
                {
                    obj.transform.localScale = Vector3.one * scale;
                    var exp = obj.GetComponent<ExplosiveBehaviour>();
                    if (exp)
                        exp.Range = __instance.Range * scale;
                    var ps = obj.GetComponent<ParticleSystem>();
                    if (ps)
                    {
                        var main = ps.main;
                        main.simulationSpeed = 1f / Mathf.Max(0.01f, scale);
                    }
                }
            }
            if (Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxFireworkBurst);
                                        w.Write(id);
                                        w.Write(index);
                                        Point(w, pos);
                                        w.Write(Finite(scale, 500f));
                                        w.Write(burstIdx);
                                    });
            }
            Destroy(__instance.gameObject);
            if (__instance.Killzone)
                Destroy(__instance.Killzone.gameObject);
            return false;
        }

        static bool BeforeFlareUse(FlareBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && !__instance.Activated &&
                Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxFlareLit);
                                        w.Write(id);
                                        w.Write(index);
                                        w.Write(true);
                                    });
            }
            return true;
        }

        // ---- Other effect-producing items & projectiles ----

        static bool BeforeDecimatorFixed(DecimatorBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && __instance.PhysicalBehaviour &&
                __instance.PhysicalBehaviour.charge > 50f &&
                Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                Vector2 pos = __instance.transform.position;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxDecimatorBlackHole);
                                        w.Write(id);
                                        w.Write(index);
                                        Point(w, pos);
                                    });
            }
            return true;
        }

        static bool BeforeDecimatorTrigger(DecimatorBehaviour __instance, Collider2D __0)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && __instance.enabled && __instance.Activated && __0 && !__0.isTrigger &&
                Global.main && Global.main.PhysicalObjectsInWorldByTransform.TryGetValue(__0.transform, out var val) &&
                val && val.Deletable && !val.isDisintegrated &&
                Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                Vector2 pos = val.transform.position;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxDecimatorDelete);
                                        w.Write(id);
                                        w.Write(index);
                                        Point(w, pos);
                                    });
            }
            return true;
        }

        static bool BeforeMachineryActOnDamage(DamagableMachineryBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance)
            {
                bool destroyed = machineryDestroyedField != null && (bool)machineryDestroyedField.GetValue(__instance);
                float health = machineryHealthField != null ? (float)machineryHealthField.GetValue(__instance) : 0f;
                if (!destroyed && health <= 0f && __instance.ExplosionPrefab &&
                    Main.TryLocateChildComponent(__instance, out int id, out int index))
                {
                    Vector2 pos = __instance.transform.position;
                    Main.Send(DebrisFx, w =>
                                        {
                                            w.Write(Finite(Time.unscaledTime, 1e9f));
                                            w.Write(ItemFxMachineryExplosion);
                                            w.Write(id);
                                            w.Write(index);
                                            Point(w, pos);
                                        });
                }
            }
            return true;
        }

        static bool BeforeMachineryEmp(DamagableMachineryBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && !__instance.Indestructible && __instance.SparkPrefab &&
                Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                bool destroyed = machineryDestroyedField != null && (bool)machineryDestroyedField.GetValue(__instance);
                if (!destroyed)
                {
                    Vector2 pos = __instance.transform.position;
                    Main.Send(DebrisFx, w =>
                                        {
                                            w.Write(Finite(Time.unscaledTime, 1e9f));
                                            w.Write(ItemFxMachinerySpark);
                                            w.Write(id);
                                            w.Write(index);
                                            Point(w, pos);
                                        });
                }
            }
            return true;
        }

        static bool BeforeTankBarrelShoot(TankBarrelBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                Vector2 pos = __instance.GetBarrelPosition();
                Vector2 dir = __instance.GetBarrelDirection();
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxMisc);
                                        w.Write(id);
                                        w.Write(index);
                                        w.Write(MiscTankShot);
                                        Point(w, pos);
                                        Point(w, dir);
                                    });
            }
            return true;
        }

        static void BeforeRayCannonMoveNext(object __instance, out CoroStepState __state)
        {
            __state = default;
            if (rayCannonCoroStateField != null && __instance != null)
            {
                __state.state = (int)rayCannonCoroStateField.GetValue(__instance);
                __state.self = rayCannonCoroThisField?.GetValue(__instance);
                if (__state.state == 2)
                {
                    activeRayCannon = __state.self as RayCannonBehaviour;
                    activeRayCannonHit = false;
                }
            }
        }

        static void AfterRayCannonMoveNext(CoroStepState __state)
        {
            if (Online && Main.Host && activeRayCannon)
            {
                if (__state.state == 2 && activeRayCannonHit && activeRayCannon.ExplosionPrefab &&
                    Main.TryLocateChildComponent(activeRayCannon, out int id, out int index))
                {
                    Vector2 pos = activeRayCannonPos;
                    Main.Send(DebrisFx, w =>
                                        {
                                            w.Write(Finite(Time.unscaledTime, 1e9f));
                                            w.Write(ItemFxMisc);
                                            w.Write(id);
                                            w.Write(index);
                                            w.Write(MiscRayCannonBlast);
                                            Point(w, pos);
                                        });
                }
                if (activeRayCannon.RayRenderer && activeRayCannon.RayRenderer.enabled &&
                    activeRayCannon.RayRenderer.positionCount >= 2 &&
                    Main.TryLocateChildComponent(activeRayCannon, out int rid, out int rindex))
                {
                    SendBeamFlash(4, rid, rindex, activeRayCannon.RayRenderer,
                                  Mathf.Max(0.15f, activeRayCannon.RayDuration),
                                  activeRayCannon.ShakeIntensity);
                }
            }
        }

        static void FinalizeRayCannonMoveNext()
        {
            activeRayCannon = null;
            activeRayCannonHit = false;
        }

        static bool BeforeFireballHit(FireballBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance)
            {
                bool hitOnce = fireballHitOnceField != null && (bool)fireballHitOnceField.GetValue(__instance);
                if (!hitOnce && Main.hostFireballIds.TryGetValue(__instance.gameObject, out int projId))
                {
                    Main.hostFireballIds.Remove(__instance.gameObject);
                    Vector2 pos = __instance.transform.position;
                    Main.Send(DebrisFx, w =>
                                        {
                                            w.Write(Finite(Time.unscaledTime, 1e9f));
                                            w.Write(ItemFxMisc);
                                            w.Write(projId);
                                            w.Write(0);
                                            w.Write(MiscFireballProjHit);
                                            Point(w, pos);
                                        });
                }
            }
            return true;
        }

        static bool BeforePowerHammerHit(PowerHammerBehaviour __instance, Collision2D __0)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && __instance.HammerEffectPrefab && __0 != null && __0.contactCount > 0 &&
                Main.TryLocateChildComponent(__instance, out int id, out int index) && Main.FxBudget())
            {
                ContactPoint2D contact = __0.GetContact(0);
                float z = Mathf.Atan2(contact.normal.y, contact.normal.x) * 57.29578f - 90f;
                float s = Mathf.Max(__instance.transform.localScale.x, __instance.transform.localScale.y);
                float sx = Vector2.SignedAngle(contact.normal, __instance.transform.up) > 0f ? -s : s;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxMisc);
                                        w.Write(id);
                                        w.Write(index);
                                        w.Write(MiscPowerHammerHit);
                                        Point(w, contact.point);
                                        w.Write(Finite(z, 3600f));
                                        w.Write(Finite(sx, 50f));
                                        w.Write(Finite(s, 50f));
                                    });
            }
            return true;
        }

        static bool BeforeExcaliburCast(ExcaliburBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (!Main.Host || !__instance || !__instance.FireBallPrefab || !__instance.SpawnPoint)
                return true;
            Vector3 pos = __instance.SpawnPoint.position;
            Vector2 dir = __instance.transform.up;
            float force = __instance.SpellForce;
            var go = Instantiate(__instance.FireBallPrefab, pos, Quaternion.identity);
            if (go)
            {
                var rb = go.GetComponent<Rigidbody2D>();
                if (rb)
                    rb.AddForce(dir * force, ForceMode2D.Impulse);
                var cols = __instance.transform.GetComponentsInChildren<Collider2D>();
                var fbCol = go.GetComponent<Collider2D>();
                if (fbCol)
                    for (int i = 0; i < cols.Length; i++)
                        if (cols[i])
                            IgnoreCollisionStackController.IgnoreCollisionSubstituteMethod(fbCol, cols[i]);
                int projId = ++Main.itemProjSerial;
                if (Main.hostFireballIds.Count > 64)
                    Main.hostFireballIds.Clear();
                Main.hostFireballIds[go] = projId;
                if (Main.TryLocateChildComponent(__instance, out int id, out int index))
                {
                    Main.Send(DebrisFx, w =>
                                        {
                                            w.Write(Finite(Time.unscaledTime, 1e9f));
                                            w.Write(ItemFxMisc);
                                            w.Write(id);
                                            w.Write(index);
                                            w.Write(MiscExcaliburCast);
                                            w.Write(projId);
                                            Point(w, pos);
                                            Point(w, dir);
                                            w.Write(Finite(force, 5000f));
                                        });
                }
            }
            return false;
        }

#pragma warning disable 612
        static bool BeforeRaygunBurn(RaygunBehaviour __instance)
#pragma warning restore 612
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && raygunTargetRootField != null && raygunTimeField != null &&
                raygunTargetPosField != null)
            {
                var target = raygunTargetRootField.GetValue(__instance) as Transform;
                float t = (float)raygunTimeField.GetValue(__instance);
                if (target && t + Time.deltaTime > 1f &&
                    Main.TryLocateChildComponent(__instance, out int id, out int index))
                {
                    Vector3 pos = (Vector3)raygunTargetPosField.GetValue(__instance);
                    Main.Send(DebrisFx, w =>
                                        {
                                            w.Write(Finite(Time.unscaledTime, 1e9f));
                                            w.Write(ItemFxMisc);
                                            w.Write(id);
                                            w.Write(index);
                                            w.Write(MiscRaygunBlast);
                                            Point(w, pos);
                                        });
                }
            }
            return true;
        }

        static bool BeforeSentryExplode(SentryTurretBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance &&
                !(sentryExplodedField != null && (bool)sentryExplodedField.GetValue(__instance)) &&
                Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                Vector2 pos = __instance.transform.position;
                float rot = __instance.transform.eulerAngles.z;
                Vector3 scale = __instance.transform.localScale;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxMisc);
                                        w.Write(id);
                                        w.Write(index);
                                        w.Write(MiscSentryExplode);
                                        Point(w, pos);
                                        w.Write(Finite(rot, 3600f));
                                        w.Write(Finite(scale.x, 50f));
                                        w.Write(Finite(scale.y, 50f));
                                    });
            }
            return true;
        }

        static bool BeforeLavaSplash(LavaBehaviour __instance, Vector2 __0, float __1)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return Main.applying;
            if (Main.Host && __instance && __instance.Trigger && __instance.ImpactPrefab && Main.FxBudget())
            {
                Vector2 pos = __instance.Trigger.ClosestPoint(__0);
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxMisc);
                                        w.Write(0);
                                        w.Write(0);
                                        w.Write(MiscLavaSplash);
                                        Point(w, pos);
                                        w.Write(Finite(__1, 20f));
                                    });
            }
            return true;
        }

        static bool BeforeLaserTurretBreak(LaserTurretBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && __instance.BreakEffect &&
                Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                Vector2 pos = __instance.transform.position;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxMisc);
                                        w.Write(id);
                                        w.Write(index);
                                        w.Write(MiscLaserTurretBreak);
                                        Point(w, pos);
                                    });
            }
            return true;
        }

        static bool BeforeEffectGunShoot(EffectGunBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && __instance.Muzzleflash &&
                Main.TryLocateChildComponent(__instance, out int id, out int index) && Main.FxBudget())
            {
                Vector2 pos = __instance.BarrelPosition;
                Vector2 dir = __instance.BarrelDirection;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxMisc);
                                        w.Write(id);
                                        w.Write(index);
                                        w.Write(MiscEffectGunShot);
                                        Point(w, pos);
                                        Point(w, dir);
                                    });
            }
            return true;
        }

        // ---- Generic Zero-Idle-Traffic Per-Item Particle/Trail/Light/Flare/Jet Syncer ----

        bool GenericFxBudget()
        {
            if (Time.unscaledTime >= itemGenericBudgetDue)
            {
                itemGenericBudgetDue = Time.unscaledTime + 0.1f;
                itemGenericBudget = 24;
            }
            return itemGenericBudget-- > 0;
        }

        static bool ShouldSkipParticleSystem(ParticleSystem ps)
        {
            if (!ps)
                return true;
            if (ps.GetComponent<BleedingParticleBehaviour>() ||
                ps.GetComponent<DrippingBloodParticleController>())
                return true;
            return false;
        }

        static bool ShouldSkipLineRenderer(LineRenderer lr)
        {
            if (!lr)
                return true;
            // Wires, links, LaserBehaviour, weather lightning, UI/editor helpers are already synced separately.
            if (lr.GetComponent<WireBehaviour>() ||
                lr.GetComponent<LinkDeviceBehaviour>() ||
                lr.GetComponent<LaserBehaviour>() ||
                lr.GetComponent<WeatherLightningBehaviour>() ||
                lr.GetComponent<HeartMonitorBehaviour>() ||
                lr.GetComponent<InfraredThermometer>() ||
                lr.GetComponent<ObstructionEmitterBehaviour>() ||
                lr.GetComponent<LineRendererTargetsBehaviour>() ||
                lr.GetComponent<WinchBehaviour>() ||
                lr.GetComponent<DetectorBehaviour>())
                return true;
            return false;
        }

        static int HashLineRenderer(LineRenderer lr)
        {
            if (!lr)
                return 0;
            bool on = lr.gameObject.activeInHierarchy && lr.enabled && lr.positionCount >= 2;
            unchecked
            {
                if (!on)
                    return 17;
                int n = Math.Min(12, lr.positionCount);
                int h = 23;
                h = h * 31 + n;
                h = h * 31 + (lr.useWorldSpace ? 1 : 0);
                h = h * 31 + Mathf.RoundToInt(lr.widthMultiplier * 100f);
                Color32 sc = lr.startColor;
                Color32 ec = lr.endColor;
                h = h * 31 + (sc.r << 24 | sc.g << 16 | sc.b << 8 | sc.a);
                h = h * 31 + (ec.r << 24 | ec.g << 16 | ec.b << 8 | ec.a);
                for (int i = 0; i < n; i++)
                {
                    int src = n == 1 ? 0 : i * (lr.positionCount - 1) / (n - 1);
                    var p = lr.GetPosition(src);
                    h = h * 31 + Mathf.RoundToInt(Finite(p.x, 10000f) * 50f);
                    h = h * 31 + Mathf.RoundToInt(Finite(p.y, 10000f) * 50f);
                }
                return h == 17 ? 18 : h;
            }
        }

        static byte PackPsState(ParticleSystem ps)
        {
            if (!ps)
                return 0;
            byte s = 0;
            if (ps.gameObject.activeInHierarchy)
                s |= 1;
            if (ps.isPlaying || ps.isEmitting)
                s |= 2;
            var em = ps.emission;
            if (em.enabled)
                s |= 4;
            return s;
        }

        static byte PackTrailState(TrailRenderer tr)
        {
            if (!tr)
                return 0;
            byte s = 0;
            if (tr.gameObject.activeInHierarchy)
                s |= 1;
            if (tr.enabled)
                s |= 2;
            if (tr.emitting)
                s |= 4;
            return s;
        }

        static uint PackLightState(Light l)
        {
            if (!l)
                return 0;
            bool on = l.gameObject.activeInHierarchy && l.enabled;
            uint inten = (uint)Mathf.Clamp(Mathf.RoundToInt(l.intensity * 10f), 0, 255);
            Color32 c = l.color;
            return (on ? 1u : 0u) | (inten << 1) | ((uint)c.r << 9) | ((uint)c.g << 17) | ((uint)(c.b >> 1) << 25);
        }

        static byte PackLightSpriteState(LightSprite ls)
        {
            if (!ls)
                return 0;
            byte s = 0;
            if (ls.gameObject.activeInHierarchy)
                s |= 1;
            if (ls.SpriteRenderer && ls.SpriteRenderer.enabled)
                s |= 2;
            return s;
        }

        ItemFxCache BuildItemFxCache(GameObject root)
        {
            var rawPs = root.GetComponentsInChildren<ParticleSystem>(true);
            var psList = new List<ParticleSystem>(rawPs.Length);
            for (int i = 0; i < rawPs.Length; i++)
                if (!ShouldSkipParticleSystem(rawPs[i]))
                    psList.Add(rawPs[i]);
            var rawLr = root.GetComponentsInChildren<LineRenderer>(true);
            var lrList = new List<LineRenderer>(rawLr.Length);
            for (int i = 0; i < rawLr.Length; i++)
                if (!ShouldSkipLineRenderer(rawLr[i]))
                    lrList.Add(rawLr[i]);
            var cache = new ItemFxCache
            {
                systems = psList.ToArray(),
                systemStates = new byte[psList.Count],
                trails = root.GetComponentsInChildren<TrailRenderer>(true),
                lights = root.GetComponentsInChildren<Light>(true),
                lightSprites = root.GetComponentsInChildren<LightSprite>(true),
                lines = lrList.ToArray(),
                lineHashes = new int[lrList.Count],
                flares = root.GetComponentsInChildren<FlareBehaviour>(true),
                jets = root.GetComponentsInChildren<JetEngineBehaviour>(true)
            };
            cache.trailStates = new byte[cache.trails.Length];
            cache.lightStates = new uint[cache.lights.Length];
            cache.lightSpriteStates = new byte[cache.lightSprites.Length];
            cache.flareStates = new bool[cache.flares.Length];
            cache.jetStates = new byte[cache.jets.Length];
            return cache;
        }

        void WatchItemParticles()
        {
            if (!Host || !started || Time.unscaledTime < itemFxDue)
                return;
            float now = Time.unscaledTime;
            itemFxDue = now + 0.08f;

            // Prune destroyed items lazily if cache grew past active items
            if (itemFxCaches.Count > items.Count + 16)
            {
                var stale = new List<int>();
                foreach (var k in itemFxCaches.Keys)
                    if (!items.ContainsKey(k))
                        stale.Add(k);
                for (int i = 0; i < stale.Count; i++)
                    itemFxCaches.Remove(stale[i]);
            }

            List<int> changedPs = null;
            List<int> changedTr = null;
            List<int> changedLt = null;
            List<int> changedLs = null;

            foreach (var pair in items)
            {
                int id = pair.Key;
                var item = pair.Value;
                if (!item.root)
                    continue;

                if (!itemFxCaches.TryGetValue(id, out var cache))
                {
                    cache = BuildItemFxCache(item.root);
                    itemFxCaches[id] = cache;
                }

                // First pass records initial baseline without spamming packets for idle items.
                // Only actively emitting/burning/lit components trigger an initial sync packet.
                bool first = !cache.initialized;
                cache.initialized = true;

                if (changedPs != null) changedPs.Clear();
                if (changedTr != null) changedTr.Clear();
                if (changedLt != null) changedLt.Clear();
                if (changedLs != null) changedLs.Clear();

                for (int i = 0; i < cache.systems.Length && i < 255; i++)
                {
                    var ps = cache.systems[i];
                    byte cur = PackPsState(ps);
                    if (first)
                    {
                        cache.systemStates[i] = cur;
                        if ((cur & 3) == 3 && (cur & 4) != 0)
                        {
                            if (changedPs == null) changedPs = new List<int>(4);
                            changedPs.Add(i);
                        }
                    }
                    else if (cur != cache.systemStates[i])
                    {
                        cache.systemStates[i] = cur;
                        if (changedPs == null) changedPs = new List<int>(4);
                        changedPs.Add(i);
                    }
                }

                for (int i = 0; i < cache.trails.Length && i < 255; i++)
                {
                    byte cur = PackTrailState(cache.trails[i]);
                    if (first)
                    {
                        cache.trailStates[i] = cur;
                        if ((cur & 7) == 7)
                        {
                            if (changedTr == null) changedTr = new List<int>(2);
                            changedTr.Add(i);
                        }
                    }
                    else if (cur != cache.trailStates[i])
                    {
                        cache.trailStates[i] = cur;
                        if (changedTr == null) changedTr = new List<int>(2);
                        changedTr.Add(i);
                    }
                }

                for (int i = 0; i < cache.lights.Length && i < 255; i++)
                {
                    uint cur = PackLightState(cache.lights[i]);
                    if (first)
                    {
                        cache.lightStates[i] = cur;
                    }
                    else if (cur != cache.lightStates[i])
                    {
                        cache.lightStates[i] = cur;
                        if (changedLt == null) changedLt = new List<int>(2);
                        changedLt.Add(i);
                    }
                }

                for (int i = 0; i < cache.lightSprites.Length && i < 255; i++)
                {
                    byte cur = PackLightSpriteState(cache.lightSprites[i]);
                    if (first)
                    {
                        cache.lightSpriteStates[i] = cur;
                    }
                    else if (cur != cache.lightSpriteStates[i])
                    {
                        cache.lightSpriteStates[i] = cur;
                        if (changedLs == null) changedLs = new List<int>(2);
                        changedLs.Add(i);
                    }
                }

                // Deserialised already-lit flares
                for (int i = 0; i < cache.flares.Length; i++)
                {
                    var fl = cache.flares[i];
                    if (!fl)
                        continue;
                    bool on = fl.Activated;
                    if (on && !cache.flareStates[i])
                    {
                        cache.flareStates[i] = true;
                        int flareIdx = i;
                        Send(DebrisFx, w =>
                                       {
                                           w.Write(Finite(now, 1e9f));
                                           w.Write(ItemFxFlareLit);
                                           w.Write(id);
                                           w.Write(flareIdx);
                                           w.Write(false);
                                       });
                    }
                }

                // JetEngineBehaviour plasma/glow intensity
                for (int i = 0; i < cache.jets.Length; i++)
                {
                    var jet = cache.jets[i];
                    if (!jet)
                        continue;
                    var sr = jetPlasmaField?.GetValue(jet) as SpriteRenderer;
                    float alpha = sr ? sr.color.a : 0f;
                    byte q = (byte)Mathf.Clamp(Mathf.RoundToInt(alpha * 255f), 0, 255);
                    if (first)
                    {
                        cache.jetStates[i] = q;
                        if (q == 0)
                            continue;
                    }
                    int diff = Mathf.Abs(q - cache.jetStates[i]);
                    if (first || diff >= 10 || (q == 0 && cache.jetStates[i] != 0) ||
                        (q == 255 && cache.jetStates[i] != 255))
                    {
                        cache.jetStates[i] = q;
                        int jetIdx = i;
                        float val = q / 255f;
                        Send(DebrisFx, w =>
                                       {
                                           w.Write(Finite(now, 1e9f));
                                           w.Write(ItemFxJetIntensity);
                                           w.Write(id);
                                           w.Write(jetIdx);
                                           w.Write(val);
                                       });
                    }
                }

                // Generic LineRenderer beams / arcs / sights (zero idle traffic)
                for (int i = 0; i < cache.lines.Length && i < 16; i++)
                {
                    var lr = cache.lines[i];
                    if (!lr)
                        continue;
                    int h = HashLineRenderer(lr);
                    if (first)
                    {
                        cache.lineHashes[i] = h;
                        if (h == 17)
                            continue;
                    }
                    else if (h == cache.lineHashes[i])
                    {
                        continue;
                    }
                    cache.lineHashes[i] = h;
                    if (!GenericFxBudget())
                        continue;
                    int lrIdx = i;
                    bool on = h != 17;
                    bool world = lr.useWorldSpace;
                    float width = Finite(lr.widthMultiplier, 50f);
                    Color sc = lr.startColor;
                    Color ec = lr.endColor;
                    int n = on ? Math.Min(12, lr.positionCount) : 0;
                    Vector2[] pts = n > 0 ? new Vector2[n] : null;
                    for (int p = 0; p < n; p++)
                    {
                        int src = n == 1 ? 0 : p * (lr.positionCount - 1) / (n - 1);
                        pts[p] = lr.GetPosition(src);
                    }
                    Send(DebrisFx, w =>
                                   {
                                       w.Write(Finite(now, 1e9f));
                                       w.Write(ItemFxLineState);
                                       w.Write(id);
                                       w.Write(lrIdx);
                                       w.Write(on);
                                       if (!on)
                                           return;
                                       w.Write(world);
                                       w.Write(width);
                                       w.Write(Finite(sc.r, 20f));
                                       w.Write(Finite(sc.g, 20f));
                                       w.Write(Finite(sc.b, 20f));
                                       w.Write(Finite(sc.a, 2f));
                                       w.Write(Finite(ec.r, 20f));
                                       w.Write(Finite(ec.g, 20f));
                                       w.Write(Finite(ec.b, 20f));
                                       w.Write(Finite(ec.a, 2f));
                                       w.Write((byte)n);
                                       for (int p = 0; p < n; p++)
                                           Point(w, pts[p]);
                                   });
                }

                int totalChanges = (changedPs?.Count ?? 0) + (changedTr?.Count ?? 0) +
                                   (changedLt?.Count ?? 0) + (changedLs?.Count ?? 0);
                if (totalChanges == 0 || !GenericFxBudget())
                    continue;

                byte psCount = (byte)Math.Min(changedPs?.Count ?? 0, 32);
                byte trCount = (byte)Math.Min(changedTr?.Count ?? 0, 16);
                byte ltCount = (byte)Math.Min(changedLt?.Count ?? 0, 8);
                byte lsCount = (byte)Math.Min(changedLs?.Count ?? 0, 16);
                Send(DebrisFx, w =>
                               {
                                   w.Write(Finite(now, 1e9f));
                                   w.Write(ItemFxGenericState);
                                   w.Write(id);
                                   w.Write(0);
                                   w.Write(psCount);
                                   for (int k = 0; k < psCount; k++)
                                   {
                                       int idx = changedPs[k];
                                       w.Write((byte)idx);
                                       w.Write(cache.systemStates[idx]);
                                   }
                                   w.Write(trCount);
                                   for (int k = 0; k < trCount; k++)
                                   {
                                       int idx = changedTr[k];
                                       w.Write((byte)idx);
                                       w.Write(cache.trailStates[idx]);
                                   }
                                   w.Write(ltCount);
                                   for (int k = 0; k < ltCount; k++)
                                   {
                                       int idx = changedLt[k];
                                       w.Write((byte)idx);
                                       var l = cache.lights[idx];
                                       bool on = l && l.gameObject.activeInHierarchy && l.enabled;
                                       w.Write(on);
                                       w.Write(l ? Finite(l.intensity, 100f) : 0f);
                                       Color c = l ? l.color : Color.white;
                                       w.Write(Finite(c.r, 2f));
                                       w.Write(Finite(c.g, 2f));
                                       w.Write(Finite(c.b, 2f));
                                   }
                                   w.Write(lsCount);
                                   for (int k = 0; k < lsCount; k++)
                                   {
                                       int idx = changedLs[k];
                                       w.Write((byte)idx);
                                       w.Write(cache.lightSpriteStates[idx]);
                                   }
                               });
            }
        }

        void ClearItemParticles()
        {
            itemFxCaches.Clear();
            replicaAccelBolts.Clear();
            beamFlashes.Clear();
            javelinLastLengths.Clear();
            laserLastLengths.Clear();
            hostRocketIds.Clear();
            foreach (var go in replicaRockets.Values)
                if (go)
                    Destroy(go);
            replicaRockets.Clear();
            hostFireballIds.Clear();
            foreach (var go in replicaFireballs.Values)
                if (go)
                    Destroy(go);
            replicaFireballs.Clear();
            itemFxDue = itemGenericBudgetDue = 0;
            itemProjSerial = itemGenericBudget = pendingHostRocketId = activeRocketSeed = 0;
            activeRocketObj = null;
            activeRayCannon = null;
            activeRayCannonHit = false;
        }

        void RegisterBeamFlash(LineRenderer lr, SpriteRenderer glow, float duration)
        {
            float until = Time.unscaledTime + Mathf.Clamp(duration, 0.04f, 2f);
            for (int i = 0; i < beamFlashes.Count; i++)
            {
                if (beamFlashes[i].line == lr)
                {
                    beamFlashes[i].glow = glow;
                    beamFlashes[i].until = until;
                    return;
                }
            }
            if (beamFlashes.Count < 64)
                beamFlashes.Add(new BeamFlash { line = lr, glow = glow, until = until });
        }

        void TickItemVisuals()
        {
            float now = Time.unscaledTime;
            for (int i = beamFlashes.Count - 1; i >= 0; i--)
            {
                var f = beamFlashes[i];
                if (!f.line || now >= f.until)
                {
                    if (f.line)
                        f.line.enabled = false;
                    if (f.glow)
                        f.glow.enabled = false;
                    beamFlashes.RemoveAt(i);
                }
            }
            if (!Guest || !InMap)
                return;
            // Per-frame barrel-locked lasers eliminate snapshot lag on moving launchers & laser sights.
            foreach (var pair in items)
            {
                var x = pair.Value;
                if (!x.root)
                    continue;
                var javelins = x.root.GetComponentsInChildren<JavelinBehaviour>(true);
                for (int i = 0; i < javelins.Length; i++)
                {
                    var j = javelins[i];
                    if (!j || !j.Laser || !j.Laser.enabled || !j.RayStart)
                        continue;
                    Vector2 origin = j.RayStart.position;
                    Vector2 dir = j.RayStart.right;
                    float dist = 100f;
                    var hit = Physics2D.Raycast(origin, dir, dist, j.LayerMask);
                    if (hit.collider)
                        dist = hit.distance;
                    else if (javelinLastLengths.TryGetValue(j, out float prevLen))
                        dist = Mathf.Clamp(prevLen, 1f, 200f);
                    javelinLastLengths[j] = dist;
                    Vector2 end = origin + dir * dist;
                    j.Laser.useWorldSpace = true;
                    j.Laser.positionCount = 2;
                    j.Laser.SetPosition(0, origin);
                    j.Laser.SetPosition(1, end);
                }
                var lasers = x.root.GetComponentsInChildren<LaserBehaviour>(true);
                for (int i = 0; i < lasers.Length; i++)
                {
                    var l = lasers[i];
                    if (!l || !l.Activated || !l.LineRenderer || !l.LineRenderer.enabled)
                        continue;
                    Vector2 origin = l.transform.TransformPoint(l.barrelPosition);
                    Vector2 dir = l.transform.TransformDirection(l.barrelDirection).normalized;
                    float dist = Mathf.Max(0.1f, l.Range);
                    var hit = Physics2D.Raycast(origin, dir, dist, l.LayersToHit);
                    if (hit.collider)
                        dist = hit.distance;
                    else if (laserLastLengths.TryGetValue(l, out float prevLen))
                        dist = Mathf.Clamp(prevLen, 0.2f, l.Range);
                    laserLastLengths[l] = dist;
                    Vector2 end = origin + dir * dist;
                    l.LineRenderer.useWorldSpace = true;
                    l.LineRenderer.positionCount = 2;
                    l.LineRenderer.SetPosition(0, origin);
                    l.LineRenderer.SetPosition(1, end);
                    if (l.ImpactParticles)
                        l.ImpactParticles.transform.position = end;
                    if (l.SmokeParticles)
                        l.SmokeParticles.transform.position = end;
                }
            }
        }

        static T FindChildComponent<T>(Item x, int index) where T : Component
        {
            if (x == null || !x.root || index < 0)
                return null;
            var arr = x.root.GetComponentsInChildren<T>(true);
            return index < arr.Length ? arr[index] : null;
        }

        void ReadItemParticleFx(float time, byte kind, int id, int index, BinaryReader r)
        {
            if (kind == ItemFxAtomBomb)
            {
                var pos = Point(r);
                GameObject prefab = null;
                if (items.TryGetValue(id, out var x))
                    prefab = FindChildComponent<AtomBombBehaviour>(x, index)?.ExplosionPrefab;
                if (!prefab)
                    return;
                QueueFx(time, () =>
                              {
                                  if (!prefab)
                                      return;
                                  var go = Instantiate(prefab, (Vector3)pos, Quaternion.identity);
                                  MarkReplicaExplosionVisuals(go);
                              });
            }
            else if (kind == ItemFxExplosiveVfx)
            {
                var pos = Point(r);
                GameObject prefab = null;
                if (items.TryGetValue(id, out var x))
                    prefab = FindChildComponent<ExplosiveBehaviour>(x, index)?.VFXOverride;
                if (!prefab)
                    return;
                QueueFx(time, () =>
                              {
                                  if (!prefab)
                                      return;
                                  var go = Instantiate(prefab, (Vector3)pos, Quaternion.identity);
                                  MarkReplicaExplosionVisuals(go);
                              });
            }
            else if (kind == ItemFxSpikeGrenadeVfx)
            {
                var pos = Point(r);
                GameObject prefab = null;
                if (items.TryGetValue(id, out var x))
                    prefab = FindChildComponent<SpikeGrenadeBehaviour>(x, index)?.ExplosionVFX;
                if (!prefab)
                    return;
                QueueFx(time, () =>
                              {
                                  if (!prefab)
                                      return;
                                  var go = Instantiate(prefab, (Vector3)pos, Quaternion.identity);
                                  MarkReplicaExplosionVisuals(go);
                              });
            }
            else if (kind == ItemFxSeismicCharge)
            {
                var pos = Point(r);
                GameObject prefab = null;
                if (items.TryGetValue(id, out var x))
                    prefab = FindChildComponent<SeismicChargeBehaviour>(x, index)?.ExplosionPrefab;
                if (!prefab)
                    return;
                QueueFx(time, () =>
                              {
                                  if (!prefab)
                                      return;
                                  var go = Instantiate(prefab, (Vector3)pos, Quaternion.identity);
                                  MarkReplicaExplosionVisuals(go);
                              });
            }
            else if (kind == ItemFxDecimatorBlackHole)
            {
                var pos = Point(r);
                GameObject prefab = null;
                if (items.TryGetValue(id, out var x))
                    prefab = FindChildComponent<DecimatorBehaviour>(x, index)?.BlackHole;
                if (!prefab)
                    return;
                QueueFx(time, () =>
                              {
                                  if (!prefab)
                                      return;
                                  var go = Instantiate(prefab, (Vector3)pos, Quaternion.identity);
                                  MarkReplicaExplosionVisuals(go);
                              });
            }
            else if (kind == ItemFxDecimatorDelete)
            {
                var pos = Point(r);
                GameObject prefab = null;
                if (items.TryGetValue(id, out var x))
                    prefab = FindChildComponent<DecimatorBehaviour>(x, index)?.DeleteEffect;
                if (!prefab)
                    return;
                QueueFx(time, () =>
                              {
                                  if (prefab)
                                      Instantiate(prefab, (Vector3)pos, Quaternion.identity);
                              });
            }
            else if (kind == ItemFxMachineryExplosion)
            {
                var pos = Point(r);
                GameObject prefab = null;
                if (items.TryGetValue(id, out var x))
                    prefab = FindChildComponent<DamagableMachineryBehaviour>(x, index)?.ExplosionPrefab;
                if (!prefab)
                    return;
                QueueFx(time, () =>
                              {
                                  if (!prefab)
                                      return;
                                  var go = Instantiate(prefab, (Vector3)pos, Quaternion.identity);
                                  MarkReplicaExplosionVisuals(go);
                              });
            }
            else if (kind == ItemFxMachinerySpark)
            {
                var pos = Point(r);
                GameObject prefab = null;
                if (items.TryGetValue(id, out var x))
                    prefab = FindChildComponent<DamagableMachineryBehaviour>(x, index)?.SparkPrefab;
                if (!prefab)
                    return;
                QueueFx(time, () =>
                              {
                                  if (prefab)
                                      Instantiate(prefab, (Vector3)pos, Quaternion.identity);
                              });
            }
            else if (kind == ItemFxRocketHit)
            {
                int projId = id;
                var pos = Point(r);
                QueueFx(time, () =>
                              {
                                  if (!replicaRockets.TryGetValue(projId, out var go))
                                      return;
                                  replicaRockets.Remove(projId);
                                  if (!go)
                                      return;
                                  go.transform.position = pos;
                                  var lr = go.GetComponent<LaunchedRocketBehaviour>();
                                  var ps = lr ? rocketSystemField?.GetValue(lr) as ParticleSystem : null;
                                  if (ps)
                                  {
                                      ps.transform.SetParent(null, true);
                                      ps.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                                      ps.gameObject.AddComponent<DeleteAfterTime>().Life = 5f;
                                  }
                                  Destroy(go);
                              });
            }
            else if (kind == ItemFxJavelinExplode)
            {
                var pos = Point(r);
                // Capture prefab & trail BEFORE Remove destroys x.root!
                GameObject explosionPrefab = null;
                ParticleSystem trail = null;
                GameObject glow = null;
                if (items.TryGetValue(id, out var x))
                {
                    var jav = FindChildComponent<JavelinMissileBehaviour>(x, index);
                    if (jav)
                    {
                        explosionPrefab = jav.ExplosionEffect;
                        trail = jav.TrailParticleEffect;
                        glow = jav.Glow;
                        if (trail)
                        {
                            trail.transform.SetParent(null, true);
                            trail.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                            trail.gameObject.AddComponent<DeleteAfterTime>().Life = 5f;
                        }
                    }
                }
                QueueFx(time, () =>
                              {
                                  if (glow)
                                      glow.SetActive(false);
                                  if (explosionPrefab && !WaterBehaviour.IsPointUnderWater(pos))
                                  {
                                      var go = Instantiate(explosionPrefab, (Vector3)pos, Quaternion.identity);
                                      MarkReplicaExplosionVisuals(go);
                                  }
                              });
            }
            else if (kind == ItemFxJavelinEmp)
            {
                var pos = Point(r);
                GameObject sparkPrefab = null;
                if (items.TryGetValue(id, out var x))
                    sparkPrefab = FindChildComponent<JavelinMissileBehaviour>(x, index)?.SparkPrefab;
                QueueFx(time, () =>
                              {
                                  if (sparkPrefab)
                                      Instantiate(sparkPrefab, (Vector3)pos, Quaternion.identity);
                                  if (items.TryGetValue(id, out var x2))
                                  {
                                      var jav = FindChildComponent<JavelinMissileBehaviour>(x2, index);
                                      if (jav && jav.TrailParticleEffect)
                                          jav.TrailParticleEffect.gameObject.SetActive(false);
                                  }
                              });
            }
            else if (kind == ItemFxFireworkUse)
            {
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x))
                                      return;
                                  var fw = FindChildComponent<FireworksBehaviour>(x, index);
                                  if (!fw)
                                      return;
                                  fw.Activated = true;
                                  if (fw.ParticleSystem)
                                      fw.ParticleSystem.Play(false);
                              });
            }
            else if (kind == ItemFxFireworkBurst)
            {
                var pos = Point(r);
                float scale = Number(r, 500f);
                int burstIdx = r.ReadInt32();
                // Capture burst prefab BEFORE Remove destroys x.root!
                GameObject prefab = null;
                if (items.TryGetValue(id, out var x))
                {
                    var fw = FindChildComponent<FireworksBehaviour>(x, index);
                    if (fw)
                    {
                        if (burstIdx == -1)
                            prefab = fw.FireworksNuke;
                        else if (burstIdx >= 1000 && fw.LowChanceBursts != null)
                        {
                            int p = burstIdx - 1000;
                            if (p >= 0 && p < fw.LowChanceBursts.Length)
                                prefab = fw.LowChanceBursts[p];
                        }
                        else if (fw.Bursts != null && burstIdx >= 0 && burstIdx < fw.Bursts.Length)
                            prefab = fw.Bursts[burstIdx];
                    }
                }
                if (!prefab)
                    return;
                QueueFx(time, () =>
                              {
                                  if (!prefab)
                                      return;
                                  var obj = Instantiate(prefab, (Vector3)pos, Quaternion.identity);
                                  if (burstIdx != -1 && obj)
                                  {
                                      float s = Mathf.Max(0.01f, scale);
                                      obj.transform.localScale = Vector3.one * s;
                                      var ps = obj.GetComponent<ParticleSystem>();
                                      if (ps)
                                      {
                                          var main = ps.main;
                                          main.simulationSpeed = 1f / s;
                                      }
                                  }
                                  MarkReplicaExplosionVisuals(obj);
                              });
            }
            else if (kind == ItemFxFlareLit)
            {
                bool fromUse = r.ReadBoolean();
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x))
                                      return;
                                  var fl = FindChildComponent<FlareBehaviour>(x, index);
                                  if (!fl)
                                      return;
                                  fl.Activated = true;
                                  if (fl.TorchBehaviour)
                                      fl.TorchBehaviour.enabled = true;
                                  if (fl.FlareTopSprite)
                                      fl.FlareTopSprite.enabled = false;
                                  if (fl.FlareSystem)
                                      fl.FlareSystem.Play(true);
                                  if (fromUse && fl.FlareTopSystem)
                                      fl.FlareTopSystem.Play(false);
                              });
            }
            else if (kind == ItemFxJetIntensity)
            {
                float val = Number(r, 2f);
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x))
                                      return;
                                  var jet = FindChildComponent<JetEngineBehaviour>(x, index);
                                  if (jet)
                                      jetSetIntensityMethod?.Invoke(jet, new object[] { val });
                              });
            }
            else if (kind == ItemFxLineState)
            {
                bool on = r.ReadBoolean();
                bool world = false;
                float width = 0f;
                Color sc = Color.white, ec = Color.white;
                Vector3[] pts = null;
                if (on)
                {
                    world = r.ReadBoolean();
                    width = Number(r, 50f);
                    sc = new Color(Number(r, 20f), Number(r, 20f), Number(r, 20f), Number(r, 2f));
                    ec = new Color(Number(r, 20f), Number(r, 20f), Number(r, 20f), Number(r, 2f));
                    int n = r.ReadByte();
                    if (n < 2 || n > 16)
                        return;
                    pts = new Vector3[n];
                    for (int p = 0; p < n; p++)
                        pts[p] = Point(r);
                }
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x) || !x.root)
                                      return;
                                  if (!itemFxCaches.TryGetValue(id, out var cache))
                                  {
                                      cache = BuildItemFxCache(x.root);
                                      itemFxCaches[id] = cache;
                                  }
                                  if (index < 0 || index >= cache.lines.Length || !cache.lines[index])
                                      return;
                                  var lr = cache.lines[index];
                                  lr.enabled = on;
                                  if (!on || pts == null)
                                      return;
                                  lr.useWorldSpace = world;
                                  lr.widthMultiplier = width;
                                  lr.startColor = sc;
                                  lr.endColor = ec;
                                  lr.positionCount = pts.Length;
                                  lr.SetPositions(pts);
                              });
            }
            else if (kind == ItemFxAcceleratorBall)
            {
                var pos = Point(r);
                var dir = Point(r);
                float energy = Number(r, 1e6f), radius = Number(r, 100f),
                      speed = Number(r, 500f), size = Number(r, 20f);
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x))
                                      return;
                                  var gun = FindChildComponent<AcceleratorGunBehaviour>(x, index);
                                  if (!gun || !gun.ProjectilePrefab)
                                      return;
                                  var go = Instantiate(gun.ProjectilePrefab, (Vector3)pos, Quaternion.identity);
                                  if (!go)
                                      return;
                                  go.transform.right = dir;
                                  go.transform.localScale = Vector3.one * Mathf.Max(0.05f, size);
                                  var bolt = go.GetComponent<AcceleratorBoltBehaviour>();
                                  if (bolt)
                                  {
                                      replicaAccelBolts.Add(bolt.GetInstanceID());
                                      bolt.EnergyLevel = energy;
                                      bolt.AoERadius = radius;
                                      bolt.Speed = speed;
                                      bolt.ActivationDelay = speed > 0.001f ? radius / speed * 2f : 0f;
                                      bolt.CameraShakeAmount = energy * 0.05f;
                                  }
                                  var audio = go.GetComponent<AudioSource>();
                                  if (audio)
                                      audio.Stop();
                                  Destroy(go, 12f);
                              });
            }
            else if (kind == ItemFxBeamFlash)
            {
                byte sub = r.ReadByte();
                float duration = Number(r, 5f);
                float extra = Number(r, 2000f);
                bool world = r.ReadBoolean();
                float width = Number(r, 50f);
                var sc = new Color(Number(r, 20f), Number(r, 20f), Number(r, 20f), Number(r, 2f));
                var ec = new Color(Number(r, 20f), Number(r, 20f), Number(r, 20f), Number(r, 2f));
                int n = r.ReadByte();
                if (n < 2 || n > 16)
                    return;
                var pts = new Vector3[n];
                for (int i = 0; i < n; i++)
                    pts[i] = Point(r);
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x) || !x.root)
                                      return;
                                  LineRenderer lr = null;
                                  SpriteRenderer glow = null;
                                  if (sub == 0)
                                  {
                                      var g = FindChildComponent<BeamCannonBehaviour>(x, index);
                                      if (!g)
                                          return;
                                      lr = g.LineRenderer;
                                      glow = g.GlowSprite;
                                      if (glow)
                                      {
                                          glow.enabled = true;
                                          beamCannonSetupGlowMethod?.Invoke(g, new object[] { extra });
                                      }
                                      if (CameraShakeBehaviour.main)
                                          CameraShakeBehaviour.main.Shake(g.ScreenShake, pts[0], 1f);
                                  }
                                  else if (sub == 1)
                                  {
                                      var g = FindChildComponent<BeamRepeaterBehaviour>(x, index);
                                      if (!g)
                                          return;
                                      lr = g.LaserRenderer;
                                      if (g.Muzzleflash)
                                          g.Muzzleflash.Play();
                                      if (CameraShakeBehaviour.main)
                                          CameraShakeBehaviour.main.Shake(extra, pts[0], 1f);
                                  }
                                  else if (sub == 2)
                                  {
                                      var g = FindChildComponent<BeamformerBehaviour>(x, index);
                                      if (!g)
                                          return;
                                      lr = g.BeamLineRenderer;
                                      if (g.MuzzleFlash)
                                          g.MuzzleFlash.Play();
                                  }
                                  else if (sub == 3)
                                  {
                                      var g = FindChildComponent<RailgunBehaviour>(x, index);
                                      if (!g)
                                          return;
                                      lr = g.TrailRenderer;
                                      if (g.Muzzleflash)
                                          g.Muzzleflash.Play();
                                      if (CameraShakeBehaviour.main)
                                          CameraShakeBehaviour.main.Shake(extra, pts[0], 1f);
                                  }
                                  else if (sub == 4)
                                  {
                                      var g = FindChildComponent<RayCannonBehaviour>(x, index);
                                      if (!g)
                                          return;
                                      lr = g.RayRenderer;
                                      glow = g.GlowSprite;
                                      if (glow)
                                          glow.enabled = true;
                                      if (g.MuzzleParticles)
                                          g.MuzzleParticles.Play();
                                      if (CameraShakeBehaviour.main)
                                          CameraShakeBehaviour.main.Shake(extra, pts[0], 1f);
                                  }
                                  if (!lr)
                                      return;
                                  lr.useWorldSpace = world;
                                  lr.widthMultiplier = width;
                                  lr.startColor = sc;
                                  lr.endColor = ec;
                                  lr.positionCount = pts.Length;
                                  lr.SetPositions(pts);
                                  lr.enabled = true;
                                  RegisterBeamFlash(lr, glow, duration);
                              });
            }
            else if (kind == ItemFxJavelinTakeOff)
            {
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x) || !x.root)
                                      return;
                                  var jav = FindChildComponent<JavelinMissileBehaviour>(x, index);
                                  if (!jav)
                                      return;
                                  if (jav.TrailParticleEffect)
                                  {
                                      jav.TrailParticleEffect.gameObject.SetActive(true);
                                      jav.TrailParticleEffect.Clear();
                                      jav.TrailParticleEffect.Play(true);
                                  }
                                  if (jav.Glow)
                                      jav.Glow.SetActive(true);
                                  if (CameraShakeBehaviour.main)
                                      CameraShakeBehaviour.main.Shake(6f, jav.transform.position, 1f);
                              });
            }
            else if (kind == ItemFxMisc)
            {
                ReadMiscItemFx(time, id, index, r);
            }
            else if (kind == ItemFxGenericState)
            {
                byte psCount = r.ReadByte();
                if (psCount > 32)
                    return;
                var psUpdates = new byte[psCount * 2];
                for (int k = 0; k < psCount; k++)
                {
                    psUpdates[k * 2] = r.ReadByte();
                    psUpdates[k * 2 + 1] = r.ReadByte();
                }
                byte trCount = r.ReadByte();
                if (trCount > 16)
                    return;
                var trUpdates = new byte[trCount * 2];
                for (int k = 0; k < trCount; k++)
                {
                    trUpdates[k * 2] = r.ReadByte();
                    trUpdates[k * 2 + 1] = r.ReadByte();
                }
                byte ltCount = r.ReadByte();
                if (ltCount > 8)
                    return;
                var ltIdx = new byte[ltCount];
                var ltOn = new bool[ltCount];
                var ltInt = new float[ltCount];
                var ltCol = new Color[ltCount];
                for (int k = 0; k < ltCount; k++)
                {
                    ltIdx[k] = r.ReadByte();
                    ltOn[k] = r.ReadBoolean();
                    ltInt[k] = Number(r, 100f);
                    ltCol[k] = new Color(Number(r, 2f), Number(r, 2f), Number(r, 2f), 1f);
                }
                byte lsCount = r.ReadByte();
                if (lsCount > 16)
                    return;
                var lsUpdates = new byte[lsCount * 2];
                for (int k = 0; k < lsCount; k++)
                {
                    lsUpdates[k * 2] = r.ReadByte();
                    lsUpdates[k * 2 + 1] = r.ReadByte();
                }
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x) || !x.root)
                                      return;
                                  if (!itemFxCaches.TryGetValue(id, out var cache))
                                  {
                                      cache = BuildItemFxCache(x.root);
                                      itemFxCaches[id] = cache;
                                  }
                                  for (int k = 0; k < psCount; k++)
                                  {
                                      int idx = psUpdates[k * 2];
                                      byte s = psUpdates[k * 2 + 1];
                                      if (idx >= cache.systems.Length || !cache.systems[idx])
                                          continue;
                                      var ps = cache.systems[idx];
                                      bool active = (s & 1) != 0;
                                      bool playing = (s & 2) != 0;
                                      bool emit = (s & 4) != 0;
                                      bool wasActive = ps.gameObject.activeSelf;
                                      if (wasActive != active && ps.transform != x.root.transform)
                                          ps.gameObject.SetActive(active);
                                      var em = ps.emission;
                                      em.enabled = emit;
                                      if (active && playing && (!ps.isPlaying || !wasActive))
                                          ps.Play(true);
                                      else if (!playing && ps.isPlaying)
                                          ps.Stop(false, ParticleSystemStopBehavior.StopEmitting);
                                  }
                                  for (int k = 0; k < trCount; k++)
                                  {
                                      int idx = trUpdates[k * 2];
                                      byte s = trUpdates[k * 2 + 1];
                                      if (idx >= cache.trails.Length || !cache.trails[idx])
                                          continue;
                                      var tr = cache.trails[idx];
                                      bool active = (s & 1) != 0;
                                      if (tr.gameObject.activeSelf != active && tr.transform != x.root.transform)
                                          tr.gameObject.SetActive(active);
                                      tr.enabled = (s & 2) != 0;
                                      tr.emitting = (s & 4) != 0;
                                  }
                                  for (int k = 0; k < ltCount; k++)
                                  {
                                      int idx = ltIdx[k];
                                      if (idx >= cache.lights.Length || !cache.lights[idx])
                                          continue;
                                      var l = cache.lights[idx];
                                      l.enabled = ltOn[k];
                                      l.intensity = ltInt[k];
                                      l.color = ltCol[k];
                                  }
                                  for (int k = 0; k < lsCount; k++)
                                  {
                                      int idx = lsUpdates[k * 2];
                                      byte s = lsUpdates[k * 2 + 1];
                                      if (idx >= cache.lightSprites.Length || !cache.lightSprites[idx])
                                          continue;
                                      var ls = cache.lightSprites[idx];
                                      if (ls.SpriteRenderer)
                                          ls.SpriteRenderer.enabled = (s & 2) != 0;
                                  }
                              });
            }
        }

        void ReadMiscItemFx(float time, int id, int index, BinaryReader r)
        {
            byte sub = r.ReadByte();
            if (sub == MiscTankShot)
            {
                var pos = Point(r);
                var dir = Point(r);
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x))
                                      return;
                                  var tb = FindChildComponent<TankBarrelBehaviour>(x, index);
                                  if (!tb)
                                      return;
                                  if (tb.muzzleFlash)
                                      Instantiate(tb.muzzleFlash, (Vector3)pos, Quaternion.identity).transform.right = dir;
                                  if (tb.SmokeParticles)
                                      tb.SmokeParticles.Play();
                              });
            }
            else if (sub == MiscRayCannonBlast)
            {
                var pos = Point(r);
                GameObject prefab = null;
                if (items.TryGetValue(id, out var x))
                    prefab = FindChildComponent<RayCannonBehaviour>(x, index)?.ExplosionPrefab;
                QueueFx(time, () =>
                              {
                                  if (!prefab)
                                      return;
                                  var go = Instantiate(prefab, (Vector3)pos, Quaternion.identity);
                                  MarkReplicaExplosionVisuals(go);
                              });
            }
            else if (sub == MiscPowerHammerHit)
            {
                var pos = Point(r);
                float z = Number(r, 3600f);
                float sx = Number(r, 50f);
                float sy = Number(r, 50f);
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x))
                                      return;
                                  var ph = FindChildComponent<PowerHammerBehaviour>(x, index);
                                  if (!ph || !ph.HammerEffectPrefab)
                                      return;
                                  var go = Instantiate(ph.HammerEffectPrefab, (Vector3)pos, Quaternion.Euler(0, 0, z));
                                  if (go)
                                      go.transform.localScale = new Vector3(sx, sy, 1f);
                              });
            }
            else if (sub == MiscExcaliburCast)
            {
                int projId = r.ReadInt32();
                var pos = Point(r);
                var dir = Point(r);
                float force = Number(r, 5000f);
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x))
                                      return;
                                  var ex = FindChildComponent<ExcaliburBehaviour>(x, index);
                                  if (!ex || !ex.FireBallPrefab)
                                      return;
                                  var go = Instantiate(ex.FireBallPrefab, (Vector3)pos, Quaternion.identity);
                                  if (!go)
                                      return;
                                  var rb = go.GetComponent<Rigidbody2D>();
                                  if (rb)
                                  {
                                      rb.simulated = true;
                                      rb.AddForce(dir * force, ForceMode2D.Impulse);
                                  }
                                  var fbCol = go.GetComponent<Collider2D>();
                                  if (fbCol && x.root)
                                  {
                                      var cols = x.root.GetComponentsInChildren<Collider2D>();
                                      for (int i = 0; i < cols.Length; i++)
                                          if (cols[i])
                                              IgnoreCollisionStackController.IgnoreCollisionSubstituteMethod(fbCol, cols[i]);
                                  }
                                  if (replicaFireballs.Count > 64)
                                      replicaFireballs.Clear();
                                  replicaFireballs[projId] = go;
                                  Destroy(go, 12f);
                              });
            }
            else if (sub == MiscFireballProjHit)
            {
                int projId = id;
                var pos = Point(r);
                QueueFx(time, () =>
                              {
                                  if (!replicaFireballs.TryGetValue(projId, out var go))
                                      return;
                                  replicaFireballs.Remove(projId);
                                  if (!go)
                                      return;
                                  var fb = go.GetComponent<FireballBehaviour>();
                                  if (fb)
                                  {
                                      if (fb.ExplosionEffect)
                                          Instantiate(fb.ExplosionEffect, (Vector3)pos, Quaternion.identity);
                                      for (int j = 0; j < go.transform.childCount; j++)
                                      {
                                          var cps = go.transform.GetChild(j).GetComponent<ParticleSystem>();
                                          if (cps)
                                          {
                                              var em = cps.emission;
                                              em.rateOverTime = 0f;
                                              em.rateOverDistance = 0f;
                                          }
                                      }
                                      if (fb.ParticleSystem)
                                      {
                                          var em2 = fb.ParticleSystem.emission;
                                          em2.rateOverTime = 0f;
                                          em2.rateOverDistance = 0f;
                                      }
                                      if (fb.Rigidbody)
                                      {
                                          fb.Rigidbody.isKinematic = true;
                                          fb.Rigidbody.constraints = RigidbodyConstraints2D.FreezeAll;
                                      }
                                      if (fb.DAT)
                                          fb.DAT.enabled = true;
                                  }
                              });
            }
            else if (sub == MiscStickyArm)
            {
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x))
                                      return;
                                  var sg = FindChildComponent<StickyGrenadeBehaviour>(x, index);
                                  if (!sg)
                                      return;
                                  applying = true;
                                  try
                                  {
                                      sg.StartBlinking();
                                  }
                                  finally
                                  {
                                      applying = false;
                                  }
                              });
            }
            else if (sub == MiscSpikeIgnite)
            {
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x))
                                      return;
                                  var sg = FindChildComponent<SpikeGrenadeBehaviour>(x, index);
                                  if (sg && sg.Light)
                                      sg.Light.enabled = true;
                              });
            }
            else if (sub == MiscRocketLaunch)
            {
                int projId = r.ReadInt32();
                var pos = Point(r);
                var dir = Point(r);
                float shake = Number(r, 100f);
                int seed = r.ReadInt32();
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x))
                                      return;
                                  var rl = FindChildComponent<RocketLauncherBehaviour>(x, index);
                                  if (!rl || !rl.Projectile)
                                      return;
                                  if (CameraShakeBehaviour.main)
                                      CameraShakeBehaviour.main.Shake(shake, pos, 1f);
                                  var go = Instantiate(rl.Projectile, (Vector3)pos, Quaternion.identity);
                                  if (!go)
                                      return;
                                  go.transform.right = dir;
                                  var lr = go.GetComponent<LaunchedRocketBehaviour>();
                                  if (lr && rocketSeedField != null)
                                      rocketSeedField.SetValue(lr, (float)(Mathf.Abs(seed) % 100000) * 0.01f);
                                  var rb = go.GetComponent<Rigidbody2D>();
                                  if (rb)
                                      rb.simulated = true;
                                  if (replicaRockets.Count > 128)
                                      replicaRockets.Clear();
                                  replicaRockets[projId] = go;
                                  Destroy(go, 12f);
                              });
            }
            else if (sub == MiscLaserTurretBreak)
            {
                var pos = Point(r);
                GameObject prefab = null;
                if (items.TryGetValue(id, out var x))
                    prefab = FindChildComponent<LaserTurretBehaviour>(x, index)?.BreakEffect;
                QueueFx(time, () =>
                              {
                                  if (prefab)
                                      Instantiate(prefab, (Vector3)pos, Quaternion.identity);
                              });
            }
            else if (sub == MiscEffectGunShot)
            {
                var pos = Point(r);
                var dir = Point(r);
                QueueFx(time, () =>
                              {
                                  if (!items.TryGetValue(id, out var x))
                                      return;
                                  var eg = FindChildComponent<EffectGunBehaviour>(x, index);
                                  if (!eg || !eg.Muzzleflash)
                                      return;
                                  Instantiate(eg.Muzzleflash, (Vector3)pos, eg.transform.rotation).transform.right = dir;
                              });
            }
            else if (sub == MiscWhOpening)
            {
                var pos = Point(r);
                GameObject prefab = null;
                if (items.TryGetValue(id, out var x))
                    prefab = FindChildComponent<WhOpening>(x, index)?.Wh;
                QueueFx(time, () =>
                              {
                                  if (!prefab)
                                      return;
                                  var go = Instantiate(prefab, (Vector3)pos, Quaternion.identity);
                                  MarkReplicaExplosionVisuals(go);
                              });
            }
            else if (sub == MiscRaygunBlast)
            {
                var pos = Point(r);
                QueueFx(time, () =>
                              {
                                  var prefab = Resources.Load<GameObject>("Prefabs/RaygunExplosion");
                                  if (prefab)
                                      Instantiate(prefab, (Vector3)pos, Quaternion.identity);
                              });
            }
            else if (sub == MiscSentryExplode)
            {
                var pos = Point(r);
                float rot = Number(r, 3600f);
                float sx = Number(r, 50f);
                float sy = Number(r, 50f);
                QueueFx(time, () =>
                              {
                                  if (CameraShakeBehaviour.main)
                                      CameraShakeBehaviour.main.Shake(10f, pos);
                                  var expPrefab = Resources.Load<GameObject>("Prefabs/Explosion");
                                  if (expPrefab)
                                      Instantiate(expPrefab, (Vector3)pos, Quaternion.identity);
                                  var debrisPrefab = Resources.Load<GameObject>("Prefabs/SentryTurretDebris");
                                  if (debrisPrefab)
                                  {
                                      var go = Instantiate(debrisPrefab, (Vector3)pos, Quaternion.Euler(0, 0, rot));
                                      go.transform.localScale = new Vector3(sx, sy, 1f);
                                  }
                              });
            }
            else if (sub == MiscLavaSplash)
            {
                var pos = Point(r);
                float size = Number(r, 20f);
                QueueFx(time, () =>
                              {
                                  var lava = UnityEngine.Object.FindObjectOfType<LavaBehaviour>();
                                  if (!lava || !lava.ImpactPrefab)
                                      return;
                                  var go = Instantiate(lava.ImpactPrefab, (Vector3)pos, Quaternion.identity);
                                  var ps = go ? go.GetComponent<ParticleSystem>() : null;
                                  if (ps)
                                  {
                                      var shape = ps.shape;
                                      shape.radius = size;
                                  }
                              });
            }
        }
    }
}

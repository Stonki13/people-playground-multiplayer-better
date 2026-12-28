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
        // Special weapons & misc visuals (51..66)
        const byte ItemFxArchelixShot = 51;
        const byte ItemFxArchelixHit = 52;
        const byte ItemFxIonBoltSpawn = 53;
        const byte ItemFxIonBoltHit = 54;
        const byte ItemFxNeedlerShot = 55;
        const byte ItemFxNeedleHit = 56;
        const byte ItemFxPhysicsGunState = 57;
        const byte ItemFxWormStaffState = 58;
        const byte ItemFxTempRayState = 59;
        const byte ItemFxStunnerImpact = 60;
        const byte ItemFxAdhesiveCoupler = 61;
        const byte ItemFxDulcamarus = 62;
        const byte ItemFxReactorArc = 63;
        const byte ItemFxNukeShockwave = 64;
        const byte ItemFxExhaust = 65;
        const byte ItemFxDeviceVisual = 66;
        const byte ItemFxGoreString = 67;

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
            // Cached per-item FX & special-weapon component lists (eliminates repeated GetComponentsInChildren)
            public LaserBehaviour[] lasers;
            public IonThrusterBehaviour[] ions;
            public HoverThrusterBehaviour[] hovers;
            public ThrusterbedBehaviour[] beds;
            public EnergySwordBehaviour[] swords;
            public TeslaCoilBehaviour[] teslas;
            public FlamethrowerBehaviour[] flames;
            public LightningGunBehaviour[] lguns;
            public PhysicsGunBehaviour[] physGuns;
            public WormStaffBehaviour[] wormStaffs;
            public TemperatureRayGunBehaviour[] tempRays;
            public AdhesiveCouplerBehaviour[] couplers;
            public DulcamarusBehaviour[] dulcs;
            public ExhaustEffectsBehaviour[] exhausts;
            public ChainsawBehaviour[] chainsaws;
            public TelevisionBehaviour[] tvs;
            public JukeboxBehaviour[] jukeboxes;
            public RadioBehaviour[] radios;
            public CosmeticRotationBehaviour[] cosmeticRots;
            public MetronomeBehaviour[] metronomes;
            public DamagableMachineryBehaviour[] machinery;
            public bool initialized;
            public bool hasAnyFx;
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
        readonly Dictionary<LaserBehaviour, Vector3[]> laserHostPoints =
            new Dictionary<LaserBehaviour, Vector3[]>();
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
        static readonly System.Reflection.FieldInfo goreLinesField =
            AccessTools.Field(typeof(GoreStringBehaviour), "lines");
        readonly Dictionary<GoreStringBehaviour, int> hostGoreSeeds =
            new Dictionary<GoreStringBehaviour, int>();
        static bool goreRandomSaved;
        static UnityEngine.Random.State goreSavedState;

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
            machineryInitHealthField = AccessTools.Field(typeof(DamagableMachineryBehaviour), "initialHealth"),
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
                                                       new[] { typeof(float) }),
            machinerySetBrokenMethod = AccessTools.Method(typeof(DamagableMachineryBehaviour), "SetAsBroken",
                                                          new[] { typeof(bool) }),
            machineryActRepairMethod = AccessTools.Method(typeof(DamagableMachineryBehaviour), "ActOnRepair");
        readonly Dictionary<DamagableMachineryBehaviour, bool> hostMachineryStates =
            new Dictionary<DamagableMachineryBehaviour, bool>();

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
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeMachineryUpdate)));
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

            // Gore strings (dismembered limb tissue strands)
            PatchIfFound(patch, AccessTools.Method(typeof(GoreStringBehaviour), "CreateJoint"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeGoreStringCreate)),
                         finalizer: new HarmonyMethod(typeof(Session), nameof(FinalizeGoreStringCreate)));
            PatchIfFound(patch, AccessTools.Method(typeof(GoreStringBehaviour), "DestroyJoint"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeGoreStringDestroy)));
            PatchIfFound(patch, AccessTools.Method(typeof(GoreStringBehaviour), "TryPlaySnapSound"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));

            PatchSpecialWeapons(patch);
        }

        static bool BeforeGoreStringCreate(GoreStringBehaviour __instance)
        {
            if (!Online || !__instance)
                return true;
            if (IsReplica)
                return Main.applying;
            if (Main.Host && !__instance.Joint && __instance.Other &&
                __instance.GetComponent<Rigidbody2D>() &&
                Main.TryLocateChildComponent(__instance, out int id, out int index))
            {
                int seed = unchecked(Time.frameCount * 73856093 ^ id * 19349663 ^ index * 83492791);
                if (seed == 0)
                    seed = 1;
                Main.hostGoreSeeds[__instance] = seed;
                goreSavedState = UnityEngine.Random.state;
                goreRandomSaved = true;
                UnityEngine.Random.InitState(seed);
                Main.Send(DebrisFx, w =>
                {
                    w.Write(Finite(Time.unscaledTime, 1e9f));
                    w.Write(ItemFxGoreString);
                    w.Write(id);
                    w.Write(index);
                    w.Write(true);
                    w.Write(seed);
                });
            }
            return true;
        }

        static Exception FinalizeGoreStringCreate(Exception __exception)
        {
            if (goreRandomSaved)
            {
                goreRandomSaved = false;
                UnityEngine.Random.state = goreSavedState;
            }
            return __exception;
        }

        static bool BeforeGoreStringDestroy(GoreStringBehaviour __instance)
        {
            if (Online && Main.Host && __instance)
            {
                bool hadActive = __instance.Joint ||
                                 goreLinesField?.GetValue(__instance) != null ||
                                 Main.hostGoreSeeds.ContainsKey(__instance);
                Main.hostGoreSeeds.Remove(__instance);
                if (hadActive && Main.TryLocateChildComponent(__instance, out int id, out int index))
                {
                    Main.Send(DebrisFx, w =>
                    {
                        w.Write(Finite(Time.unscaledTime, 1e9f));
                        w.Write(ItemFxGoreString);
                        w.Write(id);
                        w.Write(index);
                        w.Write(false);
                        w.Write(0);
                    });
                }
            }
            return true;
        }

        void SendAllGoreStringsTo()
        {
            if (!Host || !started)
                return;
            foreach (var pair in items)
            {
                int id = pair.Key;
                var x = pair.Value;
                if (!x.root)
                    continue;
                var strings = x.root.GetComponentsInChildren<GoreStringBehaviour>(true);
                for (int i = 0; i < strings.Length; i++)
                {
                    var gs = strings[i];
                    if (!gs || !gs.Joint || !gs.Other)
                        continue;
                    if (!hostGoreSeeds.TryGetValue(gs, out int seed))
                    {
                        seed = unchecked(id * 19349663 ^ i * 83492791);
                        if (seed == 0)
                            seed = 1;
                        hostGoreSeeds[gs] = seed;
                    }
                    int idx = i;
                    int sendSeed = seed;
                    Send(DebrisFx, w =>
                    {
                        w.Write(Finite(Time.unscaledTime, 1e9f));
                        w.Write(ItemFxGoreString);
                        w.Write(id);
                        w.Write(idx);
                        w.Write(true);
                        w.Write(sendSeed);
                    });
                }
            }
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

        static GameObject cachedJavelinExplosionPrefab, cachedJavelinSparkPrefab;
        static System.Reflection.FieldInfo javelinHoistedThisField;

        bool TryLocateJavelin(JavelinMissileBehaviour jav, out int id, out int index)
        {
            if (TryLocateChildComponent(jav, out id, out index))
                return true;
            if (jav && TryLocateMissile(jav.transform.root.gameObject, out id))
            {
                index = -1;
                return true;
            }
            id = -1;
            index = -1;
            return false;
        }

        JavelinMissileBehaviour ResolveReplicaJavelin(int id, int index)
        {
            if (index == -1)
                return missiles.TryGetValue(id, out var mgo) && mgo
                           ? mgo.GetComponentInChildren<JavelinMissileBehaviour>(true)
                           : null;
            return items.TryGetValue(id, out var x) ? FindChildComponent<JavelinMissileBehaviour>(x, index) : null;
        }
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
            if (Main.TryLocateJavelin(jav, out int id, out int index))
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
                if (!exploded && takenOff && Main.TryLocateJavelin(__instance, out int id, out int index))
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
                if (!broken && Main.TryLocateJavelin(__instance, out int id, out int index))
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

        static bool BeforeMachineryUpdate(DamagableMachineryBehaviour __instance)
        {
            if (!IsReplica)
                return true;
            // Allow broken-electronics sparks to emit naturally on destroyed replica machines.
            return __instance && __instance.Destroyed;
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
            if (ps.GetComponentInParent<TemperatureRayGunBehaviour>() ||
                ps.GetComponentInParent<PhysicsGunBehaviour>() ||
                ps.GetComponentInParent<ExhaustEffectsBehaviour>() ||
                ps.GetComponentInParent<ChainsawBehaviour>() ||
                ps.GetComponentInParent<TelevisionBehaviour>() ||
                ps.GetComponentInParent<ArchelixCasterBehaviour>())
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
            if (lr.GetComponentInParent<PhysicsGunBehaviour>() ||
                lr.GetComponentInParent<WormStaffBehaviour>() ||
                lr.GetComponentInParent<TemperatureRayGunBehaviour>() ||
                lr.GetComponentInParent<AdhesiveCouplerBehaviour>() ||
                lr.GetComponentInParent<DulcamarusBehaviour>() ||
                lr.GetComponentInParent<ReactorA5ArcBehaviour>())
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
                jets = root.GetComponentsInChildren<JetEngineBehaviour>(true),
                lasers = root.GetComponentsInChildren<LaserBehaviour>(true),
                ions = root.GetComponentsInChildren<IonThrusterBehaviour>(true),
                hovers = root.GetComponentsInChildren<HoverThrusterBehaviour>(true),
                beds = root.GetComponentsInChildren<ThrusterbedBehaviour>(true),
                swords = root.GetComponentsInChildren<EnergySwordBehaviour>(true),
                teslas = root.GetComponentsInChildren<TeslaCoilBehaviour>(true),
                flames = root.GetComponentsInChildren<FlamethrowerBehaviour>(true),
                lguns = root.GetComponentsInChildren<LightningGunBehaviour>(true),
                physGuns = root.GetComponentsInChildren<PhysicsGunBehaviour>(true),
                wormStaffs = root.GetComponentsInChildren<WormStaffBehaviour>(true),
                tempRays = root.GetComponentsInChildren<TemperatureRayGunBehaviour>(true),
                couplers = root.GetComponentsInChildren<AdhesiveCouplerBehaviour>(true),
                dulcs = root.GetComponentsInChildren<DulcamarusBehaviour>(true),
                exhausts = root.GetComponentsInChildren<ExhaustEffectsBehaviour>(true),
                chainsaws = root.GetComponentsInChildren<ChainsawBehaviour>(true),
                tvs = root.GetComponentsInChildren<TelevisionBehaviour>(true),
                jukeboxes = root.GetComponentsInChildren<JukeboxBehaviour>(true),
                radios = root.GetComponentsInChildren<RadioBehaviour>(true),
                cosmeticRots = root.GetComponentsInChildren<CosmeticRotationBehaviour>(true),
                metronomes = root.GetComponentsInChildren<MetronomeBehaviour>(true),
                machinery = root.GetComponentsInChildren<DamagableMachineryBehaviour>(true)
            };
            cache.trailStates = new byte[cache.trails.Length];
            cache.lightStates = new uint[cache.lights.Length];
            cache.lightSpriteStates = new byte[cache.lightSprites.Length];
            cache.flareStates = new bool[cache.flares.Length];
            cache.jetStates = new byte[cache.jets.Length];
            cache.hasAnyFx = cache.systems.Length > 0 || cache.trails.Length > 0 ||
                             cache.lights.Length > 0 || cache.lightSprites.Length > 0 ||
                             cache.lines.Length > 0 || cache.flares.Length > 0 ||
                             cache.jets.Length > 0 || cache.lasers.Length > 0 ||
                             cache.ions.Length > 0 || cache.hovers.Length > 0 ||
                             cache.beds.Length > 0 || cache.swords.Length > 0 ||
                             cache.teslas.Length > 0 || cache.flames.Length > 0 ||
                             cache.lguns.Length > 0 || cache.physGuns.Length > 0 ||
                             cache.wormStaffs.Length > 0 || cache.tempRays.Length > 0 ||
                             cache.couplers.Length > 0 || cache.dulcs.Length > 0 ||
                             cache.exhausts.Length > 0 || cache.chainsaws.Length > 0 ||
                             cache.tvs.Length > 0 || cache.jukeboxes.Length > 0 ||
                             cache.radios.Length > 0 || cache.cosmeticRots.Length > 0 ||
                             cache.metronomes.Length > 0 || cache.machinery.Length > 0;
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
                if (!cache.hasAnyFx)
                    continue;

                // First pass records initial baseline without spamming packets for idle items.
                // Only actively emitting/burning/lit components trigger an initial sync packet.
                bool first = !cache.initialized;
                cache.initialized = true;
                WatchSpecialWeaponItem(id, item, cache, now, first);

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
            laserHostPoints.Clear();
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
            hostGoreSeeds.Clear();
            goreRandomSaved = false;
            ClearSpecialWeapons();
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
                var javelins = x.javelins;
                if (javelins != null)
                for (int i = 0; i < javelins.Length; i++)
                {
                    var j = javelins[i];
                    if (!j || !j.Laser || !j.Laser.enabled || !j.RayStart)
                        continue;
                    Vector2 origin = j.RayStart.position;
                    Vector2 dir = j.RayStart.TransformVector(Vector3.right);
                    dir = dir.sqrMagnitude > 1e-6f ? dir.normalized : (Vector2)j.RayStart.right;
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
                var lasers = x.lasers;
                if (lasers != null)
                for (int i = 0; i < lasers.Length; i++)
                {
                    var l = lasers[i];
                    if (!l || !l.Activated || !l.LineRenderer || !l.LineRenderer.enabled)
                        continue;
                    Vector2 origin = l.transform.TransformPoint(l.barrelPosition);
                    Vector2 dir = (Vector2)l.transform.TransformDirection(l.barrelDirection) *
                                  (l.transform.lossyScale.x < 0f ? -1f : 1f);
                    if (dir.sqrMagnitude > 1e-6f)
                        dir.Normalize();
                    if (laserHostPoints.TryGetValue(l, out var pts) && pts != null && pts.Length >= 3)
                    {
                        pts[0] = origin;
                        l.LineRenderer.useWorldSpace = true;
                        l.LineRenderer.positionCount = pts.Length;
                        l.LineRenderer.SetPositions(pts);
                        Vector3 endPt = pts[pts.Length - 1];
                        if (l.ImpactParticles)
                            l.ImpactParticles.transform.position = endPt;
                        if (l.SmokeParticles)
                            l.SmokeParticles.transform.position = endPt;
                        continue;
                    }
                    float maxDist = Mathf.Max(0.1f, l.Range);
                    if (laserLastLengths.TryGetValue(l, out float hostLen))
                        maxDist = Mathf.Clamp(hostLen, 0.05f, maxDist);
                    float dist = maxDist;
                    var hit = Physics2D.Raycast(origin, dir, maxDist, l.LayersToHit);
                    if (hit.collider)
                        dist = hit.distance;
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
            TickSpecialWeaponVisuals();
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
                // Capture prefab & trail BEFORE Remove/ReadMissiles destroys the missile!
                GameObject explosionPrefab = null;
                ParticleSystem trail = null;
                GameObject glow = null;
                var jav = ResolveReplicaJavelin(id, index);
                if (jav)
                {
                    explosionPrefab = jav.ExplosionEffect;
                    if (explosionPrefab)
                        cachedJavelinExplosionPrefab = explosionPrefab;
                    if (jav.SparkPrefab)
                        cachedJavelinSparkPrefab = jav.SparkPrefab;
                    trail = jav.TrailParticleEffect;
                    glow = jav.Glow;
                    if (trail)
                    {
                        trail.transform.SetParent(null, true);
                        trail.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                        var del = trail.gameObject.GetComponent<DeleteAfterTime>() ??
                                  trail.gameObject.AddComponent<DeleteAfterTime>();
                        del.Life = 5f;
                    }
                }
                if (!explosionPrefab)
                    explosionPrefab = cachedJavelinExplosionPrefab;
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
                var javInit = ResolveReplicaJavelin(id, index);
                GameObject sparkPrefab = javInit ? javInit.SparkPrefab : null;
                if (sparkPrefab)
                    cachedJavelinSparkPrefab = sparkPrefab;
                else
                    sparkPrefab = cachedJavelinSparkPrefab;
                QueueFx(time, () =>
                              {
                                  if (sparkPrefab)
                                      Instantiate(sparkPrefab, (Vector3)pos, Quaternion.identity);
                                  var jav = ResolveReplicaJavelin(id, index);
                                  if (jav && jav.TrailParticleEffect)
                                      jav.TrailParticleEffect.gameObject.SetActive(false);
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
                                  var jav = ResolveReplicaJavelin(id, index);
                                  if (!jav)
                                      return;
                                  if (jav.ExplosionEffect)
                                      cachedJavelinExplosionPrefab = jav.ExplosionEffect;
                                  if (jav.SparkPrefab)
                                      cachedJavelinSparkPrefab = jav.SparkPrefab;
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
            else if (kind >= ItemFxArchelixShot && kind <= ItemFxDeviceVisual)
            {
                ReadSpecialWeaponFx(time, kind, id, index, r);
            }
            else if (kind == ItemFxGoreString)
            {
                bool create = r.ReadBoolean();
                int seed = r.ReadInt32();
                QueueFx(time, () =>
                {
                    if (!items.TryGetValue(id, out var x))
                        return;
                    var gs = FindChildComponent<GoreStringBehaviour>(x, index);
                    if (!gs)
                        return;
                    if (create)
                    {
                        if (UserPreferenceManager.Current.GorelessMode ||
                            !UserPreferenceManager.Current.DismembermentLooseTissue)
                            return;
                        if (!gs.Joint && gs.Other && gs.GetComponent<Rigidbody2D>())
                        {
                            var prevState = UnityEngine.Random.state;
                            bool prevApplying = applying;
                            UnityEngine.Random.InitState(seed);
                            applying = true;
                            try
                            {
                                gs.CreateJoint();
                            }
                            finally
                            {
                                applying = prevApplying;
                                UnityEngine.Random.state = prevState;
                            }
                        }
                    }
                    else if (gs.Joint || goreLinesField?.GetValue(gs) != null)
                    {
                        gs.DestroyJoint();
                    }
                });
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

        // =========================================================================
        // Special Weapons & Misc Visuals (DebrisFx sub-kinds 51..66)
        // =========================================================================

        [DefaultExecutionOrder(1000)]
        sealed class SpecialFxLateDriver : MonoBehaviour
        {
            void LateUpdate()
            {
                if (Main && Main.Guest && Main.InMap)
                    Main.TickSpecialLateUpdate();
            }
        }

        SpecialFxLateDriver specialLateDriver;
        int lastSpecialLateFrame = -1;

        // Reflection metadata (cached once)
        static readonly System.Reflection.FieldInfo
            archelixDespawningField = AccessTools.Field(typeof(ArchelixCasterBoltBehaviour), "isDespawning"),
            archelixPrefabField = AccessTools.Field(typeof(ArchelixCasterBehaviour), "projectilePrefab"),
            archelixCoroThisField = AccessTools.Field(
                AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(ArchelixCasterBehaviour), "BurstShot"))
                    ?.DeclaringType,
                "<>4__this"),
            archelixCoroStateField = AccessTools.Field(
                AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(ArchelixCasterBehaviour), "BurstShot"))
                    ?.DeclaringType,
                "<>1__state"),
            archelixPoolField = AccessTools.Field(typeof(ArchelixCasterBoltBehaviour), "pool"),
            needleHitField = AccessTools.Field(typeof(NeedleBehaviour), "hit"),
            physGunRotVelField = AccessTools.Field(typeof(PhysicsGunBehaviour), "animatedRotationVelocity"),
            wormStaffWormsField = AccessTools.Field(typeof(WormStaffBehaviour), "worms"),
            tempRayUseHeatField = AccessTools.Field(typeof(TemperatureRayGunBehaviour), "useHeat"),
            stunnerTField = AccessTools.Field(typeof(StunnerBehaviour), "t"),
            couplerStuckField = AccessTools.Field(typeof(AdhesiveCouplerBehaviour), "stuck"),
            couplerConnsField = AccessTools.Field(typeof(AdhesiveCouplerBehaviour), "connections"),
            dulcHeadField = AccessTools.Field(typeof(DulcamarusBehaviour), "head"),
            dulcSiphonsField = AccessTools.Field(typeof(DulcamarusBehaviour), "siphonSources"),
            dulcContainerField = AccessTools.Field(typeof(DulcamarusBehaviour), "lineRendererContainer"),
            dulcMatField = AccessTools.Field(typeof(DulcamarusBehaviour), "divineLightMat"),
            chainsawSpeedField = AccessTools.Field(typeof(ChainsawBehaviour), "rotationSpeed"),
            chainsawBlockField = AccessTools.Field(typeof(ChainsawBehaviour), "propertyBlock"),
            chainsawChainPosField = AccessTools.Field(typeof(ChainsawBehaviour), "chainPos"),
            chainsawSeedField = AccessTools.Field(typeof(ChainsawBehaviour), "seed"),
            tvOrigSpriteField = AccessTools.Field(typeof(TelevisionBehaviour), "originalSprite"),
            tvAltField = AccessTools.Field(typeof(TelevisionBehaviour), "alt"),
            tvSeedField = AccessTools.Field(typeof(TelevisionBehaviour), "seed"),
            tvVideoField = AccessTools.Field(typeof(TelevisionBehaviour), "Video"),
            jukeboxTrackIdxField = AccessTools.Field(typeof(JukeboxBehaviour), "trackIndex"),
            jukeboxChaosField = AccessTools.Field(typeof(JukeboxBehaviour), "chaos"),
            radioAudioField = AccessTools.Field(typeof(RadioBehaviour), "audioSource"),
            nukeStartSizeField = AccessTools.Field(typeof(NukeShockwaveBehaviour), "startSize"),
            nukeStartColorField = AccessTools.Field(typeof(NukeShockwaveBehaviour), "startColor");

        static readonly System.Reflection.MethodInfo
            reactorGenerateBoltMethod = AccessTools.Method(typeof(ReactorA5ArcBehaviour), "GenerateBolt"),
            jukeboxCalcVisMethod = AccessTools.Method(typeof(JukeboxBehaviour), "CalculateVisualiser"),
            jukeboxSetRenderMethod = AccessTools.Method(typeof(JukeboxBehaviour), "SetRenderParams");

        // Dynamic nested-type & VideoPlayer reflection cache (avoids referencing UnityEngine.VideoModule)
        static System.Reflection.FieldInfo wormEndPosField, wormSeedField;
        static System.Reflection.FieldInfo connOtherField, connLocalPtField, connTimeVarField;
        static System.Reflection.FieldInfo siphonLimbField, siphonStrengthField, siphonSeedField;
        static System.Reflection.PropertyInfo vpTimeProp, vpLengthProp, vpSpeedProp, vpPlayingProp;
        static System.Reflection.MethodInfo vpPlayMethod, vpStopMethod;

        static void EnsureVideoReflection(object vp)
        {
            if (vpTimeProp != null || vp == null)
                return;
            var t = vp.GetType();
            vpTimeProp = AccessTools.Property(t, "time");
            vpLengthProp = AccessTools.Property(t, "length");
            vpSpeedProp = AccessTools.Property(t, "playbackSpeed");
            vpPlayingProp = AccessTools.Property(t, "isPlaying");
            vpPlayMethod = AccessTools.Method(t, "Play", Type.EmptyTypes);
            vpStopMethod = AccessTools.Method(t, "Stop", Type.EmptyTypes);
        }

        static object GetTvVideo(TelevisionBehaviour tv)
        {
            if (!tv || tvVideoField == null)
                return null;
            var vp = tvVideoField.GetValue(tv);
            if (vp != null)
                EnsureVideoReflection(vp);
            return vp;
        }

        static bool applyingSpecialIon;
        static int pendingNeedleProjId;
        static int pendingStaticNeedleId;
        static UnityEngine.Object activeArchelixCaster;
        static GameObject cachedIonBoltPrefab;
        static GameObject cachedStunnerPrefab;
        static GameObject cachedNeedlerSuperPrefab;
        static Material cachedDivineLightMat;

        // Tracked projectiles (Host)
        sealed class HostBoltInfo
        {
            public int id;
            public bool spawned;
            public bool hitSent;
        }
        readonly Dictionary<ArchelixCasterBoltBehaviour, HostBoltInfo> hostArchelixBolts =
            new Dictionary<ArchelixCasterBoltBehaviour, HostBoltInfo>();
        readonly Dictionary<IonBoltBehaviour, HostBoltInfo> hostIonBolts =
            new Dictionary<IonBoltBehaviour, HostBoltInfo>();
        readonly Dictionary<StunnerBehaviour, HostBoltInfo> hostStunners =
            new Dictionary<StunnerBehaviour, HostBoltInfo>();
        readonly Dictionary<NeedleBehaviour, int> hostNeedleIds = new Dictionary<NeedleBehaviour, int>();
        readonly Dictionary<StaticNeedleBehaviour, int> hostStaticNeedleIds =
            new Dictionary<StaticNeedleBehaviour, int>();

        // Tracked replica projectiles (Guest)
        sealed class ReplicaArchelixBolt
        {
            public int id;
            public ArchelixCasterBoltBehaviour comp;
            public Vector2 dir;
            public float phase;
            public float freq;
            public float amp;
            public float speed;
            public float timeAlive;
            public float maxTime;
            public bool despawning;
        }
        readonly Dictionary<int, ReplicaArchelixBolt> replicaArchelixBolts =
            new Dictionary<int, ReplicaArchelixBolt>();

        sealed class ReplicaIonBolt
        {
            public int id;
            public IonBoltBehaviour comp;
            public Vector2 dir;
            public float speed;
            public float life;
            public bool dead;
        }
        readonly Dictionary<int, ReplicaIonBolt> replicaIonBolts = new Dictionary<int, ReplicaIonBolt>();

        sealed class ReplicaStunner
        {
            public int id;
            public StunnerBehaviour comp;
            public float speed;
            public float gravity;
            public float t;
        }
        readonly Dictionary<int, ReplicaStunner> replicaStunners = new Dictionary<int, ReplicaStunner>();

        readonly Dictionary<int, GameObject> replicaFlyingNeedles = new Dictionary<int, GameObject>();
        readonly Dictionary<int, GameObject> replicaStaticNeedles = new Dictionary<int, GameObject>();
        readonly Dictionary<int, GameObject> replicaStaticNeedlePrefabs = new Dictionary<int, GameObject>();

        // Host delta caches (zero idle traffic)
        sealed class PhysGunWatch
        {
            public bool active;
            public int targetId = -1;
            public int targetPart = -1;
            public Vector2 fallbackEnd;
            public float lastSent;
        }
        readonly Dictionary<PhysicsGunBehaviour, PhysGunWatch> hostPhysGuns =
            new Dictionary<PhysicsGunBehaviour, PhysGunWatch>();

        sealed class WormWatch
        {
            public int[] hashes;
            public float lastSent;
        }
        readonly Dictionary<WormStaffBehaviour, WormWatch> hostWormStaffs =
            new Dictionary<WormStaffBehaviour, WormWatch>();

        sealed class TempRayWatch
        {
            public bool active;
            public bool hasHit;
            public float hitDist;
            public float lastSent;
        }
        readonly Dictionary<TemperatureRayGunBehaviour, TempRayWatch> hostTempRays =
            new Dictionary<TemperatureRayGunBehaviour, TempRayWatch>();

        sealed class CouplerWatch
        {
            public bool stuck;
            public int count;
        }
        readonly Dictionary<AdhesiveCouplerBehaviour, CouplerWatch> hostCouplers =
            new Dictionary<AdhesiveCouplerBehaviour, CouplerWatch>();

        sealed class DulcWatch
        {
            public int count;
            public float lastSent;
        }
        readonly Dictionary<DulcamarusBehaviour, DulcWatch> hostDulcs =
            new Dictionary<DulcamarusBehaviour, DulcWatch>();

        sealed class ExhaustWatch
        {
            public bool ignited;
            public float rpmRatio;
            public float lastSent;
        }
        readonly Dictionary<ExhaustEffectsBehaviour, ExhaustWatch> hostExhausts =
            new Dictionary<ExhaustEffectsBehaviour, ExhaustWatch>();

        sealed class ChainsawWatch
        {
            public float speed;
            public bool overcharge;
            public bool destroyed;
            public float lastSent;
        }
        readonly Dictionary<ChainsawBehaviour, ChainsawWatch> hostChainsaws =
            new Dictionary<ChainsawBehaviour, ChainsawWatch>();

        sealed class CosmeticRotWatch
        {
            public bool shouldRotate;
            public float speedTarget;
            public float dampening;
            public float lastSent;
        }
        sealed class ReplicaCosmeticRot
        {
            public bool shouldRotate;
            public float speedTarget;
            public float dampening;
        }
        readonly Dictionary<CosmeticRotationBehaviour, CosmeticRotWatch> hostCosmeticRots =
            new Dictionary<CosmeticRotationBehaviour, CosmeticRotWatch>();
        readonly Dictionary<CosmeticRotationBehaviour, ReplicaCosmeticRot> replicaCosmeticRots =
            new Dictionary<CosmeticRotationBehaviour, ReplicaCosmeticRot>();

        static bool BeforeCosmeticRotationUpdate(CosmeticRotationBehaviour __instance)
        {
            if (IsReplica && __instance &&
                Main.replicaCosmeticRots.TryGetValue(__instance, out var st))
            {
                __instance.ShouldRotate = st.shouldRotate;
                __instance.RotationSpeedTarget = st.speedTarget;
                __instance.Dampening = st.dampening;
            }
            return true;
        }

        static readonly System.Reflection.FieldInfo metronomeAnimTimerField =
            AccessTools.Field(typeof(MetronomeBehaviour), "animationTimer");
        static readonly System.Reflection.MethodInfo metronomeCurrentTempoGetter =
            AccessTools.PropertyGetter(typeof(MetronomeBehaviour), "CurrentTempo");

        sealed class MetronomeWatch
        {
            public bool activated;
            public float tempo;
            public float lastSent;
        }
        sealed class ReplicaMetronome
        {
            public bool activated;
            public float tempo;
            public float animTimer;
        }
        readonly Dictionary<MetronomeBehaviour, MetronomeWatch> hostMetronomes =
            new Dictionary<MetronomeBehaviour, MetronomeWatch>();
        readonly Dictionary<MetronomeBehaviour, ReplicaMetronome> replicaMetronomes =
            new Dictionary<MetronomeBehaviour, ReplicaMetronome>();

        static bool BeforeMetronomeUpdate(MetronomeBehaviour __instance)
        {
            if (!IsReplica)
                return true;
            if (!__instance)
                return false;
            if (Main.replicaMetronomes.TryGetValue(__instance, out var st))
            {
                float dt = Time.deltaTime;
                if (st.activated)
                    st.animTimer += dt * st.tempo;
                if (__instance.Hand)
                {
                    float eval = __instance.HandCurve != null ? __instance.HandCurve.Evaluate(st.animTimer) : 0.5f;
                    float targetZ = st.activated
                                        ? Mathf.Lerp(-__instance.TickAngleBound, __instance.TickAngleBound, eval)
                                        : 0f;
                    var euler = __instance.Hand.localEulerAngles;
                    euler.z += Mathf.DeltaAngle(euler.z, targetZ) * dt * 6f;
                    __instance.Hand.localEulerAngles = euler;
                }
            }
            return false;
        }

        sealed class TvWatch
        {
            public bool activated;
            public bool broken;
            public float lastSent;
        }
        readonly Dictionary<TelevisionBehaviour, TvWatch> hostTvs =
            new Dictionary<TelevisionBehaviour, TvWatch>();

        sealed class JukeboxWatch
        {
            public bool playing;
            public int trackIndex;
            public float chaos;
            public float lastSent;
        }
        readonly Dictionary<JukeboxBehaviour, JukeboxWatch> hostJukeboxes =
            new Dictionary<JukeboxBehaviour, JukeboxWatch>();

        sealed class RadioWatch
        {
            public bool playing;
            public int clipIndex;
            public float pitch;
        }
        readonly Dictionary<RadioBehaviour, RadioWatch> hostRadios =
            new Dictionary<RadioBehaviour, RadioWatch>();

        // Guest replica visual states (driven per-frame in LateUpdate)
        sealed class ReplicaPhysGun
        {
            public bool active;
            public int targetId = -1;
            public int targetPart = -1;
            public Vector2 fallbackEnd;
            public float rotVel;
        }
        readonly Dictionary<PhysicsGunBehaviour, ReplicaPhysGun> replicaPhysGuns =
            new Dictionary<PhysicsGunBehaviour, ReplicaPhysGun>();

        sealed class ReplicaWormStaff
        {
            public Vector2[] targetEnds;
            public Vector2[] currentEnds;
            public float[] seeds;
            public Vector3[][] buffers;
        }
        readonly Dictionary<WormStaffBehaviour, ReplicaWormStaff> replicaWormStaffs =
            new Dictionary<WormStaffBehaviour, ReplicaWormStaff>();

        sealed class ReplicaTempRay
        {
            public bool active;
            public bool hasHit;
            public float hitDist;
        }
        readonly Dictionary<TemperatureRayGunBehaviour, ReplicaTempRay> replicaTempRays =
            new Dictionary<TemperatureRayGunBehaviour, ReplicaTempRay>();

        sealed class ReplicaCouplerConn
        {
            public Transform other;
            public Vector2 otherLocal;
            public LineRenderer line;
            public float time;
            public float timeVar;
        }
        sealed class ReplicaCoupler
        {
            public bool stuck;
            public float fakeLiquid = 1f;
            public readonly List<ReplicaCouplerConn> conns = new List<ReplicaCouplerConn>();
        }
        readonly Dictionary<AdhesiveCouplerBehaviour, ReplicaCoupler> replicaCouplers =
            new Dictionary<AdhesiveCouplerBehaviour, ReplicaCoupler>();

        sealed class ReplicaDulcTendril
        {
            public Transform target;
            public Vector3 sourcePos;
            public Vector3 targetPos;
            public float time;
            public float strength;
            public float seed;
            public LineRenderer line;
        }
        sealed class ReplicaDulc
        {
            public readonly List<ReplicaDulcTendril> tendrils = new List<ReplicaDulcTendril>();
        }
        readonly Dictionary<DulcamarusBehaviour, ReplicaDulc> replicaDulcs =
            new Dictionary<DulcamarusBehaviour, ReplicaDulc>();

        sealed class ReplicaChainsaw
        {
            public float speed;
            public bool overcharge;
            public bool destroyed;
            public float chainPos;
            public float seed;
            public MaterialPropertyBlock block;
        }
        readonly Dictionary<ChainsawBehaviour, ReplicaChainsaw> replicaChainsaws =
            new Dictionary<ChainsawBehaviour, ReplicaChainsaw>();

        readonly Dictionary<JukeboxBehaviour, float> replicaJukeboxChaos =
            new Dictionary<JukeboxBehaviour, float>();

        // Deterministic map-object ReactorA5ArcBehaviour list
        ReactorA5ArcBehaviour[] cachedReactorArcs;
        int cachedReactorArcCount = -1;

        void PatchSpecialWeapons(Harmony patch)
        {
            if (!specialLateDriver && gameObject)
            {
                specialLateDriver = gameObject.GetComponent<SpecialFxLateDriver>();
                if (!specialLateDriver)
                    specialLateDriver = gameObject.AddComponent<SpecialFxLateDriver>();
            }

            // Cosmetic rotation (BoatMotor, Fan, Centrifuge, Hovercar)
            PatchIfFound(patch, AccessTools.Method(typeof(CosmeticRotationBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeCosmeticRotationUpdate)));
            PatchIfFound(patch, AccessTools.Method(typeof(BoatMotorBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(FanBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(MetronomeBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeMetronomeUpdate)));

            // 1. ArchelixCasterBehaviour & ArchelixCasterBoltBehaviour
            PatchIfFound(patch, AccessTools.Method(typeof(ArchelixCasterBehaviour), "Use",
                                                   new[] { typeof(ActivationPropagation) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(ArchelixCasterBehaviour), "Shoot"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch,
                         AccessTools.EnumeratorMoveNext(
                             AccessTools.Method(typeof(ArchelixCasterBehaviour), "BurstShot")),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeArchelixBurstStep)));
            PatchIfFound(patch, AccessTools.Method(typeof(ArchelixCasterBoltBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeArchelixBoltUpdate)));
            PatchIfFound(patch, AccessTools.Method(typeof(ArchelixCasterBoltBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(ArchelixCasterBoltBehaviour), "OnHit",
                                                   new[] { typeof(RaycastHit2D) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeArchelixBoltHit)));
            PatchIfFound(patch, AccessTools.Method(typeof(ArchelixCasterBoltBehaviour), "DespawnRoutine"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeArchelixBoltDespawn)));
            PatchIfFound(patch, AccessTools.Method(typeof(ArchelixCasterBoltBehaviour), "OnPoolableInitialised",
                                                   new[] { typeof(ObjectPoolBehaviour) }),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterArchelixBoltInit)));

            // 2. IonBoltBehaviour
            PatchIfFound(patch, AccessTools.Method(typeof(IonBoltBehaviour), "Awake"),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterIonBoltAwake)));
            PatchIfFound(patch, AccessTools.Method(typeof(IonBoltBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeIonBoltUpdate)));
            PatchIfFound(patch, AccessTools.Method(typeof(IonBoltBehaviour), "DoHitCheck",
                                                   new[] { typeof(float) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeIonBoltHitCheck)),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterIonBoltHitCheck)));

            // 3. NeedlerBehaviour, NeedleBehaviour, StaticNeedleBehaviour
#pragma warning disable 612
            PatchIfFound(patch, AccessTools.Method(typeof(NeedlerBehaviour), "Use", Type.EmptyTypes),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeNeedlerUse)),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterNeedlerUse)));
#pragma warning restore 612
            PatchIfFound(patch, AccessTools.Method(typeof(NeedleBehaviour), "Start"),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterNeedleStart)));
            PatchIfFound(patch, AccessTools.Method(typeof(NeedleBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(NeedleBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(NeedleBehaviour), "OnTriggerEnter2D",
                                                   new[] { typeof(Collider2D) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeNeedleTrigger)),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterNeedleTrigger)));
            PatchIfFound(patch, AccessTools.Method(typeof(StaticNeedleBehaviour), "Start"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeStaticNeedleStart)),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterStaticNeedleStart)));
            PatchIfFound(patch,
                         AccessTools.EnumeratorMoveNext(
                             AccessTools.Method(typeof(StaticNeedleBehaviour), "WaitAndExplode")),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeStaticNeedleExplodeStep)));

            // 4. PhysicsGunBehaviour
            PatchIfFound(patch, AccessTools.Method(typeof(PhysicsGunBehaviour), "Start"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(PhysicsGunBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(PhysicsGunBehaviour), "OnDisable"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));

            // 5. WormStaffBehaviour
            PatchIfFound(patch, AccessTools.Method(typeof(WormStaffBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));

            // 6. TemperatureRayGunBehaviour
            PatchIfFound(patch, AccessTools.Method(typeof(TemperatureRayGunBehaviour), "UseContinuous",
                                                   new[] { typeof(ActivationPropagation) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(TemperatureRayGunBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(TemperatureRayGunBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));

            // 7. StunnerBehaviour, AdhesiveCouplerBehaviour, DulcamarusBehaviour
            PatchIfFound(patch, AccessTools.Method(typeof(StunnerBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeStunnerUpdate)));
            PatchIfFound(patch, AccessTools.Method(typeof(AdhesiveCouplerBehaviour), "Use",
                                                   new[] { typeof(ActivationPropagation) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(AdhesiveCouplerBehaviour), "Stick"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterCouplerStick)));
            PatchIfFound(patch, AccessTools.Method(typeof(AdhesiveCouplerBehaviour), "Unstick"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeCouplerUnstick)));
            PatchIfFound(patch, AccessTools.Method(typeof(AdhesiveCouplerBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(AdhesiveCouplerBehaviour), "OnAfterDeserialise",
                                                   new[] { typeof(List<GameObject>) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(DulcamarusBehaviour), "Start"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeDulcamarusStart)));
            PatchIfFound(patch, AccessTools.Method(typeof(DulcamarusBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));

            // 8. Misc Visuals: ReactorA5Arc, NukeShockwave, ExhaustEffects, Chainsaw, Television, Jukebox, Radio
            PatchIfFound(patch, AccessTools.Method(typeof(ReactorA5ArcBehaviour), "Flash"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeReactorArcFlash)),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterReactorArcFlash)));
            PatchIfFound(patch, AccessTools.Method(typeof(ReactorA5ArcBehaviour), "FlashRoutine"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeReactorArcRoutine)));
            PatchIfFound(patch, AccessTools.Method(typeof(ReactorA5ArcBehaviour), "OnSmallArcHit",
                                                   new[] { typeof(PhysicalBehaviour), typeof(Vector2) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(NukeShockwaveBehaviour), "Start"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeNukeShockwaveStart)),
                         postfix: new HarmonyMethod(typeof(Session), nameof(AfterNukeShockwaveStart)));
            PatchIfFound(patch, AccessTools.Method(typeof(NukeShockwaveBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeNukeShockwaveUpdate)));
            PatchIfFound(patch, AccessTools.Method(typeof(NukeShockwaveBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BeforeNukeShockwaveFixed)));
            PatchIfFound(patch, AccessTools.Method(typeof(ExhaustEffectsBehaviour), "OnIgnite",
                                                   new[] { typeof(bool) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(ExhaustEffectsBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(ChainsawBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(ChainsawBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(ChainsawBehaviour), "Use",
                                                   new[] { typeof(ActivationPropagation) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(ChainsawBehaviour), "ProcessSoftConnections",
                                                   new[] { typeof(bool), typeof(float) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(ChainsawBehaviour), "OnAfterDeserialise",
                                                   new[] { typeof(List<GameObject>) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(TelevisionBehaviour), "Update"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(TelevisionBehaviour), "Use",
                                                   new[] { typeof(ActivationPropagation) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaUnlessApplying)));
            PatchIfFound(patch, AccessTools.Method(typeof(TelevisionBehaviour), "OnCollisionEnter2D",
                                                   new[] { typeof(Collision2D) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(TelevisionBehaviour), "Break",
                                                   new[] { typeof(Vector2) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaUnlessApplying)));
            PatchIfFound(patch, AccessTools.Method(typeof(TelevisionBehaviour), "OnEMPHit"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaUnlessApplying)));
            PatchIfFound(patch, AccessTools.Method(typeof(TelevisionBehaviour), "Shot",
                                                   new[] { typeof(Shot) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaUnlessApplying)));
            PatchIfFound(patch, AccessTools.Method(typeof(TelevisionBehaviour), "Repair"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaUnlessApplying)));
            PatchIfFound(patch, AccessTools.Method(typeof(JukeboxBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(JukeboxBehaviour), "Use",
                                                   new[] { typeof(ActivationPropagation) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaUnlessApplying)));
            PatchIfFound(patch, AccessTools.Method(typeof(JukeboxBehaviour), "NextSong"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaUnlessApplying)));
            PatchIfFound(patch, AccessTools.Method(typeof(JukeboxBehaviour), "PreviousSong"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaUnlessApplying)));
            PatchIfFound(patch, AccessTools.Method(typeof(JukeboxBehaviour), "PlayIndex",
                                                   new[] { typeof(int) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaUnlessApplying)));
            PatchIfFound(patch, AccessTools.Method(typeof(JukeboxBehaviour), "StopMusic"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaUnlessApplying)));
            PatchIfFound(patch, AccessTools.Method(typeof(RadioBehaviour), "FixedUpdate"),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
            PatchIfFound(patch, AccessTools.Method(typeof(RadioBehaviour), "Shocked",
                                                   new[] { typeof(Zap) }),
                         prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaOnly)));
        }

        // ---- 1. ArchelixCaster & ArchelixCasterBolt ----

        static void BeforeArchelixBurstStep(object __instance)
        {
            if (!Online || !Main.Host || __instance == null || archelixCoroThisField == null ||
                archelixCoroStateField == null)
                return;
            var caster = archelixCoroThisField.GetValue(__instance) as ArchelixCasterBehaviour;
            int st = (int)archelixCoroStateField.GetValue(__instance);
            if (caster)
            {
                activeArchelixCaster = caster;
                if (st == 0 && Main.TryLocateChildComponent(caster, out int cid, out int cidx))
                {
                    Vector2 pos = caster.transform.position;
                    Main.Send(DebrisFx, w =>
                                        {
                                            w.Write(Finite(Time.unscaledTime, 1e9f));
                                            w.Write(ItemFxArchelixShot);
                                            w.Write(cid);
                                            w.Write(cidx);
                                            w.Write((byte)0); // muzzle/burst sound pulse
                                            Point(w, pos);
                                        });
                }
            }
        }

        static void AfterArchelixBoltInit(ArchelixCasterBoltBehaviour __instance)
        {
            if (!Online || !__instance)
                return;
            if (Main.Host)
            {
                Main.hostArchelixBolts[__instance] = new HostBoltInfo { id = ++Main.itemProjSerial };
            }
        }

        static bool BeforeArchelixBoltUpdate(ArchelixCasterBoltBehaviour __instance)
        {
            if (!Online || !__instance)
                return true;
            if (IsReplica)
                return false;
            if (!Main.Host)
                return true;
            if (archelixDespawningField != null && (bool)archelixDespawningField.GetValue(__instance))
                return true;
            if (!Main.hostArchelixBolts.TryGetValue(__instance, out var info))
            {
                info = new HostBoltInfo { id = ++Main.itemProjSerial };
                if (Main.hostArchelixBolts.Count > 256)
                    Main.hostArchelixBolts.Clear();
                Main.hostArchelixBolts[__instance] = info;
            }
            if (!info.spawned)
            {
                info.spawned = true;
                int srcId = 0, srcIdx = 0;
                var caster = activeArchelixCaster as ArchelixCasterBehaviour;
                if (caster && Main.TryLocateChildComponent(caster, out int id, out int idx))
                {
                    srcId = id;
                    srcIdx = idx;
                }
                else
                {
                    var any = UnityEngine.Object.FindObjectOfType<ArchelixCasterBehaviour>();
                    if (any && Main.TryLocateChildComponent(any, out int id2, out int idx2))
                    {
                        srcId = id2;
                        srcIdx = idx2;
                    }
                }
                Vector2 pos = __instance.transform.position;
                Vector2 dir = __instance.Direction.sqrMagnitude > 1e-6f
                                  ? __instance.Direction.normalized
                                  : (Vector2)__instance.transform.right;
                float phase = Finite(__instance.Phase, 100f);
                float freq = Finite(__instance.Frequency, 100f);
                float amp = Finite(__instance.Amplitude, 50f);
                float speed = Finite(__instance.Speed, 500f);
                float maxTime = Finite(__instance.MaxTimeUntilDeath, 60f);
                int pid = info.id;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxArchelixShot);
                                        w.Write(srcId);
                                        w.Write(srcIdx);
                                        w.Write((byte)1); // spawn bolt
                                        w.Write(pid);
                                        Point(w, pos);
                                        Point(w, dir);
                                        w.Write(phase);
                                        w.Write(freq);
                                        w.Write(amp);
                                        w.Write(speed);
                                        w.Write(maxTime);
                                    });
            }
            return true;
        }

        static bool BeforeArchelixBoltHit(ArchelixCasterBoltBehaviour __instance, RaycastHit2D __0)
        {
            if (!Online || !__instance)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __0.collider && Main.hostArchelixBolts.TryGetValue(__instance, out var info) &&
                !info.hitSent)
            {
                info.hitSent = true;
                int pid = info.id;
                Vector2 pt = __0.point;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxArchelixHit);
                                        w.Write(pid);
                                        w.Write(0);
                                        w.Write(true);
                                        Point(w, pt);
                                    });
            }
            return true;
        }

        static bool BeforeArchelixBoltDespawn(ArchelixCasterBoltBehaviour __instance, ref IEnumerator __result)
        {
            if (!Online || !__instance)
                return true;
            if (IsReplica)
            {
                __result = EmptyRoutine();
                return false;
            }
            if (Main.Host && Main.hostArchelixBolts.TryGetValue(__instance, out var info) && !info.hitSent)
            {
                info.hitSent = true;
                int pid = info.id;
                Vector2 pt = __instance.transform.position;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxArchelixHit);
                                        w.Write(pid);
                                        w.Write(0);
                                        w.Write(false);
                                        Point(w, pt);
                                    });
            }
            return true;
        }

        // ---- 2. IonBoltBehaviour ----

        static void AfterIonBoltAwake(IonBoltBehaviour __instance)
        {
            if (!Online || !__instance)
                return;
            if (IsReplica)
            {
                if (!applyingSpecialIon)
                {
                    // Suppress rogue IonBoltBehaviour instantiated by Weapons.cs SpawnClientBolt
                    if (__instance.DeleteAfterTime && __instance.DeleteAfterTime.OnEndOfLife != null)
                        __instance.DeleteAfterTime.OnEndOfLife.RemoveAllListeners();
                    __instance.enabled = false;
                    Destroy(__instance.gameObject);
                }
                return;
            }
            if (Main.Host)
            {
                var info = new HostBoltInfo { id = ++Main.itemProjSerial };
                if (Main.hostIonBolts.Count > 256)
                    Main.hostIonBolts.Clear();
                Main.hostIonBolts[__instance] = info;
                if (__instance.DeleteAfterTime && __instance.DeleteAfterTime.OnEndOfLife != null)
                {
                    var captured = __instance;
                    var capturedInfo = info;
                    __instance.DeleteAfterTime.OnEndOfLife.AddListener(() =>
                    {
                        if (!Online || !Main.Host || !captured || capturedInfo.hitSent)
                            return;
                        capturedInfo.hitSent = true;
                        int pid = capturedInfo.id;
                        Vector2 pos = captured.transform.position;
                        Main.Send(DebrisFx, w =>
                                            {
                                                w.Write(Finite(Time.unscaledTime, 1e9f));
                                                w.Write(ItemFxIonBoltHit);
                                                w.Write(pid);
                                                w.Write(0);
                                                w.Write((byte)1); // EndOfLife
                                                Point(w, pos);
                                            });
                        Main.hostIonBolts.Remove(captured);
                    });
                }
            }
        }

        static bool BeforeIonBoltUpdate(IonBoltBehaviour __instance)
        {
            if (!Online || !__instance)
                return true;
            if (IsReplica)
                return false;
            if (!Main.Host)
                return true;
            if (!Main.hostIonBolts.TryGetValue(__instance, out var info))
            {
                info = new HostBoltInfo { id = ++Main.itemProjSerial };
                Main.hostIonBolts[__instance] = info;
            }
            if (!info.spawned)
            {
                info.spawned = true;
                int srcId = 0, srcIdx = 0;
                byte srcKind = 0; // 0=BlasterBehaviour, 1=ProjectileLauncherBehaviour, 2=fallback
                bool found = false;
                foreach (var pair in Main.items)
                {
                    var x = pair.Value;
                    if (!x.root)
                        continue;
                    var blasters = x.root.GetComponentsInChildren<BlasterBehaviour>(true);
                    for (int i = 0; i < blasters.Length; i++)
                    {
                        if (blasters[i] && blasters[i].Bolt &&
                            blasters[i].Bolt.GetComponent<IonBoltBehaviour>())
                        {
                            cachedIonBoltPrefab = blasters[i].Bolt;
                            srcId = pair.Key;
                            srcIdx = i;
                            srcKind = 0;
                            found = true;
                            break;
                        }
                    }
                    if (found)
                        break;
                    var launchers = x.root.GetComponentsInChildren<ProjectileLauncherBehaviour>(true);
                    for (int i = 0; i < launchers.Length; i++)
                    {
                        if (launchers[i] && launchers[i].projectilePrefab &&
                            launchers[i].projectilePrefab.GetComponent<IonBoltBehaviour>())
                        {
                            cachedIonBoltPrefab = launchers[i].projectilePrefab;
                            srcId = pair.Key;
                            srcIdx = i;
                            srcKind = 1;
                            found = true;
                            break;
                        }
                    }
                    if (found)
                        break;
                }
                if (!found)
                    srcKind = 2;
                Vector2 pos = __instance.transform.position;
                Vector2 dir = __instance.transform.right;
                float speed = Finite(__instance.Speed, 1000f);
                float life = __instance.DeleteAfterTime ? Finite(__instance.DeleteAfterTime.Life, 60f) : 5f;
                int pid = info.id;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxIonBoltSpawn);
                                        w.Write(srcId);
                                        w.Write(srcIdx);
                                        w.Write(srcKind);
                                        w.Write(pid);
                                        Point(w, pos);
                                        Point(w, dir);
                                        w.Write(speed);
                                        w.Write(life);
                                    });
            }
            return true;
        }

        static void BeforeIonBoltHitCheck(IonBoltBehaviour __instance, out Vector2 __state)
        {
            __state = __instance ? (Vector2)__instance.transform.right : Vector2.right;
        }

        static void AfterIonBoltHitCheck(IonBoltBehaviour __instance, bool __result, Vector2 __state)
        {
            if (!Online || !Main.Host || !__result || !__instance)
                return;
            if (!Main.hostIonBolts.TryGetValue(__instance, out var info))
                return;
            Vector2 hitPos = __instance.transform.position;
            Vector2 newDir = __instance.transform.right;
            Vector2 normal = (newDir - __state);
            if (normal.sqrMagnitude < 1e-6f)
                normal = -__state;
            else
                normal.Normalize();
            float life = __instance.DeleteAfterTime ? Finite(__instance.DeleteAfterTime.Life, 60f) : 5f;
            float strength = Finite(__instance.ImpactStrength, 500f);
            int pid = info.id;
            Main.Send(DebrisFx, w =>
                                {
                                    w.Write(Finite(Time.unscaledTime, 1e9f));
                                    w.Write(ItemFxIonBoltHit);
                                    w.Write(pid);
                                    w.Write(0);
                                    w.Write((byte)0); // bounce impact
                                    Point(w, hitPos);
                                    Point(w, newDir);
                                    Point(w, normal);
                                    w.Write(life);
                                    w.Write(strength);
                                });
        }

        // ---- 3. Needler, Needle, StaticNeedle ----

#pragma warning disable 612
        static bool BeforeNeedlerUse(NeedlerBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && __instance.needle &&
                Main.TryLocateChildComponent(__instance, out int id, out int idx))
            {
                pendingNeedleProjId = ++Main.itemProjSerial;
                Vector2 pos = __instance.GetBarrelPosition();
                Vector2 dir = __instance.GetBarrelDirection();
                Vector2 right = __instance.transform.right * __instance.transform.localScale.x;
                var nb = __instance.needle.GetComponent<NeedleBehaviour>();
                float speed = nb ? Finite(nb.Speed, 500f) : 10f;
                int pid = pendingNeedleProjId;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxNeedlerShot);
                                        w.Write(id);
                                        w.Write(idx);
                                        w.Write(pid);
                                        Point(w, pos);
                                        Point(w, dir);
                                        Point(w, right);
                                        w.Write(speed);
                                    });
            }
            return true;
        }

        static void AfterNeedlerUse()
        {
            pendingNeedleProjId = 0;
        }
#pragma warning restore 612

        static void AfterNeedleStart(NeedleBehaviour __instance)
        {
            if (!Online || IsReplica || !Main.Host || !__instance || pendingNeedleProjId == 0)
                return;
            if (Main.hostNeedleIds.Count > 256)
                Main.hostNeedleIds.Clear();
            Main.hostNeedleIds[__instance] = pendingNeedleProjId;
            pendingNeedleProjId = 0;
        }

        static void BeforeNeedleTrigger(NeedleBehaviour __instance, Collider2D __0, out bool __state)
        {
            __state = false;
            if (!Online || IsReplica || !Main.Host || !__instance || !__0 || __0.isTrigger)
                return;
            bool alreadyHit = needleHitField != null && (bool)needleHitField.GetValue(__instance);
            if (!alreadyHit)
            {
                __state = true;
                int pid = Main.hostNeedleIds.TryGetValue(__instance, out int existing) ? existing : 0;
                int sid = ++Main.itemProjSerial;
                pendingStaticNeedleId = sid;
                int tItemId = -1, tPartIdx = -1;
                var phys = __0.GetComponent<PhysicalBehaviour>();
                if (phys && Main.TryLocatePart(phys, out int fi, out int fp))
                {
                    tItemId = fi;
                    tPartIdx = fp;
                }
                Vector2 hitPos = __0.ClosestPoint(__instance.transform.position);
                Vector2 localPos = __0.transform.InverseTransformPoint(hitPos);
                float worldZ = Mathf.Atan2(__instance.transform.right.y, __instance.transform.right.x) *
                               Mathf.Rad2Deg;
                float localZ = worldZ - __0.transform.eulerAngles.z;
                Main.hostNeedleIds.Remove(__instance);
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxNeedleHit);
                                        w.Write(pid);
                                        w.Write(sid);
                                        w.Write((byte)0); // stick
                                        w.Write(tItemId);
                                        w.Write(tPartIdx);
                                        Point(w, hitPos);
                                        Point(w, localPos);
                                        w.Write(Finite(worldZ, 3600f));
                                        w.Write(Finite(localZ, 3600f));
                                    });
            }
        }

        static void AfterNeedleTrigger(bool __state)
        {
            if (__state)
                pendingStaticNeedleId = 0;
        }

        static bool BeforeStaticNeedleStart(StaticNeedleBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && pendingStaticNeedleId != 0)
            {
                Main.hostStaticNeedleIds[__instance] = pendingStaticNeedleId;
                pendingStaticNeedleId = 0;
            }
            return true;
        }

        static void AfterStaticNeedleStart(StaticNeedleBehaviour __instance)
        {
            if (!Online || !Main.Host || !__instance || !__instance.limb)
                return;
            if (__instance.limb.GetComponentsInChildren<StaticNeedleBehaviour>().Length > 6 &&
                Main.hostStaticNeedleIds.TryGetValue(__instance, out int sid))
            {
                Main.hostStaticNeedleIds.Remove(__instance);
                Vector2 pos = __instance.transform.position;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxNeedleHit);
                                        w.Write(0);
                                        w.Write(sid);
                                        w.Write((byte)1); // explode
                                        w.Write(true);    // super explosion
                                        Point(w, pos);
                                    });
            }
        }

        static System.Reflection.FieldInfo staticNeedleCoroThisField;
        static System.Reflection.FieldInfo staticNeedleCoroStateField;
        static void BeforeStaticNeedleExplodeStep(object __instance)
        {
            if (!Online || !Main.Host || __instance == null)
                return;
            if (staticNeedleCoroThisField == null)
            {
                staticNeedleCoroThisField = AccessTools.Field(__instance.GetType(), "<>4__this");
                staticNeedleCoroStateField = AccessTools.Field(__instance.GetType(), "<>1__state");
            }
            int st = staticNeedleCoroStateField != null ? (int)staticNeedleCoroStateField.GetValue(__instance) : 0;
            if (st != 1)
                return;
            var sn = staticNeedleCoroThisField?.GetValue(__instance) as StaticNeedleBehaviour;
            if (sn && Main.hostStaticNeedleIds.TryGetValue(sn, out int sid))
            {
                Main.hostStaticNeedleIds.Remove(sn);
                Vector2 pos = sn.transform.position;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxNeedleHit);
                                        w.Write(0);
                                        w.Write(sid);
                                        w.Write((byte)1); // explode
                                        w.Write(false);   // normal explosion
                                        Point(w, pos);
                                    });
            }
        }

        // ---- 7. Stunner, AdhesiveCoupler, Dulcamarus ----

        static bool BeforeStunnerUpdate(StunnerBehaviour __instance)
        {
            if (!Online || !__instance)
                return true;
            if (IsReplica)
                return false;
            if (!Main.Host)
                return true;
            if (!Main.hostStunners.TryGetValue(__instance, out var info))
            {
                info = new HostBoltInfo { id = ++Main.itemProjSerial };
                if (Main.hostStunners.Count > 128)
                    Main.hostStunners.Clear();
                Main.hostStunners[__instance] = info;
            }
            if (!info.spawned)
            {
                info.spawned = true;
                int srcId = 0, srcIdx = 0;
                foreach (var pair in Main.items)
                {
                    var x = pair.Value;
                    if (!x.root)
                        continue;
                    var launchers = x.root.GetComponentsInChildren<ProjectileLauncherBehaviour>(true);
                    bool hitL = false;
                    for (int i = 0; i < launchers.Length; i++)
                    {
                        if (launchers[i] && launchers[i].projectilePrefab &&
                            launchers[i].projectilePrefab.GetComponent<StunnerBehaviour>())
                        {
                            cachedStunnerPrefab = launchers[i].projectilePrefab;
                            srcId = pair.Key;
                            srcIdx = i;
                            hitL = true;
                            break;
                        }
                    }
                    if (hitL)
                        break;
                }
                Vector2 pos = __instance.transform.position;
                Vector2 dir = __instance.transform.right;
                float speed = Finite(__instance.Speed, 500f);
                float grav = Finite(__instance.Gravity, 100f);
                int pid = info.id;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxStunnerImpact);
                                        w.Write(srcId);
                                        w.Write(srcIdx);
                                        w.Write((byte)0); // spawn visual stunner
                                        w.Write(pid);
                                        Point(w, pos);
                                        Point(w, dir);
                                        w.Write(speed);
                                        w.Write(grav);
                                    });
            }
            // Predict hit right before vanilla destroys it so we emit exact impact position.
            float t = stunnerTField != null ? (float)stunnerTField.GetValue(__instance) : 0f;
            Vector3 right = __instance.transform.right;
            right.y -= t;
            right.Normalize();
            float dist = __instance.Speed * Time.deltaTime;
            var hit = Physics2D.Raycast(__instance.transform.position, right, dist, __instance.mask);
            if (hit && !info.hitSent)
            {
                info.hitSent = true;
                int pid = info.id;
                Vector2 pos = __instance.transform.position;
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxStunnerImpact);
                                        w.Write(pid);
                                        w.Write(0);
                                        w.Write((byte)1); // impact
                                        Point(w, pos);
                                    });
                Main.hostStunners.Remove(__instance);
            }
            return true;
        }

        static void EnsureCouplerFields(IList list)
        {
            if (connOtherField != null || list == null || list.Count == 0 || list[0] == null)
                return;
            var t = list[0].GetType();
            connOtherField = AccessTools.Field(t, "Other");
            connLocalPtField = AccessTools.Field(t, "OtherLocalPoint");
            connTimeVarField = AccessTools.Field(t, "TimeVariation");
        }

        static void AfterCouplerStick(AdhesiveCouplerBehaviour __instance)
        {
            if (!Online || !Main.Host || !__instance)
                return;
            bool stuck = couplerStuckField != null && (bool)couplerStuckField.GetValue(__instance);
            if (!stuck)
                return;
            if (Main.TryLocateChildComponent(__instance, out int id, out int idx))
                Main.SendCouplerStick(__instance, id, idx);
        }

        void SendCouplerStick(AdhesiveCouplerBehaviour c, int id, int idx)
        {
            var conns = couplerConnsField?.GetValue(c) as IList;
            if (conns == null || conns.Count == 0)
                return;
            EnsureCouplerFields(conns);
            int n = Math.Min(32, conns.Count);
            var ids = new int[n];
            var parts = new int[n];
            var locals = new Vector2[n];
            var vars = new float[n];
            for (int i = 0; i < n; i++)
            {
                var conn = conns[i];
                var other = connOtherField?.GetValue(conn) as GameObject;
                ids[i] = -1;
                parts[i] = -1;
                if (other)
                {
                    var phys = other.GetComponent<PhysicalBehaviour>();
                    if (phys && TryLocatePart(phys, out int oi, out int op))
                    {
                        ids[i] = oi;
                        parts[i] = op;
                    }
                }
                locals[i] = connLocalPtField != null ? (Vector2)connLocalPtField.GetValue(conn) : Vector2.zero;
                vars[i] = connTimeVarField != null ? Finite((float)connTimeVarField.GetValue(conn), 10f) : 1f;
            }
            Vector2 pos = c.transform.position;
            Send(DebrisFx, w =>
                           {
                               w.Write(Finite(Time.unscaledTime, 1e9f));
                               w.Write(ItemFxAdhesiveCoupler);
                               w.Write(id);
                               w.Write(idx);
                               w.Write((byte)0); // stick
                               Point(w, pos);
                               w.Write((byte)n);
                               for (int i = 0; i < n; i++)
                               {
                                   w.Write(ids[i]);
                                   w.Write(parts[i]);
                                   Point(w, locals[i]);
                                   w.Write(vars[i]);
                               }
                           });
            hostCouplers[c] = new CouplerWatch { stuck = true, count = conns.Count };
        }

        static bool BeforeCouplerUnstick(AdhesiveCouplerBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance)
            {
                bool stuck = couplerStuckField != null && (bool)couplerStuckField.GetValue(__instance);
                if (stuck && Main.TryLocateChildComponent(__instance, out int id, out int idx))
                {
                    Main.Send(DebrisFx, w =>
                                        {
                                            w.Write(Finite(Time.unscaledTime, 1e9f));
                                            w.Write(ItemFxAdhesiveCoupler);
                                            w.Write(id);
                                            w.Write(idx);
                                            w.Write((byte)1); // unstick
                                        });
                    Main.hostCouplers[__instance] = new CouplerWatch { stuck = false, count = 0 };
                }
            }
            return true;
        }

        static bool BeforeDulcamarusStart(DulcamarusBehaviour __instance)
        {
            if (!Online)
                return true;
            if (IsReplica)
                return false;
            if (Main.Host && __instance && __instance.isNew && __instance.Person &&
                Main.TryLocateChildComponent(__instance, out int id, out int idx))
            {
                Main.Send(DebrisFx, w =>
                                    {
                                        w.Write(Finite(Time.unscaledTime, 1e9f));
                                        w.Write(ItemFxDulcamarus);
                                        w.Write(id);
                                        w.Write(idx);
                                        w.Write((byte)0); // spawn DivineGlow
                                    });
            }
            return true;
        }

        // ---- 8. ReactorA5Arc & NukeShockwave ----

        ReactorA5ArcBehaviour[] GetSortedReactorArcs()
        {
            var found = UnityEngine.Object.FindObjectsOfType<ReactorA5ArcBehaviour>();
            if (cachedReactorArcs != null && found.Length == cachedReactorArcCount)
                return cachedReactorArcs;
            cachedReactorArcCount = found.Length;
            Array.Sort(found, (a, b) =>
            {
                int ax = Mathf.RoundToInt((a ? a.transform.position.x : 0f) * 10f);
                int bx = Mathf.RoundToInt((b ? b.transform.position.x : 0f) * 10f);
                if (ax != bx)
                    return ax.CompareTo(bx);
                int ay = Mathf.RoundToInt((a ? a.transform.position.y : 0f) * 10f);
                int by = Mathf.RoundToInt((b ? b.transform.position.y : 0f) * 10f);
                return ay.CompareTo(by);
            });
            cachedReactorArcs = found;
            return cachedReactorArcs;
        }

        struct ArcSeedState
        {
            public bool seeded;
            public UnityEngine.Random.State prev;
            public int seed;
        }

        static void BeforeReactorArcFlash(ReactorA5ArcBehaviour __instance, out ArcSeedState __state)
        {
            __state = default;
            if (!Online || !Main.Host || !__instance)
                return;
            __state.prev = UnityEngine.Random.state;
            __state.seed = Main.NextFxSeed();
            __state.seeded = true;
            UnityEngine.Random.InitState(__state.seed);
        }

        static void AfterReactorArcFlash(ReactorA5ArcBehaviour __instance, ArcSeedState __state)
        {
            if (__state.seeded)
                UnityEngine.Random.state = __state.prev;
            if (!Online || !Main.Host || !__instance || !__state.seeded)
                return;
            var arcs = Main.GetSortedReactorArcs();
            int arcIdx = Array.IndexOf(arcs, __instance);
            if (arcIdx < 0)
                return;
            int seed = __state.seed;
            Main.Send(DebrisFx, w =>
                                {
                                    w.Write(Finite(Time.unscaledTime, 1e9f));
                                    w.Write(ItemFxReactorArc);
                                    w.Write(arcIdx);
                                    w.Write(0);
                                    w.Write((byte)0);
                                    w.Write(seed);
                                });
        }

        static bool BeforeReactorArcRoutine(ref IEnumerator __result)
        {
            if (!IsReplica)
                return true;
            __result = EmptyRoutine();
            return false;
        }

        IEnumerator PlayReplicaReactorArc(ReactorA5ArcBehaviour arc)
        {
            if (!arc || !arc.LineRenderer)
                yield break;
            arc.LineRenderer.positionCount = arc.Points.Length;
            arc.LineRenderer.enabled = true;
            float t = 0f;
            float dur = Mathf.Max(0.02f, arc.FlashDuration);
            while (t < dur && arc && arc.LineRenderer)
            {
                t += Time.deltaTime;
                Color c = arc.Color * Mathf.Clamp01(1f - t / dur);
                arc.LineRenderer.startColor = c;
                arc.LineRenderer.endColor = c;
                yield return null;
            }
            if (arc && arc.LineRenderer)
                arc.LineRenderer.enabled = false;
        }

        static bool BeforeNukeShockwaveStart(NukeShockwaveBehaviour __instance)
        {
            if (!__instance)
                return false;
            return __instance.Renderer != null;
        }

        static void AfterNukeShockwaveStart(NukeShockwaveBehaviour __instance)
        {
            if (!Online || !Main.Host || !__instance || !__instance.Renderer)
                return;
            // Skip shockwaves that are children of already-synced nuke/explosion prefabs.
            if (__instance.GetComponentInParent<NewAtomBombExplosionBehaviour>() != null)
                return;
#pragma warning disable 612
            if (__instance.GetComponentInParent<AtomBombExplosionBehaviour>() != null)
                return;
#pragma warning restore 612
            Vector2 pos = __instance.transform.position;
            float dur = Finite(__instance.Duration, 10f);
            float mul = Finite(__instance.SizeMultiplier, 5000f);
            float startScale = nukeStartSizeField != null
                                   ? Finite((float)nukeStartSizeField.GetValue(__instance), 1000f)
                                   : Finite(__instance.transform.localScale.x, 1000f);
            Color sc = nukeStartColorField != null
                           ? (Color)nukeStartColorField.GetValue(__instance)
                           : __instance.Renderer.color;
            Main.Send(DebrisFx, w =>
                                {
                                    w.Write(Finite(Time.unscaledTime, 1e9f));
                                    w.Write(ItemFxNukeShockwave);
                                    w.Write(0);
                                    w.Write(0);
                                    Point(w, pos);
                                    w.Write(dur);
                                    w.Write(mul);
                                    w.Write(startScale);
                                    w.Write(Finite(sc.r, 5f));
                                    w.Write(Finite(sc.g, 5f));
                                    w.Write(Finite(sc.b, 5f));
                                    w.Write(Finite(sc.a, 2f));
                                });
        }

        static bool BeforeNukeShockwaveUpdate(NukeShockwaveBehaviour __instance)
        {
            return __instance && __instance.Renderer;
        }

        static bool BeforeNukeShockwaveFixed(NukeShockwaveBehaviour __instance)
        {
            return __instance && __instance.Renderer && (!__instance.DoShockwaveSmoke || __instance.ParticleSystem);
        }

        IEnumerator PlayReplicaShockwaveRing(Vector2 pos, float dur, float mul, float startScale, Color col)
        {
            var go = new GameObject("ReplicaShockwaveRing");
            go.transform.position = pos;
            var sr = go.AddComponent<SpriteRenderer>();
            var existing = UnityEngine.Object.FindObjectOfType<NukeShockwaveBehaviour>();
            if (existing && existing.Renderer && existing.Renderer.sprite)
            {
                sr.sprite = existing.Renderer.sprite;
                sr.sharedMaterial = existing.Renderer.sharedMaterial;
                sr.sortingOrder = existing.Renderer.sortingOrder;
            }
            sr.color = col;
            float t = 0f;
            float d = Mathf.Max(0.02f, dur);
            while (t < d && go)
            {
                t += Time.deltaTime;
                float u = Mathf.Clamp01(t / d);
                float s = u * mul + startScale;
                go.transform.localScale = new Vector3(s, s, 1f);
                sr.color = Color.Lerp(col, new Color(0f, 0f, 0f, 0f), u);
                yield return null;
            }
            if (go)
                Destroy(go);
        }

        // ---- Host per-item watcher (zero idle traffic, late-joiner friendly) ----

        void WatchSpecialWeaponItem(int id, Item item, ItemFxCache cache, float now, bool forceFirst)
        {
            var root = item.root;
            if (!root)
                return;

            // 4. PhysicsGunBehaviour
            var physGuns = cache.physGuns;
            for (int i = 0; i < physGuns.Length; i++)
            {
                var pg = physGuns[i];
                if (!pg)
                    continue;
                if (!hostPhysGuns.TryGetValue(pg, out var st))
                {
                    st = new PhysGunWatch();
                    hostPhysGuns[pg] = st;
                }
                bool active = pg.LineRenderer && pg.LineRenderer.gameObject.activeInHierarchy;
                int tId = -1, tPart = -1;
                if (active && pg.Target && TryLocatePart(pg.Target, out int fi, out int fp))
                {
                    tId = fi;
                    tPart = fp;
                }
                Vector2 endPos = pg.LineTarget ? (Vector2)pg.LineTarget.position : Vector2.zero;
                bool changed = active != st.active || tId != st.targetId || tPart != st.targetPart ||
                               (active && tId < 0 && (endPos - st.fallbackEnd).sqrMagnitude > 0.04f) ||
                               (active && now - st.lastSent >= 0.1f) ||
                               (forceFirst && active);
                if (!changed)
                    continue;
                st.active = active;
                st.targetId = tId;
                st.targetPart = tPart;
                st.fallbackEnd = endPos;
                st.lastSent = now;
                float rotVel = physGunRotVelField != null
                                   ? Finite((float)physGunRotVelField.GetValue(pg), 200f)
                                   : 0f;
                int idx = i;
                Send(DebrisFx, w =>
                               {
                                   w.Write(Finite(now, 1e9f));
                                   w.Write(ItemFxPhysicsGunState);
                                   w.Write(id);
                                   w.Write(idx);
                                   w.Write(active);
                                   w.Write(tId);
                                   w.Write(tPart);
                                   Point(w, endPos);
                                   w.Write(rotVel);
                               });
            }

            // 5. WormStaffBehaviour
            var staffs = cache.wormStaffs;
            for (int i = 0; i < staffs.Length; i++)
            {
                var ws = staffs[i];
                if (!ws || wormStaffWormsField == null)
                    continue;
                var worms = wormStaffWormsField.GetValue(ws) as Array;
                if (worms == null || worms.Length == 0)
                    continue;
                if (wormEndPosField == null)
                {
                    var wt = worms.GetValue(0)?.GetType();
                    if (wt != null)
                    {
                        wormEndPosField = AccessTools.Field(wt, "endPosition");
                        wormSeedField = AccessTools.Field(wt, "seed");
                    }
                }
                if (wormEndPosField == null)
                    continue;
                int n = Math.Min(32, worms.Length);
                if (!hostWormStaffs.TryGetValue(ws, out var st) || st.hashes == null || st.hashes.Length != n)
                {
                    st = new WormWatch { hashes = new int[n] };
                    hostWormStaffs[ws] = st;
                }
                if (!forceFirst && now - st.lastSent < 0.08f)
                    continue;
                bool anyChanged = forceFirst;
                var ends = new Vector2[n];
                var seeds = new float[n];
                for (int k = 0; k < n; k++)
                {
                    var wObj = worms.GetValue(k);
                    Vector2 ep = wObj != null ? (Vector2)wormEndPosField.GetValue(wObj) : Vector2.zero;
                    float sd = (wObj != null && wormSeedField != null)
                                   ? (float)wormSeedField.GetValue(wObj)
                                   : 0f;
                    ends[k] = ep;
                    seeds[k] = sd;
                    int h = (Mathf.RoundToInt(ep.x * 20f) * 397) ^ Mathf.RoundToInt(ep.y * 20f);
                    if (h != st.hashes[k])
                    {
                        st.hashes[k] = h;
                        anyChanged = true;
                    }
                }
                if (!anyChanged || !GenericFxBudget())
                    continue;
                st.lastSent = now;
                int idx = i;
                Send(DebrisFx, w =>
                               {
                                   w.Write(Finite(now, 1e9f));
                                   w.Write(ItemFxWormStaffState);
                                   w.Write(id);
                                   w.Write(idx);
                                   w.Write((byte)n);
                                   for (int k = 0; k < n; k++)
                                   {
                                       Point(w, ends[k]);
                                       w.Write(Finite(seeds[k], 10000f));
                                   }
                               });
            }

            // 6. TemperatureRayGunBehaviour
            var tempRays = cache.tempRays;
            for (int i = 0; i < tempRays.Length; i++)
            {
                var tr = tempRays[i];
                if (!tr)
                    continue;
                if (!hostTempRays.TryGetValue(tr, out var st))
                {
                    st = new TempRayWatch();
                    hostTempRays[tr] = st;
                }
                float heat = tempRayUseHeatField != null ? (float)tempRayUseHeatField.GetValue(tr) : 0f;
                bool active = tr.enabled && (heat > 0f || (tr.LineRenderer && tr.LineRenderer.enabled));
                bool hasHit = false;
                float hitDist = 1000f;
                if (active && tr.LineRenderer)
                {
                    Vector3 p0 = tr.LineRenderer.transform.position;
                    Vector3 p1 = tr.LineRenderer.GetPosition(1);
                    float d = Vector2.Distance(p0, p1);
                    if (d < 50000f)
                    {
                        hasHit = true;
                        hitDist = Mathf.Clamp(d, 0.05f, 5000f);
                    }
                }
                bool changed = active != st.active ||
                               (active && (hasHit != st.hasHit || Mathf.Abs(hitDist - st.hitDist) > 0.25f ||
                                           now - st.lastSent >= 0.2f)) ||
                               (forceFirst && active);
                if (!changed)
                    continue;
                st.active = active;
                st.hasHit = hasHit;
                st.hitDist = hitDist;
                st.lastSent = now;
                int idx = i;
                Send(DebrisFx, w =>
                               {
                                   w.Write(Finite(now, 1e9f));
                                   w.Write(ItemFxTempRayState);
                                   w.Write(id);
                                   w.Write(idx);
                                   w.Write(active);
                                   w.Write(hasHit);
                                   w.Write(hitDist);
                               });
            }

            // 7b. AdhesiveCouplerBehaviour (broken connections & late-join sync)
            var couplers = cache.couplers;
            for (int i = 0; i < couplers.Length; i++)
            {
                var c = couplers[i];
                if (!c)
                    continue;
                bool stuck = couplerStuckField != null && (bool)couplerStuckField.GetValue(c);
                var conns = couplerConnsField?.GetValue(c) as IList;
                int count = conns != null ? conns.Count : 0;
                if (!hostCouplers.TryGetValue(c, out var st))
                {
                    st = new CouplerWatch { stuck = stuck, count = count };
                    hostCouplers[c] = st;
                    if (stuck && count > 0)
                        SendCouplerStick(c, id, i);
                    continue;
                }
                if (forceFirst && stuck && count > 0)
                {
                    SendCouplerStick(c, id, i);
                    continue;
                }
                if (stuck != st.stuck || count != st.count)
                {
                    st.stuck = stuck;
                    st.count = count;
                    if (!stuck || count == 0)
                    {
                        int idx = i;
                        Send(DebrisFx, w =>
                                       {
                                           w.Write(Finite(now, 1e9f));
                                           w.Write(ItemFxAdhesiveCoupler);
                                           w.Write(id);
                                           w.Write(idx);
                                           w.Write((byte)1);
                                       });
                    }
                    else
                    {
                        SendCouplerStick(c, id, i);
                    }
                }
            }

            // 7c. DulcamarusBehaviour (active siphon tendrils only)
            var dulcs = cache.dulcs;
            for (int i = 0; i < dulcs.Length; i++)
            {
                var d = dulcs[i];
                if (!d || dulcSiphonsField == null)
                    continue;
                var arr = dulcSiphonsField.GetValue(d) as Array;
                if (arr == null)
                    continue;
                int activeCount = 0;
                for (int k = 0; k < arr.Length; k++)
                {
                    var s = arr.GetValue(k);
                    if (s == null)
                        continue;
                    if (siphonLimbField == null)
                    {
                        var stt = s.GetType();
                        siphonLimbField = AccessTools.Field(stt, "Limb");
                        siphonStrengthField = AccessTools.Field(stt, "Strength");
                        siphonSeedField = AccessTools.Field(stt, "Seed");
                    }
                    if (siphonLimbField?.GetValue(s) is LimbBehaviour lb && lb)
                        activeCount++;
                }
                if (!hostDulcs.TryGetValue(d, out var st))
                {
                    st = new DulcWatch();
                    hostDulcs[d] = st;
                }
                bool changed = activeCount != st.count || (activeCount > 0 && now - st.lastSent >= 0.25f) ||
                               (forceFirst && activeCount > 0);
                if (!changed)
                    continue;
                st.count = activeCount;
                st.lastSent = now;
                var tIds = new List<int>(activeCount);
                var tParts = new List<int>(activeCount);
                var tStr = new List<float>(activeCount);
                var tSeeds = new List<float>(activeCount);
                for (int k = 0; k < arr.Length && tIds.Count < 16; k++)
                {
                    var s = arr.GetValue(k);
                    if (s == null)
                        continue;
                    var lb = siphonLimbField?.GetValue(s) as LimbBehaviour;
                    if (!lb || !TryLocateLimb(lb, out int li, out int lp))
                        continue;
                    tIds.Add(li);
                    tParts.Add(lp);
                    tStr.Add(siphonStrengthField != null ? Finite((float)siphonStrengthField.GetValue(s), 2f) : 1f);
                    tSeeds.Add(siphonSeedField != null ? Finite((float)siphonSeedField.GetValue(s), 10000f) : 0f);
                }
                int idx = i;
                byte cnt = (byte)tIds.Count;
                Send(DebrisFx, w =>
                               {
                                   w.Write(Finite(now, 1e9f));
                                   w.Write(ItemFxDulcamarus);
                                   w.Write(id);
                                   w.Write(idx);
                                   w.Write((byte)1);
                                   w.Write(cnt);
                                   for (int k = 0; k < cnt; k++)
                                   {
                                       w.Write(tIds[k]);
                                       w.Write(tParts[k]);
                                       w.Write(tStr[k]);
                                       w.Write(tSeeds[k]);
                                   }
                               });
            }

            // 8c. ExhaustEffectsBehaviour
            var exhausts = cache.exhausts;
            for (int i = 0; i < exhausts.Length; i++)
            {
                var ex = exhausts[i];
                if (!ex || !ex.Vehicle)
                    continue;
                bool jointsOk = true;
                if (ex.NecessaryJoints != null)
                {
                    for (int j = 0; j < ex.NecessaryJoints.Length; j++)
                    {
                        if (!ex.NecessaryJoints[j])
                        {
                            jointsOk = false;
                            break;
                        }
                    }
                }
                bool ignited = ex.Vehicle.IsIgnited && jointsOk;
                float ratio = (ignited && ex.Vehicle.MaxRPM > 1f)
                                  ? Mathf.Clamp01(ex.Vehicle.EngineRPM / ex.Vehicle.MaxRPM)
                                  : 0f;
                if (!hostExhausts.TryGetValue(ex, out var st))
                {
                    st = new ExhaustWatch();
                    hostExhausts[ex] = st;
                    if (!ignited)
                        continue;
                }
                bool changed = ignited != st.ignited ||
                               (ignited && (Mathf.Abs(ratio - st.rpmRatio) >= 0.05f ||
                                            now - st.lastSent >= 0.35f)) ||
                               (forceFirst && ignited);
                if (!changed)
                    continue;
                st.ignited = ignited;
                st.rpmRatio = ratio;
                st.lastSent = now;
                int idx = i;
                Send(DebrisFx, w =>
                               {
                                   w.Write(Finite(now, 1e9f));
                                   w.Write(ItemFxExhaust);
                                   w.Write(id);
                                   w.Write(idx);
                                   w.Write(ignited);
                                   w.Write(ratio);
                               });
            }

            // 8d. ChainsawBehaviour
            var saws = cache.chainsaws;
            for (int i = 0; i < saws.Length; i++)
            {
                var cs = saws[i];
                if (!cs)
                    continue;
                float spd = chainsawSpeedField != null ? Finite((float)chainsawSpeedField.GetValue(cs), 200f) : 0f;
                bool over = cs.OverchargeSystem && cs.OverchargeSystem.isPlaying;
                bool dead = cs.DamagableMachinery && cs.DamagableMachinery.Destroyed;
                if (!hostChainsaws.TryGetValue(cs, out var st))
                {
                    st = new ChainsawWatch { speed = spd, overcharge = over, destroyed = dead };
                    hostChainsaws[cs] = st;
                    if (spd < 0.05f && !over && !dead)
                        continue;
                }
                bool changed = over != st.overcharge || dead != st.destroyed ||
                               Mathf.Abs(spd - st.speed) >= 0.15f ||
                               (spd == 0f && st.speed != 0f) ||
                               (forceFirst && (spd >= 0.05f || over || dead));
                if (!changed || (!forceFirst && now - st.lastSent < 0.08f && dead == st.destroyed &&
                                 over == st.overcharge))
                    continue;
                st.speed = spd;
                st.overcharge = over;
                st.destroyed = dead;
                st.lastSent = now;
                int idx = i;
                Send(DebrisFx, w =>
                               {
                                   w.Write(Finite(now, 1e9f));
                                   w.Write(ItemFxDeviceVisual);
                                   w.Write(id);
                                   w.Write(idx);
                                   w.Write((byte)0); // chainsaw
                                   w.Write(spd);
                                   w.Write(over);
                                   w.Write(dead);
                               });
            }

            // 8e. TelevisionBehaviour
            var tvs = cache.tvs;
            for (int i = 0; i < tvs.Length; i++)
            {
                var tv = tvs[i];
                if (!tv)
                    continue;
                bool act = tv.Activated;
                bool brk = tv.Broken;
                var vp = GetTvVideo(tv);
                float vt = vp != null && vpTimeProp != null
                               ? Finite((float)(double)vpTimeProp.GetValue(vp, null), 36000f)
                               : Finite((float)tv.videoTime, 36000f);
                if (!hostTvs.TryGetValue(tv, out var st))
                {
                    st = new TvWatch { activated = act, broken = brk };
                    hostTvs[tv] = st;
                    if (!act && !brk)
                        continue;
                }
                bool changed = act != st.activated || brk != st.broken ||
                               (act && !brk && now - st.lastSent >= 2f) ||
                               (forceFirst && (act || brk));
                if (!changed)
                    continue;
                st.activated = act;
                st.broken = brk;
                st.lastSent = now;
                int idx = i;
                Send(DebrisFx, w =>
                               {
                                   w.Write(Finite(now, 1e9f));
                                   w.Write(ItemFxDeviceVisual);
                                   w.Write(id);
                                   w.Write(idx);
                                   w.Write((byte)1); // tv
                                   w.Write(act);
                                   w.Write(brk);
                                   w.Write(vt);
                               });
            }

            // 8f. JukeboxBehaviour
            var jukes = cache.jukeboxes;
            for (int i = 0; i < jukes.Length; i++)
            {
                var jb = jukes[i];
                if (!jb || !jb.audioSource)
                    continue;
                bool playing = jb.audioSource.isPlaying && jb.audioSource.clip;
                int tidx = jukeboxTrackIdxField != null ? (int)jukeboxTrackIdxField.GetValue(jb) : 0;
                float chaos = jukeboxChaosField != null ? Finite((float)jukeboxChaosField.GetValue(jb), 2f) : 0f;
                float at = playing ? Finite(jb.audioSource.time, 36000f) : 0f;
                if (!hostJukeboxes.TryGetValue(jb, out var st))
                {
                    st = new JukeboxWatch { playing = playing, trackIndex = tidx, chaos = chaos };
                    hostJukeboxes[jb] = st;
                    if (!playing)
                        continue;
                }
                bool changed = playing != st.playing || tidx != st.trackIndex ||
                               Mathf.Abs(chaos - st.chaos) >= 0.08f ||
                               (playing && now - st.lastSent >= 3f) ||
                               (forceFirst && playing);
                if (!changed)
                    continue;
                st.playing = playing;
                st.trackIndex = tidx;
                st.chaos = chaos;
                st.lastSent = now;
                int idx = i;
                Send(DebrisFx, w =>
                               {
                                   w.Write(Finite(now, 1e9f));
                                   w.Write(ItemFxDeviceVisual);
                                   w.Write(id);
                                   w.Write(idx);
                                   w.Write((byte)2); // jukebox
                                   w.Write(playing);
                                   w.Write(tidx);
                                   w.Write(chaos);
                                   w.Write(at);
                               });
            }

            // 8g. RadioBehaviour
            var radios = cache.radios;
            for (int i = 0; i < radios.Length; i++)
            {
                var rd = radios[i];
                if (!rd)
                    continue;
                var src = radioAudioField?.GetValue(rd) as AudioSource;
                if (!src)
                    continue;
                bool playing = src.isPlaying && src.clip;
                int cidx = (rd.clips != null && src.clip) ? Array.IndexOf(rd.clips, src.clip) : -1;
                float pitch = Finite(src.pitch, 5f);
                if (!hostRadios.TryGetValue(rd, out var st))
                {
                    st = new RadioWatch { playing = playing, clipIndex = cidx, pitch = pitch };
                    hostRadios[rd] = st;
                    if (!playing)
                        continue;
                }
                bool changed = playing != st.playing || cidx != st.clipIndex ||
                               Mathf.Abs(pitch - st.pitch) >= 0.05f ||
                               (forceFirst && playing);
                if (!changed)
                    continue;
                st.playing = playing;
                st.clipIndex = cidx;
                st.pitch = pitch;
                int idx = i;
                Send(DebrisFx, w =>
                               {
                                   w.Write(Finite(now, 1e9f));
                                   w.Write(ItemFxDeviceVisual);
                                   w.Write(id);
                                   w.Write(idx);
                                   w.Write((byte)3); // radio
                                   w.Write(playing);
                                   w.Write(cidx);
                                   w.Write(pitch);
                               });
            }

            // 8h. CosmeticRotationBehaviour (BoatMotor, Fan, Centrifuge, Hovercar)
            var rots = cache.cosmeticRots;
            for (int i = 0; i < rots.Length; i++)
            {
                var cr = rots[i];
                if (!cr)
                    continue;
                bool rotOn = cr.ShouldRotate;
                float spd = Finite(cr.RotationSpeedTarget, 50000f);
                float damp = Finite(cr.Dampening, 100f);
                if (!hostCosmeticRots.TryGetValue(cr, out var st))
                {
                    st = new CosmeticRotWatch { shouldRotate = rotOn, speedTarget = spd, dampening = damp };
                    hostCosmeticRots[cr] = st;
                    if (!rotOn)
                        continue;
                }
                bool changed = rotOn != st.shouldRotate ||
                               Mathf.Abs(spd - st.speedTarget) >= 5f ||
                               (spd == 0f && st.speedTarget != 0f) ||
                               Mathf.Abs(damp - st.dampening) >= 0.08f ||
                               (forceFirst && rotOn);
                if (!changed)
                    continue;
                st.shouldRotate = rotOn;
                st.speedTarget = spd;
                st.dampening = damp;
                st.lastSent = now;
                int idx = i;
                Send(DebrisFx, w =>
                               {
                                   w.Write(Finite(now, 1e9f));
                                   w.Write(ItemFxDeviceVisual);
                                   w.Write(id);
                                   w.Write(idx);
                                   w.Write((byte)4); // cosmetic rotation
                                   w.Write(rotOn);
                                   w.Write(spd);
                                   w.Write(damp);
                               });
            }

            // 8i. MetronomeBehaviour
            var metros = cache.metronomes;
            for (int i = 0; i < metros.Length; i++)
            {
                var mb = metros[i];
                if (!mb)
                    continue;
                bool act = mb.Activated;
                float tempo = metronomeCurrentTempoGetter != null
                                  ? Finite((float)metronomeCurrentTempoGetter.Invoke(mb, null), 64f)
                                  : Finite(mb.TempoModifier, 64f);
                float anim = metronomeAnimTimerField != null
                                 ? Finite((float)metronomeAnimTimerField.GetValue(mb), 1e7f)
                                 : 0f;
                if (!hostMetronomes.TryGetValue(mb, out var st))
                {
                    st = new MetronomeWatch { activated = act, tempo = tempo };
                    hostMetronomes[mb] = st;
                    if (!act)
                        continue;
                }
                bool changed = act != st.activated ||
                               Mathf.Abs(tempo - st.tempo) >= 0.05f ||
                               (act && now - st.lastSent >= 1.5f) ||
                               (forceFirst && act);
                if (!changed)
                    continue;
                st.activated = act;
                st.tempo = tempo;
                st.lastSent = now;
                int idx = i;
                Send(DebrisFx, w =>
                               {
                                   w.Write(Finite(now, 1e9f));
                                   w.Write(ItemFxDeviceVisual);
                                   w.Write(id);
                                   w.Write(idx);
                                   w.Write((byte)5); // metronome
                                   w.Write(act);
                                   w.Write(tempo);
                                   w.Write(anim);
                               });
            }

            // 8j. DamagableMachineryBehaviour (broken shader + toggled sub-objects + repair)
            var machs = cache.machinery;
            for (int i = 0; i < machs.Length; i++)
            {
                var dm = machs[i];
                if (!dm)
                    continue;
                bool dead = dm.Destroyed;
                if (!hostMachineryStates.TryGetValue(dm, out bool prev))
                {
                    hostMachineryStates[dm] = dead;
                    if (!dead)
                        continue;
                }
                else if (prev == dead && !(forceFirst && dead))
                {
                    continue;
                }
                hostMachineryStates[dm] = dead;
                int idx = i;
                Vector4 ro = dm.RandomOffset;
                Send(DebrisFx, w =>
                               {
                                   w.Write(Finite(now, 1e9f));
                                   w.Write(ItemFxDeviceVisual);
                                   w.Write(id);
                                   w.Write(idx);
                                   w.Write((byte)6); // damagable machinery broken/repaired
                                   w.Write(dead);
                                   w.Write(Finite(ro.x, 100f));
                                   w.Write(Finite(ro.y, 100f));
                               });
            }
        }

        // ---- Guest per-frame visual update (bolts) ----

        void TickSpecialWeaponVisuals()
        {
            float dt = Time.deltaTime;
            float time = Time.time;

            // Archelix wave bolts
            if (replicaArchelixBolts.Count > 0)
            {
                List<int> done = null;
                foreach (var kv in replicaArchelixBolts)
                {
                    var b = kv.Value;
                    if (!b.comp || b.despawning)
                    {
                        if (!b.comp)
                        {
                            if (done == null) done = new List<int>();
                            done.Add(kv.Key);
                        }
                        continue;
                    }
                    b.timeAlive += dt;
                    float wave = Mathf.Sin(time * b.freq + b.phase) * b.amp;
                    b.comp.transform.right = b.dir + Vector2.Perpendicular(b.dir) * wave;
                    b.comp.transform.position += b.comp.transform.right * (b.speed * dt);
                    if (b.timeAlive > b.maxTime + 1.5f)
                    {
                        DespawnReplicaArchelix(b);
                        if (done == null) done = new List<int>();
                        done.Add(kv.Key);
                    }
                }
                if (done != null)
                    for (int i = 0; i < done.Count; i++)
                        replicaArchelixBolts.Remove(done[i]);
            }

            // Ion bolts (visual-only movement)
            if (replicaIonBolts.Count > 0)
            {
                List<int> done = null;
                foreach (var kv in replicaIonBolts)
                {
                    var b = kv.Value;
                    if (!b.comp || b.dead)
                    {
                        if (done == null) done = new List<int>();
                        done.Add(kv.Key);
                        continue;
                    }
                    b.comp.transform.right = b.dir;
                    b.comp.transform.position += b.comp.transform.right * (b.speed * dt);
                }
                if (done != null)
                    for (int i = 0; i < done.Count; i++)
                        replicaIonBolts.Remove(done[i]);
            }

            // Stunner bolts (visual-only gravity arc)
            if (replicaStunners.Count > 0)
            {
                List<int> done = null;
                foreach (var kv in replicaStunners)
                {
                    var b = kv.Value;
                    if (!b.comp)
                    {
                        if (done == null) done = new List<int>();
                        done.Add(kv.Key);
                        continue;
                    }
                    Vector3 right = b.comp.transform.right;
                    right.y -= b.t;
                    right.Normalize();
                    b.comp.transform.position += right * (b.speed * dt);
                    b.t += dt * 0.1f * b.gravity;
                }
                if (done != null)
                    for (int i = 0; i < done.Count; i++)
                        replicaStunners.Remove(done[i]);
            }
        }

        // ---- Guest per-frame LateUpdate (order 1000: zero frame lag) ----

        void TickSpecialLateUpdate()
        {
            if (Time.frameCount == lastSpecialLateFrame)
                return;
            lastSpecialLateFrame = Time.frameCount;
            float dt = Time.deltaTime;
            float time = Time.time;

            // PhysicsGunBehaviour: lock LineTarget + SmoothLineControllerBehaviour + UV spin
            foreach (var kv in replicaPhysGuns)
            {
                var pg = kv.Key;
                var st = kv.Value;
                if (!pg || !pg.LineRenderer)
                    continue;
                if (st.active)
                {
                    Vector3 targetPos = st.fallbackEnd;
                    if (st.targetId >= 0 && items.TryGetValue(st.targetId, out var tx) &&
                        st.targetPart >= 0 && st.targetPart < tx.parts.Length && tx.parts[st.targetPart])
                    {
                        targetPos = tx.parts[st.targetPart].transform.position;
                    }
                    else if (pg.LineStart)
                    {
                        Vector3 dir = (pg.transform.right * pg.transform.localScale.x).normalized;
                        var hit = Physics2D.Raycast(pg.LineStart.position, dir, pg.MaxRange, pg.LayersToHit);
                        targetPos = hit.transform ? (Vector3)hit.point : pg.LineStart.position + dir * pg.MaxRange;
                    }
                    if (pg.LineTarget)
                        pg.LineTarget.position = targetPos;
                    if (!pg.LineRenderer.gameObject.activeSelf)
                        pg.LineRenderer.gameObject.SetActive(true);
                    pg.LineRenderer.UpdateLine();
                }
                if (st.rotVel > 0.001f && pg.AnimatedUvSprites != null)
                {
                    for (int i = 0; i < pg.AnimatedUvSprites.Length; i++)
                        if (pg.AnimatedUvSprites[i])
                            pg.AnimatedUvSprites[i].Offset.y += st.rotVel * dt;
                    if (!st.active)
                        st.rotVel = Utils.ExpDecay(st.rotVel, 0f, 5f, dt);
                }
            }

            // WormStaffBehaviour: smooth multi-LineRenderer tendrils
            foreach (var kv in replicaWormStaffs)
            {
                var ws = kv.Key;
                var st = kv.Value;
                if (!ws || ws.LineRenderers == null || st.targetEnds == null)
                    continue;
                float num = time * 1.2f;
                int vCount = Math.Max(2, ws.VertexCount);
                for (int i = 0; i < st.targetEnds.Length && i < ws.LineRenderers.Length; i++)
                {
                    var lr = ws.LineRenderers[i];
                    if (!lr)
                        continue;
                    st.currentEnds[i] = Vector2.Lerp(st.currentEnds[i], st.targetEnds[i],
                                                     Mathf.Clamp01(dt * 14f));
                    if (st.buffers[i] == null || st.buffers[i].Length != vCount)
                        st.buffers[i] = new Vector3[vCount];
                    if (lr.positionCount != vCount)
                        lr.positionCount = vCount;
                    for (int j = 0; j < vCount; j++)
                    {
                        float f = (float)j / vCount;
                        st.buffers[i][j] = Vector3.Lerp(Vector2.zero, st.currentEnds[i], f) +
                                           0.2f * f * Utils.GetPerlin2Mapped(num - j * 0.1f, st.seeds[i]);
                    }
                    lr.SetPositions(st.buffers[i]);
                }
            }

            // TemperatureRayGunBehaviour: barrel-locked zero-lag LateUpdate beam
            foreach (var kv in replicaTempRays)
            {
                var tr = kv.Key;
                var st = kv.Value;
                if (!tr || !tr.LineRenderer)
                    continue;
                if (st.active && tr.enabled)
                {
                    Vector3 origin = tr.LineRenderer.transform.position;
                    Vector3 dir = (tr.LineRenderer.transform.right * tr.transform.localScale.x).normalized;
                    var hit = Physics2D.Raycast(origin, dir, 10000f, tr.Layers);
                    Vector3 end;
                    if (hit.transform)
                        end = hit.point;
                    else if (st.hasHit)
                        end = origin + dir * st.hitDist;
                    else
                        end = origin + dir * 1000f;
                    tr.LineRenderer.positionCount = 2;
                    tr.LineRenderer.SetPosition(0, origin);
                    tr.LineRenderer.SetPosition(1, end);
                    tr.LineRenderer.enabled = true;
                    if (tr.Impact)
                    {
                        tr.Impact.transform.position = end;
                        if (!tr.Impact.isEmitting)
                            tr.Impact.Play();
                    }
                    if (tr.Muzzle && !tr.Muzzle.isEmitting)
                        tr.Muzzle.Play();
                }
                else
                {
                    tr.LineRenderer.enabled = false;
                    if (tr.Impact && tr.Impact.isEmitting)
                        tr.Impact.Stop();
                    if (tr.Muzzle && tr.Muzzle.isEmitting)
                        tr.Muzzle.Stop();
                }
            }

            // AdhesiveCouplerBehaviour: visual goo lines & fake liquid level
            foreach (var kv in replicaCouplers)
            {
                var c = kv.Key;
                var st = kv.Value;
                if (!c)
                    continue;
                Vector3 pos = c.transform.position;
                for (int i = st.conns.Count - 1; i >= 0; i--)
                {
                    var cn = st.conns[i];
                    if (!cn.other || !cn.line)
                    {
                        if (cn.line)
                            Destroy(cn.line.gameObject);
                        st.conns.RemoveAt(i);
                        continue;
                    }
                    Vector3 dst = cn.other.TransformPoint(cn.otherLocal);
                    Vector3 src = pos + (dst - pos).normalized * 0.2f;
                    cn.line.SetPosition(0, src);
                    cn.line.SetPosition(1, Vector3.Lerp(src, dst, Mathf.Clamp01(cn.time / 0.1f)));
                    if (c.WidthAnimationCurve != null && c.WidthAnimationDuration > 0.001f)
                        cn.line.widthMultiplier = c.WidthAnimationCurve.Evaluate(
                            Mathf.Clamp01(cn.time / c.WidthAnimationDuration));
                    cn.time += dt * cn.timeVar;
                }
                if (c.LiquidContainer)
                {
                    st.fakeLiquid = Mathf.Clamp01(st.fakeLiquid + dt * (st.stuck ? -1f : 1f) * 4f);
                    c.LiquidContainer.FillPercentage = 0.5f * st.fakeLiquid;
                }
            }

            // DulcamarusBehaviour: divine light siphon tendrils
            foreach (var kv in replicaDulcs)
            {
                var d = kv.Key;
                var st = kv.Value;
                if (!d)
                    continue;
                var head = dulcHeadField?.GetValue(d) as LimbBehaviour;
                if (!head)
                    continue;
                Vector3 headPos = head.transform.position;
                for (int i = st.tendrils.Count - 1; i >= 0; i--)
                {
                    var td = st.tendrils[i];
                    if (!td.line || !td.target)
                    {
                        if (td.line)
                            Destroy(td.line.gameObject);
                        st.tendrils.RemoveAt(i);
                        continue;
                    }
                    float fade = Mathf.Clamp01(td.strength) *
                                 Mathf.Clamp01(td.time * Mathf.Lerp(1f, 0.5f, td.seed - Mathf.Floor(td.seed)));
                    float fade2 = fade * fade;
                    td.line.startColor = new Color(fade, fade, fade);
                    td.line.endColor = new Color(fade2, fade2, fade2);
                    float approach = Utils.MapRange(0f, 1f, 1f, 4f, Mathf.Floor(td.seed / 2f));
                    td.sourcePos = Utils.SmoothApproach(td.sourcePos, headPos, approach * 2f, dt);
                    td.targetPos = Utils.SmoothApproach(td.targetPos, td.target.position, approach, dt);
                    int cnt = td.line.positionCount;
                    for (int j = 0; j < cnt; j++)
                    {
                        float u = cnt > 1 ? (float)j / (cnt - 1f) : 0f;
                        Vector3 p = Vector3.Lerp(td.sourcePos, td.targetPos, u);
                        p += Mathf.Clamp01(Mathf.Sin(u * Mathf.PI)) * 0.5f *
                             Utils.GetPerlin2Mapped(p.x + td.seed, p.y + time * 0.3f);
                        td.line.SetPosition(j, p);
                    }
                    td.line.enabled = true;
                    td.time += dt;
                }
            }

            // ChainsawBehaviour: blade scroll, jitter, rev audio & overcharge sparks
            foreach (var kv in replicaChainsaws)
            {
                var cs = kv.Key;
                var st = kv.Value;
                if (!cs)
                    continue;
                if (st.destroyed)
                {
                    if (cs.IdleLoop && cs.IdleLoop.isPlaying) cs.IdleLoop.Stop();
                    if (cs.RevLoop && cs.RevLoop.isPlaying) cs.RevLoop.Stop();
                    if (cs.OverchargeSystem && cs.OverchargeSystem.isPlaying) cs.OverchargeSystem.Stop();
                    continue;
                }
                if (cs.IdleLoop && !cs.IdleLoop.isPlaying)
                    cs.IdleLoop.Play();
                if (cs.RevLoop)
                {
                    if (st.speed > 0.1f)
                    {
                        if (!cs.RevLoop.isPlaying) cs.RevLoop.Play();
                        cs.RevLoop.volume = Mathf.Clamp01(st.speed);
                    }
                    else if (cs.RevLoop.isPlaying)
                    {
                        cs.RevLoop.Stop();
                    }
                }
                if (cs.OverchargeSystem)
                {
                    if (st.overcharge && !cs.OverchargeSystem.isPlaying) cs.OverchargeSystem.Play();
                    else if (!st.overcharge && cs.OverchargeSystem.isPlaying) cs.OverchargeSystem.Stop();
                }
                if (cs.Saw)
                {
                    float j = time * cs.JitterSpeed;
                    cs.Saw.transform.localPosition =
                        cs.JitterIntensity * Mathf.Max(st.speed, 0.5f) *
                        Utils.GetPerlin2Mapped(j, -j + st.seed);
                    st.chainPos += st.speed * dt;
                    if (st.block == null)
                    {
                        st.block = chainsawBlockField?.GetValue(cs) as MaterialPropertyBlock ??
                                   new MaterialPropertyBlock();
                        cs.Saw.GetPropertyBlock(st.block);
                    }
                    st.block.SetFloat(ShaderProperties.Get("_Position"), st.chainPos);
                    cs.Saw.SetPropertyBlock(st.block);
                }
            }

            // TelevisionBehaviour: screen glow pulse & playbackSpeed lock
            foreach (var pair in items)
            {
                var x = pair.Value;
                if (!x.root)
                    continue;
                var tvs = x.root.GetComponentsInChildren<TelevisionBehaviour>(true);
                for (int i = 0; i < tvs.Length; i++)
                {
                    var tv = tvs[i];
                    if (!tv)
                        continue;
                    var vp = GetTvVideo(tv);
                    if (vp != null && vpSpeedProp != null)
                        vpSpeedProp.SetValue(vp, Time.timeScale, null);
                    if (tv.ScreenRenderer && tv.ScreenRenderer.enabled && tv.Glow && tv.GlowColours != null)
                    {
                        float sd = tvSeedField != null ? (float)tvSeedField.GetValue(tv) : 0f;
                        float vt = vp != null && vpTimeProp != null
                                       ? (float)(double)vpTimeProp.GetValue(vp, null)
                                       : (float)tv.videoTime;
                        float n = Mathf.Clamp01(Mathf.PerlinNoise(vt * 8f, sd));
                        tv.Glow.color = tv.GlowColours.Evaluate(n % 1f);
                    }
                }
            }

            // JukeboxBehaviour: spectrum visualizer & glow
            foreach (var kv in replicaJukeboxChaos)
            {
                var jb = kv.Key;
                if (!jb || !jb.audioSource)
                    continue;
                if (jukeboxChaosField != null)
                    jukeboxChaosField.SetValue(jb, kv.Value);
                if (jb.audioSource.isPlaying && jb.audioSource.clip)
                {
                    jukeboxCalcVisMethod?.Invoke(jb, null);
                    if (jb.Distortion)
                    {
                        jb.Distortion.distortionLevel = Mathf.Sqrt(Mathf.Clamp01(kv.Value));
                        jb.Distortion.enabled = true;
                    }
                }
                else if (jb.Distortion)
                {
                    jb.Distortion.enabled = false;
                }
                jukeboxSetRenderMethod?.Invoke(jb, null);
            }
        }

        void DespawnReplicaArchelix(ReplicaArchelixBolt b)
        {
            if (b == null || b.despawning)
                return;
            b.despawning = true;
            if (!b.comp)
                return;
            if (b.comp.ParticleSystem)
                b.comp.ParticleSystem.Stop();
            StartCoroutine(WaitTrailAndReturnArchelix(b.comp));
        }

        IEnumerator WaitTrailAndReturnArchelix(ArchelixCasterBoltBehaviour bolt)
        {
            if (!bolt)
                yield break;
            float timeout = Time.unscaledTime + 3f;
            while (bolt && bolt.TrailRendererToDetach && bolt.TrailRendererToDetach.positionCount > 0 &&
                   Time.unscaledTime < timeout)
                yield return null;
            if (!bolt)
                yield break;
            var pool = archelixPoolField?.GetValue(bolt) as ObjectPoolBehaviour;
            if (pool)
                pool.Return(bolt.gameObject);
            else
                Destroy(bolt.gameObject);
        }

        void ClearSpecialWeapons()
        {
            hostArchelixBolts.Clear();
            hostIonBolts.Clear();
            hostStunners.Clear();
            hostNeedleIds.Clear();
            hostStaticNeedleIds.Clear();
            foreach (var b in replicaArchelixBolts.Values)
            {
                if (b.comp)
                {
                    var pool = archelixPoolField?.GetValue(b.comp) as ObjectPoolBehaviour;
                    if (pool)
                        pool.Return(b.comp.gameObject);
                    else
                        Destroy(b.comp.gameObject);
                }
            }
            replicaArchelixBolts.Clear();
            foreach (var b in replicaIonBolts.Values)
                if (b.comp)
                    Destroy(b.comp.gameObject);
            replicaIonBolts.Clear();
            foreach (var b in replicaStunners.Values)
                if (b.comp)
                    Destroy(b.comp.gameObject);
            replicaStunners.Clear();
            foreach (var go in replicaFlyingNeedles.Values)
                if (go)
                    Destroy(go);
            replicaFlyingNeedles.Clear();
            foreach (var go in replicaStaticNeedles.Values)
                if (go)
                    Destroy(go);
            replicaStaticNeedles.Clear();
            replicaStaticNeedlePrefabs.Clear();
            foreach (var rc in replicaCouplers.Values)
                for (int i = 0; i < rc.conns.Count; i++)
                    if (rc.conns[i].line)
                        Destroy(rc.conns[i].line.gameObject);
            replicaCouplers.Clear();
            foreach (var rd in replicaDulcs.Values)
                for (int i = 0; i < rd.tendrils.Count; i++)
                    if (rd.tendrils[i].line)
                        Destroy(rd.tendrils[i].line.gameObject);
            replicaDulcs.Clear();
            hostPhysGuns.Clear();
            hostWormStaffs.Clear();
            hostTempRays.Clear();
            hostCouplers.Clear();
            hostDulcs.Clear();
            hostExhausts.Clear();
            hostChainsaws.Clear();
            hostTvs.Clear();
            hostJukeboxes.Clear();
            hostRadios.Clear();
            hostCosmeticRots.Clear();
            hostMetronomes.Clear();
            hostMachineryStates.Clear();
            replicaPhysGuns.Clear();
            replicaWormStaffs.Clear();
            replicaTempRays.Clear();
            replicaChainsaws.Clear();
            replicaCosmeticRots.Clear();
            replicaMetronomes.Clear();
            replicaJukeboxChaos.Clear();
            cachedReactorArcs = null;
            cachedReactorArcCount = -1;
            activeArchelixCaster = null;
            pendingNeedleProjId = pendingStaticNeedleId = 0;
            applyingSpecialIon = false;
            lastSpecialLateFrame = -1;
        }

        // ---- Guest packet decoder for DebrisFx sub-kinds 51..66 ----

        void ReadSpecialWeaponFx(float time, byte kind, int id, int index, BinaryReader r)
        {
            if (kind == ItemFxArchelixShot)
            {
                byte sub = r.ReadByte();
                if (sub == 0)
                {
                    var pos = Point(r);
                    QueueFx(time, () =>
                    {
                        if (!items.TryGetValue(id, out var x))
                            return;
                        var caster = FindChildComponent<ArchelixCasterBehaviour>(x, index);
                        if (!caster)
                            return;
                        if (caster.PhysicalBehaviour && caster.ShootSounds != null && caster.ShootSounds.Length > 0)
                            caster.PhysicalBehaviour.PlayClipOnce(caster.ShootSounds.PickRandom());
                        if (caster.MuzzleFlash)
                            caster.MuzzleFlash.Play();
                        if (CameraShakeBehaviour.main)
                            CameraShakeBehaviour.main.Shake(caster.ScreenShakeIntensity, pos);
                    });
                }
                else
                {
                    int pid = r.ReadInt32();
                    var pos = Point(r);
                    var dir = Point(r);
                    float phase = Number(r, 100f);
                    float freq = Number(r, 100f);
                    float amp = Number(r, 50f);
                    float speed = Number(r, 500f);
                    float maxTime = Number(r, 60f);
                    QueueFx(time, () =>
                    {
                        ArchelixCasterBehaviour caster = null;
                        if (items.TryGetValue(id, out var x))
                            caster = FindChildComponent<ArchelixCasterBehaviour>(x, index);
                        if (!caster)
                            caster = UnityEngine.Object.FindObjectOfType<ArchelixCasterBehaviour>();
                        var prefab = caster ? archelixPrefabField?.GetValue(caster) as GameObject : null;
                        if (!prefab || !PoolGenerator.Instance)
                            return;
                        if (caster && caster.MuzzleFlash)
                            caster.MuzzleFlash.Play();
                        GameObject go = PoolGenerator.Instance.RequestPrefab(prefab, pos);
                        if (!go)
                            return;
                        go.transform.right = dir;
                        var bolt = go.GetComponent<ArchelixCasterBoltBehaviour>();
                        if (!bolt)
                            return;
                        bolt.Direction = dir;
                        bolt.Phase = phase;
                        bolt.Frequency = freq;
                        bolt.Amplitude = amp;
                        bolt.Speed = speed;
                        bolt.MaxTimeUntilDeath = maxTime;
                        replicaArchelixBolts[pid] = new ReplicaArchelixBolt
                        {
                            id = pid,
                            comp = bolt,
                            dir = dir.sqrMagnitude > 1e-6f ? dir.normalized : Vector2.right,
                            phase = phase,
                            freq = freq,
                            amp = amp,
                            speed = speed,
                            maxTime = maxTime
                        };
                    });
                }
            }
            else if (kind == ItemFxArchelixHit)
            {
                int pid = id;
                bool isHit = r.ReadBoolean();
                var pt = Point(r);
                QueueFx(time, () =>
                {
                    if (!replicaArchelixBolts.TryGetValue(pid, out var b))
                        return;
                    replicaArchelixBolts.Remove(pid);
                    if (!b.comp)
                        return;
                    b.comp.transform.position = pt;
                    if (isHit)
                    {
                        if (b.comp.ImpactPoolable && PoolGenerator.Instance)
                            PoolGenerator.Instance.RequestPrefab(b.comp.ImpactPoolable, pt);
                        if (CameraShakeBehaviour.main)
                            CameraShakeBehaviour.main.Shake(2f, pt);
                    }
                    DespawnReplicaArchelix(b);
                });
            }
            else if (kind == ItemFxIonBoltSpawn)
            {
                byte srcKind = r.ReadByte();
                int pid = r.ReadInt32();
                var pos = Point(r);
                var dir = Point(r);
                float speed = Number(r, 1000f);
                float life = Number(r, 60f);
                QueueFx(time, () =>
                {
                    GameObject prefab = null;
                    if (srcKind == 0 && items.TryGetValue(id, out var x0))
                        prefab = FindChildComponent<BlasterBehaviour>(x0, index)?.Bolt;
                    else if (srcKind == 1 && items.TryGetValue(id, out var x1))
                        prefab = FindChildComponent<ProjectileLauncherBehaviour>(x1, index)?.projectilePrefab;
                    if (!prefab)
                        prefab = cachedIonBoltPrefab;
                    if (!prefab)
                        return;
                    cachedIonBoltPrefab = prefab;
                    applyingSpecialIon = true;
                    GameObject go;
                    try
                    {
                        go = Instantiate(prefab, (Vector3)pos, Quaternion.identity);
                    }
                    finally
                    {
                        applyingSpecialIon = false;
                    }
                    if (!go)
                        return;
                    go.transform.right = dir;
                    var ion = go.GetComponent<IonBoltBehaviour>();
                    if (!ion)
                    {
                        Destroy(go);
                        return;
                    }
                    if (ion.DeleteAfterTime)
                    {
                        if (ion.DeleteAfterTime.OnEndOfLife != null)
                            ion.DeleteAfterTime.OnEndOfLife.RemoveAllListeners();
                        ion.DeleteAfterTime.enabled = false;
                    }
                    replicaIonBolts[pid] = new ReplicaIonBolt
                    {
                        id = pid,
                        comp = ion,
                        dir = dir.sqrMagnitude > 1e-6f ? dir.normalized : Vector2.right,
                        speed = speed,
                        life = life
                    };
                    Destroy(go, 15f);
                });
            }
            else if (kind == ItemFxIonBoltHit)
            {
                int pid = id;
                byte sub = r.ReadByte();
                if (sub == 0)
                {
                    var hitPos = Point(r);
                    var newDir = Point(r);
                    var normal = Point(r);
                    float life = Number(r, 60f);
                    float strength = Number(r, 500f);
                    QueueFx(time, () =>
                    {
                        if (!replicaIonBolts.TryGetValue(pid, out var b) || !b.comp)
                            return;
                        b.comp.transform.position = hitPos;
                        b.dir = newDir.sqrMagnitude > 1e-6f ? newDir.normalized : Vector2.right;
                        b.comp.transform.right = b.dir;
                        b.life = life;
                        if (b.comp.ImpactEffect)
                        {
                            float z = Mathf.Atan2(normal.y, normal.x);
                            var fx = Instantiate(b.comp.ImpactEffect, (Vector3)hitPos, Quaternion.Euler(0f, 0f, z));
                            if (fx)
                                fx.transform.up = normal;
                        }
                        if (CameraShakeBehaviour.main)
                            CameraShakeBehaviour.main.Shake(strength * 2f, hitPos);
                    });
                }
                else
                {
                    var pos = Point(r);
                    QueueFx(time, () =>
                    {
                        if (!replicaIonBolts.TryGetValue(pid, out var b))
                            return;
                        replicaIonBolts.Remove(pid);
                        if (!b.comp)
                            return;
                        b.dead = true;
                        if (b.comp.EndOfLifeEffect)
                            Instantiate(b.comp.EndOfLifeEffect, (Vector3)pos, Quaternion.identity);
                        if (b.comp.Particles)
                        {
                            b.comp.Particles.transform.SetParent(null, true);
                            b.comp.Particles.AddComponent<DeleteAfterTime>().Life = 1f;
                        }
                        Destroy(b.comp.gameObject);
                    });
                }
            }
            else if (kind == ItemFxNeedlerShot)
            {
                int pid = r.ReadInt32();
                var pos = Point(r);
                var dir = Point(r);
                var right = Point(r);
                float speed = Number(r, 500f);
                QueueFx(time, () =>
                {
#pragma warning disable 612
                    if (!items.TryGetValue(id, out var x))
                        return;
                    var nd = FindChildComponent<NeedlerBehaviour>(x, index);
                    if (!nd)
                        return;
                    if (nd.flash)
                    {
                        nd.flash.transform.position = pos;
                        nd.flash.transform.right = dir;
                        nd.flash.Play();
                    }
                    if (nd.Audio && nd.FireSounds != null && nd.FireSounds.Length > 0)
                        nd.Audio.PlayOneShot(nd.FireSounds.PickRandom(), nd.FireVolume);
                    if (!nd.needle)
                        return;
                    var go = Instantiate(nd.needle, (Vector3)pos, nd.transform.rotation);
                    if (!go)
                        return;
                    go.transform.right = right;
                    var nb = go.GetComponent<NeedleBehaviour>();
                    if (nb)
                    {
                        nb.Speed = speed;
                        if (nb.staticNeedle)
                            replicaStaticNeedlePrefabs[pid] = nb.staticNeedle;
                    }
                    replicaFlyingNeedles[pid] = go;
                    StartCoroutine(AnimateReplicaNeedle(pid, go, right.normalized, speed));
                    Destroy(go, 8f);
#pragma warning restore 612
                });
            }
            else if (kind == ItemFxNeedleHit)
            {
                int pid = id;
                int sid = index;
                byte sub = r.ReadByte();
                if (sub == 0)
                {
                    int tItemId = r.ReadInt32();
                    int tPartIdx = r.ReadInt32();
                    var hitPos = Point(r);
                    var localPos = Point(r);
                    float worldZ = Number(r, 3600f);
                    float localZ = Number(r, 3600f);
                    QueueFx(time, () =>
                    {
                        GameObject staticPrefab = null;
                        if (replicaFlyingNeedles.TryGetValue(pid, out var flying))
                        {
                            replicaFlyingNeedles.Remove(pid);
                            if (flying)
                            {
                                var nb = flying.GetComponent<NeedleBehaviour>();
                                if (nb)
                                    staticPrefab = nb.staticNeedle;
                                Destroy(flying);
                            }
                        }
                        if (!staticPrefab && replicaStaticNeedlePrefabs.TryGetValue(pid, out var cached))
                        {
                            staticPrefab = cached;
                            replicaStaticNeedlePrefabs.Remove(pid);
                        }
                        if (!staticPrefab)
                            return;
                        Transform parent = null;
                        if (tItemId >= 0 && items.TryGetValue(tItemId, out var tx) &&
                            tPartIdx >= 0 && tPartIdx < tx.parts.Length && tx.parts[tPartIdx])
                            parent = tx.parts[tPartIdx].transform;
                        Vector3 spawnPos = parent ? parent.TransformPoint(localPos) : (Vector3)hitPos;
                        float spawnZ = parent ? parent.eulerAngles.z + localZ : worldZ;
                        GameObject stuck = Instantiate(staticPrefab, spawnPos, Quaternion.Euler(0f, 0f, spawnZ));
                        if (!stuck)
                            return;
                        MarkReplicaExplosionVisuals(stuck);
                        if (parent)
                            stuck.transform.SetParent(parent, true);
                        replicaStaticNeedles[sid] = stuck;
                        Destroy(stuck, 10f);
                    });
                }
                else
                {
                    bool isSuper = r.ReadBoolean();
                    var pos = Point(r);
                    QueueFx(time, () =>
                    {
                        GameObject expPrefab = null;
                        if (replicaStaticNeedles.TryGetValue(sid, out var stuck))
                        {
                            replicaStaticNeedles.Remove(sid);
                            if (stuck)
                            {
                                var sn = stuck.GetComponent<StaticNeedleBehaviour>();
                                if (sn)
                                    expPrefab = sn.explosion;
                                Destroy(stuck);
                            }
                        }
                        if (isSuper)
                        {
                            if (!cachedNeedlerSuperPrefab)
                                cachedNeedlerSuperPrefab = Resources.Load<GameObject>("Prefabs/NeedlerSuperExplosion");
                            expPrefab = cachedNeedlerSuperPrefab;
                        }
                        if (expPrefab)
                        {
                            var go = Instantiate(expPrefab, (Vector3)pos, Quaternion.identity);
                            MarkReplicaExplosionVisuals(go);
                        }
                    });
                }
            }
            else if (kind == ItemFxPhysicsGunState)
            {
                bool active = r.ReadBoolean();
                int tId = r.ReadInt32();
                int tPart = r.ReadInt32();
                var endPos = Point(r);
                float rotVel = Number(r, 200f);
                QueueFx(time, () =>
                {
                    if (!items.TryGetValue(id, out var x))
                        return;
                    var pg = FindChildComponent<PhysicsGunBehaviour>(x, index);
                    if (!pg)
                        return;
                    if (!replicaPhysGuns.TryGetValue(pg, out var st))
                    {
                        st = new ReplicaPhysGun();
                        replicaPhysGuns[pg] = st;
                    }
                    bool wasActive = st.active;
                    st.active = active;
                    st.targetId = tId;
                    st.targetPart = tPart;
                    st.fallbackEnd = endPos;
                    st.rotVel = rotVel;
                    if (active && !wasActive)
                    {
                        if (pg.LineRenderer)
                            pg.LineRenderer.gameObject.SetActive(true);
                        if (pg.Muzzleflash)
                            pg.Muzzleflash.Play();
                        if (pg.AudioSource)
                        {
                            pg.AudioSource.Play();
                            if (pg.StartSound)
                                pg.AudioSource.PlayOneShot(pg.StartSound);
                        }
                    }
                    else if (!active && wasActive)
                    {
                        if (pg.LineRenderer)
                            pg.LineRenderer.gameObject.SetActive(false);
                        if (pg.Muzzleflash)
                            pg.Muzzleflash.Stop();
                        if (pg.AudioSource)
                        {
                            pg.AudioSource.Stop();
                            if (pg.EndSound)
                                pg.AudioSource.PlayOneShot(pg.EndSound);
                        }
                    }
                });
            }
            else if (kind == ItemFxWormStaffState)
            {
                byte n = r.ReadByte();
                if (n > 32)
                    return;
                var ends = new Vector2[n];
                var seeds = new float[n];
                for (int k = 0; k < n; k++)
                {
                    ends[k] = Point(r);
                    seeds[k] = Number(r, 10000f);
                }
                QueueFx(time, () =>
                {
                    if (!items.TryGetValue(id, out var x))
                        return;
                    var ws = FindChildComponent<WormStaffBehaviour>(x, index);
                    if (!ws)
                        return;
                    if (!replicaWormStaffs.TryGetValue(ws, out var st) || st.targetEnds == null ||
                        st.targetEnds.Length != n)
                    {
                        st = new ReplicaWormStaff
                        {
                            targetEnds = new Vector2[n],
                            currentEnds = new Vector2[n],
                            seeds = new float[n],
                            buffers = new Vector3[n][]
                        };
                        Array.Copy(ends, st.currentEnds, n);
                        replicaWormStaffs[ws] = st;
                    }
                    Array.Copy(ends, st.targetEnds, n);
                    Array.Copy(seeds, st.seeds, n);
                });
            }
            else if (kind == ItemFxTempRayState)
            {
                bool active = r.ReadBoolean();
                bool hasHit = r.ReadBoolean();
                float hitDist = Number(r, 5000f);
                QueueFx(time, () =>
                {
                    if (!items.TryGetValue(id, out var x))
                        return;
                    var tr = FindChildComponent<TemperatureRayGunBehaviour>(x, index);
                    if (!tr)
                        return;
                    if (!replicaTempRays.TryGetValue(tr, out var st))
                    {
                        st = new ReplicaTempRay();
                        replicaTempRays[tr] = st;
                    }
                    bool wasActive = st.active;
                    st.active = active;
                    st.hasHit = hasHit;
                    st.hitDist = hitDist;
                    if (active && !wasActive)
                    {
                        if (tr.PhysicalBehaviour && tr.InitialiseClip)
                            tr.PhysicalBehaviour.PlayClipOnce(tr.InitialiseClip, 1.5f);
                        if (tr.AudioSource && !tr.AudioSource.isPlaying)
                            tr.AudioSource.Play();
                    }
                    else if (!active && wasActive)
                    {
                        if (tr.AudioSource && tr.AudioSource.isPlaying)
                            tr.AudioSource.Stop();
                    }
                });
            }
            else if (kind == ItemFxStunnerImpact)
            {
                byte sub = r.ReadByte();
                if (sub == 0)
                {
                    int pid = r.ReadInt32();
                    var pos = Point(r);
                    var dir = Point(r);
                    float speed = Number(r, 500f);
                    float grav = Number(r, 100f);
                    QueueFx(time, () =>
                    {
                        GameObject prefab = null;
                        if (items.TryGetValue(id, out var x))
                            prefab = FindChildComponent<ProjectileLauncherBehaviour>(x, index)?.projectilePrefab;
                        if (!prefab)
                            prefab = cachedStunnerPrefab;
                        if (!prefab)
                            return;
                        cachedStunnerPrefab = prefab;
                        var go = Instantiate(prefab, (Vector3)pos, Quaternion.identity);
                        if (!go)
                            return;
                        go.transform.right = dir;
                        var sb = go.GetComponent<StunnerBehaviour>();
                        if (!sb)
                        {
                            Destroy(go);
                            return;
                        }
                        replicaStunners[pid] = new ReplicaStunner
                        {
                            id = pid,
                            comp = sb,
                            speed = speed,
                            gravity = grav
                        };
                        Destroy(go, 10f);
                    });
                }
                else
                {
                    int pid = id;
                    var pos = Point(r);
                    QueueFx(time, () =>
                    {
                        if (!replicaStunners.TryGetValue(pid, out var b))
                            return;
                        replicaStunners.Remove(pid);
                        if (!b.comp)
                            return;
                        if (b.comp.ImpactEffect)
                            Instantiate(b.comp.ImpactEffect, (Vector3)pos, Quaternion.identity);
                        Destroy(b.comp.gameObject);
                    });
                }
            }
            else if (kind == ItemFxAdhesiveCoupler)
            {
                byte sub = r.ReadByte();
                if (sub == 0)
                {
                    var stickPos = Point(r);
                    byte n = r.ReadByte();
                    if (n > 32)
                        return;
                    var oIds = new int[n];
                    var oParts = new int[n];
                    var oLocals = new Vector2[n];
                    var oVars = new float[n];
                    for (int i = 0; i < n; i++)
                    {
                        oIds[i] = r.ReadInt32();
                        oParts[i] = r.ReadInt32();
                        oLocals[i] = Point(r);
                        oVars[i] = Number(r, 10f);
                    }
                    QueueFx(time, () =>
                    {
                        if (!items.TryGetValue(id, out var x))
                            return;
                        var c = FindChildComponent<AdhesiveCouplerBehaviour>(x, index);
                        if (!c)
                            return;
                        if (!replicaCouplers.TryGetValue(c, out var rc))
                        {
                            rc = new ReplicaCoupler();
                            replicaCouplers[c] = rc;
                        }
                        for (int i = 0; i < rc.conns.Count; i++)
                            if (rc.conns[i].line)
                                Destroy(rc.conns[i].line.gameObject);
                        rc.conns.Clear();
                        if (c.SlimeSplatPrefab)
                            Instantiate(c.SlimeSplatPrefab, (Vector3)stickPos, Quaternion.identity);
                        var phys = c.GetComponent<PhysicalBehaviour>();
                        if (phys && c.OnStick)
                            phys.PlayClipOnce(c.OnStick, 0.75f);
                        for (int i = 0; i < n; i++)
                        {
                            if (oIds[i] < 0 || !items.TryGetValue(oIds[i], out var ox) ||
                                oParts[i] < 0 || oParts[i] >= ox.parts.Length || !ox.parts[oParts[i]])
                                continue;
                            var tr = ox.parts[oParts[i]].transform;
                            if (c.SlimeSplatPrefab)
                                Instantiate(c.SlimeSplatPrefab, tr.TransformPoint(oLocals[i]), Quaternion.identity);
                            if (!c.GooLineRendererPrefab)
                                continue;
                            var lineGo = Instantiate(c.GooLineRendererPrefab, tr, false);
                            var lr = lineGo ? lineGo.GetComponent<LineRenderer>() : null;
                            if (!lr)
                                continue;
                            lr.positionCount = 2;
                            lr.useWorldSpace = true;
                            rc.conns.Add(new ReplicaCouplerConn
                            {
                                other = tr,
                                otherLocal = oLocals[i],
                                line = lr,
                                timeVar = oVars[i]
                            });
                        }
                        rc.stuck = rc.conns.Count > 0;
                    });
                }
                else
                {
                    QueueFx(time, () =>
                    {
                        if (!items.TryGetValue(id, out var x))
                            return;
                        var c = FindChildComponent<AdhesiveCouplerBehaviour>(x, index);
                        if (!c || !replicaCouplers.TryGetValue(c, out var rc))
                            return;
                        for (int i = 0; i < rc.conns.Count; i++)
                            if (rc.conns[i].line)
                                Destroy(rc.conns[i].line.gameObject);
                        rc.conns.Clear();
                        rc.stuck = false;
                        var phys = c.GetComponent<PhysicalBehaviour>();
                        if (phys && c.OnUnstick)
                            phys.PlayClipOnce(c.OnUnstick, 0.75f);
                    });
                }
            }
            else if (kind == ItemFxDulcamarus)
            {
                byte sub = r.ReadByte();
                if (sub == 0)
                {
                    QueueFx(time, () =>
                    {
                        if (!items.TryGetValue(id, out var x))
                            return;
                        var d = FindChildComponent<DulcamarusBehaviour>(x, index);
                        if (!d || !d.Person)
                            return;
                        var glow = Resources.Load<GameObject>("Prefabs/DivineGlow");
                        if (!glow)
                            return;
                        for (int i = 0; i < d.Person.Limbs.Length; i++)
                        {
                            var l = d.Person.Limbs[i];
                            if (l && l.NodeBehaviour && l.NodeBehaviour.IsConnectedToRoot &&
                                UnityEngine.Random.value > 0.5f)
                                Instantiate(glow, l.transform.position, Quaternion.identity);
                        }
                    });
                }
                else
                {
                    byte cnt = r.ReadByte();
                    if (cnt > 16)
                        return;
                    var tIds = new int[cnt];
                    var tParts = new int[cnt];
                    var tStr = new float[cnt];
                    var tSeeds = new float[cnt];
                    for (int i = 0; i < cnt; i++)
                    {
                        tIds[i] = r.ReadInt32();
                        tParts[i] = r.ReadInt32();
                        tStr[i] = Number(r, 2f);
                        tSeeds[i] = Number(r, 10000f);
                    }
                    QueueFx(time, () =>
                    {
                        if (!items.TryGetValue(id, out var x))
                            return;
                        var d = FindChildComponent<DulcamarusBehaviour>(x, index);
                        if (!d)
                            return;
                        if (!replicaDulcs.TryGetValue(d, out var rd))
                        {
                            rd = new ReplicaDulc();
                            replicaDulcs[d] = rd;
                        }
                        for (int i = 0; i < rd.tendrils.Count; i++)
                            if (rd.tendrils[i].line)
                                Destroy(rd.tendrils[i].line.gameObject);
                        rd.tendrils.Clear();
                        if (cnt == 0)
                            return;
                        var container = dulcContainerField?.GetValue(d) as GameObject;
                        var mat = dulcMatField?.GetValue(d) as Material ?? cachedDivineLightMat;
                        if (!mat)
                        {
                            mat = Resources.Load<Material>("Materials/DivineLight");
                            cachedDivineLightMat = mat;
                        }
                        var head = dulcHeadField?.GetValue(d) as LimbBehaviour;
                        Vector3 headPos = head ? head.transform.position : d.transform.position;
                        for (int i = 0; i < cnt; i++)
                        {
                            if (!items.TryGetValue(tIds[i], out var tx) ||
                                tParts[i] < 0 || tParts[i] >= tx.limbs.Length || !tx.limbs[tParts[i]])
                                continue;
                            var targetTr = tx.limbs[tParts[i]].transform;
                            var go = new GameObject("replica_tendril");
                            if (container)
                                go.transform.SetParent(container.transform, false);
                            var lr = go.AddComponent<LineRenderer>();
                            lr.useWorldSpace = true;
                            lr.enabled = false;
                            if (mat)
                                lr.material = mat;
                            lr.widthMultiplier = Mathf.Lerp(0.05f, 0.4f, Mathf.Abs(tSeeds[i] % 1f));
                            lr.positionCount = 12;
                            rd.tendrils.Add(new ReplicaDulcTendril
                            {
                                target = targetTr,
                                sourcePos = headPos,
                                targetPos = targetTr.position,
                                strength = tStr[i],
                                seed = tSeeds[i],
                                line = lr
                            });
                        }
                    });
                }
            }
            else if (kind == ItemFxReactorArc)
            {
                r.ReadByte(); // sub = 0
                int seed = r.ReadInt32();
                int arcIdx = id;
                QueueFx(time, () =>
                {
                    var arcs = GetSortedReactorArcs();
                    if (arcIdx < 0 || arcIdx >= arcs.Length || !arcs[arcIdx])
                        return;
                    var arc = arcs[arcIdx];
                    var prev = UnityEngine.Random.state;
                    UnityEngine.Random.InitState(seed);
                    try
                    {
                        reactorGenerateBoltMethod?.Invoke(arc, null);
                    }
                    finally
                    {
                        UnityEngine.Random.state = prev;
                    }
                    StartCoroutine(PlayReplicaReactorArc(arc));
                });
            }
            else if (kind == ItemFxNukeShockwave)
            {
                var pos = Point(r);
                float dur = Number(r, 10f);
                float mul = Number(r, 5000f);
                float startScale = Number(r, 1000f);
                var col = new Color(Number(r, 5f), Number(r, 5f), Number(r, 5f), Number(r, 2f));
                QueueFx(time, () => StartCoroutine(PlayReplicaShockwaveRing(pos, dur, mul, startScale, col)));
            }
            else if (kind == ItemFxExhaust)
            {
                bool ignited = r.ReadBoolean();
                float ratio = Number(r, 2f);
                QueueFx(time, () =>
                {
                    if (!items.TryGetValue(id, out var x))
                        return;
                    var ex = FindChildComponent<ExhaustEffectsBehaviour>(x, index);
                    if (!ex || !ex.ParticleSystem)
                        return;
                    if (ignited)
                    {
                        var main = ex.ParticleSystem.main;
                        var spd = main.startSpeed;
                        spd.mode = ParticleSystemCurveMode.TwoConstants;
                        spd.constantMin = ex.MinEjectionSpeed + ratio * ex.EjectionSpeed;
                        spd.constantMax = ex.MinEjectionSpeed + ratio * (ex.EjectionSpeed * 2f);
                        main.startSpeed = spd;
                        if (!ex.ParticleSystem.isPlaying)
                            ex.ParticleSystem.Play();
                    }
                    else if (ex.ParticleSystem.isPlaying)
                    {
                        ex.ParticleSystem.Stop();
                    }
                });
            }
            else if (kind == ItemFxDeviceVisual)
            {
                byte sub = r.ReadByte();
                if (sub == 0) // ChainsawBehaviour
                {
                    float spd = Number(r, 200f);
                    bool over = r.ReadBoolean();
                    bool dead = r.ReadBoolean();
                    QueueFx(time, () =>
                    {
                        if (!items.TryGetValue(id, out var x))
                            return;
                        var cs = FindChildComponent<ChainsawBehaviour>(x, index);
                        if (!cs)
                            return;
                        if (!replicaChainsaws.TryGetValue(cs, out var st))
                        {
                            st = new ReplicaChainsaw
                            {
                                seed = chainsawSeedField != null ? (float)chainsawSeedField.GetValue(cs) : 0f,
                                chainPos = chainsawChainPosField != null
                                               ? (float)chainsawChainPosField.GetValue(cs)
                                               : 0f
                            };
                            replicaChainsaws[cs] = st;
                        }
                        st.speed = spd;
                        st.overcharge = over;
                        st.destroyed = dead;
                    });
                }
                else if (sub == 1) // TelevisionBehaviour
                {
                    bool act = r.ReadBoolean();
                    bool brk = r.ReadBoolean();
                    float vt = Number(r, 36000f);
                    QueueFx(time, () =>
                    {
                        if (!items.TryGetValue(id, out var x))
                            return;
                        var tv = FindChildComponent<TelevisionBehaviour>(x, index);
                        if (!tv)
                            return;
                        bool justBroke = brk && !tv.Broken;
                        tv.Activated = act;
                        tv.Broken = brk;
                        bool on = act && !brk;
                        if (tv.ScreenRenderer)
                            tv.ScreenRenderer.enabled = on;
                        if (tv.Glow)
                            tv.Glow.enabled = on;
                        if (tv.MyRenderer)
                        {
                            bool alt = tvAltField != null && (bool)tvAltField.GetValue(tv);
                            var orig = tvOrigSpriteField?.GetValue(tv) as Sprite;
                            if (brk)
                                tv.MyRenderer.sprite = alt ? tv.AltBrokenTelly : tv.BrokenTelly;
                            else if (orig)
                                tv.MyRenderer.sprite = orig;
                        }
                        if (justBroke)
                        {
                            if (tv.BrokenParticles)
                                tv.BrokenParticles.Play(true);
                            var phys = tv.GetComponent<PhysicalBehaviour>();
                            if (phys && tv.BreakSounds != null && tv.BreakSounds.Length > 0)
                                phys.PlayClipOnce(tv.BreakSounds.PickRandom());
                        }
                        var vp = GetTvVideo(tv);
                        if (on)
                        {
                            if (vp != null)
                            {
                                bool vpPlaying = vpPlayingProp != null && (bool)vpPlayingProp.GetValue(vp, null);
                                if (!vpPlaying)
                                    vpPlayMethod?.Invoke(vp, null);
                                double curTime = vpTimeProp != null ? (double)vpTimeProp.GetValue(vp, null) : 0.0;
                                if (Math.Abs(curTime - vt) > 0.75 && vpTimeProp != null)
                                {
                                    double len = vpLengthProp != null ? (double)vpLengthProp.GetValue(vp, null) : vt;
                                    vpTimeProp.SetValue(vp, Math.Min(len > 0.0 ? len : vt, (double)vt), null);
                                }
                            }
                            if (tv.Audio && !tv.Audio.isPlaying)
                            {
                                tv.Audio.Play();
                                tv.Audio.time = vt;
                            }
                        }
                        else
                        {
                            if (vp != null && vpPlayingProp != null && (bool)vpPlayingProp.GetValue(vp, null))
                                vpStopMethod?.Invoke(vp, null);
                            if (tv.Audio && tv.Audio.isPlaying)
                                tv.Audio.Stop();
                        }
                        tv.GetComponent<PhysicalBehaviour>()?.RefreshOutline();
                    });
                }
                else if (sub == 2) // JukeboxBehaviour
                {
                    bool playing = r.ReadBoolean();
                    int tidx = r.ReadInt32();
                    float chaos = Number(r, 2f);
                    float at = Number(r, 36000f);
                    QueueFx(time, () =>
                    {
                        if (!items.TryGetValue(id, out var x))
                            return;
                        var jb = FindChildComponent<JukeboxBehaviour>(x, index);
                        if (!jb || !jb.audioSource)
                            return;
                        replicaJukeboxChaos[jb] = chaos;
                        if (playing && jb.tracks != null && jb.tracks.Length > 0)
                        {
                            int clamped = ((tidx % jb.tracks.Length) + jb.tracks.Length) % jb.tracks.Length;
                            if (jukeboxTrackIdxField != null)
                                jukeboxTrackIdxField.SetValue(jb, clamped);
                            if (jb.audioSource.clip != jb.tracks[clamped] || !jb.audioSource.isPlaying)
                            {
                                jb.audioSource.clip = jb.tracks[clamped];
                                jb.audioSource.Play();
                            }
                            if (jb.audioSource.clip && Math.Abs(jb.audioSource.time - at) > 0.8f)
                                jb.audioSource.time = Mathf.Clamp(at, 0f, jb.audioSource.clip.length);
                        }
                        else if (!playing && jb.audioSource.isPlaying)
                        {
                            jb.audioSource.Stop();
                        }
                    });
                }
                else if (sub == 3) // RadioBehaviour
                {
                    bool playing = r.ReadBoolean();
                    int cidx = r.ReadInt32();
                    float pitch = Number(r, 5f);
                    QueueFx(time, () =>
                    {
                        if (!items.TryGetValue(id, out var x))
                            return;
                        var rd = FindChildComponent<RadioBehaviour>(x, index);
                        var src = rd ? radioAudioField?.GetValue(rd) as AudioSource : null;
                        if (!rd || !src)
                            return;
                        src.pitch = pitch;
                        if (playing && rd.clips != null && cidx >= 0 && cidx < rd.clips.Length && rd.clips[cidx])
                        {
                            if (src.clip != rd.clips[cidx] || !src.isPlaying)
                            {
                                src.clip = rd.clips[cidx];
                                src.Play();
                            }
                        }
                        else if (!playing && src.isPlaying)
                        {
                            src.Stop();
                        }
                    });
                }
                else if (sub == 4) // CosmeticRotationBehaviour
                {
                    bool rotOn = r.ReadBoolean();
                    float spd = Number(r, 50000f);
                    float damp = Number(r, 100f);
                    QueueFx(time, () =>
                    {
                        if (!items.TryGetValue(id, out var x))
                            return;
                        var cr = FindChildComponent<CosmeticRotationBehaviour>(x, index);
                        if (!cr)
                            return;
                        if (!replicaCosmeticRots.TryGetValue(cr, out var st))
                        {
                            st = new ReplicaCosmeticRot();
                            replicaCosmeticRots[cr] = st;
                        }
                        st.shouldRotate = rotOn;
                        st.speedTarget = spd;
                        st.dampening = damp;
                        cr.ShouldRotate = rotOn;
                        cr.RotationSpeedTarget = spd;
                        cr.Dampening = damp;
                    });
                }
                else if (sub == 5) // MetronomeBehaviour
                {
                    bool act = r.ReadBoolean();
                    float tempo = Number(r, 64f);
                    float anim = Number(r, 1e7f);
                    QueueFx(time, () =>
                    {
                        if (!items.TryGetValue(id, out var x))
                            return;
                        var mb = FindChildComponent<MetronomeBehaviour>(x, index);
                        if (!mb)
                            return;
                        if (!replicaMetronomes.TryGetValue(mb, out var st))
                        {
                            st = new ReplicaMetronome();
                            replicaMetronomes[mb] = st;
                        }
                        st.activated = act;
                        st.tempo = tempo;
                        st.animTimer = anim;
                        mb.Activated = act;
                    });
                }
                else if (sub == 6) // DamagableMachineryBehaviour
                {
                    bool dead = r.ReadBoolean();
                    float rx = Number(r, 100f);
                    float ry = Number(r, 100f);
                    QueueFx(time, () =>
                    {
                        if (!items.TryGetValue(id, out var x))
                            return;
                        var dm = FindChildComponent<DamagableMachineryBehaviour>(x, index);
                        if (!dm)
                            return;
                        dm.RandomOffset = new Vector4(rx, ry, 0f, 0f);
                        bool prevApp = applying;
                        applying = true;
                        try
                        {
                            if (dead && !dm.Destroyed)
                            {
                                machinerySetBrokenMethod?.Invoke(dm, new object[] { false });
                            }
                            else if (!dead && dm.Destroyed)
                            {
                                if (machineryHealthField != null && machineryInitHealthField != null)
                                    machineryHealthField.SetValue(dm, machineryInitHealthField.GetValue(dm));
                                machineryActRepairMethod?.Invoke(dm, null);
                            }
                        }
                        finally
                        {
                            applying = prevApp;
                        }
                    });
                }
            }
        }

        IEnumerator AnimateReplicaNeedle(int pid, GameObject go, Vector2 dir, float speed)
        {
            while (go && replicaFlyingNeedles.ContainsKey(pid))
            {
                go.transform.position += (Vector3)(dir * (speed * Time.smoothDeltaTime));
                yield return null;
            }
        }
    }
}

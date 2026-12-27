using System;
using System.IO;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        const byte Sfx = 32, DistantSfx = 33, AudioLoop = 38;
        const int MaxActiveLoops = 48;
        const float LoopSyncInterval = 0.05f;
        const float LoopScanInterval = 0.25f;

        // Flag bits shared by Sfx (32) and AudioLoop (38).
        const byte AudioFlagRolloffMask = 3; // 0 = Logarithmic, 1 = Linear, 2 = Custom
        const byte AudioFlagAmbience = 4;
        const byte AudioFlagBypassEffects = 8;
        const byte AudioFlagBypassListener = 16;
        const byte AudioFlagBypassReverb = 32;
        const byte AudioFlagLoop = 64;
        const byte AudioFlagHasMeta = 128;

        // Kept public-to-Session for Weapons.cs and Effects.cs replay coordination.
        static int inPlayClipOnce, inFirearmShoot, inDistantSound, inAudioReplay;
        static readonly Type canvasType = AccessTools.TypeByName("UnityEngine.Canvas");
        static readonly System.Reflection.FieldInfo globalAudioSourcesField =
            AccessTools.Field(typeof(Global), "audioSources");

        static List<AudioSource> GlobalAudioSources()
        {
            return Global.main ? globalAudioSourcesField?.GetValue(Global.main) as List<AudioSource> : null;
        }

        struct RecentSfx
        {
            public float time;
            public Vector2 pos;
        }

        struct RecentDistant
        {
            public float time;
            public byte kind;
            public Vector2 pos;
        }

        struct AudioMeta
        {
            public string clipKey;
            public float spatialBlend;
            public float minDistance;
            public float maxDistance;
            public float spread;
            public float dopplerLevel;
            public byte flags;

            public bool DiffersFrom(AudioMeta other)
            {
                return !string.Equals(clipKey, other.clipKey, StringComparison.Ordinal) ||
                       flags != other.flags ||
                       Mathf.Abs(spatialBlend - other.spatialBlend) > 0.05f ||
                       Mathf.Abs(minDistance - other.minDistance) > 0.1f ||
                       Mathf.Abs(maxDistance - other.maxDistance) > 0.25f ||
                       Mathf.Abs(spread - other.spread) > 1f ||
                       Mathf.Abs(dopplerLevel - other.dopplerLevel) > 0.05f;
            }
        }

        sealed class HostLoopState
        {
            public int loopId;
            public AudioSource source;
            public AudioMeta lastMeta;
            public float lastVol;
            public float lastPitch;
            public Vector2 lastPos;
            public int lastItemId = -1;
            public int lastPartIndex = -1;
            public bool manualStop;
            public float silentSince = -1f;
            public bool hasSent;
        }

        sealed class GuestLoopState
        {
            public int loopId;
            public GameObject go;
            public AudioSource source;
            public Transform follow;
            public Vector2 localOffset;
            public float basePitch = 1f;
            public bool keepAlive;
            public bool isLoop;
            public bool isAmbience;
        }

        struct PooledSfxSlot
        {
            public AudioSource source;
            public float basePitch;
            public bool isAmbience;
        }

        float sfxDue, audioCacheDue, loopSyncDue, loopScanDue, replicaSilenceDue;
        int sfxBudget, sfxCursor, nextLoopId, recentDistantCursor;
        bool audioIndexLoaded, loopDirty;

        readonly Dictionary<string, RecentSfx> recentSfx =
            new Dictionary<string, RecentSfx>(StringComparer.Ordinal);
        readonly RecentDistant[] recentDistant = new RecentDistant[16];
        readonly float[] guestLocalDistant = new float[16];

        readonly Dictionary<string, AudioClip> audioClipByKey =
            new Dictionary<string, AudioClip>(StringComparer.Ordinal);
        readonly Dictionary<string, AudioClip> audioClipByName =
            new Dictionary<string, AudioClip>(StringComparer.Ordinal);
        readonly Dictionary<AudioClip, string> audioClipToKey =
            new Dictionary<AudioClip, string>();

        readonly PooledSfxSlot[] sfxPool = new PooledSfxSlot[32];
        readonly HashSet<AudioSource> ownedAudioSources = new HashSet<AudioSource>();
        readonly Dictionary<AudioSource, bool> exemptSourceCache = new Dictionary<AudioSource, bool>();

        readonly Dictionary<AudioSource, HostLoopState> hostLoops =
            new Dictionary<AudioSource, HostLoopState>();
        readonly HashSet<AudioSource> activeHostSources = new HashSet<AudioSource>();
        readonly List<AudioSource> loopScratch = new List<AudioSource>();
        readonly Dictionary<int, GuestLoopState> guestLoops = new Dictionary<int, GuestLoopState>();
        readonly Stack<GuestLoopState> freeGuestLoops = new Stack<GuestLoopState>();
        readonly HashSet<GameObject> silencedReplicaRoots = new HashSet<GameObject>();

        // FirearmBehaviour.Shoot exact audio & distant sound are synced authoritatively here (#72/#78);
        // Weapons.cs no longer plays random guest-side shot/launch clips.

        static bool IsAudioOp(byte op) => op == Sfx || op == DistantSfx || op == AudioLoop;

        internal static void BeginAudioReplay() => inAudioReplay++;
        internal static void EndAudioReplay()
        {
            if (inAudioReplay > 0)
                inAudioReplay--;
        }

        void PatchAudio(Harmony patch)
        {
            // Track FirearmBehaviour.Shoot so gunshots bypass the 0.03s same-clip dedupe window (exact shot parity).
            patch.Patch(AccessTools.Method(typeof(FirearmBehaviour), "Shoot"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeginFirearmShoot)),
                        finalizer: new HarmonyMethod(typeof(Session), nameof(EndFirearmShoot)));

            // PhysicalBehaviour.PlayClipOnce(AudioClip, float) covers collisions, bone breaks, dismemberment,
            // melee, drips, wires, struts, and PlayClipOnce(AudioClip) (which forwards to it).
            patch.Patch(AccessTools.Method(typeof(PhysicalBehaviour), "PlayClipOnce",
                                           new[] { typeof(AudioClip), typeof(float) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeforePlayClipOnce)),
                        postfix: new HarmonyMethod(typeof(Session), nameof(OnPlayClipOnce)),
                        finalizer: new HarmonyMethod(typeof(Session), nameof(EndPlayClipOnce)));

            // AudioSource.PlayOneShot(AudioClip) forwards directly to PlayOneShot(AudioClip, 1f).
            patch.Patch(AccessTools.Method(typeof(AudioSource), "PlayOneShot",
                                           new[] { typeof(AudioClip), typeof(float) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeforeAudioPlayOneShot)),
                        postfix: new HarmonyMethod(typeof(Session), nameof(OnAudioPlayOneShot)));

            // AudioSource.PlayDelayed(float) covers ExplosionSoundBehviour.Play and GatlingTurretBehaviour.Update.
            var playDelayed = AccessTools.Method(typeof(AudioSource), "PlayDelayed",
                                                 new[] { typeof(float) });
            if (playDelayed != null)
                patch.Patch(playDelayed,
                            prefix: new HarmonyMethod(typeof(Session), nameof(BeforeAudioPlayDelayed)),
                            postfix: new HarmonyMethod(typeof(Session), nameof(OnAudioPlayDelayed)));

            // Looping/continuous AudioSource playback lifecycle (73 Play callers, 83 Stop callers).
            var playPrefix = new HarmonyMethod(typeof(Session), nameof(BeforeAudioPlay));
            var playPostfix = new HarmonyMethod(typeof(Session), nameof(OnAudioPlay));
            var stopPrefix = new HarmonyMethod(typeof(Session), nameof(BeforeAudioStop));
            var stopPostfix = new HarmonyMethod(typeof(Session), nameof(OnAudioStop));

            TryPatchAudio(patch, AccessTools.Method(typeof(AudioSource), "Play", Type.EmptyTypes),
                          playPrefix, playPostfix);
            TryPatchAudio(patch, AccessTools.Method(typeof(AudioSource), "Play", new[] { typeof(ulong) }),
                          playPrefix, playPostfix);
            TryPatchAudio(patch, AccessTools.Method(typeof(AudioSource), "Play", new[] { typeof(double) }),
                          playPrefix, playPostfix);
            TryPatchAudio(patch, AccessTools.Method(typeof(AudioSource), "PlayScheduled", new[] { typeof(double) }),
                          playPrefix, playPostfix);
            TryPatchAudio(patch, AccessTools.Method(typeof(AudioSource), "UnPause", Type.EmptyTypes),
                          playPrefix, playPostfix);
            TryPatchAudio(patch, AccessTools.Method(typeof(AudioSource), "Stop", Type.EmptyTypes),
                          stopPrefix, stopPostfix);
            TryPatchAudio(patch, AccessTools.Method(typeof(AudioSource), "Pause", Type.EmptyTypes),
                          stopPrefix, stopPostfix);

            patch.Patch(AccessTools.Method(typeof(DistantSoundBehaviour), "Play",
                                           new[] { typeof(DistantSoundBehaviour.SoundType), typeof(Vector2),
                                                   typeof(float) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeginDistantSound)),
                        postfix: new HarmonyMethod(typeof(Session), nameof(OnDistantSound)),
                        finalizer: new HarmonyMethod(typeof(Session), nameof(EndDistantSound)));
        }

        static void TryPatchAudio(Harmony patch, System.Reflection.MethodBase target,
                                  HarmonyMethod prefix, HarmonyMethod postfix)
        {
            if (target != null)
                patch.Patch(target, prefix: prefix, postfix: postfix);
        }

        static void BeginFirearmShoot() => inFirearmShoot++;
        static void EndFirearmShoot() { if (inFirearmShoot > 0) inFirearmShoot--; }

        static bool BeforePlayClipOnce(out bool __state)
        {
            if (IsReplica && inAudioReplay == 0)
            {
                __state = false;
                return false;
            }
            inPlayClipOnce++;
            __state = true;
            return true;
        }

        static void EndPlayClipOnce(bool __state)
        {
            if (__state && inPlayClipOnce > 0)
                inPlayClipOnce--;
        }

        static bool BeforeAudioPlayOneShot(AudioSource __instance)
        {
            if (!IsReplica || inAudioReplay > 0 || inDistantSound > 0)
                return true;
            if (!__instance || Main.ShouldExemptAudioSource(__instance))
                return true;
            return false;
        }

        static bool BeforeAudioPlayDelayed(AudioSource __instance)
        {
            if (!IsReplica || inAudioReplay > 0)
                return true;
            if (!__instance || Main.ShouldExemptAudioSource(__instance))
                return true;
            return false;
        }

        static bool BeforeAudioPlay(AudioSource __instance)
        {
            if (!IsReplica || inAudioReplay > 0)
                return true;
            if (!__instance || Main.ShouldExemptAudioSource(__instance))
                return true;
            return false;
        }

        static bool BeforeAudioStop(AudioSource __instance)
        {
            if (!IsReplica || inAudioReplay > 0)
                return true;
            if (!__instance || Main.ShouldExemptAudioSource(__instance))
                return true;
            return false;
        }

        static void OnAudioPlay(AudioSource __instance)
        {
            if (!Online || !Main.Host || Main.applying || inAudioReplay > 0 || !__instance)
                return;
            if (Main.ShouldExemptAudioSource(__instance))
                return;
            Main.activeHostSources.Add(__instance);
            if (Main.hostLoops.TryGetValue(__instance, out var st))
                st.manualStop = false;
            Main.loopDirty = true;
        }

        static void OnAudioStop(AudioSource __instance)
        {
            if (!Online || !Main.Host || Main.applying || inAudioReplay > 0 || !__instance)
                return;
            if (Main.hostLoops.TryGetValue(__instance, out var st))
            {
                st.manualStop = true;
                Main.loopDirty = true;
            }
            Main.activeHostSources.Remove(__instance);
        }

        static bool BeginDistantSound(DistantSoundBehaviour.SoundType __0, out bool __state)
        {
            if (IsReplica && inAudioReplay == 0 && inDistantSound == 0)
            {
                __state = false;
                return false;
            }
            if (IsReplica && inDistantSound == 0)
            {
                int idx = (int)__0;
                if (idx >= 0 && idx < Main.guestLocalDistant.Length)
                    Main.guestLocalDistant[idx] = Time.unscaledTime;
            }
            inDistantSound++;
            __state = true;
            return true;
        }

        static void EndDistantSound(bool __state)
        {
            if (__state && inDistantSound > 0)
                inDistantSound--;
        }

        bool ShouldExemptAudioSource(AudioSource src)
        {
            if (!src)
                return true;
            if (ownedAudioSources.Contains(src))
                return true;
            if (UISoundBehaviour.Main && src == UISoundBehaviour.Main.AudioSource)
                return true;
            if (storm && src == storm.AudioSource)
                return true;
            if (Global.main)
            {
                if (src == Global.main.CameraAudioSource)
                    return true;
                var group = src.outputAudioMixerGroup;
                if (group != null && (group == Global.main.UserInterface || group == Global.main.Ambience))
                    return true;
            }
            if (exemptSourceCache.TryGetValue(src, out bool cached))
                return cached;
            if (exemptSourceCache.Count > 1024)
                exemptSourceCache.Clear();
            bool exempt = src.gameObject.layer == 5 ||
                          src.GetComponent<UISoundBehaviour>() != null ||
                          (canvasType != null && src.GetComponentInParent(canvasType) != null);
            exemptSourceCache[src] = exempt;
            return exempt;
        }

        static bool IsAmbienceSource(AudioSource src)
        {
            return src && Global.main && Global.main.Ambience != null &&
                   src.outputAudioMixerGroup == Global.main.Ambience;
        }

        static byte PackAudioFlags(AudioSource src, bool includeLoop)
        {
            int rolloff = (int)src.rolloffMode;
            if (rolloff < 0 || rolloff > 2)
                rolloff = 0;
            byte flags = (byte)rolloff;
            if (IsAmbienceSource(src))
                flags |= AudioFlagAmbience;
            if (src.bypassEffects)
                flags |= AudioFlagBypassEffects;
            if (src.bypassListenerEffects)
                flags |= AudioFlagBypassListener;
            if (src.bypassReverbZones)
                flags |= AudioFlagBypassReverb;
            if (includeLoop && src.loop)
                flags |= AudioFlagLoop;
            return flags;
        }

        static void ApplyAudioSettings(AudioSource dst, float spatialBlend, float minDistance,
                                       float maxDistance, float spread, float dopplerLevel, byte flags)
        {
            dst.rolloffMode = (AudioRolloffMode)(flags & AudioFlagRolloffMask);
            dst.spatialBlend = Mathf.Clamp01(spatialBlend);
            float minD = Mathf.Max(0.01f, minDistance);
            float maxD = Mathf.Max(minD + 0.01f, maxDistance);
            dst.minDistance = minD;
            dst.maxDistance = maxD;
            dst.spread = Mathf.Clamp(spread, 0f, 360f);
            dst.dopplerLevel = Mathf.Clamp(dopplerLevel, 0f, 5f);
            dst.bypassEffects = (flags & AudioFlagBypassEffects) != 0;
            dst.bypassListenerEffects = (flags & AudioFlagBypassListener) != 0;
            dst.bypassReverbZones = (flags & AudioFlagBypassReverb) != 0;
            if (Global.main)
            {
                dst.outputAudioMixerGroup = (flags & AudioFlagAmbience) != 0
                                                ? Global.main.Ambience
                                                : Global.main.SoundEffects;
            }
        }

        static bool HasMatchingSettings(AudioSource src, float spatialBlend, float minDistance,
                                        float maxDistance, float spread, float dopplerLevel, byte flags)
        {
            if (!src)
                return false;
            return Mathf.Abs(src.spatialBlend - spatialBlend) <= 0.02f &&
                   Mathf.Abs(src.minDistance - minDistance) <= 0.05f &&
                   Mathf.Abs(src.maxDistance - maxDistance) <= 0.25f &&
                   Mathf.Abs(src.spread - spread) <= 1f &&
                   Mathf.Abs(src.dopplerLevel - dopplerLevel) <= 0.05f &&
                   (int)src.rolloffMode == (flags & AudioFlagRolloffMask) &&
                   src.bypassEffects == ((flags & AudioFlagBypassEffects) != 0) &&
                   src.bypassListenerEffects == ((flags & AudioFlagBypassListener) != 0) &&
                   src.bypassReverbZones == ((flags & AudioFlagBypassReverb) != 0);
        }

        string GetClipKey(AudioClip clip)
        {
            if (!clip)
                return "";
            if (audioClipToKey.TryGetValue(clip, out var key))
                return key;
            string name = clip.name ?? "";
            if (string.IsNullOrEmpty(name))
                return "";
            key = name + "#" + clip.samples + "x" + clip.channels + "@" + clip.frequency;
            if (audioClipToKey.Count > 2048)
                audioClipToKey.Clear();
            audioClipToKey[clip] = key;
            return key;
        }

        static string ClipNameFromKey(string key)
        {
            if (string.IsNullOrEmpty(key))
                return "";
            int idx = key.LastIndexOf('#');
            return idx > 0 ? key.Substring(0, idx) : key;
        }

        void RegisterAudioClip(AudioClip clip)
        {
            if (!clip || string.IsNullOrEmpty(clip.name))
                return;
            string key = GetClipKey(clip);
            if (!string.IsNullOrEmpty(key) && !audioClipByKey.ContainsKey(key))
                audioClipByKey[key] = clip;
            if (!audioClipByName.ContainsKey(clip.name))
                audioClipByName[clip.name] = clip;
        }

        void RegisterClipArray(AudioClip[] clips)
        {
            if (clips == null)
                return;
            for (int i = 0; i < clips.Length; i++)
                RegisterAudioClip(clips[i]);
        }

        void BuildAudioClipIndex()
        {
            audioIndexLoaded = true;
            audioCacheDue = Time.unscaledTime + 0.5f;

            var all = Resources.FindObjectsOfTypeAll<AudioClip>();
            for (int i = 0; i < all.Length; i++)
                RegisterAudioClip(all[i]);

            var props = Resources.FindObjectsOfTypeAll<PhysicalProperties>();
            for (int i = 0; i < props.Length; i++)
            {
                var p = props[i];
                if (!p)
                    continue;
                RegisterClipArray(p.SoftImpact);
                RegisterClipArray(p.HardImpact);
                RegisterClipArray(p.SizzleSounds);
                RegisterClipArray(p.StabSound);
                RegisterAudioClip(p.SlidingLoop);
                RegisterAudioClip(p.RollingLoop);
            }

            if (DistantSoundBehaviour.Instance)
            {
                var d = DistantSoundBehaviour.Instance;
                RegisterClipArray(d.SmallDistantExplosions);
                RegisterClipArray(d.LargeDistantExplosions);
                RegisterClipArray(d.LargerDistantExplosions);
                RegisterClipArray(d.SmallDistantFirearms);
                RegisterClipArray(d.MediumDistantFirearms);
                RegisterClipArray(d.LargeDistantFirearms);
            }

            if (Global.main)
            {
                var g = Global.main;
                RegisterClipArray(g.WoodStrutStressClips);
                RegisterClipArray(g.WoodStutSnapClips);
                RegisterClipArray(g.BulletCrackClips);
                RegisterClipArray(g.OnDriveStartSounds);
                RegisterClipArray(g.OnDriveStopSounds);
            }

            // Catch lazily-loaded Resources/Audio/* clips such as Audio/fire_loop.
            try
            {
                var resClips = Resources.LoadAll<AudioClip>("Audio");
                RegisterClipArray(resClips);
            }
            catch
            {
            }
        }

        AudioClip ResolveAudioClip(string key)
        {
            if (string.IsNullOrEmpty(key))
                return null;
            if (!audioIndexLoaded)
                BuildAudioClipIndex();
            if (audioClipByKey.TryGetValue(key, out var clip) && clip)
                return clip;
            if (Time.unscaledTime >= audioCacheDue)
            {
                BuildAudioClipIndex();
                if (audioClipByKey.TryGetValue(key, out clip) && clip)
                    return clip;
            }
            string fallbackName = ClipNameFromKey(key);
            if (!string.IsNullOrEmpty(fallbackName) &&
                audioClipByName.TryGetValue(fallbackName, out clip) && clip)
                return clip;
            return null;
        }

        bool SfxBudget(string clipKey, Vector2 pos, bool bypassDedupe)
        {
            float now = Time.unscaledTime;
            if (!bypassDedupe &&
                recentSfx.TryGetValue(clipKey, out var prev) &&
                now - prev.time < 0.03f &&
                (pos - prev.pos).sqrMagnitude < 2.25f)
            {
                return false;
            }
            if (now >= sfxDue)
            {
                sfxDue = now + 0.1f;
                sfxBudget = 40;
            }
            if (sfxBudget-- <= 0)
                return false;
            if (recentSfx.Count > 192)
                recentSfx.Clear();
            recentSfx[clipKey] = new RecentSfx { time = now, pos = pos };
            return true;
        }

        static float BasePitch(AudioSource src)
        {
            if (!src)
                return 1f;
            float ts = Time.timeScale;
            float p = ts > 0.01f ? src.pitch / ts : 1f;
            return Mathf.Clamp(p, -3f, 4f);
        }

        bool TryLocateAudioOwner(AudioSource src, out int id, out int index, out Vector2 localOffset)
        {
            id = -1;
            index = -1;
            localOffset = Vector2.zero;
            if (!src)
                return false;
            var phys = src.GetComponentInParent<PhysicalBehaviour>();
            if (phys && TryLocatePart(phys, out id, out index))
            {
                localOffset = phys.transform.InverseTransformPoint(src.transform.position);
                return true;
            }
            return false;
        }

        void EmitSfx(float when, AudioClip clip, AudioSource src, int id, int index, Vector2 pos,
                     float effectiveVolume)
        {
            if (!clip || !src || effectiveVolume <= 0.001f)
                return;
            string clipKey = GetClipKey(clip);
            if (string.IsNullOrEmpty(clipKey) || clipKey.Length > 192)
                return;
            if (!SfxBudget(clipKey, pos, inFirearmShoot > 0))
                return;

            float clampedVol = Mathf.Clamp(effectiveVolume, 0.001f, 4f);
            float pitch = BasePitch(src);
            float spatialBlend = Mathf.Clamp01(src.spatialBlend);
            float minDistance = Mathf.Max(0.01f, src.minDistance);
            float maxDistance = Mathf.Max(minDistance + 0.01f, src.maxDistance);
            float spread = Mathf.Clamp(src.spread, 0f, 360f);
            float doppler = Mathf.Clamp(src.dopplerLevel, 0f, 5f);
            byte flags = PackAudioFlags(src, false);

            Send(Sfx, w =>
                      {
                          w.Write(Finite(when, 1e9f));
                          w.Write(clipKey);
                          w.Write(id);
                          w.Write(index);
                          Point(w, pos);
                          w.Write(clampedVol);
                          w.Write(pitch);
                          w.Write(spatialBlend);
                          w.Write(minDistance);
                          w.Write(maxDistance);
                          w.Write(spread);
                          w.Write(doppler);
                          w.Write(flags);
                      });
        }

        static void OnPlayClipOnce(PhysicalBehaviour __instance, AudioClip __0, float __1, bool __state)
        {
            if (!__state || !Online || !Main.Host || Main.applying || inAudioReplay > 0)
                return;
            if (!__instance || !__0 || __instance.isDisintegrated)
                return;
            var src = __instance.MainAudioSource;
            if (!src || src.mute || src.volume <= 0.001f)
                return;
            float vol = (UserPreferenceManager.Current.ClampVolume ? Mathf.Clamp01(__1) : __1) * src.volume;
            int id = -1, index = -1;
            Main.TryLocatePart(__instance, out id, out index);
            Main.EmitSfx(Time.unscaledTime, __0, src, id, index, __instance.transform.position, vol);
        }

        static void OnAudioPlayOneShot(AudioSource __instance, AudioClip __0, float __1)
        {
            if (!Online || !Main.Host || Main.applying || inAudioReplay > 0)
                return;
            if (inPlayClipOnce > 0 || inDistantSound > 0)
                return;
            if (!__instance || !__0 || string.IsNullOrEmpty(__0.name))
                return;
            if (!__instance.isActiveAndEnabled || __instance.mute || __instance.volume <= 0.001f ||
                __1 <= 0.001f)
                return;
            if (Main.ShouldExemptAudioSource(__instance))
                return;
            if (DistantSoundBehaviour.Instance && __instance == DistantSoundBehaviour.Instance.AudioSource)
                return;

            int id = -1, index = -1;
            var phys = __instance.GetComponent<PhysicalBehaviour>();
            if (phys && phys.MainAudioSource == __instance)
                Main.TryLocatePart(phys, out id, out index);
            float effectiveVol = __instance.volume * __1;
            Main.EmitSfx(Time.unscaledTime, __0, __instance, id, index, __instance.transform.position,
                         effectiveVol);
        }

        static void OnAudioPlayDelayed(AudioSource __instance, float __0)
        {
            if (!Online || !Main.Host || Main.applying || inAudioReplay > 0 || !__instance)
                return;
            if (Main.ShouldExemptAudioSource(__instance))
                return;
            if (__instance.loop)
            {
                Main.activeHostSources.Add(__instance);
                Main.loopDirty = true;
                return;
            }
            if (!__instance.clip || !__instance.isActiveAndEnabled || __instance.mute ||
                __instance.volume <= 0.001f)
                return;
            Main.EmitSfx(Time.unscaledTime + Mathf.Max(0f, __0), __instance.clip, __instance, -1, -1,
                         __instance.transform.position, __instance.volume);
        }

        static void OnDistantSound(DistantSoundBehaviour.SoundType __0, Vector2 __1, float __2, bool __state)
        {
            if (!__state || !Online || !Main.Host || Main.applying || inAudioReplay > 0)
                return;
            // BeginDistantSound already incremented inDistantSound for this call, so > 1 means nested.
            if (inDistantSound > 1 || __0 == DistantSoundBehaviour.SoundType.None)
                return;
            if (!UserPreferenceManager.Current.DistantSoundEffects || __2 <= 0.001f)
                return;
            byte kind = (byte)__0;
            float now = Time.unscaledTime;
            float dedupeWindow = inFirearmShoot > 0 ? 0.015f : 0.04f;
            for (int i = 0; i < Main.recentDistant.Length; i++)
            {
                var r = Main.recentDistant[i];
                if (r.kind == kind && now - r.time < dedupeWindow && (__1 - r.pos).sqrMagnitude < 4f)
                    return;
            }
            Main.recentDistant[Main.recentDistantCursor] = new RecentDistant
            {
                time = now,
                kind = kind,
                pos = __1
            };
            Main.recentDistantCursor = (Main.recentDistantCursor + 1) % Main.recentDistant.Length;
            float vol = Mathf.Clamp01(__2);
            Main.Send(DistantSfx, w =>
                                  {
                                      w.Write(now);
                                      w.Write(kind);
                                      Point(w, __1);
                                      w.Write(vol);
                                  });
        }

        void PlayPooledSfx(AudioClip clip, Vector2 pos, float volume, float pitch, float spatialBlend)
        {
            PlayPooledSfx(clip, pos, volume, pitch, spatialBlend, 5f, 60f, 0f, 0f, 0);
        }

        void PlayPooledSfx(AudioClip clip, Vector2 pos, float volume, float pitch, float spatialBlend,
                           float minDistance, float maxDistance, float spread, float dopplerLevel, byte flags)
        {
            if (!clip)
                return;
            int slot = sfxCursor;
            sfxCursor = (sfxCursor + 1) % sfxPool.Length;
            var entry = sfxPool[slot];
            if (!entry.source)
            {
                var go = new GameObject("PlayLink SFX");
                var created = go.AddComponent<AudioSource>();
                created.playOnAwake = false;
                ownedAudioSources.Add(created);
                entry.source = created;
            }
            var src = entry.source;
            src.transform.position = new Vector3(pos.x, pos.y, 0f);
            ApplyAudioSettings(src, spatialBlend, minDistance, maxDistance, spread, dopplerLevel, flags);
            entry.basePitch = Mathf.Clamp(pitch, -3f, 4f);
            entry.isAmbience = (flags & AudioFlagAmbience) != 0;
            sfxPool[slot] = entry;
            src.pitch = entry.basePitch * Mathf.Max(0f, Time.timeScale);
            src.volume = 1f;
            src.enabled = true;
            BeginAudioReplay();
            try
            {
                src.PlayOneShot(clip, Mathf.Clamp(volume, 0.001f, 4f));
            }
            finally
            {
                EndAudioReplay();
            }
        }

        static AudioMeta BuildMeta(AudioSource src, string clipKey)
        {
            float minD = Mathf.Max(0.01f, src.minDistance);
            return new AudioMeta
            {
                clipKey = clipKey,
                spatialBlend = Mathf.Clamp01(src.spatialBlend),
                minDistance = minD,
                maxDistance = Mathf.Max(minD + 0.01f, src.maxDistance),
                spread = Mathf.Clamp(src.spread, 0f, 360f),
                dopplerLevel = Mathf.Clamp(src.dopplerLevel, 0f, 5f),
                flags = PackAudioFlags(src, true)
            };
        }

        void SendLoopStop(HostLoopState st, byte reason)
        {
            // reason: 0 = stop immediately, 2 = let non-loop clip finish naturally.
            Send(AudioLoop, w =>
                            {
                                w.Write(st.loopId);
                                w.Write(reason);
                            });
        }

        void SendLoopUpdate(HostLoopState st, int itemId, int partIndex, Vector2 pos, float vol, float pitch,
                            AudioMeta meta, bool sendMeta, float clipTime)
        {
            byte flags = meta.flags;
            if (sendMeta)
                flags |= AudioFlagHasMeta;
            Send(AudioLoop, w =>
                            {
                                w.Write(st.loopId);
                                w.Write((byte)1);
                                w.Write(itemId);
                                w.Write(partIndex);
                                Point(w, pos);
                                w.Write(Mathf.Clamp(vol, 0f, 4f));
                                w.Write(Mathf.Clamp(pitch, -3f, 4f));
                                w.Write(flags);
                                if (sendMeta)
                                {
                                    w.Write(meta.clipKey);
                                    w.Write(Mathf.Max(0f, clipTime));
                                    w.Write(meta.spatialBlend);
                                    w.Write(meta.minDistance);
                                    w.Write(meta.maxDistance);
                                    w.Write(meta.spread);
                                    w.Write(meta.dopplerLevel);
                                }
                            }, !sendMeta);
        }

        void DiscoverHostLoops()
        {
            var list = GlobalAudioSources();
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var s = list[i];
                    if (s && s.isPlaying && s.clip && !s.mute && s.volume > 0.005f &&
                        !ShouldExemptAudioSource(s))
                        activeHostSources.Add(s);
                }
            }
            foreach (var pair in items)
            {
                var root = pair.Value.root;
                if (!root)
                    continue;
                var sources = root.GetComponentsInChildren<AudioSource>(false);
                for (int i = 0; i < sources.Length; i++)
                {
                    var s = sources[i];
                    if (s && s.isPlaying && s.clip && !s.mute && s.volume > 0.005f &&
                        !ShouldExemptAudioSource(s))
                        activeHostSources.Add(s);
                }
            }
        }

        void TickAudio()
        {
            if (!Online || !started || !InMap)
                return;
            if (Host)
            {
                TickHostLoops();
                return;
            }
            TickGuestAudio();
        }

        void TickHostLoops()
        {
            float now = Time.unscaledTime;
            if (now >= loopScanDue)
            {
                loopScanDue = now + LoopScanInterval;
                DiscoverHostLoops();
            }
            if (!loopDirty && now < loopSyncDue)
                return;
            loopDirty = false;
            loopSyncDue = now + LoopSyncInterval;

            // Ensure every active candidate source has a HostLoopState entry (up to MaxActiveLoops).
            if (activeHostSources.Count > 0)
            {
                loopScratch.Clear();
                foreach (var src in activeHostSources)
                    loopScratch.Add(src);
                for (int i = 0; i < loopScratch.Count; i++)
                {
                    var src = loopScratch[i];
                    if (!src || !src.isActiveAndEnabled || !src.clip || src.mute ||
                        ShouldExemptAudioSource(src))
                    {
                        activeHostSources.Remove(src);
                        continue;
                    }
                    if (!src.isPlaying)
                        continue;
                    if (hostLoops.ContainsKey(src))
                        continue;
                    if (src.volume <= 0.005f)
                        continue;
                    if (hostLoops.Count >= MaxActiveLoops)
                        break;
                    hostLoops[src] = new HostLoopState
                    {
                        loopId = ++nextLoopId,
                        source = src
                    };
                }
            }

            if (hostLoops.Count == 0)
                return;

            loopScratch.Clear();
            foreach (var src in hostLoops.Keys)
                loopScratch.Add(src);

            for (int i = 0; i < loopScratch.Count; i++)
            {
                var src = loopScratch[i];
                var st = hostLoops[src];
                if (!src)
                {
                    if (st.hasSent)
                        SendLoopStop(st, (byte)(st.lastMeta.flags != 0 && (st.lastMeta.flags & AudioFlagLoop) == 0 && !st.manualStop ? 2 : 0));
                    hostLoops.Remove(src);
                    activeHostSources.Remove(src);
                    continue;
                }

                bool playing = src.isPlaying && src.isActiveAndEnabled && src.clip && !src.mute;
                float vol = playing ? src.volume : 0f;
                if (playing && vol <= 0.002f)
                {
                    if (st.silentSince < 0f)
                        st.silentSince = now;
                    if (now - st.silentSince > 0.25f)
                        playing = false;
                }
                else
                {
                    st.silentSince = -1f;
                }

                if (!playing)
                {
                    if (st.hasSent)
                    {
                        bool naturalEnd = !st.manualStop && src.isActiveAndEnabled && !src.mute &&
                                          (st.lastMeta.flags & AudioFlagLoop) == 0;
                        SendLoopStop(st, (byte)(naturalEnd ? 2 : 0));
                    }
                    hostLoops.Remove(src);
                    activeHostSources.Remove(src);
                    continue;
                }

                string clipKey = GetClipKey(src.clip);
                if (string.IsNullOrEmpty(clipKey) || clipKey.Length > 192)
                    continue;

                var meta = BuildMeta(src, clipKey);
                float pitch = BasePitch(src);
                int itemId = -1, partIndex = -1;
                Vector2 pos;
                if (TryLocateAudioOwner(src, out itemId, out partIndex, out var localOffset))
                    pos = localOffset;
                else
                    pos = src.transform.position;

                bool sendMeta = !st.hasSent || meta.DiffersFrom(st.lastMeta);
                bool ownerChanged = itemId != st.lastItemId || partIndex != st.lastPartIndex;
                bool moved = (itemId < 0 ? (pos - st.lastPos).sqrMagnitude > 0.25f
                                         : (pos - st.lastPos).sqrMagnitude > 0.04f);
                bool changed = sendMeta || ownerChanged || moved ||
                               Mathf.Abs(vol - st.lastVol) > 0.015f ||
                               Mathf.Abs(pitch - st.lastPitch) > 0.015f;
                if (!changed)
                    continue;

                float clipTime = sendMeta && src.clip && src.loop && src.clip.length > 0.1f &&
                                 src.clip.loadState == AudioDataLoadState.Loaded &&
                                 src.clip.loadType == AudioClipLoadType.DecompressOnLoad
                                     ? Mathf.Clamp(src.time, 0f, src.clip.length - 0.05f)
                                     : 0f;
                SendLoopUpdate(st, itemId, partIndex, pos, vol, pitch, meta, sendMeta, clipTime);
                st.hasSent = true;
                st.lastMeta = meta;
                st.lastVol = vol;
                st.lastPitch = pitch;
                st.lastPos = pos;
                st.lastItemId = itemId;
                st.lastPartIndex = partIndex;
            }
        }

        void SilenceAudioSourceOnReplica(AudioSource src)
        {
            if (!src || !src.isPlaying || ShouldExemptAudioSource(src))
                return;
            BeginAudioReplay();
            try
            {
                src.Stop();
            }
            finally
            {
                EndAudioReplay();
            }
        }

        void TickGuestAudio()
        {
            float ts = Mathf.Max(0f, Time.timeScale);

            // Keep pooled SFX pitch synced with slow-mo / pause.
            for (int i = 0; i < sfxPool.Length; i++)
            {
                var slot = sfxPool[i];
                if (slot.source && slot.source.isPlaying)
                    slot.source.pitch = slot.basePitch * ts;
            }

            // Update active guest loop transforms and pitch, recycle finished one-shot loops.
            if (guestLoops.Count > 0)
            {
                List<int> recycle = null;
                foreach (var pair in guestLoops)
                {
                    var gl = pair.Value;
                    if (!gl.source)
                    {
                        (recycle ?? (recycle = new List<int>())).Add(pair.Key);
                        continue;
                    }
                    if (gl.follow)
                    {
                        Vector3 p = gl.follow.TransformPoint(gl.localOffset);
                        gl.go.transform.position = new Vector3(p.x, p.y, 0f);
                    }
                    gl.source.pitch = gl.basePitch * ts;
                    if (!gl.keepAlive && !gl.source.isPlaying)
                        (recycle ?? (recycle = new List<int>())).Add(pair.Key);
                }
                if (recycle != null)
                {
                    for (int i = 0; i < recycle.Count; i++)
                        ReleaseGuestLoop(recycle[i], false);
                }
            }

            // Stop playOnAwake or native-started sources on newly tracked items and periodic sweep.
            foreach (var pair in items)
            {
                var root = pair.Value.root;
                if (!root || silencedReplicaRoots.Contains(root))
                    continue;
                silencedReplicaRoots.Add(root);
                var sources = root.GetComponentsInChildren<AudioSource>(true);
                for (int i = 0; i < sources.Length; i++)
                    SilenceAudioSourceOnReplica(sources[i]);
            }

            if (Time.unscaledTime >= replicaSilenceDue)
            {
                replicaSilenceDue = Time.unscaledTime + LoopScanInterval;
                var list = GlobalAudioSources();
                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                        SilenceAudioSourceOnReplica(list[i]);
                }
                foreach (var pair in items)
                {
                    var root = pair.Value.root;
                    if (!root)
                        continue;
                    var sources = root.GetComponentsInChildren<AudioSource>(false);
                    for (int i = 0; i < sources.Length; i++)
                        SilenceAudioSourceOnReplica(sources[i]);
                }
            }
        }

        GuestLoopState AcquireGuestLoop(int loopId)
        {
            if (guestLoops.TryGetValue(loopId, out var existing) && existing.source)
                return existing;
            GuestLoopState gl = null;
            while (freeGuestLoops.Count > 0 && gl == null)
            {
                var cand = freeGuestLoops.Pop();
                if (cand != null && cand.source)
                    gl = cand;
            }
            if (gl == null)
            {
                var go = new GameObject("PlayLink Loop");
                var src = go.AddComponent<AudioSource>();
                src.playOnAwake = false;
                ownedAudioSources.Add(src);
                gl = new GuestLoopState { go = go, source = src };
            }
            gl.loopId = loopId;
            gl.go.SetActive(true);
            gl.follow = null;
            gl.localOffset = Vector2.zero;
            gl.keepAlive = true;
            guestLoops[loopId] = gl;
            return gl;
        }

        void ReleaseGuestLoop(int loopId, bool stopNow)
        {
            if (!guestLoops.TryGetValue(loopId, out var gl))
                return;
            guestLoops.Remove(loopId);
            if (!gl.source)
                return;
            if (stopNow)
            {
                BeginAudioReplay();
                try
                {
                    gl.source.Stop();
                }
                finally
                {
                    EndAudioReplay();
                }
            }
            gl.follow = null;
            gl.source.clip = null;
            gl.keepAlive = false;
            gl.go.SetActive(false);
            freeGuestLoops.Push(gl);
        }

        void ReadAudio(byte op, BinaryReader r)
        {
            if (op == AudioLoop)
            {
                int loopId = r.ReadInt32();
                byte state = r.ReadByte();
                if (state == 0 || state == 2)
                {
                    if (state == 2 && guestLoops.TryGetValue(loopId, out var gl) && gl.source && !gl.isLoop)
                        gl.keepAlive = false;
                    else
                        ReleaseGuestLoop(loopId, true);
                    return;
                }
                int itemId = r.ReadInt32();
                int partIndex = r.ReadInt32();
                Vector2 pos = Point(r);
                float volume = Number(r, 4f);
                float pitch = Number(r, 4f);
                byte flags = r.ReadByte();
                bool hasMeta = (flags & AudioFlagHasMeta) != 0;
                string clipKey = null;
                float spatialBlend = 1f, minD = 1f, maxD = 30f, spread = 0f, doppler = 0f;
                if (hasMeta)
                {
                    clipKey = r.ReadString();
                    if (clipKey.Length > 192)
                        throw new IOException();
                    Number(r, 3600f); // clipTime (kept in wire format; loops start cleanly at 0 on Unity 2020 FMOD)
                    spatialBlend = Number(r, 1.01f);
                    minD = Number(r, 10000f);
                    maxD = Number(r, 10000f);
                    spread = Number(r, 360f);
                    doppler = Number(r, 5f);
                }
                if (!hasMeta && !guestLoops.ContainsKey(loopId))
                    return;
                var loop = AcquireGuestLoop(loopId);
                loop.follow = null;
                if (itemId >= 0 && items.TryGetValue(itemId, out var x) && partIndex >= 0 &&
                    partIndex < x.parts.Length && x.parts[partIndex])
                {
                    loop.follow = x.parts[partIndex].transform;
                    loop.localOffset = pos;
                    Vector3 wp = loop.follow.TransformPoint(pos);
                    loop.go.transform.position = new Vector3(wp.x, wp.y, 0f);
                }
                else
                {
                    loop.go.transform.position = new Vector3(pos.x, pos.y, 0f);
                }
                loop.basePitch = Mathf.Clamp(pitch, -3f, 4f);
                loop.isLoop = (flags & AudioFlagLoop) != 0;
                loop.isAmbience = (flags & AudioFlagAmbience) != 0;
                loop.keepAlive = loop.isLoop;
                var src = loop.source;
                src.volume = Mathf.Clamp(volume, 0f, 4f);
                src.pitch = loop.basePitch * Mathf.Max(0f, Time.timeScale);
                src.loop = loop.isLoop;
                src.enabled = true;
                if (hasMeta)
                {
                    ApplyAudioSettings(src, spatialBlend, minD, maxD, spread, doppler, flags);
                    var clip = ResolveAudioClip(clipKey);
                    if (!clip)
                    {
                        ReleaseGuestLoop(loopId, true);
                        return;
                    }
                    bool clipChanged = src.clip != clip;
                    if (clipChanged || !src.isPlaying)
                    {
                        BeginAudioReplay();
                        try
                        {
                            if (clipChanged)
                            {
                                if (src.isPlaying)
                                    src.Stop();
                                src.clip = clip;
                            }
                            src.Play();
                        }
                        finally
                        {
                            EndAudioReplay();
                        }
                    }
                }
                return;
            }

            float time = Number(r, 1e9f);
            if (op == Sfx)
            {
                string clipKey = r.ReadString();
                if (clipKey.Length > 192)
                    throw new IOException();
                int id = r.ReadInt32(), index = r.ReadInt32();
                var pos = Point(r);
                float volume = Number(r, 4f);
                float pitch = Number(r, 4f);
                float spatialBlend = Number(r, 1.01f);
                float minDistance = Number(r, 10000f);
                float maxDistance = Number(r, 10000f);
                float spread = Number(r, 360f);
                float doppler = Number(r, 5f);
                byte flags = r.ReadByte();

                QueueFx(time, () =>
                              {
                                  var clip = ResolveAudioClip(clipKey);
                                  if (!clip)
                                      return;
                                  if (id >= 0 && items.TryGetValue(id, out var x) && index >= 0 &&
                                      index < x.parts.Length)
                                  {
                                      var phys = x.parts[index];
                                      if (phys && !phys.isDisintegrated && phys.MainAudioSource &&
                                          !phys.MainAudioSource.mute &&
                                          HasMatchingSettings(phys.MainAudioSource, spatialBlend,
                                                              minDistance, maxDistance, spread, doppler, flags) &&
                                          Mathf.Abs(BasePitch(phys.MainAudioSource) - pitch) <= 0.08f &&
                                          phys.MainAudioSource.volume > 0.001f)
                                      {
                                          float localScale = volume / phys.MainAudioSource.volume;
                                          if (localScale <= 1f || !UserPreferenceManager.Current.ClampVolume)
                                          {
                                              BeginAudioReplay();
                                              try
                                              {
                                                  phys.PlayClipOnce(clip, localScale);
                                              }
                                              finally
                                              {
                                                  EndAudioReplay();
                                              }
                                              return;
                                          }
                                      }
                                  }
                                  PlayPooledSfx(clip, pos, volume, pitch, spatialBlend,
                                                minDistance, maxDistance, spread, doppler, flags);
                              });
            }
            else if (op == DistantSfx)
            {
                byte kind = r.ReadByte();
                var point = Point(r);
                float volume = Number(r, 2f);
                QueueFx(time, () =>
                              {
                                  if (!UserPreferenceManager.Current.DistantSoundEffects ||
                                      !DistantSoundBehaviour.Instance)
                                      return;
                                  if (kind == 0 || kind > (byte)DistantSoundBehaviour.SoundType.LargeFirearm)
                                      return;
                                  if (kind < guestLocalDistant.Length &&
                                      Time.unscaledTime - guestLocalDistant[kind] < 0.25f)
                                      return;
                                  inDistantSound++;
                                  try
                                  {
                                      DistantSoundBehaviour.Instance.Play(
                                          (DistantSoundBehaviour.SoundType)kind, point, volume);
                                  }
                                  finally
                                  {
                                      inDistantSound--;
                                  }
                              });
            }
        }

        void ClearAudio()
        {
            for (int i = 0; i < sfxPool.Length; i++)
            {
                if (sfxPool[i].source)
                {
                    ownedAudioSources.Remove(sfxPool[i].source);
                    Destroy(sfxPool[i].source.gameObject);
                }
                sfxPool[i] = default(PooledSfxSlot);
            }
            foreach (var gl in guestLoops.Values)
            {
                if (gl.go)
                    Destroy(gl.go);
            }
            guestLoops.Clear();
            while (freeGuestLoops.Count > 0)
            {
                var gl = freeGuestLoops.Pop();
                if (gl != null && gl.go)
                    Destroy(gl.go);
            }
            ownedAudioSources.Clear();
            exemptSourceCache.Clear();
            hostLoops.Clear();
            activeHostSources.Clear();
            loopScratch.Clear();
            silencedReplicaRoots.Clear();
            sfxCursor = sfxBudget = nextLoopId = recentDistantCursor = 0;
            sfxDue = audioCacheDue = loopSyncDue = loopScanDue = replicaSilenceDue = 0f;
            audioIndexLoaded = loopDirty = false;
            inPlayClipOnce = inFirearmShoot = inDistantSound = inAudioReplay = 0;
            recentSfx.Clear();
            audioClipByKey.Clear();
            audioClipByName.Clear();
            audioClipToKey.Clear();
            Array.Clear(recentDistant, 0, recentDistant.Length);
            Array.Clear(guestLocalDistant, 0, guestLocalDistant.Length);
        }
    }
}

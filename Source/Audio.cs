using System;
using System.IO;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        const byte Sfx = 32, DistantSfx = 33;

        static int inPlayClipOnce, inFirearmShoot, inDistantSound;
        static readonly Type canvasType = AccessTools.TypeByName("UnityEngine.Canvas");

        struct RecentSfx
        {
            public float time;
            public Vector2 pos;
        }

        float sfxDue, audioCacheDue;
        int sfxBudget, sfxCursor;
        readonly Dictionary<string, RecentSfx> recentSfx =
            new Dictionary<string, RecentSfx>(StringComparer.Ordinal);
        readonly float[] recentDistant = new float[16];
        readonly float[] guestLocalDistant = new float[16];
        readonly Dictionary<string, AudioClip> audioClipCache =
            new Dictionary<string, AudioClip>(StringComparer.Ordinal);
        readonly AudioSource[] sfxPool = new AudioSource[16];

        static bool IsAudioOp(byte op) => op == Sfx || op == DistantSfx;

        void PatchAudio(Harmony patch)
        {
            // Guard FirearmBehaviour.Shoot so Shot (8) does not double-send Sfx / DistantSfx.
            patch.Patch(AccessTools.Method(typeof(FirearmBehaviour), "Shoot"),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeginFirearmShoot)),
                        finalizer: new HarmonyMethod(typeof(Session), nameof(EndFirearmShoot)));

            // PhysicalBehaviour.PlayClipOnce(AudioClip, float) covers collisions, bone breaks, dismemberment,
            // melee, drips, and PlayClipOnce(AudioClip) (which forwards to it).
            patch.Patch(AccessTools.Method(typeof(PhysicalBehaviour), "PlayClipOnce",
                                           new[] { typeof(AudioClip), typeof(float) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeginPlayClipOnce)),
                        postfix: new HarmonyMethod(typeof(Session), nameof(OnPlayClipOnce)),
                        finalizer: new HarmonyMethod(typeof(Session), nameof(EndPlayClipOnce)));

            // AudioSource.PlayOneShot(AudioClip) forwards directly to PlayOneShot(AudioClip, 1f) in Unity's
            // AudioModule, so patching the 2-arg overload captures both overloads without double-firing.
            patch.Patch(AccessTools.Method(typeof(AudioSource), "PlayOneShot",
                                           new[] { typeof(AudioClip), typeof(float) }),
                        postfix: new HarmonyMethod(typeof(Session), nameof(OnAudioPlayOneShot)));

            patch.Patch(AccessTools.Method(typeof(DistantSoundBehaviour), "Play",
                                           new[] { typeof(DistantSoundBehaviour.SoundType), typeof(Vector2),
                                                   typeof(float) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeginDistantSound)),
                        postfix: new HarmonyMethod(typeof(Session), nameof(OnDistantSound)),
                        finalizer: new HarmonyMethod(typeof(Session), nameof(EndDistantSound)));
        }

        static void BeginFirearmShoot() => inFirearmShoot++;
        static void EndFirearmShoot() { if (inFirearmShoot > 0) inFirearmShoot--; }

        static void BeginPlayClipOnce() => inPlayClipOnce++;
        static void EndPlayClipOnce() { if (inPlayClipOnce > 0) inPlayClipOnce--; }

        static void BeginDistantSound(DistantSoundBehaviour.SoundType __0)
        {
            if (IsReplica && inDistantSound == 0)
            {
                int idx = (int)__0;
                if (idx >= 0 && idx < Main.guestLocalDistant.Length)
                    Main.guestLocalDistant[idx] = Time.unscaledTime;
            }
            inDistantSound++;
        }

        static void EndDistantSound() { if (inDistantSound > 0) inDistantSound--; }

        bool SfxBudget(string clipName, Vector2 pos)
        {
            float now = Time.unscaledTime;
            if (recentSfx.TryGetValue(clipName, out var prev) &&
                now - prev.time < 0.035f &&
                (pos - prev.pos).sqrMagnitude < 2.25f)
            {
                return false;
            }
            if (now >= sfxDue)
            {
                sfxDue = now + 0.1f;
                sfxBudget = 28;
            }
            if (sfxBudget-- <= 0)
                return false;
            if (recentSfx.Count > 128)
                recentSfx.Clear();
            recentSfx[clipName] = new RecentSfx { time = now, pos = pos };
            return true;
        }

        static float BasePitch(AudioSource src)
        {
            if (!src)
                return 1f;
            float ts = Time.timeScale;
            float p = ts > 0.01f ? src.pitch / ts : src.pitch;
            return Mathf.Clamp(p, 0.25f, 3f);
        }

        void EmitSfx(string clipName, int id, int index, Vector2 pos, float volume, float pitch,
                     float spatialBlend)
        {
            if (string.IsNullOrEmpty(clipName) || clipName.Length > 160)
                return;
            if (volume <= 0.001f)
                return;
            if (!SfxBudget(clipName, pos))
                return;
            float clampedVol = Mathf.Clamp(volume, 0.001f, 2f);
            float clampedPitch = Mathf.Clamp(pitch, 0.25f, 3f);
            float clampedSpatial = Mathf.Clamp01(spatialBlend);
            Send(Sfx, w =>
                      {
                          w.Write(Time.unscaledTime);
                          w.Write(clipName);
                          w.Write(id);
                          w.Write(index);
                          Point(w, pos);
                          w.Write(clampedVol);
                          w.Write(clampedPitch);
                          w.Write(clampedSpatial);
                      });
        }

        static void OnPlayClipOnce(PhysicalBehaviour __instance, AudioClip __0, float __1)
        {
            if (!Online || !Main.Host || Main.applying || inFirearmShoot > 0 || !__instance || !__0)
                return;
            if (__instance.isDisintegrated)
                return;
            var src = __instance.MainAudioSource;
            if (!src || src.mute)
                return;
            float vol = UserPreferenceManager.Current.ClampVolume ? Mathf.Clamp01(__1) : __1;
            int id = -1, index = -1;
            Main.TryLocatePart(__instance, out id, out index);
            Main.EmitSfx(__0.name, id, index, __instance.transform.position, vol, BasePitch(src),
                         src.spatialBlend);
        }

        static void OnAudioPlayOneShot(AudioSource __instance, AudioClip __0, float __1)
        {
            if (!Online || !Main.Host || Main.applying)
                return;
            if (inPlayClipOnce > 0 || inFirearmShoot > 0 || inDistantSound > 0)
                return;
            if (!__instance || !__0 || string.IsNullOrEmpty(__0.name))
                return;
            if (!__instance.isActiveAndEnabled || __instance.mute || __instance.volume <= 0.001f ||
                __1 <= 0.001f)
                return;
            if ((UISoundBehaviour.Main && __instance == UISoundBehaviour.Main.AudioSource) ||
                (canvasType != null && __instance.GetComponentInParent(canvasType)) ||
                __instance.GetComponent<UISoundBehaviour>())
                return;
            if (Main.storm && __instance == Main.storm.AudioSource)
                return;
            if (DistantSoundBehaviour.Instance && __instance == DistantSoundBehaviour.Instance.AudioSource)
                return;

            int id = -1, index = -1;
            var phys = __instance.GetComponent<PhysicalBehaviour>();
            if (phys && phys.MainAudioSource == __instance)
                Main.TryLocatePart(phys, out id, out index);
            float effectiveVol = __instance.volume * __1;
            Main.EmitSfx(__0.name, id, index, __instance.transform.position, effectiveVol,
                         BasePitch(__instance), __instance.spatialBlend);
        }

        static void OnDistantSound(DistantSoundBehaviour.SoundType __0, Vector2 __1, float __2)
        {
            if (!Online || !Main.Host || Main.applying || inFirearmShoot > 0)
                return;
            // BeginDistantSound already incremented inDistantSound for this call, so > 1 means nested/re-entrant.
            if (inDistantSound > 1 || __0 == DistantSoundBehaviour.SoundType.None)
                return;
            if (!UserPreferenceManager.Current.DistantSoundEffects || __2 <= 0.001f)
                return;
            byte kind = (byte)__0;
            float now = Time.unscaledTime;
            if (kind < Main.recentDistant.Length && now - Main.recentDistant[kind] < 0.04f)
                return;
            if (kind < Main.recentDistant.Length)
                Main.recentDistant[kind] = now;
            float vol = Mathf.Clamp01(__2);
            Main.Send(DistantSfx, w =>
                                  {
                                      w.Write(now);
                                      w.Write(kind);
                                      Point(w, __1);
                                      w.Write(vol);
                                  });
        }

        AudioClip ResolveAudioClip(string name)
        {
            if (string.IsNullOrEmpty(name))
                return null;
            if (audioClipCache.TryGetValue(name, out var clip) && clip)
                return clip;
            if (Time.unscaledTime < audioCacheDue)
                return null;
            audioCacheDue = Time.unscaledTime + 2f;
            var all = Resources.FindObjectsOfTypeAll<AudioClip>();
            for (int i = 0; i < all.Length; i++)
            {
                var c = all[i];
                if (c && !string.IsNullOrEmpty(c.name) && !audioClipCache.ContainsKey(c.name))
                    audioClipCache[c.name] = c;
            }
            return audioClipCache.TryGetValue(name, out clip) && clip ? clip : null;
        }

        void PlayPooledSfx(AudioClip clip, Vector2 pos, float volume, float pitch, float spatialBlend)
        {
            if (!clip)
                return;
            int slot = sfxCursor;
            sfxCursor = (sfxCursor + 1) % sfxPool.Length;
            var src = sfxPool[slot];
            if (!src)
            {
                var go = new GameObject("PlayLink SFX");
                src = go.AddComponent<AudioSource>();
                src.minDistance = 5f;
                src.maxDistance = 60f;
                src.rolloffMode = AudioRolloffMode.Logarithmic;
                src.dopplerLevel = 0f;
                go.AddComponent<AudioSourceTimeScaleBehaviour>();
                sfxPool[slot] = src;
            }
            src.transform.position = new Vector3(pos.x, pos.y, 0f);
            src.spatialBlend = Mathf.Clamp01(spatialBlend);
            src.pitch = Mathf.Clamp(pitch, 0.25f, 3f) * Mathf.Max(0.05f, Time.timeScale);
            src.volume = 1f;
            src.enabled = true;
            src.PlayOneShot(clip, Mathf.Clamp(volume, 0.001f, 2f));
        }

        void ReadAudio(byte op, BinaryReader r)
        {
            float time = Number(r, 1e9f);
            if (op == Sfx)
            {
                string clipName = r.ReadString();
                if (clipName.Length > 160)
                    throw new IOException();
                int id = r.ReadInt32(), index = r.ReadInt32();
                var pos = Point(r);
                float volume = Number(r, 4f);
                float pitch = Number(r, 4f);
                float spatialBlend = Number(r, 1.01f);
                QueueFx(time, () =>
                              {
                                  var clip = ResolveAudioClip(clipName);
                                  if (!clip)
                                      return;
                                  if (id >= 0 && items.TryGetValue(id, out var x) && index >= 0 &&
                                      index < x.parts.Length)
                                  {
                                      var phys = x.parts[index];
                                      if (phys && !phys.isDisintegrated && phys.MainAudioSource)
                                      {
                                          applying = true;
                                          try
                                          {
                                              phys.PlayClipOnce(clip, volume);
                                          }
                                          finally
                                          {
                                              applying = false;
                                          }
                                          return;
                                      }
                                  }
                                  PlayPooledSfx(clip, pos, volume, pitch, spatialBlend);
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
                                  // Skip if a local explosion prefab already triggered this distant sound moments ago.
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
                if (sfxPool[i])
                    Destroy(sfxPool[i].gameObject);
                sfxPool[i] = null;
            }
            sfxCursor = sfxBudget = 0;
            sfxDue = audioCacheDue = 0f;
            recentSfx.Clear();
            audioClipCache.Clear();
            Array.Clear(recentDistant, 0, recentDistant.Length);
            Array.Clear(guestLocalDistant, 0, guestLocalDistant.Length);
        }
    }
}

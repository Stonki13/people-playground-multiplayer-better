using System;
using System.IO;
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
        readonly Dictionary<int, GameObject> missiles = new Dictionary<int, GameObject>();
        readonly Dictionary<FirearmBehaviour,
                            UnityEngine.Events.UnityAction<BallisticsEmitter.CallbackParams>> hits =
            new Dictionary<FirearmBehaviour,
                           UnityEngine.Events.UnityAction<BallisticsEmitter.CallbackParams>>();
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
                    UnityEngine.Events.UnityAction<BallisticsEmitter.CallbackParams> hit = p =>
                    {
                        if (!Host || !started || !gun)
                            return;
                        impacts++;
                        Send(Impact, w =>
                                     {
                                         w.Write(Time.unscaledTime);
                                         Point(w, gun.BarrelPosition);
                                         Point(w, p.Position);
                                     });
                    };
                    gun.BallisticsEmitter.BulletEntryEvent.AddListener(hit);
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
                        gun.BallisticsEmitter.BulletEntryEvent.RemoveListener(hit);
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
                w.Write(pair.Value.transform.eulerAngles.z);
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
        void Weapon(byte op, BinaryReader r)
        {
            if (op == Impact)
            {
                impacts++;
                float stamp = Number(r, 1e9f);
                var from = Point(r);
                var to = Point(r);
                QueueFx(stamp, () =>
                               {
                                   var line = NewLine("Impact");
                                   line.startColor = new Color(1, .74f, .25f);
                                   line.endColor = new Color(1, .55f, .13f, .3f);
                                   line.widthMultiplier = .025f;
                                   line.positionCount = 2;
                                   line.SetPosition(0, from);
                                   line.SetPosition(1, to);
                                   Destroy(line.gameObject, .055f);
                               });
                return;
            }
            float firedAt = op == Shot ? Number(r, 1e9f) : 0;
            if (!items.TryGetValue(r.ReadInt32(), out var x))
                return;
            int i = r.ReadInt32();
            if (op == Damage)
            {
                var limb = x.limbs[i];
                int count = r.ReadByte();
                if (!limb || !limb.SkinMaterialHandler)
                    return;
                var skin = limb.SkinMaterialHandler;
                if (count > skin.damagePoints.Length)
                    throw new IOException();
                skin.currentDamagePointCount = count;
                for (int j = 0; j < count; j++)
                {
                    skin.damagePoints[j] = new Vector4(Number(r), Number(r), Number(r), Number(r));
                    if (skin.damagePointTimeStamps != null && j < skin.damagePointTimeStamps.Length)
                        skin.damagePointTimeStamps[j] = Time.time;
                }
                skin.Sync();
                return;
            }
            if (op == Shot)
            {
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
                            var audio = AccessTools.Field(typeof(FirearmBehaviour), "audioSource")
                                            .GetValue(gun) as AudioSource;
                            if (!gun.Muted && gun.ShotSounds?.Length > 0)
                            {
                                var sound =
                                    gun.ShotSounds[UnityEngine.Random.Range(0, gun.ShotSounds.Length)];
                                if (sound && audio && audio.isActiveAndEnabled)
                                    audio.PlayOneShot(sound);
                                else if (sound)
                                    AudioSource.PlayClipAtPoint(sound, p, gun.ShotVolume);
                            }
                            var flash = AccessTools.Field(typeof(FirearmBehaviour), "flash")
                                            .GetValue(gun) as ParticleSystem;
                            if (flash)
                            {
                                flash.transform.position = p;
                                flash.transform.right = d;
                                flash.Play();
                            }
                            else if (gun.MuzzleFlashEffectOverride)
                                Instantiate(gun.MuzzleFlashEffectOverride, (Vector3)p, gun.transform.rotation)
                                    .transform.right = d;
                        });
                return;
            }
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
            var sound = launcher.launchSound ? launcher.launchSound : launcher.LaunchClips?.FirstOrDefault();
            if (sound && !launcher.Muted)
                AudioSource.PlayClipAtPoint(sound, pos);
        }
        float woundsDue;
        void WatchWounds()
        {
            if (Time.unscaledTime < woundsDue)
                return;
            woundsDue = Time.unscaledTime + .25f;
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
                if (state == x.damage[i])
                    continue;
                x.damage[i] = state;
                Send(Damage, w =>
                             {
                                 w.Write(key);
                                 w.Write(i);
                                 w.Write((byte)count);
                                 for (int j = 0; j < count; j++)
                                 {
                                     var v = skin.damagePoints[j];
                                     w.Write(v.x);
                                     w.Write(v.y);
                                     w.Write(v.z);
                                     w.Write(v.w);
                                 }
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

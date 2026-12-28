using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        static Dictionary<string, Sprite> spriteByNameCache;
        static float spriteCacheDue;

        const byte CarSkinIndex = 254;
        const byte SkinKindCarTex = 0;
        const byte SkinKindNewCar = 1;
        const byte SkinKindRandom = 2;

        static readonly MethodInfo rctSetSpritesMethod =
            AccessTools.Method(typeof(RandomCarTextureBehaviour), "SetSpritesToIndex");
        static readonly FieldInfo rncSpritesDictField =
            AccessTools.Field(typeof(RandomNewCarSpriteBehaviour), "sprites");
        static readonly FieldInfo glowPhysField =
            AccessTools.Field(typeof(GlowingHotMetalBehaviour), "physicalBehaviour");
        static readonly FieldInfo glowRendererField =
            AccessTools.Field(typeof(GlowingHotMetalBehaviour), "renderer");
        static readonly FieldInfo glowBlockField =
            AccessTools.Field(typeof(GlowingHotMetalBehaviour), "propertyBlock");

        static bool tempShaderPropsReady;
        static int mainTexPropId, progressPropId, charredPropId;
        static MaterialPropertyBlock tempGlowBlock;

        static void EnsureTempShaderProps()
        {
            if (tempShaderPropsReady)
                return;
            tempShaderPropsReady = true;
            mainTexPropId = ShaderProperties.Get("_MainTex");
            progressPropId = ShaderProperties.Get("_Progress");
            charredPropId = ShaderProperties.Get("_Charred");
        }

        static bool MatchCarSprites(in RandomCarTextureBehaviour.CarSprites cs, string name, out Sprite hit)
        {
            if (cs.Body && cs.Body.name == name) { hit = cs.Body; return true; }
            if (cs.Background && cs.Background.name == name) { hit = cs.Background; return true; }
            if (cs.Bonnet && cs.Bonnet.name == name) { hit = cs.Bonnet; return true; }
            if (cs.Boot && cs.Boot.name == name) { hit = cs.Boot; return true; }
            if (cs.FrontDoor && cs.FrontDoor.name == name) { hit = cs.FrontDoor; return true; }
            if (cs.BackDoor && cs.BackDoor.name == name) { hit = cs.BackDoor; return true; }
            hit = null;
            return false;
        }

        static Sprite ResolveSpriteByName(SpriteRenderer s, string name)
        {
            if (string.IsNullOrEmpty(name))
                return null;
            if (s)
            {
                if (s.sprite && s.sprite.name == name)
                    return s.sprite;
                var rsb = s.GetComponent<RandomSpriteBehaviour>();
                if (rsb && rsb.sprites != null)
                    for (int i = 0; i < rsb.sprites.Length; i++)
                        if (rsb.sprites[i] && rsb.sprites[i].name == name)
                            return rsb.sprites[i];
                var rsc = s.GetComponent<RandomSpriteChildBehaviour>();
                if (rsc && rsc.Sprites != null)
                    for (int i = 0; i < rsc.Sprites.Length; i++)
                        if (rsc.Sprites[i] && rsc.Sprites[i].name == name)
                            return rsc.Sprites[i];
                var rct = s.GetComponentInParent<RandomCarTextureBehaviour>();
                if (rct && rct.Textures != null)
                {
                    if (rct.chosenIndex >= 0 && rct.chosenIndex < rct.Textures.Length)
                    {
                        if (MatchCarSprites(in rct.Textures[rct.chosenIndex], name, out var chosenHit))
                            return chosenHit;
                    }
                    for (int i = 0; i < rct.Textures.Length; i++)
                    {
                        if (MatchCarSprites(in rct.Textures[i], name, out var hit))
                            return hit;
                    }
                }
                var rnc = s.GetComponentInParent<RandomNewCarSpriteBehaviour>();
                if (rnc && rncSpritesDictField != null)
                {
                    var dict = rncSpritesDictField.GetValue(rnc) as IDictionary;
                    if (dict != null)
                    {
                        foreach (DictionaryEntry entry in dict)
                        {
                            var sp = entry.Value as Sprite;
                            if (sp && sp.name == name)
                                return sp;
                        }
                    }
                }
            }
            if (spriteByNameCache != null && spriteByNameCache.TryGetValue(name, out var cached) && cached)
                return cached;
            if (Time.unscaledTime >= spriteCacheDue)
            {
                spriteCacheDue = Time.unscaledTime + 1f;
                if (spriteByNameCache == null)
                    spriteByNameCache = new Dictionary<string, Sprite>(StringComparer.Ordinal);
                var all = Resources.FindObjectsOfTypeAll<Sprite>();
                for (int i = 0; i < all.Length; i++)
                {
                    var sp = all[i];
                    if (sp && !string.IsNullOrEmpty(sp.name) && !spriteByNameCache.ContainsKey(sp.name))
                        spriteByNameCache[sp.name] = sp;
                }
                if (spriteByNameCache.TryGetValue(name, out cached) && cached)
                    return cached;
            }
            return null;
        }

        sealed class ItemVisualCache
        {
            public GameObject root;
            public RandomCarTextureBehaviour[] carTextures;
            public int[] lastCarTexIdx;
            public bool[] carTexSent;
            public bool[] hasSyncedCarTex;
            public int[] syncedCarTexIdx;

            public RandomNewCarSpriteBehaviour[] newCarSprites;
            public int[] lastNewCarIdx;
            public bool[] newCarSent;
            public bool[] hasSyncedNewCar;
            public int[] syncedNewCarIdx;

            public RandomSpriteBehaviour[] randomSprites;
            public int[] lastRandIdx;
            public bool[] randSent;
            public bool[] hasSyncedRand;
            public int[] syncedRandIdx;

            public GlowingHotMetalBehaviour[] hotMetals;
            public VertexColourBasedOnTemperatureBehaviour[] tempVertexColours;
            public bool hasAnySkin;
            public bool hasAnyTemp;
        }

        readonly Dictionary<int, ItemVisualCache> itemVisualCaches = new Dictionary<int, ItemVisualCache>();
        float nextVisualPrune;

        ItemVisualCache GetVisualCache(int id, Item item)
        {
            if (!item.root)
                return null;
            if (itemVisualCaches.TryGetValue(id, out var cache) && cache.root == item.root)
                return cache;
            var carTextures = item.root.GetComponentsInChildren<RandomCarTextureBehaviour>(true);
            var newCarSprites = item.root.GetComponentsInChildren<RandomNewCarSpriteBehaviour>(true);
            var randomSprites = item.root.GetComponentsInChildren<RandomSpriteBehaviour>(true);
            var hotMetals = item.root.GetComponentsInChildren<GlowingHotMetalBehaviour>(true);
            var tempVertexColours = item.root.GetComponentsInChildren<VertexColourBasedOnTemperatureBehaviour>(true);

            int carLen = Math.Min(carTextures.Length, 255);
            int newLen = Math.Min(newCarSprites.Length, 255);
            int rndLen = Math.Min(randomSprites.Length, 255);
            if (carLen < carTextures.Length) Array.Resize(ref carTextures, carLen);
            if (newLen < newCarSprites.Length) Array.Resize(ref newCarSprites, newLen);
            if (rndLen < randomSprites.Length) Array.Resize(ref randomSprites, rndLen);

            cache = new ItemVisualCache
            {
                root = item.root,
                carTextures = carTextures,
                lastCarTexIdx = new int[carLen],
                carTexSent = new bool[carLen],
                hasSyncedCarTex = new bool[carLen],
                syncedCarTexIdx = new int[carLen],

                newCarSprites = newCarSprites,
                lastNewCarIdx = new int[newLen],
                newCarSent = new bool[newLen],
                hasSyncedNewCar = new bool[newLen],
                syncedNewCarIdx = new int[newLen],

                randomSprites = randomSprites,
                lastRandIdx = new int[rndLen],
                randSent = new bool[rndLen],
                hasSyncedRand = new bool[rndLen],
                syncedRandIdx = new int[rndLen],

                hotMetals = hotMetals,
                tempVertexColours = tempVertexColours,
                hasAnySkin = carLen > 0 || newLen > 0 || rndLen > 0,
                hasAnyTemp = hotMetals.Length > 0 || tempVertexColours.Length > 0
            };
            itemVisualCaches[id] = cache;
            return cache;
        }

        void PruneVisualCaches()
        {
            if (Time.unscaledTime < nextVisualPrune)
                return;
            nextVisualPrune = Time.unscaledTime + 2f;
            if (itemVisualCaches.Count == 0)
                return;
            List<int> stale = null;
            foreach (var pair in itemVisualCaches)
            {
                if (!items.TryGetValue(pair.Key, out var it) || !it.root || pair.Value.root != it.root)
                {
                    if (stale == null) stale = new List<int>();
                    stale.Add(pair.Key);
                }
            }
            if (stale != null)
                for (int i = 0; i < stale.Count; i++)
                    itemVisualCaches.Remove(stale[i]);
        }

        void ResetItemVisuals()
        {
            itemVisualCaches.Clear();
            spriteByNameCache = null;
            spriteCacheDue = 0f;
            nextVisualPrune = 0f;
            tempGlowBlock = null;
        }

        static void WriteCarSkinEntry(BinaryWriter w, int id, byte kind, byte compIdx, int value)
        {
            w.Write(id);
            w.Write(CarSkinIndex);
            w.Write(kind);
            w.Write(compIdx);
            w.Write(value);
        }

        void SendCarSkins(MemoryStream stream, BinaryWriter w, bool broadcast)
        {
            foreach (var pair in items)
            {
                var cache = GetVisualCache(pair.Key, pair.Value);
                if (cache == null || !cache.hasAnySkin)
                    continue;
                int id = pair.Key;
                for (int i = 0; i < cache.carTextures.Length; i++)
                {
                    var rct = cache.carTextures[i];
                    if (!rct || rct.Textures == null || rct.Textures.Length == 0)
                        continue;
                    int val = rct.chosenIndex;
                    if (val == int.MinValue)
                        continue;
                    if (cache.carTexSent[i] && cache.lastCarTexIdx[i] == val)
                        continue;
                    if (broadcast && stream.Length > 48000)
                    {
                        link.Send(stream.ToArray());
                        stream.SetLength(0);
                        w.Write(Appearance);
                    }
                    cache.carTexSent[i] = true;
                    cache.lastCarTexIdx[i] = val;
                    WriteCarSkinEntry(w, id, SkinKindCarTex, (byte)i, val);
                }
                for (int i = 0; i < cache.newCarSprites.Length; i++)
                {
                    var rnc = cache.newCarSprites[i];
                    if (!rnc || rnc.Sprites == null || rnc.Sprites.Length == 0)
                        continue;
                    int val = rnc.CurrentIndex;
                    if (val < 0)
                        continue;
                    if (cache.newCarSent[i] && cache.lastNewCarIdx[i] == val)
                        continue;
                    if (broadcast && stream.Length > 48000)
                    {
                        link.Send(stream.ToArray());
                        stream.SetLength(0);
                        w.Write(Appearance);
                    }
                    cache.newCarSent[i] = true;
                    cache.lastNewCarIdx[i] = val;
                    WriteCarSkinEntry(w, id, SkinKindNewCar, (byte)i, val);
                }
                for (int i = 0; i < cache.randomSprites.Length; i++)
                {
                    var rsb = cache.randomSprites[i];
                    if (!rsb || rsb.sprites == null || rsb.sprites.Length == 0)
                        continue;
                    int val = rsb.chosenIndex;
                    if (val == int.MinValue)
                        continue;
                    if (cache.randSent[i] && cache.lastRandIdx[i] == val)
                        continue;
                    if (broadcast && stream.Length > 48000)
                    {
                        link.Send(stream.ToArray());
                        stream.SetLength(0);
                        w.Write(Appearance);
                    }
                    cache.randSent[i] = true;
                    cache.lastRandIdx[i] = val;
                    WriteCarSkinEntry(w, id, SkinKindRandom, (byte)i, val);
                }
            }
        }

        void SendAllCarSkinsTo(int peerId)
        {
            if (!Host || peerId <= 0 || link == null)
                return;
            using (var stream = new MemoryStream())
            using (var w = new BinaryWriter(stream))
            {
                w.Write(Appearance);
                foreach (var pair in items)
                {
                    var cache = GetVisualCache(pair.Key, pair.Value);
                    if (cache == null || !cache.hasAnySkin)
                        continue;
                    int id = pair.Key;
                    for (int i = 0; i < cache.carTextures.Length; i++)
                    {
                        var rct = cache.carTextures[i];
                        if (!rct || rct.Textures == null || rct.Textures.Length == 0 || rct.chosenIndex == int.MinValue)
                            continue;
                        if (stream.Length > 48000)
                        {
                            link.SendTo(peerId, stream.ToArray(), false);
                            stream.SetLength(0);
                            w.Write(Appearance);
                        }
                        WriteCarSkinEntry(w, id, SkinKindCarTex, (byte)i, rct.chosenIndex);
                    }
                    for (int i = 0; i < cache.newCarSprites.Length; i++)
                    {
                        var rnc = cache.newCarSprites[i];
                        if (!rnc || rnc.Sprites == null || rnc.Sprites.Length == 0 || rnc.CurrentIndex < 0)
                            continue;
                        if (stream.Length > 48000)
                        {
                            link.SendTo(peerId, stream.ToArray(), false);
                            stream.SetLength(0);
                            w.Write(Appearance);
                        }
                        WriteCarSkinEntry(w, id, SkinKindNewCar, (byte)i, rnc.CurrentIndex);
                    }
                    for (int i = 0; i < cache.randomSprites.Length; i++)
                    {
                        var rsb = cache.randomSprites[i];
                        if (!rsb || rsb.sprites == null || rsb.sprites.Length == 0 || rsb.chosenIndex == int.MinValue)
                            continue;
                        if (stream.Length > 48000)
                        {
                            link.SendTo(peerId, stream.ToArray(), false);
                            stream.SetLength(0);
                            w.Write(Appearance);
                        }
                        WriteCarSkinEntry(w, id, SkinKindRandom, (byte)i, rsb.chosenIndex);
                    }
                }
                if (stream.Length > 1)
                    link.SendTo(peerId, stream.ToArray(), false);
            }
        }

        static void ApplyCarTextureIndex(RandomCarTextureBehaviour rct, int val)
        {
            if (!rct || rct.Textures == null || rct.Textures.Length == 0)
                return;
            int len = rct.Textures.Length;
            int idx = ((val % len) + len) % len;
            rct.chosenIndex = idx;
            rctSetSpritesMethod?.Invoke(rct, null);
        }

        static void ApplyNewCarSpriteIndex(RandomNewCarSpriteBehaviour rnc, int val)
        {
            if (!rnc || rnc.Sprites == null || rnc.Sprites.Length == 0)
                return;
            int len = rnc.Sprites.Length;
            int idx = ((val % len) + len) % len;
            rnc.Set(idx);
        }

        static void ApplyRandomSpriteIndex(RandomSpriteBehaviour rsb, int val)
        {
            if (!rsb || rsb.sprites == null || rsb.sprites.Length == 0)
                return;
            int len = rsb.sprites.Length;
            int idx = ((val % len) + len) % len;
            rsb.chosenIndex = idx;
            rsb.SetSpriteToIndex();
        }

        void ReadCarSkinEntry(BinaryReader r, int id)
        {
            byte kind = r.ReadByte();
            byte compIdx = r.ReadByte();
            int val = r.ReadInt32();
            if (!items.TryGetValue(id, out var item) || !item.root)
                return;
            var cache = GetVisualCache(id, item);
            if (cache == null)
                return;
            if (kind == SkinKindCarTex && compIdx < cache.carTextures.Length)
            {
                cache.hasSyncedCarTex[compIdx] = true;
                cache.syncedCarTexIdx[compIdx] = val;
                ApplyCarTextureIndex(cache.carTextures[compIdx], val);
            }
            else if (kind == SkinKindNewCar && compIdx < cache.newCarSprites.Length)
            {
                cache.hasSyncedNewCar[compIdx] = true;
                cache.syncedNewCarIdx[compIdx] = val;
                ApplyNewCarSpriteIndex(cache.newCarSprites[compIdx], val);
            }
            else if (kind == SkinKindRandom && compIdx < cache.randomSprites.Length)
            {
                cache.hasSyncedRand[compIdx] = true;
                cache.syncedRandIdx[compIdx] = val;
                ApplyRandomSpriteIndex(cache.randomSprites[compIdx], val);
            }
        }

        void ApplyCarSkinsAndTempVisuals(int id, Item item)
        {
            var cache = GetVisualCache(id, item);
            if (cache == null)
                return;
            if (cache.hasAnySkin)
            {
                for (int i = 0; i < cache.carTextures.Length; i++)
                {
                    if (!cache.hasSyncedCarTex[i])
                        continue;
                    var rct = cache.carTextures[i];
                    if (!rct || rct.Textures == null || rct.Textures.Length == 0)
                        continue;
                    int len = rct.Textures.Length;
                    int idx = ((cache.syncedCarTexIdx[i] % len) + len) % len;
                    if (rct.chosenIndex != idx)
                        ApplyCarTextureIndex(rct, idx);
                }
                for (int i = 0; i < cache.newCarSprites.Length; i++)
                {
                    if (!cache.hasSyncedNewCar[i])
                        continue;
                    var rnc = cache.newCarSprites[i];
                    if (!rnc || rnc.Sprites == null || rnc.Sprites.Length == 0)
                        continue;
                    int len = rnc.Sprites.Length;
                    int idx = ((cache.syncedNewCarIdx[i] % len) + len) % len;
                    if (rnc.CurrentIndex != idx)
                        ApplyNewCarSpriteIndex(rnc, idx);
                }
                for (int i = 0; i < cache.randomSprites.Length; i++)
                {
                    if (!cache.hasSyncedRand[i])
                        continue;
                    var rsb = cache.randomSprites[i];
                    if (!rsb || rsb.sprites == null || rsb.sprites.Length == 0)
                        continue;
                    int len = rsb.sprites.Length;
                    int idx = ((cache.syncedRandIdx[i] % len) + len) % len;
                    if (rsb.chosenIndex != idx)
                        ApplyRandomSpriteIndex(rsb, idx);
                }
            }
            if (cache.hasAnyTemp)
            {
                EnsureTempShaderProps();
                for (int i = 0; i < cache.hotMetals.Length; i++)
                {
                    var g = cache.hotMetals[i];
                    if (!g || !g.enabled)
                        continue;
                    var phys = glowPhysField != null ? glowPhysField.GetValue(g) as PhysicalBehaviour : null;
                    if (!phys)
                        phys = g.GetComponent<PhysicalBehaviour>();
                    var sr = glowRendererField != null ? glowRendererField.GetValue(g) as SpriteRenderer : null;
                    if (!sr)
                        sr = g.GetComponent<SpriteRenderer>();
                    if (!phys || !sr || !sr.sprite)
                        continue;
                    var block = glowBlockField != null ? glowBlockField.GetValue(g) as MaterialPropertyBlock : null;
                    if (block == null)
                    {
                        if (tempGlowBlock == null)
                            tempGlowBlock = new MaterialPropertyBlock();
                        block = tempGlowBlock;
                    }
                    sr.GetPropertyBlock(block);
                    if (!sr.sprite.packed)
                        block.SetTexture(mainTexPropId, sr.sprite.texture);
                    float upper = g.UpperTemperatureBound > 0.0001f ? g.UpperTemperatureBound : 1000f;
                    float progress = Mathf.Clamp01(phys.Temperature / upper);
                    block.SetFloat(progressPropId, progress * progress);
                    if (g.ShouldChar)
                        block.SetFloat(charredPropId, phys.BurnProgress);
                    sr.SetPropertyBlock(block);
                    if (item.views != null)
                    {
                        for (int v = 0; v < item.views.Length; v++)
                        {
                            var vw = item.views[v];
                            if (vw.renderer == sr && vw.mirror && vw.mirror.enabled)
                                vw.mirror.SetPropertyBlock(block);
                        }
                    }
                }
                for (int i = 0; i < cache.tempVertexColours.Length; i++)
                {
                    var vc = cache.tempVertexColours[i];
                    if (!vc || !vc.enabled || !vc.PhysicalBehaviour || !vc.SpriteRenderer || vc.Gradient == null)
                        continue;
                    if (Mathf.Abs(vc.TemperatureRange.y - vc.TemperatureRange.x) < 0.0001f)
                        continue;
                    float t = Utils.MapRange(vc.TemperatureRange.x, vc.TemperatureRange.y, 0f, 1f,
                                             vc.PhysicalBehaviour.Temperature);
                    Color col = vc.Gradient.Evaluate(t);
                    if (vc.SpriteRenderer.color != col)
                        vc.SpriteRenderer.color = col;
                }
            }
        }

        // Use the prefab hierarchy as the shared index. Runtime selection outlines, particles
        // and workshop overlays must never change which sprite a packet addresses.
        sealed class View
        {
            public SpriteRenderer renderer;
            public SpriteRenderer mirror;
            public Sprite prefabSprite;
            public Sprite sprite;
            public string spriteName;
            public Color tint;
            public int layer, order;
            public byte flags;
            public bool ready;
            public bool dirty;
            public bool Changed()
            {
                var s = renderer;
                if (!s)
                {
                    if (ready && (flags & 1) != 0)
                    {
                        flags = (byte)(flags & ~1);
                        return true;
                    }
                    return false;
                }
                var curSprite = s.sprite;
                bool hasCustomSprite = curSprite && curSprite != prefabSprite;
                byte f = (byte)((s.enabled && s.gameObject.activeInHierarchy ? 1 : 0) | (s.flipX ? 2 : 0) |
                                (s.flipY ? 4 : 0) | (hasCustomSprite ? 8 : 0));
                if (ready && flags == f && sprite == curSprite && tint == s.color && layer == s.sortingLayerID &&
                    order == s.sortingOrder)
                    return false;
                flags = f;
                sprite = curSprite;
                spriteName = hasCustomSprite ? curSprite.name : null;
                tint = s.color;
                layer = s.sortingLayerID;
                order = s.sortingOrder;
                ready = true;
                return true;
            }
            public void Draw(Transform root)
            {
                if (!dirty && !(mirror && mirror.enabled))
                    return;
                dirty = false;
                var s = renderer;
                if (!ready || !s || !root)
                    return;
                bool visible = (flags & 1) != 0;
                // Do not activate inactive scripts on a replica just to show a lamp or indicator.
                if (visible && !s.gameObject.activeInHierarchy && root.gameObject.activeInHierarchy)
                {
                    if (!mirror)
                    {
                        mirror = new GameObject("PlayLink indicator").AddComponent<SpriteRenderer>();
                        mirror.transform.SetParent(root, false);
                        mirror.sharedMaterial = s.sharedMaterial;
                        mirror.gameObject.layer = s.gameObject.layer;
                    }
                    mirror.sprite = s.sprite;
                    mirror.transform.SetPositionAndRotation(s.transform.position, s.transform.rotation);
                    var a = s.transform.lossyScale;
                    var b = root.lossyScale;
                    mirror.transform.localScale =
                        new Vector3(b.x != 0 ? a.x / b.x : 1, b.y != 0 ? a.y / b.y : 1, 1);
                    s = mirror;
                }
                else if (mirror)
                    mirror.enabled = false;
                if (s.enabled != visible)
                    s.enabled = visible;
                if (!visible)
                    return;
                if ((flags & 8) != 0 && !string.IsNullOrEmpty(spriteName))
                {
                    if (!s.sprite || s.sprite.name != spriteName)
                    {
                        var resolved = ResolveSpriteByName(renderer, spriteName);
                        if (resolved)
                        {
                            s.sprite = resolved;
                            if (mirror && s != mirror)
                                mirror.sprite = resolved;
                        }
                    }
                }
                if (s.color != tint)
                    s.color = tint;
                if (s.sortingLayerID != layer)
                    s.sortingLayerID = layer;
                if (s.sortingOrder != order)
                    s.sortingOrder = order;
                if (s.flipX != ((flags & 2) != 0))
                    s.flipX = (flags & 2) != 0;
                if (s.flipY != ((flags & 4) != 0))
                    s.flipY = (flags & 4) != 0;
            }
        }
        static View[] Views(Item x)
        {
            var prefabGo = x.prefab ? x.prefab : (x.asset ? x.asset.Prefab : null);
            if (!prefabGo)
                return new View[0];
            var prefab = prefabGo.transform;
            return prefab.GetComponentsInChildren<SpriteRenderer>(true)
                .Take(128)
                .Select(s =>
                        {
                            var t = x.root.transform;
                            if (s.transform != prefab)
                            {
                                var path = new System.Collections.Generic.Stack<int>();
                                for (var p = s.transform; p && p != prefab; p = p.parent)
                                    path.Push(p.GetSiblingIndex());
                                while (path.Count > 0)
                                {
                                    int i = path.Pop();
                                    if (i >= t.childCount)
                                        return new View();
                                    t = t.GetChild(i);
                                }
                                if (t.name != s.name)
                                    return new View();
                            }
                            return new View { renderer = t.GetComponent<SpriteRenderer>(),
                                              prefabSprite = s.sprite };
                        })
                .ToArray();
        }
        const byte Appearance = 23;
        float nextView;
        void SendViews()
        {
            if (Time.unscaledTime < nextView)
                return;
            nextView = Time.unscaledTime + .08f;
            PruneVisualCaches();
            using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
            {
                w.Write(Appearance);
                foreach (var pair in items)
                {
                    var views = pair.Value.views;
                    for (int i = 0; i < views.Length; i++)
                    {
                        if (stream.Length > 48000)
                        {
                            link.Send(stream.ToArray());
                            stream.SetLength(0);
                            w.Write(Appearance);
                        }
                        var v = views[i];
                        if (!v.Changed())
                            continue;
                        w.Write(pair.Key);
                        w.Write((byte)i);
                        w.Write(v.flags);
                        w.Write(v.layer);
                        w.Write((short)v.order);
                        w.Write(v.tint.r);
                        w.Write(v.tint.g);
                        w.Write(v.tint.b);
                        w.Write(v.tint.a);
                        if ((v.flags & 8) != 0)
                            w.Write(v.spriteName ?? "");
                    }
                }
                SendCarSkins(stream, w, true);
                if (stream.Length > 1)
                    link.Send(stream.ToArray());
            }
        }
        void ReadViews(BinaryReader r)
        {
            while (r.BaseStream.Position < r.BaseStream.Length)
            {
                int id = r.ReadInt32(), index = r.ReadByte();
                if (index == CarSkinIndex)
                {
                    ReadCarSkinEntry(r, id);
                    continue;
                }
                byte flags = r.ReadByte();
                int layer = r.ReadInt32(), order = r.ReadInt16();
                var color = new Color(Number(r), Number(r), Number(r), Number(r));
                string spName = (flags & 8) != 0 ? r.ReadString() : null;
                if (!items.TryGetValue(id, out var item) || index >= item.views.Length)
                    continue;
                var v = item.views[index];
                v.ready = true;
                v.dirty = true;
                v.flags = flags;
                v.tint = color;
                v.layer = SortingLayer.IsValid(layer) ? layer : 0;
                v.order = order;
                v.spriteName = spName;
            }
        }
        void DrawViews()
        {
            PruneVisualCaches();
            foreach (var pair in items)
            {
                var item = pair.Value;
                if (!item.root)
                    continue;
                var views = item.views;
                for (int i = 0; i < views.Length; i++)
                {
                    var v = views[i];
                    if (v.dirty || (v.mirror && v.mirror.enabled))
                        v.Draw(item.root.transform);
                }
                var cache = GetVisualCache(pair.Key, item);
                if (cache != null && (cache.hasAnySkin || cache.hasAnyTemp))
                    ApplyCarSkinsAndTempVisuals(pair.Key, item);
            }
        }
    }
}

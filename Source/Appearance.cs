using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        static Dictionary<string, Sprite> spriteByNameCache;
        static float spriteCacheDue;

        static Sprite ResolveSpriteByName(SpriteRenderer s, string name)
        {
            if (string.IsNullOrEmpty(name))
                return null;
            if (s)
            {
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
            public bool Changed()
            {
                var s = renderer;
                if (!s)
                    return false;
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
            var prefab = x.asset.Prefab.transform;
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
            using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
            {
                w.Write(Appearance);
                foreach (var pair in items)
                {
                    var views = pair.Value.views;
                    for (int i = 0; i < views.Length; i++)
                    {
                        if (stream.Length > 48000)
                            break;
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
                if (stream.Length > 1)
                    link.Send(stream.ToArray());
            }
        }
        void ReadViews(BinaryReader r)
        {
            while (r.BaseStream.Position < r.BaseStream.Length)
            {
                int id = r.ReadInt32(), index = r.ReadByte();
                byte flags = r.ReadByte();
                int layer = r.ReadInt32(), order = r.ReadInt16();
                var color = new Color(Number(r), Number(r), Number(r), Number(r));
                string spName = (flags & 8) != 0 ? r.ReadString() : null;
                if (!items.TryGetValue(id, out var item) || index >= item.views.Length)
                    continue;
                var v = item.views[index];
                v.ready = true;
                v.flags = flags;
                v.tint = color;
                v.layer = SortingLayer.IsValid(layer) ? layer : 0;
                v.order = order;
                v.spriteName = spName;
            }
        }
        void DrawViews()
        {
            foreach (var item in items.Values)
                if (item.root)
                    foreach (var v in item.views)
                        v.Draw(item.root.transform);
        }
    }
}

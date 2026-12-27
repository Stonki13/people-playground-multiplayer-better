using System;
using System.IO;
using System.Linq;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        // Use the prefab hierarchy as the shared index. Runtime selection outlines, particles
        // and workshop overlays must never change which sprite a packet addresses.
        sealed class View
        {
            public SpriteRenderer renderer;
            public SpriteRenderer mirror;
            public Color tint;
            public int layer, order;
            public byte flags;
            public bool ready;
            public bool Changed()
            {
                var s = renderer;
                if (!s)
                    return false;
                byte f = (byte)((s.enabled && s.gameObject.activeInHierarchy ? 1 : 0) | (s.flipX ? 2 : 0) |
                                (s.flipY ? 4 : 0));
                if (ready && flags == f && tint == s.color && layer == s.sortingLayerID &&
                    order == s.sortingOrder)
                    return false;
                flags = f;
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
                            return new View { renderer = t.GetComponent<SpriteRenderer>() };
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
                if (!items.TryGetValue(id, out var item) || index >= item.views.Length)
                    continue;
                var v = item.views[index];
                v.ready = true;
                v.flags = flags;
                v.tint = color;
                v.layer = SortingLayer.IsValid(layer) ? layer : 0;
                v.order = order;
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

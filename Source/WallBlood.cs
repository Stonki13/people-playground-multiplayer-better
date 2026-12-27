using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using HarmonyLib;
using UnityEngine;

namespace PlayLink
{
    public sealed partial class Session
    {
        // Opcode 40: authoritative wall, floor, ceiling, and surface blood/blast decal sync.
        // Replaces the broken 2.7.1-2.9.0 decal hooks in Effects.cs, which indexed dynamically-added
        // DecalControllerBehaviour instances (0 exist at map load; PPG walls/floors are static
        // PhysicalBehaviour objects that call AddComponent<DecalControllerBehaviour>() on first hit).
        const byte WallBloodFx = 40;

        const byte WallTargetItem = 0;
        const byte WallTargetMapSurface = 1;
        const byte WallTargetMapController = 2;
        const byte WallTargetLegacyRenderer = 3;

        struct WallBloodSeedState
        {
            public bool seeded;
            public UnityEngine.Random.State prevState;
            public int seed;
            public int prevCount;
        }

        struct PendingWallDecal
        {
            public float hostTime;
            public float recvTime;
            public Action apply;
        }

        MapLoaderBehaviour wbMapLoader;
        Transform wbMapRoot;
        string wbMapId;

        PhysicalBehaviour[] wbMapSurfaces;
        readonly Dictionary<PhysicalBehaviour, int> wbMapSurfaceIndex =
            new Dictionary<PhysicalBehaviour, int>();

        DecalControllerBehaviour[] wbMapControllers;
        readonly Dictionary<DecalControllerBehaviour, int> wbMapControllerIndex =
            new Dictionary<DecalControllerBehaviour, int>();

#pragma warning disable 612
        DecalRenderer[] wbLegacyRenderers;
        readonly Dictionary<DecalRenderer, int> wbLegacyRendererIndex =
            new Dictionary<DecalRenderer, int>();
#pragma warning restore 612

        readonly Dictionary<string, DecalDescriptor> wbDescriptorCache =
            new Dictionary<string, DecalDescriptor>(StringComparer.Ordinal);
        readonly Dictionary<long, float> wbRecentDecals = new Dictionary<long, float>();
        readonly Queue<PendingWallDecal> wbPending = new Queue<PendingWallDecal>();

        float wbBudgetDue, wbDescriptorScanDue;
        int wbBudget, wbSeedCounter;

        static bool IsWallBloodOp(byte op) => op == WallBloodFx;

        void PatchWallBlood(Harmony patch)
        {
            patch.Patch(AccessTools.Method(typeof(PhysicalBehaviour), "Decal",
                                           new[] { typeof(DecalInstruction) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BlockReplicaWallBloodPhysicalDecal)));
            patch.Patch(AccessTools.Method(typeof(DecalControllerBehaviour), "Decal",
                                           new[] { typeof(DecalInstruction) }),
                        prefix: new HarmonyMethod(typeof(Session), nameof(BeforeWallBloodDecalController)),
                        postfix: new HarmonyMethod(typeof(Session), nameof(AfterWallBloodDecalController)));
#pragma warning disable 612
            var legacyMethod = AccessTools.Method(typeof(DecalRenderer), "Decal",
                                                  new[] { typeof(DecalInstruction) });
            if (legacyMethod != null)
            {
                patch.Patch(legacyMethod,
                            prefix: new HarmonyMethod(typeof(Session), nameof(BeforeLegacyWallBloodRenderer)),
                            postfix: new HarmonyMethod(typeof(Session), nameof(AfterLegacyWallBloodRenderer)));
            }
#pragma warning restore 612
        }

        void ResetWallBlood()
        {
            wbMapLoader = null;
            wbMapRoot = null;
            wbMapId = null;
            wbMapSurfaces = null;
            wbMapSurfaceIndex.Clear();
            wbMapControllers = null;
            wbMapControllerIndex.Clear();
#pragma warning disable 612
            wbLegacyRenderers = null;
            wbLegacyRendererIndex.Clear();
#pragma warning restore 612
            wbDescriptorCache.Clear();
            wbRecentDecals.Clear();
            wbPending.Clear();
            wbBudgetDue = 0f;
            wbDescriptorScanDue = 0f;
            wbBudget = 0;
            wbSeedCounter = 0;
        }

        void TickWallBlood()
        {
            if (!Guest || !started || !InMap)
                return;
            float now = Time.unscaledTime;
            while (wbPending.Count > 0)
            {
                var nextItem = wbPending.Peek();
                bool clockReady = playback.Started && nextItem.hostTime <= playback.Head + 0.005f;
                bool expired = now - nextItem.recvTime >= 0.25f;
                if (!clockReady && !expired)
                    break;
                wbPending.Dequeue();
                try
                {
                    nextItem.apply();
                }
                catch (Exception e)
                {
                    Logger.LogWarning("PlayLink wall blood apply failed: " + e.Message);
                }
            }
        }

        int NextWallBloodSeed()
        {
            unchecked
            {
                int n = ++wbSeedCounter;
                int s = (n * 73856093) ^ (Time.frameCount * 19349663) ^ 0x3C6EF35F;
                return s == 0 ? 1 : s;
            }
        }

        bool WallBloodBudget()
        {
            float now = Time.unscaledTime;
            if (now >= wbBudgetDue)
            {
                wbBudgetDue = now + 0.1f;
                wbBudget = 96;
            }
            return wbBudget-- > 0;
        }

        static string WallBloodSortKey(Transform t, Transform stopAt)
        {
            var stack = new List<string>(8);
            for (var cur = t; cur != null && cur != stopAt; cur = cur.parent)
                stack.Add(cur.GetSiblingIndex().ToString("D4", CultureInfo.InvariantCulture));
            stack.Reverse();
            Vector3 p = t.position;
            return string.Join("/", stack.ToArray()) + "|" +
                   Mathf.RoundToInt(p.x * 100f).ToString(CultureInfo.InvariantCulture) + "|" +
                   Mathf.RoundToInt(p.y * 100f).ToString(CultureInfo.InvariantCulture);
        }

        static Transform FindActiveMapRoot(ref MapLoaderBehaviour loader)
        {
            if (!loader)
                loader = UnityEngine.Object.FindObjectOfType<MapLoaderBehaviour>();
            if (!loader)
                return null;
            Transform parent = loader.transform;
            // MapLoaderBehaviour.Load() destroys old children (deferred until end of frame) and
            // immediately appends the new map child at the end, so scan backwards for the newest active root.
            for (int i = parent.childCount - 1; i >= 0; i--)
            {
                var child = parent.GetChild(i);
                if (child && child.gameObject.activeInHierarchy)
                    return child;
            }
            return parent.childCount > 0 ? parent.GetChild(parent.childCount - 1) : null;
        }

        bool IsStaticMapObject(Component c)
        {
            if (!c)
                return false;
            if (c.GetComponentInParent<DebrisComponent>())
                return false;
            if (ids.ContainsKey(c.transform.root.gameObject))
                return false;
            // Spawnable items carry SerialiseInstructions; exclude them even during same-frame spawn before ids updates.
            if (c.GetComponentInParent<SerialiseInstructions>())
                return false;
            return true;
        }

        void EnsureWallBloodSurfaces()
        {
            string currentMapId = MapLoaderBehaviour.CurrentMap ? MapLoaderBehaviour.CurrentMap.UniqueIdentity : null;
            Transform activeRoot = FindActiveMapRoot(ref wbMapLoader);
            if (string.IsNullOrEmpty(currentMapId) || !activeRoot)
                return;
            if (wbMapId == currentMapId && wbMapRoot == activeRoot && wbMapSurfaces != null &&
                wbMapControllers != null
#pragma warning disable 612
                && wbLegacyRenderers != null
#pragma warning restore 612
               )
                return;

            wbMapId = currentMapId;
            wbMapRoot = activeRoot;
            wbMapSurfaceIndex.Clear();
            wbMapControllerIndex.Clear();
#pragma warning disable 612
            wbLegacyRendererIndex.Clear();
#pragma warning restore 612

            var surfaces = activeRoot.GetComponentsInChildren<PhysicalBehaviour>(true);
            var surfList = new List<KeyValuePair<string, PhysicalBehaviour>>(surfaces.Length);
            for (int i = 0; i < surfaces.Length; i++)
            {
                var phys = surfaces[i];
                if (!IsStaticMapObject(phys))
                    continue;
                surfList.Add(new KeyValuePair<string, PhysicalBehaviour>(WallBloodSortKey(phys.transform, activeRoot), phys));
            }
            surfList.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            wbMapSurfaces = new PhysicalBehaviour[surfList.Count];
            for (int i = 0; i < surfList.Count; i++)
            {
                wbMapSurfaces[i] = surfList[i].Value;
                wbMapSurfaceIndex[surfList[i].Value] = i;
            }

            // Custom/legacy maps that place a DecalControllerBehaviour without a PhysicalBehaviour.
            var ctrls = activeRoot.GetComponentsInChildren<DecalControllerBehaviour>(true);
            var ctrlList = new List<KeyValuePair<string, DecalControllerBehaviour>>();
            for (int i = 0; i < ctrls.Length; i++)
            {
                var c = ctrls[i];
                if (!IsStaticMapObject(c) || c.GetComponent<PhysicalBehaviour>())
                    continue;
                string descName = c.DecalDescriptor ? c.DecalDescriptor.name : "";
                ctrlList.Add(new KeyValuePair<string, DecalControllerBehaviour>(
                    WallBloodSortKey(c.transform, activeRoot) + "|" + descName, c));
            }
            ctrlList.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            wbMapControllers = new DecalControllerBehaviour[ctrlList.Count];
            for (int i = 0; i < ctrlList.Count; i++)
            {
                wbMapControllers[i] = ctrlList[i].Value;
                wbMapControllerIndex[ctrlList[i].Value] = i;
            }

#pragma warning disable 612
            // Legacy custom maps using obsolete DecalRenderer (keyed by sibling path because Start() renames base.name).
            var renderers = activeRoot.GetComponentsInChildren<DecalRenderer>(true);
            var rendererList = new List<KeyValuePair<string, DecalRenderer>>();
            for (int i = 0; i < renderers.Length; i++)
            {
                var r = renderers[i];
                if (!IsStaticMapObject(r))
                    continue;
                string descName = r.DecalType ? r.DecalType.name : "";
                rendererList.Add(new KeyValuePair<string, DecalRenderer>(
                    WallBloodSortKey(r.transform, activeRoot) + "|" + descName, r));
            }
            rendererList.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            wbLegacyRenderers = new DecalRenderer[rendererList.Count];
            for (int i = 0; i < rendererList.Count; i++)
            {
                wbLegacyRenderers[i] = rendererList[i].Value;
                wbLegacyRendererIndex[rendererList[i].Value] = i;
            }
#pragma warning restore 612
        }

        bool TryLocateMapSurface(PhysicalBehaviour phys, out int index)
        {
            index = -1;
            if (!phys)
                return false;
            EnsureWallBloodSurfaces();
            return wbMapSurfaceIndex.TryGetValue(phys, out index);
        }

        bool TryLocateMapController(DecalControllerBehaviour ctrl, out int index)
        {
            index = -1;
            if (!ctrl)
                return false;
            EnsureWallBloodSurfaces();
            return wbMapControllerIndex.TryGetValue(ctrl, out index);
        }

#pragma warning disable 612
        bool TryLocateLegacyRenderer(DecalRenderer renderer, out int index)
        {
            index = -1;
            if (!renderer)
                return false;
            EnsureWallBloodSurfaces();
            return wbLegacyRendererIndex.TryGetValue(renderer, out index);
        }
#pragma warning restore 612

        bool ShouldEmitWallBlood(byte targetKind, int idOrIdx, int partIdx, string descName, Vector2 worldPos)
        {
            int qx = Mathf.RoundToInt(Finite(worldPos.x, 10000f) * 20f);
            int qy = Mathf.RoundToInt(Finite(worldPos.y, 10000f) * 20f);
            int descHash = descName.GetHashCode() & 0x3FF;
            long key = ((long)(targetKind & 0x3) << 60) ^
                       ((long)(descHash & 0x3FF) << 50) ^
                       ((long)(idOrIdx & 0x3FFFF) << 32) ^
                       ((long)(partIdx & 0xFFF) << 20) ^
                       ((long)(qx & 0x3FF) << 10) ^
                       (uint)(qy & 0x3FF);
            float now = Time.unscaledTime;
            if (wbRecentDecals.TryGetValue(key, out float last) && now - last < 0.005f)
                return false;
            if (!WallBloodBudget())
                return false;
            if (wbRecentDecals.Count > 1024)
                wbRecentDecals.Clear();
            wbRecentDecals[key] = now;
            return true;
        }

        void SendWallBlood(byte targetKind, int idOrIdx, int partIdx, string descName, Vector2 pos,
                           float size, Color color, int seed)
        {
            float now = Time.unscaledTime;
            float clampedSize = Mathf.Clamp(Finite(size, 10f), 0.05f, 10f);
            Send(WallBloodFx, w =>
                              {
                                  w.Write(Finite(now, 1e9f));
                                  w.Write(targetKind);
                                  w.Write(idOrIdx);
                                  w.Write(partIdx);
                                  w.Write(descName);
                                  Point(w, pos);
                                  w.Write(clampedSize);
                                  w.Write(Finite(color.r, 2f));
                                  w.Write(Finite(color.g, 2f));
                                  w.Write(Finite(color.b, 2f));
                                  w.Write(Finite(color.a, 2f));
                                  w.Write(seed);
                              });
        }

        static bool BlockReplicaWallBloodPhysicalDecal() => !IsReplica || Main.applying;

        static bool BeforeWallBloodDecalController(DecalControllerBehaviour __instance, DecalInstruction __0,
                                                   out WallBloodSeedState __state)
        {
            __state = default;
            if (IsReplica)
                return Main.applying;
            if (!Online || !Main.Host || Main.applying || !__instance || !__0.type ||
                string.IsNullOrEmpty(__0.type.name))
                return true;
            if (!UserPreferenceManager.Current.Decals || __instance.DecalDescriptor != __0.type)
                return true;
            if (!__instance.GetComponent<SpriteRenderer>())
                return false;
            var list = __instance.localDecalPositions;
            __state.prevCount = list != null ? list.Count : -1;
            __state.prevState = UnityEngine.Random.state;
            __state.seed = Main.NextWallBloodSeed();
            __state.seeded = true;
            UnityEngine.Random.InitState(__state.seed);
            return true;
        }

        static void AfterWallBloodDecalController(DecalControllerBehaviour __instance, DecalInstruction __0,
                                                  WallBloodSeedState __state)
        {
            if (!__state.seeded)
                return;
            UnityEngine.Random.state = __state.prevState;
            if (!Online || !Main.Host || Main.applying || !__instance || !__0.type ||
                string.IsNullOrEmpty(__0.type.name))
                return;
            var list = __instance.localDecalPositions;
            if (list != null && __state.prevCount >= 0 && list.Count <= __state.prevCount)
                return;

            Vector2 worldPos = __0.globalPosition;
            string descName = __0.type.name;
            byte targetKind;
            int idOrIdx;
            int partIdx;
            Vector2 sendPos;

            var phys = __instance.GetComponent<PhysicalBehaviour>();
            if (phys && Main.TryLocatePart(phys, out int itemId, out int idx))
            {
                if (!phys.DisplayBloodDecals)
                    return;
                targetKind = WallTargetItem;
                idOrIdx = itemId;
                partIdx = idx;
                sendPos = phys.transform.InverseTransformPoint(worldPos);
            }
            else if (phys && Main.TryLocateMapSurface(phys, out int surfIdx))
            {
                if (!phys.DisplayBloodDecals)
                    return;
                targetKind = WallTargetMapSurface;
                idOrIdx = surfIdx;
                partIdx = 0;
                sendPos = worldPos;
            }
            else if (Main.TryLocateMapController(__instance, out int ctrlIdx))
            {
                targetKind = WallTargetMapController;
                idOrIdx = ctrlIdx;
                partIdx = 0;
                sendPos = worldPos;
            }
            else if (phys && phys.DisplayBloodDecals && Main.IsStaticMapObject(phys))
            {
                // Exotic custom map surface instantiated outside MapLoaderBehaviour.transform:
                // client resolves it spatially via OverlapPoint / OverlapCircle.
                targetKind = WallTargetMapSurface;
                idOrIdx = -1;
                partIdx = 0;
                sendPos = worldPos;
            }
            else if (!phys && Main.IsStaticMapObject(__instance))
            {
                targetKind = WallTargetMapController;
                idOrIdx = -1;
                partIdx = 0;
                sendPos = worldPos;
            }
            else
            {
                return;
            }

            if (!Main.ShouldEmitWallBlood(targetKind, idOrIdx, partIdx, descName, worldPos))
                return;
            Main.SendWallBlood(targetKind, idOrIdx, partIdx, descName, sendPos, __0.size,
                               __0.colourMultiplier, __state.seed);
        }

#pragma warning disable 612
        static bool BeforeLegacyWallBloodRenderer(DecalRenderer __instance, DecalInstruction __0,
                                                  out WallBloodSeedState __state)
        {
            __state = default;
            if (IsReplica)
                return Main.applying;
            if (!Online || !Main.Host || Main.applying || !__instance || !__0.type ||
                string.IsNullOrEmpty(__0.type.name))
                return true;
            if (__instance.DecalType != __0.type)
                return true;
            int prevLoop = __instance.LoopIndex;
            int prevCount = __instance.CurrentDecalAmount;
            __state.prevCount = (prevCount << 16) ^ (prevLoop & 0xFFFF);
            __state.prevState = UnityEngine.Random.state;
            __state.seed = Main.NextWallBloodSeed();
            __state.seeded = true;
            UnityEngine.Random.InitState(__state.seed);
            return true;
        }

        static void AfterLegacyWallBloodRenderer(DecalRenderer __instance, DecalInstruction __0,
                                                 WallBloodSeedState __state)
        {
            if (!__state.seeded)
                return;
            UnityEngine.Random.state = __state.prevState;
            if (!Online || !Main.Host || Main.applying || !__instance || !__0.type ||
                string.IsNullOrEmpty(__0.type.name))
                return;
            int curLoop = __instance.LoopIndex;
            int curCount = __instance.CurrentDecalAmount;
            if (((curCount << 16) ^ (curLoop & 0xFFFF)) == __state.prevCount)
                return;

            int rendererIdx;
            if (!Main.TryLocateLegacyRenderer(__instance, out rendererIdx))
            {
                if (!Main.IsStaticMapObject(__instance))
                    return;
                rendererIdx = -1;
            }
            Vector2 worldPos = __0.globalPosition;
            string descName = __0.type.name;
            if (!Main.ShouldEmitWallBlood(WallTargetLegacyRenderer, rendererIdx, 0, descName, worldPos))
                return;
            Main.SendWallBlood(WallTargetLegacyRenderer, rendererIdx, 0, descName, worldPos, __0.size,
                               __0.colourMultiplier, __state.seed);
        }
#pragma warning restore 612

        DecalDescriptor ResolveWallDecalDescriptor(string name)
        {
            if (string.IsNullOrEmpty(name))
                return null;
            if (wbDescriptorCache.TryGetValue(name, out var cached) && cached)
                return cached;
            if (Global.main && Global.main.BlastMarkDecal && Global.main.BlastMarkDecal.name == name)
            {
                wbDescriptorCache[name] = Global.main.BlastMarkDecal;
                return Global.main.BlastMarkDecal;
            }
            float now = Time.unscaledTime;
            if (now < wbDescriptorScanDue)
                return null;
            wbDescriptorScanDue = now + 0.25f;
            var all = Resources.FindObjectsOfTypeAll<DecalDescriptor>();
            for (int i = 0; i < all.Length; i++)
            {
                var d = all[i];
                if (d && !string.IsNullOrEmpty(d.name))
                    wbDescriptorCache[d.name] = d;
            }
            return wbDescriptorCache.TryGetValue(name, out cached) && cached ? cached : null;
        }

        static bool IsNearMapSurface(PhysicalBehaviour surf, Vector2 worldPos, float margin)
        {
            if (!surf)
                return false;
            if (surf.spriteRenderer)
            {
                var b = surf.spriteRenderer.bounds;
                b.Expand(margin * 2f);
                return b.Contains(new Vector3(worldPos.x, worldPos.y, b.center.z));
            }
            var col = surf.GetComponent<Collider2D>();
            if (col)
            {
                var b = col.bounds;
                b.Expand(margin * 2f);
                return b.Contains(new Vector3(worldPos.x, worldPos.y, b.center.z));
            }
            return ((Vector2)surf.transform.position - worldPos).sqrMagnitude <= (margin + 8f) * (margin + 8f);
        }

        PhysicalBehaviour FindMapSurfaceAtPoint(Vector2 worldPos)
        {
            var hits = Physics2D.OverlapPointAll(worldPos);
            PhysicalBehaviour best = PickBestMapSurface(hits, worldPos);
            if (best)
                return best;
            hits = Physics2D.OverlapCircleAll(worldPos, 0.35f);
            return PickBestMapSurface(hits, worldPos);
        }

        PhysicalBehaviour PickBestMapSurface(Collider2D[] hits, Vector2 worldPos)
        {
            if (hits == null || hits.Length == 0)
                return null;
            PhysicalBehaviour best = null;
            float bestDistSq = float.MaxValue;
            for (int i = 0; i < hits.Length; i++)
            {
                var col = hits[i];
                if (!col)
                    continue;
                var phys = col.GetComponent<PhysicalBehaviour>();
                if (!phys || !phys.DisplayBloodDecals || !IsStaticMapObject(phys) ||
                    !phys.GetComponent<SpriteRenderer>())
                    continue;
                float dSq = (col.ClosestPoint(worldPos) - worldPos).sqrMagnitude;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    best = phys;
                }
            }
            return best;
        }

        DecalControllerBehaviour FindMapControllerAtPoint(Vector2 worldPos, string descName)
        {
            var hits = Physics2D.OverlapPointAll(worldPos);
            var found = PickBestMapController(hits, descName);
            if (found)
                return found;
            hits = Physics2D.OverlapCircleAll(worldPos, 0.35f);
            return PickBestMapController(hits, descName);
        }

        DecalControllerBehaviour PickBestMapController(Collider2D[] hits, string descName)
        {
            if (hits == null || hits.Length == 0)
                return null;
            for (int i = 0; i < hits.Length; i++)
            {
                var col = hits[i];
                if (!col)
                    continue;
                if (col.GetComponent<PhysicalBehaviour>())
                    continue;
                var ctrls = col.GetComponents<DecalControllerBehaviour>();
                for (int j = 0; j < ctrls.Length; j++)
                {
                    var c = ctrls[j];
                    if (c && c.DecalDescriptor && c.DecalDescriptor.name == descName &&
                        c.GetComponent<SpriteRenderer>() && IsStaticMapObject(c))
                        return c;
                }
            }
            return null;
        }

#pragma warning disable 612
        DecalRenderer FindLegacyRendererAtPoint(Vector2 worldPos, string descName)
        {
            var hits = Physics2D.OverlapPointAll(worldPos);
            var found = PickBestLegacyRenderer(hits, descName);
            if (found)
                return found;
            hits = Physics2D.OverlapCircleAll(worldPos, 0.35f);
            return PickBestLegacyRenderer(hits, descName);
        }

        DecalRenderer PickBestLegacyRenderer(Collider2D[] hits, string descName)
        {
            if (hits == null || hits.Length == 0)
                return null;
            for (int i = 0; i < hits.Length; i++)
            {
                var col = hits[i];
                if (!col)
                    continue;
                var renderers = col.GetComponentsInChildren<DecalRenderer>(false);
                for (int j = 0; j < renderers.Length; j++)
                {
                    var r = renderers[j];
                    if (r && r.DecalType && r.DecalType.name == descName && IsStaticMapObject(r))
                        return r;
                }
            }
            return null;
        }
#pragma warning restore 612

        void ApplyWallDecalToPhysical(PhysicalBehaviour phys, string descName, DecalDescriptor desc,
                                      Vector2 worldPos, Color color, float size, int seed)
        {
            if (!phys || !phys.DisplayBloodDecals || !phys.GetComponent<SpriteRenderer>())
                return;
            DecalControllerBehaviour existing = null;
            var ctrls = phys.GetComponents<DecalControllerBehaviour>();
            for (int i = 0; i < ctrls.Length; i++)
            {
                var c = ctrls[i];
                if (c && c.DecalDescriptor && (c.DecalDescriptor == desc || c.DecalDescriptor.name == descName))
                {
                    existing = c;
                    break;
                }
            }
            var resolved = existing ? existing.DecalDescriptor : desc;
            if (!resolved || resolved.Sprites == null || resolved.Sprites.Length == 0)
                return;

            var instruction = new DecalInstruction(resolved, worldPos, color, size);
            var prevState = UnityEngine.Random.state;
            UnityEngine.Random.InitState(seed);
            applying = true;
            try
            {
                if (existing)
                    existing.Decal(instruction);
                else
                    phys.Decal(instruction);
            }
            finally
            {
                applying = false;
                UnityEngine.Random.state = prevState;
            }
        }

        void ApplyWallDecalToController(DecalControllerBehaviour ctrl, string descName, DecalDescriptor desc,
                                        Vector2 worldPos, Color color, float size, int seed)
        {
            if (!ctrl || !ctrl.DecalDescriptor || !ctrl.GetComponent<SpriteRenderer>())
                return;
            if (ctrl.DecalDescriptor != desc && ctrl.DecalDescriptor.name != descName)
                return;
            if (ctrl.DecalDescriptor.Sprites == null || ctrl.DecalDescriptor.Sprites.Length == 0)
                return;

            var instruction = new DecalInstruction(ctrl.DecalDescriptor, worldPos, color, size);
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

#pragma warning disable 612
        void ApplyWallDecalToLegacyRenderer(DecalRenderer renderer, string descName, DecalDescriptor desc,
                                            Vector2 worldPos, Color color, float size, int seed)
        {
            if (!renderer || !renderer.DecalType)
                return;
            if (renderer.DecalType != desc && renderer.DecalType.name != descName)
                return;
            if (renderer.DecalType.Sprites == null || renderer.DecalType.Sprites.Length == 0)
                return;

            var instruction = new DecalInstruction(renderer.DecalType, worldPos, color, size);
            var prevState = UnityEngine.Random.state;
            UnityEngine.Random.InitState(seed);
            applying = true;
            try
            {
                renderer.Decal(instruction);
            }
            finally
            {
                applying = false;
                UnityEngine.Random.state = prevState;
            }
        }
#pragma warning restore 612

        void ReadWallBlood(byte op, BinaryReader r)
        {
            if (op != WallBloodFx)
                return;
            float hostTime = Number(r, 1e9f);
            byte targetKind = r.ReadByte();
            int idOrIdx = r.ReadInt32();
            int partIdx = r.ReadInt32();
            string descName = r.ReadString();
            if (descName.Length > 160)
                return;
            Vector2 pos = Point(r);
            float size = Mathf.Clamp(Number(r, 20f), 0.05f, 10f);
            var color = new Color(Number(r, 2f), Number(r, 2f), Number(r, 2f), Number(r, 2f));
            int seed = r.ReadInt32();

            if (wbPending.Count >= 2048)
                wbPending.Dequeue();

            wbPending.Enqueue(new PendingWallDecal
            {
                hostTime = hostTime,
                recvTime = Time.unscaledTime,
                apply = () =>
                {
                    if (!UserPreferenceManager.Current.Decals)
                        return;
                    var desc = ResolveWallDecalDescriptor(descName);
                    if (targetKind == WallTargetItem)
                    {
                        if (!items.TryGetValue(idOrIdx, out var x) || partIdx < 0 || partIdx >= x.parts.Length)
                            return;
                        var phys = x.parts[partIdx];
                        if (!phys)
                            return;
                        Vector2 worldPos = phys.transform.TransformPoint(pos);
                        ApplyWallDecalToPhysical(phys, descName, desc, worldPos, color, size, seed);
                    }
                    else if (targetKind == WallTargetMapSurface)
                    {
                        EnsureWallBloodSurfaces();
                        PhysicalBehaviour surf = null;
                        if (wbMapSurfaces != null && idOrIdx >= 0 && idOrIdx < wbMapSurfaces.Length)
                        {
                            var candidate = wbMapSurfaces[idOrIdx];
                            if (candidate && candidate.DisplayBloodDecals &&
                                IsNearMapSurface(candidate, pos, 2.0f))
                                surf = candidate;
                        }
                        if (!surf)
                            surf = FindMapSurfaceAtPoint(pos);
                        if (!surf)
                            return;
                        ApplyWallDecalToPhysical(surf, descName, desc, pos, color, size, seed);
                    }
                    else if (targetKind == WallTargetMapController)
                    {
                        EnsureWallBloodSurfaces();
                        DecalControllerBehaviour ctrl = null;
                        if (wbMapControllers != null && idOrIdx >= 0 && idOrIdx < wbMapControllers.Length)
                        {
                            var candidate = wbMapControllers[idOrIdx];
                            if (candidate && candidate.DecalDescriptor &&
                                candidate.DecalDescriptor.name == descName)
                                ctrl = candidate;
                        }
                        if (!ctrl)
                            ctrl = FindMapControllerAtPoint(pos, descName);
                        if (!ctrl)
                            return;
                        ApplyWallDecalToController(ctrl, descName, desc, pos, color, size, seed);
                    }
                    else if (targetKind == WallTargetLegacyRenderer)
                    {
#pragma warning disable 612
                        EnsureWallBloodSurfaces();
                        DecalRenderer renderer = null;
                        if (wbLegacyRenderers != null && idOrIdx >= 0 && idOrIdx < wbLegacyRenderers.Length)
                        {
                            var candidate = wbLegacyRenderers[idOrIdx];
                            if (candidate && candidate.DecalType && candidate.DecalType.name == descName)
                                renderer = candidate;
                        }
                        if (!renderer)
                            renderer = FindLegacyRendererAtPoint(pos, descName);
                        if (!renderer)
                            return;
                        ApplyWallDecalToLegacyRenderer(renderer, descName, desc, pos, color, size, seed);
#pragma warning restore 612
                    }
                }
            });
        }
    }
}

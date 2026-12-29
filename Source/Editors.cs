using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using HarmonyLib;

namespace PlayLink
{
    public sealed partial class Session
    {
        const byte Resize = 24, Arrange = 25, WeatherEdit = 26;
        float resizeDue;
        readonly Dictionary<Rigidbody2D, float> resizingBodies = new Dictionary<Rigidbody2D, float>();
        static readonly FieldInfo resizeDraggingField = AccessTools.Field(typeof(ResizeHandles), "isDragging");
        static readonly string[] weatherKeys = {
            "Floodlights", "Rain", "Snow", "Fog", "Gravity", "Ambient_temperature", "Lightning_chance"
        };
        static void PatchEditors(Harmony h)
        {
            foreach (var name in new[] { "RawOffsetLayer", "RawOffsetOrder", "MoveLayer", "BringToFront",
                                         "SendToBack" })
                h.Patch(AccessTools.Method(typeof(LayerEditorController), name),
                        postfix: new HarmonyMethod(typeof(Session), nameof(ArrangeSelection)));
            foreach (var name in new[] { "HandleMultiDrag", "HandleSingleDrag" })
                h.Patch(AccessTools.Method(typeof(ResizeHandles), name),
                        postfix: new HarmonyMethod(typeof(Session), nameof(ResizeSelection)));
            h.Patch(AccessTools.Method(typeof(EnvironmentSettingsController), "SetValue"),
                    prefix: new HarmonyMethod(typeof(Session), nameof(EnvironmentEdit)));
            h.Patch(AccessTools.Method(typeof(FirearmBehaviour), "OnDestroy"),
                    prefix: new HarmonyMethod(typeof(Session), nameof(HasEmitter)));
        }
        // A buffered spawn and remove can land in one frame, before Start creates the emitter.
        static bool HasEmitter(FirearmBehaviour __instance) => !IsReplica
                                                               || __instance.BallisticsEmitter != null;
        static bool EnvironmentEdit(FieldInfo __0, object __1)
        {
            if (!IsReplica)
                return true;
            int key = Array.IndexOf(weatherKeys, __0.Name);
            if (key < 0)
                return false;
            float value = Convert.ToSingle(__1);
            Main.Send(WeatherEdit, w =>
                                   {
                                       w.Write((byte)key);
                                       w.Write(value);
                                   });
            return false;
        }
        void SetEnvironment(int peerId, BinaryReader r)
        {
            if (!HasPerm(HostPerms.AllowEnvironment))
            {
                DenyGuest(peerId, "Environment");
                return;
            }
            int key = r.ReadByte();
            float value = Number(r);
            var map = MapConfig.Instance;
            if (!map || map.Settings == null)
                return;
            var env = new EnvironmentalSettings();
            map.Settings.CopyTo(env);
            switch (key)
            {
            case 0:
                env.Floodlights = value != 0;
                break;
            case 1:
                env.Rain = value != 0;
                break;
            case 2:
                env.Snow = value != 0;
                break;
            case 3:
                env.Fog = value != 0;
                break;
            case 4:
                env.Gravity = Mathf.Clamp(value, -200, 200);
                break;
            case 5:
                env.Ambient_temperature = Mathf.Clamp(value, -100, 9000);
                break;
            case 6:
                env.Lightning_chance = Mathf.Clamp(value, 0, 100);
                break;
            default:
                return;
            }
            map.ApplySettings(env);
        }
        static void ArrangeSelection(LayerEditorController __instance)
        {
            if (!IsReplica)
                return;
            Main.SendTargets(Arrange, __instance.IsOpen ? __instance.Targets.ToArray()
                                                        : SelectionController.Main.SelectedObjects.ToArray());
        }
        void MarkResizing(PhysicalBehaviour[] targets)
        {
            if (targets == null)
                return;
            float until = Time.unscaledTime + .35f;
            for (int i = 0; i < targets.Length; i++)
            {
                var p = targets[i];
                if (p && p.rigidbody)
                    resizingBodies[p.rigidbody] = until;
            }
        }
        internal bool IsResizingLocally(Rigidbody2D b)
        {
            if (!b)
                return false;
            if (resizingBodies.TryGetValue(b, out float until))
            {
                if (Time.unscaledTime < until)
                    return true;
                resizingBodies.Remove(b);
            }
            var handles = Global.main ? Global.main.ResizeHandles : null;
            if (handles && handles.Targets != null && handles.Targets.Length > 0 &&
                (bool)resizeDraggingField.GetValue(handles))
            {
                for (int i = 0; i < handles.Targets.Length; i++)
                {
                    var t = handles.Targets[i];
                    if (t && t.rigidbody == b)
                        return true;
                }
            }
            return false;
        }
        static void ResizeSelection(ResizeHandles __instance, bool ___isDragging)
        {
            if (!IsReplica)
                return;
            Main.MarkResizing(__instance.Targets);
            if (___isDragging)
            {
                if (Time.unscaledTime < Main.resizeDue)
                    return;
                Main.resizeDue = Time.unscaledTime + .05f;
            }
            else
            {
                Main.resizeDue = 0;
            }
            Main.SendTargets(Resize, __instance.Targets);
        }
        void SendTargets(byte op, PhysicalBehaviour[] group)
        {
            if (group == null || group.Length == 0 || group.Length > 2048)
                return;
            Send(op, w =>
                     {
                         w.Write(group.Length > 1);
                         foreach (var p in group)
                         {
                             if (!Identify(p, out int id, out int i) || !p.spriteRenderer)
                                 continue;
                             w.Write(id);
                             w.Write(i);
                             if (op == Resize)
                             {
                                 Point(w, p.transform.localScale);
                                 Point(w, p.transform.position);
                             }
                             else
                             {
                                 w.Write(p.spriteRenderer.sortingLayerID);
                                 w.Write((short)p.spriteRenderer.sortingOrder);
                             }
                         }
                     });
        }
        // Puts back what a guest already changed on its own screen before the host refused it. Waits until the
        // guest has let go, because it ignores the host's size while resizing.
        readonly Dictionary<PhysicalBehaviour, float> refused = new Dictionary<PhysicalBehaviour, float>();
        void RestoreRefused()
        {
            if (refused.Count == 0)
                return;
            foreach (var p in refused.Where(x => !x.Key || Time.unscaledTime >= x.Value).Select(x => x.Key).ToArray())
            {
                refused.Remove(p);
                if (!p || !Identify(p, out int id, out int index))
                    continue;
                items[id].stateSeq[index] = snapshotSeq + 1;
                foreach (var v in items[id].views)
                    v.ready = false;
            }
        }
        void ReceiveTargets(int peerId, byte op, BinaryReader r)
        {
            bool multi = r.ReadBoolean();
            bool allowed = HasPerm(HostPerms.AllowContextActions);
            if (!allowed)
                DenyGuest(peerId, "Context Menu");
            bool resized = false;
            for (int n = 0; n < 2048 && r.BaseStream.Position < r.BaseStream.Length; n++)
            {
                int id = r.ReadInt32(), index = r.ReadInt32();
                PhysicalBehaviour p = Body(id, index, out var body) ? items[id].parts[index] : null;
                if (op == Resize)
                {
                    var scale = Point(r);
                    var pos = Point(r);
                    if (!allowed && p)
                        refused[p] = Time.unscaledTime + .6f;
                    if (!allowed || !p || !p.Resizable || Mathf.Abs(scale.x) < .05f || Mathf.Abs(scale.x) > 100 ||
                        Mathf.Abs(scale.y) < .05f || Mathf.Abs(scale.y) > 100)
                        continue;
                    p.transform.localScale = new Vector3(scale.x, scale.y, 1);
                    if (multi)
                    {
                        body.position = pos;
                        p.transform.position = new Vector3(pos.x, pos.y, p.transform.position.z);
                    }
                    p.RecalculateMassBasedOnSize();
                    resized = true;
                }
                else
                {
                    int layer = r.ReadInt32(), order = r.ReadInt16();
                    if (!allowed && p)
                        refused[p] = Time.unscaledTime + .6f;
                    if (!allowed || !p || !p.spriteRenderer || !SortingLayer.IsValid(layer))
                        continue;
                    var serial = p.GetComponent<SerialisedLayerBehaviour>();
                    if (!serial)
                        serial = p.gameObject.AddComponent<SerialisedLayerBehaviour>();
                    serial.SetOrder(layer, order);
                }
            }
            if (resized)
                Physics2D.SyncTransforms();
        }
    }
}

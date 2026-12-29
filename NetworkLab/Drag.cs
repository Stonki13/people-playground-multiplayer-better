using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEngine;
using HarmonyLib;
using Log = UnityEngine.Debug;

// Fifth scenario: the guest drags different things around. Both sides record them on every frame, so what the
// guest saw at once can be compared with what the host's physics made of the same mouse movement later.
public partial class Lab
{
    static readonly bool drag = Environment.GetCommandLineArgs().Contains("-lab-drag");
    static readonly string[] kinds = { "loose", "heavy", "head", "foot", "floor", "frozen", "tied", "group", "turned",
                                       "push", "cut", "gone", "crowd" };
    // The first round runs on a normal connection, the second on a poor one.
    static readonly string[] cases = { "loose", "heavy", "head", "foot", "floor", "frozen", "tied", "group", "turned",
                                       "loose", "head", "group", "floor", "push", "cut", "gone", "crowd" };
    const int FirstRound = 9;
    const double CaseTime = 4, DragStart = 1;
    static double DragHalf => DragStart + FirstRound * CaseTime + .5;
    const int DragItems = 23;
    static int CaseItem(int k) => Array.IndexOf(kinds, cases[k]) + 1;
    static int CaseAt(double t)
    {
        double local = t < DragHalf ? t - DragStart : t - DragHalf;
        int k = local < 0 ? -1 : (int)(local / CaseTime) + (t < DragHalf ? 0 : FirstRound);
        return k < 0 || k >= cases.Length || (t < DragHalf && k >= FirstRound) ? -1 : k;
    }
    static double CaseAge(double t) => (t < DragHalf ? t - DragStart : t - DragHalf) % CaseTime;
    // Items 1 to 13 belong to the kinds, then come the things they are tied to or pushed against.
    const int CutHolder = 20;
    static int casePart, caseNow = -1, caseDone = -1;
    static bool caseHeld;
    static Vector2 caseFrom, caseTarget;
    static BinaryWriter dragTape;

    static void BuildDrag()
    {
        var single = Resources.FindObjectsOfTypeAll<SpawnableAsset>()
                         .Where(a => a && a.Prefab && a.Prefab.GetComponentsInChildren<Rigidbody2D>(true).Length == 1 &&
                                     (bool)(UnityEngine.Object)Call("Lookup", a.name))
                         .OrderBy(a => a.name, StringComparer.Ordinal).ToArray();
        var brick = single.First(a => a.name == "Brick");
        var heavy = single.First(a => a.name == "Metal Cube");
        var human = CatalogBehaviour.Main.GetSpawnable("Human");
        SpawnableAsset[] models = { brick, heavy, human, human, brick, brick, brick, brick, brick, brick, brick, brick, human };
        for (int i = 0; i < models.Length; i++)
        {
            var root = (GameObject)Call("Create", models[i], new Vector2(-28 + i * 8, i == 5 ? 6 : 2), false);
            if (i == 5)
                root.AddComponent<FreezeBehaviour>();
        }
        // A fixed point above the tied brick, and three bricks around the first of the group.
        Place(CatalogBehaviour.Main.GetSpawnable("Pistol"), new Vector2(20, 6));
        for (int i = 0; i < 3; i++)
            Call("Create", brick, new Vector2(28 + (i == 1 ? 0 : (i - 1) * .9f), i == 1 ? 2.6f : 2), false);
        // Three heavy cubes in the way of the pushed brick, and a holder for the rope that is cut.
        for (int i = 0; i < 2; i++)
            Call("Create", heavy, new Vector2(46 + i, .6f), false);
        Place(CatalogBehaviour.Main.GetSpawnable("Pistol"), new Vector2(52, 6));
        // Three more people for the crowd, which is about as much as a guest repeats at once.
        for (int i = 1; i < 4; i++)
            Call("Create", human, new Vector2(68 + i * 1.5f, 2), false);
    }
    static Vector2 MousePath(string kind, float t)
    {
        if (kind == "push")
            return new Vector2(Mathf.Clamp(t - .4f, 0, 1.5f) * 4, Mathf.Clamp01(t * 3) * .4f);
        if (kind == "floor")
            return new Vector2(Mathf.Clamp(t - .4f, 0, 1.5f) * 2, t < 2 ? -Mathf.Clamp01(t * 3) * 3 : -3 + (t - 2) * 6);
        Vector2 p = new Vector2(0, Mathf.Clamp01(t / .3f) * 3);
        p.x = 4 * Mathf.SmoothStep(0, 1, (t - .5f) / .35f);
        if (t > 1.2f)
        {
            float a = Mathf.Min(t - 1.2f, 1) * 2 * Mathf.PI;
            p += new Vector2(Mathf.Sin(a), Mathf.Cos(a) - 1) * 1.5f;
        }
        if (t > 2.4f)
            p += new Vector2(-(t - 2.4f) * 12, (t - 2.4f) * 6);
        return p;
    }
    static bool DragPointer()
    {
        double t = clock;
        if (host || t < 0)
            return false;
        int k = CaseAt(t);
        float age = k < 0 ? 0 : (float)CaseAge(t) - .2f;
        bool held = k >= 0 && age >= 0 && age < 2.8f;
        if (k >= 0 && k != caseNow)
        {
            caseNow = k;
            casePart = 0;
            var bodies = Get<Rigidbody2D[]>(Items[CaseItem(k)], "bodies");
            for (int i = 0; i < bodies.Length; i++)
                if (cases[k] == "head" && bodies[i].name == "Head" || cases[k] == "foot" && bodies[i].name == "FootFront")
                    casePart = i;
        }
        bool edge = held != caseHeld;
        float turn = held && cases[k] == "turned" && age > .5f && age < 1.5f ? 250 : 0;
        bool turning = held && cases[k] == "turned" && age > .5f;
        if (edge && held)
        {
            var body = Get<Rigidbody2D[]>(Items[CaseItem(k)], "bodies")[casePart].transform;
            caseFrom = body.TransformPoint(new Vector2(.05f, .03f));
            Call("Command", CaseItem(k), casePart, caseFrom, "grab");
        }
        if (k >= 0 && age > 1.4f && caseDone != k)
        {
            caseDone = k;
            if (cases[k] == "cut")
                Call("CutAt", ((Vector2)Root(11).transform.position + (Vector2)Root(CutHolder).transform.position) / 2);
            if (cases[k] == "gone")
                Call("Command", 12, 0, Vector2.zero, "delete");
        }
        caseHeld = held;
        if (held)
            caseTarget = caseFrom + MousePath(cases[k], age);
        else
            AccessTools.Field(st, "intent").SetValue(s, -1);
        AccessTools.Method(st, "TrackDrag")?.Invoke(s, new object[] { caseTarget, held, turning, turn });
        if (Time.unscaledTime >= next || edge)
        {
            next = Time.unscaledTime + 1f / 60;
            AccessTools.Field(st, "turn").SetValue(s, turn);
            Call("SendPointer", caseTarget, (byte)(held ? turning ? 17 : 1 : 0), held ? CaseItem(k) : -1, held ? casePart : 0,
                 edge);
        }
        return false;
    }
    IEnumerator Drag()
    {
        dragTape = new BinaryWriter(new BufferedStream(File.Create("drag.bin"), 1 << 20));
        var trust = AccessTools.Property(st, "DragTrust");
        var cost = AccessTools.Property(st, "ReplayCost");
        var costs = new float[cases.Length];
        var ahead = AccessTools.Field(st, "inputOffset");
        var lost = Enumerable.Range(1, DragItems).Where(i => !Items.Contains(i)).ToArray();
        if (lost.Length > 0)
            Log.LogError("LAB missing " + string.Join(",", lost) + " of " + string.Join(",", Items.Keys.Cast<int>()) +
                         " repairs=" + AccessTools.Field(st, "repairs").GetValue(s) + " clock=" + clock);
        while (lost.Any(i => !Items.Contains(i)) && clock < 0)
            yield return null;
        if (Environment.GetEnvironmentVariable("PLAYLINK_JOIN") != null)
        {
            Log.Log("LAB finished");
            Application.Quit();
            yield break;
        }
        foreach (int i in new[] { 1, 2, 3 })
            Log.Log("LAB drag item " + i + " " + string.Join(",", Get<Rigidbody2D[]>(Items[i], "bodies").Select(b => b.name + "=" + b.mass)));
        // A guest can be sent the whole world twice while it joins and has to stay connected.
        if (host)
            foreach (int id in ((IDictionary)Field("peers")).Keys.Cast<int>().ToArray())
                Call("SendFullWorldTo", id);
        for (int i = 0; i < 4; i++)
        {
            yield return Wait(-1.6 + i * .2);
            if (!host && i == 0)
            {
                Call("RequestWire", 0, 7, 0, Vector2.zero, 14, 0, Vector2.zero);
                Call("RequestWire", 0, 11, 0, Vector2.zero, CutHolder, 0, Vector2.zero);
            }
            if (!host && i > 0)
                {
                Call("RequestWire", 2, 8, 0, Vector2.zero, 14 + i, 0, Vector2.zero);
                Call("RequestWire", 0, 13, 1, Vector2.zero, 20 + i, 1, Vector2.zero);
            }
        }
        double end = DragHalf + (cases.Length - FirstRound) * CaseTime;
        while (clock < end)
        {
            yield return new WaitForEndOfFrame();
            double t = FrameClock;
            int k = CaseAt(t);
            if (k < 0 || !Items.Contains(CaseItem(k)))
                continue;
            // The host has no mouse of the guest to write down, so its rows only carry the bodies.
            dragTape.Write(t);
            dragTape.Write(k);
            dragTape.Write(caseHeld);
            dragTape.Write(casePart);
            dragTape.Write(caseTarget.x);
            dragTape.Write(caseTarget.y);
            if (cost != null && !host)
                costs[k] = Mathf.Max(costs[k], (float)cost.GetValue(s));
            dragTape.Write(trust == null ? 0 : (float)trust.GetValue(s));
            dragTape.Write(ahead == null ? 0 : (float)ahead.GetValue(s) + Time.unscaledTime);
            var bodies = Get<Rigidbody2D[]>(Items[CaseItem(k)], "bodies");
            dragTape.Write(bodies.Length);
            foreach (var b in bodies)
            {
                var p = b ? b.transform : null;
                dragTape.Write(p ? p.position.x : 0);
                dragTape.Write(p ? p.position.y : 0);
                dragTape.Write(p ? p.eulerAngles.z : 0);
            }
        }
        dragTape.Close();
        if (host)
            File.WriteAllText("drag.done", "");
        yield return Wait(end + 1.5);
        if (!host)
            CompareDrags();
        Log.Log("LAB drag cost " + string.Join(" ", costs.Select((c, i) => cases[i] + "=" + c.ToString("0.00", CultureInfo.InvariantCulture))));
        Log.Log("LAB drag wires=" + Prop("WireCount"));
    }
    class DragRow
    {
        public double t;
        public bool held;
        public Vector2 grabbed;
    }
    static List<DragRow>[] DragTape(string file, int[] part)
    {
        var rows = cases.Select(c => new List<DragRow>()).ToArray();
        using (var r = new BinaryReader(new BufferedStream(File.OpenRead(file), 1 << 20)))
            while (r.BaseStream.Position < r.BaseStream.Length)
            {
                var row = new DragRow { t = r.ReadDouble() };
                int k = r.ReadInt32();
                row.held = r.ReadBoolean();
                int own = r.ReadInt32();
                for (int i = 0; i < 4; i++)
                    r.ReadSingle();
                // Only the guest knows which part is held.
                if (row.held)
                    part[k] = own;
                for (int i = 0, n = r.ReadInt32(); i < n; i++)
                {
                    var p = new Vector2(r.ReadSingle(), r.ReadSingle());
                    r.ReadSingle();
                    if (i == part[k])
                        row.grabbed = p;
                }
                rows[k].Add(row);
            }
        return rows;
    }
    // The guest should show at once what the host's physics makes of the same mouse movement one trip later.
    static void CompareDrags()
    {
        if (!File.Exists("../host/drag.done"))
        {
            Log.LogError("LAB no host recording");
            return;
        }
        var part = new int[cases.Length];
        DragTape("drag.bin", part);
        var seen = DragTape("drag.bin", part);
        var real = DragTape("../host/drag.bin", part);
        for (int k = 0; k < cases.Length; k++)
        {
            double trip = k < FirstRound ? .05 : .09, sum = 0, start = -1, leap = 0;
            int n = 0, at = 0;
            var held = seen[k].Where(r => r.held).ToArray();
            for (int i = 0; i < held.Length; i++)
            {
                double t = held[i].t + trip;
                while (at + 2 < real[k].Count && real[k][at + 1].t <= t)
                    at++;
                if (at + 1 >= real[k].Count)
                    break;
                var a = real[k][at];
                var b = real[k][at + 1];
                var truth = Vector2.Lerp(a.grabbed, b.grabbed, (float)((t - a.t) / (b.t - a.t)));
                sum += (truth - held[i].grabbed).sqrMagnitude;
                n++;
                if (start < 0 && (held[i].grabbed - held[0].grabbed).magnitude > .02f)
                    start = held[i].t - held[0].t;
                if (i > 1 && held[i].t - held[i - 1].t < .02 && held[i - 1].t - held[i - 2].t < .02)
                    leap = Math.Max(leap, ((held[i].grabbed - held[i - 1].grabbed) - (held[i - 1].grabbed - held[i - 2].grabbed)).magnitude);
            }
            Log.Log(string.Format(CultureInfo.InvariantCulture, "LAB drag k={0} {1} error={2:0.000} start={3:0} leap={4:0.00}", k,
                                  cases[k], Math.Sqrt(sum / Math.Max(1, n)), start * 1000, leap));
        }
    }
}

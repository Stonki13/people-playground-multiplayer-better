using System;
using System.IO;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;
using HarmonyLib;
using Log = UnityEngine.Debug;

// Second scenario: every wire type on moving, rotating bodies, smoothness of remote motion, then a ragdoll
// that is shot, hit by launcher projectiles and dragged. The host pauses and both players compare the whole
// world.
public partial class Lab
{
    const int Gun = 1, Launcher = 2, FirstPair = 3, Kinds = 10;
    static readonly Vector2 offA = new Vector2(.2f, .1f), offB = new Vector2(-.15f, .12f);
    static readonly double[] cuts = { 7.5, 13, 26 };
    static int human;
    static bool hotfixDragReleased;
    static double hotfixDragStart = -1;
    static Vector2 hotfixDragTarget = new Vector2(0, 9);
    static Vector2 grabbed;
    static IDictionary Items => (IDictionary)Field("items");
    static T Get<T>(object item, string name) => (T)AccessTools.Field(item.GetType(), name).GetValue(item);
    static float Height(double t) => 12 + 2.5f * Mathf.Sin((float)t * 3);
    static float Tilt(double t) => 40 * Mathf.Sin((float)t * 2);
    static SpawnableAsset Find(Func<GameObject, bool> match) =>
        Resources.FindObjectsOfTypeAll<SpawnableAsset>()
            .Where(a => a && a.Prefab && match(a.Prefab) && (bool)(UnityEngine.Object)Call("Lookup", a.name))
            .OrderBy(a => a.name, StringComparer.Ordinal)
            .First();
    static Rigidbody2D Place(SpawnableAsset asset, Vector2 p)
    {
        var root = (GameObject)Call("Create", asset, p, false);
        foreach (var b in root.GetComponentsInChildren<Rigidbody2D>())
            b.bodyType = RigidbodyType2D.Kinematic;
        return root.GetComponent<Rigidbody2D>();
    }
    static void BuildWorld()
    {
        var gun =
            Find(p => p.GetComponent<FirearmBehaviour>() && p.GetComponent<FirearmBehaviour>().Automatic);
        var launcher = Find(p => p.GetComponent<ProjectileLauncherBehaviour>());
        Log.Log("LAB using " + gun.name + " and " + launcher.name);
        Place(gun, new Vector2(-9, 8));
        Place(launcher, new Vector2(9, 8));
        var pistol = CatalogBehaviour.Main.GetSpawnable("Pistol");
        for (int i = 0; i < Kinds; i++)
        {
            Place(pistol, new Vector2(30 + i * 8, 12));
            Place(pistol, new Vector2(33 + i * 8, 12));
        }
    }
    static void Aim(Rigidbody2D body, Vector2 direction, Vector2 target)
    {
        body.transform.Rotate(0, 0,
                              Vector2.SignedAngle(direction, target - (Vector2)body.transform.position));
        Physics2D.SyncTransforms();
    }
    static bool WorldPointer()
    {
        double t = clock;
        if (!host && hotfixDragStart > 0 && t >= hotfixDragStart && t < hotfixDragStart + 1.4)
        {
            if (Time.unscaledTime >= next && (int)Field("intent") > 0)
            {
                next = Time.unscaledTime + 1f / 60;
                Call("SendPointer", hotfixDragTarget, (byte)1, (int)Field("intent"), 0, false);
            }
            return false;
        }
        if (!host && hotfixDragStart > 0 && t >= hotfixDragStart + 1.4 && !hotfixDragReleased)
        {
            hotfixDragReleased = true;
            AccessTools.Field(st, "intent").SetValue(s, -1);
            Call("SendPointer", hotfixDragTarget, (byte)0, -1, 0, true);
            return false;
        }
        if (!host && ((t >= 56 && t < 58) || (t >= 60 && t < 62)))
        {
            if (Time.unscaledTime >= next && (int)Field("intent") > 0)
            {
                next = Time.unscaledTime + 1f / 60;
                Call("SendPointer", t >= 60 ? new Vector2(6, 10) : new Vector2(-4, 7), (byte)1,
                     (int)Field("intent"), 0, false);
            }
            return false;
        }
        if (!host && t >= 58 && (int)Field("intent") >= 0)
            AccessTools.Field(st, "intent").SetValue(s, -1);
        bool down = !host && human > 0 && t >= 25 && t < 28;
        bool edge = down != prevDown;
        if (edge && down)
        {
            grabbed = Root(human).GetComponentsInChildren<Rigidbody2D>()[0].transform.position;
            Call("Command", human, 0, grabbed, "grab");
        }
        prevDown = down;
        if (Time.unscaledTime >= next || edge)
        {
            next = Time.unscaledTime + 1f / 60;
            Call("SendPointer", grabbed + new Vector2(down ? Mathf.Min(4, (float)(t - 25) * 1.6f) : 0, 0),
                 down ? (byte)1 : (byte)0, down ? human : -1, 0, edge);
        }
        return false;
    }
    static float WireGap()
    {
        var lines = (Dictionary<int, LineRenderer>)Field("lines");
        float worst = 0;
        for (int i = 0; i < Kinds; i++)
        {
            Vector2 a = Root(FirstPair + i * 2).transform.TransformPoint(offA),
                    b = Root(FirstPair + i * 2 + 1).transform.TransformPoint(offB);
            float best = float.MaxValue;
            foreach (var line in lines.Values)
            {
                Vector2 s = line.GetPosition(0), e = line.GetPosition(line.positionCount - 1);
                best = Mathf.Min(best, Mathf.Max(Vector2.Distance(a, s), Vector2.Distance(b, e)),
                                 Mathf.Max(Vector2.Distance(a, e), Vector2.Distance(b, s)));
            }
            worst = Mathf.Max(worst, best);
        }
        return worst;
    }
    // Fits a delayed copy of the host's sine. What is left over is judder the guest can see.
    static string Smoothness(List<Vector2> path)
    {
        double ss = 0, sc = 0, cc = 0, ys = 0, yc = 0;
        foreach (var p in path)
        {
            double s = Math.Sin(p.x * 3), c = Math.Cos(p.x * 3), y = p.y - 12;
            ss += s * s;
            sc += s * c;
            cc += c * c;
            ys += y * s;
            yc += y * c;
        }
        double det = ss * cc - sc * sc, A = (ys * cc - yc * sc) / det, B = (yc * ss - ys * sc) / det;
        double sum = 0, max = 0, step = 0;
        for (int i = 0; i < path.Count; i++)
        {
            double e = Math.Abs(path[i].y - 12 - A * Math.Sin(path[i].x * 3) - B * Math.Cos(path[i].x * 3));
            sum += e * e;
            max = Math.Max(max, e);
            if (i > 0 && path[i].x > path[i - 1].x)
                step =
                    Math.Max(step, Math.Abs(path[i].y - path[i - 1].y) - 7.5 * (path[i].x - path[i - 1].x));
        }
        return string.Format(CultureInfo.InvariantCulture,
                             "samples={0} delay={1:0} rms={2:0.0000} max={3:0.0000} jump={4:0.0000}",
                             path.Count, Math.Atan2(-B, A) / 3 * 1000, Math.Sqrt(sum / path.Count), max,
                             step);
    }
    static List<string> Describe()
    {
        var rows = new List<string>();
        var c = CultureInfo.InvariantCulture;
        foreach (int id in Items.Keys.Cast<int>().OrderBy(x => x))
        {
            object item = Items[id];
            var bodies = Get<Rigidbody2D[]>(item, "bodies");
            var limbs = Get<LimbBehaviour[]>(item, "limbs");
            var parts = Get<PhysicalBehaviour[]>(item, "parts");
            for (int i = 0; i < bodies.Length; i++)
            {
                string key = id + ":" + i + ":" + Get<GameObject>(item, "root").name + "|";
                if (!bodies[i])
                {
                    rows.Add(key + "gone");
                    continue;
                }
                var t = bodies[i].transform;
                var limb = limbs[i];
                string state = "alive" + (parts[i] && parts[i].OnFire ? " fire" : "") +
                               (parts[i] && parts[i].isDisintegrated ? " dust" : "") +
                               (limb && limb.Broken ? " broken" : "") +
                               (limb && limb.IsDismembered ? " cut" : "");
                var values = new List<float> { t.position.x, t.position.y, Mathf.Repeat(t.eulerAngles.z, 360),
                                               limb ? Mathf.Max(0, limb.Health) : 0 };
                var skin = limb ? limb.SkinMaterialHandler : null;
                for (int j = 0; skin && j < skin.currentDamagePointCount; j++)
                {
                    var p = skin.damagePoints[j];
                    values.AddRange(new[] { p.x, p.y, p.z, p.w });
                }
                rows.Add(key + state + "|" + string.Join(" ", values.Select(v => v.ToString("R", c))));
            }
        }
        rows.Add("shots " + Field("shots") + "|");
        rows.Add("impacts " + Field("impacts") + "|");
        rows.Add("missiles " + ((IDictionary)Field("missiles")).Count + "|");
        rows.Add("wires " + Prop("WireCount") + "|");
        return rows;
    }
    static void Compare(string[] a, List<string> b)
    {
        int bad = 0, wounds = 0;
        float position = 0, angle = 0, health = 0, wound = 0;
        for (int i = 0; i < Math.Max(a.Length, b.Count); i++)
        {
            string x = i < a.Length ? a[i] : "missing||", y = i < b.Count ? b[i] : "missing||";
            string[] l = x.Split('|'), r = y.Split('|');
            float[] u = Numbers(l), v = Numbers(r);
            bool same = l.Length == r.Length && l[0] == r[0] && l[1] == r[1] && u.Length == v.Length;
            for (int j = 0; same && j < u.Length; j++)
            {
                float d = j == 2 ? Mathf.Abs(Mathf.DeltaAngle(u[j], v[j])) : Mathf.Abs(u[j] - v[j]);
                if (j < 2)
                    position = Mathf.Max(position, d);
                else if (j == 2)
                    angle = Mathf.Max(angle, d);
                else if (j == 3)
                    health = Mathf.Max(health, d);
                else
                    wound = Mathf.Max(wound, d);
            }
            wounds += Math.Max(0, (u.Length - 4) / 4);
            if (same)
                continue;
            bad++;
            Log.Log("LAB differs host=" + l[0] + " " + l.ElementAtOrDefault(1) + " n=" + u.Length +
                    " guest=" + r[0] + " " + r.ElementAtOrDefault(1) + " n=" + v.Length);
        }
        Log.Log(string.Format(
            CultureInfo.InvariantCulture,
            "LAB world rows={0} differs={1} wounds={2} position={3:0.00000} angle={4:0.00000} " +
                "health={5:0.00000} wound={6:0.00000}",
            a.Length, bad, wounds, position, angle, health, wound));
        Log.Log("LAB totals " +
                string.Join(" ", b.Skip(b.Count - 4).Select(s => s.TrimEnd('|').Replace(' ', '='))));
    }
    static float[] Numbers(string[] row) =>
        row.Length < 3
            ? new float[0]
            : row[2].Split(' ').Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray();
    static void Raw(byte op, int id, int index)
    {
        var data = new byte[9];
        data[0] = op;
        BitConverter.GetBytes(id).CopyTo(data, 1);
        BitConverter.GetBytes(index).CopyTo(data, 5);
        send.Invoke(link, new object[] { data, false });
    }
    IEnumerator World()
    {
        for (int i = 0; i < Kinds; i++)
        {
            yield return Wait(i * .1);
            if (!host)
                Call("RequestWire", i, FirstPair + i * 2, 0, offA, FirstPair + i * 2 + 1, 0, offB);
        }
        float gap = 0;
        int wires = 0;
        var path = new List<Vector2>();
        double[] from = { 4, 9.5, 15 };
        int window = 0;
        while (clock < 18.2)
        {
            double t = clock;
            if (host)
                for (int id = FirstPair; id < FirstPair + Kinds * 2; id++)
                {
                    var b = Root(id).GetComponent<Rigidbody2D>();
                    b.position = new Vector2(b.position.x, Height(t));
                    b.rotation = Tilt(t);
                }
            // Runs after every LateUpdate, when the guest has drawn both the bodies and the wires.
            yield return new WaitForEndOfFrame();
            if (host || t < 4)
                continue;
            wires = (int)Prop("WireCount");
            if (wires == Kinds)
                gap = Mathf.Max(gap, WireGap());
            if (window < 3 && t >= from[window])
            {
                path.Add(new Vector2((float)clock, Root(FirstPair).transform.position.y));
                if (t >= from[window] + 3)
                {
                    Log.Log("LAB motion k=" + window + " " + Smoothness(path));
                    path.Clear();
                    window++;
                }
            }
        }
        if (!host)
            Log.Log(string.Format(CultureInfo.InvariantCulture, "LAB wires={0} gap={1:0.00000}", wires, gap));
        yield return Wait(19);
        int before = (int)Prop("Count");
        if (!host)
            Call("Request", "Human", new Vector2(0, 8), false);
        while ((int)Prop("Count") == before && clock < 24)
            yield return null;
        human = Items.Keys.Cast<int>().Max();
        if (host)
        {
            var limbs = Root(human).GetComponentsInChildren<Rigidbody2D>();
            foreach (var b in limbs)
                b.gravityScale = 0;
            Vector2 target =
                limbs.Aggregate(Vector2.zero, (sum, b) => sum + (Vector2)b.transform.position) / limbs.Length;
            var gun = Root(Gun).GetComponent<FirearmBehaviour>();
            var launcher = Root(Launcher).GetComponent<ProjectileLauncherBehaviour>();
            Aim(gun.GetComponent<Rigidbody2D>(), gun.BarrelDirection, target);
            Aim(launcher.GetComponent<Rigidbody2D>(), launcher.GetBarrelDirection(), target);
        }
        yield return Wait(21);
        if (!host)
            Raw(6, Gun, 0);
        for (int i = 0; i < 40; i++)
        {
            yield return Wait(21.2 + i * .04);
            if (!host)
                Raw(12, Gun, 0);
        }
        for (int i = 0; i < 2; i++)
        {
            yield return Wait(23 + i * .5);
            if (!host)
                Raw(6, Launcher, 0);
        }
        yield return Wait(24.7);
        if (host && Root(human))
            foreach (var b in Root(human).GetComponentsInChildren<Rigidbody2D>())
                b.gravityScale = 1;
        yield return Wait(27.5);
        if (host && Root(human))
            Root(human).GetComponentInChildren<PhysicalBehaviour>().Ignite(true);
        // Ballistic spread can miss. Seed one reproducible wound before testing healing.
        if (host && Root(human))
        {
            var limb = Root(human).GetComponentInChildren<LimbBehaviour>();
            limb.SkinMaterialHandler.AddDamagePoint(DamageType.Bullet, limb.transform.position, 60f);
        }
        // Healing in the game scales wounds in place, so do the same and expect the guest to follow.
        yield return Wait(28.6);
        if (host && Root(human))
            foreach (var limb in Root(human).GetComponentsInChildren<LimbBehaviour>())
            {
                var skin = limb.SkinMaterialHandler;
                for (int i = 0; i < skin.currentDamagePointCount; i++)
                    skin.damagePoints[i].z *= .5f;
                skin.Sync();
            }
        yield return Wait(29.5);
        string report = Path.GetFullPath("../world.txt");
        if (host)
        {
            Global.main.TogglePaused();
            yield return Wait(30.5);
            File.WriteAllLines(report + ".tmp", Describe());
            File.Move(report + ".tmp", report);
        }
        yield return Wait(32.5);
        if (!host)
            Compare(File.ReadAllLines(report), Describe());
        yield return Wait(33);
    }
}

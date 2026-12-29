using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using UnityEngine;
using HarmonyLib;
using Log = UnityEngine.Debug;

// Third scenario: a host whose frame rate collapses, and builds that contain living people.
public partial class Lab
{
    static readonly bool builds = Environment.GetCommandLineArgs().Contains("-lab-builds");
    // Start, end, shortest frame and longest frame in milliseconds.
    static readonly int[][] slow = { new[] { 7, 14, 45, 60 }, new[] { 14, 22, 80, 130 },
                                     new[] { 33, 37, 60, 110 } };
    static readonly System.Random load = new System.Random(5);
    static ObjectState[] people;
    static readonly Stopwatch cost = new Stopwatch();
    static int costFrames;
    static bool sampleStateBytes;
    static float prevNext;
    static long stateBytesSum;
    static int stateBytesCount;

    static void Stall()
    {
        if (!(builds || feel) || !host || !armed)
            return;
        foreach (var s in feel ? slowFeel : slow)
            if (clock >= s[0] && clock < s[1])
                Thread.Sleep(load.Next(s[2], s[3]));
    }
    static StreamWriter arrivals;
    static void Arrival(float hostTime, float now) =>
        arrivals?.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:0.0000},{1:0.0000},{2:0.0000}", clock,
                                          hostTime, now));
    static void CostStart()
    {
        if (sampleStateBytes && host)
            prevNext = (float)Field("next");
        cost.Start();
    }
    static void CostStop()
    {
        cost.Stop();
        costFrames++;
        if (sampleStateBytes && host && (float)Field("next") != prevNext)
        {
            stateBytesSum += (int)Field("lastSnapshotBytes");
            stateBytesCount++;
        }
    }

    IEnumerator PreparePeople()
    {
        var human = CatalogBehaviour.Main.GetSpawnable("Human");
        var roots = Enumerable.Range(0, 3)
                        .Select(i => (GameObject)Call("Create", human, new Vector2(i * 3, 0), false))
                        .ToArray();
        // Stand them on the floor. A fall would hurt them before the test begins.
        yield return null;
        foreach (var root in roots)
        {
            var bodies = root.GetComponentsInChildren<Collider2D>();
            float feet = bodies.Min(b => b.bounds.min.y);
            float floor = Physics2D.RaycastAll(new Vector2(root.transform.position.x, 25), Vector2.down)
                              .Where(x => !x.transform.IsChildOf(root.transform) && !x.collider.isTrigger)
                              .Select(x => x.point.y)
                              .DefaultIfEmpty(feet)
                              .Max();
            Log.Log("LAB floor=" + floor);
            root.transform.position += new Vector3(0, floor - feet + .05f, 0);
        }
        Physics2D.SyncTransforms();
        yield return new WaitForSecondsRealtime(5);
        Log.Log("LAB saved " + string.Join(" ", roots.Select(Condition)));
        people = ObjectStateConverter.Convert(roots, Vector3.zero);
        foreach (var root in roots)
            Call("Erase", root);
        yield return null;
        CheckFormat();
        // The same builds without a session show what the game does on its own.
        if (host)
        {
            var spots = new[] { 12, 24, 48 };
            var control = spots.SelectMany(x => ObjectStateConverter.Convert(people, new Vector3(x, 0), x == 24))
                              .ToArray();
            yield return new WaitForSecondsRealtime(6);
            Log.Log("LAB control " + string.Join(" ", control.Select(c => c ? Condition(c) : "gone")));
            foreach (var root in control.Where(c => c))
                Call("Erase", root);
            yield return null;
        }
    }
    static string Condition(GameObject root)
    {
        var person = root.GetComponent<PersonBehaviour>();
        var blood = root.GetComponentsInChildren<CirculationBehaviour>();
        var head = person.Limbs.FirstOrDefault(l => l && l.HasBrain) ?? person.Limbs[0];
        return string.Format(CultureInfo.InvariantCulture, "{0}:{1:0.00}:{2:0.00}",
                             person.IsAlive() ? "alive" : "dead", blood.Average(b => b.TotalLiquidAmount),
                             person.Consciousness) +
               (person.IsAlive() ? ""
                                 : string.Format(CultureInfo.InvariantCulture,
                                                 "(x={0:0} y={1:0} health={2:0} oxygen={3:0.0} broken={4} cut={5})",
                                                 head.transform.position.x, head.transform.position.y, head.Health,
                                                 person.OxygenLevel, person.Limbs.Count(l => l && l.Broken),
                                                 person.Limbs.Count(l => l && l.IsDismembered)));
    }
    // Every saved value has to survive the trip from a guest to the host.
    static void CheckFormat()
    {
        var packed = (byte[])AccessTools.Method(st, "SerializeObjectStates").Invoke(null, new object[] { people });
        var raw = (byte[])AccessTools.Method(st, "DecompressBuild").Invoke(null, new object[] { packed });
        var args = new object[] { new BinaryReader(new MemoryStream(raw)), people.Length, 0, 0, 0, 0, 0, 0 };
        var copy = (ObjectState[])AccessTools.Method(st, "ReadObjectStates").Invoke(null, args);
        var lost = new HashSet<string>();
        for (int i = 0; i < people.Length; i++)
        {
            Lost(people[i].RootComponentData, copy[i].RootComponentData, lost);
            foreach (var pair in people[i].ChildComponentData)
                Lost(pair.Value, copy[i].ChildComponentData[pair.Key], lost);
        }
        Log.Log("LAB format lost=" + lost.Count + " " + string.Join(" ", lost.OrderBy(x => x)));
        // The same question for everything else a build may contain.
        var classify = AccessTools.Method(st, "ClassifyScalarType");
        var kinds = new SortedDictionary<string, string>();
        foreach (var type in ObjectStateTypeList.AllowedComponentTypes)
            foreach (var f in ReflectionCache.GetFields(
                         type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (!ReflectionCache.ShouldSerialiseMember(f) || !ReflectionCache.IsSerialisableType(f.FieldType))
                    continue;
                var t = f.FieldType.IsArray ? f.FieldType.GetElementType() : f.FieldType;
                if (Convert.ToInt32(classify.Invoke(null, new object[] { Nullable.GetUnderlyingType(t) ?? t })) == 0)
                    kinds[f.FieldType.FullName] = type.Name + "." + f.Name;
            }
        Log.Log("LAB unsupported=" + kinds.Count + " " +
                string.Join(" ", kinds.Select(k => k.Key + "@" + k.Value)));
    }
    static void Lost(MonoBehaviourPrototype[] a, MonoBehaviourPrototype[] b, HashSet<string> lost)
    {
        for (int i = 0; i < a.Length; i++)
        {
            foreach (var key in a[i].storedFields.Keys)
                // Not-a-number is the default for these and is left out on purpose.
                if (!b[i].storedFields.ContainsKey(key) &&
                    !(a[i].storedFields[key] is float f && float.IsNaN(f)))
                    lost.Add(a[i].Type.Name + "." + key);
            foreach (var key in a[i].storedProperties.Keys)
                if (!b[i].storedProperties.ContainsKey(key))
                    lost.Add(a[i].Type.Name + "." + key);
        }
    }
    static string Motion(List<Vector2> path)
    {
        // Frames in which a body that should clearly be moving did not move at all.
        int frozen = 0, moving = 0;
        string fit = Smoothness(path);
        float lag = float.Parse(fit.Split(new[] { "delay=" }, StringSplitOptions.None)[1].Split(' ')[0],
                                CultureInfo.InvariantCulture) / 1000;
        for (int i = 1; i < path.Count; i++)
        {
            float expected = 7.5f * Mathf.Abs(Mathf.Cos((path[i].x - lag) * 3)) * (path[i].x - path[i - 1].x);
            if (expected < .02f)
                continue;
            moving++;
            if (Mathf.Abs(path[i].y - path[i - 1].y) < .001f)
                frozen++;
        }
        return fit + string.Format(CultureInfo.InvariantCulture, " frozen={0:0.000}",
                                                frozen / (float)Math.Max(1, moving));
    }
    static void Paste(float x, bool flip)
    {
        if (host)
        {
            ObjectStateConverter.Convert(people, new Vector3(x, 0), flip);
            return;
        }
        Global.main.MousePosition = new Vector3(x, 0, 0);
        CatalogBehaviour.Main.SelectedContraptionMetaData = null;
        AccessTools.Method(typeof(CatalogBehaviour), "Spawn", new[] { typeof(Contraption), typeof(bool) })
            .Invoke(CatalogBehaviour.Main, new object[] { new Contraption(people), flip });
    }
    static void Living(string when)
    {
        var rows = Items.Values.Cast<object>()
                       .Select(x => Get<GameObject>(x, "root"))
                       .Where(r => r && r.GetComponent<PersonBehaviour>())
                       .ToArray();
        int alive = rows.Count(r => r.GetComponent<PersonBehaviour>().IsAlive());
        Log.Log("LAB people " + when + " alive=" + alive + "/" + rows.Length + " " +
                string.Join(" ", rows.Select(Condition)));
    }
    IEnumerator Builds()
    {
        double[] from = { 3, 9, 16, 25 }, to = { 6.5, 13.8, 21.8, 28 };
        var path = new List<Vector2>();
        int window = 0;
        var trace = new StreamWriter("trace.csv");
        arrivals = new StreamWriter("arrivals.csv");
        new Harmony("playlink.qa.builds")
            .Patch(AccessTools.Method(AccessTools.TypeByName("PlayLink.Playback"), "Arrived"),
                   prefix: new HarmonyMethod(typeof(Lab), "Arrival"));
        while (clock < 28.5)
        {
            double t = clock;
            if (host)
            {
                var b = Root(1).GetComponent<Rigidbody2D>();
                b.position = new Vector2(b.position.x, Height(t));
            }
            yield return new WaitForEndOfFrame();
            var play = Field("playback");
            trace.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:0.0000},{1:0.0000},{2:0.0000},{3:0.0000},{4:0.0000}",
                                          clock, Time.unscaledTime, Root(1).transform.position.y,
                                          AccessTools.Property(play.GetType(), "Head").GetValue(play),
                                          Prop("PlaybackDelay")));
            if (host || window > 3 || t < from[window])
                continue;
            path.Add(new Vector2(FrameClock, Root(1).transform.position.y));
            if (t < to[window])
                continue;
            Log.Log("LAB lowfps k=" + window + " " + Motion(path) + string.Format(
                    CultureInfo.InvariantCulture, " buffer={0:0}", 1000 * (float)Prop("PlaybackDelay")));
            path.Clear();
            window++;
        }
        trace.Close();
        arrivals.Close();
        arrivals = null;
        yield return Wait(29);
        if (host)
            Paste(12, false);
        yield return Wait(30);
        if (!host)
            Paste(24, false);
        yield return Wait(31);
        if (!host)
            Paste(36, true);
        yield return Wait(34);
        if (host)
            Paste(48, false);
        yield return Wait(35);
        if (!host)
            Paste(60, false);
        yield return Wait(44);
        Living("settled");
        if (host)
            for (int i = 0; i < 4; i++)
                Paste(18 + i * 12, false);
        yield return Wait(47);
        cost.Reset();
        costFrames = 0;
        stateBytesSum = 0;
        stateBytesCount = 0;
        sampleStateBytes = true;
        var crowdPath = new List<Vector2>();
        float began = Time.unscaledTime;
        while (clock < 52)
        {
            double t = clock;
            if (host)
            {
                var b = Root(1).GetComponent<Rigidbody2D>();
                b.position = new Vector2(b.position.x, Height(t));
            }
            yield return new WaitForEndOfFrame();
            if (!host && t >= 47.5)
                crowdPath.Add(new Vector2(FrameClock, Root(1).transform.position.y));
        }
        sampleStateBytes = false;
        int bodies = Items.Values.Cast<object>().Sum(x => Get<Rigidbody2D[]>(x, "bodies").Length);
        double avgStateBytes = stateBytesCount > 0 ? (double)stateBytesSum / stateBytesCount : -1;
        Log.Log(string.Format(CultureInfo.InvariantCulture,
                              "LAB load bodies={0} playlink={1:0.00} frame={2:0.00} stateBytes={3:0}",
                              bodies, cost.Elapsed.TotalMilliseconds / Math.Max(1, costFrames),
                              1000 * (Time.unscaledTime - began) / Math.Max(1, costFrames), avgStateBytes));
        if (!host)
        {
            string fit = Smoothness(crowdPath);
            float rms = float.Parse(fit.Split(new[] { "rms=" }, StringSplitOptions.None)[1].Split(' ')[0],
                                    CultureInfo.InvariantCulture);
            Log.Log(string.Format(CultureInfo.InvariantCulture, "LAB crowd posErr={0:0.0000} {1}", rms, fit));
        }
        // What the solver setting costs the host with the same scene.
        int normal = Physics2D.velocityIterations, limit = Application.targetFrameRate;
        Application.targetFrameRate = -1;
        foreach (int steps in new[] { 32, 199, 32, 199 })
        {
            Physics2D.velocityIterations = Physics2D.positionIterations = steps;
            yield return new WaitForSecondsRealtime(.3f);
            float start = Time.realtimeSinceStartup, game = Time.time;
            int frames = Time.frameCount;
            yield return new WaitForSecondsRealtime(1.5f);
            float ms = 1000 * (Time.realtimeSinceStartup - start);
            Log.Log(string.Format(CultureInfo.InvariantCulture, "LAB solver={0} fps={1:0} speed={2:0.00}", steps,
                                  1000 * (Time.frameCount - frames) / ms, 1000 * (Time.time - game) / ms));
        }
        Physics2D.velocityIterations = Physics2D.positionIterations = normal;
        Application.targetFrameRate = limit;
    }
}

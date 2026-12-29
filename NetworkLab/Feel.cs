using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEngine;
using HarmonyLib;
using Log = UnityEngine.Debug;

// Fourth scenario: ragdolls and loose objects thrown around by the real physics. Both sides record every body
// on every frame, so the guest can be compared with what the host showed at the same moment.
public partial class Lab
{
    static readonly bool feel = Environment.GetCommandLineArgs().Contains("-lab-feel");
    const int Creeper = 1, Pulsed = 2, Scaled = 3;
    static readonly int[][] slowFeel = { new[] { 12, 19, 45, 60 }, new[] { 19, 26, 80, 130 } };
    static BinaryWriter tape;

    static void BuildFeel()
    {
        var pistol = CatalogBehaviour.Main.GetSpawnable("Pistol");
        for (int i = 0; i < 3; i++)
            Place(pistol, new Vector2(4 + i * 4, 18));
        var human = CatalogBehaviour.Main.GetSpawnable("Human");
        for (int i = 0; i < 9; i++)
            Call("Create", human, new Vector2(4 + i * 5, 4 + i % 3 * 5), false);
        var names = Resources.FindObjectsOfTypeAll<SpawnableAsset>()
                        .Where(a => a && a.Prefab && a.Prefab.GetComponentsInChildren<Rigidbody2D>(true).Length == 1 &&
                                    (a.name.Contains("Cube") || a.name.Contains("Wheel") || a.name.Contains("Brick") ||
                                     a.name.Contains("Ball")) &&
                                    (bool)(UnityEngine.Object)Call("Lookup", a.name))
                        .OrderBy(a => a.name, StringComparer.Ordinal)
                        .Take(8)
                        .ToArray();
        Log.Log("LAB loose " + string.Join(",", names.Select(a => a.name)));
        for (int i = 0; i < 8 && names.Length > 0; i++)
            Call("Create", names[i % names.Length], new Vector2(6 + i * 5, 14), false);
    }
    static void Record()
    {
        tape.Write(clock);
        var rows = new List<KeyValuePair<int, Vector3>>();
        foreach (DictionaryEntry pair in Items)
        {
            var bodies = Get<Rigidbody2D[]>(pair.Value, "bodies");
            for (int i = 0; i < bodies.Length; i++)
                if (bodies[i])
                {
                    var t = bodies[i].transform;
                    rows.Add(new KeyValuePair<int, Vector3>(
                        (int)pair.Key * 256 + i, new Vector3(t.position.x, t.position.y, t.eulerAngles.z)));
                }
        }
        tape.Write(rows.Count);
        foreach (var row in rows)
        {
            tape.Write(row.Key);
            tape.Write(row.Value.x);
            tape.Write(row.Value.y);
            tape.Write(row.Value.z);
        }
    }
    static void Throw(System.Random random)
    {
        foreach (DictionaryEntry pair in Items)
        {
            if ((int)pair.Key <= Scaled)
                continue;
            var root = Get<GameObject>(pair.Value, "root");
            float x = root.transform.position.x;
            var speed = new Vector2((x > 45 ? -1 : x < 8 ? 1 : random.Next(2) * 2 - 1) * random.Next(2, 9),
                                    random.Next(5, 13));
            foreach (var b in Get<Rigidbody2D[]>(pair.Value, "bodies"))
                if (b)
                {
                    b.velocity = speed;
                    b.angularVelocity = random.Next(-200, 200);
                }
        }
    }
    static List<KeyValuePair<double, Dictionary<int, Vector2>>> Tape(string file)
    {
        var frames = new List<KeyValuePair<double, Dictionary<int, Vector2>>>();
        using (var r = new BinaryReader(new BufferedStream(File.OpenRead(file), 1 << 20)))
            while (r.BaseStream.Position < r.BaseStream.Length)
            {
                double t = r.ReadDouble();
                var rows = new Dictionary<int, Vector2>();
                for (int n = r.ReadInt32(); n > 0; n--)
                {
                    int key = r.ReadInt32();
                    rows[key] = new Vector2(r.ReadSingle(), r.ReadSingle());
                    r.ReadSingle();
                }
                frames.Add(new KeyValuePair<double, Dictionary<int, Vector2>>(t, rows));
            }
        return frames;
    }
    // How late the guest's picture is, and how far it is from what the host showed one network trip earlier.
    static void Compare()
    {
        if (!File.Exists("../host/feel.done"))
        {
            Log.LogError("LAB no host recording");
            return;
        }
        var real = Tape("../host/feel.bin");
        var seen = Tape("feel.bin");
        double[] from = { 3, 12.5, 19.5, 26.5 }, to = { 12, 19, 26, 32 }, trip = { .04, .04, .04, .09 };
        for (int k = 0; k < 4; k++)
        {
            var part = seen.Where(f => f.Key >= from[k] && f.Key < to[k]).Where((f, i) => i % 5 == 0).ToArray();
            double best = double.MaxValue, late = 0, error = 0;
            for (double age = 0; age < .4; age += .01)
            {
                double rms = Rms(real, part, age);
                if (rms < best)
                {
                    best = rms;
                    late = age;
                }
                if (Math.Abs(age - trip[k]) < .001)
                    error = rms;
            }
            Log.Log(string.Format(CultureInfo.InvariantCulture, "LAB late k={0} trip={1:0} late={2:0} error={3:0.000}", k,
                                  trip[k] * 1000, late * 1000, error));
        }
    }
    static double Rms(List<KeyValuePair<double, Dictionary<int, Vector2>>> real,
                      KeyValuePair<double, Dictionary<int, Vector2>>[] part, double age)
    {
        double sum = 0;
        int n = 0, at = 0;
        foreach (var frame in part)
        {
            double t = frame.Key - age;
            while (at + 2 < real.Count && real[at + 1].Key <= t)
                at++;
            var a = real[at];
            var b = real[at + 1];
            float u = Mathf.Clamp01((float)((t - a.Key) / (b.Key - a.Key)));
            foreach (var row in frame.Value)
                if (row.Key / 256 > Scaled && a.Value.TryGetValue(row.Key, out var p) &&
                    b.Value.TryGetValue(row.Key, out var q))
                {
                    sum += (Vector2.Lerp(p, q, u) - row.Value).sqrMagnitude;
                    n++;
                }
        }
        return Math.Sqrt(sum / Math.Max(1, n));
    }
    IEnumerator Feel()
    {
        tape = new BinaryWriter(new BufferedStream(File.Create("feel.bin"), 1 << 20));
        var random = new System.Random(11);
        double nextThrow = 1, nextPulse = 2;
        var pulsed = Root(Pulsed).GetComponent<PhysicalBehaviour>();
        while (clock < 32)
        {
            double t = clock;
            if (host)
            {
                Root(Creeper).GetComponent<Rigidbody2D>().velocity = new Vector2(.02f, 0);
                if (t >= nextThrow)
                {
                    nextThrow += 2.5;
                    Throw(random);
                }
                // Something that switches on and off again within one round trip.
                bool on = t >= nextPulse && t < nextPulse + .05;
                if (t >= nextPulse + .05)
                    nextPulse += .7;
                pulsed.Temperature = on ? 400 : PhysicalBehaviour.AmbientTemperature;
                bool frozen = pulsed.GetComponent<FreezeBehaviour>();
                if (on && !frozen)
                    pulsed.gameObject.AddComponent<FreezeBehaviour>();
                if (!on && frozen)
                    Destroy(pulsed.GetComponent<FreezeBehaviour>());
            }
            yield return new WaitForEndOfFrame();
            Record();
        }
        tape.Close();
        if (host)
            Root(Creeper).GetComponent<Rigidbody2D>().velocity = Vector2.zero;
        if (host)
            File.WriteAllText("feel.done", "");
        yield return Wait(33);
        if (!host)
            Compare();
        var perms = AccessTools.TypeByName("PlayLink.HostPerms");
        if (host)
            Call("SetPerm", Enum.Parse(perms, "AllowContextActions"), false);
        yield return Wait(35);
        var scaled = Root(Scaled).GetComponent<PhysicalBehaviour>();
        if (!host)
        {
            scaled.transform.localScale = new Vector3(3, 3, 1);
            Call("SendTargets", (byte)AccessTools.Field(st, "Resize").GetRawConstantValue(), new[] { scaled });
        }
        yield return Wait(37);
        Log.Log(string.Format(CultureInfo.InvariantCulture,
                              "LAB feel creeper={0:0.0000} temperature={1:0} frozen={2} scale={3:0.00}",
                              Root(Creeper).transform.position.x, pulsed.Temperature,
                              (bool)pulsed.GetComponent<FreezeBehaviour>(), scaled.transform.localScale.x));
        yield return Wait(37.5);
    }
}

using System;
using System.IO;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;
using BepInEx;
using HarmonyLib;
using System.Reflection;
using System.Threading;
using Log = UnityEngine.Debug;

[BepInPlugin("playlink.qa.internet", "Network lab", "1.0.0")]
public partial class Lab : BaseUnityPlugin
{
    static object s, link;
    static Type st, lt;
    static volatile bool armed;
    static bool host, prevDown;
    static long epoch;
    static long Now => DateTime.UtcNow.Ticks / 10000;
    static double clock => (Now - epoch) / 1000.0;
    // When this frame began. A frame that takes long to draw still shows the moment it was started for.
    static float FrameClock => (float)(clock - (Time.realtimeSinceStartup - Time.unscaledTime));
    static readonly bool world = Environment.GetCommandLineArgs().Contains("-lab-world");
    static string address => Environment.GetCommandLineArgs()
                                 .Where(a => a.StartsWith("-lab-address="))
                                 .Select(a => a.Substring(13))
                                 .DefaultIfEmpty("127.0.0.1")
                                 .First();
    static int profile => builds ? 0 : drag ? (clock < DragHalf ? 0 : 1) : feel ? (clock < 26 ? 0 : 1) : world ? (clock < 8.5  ? 0
                                   : clock < 14 ? 1
                                                : 2)
                                : Math.Max(0, Math.Min(2, (int)(clock / 13)));
    // Milliseconds left of the current total outage, or zero.
    static int Outage()
    {
        double left = builds || feel || drag ? 0
                      : world              ? cuts.Select(c => clock >= c ? c + .67 - clock : 0).Max()
                      : clock % 13 >= 1.55 ? 2.22 - clock % 13
                                           : 0;
        return (int)(Math.Max(0, left) * 1000);
    }
    static readonly int[] latency = { 40, 90, 150 }, jitter = { 15, 40, 80 }, loss = { 2, 6, 12 };
    static System.Random rng;
    static float next;
    static long tail;
    static int fastLost, retried, reordered, blackout, sent;
    static uint highest;
    static List<int> pings = new List<int>();
    static List<Tuple<long, byte[]>> pending = new List<Tuple<long, byte[]>>();
    static object Field(string name) => AccessTools.Field(st, name).GetValue(s);
    static object Prop(string name) => AccessTools.Property(st, name).GetValue(s);
    static object Call(string name, params object[] args) => AccessTools.Method(st, name).Invoke(s, args);
    static GameObject Root(int id) => (GameObject)Call("Root", id);
    static MethodInfo send;
    // Packets leave on their own thread, as they do on a real network, and not with the sender's next frame.
    [ThreadStatic] static bool deliver;
    static bool Queue(byte[] data, bool transient)
    {
        if (!armed || deliver)
            return true;
        int k = profile;
        long at = Now + latency[k] + rng.Next(-jitter[k], jitter[k] + 1);
        bool fast = (data[0] == 4 || data[0] == 49 || data[0] == 50 || data[0] == 51) && transient;
        int cut = Outage();
        sent++;
        if (cut > 0)
        {
            blackout++;
            if (fast)
            {
                fastLost++;
                return false;
            }
            at += cut;
        }
        int segments = (data.Length + 1199) / 1200;
        for (int i = 0; i < segments; i++)
        {
            if (rng.Next(100) >= loss[k])
                continue;
            if (fast)
            {
                fastLost++;
                return false;
            }
            retried++;
            at += Math.Max(100, latency[k] * 2);
            break;
        }
        if (!fast)
            at = tail = Math.Max(at, tail + 1);
        lock (pending)
            pending.Add(Tuple.Create(at, data));
        return false;
    }
    static bool Read(byte[] data)
    {
        if (data[0] == 250)
        {
            data[0] = 251;
            send.Invoke(link, new object[] { data, false });
            return false;
        }
        if (data[0] == 251)
        {
            pings.Add((int)(Now - BitConverter.ToInt64(data, 1)));
            return false;
        }
        if (data[0] == 4)
        {
            uint seq = BitConverter.ToUInt32(data, 1);
            if (seq < highest)
                reordered++;
            else
                highest = seq;
        }
        return true;
    }
    static bool Pointer()
    {
        if (!armed)
            return true;
        if (drag)
            return DragPointer();
        if (builds || feel)
            return false;
        if (world)
            return WorldPointer();
        double t = clock % 13;
        bool down = !host && clock >= 0 && t >= .5 && t < 4.2;
        float x = clock < 0 ? 0 : (float)profile * 4;
        if (!host)
            x += t < .5 ? 0 : t < 1.6 ? (float)((t - .5) * 1.8) : 4;
        bool edge = down != prevDown;
        if (edge && down)
            Call("Command", 1, 0, new Vector2(profile * 4, 7), "grab");
        prevDown = down;
        if (Time.unscaledTime >= next || edge)
        {
            next = Time.unscaledTime + 1f / 60;
            Call("SendPointer", new Vector2(x, 7), down ? (byte)1 : (byte)0, down ? 1 : -1, 0, edge);
        }
        return false;
    }
    static void MuteAudio()
    {
        AudioListener.volume = 0f;
        AudioListener.pause = true;
    }
    void Awake()
    {
        MuteAudio();
    }
    void Update()
    {
        MuteAudio();
        if (!armed)
            return;
        Stall();
    }
    static void Deliver()
    {
        deliver = true;
        var due = new List<byte[]>();
        while (true)
        {
            Thread.Sleep(1);
            lock (pending)
            {
                pending.Sort((a, b) => a.Item1.CompareTo(b.Item1));
                int n = pending.TakeWhile(p => p.Item1 <= Now).Count();
                due.AddRange(pending.Take(n).Select(p => p.Item2));
                pending.RemoveRange(0, n);
            }
            foreach (var data in due)
                send.Invoke(link, new object[] { data, false });
            due.Clear();
        }
    }
    IEnumerator Wait(double target)
    {
        while (clock < target)
            yield return null;
    }
    IEnumerator Start()
    {
        Application.runInBackground = true;
        yield return new WaitForSecondsRealtime(6);
        MapLoaderBehaviour.CurrentMap = MapRegistry.GetAllMaps().First(x => x.name == "Default");
        SceneManager.LoadScene(1);
        yield return new WaitForSecondsRealtime(5);
        st = AccessTools.TypeByName("PlayLink.Session");
        lt = AccessTools.TypeByName("PlayLink.Link");
        s = AccessTools.Field(st, "Main").GetValue(null);
        host = Application.dataPath.Contains("/host/");
        rng = new System.Random(host ? 241 : 197);
        string file = Path.GetFullPath("../invite.txt");
        send = AccessTools.Method(lt, "Send");
        var h = new Harmony("playlink.qa.internet");
        h.Patch(send, prefix: new HarmonyMethod(typeof(Lab), "Queue"));
        h.Patch(AccessTools.Method(st, "TickPointer"), prefix: new HarmonyMethod(typeof(Lab), "Pointer"));
        h.Patch(AccessTools.Method(st, "Read"), prefix: new HarmonyMethod(typeof(Lab), "Read"));
        if (builds)
        {
            yield return PreparePeople();
            h.Patch(AccessTools.Method(st, "LateUpdate"), prefix: new HarmonyMethod(typeof(Lab), "CostStart"),
                    postfix: new HarmonyMethod(typeof(Lab), "CostStop"));
        }
        if (host)
        {
            if (world)
                BuildWorld();
            if (feel)
                BuildFeel();
            if (drag)
                BuildDrag();
            if (builds)
                Place(CatalogBehaviour.Main.GetSpawnable("Pistol"), new Vector2(0, 12));
            for (int i = 0; i < 3 && !world && !builds && !feel && !drag; i++)
            {
                var root = (GameObject)Call("Create", CatalogBehaviour.Main.GetSpawnable("Pistol"),
                                            new Vector2(i == 0 ? 0 : 10 + i * 3, 7), false);
                var b = root.GetComponent<Rigidbody2D>();
                b.gravityScale = 0;
                if (i > 0)
                    b.bodyType = RigidbodyType2D.Kinematic;
            }
            Call("Begin", true, address);
            File.WriteAllText(file, (string)AccessTools.Field(lt, "Code").GetValue(Field("link")));
        }
        else
        {
            for (int i = 0; i < 250 && !File.Exists(file); i++)
                yield return new WaitForSecondsRealtime(.1f);
            Call("Begin", false, File.ReadAllText(file));
        }
        link = Field("link");
        for (int i = 0; i < 350 && (int)Prop("Count") < (builds ? 1 : world ? 22 : feel ? 20 : drag ? DragItems : 3); i++)
            yield return new WaitForSecondsRealtime(.1f);
        if ((int)Prop("Count") < (builds ? 1 : world ? 22 : feel ? 20 : drag ? DragItems : 3))
        {
            Log.LogError("LAB no connection");
            Application.Quit();
            yield break;
        }
        string gate = file + ".epoch";
        if (host)
        {
            epoch = Now + 2300;
            File.WriteAllText(gate, epoch.ToString());
        }
        else
        {
            while (!File.Exists(gate))
                yield return null;
            epoch = long.Parse(File.ReadAllText(gate));
        }
        armed = true;
        new Thread(Deliver) { IsBackground = true }.Start();
        Log.Log("LAB ready");
        if (world || builds || feel || drag)
        {
            if (drag)
                yield return Drag();
            else if (feel)
                yield return Feel();
            else if (builds)
                yield return Builds();
            else
            {
                yield return World();
                yield return Parity();
            }
            Log.Log("LAB finished");
            yield return new WaitForSecondsRealtime(.7f);
            Application.Quit();
            yield break;
        }
        for (int k = 0; k < 3; k++)
        {
            double t = k * 13;
            yield return Wait(t);
            fastLost = retried = reordered = blackout = sent = 0;
            pings.Clear();
            int initial = (int)Prop("Count"), shots = (int)Field("shots");
            for (int i = 0; i < 15; i++)
            {
                yield return Wait(t + .1 + i * .24);
                byte[] ping = new byte[9];
                ping[0] = 250;
                BitConverter.GetBytes(Now).CopyTo(ping, 1);
                send.Invoke(link, new object[] { ping, false });
            }
            yield return Wait(t + 4);
            var pos = Root(1).transform.position;
            Log.Log("LAB k=" + k + " hold=" + Prop("RemoteHold") + " pos=" + pos +
                    " error=" + Math.Abs(pos.x - (k + 1) * 4));
            for (int i = 0; i < 7; i++)
            {
                yield return Wait(t + 4.8 + i * .145);
                if (!host)
                    Call("Request", "Pistol", new Vector2(-10 + i, 5), false);
            }
            for (int i = 0; i < 6; i++)
            {
                yield return Wait(t + 6.6 + i * .115);
                if (!host)
                    Call("Command", 2, 0, Vector2.zero, "use");
            }
            yield return Wait(t + 8);
            if (!host)
                Call("RequestWire", 1, 2, 0, Vector2.zero, 3, 0, Vector2.zero);
            yield return Wait(t + 9.2);
            int wires = (int)Prop("WireCount");
            if (!host)
            {
                Call("CutAt", new Vector2(14.5f, 7));
                Destroy(Root(2));
            }
            yield return Wait(t + 11.5);
            pings.Sort();
            Log.Log("LAB k=" + k + " ms=" + string.Join(",", pings) + " sent=" + sent +
                    " dropped=" + fastLost + " retry=" + retried + " reordered=" + reordered +
                    " outage=" + blackout + " spawned=" + ((int)Prop("Count") - initial) + " fired=" +
                    ((int)Field("shots") - shots) + " wire=" + wires + " cut=" + Prop("WireCount") +
                    " repairs=" + Field("repairs") + " held=" + Prop("RemoteHold") +
                    " pos=" + Root(1).transform.position + " count=" + Prop("Count"));
        }
        yield return Wait(39);
        if (!host)
            Call("RequestWire", 1, 2, 0, Vector2.zero, 3, 0, Vector2.zero);
        yield return Wait(40.3);
        float max = 0;
        int samples = 0;
        double sum = 0;
        var errors = new List<float>();
        while (clock < 47.5)
        {
            if (host)
            {
                float y = 7 + Mathf.Sin((float)clock * 3) * 2.5f;
                for (int id = 2; id <= 3; id++)
                    Root(id).GetComponent<Rigidbody2D>().position = new Vector2(10 + id * 3, y);
            }
            else if (clock > 42 && (int)Prop("WireCount") == 1)
            {
                var lines = (Dictionary<int, LineRenderer>)Field("lines");
                var line = lines.Values.First();
                float dist = 0;
                foreach (int id in new[] { 2, 3 })
                {
                    var pos = Root(id).transform.position;
                    float d = Mathf.Min(Vector2.Distance(pos, line.GetPosition(0)),
                                        Vector2.Distance(pos, line.GetPosition(line.positionCount - 1)));
                    dist = Mathf.Max(d, dist);
                }
                samples++;
                sum += dist;
                max = Mathf.Max(max, dist);
                errors.Add(dist);
            }
            yield return null;
        }
        errors.Sort();
        if (!host)
            Log.Log("LAB dynamic samples=" + samples + " mean=" + sum / Math.Max(1, samples) +
                    " p95=" + errors.ElementAtOrDefault((int)(samples * .95f)) + " max=" + max);
        yield return Wait(49);
        Log.Log("LAB finished");
        yield return new WaitForSecondsRealtime(.7f);
        Application.Quit();
    }
}

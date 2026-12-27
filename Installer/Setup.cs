// PlayLink installer for the Steam game. No second game, startup shortcut or launch command.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly:AssemblyTitle("PlayLink Manager")]
[assembly:AssemblyProduct("PlayLink")]
[assembly:AssemblyVersion("2.10.0.0")]
[assembly:AssemblyFileVersion("2.10.0.0")]

static partial class Setup
{
    public const string Version = "2.10.0";
    const string GameHash = "D27C34AE29805CD1EBC4419F8C6BA3621357C7BA38FF16706FB6E85674DD1D97";
    const string LoaderHash = "F752CE4E838F4C305B9DA1404B6745F2CFF23B8BFD494F79F0C84D0A01F59B46";
    const string Url =
        "https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.2/BepInEx_win_x64_5.4.23.2.zip";
    const string Mod = @"Mods\PlayLink\", Plugin = Mod + @"plugins\PlayLink.dll",
                 Marker = Mod + "playlink.install";
    const string Ini = "doorstop_config.ini", Loader = "winhttp.dll";
    static string Hash(byte[] bytes)
    {
        using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes))
            .Replace("-", "");
    }
    internal static string Locate()
    {
        var steam =
            (string)Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        var roots = new List<string> { steam };
        string vdf = Path.Combine(steam, @"steamapps\libraryfolders.vdf");
        if (File.Exists(vdf))
            foreach (string line in File.ReadLines(vdf))
            {
                var match = Regex.Match(line, "\"path\"\\s+\"([^\"]+)\"");
                if (match.Success)
                    roots.Add(match.Groups[1].Value.Replace(@"\\", @"\"));
            }
        foreach (string root in roots)
        {
            var path = Path.Combine(root, @"steamapps\common\People Playground");
            if (File.Exists(Path.Combine(path, "People Playground.exe")))
                return path;
        }
        throw new Exception("Choose your Steam People Playground folder.");
    }
    static byte[] Resource(string name)
    {
        using (var input = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)) using (
            var output = new MemoryStream())
        {
            input.CopyTo(output);
            return output.ToArray();
        }
    }
    static Dictionary<string, byte[]> Package()
    {
        string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                    @"PlayLinkPPG\BepInEx-5.4.23.2.zip");
        byte[] zip = File.Exists(cache) ? File.ReadAllBytes(cache) : null;
        if (zip == null || Hash(zip) != LoaderHash)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            using (var client = new WebClient()) zip = client.DownloadData(Url);
        }
        if (Hash(zip) != LoaderHash)
            throw new IOException("BepInEx checksum mismatch. Installation stopped.");
        var files = new Dictionary<string, byte[]>();
        using (var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
        {
            foreach (var entry in archive.Entries)
            {
                string key = entry.FullName.Replace('/', '\\');
                if (key.StartsWith(@"BepInEx\core\") && key.EndsWith(".dll"))
                    key = Mod + @"core\" + entry.Name;
                else if (key != Loader && key != Ini)
                    continue;
                using (var data = new MemoryStream())
                {
                    using (var input = entry.Open()) input.CopyTo(data);
                    files.Add(key, data.ToArray());
                }
            }
        }
        files[Ini] = Encoding.ASCII.GetBytes(
            Encoding.ASCII.GetString(files[Ini]).Replace(@"BepInEx\core", Mod + "core"));
        files[Plugin] = Resource("PlayLink.dll");
        files[Mod + "README.md"] = Resource("README.md");
        files[Marker] = Encoding.ASCII.GetBytes("PlayLink Steam mod 1");
        return files;
    }
    static void CheckPath(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) &&
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Refusing to modify linked path " + path);
    }
    static void InstallFiles(string location, bool remove, byte[] payload)
    {
        string game = Path.GetFullPath(location ?? Locate());
        if (!File.Exists(Path.Combine(game, "People Playground.exe")))
            throw new Exception("Choose the folder containing People Playground.exe.");
        if (Running(game))
            throw new Exception("Close People Playground and try again.");
        if (!remove && Hash(File.ReadAllBytes(Path.Combine(
                           game, @"People Playground_Data\Managed\Assembly-CSharp.dll"))) != GameHash)
            throw new Exception("This version needs Steam build 27681857 (1.28.81).");
        foreach (string sub in new[] { "Mods", Mod, Mod + "core", Mod + "plugins", Marker, Ini, Loader,
                                       Plugin })
            CheckPath(Path.Combine(game, sub));
        var marker = Path.Combine(game, Marker);
        bool ours = File.Exists(marker) && File.ReadAllText(marker) == "PlayLink Steam mod 1";
        if (!ours && remove)
            throw new Exception("No direct PlayLink installation found.");
        if (!ours &&
            (Directory.Exists(Path.Combine(game, Mod)) || File.Exists(Path.Combine(game, Ini)) ||
             File.Exists(Path.Combine(game, Loader)) || Directory.Exists(Path.Combine(game, "BepInEx"))))
            throw new IOException("Existing mod loader or PlayLink folder found. Nothing was overwritten.");
        var files = Package();
        if (!remove)
            files[Plugin] = payload;
        var original = new Dictionary<string, byte[]>();
        foreach (var pair in files)
        {
            var path = Path.Combine(game, pair.Key);
            CheckPath(path);
            if (!File.Exists(path))
                continue;
            byte[] old = File.ReadAllBytes(path);
            if (pair.Key != Plugin && pair.Key != Mod + "README.md" && !old.SequenceEqual(pair.Value))
                throw new IOException("File conflict at " + pair.Key + ". Nothing was overwritten.");
            original.Add(path, old);
        }
        var touched = new List<string>();
        try
        {
            foreach (var pair in files.OrderBy(k => k.Key == Loader ? (remove ? -1 : 1) : 0))
            {
                string path = Path.Combine(game, pair.Key);
                if (remove)
                {
                    if (original.ContainsKey(path))
                    {
                        File.Delete(path);
                        touched.Add(path);
                    }
                }
                else
                {
                    if (original.ContainsKey(path) && original[path].SequenceEqual(pair.Value))
                        continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using (var output = new FileStream(
                               path, original.ContainsKey(path) ? FileMode.Create : FileMode.CreateNew,
                               FileAccess.Write))
                    {
                        touched.Add(path);
                        output.Write(pair.Value, 0, pair.Value.Length);
                    }
                }
            }
        }
        catch
        {
            touched.Reverse();
            foreach (string path in touched)
            {
                if (original.ContainsKey(path))
                    File.WriteAllBytes(path, original[path]);
                else
                    File.Delete(path);
            }
            throw;
        }
        // Keep generated config and logs available for reinstall. Leave a marker for that folder.
        if (remove && Directory.Exists(Path.Combine(game, Mod)))
            File.WriteAllBytes(marker, files[Marker]);
    }
    [STAThread]
    static int Main(string[] args)
    {
        CleanOldSelf();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            if (args.Contains("/quiet"))
            {
                string dir =
                    args.Where(x => x.StartsWith("/game=")).Select(x => x.Substring(6)).FirstOrDefault();
                if (args.Contains("/check"))
                {
                    var latest = Latest();
                    if (latest.Number >= new System.Version(Version))
                        VerifyDownload(latest);
                }
                else if (args.Contains("/rollback"))
                    Restore(dir ?? Locate());
                else if (args.Contains("/uninstall"))
                    RemoveMod(dir ?? Locate());
                else
                {
                    string targetDir = dir ?? Locate();
                    var latest = args.Contains("/update") ? Latest() : null;
                    if (latest != null && latest.Number > Bundled && HasManagerAsset(latest) &&
                        !GameMatches(targetDir) && SelfUpdateOnly(latest, targetDir))
                    {
                        var child = Process.Start(new ProcessStartInfo(
                            Assembly.GetExecutingAssembly().Location,
                            "/quiet /update /game=\"" + targetDir.TrimEnd('\\') + "\"") {
                                UseShellExecute = false
                            });
                        child.WaitForExit();
                        return child.ExitCode;
                    }
                    Update(targetDir, latest);
                }
            }
            else
                Application.Run(new Window(
                    args.Where(x => x.StartsWith("/game=")).Select(x => x.Substring(6)).FirstOrDefault(),
                    args.Contains("/queue")));
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }
}

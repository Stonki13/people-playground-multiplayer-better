using System;
using System.IO;
using System.Net;
using System.Linq;
using System.Threading;
using System.Reflection;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using SemVer = System.Version;

static partial class Setup
{
    const string Repo = "Stonki13/people-playground-multiplayer-better";
    const string Asset = "PlayLink-27681857.dll";
    const string ManagerAsset = "PlayLink-Manager.exe";
    internal const string Manager = Mod + "PlayLink-Manager.exe";
    const string Backup = Mod + "previous.bin";
    const string LegacyHash = "543C8A3F9E272FB95974BDB8FD9BB91DB5C7C88A56E3F13F353F87FE637154C0";
    internal static readonly SemVer Bundled = new SemVer(Version);
    public class Release
    {
        public string tag_name { get; set; }
        public bool prerelease { get; set; }
        public bool draft { get; set; }
        public Download[] assets { get; set; }
        public SemVer Number
        {
            get {
                return new SemVer(tag_name.Substring(1));
            }
        }
    }
    public class Download
    {
        public string name { get; set; }
        public string digest { get; set; }
        public int size { get; set; }
    }
    static byte[] Fetch(string address, int limit)
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        var uri = new Uri(address);
        for (int hops = 0; hops < 5; hops++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                !(uri.Host == "api.github.com" || uri.Host == "github.com" ||
                  uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Unexpected download location.");
            var req = (HttpWebRequest)WebRequest.Create(uri);
            req.UserAgent = "PlayLink-Manager/" + Version;
            req.Timeout = req.ReadWriteTimeout = 15000;
            req.AllowAutoRedirect = false;
            using (var response = (HttpWebResponse)req.GetResponse())
            {
                if ((int)response.StatusCode >= 300 && (int)response.StatusCode <= 399)
                {
                    uri = new Uri(uri, response.Headers["Location"]);
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > limit)
                    throw new IOException("Unexpected GitHub response.");
                using (var input = response.GetResponseStream()) using (var bytes = new MemoryStream())
                {
                    var buffer = new byte[16384];
                    int n;
                    while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (bytes.Length + n > limit)
                            throw new IOException("Download exceeds size limit.");
                        bytes.Write(buffer, 0, n);
                    }
                    return bytes.ToArray();
                }
            }
        }
        throw new IOException("Too many redirects.");
    }
    internal static Release Parse(string json)
    {
        var release = new JavaScriptSerializer().Deserialize<Release>(json);
        if (release == null || release.draft || release.prerelease ||
            !Regex.IsMatch(release.tag_name ?? "", @"\Av[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z") ||
            "v" + release.Number != release.tag_name)
            throw new IOException("Invalid stable version.");
        return release;
    }
    internal static Release Latest()
    {
        return Parse(Encoding.UTF8.GetString(
            Fetch("https://api.github.com/repos/" + Repo + "/releases/latest", 1024 * 1024)));
    }
    static Download AssetByName(Release release, string assetName)
    {
        var file = (release.assets ?? new Download[0]).SingleOrDefault(x => x.name == assetName);
        if (file == null || file.size <= 0 || file.size > 8388608 ||
            !Regex.IsMatch(file.digest ?? "", @"\Asha256:[0-9a-f]{64}\z"))
            throw new IOException("No verified update for " + assetName + ". Check the release notes.");
        return file;
    }
    static Download FileFor(Release release)
    {
        return AssetByName(release, Asset);
    }
    internal static void VerifyBytes(Release release, byte[] data, string assetName = Asset)
    {
        var file = AssetByName(release, assetName);
        if (file.size != data.Length || file.digest != "sha256:" + Hash(data).ToLowerInvariant())
            throw new IOException("Download checksum mismatch. The current version was kept.");
    }
    internal static byte[] VerifyDownload(Release release, string assetName = Asset)
    {
        var file = AssetByName(release, assetName);
        var bytes = Fetch(
            "https://github.com/" + Repo + "/releases/download/" + release.tag_name + "/" + assetName,
            file.size);
        VerifyBytes(release, bytes, assetName);
        return bytes;
    }
    internal static bool Running(string game)
    {
        foreach (var p in Process.GetProcessesByName("People Playground"))
        {
            using (p)
            {
                try
                {
                    if (String.Equals(p.MainModule.FileName, Path.Combine(game, "People Playground.exe"),
                                      StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch (InvalidOperationException)
                {
                    continue;
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    return true;
                }
            }
        }
        return false;
    }
    static SemVer ReadVersion(string path)
    {
        if (!File.Exists(path))
            return null;
        var meta = AssemblyName.GetAssemblyName(path);
        if (meta.Name != "PlayLink")
            throw new IOException("Unrecognized plugin. Nothing was replaced.");
        var v = meta.Version;
        if (v.Major == 0)
        {
            if (Hash(File.ReadAllBytes(path)) != LegacyHash)
                throw new IOException("Unknown local build. Back it up before updating.");
            return new SemVer(2, 4, 0);
        }
        return new SemVer(v.Major, v.Minor, v.Build);
    }
    internal static bool HasManagerAsset(Release release)
    {
        return release != null && (release.assets ?? new Download[0]).Any(x => x.name == ManagerAsset);
    }
    internal static bool SelfNeedsUpdate(Release release)
    {
        if (!HasManagerAsset(release) || release.Number <= Bundled)
            return false;
        string self = Assembly.GetExecutingAssembly().Location;
        if (string.IsNullOrEmpty(self) || !File.Exists(self))
            return false;
        var expected = new SemVer(release.Number.Major, release.Number.Minor, release.Number.Build, 0);
        return NeedsManagerFile(self, expected, false);
    }
    internal static void CleanOldSelf()
    {
        try
        {
            string self = Assembly.GetExecutingAssembly().Location;
            if (string.IsNullOrEmpty(self))
                return;
            string old = self + ".old";
            if (!File.Exists(old))
                return;
            CheckPath(old);
            for (int i = 0; i < 6; i++)
            {
                try
                {
                    if (!File.Exists(old))
                        return;
                    File.Delete(old);
                    return;
                }
                catch (IOException)
                {
                    if (i == 5)
                        return;
                    Thread.Sleep(100);
                }
                catch (UnauthorizedAccessException)
                {
                    if (i == 5)
                        return;
                    Thread.Sleep(100);
                }
            }
        }
        catch
        {
        }
    }
    internal static bool GameMatches(string game)
    {
        if (string.IsNullOrEmpty(game))
            return false;
        string exe = Path.Combine(game, "People Playground.exe");
        string dll = Path.Combine(game, @"People Playground_Data\Managed\Assembly-CSharp.dll");
        return File.Exists(exe) && File.Exists(dll) && Hash(File.ReadAllBytes(dll)) == GameHash;
    }
    internal static SemVer Current(string game)
    {
        return ReadVersion(Path.Combine(game, Plugin));
    }
    static void Preflight(string game)
    {
        if (Running(game))
            throw new IOException("Close People Playground before changing versions.");
        if (!GameMatches(game))
            throw new IOException("Select the Steam folder for People Playground build 27681857.");
        foreach (string sub in new[] { "Mods", Mod, Mod + "plugins", Mod + "core", Marker, Plugin, Backup,
                                       Manager, Manager + ".old", Mod + "README.md", Loader, Ini })
            CheckPath(Path.Combine(game, sub));
        try
        {
            var oldMgr = Path.Combine(game, Manager + ".old");
            if (File.Exists(oldMgr))
                File.Delete(oldMgr);
        }
        catch
        {
        }
        if (File.Exists(Path.Combine(game, Manager)) &&
            FileVersionInfo.GetVersionInfo(Path.Combine(game, Manager)).ProductName != "PlayLink")
            throw new IOException("Unexpected file at the manager path.");
        if (Directory.Exists(Path.Combine(game, Mod)) &&
            (!File.Exists(Path.Combine(game, Marker)) ||
             File.ReadAllText(Path.Combine(game, Marker)) != "PlayLink Steam mod 1"))
            throw new IOException("Unrecognized PlayLink folder. Nothing was changed.");
    }
    static string Stage(string folder, byte[] bytes)
    {
        var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(true);
        }
        return path;
    }
    static void AtomicWrite(string path, byte[] bytes)
    {
        var stage = Stage(Path.GetDirectoryName(path), bytes);
        try
        {
            if (File.Exists(path))
                File.Replace(stage, path, null);
            else
                File.Move(stage, path);
        }
        finally
        {
            File.Delete(stage);
        }
    }
    static void KeepManager(string game)
    {
        var target = Path.Combine(game, Manager);
        string self = Assembly.GetExecutingAssembly().Location;
        if (String.Equals(target, self, StringComparison.OrdinalIgnoreCase))
            return;
        if (File.Exists(target))
        {
            var local = FileVersionInfo.GetVersionInfo(target);
            if (local.ProductName != "PlayLink")
                throw new IOException("Manager file conflict. Nothing was replaced.");
            if (new SemVer(local.FileVersion) >= new SemVer(Version + ".0"))
                return;
        }
        AtomicWrite(target, File.ReadAllBytes(self));
    }
    static bool NeedsManagerFile(string path, SemVer expected, bool throwOnConflict)
    {
        if (!File.Exists(path))
            return true;
        var local = FileVersionInfo.GetVersionInfo(path);
        if (local.ProductName != "PlayLink")
        {
            if (throwOnConflict)
                throw new IOException("Manager file conflict. Nothing was replaced.");
            return false;
        }
        return new SemVer(local.FileVersion) < expected;
    }
    static void ReplaceManagerFile(string path, byte[] bytes, SemVer expected, bool isSelf)
    {
        CheckPath(path);
        string old = path + ".old";
        CheckPath(old);
        if (!NeedsManagerFile(path, expected, true))
            return;
        string dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir))
            throw new IOException("Invalid manager path.");
        var stage = Stage(dir, bytes);
        try
        {
            var info = FileVersionInfo.GetVersionInfo(stage);
            if (info.ProductName != "PlayLink" || new SemVer(info.FileVersion) != expected)
                throw new IOException("Manager version does not match the release.");
            if (isSelf)
            {
                if (File.Exists(old))
                    File.Delete(old);
                File.Move(path, old);
                try
                {
                    File.Move(stage, path);
                }
                catch
                {
                    if (File.Exists(old) && !File.Exists(path))
                        File.Move(old, path);
                    throw;
                }
            }
            else if (File.Exists(path))
                File.Replace(stage, path, null);
            else
                File.Move(stage, path);
        }
        finally
        {
            if (File.Exists(stage))
                File.Delete(stage);
        }
    }
    static bool SameFile(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
            return false;
        return String.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
    }
    static void UpdateManager(string game, Release release)
    {
        if (!HasManagerAsset(release))
        {
            KeepManager(game);
            return;
        }
        var target = Path.Combine(game, Manager);
        var expected = new SemVer(release.Number.Major, release.Number.Minor, release.Number.Build, 0);
        string self = Assembly.GetExecutingAssembly().Location;
        bool samePath = SameFile(target, self);
        bool targetNeeds = NeedsManagerFile(target, expected, true);
        bool selfNeeds = !samePath && !string.IsNullOrEmpty(self) && File.Exists(self) &&
                         NeedsManagerFile(self, expected, false);
        if (!targetNeeds && !selfNeeds)
            return;
        var bytes = VerifyDownload(release, ManagerAsset);
        if (targetNeeds)
            ReplaceManagerFile(target, bytes, expected, samePath);
        if (selfNeeds)
        {
            try
            {
                ReplaceManagerFile(self, bytes, expected, true);
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (IOException)
            {
            }
        }
    }
    internal static bool SelfUpdateOnly(Release release, string game)
    {
        if (!HasManagerAsset(release) || release.Number <= Bundled)
            return false;
        string self = Assembly.GetExecutingAssembly().Location;
        if (string.IsNullOrEmpty(self) || !File.Exists(self))
            return false;
        var expected = new SemVer(release.Number.Major, release.Number.Minor, release.Number.Build, 0);
        if (!NeedsManagerFile(self, expected, false))
            return false;
        bool updated = false;
        Exclusive(delegate {
            var bytes = VerifyDownload(release, ManagerAsset);
            ReplaceManagerFile(self, bytes, expected, true);
            updated = true;
            if (!string.IsNullOrEmpty(game))
            {
                try
                {
                    string marker = Path.Combine(game, Marker);
                    string installedMgr = Path.Combine(game, Manager);
                    if (!SameFile(installedMgr, self) && File.Exists(marker) &&
                        File.ReadAllText(marker) == "PlayLink Steam mod 1")
                        ReplaceManagerFile(installedMgr, bytes, expected, false);
                }
                catch
                {
                }
            }
        });
        return updated;
    }
    internal static bool SelfUpdateAndRelaunch(Release release, string gameArg, bool queue)
    {
        if (!SelfUpdateOnly(release, gameArg))
            return false;
        string self = Assembly.GetExecutingAssembly().Location;
        var args = new StringBuilder();
        if (!string.IsNullOrEmpty(gameArg))
            args.Append("/game=\"").Append(gameArg.TrimEnd('\\')).Append('"');
        if (queue)
            args.Append(args.Length > 0 ? " /queue" : "/queue");
        Process.Start(new ProcessStartInfo(self, args.ToString()) { UseShellExecute = false });
        return true;
    }
    static byte[] Previous(string game)
    {
        var path = Path.Combine(game, Backup);
        if (!File.Exists(path))
            return null;
        byte[] all = File.ReadAllBytes(path), data = all.Skip(64).ToArray();
        if (all.Length <= 64 || Encoding.ASCII.GetString(all, 0, 64) != Hash(data))
            throw new IOException("Rollback copy failed verification.");
        return data;
    }
    internal static bool HasBackup(string game)
    {
        return File.Exists(Path.Combine(game, Backup));
    }
    static void WritePlugin(string game, byte[] data, SemVer expected, bool restoring)
    {
        Preflight(game);
        var dest = Path.Combine(game, Plugin);
        var old = Current(game);
        bool direct = old != null && File.Exists(Path.Combine(game, Loader)) &&
                      File.Exists(Path.Combine(game, Ini)) &&
                      File.Exists(Path.Combine(game, Mod + @"core\BepInEx.dll"));
        if (!restoring && old != null && old > expected)
            throw new IOException("A newer build is already installed.");
        if (!direct && restoring)
            throw new IOException("Install PlayLink before using rollback.");
        var stage = Stage(direct ? Path.GetDirectoryName(dest) : game, data);
        try
        {
            var next = ReadVersion(stage);
            if (!restoring && expected != next)
                throw new IOException("The plugin version does not match the release.");
            if (old != null && (restoring || old != next))
            {
                // Fail before rotating the backup if a different process has locked the plugin.
                using (File.Open(dest, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                }
                var before = File.ReadAllBytes(dest);
                AtomicWrite(Path.Combine(game, Backup),
                            Encoding.ASCII.GetBytes(Hash(before)).Concat(before).ToArray());
            }
            if (Running(game))
                throw new IOException("The game started. Close it and retry.");
            if (direct)
                File.Replace(stage, dest, null);
            else
                InstallFiles(game, false, data);
        }
        finally
        {
            File.Delete(stage);
        }
        KeepManager(game);
        if (direct && !restoring && expected == Bundled)
            AtomicWrite(Path.Combine(game, Mod + "README.md"), Resource("README.md"));
    }
    static void Exclusive(Action action)
    {
        using (var gate = new Mutex(false, @"Local\PlayLinkManagerUpdate"))
        {
            try
            {
                if (!gate.WaitOne(0))
                    throw new IOException("Another PlayLink update is in progress.");
            }
            catch (AbandonedMutexException)
            {
            }
            try
            {
                action();
            }
            finally
            {
                gate.ReleaseMutex();
            }
        }
    }
    internal static void Restore(string game)
    {
        Exclusive(delegate {
            Preflight(game);
            byte[] data = Previous(game);
            if (data == null)
                throw new IOException("No previous version saved.");
            WritePlugin(game, data, null, true);
        });
    }
    internal static void RemoveMod(string game)
    {
        Exclusive(delegate { InstallFiles(game, true, null); });
    }
    internal static void Update(string game, Release release)
    {
        Exclusive(delegate {
            Preflight(game);
            var installed = Current(game);
            bool online = release != null && release.Number > Bundled;
            var target = online ? release.Number : Bundled;
            if (installed != null && installed >= target)
            {
                if (online)
                    UpdateManager(game, release);
                else
                    KeepManager(game);
                return;
            }
            var bytes = online ? VerifyDownload(release) : Resource("PlayLink.dll");
            WritePlugin(game, bytes, target, false);
            if (online)
                UpdateManager(game, release);
        });
    }
}

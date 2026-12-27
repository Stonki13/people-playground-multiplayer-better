// PlayLink-Setup.exe. One file that installs PlayLink, starts it from its shortcuts and removes it again.
// Written for the C# compiler and .NET Framework that ship with Windows, so players need nothing else.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("PlayLink Setup")]
[assembly: AssemblyProduct("PlayLink")]
[assembly: AssemblyVersion("2.3.0.0")]
[assembly: AssemblyFileVersion("2.3.0.0")]

static class Setup
{
    public const string Version = "2.3.0";
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PlayLink";
    static readonly string[] Payload = { "PlayLink.dll", "Launch.ps1", "README.md" };
    static readonly string[] Personal = { "Contraptions", "Mods", "stats", "config.json" };
    // Launch.ps1 reads the same variable, so both always agree on the folder.
    static readonly string Root = Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA"), "PlayLinkPPG");
    static readonly string App = Path.Combine(Root, "App");
    static readonly string Exe = Path.Combine(App, "PlayLink.exe");

    [STAThread]
    static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        bool quiet = args.Contains("/quiet"), links = !args.Contains("/noshortcuts");
        string game = args.Where(a => a.StartsWith("/game=")).Select(a => a.Substring(6)).FirstOrDefault();
        try
        {
            if (args.Contains("/play"))
            {
                RunScript(false, null);
                return 0;
            }
            if (args.Contains("/uninstall"))
            {
                if (!quiet && MessageBox.Show("Remove PlayLink?\n\nYour contraptions, mods, stats and settings from PlayLink are " +
                                                  "moved to your Documents folder first. Your normal Steam game is not touched.",
                                              "PlayLink", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
                    return 0;
                string saved = Uninstall();
                if (!quiet)
                    MessageBox.Show("PlayLink was removed." + (saved == null ? "" : "\n\nYour files are in\n" + saved), "PlayLink");
                return 0;
            }
            if (quiet)
            {
                Install(game, links, links);
                return 0;
            }
            Application.Run(new Window());
            return 0;
        }
        catch (Exception e)
        {
            if (quiet)
                Console.Error.WriteLine(e.Message);
            else
                MessageBox.Show(e.Message, "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
    }

    static bool GameRunning()
    {
        string prefix = Root + Path.DirectorySeparatorChar;
        foreach (var p in Process.GetProcessesByName("People Playground"))
        {
            try
            {
                if (p.MainModule.FileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch
            {
            }
        }
        return false;
    }
    public static void Install(string game, bool desktop, bool startMenu)
    {
        if (GameRunning())
            throw new Exception("Close People Playground first, then try again.");
        Directory.CreateDirectory(App);
        foreach (string name in Payload)
            using (var from = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            using (var to = File.Create(Path.Combine(App, name)))
                from.CopyTo(to);
        string self = Assembly.GetExecutingAssembly().Location;
        if (!string.Equals(self, Exe, StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(self, Exe, true);
            // The installed copy was unpacked by a setup the player already chose to run.
            DeleteStream(Exe + ":Zone.Identifier");
        }
        RunScript(true, game);
        if (desktop)
            Link(DesktopLink);
        if (startMenu)
            Link(MenuLink);
        using (var key = Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            key.SetValue("DisplayName", "PlayLink (People Playground co-op)");
            key.SetValue("DisplayVersion", Version);
            key.SetValue("Publisher", "Stonki13");
            key.SetValue("DisplayIcon", Exe);
            key.SetValue("InstallLocation", App);
            key.SetValue("UninstallString", "\"" + Exe + "\" /uninstall");
            key.SetValue("QuietUninstallString", "\"" + Exe + "\" /uninstall /quiet");
            key.SetValue("URLInfoAbout", "https://github.com/Stonki13/people-playground-multiplayer-better");
            key.SetValue("NoModify", 1);
            key.SetValue("NoRepair", 1);
        }
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode,
                                              EntryPoint = "DeleteFileW")]
    static extern bool DeleteStream(string path);

    // The same script the ZIP uses finds the game, checks its version and prepares the separate copy.
    static void RunScript(bool prepareOnly, string game)
    {
        string script = Path.Combine(App, "Launch.ps1");
        if (!File.Exists(script))
            throw new Exception("PlayLink is not installed correctly. Run PlayLink-Setup.exe again.");
        // Errors come back through a file. The game would inherit a redirected pipe and keep it open.
        string report = Path.GetTempFileName();
        string command = "$ProgressPreference='SilentlyContinue';" +
                         "[Net.ServicePointManager]::SecurityProtocol=[Net.ServicePointManager]::SecurityProtocol -bor 3072;" +
                         "try{& " + Quote(script) + (prepareOnly ? " -PrepareOnly" : "") +
                         (string.IsNullOrEmpty(game) ? "" : " -Game " + Quote(game)) +
                         "}catch{[IO.File]::WriteAllText(" + Quote(report) + ",$_.Exception.Message);exit 1}";
        var info = new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " +
                Convert.ToBase64String(Encoding.Unicode.GetBytes(command)));
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        // PowerShell 7 exports module paths that Windows PowerShell cannot load.
        info.EnvironmentVariables.Remove("PSModulePath");
        try
        {
            using (var p = Process.Start(info))
            {
                p.WaitForExit();
                if (p.ExitCode == 0)
                    return;
            }
            string message = File.ReadAllText(report).Trim();
            throw new Exception(message.Length > 0 ? message : "PlayLink could not start. Run PlayLink-Setup.exe again.");
        }
        finally
        {
            File.Delete(report);
        }
    }
    static string Quote(string s)
    {
        return "'" + s.Replace("'", "''") + "'";
    }

    static string DesktopLink
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "PlayLink.lnk"); }
    }
    static string MenuLink
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "PlayLink.lnk"); }
    }
    static void Link(string path)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic link = shell.CreateShortcut(path);
        link.TargetPath = Exe;
        link.Arguments = "/play";
        link.WorkingDirectory = App;
        link.IconLocation = Exe + ",0";
        link.Description = "People Playground with a friend";
        link.Save();
    }
    static void RemoveLink(string path)
    {
        if (!File.Exists(path))
            return;
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        string target = shell.CreateShortcut(path).TargetPath;
        if (string.Equals(target, Exe, StringComparison.OrdinalIgnoreCase))
            File.Delete(path);
    }
    static string Uninstall()
    {
        if (GameRunning())
            throw new Exception("Close People Playground first, then try again.");
        string saved = null;
        if (Directory.Exists(Root))
        {
            foreach (string copy in Directory.GetDirectories(Root))
            {
                // Only folders the launcher prepared carry this marker.
                if (!File.Exists(Path.Combine(copy, ".playlink")))
                    continue;
                foreach (string name in Personal)
                {
                    string from = Path.Combine(copy, name);
                    bool folder = Directory.Exists(from) && Directory.EnumerateFileSystemEntries(from).Any();
                    if (!folder && !File.Exists(from))
                        continue;
                    if (saved == null)
                        saved = NewBackup();
                    string to = Path.Combine(saved, Path.GetFileName(copy), name);
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    if (folder)
                        CopyFolder(from, to);
                    else
                        File.Copy(from, to);
                }
                Directory.Delete(copy, true);
            }
            foreach (string zip in Directory.GetFiles(Root, "BepInEx-*.zip"))
                File.Delete(zip);
        }
        RemoveLink(DesktopLink);
        RemoveLink(MenuLink);
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
        // A running program cannot delete itself. Remove the folder once this process has ended.
        if (Directory.Exists(App))
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                                            "/d /c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"" + App + "\" & rmdir \"" + Root + "\"");
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.WorkingDirectory = Path.GetTempPath();
            Process.Start(info);
        }
        return saved;
    }
    static string NewBackup()
    {
        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string path = Path.Combine(docs, "PlayLink backup " + DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss"));
        Directory.CreateDirectory(path);
        return path;
    }
    static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (string dir in Directory.GetDirectories(from))
            CopyFolder(dir, Path.Combine(to, Path.GetFileName(dir)));
    }
    public static void Play()
    {
        Process.Start(Exe, "/play");
    }
}

sealed class Window : Form
{
    static readonly Color Back = Color.FromArgb(16, 21, 32), Mint = Color.FromArgb(51, 255, 196),
                          Amber = Color.FromArgb(255, 171, 59), Soft = Color.FromArgb(178, 188, 206);
    readonly Label state = new Label();
    readonly Button go = new Button(), browse = new Button();
    readonly CheckBox desktop = new CheckBox();
    readonly ProgressBar bar = new ProgressBar();
    string game;
    bool done, busy;
    public Window()
    {
        Text = "PlayLink Setup";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 10);
        BackColor = Back;
        ForeColor = Color.White;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(460, 300);
        var title = new Label { Text = "PlayLink", Font = new Font("Segoe UI Semibold", 24), Location = new Point(24, 18),
                                AutoSize = true };
        var about = new Label { Text = "Play People Playground with a friend  ·  version " + Setup.Version, ForeColor = Soft,
                                Location = new Point(28, 66), AutoSize = true };
        state.SetBounds(28, 100, 404, 76);
        state.Text = "Needs People Playground from Steam. PlayLink uses its own copy, so your normal game stays as it is " +
                     "(about 500 MB).";
        bar.SetBounds(28, 180, 404, 6);
        bar.Style = ProgressBarStyle.Marquee;
        bar.Visible = false;
        desktop.Text = "Add a desktop shortcut";
        desktop.Checked = true;
        desktop.AutoSize = true;
        desktop.Location = new Point(30, 196);
        Style(go, "Install", 28, 236, 250, Mint);
        Style(browse, "Choose folder", 290, 236, 142, Amber);
        browse.Visible = false;
        go.Click += Go;
        browse.Click += Browse;
        AcceptButton = go;
        Controls.AddRange(new Control[] { title, about, state, bar, desktop, go, browse });
        FormClosing += delegate(object s, FormClosingEventArgs e)
        {
            // Closing halfway would leave a partly copied game behind.
            if (busy && e.CloseReason == CloseReason.UserClosing)
                e.Cancel = true;
        };
    }
    static void Style(Button b, string text, int x, int y, int width, Color color)
    {
        b.Text = text;
        b.SetBounds(x, y, width, 42);
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 0;
        b.BackColor = color;
        b.ForeColor = Back;
        b.Font = new Font("Segoe UI Semibold", 11);
        b.Cursor = Cursors.Hand;
    }
    void Browse(object sender, EventArgs e)
    {
        using (var pick = new FolderBrowserDialog())
        {
            pick.Description = "Choose the folder that contains People Playground.exe";
            pick.ShowNewFolderButton = false;
            if (pick.ShowDialog(this) != DialogResult.OK)
                return;
            if (!File.Exists(Path.Combine(pick.SelectedPath, "People Playground.exe")))
            {
                state.Text = "People Playground.exe is not in that folder. In Steam, right-click the game, choose Manage, then " +
                             "Browse local files to find it.";
                return;
            }
            game = pick.SelectedPath;
            Go(null, null);
        }
    }
    void Go(object sender, EventArgs e)
    {
        if (done)
        {
            Setup.Play();
            Close();
            return;
        }
        bool link = desktop.Checked;
        Busy(true);
        state.ForeColor = Color.White;
        state.Text = "Installing. This copies the game and downloads the mod loader, so it can take a minute.";
        Task.Factory.StartNew(() => Setup.Install(game, link, true))
            .ContinueWith(Finished, TaskScheduler.FromCurrentSynchronizationContext());
    }
    void Finished(Task task)
    {
        Busy(false);
        if (task.Exception != null)
        {
            state.ForeColor = Amber;
            state.Text = task.Exception.GetBaseException().Message;
            go.Text = "Try again";
            browse.Visible = true;
            return;
        }
        done = true;
        browse.Visible = desktop.Visible = false;
        state.Text = "Installed. Your friend needs to install the same version.\n\n" +
                     "In the game, both open the same map and press F4 to host or join.";
        go.Text = "Play";
    }
    void Busy(bool on)
    {
        busy = on;
        bar.Visible = on;
        go.Enabled = browse.Enabled = desktop.Enabled = !on;
        UseWaitCursor = on;
    }
}

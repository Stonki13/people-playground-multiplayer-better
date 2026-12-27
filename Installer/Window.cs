using System;
using System.Drawing;
using System.Windows.Forms;
using System.Threading.Tasks;
using System.IO;

sealed class Window : Form
{
    static readonly Color Ink = Color.FromArgb(15, 20, 30), Card = Color.FromArgb(28, 36, 49),
                          Mint = Color.FromArgb(85, 240, 194), Gray = Color.FromArgb(175, 189, 208),
                          Warm = Color.FromArgb(255, 185, 104);
    readonly Label current, latest, message, location, chip;
    readonly Button main, refresh, rollback, remove, browse;
    readonly Timer timer = new Timer { Interval = 1400 };
    string game;
    bool working, queued, queueRequested, unknown;
    Version installed;
    Setup.Release release;
    Version Target
    {
        get {
            return release != null && release.Number > Setup.Bundled? release.Number : Setup.Bundled;
        }
    }
    Label Caption(string text, int x, int y, int w, int h, float size, Color color, bool bold = false)
    {
        var label = new Label { Text = text,
                                ForeColor = color,
                                BackColor = Ink,
                                UseMnemonic = false,
                                AutoEllipsis = true,
                                TextAlign = ContentAlignment.MiddleLeft,
                                Font = new Font(bold ? "Segoe UI Semibold" : "Segoe UI", size) };
        label.SetBounds(x, y, w, h);
        Controls.Add(label);
        return label;
    }
    Button ActionButton(string text, int x, int y, int w, int h, EventHandler click)
    {
        var b = new Button { Text = text,
                             Cursor = Cursors.Hand,
                             FlatStyle = FlatStyle.Flat,
                             ForeColor = Color.White,
                             BackColor = Card,
                             Font = new Font("Segoe UI Semibold", 10),
                             UseVisualStyleBackColor = false };
        b.FlatAppearance.BorderSize = 0;
        b.SetBounds(x, y, w, h);
        b.Paint += delegate(object sender, PaintEventArgs e) {
            if(b.Enabled)return;
            e.Graphics.Clear(Card);
            TextRenderer.DrawText(e.Graphics,b.Text,b.Font,b.ClientRectangle,b == main ? Mint : Gray,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        };
        b.Click += click;
        Controls.Add(b);
        return b;
    }
    Label VersionBox(string title, int x)
    {
        var box = new Panel { BackColor = Card };
        box.SetBounds(x, 98, 256, 86);
        Controls.Add(box);
        var name = Caption(title, x + 16, 107, 223, 22, 9, Gray, true);
        var number = Caption("Checking…", x + 16, 129, 223, 44, 19, Color.White, true);
        number.BackColor = name.BackColor = Card;
        box.Controls.Add(name);
        box.Controls.Add(number);
        name.Location = new Point(16, 9);
        number.Location = new Point(16, 31);
        return number;
    }
    public Window(string path, bool request)
    {
        game = path;
        queueRequested = request;
        Text = "PlayLink Manager";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Font = new Font("Segoe UI", 10);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(584, 450);
        BackColor = Ink;
        ForeColor = Color.White;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        Caption("PEOPLE PLAYGROUND    /    STEAM", 28, 16, 365, 22, 9, Mint, true);
        Caption("PlayLink Manager", 26, 37, 390, 48, 22, Color.White, true);
        chip = Caption("", 379, 46, 177, 30, 9, Gray, true);
        chip.TextAlign = ContentAlignment.MiddleRight;
        current = VersionBox("INSTALLED", 28);
        latest = VersionBox("LATEST STABLE", 300);
        message = Caption("Checking for updates…", 28, 196, 528, 62, 10, Gray);
        main = ActionButton("Update", 28, 268, 345, 44, Go);
        main.BackColor = Mint;
        main.ForeColor = Ink;
        refresh = ActionButton("Check again", 385, 268, 171, 44, Check);
        rollback = ActionButton("Restore previous", 28, 325, 172, 36, Rollback);
        remove = ActionButton("Remove mod", 212, 325, 161, 36, RemoveMod);
        remove.ForeColor = Warm;
        browse = ActionButton("Choose folder", 385, 325, 171, 36, Browse);
        Caption("GAME FOLDER", 28, 380, 500, 18, 8, Gray, true);
        location = Caption("", 28, 399, 528, 30, 9, Gray);
        Shown += Check;
        timer.Tick += delegate
        {
            if (working || game == null)
                return;
            if (queued && !Setup.Running(game))
            {
                queued = false;
                Apply();
                return;
            }
            Buttons();
        };
        FormClosing += delegate(object s, FormClosingEventArgs e)
        {
            if (working && e.CloseReason == CloseReason.UserClosing)
                e.Cancel = true;
            else if (queued && !working && e.CloseReason == CloseReason.UserClosing)
            {
                if (MessageBox.Show(
                        this,
                        "An update is queued for when People Playground closes. Cancel the queued update " +
                            "and exit?",
                        "Queued update", MessageBoxButtons.YesNo, MessageBoxIcon.Question) !=
                    DialogResult.Yes)
                    e.Cancel = true;
            }
            if (!e.Cancel)
                timer.Stop();
        };
        FormClosed += delegate { timer.Dispose(); };
    }
    void Buttons()
    {
        bool running = game != null && Setup.Running(game);
        bool needed = installed == null || installed < Target;
        chip.Text = queued ? "WAITING FOR EXIT" : running ? "GAME RUNNING" : working ? "WORKING" : "";
        chip.ForeColor = running ? Warm : Gray;
        main.Enabled = !working && !unknown && game != null && (queued || needed);
        main.Text = queued    ? "Cancel queued update"
                    : working ? "Please wait…"
                    : !needed ? "Up to date"
                              : (installed == null ? "Install " : "Update to ") + Target +
                                    (running ? " on exit" : "");
        refresh.Enabled = browse.Enabled = !working && !queued;
        remove.Enabled = !working && !queued && !running && installed != null;
        rollback.Enabled = remove.Enabled && Setup.HasBackup(game);
    }
    void ReadLocal()
    {
        installed = null;
        unknown = true;
        if (game == null)
            game = Setup.Locate();
        game = Path.GetFullPath(game);
        location.Text = game;
        if (!File.Exists(Path.Combine(game, "People Playground.exe")))
            throw new IOException("Choose the folder containing People Playground.exe.");
        installed = Setup.Current(game);
        current.Text = installed == null ? "Not installed" : installed.ToString();
        unknown = false;
    }
    void Note(string text, bool warning = false)
    {
        message.Text = text;
        message.ForeColor = warning ? Warm : Gray;
    }
    void Check(object sender, EventArgs args)
    {
        timer.Start();
        try
        {
            ReadLocal();
        }
        catch (Exception ex)
        {
            current.Text = "Unavailable";
            Note(ex.Message, true);
            Buttons();
            return;
        }
        working = true;
        Buttons();
        Note("Checking the latest stable release on GitHub…");
        Task.Factory.StartNew<Setup.Release>(Setup.Latest)
            .ContinueWith(
                t =>
                {
                    working = false;
                    release = t.IsFaulted ? null : t.Result;
                    latest.Text = release == null ? "Offline" : Target.ToString();
                    if (t.Exception!=null)
                    {
                        Note("GitHub is unavailable. You can still use the bundled version " + Setup.Version +
                                 " or restore a backup.",
                             true);
                    }
                    else if (installed == null)
                        Note("Install once, then start People Playground from Steam. You can reopen this " +
                             "manager from F4 in a map.");
                    else if (installed < Target)
                        Note("An update is available. Both players should use the same version. Your game " +
                             "settings and contraptions stay in place.");
                    else
                        Note("You have the latest version. Open People Playground normally in Steam and " +
                             "press F4 in a map.");
                    Buttons();
                    if (queueRequested && main.Enabled)
                    {
                        queueRequested = false;
                        Go(null, EventArgs.Empty);
                    }
                    queueRequested = false;
                },
                TaskScheduler.FromCurrentSynchronizationContext());
    }
    void Go(object sender, EventArgs args)
    {
        if (queued)
        {
            queued = false;
            Note("Update cancelled. No files were changed.");
            Buttons();
            return;
        }
        if (Setup.Running(game))
        {
            queued = true;
            Note("Save and close People Playground when ready. Keep this window open to apply the update " +
                 "automatically.");
            Buttons();
            return;
        }
        Apply();
    }
    void Apply()
    {
        Change(() => Setup.Update(game, release), "PlayLink is ready. Start People Playground from Steam. " +
                                                  "Press F4 in a map to manage updates or invite a friend.");
    }
    void Rollback(object sender, EventArgs args)
    {
        if (MessageBox.Show(this,
                            "Restore the preceding plugin version? The current one will become your backup.",
                            "Restore previous version", MessageBoxButtons.OKCancel) != DialogResult.OK)
            return;
        Change(() => Setup.Restore(game),
               "Previous version restored. Your partner needs the same PlayLink version.");
    }
    void RemoveMod(object sender, EventArgs args)
    {
        if (MessageBox.Show(
                this, "Remove PlayLink and its loader? The manager, backup, logs and game saves will stay.",
                "Remove PlayLink", MessageBoxButtons.OKCancel) != DialogResult.OK)
            return;
        Change(() => Setup.RemoveMod(game), "PlayLink removed. You can reinstall it here.");
    }
    void Change(Action change, string success)
    {
        working = true;
        Buttons();
        Note("Checking files and applying changes…");
        Task.Factory.StartNew(change).ContinueWith(
            t =>
            {
                working = false;
                try
                {
                    ReadLocal();
                    if (t.IsFaulted)
                        Note(t.Exception.GetBaseException().Message, true);
                    else
                        Note(success);
                }
                catch (Exception e)
                {
                    Note(e.Message, true);
                }
                Buttons();
            },
            TaskScheduler.FromCurrentSynchronizationContext());
    }
    void Browse(object sender, EventArgs args)
    {
        using (var pick =
                   new FolderBrowserDialog { Description =
                                                 "Choose the Steam folder containing People Playground.exe",
                                             ShowNewFolderButton = false })
        {
            if (pick.ShowDialog(this) != DialogResult.OK)
                return;
            game = pick.SelectedPath;
            Check(null, EventArgs.Empty);
        }
    }
}

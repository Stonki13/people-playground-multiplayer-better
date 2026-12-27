using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

sealed class Window : Form
{
    static readonly Color Ink = Color.FromArgb(15, 20, 30),
                          Card = Color.FromArgb(28, 36, 49),
                          CardSoft = Color.FromArgb(22, 29, 40),
                          Border = Color.FromArgb(46, 59, 79),
                          Mint = Color.FromArgb(85, 240, 194),
                          MintDark = Color.FromArgb(22, 54, 50),
                          Warm = Color.FromArgb(255, 185, 104),
                          WarmDark = Color.FromArgb(58, 42, 24),
                          Gray = Color.FromArgb(175, 189, 208),
                          Muted = Color.FromArgb(124, 140, 162);

    readonly Label current, latest, message, location, pill;
    readonly Button main, refresh, rollback, remove, browse;
    readonly Timer timer = new Timer { Interval = 1400 };
    readonly ToolTip tips = new ToolTip { InitialDelay = 250, ReshowDelay = 120, AutoPopDelay = 8000 };
    string game;
    bool working, queued, queueRequested, unknown;
    Version installed;
    Setup.Release release;

    Version Target
    {
        get {
            return release != null && release.Number > Setup.Bundled ? release.Number : Setup.Bundled;
        }
    }

    bool NeedsAction
    {
        get {
            return installed == null || installed < Target || Setup.SelfNeedsUpdate(release);
        }
    }

    static Panel CardPanel(Control parent, int x, int y, int w, int h, Color fill)
    {
        var box = new Panel { BackColor = fill };
        box.SetBounds(x, y, w, h);
        box.Paint += delegate(object s, PaintEventArgs e) {
            using (var pen = new Pen(Border))
                e.Graphics.DrawRectangle(pen, 0, 0, box.Width - 1, box.Height - 1);
        };
        parent.Controls.Add(box);
        return box;
    }

    static Label MakeLabel(Control parent, string text, int x, int y, int w, int h, float size,
                           Color color, Color back, bool bold = false,
                           ContentAlignment align = ContentAlignment.MiddleLeft)
    {
        var label = new Label { Text = text,
                                ForeColor = color,
                                BackColor = back,
                                UseMnemonic = false,
                                AutoEllipsis = true,
                                TextAlign = align,
                                Font = new Font(bold ? "Segoe UI Semibold" : "Segoe UI", size) };
        label.SetBounds(x, y, w, h);
        parent.Controls.Add(label);
        return label;
    }

    Button ActionButton(Control parent, string text, int x, int y, int w, int h, EventHandler click,
                        float fontSize = 9.5f)
    {
        var b = new Button { Text = text,
                             Cursor = Cursors.Hand,
                             FlatStyle = FlatStyle.Flat,
                             ForeColor = Color.White,
                             BackColor = Card,
                             Font = new Font("Segoe UI Semibold", fontSize),
                             UseVisualStyleBackColor = false };
        b.FlatAppearance.BorderSize = 1;
        b.FlatAppearance.BorderColor = Border;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(38, 50, 69);
        b.FlatAppearance.MouseDownBackColor = Color.FromArgb(24, 31, 43);
        b.SetBounds(x, y, w, h);
        b.Paint += delegate(object sender, PaintEventArgs e) {
            if (b.Enabled)
                return;
            e.Graphics.Clear(CardSoft);
            using (var pen = new Pen(Border))
                e.Graphics.DrawRectangle(pen, 0, 0, b.Width - 1, b.Height - 1);
            TextRenderer.DrawText(
                e.Graphics, b.Text, b.Font, b.ClientRectangle,
                b == main && !working && !unknown && game != null ? Mint : Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        };
        b.Click += click;
        parent.Controls.Add(b);
        return b;
    }

    Label VersionCard(string title, int x)
    {
        var box = CardPanel(this, x, 90, 264, 80, Card);
        MakeLabel(box, title, 16, 10, 232, 18, 8.5f, Muted, Card, true);
        return MakeLabel(box, "Checking…", 16, 30, 232, 38, 18f, Color.White, Card, true);
    }

    public Window(string path, bool request)
    {
        game = path;
        queueRequested = request;
        Text = "PlayLink Manager";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Font = new Font("Segoe UI", 9.5f);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(600, 558);
        BackColor = Ink;
        ForeColor = Color.White;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        // Header
        MakeLabel(this, "PEOPLE PLAYGROUND  •  CO-OP MOD", 28, 18, 330, 18, 8.5f, Mint, Ink, true);
        MakeLabel(this, "PlayLink Manager", 26, 36, 330, 40, 20f, Color.White, Ink, true);

        pill = MakeLabel(this, "CHECKING…", 384, 34, 188, 30, 8.5f, Gray, Card, true,
                         ContentAlignment.MiddleCenter);
        pill.Paint += delegate(object s, PaintEventArgs e) {
            using (var pen = new Pen(Border))
                e.Graphics.DrawRectangle(pen, 0, 0, pill.Width - 1, pill.Height - 1);
        };

        // Version cards
        current = VersionCard("INSTALLED", 28);
        latest = VersionCard("LATEST ON GITHUB", 308);

        // 3-step quick guide card
        var guide = CardPanel(this, 28, 184, 544, 90, CardSoft);
        MakeLabel(guide, "HOW TO PLAY CO-OP", 14, 9, 516, 17, 8f, Mint, CardSoft, true);
        MakeLabel(guide, "1. Click Install or Update below (keeps your saves and contraptions safe)",
                  14, 28, 516, 18, 9f, Color.White, CardSoft);
        MakeLabel(guide, "2. Launch People Playground normally in Steam",
                  14, 47, 516, 18, 9f, Gray, CardSoft);
        MakeLabel(guide, "3. Both players open the same map and press F4 to invite each other",
                  14, 66, 516, 18, 9f, Gray, CardSoft);

        // Status message
        message = MakeLabel(this, "Checking for the latest stable release on GitHub…", 28, 282, 544, 44,
                            9.5f, Gray, Ink);

        // Primary CTA button
        main = ActionButton(this, "Checking…", 28, 334, 544, 46, Go, 10.5f);
        main.BackColor = Mint;
        main.ForeColor = Ink;
        main.FlatAppearance.BorderSize = 0;
        main.FlatAppearance.MouseOverBackColor = Color.FromArgb(118, 245, 207);
        main.FlatAppearance.MouseDownBackColor = Color.FromArgb(58, 216, 169);

        // Secondary actions row
        refresh = ActionButton(this, "Check updates", 28, 392, 173, 36, Check);
        rollback = ActionButton(this, "Restore previous", 213, 392, 174, 36, Rollback);
        remove = ActionButton(this, "Remove mod", 399, 392, 173, 36, RemoveMod);
        remove.ForeColor = Warm;

        // Compact Game Folder bar
        var folderBar = CardPanel(this, 28, 442, 544, 60, CardSoft);
        MakeLabel(folderBar, "GAME FOLDER", 14, 8, 412, 16, 8f, Muted, CardSoft, true);
        location = MakeLabel(folderBar, "", 14, 27, 416, 22, 9f, Gray, CardSoft);
        browse = ActionButton(folderBar, "Change…", 442, 14, 88, 32, Browse, 9f);

        // Footer note
        MakeLabel(this, "Permanent updater — keep this file anywhere and open it anytime for new updates.",
                  28, 514, 544, 24, 8.5f, Muted, Ink, false, ContentAlignment.MiddleCenter);

        // Tooltips
        tips.SetToolTip(main, "Install PlayLink, update to the latest version, or launch People Playground.");
        tips.SetToolTip(refresh, "Check GitHub again for a newer PlayLink release.");
        tips.SetToolTip(rollback, "Switch back to the previously installed PlayLink plugin version.");
        tips.SetToolTip(remove, "Uninstall PlayLink and its loader while keeping your game saves and contraptions.");
        tips.SetToolTip(browse, "Select a different Steam People Playground installation folder.");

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
        FormClosed += delegate
        {
            timer.Dispose();
            tips.Dispose();
        };
    }

    void SetPill(string text, Color fg, Color bg)
    {
        pill.Text = text;
        pill.ForeColor = fg;
        pill.BackColor = bg;
    }

    void Buttons()
    {
        bool running = game != null && Setup.Running(game);
        bool managerOutdated = Setup.SelfNeedsUpdate(release);
        bool needed = NeedsAction;
        bool readyToLaunch = !working && !unknown && game != null && !queued && !needed && !running;

        if (working)
            SetPill("WORKING…", Gray, Card);
        else if (queued)
            SetPill("WAITING FOR EXIT", Warm, WarmDark);
        else if (unknown || game == null)
            SetPill("FOLDER NEEDED", Warm, WarmDark);
        else if (installed == null)
            SetPill("NOT INSTALLED", Color.White, Card);
        else if (needed)
            SetPill("UPDATE AVAILABLE", Warm, WarmDark);
        else if (running)
            SetPill("GAME RUNNING", Warm, WarmDark);
        else
            SetPill("READY TO PLAY", Mint, MintDark);

        current.ForeColor = installed != null && !needed ? Mint : Color.White;
        latest.ForeColor = release != null && (installed == null || installed < Target) ? Mint : Color.White;

        main.Enabled = !working && !unknown && game != null && (queued || needed || readyToLaunch);
        if (queued)
        {
            main.Text = "Cancel queued update";
            main.BackColor = Warm;
            main.ForeColor = Ink;
            main.FlatAppearance.MouseOverBackColor = Color.FromArgb(255, 202, 134);
        }
        else if (working)
        {
            main.Text = "Please wait…";
            main.BackColor = Mint;
            main.ForeColor = Ink;
        }
        else if (needed)
        {
            main.BackColor = Mint;
            main.ForeColor = Ink;
            main.FlatAppearance.MouseOverBackColor = Color.FromArgb(118, 245, 207);
            if (installed != null && installed >= Target && managerOutdated)
                main.Text = "Update manager to " + Target + (running ? " on exit" : "");
            else if (installed == null)
                main.Text = "Install PlayLink " + Target + (running ? " on exit" : "");
            else
                main.Text = "Update to " + Target + (running ? " on exit" : "");
        }
        else if (!running)
        {
            main.BackColor = Mint;
            main.ForeColor = Ink;
            main.FlatAppearance.MouseOverBackColor = Color.FromArgb(118, 245, 207);
            main.Text = "Launch People Playground";
        }
        else
        {
            main.Text = "Up to date — press F4 in a map";
        }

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
        Note("Checking for the latest stable release on GitHub…");
        Task.Factory.StartNew<Setup.Release>(Setup.Latest)
            .ContinueWith(
                t =>
                {
                    working = false;
                    release = t.IsFaulted ? null : t.Result;
                    latest.Text = release == null ? "Offline" : Target.ToString();
                    if (t.Exception != null)
                    {
                        Note("GitHub is unavailable. You can still install bundled version " + Setup.Version +
                                 " or restore a backup.",
                             true);
                    }
                    else if (installed == null)
                        Note("Ready to install PlayLink " + Target +
                             ". Your existing saves, settings, and contraptions will stay untouched.");
                    else if (installed < Target)
                        Note("PlayLink " + Target +
                             " is available. Both players need the same version. Updates the mod and this manager.");
                    else if (Setup.SelfNeedsUpdate(release))
                        Note("PlayLink is current, and a newer PlayLink Manager (" + Target +
                             ") is available. Update to keep this launcher current.");
                    else
                        Note("PlayLink " + installed +
                             " is up to date. Launch People Playground and press F4 in a map to start co-op.");
                    Buttons();
                    if (queueRequested && NeedsAction && main.Enabled)
                    {
                        queueRequested = false;
                        Go(null, EventArgs.Empty);
                    }
                    queueRequested = false;
                },
                TaskScheduler.FromCurrentSynchronizationContext());
    }

    void LaunchGame()
    {
        try
        {
            Process.Start(new ProcessStartInfo("steam://rungameid/1118200") { UseShellExecute = true });
            Note("Launching People Playground via Steam… Open a map and press F4 to invite a friend.");
        }
        catch (Exception e)
        {
            Note("Could not open Steam automatically: " + e.Message, true);
        }
    }

    void Go(object sender, EventArgs args)
    {
        if (queued)
        {
            queued = false;
            Note("Queued update cancelled. No files were changed.");
            Buttons();
            return;
        }
        if (!NeedsAction)
        {
            LaunchGame();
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
        bool needManagerFirst = release != null && release.Number > Setup.Bundled &&
                                Setup.HasManagerAsset(release) && !Setup.GameMatches(game);
        if (needManagerFirst)
        {
            working = true;
            Buttons();
            Note("Updating PlayLink Manager for this People Playground build…");
            Task.Factory.StartNew(() => Setup.SelfUpdateAndRelaunch(release, game, true)).ContinueWith(
                t =>
                {
                    working = false;
                    if (t.IsFaulted)
                    {
                        Note(t.Exception.GetBaseException().Message, true);
                        Buttons();
                        return;
                    }
                    if (t.Result)
                    {
                        Application.Exit();
                        return;
                    }
                    Note("Select the Steam folder for People Playground build 27681857.", true);
                    Buttons();
                },
                TaskScheduler.FromCurrentSynchronizationContext());
            return;
        }
        Change(() => Setup.Update(game, release),
               "PlayLink is ready! Click Launch People Playground below, open a map, and press F4.");
    }

    void Rollback(object sender, EventArgs args)
    {
        if (MessageBox.Show(this,
                            "Restore the previous PlayLink version? The current version will become your backup.",
                            "Restore previous version", MessageBoxButtons.OKCancel) != DialogResult.OK)
            return;
        Change(() => Setup.Restore(game),
               "Previous version restored. Both players must run the same PlayLink version.");
    }

    void RemoveMod(object sender, EventArgs args)
    {
        if (MessageBox.Show(
                this,
                "Remove PlayLink and its loader? Your manager, backup, logs, and game saves will stay safe.",
                "Remove PlayLink", MessageBoxButtons.OKCancel) != DialogResult.OK)
            return;
        Change(() => Setup.RemoveMod(game), "PlayLink removed. You can reinstall anytime from this window.");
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

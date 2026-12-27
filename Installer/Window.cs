using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

sealed class Window : Form
{
    static readonly Color Bg = Color.FromArgb(17, 17, 17),             // #111111
                          Panel = Color.FromArgb(25, 25, 25),          // #191919
                          Btn = Color.FromArgb(34, 34, 34),            // #222222
                          BtnPrimary = Color.FromArgb(42, 42, 42),     // #2A2A2A
                          BtnHover = Color.FromArgb(45, 45, 45),       // #2D2D2D
                          BtnDown = Color.FromArgb(29, 29, 29),        // #1D1D1D
                          Border = Color.FromArgb(58, 58, 58),         // #3A3A3A
                          BorderStrong = Color.FromArgb(90, 90, 90),   // #5A5A5A
                          TextMain = Color.FromArgb(232, 232, 232),    // #E8E8E8
                          TextMuted = Color.FromArgb(136, 136, 136),   // #888888
                          TextDisabled = Color.FromArgb(96, 96, 96),   // #606060
                          DotOk = Color.FromArgb(74, 222, 128),        // #4ADE80
                          Danger = Color.FromArgb(224, 82, 82);        // #E05252

    readonly Label current, latest, message, location, statusText;
    readonly Panel statusDot, headerBar;
    readonly Button main, refresh, rollback, remove, browse;
    readonly Timer timer = new Timer { Interval = 1400 };
    readonly ToolTip tips = new ToolTip { InitialDelay = 300, ReshowDelay = 120, AutoPopDelay = 6000 };
    Color dotColor = TextMuted;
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

    static Panel Box(Control parent, int x, int y, int w, int h, Color fill, bool border = true)
    {
        var box = new Panel { BackColor = fill };
        box.SetBounds(x, y, w, h);
        if (border)
        {
            box.Paint += delegate(object s, PaintEventArgs e) {
                using (var pen = new Pen(Border))
                    e.Graphics.DrawRectangle(pen, 0, 0, box.Width - 1, box.Height - 1);
            };
        }
        parent.Controls.Add(box);
        return box;
    }

    static Label MakeLabel(Control parent, string text, int x, int y, int w, int h, float size,
                           Color color, Color back, string font = "Segoe UI", FontStyle style = FontStyle.Regular,
                           ContentAlignment align = ContentAlignment.MiddleLeft)
    {
        var label = new Label { Text = text,
                                ForeColor = color,
                                BackColor = back,
                                UseMnemonic = false,
                                AutoEllipsis = true,
                                TextAlign = align,
                                Font = new Font(font, size, style) };
        label.SetBounds(x, y, w, h);
        parent.Controls.Add(label);
        return label;
    }

    static Button FlatBtn(Control parent, string text, int x, int y, int w, int h, EventHandler click,
                          bool primary = false, bool destructive = false)
    {
        Color normalBg = primary ? BtnPrimary : Btn;
        Color normalFg = destructive ? Danger : TextMain;
        Color normalBorder = primary ? BorderStrong : Border;
        var b = new Button { Text = text,
                             Cursor = Cursors.Hand,
                             FlatStyle = FlatStyle.Flat,
                             ForeColor = normalFg,
                             BackColor = normalBg,
                             Font = new Font("Segoe UI Semibold", primary ? 9.5f : 8.75f),
                             UseVisualStyleBackColor = false };
        b.FlatAppearance.BorderSize = 1;
        b.FlatAppearance.BorderColor = normalBorder;
        b.FlatAppearance.MouseOverBackColor = BtnHover;
        b.FlatAppearance.MouseDownBackColor = BtnDown;
        b.SetBounds(x, y, w, h);
        b.EnabledChanged += delegate {
            b.ForeColor = b.Enabled ? (destructive ? Danger : TextMain) : TextDisabled;
            b.FlatAppearance.BorderColor = b.Enabled ? (primary ? BorderStrong : Border) : Border;
            b.BackColor = b.Enabled ? normalBg : Panel;
        };
        b.Paint += delegate(object sender, PaintEventArgs e) {
            if (b.Enabled)
                return;
            e.Graphics.Clear(Panel);
            using (var pen = new Pen(Border))
                e.Graphics.DrawRectangle(pen, 0, 0, b.Width - 1, b.Height - 1);
            TextRenderer.DrawText(
                e.Graphics, b.Text, b.Font, b.ClientRectangle, TextDisabled,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        };
        b.Click += click;
        parent.Controls.Add(b);
        return b;
    }

    public Window(string path, bool request)
    {
        game = path;
        queueRequested = request;
        Text = "PlayLink Manager";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Font = new Font("Segoe UI", 9f);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(480, 302);
        BackColor = Bg;
        ForeColor = TextMain;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        // Top header bar
        headerBar = Box(this, 0, 0, 480, 38, Panel, false);
        headerBar.Paint += delegate(object s, PaintEventArgs e) {
            using (var pen = new Pen(Border))
                e.Graphics.DrawLine(pen, 0, headerBar.Height - 1, headerBar.Width, headerBar.Height - 1);
        };
        MakeLabel(headerBar, "PLAYLINK", 14, 0, 72, 37, 9.5f, TextMain, Panel, "Segoe UI Semibold", FontStyle.Bold);
        MakeLabel(headerBar, "MANAGER", 86, 1, 80, 36, 8f, TextMuted, Panel, "Segoe UI Semibold");

        statusText = MakeLabel(headerBar, "CHECKING", 296, 0, 152, 37, 7.75f, TextMuted, Panel,
                               "Segoe UI Semibold", FontStyle.Regular, ContentAlignment.MiddleRight);
        statusDot = new Panel { BackColor = Panel };
        statusDot.SetBounds(454, 15, 8, 8);
        statusDot.Paint += delegate(object s, PaintEventArgs e) {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var brush = new SolidBrush(dotColor))
                e.Graphics.FillEllipse(brush, 0, 0, 7, 7);
        };
        headerBar.Controls.Add(statusDot);

        // Installed / Latest readout panel
        var versions = Box(this, 16, 50, 448, 56, Panel);
        versions.Paint += delegate(object s, PaintEventArgs e) {
            using (var pen = new Pen(Border))
            {
                e.Graphics.DrawRectangle(pen, 0, 0, versions.Width - 1, versions.Height - 1);
                e.Graphics.DrawLine(pen, 224, 10, 224, versions.Height - 11);
            }
        };
        MakeLabel(versions, "INSTALLED", 14, 8, 196, 14, 7.25f, TextMuted, Panel, "Segoe UI Semibold");
        current = MakeLabel(versions, "...", 14, 24, 196, 24, 13.5f, TextMain, Panel, "Consolas", FontStyle.Bold);

        MakeLabel(versions, "LATEST", 238, 8, 196, 14, 7.25f, TextMuted, Panel, "Segoe UI Semibold");
        latest = MakeLabel(versions, "...", 238, 24, 196, 24, 13.5f, TextMain, Panel, "Consolas", FontStyle.Bold);

        // Game folder picker
        var folderBar = Box(this, 16, 114, 448, 50, Panel);
        MakeLabel(folderBar, "GAME FOLDER", 14, 7, 340, 14, 7.25f, TextMuted, Panel, "Segoe UI Semibold");
        location = MakeLabel(folderBar, "", 14, 23, 344, 19, 8.25f, TextMain, Panel, "Consolas");
        browse = FlatBtn(folderBar, "Browse", 366, 11, 70, 28, Browse);

        // Status line
        message = MakeLabel(this, "Checking GitHub for the latest release.", 16, 172, 448, 32, 8.5f,
                            TextMuted, Bg, "Segoe UI", FontStyle.Regular, ContentAlignment.MiddleLeft);

        // Primary action button
        main = FlatBtn(this, "Checking...", 16, 212, 448, 34, Go, primary: true);

        // Secondary actions row
        refresh = FlatBtn(this, "Check Updates", 16, 254, 144, 30, Check);
        rollback = FlatBtn(this, "Rollback", 168, 254, 144, 30, Rollback);
        remove = FlatBtn(this, "Uninstall", 320, 254, 144, 30, RemoveMod, destructive: true);

        tips.SetToolTip(browse, "Select the folder containing People Playground.exe");
        tips.SetToolTip(refresh, "Re-check GitHub for the latest release");
        tips.SetToolTip(rollback, "Restore the previous PlayLink version");
        tips.SetToolTip(remove, "Remove PlayLink and BepInEx loader");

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
                        "An update is queued for when People Playground closes. Cancel and exit?",
                        "Queued Update", MessageBoxButtons.YesNo, MessageBoxIcon.Question) !=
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

    void SetStatus(string label, Color color)
    {
        statusText.Text = label;
        dotColor = color;
        statusDot.Invalidate();
    }

    void Buttons()
    {
        bool running = game != null && Setup.Running(game);
        bool managerOutdated = Setup.SelfNeedsUpdate(release);
        bool needed = NeedsAction;
        bool readyToLaunch = !working && !unknown && game != null && !queued && !needed && !running;

        if (working)
            SetStatus("WORKING", TextMuted);
        else if (queued)
            SetStatus("QUEUED", TextMuted);
        else if (unknown || game == null)
            SetStatus("FOLDER REQUIRED", Danger);
        else if (installed == null)
            SetStatus("NOT INSTALLED", TextMuted);
        else if (needed)
            SetStatus("UPDATE AVAILABLE", TextMain);
        else if (running)
            SetStatus("GAME RUNNING", DotOk);
        else
            SetStatus("UP TO DATE", DotOk);

        main.Enabled = !working && !unknown && game != null && (queued || needed || readyToLaunch);
        if (queued)
        {
            main.Text = "Cancel Queued Update";
            main.ForeColor = Danger;
        }
        else if (working)
        {
            main.Text = "Working...";
            main.ForeColor = TextDisabled;
        }
        else if (needed)
        {
            main.ForeColor = TextMain;
            if (installed != null && installed >= Target && managerOutdated)
                main.Text = "Update Manager " + Target + (running ? " (on exit)" : "");
            else if (installed == null)
                main.Text = "Install " + Target + (running ? " (on exit)" : "");
            else
                main.Text = "Update to " + Target + (running ? " (on exit)" : "");
        }
        else if (!running)
        {
            main.ForeColor = TextMain;
            main.Text = "Launch People Playground";
        }
        else
        {
            main.Text = "Installed (Game Running)";
            main.ForeColor = TextDisabled;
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
            throw new IOException("Folder does not contain People Playground.exe.");
        installed = Setup.Current(game);
        current.Text = installed == null ? "None" : installed.ToString();
        unknown = false;
    }

    void Note(string text, bool error = false)
    {
        message.Text = text;
        message.ForeColor = error ? Danger : TextMuted;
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
            current.Text = "Invalid";
            Note(ex.Message, true);
            Buttons();
            return;
        }
        working = true;
        Buttons();
        Note("Checking GitHub for the latest release.");
        Task.Factory.StartNew<Setup.Release>(Setup.Latest)
            .ContinueWith(
                t =>
                {
                    working = false;
                    release = t.IsFaulted ? null : t.Result;
                    latest.Text = release == null ? "Offline" : Target.ToString();
                    if (t.Exception != null)
                        Note("GitHub unreachable. Bundled " + Setup.Version + " available locally.", true);
                    else if (installed == null)
                        Note("Ready to install PlayLink " + Target + ".");
                    else if (installed < Target)
                        Note("Update " + Target + " available.");
                    else if (Setup.SelfNeedsUpdate(release))
                        Note("Manager update " + Target + " available.");
                    else
                        Note("Up to date (" + installed + ").");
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
            Note("Launching People Playground.");
        }
        catch (Exception e)
        {
            Note("Steam launch failed: " + e.Message, true);
        }
    }

    void Go(object sender, EventArgs args)
    {
        if (queued)
        {
            queued = false;
            Note("Queued update cancelled.");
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
            Note("Close People Playground to apply the update.");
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
            Note("Updating PlayLink Manager.");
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
                    Note("Unsupported game build in selected folder.", true);
                    Buttons();
                },
                TaskScheduler.FromCurrentSynchronizationContext());
            return;
        }
        Change(() => Setup.Update(game, release), "PlayLink " + Target + " installed.");
    }

    void Rollback(object sender, EventArgs args)
    {
        if (MessageBox.Show(this,
                            "Restore the previous PlayLink version?",
                            "Rollback", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;
        Change(() => Setup.Restore(game), "Previous version restored.");
    }

    void RemoveMod(object sender, EventArgs args)
    {
        if (MessageBox.Show(this,
                            "Uninstall PlayLink and its loader? Saves and contraptions are kept.",
                            "Uninstall", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            return;
        Change(() => Setup.RemoveMod(game), "PlayLink uninstalled.");
    }

    void Change(Action change, string success)
    {
        working = true;
        Buttons();
        Note("Applying changes.");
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
                   new FolderBrowserDialog { Description = "Select the folder containing People Playground.exe",
                                             ShowNewFolderButton = false })
        {
            if (pick.ShowDialog(this) != DialogResult.OK)
                return;
            game = pick.SelectedPath;
            Check(null, EventArgs.Empty);
        }
    }
}

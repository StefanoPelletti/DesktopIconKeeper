// DesktopIconKeeper - keeps the same desktop icon layout on every screen setup.
//
// Runs in the background with a tray icon (right-click for the menu, double-click = put icons
// back). There is ONE layout, stored as grid cells counted from the top-left of the main screen,
// so it looks the same on the laptop alone or on any dock, whatever the resolution or scaling.
// While the screens stay the same it saves the icon positions (only after two identical reads,
// so a half-finished change is never stored). When the screens change it stops saving, waits
// for Windows to settle, puts the icons back in their cells, then resumes saving. Icons whose
// cell is off a smaller screen go to the nearest free cell and return on bigger screens; that
// temporary spot is never saved. Icons that appear later (e.g. OneDrive still syncing the
// Desktop) are moved to their cell as soon as they show up. The layout can be exported to a file
// and imported on another / a freshly reset PC; items are matched by full path, else file name.
//
// Usage:  DesktopIconKeeper.exe                  run in the background (one instance per user)
//         DesktopIconKeeper.exe --status         print the screens, the grid and the saved layout
//         DesktopIconKeeper.exe --save           save the current layout now
//         DesktopIconKeeper.exe --restore        put the icons back in their saved cells now
//         DesktopIconKeeper.exe --export <file>  write the layout to a file
//         DesktopIconKeeper.exe --import <file>  load a layout from such a file and apply it
//         DesktopIconKeeper.exe --version        print the version
//         DesktopIconKeeper.exe --check-update   print the latest version on GitHub
//         DesktopIconKeeper.exe --update         install the latest version (a running copy restarts into it)
//         DesktopIconKeeper.exe --probe          print the grid check and every icon's pixel position and cell
//         DesktopIconKeeper.exe --selftest       check the grid logic on made-up desktops at 100%-300% scaling
//
// Updates come from the GitHub releases of Program.Repo: the tray menu checks once a day (can be
// turned off) and on demand; the new exe is checked against its SHA-256 and swapped in place.
//
// Portable: data (layouts + log) lives in DesktopIconKeeper-data\ next to the exe; the repo build
// (bin\ beside this source file) uses ..\local\ instead.
// Build with build.ps1 (uses the .NET Framework csc that ships with Windows).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("DesktopIconKeeper")]
[assembly: System.Reflection.AssemblyProduct("DesktopIconKeeper")]
[assembly: System.Reflection.AssemblyDescription("Keeps the same desktop icon layout on every screen setup")]
[assembly: System.Reflection.AssemblyVersion(Program.Version)]
[assembly: System.Reflection.AssemblyFileVersion(Program.Version)]

static class Program
{
    // Bump for every release; the release tag must be "v" + this (the release workflow checks it).
    public const string Version = "1.1.0";
    public const string Repo = "StefanoPelletti/DesktopIconKeeper";
    public const string Title = "Desktop icons";

    [STAThread]
    static int Main(string[] args)
    {
        Native.TrySetDpiAware();
        string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        bool afterUpdate = cmd == "--after-update"; // started by the previous version after an update
        if (cmd != "" && !afterUpdate)
        {
            Native.AttachConsole(-1);
            Console.WriteLine();
            try { return Cli.Run(cmd, args.Length > 1 ? args[1] : null); }
            catch (Exception e) { Console.WriteLine("error: " + e); return 1; }
        }

        bool created;
        using (var mutex = new Mutex(true, "Local\\DesktopIconKeeper", out created))
        {
            if (!created)
            {
                if (!afterUpdate) return 0; // already running
                // The old version is quitting: wait for it to let go.
                try { if (!mutex.WaitOne(20000)) return 0; }
                catch (AbandonedMutexException) { } // it exited without releasing: ours now
            }
            Updater.CleanupOld();
            Log.Write("started v" + Version + " (pid " + System.Diagnostics.Process.GetCurrentProcess().Id + ")" + (afterUpdate ? " after an update" : ""));
            var keeper = new Keeper(afterUpdate);
            Application.Run(keeper);
            Log.Write("stopped");
        }
        return 0;
    }
}

static class Cli
{
    public static int Run(string cmd, string file)
    {
        if (cmd == "--version") { Console.WriteLine("DesktopIconKeeper " + Program.Version); return 0; }
        if (cmd == "--check-update" || cmd == "--update")
        {
            Console.WriteLine("this copy: " + Program.Version + "  (" + Application.ExecutablePath + ")");
            var r = Updater.Latest();
            if (r == null) { Console.WriteLine("no releases published yet on " + Updater.ReleasesPage); return 0; }
            Console.WriteLine("latest:    " + r.V + "  (" + r.Page + ")");
            if (r.V <= Updater.Current) { Console.WriteLine("up to date"); return 0; }
            if (cmd == "--check-update") { Console.WriteLine("an update is available; install it with --update"); return 0; }
            Updater.Install(r);
            Console.WriteLine("installed " + r.V);
            if (Updater.SignalRunning()) Console.WriteLine("the running copy restarts into it within a few seconds");
            return 0;
        }
        if (cmd == "--export" || cmd == "--import")
        {
            if (string.IsNullOrEmpty(file)) { Console.WriteLine("give a file name"); return 1; }
            if (cmd == "--export") { Console.WriteLine("exported " + Transfer.Export(file) + " icons to " + file); return 0; }
            var r = Transfer.Import(file);
            Console.WriteLine(r.Summary());
            return 0;
        }
        if (cmd == "--probe") return DesktopView.Probe();
        if (cmd == "--selftest") return Grid.SelfTest();
        string fp = Screens.Fingerprint();
        Console.WriteLine("setup:  " + fp);
        Console.WriteLine("file:   " + Store.PathName);
        using (var d = DesktopView.Open())
        {
            if (d == null) { Console.WriteLine(DesktopView.LastProblem != null ? "grid not trusted now: " + DesktopView.LastProblem : "desktop view not available"); return 1; }
            var now = d.Read();
            Console.WriteLine("icons:  " + now.Count + (d.AutoArrange ? "  (WARNING: Auto arrange is ON; restore cannot work)" : ""));
            Console.WriteLine("grid:   cells of " + d.Spacing.X + "x" + d.Spacing.Y + " px from the main screen's top-left; positions below are column,row (" + d.GridNote + ")");
            var saved = Store.Load();
            if (cmd == "--status")
            {
                if (saved == null) { Console.WriteLine("saved:  nothing yet"); return 0; }
                int differ = 0, missing = 0;
                foreach (var kv in saved)
                {
                    Pt p;
                    if (!now.TryGetValue(kv.Key, out p)) missing++;
                    else if (p.X != kv.Value.X || p.Y != kv.Value.Y) differ++;
                }
                Console.WriteLine("saved:  " + saved.Count + " icons; " + differ + " currently elsewhere, " + missing + " no longer on the desktop");
                foreach (var kv in now) Console.WriteLine("  " + kv.Value.X + "," + kv.Value.Y + "  " + kv.Key);
                return 0;
            }
            if (cmd == "--save") { Store.Save(now); Console.WriteLine("saved " + now.Count + " icons"); return 0; }
            if (cmd == "--restore")
            {
                if (saved == null) { Console.WriteLine("nothing saved yet"); return 1; }
                Console.WriteLine("moved " + d.Apply(saved) + " icons");
                return 0;
            }
        }
        Console.WriteLine("unknown command; use --status, --save, --restore, --export, --import, --version, --check-update, --update, --probe or --selftest");
        return 1;
    }
}

// The background loop: an invisible ApplicationContext with a tray icon, a timer and system-event hooks.
class Keeper : ApplicationContext
{
    const int TickMs = 2000;
    static readonly TimeSpan Settle = TimeSpan.FromSeconds(5);     // setup must be unchanged this long
    static readonly TimeSpan SecondPass = TimeSpan.FromSeconds(4); // re-apply once, Explorer sometimes moves late

    enum Phase { Settling, Restored, Stable }

    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly NotifyIcon tray = new NotifyIcon();
    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly Icon iconOn = Tray.MakeIcon(true), iconOff = Tray.MakeIcon(false);
    Phase phase = Phase.Settling;
    bool paused;
    string current;       // setup whose layout is being kept (valid in Restored/Stable)
    string pending;       // setup being waited on while settling
    DateTime pendingSince = DateTime.Now;
    DateTime restoredAt;
    Dictionary<string, Pt> lastRead;       // previous read, to require two identical reads before saving
    Dictionary<string, Pt> lastSavedItems; // what the last save contained (the file may hold more)
    Dictionary<string, Pt> restoreLayout;  // layout applied on the last switch, re-applied in the second pass
    volatile bool displayEvent;

    // Updates: a daily check (first one a minute after start), a signal from `--update` run in a
    // console, and the release found by the last check if it is newer than this copy.
    readonly EventWaitHandle restartSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Updater.RestartEventName);
    SynchronizationContext ui;
    DateTime nextUpdateCheck = DateTime.Now.AddMinutes(1);
    Updater.Release available;
    string notifiedTag;
    bool checking, installing;

    public Keeper(bool justUpdated)
    {
        SystemEvents.DisplaySettingsChanged += delegate { displayEvent = true; };
        SystemEvents.PowerModeChanged += delegate(object s, PowerModeChangedEventArgs e) { displayEvent = true; };
        SystemEvents.SessionSwitch += delegate(object s, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.ConsoleConnect) displayEvent = true;
        };
        pending = Screens.Fingerprint(); // at startup behave like a switch: restore first, then keep

        menu.Opening += delegate { BuildMenu(); };
        menu.Items.Add("-"); // placeholder so Opening fires
        tray.ContextMenuStrip = menu;
        tray.Icon = iconOn;
        tray.Visible = true;
        tray.DoubleClick += delegate { RestoreNow(); };
        tray.BalloonTipClicked += delegate { if (available != null) PromptUpdate(); };
        UpdateTray();
        ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        if (justUpdated)
            tray.ShowBalloonTip(8000, Program.Title + " updated", "Now running version " + Program.Version + ". Your layout is unchanged.", ToolTipIcon.Info);

        timer.Interval = TickMs;
        timer.Tick += delegate
        {
            try { UpdateHousekeeping(); } catch (Exception e) { Log.Write("update error: " + e.Message); }
            try { Tick(); } catch (Exception e) { Log.Write("tick error: " + e.Message); }
            UpdateTray();
        };
        timer.Start();
    }

    // --- updates -------------------------------------------------------------------------

    void UpdateHousekeeping()
    {
        if (restartSignal.WaitOne(0))
        {
            Version onDisk = Updater.VersionOf(Application.ExecutablePath);
            if (onDisk != null && onDisk != Updater.Current) { Log.Write("the exe on disk is now v" + onDisk + "; restarting into it"); RestartIntoNew(); return; }
            Log.Write("restart requested, but the exe on disk is this same version; ignored");
        }
        if (DateTime.Now >= nextUpdateCheck)
        {
            nextUpdateCheck = DateTime.Now.AddHours(24);
            if (Updater.AutoCheck) CheckForUpdate(false);
        }
    }

    // Asks GitHub in the background; `manual` = the user asked, so always report the outcome.
    void CheckForUpdate(bool manual)
    {
        if (checking || installing) return;
        checking = true;
        ThreadPool.QueueUserWorkItem(delegate
        {
            Updater.Release r = null; Exception err = null;
            try { r = Updater.Latest(); } catch (Exception e) { err = e; }
            ui.Post(delegate { checking = false; CheckDone(r, err, manual); }, null);
        });
    }

    void CheckDone(Updater.Release r, Exception err, bool manual)
    {
        if (err != null)
        {
            Log.Write("update check failed: " + err.Message);
            if (manual) MessageBox.Show("Couldn't check for updates:\n\n" + err.Message, Program.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (r == null || r.V <= Updater.Current)
        {
            available = null;
            if (manual) MessageBox.Show("You have the latest version (" + Program.Version + ").", Program.Title);
            return;
        }
        available = r;
        if (manual) { PromptUpdate(); return; }
        if (notifiedTag == r.Tag) return; // one balloon per version; the menu keeps offering it
        notifiedTag = r.Tag;
        Log.Write("update available: " + r.V);
        tray.ShowBalloonTip(15000, Program.Title + ": update available",
            "Version " + r.V + " is out (you have " + Program.Version + "). Click here to update.", ToolTipIcon.Info);
    }

    void PromptUpdate()
    {
        var r = available;
        if (r == null || installing) return;
        string notes = (r.Notes ?? "").Trim();
        if (notes.Length > 1500) notes = notes.Substring(0, 1500) + "...";
        var answer = MessageBox.Show("Version " + r.V + " is available (you have " + Program.Version + ")." +
            (notes != "" ? "\n\nWhat's new:\n" + notes : "") +
            "\n\nUpdate now? The app restarts by itself; your saved layout is kept.",
            Program.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;
        installing = true;
        ThreadPool.QueueUserWorkItem(delegate
        {
            Exception err = null;
            try { Updater.Install(r); } catch (Exception e) { err = e; }
            ui.Post(delegate
            {
                installing = false;
                if (err == null) { RestartIntoNew(); return; }
                Log.Write("update failed: " + err.Message);
                MessageBox.Show("The update didn't go through; this version keeps running.\n\n" + err.Message +
                    "\n\nYou can also download it by hand from " + Updater.ReleasesPage, Program.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }, null);
        });
    }

    // The exe at our path has been replaced: start it and quit (it waits for us to let go).
    void RestartIntoNew()
    {
        try { System.Diagnostics.Process.Start(Application.ExecutablePath, "--after-update"); }
        catch (Exception e)
        {
            Log.Write("could not start the new version: " + e.Message);
            MessageBox.Show("The new version is installed but didn't start:\n\n" + e.Message +
                "\n\nThis copy keeps running; the new one starts next time (or start it by hand).", Program.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        Quit();
    }

    // --- tray ----------------------------------------------------------------------------

    void UpdateTray()
    {
        string state;
        if (paused) state = "Paused";
        else if (phase == Phase.Stable) state = "Keeping: " + Tray.Describe(current);
        else state = "Waiting for screens to settle";
        string text = "Desktop icons: " + state;
        tray.Text = text.Length > 63 ? text.Substring(0, 60) + "..." : text;
        tray.Icon = paused ? iconOff : iconOn;
    }

    void BuildMenu()
    {
        menu.Items.Clear();
        var head = new ToolStripMenuItem(paused ? "Paused: not saving or restoring"
            : phase == Phase.Stable ? "Keeping one layout, now on: " + Tray.Describe(current)
            : "Waiting for screens to settle...") { Enabled = false };
        menu.Items.Add(head);
        menu.Items.Add(new ToolStripSeparator());

        var restore = new ToolStripMenuItem("Put icons back now", null, delegate { RestoreNow(); });
        restore.Enabled = !paused && Store.Load() != null;
        restore.Font = new Font(restore.Font, FontStyle.Bold); // also the double-click action
        menu.Items.Add(restore);
        var save = new ToolStripMenuItem("Save layout now", null, delegate { SaveNow(); });
        save.Enabled = !paused;
        menu.Items.Add(save);
        menu.Items.Add(new ToolStripMenuItem(paused ? "Resume (puts icons back to the saved layout)" : "Pause", null,
            delegate { TogglePause(); }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Export layout to a file...", null, delegate { ExportDialog(); }));
        menu.Items.Add(new ToolStripMenuItem("Import layout from a file...", null, delegate { ImportDialog(); }));
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add(new ToolStripMenuItem("Open log", null, delegate { Tray.Open(Log.PathName); }));
        menu.Items.Add(new ToolStripMenuItem("Open data folder", null, delegate { Tray.Open(Store.Dir); }));
        var startup = new ToolStripMenuItem("Start with Windows", null, delegate { Tray.SetStartup(!Tray.StartupEnabled()); });
        startup.Checked = Tray.StartupEnabled();
        menu.Items.Add(startup);
        menu.Items.Add(new ToolStripSeparator());

        if (available != null && available.V > Updater.Current)
        {
            var up = new ToolStripMenuItem("Update to version " + available.V + "...", null, delegate { PromptUpdate(); });
            up.Font = new Font(up.Font, FontStyle.Bold);
            up.Enabled = !installing;
            menu.Items.Add(up);
        }
        else
        {
            var check = new ToolStripMenuItem(checking ? "Checking for updates..." : "Check for updates (you have " + Program.Version + ")",
                null, delegate { CheckForUpdate(true); });
            check.Enabled = !checking && !installing;
            menu.Items.Add(check);
        }
        var auto = new ToolStripMenuItem("Check for updates daily", null, delegate { Updater.AutoCheck = !Updater.AutoCheck; });
        auto.Checked = Updater.AutoCheck;
        menu.Items.Add(auto);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Quit", null, delegate { Quit(); }));
    }

    void RestoreNow()
    {
        if (paused) return;
        var saved = Store.Load();
        if (saved == null) return;
        using (var d = DesktopView.Open())
            if (d != null) Log.Write("manual restore moved " + d.Apply(saved) + " icons");
        lastRead = null;
    }

    void SaveNow()
    {
        string fp = Screens.Fingerprint();
        using (var d = DesktopView.Open())
        {
            if (d == null) return;
            var items = d.Read();
            if (items.Count == 0) return;
            Store.Save(DesktopView.Unpark(items));
            Log.Write("manual save of " + items.Count + " icons on " + fp);
            if (fp == current) lastSavedItems = items;
        }
    }

    void ExportDialog()
    {
        if (!paused && phase == Phase.Stable) SaveNow(); // include the very latest positions
        using (var dlg = new SaveFileDialog())
        {
            dlg.Title = "Export desktop icon layout";
            dlg.Filter = "Desktop icon layouts (*.txt)|*.txt";
            dlg.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            dlg.FileName = "Desktop icon layout - " + Environment.MachineName + " - " + DateTime.Now.ToString("yyyy-MM-dd") + ".txt";
            if (dlg.ShowDialog() != DialogResult.OK) return;
            try
            {
                int n = Transfer.Export(dlg.FileName);
                Log.Write("exported " + n + " icons to " + dlg.FileName);
                MessageBox.Show("Exported the positions of " + n + " icons to:\n\n" + dlg.FileName +
                    "\n\nKeep it somewhere that survives a reset (OneDrive, a USB stick).", "Desktop icons");
            }
            catch (Exception e) { MessageBox.Show("Export failed: " + e.Message, "Desktop icons", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }
    }

    void ImportDialog()
    {
        using (var dlg = new OpenFileDialog())
        {
            dlg.Title = "Import desktop icon layout";
            dlg.Filter = "Desktop icon layouts (*.txt)|*.txt|All files (*.*)|*.*";
            dlg.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (dlg.ShowDialog() != DialogResult.OK) return;
            try
            {
                var r = Transfer.Import(dlg.FileName);
                Log.Write("import from " + dlg.FileName + ": " + r.Summary().Replace("\n", " "));
                lastRead = null; lastSavedItems = null;
                MessageBox.Show(r.Summary(), "Desktop icons");
            }
            catch (Exception e) { MessageBox.Show("Import failed: " + e.Message, "Desktop icons", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }
    }

    void TogglePause()
    {
        paused = !paused;
        Log.Write(paused ? "paused" : "resumed");
        if (!paused) BeginSwitch(Screens.Fingerprint(), "resume"); // restores, then keeps again
        UpdateTray();
    }

    void Quit()
    {
        timer.Stop();
        tray.Visible = false;
        tray.Dispose();
        ExitThread();
    }

    // --- keeping -------------------------------------------------------------------------

    void BeginSwitch(string fp, string why)
    {
        Log.Write("change detected (" + why + "), saving paused");
        phase = Phase.Settling;
        pending = fp;
        pendingSince = DateTime.Now;
        lastRead = null;
    }

    void Tick()
    {
        if (paused) { displayEvent = false; return; }
        string fp = Screens.Fingerprint();

        if (phase == Phase.Settling)
        {
            if (displayEvent) { displayEvent = false; pendingSince = DateTime.Now; }
            if (fp != pending) { pending = fp; pendingSince = DateTime.Now; return; }
            if (DateTime.Now - pendingSince < Settle) return;
            using (var d = DesktopView.Open())
            {
                if (d == null) return; // Explorer not ready yet; try again next tick
                var saved = Store.Load();
                if (saved == null) Log.Write("no saved layout yet; screens: " + fp);
                else Log.Write("restored " + d.Apply(saved) + " icons on " + fp + DesktopView.ParkedNote());
                if (d.AutoArrange) Log.Write("WARNING: Auto arrange icons is on; positions cannot be kept");
            }
            current = fp;
            restoreLayout = Store.Load();
            lastSavedItems = null;
            restoredAt = DateTime.Now;
            phase = Phase.Restored;
            return;
        }

        if (fp != current) { BeginSwitch(fp, "setup changed"); return; }
        if (displayEvent) { displayEvent = false; BeginSwitch(fp, "display/power event"); return; }

        if (phase == Phase.Restored)
        {
            if (DateTime.Now - restoredAt < SecondPass) return;
            if (restoreLayout != null)
                using (var d = DesktopView.Open())
                    if (d != null) { int n = d.Apply(restoreLayout); if (n > 0) Log.Write("second pass moved " + n + " icons"); }
            phase = Phase.Stable;
            Log.Write("saving resumed");
            return;
        }

        // Stable: save only when two reads in a row agree and the setup did not move under us.
        Dictionary<string, Pt> items;
        using (var d = DesktopView.Open())
        {
            if (d == null) { lastRead = null; return; }
            items = d.Read();
        }
        if (Screens.Fingerprint() != current || displayEvent) { lastRead = null; return; }
        if (items.Count == 0) return;

        // Icons that just appeared (new file, OneDrive sync) go to their remembered place, if any.
        if (lastRead != null)
        {
            var arrived = new List<string>();
            foreach (var k in items.Keys) if (!lastRead.ContainsKey(k)) arrived.Add(k);
            if (arrived.Count > 0)
            {
                var stored = Store.Load();
                if (stored != null)
                    using (var d = DesktopView.Open())
                        if (d != null)
                        {
                            int n = d.Apply(stored, arrived);
                            if (n > 0) { Log.Write("placed " + n + " newly appeared icons"); lastRead = null; return; }
                        }
            }
        }

        bool steady = lastRead != null && Same(items, lastRead);
        lastRead = items;
        if (steady && (lastSavedItems == null || !Same(items, lastSavedItems)))
        {
            Store.Save(DesktopView.Unpark(items));
            lastSavedItems = items;
        }
    }

    static bool Same(Dictionary<string, Pt> a, Dictionary<string, Pt> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var kv in a)
        {
            Pt p;
            if (!b.TryGetValue(kv.Key, out p) || p.X != kv.Value.X || p.Y != kv.Value.Y) return false;
        }
        return true;
    }
}

static class Tray
{
    // "2560x1600" for one screen, "3 screens: 2560x1600 + 3840x2160 + 3840x2160" for more.
    public static string Describe(string fp)
    {
        if (string.IsNullOrEmpty(fp)) return "?";
        var sizes = new List<string>();
        foreach (var part in fp.Split(new[] { " | " }, StringSplitOptions.None))
        {
            var f = part.Split('@');
            if (f.Length < 2) continue;
            var g = f[1].Split(',');
            sizes.Add(g.Length >= 3 ? g[2] : f[1]);
        }
        if (sizes.Count == 1) return "1 screen, " + sizes[0];
        return sizes.Count + " screens: " + string.Join(" + ", sizes.ToArray());
    }

    public static string Ago(DateTime t)
    {
        var d = DateTime.Now - t;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return (int)d.TotalMinutes + " min ago";
        if (d.TotalDays < 1) return (int)d.TotalHours + " h ago";
        return t.ToString("d MMM");
    }

    public static void Open(string path)
    {
        try { System.Diagnostics.Process.Start(path); } catch { }
    }

    static string StartupLink
    {
        get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "DesktopIconKeeper.lnk"); }
    }

    public static bool StartupEnabled() { return File.Exists(StartupLink); }

    public static void SetStartup(bool on)
    {
        try
        {
            if (!on) { File.Delete(StartupLink); Log.Write("removed from startup"); return; }
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            dynamic sh = Activator.CreateInstance(t);
            dynamic lnk = sh.CreateShortcut(StartupLink);
            lnk.TargetPath = Application.ExecutablePath;
            lnk.WorkingDirectory = System.IO.Path.GetDirectoryName(Application.ExecutablePath);
            lnk.Description = "Keeps the same desktop icon layout on every screen setup";
            lnk.Save();
            Log.Write("added to startup");
        }
        catch (Exception e) { Log.Write("startup change failed: " + e.Message); }
    }

    // A 2x2 grid of rounded tiles: blue when active, grey when paused.
    public static Icon MakeIcon(bool active)
    {
        using (var bmp = new Bitmap(32, 32))
        using (var g = Graphics.FromImage(bmp))
        using (var brush = new SolidBrush(active ? Color.FromArgb(0x4C, 0xA3, 0xF5) : Color.FromArgb(0x9A, 0x9A, 0x9A)))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            foreach (var x in new[] { 2, 18 })
                foreach (var y in new[] { 2, 18 })
                    using (var path = Rounded(new Rectangle(x, y, 12, 12), 3)) g.FillPath(brush, path);
            return Icon.FromHandle(bmp.GetHicon());
        }
    }

    static System.Drawing.Drawing2D.GraphicsPath Rounded(Rectangle r, int rad)
    {
        var p = new System.Drawing.Drawing2D.GraphicsPath();
        int d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

// --- Updates from GitHub releases ---------------------------------------------------------
//
// A release carries DesktopIconKeeper.exe and DesktopIconKeeper.exe.sha256 (built by the
// repo's release workflow). Installing: download, check the SHA-256 and the version inside the
// exe, then rename the running exe to .old (Windows allows renaming a running exe), put the new
// one in its place and start it; the new copy deletes the .old file.

static class Updater
{
    public const string RestartEventName = "Local\\DesktopIconKeeper.Restart";
    public static string ReleasesPage { get { return "https://github.com/" + Program.Repo + "/releases"; } }

    public class Release
    {
        public string Tag, Notes, Page, ExeUrl, ShaUrl;
        public Version V;
    }

    public static Version Current { get { return Norm(new Version(Program.Version)); } }

    static Version Norm(Version v) { return new Version(v.Major, v.Minor, Math.Max(v.Build, 0)); }

    public static Version VersionOf(string exe)
    {
        try { return Norm(System.Reflection.AssemblyName.GetAssemblyName(exe).Version); }
        catch { return null; }
    }

    class Client : WebClient
    {
        public Client()
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)12288; } // TLS 1.2 + 1.3
            catch (NotSupportedException) { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; }
            Headers[HttpRequestHeader.UserAgent] = "DesktopIconKeeper/" + Program.Version;
            Encoding = Encoding.UTF8;
        }
        protected override WebRequest GetWebRequest(Uri address)
        {
            var r = base.GetWebRequest(address);
            r.Timeout = 30000;
            return r;
        }
    }

    static string Str(Dictionary<string, object> d, string key)
    {
        object o;
        return d.TryGetValue(key, out o) ? o as string : null;
    }

    // The latest published release, or null if there is none yet. Throws on network trouble.
    public static Release Latest()
    {
        string json;
        using (var wc = new Client())
        {
            wc.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json";
            try { json = wc.DownloadString("https://api.github.com/repos/" + Program.Repo + "/releases/latest"); }
            catch (WebException e)
            {
                var resp = e.Response as HttpWebResponse;
                if (resp != null && resp.StatusCode == HttpStatusCode.NotFound) return null;
                throw;
            }
        }
        var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        var r = new Release { Tag = Str(d, "tag_name"), Notes = Str(d, "body"), Page = Str(d, "html_url") ?? ReleasesPage };
        Version v;
        if (r.Tag != null && Version.TryParse(r.Tag.Trim().TrimStart('v', 'V'), out v)) r.V = Norm(v);
        object assets;
        if (d.TryGetValue("assets", out assets) && assets is System.Collections.IEnumerable)
            foreach (var o in (System.Collections.IEnumerable)assets)
            {
                var a = o as Dictionary<string, object>;
                if (a == null) continue;
                string name = Str(a, "name"), url = Str(a, "browser_download_url");
                if (string.Equals(name, "DesktopIconKeeper.exe", StringComparison.OrdinalIgnoreCase)) r.ExeUrl = url;
                else if (string.Equals(name, "DesktopIconKeeper.exe.sha256", StringComparison.OrdinalIgnoreCase)) r.ShaUrl = url;
            }
        if (r.V == null || r.ExeUrl == null || r.ShaUrl == null)
            throw new InvalidDataException("the latest release (" + r.Tag + ") has no usable download");
        return r;
    }

    // Replaces the exe at our own path with the release. Leaves everything as it was on failure.
    public static void Install(Release r)
    {
        string exe = Application.ExecutablePath, tmp = exe + ".new", old = exe + ".old";
        byte[] data;
        string shaText;
        using (var wc = new Client())
        {
            data = wc.DownloadData(r.ExeUrl);
            shaText = wc.DownloadString(r.ShaUrl);
        }
        var words = shaText.Split(new[] { ' ', '\t', '\r', '\n', '*' }, StringSplitOptions.RemoveEmptyEntries);
        string want = words.Length > 0 ? words[0].ToLowerInvariant() : "", got;
        using (var sha = SHA256.Create()) got = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        if (got != want) throw new InvalidDataException("the download doesn't match its checksum; nothing was changed");

        File.WriteAllBytes(tmp, data);
        Version inside = VersionOf(tmp);
        if (inside == null || inside != r.V)
        {
            TryDelete(tmp);
            throw new InvalidDataException("the downloaded file says version " + (inside == null ? "?" : inside.ToString()) + ", expected " + r.V + "; nothing was changed");
        }
        TryDelete(old);
        if (File.Exists(old)) { TryDelete(tmp); throw new IOException("a leftover " + old + " is still in use; try again in a minute"); }
        File.Move(exe, old);
        try { File.Move(tmp, exe); }
        catch { File.Move(old, exe); TryDelete(tmp); throw; }
        Log.Write("installed v" + r.V + " over v" + Program.Version + " at " + exe);
    }

    // Tells a running copy (tray app) to restart if its exe was replaced.
    public static bool SignalRunning()
    {
        EventWaitHandle h;
        if (!EventWaitHandle.TryOpenExisting(RestartEventName, out h)) return false;
        using (h) h.Set();
        return true;
    }

    // Removes the previous version left by an update (it may take a moment to exit).
    public static void CleanupOld()
    {
        string old = Application.ExecutablePath + ".old";
        for (int i = 0; i < 10 && File.Exists(old); i++)
        {
            TryDelete(old);
            if (File.Exists(old)) Thread.Sleep(500);
        }
    }

    static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }

    // Daily checks are on unless a "no-update-check" file is in the data folder.
    static string OffMarker { get { return System.IO.Path.Combine(Store.Dir, "no-update-check"); } }

    public static bool AutoCheck
    {
        get { return !File.Exists(OffMarker); }
        set
        {
            try
            {
                if (value) File.Delete(OffMarker);
                else { Directory.CreateDirectory(Store.Dir); File.WriteAllText(OffMarker, "Delete this file to check for updates daily again.\r\n"); }
                Log.Write("daily update check " + (value ? "on" : "off"));
            }
            catch { }
        }
    }
}

// --- Screen setup fingerprint -------------------------------------------------------------

static class Screens
{
    // One entry per monitor: model code (from its hardware id), position/size in physical
    // pixels, and scaling. Sorted, so the order Windows enumerates them in doesn't matter.
    public static string Fingerprint()
    {
        var parts = new List<string>();
        Native.MonitorEnumProc cb = delegate(IntPtr h, IntPtr hdc, ref Native.RECT r, IntPtr data)
        {
            var mi = new Native.MONITORINFOEX();
            mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFOEX));
            if (!Native.GetMonitorInfo(h, ref mi)) return true;
            string model = mi.szDevice;
            // A display output can list monitors that are no longer active; use the active one.
            for (uint j = 0; j < 8; j++)
            {
                var dd = new Native.DISPLAY_DEVICE();
                dd.cb = Marshal.SizeOf(typeof(Native.DISPLAY_DEVICE));
                if (!Native.EnumDisplayDevices(mi.szDevice, j, ref dd, 1)) break;
                if ((dd.StateFlags & 1 /* DISPLAY_DEVICE_ACTIVE */) == 0 || string.IsNullOrEmpty(dd.DeviceID)) continue;
                var seg = dd.DeviceID.Split('#'); // \\?\DISPLAY#AUO82ED#4&xxxx&0&UID...#{guid}
                model = seg.Length > 1 ? seg[1] : dd.DeviceID;
                break;
            }
            uint dx, dy;
            int dpi = Native.GetDpiForMonitor(h, 0, out dx, out dy) == 0 ? (int)dx : 0;
            var m = mi.rcMonitor;
            parts.Add(string.Format("{0}@{1},{2},{3}x{4}@{5}", model, m.Left, m.Top, m.Right - m.Left, m.Bottom - m.Top, dpi));
            return true;
        };
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
        GC.KeepAlive(cb);
        parts.Sort(StringComparer.Ordinal);
        return string.Join(" | ", parts.ToArray());
    }

    // Icon coordinates are measured from the top-left of the whole multi-screen area.
    // Origin = where the main screen's work area starts in those coordinates;
    // WorkAreas = every screen's work area (minus taskbar), in the same coordinates.
    public static Pt Origin() { Pt o; WorkAreas(out o); return o; }

    public static List<Native.RECT> WorkAreas(out Pt origin) { Native.RECT m; return WorkAreas(out origin, out m); }

    // Scaling of the main screen (96 = 100%, 192 = 200%).
    public static int MainDpi()
    {
        IntPtr h = Native.MonitorFromPoint(new Native.POINT(), 1 /* MONITOR_DEFAULTTOPRIMARY */);
        uint dx, dy;
        return Native.GetDpiForMonitor(h, 0, out dx, out dy) == 0 ? (int)dx : 96;
    }

    public static List<Native.RECT> WorkAreas(out Pt origin, out Native.RECT main)
    {
        var all = new List<Native.MONITORINFOEX>();
        Native.MonitorEnumProc cb = delegate(IntPtr h, IntPtr hdc, ref Native.RECT r, IntPtr data)
        {
            var mi = new Native.MONITORINFOEX();
            mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFOEX));
            if (Native.GetMonitorInfo(h, ref mi)) all.Add(mi);
            return true;
        };
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
        GC.KeepAlive(cb);
        int left = int.MaxValue, top = int.MaxValue;
        foreach (var mi in all) { left = Math.Min(left, mi.rcMonitor.Left); top = Math.Min(top, mi.rcMonitor.Top); }
        origin = new Pt(0, 0);
        main = new Native.RECT();
        var areas = new List<Native.RECT>();
        foreach (var mi in all)
        {
            var w = mi.rcWork;
            var r = new Native.RECT { Left = w.Left - left, Top = w.Top - top, Right = w.Right - left, Bottom = w.Bottom - top };
            areas.Add(r);
            if ((mi.dwFlags & 1) != 0) { origin = new Pt(r.Left, r.Top); main = r; } // MONITORINFOF_PRIMARY
        }
        return areas;
    }
}

// --- The layout file ----------------------------------------------------------------------
//
// One layout for every screen setup. Positions are grid cells (column, row) counted from the
// top-left of the main screen's work area, so the same arrangement comes back on any screens,
// whatever their resolution or scaling. Negative rows/columns are cells on a screen placed
// above / left of the main one.

struct Pt { public int X, Y; public Pt(int x, int y) { X = x; Y = y; } }

static class Store
{
    // Portable: data lives in "DesktopIconKeeper-data" next to the exe. Exception: the build in
    // this repo (bin\ next to DesktopIconKeeper.cs) keeps using the gitignored ..\local\ folder.
    public static readonly string Dir = DataDir();
    public static string PathName { get { return System.IO.Path.Combine(Dir, "layout.txt"); } }

    static string DataDir()
    {
        string exeDir = System.IO.Path.GetDirectoryName(Application.ExecutablePath);
        string parent = System.IO.Path.GetDirectoryName(exeDir);
        if (parent != null && string.Equals(System.IO.Path.GetFileName(exeDir), "bin", StringComparison.OrdinalIgnoreCase)
            && File.Exists(System.IO.Path.Combine(parent, "DesktopIconKeeper.cs")))
            return System.IO.Path.Combine(parent, "local");
        return System.IO.Path.Combine(exeDir, "DesktopIconKeeper-data");
    }

    public static Dictionary<string, Pt> Load() { return File.Exists(PathName) ? Parse(File.ReadAllLines(PathName, Encoding.UTF8)) : null; }

    // Lines "column<TAB>row<TAB>name"; anything else is ignored. Throws on the old per-setup format.
    public static Dictionary<string, Pt> Parse(string[] lines)
    {
        var d = new Dictionary<string, Pt>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in lines)
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith("[setup] ")) throw new InvalidDataException("this file is from an older version (one layout per screen setup, in pixels); it cannot be imported");
            if (line.StartsWith("#")) continue;
            var f = line.Split(new[] { '\t' }, 3);
            int x, y;
            if (f.Length == 3 && int.TryParse(f[0], out x) && int.TryParse(f[1], out y)) d[f[2]] = new Pt(x, y);
        }
        return d;
    }

    public static string FileOf(string name)
    {
        int i = name.LastIndexOf('\\');
        return i >= 0 ? name.Substring(i + 1) : name;
    }

    // Saves the icons on the desktop now, and keeps remembered positions of icons that are
    // currently missing (OneDrive not synced yet, a file moved away for a while), unless an icon
    // with the same file name is present (that one has taken over, e.g. under a new user path).
    public static void Save(Dictionary<string, Pt> items)
    {
        var merged = new Dictionary<string, Pt>(items, StringComparer.OrdinalIgnoreCase);
        var old = Load();
        if (old != null)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var k in items.Keys) names.Add(FileOf(k));
            foreach (var kv in old)
                if (!merged.ContainsKey(kv.Key) && !names.Contains(FileOf(kv.Key))) merged[kv.Key] = kv.Value;
        }
        Write(PathName, merged, "# saved: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
    }

    public static void Write(string path, Dictionary<string, Pt> layout, string extraHeader)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
        var sb = new StringBuilder();
        sb.Append("# DesktopIconKeeper layout: column<TAB>row<TAB>item, cells counted from the main screen's top-left\r\n");
        if (extraHeader != null) sb.Append(extraHeader).Append("\r\n");
        var keys = new List<string>(layout.Keys);
        keys.Sort(delegate(string a, string b)
        {
            Pt p = layout[a], q = layout[b];
            return p.X != q.X ? p.X.CompareTo(q.X) : p.Y != q.Y ? p.Y.CompareTo(q.Y) : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        });
        foreach (var k in keys) sb.Append(layout[k].X).Append('\t').Append(layout[k].Y).Append('\t').Append(k).Append("\r\n");
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
        if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
    }
}

// --- Export / import: the layout file, to carry to another / a freshly reset PC -----------

static class Transfer
{
    public class Result
    {
        public int Icons, Moved, Waiting, Parked;
        public string Summary()
        {
            var sb = new StringBuilder();
            sb.Append("Imported positions for " + Icons + " icon(s). Moved " + Moved + " now.");
            if (Parked > 0) sb.Append("\n" + Parked + " icon(s) don't fit on these screens; they sit in the nearest free spot and go back to their place on bigger screens.");
            if (Waiting > 0) sb.Append("\n" + Waiting + " icon(s) are not on the desktop yet; they will be put in place as soon as they appear (e.g. when OneDrive finishes syncing).");
            return sb.ToString();
        }
    }

    public static int Export(string file)
    {
        var items = Store.Load() ?? new Dictionary<string, Pt>();
        Store.Write(file, items, "# exported: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + " from " + Environment.MachineName);
        return items.Count;
    }

    // Imported positions win over local ones; then the layout is applied. A local entry is
    // replaced when it has the same full path OR the same file name as an imported one: on
    // another PC the app has usually saved the icons already under that PC's paths, and an exact
    // path match would otherwise beat the imported position (it did, before 1.0.1).
    public static Result Import(string file)
    {
        var imported = Store.Parse(File.ReadAllLines(file, Encoding.UTF8));
        if (imported.Count == 0) throw new InvalidDataException("no icon positions in this file");
        var importedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in imported.Keys) importedFiles.Add(Store.FileOf(k));
        var merged = new Dictionary<string, Pt>(StringComparer.OrdinalIgnoreCase);
        var local = Store.Load();
        if (local != null)
            foreach (var kv in local)
                if (!importedFiles.Contains(Store.FileOf(kv.Key))) merged[kv.Key] = kv.Value;
        foreach (var kv in imported) merged[kv.Key] = kv.Value;
        Store.Write(Store.PathName, merged, "# saved: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " (import)");
        var res = new Result { Icons = imported.Count };
        using (var d = DesktopView.Open())
        {
            if (d == null) throw new InvalidOperationException(DesktopView.LastProblem != null ? "the desktop grid can't be trusted right now (" + DesktopView.LastProblem + "); the layout was saved and is applied once it can" : "desktop not available");
            // Place by the imported entries only: this PC's other icons then count as "not in the
            // layout" and step aside when they stand in an imported cell (the import wins).
            res.Moved = d.Apply(imported);
            res.Waiting = d.CountMissing(imported);
            res.Parked = DesktopView.ParkedCount;
        }
        return res;
    }
}

static class Log
{
    public static string PathName { get { return System.IO.Path.Combine(Store.Dir, "keeper.log"); } }

    public static void Write(string msg)
    {
        try
        {
            Directory.CreateDirectory(Store.Dir);
            string path = PathName;
            var fi = new FileInfo(path);
            if (fi.Exists && fi.Length > 512 * 1024) File.Copy(path, path + ".old", true);
            if (fi.Exists && fi.Length > 512 * 1024) File.Delete(path);
            File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + "\r\n");
        }
        catch { }
    }
}

// --- The desktop's folder view (same interfaces Explorer uses for icon positions) ---------

// --- Explorer's icon grid -----------------------------------------------------------------
//
// Cells must be measured on the grid Explorer really uses, or icons get placed on the wrong
// spots and the layout is saved squashed or stretched. IFolderView.GetSpacing is not reliable
// for that: after a scaling change on the same screen (seen: the laptop panel going 150% ->
// 200%) it kept reporting the old cell size while Explorer laid the icons out on the new, bigger
// grid. So the cell size is checked against the icons themselves: with "Align icons to grid"
// they all sit at the same offset inside their cells. Cell sizes that checked out are remembered
// per scaling (grid.txt in the data folder) and used to predict the right size when GetSpacing
// is off, including scalings not seen yet (cells grow in proportion to the scaling).

static class Grid
{
    public struct Result { public Pt Spacing, Margin; public bool Ok; public string Note; }

    const int Tol = 2;            // px an icon may be off its cell's usual spot
    const double MinAgree = 0.9;  // share of icons that must sit on the grid
    const int MinIcons = 3;       // fewer icons on the main screen can't show a wrong grid

    static Dictionary<int, Pt> learned; // main-screen dpi -> cell size that matched the icons
    static bool dryRun;                 // self-test: learn in memory only
    static string FilePath { get { return System.IO.Path.Combine(Store.Dir, "grid.txt"); } }

    static Dictionary<int, Pt> Learned()
    {
        if (learned != null) return learned;
        learned = new Dictionary<int, Pt>();
        try
        {
            if (File.Exists(FilePath))
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    var f = line.Split('\t');
                    int d, x, y;
                    if (f.Length >= 3 && int.TryParse(f[0], out d) && int.TryParse(f[1], out x) && int.TryParse(f[2], out y) && d > 0 && x >= 16 && y >= 16)
                        learned[d] = new Pt(x, y);
                }
        }
        catch (IOException) { }
        return learned;
    }

    static void Learn(int dpi, Pt s)
    {
        var l = Learned();
        Pt old;
        if (l.TryGetValue(dpi, out old) && old.X == s.X && old.Y == s.Y) return;
        l[dpi] = s;
        if (dryRun) return;
        try
        {
            Directory.CreateDirectory(Store.Dir);
            var sb = new StringBuilder("# DesktopIconKeeper: desktop grid cell size seen per main-screen scaling: dpi<TAB>width<TAB>height (96 dpi = 100%)\r\n");
            var keys = new List<int>(l.Keys); keys.Sort();
            foreach (var k in keys) sb.Append(k).Append('\t').Append(l[k].X).Append('\t').Append(l[k].Y).Append("\r\n");
            File.WriteAllText(FilePath, sb.ToString(), new UTF8Encoding(false));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static string Describe()
    {
        var l = Learned();
        if (l.Count == 0) return "none yet";
        var keys = new List<int>(l.Keys); keys.Sort();
        var parts = new List<string>();
        foreach (var k in keys) parts.Add(k + " dpi: " + l[k].X + "x" + l[k].Y);
        return string.Join(", ", parts.ToArray());
    }

    static int Mod(int a, int b) { int m = a % b; return m < 0 ? m + b : m; }

    // How many of `vals` sit at one common offset (within Tol) modulo `step`, and that offset.
    static int Agree(List<int> vals, int step, out int offset)
    {
        offset = 0;
        int best = -1;
        var res = new List<int>(vals.Count);
        foreach (var v in vals) res.Add(Mod(v, step));
        foreach (var r in res)
        {
            int n = 0;
            foreach (var q in res) { int d = Math.Abs(q - r); if (Math.Min(d, step - d) <= Tol) n++; }
            if (n > best) { best = n; offset = r; }
        }
        return Math.Max(best, 0);
    }

    // Best step within +-3 px of `guess` for one axis; returns the share of icons on it.
    static double Fit(List<int> vals, int guess, out int step, out int offset)
    {
        step = guess; offset = 0;
        int bestN = -1, bestDist = int.MaxValue;
        for (int s = Math.Max(16, guess - 3); s <= guess + 3; s++)
        {
            int off, n = Agree(vals, s, out off);
            int dist = Math.Abs(s - guess);
            if (n > bestN || (n == bestN && dist < bestDist)) { bestN = n; bestDist = dist; step = s; offset = off; }
        }
        return vals.Count == 0 ? 1 : (double)bestN / vals.Count;
    }

    public static Result Pick(List<Native.POINT> icons, Pt origin, Pt reported, int dpi)
    {
        var xs = new List<int>(); var ys = new List<int>();
        foreach (var p in icons) { xs.Add(p.X - origin.X); ys.Add(p.Y - origin.Y); }

        // Candidates, most trusted first: the size seen at this scaling, the size seen at another
        // scaling scaled to this one, then what Explorer reports. When several fit (icons that all
        // sit on every other column fit a doubled cell too), the first one wins.
        var cands = new List<KeyValuePair<string, Pt>>();
        var l = Learned();
        Pt same;
        if (l.TryGetValue(dpi, out same)) cands.Add(new KeyValuePair<string, Pt>("seen before at " + dpi + " dpi", same));
        var others = new List<int>(l.Keys);
        others.Sort(delegate(int a, int b) { return Math.Abs(a - dpi).CompareTo(Math.Abs(b - dpi)); });
        foreach (var d in others)
            if (d != dpi)
                cands.Add(new KeyValuePair<string, Pt>("scaled from " + d + " dpi", new Pt((int)Math.Round(l[d].X * (double)dpi / d), (int)Math.Round(l[d].Y * (double)dpi / d))));
        cands.Add(new KeyValuePair<string, Pt>("reported by Explorer", reported));

        var r = new Result();
        if (icons.Count < MinIcons)
        {
            // Nothing to check against: Explorer's word, or what was seen at this scaling.
            r.Spacing = l.ContainsKey(dpi) ? same : reported;
            r.Margin = new Pt(r.Spacing.X / 10, 2);
            if (icons.Count > 0) { int ox, oy; Agree(xs, r.Spacing.X, out ox); Agree(ys, r.Spacing.Y, out oy); r.Margin = new Pt(ox, oy); }
            r.Ok = true;
            r.Note = "cells " + r.Spacing.X + "x" + r.Spacing.Y + " at " + dpi + " dpi (too few icons on the main screen to check)";
            Normalize(ref r);
            return r;
        }

        double bestScore = -1; string bestWhy = null;
        foreach (var c in cands)
        {
            int sx, sy, ox, oy;
            double fx = Fit(xs, c.Value.X, out sx, out ox), fy = Fit(ys, c.Value.Y, out sy, out oy);
            double score = Math.Min(fx, fy);
            if (score >= MinAgree) { r.Spacing = new Pt(sx, sy); r.Margin = new Pt(ox, oy); r.Ok = true; bestWhy = c.Key; break; }
            if (score > bestScore) { bestScore = score; r.Spacing = new Pt(sx, sy); r.Margin = new Pt(ox, oy); bestWhy = c.Key; }
        }
        if (r.Ok)
        {
            Learn(dpi, r.Spacing);
            r.Note = "cells " + r.Spacing.X + "x" + r.Spacing.Y + " at " + dpi + " dpi (" + bestWhy
                + (reported.X == r.Spacing.X && reported.Y == r.Spacing.Y ? "" : "; Explorer reports " + reported.X + "x" + reported.Y) + ")";
        }
        else
            r.Note = "icons don't sit on any known grid at " + dpi + " dpi (Explorer reports cells of " + reported.X + "x" + reported.Y
                + ", best fit " + (int)(bestScore * 100) + "% of " + icons.Count + " icons); waiting";
        Normalize(ref r);
        return r;
    }

    static void Normalize(ref Result r)
    {
        if (r.Margin.X > r.Spacing.X / 2) r.Margin.X -= r.Spacing.X; // keep rounding stable for icons wider than half a cell
        if (r.Margin.Y > r.Spacing.Y / 2) r.Margin.Y -= r.Spacing.Y;
    }

    // --selftest: synthetic desktops at several scalings, with Explorer reporting a stale size.
    public static int SelfTest()
    {
        int fails = 0;
        // Cells of the user's layout: every other column, rows 1..5.
        var cells = new List<Pt>();
        foreach (int c in new[] { 0, 2, 4, 6, 8, 10, 12, 14 }) foreach (int row in new[] { 1, 2, 3 }) cells.Add(new Pt(c, row));
        cells.Add(new Pt(0, 0)); cells.Add(new Pt(2, 4)); cells.Add(new Pt(12, 5));
        Func<int, Pt> cellAt = d => new Pt((int)Math.Round(76.7 * d / 96), (int)Math.Round(98.0 * d / 96)); // Explorer's real cell size
        Func<Pt, int, List<Native.POINT>> place = (s, d) =>
        {
            var l = new List<Native.POINT>();
            foreach (var c in cells) l.Add(new Native.POINT { X = 21 * d / 144 + c.X * s.X, Y = 1 + c.Y * s.Y });
            return l;
        };
        learned = new Dictionary<int, Pt>(); // in memory only
        dryRun = true;
        Action<string, bool> check = (what, ok) => { Console.WriteLine((ok ? "ok    " : "FAIL  ") + what); if (!ok) fails++; };
        try
        {
            // 1. fresh start at 150%, Explorer right -> learned
            var s144 = cellAt(144);
            var r = Pick(place(s144, 144), new Pt(0, 0), s144, 144);
            check("150%, Explorer right: " + r.Note, r.Ok && r.Spacing.X == s144.X && r.Spacing.Y == s144.Y);
            // 2. switch to 200%, Explorer still reports the 150% size (the bug seen on the laptop)
            var s192 = cellAt(192);
            r = Pick(place(s192, 192), new Pt(0, 0), s144, 192);
            check("200%, Explorer stale at 150%: " + r.Note, r.Ok && r.Spacing.X == s192.X && r.Spacing.Y == s192.Y);
            // 3. 100%, Explorer stale; 100% is exactly half of 200% (every-other-column icons also fit a doubled cell)
            var s96 = cellAt(96);
            r = Pick(place(s96, 96), new Pt(0, 0), s192, 96);
            check("100%, Explorer stale at 200%: " + r.Note, r.Ok && r.Spacing.X == s96.X && r.Spacing.Y == s96.Y);
            // 4. back to 200%, Explorer stale at 100% (a doubled cell): must not halve the layout
            r = Pick(place(s192, 192), new Pt(0, 0), s96, 192);
            check("200%, Explorer stale at 100%: " + r.Note, r.Ok && r.Spacing.X == s192.X && r.Spacing.Y == s192.Y);
            // 5. 125%, never seen, Explorer stale at 200%: predicted by scaling
            var s120 = cellAt(120);
            r = Pick(place(s120, 120), new Pt(0, 0), s192, 120);
            check("125% (new), Explorer stale: " + r.Note, r.Ok && r.Spacing.X == s120.X && r.Spacing.Y == s120.Y);
            // 6. icons mid-way (not on any grid): refuse
            var mess = place(s192, 192); for (int i = 0; i < mess.Count; i += 2) mess[i] = new Native.POINT { X = mess[i].X + 37, Y = mess[i].Y + 51 };
            r = Pick(mess, new Pt(0, 0), s192, 192);
            check("icons off the grid: " + r.Note, !r.Ok);
            // 7. cells read back match the layout at every scaling
            foreach (int d in new[] { 96, 120, 144, 168, 192, 240, 288 })
            {
                var s = cellAt(d);
                r = Pick(place(s, d), new Pt(0, 0), s144, d);
                bool same = r.Ok;
                var pts = place(s, d);
                for (int i = 0; i < pts.Count && same; i++)
                {
                    int cx = (int)Math.Floor((pts[i].X - r.Margin.X + r.Spacing.X / 2.0) / r.Spacing.X), cy = (int)Math.Floor((pts[i].Y - r.Margin.Y + r.Spacing.Y / 2.0) / r.Spacing.Y);
                    same = cx == cells[i].X && cy == cells[i].Y;
                }
                check(d + " dpi round trip, Explorer stale at 150%: " + r.Note, same);
            }
        }
        finally
        {
            learned = null; // reload the real file next time; the test never wrote it
            dryRun = false;
        }
        Console.WriteLine(fails == 0 ? "all passed" : fails + " failed");
        return fails == 0 ? 0 : 1;
    }
}

sealed class DesktopView : IDisposable
{
    IFolderView view;
    IShellFolder folder;

    // Grid: cell size, main-screen origin, and where an icon sits inside its cell (Explorer's margin).
    public Pt Spacing;
    Pt origin, margin;
    List<Native.RECT> areas;

    // Icons that had to be put in a free spot because their cell is off these screens:
    // desktop name -> (cell where it was put, cell it belongs in). See Unpark.
    static readonly Dictionary<string, Pt[]> parked = new Dictionary<string, Pt[]>(StringComparer.OrdinalIgnoreCase);
    public static int ParkedCount { get { return parked.Count; } }
    public static string ParkedNote() { return parked.Count == 0 ? "" : " (" + parked.Count + " don't fit, put in free spots)"; }

    // Before saving: an icon still in the spot it was parked in keeps the cell it belongs in, so a
    // small screen doesn't overwrite the layout. One the user moved is no longer parked.
    public static Dictionary<string, Pt> Unpark(Dictionary<string, Pt> cells)
    {
        var r = new Dictionary<string, Pt>(cells, StringComparer.OrdinalIgnoreCase);
        foreach (var name in new List<string>(parked.Keys))
        {
            Pt now;
            var v = parked[name];
            if (cells.TryGetValue(name, out now) && now.X == v[0].X && now.Y == v[0].Y) r[name] = v[1];
            else parked.Remove(name);
        }
        return r;
    }

    static int FloorDiv(int a, int b) { return a >= 0 ? a / b : -((-a + b - 1) / b); }
    static int Mod(int a, int b) { int m = a % b; return m < 0 ? m + b : m; }

    Pt ToCell(Native.POINT p)
    {
        return new Pt(FloorDiv(p.X - origin.X - margin.X + Spacing.X / 2, Spacing.X), FloorDiv(p.Y - origin.Y - margin.Y + Spacing.Y / 2, Spacing.Y));
    }

    Native.POINT ToPixel(Pt c)
    {
        return new Native.POINT { X = origin.X + margin.X + c.X * Spacing.X, Y = origin.Y + margin.Y + c.Y * Spacing.Y };
    }

    // The whole cell lies on one screen's work area.
    bool Fits(Pt c)
    {
        int x = origin.X + c.X * Spacing.X, y = origin.Y + c.Y * Spacing.Y;
        foreach (var a in areas)
            if (x >= a.Left && y >= a.Top && x + Spacing.X <= a.Right && y + Spacing.Y <= a.Bottom) return true;
        return false;
    }

    // The cell size comes from Grid.Pick: GetSpacing, checked against where the icons really sit.
    public bool GridOk;
    public string GridNote;

    void InitGrid(Dictionary<string, IntPtr> pidls)
    {
        Native.POINT sp;
        if (view.GetSpacing(out sp) != 0 || sp.X < 16 || sp.Y < 16) { sp.X = 100; sp.Y = 100; }
        Native.RECT main;
        areas = Screens.WorkAreas(out origin, out main);
        var onMain = new List<Native.POINT>();
        foreach (var p in pidls.Values)
        {
            Native.POINT q;
            if (view.GetItemPosition(p, out q) != 0) continue;
            if (q.X >= main.Left && q.X < main.Right && q.Y >= main.Top && q.Y < main.Bottom) onMain.Add(q);
        }
        var g = Grid.Pick(onMain, origin, new Pt(sp.X, sp.Y), Screens.MainDpi());
        Spacing = g.Spacing;
        margin = g.Margin;
        GridOk = g.Ok;
        GridNote = g.Note;
    }

    // Null when Explorer's desktop isn't available, or when its grid can't be trusted right now
    // (callers then wait and try again, so nothing is placed or saved on a wrong grid).
    public static string LastProblem;
    static string loggedProblem;

    public static DesktopView Open() { return Open(false); }

    public static DesktopView Open(bool evenIfGridUnsure)
    {
        var d = OpenView();
        if (d == null || d.GridOk || evenIfGridUnsure)
        {
            if (d != null && d.GridOk && loggedProblem != null) { Log.Write("grid OK again: " + d.GridNote); loggedProblem = null; }
            LastProblem = null;
            return d;
        }
        LastProblem = d.GridNote;
        if (loggedProblem != d.GridNote) { Log.Write("not placing or saving: " + d.GridNote); loggedProblem = d.GridNote; }
        d.Dispose();
        return null;
    }

    static DesktopView OpenView()
    {
        object sw = null, disp = null, shellView = null, fld = null;
        try
        {
            sw = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39")));
            object loc = 0 /* CSIDL_DESKTOP */, root = null;
            int hwnd;
            if (((IShellWindows)sw).FindWindowSW(ref loc, ref root, 8 /* SWC_DESKTOP */, out hwnd, 1 /* SWFO_NEEDDISPATCH */, out disp) != 0 || disp == null)
                return null;
            Guid sid = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837"); // SID_STopLevelBrowser
            Guid iid = typeof(IShellBrowser).GUID;
            IntPtr pBrowser;
            if (((IOleServiceProvider)disp).QueryService(ref sid, ref iid, out pBrowser) != 0) return null;
            var browser = (IShellBrowser)Marshal.GetObjectForIUnknown(pBrowser);
            Marshal.Release(pBrowser);
            int hr = browser.QueryActiveShellView(out shellView);
            Marshal.ReleaseComObject(browser);
            if (hr != 0 || shellView == null) return null;
            var fv = (IFolderView)shellView;
            Guid iidFolder = typeof(IShellFolder).GUID;
            if (fv.GetFolder(ref iidFolder, out fld) != 0) return null;
            var r = new DesktopView { view = fv, folder = (IShellFolder)fld };
            shellView = null; fld = null; // owned by r now
            var pidls = r.Pidls();
            try { r.InitGrid(pidls); } finally { Free(pidls); }
            return r;
        }
        catch (COMException) { return null; }
        catch (InvalidCastException) { return null; }
        finally
        {
            if (fld != null) Marshal.ReleaseComObject(fld);
            if (shellView != null) Marshal.ReleaseComObject(shellView);
            if (disp != null) Marshal.ReleaseComObject(disp);
            if (sw != null) Marshal.ReleaseComObject(sw);
        }
    }

    // Diagnostics: what Explorer reports about its grid and where the icons sit in raw pixels.
    public static int Probe()
    {
        Console.WriteLine("setup:   " + Screens.Fingerprint());
        using (var d = Open(true))
        {
            if (d == null) { Console.WriteLine("desktop view not available"); return 1; }
            Console.WriteLine("dpi:     main screen " + Screens.MainDpi() + "; learned cells " + Grid.Describe());
            Console.WriteLine("check:   " + (d.GridOk ? "OK" : "NOT OK") + " - " + d.GridNote);
            Native.POINT sp, dsp;
            int h1 = d.view.GetSpacing(out sp), h2 = d.view.GetDefaultSpacing(out dsp);
            Console.WriteLine("spacing: GetSpacing " + sp.X + "x" + sp.Y + " (hr " + h1 + "), GetDefaultSpacing " + dsp.X + "x" + dsp.Y + " (hr " + h2 + ")");
            Console.WriteLine("grid:    used " + d.Spacing.X + "x" + d.Spacing.Y + ", origin " + d.origin.X + "," + d.origin.Y + ", margin " + d.margin.X + "," + d.margin.Y);
            var pidls = d.Pidls();
            try
            {
                foreach (var kv in pidls)
                {
                    Native.POINT q;
                    if (d.view.GetItemPosition(kv.Value, out q) != 0) continue;
                    Pt c = d.ToCell(q);
                    Console.WriteLine(string.Format("  px {0,5},{1,5}  cell {2,3},{3,3}  {4}", q.X, q.Y, c.X, c.Y, Path.GetFileName(kv.Key)));
                }
            }
            finally { Free(pidls); }
        }
        return 0;
    }

    public bool AutoArrange { get { return view.GetAutoArrange() == 0; } }

    // name -> pidl for every icon currently on the desktop. Caller frees the pidls.
    Dictionary<string, IntPtr> Pidls()
    {
        var d = new Dictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);
        int count;
        if (view.ItemCount(2 /* SVGIO_ALLVIEW */, out count) != 0) return d;
        IntPtr strret = Marshal.AllocCoTaskMem(1024);
        try
        {
            for (int i = 0; i < count; i++)
            {
                IntPtr pidl;
                if (view.Item(i, out pidl) != 0 || pidl == IntPtr.Zero) continue;
                string name = null;
                for (int b = 0; b < 1024; b++) Marshal.WriteByte(strret, b, 0);
                if (folder.GetDisplayNameOf(pidl, 0x8000 /* SHGDN_FORPARSING */, strret) == 0)
                {
                    var sb = new StringBuilder(1024);
                    if (Native.StrRetToBuf(strret, pidl, sb, (uint)sb.Capacity) == 0) name = sb.ToString();
                }
                if (string.IsNullOrEmpty(name) || d.ContainsKey(name)) Marshal.FreeCoTaskMem(pidl);
                else d[name] = pidl;
            }
        }
        finally { Marshal.FreeCoTaskMem(strret); }
        return d;
    }

    static void Free(Dictionary<string, IntPtr> pidls) { foreach (var p in pidls.Values) Marshal.FreeCoTaskMem(p); }

    public Dictionary<string, Pt> Read()
    {
        var result = new Dictionary<string, Pt>(StringComparer.OrdinalIgnoreCase);
        var pidls = Pidls();
        try
        {
            foreach (var kv in pidls)
            {
                Native.POINT p;
                if (view.GetItemPosition(kv.Value, out p) == 0) result[kv.Key] = ToCell(p);
            }
        }
        finally { Free(pidls); }
        return result;
    }

    // Pairs desktop icons with layout entries: by full path first, then, for what is left, by
    // file name when that name is unique among the leftovers (a reset PC, another user folder).
    static Dictionary<string, Pt> Match(ICollection<string> onDesktop, Dictionary<string, Pt> layout)
    {
        var r = new Dictionary<string, Pt>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in onDesktop)
        {
            Pt p;
            if (layout.TryGetValue(name, out p)) { r[name] = p; used.Add(name); }
        }
        var byFile = new Dictionary<string, Pt>(StringComparer.OrdinalIgnoreCase);
        var dup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in layout)
        {
            if (used.Contains(kv.Key)) continue;
            string f = Store.FileOf(kv.Key);
            if (byFile.ContainsKey(f)) dup.Add(f); else byFile[f] = kv.Value;
        }
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in onDesktop)
        {
            if (r.ContainsKey(name)) continue;
            string f = Store.FileOf(name);
            Pt p;
            if (dup.Contains(f) || taken.Contains(f) || !byFile.TryGetValue(f, out p)) continue;
            r[name] = p;
            taken.Add(f);
        }
        return r;
    }

    // How many layout entries have no icon on the desktop yet, neither by path nor by file name.
    public int CountMissing(Dictionary<string, Pt> layout)
    {
        var pidls = Pidls();
        try
        {
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var k in pidls.Keys) files.Add(Store.FileOf(k));
            int n = 0;
            foreach (var k in layout.Keys) if (!pidls.ContainsKey(k) && !files.Contains(Store.FileOf(k))) n++;
            return n;
        }
        finally { Free(pidls); }
    }

    static long Key(Pt c) { return ((long)c.X << 32) | (uint)c.Y; }

    // The free cell (on screen, not in `taken`) nearest to `want`; false if the screens are full.
    bool NearestFree(Pt want, HashSet<long> taken, out Pt best)
    {
        best = want;
        long bestD = long.MaxValue;
        for (int r = 0; r < 200 && bestD == long.MaxValue; r++)        // rings around the wanted cell
            for (int dx = -r; dx <= r; dx++)
                for (int dy = -r; dy <= r; dy++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                    var c = new Pt(want.X + dx, want.Y + dy);
                    if (!Fits(c) || taken.Contains(Key(c))) continue;
                    long dd = (long)dx * dx + (long)dy * dy;
                    if (dd < bestD) { bestD = dd; best = c; }
                }
        return bestD != long.MaxValue;
    }

    // Moves icons that have a cell in the layout and are elsewhere; returns how many moved.
    // With `only`, just those icons (by their current name) are considered. Collisions are
    // resolved here rather than left to Explorer (which shoves icons around unpredictably):
    // - a cell off these screens -> nearest free cell that fits (the icon is "parked");
    // - a cell held by an icon that is not in the layout -> that icon steps aside to the nearest free cell;
    // - a cell already claimed by another icon of the layout, or held by one that is not being
    //   moved -> nearest free cell (not parked: the layout itself had the conflict).
    public int Apply(Dictionary<string, Pt> layout, ICollection<string> only = null)
    {
        var pidls = Pidls();
        try
        {
            var wanted = Match(pidls.Keys, layout);
            var onlySet = only == null ? null : new HashSet<string>(only, StringComparer.OrdinalIgnoreCase);
            if (onlySet == null) parked.Clear();
            var moving = new List<string>();
            foreach (var kv in pidls)
                if ((onlySet == null || onlySet.Contains(kv.Key)) && wanted.ContainsKey(kv.Key)) moving.Add(kv.Key);
            var movingSet = new HashSet<string>(moving, StringComparer.OrdinalIgnoreCase);

            // Icons staying put: those of the layout hold their cell; the others may step aside.
            var taken = new HashSet<long>();
            var strays = new Dictionary<long, List<string>>(); // cell -> icons not in the layout
            var strayCell = new Dictionary<string, Pt>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in pidls)
            {
                if (movingSet.Contains(kv.Key)) continue;
                Native.POINT q;
                if (view.GetItemPosition(kv.Value, out q) != 0) continue;
                Pt c = ToCell(q);
                if (wanted.ContainsKey(kv.Key)) { taken.Add(Key(c)); continue; }
                List<string> l;
                if (!strays.TryGetValue(Key(c), out l)) strays[Key(c)] = l = new List<string>();
                l.Add(kv.Key);
                strayCell[kv.Key] = c;
            }

            var target = new Dictionary<string, Pt>(StringComparer.OrdinalIgnoreCase);
            var homeless = new List<string>(); // cell off these screens
            var bumped = new List<string>();   // cell claimed by another layout icon
            var evicted = new List<string>();  // strays standing in a wanted cell
            foreach (var name in moving)
            {
                Pt c = wanted[name];
                if (!Fits(c)) { homeless.Add(name); continue; }
                if (taken.Contains(Key(c))) { bumped.Add(name); continue; }
                target[name] = c;
                taken.Add(Key(c));
                List<string> l;
                if (strays.TryGetValue(Key(c), out l)) { evicted.AddRange(l); strays.Remove(Key(c)); }
            }
            foreach (var cell in strays.Keys) taken.Add(cell); // strays not in the way keep their cell

            foreach (var name in homeless)
            {
                Pt best;
                if (!NearestFree(wanted[name], taken, out best)) continue; // screens are full
                target[name] = best; taken.Add(Key(best));
                parked[name] = new[] { best, wanted[name] };
            }
            foreach (var name in bumped)
            {
                Pt best;
                if (!NearestFree(wanted[name], taken, out best)) continue;
                target[name] = best; taken.Add(Key(best));
            }
            foreach (var name in evicted)
            {
                Pt best;
                if (!NearestFree(strayCell[name], taken, out best)) continue;
                target[name] = best; taken.Add(Key(best));
            }
            if (bumped.Count + evicted.Count > 0)
                Log.Write("collisions: " + evicted.Count + " icon(s) not in the layout stepped aside, " + bumped.Count + " wanted an already taken cell");

            var ids = new List<IntPtr>();
            var pts = new List<Native.POINT>();
            foreach (var kv in target)
            {
                var want = ToPixel(kv.Value);
                Native.POINT now;
                if (view.GetItemPosition(pidls[kv.Key], out now) == 0 && ToCell(now).X == kv.Value.X && ToCell(now).Y == kv.Value.Y) continue;
                ids.Add(pidls[kv.Key]);
                pts.Add(want);
            }
            if (ids.Count == 0) return 0;
            int hr = view.SelectAndPositionItems((uint)ids.Count, ids.ToArray(), pts.ToArray(), 0x80 /* SVSI_POSITIONITEM */);
            if (hr != 0) Log.Write("SelectAndPositionItems failed: 0x" + hr.ToString("X8"));
            return hr == 0 ? ids.Count : 0;
        }
        finally { Free(pidls); }
    }

    public void Dispose()
    {
        if (folder != null) { Marshal.ReleaseComObject(folder); folder = null; }
        if (view != null) { Marshal.ReleaseComObject(view); view = null; }
    }
}

// --- COM interfaces (vtable order matters; unused slots are placeholders) -----------------

[ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
interface IShellWindows
{
    void _get_Count(); void _Item(); void _NewEnum(); void _Register(); void _RegisterPending();
    void _Revoke(); void _OnNavigate(); void _OnActivated();
    [PreserveSig] int FindWindowSW(ref object pvarLoc, ref object pvarLocRoot, int swClass, out int phwnd, int swfwOptions,
        [MarshalAs(UnmanagedType.IDispatch)] out object ppdispOut);
}

[ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IOleServiceProvider
{
    [PreserveSig] int QueryService(ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
}

[ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IShellBrowser
{
    void _GetWindow(); void _ContextSensitiveHelp(); void _InsertMenusSB(); void _SetMenuSB(); void _RemoveMenusSB();
    void _SetStatusTextSB(); void _EnableModelessSB(); void _TranslateAcceleratorSB(); void _BrowseObject();
    void _GetViewStateStream(); void _GetControlWindow(); void _SendControlMsg();
    [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.IUnknown)] out object ppshv);
}

[ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IFolderView
{
    void _GetCurrentViewMode(); void _SetCurrentViewMode();
    [PreserveSig] int GetFolder(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    [PreserveSig] int Item(int iItemIndex, out IntPtr ppidl);
    [PreserveSig] int ItemCount(uint uFlags, out int pcItems);
    void _Items(); void _GetSelectionMarkedItem(); void _GetFocusedItem();
    [PreserveSig] int GetItemPosition(IntPtr pidl, out Native.POINT ppt);
    [PreserveSig] int GetSpacing(out Native.POINT ppt);
    [PreserveSig] int GetDefaultSpacing(out Native.POINT ppt);
    [PreserveSig] int GetAutoArrange();
    void _SelectItem();
    [PreserveSig] int SelectAndPositionItems(uint cidl,
        [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] apidl,
        [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] Native.POINT[] apt, uint dwFlags);
}

[ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IShellFolder
{
    void _ParseDisplayName(); void _EnumObjects(); void _BindToObject(); void _BindToStorage(); void _CompareIDs();
    void _CreateViewObject(); void _GetAttributesOf(); void _GetUIObjectOf();
    [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint uFlags, IntPtr pName);
}

static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MONITORINFOEX
    {
        public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")] public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX mi);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplayDevicesW")] public static extern bool EnumDisplayDevices(string device, uint devNum, ref DISPLAY_DEVICE dd, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
    [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr hMonitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, EntryPoint = "StrRetToBufW")] public static extern int StrRetToBuf(IntPtr pstr, IntPtr pidl, StringBuilder buf, uint cch);
    [DllImport("kernel32.dll")] public static extern bool AttachConsole(int pid);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);

    public static void TrySetDpiAware()
    {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { } // PER_MONITOR_AWARE_V2
    }
}

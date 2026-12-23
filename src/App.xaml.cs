using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Backstage.Core;
using Backstage.Native;
using Backstage.UI;
using Forms = System.Windows.Forms;

namespace Backstage;

public partial class App : Application
{
    readonly string[] args;
    MainWindow? window;
    Forms.NotifyIcon? tray;
    Forms.ToolStripMenuItem? toggle;
    Hotkey? hotkey;

    public Store Store { get; private set; } = null!;
    public Engine Engine { get; private set; } = null!;
    public bool HotkeyWorks { get; private set; }

    public App() : this([]) { }
    public App(string[] args) => this.args = args;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Store = new Store(DataFolder());
        Log.File = Path.Combine(Store.Folder, "problems.log");
        DispatcherUnhandledException += (_, x) => { Log.Write(x.Exception); x.Handled = true; };
        TaskScheduler.UnobservedTaskException += (_, x) => { Log.Write(x.Exception); x.SetObserved(); };

        Engine = new Engine(Store, new RealDesktop(a => Dispatcher.Invoke(a)), new Spotter(), new Tv());
        BuildTray();
        hotkey = new Hotkey(() => Toggle());
        SetHotkey(Store.Config.Settings.Hotkey);
        Startup_.Refresh();
        foreach (var old in Directory.GetFiles(AppContext.BaseDirectory, "Backstage.old*.exe")) // left behind by updates made while it was open
            try { File.Delete(old); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }

        Engine.Started += _ => Dispatcher.BeginInvoke(() =>
        {
            StartWatchdog();
            window?.Close(); // nothing of Backstage's own should be drawing during the game
        });
        Engine.Changed += () => Dispatcher.BeginInvoke(UpdateTray);
        Engine.OfferChanged += () => Dispatcher.BeginInvoke(ShowOffer);
        Engine.Finished += h => Dispatcher.BeginInvoke(() => WelcomeBack(h));
        SessionEnding += (_, _) => Engine.ShutdownRestore();
        _ = Program.Listen(m => Dispatcher.BeginInvoke(() => OnMessage(m)));

        var recovering = Store.HasSession;
        if (!args.Contains("--tray") && !args.Contains("--play")) ShowWindow();
        if (recovering && await Engine.RecoverAsync())
            tray?.ShowBalloonTip(6000, "Everything is back", "Your last game session was interrupted, so Backstage put your screens and apps back.", Forms.ToolTipIcon.None);
        Engine.Watch();
        _ = Task.Run(WatchPads);
        _ = WatchUpdates();
        if (args is ["--play", var id]) OnMessage("play:" + id);
    }

    /// <summary>Settings live beside the program. If that folder is read-only they go to the user's profile.</summary>
    static string DataFolder()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "data");
        try
        {
            Directory.CreateDirectory(beside);
            var probe = Path.Combine(beside, ".write");
            File.WriteAllText(probe, ""); File.Delete(probe);
            return beside;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Backstage");
        }
    }

    void OnMessage(string m)
    {
        if (m == "show") { ShowWindow(); return; }
        if (m.StartsWith("play:") && Store.Config.Games.FirstOrDefault(g => g.Id == m[5..]) is { } game) _ = Engine.StartAsync(game, launch: true);
    }

    public void ShowWindow()
    {
        if (window == null)
        {
            window = new MainWindow(this);
            window.Closed += (_, _) => { window = null; GC.Collect(2, GCCollectionMode.Aggressive); };
            window.Show();
        }
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    volatile string padButtons = "";
    volatile bool quitting;

    /// <summary>Holding the two middle buttons answers a question, or brings one up if there isn't one.</summary>
    async Task WatchPads()
    {
        var hold = new PadHold();
        using var pads = new Pads();
        while (!quitting)
        {
            if (!Store.Config.Settings.UsePad) { pads.Release(); padButtons = ""; await Task.Delay(3000); continue; }
            try
            {
                var held = pads.Look();
                padButtons = pads.Buttons;
                var act = hold.Update(held, Engine.Offer != null, DateTime.UtcNow);
                if (act == PadAction.Yes && Engine.Offer is { } offer) _ = Engine.AnswerAsync(offer, Reply.Yes);
                else if (act == PadAction.Ask) Engine.AskByHand();
            }
            catch (Exception e) { Log.Write(e); await Task.Delay(10_000); }
            await Task.Delay(pads.Any ? 100 : 3000);
        }
    }

    async Task WatchUpdates()
    {
        while (!quitting)
        {
            if (Engine.Phase == Phase.Idle && Updates.Due(Store.Config.Settings, DateTime.Now)) await CheckForUpdatesAsync();
            await Task.Delay(TimeSpan.FromMinutes(30));
        }
    }

    /// <summary>False if GitHub couldn't be reached.</summary>
    public async Task<bool> CheckForUpdatesAsync()
    {
        if (await Updates.LatestAsync() is not { } latest) return false;
        var s = Store.Config.Settings;
        s.LastUpdateCheck = DateTime.Now; s.LatestVersion = latest;
        if (Updates.IsNewer(latest) && s.ToldVersion != latest)
        {
            s.ToldVersion = latest;
            if (window == null) tray?.ShowBalloonTip(6000, $"Backstage {latest} is available", "Open Backstage to see what's new.", Forms.ToolTipIcon.None);
        }
        Store.Save();
        window?.ViewModel.RaiseAll();
        return true;
    }

    Popup? popup;

    void ShowOffer()
    {
        popup?.Close(); popup = null;
        if (Engine.Offer is not { } offer) return;
        popup = new Popup(offer, Engine, HotkeyWorks ? Store.Config.Settings.Hotkey : "", padButtons);
        popup.Answered += r => _ = Engine.AnswerAsync(offer, r);
        popup.Appear();
    }

    /// <summary>The shortcut and the tray menu. While a question is on screen, they answer it with yes.</summary>
    public void Toggle()
    {
        if (Engine.Offer is { } offer) { _ = Engine.AnswerAsync(offer, Reply.Yes); return; }
        if (Engine.Phase == Phase.Idle) _ = Engine.StartAsync(null, launch: false);
        else if (Engine.Phase == Phase.Playing) _ = Engine.EndAsync();
    }

    void StartWatchdog()
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        foreach (var a in new[] { "--watchdog", Environment.ProcessId.ToString(), Store.Folder }) info.ArgumentList.Add(a);
        // Exits by itself a moment after Backstage does. One per run is enough.
        if (watchdog is { HasExited: false }) return;
        watchdog = Process.Start(info);
    }
    Process? watchdog;

    public bool SetHotkey(string combo) => HotkeyWorks = hotkey!.Register(combo);

    void BuildTray()
    {
        var menu = new Forms.ContextMenuStrip { ShowImageMargin = false };
        menu.Items.Add("Open Backstage", null, (_, _) => ShowWindow());
        toggle = new Forms.ToolStripMenuItem("Start game mode", null, (_, _) => Toggle());
        menu.Items.Add(toggle);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, async (_, _) => await QuitAsync());
        using var icon = GetResourceStream(new Uri("/Backstage;component/Assets/backstage.ico", UriKind.Relative))!.Stream;
        tray = new Forms.NotifyIcon { Icon = new System.Drawing.Icon(icon, Forms.SystemInformation.SmallIconSize), Text = "Backstage", ContextMenuStrip = menu, Visible = true };
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowWindow(); };
    }

    void UpdateTray()
    {
        toggle!.Text = Engine.Phase == Phase.Idle ? "Start game mode" : "End game mode";
        toggle.Enabled = Engine.Phase is Phase.Idle or Phase.Playing;
        tray!.Text = Engine.Phase == Phase.Idle ? "Backstage" : "Backstage: game mode is on";
    }

    void WelcomeBack(HistoryEntry h)
    {
        if (!Store.Config.Settings.Notify) return;
        var game = h.GameName == "" ? "Game mode ended" : $"{h.GameName}, {Text.Duration(h.Minutes)}";
        var lines = new List<string> { h.Apps == 0 ? "Everything is back to normal." : $"{Text.Count(h.Apps, "app")} back, {Text.Bytes(h.FreedBytes)} was freed while you played." };
        lines.AddRange(h.Notes.Take(2));
        tray?.ShowBalloonTip(6000, game, string.Join("\n", lines), Forms.ToolTipIcon.None);
    }

    /// <summary>Quitting mid-game puts everything back first.</summary>
    public async Task QuitAsync()
    {
        if (Engine.Phase != Phase.Idle) await Engine.EndAsync();
        Engine.StopWatching(); quitting = true;
        tray!.Visible = false; tray.Dispose();
        hotkey?.Dispose();
        Shutdown();
    }

    public async Task RestartAsAdminAsync()
    {
        try { using var _ = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--takeover") { UseShellExecute = true, Verb = "runas" }); }
        catch (System.ComponentModel.Win32Exception) { return; } // the user said no
        await QuitAsync();
    }
}

/// <summary>Starting with Windows, through the normal per-user startup list that Task Manager shows.</summary>
public static class Startup_
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static string Command => $"\"{Environment.ProcessPath}\" --tray";

    public static bool Enabled
    {
        get { using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key); return k?.GetValue("Backstage") is string; }
        set
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key);
            if (value) k.SetValue("Backstage", Command); else k.DeleteValue("Backstage", false);
        }
    }

    /// <summary>Keeps the entry pointing at the right place after the folder is moved.</summary>
    public static void Refresh()
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key);
        if (k?.GetValue("Backstage") is string s && s != Command) Enabled = true;
    }
}

using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Backstage;
using Backstage.Core;
using Backstage.Native;
using Backstage.UI;

/// <summary>Remembers what it was asked to do. No real screen, sound or power setting is ever changed by the tests.</summary>
sealed class FakeDesktop : IDesktop
{
    public List<string> Calls = new();
    public bool TvOn = true, FailSwitch, Awake;
    public string Sound = "headset";
    public Guid Plan = Guid.Empty;
    static readonly ScreenInfo Monitor = new("mon", "Monitor", true, true, 0, 0, 2560, 1440, 240, false, false, "a");
    static readonly ScreenInfo Tv = new("tv", "Living room TV", true, false, 2560, 0, 3840, 2160, 60, true, false, "b");
    public bool ListReal;
    public List<ScreenInfo> Screens() => ListReal ? Displays.List() : TvOn ? [Monitor, Tv] : [Monitor];
    public ScreenLayout Capture() => new() { Paths = "saved" };
    public void SwitchTo(string id, bool only) { if (FailSwitch) throw new InvalidOperationException("No signal."); Calls.Add($"switch {id} {only}"); }
    public bool Restore(ScreenLayout l) { Calls.Add("restore " + l.Paths); return true; }
    public bool IsActive(string id) => TvOn;
    public bool SetHdr(string id, bool on) { Calls.Add($"hdr {on}"); return true; }
    public bool UseBestRefresh(string id) { Calls.Add("refresh"); return true; }
    public List<AudioOutput> Sounds() => [new("headset", "Headset", true), new("tvsound", "Living room TV (HDMI)", true)];
    public string? CurrentSound() => Sound;
    public bool SetSound(string id) { Sound = id; return true; }
    public Guid? PowerPlan() => Plan;
    public bool SetPowerPlan(Guid p) { Plan = p; return true; }
    public void KeepAwake(bool on) => Awake = on;
}

/// <summary>Says a program is a game in front when told to.</summary>
sealed class FakeSpotter : ISpotter
{
    public GameEntry? Game; public string? Front;
    public GameEntry? Spot() => Game;
    public string? FrontPath() => Front;
}

/// <summary>A TV that is reachable after a number of wake messages, and only then shows up as a screen.</summary>
sealed class FakeTv(FakeDesktop d, int wakesNeeded) : ITv
{
    public int Wakes; public string Mac = "";
    public bool Mute;
    public void Wake(string mac, string address) { Mac = mac; if (++Wakes >= wakesNeeded && !Mute) d.TvOn = true; }
    public bool Answers(string mac, string address) => !Mute && d.TvOn;
}

static class Tests
{
    static int failed, passed;
    static string dir = "", work = "";

    static void Check(bool ok, string what) { if (ok) passed++; else failed++; Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}"); }
    static Process Run(string exe, string args) => Process.Start(new ProcessStartInfo(Path.Combine(dir, exe), args) { UseShellExecute = true })!;
    static List<Process> Find(string exe) => Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)).Where(p => Proc.PathOf(p.Id)?.Equals(Path.Combine(dir, exe), StringComparison.OrdinalIgnoreCase) == true).ToList();
    static int Count(string exe) => Find(exe).Count;
    static async Task<bool> Until(Func<bool> f, int ms = 15000)
    {
        var c = Stopwatch.StartNew();
        while (c.ElapsedMilliseconds < ms) { if (f()) return true; await Task.Delay(50); }
        return f();
    }
    static bool Paused(Process p)
    {
        p.Refresh();
        return p.Threads.Cast<ProcessThread>().All(t => t.ThreadState == System.Diagnostics.ThreadState.Wait && t.WaitReason == ThreadWaitReason.Suspended);
    }

    static (Store, Engine, FakeDesktop) Make(string name, Action<Config> set)
    {
        var data = Path.Combine(work, name);
        if (Directory.Exists(data)) Directory.Delete(data, true); // left over from an earlier run
        var store = new Store(data);
        store.Config.Settings.ScreenId = "tv"; store.Config.Settings.ScreenName = "Living room TV"; store.Config.Settings.GraceSeconds = 1;
        set(store.Config);
        var d = new FakeDesktop();
        return (store, new Engine(store, d) { Poll = TimeSpan.FromMilliseconds(150), ReopenGapMs = 20, LaunchPatience = TimeSpan.FromSeconds(3) }, d);
    }
    static AppRule Rule(string exe, AppAction a, bool force = false) => new() { Exe = exe, Name = exe[..^4], Path = Path.Combine(dir, exe), Action = a, Force = force };
    static GameEntry Game() => new() { Name = "Test Game", ExePath = Path.Combine(dir, "TestGame.exe") };

    [STAThread]
    static int Main(string[] args)
    {
        dir = args[1]; work = args[2];
        Directory.CreateDirectory(work);
        Log.File = Path.Combine(work, "problems.log"); File.Delete(Log.File);
        if (args[0] == "shots") { Shots(); return 0; }
        if (args[0] == "demo") { Demo(); return 0; }
        if (args[0] == "spot") { Spot(); return 0; }
        if (args[0] == "popups") { Popups(); return 0; }
        if (args[0] == "look") { Look(); return 0; }
        if (args[0] == "real") { Real(); return 0; }
        foreach (var n in new[] { "TestGame", "BgPolite", "BgTray", "BgUnsaved", "BgForced", "BgStubborn", "BgFrozen", "BgSlow", "NotGame" })
            File.Copy(Path.Combine(dir, "Dummy.exe"), Path.Combine(dir, n + ".exe"), true);
        if (Path.GetFullPath(dir).TrimEnd('\\').Equals(AppContext.BaseDirectory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) { Console.WriteLine("Put the pretend apps in a folder of their own. Next to this program, they count as part of it."); return 1; }
        try { (args[0] switch { "asking" => Asking(), "extras" => Extras(), _ => Apps() }).GetAwaiter().GetResult(); }
        catch (Exception e) { failed++; Console.WriteLine("  FAIL stopped early: " + e); }
        finally
        {
            // Only programs from the test folder, which this run started.
            foreach (var p in Process.GetProcesses())
                if (Proc.PathOf(p.Id) is { } path && path.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase)) p.Kill();
        }
        Console.WriteLine($"\n{passed} passed, {failed} failed");
        return failed;
    }

    // Three groups that don't depend on each other. Only the first one uses the pretend apps, so they can run side by side from separate folders.
    static async Task Apps()
    {
        Console.WriteLine("A full session, from game start to quit");
        var (store, engine, d) = Make("full", c =>
        {
            c.Games.Add(Game());
            c.Settings.TurnOnHdr = c.Settings.BestRefresh = c.Settings.HighPerformance = true;
            c.Apps.AddRange([Rule("BgPolite.exe", AppAction.Close), Rule("BgTray.exe", AppAction.Close), Rule("BgUnsaved.exe", AppAction.Close), Rule("BgForced.exe", AppAction.Close, true),
                Rule("BgStubborn.exe", AppAction.Close), Rule("BgFrozen.exe", AppAction.Freeze), Rule("BgSlow.exe", AppAction.SlowDown)]);
        });
        Run("BgPolite.exe", "polite \"two words\" --flag"); Run("BgTray.exe", "tray"); Run("BgUnsaved.exe", "unsaved"); Run("BgForced.exe", "unsaved"); Run("BgStubborn.exe", "stubborn");
        var frozen = Run("BgFrozen.exe", "polite"); var slow = Run("BgSlow.exe", "polite");
        await Task.Delay(2500);
        var politeBefore = Find("BgPolite.exe")[0].Id;
        engine.Watch();
        await Task.Delay(500);
        Check(engine.Phase == Phase.Idle, "nothing happens before the game starts");
        var game = Run("TestGame.exe", "polite");
        Check(await Until(() => engine.Phase == Phase.Playing, 40000), "game start is noticed");
        Check(d.Calls.Contains("switch tv True"), "screen switched to the TV only");
        Check(d.Calls.Contains("hdr True") && d.Calls.Contains("refresh"), "HDR and refresh rate applied");
        Check(d.Sound == "tvsound", "sound followed the screen");
        Check(d.Awake, "screen kept awake");
        Check(d.Plan != Guid.Empty, "power plan changed");
        Check(Count("BgPolite.exe") == 0, "normal app closed");
        Check(Count("BgTray.exe") == 0, "tray app closed");
        Check(Count("BgStubborn.exe") == 0, "tray app that ignores requests was ended");
        Check(Count("BgUnsaved.exe") == 1, "app with unsaved work left open");
        Check(engine.Session!.Notes.Any(n => n.Contains("BgUnsaved")), "and the user is told about it");
        Check(Count("BgForced.exe") == 0, "app with unsaved work closed when the user chose that");
        Check(Paused(frozen), "frozen app is paused");
        slow.Refresh(); Check(slow.PriorityClass == ProcessPriorityClass.Idle, "slowed app has low priority");
        Check(store.HasSession, "undo list is on disk while playing");
        Check(!game.HasExited, "the game itself is untouched");
        game.Kill();
        Check(await Until(() => engine.Phase == Phase.Idle, 40000), "game quit is noticed");
        Check(d.Calls.Contains("restore saved"), "screens restored");
        Check(d.Calls.Contains("hdr False"), "HDR turned back off");
        Check(d.Sound == "headset" && d.Plan == Guid.Empty && !d.Awake, "sound, power plan and sleep restored");
        await Until(() => Count("BgPolite.exe") == 1 && Count("BgTray.exe") == 1 && Count("BgStubborn.exe") == 1 && Count("BgForced.exe") == 1);
        Check(Count("BgPolite.exe") == 1 && Find("BgPolite.exe")[0].Id != politeBefore, "normal app reopened");
        Check(Proc.CommandLine(Find("BgPolite.exe")[0].Id)!.Contains("polite \"two words\" --flag"), "with the same arguments");
        Check(Count("BgTray.exe") == 1 && Count("BgStubborn.exe") == 1 && Count("BgForced.exe") == 1, "the other closed apps reopened");
        Check(Count("BgUnsaved.exe") == 1, "the app left open wasn't opened twice");
        Check(!Paused(frozen), "frozen app is running again");
        slow.Refresh(); Check(slow.PriorityClass == ProcessPriorityClass.Normal, "slowed app has its priority back");
        Check(!store.HasSession && store.LoadHistory().Count == 1, "undo list cleared and session logged");

        Console.WriteLine("Ending by hand while the game is still open");
        await Task.Delay(1500);
        game = Run("TestGame.exe", "polite");
        await Until(() => engine.Phase == Phase.Playing, 40000);
        await engine.EndAsync();
        await Task.Delay(1200);
        Check(engine.Phase == Phase.Idle, "it doesn't turn itself straight back on");
        game.Kill(); await Task.Delay(800);
        game = Run("TestGame.exe", "polite");
        Check(await Until(() => engine.Phase == Phase.Playing, 40000), "it does work again next time the game starts");
        game.Kill(); await Until(() => engine.Phase == Phase.Idle, 40000);
        engine.StopWatching();

        Console.WriteLine("Backstage crashing mid-game");
        var (s6, e6, _) = Make("crash", c => c.Apps.AddRange([Rule("BgPolite.exe", AppAction.Close), Rule("BgFrozen.exe", AppAction.Freeze)]));
        await e6.StartAsync(null, false);
        Check(Count("BgPolite.exe") == 0 && Paused(frozen) && s6.HasSession, "session running");
        var d7 = new FakeDesktop { Sound = "tvsound" };
        var e7 = new Engine(new Store(s6.Folder), d7) { ReopenGapMs = 20 }; // a new copy, knowing only what's on disk
        Check(await e7.RecoverAsync(), "the next start finds the unfinished session");
        await Until(() => Count("BgPolite.exe") == 1);
        Check(d7.Calls.Contains("restore saved") && d7.Sound == "headset", "screens and sound put back");
        Check(Count("BgPolite.exe") == 1 && !Paused(frozen), "apps put back");
        Check(!new Store(s6.Folder).HasSession, "only once");

        Console.WriteLine("Picking several apps at once (rules only, nothing is closed)");
        var (s8, e8, _) = Make("bulk", c => c.Apps.AddRange([Rule("BgPolite.exe", AppAction.Freeze), Rule("BgTray.exe", AppAction.Close, true)]));
        var vm = new MainVM(s8, e8); await vm.RefreshApps();
        AppVM Row(string exe) => vm.Handled.Concat(vm.Others).First(a => a.Exe == exe);
        AppAction? Now(string exe) => s8.Config.Apps.FirstOrDefault(r => r.Exe == exe)?.Action;
        vm.Search = "Bg";
        var rows = vm.Handled.Concat(vm.Others).ToList();
        vm.Toggle(rows[0], false); vm.Toggle(rows[^1], true);
        Check(rows.Count >= 4 && vm.Selection.Count == rows.Count, "Shift-click picks everything in between");
        vm.Toggle(rows[1], false); Check(vm.Selection.Count == rows.Count - 1, "one can be unticked again");
        vm.ClearSelection(); Check(!vm.HasSelection, "cancel clears the ticks");
        foreach (var x in new[] { "BgPolite.exe", "BgTray.exe", "BgSlow.exe" }) vm.Toggle(Row(x), false);
        await vm.RefreshApps(); Check(vm.Selection.Count == 3, "ticks survive the list being re-read");
        var (summary, undo) = vm.ApplyToSelection(AppAction.SlowDown);
        Check(new[] { "BgPolite.exe", "BgTray.exe", "BgSlow.exe" }.All(x => Now(x) == AppAction.SlowDown) && s8.Config.Apps.Count == 3, "one choice applies to all of them: " + summary);
        Check(new Store(s8.Folder).Config.Apps.Count == 3 && !vm.HasSelection, "saved, and ticks cleared");
        undo();
        Check(Now("BgPolite.exe") == AppAction.Freeze && Now("BgTray.exe") == AppAction.Close && s8.Config.Apps.First(r => r.Exe == "BgTray.exe").Force && Now("BgSlow.exe") == null, "undo puts each one back to what it was");
        vm.SelectAll(vm.Handled); vm.ApplyToSelection(AppAction.Leave);
        Check(s8.Config.Apps.Count == 0, "select all, then leave on, clears the list");

        Console.WriteLine("Different apps per game");
        var special = Game(); special.Apps.AddRange([Rule("bgpolite.exe", AppAction.Leave), Rule("BgSlow.exe", AppAction.Freeze)]);
        var (s17, e17, _) = Make("pergame", c => { c.Games.Add(special); c.Apps.AddRange([Rule("BgPolite.exe", AppAction.Close), Rule("BgTray.exe", AppAction.Close, true)]); });
        string Plan(GameEntry? g) => string.Join(" ", e17.RulesFor(g).OrderBy(r => r.Exe).Select(r => $"{r.Exe}={r.Action}"));
        Check(Plan(null) == "BgPolite.exe=Close BgTray.exe=Close" && Plan(new GameEntry()) == Plan(null), "other games follow the Apps page");
        Check(Plan(special) == "BgSlow.exe=Freeze BgTray.exe=Close" && e17.RulesFor(special).First(r => r.Exe == "BgTray.exe").Force, "this game gets its own differences");
        Check(s17.Config.Apps.Count == 2 && s17.Config.Apps.All(a => a.Action == AppAction.Close), "the Apps page itself isn't changed");
        await e17.StartAsync(special, false);
        Check(Count("BgPolite.exe") == 1 && Paused(slow) && Count("BgTray.exe") == 0, "in a real session: one app stays, one is frozen, one closes");
        await e17.EndAsync(); await Until(() => Count("BgTray.exe") == 1);
        Check(!Paused(slow) && Count("BgTray.exe") == 1, "and all of them come back");
        special.HandleApps = false; Check(e17.RulesFor(special).Count == 0, "\"put apps away\" off still means none"); special.HandleApps = true;
        var vm17 = new MainVM(s17, e17); await vm17.RefreshApps(); var tray = vm17.AllApps.First(a => a.Exe == "BgTray.exe");
        vm17.SetGameApp(special, tray, AppAction.SlowDown); vm17.SetGameApp(special, tray, AppAction.Leave);
        Check(new Store(s17.Folder).Config.Games[0].Apps.Count(a => a.Exe == "BgTray.exe" && a.Action == AppAction.Leave) == 1, "choices are saved once each");
        vm17.SetGameApp(special, tray, null); Check(special.Apps.All(a => a.Exe != "BgTray.exe"), "\"as usual\" removes the difference");

        Console.WriteLine("Safety");
        Check(AppControl.Scan().All(a => !a.Path.StartsWith(@"C:\Windows\", StringComparison.OrdinalIgnoreCase)), "Windows' own programs are never listed");
        Check(Catalog.IsProtected(@"C:\Program Files\Riot Vanguard\vgtray.exe") && Catalog.IsProtected(@"C:\ProgramData\Microsoft\Windows Defender\Platform\1\MsMpEng.exe"), "anti-cheat and antivirus are protected");
        var app = AppControl.Scan().First(a => a.Exe == "BgPolite.exe");
        Check(AppControl.Close(app, true, AppControl.Lineage(app.Pids)) == CloseOutcome.KeptOpen && Count("BgPolite.exe") == 1, "an app that started the game is never closed");
        File.WriteAllText(Path.Combine(work, "full", "settings.json"), "{ broken");
        Check(new Store(Path.Combine(work, "full")).Config.Games.Count == 0 && File.Exists(Path.Combine(work, "full", "settings.json.unreadable")), "damaged settings don't stop it opening, and a copy is kept");
    }

    static async Task Asking()
    {
        Console.WriteLine("Playing from Backstage");
        var (store2, e2, d2) = Make("launch", c => c.Games.Add(Game()));
        e2.Watch();
        await e2.StartAsync(store2.Config.Games[0], launch: true);
        Check(d2.Calls[0] == "switch tv True" && await Until(() => Count("TestGame.exe") == 1), "screen switches first, then the game opens");
        await Task.Delay(1500); Check(e2.Phase == Phase.Playing, "stays on while playing");
        foreach (var p in Find("TestGame.exe")) p.Kill();
        Check(await Until(() => e2.Phase == Phase.Idle), "ends with the game");
        store2.Config.Games[0].Launch = Path.Combine(dir, "NotGame.exe");
        await e2.StartAsync(store2.Config.Games[0], launch: true);
        Check(await Until(() => e2.Phase == Phase.Idle, 9000), "a game that never starts doesn't leave the monitors off");
        e2.StopWatching();

        Console.WriteLine("Things going wrong");
        var (_, e3, d3) = Make("tvoff", _ => { }); d3.TvOn = false;
        await e3.StartAsync(null, false);
        Check(d3.Calls.Count == 0 && e3.Session!.Notes.Any(n => n.Contains("Living room TV")), "TV not connected: screens left alone, user told");
        await e3.EndAsync();
        var (_, e4, d4) = Make("switchfail", _ => { }); d4.FailSwitch = true;
        await e4.StartAsync(null, false);
        Check(e4.Phase == Phase.Playing && e4.Session!.Notes.Any(n => n.Contains("No signal")), "failed screen switch doesn't stop the rest");
        await e4.EndAsync();
        var (_, e5, d5) = Make("tvlost", _ => { }); e5.Watch();
        await e5.StartAsync(null, false); d5.TvOn = false;
        Check(await Until(() => d5.Calls.Contains("restore saved"), 12000), "TV turned off mid-game: monitors come back");
        await e5.EndAsync(); e5.StopWatching();

        Console.WriteLine("Telling games from other programs");
        bool Judge(string path, bool win = false, bool full = false, double gpu = 0) => GameGuess.IsGame(new(path, win, full, gpu));
        Check(Judge(@"D:\Odd\Place\thing.exe", win: true), "a game Windows has recognised");
        Check(Judge(@"C:\Steam\steamapps\common\Hades\x64\Hades.exe", gpu: 12), "a windowed Steam game");
        Check(!Judge(@"C:\Steam\steamapps\common\Hades\x64\Hades.exe"), "a Steam program that draws nothing isn't one");
        Check(Judge(@"D:\Odd\Place\thing.exe", full: true, gpu: 70), "full screen and working the graphics card");
        Check(!Judge(@"D:\Odd\Place\thing.exe", gpu: 90), "a busy program in a window isn't one");
        Check(!Judge(@"C:\Program Files\Google\Chrome\Application\chrome.exe", full: true, gpu: 60) && !Judge(@"C:\Apps\vlc.exe", full: true, gpu: 60), "full-screen video isn't one");
        Check(!Judge(@"C:\Games\Foo\FooLauncher.exe", win: true) && !Judge(@"C:\Users\a\AppData\Local\Roblox\RobloxStudioBeta.exe", win: true), "launchers and editors aren't");
        var moved = new[] { new GameEntry { Name = "A", ExePath = @"C:\Steam\steamapps\common\Foo\Foo.exe" }, new GameEntry { Name = "B", ExePath = @"C:\gone\v1\Blox.exe" } };
        Check(GameGuess.Listed(moved, @"C:\Steam\steamapps\common\Foo\Bin\Foo-Win64-Shipping.exe") == moved[0] && GameGuess.Listed(moved, @"C:\gone\v2\Blox.exe") == moved[1]
            && GameGuess.Listed(moved, @"C:\Steam\steamapps\common\Bar\Bar.exe") == null, "a listed game is recognised after it moves");
        using (var meter = new GpuMeter()) { await Task.Delay(300); var busy = Process.GetProcessesByName("dwm").Concat(Process.GetProcessesByName("explorer")).Sum(p => meter.Percent(p.Id)); Check(busy is >= 0 and < 1000, $"graphics card use can be read ({busy:0.0}%)"); }

        Console.WriteLine("Asking first");
        var exe = Path.Combine(dir, "TestGame.exe");
        await CloseGame();

        var (s9, e9, sp9) = MakeAsk("asknew", _ => { });
        var changes = 0; e9.OfferChanged += () => changes++;
        e9.Watch();
        Run("TestGame.exe", "polite"); sp9.Game = Game(); sp9.Front = exe;
        Check(await Until(() => e9.Offer is { TurnOn: true, IsNew: true }) && e9.Phase == Phase.Idle, "a game that isn't on the list: asks, and changes nothing yet");
        await Task.Delay(700); Check(changes == 1, "asks once, not on every look");
        await e9.AnswerAsync(e9.Offer!, Reply.No); await Task.Delay(800);
        Check(e9.Offer == null && s9.Config.Games.Count == 0, "\"not now\" is remembered while the game is open");
        await CloseGame(); await Task.Delay(500); Run("TestGame.exe", "polite");
        Check(await Until(() => e9.Offer != null), "asks again the next time it opens");
        sp9.Game = null; await CloseGame();
        Check(await Until(() => e9.Offer == null), "the question goes away if the game closes");
        Run("TestGame.exe", "polite"); sp9.Game = Game(); await Until(() => e9.Offer != null);
        await e9.AnswerAsync(e9.Offer!, Reply.Yes);
        Check(e9.Phase == Phase.Playing && s9.Config.Games.Count == 1 && e9.Offer == null, "\"turn on\" starts game mode and adds the game");
        await CloseGame(); Check(await Until(() => e9.Phase == Phase.Idle), "and it ends with the game");
        Run("TestGame.exe", "polite"); Check(await Until(() => e9.Phase == Phase.Playing), "next time it starts without asking");
        await CloseGame(); await Until(() => e9.Phase == Phase.Idle); e9.StopWatching();

        var (s10, e10, sp10) = MakeAsk("asknever", _ => { }); e10.Watch();
        Run("TestGame.exe", "polite"); sp10.Game = Game(); await Until(() => e10.Offer != null);
        await e10.AnswerAsync(e10.Offer!, Reply.Never); await Task.Delay(600);
        await CloseGame(); await Task.Delay(400); Run("TestGame.exe", "polite"); await Task.Delay(900);
        Check(e10.Offer == null && e10.Phase == Phase.Idle && s10.Config.Games is [{ Enabled: false }], "\"don't ask\" sticks, and the game is on the list switched off");
        await CloseGame(); e10.StopWatching();

        var (_, e11, _) = MakeAsk("askfirst", c => { c.Games.Add(Game()); c.Settings.AskFirst = true; }); e11.Watch();
        Run("TestGame.exe", "polite");
        Check(await Until(() => e11.Offer is { TurnOn: true, IsNew: false }) && e11.Phase == Phase.Idle, "\"ask me first\" asks for listed games too");
        await CloseGame(); e11.StopWatching();

        Run("TestGame.exe", "polite"); await Until(() => Count("TestGame.exe") == 1);
        var (_, e12, _) = MakeAsk("already", c => c.Games.Add(Game())); e12.Watch();
        Check(await Until(() => e12.Offer != null) && e12.Phase == Phase.Idle, "a game already open when Backstage starts: asks instead of switching screens unannounced");
        e12.StopWatching();

        var (s13, e13, sp13) = MakeAsk("off", c => { c.Games.Add(Game()); c.Settings.Paused = true; }); sp13.Game = Game(); e13.Watch(); await Task.Delay(900);
        Check(e13.Offer == null && e13.Phase == Phase.Idle, "\"do nothing\" stays quiet"); e13.StopWatching();
        await CloseGame();

        Console.WriteLine("Noticing when you're done");
        var (_, e14, sp14) = MakeAsk("done", c => c.Games.Add(Game())); e14.Watch();
        sp14.Front = exe; Run("TestGame.exe", "polite"); await Until(() => e14.Phase == Phase.Playing); await Task.Delay(2200);
        Check(e14.Offer == null, "nothing is asked while the game is in front");
        sp14.Front = @"C:\other.exe"; Check(await Until(() => e14.Offer is { TurnOn: false }), "asks after a while away from the game");
        sp14.Front = exe; Check(await Until(() => e14.Offer == null), "the question goes away when you return to it");
        sp14.Front = @"C:\other.exe"; await Until(() => e14.Offer != null);
        await e14.AnswerAsync(e14.Offer!, Reply.No); await Task.Delay(2500);
        Check(e14.Offer == null && e14.Phase == Phase.Playing, "\"keep it on\" keeps it on and doesn't ask again");
        await CloseGame(); Check(await Until(() => e14.Phase == Phase.Idle), "it still ends when the game closes"); e14.StopWatching();

        var (_, e15, sp15) = MakeAsk("byhand", _ => { }); e15.Watch(); await e15.StartAsync(null, false);
        Check(await Until(() => e15.Offer is { TurnOn: false, Game: null }), "turned on by hand with no game: asks if you're still playing");
        await e15.AnswerAsync(e15.Offer!, Reply.Yes); Check(e15.Phase == Phase.Idle, "\"turn off\" ends it");
        await e15.StartAsync(null, false); Run("TestGame.exe", "polite"); sp15.Game = Game(); sp15.Front = exe;
        Check(await Until(() => e15.Session?.GameName == "Test Game"), "turned on by hand, then a game opens: follows it");
        sp15.Game = null; await CloseGame(); Check(await Until(() => e15.Phase == Phase.Idle), "and ends when it closes"); e15.StopWatching();
    }

    static async Task Extras()
    {
        var exe = Path.Combine(dir, "TestGame.exe");
        Console.WriteLine("Controllers");
        var t0 = new DateTime(2026, 1, 1); DateTime At(double sec) => t0.AddSeconds(sec);
        var hold = new PadHold(); PadAction H(double sec, bool held, bool asking) => hold.Update(held, asking, At(sec));
        H(0, true, false); Check(H(2.9, true, false) == PadAction.None && H(3, true, false) == PadAction.Ask, "a 3-second hold brings up the question");
        Check(H(4.5, true, true) == PadAction.None && H(9, true, true) == PadAction.None, "holding on doesn't also answer it");
        H(9.1, false, true); H(9.2, true, true); Check(H(10.1, true, true) == PadAction.None && H(10.2, true, true) == PadAction.Yes, "letting go and holding for 1 second says yes");
        hold = new(); H(0, true, false); H(2, true, true); Check(H(2.9, true, true) == PadAction.None && H(3, true, true) == PadAction.Yes, "a question that appears during a hold needs its own full second");
        hold = new(); H(0, true, true); H(0.5, false, true); H(0.6, true, true); Check(H(1.5, true, true) == PadAction.None, "short presses don't add up");
        byte[] Report(int length, byte id, int at, byte value) { var r = new byte[length]; r[0] = id; r[at] = value; return r; }
        Check(Pads.BothHeld(0x0CE6, Report(64, 1, 9, 0x30)) == true && Pads.BothHeld(0x0CE6, Report(64, 1, 9, 0x10)) == false && Pads.BothHeld(0x0CE6, Report(78, 0x31, 10, 0x30)) == true
            && Pads.BothHeld(0x0CE6, Report(78, 1, 6, 0x30)) == true && Pads.BothHeld(0x0CE6, Report(78, 0x31, 9, 0x30)) == false, "DualSense buttons, by cable and Bluetooth");
        Check(Pads.BothHeld(0x09CC, Report(64, 1, 6, 0x30)) == true && Pads.BothHeld(0x09CC, Report(547, 0x11, 8, 0x30)) == true && Pads.BothHeld(0x09CC, Report(64, 1, 9, 0x30)) == false, "DualShock 4 buttons, by cable and Bluetooth");
        Check(Pads.BothHeld(0x0CE6, Report(64, 5, 9, 0x30)) == null && Pads.BothHeld(0x0CE6, new byte[3]) == null, "other reports are ignored");
        var (_, e16, sp16) = MakeAsk("pad", c => { c.Games.Add(Game()); c.Settings.Paused = true; }); e16.Watch();
        e16.AskByHand(); await Task.Delay(500);
        Check(e16.Offer is { ByHand: true, TurnOn: true, Game: null } && e16.Phase == Phase.Idle, "asked by controller: stays up, and changes nothing yet");
        await e16.AnswerAsync(e16.Offer!, Reply.NoAnswer); Check(e16.Phase == Phase.Idle && e16.Offer == null, "no answer means no");
        Run("TestGame.exe", "polite"); await Until(() => Count("TestGame.exe") == 1); sp16.Front = exe;
        e16.AskByHand(); await e16.AnswerAsync(e16.Offer!, Reply.Yes);
        Check(e16.Phase == Phase.Playing && e16.Session!.GameName == "Test Game", "yes turns it on for the game that's open");
        e16.AskByHand(); await Task.Delay(500); Check(e16.Offer is { ByHand: true, TurnOn: false } && e16.Phase == Phase.Playing, "asked again: offers to turn it off");
        await e16.AnswerAsync(e16.Offer!, Reply.Yes); Check(e16.Phase == Phase.Idle && Count("TestGame.exe") == 1, "yes turns it off and leaves the game open");
        await CloseGame(); e16.StopWatching();

        Console.WriteLine("Turning the TV on");
        (Engine, FakeDesktop, FakeTv) MakeTv(string name, int wakes, Action<Config>? set = null)
        {
            var (st, _, d) = Make(name, c => { c.Settings.TvMac = "AA:BB:CC:DD:EE:FF"; c.Settings.TvName = "TV"; c.Settings.TvScreenId = "tv"; set?.Invoke(c); });
            var t = new FakeTv(d, wakes); d.TvOn = false;
            return (new Engine(st, d, null, t) { TvPatience = TimeSpan.FromSeconds(3) }, d, t);
        }
        var (e18, d18, tv18) = MakeTv("tvwake", 2);
        await e18.StartAsync(null, false);
        Check(tv18.Mac == "AA:BB:CC:DD:EE:FF" && d18.Calls.Contains("switch tv True") && e18.Session!.Notes.Count == 0, "a TV that's off is turned on first, then the picture switches"); await e18.EndAsync();
        var (e19, d19, tv19) = MakeTv("tvdead", 999); await e19.StartAsync(null, false);
        Check(d19.Calls.Count == 0 && e19.Session!.Notes.Any(n => n.Contains("wasn't connected")), "a TV that never comes on: your screens stay as they were, with a note"); await e19.EndAsync();
        var (e20, d20, tv20) = MakeTv("tvother", 1, c => c.Settings.TvScreenId = "mon"); await e20.StartAsync(null, false);
        Check(tv20.Wakes == 0, "a TV that isn't the play screen is left alone"); await e20.EndAsync();
        var (e21, d21, tv21) = MakeTv("tvleave", 1); await e21.StartAsync(new GameEntry { Name = "x", Screen = "leave" }, false); Check(tv21.Wakes == 0, "also when the game doesn't switch screens"); await e21.EndAsync();
        var (e22, d22, tv22) = MakeTv("tvmute", 1); tv22.Mute = true; d22.TvOn = true;
        await e22.StartAsync(null, false); await e22.EndAsync(); var quick = Stopwatch.StartNew(); await e22.StartAsync(null, false);
        Check(quick.ElapsedMilliseconds < 2500 && d22.Calls.Count(c => c == "switch tv True") == 2, $"a TV that's on but never answers is only waited for once ({quick.ElapsedMilliseconds} ms the second time)"); await e22.EndAsync();
        var (e23, d23, tv23) = MakeTv("tvtest", 2); Check((await e23.TryScreenAsync(1)).StartsWith("The test worked") && d23.Calls.Contains("restore saved"), "Test screen turns the TV on too");
        Check(Tv.TidyMac(" aa-bb-cc-dd-ee-0f ") == "AA:BB:CC:DD:EE:0F" && Tv.TidyMac("aabbccddee0f") == "AA:BB:CC:DD:EE:0F" && Tv.TidyMac("AA:BB:CC") == null && Tv.TidyMac("FF:FF:FF:FF:FF:FF") == null && Tv.TidyMac("GG:BB:CC:DD:EE:FF") == null, "MAC addresses are tidied, and wrong ones refused");
        var wake = Tv.Packet("AA:BB:CC:DD:EE:0F"); Check(wake.Length == 102 && wake[..6].All(b => b == 0xFF) && wake[6..12].SequenceEqual(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0x0F }) && wake[96..].SequenceEqual(wake[6..12]), "the wake message has the standard shape");
        Check(Tv.Describe("<root xmlns='urn:x'><device><friendlyName>[LG] webOS TV</friendlyName><manufacturer>LG</manufacturer></device></root>") == ("[LG] webOS TV", true) && !Tv.Describe("<root><friendlyName>Kitchen speaker</friendlyName></root>").IsTv, "TVs are told from speakers");
        var refused = false; try { Tv.Describe("<!DOCTYPE a [<!ENTITY b 'c'>]><a><friendlyName>&b;</friendlyName></a>"); } catch (System.Xml.XmlException) { refused = true; } Check(refused, "a device can't feed it tricky XML");

        Console.WriteLine("New versions");
        Check(Updates.Parse("v1.2.0") == new Version(1, 2, 0) && Updates.Parse("1.10") == new Version(1, 10, 0) && Updates.Parse("nightly") == null && Updates.Parse(null) == null, "version numbers are read");
        Check(!Updates.IsNewer($"v{Updates.Mine}") && !Updates.IsNewer("v0.9.0") && Updates.IsNewer("v99.0.0") && !Updates.IsNewer("junk"), $"newer means newer than {Updates.Mine}");
        var now = DateTime.Now; var us = new Settings();
        Check(!Updates.Due(us, now), "never checks before you've said yes");
        us.CheckUpdates = false; Check(!Updates.Due(us, now), "or after you've said no");
        us.CheckUpdates = true; Check(Updates.Due(us, now), "checks once you've said yes"); us.LastUpdateCheck = now.AddHours(-5); Check(!Updates.Due(us, now) && Updates.Due(us, now.AddHours(20)), "then once a day");
        var (s24, e24, _) = Make("updates", c => c.Games.Add(Game())); var vm24 = new MainVM(s24, e24);
        Check(vm24.HasBanner && vm24.BannerYes == "Check daily", "Home asks about it once");
        s24.Config.Settings.CheckUpdates = true; Check(!vm24.HasBanner, "the question goes away once answered");
        s24.Config.Settings.LatestVersion = "99.0.0"; Check(vm24.HasBanner && vm24.BannerTitle.Contains("99.0.0"), "a new version shows on Home");
        s24.Config.Settings.SkippedVersion = "99.0.0"; Check(!vm24.HasBanner, "and can be skipped");
    }

    static (Store, Engine, FakeSpotter) MakeAsk(string name, Action<Config> set)
    {
        var (st, _, d) = Make(name, set); var sp = new FakeSpotter();
        return (st, new Engine(st, d, sp) { Poll = TimeSpan.FromMilliseconds(120), ReopenGapMs = 20, DoneAfter = TimeSpan.FromSeconds(1.5) }, sp);
    }
    static async Task CloseGame() { foreach (var p in Find("TestGame.exe")) p.Kill(); await Until(() => Count("TestGame.exe") == 0); }

    /// <summary>Read-only look at the real PC: screens, whether Windows accepts the switch, sound outputs and installed games.</summary>
    static void Look()
    {
        foreach (var s in Displays.List()) Console.WriteLine($"{s}\n   only={Displays.CanSwitch(s.Id, true)} main={Displays.CanSwitch(s.Id, false)} best={Displays.BestRefresh(s.GdiName)}");
        Console.WriteLine($"current layout can be restored: {Displays.CanRestore(Displays.Capture())}");
        foreach (var a in Audio.List()) Console.WriteLine(a);
        Console.WriteLine($"default {Audio.DefaultId()}  plan {Proc.PowerPlan()}");
        foreach (var g in GameFinder.FindAll()) Console.WriteLine($"{g.Source,-10} {g.Name,-40} {g.ExePath}  [{g.Launch}] cover={g.Cover != ""}");
        var c = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++) Proc.Snapshot();
        Console.WriteLine($"snapshot {c.Elapsed.TotalMilliseconds / 20:0.00} ms");
        foreach (var a in AppControl.Scan().OrderByDescending(a => a.Memory))
            Console.WriteLine($"{a.Memory >> 20,5} MB {a.Pids.Count,3} {(a.NeedsAdmin ? "admin" : "     ")} {(a.HasWindow ? "win" : "   ")} {a.Exe,-34} {Catalog.Find(a.Exe)?.Advice}");
    }

    /// <summary>Read-only look at the real controllers, the TVs on the network, and GitHub's answer. Nothing is woken or changed.</summary>
    static void Real()
    {
        using (var pads = new Pads())
        {
            var c = Stopwatch.StartNew(); for (var i = 0; i < 15; i++) { pads.Look(); Thread.Sleep(100); }
            Console.WriteLine($"controllers: {pads.Describe()} | asks to hold \"{pads.Buttons}\"");
            c.Restart(); for (var i = 0; i < 100; i++) pads.Look(); Console.WriteLine($"one look costs {c.Elapsed.TotalMilliseconds / 100:0.000} ms");
        }
        var found = Tv.FindAsync().GetAwaiter().GetResult();
        Console.WriteLine($"devices found: {found.Count}");
        foreach (var t in found) Console.WriteLine($"  {t.Name}, has address {t.Mac != ""}, answers {new Tv().Answers(t.Mac, t.Address)}, found again without its address {new Tv().Answers(t.Mac, "")}");
        Console.WriteLine($"newest on GitHub: {Updates.LatestAsync().GetAwaiter().GetResult() ?? "no answer"}, this one: {Updates.Mine}");
    }

    static void Pump(int ms)
    {
        var f = new DispatcherFrame();
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) => { t.Stop(); f.Continue = false; };
        t.Start(); Dispatcher.PushFrame(f);
    }

    static void Snap(Window w, string name)
    {
        Pump(400);
        var root = (FrameworkElement)w.Content;
        var bmp = new RenderTargetBitmap((int)(root.ActualWidth * 1.25), (int)(root.ActualHeight * 1.25), 120, 120, PixelFormats.Pbgra32);
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            var r = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
            dc.DrawRectangle(w.Background, null, r);
            dc.DrawRectangle(new VisualBrush(root) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = r }, null, r);
        }
        bmp.Render(v);
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(Path.Combine(work, name + ".png"));
        enc.Save(fs);
    }

    [System.Runtime.InteropServices.DllImport("user32")] static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32")] static extern bool GetWindowRect(IntPtr h, out Proc.Box b);

    /// <summary>Checks detection against the games Windows has recognised on this PC, and shows one pop-up for a moment. Changes nothing.</summary>
    static void Spot()
    {
        using var all = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore\Children")!;
        var paths = all.GetSubKeyNames().Select(id => { using var k = all.OpenSubKey(id); return k?.GetValue("MatchedExeFullPath") as string; }).OfType<string>().Distinct().ToList();
        var here = paths.Where(File.Exists).ToList();
        var yes = here.Where(p => GameGuess.IsGame(new(p, Spotter.WindowsKnows(p), false, 0))).ToList();
        Console.WriteLine($"recognised by Windows: {paths.Count}, still installed: {here.Count}, Backstage agrees: {yes.Count}");
        foreach (var p in here.Except(yes)) Console.WriteLine("  not a game: " + Path.GetFileName(p));
        var c = Stopwatch.StartNew();
        foreach (var p in yes.Take(4)) Console.WriteLine($"  named: {Spotter.Describe(p, "").Name}");
        Console.WriteLine($"  naming took {c.ElapsedMilliseconds / Math.Max(1, Math.Min(4, yes.Count))} ms each");
        var f = Proc.Front(); var spotter = new Spotter(); GameEntry? seen = null; for (var i = 0; i < 4; i++) { seen = spotter.Spot(); Thread.Sleep(300); }
        Console.WriteLine($"in front now: {Path.GetFileName(spotter.FrontPath())}, full screen {f.FullScreen}, game: {seen?.Name ?? "no"}");
        c.Restart(); for (var i = 0; i < 20; i++) spotter.Spot(); Console.WriteLine($"one look costs {c.Elapsed.TotalMilliseconds / 20:0.00} ms");

        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App(); app.InitializeComponent();
        var (store, _, d) = Make("popups", _ => { });
        var before = GetForegroundWindow(); var area = Proc.FrontWorkArea();
        var p1 = new Popup(new Suggestion(false, null, AwayMinutes: 10), new Engine(store, d), "Ctrl+Alt+G");
        p1.Appear(); Pump(900);
        GetWindowRect(new System.Windows.Interop.WindowInteropHelper(p1).Handle, out var b);
        var inner = (FrameworkElement)p1.Content;
        Console.WriteLine($"pop-up {b.R - b.L}x{b.B - b.T} px, gap right {area.R - b.R}, bottom {area.B - b.B}; content {inner.ActualWidth:0}x{inner.ActualHeight:0} in window {p1.ActualWidth:0}x{p1.ActualHeight:0}; took focus: {GetForegroundWindow() != before}");
        p1.Close();
    }

    /// <summary>Draws the pop-ups and the settings page.</summary>
    static void Popups()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App(); app.InitializeComponent();
        var (store, _, d) = Make("popups", c => { for (var i = 0; i < 6; i++) c.Apps.Add(new AppRule { Exe = $"example{i}.exe", Name = $"Example {i + 1}", Action = AppAction.Close }); });
        var engine = new Engine(store, d);
        var game = new GameEntry { Name = "Harbor Lights", ExePath = Path.Combine(dir, "TestGame.exe") };
        var long_ = new GameEntry { Name = "The Extremely Long Adventures of the Lighthouse Keeper: Definitive Edition", ExePath = "" };
        var n = 0;
        foreach (var s in new[] { new Suggestion(true, game, IsNew: true), new Suggestion(true, long_), new Suggestion(false, game, AwayMinutes: 10), new Suggestion(false, null, AwayMinutes: 10), new Suggestion(true, null, ByHand: true), new Suggestion(false, null, ByHand: true) })
        {
            var p = new Popup(s, engine, "Ctrl+Alt+G", n >= 3 ? "Create and Options" : "") { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
            p.Show(); Snap(p, "popup" + ++n); p.Close();
        }
        var w = new MainWindow(app, store, engine) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        w.Show(); Pump(1500); w.Tabs.SelectedIndex = 3; Pump(500);
        w.UpdateLayout(); Snap(w, "settings");
        ((System.Windows.Controls.ScrollViewer?)Inside<System.Windows.Controls.ScrollViewer>(w.Tabs))?.ScrollToEnd(); Snap(w, "settings-end");
        store.Config.Settings.ScreenId = "tv"; store.Config.Settings.ScreenName = "Living room TV";
        w.ViewModel.AddGames([new GameEntry { Name = "Harbor Lights", ExePath = @"C:\Games\h\h.exe" }]);
        w.Tabs.SelectedIndex = 0; Snap(w, "banner-ask");
        store.Config.Settings.CheckUpdates = true; store.Config.Settings.LatestVersion = "1.9.0"; w.ViewModel.RaiseAll(); Snap(w, "banner-new");
        typeof(MainWindow).GetMethod("OpenSheet", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(w, ["Find your TV", "Turn your TV on and make sure it's on the same network as this PC."]); w.ShowTvs([new("[LG] webOS TV", "192.168.1.20", "AA:BB:CC:DD:EE:FF"), new("Kitchen speaker", "192.168.1.31", "AA:BB:CC:DD:EE:F0")]); w.Sheet.Visibility = Visibility.Visible; Snap(w, "tv-pick");
        store.Config.Settings.TvName = "[LG] webOS TV"; store.Config.Settings.TvMac = "AA:BB:CC:DD:EE:FF"; w.ShowTv(); Snap(w, "tv-set");
        var g = w.ViewModel.Games[0]; w.ViewModel.RefreshApps().ContinueWith(_ => { }); Pump(3000);
        w.ViewModel.SetGameApp(g.Entry, w.ViewModel.AllApps[0], AppAction.Freeze); w.ShowGameApps(g); Snap(w, "game-apps");
        w.Sheet.Visibility = Visibility.Collapsed; w.Tabs.SelectedIndex = 1; Snap(w, "games");
        Environment.Exit(0);
    }

    static T? Inside<T>(DependencyObject o) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++) { var c = VisualTreeHelper.GetChild(o, i); if ((c as T ?? Inside<T>(c)) is { } hit) return hit; }
        return null;
    }

    /// <summary>Draws the readme picture with invented games and screens, so nothing from the PC it runs on is in it.</summary>
    static void Demo()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App(); app.InitializeComponent();
        var data = Path.Combine(work, "demo");
        if (Directory.Exists(data)) Directory.Delete(data, true);
        Directory.CreateDirectory(data);
        var store = new Store(data);
        var games = new (string Name, string Back, string Front, string Shape)[]
        {
            ("Harbor Lights", "#1F4E5F", "#F2C14E", "M0,70 L100,70 L100,110 L0,110 Z M46,20 L54,20 L58,70 L42,70 Z"),
            ("Rally North", "#B5452C", "#F6E7CB", "M20,120 L44,20 L56,20 L80,120 Z"),
            ("Deep Orchard", "#2F5D3A", "#E9A03B", "M50,25 A30,30 0 1 0 50.1,25 Z M46,84 L54,84 L54,120 L46,120 Z"),
            ("Paper Satellites", "#3B3561", "#F1F6F4", "M10,60 L90,30 L55,100 L48,72 Z"),
            ("Tiny Foundry", "#7A5C3E", "#FFD27D", "M15,60 L40,45 L40,60 L65,45 L65,60 L90,45 L90,115 L15,115 Z"),
            ("Night Ferry", "#16324F", "#8FC1E3", "M10,80 L90,80 L78,105 L22,105 Z M35,55 L65,55 L65,76 L35,76 Z"),
            ("Goalkeeper 27", "#2E7D6B", "#F1F6F4", "M12,40 L88,40 L88,105 L80,105 L80,48 L20,48 L20,105 L12,105 Z"),
        };
        foreach (var g in games)
        {
            var v = new DrawingVisual();
            using (var dc = v.RenderOpen())
            {
                Brush B(string c) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(c));
                dc.DrawRectangle(B(g.Back), null, new Rect(0, 0, 300, 400));
                dc.PushTransform(new ScaleTransform(3, 3)); dc.DrawGeometry(B(g.Front), null, Geometry.Parse(g.Shape)); dc.Pop();
            }
            var bmp = new RenderTargetBitmap(300, 400, 96, 96, PixelFormats.Pbgra32); bmp.Render(v);
            var file = Path.Combine(data, g.Name + ".png");
            var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(file)) enc.Save(fs);
            store.Config.Games.Add(new GameEntry { Name = g.Name, ExePath = $@"C:\Games\{g.Name}\game.exe", Cover = file });
        }
        store.Config.Settings.ScreenId = "tv"; store.Config.Settings.ScreenName = "Living room TV"; store.Config.Settings.CheckUpdates = false;
        for (var i = 1; i <= 6; i++) store.Config.Apps.Add(new AppRule { Exe = $"example{i}.exe", Name = $"Example {i}", Action = AppAction.Close });
        var fake = new FakeDesktop();
        var w = new MainWindow(app, store, new Engine(store, fake)) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        w.Show(); Pump(2500);
        w.ViewModel.RefreshScreens(fake.Screens()); w.ViewModel.EngineChanged(); w.DrawMap();
        Snap(w, "demo");
        Environment.Exit(0);
    }

    /// <summary>Draws each page off-screen with this PC's real apps and games. Uses a throwaway settings folder.</summary>
    static void Shots()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App(); app.InitializeComponent();
        var data = Path.Combine(work, "shots");
        if (Directory.Exists(data)) Directory.Delete(data, true);
        var store = new Store(data);
        var fake = new FakeDesktop();
        var engine = new Engine(store, fake);
        var w = new MainWindow(app, store, engine) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        w.Show(); Pump(4000);
        Snap(w, "1-first-run");
        w.ViewModel.AddGames(GameFinder.FindAll());
        w.Tabs.SelectedIndex = 2; Pump(3000); Snap(w, "2-apps-suggest");
        foreach (var a in w.ViewModel.Others.Where((_, i) => i is 1 or 2 or 4).ToList()) w.ViewModel.Toggle(a, false);
        Snap(w, "9-apps-selected"); w.ViewModel.ClearSelection();
        w.ViewModel.AcceptSuggestions(); Pump(500); Snap(w, "3-apps-chosen");
        w.Tabs.SelectedIndex = 0; Snap(w, "4-home");
        w.Tabs.SelectedIndex = 1; Snap(w, "5-games");
        w.Tabs.SelectedIndex = 3; Snap(w, "6-settings");
        w.Tabs.SelectedIndex = 0; _ = w.ShowPreview(); Pump(3000); Snap(w, "7-preview"); w.Sheet.Visibility = Visibility.Collapsed;

        // Game mode on, drawn with the pretend desktop. All app rules are removed first so nothing real is closed.
        store.Config.Apps.Clear(); store.Config.Services.Clear();
        fake.ListReal = true;
        var game = store.Config.Games.First(g => g.Name.StartsWith("Euro") || g.Cover != ""); game.HandleApps = false;
        _ = engine.StartAsync(game, launch: false); Pump(3000);
        Snap(w, "8-playing");
        Environment.Exit(0);
    }
}

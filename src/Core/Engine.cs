using System.ServiceProcess;
using Backstage.Native;

namespace Backstage.Core;

public enum Phase { Idle, Starting, Playing, Restoring }

/// <summary>The parts of Windows a session changes. Tests swap this for a fake so they never touch real screens.</summary>
public interface IDesktop
{
    List<ScreenInfo> Screens();
    ScreenLayout Capture();
    void SwitchTo(string id, bool only);
    bool Restore(ScreenLayout layout);
    bool IsActive(string id);
    bool SetHdr(string id, bool on);
    bool UseBestRefresh(string id);
    List<AudioOutput> Sounds();
    string? CurrentSound();
    bool SetSound(string id);
    Guid? PowerPlan();
    bool SetPowerPlan(Guid plan);
    void KeepAwake(bool on);
}

public sealed class RealDesktop(Action<Action> onUi) : IDesktop
{
    public List<ScreenInfo> Screens() => Displays.List();
    public ScreenLayout Capture() => Displays.Capture();
    public void SwitchTo(string id, bool only) => Displays.SwitchTo(id, only);
    public bool Restore(ScreenLayout layout) => Displays.Restore(layout);
    public bool IsActive(string id) => Displays.IsActive(id);
    public bool SetHdr(string id, bool on) => Displays.SetHdr(id, on);
    public bool UseBestRefresh(string id) => Displays.UseBestRefresh(id);
    public List<AudioOutput> Sounds() => Audio.List();
    public string? CurrentSound() => Audio.DefaultId();
    public bool SetSound(string id) => Audio.SetDefault(id);
    public Guid? PowerPlan() => Proc.PowerPlan();
    public bool SetPowerPlan(Guid plan) => Proc.SetPowerPlan(plan);
    public void KeepAwake(bool on) => onUi(() => Proc.KeepAwake(on));
}

/// <summary>Watches for games, sets the PC up when one starts, and puts everything back afterwards.</summary>
public sealed class Engine(Store store, IDesktop desktop, ISpotter? spotter = null, ITv? tv = null)
{
    static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

    readonly SemaphoreSlim gate = new(1, 1);
    readonly HashSet<string> ignoreUntilClosed = new();
    /// <summary>Listed games that were already open when Backstage started. It asks about these instead of switching screens unannounced.</summary>
    readonly HashSet<string> openAtStart = new();
    /// <summary>Program files the user has said "not now" to. Forgotten when the program closes.</summary>
    readonly HashSet<string> declined = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>A game that isn't on the list, being followed because game mode was turned on by hand.</summary>
    GameEntry? guest;
    DateTime awaySince;
    TimeSpan awayWait;
    bool keepOn;
    readonly CancellationTokenSource stop = new();
    volatile bool awaitingLaunch;
    DateTime launchDeadline, lastSeen, screenMissingSince;
    int appsPutAway;
    bool tvSilent; // the TV was waited for in vain while Windows could see it, so there is no point waiting again

    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan LaunchPatience { get; init; } = TimeSpan.FromMinutes(4);
    public int ReopenGapMs { get; init; } = 600;
    public TimeSpan DoneAfter { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan TvPatience { get; init; } = TimeSpan.FromSeconds(20);

    public Phase Phase { get; private set; }
    public SessionRecord? Session { get; private set; }
    /// <summary>What is happening right now, in words.</summary>
    public string Status { get; private set; } = "";
    public event Action? Changed;
    public event Action<HistoryEntry>? Finished;
    public event Action<SessionRecord>? Started;

    /// <summary>The question waiting for an answer, if there is one.</summary>
    public Suggestion? Offer { get; private set; }
    public event Action? OfferChanged;

    Config Config => store.Config;

    void Say(string status) { Status = status; Changed?.Invoke(); }
    void Note(string note) { lock (Session!.Notes) Session.Notes.Add(note); }
    void Persist() { lock (Session!.Notes) store.SaveSession(Session); }

    // ---- Watching ----

    public void Watch()
    {
        foreach (var g in RunningGames(Proc.Snapshot()).Keys) openAtStart.Add(g.Id);
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try { await Tick(); }
                catch (Exception e) { Log.Write(e); }
                try { await Task.Delay(Phase == Phase.Playing ? Poll * 2 : Poll, stop.Token); } catch (OperationCanceledException) { }
            }
        });
    }

    public void StopWatching() => stop.Cancel();

    public void IgnoreIfRunning(GameEntry game)
    {
        if (PidsOf(game, Proc.Snapshot()).Count > 0) lock (ignoreUntilClosed) ignoreUntilClosed.Add(game.Id);
    }

    static List<int> PidsOf(GameEntry g, List<ProcItem> snapshot) => snapshot
        .Where(p => p.Name.Equals(g.ExeName, StringComparison.OrdinalIgnoreCase))
        // Some games hide their path from other programs. In that case the name has to do.
        .Where(p => Proc.PathOf(p.Pid) is not { } path || path.Equals(g.ExePath, StringComparison.OrdinalIgnoreCase))
        .Select(p => p.Pid).ToList();

    static bool IsRunning(string exe, List<ProcItem> snapshot) => PidsOf(new GameEntry { ExePath = exe }, snapshot).Count > 0;

    Dictionary<GameEntry, List<int>> RunningGames(List<ProcItem> snapshot)
    {
        GameEntry[] games; lock (Config) games = Config.Games.ToArray();
        return games.Where(g => g.ExePath != "").Select(g => (g, pids: PidsOf(g, snapshot))).Where(x => x.pids.Count > 0).ToDictionary(x => x.g, x => x.pids);
    }

    async Task Tick()
    {
        var snapshot = Proc.Snapshot();
        var running = RunningGames(snapshot);
        lock (ignoreUntilClosed) ignoreUntilClosed.RemoveWhere(id => running.Keys.All(g => g.Id != id));
        openAtStart.RemoveWhere(id => running.Keys.All(g => g.Id != id));
        lock (declined) declined.RemoveWhere(exe => !IsRunning(exe, snapshot));

        if (Phase == Phase.Idle)
        {
            if (Offer is { ByHand: false } open && !IsRunning(open.Exe, snapshot)) SetOffer(null); // closed before the question was answered
            GameEntry? next = null;
            if (!Config.Settings.Paused)
                lock (ignoreUntilClosed) next = running.Keys.FirstOrDefault(g => g.Enabled && !ignoreUntilClosed.Contains(g.Id) && !Declined(g.ExePath));
            if (Offer is { ByHand: true }) return;
            if (next == null) { LookForOthers(snapshot); return; }
            if (Config.Settings.AskFirst || openAtStart.Contains(next.Id)) SetOffer(new(true, next));
            else await StartAsync(next, launch: false);
            return;
        }
        if (Phase != Phase.Playing || Session is not { } s) return;

        WatchScreen(s);

        if (s.GameId == "")
        {
            // Game mode was turned on by hand. If a known game shows up, follow it.
            var joined = running.Keys.FirstOrDefault(g => g.Enabled);
            if (joined == null && guest == null && spotter?.Spot() is { } found)
            {
                GameEntry[] games; lock (Config) games = Config.Games.ToArray();
                joined = GameGuess.Listed(games, found.ExePath);
                if (joined != null && !joined.ExePath.Equals(found.ExePath, StringComparison.OrdinalIgnoreCase)) { joined.ExePath = found.ExePath; store.Save(); }
                if (joined == null) { guest = found; s.GameName = found.Name; lastSeen = DateTime.UtcNow; Persist(); Say(""); }
            }
            if (joined != null)
            {
                guest = null;
                s.GameId = joined.Id; s.GameName = joined.Name; lastSeen = DateTime.UtcNow;
                Persist(); Say("");
                return;
            }
            if (guest == null) { CheckIfDone(null, away: true); return; }
        }
        var current = guest ?? running.Keys.FirstOrDefault(g => g.Id == s.GameId);
        if (current != null && (guest == null || IsRunning(guest.ExePath, snapshot)))
        {
            lastSeen = DateTime.UtcNow; awaitingLaunch = false;
            CheckIfDone(current, away: !InFront(current));
            return;
        }
        if (awaitingLaunch)
        {
            if (DateTime.UtcNow < launchDeadline) return;
            Note($"{s.GameName} didn't start within {LaunchPatience.TotalMinutes:0} minutes, so everything was put back.");
            await EndAsync(gameClosed: true);
        }
        else if (DateTime.UtcNow - lastSeen > TimeSpan.FromSeconds(Config.Settings.GraceSeconds)) await EndAsync(gameClosed: true);
    }

    // ---- Asking ----

    bool Declined(string exe) { lock (declined) return declined.Contains(exe); }

    void SetOffer(Suggestion? s)
    {
        if (s == null ? Offer == null : Offer is { } o && o.TurnOn == s.TurnOn && o.Exe.Equals(s.Exe, StringComparison.OrdinalIgnoreCase)) return;
        Offer = s;
        OfferChanged?.Invoke();
    }

    /// <summary>Looks for a game the list doesn't cover: one that was never added, or one that now runs from a different file.</summary>
    void LookForOthers(List<ProcItem> snapshot)
    {
        if (!Config.Settings.NoticeNew || Offer != null || spotter?.Spot() is not { } found || Declined(found.ExePath) || !IsRunning(found.ExePath, snapshot)) return;
        GameEntry[] games; lock (Config) games = Config.Games.ToArray();
        if (GameGuess.Listed(games, found.ExePath) is not { } listed) { SetOffer(new(true, found, IsNew: true)); return; }
        if (listed.ExePath.Equals(found.ExePath, StringComparison.OrdinalIgnoreCase) || !listed.Enabled || Config.Settings.Paused) return;
        lock (ignoreUntilClosed) if (ignoreUntilClosed.Contains(listed.Id)) return;
        SetOffer(new(true, listed, CorrectExe: found.ExePath));
    }

    bool InFront(GameEntry g)
    {
        if (spotter == null) return true;
        if (spotter.FrontPath() is not { } front) return false;
        return front.Equals(g.ExePath, StringComparison.OrdinalIgnoreCase)
            || (GameGuess.FolderOf(front) is { } folder && folder.Equals(GameGuess.FolderOf(g.ExePath), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Asks about turning game mode off after a while without a game in front. It never turns off by itself, because a wrong guess would interrupt someone's game.</summary>
    void CheckIfDone(GameEntry? game, bool away)
    {
        if (Offer is { ByHand: true }) return;
        if (spotter == null || keepOn || !Config.Settings.AskWhenDone || !away) { awaySince = default; SetOffer(null); return; }
        if (awaySince == default) awaySince = DateTime.UtcNow;
        var gone = DateTime.UtcNow - awaySince;
        if (gone >= awayWait) SetOffer(new(false, game, AwayMinutes: Math.Max(1, (int)gone.TotalMinutes)));
    }

    /// <summary>Brings up the question that fits the moment. A controller can do this by accident, so nothing changes until it's answered.</summary>
    public void AskByHand()
    {
        if (Offer != null) return;
        if (Phase == Phase.Idle) SetOffer(new(true, RunningGames(Proc.Snapshot()).Keys.FirstOrDefault(g => g.Enabled), ByHand: true));
        else if (Phase == Phase.Playing) SetOffer(new(false, null, ByHand: true));
    }

    public async Task AnswerAsync(Suggestion asked, Reply reply)
    {
        if (!ReferenceEquals(asked, Offer)) return; // already answered or withdrawn
        SetOffer(null);
        if (asked.ByHand)
        {
            if (reply != Reply.Yes) return;
            if (asked.TurnOn) await StartAsync(asked.Game, launch: false); else await EndAsync();
            return;
        }
        if (!asked.TurnOn)
        {
            if (reply == Reply.Yes) await EndAsync();
            else if (reply == Reply.NoAnswer) { awayWait = (DateTime.UtcNow - awaySince) * 2; } // ask again, but later
            else keepOn = true;
            return;
        }
        var game = asked.Game!;
        if (reply is Reply.No or Reply.NoAnswer) { lock (declined) declined.Add(asked.Exe); return; }
        lock (Config)
        {
            if (asked.CorrectExe != null) game.ExePath = asked.CorrectExe;
            // "Never" keeps the game on the list, switched off, so it can be changed on the Games page.
            if (reply == Reply.Never) game.Enabled = false;
            if (asked.IsNew) Config.Games.Add(game);
        }
        store.Save();
        if (reply == Reply.Yes) await StartAsync(game, launch: false);
        else Changed?.Invoke();
    }

    /// <summary>If the play screen disappears mid-game, bring the other screens back instead of leaving you in the dark.</summary>
    void WatchScreen(SessionRecord s)
    {
        if (s.Layout == null || !s.OnlyScreen) return;
        if (desktop.IsActive(s.PlayScreen)) { screenMissingSince = default; return; }
        if (screenMissingSince == default) { screenMissingSince = DateTime.UtcNow; return; }
        if (DateTime.UtcNow - screenMissingSince < TimeSpan.FromSeconds(6)) return;
        desktop.Restore(s.Layout);
        s.Layout = null;
        Note("The play screen was turned off, so your other screens came back on.");
        Persist(); Say("");
    }

    // ---- Planning ----

    /// <summary>What happens to which app for this game: the Apps page, with the game's own differences on top.</summary>
    public List<AppRule> RulesFor(GameEntry? game)
    {
        if (game is { HandleApps: false }) return new();
        lock (Config)
        {
            var rules = Config.Apps.ToList();
            foreach (var own in game?.Apps ?? [])
            {
                var usual = rules.FirstOrDefault(r => r.Exe.Equals(own.Exe, StringComparison.OrdinalIgnoreCase));
                if (usual != null) rules.Remove(usual);
                rules.Add(new AppRule { Exe = own.Exe, Name = own.Name, Path = own.Path, Action = own.Action, Force = usual?.Force ?? false });
            }
            return rules.Where(r => r.Action != AppAction.Leave).ToList();
        }
    }

    public sealed record PlannedApp(AppRule Rule, RunningApp App, string? Skip);

    public List<PlannedApp> PlanApps(GameEntry? game, HashSet<int> keep)
    {
        var rules = RulesFor(game);
        if (rules.Count == 0) return new();
        var running = AppControl.Scan().ToDictionary(a => a.Exe, StringComparer.OrdinalIgnoreCase);
        return rules.Where(r => running.ContainsKey(r.Exe)).Select(r =>
        {
            var app = running[r.Exe];
            var skip = app.Pids.Any(keep.Contains) || (game != null && UsesLauncher(game, r.Exe)) ? "it's running your game"
                : app.FromService && r.Action == AppAction.Close ? "a Windows service runs it. Pause that service instead"
                : app.NeedsAdmin && !Proc.SelfElevated ? "it needs administrator rights" : null;
            return new PlannedApp(r, app, skip);
        }).ToList();
    }

    static bool UsesLauncher(GameEntry g, string exe) => exe.ToLowerInvariant() switch
    {
        "steam.exe" => g.Source == "Steam",
        "epicgameslauncher.exe" => g.Source == "Epic Games",
        "riotclientservices.exe" => g.ExePath.Contains(@"\Riot Games\", StringComparison.OrdinalIgnoreCase),
        "xboxpcapp.exe" => g.Source == "Xbox",
        _ => g.Launch.EndsWith("\\" + exe, StringComparison.OrdinalIgnoreCase),
    };

    /// <summary>The screen this game should use, or null to leave screens alone.</summary>
    public ScreenInfo? ScreenFor(GameEntry? game, List<ScreenInfo> screens)
    {
        var s = Config.Settings;
        if (game?.Screen == "leave" || (s.ScreenMode == ScreenMode.Leave && string.IsNullOrEmpty(game?.Screen))) return null;
        var id = string.IsNullOrEmpty(game?.Screen) ? s.ScreenId : game.Screen;
        return screens.FirstOrDefault(x => x.Id == id);
    }

    /// <summary>The name of the screen this game would switch to, or null if screens stay as they are.</summary>
    public string? PlayScreenName(GameEntry? game)
    {
        try { return ScreenFor(game, desktop.Screens())?.Name; }
        catch (InvalidOperationException e) { Log.Write(e); return null; }
    }

    public AudioOutput? SoundFor(ScreenInfo? screen)
    {
        var want = Config.Settings.Sound;
        if (want == "leave") return null;
        var all = desktop.Sounds();
        if (want != "match") return all.FirstOrDefault(a => a.Id == want);
        return screen == null ? null : all.FirstOrDefault(a => a.Name.StartsWith(screen.Name, StringComparison.OrdinalIgnoreCase));
    }

    // ---- Starting ----

    public async Task<bool> StartAsync(GameEntry? game, bool launch)
    {
        await gate.WaitAsync();
        try
        {
            if (Phase != Phase.Idle) return false;
            Phase = Phase.Starting;
            appsPutAway = 0; screenMissingSince = default;
            guest = null; keepOn = false; awaySince = default; awayWait = DoneAfter;
            SetOffer(null);
            Session = new SessionRecord { GameId = game?.Id ?? "", GameName = game?.Name ?? "", StartedAt = DateTime.Now, BootTime = BootTime() };
            Say("Getting ready");
            Persist();
            Started?.Invoke(Session);
            awaitingLaunch = launch;
            lastSeen = DateTime.UtcNow;
            await Task.Run(() => SetUp(game));

            if (launch && game != null)
            {
                Say($"Starting {game.Name}");
                launchDeadline = DateTime.UtcNow + LaunchPatience;
                var (file, args) = AppControl.Split(game.Launch != "" ? game.Launch : $"\"{game.ExePath}\"");
                try { Proc.Start(file, args, false); }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
                {
                    Note($"{game.Name} couldn't be started: {e.Message}");
                    launchDeadline = DateTime.UtcNow;
                }
            }
            lastSeen = DateTime.UtcNow;
            Phase = Phase.Playing;
            Say("");
            return true;
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Turns the TV on if it was set up for that, and gives it time to appear. If it never answers, setup carries on as it
    /// would without this, because a TV can be on and still not answer.
    /// </summary>
    void WakeTv(GameEntry? game)
    {
        var cfg = Config.Settings;
        if (tv == null || cfg.TvMac == "" || game?.Screen == "leave") return;
        if (cfg.ScreenMode == ScreenMode.Leave && string.IsNullOrEmpty(game?.Screen)) return;
        var id = string.IsNullOrEmpty(game?.Screen) ? cfg.ScreenId : game.Screen;
        if (id != cfg.TvScreenId) return;
        bool Listed() => desktop.Screens().Any(s => s.Id == id);

        var on = tv.Answers(cfg.TvMac, cfg.TvAddress);
        tv.Wake(cfg.TvMac, cfg.TvAddress); // some TVs answer while they're on standby, and waking one that's on does nothing
        if (on) tvSilent = false;
        if ((on || tvSilent) && Listed()) return;
        Say($"Turning on {cfg.TvName}");
        for (var until = DateTime.UtcNow + TvPatience; DateTime.UtcNow < until;)
        {
            Thread.Sleep(700);
            if (tv.Answers(cfg.TvMac, cfg.TvAddress) && Listed()) return;
            tv.Wake(cfg.TvMac, cfg.TvAddress);
        }
        tvSilent = Listed();
    }

    void SetUp(GameEntry? game)
    {
        var cfg = Config.Settings; var s = Session!;
        Try("keep the screen awake", () => { if (cfg.KeepAwake) desktop.KeepAwake(true); });

        Try("turn on the TV", () => WakeTv(game));

        ScreenInfo? screen = null;
        Try("switch screens", () =>
        {
            screen = ScreenFor(game, desktop.Screens());
            if (screen == null)
            {
                if (cfg.ScreenId != "" && cfg.ScreenMode != ScreenMode.Leave && game?.Screen != "leave") Note($"{cfg.ScreenName} wasn't connected, so your screens stayed as they were.");
                return;
            }
            Say($"Switching to {screen.Name}");
            s.Layout = desktop.Capture(); s.PlayScreen = screen.Id; s.OnlyScreen = cfg.ScreenMode != ScreenMode.Main;
            Persist();
            desktop.SwitchTo(screen.Id, s.OnlyScreen);
            Thread.Sleep(400);
            if (cfg.BestRefresh) desktop.UseBestRefresh(screen.Id);
            if (cfg.TurnOnHdr && desktop.Screens().FirstOrDefault(x => x.Id == screen.Id) is { HdrSupported: true, HdrOn: false })
            {
                s.HdrScreen = screen.Id; Persist();
                desktop.SetHdr(screen.Id, true);
            }
        });

        Try("change the sound output", () =>
        {
            if (SoundFor(screen) is not { } sound) return;
            // A TV's speakers can take a few seconds to appear after its picture does.
            for (var i = 0; i < 16 && !sound.Active; i++) { Thread.Sleep(500); sound = SoundFor(screen) ?? sound; }
            var before = desktop.CurrentSound();
            if (before == sound.Id) return;
            if (!sound.Active) { Note($"{sound.Name} wasn't available, so sound stayed where it was."); return; }
            s.PreviousSound = before; Persist();
            desktop.SetSound(sound.Id);
        });

        Try("change the power plan", () =>
        {
            if (!cfg.HighPerformance) return;
            var before = desktop.PowerPlan();
            if (before == null || before == HighPerformance || !desktop.SetPowerPlan(HighPerformance)) return;
            s.PreviousPowerPlan = before; Persist();
        });

        Try("put your apps away", () => PutAppsAway(game));
        Try("pause services", PauseServices);
    }

    void Try(string what, Action act)
    {
        try { act(); }
        catch (Exception e) { Log.Write(e); Note($"Couldn't {what}. {e.Message}"); Persist(); }
    }

    void PutAppsAway(GameEntry? game)
    {
        var s = Session!;
        var gamePids = game == null ? new() : PidsOf(game, Proc.Snapshot());
        var keep = AppControl.Lineage(gamePids.Append(Environment.ProcessId));
        var plan = PlanApps(game, keep);
        if (plan.Count > 0) Say($"Putting {plan.Count} {(plan.Count == 1 ? "app" : "apps")} away");
        foreach (var p in plan.Where(p => p.Skip != null)) Note($"{p.Rule.Name} stayed on because {p.Skip}.");

        var todo = plan.Where(p => p.Skip == null).ToList();
        var closing = todo.Where(p => p.Rule.Action == AppAction.Close).Select(p => (p, records: AppControl.Remember(p.App, p.Rule.Name))).ToList();
        lock (s.Notes) foreach (var c in closing) s.Closed.AddRange(c.records);
        Persist(); // written before anything closes

        Parallel.ForEach(closing, new ParallelOptions { MaxDegreeOfParallelism = 8 }, c =>
        {
            var outcome = AppControl.Close(c.p.App, c.p.Rule.Force, keep);
            lock (s.Notes)
            {
                if (outcome == CloseOutcome.Closed) { s.FreedBytes += c.p.App.Memory; appsPutAway++; return; }
                foreach (var r in c.records) s.Closed.Remove(r);
                s.Notes.Add(outcome == CloseOutcome.KeptOpen ? $"{c.p.Rule.Name} stayed open. It may have unsaved work." : $"{c.p.Rule.Name} couldn't be closed.");
            }
        });
        Persist();

        foreach (var p in todo.Where(p => p.Rule.Action == AppAction.SlowDown))
        {
            foreach (var pid in p.App.Pids)
            {
                var t = new TouchedProcess { Name = p.Rule.Name, Pid = pid, Start = Proc.StartTime(pid), Priority = Proc.PriorityOf(pid) };
                if (t.Priority == 0) continue;
                lock (s.Notes) s.Slowed.Add(t);
                Persist();
                Proc.SlowDown(pid);
            }
            appsPutAway++;
        }
        foreach (var p in todo.Where(p => p.Rule.Action == AppAction.Freeze))
        {
            lock (s.Notes) s.Frozen.AddRange(p.App.Pids.Select(pid => new TouchedProcess { Name = p.Rule.Name, Pid = pid, Start = Proc.StartTime(pid) }));
            Persist();
            foreach (var pid in p.App.Pids) if (Proc.Suspend(pid)) Proc.TrimMemory(pid);
            s.FreedBytes += Math.Max(0, p.App.Memory - p.App.Pids.Sum(Proc.Memory));
            appsPutAway++;
        }
        Persist();
    }

    void PauseServices()
    {
        ServiceRule[] rules; lock (Config) rules = Config.Services.ToArray();
        if (rules.Length == 0) return;
        if (!Proc.SelfElevated) { Note("Services stayed on because Backstage isn't running as administrator."); return; }
        Say("Pausing services");
        foreach (var r in rules)
        {
            try
            {
                using var sc = new ServiceController(r.Name);
                if (sc.Status != ServiceControllerStatus.Running || !sc.CanStop) continue;
                if (sc.DependentServices.Any(d => d.Status == ServiceControllerStatus.Running)) { Note($"{r.Title} stayed on because other services need it."); continue; }
                lock (Session!.Notes) Session.Services.Add(r);
                Persist();
                sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(8));
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or System.ServiceProcess.TimeoutException) { Note($"{r.Title} couldn't be paused."); }
        }
    }

    // ---- Restoring ----

    /// <summary>Ends game mode. If the game is still open it won't trigger again until its next start.</summary>
    public async Task EndAsync(bool gameClosed = false)
    {
        await gate.WaitAsync();
        try
        {
            if (Phase != Phase.Playing || Session == null) return;
            if (!gameClosed)
            {
                if (Session.GameId != "") lock (ignoreUntilClosed) ignoreUntilClosed.Add(Session.GameId);
                if (guest != null) lock (declined) declined.Add(guest.ExePath);
            }
            await RestoreCurrent(trusted: true, sameBoot: true);
        }
        finally { gate.Release(); }
    }

    /// <summary>Puts back a session that never ended properly, from a crash or a power cut.</summary>
    public async Task<bool> RecoverAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (Phase != Phase.Idle || store.LoadSession() is not { } s) { if (Phase == Phase.Idle) store.ClearSession(); return false; }
            Session = s;
            appsPutAway = s.Closed.Select(c => c.Exe).Concat(s.Frozen.Select(f => f.Name)).Concat(s.Slowed.Select(f => f.Name)).Distinct().Count();
            await RestoreCurrent(trusted: false, sameBoot: Math.Abs(s.BootTime - BootTime()) < 60);
            return true;
        }
        finally { gate.Release(); }
    }

    static long BootTime() => DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Environment.TickCount64 / 1000;

    async Task RestoreCurrent(bool trusted, bool sameBoot)
    {
        Phase = Phase.Restoring;
        awaitingLaunch = false;
        var s = Session!;
        await Task.Run(() =>
        {
            Try("let the screen sleep again", () => desktop.KeepAwake(false));
            // Wake frozen apps first. Windows tells every window about a screen change, and a frozen one can't answer.
            if (sameBoot)
            {
                foreach (var f in s.Frozen.Where(f => Proc.IsAlive(f.Pid, f.Start))) Proc.Resume(f.Pid);
                foreach (var f in s.Slowed.Where(f => Proc.IsAlive(f.Pid, f.Start))) Proc.SpeedUp(f.Pid, f.Priority);
            }
            RestoreScreens(s, sameBoot);
            if (s.PreviousPowerPlan is { } plan) Try("restore the power plan", () => desktop.SetPowerPlan(plan));

            // After a restart Windows has already started what belongs, so apps and services are left alone.
            if (!sameBoot) return;
            foreach (var r in s.Services)
                Try($"restart {r.Title}", () =>
                {
                    using var sc = new ServiceController(r.Name);
                    if (sc.Status == ServiceControllerStatus.Stopped) sc.Start();
                });

            var i = 0;
            foreach (var app in s.Closed)
            {
                Say($"Reopening {app.Name} ({++i} of {s.Closed.Count})");
                // An updater or the user may already have opened it again.
                if (s.Closed.Count(c => c.Exe == app.Exe) == 1 && AppControl.Scan(details: false).Any(a => a.Exe.Equals(app.Exe, StringComparison.OrdinalIgnoreCase))) continue;
                if (AppControl.Reopen(app, trusted) is { } problem) Note(problem);
                Thread.Sleep(ReopenGapMs); // spread out so they don't all fight for the disk at once
            }
        });

        var entry = new HistoryEntry
        {
            GameId = s.GameId, GameName = s.GameName, StartedAt = s.StartedAt, Minutes = Math.Max(0, (DateTime.Now - s.StartedAt).TotalMinutes),
            Apps = appsPutAway, FreedBytes = s.FreedBytes, Notes = s.Notes.ToList(),
        };
        if (trusted) store.AddHistory(entry); // an interrupted session's length isn't known
        store.ClearSession();
        Session = null; guest = null;
        SetOffer(null);
        Phase = Phase.Idle;
        Say("");
        if (trusted) Finished?.Invoke(entry);
    }

    void RestoreScreens(SessionRecord s, bool sameBoot)
    {
        Say("Bringing your screens back");
        if (s.HdrScreen is { } hdr) Try("turn HDR back off", () => desktop.SetHdr(hdr, false));
        if (s.Layout is { } layout && sameBoot) Try("restore your screens", () =>
        {
            if (!desktop.Restore(layout)) Note("Windows couldn't restore your screen layout. Press Win+P and choose Extend.");
        });
        if (s.PreviousSound is { } sound) Try("restore the sound output", () => { if (!desktop.SetSound(sound)) Note("The sound output couldn't be switched back."); });
    }

    /// <summary>Windows is shutting down mid-session: undo what would outlive the restart, and skip the rest.</summary>
    public void ShutdownRestore()
    {
        StopWatching();
        if (Session is not { } s || Phase is Phase.Idle) return;
        RestoreScreens(s, true);
        if (s.PreviousPowerPlan is { } plan) desktop.SetPowerPlan(plan);
        store.ClearSession();
    }

    // ---- Trying it out ----

    /// <summary>Switches picture and sound only, waits, then switches back. Nothing is closed.</summary>
    public async Task<string> TryScreenAsync(int seconds)
    {
        await gate.WaitAsync();
        try
        {
            if (Phase != Phase.Idle) return "Game mode is already on.";
            Phase = Phase.Starting;
            var s = Session = new SessionRecord { StartedAt = DateTime.Now, BootTime = BootTime(), GameName = "Screen test" };
            await Task.Run(() => Try("turn on the TV", () => WakeTv(null)));
            var screen = ScreenFor(null, desktop.Screens());
            if (screen == null)
            {
                store.ClearSession(); Session = null; Phase = Phase.Idle; Say("");
                return Config.Settings.ScreenId == "" || Config.Settings.ScreenMode == ScreenMode.Leave ? "Choose a screen to play on first." : $"{Config.Settings.ScreenName} isn't connected. Turn it on and try again.";
            }
            await Task.Run(() =>
            {
                Say($"Testing {screen.Name}");
                Try("switch screens", () =>
                {
                    s.Layout = desktop.Capture(); s.PlayScreen = screen.Id; Persist();
                    desktop.SwitchTo(screen.Id, Config.Settings.ScreenMode != ScreenMode.Main);
                });
                Try("change the sound output", () =>
                {
                    if (SoundFor(screen) is not { Active: true } sound) return;
                    var before = desktop.CurrentSound();
                    if (before == sound.Id) return;
                    s.PreviousSound = before; Persist();
                    desktop.SetSound(sound.Id);
                });
                for (var left = seconds; left > 0; left--) { Say($"Testing {screen.Name}. Switching back in {left}"); Thread.Sleep(1000); }
                RestoreScreens(s, true);
            });
            var notes = s.Notes;
            store.ClearSession(); Session = null; Phase = Phase.Idle; Say("");
            return notes.Count > 0 ? string.Join(" ", notes) : $"The test worked. {screen.Name} is ready to play on.";
        }
        finally { gate.Release(); }
    }
}

public static class Log
{
    public static string? File { get; set; }
    static readonly object Gate = new();
    public static void Write(Exception e)
    {
        if (File == null) return;
        lock (Gate)
        {
            try
            {
                if (System.IO.File.Exists(File) && new FileInfo(File).Length > 500_000) System.IO.File.Delete(File);
                System.IO.File.AppendAllText(File, $"{DateTime.Now:s} {e}\n\n");
            }
            catch (IOException) { }
        }
    }
}

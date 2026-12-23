using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using Backstage.Core;
using Backstage.Native;

namespace Backstage.UI;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    public void RaiseAll() => PropertyChanged?.Invoke(this, new(""));
}

public sealed record Choice(string Id, string Label) { public override string ToString() => Label; }

public sealed class GameVM(GameEntry entry, MainVM main) : Observable
{
    public GameEntry Entry => entry;
    public string Name => entry.Name;
    public ImageSource? Cover { get; private set; }
    public ImageSource? Icon { get; private set; }
    public string Initial => entry.Name == "" ? "?" : entry.Name[..1].ToUpperInvariant();
    public double Minutes { get; set; }
    public string Detail => (entry.Source is "" or "Folder" ? entry.ExeName : entry.Source) + (Minutes >= 1 ? $", played {Text.Duration(Minutes)}" : "") + (entry.HandleApps && entry.Apps.Count > 0 ? $", {Text.Count(entry.Apps.Count, "app")} set for this game" : "");
    public string PlayName => $"Play {entry.Name}";
    public bool Enabled { get => entry.Enabled; set { entry.Enabled = value; main.Save(); Raise(); } }
    public bool HandleApps { get => entry.HandleApps; set { entry.HandleApps = value; main.Save(); Raise(); } }
    public List<Choice> Screens => main.GameScreenChoices;
    public Choice? Screen
    {
        get => Screens.FirstOrDefault(c => c.Id == entry.Screen) ?? Screens.FirstOrDefault();
        set { if (value != null) { entry.Screen = value.Id; main.Save(); Raise(); } }
    }

    public void LoadArt()
    {
        Cover = Icons.FromFile(entry.Cover, 240);
        Icon = Icons.FromExe(entry.ExePath);
        RaiseAll();
    }
}

public sealed class AppVM(string exe, string path, MainVM main) : Observable
{
    static readonly string[] Labels = { "Leave on", "Close", "Freeze", "Slow down" };
    public string Exe => exe;
    public string Path => path;
    public string Name { get; init; } = "";
    public KnownApp? Known { get; } = Catalog.Find(exe);
    public ImageSource? Icon { get; private set; }
    public long Memory { get; set; }
    public bool Running { get; set; }
    public bool NeedsAdmin { get; set; }
    public bool FromService { get; set; }
    public bool HasWindow { get; set; }
    public string MemoryText => Running ? Text.Bytes(Memory) : "Not running";
    public string Note => (FromService ? "Run by a Windows service. To stop it, pause the service further down. " : NeedsAdmin && !Proc.SelfElevated ? "Needs administrator rights to change. " : "") + (Known?.Note ?? "");
    public bool HasNote => Note != "";
    public string[] Actions => Labels;
    AppRule? Rule => main.Store.Config.Apps.FirstOrDefault(r => r.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase));

    public int ActionIndex
    {
        get => (int)(Rule?.Action ?? AppAction.Leave);
        set
        {
            if (value < 0 || value == ActionIndex) return;
            Apply((AppAction)value);
            main.Save(); Raise(); Raise(nameof(ShowForce)); Raise(nameof(ShowFreezeWarning)); main.AppRulesChanged();
        }
    }
    /// <summary>Changes the rule without saving, so many can be changed at once.</summary>
    internal void Apply(AppAction action)
    {
        lock (main.Store.Config)
        {
            if (Rule is { } r) { if (action == AppAction.Leave) main.Store.Config.Apps.Remove(r); else r.Action = action; }
            else if (action != AppAction.Leave) main.Store.Config.Apps.Add(new AppRule { Exe = exe, Path = path, Name = Name, Action = action });
        }
    }

    bool selected;
    public bool Selected { get => selected; set { if (selected == value) return; selected = value; Raise(); main.SelectionChanged(); } }
    public string SelectName => $"Select {Name}";

    public bool Handled => ActionIndex != 0;
    /// <summary>Only apps with a window can be holding unsaved work.</summary>
    public bool ShowForce => ActionIndex == (int)AppAction.Close && (HasWindow || Force);
    /// <summary>Freezing a tool that listens to the keyboard or mouse makes every key press lag.</summary>
    public bool ShowFreezeWarning => ActionIndex == (int)AppAction.Freeze && Known?.NoFreeze == true;
    public bool Force { get => Rule?.Force ?? false; set { if (Rule is { } r) { r.Force = value; main.Save(); Raise(); } } }
    public void LoadIcon() { Icon = Icons.FromExe(path); Raise(nameof(Icon)); }
}

public sealed class ServiceVM(string name, string title, string note, bool running, MainVM main) : Observable
{
    public string Title => title;
    public string Note => note;
    public string State => running ? "Running" : "Stopped";
    public bool Pause
    {
        get => main.Store.Config.Services.Any(s => s.Name == name);
        set
        {
            lock (main.Store.Config)
            {
                main.Store.Config.Services.RemoveAll(s => s.Name == name);
                if (value) main.Store.Config.Services.Add(new ServiceRule { Name = name, Title = title });
            }
            main.Save(); Raise();
        }
    }
}

public sealed class MainVM : Observable
{
    public Store Store { get; }
    public Engine Engine { get; }
    public Settings S => Store.Config.Settings;

    public MainVM(Store store, Engine engine) { Store = store; Engine = engine; RefreshScreens(); RefreshGames(); }

    public void Save() { Store.Save(); Raise(nameof(Headline)); Raise(nameof(Subline)); }

    // ---- Screens and sound ----

    public List<ScreenInfo> Screens { get; private set; } = new();
    public List<Choice> GameScreenChoices { get; private set; } = new();
    public List<Choice> ScreenChoices { get; private set; } = new();
    public List<Choice> SoundChoices { get; private set; } = new();
    public Choice[] ModeChoices { get; } = { new("Only", "Turn my other screens off"), new("Main", "Keep my other screens on"), new("Leave", "Don't switch screens") };

    public void RefreshScreens(List<ScreenInfo>? use = null)
    {
        try { Screens = use ?? Displays.List(); }
        catch (InvalidOperationException e) { Log.Write(e); Screens = new(); }
        if (S.ScreenId == "" && Screens.FirstOrDefault(LooksLikeTv) is { } tv) { S.ScreenId = tv.Id; S.ScreenName = tv.Name; Store.Save(); }
        ScreenChoices = Screens.Select(s => new Choice(s.Id, Label(s))).ToList();
        if (S.ScreenId != "" && Screens.All(s => s.Id != S.ScreenId)) ScreenChoices.Add(new(S.ScreenId, $"{S.ScreenName} (not connected)"));
        GameScreenChoices = [new("", S.ScreenMode == ScreenMode.Leave ? "Don't switch (default)" : S.ScreenName == "" ? "Default screen" : $"{S.ScreenName} (default)"), new("leave", "Don't switch screens"), .. Screens.Select(s => new Choice(s.Id, Label(s)))];
        SoundChoices = [new("match", "Follow the screen"), new("leave", "Don't change it"), .. Audio.List().Select(a => new Choice(a.Id, a.Name))];
        RaiseAll();
    }

    static bool LooksLikeTv(ScreenInfo s) => System.Text.RegularExpressions.Regex.IsMatch(s.Name, @"\bTV\b|BRAVIA|OLED|QLED|SAMSUNG|TCL|HISENSE", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    static string Label(ScreenInfo s) => s.Active ? s.Name : $"{s.Name} (off)";

    public ScreenInfo? Chosen => Screens.FirstOrDefault(s => s.Id == S.ScreenId);
    public Choice? Screen
    {
        get => ScreenChoices.FirstOrDefault(c => c.Id == S.ScreenId);
        set { if (value != null) ChooseScreen(value.Id); }
    }
    public void ChooseScreen(string id)
    {
        if (Screens.FirstOrDefault(s => s.Id == id) is not { } s) return;
        S.ScreenId = s.Id; S.ScreenName = s.Name; Save(); RefreshScreens(Screens); foreach (var g in Games) g.RaiseAll();
    }
    public Choice? Mode { get => ModeChoices.First(c => c.Id == S.ScreenMode.ToString()); set { if (value != null) { S.ScreenMode = Enum.Parse<ScreenMode>(value.Id); Save(); RefreshScreens(Screens); foreach (var g in Games) g.RaiseAll(); } } }
    public Choice? Sound { get => SoundChoices.FirstOrDefault(c => c.Id == S.Sound) ?? SoundChoices.FirstOrDefault(); set { if (value != null) { S.Sound = value.Id; Save(); Raise(); } } }
    public string HdrNote => Chosen switch
    {
        null => "Choose a screen first.",
        { Active: false } => "Turned on when a game starts, if the screen supports it.",
        { HdrSupported: false } s => $"{s.Name} doesn't report HDR support.",
        { HdrOn: true } => "Already on, and will stay on.",
        _ => "On while you play, back off afterwards.",
    };
    public string RefreshNote
    {
        get
        {
            if (Chosen is not { Active: true } s) return "Uses the fastest rate the screen offers at its current resolution.";
            var best = Displays.BestRefresh(s.GdiName);
            return best > s.Hz + 1 ? $"{s.Name} is at {s.Hz:0} Hz now and can do {best} Hz." : $"{s.Name} is already at its fastest, {s.Hz:0} Hz.";
        }
    }

    // ---- Settings ----

    public bool TurnOnHdr { get => S.TurnOnHdr; set { S.TurnOnHdr = value; Save(); Raise(); } }
    public bool BestRefresh { get => S.BestRefresh; set { S.BestRefresh = value; Save(); Raise(); } }
    public bool KeepAwake { get => S.KeepAwake; set { S.KeepAwake = value; Save(); Raise(); } }
    public bool HighPerformance { get => S.HighPerformance; set { S.HighPerformance = value; Save(); Raise(); } }
    public Choice[] OpenChoices { get; } = { new("auto", "Turn game mode on"), new("ask", "Ask me first"), new("off", "Do nothing") };
    public Choice? WhenOpened
    {
        get => OpenChoices[S.Paused ? 2 : S.AskFirst ? 1 : 0];
        set { if (value != null) { S.Paused = value.Id == "off"; S.AskFirst = value.Id == "ask"; Save(); Raise(); } }
    }
    public bool NoticeNew { get => S.NoticeNew; set { S.NoticeNew = value; Save(); Raise(); } }
    public bool UsePad { get => S.UsePad; set { S.UsePad = value; Save(); Raise(); } }

    public string TvText => S.TvMac == "" ? "Set up" : S.TvName;
    public string TvNote => S.TvMac == "" ? "Wakes your TV over your home network when a game starts."
        : S.TvScreenId == S.ScreenId ? "Turns on when a game starts." : "Set up for a different screen from the one you play on now.";

    /// <summary>One thing at a time at the top of Home: a new version, or the question about checking for them.</summary>
    bool NewVersion => S.CheckUpdates == true && Updates.IsNewer(S.LatestVersion) && S.LatestVersion != S.SkippedVersion;
    public bool HasBanner => NewVersion || (S.CheckUpdates == null && HasGames);
    public string BannerTitle => NewVersion ? $"Backstage {S.LatestVersion} is available" : "Check for new versions?";
    public string BannerText => NewVersion ? $"You have {Updates.Mine}." : "Backstage can ask GitHub once a day and tell you when there's a new version. It won't download anything by itself.";
    public string BannerYes => NewVersion ? "See what's new" : "Check daily";
    public string BannerNo => NewVersion ? "Skip this version" : "No thanks";
    public string UpdateNote => $"Asks GitHub once a day. You have {Updates.Mine}.";
    public bool CheckUpdates => S.CheckUpdates == true;

    public List<AppVM> AllApps => allApps;

    /// <summary>Gives an app its own treatment for one game. Null goes back to whatever the Apps page says.</summary>
    public void SetGameApp(GameEntry game, AppVM app, AppAction? action)
    {
        lock (Store.Config)
        {
            game.Apps.RemoveAll(a => a.Exe.Equals(app.Exe, StringComparison.OrdinalIgnoreCase));
            if (action is { } a) game.Apps.Add(new AppRule { Exe = app.Exe, Name = app.Name, Path = app.Path, Action = a });
        }
        Save();
        foreach (var g in Games) if (g.Entry == game) g.RaiseAll();
    }

    public bool AskWhenDone { get => S.AskWhenDone; set { S.AskWhenDone = value; Save(); Raise(); } }
    public bool Notify { get => S.Notify; set { S.Notify = value; Save(); Raise(); } }
    public bool WithWindows { get => Startup_.Enabled; set { Startup_.Enabled = value; Raise(); } }
    public Choice[] GraceChoices { get; } = { new("5", "5 seconds"), new("10", "10 seconds"), new("30", "30 seconds"), new("60", "1 minute"), new("180", "3 minutes") };
    public Choice? Grace { get => GraceChoices.FirstOrDefault(c => c.Id == S.GraceSeconds.ToString()) ?? GraceChoices[1]; set { if (value != null) { S.GraceSeconds = int.Parse(value.Id); Save(); Raise(); } } }
    public string HotkeyText => S.Hotkey == "" ? "None" : S.Hotkey.Replace("+", " + ");
    public bool IsAdmin => Proc.SelfElevated;
    public bool NotAdmin => !Proc.SelfElevated;

    // ---- Home ----

    public bool Idle => Engine.Phase == Phase.Idle;
    public bool CanToggle => Engine.Phase is Phase.Idle or Phase.Playing;
    public string ToggleText => Engine.Phase is Phase.Idle or Phase.Starting ? "Start game mode" : "End game mode";

    public string Headline
    {
        get
        {
            var s = Engine.Session;
            if (Engine.Status != "" && Engine.Phase != Phase.Playing) return Engine.Status;
            if (s != null) return s.GameName == "" ? "Game mode is on" : $"Playing {s.GameName}";
            if (Store.Config.Games.Count == 0) return "Add the games you play";
            var parts = new List<string>();
            if (S.ScreenMode != ScreenMode.Leave && Chosen != null)
            {
                parts.Add($"{Chosen.Name} takes over");
                var others = Screens.Count(x => x.Active && x.Id != S.ScreenId);
                if (S.ScreenMode == ScreenMode.Only && others > 0) parts.Add(others == 1 ? "your other screen turns off" : $"{others} other screens turn off");
            }
            if (HandledCount > 0) parts.Add(HandledCount == 1 ? "1 app is put away" : $"{HandledCount} apps are put away");
            return parts.Count == 0 ? "Choose what happens when you play" : "When you play, " + Text.Join(parts);
        }
    }

    public string Subline
    {
        get
        {
            if (Engine.Session is { } s)
            {
                if (Engine.Phase != Phase.Playing) return "";
                string[] notes; lock (s.Notes) notes = s.Notes.ToArray();
                var apps = s.Closed.Select(c => c.Exe).Concat(s.Frozen.Select(f => f.Name)).Concat(s.Slowed.Select(f => f.Name)).Distinct().Count();
                var t = $"On for {Text.Duration((DateTime.Now - s.StartedAt).TotalMinutes)}. {(apps == 0 ? "No apps were put away." : $"{Text.Count(apps, "app")} put away, {Text.Bytes(s.FreedBytes)} freed.")}";
                return notes.Length == 0 ? t : t + "\n" + string.Join("\n", notes);
            }
            if (Store.Config.Games.Count == 0) return "Backstage sets up your PC when one of them starts and puts everything back when you quit.";
            if (S.Paused) return "Opening one of your games won't turn game mode on. Use the button or your shortcut.";
            if (HandledCount == 0) return "No background apps are chosen yet. Pick the ones you don't need on the Apps page.";
            return "Everything comes back when you quit.";
        }
    }

    public int HandledCount => Store.Config.Apps.Count(a => a.Action != AppAction.Leave);
    public bool NoGames => Store.Config.Games.Count == 0;
    public bool HasGames => !NoGames;

    public string LastSession
    {
        get
        {
            var h = Store.LoadHistory().LastOrDefault();
            return h == null ? "" : $"Last time: {(h.GameName == "" ? "game mode" : h.GameName)} for {Text.Duration(h.Minutes)}, {Text.Bytes(h.FreedBytes)} freed";
        }
    }

    public void EngineChanged() { foreach (var n in new[] { nameof(Idle), nameof(CanToggle), nameof(ToggleText), nameof(Headline), nameof(Subline), nameof(LastSession) }) Raise(n); }

    // ---- Games ----

    public ObservableCollection<GameVM> Games { get; } = new();

    public void RefreshGames()
    {
        var history = Store.LoadHistory();
        var played = history.GroupBy(h => h.GameId).ToDictionary(g => g.Key, g => g.Sum(h => h.Minutes));
        var last = history.GroupBy(h => h.GameId).ToDictionary(g => g.Key, g => g.Max(h => h.StartedAt));
        Games.Clear();
        foreach (var g in Store.Config.Games.OrderByDescending(g => last.GetValueOrDefault(g.Id)).ThenBy(g => g.Name)) Games.Add(new GameVM(g, this) { Minutes = played.GetValueOrDefault(g.Id) });
        var art = Games.ToArray();
        _ = Task.Run(() => { foreach (var g in art) g.LoadArt(); }); // pictures fill in after the page opens
        RaiseAll();
    }

    public int AddGames(IEnumerable<GameEntry> found)
    {
        var added = 0;
        lock (Store.Config)
            foreach (var g in found)
            {
                if (Store.Config.Games.Any(x => x.ExePath.Equals(g.ExePath, StringComparison.OrdinalIgnoreCase))) continue;
                Engine.IgnoreIfRunning(g);
                Store.Config.Games.Add(g); added++;
            }
        Store.Save(); RefreshGames();
        return added;
    }

    public void RemoveGame(GameEntry g) { lock (Store.Config) Store.Config.Games.Remove(g); Store.Save(); RefreshGames(); }

    // ---- Apps ----

    public ObservableCollection<AppVM> Handled { get; } = new();
    public ObservableCollection<AppVM> Others { get; } = new();
    public ObservableCollection<ServiceVM> Services { get; } = new();
    List<AppVM> allApps = new();
    string search = "";
    public string Search { get => search; set { search = value; Raise(); Arrange(); } }
    public bool HasHandled => Handled.Count > 0;
    public List<AppVM> Suggested => allApps.Where(a => a.Running && !a.Handled && a.Known?.Advice == Advice.Suggest && !a.FromService && !(a.NeedsAdmin && !Proc.SelfElevated)).ToList();
    public bool HasSuggestions => Suggested.Count > 0;
    public string SuggestText => $"{Text.Count(Suggested.Count, "app")} you probably don't need while playing";
    public string SuggestNames => Text.Join(Suggested.Select(a => a.Name).ToList()) + $". Together they use {Text.Bytes(Suggested.Sum(a => a.Memory))}.";

    public async Task RefreshApps()
    {
        var fresh = await Task.Run(() =>
        {
            var list = AppControl.Scan().Select(a => new AppVM(a.Exe, a.Path, this)
            { Name = AppControl.NameFor(a.Path, a.Exe), Memory = a.Memory, Running = true, NeedsAdmin = a.NeedsAdmin, FromService = a.FromService, HasWindow = a.HasWindow }).ToList();
            foreach (var r in Store.Config.Apps.ToArray())
                if (list.All(a => !a.Exe.Equals(r.Exe, StringComparison.OrdinalIgnoreCase))) list.Add(new AppVM(r.Exe, r.Path, this) { Name = r.Name });
            foreach (var a in list) a.LoadIcon();
            return list;
        });
        var picked = Selection.Select(a => a.Exe).ToHashSet(StringComparer.OrdinalIgnoreCase); // keep ticks when the list is re-read
        allApps = fresh;
        foreach (var a in allApps) a.Selected = picked.Contains(a.Exe);
        Arrange();
        SelectionChanged();
        var services = await Task.Run(() =>
        {
            var installed = System.ServiceProcess.ServiceController.GetServices();
            var rows = Catalog.Services.Join(installed, c => c.Name, i => i.ServiceName, (c, i) => new ServiceVM(c.Name, i.DisplayName, c.Note, i.Status == System.ServiceProcess.ServiceControllerStatus.Running, this)).ToList();
            foreach (var i in installed) i.Dispose();
            return rows;
        });
        Services.Clear(); foreach (var s in services) Services.Add(s);
    }

    void Arrange()
    {
        bool Match(AppVM a) => search == "" || a.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || a.Exe.Contains(search, StringComparison.OrdinalIgnoreCase);
        Fill(Handled, allApps.Where(a => a.Handled && Match(a)).OrderByDescending(a => a.Memory));
        Fill(Others, allApps.Where(a => !a.Handled && Match(a)).OrderByDescending(a => a.Memory));
        foreach (var n in new[] { nameof(HasHandled), nameof(HasSuggestions), nameof(SuggestText), nameof(SuggestNames), nameof(HandledCount), nameof(Headline), nameof(Subline), nameof(SelectHandledText), nameof(SelectOthersText) }) Raise(n);
    }

    // ---- Picking several at once ----

    public List<AppVM> Selection => allApps.Where(a => a.Selected).ToList();
    public bool HasSelection => allApps.Any(a => a.Selected);
    public string SelectionText => $"{Text.Count(Selection.Count, "app")} selected, {Text.Bytes(Selection.Sum(a => a.Memory))}";
    public string SelectHandledText => Handled.Count > 0 && Handled.All(a => a.Selected) ? "Select none" : "Select all";
    public string SelectOthersText => Others.Count > 0 && Others.All(a => a.Selected) ? "Select none" : "Select all";
    AppVM? anchor;

    internal void SelectionChanged() { foreach (var n in new[] { nameof(HasSelection), nameof(SelectionText), nameof(SelectHandledText), nameof(SelectOthersText) }) Raise(n); }

    /// <summary>Ticks or unticks one app. With Shift, everything between it and the last one clicked follows.</summary>
    public void Toggle(AppVM app, bool range)
    {
        var on = !app.Selected;
        var shown = Handled.Concat(Others).ToList();
        var from = anchor == null ? -1 : shown.FindIndex(a => a.Exe == anchor.Exe); var to = shown.IndexOf(app);
        if (range && from >= 0 && to >= 0) { on = shown[from].Selected; for (var i = Math.Min(from, to); i <= Math.Max(from, to); i++) shown[i].Selected = on; }
        else app.Selected = on;
        anchor = app;
    }

    /// <summary>Works on what the search is showing, so searching narrows it down.</summary>
    public void SelectAll(IEnumerable<AppVM> list) { var l = list.ToList(); var on = !l.All(a => a.Selected); foreach (var a in l) a.Selected = on; }
    public void ClearSelection() { foreach (var a in allApps) a.Selected = false; anchor = null; }

    /// <summary>Applies one choice to every ticked app. Returns a summary and a way to undo it.</summary>
    public (string Summary, Action Undo) ApplyToSelection(AppAction action)
    {
        var apps = Selection;
        var exes = apps.Select(a => a.Exe).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<AppRule> before;
        lock (Store.Config) before = Store.Config.Apps.Where(r => exes.Contains(r.Exe)).Select(r => new AppRule { Exe = r.Exe, Name = r.Name, Path = r.Path, Action = r.Action, Force = r.Force }).ToList();
        foreach (var a in apps) a.Apply(action);
        ClearSelection();
        Rearrange();

        var does = action switch { AppAction.Close => "will close", AppAction.Freeze => "will freeze", AppAction.SlowDown => "will slow down", _ => "will be left on" };
        var text = $"{Text.Count(apps.Count, "app")} {does} when you play.";
        var risky = action is AppAction.Close or AppAction.Freeze ? apps.Where(a => a.Known?.Advice == Advice.Keep).Select(a => a.Name).ToList() : [];
        if (risky.Count > 0) text += $" Best left on: {(risky.Count > 4 ? string.Join(", ", risky.Take(3)) + $" and {risky.Count - 3} more" : Text.Join(risky))}.";
        return (text, () =>
        {
            lock (Store.Config) { Store.Config.Apps.RemoveAll(r => exes.Contains(r.Exe)); Store.Config.Apps.AddRange(before); }
            Rearrange();
        });
    }

    void Rearrange() { Save(); foreach (var a in allApps) a.RaiseAll(); Arrange(); }

    static void Fill(ObservableCollection<AppVM> into, IEnumerable<AppVM> from)
    {
        var list = from.ToList();
        if (into.SequenceEqual(list)) return;
        into.Clear(); foreach (var a in list) into.Add(a);
    }

    public void AppRulesChanged() => System.Windows.Application.Current.Dispatcher.BeginInvoke(Arrange);

    public void AcceptSuggestions()
    {
        lock (Store.Config)
            foreach (var a in Suggested) Store.Config.Apps.Add(new AppRule { Exe = a.Exe, Path = a.Path, Name = a.Name, Action = a.Known!.Action });
        Rearrange();
    }

    /// <summary>Spells out exactly what would happen right now, without doing any of it.</summary>
    public List<string> Preview()
    {
        var lines = new List<string>();
        var screen = Engine.ScreenFor(null, Screens);
        if (screen != null)
        {
            var off = Screens.Where(s => s.Active && s.Id != screen.Id).Select(s => s.Name).ToList();
            lines.Add(S.ScreenMode == ScreenMode.Only && off.Count > 0 ? $"Switch to {screen.Name}. Turn off {Text.Join(off)}." : $"Make {screen.Name} the main screen.");
            if (!Displays.CanSwitch(screen.Id, S.ScreenMode == ScreenMode.Only)) lines.Add("Windows says that screen switch won't work right now. Check that the screen is on.");
            if (S.BestRefresh) lines.Add("Use the screen's fastest refresh rate.");
            if (S.TurnOnHdr && screen is { HdrSupported: true, HdrOn: false }) lines.Add("Turn on HDR.");
        }
        else lines.Add("Leave your screens as they are.");
        if (Engine.SoundFor(screen) is { } sound) lines.Add($"Play sound through {sound.Name}.");
        if (S.KeepAwake) lines.Add("Keep the screen from going to sleep.");
        if (S.HighPerformance) lines.Add("Use the High performance power plan.");
        var plan = Engine.PlanApps(null, new());
        foreach (var (action, verb) in new[] { (AppAction.Close, "Close"), (AppAction.Freeze, "Freeze"), (AppAction.SlowDown, "Slow down") })
        {
            var names = plan.Where(p => p.Skip == null && p.Rule.Action == action).Select(p => p.Rule.Name).ToList();
            if (names.Count > 0) lines.Add($"{verb} {Text.Join(names)}.");
        }
        foreach (var p in plan.Where(p => p.Skip != null)) lines.Add($"Leave {p.Rule.Name} on, because {p.Skip}.");
        if (Store.Config.Services.Count > 0) lines.Add(Proc.SelfElevated ? $"Pause {Text.Join(Store.Config.Services.Select(s => s.Title).ToList())}." : "Leave services on, because Backstage isn't running as administrator.");
        return lines;
    }
}

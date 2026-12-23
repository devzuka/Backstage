using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Backstage.Core;
using Backstage.Native;

namespace Backstage.UI;

public partial class MainWindow : Window
{
    readonly App app;
    readonly MainVM vm;
    readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(30) };
    readonly DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    Action? undo;
    bool capturingHotkey;

    public MainVM ViewModel => vm;

    public MainWindow(App app) : this(app, app.Store, app.Engine) { }

    public MainWindow(App app, Store store, Engine engine)
    {
        this.app = app;
        InitializeComponent();
        DataContext = vm = new MainVM(store, engine);
        Map.Chosen += id => { vm.ChooseScreen(id); DrawMap(); };
        Loaded += async (_, _) => { HookCaption(); DrawMap(); await vm.RefreshApps(); };
        engine.Changed += OnEngine;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplays;
        clock.Tick += (_, _) => vm.EngineChanged(); clock.Start();
        toastTimer.Tick += (_, _) => { toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };
        Closed += (_, _) =>
        {
            engine.Changed -= OnEngine;
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplays;
            clock.Stop(); toastTimer.Stop();
        };
    }

    void HookCaption()
    {
        ((Button)Tabs.Template.FindName("Min", Tabs)).Click += (_, _) => WindowState = WindowState.Minimized;
        ((Button)Tabs.Template.FindName("Close", Tabs)).Click += (_, _) => Close();
    }

    void OnEngine() => Dispatcher.BeginInvoke(() => { vm.EngineChanged(); DrawMap(); if (vm.Idle) vm.RefreshGames(); });
    void OnDisplays(object? s, EventArgs e) => Dispatcher.BeginInvoke(() => { vm.RefreshScreens(); DrawMap(); });

    public void DrawMap()
    {
        var s = vm.Engine.Session;
        Map.Show(vm.Screens, s is { PlayScreen: not "" } ? s.PlayScreen : vm.S.ScreenMode == ScreenMode.Leave ? "" : vm.S.ScreenId,
            vm.Engine.Phase == Phase.Playing && s?.Layout != null, s?.OnlyScreen ?? false);
    }

    async void Tabs_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != Tabs || !IsLoaded) return;
        if (Tabs.SelectedIndex == 0) { vm.EngineChanged(); DrawMap(); }
        if (Tabs.SelectedIndex == 2) await vm.RefreshApps();
    }

    // ---- Home ----

    void Toggle_Click(object sender, RoutedEventArgs e) => app.Toggle();

    void Play_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is GameVM g) Play(g.Entry);
    }

    async void Play(GameEntry g)
    {
        if (vm.Engine.Phase != Phase.Idle) { Say("Game mode is already on. End it first."); return; }
        await vm.Engine.StartAsync(g, launch: true);
    }

    async void Try_Click(object sender, RoutedEventArgs e) => Say(await vm.Engine.TryScreenAsync(10));

    async void Preview_Click(object sender, RoutedEventArgs e) => await ShowPreview();

    internal async Task ShowPreview()
    {
        var lines = await Task.Run(vm.Preview);
        OpenSheet("When a game starts", "Based on what's running now. Nothing has been changed.");
        foreach (var l in lines) SheetBody.Children.Add(new TextBlock { Text = l, TextWrapping = TextWrapping.Wrap, FontSize = 14.5, LineHeight = 21, Margin = new Thickness(0, 0, 0, 10) });
    }

    // ---- Games ----

    async void Find_Click(object sender, RoutedEventArgs e)
    {
        var b = (Button)sender; var label = b.Content; b.Content = "Looking"; b.IsEnabled = false;
        try
        {
            var found = await Task.Run(GameFinder.FindAll);
            var before = vm.Store.Config.Games.Select(g => g.Id).ToHashSet();
            var n = vm.AddGames(found);
            if (n == 0) Say(found.Count == 0 ? "No installed games found. Add one while it's running, or choose its file." : "No new games found. Everything installed is already here.");
            else Say($"{Text.Count(n, "game")} added.", () => { lock (vm.Store.Config) vm.Store.Config.Games.RemoveAll(g => !before.Contains(g.Id)); vm.Store.Save(); vm.RefreshGames(); });
        }
        finally { b.Content = label; b.IsEnabled = true; }
    }

    async void AddRunning_Click(object sender, RoutedEventArgs e)
    {
        var running = await Task.Run(() =>
        {
            var windows = Proc.Windows();
            return Proc.Snapshot().Where(p => windows.TryGetValue(p.Pid, out var w) && w.Any(x => x.UserFacing))
                .Select(p => Proc.PathOf(p.Pid) ?? "").Where(p => !Catalog.IsProtected(p)).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(p => (Path: p, Name: AppControl.NameFor(p, Path.GetFileName(p)), Size: Icons.FromExe(p))).OrderBy(p => p.Name).ToList();
        });
        OpenSheet("Which one is the game?", running.Count == 0 ? "Nothing with a window is open. Start the game, then come back here." : "Choose the game, not its launcher. Otherwise game mode stays on until the launcher closes.");
        foreach (var r in running)
        {
            var row = new DockPanel();
            row.Children.Add(new Image { Source = r.Size, Width = 28, Height = 28, Margin = new Thickness(0, 0, 14, 0) });
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = r.Name, Style = (Style)FindResource("Label") });
            text.Children.Add(new TextBlock { Text = Path.GetFileName(r.Path), Style = (Style)FindResource("Quiet") });
            row.Children.Add(text);
            var b = new Button { Content = row, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(3, 3, 3, 4), Background = (System.Windows.Media.Brush)FindResource("Raised") };
            b.Click += (_, _) => { Sheet.Visibility = Visibility.Collapsed; AddFile(r.Path, r.Name); };
            SheetBody.Children.Add(b);
        }
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.OpenFileDialog { Title = "Choose the game's program file", Filter = "Programs|*.exe" };
        if (d.ShowDialog(this) == true) AddFile(d.FileName, AppControl.NameFor(d.FileName, Path.GetFileName(d.FileName)));
    }

    void AddFile(string path, string name)
    {
        var n = vm.AddGames([new GameEntry { Name = name, ExePath = path }]);
        Say(n == 0 ? $"{name} is already in your games." : $"{name} added. Backstage will notice the next time it starts.");
    }

    void GameMenu_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not GameVM g) return;
        OpenSheet(g.Name, g.Entry.ExePath);

        TextBox Field(string label, string value, string hint)
        {
            SheetBody.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("Label"), Margin = new Thickness(2, 0, 0, 6) });
            var t = new TextBox { Text = value, Tag = hint, Background = (System.Windows.Media.Brush)FindResource("Base"), Margin = new Thickness(0, 0, 0, 14) };
            System.Windows.Automation.AutomationProperties.SetName(t, label);
            SheetBody.Children.Add(t);
            return t;
        }
        var name = Field("Name", g.Entry.Name, "Name");
        name.LostFocus += (_, _) => { if (name.Text.Trim() != "") { g.Entry.Name = name.Text.Trim(); vm.Save(); vm.RefreshGames(); } };
        var start = Field("Opens with", g.Entry.Launch, "The game itself");
        start.ToolTip = "A launcher or link to open when you press Play. Leave empty to open the game directly.";
        start.LostFocus += (_, _) => { g.Entry.Launch = start.Text.Trim().Trim('"'); vm.Save(); };

        var apps = new DockPanel { Margin = new Thickness(2, 0, 2, 16) };
        var check = new CheckBox { IsChecked = g.HandleApps }; DockPanel.SetDock(check, Dock.Right);
        System.Windows.Automation.AutomationProperties.SetName(check, "Put background apps away for this game");
        check.Click += (_, _) => g.HandleApps = check.IsChecked == true;
        apps.Children.Add(check);
        apps.Children.Add(new TextBlock { Text = "Put background apps away for this game", Style = (Style)FindResource("Label"), VerticalAlignment = VerticalAlignment.Center });
        SheetBody.Children.Add(apps);
        var choose = new Button { Content = "Choose apps for this game", Margin = new Thickness(0, 0, 0, 18), HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = g.HandleApps };
        choose.Click += (_, _) => ShowGameApps(g);
        check.Click += (_, _) => choose.IsEnabled = g.HandleApps;
        SheetBody.Children.Add(choose);

        var row = new WrapPanel();
        void Act(string text, Action act) { var b = new Button { Content = text, Margin = new Thickness(0, 0, 10, 6) }; b.Click += (_, _) => act(); row.Children.Add(b); }
        Act("Add desktop shortcut", () => { MakeShortcut(g.Entry); Sheet.Visibility = Visibility.Collapsed; Say($"Shortcut added. It sets up your PC, then starts {g.Entry.Name}."); });
        Act("Remove from Backstage", () =>
        {
            Sheet.Visibility = Visibility.Collapsed; vm.RemoveGame(g.Entry);
            Say($"{g.Entry.Name} removed.", () => vm.AddGames([g.Entry]));
        });
        SheetBody.Children.Add(row);
    }

    /// <summary>Every app, with what happens to it for this one game. "As usual" follows the Apps page.</summary>
    internal void ShowGameApps(GameVM g)
    {
        OpenSheet($"Apps for {g.Name}", "Change an app here and only this game is affected. The rest follow the Apps page.");
        string[] names = ["Leave on", "Close", "Freeze", "Slow down"];
        AppRule? Own(AppVM a) => g.Entry.Apps.FirstOrDefault(r => r.Exe.Equals(a.Exe, StringComparison.OrdinalIgnoreCase));
        // Apps chosen for this game may not be running now, so they're added from the saved list.
        var known = vm.AllApps.Concat(g.Entry.Apps.Where(r => vm.AllApps.All(a => !a.Exe.Equals(r.Exe, StringComparison.OrdinalIgnoreCase))).Select(r => new AppVM(r.Exe, r.Path, vm) { Name = r.Name }));
        foreach (var a in known.OrderByDescending(a => Own(a) != null).ThenByDescending(a => a.Handled).ThenByDescending(a => a.Memory).ToList())
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var pick = new ComboBox { Width = 190, ItemsSource = names.Prepend($"As usual ({names[a.ActionIndex].ToLowerInvariant()})").ToList(), SelectedIndex = Own(a) is { } o ? (int)o.Action + 1 : 0, VerticalAlignment = VerticalAlignment.Center };
            System.Windows.Automation.AutomationProperties.SetName(pick, $"{a.Name} during {g.Name}");
            DockPanel.SetDock(pick, Dock.Right); row.Children.Add(pick);
            if (a.Icon == null) a.LoadIcon();
            row.Children.Add(new Image { Source = a.Icon, Width = 26, Height = 26, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center });
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
            text.Children.Add(new TextBlock { Text = a.Name, Style = (Style)FindResource("Label") });
            var warn = new TextBlock { Text = "Freezing this can make your keyboard or mouse lag.", Style = (Style)FindResource("Quiet"), Foreground = (System.Windows.Media.Brush)FindResource("Warn") };
            void Warn() => warn.Visibility = pick.SelectedIndex == (int)AppAction.Freeze + 1 && a.Known?.NoFreeze == true ? Visibility.Visible : Visibility.Collapsed;
            Warn(); text.Children.Add(warn); row.Children.Add(text);
            pick.SelectionChanged += (_, _) => { vm.SetGameApp(g.Entry, a, pick.SelectedIndex <= 0 ? null : (AppAction)(pick.SelectedIndex - 1)); Warn(); };
            SheetBody.Children.Add(row);
        }
    }

    // ---- The TV ----

    TextBlock Line(string text, string style = "Quiet", double below = 14) => new() { Text = text, Style = (Style)FindResource(style), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, below) };

    async void Tv_Click(object sender, RoutedEventArgs e) { if (vm.S.TvMac == "") await FindTv(); else ShowTv(); }

    internal void ShowTv()
    {
        OpenSheet(vm.S.TvName, "This TV turns on when a game that uses its screen starts.");
        SheetBody.Children.Add(Line("If it doesn't turn on", "Label", 4));
        SheetBody.Children.Add(Line("TVs only listen for this if you allow it. On an LG TV, open Settings, find TV On With Mobile and switch on Turn on via Wi-Fi. You need this even if the TV uses a cable. Other brands have a similar setting, often called Wake on LAN."));
        var row = new WrapPanel();
        void Act(string text, Action act) { var b = new Button { Content = text, Margin = new Thickness(0, 0, 10, 6) }; b.Click += (_, _) => act(); row.Children.Add(b); }
        Act("Test", async () =>
        {
            var (mac, address) = (vm.S.TvMac, vm.S.TvAddress);
            await Task.Run(() => new Tv().Wake(mac, address));
            Say("Sent. If your TV was off, it should turn on in a few seconds.");
        });
        Act("Choose another TV", async () => await FindTv());
        Act("Stop turning it on", () => { UseTv("", "", ""); Sheet.Visibility = Visibility.Collapsed; Say("Backstage won't turn your TV on any more."); });
        SheetBody.Children.Add(row);
    }

    void UseTv(string name, string address, string mac)
    {
        vm.S.TvName = name; vm.S.TvAddress = address; vm.S.TvMac = mac; vm.S.TvScreenId = mac == "" ? "" : vm.S.ScreenId;
        vm.Save(); vm.RaiseAll();
    }

    async Task FindTv()
    {
        if (vm.S.ScreenId == "") { Say("Choose the screen you play on first."); return; }
        OpenSheet("Find your TV", "Turn your TV on and make sure it's on the same network as this PC.");
        var turn = sheetTurn;
        var looking = Line("Looking for TVs"); SheetBody.Children.Add(looking);
        var found = await Tv.FindAsync();
        if (turn != sheetTurn || Sheet.Visibility != Visibility.Visible) return; // closed or moved on while it was looking
        ShowTvs(found);
    }

    internal void ShowTvs(List<TvDevice> found)
    {
        SheetBody.Children.Clear();
        SheetBody.Children.Add(Line(found.Count == 0 ? "No TVs answered. Check that the TV is on and connected to your network, then try again." : $"Which one is {vm.S.ScreenName}? Speakers and streaming boxes can show up here too."));
        foreach (var t in found)
        {
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = t.Name, Style = (Style)FindResource("Label") });
            text.Children.Add(new TextBlock { Text = t.Address, Style = (Style)FindResource("Quiet") });
            var b = new Button { Content = text, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(14, 9, 14, 9), Margin = new Thickness(3, 0, 3, 7) };
            b.Click += (_, _) => { UseTv(t.Name, t.Address, t.Mac); ShowTv(); };
            SheetBody.Children.Add(b);
        }
        SheetBody.Children.Add(new TextBlock { Text = "Or type its MAC address", Style = (Style)FindResource("Label"), Margin = new Thickness(2, 12, 0, 2) });
        SheetBody.Children.Add(Line("It's in the TV's network settings.", below: 8));
        var line = new DockPanel();
        var use = new Button { Content = "Use this address", Margin = new Thickness(10, 0, 0, 0) }; DockPanel.SetDock(use, Dock.Right);
        var box = new TextBox { Tag = "AA:BB:CC:DD:EE:FF", Background = (System.Windows.Media.Brush)FindResource("Base") };
        System.Windows.Automation.AutomationProperties.SetName(box, "MAC address");
        use.Click += (_, _) =>
        {
            if (Tv.TidyMac(box.Text) is not { } mac) { Say("That isn't a MAC address. It should look like AA:BB:CC:DD:EE:FF."); return; }
            UseTv(vm.S.ScreenName, "", mac); ShowTv();
        };
        line.Children.Add(use); line.Children.Add(box); SheetBody.Children.Add(line);
        if (found.Count == 0) { var again = new Button { Content = "Try again", Margin = new Thickness(0, 16, 0, 0), HorizontalAlignment = HorizontalAlignment.Left }; again.Click += async (_, _) => await FindTv(); SheetBody.Children.Add(again); }
    }

    // ---- New versions ----

    async void BannerYes_Click(object sender, RoutedEventArgs e)
    {
        if (vm.S.CheckUpdates == true) { Proc.Start(Updates.Page, "", false); return; }
        await SetUpdates(true);
    }

    async void BannerNo_Click(object sender, RoutedEventArgs e)
    {
        if (vm.S.CheckUpdates == true) { vm.S.SkippedVersion = vm.S.LatestVersion; vm.Save(); vm.RaiseAll(); }
        else { await SetUpdates(false); Say("Backstage won't check. You can change this in Settings."); }
    }

    async void Updates_Click(object sender, RoutedEventArgs e) => await SetUpdates(((CheckBox)sender).IsChecked == true);

    async Task SetUpdates(bool on)
    {
        vm.S.CheckUpdates = on; vm.S.SkippedVersion = ""; vm.Save(); vm.RaiseAll();
        if (!on) return;
        if (!await app.CheckForUpdatesAsync()) Say("Couldn't reach GitHub. Backstage will try again later.");
        else if (!Updates.IsNewer(vm.S.LatestVersion)) Say("You have the newest version.");
        else Say($"Backstage {vm.S.LatestVersion} is available. See Home.");
    }

    static void MakeShortcut(GameEntry g)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        var safe = string.Concat(g.Name.Split(Path.GetInvalidFileNameChars()));
        dynamic link = shell.CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), safe + ".lnk"));
        link.TargetPath = Environment.ProcessPath; link.Arguments = "--play " + g.Id; link.IconLocation = g.ExePath + ",0"; link.Description = $"Play {g.Name} with Backstage";
        link.Save();
    }

    // ---- Apps and settings ----

    void Suggest_Click(object sender, RoutedEventArgs e)
    {
        var added = vm.Suggested.Select(a => a.Exe).ToHashSet();
        vm.AcceptSuggestions();
        Say($"{Text.Count(added.Count, "app")} will close when you play.", async () =>
        { lock (vm.Store.Config) vm.Store.Config.Apps.RemoveAll(a => added.Contains(a.Exe)); vm.Save(); await vm.RefreshApps(); });
    }

    static bool Shift => Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

    void Tick_Click(object sender, RoutedEventArgs e)
    {
        var box = (CheckBox)sender;
        if (box.DataContext is AppVM a) vm.Toggle(a, Shift);
        box.GetBindingExpression(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty)?.UpdateTarget();
    }

    // Clicking anywhere on a row that isn't a control picks it too.
    void AppRow_Down(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is AppVM a) { vm.Toggle(a, Shift); e.Handled = true; }
    }

    void SelectAll_Click(object sender, RoutedEventArgs e) => vm.SelectAll((string)((Button)sender).Tag == "handled" ? vm.Handled : vm.Others);
    void ClearSelection_Click(object sender, RoutedEventArgs e) => vm.ClearSelection();

    void Bulk_Click(object sender, RoutedEventArgs e)
    {
        var (summary, undoIt) = vm.ApplyToSelection((AppAction)int.Parse((string)((Button)sender).Tag));
        Say(summary, undoIt);
    }

    async void Admin_Click(object sender, RoutedEventArgs e) => await app.RestartAsAdminAsync();

    void Hotkey_Click(object sender, RoutedEventArgs e) { capturingHotkey = true; HotkeyButton.Content = "Press the keys"; }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (capturingHotkey)
        {
            e.Handled = true;
            if (e.Key == Key.Escape) { StopCapture(); return; }
            if (Hotkey.Describe(e) is not { } combo) return;
            var old = vm.S.Hotkey;
            if (app.SetHotkey(combo)) { vm.S.Hotkey = combo; vm.Save(); Say($"Shortcut set to {vm.HotkeyText}."); }
            else { app.SetHotkey(old); Say($"{combo.Replace("+", " + ")} is already used by another app. Try a different one."); }
            StopCapture();
            return;
        }
        if (e.Key == Key.Escape && Sheet.Visibility == Visibility.Visible) { Sheet.Visibility = Visibility.Collapsed; e.Handled = true; }
        else if (Tabs.SelectedIndex == 2 && Sheet.Visibility != Visibility.Visible && e.OriginalSource is not ComboBoxItem and not ComboBox { IsDropDownOpen: true })
        {
            if (e.Key == Key.Escape && vm.HasSelection) { vm.ClearSelection(); e.Handled = true; }
            else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control && e.OriginalSource is not TextBox) { vm.SelectAll(vm.Handled.Concat(vm.Others)); e.Handled = true; }
        }
        base.OnPreviewKeyDown(e);
    }

    void StopCapture()
    {
        capturingHotkey = false;
        HotkeyButton.SetBinding(ContentProperty, new System.Windows.Data.Binding(nameof(MainVM.HotkeyText)));
        vm.RaiseAll();
    }

    // ---- Sheet and messages ----

    int sheetTurn;

    void OpenSheet(string title, string text)
    {
        sheetTurn++;
        SheetTitle.Text = title; SheetText.Text = text; SheetBody.Children.Clear();
        Sheet.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(() => SheetClose.Focus(), DispatcherPriority.Input);
    }
    void SheetClose_Click(object sender, RoutedEventArgs e) { SheetClose.Focus(); Sheet.Visibility = Visibility.Collapsed; }
    void Sheet_Backdrop(object sender, MouseButtonEventArgs e) { SheetClose.Focus(); Sheet.Visibility = Visibility.Collapsed; }
    void Sheet_Inside(object sender, MouseButtonEventArgs e) => e.Handled = true;

    void Say(string text, Action? undoAction = null)
    {
        ToastText.Text = text; undo = undoAction;
        ToastAction.Visibility = undoAction == null ? Visibility.Collapsed : Visibility.Visible;
        Toast.Visibility = Visibility.Visible;
        toastTimer.Stop(); toastTimer.Start();
    }
    void ToastAction_Click(object sender, RoutedEventArgs e) { Toast.Visibility = Visibility.Collapsed; undo?.Invoke(); }
}

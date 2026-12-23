using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Backstage.Core;
using Backstage.Native;

namespace Backstage.UI;

/// <summary>
/// A small question in the corner of the screen being used. It never takes the keyboard away from the game,
/// so the shortcut is the way to say yes without a mouse.
/// </summary>
public partial class Popup : Window
{
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] static extern nint GetStyle(IntPtr h, int i);
    [DllImport("user32", EntryPoint = "SetWindowLongPtrW")] static extern nint SetStyle(IntPtr h, int i, nint v);
    [DllImport("user32")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int height, uint flags);
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr h, out Proc.Box b);
    [DllImport("dwmapi")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);

    readonly DispatcherTimer patience = new() { Interval = TimeSpan.FromSeconds(1) };
    int left = 25;
    bool answered;

    public event Action<Reply>? Answered;

    /// <param name="hotkey">The shortcut, or "" if there isn't one.</param>
    /// <param name="padButtons">What to hold on the controller, or "" if none is connected.</param>
    public Popup(Suggestion s, Engine engine, string hotkey, string padButtons = "")
    {
        InitializeComponent();
        var name = s.Game?.Name ?? "";
        var ways = new List<string>();
        if (hotkey != "") ways.Add($"press {hotkey.Replace("+", " + ")}");
        if (padButtons != "") ways.Add($"hold {padButtons} on your controller");
        var how = ways.Count == 0 ? "" : $"\nTo turn it {(s.TurnOn ? "on" : "off")}, {string.Join(" or ", ways)}.";
        if (s.TurnOn)
        {
            Heading.Text = s.ByHand ? "Turn on game mode?" : $"{name} is open";
            Body_.Text = ((s.ByHand ? "" : "Turn on game mode?") + WhatHappens(s.Game, engine) + (s.IsNew ? " Backstage will add this game to your list." : "") + how).Trim();
            if (s.ByHand) Never.Visibility = Visibility.Collapsed;
            Yes.Content = "Turn on"; No.Content = "Not now";
        }
        else
        {
            var time = Text.Count(s.AwayMinutes, "minute");
            Heading.Text = s.ByHand ? "Turn off game mode?" : s.Game == null ? "Still playing?" : $"Done playing {name}?";
            Body_.Text = (s.ByHand ? "Your screens and apps will come back." : s.Game == null ? $"Game mode is on, but Backstage hasn't seen a game for {time}." : $"The game is still open, but you haven't been in it for {time}.") + how;
            Yes.Content = "Turn off"; No.Content = "Keep it on";
            Never.Visibility = Visibility.Collapsed;
        }
        Icon_.Source = s.Exe == "" ? null : Icons.FromExe(s.Exe);
        if (Icon_.Source == null) Icon_.Visibility = Visibility.Collapsed;

        patience.Tick += (_, _) => { if (!IsMouseOver && --left <= 0) Answer(Reply.NoAnswer); };
        Closed += (_, _) => patience.Stop();
    }

    /// <summary>" LG TV takes over and 6 apps are put away."</summary>
    static string WhatHappens(GameEntry? game, Engine engine)
    {
        var parts = new List<string>();
        if (engine.PlayScreenName(game) is { } screen) parts.Add($"{screen} takes over");
        var apps = engine.RulesFor(game).Count;
        if (apps > 0) parts.Add(apps == 1 ? "1 app is put away" : $"{apps} apps are put away");
        return parts.Count == 0 ? "" : $" {Text.Join(parts)}.";
    }

    /// <summary>Shows it in the bottom right corner of the screen that has the window being used.</summary>
    public void Appear()
    {
        var area = Proc.FrontWorkArea();
        var h = new WindowInteropHelper(this).EnsureHandle();
        SetStyle(h, -20, GetStyle(h, -20) | 0x08000000 | 0x80); // never activates, not in Alt+Tab
        var round = 2; DwmSetWindowAttribute(h, 33, ref round, 4);
        SetWindowPos(h, 0, area.L + 40, area.T + 40, 0, 0, 0x1 | 0x4 | 0x10); // move there first, so it's sized for that screen's scaling
        Show();
        void Place()
        {
            if (!GetWindowRect(h, out var b)) return;
            SetWindowPos(h, -1, area.R - (b.R - b.L) - 24, area.B - (b.B - b.T) - 24, 0, 0, 0x1 | 0x10);
        }
        Place();
        SizeChanged += (_, _) => Dispatcher.BeginInvoke(Place);
        patience.Start();
    }

    void Answer(Reply r)
    {
        if (answered) return;
        answered = true;
        Answered?.Invoke(r);
        Close();
    }

    void Yes_Click(object sender, RoutedEventArgs e) => Answer(Reply.Yes);
    void No_Click(object sender, RoutedEventArgs e) => Answer(Reply.No);
    void Never_Click(object sender, RoutedEventArgs e) => Answer(Reply.Never);
}

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Backstage.Native;

namespace Backstage.UI;

/// <summary>
/// The user's real desk, drawn to scale. The screen games will use is lit; click another to choose it.
/// While playing, the screens that are switched off go dark.
/// </summary>
public sealed class ScreenMap : Canvas
{
    public event Action<string>? Chosen;
    const double Gap = 10, Foot = 14;
    List<ScreenInfo> screens = new();
    string chosen = "";
    bool playing, solo;

    public ScreenMap() => SizeChanged += (_, _) => Draw();

    public void Show(List<ScreenInfo> list, string chosenId, bool isPlaying, bool only)
    {
        // Mid-game Windows only reports the play screen, so keep drawing the desk as it was.
        if (!isPlaying || screens.Count == 0) screens = list;
        (chosen, playing, solo) = (chosenId, isPlaying, only);
        Draw();
    }

    Brush Res(string key) => (Brush)FindResource(key);

    void Draw()
    {
        Children.Clear();
        if (ActualWidth < 50 || ActualHeight < 50 || screens.Count == 0) return;
        var boxes = Layout();
        var right = boxes.Max(b => b.Rect.Right); var bottom = boxes.Max(b => b.Rect.Bottom);
        var scale = Math.Min(ActualWidth / right, (ActualHeight - Foot) / bottom);
        var left = ActualWidth - right * scale + Gap; var top = (ActualHeight - Foot - bottom * scale) / 2; // sits against the right edge

        foreach (var (s, r) in boxes)
        {
            var lit = s.Id == chosen; var dark = playing && solo && !lit;
            var w = Math.Max(54, r.Width * scale - Gap); var h = Math.Max(40, r.Height * scale - Gap);
            var x = left + r.X * scale; var y = top + r.Y * scale;
            var ink = lit ? Res("OnLamp") : dark ? Res("Line") : Res("Ink");

            var face = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6) };
            face.Children.Add(new TextBlock { Text = s.Name, Foreground = ink, FontFamily = (FontFamily)FindResource("Display"), FontWeight = FontWeights.Bold, FontSize = lit ? 18 : 14, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap });
            var detail = dark || !s.Active ? "Off" : w > 110 ? $"{s.Width} × {s.Height}, {s.Hz:0} Hz{(s.HdrOn ? ", HDR" : "")}" : $"{s.Hz:0} Hz";
            face.Children.Add(new TextBlock { Text = detail, Foreground = lit ? ink : dark ? ink : Res("Muted"), FontSize = 12.5, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });

            var button = new Button
            {
                Width = w, Height = h, Padding = new Thickness(0), Content = face, IsEnabled = !playing,
                Background = lit ? Res("Lamp") : dark || !s.Active ? Res("Base") : Res("Raised"),
                ToolTip = playing ? null : lit ? "Games play here" : $"Play games on {s.Name}",
                Style = (Style)FindResource("ScreenTile"),
            };
            AutomationProperties.SetName(button, $"{s.Name}, {detail}{(lit ? ", games play here" : "")}");
            button.Click += (_, _) => Chosen?.Invoke(s.Id);
            SetLeft(button, x); SetTop(button, y);
            Children.Add(button);

            var foot = new Rectangle { Width = Math.Min(w * 0.36, 90), Height = 5, RadiusX = 2.5, RadiusY = 2.5, Fill = lit ? Res("Lamp") : Res("Raised"), IsHitTestVisible = false };
            SetLeft(foot, x + (w - foot.Width) / 2); SetTop(foot, y + h + 5);
            Children.Add(foot);
        }
    }

    /// <summary>Desktop positions, shifted to start at zero. Screens that are off sit at the right-hand end.</summary>
    List<(ScreenInfo Screen, Rect Rect)> Layout()
    {
        var on = screens.Where(s => s.Active).ToList();
        var dx = on.Count == 0 ? 0 : on.Min(s => s.X); var dy = on.Count == 0 ? 0 : on.Min(s => s.Y);
        var list = on.Select(s => (s, new Rect(s.X - dx, s.Y - dy, s.Width, s.Height))).ToList();
        foreach (var s in screens.Where(s => !s.Active))
            list.Add((s, new Rect(list.Count == 0 ? 0 : list.Max(b => b.Item2.Right), 0, s.Width, s.Height)));
        return list;
    }
}

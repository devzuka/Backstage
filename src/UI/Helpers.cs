using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Backstage.UI;

public static class Text
{
    public static string Bytes(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):0.0} GB" : $"{b / (double)(1L << 20):0} MB";
    public static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";
    public static string Duration(double minutes) => minutes < 1 ? "under a minute" : minutes < 60 ? $"{(int)minutes} min" : $"{(int)(minutes / 60)} h {(int)(minutes % 60)} min";

    /// <summary>"a", "a and b", "a, b and c"</summary>
    public static string Join(IReadOnlyList<string> parts) =>
        parts.Count < 2 ? string.Concat(parts) : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
}

public static class Icons
{
    [DllImport("shell32", CharSet = CharSet.Unicode)] static extern int SHDefExtractIconW(string file, int index, uint flags, out IntPtr large, IntPtr small, uint size);
    [DllImport("user32")] static extern bool DestroyIcon(IntPtr h);

    public static ImageSource? FromExe(string path)
    {
        if (!File.Exists(path) || SHDefExtractIconW(path, 0, 0, out var h, 0, 64) != 0 || h == 0) return null;
        try { var img = Imaging.CreateBitmapSourceFromHIcon(h, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); img.Freeze(); return img; }
        catch (COMException) { return null; }
        finally { DestroyIcon(h); }
    }

    public static ImageSource? FromFile(string path, int width)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var b = new BitmapImage();
            b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.DecodePixelWidth = width; b.UriSource = new Uri(path); b.EndInit(); b.Freeze();
            return b;
        }
        catch (Exception e) when (e is NotSupportedException or IOException) { return null; }
    }
}

/// <summary>One system-wide keyboard shortcut.</summary>
public sealed class Hotkey : IDisposable
{
    [DllImport("user32")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint key);
    [DllImport("user32")] static extern bool UnregisterHotKey(IntPtr h, int id);
    readonly HwndSource source;

    public Hotkey(Action pressed)
    {
        source = new HwndSource(new HwndSourceParameters("BackstageHotkey") { ParentWindow = -3, WindowStyle = 0 });
        source.AddHook((IntPtr _, int msg, IntPtr _, IntPtr _, ref bool handled) => { if (msg == 0x312) { handled = true; pressed(); } return 0; });
    }

    public bool Register(string combo)
    {
        UnregisterHotKey(source.Handle, 1);
        if (combo == "") return true;
        uint mods = 0x4000; Key key = Key.None;
        foreach (var part in combo.Split('+'))
            switch (part)
            {
                case "Ctrl": mods |= 2; break;
                case "Alt": mods |= 1; break;
                case "Shift": mods |= 4; break;
                default: Enum.TryParse(part, out key); break;
            }
        return key != Key.None && RegisterHotKey(source.Handle, 1, mods, (uint)KeyInterop.VirtualKeyFromKey(key));
    }

    /// <summary>Turns a key press into "Ctrl+Alt+G". Null until a full combination is held.</summary>
    public static string? Describe(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.Tab) return null;
        var m = Keyboard.Modifiers;
        if ((m & (ModifierKeys.Control | ModifierKeys.Alt)) == 0) return null;
        var parts = new List<string>();
        if (m.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (m.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (m.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        parts.Add(key.ToString());
        return string.Join("+", parts);
    }

    public void Dispose() { UnregisterHotKey(source.Handle, 1); source.Dispose(); }
}

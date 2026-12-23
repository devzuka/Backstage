using System.Text.RegularExpressions;
using Backstage.Native;
using Microsoft.Win32;

namespace Backstage.Core;

/// <summary>Looks at what's on screen and decides whether it's a game. Tests swap this for a fake.</summary>
public interface ISpotter
{
    /// <summary>The game in front, once it has been there long enough to be sure. Null if there isn't one.</summary>
    GameEntry? Spot();
    /// <summary>The program in front right now.</summary>
    string? FrontPath();
}

/// <summary>A question for the user: turn game mode on for this game, or turn it off because they seem done.</summary>
/// <param name="ByHand">Brought up with a controller, so it stays until it is answered or times out.</param>
/// <param name="CorrectExe">Set when a listed game turned out to run from a different file than the one saved.</param>
public sealed record Suggestion(bool TurnOn, GameEntry? Game, bool IsNew = false, string? CorrectExe = null, int AwayMinutes = 0, bool ByHand = false)
{
    public string Exe => CorrectExe ?? Game?.ExePath ?? "";
}

public enum Reply { Yes, No, Never, NoAnswer }

/// <summary>
/// The rules for telling a game from other programs. They use only the program's path, its window and its graphics card use.
/// Backstage never opens a game's memory or looks at its modules, because anti-cheat software may object to that.
/// </summary>
public static partial class GameGuess
{
    public readonly record struct Facts(string Path, bool WindowsSaysGame, bool FullScreen, double Gpu);

    // Full screen and heavy on the graphics card, but not games.
    static readonly HashSet<string> Others = new(StringComparer.OrdinalIgnoreCase)
    {
        "RobloxStudioBeta", "vlc", "mpv", "mpvnet", "mpc-hc", "mpc-hc64", "mpc-be64", "PotPlayerMini64", "kodi", "Plex", "Plex HTPC", "Stremio", "stremio-shell-ng", "Netflix",
        "obs64", "POWERPNT", "Moonlight", "mstsc", "blender", "Unity", "Resolve", "Photoshop", "Photos", "ApplicationFrameHost", "Video.UI",
        "ui32", "ui64", "vrmonitor", "vrserver", "vrcompositor", "vrdashboard", "steamtours",
    };

    [GeneratedRegex(@"^.*\\(?:steamapps\\common|[^\\]*games)\\[^\\]+(?=\\)", RegexOptions.IgnoreCase)] private static partial Regex InGameFolder();

    /// <summary>The game's own folder, such as "...\steamapps\common\Hades". Null if the path isn't in a folder that holds games.</summary>
    public static string? FolderOf(string exe) => InGameFolder().Match(exe) is { Success: true } m ? m.Value : null;

    /// <summary>False for anything that is known to be something else, whatever it looks like on screen.</summary>
    public static bool CouldBe(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return !Catalog.IsProtected(path) && Catalog.Find(Path.GetFileName(path)) == null && !Others.Contains(name) && !Catalog.NotAGame.IsMatch(name);
    }

    public static bool IsGame(Facts f) => CouldBe(f.Path)
        && (f.WindowsSaysGame || (FolderOf(f.Path) != null && (f.FullScreen || f.Gpu >= 5)) || (f.FullScreen && f.Gpu >= 30));

    /// <summary>Finds a listed game that is the same game as this file, even if an update moved it or the wrong file was saved.</summary>
    public static GameEntry? Listed(IEnumerable<GameEntry> games, string exe)
    {
        var all = games.ToList(); var folder = FolderOf(exe);
        return all.FirstOrDefault(g => g.ExePath.Equals(exe, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(g => folder != null && folder.Equals(FolderOf(g.ExePath), StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(g => g.ExeName.Equals(Path.GetFileName(exe), StringComparison.OrdinalIgnoreCase) && !File.Exists(g.ExePath));
    }
}

public sealed class Spotter : ISpotter
{
    const int Sure = 3; // looks in a row
    int candidate, seen;
    bool windowsSays;
    GameEntry? answer;
    GpuMeter? gpu;

    public string? FrontPath() => Proc.Front() is { Pid: > 0 } f ? Proc.PathOf(f.Pid) : null;

    public GameEntry? Spot()
    {
        var front = Proc.Front();
        if (front.Pid <= 0 || front.Pid == Environment.ProcessId || Proc.PathOf(front.Pid) is not { } path || !GameGuess.CouldBe(path)) { Forget(); return null; }
        if (front.Pid != candidate)
        {
            Forget();
            candidate = front.Pid; windowsSays = WindowsKnows(path);
        }
        if (answer != null) return answer;
        var use = windowsSays ? 0 : (gpu ??= new GpuMeter()).Percent(front.Pid);
        if (!GameGuess.IsGame(new(path, windowsSays, front.FullScreen, use))) { seen = 0; return null; }
        if (++seen < Sure) return null;
        gpu?.Dispose(); gpu = null;
        return answer = Describe(path, front.Title);
    }

    void Forget() { candidate = 0; seen = 0; answer = null; gpu?.Dispose(); gpu = null; }

    /// <summary>Windows keeps its own list of the games it has seen, for Game Bar.</summary>
    internal static bool WindowsKnows(string path)
    {
        try
        {
            using var all = Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore\Children");
            foreach (var id in all?.GetSubKeyNames() ?? [])
            {
                using var k = all!.OpenSubKey(id);
                if (k?.GetValue("MatchedExeFullPath") is string p && p.Equals(path, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return false;
    }

    /// <summary>Takes the name, cover and store link from the installed games when it can.</summary>
    internal static GameEntry Describe(string path, string title)
    {
        if (GameGuess.FolderOf(path) is { } folder && GameFinder.FindAll().FirstOrDefault(g => folder.Equals(GameGuess.FolderOf(g.ExePath), StringComparison.OrdinalIgnoreCase)) is { } known)
        {
            known.ExePath = path;
            return known;
        }
        var file = Path.GetFileName(path);
        // Minecraft and other Java games all run as javaw.exe, so only the window says which one it is.
        var name = file.StartsWith("java", StringComparison.OrdinalIgnoreCase) && title != "" ? title : AppControl.NameFor(path, file);
        return new GameEntry { Name = name, ExePath = path };
    }
}

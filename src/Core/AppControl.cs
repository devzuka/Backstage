using System.Diagnostics;
using System.Text.RegularExpressions;
using Backstage.Native;
using Microsoft.Win32;

namespace Backstage.Core;

/// <summary>A running program together with its helper processes.</summary>
public sealed class RunningApp
{
    public required string Exe { get; init; }
    public required string Path { get; init; }
    public List<int> Pids { get; } = new();
    public long Memory { get; set; }
    public bool HasWindow { get; set; }
    public bool NeedsAdmin { get; set; }
    /// <summary>Run by a third-party Windows service. Only that service can start it again properly.</summary>
    public bool FromService { get; set; }
}

public enum CloseOutcome { Closed, KeptOpen, Failed }

public static partial class AppControl
{
    static readonly int MySession = Proc.SessionOf(Environment.ProcessId);

    /// <summary>
    /// Groups the user's processes into apps. Helpers in the same folder, and embedded browser processes,
    /// count towards the app that started them.
    /// </summary>
    public static List<RunningApp> Scan(bool details = true)
    {
        var all = Proc.Snapshot();
        var byPid = all.ToDictionary(p => p.Pid);
        var paths = new Dictionary<int, string>();
        string PathFor(int pid)
        {
            if (!paths.TryGetValue(pid, out var p)) paths[pid] = p = Proc.PathOf(pid) ?? "";
            return p;
        }

        var apps = new Dictionary<string, RunningApp>(StringComparer.OrdinalIgnoreCase);
        var windows = details ? Proc.Windows() : null;
        foreach (var p in all)
        {
            if (p.Pid < 8 || Proc.SessionOf(p.Pid) != MySession) continue;
            var path = PathFor(p.Pid);
            if (Catalog.IsProtected(path)) continue;

            var owner = p; var ownerPath = path;
            for (var hops = 0; hops < 12 && byPid.TryGetValue(owner.Parent, out var up) && up.Pid != owner.Pid; hops++)
            {
                var upPath = PathFor(up.Pid);
                if (Catalog.IsProtected(upPath) || !Belongs(path, upPath)) break;
                if (Proc.StartTime(up.Pid) > Proc.StartTime(owner.Pid)) break; // the parent's id was reused by something newer
                owner = up; ownerPath = upPath;
            }
            var exe = System.IO.Path.GetFileName(ownerPath);
            if (IsWebView(exe)) continue; // its host is a Windows component
            if (!apps.TryGetValue(exe, out var app)) apps[exe] = app = new RunningApp { Exe = exe, Path = ownerPath };
            app.Pids.Add(p.Pid);
            if (!details) continue;
            app.Memory += Proc.Memory(p.Pid);
            app.HasWindow |= windows!.TryGetValue(p.Pid, out var w) && w.Any(x => x.UserFacing);
            app.NeedsAdmin |= !Proc.CanControl(p.Pid);
            app.FromService |= byPid.TryGetValue(owner.Parent, out var starter) && Proc.SessionOf(starter.Pid) == 0
                && PathFor(starter.Pid) is var sp && sp != "" && !sp.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase)
                && Proc.StartTime(starter.Pid) <= Proc.StartTime(owner.Pid);
        }
        return apps.Values.ToList();
    }

    static bool IsWebView(string exe) => exe.Equals("msedgewebview2.exe", StringComparison.OrdinalIgnoreCase);

    static bool Belongs(string child, string parent)
    {
        if (child.Contains(@"\steamapps\", StringComparison.OrdinalIgnoreCase) && !parent.Contains(@"\steamapps\", StringComparison.OrdinalIgnoreCase)) return false;
        if (IsWebView(System.IO.Path.GetFileName(child))) return true;
        var dir = System.IO.Path.GetDirectoryName(parent) ?? "";
        // A folder like C:\Program Files is too broad to mean "same app".
        return dir.Count(c => c == '\\') >= 2 && child.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The game and everything that started it. Closing any of these could take the game down.</summary>
    public static HashSet<int> Lineage(IEnumerable<int> gamePids)
    {
        var byPid = Proc.Snapshot().ToDictionary(p => p.Pid);
        var keep = new HashSet<int>();
        foreach (var pid in gamePids)
            for (var cur = pid; cur > 4 && keep.Add(cur) && byPid.TryGetValue(cur, out var p);) cur = p.Parent;
        return keep;
    }

    /// <summary>Records how to reopen an app. Call this before closing it.</summary>
    public static List<ClosedApp> Remember(RunningApp app, string name)
    {
        var windows = Proc.Windows();
        bool Facing(int pid) => windows.TryGetValue(pid, out var w) && w.Any(x => x.UserFacing);
        var pids = app.Pids.ToHashSet();
        var roots = Proc.Snapshot()
            .Where(p => pids.Contains(p.Pid) && !pids.Contains(p.Parent) && p.Name.Equals(app.Exe, StringComparison.OrdinalIgnoreCase))
            .Select(p => (p.Pid, Args: ArgsOf(Proc.CommandLine(p.Pid) ?? "", app.Path)))
            .Where(p => !p.Args.Contains("--type=")) // an app's internal helper, not something to reopen
            .OrderBy(p => Proc.StartTime(p.Pid)).ToList();
        if (roots.Count == 0) roots.Add((app.Pids[0], ""));
        // Several separate windows of one program each come back. Otherwise the first process speaks for the app.
        var pick = roots.Where(r => Facing(r.Pid)).DistinctBy(r => r.Args).Take(5).ToList();
        if (pick.Count == 0) pick.Add(roots[0]);

        return pick.Select(r =>
        {
            var tray = !app.HasWindow;
            return new ClosedApp
            {
                Exe = app.Exe, Name = name, Path = app.Path, AppId = Proc.AppIdOf(r.Pid), Elevated = Proc.IsElevated(r.Pid),
                Args = tray && StartupArgs(app.Path) is { } s ? s : r.Args, // tray apps come back the quiet way they start with Windows
                Minimized = tray,
            };
        }).ToList();
    }

    /// <summary>Splits "C:\\folder\\app.exe" --option into its two parts. Plain paths and links pass through whole.</summary>
    public static (string File, string Args) Split(string command)
    {
        var end = command.StartsWith('"') ? command.IndexOf('"', 1) : -1;
        return end < 0 ? (command, "") : (command[1..end], command[(end + 1)..].Trim());
    }

    internal static string ArgsOf(string commandLine, string path)
    {
        var s = commandLine.TrimStart();
        if (s.StartsWith('"')) { var end = s.IndexOf('"', 1); return end < 0 ? "" : s[(end + 1)..].Trim(); }
        if (path != "" && s.StartsWith(path, StringComparison.OrdinalIgnoreCase)) return s[path.Length..].Trim();
        var space = s.IndexOf(' ');
        return space < 0 ? "" : s[(space + 1)..].Trim();
    }

    static string? StartupArgs(string path)
    {
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            foreach (var n in key?.GetValueNames() ?? [])
                if (key!.GetValue(n) is string cmd && cmd.Contains(path, StringComparison.OrdinalIgnoreCase)) return ArgsOf(cmd, path);
        }
        return null;
    }

    /// <summary>
    /// Asks an app to save and exit, the same way Windows does before a restart. Apps with only a tray icon are
    /// ended if they ignore that. Apps still showing a window are left open unless forced, because that
    /// usually means unsaved work.
    /// </summary>
    public static CloseOutcome Close(RunningApp app, bool force, HashSet<int> keep, int patienceMs = 5000)
    {
        var pids = app.Pids.Where(p => !keep.Contains(p)).Select(p => (Pid: p, Start: Proc.StartTime(p))).ToList();
        if (pids.Count == 0) return CloseOutcome.KeptOpen;
        var windows = Proc.Windows();
        var mine = pids.SelectMany(p => windows.GetValueOrDefault(p.Pid) ?? []).ToList();

        var asked = new List<IntPtr>(); var refused = false;
        foreach (var w in mine.OrderByDescending(w => w.UserFacing))
        {
            var answer = Proc.AskToClose(w.Handle);
            asked.Add(w.Handle);
            if (answer != true && w.UserFacing) { refused = true; break; }
        }
        if (refused && !force) { foreach (var h in asked) Proc.CancelClose(h); return CloseOutcome.KeptOpen; }
        foreach (var w in mine) Proc.TellToClose(w.Handle);
        foreach (var w in mine.Where(w => w.UserFacing)) Proc.CloseWindow(w.Handle);

        List<(int Pid, long Start)> Alive() => pids.Where(p => Proc.IsAlive(p.Pid, p.Start)).ToList();
        var clock = Stopwatch.StartNew();
        var wait = mine.Count == 0 ? 0 : patienceMs;
        while (Alive().Count > 0 && clock.ElapsedMilliseconds < wait) Thread.Sleep(100);

        var left = Alive();
        if (left.Count == 0) return CloseOutcome.Closed;
        if (!force)
        {
            var now = Proc.Windows();
            if (left.Any(p => now.GetValueOrDefault(p.Pid)?.Any(w => w.UserFacing) == true)) return CloseOutcome.KeptOpen;
        }
        foreach (var p in left) Proc.Kill(p.Pid);
        for (var i = 0; i < 30 && Alive().Count > 0; i++) Thread.Sleep(50);
        return Alive().Count == 0 ? CloseOutcome.Closed : CloseOutcome.Failed;
    }

    /// <summary>Reopens an app. Returns a note for the user if it couldn't be done.</summary>
    public static string? Reopen(ClosedApp app, bool trusted)
    {
        try
        {
            if (app.AppId != null) { Proc.Start($@"shell:AppsFolder\{app.AppId}", "", true); return null; }
            if (!File.Exists(app.Path)) return $"{app.Name} has moved or been removed, so it wasn't reopened.";
            if (app.Elevated && Proc.SelfElevated && trusted)
            {
                // It really was running as administrator a moment ago, and this record never left memory.
                using var _ = Process.Start(new ProcessStartInfo(app.Path, app.Args) { UseShellExecute = true, WorkingDirectory = System.IO.Path.GetDirectoryName(app.Path)!, WindowStyle = ProcessWindowStyle.Minimized });
                return null;
            }
            Proc.Start(app.Path, app.Args, app.Minimized);
            return null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return $"{app.Name} didn't reopen: {e.Message}";
        }
    }

    static readonly Dictionary<string, string> BetterNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PowerToys.exe"] = "PowerToys", ["Microsoft.CmdPal.UI.exe"] = "Command Palette", ["Microsoft.CmdPal.Ext.PowerToys.exe"] = "Command Palette add-on",
        ["OVRServer_x64.exe"] = "Oculus VR", ["DSATray.exe"] = "Intel Driver Assistant", ["IDMan.exe"] = "Internet Download Manager",
    };

    public static string NameFor(string path, string exe)
    {
        if (BetterNames.TryGetValue(exe, out var better)) return better;
        try
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            foreach (var n in new[] { v.FileDescription, v.ProductName })
                if (!string.IsNullOrWhiteSpace(n) && n.Length is > 1 and < 48 && !n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    return Trademark().Replace(n, "").Split(" - ")[0].Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return System.IO.Path.GetFileNameWithoutExtension(exe);
    }

    [GeneratedRegex("[®™©]")] private static partial Regex Trademark();
}

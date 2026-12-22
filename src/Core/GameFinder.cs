using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Backstage.Core;

/// <summary>Finds installed games from the usual stores and game folders. Reads only what is already on disk.</summary>
public static partial class GameFinder
{
    // Things Steam lists as installed that aren't games.
    static readonly HashSet<string> NotGames = new() { "228980", "250820", "431960", "993090", "1070560", "1391110", "1628350", "1493710", "2180100" };

    public static List<GameEntry> FindAll()
    {
        var found = new List<GameEntry>();
        foreach (var source in new Func<IEnumerable<GameEntry>>[] { Steam, Epic, Gog, Xbox, Folders })
        {
            try { found.AddRange(source()); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException or System.Xml.XmlException) { }
        }
        return found.Where(g => g.ExePath != "").DistinctBy(g => g.ExePath, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Name).ToList();
    }

    static IEnumerable<GameEntry> Steam()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        if (key?.GetValue("SteamPath") is not string root) yield break;
        root = root.Replace('/', '\\');
        var list = Path.Combine(root, @"steamapps\libraryfolders.vdf");
        if (!File.Exists(list)) yield break;
        var libraries = Vdf("path").Matches(File.ReadAllText(list)).Select(m => m.Groups[1].Value.Replace(@"\\", @"\")).Append(root).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var lib in libraries)
        {
            var apps = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(apps)) continue;
            foreach (var file in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
            {
                var text = File.ReadAllText(file);
                string Get(string k) => Vdf(k).Match(text).Groups[1].Value;
                var id = Get("appid"); var name = Get("name");
                if (NotGames.Contains(id) || name.StartsWith("Proton") || name.StartsWith("Steam Linux")) continue;
                yield return new GameEntry
                {
                    Name = name, Source = "Steam", Launch = $"steam://rungameid/{id}",
                    ExePath = PickExe(Path.Combine(apps, "common", Get("installdir")), name), Cover = SteamCover(root, id),
                };
            }
        }
    }

    static Regex Vdf(string key) => new($"\"{key}\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase);

    static string SteamCover(string root, string id)
    {
        var cache = Path.Combine(root, @"appcache\librarycache");
        var flat = Path.Combine(cache, $"{id}_library_600x900.jpg");
        if (File.Exists(flat)) return flat;
        var dir = Path.Combine(cache, id);
        if (!Directory.Exists(dir)) return "";
        return new[] { "library_600x900.jpg", "library_capsule.jpg" }.SelectMany(n => Directory.EnumerateFiles(dir, n, SearchOption.AllDirectories)).FirstOrDefault() ?? "";
    }

    static IEnumerable<GameEntry> Epic()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Epic\EpicGamesLauncher\Data\Manifests");
        if (!Directory.Exists(dir)) yield break;
        foreach (var file in Directory.EnumerateFiles(dir, "*.item"))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            string Get(string k) => doc.RootElement.TryGetProperty(k, out var v) ? v.ToString() : "";
            if (Get("bIsApplication") == "False" || Get("InstallLocation") == "") continue;
            var name = Get("DisplayName");
            var exe = PickExe(Get("InstallLocation"), name);
            if (exe == "" && Get("LaunchExecutable") != "") exe = Path.GetFullPath(Path.Combine(Get("InstallLocation"), Get("LaunchExecutable")));
            yield return new GameEntry
            {
                Name = name, Source = "Epic Games", ExePath = exe,
                Launch = $"com.epicgames.launcher://apps/{Get("CatalogNamespace")}%3A{Get("CatalogItemId")}%3A{Get("AppName")}?action=launch&silent=true",
            };
        }
    }

    static IEnumerable<GameEntry> Gog()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games");
        foreach (var id in key?.GetSubKeyNames() ?? [])
        {
            using var g = key!.OpenSubKey(id);
            if (g?.GetValue("exe") is string exe && File.Exists(exe))
                yield return new GameEntry { Name = g.GetValue("gameName") as string ?? Path.GetFileNameWithoutExtension(exe), ExePath = exe, Source = "GOG" };
        }
    }

    static IEnumerable<DriveInfo> Drives() => DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady);

    static IEnumerable<GameEntry> Xbox()
    {
        foreach (var d in Drives())
        {
            var root = Path.Combine(d.Name, "XboxGames");
            if (!Directory.Exists(root)) continue;
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var config = Path.Combine(dir, @"Content\MicrosoftGame.config");
                if (!File.Exists(config)) continue;
                var exe = XDocument.Load(config).Descendants().FirstOrDefault(e => e.Name.LocalName == "Executable")?.Attribute("Name")?.Value;
                if (exe != null) yield return new GameEntry { Name = Path.GetFileName(dir), ExePath = Path.Combine(dir, "Content", exe), Source = "Xbox", Launch = Helper(Path.Combine(dir, "Content")) };
            }
        }
    }

    /// <summary>Xbox games are meant to be opened through this small program that ships beside them.</summary>
    static string Helper(string content) => Path.Combine(content, "gamelaunchhelper.exe") is var h && File.Exists(h) ? h : "";

    /// <summary>"Some.Game.v1.0.1f" becomes "Some Game".</summary>
    internal static string Tidy(string folder)
    {
        var n = Regex.Replace(folder, @"[ ._-]+v?\d+(\.\d+)+\w*$", "", RegexOptions.IgnoreCase);
        return n.Contains(' ') ? n : Regex.Replace(n, @"[._]+", " ").Trim();
    }

    static IEnumerable<GameEntry> Riot(string dir)
    {
        var list = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Riot Games\RiotClientInstalls.json");
        if (!File.Exists(list)) yield break;
        using var doc = JsonDocument.Parse(File.ReadAllText(list));
        var client = doc.RootElement.TryGetProperty("rc_default", out var c) ? c.ToString().Replace('/', '\\') : "";
        // League's client stays open between matches, so it is what decides whether you are playing.
        foreach (var (name, exe, id) in new[] { ("VALORANT", @"VALORANT\live\ShooterGame\Binaries\Win64\VALORANT-Win64-Shipping.exe", "valorant"), ("League of Legends", @"League of Legends\LeagueClient.exe", "league_of_legends") })
            if (File.Exists(Path.Combine(dir, exe)))
                yield return new GameEntry { Name = name, ExePath = Path.Combine(dir, exe), Source = "Riot Games", Launch = File.Exists(client) ? $"\"{client}\" --launch-product={id} --launch-patchline=live" : "" };
    }

    static IEnumerable<GameEntry> Folders()
    {
        foreach (var d in Drives())
            foreach (var g in new[] { "Riot Games", @"Games\Riot Games" }.SelectMany(r => Riot(Path.Combine(d.Name, r)))) yield return g;
        foreach (var d in Drives())
            foreach (var root in new[] { "Games", @"Program Files\EA Games", @"Program Files\Rockstar Games", @"Program Files (x86)\Ubisoft\Ubisoft Game Launcher\games" })
            {
                var dir = Path.Combine(d.Name, root);
                if (!Directory.Exists(dir)) continue;
                // A folder such as "VRGames" is another shelf of games, so look one level further in.
                static bool Shelf(string p) => Path.GetFileName(p).EndsWith("Games", StringComparison.OrdinalIgnoreCase);
                var games = Directory.EnumerateDirectories(dir).Where(p => !Path.GetFileName(p).Equals("Riot Games", StringComparison.OrdinalIgnoreCase)).SelectMany(p => Shelf(p) ? Directory.EnumerateDirectories(p) : [p]);
                foreach (var game in games)
                {
                    var name = Tidy(Path.GetFileName(game));
                    if (Catalog.NotAGame.IsMatch(name) || name is "Social Club") continue;
                    var exe = PickExe(game, name);
                    if (exe == "") continue;
                    var launcher = Directory.EnumerateFiles(game, "*launcher*.exe").FirstOrDefault() ?? Helper(Path.Combine(game, "Content"));
                    yield return new GameEntry { Name = name, ExePath = exe, Launch = launcher, Source = "Folder" };
                }
            }
    }

    static readonly EnumerationOptions Walk = new() { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 6 };
    static readonly Regex SkipFolder = new(@"\\(_?_?commonredist|_redist|redist|redistributables?|engine\\extras|support|prerequisites|easyanticheat|battleye|\$recycle\.bin)\\", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Chooses the program that is actually the game, rather than its launcher, installer or crash reporter.</summary>
    public static string PickExe(string folder, string name)
    {
        if (folder == "" || !Directory.Exists(folder)) return "";
        var words = Word().Matches(name.ToLowerInvariant()).Select(m => m.Value).Where(w => w.Length > 2).ToArray();
        var initials = string.Concat(Word().Matches(name).Select(m => m.Value[0])).ToLowerInvariant();
        return new DirectoryInfo(folder).EnumerateFiles("*.exe", Walk)
            .Where(f => !SkipFolder.IsMatch(f.FullName[folder.Length..]))
            .Select(f =>
            {
                var file = Path.GetFileNameWithoutExtension(f.Name).ToLowerInvariant();
                var rel = f.FullName[folder.Length..];
                var score = Math.Log2(Math.Max(f.Length, 1) / 100_000.0 + 1);
                if (Catalog.NotAGame.IsMatch(file)) score -= 40;
                if (file.EndsWith("-shipping")) score += 25;
                if (rel.Contains(@"\Win64\", StringComparison.OrdinalIgnoreCase) || rel.Contains(@"\x64\", StringComparison.OrdinalIgnoreCase)) score += 4;
                score += words.Count(w => file.Contains(w)) * 5;
                if (initials.Length > 1 && file.StartsWith(initials)) score += 5;
                return (f.FullName, score);
            })
            .Where(x => x.score > -5).OrderByDescending(x => x.score).Select(x => x.FullName).FirstOrDefault() ?? "";
    }

    [GeneratedRegex("[A-Za-z0-9]+")] private static partial Regex Word();
}

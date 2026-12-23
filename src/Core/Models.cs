using System.Text.Json;
using System.Text.Json.Serialization;
using Backstage.Native;

namespace Backstage.Core;

public enum AppAction { Leave, Close, Freeze, SlowDown }
public enum ScreenMode { Only, Main, Leave }

public sealed class GameEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    /// <summary>The program that runs for as long as the game is being played.</summary>
    public string ExePath { get; set; } = "";
    /// <summary>What to open to start it: a launcher, a steam:// link, or empty to run ExePath.</summary>
    public string Launch { get; set; } = "";
    public string Source { get; set; } = "";
    public string Cover { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>"" follows Settings, "leave" keeps the desktop as it is, otherwise a screen id.</summary>
    public string Screen { get; set; } = "";
    public bool HandleApps { get; set; } = true;
    /// <summary>Apps that are treated differently for this game. Everything else follows the Apps page.</summary>
    public List<AppRule> Apps { get; set; } = new();

    [JsonIgnore] public string ExeName => Path.GetFileName(ExePath);
}

public sealed class AppRule
{
    public string Exe { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public AppAction Action { get; set; }
    /// <summary>Close even if the app is holding a window open, for example to ask about saving.</summary>
    public bool Force { get; set; }
}

public sealed class ServiceRule { public string Name { get; set; } = ""; public string Title { get; set; } = ""; }

public sealed class Settings
{
    public string ScreenId { get; set; } = "";
    public string ScreenName { get; set; } = "";
    public ScreenMode ScreenMode { get; set; } = ScreenMode.Only;
    public bool TurnOnHdr { get; set; }
    public bool BestRefresh { get; set; }
    /// <summary>"match" uses the chosen screen's speakers, "leave" changes nothing, otherwise an output id.</summary>
    public string Sound { get; set; } = "match";
    public bool KeepAwake { get; set; } = true;
    public bool HighPerformance { get; set; }
    public int GraceSeconds { get; set; } = 10;
    public bool Notify { get; set; } = true;
    public string Hotkey { get; set; } = "Ctrl+Alt+G";
    /// <summary>Do nothing when a listed game opens.</summary>
    public bool Paused { get; set; }
    /// <summary>Ask before turning game mode on for a listed game.</summary>
    public bool AskFirst { get; set; }
    /// <summary>Ask about games that aren't on the list.</summary>
    public bool NoticeNew { get; set; } = true;
    /// <summary>Ask whether to turn game mode off when nobody seems to be playing.</summary>
    public bool AskWhenDone { get; set; } = true;
    /// <summary>Holding the two middle buttons on a controller answers questions and turns game mode on or off.</summary>
    public bool UsePad { get; set; } = true;

    /// <summary>The TV to turn on over the network, and the screen it is. Empty when not set up.</summary>
    public string TvMac { get; set; } = "";
    public string TvAddress { get; set; } = "";
    public string TvName { get; set; } = "";
    public string TvScreenId { get; set; } = "";

    /// <summary>Null until the user has been asked.</summary>
    public bool? CheckUpdates { get; set; }
    public DateTime LastUpdateCheck { get; set; }
    public string LatestVersion { get; set; } = "";
    /// <summary>The newest version the user has already been told about, and the one they said "later" to.</summary>
    public string ToldVersion { get; set; } = "";
    public string SkippedVersion { get; set; } = "";
}

public sealed class Config
{
    public Settings Settings { get; set; } = new();
    public List<GameEntry> Games { get; set; } = new();
    public List<AppRule> Apps { get; set; } = new();
    public List<ServiceRule> Services { get; set; } = new();
}

public sealed class ClosedApp
{
    public string Exe { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Args { get; set; } = "";
    public string? AppId { get; set; }
    public bool Elevated { get; set; }
    public bool Minimized { get; set; }
}

public sealed class TouchedProcess
{
    public string Name { get; set; } = "";
    public int Pid { get; set; }
    public long Start { get; set; }
    public uint Priority { get; set; }
}

/// <summary>
/// The undo list for a session. It is written to disk before each change is made, so everything can be
/// put back even after a crash or a power cut.
/// </summary>
public sealed class SessionRecord
{
    public string GameId { get; set; } = "";
    public string GameName { get; set; } = "";
    public DateTime StartedAt { get; set; }
    public long BootTime { get; set; }
    public ScreenLayout? Layout { get; set; }
    public string PlayScreen { get; set; } = "";
    public bool OnlyScreen { get; set; }
    public string? HdrScreen { get; set; }
    public string? PreviousSound { get; set; }
    public Guid? PreviousPowerPlan { get; set; }
    public List<ClosedApp> Closed { get; set; } = new();
    public List<TouchedProcess> Frozen { get; set; } = new();
    public List<TouchedProcess> Slowed { get; set; } = new();
    public List<ServiceRule> Services { get; set; } = new();
    public long FreedBytes { get; set; }
    public List<string> Notes { get; set; } = new();
}

public sealed class HistoryEntry
{
    public string GameId { get; set; } = "";
    public string GameName { get; set; } = "";
    public DateTime StartedAt { get; set; }
    public double Minutes { get; set; }
    public int Apps { get; set; }
    public long FreedBytes { get; set; }
    public List<string> Notes { get; set; } = new();
}

/// <summary>Saves everything as readable JSON in a "data" folder next to the program, so moving the folder moves the setup.</summary>
public sealed class Store
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    readonly object gate = new();
    public string Folder { get; }
    public Config Config { get; }

    public Store(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);
        Config = Read<Config>("settings.json") ?? new();
    }

    string PathOf(string name) => Path.Combine(Folder, name);

    T? Read<T>(string name) where T : class
    {
        var path = PathOf(name);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json); }
        catch (JsonException)
        {
            File.Copy(path, path + ".unreadable", true); // keep it for inspection instead of silently losing it
            return null;
        }
    }

    void Write<T>(string name, T value)
    {
        lock (gate)
        {
            var path = PathOf(name);
            using (var f = new FileStream(path + ".tmp", FileMode.Create))
            {
                JsonSerializer.Serialize(f, value, Json);
                f.Flush(true);
            }
            File.Move(path + ".tmp", path, true);
        }
    }

    public void Save() => Write("settings.json", Config);

    public SessionRecord? LoadSession() => Read<SessionRecord>("session.json");
    public void SaveSession(SessionRecord s) => Write("session.json", s);
    public void ClearSession() { lock (gate) File.Delete(PathOf("session.json")); }
    public bool HasSession => File.Exists(PathOf("session.json"));

    public List<HistoryEntry> LoadHistory() => Read<List<HistoryEntry>>("history.json") ?? new();
    public void AddHistory(HistoryEntry e)
    {
        var all = LoadHistory();
        all.Add(e);
        Write("history.json", all.TakeLast(1000).ToList());
    }
}

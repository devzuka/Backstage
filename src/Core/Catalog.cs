using System.Text.RegularExpressions;

namespace Backstage.Core;

public enum Advice { None, Suggest, Keep }

public sealed record KnownApp(Advice Advice, string Note, AppAction Action = AppAction.Close, bool NoFreeze = false);

/// <summary>What Backstage knows about common background programs.</summary>
public static class Catalog
{
    static readonly Dictionary<string, KnownApp> Known = new(StringComparer.OrdinalIgnoreCase);

    static void Suggest(string note, params string[] exes) { foreach (var e in exes) Known[e + ".exe"] = new(Advice.Suggest, note); }
    static void SuggestHook(string note, params string[] exes) { foreach (var e in exes) Known[e + ".exe"] = new(Advice.Suggest, note, NoFreeze: true); }
    static void Keep(string note, params string[] exes) { foreach (var e in exes) Known[e + ".exe"] = new(Advice.Keep, note, NoFreeze: true); }
    static void Tell(string note, params string[] exes) { foreach (var e in exes) Known[e + ".exe"] = new(Advice.None, note); }

    static Catalog()
    {
        Suggest("Animated wallpaper you can't see while playing. Uses the graphics card.", "wallpaper64", "wallpaper32", "Lively");
        Suggest("Desktop widgets.", "Rainmeter", "DesktopWidgets", "XWidget");
        Suggest("Downloads and uploads compete with the game for your connection and disk.", "qbittorrent", "uTorrent", "BitTorrent", "Transmission-qt", "IDMan", "fdm", "JDownloader2");
        Suggest("Cloud sync. It catches up when it reopens.", "OneDrive", "Dropbox", "GoogleDriveFS", "MEGAsync", "iCloudDrive", "iCloudServices", "Creative Cloud", "AdobeCollabSync", "acrotray");
        Suggest("File transfer helper.", "Blip", "LocalSend", "localsend_app");
        SuggestHook("Shortcut and window tools. You probably won't need them while playing.", "PowerToys", "Snipaste", "ShareX", "Flow.Launcher", "Lightshot", "Greenshot", "Microsoft.CmdPal.UI", "Ditto");
        Suggest("Phone and media helper.", "iTunesHelper", "PhoneExperienceHost", "YourPhone", "iVCam", "Sideloadly Daemon", "sideloadlydaemon");
        Suggest("Checks for updates in the background.", "DSATray", "PCManager", "MSPCManager", "MSPCManagerService", "SamsungMagician", "CCleaner64", "jusched");
        Suggest("Monitor brightness slider. Not needed if your monitors are off.", "Twinkle Tray");
        Suggest("Office helper.", "ONENOTEM", "ms-teams", "Teams", "Notion", "Notion Calendar");
        Suggest("Light effects app. Your lights usually keep their last colour.", "Nanoleaf Desktop", "SignalRgb");

        Tell("Remote access. Leave it on if you connect to this PC from elsewhere.", "AnyDesk", "TeamViewer", "RustDesk", "parsecd", "RemoteDesktopCompanion", "VirtualDesktop.Streamer");
        Tell("VR software. Close it if you aren't using a headset.", "OVRServer_x64", "OculusClient", "OculusDash");
        Tell("Voice chat. Leave it on if you talk while playing.", "Discord", "DiscordPTB", "DiscordCanary", "TeamSpeak3", "ts3client_win64", "Telegram", "WhatsApp");
        Tell("Browser. Freeze pauses it and keeps your tabs open.", "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "zen", "arc");
        Tell("Music. Leave it on if you listen while playing.", "Spotify", "AppleMusic", "foobar2000", "TIDAL");
        Tell("Closing or freezing it stops any work it's doing for you.", "claude", "ChatGPT", "Codex", "Cursor", "Code", "devenv", "rider64", "idea64", "Docker Desktop");
        Tell("Upscaling tool. Keep it if you use it with games.", "Magpie", "LosslessScaling");

        Keep("Controls your fans. Best left on.", "L-Connect 3", "iCUE", "NZXT CAM", "FanControl", "ArgusMonitor", "SpeedFan");
        Keep("Runs your mouse, keyboard or headset. Best left on.", "lghub", "lghub_agent", "lghub_system_tray", "Glorious Core", "Attack Shark Driver v4", "RazerAppEngine", "Razer Synapse 3", "SteelSeriesGG", "BatteryHub", "WirelessBattery", "iot_driver_v215", "AstroCommandCenter", "MOZA Pit House");
        Keep("Controller support. Best left on.", "DS4Windows", "DualSenseX", "DSX", "reWASD", "reWASDEngine", "JoyToKey");
        Keep("Graphics tuning or overlay. Best left on.", "MSIAfterburner", "RTSS", "NVIDIA App", "NVIDIA Overlay", "vibranceGUI", "RadeonSoftware", "ExitLag");
        Keep("Game launcher. Needed by the games you start from it.", "steam", "EpicGamesLauncher", "RiotClientServices", "Battle.net", "EADesktop", "upc", "UbisoftConnect", "GalaxyClient", "XboxPcApp", "RockstarService", "Launcher", "Playnite.DesktopApp", "Playnite.FullscreenApp");
    }

    static readonly KnownApp Launcher = new(Advice.Keep, "Game launcher. Needed by the games you start from it.", NoFreeze: true);

    /// <summary>Anything called "SomethingLauncher" is treated as a game launcher unless it's listed above as something else.</summary>
    public static KnownApp? Find(string exe) => Known.GetValueOrDefault(exe) ?? (exe.EndsWith("Launcher.exe", StringComparison.OrdinalIgnoreCase) ? Launcher : null);

    public static bool IsLauncher(string exe) => Find(exe)?.Note.StartsWith("Game launcher") == true;

    static readonly string Win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
    static readonly string[] ProtectedParts =
    {
        @"\Windows Defender\", @"\Microsoft Security Client\", @"\Riot Vanguard\", @"\EasyAntiCheat", @"\BattlEye\", @"\FACEIT AC\", @"\Common Files\BattlEye",
        @"\NVIDIA Corporation\", @"\AMD\CNext\", @"\Realtek\", @"\WindowsApps\MicrosoftWindows.", @"\WindowsApps\Microsoft.Windows.",
        @"\WindowsApps\Microsoft.GamingServices", @"\Malwarebytes\", @"\ESET\", @"\Bitdefender\", @"\Kaspersky", @"\Avast", @"\AVG\", @"\Norton",
    };
    static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Backstage.exe", "explorer.exe", "dwm.exe", "ctfmon.exe", "vgtray.exe", "vgc.exe", "RtkAudUService64.exe", "SecurityHealthSystray.exe",
        "MsMpEng.exe", "nvcontainer.exe", "GameBar.exe", "GameBarFTServer.exe", "gamingservices.exe", "WidgetService.exe",
        "XboxService.exe", "AppVShNotify.exe", "TabTip.exe", "GameInputRedistService.exe", "GameInputRawInputProxy.exe", "MicrosoftStartFeedProvider.exe", "secd.exe", "windhawk.exe",
    };

    /// <summary>Windows itself, security, anti-cheat and drivers. These are never listed and never touched.</summary>
    public static bool IsProtected(string path) =>
        path == "" || path.StartsWith(Win, StringComparison.OrdinalIgnoreCase) || ProtectedNames.Contains(Path.GetFileName(path))
        || ProtectedParts.Any(p => path.Contains(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>Services that are reasonable to pause, with the reason shown to the user.</summary>
    public static readonly (string Name, string Note)[] Services =
    {
        ("SysMain", "Windows app preloading. Not needed mid-game."),
        ("WSearch", "File search indexing."),
        ("DiagTrack", "Windows usage reporting."),
        ("OVRService", "Oculus VR. Pause it if you aren't using a headset."),
        ("SunshineService", "Sunshine game streaming. Leave it on if you stream to another device."),
        ("Parsec", "Parsec remote access."),
        ("AnyDesk", "AnyDesk remote access."),
        ("VirtualDesktop.Service.exe", "Virtual Desktop VR streaming."),
        ("DSAService", "Intel driver update checks."),
        ("DSAUpdateService", "Intel driver updater."),
        ("Apple Mobile Device Service", "iPhone connection for iTunes."),
        ("Bonjour Service", "Apple network discovery."),
        ("ClickToRunSvc", "Office updates. Pause only if Office is closed."),
        ("SamsungMagicianSVC", "Samsung drive tool."),
        ("Everything", "Everything file search."),
        ("PCManager Service Store", "Microsoft PC Manager."),
        ("IpOverUsbSvc", "Windows Phone developer link."),
    };

    public static readonly Regex NotAGame = new(
        @"unins|setup|install|redist|crash(report|handler|pad|dump|sender)|reporter|launcher|helper|vc_|dxweb|directx|dotnet|anticheat|easyanti|battleye|beservice|touchup|activation|cleanup|quicksfv|benchmark|server|config|settings|updater?|patcher|webhelper|cefprocess|subprocess|overlay|editor|tool|shadercompile|epicwebhelper|\bcef\b|ffmpeg|7z|python",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
}

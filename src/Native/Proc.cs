using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Backstage.Native;

public readonly record struct ProcItem(int Pid, int Parent, string Name);

/// <summary>Process, window and power calls. Everything here works without administrator rights where Windows allows it.</summary>
public static unsafe class Proc
{
    // Unicode matters here: without it the names come back garbled.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Entry { public uint Size, Usage, Pid; public nuint Heap; public uint Module, Threads, Parent; public int Pri; public uint Flags; public fixed char Exe[260]; }
    [StructLayout(LayoutKind.Sequential)] struct UStr { public ushort Len, Max; public IntPtr Buf; }
    [StructLayout(LayoutKind.Sequential)]
    struct MemCounters { public uint Cb, Faults; public nuint PeakWs, Ws, A, B, C, D, Page, PeakPage, Private; }
    [StructLayout(LayoutKind.Sequential)] struct Throttle { public uint Version, Control, State; }
    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfo { public int Cb; public IntPtr R, Desktop, Title; public int X, Y, Xs, Ys, Xc, Yc, Fill, Flags; public short Show, R2; public IntPtr R3, In, Out, Err; }
    [StructLayout(LayoutKind.Sequential)] struct ProcessInfo { public IntPtr Process, Thread; public int Pid, Tid; }

    [DllImport("kernel32")] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32")] static extern bool Process32FirstW(IntPtr h, ref Entry e);
    [DllImport("kernel32")] static extern bool Process32NextW(IntPtr h, ref Entry e);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, StringBuilder s, ref int size);
    [DllImport("kernel32")] static extern bool GetProcessTimes(IntPtr h, out long create, out long exit, out long kernel, out long user);
    [DllImport("kernel32")] static extern bool ProcessIdToSessionId(int pid, out int session);
    [DllImport("kernel32")] static extern bool TerminateProcess(IntPtr h, uint code);
    [DllImport("kernel32")] static extern bool GetExitCodeProcess(IntPtr h, out uint code);
    [DllImport("kernel32")] static extern uint GetPriorityClass(IntPtr h);
    [DllImport("kernel32")] static extern bool SetPriorityClass(IntPtr h, uint c);
    [DllImport("kernel32")] static extern bool SetProcessInformation(IntPtr h, int cls, void* info, uint size);
    [DllImport("kernel32", EntryPoint = "K32GetProcessMemoryInfo")] static extern bool GetProcessMemoryInfo(IntPtr h, ref MemCounters c, uint size);
    [DllImport("kernel32", EntryPoint = "K32EmptyWorkingSet")] static extern bool EmptyWorkingSet(IntPtr h);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern int GetApplicationUserModelId(IntPtr h, ref int len, StringBuilder s);
    [DllImport("kernel32")] static extern uint SetThreadExecutionState(uint f);
    [DllImport("ntdll")] static extern int NtQueryInformationProcess(IntPtr h, int cls, void* buf, int size, out int ret);
    [DllImport("ntdll")] static extern int NtSuspendProcess(IntPtr h);
    [DllImport("ntdll")] static extern int NtResumeProcess(IntPtr h);
    [DllImport("advapi32", SetLastError = true)] static extern bool OpenProcessToken(IntPtr p, uint access, out IntPtr t);
    [DllImport("advapi32")] static extern bool GetTokenInformation(IntPtr t, int cls, out int info, int size, out int ret);
    [DllImport("advapi32", SetLastError = true)] static extern bool DuplicateTokenEx(IntPtr t, uint access, IntPtr attr, int level, int type, out IntPtr dup);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessWithTokenW(IntPtr token, uint logon, string? app, StringBuilder cmd, uint flags, IntPtr env, string? cwd, ref StartupInfo si, out ProcessInfo pi);
    [DllImport("user32")] static extern IntPtr GetShellWindow();
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32")] static extern int GetWindowTextLengthW(IntPtr h);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] static extern nint GetWindowLongPtr(IntPtr h, int i);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);
    [DllImport("user32", SetLastError = true)] static extern IntPtr SendMessageTimeoutW(IntPtr h, uint msg, nint w, nint l, uint flags, uint ms, out nint result);
    [DllImport("user32")] static extern bool PostMessageW(IntPtr h, uint msg, nint w, nint l);
    [DllImport("powrprof")] static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr guid);
    [DllImport("powrprof")] static extern uint PowerSetActiveScheme(IntPtr root, ref Guid guid);
    [DllImport("kernel32")] static extern IntPtr LocalFree(IntPtr p);

    const uint Limited = 0x1000, CanTerminate = 1, CanSuspend = 0x800, SetInfo = 0x200, SetQuota = 0x100, Query = 0x400;

    public static List<ProcItem> Snapshot()
    {
        var list = new List<ProcItem>(400);
        var h = CreateToolhelp32Snapshot(2, 0);
        if (h == -1) return list;
        var e = new Entry { Size = (uint)sizeof(Entry) };
        for (var ok = Process32FirstW(h, ref e); ok; ok = Process32NextW(h, ref e))
            list.Add(new((int)e.Pid, (int)e.Parent, new string(e.Exe)));
        CloseHandle(h);
        return list;
    }

    static T With<T>(int pid, uint access, T fallback, Func<IntPtr, T> use)
    {
        var h = OpenProcess(access, false, pid);
        if (h == 0) return fallback;
        try { return use(h); } finally { CloseHandle(h); }
    }

    public static string? PathOf(int pid) => With(pid, Limited, (string?)null, h =>
    {
        var s = new StringBuilder(1024); var n = s.Capacity;
        return QueryFullProcessImageNameW(h, 0, s, ref n) ? s.ToString() : null;
    });

    public static long StartTime(int pid) => With(pid, Limited, 0L, h => GetProcessTimes(h, out var c, out _, out _, out _) ? c : 0);

    public static int SessionOf(int pid) => ProcessIdToSessionId(pid, out var s) ? s : -1;

    public static bool IsAlive(int pid, long start) =>
        With(pid, Limited, false, h => GetExitCodeProcess(h, out var code) && code == 259 && (start == 0 || (GetProcessTimes(h, out var c, out _, out _, out _) && c == start)));

    public static bool CanControl(int pid) => With(pid, CanTerminate | CanSuspend | SetInfo, false, _ => true);

    public static string? CommandLine(int pid) => With(pid, Limited, (string?)null, h =>
    {
        NtQueryInformationProcess(h, 60, null, 0, out var need);
        if (need <= 0) return null;
        var buf = new byte[need + 16];
        fixed (byte* p = buf)
        {
            if (NtQueryInformationProcess(h, 60, p, buf.Length, out _) != 0) return null;
            var u = (UStr*)p;
            return u->Buf == 0 ? null : new string((char*)u->Buf, 0, u->Len / 2);
        }
    });

    /// <summary>Store apps have to be reopened by their app id, not their file.</summary>
    public static string? AppIdOf(int pid) => With(pid, Limited, (string?)null, h =>
    {
        var n = 256; var s = new StringBuilder(n);
        return GetApplicationUserModelId(h, ref n, s) == 0 ? s.ToString() : null;
    });

    public static bool IsElevated(int pid) => With(pid, Limited, false, h =>
    {
        if (!OpenProcessToken(h, 8, out var t)) return true;
        try { return GetTokenInformation(t, 20, out var v, 4, out _) && v != 0; } finally { CloseHandle(t); }
    });

    public static long Memory(int pid) => With(pid, Limited, 0L, h =>
    {
        var c = new MemCounters { Cb = (uint)sizeof(MemCounters) };
        return GetProcessMemoryInfo(h, ref c, c.Cb) ? (long)c.Ws : 0;
    });

    public static bool Kill(int pid) => With(pid, CanTerminate, false, h => TerminateProcess(h, 0));
    public static bool Suspend(int pid) => With(pid, CanSuspend, false, h => NtSuspendProcess(h) == 0);
    public static bool Resume(int pid) => With(pid, CanSuspend, false, h => NtResumeProcess(h) == 0);
    public static bool TrimMemory(int pid) => With(pid, SetQuota | Query, false, EmptyWorkingSet);

    /// <summary>Moves a process to the slow lane. Returns its previous priority, or 0 if it couldn't be changed.</summary>
    public static uint SlowDown(int pid) => With(pid, SetInfo | Limited, 0u, h =>
    {
        var old = GetPriorityClass(h);
        if (old == 0 || !SetPriorityClass(h, 0x40)) return 0u;
        var t = new Throttle { Version = 1, Control = 1, State = 1 };
        SetProcessInformation(h, 4, &t, (uint)sizeof(Throttle));
        return old;
    });

    public static bool SpeedUp(int pid, uint priority) => With(pid, SetInfo | Limited, false, h =>
    {
        var t = new Throttle { Version = 1, Control = 0, State = 0 };
        SetProcessInformation(h, 4, &t, (uint)sizeof(Throttle));
        return SetPriorityClass(h, priority);
    });

    public static uint PriorityOf(int pid) => With(pid, Limited, 0u, GetPriorityClass);

    // ---- Windows ----

    public readonly record struct Win(IntPtr Handle, bool UserFacing);

    /// <summary>All top-level windows by process. "User facing" means one you'd see on the taskbar.</summary>
    public static Dictionary<int, List<Win>> Windows()
    {
        var map = new Dictionary<int, List<Win>>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            var facing = IsWindowVisible(h) && !IsWindowVisible(GetWindow(h, 4)) && GetWindowTextLengthW(h) > 0
                && (GetWindowLongPtr(h, -20) & 0x80) == 0
                && !(DwmGetWindowAttribute(h, 14, out var cloaked, 4) == 0 && cloaked != 0);
            if (!map.TryGetValue(pid, out var l)) map[pid] = l = new();
            l.Add(new(h, facing));
            return true;
        }, 0);
        return map;
    }

    [StructLayout(LayoutKind.Sequential)] public struct Box { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Cb; public Box All, Work; public uint Flags; }
    [DllImport("user32")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr h, out Box b);
    [DllImport("user32")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32")] static extern bool GetMonitorInfoW(IntPtr m, ref MonitorInfo i);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder s, int max);

    public readonly record struct FrontWindow(int Pid, bool FullScreen, string Title);

    /// <summary>The window being used right now. "Full screen" means it covers the whole screen and has no title bar.</summary>
    public static FrontWindow Front()
    {
        var h = GetForegroundWindow();
        if (h == 0) return default;
        GetWindowThreadProcessId(h, out var pid);
        var i = new MonitorInfo { Cb = sizeof(MonitorInfo) };
        var full = GetWindowRect(h, out var w) && GetMonitorInfoW(MonitorFromWindow(h, 2), ref i)
            && w.L <= i.All.L && w.T <= i.All.T && w.R >= i.All.R && w.B >= i.All.B && (GetWindowLongPtr(h, -16) & 0xC00000) != 0xC00000;
        var title = new StringBuilder(200); GetWindowTextW(h, title, title.Capacity);
        return new(pid, full, title.ToString());
    }

    /// <summary>The free area, in real pixels, of the screen that has the window being used.</summary>
    public static Box FrontWorkArea()
    {
        var i = new MonitorInfo { Cb = sizeof(MonitorInfo) };
        GetMonitorInfoW(MonitorFromWindow(GetForegroundWindow(), 1), ref i);
        return i.Work;
    }

    const nint CloseApp = 1; // ENDSESSION_CLOSEAPP: "save your state and exit", the same request Windows Update uses

    /// <summary>True: fine to close. False: the app refused. Null: it didn't answer, usually because it is showing a save prompt.</summary>
    public static bool? AskToClose(IntPtr hwnd) =>
        SendMessageTimeoutW(hwnd, 0x11, 0, CloseApp, 0x2 | 0x8, 2500, out var r) == 0 ? (Marshal.GetLastWin32Error() == 1460 ? null : true) : r != 0;

    public static void TellToClose(IntPtr hwnd) => SendMessageTimeoutW(hwnd, 0x16, 1, CloseApp, 0x2 | 0x8, 2500, out _);
    public static void CancelClose(IntPtr hwnd) => SendMessageTimeoutW(hwnd, 0x16, 0, CloseApp, 0x2 | 0x8, 1000, out _);
    public static void CloseWindow(IntPtr hwnd) => PostMessageW(hwnd, 0x10, 0, 0);

    // ---- Starting programs ----

    public static bool SelfElevated { get; } = IsElevated(Environment.ProcessId);

    /// <summary>
    /// Starts a program with the normal desktop user's rights, even when Backstage itself runs as administrator,
    /// so nothing gains extra rights just because Backstage reopened it.
    /// </summary>
    public static void Start(string file, string args, bool minimized)
    {
        var dir = File.Exists(file) ? Path.GetDirectoryName(file) : null;
        if (!SelfElevated)
        {
            using var _ = Process.Start(new ProcessStartInfo(file, args)
            { UseShellExecute = true, WorkingDirectory = dir ?? "", WindowStyle = minimized ? ProcessWindowStyle.Minimized : ProcessWindowStyle.Normal });
            return;
        }
        // Links such as steam:// go through Explorer, which always runs as the normal user.
        if (dir == null) { args = $"\"{file}\""; file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"); }
        GetWindowThreadProcessId(GetShellWindow(), out var shell);
        var h = OpenProcess(Limited, false, shell);
        IntPtr token = 0, dup = 0;
        try
        {
            if (h == 0 || !OpenProcessToken(h, 0x2, out token) || !DuplicateTokenEx(token, 0x18B, 0, 2, 1, out dup)) throw new Win32Exception();
            var si = new StartupInfo { Cb = sizeof(StartupInfo), Flags = 1, Show = (short)(minimized ? 7 : 1) };
            if (!CreateProcessWithTokenW(dup, 0, file, new StringBuilder($"\"{file}\" {args}"), 0, 0, dir, ref si, out var pi)) throw new Win32Exception();
            CloseHandle(pi.Process); CloseHandle(pi.Thread);
        }
        finally { if (dup != 0) CloseHandle(dup); if (token != 0) CloseHandle(token); if (h != 0) CloseHandle(h); }
    }

    // ---- Power ----

    /// <summary>Stops the screen sleeping. Controllers don't count as activity, so TVs otherwise blank during cutscenes. Call from a long-lived thread.</summary>
    public static void KeepAwake(bool on) => SetThreadExecutionState(on ? 0x80000003 : 0x80000000);

    public static Guid? PowerPlan()
    {
        if (PowerGetActiveScheme(0, out var p) != 0) return null;
        try { return Marshal.PtrToStructure<Guid>(p); } finally { LocalFree(p); }
    }
    public static bool SetPowerPlan(Guid g) => PowerSetActiveScheme(0, ref g) == 0;
}

/// <summary>How hard one program is working the graphics card, from the same counters Task Manager shows.</summary>
public sealed unsafe class GpuMeter : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] struct Item { public char* Name; public uint Status; public double Value; }
    [DllImport("pdh", CharSet = CharSet.Unicode)] static extern uint PdhOpenQueryW(string? source, nint user, out nint query);
    [DllImport("pdh", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(nint query, string path, nint user, out nint counter);
    [DllImport("pdh")] static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh")] static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint size, out uint count, void* items);
    [DllImport("pdh")] static extern uint PdhCloseQuery(nint query);

    nint query; readonly nint counter;

    public GpuMeter()
    {
        if (PdhOpenQueryW(null, 0, out query) != 0) { query = 0; return; }
        if (PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", 0, out counter) != 0) { Dispose(); return; }
        PdhCollectQueryData(query);
    }

    /// <summary>Average since the last call, so the first call after creating the meter reads low.</summary>
    public double Percent(int pid)
    {
        if (query == 0 || PdhCollectQueryData(query) != 0) return 0;
        uint size = 0;
        PdhGetFormattedCounterArrayW(counter, 0x200, ref size, out _, null);
        if (size == 0) return 0;
        var buffer = new byte[size]; var sum = 0.0; var mine = $"pid_{pid}_";
        fixed (byte* p = buffer)
        {
            if (PdhGetFormattedCounterArrayW(counter, 0x200, ref size, out var count, p) != 0) return 0;
            var items = (Item*)p;
            for (var i = 0; i < count; i++)
            {
                if (items[i].Status > 1) continue;
                var name = new string(items[i].Name);
                if (name.StartsWith(mine) && name.EndsWith("engtype_3D")) sum += items[i].Value;
            }
        }
        return sum;
    }

    public void Dispose() { if (query != 0) PdhCloseQuery(query); query = 0; }
}

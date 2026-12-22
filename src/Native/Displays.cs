using System.Runtime.InteropServices;

namespace Backstage.Native;

/// <summary>One monitor or TV that Windows can see, whether or not it is currently switched on.</summary>
public sealed record ScreenInfo(
    string Id, string Name, bool Active, bool Primary,
    int X, int Y, int Width, int Height, double Hz,
    bool HdrSupported, bool HdrOn, string GdiName);

/// <summary>Everything needed to put the desktop back exactly as it was.</summary>
public sealed class ScreenLayout
{
    public string Paths { get; set; } = "";
    public string Modes { get; set; } = "";
    /// <summary>Adapter ids change on every boot, so each one is stored with its stable device path.</summary>
    public Dictionary<string, string> Adapters { get; set; } = new();
}

/// <summary>
/// Thin wrapper over the Windows display configuration API. Changes are applied without being saved
/// to the Windows display database, so a reboot always brings back the normal layout.
/// </summary>
public static unsafe class Displays
{
    [StructLayout(LayoutKind.Sequential)] struct Luid { public uint Low; public int High; public readonly long Value => ((long)High << 32) | Low; }
    [StructLayout(LayoutKind.Sequential)] struct Rational { public uint Num, Den; }
    [StructLayout(LayoutKind.Sequential)] struct PathSource { public Luid Adapter; public uint Id, ModeIdx, Status; }
    [StructLayout(LayoutKind.Sequential)]
    struct PathTarget
    {
        public Luid Adapter; public uint Id, ModeIdx, Technology, Rotation, Scaling;
        public Rational Refresh; public uint ScanLine; public int Available; public uint Status;
    }
    [StructLayout(LayoutKind.Sequential)] struct PathInfo { public PathSource Source; public PathTarget Target; public uint Flags; }
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    struct ModeInfo
    {
        [FieldOffset(0)] public uint Type; [FieldOffset(4)] public uint Id; [FieldOffset(8)] public Luid Adapter;
        [FieldOffset(16)] public uint Width; [FieldOffset(20)] public uint Height; [FieldOffset(24)] public uint PixelFormat;
        [FieldOffset(28)] public int X; [FieldOffset(32)] public int Y;
        [FieldOffset(32)] public Rational VSync; // target modes: pixelRate(16) hSync(24) vSync(32)
    }
    [StructLayout(LayoutKind.Sequential)] struct Header { public uint Type, Size; public Luid Adapter; public uint Id; }
    [StructLayout(LayoutKind.Sequential)]
    struct TargetName
    {
        public Header H; public uint Flags, Technology; public ushort Maker, Product; public uint Connector;
        public fixed char Friendly[64]; public fixed char Path[128];
    }
    [StructLayout(LayoutKind.Sequential)] struct SourceName { public Header H; public fixed char Gdi[32]; }
    [StructLayout(LayoutKind.Sequential)] struct AdapterName { public Header H; public fixed char Path[128]; }
    [StructLayout(LayoutKind.Sequential)] struct ColorInfo { public Header H; public uint Value, Encoding, Bits; }
    [StructLayout(LayoutKind.Sequential)] struct ColorInfo2 { public Header H; public uint Value, Encoding, Bits, ActiveMode; }
    [StructLayout(LayoutKind.Sequential)] struct SetValue { public Header H; public uint Value; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public ushort SpecVersion, DriverVersion, Size, DriverExtra; public uint Fields;
        public int PosX, PosY; public uint Orientation, FixedOutput;
        public short Color, Duplex, YRes, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public ushort LogPixels; public uint Bpp, Width, Height, Flags, Frequency;
        public uint IcmMethod, IcmIntent, MediaType, DitherType, R1, R2, PanW, PanH;
    }

    [DllImport("user32")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32")] static extern int QueryDisplayConfig(uint flags, ref uint nPaths, [Out] PathInfo[] paths, ref uint nModes, [Out] ModeInfo[] modes, IntPtr topology);
    [DllImport("user32")] static extern int SetDisplayConfig(uint nPaths, PathInfo[]? paths, uint nModes, ModeInfo[]? modes, uint flags);
    [DllImport("user32")] static extern int DisplayConfigGetDeviceInfo(void* info);
    [DllImport("user32")] static extern int DisplayConfigSetDeviceInfo(void* info);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettingsExW(string device, int mode, ref DevMode dm, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsExW(string device, ref DevMode dm, IntPtr hwnd, uint flags, IntPtr param);

    const uint AllPaths = 1, ActivePaths = 2, PathActive = 1, NoMode = 0xffffffff, ModeSource = 1;
    const uint Supplied = 0x20, Validate = 0x40, Apply = 0x80, AllowChanges = 0x400, Extend = 0x4, UseDatabase = 0xF;

    static (PathInfo[] paths, ModeInfo[] modes) Query(uint flags)
    {
        for (var attempt = 0; ; attempt++)
        {
            Check(GetDisplayConfigBufferSizes(flags, out var np, out var nm), "read the screen layout");
            var p = new PathInfo[np]; var m = new ModeInfo[nm];
            var r = QueryDisplayConfig(flags, ref np, p, ref nm, m, IntPtr.Zero);
            if (r == 122 && attempt < 5) continue; // layout changed between the two calls
            Check(r, "read the screen layout");
            return (p[..(int)np], m[..(int)nm]);
        }
    }

    static void Check(int code, string what)
    {
        if (code != 0) throw new InvalidOperationException($"Windows couldn't {what} (error {code}).");
    }

    static (string name, string path) TargetInfo(in PathTarget t)
    {
        var n = new TargetName { H = new Header { Type = 2, Size = (uint)sizeof(TargetName), Adapter = t.Adapter, Id = t.Id } };
        return DisplayConfigGetDeviceInfo(&n) == 0 ? (new string(n.Friendly), new string(n.Path)) : ("", "");
    }

    static string GdiOf(in PathSource s)
    {
        var n = new SourceName { H = new Header { Type = 1, Size = (uint)sizeof(SourceName), Adapter = s.Adapter, Id = s.Id } };
        return DisplayConfigGetDeviceInfo(&n) == 0 ? new string(n.Gdi) : "";
    }

    static string AdapterPath(Luid l)
    {
        var n = new AdapterName { H = new Header { Type = 4, Size = (uint)sizeof(AdapterName), Adapter = l } };
        return DisplayConfigGetDeviceInfo(&n) == 0 ? new string(n.Path) : "";
    }

    static (bool supported, bool on) Hdr(in PathTarget t)
    {
        var c2 = new ColorInfo2 { H = new Header { Type = 15, Size = (uint)sizeof(ColorInfo2), Adapter = t.Adapter, Id = t.Id } };
        if (DisplayConfigGetDeviceInfo(&c2) == 0) return ((c2.Value & 0x10) != 0, c2.ActiveMode == 2);
        var c = new ColorInfo { H = new Header { Type = 9, Size = (uint)sizeof(ColorInfo), Adapter = t.Adapter, Id = t.Id } };
        return DisplayConfigGetDeviceInfo(&c) == 0 ? ((c.Value & 1) != 0, (c.Value & 2) != 0) : (false, false);
    }

    /// <summary>Lists connected screens, including ones that are plugged in but turned off in Windows.</summary>
    public static List<ScreenInfo> List()
    {
        var result = new List<ScreenInfo>();
        var (paths, modes) = Query(ActivePaths);
        foreach (var p in paths)
        {
            var (name, path) = TargetInfo(p.Target);
            if (path == "" || result.Any(r => r.Id == path) || p.Source.ModeIdx >= modes.Length) continue;
            var m = modes[p.Source.ModeIdx];
            var hdr = Hdr(p.Target);
            var hz = p.Target.Refresh.Den == 0 ? 0 : (double)p.Target.Refresh.Num / p.Target.Refresh.Den;
            var upright = p.Target.Rotation is 2 or 4; // turned on its side
            result.Add(new ScreenInfo(path, name == "" ? "Screen" : name, true, m.X == 0 && m.Y == 0,
                m.X, m.Y, (int)(upright ? m.Height : m.Width), (int)(upright ? m.Width : m.Height), hz, hdr.supported, hdr.on, GdiOf(p.Source)));
        }
        foreach (var p in Query(AllPaths).paths)
        {
            if (p.Target.Available == 0) continue;
            var (name, path) = TargetInfo(p.Target);
            if (path == "" || result.Any(r => r.Id == path)) continue;
            result.Add(new ScreenInfo(path, name == "" ? "Screen" : name, false, false, 0, 0, 1920, 1080, 0, false, false, ""));
        }
        return result;
    }

    public static ScreenLayout Capture()
    {
        var (paths, modes) = Query(ActivePaths);
        var layout = new ScreenLayout
        {
            Paths = Convert.ToBase64String(MemoryMarshal.AsBytes(paths.AsSpan())),
            Modes = Convert.ToBase64String(MemoryMarshal.AsBytes(modes.AsSpan())),
        };
        foreach (var l in paths.SelectMany(p => new[] { p.Source.Adapter, p.Target.Adapter }))
            layout.Adapters[l.Value.ToString()] = AdapterPath(l);
        return layout;
    }

    static (PathInfo[], ModeInfo[]) BuildFor(string screenId, bool onlyThis)
    {
        var (paths, modes) = Query(ActivePaths);
        var i = Array.FindIndex(paths, p => TargetInfo(p.Target).path == screenId);
        if (i < 0)
        {
            // Plugged in but not part of the desktop. Windows picks its best mode for us.
            var found = Query(AllPaths).paths.Where(p => p.Target.Available != 0 && TargetInfo(p.Target).path == screenId).ToArray();
            if (found.Length == 0) throw new InvalidOperationException("That screen isn't connected. Turn it on and try again.");
            if (!onlyThis)
            {
                var used = paths.Select(p => (p.Source.Adapter.Value, p.Source.Id)).ToHashSet();
                found = found.Where(p => !used.Contains((p.Source.Adapter.Value, p.Source.Id))).ToArray();
                if (found.Length == 0) throw new InvalidOperationException("The graphics card has no free output for that screen.");
            }
            var fresh = found[0];
            fresh.Flags |= PathActive;
            fresh.Source.ModeIdx = fresh.Target.ModeIdx = NoMode;
            return onlyThis ? ([fresh], []) : ([fresh, .. paths], modes);
        }

        var target = paths[i];
        var origin = modes[target.Source.ModeIdx];
        if (!onlyThis)
        {
            for (var m = 0; m < modes.Length; m++)
                if (modes[m].Type == ModeSource) { modes[m].X -= origin.X; modes[m].Y -= origin.Y; }
            return (paths, modes);
        }
        origin.X = origin.Y = 0;
        var list = new List<ModeInfo> { origin };
        if (target.Target.ModeIdx < modes.Length) { list.Add(modes[target.Target.ModeIdx]); target.Target.ModeIdx = 1; }
        else target.Target.ModeIdx = NoMode;
        target.Source.ModeIdx = 0;
        return ([target], list.ToArray());
    }

    static int Send(PathInfo[] p, ModeInfo[] m, uint flags) =>
        SetDisplayConfig((uint)p.Length, p, (uint)m.Length, m.Length == 0 ? null : m, flags | Supplied | AllowChanges);

    /// <summary>Asks Windows whether the switch would work, without changing anything.</summary>
    public static bool CanSwitch(string screenId, bool onlyThis)
    {
        try { var (p, m) = BuildFor(screenId, onlyThis); return Send(p, m, Validate) == 0; }
        catch (InvalidOperationException) { return false; }
    }

    public static void SwitchTo(string screenId, bool onlyThis)
    {
        var (p, m) = BuildFor(screenId, onlyThis);
        Check(Send(p, m, Apply), "switch screens");
    }

    static (PathInfo[], ModeInfo[]) Unpack(ScreenLayout layout)
    {
        var paths = MemoryMarshal.Cast<byte, PathInfo>(Convert.FromBase64String(layout.Paths)).ToArray();
        var modes = MemoryMarshal.Cast<byte, ModeInfo>(Convert.FromBase64String(layout.Modes)).ToArray();
        var now = Query(AllPaths).paths.Select(p => p.Target.Adapter).DistinctBy(l => l.Value)
            .Select(l => (l, path: AdapterPath(l))).Where(a => a.path != "").ToList();
        Luid Map(Luid old)
        {
            if (!layout.Adapters.TryGetValue(old.Value.ToString(), out var path)) return old;
            foreach (var a in now) if (a.path == path) return a.l;
            return old;
        }
        for (var i = 0; i < paths.Length; i++) { paths[i].Source.Adapter = Map(paths[i].Source.Adapter); paths[i].Target.Adapter = Map(paths[i].Target.Adapter); }
        for (var i = 0; i < modes.Length; i++) modes[i].Adapter = Map(modes[i].Adapter);
        return (paths, modes);
    }

    public static bool CanRestore(ScreenLayout layout) { var (p, m) = Unpack(layout); return Send(p, m, Validate) == 0; }

    /// <summary>Restores a captured layout, falling back to Windows' own saved layout, then to a plain extended desktop.</summary>
    public static bool Restore(ScreenLayout layout)
    {
        try { var (p, m) = Unpack(layout); if (Send(p, m, Apply) == 0) return true; }
        catch (Exception e) when (e is InvalidOperationException or FormatException or ArgumentException) { }
        return SetDisplayConfig(0, null, 0, null, Apply | UseDatabase) == 0
            || SetDisplayConfig(0, null, 0, null, Apply | Extend) == 0;
    }

    public static bool IsActive(string screenId) => Query(ActivePaths).paths.Any(p => TargetInfo(p.Target).path == screenId);

    public static bool SetHdr(string screenId, bool on)
    {
        foreach (var p in Query(ActivePaths).paths)
        {
            if (TargetInfo(p.Target).path != screenId) continue;
            foreach (var type in new uint[] { 16, 10 }) // newer Windows 11 call first, then the original one
            {
                var s = new SetValue { H = new Header { Type = type, Size = (uint)sizeof(SetValue), Adapter = p.Target.Adapter, Id = p.Target.Id }, Value = on ? 1u : 0u };
                if (DisplayConfigSetDeviceInfo(&s) == 0) return true;
            }
        }
        return false;
    }

    static DevMode NewMode() => new() { Size = (ushort)Marshal.SizeOf<DevMode>(), DeviceName = "", FormName = "" };

    /// <summary>Highest refresh rate available at the screen's current resolution.</summary>
    public static int BestRefresh(string gdiName)
    {
        var cur = NewMode();
        if (gdiName == "" || !EnumDisplaySettingsExW(gdiName, -1, ref cur, 0)) return 0;
        var best = (int)cur.Frequency;
        var dm = NewMode();
        for (var i = 0; EnumDisplaySettingsExW(gdiName, i, ref dm, 0); i++)
            if (dm.Width == cur.Width && dm.Height == cur.Height && dm.Bpp == cur.Bpp && dm.Frequency > best) best = (int)dm.Frequency;
        return best;
    }

    public static bool UseBestRefresh(string screenId)
    {
        var s = List().FirstOrDefault(x => x.Id == screenId && x.Active);
        if (s == null) return false;
        var best = BestRefresh(s.GdiName);
        var cur = NewMode();
        if (!EnumDisplaySettingsExW(s.GdiName, -1, ref cur, 0) || best <= cur.Frequency) return false;
        cur.Frequency = (uint)best;
        cur.Fields = 0x400000 | 0x80000 | 0x100000; // frequency, width, height
        return ChangeDisplaySettingsExW(s.GdiName, ref cur, IntPtr.Zero, 0x4 /* temporary */, IntPtr.Zero) == 0;
    }
}

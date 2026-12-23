using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Backstage.Native;

public enum PadAction { None, Yes, Ask }

/// <summary>
/// Turns "both middle buttons are held" into an action. Games use those buttons too, so it takes a long hold,
/// and one hold only ever counts once.
/// </summary>
public sealed class PadHold
{
    public static readonly TimeSpan ToAnswer = TimeSpan.FromSeconds(1), ToAsk = TimeSpan.FromSeconds(3);
    DateTime? since;
    bool used, wasAsking;

    /// <param name="asking">A question is on screen, so a hold answers it. Otherwise a hold brings one up.</param>
    public PadAction Update(bool held, bool asking, DateTime now)
    {
        if (!held) { since = null; used = false; wasAsking = asking; return PadAction.None; }
        if (used) return PadAction.None;
        // A question that appears halfway through a hold needs a full hold of its own.
        if (since == null || asking != wasAsking) { since = now; wasAsking = asking; return PadAction.None; }
        if (now - since < (asking ? ToAnswer : ToAsk)) return PadAction.None;
        used = true;
        return asking ? PadAction.Yes : PadAction.Ask;
    }
}

/// <summary>
/// Reads the two middle buttons of Xbox and PlayStation controllers. PlayStation ones don't show up through the Xbox
/// interface, so they are read directly. It only listens, and looks ten times a second.
/// </summary>
public sealed unsafe class Pads : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] struct XState { public uint Packet; public ushort Buttons; public byte L, R; public short Lx, Ly, Rx, Ry; }
    [StructLayout(LayoutKind.Sequential)] struct RawDevice { public IntPtr Handle; public uint Type; }
    [StructLayout(LayoutKind.Sequential)] struct HidInfo { public uint Size, Type, Vendor, Product, Version; public ushort UsagePage, Usage; public uint Pad1, Pad2; }
    [StructLayout(LayoutKind.Sequential)] struct HidCaps { public ushort Usage, UsagePage, InputLength; public fixed ushort Rest[29]; }

    [DllImport("xinput1_4")] static extern uint XInputGetState(uint slot, out XState s);
    [DllImport("user32", SetLastError = true)] static extern uint GetRawInputDeviceList(RawDevice* list, ref uint count, uint size);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern uint GetRawInputDeviceInfoW(IntPtr device, uint what, void* data, ref uint size);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr sec, uint mode, uint flags, IntPtr template);
    [DllImport("hid")] static extern bool HidD_SetNumInputBuffers(SafeFileHandle h, uint n);
    [DllImport("hid")] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr data);
    [DllImport("hid")] static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid")] static extern int HidP_GetCaps(IntPtr data, out HidCaps caps);

    /// <summary>One PlayStation controller. A read is always left waiting, so the newest report is there at the next look.</summary>
    sealed class Sony : IDisposable
    {
        readonly FileStream file; readonly byte[] buffer; Task<int>? reading;
        public readonly string Path; public readonly uint Product; public bool Gone, Held; public byte[] Last = [];

        Sony(string path, uint product, FileStream f, int length) { Path = path; Product = product; file = f; buffer = new byte[length]; }

        public static Sony? Open(string path, uint product)
        {
            var h = CreateFileW(path, 0x80000000, 3, 0, 3, 0x40000000, 0);
            if (h.IsInvalid) { h.Dispose(); return null; }
            HidD_SetNumInputBuffers(h, 2); // only the newest matter
            var length = 0;
            if (HidD_GetPreparsedData(h, out var data)) { if (HidP_GetCaps(data, out var caps) == 0x110000) length = caps.InputLength; HidD_FreePreparsedData(data); }
            if (length < 10) { h.Dispose(); return null; }
            return new(path, product, new FileStream(h, FileAccess.Read, 0, true), length);
        }

        public void Look()
        {
            for (var i = 0; i < 4 && !Gone; i++)
            {
                reading ??= file.ReadAsync(buffer, 0, buffer.Length);
                if (!reading.IsCompleted) return;
                if (!reading.IsCompletedSuccessfully || reading.Result == 0) { _ = reading.Exception; Gone = true; Held = false; return; }
                Last = buffer[..reading.Result];
                if (BothHeld(Product, Last) is { } held) Held = held;
                reading = null;
            }
        }
        public void Dispose() { try { file.Dispose(); } catch (IOException) { } }
    }

    const uint DualSense = 0x0CE6, DualSenseEdge = 0x0DF2;
    static readonly uint[] SonyPads = [DualSense, DualSenseEdge, 0x05C4, 0x09CC, 0x0BA0];

    /// <summary>
    /// Whether Create (or Share) and Options are both down. Null if this isn't a report with buttons in it.
    /// The buttons sit in a different place depending on the controller, the cable or Bluetooth, and the Bluetooth mode.
    /// </summary>
    internal static bool? BothHeld(uint product, ReadOnlySpan<byte> r)
    {
        var five = product is DualSense or DualSenseEdge;
        var at = r.Length < 10 ? -1 : (r[0], five) switch
        {
            (0x01, true) => r.Length == 64 ? 9 : 6, // cable, or basic Bluetooth
            (0x31, true) => 10,
            (0x01, false) => 6,
            (0x11, false) => 8,
            _ => -1,
        };
        return at < 0 || at >= r.Length ? null : (r[at] & 0x30) == 0x30;
    }

    readonly List<Sony> sony = new();
    readonly bool[] xbox = new bool[4];
    DateTime nextSearch;

    public bool Any => sony.Count > 0 || xbox.Contains(true);
    /// <summary>What the two buttons are called on the controller that's connected.</summary>
    public string Buttons => sony.Count == 0 ? xbox.Contains(true) ? "View and Menu" : "" : sony[0].Product is DualSense or DualSenseEdge ? "Create and Options" : "Share and Options";
    internal string Describe() => string.Join("; ", sony.Select(s => $"product {s.Product:X4}, {s.Last.Length}-byte report, type {(s.Last.Length > 0 ? s.Last[0].ToString("X2") : "none")}, start {Convert.ToHexString(s.Last.AsSpan(0, Math.Min(12, s.Last.Length)))}, held {s.Held}")) + $" | Xbox pads {xbox.Count(x => x)}";

    /// <summary>True while both buttons are held on any controller.</summary>
    public bool Look()
    {
        var search = DateTime.UtcNow >= nextSearch;
        if (search) { nextSearch = DateTime.UtcNow.AddSeconds(3); FindSony(); }
        var held = false;
        for (uint i = 0; i < 4; i++)
        {
            if (!xbox[i] && !search) continue; // asking about empty slots is slow
            xbox[i] = XInputGetState(i, out var s) == 0;
            held |= xbox[i] && (s.Buttons & 0x30) == 0x30;
        }
        foreach (var p in sony) { p.Look(); held |= p.Held; }
        foreach (var p in sony.Where(p => p.Gone).ToList()) { p.Dispose(); sony.Remove(p); }
        return held;
    }

    void FindSony()
    {
        uint count = 0;
        GetRawInputDeviceList(null, ref count, (uint)sizeof(RawDevice));
        if (count == 0) return;
        var list = new RawDevice[count + 8]; count = (uint)list.Length;
        uint got; fixed (RawDevice* p = list) got = GetRawInputDeviceList(p, ref count, (uint)sizeof(RawDevice));
        if (got == uint.MaxValue) return;
        foreach (var d in list.Take((int)got).Where(d => d.Type == 2))
        {
            var info = new HidInfo { Size = (uint)sizeof(HidInfo) }; var size = info.Size;
            if (GetRawInputDeviceInfoW(d.Handle, 0x2000000b, &info, ref size) is 0 or uint.MaxValue) continue;
            if (info.Vendor != 0x054C || !SonyPads.Contains(info.Product) || info.UsagePage != 1 || info.Usage is not (4 or 5)) continue;
            uint chars = 0; GetRawInputDeviceInfoW(d.Handle, 0x20000007, null, ref chars);
            var name = new char[chars + 1];
            fixed (char* c = name) if (GetRawInputDeviceInfoW(d.Handle, 0x20000007, c, ref chars) is 0 or uint.MaxValue) continue;
            var path = new string(name).TrimEnd('\0');
            if (sony.All(s => s.Path != path) && Sony.Open(path, info.Product) is { } pad) sony.Add(pad);
        }
    }

    public void Release() { foreach (var s in sony) s.Dispose(); sony.Clear(); Array.Clear(xbox); }
    public void Dispose() => Release();
}

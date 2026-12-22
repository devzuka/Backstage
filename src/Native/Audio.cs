using System.Runtime.InteropServices;

namespace Backstage.Native;

public sealed record AudioOutput(string Id, string Name, bool Active);

/// <summary>Lists sound outputs and changes the default one.</summary>
public static class Audio
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class EnumeratorClass { }
    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")] class PolicyClass { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int stateMask, out ICollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
    }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ICollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IDevice device);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, out IntPtr o);
        [PreserveSig] int OpenPropertyStore(int access, out IStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int i, out PropKey key);
        [PreserveSig] int GetValue(ref PropKey key, out PropVariant value);
    }
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(); [PreserveSig] int GetDeviceFormat(); [PreserveSig] int ResetDeviceFormat();
        [PreserveSig] int SetDeviceFormat(); [PreserveSig] int GetProcessingPeriod(); [PreserveSig] int SetProcessingPeriod();
        [PreserveSig] int GetShareMode(); [PreserveSig] int SetShareMode(); [PreserveSig] int GetPropertyValue(); [PreserveSig] int SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
    }
    [StructLayout(LayoutKind.Sequential)] struct PropKey { public Guid Id; public int Pid; }
    [StructLayout(LayoutKind.Sequential)] struct PropVariant { public ushort Vt, R1, R2, R3; public IntPtr Ptr, Ptr2; }
    [DllImport("ole32")] static extern int PropVariantClear(ref PropVariant v);

    static string NameOf(IDevice d)
    {
        if (d.OpenPropertyStore(0, out var store) != 0) return "";
        var key = new PropKey { Id = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Pid = 14 };
        if (store.GetValue(ref key, out var v) != 0) return "";
        try { return v.Vt == 31 ? Marshal.PtrToStringUni(v.Ptr) ?? "" : ""; }
        finally { PropVariantClear(ref v); }
    }

    public static List<AudioOutput> List()
    {
        var result = new List<AudioOutput>();
        try
        {
            var e = (IEnumerator)new EnumeratorClass();
            // Active or unplugged: a TV that's asleep still shows up so it can be picked.
            if (e.EnumAudioEndpoints(0, 1 | 8, out var all) != 0) return result;
            all.GetCount(out var n);
            for (var i = 0; i < n; i++)
            {
                if (all.Item(i, out var d) != 0) continue;
                d.GetId(out var id); d.GetState(out var state);
                var name = NameOf(d);
                if (name != "") result.Add(new AudioOutput(id, name, state == 1));
            }
        }
        catch (COMException) { }
        return result;
    }

    public static string? DefaultId()
    {
        try
        {
            var e = (IEnumerator)new EnumeratorClass();
            if (e.GetDefaultAudioEndpoint(0, 0, out var d) != 0) return null;
            d.GetId(out var id);
            return id;
        }
        catch (COMException) { return null; }
    }

    /// <summary>Changes where games and media play. The voice chat device is left as it is.</summary>
    public static bool SetDefault(string id)
    {
        try
        {
            var p = (IPolicyConfig)new PolicyClass();
            return p.SetDefaultEndpoint(id, 0) == 0 & p.SetDefaultEndpoint(id, 1) == 0;
        }
        catch (Exception e) when (e is COMException or InvalidCastException) { return false; }
    }
}

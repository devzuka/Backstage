using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Backstage.Core;

public sealed record TvDevice(string Name, string Address, string Mac);

/// <summary>Turning a TV on over the home network. Tests swap this for a fake.</summary>
public interface ITv
{
    void Wake(string mac, string address);
    /// <summary>Whether the TV is reachable. A TV that is fully off isn't.</summary>
    bool Answers(string mac, string address);
}

/// <summary>
/// Uses Wake-on-LAN, which most TVs with a "turn on over Wi-Fi" setting understand. Everything stays on the local network.
/// </summary>
public sealed partial class Tv : ITv
{
    [StructLayout(LayoutKind.Sequential)] unsafe struct Neighbour { public uint Index, Length; public fixed byte Mac[8]; public uint Address, Type; }
    [DllImport("iphlpapi")] static extern unsafe int SendARP(uint address, uint source, byte* mac, ref uint length);
    [DllImport("iphlpapi")] static extern unsafe int GetIpNetTable(byte* table, ref uint size, bool sort);

    [GeneratedRegex("^(?:[0-9A-F]{2}[:-]?){5}[0-9A-F]{2}$", RegexOptions.IgnoreCase)] private static partial Regex MacShape();
    [GeneratedRegex(@"^LOCATION:\s*(\S+)", RegexOptions.IgnoreCase | RegexOptions.Multiline)] private static partial Regex Location();
    [GeneratedRegex(@"\bTV\b|webos|bravia|roku|vizio|hisense|tizen", RegexOptions.IgnoreCase)] private static partial Regex LooksLikeTv();

    /// <summary>Tidies an address typed by hand into "AA:BB:CC:DD:EE:FF". Null if it isn't one.</summary>
    public static string? TidyMac(string text)
    {
        text = text.Trim();
        if (!MacShape().IsMatch(text)) return null;
        var hex = text.Replace(":", "").Replace("-", "").ToUpperInvariant();
        return hex is "000000000000" or "FFFFFFFFFFFF" ? null : string.Join(":", hex.Chunk(2).Select(c => new string(c)));
    }

    /// <summary>The standard wake message: six FF bytes, then the address sixteen times.</summary>
    internal static byte[] Packet(string mac)
    {
        var one = mac.Split(':').Select(p => byte.Parse(p, NumberStyles.HexNumber)).ToArray();
        return Enumerable.Repeat((byte)0xFF, 6).Concat(Enumerable.Repeat(one, 16).SelectMany(b => b)).ToArray();
    }

    static IEnumerable<(IPAddress Mine, IPAddress Broadcast)> Networks() =>
        from n in NetworkInterface.GetAllNetworkInterfaces()
        where n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
        from a in n.GetIPProperties().UnicastAddresses
        where a.Address.AddressFamily == AddressFamily.InterNetwork
        select (a.Address, new IPAddress(a.Address.GetAddressBytes().Zip(a.IPv4Mask.GetAddressBytes(), (x, m) => (byte)(x | ~m)).ToArray()));

    public void Wake(string mac, string address)
    {
        if (TidyMac(mac) is not { } tidy) return;
        var packet = Packet(tidy);
        foreach (var (mine, broadcast) in Networks())
        {
            try
            {
                using var udp = new UdpClient(new IPEndPoint(mine, 0)) { EnableBroadcast = true };
                udp.Send(packet, new IPEndPoint(broadcast, 9));
                udp.Send(packet, new IPEndPoint(IPAddress.Broadcast, 9));
                if (IPAddress.TryParse(address, out var ip)) udp.Send(packet, new IPEndPoint(ip, 9));
            }
            catch (SocketException) { } // a network that can't broadcast, such as a VPN
        }
    }

    public bool Answers(string mac, string address) =>
        Ping(address) || (AddressOf(mac) is { } now && now != address && Ping(now)); // the router may have given it a new address

    static bool Ping(string address)
    {
        if (!IPAddress.TryParse(address, out var ip)) return false;
        try { using var p = new Ping(); return p.Send(ip, 700).Status == IPStatus.Success; }
        catch (PingException) { return false; }
    }

    static unsafe string? MacOf(IPAddress ip)
    {
        var mac = stackalloc byte[8]; uint n = 6;
        return SendARP(BitConverter.ToUInt32(ip.GetAddressBytes()), 0, mac, ref n) == 0 && n == 6 ? TidyMac(Convert.ToHexString(new ReadOnlySpan<byte>(mac, 6))) : null;
    }

    static unsafe string? AddressOf(string mac)
    {
        uint size = 0;
        GetIpNetTable(null, ref size, false);
        if (size == 0) return null;
        size += 1024; var buffer = new byte[size];
        fixed (byte* p = buffer)
        {
            if (GetIpNetTable(p, ref size, false) != 0) return null;
            var rows = (Neighbour*)(p + 4);
            for (var i = 0; i < *(int*)p; i++)
                if (rows[i].Length == 6 && rows[i].Type != 2 && TidyMac(Convert.ToHexString(new ReadOnlySpan<byte>(rows[i].Mac, 6))) == mac) return new IPAddress(rows[i].Address).ToString();
        }
        return null;
    }

    /// <summary>Asks the home network which TVs and players are on it. The TV has to be on for this.</summary>
    public static async Task<List<TvDevice>> FindAsync()
    {
        var replies = new Dictionary<string, string>(); // address, where it describes itself
        await Task.WhenAll(Networks().Select(async n =>
        {
            try
            {
                using var udp = new UdpClient(new IPEndPoint(n.Mine, 0));
                foreach (var kind in new[] { "urn:lge-com:service:webos-second-screen:1", "urn:dial-multiscreen-org:service:dial:1", "urn:schemas-upnp-org:device:MediaRenderer:1" })
                {
                    var ask = Encoding.ASCII.GetBytes($"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {kind}\r\n\r\n");
                    await udp.SendAsync(ask, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900));
                }
                using var stop = new CancellationTokenSource(3200);
                while (true)
                {
                    var r = await udp.ReceiveAsync(stop.Token);
                    var from = r.RemoteEndPoint.Address.ToString();
                    if (Location().Match(Encoding.ASCII.GetString(r.Buffer)) is { Success: true } m) lock (replies) replies.TryAdd(from, m.Groups[1].Value);
                }
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException) { }
        }));

        var mine = Networks().Select(n => n.Mine.ToString()).ToHashSet();
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(3), MaxResponseContentBufferSize = 200_000 };
        var found = await Task.WhenAll(replies.Where(r => !mine.Contains(r.Key)).Select(async r =>
        {
            // Only ever ask the device that replied about itself.
            if (!Uri.TryCreate(r.Value, UriKind.Absolute, out var uri) || uri.Scheme != "http" || uri.Host != r.Key) return default;
            var ip = IPAddress.Parse(r.Key);
            if (await Task.Run(() => MacOf(ip)) is not { } mac) return default;
            var (name, isTv) = (r.Key, false);
            try { (name, isTv) = Describe(await http.GetStringAsync(uri)) is var d && d.Name != "" ? d : (r.Key, d.IsTv); }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or XmlException) { }
            return (Tv: new TvDevice(name, r.Key, mac), IsTv: isTv);
        }));
        return found.Where(f => f.Tv != null).OrderByDescending(f => f.IsTv).ThenBy(f => f.Tv.Name).Select(f => f.Tv).DistinctBy(t => t.Mac).ToList();
    }

    internal static (string Name, bool IsTv) Describe(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var all = XDocument.Load(reader).Descendants().ToList();
        string Get(string k) => all.FirstOrDefault(e => e.Name.LocalName == k)?.Value.Trim() ?? "";
        var name = Get("friendlyName");
        return (name.Length > 60 ? name[..60] : name, LooksLikeTv().IsMatch($"{name} {Get("modelName")} {Get("modelDescription")} {Get("manufacturer")}"));
    }
}

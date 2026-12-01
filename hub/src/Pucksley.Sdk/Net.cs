using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Pucksley.Sdk;

/// <summary>One SSDP (UPnP) answer.</summary>
public sealed record SsdpResponse(IPEndPoint From, string Location, string SearchTarget, string Usn, IReadOnlyDictionary<string, string> Headers);

/// <summary>One mDNS (Bonjour) service instance: its name (e.g. <c>RINCON_…@Kitchen</c>), its IPv4 address and port.</summary>
public sealed record MdnsService(string Instance, IPAddress Address, int Port);

/// <summary>LAN discovery and wake-up helpers shared by device plugins.</summary>
public static class LanTools
{
    /// <summary>
    /// SSDP M-SEARCH on every IPv4 interface, e.g. <c>urn:schemas-upnp-org:device:ZonePlayer:1</c>
    /// (Sonos) or <c>roku:ecp</c>. Returns distinct answers (by USN) heard within <paramref name="timeout"/>.
    /// </summary>
    public static async Task<IReadOnlyList<SsdpResponse>> SsdpSearchAsync(string searchTarget, TimeSpan timeout, CancellationToken cancel = default)
    {
        var results = new Dictionary<string, SsdpResponse>(StringComparer.OrdinalIgnoreCase);
        var request = Encoding.ASCII.GetBytes(
            "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\n" +
            $"MX: {Math.Max(1, (int)timeout.TotalSeconds)}\r\nST: {searchTarget}\r\n\r\n");
        var target = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
        var sockets = new List<UdpClient>();
        try
        {
            foreach (var addr in LocalIPv4Addresses())
            {
                try
                {
                    var udp = new UdpClient(new IPEndPoint(addr, 0));
                    udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);
                    sockets.Add(udp);
                    await udp.SendAsync(request, target, cancel).ConfigureAwait(false);
                    await Task.Delay(30, cancel).ConfigureAwait(false);
                    await udp.SendAsync(request, target, cancel).ConfigureAwait(false);
                }
                catch (SocketException) { }
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(timeout);
            var tasks = sockets.Select(s => ReceiveAll(s, results, cts.Token)).ToArray();
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        finally
        {
            foreach (var s in sockets) s.Dispose();
        }
        cancel.ThrowIfCancellationRequested();
        lock (results) return results.Values.ToList();
    }

    static async Task ReceiveAll(UdpClient udp, Dictionary<string, SsdpResponse> into, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await udp.ReceiveAsync(cancel).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (SocketException) { return; }
            catch (ObjectDisposedException) { return; }
            var text = Encoding.UTF8.GetString(r.Buffer);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in text.Split("\r\n").Skip(1))
            {
                int colon = line.IndexOf(':');
                if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
            if (!headers.TryGetValue("LOCATION", out var location)) continue;
            headers.TryGetValue("ST", out var st);
            headers.TryGetValue("USN", out var usn);
            lock (into) into[usn ?? location] = new SsdpResponse(r.RemoteEndPoint, location, st ?? "", usn ?? "", headers);
        }
    }

    /// <summary>
    /// mDNS browse for <paramref name="serviceType"/> (e.g. <c>_sonos._tcp</c>) on every IPv4
    /// interface: the instances that answer within <paramref name="timeout"/>.
    /// </summary>
    /// <remarks>
    /// The question goes out from the mDNS port itself, so devices answer by multicast. A firewall
    /// that blocks what nobody asked for but lets mDNS in (Omarchy's ufw does) passes those answers,
    /// where it drops SSDP's: they come back to whatever port the search went out from. Returns
    /// nothing if the mDNS port can't be opened.
    /// </remarks>
    public static async Task<IReadOnlyList<MdnsService>> MdnsBrowseAsync(string serviceType, TimeSpan timeout, CancellationToken cancel = default)
    {
        var group = IPAddress.Parse("224.0.0.251");
        var target = new IPEndPoint(group, MdnsPort);
        var found = new MdnsRecords();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var locals = LocalIPv4Addresses().ToList();
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
        }
        catch (SocketException)
        {
            return [];
        }
        foreach (var local in locals)
        {
            try { socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(group, local)); }
            catch (SocketException) { }  // already a member through this address, or it can't multicast
        }

        var question = MdnsQuestion(serviceType);
        async Task AskAsync()
        {
            foreach (var local in locals)
            {
                try
                {
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
                    await socket.SendToAsync(question, SocketFlags.None, target, cancel).ConfigureAwait(false);
                }
                catch (SocketException) { }
            }
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        cts.CancelAfter(timeout);
        var buffer = new byte[9000];
        await AskAsync().ConfigureAwait(false);
        DateTime? askAgainAt = DateTime.UtcNow + TimeSpan.FromSeconds(1);  // once more, in case the first got lost
        while (!cts.IsCancellationRequested)
        {
            try
            {
                if (askAgainAt <= DateTime.UtcNow)
                {
                    askAgainAt = null;
                    await AskAsync().ConfigureAwait(false);
                }
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                if (askAgainAt is { } at) wait.CancelAfter(at - DateTime.UtcNow);
                var r = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), wait.Token).ConfigureAwait(false);
                found.Read(buffer.AsSpan(0, r.ReceivedBytes), ((IPEndPoint)r.RemoteEndPoint).Address);
            }
            catch (OperationCanceledException) when (!cts.IsCancellationRequested) { }  // time to ask again
            catch (OperationCanceledException) { break; }
            catch (SocketException) { break; }
        }
        cancel.ThrowIfCancellationRequested();
        return found.Services(serviceType);
    }

    const int MdnsPort = 5353;

    /// <summary>A one-question mDNS query: PTR records for <c>{serviceType}.local</c>, answers by multicast.</summary>
    internal static byte[] MdnsQuestion(string serviceType)
    {
        var packet = new List<byte> { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };  // id 0, a query, one question
        foreach (var label in $"{serviceType.Trim('.')}.local".Split('.'))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            packet.Add((byte)bytes.Length);
            packet.AddRange(bytes);
        }
        packet.AddRange([0, 0, 12, 0, 1]);  // end of name, type PTR, class IN
        return packet.ToArray();
    }

    /// <summary>The PTR, SRV and A records heard in mDNS answers, gathered across packets.</summary>
    internal sealed class MdnsRecords
    {
        // keys are lower-case full names ("kitchen._sonos._tcp.local")
        readonly Dictionary<string, (string Name, IPAddress From)> _instances = [];  // instance → its own label, who said so
        readonly Dictionary<string, List<string>> _byService = [];                   // service type → instances
        readonly Dictionary<string, (string Target, int Port)> _srv = [];            // instance → host, port
        readonly Dictionary<string, IPAddress> _a = [];                              // host → IPv4 address

        /// <summary>Reads one packet; anything malformed is ignored from that point on.</summary>
        public void Read(ReadOnlySpan<byte> p, IPAddress from)
        {
            if (p.Length < 12 || (p[2] & 0x80) == 0) return;  // too short, or a question rather than an answer
            int questions = U16(p, 4), records = U16(p, 6) + U16(p, 8) + U16(p, 10);
            int pos = 12;
            for (int i = 0; i < questions; i++)
            {
                if (ReadName(p, ref pos) is null || pos + 4 > p.Length) return;
                pos += 4;
            }
            for (int i = 0; i < records; i++)
            {
                if (ReadName(p, ref pos) is not { } name || pos + 10 > p.Length) return;
                int type = U16(p, pos), length = U16(p, pos + 8);
                uint ttl = (uint)(U16(p, pos + 4) << 16 | U16(p, pos + 6));
                int data = pos + 10;
                if (data + length > p.Length) return;
                var key = Key(name);
                switch (type)
                {
                    case 12 when ttl > 0:  // PTR: service type → instance (TTL 0 says it's going)
                        int at = data;
                        if (ReadName(p, ref at) is { Count: > 0 } instance)
                        {
                            var instanceKey = Key(instance);
                            _instances[instanceKey] = (instance[0], from);
                            if (!_byService.TryGetValue(key, out var list)) _byService[key] = list = [];
                            if (!list.Contains(instanceKey)) list.Add(instanceKey);
                        }
                        break;
                    case 33 when length >= 7:  // SRV: priority, weight, port, target
                        int targetAt = data + 6;
                        if (ReadName(p, ref targetAt) is { } target) _srv[key] = (Key(target), U16(p, data + 4));
                        break;
                    case 1 when length == 4:  // A
                        _a[key] = new IPAddress(p.Slice(data, 4));
                        break;
                }
                pos = data + length;
            }
        }

        /// <summary>
        /// The instances of <paramref name="serviceType"/>, each at the address its SRV target has, or
        /// the address its answer came from when the answer didn't say.
        /// </summary>
        public IReadOnlyList<MdnsService> Services(string serviceType)
        {
            if (!_byService.TryGetValue(Key($"{serviceType.Trim('.')}.local".Split('.')), out var keys)) return [];
            var result = new List<MdnsService>();
            foreach (var k in keys)
            {
                var (name, from) = _instances[k];
                var address = from;
                int port = 0;
                if (_srv.TryGetValue(k, out var srv))
                {
                    port = srv.Port;
                    if (_a.TryGetValue(srv.Target, out var a)) address = a;
                }
                result.Add(new MdnsService(name, address, port));
            }
            return result;
        }

        static string Key(IReadOnlyList<string> labels) => string.Join('.', labels).ToLowerInvariant();

        static int U16(ReadOnlySpan<byte> p, int at) => p[at] << 8 | p[at + 1];

        /// <summary>A name's labels, following compression pointers; null if it runs off the end or loops.</summary>
        static List<string>? ReadName(ReadOnlySpan<byte> p, ref int pos)
        {
            var labels = new List<string>();
            int i = pos, jumps = 0;
            int? after = null;
            while (true)
            {
                if (i >= p.Length) return null;
                int len = p[i];
                if (len == 0)
                {
                    i++;
                    break;
                }
                if ((len & 0xC0) == 0xC0)
                {
                    if (i + 1 >= p.Length || ++jumps > 32) return null;
                    after ??= i + 2;
                    i = (len & 0x3F) << 8 | p[i + 1];
                    continue;
                }
                if ((len & 0xC0) != 0 || i + 1 + len > p.Length) return null;
                labels.Add(Encoding.UTF8.GetString(p.Slice(i + 1, len)));
                i += 1 + len;
            }
            pos = after ?? i;
            return labels;
        }
    }

    /// <summary>The machine's IPv4 addresses on interfaces that are up (not loopback).</summary>
    public static IEnumerable<IPAddress> LocalIPv4Addresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(u => u.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
            .Distinct();

    /// <summary>Wake-on-LAN magic packet to <paramref name="mac"/> ("AA:BB:CC:DD:EE:FF" or "AABBCCDDEEFF").</summary>
    public static async Task WakeOnLanAsync(string mac, CancellationToken cancel = default)
    {
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray());
        if (hex.Length != 12) throw new PluginException($"'{mac}' isn't a MAC address.");
        var macBytes = Convert.FromHexString(hex);
        var packet = new byte[6 + 16 * 6];
        for (int i = 0; i < 6; i++) packet[i] = 0xFF;
        for (int i = 0; i < 16; i++) macBytes.CopyTo(packet, 6 + i * 6);
        // To 255.255.255.255 and to each interface's own broadcast address, from that interface:
        // on a machine with several adapters (Hyper-V, VPNs) the global broadcast can leave by the
        // wrong one.
        var targets = new List<(IPAddress Local, IPAddress Broadcast)> { (IPAddress.Any, IPAddress.Broadcast) };
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
            foreach (var u in nic.GetIPProperties().UnicastAddresses)
            {
                if (u.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(u.Address) || u.IPv4Mask is null) continue;
                var ip = u.Address.GetAddressBytes();
                var mask = u.IPv4Mask.GetAddressBytes();
                var bc = new byte[4];
                for (int i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~mask[i]);
                targets.Add((u.Address, new IPAddress(bc)));
            }
        for (int round = 0; round < 3; round++)
        {
            foreach (var (local, broadcast) in targets)
            {
                try
                {
                    using var udp = new UdpClient(new IPEndPoint(local, 0)) { EnableBroadcast = true };
                    await udp.SendAsync(packet, new IPEndPoint(broadcast, 9), cancel).ConfigureAwait(false);
                    await udp.SendAsync(packet, new IPEndPoint(broadcast, 7), cancel).ConfigureAwait(false);
                }
                catch (SocketException) { }
            }
            await Task.Delay(100, cancel).ConfigureAwait(false);
        }
    }
}

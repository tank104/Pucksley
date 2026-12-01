using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Makaretu.Dns;
using Microsoft.Extensions.Logging;

namespace Pucksley.Core.Hosting;

/// <summary>One network this machine is on, and the IPv4 addresses it has there.</summary>
public sealed record LanInterface(string Id, string Name, IReadOnlyList<IPAddress> Addresses);

/// <summary>
/// Announces the hub on the LAN as <c>_pucksley._tcp</c> so pucks find it without being told an
/// address. (In Docker this needs host networking.)
/// <para>
/// Each network the machine is on gets its own announcement, carrying only the address the hub has
/// on that network. A puck connects to the first address it's told, and a machine with Docker, a
/// virtual machine or a VPN has addresses a puck can't reach.
/// </para>
/// <para>
/// The networks are looked at again whenever they change, and every few seconds: a hub that starts
/// at login is often running before the network has given the machine an address.
/// </para>
/// </summary>
public sealed class MdnsAdvertiser : IDisposable
{
    internal sealed record Hub(string Instance, string HubId, int Port);

    sealed record Announcement(string Addresses, IDisposable Service);

    static readonly TimeSpan Recheck = TimeSpan.FromSeconds(10);
    static readonly TimeSpan AfterAChange = TimeSpan.FromMilliseconds(500);

    readonly ILogger<MdnsAdvertiser> _log;
    readonly Func<IReadOnlyList<LanInterface>> _interfaces;
    readonly Func<LanInterface, Hub, IDisposable> _open;
    readonly object _gate = new();
    readonly Dictionary<string, Announcement> _announcing = new(StringComparer.Ordinal);
    readonly HashSet<string> _failed = new(StringComparer.Ordinal);
    Hub? _hub;
    Timer? _timer;
    bool _saidWaiting;

    public MdnsAdvertiser(ILogger<MdnsAdvertiser> log) : this(log, LanInterfaces, Open) { }

    /// <summary>For tests: the machine's networks and the announcing itself are stand-ins.</summary>
    internal MdnsAdvertiser(ILogger<MdnsAdvertiser> log, Func<IReadOnlyList<LanInterface>> interfaces, Func<LanInterface, Hub, IDisposable> open)
    {
        _log = log;
        _interfaces = interfaces;
        _open = open;
    }

    public bool Running { get { lock (_gate) return _hub is not null; } }

    public void Start(string hubName, string hubId, int port)
    {
        lock (_gate)
        {
            if (_hub is not null) return;
            var instance = new string(("Pucksley " + hubName).Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-').ToArray());
            _hub = new Hub(instance, hubId, port);
            _saidWaiting = false;
            Refresh();
            _timer = new Timer(_ => Refresh(), null, Recheck, Recheck);
            NetworkChange.NetworkAddressChanged += OnAddressChanged;
        }
    }

    /// <summary>Stops announcing (this hub stopped taking pucks).</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (_hub is null) return;
            Dispose();
            _log.LogInformation("Stopped announcing the hub on the LAN");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            NetworkChange.NetworkAddressChanged -= OnAddressChanged;
            _timer?.Dispose();
            _timer = null;
            _hub = null;
            foreach (var a in _announcing.Values) Close(a);
            _announcing.Clear();
            _failed.Clear();
        }
    }

    // Addresses often change in a burst (the link comes up, then DHCP answers): look once it has settled
    void OnAddressChanged(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            try { _timer?.Change(AfterAChange, Recheck); }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Brings the announcements in line with the networks the machine is on now.</summary>
    internal void Refresh()
    {
        lock (_gate)
        {
            if (_hub is not { } hub) return;
            IReadOnlyList<LanInterface> now;
            try { now = _interfaces(); }
            catch (Exception e)
            {
                _log.LogDebug("Couldn't list the networks ({Message}); announcing as before", e.Message);
                return;
            }

            bool changed = false;
            foreach (var (id, was) in _announcing.ToList())
            {
                var nic = now.FirstOrDefault(n => n.Id == id);
                if (nic is not null && Text(nic) == was.Addresses) continue;
                Close(was);   // the network went, or the hub's address on it changed
                _announcing.Remove(id);
                changed = true;
            }
            foreach (var nic in now)
            {
                if (_announcing.ContainsKey(nic.Id)) continue;
                try
                {
                    _announcing[nic.Id] = new Announcement(Text(nic), _open(nic, hub));
                    _failed.Remove(nic.Id);
                    changed = true;
                }
                catch (Exception e)
                {
                    // tried again at the next look; said once
                    if (_failed.Add(nic.Id))
                        _log.LogWarning("Couldn't announce the hub on {Network} ({Message}); a puck there needs the hub address typed in", nic.Name, e.Message);
                }
            }
            _failed.RemoveWhere(id => now.All(n => n.Id != id));

            if (_announcing.Count == 0)
            {
                if (!changed && _saidWaiting) return;
                _saidWaiting = true;
                _log.LogInformation("No network to announce the hub on yet; pucks will find it once there is one");
            }
            else if (changed)
            {
                _saidWaiting = false;
                var where = now.Where(n => _announcing.ContainsKey(n.Id)).Select(n => $"{Text(n)} ({n.Name})");
                _log.LogInformation("Announcing the hub on the LAN (mDNS _pucksley._tcp, port {Port}) at {Addresses}", hub.Port, string.Join(", ", where));
            }
        }
    }

    static string Text(LanInterface nic) => string.Join(" ", nic.Addresses);

    static void Close(Announcement a)
    {
        try { a.Service.Dispose(); }
        catch (Exception) { }
    }

    /// <summary>The networks a puck could be on: every interface that's up and has an IPv4 address, except loopback.</summary>
    internal static IReadOnlyList<LanInterface> LanInterfaces()
    {
        var result = new List<LanInterface>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || !nic.SupportsMulticast) continue;
                var addresses = nic.GetIPProperties().UnicastAddresses
                    .Select(u => u.Address)
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                    .ToList();
                if (addresses.Count > 0) result.Add(new LanInterface(nic.Id, nic.Name, addresses));
            }
            catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or IOException)
            {
                // an interface that went away while it was being read
            }
        }
        return result;
    }

    /// <summary>Answers mDNS questions on one network, with the hub's addresses on that network.</summary>
    static IDisposable Open(LanInterface nic, Hub hub)
    {
        // Every network's responder hears a question (they share the mDNS port), and a reply sent
        // straight to the asker would leave by whichever network routes to it, carrying another
        // network's address. Multicast replies go out on the responder's own network only.
        MulticastService.EnableUnicastAnswers = false;
        var mdns = new MulticastService(all => all.Where(n => n.Id == nic.Id)) { UseIpv6 = false };   // pucks use IPv4
        var sd = new ServiceDiscovery(mdns);
        try
        {
            var profile = new ServiceProfile(hub.Instance, "_pucksley._tcp", (ushort)hub.Port, nic.Addresses);
            profile.AddProperty("path", "/puck");
            profile.AddProperty("id", hub.HubId);
            profile.AddProperty("v", "1");
            sd.Advertise(profile);
            mdns.Start();
            return new Responder(mdns, sd);
        }
        catch
        {
            new Responder(mdns, sd).Dispose();
            throw;
        }
    }

    sealed class Responder(MulticastService mdns, ServiceDiscovery sd) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                sd.Dispose();
                mdns.Stop();
                mdns.Dispose();
            }
            catch (Exception) { }
        }
    }
}

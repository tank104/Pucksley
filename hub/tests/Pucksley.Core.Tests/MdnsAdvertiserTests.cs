using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Pucksley.Core.Hosting;

namespace Pucksley.Core.Tests;

/// <summary>
/// How the hub announces itself to pucks: once per network, with the address it has on that
/// network, kept right as the machine's networks come, go and change address.
/// </summary>
public sealed class MdnsAdvertiserTests
{
    /// <summary>The machine's networks (set by the test) and what is being announced on each.</summary>
    sealed class Networks
    {
        public List<LanInterface> Now = [];
        public readonly Dictionary<string, string> Announced = [];
        public readonly List<string> Events = [];
        public string? FailOn;

        public MdnsAdvertiser Advertiser() => new(NullLogger<MdnsAdvertiser>.Instance, () => Now.ToList(), Open);

        IDisposable Open(LanInterface nic, MdnsAdvertiser.Hub hub)
        {
            if (nic.Name == FailOn) throw new InvalidOperationException("port in use");
            var addresses = string.Join(" ", nic.Addresses);
            Announced[nic.Name] = addresses;
            Events.Add($"open {nic.Name} {addresses} as {hub.Instance}:{hub.Port}");
            return new Closer(() =>
            {
                Announced.Remove(nic.Name);
                Events.Add($"close {nic.Name}");
            });
        }

        sealed class Closer(Action close) : IDisposable
        {
            public void Dispose() => close();
        }
    }

    static LanInterface Nic(string name, params string[] addresses) => new(name, name, addresses.Select(IPAddress.Parse).ToList());

    [Fact]
    public void A_hub_started_before_the_network_is_up_announces_its_address_once_it_has_one()
    {
        // At login: Docker's bridge already has its address, the real network is still waiting for one
        var net = new Networks { Now = [Nic("docker", "172.19.0.1")] };
        using var mdns = net.Advertiser();
        mdns.Start("MY-PC", "hub-1", 8765);
        Assert.Equal(new Dictionary<string, string> { ["docker"] = "172.19.0.1" }, net.Announced);

        net.Now = [Nic("eth0", "192.168.1.20"), Nic("docker", "172.19.0.1")];
        mdns.Refresh();

        // The LAN hears the LAN address and nothing else; Docker's announcement wasn't disturbed
        Assert.Equal("192.168.1.20", net.Announced["eth0"]);
        Assert.Equal("172.19.0.1", net.Announced["docker"]);
        Assert.Equal(new[] { "open docker 172.19.0.1 as Pucksley MY-PC:8765", "open eth0 192.168.1.20 as Pucksley MY-PC:8765" }, net.Events);
    }

    [Fact]
    public void With_no_network_at_all_it_waits_and_then_announces()
    {
        var net = new Networks();
        using var mdns = net.Advertiser();
        mdns.Start("MY-PC", "hub-1", 8765);
        Assert.True(mdns.Running);
        Assert.Empty(net.Announced);

        net.Now = [Nic("wlan0", "10.0.0.7")];
        mdns.Refresh();
        Assert.Equal("10.0.0.7", net.Announced["wlan0"]);
    }

    [Fact]
    public void A_new_address_on_a_network_replaces_the_old_announcement()
    {
        var net = new Networks { Now = [Nic("eth0", "192.168.1.20")] };
        using var mdns = net.Advertiser();
        mdns.Start("MY-PC", "hub-1", 8765);

        net.Now = [Nic("eth0", "192.168.1.90")];   // the router handed out a different address
        mdns.Refresh();

        Assert.Equal(new Dictionary<string, string> { ["eth0"] = "192.168.1.90" }, net.Announced);
        Assert.Equal(new[] { "open eth0 192.168.1.20 as Pucksley MY-PC:8765", "close eth0", "open eth0 192.168.1.90 as Pucksley MY-PC:8765" }, net.Events);
    }

    [Fact]
    public void Nothing_is_reopened_while_the_networks_stay_the_same()
    {
        var net = new Networks { Now = [Nic("eth0", "192.168.1.20"), Nic("docker", "172.19.0.1")] };
        using var mdns = net.Advertiser();
        mdns.Start("MY-PC", "hub-1", 8765);
        for (int i = 0; i < 5; i++) mdns.Refresh();
        Assert.Equal(2, net.Events.Count);
    }

    [Fact]
    public void A_network_that_goes_away_stops_being_announced()
    {
        var net = new Networks { Now = [Nic("eth0", "192.168.1.20"), Nic("docker", "172.19.0.1")] };
        using var mdns = net.Advertiser();
        mdns.Start("MY-PC", "hub-1", 8765);

        net.Now = [Nic("eth0", "192.168.1.20")];
        mdns.Refresh();

        Assert.Equal(new Dictionary<string, string> { ["eth0"] = "192.168.1.20" }, net.Announced);
        Assert.Equal("close docker", net.Events[^1]);
    }

    [Fact]
    public void A_network_it_cannot_announce_on_does_not_stop_the_others_and_is_tried_again()
    {
        var net = new Networks { Now = [Nic("vpn", "10.8.0.2"), Nic("eth0", "192.168.1.20")], FailOn = "vpn" };
        using var mdns = net.Advertiser();
        mdns.Start("MY-PC", "hub-1", 8765);
        Assert.Equal(new Dictionary<string, string> { ["eth0"] = "192.168.1.20" }, net.Announced);

        net.FailOn = null;
        mdns.Refresh();
        Assert.Equal("10.8.0.2", net.Announced["vpn"]);
    }

    [Fact]
    public void Stopping_closes_every_announcement_and_starting_again_reopens_them()
    {
        var net = new Networks { Now = [Nic("eth0", "192.168.1.20"), Nic("docker", "172.19.0.1")] };
        using var mdns = net.Advertiser();
        mdns.Start("MY-PC", "hub-1", 8765);
        mdns.Start("MY-PC", "hub-1", 8765);   // already announcing: nothing more
        Assert.Equal(2, net.Events.Count);

        mdns.Stop();
        Assert.False(mdns.Running);
        Assert.Empty(net.Announced);
        mdns.Refresh();                        // a late look after stopping announces nothing
        Assert.Empty(net.Announced);

        mdns.Start("MY-PC", "hub-1", 8765);
        Assert.Equal(2, net.Announced.Count);
    }

    [Fact]
    public void The_name_pucks_see_keeps_only_letters_digits_spaces_and_dashes()
    {
        var net = new Networks { Now = [Nic("eth0", "192.168.1.20")] };
        using var mdns = net.Advertiser();
        mdns.Start("MY_PC.01-b", "hub-1", 9000);
        Assert.Equal("open eth0 192.168.1.20 as Pucksley MYPC01-b:9000", net.Events.Single());
    }

    [Fact]
    public void This_machines_networks_have_an_address_each_and_no_loopback()
    {
        foreach (var nic in MdnsAdvertiser.LanInterfaces())
        {
            Assert.NotEmpty(nic.Addresses);
            Assert.All(nic.Addresses, a => Assert.False(IPAddress.IsLoopback(a)));
            Assert.All(nic.Addresses, a => Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, a.AddressFamily));
        }
    }
}

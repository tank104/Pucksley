using System.Net;
using System.Text;
using Pucksley.Sdk;

namespace Pucksley.Core.Tests;

/// <summary>
/// Reading mDNS answers (LanTools.MdnsBrowseAsync): how Sonos speakers are found when a firewall
/// drops SSDP's answers. Packets are built here the way a speaker sends them.
/// </summary>
public sealed class MdnsBrowseTests
{
    static readonly IPAddress Sender = IPAddress.Parse("192.168.1.50");

    /// <summary>Builds a DNS message; names are written in full or as a pointer to an earlier offset.</summary>
    sealed class Packet
    {
        readonly List<byte> _b = [];
        readonly List<byte[]> _records = [];

        public Packet(bool answer = true, int questions = 0) =>
            _b.AddRange([0, 0, (byte)(answer ? 0x84 : 0), 0, 0, (byte)questions, 0, 0, 0, 0, 0, 0]);

        public int Offset => _b.Count;

        public static byte[] Name(string name, int? pointerTo = null)
        {
            var b = new List<byte>();
            foreach (var label in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                var bytes = Encoding.UTF8.GetBytes(label);
                b.Add((byte)bytes.Length);
                b.AddRange(bytes);
            }
            if (pointerTo is { } at) b.AddRange([(byte)(0xC0 | at >> 8), (byte)at]);
            else b.Add(0);
            return b.ToArray();
        }

        public Packet Question(string name)
        {
            _b.AddRange(Name(name));
            _b.AddRange([0, 12, 0, 1]);
            return this;
        }

        /// <summary>Adds a record; returns the offset its name starts at (for pointers).</summary>
        public int Record(byte[] name, int type, byte[] data, uint ttl = 120)
        {
            int at = _b.Count;
            _b.AddRange(name);
            _b.AddRange([(byte)(type >> 8), (byte)type, 0x80, 1]);
            _b.AddRange([(byte)(ttl >> 24), (byte)(ttl >> 16), (byte)(ttl >> 8), (byte)ttl]);
            _b.AddRange([(byte)(data.Length >> 8), (byte)data.Length]);
            _b.AddRange(data);
            _b[7]++;  // one more answer (the count's low byte: these packets stay small)
            return at;
        }

        public static byte[] Srv(int port, byte[] target) => [0, 0, 0, 0, (byte)(port >> 8), (byte)port, .. target];

        public byte[] Bytes => _b.ToArray();
    }

    static IReadOnlyList<MdnsService> Read(string type, params byte[][] packets)
    {
        var records = new LanTools.MdnsRecords();
        foreach (var p in packets) records.Read(p, Sender);
        return records.Services(type);
    }

    [Fact]
    public void A_speaker_is_found_at_the_address_its_answer_gives()
    {
        // The way a Sonos answers: the PTR, then SRV and A as extra records, names compressed
        var p = new Packet();
        int ptr = p.Record(Packet.Name("_sonos._tcp.local"), 12, Packet.Name("RINCON_1@Kitchen._sonos._tcp.local"));
        int instanceAt = ptr + Packet.Name("_sonos._tcp.local").Length + 10;  // the PTR's data
        p.Record(Packet.Name("", instanceAt), 33, Packet.Srv(1443, Packet.Name("Sonos-1.local")));
        p.Record(Packet.Name("Sonos-1.local"), 1, [192, 168, 1, 228]);

        var found = Assert.Single(Read("_sonos._tcp", p.Bytes));
        Assert.Equal("RINCON_1@Kitchen", found.Instance);
        Assert.Equal(IPAddress.Parse("192.168.1.228"), found.Address);
        Assert.Equal(1443, found.Port);
    }

    [Fact]
    public void Records_in_separate_packets_are_put_together()
    {
        var first = new Packet();
        first.Record(Packet.Name("_sonos._tcp.local"), 12, Packet.Name("Master Ensuite._sonos._tcp.local"));
        var second = new Packet();
        second.Record(Packet.Name("Master Ensuite._sonos._tcp.local"), 33, Packet.Srv(1443, Packet.Name("Sonos-2.local")));
        second.Record(Packet.Name("SONOS-2.local"), 1, [192, 168, 1, 29]);  // names are case-insensitive

        var found = Assert.Single(Read("_sonos._tcp", first.Bytes, second.Bytes));
        Assert.Equal(IPAddress.Parse("192.168.1.29"), found.Address);
    }

    [Fact]
    public void Without_an_address_record_the_sender_is_the_address()
    {
        var p = new Packet();
        p.Record(Packet.Name("_sonos._tcp.local"), 12, Packet.Name("Move._sonos._tcp.local"));

        var found = Assert.Single(Read("_sonos._tcp", p.Bytes));
        Assert.Equal(Sender, found.Address);
        Assert.Equal(0, found.Port);
    }

    [Fact]
    public void Other_services_questions_and_goodbyes_are_not_speakers()
    {
        var other = new Packet();
        other.Record(Packet.Name("_pucksley._tcp.local"), 12, Packet.Name("Hub._pucksley._tcp.local"));
        var question = new Packet(answer: false, questions: 1).Question("_sonos._tcp.local");
        var goodbye = new Packet();
        goodbye.Record(Packet.Name("_sonos._tcp.local"), 12, Packet.Name("Gone._sonos._tcp.local"), ttl: 0);

        Assert.Empty(Read("_sonos._tcp", other.Bytes, question.Bytes, goodbye.Bytes));
        Assert.Single(Read("_pucksley._tcp", other.Bytes));
    }

    [Fact]
    public void A_broken_packet_is_ignored()
    {
        var p = new Packet();
        p.Record(Packet.Name("_sonos._tcp.local"), 12, Packet.Name("Kitchen._sonos._tcp.local"));
        var bytes = p.Bytes;

        Assert.Empty(Read("_sonos._tcp", bytes[..^5]));             // cut short
        var loop = new Packet();
        loop.Record(Packet.Name("", pointerTo: 12), 12, []);           // a name (at offset 12) that points at itself
        Assert.Empty(Read("_sonos._tcp", loop.Bytes));
    }

    [Fact]
    public void The_question_asks_for_the_service_by_multicast()
    {
        var q = LanTools.MdnsQuestion("_sonos._tcp");
        // a query (flags 0) with one question; PTR, class IN without the "answer me directly" bit
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, q[..12]);
        Assert.Equal(Packet.Name("_sonos._tcp.local"), q[12..^4]);
        Assert.Equal(new byte[] { 0, 12, 0, 1 }, q[^4..]);
    }
}

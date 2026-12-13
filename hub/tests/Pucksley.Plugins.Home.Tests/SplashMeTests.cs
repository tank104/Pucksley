using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Pucksley.Plugins.SplashMe;
using Pucksley.Sdk;
using Pucksley.TestSupport;

namespace Pucksley.Plugins.Home.Tests;

public class SplashMeTests
{
    static readonly byte[] Key = Convert.FromHexString("00112233445566778899aabbccddeeff");
    const string Api = "/sm/2/lan/pv2";

    // ---------------------------------------------------------------- the protocol

    [Theory]
    // RFC 4493, section 4
    [InlineData("", "bb1d6929e95937287fa37d129b756746")]
    [InlineData("6bc1bee22e409f96e93d7e117393172a", "070a16b46b4d4144f79bdd9dd04a287c")]
    [InlineData("6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e5130c81c46a35ce411", "dfa66747de9ae63030ca32611497c827")]
    [InlineData("6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e5130c81c46a35ce411e5fbc1191a0a52eff69f2445df4f9b17ad2b417be66c3710",
        "51f0bebf7e3b9d92fc49741779363cfe")]
    public void Cmac_matches_the_rfc_4493_examples(string message, string mac)
    {
        var key = Convert.FromHexString("2b7e151628aed2a6abf7158809cf4f3c");
        Assert.Equal(mac, TestPlugins.Hex(Pv2.Cmac(key, Convert.FromHexString(message))));
    }

    [Fact]
    public void An_envelope_is_checked_against_the_key()
    {
        var env = Pv2.Wrap(Key, 1796619600, [1, 2, 3]);
        Assert.Equal(1 + 4 + 3 + 4, env.Length);
        Assert.Equal(1796619600u, BinaryPrimitives.ReadUInt32LittleEndian(env.AsSpan(1)));
        Assert.Equal([1, 2, 3], Pv2.Unwrap(Key, env));
        Assert.Equal([1, 2, 3], Pv2.Unwrap(null, env));   // no key: read as it is

        var tampered = env.ToArray();
        tampered[6] ^= 1;
        Assert.Throws<FormatException>(() => Pv2.Unwrap(Key, tampered));
        Assert.Throws<FormatException>(() => Pv2.Unwrap(new byte[16], env));
        Assert.Throws<FormatException>(() => Pv2.Unwrap(Key, [2, 0, 0, 0, 0, 0, 0, 0, 0]));
    }

    [Fact]
    public void A_state_frame_decodes()
    {
        var f = Pv2.DecodeFrame(new FrameBuilder().Build());
        var t = f.Telemetry!;
        Assert.Equal((22.9, 27.7, 7.6, 711), (t.WaterC, t.AmbientC, t.Ph, t.OrpMv));
        Assert.Equal((75, 409, 1, 91), (t.PumpSpeedPct, t.PumpPowerW, t.MainPumpMode, t.FlowLpm));
        Assert.False(t.DryRun);
        Assert.Equal([1, 0, 4, 0, 2, 0, 0, 0, 0, 3, 0, 0], t.AuxModes);
        Assert.Equal([5], t.AuxTrump);
        Assert.Equal(2, t.AuxMode(4));
        Assert.Equal(0, t.AuxMode(40));

        var c = f.Config!;
        Assert.Equal((7.4, 20000L, 10654L, 700), (c.PhTarget, c.AcidDrumMl, c.AcidLeftMl, c.OrpMineralMv));
        Assert.Equal("2.5.49", c.Firmware);
        Assert.Equal([31, 1, 10, 0, 1, 6, 1, 0, 0, 1, 0, 0], c.AuxTypes);
        Assert.Equal([new AuxCountdown(9, 1795, 1800)], f.Timers);
    }

    [Fact]
    public void A_frame_from_older_firmware_has_no_outputs_but_still_decodes()
    {
        var f = Pv2.DecodeFrame(new FrameBuilder { OldFirmware = true }.Build());
        Assert.Equal(22.9, f.Telemetry!.WaterC);
        Assert.Empty(f.Telemetry.AuxModes);
        Assert.Equal(0, f.Telemetry.AuxMode(4));
    }

    [Fact]
    public void Broken_frames_are_refused()
    {
        Assert.Throws<FormatException>(() => Pv2.DecodeFrame([1]));
        Assert.Throws<FormatException>(() => Pv2.DecodeFrame([1, 1, 200, 0, 0]));   // section A longer than the frame
    }

    [Fact]
    public void Output_names_decode()
    {
        byte[] answer = [3, 11, .. "Filter Pump"u8, 0, 8, .. "Spa Pump"u8];
        Assert.Equal(["Filter Pump", "", "Spa Pump"], Pv2.DecodeAuxNames(answer));
        Assert.Throws<FormatException>(() => Pv2.DecodeAuxNames([2, 5, 65]));
    }

    [Theory]
    [InlineData("192.168.1.50", 8080, "http://192.168.1.50:8080/sm/2/lan/pv2")]
    [InlineData(" splashme-a1b2c3.local ", 8080, "http://splashme-a1b2c3.local:8080/sm/2/lan/pv2")]
    [InlineData("http://10.0.0.5:9000/", 8080, "http://10.0.0.5:9000/sm/2/lan/pv2")]
    public void The_address_becomes_the_api_url(string address, int port, string url) =>
        Assert.Equal(url, SplashMeClient.UrlFor(address, port).ToString());

    [Fact]
    public void The_key_is_32_hex_characters()
    {
        Assert.Null(SplashMeClient.ParseKey(" "));
        Assert.Equal(Key, SplashMeClient.ParseKey("00112233 44556677 8899AABB CCDDEEFF"));
        Assert.Throws<FormatException>(() => SplashMeClient.ParseKey("0011"));
    }

    // ---------------------------------------------------------------- what it shows

    [Fact]
    public void Outputs_come_from_numbers_names_or_their_type()
    {
        var config = Pv2.DecodeFrame(new FrameBuilder().Build()).Config;
        string[] names = ["Filter", "", "Ozone", "", "Spa Pump", "Acid", "Lights", "", "", "Spa Heat", "", ""];
        Assert.Equal(new PoolOutputs(4, 9, 5), PoolOutputs.Resolve("4", "9", config, []));
        Assert.Equal(new PoolOutputs(4, 9, 5), PoolOutputs.Resolve("spa pump", "Spa heat", config, names));
        Assert.Equal(new PoolOutputs(4, null, 5), PoolOutputs.Resolve("", "", config, names));   // "spa pump" found by its name
        Assert.Equal(new PoolOutputs(null, null, 5), PoolOutputs.Resolve("", "", config, []));
        Assert.Equal(new PoolOutputs(null, null, 5), PoolOutputs.Resolve("jacuzzi", "", config, names));
    }

    [Fact]
    public void The_pool_card_shows_temperature_chemistry_pumps_heating_and_acid()
    {
        var f = Pv2.DecodeFrame(new FrameBuilder().Build());
        var w = PoolSummary.Widget(f, new PoolOutputs(4, 9, 5), null);
        Assert.Equal(("Pool", "22.9", "°C", "pH 7.6 · ORP 711"), (w.Title, w.Value, w.Unit, w.Caption));
        Assert.Equal(
        [
            new WidgetRow("Pool pump", "75%", WidgetTone.On),
            new WidgetRow("Spa pump", "On", WidgetTone.On),
            new WidgetRow("Spa heating", "On", WidgetTone.Warm),
            new WidgetRow("Acid dosing", "Off", WidgetTone.Off),
        ], w.Rows);
        Assert.Null(w.Gauge);
        Assert.Null(w.Dial);
    }

    [Fact]
    public void The_card_says_when_acid_is_dosing_running_low_or_the_pump_is_off_or_dry()
    {
        var outputs = new PoolOutputs(4, 9, 5);
        var dosing = PoolSummary.Widget(Pv2.DecodeFrame(new FrameBuilder { Flags = FrameBuilder.NormalFlags | 1 << 3 }.Build()), outputs, null);
        Assert.Equal(new WidgetRow("Acid dosing", "Dosing", WidgetTone.On), dosing.Rows[3]);

        var low = PoolSummary.Widget(Pv2.DecodeFrame(new FrameBuilder { AcidLeftMl = 2000 }.Build()), outputs, null);
        Assert.Equal(new WidgetRow("Acid dosing", "10% left", WidgetTone.Alert), low.Rows[3]);

        var off = PoolSummary.Widget(Pv2.DecodeFrame(new FrameBuilder { MainPump = 0, Modes = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0] }.Build()), outputs, null);
        Assert.Equal(["Off", "Off", "Off", "Off"], off.Rows.Select(r => r.Value));

        var dry = PoolSummary.Widget(Pv2.DecodeFrame(new FrameBuilder { Flags = 0 }.Build()), outputs, null);
        Assert.Equal(new WidgetRow("Pool pump", "Dry run", WidgetTone.Alert), dry.Rows[0]);
    }

    [Fact]
    public void Without_a_spa_pump_or_heating_output_those_rows_are_left_out()
    {
        var w = PoolSummary.Widget(Pv2.DecodeFrame(new FrameBuilder().Build()), new PoolOutputs(null, null, null), null);
        Assert.Equal(["Pool pump"], w.Rows.Select(r => r.Label));
    }

    [Fact]
    public void Status_and_context_are_spoken_sentences()
    {
        var f = Pv2.DecodeFrame(new FrameBuilder().Build());
        var outputs = new PoolOutputs(4, 9, 5);
        Assert.Equal(
            "Pool water 22.9 °C (air 27.7 °C). pH 7.6 (target 7.4), ORP 711 mV (target 700). Pool pump running at 75%, 409 W (schedule 1). " +
            "Spa pump on (schedule 2). Spa heating on (schedule 3). Acid dosing off. 10.7 of 20 L of acid left (53%).",
            PoolSummary.Status(f, outputs));
        Assert.Equal("Pool: water 22.9 °C, pH 7.6, ORP 711 mV; pool pump at 75%; spa pump on; spa heating on; acid dosing off (53% of the acid left).",
            PoolSummary.Context(f, outputs));
    }

    // ---------------------------------------------------------------- the plugin

    static MockHttp FakeController(FrameBuilder? frame = null, byte[]? key = null)
    {
        var http = new MockHttp();
        http.On(HttpMethod.Post, Api, r =>
        {
            var body = JsonNode.Parse(r.Text)!;
            byte[] payload = (string?)body["op"] switch
            {
                "state" => (frame ?? new FrameBuilder()).Build(),
                "q" when (string?)body["name"] == "aux_names" => [12, 6, .. "Filter"u8, 0, 0, 0, 8, .. "Spa Pump"u8, 4, .. "Acid"u8, 0, 0, 0, 8, .. "Spa Heat"u8, 0, 0],
                _ => [],
            };
            var env = Pv2.Wrap(key ?? new byte[16], 1796619600, payload);
            return MockHttp.Respond(new JsonObject { ["ok"] = true, ["env"] = TestPlugins.Hex(env) }.ToJsonString());
        });
        return http;
    }

    [Fact]
    public async Task Reads_the_state_without_a_key_and_shows_the_card()
    {
        var http = FakeController();
        var (plugin, context) = await TestPlugins.StartAsync<SplashMePlugin>(new SplashMeSettings { Address = "192.168.1.50", SpaPump = "4", SpaHeat = "9" }, http.Client());

        var sent = http.To(HttpMethod.Post, Api).Single();
        Assert.Equal("http://192.168.1.50:8080/sm/2/lan/pv2", sent.Uri.ToString());
        Assert.Equal("""{"op":"state","name":"","env":""}""", sent.Text);   // unsigned: reading needs no key
        var w = Assert.Single(plugin.GetWidgets());
        Assert.Equal(("22.9", 4), (w.Value, w.Rows.Count));
        Assert.True(context.WidgetChanges > 0);
        Assert.Equal(StatusLevel.Ok, plugin.Status.Level);
        Assert.Equal("22.9 °C, pump 75%, firmware 2.5.49", plugin.Status.Message);
        Assert.StartsWith("Pool: water 22.9 °C", await plugin.GetContextAsync(ToolCaller.Web, CancellationToken.None));

        var status = await FakePluginContext.CallToolAsync(plugin, "pool_status");
        Assert.StartsWith("Pool water 22.9 °C (air 27.7 °C).", status.Text);
        await plugin.StopAsync();
    }

    [Fact]
    public async Task With_the_key_it_checks_the_state_and_finds_outputs_by_name_with_one_signed_query()
    {
        var http = FakeController(key: Key);
        var (plugin, _) = await TestPlugins.StartAsync<SplashMePlugin>(
            new SplashMeSettings { Address = "192.168.1.50", SpaHeat = "spa heat", Key = TestPlugins.Hex(Key) }, http.Client());

        var w = Assert.Single(plugin.GetWidgets());
        Assert.Equal(["Pool pump", "Spa pump", "Spa heating", "Acid dosing"], w.Rows.Select(r => r.Label));
        var query = http.Requests.Select(r => JsonNode.Parse(r.Text)!).Single(b => (string?)b["op"] == "q");
        Assert.Equal("aux_names", (string?)query["name"]);
        var env = Convert.FromHexString((string)query["env"]!);
        Assert.Empty(Pv2.Unwrap(Key, env));   // signed with the key, an empty payload
        Assert.InRange(BinaryPrimitives.ReadUInt32LittleEndian(env.AsSpan(1)), (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 5, (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        await FakePluginContext.CallToolAsync(plugin, "pool_status");
        Assert.Single(http.Requests, r => r.Text.Contains("\"q\""));   // names once, not on every read
        await plugin.StopAsync();
    }

    [Fact]
    public async Task With_the_key_and_outputs_by_number_nothing_is_signed()
    {
        var http = FakeController(key: Key);
        var (plugin, _) = await TestPlugins.StartAsync<SplashMePlugin>(
            new SplashMeSettings { Address = "192.168.1.50", SpaPump = "4", SpaHeat = "9", Key = TestPlugins.Hex(Key) }, http.Client());
        Assert.Equal(4, Assert.Single(plugin.GetWidgets()).Rows.Count);
        Assert.All(http.Requests, r => Assert.Contains("\"env\":\"\"", r.Text));   // every request unsigned
        await plugin.StopAsync();
    }

    [Fact]
    public async Task A_wrong_key_is_reported()
    {
        var http = FakeController(key: Key);
        var (plugin, _) = await TestPlugins.StartAsync<SplashMePlugin>(
            new SplashMeSettings { Address = "192.168.1.50", Key = new string('a', 32) }, http.Client());
        Assert.Equal(StatusLevel.Error, plugin.Status.Level);
        Assert.Contains("signature", plugin.Status.Message);
        Assert.Equal("Check the key", Assert.Single(plugin.GetWidgets()).Caption);
        await plugin.StopAsync();
    }

    [Fact]
    public async Task An_unreachable_controller_shows_on_the_card_and_in_the_status()
    {
        var http = new MockHttp().On(HttpMethod.Post, Api, "gateway", HttpStatusCode.BadGateway, "text/plain");
        var (plugin, _) = await TestPlugins.StartAsync<SplashMePlugin>(new SplashMeSettings { Address = "192.168.1.50" }, http.Client());
        var w = Assert.Single(plugin.GetWidgets());
        Assert.Null(w.Value);
        Assert.Equal("Can't reach the controller", w.Caption);
        Assert.Equal(StatusLevel.Error, plugin.Status.Level);
        Assert.Null(await plugin.GetContextAsync(ToolCaller.Web, CancellationToken.None));
        await plugin.StopAsync();
    }

    [Fact]
    public async Task Not_set_up_means_no_card_and_a_hint()
    {
        var (plugin, _) = await TestPlugins.StartAsync<SplashMePlugin>(new SplashMeSettings());
        Assert.Empty(plugin.GetWidgets());
        Assert.Equal(StatusLevel.Warning, plugin.Status.Level);
        var result = await FakePluginContext.CallToolAsync(plugin, "pool_status");
        Assert.True(result.IsError);

        var (bad, _) = await TestPlugins.StartAsync<SplashMePlugin>(new SplashMeSettings { Address = "192.168.1.50", Key = "nope" });
        Assert.Equal("The key is 32 hex characters", bad.Status.Message);
    }
}

/// <summary>Builds a state frame field by field, in the layout of the integration's pv2.py.</summary>
internal sealed class FrameBuilder
{
    /// <summary>Dry-run bits 13-14 at 3 (normal) and flow OK (bit 15).</summary>
    public const int NormalFlags = 3 << 13 | 1 << 15;

    public int Flags { get; init; } = NormalFlags | 1 << 5;
    public int MainPump { get; init; } = 1;
    public int[] Modes { get; init; } = [1, 0, 4, 0, 2, 0, 0, 0, 0, 3, 0, 0];
    public int[] Types { get; init; } = [31, 1, 10, 0, 1, 6, 1, 0, 0, 1, 0, 0];
    public long AcidLeftMl { get; init; } = 10654;
    public bool OldFirmware { get; init; }

    public byte[] Build()
    {
        var a = new Writer();
        a.U16(Flags).U16(229).U16(2770).U8(76).U16(711).U16(0).U16(91).U16(56).U16(0).U8(75).U16(409).U16(0).U8(0).U8(MainPump).U16(14323);
        for (int i = 0; i < 4; i++) a.U32(0);
        if (!OldFirmware)
        {
            a.U16(1 << 2 | 1 << 4).U8(Modes.Length);
            foreach (var m in Modes) a.U8(m);
            a.U8(1 << 5).U8(0);   // the override bitmap: slot 5
            a.U16(0).U16(0);
        }

        var b = new Writer();
        b.U8(127).U16(0).U8(38).U16(40).U8(0).U8(40).U8(50).U8(100).U8(100).U8(100).U16(150).U8(0).U8(60).U16(3).U16(30);
        b.U8(0).U8(0).U8(0).U16(180).U16(180).U8(5).U16(120).U16(60).U16(1);
        b.U8(1).U16(120).U8(74).U32(20000).U32((uint)AcidLeftMl).U8(30).U16(60).U16(10);
        b.U8(1).U16(700).U32(0).U16(700).U16(60).U32(0).U32(0).U16(0);
        b.U16(0).U16(0).U8(0).U8(0).U16(0).U16(0).U32(15).U8(2).U8(5).U8(49).U8(Types.Length);
        foreach (var t in Types) b.U8(t);

        var tail = new Writer().U8(1).U8(9).U16(1795).U16(1800);

        var f = new Writer().U8(1).U8(0x07).U8(a.Length);
        f.Bytes(a.ToArray()).U16(b.Length).Bytes(b.ToArray()).U8(tail.Length).Bytes(tail.ToArray());
        return f.ToArray();
    }

    sealed class Writer
    {
        readonly List<byte> _b = [];
        public int Length => _b.Count;
        public Writer U8(int v) { _b.Add((byte)v); return this; }
        public Writer U16(int v) { _b.Add((byte)v); _b.Add((byte)(v >> 8)); return this; }
        public Writer U32(uint v) { for (int i = 0; i < 4; i++) _b.Add((byte)(v >> (8 * i))); return this; }
        public Writer Bytes(byte[] v) { _b.AddRange(v); return this; }
        public byte[] ToArray() => [.. _b];
    }
}

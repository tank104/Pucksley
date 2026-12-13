using System.Net;
using System.Text.Json.Nodes;
using Pucksley.Plugins.SpaHeat;
using Pucksley.Sdk;
using Pucksley.TestSupport;

namespace Pucksley.Plugins.Home.Tests;

public class SpaHeatTests
{
    /// <summary>The sample from the controller's documentation (peak power until 21:00 New Zealand daylight time).</summary>
    const string Sample = """
        {"api":1,"name":"spa-heat","time":1796619600,
         "summary":"The spa is 38.7 °C and up to temperature; it heats again below 38.0 °C. Power is at peak price until 21:00, so it only heats below 38.0 °C.",
         "state":"idle","ok":true,"warning":"",
         "temp_c":38.72,"temp_age_s":35,"battery_pct":80,"probe_c":37.9,
         "heating":false,"heat_call_on":false,"pump_on":false,
         "target_c":39.5,"target_min_c":15,"target_max_c":39.5,
         "band":{"on_below_c":38.5,"off_at_c":39.5,"hard_max_c":40},
         "active_band":{"on_below_c":38,"off_at_c":38.5},
         "tariff":{"enabled":true,"period":"peak","until":1796630400,"peak_floor_c":38},
         "heat_on_since":null,"heat_off_since":1796612400,
         "heated_min_24h":95,"heated_peak_min_24h":0,"history_from":1796533200,
         "fw":"1.0.0","uptime_s":86400}
        """;

    static readonly TimeZoneInfo Nzdt = TimeZoneInfo.CreateCustomTimeZone("NZDT", TimeSpan.FromHours(13), "NZDT", "NZDT");

    static string With(Action<JsonObject> change)
    {
        var o = JsonNode.Parse(Sample)!.AsObject();
        change(o);
        return o.ToJsonString();
    }

    [Fact]
    public void Parses_the_documented_answer()
    {
        var s = SpaState.Parse(Sample);
        Assert.Equal(("idle", true, 38.72, 39.5), (s.State, s.Ok, s.TempC!.Value, s.TargetC!.Value));
        Assert.Equal((15.0, 39.5, 40.0), (s.TargetMinC, s.TargetMaxC, s.HardMaxC!.Value));
        Assert.Equal(("peak", true), (s.TariffPeriod, s.TariffOn));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796630400), s.TariffUntil);
        Assert.Throws<FormatException>(() => SpaState.Parse("""{"hello":1}"""));
        Assert.Throws<FormatException>(() => SpaState.Parse("<html>"));
    }

    [Fact]
    public void The_thermostat_card_has_the_temperature_a_gauge_and_the_dial()
    {
        var w = SpaSummary.Widget(SpaState.Parse(Sample), dial: true, null, Nzdt);
        Assert.Equal(("Spa", "38.7", "°C", "Set"), (w.Title, w.Value, w.Unit, w.Caption));
        Assert.Equal(new WidgetGauge(30, 40, 38.72, 39.5), w.Gauge);
        Assert.Equal(20, SpaSummary.Widget(SpaState.Parse(With(o => o["target_c"] = 25)), true, null, Nzdt).Gauge!.Min);   // a low set temperature stays on it
        Assert.Equal(SpaHeatPlugin.TargetControl, w.Dial);
        Assert.Equal(
        [
            new WidgetRow("Heating", "Off", WidgetTone.Off),
            new WidgetRow("Spa pump", "Off", WidgetTone.Off),
            new WidgetRow("Power", "Peak to 21:00", WidgetTone.None),
        ], w.Rows);

        var readOnly = SpaSummary.Widget(SpaState.Parse(Sample), dial: false, null, Nzdt);
        Assert.Equal("Set 39.5°C", readOnly.Caption);
        Assert.Null(readOnly.Dial);
    }

    [Fact]
    public void The_card_shows_heating_and_trouble()
    {
        var heating = SpaSummary.Widget(SpaState.Parse(With(o => { o["state"] = "heating"; o["heating"] = true; o["pump_on"] = true; o["tariff"]!["period"] = "normal"; })), true, null, Nzdt);
        Assert.Equal([new WidgetRow("Heating", "On", WidgetTone.Warm), new WidgetRow("Spa pump", "On", WidgetTone.On)], heating.Rows);

        var stopped = SpaSummary.Widget(SpaState.Parse(With(o => { o["state"] = "stopped"; o["ok"] = false; o["warning"] = "No rise in 2 h"; })), true, null, Nzdt);
        Assert.Equal(new WidgetRow("Heating", "Stopped", WidgetTone.Alert), stopped.Rows[0]);
        Assert.DoesNotContain(stopped.Rows, r => r.Label == "Check the spa");   // the row says it already

        var warned = SpaSummary.Widget(SpaState.Parse(With(o => { o["ok"] = false; o["warning"] = "Run timer not renewed"; })), true, null, Nzdt);
        Assert.Equal(new WidgetRow("Check the spa", "", WidgetTone.Alert), warned.Rows[^1]);

        // as the board answers with heat control switched off: not ok, but nothing to check
        var off = SpaSummary.Widget(SpaState.Parse(With(o => { o["state"] = "disabled"; o["ok"] = false; o["tariff"]!["period"] = "pre-heat"; })), true, null, Nzdt);
        Assert.Equal([new WidgetRow("Heating", "Disabled", WidgetTone.Off), new WidgetRow("Spa pump", "Off", WidgetTone.Off), new WidgetRow("Power", "Top-up to 21:00", WidgetTone.None)], off.Rows);

        var noReading = SpaSummary.Widget(SpaState.Parse(With(o => { o["state"] = "no_reading"; o["temp_c"] = null; })), true, null, Nzdt);
        Assert.Null(noReading.Value);
        Assert.Null(noReading.Gauge);
    }

    [Fact]
    public void Context_and_status_are_short_sentences()
    {
        var s = SpaState.Parse(Sample);
        Assert.Equal("Spa: 38.7 °C, set 39.5 °C, not heating (peak power until 21:00).", SpaSummary.Context(s, Nzdt));
        Assert.EndsWith("so it only heats below 38.0 °C. It heated for 95 minutes in the last 24 hours.", SpaSummary.Status(s));
    }

    // ---------------------------------------------------------------- the plugin against a fake board

    static MockHttp FakeBoard(string? state = null)
    {
        var http = new MockHttp();
        http.On(HttpMethod.Get, "/api/v1/spa", state ?? Sample);
        http.On(HttpMethod.Post, "/api/v1/target", r =>
        {
            if (r.Headers.GetValueOrDefault("Authorization") != "Bearer hunter2")
                return MockHttp.Respond("Password required", HttpStatusCode.Unauthorized, "text/plain");
            var t = JsonNode.Parse(r.Text)!["target_c"]!.GetValue<double>();
            if (t > 39.5)
                return MockHttp.Respond("""{"ok":false,"error":"The highest set temperature is 39.5 °C: heating must stop at least 0.5 °C below the 40.0 °C safety cut-out."}""",
                    HttpStatusCode.BadRequest);
            return MockHttp.Respond(new JsonObject
            {
                ["ok"] = true, ["changed"] = true, ["target_c"] = t, ["on_below_c"] = t - 1, ["off_at_c"] = t, ["hard_max_c"] = 40,
                ["summary"] = $"Set to {t:0.0} °C: it heats up to {t:0.0} °C and starts again below {t - 1:0.0} °C. The spa is 38.7 °C now.",
            }.ToJsonString());
        });
        return http;
    }

    static async Task<(SpaHeatPlugin Plugin, FakePluginContext Context)> StartAsync(MockHttp http, string password = "hunter2")
    {
        var (plugin, context) = await TestPlugins.StartAsync<SpaHeatPlugin>(new SpaHeatSettings { Address = "192.168.1.60", Password = password }, http.Client());
        context.TimeZone = Nzdt;
        plugin.DialSettle = TimeSpan.Zero;
        return (plugin, context);
    }

    [Fact]
    public async Task Shows_the_card_and_a_set_temperature_dial()
    {
        var http = FakeBoard();
        var (plugin, context) = await StartAsync(http);

        Assert.Equal("http://192.168.1.60/api/v1/spa", http.Requests[0].Uri.ToString());
        var control = Assert.Single(plugin.GetControls());
        Assert.Equal(("target", "Heating", "Spa", 39.5, 15.0, 39.5, 0.5, "°C"),
            (control.Id, control.Group, control.Name, control.Value, control.Min, control.Max, control.Step, control.Unit));
        var w = Assert.Single(plugin.GetWidgets());
        Assert.Equal(("38.7", "target"), (w.Value, w.Dial));
        Assert.Equal("38.7 °C, set 39.5 °C, not heating", plugin.Status.Message);
        Assert.True(context.WidgetChanges > 0);
        Assert.StartsWith("Spa: 38.7 °C", await plugin.GetContextAsync(ToolCaller.Web, CancellationToken.None));
        await plugin.StopAsync();
    }

    [Fact]
    public async Task Turning_the_dial_sets_the_temperature_on_the_board()
    {
        var http = FakeBoard();
        var (plugin, context) = await StartAsync(http);

        await plugin.OnControlAsync("target", new ControlInput { Value = 38.4 }, CancellationToken.None);
        Assert.True(await TestPlugins.WaitUntilAsync(() => http.To(HttpMethod.Post, "/api/v1/target").Count == 1));
        var sent = http.To(HttpMethod.Post, "/api/v1/target")[0];
        Assert.Equal("""{"target_c":38.5}""", sent.Text);   // to the dial's half degree
        Assert.Equal("Bearer hunter2", sent.Headers["Authorization"]);
        Assert.True(await TestPlugins.WaitUntilAsync(() => context.ControlValues.Any(v => v == ("target", 38.5, null, null))));
        Assert.Equal(38.5, Assert.Single(plugin.GetControls()).Value);
        await plugin.StopAsync();
    }

    [Fact]
    public async Task By_voice_it_says_what_the_board_said_and_passes_on_a_refusal()
    {
        var (plugin, _) = await StartAsync(FakeBoard());
        var ok = await FakePluginContext.CallToolAsync(plugin, "spa_set_temperature", """{"target_c":38}""");
        Assert.False(ok.IsError);
        Assert.StartsWith("Set to 38.0 °C: it heats up to 38.0 °C", ok.Text);
        Assert.Equal("Spa 38°C", ok.Activity);
        Assert.Equal(38, Assert.Single(plugin.GetControls()).Value);

        var tooHot = await FakePluginContext.CallToolAsync(plugin, "spa_set_temperature", """{"target_c":40}""");
        Assert.True(tooHot.IsError);
        Assert.Contains("The highest set temperature is 39.5 °C", tooHot.Text);
        await plugin.StopAsync();
    }

    [Fact]
    public async Task A_wrong_password_is_reported_and_the_dial_goes_back()
    {
        var (plugin, context) = await StartAsync(FakeBoard(), password: "wrong");
        var result = await FakePluginContext.CallToolAsync(plugin, "spa_set_temperature", """{"target_c":38}""");
        Assert.True(result.IsError);
        Assert.Contains("didn't accept the web password", result.Text);

        await plugin.OnControlAsync("target", new ControlInput { Value = 37 }, CancellationToken.None);
        Assert.True(await TestPlugins.WaitUntilAsync(() => context.Notifications.Any(n => n.StartsWith("Couldn't set the spa"))));
        Assert.True(await TestPlugins.WaitUntilAsync(() => context.ControlValues.Any(v => v == ("target", 39.5, null, null))));
        await plugin.StopAsync();
    }

    [Fact]
    public async Task Without_a_password_it_only_reads()
    {
        var (plugin, _) = await StartAsync(FakeBoard(), password: "");
        Assert.Empty(plugin.GetControls());
        var w = Assert.Single(plugin.GetWidgets());
        Assert.Null(w.Dial);
        Assert.Equal("Set 39.5°C", w.Caption);
        var result = await FakePluginContext.CallToolAsync(plugin, "spa_set_temperature", """{"target_c":38}""");
        Assert.True(result.IsError);
        Assert.Contains("needs the spa controller's web password", result.Text);
        await plugin.StopAsync();
    }

    [Fact]
    public async Task An_unreachable_board_shows_on_the_card()
    {
        var http = new MockHttp().On(HttpMethod.Get, "/api/v1/spa", "nope", HttpStatusCode.ServiceUnavailable, "text/plain");
        var (plugin, _) = await StartAsync(http);
        var w = Assert.Single(plugin.GetWidgets());
        Assert.Equal("Can't reach the spa", w.Caption);
        Assert.Null(w.Dial);
        Assert.Equal(StatusLevel.Error, plugin.Status.Level);
        await plugin.StopAsync();
    }
}

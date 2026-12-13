using System.Text.Json.Nodes;
using Pucksley.Plugins.Shared;
using Pucksley.Sdk;

namespace Pucksley.Plugins.SpaHeat;

/// <summary>The spa heat controller's <c>GET /api/v1/spa</c>: one small object. A value it doesn't know is null.</summary>
internal sealed record SpaState
{
    public string Summary { get; init; } = "";

    /// <summary>heating, idle, waiting, stopped, disabled, no_splashme, no_reading, sensor_fault or starting.</summary>
    public string State { get; init; } = "";

    public bool Ok { get; init; }
    public string Warning { get; init; } = "";
    public double? TempC { get; init; }
    public double? TempAgeS { get; init; }
    public bool Heating { get; init; }
    public bool PumpOn { get; init; }

    /// <summary>The set temperature: where heating stops.</summary>
    public double? TargetC { get; init; }

    public double TargetMinC { get; init; } = 15;
    public double TargetMaxC { get; init; } = 39.5;
    public double? HardMaxC { get; init; }

    /// <summary>Where heating starts again (the band you set, and the one in use now: the tariff can lower it).</summary>
    public double? OnBelowC { get; init; }
    public double? ActiveOnBelowC { get; init; }

    public bool TariffOn { get; init; }

    /// <summary>peak, pre-heat, cheap, normal or off.</summary>
    public string TariffPeriod { get; init; } = "off";
    public DateTimeOffset? TariffUntil { get; init; }
    public double? HeatedMin24h { get; init; }

    /// <exception cref="FormatException">Not the spa API's answer.</exception>
    public static SpaState Parse(string json)
    {
        var o = Json.Parse(json) as JsonObject ?? throw new FormatException("the answer isn't JSON");
        if (o["state"] is null || o["target_c"] is null) throw new FormatException("the answer isn't from the spa API");
        return new SpaState
        {
            Summary = Json.Str(o, "summary") ?? "",
            State = Json.Str(o, "state") ?? "",
            Ok = Json.Bool(o, "ok") ?? false,
            Warning = Json.Str(o, "warning") ?? "",
            TempC = Json.Num(o, "temp_c"),
            TempAgeS = Json.Num(o, "temp_age_s"),
            Heating = Json.Bool(o, "heating") ?? false,
            PumpOn = Json.Bool(o, "pump_on") ?? false,
            TargetC = Json.Num(o, "target_c"),
            TargetMinC = Json.Num(o, "target_min_c") ?? 15,
            TargetMaxC = Json.Num(o, "target_max_c") ?? 39.5,
            HardMaxC = Json.Num(o, "band.hard_max_c"),
            OnBelowC = Json.Num(o, "band.on_below_c"),
            ActiveOnBelowC = Json.Num(o, "active_band.on_below_c"),
            TariffOn = Json.Bool(o, "tariff.enabled") ?? false,
            TariffPeriod = Json.Str(o, "tariff.period") ?? "off",
            TariffUntil = Json.Num(o, "tariff.until") is double until ? DateTimeOffset.FromUnixTimeSeconds((long)until) : null,
            HeatedMin24h = Json.Num(o, "heated_min_24h"),
        };
    }

    /// <summary>After a new set temperature was accepted (the reply of <c>POST /api/v1/target</c>).</summary>
    public SpaState WithTarget(double target, double? onBelow) => this with { TargetC = target, OnBelowC = onBelow ?? OnBelowC };
}

/// <summary>What the thermostat card, the context line and the spoken status say.</summary>
internal static class SpaSummary
{
    public static PuckWidget Widget(SpaState? s, bool dial, string? problem, TimeZoneInfo zone)
    {
        if (s is null)
            return new PuckWidget { Id = "spa", Title = "Spa", Caption = problem ?? "Waiting for the spa controller" };
        var rows = new List<WidgetRow> { Heating(s), new("Spa pump", s.PumpOn ? "On" : "Off", s.PumpOn ? WidgetTone.On : WidgetTone.Off) };
        if (Power(s, zone) is { } power) rows.Add(new("Power", power, WidgetTone.None));
        // a warning the state row doesn't already show (ok is also false just because control is switched off)
        if (!s.Ok && s.Warning.Length > 0 && !Alarming(s.State)) rows.Add(new("Check the spa", "", WidgetTone.Alert));
        return new PuckWidget
        {
            Id = "spa",
            Title = "Spa",
            Value = s.TempC is double t ? Text.Fixed(t) : null,
            Unit = "°C",
            // with a dial the puck adds the set temperature itself, and keeps it current while it's turned
            Caption = problem ?? (dial ? "Set" : s.TargetC is double target ? $"Set {Text.Num(target)}°C" : null),
            Rows = rows,
            Gauge = s.TempC is double temp ? new WidgetGauge(GaugeMin(s), s.HardMaxC ?? s.TargetMaxC + 0.5, temp, s.TargetC) : null,
            Dial = dial ? SpaHeatPlugin.TargetControl : null,
        };
    }

    /// <summary>
    /// The gauge starts about 5 °C below the set temperature (30 °C for a 39.5 °C spa), so the arc
    /// shows how far the spa has to go rather than sitting nearly full.
    /// </summary>
    static double GaugeMin(SpaState s) => Math.Max(s.TargetMinC, Math.Min(30, Math.Floor((s.TargetC ?? 35) - 5)));

    /// <summary>One line for each turn's context.</summary>
    public static string Context(SpaState s, TimeZoneInfo zone)
    {
        var temp = s.TempC is double t ? $"{Text.Fixed(t)} °C" : "no reading";
        var set = s.TargetC is double target ? $", set {Text.Num(target)} °C" : "";
        var power = s.TariffOn && s.TariffPeriod is "peak" or "pre-heat" or "cheap"
            ? $" ({s.TariffPeriod} power{(s.TariffUntil is { } u ? " until " + Clock(u, zone) : "")})" : "";
        return $"Spa: {temp}{set}, {StateWords(s)}{power}." + (s.Ok || s.Warning.Length == 0 ? "" : $" Warning: {s.Warning}");
    }

    /// <summary>The spa_status tool's answer: the board's own sentence, and what it leaves out.</summary>
    public static string Status(SpaState s)
    {
        var extra = new List<string>();
        if (s.PumpOn) extra.Add("The spa pump is on.");
        if (s.HeatedMin24h is double m) extra.Add($"It heated for {Text.Num(m, 0)} minutes in the last 24 hours.");
        if (!s.Ok && s.Warning.Length > 0) extra.Add($"Warning: {s.Warning}");
        return string.Join(" ", new[] { s.Summary.Trim() }.Concat(extra).Where(x => x.Length > 0));
    }

    public static string StatusLine(SpaState s) =>
        (s.TempC is double t ? $"{Text.Fixed(t)} °C" : "No reading") + (s.TargetC is double target ? $", set {Text.Num(target)} °C" : "") + $", {StateWords(s)}";

    static WidgetRow Heating(SpaState s) => s.State switch
    {
        "heating" => new("Heating", "On", WidgetTone.Warm),
        "idle" => new("Heating", "Off", WidgetTone.Off),
        "waiting" => new("Heating", "Waiting", WidgetTone.Off),
        "starting" => new("Heating", "Starting", WidgetTone.Off),
        "disabled" => new("Heating", "Disabled", WidgetTone.Off),
        "stopped" => new("Heating", "Stopped", WidgetTone.Alert),
        "no_splashme" => new("Heating", "No SplashMe", WidgetTone.Alert),
        "no_reading" => new("Heating", "No reading", WidgetTone.Alert),
        "sensor_fault" => new("Heating", "Sensor fault", WidgetTone.Alert),
        _ => new("Heating", s.Heating ? "On" : "Off", s.Heating ? WidgetTone.Warm : WidgetTone.Off),
    };

    static bool Alarming(string state) => state is "stopped" or "no_splashme" or "no_reading" or "sensor_fault";

    static string StateWords(SpaState s) => s.State switch
    {
        "heating" => "heating",
        "idle" => "not heating",
        "waiting" => "waiting to heat",
        "starting" => "starting up",
        "disabled" => "heat control switched off",
        "stopped" => "stopped for safety",
        "no_splashme" => "can't reach the pool controller",
        "no_reading" => "no thermometer reading",
        "sensor_fault" => "thermometer fault",
        _ => s.Heating ? "heating" : "not heating",
    };

    /// <summary>The power price period when it matters: "Peak to 21:00".</summary>
    static string? Power(SpaState s, TimeZoneInfo zone)
    {
        if (!s.TariffOn) return null;
        var what = s.TariffPeriod switch { "peak" => "Peak", "pre-heat" => "Top-up", "cheap" => "Cheap", _ => null };
        if (what is null) return null;
        return s.TariffUntil is { } until ? $"{what} to {Clock(until, zone)}" : what;
    }

    static string Clock(DateTimeOffset t, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(t, zone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
}

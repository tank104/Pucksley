using Pucksley.Plugins.Shared;
using Pucksley.Sdk;

namespace Pucksley.Plugins.SplashMe;

/// <summary>Which outputs the pool card reports on (null = none), resolved from the settings and the controller.</summary>
internal sealed record PoolOutputs(int? SpaPump, int? SpaHeat, int? Doser)
{
    public static readonly PoolOutputs None = new(null, null, null);

    /// <summary>
    /// The outputs from the settings: a number (as the SplashMe app counts them, from 0) or a name
    /// (needs <paramref name="names"/>). An empty spa pump setting finds an output named like
    /// "spa pump"; the acid doser is whichever output is a pH doser.
    /// </summary>
    public static PoolOutputs Resolve(string spaPump, string spaHeat, FrameConfig? config, IReadOnlyList<string> names)
    {
        int? pump = Slot(spaPump, names) ?? (spaPump.Trim().Length == 0 ? Named(names, "spa", "pump") : null);
        int? heat = Slot(spaHeat, names);
        int? doser = null;
        if (config is not null)
            for (int i = 0; i < config.AuxTypes.Count; i++)
                if (config.AuxTypes[i] == AuxTypes.PhDoser)
                {
                    doser = i;
                    break;
                }
        return new PoolOutputs(pump, heat, doser);
    }

    static int? Slot(string setting, IReadOnlyList<string> names)
    {
        var s = setting.Trim();
        if (s.Length == 0) return null;
        if (int.TryParse(s, out var n)) return n is >= 0 and < 64 ? n : null;
        var indexed = names.Select((name, i) => (name, i)).Where(x => x.name.Length > 0).ToList();
        return NameMatcher.Best(s, indexed, x => x.name, 0.6) is { name: not null } hit ? hit.i : null;
    }

    static int? Named(IReadOnlyList<string> names, params string[] words)
    {
        for (int i = 0; i < names.Count; i++)
        {
            var n = NameMatcher.Normalize(names[i]);
            if (words.All(w => n.Contains(w, StringComparison.Ordinal))) return i;
        }
        return null;
    }
}

/// <summary>What the pool card, the context line and the spoken status say.</summary>
internal static class PoolSummary
{
    /// <summary>The acid drum is low below this share.</summary>
    const double AcidLowPct = 15;

    public static PuckWidget Widget(StateFrame? frame, PoolOutputs outputs, string? problem)
    {
        var t = frame?.Telemetry;
        if (t is null)
            return new PuckWidget { Id = "pool", Title = "Pool", Caption = problem ?? "Waiting for the controller" };
        var (pumpValue, pumpTone) = PoolPump(t);
        var rows = new List<WidgetRow> { new("Pool pump", pumpValue, pumpTone) };
        if (outputs.SpaPump is int pump) rows.Add(new("Spa pump", On(t, pump) ? "On" : "Off", On(t, pump) ? WidgetTone.On : WidgetTone.Off));
        if (SpaHeating(frame!, outputs) is bool heating) rows.Add(new("Spa heating", heating ? "On" : "Off", heating ? WidgetTone.Warm : WidgetTone.Off));
        if (Acid(frame!, outputs) is { } acid) rows.Add(new("Acid dosing", acid.Value, acid.Tone));
        return new PuckWidget
        {
            Id = "pool",
            Title = "Pool",
            Value = Text.Fixed(t.WaterC),
            Unit = "°C",
            Caption = problem ?? Chemistry(t),
            Rows = rows,
        };
    }

    /// <summary>One line for each turn's context.</summary>
    public static string Context(StateFrame frame, PoolOutputs outputs)
    {
        var t = frame.Telemetry;
        if (t is null) return "Pool: no reading yet.";
        var parts = new List<string> { $"Pool: water {Text.Fixed(t.WaterC)} °C" + (t.Ph > 0 ? $", pH {Text.Fixed(t.Ph)}" : "") + (t.OrpMv > 0 ? $", ORP {t.OrpMv} mV" : "") };
        var (pump, _) = PoolPump(t);
        parts.Add(pump == "Off" ? "pool pump off" : $"pool pump {(pump.EndsWith('%') ? "at " + pump : pump.ToLowerInvariant())}");
        if (outputs.SpaPump is int sp) parts.Add($"spa pump {(On(t, sp) ? "on" : "off")}");
        if (SpaHeating(frame, outputs) is bool h) parts.Add($"spa heating {(h ? "on" : "off")}");
        if (outputs.Doser is int d) parts.Add($"acid dosing {(Dosing(t, d) ? "on" : "off")}" + (AcidPct(frame) is double pct ? $" ({pct:0}% of the acid left)" : ""));
        return string.Join("; ", parts) + ".";
    }

    /// <summary>The pool_status tool's answer.</summary>
    public static string Status(StateFrame frame, PoolOutputs outputs)
    {
        var t = frame.Telemetry ?? throw new PluginException("The pool controller sent no readings.");
        var c = frame.Config;
        var s = new List<string>();
        s.Add($"Pool water {Text.Fixed(t.WaterC)} °C (air {Text.Fixed(t.AmbientC)} °C).");
        var chem = new List<string>();
        if (t.Ph > 0) chem.Add($"pH {Text.Fixed(t.Ph)}" + (c is { PhTarget: > 0 } && outputs.Doser is not null ? $" (target {Text.Fixed(c.PhTarget)})" : ""));
        if (t.OrpMv > 0) chem.Add($"ORP {t.OrpMv} mV" + (OrpTarget(c) is int orp ? $" (target {orp})" : ""));
        if (chem.Count > 0) s.Add(string.Join(", ", chem) + ".");

        if (t.MainPumpMode == 0) s.Add("Pool pump off.");
        else
        {
            var how = new List<string>();
            if (t.PumpSpeedPct > 0) how.Add($"{t.PumpSpeedPct}%");
            if (t.PumpPowerW > 0) how.Add($"{t.PumpPowerW} W");
            s.Add($"Pool pump running{(how.Count > 0 ? " at " + string.Join(", ", how) : "")} ({Mode(t.MainPumpMode)})" +
                  (t.Flag2(Telemetry.Flag2PumpPriming) ? ", priming" : "") + (t.Flag2(Telemetry.Flag2PumpCooling) ? ", cooling the heater" : "") + ".");
        }
        if (t.DryRun) s.Add("The controller reports a dry-run problem: check the pump has water.");
        if (outputs.SpaPump is int sp) s.Add(On(t, sp) ? $"Spa pump on ({Mode(t.AuxMode(sp))})." : "Spa pump off.");
        if (SpaHeating(frame, outputs) is bool heating)
            s.Add(heating ? $"Spa heating on{(outputs.SpaHeat is int hs ? $" ({Mode(t.AuxMode(hs))})" : "")}." : "Spa heating off.");
        if (outputs.Doser is int d)
        {
            var left = c is { AcidDrumMl: > 0 } ? $" {Text.Num(c.AcidLeftMl / 1000.0)} of {Text.Num(c.AcidDrumMl / 1000.0)} L of acid left ({AcidPct(frame):0}%)." : "";
            s.Add($"Acid dosing {(Dosing(t, d) ? "on" : "off")}.{left}");
        }
        return string.Join(" ", s);
    }

    /// <summary>The status line on the hub's Plugins page.</summary>
    public static string StatusLine(StateFrame frame)
    {
        var t = frame.Telemetry;
        if (t is null) return "Connected";
        var (pump, _) = PoolPump(t);
        return $"{Text.Fixed(t.WaterC)} °C, pump {pump.ToLowerInvariant()}" + (frame.Config is { } c ? $", firmware {c.Firmware}" : "");
    }

    static (string Value, WidgetTone Tone) PoolPump(Telemetry t)
    {
        if (t.DryRun) return ("Dry run", WidgetTone.Alert);
        if (t.MainPumpMode == 0) return ("Off", WidgetTone.Off);
        if (t.Flag2(Telemetry.Flag2PumpPriming)) return ("Priming", WidgetTone.On);
        return (t.PumpSpeedPct > 0 ? $"{t.PumpSpeedPct}%" : "On", WidgetTone.On);
    }

    static string? Chemistry(Telemetry t)
    {
        var parts = new List<string>();
        if (t.Ph > 0) parts.Add($"pH {Text.Fixed(t.Ph)}");
        if (t.OrpMv > 0) parts.Add($"ORP {t.OrpMv}");
        return parts.Count > 0 ? string.Join(" · ", parts) : null;
    }

    static bool On(Telemetry t, int slot) => t.AuxMode(slot) != 0;

    /// <summary>The spa heating output's state; without one, the controller's own spa heater (if it has one).</summary>
    static bool? SpaHeating(StateFrame f, PoolOutputs o)
    {
        if (f.Telemetry is not { } t) return null;
        if (o.SpaHeat is int slot) return On(t, slot);
        return f.Config is { } c && c.AuxTypes.Any(AuxTypes.HeatsSpa) ? t.Flag(Telemetry.FlagSpaHeater) : null;
    }

    static bool Dosing(Telemetry t, int doser) => t.Flag(Telemetry.FlagPhDosing) || On(t, doser);

    static double? AcidPct(StateFrame f) =>
        f.Config is { AcidDrumMl: > 0 } c ? Math.Clamp(100.0 * c.AcidLeftMl / c.AcidDrumMl, 0, 100) : null;

    static (string Value, WidgetTone Tone)? Acid(StateFrame f, PoolOutputs o)
    {
        if (o.Doser is not int d || f.Telemetry is not { } t) return null;
        bool dosing = Dosing(t, d);
        if (AcidPct(f) is double pct && pct < AcidLowPct)
            return (dosing ? "Dosing" : $"{pct:0}% left", WidgetTone.Alert);
        return dosing ? ("Dosing", WidgetTone.On) : ("Off", WidgetTone.Off);
    }

    static int? OrpTarget(FrameConfig? c)
    {
        if (c is null) return null;
        // liquid chlorine (type 8) doses to its own target; salt and mineral chlorinators to the mineral one
        int orp = c.AuxTypes.Contains(8) ? c.OrpLiquidMv : c.OrpMineralMv;
        return orp > 0 ? orp : null;
    }

    /// <summary>How an output is on: 1–20 a schedule, 99 by hand.</summary>
    static string Mode(int mode) => mode switch
    {
        0 => "off",
        99 => "switched on by hand",
        >= 1 and <= 20 => $"schedule {mode}",
        _ => $"mode {mode}",
    };
}

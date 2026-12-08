using Microsoft.Extensions.Logging;
using Pucksley.Plugins.Shared;
using Pucksley.Sdk;

namespace Pucksley.Plugins.SpaHeat;

public sealed class SpaHeatSettings
{
    [Setting("Controller address", Placeholder = "192.168.1.60", Order = 0,
        Help = "The spa heat controller's IP address (give it a fixed one in your router). Its name, spa-heat.local, works where the hub can resolve .local names; in Docker use the IP address.")]
    public string Address { get; set; } = "";

    [Setting("Web password", Secret = true, Order = 1,
        Help = "The controller's web_pass, to set the temperature from the puck and by voice. Without it the hub only reads.")]
    public string Password { get; set; } = "";
}

/// <summary>
/// A spa heat controller (ESP32 thermostat that switches the spa's heating through the pool
/// controller) through its local API: the spa's temperature, whether it's heating, and its set
/// temperature, as a thermostat card on the puck, a dial, and for Claude.
/// </summary>
public sealed class SpaHeatPlugin : PuckPlugin<SpaHeatSettings>, IWidgetProvider
{
    public const string TargetControl = "target";
    const double DialStep = 0.5;
    static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);
    static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(3);

    volatile SpaClient? _client;
    volatile SpaState? _state;
    volatile string? _problem;
    DateTimeOffset _stateAt;
    Poller? _poller;
    ControlDebouncer? _debouncer;

    public override string Id => "spa-heat";
    public override string Name => "Spa heat controller";
    public override string Description =>
        "A spa heat controller on your network (the ESP32 thermostat for a spa heated through a SplashMe pool controller): the spa's temperature and heating on a thermostat card, and its set temperature on the puck's dial and by voice.";
    public override string Icon => "heat";
    public override bool EnabledByDefault => false;

    public override string? Instructions =>
        "The spa (hot tub) heat controller reads a thermometer floating in the spa: use spa_status for the spa's temperature (the pool controller's water temperature is the pool's). " +
        "Its set temperature is where heating stops; it starts again about a degree below.";

    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    internal TimeSpan DialSettle { get; set; } = TimeSpan.FromMilliseconds(800);

    public override async Task StartAsync(CancellationToken cancel)
    {
        _state = null;
        _problem = null;
        if (string.IsNullOrWhiteSpace(Settings.Address))
        {
            _client = null;
            SetStatus(StatusLevel.Warning, "Set the controller's address");
            return;
        }
        try
        {
            _client = new SpaClient(Context.Http, SpaClient.UrlFor(Settings.Address), Settings.Password.Trim());
        }
        catch (UriFormatException)
        {
            _client = null;
            SetStatus(StatusLevel.Error, "That address doesn't look right");
            return;
        }
        _debouncer = new ControlDebouncer(DialSettle);
        await RefreshAsync(cancel).ConfigureAwait(false);
        Context.ControlsChanged();
        _poller = new Poller(PollInterval, RefreshAsync, Log, "Spa");
    }

    public override async Task StopAsync()
    {
        if (_poller is not null) await _poller.DisposeAsync().ConfigureAwait(false);
        _poller = null;
        _debouncer?.Dispose();
        _debouncer = null;
        _client = null;
        Context.WidgetsChanged();
    }

    async Task RefreshAsync(CancellationToken cancel)
    {
        if (_client is not { } client) return;
        try
        {
            Store(await client.GetAsync(cancel).ConfigureAwait(false));
        }
        catch (Exception e) when (e is PluginException or FormatException && !cancel.IsCancellationRequested)
        {
            var why = e.Message.TrimEnd('.');
            SetStatus(StatusLevel.Error, why);
            if (_state is null || Clock() - _stateAt > StaleAfter) _problem = "Can't reach the spa";
            Context.WidgetsChanged();
        }
    }

    void Store(SpaState state)
    {
        var old = _state;
        _state = state;
        _stateAt = Clock();
        _problem = null;
        if (state.TargetC is double t && old?.TargetC != t) Context.ControlValueChanged(TargetControl, t);
        if (old is null || old.TargetMinC != state.TargetMinC || old.TargetMaxC != state.TargetMaxC) Context.ControlsChanged();
        SetStatus(state.Ok ? StatusLevel.Ok : StatusLevel.Warning,
            SpaSummary.StatusLine(state) + (!state.Ok && state.Warning.Length > 0 ? $" ({state.Warning})" : ""));
        Context.WidgetsChanged();
    }

    SpaClient RequireClient() =>
        _client ?? throw new PluginException("The spa controller isn't set up. Add its address on the hub's Plugins page.");

    // ---------------------------------------------------------------- the puck and the prompt

    public IReadOnlyList<PuckWidget> GetWidgets() =>
        _client is { } c ? [SpaSummary.Widget(_state, c.CanSet && _state?.TargetC is not null, _problem, Context.TimeZone)] : [];

    public override IReadOnlyList<PuckControl> GetControls()
    {
        if (_client is not { CanSet: true }) return [];
        var s = _state;
        return
        [
            new PuckControl
            {
                Id = TargetControl, Group = "Heating", Name = "Spa", Kind = ControlKind.Number,
                Value = s?.TargetC ?? 38, Min = s?.TargetMinC ?? 15, Max = s?.TargetMaxC ?? 39.5, Step = DialStep, Unit = "°C",
                Text = s?.TargetC is null ? "…" : null,
            },
        ];
    }

    public override Task OnControlAsync(string controlId, ControlInput input, CancellationToken cancel)
    {
        if (controlId != TargetControl || input.Value is not double value || _client is not { CanSet: true } || _state is not { } s) return Task.CompletedTask;
        var target = Math.Clamp(Math.Round(value / DialStep) * DialStep, s.TargetMinC, s.TargetMaxC);
        _debouncer?.Post(TargetControl, async c =>
        {
            var (set, onBelow, _) = await RequireClient().SetTargetAsync(target, c).ConfigureAwait(false);
            Applied(set, onBelow);
        }, e =>
        {
            Log.LogWarning("Spa set temperature: {Message}", e.Message);
            _ = Context.NotifyAsync($"Couldn't set the spa: {e.Message}", NotifyKind.Alert);
            if (_state?.TargetC is double actual) Context.ControlValueChanged(TargetControl, actual);
            Context.WidgetsChanged();
        });
        return Task.CompletedTask;
    }

    void Applied(double target, double? onBelow)
    {
        if (_state is { } s) _state = s.WithTarget(target, onBelow);
        Context.ControlValueChanged(TargetControl, target);
        Context.WidgetsChanged();
    }

    public override Task<string?> GetContextAsync(ToolCaller caller, CancellationToken cancel) =>
        Task.FromResult(_state is { } s && Clock() - _stateAt < StaleAfter ? SpaSummary.Context(s, Context.TimeZone) : null);

    // ---------------------------------------------------------------- tools

    [Tool("spa_status", "The spa (hot tub) now: its water temperature, the set temperature, whether it's heating and why not, the spa pump, and the power price period.")]
    public async Task<string> SpaStatus(CancellationToken cancel = default)
    {
        var client = RequireClient();
        try
        {
            var state = await client.GetAsync(cancel).ConfigureAwait(false);
            Store(state);
            return SpaSummary.Status(state);
        }
        catch (PluginException) when (_state is { } cached && !cancel.IsCancellationRequested)
        {
            return $"{SpaSummary.Status(cached)} (The spa controller didn't answer just now: this is from {(int)(Clock() - _stateAt).TotalMinutes} min ago.)";
        }
        catch (FormatException e)
        {
            throw new PluginException($"The spa controller sent something unexpected ({e.Message.TrimEnd('.')}).");
        }
    }

    [Tool("spa_set_temperature", "Set the spa (hot tub) temperature in °C, where heating stops (it starts again about a degree below). 15 to 39.5.")]
    public async Task<ToolResult> SetTemperature(
        [Param("The set temperature in °C, e.g. 38.5", Min = 15, Max = 40)] double targetC,
        CancellationToken cancel = default)
    {
        var (set, onBelow, summary) = await RequireClient().SetTargetAsync(targetC, cancel).ConfigureAwait(false);
        Applied(set, onBelow);
        return ToolResult.Ok(summary, Text.Activity($"Spa {Text.Num(set)}°C"));
    }
}

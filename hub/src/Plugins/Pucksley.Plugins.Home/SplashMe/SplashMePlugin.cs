using Microsoft.Extensions.Logging;
using Pucksley.Plugins.Shared;
using Pucksley.Sdk;

namespace Pucksley.Plugins.SplashMe;

public sealed class SplashMeSettings
{
    [Setting("Controller address", Placeholder = "192.168.1.50", Order = 0,
        Help = "The SplashMe controller's IP address on your network (give it a fixed one in your router), or its name, splashme-<last 6 characters of its MAC>.local. " +
               "Its LAN API needs controller firmware 2.5.46 or newer.")]
    public string Address { get; set; } = "";

    [Setting("Spa pump output", Placeholder = "e.g. 4, or Spa Pump", Order = 1,
        Help = "The spa pump's output: its number as the SplashMe app counts them (from 0), or its name (names need the key). Empty: an output named like \"spa pump\", if any.")]
    public string SpaPump { get; set; } = "";

    [Setting("Spa heating output", Placeholder = "e.g. 9, or Spa Heat", Order = 2,
        Help = "The output that heats the spa: its number or name. Empty: the controller's own spa heater, if it has one.")]
    public string SpaHeat { get; set; } = "";

    [Setting("Key", Secret = true, Order = 3, Advanced = true,
        Help = "Optional: the controller's envelope key, 32 hex characters (the SplashMe Home Assistant integration keeps it in its settings). " +
               "With it the hub checks that what it reads came from the controller, and can find outputs by name (one signed query when it starts; " +
               "outputs given by number need none). Reading needs no key, and the hub never switches anything.")]
    public string Key { get; set; } = "";

    [Setting("Port", Order = 4, Advanced = true, Help = "The controller's LAN API port.")]
    public int Port { get; set; } = SplashMeClient.DefaultPort;
}

/// <summary>
/// A SplashMe pool controller on the LAN: the pool's water and chemistry, the pumps, spa heating and
/// acid dosing, as a card on the puck's Widgets face and for Claude. It only reads.
/// </summary>
public sealed class SplashMePlugin : PuckPlugin<SplashMeSettings>, IWidgetProvider
{
    static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);
    /// <summary>A reading older than this is no longer shown as current.</summary>
    static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(3);

    volatile SplashMeClient? _client;
    volatile StateFrame? _frame;
    volatile PoolOutputs _outputs = PoolOutputs.None;
    volatile string? _problem;
    IReadOnlyList<string> _names = [];
    IReadOnlyList<int>? _namedTypes;
    DateTimeOffset _frameAt;
    Poller? _poller;

    public override string Id => "splashme";
    public override string Name => "SplashMe pool";
    public override string Description =>
        "A SplashMe pool controller on your network: the pool's temperature and chemistry, the pumps, spa heating and acid dosing, on the puck's Widgets face and for Claude. It only reads.";
    public override string Icon => "home";
    public override bool EnabledByDefault => false;

    public override string? Instructions =>
        "The pool controller (SplashMe) reports the pool's water temperature, pH and ORP, the pool pump, the spa pump, spa heating and acid dosing. It can't switch anything.";

    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    public override async Task StartAsync(CancellationToken cancel)
    {
        _frame = null;
        _names = [];
        _namedTypes = null;
        _outputs = PoolOutputs.None;
        _problem = null;
        if (string.IsNullOrWhiteSpace(Settings.Address))
        {
            _client = null;
            SetStatus(StatusLevel.Warning, "Set the controller's address");
            return;
        }
        try
        {
            _client = new SplashMeClient(Context.Http, SplashMeClient.UrlFor(Settings.Address, Settings.Port), SplashMeClient.ParseKey(Settings.Key), Clock);
        }
        catch (UriFormatException)
        {
            _client = null;
            SetStatus(StatusLevel.Error, "That address doesn't look right");
            return;
        }
        catch (FormatException)
        {
            _client = null;
            SetStatus(StatusLevel.Error, "The key is 32 hex characters");
            return;
        }
        await RefreshAsync(cancel).ConfigureAwait(false);
        _poller = new Poller(PollInterval, RefreshAsync, Log, "SplashMe");
    }

    public override async Task StopAsync()
    {
        if (_poller is not null) await _poller.DisposeAsync().ConfigureAwait(false);
        _poller = null;
        _client = null;
        Context.WidgetsChanged();
    }

    async Task RefreshAsync(CancellationToken cancel)
    {
        if (_client is not { } client) return;
        try
        {
            await StoreAsync(client, await client.GetStateAsync(cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
        }
        catch (Exception e) when (e is PluginException or FormatException && !cancel.IsCancellationRequested)
        {
            var why = e.Message.TrimEnd('.');
            SetStatus(StatusLevel.Error, why);
            if (_problem is null) Log.LogInformation("SplashMe: {Message}", why);
            if (_frame is null || Clock() - _frameAt > StaleAfter)
                _problem = why.Contains("signature", StringComparison.Ordinal) ? "Check the key" : "Can't reach the controller";
            Context.WidgetsChanged();
        }
    }

    async Task StoreAsync(SplashMeClient client, StateFrame frame, CancellationToken cancel)
    {
        // The outputs' names, when a setting needs them: once, and again when an output is reassigned in
        // the app. A signed query, so only with the key; outputs given by number need no signing at all.
        if (client.HasKey && NeedsNames && frame.Config is { } config && (_namedTypes is null || !_namedTypes.SequenceEqual(config.AuxTypes)))
        {
            try
            {
                _names = await client.GetAuxNamesAsync(cancel).ConfigureAwait(false);
                _namedTypes = config.AuxTypes;
            }
            catch (Exception e) when (e is PluginException or FormatException && !cancel.IsCancellationRequested)
            {
                Log.LogInformation("SplashMe: couldn't read the outputs' names ({Message})", e.Message.TrimEnd('.'));
                _namedTypes = config.AuxTypes;   // not every poll: the next try is when the outputs change or the plugin restarts
            }
        }
        _outputs = PoolOutputs.Resolve(Settings.SpaPump, Settings.SpaHeat, frame.Config ?? _frame?.Config, _names);
        _frame = frame.Config is null && _frame?.Config is { } old ? frame with { Config = old } : frame;
        _frameAt = Clock();
        _problem = null;
        var warnings = new List<string>();
        if (Settings.SpaPump.Trim().Length > 0 && _outputs.SpaPump is null) warnings.Add("no spa pump output by that name");
        if (Settings.SpaHeat.Trim().Length > 0 && _outputs.SpaHeat is null) warnings.Add("no spa heating output by that name");
        SetStatus(warnings.Count > 0 ? StatusLevel.Warning : StatusLevel.Ok,
            PoolSummary.StatusLine(_frame) + (warnings.Count > 0 ? " (" + string.Join(", ", warnings) + ")" : ""));
        Context.WidgetsChanged();
    }

    /// <summary>A setting names an output, or the spa pump is to be found by its name.</summary>
    bool NeedsNames => !IsNumber(Settings.SpaPump) || (Settings.SpaHeat.Trim().Length > 0 && !IsNumber(Settings.SpaHeat));

    static bool IsNumber(string s) => int.TryParse(s.Trim(), out _);

    // ---------------------------------------------------------------- the puck and the prompt

    public IReadOnlyList<PuckWidget> GetWidgets() =>
        _client is null ? [] : [PoolSummary.Widget(_frame, _outputs, _problem)];

    public override Task<string?> GetContextAsync(ToolCaller caller, CancellationToken cancel) =>
        Task.FromResult(_frame is { } f && Clock() - _frameAt < StaleAfter ? PoolSummary.Context(f, _outputs) : null);

    // ---------------------------------------------------------------- tools

    [Tool("pool_status", "The pool and spa now, from the pool controller: the pool's water and air temperature, pH and ORP, the pool pump (speed, power, schedule), the spa pump, spa heating, and acid dosing with how much acid is left.")]
    public async Task<string> PoolStatus(CancellationToken cancel = default)
    {
        if (_client is not { } client) throw new PluginException("The pool controller isn't set up. Add its address on the hub's Plugins page.");
        try
        {
            var frame = await client.GetStateAsync(cancel).ConfigureAwait(false);
            await StoreAsync(client, frame, cancel).ConfigureAwait(false);
            return PoolSummary.Status(_frame!, _outputs);
        }
        catch (Exception e) when (e is PluginException or FormatException && _frame is { } cached && !cancel.IsCancellationRequested)
        {
            var age = Clock() - _frameAt;
            return $"{PoolSummary.Status(cached, _outputs)} (The controller didn't answer just now: this is from {Ago(age)}.)";
        }
        catch (FormatException e)
        {
            throw new PluginException($"The pool controller sent something unexpected ({e.Message.TrimEnd('.')}).");
        }
    }

    static string Ago(TimeSpan age) => age.TotalMinutes < 1 ? "a moment ago" : age.TotalMinutes < 90 ? $"{(int)age.TotalMinutes} min ago" : $"{(int)age.TotalHours} hours ago";
}

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pucksley.Plugins.Shared;
using Pucksley.Sdk;

namespace Pucksley.Plugins.SplashMe;

/// <summary>
/// The SplashMe controller's LAN API (firmware 2.5.46 or newer): <c>POST http://&lt;host&gt;:8080/sm/2/lan/pv2</c>.
/// Reading the state needs no key. A key checks that the state is genuine, and signs the one query
/// the hub sends (<c>aux_names</c>).
/// </summary>
internal sealed class SplashMeClient
{
    public const int DefaultPort = 8080;
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    readonly HttpClient _http;
    readonly byte[]? _key;
    // The controller serves one connection at a time
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly Func<DateTimeOffset> _clock;
    uint _counter;

    public SplashMeClient(HttpClient http, Uri url, byte[]? key, Func<DateTimeOffset>? clock = null)
    {
        _http = http;
        Url = url;
        _key = key;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public Uri Url { get; }

    public bool HasKey => _key is not null;

    /// <summary>The API's URL from what a person typed: "192.168.1.50", "splashme-a1b2c3.local", "http://host:8080".</summary>
    /// <exception cref="UriFormatException">Not an address.</exception>
    public static Uri UrlFor(string address, int port)
    {
        var a = address.Trim().TrimEnd('/');
        if (!a.Contains("://")) a = "http://" + a;
        var u = new Uri(a);
        if (u.Scheme != "http" || string.IsNullOrEmpty(u.Host)) throw new UriFormatException("not an http address");
        var b = new UriBuilder(u) { Path = "/sm/2/lan/pv2", Query = "" };
        if (u.IsDefaultPort) b.Port = port > 0 ? port : DefaultPort;
        return b.Uri;
    }

    /// <summary>The key as typed: 32 hex characters (spaces and colons ignored). Null when empty.</summary>
    /// <exception cref="FormatException">Not 16 bytes of hex.</exception>
    public static byte[]? ParseKey(string? text)
    {
        var hex = new string((text ?? "").Where(c => !char.IsWhiteSpace(c) && c != ':' && c != '-').ToArray());
        if (hex.Length == 0) return null;
        if (hex.Length != 32 || !hex.All(Uri.IsHexDigit)) throw new FormatException("the key is 32 hex characters");
        return Convert.FromHexString(hex);
    }

    /// <summary>The whole state: temperatures, chemistry, pump, every output.</summary>
    public async Task<StateFrame> GetStateAsync(CancellationToken cancel)
    {
        var env = await PostAsync("state", "", null, cancel).ConfigureAwait(false)
                  ?? throw new FormatException("the controller sent no state");
        return Pv2.DecodeFrame(Pv2.Unwrap(_key, env));
    }

    /// <summary>Each output's name, as set in the SplashMe app (a signed query: needs the key).</summary>
    public async Task<IReadOnlyList<string>> GetAuxNamesAsync(CancellationToken cancel)
    {
        if (_key is null) throw new PluginException("Reading the outputs' names needs the controller's key.");
        var env = await PostAsync("q", "aux_names", [], cancel).ConfigureAwait(false)
                  ?? throw new FormatException("the controller sent no names");
        return Pv2.DecodeAuxNames(Pv2.Unwrap(_key, env));
    }

    /// <summary>One exchange. With a <paramref name="payload"/> (even empty) the request is signed.</summary>
    async Task<byte[]?> PostAsync(string op, string name, byte[]? payload, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            return await DeviceCall.RunAsync("the pool controller", Timeout, cancel, async c =>
            {
                string env = "";
                if (payload is not null)
                {
                    if (_key is null) throw new PluginException("This needs the controller's key.");
                    env = Convert.ToHexString(Pv2.Wrap(_key, await NextCounterAsync(c).ConfigureAwait(false), payload)).ToLowerInvariant();
                }
                var body = new JsonObject { ["op"] = op, ["name"] = name, ["env"] = env }.ToJsonString();
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using var r = await _http.PostAsync(Url, content, c).ConfigureAwait(false);
                var text = await r.Content.ReadAsStringAsync(c).ConfigureAwait(false);
                if (!r.IsSuccessStatusCode)
                    throw new PluginException($"The pool controller answered HTTP {(int)r.StatusCode}." +
                                              (r.StatusCode == System.Net.HttpStatusCode.NotFound ? " Its LAN API needs firmware 2.5.46 or newer." : ""));
                JsonObject? json;
                try
                {
                    json = JsonNode.Parse(text) as JsonObject;
                }
                catch (JsonException)
                {
                    json = null;
                }
                if (json is null) throw new FormatException("the controller's answer isn't JSON");
                if (json["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var isOk) && !isOk)
                    throw new PluginException($"The pool controller refused it ({json["err"]?.ToString() ?? "no reason given"}).");
                if (json["env"] is null) return null;
                if (json["env"] is not JsonValue v || !v.TryGetValue<string>(out var hex)) throw new FormatException("the controller's answer has no envelope");
                return hex.Length == 0 ? null : Convert.FromHexString(hex);
            }).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The counter is Unix seconds and must rise with every signed message. The app and SplashMe's
    /// cloud sign with the current second too, so never sign ahead of the clock: a second message in
    /// the same second waits for the next one.
    /// </summary>
    async Task<uint> NextCounterAsync(CancellationToken cancel)
    {
        while (true)
        {
            var now = (uint)_clock().ToUnixTimeSeconds();
            if (now > _counter)
            {
                _counter = now;
                return now;
            }
            if (_counter - now > 5)
            {
                // the clock stepped back: trust it rather than wait
                _counter = now;
                return now;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancel).ConfigureAwait(false);
        }
    }
}

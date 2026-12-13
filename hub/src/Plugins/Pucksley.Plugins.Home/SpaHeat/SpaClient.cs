using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Pucksley.Plugins.Shared;
using Pucksley.Sdk;

namespace Pucksley.Plugins.SpaHeat;

/// <summary>The spa heat controller's local API: <c>GET /api/v1/spa</c>, and <c>POST /api/v1/target</c> with the web password.</summary>
internal sealed class SpaClient(HttpClient http, Uri baseUrl, string password)
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(6);

    public Uri BaseUrl { get; } = baseUrl;

    public bool CanSet => password.Length > 0;

    /// <summary>The base URL from what a person typed: "192.168.1.60", "spa-heat.local", "http://host:80/".</summary>
    /// <exception cref="UriFormatException">Not an address.</exception>
    public static Uri UrlFor(string address)
    {
        var a = address.Trim();
        if (!a.Contains("://")) a = "http://" + a;
        var u = new Uri(a);
        if (u.Scheme is not ("http" or "https") || string.IsNullOrEmpty(u.Host)) throw new UriFormatException("not an http address");
        return new UriBuilder(u) { Path = "/", Query = "" }.Uri;
    }

    public Task<SpaState> GetAsync(CancellationToken cancel) =>
        DeviceCall.RunAsync("the spa controller", Timeout, cancel, async c =>
        {
            using var r = await http.GetAsync(new Uri(BaseUrl, "api/v1/spa"), c).ConfigureAwait(false);
            var text = await r.Content.ReadAsStringAsync(c).ConfigureAwait(false);
            if (!r.IsSuccessStatusCode)
                throw new PluginException($"The spa controller answered HTTP {(int)r.StatusCode}." +
                                          (r.StatusCode == HttpStatusCode.NotFound ? " Its firmware may be too old for the local API." : ""));
            return SpaState.Parse(text);
        });

    /// <summary>Sets the temperature. Returns the board's sentence about it, and where heating starts again.</summary>
    /// <exception cref="PluginException">No password, a wrong one, or a temperature the board refuses (its own sentence).</exception>
    public Task<(double Target, double? OnBelow, string Summary)> SetTargetAsync(double targetC, CancellationToken cancel)
    {
        if (!CanSet) throw new PluginException("Setting the spa temperature needs the spa controller's web password on the hub's Plugins page.");
        return DeviceCall.RunAsync("the spa controller", Timeout, cancel, async c =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseUrl, "api/v1/target"))
            {
                Content = new StringContent(new JsonObject { ["target_c"] = Math.Round(targetC, 1) }.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", password);
            using var r = await http.SendAsync(req, c).ConfigureAwait(false);
            var text = await r.Content.ReadAsStringAsync(c).ConfigureAwait(false);
            var json = Json.Parse(text);
            switch (r.StatusCode)
            {
                case HttpStatusCode.Unauthorized:
                    throw new PluginException("The spa controller didn't accept the web password. Check it on the hub's Plugins page.");
                case HttpStatusCode.Forbidden:
                    throw new PluginException("The spa controller has no web password yet, so it can't be changed over the network. Set web_pass on its serial console.");
                case HttpStatusCode.BadRequest when Json.Str(json, "error") is { Length: > 0 } why:
                    throw new PluginException(why);
            }
            if (!r.IsSuccessStatusCode || Json.Num(json, "target_c") is not double target)
                throw new PluginException($"The spa controller answered HTTP {(int)r.StatusCode}.");
            return (target, Json.Num(json, "on_below_c"), Json.Str(json, "summary") ?? $"Set to {Text.Num(target)} °C.");
        });
    }
}

namespace Pucksley.Sdk;

/// <summary>
/// A plugin that puts cards on the puck's Widgets face: a reading and a few states at a glance
/// (the pool's temperature and its pumps, a thermostat). One card per page; a person swipes
/// between them. Call <see cref="IPluginContext.WidgetsChanged"/> whenever what they show changes:
/// the hub sends only the cards that did.
/// </summary>
public interface IWidgetProvider
{
    /// <summary>The cards to show now, from a cache (this is called often). Ids are local to the plugin.</summary>
    IReadOnlyList<PuckWidget> GetWidgets();
}

/// <summary>
/// One card on the Widgets face: a small title, a big reading with its unit, a line under it, up to
/// four status rows, an optional gauge around the rim, and optionally a dial.
/// </summary>
public sealed record PuckWidget
{
    /// <summary>Unique within the plugin, e.g. <c>pool</c>.</summary>
    public required string Id { get; init; }

    /// <summary>The small header, e.g. "Pool". About 18 characters fit.</summary>
    public required string Title { get; init; }

    /// <summary>The big reading, e.g. "22.9". Null shows a dash. About 8 characters fit.</summary>
    public string? Value { get; init; }

    /// <summary>After the reading, e.g. "°C".</summary>
    public string? Unit { get; init; }

    /// <summary>
    /// The line under the reading, e.g. "pH 7.6 · ORP 711". With a <see cref="Dial"/> it labels the
    /// dial's value, which the puck shows after it ("Set" → "Set 39.5°C") and keeps current as it's turned.
    /// </summary>
    public string? Caption { get; init; }

    /// <summary>Up to four rows of states ("Pool pump  75%"). More are dropped.</summary>
    public IReadOnlyList<WidgetRow> Rows { get; init; } = [];

    /// <summary>An arc around the rim showing where the reading sits in a range (a temperature between 15 and 40).</summary>
    public WidgetGauge? Gauge { get; init; }

    /// <summary>
    /// The id of one of the plugin's own <see cref="ControlKind.Number"/> controls. Turning the puck
    /// on this card changes that control (the plugin's <see cref="IPlugin.OnControlAsync"/> gets it,
    /// as from the Controls face), and the gauge marks its value: a thermostat's set temperature.
    /// </summary>
    public string? Dial { get; init; }
}

/// <summary>One status row: a label on the left, its state on the right, and a dot whose colour is the tone.</summary>
public sealed record WidgetRow(string Label, string Value, WidgetTone Tone = WidgetTone.None);

public enum WidgetTone
{
    /// <summary>Information, no dot (a reading such as "pH 7.6").</summary>
    None,

    /// <summary>Off or idle: a grey dot, the value in grey.</summary>
    Off,

    /// <summary>On or running: a green dot.</summary>
    On,

    /// <summary>Heating: an orange dot.</summary>
    Warm,

    /// <summary>Needs a look: a red dot, the value in red.</summary>
    Alert,
}

/// <summary>Where <paramref name="Value"/> sits between <paramref name="Min"/> and <paramref name="Max"/>, with an optional mark (a target).</summary>
public sealed record WidgetGauge(double Min, double Max, double Value, double? Mark = null);

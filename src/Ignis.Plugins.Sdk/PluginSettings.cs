using System.Text.Json;
using Ignis.Plugins.Protocol;

namespace Ignis.Plugins.Sdk;

/// <summary>
/// The plugin's settings, as the user set them in Ignis's Settings (or their defaults from the manifest). Read
/// before <see cref="IPluginStartup.StartAsync"/>, and again whenever the user changes them, which raises
/// <see cref="Changed"/>. Reached through <see cref="PluginContext.Settings"/>. Secrets are in <see cref="PluginSecrets"/>.
/// </summary>
public sealed class PluginSettings
{
    private static readonly IReadOnlyDictionary<string, JsonElement> NoValues = new Dictionary<string, JsonElement>();

    private volatile IReadOnlyDictionary<string, JsonElement> _values = NoValues;

    internal PluginSettings()
    {
    }

    /// <summary>Every setting that has a value, by key.</summary>
    public IReadOnlyDictionary<string, JsonElement> Values => _values;

    /// <summary>Raised after the user changed the settings and <see cref="Values"/> holds the new ones.</summary>
    /// <remarks>
    /// Raised on a thread-pool thread, possibly while a query, a load or an action of the plugin runs on another one:
    /// a handler that changes state those read must make that safe. Handlers run one after the other; one that throws
    /// is logged and the others still run.
    /// </remarks>
    public event Action? Changed;

    /// <summary>A text setting (<c>string</c>, <c>choice</c> or <c>path</c>); null when it has no value or isn't text.</summary>
    public string? GetString(string key) =>
        _values.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>A <c>bool</c> setting; null when it has no value or isn't true or false.</summary>
    public bool? GetBool(string key) =>
        _values.TryGetValue(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    /// <summary>A <c>number</c> setting; null when it has no value or isn't a number.</summary>
    public double? GetNumber(string key) =>
        _values.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;

    internal void Replace(IReadOnlyDictionary<string, JsonElement>? values) =>
        _values = values is null ? NoValues : new Dictionary<string, JsonElement>(values, StringComparer.Ordinal);

    /// <summary>Raises <see cref="Changed"/>, each handler on its own: one that throws is logged and the others still run.</summary>
    internal void RaiseChanged(IPluginLogger logger)
    {
        if (Changed is not { } changed)
            return;

        foreach (var handler in changed.GetInvocationList().Cast<Action>())
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                logger.Error("A Settings.Changed handler failed.", ex);
            }
        }
    }
}

/// <summary>
/// The plugin's secrets (API keys, tokens), kept encrypted by Ignis for the current Windows user. The ones declared
/// in the manifest are entered in Ignis's Settings; the plugin can store more of its own with <see cref="SetAsync"/>.
/// Reached through <see cref="PluginContext.Secrets"/>.
/// </summary>
public sealed class PluginSecrets
{
    private static readonly IReadOnlyDictionary<string, string> NoSecrets = new Dictionary<string, string>();

    private readonly PluginHostServices _host;
    private readonly object _lock = new();
    private IReadOnlyDictionary<string, string> _secrets = NoSecrets;
    private long _version;
    // The latest accepted write of each key, stamped with the version when Ignis accepted it. A settings read still
    // under way may not have seen it.
    private readonly Dictionary<string, (long Stamp, string? Value)> _writes = new(StringComparer.Ordinal);

    internal PluginSecrets(PluginHostServices host)
    {
        _host = host;
    }

    /// <summary>The secret stored under <paramref name="key"/>, or null.</summary>
    public string? Get(string key)
    {
        lock (_lock)
            return _secrets.TryGetValue(key, out var value) ? value : null;
    }

    /// <summary>
    /// Stores <paramref name="value"/> under <paramref name="key"/> in Ignis, or deletes it when null. <see cref="Get"/>
    /// gives the new value once Ignis has accepted it; a refusal throws <see cref="PluginHostException"/>.
    /// </summary>
    public async Task SetAsync(string key, string? value, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        await _host.RequestAsync(
            ProtocolInfo.HostSecretsSet,
            new SecretSetParams(key, value),
            ProtocolJsonContext.Default.SecretSetParams,
            ProtocolJsonContext.Default.EmptyResult,
            ct).ConfigureAwait(false);

        lock (_lock)
        {
            var secrets = new Dictionary<string, string>(_secrets, StringComparer.Ordinal);
            if (value is null)
                secrets.Remove(key);
            else
                secrets[key] = value;
            _secrets = secrets;
            // Stamped now that Ignis has accepted it, not when the set began: a read asked before this point may be
            // answered with the old value even though the set began earlier.
            _writes[key] = (++_version, value);
        }
    }

    /// <summary>
    /// Counts the writes Ignis has accepted so far. A settings read takes it before it asks Ignis, and gives it to
    /// <see cref="Replace"/>: a write accepted before that is in the answer, one accepted after may not be.
    /// </summary>
    internal long Version
    {
        get
        {
            lock (_lock)
                return _version;
        }
    }

    /// <summary>
    /// Takes the secrets Ignis answered, then applies on top of them the writes accepted after <paramref name="readSince"/>
    /// (the <see cref="Version"/> when the read was asked), which the answer may not have seen. Reads run one at a time
    /// and later ones start at a later version, so the writes up to <paramref name="readSince"/> are not needed again.
    /// </summary>
    internal void Replace(IReadOnlyDictionary<string, string>? secrets, long readSince)
    {
        lock (_lock)
        {
            var taken = secrets is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(secrets, StringComparer.Ordinal);

            foreach (var (key, (stamp, value)) in _writes.ToArray())
            {
                if (stamp <= readSince)
                {
                    _writes.Remove(key);
                    continue;
                }

                if (value is null)
                    taken.Remove(key);
                else
                    taken[key] = value;
            }

            _secrets = taken;
        }
    }
}

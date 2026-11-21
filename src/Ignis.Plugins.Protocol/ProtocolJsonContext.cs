using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ignis.Plugins.Protocol;

/// <summary>
/// Source-generated serialization for every protocol message, so nothing here uses reflection and a
/// plugin built with Native AOT can use it.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(InitializeParams))]
[JsonSerializable(typeof(InitializeResult))]
[JsonSerializable(typeof(PluginCapabilities))]
[JsonSerializable(typeof(QueryParams))]
[JsonSerializable(typeof(QueryResult))]
[JsonSerializable(typeof(ResultsUpdateParams))]
[JsonSerializable(typeof(InvokeActionParams))]
[JsonSerializable(typeof(InvokeActionResult))]
[JsonSerializable(typeof(ItemsLoadParams))]
[JsonSerializable(typeof(ItemsLoadResult))]
[JsonSerializable(typeof(ItemsChangedParams))]
[JsonSerializable(typeof(ItemDto))]
[JsonSerializable(typeof(LogParams))]
[JsonSerializable(typeof(CancelParams))]
[JsonSerializable(typeof(QueryCancelParams))]
[JsonSerializable(typeof(EmptyParams))]
[JsonSerializable(typeof(EmptyResult))]
[JsonSerializable(typeof(ResultDto))]
[JsonSerializable(typeof(IconDto))]
[JsonSerializable(typeof(PreviewDto))]
[JsonSerializable(typeof(ConfirmDto))]
[JsonSerializable(typeof(ActionDto))]
[JsonSerializable(typeof(TextParams))]
[JsonSerializable(typeof(ClipboardTextResult))]
[JsonSerializable(typeof(OpenParams))]
[JsonSerializable(typeof(LaunchParams))]
[JsonSerializable(typeof(NotifyParams))]
[JsonSerializable(typeof(PluginSettingsValues))]
[JsonSerializable(typeof(SecretSetParams))]
[JsonSerializable(typeof(SettingsChangedParams))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
public sealed partial class ProtocolJsonContext : JsonSerializerContext;

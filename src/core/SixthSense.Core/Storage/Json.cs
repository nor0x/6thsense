using System.Text.Json;
using System.Text.Json.Serialization;

namespace SixthSense.Core.Storage;

internal static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, Options);

    public static T? FromData<T>(object? data) where T : class => data switch
    {
        null => null,
        JsonElement { ValueKind: JsonValueKind.Object } e => e.Deserialize<T>(Options),
        JsonElement { ValueKind: JsonValueKind.String } e => JsonSerializer.Deserialize<T>(e.GetString()!, Options),
        string s when s.Length > 0 => JsonSerializer.Deserialize<T>(s, Options),
        T t => t,
        _ => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(data, Options), Options),
    };
}

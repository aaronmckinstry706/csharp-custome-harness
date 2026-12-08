using System.Text.Json;

namespace OllamaHarness.Tools;

/// <summary>Lenient argument accessors: small models send numbers/bools as strings and nulls for omitted args.</summary>
public static class ToolArgs
{
    public static string RequireString(JsonElement args, string name) =>
        GetString(args, name) is { Length: > 0 } s ? s : throw new ToolException($"missing required argument '{name}'");

    public static string? GetString(JsonElement args, string name)
    {
        if (!TryGet(args, name, out var v)) return null;
        return v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
    }

    public static int? GetInt(JsonElement args, string name)
    {
        if (!TryGet(args, name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt32(out var i) => i,
            JsonValueKind.String when string.IsNullOrWhiteSpace(v.GetString()) => null,
            JsonValueKind.String when int.TryParse(v.GetString(), out var i) => i,
            _ => throw new ToolException($"argument '{name}' must be an integer"),
        };
    }

    public static bool? GetBool(JsonElement args, string name)
    {
        if (!TryGet(args, name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(v.GetString(), out var b) => b,
            JsonValueKind.String when string.IsNullOrWhiteSpace(v.GetString()) => null,
            _ => throw new ToolException($"argument '{name}' must be true or false"),
        };
    }

    private static bool TryGet(JsonElement args, string name, out JsonElement value)
    {
        value = default;
        return args.ValueKind == JsonValueKind.Object
               && args.TryGetProperty(name, out value)
               && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
    }

    public static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement.Clone();
}

using System.Text.Json;

namespace OllamaHarness.Tools;

/// <summary>Lenient argument accessors: small models send numbers/bools as strings and nulls for omitted args.</summary>
public static class ToolArgs
{
    /// <summary>Aliases accepted for every tool: models often rename the common parameters.</summary>
    private static readonly Dictionary<string, string[]> CommonAliases = new()
    {
        ["path"] = ["file", "file_path", "filepath", "filename"],
    };

    /// <summary>Required string; <paramref name="aliases"/> are other parameter names the model may use instead.</summary>
    public static string RequireString(JsonElement args, string name, params string[] aliases) =>
        GetString(args, name, aliases) is { Length: > 0 } s ? s : throw new ToolException($"missing required argument '{name}'");

    public static string? GetString(JsonElement args, string name, params string[] aliases)
    {
        foreach (var n in Names(name, aliases))
        {
            if (!TryGet(args, n, out var v)) continue;
            return v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
        }
        return null;
    }

    private static IEnumerable<string> Names(string name, string[] aliases) =>
        new[] { name }.Concat(aliases).Concat(CommonAliases.GetValueOrDefault(name, []));

    public static int? GetInt(JsonElement args, string name)
    {
        if (!TryGet(args, name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt32(out var i) => i,
            JsonValueKind.Number when v.TryGetDouble(out var d) && d == Math.Floor(d) && Math.Abs(d) <= int.MaxValue => (int)d, // "3.0"
            JsonValueKind.String when string.IsNullOrWhiteSpace(v.GetString()) => null,
            JsonValueKind.String when int.TryParse(v.GetString(), out var i) => i,
            JsonValueKind.String when double.TryParse(v.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var d)
                                      && d == Math.Floor(d) && Math.Abs(d) <= int.MaxValue => (int)d,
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

using System.Text.Json;

namespace CodingAgentRunner.Sessions;

internal static class ClaudeSessionProtocol
{
    internal static string UserMessage(string uuid, string text, string? priority) =>
        JsonSerializer.Serialize(new UserMessageFrame(uuid, new UserContent(text), priority), JsonOptions);

    internal static string Interrupt(string id, bool cancelQueued) =>
        JsonSerializer.Serialize(new
        {
            type = "control_request",
            request_id = id,
            request = new { subtype = "interrupt", cancel_queued = cancelQueued ? true : (bool?)null },
        }, JsonOptions);

    internal static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
            ? property : default;

    internal static string? String(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;

    internal static int? Count(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.Number } property && property.TryGetInt32(out var count)
            ? Math.Max(0, count) : null;

    internal static HashSet<string>? Strings(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal)
            : null;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record UserMessageFrame(string Uuid, UserContent Message, string? Priority)
    {
        public string Type => "user";

        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
        public string? ParentToolUseId => null;
    }

    private sealed record UserContent(string Content)
    {
        public string Role => "user";
    }
}

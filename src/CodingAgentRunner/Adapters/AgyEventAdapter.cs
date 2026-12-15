using System.Globalization;
using System.Text.Json;
using CodingAgentRunner.Events;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Model;

namespace CodingAgentRunner.Adapters;

/// <summary>Maps agy print-mode output. Use one instance per run for ordered stdout replay.</summary>
public sealed class AgyEventAdapter
{
    private bool _sessionStarted;
    private string? _model;
    private string? _cwd;
    private string? _permissionMode;
    private readonly Dictionary<long, string> _activeTools = [];

    /// <summary>Map an isolated line without retaining session or tool state.</summary>
    public static IEnumerable<CliRunEvent> Map(string line, string runId, CliStreamKind stream = CliStreamKind.Stdout)
        => new AgyEventAdapter().Parse(line, runId, stream);

    /// <summary>Map a line and retain stdout state for the next line from this run. Stderr parsing is stateless.</summary>
    public IReadOnlyList<CliRunEvent> Parse(string line, string runId, CliStreamKind stream = CliStreamKind.Stdout)
    {
        if (stream == CliStreamKind.Stderr
            && (line.Contains("auto-denied", StringComparison.OrdinalIgnoreCase)
                || line.Contains("soft-denied", StringComparison.OrdinalIgnoreCase)))
        {
            return [Diagnostic(line, runId, "permission-soft-denied", "permission",
                "Antigravity denied a tool permission and continued the run.", DiagnosticSeverity.Warning)];
        }
        if (stream != CliStreamKind.Stdout)
            return [Unknown(line, runId)];

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var kind = String(root, "event");
            var nested = Property(root, kind ?? "");
            var payload = nested.ValueKind == JsonValueKind.Object ? nested : root;
            var events = new List<CliRunEvent>();
            if (kind == "init")
            {
                _model = String(payload, "model");
                _cwd = String(payload, "cwd");
                _permissionMode = String(payload, "permission_mode");
                events.Add(new CliRunEvent.SessionInitializing { RunId = runId });
            }

            var conversationId = String(root, "conversation_id");
            if (string.IsNullOrWhiteSpace(conversationId))
                conversationId = String(payload, "conversation_id");
            if (!_sessionStarted && !string.IsNullOrWhiteSpace(conversationId))
            {
                _sessionStarted = true;
                events.Add(new CliRunEvent.SessionStarted(conversationId)
                {
                    RunId = runId, Model = _model, Cwd = _cwd, PermissionMode = _permissionMode,
                });
            }

            var mapped = kind switch
            {
                "init" => null,
                "step_update" => MapStep(payload, line, runId),
                "result" => MapResult(payload, line, runId),
                _ => Unknown(line, runId),
            };
            if (mapped is not null)
                events.Add(mapped);
            return events;
        }
        catch (JsonException)
        {
            return [Unknown(line, runId)];
        }
    }

    private CliRunEvent? MapStep(JsonElement step, string line, string runId) =>
        String(step, "step_type") switch
        {
            "user_input" => String(step, "state") == "DONE" ? new CliRunEvent.TurnStarted { RunId = runId } : null,
            "agent_response" => String(step, "text_delta") is { Length: > 0 } text
                ? new CliRunEvent.OutputDelta(text) { RunId = runId } : null,
            "tool" => MapTool(step, line, runId),
            "checkpoint" => MapCheckpoint(step, line, runId),
            _ when Property(step, "subagent_info").ValueKind == JsonValueKind.Object
                => Diagnostic(line, runId, "subagent-update", "step", "Antigravity reported a subagent update."),
            _ => Unknown(line, runId),
        };

    private CliRunEvent MapTool(JsonElement step, string line, string runId)
    {
        var tool = Property(step, "tool_info");
        var name = String(step, "tool_name") ?? String(tool, "name");
        var index = Number(step, "step_index");
        switch (String(step, "state"))
        {
            case "ACTIVE":
                if (index is long activeIndex && name is not null)
                    _activeTools[activeIndex] = name;
                var parameters = Property(tool, "parameters");
                var argument = String(parameters, "CommandLine") ?? String(parameters, "TargetFile")
                    ?? String(parameters, "url") ?? String(parameters, "Url")
                    ?? String(parameters, "FilePath") ?? String(parameters, "path");
                return new CliRunEvent.ToolStarted(name ?? "tool", argument) { RunId = runId };
            case "DONE":
                if (index is long doneIndex && _activeTools.Remove(doneIndex, out var activeName))
                    name ??= activeName;
                var error = Error(tool);
                var failed = error is not null || Property(tool, "error").ValueKind == JsonValueKind.Object
                    || String(step, "status") == "ERROR";
                var output = String(tool, "output") ?? error;
                return new CliRunEvent.ToolCompleted(name ?? "tool", failed, output?.Split('\n', 2)[0].TrimEnd('\r'))
                { RunId = runId };
            default:
                return Unknown(line, runId);
        }
    }

    private static CliRunEvent MapCheckpoint(JsonElement step, string line, string runId)
    {
        var plan = Property(step, "plan");
        if (plan.ValueKind == JsonValueKind.Object)
        {
            var items = Property(plan, "items");
            plan = items.ValueKind == JsonValueKind.Array ? items : Property(plan, "steps");
        }
        if (plan.ValueKind == JsonValueKind.Array)
        {
            var items = new List<PlanFrameItem>();
            foreach (var item in plan.EnumerateArray())
            {
                var title = item.ValueKind == JsonValueKind.String ? item.GetString()
                    : String(item, "title") ?? String(item, "content") ?? String(item, "step");
                if (!string.IsNullOrWhiteSpace(title))
                    items.Add(new PlanFrameItem(String(item, "id") ?? PlanItemId.From(title), title,
                        PlanItemStatus.Normalize(String(item, "status"))));
            }
            return new CliRunEvent.PlanUpdated("agy.checkpoint", items) { RunId = runId };
        }
        if (plan.ValueKind == JsonValueKind.String && plan.GetString() is { Length: > 0 } text)
            return new CliRunEvent.PlanUpdated("agy.checkpoint", [new PlanFrameItem(PlanItemId.From(text), text, "pending")])
            { RunId = runId };
        return Diagnostic(line, runId, "checkpoint", "step", "Antigravity reported a checkpoint.");
    }

    private static CliRunEvent MapResult(JsonElement result, string line, string runId)
    {
        var status = String(result, "status")?.ToUpperInvariant();
        return status switch
        {
            "SUCCESS" => new CliRunEvent.TurnCompleted(Usage(Property(result, "usage"))) { RunId = runId },
            "ERROR" or "INVALID" => new CliRunEvent.TurnFailed(Error(result) ?? status) { RunId = runId },
            "CANCELED" or "INTERRUPTED" => new CliRunEvent.Interrupt(
                InterruptReason.TurnInterrupted, Error(result) ?? status, IsFatal: true) { RunId = runId },
            _ => Unknown(line, runId),
        };
    }

    private static string? Usage(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object)
            return null;
        var summary = new List<string>();
        foreach (var (field, label) in UsageFields)
            if (Number(usage, field) is long value)
                summary.Add(label + "=" + value.ToString(CultureInfo.InvariantCulture));
        return summary.Count == 0 ? null : string.Join(' ', summary);
    }

    private static readonly (string Field, string Label)[] UsageFields =
    [
        ("input_tokens", "input"), ("output_tokens", "output"), ("thinking_tokens", "reasoning"),
        ("cache_read_tokens", "cache_read"), ("total_tokens", "total"),
    ];

    private static CliRunEvent.Diagnostic Diagnostic(string line, string runId, string code, string category, string summary,
        DiagnosticSeverity severity = DiagnosticSeverity.Info) => new()
    {
        RunId = runId, Severity = severity, Subsystem = CliTypes.Agy, Code = code, Category = category,
        Summary = summary, RawDetail = line, DedupeKey = $"agy:{code}",
    };

    private static CliRunEvent.Unknown Unknown(string line, string runId)
        => new(line.Length <= 200 ? line : line[..200], line) { RunId = runId };

    private static string? Error(JsonElement obj)
        => String(obj, "error") ?? String(Property(obj, "error"), "message");

    private static JsonElement Property(JsonElement obj, string key)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static string? String(JsonElement obj, string key)
        => Property(obj, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static long? Number(JsonElement obj, string key)
        => Property(obj, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : null;
}

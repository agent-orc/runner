using System.Text.Json;
using CodingAgentRunner.Events;
using CodingAgentRunner.Model;

namespace CodingAgentRunner.Adapters;

/// <summary>
/// Maps Codex's <c>codex exec --json</c> JSONL output onto the typed
/// <see cref="CliRunEvent"/> contract. The frame catalogue is intentionally
/// closer to the App Server protocol than to the legacy <c>session_meta</c> shape
/// — a future migration to the App Server transport keeps this mapping.
///
/// <para>
/// Real frames (verified against <c>codex 0.128.0</c>):
/// </para>
/// <list type="bullet">
///   <item><c>thread.started</c> with <c>thread_id</c> &#8594; <see cref="CliRunEvent.SessionStarted"/>.</item>
///   <item><c>turn.started</c> &#8594; <see cref="CliRunEvent.TurnStarted"/>.</item>
///   <item><c>item.completed</c> with <c>item.type=agent_message</c> &#8594; <see cref="CliRunEvent.OutputDelta"/> (carries <c>item.text</c>).</item>
///   <item><c>item.completed</c> with <c>item.type=command_call</c> / <c>file_change</c> / etc. &#8594; <see cref="CliRunEvent.ToolCompleted"/>.</item>
///   <item><c>item.started</c> when applicable &#8594; <see cref="CliRunEvent.ToolStarted"/>.</item>
///   <item><c>item.started</c> / <c>item.completed</c> with <c>item.type=reasoning</c> &#8594; <see cref="CliRunEvent.Heartbeat"/> (liveness ping; see <see cref="IsReasoningItem"/>).</item>
///   <item><c>turn.completed</c> with <c>usage</c> &#8594; <see cref="CliRunEvent.TurnCompleted"/> — the CLI's real completion signal.</item>
///   <item><c>turn.failed</c> &#8594; <see cref="CliRunEvent.TurnFailed"/>.</item>
///   <item><c>session_meta</c> (legacy shape) &#8594; <see cref="CliRunEvent.SessionStarted"/>.</item>
///   <item><c>token_count</c> with <c>rate_limits</c> (core-protocol shape) &#8594; one
///     <see cref="CliRunEvent.RateLimitObserved"/> per window, with the precise
///     <c>used_percent</c>. As of codex 0.142 the <c>exec --json</c> stream does NOT
///     emit this frame; it lives in the rollout logs (wrapped as
///     <c>{"type":"event_msg","payload":{"type":"token_count",…}}</c> — pass the
///     <c>payload</c> object to this adapter when replaying) and in the app-server
///     protocol. The mapping serves such replay and future stream versions.</item>
///   <item>everything else &#8594; <see cref="CliRunEvent.Unknown"/>.</item>
/// </list>
/// </summary>
public static class CodexEventAdapter
{
    private static readonly System.Text.RegularExpressions.Regex PluginIdRegex = new(
        @"plugin=""(?<id>[^""]+)""",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Map one Codex output line to zero or more <see cref="CliRunEvent"/> instances. Structured JSON frames come from stdout; known stderr warnings become typed diagnostics.</summary>
    public static IEnumerable<CliRunEvent> Map(string line, string runId)
        => Map(line, runId, CliStreamKind.Stdout);

    /// <summary>Map one Codex output line, preserving which process stream produced it.</summary>
    public static IEnumerable<CliRunEvent> Map(string line, string runId, CliStreamKind stream)
    {
        if (TryMapDiagnostic(line, runId, stream, out var diagnostic))
        {
            yield return diagnostic;
            yield break;
        }

        if (string.IsNullOrWhiteSpace(line))
        {
            if (stream == CliStreamKind.Stderr)
                yield return new CliRunEvent.Unknown("", line) { RunId = runId };
            yield break;
        }

        if (line[0] != '{')
        {
            if (stream == CliStreamKind.Stderr)
                yield return new CliRunEvent.Unknown(Truncate(line, 200) ?? "", line) { RunId = runId };
            yield break;
        }

        JsonDocument? doc = null;
        var parseFailed = false;
        try { doc = JsonDocument.Parse(line); }
        catch
        {
            parseFailed = true;
        }

        if (parseFailed)
        {
            if (stream == CliStreamKind.Stderr)
                yield return new CliRunEvent.Unknown(Truncate(line, 200) ?? "", line) { RunId = runId };
            yield break;
        }

        using var _ = doc!;
        if (doc!.RootElement.ValueKind != JsonValueKind.Object) yield break;

        var root = doc.RootElement;
        var type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;

        switch (type)
        {
            case "thread.started":
            {
                var id = root.TryGetProperty("thread_id", out var tid) ? tid.GetString() : null;
                yield return new CliRunEvent.SessionStarted(id) { RunId = runId };
                yield break;
            }
            case "session_meta":
            {
                // Legacy shape; same semantic meaning as thread.started.
                var id = root.TryGetProperty("session_id", out var sid) ? sid.GetString() : null;
                yield return new CliRunEvent.SessionStarted(id) { RunId = runId };
                yield break;
            }
            case "turn.started":
                yield return new CliRunEvent.TurnStarted { RunId = runId };
                yield break;
            case "turn.completed":
            {
                string? usage = null;
                if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                    usage = FormatUsage(u);
                yield return new CliRunEvent.TurnCompleted(usage) { RunId = runId };
                yield break;
            }
            case "turn.failed":
            {
                // The error has shipped as an object with a message and as a plain
                // string; any other shape still reports the failure.
                var reason = !root.TryGetProperty("error", out var e) ? null
                    : e.ValueKind == JsonValueKind.String ? e.GetString()
                    : e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out var m)
                        && m.ValueKind == JsonValueKind.String ? m.GetString()
                    : null;
                reason ??= "error";
                yield return new CliRunEvent.TurnFailed(reason) { RunId = runId };
                yield break;
            }
            case "token_count":
            {
                foreach (var evt in MapRateLimits(root, runId)) yield return evt;
                yield break;
            }
            case "item.started":
            {
                if (TryExtractPlan(root, out var startItems))
                    yield return new CliRunEvent.PlanUpdated("codex/update_plan", startItems) { RunId = runId };
                if (IsReasoningItem(root))
                {
                    yield return new CliRunEvent.Heartbeat { RunId = runId };
                    yield break;
                }
                var (kind, name, arg) = ClassifyItem(root);
                if (kind == "tool")
                    yield return new CliRunEvent.ToolStarted(name, arg) { RunId = runId };
                yield break;
            }
            case "item.completed":
            {
                if (TryExtractPlan(root, out var doneItems))
                    yield return new CliRunEvent.PlanUpdated("codex/update_plan", doneItems) { RunId = runId };
                if (IsReasoningItem(root))
                {
                    yield return new CliRunEvent.Heartbeat { RunId = runId };
                    yield break;
                }
                var (kind, name, arg) = ClassifyItem(root);
                if (kind == "agent_message")
                {
                    if (!string.IsNullOrEmpty(arg))
                        yield return new CliRunEvent.OutputDelta(arg!) { RunId = runId };
                }
                else if (kind == "tool")
                {
                    yield return new CliRunEvent.ToolCompleted(name, IsError: false, FirstLine: Truncate(arg, 200))
                    { RunId = runId };
                }
                yield break;
            }
            default:
                yield return new CliRunEvent.Unknown(Truncate(line, 200) ?? "", line) { RunId = runId };
                yield break;
        }
    }

    internal static CliRunEvent? MapAppServerItem(JsonElement item, string runId, bool completed, bool streamed)
    {
        var type = item.GetProperty("type").GetString();
        if (type == "reasoning")
            return new CliRunEvent.Heartbeat { RunId = runId };
        if (type == "agentMessage")
            return completed && !streamed && item.GetProperty("text").GetString() is { Length: > 0 } text
                ? new CliRunEvent.OutputDelta(text) { RunId = runId }
                : null;

        var name = type switch
        {
            "commandExecution" => "command_execution",
            "fileChange" => "file_change",
            "mcpToolCall" => "mcp_tool_call",
            "dynamicToolCall" => "dynamic_tool_call",
            "collabAgentToolCall" => "collab_tool_call",
            "webSearch" => "web_search",
            "imageView" => "image_view",
            "imageGeneration" => "image_generation",
            "sleep" => "sleep",
            _ => null,
        };
        if (name is null)
            return null;

        var argument = ItemArgument(item);
        if (!completed)
            return new CliRunEvent.ToolStarted(name, argument) { RunId = runId };

        var failed = item.TryGetProperty("status", out var status) && status.GetString() is "failed" or "declined";
        var output = item.TryGetProperty("aggregatedOutput", out var aggregate) ? aggregate.GetString() : null;
        return new CliRunEvent.ToolCompleted(name, failed, Truncate(output?.Split('\n', 2)[0] ?? argument, 200))
            { RunId = runId };
    }

    internal static CliRunEvent? MapAppServerPlan(JsonElement parameters, string runId) =>
        TryReadPlan(parameters, out var items)
            ? new CliRunEvent.PlanUpdated("codex/update_plan", items) { RunId = runId }
            : null;

    /// <summary>Token counts of one app-server <c>tokenUsage.last</c> or <c>tokenUsage.total</c> object; null when it is not an object.</summary>
    internal static CodexTokenCounts? ReadAppServerUsage(JsonElement usage) =>
        usage.ValueKind == JsonValueKind.Object
            ? ReadUsage(usage, "inputTokens", "cachedInputTokens", "outputTokens", "reasoningOutputTokens", "cacheWriteInputTokens")
            : null;

    /// <summary>
    /// Recognise Codex stderr warnings that should surface as typed diagnostics
    /// instead of prose. The parser is deliberately conservative: only the known
    /// helper-binary / PATH and plugin-loader warnings are typed here. Everything
    /// else remains lossless through <see cref="CliRunEvent.Unknown"/>.
    /// </summary>
    private static bool TryMapDiagnostic(string line, string runId, CliStreamKind stream, out CliRunEvent evt)
    {
        evt = null!;
        if (stream != CliStreamKind.Stderr || string.IsNullOrWhiteSpace(line))
            return false;

        var raw = line.Trim();
        var observedAt = TryReadTimestamp(raw);
        if (raw.IndexOf("plugin is not installed", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            var plugins = PluginIdRegex.Matches(raw)
                .Select(m => m.Groups["id"].Value)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            evt = new CliRunEvent.Diagnostic
            {
                RunId = runId,
                ObservedAt = observedAt,
                Severity = DiagnosticSeverity.Warning,
                Subsystem = "plugin-loader",
                Code = "codex.plugin.not-installed",
                Category = "plugin-not-installed",
                Summary = plugins.Length > 0
                    ? $"Codex reported that plugin {string.Join(", ", plugins.Select(p => $"\"{p}\""))} is not installed"
                    : "Codex reported that a plugin is not installed",
                Remediation = "Reinstall or refresh the bundled plugin cache entry.",
                RawDetail = raw,
                DedupeKey = plugins.Length > 0
                    ? $"codex.plugin.not-installed|{string.Join("|", plugins)}"
                    : "codex.plugin.not-installed",
                Plugins = plugins,
            };
            return true;
        }

        if (raw.IndexOf("helper paths are unavailable", StringComparison.OrdinalIgnoreCase) >= 0
            || raw.IndexOf("helper path is unavailable", StringComparison.OrdinalIgnoreCase) >= 0
            || raw.IndexOf("helper binary", StringComparison.OrdinalIgnoreCase) >= 0
            || raw.IndexOf("path alias", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            evt = new CliRunEvent.Diagnostic
            {
                RunId = runId,
                ObservedAt = observedAt,
                Severity = DiagnosticSeverity.Warning,
                Subsystem = "path",
                Code = "codex.path.helper-binary",
                Category = "path-helper-binary",
                Summary = "Codex could not resolve a helper binary or PATH alias.",
                Remediation = "Repair the bundled helper install or fix PATH so Codex resolves the expected executable.",
                RawDetail = raw,
                DedupeKey = "codex.path.helper-binary",
            };
            return true;
        }

        return false;
    }

    private static DateTime TryReadTimestamp(string raw)
    {
        var separator = raw.IndexOf(' ');
        if (separator > 0
            && DateTimeOffset.TryParse(raw[..separator], System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var timestamp))
            return timestamp.UtcDateTime;
        return DateTime.UtcNow;
    }

    /// <summary>
    /// True when the frame's nested <c>item</c> is a Codex <c>reasoning</c> block.
    /// Codex at higher reasoning efforts (notably <c>xhigh</c>) thinks silently for
    /// minutes — emitting only reasoning items — before its first turn frame, so the
    /// run sits in <see cref="RunPhase.PromptConsumed"/> producing no
    /// <see cref="CliRunEvent.OutputDelta"/>. A reasoning item is therefore mapped
    /// to a <see cref="CliRunEvent.Heartbeat"/> liveness ping (it resets the
    /// watchdog silence clock) rather than to a phantom
    /// <c>ToolStarted</c>/<c>ToolCompleted</c> for a "reasoning" tool, which would
    /// both pollute the tool log and mis-advance the phase to
    /// <see cref="RunPhase.ToolExecuting"/>.
    /// </summary>
    private static bool IsReasoningItem(JsonElement root)
    {
        if (!root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object)
            return false;
        var itemType = item.TryGetProperty("type", out var ity) ? ity.GetString() : null;
        return string.Equals(itemType, "reasoning", StringComparison.Ordinal);
    }

    /// <summary>
    /// Map a Codex item frame's nested <c>item</c> object onto a normalized
    /// (kind, name, argument) triple. <c>kind</c> is one of <c>agent_message</c>,
    /// <c>tool</c>, or <c>other</c>.
    /// </summary>
    private static (string Kind, string Name, string? Argument) ClassifyItem(JsonElement root)
    {
        if (!root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object)
            return ("other", "item", null);

        var itemType = item.TryGetProperty("type", out var ity) ? ity.GetString() : null;
        if (string.Equals(itemType, "agent_message", StringComparison.Ordinal))
        {
            var text = item.TryGetProperty("text", out var tx) ? tx.GetString() : null;
            return ("agent_message", "agent_message", text);
        }

        return string.IsNullOrEmpty(itemType) ? ("other", "item", null) : ("tool", itemType, ItemArgument(item));
    }

    private static string? ItemArgument(JsonElement item)
    {
        // The last two fields identify delegated tools and agents.
        foreach (var key in new[] { "command", "file_path", "path", "query", "url", "tool", "agent_name" })
            if (item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString();
        return null;
    }

    /// <summary>
    /// Detect a Codex <c>update_plan</c> item and pull its plan steps. The item
    /// shape is <c>{"item":{"type":"update_plan","plan":[{"step","status"}]}}</c>.
    /// Tolerant of <c>content</c> as an alias for <c>step</c>. Returns false for any
    /// non-plan item so the normal tool-call path is unaffected.
    /// </summary>
    private static bool TryExtractPlan(JsonElement root, out IReadOnlyList<PlanFrameItem> items)
    {
        items = System.Array.Empty<PlanFrameItem>();
        if (!root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object) return false;
        var itemType = item.TryGetProperty("type", out var ity) ? ity.GetString() : null;
        if (!string.Equals(itemType, "update_plan", StringComparison.Ordinal)) return false;
        return TryReadPlan(item, out items);
    }

    private static bool TryReadPlan(JsonElement source, out IReadOnlyList<PlanFrameItem> items)
    {
        items = [];
        if (!source.TryGetProperty("plan", out var plan) || plan.ValueKind != JsonValueKind.Array) return false;
        var list = new List<PlanFrameItem>();
        foreach (var entry in plan.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var title = entry.TryGetProperty("step", out var st) ? st.GetString() : null;
            if (string.IsNullOrWhiteSpace(title) && entry.TryGetProperty("content", out var ct)) title = ct.GetString();
            if (string.IsNullOrWhiteSpace(title)) continue;
            var status = entry.TryGetProperty("status", out var ss) ? ss.GetString() : null;
            list.Add(new PlanFrameItem(PlanItemId.From(title), title!.Trim(), PlanItemStatus.Normalize(status)));
        }
        if (list.Count == 0) return false;
        items = list;
        return true;
    }

    /// <summary>
    /// Map a core-protocol <c>token_count</c> frame's <c>rate_limits</c> object onto
    /// one <see cref="CliRunEvent.RateLimitObserved"/> per window. Window labels use
    /// the same minutes-based vocabulary as the built-in Codex quota probe
    /// (300&#160;min &#8594; <c>5-hour</c>, 10&#160;080&#160;min &#8594; <c>weekly</c>;
    /// a window without <c>window_minutes</c> falls back to its property name, so
    /// <c>primary</c>/<c>secondary</c> never collapse onto one label) — this keeps
    /// <see cref="Quota.QuotaService.Observe"/> merging events and probe results into
    /// the same <see cref="Quota.QuotaWindow"/>. Codex serializes absent optionals as
    /// explicit JSON null, so every numeric read is gated on the value kind. A frame
    /// with a null / absent <c>rate_limits</c> maps to nothing (known codex behaviour
    /// in some sessions). The snapshot-level <c>rate_limit_reached_type</c> is
    /// attributed to the most-used window only.
    /// </summary>
    private static IEnumerable<CliRunEvent> MapRateLimits(JsonElement root, string runId)
    {
        if (!root.TryGetProperty("rate_limits", out var rl) || rl.ValueKind != JsonValueKind.Object)
            yield break;

        var reached = rl.TryGetProperty("rate_limit_reached_type", out var rt) && rt.ValueKind == JsonValueKind.String
            ? rt.GetString()
            : null;

        var windows = new List<(string Label, double? UsedPercent, long ResetsAt)>();
        foreach (var property in new[] { "primary", "secondary" })
        {
            if (!rl.TryGetProperty(property, out var window) || window.ValueKind != JsonValueKind.Object) continue;

            double? minutes = window.TryGetProperty("window_minutes", out var wm)
                && wm.ValueKind == JsonValueKind.Number && wm.TryGetDouble(out var m) ? m : null;
            double? usedPercent = window.TryGetProperty("used_percent", out var up)
                && up.ValueKind == JsonValueKind.Number && up.TryGetDouble(out var pct) ? pct : null;
            var resetsAt = window.TryGetProperty("resets_at", out var ra)
                && ra.ValueKind == JsonValueKind.Number && ra.TryGetDouble(out var reset) ? Quota.UnixTimestamp.ToSeconds(reset) : 0L;

            windows.Add((Quota.CodexSessionLogProbe.WindowLabel(minutes, property), usedPercent, resetsAt));
        }

        // The reached flag is snapshot-level; blaming every window would misreport
        // the one that still has headroom. Attribute it to the most-used window.
        var reachedLabel = reached is not null && windows.Count > 0
            ? windows.OrderByDescending(w => w.UsedPercent ?? 0).First().Label
            : null;

        foreach (var (label, usedPercent, resetsAt) in windows)
        {
            yield return new CliRunEvent.RateLimitObserved(
                Window: label,
                Status: label == reachedLabel ? $"reached:{reached}" : "allowed",
                ResetsAt: resetsAt,
                OverageStatus: null,
                IsUsingOverage: false,
                UsedPercent: usedPercent) { RunId = runId };
        }
    }

    private static string FormatUsage(JsonElement usage) =>
        ReadUsage(usage, "input_tokens", "cached_input_tokens", "output_tokens", "reasoning_output_tokens", "cache_write_input_tokens").Format();

    private static CodexTokenCounts ReadUsage(JsonElement usage, string input, string cached, string output, string reasoning, string cacheWrite)
    {
        long Read(string key) => usage.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) ? count : 0;
        return new CodexTokenCounts(Read(input), Read(cached), Read(output), Read(reasoning), Read(cacheWrite));
    }

    private static string? Truncate(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return s;
        return s!.Length <= max ? s : s[..max];
    }
}

/// <summary>Codex token counts in the order of the usage summary it publishes on <c>TurnCompleted</c>.</summary>
internal readonly record struct CodexTokenCounts(long Input, long Cached, long Output, long Reasoning, long CacheWrite)
{
    public static CodexTokenCounts operator +(CodexTokenCounts a, CodexTokenCounts b) =>
        new(a.Input + b.Input, a.Cached + b.Cached, a.Output + b.Output, a.Reasoning + b.Reasoning, a.CacheWrite + b.CacheWrite);

    public static CodexTokenCounts operator -(CodexTokenCounts a, CodexTokenCounts b) =>
        new(a.Input - b.Input, a.Cached - b.Cached, a.Output - b.Output, a.Reasoning - b.Reasoning, a.CacheWrite - b.CacheWrite);

    /// <summary>The summary <see cref="Metrics.UsageSummaryParser"/> reads.</summary>
    public string Format() => $"input={Input} cached={Cached} output={Output} reasoning={Reasoning} cache_write={CacheWrite}";
}

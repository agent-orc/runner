using System.Text.Json;
using CodingAgentRunner.Events;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Model;
using static CodingAgentRunner.Execution.AcpJson;

namespace CodingAgentRunner.Sessions;

internal sealed class AntigravityAcpTurn(string runId, string sessionId, string? permissionMode,
    Action<CliRunEvent> publish, CancellationToken stopToken)
{
    private readonly object _steerGate = new();
    private readonly TaskCompletionSource _steeringClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, Tool> _tools = new();
    private Task<AcpResponse?>? _steer;
    private volatile bool _promptSent;
    private bool _acknowledged;

    public string RunId => runId;
    public string SessionId => sessionId;
    public CancellationToken StopToken => stopToken;
    public bool PromptSent => _promptSent;
    public bool Acknowledged => _acknowledged;
    public bool CanSteer => _promptSent && !SteeringClosed.IsCompleted && !stopToken.IsCancellationRequested;
    public Task SteeringClosed => _steeringClosed.Task;

    public Task<AcpResponse?>? SteerReply
    {
        get { lock (_steerGate) return _steer; }
    }

    public bool BeginPrompt()
    {
        if (stopToken.IsCancellationRequested)
            return false;
        _promptSent = true;
        return true;
    }

    public Task<AcpResponse?>? TrySteer(Func<Task<AcpResponse?>> send)
    {
        lock (_steerGate)
            return CanSteer ? _steer = send() : null;
    }

    public void CloseSteering() => _steeringClosed.TrySetResult();

    public void OriginalReply(AcpResponse reply)
    {
        CloseSteering();
        if (reply.ConfirmsPrompt)
            Acknowledge();
    }

    public void SteerResponse(AcpResponse reply)
    {
        if (reply.RejectedBeforeDispatch)
            return;
        CloseSteering();
        if (reply.ConfirmsPrompt)
            Acknowledge();
    }

    public void Read(JsonElement parameters)
    {
        if (!_promptSent || String(parameters, "sessionId") != sessionId)
            return;

        var update = Property(parameters, "update");
        switch (String(update, "sessionUpdate"))
        {
            case "agent_message_chunk" when Text(Property(update, "content")) is { Length: > 0 } text:
                Acknowledge();
                Publish(new CliRunEvent.OutputDelta(text));
                break;
            case "agent_thought_chunk":
                Acknowledge();
                Publish(new CliRunEvent.Heartbeat());
                break;
            case "tool_call":
            case "tool_call_update":
                ReadTool(update);
                break;
            case "plan":
                Acknowledge();
                Publish(new CliRunEvent.PlanUpdated("agy acp", Items(update, "entries")
                    .Select(entry => String(entry, "content") is { } title
                        ? new PlanFrameItem(PlanItemId.From(title), title, PlanItemStatus.Normalize(String(entry, "status")))
                        : null)
                    .OfType<PlanFrameItem>().ToArray()));
                break;
        }
    }

    public object Permission(JsonElement parameters)
    {
        if (!_promptSent || stopToken.IsCancellationRequested || String(parameters, "sessionId") != sessionId)
            return CancelledPermission;

        var call = Property(parameters, "toolCall");
        var options = Property(parameters, "options").ValueKind == JsonValueKind.Array
            ? Items(parameters, "options").Select(option => new AcpPermissionOption(
                String(option, "optionId"), String(option, "name"), String(option, "kind"))).ToArray()
            : null;
        var (optionId, reportApproval) = DecidePermission(permissionMode, String(call, "toolCallId"), options);
        if (reportApproval)
        {
            Acknowledge();
            var title = String(call, "title") ?? String(call, "name") ?? String(call, "kind")
                ?? "Antigravity tool permission";
            var argument = ToolArgument(call);
            Publish(new CliRunEvent.ApprovalRequested(argument is null ? title : $"{title} ({argument})"));
        }

        return stopToken.IsCancellationRequested || optionId is null ? CancelledPermission
            : new { outcome = new { outcome = "selected", optionId } };
    }

    internal static (string? OptionId, bool ReportApproval) DecidePermission(string? mode, string? toolCallId,
        IReadOnlyList<AcpPermissionOption>? options)
    {
        if (string.IsNullOrWhiteSpace(toolCallId) || options is null)
            return default;

        // Agy applies its permission rules before asking. Resolve remaining
        // requests with a one-time option whose ID is unambiguous.
        var reportApproval = CliPermissionModes.Normalize(mode) != CliPermissionModes.Yolo;
        var kind = reportApproval ? "reject_once" : "allow_once";
        var ids = new HashSet<string>(StringComparer.Ordinal);
        string? selected = null;
        foreach (var option in options)
        {
            if (string.IsNullOrWhiteSpace(option.Id) || option.Name is null || string.IsNullOrWhiteSpace(option.Kind)
                || !ids.Add(option.Id))
                return default;
            if (option.Kind == kind)
                selected ??= option.Id;
        }
        return (selected, reportApproval);
    }

    public static object CancelledPermission { get; } = new { outcome = new { outcome = "cancelled" } };

    private void ReadTool(JsonElement update)
    {
        if (String(update, "toolCallId") is not { Length: > 0 } id)
            return;

        Acknowledge();
        if (!_tools.TryGetValue(id, out var tool))
        {
            var title = String(update, "title") ?? String(update, "kind") ?? "tool";
            _tools.Add(id, tool = new Tool(title));
        }
        var status = String(update, "status");
        if (!tool.Started)
        {
            tool.Name = String(update, "name") ?? tool.Name;
            tool.Argument = ToolArgument(update) ?? tool.Argument;
            if (status is null or "pending")
                return;
            tool.Started = true;
            Publish(new CliRunEvent.ToolStarted(tool.Name, tool.Argument));
        }
        if (!tool.Finished && status is "completed" or "failed" or "cancelled")
        {
            tool.Finished = true;
            var firstLine = Items(update, "content").Select(item => Text(Property(item, "content")))
                .FirstOrDefault(text => !string.IsNullOrEmpty(text))?.Split('\n', 2)[0].TrimEnd('\r');
            Publish(new CliRunEvent.ToolCompleted(tool.Name, status != "completed", firstLine));
        }
    }

    public void FinishCancelledTools()
    {
        foreach (var tool in _tools.Values.Where(tool => tool.Started && !tool.Finished))
            Publish(new CliRunEvent.ToolCompleted(tool.Name, true, null));
    }

    private void Acknowledge()
    {
        if (!_acknowledged)
        {
            _acknowledged = true;
            Publish(new CliRunEvent.TurnStarted());
        }
    }

    private void Publish(CliRunEvent evt) => publish(evt with { RunId = runId });

    private static string? Text(JsonElement content) =>
        String(content, "type") == "text" ? String(content, "text") : null;

    private static string? ToolArgument(JsonElement update)
    {
        var input = Property(update, "rawInput");
        return String(input, "command") ?? String(input, "CommandLine")
            ?? String(input, "path") ?? String(input, "TargetFile")
            ?? (input.ValueKind == JsonValueKind.String ? input.GetString() : null)
            ?? Items(update, "locations").Select(location => String(location, "path")).FirstOrDefault(path => path is not null);
    }

    private sealed class Tool(string name)
    {
        public string Name { get; set; } = name;
        public string? Argument { get; set; }
        public bool Started { get; set; }
        public bool Finished { get; set; }
    }
}

internal sealed record AcpPermissionOption(string? Id, string? Name, string? Kind);

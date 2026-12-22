using System.Text.Json;
using CodingAgentRunner.Adapters;
using CodingAgentRunner.Events;
using CodingAgentRunner.Model;

namespace CodingAgentRunner.Sessions;

internal sealed class CodexAppServerTurn(string runId, string threadId, Action<CliRunEvent> publish, CancellationToken stopToken)
{
    private readonly TaskCompletionSource<(RunOutcome Outcome, string? Reason)> _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<string> _streamedItems = new();
    private readonly TaskCompletionSource _steeringClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _providerId;
    // Thread totals before this turn's first model request, and the turn's own usage.
    // A turn with tool calls makes several requests: tokenUsage.last is one request,
    // tokenUsage.total is the thread's running sum, so the turn is total − baseline.
    private CodexTokenCounts? _threadBaseline;
    private CodexTokenCounts? _usage;
    private string? _error;
    private bool _started;

    public string RunId => runId;
    public string ThreadId => threadId;
    public string? ProviderId => Volatile.Read(ref _providerId);
    public bool CanSteer => !_steeringClosed.Task.IsCompleted && !stopToken.IsCancellationRequested && ProviderId is not null;
    public Task SteeringClosed => _steeringClosed.Task;
    public CancellationToken StopToken => stopToken;
    public void CloseSteering() => _steeringClosed.TrySetResult();
    public Task<(RunOutcome Outcome, string? Reason)> Completion => _completed.Task;
    public string? ReportedError => Volatile.Read(ref _error);

    public void AcknowledgeStart(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return;

        Interlocked.CompareExchange(ref _providerId, id, null);
        if (ProviderId == id && !_started)
        {
            _started = true;
            publish(new CliRunEvent.TurnStarted { RunId = runId });
        }
    }

    public void Read(string method, JsonElement parameters)
    {
        if (_steeringClosed.Task.IsCompleted || String(parameters, "threadId") != threadId)
            return;

        if (method == "turn/started")
        {
            if (String(Property(parameters, "turn"), "id") is { } id)
                AcknowledgeStart(id);
            return;
        }

        var providerTurn = Property(parameters, "turn");
        var turnId = String(parameters, "turnId") ?? String(providerTurn, "id");
        if (turnId is null || turnId != ProviderId)
            return;

        CliRunEvent? evt = null;
        switch (method)
        {
            case "turn/completed":
                Complete(providerTurn);
                return;
            case "item/agentMessage/delta":
                if (String(parameters, "delta") is { Length: > 0 } delta)
                {
                    if (String(parameters, "itemId") is { } itemId)
                        _streamedItems.Add(itemId);
                    evt = new CliRunEvent.OutputDelta(delta);
                }
                break;
            case "item/started":
            case "item/completed":
                var item = parameters.GetProperty("item");
                evt = CodexEventAdapter.MapAppServerItem(item, runId, method == "item/completed",
                    String(item, "id") is { } id && _streamedItems.Contains(id));
                break;
            case "turn/plan/updated":
                evt = CodexEventAdapter.MapAppServerPlan(parameters, runId);
                break;
            case "thread/tokenUsage/updated":
                ReadUsage(Property(parameters, "tokenUsage"));
                break;
            case "item/reasoning/summaryTextDelta":
            case "item/reasoning/textDelta":
            case "item/commandExecution/outputDelta":
            case "item/fileChange/outputDelta":
            case "item/mcpToolCall/progress":
                evt = new CliRunEvent.Heartbeat();
                break;
            case "error":
                var message = String(Property(parameters, "error"), "message") ?? "Codex reported a turn error.";
                if (Property(parameters, "willRetry").ValueKind == JsonValueKind.True)
                {
                    evt = new CliRunEvent.Diagnostic
                    {
                        Severity = DiagnosticSeverity.Warning,
                        Subsystem = "app-server",
                        Code = "codex.turn.retry",
                        Summary = message,
                    };
                }
                else if (message != _error)
                {
                    Volatile.Write(ref _error, message);
                    evt = new CliRunEvent.TurnFailed(message);
                }
                break;
        }
        if (evt is not null)
            publish(evt with { RunId = runId });
    }

    private void Complete(JsonElement turn)
    {
        CloseSteering();
        if (TerminalOutcome(String(turn, "status")) is not { } outcome)
        {
            _completed.TrySetException(new IOException("Codex reported turn/completed with a non-terminal status."));
            return;
        }

        string? reason = null;
        if (outcome == RunOutcome.Failed)
        {
            reason = String(Property(turn, "error"), "message") ?? ReportedError ?? "Codex turn failed.";
            if (reason != ReportedError)
                publish(new CliRunEvent.TurnFailed(reason) { RunId = runId });
        }
        else
        {
            if (outcome == RunOutcome.Stopped)
                reason = "interrupted";
            publish(new CliRunEvent.TurnCompleted(_usage?.Format()) { RunId = runId });
        }
        _completed.TrySetResult((outcome, reason));
    }

    private void ReadUsage(JsonElement tokenUsage)
    {
        var last = CodexEventAdapter.ReadAppServerUsage(Property(tokenUsage, "last"));
        var total = CodexEventAdapter.ReadAppServerUsage(Property(tokenUsage, "total"));
        if (total is { } t && (_threadBaseline is not null || last is not null))
        {
            _threadBaseline ??= t - last!.Value;
            _usage = t - _threadBaseline.Value;
        }
        else if (last is { } l)
        {
            // No running total: add up the per-request figures.
            _usage = (_usage ?? default) + l;
        }
    }

    internal static RunOutcome? TerminalOutcome(string? status) => status switch
    {
        "completed" => RunOutcome.Completed,
        "interrupted" => RunOutcome.Stopped,
        "failed" => RunOutcome.Failed,
        _ => null,
    };

    public static string? String(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;
}

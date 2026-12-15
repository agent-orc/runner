using System.Diagnostics;
using System.Text.Json;
using CodingAgentRunner.Events;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Model;
using static CodingAgentRunner.Execution.AcpJson;

namespace CodingAgentRunner.Sessions;

internal sealed class AntigravityCliSession : CliSessionBase
{
    private static readonly Version MinimumSteerVersion = new(1, 5, 31);
    private static readonly TimeSpan SetupTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReplyGrace = TimeSpan.FromSeconds(10);
    private static readonly CliTurnInput DefaultOptions = new("");
    private readonly CliRunEngine _engine;
    private readonly CliSessionRequest _request;
    private AgyAcpConnection? _connection;
    private volatile AntigravityAcpTurn? _turn;
    private CliTurnInput? _fixedOptions;
    private string? _providerId;
    private string? _completedTurnId;

    public AntigravityCliSession(CliRunEngine engine, CliSessionRequest request, bool steer)
        : base(new CliSessionCapabilities(steer, SteerPoint.Unknown, false, true, true), request.IdleTimeout)
    {
        _engine = engine;
        _request = request;
        _providerId = string.IsNullOrWhiteSpace(request.ResumeSessionId) ? null : request.ResumeSessionId;
        StartIdleTimer();
    }

    internal static bool SupportsSteer(string? version)
    {
        var release = version?.Split('+', 2)[0].Split('-', 2);
        return Version.TryParse(release?[0], out var parsed)
            && (parsed > MinimumSteerVersion || parsed == MinimumSteerVersion && release!.Length == 1);
    }

    protected override CliTurnInput ResolveTurnOptions(CliTurnInput input)
    {
        var options = SessionLaunchOptions.Snapshot(input);
        if (_fixedOptions is not { } fixedOptions)
            return options;
        if (SessionLaunchOptions.Equal(options, DefaultOptions) || SessionLaunchOptions.Equal(options, fixedOptions))
            return fixedOptions;
        throw new InvalidOperationException("Antigravity launch options are fixed for the session.");
    }

    protected override Func<Task<string?>>? PrepareSteer(string turnId, CliFollowUp followUp)
    {
        var turn = _turn;
        return turn is { CanSteer: true } && turn.RunId == turnId && _connection is { } connection
            ? () => SteerAsync(connection, turn, followUp)
            : null;
    }

    private async Task<string?> SteerAsync(AgyAcpConnection connection, AntigravityAcpTurn turn, CliFollowUp followUp)
    {
        if (!turn.CanSteer)
            return "no-active-turn";

        using var preparationLifetime = CancellationTokenSource.CreateLinkedTokenSource(turn.StopToken);
        var preparation = _engine.PrepareAttachmentsAsync(new CliRunRequest
        {
            RunId = turn.RunId,
            WorkingDirectory = _request.WorkingDirectory,
            Prompt = followUp.Text,
            Attachments = followUp.Attachments,
        }, preparationLifetime.Token);
        if (await Task.WhenAny(preparation, turn.SteeringClosed).ConfigureAwait(false) != preparation)
            await preparationLifetime.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        try
        {
            var (prepared, error) = await preparation.ConfigureAwait(false);
            if (!turn.CanSteer)
                return "no-active-turn";
            if (error is not null)
                return "steer-rejected";

            var sending = turn.TrySteer(() => connection.PromptAsync(turn.SessionId, prepared!.Request.Prompt,
                turn.SteerResponse, () => turn.CanSteer));
            var reply = sending is null ? null : await sending.ConfigureAwait(false);
            if (reply is null)
                return "no-active-turn";
            if (reply.RejectedBeforeDispatch)
                return turn.CanSteer ? "steer-rejected" : "no-active-turn";
            if (reply.ConfirmsPrompt)
                return null;

            // Cancellation and ambiguous errors give no proof that the follow-up
            // was read. The base reports it as unconfirmed and preserves its text.
            throw new IOException("Antigravity did not confirm the steered prompt.");
        }
        catch (OperationCanceledException) when (preparationLifetime.IsCancellationRequested)
        {
            return "no-active-turn";
        }
    }

    protected override bool DrainAfterFailure(CliRunEvent.RunEnded end) => _completedTurnId == end.RunId;

    protected override async Task<CliRunEvent.RunEnded> RunTurnAsync(string turnId, CliTurnInput input,
        Action<CliRunEvent> publish, Func<RunStopReason> stopReason, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var request = new CliRunRequest
        {
            RunId = turnId,
            WorkingDirectory = _request.WorkingDirectory,
            Model = string.IsNullOrWhiteSpace(_request.Model) ? null : _request.Model.Trim(),
            Prompt = input.Prompt,
            Attachments = input.Attachments,
            AdditionalWorkingDirectories = input.AdditionalWorkingDirectories,
            ThinkingLevel = input.ThinkingLevel,
            PermissionMode = input.PermissionMode,
            ContextMode = input.ContextMode,
            CleanContextLease = input.CleanContextLease,
            ExtraEnvironment = input.ExtraEnvironment,
            Tuning = input.Tuning,
            LaunchExtensions = input.LaunchExtensions,
        };
        _engine.ValidateLaunchOptions(request);
        var (prepared, error) = await _engine.PrepareAttachmentsAsync(request, ct).ConfigureAwait(false);
        if (error is not null)
            return End(RunOutcome.Failed, error);

        Task<AcpResponse?>? replies = null;
        try
        {
            var connection = await EnsureConnectionAsync(request, publish, ct).ConfigureAwait(false);
            _fixedOptions ??= SessionLaunchOptions.Snapshot(input);
            ct.ThrowIfCancellationRequested();

            var turn = new AntigravityAcpTurn(turnId, _providerId!, request.PermissionMode, publish, ct);
            _turn = turn;
            var original = connection.PromptAsync(turn.SessionId, prepared!.Request.Prompt, turn.OriginalReply, turn.BeginPrompt);
            replies = AwaitRepliesAsync(turn, original);
            AcpResponse? reply;
            try
            {
                reply = await replies.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                turn.CloseSteering();
                using var deadline = new CancellationTokenSource(ReplyGrace);
                if (!replies.IsCompleted && turn.PromptSent)
                    await connection.CancelAsync(turn.SessionId, deadline.Token).ConfigureAwait(false);
                reply = await replies.WaitAsync(deadline.Token).ConfigureAwait(false);
            }

            if (reply is null && ct.IsCancellationRequested)
                return End(RunOutcome.Stopped, stopReason().ToString());
            if (reply?.ErrorCode is { } code)
                throw new IOException(AgyAcpConnection.ErrorMessage("session/prompt", code));

            switch (reply?.StopReason)
            {
                case "end_turn":
                    _completedTurnId = turnId;
                    publish(new CliRunEvent.TurnCompleted(null) { RunId = turnId });
                    return End(RunOutcome.Completed);
                case "cancelled":
                    _completedTurnId = turnId;
                    turn.FinishCancelledTools();
                    if (turn.Acknowledged)
                        publish(new CliRunEvent.TurnCompleted(null) { RunId = turnId });
                    return End(RunOutcome.Stopped, ct.IsCancellationRequested ? stopReason().ToString() : "cancelled");
                case "refusal":
                case "max_tokens":
                case "max_turn_requests":
                    _completedTurnId = turnId;
                    return Fail($"Antigravity ended the prompt with {reply.StopReason}.");
                default:
                    throw new IOException("Antigravity returned an invalid stop reason for session/prompt.");
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
        {
            _turn?.CloseSteering();
            await CloseConnectionAsync().ConfigureAwait(false);
            if (replies is not null)
                await ((Task)replies).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return ct.IsCancellationRequested ? End(RunOutcome.Stopped, stopReason().ToString()) : Fail(ex.Message);
        }
        finally
        {
            _turn?.CloseSteering();
            _turn = null;
        }

        CliRunEvent.RunEnded End(RunOutcome outcome, string? reason = null) =>
            new(outcome, reason, null, Stopwatch.GetElapsedTime(started).TotalSeconds) { RunId = turnId };

        CliRunEvent.RunEnded Fail(string reason)
        {
            publish(new CliRunEvent.TurnFailed(reason) { RunId = turnId });
            return End(RunOutcome.Failed, reason);
        }
    }

    private static async Task<AcpResponse?> AwaitRepliesAsync(AntigravityAcpTurn turn, Task<AcpResponse?> original)
    {
        // Either request can reply first. Both settle before this session
        // accepts a new turn, and cancelling bounds the wait for both replies.
        var first = await original.ConfigureAwait(false);
        var steer = turn.SteerReply is { } pending ? await pending.ConfigureAwait(false) : null;
        return steer is { RejectedBeforeDispatch: false } ? steer : first;
    }

    private async Task<AgyAcpConnection> EnsureConnectionAsync(CliRunRequest request,
        Action<CliRunEvent> publish, CancellationToken ct)
    {
        if (_connection is { IsClosed: false } existing)
        {
            publish(new CliRunEvent.RunStarted(existing.ProcessId, CliTypes.Antigravity, request.Model) { RunId = request.RunId });
            return existing;
        }

        await CloseConnectionAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var child = _engine.SpawnAntigravityAcp(request);
        var connection = new AgyAcpConnection(_engine, child, update => _turn?.Read(update),
            parameters => _turn?.Permission(parameters) ?? AntigravityAcpTurn.CancelledPermission);
        _connection = connection;
        if (ReferenceEquals(child.Stdin, Stream.Null))
            throw new IOException("The Antigravity ACP process has no stdin pipe.");

        publish(new CliRunEvent.RunStarted(connection.ProcessId, CliTypes.Antigravity, request.Model) { RunId = request.RunId });
        publish(new CliRunEvent.SessionInitializing { RunId = request.RunId });
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(SetupTimeout);
        try
        {
            var initialized = await connection.InitializeAsync(deadline.Token).ConfigureAwait(false);
            if (Property(initialized, "protocolVersion") is not { ValueKind: JsonValueKind.Number } version
                || !version.TryGetInt32(out var number) || number != 1)
                throw new IOException("Antigravity did not negotiate ACP protocol version 1.");

            var sessionId = _providerId;
            var cwd = request.WorkingDirectory;
            var mcpServers = Array.Empty<object>();
            JsonElement opened;
            if (sessionId is null)
            {
                opened = await connection.CallAsync("session/new", new { cwd, mcpServers }, deadline.Token).ConfigureAwait(false);
                sessionId = String(opened, "sessionId");
                if (string.IsNullOrWhiteSpace(sessionId))
                    throw new IOException("Antigravity did not return a session ID.");
            }
            else
            {
                if (Property(Property(initialized, "agentCapabilities"), "loadSession").ValueKind != JsonValueKind.True)
                    throw new IOException("Antigravity does not advertise ACP session/load.");
                // ACP streams history before replying. No active turn consumes
                // those updates, so replay cannot acknowledge the new prompt.
                opened = await connection.CallAsync("session/load", new { sessionId, cwd, mcpServers }, deadline.Token)
                    .ConfigureAwait(false);
                if (String(opened, "sessionId") is { } loadedId && loadedId != sessionId)
                    throw new IOException("Antigravity returned a different session ID for the load request.");
            }

            await ConfigureAsync(connection, request, sessionId, opened, deadline.Token).ConfigureAwait(false);
            _providerId = sessionId;
            publish(new CliRunEvent.SessionStarted(sessionId) { RunId = request.RunId, Cwd = cwd });
            return connection;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Antigravity ACP session setup timed out.");
        }
    }

    private static async Task ConfigureAsync(AgyAcpConnection connection, CliRunRequest request,
        string sessionId, JsonElement options, CancellationToken ct)
    {
        var modes = Property(options, "modes");
        if (request.Model is { } model)
            options = await SetOptionAsync(connection, sessionId, options, "model", model, ct).ConfigureAwait(false);

        var thinking = CliThinkingLevels.Normalize(CliTypes.Antigravity, request.Model, request.ThinkingLevel);
        if (thinking is not null)
            options = await SetOptionAsync(connection, sessionId, options, "thought_level", thinking, ct).ConfigureAwait(false);

        var modeId = CliPermissionModes.Normalize(request.PermissionMode) switch
        {
            CliPermissionModes.WorkspaceWrite => "accept-edits",
            CliPermissionModes.ReadOnly => "plan",
            _ => null,
        };
        if (modeId is null)
            return;
        if (Items(modes, "availableModes").Any(mode => String(mode, "id") == modeId))
            await connection.CallAsync("session/set_mode", new { sessionId, modeId }, ct).ConfigureAwait(false);
        else
            await SetOptionAsync(connection, sessionId, options, "mode", modeId, ct).ConfigureAwait(false);
    }

    private static async Task<JsonElement> SetOptionAsync(AgyAcpConnection connection, string sessionId,
        JsonElement state, string configId, string requested, CancellationToken ct)
    {
        var option = Items(state, "configOptions").FirstOrDefault(item => String(item, "id") == configId);
        var value = Items(option, "options")
            .SelectMany(item => Property(item, "options").ValueKind == JsonValueKind.Array ? Items(item, "options") : [item])
            .Where(item => string.Equals(String(item, "value"), requested, StringComparison.OrdinalIgnoreCase)
                || configId == "thought_level" && string.Equals(String(item, "name"),
                    requested == CliThinkingLevels.XHigh ? "extra" : requested, StringComparison.OrdinalIgnoreCase))
            .Select(item => String(item, "value"))
            .FirstOrDefault(value => value is not null);
        if (value is null)
            throw new IOException($"Antigravity does not offer the requested ACP {configId} value.");
        if (String(option, "currentValue") == value)
            return state;
        var changed = await connection.CallAsync("session/set_config_option", new { sessionId, configId, value }, ct)
            .ConfigureAwait(false);
        var confirmed = Items(changed, "configOptions").FirstOrDefault(item => String(item, "id") == configId);
        if (String(confirmed, "currentValue") != value)
            throw new IOException($"Antigravity did not confirm the requested ACP {configId} value.");
        return changed;
    }

    private async ValueTask CloseConnectionAsync()
    {
        if (_connection is not { } connection)
            return;
        _connection = null;
        await connection.DisposeAsync().ConfigureAwait(false);
    }

    protected override ValueTask ReleaseAsync() => CloseConnectionAsync();
}

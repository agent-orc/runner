using System.Diagnostics;
using System.Text.Json;
using CodingAgentRunner.Attachments;
using CodingAgentRunner.Events;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Model;
using static CodingAgentRunner.Sessions.CodexAppServerTurn;

namespace CodingAgentRunner.Sessions;

internal sealed class CodexCliSession : CliSessionBase
{
    private static readonly Version MinimumVersion = new(0, 99, 0);
    private static readonly CliTurnInput DefaultOptions = new("");
    private readonly CliRunEngine _engine;
    private readonly CliSessionRequest _request;
    private CodexAppServerConnection? _connection;
    private CliCleanContextLease? _ownedContext;
    private CliTurnInput? _fixedOptions;
    private volatile CodexAppServerTurn? _turn;
    private string? _threadId;
    private string? _completedTurnId;

    public CodexCliSession(CliRunEngine engine, CliSessionRequest request)
        : base(new CliSessionCapabilities(true, SteerPoint.ModelCall, false, true, true), request.IdleTimeout)
    {
        _engine = engine;
        _request = request;
        _threadId = string.IsNullOrWhiteSpace(request.ResumeSessionId) ? null : request.ResumeSessionId;
        StartIdleTimer();
    }

    public static bool SupportsAppServer(string? version)
    {
        var release = version?.Split('+', 2)[0].Split('-', 2);
        return Version.TryParse(release?[0], out var parsed)
            && (parsed > MinimumVersion || parsed == MinimumVersion && release!.Length == 1);
    }

    protected override CliTurnInput ResolveTurnOptions(CliTurnInput input)
    {
        var options = SessionLaunchOptions.Snapshot(input);
        var retained = _fixedOptions?.CleanContextLease ?? _request.CleanContextLease;
        var lease = SessionLaunchOptions.ResolveCleanContextLease(retained, options.CleanContextLease);
        if (_fixedOptions is not { } fixedOptions)
            return options;
        var otherOptions = options with { CleanContextLease = null };
        if (ReferenceEquals(lease, retained)
            && (SessionLaunchOptions.Equal(otherOptions, DefaultOptions)
                || SessionLaunchOptions.Equal(otherOptions, fixedOptions with { CleanContextLease = null })))
            return fixedOptions;
        throw new InvalidOperationException("Codex launch options are fixed for the session.");
    }

    protected override Func<Task<string?>>? PrepareSteer(string turnId, CliFollowUp followUp)
    {
        var turn = _turn;
        return turn is { CanSteer: true } && turn.RunId == turnId && _connection is { } connection
            ? () => SteerAsync(connection, turn, followUp)
            : null;
    }

    private async Task<string?> SteerAsync(CodexAppServerConnection connection, CodexAppServerTurn turn, CliFollowUp followUp)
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
        {
            // Cancel and await the resolver before the queue retries the same attachment.
            await preparationLifetime.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        PreparedAttachments? prepared;
        string? error;
        try { (prepared, error) = await preparation.ConfigureAwait(false); }
        catch (OperationCanceledException) when (preparationLifetime.IsCancellationRequested) { return "no-active-turn"; }
        if (!turn.CanSteer)
            return "no-active-turn";
        if (error is not null)
            return "steer-rejected";

        var expectedTurnId = turn.ProviderId;
        try
        {
            var response = await connection.RequestAsync("turn/steer", new
            {
                threadId = turn.ThreadId,
                input = BuildInput(prepared!),
                expectedTurnId,
            }).ConfigureAwait(false);
            if (String(response, "turnId") != expectedTurnId)
                throw new IOException("Codex acknowledged a different turn for the follow-up.");
            return null;
        }
        catch (CodexRpcException ex)
        {
            return !turn.CanSteer || ex.NoActiveTurn ? "no-active-turn" : "steer-rejected";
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
            Model = _request.Model,
            Prompt = input.Prompt,
            Attachments = input.Attachments,
            AdditionalWorkingDirectories = input.AdditionalWorkingDirectories,
            ThinkingLevel = input.ThinkingLevel,
            PermissionMode = input.PermissionMode,
            ContextMode = input.ContextMode,
            CleanContextLease = input.CleanContextLease ?? _request.CleanContextLease,
            ExtraEnvironment = input.ExtraEnvironment,
            Tuning = input.Tuning,
            LaunchExtensions = input.LaunchExtensions,
        };
        _engine.ValidateLaunchOptions(request);
        var (prepared, error) = await _engine.PrepareAttachmentsAsync(request, ct).ConfigureAwait(false);
        if (error is not null)
            return End(RunOutcome.Failed, error);

        ct.ThrowIfCancellationRequested();
        if (request.CleanContextLease is null && CliContextModes.Normalize(input.ContextMode) == CliContextModes.Clean)
            request = request with { CleanContextLease = _ownedContext ??= _engine.AcquireUnseededCleanContext() };

        CodexAppServerTurn? turn = null;
        try
        {
            var connection = await EnsureConnectionAsync(request, input, publish, ct).ConfigureAwait(false);
            _fixedOptions ??= SessionLaunchOptions.Snapshot(input);
            ct.ThrowIfCancellationRequested();
            turn = new CodexAppServerTurn(turnId, _threadId!, publish, ct);
            _turn = turn;
            var response = await connection.RequestAsync("turn/start", new
            {
                threadId = turn.ThreadId,
                input = BuildInput(prepared!),
            }, result =>
            {
                // The next stdout line can be a notification for this turn.
                if (result.TryGetProperty("turn", out var acknowledged) && String(acknowledged, "id") is { } id)
                    turn.AcknowledgeStart(id);
            }).ConfigureAwait(false);
            if (turn.ProviderId is not { } providerId || String(response.GetProperty("turn"), "id") != providerId)
                throw new IOException("Codex did not acknowledge the expected turn ID.");

            var completedOrClosed = Task.WhenAny(turn.Completion, connection.Closed);
            try
            {
                await completedOrClosed.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (!completedOrClosed.IsCompleted)
                    await InterruptTurnAsync(connection, turn).ConfigureAwait(false);
                await completedOrClosed.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            if (!turn.Completion.IsCompleted)
                throw new IOException(turn.ReportedError ?? "Codex app-server exited before reporting turn/completed.");

            var (outcome, reason) = await turn.Completion.ConfigureAwait(false);
            _completedTurnId = turnId;
            return End(outcome, outcome == RunOutcome.Stopped && ct.IsCancellationRequested ? stopReason().ToString() : reason);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or JsonException or KeyNotFoundException
            or InvalidOperationException)
        {
            if (ex is not CodexRpcException || turn is null)
                await CloseConnectionAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return End(RunOutcome.Stopped, stopReason().ToString());
            if (ex.Message != turn?.ReportedError)
                publish(new CliRunEvent.TurnFailed(ex.Message) { RunId = turnId });
            return End(RunOutcome.Failed, ex.Message);
        }
        finally
        {
            turn?.CloseSteering();
            _turn = null;
        }

        CliRunEvent.RunEnded End(RunOutcome outcome, string? reason) =>
            new(outcome, reason, null, Stopwatch.GetElapsedTime(started).TotalSeconds) { RunId = turnId };
    }

    private async Task<CodexAppServerConnection> EnsureConnectionAsync(CliRunRequest request, CliTurnInput input,
        Action<CliRunEvent> publish, CancellationToken ct)
    {
        if (_connection is { IsClosed: false } existing)
        {
            publish(new CliRunEvent.RunStarted(existing.ProcessId, CliTypes.Codex, request.Model?.Trim()) { RunId = request.RunId });
            return existing;
        }

        await CloseConnectionAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var child = _engine.SpawnCodexAppServer(request);
        if (input.CleanContextLease is not null)
            _fixedOptions ??= SessionLaunchOptions.Snapshot(input);
        var connection = new CodexAppServerConnection(_engine, child, (method, parameters) => _turn?.Read(method, parameters));
        _connection = connection;
        if (ReferenceEquals(child.Stdin, Stream.Null))
            throw new IOException("The Codex app-server process has no stdin pipe.");
        publish(new CliRunEvent.RunStarted(connection.ProcessId, CliTypes.Codex, request.Model?.Trim()) { RunId = request.RunId });
        publish(new CliRunEvent.SessionInitializing { RunId = request.RunId });
        await connection.InitializeAsync().ConfigureAwait(false);
        var resumeId = _threadId;
        var thread = resumeId is not null
            ? await connection.RequestAsync("thread/resume", new { threadId = resumeId, cwd = request.WorkingDirectory }).ConfigureAwait(false)
            : await connection.RequestAsync("thread/start", new { cwd = request.WorkingDirectory }).ConfigureAwait(false);
        var openedId = String(thread.GetProperty("thread"), "id");
        if (string.IsNullOrWhiteSpace(openedId))
            throw new IOException("Codex did not return a thread ID.");
        if (resumeId is not null && !MatchesThreadId(resumeId, openedId))
            throw new IOException("Codex returned a different thread ID for the resume request.");

        _threadId = openedId;
        publish(new CliRunEvent.SessionStarted(openedId)
        {
            RunId = request.RunId,
            Model = String(thread, "model"),
            Cwd = String(thread, "cwd"),
            PermissionMode = request.PermissionMode,
        });
        return connection;
    }

    internal static bool MatchesThreadId(string requested, string opened) =>
        string.Equals(requested, opened, StringComparison.Ordinal)
        || (Guid.TryParseExact(requested, "D", out var requestedId) && Guid.TryParseExact(opened, "D", out var openedId)
            && requestedId == openedId);

    private static async Task InterruptTurnAsync(CodexAppServerConnection connection, CodexAppServerTurn turn)
    {
        try
        {
            await connection.RequestAsync("turn/interrupt", new { threadId = turn.ThreadId, turnId = turn.ProviderId })
                .ConfigureAwait(false);
        }
        catch (CodexRpcException)
        {
            // The turn may have finished before the interrupt reached the server.
        }
    }

    private static object[] BuildInput(PreparedAttachments prepared) =>
        new object[] { new { type = "text", text = prepared.Request.Prompt } }
            .Concat(prepared.Files.Where(BuiltInDescriptors.IsImage)
                .Select(file => new { type = "localImage", path = file.AbsolutePath })).ToArray();

    private async ValueTask CloseConnectionAsync()
    {
        if (_connection is not { } connection)
            return;
        _connection = null;
        await connection.DisposeAsync().ConfigureAwait(false);
    }

    protected override async ValueTask ReleaseAsync()
    {
        try { await CloseConnectionAsync().ConfigureAwait(false); }
        finally { _ownedContext?.Dispose(); }
    }
}

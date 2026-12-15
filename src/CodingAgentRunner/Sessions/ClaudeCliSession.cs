using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CodingAgentRunner.Adapters;
using CodingAgentRunner.Attachments;
using CodingAgentRunner.Events;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Model;
using static CodingAgentRunner.Sessions.ClaudeSessionProtocol;

namespace CodingAgentRunner.Sessions;

internal sealed class ClaudeCliSession : ICliSession
{
    // Provisional baseline observed on 15 December 2026. Raw-stdin priority is unverified.
    private const string MinimumPriorityVersion = "2.1.327";
    private static readonly TimeSpan InterruptTimeout = TimeSpan.FromSeconds(10);
    private static readonly CliTurnInput DefaultOptions = new("");

    private readonly CliRunEngine _engine;
    private readonly CliSessionRequest _request;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _submission = new(1, 1);
    private readonly Channel<CliRunEvent> _events = Channel.CreateUnbounded<CliRunEvent>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly Queue<Pending> _waiting = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Timer _idleTimer;
    private long _idleSince;
    private Child? _child;
    private Turn? _active;
    private CliTurnInput _options = DefaultOptions;
    private CliCleanContextLease? _ownedContext;
    private (string Id, CliCleanContextLease? Context)? _resume;
    private bool _initialResumeAvailable = true;
    private bool _closing;

    internal ClaudeCliSession(CliRunEngine engine, CliSessionRequest request, string? version)
    {
        _engine = engine;
        _request = request;
        var priority = Version.TryParse(version?.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(), out var parsed)
            && parsed >= Version.Parse(MinimumPriorityVersion);
        Capabilities = new(priority, priority ? SteerPoint.ToolBoundary : SteerPoint.Unknown, priority, true, true);
        _idleTimer = new Timer(_ => CheckIdle());
        ArmIdleTimer();
    }

    public string SessionId { get; } = NewId();
    public CliSessionCapabilities Capabilities { get; }
    public IAsyncEnumerable<CliRunEvent> Events => _events.Reader.ReadAllAsync();

    public async Task<CliTurnHandle> StartTurnAsync(CliTurnInput input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Prompt);
        await _submission.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var turn = new Turn(NewId());
            var options = SnapshotOptions(input);
            var useExistingOptions = SameOptions(options, DefaultOptions);
            lock (_gate)
            {
                ValidateOpen(ct);
                if (_active is not null || _child?.Stopping == true)
                    throw new InvalidOperationException("A turn is already active. Send a follow-up to add input.");
                if (_child is not null && !useExistingOptions && !SameOptions(options, _options))
                    throw new InvalidOperationException("Claude launch options are fixed while its session process is open.");
            }
            var (prepared, error) = await _engine.PrepareAttachmentsAsync(
                MakeRequest(turn.Id, input, input.Attachments), ct).ConfigureAwait(false);
            lock (_gate)
            {
                ValidateOpen(ct);
                if (error is not null)
                {
                    End(turn, RunOutcome.Failed, error);
                    return new CliTurnHandle(turn.Id, turn.Completion.Task);
                }

                if (_child is null && !useExistingOptions)
                    _options = options;
                StartTurn(turn, prepared!.Request.Prompt, ct);
                return new CliTurnHandle(turn.Id, turn.Completion.Task);
            }
        }
        finally { _submission.Release(); }
    }

    public async Task<FollowUpReceipt> SendFollowUpAsync(CliFollowUp followUp, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(followUp);
        ArgumentException.ThrowIfNullOrWhiteSpace(followUp.Id);
        ArgumentNullException.ThrowIfNull(followUp.Text);
        if (!Enum.IsDefined(followUp.Mode))
            throw new ArgumentOutOfRangeException(nameof(followUp), "Invalid follow-up mode.");
        followUp = followUp with { Attachments = followUp.Attachments?.ToArray() };

        await _submission.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_gate)
                ValidateOpen(ct);

            var (prepared, error) = await _engine.PrepareAttachmentsAsync(
                MakeRequest(SessionId, new CliTurnInput(followUp.Text), followUp.Attachments), ct).ConfigureAwait(false);

            lock (_gate)
            {
                ValidateOpen(ct);
                if (error is not null)
                {
                    Publish(new CliRunEvent.FollowUpDropped(followUp.Id, followUp.Text, error)
                        { RunId = _active?.Id ?? SessionId });
                    return new FollowUpReceipt(followUp.Id, FollowUpDelivery.Dropped, error);
                }

                var pending = new Pending(NewUuid(), followUp.Id, followUp.Text, prepared!.Request.Prompt);
                var delivery = _active is null && _child?.Stopping != true
                    ? FollowUpDelivery.NewTurn : FollowUpDelivery.Queued;
                string? reason = null;
                if (followUp.Mode == FollowUpMode.Steer)
                {
                    if (_active is not null && Capabilities.Steer && _child is { Stopping: false, Interrupt: null })
                        delivery = FollowUpDelivery.Steered;
                    else
                    {
                        delivery = FollowUpDelivery.Queued;
                        reason = _active is not null && !Capabilities.Steer ? "steer-unsupported" : "no-active-turn";
                    }
                }

                Publish(new CliRunEvent.FollowUpAccepted(followUp.Id, delivery) { RunId = _active?.Id ?? SessionId });
                if (_active is null && _child?.Stopping != true)
                    StartTurn(new Turn(NewId(), pending), pending.Prompt);
                else if (_child is { Stopping: false, Interrupt: null } child
                    && Capabilities.NativeQueue && followUp.Mode != FollowUpMode.Interrupt)
                    Send(child, pending, delivery == FollowUpDelivery.Steered ? "next" : "later");
                else
                {
                    _waiting.Enqueue(pending);
                    if (followUp.Mode == FollowUpMode.Interrupt)
                        RequestInterrupt(new CliInterruptOptions(), RunStopReason.FollowupPause);
                }

                return new FollowUpReceipt(followUp.Id, delivery, reason);
            }
        }
        finally { _submission.Release(); }
    }

    public async Task InterruptAsync(CliInterruptOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        Task? completion;
        lock (_gate)
        {
            ValidateOpen(ct);
            completion = RequestInterrupt(options, RunStopReason.UserStop);
        }
        if (completion is not null)
            await completion.WaitAsync(ct).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
            Close("session-closed");
        return new ValueTask(_closed.Task);
    }

    private Task? RequestInterrupt(CliInterruptOptions options, RunStopReason reason)
    {
        var dropReason = options.DropQueued ? options.Reason ?? "interrupted" : null;
        if (dropReason is not null)
            DropWaiting(dropReason);
        if (_child is not { Stopping: false } child || _active is not { } turn)
            return _active?.Completion.Task;

        // A plain interrupt leaves native messages eligible to start immediately.
        // On older CLIs the only way to clear that backlog is to stop the child.
        if (dropReason is not null && (child.Interrupt is { DropReason: null }
            || !child.CancelQueued && child.Sent.Keys.Any(uuid => uuid != turn.Input?.Uuid)))
        {
            StopChild(child, reason, dropReason);
            return turn.Completion.Task;
        }
        if (child.Interrupt is null)
        {
            var interrupt = new PendingInterrupt(NewUuid(), reason, dropReason, child.Receipts);
            child.Interrupt = interrupt;
            child.Input.Writer.TryWrite(ClaudeSessionProtocol.Interrupt(interrupt.Id, dropReason is not null && child.CancelQueued));
            _ = WatchInterruptAsync(child, interrupt);
        }
        return turn.Completion.Task;
    }

    private async Task WatchInterruptAsync(Child child, PendingInterrupt interrupt)
    {
        try
        {
            await interrupt.Finished.Task.WaitAsync(InterruptTimeout, child.Lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (TimeoutException)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_child, child) && ReferenceEquals(child.Interrupt, interrupt))
                    StopChild(child, interrupt.Reason, interrupt.DropReason);
            }
        }
    }

    private void StartTurn(Turn turn, string prompt, CancellationToken ct = default)
    {
        SetActive(turn);
        if (_child is { } running)
        {
            PublishStarted(turn, running);
            if (turn.Input is { } pending)
                Send(running, pending, Capabilities.NativeQueue ? "later" : null);
            else
                running.Input.Writer.TryWrite(UserMessage(NewUuid(), prompt, null));
        }
        else
        {
            var child = new Child();
            _child = child;
            if (turn.Input is { } pending)
                child.Sent.Add(pending.Uuid, pending);
            _ = RunChildAsync(child, turn, prompt);
        }
        var activeChild = _child!;
        turn.Cancellation = ct.UnsafeRegister(_ =>
        {
            lock (_gate)
            {
                if (ReferenceEquals(_active, turn))
                    StopChild(activeChild, RunStopReason.Cancelled);
            }
        }, null);
    }

    private async Task RunChildAsync(Child child, Turn first, string prompt)
    {
        // Launch preparation can do filesystem and process I/O.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        CliRunEvent.RunEnded result;
        try
        {
            var options = _options;
            var context = options.CleanContextLease;
            if (context is null && CliContextModes.Normalize(options.ContextMode) == CliContextModes.Clean)
                context = _ownedContext ??= _engine.AcquireUnseededCleanContext();

            var resumeId = _initialResumeAvailable ? _request.ResumeSessionId
                : _resume is { } resume && ReferenceEquals(resume.Context, context) ? resume.Id : null;
            var request = MakeRequest(first.Id, options with { Prompt = prompt }) with
            {
                ResumeSessionId = string.IsNullOrWhiteSpace(resumeId) ? null : resumeId,
                CleanContextLease = context,
            };
            child.Context = context;
            result = await _engine.RunSessionProcessAsync(request, keepStdinOpen: true, evt =>
            {
                if (evt is not CliRunEvent.RunStarted started)
                    return;
                lock (_gate)
                {
                    child.Started = started;
                    _initialResumeAvailable = false;
                    if (request.ResumeSessionId is { } id)
                        _resume = (id, context);
                    Publish(started);
                }
            }, () => child.StopReason, child.Lifetime.Token, new ClaudeSessionTransport(
                line => Read(child, line),
                (prepared, stdin, token) => WriteAsync(child, first, prepared, stdin, token))).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (child.Lifetime.IsCancellationRequested)
        {
            result = new CliRunEvent.RunEnded(RunOutcome.Stopped, child.StopReason.ToString(), null, 0);
        }
        catch (Exception ex)
        {
            result = new CliRunEvent.RunEnded(RunOutcome.Failed, ex.Message, null, 0);
        }

        lock (_gate)
        {
            if (child.StopReason != RunStopReason.None)
                result = result with { Outcome = RunOutcome.Stopped, Reason = child.StopReason.ToString() };
            else if (child.WriteFailed)
                result = result with { Outcome = RunOutcome.Failed, Reason = "Claude stdin write failed." };
            else if (result.Outcome == RunOutcome.Completed && _active is not null)
                result = result with { Outcome = RunOutcome.Failed, Reason = "Claude exited before reporting a turn result." };

            var dropReason = child.DropReason ?? "process-exited";
            foreach (var pending in child.Sent.Values)
                Drop(pending, dropReason);
            DropWaiting(dropReason);
            if (_active is { } turn)
                End(turn, result.Outcome, result.Reason, result.ExitCode);

            child.Interrupt?.Finished.TrySetResult();
            child.Input.Writer.TryComplete();
            child.Lifetime.Dispose();
            _child = null;
            if (_closing)
                FinishClose();
            else
                ArmIdleTimer();
        }
    }

    private async Task WriteAsync(Child child, Turn first, string prompt, Stream stdin, CancellationToken ct)
    {
        async Task WriteLineAsync(string line)
        {
            await stdin.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), ct).ConfigureAwait(false);
            await stdin.FlushAsync(ct).ConfigureAwait(false);
        }

        try
        {
            await WriteLineAsync(UserMessage(first.Input?.Uuid ?? NewUuid(), prompt, null)).ConfigureAwait(false);
            await foreach (var line in child.Input.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                await WriteLineAsync(line).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception)
        {
            lock (_gate)
            {
                // Pipe closure during an ordinary child exit is handled by the process monitor.
                if (!ct.IsCancellationRequested && ReferenceEquals(_child, child))
                {
                    child.WriteFailed = true;
                    StopChild(child, RunStopReason.None);
                }
            }
        }
    }

    private void Read(Child child, string line)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(line); }
        catch (JsonException) { return; }
        using (document)
        {
            lock (_gate)
                ReadFrame(child, document.RootElement, line);
        }
    }

    private void ReadFrame(Child child, JsonElement frame, string line)
    {
        if (!ReferenceEquals(_child, child))
            return;

        var type = String(frame, "type");
        if (type == "control_response")
        {
            ReadReceipt(child, Property(frame, "response"));
            return;
        }
        if (child.Interrupt is { Result: not null } waiting)
        {
            waiting.DeferredFrames.Add((frame.Clone(), line));
            return;
        }
        if (type == "system" && String(frame, "subtype") == "init")
        {
            var capabilities = Strings(frame, "capabilities");
            child.Receipts = capabilities?.Contains("interrupt_receipt_v1") == true;
            child.CancelQueued = capabilities?.Contains("interrupt_cancel_queued_v1") == true;
            if (String(frame, "session_id") is { Length: > 0 } id)
                _resume = (id, child.Context);
        }
        if (_active is not { } turn)
            return;

        // Use the ordinary Claude event adapter for turn output.
        string? failure = null;
        try
        {
            foreach (var evt in ClaudeEventAdapter.Map(frame, line, turn.Id))
            {
                if (evt is CliRunEvent.TurnFailed failed)
                    failure = failed.Reason;
                Publish(evt);
            }
        }
        catch (InvalidOperationException) { /* A malformed frame cannot stop the pipe reader. */ }

        if (type != "result")
            return;

        if (Property(frame, "is_error").ValueKind == JsonValueKind.True)
            failure ??= "error";
        var uuids = Strings(frame, "user_message_uuids");
        if (uuids is null && String(frame, "user_message_uuid") is { } uuid)
            uuids = [uuid];
        if (uuids is not null)
        {
            foreach (var delivered in child.Sent.Values.Where(pending => uuids.Contains(pending.Uuid)).ToArray())
                Deliver(child, turn, delivered);
        }
        else if (!Capabilities.NativeQueue && failure is null && child.Interrupt is null && turn.Input is { } received)
        {
            // Older Claude can return a successful result without UUIDs. With local
            // queueing only this turn's one input has been written.
            Deliver(child, turn, received);
        }

        var result = new TurnResult(failure, Count(frame, "queued_turn_count"), uuids);
        if (child.Interrupt is { } interrupt)
        {
            interrupt.Result = result;
            if (interrupt.Receipt is not null)
                FinishInterrupt(child, turn, interrupt, result);
        }
        else
            FinishTurn(child, turn, result, RunStopReason.None);
    }

    private void ReadReceipt(Child child, JsonElement response)
    {
        if (child.Interrupt is not { Receipt: null } interrupt
            || String(response, "request_id") != interrupt.Id)
            return;

        var payload = Property(response, "response");
        var survivors = Strings(payload, "still_queued");
        if (String(response, "subtype") != "success" || interrupt.ExpectReceipt && survivors is null)
        {
            StopChild(child, interrupt.Reason, interrupt.DropReason);
            return;
        }

        var cancelled = Strings(payload, "cancelled");
        if (cancelled is not null)
        {
            foreach (var pending in child.Sent.Values.Where(p => cancelled.Contains(p.Uuid)).ToArray())
            {
                child.Sent.Remove(pending.Uuid);
                Drop(pending, interrupt.DropReason ?? "interrupted");
            }
        }

        interrupt.Receipt = new InterruptReceipt(survivors);
        if (interrupt.Result is { } result && _active is { } turn)
        {
            // An error result can reach stdout before the control response.
            // Use the receipt to account for cancellations confirmed afterward.
            FinishInterrupt(child, turn, interrupt, survivors is null ? result : result with { QueuedCount = null });
        }
    }

    private void FinishInterrupt(Child child, Turn turn, PendingInterrupt interrupt, TurnResult result)
    {
        if (interrupt.Receipt!.Survivors is { } survivors)
        {
            foreach (var pending in child.Sent.Values.Where(p => !survivors.Contains(p.Uuid)).ToArray())
            {
                child.Sent.Remove(pending.Uuid);
                Drop(pending, interrupt.DropReason ?? "interrupted");
            }
        }

        child.Interrupt = null;
        interrupt.Finished.TrySetResult();
        FinishTurn(child, turn, result, interrupt.Reason, interrupt.Receipt.Survivors);
        foreach (var (frame, line) in interrupt.DeferredFrames)
            ReadFrame(child, frame, line);
    }

    private void FinishTurn(Child child, Turn turn, TurnResult result, RunStopReason reason,
        HashSet<string>? survivors = null)
    {
        if (child.Stopping)
            return; // Finish after process exit and cleanup.
        if (turn.Input is { } input && survivors?.Contains(input.Uuid) != true && child.Sent.Remove(input.Uuid))
            Drop(input, "unacknowledged");
        End(turn, reason != RunStopReason.None ? RunOutcome.Stopped
            : result.Failure is null ? RunOutcome.Completed : RunOutcome.Failed,
            reason == RunStopReason.None ? result.Failure : reason.ToString());

        // The result is newer than the receipt snapshot on a clean interrupt.
        // Its turn can consume messages the receipt listed in the prewait batch.
        var queuedCount = result.QueuedCount
            ?? survivors?.Count(uuid => result.DeliveredUuids?.Contains(uuid) != true)
            ?? 0;
        if (queuedCount > 0 || child.Sent.Count > 0)
        {
            // The CLI drains its queue itself, and may combine several UUIDs in
            // one result. Unacknowledged sends also cover writes racing a result.
            var next = new Turn(NewId());
            SetActive(next);
            PublishStarted(next, child);
        }
        else if (_waiting.TryDequeue(out var pending))
        {
            StartTurn(new Turn(NewId(), pending), pending.Prompt);
        }
        else
            ArmIdleTimer();

        if (Capabilities.NativeQueue)
            while (_waiting.TryDequeue(out var queued))
                Send(child, queued, "later");
    }

    private void Send(Child child, Pending pending, string? priority)
    {
        child.Sent.Add(pending.Uuid, pending);
        child.Input.Writer.TryWrite(UserMessage(pending.Uuid, pending.Prompt, priority));
    }

    private void Deliver(Child child, Turn turn, Pending pending)
    {
        if (child.Sent.Remove(pending.Uuid))
            Publish(new CliRunEvent.FollowUpDelivered(pending.Id, turn.Id) { RunId = turn.Id });
    }

    private void Drop(Pending pending, string reason) =>
        Publish(new CliRunEvent.FollowUpDropped(pending.Id, pending.Text, reason) { RunId = _active?.Id ?? SessionId });

    private void DropWaiting(string reason)
    {
        while (_waiting.TryDequeue(out var pending))
            Drop(pending, reason);
    }

    private void SetActive(Turn turn)
    {
        _active = turn;
        _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
    }

    private void PublishStarted(Turn turn, Child child)
    {
        if (child.Started is { } started)
            Publish(started with { RunId = turn.Id });
    }

    private void End(Turn turn, RunOutcome outcome, string? reason, int? exitCode = null)
    {
        var evt = new CliRunEvent.RunEnded(outcome, reason, exitCode, Stopwatch.GetElapsedTime(turn.Started).TotalSeconds)
            { RunId = turn.Id };
        if (ReferenceEquals(_active, turn))
            _active = null;
        turn.Cancellation.Unregister();
        Publish(evt);
        turn.Completion.TrySetResult(evt);
    }

    private static void StopChild(Child child, RunStopReason reason, string? dropReason = null)
    {
        if (child.Stopping)
            return;
        child.Stopping = true;
        child.StopReason = reason;
        child.DropReason = dropReason;
        _ = child.Lifetime.CancelAsync();
    }

    private void ValidateOpen(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_closing, this);
    }

    private void Publish(CliRunEvent evt) => _events.Writer.TryWrite(evt);

    private void ArmIdleTimer()
    {
        _idleSince = Stopwatch.GetTimestamp();
        ScheduleIdleCheck(_request.IdleTimeout);
    }

    private void ScheduleIdleCheck(TimeSpan remaining) =>
        _idleTimer.Change(remaining > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : remaining, Timeout.InfiniteTimeSpan);

    private void CheckIdle()
    {
        lock (_gate)
        {
            if (_active is not null || _closing)
                return;
            var remaining = _request.IdleTimeout - Stopwatch.GetElapsedTime(_idleSince);
            if (remaining <= TimeSpan.Zero)
                Close("idle-timeout");
            else
                ScheduleIdleCheck(remaining);
        }
    }

    private void Close(string reason)
    {
        if (_closing)
            return;
        _closing = true;
        _idleTimer.Dispose();
        DropWaiting(reason);
        if (_child is { } child)
        {
            child.DropReason = reason;
            StopChild(child, RunStopReason.Cancelled, reason);
        }
        else
            FinishClose();
    }

    private void FinishClose()
    {
        try { _ownedContext?.Dispose(); }
        finally
        {
            _events.Writer.TryComplete();
            _closed.TrySetResult();
        }
    }

    private CliRunRequest MakeRequest(string id, CliTurnInput input,
        IReadOnlyList<AttachmentReference>? attachments = null) => new()
    {
        RunId = id,
        Prompt = input.Prompt,
        Attachments = attachments,
        WorkingDirectory = _request.WorkingDirectory,
        AdditionalWorkingDirectories = input.AdditionalWorkingDirectories,
        Model = _request.Model,
        ThinkingLevel = input.ThinkingLevel,
        PermissionMode = input.PermissionMode,
        ContextMode = input.ContextMode,
        CleanContextLease = input.CleanContextLease,
        ExtraEnvironment = input.ExtraEnvironment,
        Tuning = input.Tuning,
        LaunchExtensions = input.LaunchExtensions,
    };

    private static CliTurnInput SnapshotOptions(CliTurnInput input) => input with
    {
        Prompt = "",
        Attachments = null,
        AdditionalWorkingDirectories = input.AdditionalWorkingDirectories?.ToArray(),
        ExtraEnvironment = input.ExtraEnvironment?.ToDictionary(),
        Tuning = input.Tuning?.ToDictionary(),
        LaunchExtensions = input.LaunchExtensions?.ToArray(),
    };

    private static bool SameOptions(CliTurnInput left, CliTurnInput right) =>
        (left with { AdditionalWorkingDirectories = null, ExtraEnvironment = null, Tuning = null, LaunchExtensions = null })
            == (right with { AdditionalWorkingDirectories = null, ExtraEnvironment = null, Tuning = null, LaunchExtensions = null })
        && (left.AdditionalWorkingDirectories ?? []).SequenceEqual(right.AdditionalWorkingDirectories ?? [])
        && (left.LaunchExtensions ?? []).SequenceEqual(right.LaunchExtensions ?? [])
        && SameDictionary(left.ExtraEnvironment, right.ExtraEnvironment)
        && SameDictionary(left.Tuning, right.Tuning);

    private static bool SameDictionary(IReadOnlyDictionary<string, string>? left, IReadOnlyDictionary<string, string>? right) =>
        (left?.Count ?? 0) == (right?.Count ?? 0)
        && (left is null || left.All(pair => right is not null && right.TryGetValue(pair.Key, out var value) && value == pair.Value));

    private static string NewId() => Guid.NewGuid().ToString("N");
    private static string NewUuid() => Guid.NewGuid().ToString("D");

    private sealed class Child
    {
        public CancellationTokenSource Lifetime { get; } = new();
        public Channel<string> Input { get; } = Channel.CreateUnbounded<string>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        public Dictionary<string, Pending> Sent { get; } = new(StringComparer.Ordinal);
        public CliRunEvent.RunStarted? Started { get; set; }
        public CliCleanContextLease? Context { get; set; }
        public PendingInterrupt? Interrupt { get; set; }
        public bool Receipts { get; set; }
        public bool CancelQueued { get; set; }
        public bool Stopping { get; set; }
        public bool WriteFailed { get; set; }
        public volatile RunStopReason StopReason;
        public string? DropReason { get; set; }
    }

    private sealed class Turn(string id, Pending? input = null)
    {
        public string Id { get; } = id;
        public Pending? Input { get; } = input;
        public long Started { get; } = Stopwatch.GetTimestamp();
        public TaskCompletionSource<CliRunEvent.RunEnded> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenRegistration Cancellation { get; set; }
    }

    private sealed record Pending(string Uuid, string Id, string Text, string Prompt);
    private sealed record TurnResult(string? Failure, int? QueuedCount, HashSet<string>? DeliveredUuids);
    private sealed record InterruptReceipt(HashSet<string>? Survivors);
    private sealed record PendingInterrupt(string Id, RunStopReason Reason, string? DropReason, bool ExpectReceipt)
    {
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public InterruptReceipt? Receipt { get; set; }
        public TurnResult? Result { get; set; }
        public List<(JsonElement Frame, string Line)> DeferredFrames { get; } = [];
    }
}

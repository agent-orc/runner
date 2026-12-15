using System.Diagnostics;
using System.Threading.Channels;
using CodingAgentRunner.Events;
using CodingAgentRunner.Model;

namespace CodingAgentRunner.Sessions;

internal abstract class CliSessionBase : ICliSession
{
    private readonly object _gate = new();
    private readonly Queue<CliFollowUp> _queue = new();
    private readonly Channel<CliRunEvent> _events = Channel.CreateUnbounded<CliRunEvent>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly TaskCompletionSource _closedCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Timer _idleTimer;
    private readonly TimeSpan _idleTimeout;
    private long _idleSince;
    private string? _closeReason;
    private Turn? _active;
    private CliTurnInput _turnOptions = new("");

    protected CliSessionBase(CliSessionCapabilities capabilities, TimeSpan idleTimeout)
    {
        Capabilities = capabilities;
        _idleTimeout = idleTimeout;
        _idleTimer = new Timer(_ => CheckIdle());
    }

    public string SessionId { get; } = Guid.NewGuid().ToString("N");
    public CliSessionCapabilities Capabilities { get; }
    public IAsyncEnumerable<CliRunEvent> Events => _events.Reader.ReadAllAsync();

    // Arm after the transport has initialized, since an idle close releases it.
    protected void StartIdleTimer()
    {
        lock (_gate)
            ArmIdleTimer();
    }

    public Task<CliTurnHandle> StartTurnAsync(CliTurnInput input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Prompt);
        lock (_gate)
        {
            ValidateOpen(ct);
            if (_active is not null)
                throw new InvalidOperationException("A turn is already active. Send a follow-up to add input.");

            _turnOptions = input with { Prompt = "", Attachments = null };
            var turn = StartTurn(input, [], ct);
            return Task.FromResult(new CliTurnHandle(turn.Id, turn.Completion.Task));
        }
    }

    public Task<FollowUpReceipt> SendFollowUpAsync(CliFollowUp followUp, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(followUp);
        ArgumentException.ThrowIfNullOrWhiteSpace(followUp.Id);
        ArgumentNullException.ThrowIfNull(followUp.Text);
        if (!Enum.IsDefined(followUp.Mode))
            throw new ArgumentOutOfRangeException(nameof(followUp), "Invalid follow-up mode.");
        followUp = followUp with { Attachments = followUp.Attachments?.ToArray() };

        lock (_gate)
        {
            ValidateOpen(ct);
            var active = _active;
            string? reason = null;
            var delivery = active is null ? FollowUpDelivery.NewTurn : FollowUpDelivery.Queued;
            if (followUp.Mode == FollowUpMode.Steer)
            {
                if (active is not null && Capabilities.Steer && !active.Token.IsCancellationRequested
                    && TryEnqueueSteer(active.Id, followUp))
                {
                    active.UnconfirmedSteers.Add(followUp);
                    Accept(followUp, FollowUpDelivery.Steered);
                    return Task.FromResult(new FollowUpReceipt(followUp.Id, FollowUpDelivery.Steered, null));
                }

                delivery = FollowUpDelivery.Queued;
                reason = active is null || active.Token.IsCancellationRequested || Capabilities.Steer
                    ? "no-active-turn" : "steer-unsupported";
            }
            else if (followUp.Mode == FollowUpMode.Interrupt && active is not null && !Capabilities.Interrupt)
            {
                throw new NotSupportedException("This session cannot interrupt its active turn.");
            }

            _queue.Enqueue(followUp);
            Accept(followUp, delivery);
            if (active is null)
                DrainQueue();
            else if (followUp.Mode == FollowUpMode.Interrupt)
                active.Stop(RunStopReason.FollowupPause);
            return Task.FromResult(new FollowUpReceipt(followUp.Id, delivery, reason));
        }
    }

    public async Task InterruptAsync(CliInterruptOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        Task? completion;
        lock (_gate)
        {
            ValidateOpen(ct);
            if (_active is not null && !Capabilities.Interrupt)
                throw new NotSupportedException("This session cannot interrupt its active turn.");

            if (options.DropQueued)
                DropQueue(options.Reason ?? "interrupted");
            _active?.Stop(RunStopReason.UserStop);
            completion = _active?.Completion.Task;
        }
        if (completion is not null)
            await completion.WaitAsync(ct).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
            Close("session-closed");
        return new ValueTask(_closedCompletion.Task);
    }

    // The transport can enqueue a steer for its writer without blocking or calling back
    // inline. Call AcknowledgeSteer when the CLI confirms delivery.
    protected virtual bool TryEnqueueSteer(string turnId, CliFollowUp followUp) => false;

    protected void AcknowledgeSteer(string turnId, string followUpId)
    {
        lock (_gate)
        {
            if (_active is not { } turn || turn.Id != turnId)
                return;
            var index = turn.UnconfirmedSteers.FindIndex(followUp => followUp.Id == followUpId);
            if (index < 0)
                return;
            turn.UnconfirmedSteers.RemoveAt(index);
            Deliver(followUpId, turnId);
        }
    }

    protected abstract Task<CliRunEvent.RunEnded> RunTurnAsync(
        string turnId, CliTurnInput input, Action<CliRunEvent> publish,
        Func<RunStopReason> stopReason, CancellationToken ct);

    protected abstract ValueTask ReleaseAsync();

    private void ValidateOpen(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_closeReason is not null, this);
    }

    private Turn StartTurn(CliTurnInput input, IReadOnlyList<CliFollowUp> batch, CancellationToken ct)
    {
        var turn = new Turn(ct, batch);
        _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _active = turn;
        _ = Task.Run(() => ExecuteTurnAsync(turn, input));
        return turn;
    }

    private void DrainQueue()
    {
        var batch = _queue.ToArray();
        _queue.Clear();
        var input = _turnOptions with
        {
            Prompt = string.Join("\n\n---\n\n", batch.Select(followUp => followUp.Text)),
            Attachments = batch.SelectMany(followUp => followUp.Attachments ?? []).ToArray(),
        };
        StartTurn(input, batch, CancellationToken.None);
    }

    private async Task ExecuteTurnAsync(Turn turn, CliTurnInput input)
    {
        CliRunEvent.RunEnded end;
        try
        {
            turn.Token.ThrowIfCancellationRequested();
            end = await RunTurnAsync(turn.Id, input, evt => Observe(turn, evt),
                () => turn.StopReason, turn.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (turn.Token.IsCancellationRequested)
        {
            end = new CliRunEvent.RunEnded(RunOutcome.Stopped, turn.StopReason.ToString(), null, 0)
                { RunId = turn.Id };
        }
        catch (Exception ex)
        {
            end = new CliRunEvent.RunEnded(RunOutcome.Failed, ex.Message, null, 0) { RunId = turn.Id };
        }

        Task? stop;
        lock (_gate)
        {
            stop = turn.StopTask;
            // Keep the terminal and queue transition together so a new caller cannot
            // claim an idle turn ahead of an already accepted message.
            _events.Writer.TryWrite(end);
            var reason = _closeReason ?? (end.Outcome switch
            {
                RunOutcome.Failed => turn.ProcessStarted ? "process-exited" : "turn-start-failed",
                RunOutcome.Stopped => end.Reason == nameof(RunStopReason.Cancelled) ? "cancelled" : "interrupted",
                _ => "process-exited",
            });
            foreach (var followUp in turn.UnconfirmedBatch.Concat(turn.UnconfirmedSteers))
                Drop(followUp, reason);
            if (end.Outcome == RunOutcome.Failed
                || end is { Outcome: RunOutcome.Stopped, Reason: nameof(RunStopReason.Cancelled) })
                DropQueue(reason);

            _active = null;
            if (_closeReason is not null)
                _ = Task.Run(FinishCloseAsync);
            else if (_queue.Count != 0)
                DrainQueue();
            else
                ArmIdleTimer();
            turn.Completion.TrySetResult(end);
        }
        if (stop is not null)
            await stop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        turn.Dispose();
    }

    private void Observe(Turn turn, CliRunEvent evt)
    {
        lock (_gate)
        {
            if (_active != turn)
                return;

            _events.Writer.TryWrite(evt);
            if (evt is CliRunEvent.RunStarted)
                turn.ProcessStarted = true;
            if (evt is CliRunEvent.TurnStarted or CliRunEvent.OutputDelta or CliRunEvent.ToolStarted
                or CliRunEvent.TurnCompleted)
            {
                foreach (var followUp in turn.UnconfirmedBatch)
                    Deliver(followUp.Id, turn.Id);
                turn.UnconfirmedBatch = [];
            }
        }
    }

    private void Accept(CliFollowUp followUp, FollowUpDelivery delivery) =>
        _events.Writer.TryWrite(new CliRunEvent.FollowUpAccepted(followUp.Id, delivery)
            { RunId = _active?.Id ?? "" });

    private void Deliver(string followUpId, string turnId) =>
        _events.Writer.TryWrite(new CliRunEvent.FollowUpDelivered(followUpId, turnId) { RunId = turnId });

    private void Drop(CliFollowUp followUp, string reason) =>
        _events.Writer.TryWrite(new CliRunEvent.FollowUpDropped(followUp.Id, followUp.Text, reason)
            { RunId = _active?.Id ?? "" });

    private void DropQueue(string reason)
    {
        while (_queue.TryDequeue(out var followUp))
            Drop(followUp, reason);
    }

    private void ArmIdleTimer()
    {
        _idleSince = Stopwatch.GetTimestamp();
        ScheduleIdleCheck(_idleTimeout);
    }

    private void ScheduleIdleCheck(TimeSpan remaining)
    {
        // Timer's maximum due time is about 49 days.
        _idleTimer.Change(TimeSpan.FromMilliseconds(Math.Clamp(remaining.TotalMilliseconds, 1, uint.MaxValue - 1)),
            Timeout.InfiniteTimeSpan);
    }

    private void CheckIdle()
    {
        lock (_gate)
        {
            if (_active is not null || _closeReason is not null)
                return;

            var remaining = _idleTimeout - Stopwatch.GetElapsedTime(_idleSince);
            if (remaining > TimeSpan.Zero)
                ScheduleIdleCheck(remaining);
            else
                Close("idle-timeout");
        }
    }

    private void Close(string reason)
    {
        if (_closeReason is not null)
            return;

        _closeReason = reason;
        _idleTimer.Dispose();
        DropQueue(reason);
        if (_active is { } turn)
            turn.Stop(RunStopReason.UserStop);
        else
            _ = Task.Run(FinishCloseAsync);
    }

    private async Task FinishCloseAsync()
    {
        try
        {
            await ReleaseAsync().ConfigureAwait(false);
            _events.Writer.TryComplete();
            _closedCompletion.TrySetResult();
        }
        catch (Exception ex)
        {
            _events.Writer.TryComplete(ex);
            _closedCompletion.TrySetException(ex);
        }
    }

    private sealed class Turn(CancellationToken ct, IReadOnlyList<CliFollowUp> batch) : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        private volatile RunStopReason _stopReason = RunStopReason.Cancelled;

        public string Id { get; } = Guid.NewGuid().ToString("N");
        public TaskCompletionSource<CliRunEvent.RunEnded> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token => _cancellation.Token;
        public RunStopReason StopReason => _stopReason;
        public Task? StopTask { get; private set; }
        public bool ProcessStarted { get; set; }
        public IReadOnlyList<CliFollowUp> UnconfirmedBatch { get; set; } = batch;
        public List<CliFollowUp> UnconfirmedSteers { get; } = [];

        public void Stop(RunStopReason reason)
        {
            if (_cancellation.IsCancellationRequested)
                return;
            _stopReason = reason;
            StopTask = _cancellation.CancelAsync();
        }

        public void Dispose() => _cancellation.Dispose();
    }
}

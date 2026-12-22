using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgentRunner.Attachments;
using CodingAgentRunner.Events;
using CodingAgentRunner.Model;
using CodingAgentRunner.Sessions;
using Json.Schema;

namespace CodingAgentRunner.Tests.Sessions;

public sealed class CodexCliSessionTests
{
    [Theory]
    [InlineData("0.98.0", false)]
    [InlineData("0.99.0-alpha.1", false)]
    [InlineData("0.99.0", true)]
    [InlineData("0.99.0+local-build", true)]
    [InlineData("0.99.0-rc.1+local-build", false)]
    [InlineData("0.166.0", true)]
    [InlineData(null, false)]
    public void AppServerRequiresTheMinimumVersion(string? version, bool supported) =>
        Assert.Equal(supported, CodexCliSession.SupportsAppServer(version));

    [Theory]
    [InlineData("completed", RunOutcome.Completed)]
    [InlineData("interrupted", RunOutcome.Stopped)]
    [InlineData("failed", RunOutcome.Failed)]
    [InlineData("inProgress", null)]
    [InlineData(null, null)]
    public void OnlyTerminalProviderStatusesEndTheTurn(string? status, RunOutcome? outcome) =>
        Assert.Equal(outcome, CodexAppServerTurn.TerminalOutcome(status));

    [Theory]
    [InlineData("opaque-thread", "opaque-thread", true)]
    [InlineData("opaque-thread", "Opaque-thread", false)]
    [InlineData("00000000-0000-4000-8000-0000000000AB", "00000000-0000-4000-8000-0000000000ab", true)]
    [InlineData("00000000-0000-4000-8000-000000000032", "00000000-0000-4000-8000-000000000033", false)]
    public void ResumeRequiresTheSameThreadIdentity(string requested, string opened, bool match) =>
        Assert.Equal(match, CodexCliSession.MatchesThreadId(requested, opened));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordedSteerTargetsTheRunningTurnAndConfirmsDeliveryEvenWithALateReply(bool lateReply)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var cli = new SessionTestProcess();
        await using var session = await cli.OpenAsync(ct);
        Assert.Equal(new CliSessionCapabilities(true, SteerPoint.ModelCall, false, true, true), session.Capabilities);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("steer.recorded", cli.Root);
        var steerIndex = transcript.Index("in", "turn/steer");
        if (lateReply)
            transcript.MoveReplyToEnd(steerIndex + 1);
        var turn = await session.StartTurnAsync(new CliTurnInput(transcript.Input("turn/start")), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, steerIndex, ct);
        var tool = await events.ThroughAsync<CliRunEvent.ToolStarted>();
        Assert.Equal("command_execution", tool.ToolName);
        Assert.Contains("sleep 5", tool.Argument);

        var receipt = session.SendFollowUpAsync(new("live-input", transcript.Input("turn/steer"), FollowUpMode.Steer), ct);
        await transcript.PlayAsync(child, steerIndex, transcript.Count, ct);
        Assert.Equal(new FollowUpReceipt("live-input", FollowUpDelivery.Steered, null), await receipt.WaitAsync(ct));
        Assert.Equal(RunOutcome.Completed, (await turn.Completion.WaitAsync(ct)).Outcome);
        await events.ThroughAsync<CliRunEvent.RunEnded>();

        var delivered = Assert.Single(events.Seen.OfType<CliRunEvent.FollowUpDelivered>());
        Assert.Equal(turn.TurnId, delivered.TurnId);
        Assert.Contains("CARSTEER", string.Concat(events.Seen.OfType<CliRunEvent.OutputDelta>().Select(delta => delta.Text)));
        Assert.Single(events.Seen.OfType<CliRunEvent.TurnStarted>());
        var completed = Assert.Single(events.Seen.OfType<CliRunEvent.TurnCompleted>());
        // Three model requests in this turn; the summary is their sum, not the last one.
        Assert.Equal("input=41510 cached=39484 output=85 reasoning=0 cache_write=0", completed.UsageSummary);
        Assert.True(events.Seen.IndexOf(delivered) < events.Seen.IndexOf(completed));
        Assert.False(cli.Launches.Reader.TryRead(out _));
    }

    [Fact]
    public void TurnUsageIsTheSumOfItsModelRequests()
    {
        // CAR-48: each tokenUsage/updated overwrote the turn usage with `last` (one request).
        CliRunEvent.TurnCompleted? completed = null;
        var turn = new CodexAppServerTurn("run", "thread", e => completed ??= e as CliRunEvent.TurnCompleted, CancellationToken.None);
        turn.AcknowledgeStart("turn");

        // The thread already used 1000/900/10 in an earlier turn; then three requests.
        Update(total: (1000 + 100, 900 + 80, 10 + 5, 1), last: (100, 80, 5, 1));
        Update(total: (1000 + 300, 900 + 250, 10 + 12, 3), last: (200, 170, 7, 2));
        Update(total: (1000 + 600, 900 + 520, 10 + 20, 3), last: (300, 270, 8, 0));
        turn.Read("turn/completed", Json("""{"threadId":"thread","turn":{"id":"turn","status":"completed"}}"""));

        Assert.Equal("input=600 cached=520 output=20 reasoning=0 cache_write=3", completed!.UsageSummary);

        void Update((int In, int Cached, int Out, int Write) total, (int In, int Cached, int Out, int Write) last) =>
            turn.Read("thread/tokenUsage/updated", Json($$$"""
                {"threadId":"thread","turnId":"turn","tokenUsage":{
                  "total":{"inputTokens":{{{total.In}}},"cachedInputTokens":{{{total.Cached}}},"outputTokens":{{{total.Out}}},"reasoningOutputTokens":0,"cacheWriteInputTokens":{{{total.Write}}}},
                  "last":{"inputTokens":{{{last.In}}},"cachedInputTokens":{{{last.Cached}}},"outputTokens":{{{last.Out}}},"reasoningOutputTokens":0,"cacheWriteInputTokens":{{{last.Write}}} } } }
                """));
    }

    [Fact]
    public void TurnUsageWithoutARunningTotalAddsUpEachRequest()
    {
        CliRunEvent.TurnCompleted? completed = null;
        var turn = new CodexAppServerTurn("run", "thread", e => completed ??= e as CliRunEvent.TurnCompleted, CancellationToken.None);
        turn.AcknowledgeStart("turn");

        foreach (var n in new[] { 10, 20, 30 })
            turn.Read("thread/tokenUsage/updated", Json($$$"""
                {"threadId":"thread","turnId":"turn","tokenUsage":{"last":{"inputTokens":{{{n}}},"outputTokens":1 } } }
                """));
        turn.Read("turn/completed", Json("""{"threadId":"thread","turn":{"id":"turn","status":"completed"}}"""));

        Assert.Equal("input=60 cached=0 output=3 reasoning=0 cache_write=0", completed!.UsageSummary);
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public async Task QueueDrainsInOrderOnTheSameProcessAndThread()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var cli = new SessionTestProcess();
        await using var session = await cli.OpenAsync(ct, model: " gpt-6.1-terra ");
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("queue.synthetic", cli.Root);
        var turn = await session.StartTurnAsync(new CliTurnInput("first")
        {
            PermissionMode = CliPermissionModes.WorkspaceWrite,
            ThinkingLevel = "low",
            Tuning = new Dictionary<string, string> { ["approval_policy"] = "\"on-request\"" },
        }, ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        Assert.Equal(new[] { "app-server", "-c", "sandbox_mode=\"workspace-write\"", "-c", "approval_policy=\"never\"",
            "-c", "model=\"gpt-6.1-terra\"", "-c", "model_reasoning_effort=\"low\"", "-c", "approval_policy=\"on-request\"" }, child.Arguments);
        var end = transcript.Index("out", "turn/completed");
        await transcript.PlayAsync(child, 0, end, ct);
        await events.ThroughAsync<CliRunEvent.TurnStarted>();
        Assert.Equal(FollowUpDelivery.Queued, (await session.SendFollowUpAsync(new("2", "second", FollowUpMode.Queue), ct)).DeliveredAs);
        Assert.Equal(FollowUpDelivery.Queued, (await session.SendFollowUpAsync(new("3", "third", FollowUpMode.Queue), ct)).DeliveredAs);
        await transcript.PlayAsync(child, end, transcript.Count, ct);

        Assert.Equal(turn.TurnId, (await events.ThroughAsync<CliRunEvent.RunEnded>()).RunId);
        var next = await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.Equal(RunOutcome.Completed, next.Outcome);
        Assert.NotEqual(turn.TurnId, next.RunId);
        Assert.Equal(new[] { ("2", next.RunId), ("3", next.RunId) }, events.Seen.OfType<CliRunEvent.FollowUpDelivered>().Select(e => (e.Id, e.TurnId)));
        Assert.Equal("Queued input received.", Assert.Single(events.Seen.OfType<CliRunEvent.OutputDelta>()).Text);
        Assert.Single(events.Seen.OfType<CliRunEvent.RunStarted>().Select(e => e.ProcessId).Distinct());
        Assert.False(cli.Launches.Reader.TryRead(out _));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.StartTurnAsync(new CliTurnInput("change")
            { PermissionMode = CliPermissionModes.ReadOnly }, ct));
    }

    [Fact]
    public async Task SteerLosingCompletionRaceFallsBackInSubmissionOrder()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var cli = new SessionTestProcess();
        await using var session = await cli.OpenAsync(ct);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("steer-after-end.synthetic", cli.Root);
        var steerIndex = transcript.Index("in", "turn/steer");
        await session.StartTurnAsync(new CliTurnInput("first"), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, steerIndex, ct);
        await events.ThroughAsync<CliRunEvent.TurnStarted>();

        var racing = session.SendFollowUpAsync(new("racing", "racing", FollowUpMode.Steer), ct);
        await session.SendFollowUpAsync(new("queued", "queued", FollowUpMode.Queue), ct);
        await transcript.PlayAsync(child, steerIndex, steerIndex + 2, ct);
        // Wait until the server completion notification has been read, while
        // the steer reply is still outstanding. TurnCompleted now waits for it.
        await child.WriteAsync("""{"id":"barrier","method":"test/barrier","params":{}}""", ct);
        var barrier = JsonNode.Parse((await child.ReadAsync(ct))!)!;
        Assert.Equal("barrier", barrier["id"]!.GetValue<string>());
        Assert.Equal(-32601, barrier["error"]!["code"]!.GetValue<int>());
        var late = await session.SendFollowUpAsync(new("late", "late", FollowUpMode.Steer), ct);
        Assert.Equal(new FollowUpReceipt("late", FollowUpDelivery.Queued, "no-active-turn"), late);
        await transcript.PlayAsync(child, steerIndex + 2, transcript.Count, ct);

        Assert.Equal(new FollowUpReceipt("racing", FollowUpDelivery.Queued, "no-active-turn"), await racing.WaitAsync(ct));
        await events.ThroughAsync<CliRunEvent.TurnCompleted>();
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        var next = await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.Equal(new[] { "racing", "queued", "late" }, events.Seen.OfType<CliRunEvent.FollowUpDelivered>().Select(e => e.Id));
        Assert.All(events.Seen.OfType<CliRunEvent.FollowUpDelivered>(), e => Assert.Equal(next.RunId, e.TurnId));
        Assert.Empty(events.Seen.OfType<CliRunEvent.FollowUpDropped>());
    }

    [Fact]
    public async Task RejectedSteerJoinsNextTurnAfterAFailedProviderTurn()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var cli = new SessionTestProcess();
        await using var session = await cli.OpenAsync(ct);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("steer-rejected.synthetic", cli.Root);
        var steerIndex = transcript.Index("in", "turn/steer");
        var turn = await session.StartTurnAsync(new CliTurnInput("first"), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, steerIndex, ct);
        await events.ThroughAsync<CliRunEvent.TurnStarted>();

        var receipt = session.SendFollowUpAsync(new("retry", "try again", FollowUpMode.Steer), ct);
        await transcript.PlayAsync(child, steerIndex, steerIndex + 2, ct);
        Assert.Equal(new FollowUpReceipt("retry", FollowUpDelivery.Queued, "steer-rejected"), await receipt.WaitAsync(ct));
        await transcript.PlayAsync(child, steerIndex + 2, transcript.Count, ct);

        Assert.Equal("Model request failed.", (await turn.Completion.WaitAsync(ct)).Reason);
        Assert.Equal("codex.turn.retry", (await events.ThroughAsync<CliRunEvent.Diagnostic>()).Code);
        Assert.Equal("Model request failed.", (await events.ThroughAsync<CliRunEvent.TurnFailed>()).Reason);
        var delivered = await events.ThroughAsync<CliRunEvent.FollowUpDelivered>();
        Assert.Equal("retry", delivered.Id);
        Assert.NotEqual(turn.TurnId, delivered.TurnId);
        Assert.Single(events.Seen.OfType<CliRunEvent.TurnFailed>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptWaitsForCompletionAndKeepsTheAppServer(bool dropQueued)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var cli = new SessionTestProcess();
        await using var session = await cli.OpenAsync(ct);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("interrupt.synthetic", cli.Root);
        var interruptIndex = transcript.Index("in", "turn/interrupt");
        var turn = await session.StartTurnAsync(new CliTurnInput("first"), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, interruptIndex, ct);
        await events.ThroughAsync<CliRunEvent.TurnStarted>();

        await session.SendFollowUpAsync(new("waiting", dropQueued ? "drop me" : "next", FollowUpMode.Queue), ct);
        var stop = session.InterruptAsync(new(DropQueued: dropQueued, Reason: "cleared"), ct);
        await transcript.PlayAsync(child, interruptIndex, interruptIndex + 1, ct);
        Assert.False(stop.IsCompleted);
        await transcript.PlayAsync(child, interruptIndex + 1, interruptIndex + 3, ct);
        await stop.WaitAsync(ct);
        Assert.Equal((RunOutcome.Stopped, "UserStop"), ((await turn.Completion).Outcome, (await turn.Completion).Reason));
        if (dropQueued)
        {
            var dropped = await events.ThroughAsync<CliRunEvent.FollowUpDropped>();
            Assert.Equal(("waiting", "drop me", "cleared"), (dropped.Id, dropped.Text, dropped.Reason));
            await session.StartTurnAsync(new CliTurnInput("next"), ct);
        }
        await transcript.PlayAsync(child, interruptIndex + 3, transcript.Count, ct);
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.Equal(RunOutcome.Completed, (await events.ThroughAsync<CliRunEvent.RunEnded>()).Outcome);
        Assert.Single(events.Seen.OfType<CliRunEvent.RunStarted>().Select(e => e.ProcessId).Distinct());
        Assert.False(cli.Launches.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrashDropsAnUnconfirmedSteerAndTheNextExplicitTurnResumesTheSameThread(bool leaseAtOpen)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var cli = new SessionTestProcess();
        File.WriteAllText(Path.Combine(cli.Root, "auth.json"), "{}");
        using var lease = new CliRunner().Codex.AcquireCleanContext(cli.Root);
        await using var session = await cli.OpenAsync(ct, lease: leaseAtOpen ? lease : null);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("resume-after-exit.synthetic", cli.Root);
        var restart = transcript.Index("in", "initialize", start: 1);
        var first = await session.StartTurnAsync(new CliTurnInput("first")
        {
            CleanContextLease = leaseAtOpen ? null : lease,
        }, ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        Assert.Equal(lease.TempHome, child.CodexHome);
        await transcript.PlayAsync(child, 0, restart, ct);
        var thread = await events.ThroughAsync<CliRunEvent.SessionStarted>();
        await events.ThroughAsync<CliRunEvent.TurnStarted>();
        var sending = session.SendFollowUpAsync(new("uncertain", "save this text", FollowUpMode.Steer), ct);
        Transcript.AssertClientRequest(await child.ReadAsync(ct), "turn/steer");
        child.Exit();
        Assert.Equal(FollowUpDelivery.Dropped, (await sending.WaitAsync(ct)).DeliveredAs);
        Assert.Equal("save this text", (await events.ThroughAsync<CliRunEvent.FollowUpDropped>()).Text);
        Assert.Equal(RunOutcome.Failed, (await first.Completion.WaitAsync(ct)).Outcome);

        var otherHome = Directory.CreateDirectory(Path.Combine(cli.Root, "other")).FullName;
        File.WriteAllText(Path.Combine(otherHome, "auth.json"), "{}");
        using var otherLease = new CliRunner().Codex.AcquireCleanContext(otherHome);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.StartTurnAsync(new CliTurnInput("wrong home") { CleanContextLease = otherLease }, ct));

        var next = await session.StartTurnAsync(new CliTurnInput("next"), ct);
        using var replacement = await cli.Launches.Reader.ReadAsync(ct);
        Assert.Equal(lease.TempHome, replacement.CodexHome);
        await transcript.PlayAsync(replacement, restart, transcript.Count, ct);
        Assert.Equal(RunOutcome.Completed, (await next.Completion.WaitAsync(ct)).Outcome);
        Assert.Equal(thread.SessionId, (await events.ThroughAsync<CliRunEvent.SessionStarted>()).SessionId);
        Assert.Equal(2, events.Seen.OfType<CliRunEvent.RunStarted>().Select(e => e.ProcessId).Distinct().Count());
        await session.DisposeAsync();
        Assert.False(lease.IsDisposed);
    }

    [Fact]
    public async Task ANewSessionResumesTheExposedThreadIdAfterIdleClose()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var cli = new SessionTestProcess();
        await using var original = await cli.OpenAsync(ct, idle: TimeSpan.FromSeconds(2));
        await using var events = new SessionEvents(original, ct);
        var first = new Transcript("queue.synthetic", cli.Root);
        await original.StartTurnAsync(new CliTurnInput("first"), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await first.PlayAsync(child, 0, first.Index("out", "turn/completed") + 1, ct);
        var threadId = (await events.ThroughAsync<CliRunEvent.SessionStarted>()).SessionId;
        await events.DrainAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await original.StartTurnAsync(new("closed"), ct));

        await using var resumed = await cli.OpenAsync(ct, resume: threadId);
        var turn = await resumed.StartTurnAsync(new CliTurnInput("next"), ct);
        using var replacement = await cli.Launches.Reader.ReadAsync(ct);
        var transcript = new Transcript("resume-after-exit.synthetic", cli.Root);
        await transcript.PlayAsync(replacement, transcript.Index("in", "initialize", start: 1), transcript.Count, ct);
        Assert.Equal(RunOutcome.Completed, (await turn.Completion.WaitAsync(ct)).Outcome);
    }

    [Fact]
    public async Task FailedLaunchValidationLetsTheCallerCorrectTheOptionsBeforeStartingAThread()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var cli = new SessionTestProcess();
        await using var session = await cli.OpenAsync(ct);
        var invalid = await session.StartTurnAsync(new CliTurnInput("invalid")
        {
            Tuning = new Dictionary<string, string> { [""] = "true" },
        }, ct);
        Assert.Equal("Tuning keys cannot be empty.", (await invalid.Completion.WaitAsync(ct)).Reason);
        Assert.False(cli.Launches.Reader.TryRead(out _));

        var corrected = await session.StartTurnAsync(new CliTurnInput("first"), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        var transcript = new Transcript("queue.synthetic", cli.Root);
        await transcript.PlayAsync(child, 0, transcript.Index("out", "turn/completed") + 1, ct);
        Assert.Equal(RunOutcome.Completed, (await corrected.Completion.WaitAsync(ct)).Outcome);
    }

    [Fact]
    public async Task AttachmentSteerCancelsResolutionBeforeTheQueueRetriesIt()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var resolver = new InterruptedAttachmentResolver(ct);
        using var cli = new SessionTestProcess(resolver);
        await using var session = await cli.OpenAsync(ct);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("queue.synthetic", cli.Root);
        var end = transcript.Index("out", "turn/completed");
        var first = await session.StartTurnAsync(new CliTurnInput("first"), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, end, ct);
        await events.ThroughAsync<CliRunEvent.TurnStarted>();

        var receipt = session.SendFollowUpAsync(new("attachment", "see this file", FollowUpMode.Steer,
            [new AttachmentReference("file")]), ct);
        await resolver.FirstStarted.Task.WaitAsync(ct);
        await transcript.PlayAsync(child, end, end + 1, ct);
        await resolver.CancellationObserved.Task.WaitAsync(ct);
        Assert.False(receipt.IsCompleted);
        Assert.False(resolver.RetriedAfterExit.Task.IsCompleted);
        resolver.AllowFirstExit.SetResult();

        Assert.Equal(new FollowUpReceipt("attachment", FollowUpDelivery.Queued, "no-active-turn"), await receipt.WaitAsync(ct));
        Assert.True(await resolver.RetriedAfterExit.Task.WaitAsync(ct));
        Assert.Equal(RunOutcome.Completed, (await first.Completion.WaitAsync(ct)).Outcome);
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        var next = await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.Equal(RunOutcome.Failed, next.Outcome);
        Assert.Contains("Attachment 'file' could not be resolved", next.Reason);
        Assert.Equal("see this file", (await events.ThroughAsync<CliRunEvent.FollowUpDropped>()).Text);
    }

    [Fact]
    public async Task InvalidCompletionDoesNotDrainTheQueueAndTheNextTurnResumes()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var cli = new SessionTestProcess();
        await using var session = await cli.OpenAsync(ct);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("queue.synthetic", cli.Root);
        var end = transcript.Index("out", "turn/completed");
        transcript.SetFirstCompletionStatus("inProgress");
        var first = await session.StartTurnAsync(new CliTurnInput("first"), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, end, ct);
        await events.ThroughAsync<CliRunEvent.TurnStarted>();
        await session.SendFollowUpAsync(new("waiting", "save this input", FollowUpMode.Queue), ct);
        await transcript.PlayAsync(child, end, end + 1, ct);

        var failed = await first.Completion.WaitAsync(ct);
        Assert.Equal(RunOutcome.Failed, failed.Outcome);
        Assert.Contains("non-terminal status", failed.Reason);
        Assert.Equal("save this input", (await events.ThroughAsync<CliRunEvent.FollowUpDropped>()).Text);
        Assert.Empty(events.Seen.OfType<CliRunEvent.TurnCompleted>());

        var resumed = new Transcript("resume-after-exit.synthetic", cli.Root);
        var next = await session.StartTurnAsync(new CliTurnInput("next"), ct);
        using var replacement = await cli.Launches.Reader.ReadAsync(ct);
        await resumed.PlayAsync(replacement, resumed.Index("in", "initialize", start: 1), resumed.Count, ct);
        Assert.Equal(RunOutcome.Completed, (await next.Completion.WaitAsync(ct)).Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WrongResumeThreadFailsBeforeDeliveryAndRetainsTheRequestedThreadForRetry(bool useLease)
    {
        const string requested = "00000000-0000-4000-8000-000000000032";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var cli = new SessionTestProcess();
        File.WriteAllText(Path.Combine(cli.Root, "auth.json"), "{}");
        using var lease = useLease ? new CliRunner().Codex.AcquireCleanContext(cli.Root) : null;
        await using var session = await cli.OpenAsync(ct, resume: requested);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("resume-after-exit.synthetic", cli.Root);
        var restart = transcript.Index("in", "initialize", start: 1);
        var resume = transcript.Index("in", "thread/resume");
        transcript.SetResumedThreadId("00000000-0000-4000-8000-000000000033");
        var first = await session.StartTurnAsync(new CliTurnInput("next") { CleanContextLease = lease }, ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, restart, resume + 2, ct);

        var failed = await first.Completion.WaitAsync(ct);
        Assert.Equal(RunOutcome.Failed, failed.Outcome);
        Assert.Contains("different thread ID", failed.Reason);
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.Empty(events.Seen.OfType<CliRunEvent.SessionStarted>());
        Assert.Empty(events.Seen.OfType<CliRunEvent.TurnStarted>());

        transcript.SetResumedThreadId(requested);
        var retry = await session.StartTurnAsync(new CliTurnInput("next"), ct);
        using var replacement = await cli.Launches.Reader.ReadAsync(ct);
        if (lease is not null)
            Assert.Equal(lease.TempHome, replacement.CodexHome);
        await transcript.PlayAsync(replacement, restart, transcript.Count, ct);
        Assert.Equal(RunOutcome.Completed, (await retry.Completion.WaitAsync(ct)).Outcome);
        Assert.Equal(requested, (await events.ThroughAsync<CliRunEvent.SessionStarted>()).SessionId);
    }

    private sealed class InterruptedAttachmentResolver(CancellationToken deadline) : IAttachmentResolver
    {
        private int _calls;
        private volatile bool _exited;
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowFirstExit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> RetriedAfterExit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<ResolvedAttachment?> ResolveAsync(AttachmentReference attachment, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) != 1)
            {
                RetriedAfterExit.SetResult(_exited);
                return null;
            }

            FirstStarted.SetResult();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                CancellationObserved.SetResult();
                await AllowFirstExit.Task.WaitAsync(deadline);
                throw;
            }
            finally { _exited = true; }
            return null;
        }
    }

    private sealed class SessionEvents(ICliSession session, CancellationToken ct) : IAsyncDisposable
    {
        private readonly IAsyncEnumerator<CliRunEvent> _reader = session.Events.GetAsyncEnumerator(ct);
        public List<CliRunEvent> Seen { get; } = [];

        public async Task<T> ThroughAsync<T>() where T : CliRunEvent
        {
            while (await _reader.MoveNextAsync())
            {
                Seen.Add(_reader.Current);
                if (_reader.Current is T match)
                    return match;
            }
            throw new InvalidOperationException($"The event stream ended before {typeof(T).Name}.");
        }

        public async Task DrainAsync()
        {
            while (await _reader.MoveNextAsync())
                Seen.Add(_reader.Current);
        }

        public ValueTask DisposeAsync() => _reader.DisposeAsync();
    }

    private sealed class Transcript
    {
        private readonly List<Frame> _frames;
        private static readonly BuildOptions SchemaOptions = new();
        private static readonly Uri SchemaUri = new("https://codingagentrunner.test/codex-app-server.json");
        private static readonly Dictionary<string, JsonSchema> Schemas = LoadSchemas();
        private static readonly Dictionary<string, string> ResultSchemas = new()
        {
            ["initialize"] = "InitializeResponse",
            ["thread/start"] = "v2/ThreadStartResponse",
            ["thread/resume"] = "v2/ThreadResumeResponse",
            ["turn/start"] = "v2/TurnStartResponse",
            ["turn/steer"] = "v2/TurnSteerResponse",
            ["turn/interrupt"] = "v2/TurnInterruptResponse",
        };
        private readonly Dictionary<int, string> _requests = new();

        public Transcript(string name, string workspace)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "codex", name + ".jsonl");
            var lines = File.ReadAllLines(path);
            using var header = JsonDocument.Parse(lines[0]);
            Assert.Equal("codex", header.RootElement.GetProperty("cli").GetString());
            Assert.Equal("codex-cli 0.166.0", header.RootElement.GetProperty("version").GetString());
            Assert.Equal(name.Split('.')[1], header.RootElement.GetProperty("kind").GetString());
            Assert.True(header.RootElement.GetProperty("capturedAt").TryGetDateTimeOffset(out _));
            _frames = lines.Skip(1).Select(line =>
            {
                var node = JsonNode.Parse(line)!.AsObject();
                var message = node["msg"]!.AsObject();
                if (message["params"] is JsonObject parameters && parameters["cwd"]?.GetValue<string>() == "/workspace")
                    parameters["cwd"] = workspace;
                return new Frame(node["dir"]!.GetValue<string>(), message);
            }).ToList();
        }

        public int Count => _frames.Count;
        public int Index(string direction, string method, int start = 0) =>
            _frames.FindIndex(start, frame => frame.Direction == direction && frame.Message["method"]?.GetValue<string>() == method);
        public string Input(string method) => _frames[Index("in", method)].Message["params"]!["input"]![0]!["text"]!.GetValue<string>();

        public void SetFirstCompletionStatus(string status) =>
            _frames[Index("out", "turn/completed")].Message["params"]!["turn"]!["status"] = status;

        public void SetResumedThreadId(string id) =>
            _frames[Index("in", "thread/resume") + 1].Message["result"]!["thread"]!["id"] = id;

        public void MoveReplyToEnd(int index)
        {
            var frame = _frames[index];
            _frames.RemoveAt(index);
            _frames.Add(frame);
        }

        public async Task PlayAsync(SessionTestProcess.Child child, int start, int end, CancellationToken ct)
        {
            foreach (var frame in _frames.GetRange(start, end - start))
            {
                var message = frame.Message;
                if (frame.Direction == "in")
                {
                    var written = JsonNode.Parse(await child.ReadAsync(ct) ?? throw new IOException("Codex input pipe closed."));
                    Assert.True(JsonNode.DeepEquals(message, written), $"Expected {message} but got {written}");
                    Validate(written!, message.ContainsKey("id") ? "ClientRequest" : "ClientNotification");
                    if (message["id"] is { } id)
                        _requests[id.GetValue<int>()] = message["method"]!.GetValue<string>();
                }
                else
                {
                    Assert.Equal("out", frame.Direction);
                    if (message.ContainsKey("method"))
                        Validate(message, "ServerNotification");
                    else if (message.ContainsKey("error"))
                        Validate(message, "JSONRPCError");
                    else
                    {
                        Validate(message, "JSONRPCResponse");
                        Validate(message["result"]!, ResultSchemas[_requests[message["id"]!.GetValue<int>()]]);
                    }
                    await child.WriteAsync(message.ToJsonString(), ct);
                }
            }
        }

        public static void AssertClientRequest(string? line, string method)
        {
            var node = JsonNode.Parse(line!)!;
            Validate(node, "ClientRequest");
            Assert.Equal(method, node["method"]!.GetValue<string>());
        }

        private static void Validate(JsonNode node, string schema)
        {
            var result = Schemas[schema].Evaluate(JsonSerializer.SerializeToElement(node));
            Assert.True(result.IsValid, $"Does not match {schema}: {node.ToJsonString()}");
        }

        private static Dictionary<string, JsonSchema> LoadSchemas()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "contracts", "codex-app-server", "0.166.0", "codex_app_server_protocol.schemas.json");
            JsonSchema.FromFile(path, SchemaOptions, SchemaUri);
            return new[] { "ClientRequest", "ClientNotification", "ServerNotification", "JSONRPCResponse", "JSONRPCError",
                "InitializeResponse", "v2/ThreadStartResponse", "v2/ThreadResumeResponse", "v2/TurnStartResponse",
                "v2/TurnSteerResponse", "v2/TurnInterruptResponse" }.ToDictionary(name => name, name =>
                    JsonSchema.FromText($$"""{"$ref":"{{SchemaUri}}#/definitions/{{name}}"}""", SchemaOptions));
        }

        private sealed record Frame(string Direction, JsonObject Message);
    }
}

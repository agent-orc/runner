using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgentRunner.Events;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Model;
using CodingAgentRunner.Sessions;

namespace CodingAgentRunner.Tests.Sessions;

public sealed class AntigravityCliSessionTests
{
    [Theory]
    [InlineData("""{"result":{"stopReason":"end_turn"}}""", true, true, true, false)]
    [InlineData("""{"result":{"stopReason":"max_tokens"}}""", true, true, true, false)]
    [InlineData("""{"result":{"stopReason":"max_turn_requests"}}""", true, true, true, false)]
    [InlineData("""{"result":{"stopReason":"refusal"}}""", true, true, true, false)]
    [InlineData("""{"result":{"stopReason":"cancelled"}}""", true, true, false, false)]
    [InlineData("""{"result":{"stopReason":"running"}}""", true, false, false, false)]
    [InlineData("""{"error":{"code":-32602,"message":"Invalid params"}}""", true, true, false, true)]
    [InlineData("""{"error":{"code":-32603,"message":"Internal error"}}""", true, true, false, false)]
    [InlineData("""{"error":{"code":-32602}}""", false, false, false, false)]
    [InlineData("""{"result":{"stopReason":"end_turn"},"error":null}""", false, false, false, false)]
    [InlineData("""{"result":null}""", false, false, false, false)]
    public void ResponseValidationDistinguishesTerminalRepliesFromMalformedFrames(string frame,
        bool parsed, bool prompt, bool confirmed, bool rejectedBeforeDispatch)
    {
        using var document = JsonDocument.Parse(frame);
        var response = AcpResponse.Parse(document.RootElement);
        Assert.Equal(parsed, response is not null);
        Assert.Equal(prompt, response?.IsPromptResponse ?? false);
        Assert.Equal(confirmed, response?.ConfirmsPrompt ?? false);
        Assert.Equal(rejectedBeforeDispatch, response?.RejectedBeforeDispatch ?? false);
    }

    [Theory]
    [InlineData(null, "allow", false)]
    [InlineData(CliPermissionModes.Yolo, "allow", false)]
    [InlineData(CliPermissionModes.Custom, "deny", true)]
    [InlineData(CliPermissionModes.WorkspaceWrite, "deny", true)]
    [InlineData(CliPermissionModes.ReadOnly, "deny", true)]
    public void PermissionPolicySelectsOnlyTheMatchingOneTimeOption(string? mode, string expected, bool approval)
    {
        AcpPermissionOption[] options =
        [
            new("always", "Allow always", "allow_always"),
            new("allow", "Allow once", "allow_once"),
            new("deny-always", "Reject always", "reject_always"),
            new("deny", "Reject once", "reject_once"),
        ];
        Assert.Equal((expected, approval), AntigravityAcpTurn.DecidePermission(mode, "tool", options));
        Assert.Equal((null, approval), AntigravityAcpTurn.DecidePermission(mode, "tool", [options[0], options[2]]));
    }

    [Fact]
    public void PermissionPolicyCancelsWhenTheToolOrOptionIdentityIsMissingOrAmbiguous()
    {
        var option = new AcpPermissionOption("allow", "Allow once", "allow_once");
        var cancelled = ((string?)null, false);
        Assert.Equal(cancelled, AntigravityAcpTurn.DecidePermission(null, null, [option]));
        Assert.Equal(cancelled, AntigravityAcpTurn.DecidePermission(null, "tool", null));
        Assert.Equal(cancelled, AntigravityAcpTurn.DecidePermission(null, "tool", [option with { Id = "" }]));
        Assert.Equal(cancelled, AntigravityAcpTurn.DecidePermission(null, "tool",
            [option, option with { Kind = "allow_always" }]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedPromptReplyFailsTheTurnAndClosesTheChild(bool malformedOriginal)
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        using var cli = Agy();
        await using var session = await cli.OpenAsync(ct);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("steer", cli.Root);
        var steerIndex = transcript.Find("in", "session/prompt", 4);
        var originalReply = steerIndex + 1;
        var steerReply = transcript.Count - 1;
        var turn = await session.StartTurnAsync(new CliTurnInput("Run sleep 5 and then reply DONE."), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, steerIndex, ct);
        await events.ThroughAsync<CliRunEvent.ToolStarted>();
        var steer = session.SendFollowUpAsync(new("steer", "Include CARSTEER.", FollowUpMode.Steer), ct);
        await transcript.PlayAsync(child, steerIndex, originalReply, ct);

        if (malformedOriginal)
        {
            await transcript.PlayAsync(child, originalReply + 1, transcript.Count, ct);
            Assert.Equal(FollowUpDelivery.Steered, (await steer.WaitAsync(ct)).DeliveredAs);
            transcript[originalReply]["result"]!["stopReason"] = "running";
            await transcript.PlayAsync(child, originalReply, originalReply + 1, ct);
        }
        else
        {
            await transcript.PlayAsync(child, originalReply, steerReply, ct);
            transcript[steerReply]["error"] = new JsonObject { ["code"] = "invalid", ["message"] = "provider detail" };
            await transcript.PlayAsync(child, steerReply, transcript.Count, ct);
            Assert.Equal(new FollowUpReceipt("steer", FollowUpDelivery.Dropped, "steer-unconfirmed"), await steer.WaitAsync(ct));
        }

        var end = await turn.Completion.WaitAsync(ct);
        Assert.Equal(RunOutcome.Failed, end.Outcome);
        Assert.Equal("Antigravity returned an invalid ACP response for session/prompt.", end.Reason);
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.Empty(events.Seen.OfType<CliRunEvent.TurnCompleted>());
        if (!malformedOriginal)
            Assert.Empty(events.Seen.OfType<CliRunEvent.FollowUpDelivered>());
        Assert.Null(await child.ReadAsync(ct));
    }

    [Theory]
    [InlineData("1.5.0", false)]
    [InlineData("1.5.30", false)]
    [InlineData("1.5.31-rc.1", false)]
    [InlineData("1.5.31+local", true)]
    [InlineData("1.5.31", true)]
    [InlineData("1.6.0", true)]
    [InlineData("unknown", false)]
    public async Task VersionProbeGatesSteerWithoutChangingTransport(string version, bool steer)
    {
        using var cli = Agy(version);
        await using var session = await cli.OpenAsync(CancellationToken.None);
        Assert.IsType<AntigravityCliSession>(session);
        Assert.Equal(new CliSessionCapabilities(steer, SteerPoint.Unknown, false, true, true), session.Capabilities);
        Assert.False(cli.Launches.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(false, "cancelled")]
    [InlineData(false, "end_turn")]
    [InlineData(true, "cancelled")]
    public async Task BothPromptRepliesSettleOneLogicalTurn(bool steerRepliesFirst, string originalStopReason)
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        using var cli = Agy();
        await using var session = await cli.OpenAsync(ct);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("steer", cli.Root);
        var steer = transcript.Find("in", "session/prompt", 4);
        var firstReply = steer + 1;
        transcript[firstReply]["result"]!["stopReason"] = originalStopReason;
        var turn = await session.StartTurnAsync(new CliTurnInput("Run sleep 5 and then reply DONE."), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, steer, ct);
        Assert.Equal("sleep 5", (await events.ThroughAsync<CliRunEvent.ToolStarted>()).Argument);

        var receipt = session.SendFollowUpAsync(new("steer", "Include CARSTEER.", FollowUpMode.Steer), ct);
        await transcript.PlayAsync(child, steer, firstReply, ct);
        if (steerRepliesFirst)
        {
            await transcript.PlayAsync(child, firstReply + 1, transcript.Count, ct);
            Assert.Equal(new FollowUpReceipt("steer", FollowUpDelivery.Steered, null), await receipt.WaitAsync(ct));
            Assert.False(turn.Completion.IsCompleted);
            await transcript.PlayAsync(child, firstReply, firstReply + 1, ct);
        }
        else
        {
            await transcript.PlayAsync(child, firstReply, transcript.Count - 1, ct);
            await events.ThroughAsync<CliRunEvent.OutputDelta>();
            Assert.False(receipt.IsCompleted);
            Assert.False(turn.Completion.IsCompleted);
            await transcript.PlayAsync(child, transcript.Count - 1, transcript.Count, ct);
            Assert.Equal(new FollowUpReceipt("steer", FollowUpDelivery.Steered, null), await receipt.WaitAsync(ct));
        }

        Assert.Equal(RunOutcome.Completed, (await turn.Completion.WaitAsync(ct)).Outcome);
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        var delivered = Assert.Single(events.Seen.OfType<CliRunEvent.FollowUpDelivered>());
        Assert.Equal(turn.TurnId, delivered.TurnId);
        Assert.Single(events.Seen.OfType<CliRunEvent.TurnStarted>());
        var completed = Assert.Single(events.Seen.OfType<CliRunEvent.TurnCompleted>());
        Assert.True(events.Seen.IndexOf(delivered) < events.Seen.IndexOf(completed));
        Assert.Equal("CARSTEER", string.Concat(events.Seen.OfType<CliRunEvent.OutputDelta>().Select(delta => delta.Text)));
        Assert.Equal("active", Assert.Single(Assert.Single(events.Seen.OfType<CliRunEvent.PlanUpdated>()).Items).Status);
        var tool = Assert.Single(events.Seen.OfType<CliRunEvent.ToolCompleted>());
        Assert.Equal(("run_command", false, "done", turn.TurnId), (tool.ToolName, tool.IsError, tool.FirstLine, tool.RunId));
        Assert.False(cli.Launches.Reader.TryRead(out _));
    }

    [Fact]
    public async Task RecordedSteerCompletesOnlyAfterTheSteerReply()
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        using var cli = Agy();
        await using var session = await cli.OpenAsync(ct);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("steer", cli.Root, kind: "recorded");
        var steerRequest = transcript.Find("in", "session/prompt", 4);
        var steerReply = transcript.Find("out", id: 4);
        var turn = await session.StartTurnAsync(
            new CliTurnInput("Run Start-Sleep -Seconds 5 with your shell tool, wait for it to finish, then reply DONE."), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, steerRequest, ct);
        Assert.Equal("Start-Sleep -Seconds 5", (await events.ThroughAsync<CliRunEvent.ToolStarted>()).Argument);

        var receipt = session.SendFollowUpAsync(new(
            "steer", "After the command finishes, include CARSTEER in your final answer.", FollowUpMode.Steer), ct);
        await transcript.PlayAsync(child, steerRequest, steerReply, ct);

        // The output follows reply 3 on the wire. Keep reply 4 withheld at this checkpoint.
        var output = await events.ThroughAsync<CliRunEvent.OutputDelta>();
        Assert.Equal(("DONE CARSTEER", turn.TurnId), (output.Text, output.RunId));
        var tool = Assert.Single(events.Seen.OfType<CliRunEvent.ToolCompleted>());
        Assert.Equal(("run_command", false, turn.TurnId), (tool.ToolName, tool.IsError, tool.RunId));
        Assert.Empty(events.Seen.OfType<CliRunEvent.TurnCompleted>());
        Assert.False(turn.Completion.IsCompleted);
        Assert.False(receipt.IsCompleted);

        await transcript.PlayAsync(child, steerReply, transcript.Count, ct);
        Assert.Equal(new FollowUpReceipt("steer", FollowUpDelivery.Steered, null), await receipt.WaitAsync(ct));
        Assert.Equal(RunOutcome.Completed, (await turn.Completion.WaitAsync(ct)).Outcome);
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        var delivered = Assert.Single(events.Seen.OfType<CliRunEvent.FollowUpDelivered>());
        Assert.Equal(("steer", turn.TurnId), (delivered.Id, delivered.TurnId));
        var completed = Assert.Single(events.Seen.OfType<CliRunEvent.TurnCompleted>());
        Assert.Equal(turn.TurnId, completed.RunId);
        Assert.True(events.Seen.IndexOf(delivered) < events.Seen.IndexOf(completed));
        Assert.Empty(events.Seen.OfType<CliRunEvent.TurnFailed>());
    }

    [Theory]
    [InlineData("1.5.30", FollowUpMode.Steer, "steer-unsupported")]
    [InlineData("1.5.31", FollowUpMode.Queue, null)]
    public async Task QueueWaitsForTheTurnAndDrainsInOrderOnTheSameChild(string version, FollowUpMode mode, string? reason)
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        using var cli = Agy(version);
        await using var session = await cli.OpenAsync(ct);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("queue", cli.Root);
        var first = await session.StartTurnAsync(new CliTurnInput("first"), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, 6, ct);
        await events.ThroughAsync<CliRunEvent.OutputDelta>();

        Assert.Equal(new FollowUpReceipt("2", FollowUpDelivery.Queued, reason),
            await session.SendFollowUpAsync(new("2", "second", mode), ct));
        Assert.Equal(FollowUpDelivery.Queued, (await session.SendFollowUpAsync(new("3", "third", FollowUpMode.Queue), ct)).DeliveredAs);

        await transcript.PlayAsync(child, 6, transcript.Count, ct);
        Assert.Equal(first.TurnId, (await events.ThroughAsync<CliRunEvent.RunEnded>()).RunId);
        var next = await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.NotEqual(first.TurnId, next.RunId);
        Assert.Equal(RunOutcome.Completed, next.Outcome);
        Assert.Equal(new[] { ("2", next.RunId), ("3", next.RunId) },
            events.Seen.OfType<CliRunEvent.FollowUpDelivered>().Select(delivered => (delivered.Id, delivered.TurnId)));
        Assert.Single(events.Seen.OfType<CliRunEvent.RunStarted>().Select(start => start.ProcessId).Distinct());
        Assert.False(cli.Launches.Reader.TryRead(out _));
    }

    [Fact]
    public async Task CancelWaitsForBothRepliesDropsQueuedTextAndKeepsTheProcess()
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        using var cli = Agy();
        await using var session = await cli.OpenAsync(ct);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("cancel", cli.Root);
        var steerIndex = transcript.Find("in", "session/prompt", 4);
        var cancelIndex = transcript.Find("in", "session/cancel");
        var nextIndex = transcript.Find("in", "session/prompt", 5);
        var turn = await session.StartTurnAsync(new CliTurnInput("Run sleep 5."), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, steerIndex, ct);
        await events.ThroughAsync<CliRunEvent.ToolStarted>();
        var steer = session.SendFollowUpAsync(new("steered", "Include CARSTEER.", FollowUpMode.Steer), ct);
        await transcript.PlayAsync(child, steerIndex, cancelIndex, ct);
        await session.SendFollowUpAsync(new("queued", "save this", FollowUpMode.Queue), ct);

        var stop = session.InterruptAsync(new(DropQueued: true, Reason: "user-cleared"), ct);
        await transcript.PlayAsync(child, cancelIndex, nextIndex - 1, ct);
        Assert.False(stop.IsCompleted);
        await transcript.PlayAsync(child, nextIndex - 1, nextIndex, ct);
        await stop.WaitAsync(ct);
        Assert.Equal(new FollowUpReceipt("steered", FollowUpDelivery.Dropped, "user-cleared"), await steer.WaitAsync(ct));
        var end = await turn.Completion.WaitAsync(ct);
        Assert.Equal((RunOutcome.Stopped, nameof(RunStopReason.UserStop)), (end.Outcome, end.Reason));
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.Equal(new[] { "save this", "Include CARSTEER." }, events.Seen.OfType<CliRunEvent.FollowUpDropped>().Select(e => e.Text));
        Assert.Empty(events.Seen.OfType<CliRunEvent.FollowUpDelivered>());
        Assert.True(Assert.Single(events.Seen.OfType<CliRunEvent.ToolCompleted>()).IsError);

        var next = await session.StartTurnAsync(new CliTurnInput("next"), ct);
        await transcript.PlayAsync(child, nextIndex, transcript.Count, ct);
        Assert.Equal(RunOutcome.Completed, (await next.Completion.WaitAsync(ct)).Outcome);
        Assert.False(cli.Launches.Reader.TryRead(out _));
    }

    [Fact]
    public async Task CancellingAQueuedPromptBeforeAcknowledgementPreservesItsText()
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        using var cli = Agy();
        await using var session = await cli.OpenAsync(ct);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("cancel-queued-prompt", cli.Root);
        var cancelIndex = transcript.Find("in", "session/cancel");
        await session.StartTurnAsync(new CliTurnInput("first"), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, 6, ct);
        await events.ThroughAsync<CliRunEvent.OutputDelta>();
        await session.SendFollowUpAsync(new("queued", "second", FollowUpMode.Queue), ct);
        await transcript.PlayAsync(child, 6, cancelIndex, ct);

        var stop = session.InterruptAsync(new(), ct);
        await transcript.PlayAsync(child, cancelIndex, transcript.Count, ct);
        await stop.WaitAsync(ct);
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.Equal(RunOutcome.Stopped, (await events.ThroughAsync<CliRunEvent.RunEnded>()).Outcome);
        var dropped = await events.ThroughAsync<CliRunEvent.FollowUpDropped>();
        Assert.Equal(("queued", "second", "interrupted"), (dropped.Id, dropped.Text, dropped.Reason));
        Assert.Empty(events.Seen.OfType<CliRunEvent.FollowUpDelivered>());
    }

    [Fact]
    public async Task StopReleasesAChildThatLeavesOneOfThePromptRepliesPending()
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        using var cli = Agy();
        await using var session = await cli.OpenAsync(ct);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("cancel", cli.Root);
        var steerIndex = transcript.Find("in", "session/prompt", 4);
        var cancelIndex = transcript.Find("in", "session/cancel");
        var nextIndex = transcript.Find("in", "session/prompt", 5);
        var turn = await session.StartTurnAsync(new CliTurnInput("Run sleep 5."), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, steerIndex, ct);
        await events.ThroughAsync<CliRunEvent.ToolStarted>();
        var steer = session.SendFollowUpAsync(new("steered", "Include CARSTEER.", FollowUpMode.Steer), ct);
        await transcript.PlayAsync(child, steerIndex, cancelIndex, ct);

        var stop = session.InterruptAsync(new(), ct);
        await transcript.PlayAsync(child, cancelIndex, nextIndex - 1, ct);
        await stop.WaitAsync(ct);

        var end = await turn.Completion.WaitAsync(ct);
        Assert.Equal((RunOutcome.Stopped, nameof(RunStopReason.UserStop)), (end.Outcome, end.Reason));
        Assert.Equal(FollowUpDelivery.Dropped, (await steer.WaitAsync(ct)).DeliveredAs);
        Assert.Null(await child.ReadAsync(ct));
    }

    [Fact]
    public async Task ProcessExitPreservesUnconfirmedTextAndLoadsTheSameIdBeforeTheNextPrompt()
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        using var cli = Agy();
        await using var session = await cli.OpenAsync(ct);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("load-after-exit", cli.Root);
        var steerIndex = transcript.Find("in", "session/prompt", 4);
        var restart = steerIndex + 1;
        var first = await session.StartTurnAsync(new CliTurnInput("Remember CARRESUME."), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, steerIndex, ct);
        await events.ThroughAsync<CliRunEvent.OutputDelta>();
        var steer = session.SendFollowUpAsync(new("steer", "still waiting", FollowUpMode.Steer), ct);
        await transcript.PlayAsync(child, steerIndex, restart, ct);
        await session.SendFollowUpAsync(new("queued", "next later", FollowUpMode.Queue), ct);
        child.Exit();

        Assert.Equal(RunOutcome.Failed, (await first.Completion.WaitAsync(ct)).Outcome);
        Assert.Equal(new FollowUpReceipt("steer", FollowUpDelivery.Dropped, "steer-unconfirmed"), await steer.WaitAsync(ct));
        var next = await session.StartTurnAsync(new CliTurnInput("Recall the marker."), ct);
        using var replacement = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(replacement, restart, transcript.Count, ct);
        Assert.Equal(RunOutcome.Completed, (await next.Completion.WaitAsync(ct)).Outcome);
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.Equal(new[] { "still waiting", "next later" }, events.Seen.OfType<CliRunEvent.FollowUpDropped>().Select(e => e.Text));
        Assert.Equal(new[] { "acp-session", "acp-session" }, events.Seen.OfType<CliRunEvent.SessionStarted>().Select(e => e.SessionId));
        Assert.Equal("CARRESUME", Assert.Single(events.Seen.OfType<CliRunEvent.OutputDelta>()
            .Where(e => e.RunId == next.TurnId)).Text);
        Assert.Empty(events.Seen.OfType<CliRunEvent.FollowUpDelivered>());
    }

    [Theory]
    [InlineData(null, "once", false)]
    [InlineData(CliPermissionModes.Custom, "deny", false)]
    [InlineData(null, "once", true)]
    [InlineData(CliPermissionModes.Custom, "deny", true)]
    public async Task PermissionsRequireUnambiguousOneTimeOptions(string? mode, string option, bool ambiguous)
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        using var cli = Agy();
        await using var session = await cli.OpenAsync(ct);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("permission", cli.Root);
        var decision = transcript[transcript.Find("in", id: "permission-1")]["result"]!;
        if (ambiguous)
        {
            var request = transcript[transcript.Find("out", "session/request_permission", "permission-1")];
            request["params"]!["options"]![0]!["optionId"] = option;
            decision["outcome"] = new JsonObject { ["outcome"] = "cancelled" };
        }
        else
        {
            decision["outcome"]!["optionId"] = option;
        }
        var turn = await session.StartTurnAsync(new CliTurnInput("Run sleep 5.") { PermissionMode = mode }, ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        Assert.Equal(mode is null ? new[] { "acp", "--dangerously-skip-permissions" } : ["acp"], child.Arguments);
        await transcript.PlayAsync(child, 0, transcript.Count, ct);
        Assert.Equal(RunOutcome.Completed, (await turn.Completion.WaitAsync(ct)).Outcome);
        await events.ThroughAsync<CliRunEvent.RunEnded>();

        var approvals = events.Seen.OfType<CliRunEvent.ApprovalRequested>();
        if (mode is null || ambiguous)
            Assert.Empty(approvals);
        else
            Assert.Equal("Run sleep (sleep 5)", Assert.Single(approvals).Description);
    }

    [Fact]
    public async Task RejectedSteerReturnsToItsPositionInTheQueueAfterTheOriginalReply()
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        using var cli = Agy();
        await using var session = await cli.OpenAsync(ct);
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("steer-rejected", cli.Root);
        var steerIndex = transcript.Find("in", "session/prompt", 4);
        var first = await session.StartTurnAsync(new CliTurnInput("first"), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, steerIndex, ct);
        await events.ThroughAsync<CliRunEvent.OutputDelta>();

        var steer = session.SendFollowUpAsync(new("2", "second", FollowUpMode.Steer), ct);
        await session.SendFollowUpAsync(new("3", "third", FollowUpMode.Queue), ct);
        await transcript.PlayAsync(child, steerIndex, transcript.Count, ct);
        Assert.Equal(new FollowUpReceipt("2", FollowUpDelivery.Queued, "no-active-turn"), await steer.WaitAsync(ct));
        Assert.Equal(first.TurnId, (await events.ThroughAsync<CliRunEvent.RunEnded>()).RunId);
        var next = await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.Equal(RunOutcome.Completed, next.Outcome);
        Assert.Equal(new[] { ("2", next.RunId), ("3", next.RunId) },
            events.Seen.OfType<CliRunEvent.FollowUpDelivered>().Select(delivered => (delivered.Id, delivered.TurnId)));
    }

    [Theory]
    [InlineData("setup")]
    [InlineData("setup-config-mode")]
    public async Task SessionConfiguresModelEffortAndPlanModeBeforeSendingThePrompt(string scenario)
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        using var cli = Agy();
        await using var session = await cli.OpenAsync(ct, model: " test-model ");
        var transcript = new Transcript(scenario, cli.Root);
        var turn = await session.StartTurnAsync(new CliTurnInput("first")
        {
            ThinkingLevel = CliThinkingLevels.XHigh,
            PermissionMode = CliPermissionModes.ReadOnly,
            AdditionalWorkingDirectories = [cli.Root],
        }, ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        Assert.Equal(new[] { "acp", "--sandbox", "--add-dir", cli.Root }, child.Arguments);
        await transcript.PlayAsync(child, 0, transcript.Count, ct);
        Assert.Equal(RunOutcome.Completed, (await turn.Completion.WaitAsync(ct)).Outcome);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.StartTurnAsync(
            new CliTurnInput("change mode") { PermissionMode = CliPermissionModes.WorkspaceWrite }, ct));
    }

    [Fact]
    public async Task UnconfirmedSessionSetupClosesTheChildBeforeSendingInputAndCanBeRetried()
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        using var cli = Agy();
        await using var session = await cli.OpenAsync(ct, model: "test-model");
        await using var events = new SessionEvents(session, ct);
        var transcript = new Transcript("setup", cli.Root);
        var modelReply = transcript.Find("in", "session/set_config_option", 3) + 1;
        transcript[modelReply]["result"]!["configOptions"]![0]!["currentValue"] = "default-model";
        var input = new CliTurnInput("first") { ThinkingLevel = CliThinkingLevels.XHigh, PermissionMode = CliPermissionModes.ReadOnly };
        var first = await session.StartTurnAsync(input, ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, modelReply + 1, ct);

        var failed = await first.Completion.WaitAsync(ct);
        Assert.Equal(RunOutcome.Failed, failed.Outcome);
        Assert.Equal("Antigravity did not confirm the requested ACP model value.", failed.Reason);
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.Empty(events.Seen.OfType<CliRunEvent.SessionStarted>());
        Assert.Null(await child.ReadAsync(ct));

        var retry = await session.StartTurnAsync(input, ct);
        using var replacement = await cli.Launches.Reader.ReadAsync(ct);
        transcript = new Transcript("setup", cli.Root);
        await transcript.PlayAsync(replacement, 0, transcript.Count, ct);
        Assert.Equal(RunOutcome.Completed, (await retry.Completion.WaitAsync(ct)).Outcome);
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.Equal(retry.TurnId, Assert.Single(events.Seen.OfType<CliRunEvent.SessionStarted>()).RunId);
    }

    [Fact]
    public async Task LoadRequiresTheCapabilityBeforeSendingAnySessionRequest()
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        using var cli = Agy();
        await using var session = await cli.OpenAsync(ct, resume: "acp-session");
        var transcript = new Transcript("load-after-exit", cli.Root);
        transcript[1]["result"]!["agentCapabilities"]!["loadSession"] = false;
        var turn = await session.StartTurnAsync(new CliTurnInput("Recall the marker."), ct);
        using var child = await cli.Launches.Reader.ReadAsync(ct);
        await transcript.PlayAsync(child, 0, 2, ct);
        var end = await turn.Completion.WaitAsync(ct);
        Assert.Equal(RunOutcome.Failed, end.Outcome);
        Assert.Contains("does not advertise ACP session/load", end.Reason);
        Assert.Null(await child.ReadAsync(ct));
    }

    private static SessionTestProcess Agy(string version = "1.5.31") => new(cliType: CliTypes.Antigravity, version: version);
    private static CancellationTokenSource Deadline() => new(TimeSpan.FromSeconds(30));

    private sealed class SessionEvents(ICliSession session, CancellationToken ct) : IAsyncDisposable
    {
        private readonly IAsyncEnumerator<CliRunEvent> _reader = session.Events.GetAsyncEnumerator(ct);
        public List<CliRunEvent> Seen { get; } = [];

        public async Task<T> ThroughAsync<T>() where T : CliRunEvent
        {
            while (await _reader.MoveNextAsync())
            {
                Seen.Add(_reader.Current);
                if (_reader.Current is T result)
                    return result;
            }
            throw new InvalidOperationException($"Session closed before {typeof(T).Name}.");
        }

        public ValueTask DisposeAsync() => _reader.DisposeAsync();
    }

    private sealed class Transcript
    {
        private readonly Frame[] _frames;

        public Transcript(string scenario, string root, string kind = "synthetic")
        {
            var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "agy", $"{scenario}.{kind}.jsonl");
            var lines = File.ReadAllLines(path);
            Assert.Equal(kind, JsonNode.Parse(lines[0])!["kind"]!.GetValue<string>());
            var workspace = System.Text.Json.JsonSerializer.Serialize(root)[1..^1];
            _frames = lines.Skip(1).Select(line => JsonNode.Parse(line.Replace("/workspace", workspace))!)
                .Select(frame => new Frame(frame["dir"]!.GetValue<string>(), frame["msg"]!.AsObject())).ToArray();
        }

        public int Count => _frames.Length;
        public JsonObject this[int index] => _frames[index].Message;
        public int Find(string direction, string? method = null, object? id = null) =>
            Array.FindIndex(_frames, frame => frame.Direction == direction
                && (method is null || frame.Message["method"]?.GetValue<string>() == method)
                && (id is null || JsonNode.DeepEquals(frame.Message["id"], System.Text.Json.JsonSerializer.SerializeToNode(id))));

        public async Task PlayAsync(SessionTestProcess.Child child, int start, int end, CancellationToken ct)
        {
            foreach (var frame in _frames[start..end])
            {
                if (frame.Direction == "in")
                {
                    var actual = await child.ReadAsync(ct);
                    Assert.NotNull(actual);
                    Assert.True(JsonNode.DeepEquals(frame.Message, JsonNode.Parse(actual)),
                        $"Expected {frame.Message.ToJsonString()} but received {actual}.");
                }
                else
                {
                    Assert.Equal("out", frame.Direction);
                    await child.WriteAsync(frame.Message.ToJsonString(), ct);
                }
            }
        }

        private sealed record Frame(string Direction, JsonObject Message);
    }
}

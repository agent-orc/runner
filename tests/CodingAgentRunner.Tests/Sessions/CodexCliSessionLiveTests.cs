using System.Diagnostics;
using CodingAgentRunner.Events;
using CodingAgentRunner.Model;
using CodingAgentRunner.Sessions;
using Xunit.Abstractions;

namespace CodingAgentRunner.Tests.Sessions;

[Trait("Category", "MachineBound")]
public sealed class CodexCliSessionLiveTests(ITestOutputHelper testOutput)
{
    [SignedInCodexFact]
    public async Task SteerDuringACommandReachesTheSameTurnsAnswer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var ct = timeout.Token;
        using var workspace = new Workspace();
        await using var session = await workspace.OpenAsync(ct);
        await using var events = session.Events.GetAsyncEnumerator(ct);
        Assert.Equal(SteerPoint.ModelCall, session.Capabilities.SteerPoint);

        var (turn, _) = await StartSlowToolAsync(session, events, 8, ct);
        var receipt = await session.SendFollowUpAsync(new("live", "After the command finishes, include CARSTEER in your final answer.",
            FollowUpMode.Steer), ct);
        Assert.Equal(FollowUpDelivery.Steered, receipt.DeliveredAs);
        var output = new System.Text.StringBuilder();
        var delivered = false;
        var toolFinished = false;
        while (await events.MoveNextAsync())
        {
            if (events.Current is CliRunEvent.ToolCompleted { ToolName: "command_execution", IsError: false })
                toolFinished = true;
            if (events.Current is CliRunEvent.FollowUpDelivered { Id: "live" } eventDelivery)
                delivered = eventDelivery.TurnId == turn.TurnId;
            if (toolFinished && events.Current is CliRunEvent.OutputDelta delta)
                output.Append(delta.Text);
            if (events.Current is CliRunEvent.RunEnded)
                break;
        }
        AssertOutcome(await turn.Completion.WaitAsync(ct), RunOutcome.Completed);
        Assert.True(delivered);
        Assert.Contains("CARSTEER", output.ToString());
    }

    [SignedInCodexFact]
    public async Task InterruptStopsTheCommandAndTheNextTurnUsesTheSameProcess()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var ct = timeout.Token;
        using var workspace = new Workspace();
        await using var session = await workspace.OpenAsync(ct);
        await using var events = session.Events.GetAsyncEnumerator(ct);

        var (first, firstProcess) = await StartSlowToolAsync(session, events, 20, ct);
        await session.InterruptAsync(new(), ct);
        var interrupted = await first.Completion.WaitAsync(ct);
        AssertOutcome(interrupted, RunOutcome.Stopped);
        Assert.Equal(nameof(RunStopReason.UserStop), interrupted.Reason);

        var next = await session.StartTurnAsync(new CliTurnInput("Reply with READY and use no tools."), ct);
        var secondProcess = 0;
        while (await events.MoveNextAsync())
        {
            if (events.Current is CliRunEvent.RunStarted { } started && started.RunId == next.TurnId)
                secondProcess = started.ProcessId;
            if (events.Current is CliRunEvent.RunEnded ended && ended.RunId == next.TurnId)
                break;
        }
        AssertOutcome(await next.Completion.WaitAsync(ct), RunOutcome.Completed);
        Assert.True(firstProcess > 0);
        Assert.Equal(firstProcess, secondProcess);
    }

    [SignedInCodexFact]
    public async Task ResumedThreadRetainsTheConversationAfterIdleClose()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var ct = timeout.Token;
        using var workspace = new Workspace();
        await using var first = await workspace.OpenAsync(ct, idle: TimeSpan.FromSeconds(2));
        var initial = await first.StartTurnAsync(new CliTurnInput("Remember the marker CARRESUME. Reply READY and use no tools."), ct);
        AssertOutcome(await initial.Completion.WaitAsync(ct), RunOutcome.Completed);
        string? threadId = null;
        await foreach (var evt in first.Events.WithCancellation(ct))
            if (evt is CliRunEvent.SessionStarted started)
                threadId = started.SessionId;
        Assert.False(string.IsNullOrEmpty(threadId));

        await using var resumed = await workspace.OpenAsync(ct, resume: threadId);
        var followUp = await resumed.StartTurnAsync(new CliTurnInput("Reply with the marker from my previous message and use no tools."), ct);
        var output = new System.Text.StringBuilder();
        await foreach (var evt in resumed.Events.WithCancellation(ct))
        {
            if (evt is CliRunEvent.SessionStarted started)
                Assert.Equal(threadId, started.SessionId);
            if (evt is CliRunEvent.OutputDelta delta)
                output.Append(delta.Text);
            if (evt is CliRunEvent.RunEnded)
                break;
        }
        AssertOutcome(await followUp.Completion.WaitAsync(ct), RunOutcome.Completed);
        Assert.Contains("CARRESUME", output.ToString());
    }

    private async Task<(CliTurnHandle Turn, int ProcessId)> StartSlowToolAsync(ICliSession session, IAsyncEnumerator<CliRunEvent> events,
        int seconds, CancellationToken ct)
    {
        var command = OperatingSystem.IsWindows() ? $"Start-Sleep -Seconds {seconds}" : $"sleep {seconds}";
        const string unavailable = "CAR_TOOL_UNAVAILABLE";
        var turn = await session.StartTurnAsync(new CliTurnInput(
            $"This is a live shell integration test. Your first action must be a real terminal tool call executing exactly `{command}`. " +
            "Wait for the command to finish before replying DONE. Do not simulate the command or answer with instructions. " +
            $"If you cannot invoke the terminal tool, reply only {unavailable}."), ct);
        var processId = 0;
        var sawCommand = false;
        var output = new System.Text.StringBuilder();
        while (await events.MoveNextAsync())
        {
            if (events.Current is CliRunEvent.RunStarted started)
                processId = started.ProcessId;
            if (events.Current is CliRunEvent.ToolStarted { ToolName: "command_execution" } startedCommand)
            {
                sawCommand = true;
                testOutput.WriteLine($"Command started: {startedCommand.Argument}");
                if (startedCommand.Argument?.Contains(command, StringComparison.OrdinalIgnoreCase) == true)
                    return (turn, processId);
            }
            if (events.Current is CliRunEvent.ToolCompleted { ToolName: "command_execution" })
                sawCommand = true;
            if (events.Current is CliRunEvent.OutputDelta delta)
                output.Append(delta.Text);
            if (events.Current is CliRunEvent.RunEnded ended)
            {
                AssertOutcome(ended, RunOutcome.Completed);
                testOutput.WriteLine($"Codex answer before the requested command started: {output}");
                Skip.If(!sawCommand && output.ToString().Trim() == unavailable,
                    "Codex model reported that it cannot invoke the terminal tool.");
                Assert.Fail("Codex finished before starting the requested slow command.");
            }
        }
        throw new InvalidOperationException("The session closed before starting the slow command.");
    }

    private void AssertOutcome(CliRunEvent.RunEnded end, RunOutcome expected)
    {
        testOutput.WriteLine($"Turn {end.RunId}: {end.Outcome}, reason: {end.Reason}");
        Skip.If(end.Outcome == RunOutcome.Failed && IsAccountModelError(end.Reason),
            $"Codex model is unavailable to the signed-in account: {end.Reason}");
        Assert.Equal(expected, end.Outcome);
    }

    internal static bool IsAccountModelError(string? reason) =>
        reason?.Contains("model_not_in_accessible_catalog", StringComparison.OrdinalIgnoreCase) == true
        || reason?.Contains("model is not supported when using Codex with a ChatGPT account", StringComparison.OrdinalIgnoreCase) == true;

    private sealed class Workspace : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("car-live-codex-").FullName;
        public Task<ICliSession> OpenAsync(CancellationToken ct, TimeSpan? idle = null, string? resume = null) => new CliRunner()
            .OpenSessionAsync(new CliSessionRequest
            {
                CliType = CliTypes.Codex,
                WorkingDirectory = _root,
                IdleTimeout = idle ?? TimeSpan.FromMinutes(15),
                ResumeSessionId = resume,
            }, ct);

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}

public sealed class SignedInCodexFactAttribute : SkippableFactAttribute
{
    private static readonly Lazy<string?> SkipReason = new(CheckSignIn);

    public SignedInCodexFactAttribute() => Skip = SkipReason.Value;

    private static string? CheckSignIn()
    {
        var probe = new CliRunner().Codex.TestCliPath();
        if (!probe.Available || probe.Version is null || !CodexCliSession.SupportsAppServer(CliModelDiscoveryProcess.ParseVersion(probe.Version)))
            return "Codex CLI 0.99.0 or newer is required.";

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = probe.Path,
                ArgumentList = { "login", "status" },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            })!;
            var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            if (!process.WaitForExit(8000))
            {
                process.Kill(entireProcessTree: true);
                return "Codex login status timed out.";
            }
            Task.WhenAll(stdout, stderr).GetAwaiter().GetResult();
            return process.ExitCode == 0 ? null : "Sign in using the Codex CLI to run this test.";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return "Codex login status is unavailable.";
        }
    }
}

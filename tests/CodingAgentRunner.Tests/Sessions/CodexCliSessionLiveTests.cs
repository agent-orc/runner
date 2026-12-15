using System.Diagnostics;
using CodingAgentRunner.Events;
using CodingAgentRunner.Model;
using CodingAgentRunner.Sessions;

namespace CodingAgentRunner.Tests.Sessions;

[Trait("Category", "MachineBound")]
public sealed class CodexCliSessionLiveTests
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
        Assert.True(delivered);
        Assert.Contains("CARSTEER", output.ToString());
        Assert.Equal(RunOutcome.Completed, (await turn.Completion.WaitAsync(ct)).Outcome);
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
        Assert.Equal(RunOutcome.Stopped, interrupted.Outcome);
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
        Assert.Equal(RunOutcome.Completed, (await next.Completion.WaitAsync(ct)).Outcome);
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
        Assert.Equal(RunOutcome.Completed, (await initial.Completion.WaitAsync(ct)).Outcome);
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
        Assert.Equal(RunOutcome.Completed, (await followUp.Completion.WaitAsync(ct)).Outcome);
        Assert.Contains("CARRESUME", output.ToString());
    }

    private static async Task<(CliTurnHandle Turn, int ProcessId)> StartSlowToolAsync(ICliSession session, IAsyncEnumerator<CliRunEvent> events,
        int seconds, CancellationToken ct)
    {
        var command = OperatingSystem.IsWindows() ? $"Start-Sleep -Seconds {seconds}" : $"sleep {seconds}";
        var turn = await session.StartTurnAsync(new CliTurnInput(
            $"Use the terminal exec_command tool to execute {command} now, wait for the command to finish, then reply DONE."), ct);
        var processId = 0;
        while (await events.MoveNextAsync())
        {
            if (events.Current is CliRunEvent.RunStarted started)
                processId = started.ProcessId;
            if (events.Current is CliRunEvent.ToolStarted { ToolName: "command_execution", Argument: { } argument }
                && argument.Contains(command, StringComparison.OrdinalIgnoreCase))
                return (turn, processId);
            Assert.False(events.Current is CliRunEvent.RunEnded, "Codex finished before starting the slow command.");
        }
        throw new InvalidOperationException("The session closed before starting the slow command.");
    }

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

public sealed class SignedInCodexFactAttribute : FactAttribute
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

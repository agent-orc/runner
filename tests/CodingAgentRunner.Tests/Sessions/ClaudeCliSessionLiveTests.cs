using System.Diagnostics;
using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Delegation;
using CodingAgentRunner.Events;
using CodingAgentRunner.Model;
using CodingAgentRunner.Sessions;

namespace CodingAgentRunner.Tests.Sessions;

[Trait("Category", "MachineBound")]
public sealed class ClaudeCliSessionLiveTests
{
    [SignedInClaudeFact]
    public async Task RawStdinSteerJoinsTheRunningToolTurn()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        using var workspace = new Workspace();
        await using var session = await workspace.OpenAsync(ct);
        Assert.True(session.Capabilities.Steer);
        await using var events = session.Events.GetAsyncEnumerator(ct);

        var (turn, _) = await StartSlowToolAsync(session, events, ct);
        var receipt = await session.SendFollowUpAsync(new CliFollowUp(
            "live-steer", "Include the word CARSTEER in your answer.", FollowUpMode.Steer), ct);
        Assert.Equal(FollowUpDelivery.Steered, receipt.DeliveredAs);

        while (await events.MoveNextAsync())
        {
            if (events.Current is CliRunEvent.FollowUpDelivered { Id: "live-steer" } delivered)
            {
                Assert.Equal(turn.TurnId, delivered.TurnId);
                Assert.Equal(RunOutcome.Completed, (await turn.Completion.WaitAsync(ct)).Outcome);
                return;
            }
            Assert.False(events.Current is CliRunEvent.RunEnded { } ended && ended.RunId == turn.TurnId,
                "The running turn ended without the steer UUID.");
        }
        Assert.Fail("The session closed without delivering the steer.");
    }

    [SignedInClaudeFact]
    public async Task RawStdinInterruptStopsTheTurnAndLeavesTheProcessOpen()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        using var workspace = new Workspace();
        await using var session = await workspace.OpenAsync(ct);
        await using var events = session.Events.GetAsyncEnumerator(ct);

        var (first, firstStart) = await StartSlowToolAsync(session, events, ct, seconds: 15);
        await session.InterruptAsync(new CliInterruptOptions(), ct);
        var end = await first.Completion.WaitAsync(ct);
        Assert.Equal(RunOutcome.Stopped, end.Outcome);
        Assert.Equal(RunStopReason.UserStop.ToString(), end.Reason);

        var next = await session.StartTurnAsync(new CliTurnInput("Reply with READY and use no tools."), ct);
        Assert.Equal(RunOutcome.Completed, (await next.Completion.WaitAsync(ct)).Outcome);
        var starts = new List<CliRunEvent.RunStarted> { firstStart };
        while (await events.MoveNextAsync())
        {
            if (events.Current is CliRunEvent.RunStarted started)
                starts.Add(started);
            if (events.Current is CliRunEvent.RunEnded ended && ended.RunId == next.TurnId)
                break;
        }
        Assert.Collection(starts,
            started => Assert.Equal(first.TurnId, started.RunId),
            started => Assert.Equal(next.TurnId, started.RunId));
        Assert.True(starts[0].ProcessId > 0);
        Assert.Equal(starts[0].ProcessId, starts[1].ProcessId);
    }

    private static async Task<(CliTurnHandle Turn, CliRunEvent.RunStarted Start)> StartSlowToolAsync(ICliSession session, IAsyncEnumerator<CliRunEvent> events,
        CancellationToken ct, int seconds = 8)
    {
        var turn = await session.StartTurnAsync(new CliTurnInput(
            $"Use the Bash tool to run exactly sleep {seconds}, then reply with DONE.")
        {
            PermissionMode = CliPermissionModes.Yolo,
        }, ct);
        var starts = new List<CliRunEvent.RunStarted>();
        while (await events.MoveNextAsync())
        {
            if (events.Current is CliRunEvent.RunStarted started)
                starts.Add(started);
            if (events.Current is CliRunEvent.ToolStarted { ToolName: "Bash" })
            {
                var start = Assert.Single(starts);
                Assert.Equal(turn.TurnId, start.RunId);
                return (turn, start);
            }
            Assert.False(events.Current is CliRunEvent.RunEnded, "Claude finished before starting the Bash tool.");
        }
        throw new InvalidOperationException("The session closed before starting the Bash tool.");
    }

    private sealed class Workspace : IRunLogPathProvider, IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("car-live-claude-").FullName;

        public Task<ICliSession> OpenAsync(CancellationToken ct) =>
            new CliRunner(new CliOptions { Delegation = new DelegationOptions { Enabled = false } },
                logPaths: this).OpenSessionAsync(new CliSessionRequest
            {
                CliType = CliTypes.Claude,
                WorkingDirectory = _root,
            }, ct);

        public string GetRunLogDirectory(string runId) => Path.Combine(_root, runId);
        public string GetActiveJobsFile() => Path.Combine(_root, "active.json");
        public string GetTempRoot() => _root;
        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}

public sealed class SignedInClaudeFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> SkipReason = new(CheckSignIn);

    public SignedInClaudeFactAttribute() => Skip = SkipReason.Value;

    private static string? CheckSignIn()
    {
        var probe = new CliRunner().Claude.TestCliPath();
        if (!probe.Available)
            return "Claude Code is required.";

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = probe.Path,
                ArgumentList = { "auth", "status" },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            })!;
            if (!process.WaitForExit(8000))
            {
                process.Kill(entireProcessTree: true);
                return "Claude Code auth status timed out.";
            }
            return process.ExitCode == 0 ? null : "Sign in using the Claude Code CLI to run this test.";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return "Claude Code auth status is unavailable.";
        }
    }
}

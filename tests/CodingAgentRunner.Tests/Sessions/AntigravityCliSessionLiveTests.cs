using System.Diagnostics;
using CodingAgentRunner.Events;
using CodingAgentRunner.Model;
using CodingAgentRunner.Sessions;

namespace CodingAgentRunner.Tests.Sessions;

[Trait("Category", "MachineBound")]
public sealed class AntigravityCliSessionLiveTests
{
    [SignedInAgyFact]
    public async Task SteerDuringAToolYieldsDeliveryAndOneTurnEnd()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        using var workspace = new Workspace();
        await using var session = await workspace.OpenAsync(ct);
        await using var events = session.Events.GetAsyncEnumerator(ct);
        Assert.Equal(new CliSessionCapabilities(true, SteerPoint.Unknown, false, true, true), session.Capabilities);

        var turn = await StartSlowToolAsync(session, events, 8, ct);
        var receipt = await session.SendFollowUpAsync(new("live", "After the command finishes, include CARSTEER in your final answer.",
            FollowUpMode.Steer), ct);
        Assert.Equal(FollowUpDelivery.Steered, receipt.DeliveredAs);

        var output = new System.Text.StringBuilder();
        var delivered = false;
        while (await events.MoveNextAsync())
        {
            if (events.Current is CliRunEvent.OutputDelta delta)
                output.Append(delta.Text);
            if (events.Current is CliRunEvent.FollowUpDelivered { Id: "live" } delivery)
                delivered = delivery.TurnId == turn.TurnId;
            if (events.Current is CliRunEvent.RunEnded ended)
            {
                Assert.Equal(turn.TurnId, ended.RunId);
                break;
            }
        }
        Assert.True(delivered);
        Assert.Contains("CARSTEER", output.ToString());
        Assert.Equal(RunOutcome.Completed, (await turn.Completion.WaitAsync(ct)).Outcome);
    }

    [SignedInAgyFact]
    public async Task StopCancelsAndTheConversationLoadsInANewChild()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        using var workspace = new Workspace();
        string? providerId = null;
        await using (var session = await workspace.OpenAsync(ct))
        {
            await using var events = session.Events.GetAsyncEnumerator(ct);
            var first = await session.StartTurnAsync(new CliTurnInput("Remember CARRESUME. Reply READY without using tools."), ct);
            while (await events.MoveNextAsync())
            {
                if (events.Current is CliRunEvent.SessionStarted opened)
                    providerId = opened.SessionId;
                if (events.Current is CliRunEvent.RunEnded)
                    break;
            }
            Assert.False(string.IsNullOrEmpty(providerId));
            Assert.Equal(RunOutcome.Completed, (await first.Completion.WaitAsync(ct)).Outcome);

            var slow = await StartSlowToolAsync(session, events, 20, ct);
            await session.InterruptAsync(new(), ct);
            var end = await slow.Completion.WaitAsync(ct);
            Assert.Equal((RunOutcome.Stopped, nameof(RunStopReason.UserStop)), (end.Outcome, end.Reason));
        }

        await using var resumed = await workspace.OpenAsync(ct, providerId);
        var recalled = await resumed.StartTurnAsync(new CliTurnInput("Repeat the marker I asked you to remember, without tools."), ct);
        var output = new System.Text.StringBuilder();
        await foreach (var evt in resumed.Events.WithCancellation(ct))
        {
            if (evt is CliRunEvent.SessionStarted loaded)
                Assert.Equal(providerId, loaded.SessionId);
            if (evt is CliRunEvent.OutputDelta delta)
                output.Append(delta.Text);
            if (evt is CliRunEvent.RunEnded)
                break;
        }
        Assert.Equal(RunOutcome.Completed, (await recalled.Completion.WaitAsync(ct)).Outcome);
        Assert.Contains("CARRESUME", output.ToString());
    }

    private static async Task<CliTurnHandle> StartSlowToolAsync(ICliSession session, IAsyncEnumerator<CliRunEvent> events,
        int seconds, CancellationToken ct)
    {
        var command = OperatingSystem.IsWindows() ? $"Start-Sleep -Seconds {seconds}" : $"sleep {seconds}";
        var turn = await session.StartTurnAsync(new CliTurnInput(
            $"Use your shell tool to run {command} now, wait for the command to finish, then reply DONE."), ct);
        while (await events.MoveNextAsync())
        {
            if (events.Current is CliRunEvent.ToolStarted { Argument: { } argument }
                && argument.Contains(command, StringComparison.OrdinalIgnoreCase))
                return turn;
            Assert.False(events.Current is CliRunEvent.RunEnded, "Antigravity finished before reporting the slow tool call.");
        }
        throw new InvalidOperationException("The session closed before starting the slow tool call.");
    }

    private sealed class Workspace : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("car-live-agy-").FullName;

        public Task<ICliSession> OpenAsync(CancellationToken ct, string? resume = null) =>
            new CliRunner().OpenSessionAsync(new CliSessionRequest
            {
                CliType = CliTypes.Antigravity,
                WorkingDirectory = _root,
                ResumeSessionId = resume,
            }, ct);

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}

public sealed class SignedInAgyFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> SkipReason = new(CheckSignIn);

    public SignedInAgyFactAttribute() => Skip = SkipReason.Value;

    private static string? CheckSignIn()
    {
        var probe = new CliRunner().Antigravity.TestCliPath();
        if (!probe.Available || probe.Version is null || !AntigravityCliSession.SupportsSteer(CliModelDiscoveryProcess.ParseVersion(probe.Version)))
            return "agy 1.5.31 or newer is required.";

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = probe.Path,
                ArgumentList = { "login", "--status" },
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            })!;
            process.StandardInput.Close();
            var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            if (!process.WaitForExit(8000))
            {
                process.Kill(entireProcessTree: true);
                return "agy login status timed out.";
            }
            Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            return process.ExitCode == 0 ? null : "Sign in using the Antigravity CLI to run this test.";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or TimeoutException)
        {
            return "agy login status is unavailable.";
        }
    }
}

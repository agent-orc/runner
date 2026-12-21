using System.Collections.Concurrent;
using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Events;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Model;
using CodingAgentRunner.Tests.Adapters;

namespace CodingAgentRunner.Tests.Execution;

public class AgyRunTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Stop_SignalsAndDrainsResultOrFallsBackToTreeKill(bool cancel, bool emitsResult)
    {
        if (OperatingSystem.IsWindows()) return;
        using var workspace = new TestWorkspace();
        var interrupt = File.ReadLines(AgyEventAdapterTests.FixturePath("interrupted.jsonl")).Last();
        var trap = emitsResult ? $"trap 'printf \"%s\\n\" \"$interrupted\"' INT" : "trap '' INT";
        var driver = workspace.Driver($$$"""
            interrupted='{{{interrupt}}}'
            {{{trap}}}
            if [ "$AGY_CLI_DISABLE_AUTO_UPDATE" != true ]; then exit 10; fi
            IFS= read -r prompt || exit 11
            if [ "$prompt" != '{"event":"user","message":{"content":"hello"}}' ]; then exit 12; fi
            if IFS= read -r extra; then exit 13; fi
            printf '%s\n' '{"event":"init","init":{}}'
            while [ "$SECONDS" -lt 12 ]; do sleep 0.05; done
            """);

        using var cancellation = new CancellationTokenSource();
        var events = new ConcurrentQueue<CliRunEvent>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        driver.OnRunEvent += (_, evt) =>
        {
            events.Enqueue(evt);
            if (evt is CliRunEvent.SessionInitializing) ready.TrySetResult();
        };
        driver.OnFinished += (_, _) => ended.TrySetResult();
        var (_, error) = await driver.StartAsync(workspace.Request with
        {
            ExtraEnvironment = new Dictionary<string, string> { ["AGY_CLI_DISABLE_AUTO_UPDATE"] = "false" },
        }, cancellation.Token);
        Assert.Null(error);
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (cancel)
                cancellation.Cancel();
            else
            {
                Assert.True(driver.Stop(workspace.Request.RunId));
                Assert.True(driver.Stop(workspace.Request.RunId, RunStopReason.Watchdog));
            }
            await ended.Task.WaitAsync(TimeSpan.FromSeconds(6));

            var sequence = events.ToArray();
            Assert.Equal(emitsResult, sequence.Any(e => e is CliRunEvent.Interrupt { Reason: InterruptReason.TurnInterrupted }));
            var end = Assert.IsType<CliRunEvent.RunEnded>(sequence[^1]);
            Assert.Equal(RunOutcome.Stopped, end.Outcome);
            Assert.Equal(cancel ? "Cancelled" : "UserStop", end.Reason);
            Assert.NotNull(end.ExitCode);
        }
        finally
        {
            driver.Stop(workspace.Request.RunId);
            await ended.Task.WaitAsync(TimeSpan.FromSeconds(13));
        }
    }

    [Fact]
    public async Task SoftDeniedToolWithSuccessfulResult_CompletesThroughRunner()
    {
        if (OperatingSystem.IsWindows()) return;
        using var workspace = new TestWorkspace();
        var driver = workspace.Driver($$"""
            cat >/dev/null
            cat '{{AgyEventAdapterTests.FixturePath("soft-denied.stderr")}}' >&2
            cat '{{AgyEventAdapterTests.FixturePath("soft-denied.jsonl")}}'
            """);
        var events = new ConcurrentQueue<CliRunEvent>();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        driver.OnRunEvent += (_, evt) => events.Enqueue(evt);
        driver.OnFinished += (_, _) => ended.TrySetResult();
        var (_, error) = await driver.StartAsync(workspace.Request);
        Assert.Null(error);
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(events, e => e is CliRunEvent.Diagnostic { Code: "permission-soft-denied" });
        Assert.Single(events.OfType<CliRunEvent.SessionStarted>());
        Assert.IsType<CliRunEvent.TurnCompleted>(Assert.Single(events.OfType<CliRunEvent.TurnCompleted>()));
        Assert.Equal(RunOutcome.Completed, Assert.IsType<CliRunEvent.RunEnded>(events.Last()).Outcome);
    }

    private sealed class TestWorkspace : IRunLogPathProvider, IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("car-agy-").FullName;

        public CliRunRequest Request => new()
        {
            RunId = "test-agy",
            WorkingDirectory = _root,
            Prompt = "hello",
            PermissionMode = CliPermissionModes.ReadOnly,
        };

        public ICliDriver Driver(string script)
        {
            var scriptPath = Path.Combine(_root, "agy");
            File.WriteAllText(scriptPath, script + "\n");
            // Read the generated script through bash. Executing a newly written file
            // can fail with ETXTBSY when another test forks during the write.
            var spawner = CliProcessSpawner.Decorate(startInfo =>
            {
                Assert.Equal(scriptPath, startInfo.FileName);
                startInfo.FileName = "/bin/bash";
                startInfo.ArgumentList.Insert(0, scriptPath);
            });
            return new CliRunner(new CliOptions { AgyPath = scriptPath, Spawner = spawner, AllowAgentGitMutation = true }, logPaths: this).Agy;
        }

        public string GetRunLogDirectory(string runId) => Path.Combine(_root, runId);
        public string GetActiveJobsFile() => Path.Combine(_root, "active.json");
        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}

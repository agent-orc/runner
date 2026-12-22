using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Events;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Model;
using CodingAgentRunner.Quota;
using Xunit;

namespace CodingAgentRunner.Tests.Execution;

/// <summary>
/// CAR-47: a run always delivers its result or an error, and Stop ends it for good.
/// Each test pins one finding of CAR-46 against the real engine and a real child process.
/// </summary>
public class CliRunEngineRobustnessTests
{
    private sealed class TempLogs : IRunLogPathProvider, IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "car-robust-" + Guid.NewGuid().ToString("N"));
        public string GetRunLogDirectory(string runId) => Path.Combine(_root, runId);
        public string GetActiveJobsFile() => Path.Combine(_root, "active.json");
        public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    private static CliDescriptor Descriptor(CliParser parse, PreSpawnHealth? health = null) => new()
    {
        CliType = CliTypes.Claude,
        GetCliPath = _ => "ignored",
        BuildLaunch = ctx => new LaunchSpec
        {
            Executable = "ignored",
            Argv = [],
            WorkingDirectory = ctx.Request.WorkingDirectory,
        },
        Parse = parse,
        EnsureHealthy = health,
        InterruptClassifier = InterruptClassifiers.None,
        Liveness = LivenessSpec.InBandDefault,
        Capabilities = m => new CliCapabilities { CliType = CliTypes.Claude, Model = m },
    };

    private static ProcessStartInfo Redirected(ProcessStartInfo psi)
    {
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.RedirectStandardInput = true;
        return psi;
    }

    private static ProcessStartInfo PrintFile(string path) => Redirected(OperatingSystem.IsWindows()
        ? new ProcessStartInfo("cmd", $"/c type \"{path}\"")
        : new ProcessStartInfo("cat", $"\"{path}\""));

    private static ProcessStartInfo LongSleep() => Redirected(OperatingSystem.IsWindows()
        ? new ProcessStartInfo("ping", "-n 60 127.0.0.1")
        : new ProcessStartInfo("sleep", "60"));

    /// <summary>Ignores the engine's launch and starts the process the test chose; records every child.</summary>
    private sealed class FixedSpawner(Func<int, ProcessStartInfo> next) : ICliProcessSpawner
    {
        public ConcurrentQueue<Process> Children { get; } = new();
        private int _count;
        public int Count => Volatile.Read(ref _count);

        public CliSpawn Spawn(ProcessStartInfo ignored)
        {
            var psi = next(Interlocked.Increment(ref _count));
            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.Start();
            Children.Enqueue(process);
            return new CliSpawn(process, process.StandardInput.BaseStream, process.StandardOutput, process.StandardError);
        }

        public void KillAll()
        {
            foreach (var p in Children)
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        }
    }

    // A parser in the shape of the built-in adapters: a lazy iterator that throws while
    // it is enumerated, not when it is called.
    private static IEnumerable<CliRunEvent> LazyParse(string line, string runId)
    {
        if (line == "BAD")
            throw new InvalidOperationException("adapter could not read this frame");
        if (line == "RESULT")
            yield return new CliRunEvent.TurnFailed("cli reported a failure") { RunId = runId };
        else if (line.StartsWith("TEXT", StringComparison.Ordinal))
            yield return new CliRunEvent.OutputDelta(line) { RunId = runId };
    }

    // ── Finding 1: one malformed frame stops the output reader ───────────

    [Fact]
    public async Task MalformedFrameMidStream_LaterEventsAndResultStillArrive()
    {
        using var logs = new TempLogs();
        var file = Path.Combine(Path.GetTempPath(), "car-robust-" + Guid.NewGuid().ToString("N") + ".txt");
        var lines = new List<string> { "TEXT before", "BAD" };
        // More than the 64 KiB pipe buffer after the bad frame: a dead reader would block the child.
        lines.AddRange(Enumerable.Range(0, 200).Select(i => "TEXT " + new string('x', 1000) + i));
        lines.Add("RESULT");
        await File.WriteAllLinesAsync(file, lines);
        try
        {
            var spawner = new FixedSpawner(_ => PrintFile(file));
            var driver = new CliRunEngine(Descriptor((l, id, s) => s == CliStreamKind.Stdout ? LazyParse(l, id) : []),
                new CliOptions { AllowAgentGitMutation = true, Spawner = spawner }, null, logs);
            var events = new ConcurrentQueue<CliRunEvent>();
            driver.OnRunEvent += (_, e) => events.Enqueue(e);
            var finished = new TaskCompletionSource<CliRunInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            driver.OnFinished += (_, r) => finished.TrySetResult(r);

            var (_, error) = await driver.StartAsync(new CliRunRequest
            {
                RunId = "malformed",
                Prompt = "x",
                WorkingDirectory = Path.GetTempPath(),
            });
            Assert.Null(error);
            try
            {
                var final = await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));
                Assert.Equal("failed", final.Status);
            }
            finally { spawner.KillAll(); }

            Assert.Equal(201, events.OfType<CliRunEvent.OutputDelta>().Count());
            Assert.Contains(events, e => e is CliRunEvent.TurnFailed { Reason: "cli reported a failure" });
            var end = Assert.IsType<CliRunEvent.RunEnded>(events.Last());
            Assert.Equal(RunOutcome.Failed, end.Outcome);
            Assert.Equal("cli reported a failure", end.Reason);
        }
        finally { File.Delete(file); }
    }

    // ── Finding 2: Stop during a quota wait ──────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopOrForgetDuringQuotaWait_EndsTheRun_AndDoesNotStartTheCliAgain(bool forget)
    {
        using var logs = new TempLogs();
        var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var probe = new DelegateQuotaProbe(CliTypes.Claude, _ => Task.FromResult(new QuotaSnapshot
        {
            CliType = CliTypes.Claude,
            Windows = [new QuotaWindow { Label = "5-hour", UsedPct = 100, ResetAt = now.UtcDateTime.AddMinutes(10) }],
        }));
        var file = Path.Combine(Path.GetTempPath(), "car-robust-" + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllLinesAsync(file, ["rate limit exceeded"]);
        var spawner = new FixedSpawner(_ => PrintFile(file));
        var waitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new CliOptions
        {
            AllowAgentGitMutation = true,
            Spawner = spawner,
            WaitOnQuota = new WaitOnQuotaOptions
            {
                Enabled = true,
                Threshold = TimeSpan.FromMinutes(30),
                QuotaService = new QuotaService([probe]),
                TimeProvider = new FixedNow(now),
                DelayAsync = async (_, ct) =>
                {
                    waitEntered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                },
            },
        };
        var driver = new CliRunEngine(
            Descriptor((l, id, _) => [new CliRunEvent.TurnFailed(l) { RunId = id }]), options, null, logs);
        var events = new ConcurrentQueue<CliRunEvent>();
        driver.OnRunEvent += (_, e) => events.Enqueue(e);
        var finished = new TaskCompletionSource<CliRunInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        driver.OnFinished += (_, r) => finished.TrySetResult(r);

        try
        {
            var (_, error) = await driver.StartAsync(new CliRunRequest
            {
                RunId = "quota-stop",
                Prompt = "x",
                WorkingDirectory = Path.GetTempPath(),
            });
            Assert.Null(error);
            await waitEntered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal("waiting", driver.GetExecution("quota-stop")?.Status);
            var (_, secondError) = await driver.StartAsync(new CliRunRequest
            {
                RunId = "quota-stop", Prompt = "x", WorkingDirectory = Path.GetTempPath(),
            });
            Assert.Contains("already in flight", secondError);

            if (forget) Assert.True(driver.Forget("quota-stop"));
            else Assert.True(driver.Stop("quota-stop", RunStopReason.UserStop));

            var final = await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal("stopped", final.Status);
            Assert.Equal(1, spawner.Count);
            var end = Assert.Single(events.OfType<CliRunEvent.RunEnded>());
            Assert.Equal(RunOutcome.Stopped, end.Outcome);
            Assert.Equal(RunStopReason.UserStop.ToString(), end.Reason);
            Assert.Empty(events.OfType<CliRunEvent.QuotaWaitEnded>());
        }
        finally
        {
            spawner.KillAll();
            File.Delete(file);
        }
    }

    private sealed class FixedNow(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // ── Finding 3: the same RunId started twice ──────────────────────────

    private static PreSpawnHealth SlowHealth(TimeSpan delay) => async (_, ct) =>
    {
        await Task.Delay(delay, ct);
        return PreSpawnHealthResult.Healthy();
    };

    [Fact]
    public async Task OverlappingStartsWithOneRunId_SecondIsRefused_AndStopLeavesNoChildAlive()
    {
        using var logs = new TempLogs();
        var spawner = new FixedSpawner(_ => LongSleep());
        var driver = new CliRunEngine(Descriptor((_, _, _) => [], SlowHealth(TimeSpan.FromMilliseconds(500))),
            new CliOptions { AllowAgentGitMutation = true, Spawner = spawner }, null, logs);
        var finished = new TaskCompletionSource<CliRunInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        driver.OnFinished += (_, r) => finished.TrySetResult(r);
        var request = new CliRunRequest { RunId = "twice", Prompt = "x", WorkingDirectory = Path.GetTempPath() };

        try
        {
            var results = await Task.WhenAll(driver.StartAsync(request), driver.StartAsync(request));

            Assert.Single(results, r => r.Error is null);
            var refused = Assert.Single(results, r => r.Error is not null);
            Assert.Contains("already in flight", refused.Error);
            Assert.Equal(1, spawner.Count);

            Assert.True(driver.Stop("twice"));
            Assert.Equal("stopped", (await finished.Task.WaitAsync(TimeSpan.FromSeconds(20))).Status);
            foreach (var child in spawner.Children)
                Assert.True(child.WaitForExit(10_000), "a child of the run is still alive after Stop");
        }
        finally { spawner.KillAll(); }
    }

    [Fact]
    public async Task StopBeforeTheSpawn_IsHonouredOnceTheChildStarts()
    {
        using var logs = new TempLogs();
        var spawner = new FixedSpawner(_ => LongSleep());
        var driver = new CliRunEngine(Descriptor((_, _, _) => [], SlowHealth(TimeSpan.FromMilliseconds(500))),
            new CliOptions { AllowAgentGitMutation = true, Spawner = spawner }, null, logs);
        var events = new ConcurrentQueue<CliRunEvent>();
        driver.OnRunEvent += (_, e) => events.Enqueue(e);
        var finished = new TaskCompletionSource<CliRunInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        driver.OnFinished += (_, r) => finished.TrySetResult(r);

        try
        {
            var start = driver.StartAsync(new CliRunRequest
            {
                RunId = "early-stop",
                Prompt = "x",
                WorkingDirectory = Path.GetTempPath(),
            });
            await Task.Delay(100);   // inside the health probe, before the spawn
            Assert.True(driver.Stop("early-stop", RunStopReason.UserStop));

            var (_, error) = await start;
            Assert.Null(error);
            var final = await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal("stopped", final.Status);
            var end = Assert.IsType<CliRunEvent.RunEnded>(events.Last());
            Assert.Equal(RunStopReason.UserStop.ToString(), end.Reason);
            foreach (var child in spawner.Children)
                Assert.True(child.WaitForExit(10_000), "the child started after Stop is still alive");
        }
        finally { spawner.KillAll(); }
    }

    // ── Finding 4: a throwing handler blocks the others ──────────────────

    [Fact]
    public async Task ThrowingHandler_DoesNotStopLaterHandlers_AndStreamAsyncEnds()
    {
        using var logs = new TempLogs();
        var file = Path.Combine(Path.GetTempPath(), "car-robust-" + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllLinesAsync(file, ["TEXT one"]);
        var spawner = new FixedSpawner(_ => PrintFile(file));
        var driver = new CliRunEngine(Descriptor((l, id, s) => s == CliStreamKind.Stdout ? LazyParse(l, id) : []),
            new CliOptions { AllowAgentGitMutation = true, Spawner = spawner }, null, logs);

        driver.OnRunEvent += (_, _) => throw new InvalidOperationException("faulty host handler");
        driver.OnOutput += (_, _) => throw new InvalidOperationException("faulty output handler");
        driver.OnStarted += (_, _) => throw new InvalidOperationException("faulty started handler");
        driver.OnFinished += (_, _) => throw new InvalidOperationException("faulty finished handler");
        var output = new ConcurrentQueue<CliOutputLine>();
        var started = false;
        var finished = new TaskCompletionSource<CliRunInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        driver.OnOutput += (_, line) => output.Enqueue(line);
        driver.OnStarted += (_, _) => started = true;
        driver.OnFinished += (_, r) => finished.TrySetResult(r);

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var seen = new List<CliRunEvent>();
            await foreach (var e in driver.StreamAsync(new CliRunRequest
            {
                RunId = "handlers",
                Prompt = "x",
                WorkingDirectory = Path.GetTempPath(),
            }, cts.Token))
                seen.Add(e);

            Assert.IsType<CliRunEvent.RunStarted>(seen[0]);
            Assert.Contains(seen, e => e is CliRunEvent.OutputDelta);
            Assert.IsType<CliRunEvent.RunEnded>(seen[^1]);
            Assert.Equal("completed", (await finished.Task.WaitAsync(TimeSpan.FromSeconds(20))).Status);
            Assert.True(started);
            Assert.Contains(output, l => l.Text == "TEXT one");
        }
        finally
        {
            spawner.KillAll();
            File.Delete(file);
        }
    }
}

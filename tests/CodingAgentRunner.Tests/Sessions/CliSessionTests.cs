using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Attachments;
using CodingAgentRunner.Events;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Model;
using CodingAgentRunner.Sessions;

namespace CodingAgentRunner.Tests.Sessions;

public sealed class CliSessionTests
{
    private const string ConversationId = "522a0560-4c65-4bfc-b21c-241596f87c42";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task QueuedMessagesDrainInOrderAsOneResumedTurn()
    {
        using var cli = new ScriptedCli(new Step(Hold: true), new Step());
        await using var session = await cli.OpenAsync(resumeId: ConversationId);
        await using var events = new SessionEvents(session);
        var first = await session.StartTurnAsync(new CliTurnInput("first")
            { ContextMode = CliContextModes.Clean, ThinkingLevel = "low" });
        await events.ThroughAsync<CliRunEvent.TurnStarted>();

        Assert.Equal(new FollowUpReceipt("one", FollowUpDelivery.Queued, null),
            await session.SendFollowUpAsync(new("one", "first follow-up", FollowUpMode.Queue)));
        Assert.Equal(new FollowUpReceipt("two", FollowUpDelivery.Queued, "steer-unsupported"),
            await session.SendFollowUpAsync(new("two", "second follow-up", FollowUpMode.Steer)));
        Assert.Single(cli.Launches);

        cli.Release(1);
        Assert.Equal(RunOutcome.Completed, (await first.Completion.WaitAsync(TestTimeout)).Outcome);
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        var next = await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.Equal(RunOutcome.Completed, next.Outcome);
        Assert.NotEqual(first.TurnId, next.RunId);
        Assert.Equal("first follow-up\n\n---\n\nsecond follow-up", cli.Prompt(2));
        Assert.All(cli.Launches, launch => Assert.Contains(ConversationId, launch.Arguments));
        Assert.Equal(cli.Launches.First().CleanHome, cli.Launches.Last().CleanHome);
        var home = Assert.IsType<string>(cli.Launches.Last().CleanHome);
        Assert.True(Directory.Exists(home));
        Assert.Equal(new[] { "one", "two" }, events.Seen.OfType<CliRunEvent.FollowUpAccepted>().Select(e => e.Id));
        Assert.Collection(events.Seen.OfType<CliRunEvent.FollowUpDelivered>(),
            e => Assert.Equal(("one", next.RunId), (e.Id, e.TurnId)),
            e => Assert.Equal(("two", next.RunId), (e.Id, e.TurnId)));
        await session.DisposeAsync();
        Assert.False(Directory.Exists(home));
    }

    [Fact]
    public async Task IdleSteerFallsBackAndStartsATurn()
    {
        using var cli = new ScriptedCli(new Step());
        await using var session = await cli.OpenAsync();
        await using var events = new SessionEvents(session);

        var receipt = await session.SendFollowUpAsync(new("idle", "send now", FollowUpMode.Steer));

        Assert.Equal(new FollowUpReceipt("idle", FollowUpDelivery.Queued, "no-active-turn"), receipt);
        var ended = await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.Equal("send now", cli.Prompt(1));
        Assert.Equal(ended.RunId, Assert.Single(events.Seen.OfType<CliRunEvent.FollowUpDelivered>()).TurnId);
    }

    [Fact]
    public async Task InterruptStopsTheTurnBeforeSendingAllPendingMessagesInOrder()
    {
        using var cli = new ScriptedCli(new Step(Hold: true), new Step());
        await using var session = await cli.OpenAsync();
        await using var events = new SessionEvents(session);
        var first = await session.StartTurnAsync(new CliTurnInput("first"));
        await events.ThroughAsync<CliRunEvent.TurnStarted>();

        await session.SendFollowUpAsync(new("queued", "earlier", FollowUpMode.Queue));
        await session.SendFollowUpAsync(new("interrupt", "after stop", FollowUpMode.Interrupt));

        var stopped = await first.Completion.WaitAsync(TestTimeout);
        Assert.Equal(RunOutcome.Stopped, stopped.Outcome);
        Assert.Equal(nameof(RunStopReason.FollowupPause), stopped.Reason);
        Assert.NotNull(stopped.ExitCode);
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        var next = await events.ThroughAsync<CliRunEvent.RunStarted>();
        Assert.NotEqual(first.TurnId, next.RunId);
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.Equal("earlier\n\n---\n\nafter stop", cli.Prompt(2));
    }

    [Fact]
    public async Task ExplicitInterruptCanDropQueuedMessagesWithACallerReason()
    {
        using var cli = new ScriptedCli(new Step(Hold: true));
        await using var session = await cli.OpenAsync();
        await using var events = new SessionEvents(session);
        var first = await session.StartTurnAsync(new CliTurnInput("first"));
        await events.ThroughAsync<CliRunEvent.TurnStarted>();
        await session.SendFollowUpAsync(new("queued", "recover this", FollowUpMode.Queue));

        await session.InterruptAsync(new(DropQueued: true, Reason: "replaced")).WaitAsync(TestTimeout);

        var stopped = await first.Completion;
        Assert.Equal(nameof(RunStopReason.UserStop), stopped.Reason);
        var drop = await events.ThroughAsync<CliRunEvent.FollowUpDropped>();
        Assert.Equal(("queued", "recover this", "replaced"), (drop.Id, drop.Text, drop.Reason));
        Assert.Single(cli.Launches);
    }

    [Fact]
    public async Task ProcessExitReportsInFlightAndQueuedMessagesAndAllowsResume()
    {
        using var cli = new ScriptedCli(new Step(Hold: true, ExitCode: 8), new Step());
        await using var session = await cli.OpenAsync();
        await using var events = new SessionEvents(session);
        var receipt = await session.SendFollowUpAsync(new("in-flight", "try this", FollowUpMode.Queue));
        Assert.Equal(FollowUpDelivery.NewTurn, receipt.DeliveredAs);
        await events.ThroughAsync<CliRunEvent.SessionStarted>();
        await session.SendFollowUpAsync(new("waiting", "try next", FollowUpMode.Queue));

        cli.Release(1);
        Assert.Equal(RunOutcome.Failed, (await events.ThroughAsync<CliRunEvent.RunEnded>()).Outcome);
        var inFlight = await events.ThroughAsync<CliRunEvent.FollowUpDropped>();
        var queued = await events.ThroughAsync<CliRunEvent.FollowUpDropped>();
        Assert.Equal(("in-flight", "try this", "process-exited"), (inFlight.Id, inFlight.Text, inFlight.Reason));
        Assert.Equal(("waiting", "try next", "process-exited"), (queued.Id, queued.Text, queued.Reason));
        Assert.Empty(events.Seen.OfType<CliRunEvent.FollowUpDelivered>());

        var retry = await session.StartTurnAsync(new CliTurnInput("retry"));
        Assert.Equal(RunOutcome.Completed, (await retry.Completion.WaitAsync(TestTimeout)).Outcome);
        Assert.Equal("retry", cli.Prompt(2));
        Assert.Contains(ConversationId, cli.Launches.Last().Arguments);
    }

    [Fact]
    public async Task DisposingStopsTheChildDropsQueuedTextAndClosesTheEventStream()
    {
        using var cli = new ScriptedCli(new Step(Hold: true));
        await using var session = await cli.OpenAsync();
        await using var events = new SessionEvents(session);
        var first = await session.StartTurnAsync(new CliTurnInput("first"));
        await events.ThroughAsync<CliRunEvent.TurnStarted>();
        await session.SendFollowUpAsync(new("waiting", "save this text", FollowUpMode.Queue));

        await session.DisposeAsync().AsTask().WaitAsync(TestTimeout);
        await events.DrainAsync();

        Assert.Equal(RunOutcome.Stopped, (await first.Completion).Outcome);
        var dropped = Assert.Single(events.Seen.OfType<CliRunEvent.FollowUpDropped>());
        Assert.Equal(("waiting", "save this text", "session-closed"), (dropped.Id, dropped.Text, dropped.Reason));
        Assert.Single(cli.Launches);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await session.SendFollowUpAsync(new("late", "too late", FollowUpMode.Steer)));
    }

    [Fact]
    public async Task IdleTimeoutClosesOnlyAnIdleSession()
    {
        using var cli = new ScriptedCli(new Step(Hold: true));
        await using var session = await cli.OpenAsync(idle: TimeSpan.FromSeconds(1));
        var turn = await session.StartTurnAsync(new CliTurnInput("first"));
        await using var events = new SessionEvents(session);
        await events.ThroughAsync<CliRunEvent.TurnStarted>();

        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        Assert.False(turn.Completion.IsCompleted);
        cli.Release(1);
        Assert.Equal(RunOutcome.Completed, (await turn.Completion.WaitAsync(TestTimeout)).Outcome);
        await events.DrainAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await session.StartTurnAsync(new CliTurnInput("closed")));
        Assert.Single(cli.Launches);
    }

    [Fact]
    public async Task CancellationBeforeAcceptanceChangesNothingAndTurnCancellationReportsTheQueue()
    {
        using var cli = new ScriptedCli(new Step(Hold: true));
        await using var session = await cli.OpenAsync();
        await using var events = new SessionEvents(session);
        using var running = new CancellationTokenSource();
        var cancelled = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await session.StartTurnAsync(new CliTurnInput("ignore"), cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await session.SendFollowUpAsync(new("ignore", "ignore", FollowUpMode.Queue), cancelled));

        var turn = await session.StartTurnAsync(new CliTurnInput("first"), running.Token);
        await events.ThroughAsync<CliRunEvent.TurnStarted>();
        using var send = new CancellationTokenSource();
        await session.SendFollowUpAsync(new("queued", "accepted", FollowUpMode.Queue), send.Token);
        send.Cancel();
        running.Cancel();

        var end = await turn.Completion.WaitAsync(TestTimeout);
        Assert.Equal(RunOutcome.Stopped, end.Outcome);
        Assert.Equal(nameof(RunStopReason.Cancelled), end.Reason);
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        var drop = await events.ThroughAsync<CliRunEvent.FollowUpDropped>();
        Assert.Equal(("queued", "accepted", "cancelled"), (drop.Id, drop.Text, drop.Reason));
        Assert.Equal("queued", Assert.Single(events.Seen.OfType<CliRunEvent.FollowUpAccepted>()).Id);
        Assert.Single(cli.Launches);
    }

    [Fact]
    public async Task ConcurrentSendOrderMatchesAcceptanceOrderAndDeliveryOrder()
    {
        using var cli = new ScriptedCli(new Step(Hold: true), new Step());
        await using var session = await cli.OpenAsync();
        await using var events = new SessionEvents(session);
        await session.StartTurnAsync(new CliTurnInput("first"));
        await events.ThroughAsync<CliRunEvent.TurnStarted>();

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = Enumerable.Range(1, 24).Select(i => Task.Run(async () =>
        {
            await start.Task;
            await session.SendFollowUpAsync(new(i.ToString(), $"message {i}", FollowUpMode.Queue));
        })).ToArray();
        start.SetResult();
        await Task.WhenAll(sends).WaitAsync(TestTimeout);
        cli.Release(1);
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        await events.ThroughAsync<CliRunEvent.RunEnded>();

        var order = events.Seen.OfType<CliRunEvent.FollowUpAccepted>().Select(e => e.Id).ToArray();
        Assert.Equal(sends.Length, order.Distinct().Count());
        Assert.Equal(string.Join("\n\n---\n\n", order.Select(id => $"message {id}")), cli.Prompt(2));
        Assert.Equal(order, events.Seen.OfType<CliRunEvent.FollowUpDelivered>().Select(e => e.Id));
    }

    [Fact]
    public async Task AttachmentFailureDropsEveryMessageInTheBatchBeforeSpawning()
    {
        using var cli = new ScriptedCli(new Step(Hold: true));
        await using var session = await cli.OpenAsync();
        await using var events = new SessionEvents(session);
        await session.StartTurnAsync(new CliTurnInput("first"));
        await events.ThroughAsync<CliRunEvent.TurnStarted>();
        await session.SendFollowUpAsync(new("attached", "see file", FollowUpMode.Queue,
            [new AttachmentReference("missing-file")]));
        await session.SendFollowUpAsync(new("plain", "also this", FollowUpMode.Queue));
        cli.Release(1);

        await events.ThroughAsync<CliRunEvent.RunEnded>();
        var failed = await events.ThroughAsync<CliRunEvent.RunEnded>();
        Assert.Equal(RunOutcome.Failed, failed.Outcome);
        Assert.Contains("missing-file", failed.Reason);
        Assert.Equal("see file", (await events.ThroughAsync<CliRunEvent.FollowUpDropped>()).Text);
        Assert.Equal("also this", (await events.ThroughAsync<CliRunEvent.FollowUpDropped>()).Text);
        Assert.Single(cli.Launches);
        Assert.Empty(events.Seen.OfType<CliRunEvent.FollowUpDelivered>());
    }

    [Theory]
    [InlineData(CliTypes.Codex, true)]
    [InlineData(CliTypes.Agy, true)]
    public async Task OtherDescriptorsUseTheOneShotFallback(string type, bool resume)
    {
        using var cli = new ScriptedCli();
        await using var session = await cli.OpenAsync(type: type);
        Assert.IsType<OneShotCliSession>(session);
        Assert.Equal(new CliSessionCapabilities(false, SteerPoint.Unknown, false, true, resume),
            session.Capabilities);
        Assert.Empty(cli.Launches);
    }

    [Theory]
    [InlineData(CliTypes.Codex, "disposed")]
    [InlineData(CliTypes.Claude, "belongs to 'codex'")]
    public async Task OpeningSessionRejectsAnInvalidLease(string cliType, string expectedError)
    {
        using var cli = new ScriptedCli();
        File.WriteAllText(Path.Combine(cli.Root, "auth.json"), "{}");
        using var lease = cli.Runner.Codex.AcquireCleanContext(cli.Root);
        if (cliType == CliTypes.Codex)
            lease.Dispose();

        var error = await Assert.ThrowsAsync<ArgumentException>(() => cli.Runner.OpenSessionAsync(new CliSessionRequest
        {
            CliType = cliType,
            WorkingDirectory = cli.Root,
            CleanContextLease = lease,
        }));
        Assert.Contains(expectedError, error.Message);
        Assert.Empty(cli.Launches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CodexPrintFallbackRetainsTheSuppliedLeaseAcrossExplicitTurns(bool leaseAtOpen)
    {
        using var cli = new ScriptedCli(new Step(), new Step());
        File.WriteAllText(Path.Combine(cli.Root, "auth.json"), "{}");
        using var lease = cli.Runner.Codex.AcquireCleanContext(cli.Root);
        await using var session = await cli.Runner.OpenSessionAsync(new CliSessionRequest
        {
            CliType = CliTypes.Codex,
            WorkingDirectory = cli.Root,
            CleanContextLease = leaseAtOpen ? lease : null,
        });

        var first = await session.StartTurnAsync(new CliTurnInput("first")
        {
            CleanContextLease = leaseAtOpen ? null : lease,
        });
        Assert.Equal(RunOutcome.Completed, (await first.Completion.WaitAsync(TestTimeout)).Outcome);
        var second = await session.StartTurnAsync(new CliTurnInput("second"));
        Assert.Equal(RunOutcome.Completed, (await second.Completion.WaitAsync(TestTimeout)).Outcome);

        Assert.Equal(new[] { lease.TempHome, lease.TempHome }, cli.Launches.Select(launch => launch.CleanHome));
        Assert.Contains(ConversationId, cli.Launches.Last().Arguments);
    }

    [Fact]
    public async Task PrintFallbackUsesTheDescriptorPromptTransportAndResumePolicy()
    {
        using var cli = new ScriptedCli(new Step(Hold: true), new Step());
        await using var session = await cli.OpenAsync(type: CliTypes.Agy, resumeId: ConversationId);
        await using var events = new SessionEvents(session);
        await session.StartTurnAsync(new CliTurnInput("first"));
        await events.ThroughAsync<CliRunEvent.SessionStarted>();
        await session.SendFollowUpAsync(new("next", "message", FollowUpMode.Queue));
        cli.Release(1);
        await events.ThroughAsync<CliRunEvent.RunEnded>();
        await events.ThroughAsync<CliRunEvent.RunEnded>();

        var delivered = Assert.Single(events.Seen.OfType<CliRunEvent.FollowUpDelivered>());
        Assert.Equal("next", delivered.Id);
        using var prompt = JsonDocument.Parse(cli.Prompt(2));
        Assert.Equal("message", prompt.RootElement.GetProperty("message").GetProperty("content").GetString());
        Assert.Contains(ConversationId, cli.Launches.Last().Arguments);
    }

    [Theory]
    [InlineData("")]
    [InlineData("initial\n")]
    public async Task SessionProcessKeepsStdinOpenAndSerializesConcurrentLineWrites(string initial)
    {
        const int lineCount = 8;
        using var cli = new ScriptedCli(new Step(ReadLines: lineCount + (initial.Length == 0 ? 0 : 1)));
        var engine = (CliRunEngine)cli.Runner.Codex;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new CliRunRequest { RunId = "interactive-pipes", Prompt = initial, WorkingDirectory = cli.Root,
            ContextMode = CliContextModes.Shared };
        using var cancel = new CancellationTokenSource(TestTimeout);
        var completion = engine.RunSessionProcessAsync(request, keepStdinOpen: true,
            evt => { if (evt is CliRunEvent.RunStarted) started.TrySetResult(); },
            () => RunStopReason.Cancelled, cancel.Token);
        try
        {
            await started.Task.WaitAsync(cancel.Token);
            var lines = Enumerable.Range(0, lineCount).Select(i => new string((char)('a' + i), 32768)).ToArray();
            var sends = lines.Select(line => Task.Run(() => engine.SendInput(request.RunId, line))).ToArray();
            Assert.All(await Task.WhenAll(sends).WaitAsync(cancel.Token), sent => Assert.True(sent));
            Assert.Equal(RunOutcome.Completed, (await completion.WaitAsync(cancel.Token)).Outcome);
            var read = cli.Lines(1);
            if (initial.Length != 0)
            {
                Assert.Equal(initial.TrimEnd('\n'), read[0]);
                read = read[1..];
            }
            Assert.Equal(lines, read.Order(StringComparer.Ordinal));
        }
        finally
        {
            cancel.Cancel();
            await completion.WaitAsync(TestTimeout);
        }
    }

    private sealed class SessionEvents(ICliSession session) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _deadline = new(TestTimeout);
        private IAsyncEnumerator<CliRunEvent>? _reader;
        public List<CliRunEvent> Seen { get; } = [];

        public async Task<T> ThroughAsync<T>() where T : CliRunEvent
        {
            while (await ReadAsync())
            {
                if (Seen[^1] is T matching)
                    return matching;
            }
            throw new InvalidOperationException($"Session ended before emitting {typeof(T).Name}.");
        }

        public async Task DrainAsync()
        {
            while (await ReadAsync()) { }
        }

        private async Task<bool> ReadAsync()
        {
            _reader ??= session.Events.GetAsyncEnumerator(_deadline.Token);
            if (!await _reader.MoveNextAsync())
                return false;
            Seen.Add(_reader.Current);
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            if (_reader is not null)
                await _reader.DisposeAsync();
            _deadline.Dispose();
        }
    }

    private sealed record Step(bool Hold = false, int ExitCode = 0, int ReadLines = 0);
    private sealed record Launch(string[] Arguments, string? CleanHome);

    private sealed class ScriptedCli : ICliProcessSpawner, IRunLogPathProvider, IUserHomeProvider, IDisposable
    {
        private readonly Step[] _steps;
        private readonly string _script;
        private int _spawnCount;

        public ScriptedCli(params Step[] steps)
        {
            _steps = steps;
            _script = Path.Combine(Root, OperatingSystem.IsWindows() ? "fake-cli.ps1" : "fake-cli.sh");
            File.WriteAllText(_script, OperatingSystem.IsWindows() ? PowerShellScript : ShellScript);
            Runner = new CliRunner(new CliOptions { Spawner = this, AllowAgentGitMutation = true },
                logPaths: this, home: this);
        }

        public string Root { get; } = Directory.CreateTempSubdirectory("car-session-").FullName;
        public CliRunner Runner { get; }
        public ConcurrentQueue<Launch> Launches { get; } = new();

        public Task<ICliSession> OpenAsync(string? resumeId = null, TimeSpan? idle = null, string type = CliTypes.Codex) =>
            Runner.OpenSessionAsync(new CliSessionRequest
            {
                CliType = type, WorkingDirectory = Root, ResumeSessionId = resumeId,
                IdleTimeout = idle ?? TimeSpan.FromMinutes(15),
            });

        public CliSpawn Spawn(ProcessStartInfo startInfo)
        {
            if (startInfo.ArgumentList.SequenceEqual(["--version"]))
                return SessionTestProcess.SpawnVersion(startInfo, "0.98.0");

            var index = Interlocked.Increment(ref _spawnCount);
            var step = _steps[index - 1];
            startInfo.Environment.TryGetValue("CODEX_HOME", out var cleanHome);
            var argv = startInfo.ArgumentList.ToArray();
            Launches.Enqueue(new Launch(argv, cleanHome));
            if (argv.Contains("--skip-trust"))
            {
                startInfo.Environment["CAR_TEST_ARGV_PROMPT"] = argv[^1];
                startInfo.Environment["CAR_TEST_INIT"] = $$"""{"type":"init","session_id":"{{ConversationId}}"}""";
                startInfo.Environment["CAR_TEST_STARTED"] = """{"type":"message","role":"assistant","content":"ready"}""";
                startInfo.Environment["CAR_TEST_COMPLETED"] = """{"type":"result","status":"success"}""";
            }
            else if (argv.Contains("-p="))
            {
                startInfo.Environment["CAR_TEST_INIT"] = $$"""{"event":"init","conversation_id":"{{ConversationId}}"}""";
                startInfo.Environment["CAR_TEST_STARTED"] = """{"event":"step_update","step_update":{"step_type":"user_input","state":"DONE"}}""";
                startInfo.Environment["CAR_TEST_COMPLETED"] = """{"event":"result","result":{"status":"SUCCESS"}}""";
            }
            else
            {
                startInfo.Environment["CAR_TEST_INIT"] = $$"""{"type":"thread.started","thread_id":"{{ConversationId}}"}""";
                startInfo.Environment["CAR_TEST_STARTED"] = """{"type":"turn.started"}""";
                startInfo.Environment["CAR_TEST_COMPLETED"] = """{"type":"turn.completed"}""";
            }
            startInfo.ArgumentList.Clear();
            if (OperatingSystem.IsWindows())
            {
                startInfo.FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "WindowsPowerShell", "v1.0", "powershell.exe");
                foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File" })
                    startInfo.ArgumentList.Add(argument);
            }
            else
            {
                startInfo.FileName = "/bin/sh";
            }
            foreach (var argument in new[] { _script, index.ToString(), step.Hold ? "hold" : "go",
                         step.ExitCode.ToString(), step.ReadLines.ToString() })
                startInfo.ArgumentList.Add(argument);
            return CliProcessSpawner.Default.Spawn(startInfo);
        }

        public void Release(int index) => File.WriteAllText(Path.Combine(Root, $"release-{index}"), "");
        public string Prompt(int index) => File.ReadAllText(Path.Combine(Root, $"prompt-{index}"));
        public string[] Lines(int index) => File.ReadAllLines(Path.Combine(Root, $"prompt-{index}"));
        public string GetRunLogDirectory(string runId) => Path.Combine(Root, runId);
        public string GetActiveJobsFile() => Path.Combine(Root, "active.json");
        public string GetUserHome() => Root;
        public string GetTempRoot() => Root;
        public void Dispose() => Directory.Delete(Root, recursive: true);

        private const string ShellScript = """
            if [ "$4" -gt 0 ]; then
              for i in $(seq "$4"); do
                IFS= read -r line || exit 99
                printf '%s\n' "$line"
              done > "prompt-$1"
            elif [ -n "${CAR_TEST_ARGV_PROMPT+x}" ]; then
              printf '%s' "$CAR_TEST_ARGV_PROMPT" > "prompt-$1"
            else
              cat > "prompt-$1"
            fi
            printf '%s\n' "$CAR_TEST_INIT"
            if [ "$3" -eq 0 ]; then printf '%s\n' "$CAR_TEST_STARTED"; fi
            while [ "$2" = hold ] && [ ! -f "release-$1" ]; do sleep 0.05; done
            if [ "$3" -eq 0 ]; then printf '%s\n' "$CAR_TEST_COMPLETED"; fi
            exit "$3"
            """;

        private const string PowerShellScript = """
            param($index, $gate, [int]$exitCode, [int]$readLines)
            $ErrorActionPreference = 'Stop'
            $path = Join-Path ([Environment]::CurrentDirectory) "prompt-$index"
            if ($readLines -gt 0) {
                $lines = for ($i = 0; $i -lt $readLines; $i++) {
                    $line = [Console]::ReadLine()
                    if ($null -eq $line) { exit 99 }
                    $line
                }
                [IO.File]::WriteAllLines($path, [string[]]$lines)
            } elseif (Test-Path Env:CAR_TEST_ARGV_PROMPT) {
                [IO.File]::WriteAllText($path, $env:CAR_TEST_ARGV_PROMPT)
            } else {
                $stream = [IO.File]::Create($path)
                try { [Console]::OpenStandardInput().CopyTo($stream) }
                finally { $stream.Dispose() }
            }
            [Console]::WriteLine($env:CAR_TEST_INIT)
            if ($exitCode -eq 0) { [Console]::WriteLine($env:CAR_TEST_STARTED) }
            while ($gate -eq 'hold' -and -not [IO.File]::Exists((Join-Path ([Environment]::CurrentDirectory) "release-$index"))) {
                Start-Sleep -Milliseconds 50
            }
            if ($exitCode -eq 0) { [Console]::WriteLine($env:CAR_TEST_COMPLETED) }
            exit $exitCode
            """;
    }
}

using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Delegation;
using CodingAgentRunner.Events;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Model;
using CodingAgentRunner.Sessions;

namespace CodingAgentRunner.Tests.Sessions;

public sealed class ClaudeCliSessionTests
{
    [Theory]
    [InlineData("steer", "synthetic", FollowUpMode.Steer, false, false)]
    [InlineData("queue", "synthetic", FollowUpMode.Queue, false, false)]
    [InlineData("interrupt", "synthetic", FollowUpMode.Queue, true, false)]
    [InlineData("interrupt-drop", "synthetic", FollowUpMode.Queue, true, true)]
    [InlineData("interrupt-drop-result-first", "synthetic", FollowUpMode.Queue, true, true)]
    [InlineData("steer", "recorded", FollowUpMode.Steer, false, false)]
    [InlineData("queue", "recorded", FollowUpMode.Queue, false, false)]
    [InlineData("interrupt", "recorded", null, true, false)]
    public async Task ReplaysNativeSession(string scenario, string kind, FollowUpMode? mode, bool interrupt, bool dropQueued)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var cli = new FakeClaude();
        var fixture = new Fixture(scenario, kind);
        await using var session = kind == "recorded"
            ? new ClaudeCliSession((CliRunEngine)cli.Runner.Claude, cli.Request(), fixture.Version)
            : await cli.OpenAsync(ct);
        await using var events = session.Events.GetAsyncEnumerator(ct);
        var systemPrompt = Path.Combine(cli.Root, "system.txt");
        File.WriteAllText(systemPrompt, "Keep replies short.");

        Assert.Equal(new CliSessionCapabilities(true, SteerPoint.ToolBoundary, true, true, true), session.Capabilities);
        var first = await session.StartTurnAsync(new CliTurnInput(fixture.NextText)
        {
            PermissionMode = CliPermissionModes.ReadOnly,
            LaunchExtensions = [CliLaunchExtension.AppendClaudeSystemPromptFile(systemPrompt)],
        }, ct);
        using var process = await cli.Launches.Reader.ReadAsync(ct);
        Assert.Equal("-p", process.Arguments[0]);
        AssertOption(process, "--input-format", "stream-json");
        AssertOption(process, "--output-format", "stream-json");
        AssertOption(process, "--model", "sonnet");
        AssertOption(process, "--append-system-prompt-file", systemPrompt);
        Assert.Contains("--verbose", process.Arguments);
        AssertOption(process, "--permission-mode", "plan");
        Assert.DoesNotContain("Start a slow tool.", process.Arguments);
        await fixture.ReplayAsync(process, ct);
        Assert.Equal(first.TurnId, (await NextAsync<CliRunEvent.ToolStarted>(events)).RunId);

        string? text = null;
        if (mode is { } followUpMode)
        {
            text = fixture.NextText;
            var accepted = await session.SendFollowUpAsync(new CliFollowUp("host-message-1", text, followUpMode), ct);
            Assert.Equal(mode == FollowUpMode.Steer ? FollowUpDelivery.Steered : FollowUpDelivery.Queued, accepted.DeliveredAs);
            await fixture.ReplayAsync(process, ct);
        }

        Task? stopped = null;
        if (interrupt)
        {
            stopped = session.InterruptAsync(new CliInterruptOptions(dropQueued, "stop button"), ct);
            await fixture.ReplayAsync(process, ct, maxFrames: 1); // request
            await process.WriteAsync("""{"type":"control_response","response":{"request_id":"other","subtype":"success"}}""", ct);
            Assert.False(stopped.IsCompleted);
            await fixture.ReplayAsync(process, ct, maxFrames: 1); // receipt or result
            Assert.False(stopped.IsCompleted);
            await fixture.ReplayAsync(process, ct); // remaining interrupt frames and any automatic turn
            await stopped;
        }

        var end = await first.Completion.WaitAsync(ct);
        Assert.Equal(interrupt ? RunOutcome.Stopped : RunOutcome.Completed, end.Outcome);
        Assert.Equal(interrupt ? RunStopReason.UserStop.ToString() : null, end.Reason);

        if (dropQueued)
        {
            var dropped = await NextAsync<CliRunEvent.FollowUpDropped>(events);
            Assert.Equal(("host-message-1", text, "stop button"), (dropped.Id, dropped.Text, dropped.Reason));
        }
        else if (mode is not null)
        {
            var delivered = mode == FollowUpMode.Steer
                ? Assert.IsType<CliRunEvent.FollowUpDelivered>(await NextAsync<CliRunEvent>(events,
                    evt => evt is CliRunEvent.FollowUpDelivered or CliRunEvent.TurnCompleted))
                : await NextAsync<CliRunEvent.FollowUpDelivered>(events);
            Assert.Equal("host-message-1", delivered.Id);
            Assert.Equal(delivered.TurnId, delivered.RunId);
            if (mode == FollowUpMode.Steer)
            {
                Assert.Equal(first.TurnId, delivered.TurnId);
                Assert.Equal(first.TurnId, (await NextAsync<CliRunEvent.TurnCompleted>(events)).RunId);
            }
            else
            {
                Assert.NotEqual(first.TurnId, delivered.TurnId);
                var queuedEnd = await NextAsync<CliRunEvent.RunEnded>(events, evt => evt.RunId == delivered.TurnId);
                Assert.Equal(RunOutcome.Completed, queuedEnd.Outcome);
            }
        }

        Assert.True(fixture.IsFinished);
        // Completion (including interrupt) leaves the same stdin open for a new explicit turn.
        var next = await session.StartTurnAsync(new CliTurnInput("Same process"), ct);
        Assert.Equal("Same process", JsonNode.Parse(await process.ReadAsync(ct))!["message"]!["content"]!.GetValue<string>());
        await process.WriteAsync("""{"type":"result","subtype":"success","is_error":false,"queued_turn_count":0}""", ct);
        Assert.Equal(RunOutcome.Completed, (await next.Completion.WaitAsync(ct)).Outcome);
        Assert.False(cli.Launches.Reader.TryRead(out _));
    }

    [Fact]
    public void RecordedFixturesContainNoPersonalSetupData()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "fixtures");
        var files = Directory.GetFiles(root, "*.recorded.jsonl", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        var personalData = new Regex(
            """mcp__|<home>|sk-ant-|[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}|"(?:plugins|skills|mcp_servers)"\s*:|[A-Z]:[\\/]+Users[\\/]+|/Users/|/home/(?!redacted[/"])""",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        foreach (var file in files)
        {
            Assert.False(personalData.IsMatch(File.ReadAllText(file)),
                $"Recorded fixture contains personal setup data: {Path.GetRelativePath(root, file)}");
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DropsOnExitAndResumesWithTheProviderId(bool? leaseAtOpen)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var cli = new FakeClaude();
        var sourceHome = Directory.CreateDirectory(Path.Combine(cli.Root, ".claude")).FullName;
        File.WriteAllText(Path.Combine(sourceHome, "settings.json"), "{}");
        File.WriteAllText(Path.Combine(sourceHome, ".credentials.json"), "{}");
        using var lease = leaseAtOpen.HasValue ? cli.Runner.Claude.AcquireCleanContext(sourceHome) : null;
        await using var session = await cli.Runner.OpenSessionAsync(cli.Request("original-resume-id") with
        {
            CleanContextLease = leaseAtOpen == true ? lease : null,
        }, ct);
        await using var events = session.Events.GetAsyncEnumerator(ct);
        var fixture = new Fixture("resume-after-exit");
        var turn = await session.StartTurnAsync(new CliTurnInput(fixture.NextText)
        {
            ContextMode = lease is null ? CliContextModes.Clean : CliContextModes.Shared,
            CleanContextLease = leaseAtOpen == false ? lease : null,
        }, ct);
        using var process = await cli.Launches.Reader.ReadAsync(ct);
        AssertOption(process, "--resume", "original-resume-id");
        Assert.NotNull(process.ConfigHome);
        if (lease is null)
            Assert.Empty(Directory.GetFileSystemEntries(process.ConfigHome));
        else
            Assert.Equal(lease.TempHome, process.ConfigHome);
        await fixture.ReplayAsync(process, ct);
        var providerId = (await NextAsync<CliRunEvent.SessionStarted>(events)).SessionId;
        var text = fixture.NextText;
        await session.SendFollowUpAsync(new CliFollowUp("unsent", text, FollowUpMode.Queue), ct);
        await fixture.ReplayAsync(process, ct, maxFrames: 1);
        process.Exit();
        var dropped = await NextAsync<CliRunEvent.FollowUpDropped>(events);
        Assert.Equal(("unsent", text, "process-exited"), (dropped.Id, dropped.Text, dropped.Reason));
        Assert.Equal(RunOutcome.Failed, (await turn.Completion.WaitAsync(ct)).Outcome);

        var resumed = await session.StartTurnAsync(new CliTurnInput(fixture.NextText), ct);
        using var replacement = await cli.Launches.Reader.ReadAsync(ct);
        AssertOption(replacement, "--resume", providerId!);
        Assert.Equal(process.ConfigHome, replacement.ConfigHome);
        await fixture.ReplayAsync(replacement, ct);
        Assert.Equal(RunOutcome.Completed, (await resumed.Completion.WaitAsync(ct)).Outcome);
        await session.DisposeAsync();
        if (lease is not null)
            Assert.False(lease.IsDisposed);
    }

    [Fact]
    public async Task LegacyVersionQueuesLocallyAndUsesAnEmptyInterruptReply()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var cli = new FakeClaude();
        var engine = (CliRunEngine)cli.Runner.Claude;
        await using var session = new ClaudeCliSession(engine, cli.Request(), "2.1.326 (Claude Code)");
        await using var events = session.Events.GetAsyncEnumerator(ct);
        Assert.Equal(new CliSessionCapabilities(false, SteerPoint.Unknown, false, true, true), session.Capabilities);
        var turn = await session.StartTurnAsync(new CliTurnInput("first"), ct);
        using var process = await cli.Launches.Reader.ReadAsync(ct);
        await process.ReadAsync(ct);
        await process.WriteAsync("""{"type":"system","subtype":"init","session_id":"legacy"}""", ct);
        var queued = await session.SendFollowUpAsync(new CliFollowUp("legacy", "queued", FollowUpMode.Steer), ct);
        Assert.Equal(new FollowUpReceipt("legacy", FollowUpDelivery.Queued, "steer-unsupported"), queued);
        var stop = session.InterruptAsync(new CliInterruptOptions(), ct);
        var request = JsonNode.Parse(await process.ReadAsync(ct))!;
        Assert.Equal("interrupt", request["request"]!["subtype"]!.GetValue<string>());
        await process.WriteAsync("""{"type":"result","subtype":"error_during_execution","is_error":true}""", ct);
        await NextAsync<CliRunEvent.TurnFailed>(events);
        Assert.False(stop.IsCompleted);
        await process.WriteAsync($$$"""
            {"type":"control_response","response":{"subtype":"success","request_id":{{{request["request_id"]!.ToJsonString()}}}}}
            """, ct);
        await stop;
        Assert.Equal(RunStopReason.UserStop.ToString(), (await turn.Completion.WaitAsync(ct)).Reason);

        var next = JsonNode.Parse(await process.ReadAsync(ct))!.AsObject();
        Assert.Equal("queued", next["message"]!["content"]!.GetValue<string>());
        Assert.False(next.ContainsKey("priority"));
        await process.WriteAsync("""{"type":"result","subtype":"success","is_error":false}""", ct);
        Assert.Equal("legacy", (await NextAsync<CliRunEvent.FollowUpDelivered>(events)).Id);
        Assert.False(cli.Launches.Reader.TryRead(out _));
    }

    [Fact]
    public async Task ReportedQueueDepthKeepsTheSessionBusyThroughAnAutomaticTurn()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var cli = new FakeClaude();
        await using var session = await cli.OpenAsync(ct);
        await using var events = session.Events.GetAsyncEnumerator(ct);
        var first = await session.StartTurnAsync(new CliTurnInput("first"), ct);
        using var process = await cli.Launches.Reader.ReadAsync(ct);
        await process.ReadAsync(ct);
        // A message queued by the CLI itself has no runner follow-up ID.
        await process.WriteAsync("""{"type":"result","subtype":"success","is_error":false,"queued_turn_count":1}""", ct);
        await first.Completion.WaitAsync(ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StartTurnAsync(new CliTurnInput("too early"), ct));
        await process.WriteAsync("""{"type":"result","subtype":"success","is_error":false,"queued_turn_count":0}""", ct);
        var next = await NextAsync<CliRunEvent.RunEnded>(events, evt => evt.RunId != first.TurnId);
        Assert.Equal(RunOutcome.Completed, next.Outcome);
        Assert.False(cli.Launches.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedResultConsumesAMessageListedInTheReceipt(bool includeQueueCount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var cli = new FakeClaude();
        await using var session = await cli.OpenAsync(ct);
        await using var events = session.Events.GetAsyncEnumerator(ct);

        var accepted = await session.SendFollowUpAsync(new CliFollowUp("first", "start", FollowUpMode.Queue), ct);
        Assert.Equal(FollowUpDelivery.NewTurn, accepted.DeliveredAs);
        using var process = await cli.Launches.Reader.ReadAsync(ct);
        var uuid = JsonNode.Parse(await process.ReadAsync(ct))!["uuid"]!.GetValue<string>();
        await process.WriteAsync("""
            {"type":"system","subtype":"init","session_id":"prewait","capabilities":["interrupt_receipt_v1"]}
            """, ct);
        var started = await NextAsync<CliRunEvent.SessionStarted>(events);
        var stopping = session.InterruptAsync(new CliInterruptOptions(), ct);
        var requestId = JsonNode.Parse(await process.ReadAsync(ct))!["request_id"]!.GetValue<string>();
        await process.WriteAsync(JsonSerializer.Serialize(new
        {
            type = "control_response",
            response = new { request_id = requestId, subtype = "success", response = new { still_queued = new[] { uuid } } },
        }), ct);

        var result = new JsonObject
        {
            ["type"] = "result",
            ["subtype"] = "error_during_execution",
            ["is_error"] = true,
            ["user_message_uuids"] = new JsonArray(JsonValue.Create(uuid)),
        };
        if (includeQueueCount)
            result["queued_turn_count"] = 0;
        await process.WriteAsync(result.ToJsonString(), ct);

        await stopping;
        var delivered = await NextAsync<CliRunEvent.FollowUpDelivered>(events);
        Assert.Equal(("first", started.RunId), (delivered.Id, delivered.TurnId));
        var stopped = await NextAsync<CliRunEvent.RunEnded>(events);
        Assert.Equal(RunOutcome.Stopped, stopped.Outcome);

        // The acknowledged UUID cannot keep the session busy after the result.
        var next = await session.StartTurnAsync(new CliTurnInput("next explicit turn"), ct);
        Assert.Equal("next explicit turn", JsonNode.Parse(await process.ReadAsync(ct))!["message"]!["content"]!.GetValue<string>());
        await process.WriteAsync("""{"type":"result","subtype":"success","is_error":false}""", ct);
        Assert.Equal(RunOutcome.Completed, (await next.Completion.WaitAsync(ct)).Outcome);
        Assert.False(cli.Launches.Reader.TryRead(out _));
    }

    private static void AssertOption(FakeProcess process, string option, string value)
    {
        var index = Array.IndexOf(process.Arguments, option);
        Assert.True(index >= 0, $"Expected {option}");
        Assert.Equal(value, process.Arguments[index + 1]);
    }

    private static async Task<T> NextAsync<T>(IAsyncEnumerator<CliRunEvent> events, Predicate<T>? match = null)
        where T : CliRunEvent
    {
        while (await events.MoveNextAsync())
            if (events.Current is T evt && (match is null || match(evt)))
                return evt;
        throw new InvalidOperationException($"Session closed before {typeof(T).Name}.");
    }

    private sealed class Fixture
    {
        private readonly Queue<JsonObject> _frames;
        private readonly Dictionary<string, string> _ids = new();

        public Fixture(string scenario, string kind = "synthetic")
        {
            var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "fixtures", "claude",
                $"{scenario}.{kind}.jsonl"));
            var header = JsonNode.Parse(lines[0])!;
            Assert.Equal("claude", header["cli"]!.GetValue<string>());
            Assert.Equal(kind, header["kind"]!.GetValue<string>());
            Version = header["version"]!.GetValue<string>();
            _frames = new Queue<JsonObject>(lines.Skip(1).Select(line => JsonNode.Parse(line)!.AsObject()));
        }

        public string Version { get; }
        public bool IsFinished => _frames.Count == 0;
        public string NextText => _frames.Peek()["msg"]!["message"]!["content"]!.GetValue<string>();

        public async Task ReplayAsync(FakeProcess process, CancellationToken ct, int maxFrames = int.MaxValue)
        {
            for (var index = 0; index < maxFrames && _frames.TryPeek(out var frame); index++)
            {
                var inbound = frame["dir"]!.GetValue<string>() == "in";
                if (inbound && index != 0)
                    break;
                _frames.Dequeue();
                var msg = frame["msg"]!;
                if (inbound)
                {
                    var written = JsonNode.Parse(await process.ReadAsync(ct))!;
                    var key = msg["type"]!.GetValue<string>() == "user" ? "uuid" : "request_id";
                    var id = written[key]!.GetValue<string>();
                    Assert.True(Guid.TryParseExact(id, "D", out _));
                    _ids.Add(msg[key]!.GetValue<string>(), id);
                    Assert.True(JsonNode.DeepEquals(Remap(msg), written), $"Expected {Remap(msg)} but got {written}");
                }
                else
                    await process.WriteAsync(Remap(msg).ToJsonString(), ct);
            }
        }

        private JsonNode Remap(JsonNode node) => node switch
        {
            JsonObject obj => new JsonObject(obj.Select(entry =>
                KeyValuePair.Create(entry.Key, entry.Value is null ? null : Remap(entry.Value)))),
            JsonArray array => new JsonArray(array.Select(item => item is null ? null : Remap(item)).ToArray()),
            JsonValue value when value.TryGetValue<string>(out var text) && _ids.TryGetValue(text, out var actual)
                => JsonValue.Create(actual),
            _ => node.DeepClone(),
        };
    }

    private sealed class FakeClaude : ICliProcessSpawner, IRunLogPathProvider, IUserHomeProvider, IDisposable
    {
        public FakeClaude()
        {
            Runner = new CliRunner(new CliOptions
            {
                ClaudePath = "dotnet", Spawner = this, AllowAgentGitMutation = true,
                Delegation = new DelegationOptions { Enabled = false },
            }, logPaths: this, home: this);
        }

        public string Root { get; } = Directory.CreateTempSubdirectory("car-claude-session-").FullName;
        public CliRunner Runner { get; }
        public Channel<FakeProcess> Launches { get; } = Channel.CreateUnbounded<FakeProcess>();
        public CliSessionRequest Request(string? resume = null) => new()
        {
            CliType = CliTypes.Claude, WorkingDirectory = Root, Model = "sonnet", ResumeSessionId = resume,
        };
        public Task<ICliSession> OpenAsync(CancellationToken ct, string? resume = null) =>
            Runner.OpenSessionAsync(Request(resume), ct);

        public CliSpawn Spawn(ProcessStartInfo startInfo)
        {
            Assert.True(startInfo.RedirectStandardInput);
            var (remote, local) = OpenPipe();
            var placeholder = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/cat",
                UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true,
            };
            if (OperatingSystem.IsWindows())
            {
                placeholder.ArgumentList.Add("/d");
                placeholder.ArgumentList.Add("/c");
                placeholder.ArgumentList.Add("set /p CAR_TEST_HOLD=");
            }
            var process = Process.Start(placeholder)!;
            startInfo.Environment.TryGetValue("CLAUDE_CONFIG_DIR", out var configHome);
            Launches.Writer.TryWrite(new FakeProcess(process, remote, startInfo.ArgumentList.ToArray(), configHome));
            return new CliSpawn(process, local, new StreamReader(local), new StreamReader(Stream.Null));
        }

        private static (NamedPipeServerStream, NamedPipeClientStream) OpenPipe()
        {
            var name = $"car-test-{Guid.NewGuid():N}";
            var remote = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
            var local = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            var connected = remote.WaitForConnectionAsync();
            local.Connect(5000);
            connected.GetAwaiter().GetResult();
            return (remote, local);
        }

        public string GetRunLogDirectory(string runId) => Path.Combine(Root, runId);
        public string GetActiveJobsFile() => Path.Combine(Root, "active.json");
        public string GetTempRoot() => Root;
        public string GetUserHome() => Root;
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private sealed class FakeProcess(Process process, Stream remote, string[] arguments, string? configHome) : IDisposable
    {
        private readonly StreamReader _reader = new(remote, leaveOpen: true);
        private readonly StreamWriter _writer = new(remote, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        private bool _disposed;

        public string[] Arguments { get; } = arguments;
        public string? ConfigHome { get; } = configHome;
        public async Task<string> ReadAsync(CancellationToken ct) => (await _reader.ReadLineAsync(ct))!;
        public Task WriteAsync(string line, CancellationToken ct) => _writer.WriteLineAsync(line.AsMemory(), ct);
        public void Exit()
        {
            process.Kill();
            Dispose();
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _reader.Dispose();
            _writer.Dispose();
            remote.Dispose();
        }
    }
}

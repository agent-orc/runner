using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Attachments;
using CodingAgentRunner.Delegation;
using CodingAgentRunner.Events;
using CodingAgentRunner.Execution.Hardening;
using CodingAgentRunner.Execution.Logging;
using CodingAgentRunner.Model;
using CodingAgentRunner.Quota;

namespace CodingAgentRunner.Execution;

/// <summary>
/// The one spawn engine for every CLI — parameterized by a <see cref="CliDescriptor"/>
/// rather than subclassed. It owns the lifecycle a run goes through (resolve binary
/// &#8594; harden environment &#8594; install the git guard &#8594; spawn &#8594; stream
/// stdout/stderr &#8594; map lines to typed <see cref="CliRunEvent"/>s &#8594; classify
/// the exit) and reads every CLI-specific bit — the argv, the optional stdin payload,
/// the frame parser, the capabilities, the clean-context recipe — from the descriptor.
///
/// <para>
/// <b>internal sealed</b> on purpose: a consumer cannot subclass or even name the
/// engine; it sees only <see cref="ICliDriver"/> / <see cref="ICliCatalog"/> /
/// <see cref="CliDescriptor"/>. Adding a CLI is a descriptor in the catalog, not an
/// override here.
/// </para>
/// </summary>
internal sealed class CliRunEngine : ICliDriver
{
    private readonly CliDescriptor _descriptor;

    // Per-run tracking, keyed by CliRunRequest.RunId.
    private readonly ConcurrentDictionary<string, ProcInfo> _processes = new();
    // Run ids with an active StreamAsync pull-stream — one per run (push events still multiplex).
    private readonly ConcurrentDictionary<string, byte> _streaming = new();
    // A restart after a quota wait appends to the existing log instead of erasing
    // the first attempt's diagnostic output.
    private readonly ConcurrentDictionary<string, byte> _quotaRestarts = new();
    // Run ids between the start of StartCoreAsync and their registration in _processes.
    private readonly ConcurrentDictionary<string, StartReservation> _starting = new();

    /// <summary>Consumer configuration (paths, git-guard, hardening).</summary>
    private CliOptions Options { get; }

    /// <summary>Diagnostics logger (never null; defaults to a no-op).</summary>
    private ILogger Logger { get; }

    /// <summary>Where per-run output logs are written.</summary>
    private IRunLogPathProvider LogPaths { get; }

    /// <summary>User-home / temp-root provider for clean-context homes.</summary>
    private IUserHomeProvider Home { get; }

    /// <summary>Create the engine for one CLI descriptor with consumer-supplied configuration and providers.</summary>
    public CliRunEngine(
        CliDescriptor descriptor,
        CliOptions? options = null,
        ILogger? logger = null,
        IRunLogPathProvider? logPaths = null,
        IUserHomeProvider? home = null)
    {
        _descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        Options = options ?? new CliOptions();
        Logger = logger ?? NullLogger.Instance;
        Home = home ?? new DefaultUserHomeProvider();
        LogPaths = logPaths ?? new DefaultRunLogPathProvider(Home);
    }

    /// <inheritdoc />
    public string CliType => _descriptor.CliType;

    /// <inheritdoc />
    public string GetCliPath() => _descriptor.GetCliPath(Options);

    /// <inheritdoc />
    public bool SupportsCleanContext => _descriptor.SupportsCleanContext;

    /// <inheritdoc />
    public CliCleanContextLease AcquireCleanContext() => AcquireCleanContext(seedFromUserHome: true);

    /// <inheritdoc />
    public CliCleanContextLease AcquireCleanContext(string sourceHome)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceHome);
        return AcquireCleanContext(seedFromUserHome: false, sourceHome: sourceHome);
    }

    // Interactive Claude uses the vendor's sign-in in whichever CLI context
    // the caller selected. A new isolated home starts without imported files.
    internal CliCleanContextLease AcquireUnseededCleanContext() => AcquireCleanContext(seedFromUserHome: false);

    private CliCleanContextLease AcquireCleanContext(bool seedFromUserHome, string? sourceHome = null)
    {
        if (_descriptor.CleanContext is not { } spec)
            throw new InvalidOperationException($"{CliType} does not support clean contexts.");

        var userHome = seedFromUserHome ? Home.GetUserHome() : null;
        return CleanContextPreparer.PrepareFromSpec(CliType, spec, userHome, Logger, sourceHome)
            ?? throw new InvalidOperationException($"Could not prepare a clean context for {CliType}.");
    }

    /// <inheritdoc />
    public CliCapabilities Capabilities(string? model) => _descriptor.Capabilities(model);

    /// <inheritdoc />
    public bool IsCompatibleSessionId(string? sessionId) => _descriptor.CanResumeSessionId(sessionId);

    private static string? NormalizeModel(string? model) => string.IsNullOrWhiteSpace(model) ? null : model.Trim();

    // ── Events ──────────────────────────────────────────────────────────

    /// <inheritdoc />
    public event Action<string, CliOutputLine>? OnOutput;
    /// <inheritdoc />
    public event Action<string, CliRunInfo>? OnStarted;
    /// <inheritdoc />
    public event Action<string, CliRunInfo>? OnFinished;
    /// <inheritdoc />
    public event Action<string, CliRunEvent>? OnRunEvent;

    private void RaiseRunEvent(string runId, CliRunEvent evt, SessionProcessRun? session = null)
    {
        if (session is not null)
        {
            session.Observe(evt);
            return;
        }
        Raise(OnRunEvent, runId, evt, nameof(OnRunEvent));
    }

    /// <summary>
    /// Call each subscriber on its own, so one that throws neither hides the event from
    /// the subscribers after it (the StreamAsync funnel, quota wiring, the UI) nor
    /// reaches the engine.
    /// </summary>
    private void Raise<T>(Action<string, T>? handlers, string runId, T arg, string eventName)
    {
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action<string, T>)handler)(runId, arg); }
            catch (Exception ex) { Logger.LogWarning(ex, "{Event} subscriber threw for {RunId}", eventName, runId); }
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<CliRunEvent> StreamAsync(
        CliRunRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var runId = request.RunId;

        if (!_streaming.TryAdd(runId, 0))
            throw new InvalidOperationException(
                $"A StreamAsync is already active for run '{runId}'. Use OnRunEvent to fan out to multiple consumers.");

        var channel = Channel.CreateUnbounded<CliRunEvent>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

        void Funnel(string id, CliRunEvent evt)
        {
            if (id != runId) return;                                  // multiplex filter
            channel.Writer.TryWrite(evt);
            if (evt is CliRunEvent.RunEnded)
                channel.Writer.TryComplete();                        // terminal → close stream
        }

        OnRunEvent += Funnel;
        try
        {
            var (_, error) = await StartAsync(request, ct).ConfigureAwait(false);
            if (error is not null)
                channel.Writer.TryComplete(new InvalidOperationException(error));

            await foreach (var evt in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return evt;
        }
        finally
        {
            OnRunEvent -= Funnel;
            channel.Writer.TryComplete();
            _streaming.TryRemove(runId, out _);
            if (ct.IsCancellationRequested) Stop(runId, RunStopReason.UserStop);
        }
    }

    // ── Availability ────────────────────────────────────────────────────

    /// <inheritdoc />
    public bool IsAvailable() => TestCliPath().Available;

    /// <inheritdoc />
    public (bool Available, string? Version, string Path) TestCliPath(string? path = null)
    {
        // A CLI with a non-standard probe supplies its own.
        if (_descriptor.ProbeCliPath is { } probe) return probe(Options, path);

        var target = string.IsNullOrWhiteSpace(path) ? _descriptor.GetCliPath(Options) : path!;
        string resolved;
        try { resolved = BinaryResolver.ResolveExecutable(target); }
        catch { resolved = target; }

        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = resolved,
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return (false, null, resolved);
            if (!p.WaitForExit(8000)) { try { p.Kill(entireProcessTree: true); } catch { } return (false, null, resolved); }
            var version = p.StandardOutput.ReadToEnd().Trim();
            return (p.ExitCode == 0, string.IsNullOrWhiteSpace(version) ? null : version, resolved);
        }
        catch
        {
            return (false, null, resolved);
        }
    }

    /// <inheritdoc />
    public async Task<PreSpawnHealthResult> EnsureHealthyAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_descriptor.EnsureHealthy is not { } health)
            return PreSpawnHealthResult.Healthy();

        return await health(new PreSpawnHealthContext(() => TestCliPath(), Logger), ct).ConfigureAwait(false);
    }

    // ── Test hook ───────────────────────────────────────────────────────

    /// <summary>
    /// Test hook: build the launch spec from the request as <see cref="StartAsync"/>
    /// would (model + thinking normalized). The prompt is taken verbatim — the
    /// augmentations <see cref="StartAsync"/> applies first (attachment paths, the
    /// delegation block) touch the filesystem, so they stay out of this hook.
    /// </summary>
    internal LaunchSpec BuildLaunchForTest(CliRunRequest request)
    {
        var model = NormalizeModel(request.Model);
        var thinking = CliThinkingLevels.Normalize(_descriptor.CliType, model, request.ThinkingLevel);
        return _descriptor.BuildLaunch(new CliLaunchContext(request, _descriptor.GetCliPath(Options), model, thinking, Logger)
        {
            ClaudePromptTransport = Options.ClaudePromptTransport,
            LaunchExtensions = request.LaunchExtensions ?? [],
        });
    }

    private ChildHandle SpawnChild(ProcessStartInfo psi)
    {
        // A consumer can decorate CAR's default through CliProcessSpawner, while a
        // custom spawner (for example a Windows PTY) still owns its launch mechanism.
        var s = (Options.Spawner ?? CliProcessSpawner.Default).Spawn(psi);
        return new ChildHandle(s.Process, s.Stdin, s.Stdout, s.Stderr, s.KillOverride);
    }

    private ProcessStartInfo PrepareStartInfo(CliRunRequest request, LaunchSpec launch,
        CliCleanContextLease? activeCleanContext, bool redirectStdin)
    {
        var psi = new ProcessStartInfo
        {
            FileName = launch.Executable,
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in launch.Argv) psi.ArgumentList.Add(a);

        psi.RedirectStandardInput = redirectStdin;

        EnvironmentHardening.Apply(psi, Options.Hardening, Options.EnvironmentOverrides);
        if (request.ExtraEnvironment is not null)
            foreach (var kv in request.ExtraEnvironment) psi.Environment[kv.Key] = kv.Value;
        foreach (var kv in launch.EnvironmentOverrides) psi.Environment[kv.Key] = kv.Value;

        if (activeCleanContext != null)
        {
            foreach (var kv in activeCleanContext.EnvOverrides) psi.Environment[kv.Key] = kv.Value;
            Logger.LogInformation("{Cli} clean context for {RunId}: isolated home at {Home}", CliType, request.RunId, activeCleanContext.TempHome);
        }

        AgentGitCommandGuard.Apply(psi, Options.GitGuard, Options.AllowAgentGitMutation, Logger);

        return psi;
    }

    internal ChildHandle SpawnCodexAppServer(CliRunRequest request)
    {
        ValidateLaunchOptions(request);
        var model = NormalizeModel(request.Model);
        var thinking = CliThinkingLevels.Normalize(CliType, model, request.ThinkingLevel);
        var launch = BuiltInDescriptors.BuildCodexAppServerLaunch(
            new CliLaunchContext(request, GetCliPath(), model, thinking, Logger));
        return SpawnChild(PrepareStartInfo(request, launch, request.CleanContextLease, redirectStdin: true));
    }

    internal ChildHandle SpawnAntigravityAcp(CliRunRequest request)
    {
        var launch = BuiltInDescriptors.BuildAntigravityAcpLaunch(
            new CliLaunchContext(request, GetCliPath(), null, null, Logger));
        return SpawnChild(PrepareStartInfo(request, launch, request.CleanContextLease, redirectStdin: true));
    }

    internal async Task ReleaseSessionChildAsync(ChildHandle child, RunStopReason reason)
    {
        try
        {
            StopSessionChild(child, reason);
            await AwaitSessionExitAsync(child.Process).ConfigureAwait(false);
        }
        finally { DisposeSessionChild(child); }
    }

    // ── Start ───────────────────────────────────────────────────────────

    /// <inheritdoc />
    public Task<(CliRunInfo? Run, string? Error)> StartAsync(CliRunRequest request, CancellationToken ct = default)
        => StartCoreAsync(request, ct);

    internal async Task<CliRunEvent.RunEnded> RunSessionProcessAsync(
        CliRunRequest request, bool keepStdinOpen, Action<CliRunEvent> publish,
        Func<RunStopReason> stopReason, CancellationToken ct, ClaudeSessionTransport? claude = null)
    {
        var session = new SessionProcessRun(keepStdinOpen, publish, stopReason, claude);
        var (_, error) = await StartCoreAsync(request, ct, session).ConfigureAwait(false);
        if (error is not null)
            return new CliRunEvent.RunEnded(RunOutcome.Failed, error, null, 0) { RunId = request.RunId };
        return await session.Completion.Task.ConfigureAwait(false);
    }

    internal Task<(PreparedAttachments? Prepared, string? Error)> PrepareAttachmentsAsync(
        CliRunRequest request, CancellationToken ct) =>
        AttachmentPreparation.PrepareAsync(request, Options.AttachmentResolver, Logger, ct);

    internal void ValidateLaunchOptions(CliRunRequest request)
    {
        if (LaunchOptionsError(request) is { } error)
            throw new InvalidOperationException(error);
    }

    private string? LaunchOptionsError(CliRunRequest request)
    {
        if (request.Tuning is not null)
            foreach (var kv in request.Tuning)
                if (string.IsNullOrWhiteSpace(kv.Key))
                    return "Tuning keys cannot be empty.";
        return CleanContextLeaseError(request.CleanContextLease)
            ?? CliLaunchExtensions.Validate(CliType, request.LaunchExtensions);
    }

    internal string? CleanContextLeaseError(CliCleanContextLease? suppliedLease)
    {
        if (suppliedLease is not null)
        {
            if (suppliedLease.IsDisposed)
                return "CleanContextLease has already been disposed.";
            if (!string.Equals(suppliedLease.CliType, CliType, StringComparison.OrdinalIgnoreCase))
                return $"CleanContextLease belongs to '{suppliedLease.CliType}', not '{CliType}'.";
        }
        return null;
    }

    private async Task<(CliRunInfo? Run, string? Error)> StartCoreAsync(
        CliRunRequest request, CancellationToken ct, SessionProcessRun? session = null,
        StartReservation? reserved = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.RunId))
            return (null, "RunId must be a non-empty id, unique per live run.");
        if (string.IsNullOrWhiteSpace(request.WorkingDirectory) || !Directory.Exists(request.WorkingDirectory))
            return (null, $"WorkingDirectory does not exist: '{request.WorkingDirectory}'.");
        if (LaunchOptionsError(request) is { } launchError)
            return (null, launchError);

        // Reserve the id before the first await: two overlapping starts would otherwise
        // both pass the check below and spawn two children under one id.
        // A quota restart arrives with the id already reserved.
        var reservation = reserved ?? new StartReservation();
        if (reserved is null && !_starting.TryAdd(request.RunId, reservation))
            return (null, $"{CliType} run already in flight for '{request.RunId}'");
        try
        {
            if (_processes.TryGetValue(request.RunId, out var existing))
            {
                // A run in a quota wait has no live process but is still in flight.
                if (!SafeHasExited(existing.Process) || existing.Execution.Status == "waiting")
                    return (null, $"{CliType} run already in flight for '{request.RunId}'");
                _processes.TryRemove(request.RunId, out _);
            }

            return await StartReservedAsync(request, reservation, ct, session).ConfigureAwait(false);
        }
        finally
        {
            // LaunchAsync releases the id once the run is registered; this covers every
            // early return and exception. Removing by value leaves a later reservation alone.
            _starting.TryRemove(new KeyValuePair<string, StartReservation>(request.RunId, reservation));
        }
    }

    private async Task<(CliRunInfo? Run, string? Error)> StartReservedAsync(
        CliRunRequest request, StartReservation reservation, CancellationToken ct, SessionProcessRun? session)
    {
        var (preparedAttachments, attachmentError) = await PrepareAttachmentsAsync(request, ct)
            .ConfigureAwait(false);
        if (attachmentError is not null)
            return (null, attachmentError);

        var launchRequest = preparedAttachments!.Request;
        var sessionLogDir = session is null ? null : LogPaths.GetRunLogDirectory(request.RunId);

        // Cheap-subagent delegation is run configuration, not an API: the runner puts
        // the agent definitions where the CLI looks for them and tells the prompt they
        // exist. The CLI does the spawning. Materialization is per run and reversed at
        // run end, so a workspace is left as it was found.
        SubagentMaterialization? subagents = null;
        if (_descriptor.Subagents is { } subagentSpec)
        {
            try
            {
                subagents = SubagentMaterializer.Prepare(
                    CliType, subagentSpec, request.WorkingDirectory, Options.Delegation, Logger);
            }
            catch (Exception ex)
            {
                // Delegation is an economy measure; a run must never fail over it.
                Logger.LogWarning(ex, "Subagent materialization threw for {Cli} {RunId}; running without delegation", CliType, request.RunId);
            }

            if (subagents is not null
                && subagentSpec.AdvertiseInPrompt
                && DelegationContextBlock.Compose(
                    launchRequest.Prompt, subagents, request.WorkingDirectory, Options.Delegation, Logger) is { } augmented)
            {
                launchRequest = launchRequest with { Prompt = augmented };
            }
        }

        try
        {
            return await LaunchAsync(request, launchRequest, preparedAttachments.Files, subagents,
                sessionLogDir, session, reservation, ct).ConfigureAwait(false);
        }
        catch when (session is not null)
        {
            subagents?.Dispose();
            throw;
        }
    }

    private async Task<(CliRunInfo? Run, string? Error)> LaunchAsync(
        CliRunRequest request, CliRunRequest launchRequest, IReadOnlyList<ResolvedAttachment> attachments,
        SubagentMaterialization? subagents, string? sessionLogDir, SessionProcessRun? session,
        StartReservation reservation, CancellationToken ct)
    {
        var health = await EnsureHealthyAsync(ct).ConfigureAwait(false);
        if (!health.IsHealthy)
        {
            Logger.LogError("Pre-spawn health check failed for {Cli} ({RunId}): {Error}", CliType, request.RunId, health.Error);
            subagents?.Dispose();
            return (null, $"{CliType} CLI not available: {health.Error}");
        }

        var model = NormalizeModel(request.Model);
        var thinking = CliThinkingLevels.Normalize(CliType, model, request.ThinkingLevel);

        var context = new CliLaunchContext(launchRequest, _descriptor.GetCliPath(Options), model, thinking, Logger)
        {
            Attachments = attachments,
            ClaudePromptTransport = Options.ClaudePromptTransport,
            LaunchExtensions = request.LaunchExtensions ?? [],
        };
        var launch = session?.Claude is null
            ? _descriptor.BuildLaunch(context)
            : BuiltInDescriptors.BuildClaudeLaunch(context, interactive: true);

        CliCleanContextLease? cleanContext = null;
        var activeCleanContext = request.CleanContextLease;
        if (activeCleanContext is null && CliContextModes.Normalize(request.ContextMode) == CliContextModes.Clean && _descriptor.CleanContext is { } cleanSpec)
        {
            cleanContext = CleanContextPreparer.PrepareFromSpec(CliType, cleanSpec, Home.GetUserHome(), Logger);
            activeCleanContext = cleanContext;
        }
        var stdinPayload = launch.StdinPayload;
        ChildHandle? child = null;
        try
        {
            var psi = PrepareStartInfo(request, launch, activeCleanContext,
                session?.KeepStdinOpen == true || !string.IsNullOrEmpty(stdinPayload));
            if (session is not null)
                ct.ThrowIfCancellationRequested();
            child = SpawnChild(psi);
            if (session is not null && psi.RedirectStandardInput && ReferenceEquals(child.Stdin, Stream.Null))
                throw new IOException("The CLI process has no stdin pipe.");
            if (!string.IsNullOrEmpty(stdinPayload))
            {
                using var cancelWrite = session is null ? default
                    : ct.Register(() => StopSessionChild(child, session.StopReason()));
                try
                {
                    var bytes = Encoding.UTF8.GetBytes(stdinPayload);
                    await child.Stdin.WriteAsync(bytes, ct).ConfigureAwait(false);
                    await child.Stdin.FlushAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (session is null)
                {
                    Logger.LogWarning(ex, "Failed to write stdin payload for {Cli} {RunId}", CliType, request.RunId);
                }
                finally
                {
                    if (session?.KeepStdinOpen != true)
                    {
                        try { child.Stdin.Close(); } catch { }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (session is null)
                Logger.LogError(ex, "Failed to start {Cli} CLI for {RunId}", CliType, request.RunId);
            try
            {
                if (session is not null && child is not null)
                {
                    StopSessionChild(child, session.StopReason());
                    try { await AwaitSessionExitAsync(child.Process).ConfigureAwait(false); }
                    finally { DisposeSessionChild(child); }
                }
            }
            finally
            {
                cleanContext?.Dispose();
                subagents?.Dispose();
            }
            if (session is not null)
            {
                ct.ThrowIfCancellationRequested();
                Logger.LogError(ex, "Failed to start {Cli} CLI for {RunId}", CliType, request.RunId);
            }
            return (null, $"Failed to start {CliType} CLI: {ex.Message}");
        }

        var process = child.Process;
        var run = new CliRunInfo
        {
            RunId = request.RunId,
            ProcessId = SafePid(process),
            StartedAt = DateTime.UtcNow,
            Status = "running",
            Model = model,
            ThinkingLevel = thinking,
            CleanContextHome = activeCleanContext?.TempHome,
            Subagents = subagents?.Available.Select(a => a.Name).ToList() ?? [],
        };

        var logDir = sessionLogDir ?? LogPaths.GetRunLogDirectory(request.RunId);
        var info = new ProcInfo(process, run, request)
        {
            Parse = _descriptor.CreateRunParser?.Invoke() ?? _descriptor.Parse,
            InterruptResult = _descriptor.InterruptGracePeriod.HasValue
                ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null,
            OutputLog = new RunLogStore(logDir),
            ChildStdin = child.Stdin,
            KillOverride = child.KillOverride,
            CleanContext = cleanContext,
            Subagents = subagents,
            LastStreamedAt = run.StartedAt,
            Session = session,
            SessionChild = session is null ? null : child,
            InputGate = session?.KeepStdinOpen == true ? new object() : null,
        };
        if (!_quotaRestarts.TryRemove(request.RunId, out _))
        {
            try { info.OutputLog.Reset(); }
            catch (Exception ex) { Logger.LogWarning(ex, "Failed to reset output log dir {Path}", logDir); }
        }
        _processes[request.RunId] = info;
        // From here Stop finds the run in _processes; a stop requested during the
        // start is applied once the run is fully wired below.
        var pendingStop = reservation.HandOff();
        _starting.TryRemove(new KeyValuePair<string, StartReservation>(request.RunId, reservation));

        if (session is null)
        {
            Raise(OnStarted, request.RunId, run, nameof(OnStarted));
        }
        RaiseRunEvent(request.RunId, new CliRunEvent.RunStarted(run.ProcessId, CliType, model) { RunId = request.RunId }, session);

        Logger.LogInformation("Started {Cli} CLI for {RunId} (PID {Pid}) in {Cwd}", CliType, request.RunId, run.ProcessId, request.WorkingDirectory);

        var startedLine = new CliOutputLine
        {
            Timestamp = DateTime.UtcNow,
            Stream = "system",
            Text = $"[runner] Started {CliType} CLI (PID {run.ProcessId})"
                   + (string.IsNullOrWhiteSpace(model) ? "" : $", model={model}")
                   + (string.IsNullOrWhiteSpace(thinking) ? "" : $", thinking={thinking}")
                   + (string.IsNullOrWhiteSpace(request.ResumeSessionId) ? "" : " (resume)"),
        };
        lock (info.OutputBuffer) info.OutputBuffer.Add(startedLine);
        info.OutputLog.Append(startedLine);
        if (session is null)
            Raise(OnOutput, request.RunId, startedLine, nameof(OnOutput));

        // Keep the pipes open on cancellation so an interrupt result can be observed.
        var readToken = info.InterruptResult is null && session is null ? ct : CancellationToken.None;
        info.StdoutReadTask = ReadStreamAsync(request.RunId, child.Stdout, "stdout", info, readToken);
        info.StderrReadTask = ReadStreamAsync(request.RunId, child.Stderr, "stderr", info, readToken);
        _ = MonitorProcessAsync(request.RunId, process, info, ct, launchRequest.Prompt);

        if (pendingStop is { } stopReason)
        {
            Logger.LogInformation("Applying a stop requested during the start of {Cli} {RunId}", CliType, request.RunId);
            Stop(request.RunId, stopReason);
        }

        return (run, null);
    }

    // ── Stream + monitor ────────────────────────────────────────────────

    private async Task ReadStreamAsync(string runId, StreamReader reader, string stream, ProcInfo info, CancellationToken ct)
    {
        var streamKind = CliStreamKinds.Parse(stream);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null) break;

                // One line that cannot be handled must never end the reader: a stopped
                // reader loses every later event and blocks the child on a full pipe.
                try { HandleLine(runId, line, stream, streamKind, info); }
                catch (Exception ex) { Logger.LogWarning(ex, "Handling a {Stream} line threw for {Cli} {RunId}; continuing with the next line", stream, CliType, runId); }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error reading {Stream} for {Cli} {RunId}", stream, CliType, runId);
        }
    }

    private void HandleLine(string runId, string line, string stream, CliStreamKind streamKind, ProcInfo info)
    {
        var raw = new CliOutputLine { Timestamp = DateTime.UtcNow, Stream = stream, Text = line };

        var silence = Math.Max(0, (DateTime.UtcNow - info.LastStreamedAt).TotalSeconds);
        info.OutputLog.Append(raw);
        info.LastStreamedAt = DateTime.UtcNow;

        if (info.Session?.Claude is { } claude)
        {
            if (streamKind == CliStreamKind.Stdout)
                claude.Read(raw.Text);
            return;
        }

        // Interrupt classification — the genuinely new lib behaviour. The library
        // recognises a stop condition in the raw line (env blocker / quota / ...)
        // and emits a typed CliRunEvent.Interrupt. The consumer keeps Stop()
        // authority; the engine never self-stops. Latched once per run so a
        // repeated blocker line yields a single event. Runs on every stream
        // (blockers often surface on stderr).
        if (!info.InterruptLatched)
        {
            var verdict = _descriptor.InterruptClassifier.Classify(
                raw.Text, new InterruptContext(runId, info.Phase, silence, _descriptor.CliType));
            if (verdict is not null && info.TryLatchInterrupt())
            {
                var interruptEvt = verdict.ToEvent(runId);
                info.Phase = RunPhaseTransitions.Apply(info.Phase, interruptEvt);
                RaiseRunEvent(runId, interruptEvt, info.Session);
                if (verdict.Kind == InterruptReason.QuotaExhausted)
                    TryBeginQuotaWait(runId, info, verdict.Detail);
            }
        }

        // Some adapters intentionally reduce a provider error frame to a
        // short subtype. Inspect the raw frame as well, but only while this
        // opt-in policy is enabled, so disabled behavior remains unchanged.
        if (Options.WaitOnQuota.Enabled
            && !info.InterruptLatched
            && QuotaWaitPolicy.IsQuotaLimitFailure(raw.Text)
            && info.TryLatchInterrupt())
        {
            const string detail = "CLI reported that its quota limit was reached";
            RaiseRunEvent(runId, new CliRunEvent.Interrupt(
                InterruptReason.QuotaExhausted, detail, IsFatal: true) { RunId = runId }, info.Session);
            TryBeginQuotaWait(runId, info, detail);
        }

        // The built-in adapters return lazy iterators that only run while they are
        // enumerated, so the events are taken here, inside the guard. A frame the
        // adapter cannot read yields no typed events; the line itself is kept below.
        List<CliRunEvent>? events = null;
        try { events = info.Parse(raw.Text, runId, streamKind)?.ToList(); }
        catch (Exception ex) { Logger.LogWarning(ex, "descriptor.Parse threw for {RunId}; skipping typed events for this line", runId); }
        if (events != null)
            foreach (var evt in events)
            {
                if (evt is CliRunEvent.TurnFailed tf) info.LastFailureReason = tf.Reason;
                if (evt is CliRunEvent.TurnCompleted or CliRunEvent.TurnFailed
                    or CliRunEvent.Interrupt { Reason: InterruptReason.TurnInterrupted })
                    info.InterruptResult?.TrySetResult();
                info.Phase = RunPhaseTransitions.Apply(info.Phase, evt);
                RaiseRunEvent(runId, evt, info.Session);
                if (evt is CliRunEvent.TurnFailed failed
                    && Options.WaitOnQuota.Enabled
                    && QuotaWaitPolicy.IsQuotaLimitFailure(failed.Reason)
                    && info.TryLatchInterrupt())
                {
                    RaiseRunEvent(runId, new CliRunEvent.Interrupt(
                        InterruptReason.QuotaExhausted, failed.Reason, IsFatal: true) { RunId = runId }, info.Session);
                    TryBeginQuotaWait(runId, info, failed.Reason);
                }
            }

        lock (info.OutputBuffer)
        {
            info.OutputBuffer.Add(raw);
            while (info.OutputBuffer.Count > 5000) info.OutputBuffer.RemoveAt(0);
        }
        if (info.Session is null)
        {
            Raise(OnOutput, runId, raw, nameof(OnOutput));
        }
    }

    private void TryBeginQuotaWait(string runId, ProcInfo info, string detail)
    {
        if (!Options.WaitOnQuota.Enabled || Options.WaitOnQuota.QuotaService is null)
            return;
        info.TrySetQuotaWaitTask(() => EvaluateQuotaWaitAsync(runId, info, detail));
    }

    private async Task<DateTime?> EvaluateQuotaWaitAsync(string runId, ProcInfo info, string detail)
    {
        QuotaSnapshot? snapshot;
        try
        {
            snapshot = await Options.WaitOnQuota.QuotaService!
                .RefreshAsync(CliType, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "QuotaWaitProbeFailed for {Cli} {RunId}", CliType, runId);
            return null;
        }

        var now = Options.WaitOnQuota.TimeProvider.GetUtcNow().UtcDateTime;
        var resetAt = QuotaWaitPolicy.SelectReset(snapshot, Options.WaitOnQuota, now);
        if (resetAt is null) return null;

        info.Execution = info.Execution with { Status = "waiting" };
        RaiseRunEvent(runId, new CliRunEvent.QuotaWaitStarted(detail, resetAt.Value) { RunId = runId }, info.Session);
        Logger.LogInformation(
            "QuotaWaitStarted for {Cli} {RunId}; reset at {ResetAt} (delay {DelaySeconds:F0}s)",
            CliType, runId, resetAt.Value, (resetAt.Value - now).TotalSeconds);
        Stop(runId, RunStopReason.QuotaResetWait);
        return resetAt;
    }

    private async Task MonitorProcessAsync(string runId, Process process, ProcInfo info, CancellationToken ct,
        string prompt)
    {
        var session = info.Session;
        var restarted = false;
        using var writerLifetime = session?.Claude is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
        var writer = session?.Claude?.WriteAsync(prompt, info.ChildStdin!, writerLifetime!.Token);

        // A stop during a quota wait ends the run; the CLI is not started again.
        void EndStoppedDuringQuotaWait()
        {
            info.Execution = info.Execution with { Status = "stopped" };
            var stopReason = info.QuotaWaitStopReason ?? session?.StopReason() ?? RunStopReason.Cancelled;
            RaiseRunEvent(runId, new CliRunEvent.RunEnded(
                RunOutcome.Stopped, stopReason.ToString(), null, 0) { RunId = runId }, session);
            ReleaseWorkspaceDefinitions(info);
            if (session is null)
                Raise(OnFinished, runId, info.Execution, nameof(OnFinished));
            try { info.OutputLog?.Dispose(); } catch { }
            ReleasePerRunWorkspaceState(info);
        }

        try
        {
            try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { Stop(runId, session?.StopReason() ?? RunStopReason.Cancelled); }

            Task? gracefulStop;
            lock (info) gracefulStop = info.GracefulStop;
            if (gracefulStop is not null)
                await gracefulStop.ConfigureAwait(false);

            if (session is not null)
                await AwaitSessionExitAsync(process).ConfigureAwait(false);

            try
            {
                await Task.WhenAll(info.StdoutReadTask ?? Task.CompletedTask, info.StderrReadTask ?? Task.CompletedTask)
                    .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException) { Logger.LogWarning("Read-stream drain timed out for {RunId}; some output may be missing", runId); }
            catch (Exception ex) { Logger.LogDebug(ex, "Read-stream drain threw for {RunId}", runId); }

            var resetAt = info.QuotaWaitTask is null
                ? null
                : await info.QuotaWaitTask.ConfigureAwait(false);
            if (resetAt is not null)
            {
                var delay = resetAt.Value - Options.WaitOnQuota.TimeProvider.GetUtcNow().UtcDateTime;
                try
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, info.QuotaWaitCancelled);
                    if (delay > TimeSpan.Zero)
                    {
                        if (Options.WaitOnQuota.DelayAsync is { } delayAsync)
                            await delayAsync(delay, wait.Token).ConfigureAwait(false);
                        else
                            await Task.Delay(delay, Options.WaitOnQuota.TimeProvider, wait.Token).ConfigureAwait(false);
                    }
                    // A stop before the wait began, or one the delay did not observe.
                    wait.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException)
                {
                    EndStoppedDuringQuotaWait();
                    return;
                }

                // Reserve the id for the restart before the waiting entry goes away, so
                // a Stop in between reaches either this run or the restart's reservation.
                var restart = new StartReservation();
                string? restartError;
                if (!_starting.TryAdd(runId, restart))
                {
                    // Only a start that the waiting entry refuses can hold the id here.
                    restartError = $"{CliType} run already in flight for '{runId}'";
                }
                else
                {
                    _processes.TryRemove(runId, out _);
                    if (info.QuotaWaitStopReason is not null)
                    {
                        _starting.TryRemove(new KeyValuePair<string, StartReservation>(runId, restart));
                        _processes.TryAdd(runId, info);
                        EndStoppedDuringQuotaWait();
                        return;
                    }
                    // A Stop that found this run just before it was removed is forwarded
                    // to the restart.
                    using var forwardStop = info.QuotaWaitCancelled.Register(() =>
                    {
                        var reason = info.QuotaWaitStopReason ?? RunStopReason.UserStop;
                        if (!restart.TryRequestStop(reason)) Stop(runId, reason);
                    });

                    try { info.OutputLog?.Dispose(); } catch { }
                    ReleasePerRunWorkspaceState(info);
                    ReleaseSessionChild(info);
                    RaiseRunEvent(runId, new CliRunEvent.QuotaWaitEnded(resetAt.Value) { RunId = runId }, session);
                    Logger.LogInformation("QuotaWaitEnded for {Cli} {RunId}; restarting the request", CliType, runId);
                    _quotaRestarts[runId] = 0;
                    (_, restartError) = await StartCoreAsync(info.Request, ct, session, restart).ConfigureAwait(false);
                    // StartCoreAsync releases the reservation, except on its validation returns.
                    _starting.TryRemove(new KeyValuePair<string, StartReservation>(runId, restart));
                    if (restartError is null)
                    {
                        restarted = true;
                        return;
                    }
                }

                _quotaRestarts.TryRemove(runId, out _);
                Logger.LogError("QuotaWaitRestartFailed for {Cli} {RunId}: {Error}", CliType, runId, restartError);
                RaiseRunEvent(runId, new CliRunEvent.RunEnded(
                    RunOutcome.Failed, restartError, null, 0) { RunId = runId }, session);
                info.Execution = info.Execution with { Status = "failed" };
                ReleaseWorkspaceDefinitions(info);
                if (session is null)
                    Raise(OnFinished, runId, info.Execution, nameof(OnFinished));
                return;
            }

            var duration = (DateTime.UtcNow - info.Execution.StartedAt).TotalSeconds;
            int? exitCode = null;
            try { exitCode = process.ExitCode; } catch { }

            var status = RunStatusClassifier.Classify(exitCode, info.StopReason);
            if (status == RunOutcome.Completed && info.LastFailureReason is not null)
                status = RunOutcome.Failed;
            info.Execution = info.Execution with
            {
                Status = StatusString(status),
                ExitCode = exitCode,
                DurationSeconds = duration,
            };

            var reason = status switch
            {
                RunOutcome.Stopped => info.StopReason.ToString(),
                RunOutcome.Failed => info.LastFailureReason
                                     ?? (exitCode is int ec ? $"exit code {ec}" : "process ended without a clean exit"),
                _ => null,
            };
            RaiseRunEvent(runId, new CliRunEvent.RunEnded(status, reason, exitCode, duration) { RunId = runId }, session);

            ReleaseWorkspaceDefinitions(info);
            if (session is null)
            {
                Raise(OnFinished, runId, info.Execution, nameof(OnFinished));
            }

            try { info.OutputLog?.Dispose(); } catch { }
            ReleasePerRunWorkspaceState(info);
        }
        catch (OperationCanceledException) when (session is not null && ct.IsCancellationRequested)
        {
            session.Observe(new CliRunEvent.RunEnded(
                RunOutcome.Stopped, session.StopReason().ToString(), null, 0) { RunId = runId });
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "MonitorProcess threw for {Cli} {RunId}", CliType, runId);
            session?.Observe(new CliRunEvent.RunEnded(RunOutcome.Failed, ex.Message, null, 0) { RunId = runId });
        }
        finally
        {
            // A terminal path that threw — or one added later that forgets — must still
            // not leave generated definitions in the checkout. Both releases are
            // idempotent, so this is a backstop, not a second cleanup.
            ReleasePerRunWorkspaceState(info);
            if (session is not null && !restarted)
            {
                _quotaRestarts.TryRemove(runId, out _);
                _processes.TryRemove(new KeyValuePair<string, ProcInfo>(runId, info));
                try { info.OutputLog.Dispose(); } catch { }
                if (writerLifetime is not null)
                    await writerLifetime.CancelAsync().ConfigureAwait(false);
                ReleaseSessionChild(info);
                if (writer is not null)
                    await writer.ConfigureAwait(false);
                session.Completion.TrySetResult(session.End ?? new CliRunEvent.RunEnded(
                    RunOutcome.Failed, "Process monitoring ended without a result.", null, 0) { RunId = runId });
            }
        }
    }

    private async Task AwaitSessionExitAsync(Process process)
    {
        // A stop request can return before the process has exited. The next turn
        // must wait for that exit and the output drain before reusing its context.
        var exit = process.WaitForExitAsync();
        try { await exit.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            if (!SafeHasExited(process))
                process.Kill(entireProcessTree: true);
            await exit.ConfigureAwait(false);
        }
    }

    private void StopSessionChild(ChildHandle child, RunStopReason reason)
    {
        if (SafeHasExited(child.Process))
            return;

        if (child.KillOverride is { } kill)
        {
            try { kill(reason); }
            catch (Exception ex) { Logger.LogWarning(ex, "KillOverride threw during session start"); }
        }
        if (!SafeHasExited(child.Process))
            KillProcessTree(child.Process);
    }

    private static void ReleaseSessionChild(ProcInfo info)
    {
        if (info.SessionChild is { } child)
        {
            info.SessionChild = null;
            DisposeSessionChild(child);
        }
    }

    private static void DisposeSessionChild(ChildHandle child)
    {
        try { child.Stdin.Dispose(); } catch { }
        try { child.Stdout.Dispose(); } catch { }
        try { child.Stderr.Dispose(); } catch { }
        child.Process.Dispose();
    }

    /// <summary>
    /// Remove the subagent definitions the runner wrote into the run's working
    /// directory. This runs <em>before</em> any terminal callback: a host that commits
    /// the workspace from its <c>OnFinished</c> handler must not be able to see a
    /// generated file. Idempotent.
    /// </summary>
    private static void ReleaseWorkspaceDefinitions(ProcInfo info)
    {
        info.Subagents?.Dispose();
        info.Subagents = null;
    }

    /// <summary>
    /// Release the per-run state that lives outside the process: the isolated config
    /// home and the subagent definitions materialized into the workspace. Both are
    /// idempotent, so calling this on every terminal path is safe. The definitions are
    /// normally already gone by here — <see cref="ReleaseWorkspaceDefinitions"/> takes
    /// them out ahead of the terminal callbacks; the clean-context home lives outside
    /// the workspace and has no such ordering constraint.
    /// </summary>
    private static void ReleasePerRunWorkspaceState(ProcInfo info)
    {
        info.CleanContext?.Dispose();
        info.CleanContext = null;
        ReleaseWorkspaceDefinitions(info);
    }

    private static string StatusString(RunOutcome status) => status switch
    {
        RunOutcome.Completed => "completed",
        RunOutcome.Stopped => "stopped",
        _ => "failed",
    };

    // ── Stop / input / read-back ────────────────────────────────────────

    /// <inheritdoc />
    public bool Stop(string runId, RunStopReason reason = RunStopReason.UserStop)
    {
        if (!_processes.TryGetValue(runId, out var info))
        {
            // A run between its start and its registration has no process yet; the
            // stop is recorded and applied right after the spawn.
            if (_starting.TryGetValue(runId, out var reservation) && reservation.TryRequestStop(reason))
            {
                Logger.LogInformation("Stop requested for {Cli} {RunId} while it starts (reason={Reason})", CliType, runId, reason);
                return true;
            }
            // The reservation was handed off in between: the run is registered now.
            if (!_processes.TryGetValue(runId, out info)) return false;
        }

        // The engine's own stop before a quota wait must not end the wait; any other
        // stop ends the run for good, also when it lands during the wait.
        if (reason != RunStopReason.QuotaResetWait)
        {
            // Cancelling runs the wait's token callbacks, which include host code.
            try { info.CancelQuotaWait(reason); }
            catch (Exception ex) { Logger.LogWarning(ex, "Cancelling the quota wait threw for {Cli} {RunId}", CliType, runId); }
        }
        try
        {
            if (_descriptor.InterruptGracePeriod is { } grace && !OperatingSystem.IsWindows()
                && info.KillOverride is null)
            {
                lock (info)
                {
                    if (info.GracefulStop is null && !SafeHasExited(info.Process))
                    {
                        info.StopReason = reason;
                        info.GracefulStop = InterruptThenKillAsync(runId, info, grace);
                    }
                }
                return true;
            }

            if (!SafeHasExited(info.Process))
            {
                info.StopReason = reason;
                if (info.KillOverride != null)
                {
                    try { info.KillOverride(reason); }
                    catch (Exception ex) { Logger.LogWarning(ex, "KillOverride threw for {RunId}; falling back to process-tree kill", runId); KillProcessTree(info.Process); }
                }
                else
                {
                    KillProcessTree(info.Process);
                }
                Logger.LogInformation("Killed {Cli} process for {RunId} (reason={Reason})", CliType, runId, reason);
            }
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to kill {Cli} process for {RunId}", CliType, runId);
            return false;
        }
    }

    /// <inheritdoc />
    public bool SendInput(string runId, string input)
    {
        if (!_processes.TryGetValue(runId, out var info)) return false;
        if (info.InputGate is { } gate)
        {
            lock (gate)
                return !ReferenceEquals(info.ChildStdin, Stream.Null) && WriteInput(info, input);
        }
        return WriteInput(info, input);
    }

    private static bool WriteInput(ProcInfo info, string input)
    {
        if (SafeHasExited(info.Process)) return false;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(input + "\n");
            if (info.ChildStdin != null) { info.ChildStdin.Write(bytes, 0, bytes.Length); info.ChildStdin.Flush(); }
            else info.Process.StandardInput.WriteLine(input);
            return true;
        }
        catch { return false; }
    }

    /// <inheritdoc />
    public IReadOnlyList<CliOutputLine> GetOutput(string runId)
    {
        if (_processes.TryGetValue(runId, out var info))
            lock (info.OutputBuffer) return info.OutputBuffer.ToList();
        return RunLogStore.ReadMerged(LogPaths.GetRunLogDirectory(runId));
    }

    /// <inheritdoc />
    public CliRunInfo? GetExecution(string runId)
        => _processes.TryGetValue(runId, out var info) ? info.Execution : null;

    /// <inheritdoc />
    public bool Forget(string runId)
    {
        if (!_processes.TryRemove(runId, out var info)) return false;
        // A forgotten run must not come back after a quota wait.
        try { info.CancelQuotaWait(RunStopReason.UserStop); }
        catch (Exception ex) { Logger.LogWarning(ex, "Cancelling the quota wait threw for {Cli} {RunId}", CliType, runId); }
        try { info.OutputLog?.Dispose(); } catch { }
        ReleasePerRunWorkspaceState(info);
        return true;
    }

    // ── Process-tree kill ───────────────────────────────────────────────

    private async Task InterruptThenKillAsync(string runId, ProcInfo info, TimeSpan grace)
    {
        try
        {
            // SIGINT is 2 on the supported Unix platforms.
            if (SendSignal(info.Process.Id, 2) == 0)
                await info.InterruptResult!.Task.WaitAsync(grace).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Logger.LogDebug("No interrupt result within the grace period for {RunId}", runId);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to interrupt {Cli} process for {RunId}", CliType, runId);
        }
        if (SafeHasExited(info.Process))
            return;

        KillProcessTree(info.Process);
        try { await info.Process.WaitForExitAsync().WaitAsync(grace).ConfigureAwait(false); }
        catch (Exception ex) { Logger.LogWarning(ex, "Failed waiting for {Cli} process exit for {RunId}", CliType, runId); }
    }

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int SendSignal(int pid, int signal);

    private void KillProcessTree(Process process)
    {
        int pid;
        try { pid = process.Id; } catch { return; }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var killer = Process.Start(new ProcessStartInfo
                {
                    FileName = "taskkill",
                    Arguments = $"/PID {pid} /T /F",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });
                killer?.WaitForExit(3000);
                return;
            }
            catch (Exception ex) { Logger.LogDebug(ex, "taskkill failed for PID {Pid}; falling back to Process.Kill", pid); }
        }

        try { process.Kill(entireProcessTree: true); }
        catch (Exception ex) { Logger.LogWarning(ex, "Process.Kill(entireProcessTree) failed for PID {Pid}", pid); }
    }

    private static bool SafeHasExited(Process p)
    {
        try { return p.HasExited; }
        catch { return true; }
    }

    private static int SafePid(Process p)
    {
        try { return p.Id; } catch { return 0; }
    }

    private sealed class SessionProcessRun(
        bool keepStdinOpen, Action<CliRunEvent> publish, Func<RunStopReason> stopReason, ClaudeSessionTransport? claude)
    {
        public bool KeepStdinOpen { get; } = keepStdinOpen;
        public ClaudeSessionTransport? Claude { get; } = claude;
        public Func<RunStopReason> StopReason { get; } = stopReason;
        public TaskCompletionSource<CliRunEvent.RunEnded> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CliRunEvent.RunEnded? End { get; private set; }

        public void Observe(CliRunEvent evt)
        {
            if (evt is CliRunEvent.RunEnded end)
                End = end;
            else
                publish(evt);
        }
    }

    // Per-run mutable tracking state. Private implementation detail.
    private sealed class ProcInfo
    {
        public ProcInfo(Process process, CliRunInfo execution, CliRunRequest request)
        {
            Process = process;
            Execution = execution;
            Request = request;
            WorkingDirectory = request.WorkingDirectory;
        }

        public Process Process { get; }
        public CliRunInfo Execution { get; set; }
        public string WorkingDirectory { get; }
        public CliRunRequest Request { get; }
        public List<CliOutputLine> OutputBuffer { get; } = [];
        public RunLogStore OutputLog { get; init; } = null!;
        public Stream? ChildStdin { get; init; }
        public object? InputGate { get; init; }
        public SessionProcessRun? Session { get; init; }
        public ChildHandle? SessionChild { get; set; }
        public Action<RunStopReason>? KillOverride { get; init; }
        public required CliParser Parse { get; init; }
        public TaskCompletionSource? InterruptResult { get; init; }
        public Task? GracefulStop { get; set; }
        public CliCleanContextLease? CleanContext { get; set; }
        public SubagentMaterialization? Subagents { get; set; }
        public RunStopReason StopReason { get; set; } = RunStopReason.None;
        public string? LastFailureReason { get; set; }
        public DateTime LastStreamedAt { get; set; }
        public Task? StdoutReadTask { get; set; }
        public Task? StderrReadTask { get; set; }
        public Task<DateTime?>? QuotaWaitTask { get; private set; }

        // Advisory run phase fed to the interrupt classifier's context. Updated from
        // both reader threads; an enum write is atomic and a lost update only yields a
        // slightly-stale advisory phase, never a torn value.
        public RunPhase Phase { get; set; } = RunPhase.Spawning;

        // Emit at most one Interrupt per run, even though stdout + stderr read on
        // separate threads. Interlocked makes the latch race-free.
        private int _interruptLatched;
        public bool InterruptLatched => Volatile.Read(ref _interruptLatched) == 1;
        public bool TryLatchInterrupt() => Interlocked.CompareExchange(ref _interruptLatched, 1, 0) == 0;

        public void TrySetQuotaWaitTask(Func<Task<DateTime?>> start)
        {
            lock (this)
                QuotaWaitTask ??= start();
        }

        // A Stop or Forget from outside the engine ends a quota wait for good. The
        // token is cancelled even before the wait begins, so a stop that lands while
        // the quota probe still runs also prevents the restart.
        private readonly CancellationTokenSource _quotaWaitCancel = new();
        public CancellationToken QuotaWaitCancelled => _quotaWaitCancel.Token;
        public RunStopReason? QuotaWaitStopReason { get; private set; }

        public void CancelQuotaWait(RunStopReason reason)
        {
            lock (this)
            {
                if (QuotaWaitStopReason is not null) return;
                QuotaWaitStopReason = reason;
            }
            _quotaWaitCancel.Cancel();
        }
    }

    /// <summary>
    /// Holds a RunId from the start of <see cref="StartCoreAsync"/> until the run is
    /// registered, so an overlapping start with the same id is refused and a Stop that
    /// arrives before the spawn is applied to the child as soon as it exists.
    /// </summary>
    private sealed class StartReservation
    {
        private bool _handedOff;
        private RunStopReason? _pendingStop;

        /// <summary>Record a stop for the run being started. False once the run is registered.</summary>
        public bool TryRequestStop(RunStopReason reason)
        {
            lock (this)
            {
                if (_handedOff) return false;
                _pendingStop ??= reason;
                return true;
            }
        }

        /// <summary>Mark the run as registered and return a stop that was requested before.</summary>
        public RunStopReason? HandOff()
        {
            lock (this)
            {
                _handedOff = true;
                return _pendingStop;
            }
        }
    }
}

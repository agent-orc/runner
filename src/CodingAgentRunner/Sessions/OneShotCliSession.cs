using CodingAgentRunner.Events;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Model;

namespace CodingAgentRunner.Sessions;

internal sealed class OneShotCliSession : CliSessionBase
{
    private readonly CliRunEngine _engine;
    private readonly CliSessionRequest _request;
    private CliCleanContextLease? _suppliedContext;
    private CliCleanContextLease? _ownedContext;
    private (string Id, CliCleanContextLease? Context)? _resume;
    private bool _initialResumeAvailable = true;

    public OneShotCliSession(CliRunEngine engine, CliSessionRequest request)
        : base(new CliSessionCapabilities(false, SteerPoint.Unknown, false, true,
            engine.Capabilities(request.Model?.Trim()).SupportsResume), request.IdleTimeout)
    {
        _engine = engine;
        _request = request;
        StartIdleTimer();
    }

    protected override CliTurnInput ResolveTurnOptions(CliTurnInput input) =>
        base.ResolveTurnOptions(input) with
        {
            CleanContextLease = SessionLaunchOptions.ResolveCleanContextLease(
                _suppliedContext ?? _request.CleanContextLease, input.CleanContextLease),
        };

    protected override async Task<CliRunEvent.RunEnded> RunTurnAsync(
        string turnId, CliTurnInput input, Action<CliRunEvent> publish,
        Func<RunStopReason> stopReason, CancellationToken ct)
    {
        // Keep the clean home across turns so a resumed CLI can find the transcript.
        var suppliedContext = input.CleanContextLease ?? _request.CleanContextLease;
        var context = suppliedContext;
        if (context is null && CliContextModes.Normalize(input.ContextMode) == CliContextModes.Clean
            && _engine.SupportsCleanContext)
            context = _ownedContext ??= _engine.CliType == CliTypes.Codex
                ? _engine.AcquireUnseededCleanContext()
                : _engine.AcquireCleanContext();

        var resumeId = _initialResumeAvailable ? _request.ResumeSessionId
            : _resume is { } resume && ReferenceEquals(resume.Context, context) ? resume.Id : null;
        if (!IsResumable(resumeId))
            resumeId = null;

        var request = new CliRunRequest
        {
            RunId = turnId,
            Prompt = input.Prompt,
            Attachments = input.Attachments,
            WorkingDirectory = _request.WorkingDirectory,
            AdditionalWorkingDirectories = input.AdditionalWorkingDirectories,
            Model = _request.Model,
            ThinkingLevel = input.ThinkingLevel,
            ResumeSessionId = resumeId,
            PermissionMode = input.PermissionMode,
            ContextMode = input.ContextMode,
            CleanContextLease = context,
            ExtraEnvironment = input.ExtraEnvironment,
            Tuning = input.Tuning,
            LaunchExtensions = input.LaunchExtensions,
        };
        string? observedResumeId = null;
        var processStarted = false;
        var end = await _engine.RunSessionProcessAsync(request, keepStdinOpen: false, evt =>
        {
            if (evt is CliRunEvent.RunStarted)
                processStarted = true;
            if (evt is CliRunEvent.SessionStarted { SessionId: { } id } && IsResumable(id))
                observedResumeId = id;
            publish(evt);
        }, stopReason, ct).ConfigureAwait(false);

        if (processStarted)
        {
            _initialResumeAvailable = false;
            _suppliedContext = suppliedContext;
        }
        if ((observedResumeId ?? resumeId) is { } nextResumeId && processStarted)
            _resume = (nextResumeId, context);
        return end;
    }

    private bool IsResumable(string? id) =>
        Capabilities.Resume && !string.IsNullOrWhiteSpace(id) && _engine.IsCompatibleSessionId(id);

    protected override ValueTask ReleaseAsync()
    {
        _ownedContext?.Dispose();
        return ValueTask.CompletedTask;
    }
}

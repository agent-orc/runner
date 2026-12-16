using CodingAgentRunner.Attachments;
using CodingAgentRunner.Events;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Model;

namespace CodingAgentRunner.Sessions;

/// <summary>A sequence of turns with an ordered follow-up queue.</summary>
public interface ICliSession : IAsyncDisposable
{
    /// <summary>The runner's stable identifier for this open session.</summary>
    string SessionId { get; }

    /// <summary>Delivery and resume operations supported by this session.</summary>
    CliSessionCapabilities Capabilities { get; }

    /// <summary>A single-consumer stream retained until read. Ends when the session closes.</summary>
    IAsyncEnumerable<CliRunEvent> Events { get; }

    /// <summary>Starts a turn in an idle session. The token can cancel the turn through completion.</summary>
    Task<CliTurnHandle> StartTurnAsync(CliTurnInput input, CancellationToken ct = default);

    /// <summary>Accepts a message for delivery. Cancellation before acceptance leaves it unsent.</summary>
    Task<FollowUpReceipt> SendFollowUpAsync(CliFollowUp followUp, CancellationToken ct = default);

    /// <summary>Stops the active turn and waits for it to end, optionally dropping the queue.</summary>
    Task InterruptAsync(CliInterruptOptions options, CancellationToken ct = default);
}

/// <summary>Delivery operations and resume support advertised by a session.</summary>
public sealed record CliSessionCapabilities(
    bool Steer, SteerPoint SteerPoint, bool NativeQueue, bool Interrupt, bool Resume);

/// <summary>When a running turn can consume a steered message.</summary>
public enum SteerPoint
{
    /// <summary>The provider does not specify a steer point.</summary>
    Unknown,
    /// <summary>At a tool boundary.</summary>
    ToolBoundary,
    /// <summary>At a model call.</summary>
    ModelCall,
}

/// <summary>Requested delivery of a follow-up.</summary>
public enum FollowUpMode
{
    /// <summary>Feed the running turn at the CLI's steer point.</summary>
    Steer,
    /// <summary>Send with the next turn.</summary>
    Queue,
    /// <summary>Stop the active turn and send with the next turn.</summary>
    Interrupt,
}

/// <summary>How the session accepted or disposed of a follow-up.</summary>
public enum FollowUpDelivery
{
    /// <summary>Accepted for steer delivery in the running turn.</summary>
    Steered,
    /// <summary>Accepted into the session queue.</summary>
    Queued,
    /// <summary>Accepted to start a turn in an idle session.</summary>
    NewTurn,
    /// <summary>Undelivered.</summary>
    Dropped,
}

/// <summary>The session's acceptance decision. The event stream reports eventual delivery.</summary>
public sealed record FollowUpReceipt(string FollowUpId, FollowUpDelivery DeliveredAs, string? Reason);

/// <summary>A caller-identified follow-up with optional durable attachment references.</summary>
public sealed record CliFollowUp(
    string Id, string Text, FollowUpMode Mode, IReadOnlyList<AttachmentReference>? Attachments = null);

/// <summary>Input and launch options for a turn. Automatic turns reuse the latest options with their own text and attachments.</summary>
public sealed record CliTurnInput(string Prompt)
{
    /// <inheritdoc cref="CliRunRequest.Attachments"/>
    public IReadOnlyList<AttachmentReference>? Attachments { get; init; }

    /// <inheritdoc cref="CliRunRequest.AdditionalWorkingDirectories"/>
    public IReadOnlyList<string>? AdditionalWorkingDirectories { get; init; }

    /// <inheritdoc cref="CliRunRequest.ThinkingLevel"/>
    public string? ThinkingLevel { get; init; }

    /// <inheritdoc cref="CliRunRequest.PermissionMode"/>
    public string? PermissionMode { get; init; }

    /// <summary>Context isolation for the turn. Defaults to the CLI's shared context.</summary>
    public string ContextMode { get; init; } = CliContextModes.Shared;

    /// <summary>
    /// A caller-owned clean-context lease for the session. Supply it on the first turn
    /// when the session request has no lease. Later turns can omit it or repeat the same lease.
    /// Keep it alive until the session closes.
    /// </summary>
    public CliCleanContextLease? CleanContextLease { get; init; }

    /// <inheritdoc cref="CliRunRequest.ExtraEnvironment"/>
    public IReadOnlyDictionary<string, string>? ExtraEnvironment { get; init; }

    /// <inheritdoc cref="CliRunRequest.Tuning"/>
    public IReadOnlyDictionary<string, string>? Tuning { get; init; }

    /// <inheritdoc cref="CliRunRequest.LaunchExtensions"/>
    public IReadOnlyList<CliLaunchExtension>? LaunchExtensions { get; init; }
}

/// <summary>The turn id (also used as the run id) and its terminal event, including failed starts.</summary>
public sealed record CliTurnHandle(string TurnId, Task<CliRunEvent.RunEnded> Completion);

/// <summary>Options for stopping a turn. Reason is carried by events for discarded queued messages.</summary>
public sealed record CliInterruptOptions(bool DropQueued = false, string? Reason = null);

/// <summary>Launch settings shared by all turns in a session.</summary>
public sealed record CliSessionRequest
{
    /// <summary>The built-in descriptor to use (one of <see cref="CliTypes"/>).</summary>
    public required string CliType { get; init; }

    /// <inheritdoc cref="CliRunRequest.WorkingDirectory"/>
    public required string WorkingDirectory { get; init; }

    /// <inheritdoc cref="CliRunRequest.Model"/>
    public string? Model { get; init; }

    /// <inheritdoc cref="CliRunRequest.ResumeSessionId"/>
    public string? ResumeSessionId { get; init; }

    /// <summary>
    /// A caller-owned clean-context lease for all session processes, including replacements
    /// that resume a conversation. It overrides the turn's context mode and must belong to
    /// the selected CLI. Keep it alive until the session closes.
    /// </summary>
    public CliCleanContextLease? CleanContextLease { get; init; }

    /// <summary>Time to keep an idle session open. Defaults to fifteen minutes.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(15);
}

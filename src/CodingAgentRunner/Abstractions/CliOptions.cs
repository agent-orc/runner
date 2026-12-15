namespace CodingAgentRunner.Abstractions;

using CodingAgentRunner.Attachments;
using CodingAgentRunner.Delegation;
using CodingAgentRunner.Quota;

/// <summary>
/// Consumer-supplied configuration for the runner — replaces the host
/// application's ambient configuration. Everything is optional with sane
/// defaults; a CLI name on <c>PATH</c> is used when no explicit path is given.
/// </summary>
public sealed record CliOptions
{
    /// <summary>Explicit path/command for the Claude Code CLI (default: <c>claude</c> on PATH).</summary>
    public string? ClaudePath { get; init; }

    /// <summary>
    /// How Claude Code receives the prompt. <see cref="Abstractions.ClaudePromptTransport.Argv"/>
    /// preserves the existing behavior and is the default.
    /// </summary>
    public ClaudePromptTransport ClaudePromptTransport { get; init; } =
        global::CodingAgentRunner.Abstractions.ClaudePromptTransport.Argv;

    /// <summary>Explicit path/command for the Codex CLI (default: <c>codex</c> on PATH).</summary>
    public string? CodexPath { get; init; }

    /// <summary>Explicit path/command for the Gemini CLI. <b>Deprecated</b> — Gemini support is unmaintained and removal is planned before 1.0.</summary>
    [Obsolete("Gemini CLI support is deprecated and unmaintained; removal is planned before 1.0. Use Antigravity (agy) for Google models.")]
    public string? GeminiPath { get; init; }

    /// <summary>Explicit path/command for the Antigravity CLI (default: native <c>agy</c> install path, then PATH).</summary>
    public string? AntigravityPath { get; init; }

    /// <summary>Explicit path/command for the agy print-mode driver (default: native install path, then PATH).</summary>
    public string? AgyPath { get; init; }

    /// <summary>Extra environment variables applied to every spawned CLI process.</summary>
    public IReadOnlyDictionary<string, string>? EnvironmentOverrides { get; init; }

    /// <summary>Maximum duration of each CLI model-discovery subprocess. Default: 10 seconds.</summary>
    public TimeSpan ModelDiscoveryTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long one discovered model catalog stays in memory. Default: 5 minutes.</summary>
    public TimeSpan ModelDiscoveryCacheTtl { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Clock used for model-discovery timestamps and cache expiry.</summary>
    public TimeProvider ModelDiscoveryTimeProvider { get; init; } = TimeProvider.System;

    /// <summary>When <c>true</c>, the git guard is disabled (the agent may run mutating git).</summary>
    public bool AllowAgentGitMutation { get; init; }

    /// <summary>Git-guard configuration.</summary>
    public GitGuardOptions GitGuard { get; init; } = new();

    /// <summary>Process-hardening configuration.</summary>
    public CliHardeningOptions Hardening { get; init; } = new();

    /// <summary>
    /// Optional policy for pausing a quota-limited run until a nearby reset. Disabled
    /// by default; when disabled, quota failures follow the normal host failure or
    /// fallback route.
    /// </summary>
    public WaitOnQuotaOptions WaitOnQuota { get; init; } = new();

    /// <summary>
    /// Optional custom process spawner — inject one (e.g. a Windows pseudo-terminal
    /// spawner) to change how the engine launches a CLI. Null uses
    /// <see cref="CliProcessSpawner.Default"/>. Use
    /// <see cref="CliProcessSpawner.Decorate(Action{System.Diagnostics.ProcessStartInfo}, ICliProcessSpawner)"/>
    /// to add to the prepared launch while retaining that default. See
    /// <see cref="ICliProcessSpawner"/>.
    /// </summary>
    public ICliProcessSpawner? Spawner { get; init; }

    /// <summary>
    /// Resolves durable chat/task attachment references to local files before a CLI
    /// starts. Required only when <see cref="Execution.CliRunRequest.Attachments"/>
    /// is non-empty; an unresolved reference fails the run start with a clear error.
    /// </summary>
    public IAttachmentResolver? AttachmentResolver { get; init; }

    /// <summary>
    /// Cheap-subagent delegation: the agent definitions the runner materializes into
    /// a run's workspace and the rule it appends to the prompt. Enabled by default;
    /// see <see cref="DelegationOptions"/> for how a project overrides or opts out.
    /// Applies to the CLIs that have an agent-definition convention (Claude, Codex).
    /// </summary>
    public DelegationOptions Delegation { get; init; } = new();
}

/// <summary>
/// Selects how Claude Code receives a run prompt. <see cref="Stdin"/> avoids the
/// Windows CreateProcess 32,767-character command-line limit and Linux's 128 KiB
/// MAX_ARG_STRLEN limit for one argument. It also keeps the full prompt out of
/// process listings such as <c>ps</c> and <c>/proc/&lt;pid&gt;/cmdline</c>.
/// </summary>
public enum ClaudePromptTransport
{
    /// <summary>Pass the prompt as Claude's final positional argument.</summary>
    Argv,

    /// <summary>Write the prompt to Claude's standard input, then close the stream.</summary>
    Stdin,
}

/// <summary>Controls the optional wait-and-retry branch for quota-limit failures.</summary>
public sealed record WaitOnQuotaOptions
{
    /// <summary>Enable waiting for a nearby, known quota reset. Default: false.</summary>
    public bool Enabled { get; init; }

    /// <summary>Longest reset delay the runner will wait for. Default: 30 minutes.</summary>
    public TimeSpan Threshold { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Quota source used to confirm the reset time. It must contain a probe for the
    /// selected CLI; null or an unsuccessful probe makes the policy fail open to the
    /// existing host route.
    /// </summary>
    public QuotaService? QuotaService { get; init; }

    /// <summary>Clock used for reset comparisons and the asynchronous wait.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Optional asynchronous delay override for hosts with their own scheduler and
    /// for deterministic tests. Null uses <see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)"/>.
    /// </summary>
    public Func<TimeSpan, CancellationToken, Task>? DelayAsync { get; init; }
}

/// <summary>
/// Parameterizes the git guard so it carries no host-application branding. The
/// guard injects a PATH-front <c>git</c> wrapper that blocks mutating commands
/// unless the allow-env (derived from <see cref="EnvPrefix"/>) is set.
/// </summary>
public sealed record GitGuardOptions
{
    /// <summary>Prefix for the guard's environment variables (allow / real-git / guard-dir).</summary>
    public string EnvPrefix { get; init; } = "CODING_AGENT_RUNNER";

    /// <summary>Name of the temp directory that holds the generated wrappers.</summary>
    public string GuardDirName { get; init; } = "coding-agent-runner-git-guard";

    /// <summary>Git subcommands the worker agent is not allowed to run.</summary>
    public IReadOnlyList<string> ForbiddenCommands { get; init; } =
    [
        "commit", "push", "commit-tree", "tag", "reset",
        "checkout", "switch", "branch", "restore", "clean", "stash", "notes"
    ];

    /// <summary>Message printed to stderr when a forbidden command is blocked. <c>{cmd}</c> is substituted.</summary>
    public string BlockMessage { get; init; } =
        "coding-agent-runner git guard: worker agents must not run git {cmd}; the host owns commit and push.";
}

/// <summary>Process-hardening toggles applied at spawn time.</summary>
public sealed record CliHardeningOptions
{
    /// <summary>Deny stdin by default: on Windows a connected stdin pipe can race CLI init and wedge the process.</summary>
    public bool DenyStdin { get; init; } = true;

    /// <summary>Force UTF-8 stdio + locale so non-ASCII output does not corrupt or crash the CLI.</summary>
    public bool EnforceUtf8 { get; init; } = true;
}

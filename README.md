# CodingAgentRunner

> Run coding-agent CLIs — Claude Code, Codex, Antigravity — from .NET: hardened spawning, streamed events, lifecycle, quota, metrics & optional rendering.

[![NuGet](https://img.shields.io/nuget/v/CodingAgentRunner.svg?label=NuGet)](https://www.nuget.org/packages/CodingAgentRunner)
[![NuGet downloads](https://img.shields.io/nuget/dt/CodingAgentRunner.svg?label=downloads)](https://www.nuget.org/packages/CodingAgentRunner)
[![CI](https://github.com/agent-orc/runner/actions/workflows/ci.yml/badge.svg)](https://github.com/agent-orc/runner/actions/workflows/ci.yml)
[![License: Apache 2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)

```bash
dotnet add package CodingAgentRunner            # core: spawning, events, lifecycle, quota, metrics
dotnet add package CodingAgentRunner.Rendering  # optional: Markdown/HTML rendering of agent output
```

Package pages: [CodingAgentRunner](https://www.nuget.org/packages/CodingAgentRunner) · [CodingAgentRunner.Rendering](https://www.nuget.org/packages/CodingAgentRunner.Rendering) · [GitHub releases](https://github.com/agent-orc/runner/releases)

**CodingAgentRunner** gives a .NET application an LLM on your local machine, using the coding-agent CLI you already sign in to — with no API keys. Run a single prompt, or a full multi-turn session. It launches and supervises terminal-native coding agents (Claude Code, OpenAI Codex, and Google Antigravity / `agy`) as child processes — reliably, especially on Windows.

It is the process-and-protocol layer for those CLIs: it spawns the agent CLI with the right binary, environment, and isolation; normalizes its `stream-json` output — a different frame dialect per CLI — into one structured event vocabulary; classifies the run's outcome; enforces a *platform-owns-git* boundary; tracks remaining quota with a cache that polls more often as usage approaches the limit; records run metrics; and can render agent Markdown through an optional package. Unlike a general process wrapper such as [CliWrap](https://github.com/Tyrrrz/CliWrap), it is specialized to coding-agent CLIs — it parses their `stream-json` output and classifies the run's outcome.

> **Status: core complete, pre-1.0.** Extracted and generalized from **Agent Studio**, a production multi-agent orchestrator that has processed hundreds of millions of tokens through these CLIs. Current release: 0.10.0. The spawn engine, descriptor-driven CLI catalog, event contract, outcome model, sessions, quota module, metrics recorder and optional rendering package are implemented and covered by tests, with CI on Windows and Linux. BenchmarkDotNet micro-benchmarks are available as an optional manual run. The public API may still shift before 1.0 — pin a version and watch releases.

## Why

Running these CLIs from another process on Windows is full of footguns that each cost real debugging time. CodingAgentRunner encodes the fixes so you don't have to rediscover them:

- **The `.cmd`-shim prompt truncation.** On Windows `claude`/`codex` often resolve to a `.cmd` shim; spawning it routes through `cmd.exe`, which silently truncates a multi-line prompt at the first newline — so the agent receives only the first line and no task. The runner resolves and launches the real `.exe`.
- **stdin default-deny + handle scrubbing.** A Node CLI that inherits a live stdin pipe (or an unrelated parent handle) can wedge during init on Windows. Runs get an immediate-EOF stdin by default, and a Win32 spawner that hands the child only its three std pipes.
- **Platform-owns-git boundary (defence-in-depth, not a sandbox).** The *reliable* layer is a soft rule in the agent's instructions (AGENTS.md/CLAUDE.md: "don't run git; the host owns commit/push"). On top, an optional PATH-front `git` wrapper blocks mutating commands — but it is **not a hard guarantee**: a CLI that controls its own shell's PATH (e.g. claude-code's bash) can resolve the real `git` and bypass it. Treat it as an extra safety net, not a jail.
- **Clean-context isolation.** Each run gets an isolated CLI home so concurrent runs (and your own interactive session) don't collide.
- **Completion you can trust.** The library uses the CLI's *own* completion signal (the `stream-json` result frame + process exit) — not a fragile `[[TASK_DONE]]`-scraping heuristic.
- **Honest outcomes.** A deliberate stop (user pause, watchdog) is reported as *stopped*, never as a `-1` *crash* — the distinction Windows' `Process.Kill` throws away.
- **Quota awareness.** Probe and cache the remaining rate-limit window per CLI, with an escalation policy that polls more often as you approach the limit.

See [docs/why-windows-hardening.md](docs/why-windows-hardening.md) for the full stories behind each.

## Supported agents

The library targets known coding-agent CLIs in their specific versions — it is purpose-built for them, not a generic "wrap any CLI" framework, and there is no "add your own CLI" extension point.

| Agent | Type id | Status | Context | Adapter / stream | Notes |
|-------|---------|--------|---------|------------------|-------|
| Claude Code | `claude` | supported | clean or shared | Claude `stream-json` adapter | First-class driver. |
| OpenAI Codex | `codex` | supported | clean or shared | Codex `stream-json` adapter | First-class driver, including reasoning-model liveness metadata. |
| Google Antigravity print mode | `agy` | opt-in | shared only | `AgyEventAdapter` | `agy -p` with stream-JSON input and output, one process per prompt; sessions queue follow-ups. Resolve with `runner.Agy` or `runner.Get("agy")`. See [agy print mode](docs/cli-setup.md#agy-print-mode). |
| Google Antigravity | `antigravity` | compatibility driver | shared only | Antigravity adapter; ACP in sessions | One-shot runs send a stream-JSON prompt to `agy`. `OpenSessionAsync` keeps one `agy acp` process across turns, with steer on agy 1.5.31 and newer. |
| GitHub Copilot | `copilot` | removed | n/a | no supported adapter | Removed because the headless path was PTY/TUI-dependent and did not fit the hardened structured stream engine. |

`CliRunner.DiscoverModelsAsync(cliType, forceRefresh, ct)` returns the known models
and whether the installed CLI currently offers each one. Codex metadata comes from
`codex debug models`; Claude Code has no list command, so its known models are marked
available based on CLI presence. Results use a bounded hardened spawn and an in-memory
TTL cache. Antigravity model ids and labels come from `agy models`.

The newest known Claude models are Claude Opus 5.6 (`claude-opus-5-6`) and Claude
Sonnet 5.6 (`claude-sonnet-5-6`): 1M context window, effort `low` to `max` with
`medium` as default. They need Claude Code 2.1.354 or later. The 5.5 models stay
supported, and the `sonnet` and `opus` short names are unchanged.

`Context` means the CLI's persistent home/state, not the repository or prompt size.
`clean` creates a temporary per-run CLI home and seeds only the minimum auth/base config
(Claude via `CLAUDE_CONFIG_DIR`, Codex via `CODEX_HOME`). `shared` uses the operator's
normal signed-in CLI home, including settings, cache, memory and prior CLI state. Repo
files and repo instruction files such as `AGENTS.md` / `CLAUDE.md` remain visible in
both modes because they come from the checkout, not from the CLI home.

Internally each CLI is a `CliDescriptor` — data plus a few pure delegates — in a fixed catalog, and one `internal sealed` engine is parameterized by it; covering a CLI is a descriptor in the library, not a subclass and not a consumer plug-in. The adapters fold each CLI's own dialect onto one event vocabulary, so your run logic is written once. See [Architecture](docs/architecture.md) and [Cross-CLI normalization](docs/cross-cli-normalization.md).

> Use `CliTypes.Agy` or `CliTypes.Antigravity` to run Gemini models through Google Antigravity.

## Features

- ✅ Hardened binary resolution (`.cmd`→`.exe`, the prompt-truncation fix).
- ✅ Process spawning: environment hardening, clean-context isolation, git-guard, stdin default-deny, Win32 handle-scrub spawner.
- ✅ One event vocabulary across CLIs: each CLI's `stream-json` dialect normalized to the same closed `CliRunEvent` sum type (incl. the CLI's real completion signal) — write run logic once, never branch on the CLI or model.
- ✅ Sessions (`CliRunner.OpenSessionAsync`): follow-ups while a turn runs — steer into the running turn, queue for the next turn, interrupt — with automatic queue draining, resume, and events that keep the text of undelivered messages.
- ✅ One terminal event: `RunEnded` with a 3-valued outcome (completed / stopped / failed), classified from exit code + stop reason.
- ✅ Typed interrupt classification (opt-in): an `IInterruptClassifier` raises a `CliRunEvent.Interrupt(InterruptReason, …, IsFatal)` for stop-worthy conditions (environment blocker, quota exhausted, silent completion, …); the library emits the event, your code decides whether to `Stop`.
- ✅ Per-CLI capabilities (`CliCapabilities`: clean-context, resume, heartbeat-during-thinking, thinking levels) and overridable defaults resolved by specificity (`CliScope` / `CliDefault<T>`: CLI ▸ model ▸ thinking level) — ask the capability, don't switch on the CLI type.
- ✅ Known-model registry and installed-CLI model discovery, including live Codex context windows, priority, service tiers, and per-model reasoning ladders; known models missing from the installed CLI remain visible as unavailable.
- ✅ Built-in silence watchdog (`RunWatchdog` / `WatchdogPolicy`) — one-line attach, phase-aware budgets.
- ✅ Durable per-stream output logs (crash-tolerant, fsync per line).
- ✅ Platform-owns-git guard (brand-neutral, configurable).
- ✅ Environment diagnostics (`CliRunner.InspectEnvironment()`): which CLIs are installed and signed in, plus the install command and sign-in steps for anything missing — as data (`EnvironmentReport` / `CliSetup`) and as a renderable text report.
- ✅ Quota cache · escalation · cap/gate · free event-harvest (poll harder near the limit; skip a run before it hits the wall) — with built-in probes for Claude (OAuth usage endpoint, real server-side percent) and Codex (session-log rate limits).
- ✅ Pluggable process spawner (`CliOptions.Spawner` / `ICliProcessSpawner`) — use `CliProcessSpawner.Decorate` to retain the default Windows handle scrub while adding host policy, or inject a custom launcher (e.g. a Windows PTY).
- ✅ Token usage per turn, including cache-write tokens (`cache_write=`, `UsageTokens.CacheWrite`).
- ✅ Run metrics from the event stream (`RunMetricsRecorder`) plus an optional `CodingAgentRunner.Rendering` package for Markdown/HTML UI output.
- ✅ Optional BenchmarkDotNet micro-benchmarks for adapter parsing, usage parsing and rendering hot paths.
- ✅ Built-in quota probes: `ClaudeOAuthUsageProbe` (the CLI's own usage endpoint) and `CodexSessionLogProbe` (rollout-log rate limits). The `IQuotaProbe` seam stays open for your own.

## Quickstart

```csharp
using CodingAgentRunner;
using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Events;
using CodingAgentRunner.Execution;

// Wire the library once; resolve a driver per CLI.
var runner = new CliRunner(new CliOptions());
var driver = runner.Get("claude");

// Drive a watchdog / UI from the typed event stream.
driver.OnRunEvent += (runId, evt) =>
{
    switch (evt)
    {
        case CliRunEvent.OutputDelta d:   Console.Write(d.Text); break;
        case CliRunEvent.ToolStarted t:   Console.WriteLine($"\n[tool] {t.ToolName} {t.Argument}"); break;
        case CliRunEvent.TurnCompleted c: Console.WriteLine($"\n[done] {c.UsageSummary}"); break;
    }
};
driver.OnFinished += (runId, run) =>
    Console.WriteLine($"\nRun {runId}: {run.Status} (exit {run.ExitCode}, {run.DurationSeconds:F1}s)");

var (run, error) = await driver.StartAsync(new CliRunRequest
{
    RunId = "task-1",
    Prompt = "Add a build-status badge to the README.",
    WorkingDirectory = @"C:\repo",
    Model = "claude-opus-4-8",
    ThinkingLevel = "high",
});

// ... later, to stop a run on purpose (reported as 'stopped', not a crash):
driver.Stop("task-1");
```

### Sessions: follow-ups while a turn runs

`CliRunner.OpenSessionAsync` opens a session that runs turns one after another
and accepts follow-ups while a turn is running. `Steer` sends a message into the
running turn, `Queue` holds it for the next turn, and `Interrupt` stops the turn and
sends the message next. The session starts queued turns by itself, in arrival order.

```csharp
using CodingAgentRunner.Model;
using CodingAgentRunner.Sessions;

await using var session = await runner.OpenSessionAsync(new CliSessionRequest
{
    CliType = CliTypes.Claude,
    WorkingDirectory = @"C:\repo",
});

CliTurnHandle turn = await session.StartTurnAsync(new CliTurnInput("Fix the failing build."));

// Into the running turn, or queued as the next turn.
FollowUpReceipt steer = await session.SendFollowUpAsync(
    new CliFollowUp("m-2", "Keep the public API.", FollowUpMode.Steer));
await session.SendFollowUpAsync(
    new CliFollowUp("m-3", "Then update the changelog.", FollowUpMode.Queue));

CliRunEvent.RunEnded first = await turn.Completion;

// Stop the active turn and drop what is still queued.
await session.InterruptAsync(new CliInterruptOptions(DropQueued: true));
```

Read `session.Events` with one consumer. It carries the turn output and
`FollowUpAccepted`, `FollowUpDelivered` and `FollowUpDropped`; a message that was not
delivered when the session ended comes back with its text. A CLI that cannot steer
queues the message, and the receipt names the reason (`steer-unsupported`,
`no-active-turn`). A later turn, or a new session with `ResumeSessionId`, resumes the
same CLI conversation. An idle session closes after 15 minutes by default.

| CLI | Session process | Steer | Queue | Interrupt | Resume | Minimum version |
|-----|-----------------|-------|-------|-----------|--------|-----------------|
| Claude Code (`claude`) | one `stream-json` process across turns | `priority: "next"`, at the next tool boundary | native, `priority: "later"` | `interrupt` control request | `--resume` | 2.1.327 for steer and native queue (provisional); older versions use the runner queue |
| Codex (`codex`) | one `codex app-server` process across turns | `turn/steer`, at the next model call | runner queue after `turn/completed` | `turn/interrupt` | `thread/resume` | 0.99.0; older versions run one process per turn with the runner queue |
| Antigravity (`antigravity`) | one `agy acp` process across turns | a second `session/prompt` | runner queue | `session/cancel` | `session/load` | agy 1.5.31 for steer; older versions queue steer requests |
| Antigravity print mode (`agy`) | one print process per turn | no — queued | runner queue | stops the print process | conversation id on the next turn | — |

See [docs/interactive-sessions.md](docs/interactive-sessions.md) for receipts,
cancellation and the recorded transcripts.

### Chat and task attachments

`CliRunRequest.Attachments` accepts the durable references stored with a chat or
task message. The host supplies an `IAttachmentResolver` because storage ids and
authenticated download routes belong to the application, not to the runner:

```csharp
using CodingAgentRunner.Attachments;

var runner = new CliRunner(new CliOptions
{
    AttachmentResolver = new ProjectAttachmentResolver(chatAttachmentStore),
});

var (run, error) = await runner.Codex.StartAsync(new CliRunRequest
{
    RunId = "task-with-image",
    Prompt = "Explain the build error in the pasted screenshot.",
    WorkingDirectory = @"C:\repo",
    Attachments =
    [
        new AttachmentReference("attachment:01JZ...")
        {
            FileName = "build-error.png",
            MediaType = "image/png",
            AltText = "Build output",
        },
    ],
});
```

`ProjectAttachmentResolver` in this example is application code: implement
`IAttachmentResolver` against the storage used by the chat host.

The resolver returns a `ResolvedAttachment` with an existing absolute path and
keeps that file readable for the run. The runner validates every reference before
spawning a process. Codex image attachments use its native `--image` input; every
CLI also receives the absolute paths in a delimited prompt block so an agent with
file-reading tools can open them. A missing resolver, unknown reference, relative
path, or missing file returns an actionable start error and no CLI is launched.

See [docs/chat-attachments.md](docs/chat-attachments.md) for the resolver contract
and failure behavior.

### Cheap-subagent delegation

Both Claude Code and Codex can hand a subtask to a subagent running on a smaller
model. Before a run, the runner writes two agent definitions into the CLI's own
convention — `mechanical` (Claude `haiku`) for sweeps, greps and inventories, and
`checker` (Claude `sonnet`) for verifying finished work — and appends the rule plus
the agent list to the prompt, so the primary agent knows they are there. There is no
new API: the CLI does the spawning.

```csharp
var (run, error) = await runner.Claude.StartAsync(new CliRunRequest
{
    RunId = "task-42",
    Prompt = "Rename IFoo to IBar across the solution.",
    WorkingDirectory = @"C:\repo",
});

// run.Subagents -> ["mechanical", "checker"]
```

A repository's own `.claude/agents/<name>.md` always wins — ownership comes from
creating a file, so the runner never overwrites or deletes one it did not create — and
an empty `.claude/agents/.no-runner-agents` file turns the default set off for that
project. Everything the runner created is removed again before the run's `OnFinished`
callback, so a post-run commit never picks up a generated definition. `Delegation =
new DelegationOptions { Enabled = false }` on `CliOptions` disables it for every run.

Codex runs get the definitions but not the prompt rule: `codex exec` accepts the
collab tooling without ever starting a child thread, so a delegated subtask comes back
invented rather than cheaper. See
[docs/delegation.md](docs/delegation.md) for the probe and the details.

### Prerequisites: the CLI must be installed and signed in

The library runs CLIs you already have — it does not install or authenticate
them. `InspectEnvironment()` reports what is missing and how to fix it:

```csharp
using CodingAgentRunner.Diagnostics;

var report = new CliRunner().InspectEnvironment();
if (!report.AnyReady)
{
    Console.WriteLine(report.ToText());
    // claude      NOT INSTALLED (probed 'claude')
    //             install: npm install -g @anthropic-ai/claude-code
    //             NOT SIGNED IN — Run `claude` in a terminal; the first run opens a browser sign-in ...
    //             docs: https://code.claude.com/docs/en/setup
    // ...
}

// Programmatic, per CLI:
CliEnvironmentStatus codex = report.For("codex")!;
if (!codex.Installed) Console.WriteLine(codex.Setup.RecommendedInstallCommand);
```

The static setup knowledge (install commands, sign-in steps, headless/CI auth
options, credential-file locations) is also available without probing anything,
via `CliSetup.For("claude")`. See [docs/cli-setup.md](docs/cli-setup.md) for the
per-CLI install and sign-in guide, including the non-interactive options.

### Quota with escalation caching

```csharp
using CodingAgentRunner.Quota;

// Built-in probes: Claude (the CLI's own OAuth usage endpoint — real server-side
// percent) and Codex (freshest rate_limits entry from the CLI's session logs).
// The IQuotaProbe seam stays open for your own probes.
var quota = new QuotaService(
    probes: [new ClaudeOAuthUsageProbe(), new CodexSessionLogProbe()],
    options: new QuotaCacheOptions
    {
        DefaultTtl = TimeSpan.FromMinutes(10),
        EscalationTiers =
        [
            new QuotaEscalationTier(90, TimeSpan.FromMinutes(2)),   // ≥90% used → poll every 2 min
            new QuotaEscalationTier(97, TimeSpan.FromSeconds(30)),  // ≥97% used → every 30 s
        ],
    });

QuotaReport report = quota.GetWithBackgroundRefresh(); // cached now; refreshes stale entries in the background

// Shared per-user cache: every process that opts in shares one cache file in
// the OS-native app-data dir (%LOCALAPPDATA%\coding-agent-runner on Windows,
// ~/Library/Application Support on macOS, ~/.local/share on Linux; override
// with CODING_AGENT_RUNNER_CACHE_DIR). A snapshot probed by one application
// is adopted by the others instead of re-probing; concurrent writers merge
// per CLI (freshest wins).
var shared = new QuotaService(
    probes: [new ClaudeOAuthUsageProbe(), new CodexSessionLogProbe()],
    store: FileQuotaCacheStore.Global());

// Free live updates: harvest rate-limit events from runs you execute anyway.
driver.OnRunEvent += (_, evt) => quota.Observe(driver.CliType, evt);

// Skip a run before it hits the wall.
quota.Cap("claude", stopAtPercent: 95);
if (!quota.Gate("claude").Allowed) { /* defer the run */ }
```

Quota-limit waiting is a separate opt-in policy. When a fresh probe reports a
future reset within the threshold, the runner emits `QuotaWaitStarted`, stops the
exhausted process, waits asynchronously, emits `QuotaWaitEnded`, and restarts the
same request. Unknown quota and resets outside the threshold keep the existing
failure or fallback route.

```csharp
var runner = new CliRunner(new CliOptions
{
    WaitOnQuota = new WaitOnQuotaOptions
    {
        Enabled = true,
        Threshold = TimeSpan.FromMinutes(30), // default
        QuotaService = quota,
    },
});
```

### Run metrics from events

```csharp
using CodingAgentRunner.Metrics;

var metrics = new RunMetricsRecorder();
driver.OnRunEvent += (_, evt) => metrics.Observe(evt);

driver.OnFinished += (runId, _) =>
{
    RunMetrics snapshot = metrics.Build();
    Console.WriteLine($"first output: {snapshot.TimeToFirstOutputMs / 1000.0:F1}s");
    Console.WriteLine($"output tokens/sec: {snapshot.AverageOutputTokensPerSec:F1}");
    Console.WriteLine($"cache writes: {snapshot.TotalCacheWriteInputTokens}");
};
```

Metrics are reconstructed from the same `CliRunEvent` stream your UI or watchdog
already consumes. The recorder does not poll the process or parse raw logs.
Tokens written to the prompt cache (Claude `cache_creation_input_tokens`, Codex
`cache_write_input_tokens`) are counted apart from `Input` and `Cached`, as
`TurnMetrics.CacheWriteInputTokens` and `RunMetrics.TotalCacheWriteInputTokens`.

### Optional rendering package

```csharp
using CodingAgentRunner.Rendering;

IReadOnlyList<RenderedLine> lines = MarkdownRenderer.ToLines(agentMarkdown);
string html = string.Concat(lines.Select(HtmlRenderer.SpansToHtml));
```

`CodingAgentRunner.Rendering` is opt-in and one-way (`Rendering` depends on core;
core never references `Rendering`). It maps agent Markdown onto a presentation-neutral
span/line model, injects links through a pluggable `LinkResolver`, and can materialize
Markdown or HTML for UI consumers. The default resolver (`LinkExtractor.WebDefault`)
enforces an http/https/mailto allowlist that rejects `javascript:` / `data:` targets,
so HTML output is XSS-safe by default. Event-stream consumers never pay this dependency.

## Project layout

```
src/CodingAgentRunner/
  CliRunner.cs                  entry point: resolves one ICliDriver per CLI from the catalog
  Attachments/                  durable-reference resolver contract + launch preparation
  Abstractions/                 consumer options + IUserHome/IRunLogPath providers
  Model/                        known-model registry, live discovery, thinking ladders, value types
  Events/                       CliRunEvent contract, phase machine, Interrupt + InterruptReason, watchdog
  Adapters/                     stream-json → CliRunEvent (Claude / Codex / Antigravity)
  Diagnostics/                  InspectEnvironment report + per-CLI setup knowledge (CliSetup)
  Execution/                    CliRunEngine (one engine parameterized by CliDescriptor), CliCatalog,
                                BuiltInDescriptors, LaunchSpec, hardening, clean-context, log stores, Win32 spawner
  Metrics/                      RunMetrics / TurnMetrics / RunMetricsRecorder / UsageSummaryParser
  Quota/                        quota model, escalation cache, probe contract
  Sessions/                     OpenSessionAsync sessions: Claude stream-json, Codex app-server, agy acp, one-shot fallback
src/CodingAgentRunner.Rendering/  optional, opt-in: span/line model, link injection,
                                Markdown/HTML rendering (depends on core; core does not depend on it)
tests/CodingAgentRunner.Tests/  xUnit tests
benchmarks/CodingAgentRunner.Benchmarks/  BenchmarkDotNet micro-bench: parse / metrics / render throughput
docs/                           developer wiki (architecture, the "why")
website/                        project website (static, English)
website/data/cli-performance-observations.json
                                measured end-to-end CLI performance scenario data with source-test references
```

## Build & test

```bash
dotnet build
dotnet test
```

Requires the .NET 10 SDK.

### Optional benchmarks

Micro-benchmarks of the library's own parsing, metrics and rendering overhead — the
per-line cost the host pays while reading agent output (not end-to-end *model*
benchmarks, which would mean spawning a real CLI). These are optional manual runs;
`dotnet test` and release validation do not execute BenchmarkDotNet:

```bash
dotnet run -c Release --project benchmarks/CodingAgentRunner.Benchmarks -- --filter '*'
dotnet run -c Release --project benchmarks/CodingAgentRunner.Benchmarks -- --filter '*' --job dry
```

See [benchmarks/CodingAgentRunner.Benchmarks](benchmarks/CodingAgentRunner.Benchmarks)
for the benchmark classes and the fast smoke command.

End-to-end CLI performance observations live separately in
[website/data/cli-performance-observations.json](website/data/cli-performance-observations.json).
Those rows are measured local CLI executions, and each scenario links to source-level
tests through `sourceTests`. The JSON also records `contextTokens`,
cached/cache-creation input tokens, output tokens, reasoning tokens and
`totalTokensUsed` so first-output latency can be compared against real prompt size.

### Regenerating CLI performance observations

The generator validates model lifecycle metadata, measurement dates, CLI versions,
scenario source-test references and the current-model measurement queue. It also
updates the JSON fallback embedded in the static website:

```bash
node scripts/generate-cli-performance.mjs
node scripts/generate-cli-performance.mjs --check
```

On a measurement host, write one JSON object per completed CLI run to a JSONL file,
then import and aggregate it with:

```bash
node scripts/generate-cli-performance.mjs --runs artifacts/cli-performance/runs.jsonl
```

Each raw record supplies `measuredAt`, `scenario`, `cli`, `cliVersion`, `modelId`,
`model`, `thinking`, `contextBucket`, `passed`, `wallClockMs`, `firstCliFrameMs`,
`contextTokens`, `inputTokens`, `cachedInputTokens`,
`cacheCreationInputTokens`, `outputTokens`, `reasoningTokens` and
`totalTokensUsed`. The generator groups runs by scenario, CLI, model, thinking level
and context bucket. It publishes the wall-clock median and nearest-rank P90; token
counts and first CLI frame are medians. Existing historical aggregates remain in
the file. If the required signed-in CLI version is unavailable, keep the model in
`pendingMeasurements` instead of adding synthetic timing values.

Website changes deploy through `.github/workflows/deploy-website.yml`: the platform
pushes the task result to `main`, and the workflow publishes `website/` to the
`deploy` branch.

## Releasing

Both packages (`CodingAgentRunner` and `CodingAgentRunner.Rendering`) are
published to **nuget.org** by the `release` GitHub workflow when a `v*.*.*` tag
is pushed; the package version is derived from the tag. The workflow also
creates a **GitHub Release** for the tag, with generated notes, links to the
nuget.org package pages, and the `.nupkg` files attached.

```bash
scripts/release.sh 0.1.0      # validates, tests, tags v0.1.0, pushes the tag
# scripts/pack.sh             # local pack into ./artifacts (no publish)
```

Auth uses nuget.org **Trusted Publishing** (OIDC) — there is **no API key** to
create, store, or rotate. GitHub Actions mints a short-lived OIDC token that
nuget.org validates against a Trusted Publishing policy (package owner + this
repo + `release.yml`). Nothing secret lives in the repo, the scripts, or the
workflow. While the API is pre-1.0, publish `0.x` versions.

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). Issues and PRs welcome.

## Agent Orchestrator ecosystem

CodingAgentRunner is the runner layer used by Agent Studio and pairs with Agent
Chat. See the other projects on the
[Agent Orchestrator website](https://agent-orchestrator.dev/) and in the
[agent-orc GitHub organization](https://github.com/agent-orc).

## License

[Apache-2.0](LICENSE) © 2026 Robert Mischke.

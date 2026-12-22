# Changelog

All notable changes to CodingAgentRunner are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses
[Semantic Versioning](https://semver.org/) (pre-1.0: the public API may still shift).

## [Unreleased]

## [0.10.0] - 2026-12-22

### Added

- Claude Opus 5.6 (`claude-opus-5-6`) and Claude Sonnet 5.6 (`claude-sonnet-5-6`)
  in `KnownModels`, the thinking-level table, and the price seed. Both have the
  low to max effort ladder with `medium` as default, a 1M context window, and the
  5.5 prices. They are now the newest Claude entries; they need Claude Code
  2.1.354 or later. The 5.5 models stay supported, and the `sonnet` and `opus`
  short-name mappings are unchanged.
- Tokens written to the prompt cache are now counted. Claude's
  `cache_creation_input_tokens` and Codex's `cache_write_input_tokens` appear as
  `cache_write=` in the `TurnCompleted` usage summary, as `UsageTokens.CacheWrite`,
  as `TurnMetrics.CacheWriteInputTokens` and as
  `RunMetrics.TotalCacheWriteInputTokens`. `Input` and `Cached` keep their meaning.

### Fixed

- A `null` figure in the Claude usage endpoint reply no longer drops every quota
  window. Only that figure is empty; the other windows stay. A `null` `expiresAt`
  in `.credentials.json` is read as "no expiry" instead of a corrupt file.
- A reset time in milliseconds or fractional seconds no longer makes
  `QuotaService.Observe` throw or reads as 0. Reset times in seconds and in
  milliseconds give the same moment; a value outside the calendar drops the reset
  time and keeps the event.
- A Codex session turn reports the usage of all its model requests, not only the
  last one.
- A run always ends with its result or a clear error, and Stop ends it for good
  (CAR-47). An output line the adapter cannot read no longer stops the output
  reader of a one-shot run; later events, the result and the outcome still arrive.
  `Stop` or `Forget` during a quota wait ends the run as stopped instead of
  starting the CLI again. A second start with a run id that is still starting,
  running or waiting is refused, and a `Stop` before the spawn is applied to the
  child. A subscriber that throws no longer keeps an event from the other
  subscribers or leaves `StreamAsync` open. Claude `assistant`/`user` frames with a
  non-object `message` and Codex `turn.failed` frames with a string `error` are
  read tolerantly.

## [0.9.0] - 2026-12-19

### Added

- `CliRunner.OpenSessionAsync` opens a session with ordered follow-ups, automatic
  queue draining, interrupt and resume support, and events that preserve the text
  of undelivered messages.
- Claude Code sessions keep one stream-json process across turns, send native
  steer and queue messages, and report delivery from Claude's result frames.
  Stop uses Claude's interrupt request and reads receipts on CLIs that advertise
  them. A new turn can resume the conversation after process exit.
- Codex sessions keep one app-server process on Codex 0.99.0 and newer. Follow-ups
  steer the active turn or start the next one from the queue. Stop interrupts the
  current turn, and a replacement process can resume the same thread.
- Antigravity sessions keep one `agy acp` process across turns. agy 1.5.31 and
  newer can steer an active turn. Stop sends `session/cancel`, and a replacement
  process can load the same conversation. agy print sessions deliver follow-ups
  through the runner's queue.
- Recorded Claude Code 2.1.337 steer, queue, and interrupt replays and updated the capture script for Windows and public fixtures.
- Added a recorded agy 1.5.31 steer replay that checks turn completion after the steer reply.
- Codex and Claude drivers accept a signed-in CLI config directory through
  `AcquireCleanContext(sourceHome)`. Open a session or start its first turn with
  a supplied lease to use that home across turns and process replacements.

### Removed

- Gemini CLI support. Removed `CliTypes.Gemini`, `CliRunner.Gemini`,
  `CliOptions.GeminiPath`, `CliSetup.Gemini`, and `GeminiEventAdapter`.
  `CliRunner.Get("gemini")` now rejects the unknown CLI type.
- Use `CliTypes.Agy` or `CliTypes.Antigravity` for Google models.

### Docs

- Documented the [interactive session concept](docs/interactive-sessions.md) and [provider terms research](docs/provider-terms.md).

### Fixed

- Session steer delivery events precede `TurnCompleted` for the turn that
  consumed the message in Antigravity, Codex, and Claude Code sessions.

## [0.8.0] - 2026-11-02

### Added

- The opt-in `agy` descriptor runs Antigravity print mode using stream-JSON
  stdin and stdout. It reports session ids, tool updates, token usage, and
  soft permission denials through `AgyEventAdapter`.

- Claude Haiku 5.5 in the known-model, thinking-level, and price tables. Its
  prices switch for the whole request when prompt input exceeds 100,000 tokens.
- GPT-6.1 Terra, GPT-6.1 Sol, GPT-6 Sol and Luna, and Claude Opus 5 and 5.5,
  Sonnet 5.5, and Fable 5.1 in `KnownModels`. GPT-6.1 Terra has dated standard
  API rates of $1 input, $0.05 cached input, $1.25 cache write, and $5 output
  per million tokens.
- A Codex CLI 0.166.0 JSONL fixture captured with GPT-6.1 Terra, covering the
  session, output, completion, and usage frames.
- `AntigravityCliModelDiscovery` reads the installed models from `agy models`.
- `DeniedAction` and `CliRunEvent.TurnFailed.DeniedActions` expose tool
  permissions explicitly denied by a CLI.
- `CliRunRequest.AdditionalWorkingDirectories` passes extra workspace
  directories to Antigravity as repeated `--add-dir` arguments.
- `ModelPrice.LongContextThreshold` and `LongContextRateMultiplier` apply
  higher rates to the whole request when its prompt exceeds the threshold.

- `KnownModels`, a library registry for Claude and Codex model ids, labels, vendors,
  context windows, aliases, and generation ordering. It includes `gpt-6-astra`.
- `ICliModelDiscovery` and `CliRunner.DiscoverModelsAsync`. Codex discovery runs
  `codex debug models` through the configured hardened spawner and merges the live
  response with the registry. Known models missing from an installed CLI stay visible
  with `Available=false` and a versioned note; unknown public models remain available
  with a metadata note. Claude Code has no list command, so its registry availability
  is based on the CLI version probe. Discovery has a timeout and an in-memory TTL cache.
- A `gpt-6-astra` entry in `ModelPriceCatalog.Default`.

### Changed

- The Antigravity descriptor launches `agy` with a stream-JSON prompt on stdin,
  resumes by conversation id, and parses its native session, text, tool, usage,
  and result events. Headless permission denials now end as failures even when
  the CLI exits 0. The deprecated Gemini descriptor is unchanged.
- `CliRunEngine` now reports a run as failed on exit code 0 when any parsed
  `TurnFailed` event was recorded during that run.

- Codex thinking levels use live per-model ladders when discovery supplies them.
  The static fallback matches known model ids: GPT-6.1 Sol supports `low` through
  `max`, and GPT-6.1 Terra supports `none` plus `low` through `max`; both default
  to `medium`. GPT-6 Luna and GPT-5.6 Luna stop at `max`, while GPT-6 Sol,
  GPT-6 Astra, and other known GPT-5.6 variants include `ultra`.
- Static model metadata uses a 500K Codex context window for GPT-6.1 Sol and
  native 1M windows for the listed Claude models that have them by default.
  Opus 4.6 and Sonnet 4.6 retain their 200K default windows; existing `sonnet`
  and `opus` short-name mappings remain stable. Claude Opus 5 and 5.5 and Fable
  5.1 have their full effort ladders; Opus 5.5 defaults to `medium`. The
  unlisted bare `gpt-6` id no longer inherits an `ultra` ladder.
- Claude Sonnet 5.5 cache reads cost $0.10 per million tokens from its launch
  date. The earlier $0.20 seed rate was incorrect.
- `claude-sonnet-4-5-20250929` and `gpt-5` remain resolvable but are marked
  deprecated ahead of their 2026-11-30 and 2026-12-11 retirements.
- `ModelPriceCatalog.Default` now uses a generated seed from the dated TokenEconomy
  price snapshot (catalogue 0.3.7, 2026-10-04). It includes GPT-6 Sol/Luna/6.1 Sol
  and Claude Opus/Sonnet 5.x prices with effective dates. The unsupported
  `claude-mythos-5` listing was removed. The snapshot, source version, and generated
  seed are checked together by the pricing tests.

## [0.7.0] - 2026-08-02

### Added

- **Claude adapter tolerance** for frames whose casing and value types have
  drifted across CLI releases: `rate_limit_event` is read in camelCase *and*
  snake_case (including a camelCased `rateLimitInfo` object), reset timestamps
  as unix seconds, numeric strings, or ISO-8601, and booleans as booleans or
  `"true"`/`"false"` strings. Unreadable fields degrade to null/zero instead of
  dropping the event. The `system/init` handshake frame's execution context —
  the model the CLI actually loaded, the effective permission mode, the working
  directory, and the API-key source — now travels on
  `CliRunEvent.SessionStarted` as optional properties instead of being
  discarded.

- Opt-in stream-parsing fixture replays for Claude, Codex, Gemini, and
  Antigravity cover source, diff, HTML, Markdown, image, JSON, ANSI/UTF-8 log,
  and long-line payloads. Embedded terminal-looking strings remain content;
  only each CLI's native completion frame produces `TurnCompleted`.
- `CliOptions.ClaudePromptTransport` can send Claude prompts through standard
  input instead of the final argument. The default remains `Argv`. The `Stdin`
  option avoids the Windows CreateProcess 32,767-character command-line limit,
  Linux's 128 KiB single-argument limit, and exposing the full prompt through
  `ps` or `/proc/<pid>/cmdline` on shared hosts.
- **Cheap-subagent delegation as run configuration.** Before a Claude or Codex run
  the runner materializes a curated agent set into the CLI's own convention
  (`.claude/agents/*.md`, `.codex/agents/*.toml`): `mechanical` on Claude `haiku` for
  mechanical sweeps and `checker` on Claude `sonnet` for verifying finished work. The
  run prompt gets a `<delegation-economy>` block naming the rule and the available
  agents. There is no new API — the CLI does the spawning. Ownership is established by
  creating a file (`FileMode.CreateNew`), never by reading one, so a definition already
  in the workspace always wins and is never overwritten or deleted whatever it
  contains; an empty `.claude/agents/.no-runner-agents` file opts a project out; and
  every file a run created is removed *before* the run's terminal callbacks, so a host
  that commits from `OnFinished` cannot pick one up.
  `CliOptions.Delegation` (`DelegationOptions`) configures or disables it, and
  `CliRunInfo.Subagents` reports what a run had available. Codex runs get the
  definitions but not the prompt rule: probed against codex-cli 0.145.0, `codex exec`
  accepts the collab tooling but starts no child thread and the model then reports an
  invented result — see `docs/delegation.md`.
- Claude `Task` tool calls now report which subagent ran (`ToolStarted("Task",
  "<subagent>")`, read from the frame's `subagent_type`), and Codex `collab_tool_call`
  / `agent_spawn` items report the collab tool or agent name instead of a bare item
  type.
- **Chat/task attachment resolution** through a host-supplied
  `IAttachmentResolver`. Runs validate durable references before spawn, add
  absolute file paths to agent context, and pass images through Codex's native
  image input. Missing or stale references now return an actionable start error.

### Fixed

- Claude `system` frames with a `task_*` subtype — a delegated subtask reporting in —
  now map to `Heartbeat` instead of `SessionInitializing`. Read as session frames they
  pulled the run's phase back out of `ToolExecuting` while the delegation tool was
  still running, which swapped the watchdog's tool silence budget for the tighter
  session-initializing one, and `task_progress` did not count as activity. A delegated
  subtask that ran long while streaming only progress frames could therefore be
  reported hung, and stopped under `autoStop`, while it was working normally.
- **Behavior change:** clean-context credential seeds now use a hardlink, then a
  symbolic link, with a copy only when neither link is available. Claude
  `.credentials.json` and Codex `auth.json` therefore share in-place OAuth token
  refreshes with the source home. Claude `settings.json` and Codex `config.toml`
  remain independent copies.

## [0.6.0] - 2026-07-22

### Added

- **Wait-on-Quota**, a per-run library option: on a limit-hit, the runner checks
  the CLI's own quota status and, if the reset falls under a configurable
  threshold, pauses and resumes on the same CLI instead of switching to a
  fallback. Configured via `CliOptions`; the decision itself lives in a small,
  independently testable `QuotaWaitPolicy`.
- **Typed CLI diagnostics** — a new `CliRunEvent` case for warnings and other
  structured diagnostics surfaced on stderr or a CLI's own protocol channel,
  plus richer session and turn metadata (session id propagation, turn usage
  summaries). Repeated diagnostics are coalesced (`DiagnosticCoalescer`) so a
  noisy CLI reports one deduplicated event with a count instead of a flood of
  duplicates. The Codex adapter gained the most surface here, extracting
  plugin- and warning-level detail its protocol already carries.

### Changed

- Repository references (readme, package/repository URLs, release workflow)
  now point at the `agent-orc` GitHub org, following the project's transfer
  and short rename.
- The runner's page on the project website was relaunched with self-hosted
  fonts (Inter, Space Grotesk, JetBrains Mono) instead of a CDN font
  dependency.

## [0.5.0] - 2026-07-10

### Added

- **`CodingAgentRunner.Pricing`** — one library of per-model API prices, with history,
  plus a pure cost API over it. This replaces scattered, hardcoded price tables: every
  token-cost computation goes through one deterministic, unit-tested source.
  - `ModelPriceCatalog` with `ResolvePrice(model, atUtc)`, `ComputeCost(model, usage, atUtc)`,
    `Find(model)`, and a `Listings` "list endpoint". `ModelPriceCatalog.Default` is the seeded
    catalog; you can also build one from your own `ModelListing` set.
  - **Prices have history.** Each model carries a list of `ModelPrice` entries keyed by
    `ValidFrom` (inclusive, UTC). A run's cost is computed with the price valid *at the run's
    timestamp*, so historic entries are kept, not overwritten — e.g. Claude Sonnet 5 seeds its
    introductory rate now and its standard rate from 2026-09-01.
  - **Unknown and unpriced models are explicit, never a silent `$0`.** An unknown id resolves
    to `PriceStatus.UnknownModel`; a known-but-unpriced model to `PriceStatus.NoPriceForDate`.
    In both cases `CostBreakdown.Total` is `null`.
  - `TokenUsage(Input, Output, CacheRead, CacheWrite)` input and a per-component `CostBreakdown`
    (`InputCost` / `OutputCost` / `CacheReadCost` / `CacheWriteCost` + nullable `Total`).
  - Model ids and aliases resolve case- and dot/dash-insensitively (`claude-opus-4.8`,
    `gpt-5-6`, dated snapshots).
- **Seed data** for the Claude 4.x/5 families (confirmed input/output rates, with Anthropic's
  documented cache multipliers: cache-read 0.1x input, 5-minute-TTL cache-write 1.25x input) and
  the OpenAI gpt-5.x families (listed as known models with no published rate yet). Numbers that
  could not be confirmed against an authoritative source are marked `Unconfirmed` or left unpriced
  rather than invented.

## [0.4.0] - 2026-07-10

### Added

- `CliThinkingLevels.Ultra` (`"ultra"`) — the top Codex reasoning rung, one step
  above `xhigh`. Codex validates this value server-side; a run that requests it now
  passes `-c model_reasoning_effort="ultra"` instead of falling back to the CLI
  config default.
- Recognition of the **gpt-5.6** Codex model family (prefix match on `gpt-5.6`,
  covering `gpt-5.6-sol`, plain `gpt-5.6`, and future variants) as supporting the
  full ladder including `xhigh` and `ultra`. A UI reading `CliCapabilities`
  (New Task dialogs, ladders) now offers those rungs for gpt-5.6 models.
- `CliThinkingLevels.DisplayName(level)` — short human labels for the rungs
  (`"Extra High"`, `"Ultra"`, …); unknown ids are echoed back rather than dropped.

### Unchanged

- Older Codex models keep their existing gating: `gpt-5` and `gpt-5-codex` top out
  at `high`, `gpt-5.5` at `xhigh` (no `ultra`).
- Claude, Gemini, and Antigravity ladders are unaffected; `ultra` is Codex-only and
  never leaks into a Claude ladder (Claude tops out at `max`).

## [0.3.1]

Baseline for this changelog.

[0.8.0]: https://github.com/agent-orc/runner/releases/tag/v0.8.0
[0.7.0]: https://github.com/agent-orc/runner/releases/tag/v0.7.0
[0.6.0]: https://github.com/agent-orc/runner/releases/tag/v0.6.0
[0.5.0]: https://github.com/agent-orc/runner/releases/tag/v0.5.0
[0.4.0]: https://github.com/agent-orc/runner/releases/tag/v0.4.0
[0.3.1]: https://github.com/agent-orc/runner/releases/tag/v0.3.1

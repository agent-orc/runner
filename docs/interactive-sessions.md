---
tags: [execution-and-runner, docs, architecture, reliability]
taggingStatus: tagged
---

# Interactive sessions: follow-up input during a running turn

CAR-30 implements the runner API and the one-process-per-turn fallback. CAR-31
implements Claude Code sessions over stream-json. CAR-32 adds Codex sessions
over app-server. CAR-33 covers the remaining providers. CAC-33 covers the composer in coding-agent-chat.

## Goal

A person can keep typing while an agent works. Each message reaches the agent
in the best way its CLI supports, and nobody has to press Send a second time:

| Mode | Meaning |
|---|---|
| `Steer` | The message goes into the running turn. The provider controls when the model reads it. |
| `Queue` | The message waits until the turn ends and then starts the next turn by itself. |
| `Interrupt` | The running turn stops now, then the message starts the next turn. |

When a CLI cannot steer, a `Steer` request is queued and the receipt says so.
A follow-up is never dropped silently: if a session ends before a message was
delivered, the session reports it with its text so the host can show it as not
delivered.

## One-shot runs (runner 0.8.0)

- One process per turn. The prompt goes in through argv or one stdin payload,
  and stdin is closed right after it (`Execution/CliRunEngine.cs`, the `finally`
  around the stdin write).
- `ICliDriver.SendInput` writes to that closed stdin, so it has no effect.
- `ICliDriver.Stop` ends the process (SIGINT for agy on Linux, then kill).
- No event reports that a user message was accepted during a turn.
- Agent Studio therefore queues a follow-up until the run ends, or stops the run
  and resumes it with the new message.

## What each CLI offers (checked 15 December 2026)

| CLI | Native steer | Native queue | Interrupt | Minimum version |
|---|---|---|---|---|
| Claude Code | stream-json user message with `priority: "next"` (default): read after the running tool calls, same turn | `priority: "later"`: new turn after this one | `interrupt` control request; receipts list still-queued ids | `next`/`later`: current; `now` with human origin 2.1.286; interrupt receipts 2.1.205 |
| Codex | `codex app-server` method `turn/steer` `{threadId, input, expectedTurnId}` | none; the client sends `turn/start` after `turn/completed` | `turn/interrupt` `{threadId, turnId}` | 0.99.0 (11 Feb 2026) |
| Antigravity | `agy acp`: a second `session/prompt` while a turn runs steers it | none over ACP; the TUI setting `queuedMessages` is not exposed | `session/cancel` | 1.5.0; use 1.5.31 or newer (fix for hanging steered prompts) |
| Gemini CLI | none: over ACP a second `session/prompt` aborts the first | none | `session/cancel` | n/a |

Details and sources:

- **Claude Code.** Start `claude -p --input-format stream-json --output-format stream-json --verbose`
  and keep stdin open. Prompts are `SDKUserMessage` frames. The streaming input
  guide says "A message you send during tool calls reaches Claude after those tool calls finish.
  Claude then answers it and your earlier message in one response. If the turn
  ends first, Claude starts a new turn for it."
  ([streaming input](https://code.claude.com/docs/en/agent-sdk/streaming-vs-single-mode),
  [TypeScript reference](https://code.claude.com/docs/en/agent-sdk/typescript)).
  `priority: "now"` interrupts unless the message carries `origin: {kind: "human"}`,
  in which case background-capable work moves to the background. The ACP adapter
  `claude-agent-acp` switched its steer from `now` to `next` because `now` cut
  replies off mid-sentence ([PR #1809](https://github.com/agentclientprotocol/claude-agent-acp/pull/1809)).
  The result message lists answered messages in `user_message_uuids` and waiting
  ones in `queued_turn_count`. Resume with `--resume <id>`.
  Raw-stdin `priority` is **unverified** on Claude Code 2.1.327 (15 December
  2026). The installed CLI reported no sign-in through `claude auth status`.
  The runner provisionally enables native steer and queue at 2.1.327 and above.
  The synthetic transcripts pin the wire shape against the published
  [Agent SDK 0.3.347 type excerpt](../tests/contracts/claude-agent-sdk/0.3.347.d.ts).
- **Codex.** `codex app-server` speaks JSON-RPC over stdio: `initialize`,
  `thread/start`, `thread/resume`, `turn/start`, `turn/steer`, `turn/interrupt`,
  and notifications such as `turn/started`, item deltas and `turn/completed`.
  `turn/steer` fails when no turn is active, does not emit a new `turn/started`,
  and rejects overrides (`model`, `cwd`, `sandboxPolicy`, `outputSchema`)
  ([app-server docs](https://learn.chatgpt.com/docs/app-server),
  [PR #10821](https://github.com/openai/codex/pull/10821)). The Codex TUI uses the
  same split since 0.98.0: Enter steers a running task, Tab queues. The TypeScript
  SDK has no steer; the Python SDK exposes `TurnHandle.steer()` on top of the
  app-server. The runner's [Codex session](#codex-sessions) uses the wire protocol directly.
- **Antigravity.** `agy acp` speaks Agent Client Protocol v1 over stdio
  (`initialize`, `session/new`, `session/load`, `session/prompt`, `session/cancel`).
  The 1.5.0 changelog (4 Nov 2026) adds "steering a running turn by sending
  another prompt"; 1.5.31 fixes hanging steered turns. Print mode
  (`agy -p --input-format stream-json`) handles one prompt per `result` and has no
  interrupt over stdin, so it can only queue
  ([headless docs](https://antigravity.google/docs/cli/headless)). The Python SDK
  `google-antigravity` queues and has no steer. ACP v2 (RFD, preview) will allow
  prompts during active work; explicit steer/queue delivery is still an open RFD
  ([PR #1261](https://github.com/agentclientprotocol/agent-client-protocol/pull/1261)).
- **Gemini CLI.** A second `session/prompt` over ACP aborts the pending one
  ([issue #30048](https://github.com/google-gemini/gemini-cli/issues/30048)).
  Steering exists only in the interactive TUI behind `experimental.modelSteering`.
  The runner's Gemini descriptor is deprecated; it gets queue-only capabilities.

## Protocols, not SDK packages

The runner is a .NET library. The official SDKs are thin clients of the same
protocols: the Claude Agent SDK writes stream-json to the `claude` binary, the
Codex Python SDK drives `codex app-server`, and ACP clients drive `agy acp`.
The runner speaks these protocols directly:

- One runtime and no Node or Python sidecar on the hosts.
- The runner starts the unmodified official binaries with the vendor's own sign-in.
  That matters for the provider terms (see [provider-terms.md](provider-terms.md)):
  Anthropic does not allow Agent SDK products to offer claude.ai login without
  approval, but it allows driving the unmodified Claude Code binary.
- The SDK type definitions and the app-server JSON schema serve as contracts:
  tests check the runner's messages against them.

## Runner API

```csharp
public interface ICliSession : IAsyncDisposable
{
    string SessionId { get; }
    CliSessionCapabilities Capabilities { get; }
    IAsyncEnumerable<CliRunEvent> Events { get; }

    Task<CliTurnHandle> StartTurnAsync(CliTurnInput input, CancellationToken ct = default);
    Task<FollowUpReceipt> SendFollowUpAsync(CliFollowUp followUp, CancellationToken ct = default);
    Task InterruptAsync(CliInterruptOptions options, CancellationToken ct = default);
}

public sealed record CliSessionCapabilities(
    bool Steer, SteerPoint SteerPoint, bool NativeQueue, bool Interrupt, bool Resume);

public enum FollowUpMode { Steer, Queue, Interrupt }
public enum FollowUpDelivery { Steered, Queued, NewTurn, Dropped }
public sealed record FollowUpReceipt(string FollowUpId, FollowUpDelivery DeliveredAs, string? Reason);
```

New events on the existing `CliRunEvent` stream:

- `FollowUpAccepted(id, deliveredAs)`: the session took the message.
- `FollowUpDelivered(id, turnId)`: the agent read it (Claude `user_message_uuids`,
  Codex steer response, agy prompt response) or it started a turn.
- `FollowUpDropped(id, text, reason)`: the session ended before delivery.

### Opening and using a session

`CliRunner.OpenSessionAsync(CliSessionRequest, ct)` opens an idle session. The
request selects a built-in descriptor, working directory, optional model and
provider resume id, and an idle timeout of 15 minutes by default. The timeout
must be positive. `SessionId` identifies the open runner session. To resume a
conversation in a new session, use the provider id from
`CliRunEvent.SessionStarted` as `CliSessionRequest.ResumeSessionId`. Resume
requires a compatible id and access to the CLI context that holds the history.

`StartTurnAsync` takes a `CliTurnInput` with the prompt and per-turn launch
options. It returns a handle whose `TurnId` matches `CliRunEvent.RunId` and whose
`Completion` yields the terminal `RunEnded` event, including for a failed start.
A second explicit start while a turn is active throws
`InvalidOperationException`. Automatic turns reuse the current launch options and
take their text and attachments from the follow-ups. Sessions use the shared CLI
context by default. When a turn requests a clean context, the session retains a
runner-owned clean home until session close. Caller-supplied leases remain
caller-owned.

### Claude Code sessions

`OpenSessionAsync` probes `claude --version` before returning capabilities. The
session opens its process on the first input. It applies the Claude descriptor's
model, effort, permission mode, and system-prompt extension to the launch.
Later explicit turns can omit launch options to inherit them, or repeat the
existing options. Different launch options while the child is open cause
`InvalidOperationException`. Each message can supply its own attachments.
Runner-created clean Claude homes start empty and are kept for the session.
Use Claude's own sign-in in the selected context.

The session writes newline-delimited user frames with a UUID. During an active
turn, `SendFollowUpAsync` writes `priority: "next"` for `Steer` and
`priority: "later"` for `Queue`. The session reports acceptance through the
receipt and emits `FollowUpDelivered` with the actual turn ID when a result
includes the UUID. It uses `queued_turn_count` to track automatic turns, which
Claude may combine. Each result completes that turn and leaves stdin open.

Claude sessions advertise `Steer=true`, `SteerPoint=ToolBoundary`,
`NativeQueue=true`, `Interrupt=true`, and `Resume=true` when the version probe
reports at least 2.1.327. An older or unknown version uses a runner-managed
queue and advertises `Steer=false`, `SteerPoint=Unknown`, and
`NativeQueue=false`. A steer request during one of those turns receives
`Queued` with `steer-unsupported`. A steer request while idle starts a turn
and receives `Queued` with `no-active-turn`.

`InterruptAsync` sends the `interrupt` control request and waits for the
matching control response and turn result. With `interrupt_receipt_v1` in
`system/init`, the response lists the UUIDs that remain queued in `still_queued`.
The session reports delivery for UUIDs the interrupted result consumed. It uses
the result's queue count when the result follows the receipt. When an error
result arrives first, a subsequent receipt accounts for cancellations.
`DropQueued=true` clears the runner queue and asks Claude to cancel its queue
when `interrupt_cancel_queued_v1` is advertised. If the CLI cannot cancel a
native backlog or fails to complete the interrupt exchange, the runner stops
the child. An `Interrupt` follow-up submits its text after the interrupted turn.

After process exit the session reports unconfirmed follow-ups with their
original text. A new explicit turn uses `--resume` with the latest provider
ID reported by `SessionStarted` when the context still matches. Caller
cancellation of an active turn, disposal, and idle timeout close the child.
Native sessions leave quota retries to the caller so accepted input is sent once.

To capture signed-in Claude CLI transcripts of raw-stdin steer, queue, and
interrupt, run `node scripts/capture-claude-session.mjs` from the repository root.

### Codex sessions

`OpenSessionAsync` probes `codex --version` through the configured process
spawner. Codex 0.99.0 and newer advertise `Steer=true`,
`SteerPoint=ModelCall`, `NativeQueue=false`, `Interrupt=true`, and `Resume=true`.
Older or unrecognized versions use the one-process-per-turn fallback. They
report `steer-unsupported` for steer requests during a running turn.

The first input opens one `codex app-server` child over stdio. The runner sends
`initialize` and `initialized`, then `thread/start` for a new conversation or
`thread/resume` for a supplied provider ID. Each turn uses `turn/start` on that
thread. `SessionStarted.SessionId` contains the provider thread ID. A resume
reply with a missing or different thread ID fails before sending the prompt.
The next explicit turn after process exit opens a replacement child and
resumes that thread. After idle close, open a new session with the exposed ID as
`ResumeSessionId` and the same CLI context. The runner reports an interrupted
connection as a failed turn and preserves the text of undelivered follow-ups in
`FollowUpDropped` events.

The turn that opens the thread selects the descriptor's model, reasoning
effort, sandbox, and approval policy for the session process. The default unattended approval
policy is `never`. Codex `Tuning` supplies config overrides such as
`approval_policy`, and `Custom` permission mode defers sandbox and approval
settings to Codex configuration. Later explicit turns can omit launch options
to inherit them or repeat the originals. Different launch options throw
`InvalidOperationException`. Each message can supply its own attachments.
Runner-created clean Codex homes start empty, including on the fallback path.
Use Codex's own sign-in in the selected context.

`Steer` sends `turn/steer` with the thread ID and the CLI turn ID as
`expectedTurnId`. The successful reply confirms the turn ID and produces a
`Steered` receipt and `FollowUpDelivered` on the running turn. If that turn
has ended or has yet to be acknowledged, the follow-up goes into the runner
queue with `no-active-turn`.
Other explicit steer rejections fall back with `steer-rejected`. A follow-up
keeps its original position among queued messages. If the turn ends during
attachment resolution for a steer, the session cancels that attempt and waits
for it to finish before resolving the attachment for the queued turn. If the connection fails
before Codex confirms a steer, the session reports `steer-unconfirmed` and
preserves the text in `FollowUpDropped`.

`Queue` waits for `turn/completed`, then starts the next turn with the waiting
messages joined by `\n\n---\n\n`. A completion frame with a non-terminal
status fails the turn and reports pending messages as undelivered.
`InterruptAsync` and an interrupt follow-up
send `turn/interrupt` with the current thread and CLI turn IDs. Stop waits for
the terminal notification and keeps a responsive child available for later
turns. A timed-out interrupt closes the child so the next turn can resume the
thread in a replacement process.

On 15 December 2026, Codex 0.166.0 acknowledged `turn/steer` and emitted the
steered `userMessage` while `sleep 5` was still running. The command finished
about 4.8 seconds later. The first model response after it contained the
requested marker, `CARSTEER`, and both inputs shared one turn ID. In that run
Codex accepted the input during the tool call and applied it at the next model
call. [Recorded transcript](../tests/fixtures/codex/steer.recorded.jsonl)

### One-shot fallback

Gemini, the Antigravity descriptors, and older Codex versions use the fallback. It advertises `Steer=false`,
`SteerPoint=Unknown`, `NativeQueue=false`, and `Interrupt=true`. `Resume` comes
from the descriptor. A follow-up accepted with an active turn returns `Queued`.
When idle, it starts a turn immediately and returns `NewTurn`, or `Queued` with
`no-active-turn` for a steer request. An interrupt follow-up stops the current
turn and joins earlier queued messages in the next prompt. That prompt joins
messages with `\n\n---\n\n` and carries their combined attachments.

Read the session event stream with one consumer. A receipt confirms acceptance.
The fallback emits `FollowUpDelivered` when turn output acknowledges the prompt.
The queue drains after clean exit or a deliberate interrupt. If a process fails
or the turn token cancels it, the fallback reports pending messages as dropped.
A failed child leaves the session available for an explicit new turn, which can
resume the last compatible conversation in the same context.

### Cancellation and close

An already-cancelled operation has no effects. The token for `StartTurnAsync`
also stops its turn if cancelled after the handle is issued. Cancelling a send
after acceptance leaves the accepted message in the session. `InterruptAsync`
waits for the interrupted turn to terminate. With `DropQueued=true` it drops
waiting messages with the supplied reason, or `interrupted` by default.
Cancelling that wait after the stop request leaves the stop in effect.

Disposal stops the active turn and reports remaining undelivered messages.
Idle timeout closes the session and its event stream after the configured
period. Starting, sending to, or interrupting a closed session throws
`ObjectDisposedException`.

### Rules

Rules:

1. Order is kept. Queued follow-ups go out in the order they arrived.
2. The session drains follow-ups automatically. Claude can drain its native
   queue. Codex and the one-shot fallback join waiting messages with separators.
3. `Steer` falls back to `Queue` when the CLI cannot steer or no turn is active;
   the receipt names the reason (`steer-unsupported`, `no-active-turn`).
4. Idle sessions stay open for 15 minutes by default. Resume uses the provider
   conversation ID through Claude `--resume`, Codex `thread/resume`, or the
   provider's corresponding operation.
5. The one-shot `CliRunner` API stays unchanged for callers that do not need
   sessions.

## Chat library (coding-agent-chat)

- The composer stays usable while a turn runs.
- Enter sends a follow-up as `Steer`, Tab as `Queue`, Stop interrupts. The hint
  under the composer says what Enter will do for the current CLI ("goes into the
  running turn" or "is sent when the turn ends").
- Each follow-up shows its state: waiting, in the running turn, queued for the
  next turn, sent as next turn, not delivered (with Send again).
- A `FollowUpController` in `coding-agent-chat/core` sends queued follow-ups when
  the host reports the end of a turn, for hosts without a session runtime.

## Agent Studio

- Chat turns run in runner sessions. The Codex app-server runtime of AGT-5105
  moves onto `ICliSession`; AGT-5107 (Claude) and AGT-5108 (agy) adopt it.
- Send now becomes `Steer` (AGT-5106) instead of stop and restart.
- Card runs accept steer messages while they run: the task server hands the
  message to the host that runs the attempt, and the host calls
  `SendFollowUpAsync`. Today a queued steer is deleted when the card completes
  (`superseded-by-completion`); after this change an undelivered steer is shown
  as not delivered instead.

## Open points

- Claude: retest raw-stdin `priority` with a signed-in CLI and confirm the
  minimum version.
- Codex: fleet sign-in configuration (see [provider terms](provider-terms.md)).
- Antigravity: how the first `session/prompt` resolves when a second one steers.
- Gemini CLI: steering over ACP is not available; revisit when ACP v2 ships.

---
tags: [execution-and-runner, docs, architecture, reliability]
taggingStatus: tagged
---

# Interactive sessions: follow-up input during a running turn

CAR-30 implements the runner API and the one-process-per-turn fallback. CAR-31
implements Claude Code sessions over stream-json. CAR-32 adds Codex sessions
over app-server. CAR-33 adds Antigravity sessions over ACP. CAC-33 covers the composer in coding-agent-chat.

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

## What each CLI offers (checked 15–16 December 2026)

| CLI | Native steer | Queue delivery | Interrupt | Minimum version |
|---|---|---|---|---|
| Claude Code | stream-json user message with `priority: "next"` (default): read after the running tool calls, same turn | `priority: "later"`: new turn after this one | `interrupt` control request; receipts list still-queued ids | `next`/`later`: current; `now` with human origin 2.1.286; interrupt receipts 2.1.205 |
| Codex | `codex app-server` method `turn/steer` `{threadId, input, expectedTurnId}` | Runner queue. The client sends `turn/start` after `turn/completed`. | `turn/interrupt` `{threadId, turnId}` | 0.99.0 (11 Feb 2026) |
| Antigravity (`antigravity`) | A second `session/prompt` over `agy acp`. Runner replay verified with a recorded agy 1.5.31 transcript. | Runner queue | `session/cancel` | Runner enables steer at 1.5.31 (fix for hanging steered prompts) |
| Antigravity print mode (`agy`) | Queue only | Runner queue | Stop the print process | n/a |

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
  The result message lists answered messages in `user_message_uuids`. Resume
  with `--resume <id>`. The runner provisionally enables native steer and queue
  at 2.1.327 and above. The synthetic transcripts pin the wire shape against the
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

For native steers, `FollowUpDelivered` precedes `TurnCompleted` for the turn
that consumed the message. Codex and Antigravity wait for outstanding steer
receipts before publishing turn completion. Claude reports consumed UUIDs
from the result before publishing its completion event.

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
runner-owned clean home until session close.

For Codex and Claude, supply a lease using `CliSessionRequest.CleanContextLease`
or `CliTurnInput.CleanContextLease` on the first turn. The lease overrides
`ContextMode` and is used by subsequent turns and replacement processes that
resume the conversation. Later turns may omit it or repeat the same lease.
Supplying a different lease raises `InvalidOperationException`. Opening a
session with a disposed lease or one belonging to another CLI raises
`ArgumentException`. Keep the lease alive until the session closes, then
dispose it in the host.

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
includes the UUID. A positive `queued_turn_count` or a sent message whose UUID
still awaits acknowledgement signals an automatic turn. Claude may combine
queued messages. Each result completes that turn and leaves stdin open.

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

The [recorded transcripts](../tests/fixtures/claude/) verify raw-stdin
`priority` on signed-in Claude Code 2.1.337 on Windows on 15 December 2026.

- Steer sent `priority: "next"` during `sleep 5`. One result listed both
  message UUIDs and the reply contained `CARFOLLOWUP`.
- Queue sent `priority: "later"` during `sleep 5`. The first result listed
  only the first UUID and reported `queued_turn_count: 0`. Claude started a
  second turn on its own and listed the follow-up UUID in that result.
- Interrupt during `sleep 15` produced a successful `control_response` with
  `still_queued: []`, followed by a result with subtype `error_during_execution`.

To capture new transcripts, sign in to Claude Code and run
`node scripts/capture-claude-session.mjs` from the repository root. The script
uses the CLI on PATH, including Windows `claude.exe` and npm `claude.cmd`.
Set `CLAUDE_BIN` to use a specific executable or shim for the version probe,
sign-in check, and capture. The script limits the fields saved from
`system/init`, removes MCP tool names from its tool list, drops rate-limit
events, and redacts workspace and home paths, email addresses, and Anthropic
API keys before writing.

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

### Antigravity sessions

`OpenSessionAsync` with `CliTypes.Antigravity` probes `agy --version` using
`CliOptions.AntigravityPath`. The first input starts one `agy acp` process and
negotiates ACP v1 with empty client capabilities. The session advertises
`SteerPoint=Unknown`, `NativeQueue=false`, `Interrupt=true`, and `Resume=true`.
`Steer=true` requires agy 1.5.31 or newer. An older or unknown version uses
the same ACP session and queues steer requests during a turn with
`steer-unsupported`. Steer while idle starts a turn with `Queued` and
`no-active-turn`. [ACP initialization](https://agentclientprotocol.com/protocol/v1/initialization)

The runner uses `session/new` to open a conversation. `SessionStarted.SessionId`
contains the opaque provider ID. When a child exits, its active turn fails and
the runner reports unconfirmed follow-ups with their text. The next explicit
turn opens another child and loads the same ID with `session/load`. A new
session can also load an ID via `ResumeSessionId`. Loading requires the agent
to advertise `loadSession` and have access to the saved conversation. The
runner consumes the history replay during setup before enabling turn events.
[ACP session setup](https://agentclientprotocol.com/protocol/v1/session-setup)

`Queue` joins waiting messages in submission order with `\n\n---\n\n`
and sends them after the current turn. `Steer` sends another `session/prompt`
for the same provider ID while the first is outstanding. Each request has its
own JSON-RPC ID. The runner waits for both replies before ending the logical
turn. A steer reply with a recognized stop reason other than `cancelled`
confirms delivery, and its stop reason governs the outcome if the original
prompt has already finished or was superseded. A steer rejected before
dispatch can join the queue in its original position. A cancelled steer or a lost reply preserves the text in
`FollowUpDropped` when delivery could not be confirmed. The runner sends one
steer request at a time. Follow-ups still waiting when the steer window closes
go through the queue. A malformed prompt reply fails the turn and closes the
child so the next explicit turn can load the conversation on a fresh connection.
[Antigravity ACP guide](https://antigravity.google/docs/ide/extensions/acp#work-with-the-agent)

On 16 December 2026, agy 1.5.31 on Windows accepted a steer while a shell
tool was still running. The first prompt replied with `end_turn` and its own
usage when the steer arrived. The tool then completed, agy streamed
`DONE CARSTEER`, and the steer prompt replied with `end_turn` and its own
usage. The replay verifies that the runner ends the turn after the steer
reply. [Recorded transcript](../tests/fixtures/agy/steer.recorded.jsonl)

Synthetic ACP v1 replays also cover an original reply of `cancelled` or
`end_turn` and replies arriving in either order.
[Fixture contract](../tests/fixtures/agy/README.md)

Stop sends the `session/cancel` notification and waits for the outstanding
prompt replies. A responsive child stays open for subsequent turns. If
cancellation does not settle within the stop timeout, the runner closes the
child. Disposal and idle expiry also close the child. Agent text, tool calls
and plans stream as existing run events.
[ACP prompt lifecycle](https://agentclientprotocol.com/protocol/v1/prompt-turn)

The first input sets the model and effort through agy's advertised ACP config
options. Workspace-write selects `accept-edits`; read-only selects `plan`
and requests the terminal sandbox. YOLO is the default and allows permission
requests once. Other modes apply agy's policy first. For any remaining request,
the runner emits `ApprovalRequested` and selects the agent's one-time
rejection option when offered. Requests with malformed permission options or
duplicate option IDs receive the ACP `cancelled` outcome, as do pending
requests at cancellation. Use agy to sign in before opening a conversation. Later
turns can omit launch options to inherit them or repeat the originals. Changes
to those options throw `InvalidOperationException`. Each message has its own
attachments, which the runner includes as resolved local paths in the prompt.
[Antigravity ACP options and permissions](https://antigravity.google/docs/ide/extensions/acp#models-thinking-level-and-modes)

### One-shot fallback

Antigravity print mode (`CliTypes.Agy`) and older Codex versions use the fallback.
It advertises `Steer=false`, `SteerPoint=Unknown`, `NativeQueue=false`, and `Interrupt=true`. `Resume` comes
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
   queue. Codex, Antigravity ACP and the one-shot fallback join waiting messages with separators.
3. `Steer` falls back to `Queue` when the CLI cannot steer or no turn is active;
   the receipt names the reason (`steer-unsupported`, `no-active-turn`).
4. Idle sessions stay open for 15 minutes by default. Resume uses the provider
   conversation ID through Claude `--resume`, Codex `thread/resume`, Antigravity
   ACP `session/load`, or the provider's corresponding operation.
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

- Claude Code 2.1.327 remains the provisional minimum for native steer and queue.
  Confirm that version with a signed-in capture.
- Codex: fleet sign-in configuration (see [provider terms](provider-terms.md)).

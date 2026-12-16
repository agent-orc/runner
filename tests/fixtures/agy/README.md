# Antigravity ACP fixtures

Each line after the header holds the JSON-RPC message as sent or received on
stdio. `in` is written to agy and `out` is read from it. `/workspace` stands for
the test working directory. The transcripts use synthetic IDs.

The synthetic frames follow [the ACP v1 schema at 91c4895](https://github.com/agentclientprotocol/agent-client-protocol/blob/91c489551d6edf0211e3364a7cd2fe6d4bb6fc95/schema/v1/schema.json).
The [Antigravity ACP guide](https://antigravity.google/docs/ide/extensions/acp)
documents steering with another prompt. It does not specify which prompt
reply arrives first or the original prompt's stop reason. The steer replay
uses an original `cancelled` reply followed by a steer `end_turn` reply. The
test also varies the order and exercises an original `end_turn` reply.
The queue fixture supplies the wire sequence for an agy that cannot steer.

`steer.recorded.jsonl` comes from agy 1.5.31 on 16 December 2026. The first
prompt ended with `end_turn` and its own usage when the steer arrived.

Use `python3 scripts/capture-agy-session.py` with agy 1.5.31 or newer and an
existing sign-in to record the two prompt replies during a slow tool call.
The script checks `agy login --status` and prints the stop reasons after it
writes the transcript.

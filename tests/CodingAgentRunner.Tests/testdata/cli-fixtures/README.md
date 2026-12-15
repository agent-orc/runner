# CLI stream parsing fixtures

These JSONL captures model the content shapes involved in incident 2417. Each
supported CLI has its own native stream frame shape. The shared expected file
contains the exact visible payloads that every adapter must emit.

The fixture matrix covers source code, diffs, HTML, Markdown, an image reference,
nested JSON, ANSI-coloured UTF-8 logs, and a physical JSONL line longer than
16 KiB. Terminal-looking strings inside content are data. Only the final native
CLI completion frame may produce `TurnCompleted`.

The suite is not part of the default fast test run. Run it explicitly with:

```powershell
$env:CODING_AGENT_RUNNER_STREAM_FIXTURES = '1'
dotnet test --filter Category=StreamParsingFixtures
```

`codex/0.166.0-terra.jsonl` is a Codex CLI 0.166.0 capture from 2026-11-02.
It was produced with `codex exec --experimental-json --skip-git-repo-check
--sandbox read-only -m gpt-6.1-terra -c 'model_reasoning_effort="none"' -`
and the input `Reply exactly READY.`. The adapter test replays all four frames.

`agy/1.5.30-auth-error.jsonl` is stdout captured from the checksum-verified
Google Antigravity CLI 1.5.30 Linux binary. It ran with
`-p= --input-format stream-json --output-format stream-json --mode plan` in a
temporary home using the stdin content `Reply with one word: hello.`. No
conversation id was allocated before authentication failed.

The other files in `agy/` are protocol examples for successful, resumed,
interrupted, and soft-denied runs. Their data and ids are synthetic. The stderr
example uses the same notice text as the existing Antigravity adapter test.

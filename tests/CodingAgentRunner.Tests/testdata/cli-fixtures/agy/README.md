# agy print-mode fixtures

`1.5.30-auth-error.jsonl` is stdout captured from the checksum-verified
Google Antigravity CLI 1.5.30 Linux binary. It ran in a temporary home using
`-p= --input-format stream-json --output-format stream-json --mode plan`
and the stdin content `Reply with one word: hello.`. Authentication failed
before the CLI allocated a conversation id.

The following protocol examples are synthetic.

| File | Scenario |
|---|---|
| `new-run.jsonl` | Successful new run with a tool step and token usage |
| `resumed-run.jsonl` | Resumed run with a checkpoint plan |
| `interrupted.jsonl` | Interrupted run |
| `soft-denied.jsonl` | Successful result after a soft-denied tool |
| `soft-denied.stderr` | Warning text reused from the Antigravity adapter test |

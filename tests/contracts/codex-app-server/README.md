# Codex app-server protocol

The bundle in `0.166.0/` comes from `codex-cli 0.166.0`. Generate it with:

```sh
codex --version
codex_schema_dir=$(mktemp -d)
codex app-server generate-json-schema --out "$codex_schema_dir"
cp "$codex_schema_dir/codex_app_server_protocol.schemas.json" tests/contracts/codex-app-server/0.166.0/
```

The replay tests use the combined bundle's request, response and
notification schemas. The version gate for enabling the app server is 0.99.0.

Record the steer experiment with a signed-in Codex CLI:

```sh
python3 scripts/capture-codex-session.py tests/fixtures/codex/steer.recorded.jsonl
```

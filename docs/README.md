# CodingAgentRunner — Developer Wiki

The development knowledge base for CodingAgentRunner. This wiki travels **with the
code** so project knowledge stays alongside the implementation.

## Pages

- **[Architecture](architecture.md)** — the modules, public API (including host-owned clean-context leases for [Agent Studio AGT-2371](https://linear.app/agent-studio/issue/AGT-2371)), and the abstractions the library leans on (logging, options, a home/path provider).
- **[CLI setup](cli-setup.md)** — installing and signing in to the three CLIs, the `InspectEnvironment()` diagnostics report, and the headless/CI automation options.
- **[Pricing](pricing.md)** — the one library of per-model API prices with history, and the pure cost API (`ModelPriceCatalog`) that computes a run's cost with the price valid at run time — unknown/unpriced models are explicit, never a silent zero.
- **[Cross-CLI normalization](cross-cli-normalization.md)** — the same concept in three CLI dialects, the per-CLI frame table, the structural asymmetries the model absorbs, and the one `CliRunEvent` vocabulary the adapters fold them into.
- **[Chat attachments](chat-attachments.md)** — resolving durable chat attachment references to local files, CLI delivery, and actionable start failures.
- **[Cheap-subagent delegation](delegation.md)** — the agent definitions a run gets, the prompt block that advertises them, how a project overrides or opts out, and what `codex exec` does with subagents today.
- **[Why Windows hardening](why-windows-hardening.md)** — the war stories behind each hardening behaviour, and why each ships with a test.
- **[Process-spawner composition](process-spawner-composition.md)** — decorate a prepared launch while retaining the supported default spawn path.
- **[Process termination & abort handling](process-termination.md)** — the outcome model (`stopped` vs `completed` vs `failed`), the abort scenarios, process-tree reaping, and the watchdog.
- **[Interactive sessions](interactive-sessions.md)** covers the proposed steer, queue, and interrupt behavior for follow-up messages.
- **[Provider terms](provider-terms.md)** records the research on headless sessions, SDKs, and subscription sign-in.
- **[Voice & messaging](voice-and-messaging.md)** — how to write about the project: plain statements, no marketing language. Read before editing the README, the website, or any user-facing text.
- **[Workstream](workstream/)** — the project's living state under the Agent Studio Workstream frame: current development state, development signals, system knowledge, decision log, and workstream log.

## Principle

Every hardening behaviour in this library was learned the hard way in a production
orchestrator. Each one links back to the incident that motivated it and ships with
a test that pins *why* it exists — so a future refactor can't quietly undo a fix
whose reason has been forgotten.

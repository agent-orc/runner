---
tags: [security, dossiers-and-documentation, execution-and-runner, guideline, privacy, docs]
taggingStatus: tagged
---

# Provider terms for sessions, SDKs and subscriptions

Status: research of 15 December 2026, not legal advice. Quotes come from the
vendors' pages on that date; check the page before relying on a quote. This page
records what the terms say about running coding-agent CLIs and their SDKs
headless, with subscription sign-in or API keys, in an owner's own installation
and in a product.

## Summary

| Case | Anthropic | OpenAI | Google |
|---|---|---|---|
| Owner's own installation, subscription sign-in | Allowed, with grey edges | Allowed on trusted private servers, one `auth.json` per runner | Allowed since the December revision |
| Owner's own installation, API key | Allowed | Allowed (recommended for automation) | Allowed |
| Product; customer signs in to the unmodified CLI on infrastructure the customer controls | Allowed for the unmodified binary; not for an Agent SDK app offering claude.ai login without approval | Unclear, leaning allowed; minting tokens for a paid app needs partner approval | Unclear, leaning allowed |
| Product hosting the CLI on our servers with customer subscriptions | Allowed under the Commercial Terms for the unmodified binary, each user with own credentials; unclear whether a persisted token in a hosted sandbox counts as "store" | Unclear | Unclear, high risk |

The Sign in with ChatGPT terms govern third-party apps that offer ChatGPT sign-in
and require token storage "local and under the user's control" and requests from
"a remote runtime only that user controls" for remote use, but it remains open
whether the terms apply when a customer signs in to the unmodified `codex` binary
and whether a per-customer machine we operate qualifies as that runtime.

What follows for the runner: it drives the unmodified official binaries
(`claude`, `codex app-server`, `agy acp`) and leaves sign-in to the vendor's own
flow. It does not read, copy or forward credentials.

## Anthropic

- [Claude Code legal and compliance](https://code.claude.com/docs/en/legal-and-compliance):
  "Advertised usage limits for Pro, Max, and Ultra plans assume ordinary,
  individual usage of Claude Code and the Agent SDK." "Developers building
  products or services that interact with Claude's capabilities, including those
  using the Agent SDK, should use API key authentication … Anthropic does not
  permit third-party developers to offer Claude.ai login into their own
  applications, or to route requests through Free, Pro, Max, or Ultra plan
  credentials on behalf of their users. Moreover, developers may not collect,
  store, or intermediate Claude.ai credentials or session tokens." The same page
  does not prevent "an end user from signing in to the unmodified Claude Code
  binary with their own Claude subscription, including where a platform hosts
  Claude Code". Hosting Claude Code in a product "requires agreeing to our
  Commercial Terms of Service"; the binary must not be modified, and "Each end
  user must authenticate with their own … credentials."
- [Agent SDK overview](https://code.claude.com/docs/en/agent-sdk/overview):
  "Unless previously approved, Anthropic does not allow third party developers to
  offer claude.ai login or rate limits for their products, including agents built
  on the Claude Agent SDK."
- [Help Center 15036540](https://support.claude.com/en/articles/15036540), updated
  30 Oct 2026: "Claude Agent SDK, `claude -p`, and third-party app usage still
  draw from your subscription limits." Since 7 Oct 2026 Max, Ultra and Team plans
  include monthly API credits for use with an API key of the linked Console
  organization.
- [Consumer Terms](https://www.anthropic.com/legal/consumer-terms) (effective
  8 Oct 2025): automated access is excluded "Except when you are accessing our
  Services via an Anthropic API Key or where we otherwise explicitly permit it";
  section 11 limits consumer plans to non-commercial use.
- [Usage Policy](https://www.anthropic.com/legal/aup) (effective 8 Dec 2026):
  no reselling or proxying "including services that route requests through
  consumer subscriptions".
- Grey edges for an owner's own installation: many parallel sessions on one Max
  sign-in against "ordinary, individual usage", and the non-commercial clause for
  professional work. The included API credits avoid both.

## OpenAI

- [Codex authentication](https://learn.chatgpt.com/docs/auth): "Use API key
  authentication for programmatic Codex CLI workflows, such as CI/CD jobs."
  "Access tokens are intended for trusted scripts, schedulers, and private CI
  runners."
- [CI/CD authentication](https://learn.chatgpt.com/docs/auth/ci-cd-auth): "Use one
  `auth.json` per runner or per serialized workflow stream." "Do not share the same
  file across concurrent jobs or multiple machines."
- [App-server](https://learn.chatgpt.com/codex/app-server): built for "deep
  integration inside your own product"; enterprise integrations should contact
  OpenAI to be added to a known-clients list.
- [Sign in with ChatGPT Terms](https://openai.com/policies/sign-in-with-chatgpt-terms/)
  (effective 4 Nov 2026): token storage "must be local and under the user's
  control"; requests "must originate from the user's local runtime or a remote
  runtime only that user controls"; no pooling or sharing of plan usage. The
  program is open to selected partners; paid or remotely hosted apps use an
  interest form ([request client id](https://developers.openai.com/siwc/request-client-id)).
- [Terms of Use](https://openai.com/policies/terms-of-use/) (16 Jan 2026): no
  programmatic extraction of output, no shared credentials.

See [One sign-in per concurrent Codex process](cli-setup.md#one-sign-in-per-concurrent-codex-process) for choosing a signed-in home for each run or session.

## Google

- [Antigravity Terms](https://antigravity.google/terms), revised around
  1 Dec 2026 ([InfoWorld, 2 Dec 2026](https://infoworld.com/article/4255695/google-limits-antigravity-bans-to-the-coding-tool-spells-out-banned-agent-setups.html)).
  Section 6 permits "running the unmodified Antigravity harness through its
  supported interfaces", "wrapping it with a third-party user interface (e.g., via
  agent client protocol)", "using the Antigravity CLI in headless mode", and
  "calling it as a tool or subagent from another harness". It prohibits using
  Antigravity credentials "outside the official Antigravity runtime", using the
  harness as "a raw model proxy for an external agent loop", and "sharing,
  pooling, or reselling individual entitlements across multiple users".
- [Antigravity CLI install](https://antigravity.google/docs/cli/install): personal
  sign-in for Free, Pro or Ultra plans, or `GEMINI_API_KEY` for direct Gemini API
  use.
- [Gemini CLI terms](https://geminicli.com/docs/resources/tos-privacy): Antigravity
  CLI replaced Gemini CLI for unpaid and Google One users on 18 Jun 2026.
  CodingAgentRunner no longer runs Gemini CLI.

## Data use

Consumer plans of all three vendors may use interactions to improve models unless
the user opts out; API and business accounts do not train on customer content by
default (Anthropic Commercial Terms, OpenAI enterprise privacy, Gemini API paid
tier).

## Open questions for the vendors

1. Anthropic: Do many parallel sessions on one Max sign-in count as "ordinary,
   individual usage"? Is a hosted sandbox that keeps the binary's own credentials
   file "storing" credentials?
2. OpenAI: Does a paid app that starts the official app-server with the user's own
   `codex login` need a Sign in with ChatGPT client id? Does a per-customer VM we
   operate count as "a remote runtime only that user controls"?
3. Google: Does section 6 cover a commercial, closed-source product that wraps
   `agy` over ACP for customers' AI Pro or Ultra accounts? Is a per-customer hosted
   `agy` "pooling"?

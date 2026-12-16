# Development Signals

Observations worth tracking that are **not yet decisions** — risks, rough edges,
and deprecations in flight. Each entry is checkable against the repo. This page
stays sparse on purpose: no invented signals.

## Antigravity is shipped but not default-selectable

The Antigravity driver exists but is deliberately kept out of `CliTypes.All`
until a consumer migrates onto it. Antigravity has its own stream adapters.
_Source: README "Supported agents" table and note._

## Pre-1.0 public API

The README states the public API "may still shift before 1.0." No API-stability
commitment exists yet. Watch: what has to settle before a 1.0 can be cut.
_Source: README status line._

## Housekeeping: scratch files at repo root

`test_substring.csx` and `test_substring2.csx` are tracked at the repository root
and read as scratch/debug scripts (they probe `string.Contains` behaviour for
model-id matching, e.g. `"gpt-5-5"`). They look like leftovers rather than part
of the library or its test project. Worth confirming whether they should be
removed or moved.
_Source: `git ls-files`; file contents._

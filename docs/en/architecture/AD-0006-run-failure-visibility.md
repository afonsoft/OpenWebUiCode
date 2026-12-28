# AD-0006 — Visible run failures: SSE `{error}`, persisted message and real upstream detail

> 🇧🇷 [Versão em português](../../pt/architecture/AD-0006-run-failure-visibility.md)

## Context

Production incident (2026-11-07): runs whose provider failed (gateway pool
exhausted, upstream 4xx/5xx, billing-masked response) ended in `silence` — the
UI showed "Thinking" indefinitely because:

1. The `{error}` emitted in the run SSE was treated as a transport exception
   by the typed parser and swallowed;
2. Polling that found the run `failed` merely ended the stream;
3. `run.Error` was never persisted as a message — F5 erased any trace;
4. The failure message was generic ("failed after N attempt(s)") — the real
   upstream reason (quota, invalid model, empty pool) stayed only in the body
   of `ProviderHttpException`, without reaching the user.

## Decision

Make run failure a first-class citizen in three layers:

- **Stream**: SSE `{error}` becomes typed event `ChatStreamEvent.Error`;
  the UI displays `_error` and terminates — and fallback polling covers reattach
  (`HandleEmptyAttachAsync` when the run is already dead).
- **Persistence**: `FinishAsync`/`FailAsync` write `> ⚠️ {run.Error}` as an
  assistant message — the error survives F5 and enters history.
- **Upstream detail**: `ProviderErrorDetail` appends
  ` Último erro: <status> — <error.message|sanitized body>` to the failure
  message — both in the retry-loop wrapper (`server-error:`) and in the direct
  non-retryable exception in the executor catch-all.

Rejected alternatives: showing only in the runs console (error invisible after
F5); rethrowing the exception without decoration (technical message without
provider context); scanning the body with billing regex (fragile — the JSON
envelope `error.message` already carries the reason).

## Consequences

- Positive: zero silent failure — every `failed` outcome shows the real reason
  in the UI and history; upstream detail allows diagnosing gateway pool
  exhaustion without opening logs; dead-run reattach also displays the error.
- Trade-off: the upstream body snippet (cap 300 chars, single line) goes to the
  database — mitigated by `ProviderHttpException.MaxBodyChars` (1200) and by
  preferring the `error.message` field over the raw body.

## Related SPEC

- Incidence investigated in the production database `openwebui.db` (runs
  `c0d240ea`, `1199dd6b`, `66a0956c`, `2d118742`, `2f2573c4`) and in the
  OmniRoute gateway (`call_logs` — pools `auto/deepseek`, `auto/glm`,
  `auto/claude-haiku`, `auto/gemini` with exhausted upstreams).

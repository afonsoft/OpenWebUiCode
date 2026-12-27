# Runbook — Agentic run observability


> 🇧🇷 [Versão em português](../../pt/runbooks/agentic-observability.md)
Admin endpoint: `GET /api/v1/analytics/agentic?days=N` (N from 1 to 90, default 7).
The response contains **aggregate counts only** — never payload content:

- `runsByStatus` / `runsCreatedByDay` — run volume and state in the window;
- `eventsByType` — count per durable event type (top 40);
- `approvalGatesOpened` — approval/question gates opened;
- `compactions` — `applied`/`failed`/`spawned`/`hardWait`;
- `recovery` — truncated-output continuations/exhaustions;
- `securityProbes` — `promptInjection` and interceptor vetoes;
- `budgets.warnings` — budget-ceiling warnings.

## Scenario 1 — Stuck run

1. Check `runsByStatus.running` growing without matching `completed`.
2. Open the run (`GET /api/v1/runs/{id}/events`) and inspect the last event:
   - `approval_gate_opened` with no resolution → pending gate (scenario 2);
   - `tool_execution_started` with no `tool_result` → stuck tool; cancel the run.
3. If the process restarted, `resumed`/`recovered` events indicate automatic resume.

## Scenario 2 — Approval backlog

1. High `approvalGatesOpened` with few daily resolutions signals a backlog.
2. Pending gates surface in the chat UI; after restart they are rehydrated
   (gate recovery). If they pile up, check whether users are being notified.

## Scenario 3 — Recovery storm

1. High `recovery.truncationContinued`/`truncationExhausted` indicates
   continuation loops — investigate prompts/tools with oversized outputs.
2. Repeated resume events per run indicate process instability: check the
   host logs for crashes/OOM.

## Scenario 4 — Cache regression

1. `eventsByType.cache_outcome` (per step) should show a stable hit rate;
   a sharp drop after a deploy indicates an invalidation regression.
2. High `compactions.spawned`/`hardWait` indicates context pressure —
   review prompt budgets for the model in use.

## Scenario 5 — MCP errors

1. MCP tool errors surface as error `tool_result` events — `eventsByType`
   does not distinguish them; correlate with `runsByStatus.failed`.
2. Handshake/elicitation failures end the tool call with a structural error;
   check the server capability matrix (`plugins.md`).

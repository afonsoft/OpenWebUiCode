# SPEC-20261227-acp-run-events

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `acp-run-events` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798350000-acp-run-events` |
| Ticket | `roadmap / consumo aditivo ACP dos eventos canônicos` |
| Status | `Implemented` (merge #1133, validação pós-merge na mesma main verde) |

## 1. User Story

**As an** ACP client (editor/IDE) driving OpenWebUiCode runs
**I want** the new canonical run events consumed into ACP session updates
**So that** interactive questions and approval transparency work over ACP exactly as they do in the web UI, instead of runs silently stalling.

**Problem context:**

Inventory of SSE events emitted by the run executor vs consumed by `AcpRunTranslator`:

| Event | Consumed today | Nature |
| --- | --- | --- |
| `tool_call`, `tool_result`, `approval_asked`, `tasks`, `advisor`, `status` | yes | — |
| `question_asked` | **no** | user interaction (ask_user forms, plan-exit, MCP elicitation) |
| `approval_auto_granted` | **no** | transparency (auto-approval via remembered rule/preset) |
| `changes`, `checkpoint`, `combo`, `decision_auto`, `mode`, `steer` | no | machine-internal (routing/plan/harness state) — no ACP v1 representation |

Without `question_asked` consumption, any run that asks the user (ask_user, plan exit, MCP elicitation) stalls forever over ACP: the question never reaches the client and the canonical timeout is the only outcome.

## 2. Scope

**In scope:**

- `question_asked` → `session/request_permission` roundtrip for single-question, single-select, options-bearing forms: options become permission options; the selected option text is posted back as the canonical answer (`message`) through the existing approvals endpoint.
- Honest degradation for shapes ACP v1 cannot represent — multi-question forms, multi-select, free-text (no options): emit an agent-visible note that the question is answerable in the web UI; canonical timeout/cancel semantics unchanged, never a fabricated answer.
- `approval_auto_granted` → informational `tool_call_update` content note (tool + source), never hidden.
- Polling-fallback parity: pending question recovery mirrors the existing pending-approval recovery path.
- Tests (translator unit + relay/host integration) + bilingual docs.

**Out of scope / explicitly dropped:**

- `changes`, `checkpoint`, `combo`, `decision_auto`, `mode`, `steer` — machine-internal events with no ACP v1 representation; documented as intentionally not forwarded (additive forwarding would be noise, and the final status/content already carries user-visible outcomes).
- Free-text input capture over ACP (protocol limitation, not implementation gap).

## 3. Requirements

### RF-001: Question roundtrip

- Single-select options-bearing `question_asked` becomes exactly one `session/request_permission` with the question text as title and one option per answer choice (ordered, ids stable) plus a cancel/decline-style rejection option.
- Client selection maps back: selected option text → POST `approvals/{callId}` with `message`; cancellation/timeout/ dismissal → deny path (canonical `cancel`/`deny`), never a fabricated affirmative answer.
- `source`/`tool` metadata (e.g. `mcp:elicitation`) is preserved in the permission toolCall title/kind where representable.

### RF-002: Honest degradation

- Multi-question forms (`Questions` with >1 item), `Multiple=true`, or empty-options free-text questions: no request_permission is fabricated; the client receives an agent_message note (bounded/scrubbed) that interaction is required in the web UI; the run proceeds under canonical timeout semantics.

### RF-003: Auto-approval transparency

- `approval_auto_granted` produces a `tool_call_update` content note naming tool + source (rule/preset) — never silently invisible.

### RF-004: Recovery parity

- Polling fallback exposes pending questions the same way pending approvals are recovered today; duplicates across stream/poll are suppressed exactly like approvals.

### RF-005: Trust boundaries

- Question text/options are untrusted model/server input: reuse the existing scrub/truncate pipeline (already applied upstream); ACP adds no new unbounded copy.
- Secrets never auto-filled; no elicitation answer is persisted through ACP beyond what the canonical gate already does.

## 4. Technical Design

- `AcpRunTranslator`: new `AcpQuestionAsked` record + `question_asked` case producing either `Question` (roundtrippable) or an `agent_message_chunk` degradation note.
- `AcpRunRelay`: mirror the approval in-flight/requested dedup for questions; invoke `questionAsync` callback; extend pending-recovery polling to `pendingQuestion` (already present in fallback response contract `RunEventsResponse.PendingQuestion`).
- `AcpHost`: `questionAsync` implementation — request_permission with answer options + reject; parse outcome; POST approvals endpoint with message; deny/cancel otherwise.
- ACP option kinds: answer options map as `allow_once` (neutral selection), plus one `reject_once` cancel option appended.

## 5. Acceptance Criteria

- [ ] translator unit tests: all shapes (single-select ok, multi/form/free-text degradation, auto-granted note).
- [ ] host/relay integration: full roundtrip approve-answer, cancel, timeout; dedup across stream+poll.
- [ ] no regression in existing ACP tests.
- [ ] docs pt/en updated.

## 6. Task Plan

- [x] T1 red translator tests.
- [x] T2 translator + relay + host implementation.
- [x] T3 green + regression (91/91 ACP, 14/14 question-focused).
- [x] T4 docs pt/en.
- [ ] T5 validation, PR, merge-green, post-merge validation, archival.

## 7. Organization Guardrails / DoD

- As in the parent blueprint: no direct main commits, no secrets, tests mandatory, pt/en parity.
- Never fabricate user answers; never widen the trust boundary; degradation must be explicit and documented.

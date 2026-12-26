# SPEC-20261226-approval-gate-recovery

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `approval-gate-recovery` |
| Type | `Infra` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798298012-approval-recovery-hardening` |
| Ticket | `roadmap phase 3 item #20 / spec-03 RF-004 second slice` |
| Status | `Done` |

## 1. User Story

**As a** maintainer of durable run recovery
**I want** approval/question gates to be reconstructible after a process restart before the run worker reaches the gate
**So that** the owner can still see and answer a pending gate instead of receiving a spurious 404, decisions already made are not lost, answer-bearing `ask_user`/`plan_exit` gates resume safely, and no tool execution is duplicated.

**Problem context:**

The first pre-execution recovery slice restored complete tool calls that had not crossed `tool_execution_started`, and normal approvals can consume the latest durable `approval_decision`. However the pending gate itself exists only in process memory. After restart, until the recovered worker reaches the same gate, the UI/polling surface has no pending approval/question and the decision endpoint returns 404. In addition, `ask_user` and `plan_exit` remain excluded because their semantic output depends on the owner's answer and, for `plan_exit`, on the artifact write that happens inside the gate before the question.

This slice adds a durable gate-open fact and uses it to rehydrate pending gates, project them to polling clients, consume answer-bearing decisions exactly once, and recover `ask_user`/`plan_exit` without re-executing execution-started tools or rewriting an already recorded plan artifact.

## 2. Scope

**In scope:**

- Add durable `approval_gate_opened` run events for normal tool approvals, `ask_user`, and `plan_exit` waits.
- Keep the payload sanitized and bounded: call id, gate kind, tool name, argument pattern, remember eligibility, already-scrubbed asked payload, and structured `plan_exit` artifact paths only; never raw arguments, plan content, command text, URLs, secrets, or unrestricted tool output.
- Rehydrate an in-memory pending gate from durable events when the decision endpoint or run polling/get endpoints observe an active run after restart.
- Let the recovered worker attach to a matching rehydrated pending gate instead of treating the same call as a conflict.
- Persist the owner's bounded/scrubbed `message` in `approval_decision` only for answer-bearing question gates (`ask_user`/`plan_exit`); normal tool approval decisions remain structural-only.
- Recover complete pre-execution `ask_user` calls through the normal gate when a durable gate-open fact exists.
- Recover complete pre-execution `plan_exit` calls when the durable gate-open fact carries valid artifact metadata; reuse that metadata instead of rewriting the plan file.
- Consume a durable decision for answer-bearing gates exactly once: approved answers reproduce the normal semantic output; denials reproduce the normal refusal path; absent decisions ask/attach again.
- Focused unit/integration tests and bilingual operator documentation updates.

**Out of scope:**

- Multi-process or multi-worker approval control plane, distributed locking, or cross-instance shared memory.
- Re-executing any call marked `tool_execution_started`.
- Recovering malformed, incomplete, duplicated, output-truncated, legacy, or corrupt gate facts.
- Persisting normal approval denial messages in durable metadata.
- Reconstructing gates that predate this slice and therefore have no durable `approval_gate_opened` fact.
- Changing approval timeout semantics, permissions, saved approvals, tool risk classification, provider wire format, UI design, workflows, or database schema.
- Sandbox/outpost/remote execution work.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):

`ChatRunApprovals` owns in-memory pending gates. `ChatRunEndpoints` resolves owner decisions and projects pending gates to polling clients. `ChatRunExecutor` opens normal approval, `ask_user`, and `plan_exit` gates. `RunRecoveryPlanner` reconstructs resumable loop state from durable events. `RunEventWriter` owns append-only durable event types and scrubbing.

**Files to read before implementing:**

- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `docs/specs/SPEC-20261226-preexecution-tool-resume.md`
- `docs/sdd/specs/spec-03-agent-loop-and-orchestrator.md` (RF-004)
- `src/OpenWebUI.Api/Runs/ChatRunApprovals.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Infrastructure/Services/RunRecoveryPlanner.cs`
- `src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs`
- `src/OpenWebUI.Application/Contracts/ChatRunContracts.cs`
- `src/OpenWebUI.Application/Contracts/RunRecoveryContracts.cs`
- `tests/OpenWebUI.Api.Tests/ChatRunApprovalsTests.cs`
- `tests/OpenWebUI.Api.Tests/RunRecoveryTests.cs`
- `tests/OpenWebUI.Api.Tests/ToolStreamingTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261226-approval-gate-recovery.md
src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs
src/OpenWebUI.Infrastructure/Services/ApprovalGateRecovery.cs (new helper, if needed)
src/OpenWebUI.Infrastructure/Services/RunRecoveryPlanner.cs
src/OpenWebUI.Api/Runs/ChatRunApprovals.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs
tests/OpenWebUI.Api.Tests/ChatRunApprovalsTests.cs
tests/OpenWebUI.Api.Tests/RunRecoveryTests.cs
tests/OpenWebUI.Api.Tests/ToolStreamingTests.cs
docs/pt/RECURSOS-AGENTE.md
docs/en/AGENT-FEATURES.md
```

## 4. Requirements

### RF-001: Durable sanitized gate-open fact

- **Description:** Every owner-facing approval/question wait writes a durable `approval_gate_opened` event before the observable prompt is published.
- **Rules:**
  - Payload is limited to structural metadata plus the already-scrubbed `approval_asked`/`question_asked` payload needed to render the pending card.
  - Gate kind is one of `tool`, `ask_user`, or `plan_exit`; unknown values are invalid.
  - For `plan_exit`, artifact metadata may include only the relative plan artifact path and optional session plan path; plan content is never stored.
  - The write is required before exposing the gate; if it cannot persist, the gate fails closed rather than creating an unrecoverable owner prompt.
- **Input → Output:** gate wait context → durable sanitized `approval_gate_opened` event.

### RF-002: Cross-process pending rehydration

- **Description:** When in-memory pending state is absent after restart, active-run decision and polling/get paths reconstruct the pending gate from durable events.
- **Rules:**
  - Rehydrate only when the durable gate-open fact is complete, matches the requested run/call, has no later decision, terminal tool result, or execution-start boundary, and the run is still active.
  - Rehydrated pending state preserves the asked payload so the existing decision endpoint and UI contract keep working.
  - Rehydration never creates a pending gate for malformed, legacy, duplicate, already-decided, already-started, or already-completed calls.
  - A recovered worker attaching to the same run/call/tool/pattern waits on the rehydrated pending entry rather than receiving `approval_conflict`; mismatched metadata remains a conflict.
- **Input → Output:** durable events + active run → in-memory pending gate projection.

### RF-003: Answer-bearing durable decisions

- **Description:** Preserve enough decision data to resume `ask_user`/`plan_exit` exactly once without making normal approvals less safe.
- **Rules:**
  - For question gates, `approval_decision` includes the owner's message bounded by the existing 2KB request cap and passed through the existing durable-event scrubber.
  - For normal tool approvals, no decision message is persisted.
  - Decision consumption remains scoped to the recovered invocation; a later provider call reusing the same provider call id must not inherit the decision.
  - Corrupt or incomplete decision payloads authorize nothing.
- **Input → Output:** owner decision + pending gate kind → durable decision payload with conditional answer field.

### RF-004: Recover answer-bearing gates safely

- **Description:** The recovery planner may recover complete pre-execution `ask_user`/`plan_exit` calls only when the durable gate-open fact proves what kind of gate was open.
- **Rules:**
  - Without a valid gate-open fact, answer-bearing gates retain the conservative synthetic interrupted fallback.
  - With a valid gate-open fact and no decision, the recovered call re-enters the normal gate and asks/attaches again before any execution.
  - With a valid decision, the recovered gate consumes it and produces the same semantic output shape as the uninterrupted path.
  - `plan_exit` uses valid durable artifact metadata instead of rewriting the plan artifact; missing/invalid artifact metadata makes the call unrecoverable.
  - No answer-bearing recovery bypasses the normal output publication path or emits a second independent tool result.
- **Input → Output:** recovered call + durable gate/decision facts → normal gate output or conservative interrupted fallback.

## 5. API Contract (if applicable)

No new endpoint. Existing endpoints keep their shapes:

- `GET /api/v1/chats/{id}/runs/{runId}` may return `pendingApproval`/`pendingQuestion` reconstructed after restart.
- `GET /api/v1/chats/{id}/runs/{runId}/events` may return the same reconstructed pending fields.
- `POST /api/v1/chats/{id}/runs/{runId}/approvals/{callId}` accepts a decision for a valid rehydrated pending gate instead of returning 404 solely because process memory was lost.

**Expected errors:** unchanged (`400 validation | 401 auth | 404 absent/not pending | 410 finished run`). Rehydration failures fail closed to the existing 404 path.

## 6. Acceptance Criteria

- [x] **Given** a normal approval or question gate opens **when** durable events are inspected **then** `approval_gate_opened` exists before the user-visible prompt and contains no raw arguments, plan content, command, URL, or secret.
- [x] **Given** process memory is empty but a valid durable gate is open **when** the owner posts the decision **then** the endpoint rehydrates the gate, resolves it, and appends exactly one durable decision.
- [x] **Given** process memory is empty and the owner has not decided **when** run get/polling is called **then** the pending approval/question payload is projected without waiting for the worker to reach the gate.
- [x] **Given** a rehydrated pending gate exists **when** the recovered worker reaches the same call **then** it attaches to that pending gate instead of returning `approval_conflict`.
- [x] **Given** mismatched call/tool/pattern metadata **when** the worker reaches the gate **then** the existing conflict/fail-closed behavior remains.
- [x] **Given** an approved `ask_user` decision with a message before restart **when** recovery runs **then** the semantic answer becomes the single tool result without asking again.
- [x] **Given** a denied or empty `ask_user` decision before restart **when** recovery runs **then** the normal refusal output is produced without executing any external side effect.
- [x] **Given** no `ask_user` decision before restart **when** recovery runs **then** the owner is asked again/attached before the run continues.
- [x] **Given** a valid `plan_exit` gate artifact fact **when** recovery runs after approval **then** build promotion/output follows the normal path and the plan file is not rewritten.
- [x] **Given** a `plan_exit` gate fact with missing/invalid artifact metadata **when** recovery runs **then** the call falls back to synthetic interrupted and is not re-executed.
- [x] **Given** a call with `tool_execution_started` or a later `tool_result` **when** rehydration or recovery is attempted **then** no pending gate is recreated and no execution is repeated.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Legacy run without gate-open fact | pre-slice events | conservative fallback, no recovery of answer-bearing gate |
| Corrupt opened payload | malformed JSON/unknown gate kind | no rehydration, no recovery |
| Multiple durable decisions | same call id | latest complete decision wins, consumed once |
| Duplicate provider call id | repeated id in replay | existing unrecoverable protection remains |
| Owner decision message with secret-like text | question answer | durable scrubber applies; normal output semantics unchanged |
| Parallel approval group | multiple valid opened gates | each call id rehydrates independently; sibling rejection semantics unchanged |
| Process crashes before required gate-open write | persistence failure | gate fails closed; no unrecoverable owner prompt |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery:** pin exact gate/recovery/event ordering, pending projections, and decision payload constraints.
- [x] **T2 — Red tests:** add failing unit/integration tests for rehydration, projection, attachment, answer-decision parsing, and answer-bearing planner recovery.
- [x] **T3 — Durable gate facts:** add event type/helper and emit sanitized gate-open facts in normal approval, `ask_user`, and `plan_exit` gates.
- [x] **T4 — Rehydration/projection:** implement in-memory rehydration, worker attachment, decision endpoint integration, and polling/get fallback.
- [x] **T5 — Decision answers/planner recovery:** persist conditional answer messages, parse them safely, and recover valid `ask_user`/`plan_exit` gates.
- [x] **T6 — Documentation:** update pt-BR/en-US operator docs that currently describe answer-bearing gates as always interrupted.
- [x] **T7 — Verification:** focused tests, broad recovery/tool regression, Release build and guards; fix regressions.
- [x] **T8 — Done + PR:** complete DoD, open the PR and merge only when green.

**7.1 Validation strategy by type/stack**

.NET: unit tests for `ChatRunApprovals`/helper parsing/planner partitions and integration tests for restart recovery, decision endpoint rehydration, pending projection, no duplicate side effects, and no plan rewrite. Release build plus `check-spec-status.py`, `check-docs-parity.py`, `check-css-classes.py`, `check-form-a11y.py`, and `check-i18n-parity.py` when applicable. Coverage behavior is validated through the existing CI gate.

## 8. Organization Guardrails (mandatory)

- Never commit directly to `main`; use the implementation branch and PR flow.
- Do not modify `.github/workflows/` without explicit human review.
- Do not commit secrets, `.env`, SQLite databases, credentials, raw tool arguments, plan content, command text, URLs, output, or approval messages outside the explicitly bounded answer-bearing decision field.
- Do not re-execute a call marked as execution-started.
- Do not implement a distributed/multi-process approval control plane in this slice.
- Do not rewrite an existing `plan_exit` artifact during recovery; invalid artifact metadata is conservative fallback.
- Keep migrations, workflows, dependencies, provider wire format, permission semantics, and UI design unchanged.
- Use the existing central tool execution/gating path rather than a parallel executor.

## 9. Definition of Done

- [x] All requirements (section 4) implemented.
- [x] All acceptance criteria (section 6) covered by passing tests or equivalent validation evidence.
- [x] Edge cases handled or explicitly mapped to existing coverage.
- [x] Release build and focused/broad tests pass locally; CI/coverage/Qodana are green before merge or post-merge fix-forward is opened.
- [x] Guardrails in section 8 respected.
- [x] Logs/telemetry contain no PII/tokens/secrets/raw arguments/plan content/command text/URLs/unbounded tool output.
- [x] pt-BR and en-US documentation are updated consistently.

**Next action after DoD is complete:** open the PR, merge only when green, validate integrated `main`, then archive this SPEC in a separate bookkeeping PR.

## Delivered

- Implementation PR: [#1122](https://github.com/afonsoft/OpenWebUiCode/pull/1122), squash-merged as `af0b67fa0b1953433d8d29dd0dd07dc495fb2919`.
- Final PR evidence before merge: 26 checks passing, 0 failing, 2 expected skips; NUnit/coverage, Qodana, security, build, Docker, E2E, accessibility and workflow-quality gates green.
- Automated Devin Review initially found one cross-user audit-exposure security issue; it was fixed in the PR by redacting answer-bearing `approval_decision.message` for admins auditing another user's run, with owner/admin regression coverage. Follow-up reviews completed with no new findings.
- Qodana initially reported 15 style/test findings and then 1 residual qualifier finding; all were fixed in the PR before merge.
- Local final evidence before the fix-forward round: Release build clean with 0 warnings/errors, 24/24 focused tests and repository SPEC/docs guards green.
- Post-merge integrated `main` evidence at `af0b67fa0b1953433d8d29dd0dd07dc495fb2919`: 26 checks passing, 0 failing, 1 expected skip (`PR test policy`), including NUnit/coverage, Qodana, security, build, Docker, E2E, accessibility and workflow-quality gates.
- Independent child review remained unavailable because of org billing/quota; automated Devin Review ran on the implementation PR.

## Open Questions / Pending Ambiguity

- None.

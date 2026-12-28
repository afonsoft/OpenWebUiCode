# SPEC-20261226-preexecution-tool-resume

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `preexecution-tool-resume` |
| Type | `Infra` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798281000-resume-preexecution-tools` |
| Ticket | `roadmap phase 3 item #20 / spec-03 RF-004 first slice` |
| Status | `Done` |

## 1. User Story

**As a** maintainer of durable run recovery
**I want** tool calls that had not started executing before a restart to resume through their normal gate instead of being collapsed to `interrupted`
**So that** approval-gated side effects are not lost after restart, already-recorded approval decisions remain effective, and tools that did start executing are never re-executed.

**Problem context:**

`spec-03` RF-004 requires durable approval pause/resume. The current recovery planner closes every tool call recorded by `step_finished` without a `tool_result` as synthetic `interrupted/server restarted`. That is safe for calls whose execution may have started, but too coarse for calls still waiting before execution (especially approval-gated calls): the user can approve, the process can restart before execution, and the run loses the approved action. Approval decisions are already appended durably as `approval_decision` events, but there is no durable marker separating *not started* from *execution started*, and the loop cannot resume pending pre-execution calls.

This is the first narrow RF-004 hardening slice. It does not attempt full question-form answer reconstruction or a cross-process approval control plane.

## 2. Scope

**In scope:**

- Append a durable `tool_execution_started` event immediately before real tool execution, with structural metadata only.
- Extend recovery replay so pending calls with complete serialized provider call metadata and no execution-start marker are restored as pre-execution pending calls rather than synthetic interrupted results.
- Execute recovered pre-execution calls through the normal tool-call path before the next provider round, preserving gates, argument repair/schema defaults, parallel grouping, output publication and lint feedback.
- Preserve synthetic interrupted results for calls that started execution, lack complete metadata, were emitted by legacy events, are output-truncated, or are question/plan gates whose answer-bearing decision payload is not reconstructible.
- Honor the latest durable `approval_decision` for a normal tool approval when the recovered call reaches the approval gate: approved resumes execution without re-asking; denied blocks execution; absent decision asks again.
- Regression coverage for planner boundaries, execution-start safety, approval decision replay, ordering, legacy fallback and no duplicate side effects.
- Bilingual operator documentation only if observable recovery behavior changes need operator explanation.

**Out of scope:**

- Full reconstruction of `ask_user` free-text/multi-form answers or `plan_exit` approval output.
- Cross-process approval pending rehydration before the run worker reaches the gate.
- Changes to approval timeout semantics, permission rules, tool risk classification or provider wire format.
- New database tables, migrations, workflow changes, environment variables, UI changes or sandbox/outpost execution.
- Re-executing any call marked as execution-started.
- Storing approval answer messages, tool arguments, command text, URLs, output or secrets in new metadata.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):

`RunRecoveryPlanner` reconstructs loop state from `ChatRunEvent` streams. `ChatPipeline.RunToolLoopAsync` owns round execution. `ChatRunExecutor` owns durable event writing and approval gates. This slice connects those existing seams without introducing a parallel recovery path.

**Files to read before implementing:**

- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `docs/sdd/specs/spec-03-agent-loop-and-orchestrator.md` (RF-004)
- `docs/specs/SPEC-20261016-run-recovery.md`
- `src/OpenWebUI.Application/Contracts/RunRecoveryContracts.cs`
- `src/OpenWebUI.Infrastructure/Services/RunRecoveryPlanner.cs`
- `src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs`
- `tests/OpenWebUI.Api.Tests/RunRecoveryTests.cs`
- `tests/OpenWebUI.Api.Tests/ToolStreamingTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261226-preexecution-tool-resume.md
src/OpenWebUI.Application/Contracts/RunRecoveryContracts.cs
src/OpenWebUI.Infrastructure/Services/RunRecoveryPlanner.cs
src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs
src/OpenWebUI.Api/Completions/ChatPipeline.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
tests/OpenWebUI.Api.Tests/RunRecoveryTests.cs
tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs or focused pipeline tests
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

Production changes must remain minimal and limited to recovery/event/gate flow.

## 4. Requirements

### RF-001: Durable execution-start boundary

- **Description:** Persist a structural event immediately before real tool execution begins.
- **Rules:**
  - Event type is `tool_execution_started` and is appended after gate approval/shortcut resolution but before `ToolExecutor.ExecuteAsync` side effects can begin.
  - Payload contains only call id, invocation id and tool name; never arguments, command text, URLs, paths, output or secrets.
  - The event is emitted for normal executions, including parallel executions, without introducing unsynchronized shared EF access.
  - Gate shortcuts/denials that never execute do not emit the event.
- **Input → Output:** approved executable call → durable execution-start boundary before invocation.

### RF-002: Recover complete pre-execution calls

- **Description:** Recovery replay must distinguish safe pre-execution pending calls from unsafe started calls.
- **Rules:**
  - Use `step_finished` call ids/details plus the already persisted assistant `ToolCallsJson` in `messages_added` to reconstruct call id/name/arguments/order.
  - A pending call is recoverable only when complete metadata exists, it has no `tool_execution_started`, no `tool_result`, and it is not output-truncated.
  - Legacy events without complete metadata retain current synthetic interrupted behavior.
  - `ask_user` and `plan_exit` calls retain synthetic interrupted behavior in this slice.
  - Calls with an execution-start marker but no result are never re-executed and retain synthetic interrupted behavior.
  - Stable ordering follows the original provider tool-call order.
- **Input → Output:** durable event stream → recovery plan with pre-execution pending calls or safe synthetic results.

### RF-003: Execute recovered calls before the next model round

- **Description:** The tool loop must finish recovered calls before asking the provider for a new completion.
- **Rules:**
  - Recovered calls enter the existing `RunToolCallsAsync` path before the next round boundary/provider call.
  - Gates, repair, schema defaults, parallel grouping, output publication, cancellation behavior and lint feedback are the existing central behavior.
  - After recovered calls finish, the round count advances exactly once and normal loop execution continues.
  - Partial crash during recovered execution remains recoverable: completed calls have `tool_result`; started unfinished calls become synthetic interrupted; never-started calls remain recoverable.
- **Input → Output:** resume seed with pending calls → tool results appended, then next provider round.

### RF-004: Honor durable normal-tool approval decisions

- **Description:** A recovered normal approval-gated call must consume the latest durable approval decision rather than losing it.
- **Rules:**
  - Latest `approval_decision` for the same run/call is read when the normal approval gate is reached.
  - Approved decision allows the recovered call without re-asking; denied decision blocks execution with safe approval-denied metadata.
  - Absent decision asks the owner again through the existing pending-approval flow.
  - Decision messages are not newly persisted or reconstructed; denied output after restart may use the standard safe denial text.
  - Remember/remember-persist behavior remains governed by the already existing override/saved-approval writes; this slice does not rewrite them.
- **Input → Output:** recovered approval-gated call + durable decision → exactly one gated execution outcome.

### RF-005: Metadata safety and compatibility

- **Description:** Recovery additions must not weaken exact-output accounting or legacy compatibility.
- **Rules:**
  - New event payloads are structural and content-free.
  - No new persistence of arguments is introduced; reconstruction uses the already persisted assistant message required for provider conversation continuity.
  - Corrupted/malformed events fall back safely without throwing or re-executing mutable work.
  - Existing runs/events created before this slice retain legacy synthetic recovery behavior unless all required metadata is present.
- **Input → Output:** mixed old/new/corrupted event streams → safe deterministic recovery.

## 5. API Contract (if applicable)

Not applicable. No public endpoint, migration, provider wire or environment variable changes. Internal durable event type added:

| Event type | Payload contract |
| --- | --- |
| `tool_execution_started` | `{ callId, invocationId, tool }` structural metadata only |

## 6. Acceptance Criteria

- [x] **Given** a step finished with complete call metadata and no execution start **when** recovery replays events **then** the call is restored as pending pre-execution instead of synthetic interrupted.
- [x] **Given** a call with `tool_execution_started` and no result **when** recovery replays events **then** it receives synthetic interrupted and is not re-executed.
- [x] **Given** legacy step metadata without complete call details **when** recovery replays events **then** current synthetic interrupted behavior remains.
- [x] **Given** multiple recovered calls **when** the loop resumes **then** they execute through the normal gate/tool path in original provider order before the next provider completion.
- [x] **Given** a recovered approval-gated call with durable approved decision **when** the gate runs **then** no new approval prompt is needed and execution proceeds once.
- [x] **Given** a recovered approval-gated call with durable denied decision **when** the gate runs **then** execution is blocked with safe denial metadata.
- [x] **Given** a recovered approval-gated call without durable decision **when** the gate runs **then** the existing owner prompt is reconstructed before any side effect.
- [x] **Given** ask_user/plan_exit or output-truncated calls **when** recovery replays events **then** they are not re-executed in this slice.
- [x] **Given** new recovery event payloads **when** inspected **then** no arguments, command text, URLs, paths, output, approval message or secret appears.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Crash after first parallel result | one result persisted, one started, one never started | completed result preserved; started unfinished synthetic; never-started recovered |
| Malformed ToolCallsJson | assistant message cannot parse | synthetic interrupted fallback |
| Duplicate/missing call id | metadata inconsistent | synthetic interrupted fallback, no throw |
| Out-of-order/corrupted execution markers | started/result event appears before the step metadata | marker/result is still treated as already crossed/completed; no re-execution |
| Malformed execution-start marker | payload cannot be tied to a call | no pending call in the delta is recovered; synthetic fallback only |
| Approval decided then crash before execution | latest decision exists | decision honored exactly once |
| Approval never decided | no decision event | prompt re-created before side effect |
| Restart during recovered execution | partial new events | same started/never-started partition applies recursively |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery:** pin current recovery/event ordering and approval-decision payload behavior.
- [x] **T2 — Planner tests red:** add failing coverage for recoverable, started, legacy, malformed and parallel pending-call partitions.
- [x] **T3 — Recovery model/planner:** add recovered-call contract, execution-start event type and deterministic replay partition.
- [x] **T4 — Pipeline integration tests red/green:** execute recovered calls through normal gates before the next provider round.
- [x] **T5 — Approval decision integration:** consume latest durable decision in the normal approval gate with regression coverage.
- [x] **T6 — Documentation:** update pt-BR/en-US operator docs if behavior is operator-visible.
- [x] **T7 — Verification:** run focused tests, broad run/tool regression, Release build and guards; fix regressions.
- [x] **T8 — Done + PR:** complete DoD, open the PR and merge only when green.

**7.1 Validation strategy by type/stack**

.NET: unit tests for `RunRecoveryPlanner`, focused pipeline/executor integration tests and broad run/tool regression. Release build plus `check-spec-status.py`, `check-docs-parity.py`, `check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py` when applicable.

## 8. Organization Guardrails (mandatory)

- Never commit directly to `main`; use the implementation branch and PR flow.
- Do not modify `.github/workflows/` without explicit human review.
- Do not log or commit secrets, tokens, `.env`, SQLite databases, tool arguments, command text, URLs, output or approval messages.
- Do not re-execute a call marked as execution-started.
- Do not implement full question-form recovery or a cross-process approval control plane in this slice.
- Keep migrations, workflows, dependencies, environment variables and provider wire format unchanged.
- Use the existing central tool execution/gating path rather than a parallel executor.

## 9. Definition of Done

- [x] All requirements (section 4) implemented.
- [x] All acceptance criteria (section 6) covered by passing tests or equivalent validation evidence.
- [x] Edge cases handled or explicitly mapped to existing coverage.
- [x] Release build and focused/broad tests pass locally; CI/coverage/Qodana are green before merge or post-merge fix-forward is opened.
- [x] Guardrails in section 8 respected.
- [x] Logs/telemetry contain no PII/tokens/secrets/tool output/approval messages.
- [x] pt-BR and en-US documentation are updated consistently when user/operator-facing behavior changes; otherwise the internal-recovery nature is explicit in the PR.

**Next action after DoD is complete:** open the PR, merge only when green, validate integrated `main`, then archive this SPEC in a separate bookkeeping PR.

## Delivered

- Implementation PR: [#1118](https://github.com/afonsoft/OpenWebUiCode/pull/1118), squash-merged as `2d62acdc94ac9d7a10b69f67bbe79e2ffbfe384b`.
- Final PR evidence before merge: 26 checks passing, 0 failing, 2 expected skips; NUnit/coverage, Qodana, security, build, E2E and workflow-quality gates green; automated Devin Review completed with no new findings.
- Local final evidence before PR: Release `--no-incremental` clean with 0 warnings/errors, focused/broad recovery-streaming-provider regression 250/250 and repository guards green.
- Post-merge integrated `main` evidence at `2d62acdc94ac9d7a10b69f67bbe79e2ffbfe384b`: 26 checks passing, 0 failing, 1 expected skip (`PR test policy`), including NUnit/coverage, Qodana, security, build, E2E, accessibility and workflow-quality gates.
- Independent child review remained unavailable because of org billing/quota; automated Devin Review ran on the implementation PR.

## Open Questions / Pending Ambiguity

- None.

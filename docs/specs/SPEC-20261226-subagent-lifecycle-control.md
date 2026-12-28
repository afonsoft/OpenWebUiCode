# SPEC-20261226-subagent-lifecycle-control

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `subagent-lifecycle-control` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798319297-subagent-lifecycle-control` |
| Ticket | `roadmap phase 3 item #22 / spec-03 RF-010` |
| Status | `Done` |

## 1. User Story

**As a** maintainer/operator of the agent runtime
**I want** one normalized `subagent_manage` control plane for delegated child runs
**So that** agents and operators can list, inspect, message, cancel, and resume subagents through stable run ids without relying on scattered team/run tools or silently orphaning active children when a parent is interrupted.

**Problem context:**

`delegate_task wait=false` already returns stable child run ids and `run_result` can poll them. Team members can already exchange messages through `team_message`, users can pause/resume/stop runs through endpoints, and child completion already notifies the parent chat. However there is no single machine-oriented lifecycle operation surface for subagents. Cancellation, pause/resume, lineage authorization, team messaging, and parent-interruption behavior are spread across endpoints, team tools, dispatcher internals, and executor state. `spec-03` RF-010 therefore requires a normalized lifecycle control plane with read/write gating and deterministic parking of active children on parent interruption.

This slice implements the control plane for existing single-process child runs. It does not introduce runtime-defined subagents or distributed multi-process control.

## 2. Scope

**In scope:**

- Add a built-in `subagent_manage` tool with normalized operations:
  - `list`
  - `status`
  - `message`
  - `cancel`
  - `resume`
- Use stable child `runId` as the canonical target. Return related `chatId`/`parentRunId` only as structural identifiers.
- Owner-scoped and lineage/team-scoped authorization:
  - direct or transitive descendants of the calling run are in scope;
  - runs/chats explicitly in the same agent team are in scope;
  - unrelated user runs fail closed even when owned by the same user.
- Read-only `list/status` execution without an approval prompt through a narrow operation-aware gate.
- Write-gated `message` and write/exec-gated `cancel/resume` using the existing permission pipeline.
- Unified message delivery:
  - active target run receives steer/queue input using existing durable steer semantics;
  - idle authorized child chat receives a bounded durable user message consumed on the next resume/continuation;
  - no tool set, approval preset, model, permission, or parent scope is changed by a message.
- Canonical pause/resume/stop semantics shared with existing endpoint behavior where practical, including conditional database transitions and actor/reason transition events.
- Parent interruption parking: when a parent run reaches `failed` or `stopped`, active direct child runs are parked as `paused` with durable actor/reason state instead of being silently left ambiguous. Normal parent `completed` does not park intentionally detached background children.
- Structural lifecycle telemetry/events using stable run ids, actor, operation, outcome, and reason only.
- Tests and bilingual operator documentation.

**Out of scope:**

- `define` or runtime-defined subagents.
- Changing the public `delegate_task` spawn types or reimplementing the isolation matrix from the preceding slice.
- Multi-process/distributed lifecycle control, distributed locks, sandbox enforcement, remote agents/outposts, or external CLI process lifecycle control.
- UI redesign, provider wire changes, migrations, workflow changes, dependency changes, or new environment variables.
- Cascading hard kill of process trees, shells, or monitors beyond the existing run cancellation token semantics.
- Fuzzy lineage inference or cross-user administration.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):

The lifecycle tool lives in the API/runtime layer because it must coordinate `ChatRunDispatcher`, `ChatRunPauses`, `ChatRunControlService`, run events, and the existing endpoint pause/resume semantics. `BuiltinToolRegistry` remains the registration/execution seam. `ChatToolGateAsync` is the existing narrow seam for operation-aware built-in gates. Team membership uses `TeamService`/`Chat.TeamId` as the explicit shared-state boundary. Lineage uses `ChatRun.ParentRunId` with a bounded traversal depth.

**Files to read before implementing:**

- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `docs/sdd/specs/spec-03-agent-loop-and-orchestrator.md` (RF-010/RF-013)
- `docs/specs/SPEC-20261010-async-delegate.md`
- `docs/specs/SPEC-20261021-harness-seams.md`
- `docs/specs/SPEC-20261226-subagent-isolation-matrix.md` (when merged/archived)
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs`
- `src/OpenWebUI.Api/Runs/ChatRunControlService.cs`
- `src/OpenWebUI.Api/Runs/ChatRunDispatcher.cs`
- `src/OpenWebUI.Api/Runs/ChatRunPauses.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Api/Runs/ChatRunLifecycleEvents.cs` or current transition writer equivalent
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/RunResultBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/TeamBuiltinTools.cs`
- `tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs`
- `tests/OpenWebUI.Api.Tests/RunPauseResumeTests.cs` and related dispatcher/control tests (use actual names found during implementation)

**Files to create or modify:**

```text
.specs/SPEC-20261226-subagent-lifecycle-control.md
src/OpenWebUI.Api/Runs/SubagentLifecycleService.cs (new, if justified by endpoint/tool sharing)
src/OpenWebUI.Api/Runs/SubagentManageBuiltinTool.cs (new)
src/OpenWebUI.Api/Runs/ChatRunControlService.cs
src/OpenWebUI.Api/Runs/ChatRunDispatcher.cs and/or ChatRunExecutor.cs (narrow parent-interruption parking hook)
src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs (narrow refactor to shared canonical semantics only)
src/OpenWebUI.Api/Program.cs
tests/OpenWebUI.Api.Tests/SubagentLifecycleControlTests.cs (new)
tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs
tests/OpenWebUI.Api.Tests/ChatRunControl*Tests.cs or current focused test files
docs/pt/RECURSOS-AGENTE.md
docs/en/AGENT-FEATURES.md
```

## 4. Requirements

### RF-001: Normalized operation surface

- **Description:** Add one built-in lifecycle tool named `subagent_manage`.
- **Rules:**
  - Schema requires `operation` with enum exactly `list|status|message|cancel|resume`.
  - `run_id` is required for `status`, `message`, `cancel`, and `resume`; it is optional/ignored for `list`.
  - `message` requires non-empty `message` and caps it at the existing team-message bound (4000 chars).
  - `list` supports optional `scope=children|team` (default `children`) and optional bounded `limit` (default no more than 20, hard cap no more than 50).
  - Results are machine-oriented structural payloads and short model-facing text. Payloads may contain ids/status/counts/delivery mode/outcome/reason codes, but never prompt/transcript/message content, tool output, commands, URLs, secrets, or free-form args.
  - Invalid operations/arguments fail without executing side effects.
- **Input → Output:** lifecycle operation + target/scope args → typed structural lifecycle result.

### RF-002: Owner, lineage, and team scoping

- **Description:** Lifecycle operations cannot control arbitrary user runs merely because the model knows an id.
- **Rules:**
  - Every target must belong to the same user as the calling run.
  - A target is allowed only when it is the calling run's direct/transitive descendant through `ChatRun.ParentRunId` (bounded traversal) or when its chat is an explicit member of the same agent team as the caller.
  - `list` default scope returns descendants of the calling run only; `scope=team` returns explicit same-team active/member runs/chats.
  - Cross-team, unrelated same-user, cross-user, missing, or malformed targets fail closed with a safe structural denial.
  - Lineage traversal is bounded and cycle-safe.
- **Input → Output:** caller context + target run id → allow/deny lifecycle scope decision.

### RF-003: Read-only list/status behavior

- **Description:** `list` and `status` expose deterministic lifecycle state without mutating runs.
- **Rules:**
  - These operations execute without approval prompts through a narrow operation-aware gate; malformed/mutating operations do not bypass the normal mutation pipeline.
  - Output includes stable `runId`, `chatId`, `parentRunId`, run status, lifecycle state (`queued|running|paused|terminal`), creation/update timestamps available on the entity, team membership/role when known, and optional isolation kind when the preceding matrix metadata exists.
  - Ordering is deterministic (`CreatedAt` then `Id`) and results are bounded.
  - No partial content/result text is returned; `run_result` remains the result-reading tool.
  - Safe-in-parallel may be true only if implementation remains strictly read-only for these operations and the tool-level contract/test inventory permits the mixed-operation shape; otherwise keep conservative false.
- **Input → Output:** caller scope/target id → bounded lifecycle projection.

### RF-004: Unified message delivery without permission escalation

- **Description:** `message` delivers input to an authorized subagent using existing steer/queue or durable-chat semantics.
- **Rules:**
  - Active target (`queued`, `running`, or `paused`) receives one durable `ChatRunSteer` row: `steer` for running, `queue` for queued/paused, preserving existing endpoint/team semantics.
  - Idle non-terminal authorized child chat may receive one bounded durable user message consumed on the next continuation/resume.
  - Terminal targets do not receive messages and return a structural non-retryable outcome.
  - Delivery never mutates target tools, tool allowlists, approval preset, model, effort, isolation metadata, spawn constraints, team membership, or parent/child scope.
  - Result/telemetry does not echo message content; only delivery mode and structural ids.
- **Input → Output:** target run id + bounded message → typed delivery outcome (`steer|queue|durable|not_deliverable`).

### RF-005: Cancel operation

- **Description:** `cancel` applies the canonical stop semantics to an authorized active child run.
- **Rules:**
  - Queued or paused-not-started targets transition to `stopped` using the same conditional database semantics as the endpoint/control service.
  - Running or paused-started targets receive the dispatcher cancellation token and finish through normal graceful cancellation.
  - Terminal targets are idempotently reported as already terminal without additional mutation.
  - Concurrent state races resolve through conditional updates/reload and return safe structural conflict/not-found outcomes rather than throwing.
  - Actor/reason transition events identify the lifecycle control plane without copying message/prompt content.
- **Input → Output:** target run id → `stopped|stop_requested|already_terminal|not_found|forbidden` outcome.

### RF-006: Resume operation

- **Description:** `resume` continues an authorized paused child run where supported.
- **Rules:**
  - Paused-not-started targets return to `queued` and are enqueued exactly once.
  - Paused-started targets return to `running` and release the in-process pause gate.
  - Queued/running targets are idempotently reported as already active.
  - Terminal or non-paused stopped/failed/completed targets are not resurrected.
  - Concurrent state races use conditional updates and never double-enqueue.
  - Endpoint and tool share the same canonical resume implementation or behaviorally identical tested semantics.
- **Input → Output:** target run id → `queued|running|already_active|terminal|conflict|not_found|forbidden` outcome.

### RF-007: Parent interruption parks active children

- **Description:** Interrupted parent runs do not silently orphan active children.
- **Rules:**
  - When a parent reaches `failed` or `stopped`, direct active children (`queued`, `running`, `paused` already remain parked) are parked as `paused` with durable transition actor/reason metadata.
  - Normal parent `completed` does not park detached background children; existing `delegate_task wait=false` parallelism remains compatible.
  - Running children receive the in-process pause gate; queued children are skipped by the dispatcher while paused.
  - Parking is best-effort and bounded to direct children in the same user/lineage; it must not block or fail the parent's terminal transition.
  - Resume can later continue parked children through RF-006.
  - Multi-process orphan sweeping is out of scope; same-process durable state and gates must be correct.
- **Input → Output:** parent terminal interruption → child park outcomes with stable child run ids.

### RF-008: Structural lifecycle observability

- **Description:** Lifecycle operations and parking emit bounded machine-readable evidence.
- **Rules:**
  - Events/metadata use stable child run/interaction ids, operation, outcome, actor, reason, and timestamps/sequence supplied by the existing event writer.
  - No prompt/transcript/message content, tool output, commands, URLs, secrets, or free-form args are persisted in lifecycle telemetry.
  - Existing run-state transition events remain compatible; lifecycle events are additive.
- **Input → Output:** lifecycle action → durable structural event/transition fact.

## 5. API Contract

No public endpoint, migration, provider wire, workflow, or environment-variable change is required.

Internal built-in tool contract:

| Field | Type | Contract |
| --- | --- | --- |
| `operation` | string enum | exactly `list`, `status`, `message`, `cancel`, `resume` |
| `run_id` | string | canonical target child run id for non-list operations |
| `message` | string | required for `message`; max 4000 chars |
| `scope` | string enum | `children` or `team`; list-only |
| `limit` | integer | bounded list size; implementation-defined default ≤20 and hard cap ≤50 |

Internal additive telemetry:

| Surface | Type | Contract |
| --- | --- | --- |
| run event `subagent.lifecycle` (or project-conventional equivalent) | object | operation/outcome/actor/reason/stable ids only |
| run-state transition events | object | existing schema plus accurate actor/reason for lifecycle actions |

## 6. Acceptance Criteria

- [x] **Given** a parent with two delegated children **when** `subagent_manage list` runs **then** both child run ids appear in deterministic bounded order without result content.
- [x] **Given** `scope=team` in an explicit team **when** list runs **then** same-team member runs appear and unrelated non-team runs do not.
- [x] **Given** a child run id **when** `status` runs **then** stable run/chat/parent ids and lifecycle state are returned without partial content.
- [x] **Given** an unrelated same-user run id **when** any lifecycle operation targets it **then** it fails closed and does not mutate that run.
- [x] **Given** a running authorized child **when** `message` runs **then** exactly one pending steer row is created and no permission/tool/model metadata changes.
- [x] **Given** a queued or paused authorized child **when** `message` runs **then** queue-mode delivery is used consistently with existing semantics.
- [x] **Given** an idle non-terminal authorized child chat **when** `message` runs **then** one bounded durable user message is created for the next continuation and the result does not echo its content.
- [x] **Given** a terminal child **when** `message` runs **then** no steer or durable message is written.
- [x] **Given** a running authorized child **when** `cancel` runs **then** dispatcher cancellation is requested and the eventual terminal state remains governed by existing cancellation semantics.
- [x] **Given** a queued authorized child **when** `cancel` runs **then** it transitions once to stopped and is not dispatched.
- [x] **Given** a terminal child **when** `cancel` runs **then** the outcome is already-terminal/idempotent and no duplicate transition is written.
- [x] **Given** a paused-not-started child **when** `resume` runs **then** it transitions once to queued and is enqueued once.
- [x] **Given** a paused-started child **when** `resume` runs **then** it transitions to running and the pause gate is released.
- [x] **Given** a parent that is stopped/failed with active direct children **when** the parent terminal transition completes **then** those children are paused with durable actor/reason evidence and can later resume.
- [x] **Given** a parent that completes normally with detached background children **when** completion finishes **then** those children are not parked merely because the parent completed.
- [x] **Given** `list` or `status` under an approval-gated preset **when** executed **then** no approval prompt is created; mutating operations still follow the existing approval pipeline.
- [x] **Given** any lifecycle telemetry produced by this slice **when** inspected **then** it contains no message content, prompt/transcript, tool output, commands, URLs, secrets, or free-form args.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Unknown operation | `operation=define` | schema/validation failure; no side effect |
| Missing target | absent/blank `run_id` for status/message/cancel/resume | validation error; no side effect |
| Cross-user target | valid id owned by another user | same safe not-found/forbidden shape; no oracle leakage |
| Unrelated same-user target | valid id outside lineage/team | forbidden; no mutation |
| Cyclic/corrupt lineage | ParentRunId cycle or missing parent rows | bounded traversal fails closed |
| Concurrent resume/dispatch | pause flip races worker claim | conditional update prevents double enqueue |
| Concurrent cancel/claim | stop races worker claim | conditional update or dispatcher cancellation, never both duplicate terminal facts |
| Oversized message | >4000 chars | truncated consistently or rejected; exact behavior pinned by tests |
| malformed matrix metadata | invalid `MetaJson` | status/list tolerate it and omit optional isolation fields |
| parent interrupt race | child finishes before parking scan | no resurrection; terminal child remains terminal |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery/red tests:** pin existing pause/resume/stop/team-message behavior; write failing lifecycle tool authorization/output tests.
- [x] **T2 — Canonical lifecycle service:** extract/share pause/resume/stop semantics without changing endpoint behavior; cover with regression tests.
- [x] **T3 — Tool surface:** implement `subagent_manage` schema, registration, operation dispatch, validation, and structural results.
- [x] **T4 — Scoping:** implement bounded owner/lineage/team authorization and deterministic list/status projections.
- [x] **T5 — Message/cancel/resume:** implement mutations using canonical services and existing permission gates.
- [x] **T6 — Parent parking:** implement narrow terminal interruption hook and durable child parking.
- [x] **T7 — Dynamic read gate:** allow list/status without prompts while preserving write/exec gating.
- [x] **T8 — Regression/docs:** focused lifecycle/delegate/team/control tests, broader regression, bilingual docs.
- [x] **T9 — Verification:** Release build, focused/broad tests, repository guards.
- [x] **T10 — Done + PR:** complete DoD, open PR and merge only when green.

**7.1 Validation strategy by type/stack**

.NET: NUnit integration/unit tests around the lifecycle tool, canonical control service, endpoint regressions, dispatcher/executor parking hook, approval-gate behavior, team compatibility, metadata redaction boundaries, Release build, `check-spec-status.py`, `check-docs-parity.py`, and client guards when applicable.

## 8. Organization Guardrails (mandatory)

- Never commit directly to `main`; use the implementation branch and PR flow.
- Do not modify `.github/workflows/` without explicit human review.
- Do not commit secrets, `.env`, SQLite databases, credentials, prompt/transcript/message content, tool output, commands, URLs, or free-form args in telemetry.
- Do not implement `define`, runtime-defined subagents, sandbox lattice/modes, distributed lifecycle control, or remote execution.
- Do not weaken approval, permission, spawn depth, isolation, workspace, team ACL, or owner scoping rules.
- Keep migrations, workflows, dependencies, provider wire format, permission presets, environment variables, and UI design unchanged.
- Preserve existing endpoint/team/delegate behavior except narrow canonical refactors proven by regression tests.
- Message delivery must never mutate the child's permission/tool/model/isolation scope.

## 9. Definition of Done

- [x] All requirements (section 4) implemented.
- [x] All acceptance criteria (section 6) covered by passing tests or equivalent validation evidence.
- [x] Edge cases handled or explicitly mapped to existing coverage.
- [x] Release build and focused/broad tests pass locally; CI/coverage/Qodana are green before merge or post-merge fix-forward is opened.
- [x] Guardrails in section 8 respected.
- [x] Logs/telemetry/metadata contain no PII/tokens/secrets/prompt/transcript/message content/tool output/commands/URLs/free-form args.
- [x] pt-BR and en-US documentation are updated consistently.

**Next action after DoD is complete:** open the PR, merge only when green, validate integrated `main`, then archive this SPEC in a separate bookkeeping PR.

## Implementation History

Implementation merged in PR #1125 and hardened through fix-forward PRs #1126, #1127 and #1128; integrated `main` validation completed green at `78d3f2d0`.

## Open Questions / Pending Ambiguity

- None for this slice. Multi-process orphan reconciliation and hard propagation to shells/monitors remain later RF-013/chaos-resume work, explicitly out of scope here.

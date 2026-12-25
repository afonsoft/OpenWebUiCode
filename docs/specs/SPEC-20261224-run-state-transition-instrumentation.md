# SPEC — run-state-transition-instrumentation

## 0. Metadata

| Campo | Valor |
| --- | --- |
| Feature | `run-state-transition-instrumentation` |
| Type | `Feature` |
| Stack | `.NET 10 / ASP.NET Core / EF Core / NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798224000-run-state-transitions` |
| Ticket | `spec-03-agent-loop-and-orchestrator` RF-001/RF-014; `spec-05-phased-delivery-plan` Phase 1 deliverable 5 |
| Status | `Done` |

## 1. User Story

As an operator/auditor of detached chat runs, I want every persisted coarse run-status transition to leave a durable, structured transition record, so that replay, debugging, recovery and telemetry can explain how a run moved through `queued/running/paused/completed/failed/stopped/interrupted` without inferring that history from scattered side effects.

Problem context: the current executor/dispatcher already persists detailed loop facts (`snapshot`, `phase`, `step_started`, `tool_call`, `tool_result`) and emits terminal bus events, but direct coarse status mutations are spread across dispatcher, executor, endpoints and control services. Several transitions leave no durable transition fact with actor/reason, especially pause/resume, queued stop, orphan interruption and dispatcher/claim failures. This slice is the Phase 1 instrumentation seam only; it must not rewrite the executor or implement the full granular state machine yet.

## 2. Scope

**In scope:**

- Add a durable internal `run_state` transition event type with a small safe payload contract.
- Instrument all existing persisted coarse `ChatRun.Status` mutations owned by the chat-run lifecycle: dispatcher claim/rejection/orphan interruption/dispatcher failure, executor resume-corruption/preflight/terminal finish, endpoint pause/resume, canonical queued-stop control, pipeline stalled-run replacement, delegate child pre-dispatch failure, and structured-retry queue failure.
- Keep payloads structural: previous/next status, actor, reason, correlation id and optional bounded owner/instance metadata; never content, prompt, error message, arguments, command, URL, output, raw paths or secrets.
- Cover pause/resume and orphan-interruption instrumentation with integration tests; cover terminal/claim behavior through focused existing executor/dispatcher tests or new narrow tests where practical.
- Document the contract in pt-BR/en-US operational docs.

**Out of scope:**

- Full granular run state machine or new persisted states (`preparing`, `streaming_model`, `parsing_tool_calls`, `approval_pending`, `waiting_subagent`, `cancelling`, etc.).
- Executor rewrite, transition-rule enforcement, recovery behavior changes, run control behavior changes, provider/parser changes, UI/ACP changes, migrations, workflow/CI changes, environment variables, sandbox/outposts/remote execution.
- Instrumenting initial insertion of every queued run at all creation sites; the initial state remains the persisted row default, while this slice records subsequent transitions.
- Making transition event insertion transactional with the status mutation; existing durable-event writing is best-effort by design.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs` — add the `run_state` durable event type and, if useful, small constants/helpers for the safe payload shape.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — instrument resume-corruption, preflight failure and terminal status transitions without changing control flow.
- `src/OpenWebUI.Api/Runs/ChatRunDispatcher.cs` — instrument queue rejection, atomic claim, watchdog orphan interruption and dispatcher failure.
- `src/OpenWebUI.Api/Runs/ChatRunControlService.cs` — instrument direct queued/paused-not-started stop.
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs` — instrument pause/resume after the conditional status flip succeeds.
- `src/OpenWebUI.Api/DevPipeline/DevPipelineService.cs` — instrument stalled-run replacement.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs` — instrument child pre-dispatch binding failure.
- `src/OpenWebUI.Infrastructure/ChatTools/StructuredOutput.cs` and `RunResultBuiltinTool.cs` — pass the writer boundary for structured-retry queue failure.
- `tests/OpenWebUI.Api.Tests/ChatRunEndpointsTests.cs` — pause/resume durable transition audit coverage.
- `tests/OpenWebUI.Api.Tests/RunRecoveryTests.cs` — orphan/interrupted transition audit coverage.
- Existing executor/dispatcher regression suites — behavior must remain unchanged.
- `docs/pt/ADE-HARNESS.md` and `docs/en/ADE-HARNESS.md` — bilingual contract documentation.

**Files to read before implementing:**

- `docs/sdd/specs/spec-03-agent-loop-and-orchestrator.md` RF-001/RF-014 and T2
- `docs/sdd/specs/spec-05-phased-delivery-plan.md` Phase 1 deliverable 5
- `src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs`
- `src/OpenWebUI.Infrastructure/Runs/AgentRunEventBus.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Api/Runs/ChatRunDispatcher.cs`
- `src/OpenWebUI.Api/Runs/ChatRunControlService.cs`
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs`
- `tests/OpenWebUI.Api.Tests/ChatRunEndpointsTests.cs`
- `tests/OpenWebUI.Api.Tests/RunRecoveryTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261224-run-state-transition-instrumentation.md
src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
src/OpenWebUI.Api/Runs/ChatRunDispatcher.cs
src/OpenWebUI.Api/Runs/ChatRunControlService.cs
src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs
src/OpenWebUI.Api/DevPipeline/DevPipelineService.cs
src/OpenWebUI.Infrastructure/ChatTools/StructuredOutput.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/RunResultBuiltinTool.cs
tests/OpenWebUI.Api.Tests/ChatRunEndpointsTests.cs
tests/OpenWebUI.Api.Tests/RunRecoveryTests.cs
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001 — Durable coarse transition event

- **Description:** define a durable `run_state` event for persisted coarse run-status transitions.
- **Rules:**
  - Payload fields are limited to `from`, `to`, `actor`, `reason`, `correlationId` and optional safe structured `ownerInstance` metadata when already available.
  - `from`/`to` use only existing persisted statuses: `queued`, `running`, `paused`, `completed`, `failed`, `stopped`, `interrupted`.
  - `actor` uses a small controlled vocabulary (`system` or `user` in this slice); when the executor cannot distinguish user cancellation from server shutdown in the existing token-only seam, the terminal writer remains `system` rather than inventing provenance.
  - `reason` is lowercase snake_case, bounded and controlled; no free-form error text.
  - `correlationId` is the run id unless a more specific existing internal correlation id is already available.
  - No raw exception message, prompt, output, arguments, command, URL, file content, workspace path or secret enters the payload.
- **Input → Output:** persisted run-status mutation → append-only structured `run_state` event.

### RF-002 — Lifecycle mutation coverage

- **Description:** instrument existing status transitions at the mutation boundary without changing their behavior.
- **Rules:**
  - Dispatcher: queue-full rejection, atomic queued/resumed claim to running, watchdog orphan interruption and dispatcher internal failure.
  - Executor: corrupted resume interruption, preflight failure and terminal finish (`completed`, `failed`, `stopped`).
  - Control/endpoint paths: direct queued/paused-not-started stop, pause, and resume to queued/running.
  - Lifecycle-adjacent pre-dispatch/recovery paths already mutating runs: pipeline stalled replacement, delegate child binding failure and structured-retry queue failure.
  - The event is recorded only after the conditional/atomic status mutation succeeds; failed races do not emit false transitions.
  - If two transitions race, the emitted reason/actor reflects the winning writer; no transition may be fabricated for a losing writer.
- **Input → Output:** winning lifecycle mutation → one corresponding best-effort durable transition event.

### RF-003 — Compatibility and observability

- **Description:** transition instrumentation is additive and consumable by the existing event bus/replay machinery.
- **Rules:**
  - Existing SSE `status` events, persisted `ChatRun.Status`, terminal bus events (`run.started`, `run.completed`, `run.failed`, `run.stopped`) and recovery semantics remain unchanged.
  - `RunEventWriter` continues scrubbing payloads and isolating write failures; instrumentation must never fail the run/control operation.
  - Existing replay ignores unknown/new event types without breaking.
- **Input → Output:** lifecycle mutation → same visible behavior plus durable additive audit evidence.

### RF-004 — Documentation

- **Description:** document the additive transition contract bilingually.
- **Rules:** pt-BR/en-US docs state payload fields, controlled vocabulary, best-effort/non-transactional nature and exclusion of content/secrets.

## 5. API Contract

No public HTTP/API contract changes. Internal durable event example:

```json
{
  "from": "queued",
  "to": "running",
  "actor": "system",
  "reason": "dispatcher_claim",
  "correlationId": "run-id"
}
```

The example is illustrative; optional fields absent under existing safe-projection rules remain absent.

## 6. Acceptance Criteria

- [x] **Given** a queued run is paused and then resumed **when** the conditional flips win **then** durable `run_state` events record `queued→paused` and `paused→queued` with actor `user` and stable reasons.
- [x] **Given** an orphaned non-resumable running run is interrupted by the watchdog **when** the sweep persists the transition **then** a durable `run_state` event records `running→interrupted` with actor `system` and a watchdog reason.
- [x] **Given** terminal executor completion/failure/stop **when** the existing terminal flow finishes **then** a best-effort durable `run_state` event records the terminal status without copying error text/content.
- [x] **Given** a conditional status flip loses a race **when** the endpoint/control operation returns conflict or follows the existing path **then** no losing transition event is emitted.
- [x] **Given** existing run recovery, pause/resume, dispatcher and executor regressions **when** the suite runs **then** behavior remains unchanged.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| resumed orphan already running with same owner | dispatcher claim predicate allows running resume | transition event still records the actual previous status (`running`) rather than inventing `queued` |
| stopped before start | queued or paused-not-started run | direct terminal `stopped` event with user actor; no synthetic cancelling state |
| event write fails | database/write failure inside best-effort writer | lifecycle operation continues; existing writer logging applies |
| run never starts | queued creation only | no fabricated initial transition is required in this slice |

## 7. Task Plan

- [x] **T1 — Red tests:** add failing integration assertions for pause/resume and watchdog interruption durable transition events.
- [x] **T2 — Event contract:** add `run_state` type/helper and implement narrow instrumentation at lifecycle mutation boundaries.
- [x] **T3 — Regression hardening:** cover terminal executor event and no-false-transition race behavior where practical without over-mocking.
- [x] **T4 — Documentation:** update pt-BR/en-US operational docs.
- [x] **T5 — Validation/PR:** Release `--no-incremental` build, focused/regression tests, guards, QA review, PR, CI/Qodana/review, green merge, post-merge validation and archival.

**7.1 Validation strategy:**

- NUnit endpoint integration for pause/resume durable event payloads/order.
- NUnit dispatcher recovery integration for orphan interrupted transition payload.
- Existing `RunRecoveryTests`, `ChatRunEndpointsTests`, executor/tool streaming regressions must remain green.
- `check-spec-status` and `check-docs-parity` green.
- No migrations, workflows, dependencies, environment variables or UI changes.

## 8. Organization Guardrails

- Never commit directly to `main`; use branch + PR.
- Do not modify `.github/workflows/`.
- Do not commit secrets, `.env` or SQLite databases.
- Comments and test names in pt-BR; code/commits in English; operational documentation in pt-BR/en-US.
- No suppressions, NOSONAR, pragmas or `ExcludeFromCodeCoverage`.
- Do not expand scope to a full state machine rewrite, executor rewrite, normalized stream parser, sandbox/outposts/remote execution, provider protocol changes, public endpoints, UI/ACP behavior or migration changes.
- Do not copy error text/content into transition metadata.

## 9. Definition of Done

- [x] RF-001 through RF-004 implemented.
- [x] Acceptance criteria covered by passing tests.
- [x] Edge cases handled or explicitly documented.
- [x] Release `--no-incremental` build and focused/regression tests green.
- [x] `check-spec-status` and `check-docs-parity` green.
- [x] No run-control behavior, recovery behavior, provider/parser, UI, workflow, env var or migration change outside scope.
- [x] Transition metadata contains no output, prompt, arguments, commands, URLs, file contents, raw workspace paths, exception messages or secrets.
- [x] PR merged only when green; post-merge main validated before archival.

**Next action after DoD is complete:** implement the remaining Phase 1 seam: normalized stream parser contract for finish reasons and malformed tool calls.

## Delivered

Implemented in PR [#1083](https://github.com/afonsoft/OpenWebUiCode/pull/1083), squash-merged as `63d7eeb4` (`feat: instrument run state transitions`). Final head before merge was `d69b8684`; earlier CI/Qodana findings were fixed in the branch and the final PR state had Qodana clean. The PR was merged externally before the final NUnit/coverage gate completed, so this SPEC was not archived on merge evidence alone.

Post-merge validation exposed an unrelated timing flaw in `Slack_Evento_Duplicado_Nao_Duplica_Mensagem_Ou_Run`: the assertion counted the asynchronous assistant response in addition to the external inbound user message. The test-only fix-forward landed in PR [#1084](https://github.com/afonsoft/OpenWebUiCode/pull/1084), squash-merged as `b5365840` (`test: stabilize slack duplicate inbound assertion`).

Authoritative integrated post-merge validation: `b5365840` completed with 26 checks passing, 0 failing, and only the expected `PR test policy` skipped, including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, `Coverage Baseline Ratchet`, CodeQL, Trivy, Qodana, SonarQube, client validation, visual smoke, axe-core and real-provider chat E2E. Independent Devin Review/child review was unavailable in this session because organization trial billing/quota returned HTTP 402; this is recorded as an availability limitation, not as a review pass.

## Open Questions / Pending Ambiguity

- None for this slice.

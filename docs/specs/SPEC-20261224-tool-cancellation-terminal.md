# SPEC-20261224-tool-cancellation-terminal

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `tool-cancellation-terminal` |
| Type | `Infra / Bugfix` |
| Stack | `.NET 10 / ASP.NET Core / NUnit / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798217000-tool-cancellation-terminal` |
| Ticket | `spec-01-unified-tool-runtime` RF-001/RF-013; `spec-05` Phase 1 acceptance criterion 5 |
| Status | `Done` |

## 1. User Story

**As a** operator or machine consumer auditing agentic runs
**I want** every in-flight tool invocation to receive an independent terminal cancellation outcome when a run is interrupted
**So that** replay, recovery, telemetry and tool-result consumers never see a batch of tools vanish without per-call evidence or confuse cancellation with a generic execution failure.

**Problem context:**
`spec-05-phased-delivery-plan` Phase 1 requires: given a run interruption during tools, cancellation propagation must give each in-flight invocation an independent terminal outcome. Today `ChatPipeline` lets `OperationCanceledException` escape the sequential tool path and the parallel wrapper converts it to a generic execution failure. Publication callbacks also receive the already-cancelled token, so the terminal `tool_result` may never be persisted/emitted. This violates the runtime invariant that a tool may never report success when cancelled and leaves incomplete evidence for recovery/replay.

This slice deliberately hardens only terminal outcome evidence at the existing tool-loop seam. It does not rewrite the executor, implement full canonical execution context, or change user-facing cancellation semantics of the run.

## 2. Scope

**In scope:**

- Convert cancellation of an in-flight tool invocation into a per-invocation terminal outcome with structured safe metadata `errorCode=tool_cancelled`, `errorRetryable=false`.
- Preserve cancellation propagation of the run after terminal outcomes for the in-flight sequential/parallel invocations are published.
- Publish cancellation outcomes using a cancellation-tolerant publication path when the run token is already cancelled.
- Mark unified runtime envelope status as `cancelled` for these outcomes while preserving safe runtime error projection.
- Cover sequential and parallel safe-tool batches with focused NUnit tests.
- Update bilingual operational documentation only where the cancellation outcome contract is incomplete.

**Out of scope:**

- Changing when users can cancel/resume runs or any outer `ChatRunStatus` transition.
- Executor rewrite, full run state machine, normalized stream parser, sandbox/outposts/remote execution, approval policy, output caps/handles, provider protocol changes, UI changes, migrations, workflows/CI or environment variables.
- Retrying cancelled tools or converting cancellation into success.
- Changing non-cancelled exception behavior, timeout taxonomy, tool output text beyond the safe fixed cancellation outcome, or client-visible SSE event names.
- Capturing partial output/artifacts from tools that abort by throwing cancellation; outcomes already returned with proven cancellation metadata keep their existing bounded payload, but reconstructing partial artifacts from thrown cancellations is a later slice.
- Canonical execution context fields beyond the already delivered invocation identity.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs` — additive internal outcome flag for cancellation, if needed by the pipeline.
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs` — sequential/parallel call execution, cancellation conversion, publication ordering and rethrow boundary.
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs` — existing safe runtime projection consumed by the pipeline; preferably no change required.
- `src/OpenWebUI.Infrastructure/Runs/OpenTelemetryRunObserver.cs` — existing safe OTel projection consumed by run events; add only the exact cancellation outcome mapping.
- `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs` — focused tool-loop integration coverage using controlled fake builtins and the mock provider.
- `tests/OpenWebUI.Api.Tests/ToolErrorTaxonomyTests.cs` — HTTP transport cancellation regression.
- `tests/OpenWebUI.Api.Tests/OpenTelemetryRunObserverTests.cs` — telemetry regression.
- `docs/pt/ADE-HARNESS.md` and `docs/en/ADE-HARNESS.md` — bilingual runtime contract documentation if cancellation evidence is not already explicit.

**Files to read before implementing:**

- `docs/sdd/specs/spec-01-unified-tool-runtime.md` RF-001/RF-012/RF-013 and cancellation edge cases
- `docs/sdd/specs/spec-05-phased-delivery-plan.md` Phase 1 acceptance criterion 5
- `docs/specs/SPEC-20261224-tool-invocation-identity.md`
- `docs/specs/SPEC-20261224-tool-contract-inventory.md`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs`
- `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261224-tool-cancellation-terminal.md
src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs
src/OpenWebUI.Infrastructure/Runs/OpenTelemetryRunObserver.cs
src/OpenWebUI.Api/Completions/ChatPipeline.cs
tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs
tests/OpenWebUI.Api.Tests/ToolErrorTaxonomyTests.cs
tests/OpenWebUI.Api.Tests/OpenTelemetryRunObserverTests.cs
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001 — Cancellation becomes a safe per-invocation outcome

- **Description:** an `OperationCanceledException` caused by the run cancellation token during tool execution is converted into an outcome for that invocation instead of a generic failure or missing result.
- **Rules:**
  - Text remains concise and model-facing: cancellation is an error, never success.
  - Structured metadata contains exactly the safe taxonomy fields needed by the existing boundary: `errorCode=tool_cancelled` and `errorRetryable=false`.
  - No exception message, command, arguments, output, URL, file content, workspace path or secret is copied into cancellation metadata.
  - Cancellation is never retried, even for read-only tools.
- **Input → Output:** run cancellation during invocation → terminal invocation outcome with safe cancellation taxonomy.

### RF-002 — Parallel batch independent terminal outcomes

- **Description:** when cancellation interrupts a parallel safe-tool group, every scheduled in-flight invocation in that group receives its own outcome slot before the run cancellation continues.
- **Rules:**
  - Invocations already executing, waiting on the parallelism cap, or cancelled by the shared token each receive an outcome; one cancelled sibling must not erase sibling outcomes.
  - Publication order remains the original provider call order.
  - Calls in later sequential groups or later rounds are not fabricated as cancelled because they were never in flight.
- **Input → Output:** cancellation during parallel group → ordered terminal outcome for each in-flight invocation, then cancellation propagates.

### RF-003 — Cancellation-tolerant publication boundary

- **Description:** terminal cancellation outcomes must be emitted/persisted even though the run token is already cancelled.
- **Rules:**
  - Publication of already-produced terminal outcomes may use a non-cancelled publication token only for that narrow publication boundary.
  - After publication of the in-flight invocation or parallel group, the original cancellation must propagate and end the tool loop.
  - The publication boundary must not swallow cancellation indefinitely or continue into another provider round.
- **Input → Output:** cancelled run token + terminal outcome → outcome published, then `OperationCanceledException` continues.

### RF-004 — Unified envelope status

- **Description:** when unified runtime envelope projection is enabled, cancellation outcomes carry normalized status `cancelled`.
- **Rules:**
  - `runtime.status` is `cancelled`, not `success` or generic `error`.
  - `runtime.error.code` is `tool_cancelled` and `runtime.error.retryable` is false when safe projection is available.
  - Canonical invocation identity, provider correlation and wall time behavior remain unchanged.
- **Input → Output:** cancelled invocation outcome → unified envelope with cancelled status and safe error taxonomy.

### RF-005 — Documentation

- **Description:** pt-BR/en-US operational documentation states the cancellation terminal-outcome contract.
- **Rules:** document independent per-invocation outcomes, no retry, safe metadata, envelope status `cancelled`, and the boundary that later/not-started calls are not fabricated.
- **Input → Output:** operator reading docs → correct replay/recovery expectations.

### RF-006 — Telemetry projection

- **Description:** the existing OpenTelemetry run observer classifies a cancelled terminal tool outcome as cancellation instead of ordinary completion.
- **Rules:** only exact safe fields (`runtime.status=cancelled` or root `errorCode=tool_cancelled`) drive the classification; output, arguments, exception text and secrets remain excluded; metric labels continue through the existing controlled normalization.
- **Input → Output:** durable `tool_result` cancellation payload → tool span outcome `cancelled` and normalized metric bucket.

## 5. API Contract

No public REST endpoint or SSE event-name changes. When unified envelopes are enabled, a cancelled invocation keeps the existing `tool_result` event shape and may contain:

```json
{
  "errorCode": "tool_cancelled",
  "errorRetryable": false,
  "runtime": {
    "schemaVersion": 1,
    "invocationId": "inv-0123456789abcdef0123456789abcdef",
    "providerCallId": "call-1",
    "tool": "builtin_file_read",
    "status": "cancelled",
    "wallTimeMs": 12,
    "error": {
      "code": "tool_cancelled",
      "retryable": false
    }
  }
}
```

The example is illustrative; fields that are absent under existing safe-projection rules remain absent.

## 6. Acceptance Criteria

- [x] **Given** two parallel safe read tools are in flight **when** the run token is cancelled **then** both produce ordered terminal outcomes, both are published, each structured result has `tool_cancelled`/non-retryable metadata, and the loop then throws cancellation.
- [x] **Given** unified envelope projection is enabled for the same batch **when** results are published **then** each runtime envelope has status `cancelled` and safe error projection.
- [x] **Given** one sequential tool is in flight **when** cancellation interrupts it **then** its terminal cancellation outcome is published before the loop cancellation escapes.
- [x] **Given** a cancellation metadata payload **when** inspected **then** it contains no exception message, arguments, output text, command, URL, workspace path or secret.
- [x] **Given** a batch with calls not yet started in a later group **when** cancellation ends the current group **then** no fabricated terminal outcome is emitted for those not-started calls.
- [x] **Given** a durable cancellation `tool_result` reaches the OTel observer **when** the tool span finishes **then** its outcome is `cancelled` without copying output/arguments into telemetry.
- [x] **Given** a non-cancelled parallel batch **when** regression tests run **then** ordering, cap, denial and failure behavior remain unchanged.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| invocation waiting for parallelism cap | cancellation before semaphore entry | cancelled terminal outcome, no execution side effect |
| tool throws `OperationCanceledException` without run cancellation | internal tool cancellation/timeout ambiguity | not treated as successful; existing behavior otherwise unchanged |
| publication callback observes cancelled token | run token already cancelled | terminal outcome still reaches callback through the narrow publication boundary |
| envelope disabled | unified envelope false | safe root metadata remains, no additive runtime envelope is invented |

## 7. Task Plan

- [x] **T1 — Red tests:** add failing focused tests for parallel cancellation publication/order/metadata/status and sequential cancellation publication.
- [x] **T2 — Cancellation outcome:** implement narrow conversion and additive internal cancellation marker in `ToolExecutionOutcome` if needed.
- [x] **T3 — Publication boundary:** publish in-flight terminal outcomes cancellation-tolerantly, preserve ordering, then rethrow cancellation.
- [x] **T4 — Documentation:** update pt-BR/en-US operational docs.
- [x] **T5 — Validation/PR:** Release `--no-incremental` build, focused/regression tests, guards, QA review, PR, CI/Qodana/review, green merge, post-merge validation and archival.

**7.1 Validation strategy:**

- NUnit tool-loop integration tests using fake safe parallel builtins and the mock provider.
- Existing parallel ordering/cap/denial/failure regressions in `ProviderServiceTests` must remain green.
- Existing invocation identity/output/error taxonomy regressions must remain green.
- `check-spec-status` and `check-docs-parity` green.
- No new dependencies, migrations, workflows or environment variables.

## 8. Organization Guardrails

- Never commit directly to `main`; use branch + PR.
- Do not modify `.github/workflows/`.
- Do not commit secrets, `.env` or SQLite databases.
- Comments and test names in pt-BR; code/commits in English; operational documentation in pt-BR/en-US.
- No suppressions, NOSONAR, pragmas or `ExcludeFromCodeCoverage`.
- Do not expand scope to sandbox/outposts/remote execution, full canonical execution context, explicit run-state rewrite, stream parser rewrite, UI, PTY streaming, provider protocol changes or public endpoints.
- Do not retry or continue cancelled invocations after the terminal outcome boundary.

## 9. Definition of Done

- [x] RF-001 through RF-006 implemented.
- [x] Acceptance criteria covered by passing tests.
- [x] Edge cases handled or explicitly documented.
- [x] Release `--no-incremental` build and focused/regression tests green.
- [x] `check-spec-status` and `check-docs-parity` green.
- [x] No run-control behavior, approval/risk, output cap/handle, sandbox, UI, workflow, env var or migration change outside scope.
- [x] Cancellation metadata contains no output, arguments, commands, URLs, file contents, raw workspace paths, exception messages or secrets.
- [x] PR merged only when green; post-merge main validated before archival.

**Next action after DoD is complete:** choose the remaining Phase 1 seam: explicit run-state instrumentation or normalized stream parser contract.

## Open Questions / Pending Ambiguity

- None for this slice.

## Delivered

- Implementation delivered in `main` by [PR #1080](https://github.com/afonsoft/OpenWebUiCode/pull/1080), squash merge `5342f151` (`feat: publish terminal cancelled tool outcomes`).
- Implementation validation before #1080: Release `--no-incremental` build clean; focused tests 15/15 green; targeted regression 318/318 green; SPEC/docs/diff guards green; no new environment variables.
- During #1080 validation, Qodana reported 11 test-only findings around async/cancellation overloads and collection expressions. Commit `4871b4d1` fixed them without suppressions before the PR became green.
- Post-merge validation of `5342f151` found one assertion drift in `EndpointEdgeTests`: the HTTP cancellation test still expected the old generic error text even though the SPEC intentionally changed externally cancelled HTTP tools to the fixed safe terminal cancellation outcome. Test-only fix-forward [PR #1081](https://github.com/afonsoft/OpenWebUiCode/pull/1081), squash merge `3fe8ce53` (`test: align endpoint cancellation expectation`), updated only that expectation.
- Independent child-session review was unavailable because the organization quota/billing was exhausted; the merge proceeded under the user's explicit green-merge authorization.
- Post-merge validation of integrated `main` commit `3fe8ce53`: 26 checks passing, 0 failures, 1 skipped, including `Tests + Coverage Gate (NUnit)`, Qodana, SonarQube, CodeQL, Docker and security scans.

# SPEC-20261225-run-structured-output

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `run-structured-output` |
| Type | `Feature / API` |
| Stack | `.NET 10 / ASP.NET Core / NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798200546-run-structured-output` |
| Ticket | TBD — blueprint `docs/sdd/specs/spec-05-phased-delivery-plan.md` issue #14 |
| Status | `Done` |

## 1. User Story

**As an** OpenWebUiCode machine-client/API maintainer
**I want** top-level runs to accept an optional JSON output schema and emit validated structured-output events
**So that** machine consumers do not need to parse prose when they need deterministic final results.

**Problem context:**

`delegate_task` already has audited local structured-output validation and corrective retry for child runs. Top-level chat runs do not: the enqueue contract has no schema, the executor never validates the final answer, and no terminal-adjacent machine event distinguishes valid structured output from prose. Blueprint `spec-03` RF-008 requires run-level structured final output. Blueprint `spec-04` RF-004 requires a negotiation seam; provider-native serialization depends on the capability-profile work in the next blueprint slice, so this slice implements the explicit local-fallback mode without pretending provider-native support exists.

## 2. Scope

**In scope:**

- Optional `outputSchema` JSON object and `schemaMode` (`permissive`/`strict`) on the internal enqueue-run API contract.
- Fail-fast schema validation before persisting a user message or creating a run.
- Reuse and minimally harden the existing `StructuredOutput` validator/contract metadata.
- Hidden prompt-contract injection for the model without persisting the schema instructions as a visible user message.
- Final-answer validation for runs with a contract.
- One bounded non-tool corrective completion for `strict` mode when the first final answer is invalid; no tool side effects are re-executed.
- Terminal-adjacent durable and live events: `structured_output` when valid, `structured_output_error` when invalid/unavailable.
- Explicit local-fallback negotiation metadata in diagnostics; raw prose remains in the normal run/chat final content path.
- Regression/unit/integration tests and bilingual documentation.

**Out of scope:**

- Provider-native `response_format`/JSON Schema serialization or provider API changes.
- Provider capability profiles, OmniRoute cache mode, reasoning baseline, exact provider capability detection, or model-specific negotiation.
- ACP v2/remote ACP or advertising structured output as an ACP capability when the protocol has no compatible representation.
- Public UI for schema authoring, migrations, workflows, dependencies, environment variables, sandbox/outposts/remote execution.
- Copying secrets, tool arguments/results, provider payloads, file contents, URLs, or raw schema/output into logs. The structured output itself is user-requested machine output and may appear only in the dedicated structured-output event.
- Changing interactive runs that do not provide `outputSchema`.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Application/Contracts/ChatRunContracts.cs` — enqueue request contract.
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs` — fail-fast validation and run metadata attachment.
- `src/OpenWebUI.Infrastructure/ChatTools/StructuredOutput.cs` — reusable schema/contract helpers, size/depth limits, correction prompt.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — hidden prompt contract, final validation, strict correction, terminal-adjacent events.
- `src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs` — additive durable event types.
- `tests/OpenWebUI.Api.Tests/` — validator, endpoint, and fake-provider executor integration tests.
- `docs/en/AGENT-FEATURES.md` and `docs/pt/RECURSOS-AGENTE.md` — bilingual documentation.

**Files to read before implementing:**

- `docs/sdd/specs/spec-03-agent-loop-and-orchestrator.md` RF-008
- `docs/sdd/specs/spec-04-llm-gateway-and-protocols.md` RF-004
- `docs/specs/SPEC-20261204-structured-subagent-output.md`
- `src/OpenWebUI.Infrastructure/ChatTools/StructuredOutput.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs`
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs`
- `tests/OpenWebUI.Api.Tests/StructuredSubagentOutputTests.cs`
- `tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261225-run-structured-output.md
src/OpenWebUI.Application/Contracts/ChatRunContracts.cs
src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs
src/OpenWebUI.Infrastructure/ChatTools/StructuredOutput.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs
tests/OpenWebUI.Api.Tests/StructuredSubagentOutputTests.cs
tests/OpenWebUI.Api.Tests/RunStructuredOutputTests.cs
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

## 4. Requirements

### RF-001: Run-start contract and fail-fast validation

- **Description:** Accept optional structured-output configuration when enqueueing a top-level run.
- **Rules:**
  - `EnqueueChatRunRequest` gains optional `OutputSchema` (`JsonElement?`) and `SchemaMode` (`string?`) without breaking existing positional callers.
  - JSON property names are camelCase: `outputSchema`, `schemaMode`.
  - `schemaMode` defaults to `permissive`; only `permissive` and `strict` are accepted.
  - `schemaMode` without `outputSchema` is rejected with HTTP 400 and `error_code=output_schema_invalid` before any message/run mutation.
  - Non-object schemas, unsupported schema keywords/types, remote/external references, oversized schemas, and excessive nesting are rejected with the same safe error code; no schema text is copied into the response detail.
  - Runs without `outputSchema` follow the exact existing path.
- **Input → Output:** enqueue payload → validated contract attached to `ChatRun.MetaJson` or fail-fast 400.

### RF-002: Safe schema subset hardening

- **Description:** Reuse the existing child structured-output validator while making schema acceptance bounded.
- **Rules:**
  - Supported subset remains the audited subset already implemented: `type`, `properties`, `required`, `items`, `enum`, `additionalProperties`, `nullable`, `anyOf`, `oneOf`, and metadata keys already accepted by the helper.
  - `$ref` and unknown keywords remain unsupported; no network fetching or external schema resolution is allowed.
  - Canonical schema JSON is limited to 16_384 characters and schema nesting depth to 32 levels.
  - Validation errors are structural/path-based only; they must not copy user content, output values, secrets, URLs, or provider payloads.
  - Hardening may also protect child structured output because the helper is shared, but child behavior otherwise remains unchanged.
- **Input → Output:** schema object → canonical bounded contract or structural validation error.

### RF-003: Hidden prompt contract

- **Description:** Tell the model to produce only schema-conforming JSON without persisting instructions as a visible user message.
- **Rules:**
  - The executor reads the contract from run metadata and injects the existing structured-output prompt contract as an internal system message in the effective provider request.
  - The persisted user message content remains unchanged.
  - The injected contract participates in the normal initial snapshot/recovery path.
  - No schema instruction is added when no contract exists.
- **Input → Output:** run contract + enriched request → provider request with hidden formatting instruction.

### RF-004: Final validation and local-fallback diagnostics

- **Description:** Validate the final assistant content before the run is completed.
- **Rules:**
  - Validation uses the existing local `StructuredOutput.Validate` logic.
  - Valid output is not duplicated into prose metadata; the normal prose/final-content path remains the raw assistant output, while parsed output is emitted in the dedicated structured-output event.
  - `permissive` invalid output completes the run as prose best effort and emits `structured_output_error` with structural diagnostics.
  - Diagnostics include `schemaMode`, `validationMode=local`, `providerMode=local_fallback`, `corrected` boolean, and bounded structural `validationError` when present.
  - Raw final text is preserved by the existing chat/run final-content path, not copied into telemetry beyond the intentional structured-output event payload.
- **Input → Output:** final answer + schema contract → valid parsed output or diagnostics.

### RF-005: Strict corrective retry

- **Description:** In `strict` mode, perform at most one bounded correction pass after the first invalid final answer.
- **Rules:**
  - The correction uses the existing correction prompt and a non-streaming provider completion.
  - Tool calling is disabled for the correction pass; no tool side effects are re-executed.
  - The correction pass is internal and does not broadcast a second assistant answer stream to the user.
  - If correction returns valid JSON, the corrected JSON becomes the final content used for completion/persistence and the event is `structured_output` with `corrected=true`.
  - If correction fails validation, is unavailable, or throws, the original final content remains the prose best effort and the run completes with `structured_output_error`; the run is not failed solely because structured validation failed.
  - Exactly one correction pass is attempted; no recursive retry loop.
- **Input → Output:** invalid strict final answer → one corrected valid output or terminal structured-output error.

### RF-006: Terminal-adjacent events

- **Description:** Emit machine-consumable structured-output events immediately before terminal status/done.
- **Rules:**
  - Valid output emits durable `structured_output` and live SSE event with `type`, `runId`, `valid=true`, `schemaMode`, `providerMode`, `corrected`, and parsed `output`.
  - Invalid/unavailable output emits durable `structured_output_error` and live SSE event with `type`, `runId`, `valid=false`, `schemaMode`, `providerMode`, `corrected`, and safe `error`/`validationError` diagnostics.
  - Events occur before the terminal `status` event and `[DONE]` for the same run.
  - Polling fallback can retrieve the durable event through the existing run-event backlog.
  - Event payloads are scrubbed by `RunEventWriter`; diagnostics must not include raw prose, file contents, secrets, URLs, or provider payloads.
- **Input → Output:** validation result → durable + live structured-output machine event.

### RF-007: Documentation

- **Description:** Document the machine contract in English and pt-BR.
- **Rules:**
  - Document request fields, modes, event shapes, strict retry semantics, schema subset/limits, and the fact that provider-native negotiation is intentionally still local-fallback in this slice.
  - Do not claim provider-native structured output, exact provider capability detection, ACP support, UI schema editing, or remote execution.

## 5. API Contract

### Enqueue request additions

```json
{
  "content": "Summarize the patch",
  "model": "openai/gpt-5",
  "outputSchema": {
    "type": "object",
    "properties": {
      "summary": { "type": "string" },
      "filesChanged": { "type": "array", "items": { "type": "string" } }
    },
    "required": ["summary"],
    "additionalProperties": false
  },
  "schemaMode": "strict"
}
```

Fail-fast validation error:

```json
{
  "detail": "output_schema_invalid",
  "error_code": "output_schema_invalid"
}
```

### Valid terminal-adjacent event

```json
{
  "type": "structured_output",
  "runId": "run-01J...",
  "valid": true,
  "schemaMode": "strict",
  "providerMode": "local_fallback",
  "corrected": false,
  "output": {
    "summary": "Parser implemented and tested.",
    "filesChanged": ["src/Parser.cs", "tests/ParserTests.cs"]
  }
}
```

### Invalid terminal-adjacent event

```json
{
  "type": "structured_output_error",
  "runId": "run-01J...",
  "valid": false,
  "schemaMode": "strict",
  "providerMode": "local_fallback",
  "corrected": true,
  "error": "structured_output_validation_failed",
  "validationError": "$.summary: tipo 'number' não corresponde ao schema"
}
```

## 6. Acceptance Criteria

- [x] **Given** no `outputSchema` **when** a run executes **then** request shape, provider payload, completion behavior, and events remain compatible with the existing path.
- [x] **Given** malformed/oversized/remote-ref schema input **when** enqueueing **then** the API returns 400 with `output_schema_invalid` and does not persist a user message or create a run.
- [x] **Given** a valid schema **when** the provider returns valid final JSON **then** the run completes and emits durable/live `structured_output` before terminal status/done.
- [x] **Given** strict mode and invalid first JSON **when** validation runs **then** exactly one non-tool corrective provider completion occurs; valid correction becomes final content and emits `structured_output` with `corrected=true`.
- [x] **Given** strict mode and invalid first+correction JSON **when** validation finishes **then** the run still completes and emits `structured_output_error`; invalid data is not emitted as parsed output.
- [x] **Given** permissive mode and invalid JSON **when** validation finishes **then** no corrective provider completion occurs, prose remains best effort, and `structured_output_error` carries diagnostics.
- [x] **Given** a strict correction pass **when** it executes **then** no tools are announced or executed and no tool side effect is repeated.
- [x] **Given** polling fallback after completion **when** events are queried **then** the structured-output event is present in the durable backlog before the terminal run-state transition.
- [x] **Given** sensitive strings in prompt/output **when** diagnostics/events are inspected **then** validation errors and metadata do not copy prompt text, tool arguments/results, secrets, URLs, or provider payloads; only intentional valid structured output appears in `structured_output`.

## 7. Task Plan

- [x] **T1 — Contract/helper:** extend enqueue contract and schema validation helper with size/depth/input-shape tests.
- [x] **T2 — Endpoint:** attach validated contract to run metadata and fail fast before side effects.
- [x] **T3 — Executor prompt/validation:** inject hidden prompt contract and validate final content.
- [x] **T4 — Strict correction/events:** implement one non-tool correction pass plus durable/live terminal-adjacent events.
- [x] **T5 — Integration/regression:** fake-provider tests for valid, strict corrected, strict persistent failure, permissive invalid, no-schema compatibility, polling backlog, and no sensitive diagnostics.
- [x] **T6 — Docs/validation:** bilingual docs; build, focused and regression tests, guards.
- [x] **T7 — PR/bookkeeping:** open green PR; after post-merge main validation, archive this SPEC in a separate bookkeeping PR.

**Validation:** unit tests for schema edge cases; integration tests with fake provider; Release build; focused plus relevant regression suites; docs/spec guards.

## 8. Organization Guardrails

- Never commit directly to `main`; use a dedicated branch/PR.
- Do not modify workflows or commit secrets.
- Do not add dependencies for JSON Schema validation; keep the audited bounded subset.
- Do not execute schema content or fetch external references.
- Do not re-run tools during structured-output correction.
- Do not announce provider-native support that does not exist yet.
- Keep interactive no-schema behavior unchanged.

## 9. Definition of Done

- [x] Requirements implemented.
- [x] Acceptance criteria covered by tests.
- [x] Edge cases treated.
- [x] Build/tests local green.
- [x] Bilingual documentation updated and parity guard green.
- [x] Guardrails respected.
- [x] PR merged only when CI/Qodana/review are green.
- [x] Post-merge `main` validated before archival bookkeeping.


## Delivered

Implemented in PR [#1095](https://github.com/afonsoft/OpenWebUiCode/pull/1095), squash-merged as `e93b04c4` (`feat: add run structured output contract`). The final implementation head was `8e647279` after the pre-merge Qodana cleanup commit.

Local validation on the final head: Release `--no-incremental` build clean with 0 warnings/0 errors; focused/regression NUnit validation 122/122 green; SPEC/docs/diff guards green. The full suite/coverage was intentionally left to CI.

The PR initially reported 4 new Qodana findings; they were fixed before merge in `8e647279`. Final PR validation completed with 26 checks passing, 0 failing, and 2 skipped, including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, Qodana, CodeQL, SonarQube, secret scan, client validation, Docker build, visual smoke, axe-core and real-provider chat E2E.

Authoritative post-merge validation of integrated `main` commit `e93b04c4563b07515197f9db43be95ed8cab8473` completed with 26 checks passing, 0 failing, and only the expected `PR test policy` skipped, including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, `Coverage Baseline Ratchet`, Qodana, CodeQL, Trivy, SonarQube, secret scan, client validation, visual smoke, axe-core and real-provider chat E2E. Independent Devin Review/child review remained unavailable because prior attempts in this organization returned HTTP 402 trial/quota exhaustion; this is recorded as an availability limitation, not as a review pass.

## Open Questions / Pending Ambiguity

- Provider-native structured-output serialization is intentionally deferred to the provider-capability-profile slice; this SPEC records `providerMode=local_fallback` explicitly instead of guessing support.

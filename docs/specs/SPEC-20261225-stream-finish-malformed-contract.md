# SPEC — stream-finish-malformed-contract

## 0. Metadata

| Campo | Valor |
| --- | --- |
| Feature | `stream-finish-malformed-contract` |
| Type | `Feature` |
| Stack | `.NET 10 / ASP.NET Core / NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798398000-stream-parser-contract` |
| Ticket | `spec-03-agent-loop-and-orchestrator` RF-002/RF-005; `spec-05-phased-delivery-plan` Phase 1 deliverable 6 |
| Status | `Done` |

## 1. User Story

As a maintainer of the agent loop, I want provider finish reasons and malformed tool-call parse states normalized behind one internal contract, so that loop decisions do not depend on provider-specific raw strings and malformed-call recovery has a deterministic, auditable classification seam.

Problem context: providers currently surface raw finish values (`finish_reason`, `stop_reason`, `done_reason`, Google `finishReason`/`status`) through `ProviderCompletion.FinishReason`. Output-continuation decisions recognize length stops through a helper that knows several raw provider spellings, while malformed tool-call handling is spread across stream finalization, deterministic repair, stream intervention and schema validation. This slice is only the Phase 1 normalized parser seam: classify finish/malformed state centrally without rewriting the streaming parser or changing recovery behavior.

## 2. Scope

**In scope:**

- Add an internal provider-stream classification contract for canonical finish kinds and tool-call parse kinds.
- Preserve raw provider finish strings while exposing normalized finish classification on `ProviderCompletion`.
- Classify tool-call parse state from safe structural facts only: valid, invalid JSON, output-truncated, or missing name.
- Consume the normalized length classification in the existing output-continuation/output-truncation decisions instead of duplicating provider string matching.
- Add focused unit/regression tests proving provider spelling normalization, malformed classification, unknown-value safety and no leakage of arguments/content.
- Document the internal seam bilingually in the operational harness docs.

**Out of scope:**

- Full `AgentStreamEvent` extraction or provider streaming parser rewrite.
- Changing tool-call repair, rewrite, schema-validation, dispatch, approval, continuation count, execution or user-visible recovery behavior.
- Synthesizing corrective observations for calls dropped before the pipeline (including missing-name fragments) or otherwise changing missing-name behavior in this slice.
- Provider protocol expansion, UI/ACP changes, migrations, workflows, dependencies, environment variables, sandbox/outposts/remote execution.
- Copying arguments, content, prompts, commands, URLs, file contents, diagnostics or secrets into classification metadata/telemetry.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Application` — small internal contract types/enums shared by Infrastructure and API.
- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs` — `ProviderCompletion`/`ProviderToolCall` expose additive normalized classification without changing constructor call sites.
- `src/OpenWebUI.Infrastructure/Services/ProviderRetryPolicy.cs` — length detection delegates to the normalized contract.
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs` — length-continuation and output-truncation decisions consume normalized finish classification; malformed parse classification remains compatible with existing repair/gate behavior.
- `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs` and/or a narrow new test file — provider vocabulary and malformed classification coverage.
- `docs/pt/ADE-HARNESS.md` and `docs/en/ADE-HARNESS.md` — bilingual contract documentation.

**Files to read before implementing:**

- `docs/sdd/specs/spec-03-agent-loop-and-orchestrator.md` RF-002/RF-005
- `docs/sdd/specs/spec-05-phased-delivery-plan.md` Phase 1 deliverable 6
- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs`
- `src/OpenWebUI.Infrastructure/Services/ProviderRetryPolicy.cs`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolArgRepair.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolArgumentSchemaGate.cs`
- `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs`
- archived output continuation/truncated tool-call SPECs in `docs/specs/`

**Files to create or modify:**

```text
.specs/SPEC-20261225-stream-finish-malformed-contract.md
src/OpenWebUI.Application/Contracts/AgentStreamContracts.cs
src/OpenWebUI.Infrastructure/Services/ProviderService.cs
src/OpenWebUI.Infrastructure/Services/ProviderRetryPolicy.cs
src/OpenWebUI.Api/Completions/ChatPipeline.cs
tests/OpenWebUI.Api.Tests/StreamParserContractTests.cs
tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs (only if existing fixture coverage needs a narrow update)
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001 — Canonical finish classification

- **Description:** normalize provider finish values into one additive internal classification while preserving raw provider evidence.
- **Rules:**
  - Canonical kinds are bounded: `none`, `stop`, `length`, `tool_calls`, `content_filter`, `cancelled`, `error`, `unknown`.
  - Preserve the exact raw provider value separately; normalization never overwrites it.
  - Documented mappings cover the providers already implemented: OpenAI-style `stop`/`length`/`tool_calls`/`content_filter`, Anthropic `end_turn`/`max_tokens`/`stop_sequence`/`tool_use`, Ollama `stop`/`length`, Google `STOP`/`MAX_TOKENS`/`SAFETY`/`RECITATION`, and Google Interactions `completed`/`requires_action` terminal statuses.
  - Unknown, absent or provider-specific unmapped values must classify as `unknown`/`none` and must never trigger length continuation.
  - Matching is exact and deterministic for documented provider tokens; do not treat arbitrary substrings as length stops.
- **Input → Output:** raw provider finish string → canonical finish kind plus preserved raw value.

### RF-002 — Malformed tool-call parse classification

- **Description:** expose a safe structural parse classification for provider tool calls before/downstream of repair.
- **Rules:**
  - Canonical parse kinds are bounded: `valid`, `invalid_json`, `output_truncated`, `missing_name`.
  - Output truncation dominates invalid JSON because output-truncated arguments are not semantically complete even if they can be structurally closed.
  - Empty/whitespace arguments follow the existing `{}` compatibility behavior and are not invalid solely because they are empty.
  - Missing-name fragments are classifiable, but this slice does not require preserving fragments currently filtered by adapters.
  - Classification uses only structural facts and safe enums; it never includes raw arguments or content.
- **Input → Output:** provider tool-call name/arguments/truncation flag → safe parse kind.

### RF-003 — Consumption seam without behavior regression

- **Description:** existing loop decisions use the normalized seam where they currently match provider length strings.
- **Rules:**
  - Output continuation after length stop and output-truncated tool-call marking consume the canonical length kind.
  - Existing compatibility for already recognized raw spellings remains unchanged.
  - Repair, stream intervention, schema validation, dispatch ordering, approval, continuation caps and model-facing text remain unchanged.
  - Unknown finish values do not acquire continuation behavior.
- **Input → Output:** provider completion → same loop behavior through normalized decision inputs.

### RF-004 — Documentation

- **Description:** document the internal normalized seam bilingually.
- **Rules:** pt-BR/en-US docs state canonical vocabularies, raw-value preservation, exact/unknown behavior, structural-only malformed classification and explicit non-goals.

## 5. API Contract

No public HTTP/API contract changes. Internal shape example:

```csharp
ProviderCompletion {
    FinishReason = "max_tokens",       // raw provider evidence, preserved
    FinishKind = ProviderFinishKind.Length,
    ToolCalls = [
        ProviderToolCall {
            ParseKind = ToolCallParseKind.OutputTruncated
        }
    ]
}
```

The example is illustrative; implementation may use computed additive properties rather than changing constructor signatures.

## 6. Acceptance Criteria

- [x] **Given** documented OpenAI/Anthropic/Ollama/Google finish spellings **when** normalized **then** each maps to its canonical kind and the raw spelling remains available.
- [x] **Given** an unknown provider finish token **when** normalized **then** the kind is `unknown` and no length continuation is triggered.
- [x] **Given** absent finish evidence **when** normalized **then** the kind is `none` and no length continuation is triggered.
- [x] **Given** valid tool-call arguments **when** classified **then** the parse kind is `valid`.
- [x] **Given** syntactically invalid non-truncated arguments **when** classified **then** the parse kind is `invalid_json` and existing repair behavior remains available.
- [x] **Given** output-truncated invalid arguments **when** classified **then** the parse kind is `output_truncated` and structural repair does not make them executable as complete content.
- [x] **Given** existing continuation, stream-correction, schema-validation and provider regressions **when** the focused suite runs **then** behavior remains unchanged.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| empty arguments | `""`/whitespace | existing `{}` compatibility; not malformed solely for emptiness |
| output-truncated but syntactically valid partial JSON | truncation flag true | `output_truncated`, never downgraded to valid |
| missing tool name | empty/null name | `missing_name` classification exists, but adapter dropping behavior is unchanged in this slice |
| arbitrary token containing `length` as substring | e.g. `not_length_reason` | `unknown`; no continuation |
| raw provider field absent | null | `none`; no continuation |

## 7. Task Plan

- [x] **T1 — Red tests:** add failing normalization/classification tests for finish vocabularies, unknown safety, malformed parse precedence and no raw-argument leakage.
- [x] **T2 — Contract:** add internal contract types and additive computed classification on completion/tool-call shapes.
- [x] **T3 — Consumption:** route existing length decisions through normalized classification without behavior changes.
- [x] **T4 — Documentation:** update pt-BR/en-US operational docs.
- [x] **T5 — Validation/PR:** Release `--no-incremental` build, focused/regression tests, guards, QA review, PR, CI/Qodana/review, green merge, post-merge validation and archival.

**7.1 Validation strategy:**

- Narrow NUnit tests for every canonical mapping and malformed parse precedence.
- Existing provider/stream continuation regressions (`ProviderServiceTests`, output continuation, truncated tool-call recovery, stream correction, schema validation) remain green.
- Release `--no-incremental` build green.
- `check-spec-status`, `check-docs-parity`, client guards and `git diff --check` green.
- No migrations, workflows, dependencies, environment variables or UI changes.

## 8. Organization Guardrails

- Never commit directly to `main`; use branch + PR.
- Do not modify `.github/workflows/`.
- Do not commit secrets, `.env` or SQLite databases.
- Comments and test names in pt-BR; code/commits in English; operational documentation in pt-BR/en-US.
- No suppressions, NOSONAR, pragmas or `ExcludeFromCodeCoverage`.
- Do not expand scope to a full stream parser rewrite, full `AgentStreamEvent` model, missing-name corrective synthesis, provider protocol changes, public endpoints, UI/ACP behavior, migrations, sandbox/outposts/remote execution or workflow changes.
- Do not copy arguments, content, prompts, commands, URLs, file contents, diagnostics or secrets into classification metadata/telemetry.

## 9. Definition of Done

- [x] RF-001 through RF-004 implemented.
- [x] Acceptance criteria covered by passing tests.
- [x] Edge cases handled or explicitly documented.
- [x] Release `--no-incremental` build and focused/regression tests green.
- [x] `check-spec-status` and `check-docs-parity` green.
- [x] No provider-facing behavior, recovery behavior, UI, workflow, env var or migration change outside scope.
- [x] Classification metadata/telemetry contains no arguments, content, prompts, commands, URLs, file contents, diagnostics or secrets.
- [x] PR merged only when green; post-merge main validated before archival.

**Next action after DoD is complete:** reassess remaining Phase 1/2 architectural seams and select the next executable slice.

## Delivered

Implemented in PR [#1086](https://github.com/afonsoft/OpenWebUiCode/pull/1086), squash-merged as `7fe119b8` (`feat: normalize stream finish and malformed call contract`). The implementation head was `f49496f5`; a later two-assertion test-only branch commit for additional `cancelled/error` branch coverage was pushed after the external merge and is not part of the delivered squash commit.

Local validation before PR: Release `--no-incremental` build clean with 0 warnings/0 errors; focused provider/stream/agent-loop regression 296/296 green; initial contract tests green after the TDD red compile failure; SPEC/docs/client guards green. The full suite was intentionally left to CI.

The PR was merged externally before the final NUnit/coverage gate completed, so archival was held for integrated post-merge validation. Authoritative post-merge validation of `7fe119b8` completed with 26 checks passing, 0 failing, and only the expected `PR test policy` skipped, including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, `Coverage Baseline Ratchet`, Qodana, CodeQL, Trivy, SonarQube, client validation, visual smoke, axe-core and real-provider chat E2E. Independent Devin Review/child review was unavailable because prior attempts in this organization returned HTTP 402 trial/quota exhaustion; this is recorded as an availability limitation, not as a review pass.

## ## Open Questions / Pending Ambiguity

- None for this slice.

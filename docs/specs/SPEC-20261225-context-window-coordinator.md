# SPEC-20261225-context-window-coordinator

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `context-window-coordinator` |
| Type | `Feature / Infra` |
| Stack | `.NET 10 / ASP.NET Core / NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798183490-context-window-coordinator` |
| Ticket | TBD — blueprint `docs/sdd/specs/spec-05-phased-delivery-plan.md` issue #13 |
| Status | `Done` |

## 1. User Story

**As an** OpenWebUiCode agent-platform maintainer
**I want** compaction thresholds derived from a central, deterministic context-window plan
**So that** history compaction accounts for model window, system prompt, tool schemas, media pressure, output reserve, safety margin, and model fallback instead of treating the compaction threshold as independent.

**Problem context:**

The current three-tier compaction pipeline is strong, but its token threshold is mostly independent (`compaction:threshold_tokens`, default 224k, clamped 32k–256k). It does not subtract system prompt, tool schemas, output reserve, media pressure, or safety margin from the model window. `<context_usage>` reports that same independent threshold. `extend_context` can skip one emergency compaction without an explicit hard-window guard. Fallback chains resolve a new active model, but the budget seam is not centralized.

Blueprint `spec-02` RF-005/RF-006/RF-009 requires a context-window coordinator. This slice implements the first safe integration: deterministic estimates and numeric telemetry only, preserving the existing compaction summarizer, spawn/apply/hard-wait behavior, prompt content, and provider serialization.

## 2. Scope

**In scope:**

- Internal pure context-window plan contract and deterministic calculator.
- Resolution of per-model hard context windows from additive configuration keys, with conservative fallback for unknown models.
- Effective history budget calculation:
  `model window − system prompt estimate − tool schema estimate − media estimate − output reserve − safety margin`.
- Integration of that effective budget into existing compaction spawn, hard-wait, synchronous compaction, and `<context_usage>` calculation as a **lowering cap** on the legacy configured threshold.
- Numeric pressure telemetry in existing compaction run events: effective budget, model window, reserve estimates, and machine-readable causes.
- Active-model correction for `<context_usage>` during fallback: use the effective active model, not a composite chain/fusion/adaptive model reference.
- Hard-window guard for `extend_context`: an emergency skip cannot be consumed when the estimated history already reaches the hard in-window allowance; the granted event records safe numeric cap metadata.
- Attachment/media pressure remains able to trigger the existing compaction path and is represented in numeric pressure telemetry.
- Regression/unit/integration tests and bilingual documentation.

**Out of scope:**

- Exact provider-specific tokenization, image-token pricing, tokenizer dependencies, or provider API changes.
- Rewriting the compaction summarizer, changing the three-tier spawn/apply/hard-wait architecture, or introducing an alternate cutoff algorithm.
- Prompt-budget enforcement or changing which system-prompt sections are included.
- Public diagnostic endpoints/artifacts/UI, OpenTelemetry, migrations, workflows, dependencies, or environment variables.
- Structured output, provider capability profiles, OmniRoute cache mode, or reasoning baseline.
- Sandbox/outposts/remote execution.
- Copying prompt text, user text, tool schemas/arguments/results, file contents, URLs, secrets, provider payloads, or binary media into telemetry.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/Context/` — new internal coordinator contracts/calculator.
- `src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs` — threshold integration, media/attachment pressure, `<context_usage>`.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — measurement handoff, active-model usage, compaction pressure events, `extend_context` guard.
- `tests/OpenWebUI.Api.Tests/` — pure planner tests, compaction integration tests, executor regression tests.
- `docs/en/AGENT-FEATURES.md` and `docs/pt/RECURSOS-AGENTE.md` — bilingual operator documentation.

**Files to read before implementing:**

- `docs/sdd/specs/spec-02-prompt-and-context-engine.md` RF-005/RF-006/RF-009
- `docs/sdd/specs/spec-05-phased-delivery-plan.md` item #13
- `src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs`
- `src/OpenWebUI.Infrastructure/Context/ExtendContextBudget.cs`
- `src/OpenWebUI.Infrastructure/Services/ContextTokens.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `tests/OpenWebUI.Api.Tests/ContextCompactionV2Tests.cs`
- `tests/OpenWebUI.Api.Tests/ContextTokenThresholdTests.cs`
- `tests/OpenWebUI.Api.Tests/ContextUsageReportTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261225-context-window-coordinator.md
src/OpenWebUI.Infrastructure/Context/ContextWindowCoordinator.cs
src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
tests/OpenWebUI.Api.Tests/ContextWindowCoordinatorTests.cs
tests/OpenWebUI.Api.Tests/ContextCompactionV2Tests.cs
tests/OpenWebUI.Api.Tests/ContextTokenThresholdTests.cs
tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

## 4. Requirements

### RF-001: Model hard-window resolution

- **Description:** Resolve the hard context window for the active model deterministically.
- **Rules:**
  - Exact key `context_window:{model}:tokens` wins when it parses to a positive integer.
  - Otherwise `context_window:default_tokens` applies; when absent/invalid, use conservative default `128_000` tokens.
  - Clamp the resolved window to `32_000..1_000_000` tokens.
  - The plan records `modelWindowKnown=false` when the conservative fallback/default path was used because no exact model key existed.
  - Existing `compaction:{model}:threshold_tokens` / global threshold behavior remains an upper-bound compatibility input; the coordinator may lower it, never raise it.
- **Input → Output:** active model id + config → numeric hard-window metadata.

### RF-002: Pure deterministic context-window plan

- **Description:** Calculate an effective history budget from numeric estimates only.
- **Rules:**
  - Formula: `contextWindowTokens − systemPromptTokens − toolSchemaTokens − mediaTokens − outputReserveTokens − safetyMarginTokens`.
  - Safety margin defaults to 8% of the context window and is clamped to 0–25%; invalid config falls back to 8%.
  - Output reserve defaults to 4_096 tokens; an explicit valid request `max_tokens` overrides it, clamped to 512–64_000.
  - Missing system/tool/media measurements use compatibility reserves: system 8_192, tool schema 4_096, media 0.
  - Effective history budget is clamped to at least 1_024 and never above the model context window.
  - Same inputs produce byte-identical structural output; negative measurements are rejected or normalized to zero deterministically before calculation.
  - All token values are estimates using the existing `chars_div_4_ceiling` convention unless explicitly supplied by the caller.
- **Input → Output:** hard window + numeric measurement → `ContextWindowPlan` with effective budget and reserve breakdown.

### RF-003: Safe measurement contract

- **Description:** Define an internal measurement object that callers can pass into compaction decisions.
- **Rules:**
  - Optional numeric fields: system prompt estimate, tool schema estimate, media estimate, output reserve.
  - No content, prompt text, tool schemas, arguments/results, file contents, URLs, secrets, provider payloads, or binary media.
  - Media estimate derived inside compaction from attachment bytes uses the documented deterministic approximation `ceil(bytes / 3)` (base64 chars/4) and remains an estimate.
  - The executor may use the latest prompt-composition diagnostics and announced tool-schema serialized character counts when available; before enrichment/tool loading, compatibility reserves apply.
- **Input → Output:** composition/tool/media numeric measurements → safe measurement object.

### RF-004: Compaction integration without duplication

- **Description:** Pass effective budgets into existing compaction paths while preserving the current compaction implementation.
- **Rules:**
  - `ContextCompactionService` accepts an optional coordinator. When absent (manual/test construction), legacy threshold behavior remains unchanged.
  - When present, spawn, hard-wait, synchronous compaction, overflow compaction, and `<context_usage>` use `min(legacy threshold, plan.EffectiveHistoryBudgetTokens)` as the effective token threshold.
  - Spawn ratio still applies to the effective threshold; hard remains above spawn by the existing invariant.
  - The existing summarizer, summary persistence, skill rehydration, pending application, hard wait, and progressive tail-scale behavior remain intact.
  - Model-specific compaction overrides remain supported and are never raised by the coordinator.
  - A change in active model recalculates the plan on the next compaction/context usage decision.
- **Input → Output:** history + active model + measurement → existing compaction scheduler using effective thresholds.

### RF-005: Pressure telemetry

- **Description:** Emit additive numeric/machine-readable pressure metadata with compaction decisions.
- **Rules:**
  - Existing `compaction_spawned` note keeps `trigger` (`tokens`/`attachments`) for compatibility.
  - The event additionally includes `effectiveHistoryBudgetTokens`, `contextWindowTokens`, `systemPromptTokens`, `toolSchemaTokens`, `mediaTokens`, `outputReserveTokens`, `safetyMarginTokens`, `modelWindowKnown`, and `pressureCauses`.
  - `pressureCauses` is deterministic and may contain `history`, `system_prompt`, `tool_schema`, `media`, and `attachments`.
  - `history` appears when token/char pressure crosses the effective spawn threshold; `attachments` appears when the attachment-byte trigger fires; reserve categories appear when their measured estimate exceeds the compatibility reserve used for missing measurements.
  - No content or secrets are included.
- **Input → Output:** plan + trigger evaluation → safe numeric compaction telemetry.

### RF-006: `<context_usage>` and active fallback model

- **Description:** Report effective budget in the ephemeral `<context_usage>` note and use the active fallback model.
- **Rules:**
  - The displayed limit is the effective history budget after coordinator adjustment, not the independent legacy threshold.
  - The note remains ephemeral/system-only and hidden from user-facing output as today.
  - The run executor passes the effective active model (`effective.Model`) rather than the original composite run model (`chain:`, `fusion:`, `adaptive:` or combo indirection).
  - When fallback changes the active model, the next provider call recomputes the note/budget for that model.
- **Input → Output:** current window + active model + measurement → ephemeral effective-budget usage note.

### RF-007: `extend_context` hard-window guard

- **Description:** Cap the existing emergency compaction skip by the model hard window.
- **Rules:**
  - `extend_context` keeps its current meaning: one granted request may skip one emergency compaction.
  - Before consuming the grant, the executor evaluates the hard history allowance for the active model: `contextWindowTokens − systemPromptTokens − toolSchemaTokens − mediaTokens − outputReserveTokens`. Unlike the effective history budget, this hard allowance does not subtract the safety margin, so an explicit emergency extension may consume the safety band but must not exceed the estimated model window.
  - If the current estimated history tokens already meet/exceed that hard allowance, the grant is not consumed and normal compaction proceeds.
  - A granted/consumed extension emits safe numeric metadata (`contextWindowTokens`, `outputReserveTokens`, `safetyMarginTokens`, `effectiveHistoryBudgetTokens`, `allowanceTokens`); no content.
  - This guard never raises the provider/model hard window.
- **Input → Output:** extension grant + active model + current estimate → allowed skip or normal compaction.

### RF-008: Documentation

- **Description:** Document the coordinator in English and pt-BR.
- **Rules:**
  - Document that token figures are deterministic estimates, not provider-exact tokenization.
  - Document config keys, fallback behavior, reserves, pressure causes, and the fact that compaction behavior is now budget-aware.
  - Do not claim exact provider windows for unknown models, exact image pricing, enforcement, public UI/artifacts, or provider capability profiles.

## 5. API Contract (if applicable)

No public API is added. Internal additive configuration keys:

- `context_window:{model}:tokens` — exact active-model hard window override.
- `context_window:default_tokens` — default hard window, falling back to `128_000`.
- `context_window:safety_margin_percent` — optional integer percent, default 8, clamped 0–25.

Existing compaction configuration keys remain valid. No migration is required.

## 6. Acceptance Criteria

- [x] **Given** exact per-model and default window keys **when** plans are resolved **then** the exact model key wins and unknown models use the conservative default with `modelWindowKnown=false`.
- [x] **Given** identical window/measurement inputs **when** the planner runs repeatedly **then** effective budget and reserve breakdown are identical.
- [x] **Given** a large system/tool/media measurement **when** the plan is applied to compaction **then** the effective token threshold is lower than the legacy threshold and never raised above it.
- [x] **Given** a smaller fallback model **when** the next compaction/context usage decision runs **then** the plan is recalculated for that active model before the provider call continues.
- [x] **Given** a composite chain/fusion/adaptive run model **when** `<context_usage>` is injected **then** threshold resolution uses the effective active model rather than the composite reference.
- [x] **Given** large image/file attachments **when** pressure is evaluated **then** media/attachment pressure is represented in numeric telemetry and can trigger the existing compaction path.
- [x] **Given** token pressure caused mostly by reserve growth **when** spawn telemetry is emitted **then** pressure causes identify the applicable reserve category without copying content.
- [x] **Given** an `extend_context` grant near the hard model window **when** emergency compaction is considered **then** the grant is not consumed beyond the hard in-window allowance (after system/tool/media/output reserves) and normal compaction proceeds.
- [x] **Given** a coordinator absent from a manually constructed compaction service **when** legacy tests run **then** legacy threshold behavior remains compatible.
- [x] **Given** sensitive text in history/prompt/tools **when** pressure telemetry is serialized **then** only numeric/machine metadata appears, never content.
- [x] **Given** documentation in `docs/en` and `docs/pt` **when** docs guards run **then** bilingual parity and SPEC bookkeeping checks pass.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Invalid per-model window | non-numeric/zero/negative | fallback path, never crash |
| Huge reserves | reserves exceed window | effective budget clamped to minimum 1_024, never negative |
| Negative measurement | caller passes negative estimate | normalized to zero or rejected deterministically before planning |
| No attachments | media measurement absent | media estimate zero; attachment trigger absent |
| Attachment metadata missing | file id without db row | existing fallback byte estimate remains best-effort |
| Last-step toolless round | tools null | tool schema measurement zero for that round's note where measurable |
| Unknown model | no exact key | conservative default and machine-visible `modelWindowKnown=false` |

## 7. Task Plan (agent execution)

- [x] **T1 — Red contract tests:** add failing pure planner tests for window resolution, formula, clamps, unknown models, determinism, output reserve, and invalid inputs.
- [x] **T2 — Planner/contracts:** implement the internal measurement/plan/coordinator until pure tests are green.
- [x] **T3 — Compaction integration red→green:** add failing tests for effective-threshold lowering, legacy compatibility without coordinator, attachment/media pressure causes, and `<context_usage>` effective limit; implement integration.
- [x] **T4 — Executor wiring red→green:** add failing tests for active fallback model usage, measurement handoff, spawn pressure telemetry, and `extend_context` hard-window guard; implement wiring.
- [x] **T5 — Docs/validation/PR:** update bilingual docs; run focused tests, regression tests, Release build, guards, QA/review; open PR and merge only when green; validate post-merge main before archival.

**7.1 Validation strategy by type/stack**

- .NET unit tests for pure planner calculation and config fallback.
- Compaction service tests for effective thresholds/spawn/hard-wait/usage note behavior.
- Executor integration tests for fallback/active model, pressure events, and extension guard.
- `dotnet build OpenWebUI.slnx -c Release --no-incremental` clean.
- Focused suites plus relevant compaction/agent-loop regression suites green.
- `python3 tools/check-spec-status.py`, `check-docs-parity.py`, client drift guards when applicable, and `git diff --check` green.
- Coverage/critical gates left to CI when the full suite is impractical locally; post-merge main must be validated before archival.

## 8. Organization Guardrails (mandatory when provided)

- **Branches:** never commit directly to `main`; use the implementation branch in section 0 and a PR.
- **Workflows:** do not modify `.github/workflows/`.
- **Security:** do not log/persist prompt content, user text, tool schemas/arguments/results, file contents, URLs, secrets, provider payloads, or binary media in diagnostics/events.
- **Scope:** do not implement enforcement, exact provider tokenization, structured output, provider capability profiles, artifact UI, migrations, or remote execution in this slice.
- **Architecture:** additive internal planning/compaction integration only; Application/Domain dependency directions remain unchanged.
- **Tests:** implement red→green where practical; every acceptance criterion maps to a test or documented validation.

## 9. Definition of Done

- [x] All requirements (section 4) implemented.
- [x] All acceptance criteria (section 6) covered by passing tests or equivalent validation evidence.
- [x] Edge cases handled.
- [x] Build, focused tests, regression tests, and applicable guards pass locally.
- [x] Guardrails in section 8 respected.
- [x] Logs/events/metadata contain no prompt content, user text, tool schemas/arguments/results, file contents, URLs, secrets, provider payloads, or binary media.
- [x] PR merged only when green; post-merge main validated before archival.

## Delivered

Implemented in PR [#1093](https://github.com/afonsoft/OpenWebUiCode/pull/1093), squash-merged as `2b7163ac` (`feat: coordinate context window budgets`). The final implementation head was `57e47336` after the pre-merge Qodana cleanup commit.

Local validation on the final head: Release `--no-incremental` build clean with 0 warnings/0 errors; focused/regression NUnit validation 144/144 green; SPEC/docs/diff guards green. The full suite/coverage was intentionally left to CI.

The PR initially reported 29 new Qodana warnings in the changed files; they were fixed before merge in `57e47336`. Final PR validation completed with 26 checks passing, 0 failing, and 2 skipped (`Trivy Container Scan`, `Coverage Baseline Ratchet` in the PR context), including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, Qodana, CodeQL, SonarQube, secret scan, client validation, Docker build, visual smoke, axe-core and real-provider chat E2E.

Authoritative post-merge validation of integrated `main` commit `2b7163ac` completed with 26 checks passing, 0 failing, and only the expected `PR test policy` skipped, including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, `Coverage Baseline Ratchet`, Qodana, CodeQL, Trivy, SonarQube, secret scan, client validation, visual smoke, axe-core and real-provider chat E2E. Independent Devin Review/child review remained unavailable because prior attempts in this organization returned HTTP 402 trial/quota exhaustion; this is recorded as an availability limitation, not as a review pass.

## Open Questions / Pending Ambiguity

- Exact provider/model context-window catalog and provider capability profiles belong to the later capability-profile slice; this slice uses explicit config plus conservative fallback.
- Exact provider image-token pricing remains deferred; attachment/media pressure uses documented byte-derived estimates and the existing attachment trigger.
- Coordinating tool/history/media/output reserves with enforcement-time prompt eviction remains a later hardening slice.

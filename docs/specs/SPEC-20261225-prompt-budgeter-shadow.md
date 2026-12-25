# SPEC-20261225-prompt-budgeter-shadow

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `prompt-budgeter-shadow` |
| Type | `Feature / Refactor` |
| Stack | `.NET 10 / ASP.NET Core / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798173506-prompt-budgeter-shadow` |
| Ticket | TBD — blueprint `docs/sdd/specs/spec-05-phased-delivery-plan.md` issues #10/#11 |
| Status | `Done` |

## 1. User Story

**As an** OpenWebUiCode agent-platform maintainer
**I want** contributor budget metadata and a deterministic central prompt-budget allocator running in shadow mode
**So that** prompt pressure can be measured and future enforcement can be enabled without changing the prompt content in this first safe slice.

**Problem context:**

The chat pipeline already composes system prompts from ordered contributors and splits them into static/dynamic cache tiers. However, contributor identity is discarded after composition, each contributor applies isolated local caps, and there is no central deterministic allocation/eviction contract. Blueprint `spec-02` requires a central `PromptBudgeter`; the phased plan sequences contributor policy adapters and the deterministic budgeter before manifests, context-window coordination, structured output, and provider capability profiles.

This slice intentionally starts with a shadow-mode seam: it makes composition budget-aware and measurable without changing which sections enter the provider request.

## 2. Scope

**In scope:**

- Internal contributor budget metadata: stable contributor id, priority, trust level, cache tier, minimum/maximum characters, eviction policy, and mandatory flag.
- Explicit metadata mappings for safety/system, user/model instructions, active mode/task instructions, and context/memory/skills/orientation contributors where they are already distinguishable.
- A pure deterministic `PromptBudgeter` allocator over character budgets, with typed allocation decisions and content hashes only.
- Structural collection of contributor sections with metadata in `ChatPipeline` while preserving the exact current static/dynamic output ordering and content.
- Shadow evaluation of the collected sections against a fixed internal character budget; only aggregate structural counters are logged.
- Regression/unit tests proving determinism, fail-closed mandatory overflow, eviction/truncation policy behavior, no content leakage in budget metadata, and no change to the composed prompt in shadow mode.
- Bilingual user/operator documentation of the shadow seam and its non-enforcing behavior.

**Out of scope:**

- Enforcing allocation decisions in the provider prompt or changing any prompt content/order.
- Token counting/estimation, model context-window coordination, compaction threshold changes, media/history/tool-schema budgeting, or `extend_context` behavior.
- Persistent `prompt_manifest` artifacts/events, provider cache outcome telemetry, UI diagnostics, OpenTelemetry, or public APIs.
- Instruction-file trust consolidation, duplicate-content removal, semantic truncation/markup-aware repair, and cache-mode/provider-capability work.
- Migrations, workflow changes, dependencies, environment variables, sandbox/outposts/remote execution.
- Copying prompt content or sensitive section text into logs, manifests, exceptions, or metadata.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/SystemPrompt/ISystemPromptContributor.cs` — contributor abstraction and cache-tier metadata.
- `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudget*.cs` — new internal budget contracts/allocator.
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs` — contributor collection and static/dynamic composition.
- `src/OpenWebUI.Api/Completions/Contributors/*.cs` — explicit policy overrides for the important existing contributor classes.
- `tests/OpenWebUI.Api.Tests/` — pure allocator tests and pipeline regression tests.
- `docs/en/AGENT-FEATURES.md` and `docs/pt/RECURSOS-AGENTE.md` — bilingual operator-facing documentation.

**Files to read before implementing:**

- `CLAUDE.md` and `.claude/rules/global-rules.md`
- `docs/sdd/specs/spec-02-prompt-and-context-engine.md`
- `docs/sdd/specs/spec-05-phased-delivery-plan.md`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Infrastructure/SystemPrompt/ISystemPromptContributor.cs`
- `src/OpenWebUI.Api/Completions/Contributors/*.cs`
- `tests/OpenWebUI.Api.Tests/AgentPromptCacheTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261225-prompt-budgeter-shadow.md
src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgetContracts.cs
src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgeter.cs
src/OpenWebUI.Infrastructure/SystemPrompt/ISystemPromptContributor.cs
src/OpenWebUI.Api/Completions/ChatPipeline.cs
src/OpenWebUI.Api/Completions/Contributors/*.cs
tests/OpenWebUI.Api.Tests/PromptBudgeterTests.cs
tests/OpenWebUI.Api.Tests/AgentPromptCacheTests.cs
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

## 4. Requirements

### RF-001: Contributor budget metadata contract

- **Description:** Extend the internal contributor seam with deterministic budget metadata without breaking existing contributors.
- **Rules:**
  - Metadata includes stable contributor id, priority, trust level, cache tier, minimum characters, maximum characters, eviction policy, and mandatory flag.
  - Existing contributors keep working through explicit defaults; safety/system, user/model instructions, active mode contracts, and major context/memory/skills/orientation contributors receive explicit mappings rather than unsafe implicit assumptions.
  - `Order` remains the compatibility ordering input; metadata must not reorder the prompt in this shadow slice.
  - Metadata never carries section content, user text, secrets, file contents, URLs, or workspace data.
- **Input → Output:** registered contributors → deterministic budget-aware contributor descriptors.

### RF-002: Pure deterministic character-budget allocator

- **Description:** Introduce `PromptBudgeter` as the single internal allocator for system-prompt sections in shadow mode.
- **Rules:**
  - Input is a set of sections with metadata plus a positive character budget; output is a typed allocation result.
  - Ordering of allocation decisions is deterministic for identical inputs: priority, then contributor order, then contributor id, then section index.
  - Mandatory or `NeverEvict` sections are allocated first and cannot be omitted/truncated; if they exceed the budget the result is typed `MandatoryOverflow`, not silent dropping.
  - `OmitWholeSection` omits a section that cannot fit whole; `TruncateTail`/`TruncateMiddle` may allocate a bounded partial section only when the allocation is at least the contributor minimum; `DegradeToCatalogOnly` is represented as a typed degradation decision but no semantic fallback rewrite is implemented in this slice.
  - A section is never allocated above its declared maximum characters.
  - The same inputs must produce byte-identical decisions and hashes across repeated executions.
- **Input → Output:** sections + character budget → typed allocation result with per-section decisions.

### RF-003: Safe allocation manifest shape

- **Description:** Allocation output is structural metadata only.
- **Rules:**
  - Per section output may include contributor id, priority, trust, cache tier, decision, original characters, allocated characters, reason code, and lowercase SHA-256 hex hash of content.
  - It must not include section content, prompt text, user text, file content, command text, arguments, secrets, URLs, or provider payloads.
  - Hash is used only for equality/drift measurement; absence of content is mandatory even when the input contains sensitive text.
- **Input → Output:** section content + metadata → safe structural allocation metadata.

### RF-004: Shadow-mode pipeline integration without behavior change

- **Description:** `ChatPipeline` collects budget-aware sections and evaluates the allocator in shadow mode while preserving the existing prompt byte-for-byte.
- **Rules:**
  - Contributor identity/metadata is retained during collection, then the existing static/dynamic message construction uses the original section text in the existing order.
  - Shadow evaluation uses a fixed internal character budget for measurement only; it does not omit, truncate, reorder, or alter any section in this slice.
  - Logging, when enabled, contains only aggregate counts/characters/decision counts and never hashes a full prompt body into persistent storage beyond the existing ephemeral debug prefix hash behavior.
  - Contributor failures keep the existing tolerance behavior: the contributor is omitted with a warning and does not fail the request.
  - The no-contributor fallback still emits the default system prompt in the static tier.
- **Input → Output:** existing contributor output → unchanged composed system prompt plus shadow allocation result used only for local measurement/logging.

### RF-005: Documentation

- **Description:** Document the shadow budget seam in English and pt-BR.
- **Rules:**
  - State that this slice is non-enforcing and does not yet change prompt content.
  - Document metadata kinds, decision kinds, safety invariant, and no-content/no-secret rule.
  - Do not document it as a completed context-window coordinator, prompt manifest artifact, token estimator, or cache telemetry feature.

## 5. API Contract (if applicable)

No public API. No persisted artifact/event contract is introduced in this slice.

## 6. Acceptance Criteria

- [x] **Given** identical sections and budget **when** the allocator runs repeatedly **then** decision order, allocated characters, reasons, and hashes are identical.
- [x] **Given** mandatory sections whose combined size exceeds the budget **when** allocation runs **then** the result is typed `MandatoryOverflow` and no mandatory section is silently dropped.
- [x] **Given** optional sections over budget **when** policies are `OmitWholeSection`, `TruncateTail`, or `TruncateMiddle` **then** allocation obeys the declared policy, maximum, and minimum deterministically.
- [x] **Given** a section containing sensitive sentinel text **when** allocation output is serialized or inspected **then** the sentinel content is absent and only structural metadata/hash remains.
- [x] **Given** an over-budget shadow allocation **when** `ChatPipeline.EnrichRequestAsync` composes a prompt **then** the system messages still contain the original contributor sections in the pre-existing static/dynamic order.
- [x] **Given** contributors ordered across static and dynamic tiers **when** collection runs **then** current ordering/splitting regression tests remain green.
- [x] **Given** no contributors **when** enrichment runs **then** the default system prompt fallback remains in the static tier.
- [x] **Given** documentation in `docs/en` and `docs/pt` **when** docs guards run **then** bilingual parity and SPEC bookkeeping checks pass.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Empty section list | any positive budget | empty successful allocation result |
| Zero/negative budget | budget <= 0 | argument validation failure before allocation |
| Exact-budget optional section | remaining chars == section chars | included whole |
| Below-minimum truncation | available chars < MinChars | section omitted rather than partially included |
| Mandatory exact overflow | mandatory chars > budget | typed mandatory overflow |
| Duplicate contributor ids | same id/order/content | section index and deterministic ordering keep output stable |

## 7. Task Plan (agent execution)

- [x] **T1 — Contracts/tests red:** create budget metadata contracts and failing tests for allocator determinism, policies, overflow, validation, and no-content leakage.
- [x] **T2 — Pure allocator:** implement `PromptBudgeter` until contract tests are green.
- [x] **T3 — Contributor metadata:** extend `ISystemPromptContributor` with safe defaults and explicit mappings for key existing contributors.
- [x] **T4 — Shadow pipeline integration:** collect sections with metadata, evaluate shadow allocation, preserve exact composed prompt behavior, and add regression coverage.
- [x] **T5 — Docs/validation/PR:** update bilingual docs; run focused tests, regression tests, Release build, guards, QA/review; open PR and merge only when green; validate post-merge main before archival.

**7.1 Validation strategy by type/stack**

- .NET unit tests for budget allocation rules.
- Pipeline regression tests for static/dynamic ordering and shadow non-enforcement.
- `dotnet build OpenWebUI.slnx -c Release --no-incremental` clean.
- Focused test suites plus relevant prompt/cache regression suites green.
- `python3 tools/check-spec-status.py`, `check-docs-parity.py`, client drift guards when applicable, and `git diff --check` green.
- Coverage/critical gates left to CI when the full suite is impractical locally; post-merge main must be validated before archival.

## 8. Organization Guardrails (mandatory when provided)

- **Branches:** never commit directly to `main`; use the implementation branch in section 0 and a PR.
- **Workflows:** do not modify `.github/workflows/`.
- **Security:** do not log or persist prompt content, user text, secrets, tokens, file contents, command arguments, or provider payloads in budget metadata.
- **Scope:** do not implement enforcement, context-window coordination, provider capabilities, artifacts, UI, migrations, or remote execution in this slice.
- **Architecture:** Application/Domain dependency directions remain unchanged; prompt allocation is internal infrastructure/application-pipeline logic.
- **Tests:** implement red→green where practical; every acceptance criterion maps to a test or documented validation.

## 9. Definition of Done

- [x] All requirements (section 4) implemented.
- [x] All acceptance criteria (section 6) covered by passing tests or equivalent validation evidence.
- [x] Edge cases handled.
- [x] Build, focused tests, regression tests, and applicable guards pass locally.
- [x] Guardrails in section 8 respected.
- [x] Logs/metadata contain no prompt content, PII, tokens, secrets, file contents, URLs, command arguments, or provider payloads.
- [x] PR merged only when green; post-merge main validated before archival.

## Delivered

Implemented in PR [#1088](https://github.com/afonsoft/OpenWebUiCode/pull/1088), squash-merged as `d93b8b07` (`feat: add shadow prompt budget allocator`). The final implementation head was `ee563d5b`, including the pre-merge Qodana cleanup commit `6e8d43e8` and coverage-hardening commit `ee563d5b`.

Local validation before PR: Release `--no-incremental` build clean with 0 warnings/0 errors; focused prompt/cache regression 118/118 green; SPEC/docs/diff guards green. Follow-up validation after the Qodana cleanup and coverage hardening had 29/29 and 23/23 focused tests green respectively. The full suite/coverage was intentionally left to CI.

The first PR run found 16 new Qodana warnings, which were fixed before merge; the second run then missed the line-coverage baseline by 0.02 percentage points after tolerance, so additional tests were added for allocator edge branches and contributor metadata shape. Final PR validation completed with 26 checks passing, 0 failing, and 2 skipped (`Trivy Container Scan`, `Coverage Baseline Ratchet` in the PR context), including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, Qodana, CodeQL, SonarQube, client validation, Docker build, visual smoke, axe-core and real-provider chat E2E.

Authoritative post-merge validation of integrated `main` commit `d93b8b07` completed with 26 checks passing, 0 failing, and only the expected `PR test policy` skipped, including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, `Coverage Baseline Ratchet`, Qodana, CodeQL, Trivy, SonarQube, client validation, visual smoke, axe-core and real-provider chat E2E. Independent Devin Review/child review remained unavailable because prior attempts in this organization returned HTTP 402 trial/quota exhaustion; this is recorded as an availability limitation, not as a review pass.

## Open Questions / Pending Ambiguity

- The fixed shadow measurement budget is an internal implementation constant in this slice; model-aware budgets arrive with the future context-window coordinator.
- `DegradeToCatalogOnly` is represented in the contract but semantic catalog fallback rewriting is deferred to the enforcement slice.

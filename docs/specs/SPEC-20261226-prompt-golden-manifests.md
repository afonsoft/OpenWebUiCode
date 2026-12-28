# SPEC-20261226-prompt-golden-manifests

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `prompt-golden-manifests` |
| Type | `Infra` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798272000-prompt-golden-manifests` |
| Ticket | `roadmap phase 2 item #17 / spec-02 RF-010` |
| Status | `Done` |

## 1. User Story

**As a** maintainer of the prompt/context control plane
**I want** deterministic golden manifest tests for fixed synthetic prompt states
**So that** ordering, hashes, allocation decisions and cache-tier stability cannot drift silently as contributors, budgeting or compaction integration evolve.

**Problem context:**

`spec-02` RF-010 requires golden tests that compare ordered section ids, hashes and allocation decisions for fixed synthetic user/workspace/model states. The current suites cover many individual behaviors, but they do not provide a compact golden contract proving the exact manifest shape for a stable fixture, nor explicit regression evidence that adding a low-priority contributor leaves unrelated stable content and ordering intact. This is the residual validation gap before closing the phase-2 prompt/cache control-plane gate.

## 2. Scope

**In scope:**

- A deterministic golden integration fixture using synthetic prompt contributors, fixed model/window config and fixed request/user state.
- Exact structural comparison of allocation ordering, contributor ids, cache tiers, priorities/trust, decisions/reasons, character counts and content hashes.
- Exact stable-prefix/dynamic-suffix hash and emission-order assertions for the fixed fixture.
- Repeated-input determinism and a low-priority-contributor addition non-invalidation test.
- Focused coverage for exact-budget and over-budget golden decisions when existing tests do not already pin the exact structural tuple.
- Minimal production correction only if a golden test exposes objective nondeterminism or incorrect structural metadata.

**Out of scope:**

- Changing prompt text, contributor production metadata, allocation semantics, provider wire format or cache-control behavior.
- Snapshot frameworks, external test dependencies, UI changes, migrations, workflows, environment variables or remote/sandbox execution.
- Copying prompt bodies, user text, workspace instructions, file contents or secrets into golden files, diagnostics, logs or telemetry.
- Re-testing every edge already covered by existing focused tests unless the golden fixture exposes a gap.
- Lazy/path-scoped instruction central budgeting; it remains a separate architectural slice.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):

Tests belong in `tests/OpenWebUI.Api.Tests`, near `PromptBudgetEnforcementTests.cs` and `PromptManifestTelemetryTests.cs`. They exercise the real `ChatPipeline.EnrichRequestAsync` composition path with synthetic `ISystemPromptContributor` implementations and capture `PromptCompositionDiagnostics` through the existing callback. No endpoint or production API contract changes are expected.

**Files to read before implementing:**

- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `docs/sdd/specs/spec-02-prompt-and-context-engine.md` (RF-010)
- `docs/specs/SPEC-20261225-prompt-budget-enforcement.md`
- `docs/specs/SPEC-20261225-prompt-manifest-telemetry.md`
- `docs/specs/SPEC-20261226-dynamic-context-exact-dedupe.md`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Api/Completions/ChatPipeline.PromptBudget.cs`
- `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgeter.cs`
- `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgetContracts.cs`
- `tests/OpenWebUI.Api.Tests/PromptBudgetEnforcementTests.cs`
- `tests/OpenWebUI.Api.Tests/PromptManifestTelemetryTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261226-prompt-golden-manifests.md
tests/OpenWebUI.Api.Tests/PromptGoldenManifestTests.cs
```

Production files may be modified only when a golden exposes a concrete defect, with the defect named in the PR.

## 4. Requirements

### RF-001: Golden allocation manifest fixture

- **Description:** A fixed synthetic fixture must pin the exact structural allocation manifest.
- **Rules:**
  - Fixture input uses fixed contributor ids/order/priority/trust/cache tier/content and fixed model context-window configuration.
  - The expected tuple includes allocation-order contributor ids, order/index, priority, trust, cache tier, decision, reason, original/allocated chars and exact lowercase SHA-256 content hashes.
  - Assertions compare exact values, not shape-only presence.
  - No prompt body appears in assertions or serialized diagnostic metadata.
- **Input → Output:** fixed synthetic request/contributors → exact structural golden tuple.

### RF-002: Stable/dynamic emission and hash goldens

- **Description:** The fixture must pin cache-tier emission ordering and exact hashes.
- **Rules:**
  - Static sections remain before dynamic sections regardless of allocation ordering.
  - Stable-prefix and dynamic-suffix hashes match independently computed exact golden hashes.
  - Empty/unused tiers remain represented according to the existing diagnostics contract.
  - Repeating identical input produces identical prompt text, hashes and allocation tuples.
- **Input → Output:** fixed fixture → exact stable/dynamic ordering, hashes and repeated-run equality.

### RF-003: Low-priority contributor non-invalidation

- **Description:** Adding a low-priority contributor must not reorder or invalidate unrelated stable content.
- **Rules:**
  - A baseline fixture is compared with the same fixture plus an optional low-priority dynamic/static contributor.
  - Unrelated stable prompt text and stable-prefix hash remain byte-identical when the added contributor is dynamic.
  - Existing section hashes, contributor ids and emission order are unchanged; the added section appears only in its deterministic position.
  - If the added low-priority contributor affects allocation under a deliberately scarce budget, the golden must distinguish intended allocation changes from forbidden emission reordering.
- **Input → Output:** baseline vs plus-one fixture → stable prefix unchanged and deterministic insertion only.

### RF-004: Scarce/exact budget golden decisions

- **Description:** Golden coverage must pin exact decisions at budget boundaries without duplicating the whole existing matrix.
- **Rules:**
  - Exact-budget inclusion and scarce-budget truncation/omission decisions are asserted as exact structural tuples.
  - Mandatory-overflow behavior remains covered by existing tests; add golden coverage only if the exact tuple is not already pinned.
  - Duplicate dynamic content and untrusted trust metadata remain covered by existing tests; reference rather than duplicate them unless integration drift is found.
- **Input → Output:** bounded fixture → exact allocation decisions/reasons/counts.

## 5. API Contract (if applicable)

Not applicable. No public endpoint, migration, provider wire or environment variable changes.

## 6. Acceptance Criteria

- [x] **Given** the fixed ample-budget synthetic fixture **when** composition runs **then** the exact golden allocation tuple, stable/dynamic hashes, counts and emission order match.
- [x] **Given** the same fixed fixture run twice **when** diagnostics are compared **then** prompt text, hashes, allocation order and decisions are identical.
- [x] **Given** the baseline fixture plus a low-priority dynamic contributor **when** composition runs **then** stable text/hash and unrelated emission order remain unchanged and the added section appears only at its deterministic dynamic position.
- [x] **Given** an exact-budget boundary fixture **when** allocation runs **then** the exact included decision and allocated counts match the golden tuple.
- [x] **Given** a scarce-budget fixture **when** allocation runs **then** exact truncation/omission decisions/reasons match the golden tuple and never expose content.
- [x] **Given** serialized golden diagnostics **when** inspected **then** no contributor content, user text, workspace instruction body, secret sentinel or binary payload appears.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Empty contributor content | zero-length section | no heading/whitespace drift; existing behavior pinned if included in fixture |
| Mandatory overflow | oversized mandatory section | existing typed failure remains; add exact tuple only if missing |
| Duplicate dynamic sections | exact canonical duplicate | existing `DuplicateContext` behavior remains; no regression |
| Untrusted workspace content | untrusted trust metadata | trust ordering/metadata stays structural and content-free |
| Model fallback/window unknown | no configured window | existing conservative default remains; no fabricated exact provider data |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery:** confirm existing coverage and exact diagnostics/emission semantics.
- [x] **T2 — Golden tests red:** add the ample/repeated/plus-one/exact/scarce golden tests with independently calculated expectations.
- [x] **T3 — Minimal correction:** fix only objective nondeterminism/metadata defects exposed by the golden tests, if any.
- [x] **T4 — Verification:** run focused tests, broad prompt regression, Release build and guards; fix regressions.
- [x] **T5 — Done + PR:** complete DoD, open the PR and merge only when green.

**7.1 Validation strategy by type/stack**

.NET: integration tests through `ChatPipeline.EnrichRequestAsync` and focused allocator regressions. Broad prompt/SkillDiscovery regression plus Release build. Drift guards: `check-spec-status.py`, `check-docs-parity.py`, `check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py` when applicable.

## 8. Organization Guardrails (mandatory)

- Never commit directly to `main`; use the implementation branch and PR flow.
- Do not modify `.github/workflows/` without explicit human review.
- Do not log or commit secrets, tokens, `.env`, SQLite databases, prompt bodies or user/workspace content.
- Do not change allocation behavior, prompt text, provider wire format, workflows, dependencies or environment variables merely to fit goldens.
- Golden data must remain structural/content-free.
- If a golden exposes a production defect, fix the root cause minimally and name the behavioral correction explicitly.

## 9. Definition of Done

- [x] All requirements (section 4) implemented.
- [x] All acceptance criteria (section 6) covered by passing tests or equivalent validation evidence.
- [x] Edge cases handled or explicitly mapped to existing coverage.
- [x] Release build and focused/broad tests pass locally; CI/coverage/Qodana are green before merge or post-merge fix-forward is opened.
- [x] Guardrails in section 8 respected.
- [x] Logs/telemetry contain no PII/tokens/secrets/prompt bodies.
- [x] pt-BR and en-US documentation are updated consistently when user/operator-facing behavior changes; otherwise the test-only nature is explicit in the PR.

**Next action after DoD is complete:** delivered; see below.


## Delivered

- Implementation PR: [#1113](https://github.com/afonsoft/OpenWebUiCode/pull/1113), squash-merged as `4ee61e09528f96c2db4d224f7a76ab55ded61249`.
- Final PR evidence before merge: NUnit/coverage, Qodana, security, build, E2E and review gates green; merge was performed only after the green PR snapshot.
- Post-merge integrated `main` evidence at `fa198f5e04af0563df7d91859cd365f81473611c`: 26 checks passing, 0 failing, 1 expected skip (`PR test policy`); Qodana, NUnit/coverage, security, build, E2E, accessibility and workflow-quality gates green.
- Independent child review remained unavailable because of org billing/quota; automated Devin Review ran on the implementation PR.

## Open Questions / Pending Ambiguity

- None.

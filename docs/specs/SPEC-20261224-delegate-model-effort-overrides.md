# SPEC-20261224-delegate-model-effort-overrides

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `delegate-model-effort-overrides` |
| Type | `Feature` |
| Stack | `.NET 10 / ASP.NET Core / NUnit / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798105000-delegate-model-effort-overrides` |
| Ticket | `spec-03-agent-loop-and-orchestrator` RF-011 |
| Status | `Done` |

## 1. User Story

**As a** OpenWebUiCode user orchestrating delegated work
**I want** `delegate_task` to accept explicit per-dispatch `model` and `effort` controls
**So that** I can route individual child runs to cheaper or stronger models without creating a permanent agent definition, while existing budget, access and variant behavior remains enforced.

**Problem context:**
`spec-03-agent-loop-and-orchestrator` RF-011 requires per-dispatch model/effort overrides. Today `delegate_task` only inherits the parent model or uses a declarative agent's `model`/`role:` configuration. The model variant subsystem already knows how to map `model#effort` through custom-model capability metadata, but there is no direct dispatch-time control and no auditable record of the requested override in child-run metadata.

## 2. Scope

**In scope:**

- Add optional `model` and `effort` arguments to the `delegate_task` JSON schema.
- Validate and normalize direct overrides before creating or enqueueing any child run.
- Apply direct overrides to newly created child runs and to runs created through `resume_chat_id` or persistent-sidekick continuation.
- Preserve existing behavior when neither argument is present.
- Make direct `model` win over inherited parent routing and non-locked declarative agent model selection for that dispatch. No pinned/locked agent-model field exists today; adding one is out of scope.
- Normalize `effort` case-insensitively to `low|medium|high|xhigh|max` and map it through the existing `model#effort` variant mechanism only when capability metadata proves support.
- Record requested/effective overrides in additive child-run `MetaJson` metadata without changing model-visible output.
- Reject overrides for `agent:"ext:*"` instead of silently ignoring them.
- Preserve policy truthfully for the newly routable refs: variant/alias cost lookup uses the base model metadata, composite refs use a conservative componentwise upper bound (highest input rate and highest output rate independently among leaves) until per-step leaf attribution exists, and every composite leaf remains subject to the inherited budget tier gate.
- Focused NUnit coverage and bilingual operational documentation.

**Out of scope:**

- Changing provider capability discovery, model-variant resolution semantics, fusion/chain/adaptive execution semantics, cost ledger aggregation, access-grant policy/format migrations, admin budget policy or the UI model selector. Tightly scoped corrections to how existing budget/access rules are applied — including tolerant reading of already persisted snake_case/camelCase grant spellings — are in scope only where needed to prevent these overrides from weakening enforcement.
- Adding or changing REST endpoints, migrations, workflows/CI, environment variables, sandbox/outposts/remote execution or ACP behavior.
- Supporting `effort` on composite `fusion:`, `chain:` or `adaptive:` references in this slice.
- Adding agent frontmatter pinning/locking semantics.
- Rewriting existing runs/chats or changing the model of a child chat outside the new run being dispatched.
- Implementing the full agent-loop blueprint or the remaining lifecycle/state-machine work.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs` — schema, argument validation, child-model resolution, resume dispatch and child-run metadata.
- `src/OpenWebUI.Infrastructure/Services/ModelVariantService.cs` — existing variant/capability logic reused without modification.
- `src/OpenWebUI.Application/Contracts/FusionModelRef.cs` and `AdaptiveModelRef.cs` — composite-reference detection reused for validation.
- `src/OpenWebUI.Infrastructure/Services/BudgetPolicyService.cs` — existing tier/cost lookup extended so variant/alias refs resolve the base model metadata instead of becoming unknown-cost; valid composite refs use that componentwise upper bound, and ambiguous duplicate matches never select a cheaper row by database-order accident.
- `src/OpenWebUI.Infrastructure/Services/ExecutableModelResolver.cs` — shared executable custom-model resolver used by validation and completion-time variant resolution.
- `src/OpenWebUI.Infrastructure/Services/ModelAccessControl.cs` — shared model-access rule used by model selection/variant resolution paths, including compatibility with persisted snake_case/camelCase grant spellings.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — existing enforcement point, corrected only so composite leaves inherit the same budget gate.
- `src/OpenWebUI.Api/Completions/Contributors/SystemPromptContributors.cs` — existing custom-model resolution corrected only so inaccessible duplicates do not shadow the first accessible executable entry.
- `tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs`, `RunBudgetTests.cs` and `RunCoverageTests.cs`.
- `docs/pt/RECURSOS-AGENTE.md` and `docs/en/AGENT-FEATURES.md`.

**Files to read before implementing:**

- `CLAUDE.md` and `.claude/rules/global-rules.md`
- `docs/sdd/specs/spec-03-agent-loop-and-orchestrator.md` RF-011
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/Services/ModelVariantService.cs`
- `src/OpenWebUI.Application/Contracts/FusionModelRef.cs`
- `src/OpenWebUI.Application/Contracts/AdaptiveModelRef.cs`
- `src/OpenWebUI.Infrastructure/Services/BudgetPolicyService.cs`
- Existing delegate, structured-output and model-variant tests

**Files to create or modify:**

```text
.specs/SPEC-20261224-delegate-model-effort-overrides.md
src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs
src/OpenWebUI.Infrastructure/Services/BudgetPolicyService.cs
src/OpenWebUI.Infrastructure/Services/ModelAccessControl.cs
src/OpenWebUI.Infrastructure/Services/ExecutableModelResolver.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
src/OpenWebUI.Api/Endpoints/ModelEndpoints.cs
tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs
tests/OpenWebUI.Api.Tests/RunBudgetTests.cs
tests/OpenWebUI.Api.Tests/RunCoverageTests.cs
tests/OpenWebUI.Api.Tests/AccessGrantsTests.cs
tests/OpenWebUI.Api.Tests/ToolStreamingTests.cs
tests/OpenWebUI.Api.Tests/ModelVariantTests.cs
tests/OpenWebUI.Api.Tests/RunBudgetExecutorTests.cs
docs/pt/RECURSOS-AGENTE.md
docs/en/AGENT-FEATURES.md
```

## 4. Requirements

### RF-001 — Direct model override

- **Description:** `delegate_task` accepts an optional `model` string for one dispatch.
- **Rules:**
  - Empty, whitespace/control-containing, overlong (`>256` chars) or `role:` direct references are validation errors before side effects.
  - Plain model references and syntactically valid `fusion:`, `chain:` and `adaptive:` references are accepted; existing downstream provider/budget failure behavior handles unavailable models.
  - Direct `model` wins over the parent inherited model and the declarative agent model for that dispatch.
  - Absence of `model` preserves the current inheritance/agent resolution exactly.
- **Input → Output:** `delegate_task` args → effective child-run model ref or validation error.

### RF-002 — Effort override through capability-backed variants

- **Description:** `delegate_task` accepts an optional `effort` string.
- **Rules:**
  - Values normalize case-insensitively to `low`, `medium`, `high`, `xhigh` or `max`; anything else is a validation error.
  - `effort` applies to the effective plain model ref by producing `model#effort`.
  - The target model must expose the effort id through `ModelVariantService.ListVariantIds` metadata on the executable active owner/public entry selected for the exact effective `model#effort` ref by the same direct-before-alias resolver used by the model/variant path, after applying the same access-grant rule (including persisted snake_case/camelCase grant spellings); read grants on non-owner/non-public entries and `BaseModelId` alone do not widen that variant-resolution surface. Otherwise validation fails before side effects with a concise unsupported-effort error.
  - Composite refs with `effort` are rejected in this slice rather than partially applying effort to some leaves.
  - If the effective model already has the same `#effort`, the ref remains unchanged; a conflicting explicit variant plus `effort` is a validation error.
  - Without `effort`, an explicit `model#variant` passes through unchanged and uses existing variant resolution behavior.
- **Input → Output:** model ref + effort → capability-backed `model#effort` or validation error.

### RF-003 — Dispatch coverage and no silent no-op

- **Description:** Overrides apply consistently wherever this slice creates a child run.
- **Rules:**
  - New one-shot/fork child runs use the effective override.
  - `resume_chat_id` and persistent-sidekick continuation runs use the effective override when supplied; omitting overrides preserves current behavior.
  - `agent:"ext:*"` with `model` or `effort` returns a validation error before invoking the external agent because there is no child OpenWebUiCode run to route.
  - Validation failures create no chat, no run, no repo binding, no external process and no enqueue.
- **Input → Output:** dispatch route + overrides → child run using effective model or fail-before-side-effect error.

### RF-004 — Metadata and policy preservation

- **Description:** Overrides are auditable and cannot bypass existing cost/model restrictions.
- **Rules:**
  - Child-run `MetaJson` additively records `delegationOverrides.requestedModel`, `delegationOverrides.requestedEffort` and `delegationOverrides.effectiveModel` when either override was supplied.
  - Metadata contains only model/effort refs, never prompts, secrets, provider keys or user content.
  - Existing child-run budget/tier gate remains the enforcement point and is not weakened. Variant refs resolve cost/tier through their base model metadata, including active aliases. Until usage records carry the effective leaf per step, valid composite refs use the conservative componentwise upper bound of leaf input/output rates for tier/run/monthly USD accounting, and every composite leaf is checked with the inherited maximum tier before provider execution. Inaccessible duplicate model entries do not shadow an accessible executable entry; inactive entries do not shadow active executable aliases, and ambiguous plausible cost rows use the same componentwise maximum rather than a database-order cheap row. Negative rates are invalid and never discount enforcement.
  - Existing structured-output metadata in `MetaJson` is preserved when both features are used together.
  - Model-visible text may mention the effective model but does not need a format change; no metadata is blindly concatenated into the prompt.
- **Input → Output:** successful dispatch → auditable child run metadata + unchanged policy enforcement.

### RF-005 — Documentation

- **Description:** bilingual docs explain direct model/effort overrides and their limits.
- **Rules:** document valid effort values, capability-backed validation, composite-ref limitation, ext-agent rejection and budget enforcement; pt-BR/en-US content stays in parity.
- **Input → Output:** operator reading docs → accurate usage and failure expectations.

## 5. API Contract

No REST endpoint changes. `delegate_task` gains two optional JSON schema properties:

```json
{
  "model": "optional effective model ref",
  "effort": "low|medium|high|xhigh|max"
}
```

Additive child-run metadata shape:

```json
{
  "delegationOverrides": {
    "requestedModel": "custom-fast",
    "requestedEffort": "high",
    "effectiveModel": "custom-fast#high"
  }
}
```

Expected validation failures are concise tool errors such as `delegate_model_invalid`, `delegate_effort_invalid`, `delegate_effort_unsupported`, `delegate_effort_composite_unsupported`, `delegate_model_effort_conflict` and `delegate_override_ext_unsupported`. They are model-correctable and produce no side effects.

## 6. Acceptance Criteria

- [x] **Given** `model:"other-model"` and no agent override **when** a child is delegated **then** the child run/request uses `other-model` instead of the parent model and metadata records the override.
- [x] **Given** a declarative agent with a configured non-locked model and direct `model` **when** delegated **then** the direct model wins for that child dispatch.
- [x] **Given** a custom model whose metadata lists `high` effort **when** `model` + `effort:"HIGH"` are supplied **then** the child run uses `model#high` and metadata records normalized `high`.
- [x] **Given** only `effort:"low"` and an inherited parent model whose metadata supports it **when** delegated **then** the child uses the inherited model with `#low` without changing the parent.
- [x] **Given** a model without the requested effort capability **when** validation runs **then** no chat/run/enqueue is created and the error is concise.
- [x] **Given** `effort` with `fusion:`, `chain:` or `adaptive:` **when** validation runs **then** the dispatch fails before side effects with the composite limitation.
- [x] **Given** `model:"custom#medium"` plus `effort:"high"` **when** validation runs **then** the conflict fails before side effects; `effort:"medium"` is accepted idempotently.
- [x] **Given** `resume_chat_id` with valid overrides **when** the continuation run is created **then** that run uses and records the effective override while prior runs/chats remain unchanged.
- [x] **Given** `agent:"ext:x"` with either override **when** validation runs **then** the external process is not started.
- [x] **Given** overrides plus `output_schema` **when** a child is created **then** both metadata objects coexist in `MetaJson`.
- [x] **Given** a variant/alias override on a priced custom model **when** budget tier or cost accounting runs **then** the base model cost metadata is used instead of treating the ref as unknown-cost.
- [x] **Given** `fusion:`, `chain:` or `adaptive:` with a leaf above the inherited maximum tier **when** the child run starts **then** it fails before provider execution with `no_model_in_tier`.
- [x] **Given** a public custom model whose restrictive grants do not include the child-run owner **when** effort validation runs **then** the unsupported-effort validation fails before side effects.
- [x] **Given** a public custom model shared through the canonical camelCase grant writer **when** the chat model selector is read **then** the authorized user sees the model.
- [x] **Given** an overlong effort string whose first characters look valid **when** validation runs **then** the original value is rejected rather than truncated into an accepted effort.
- [x] **Given** a priced composite ref whose expensive leaf is not the first executed leaf **when** run/monthly USD accounting runs **then** the conservative componentwise leaf upper bound is used instead of treating the composite ref as unknown-cost.
- [x] **Given** duplicate public model entries where an earlier restrictive entry is inaccessible **when** variant resolution runs **then** resolution continues to the accessible executable entry instead of silently stripping the variant.
- [x] **Given** an accessible direct entry without the requested effort and another entry whose alias matches the same ref **when** validation runs **then** the direct entry shadows the alias exactly as execution does and validation fails before side effects; a literal `foo#high` entry likewise shadows a capable `foo` alias.
- [x] **Given** a valid effort with long surrounding whitespace **when** validation accepts the normalized value **then** dispatch uses that same normalized value rather than rereading a truncated argument.
- [x] **Given** an inactive cheap entry shadowing an active expensive alias, or duplicate active cost rows **when** cost/tier lookup runs **then** the active/conservative componentwise maximum cost is used, including divergent input/output ratios and completion-heavy usage.

## 7. Task Plan

- [x] **T1 — SPEC/test baseline:** add focused failing tests for schema, validation, precedence, metadata, resume and no-side-effect behavior.
- [x] **T2 — Argument/schema validation:** add `model`/`effort` schema properties and strict parsing/normalization.
- [x] **T3 — Resolution:** implement direct model precedence and capability-backed effort mapping in new and resume dispatch paths.
- [x] **T4 — Metadata:** attach additive delegation override metadata while preserving structured-output metadata.
- [x] **T5 — Documentation:** update `docs/pt/RECURSOS-AGENTE.md` and `docs/en/AGENT-FEATURES.md`.
- [x] **T5.1 — Policy-preservation hardening:** mirror model access in capability validation and executable resolution, prevent effort truncation, resolve variant/alias/composite cost metadata conservatively and enforce inherited tier on composite leaves before provider execution.
- [x] **T6 — Validation/PR:** Release `--no-incremental` build, focused and regression tests, guards, independent review, PR, CI/Qodana/Devin Review green; post-merge main validation before archival.

### Validation strategy

| Type | Required evidence |
| --- | --- |
| Unit/integration | Focused NUnit tests for every acceptance criterion and no-side-effect validation failures. |
| Regression | Existing delegate, structured-output, model-variant, budget and composite-execution tests remain green. |
| Docs | `check-docs-parity` and `check-spec-status` green. |
| Quality | Release build, Qodana and Devin Review green; no suppressions. |

## 8. Organization Guardrails

- Do not commit directly to `main`; use a branch and PR.
- Do not modify `.github/workflows/` without explicit human review.
- Do not commit secrets, `.env`, SQLite databases or credentials.
- Do not weaken budget, permission, approval, external-agent confinement or existing variant access behavior.
- XML documentation is required for public APIs; comments/test names in pt-BR.
- No suppressions/NOSONAR/pragmas/coverage exclusions.

## 9. Definition of Done

- [x] RF-001 through RF-005 implemented.
- [x] Acceptance criteria covered by passing tests.
- [x] Existing delegate/model-variant/structured-output regressions green.
- [x] Release build and docs/spec guards green.
- [x] Independent review and Devin Review have no unresolved findings.
- [x] PR merged only after CI/Qodana green; post-merge main validation recorded before archival.

## Open Questions / Pending Ambiguity

- None for this slice.

## Delivered

- Implementation PR: [afonsoft/OpenWebUiCode#1067](https://github.com/afonsoft/OpenWebUiCode/pull/1067), squash merge `0090439a` (`feat: add delegate model effort overrides`).
- Independent pre-PR review was ready with no unresolved findings. The two security findings raised by Devin Review were fixed before merge: restrictive child-agent tool contracts now remain strict when a direct fusion override is used (`9b269961`), and continuation runs inherit the parent cost tier (`93247c26`); both verdicts were recorded as resolved.
- Qodana findings were fixed without suppressions in test-only cleanup commits `49a3146d` and `748b07fa`.
- Local validation: Release `--no-incremental` build clean; focused pre-PR regression 442/442 green; post-review focused/expanded regression 368/368 green; spec/docs/client/env guards green.
- Final PR validation before merge: 26 checks passing, 0 failures, 2 skipped, including Qodana and `Tests + Coverage Gate (NUnit)`.
- Post-merge validation: integrated main commit `0090439a06d8859cce52a4fbaa101734f3e796e7` completed green — 26 checks passing, 0 failures, 1 skipped, including `Tests + Coverage Gate (NUnit)`.

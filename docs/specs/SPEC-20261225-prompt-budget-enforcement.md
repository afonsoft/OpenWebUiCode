# SPEC-20261225-prompt-budget-enforcement

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `prompt-budget-enforcement` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798260000-prompt-budget-enforcement` |
| Ticket | `roadmap phase 2 item #11 (prompt/context engine hardening)` |
| Status | `Done` |

## 1. User Story

**As a** workspace operator running models with finite context windows
**I want** the deterministic prompt budget allocator to enforce its allocation decisions instead of only measuring them in shadow mode
**So that** oversized optional context is degraded or omitted predictably, mandatory safety instructions fail closed instead of silently disappearing, and model/context pressure does not depend on ad-hoc contributor caps alone.

**Problem context:**

`PromptBudgeter` currently runs only as a shadow measurement with a fixed internal 32 KiB character budget. `ChatPipeline` still concatenates every contributor output unchanged, so the allocator can report truncation/omission decisions that are never materialized. The context-window coordinator now knows the model window and numeric reserves, but it explicitly does not enforce prompt budgets. Provider fallback can move a run to a smaller window; without enforcement-time recomputation, the system prompt can consume the window before history compaction gets a chance to work.

## 2. Scope

**In scope:**

- Model-aware system-prompt budget resolution using the existing `ContextWindowCoordinator`, the deterministic chars/4 estimator, configured maximum prompt share, tool-schema reserve, media reserve, output reserve, safety margin and conversation reserve.
- Enforcement of `PromptBudgeter` decisions in `ChatPipeline` while preserving static-before-dynamic cache ordering and preserving byte-identical output when every section fits.
- Materialization of `TruncateTail`, `TruncateMiddle`, `OmitWholeSection`, `NeverEvict` and bounded catalog fallback for `DegradeToCatalogOnly` without copying section content into telemetry/metadata.
- Inclusion of the request-supplied system message in the budgeted user-instruction sections instead of leaving it as an unlimited bypass.
- A typed fail-closed overflow error when mandatory/never-evict content exceeds the effective budget.
- Rollback through one runtime config key, `prompt_budget:enabled=false`, restoring the current non-enforcing behavior while keeping shadow diagnostics.
- Prompt manifest/diagnostics updates so allocation metadata describes the actual enforced decision set and remains free of prompt content.
- Golden/determinism regression tests for repeated composition, enforced eviction, fallback catalog substitution, overflow and rollback behavior.
- Bilingual operator documentation for budget keys, priority/eviction semantics, failure behavior and cache interaction.

**Out of scope:**

- Exact provider tokenizer implementations or provider-specific image token pricing.
- Instruction-file trust consolidation beyond the existing contributor trust metadata; hierarchical/path-scoped precedence remains a later slice.
- Dynamic-context deduplication across memory/wiki/repo contributors; duplicate detection remains a later slice.
- Public UI/API inspection of prompt manifests.
- Changes to provider wire format, cache-control markup, model routing syntax, compaction summary/todo/user-record/skill-rehydration content, migrations, workflows, dependencies or environment variables.
- Sandbox/outposts/remote execution.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):

The change is centered in `src/OpenWebUI.Api/Completions/ChatPipeline.cs`, where contributors are collected and merged into system messages. The pure allocation contracts remain in `src/OpenWebUI.Infrastructure/SystemPrompt/`; model-window arithmetic reuses `src/OpenWebUI.Infrastructure/Context/ContextWindowCoordinator.cs` as a numeric resolver only. Catalog fallback is an additive contributor seam in the prompt infrastructure, implemented only by contributors already marked `DegradeToCatalogOnly`.

The composition flow remains:

1. contributors produce sections;
2. budget input is measured after the effective model is resolved;
3. allocation runs deterministically by priority/order/contributor/section index;
4. enforcement materializes allocated text back into the original static/dynamic emission order;
5. existing media injection, inlet filters, provider serialization and compaction continue unchanged.

When allocation changes nothing, the final system blocks must be byte-identical to the pre-enforcement composition.

**Files to read before implementing:**

- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `docs/sdd/specs/spec-02-prompt-and-context-engine.md`
- `docs/specs/SPEC-20261225-prompt-budgeter-shadow.md`
- `docs/specs/SPEC-20261225-prompt-manifest-telemetry.md`
- `docs/specs/SPEC-20261225-context-window-coordinator.md`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Api/Completions/Contributors/SystemPromptContributors.cs`
- `src/OpenWebUI.Api/Completions/Contributors/AutoinvokeSkillsContributor.cs`
- `src/OpenWebUI.Api/Completions/Contributors/InstinctContributor.cs`
- `src/OpenWebUI.Api/Completions/Contributors/SkillCatalogContributor.cs`
- `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgeter.cs`
- `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgetContracts.cs`
- `src/OpenWebUI.Infrastructure/SystemPrompt/ISystemPromptContributor.cs`
- `src/OpenWebUI.Infrastructure/Context/ContextWindowCoordinator.cs`
- `tests/OpenWebUI.Api.Tests/PromptBudgeterTests.cs`
- `tests/OpenWebUI.Api.Tests/AgentPromptCacheTests.cs`
- `tests/OpenWebUI.Api.Tests/PromptManifestTelemetryTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261225-prompt-budget-enforcement.md
src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgetContracts.cs
src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgeter.cs
src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgetMaterializer.cs (new, if separation stays small)
src/OpenWebUI.Infrastructure/SystemPrompt/ISystemPromptContributor.cs
src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgetException.cs (new)
src/OpenWebUI.Infrastructure/SystemPrompt/SystemPromptBudgetCalculator.cs (new)
src/OpenWebUI.Api/Completions/ChatPipeline.cs
src/OpenWebUI.Api/Completions/Contributors/SystemPromptContributors.cs
src/OpenWebUI.Api/Completions/Contributors/AutoinvokeSkillsContributor.cs
src/OpenWebUI.Api/Completions/Contributors/InstinctContributor.cs
tests/OpenWebUI.Api.Tests/PromptBudgeterTests.cs
tests/OpenWebUI.Api.Tests/PromptBudgetEnforcementTests.cs (new)
tests/OpenWebUI.Api.Tests/AgentPromptCacheTests.cs
tests/OpenWebUI.Api.Tests/PromptManifestTelemetryTests.cs
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

## 4. Requirements

### RF-001: Model-aware budget input

- **Description:** The system must resolve an effective system-prompt character budget for the active model before allocation.
- **Rules:**
  - Resolve the hard model window through the existing `ContextWindowCoordinator` config/fallback rules; do not invent a provider catalog.
  - Use the existing deterministic estimator `ceil(chars / 4)`; therefore a token budget converts to characters by multiplication by four.
  - Input must account for configured maximum prompt share, tool-schema reserve, media reserve, output reserve, safety margin and conversation reserve.
  - `prompt_budget:max_share_percent` defaults to `25` and is clamped to `5..75`.
  - `prompt_budget:conversation_reserve_tokens` defaults to `4096` and is clamped to `1024..32768`.
  - `prompt_budget:media_reserve_tokens` defaults to `4096`, is clamped to `0..32768`, and applies only when the request/history carries file or image attachments.
  - Tool schema input uses the serialized schemas already present on the request when available; otherwise it uses the coordinator's conservative default reserve.
  - Output reserve uses explicit positive `max_tokens` when present; otherwise the coordinator default applies.
  - The budget is recomputed for every enrichment attempt, so a routing fallback to another model uses the new active model/profile.
- **Input → Output:** active model + request params/tools/attachment presence + config keys → positive deterministic character budget.

### RF-002: Enforcement materialization

- **Description:** The system must apply allocation decisions to the prompt sent to providers instead of only logging them.
- **Rules:**
  - When all sections fit, the final prompt is byte-identical to the existing composition.
  - Static sections remain before dynamic sections; enforcement never reorders contributor output for cache ordering.
  - `NeverEvict` and mandatory sections are never truncated or omitted.
  - `OmitWholeSection` is either complete or absent.
  - `TruncateTail` keeps a deterministic prefix within its allocated character budget.
  - `TruncateMiddle` keeps deterministic head/tail content within its allocated character budget, with a compact omission marker when there is room.
  - Truncation must not split a UTF-16 surrogate pair and must not end in the middle of an angle-bracket markup tag; best-effort line boundaries are preferred when deterministic and within budget.
  - Omitted/zero-length sections produce no empty headings or extra whitespace beyond the existing join behavior.
- **Input → Output:** contributor sections + allocation result → final static/dynamic system text constrained by the effective budget.

### RF-003: Catalog fallback for degradable sections

- **Description:** Contributors marked `DegradeToCatalogOnly` may provide an aligned compact catalog fallback that is used when the full section does not fit.
- **Rules:**
  - Add an additive contributor seam; existing contributors remain source-compatible.
  - Fallback sections are inputs to allocation, never telemetry payloads.
  - Autoinvoked skills degrade to name/description/load-via-`builtin:skill` catalog lines so removal of a full body does not remove discoverability.
  - Model-attached skills degrade to name/description catalog lines when metadata exists.
  - Learned instincts degrade to compact domain/trigger lines; if no useful fallback exists, the section is omitted.
  - If catalog fallback itself does not fit, it is omitted deterministically; never partially fabricate metadata.
  - Skill catalog behavior for non-autoinvoked skills remains unchanged.
- **Input → Output:** full degradable section + optional aligned catalog fallback → catalog text within budget or omission.

### RF-004: Request system message is budgeted

- **Description:** A system message supplied in the completion request must participate in the same user-instruction budget rather than bypassing enforcement.
- **Rules:**
  - Treat the first request system message as a synthetic dynamic `UserInstruction` section with trust `User` and `TruncateTail` eviction.
  - Preserve its current emission position after contributor dynamic sections when it fits.
  - Do not duplicate it if omitted/truncated; the merged request must contain only the materialized version.
  - Additional system messages keep current merge behavior unchanged.
- **Input → Output:** request system text → budgeted synthetic contributor section → materialized dynamic suffix.

### RF-005: Fail-closed mandatory overflow

- **Description:** Mandatory/never-evict content that exceeds the effective budget must produce a typed configuration/composition failure instead of silent omission or partial safety instructions.
- **Rules:**
  - The exception carries only structural data: code/status, budget chars, original chars and count of mandatory sections; no prompt content, hashes are optional but no bodies.
  - The failure is deterministic and tested through the pipeline.
  - Invalid contributor metadata may keep the existing shadow-unavailable fallback because contributor metadata is trusted static code; mandatory overflow must not use that fallback.
- **Input → Output:** mandatory sections larger than budget → typed `PromptBudgetException` with safe structural metadata.

### RF-006: Rollback and observability

- **Description:** Operators must be able to disable enforcement with one config flip and diagnostics must describe enforced decisions without leaking content.
- **Rules:**
  - `prompt_budget:enabled` defaults to `true`; `false` restores current non-enforcing composition and keeps shadow allocation diagnostics.
  - Existing prompt manifest events remain additive and structural only: ids, priorities, trust, tier, decision, reason, sizes and hashes.
  - Add enough diagnostics/config metadata to distinguish enforced vs shadow mode and the model-aware budget inputs without copying content.
  - Never log contributor content, request system content, prompts, tool arguments, URLs or secrets.
- **Input → Output:** config key + allocation result → rollback or enforcement plus safe structural telemetry.

### RF-007: Golden determinism and regression proof

- **Description:** The implementation must pin deterministic composition behavior before/after enforcement.
- **Rules:**
  - Repeated composition with identical inputs produces identical section order, allocation metadata and stable-prefix hashes.
  - A no-overflow regression test proves byte-identical output vs the pre-enforcement merge contract.
  - Golden tests cover enforced truncation, omission, catalog fallback, request-system inclusion and rollback.
  - Tests prove fallback/model-aware recomputation uses configured per-model window keys.
  - Existing compaction behavior remains covered by the current context-window integration tests; this slice does not rewrite compaction.
- **Input → Output:** repeated controlled prompts/configs → stable golden hashes/decisions and passing regression tests.

**Business rules / invariants:**

- Safety/runtime instructions never lose content to eviction.
- User instructions are retained ahead of workspace, project, memory, orientation and optional heuristics according to existing priority ordinals.
- Prompt content never appears in allocation results, manifests, logs or exceptions.
- Cache ordering remains static prefix first and dynamic suffix second.
- No exact provider tokenization or pricing is invented.

## 5. API Contract (if applicable)

No public API contract changes. Internal runtime config keys:

| Key | Default | Meaning |
| --- | ---: | --- |
| `prompt_budget:enabled` | `true` | `false` restores shadow/non-enforcing composition |
| `prompt_budget:max_share_percent` | `25` | maximum percentage of model window assignable to system prompt |
| `prompt_budget:conversation_reserve_tokens` | `4096` | minimum history/conversation reserve protected from system prompt growth |
| `prompt_budget:media_reserve_tokens` | `4096` | conservative media reserve when file/image attachments are present |

## 6. Acceptance Criteria

- [x] **Given** identical contributor outputs and identical run inputs **when** the prompt is composed twice **then** section ordering, allocation decisions and stable-prefix hashes are identical.
- [x] **Given** all sections fit the model-aware budget **when** enforcement runs **then** final static/dynamic system text is byte-identical to the pre-enforcement composition.
- [x] **Given** optional contributors exceed the budget **when** allocation runs **then** lower-priority optional sections are omitted/degraded/truncated before user instructions and mandatory safety sections.
- [x] **Given** mandatory content exceeds even the effective budget **when** composition runs **then** it fails with typed `PromptBudgetException` and no partial mandatory content is sent.
- [x] **Given** a model configured with a smaller context window **when** enrichment is repeated for that model **then** the effective character budget is smaller and allocation is recomputed.
- [x] **Given** an autoinvoked skill body that does not fit **when** catalog fallback exists **then** the compact skill catalog entry remains within budget instead of the full body.
- [x] **Given** a request-supplied system message large enough to exceed the budget **when** enforcement runs **then** it is truncated/omitted as a user instruction and never bypasses the budget.
- [x] **Given** `prompt_budget:enabled=false` **when** composition runs **then** the prompt remains the current non-enforcing output while diagnostics remain available.
- [x] **Given** sensitive contributor or request-system text **when** manifest/log/exception metadata is written **then** only structural metadata and hashes are present.
- [x] **Given** a low-priority contributor added later **when** golden tests run **then** existing stable section order and stable-prefix hash remain unchanged.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Exact budget boundary | total equals budget | deterministic inclusion; no floating-point drift |
| Empty contributor output | contributor returns no sections | no empty headings/whitespace |
| Catalog fallback absent | degradable section has no fallback | omit the section deterministically |
| Catalog fallback oversized | fallback exceeds remaining budget | omit fallback; never exceed budget |
| Surrogate pair boundary | truncation point splits surrogate pair | move the cut back; no invalid Unicode scalar sequence |
| Angle-bracket boundary | truncation point lies inside `<...>` | move the cut before the incomplete tag |
| Invalid contributor metadata | empty contributor id or invalid min/max | keep existing shadow-unavailable fallback; prompt composition does not crash |
| Unknown model window | no exact config | use coordinator conservative default and mark only numeric/model-window metadata already available |
| Mandatory exact fit | mandatory chars equal budget | include mandatory sections; optional sections receive no budget |

## 7. Task Plan (agent execution)

- [x] **T1 — Contracts/calculator:** add budget input/calculator, catalog fallback input, typed overflow exception and pure tests.
- [x] **T2 — Materializer:** implement deterministic enforcement helpers for inclusion, omission, tail/middle truncation and catalog fallback with Unicode/tag-boundary tests.
- [x] **T3 — Contributor fallbacks:** implement aligned catalog fallback for autoinvoked skills, model-attached skills and learned instincts without changing normal full-content behavior.
- [x] **T4 — Pipeline integration:** collect request-system as a budgeted section, resolve model-aware budget per attempt, enforce decisions, preserve rollback and emit safe diagnostics.
- [x] **T5 — Golden/integration tests:** pin no-change byte parity, eviction priority, fallback, overflow, model-window recompute and manifest leak guards.
- [x] **T6 — Documentation:** update bilingual operator docs with keys, semantics, rollback and cache interaction.
- [x] **T7 — Validation:** run focused NUnit suites, broader regressions, Release build and docs/spec guards; fill DoD.
- [x] **T8 — PR:** set `Status = Done` after DoD and open the implementation PR.

**7.1 Validation strategy by type/stack**

| Type / Stack | Required evidence |
|---|---|
| .NET backend | NUnit unit tests for calculator, allocation, materialization, precedence, catalog fallback and overflow; integration tests through `ChatPipeline`; regression suites for prompt cache/manifest/context-window behavior; minimum 80% coverage for new/changed logic. |
| Docs | pt-BR/en-US parity guard passes; no secrets or real prompt content in examples. |
| Refactor/regression | Existing prompt cache, manifest, context-window and routing tests pass; no-change byte parity is explicitly pinned. |

## 8. Organization Guardrails (mandatory)

- Do not commit directly to `main`; use the implementation branch and PR.
- Do not modify `.github/workflows/` without explicit human review.
- Do not commit secrets or real user prompt content in fixtures.
- Workspace/user instructions must never override system/admin safety constraints.
- XML documentation is required for new public APIs.
- Preserve existing hierarchical instruction opt-in protections for workspace agents/content.
- Never write contributor/request prompt bodies to logs, telemetry, exception metadata or test snapshots. Test fixtures must use synthetic non-sensitive text.

## 9. Definition of Done

- [x] All requirements RF-001 through RF-007 implemented.
- [x] All acceptance criteria covered by passing tests or documented validation evidence.
- [x] Edge cases handled.
- [x] Golden prompt manifests/allocation decisions deterministic across repeated runs.
- [x] Rollback mode preserves current prompt byte-for-byte.
- [x] Existing compaction summary/todo/user-record/skill-rehydration behavior remains covered and unchanged.
- [x] Cache telemetry never fabricates unreported provider data.
- [x] `dotnet build` and relevant `dotnet test` suites pass locally.
- [x] Required docs/spec/client guards pass locally.
- [x] Documentation updated in pt-BR and en-US.
- [x] Logs/manifests/exceptions contain no prompt content, secrets or provider payloads.
- [x] PR opened from the implementation branch after validation.

## Open Questions / Pending Ambiguity

- No blocking question. Exact provider tokenization/image pricing, instruction trust consolidation and duplicate dynamic-context detection are explicitly deferred to later slices.


## Delivered

Implemented in PR [#1105](https://github.com/afonsoft/OpenWebUiCode/pull/1105), squash-merged as `c5190338f958c4be0d1ac3a3da18f8383a278a0c` (`feat: enforce model-aware prompt budgets`). Post-merge Qodana validation found one residual redundant import; the minimal fix-forward landed in PR [#1106](https://github.com/afonsoft/OpenWebUiCode/pull/1106), squash-merged as `3776f8d65f8c8589621543a033e8eb046861d918` (`fix: remove redundant prompt budget logging import`).

Local validation before the implementation PR: Release `--no-incremental` build clean with 0 warnings/0 errors; broad focused regression 449/449 green; prompt-budget suites 45/45 green; documentation/client/SPEC guards green. During PR validation, 41 Qodana findings were corrected before merge; the affected focused suites remained green (49/49 and 16/16).

Authoritative post-merge validation of integrated `main` commit `3776f8d65f8c8589621543a033e8eb046861d918` completed with 26 checks passing, 0 failing and only the expected `PR test policy` skipped, including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, `Coverage Baseline Ratchet`, Qodana, CodeQL, Trivy, SonarQube, secret scan, client validation, visual smoke, axe-core and real-provider chat E2E. Independent Devin Review/child review remained unavailable because prior attempts in this organization returned HTTP 402 trial/quota exhaustion; this is recorded as an availability limitation, not as a review pass.

# SPEC-SDD-02 — Prompt and Context Engine

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `prompt-and-context-engine` |
| Type | `Feature / Refactor` |
| Stack | `.NET 10 / ASP.NET Core / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | implementation branch TBD |
| Ticket | TBD — create GitHub issues from `spec-05-phased-delivery-plan.md` |
| Status | `Draft` |

## 1. User Story

**As an** OpenWebUiCode operator and agent-platform maintainer
**I want** a central, deterministic prompt/context engine that budgets every system-prompt contributor, preserves cache-stable prefixes, measures cache effectiveness, and coordinates prompt size with compaction and model context windows
**So that** long-running coding agents keep high-quality instructions without uncontrolled token growth, cache misses, or brittle ad-hoc truncation.

**Problem context:**

OpenWebUiCode already has modular prompt contributors, static/dynamic cache tiers, hierarchical instructions, skills, memory, repo orientation, user-edit injection, media injection, and a strong three-tier compaction pipeline. What is missing is a **central control plane**:

- Each contributor currently applies its own character cap.
- There is no global allocation/eviction policy when all contributors together exceed a budget.
- Cache stability is structural but not observable enough: prompt sections are not consistently measured by hash, size, tier, and cache outcome.
- Compaction thresholds exist per model, but they are not explicitly coupled to the actual system-prompt/tool-schema budget consumed by the current run.

Reference agents show why this matters: Claude uses a static/dynamic breakpoint and prompt/tool/model hash telemetry; Devin tracks context use by source and exposes per-turn budget awareness; Codex carefully separates developer, tool, skills, project-instruction, and environment items.

## 2. Scope

**In scope:**

- Contributor metadata model: priority, trust level, cache tier, minimum allocation, maximum allocation, eviction/truncation policy.
- Central `PromptBudgeter` and deterministic composition pipeline.
- Cache-friendly ordering and breakpoint construction.
- Prompt manifest/telemetry with per-section hashes, sizes, truncation reasons, cache tier, and provider cache outcome where available.
- Context-window coordinator that connects model capability, system prompt, tool schemas, conversation history, output reserve, media, and compaction thresholds.
- Consolidation rules for instruction-file discovery (`AGENTS.md`, `CLAUDE.md`, `.agents`, `.cursor`, repo rules) and trust precedence.
- Integration behavior for existing compaction, `<context_usage>`, `extend_context`, user edits, media/attachments, memory, skills, repo wiki/orientation.
- Golden tests and synthetic measurements.

**Out of scope:**

- Rewriting the compaction summarizer prompt or replacing the existing 3-tier scheduler.
- Provider-specific cache implementation details beyond explicit capability metadata; covered in `spec-04`.
- New user-facing UI beyond optional diagnostics/inspectability.
- Copying proprietary system-prompt text from reference agents.
- Changing the model's behavioral doctrine except where needed to document budgeting/truncation behavior.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):

- `src/OpenWebUI.Api/Completions/ChatPipeline.cs` — contributor collection, static/dynamic split, media injection.
- `src/OpenWebUI.Infrastructure/SystemPrompt/ISystemPromptContributor.cs` — current contributor abstraction.
- `src/OpenWebUI.Api/Completions/Contributors/*.cs` — skill catalog, knowledge, instincts, repo orientation/context, model variants, file context, memory, delegation policy.
- `src/OpenWebUI.Infrastructure/Services/HierarchicalContextService.cs` — instruction discovery/path-scoped injection.
- `src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs` — existing context window/compaction pipeline.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — compaction orchestration, context usage, extend-context flow, model chain/fallback.
- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs` and `ModelVariantService.cs` — provider payload, cache-control insertion, model capabilities.

**Files to read before implementing:**

- `CLAUDE.md` and `.claude/rules/global-rules.md`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Infrastructure/SystemPrompt/ISystemPromptContributor.cs`
- all files in `src/OpenWebUI.Api/Completions/Contributors/`
- `src/OpenWebUI.Infrastructure/Services/HierarchicalContextService.cs`
- `src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs`
- `src/OpenWebUI.Infrastructure/Services/ProviderCapabilityService.cs`
- `src/OpenWebUI.Infrastructure/Services/ModelCapabilityResolver.cs`
- `docs/specs/SPEC-20261210-token-optimization.md`
- `docs/specs/SPEC-20261218-hierarchical-context.md`
- `docs/specs/SPEC-20261218-skill-rehydration.md`
- `docs/sdd/01-agent-teardown-matrix.md`
- `docs/sdd/02-gap-analysis-openwebuicode.md`

**Files to create or modify (implementation-time guide):**

```text
src/OpenWebUI.Application/Contracts/PromptBudgetContracts.cs       # new
src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgeter.cs        # new
src/OpenWebUI.Infrastructure/SystemPrompt/PromptManifest.cs        # new
src/OpenWebUI.Infrastructure/SystemPrompt/PromptSection*.cs        # new/evolved
src/OpenWebUI.Infrastructure/Services/ContextWindowCoordinator.cs  # new
src/OpenWebUI.Api/Completions/ChatPipeline.cs
src/OpenWebUI.Api/Completions/Contributors/*.cs
src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs
src/OpenWebUI.Infrastructure/Services/ProviderService.cs
tests/OpenWebUI.Api.Tests/Completions/
tests/OpenWebUI.Api.Tests/SystemPrompt/
tests/OpenWebUI.Api.Tests/Context/
docs/en/AGENT-FEATURES.md
docs/en/AGENT-MEMORY.md or relevant docs
```

## 4. Requirements

### RF-001: Contributor metadata model

- **Description:** Evolve contributors to expose deterministic budget/cache metadata in addition to `Order` and `CacheTier`.
- **Rules:**
  - Required metadata: stable contributor id, priority class, trust level, cache tier, minimum guaranteed characters/tokens, maximum allocation, eviction policy, and section kind.
  - Existing contributors receive explicit mappings rather than implicit defaults wherever safety/user instructions are involved.
  - `Order` remains a compatibility/ordering input but is no longer the only control mechanism.
- **Input → Output:** current contributor registration → catalog of budget-aware contributor descriptors.

Proposed model:

```csharp
public enum PromptPriority
{
    SafetyInvariant = 0,
    ActiveTaskContract = 10,
    UserInstruction = 20,
    WorkspaceInstruction = 30,
    ToolingDoctrine = 40,
    ProjectContext = 50,
    MemoryAndSkills = 60,
    Orientation = 70,
    OptionalHeuristics = 80
}

public enum PromptTrustLevel
{
    System = 0,
    Admin = 10,
    User = 20,
    WorkspaceTrusted = 30,
    WorkspaceUntrusted = 40,
    External = 50
}

public enum PromptEvictionPolicy
{
    NeverEvict,
    OmitWholeSection,
    TruncateTail,
    TruncateMiddle,
    DegradeToCatalogOnly
}

public sealed record PromptContributorPolicy(
    string ContributorId,
    PromptPriority Priority,
    PromptTrustLevel Trust,
    PromptCacheTier CacheTier,
    int MinChars,
    int MaxChars,
    PromptEvictionPolicy Eviction,
    bool Mandatory);
```

### RF-002: Central prompt budgeter

- **Description:** Introduce `PromptBudgeter` as the single allocator for system-prompt sections.
- **Rules:**
  - Budget input includes model context window, output reserve, tool-schema reserve, conversation reserve, media reserve, and configured max prompt share.
  - Mandatory/safety sections are allocated first and can never be evicted.
  - Contributor minimums are allocated by priority before optional expansion.
  - Eviction/truncation must obey the contributor's declared policy; never cut halfway through a markup tag when a semantic fallback exists.
  - If mandatory content exceeds the budget, composition fails closed with a typed configuration error rather than silently dropping safety instructions.
  - The algorithm is deterministic for identical inputs.
- **Input → Output:** contributor sections + `PromptBudgetPlan` → allocated sections + omission/truncation manifest.

### RF-003: Cache-friendly deterministic ordering

- **Description:** Preserve and strengthen the static/dynamic breakpoint design.
- **Rules:**
  - Stable sections are emitted before dynamic sections.
  - Within each tier, ordering is deterministic and based on contributor id/order, never random.
  - Volatile values such as timestamps, random ordering, changing whitespace, or generated ids must not enter stable sections unless semantically required.
  - Dynamic user/workspace state must not be hoisted into the stable tier merely to improve caching.
  - The stable-prefix hash changes only when stable content semantically changes.
- **Input → Output:** allocated sections → ordered system prompt parts with breakpoint metadata.

### RF-004: Prompt manifest and cache telemetry

- **Description:** Produce a per-run prompt manifest for measurement and diagnostics.
- **Rules:**
  - Per section: contributor id, cache tier, trust, priority, chars, estimated tokens, hash, allocation decision, truncation reason.
  - Aggregate: stable prefix hash, dynamic suffix hash, total system prompt estimate, tool-schema estimate, media estimate, history estimate, output reserve.
  - Provider cache outcome (`cacheCreationInputTokens`, `cacheReadInputTokens`, or equivalents) is recorded when reported; otherwise marked `unknown`, never fabricated.
  - Manifest is stored/emitted as a run artifact/event with secrets redacted.
- **Input → Output:** composed prompt + provider usage metadata → `PromptManifest` artifact.

### RF-005: Context-window coordinator

- **Description:** Coordinate prompt/history/tool/media budgets against per-model context windows.
- **Rules:**
  - Effective history budget = model context window − system prompt estimate − tool schema estimate − output reserve − media reserve − safety margin.
  - The compaction service receives this effective budget rather than treating its threshold as independent.
  - Per-model overrides remain supported; unknown models use conservative defaults.
  - `extend_context` may raise the emergency ceiling but cannot exceed the provider/model hard window.
  - Fallback model changes recompute the plan before continuing.
- **Input → Output:** model + prompt plan + run state → effective compaction/history budget.

### RF-006: Compaction integration without duplication

- **Description:** Preserve existing three-tier compaction while integrating it into central budgeting.
- **Rules:**
  - Existing spawn/apply/hard-wait behavior and structured summaries remain intact.
  - Compaction trigger telemetry includes whether pressure came from history, prompt growth, tool schema growth, media, or attachments.
  - `<context_usage>` reports effective budget and must remain hidden from user-facing output as today.
  - Rehydrated skills remain inside the summary message, not the system prompt.
  - No duplicate compaction summarizer or alternate cutoff algorithm is introduced.
- **Input → Output:** budget pressure → existing compaction scheduler with improved thresholds/telemetry.

### RF-007: Instruction-file discovery and trust precedence consolidation

- **Description:** Consolidate hierarchical instruction behavior into explicit precedence/trust rules.
- **Rules:**
  - Precedence is documented and testable: system/runtime > admin/org > user > workspace trusted > workspace untrusted > external/tool output.
  - Workspace instructions require the existing explicit opt-in trust behavior where applicable.
  - Path-scoped instructions apply nearest-first for specificity, but higher-trust global constraints always win on conflict.
  - Instruction files are capped both individually and in aggregate by the central budgeter, not only local constants.
  - Prompt-injection warnings apply to untrusted workspace/tool content.
- **Input → Output:** discovered instruction files → ordered/trusted instruction sections with deterministic truncation.

### RF-008: Dynamic context injection contract

- **Description:** Define the ordering and budget behavior for dynamic context such as workspace edits, repo orientation, file references, memory, skills, and task state.
- **Rules:**
  - User-visible task state and active instructions outrank passive orientation/heuristics.
  - Repository orientation/wiki/instincts are evictable before user instructions and active task contracts.
  - User edit notes are high-priority dynamic context because they may invalidate model assumptions.
  - Active skill bodies are higher priority than broad skill catalogs.
  - Duplicate content across memory/knowledge/wiki/repo orientation is deduplicated or explicitly cross-referenced.
- **Input → Output:** dynamic contributors → prioritized dynamic suffix within allocated budget.

### RF-009: Media/attachment budget integration

- **Description:** Treat attached media/text blocks as budgeted context.
- **Rules:**
  - Image, document, and file attachments consume explicit media reserve or history budget; they are not invisible to prompt accounting.
  - Existing resizing/text caps remain enforced.
  - Attachment pressure can trigger compaction as it does today, but telemetry identifies the cause.
  - Binary payload bytes are never included in prompt manifests; only counts/types/sizes and content hashes where safe.
- **Input → Output:** attachments/media plan → accurate budget consumption and compaction pressure signal.

### RF-010: Golden manifests and drift tests

- **Description:** Establish deterministic tests for prompt composition.
- **Rules:**
  - Golden tests cover fixed synthetic user/workspace/model states and compare ordered section ids, hashes, and allocation decisions.
  - Tests must prove that adding a low-priority contributor does not reorder or invalidate unrelated stable content.
  - Tests must prove deterministic behavior across repeated runs.
  - Coverage includes over-budget, exact-budget, mandatory-overflow, empty contributors, duplicate content, untrusted workspace content, and model fallback.
- **Input → Output:** synthetic contributor outputs → stable golden manifests.

**Business rules / invariants:**

- Safety and system invariants can never be evicted to fit optional context.
- Cache optimization must never raise untrusted content to a higher trust channel.
- The same inputs must produce the same prompt ordering and hashes.
- Context pressure must be measurable by source; “unknown” is acceptable only when the provider does not report a value.
- Compaction remains invisible to the user and must not be described as loss of task memory.
- Prompt manifests must redact secrets and must not store full sensitive prompt bodies by default.

## 5. API Contract (if applicable)

No public end-user API is required. The internal run artifact contract is:

**Artifact/event:** `prompt_manifest`

```json
{
  "runId": "run-01J...",
  "model": "provider/model",
  "contextWindowTokens": 200000,
  "budgets": {
    "systemPromptTokens": 18000,
    "toolSchemaTokens": 7000,
    "mediaTokens": 3000,
    "outputReserveTokens": 8192,
    "effectiveHistoryTokens": 163808
  },
  "prefixes": {
    "stableHash": "sha256:...",
    "dynamicHash": "sha256:..."
  },
  "sections": [
    {
      "contributorId": "base-agent",
      "cacheTier": "static",
      "priority": "safetyInvariant",
      "trust": "system",
      "chars": 4210,
      "estimatedTokens": 1100,
      "hash": "sha256:...",
      "decision": "included"
    },
    {
      "contributorId": "repo-orientation",
      "cacheTier": "dynamic",
      "priority": "orientation",
      "trust": "workspaceTrusted",
      "chars": 1200,
      "estimatedTokens": 320,
      "hash": "sha256:...",
      "decision": "truncated",
      "reason": "over_budget"
    }
  ],
  "cache": {
    "readTokens": null,
    "writeTokens": null,
    "reporting": "unknown"
  }
}
```

If a diagnostic endpoint is later added, it must be admin/owner-only and redact prompt bodies by default.

## 6. Acceptance Criteria

- [ ] **Given** identical contributor outputs and identical run inputs **when** the prompt is composed twice **then** section ordering, allocation, and stable-prefix hashes are identical.
- [ ] **Given** optional contributors that exceed the total budget **when** allocation runs **then** lower-priority optional sections are omitted/degraded before user instructions or mandatory safety sections.
- [ ] **Given** mandatory content exceeding even the safety budget **when** allocation runs **then** composition fails with a typed configuration error rather than silently dropping it.
- [ ] **Given** a model fallback to a smaller context window **when** routing changes **then** the context-window coordinator recomputes effective history budget and compaction behavior before the next provider call.
- [ ] **Given** a provider that reports cache usage **when** the run finishes **then** the manifest stores reported cache read/write tokens without inventing missing values.
- [ ] **Given** an untrusted workspace instruction file **when** it conflicts with a higher-trust admin/user constraint **then** the higher-trust constraint wins and the manifest records the trust source.
- [ ] **Given** large user edits **when** prompt pressure exists **then** active user-edit notes are retained ahead of passive repo orientation/heuristics within policy constraints.
- [ ] **Given** large image attachments **when** context pressure is evaluated **then** media pressure is represented in telemetry and can trigger the existing compaction path.
- [ ] **Given** a low-priority contributor added later **when** golden tests run **then** existing stable section order and hash remain unchanged.
- [ ] **Given** `extend_context` use near the hard window **when** the extension is granted **then** it is capped by the provider/model hard window and recorded as an emergency extension.
- [ ] **Given** skill rehydration after compaction **when** the projected window is built **then** rehydrated skill content remains in the compaction summary message rather than moving into the system prompt.
- [ ] **Given** secrets in instruction or memory content **when** the manifest is written **then** only hashes/sizes/metadata are persisted, not sensitive bodies.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Exact budget boundary | total equals budget | deterministic inclusion according to policy; no floating-point drift |
| Empty contributor output | contributor returns no sections | no empty headings/whitespace; manifest omission reason recorded |
| Duplicate memory/wiki text | same text in two contributors | deduplicate or mark duplicate reference deterministically |
| Provider reports no cache usage | usage fields absent | `reporting: unknown`; no zero fabricated as a hit/miss |
| Unknown model context window | unmapped model id | conservative default and admin-visible warning/manifest flag |
| Malformed instruction frontmatter | invalid scoped rule | ignored with warning; fail closed for trust elevation |

## 7. Task Plan (agent execution)

- [ ] **T1 — Discovery:** inventory all contributors, their order/cache tier/caps/trust assumptions, and all prompt-affecting configuration keys.
- [ ] **T2 — Contracts:** implement contributor policy/section/manifest contracts with backward-compatible adapters.
- [ ] **T3 — Budgeter:** implement deterministic allocation/eviction and unit tests.
- [ ] **T4 — Composition integration:** integrate budgeter into `ChatPipeline` while preserving current output for a baseline golden test where feasible.
- [ ] **T5 — Context-window coordinator:** connect model capabilities, tool schemas, media, output reserve, and compaction thresholds.
- [ ] **T6 — Manifest/telemetry:** emit per-run manifest and provider cache outcomes when available.
- [ ] **T7 — Instruction trust consolidation:** map hierarchical/path-scoped instruction behavior into explicit precedence and tests.
- [ ] **T8 — Compaction integration:** pass effective budgets into existing compaction paths and add pressure-cause telemetry.
- [ ] **T9 — Documentation:** document contributor authoring rules, cache rules, budget config keys, and trust model.
- [ ] **T10 — Validation/PR:** run required build/tests and open implementation PR only after spec approval.

**7.1 Validation strategy by type/stack**

| Type / Stack | Required evidence |
|---|---|
| .NET backend | NUnit unit tests for allocation, precedence, hash stability, fallback recompute, manifest generation; integration tests through ChatPipeline/run preparation; minimum 80% coverage for new/changed logic. |
| Provider integration | Fake-provider contract tests for cache usage reporting and absent reporting. |
| Docs | Contributor authoring documentation updated; no secrets in examples. |
| Refactor | Existing prompt golden behavior either preserved intentionally or migration differences explicitly approved and pinned by new golden tests. |

## 8. Organization Guardrails (mandatory)

- Do not commit directly to `main`; use an implementation branch and PR.
- Do not modify `.github/workflows/` without explicit human review.
- Do not commit secrets or real user prompt content in fixtures.
- Workspace/user instructions must never override system/admin safety constraints.
- XML documentation is required for new public APIs.
- Preserve existing hierarchical instruction opt-in protections for workspace agents/content.

## 9. Definition of Done

> To be completed only during implementation after this Draft is reviewed and approved.

- [ ] All requirements RF-001 through RF-010 implemented.
- [ ] All acceptance criteria covered by passing tests or documented validation evidence.
- [ ] Golden prompt manifests deterministic across repeated runs.
- [ ] Compaction integration preserves existing summary/todo/user-record/skill-rehydration behavior.
- [ ] Cache telemetry never fabricates unreported provider data.
- [ ] `dotnet build` and relevant `dotnet test` suites pass locally.
- [ ] Documentation updated.
- [ ] PR opened from an implementation branch after approval.

## Open Questions / Pending Ambiguity

- **Exact budget ratios:** proposed initial reserves are system prompt ≤25% of context window, tool schemas ≤10%, output reserve model-specific, and a 5–10% safety margin; final values should be validated with real traces.
- **Token counting:** initial implementation may continue chars/4 estimation where provider tokenizers are unavailable, but the manifest must label it as estimated.
- **Diagnostic exposure:** whether prompt manifests are visible to chat owners in UI or only exported through admin/OpenTelemetry artifacts. Proposed default: artifact first, UI later.

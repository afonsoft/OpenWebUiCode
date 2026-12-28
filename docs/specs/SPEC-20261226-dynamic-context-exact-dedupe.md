# SPEC-20261226-dynamic-context-exact-dedupe

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `dynamic-context-exact-dedupe` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798261347-dynamic-context-dedupe` |
| Ticket | `roadmap phase 2 item #11 / spec-02 RF-008` |
| Status | `Done` |

## 1. User Story

**As a** workspace operator running agents with finite context windows
**I want** exact duplicate dynamic prompt context to be deduplicated deterministically by the central prompt budgeter
**So that** repeated memory/wiki/repo/context text does not consume budget twice, higher-priority or mandatory copies win predictably, and the manifest explains omissions without exposing prompt content.

**Problem context:**

Dynamic contributors are independent and can emit the same memory, orientation, file or reference text in more than one section. `PromptBudgeter` currently allocates every section independently: exact duplicates consume budget repeatedly and, when scarce, can crowd out unique higher-value context. There is no structured decision reason that distinguishes redundancy from ordinary budget exhaustion. Fuzzy/semantic dedupe is intentionally not part of this slice because it requires similarity policy and false-positive control.

## 2. Scope

**In scope:**

- Canonical exact-duplicate detection inside `PromptBudgeter` for dynamic prompt sections.
- Canonicalization limited to Unicode-neutral text handling already present in .NET strings plus line-ending normalization (`CRLF`/`CR` → `LF`) and outer whitespace trim; comparison remains case-sensitive and preserves internal whitespace.
- Deterministic winner selection using the existing allocation ordering: priority, trust, contributor order, contributor id and section index. A mandatory/never-evict duplicate must win over optional duplicates because it cannot be removed.
- Non-mandatory losing duplicates receive zero allocation, decision `Omitted` and a new content-free reason `DuplicateContext`; they do not consume prompt budget.
- Dynamic duplicate sections can be deduplicated even when the total budget is sufficient.
- Byte-identical behavior when there are no canonical duplicates.
- Regression coverage for winner precedence, mandatory duplicates, whitespace/line-ending canonicalization, static-tier exclusion, budget accounting, materialization/emission order and content-free manifest metadata.
- Bilingual operator documentation for the exact/canonical dedupe contract.

**Out of scope:**

- Fuzzy, semantic, embedding-based or approximate dedupe.
- Rewriting surviving sections with cross-reference markers.
- Changing contributor priority/trust/cache-tier metadata.
- Deduplicating user message attachments or provider conversation history.
- Deduplicating static mandatory safety sections or removing mandatory/never-evict content.
- Lazy/path-scoped tool-output instruction budgeting, media attachment token estimation, provider wire changes, migrations, workflows, dependencies, environment variables or remote/sandbox execution.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):

The deterministic implementation belongs in `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgeter.cs`, because allocation already sees every budgeted section with priority/trust/order metadata and returns content-free decisions. `PromptAllocationReason` lives in `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgetContracts.cs`. Materialization already omits sections with zero allocation and preserves contributor-emission order in `src/OpenWebUI.Api/Completions/ChatPipeline.PromptBudget.cs`, so no API composition rewrite is expected.

The pre-pass must run after input validation and before mandatory-budget accounting. It marks only dynamic duplicate losers as omitted; ordinary mandatory overflow behavior and all existing allocation policies remain unchanged. Winner selection uses the same ordering as allocation. If a mandatory/never-evict section is canonical-identical to optional dynamic sections, the mandatory section is the survivor regardless of its later priority position because removing it is forbidden.

**Files to read before implementing:**

- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `docs/sdd/specs/spec-02-prompt-and-context-engine.md` (RF-008)
- `docs/specs/SPEC-20261225-prompt-budget-enforcement.md`
- `docs/specs/SPEC-20261226-project-instruction-budget-sections.md`
- `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgeter.cs`
- `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgetContracts.cs`
- `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgetMaterializer.cs`
- `src/OpenWebUI.Api/Completions/ChatPipeline.PromptBudget.cs`
- `tests/OpenWebUI.Api.Tests/PromptBudgeterTests.cs`
- `tests/OpenWebUI.Api.Tests/PromptBudgetEnforcementTests.cs`
- `docs/en/AGENT-FEATURES.md` · `docs/pt/RECURSOS-AGENTE.md`

**Files to create or modify:**

```text
.specs/SPEC-20261226-dynamic-context-exact-dedupe.md
src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgeter.cs
src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgetContracts.cs
tests/OpenWebUI.Api.Tests/PromptBudgeterTests.cs
tests/OpenWebUI.Api.Tests/PromptBudgetEnforcementTests.cs
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

## 4. Requirements

### RF-001: Canonical exact-duplicate detection

- **Description:** The allocator must detect exact duplicate dynamic sections after a narrow canonicalization step.
- **Rules:**
  - Normalize line endings to `\n` and trim leading/trailing whitespace before comparison.
  - Comparison is ordinal/case-sensitive and does not collapse internal whitespace or ignore punctuation.
  - Empty canonical content is ignored by the dedupe pre-pass.
  - Only `PromptCacheTier.Dynamic` sections participate; static sections are never deduplicated in this slice.
- **Input → Output:** two dynamic sections whose content differs only by outer whitespace or line-ending style → one canonical duplicate group.

### RF-002: Deterministic survivor and loser decisions

- **Description:** Each duplicate group must have one deterministic survivor and content-free loser metadata.
- **Rules:**
  - Survivor selection follows `(priority asc, trust asc, contributor order asc, contributor id ordinal, section index asc)` among eligible duplicates.
  - If any group member is mandatory/never-evict, the first such member in that ordering is the survivor because mandatory content cannot be dropped.
  - Non-mandatory losers are marked omitted before budget allocation, receive zero allocated chars and reason `DuplicateContext`, and are never reconsidered by minimum allocation, expansion or catalog fallback.
  - Mandatory/never-evict members are never removed by dedupe; if multiple mandatory copies exist, they all remain subject to existing mandatory accounting.
  - Emitted prompt order is unchanged; only loser materialization is suppressed.
- **Input → Output:** duplicate lower-priority section + higher-priority survivor → loser omitted with zero budget consumption and structural manifest reason.

### RF-003: No-regression accounting and observability

- **Description:** Dedupe must improve accounting without changing behavior when no duplicates exist.
- **Rules:**
  - OriginalChars continues to count all input sections; AllocatedChars excludes duplicate losers.
  - Sections without canonical duplicates follow existing allocation behavior byte-for-byte.
  - Prompt manifests/diagnostics include only hashes, lengths, priorities, trust, decisions and reason codes; no prompt body, file body, secret or provider payload is added.
  - Dedupe behavior is deterministic across repeated runs with identical inputs.
- **Input → Output:** identical inputs → identical survivor/loser decisions and hashes; no-duplicate input → byte-identical prompt output.

### RF-004: Documentation

- **Description:** Operators must understand the exact/canonical boundary of this dedupe slice.
- **Rules:**
  - English and Portuguese docs state that dedupe is exact after line-ending/outer-whitespace canonicalization, applies only to dynamic prompt sections, never removes mandatory/never-evict content and is not fuzzy/semantic matching.
- **Input → Output:** docs diff in pt-BR/en-US with equivalent operational meaning.

## 5. API Contract (if applicable)

Not applicable. No public API, endpoint, migration or environment variable changes.

## 6. Acceptance Criteria

- [x] **Given** two identical dynamic sections with different priorities **when** allocation runs **then** the higher-priority section survives and the lower-priority duplicate is omitted with `DuplicateContext` even under an ample budget.
- [x] **Given** duplicate content differing only by line endings and outer whitespace **when** allocation runs **then** canonical dedupe treats the sections as duplicates while case/internal whitespace differences remain distinct.
- [x] **Given** an optional duplicate and a mandatory/never-evict duplicate **when** allocation runs **then** the mandatory/never-evict copy survives and the optional copy is omitted.
- [x] **Given** two mandatory/never-evict duplicates **when** allocation runs **then** neither is removed by dedupe and existing mandatory accounting still applies.
- [x] **Given** duplicate static-tier content **when** allocation runs **then** this slice does not dedupe it.
- [x] **Given** no canonical duplicates **when** composition runs twice **then** output and allocation are byte-identical to the existing behavior.
- [x] **Given** duplicate losers in enforced composition **when** output is materialized **then** losers do not appear, survivors remain in original emission order and unique following sections are not reordered.
- [x] **Given** manifest diagnostics for duplicate losers **when** serialized **then** they contain hashes/lengths/reason codes only and no instruction or memory body.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Empty/whitespace-only dynamic sections | canonical empty | ignored by dedupe; existing behavior applies |
| Same text repeated three times | one group | exactly one deterministic survivor |
| Same text but different casing | case differs | not duplicates |
| Duplicate catalog fallback content | loser has catalog | loser remains omitted; no fallback consumes budget for redundant content |
| Exact budget boundary after dedupe | winner plus unique sections exactly fit | included without artificial overflow |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery:** confirm current allocator/materializer behavior and absence of dedupe logic.
- [x] **T2 — Allocator tests red:** add failing tests for canonical grouping, survivor precedence, mandatory behavior, static exclusion, no-duplicate parity and manifest metadata.
- [x] **T3 — Allocator implementation:** add `DuplicateContext`, pre-pass marking and skip logic with minimal changes.
- [x] **T4 — Composition integration regression:** add enforced-composition coverage proving materialization/emission behavior.
- [x] **T5 — Documentation:** update pt-BR/en-US operator docs.
- [x] **T6 — Verification:** run focused tests, broad affected regression, Release build, docs/client/spec guards; fix regressions.
- [x] **T7 — Done + PR:** complete DoD, open the PR and merge only when green.

**7.1 Validation strategy by type/stack**

.NET: unit tests for allocator grouping/decisions/accounting and integration tests through enforced composition; broad prompt regressions plus Release build. Drift guards: `check-spec-status.py`, `check-docs-parity.py`, `check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py` when applicable.

## 8. Organization Guardrails (mandatory)

- Never commit directly to `main`; use the implementation branch and PR flow.
- Do not modify `.github/workflows/` without explicit human review.
- Do not log or commit secrets, tokens, `.env`, SQLite databases or prompt bodies.
- Do not implement fuzzy/semantic matching, cross-reference rewriting, media token estimation, lazy/path-scoped central budgeting or provider wire changes in this slice.
- Pure allocation logic remains in Infrastructure; prompt composition stays in API composition contributors; no business logic in endpoints.
- Logs/telemetry/manifests must remain content-free.

## 9. Definition of Done

- [x] All requirements (section 4) implemented.
- [x] All acceptance criteria (section 6) covered by passing tests or equivalent validation evidence.
- [x] Edge cases handled.
- [x] Release build and focused/broad tests pass locally; CI/coverage/Qodana are green before merge or post-merge fix-forward is opened.
- [x] Guardrails in section 8 respected.
- [x] Logs/telemetry contain no PII/tokens/secrets/prompt bodies.
- [x] pt-BR and en-US documentation are updated consistently.

**Next action after DoD is complete:** open the PR, merge only when green, validate integrated `main`, then archive this SPEC in a separate bookkeeping PR.

## Delivered

Implemented in PR [#1110](https://github.com/afonsoft/OpenWebUiCode/pull/1110), squash-merged as `c03d7ed2f1ee512280c4736fb2e8991624a88bb7` (`feat: dedupe exact dynamic prompt context`). The first Qodana round found two test-only redundant-default-argument findings; they were corrected in the same PR before merge, after which Qodana and Devin Review were clean.

Local validation before the implementation PR: Release `--no-incremental` build clean with 0 warnings/0 errors; prompt/SkillDiscovery regression 311/311 green; documentation/client/SPEC guards green.

Authoritative post-merge validation of integrated `main` commit `c03d7ed2f1ee512280c4736fb2e8991624a88bb7` completed with 26 checks passing, 0 failing and only the expected `PR test policy` skipped, including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, `Coverage Baseline Ratchet`, Qodana, CodeQL, Trivy, SonarQube, secret scan, client validation, visual smoke, axe-core and real-provider chat E2E. Independent Devin Review/child review remained unavailable because prior attempts in this organization returned HTTP 402 trial/quota exhaustion; this is recorded as an availability limitation, not as a review pass.

## Open Questions / Pending Ambiguity

- None.

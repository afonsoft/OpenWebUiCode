# SPEC-20261226-project-instruction-budget-sections

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `project-instruction-budget-sections` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798305000-instruction-trust-precedence` |
| Ticket | `roadmap phase 2 item #11 / spec-02 RF-007` |
| Status | `Done` |

## 1. User Story

**As a** workspace operator relying on repository instructions
**I want** project instruction files to be loaded as deterministic, individually budgeted prompt sections with explicit trust-aware allocation precedence
**So that** one oversized or lower-trust instruction file cannot consume the whole project-instruction budget, higher-trust instructions win predictably under pressure, and prompt manifests explain which section was truncated or omitted without exposing content.

**Problem context:**

`RepoBindingContributor` currently concatenates root `AGENTS.md`/`CLAUDE.md`, global rules, harness markdown files and `README.md` into one `<project_instructions>` string. The central budgeter therefore sees the entire instruction bundle as a single all-or-nothing section. `SkillDiscoveryService.LoadProjectInstructions` also reads each markdown file fully before applying only the aggregate 48 KiB budget, so a single very large file can crowd out every later instruction file before the central allocator runs. The allocator sorts by priority but not by trust, leaving the documented precedence (`system/runtime > admin/org > user > workspace trusted > workspace untrusted > external/tool output`) only implicit when sections share the same priority.

## 2. Scope

**In scope:**

- Trust-aware deterministic allocation ordering inside `PromptBudgeter`: priority first, then trust level, then the existing contributor order/id/section-index tie-breakers.
- Structured loading of eager project instruction files with stable source ordering, path deduplication, individual 16 KiB file cap and existing 48 KiB aggregate cap.
- Emission of each eager instruction file as its own prompt-budget section from `RepoBindingContributor`, while keeping the repository-binding orientation section first.
- `TruncateTail` eviction for these workspace instruction sections so the central budgeter can preserve bounded prefixes instead of dropping the whole bundle.
- Deterministic self-contained `<project_instructions source="...">` wrappers that identify the source path without copying content into telemetry.
- Regression coverage for allocation precedence, per-file/aggregate caps, path-scoped-rule exclusion, symlink/dedupe behavior, byte ordering when everything fits, enforced per-section truncation/omission, and manifest metadata that remains content-free.
- Bilingual operator documentation for the precedence contract and caps.

**Out of scope:**

- A new user-facing repository/instruction trust approval UX or persistent trust store. Binding a repository remains the existing explicit opt-in boundary for workspace instructions in this slice.
- Lazy/path-scoped instruction injection into tool outputs. That post-prompt channel cannot be preallocated by the initial system-prompt budgeter and remains a later slice.
- Exact provider tokenization, remote/sandbox execution, changes to hooks, MCP, provider wire format, migrations, workflows, dependencies or environment variables.
- Dynamic-context semantic deduplication across memory/wiki/orientation contributors.
- Rewriting instruction-file content or changing hook trust semantics.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):

The pure allocation ordering changes in `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgeter.cs`. Project instruction discovery changes in `src/OpenWebUI.Infrastructure/Services/SkillDiscoveryService.cs`, which currently exposes only concatenated text. Prompt emission changes in `RepoBindingContributor` inside `src/OpenWebUI.Api/Completions/Contributors/SystemPromptContributors.cs`; because every string returned by a contributor already becomes an indexed `PromptBudgetSection`, returning one string per instruction file makes the existing enforcement seam allocate them independently without a new infrastructure abstraction.

The existing static-before-dynamic prompt ordering is unchanged. Workspace instruction sections remain static cache-tier content and keep `PromptPriority.WorkspaceInstruction` plus `PromptTrustLevel.WorkspaceTrusted` because repository binding is the existing explicit opt-in. The allocation ordering change affects only which sections receive scarce budget first; it does not reorder the emitted prompt.

**Files to read before implementing:**

- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `docs/sdd/specs/spec-02-prompt-and-context-engine.md` (RF-007)
- `docs/specs/SPEC-20261225-prompt-budget-enforcement.md`
- `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgeter.cs`
- `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgetContracts.cs`
- `src/OpenWebUI.Infrastructure/Services/SkillDiscoveryService.cs`
- `src/OpenWebUI.Infrastructure/Services/HierarchicalContextService.cs`
- `src/OpenWebUI.Api/Completions/Contributors/SystemPromptContributors.cs`
- `tests/OpenWebUI.Api.Tests/PromptBudgeterTests.cs`
- `tests/OpenWebUI.Api.Tests/PromptBudgetEnforcementTests.cs`
- `tests/OpenWebUI.Api.Tests/RepoSkillEndpointsTests.cs`
- `docs/en/AGENT-FEATURES.md` · `docs/pt/RECURSOS-AGENTE.md`

**Files to create or modify:**

```text
.specs/SPEC-20261226-project-instruction-budget-sections.md
src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgeter.cs
src/OpenWebUI.Infrastructure/Services/SkillDiscoveryService.cs
src/OpenWebUI.Api/Completions/Contributors/SystemPromptContributors.cs
tests/OpenWebUI.Api.Tests/PromptBudgeterTests.cs
tests/OpenWebUI.Api.Tests/PromptBudgetEnforcementTests.cs
tests/OpenWebUI.Api.Tests/RepoSkillEndpointsTests.cs
tests/OpenWebUI.Api.Tests/ProjectInstructionBudgetTests.cs
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

## 4. Requirements

### RF-001: Trust-aware allocation precedence

- **Description:** `PromptBudgeter` must make the documented trust precedence executable when sections have the same priority.
- **Rules:**
  - Sort allocation candidates by `(priority asc, trust asc, contributor order asc, contributor id ordinal, section index asc)`.
  - Lower numeric trust values win first: System, Admin, User, WorkspaceTrusted, WorkspaceUntrusted, External.
  - Do not reorder emitted prompt sections; this ordering governs allocation only.
  - Existing priority-first behavior and deterministic tie-breakers remain unchanged.
- **Input → Output:** same-priority sections with different trust levels + scarce budget → higher-trust section is expanded before lower-trust section.

### RF-002: Structured eager instruction-file loading

- **Description:** Project instruction discovery must produce structured file entries rather than only one concatenated string.
- **Rules:**
  - Preserve the existing source order: root `AGENTS.md`, root `CLAUDE.md`, non-path-scoped `.cursor/rules/*.md`, non-path-scoped `.claude/rules/*.md`, `.agents/*.md`, `.claude/*.md`, then `README.md`.
  - Preserve deduplication by resolved path and the existing symlink/reparse-point avoidance.
  - Skip rules with a non-empty `paths:` frontmatter from eager loading, preserving the current lazy/path-scoped behavior.
  - Cap each file at 16 KiB before adding header/wrapper overhead and keep the existing 48 KiB aggregate instruction budget.
  - Never throw for missing, unreadable or malformed files; omit those files deterministically.
- **Input → Output:** workspace path → ordered `ProjectInstructionFile` entries with relative path, content and truncation metadata.

### RF-003: Individually budgeted instruction sections

- **Description:** `RepoBindingContributor` must expose every eager instruction file as an independent prompt-budget section.
- **Rules:**
  - Repository-binding orientation remains the first returned section.
  - Each instruction file is returned as one self-contained `<project_instructions source="relative/path">` section in the structured loader order.
  - The contributor uses `PromptPriority.WorkspaceInstruction`, `PromptTrustLevel.WorkspaceTrusted`, static cache tier and `PromptEvictionPolicy.TruncateTail`.
  - Empty or whitespace-only entries are omitted.
  - If the budget is sufficient, output ordering is stable across repeated composition and follows binding orientation then instruction-file source order.
  - If the budget is scarce, the central allocator may truncate or omit individual file sections independently; no fallback concatenated mega-section may bypass that decision.
- **Input → Output:** bound workspace with instruction files + effective prompt budget → ordered materialized sections with per-file allocation decisions.

### RF-004: Safe observability and documentation

- **Description:** Operators must be able to verify the contract without prompt-content leakage.
- **Rules:**
  - Prompt manifest entries distinguish sections by contributor id, order and section index; they must not include instruction content or paths beyond the existing relative source already embedded in the prompt section hash/metadata contract.
  - Logs/telemetry continue to use hashes, lengths, decision and reason codes only.
  - English and Portuguese docs state the trust/allocation precedence, individual 16 KiB file cap, aggregate 48 KiB eager cap and lazy/path-scoped exclusion.
- **Input → Output:** enforced composition → manifest/documentation with structural metadata only.

**Business rules / invariants:**

- Higher-trust content never loses budget to same-priority lower-trust content merely because of contributor registration order.
- Trust classification must never be raised automatically for external/tool output.
- Project instruction content remains model guidance, never executable permission.
- Binary/file payloads, secrets and instruction bodies are never copied into logs, telemetry or exception metadata.

## 5. API Contract (if applicable)

Not applicable. No public API, endpoint, migration or environment variable changes.

## 6. Acceptance Criteria

- [x] **Given** two same-priority sections where the trusted workspace section appears later in contributor order **when** budget is scarce **then** the trusted workspace section receives allocation before the external section while final emission order remains unchanged.
- [x] **Given** root `AGENTS.md`, `CLAUDE.md`, non-scoped rules and README **when** project instructions load **then** entries preserve the documented source order and each file appears at most once.
- [x] **Given** one instruction file larger than 16 KiB followed by a small file **when** instructions load **then** the first entry is marked/bounded as truncated and the small file still appears within the aggregate cap.
- [x] **Given** a rule with `paths:` frontmatter **when** eager project instructions load **then** that rule is absent from the eager entries.
- [x] **Given** multiple instruction files in a bound workspace and an adequate prompt budget **when** composition runs twice **then** binding orientation and file sections have deterministic ordering and identical content.
- [x] **Given** multiple instruction files and a tight prompt budget **when** enforcement runs **then** allocation decisions apply per file rather than dropping the entire instruction bundle as one section.
- [x] **Given** an unreadable/missing instruction file **when** loading runs **then** loading succeeds without that file and without an exception.
- [x] **Given** enforced composition **when** manifest diagnostics are inspected **then** only hashes, lengths, priorities, trust, decisions and reason codes are present; no instruction body or secret sentinel appears.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Duplicate file through `.agents` and `.claude` symlink/layout | same resolved path | first occurrence in documented order wins; no duplicate section |
| Empty instruction file | zero-byte or whitespace markdown | omitted |
| Aggregate cap exhausted | many small files | later files omitted deterministically |
| File exactly at individual cap | 16 KiB content | included without artificial truncation marker |
| Missing repository binding | no bound repo/workdir | no project instruction sections |
| Additional system messages | request merge behavior | unchanged |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery:** read the files in section 3 and confirm current loader/contributor/test behavior.
- [x] **T2 — Allocation precedence:** add failing trust-tiebreaker tests, implement the ordering change, then refactor.
- [x] **T3 — Structured loader:** add failing loader tests for order/caps/dedupe/scoped-rule exclusion, implement structured entries while keeping the legacy concatenating API as a compatibility wrapper if still needed.
- [x] **T4 — Contributor emission:** add failing pipeline tests for independent sections and deterministic ordering, implement `RepoBindingContributor` emission and `TruncateTail` metadata.
- [x] **T5 — Documentation:** update pt-BR/en-US operator docs with precedence, caps and trust boundary.
- [x] **T6 — Verification:** run focused tests, broad affected regression, Release build, docs/client/spec guards; fix regressions.
- [x] **T7 — Done + PR:** complete DoD, set implementation bookkeeping state appropriately, open the PR and merge only when green.

**7.1 Validation strategy by type/stack**

.NET: unit tests for allocation and loader rules; integration tests for `ChatPipeline` enforcement; focused regression plus Release build. CI coverage gate must pass. Drift guards: `check-spec-status.py`, `check-docs-parity.py`, `check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py` when applicable.

## 8. Organization Guardrails (mandatory when provided)

- **Branches:** never commit directly to `main`; use the SPEC branch and PR flow.
- **Workflows:** do not modify `.github/workflows/` without human review.
- **Security:** do not log or commit secrets, tokens, `.env`, SQLite databases or prompt bodies.
- **Scope:** do not implement lazy/path-scoped central budgeting, a new trust UX/store, dynamic dedupe, MCP/remote execution or provider wire changes in this slice.
- **Architecture:** pure allocation logic remains in Infrastructure; prompt composition stays in API composition contributors; no business logic in endpoints.
- **Validation:** all tests and required guards must pass before merge.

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

Implemented in PR [#1108](https://github.com/afonsoft/OpenWebUiCode/pull/1108), squash-merged as `09db8ad97b516672a90b72eab553692f8e4e3788` (`feat: budget project instruction sections`). The first Qodana round found eight test-only findings; they were corrected in the same PR before merge, after which Qodana and Devin Review were clean.

Local validation before the implementation PR: Release `--no-incremental` build clean with 0 warnings/0 errors; prompt/SkillDiscovery regression 301/301 green; focused instruction/budget regression 12/12 green; after the Qodana test-only cleanup, the affected focused regression remained green (10/10); documentation/client/SPEC guards green.

Authoritative post-merge validation of integrated `main` commit `09db8ad97b516672a90b72eab553692f8e4e3788` completed with 26 checks passing, 0 failing and only the expected `PR test policy` skipped, including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, `Coverage Baseline Ratchet`, Qodana, CodeQL, Trivy, SonarQube, secret scan, client validation, visual smoke, axe-core and real-provider chat E2E. Independent Devin Review/child review remained unavailable because prior attempts in this organization returned HTTP 402 trial/quota exhaustion; this is recorded as an availability limitation, not as a review pass.

## Open Questions / Pending Ambiguity

- None.

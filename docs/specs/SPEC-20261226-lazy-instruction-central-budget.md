# SPEC-20261226-lazy-instruction-central-budget

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `lazy-instruction-central-budget` |
| Type | `Refactor` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798278000-lazy-instruction-budget` |
| Ticket | `roadmap phase 2 residual / spec-02 RF-007` |
| Status | `Done` |

## 1. User Story

**As a** maintainer of the prompt/context control plane
**I want** lazy path-scoped workspace instructions allocated through the central prompt budgeter instead of ad-hoc aggregate string slicing
**So that** hierarchical instruction enforcement follows the same deterministic truncation/omission policy as the rest of the prompt engine, nearest-first specificity is explicit, and operators can tune the caps without changing prompt safety behavior.

**Problem context:**

`HierarchicalContextService` intentionally injects nested/path-scoped instructions lazily into tool output after prompt composition. That channel still applies only local constants (`4 KiB` per file, `8 KiB` aggregate) and slices the final aggregate string manually. `spec-02` RF-007 requires instruction files to be capped individually and in aggregate by the central budgeter, not only local constants. The same blueprint requires nearest-first path specificity, while the current nested-file emission is outermost-first.

## 2. Scope

**In scope:**

- Route lazy instruction candidate blocks through `PromptBudgeter` and `PromptBudgetMaterializer` for aggregate allocation/truncation/omission.
- Preserve lazy injection after prompt composition; do not eagerly inject path-scoped rules into the initial system prompt.
- Preserve path extraction, glob matching, workspace confinement, symlink rejection, malformed-frontmatter fallback behavior and per-run file dedupe.
- Correct nested `AGENTS.md`/`CLAUDE.md` ordering to nearest-first specificity and update the affected regression/documentation.
- Expose persisted config keys for the lazy per-file and aggregate character caps, with existing defaults (`4096` and `8192`) and safe clamps.
- Regression coverage for default compatibility, custom caps, central truncation/omission, deterministic repeated input, ordering, dedupe and path safety.
- Bilingual operator documentation for lazy budget keys, central allocation boundary and nearest-first ordering.

**Out of scope:**

- Moving lazy instructions into the initial prompt or changing provider wire format.
- Full semantic conflict resolution between instruction texts; ordering and trust metadata are structural only.
- New UI, migrations, workflows, dependencies, environment variables, sandbox/remote execution or diagnostics endpoints.
- Copying instruction bodies, paths, tool output or secrets into logs/telemetry/manifests.
- Changing eager root/global instruction loading except where docs must distinguish it from the lazy channel.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):

`src/OpenWebUI.Infrastructure/Services/HierarchicalContextService.cs` owns lazy discovery and injection. It can consume Infrastructure's existing `PromptBudgeter`/`PromptBudgetMaterializer` directly. `ConfigService` is already an Infrastructure service and can be injected optionally so existing direct test construction remains source-compatible. `ToolExecutor` continues prepending the resulting lazy block to builtin tool output unchanged.

**Files to read before implementing:**

- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `docs/sdd/specs/spec-02-prompt-and-context-engine.md` (RF-007)
- `docs/specs/SPEC-20261226-project-instruction-budget.md`
- `src/OpenWebUI.Infrastructure/Services/HierarchicalContextService.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgeter.cs`
- `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgetMaterializer.cs`
- `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgetContracts.cs`
- `tests/OpenWebUI.Api.Tests/HierarchicalContextTests.cs`
- `docs/en/AGENT-FEATURES.md` · `docs/pt/RECURSOS-AGENTE.md`

**Files to create or modify:**

```text
.specs/SPEC-20261226-lazy-instruction-central-budget.md
src/OpenWebUI.Infrastructure/Services/HierarchicalContextService.cs
tests/OpenWebUI.Api.Tests/HierarchicalContextTests.cs
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

## 4. Requirements

### RF-001: Central aggregate allocation

- **Description:** Lazy instruction candidates must be allocated by the central prompt budgeter.
- **Rules:**
  - Each selected instruction file becomes one `PromptBudgetSection` with `WorkspaceInstruction` priority, workspace trust metadata, dynamic cache tier and `TruncateTail` eviction.
  - Allocation accounts for the blank-line separator between materialized blocks; emission order remains the deterministic discovery order.
  - Omitted blocks are not emitted; truncated blocks are materialized by `PromptBudgetMaterializer`.
  - No allocation result copies instruction content into metadata.
- **Input → Output:** candidate instruction blocks + aggregate budget → centrally allocated lazy injection block.

### RF-002: Configurable caps with compatible defaults

- **Description:** Operators must be able to tune lazy instruction caps while current defaults remain unchanged.
- **Rules:**
  - `prompt_budget:instruction_file_max_chars` defaults to `4096`, clamped to `512..32768`.
  - `prompt_budget:lazy_instruction_chars` defaults to `8192`, clamped to `1024..65536`.
  - Caps are read for each injection attempt, preserving runtime config updates.
  - Missing/invalid config falls back to defaults through the existing `ConfigService` contract.
  - No environment variables are introduced.

### RF-003: Nearest-first specificity

- **Description:** Nested hierarchical instruction files must be emitted nearest-first.
- **Rules:**
  - For a touched file, innermost ancestor `AGENTS.md`/`CLAUDE.md` appears before outer ancestors.
  - Within the same directory, `AGENTS.md` precedes `CLAUDE.md` as before.
  - The workspace root is not repeated because root instructions already belong to the eager/static channel.
  - Path-scoped rule files retain deterministic path/name ordering after hierarchical candidates unless existing behavior proves otherwise.
- **Input → Output:** touched workspace path → nearest-first lazy instruction order.

### RF-004: Preserve lazy safety/dedupe boundary

- **Description:** Central budgeting must not weaken workspace confinement or lazy injection semantics.
- **Rules:**
  - Pseudo-paths, traversal, outside paths, symlink instruction files and IO failures remain ignored.
  - A file is still injected at most once per scoped service/run even if omitted by budget.
  - Lazy content stays inside `<path_scoped_instructions>` in tool output and is never executed or emitted in the initial prompt.
  - No content/path/tool output is logged or persisted by this slice.

## 5. API Contract (if applicable)

Not applicable. No public endpoint, migration, provider wire or environment variable changes. New persisted config keys are internal operator configuration only:

| Key | Default | Clamp |
| --- | ---: | --- |
| `prompt_budget:instruction_file_max_chars` | `4096` | `512..32768` |
| `prompt_budget:lazy_instruction_chars` | `8192` | `1024..65536` |

## 6. Acceptance Criteria

- [x] **Given** a nested touched path **when** both parent and child instruction files exist **then** the child/nearest instruction appears before the parent instruction.
- [x] **Given** small instruction files under default caps **when** injection is built **then** wrapper shape, ordering, blank-line separation and content match the pre-existing output contract except nearest-first ordering.
- [x] **Given** multiple large instruction files **when** the aggregate budget is scarce **then** central allocation truncates/omits deterministically within the configured aggregate budget instead of manual final-string slicing.
- [x] **Given** custom per-file/aggregate caps **when** injection is built twice **then** both runs use the configured values deterministically.
- [x] **Given** repeated identical candidates **when** injection is built **then** ordering and truncation are deterministic.
- [x] **Given** an already injected file **when** a later tool touches another matching path **then** the file is not duplicated even if its first allocation was omitted.
- [x] **Given** traversal, pseudo-paths, outside paths or symlink instruction files **when** injection is built **then** they remain ignored.
- [x] **Given** serialized/logged metadata produced by the slice **when** inspected **then** no instruction body, path, tool output or secret appears.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Exact aggregate boundary | blocks plus separators equal budget | deterministic inclusion without off-by-one drift |
| First block larger than aggregate | one huge nearest instruction | truncated within budget; later blocks omitted |
| File exactly at per-file cap | file length equals cap | no false truncation marker |
| Empty/whitespace file | blank instruction file | no empty block |
| Malformed glob/frontmatter | invalid scoped rule | existing fail-closed/ignored behavior remains |
| Config below/above clamp | invalid persisted number | clamped deterministic budget |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery:** pin existing lazy ordering/cap behavior and identify regressions to update intentionally.
- [x] **T2 — Tests red:** add/adjust coverage for central allocation, custom caps, nearest-first ordering and preservation cases.
- [x] **T3 — Implementation:** inject optional config, resolve clamped caps, allocate/materialize through the central budgeter and correct ordering.
- [x] **T4 — Documentation:** update pt-BR/en-US lazy instruction docs.
- [x] **T5 — Verification:** run focused tests, broad hierarchical/tool/prompt regression, Release build and guards; fix regressions.
- [x] **T6 — Done + PR:** complete DoD, open the PR and merge only when green.

**7.1 Validation strategy by type/stack**

.NET: unit/integration tests through `HierarchicalContextService` and `ToolExecutor`; broad prompt/tool regression plus Release build. Drift guards: `check-spec-status.py`, `check-docs-parity.py`, `check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py` when applicable.

## 8. Organization Guardrails (mandatory)

- Never commit directly to `main`; use the implementation branch and PR flow.
- Do not modify `.github/workflows/` without explicit human review.
- Do not log or commit secrets, tokens, `.env`, SQLite databases, instruction bodies, workspace paths or tool output.
- Do not move lazy instructions into the initial prompt, weaken workspace confinement or follow symlinks.
- Use the existing central allocation primitives rather than adding a parallel allocation algorithm.
- Keep the slice free of migrations, workflows, dependencies, environment variables and provider wire changes.

## 9. Definition of Done

- [x] All requirements (section 4) implemented.
- [x] All acceptance criteria (section 6) covered by passing tests or equivalent validation evidence.
- [x] Edge cases handled or explicitly mapped to existing coverage.
- [x] Release build and focused/broad tests pass locally; CI/coverage/Qodana are green before merge or post-merge fix-forward is opened.
- [x] Guardrails in section 8 respected.
- [x] Logs/telemetry contain no PII/tokens/secrets/instruction bodies/tool output.
- [x] pt-BR and en-US documentation are updated consistently.

**Next action after DoD is complete:** delivered; see below.


## Delivered

- Implementation PR: [#1115](https://github.com/afonsoft/OpenWebUiCode/pull/1115), squash-merged as `fa198f5e04af0563df7d91859cd365f81473611c`.
- Final PR evidence before merge: 23 checks passing, 0 failing, 1 expected skip, with only the NUnit coverage gate still running at the externally observed merge point; Qodana and automated review were clean after the final fix commit `14ef092a`.
- Post-merge integrated `main` evidence at `fa198f5e04af0563df7d91859cd365f81473611c`: 26 checks passing, 0 failing, 1 expected skip (`PR test policy`); Qodana, NUnit/coverage, security, build, E2E, accessibility and workflow-quality gates green.
- Independent child review remained unavailable because of org billing/quota; automated Devin Review ran on the implementation PR.

## Open Questions / Pending Ambiguity

- None.

# SPEC-20261226-subagent-isolation-matrix

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `subagent-isolation-matrix` |
| Type | `Infra` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798316548-subagent-isolation-matrix` |
| Ticket | `roadmap phase 3 item #21 / spec-03 RF-009 first slice` |
| Status | `Done` |

## 1. User Story

**As a** maintainer of the agent runtime
**I want** subagent context, permission, workspace, and inheritance semantics codified in one explicit policy matrix
**So that** `fresh`, `fork`, `fork-background`, persistent sidekicks, external agents, and team members do not depend on scattered implicit rules, and future lifecycle controls can enforce a tested boundary instead of guessing.

**Problem context:**

`delegate_task` already implements parts of the matrix imperatively: fresh children receive only the explicit prompt, forks receive a filtered parent transcript, fork-in-fork is denied, external agents receive serialized prompt text, persistent sidekicks reuse identity state, and team membership is a separate roster/inbox concept. However these rules are scattered across the tool implementation and tests. `spec-03` RF-009 requires a formal isolation/inheritance matrix covering context, secrets, tools, runtime, workspace, cost, depth, model/effort, and parallelism before lifecycle operations are built on top.

This slice formalizes and wires the matrix for existing behavior. It does not implement `subagent_manage` lifecycle operations.

## 2. Scope

**In scope:**

- Add a central immutable subagent isolation policy/matrix in infrastructure code.
- Cover the existing dispatch kinds/aspects:
  - `fresh`: explicit task/context only; no parent transcript inheritance.
  - `fork`: filtered parent transcript inheritance; tool output and ephemeral notes excluded; cannot create another fork.
  - `fork-background`: fork context semantics plus background dispatch semantics.
  - `persistent`: stable sidekick identity/memory across handoffs, scoped to the parent run/team.
  - `external`: external CLI bridge receives only explicit serialized context; no hidden local transcript inheritance.
  - `team`: shared task/inbox/roster state is an explicit overlay, not implicit transcript sharing.
- Use the matrix in `delegate_task` for the existing fork/fresh dispatch decisions it owns instead of duplicating those semantics only inline.
- Attach bounded structural `subagentIsolation` metadata to child runs created through `delegate_task`: kind, context inheritance, tool filtering/inheritance mode, workspace mode, team overlay, depth ceiling, and spawn constraint metadata. Never include prompt text, transcript content, secrets, tool output, commands, URLs, or free-form args.
- Unit tests pinning matrix semantics and integration tests proving child-run metadata/context behavior.
- Bilingual operator documentation of the formal matrix.

**Out of scope:**

- `subagent_manage` lifecycle operations (`list`, `status`, `message`, `cancel`, `resume`).
- Runtime-defined subagents or a `define` operation.
- Changing current user-visible behavior of fresh/fork/persistent/external/team dispatch.
- Sandbox lattice/modes/network/domain exclusions.
- Multi-process lifecycle control, distributed locking, UI redesign, provider wire changes, migrations, workflow changes, or new environment variables.
- Rewriting persistent sidekick, external-agent, or team implementations beyond the minimum wiring needed to expose/consume the matrix.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):

`DelegateTaskBuiltinTool` owns child dispatch construction. `ChatRun.MetaJson` is the existing structural metadata surface for machine-readable run facts. `ConfigService` kv entries currently carry spawn depth, fork markers, strict tools, max tier, and step ceilings. Team membership is chat metadata; persistent sidekick state is keyed off the parent run; external dispatch is delegated to `ExternalAgentService` without a child run.

**Files to read before implementing:**

- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `docs/sdd/specs/spec-03-agent-loop-and-orchestrator.md` (RF-009/RF-010)
- `docs/specs/SPEC-20261103-subagent-fork.md`
- `docs/specs/SPEC-20261031-sidekick-orchestration.md`
- `docs/specs/SPEC-20261021-harness-seams.md`
- `docs/specs/SPEC-20261224-tool-invocation-identity.md`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolContext.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs`
- `src/OpenWebUI.Infrastructure/Services/ExternalAgentService.cs`
- `src/OpenWebUI.Domain/ChatRun.cs`
- `tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs`
- `tests/OpenWebUI.Api.Tests/AgentTeamTests.cs` (if present/appropriate)

**Files to create or modify:**

```text
.specs/SPEC-20261226-subagent-isolation-matrix.md
src/OpenWebUI.Infrastructure/ChatTools/SubagentIsolationMatrix.cs (new)
src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs
tests/OpenWebUI.Api.Tests/SubagentIsolationMatrixTests.cs (new)
tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs
docs/pt/RECURSOS-AGENTE.md
docs/en/AGENT-FEATURES.md
```

## 4. Requirements

### RF-001: Central immutable matrix

- **Description:** One central policy type/dictionary codifies the isolation and inheritance semantics of existing subagent kinds/aspects.
- **Rules:**
  - Entries cover `fresh`, `fork`, `fork-background`, `persistent`, `external`, and the explicit `team` overlay.
  - Fields distinguish context inheritance, filtered parent transcript, explicit serialized context only, stable identity/memory, background constraints, same-kind recursion, explicit team shared state, tool inheritance, workspace/worktree mode, and runtime/secret inheritance posture.
  - Values are deterministic and test-pinned; there is no per-provider or per-model mutation.
  - Matrix metadata is structural only.
- **Input → Output:** subagent kind + dispatch aspects → deterministic isolation profile.

### RF-002: Matrix-driven fresh/fork dispatch decisions

- **Description:** `delegate_task` consumes the central matrix for the fresh/fork semantics it already implements.
- **Rules:**
  - Valid `subagent_type` values remain exactly `fresh`, `fork`, and `fork-background` in the public tool schema.
  - `fresh` constructs explicit-only context with no parent transcript prefix.
  - `fork` and `fork-background` construct filtered parent transcript context using the existing budget/filter rules.
  - `fork-background` preserves the existing default `wait=false` behavior.
  - A run marked as fork cannot create another fork; fresh delegation remains allowed.
  - `fork` remains incompatible with `persistent`, `resume_chat_id`, and `ext:*` exactly as today.
  - No behavior regression in existing delegate/fork tests.
- **Input → Output:** requested type + dispatch flags + caller fork marker → matrix-backed allow/deny/context decision.

### RF-003: Structural child-run metadata

- **Description:** Child runs created by `delegate_task` carry bounded `subagentIsolation` metadata.
- **Rules:**
  - Metadata records the effective kind (`fresh`, `fork`, `fork-background`, or `persistent` when dispatch is persistent), context inheritance mode, tool-output filtering, explicit team overlay, workspace mode, depth ceiling, and permission/tool inheritance posture.
  - Team membership (`team=true`) is represented as an explicit shared-state overlay and never as transcript inheritance.
  - Metadata never contains prompt text, transcript content, task text, secrets, commands, URLs, tool output, or free-form arguments.
  - Malformed pre-existing metadata does not fail dispatch; structural metadata merge preserves existing keys where possible.
- **Input → Output:** child run construction → structural `MetaJson.subagentIsolation` object.

### RF-004: External/persistent/team formal semantics

- **Description:** The matrix names the semantics of kinds not represented as public `subagent_type` values.
- **Rules:**
  - `external` is explicit serialized context only, executes with the selected workspace/workdir as process cwd (without adding OS sandbox enforcement in this slice), and has no hidden transcript inheritance.
  - `persistent` is stable sidekick identity/memory scoped to the parent run/team, not global user memory.
  - `team` is an orthogonal explicit overlay for shared task/inbox/roster state.
  - This slice codifies/tests those semantics but does not reimplement those subsystems.
- **Input → Output:** matrix lookup for external/persistent/team → deterministic documented profile.

## 5. API Contract

No public endpoint, migration, provider wire, workflow, or environment-variable change.

Internal child-run metadata addition:

| Path | Type | Contract |
| --- | --- | --- |
| `ChatRun.MetaJson.subagentIsolation` | object | bounded structural fields only; additive and optional for legacy runs |

## 6. Acceptance Criteria

- [x] **Given** the matrix is inspected **when** entries are enumerated **then** all six required kinds/aspects exist with deterministic isolation/inheritance fields.
- [x] **Given** a fresh delegate dispatch **when** the child request is inspected **then** no parent transcript prefix is present and metadata says explicit-only context.
- [x] **Given** a fork delegate dispatch **when** the child request is inspected **then** filtered transcript inheritance remains present, tool output remains excluded, and metadata says filtered transcript inheritance.
- [x] **Given** `fork-background` **when** no explicit wait is provided **then** existing immediate/background behavior remains and metadata marks background constraints.
- [x] **Given** a run marked as fork **when** it tries another fork **then** the existing denial remains; fresh delegation remains allowed.
- [x] **Given** `team=true` **when** metadata is inspected **then** team shared state is explicit and context inheritance is unchanged.
- [x] **Given** `persistent=true` **when** the child run metadata is inspected **then** the effective kind is `persistent` and stable identity/memory is marked scoped rather than global.
- [x] **Given** `ext:*` dispatch **when** fork is requested **then** the existing incompatibility denial remains and the matrix defines external as explicit serialized context only.
- [x] **Given** any child-run metadata written by this slice **when** inspected **then** it contains no prompt, transcript, secret, command, URL, tool output, or free-form args.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Unknown `subagent_type` | unsupported string | existing validation error; no child run |
| Corrupt parent `RequestJson` | malformed JSON | existing fail-safe tool planning remains; metadata still structural if dispatch proceeds |
| Corrupt pre-existing `MetaJson` | malformed JSON | metadata merge starts from empty object; no dispatch failure |
| fork + persistent/resume | incompatible flags | existing denial remains |
| child at depth ceiling | depth ≥ policy ceiling | existing delegate removal/denial remains |
| team without fork | `team=true`, fresh | explicit team overlay only; no transcript inheritance |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery:** pin existing fresh/fork/persistent/external/team behavior and metadata merge conventions.
- [x] **T2 — Red tests:** add matrix unit tests and failing child metadata/context assertions.
- [x] **T3 — Matrix model:** implement central immutable policy entries and lookup helpers.
- [x] **T4 — Delegate wiring:** consume matrix for type validation/fork semantics/default background behavior and write structural metadata.
- [x] **T5 — Regression:** run focused delegate/fork tests and broaden to builtin/tool regression; fix regressions.
- [x] **T6 — Documentation:** update pt-BR/en-US operator docs with the formal matrix.
- [x] **T7 — Verification:** Release build, focused/broad tests and repository guards.
- [x] **T8 — Done + PR:** complete DoD, open the PR and merge only when green.

**7.1 Validation strategy by type/stack**

.NET: unit tests for matrix entries/resolution, integration tests in `BuiltinToolsTests` for child request/metadata behavior, broad builtin regression, Release build, `check-spec-status.py`, `check-docs-parity.py`, and client guards when applicable.

## 8. Organization Guardrails (mandatory)

- Never commit directly to `main`; use the implementation branch and PR flow.
- Do not modify `.github/workflows/` without explicit human review.
- Do not commit secrets, `.env`, SQLite databases, credentials, prompt/transcript text, tool output, commands, URLs, or free-form args in metadata.
- Do not implement lifecycle-control operations or runtime-defined subagents in this slice.
- Do not weaken fork recursion, spawn allowlist, depth, cost-tier, strict-tool, approval, workspace, or external-agent confinement rules.
- Keep migrations, workflows, dependencies, provider wire format, permission semantics, environment variables, and UI design unchanged.
- Preserve current dispatch behavior unless the matrix exposes an internal inconsistency; any intentional correction must be narrow and test-covered.

## 9. Definition of Done

- [x] All requirements (section 4) implemented.
- [x] All acceptance criteria (section 6) covered by passing tests or equivalent validation evidence.
- [x] Edge cases handled or explicitly mapped to existing coverage.
- [x] Release build and focused/broad tests pass locally; CI/coverage/Qodana are green before merge or post-merge fix-forward is opened.
- [x] Guardrails in section 8 respected.
- [x] Logs/telemetry/metadata contain no PII/tokens/secrets/prompt/transcript/tool output/commands/URLs/free-form args.
- [x] pt-BR and en-US documentation are updated consistently.

**Next action after DoD is complete:** open the PR, merge only when green, validate integrated `main`, then archive this SPEC in a separate bookkeeping PR.

## Implementation History

Implementation merged in PR #1124; integrated `main` validation completed green at `78d3f2d0` after later lifecycle fix-forward slices.

## Open Questions / Pending Ambiguity

- None.

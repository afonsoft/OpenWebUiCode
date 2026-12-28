# SPEC-SDD-05 — Phased Delivery Plan

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `agent-architecture-phased-delivery-plan` |
| Type | `Infra / Docs / Planning` |
| Stack | `.NET 10 / ASP.NET Core / Blazor WASM / MCP / ACP / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | implementation branches TBD per issue |
| Ticket | TBD — this plan defines the GitHub issue breakdown |
| Status | `Draft` |

## 1. User Story

**As an** OpenWebUiCode maintainer
**I want** the architectural blueprint split into four dependency-aware implementation phases with concrete deliverables, acceptance criteria, test targets, rollback controls, and GitHub issue boundaries
**So that** the reference-agent convergence work can be implemented incrementally through the repository SDD workflow (`/plan`, `/engineer`, `/review`, `/test`) without destabilizing the existing agent platform.

**Problem context:**

The reverse-engineering matrix and gap analysis identify high-value architectural changes, but implementing them as one monolithic project would be risky. OpenWebUiCode already has substantial functionality; the correct delivery strategy is incremental convergence: establish normalized contracts first, then budgeting/machine output, then security/protocol depth, and only then advanced orchestration.

This plan sequences `spec-01` through `spec-04` into independently reviewable vertical slices.

## 2. Scope

**In scope:**

- Four implementation phases with deliverables and phase gates.
- GitHub issue breakdown mapped to specifications and dependencies.
- Acceptance criteria per phase in Given/When/Then form.
- Unit/integration/contract test targets.
- Feature-flag/rollout/rollback guidance.
- SDD workflow alignment (`/plan`, `/engineer`, `/review`, `/test`).

**Out of scope:**

- Actual implementation code in this blueprint commit.
- Exact calendar commitments or time estimates.
- Creating GitHub issues automatically as part of this document. Issue creation is a separate user-approved step.
- Replacing the individual specs; each implementation issue must still refine/approve its scoped spec before coding.

## 3. Technical Context

**Source specifications:**

- `docs/sdd/specs/spec-01-unified-tool-runtime.md`
- `docs/sdd/specs/spec-02-prompt-and-context-engine.md`
- `docs/sdd/specs/spec-03-agent-loop-and-orchestrator.md`
- `docs/sdd/specs/spec-04-llm-gateway-and-protocols.md`

**Current implementation anchors:**

- Tool runtime: `src/OpenWebUI.Infrastructure/ChatTools/`
- Canonical loop: `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- Prompt composition: `src/OpenWebUI.Api/Completions/`
- Compaction: `src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs`
- Provider gateway: `src/OpenWebUI.Infrastructure/Services/ProviderService.cs`
- Sandbox: `src/OpenWebUI.Infrastructure/Sandbox/`
- MCP: `src/OpenWebUI.Infrastructure/Services/McpClientService.cs`
- ACP: `src/OpenWebUI.Acp/`

## 4. Requirements

### RF-001: Dependency-aware sequencing

- **Description:** Implementation must proceed in four phases that respect contract dependencies.
- **Rules:**
  - Contracts/adapters land before broad behavioral migration.
  - Runtime observability and output accounting land before advanced orchestration.
  - Sandbox fail-closed/policy controls land before any meta-orchestration execution engine.
  - ACP/machine-client changes consume canonical events rather than parallel prose formats.
- **Input → Output:** blueprint specs → ordered delivery phases.

### RF-002: Independently reviewable vertical slices

- **Description:** Each issue must be small enough for one focused implementation/review cycle.
- **Rules:**
  - Issues touching more than one subsystem must define the shared contract first.
  - Database migrations, public contracts, and client consumption are split when independently testable.
  - Every issue must include rollback/feature-flag behavior when behavior changes.
- **Input → Output:** phase scope → GitHub issue list.

### RF-003: SDD workflow alignment

- **Description:** Every issue follows the repository SDD lifecycle.
- **Rules:**
  - `/plan`: refine the relevant spec subsection, resolve open questions, update status from Draft when approved.
  - `/engineer`: implement using TDD and repository conventions.
  - `/review`: adversarial correctness/security review, including regression risk.
  - `/test`: run focused and broad validation evidence before merge.
- **Input → Output:** issue/spec state transitions → reviewed implementation PR.

### RF-004: Progressive rollout and rollback

- **Description:** Risky behavior is gated and reversible.
- **Rules:**
  - New behavior must have explicit config flags or safe compatibility defaults.
  - Telemetry must be sufficient to compare baseline versus rollout behavior.
  - Rollback must not corrupt durable run/event history.
- **Input → Output:** implementation phase → controlled rollout/rollback plan.

## 5. Phase plan

## Phase 1 — Runtime contracts and loop reliability foundation

**Goal:** normalize evidence and eliminate high-frequency recovery friction without changing the broad user-visible agent behavior.

**Primary specs:** `spec-01` RF-001–RF-006/RF-012/RF-013; `spec-03` RF-001–RF-007/RF-011 partially.

**Deliverables:**

1. Additive `AgentToolResult`/output/telemetry contracts and legacy adapter.
2. Invocation id/correlation propagation through tool execution and SSE.
3. Initial output accounting/truncation metadata for shell/process/file/search/MCP paths.
4. Deferred-tool blind-call schema reissue protocol.
5. Explicit run state/transition instrumentation seam without executor rewrite.
6. Normalized stream parser seam for finish reasons and malformed tool calls.
7. Bounded continuation after provider max-output truncation.
8. Optional direct `model`/`effort` fields in `delegate_task` with policy validation.
9. Contract tests enumerating registered tools.

**Feature flags / compatibility:**

- `AgentRuntime:UnifiedEnvelope` — additive metadata on; default compatible.
- `AgentRuntime:DeferredBlindReissue` — default on after validation, rollback available.
- `AgentLoop:ContinueOnOutputTruncation` — default conservative/off or limited rollout.
- Legacy client fields remain unchanged.

**Test targets:**

- Unit: envelope mapping, output policy, schema validation, reissue recursion guard, truncation continuation count, model/effort policy.
- Integration: shell truncation metadata, blind deferred call flow, tool batch cancellation, delegate child metadata.
- Regression: existing NUnit run/tool suites and Blazor stream parser tests.

### Phase 1 acceptance criteria

- [ ] **Given** any migrated tool execution **when** it completes or fails **then** the emitted result includes invocation id, normalized status, output accounting, wall time, and no loss of existing client-visible fields.
- [ ] **Given** a valid blind deferred call **when** schema loading succeeds **then** the model is asked through machine-readable metadata to re-issue and no extra manual `tool_search` is required.
- [ ] **Given** provider finish reason `length` **when** continuation is enabled **then** the run continues at most the configured cap and emits continuation telemetry.
- [ ] **Given** `xhigh` or a direct model override in `delegate_task` **when** policy forbids it **then** the child is not started and the parent receives a structured policy error.
- [ ] **Given** a run interruption during tools **when** cancellation propagates **then** each in-flight invocation has an independent terminal outcome.

---

## Phase 2 — Prompt/cache control plane and machine-readable output

**Goal:** control prompt growth, improve cache observability, connect compaction to actual budgets, and make top-level runs machine-consumable.

**Primary specs:** `spec-02`; `spec-03` RF-008/RF-014 partially; `spec-04` RF-001–RF-006 partially.

**Deliverables:**

1. Contributor policy metadata model and backward-compatible contributor adapters.
2. Central deterministic `PromptBudgeter` and allocation/eviction manifest.
3. Cache-stable ordering hardening and stable/dynamic prefix hashes.
4. Prompt manifest artifact with sizes/hashes/priority/trust/cache outcome.
5. Context-window coordinator connecting system prompt, tools, media, output reserve, model fallback, and compaction.
6. Run-level `outputSchema`/`schemaMode` machine contract.
7. Provider capability profile foundation: cache mode, structured-output mode, reasoning levels, context/output windows.
8. Explicit OmniRoute `promptCacheMode` with migration-compatible inference.
9. Normalized reasoning-effort mapping baseline.
10. Usage/cache/finish-reason normalization telemetry.

**Feature flags / compatibility:**

- `PromptBudgeter:Enabled` — can run shadow mode first (compute manifest without changing prompt) then enforce.
- `StructuredOutput:RunLevel` — machine clients opt in.
- `ProviderCapabilities:ExplicitMode` — explicit metadata honored; legacy inference fallback retained during migration.

**Test targets:**

- Unit: allocation algorithm, eviction priority, stable hash determinism, trust precedence, budget recompute on fallback, schema serialization.
- Golden: prompt manifests for synthetic states; provider cache/usage normalization.
- Integration: compaction trigger pressure causes, structured output final events, OmniRoute mode behavior.

### Phase 2 acceptance criteria

- [ ] **Given** identical prompt inputs **when** composition runs repeatedly **then** ordering and stable-prefix hashes are deterministic.
- [ ] **Given** over-budget optional contributors **when** allocation runs **then** lower-priority orientation/heuristics are degraded before user instructions or mandatory safety content.
- [ ] **Given** fallback to a smaller model **when** routing changes **then** effective history/compaction budget and provider serialization are recomputed before the next request.
- [ ] **Given** strict run-level output schema **when** final output is invalid **then** one bounded corrective retry occurs and persistent failure is machine-visible.
- [ ] **Given** provider-reported cache usage **when** present **then** telemetry stores exact reported values; when absent, reporting is unknown rather than fabricated.
- [ ] **Given** OmniRoute marked provider-managed **when** requests serialize **then** local cache-control injection is disabled without relying on URL substring alone.

---

## Phase 3 — Security/policy hardening and protocol depth

**Goal:** make sandbox/permission composition enterprise-grade, deepen MCP interoperability, and formalize subagent lifecycle control.

**Primary specs:** `spec-01` RF-011; `spec-03` RF-004/RF-009/RF-010/RF-012/RF-013; `spec-04` RF-007–RF-012.

**Deliverables:**

1. Sandbox modes `disabled`, `optional-degraded`, `required`, `strict`.
2. Domain allow/deny composition, network mode, command-pattern exclusions, source precedence.
3. Sandbox audit/degraded warning events and fail-closed tests.
4. Approval pause/resume durability hardening and restart reconstruction tests.
5. Subagent isolation/inheritance matrix codified in policy/tests.
6. `subagent_manage` lifecycle operations (`list`, `status`, `message`, `cancel`, `resume`) with conservative permissions.
7. MCP capability matrix, list-change invalidation, resource templates.
8. MCP elicitation bridge to user interaction with fail-closed cancellation.
9. MCP roots/sampling policy: trusted roots only, sampling disabled by default.
10. ACP compatibility regression and additive machine-event consumption.

**Feature flags / compatibility:**

- `Sandbox:Mode` — initial default `optional-degraded` for compatibility; `required` recommended for production multi-user deployments.
- `Subagents:LifecycleControl` — gated rollout.
- `Mcp:AdvancedCapabilities` — per-server/global gate where possible.
- `Mcp:Sampling` — absent/disabled; no implementation without separate threat review.

**Test targets:**

- Unit: rule specificity, deny precedence, network matching, roots trust, schema elicitation validation, subagent permission matrix.
- Integration: fake MCP server list-change/template/elicitation; sandbox fail-closed with missing bwrap simulation; approval restart; child parking/resume.
- Security: prompt-injection-like MCP elicitation, unauthorized root access, command exclusion bypass attempts.

### Phase 3 acceptance criteria

- [ ] **Given** `Sandbox:Mode=required` and unavailable bwrap **when** a confined command is attempted **then** execution fails closed and no unconfined process starts.
- [ ] **Given** overlapping domain allow/deny rules **when** network policy evaluates **then** deny wins and audit metadata identifies the effective rule.
- [ ] **Given** overlapping command-pattern exclusions **when** sources conflict **then** source-local specificity and cross-source `deny > ask > allow` precedence are enforced.
- [ ] **Given** process restart during approval wait **when** the run resumes **then** pending approval state is reconstructed and no side effect occurs before decision.
- [ ] **Given** a background child needing new approval **when** it cannot ask **then** the action fails closed and the parent receives structured evidence.
- [ ] **Given** an MCP list-change notification **when** received **then** the corresponding discovery cache is invalidated before reuse.
- [ ] **Given** cancelled MCP elicitation **when** the server expects input **then** cancellation is returned and no default/sensitive value is supplied.
- [ ] **Given** workspace trust absent **when** roots are negotiated **then** no workspace root is advertised and sampling remains absent.

---

## Phase 4 — Advanced orchestration, observability, and production hardening

**Goal:** unlock higher-leverage reactive/automated orchestration only after runtime, budgeting, security, and protocols are stable.

**Primary specs:** `spec-03` RF-012 plus advanced seams from `spec-01`/`spec-03`; cross-cutting production hardening.

**Deliverables:**

1. Scoped `event_monitor` for shell stdout events, then optionally WebSocket text frames.
2. Runtime-defined subagent design/threat review; optional gated `define` operation if approved.
3. Constrained meta-orchestration proof-of-concept behind a dedicated threat model:
   - no direct host filesystem/network access;
   - mediated approved tools only;
   - strict CPU/time/output/concurrency quotas;
   - complete audit/replay evidence;
   - feature off by default.
4. Broader migration of remaining tools to unified result envelope.
5. OpenTelemetry/dashboard/audit views for tool output, prompt budgets, cache outcomes, fallback decisions, compaction pressure, subagent cost.
6. Crash/chaos/resume test matrix for long-running runs, teams, sidekicks, worktrees.
7. Documentation, operator runbooks, migration guide, and cleanup of temporary compatibility shims.

**Feature flags / compatibility:**

- `EventMonitor:Enabled` — off by default initially.
- `Subagents:RuntimeDefine` — off unless threat review approves.
- `MetaOrchestration:Enabled` — off by default; requires sandbox `required` or stricter for production use.

**Test targets:**

- Unit: monitor lifecycle, bounded event injection, meta-orchestration quotas/mediation, artifact retention/authorization.
- Integration: shell monitor end-to-end, run cancellation cleanup, subagent lifecycle chaos, tool migration contract coverage.
- Performance: prompt assembly overhead, dispatcher overhead, meta-orchestration isolation overhead.
- Security: threat-model signoff before meta-orchestration implementation.

### Phase 4 acceptance criteria

- [ ] **Given** a monitor deadline or run cancellation **when** monitoring ends **then** no further events enter the run and resources are cleaned up.
- [ ] **Given** binary/oversized monitor output **when** frames arrive **then** they are rejected or bounded/summarized without corrupting prompt context.
- [ ] **Given** meta-orchestration enabled **when** a composed program attempts direct filesystem/network access outside mediated tools **then** the action is impossible by construction and audit shows the mediation boundary.
- [ ] **Given** all registered builtin tools **when** contract inventory runs **then** every tool reports schema, tier, output policy, error taxonomy, and parallel/sandbox metadata.
- [ ] **Given** a long-running team/sidekick session restarted under chaos tests **when** durable state resumes **then** no duplicate side effects or orphaned monitors/children remain.

---

## 6. GitHub issue breakdown

> Create these only after user approval. Titles are proposals; each issue should link the blueprint spec sections and include the relevant acceptance criteria. Labels should follow the repository's existing `create-issues` label contract.

| # | Proposed issue title | Spec refs | Phase | Dependencies | SDD flow |
|---:|---|---|---|---|---|
| 1 | `[plan] Define unified tool-result envelope and telemetry contracts` | spec-01 RF-001/003/012/013 | 1 | none | `/plan` |
| 2 | `[engineer] Implement legacy adapter and invocation correlation` | spec-01 RF-001/003/013 | 1 | #1 | `/engineer` |
| 3 | `[engineer] Add output accounting/truncation metadata to shell/file/search/MCP` | spec-01 RF-002/007/008/009/010 | 1 | #1,#2 | `/engineer` |
| 4 | `[engineer] Implement deferred-tool blind-call reissue` | spec-01 RF-006; spec-03 RF-005 | 1 | #1 | `/engineer` |
| 5 | `[engineer] Add run state transition instrumentation seam` | spec-03 RF-001/014 | 1 | #1 | `/engineer` |
| 6 | `[engineer] Implement bounded max-output continuation` | spec-03 RF-007 | 1 | #5 | `/engineer` |
| 7 | `[engineer] Add delegate model/effort overrides` | spec-03 RF-011 | 1 | #1 | `/engineer` |
| 8 | `[review] Runtime contracts and loop reliability review` | phase 1 all | 1 | #1-#7 | `/review` |
| 9 | `[test] Phase 1 regression/contract validation` | phase 1 all | 1 | #8 | `/test` |
| 10 | `[plan] Approve prompt budgeter contracts and cache manifest design` | spec-02 RF-001–RF-004 | 2 | #8 | `/plan` |
| 11 | `[engineer] Implement contributor policy adapters and deterministic budgeter` | spec-02 RF-001–RF-003 | 2 | #10 | `/engineer` |
| 12 | `[engineer] Emit prompt manifests and cache telemetry` | spec-02 RF-004; spec-04 RF-006 | 2 | #11 | `/engineer` |
| 13 | `[engineer] Implement context-window coordinator and compaction integration` | spec-02 RF-005/006/009 | 2 | #11 | `/engineer` |
| 14 | `[engineer] Implement run-level structured output` | spec-03 RF-008; spec-04 RF-004 | 2 | #5,#10 | `/engineer` |
| 15 | `[engineer] Implement provider capability profiles, OmniRoute cache mode, and reasoning baseline` | spec-04 RF-001–RF-005 | 2 | #10 | `/engineer` |
| 16 | `[review] Prompt/cache/machine-output security and regression review` | phase 2 all | 2 | #11-#15 | `/review` |
| 17 | `[test] Phase 2 contract/golden validation` | phase 2 all | 2 | #16 | `/test` |
| 18 | `[plan] Approve sandbox policy lattice and MCP advanced capability scope` | spec-01 RF-011; spec-04 RF-007–RF-010 | 3 | #16 | `/plan` |
| 19 | `[engineer] Implement sandbox modes, domain denies, network mode, and command exclusions` | spec-01 RF-011 | 3 | #18 | `/engineer` |
| 20 | `[engineer] Harden durable approval pause/resume` | spec-03 RF-004/013 | 3 | #5 | `/engineer` |
| 21 | `[engineer] Implement subagent lifecycle control plane` | spec-03 RF-009/010/013 | 3 | #7,#20 | `/engineer` |
| 22 | `[engineer] Implement MCP capability matrix, list-change invalidation, and resource templates` | spec-04 RF-007/008/012 | 3 | #18 | `/engineer` |
| 23 | `[engineer] Implement MCP elicitation bridge and roots policy` | spec-04 RF-009/010 | 3 | #22 | `/engineer` |
| 24 | `[review] Security review for sandbox, subagent lifecycle, MCP` | phase 3 all | 3 | #19-#23 | `/review` |
| 25 | `[test] Phase 3 security/integration validation` | phase 3 all | 3 | #24 | `/test` |
| 26 | `[plan] Threat-model event monitor, runtime define, and meta-orchestration` | spec-03 RF-010/012; spec-01 open seam | 4 | #24 | `/plan` |
| 27 | `[engineer] Implement scoped shell/websocket event monitor` | spec-03 RF-012 | 4 | #26 | `/engineer` |
| 28 | `[engineer] Complete unified envelope migration for remaining tools` | spec-01 RF-013 | 4 | #3,#19 | `/engineer` |
| 29 | `[engineer] Implement gated meta-orchestration proof-of-concept` | spec-01 out-of-scope seam; spec-03 dispatcher | 4 | #19,#26,#28 | `/engineer` |
| 30 | `[engineer] Add observability/operator dashboards and runbooks` | cross-cutting | 4 | #12,#19,#21 | `/engineer` |
| 31 | `[review] Final architecture/security/performance review` | all specs | 4 | #27-#30 | `/review` |
| 32 | `[test] Production hardening, chaos, and release validation` | all specs | 4 | #31 | `/test` |

**Parallelization guidance:**

- Safe after their shared contract issue: #3, #4, #7; #13, #14, #15; #20, #22, #23.
- Must remain sequential: #1→#2, #10→#11, #18→#19, #26→#29.
- Security review (#24) must precede any meta-orchestration implementation (#29).

## 7. Cross-phase acceptance criteria

- [ ] **Given** any phase completion **when** its gate runs **then** build, focused tests, relevant regression suites, and documentation checks pass before the next phase starts.
- [ ] **Given** rollback of a feature flag **when** old durable run events are replayed **then** the system remains compatible and does not corrupt run history.
- [ ] **Given** new telemetry introduced in a phase **when** the next phase starts **then** baseline metrics exist for comparison.
- [ ] **Given** a spec open question affecting implementation **when** `/plan` runs for the issue **then** the spec is updated before code changes begin.
- [ ] **Given** implementation drift from a spec **when** `/review` runs **then** either code is corrected or the spec is explicitly amended before approval.

## 8. Metrics and phase gates

| Metric | Baseline source | Target direction |
|---|---|---|
| Deferred blind-call recovery roundtrips | synthetic/model trace baseline before #4 | decrease |
| Percentage of tool results with truthful truncation metadata | contract inventory | 100% for registered builtin tools |
| Prompt stable-prefix invalidations unrelated to stable content | prompt manifest | decrease/no unnecessary invalidation |
| Cache read/write tokens where provider reports | provider usage telemetry | observable; no fabricated values |
| Strict structured-output first-pass/final success | synthetic validation suite | measurable improvement; strict failures explicit |
| Required-sandbox fail-open count | security tests | zero |
| Approval restart duplicate side effects | chaos tests | zero |
| Orphaned monitors/subagents after cancellation | lifecycle tests | zero |

Phase gates:

1. **Gate P1:** contracts/adapters compatible; quick-win reliability behavior validated.
2. **Gate P2:** shadow budgeter matches expectations; manifests stable; structured output does not regress interactive UX.
3. **Gate P3:** security review approves sandbox/subagent/MCP posture.
4. **Gate P4:** threat model, chaos tests, operator runbooks, and rollback evidence complete.

## 9. Definition of Done for this planning artifact

This document is a planning blueprint, not implementation. It is complete when:

- [ ] The four phases are approved or revised by the user.
- [ ] GitHub issues are created or consciously deferred.
- [ ] Each implementation issue links back to the relevant spec sections.
- [ ] Each implementation spec is moved from `Draft` to `Approved` only after scoped review.

## Open Questions / Pending Ambiguity

- **Issue creation timing:** should all 32 issues be created now, or only phase-1 issues initially? Recommended default: create only phase-1 issues plus a tracking epic.
- **Meta-orchestration:** whether to implement it at all depends on measured roundtrip savings and the Phase 4 threat review.
- **Runtime-defined subagents:** keep disabled unless there is a demonstrated need beyond declarative agents/teams/persistent sidekicks.
- **Rollout defaults:** exact defaults for output continuation, budget enforcement, and sandbox mode should be chosen after telemetry from instrumented baselines.

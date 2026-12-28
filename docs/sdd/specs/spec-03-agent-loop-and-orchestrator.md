# SPEC-SDD-03 — Agent Loop and Orchestrator

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `agent-loop-and-orchestrator` |
| Type | `Feature / Refactor` |
| Stack | `.NET 10 / ASP.NET Core / Blazor WASM / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | implementation branch TBD |
| Ticket | TBD — create GitHub issues from `spec-05-phased-delivery-plan.md` |
| Status | `Draft` |

## 1. User Story

**As an** OpenWebUiCode operator and agent-platform maintainer
**I want** the canonical agent loop to be an explicit durable state machine with deterministic streaming parsing, parallel tool dispatch, approval pause/resume, loop detection, output-truncation recovery, structured final output, and a formal subagent lifecycle
**So that** complex coding sessions remain controllable, resumable, machine-consumable, and safe even across interruptions, background workers, teams, and long-running autonomous work.

**Problem context:**

OpenWebUiCode already has a strong loop: durable run events, steering, cancellation, compaction integration, mode transitions, parallel-safe tools, delegate/fork/sidekick/team orchestration, workflow execution, model fallback, and approval gating. The remaining weakness is not absence of capability but lack of a single explicit lifecycle contract. Several behaviors live as emergent interactions inside `ChatRunExecutor` and tool implementations. Compared with the reference agents:

- Claude exposes background/addressable/isolated subagents and workflow resume semantics.
- Codex exposes machine-oriented JSONL/final output contracts and resilient interactive shell continuation.
- `agy` models tool/subagent/task transitions as typed interaction steps and supports runtime-defined subagents.
- Devin formalizes foreground/background subagent permission semantics, cancellation/resume/parking, and max-output continuation.

## 2. Scope

**In scope:**

- Explicit agent-run state machine, transition rules, terminal states, and event taxonomy.
- Streaming parser contract for content, reasoning/thinking, tool calls, malformed tool calls, and provider finish reasons.
- Parallel/sequential tool dispatcher semantics and cancellation propagation.
- Durable approval pause/resume flow.
- Loop/stall/no-progress detection and circuit-breaker actions.
- Bounded continuation after provider max-output truncation.
- Run-level structured final output contract.
- Formal subagent isolation/inheritance matrix and lifecycle control plane.
- Optional direct per-dispatch model/effort overrides.
- Model-visible event monitor primitive.
- Blazor/API consumption contract for lifecycle/structured output events.

**Out of scope:**

- Rewriting the canonical executor as a separate workflow engine if the existing executor can be evolved safely.
- Basic compaction implementation; owned by existing services and budget coordination in `spec-02`.
- Provider transport details, fallback semantics, cache modes, MCP/ACP protocol details; covered in `spec-04`.
- Full Codex-style meta-orchestration execution engine; only dispatcher seams are defined here.
- Replacing existing team/workflow systems.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):

- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — canonical run loop, streaming, tool dispatch, approvals, steering, compaction, fusion/chain/adaptive routing.
- `src/OpenWebUI.Application/Contracts/ChatRunContracts.cs` — run event/contracts.
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs` and `RpcEndpoints.cs` — run start/get/stream/cancel/approval APIs.
- `src/OpenWebUI.Infrastructure/ChatTools/` — tool implementations and registry.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs` — subagent dispatch.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/TeamBuiltinTools.cs` — team coordination.
- `src/OpenWebUI.Infrastructure/Services/AgentDefinitionService.cs` — declarative agents.
- `src/OpenWebUI.Infrastructure/ChatTools/StructuredOutput.cs` — existing child structured-output validation.
- `src/OpenWebUI.Client/Services/ChatStreamService.cs` — reference parser/client consumption.
- `src/OpenWebUI.Acp/` — machine consumer of the canonical run stream.

**Files to read before implementing:**

- `CLAUDE.md` and `.claude/rules/global-rules.md`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Application/Contracts/ChatRunContracts.cs`
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/TeamBuiltinTools.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/StructuredOutput.cs`
- `src/OpenWebUI.Infrastructure/Context/StallWatchdog.cs`
- `docs/specs/SPEC-20261031-sidekick-orchestration.md`
- `docs/specs/SPEC-20261204-structured-subagent-output.md`
- `docs/sdd/01-agent-teardown-matrix.md`
- `docs/sdd/02-gap-analysis-openwebuicode.md`

**Files to create or modify (implementation-time guide):**

```text
src/OpenWebUI.Application/Contracts/AgentLoopContracts.cs       # new
src/OpenWebUI.Application/Contracts/SubagentContracts.cs        # new/evolved
src/OpenWebUI.Api/Runs/AgentRunStateMachine.cs                  # new seam
src/OpenWebUI.Api/Runs/AgentStreamParser.cs                     # new/evolved
src/OpenWebUI.Api/Runs/ToolDispatcher.cs                        # extracted seam
src/OpenWebUI.Api/Runs/StructuredRunOutputService.cs            # new
src/OpenWebUI.Infrastructure/ChatTools/Tools/SubagentManageBuiltinTool.cs # new
src/OpenWebUI.Infrastructure/ChatTools/Tools/EventMonitorBuiltinTool.cs   # new, later slice
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
src/OpenWebUI.Application/Contracts/ChatRunContracts.cs
src/OpenWebUI.Client/Services/ChatStreamService.cs
src/OpenWebUI.Acp/AcpRunTranslation.cs
tests/OpenWebUI.Api.Tests/Runs/
tests/OpenWebUI.Api.Tests/ChatTools/
tests/OpenWebUI.Api.Tests/Acp*
docs/en/AGENT-FEATURES.md
```

## 4. Requirements

### RF-001: Explicit durable run state machine

- **Description:** Define and implement a canonical state machine for run lifecycle transitions.
- **Rules:**
  - States are explicit and persisted/emitted: `queued`, `preparing`, `streaming_model`, `parsing_tool_calls`, `approval_pending`, `executing_tools`, `waiting_user_input`, `waiting_subagent`, `compaction_pending`, `steering`, `cancelling`, `completed`, `failed`, `stopped`, `interrupted`.
  - Terminal states are exactly `completed`, `failed`, `stopped`, and `interrupted`; no synthetic terminal may be invented by adapters.
  - Every transition emits/records reason, actor (`system`, `user`, `model`, `tool`, `subagent`), and correlation id.
  - Existing persisted run/event history remains readable.
- **Input → Output:** run lifecycle actions → typed transitions/events.

```mermaid
stateDiagram-v2
    [*] --> queued
    queued --> preparing
    preparing --> streaming_model
    streaming_model --> parsing_tool_calls: tool call delta complete
    streaming_model --> completed: final answer complete
    streaming_model --> failed: provider error
    parsing_tool_calls --> approval_pending: approval required
    parsing_tool_calls --> executing_tools: no approval required
    parsing_tool_calls --> streaming_model: malformed/recovered observation
    approval_pending --> executing_tools: approved
    approval_pending --> streaming_model: denied observation
    approval_pending --> stopped: cancel/deny terminal policy
    executing_tools --> streaming_model: observations ready
    executing_tools --> waiting_subagent: async child required
    waiting_subagent --> streaming_model: child notification/result
    streaming_model --> compaction_pending: hard context pressure
    compaction_pending --> streaming_model: compacted/fallback complete
    streaming_model --> waiting_user_input: ask_user/active question
    waiting_user_input --> streaming_model: answer/steer
    queued --> steering: steer input
    preparing --> steering: steer input
    streaming_model --> steering: steer input
    executing_tools --> steering: steer input
    steering --> streaming_model: merged/queued input
    streaming_model --> cancelling: user stop
    executing_tools --> cancelling: user stop
    waiting_subagent --> cancelling: user stop
    approval_pending --> cancelling: user stop
    cancelling --> stopped: cancellation complete
    cancelling --> interrupted: transport/process interruption
    streaming_model --> interrupted: transport/process interruption
    executing_tools --> interrupted: transport/process interruption
```

### RF-002: Normalized streaming parser contract

- **Description:** Normalize provider stream deltas into typed internal events before loop decisions.
- **Rules:**
  - Event kinds include content delta, reasoning delta, tool-call start/delta/end, finish reason, usage, provider error, and provider-native compaction metadata.
  - Reasoning remains separate from user-visible content end-to-end.
  - Parser behavior is provider-independent; provider adapters handle protocol quirks.
  - Malformed partial JSON/markup is buffered until complete or classified as malformed with bounded recovery.
  - Unknown provider fields may be preserved in structured metadata but must not break parsing.
- **Input → Output:** raw provider stream → `AgentStreamEvent` sequence.

### RF-003: Tool dispatcher semantics

- **Description:** Extract/formalize tool dispatch behavior independent of the model loop.
- **Rules:**
  - Parallel execution is allowed only when every call is marked safe/parallel-compatible and no dependency ordering exists.
  - Contiguous `delegate_task` calls may fan out within configured `MaxParallel` as today.
  - Mutating filesystem/shell/team state operations serialize unless their tool contract explicitly proves disjoint resources.
  - Cancellation cancels all in-flight invocations and records independent per-tool outcomes.
  - Dispatcher consumes the normalized result envelope from `spec-01`.
- **Input → Output:** ordered tool-call batch → deterministic execution plan + normalized observations.

### RF-004: Durable approval pause/resume

- **Description:** Approval waits are explicit run states rather than implicit blocking behavior.
- **Rules:**
  - Approval timeout/cancellation never approves by default.
  - Durable remember decisions remain scoped as today and cannot bypass fresh-consent delivery operations.
  - Resuming after restart reconstructs pending approvals from durable events.
  - Approval responses produce typed observations to the model with decision, scope, remember flag, and policy reason.
  - Blazor and ACP translations consume the same canonical approval state.
- **Input → Output:** approval-required tool call → paused durable state → decision → resumed execution/observation.

### RF-005: Malformed tool-call recovery

- **Description:** Recover malformed or incomplete tool calls deterministically.
- **Rules:**
  - Recoverable classes: invalid JSON syntax, missing required fields, unknown tool, deferred-tool blind call, wrong argument type, malformed edit/patch payload.
  - Each class maps to a concise structured observation with `retryable=true/false`.
  - Corrective retries are bounded per run/call and counted by loop detection.
  - Side effects are forbidden before schema validation succeeds.
  - Deferred-tool reissue behavior follows `spec-01` RF-006.
- **Input → Output:** malformed call → typed corrective observation or terminal tool error.

### RF-006: Loop/stall/no-progress detection

- **Description:** Formalize circuit breakers for repeated calls and stalled work.
- **Rules:**
  - Detect exact repeated tool+args, repeated edit failures, no-progress rounds, excessive approval denials, excessive corrective retries, and long silence.
  - Circuit actions are graduated: warning observation → require plan/user confirmation → stop run with actionable error.
  - Existing stall-watch behavior is preserved and surfaced as typed transition metadata.
  - Background subagents have independent loop counters plus parent-visible escalation.
- **Input → Output:** stream/tool history → typed circuit-breaker action.

### RF-007: Bounded continuation after max-output truncation

- **Description:** Continue a turn when the provider stops because of max output before completing required work.
- **Rules:**
  - Trigger only on explicit provider finish reason `length`/equivalent, not ordinary completion.
  - Default maximum continuations is 2 and configurable per model/run.
  - Continuation prompt is internal, concise, and instructs the model to continue exactly from truncation without repeating prior content.
  - If a partial tool call is unrecoverable, the parser emits a corrective observation instead of executing it.
  - Every continuation emits `output_truncation_continued` with count and model.
  - Loop detection treats continuations as no-progress if no new useful action occurs.
- **Input → Output:** provider length stop → bounded continuation → completed turn or typed failure.

### RF-008: Run-level structured final output

- **Description:** Add first-class structured output for top-level runs/machine clients.
- **Rules:**
  - Run start accepts optional `outputSchema` JSON Schema and `schemaMode` (`permissive`/`strict`) through internal API contract.
  - Final response validation uses existing structured-output logic where possible.
  - `strict` performs one bounded corrective retry before returning schema error; `permissive` returns best effort plus validation diagnostics.
  - Structured output is stored separately from prose final content when valid.
  - SSE includes `structured_output` or `structured_output_error` terminal-adjacent event; ACP/machine adapters may consume it.
  - Schemas must be size-limited and must not include secrets or external references that require network fetching.
- **Input → Output:** run output schema + final answer → validated structured output/diagnostics.

### RF-009: Subagent isolation/inheritance matrix

- **Description:** Formalize the semantics of existing and future subagent types.
- **Rules:**
  - `fresh`: no parent transcript inheritance; receives explicit task/context only.
  - `fork`: inherits parent transcript with tool-output filtering as implemented today; cannot itself create unbounded forks.
  - `fork-background`: same context rules as fork plus background permission constraints.
  - `persistent`: stable sidekick identity/memory across handoffs, scoped to parent run/team.
  - `external`: external CLI bridge receives only explicit serialized context; no hidden local transcript inheritance.
  - `team`: shared task/inbox state is explicit shared context, not implicit transcript sharing.
  - Maximum depth, cost, parallelism, model/effort, tool allowlist, and worktree isolation are part of spawn policy.
- **Input → Output:** subagent type + policy → deterministic context construction and permission envelope.

### RF-010: Subagent lifecycle control plane

- **Description:** Add explicit lifecycle management for subagents.
- **Rules:**
  - New normalized operations: `list`, `status`, `message`, `cancel`, `resume`; optional `define` may be introduced only after threat modeling.
  - `list/status` are read-only; `message` is write; `cancel/resume/define` are exec/write-gated according to effect.
  - Background agents cannot escalate permissions by receiving messages; all permission constraints continue to derive from their original scope.
  - Parent interruption parks active children with durable state; resume can continue them where supported.
  - Lifecycle events use stable child run/interaction ids.
  - Existing team messaging remains compatible and may be adapted internally.
- **Input → Output:** lifecycle command → typed child status/event/action result.

### RF-011: Per-dispatch model/effort overrides

- **Description:** Add optional direct model/effort controls to `delegate_task` while preserving declarative agents.
- **Rules:**
  - `model` accepts only effective catalog models/fusion/chain refs permitted to the user.
  - `effort` accepts normalized values (`low|medium|high|xhigh|max`) and maps through provider capability logic.
  - Declarative agent model takes precedence only when explicitly configured as pinned/locked; otherwise direct dispatch override wins for that child.
  - Overrides are recorded in child run metadata and cost ledger.
  - Admin model restrictions/fallback policy cannot be bypassed.
- **Input → Output:** delegate args with optional model/effort → child run using effective routing metadata.

### RF-012: Event monitor primitive

- **Description:** Add a scoped monitor tool for reactive shell/WebSocket events.
- **Rules:**
  - Monitor sources are either a shell command whose stdout lines are events or a WebSocket whose text frames are events.
  - Each monitor has id, owner run/chat/user, timeout/deadline, max buffered events, max output size, and cancellation token.
  - Events enter the run as bounded structured observations; binary frames are rejected or summarized.
  - Shell monitors are Exec-tier; WebSocket monitors require network/domain permission and are at least Write/Exec depending on mutation capability.
  - Monitors stop automatically at run cancellation/completion or deadline.
- **Input → Output:** monitor definition → scoped monitor id + subsequent bounded event observations.

### RF-013: Steer, interrupt, cancel, resume semantics

- **Description:** Formalize user intervention behavior.
- **Rules:**
  - Steering is queued/merged without losing in-flight work unless cancellation is explicit.
  - Interrupting a parent parks subagents rather than silently orphaning them.
  - Stop requests propagate to tools, shells, monitors, and children with best-effort bounded grace time.
  - Resume/retry behavior preserves durable event ordering and never duplicates side-effecting tool calls.
  - All interventions emit actor/reason metadata.
- **Input → Output:** user/system intervention → typed transition + propagation outcome.

### RF-014: Canonical event taxonomy

- **Description:** Define machine-consumable lifecycle events for clients/adapters.
- **Rules:**
  - Events include run transition, model stream, tool call/result, approval, subagent lifecycle, compaction, structured output, output continuation, monitor event, circuit breaker, budget, and terminal status.
  - Event names/payloads are versioned and additive.
  - ACP and Blazor translation must derive from these events rather than parsing prose.
  - Sensitive raw payloads are redacted or summarized according to existing policies.
- **Input → Output:** internal run behavior → canonical SSE/event stream.

**Business rules / invariants:**

- No side effect executes before schema validation and permission approval.
- Background subagents cannot ask for new interactive approval; they fail closed or use pre-approved scope.
- Cancellation/timeout/disconnection never implies approval or success.
- The parent lead remains responsible for final user-facing synthesis and diff review.
- Machine clients must be able to distinguish final prose, structured output, reasoning, and tool observations.
- Run state transitions must be replayable from durable events.

## 5. API Contract (if applicable)

### Run start extension

**Endpoint:** existing `runs.start` RPC/HTTP path
**Additive request fields:**

```json
{
  "prompt": "Implement the parser",
  "model": "chain:primary,fallback",
  "outputSchema": {
    "type": "object",
    "required": ["summary", "filesChanged"],
    "properties": {
      "summary": { "type": "string" },
      "filesChanged": { "type": "array", "items": { "type": "string" } }
    },
    "additionalProperties": false
  },
  "schemaMode": "strict"
}
```

### Terminal structured output event

```json
{
  "type": "structured_output",
  "runId": "run-01J...",
  "valid": true,
  "schemaMode": "strict",
  "output": {
    "summary": "Parser implemented and tested.",
    "filesChanged": ["src/Parser.cs", "tests/ParserTests.cs"]
  }
}
```

### Subagent lifecycle event

```json
{
  "type": "subagent_status",
  "runId": "parent-run",
  "childRunId": "child-run",
  "interactionId": "agent-01J...",
  "state": "waiting_approval",
  "model": "provider/model",
  "effort": "high",
  "depth": 1
}
```

**Expected errors:** `output_schema_invalid`, `structured_output_validation_failed`, `subagent_not_found`, `subagent_depth_exceeded`, `run_cancelled`, `approval_timeout`, `model_not_permitted`, `monitor_source_invalid` — sanitized and free of secrets/PII.

## 6. Acceptance Criteria

- [ ] **Given** a normal run with no tool calls **when** the model completes **then** transitions follow `queued → preparing → streaming_model → completed` and are visible in durable events.
- [ ] **Given** a tool requiring approval **when** execution reaches it **then** the run enters `approval_pending`, emits no side effect, and resumes only after an explicit approve decision.
- [ ] **Given** approval timeout/disconnection **when** no decision arrives **then** the tool is denied/cancelled fail-closed and never treated as approved.
- [ ] **Given** two independent read-only calls in one batch **when** dispatcher runs **then** they execute in parallel with independent invocation ids and results.
- [ ] **Given** a mutating edit and a shell command touching the same workspace **when** dependency/parallel safety is evaluated **then** execution is serialized unless explicit disjoint-resource proof exists.
- [ ] **Given** malformed JSON arguments **when** the tool call is parsed **then** no side effect occurs and the model receives one bounded retryable validation observation.
- [ ] **Given** a provider finish reason of `length` **when** the model has not completed the turn **then** the loop emits `output_truncation_continued` and continues at most the configured number of times.
- [ ] **Given** a strict output schema and invalid final JSON **when** the first validation fails **then** one corrective retry occurs; persistent failure emits `structured_output_error` rather than silently passing invalid data.
- [ ] **Given** a background subagent requiring new approval **when** it cannot ask interactively **then** the action fails closed within the child and escalates as child status/evidence to the parent.
- [ ] **Given** parent interruption while children run **when** the run is interrupted **then** child states are parked/durable and later resumable where supported.
- [ ] **Given** a repeated identical failing edit call beyond threshold **when** loop detection evaluates it **then** the circuit breaker injects a warning/requirement or stops the run according to policy.
- [ ] **Given** direct `model`/`effort` delegate args **when** the user is permitted to use them **then** child metadata records the effective values and admin restrictions still apply.
- [ ] **Given** a monitor deadline or run cancellation **when** the monitor stops **then** no further events are injected and cleanup is recorded.
- [ ] **Given** an ACP client consuming the stream **when** structured output or approval events occur **then** it receives schema-compatible typed updates rather than prose parsing.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Partial tool-call JSON at provider length stop | truncated `arguments` | no execution; continuation/recovery path |
| Duplicate run resume after crash | same durable events replayed | no duplicate side effects |
| Schema has external `$ref` | output schema with remote ref | rejected as invalid; no network fetch |
| Child attempts nested spawn beyond max depth | depth limit reached | structured denial before child starts |
| Steering during approval wait | user sends guidance | guidance is queued/merged without approving or losing the pending decision |
| WebSocket monitor emits binary frame | binary payload | rejected/summarized; no arbitrary binary in prompt context |

## 7. Task Plan (agent execution)

- [ ] **T1 — Discovery:** map current `ChatRunExecutor` control flow, terminal states, events, stall detection, approval persistence, child-run propagation, and client/ACP translations.
- [ ] **T2 — State machine seam:** introduce explicit state/transition contracts and instrumentation without changing behavior.
- [ ] **T3 — Stream parser:** extract/normalize streaming events and malformed-call classification.
- [ ] **T4 — Dispatcher:** formalize parallel/dependency/cancellation semantics against the normalized runtime envelope.
- [ ] **T5 — Approval durability:** make pause/resume/restart reconstruction explicit and test crash/interruption paths.
- [ ] **T6 — Output continuation:** implement bounded max-output continuation and tests.
- [ ] **T7 — Structured final output:** implement run-level schema validation, corrective retry, persistence, and SSE/API exposure.
- [ ] **T8 — Subagent lifecycle:** implement lifecycle control operations, direct model/effort overrides, parking/resume semantics, and policy enforcement.
- [ ] **T9 — Event monitor:** implement scoped shell/WebSocket monitor in a later gated slice.
- [ ] **T10 — Client/ACP integration:** consume canonical events additively.
- [ ] **T11 — Validation/PR:** tests/build/docs and implementation PR after spec approval.

**7.1 Validation strategy by type/stack**

| Type / Stack | Required evidence |
|---|---|
| .NET backend | NUnit unit tests for parser, state transitions, dispatcher, schema validation, loop detection; integration tests for approval/cancel/resume/subagents; minimum 80% coverage for new/changed logic. |
| Blazor client | Parser/component tests for new canonical events; no requirement for visual redesign in this spec. |
| ACP/machine protocol | Golden frames for structured output, approval, cancellation, terminal states. |
| Security | Tests prove background agents fail closed and monitors cannot bypass network/workspace policy. |

## 8. Organization Guardrails (mandatory)

- Do not commit directly to `main`; use an implementation branch and PR.
- Do not modify `.github/workflows/` without explicit human review.
- Do not commit secrets or real user transcripts in fixtures.
- Background automation must not bypass approval, sandbox, worktree, or tenant boundaries.
- XML documentation is required for new public APIs.
- Preserve current fresh-consent requirements for push/PR/delivery operations.

## 9. Definition of Done

> To be completed only during implementation after this Draft is reviewed and approved.

- [ ] All requirements RF-001 through RF-014 implemented.
- [ ] All acceptance criteria covered by passing tests or documented validation evidence.
- [ ] Crash/resume tests prove no duplicate side effects.
- [ ] ACP golden tests cover canonical machine-facing events affected by this spec.
- [ ] Background subagent permission failure tests pass.
- [ ] `dotnet build` and relevant `dotnet test` suites pass locally.
- [ ] Documentation updated.
- [ ] PR opened from an implementation branch after approval.

## Open Questions / Pending Ambiguity

- **State-machine implementation style:** proposed default is an explicit transition helper embedded in the current executor rather than a full rewrite into a separate workflow engine.
- **Runtime-defined subagents:** `define` should remain disabled until a threat model covers prompt injection, tool allowlists, cost, and persistence scope.
- **Event monitor transport:** WebSocket client support may be deferred if shell stdout monitors cover the highest-value use cases first.
- **Structured output retry count:** proposed default is one corrective retry for strict mode, matching existing subagent behavior unless measurements justify two.

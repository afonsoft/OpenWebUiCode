# SPEC-SDD-01 — Unified Tool Runtime

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `unified-tool-runtime` |
| Type | `Feature / Refactor / Infra` |
| Stack | `.NET 10 / ASP.NET Core / Blazor WASM / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/devin-20261221-agent-sdd-blueprint` for this blueprint; implementation branch TBD |
| Ticket | TBD — create GitHub issues from `spec-05-phased-delivery-plan.md` |
| Status | `Draft` |

## 1. User Story

**As an** OpenWebUiCode operator and agent-orchestration developer
**I want** every builtin, MCP, workflow, and external-agent tool execution to share one typed runtime contract for schemas, permissions, sandboxing, output budgets, truncation, cancellation, telemetry, and recovery handles
**So that** tool behavior is auditable, interoperable, cache/context-efficient, and safe as the tool catalog grows.

**Problem context:**

OpenWebUiCode already has a strong tool substrate (`IBuiltinChatTool`, approval tiers, permission rules, bwrap sandbox, parallel calls, MCP virtual tools, subagents, workflows). However, output handling is heterogeneous: builtin results carry only text/result/refusal metadata, while process, MCP, Python, HTTP, and shell paths use different hardcoded output limits. Deferred tools reject blind calls with a didactic error instead of a low-friction schema-reissue protocol. Sandbox machinery exists but falls back to unconfined execution when bwrap is unavailable and does not yet model enterprise-grade command/domain policy composition.

Reference agents show the missing convergence point:

- Codex shell results expose session/chunk ids, original token count, output budget, wall time, and continuation semantics.
- Claude tools have explicit typed inputs, parallelism/isolation hints, and approval behavior.
- Devin composes approval scopes with OS-level sandbox scopes and fails closed when required isolation is unavailable.
- `agy` represents calls/results/diffs/tasks as typed interaction steps.

## 2. Scope

**In scope:**

- Canonical tool execution context, invocation identity, result envelope, error taxonomy, and telemetry contract.
- Output budgeting/truncation metadata and recovery handles for large outputs.
- Deferred-tool schema loading and blind-call reissue contract.
- Concrete behavioral specifications for core tools: file read/write/edit/patch, glob/grep, shell/PTY sessions, subagent invocation, todo/plan state, and MCP virtual tools.
- Sandbox policy model: enforcement modes, writable/read-denied scopes, network allow/deny lists, network mode, command-pattern exclusions, and precedence.
- Backward-compatible migration path from `IBuiltinChatTool`/`BuiltinToolResult`.
- Contract and integration tests.

**Out of scope:**

- Full implementation of a Codex-like JavaScript/Python meta-orchestration tool. This spec defines only the runtime seams needed by a later advanced spec.
- ACP protocol translation details; covered by `spec-04` and the existing ACP v1 implementation.
- Prompt budgeting; covered by `spec-02`.
- Subagent lifecycle orchestration details beyond the tool boundary; covered by `spec-03`.
- Replacing all existing tools in one commit. Migration must be incremental.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):

- `src/OpenWebUI.Infrastructure/ChatTools/IBuiltinChatTool.cs` — current builtin contract.
- `src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolRegistry.cs` — registration, max parallel, deferred metadata.
- `src/OpenWebUI.Infrastructure/ChatTools/ToolApprovalPolicy.cs` — tier derivation.
- `src/OpenWebUI.Infrastructure/ChatTools/PermissionRuleset.cs` and `src/OpenWebUI.Infrastructure/Services/PermissionRuleEvaluator.cs` — mode/user/durable permission behavior.
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs` — dispatch of builtin/external/MCP/python tools.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — agent-loop invocation, deferred tool handling, parallel dispatch, SSE emission.
- `src/OpenWebUI.Infrastructure/ChatTools/ChatProcessRunner.cs` and `PersistentShellService.cs` — process/session execution.
- `src/OpenWebUI.Infrastructure/Sandbox/` — bwrap, proxy, network/domain scope.
- `src/OpenWebUI.Infrastructure/Services/McpClientService.cs` — MCP virtual tools and output normalization.
- `src/OpenWebUI.Client/` — consumes `tool_result` payloads; must remain backward compatible.

**Files to read before implementing:**

- `CLAUDE.md` and `.claude/rules/global-rules.md`
- `src/OpenWebUI.Infrastructure/ChatTools/IBuiltinChatTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolRegistry.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/File*BuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ToolSearchBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `src/OpenWebUI.Infrastructure/Services/McpClientService.cs`
- `src/OpenWebUI.Infrastructure/Sandbox/SandboxExec.cs`
- `src/OpenWebUI.Infrastructure/Sandbox/SandboxScope.cs`
- `src/OpenWebUI.Infrastructure/Sandbox/SandboxedProcessRunner.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `docs/sdd/01-agent-teardown-matrix.md`
- `docs/sdd/02-gap-analysis-openwebuicode.md`

**Files to create or modify (implementation-time guide):**

```text
src/OpenWebUI.Application/Contracts/AgentToolContracts.cs       # new public contracts
src/OpenWebUI.Infrastructure/ChatTools/AgentToolResultMapper.cs # adapter/mapper
src/OpenWebUI.Infrastructure/ChatTools/ToolOutputHandleStore.cs # recovery handles
src/OpenWebUI.Infrastructure/ChatTools/ToolRuntimeTelemetry.cs  # event/telemetry helpers
src/OpenWebUI.Infrastructure/Sandbox/SandboxPolicy*.cs          # policy composition
src/OpenWebUI.Infrastructure/ChatTools/Tools/*.cs               # incremental adoption
src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
src/OpenWebUI.Client/                                          # additive rendering only
tests/OpenWebUI.Api.Tests/ChatTools/
tests/OpenWebUI.Api.Tests/Sandbox/
tests/OpenWebUI.Api.Tests/Runs/
docs/en/AGENT-FEATURES.md
docs/en/CHAT-AGENT-TOOLS.md
```

## 4. Requirements

### RF-001: Canonical `AgentToolResult` envelope

- **Description:** Introduce a provider-independent result envelope used internally for every tool execution and serialized additively into `tool_result.result` SSE payloads.
- **Rules:**
  - Existing `BuiltinToolResult` callers continue compiling during migration.
  - The model-facing `Text` remains a string; structured metadata must not be blindly concatenated into model context.
  - Secrets must already be scrubbed before entering the envelope.
- **Input → Output:** legacy/current tool execution → normalized envelope.

Proposed shape:

```csharp
public sealed record AgentToolResult(
    string InvocationId,
    string ToolName,
    ToolResultStatus Status,              // Succeeded | Failed | Refused | Cancelled | TimedOut
    string Text,
    object? StructuredPayload,
    ToolOutputInfo Output,
    ToolErrorInfo? Error,
    ToolRecoveryInfo? Recovery,
    IReadOnlyList<string> Warnings,
    ToolExecutionMetrics Metrics);

public sealed record ToolOutputInfo(
    long OriginalChars,
    long ReturnedChars,
    int? OriginalTokens,
    int? ReturnedTokens,
    bool Truncated,
    string? TruncationStrategy,           // Head | Tail | Middle | Lines | None
    int? MaxOutputChars,
    int? MaxOutputTokens);

public sealed record ToolRecoveryInfo(
    string? OutputHandleId,
    string? SessionId,
    string? ChunkId,
    string? ContinuationTool,
    object? ContinuationArgs);

public sealed record ToolExecutionMetrics(
    TimeSpan WallTime,
    int? ExitCode,
    bool SandboxUsed,
    string? SandboxMode,
    bool Cacheable);
```

### RF-002: Output budgets and recovery handles

- **Description:** Every output-producing tool must declare or inherit a bounded output policy and emit truthful truncation metadata.
- **Rules:**
  - Global defaults are configurable; per-tool overrides must be explicit and validated.
  - Large full output may be spilled to a durable artifact/handle only when the owning user/chat/run authorization scope is preserved.
  - A handle is opaque, expires by retention policy, and never exposes paths outside the authorized workspace.
  - `Truncated=true` must be machine-visible; silent truncation is a defect.
- **Input → Output:** oversized output → bounded model text + metadata + optional retrieval continuation.

### RF-003: Unified `ToolExecutionContext`

- **Description:** Introduce one execution context passed across builtin, MCP, workflow, and external tool paths.
- **Rules:**
  - Required fields: user id, chat id, run id, invocation id, workspace path, effective worktree/repo binding, permission mode, sandbox mode, cancellation token, and trace correlation id.
  - Optional fields: team id, parent run id, subagent id/depth, approval override snapshot, domain grants.
  - Context is immutable for one invocation; mutation requires a new invocation id.
- **Input → Output:** run/tool dispatch → context object consumed by all adapters.

### RF-004: Approval policy integration

- **Description:** Preserve current tier/mode/user-rule behavior while making the final decision part of the execution record.
- **Rules:**
  - Decision inputs include tool name, canonical action, resource candidates, tier, mode, user rules, durable approvals, admin policy, and explicit-approval requirements.
  - `deny` always wins over `ask`; `ask` wins over `allow` when sources conflict unless a documented admin precedence says otherwise.
  - Delivery/external side effects that currently disallow durable preauthorization must continue to require fresh owner consent.
  - The emitted approval event includes the effective policy reason code, not merely allow/deny.
- **Input → Output:** approval evaluation → `ToolApprovalDecision` persisted/emitted.

### RF-005: Schema validation and normalization

- **Description:** Validate model-provided JSON arguments against each tool schema before execution.
- **Rules:**
  - Validation errors are structured, concise, and marked retryable when the model can correct the call.
  - Unknown fields are rejected for strict schemas unless a tool explicitly permits extension data.
  - Canonical resource candidates must be derived before permission evaluation and sandbox evaluation.
  - Schema generation remains JSON Schema compatible with current provider tool calling.
- **Input → Output:** raw `JsonElement` arguments → validated typed/normalized arguments or structured validation error.

### RF-006: Deferred-tool blind-call reissue

- **Description:** Replace terminal didactic rejection of blind calls with a deterministic schema-loading reissue protocol.
- **Rules:**
  - When a deferred-only tool is called directly and arguments are syntactically valid JSON, the runtime loads the tool schema, validates arguments if the schema is available, and returns a retry observation instructing the model to re-issue the same logical call.
  - The observation must include a machine-readable `retryToolCall=true` marker in structured metadata.
  - Invalid arguments after schema load return normal validation errors.
  - Recursive reissue is forbidden: the reissued call executes normally or fails validation.
  - The existing `tool_search` path remains available and unchanged.
- **Input → Output:** blind deferred call → schema loaded + reissue observation → reissued executable call.

### RF-007: Unified shell/PTY session contract

- **Description:** Consolidate shell execution and persistent shells behind one session-aware contract.
- **Rules:**
  - Shell result metadata includes `sessionId`, `chunkId`, `exitCode`, `wallTime`, `shellReused`, `shellReset`, `shellExited`, truncation information, and sandbox mode.
  - Interactive sessions support bounded stdin writes/polling without exposing unrestricted terminal access outside the authorized workspace.
  - Timeouts are enforced independently from output-yield time.
  - Environment secrets remain scrubbed and fingerprinted; shell reuse must be invalidated when env/sandbox policy changes.
  - Destructive/risky commands continue through `CommandRiskClassifier` fail-closed behavior.
- **Input → Output:** command + session options → normalized process/session result with continuation metadata.

### RF-008: File mutation/read tool contracts

- **Description:** Normalize file tools around explicit path authorization, deterministic limits, conflict detection, and diff evidence.
- **Rules:**
  - Reads expose line/byte range, total size when cheaply known, encoding assumptions, truncation metadata, and optional continuation handles.
  - Writes/edits/patches return changed file paths, diff/stat summary, checkpoint id when available, and post-edit diagnostics ids when enabled.
  - Existing hashline/resilient edit behavior is preserved; this spec standardizes result metadata rather than replacing those algorithms.
  - Paths outside workspace require the existing external-directory permission path.
- **Input → Output:** file operation → mutation/read envelope with diff/truncation/recovery metadata.

### RF-009: Search tool contracts

- **Description:** Normalize glob/grep behavior.
- **Rules:**
  - Deterministic sort order unless explicitly documented otherwise.
  - Result caps and offset/continuation metadata are explicit.
  - Regex errors are structured validation errors.
  - Binary files, hidden files, ignored files, and symlink behavior are documented per tool.
- **Input → Output:** pattern/path/options → bounded deterministic results + continuation metadata.

### RF-010: Subagent, todo, and MCP normalization

- **Description:** Adapt high-level existing tools to the same envelope without changing their user-facing behavior.
- **Rules:**
  - `delegate_task` returns child run ids, status, team/sidekick identifiers, structured-output validation state, and cancellation/resume handles in the normalized envelope.
  - Todo/plan tools return machine-readable task state and preserve compaction survival semantics.
  - MCP tools normalize content blocks into text + structured payload while preserving original MIME/type metadata where feasible.
  - External HTTP/python tools follow the same timeout/output/error taxonomy.
- **Input → Output:** high-level tool execution → normalized envelope with domain-specific structured payload.

### RF-011: Sandbox enforcement and policy composition

- **Description:** Upgrade sandbox configuration into an explicit policy lattice.
- **Rules:**
  - Modes: `disabled`, `optional-degraded`, `required`, `strict`.
  - `required` fails tool execution when confinement cannot initialize; `strict` additionally forbids all exclusions and ambient network.
  - `optional-degraded` preserves current availability-oriented behavior but must emit a prominent warning event and audit record.
  - Writable paths derive from approved write scopes plus workspace; read-deny paths remain hidden.
  - Domain policy supports exact, wildcard-subdomain, and apex+subdomain allow/deny rules. Deny wins over allow.
  - Network mode supports `full` and `limited` (safe methods only) where enforceable by the proxy.
  - Exclusions become command-pattern rules (`Exec(...)`-like canonical form) rather than only tool names.
  - Within one source, the most specific matching rule wins. Across user/team/admin sources, `deny > ask > allow`; admin deny cannot be overridden.
- **Input → Output:** tool invocation + command/path/network intent → effective sandbox policy or fail-closed error.

### RF-012: Runtime telemetry and replay evidence

- **Description:** Emit normalized events and metrics for every invocation.
- **Rules:**
  - Events include invocation id, tool, status, tier, decision reason, output sizes, truncation, sandbox mode, wall time, child run id, and error code.
  - No raw secrets or full sensitive command output may be logged.
  - Telemetry must support replay/audit without requiring full model context.
- **Input → Output:** execution lifecycle → SSE/run events + structured logs/metrics.

### RF-013: Backward compatibility and migration

- **Description:** Migration must not break existing tools or clients.
- **Rules:**
  - Existing `BuiltinToolResult` JSON fields consumed by the Blazor client remain present.
  - New envelope fields are additive.
  - Tools can migrate incrementally behind adapters; un-migrated tools receive conservative default metadata.
  - A contract test must enumerate every registered tool and assert schema validity, tier presence, output policy presence, and error taxonomy coverage.
- **Input → Output:** legacy tool → adapter-generated normalized envelope.

**Business rules / invariants:**

- A tool may never report success when it was refused, cancelled, timed out, or failed validation.
- Silent truncation is forbidden.
- Approval metadata must reflect the actual decision path.
- Sandbox weakening must be explicit, configured, audited, and never silent.
- Handles/artifacts inherit the authorization boundary of the run/chat/user that created them.
- New runtime behavior must not bypass plan-mode restrictions or delivery fresh-consent rules.

## 5. API Contract (if applicable)

No new public REST endpoint is required for the base runtime. The canonical additive SSE payload contract is:

**Event:** `tool_result`

```json
{
  "callId": "call-123",
  "name": "shell_exec",
  "result": {
    "invocationId": "inv-01J...",
    "toolName": "shell_exec",
    "status": "succeeded",
    "text": "bounded model-facing output",
    "exitCode": 0,
    "output": {
      "originalChars": 81234,
      "returnedChars": 16000,
      "truncated": true,
      "truncationStrategy": "head",
      "maxOutputChars": 16000
    },
    "recovery": {
      "outputHandleId": "out-01J...",
      "sessionId": "shell-main",
      "chunkId": "chk-0003"
    },
    "sandbox": {
      "used": true,
      "mode": "required",
      "degraded": false
    },
    "metrics": {
      "wallTimeMs": 842
    }
  }
}
```

**Validation error payload:**

```json
{
  "status": "failed",
  "error": {
    "code": "tool_arguments_invalid",
    "retryable": true,
    "message": "Missing required property 'path'.",
    "schemaPath": "#/required"
  }
}
```

**Expected errors:** structured `tool_arguments_invalid`, `tool_permission_denied`, `tool_timeout`, `tool_cancelled`, `tool_output_too_large`, `sandbox_unavailable`, `tool_upstream_error`, `tool_internal_error` — no secrets or PII in messages.

## 6. Acceptance Criteria

- [ ] **Given** a builtin tool that produces output below budget **when** it completes **then** the emitted result includes `truncated=false`, original/returned sizes, wall time, invocation id, and status `succeeded`.
- [ ] **Given** shell output above the configured budget **when** the command completes **then** model text is bounded, `truncated=true`, and a recovery handle/chunk/session id is present when continuation is possible.
- [ ] **Given** an un-migrated legacy tool **when** it executes **then** the adapter emits conservative normalized metadata without changing its existing text or client-visible result fields.
- [ ] **Given** a syntactically valid blind call to a deferred-only tool **when** the schema can be loaded **then** the first response carries `retryToolCall=true` and the reissued call is executable without another `tool_search` roundtrip.
- [ ] **Given** invalid arguments for a loaded deferred tool **when** validation runs **then** the response is a retryable structured validation error and no side effects occur.
- [ ] **Given** `Sandbox:Mode=required` and missing bwrap **when** a sandboxed command is attempted **then** execution fails closed with `sandbox_unavailable` and no unconfined process starts.
- [ ] **Given** a denied domain and an allowed parent domain **when** network policy is evaluated **then** deny wins and the proxy/audit event identifies the denied rule class.
- [ ] **Given** overlapping command exclusion rules **when** one is more specific **then** the most specific source-local rule wins; across user/team/admin sources `deny > ask > allow`.
- [ ] **Given** parallel-safe read-only tools in one round **when** the dispatcher executes them **then** each invocation has a distinct invocation id and independent cancellation/result metadata.
- [ ] **Given** plan mode and a write-capable tool other than `plan_exit` **when** it is invoked **then** the normalized refusal preserves the current plan-mode restriction and includes a policy reason code.
- [ ] **Given** a large file read **when** the byte/line cap is reached **then** the result includes exact range/offset continuation arguments rather than only a prose truncation note.
- [ ] **Given** an MCP tool returning mixed content blocks **when** normalized **then** model text is concise while MIME/type metadata is preserved in structured payload.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Output contains a secret before scrubbing | shell output with token-like value | scrubbed once, no secret in text/metadata/logs |
| Tool throws `OperationCanceledException` | user stops run mid-tool | status `cancelled`, no retry, partial artifacts marked partial |
| Sandbox exclusion command cannot be parsed | empty/unparseable shell command | fail closed; no ambient execution |
| Recovery handle expires | retrieval after retention expiry | structured `not_found/expired` error; no authorization bypass |
| Result JSON exceeds client rendering limits | huge structured payload | client receives bounded/additive payload; full artifact access remains scoped |

## 7. Task Plan (agent execution)

- [ ] **T1 — Discovery:** read current contracts/call sites listed in section 3 and inventory all registered tools, output caps, sandbox paths, and client consumers.
- [ ] **T2 — Contract definition:** implement additive contracts/enums/records and adapter mapping for legacy `BuiltinToolResult`.
- [ ] **T3 — Runtime integration:** thread invocation/context/decision metadata through `ToolExecutor` and `ChatRunExecutor` without changing tool behavior.
- [ ] **T4 — Output accounting:** implement output policies, truncation metadata, and scoped recovery handles for shell/process/file/search/MCP paths.
- [ ] **T5 — Deferred reissue:** implement schema-load/reissue protocol and recursion guard.
- [ ] **T6 — Sandbox policy:** implement enforcement modes, command exclusions, domain denies, network mode, precedence, and audit events.
- [ ] **T7 — Client compatibility:** add additive rendering where useful; preserve existing behavior when new metadata is absent.
- [ ] **T8 — Tests:** unit/integration/contract coverage for every acceptance criterion and edge case.
- [ ] **T9 — Documentation:** update tool/agent docs with migration guidance and output-policy defaults.
- [ ] **T10 — Validation/PR:** run required build/tests and open implementation PR only after explicit spec approval.

**7.1 Validation strategy by type/stack**

| Type / Stack | Required evidence |
|---|---|
| .NET backend | NUnit unit tests for policy/envelope/validation; integration tests for dispatch, shell, MCP adapter, sandbox evaluation; minimum 80% coverage for new/changed logic. |
| Blazor client | Component/contract tests only where rendering changes; no visual regression requirement for additive hidden metadata. |
| Docs | Update `docs/en/AGENT-FEATURES.md` and tool docs; link check manually or with repo tooling if available. |
| Security | Tests prove fail-closed sandbox behavior and secret scrubbing; no credentials in fixtures. |

## 8. Organization Guardrails (mandatory)

- Do not commit directly to `main`; use an implementation branch and PR.
- Do not modify `.github/workflows/` without explicit human review.
- Do not commit secrets, `.env`, SQLite databases, or real provider credentials.
- Do not use `--no-verify` or force-push without explicit approval.
- Preserve current fail-closed `CommandRiskClassifier` behavior for empty/unparseable risky commands.
- Do not broaden external network access silently; all network policy expansion must be explicit and auditable.
- XML documentation is required for new public APIs.

## 9. Definition of Done

> To be completed only during implementation after this Draft is reviewed and approved.

- [ ] All requirements RF-001 through RF-013 implemented.
- [ ] All acceptance criteria covered by passing tests or documented validation evidence.
- [ ] Contract test covers every registered builtin tool.
- [ ] Sandbox fail-closed behavior covered by tests that do not require host bwrap mutation.
- [ ] No secret/PII appears in telemetry fixtures or logs.
- [ ] `dotnet build` and relevant `dotnet test` suites pass locally.
- [ ] Documentation updated.
- [ ] PR opened from an implementation branch after approval.

## Open Questions / Pending Ambiguity

- **Default output budgets:** proposed initial defaults are 16 KiB shell/process, 8 KiB fetch, 4 KiB external/MCP legacy compatibility, but final values should be chosen with token-usage measurements.
- **Artifact retention:** should large-output handles use the existing run-artifact retention policy or a shorter security-oriented TTL? Proposed default: run-artifact retention, encrypted at rest only if existing storage already does so.
- **Sandbox default mode:** preserve current availability behavior as `optional-degraded` initially; stricter modes opt-in. Enterprise multi-tenant deployments should document `required` as recommended.
- **Meta-orchestration seam:** whether the later composition tool should be JavaScript in an embedded engine or the existing Python eval kernel. This decision is intentionally deferred to the advanced phase in `spec-05`.

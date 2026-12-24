# SPEC-20261224-tool-invocation-identity

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `tool-invocation-identity` |
| Type | `Feature / Refactor` |
| Stack | `.NET 10 / C# 14 / ASP.NET Core / NUnit / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798118182-execution-context` |
| Ticket | `spec-01-unified-tool-runtime` RF-003/RF-012 |
| Status | `Done` |

## 1. User Story

**As a** operator or machine consumer auditing agentic tool execution
**I want** every logical tool invocation to carry a canonical runtime-generated invocation identity, independent of provider-supplied call ids
**So that** replay, telemetry, parallel execution and future execution-context migration can correlate work reliably even when providers emit duplicate, missing or unstable call ids.

**Problem context:**
`docs/sdd/specs/spec-01-unified-tool-runtime.md` RF-003 requires a canonical immutable execution context with invocation identity, and RF-012 requires replay/audit telemetry. The runtime envelope currently uses `ProviderToolCall.Id` directly as `runtime.invocationId`; that was an intentional compatibility step in `SPEC-20261223-tool-result-runtime-envelope`, but it is not canonical identity: providers own that value and may duplicate, omit or change it. Builtin execution also receives only a run-level `BuiltinToolContext`, so a tool cannot distinguish two concurrent invocations inside the same run without inferring it from provider data.

This slice deliberately supersedes only the initial `runtime.invocationId = call.Id` adapter decision. It does not implement the complete canonical execution context required by the blueprint.

## 2. Scope

**In scope:**

- Generate one canonical invocation id per logical provider tool call in the central tool pipeline before repair, gate, sequential/parallel dispatch or retry.
- Use the canonical invocation id in `runtime.invocationId` and expose the provider-supplied id additively as `runtime.providerCallId` when it is safe scalar telemetry.
- Extend the immutable builtin execution context with additive `InvocationId` and `ProviderCallId` values using a per-invocation `with` snapshot; never mutate the run-level context object.
- Preserve invocation identity across argument repair, approval/gate outcome, internal retries, sequential execution, parallel execution and result publication for the same logical call.
- Keep the external SSE `callId` unchanged as the provider call correlation key.
- Focused NUnit coverage and bilingual operational documentation.

**Out of scope:**

- Full canonical execution context with permission mode, sandbox mode, team id, parent run/subagent depth, approval snapshot, domain grants or trace parent propagation.
- Changing command schemas, approval/risk behavior, sandbox/outposts/remote execution, PTY/streaming, output recovery policy, provider protocols, client rendering, migrations, workflows/CI or environment variables.
- Requiring providers to produce unique ids, backfilling historical events or changing old payloads.
- Persisting a new invocation table/entity or adding public REST endpoints.
- Canonical invocation identity for non-`ChatPipeline` legacy endpoints that never publish the unified envelope.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs` — normalized `ProviderToolCall` contract.
- `src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolContext.cs` — immutable builtin context snapshot.
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs` — safe runtime projection.
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs` — central generation/propagation point before repair/gate/execution/publication.
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs` — receives the invocation-aware context for builtin and transport paths without changing transport behavior.
- `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs` and `ToolResultRuntimeEnvelopeTests.cs` — focused red/green coverage.
- `docs/pt/ADE-HARNESS.md` and `docs/en/ADE-HARNESS.md` — operational contract.

**Files to read before implementing:**

- `CLAUDE.md` and `.claude/rules/global-rules.md`
- `docs/sdd/specs/spec-01-unified-tool-runtime.md` RF-003/RF-012
- `docs/specs/SPEC-20261223-tool-result-runtime-envelope.md`
- `docs/specs/SPEC-20261224-shell-runtime-telemetry.md`
- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolContext.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261224-tool-invocation-identity.md
src/OpenWebUI.Infrastructure/Services/ProviderService.cs
src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolContext.cs
src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs
src/OpenWebUI.Api/Completions/ChatPipeline.cs
tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs
tests/OpenWebUI.Api.Tests/ToolResultRuntimeEnvelopeTests.cs
tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001 — Canonical invocation identity

- **Description:** every logical provider tool call entering the central tool pipeline receives a canonical runtime-generated invocation id.
- **Rules:**
  - Format is `inv-` followed by 32 lowercase hexadecimal characters.
  - The id is generated once before argument repair/gating and remains attached to the same logical call across repair, gate, sequential/parallel execution, internal retries and publication.
  - Two calls in one batch must have distinct invocation ids even when their provider ids, names and arguments are identical.
  - An existing valid invocation id already attached to the normalized call may be preserved for future resume/replay paths; missing or invalid values are replaced.
  - Invocation ids are runtime telemetry identifiers, not secrets and not bearer tokens.
- **Input → Output:** provider call batch → each call with valid unique canonical invocation id.

### RF-002 — Immutable per-invocation builtin context

- **Description:** builtin execution receives an immutable per-invocation context snapshot containing the canonical identity.
- **Rules:**
  - `BuiltinToolContext` gains additive optional `InvocationId` and `ProviderCallId` fields without breaking existing constructors.
  - The central execution path creates a `with` snapshot per invocation; it must not mutate or reuse a mutable run-level context object for invocation identity.
  - Run/chat/user/workspace/model/attachment fields remain unchanged.
  - External HTTP/MCP/Python transports are not required to consume the context fields in this slice, but the same invocation-aware context object is the only execution context passed through `ToolExecutor`.
- **Input → Output:** run-level context + canonical invocation → immutable invocation-scoped context consumed by execution.

### RF-003 — Runtime envelope projection

- **Description:** unified result telemetry uses canonical invocation identity while preserving provider correlation.
- **Rules:**
  - `runtime.invocationId` is the canonical invocation id, superseding the initial adapter behavior that copied provider `call.Id` directly.
  - `runtime.providerCallId` is additive and contains the provider-supplied id only when it is a nonempty safe scalar of at most 128 chars composed of lowercase letters, digits, hyphen or underscore; otherwise it is omitted.
  - The outer SSE `callId` remains exactly the provider call id and is not renamed or replaced.
  - Runtime metadata must not copy arguments, output content, commands, URLs, file contents, raw workspace paths or secrets.
- **Input → Output:** logical call with canonical id + provider id → envelope with canonical invocation id and safe provider correlation.

### RF-004 — Compatibility boundaries

- **Description:** the identity migration is additive outside the meaning of `runtime.invocationId` and does not alter tool behavior.
- **Rules:**
  - Tool arguments, approval decisions, retry count, output text, output handles, shell telemetry, error taxonomy and existing outer SSE event names stay unchanged.
  - `agentRuntime.unifiedEnvelope=false` continues to suppress the entire additive runtime envelope, including the new provider correlation field.
  - Legacy/non-envelope endpoints are not required to expose invocation identity in this slice.
- **Input → Output:** same tool call before/after slice → same semantic execution, enriched runtime metadata when envelope is enabled.

### RF-005 — Documentation

- **Description:** pt-BR/en-US operational docs explain canonical invocation identity and provider call correlation.
- **Rules:** document format, uniqueness scope, stability across retries/parallel execution, `providerCallId` safety filtering and the fact that old events may use provider ids directly as `runtime.invocationId` because the contract evolved.
- **Input → Output:** operator reading docs → correct correlation/replay expectations.

## 5. API Contract

No REST endpoint or SSE event name changes. When the unified envelope is enabled, `tool_result.result.runtime` becomes:

```json
{
  "schemaVersion": 1,
  "invocationId": "inv-0123456789abcdef0123456789abcdef",
  "providerCallId": "call-1",
  "tool": "builtin:file_read",
  "status": "success",
  "wallTimeMs": 3
}
```

`providerCallId` is optional. `runtime.invocationId` in events emitted before this slice may equal the provider call id; consumers must treat the outer `callId` as the stable provider-correlation key for historical replay.

## 6. Acceptance Criteria

- [x] **Given** two parallel calls with the same provider id, name and arguments **when** they execute **then** their builtin contexts and runtime envelopes carry distinct canonical invocation ids.
- [x] **Given** a provider call id `call-1` **when** the result is published **then** `runtime.invocationId` matches `^inv-[0-9a-f]{32}$`, `runtime.providerCallId` is `call-1`, and the outer event correlation remains `callId=call-1`.
- [x] **Given** argument repair and internal retry of one logical call **when** execution completes **then** all attempts use the same invocation id rather than generating a new one per attempt.
- [x] **Given** a run-level `BuiltinToolContext` reused across calls **when** two invocations execute **then** the original context remains without invocation identity and each tool sees a distinct immutable snapshot.
- [x] **Given** provider id containing uppercase/control/unsafe characters **when** the runtime envelope is projected **then** `providerCallId` is omitted while canonical invocation identity remains present.
- [x] **Given** `agentRuntime.unifiedEnvelope=false` **when** execution publishes **then** neither `invocationId` nor `providerCallId` runtime metadata is added.
- [x] **Given** approval denial before execution **when** result is published **then** the denial envelope still carries the same canonical invocation identity generated before the gate.
- [x] **Given** shell telemetry in the same result **when** envelope is serialized **then** shell fields remain intact and no command/output/path/secret appears in invocation metadata.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| empty provider id | `Id=""` | canonical id still generated; `providerCallId` omitted |
| duplicate provider ids in parallel batch | same id twice | distinct canonical invocation ids |
| existing valid invocation id | future replay/resume input | preserved for that logical invocation |
| invalid preattached invocation id | wrong format | replaced before execution |
| exception then retry | transient execution exception | retry keeps same invocation id |
| envelope disabled | config false | no runtime metadata |

## 7. Task Plan

- [x] **T1 — Red tests:** add failing unit/integration tests for duplicate ids, canonical format, provider correlation, immutable context snapshots, retry stability, unsafe provider id filtering, denial and flag-off behavior.
- [x] **T2 — Contract fields:** extend `ProviderToolCall` and `BuiltinToolContext` additively with invocation identity fields and XML documentation.
- [x] **T3 — Pipeline propagation:** generate/validate canonical identity before repair/gate and pass invocation-scoped immutable context into execution.
- [x] **T4 — Envelope projection:** use canonical invocation id and project safe provider call id.
- [x] **T5 — Docs:** update pt-BR/en-US operational docs.
- [x] **T6 — Validation/PR:** Release `--no-incremental` build, focused/regression tests, guards, QA review, PR, CI/Qodana/review, green merge, post-merge validation and archival.

**7.1 Validation strategy:**

- NUnit unit tests for pure envelope projection and context contracts.
- Pipeline integration tests using the mock provider, including parallel duplicate provider ids and retries.
- Existing shell/envelope/output-recovery regressions must remain green.
- `check-spec-status` and `check-docs-parity` green.
- No new dependencies, migrations, workflows or environment variables.

## 8. Organization Guardrails

- Never commit directly to `main`; use branch + PR.
- Do not modify `.github/workflows/`.
- Do not commit secrets, `.env` or SQLite databases.
- Comments and test names in pt-BR; code/commits in English; operational documentation in pt-BR/en-US.
- No suppressions, NOSONAR, pragmas or `ExcludeFromCodeCoverage`.
- Do not expand scope to full canonical execution context, sandbox/outposts/remote execution, ACP, UI, PTY streaming or output-policy changes.

## 9. Definition of Done

- [x] RF-001 through RF-005 implemented.
- [x] Acceptance criteria covered by passing tests.
- [x] Edge cases handled.
- [x] Release `--no-incremental` build and focused/regression tests green.
- [x] `check-spec-status` and `check-docs-parity` green.
- [x] No schema, approval/risk, sandbox, output recovery, UI, workflow, env var or migration change outside scope.
- [x] Invocation metadata contains no output, arguments, commands, URLs, file contents, raw workspace paths or secrets.
- [x] Final implementation reached green integrated post-merge main; the early external merge and fix-forward are documented in `Delivered`.

**Next action after DoD is complete:** continue canonical execution context with permission/sandbox/trace fields or choose another small `spec-01` runtime seam.

## Open Questions / Pending Ambiguity

- None for this slice.

## Delivered

- Implementation delivered in `main` by [PR #1073](https://github.com/afonsoft/OpenWebUiCode/pull/1073), squash merge `6bccf9f1` (`feat: add canonical tool invocation identity`). The PR was merged externally before the final CI gates completed.
- Post-merge validation of `6bccf9f1` found 17 new Qodana findings and one NUnit failure in `DeferredReemitida_ArgumentsViolamSchema_NaoExecuta`; the NUnit failure was a false positive because random canonical invocation hex could contain the substring `42` used by the broad raw-payload leak assertion.
- Fix-forward [PR #1074](https://github.com/afonsoft/OpenWebUiCode/pull/1074), squash merge `222fc002` (`fix: clean invocation identity qodana findings`), fixed the Qodana findings without suppressions and made the leak assertion exclude safe random runtime identifiers while still checking semantic payload fields.
- Implementation validation before #1073: Release `--no-incremental` build clean; focused/regression tests 473/473 green; documentation/SPEC/client guards green. Fix-forward validation before #1074: Release `--no-incremental` build clean and focused regression 24/24 green.
- Final PR validation before merging #1074: 26 checks passing, 0 failures, 2 skipped, including Qodana, SonarQube, CodeQL and `Tests + Coverage Gate (NUnit)`.
- Post-merge validation of integrated `main` commit `222fc002`: 26 checks passing, 0 failures, 1 skipped, including `Tests + Coverage Gate (NUnit)`, Qodana, SonarQube, CodeQL and security scans.
- Independent child-session review and manual Devin Review were unavailable because the organization quota/billing was exhausted; the final merge proceeded under the user's explicit green-merge authorization after all required checks were green.

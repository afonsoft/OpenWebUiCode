# SPEC-20261227-mcp-elicitation-bridge

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `mcp-elicitation-bridge` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798341320-mcp-elicitation-bridge` |
| Ticket | `roadmap phase 3 / spec-04 RF-009` |
| Status | `Implemented` (merge #1132, validação pós-merge na mesma main verde) |

## 1. User Story

**As a** maintainer of the MCP integration
**I want** MCP server elicitation requests to be bridged to the canonical question/approval interaction of the owning chat run
**So that** MCP tools can collect missing user input through the same audited, fail-closed UX as `ask_user` instead of silently failing or bypassing user consent.

**Problem context:**

`spec-04` RF-009 requires an MCP elicitation bridge. Today `McpClientService` never advertises the elicitation client capability, so compliant servers cannot elicit; non-compliant ones receive a transport-level method error. The MCP SDK (`ModelContextProtocol.Core` 2.4.1) already ships typed client support: `McpClientHandlers.ElicitationHandler`, `ElicitRequestParams` (form/url modes, message, primitive JSON-schema subset) and `ElicitResult` (`accept`/`decline`/`cancel` actions plus content). Meanwhile the run executor already owns a canonical user-interaction gate: `builtin:ask_user` publishes a durable approval-gate fact, emits `question_asked`, waits bounded time for the owner, and never treats timeout/cancel/EOF as an answer. This slice bridges the two — only where that canonical gate exists.

## 2. Scope

**In scope:**

- Advertise the MCP `elicitation` client capability in **form mode only**, exactly when the connection serves a run-mediated tool execution with a live bridge context (user/chat/run identity + canonical question gate). Discovery, refresh, list, resource/prompt reads, and non-run callers (automation, DeepWiki, recovery probes) never advertise it.
- Map a form elicitation request to the canonical question gate:
  - durable `ApprovalGateOpened` fact before publishing (same recovery discipline as `ask_user`);
  - `question_asked` SSE + `run.question_asked` bus events with scrubbed/truncated untrusted server text;
  - bounded owner wait reusing the approval/question resolution endpoints — no new UI surface.
- Schema-driven mapping for the SDK primitive subset, capped at 5 properties (the existing form cap):
  - `string` (with min/maxLength validation), `number`/`integer` (with min/max validation), `boolean`, single-select enums (untitled, titled, legacy `enumNames`) — enum values become question options.
  - Free text is never accepted for enum/boolean properties; optional empty answers are omitted from content.
- Validate every answer against the server-provided schema before building `ElicitResult`; any validation failure → `decline` with empty content (never send malformed or partially fabricated data).
- Cancellation, owner refusal, timeout, run interruption, EOF/transport disposal → `cancel` or `decline` action with no content; never affirmative, never sensitive data.
- Extend the MCP operation timeout only for elicitation-capable calls so the owner interaction window fits (bounded), keeping the 30s default everywhere else.
- Focused tests: fake-MCP end-to-end elicitation over stdio, handler unit tests, schema validation matrix, fail-closed matrix, capability advertisement matrix.
- Bilingual docs (pt-BR/en-US) describing behavior and limits.

**Out of scope:**

- URL-mode elicitation (`Mode == "url"`) — always `decline`; no navigation, no `notifications/elicitation/complete` flow.
- Multi-select enum arrays, nested objects, arrays, or schemas with more than 5 properties — `decline` fail-closed.
- MCP roots, sampling, persistent sessions, subscriptions.
- Auto-filling secrets or pre-submitting defaults without owner interaction. Schema `default` values may be shown as option labels but are never submitted unless the owner actually confirms.
- Autonomous/auto-pick presets answering elicitation automatically (unlike `ask_user` auto-pick, elicitation answers go to an external server — owner-only by default in this slice).
- Resuming/rehydrating elicitation waits after process restart beyond the existing conservative gate-recovery behavior.

## 3. System Behavior Contract

**Current behavior:** client never advertises `elicitation`; servers cannot elicit user input mid-call.

**Requested behavior:**

```text
MCP tools/call (run-mediated, bridge active)
  → server sends elicitation/create (form, supported schema)
  → canonical question gate (durable fact + question_asked + bounded wait)
  → owner answers / refuses / timeout / cancel
  → schema-validated ElicitResult accept | decline/cancel without content
  → server continues or fails the tool call; output flows through existing bounded path
```

**Expected errors:** `mcp_elicitation_invalid` (unsupported schema/request, non-retryable for that call), `mcp_elicitation_declined` (owner refusal/timeout/cancel surfaced to the model as tool output text, not a run failure). Neither copies answers, schema, secrets, or server free text into error metadata.

## 4. Requirements

### RF-001: Capability advertisement honesty

- The `elicitation` client capability is advertised in form mode only, and only on connections created for run-mediated tool execution with a live bridge.
- List/refresh/read/discovery connections and non-run callers never advertise it.
- URL mode is never advertised; `Mode == "url"` requests receive `decline`.
- Roots and sampling capabilities remain unadvertised (out of scope).

### RF-002: Canonical gate bridge

- A form elicitation request publishes the same durable + live events as `builtin:ask_user` before waiting, with gate `mcp_elicitation` and untrusted server text scrubbed/truncated.
- The wait is bounded (same ceiling as approval waits); timeout/cancel/refusal never returns content.
- Each schema property maps to at most one question item; enum values map to options; the owner's multi-form answers realign to schema properties by index.

### RF-003: Schema validation and content construction

- Supported property types: `string`, `number`, `integer`, `boolean`, single-select enum variants.
- Constraints enforced before returning: required-ness, min/maxLength, minimum/maximum, enum membership, boolean parsing.
- Answers are typed per schema (`JsonElement` string/number/boolean); optional unanswered properties are omitted, never null.
- Any unsupported/invalid schema shape (url mode, multi-select, nested, array, >5 properties, missing schema) short-circuits to `decline` before any user interaction.
- Validation failure after owner input → `decline` with empty content; the wait does not re-ask in this slice.

### RF-004: Fail-closed lifecycle

- Owner refusal, timeout, run cancellation, transport EOF/disposal, or handler exception → `cancel`/`decline` with empty content; no exception escapes the handler into the transport loop.
- Validation errors, events, logs, and telemetry never copy answer values, schema payloads, secrets, or untrusted free text beyond the scrubbed/truncated question rendering already used by `ask_user`.
- Secrets are never auto-filled; all content originates from explicit owner input in this interaction.

### RF-005: Timeout model

- Non-eliciting connections keep the 30s operation timeout unchanged.
- Elicitation-capable calls use a bounded extended timeout covering the owner-wait ceiling plus margin; the extension applies only when the bridge is active for the call.
- The owner wait itself keeps the canonical bounded timeout independent of transport state.

### RF-006: Tests and docs

- Fake-MCP stdio fixture exercises `initialize` (capability advertisement asserted) and a mid-call `elicitation/create` round-trip end-to-end.
- Matrix tests: supported schema accepted+validated, wrong type rejected, required blank rejected, enum non-member rejected, url mode declined, multi-select declined, oversized schema declined, timeout/cancel/refusal produce no content, capability absent without bridge.
- Docs in pt-BR/en-US describe the bridge, limits, and fail-closed behavior.

## 5. Technical Design

### 5.1 Architecture

- Infrastructure-level abstraction `IMcpElicitationBridge` plus neutral contracts (`McpElicitationForm`/`Field`/`Reply` — no SDK types) so the API implementation never touches the protocol: the infrastructure layer owns schema translation (`McpElicitationHandler.TryMapForm`), answer validation and typed content construction (`TryBuildContent`), and the fail-closed handler decision table.
- The bridge implementation lives in the API layer as an executor-scoped adapter (`RunMcpElicitationBridge`, nested in `ChatRunExecutor`) reusing the canonical question gate: durable `ApprovalGateOpened` fact, `question_asked` SSE + bus events, bounded `ChatRunApprovals` wait. Pure mapping logic lives in `McpElicitationQuestionMapper` (unit-tested). No auto-pick presets: elicitation answers go to external servers, owner-only in this slice.
- The bridge is carried on `BuiltinToolContext.ElicitationBridge` (null outside run-mediated executions); `ToolExecutor` passes it to `McpClientService.CallToolDetailedCoreAsync`, which registers `ElicitationHandler` and advertises the form capability on the per-call connection only when the bridge is present. Discovery/refresh/read/non-run callers never pass one.
- The handler never blocks synchronously; it awaits the bridge and always returns a well-formed `ElicitResult`; exceptions never escape into the transport loop.

### 5.2 Handler decision table

| Condition | Result |
| --- | --- |
| `Mode == "url"` | `decline`, no content, no interaction |
| schema missing/unsupported/nested/array/multi-select/>5 props | `decline`, no interaction |
| owner answers valid | `accept` + typed validated content |
| owner answers invalid per schema | `decline`, no content |
| owner refuses/skips | `decline`, no content |
| timeout/cancel/EOF/run interrupted/handler error | `cancel` (or `decline`), no content |

### 5.3 Data mapping

- Property order is stable (schema object order) so answers realign by index.
- `boolean` renders as two fixed options; enum renders schema values/titles as options; string/number render free-text input.
- Content values: string as typed, numbers invariant-culture parsed, booleans parsed; enum raw value string.

### 5.4 Caching/accounting

- No new caches. Output accounting unchanged: the tool result flows through the existing bounded path. Elicitation questions/answers follow the exact scrub/truncate/persistence rules of `ask_user`; no new telemetry copies content.

## 6. Acceptance Criteria

- [ ] **Given** a fake stdio MCP server that elicits mid-call **when** a run-mediated tool executes with bridge **then** the initialize handshake advertises form elicitation and the server receives a schema-valid `accept` result after the owner answer.
- [ ] **Given** the same call without bridge context (discovery/refresh/non-run) **when** initialize completes **then** no elicitation capability is advertised.
- [ ] **Given** url mode, multi-select, nested, or >5-property schemas **when** elicitation arrives **then** decline is returned before any user interaction and no question event is published.
- [ ] **Given** owner refusal, timeout, or run cancellation **when** waiting **then** the server receives decline/cancel with empty content and the run continues with a non-fatal tool output message.
- [ ] **Given** answers violating required/type/enum/length constraints **when** validated **then** no content is returned to the server.
- [ ] **Given** any handler exception or transport EOF **when** resolving **then** the transport loop survives and no affirmative result is sent.
- [ ] **Given** a slow non-eliciting tool on a bridged call **when** it completes within the extended bounded timeout **then** behavior is unchanged except the ceiling documented in RF-005.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Server elicits though capability never advertised | non-compliant server | handler absent → SDK method error; no user interaction |
| Duplicate property names / empty properties | malformed schema | decline, no interaction |
| Required boolean unanswered | blank answer | decline, no content |
| Enum with default but no owner confirmation | owner skips | no default submitted |
| Answer text contains secret-looking content | owner-typed | passes through exactly like `ask_user` (owner's explicit choice); never logged |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests:** extend fake-MCP stdio fixture for elicitation; failing tests for capability advertisement matrix, accept round-trip, decline/validation matrix, fail-closed matrix.
- [x] **T2 — Bridge plumbing:** `IMcpElicitationBridge` abstraction, scope threading through `ToolExecutor`/`BuiltinToolContext`, API-layer implementation reusing the canonical gate.
- [x] **T3 — Handler + schema validation:** capability/handler wiring in `CreateClientOptions`/`ConnectAsync`, decision table, typed content construction, extended timeout for bridged calls.
- [x] **T4 — Green focused tests** including stdio end-to-end.
- [x] **T5 — Docs pt-BR/en-US.**
- [ ] **T6 — Verification:** Release build, focused regression, guards; fix Qodana/coverage findings.
- [ ] **T7 — Done + PR:** merge only when green; validate post-merge `main` before archival.

**7.1 Validation strategy by type/stack**

.NET: focused unit/integration tests, Release build, `check-spec-status.py`, `check-docs-parity.py`, `check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py`. Full coverage/Qodana validated by CI gates.

## 8. Organization Guardrails (mandatory)

- Never commit directly to `main`; use branch + PR flow.
- Do not modify `.github/workflows/` without explicit human review.
- Never commit secrets, `.env`, SQLite databases, tokens, or credentials.
- Production behavior changes require tests; keep implementation minimal and inside the listed scope.
- Follow existing cancellation, timeout, structured error, and output-accounting conventions.
- pt-BR/en-US documentation parity is mandatory.
- Do not implement MCP roots, sampling, persistent sessions, url-mode elicitation, or autonomous auto-answering in this slice.

## 9. Definition of Done

- [ ] All RF-001 through RF-006 implemented and covered by focused tests.
- [ ] Acceptance criteria checked with test references.
- [ ] Fake-MCP integration tests prove capability honesty and fail-closed behavior.
- [ ] Release build has zero warnings/errors.
- [ ] Focused regression is green.
- [ ] Bilingual docs and drift guards are green.
- [ ] PR opened with validation evidence and merged only when CI/Qodana/review gates are green.
- [ ] Post-merge integrated `main` validated before this SPEC is archived to `docs/specs/`.

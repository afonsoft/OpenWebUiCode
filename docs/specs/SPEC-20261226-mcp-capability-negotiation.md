# SPEC-20261226-mcp-capability-negotiation

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `mcp-capability-negotiation` |
| Type | `Infra` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798286980-mcp-discovery-capabilities` |
| Ticket | `roadmap phase 3 / spec-04 RF-007 first slice` |
| Status | `Done` |

## 1. User Story

**As a** maintainer of the MCP integration
**I want** negotiated server protocol/capability data to be captured, persisted, and used to drive optional discovery honestly
**So that** OpenWebUiCode does not probe unsupported MCP operations as a normal path, diagnostics distinguish real server capabilities from inference, cache invalidation has a capability-aware seam, and secrets or untrusted free text are never persisted as capability metadata.

**Problem context:**

`spec-04` RF-007 requires a capability matrix and discovery freshness. Today `McpClientService` discovers tools and then probes `resources/list`/`prompts/list` inside broad exception handlers. The negotiated protocol version and server capability object are discarded after each connection, optional methods are attempted even when the server never advertised them, and discovery caches have no list-change invalidation seam. This first slice intentionally avoids persistent MCP sessions, resource templates, elicitation, roots, and sampling; those are separate hardening slices.

## 2. Scope

**In scope:**

- Capture negotiated MCP protocol version and server capabilities after initialize.
- Persist a small structural capability matrix per MCP server, with no secrets, headers, env values, server instructions, or untrusted free text.
- Expose the sanitized capability matrix as additive read-only metadata in existing admin/user MCP server API responses.
- Use explicit capabilities to skip optional resources/prompts discovery when the server did not advertise those capabilities; preserve legacy probe behavior only when no capability matrix exists yet.
- Register best-effort list-change notification handlers that invalidate discovery cache entries without throwing or executing a nested refresh.
- EF Core migration for the additive server metadata column.
- Focused unit/integration tests and bilingual operator documentation.

**Out of scope:**

- Persistent/long-lived MCP sessions or a background MCP connection manager.
- MCP resource templates (`resources/templates/list`) and controlled template expansion.
- MCP elicitation bridge.
- MCP roots or sampling enablement; unsupported capabilities must remain unadvertised.
- Changes to tool execution output accounting, virtual tool naming, OAuth, or transport selection.
- UI redesign; existing API clients may ignore the additive field.
- Sandbox/outpost/remote execution work.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):

`McpClientService` opens short-lived MCP client connections in Infrastructure. `RefreshToolsAsync` is the canonical discovery/materialization path and already persists virtual tools plus `LastError`. MCP admin/user endpoints map `McpServer` entities to `McpServerResponse`. EF Core/SQLite persists server registrations in `McpServers`; migrations live in Infrastructure.

**Files to read before implementing:**

- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `src/OpenWebUI.Infrastructure/Services/McpClientService.cs`
- `src/OpenWebUI.Domain/Entities.cs` (`McpServer`)
- `src/OpenWebUI.Application/Contracts/McpContracts.cs`
- `src/OpenWebUI.Api/Endpoints/McpEndpoints.cs`
- `src/OpenWebUI.Api/Endpoints/UserMcpEndpoints.cs`
- `tests/OpenWebUI.Api.Tests/FakeMcpServer.cs`
- `tests/OpenWebUI.Api.Tests/McpTests.cs`
- `docs/pt/MCP.md` / `docs/en/MCP.md` or nearest bilingual MCP docs

**Files to create or modify:**

```text
.specs/SPEC-20261226-mcp-capability-negotiation.md
src/OpenWebUI.Domain/Entities.cs
src/OpenWebUI.Application/Contracts/McpContracts.cs
src/OpenWebUI.Infrastructure/Services/McpClientService.cs
src/OpenWebUI.Infrastructure/Migrations/*McpServerCapabilities*.cs
src/OpenWebUI.Infrastructure/Migrations/AppDbContextModelSnapshot.cs
src/OpenWebUI.Api/Endpoints/McpEndpoints.cs
src/OpenWebUI.Api/Endpoints/UserMcpEndpoints.cs
tests/OpenWebUI.Api.Tests/FakeMcpServer.cs
tests/OpenWebUI.Api.Tests/McpTests.cs
tests/OpenWebUI.Api.Tests/CoverageBackfillR2Tests.cs (only if focused coverage needs it)
docs/pt/*.md
docs/en/*.md
```

## 4. Requirements

### RF-001: Sanitized negotiated capability capture

- **Description:** Capture the negotiated protocol/capability facts exposed by the MCP client immediately after connection initialization.
- **Rules:**
  - Matrix fields are structural booleans/counts/timestamps/protocol version only: tools/resources/prompts/logging/completions support, listChanged/subscribe flags, experimental capability count, negotiated protocol version, and capture time.
  - Server instructions, experimental keys/values, env values, headers, URLs, command arguments, secrets, and free-form server text are never persisted in the matrix.
  - Missing capabilities mean explicit `false` in a newly captured matrix; malformed or unavailable protocol version becomes `null`, never a fabricated value.
- **Input → Output:** initialized `McpClient` → sanitized capability matrix.

### RF-002: Durable capability matrix and additive API metadata

- **Description:** Persist the matrix on the owning `McpServer` row and expose it as additive read-only API metadata.
- **Rules:**
  - Add `McpServer.CapabilitiesJson` through a normal EF Core migration.
  - Refresh success rewrites the matrix atomically with discovery success; refresh failure preserves the prior matrix and updates `LastError` as today.
  - Admin and user MCP server responses include the same sanitized matrix shape; absent/invalid stored JSON maps to `null`.
  - The additive field is optional for clients and must not break existing response consumers.
- **Input → Output:** successful refresh → durable matrix + additive `capabilities` response field.

### RF-003: Capability-aware optional discovery

- **Description:** Use explicit capabilities to decide whether optional resources/prompts discovery should be probed.
- **Rules:**
  - If a captured matrix says resources are unsupported, refresh does not call `resources/list` and does not materialize `read_resource` solely from that server.
  - If a captured matrix says prompts are unsupported, refresh does not call `prompts/list` and stores an empty prompt descriptor cache.
  - If tools are unsupported, refresh still records the matrix truthfully and materializes no tool entries; this is not treated as a protocol error by itself.
  - If no matrix exists (legacy row not refreshed since migration), preserve the current probe-and-degrade behavior for backward compatibility.
  - Unsupported optional operations never fail unrelated tool discovery.
- **Input → Output:** server capability matrix → optional discovery plan.

### RF-004: List-change cache invalidation seam

- **Description:** Register MCP list-change notification handlers during client creation and invalidate discovery cache entries when notifications arrive.
- **Rules:**
  - Handle tool, prompt, and resource list-change notifications best-effort.
  - Invalidation removes per-server discovery cache keys and the shared `mcp` cache tag without throwing and without copying notification payload content.
  - Notification handling must not synchronously open a nested MCP connection or run a recursive refresh.
  - Because this slice keeps connect-per-operation transport, invalidation is necessarily best-effort and only occurs while a connection is alive; persistent listeners are explicitly out of scope.
- **Input → Output:** MCP list-change notification → invalidated cache entries.

### RF-005: Documentation and compatibility

- **Description:** Document the capability matrix and compatibility behavior in both supported documentation languages.
- **Rules:**
  - pt-BR and en-US docs stay in parity.
  - Docs state that the matrix is diagnostic/self-reported, not a security boundary.
  - Docs state that sampling/roots/elicitation/resource templates remain unsupported or outside this slice.
- **Input → Output:** operator-facing MCP docs → accurate bilingual capability behavior.

**Business rules / invariants:**

- Capability metadata is self-reported diagnostics, never authorization evidence.
- No secret, header value, env value, server instruction, URL, command text, or free-form server text may be persisted in `CapabilitiesJson`.
- Existing servers continue to work before their first post-migration refresh.
- Refresh failure must not erase the last known capability matrix.
- Notification handlers must never throw into the MCP transport loop.

## 5. API Contract (if applicable)

Existing endpoints gain one additive optional field; no new endpoint is required.

**Endpoints:**

- `GET /api/v1/mcp/servers/` (admin)
- `POST /api/v1/mcp/servers/` (admin)
- `PUT /api/v1/mcp/servers/{id}` (admin)
- `GET /api/v1/users/user/mcp-servers/` (user)

**Auth:** existing JWT/API-key authorization and ownership/admin rules unchanged.

**Additive response field:**

```json
{
  "capabilities": {
    "protocolVersion": "2025-06-18",
    "tools": true,
    "toolsListChanged": false,
    "resources": true,
    "resourcesListChanged": false,
    "resourceSubscribe": false,
    "prompts": true,
    "promptsListChanged": false,
    "logging": false,
    "completions": false,
    "experimentalCount": 0,
    "capturedAt": 1798287000
  }
}
```

`capabilities` is `null` when the server has not been refreshed after migration or stored JSON is unreadable. Values are self-reported server diagnostics except `capturedAt`.

**Expected errors:** unchanged endpoint errors (`400 validation | 401 auth | 403 forbidden | 404 not found`). Capability parsing never introduces a new error path.

## 6. Acceptance Criteria

- [x] **Given** a fake MCP server advertising tools/resources/prompts **when** refresh succeeds **then** the persisted matrix records protocol version, support booleans, list-change flags and capture time without secrets or free-form server text.
- [x] **Given** a server advertising only tools **when** refresh succeeds **then** resources/prompts are false in the matrix and no `read_resource` virtual tool is materialized.
- [x] **Given** a legacy server row without a matrix **when** refresh runs **then** optional resources/prompts probes preserve the current backward-compatible behavior.
- [x] **Given** a matrix with resources explicitly unsupported **when** refresh runs **then** `resources/list` is not called.
- [x] **Given** a matrix with prompts explicitly unsupported **when** refresh runs **then** `prompts/list` is not called and the prompt cache is empty.
- [x] **Given** a refresh failure after a prior success **when** the server row is read **then** `LastError` is updated but the prior capability matrix remains available.
- [x] **Given** admin and user MCP server responses **when** serialized **then** `capabilities` has the same sanitized shape and headers remain masked.
- [x] **Given** a list-change notification invocation **when** cache invalidation runs **then** discovery keys/tag are removed and no exception escapes.
- [x] **Given** malformed `CapabilitiesJson` in the database **when** responses are mapped **then** `capabilities` is null and the endpoint does not fail.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Server omits optional capabilities | initialize capabilities has only tools | optional support false; optional probes skipped after capture |
| Server reports listChanged | capability object has listChanged true | flags persist exactly as booleans |
| Experimental capabilities present | arbitrary experimental object | only count persisted; keys/values omitted |
| Refresh timeout/auth failure | server unreachable or unauthorized | prior matrix preserved; error path unchanged |
| Notification payload malformed/empty | notification without useful params | cache invalidation remains safe best-effort |
| Old client ignores new response field | additive `capabilities` | backward-compatible serialization |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery:** pin SDK capability/notification surface, existing fake-server protocol behavior, endpoint mapping and EF migration conventions.
- [x] **T2 — Red tests:** add failing focused tests for matrix capture/persistence/API mapping/capability-aware optional discovery/notification invalidation helper.
- [x] **T3 — Contracts/migration:** add sanitized capability contract, `CapabilitiesJson`, migration and response mapping.
- [x] **T4 — Discovery integration:** capture matrix in refresh, use it for resources/prompts probing and register notification invalidation seam.
- [x] **T5 — Documentation:** update pt-BR/en-US MCP/operator docs.
- [x] **T6 — Verification:** focused tests, MCP regression, build Release, docs/SPEC guards; fix regressions.
- [x] **T7 — Done + PR:** complete DoD, open the PR and merge only when green.

**7.1 Validation strategy by type/stack**

.NET: focused unit/integration tests for MCP discovery and endpoint mapping; regression of existing MCP tests; Release build plus `check-spec-status.py`, `check-docs-parity.py`, `check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py` as applicable. Coverage behavior is validated through existing CI gate rather than a local percentage target.

## 8. Organization Guardrails (mandatory)

- Never commit directly to `main`; use the implementation branch and PR flow.
- Do not modify `.github/workflows/` without explicit human review.
- Do not commit secrets, `.env`, SQLite databases, credentials, header values, env values or MCP server instructions.
- Do not implement persistent MCP sessions, resource templates, elicitation, roots or sampling in this slice.
- Do not treat server-reported capabilities as authorization evidence.
- Keep OAuth, transport selection, output accounting and virtual tool naming unchanged.
- Use a normal EF migration for schema change.

## 9. Definition of Done

- [x] All requirements (section 4) implemented.
- [x] All acceptance criteria (section 6) covered by passing tests or equivalent validation evidence.
- [x] Edge cases handled or explicitly mapped to existing coverage.
- [x] Release build and focused/broad tests pass locally; CI/coverage/Qodana are green before merge or post-merge fix-forward is opened.
- [x] Guardrails in section 8 respected.
- [x] Logs/telemetry contain no PII/tokens/secrets/header values/env values/server instructions.
- [x] pt-BR and en-US documentation are updated consistently.

**Next action after DoD is complete:** open the PR, merge only when green, validate integrated `main`, then archive this SPEC in a separate bookkeeping PR.

## Delivered

- Implementation PR: [#1120](https://github.com/afonsoft/OpenWebUiCode/pull/1120), squash-merged as `ea6b8d3094989fccf4c8f7b123bac2bcb4e132e4`.
- Final PR evidence before merge: 26 checks passing, 0 failing, 2 expected skips; NUnit/coverage, Qodana, security, build, E2E and workflow-quality gates green; automated Devin Review completed with no new findings.
- Local final evidence before PR: Release `--no-incremental` clean with 0 warnings/errors, focused MCP/HybridCache regression 37/37 and repository guards green.
- Post-merge integrated `main` evidence at `ea6b8d3094989fccf4c8f7b123bac2bcb4e132e4`: 26 checks passing, 0 failing, 1 expected skip (`PR test policy`), including NUnit/coverage, coverage ratchet, Qodana, security, build, E2E, accessibility and workflow-quality gates.
- Independent child review remained unavailable because of org billing/quota; automated Devin Review ran on the implementation PR.

## Open Questions / Pending Ambiguity

- None.

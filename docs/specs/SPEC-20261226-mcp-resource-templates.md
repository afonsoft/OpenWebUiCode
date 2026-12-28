# SPEC-20261226-mcp-resource-templates

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `mcp-resource-templates` |
| Type | `Infra` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798410000-mcp-resource-templates` |
| Ticket | `roadmap phase 3 / spec-04 RF-008` |
| Status | `Done` |

## 1. User Story

**As a** maintainer of the MCP integration
**I want** MCP resource templates to be discovered, cached separately from concrete resources, and expanded only through bounded client-side validation
**So that** models can use template-backed MCP resources without arbitrary URI expansion, missing variables, or ambiguity between concrete resources and templates.

**Problem context:**

`spec-04` RF-008 requires resource-template discovery and controlled use. The current MCP client supports concrete `resources/list`/`resources/read` and exposes a generic virtual `read_resource` tool, but it never calls `resources/templates/list`, has no separate template cache, and offers no controlled path for turning template variables into a read URI. This slice adds that capability while keeping persistent MCP sessions, elicitation, roots, and sampling out of scope.

## 2. Scope

**In scope:**

- Discover `resources/templates/list` when the server advertises MCP resources.
- Cache resource templates separately from concrete resources, with bounded TTL and list-change invalidation.
- Add a distinct virtual `read_resource_template` tool when templates are available.
- Validate template selection and scalar variables client-side before expansion/read.
- Bound template size, variable count/name/value size, and expanded URI size; reject malformed or unsupported template expressions fail-closed.
- Preserve user/workspace scoping and existing admin MCP integration policy enforcement.
- Focused fake-MCP integration tests and bilingual documentation updates.

**Out of scope:**

- Persistent MCP sessions/background listeners.
- MCP elicitation, roots, sampling, subscriptions, or resource content synchronization.
- UI redesign or a new MCP management screen.
- Direct fetching of expanded URIs by OpenWebUiCode; reads still go through the owning MCP server.
- Full support for composite/array/object RFC 6570 values; unsupported expressions or value kinds fail with structured validation errors.
- Changes to concrete `read_resource` behavior, virtual tool naming for existing tools, OAuth, transports, or output accounting.
- Sandbox/outpost/remote execution work.

## 3. Technical Context

**Where the change happens:**

`McpClientService` in Infrastructure owns connect-per-operation MCP discovery, cache materialization, virtual MCP tools, and `tools/call` dispatch. `FakeMcpServer` in API tests already implements JSON-RPC initialize/resources/prompts/tools over streamable HTTP and can be extended with `resources/templates/list`.

**Files to read before implementing:**

- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `src/OpenWebUI.Infrastructure/Services/McpClientService.cs`
- `tests/OpenWebUI.Api.Tests/FakeMcpServer.cs`
- `tests/OpenWebUI.Api.Tests/AgentPolishTests.cs`
- `tests/OpenWebUI.Api.Tests/McpTests.cs`
- `docs/pt/plugins.md` / `docs/en/plugins.md`
- `docs/pt/architecture/implementation-status.md` / `docs/en/architecture/implementation-status.md`

**Files to create or modify:**

```text
.specs/SPEC-20261226-mcp-resource-templates.md
src/OpenWebUI.Infrastructure/Services/McpClientService.cs
tests/OpenWebUI.Api.Tests/FakeMcpServer.cs
tests/OpenWebUI.Api.Tests/AgentPolishTests.cs
docs/pt/plugins.md
docs/en/plugins.md
```

## 4. Requirements

### RF-001: Separate resource/template discovery caches

- **Description:** Discover and cache concrete resources and resource templates as distinct MCP descriptor sets.
- **Rules:**
  - `resources/templates/list` is probed only when the negotiated/current capability state allows resources; unsupported or failing template discovery degrades to an empty template set without failing tools/resources discovery.
  - Templates use a dedicated HybridCache key `mcp-resource-templates:{serverId}`, separate from concrete resources `mcp-resources:{serverId}`.
  - Successful refresh writes both caches; manual `ListResourcesAsync`/`ListResourceTemplatesAsync` use the same TTL cache path.
  - Descriptor fields are structural only: name, URI or URI template, mime type, description. No headers, env values, secrets, or server instructions are cached.
- **Input → Output:** MCP initialize + list calls → separate concrete/template descriptor caches.

### RF-002: List-change invalidation

- **Description:** Resource list-change notifications invalidate both concrete-resource and template discovery state.
- **Rules:**
  - Existing resource list-change handling removes both cache keys plus the shared MCP tag.
  - Invalidation remains best-effort and never copies notification payload content or throws into the transport loop.
- **Input → Output:** resource list-change notification → concrete/template cache entries removed.

### RF-003: Distinct model-facing template tool

- **Description:** Materialize a virtual `read_resource_template` tool separate from concrete `read_resource`.
- **Rules:**
  - The tool exists only when the server has at least one discovered template and the existing virtual MCP tool path is available.
  - `read_resource` remains for concrete resource URIs; its description must not invite template expansion.
  - `read_resource_template` accepts `template` and `variables`; its description/schema clearly state that it expands a discovered RFC 6570 template with bounded scalar variables. The provider-facing description includes a bounded summary of discovered template names/URI templates/variable names, but never copies free-form template descriptions.
  - Virtual tools inherit the MCP server owner exactly like existing MCP virtual tools.
- **Input → Output:** discovered templates → distinct virtual template-read tool.

### RF-004: Controlled client-side expansion

- **Description:** Validate and expand template variables locally before issuing `resources/read` to the owning server.
- **Rules:**
  - `template` must identify a discovered template by exact name or exact URI template; unknown or ambiguous templates fail closed.
  - Template length is capped at 512 chars, at most 8 variables, variable names at most 64 chars, scalar string values at most 256 chars, and expanded URI at most 2048 chars.
  - Every template variable must be supplied exactly once; unknown extra variables are rejected.
  - Only scalar string/number/boolean values are accepted; arrays, objects, nulls, control characters, malformed braces, reserved operators, explode modifiers, and invalid variable names fail closed.
  - Expansion uses a controlled local RFC 6570 scalar-subset formatter only after validation (the SDK formatter is not public in the packaged dependency); the final URI must be absolute and within the cap.
  - Validation failure returns a structured, retryable tool error with safe code `mcp_resource_template_invalid` and performs no `resources/read` call.
- **Input → Output:** template + variables → validated expanded URI read or structured validation error.

### RF-005: Scoped and policy-preserving reads

- **Description:** Template reads use the same ownership and policy boundaries as existing MCP tool/resource reads.
- **Rules:**
  - Virtual-template execution goes through the same MCP integration admin-policy hard deny as other MCP calls.
  - The read is always sent to the MCP server that owns the template; OpenWebUiCode never fetches the expanded URI directly.
  - User/global visibility is inherited from the virtual tool owner; no cross-user server/template access is introduced.
  - Output accounting remains the existing bounded `resources/read` path.
- **Input → Output:** authorized virtual tool invocation → server-mediated resource content or safe error.

### RF-006: Documentation

- **Description:** Update bilingual operator/plugin docs for template behavior and limitations.
- **Rules:**
  - pt-BR/en-US remain in parity.
  - Docs distinguish concrete resources from templates and state scalar/expansion caps.
  - Docs do not claim support for composite RFC 6570 values, subscriptions, persistent sessions, elicitation, roots, or sampling.
- **Input → Output:** docs accurately describe implemented behavior.

**Business rules / invariants:**

- Template metadata is untrusted server input; it may guide model use but is never authorization evidence.
- Validation failure must happen before network read and must not echo variable values into telemetry/errors.
- No secret, header value, env value, or server instruction may be persisted in template caches.
- Unsupported template shapes fail closed rather than being partially expanded.

## 5. API Contract (if applicable)

No new HTTP endpoint is required. The additive contract is the virtual MCP tool schema:

```json
{
  "type": "object",
  "properties": {
    "template": {
      "type": "string",
      "description": "Exact discovered template name or URI template."
    },
    "variables": {
      "type": "object",
      "description": "Scalar variables used for bounded RFC 6570 expansion."
    }
  },
  "required": ["template"]
}
```

**Virtual tool names:**

- Concrete resources: existing `read_resource`.
- Resource templates: new `read_resource_template`.

**Expected errors:** `mcp_resource_template_invalid` (validation, retryable after corrected input), existing `mcp_server_disabled`, integration policy denial, timeout/upstream/protocol codes. Validation errors contain no variable values.

## 6. Acceptance Criteria

- [x] **Given** a fake MCP server with resources and one template **when** refresh succeeds **then** concrete resources and templates are cached separately and both virtual read tools are materialized.
- [x] **Given** `resources/templates/list` failing or absent **when** refresh succeeds **then** tools/concrete resources still work and no template virtual tool is materialized.
- [x] **Given** a valid template and scalar variables **when** `read_resource_template` executes **then** the server receives the expanded absolute URI and content returns through the existing bounded resource-read path.
- [x] **Given** missing, unknown, oversized, non-scalar, or control-character variables **when** expansion is attempted **then** `mcp_resource_template_invalid` is returned and no `resources/read` occurs.
- [x] **Given** malformed braces, reserved operators, explode modifiers, or an unknown/ambiguous template **when** expansion is attempted **then** validation fails closed and no read occurs.
- [x] **Given** a resource list-change cache invalidation **when** handlers run **then** both concrete and template cache keys are removed best-effort.
- [x] **Given** a template URI above the expanded cap **when** expansion is attempted **then** validation fails before read.
- [x] **Given** documentation in pt-BR/en-US **when** checked **then** both describe the same concrete/template distinction and limitations.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Server has resources but zero templates | empty `resourceTemplates` | no `read_resource_template`; no discovery failure |
| Duplicate template names | two templates same name | name-only selection is ambiguous/fail-closed; exact URI template may disambiguate |
| Template variable needs escaping | spaces/slashes/unicode scalar | controlled local RFC 6570 scalar-subset escaping applies after validation |
| Server does not advertise resources | capability false | no resources/templates probes from explicit matrix |
| Legacy row without matrix | no capability JSON | existing backward-compatible probe behavior remains |
| Variable value contains secret-looking text | scalar input | value is not copied to validation errors/telemetry; server-mediated read proceeds only if otherwise valid |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests:** extend `FakeMcpServer` with template list/counters and add failing tests for discovery/materialization, valid expansion, invalid variables, malformed templates, cache separation, and invalidation keys.
- [x] **T2 — Descriptor/cache/listing:** add template descriptor, cache keys, list methods, refresh integration, concrete resource cache separation, and notification invalidation.
- [x] **T3 — Controlled expansion:** implement validation/expansion helpers plus `read_resource_template` dispatch and virtual tool materialization.
- [x] **T4 — Green focused tests:** make fake-MCP and AgentPolish/MCP regressions pass.
- [x] **T5 — Docs:** update pt-BR/en-US plugin/operator docs.
- [x] **T6 — Verification:** Release build, focused regression, docs/SPEC/client guards; fix regressions/Qodana coverage if needed.
- [x] **T7 — Done + PR:** complete DoD, open PR, merge only when green, validate post-merge `main` before archival.

**7.1 Validation strategy by type/stack**

.NET: focused fake-MCP integration tests and regression of MCP tests; Release build; `check-spec-status.py`, `check-docs-parity.py`, `check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py`. Full coverage/Qodana are validated by CI gates.

## 8. Organization Guardrails (mandatory)

- Never commit directly to `main`; use the implementation branch and PR flow.
- Do not modify `.github/workflows/` without explicit human review.
- Never commit secrets, `.env`, SQLite databases, tokens, or credentials.
- Production behavior changes require tests; keep the implementation minimal and inside the listed scope.
- Follow existing cancellation, timeout, structured error, and output-accounting conventions.
- pt-BR/en-US documentation parity is mandatory.
- Do not implement sandbox/outposts/remote execution, persistent MCP sessions, elicitation, roots, or sampling in this slice.

## 9. Definition of Done

- [x] All RF-001 through RF-006 implemented and covered by focused tests.
- [x] Acceptance criteria checked with test references.
- [x] Fake-MCP integration tests prove no `resources/read` occurs after validation failure.
- [x] Release build has zero warnings/errors.
- [x] Focused MCP/AgentPolish regression is green.
- [x] Bilingual docs and SPEC/docs drift guards are green.
- [x] PR opened with validation evidence and merged only when CI/Qodana/review gates are green.
- [x] Post-merge integrated `main` validated before this SPEC is archived to `docs/specs/`.

## Delivered

- Implementation PR: [#1130](https://github.com/afonsoft/OpenWebUiCode/pull/1130), squash-merged as `dfa0c6aa6ab561c0524053b39cc5bf2e4dee81bc`.
- Final PR evidence before merge: 26 checks passing, 0 failing, 2 expected skips; NUnit/coverage, Qodana, security, build, E2E and workflow-quality gates green; automated Devin Review completed with no new findings.
- Local final evidence before PR: Release `--no-incremental` clean with 0 warnings/errors, focused MCP/AgentPolish regression 93/93 and repository guards green.
- Post-merge integrated `main` evidence at `dfa0c6aa6ab561c0524053b39cc5bf2e4dee81bc`: 26 checks passing, 0 failing, 1 expected skip (`PR test policy`), including NUnit/coverage, coverage ratchet, Qodana, security, build, E2E, accessibility and workflow-quality gates.
- Independent child review remained unavailable because of org billing/quota; automated Devin Review ran on the implementation PR.

## Open Questions / Pending Ambiguity

- None.

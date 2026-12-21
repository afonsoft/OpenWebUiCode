# SPEC-SDD-04 — LLM Gateway and Protocols

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `llm-gateway-and-protocols` |
| Type | `Feature / API / Infra` |
| Stack | `.NET 10 / ASP.NET Core / MCP / ACP / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | implementation branch TBD |
| Ticket | TBD — create GitHub issues from `spec-05-phased-delivery-plan.md` |
| Status | `Draft` |

## 1. User Story

**As an** OpenWebUiCode operator integrating multiple LLM providers, OmniRoute, MCP servers, and machine clients
**I want** provider capabilities, prompt caching, reasoning effort, structured output, fallback policy, MCP advanced features, and ACP machine contracts to be explicit and interoperable
**So that** model routing is cost/latency-aware and reliable, OmniRoute is integrated without fragile URL heuristics, and external tools/clients can depend on versioned protocol behavior.

**Problem context:**

OpenWebUiCode already has a powerful provider layer: OpenAI/Ollama/Gemini/Anthropic-style handling, OmniRoute awareness, Gemini cached-content support, reasoning-field parsing, fusion/chain/adaptive model refs, model warming, budget policies, MCP tools/resources/prompts, and a completed ACP v1 adapter. The remaining gaps are precision and protocol depth:

- OmniRoute prompt-cache behavior is inferred from a URL substring rather than explicit capability metadata.
- Reasoning effort/model controls are distributed across model variants and provider-specific serialization.
- Structured output validation exists for subagents, but provider-native structured output negotiation is not a first-class gateway capability.
- MCP support covers tools/resources/prompts but not list-change invalidation, resource templates, elicitation, or explicit roots/sampling policy.
- ACP v1 is complete, but future machine-facing capabilities must remain honest and consume canonical run/structured-output events.

Reference evidence: Codex publishes generated app-server schemas and supports output schemas; `agy` exposes stream-json and `--json-schema`; Claude/Devin treat cache behavior, model routing, MCP, and effort controls as explicit runtime capabilities.

## 2. Scope

**In scope:**

- Explicit provider/model capability registry and execution profile.
- Prompt-cache mode metadata, OmniRoute integration hardening, and cache telemetry.
- Normalized reasoning-effort controls across providers.
- Provider-native and local-fallback structured output negotiation.
- Typed fallback/routing policy classification for fusion/chain/adaptive refs.
- MCP capability negotiation hardening, resource templates, list-change invalidation, elicitation bridging, and explicit roots/sampling policy.
- ACP/machine-client integration for canonical events and structured output without announcing unsupported capabilities.
- Contract/integration tests with fake providers and fake MCP servers.

**Out of scope:**

- Implementing a new LLM proxy/gateway product; OmniRoute remains the external gateway where used.
- Full ACP v2 or remote ACP transports.
- MCP server implementation beyond the existing `OpenWebUI.Mcp` host except where client behavior requires contract clarity.
- Prompt budgeting internals; covered in `spec-02`.
- Agent-loop structured-output corrective retry orchestration; covered in `spec-03` while this spec covers provider negotiation/serialization.
- Provider billing/pricing database. Cost controls may use configured metadata but no scraping of provider pricing is required.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):

- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs` — provider requests, streaming, cache-control insertion, reasoning parsing, OmniRoute heuristic.
- `src/OpenWebUI.Infrastructure/Services/ProviderCapabilityService.cs` and `ModelCapabilityResolver.cs` — capability inference.
- `src/OpenWebUI.Infrastructure/Services/ModelVariantService.cs` — synthetic variants/reasoning/cache behavior.
- `src/OpenWebUI.Infrastructure/Services/ModelWarmer.cs` — warming behavior and OmniRoute exclusions.
- `src/OpenWebUI.Application/Contracts/FusionModelRef.cs` — fusion/chain/adaptive refs.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — model-chain/fallback execution.
- `src/OpenWebUI.Infrastructure/Services/McpClientService.cs` — MCP client.
- `src/OpenWebUI.Infrastructure/Services/McpOAuthService.cs` — MCP OAuth.
- `src/OpenWebUI.Mcp/` — OpenWebUiCode MCP server host.
- `src/OpenWebUI.Acp/` — ACP v1 adapter.
- `src/OpenWebUI.Api/Endpoints/RpcEndpoints.cs` — machine JSON-RPC endpoint.

**Files to read before implementing:**

- `CLAUDE.md` and `.claude/rules/global-rules.md`
- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs`
- `src/OpenWebUI.Infrastructure/Services/ProviderCapabilityService.cs`
- `src/OpenWebUI.Infrastructure/Services/ModelCapabilityResolver.cs`
- `src/OpenWebUI.Infrastructure/Services/ModelVariantService.cs`
- `src/OpenWebUI.Infrastructure/Services/McpClientService.cs`
- `src/OpenWebUI.Infrastructure/Services/McpOAuthService.cs`
- `src/OpenWebUI.Acp/AcpHost.cs`
- `src/OpenWebUI.Acp/AcpRunTranslation.cs`
- `docs/specs/SPEC-20261220-acp-v1-completion.md`
- `docs/specs/SPEC-20261221-gateway-commands-approvals.md`
- `docs/sdd/01-agent-teardown-matrix.md`
- `docs/sdd/02-gap-analysis-openwebuicode.md`

**Files to create or modify (implementation-time guide):**

```text
src/OpenWebUI.Application/Contracts/ProviderCapabilityContracts.cs # new/evolved
src/OpenWebUI.Application/Contracts/ModelExecutionProfile.cs       # new
src/OpenWebUI.Infrastructure/Services/ProviderCapability*.cs
src/OpenWebUI.Infrastructure/Services/ProviderService.cs
src/OpenWebUI.Infrastructure/Services/ModelVariantService.cs
src/OpenWebUI.Infrastructure/Services/ModelRoutingPolicy*.cs       # new seam
src/OpenWebUI.Infrastructure/Services/McpClientService.cs
src/OpenWebUI.Infrastructure/Services/McpAdvancedCapabilities*.cs  # new, if separated
src/OpenWebUI.Acp/AcpRunTranslation.cs
src/OpenWebUI.Acp/AcpHost.cs
tests/OpenWebUI.Api.Tests/Providers/
tests/OpenWebUI.Api.Tests/Mcp/
tests/OpenWebUI.Api.Tests/AcpV1ContractTests.cs
docs/en/AGENT-FEATURES.md
docs/en/MCP*.md or relevant docs
```

## 4. Requirements

### RF-001: Explicit provider/model capability registry

- **Description:** Centralize provider/model capabilities used by routing, prompt construction, structured output, reasoning, cache behavior, and streaming.
- **Rules:**
  - Capabilities include protocol family, streaming support, tool-calling support, reasoning support, reasoning-effort levels, structured-output modes, prompt-cache mode, context window, output-token limit, vision/audio/document support, parallel tool-call support, and provider-native compaction support.
  - Capability sources are explicit in precedence order: admin/model override > provider-reported metadata > curated known-model map > inferred heuristic > conservative unknown.
  - Heuristic inference must be recorded as `inferred`, never presented as authoritative.
  - Unknown capabilities fail closed for high-risk features rather than silently enabled.
- **Input → Output:** connection/model configuration → effective `ModelExecutionProfile`.

Proposed contracts:

```csharp
public enum PromptCacheMode
{
    Unknown,
    Disabled,
    ClientControlled,
    ProviderManaged
}

public enum StructuredOutputMode
{
    Unsupported,
    ProviderNativeJsonSchema,
    ProviderNativeJsonObject,
    LocalValidationOnly
}

public enum ReasoningEffort
{
    None,
    Low,
    Medium,
    High,
    XHigh,
    Max
}

public sealed record ModelExecutionProfile(
    string ConnectionId,
    string ModelId,
    string ProtocolFamily,
    int? ContextWindowTokens,
    int? MaxOutputTokens,
    bool SupportsTools,
    bool SupportsParallelToolCalls,
    bool SupportsStreaming,
    IReadOnlySet<ReasoningEffort> ReasoningEfforts,
    StructuredOutputMode StructuredOutput,
    PromptCacheMode PromptCache,
    bool SupportsProviderNativeCompaction,
    string CapabilitySource);
```

### RF-002: Explicit OmniRoute prompt-cache integration

- **Description:** Replace URL-substring inference as the sole determinant of OmniRoute cache behavior.
- **Rules:**
  - Connection/model metadata may set `promptCacheMode` explicitly.
  - `provider-managed` disables local cache-control injection because the gateway manages caching.
  - `client-controlled` permits local cache-control markers where the provider protocol supports them.
  - `disabled` forbids cache markers.
  - `unknown` preserves conservative backward-compatible behavior during migration but emits a manifest/telemetry flag.
  - URL/name detection may remain only as a migration fallback/default inference, never as silent final truth.
  - ModelWarmer and prompt-budget cache logic consume the same capability field.
- **Input → Output:** connection metadata + model request → correct cache-control serialization and telemetry.

### RF-003: Normalized reasoning-effort controls

- **Description:** Expose one normalized reasoning-effort contract across providers.
- **Rules:**
  - Supported levels are `none`, `low`, `medium`, `high`, `xhigh`, `max`; providers with fewer levels map to nearest lower supported level unless admin config says exact-only.
  - Reasoning configuration is serialized according to protocol family and model capability, not stringly-typed ad-hoc branches.
  - Reasoning tokens/content remain separate from final content in streamed output.
  - Unsupported effort requests either degrade explicitly with telemetry or fail validation in strict machine mode.
  - Model variants may continue to expose user-friendly aliases, but they resolve into the normalized profile.
- **Input → Output:** requested effort + model profile → provider-specific reasoning payload + normalized stream events.

### RF-004: Structured output negotiation

- **Description:** Support structured output as a gateway capability for top-level runs and subagents.
- **Rules:**
  - Provider-native JSON Schema is used when supported and schema constraints are compatible.
  - Provider-native JSON-object mode is used as a weaker mode only when schema is unsupported but JSON mode exists.
  - Local validation/corrective retry remains the fallback; this fallback is orchestrated by `spec-03`.
  - Schema features unsupported by the provider are rejected or degraded explicitly according to `schemaMode`.
  - No remote `$ref` fetching is allowed.
  - Gateway response parsing must preserve both raw final text and parsed structured output diagnostics.
- **Input → Output:** output schema + model profile → provider request mode + normalized validation metadata.

### RF-005: Typed routing/fallback policy

- **Description:** Formalize fusion/chain/adaptive behavior as a typed policy instead of implicit string/branches.
- **Rules:**
  - Policy includes ordered candidates, sticky/probe behavior, per-candidate timeout, max retries, retryable error classes, cost ceiling, quality floor metadata, and child-model inheritance rules.
  - Retryable classes: network timeout/reset, HTTP 408/409/425/429 where appropriate, selected 5xx, provider overload, stream interruption before meaningful output.
  - Non-retryable classes: authentication/authorization, invalid schema/request, model unavailable due to permission, malformed provider response after parser correction fails.
  - Fallback must recompute prompt/context budget and structured-output/reasoning serialization for the new model.
  - Fusion lead/sidekick inheritance remains explicit and cost-aware.
  - Existing `fusion:`, `chain:`, and `adaptive:` syntax remains backward compatible.
- **Input → Output:** model ref + runtime error/usage signals → typed routing decision and telemetry.

### RF-006: Provider stream/usage normalization

- **Description:** Normalize provider usage/cache/error metadata for the loop and observability.
- **Rules:**
  - Usage includes input/output/reasoning tokens and cache read/write tokens where reported.
  - Missing values remain null/unknown; zero is never fabricated.
  - Finish reasons normalize to `stop`, `length`, `tool_calls`, `content_filter`, `error`, `cancelled`, `unknown`.
  - Provider errors carry sanitized category, status, retryability, and correlation id.
  - Stream idle/disconnect classification distinguishes transient network failure from model-completion failure.
- **Input → Output:** provider-native stream/response → normalized gateway events/usage/finish metadata.

### RF-007: MCP capability negotiation and discovery freshness

- **Description:** Harden MCP client behavior around server capabilities and dynamic discovery.
- **Rules:**
  - Client records negotiated protocol version and server capabilities per server.
  - Tools/resources/prompts caches invalidate immediately on corresponding list-change notifications when supported.
  - Manual refresh remains available and still updates `LastError` truthfully.
  - Unsupported optional operations degrade without failing unrelated tools.
  - Server capability matrix is persisted for diagnostics but secrets/env values are never persisted.
- **Input → Output:** MCP initialize/notification/refresh → capability matrix + fresh virtual tool/resource/prompt catalog.

### RF-008: MCP resource templates

- **Description:** Add resource-template discovery and controlled use.
- **Rules:**
  - `resources/templates/list` results are cached separately from concrete resources.
  - Template variables are validated client-side; no unbounded URI expansion.
  - Read access remains workspace/user scoped and subject to webfetch/MCP permissions.
  - Model-facing descriptions distinguish concrete resources from templates.
- **Input → Output:** template list + variables → validated URI read or structured validation error.

### RF-009: MCP elicitation bridge

- **Description:** Bridge MCP server elicitation requests to OpenWebUiCode user-interaction machinery.
- **Rules:**
  - Elicitation content is untrusted server input and rendered as such.
  - Simple schema-driven elicitations map to existing `ask_user`/approval UX where possible.
  - Cancellation/timeout/EOF never returns affirmative or sensitive data.
  - Responses are validated against the server-provided schema before returning.
  - Secrets are never auto-filled unless the user explicitly selects/approves that use.
- **Input → Output:** MCP elicitation request → user interaction → validated response or cancellation.

### RF-010: Explicit MCP roots and sampling policy

- **Description:** Define safe behavior for advanced MCP client capabilities.
- **Rules:**
  - Roots, when advertised, expose only explicitly trusted workspace roots approved for the session; never broad home-directory or `/` access by default.
  - Workspace trust must follow existing workspace-agent/instruction trust rules.
  - Sampling is disabled by default in the first implementation. If later enabled, it requires explicit admin/user opt-in, cost ceilings, model restrictions, and a separate threat review.
  - Unsupported capabilities must not be advertised.
- **Input → Output:** MCP capability negotiation → honest roots/sampling advertisement and enforcement.

### RF-011: ACP and machine-client compatibility

- **Description:** Evolve machine-client integration while preserving the completed ACP v1 contract.
- **Rules:**
  - ACP capabilities remain honest; unsupported optional methods are not announced.
  - Canonical events from `spec-03` map to ACP updates without prose scraping.
  - Run-level structured output is exposed to machine clients only when the underlying protocol has a compatible representation; otherwise it remains available through OpenWebUiCode RPC/event artifacts.
  - Error/cancel paths remain fail-closed and terminal states match backend truth.
  - Any future ACP v2 work is a separate spec; this spec only prevents regressions and defines additive compatibility seams.
- **Input → Output:** canonical run events → correct ACP/RPC machine-facing representation.

### RF-012: Gateway configuration and migration compatibility

- **Description:** Introduce explicit configuration keys/metadata without breaking existing deployments.
- **Rules:**
  - Existing connections continue to work with inferred/default capabilities during migration.
  - Admin can override cache mode, structured-output mode, reasoning levels, context window, and fallback behavior per connection/model.
  - Configuration validation rejects contradictory settings (for example provider-native schema where the protocol cannot carry it) with clear errors.
  - Effective capability source and overrides are visible in diagnostics/telemetry, not secrets.
- **Input → Output:** legacy/new connection config → effective validated profile + migration warnings.

**Business rules / invariants:**

- Never advertise capabilities that are not implemented.
- Never silently weaken cache, approval, sandbox, or tenant boundaries because of provider/model routing.
- Fallback to another model must not silently violate schema/effort/cache constraints; degradation must be explicit or fail.
- MCP servers are untrusted even when user-installed; server-initiated interactions require user-visible mediation.
- Provider secrets, OAuth tokens, and connection keys never appear in manifests, logs, or test fixtures.
- ACP v1 compatibility must not regress while adding machine-facing features.

## 5. API Contract (if applicable)

### Connection/model capability metadata — additive configuration shape

Exact persistence endpoints may remain existing admin/model endpoints; the additive metadata shape is:

```json
{
  "modelId": "omniroute/fusion-lead",
  "capabilities": {
    "contextWindowTokens": 262144,
    "maxOutputTokens": 8192,
    "promptCacheMode": "provider-managed",
    "structuredOutput": "provider-native-json-schema",
    "reasoningEfforts": ["low", "medium", "high", "xhigh"],
    "supportsParallelToolCalls": true,
    "supportsProviderNativeCompaction": false
  },
  "routing": {
    "fallback": ["omniroute/fusion-sidekick", "openai/gpt-5-mini"],
    "maxRetriesPerCandidate": 1,
    "probePreferredAfterMinutes": 30
  }
}
```

### Normalized provider completion metadata

```json
{
  "finishReason": "length",
  "usage": {
    "inputTokens": 182310,
    "outputTokens": 8192,
    "reasoningTokens": 1200,
    "cacheReadTokens": 151000,
    "cacheWriteTokens": 24000,
    "reporting": "provider"
  },
  "model": "actual/provider-model",
  "capabilitySource": "admin-override"
}
```

### MCP capability diagnostic shape

```json
{
  "serverId": "ctx7",
  "protocolVersion": "2025-06-18",
  "capabilities": {
    "tools": true,
    "resources": true,
    "resourceTemplates": true,
    "prompts": true,
    "elicitation": true,
    "listChangedNotifications": true
  },
  "clientPolicy": {
    "rootsAdvertised": false,
    "samplingAdvertised": false
  }
}
```

**Expected errors:** `provider_capability_conflict`, `structured_output_not_supported`, `reasoning_effort_not_supported`, `mcp_capability_unsupported`, `mcp_elicitation_cancelled`, `mcp_resource_template_invalid`, `omniroute_cache_mode_conflict` — sanitized, no secrets.

## 6. Acceptance Criteria

- [ ] **Given** a connection explicitly marked `provider-managed` cache **when** a request is serialized **then** no local cache-control markers are injected and telemetry records the explicit mode.
- [ ] **Given** a connection explicitly marked `client-controlled` cache **when** the protocol supports cache markers **then** stable sections are serialized according to existing cache-control rules.
- [ ] **Given** only a legacy OmniRoute URL with no explicit metadata **when** migration logic runs **then** behavior remains compatible but the capability source is marked inferred rather than authoritative.
- [ ] **Given** a model supporting only low/medium/high effort **when** `xhigh` is requested **then** the system either maps to high with telemetry or rejects in strict machine mode according to policy.
- [ ] **Given** provider-native JSON Schema support **when** a top-level run supplies `outputSchema` **then** the provider request carries the schema and the final parsed output/diagnostics are normalized.
- [ ] **Given** a provider without structured-output support **when** strict schema mode is requested **then** local validation/corrective retry metadata explicitly records fallback mode.
- [ ] **Given** a model fallback after provider overload **when** the next candidate is selected **then** cache mode, reasoning effort, context budget, and structured-output serialization are recomputed for the new profile.
- [ ] **Given** an MCP list-change notification **when** it is received **then** the relevant tools/resources/prompts cache is invalidated before the next discovery-dependent call.
- [ ] **Given** an MCP resource template with invalid/missing variables **when** expansion is attempted **then** a structured validation error is returned and no read occurs.
- [ ] **Given** an MCP elicitation request cancelled by the user **when** the server waits for a response **then** cancellation is returned fail-closed and no default/sensitive value is supplied.
- [ ] **Given** workspace trust not granted **when** MCP roots are negotiated **then** no workspace root is advertised.
- [ ] **Given** sampling not explicitly enabled **when** MCP capabilities are negotiated **then** sampling is not advertised.
- [ ] **Given** ACP v1 client behavior **when** new structured-output machinery exists but has no ACP representation **then** ACP does not advertise unsupported capabilities and existing golden contract tests still pass.
- [ ] **Given** a provider usage response missing cache fields **when** normalized **then** cache fields remain null/unknown rather than zero.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Contradictory admin config | provider-native schema + unsupported protocol | configuration validation error |
| Auth failure on first fallback candidate | 401/403 | no retry/fallback loop that hides credential problem; typed non-retryable error |
| Stream disconnect after partial useful output | network reset | retryability classified by policy; partial output never executed as a complete tool call |
| Malicious MCP elicitation text | prompt-injection-like server content | rendered untrusted; no automatic action |
| Remote `$ref` in schema | schema referencing URL | rejected without network access |
| Provider reports impossible usage | negative/overflow values | clamped/rejected as invalid telemetry, never persisted as truth |

## 7. Task Plan (agent execution)

- [ ] **T1 — Discovery:** inventory current provider families, cache-control serialization, model variants, reasoning controls, fallback branches, MCP SDK capabilities, ACP contract tests.
- [ ] **T2 — Capability contracts:** implement provider/model profile and capability-source precedence.
- [ ] **T3 — Cache integration:** replace/augment OmniRoute URL heuristic with explicit cache mode and migration fallback.
- [ ] **T4 — Reasoning normalization:** implement normalized effort mapping/serialization.
- [ ] **T5 — Structured output gateway:** implement provider-native/local negotiation metadata.
- [ ] **T6 — Routing policy:** formalize retryability/fallback decisions and recompute per-model serialization.
- [ ] **T7 — Usage/stream normalization:** normalize finish/usage/cache/error telemetry.
- [ ] **T8 — MCP advanced capabilities:** implement capability matrix, list-change invalidation, templates, elicitation bridge, roots/sampling policy.
- [ ] **T9 — ACP compatibility:** consume canonical events/structured output where representable; preserve v1 golden tests.
- [ ] **T10 — Validation/PR:** tests/build/docs and implementation PR after spec approval.

**7.1 Validation strategy by type/stack**

| Type / Stack | Required evidence |
|---|---|
| .NET backend | NUnit unit tests for capability resolution, serialization, routing classification, MCP expansion/validation; integration tests with fake providers/MCP servers; minimum 80% coverage for new/changed logic. |
| API/protocol | Golden contract tests for provider metadata normalization, MCP capabilities, ACP v1 non-regression. |
| Security | Tests prove no remote schema fetch, no root/sampling over-advertisement, no secret leakage in diagnostics. |
| Docs | Configuration examples for OmniRoute/provider-managed cache and advanced MCP behavior. |

## 8. Organization Guardrails (mandatory)

- Do not commit directly to `main`; use an implementation branch and PR.
- Do not modify `.github/workflows/` without explicit human review.
- Do not commit provider keys, OAuth tokens, `.env`, or real MCP server secrets.
- Do not weaken authentication/authorization or tenant scoping for machine protocols.
- Do not scrape provider pricing or call external services in unit tests.
- XML documentation is required for new public APIs.

## 9. Definition of Done

> To be completed only during implementation after this Draft is reviewed and approved.

- [ ] All requirements RF-001 through RF-012 implemented.
- [ ] All acceptance criteria covered by passing tests or documented validation evidence.
- [ ] Fake-provider tests cover cache, reasoning, structured output, fallback, and usage normalization.
- [ ] Fake-MCP tests cover capability negotiation, list-change invalidation, templates, and elicitation cancellation.
- [ ] Existing ACP v1 contract tests pass unchanged except intentional additive coverage.
- [ ] `dotnet build` and relevant `dotnet test` suites pass locally.
- [ ] Documentation updated.
- [ ] PR opened from an implementation branch after approval.

## Open Questions / Pending Ambiguity

- **Canonical provider metadata source:** proposed default is manual/admin metadata plus curated model map initially; provider-reported metadata can be added per protocol when reliable.
- **Exact-only vs nearest-lower reasoning mapping:** proposed default is nearest-lower for interactive chats and exact-only for strict machine/API runs.
- **MCP sampling:** proposed default is disabled indefinitely until a dedicated security/cost spec approves it.
- **ACP representation of structured output:** depends on upstream ACP evolution; do not invent an unofficial mandatory field without documenting it as an extension.

# SPEC-20261225-provider-cache-profiles

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `provider-cache-profiles` |
| Type | `Feature / Infra` |
| Stack | `.NET 10 / ASP.NET Core / NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798206284-provider-cache-profiles` |
| Ticket | TBD — blueprint `docs/sdd/specs/spec-05-phased-delivery-plan.md` issue #15 (slice 15a) |
| Status | `Done` |

## 1. User Story

**As an** OpenWebUiCode operator routing models through direct providers and OmniRoute
**I want** an explicit, honest model execution-profile seam and a declarative prompt-cache mode
**So that** cache markers are not controlled only by fragile OmniRoute URL substrings, unknown capabilities fail closed, and later reasoning/structured-output negotiation has one canonical profile to consume.

**Problem context:**

Blueprint `spec-04` RF-001/RF-002 requires explicit provider/model capability profiles and cache-mode metadata. The current code already has a small model-capability resolver (`vision`/`tools`/`thinking`) and an Anthropic cache marker path, but OmniRoute cache suppression is inferred only from `baseUrl.Contains("omniroute")` in `ProviderService` and `ModelWarmer`. That migration heuristic is useful, yet it cannot express operator intent: an OmniRoute deployment may require client-controlled cache markers, while a non-OmniRoute gateway may manage caching itself. This slice creates the execution-profile foundation and wires only the cache decision. Reasoning serialization, provider-native structured output, and typed routing/fallback remain later slices.

## 2. Scope

**In scope:**

- Canonical execution-profile contracts in `Application`: protocol family, streaming/tools/parallel-tools/media support, context/output limits when known, reasoning-effort set, structured-output mode, prompt-cache mode, provider-native compaction support, and capability source.
- A resolver with documented precedence: admin/model override → provider-reported capabilities already available in process → curated embedded model catalog → conservative inference → unknown.
- Operator override key `models:execution-profiles`, keyed by exact model id, `{provider}:{model}`, or glob; no database migration.
- Cache decision contract: `client-controlled` permits local cache markers, `provider-managed`/`disabled` forbid them, `unknown` preserves the legacy OmniRoute URL heuristic only as migration fallback.
- Integration of that decision in all Anthropic payload construction paths and in `ModelWarmer` warming eligibility.
- Telemetry/log signal when the legacy URL heuristic is used because no explicit mode exists.
- Catalog metadata for cache/reasoning/structured output only when the repository can honestly claim it; absent values remain unknown/unsupported instead of fabricated.
- Regression/unit tests and bilingual documentation.

**Out of scope:**

- Provider-native structured-output `response_format` serialization or correction-policy changes.
- Provider-specific reasoning serialization changes; this slice only carries normalized baseline metadata.
- Typed fusion/chain/adaptive routing policy and retry semantics.
- Exact provider pricing, live provider probing, migrations, workflows, dependencies, environment variables, sandbox/outposts/remote execution.
- Public UI for editing execution profiles.
- Treating URL substring inference as authoritative once an explicit override exists.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Application/Contracts/ModelExecutionProfile.cs` — new canonical contracts.
- `src/OpenWebUI.Infrastructure/Services/ModelExecutionProfileResolver.cs` — new resolver and cache-decision helper.
- `src/OpenWebUI.Infrastructure/Services/model-capabilities.json` — assessed as a curated metadata source; intentionally unchanged because cache mode is connection/gateway-dependent.
- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs` — Anthropic cache-control gate.
- `src/OpenWebUI.Infrastructure/Services/ModelWarmer.cs` — cache warming eligibility.
- `src/OpenWebUI.Api/Program.cs` — scoped service registration.
- `tests/OpenWebUI.Api.Tests/` — pure resolver tests plus provider/warmer regressions.
- `docs/en/AGENT-FEATURES.md`, `docs/pt/RECURSOS-AGENTE.md`, `docs/en/ADE-HARNESS.md`, `docs/pt/ADE-HARNESS.md` — bilingual operator/machine documentation.

**Files to read before implementing:**

- `docs/sdd/specs/spec-04-llm-gateway-and-protocols.md` RF-001–RF-003
- `docs/specs/SPEC-20261013-model-roles.md`
- `docs/specs/SPEC-20261018-model-variants.md`
- `docs/specs/SPEC-20261103-agent-prompt-cache.md`
- `src/OpenWebUI.Infrastructure/Services/ModelCapabilityResolver.cs`
- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs`
- `src/OpenWebUI.Infrastructure/Services/ModelWarmer.cs`
- `src/OpenWebUI.Infrastructure/Services/ModelVariantService.cs`
- `tests/OpenWebUI.Api.Tests/ModelVariantTests.cs`
- `tests/OpenWebUI.Api.Tests/CacheKeepaliveTests.cs`
- `tests/OpenWebUI.Api.Tests/AgentPolishTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261225-provider-cache-profiles.md
src/OpenWebUI.Application/Contracts/ModelExecutionProfile.cs
src/OpenWebUI.Infrastructure/Services/ModelExecutionProfileResolver.cs
src/OpenWebUI.Infrastructure/Services/ProviderService.cs
src/OpenWebUI.Infrastructure/Services/ModelWarmer.cs
src/OpenWebUI.Api/Program.cs
tests/OpenWebUI.Api.Tests/ModelExecutionProfileResolverTests.cs
tests/OpenWebUI.Api.Tests/ModelVariantTests.cs
tests/OpenWebUI.Api.Tests/CacheKeepaliveTests.cs or AgentPolishTests.cs
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
docs/en/ADE-HARNESS.md
docs/pt/ADE-HARNESS.md
```

## 4. Requirements

### RF-001: Canonical execution-profile contract

- **Description:** Introduce one typed profile for capabilities consumed by gateway behavior.
- **Rules:**
  - `PromptCacheMode` values are `unknown`, `disabled`, `client-controlled`, `provider-managed` at the serialized boundary.
  - `StructuredOutputMode` values are `unsupported`, `provider-native-json-schema`, `provider-native-json-object`, `local-validation-only` at the serialized boundary.
  - `ReasoningEffort` values are `none`, `low`, `medium`, `high`, `xhigh`, `max` at the serialized boundary.
  - The profile includes protocol family, streaming/tools/parallel-tools/media support, nullable context/output limits, reasoning efforts, structured-output mode, prompt-cache mode, provider-native compaction support, and capability source.
  - Null numeric limits mean unknown; zero is never fabricated.
  - High-risk unknown capabilities fail closed (`false`/`unsupported`/`unknown` as appropriate).
- **Input → Output:** provider/model facts → typed immutable `ModelExecutionProfile`.

### RF-002: Resolver precedence and overrides

- **Description:** Resolve the effective profile without hiding provenance.
- **Rules:**
  - Precedence is: `models:execution-profiles` override → provider-reported capability strings supplied by the caller → curated embedded catalog → conservative inference → unknown.
  - Override lookup accepts exact `{provider}:{modelId}`, exact bare `modelId`, and glob rules; more specific/longer patterns win.
  - Overrides are partial: an override may change only `promptCacheMode` without discarding lower-layer tool/vision facts.
  - Invalid enum values in an override do not become authoritative; the lower layer or unknown is used for that field.
  - `capabilitySource` records the highest contributing layer (`override`, `reported`, `catalog`, `inferred`, or `unknown`) and never upgrades inferred data to authoritative.
  - Resolution is local-only and performs no network probes.
- **Input → Output:** provider id + model id + optional reported capabilities → effective profile with provenance.

### RF-003: Explicit prompt-cache decision

- **Description:** Replace URL substring as the sole determinant of local cache markers.
- **Rules:**
  - `client-controlled` allows local cache-control markers where the protocol/variant already supports them.
  - `provider-managed` and `disabled` forbid local cache-control markers even when `CacheFormat` is set.
  - `unknown` preserves the legacy migration behavior: an Anthropic-compatible URL containing `omniroute` suppresses local markers; other URLs allow markers when `CacheFormat` is set.
  - An explicit mode always wins over URL/name inference.
  - The decision helper is pure and unit-testable.
  - When the legacy URL heuristic is used because no explicit mode exists, the provider service emits a structured debug log with model/mode source but no URL secret/key/content.
- **Input → Output:** effective profile + connection URL → boolean `cacheAllowed` plus decision provenance.

### RF-004: Anthropic provider integration

- **Description:** Use the cache decision in every Anthropic request path.
- **Rules:**
  - Non-streaming completion, non-streaming tools, streaming text, and streaming tools all use the same decision.
  - `model#variant` resolution uses the base model id for profile lookup.
  - Existing `CacheFormat`, `anthropic_cache:false`, `prompt_cache:enabled`, headers, body overlays, and payload shapes remain unchanged when no explicit profile exists.
  - No cache marker is fabricated for protocols other than the existing Anthropic path.
- **Input → Output:** chat request + effective profile → Anthropic payload with or without cache markers.

### RF-005: ModelWarmer integration

- **Description:** Consume the same explicit cache mode for warming eligibility.
- **Rules:**
  - Explicit `client-controlled` allows warming even when the legacy OmniRoute URL heuristic would skip it.
  - Explicit `provider-managed` or `disabled` skips warming even when the legacy heuristic would allow it.
  - `unknown` preserves existing OmniRoute-only warming behavior.
  - Existing billable, activity, interval, and failure-tolerance rules remain unchanged.
- **Input → Output:** warming model entry + profile → send or skip keepalive ping.

### RF-006: Curated catalog honesty

- **Description:** Extend the embedded model catalog only with defensible metadata.
- **Rules:**
  - Existing capability strings remain unchanged.
  - Optional profile fields may be added per rule; absent fields stay unknown/conservative.
  - Anthropic Claude rules do **not** declare a cache mode in this slice: cache control is connection/gateway-dependent, and a global catalog value would incorrectly override the OmniRoute migration heuristic.
  - No exact context-window/output limit is invented without provider evidence; unknown remains null.
- **Input → Output:** catalog rule → partial curated profile layer.

### RF-007: Documentation

- **Description:** Document the operator contract in English and pt-BR.
- **Rules:**
  - Document `models:execution-profiles` shape, cache modes, precedence, migration heuristic, and examples for OmniRoute.
  - Document that reasoning/provider-native structured output are metadata-only in this slice and not yet negotiation behavior.
  - Do not expose API keys or copy real endpoint secrets.

## 5. API Contract

No public HTTP endpoint changes. The operator-facing kv contract is additive:

```json
{
  "models:execution-profiles": {
    "anthropic:claude-sonnet-4*": {
      "promptCacheMode": "client-controlled",
      "reasoningEfforts": ["low", "medium", "high"],
      "structuredOutput": "local-validation-only"
    },
    "openai:*": {
      "promptCacheMode": "provider-managed"
    }
  }
}
```

Effective cache decision:

| mode | legacy OmniRoute URL heuristic | local markers |
| --- | --- | --- |
| `client-controlled` | either | allowed when `CacheFormat` exists |
| `provider-managed` | either | forbidden |
| `disabled` | either | forbidden |
| `unknown` | positive | forbidden (migration fallback) |
| `unknown` | negative | existing behavior |

## 6. Acceptance Criteria

- [x] **Given** no override **when** an Anthropic-compatible OmniRoute URL is used **then** cache markers remain suppressed exactly as before.
- [x] **Given** override `promptCacheMode=client-controlled` **when** the same OmniRoute URL is used **then** cache markers are emitted.
- [x] **Given** override `promptCacheMode=provider-managed` **when** a non-OmniRoute URL is used **then** cache markers are suppressed.
- [x] **Given** override `promptCacheMode=disabled` **when** a non-OmniRoute URL is used **then** cache markers are suppressed.
- [x] **Given** the same model and all four Anthropic request paths **when** cache is disallowed **then** none of the payloads contain `cache_control`.
- [x] **Given** `model#high` **when** profile lookup runs **then** the base model id is used and variant/body/header behavior remains unchanged.
- [x] **Given** an invalid enum in an override **when** resolution runs **then** that field does not become authoritative and provenance remains honest.
- [x] **Given** a partial override containing only cache mode **when** lower layers report tools/vision **then** those lower-layer facts remain in the effective profile.
- [x] **Given** an OmniRoute model and explicit `client-controlled` **when** ModelWarmer evaluates it **then** warming is allowed subject to existing billable/activity rules.
- [x] **Given** explicit `provider-managed` or `disabled` **when** ModelWarmer evaluates it **then** no ping is sent.
- [x] **Given** numeric limits absent from every layer **when** the profile is serialized **then** they remain null rather than zero.
- [x] **Given** sensitive endpoint keys/urls **when** telemetry/logging is inspected **then** no API key, user content, provider payload, or full credential material is emitted.

## 7. Task Plan

- [x] **T1 — Contracts/resolver red:** write failing tests for enum parsing, precedence, partial merge, invalid values, provenance, null numeric limits, and glob specificity.
- [x] **T2 — Contracts/resolver green:** implement `ModelExecutionProfile` contracts and resolver.
- [x] **T3 — Cache decision red:** write failing pure/provider tests for explicit client-controlled/provider-managed/disabled/unknown and `model#variant` base lookup.
- [x] **T4 — Provider integration:** implement shared cache decision and wire all four Anthropic paths.
- [x] **T5 — Warmer integration red/green:** cover explicit allow/skip plus legacy fallback.
- [x] **T6 — Catalog/docs:** assess catalog honesty without inventing connection-dependent cache facts, bilingual docs, and examples.
- [x] **T7 — Validation/PR/bookkeeping:** focused regression, Release build, guards, review, green PR merge, post-merge validation, separate archive PR.

## 8. Organization Guardrails

- Never commit directly to `main`; use this branch and PR.
- Do not modify `.github/workflows/` in this slice.
- Do not commit secrets, `.env`, SQLite databases, or credentials.
- Production changes require tests; use TDD red→green for resolver/provider/warmer behavior.
- Public APIs require XML documentation.
- User/operator docs in `docs/` must exist in pt-BR and en-US; test names/comments in pt-BR; code/commits in English.
- Do not copy URLs with credentials, API keys, user prompts, provider payloads, file contents, or output into telemetry/metadata.
- This SPEC is implementation source of truth; deviations require updating the SPEC before or with the code.

## 9. Definition of Done

- [x] All RF-001–RF-007 implemented or any deliberate deferral documented in this SPEC before implementation.
- [x] Focused resolver/provider/warmer tests green.
- [x] Regression tests for model variants/cache keepalive/prompt cache green.
- [x] `dotnet build OpenWebUI.slnx -c Release --no-incremental` clean.
- [x] Drift guards (`check-spec-status.py`, docs parity, client guards when applicable) green.
- [x] PR created with template and validated by CI/Qodana/review.
- [x] PR merged only when green.
- [x] Post-merge `main` validated green.
- [x] SPEC moved to `docs/specs/`, marked `Done`, and bookkeeping merged in a separate PR.

## Delivered

Implemented in PR [#1097](https://github.com/afonsoft/OpenWebUiCode/pull/1097), squash-merged as `59edec49` (`feat: add provider execution cache profiles`). The final implementation head was `e49b41af` after the pre-merge Qodana cleanup commit.

Local validation on the final head: Release `--no-incremental` build clean with 0 warnings/0 errors; focused resolver/provider/warmer regression validation 80/80 green; SPEC/docs/client guards green. The full suite/coverage was intentionally left to CI.

The PR initially reported 17 new Qodana problems; they were fixed before merge in `e49b41af`. Final PR validation completed green before merge, including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, Qodana, CodeQL, SonarQube, secret scan, client validation, Docker build, visual smoke, axe-core and real-provider chat E2E.

Authoritative post-merge validation of integrated `main` commit `59edec49c51c347961d6f6540f30ed74340d34eb` completed with 26 checks passing, 0 failing, and only the expected `PR test policy` skipped, including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, `Coverage Baseline Ratchet`, Qodana, CodeQL, Trivy, SonarQube, secret scan, client validation, visual smoke, axe-core and real-provider chat E2E. Independent Devin Review/child review remained unavailable because prior attempts in this organization returned HTTP 402 trial/quota exhaustion; this is recorded as an availability limitation, not as a review pass.

## Open Questions / Pending Ambiguity

- Reasoning serialization is implemented in the follow-on `reasoning-baseline` slice rather than this cache-profile slice.
- Provider-native structured-output negotiation and typed routing/fallback policy remain later blueprint slices.
- Exact per-provider limits/pricing still require explicit operator or curated evidence; unknown values intentionally remain null/conservative.

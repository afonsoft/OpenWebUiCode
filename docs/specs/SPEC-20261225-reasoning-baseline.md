# SPEC-20261225-reasoning-baseline

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `reasoning-baseline` |
| Type | `Feature / Infra` |
| Stack | `.NET 10 / ASP.NET Core / NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798211500-reasoning-baseline` |
| Ticket | blueprint `docs/sdd/specs/spec-05-phased-delivery-plan.md` issue #15 (slice 15b) |
| Status | `Done` |

## 1. User Story

**As an** OpenWebUiCode operator using reasoning-capable models across OpenAI-compatible, Anthropic, Gemini and Ollama providers
**I want** one normalized reasoning-effort contract serialized through the execution profile
**So that** `model#effort` and direct `reasoning_effort` do not depend on stringly typed per-provider passthroughs, unsupported requests degrade visibly, and reasoning text remains separate from final content.

**Problem context:** blueprint `spec-04` RF-003 requires normalized reasoning-effort controls. The codebase already streams provider reasoning in a separate channel and already exposes native knobs (`reasoning_effort` pass-through for OpenAI-shaped payloads, `thinking_budget` for Anthropic/Gemini, `thinking_level` for Gemini Interactions), but there is no capability-aware normalization. Invalid or unsupported values can be passed raw to a provider, and a `model#effort` variant can be admitted by custom-model metadata while the execution-profile layer has no normalized serialization contract.

## 2. Scope

**In scope:**

- Pure normalization of requested effort values `none`, `low`, `medium`, `high`, `xhigh`, `max` (case/whitespace tolerant at the internal boundary).
- Execution-profile consumption for reasoning decisions, including curated catalog metadata and `thinking` capability as a conservative baseline signal.
- Optional operator exact-only mode through kv `models:reasoning-exact-only` (default false).
- Canonical serialization of the normalized effort in existing provider paths:
  - OpenAI-compatible/Ollama OpenAI-shaped payload: normalized `reasoning_effort` string.
  - Anthropic Messages API: normalized budget mapped to existing `thinking:{type:"enabled",budget_tokens:N}` contract.
  - Gemini generateContent: normalized budget mapped to existing `generationConfig.thinkingConfig.thinkingBudget`.
  - Gemini Interactions API: normalized level mapped to existing `generation_config.thinking_level` when positive; `none` maps to `thinking_budget=0`.
  - Ollama native `/api/chat`: positive effective effort maps to `think=true`; `none` maps to `think=false`.
- Gateway canonical baseline budgets for token-budget providers: `low=1024`, `medium=2048`, `high=4096`, `xhigh=8192`, `max=16384`; existing provider clamps/caps remain authoritative after mapping.
- Nearest-lower degradation when exact-only is false. If no lower supported positive level exists, the effort is omitted and telemetry records the drop.
- Structured debug telemetry for invalid, unknown-capability, degraded and dropped decisions; telemetry contains provider/model/requested/effective/source/reason only, never prompts, payloads, URLs with credentials, keys or user content.
- Unit/provider regression tests and bilingual operator documentation.

**Out of scope:**

- Provider-native structured-output negotiation, typed routing/fallback, exact provider pricing, live probing, migrations, workflows, dependencies, environment variables, public UI editing, sandbox/outposts/remote execution.
- Persisting/replaying Anthropic signed thinking blocks; existing direct `thinking_budget` behavior and documented replay limitation remain unchanged.
- A new strict machine mode. Unsupported requests degrade explicitly with telemetry in this slice because no machine-wide strict reasoning mode exists.
- Rewriting custom `compatibility.reasoningField` legacy passthrough semantics; canonical normalization owns only `reasoning_effort` and the provider serializers it feeds.
- Exact per-model provider claims that the repository cannot defend. Missing values remain unknown; operators can use `models:execution-profiles`.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/Services/ReasoningEffortPolicy.cs` — new pure normalization/decision policy.
- `src/OpenWebUI.Infrastructure/Services/ModelExecutionProfileResolver.cs` — treat `thinking` capability as conservative reasoning support and read curated effort metadata.
- `src/OpenWebUI.Infrastructure/Services/model-capabilities.json` — defensible baseline effort metadata for known thinking families.
- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs` — resolve profile once per request path, normalize canonical effort, and serialize through provider-native knobs.
- `tests/OpenWebUI.Api.Tests/ReasoningEffortPolicyTests.cs` and provider test fixtures.
- `docs/en/AGENT-FEATURES.md`, `docs/pt/RECURSOS-AGENTE.md`, `docs/en/ADE-HARNESS.md`, `docs/pt/ADE-HARNESS.md`.

**Files to read before implementing:**

- `docs/sdd/specs/spec-04-llm-gateway-and-protocols.md` RF-001–RF-003
- `.specs/SPEC-20261225-provider-cache-profiles.md`
- `docs/specs/SPEC-20261018-model-variants.md`
- `docs/specs/SPEC-20261103-anthropic-thinking-config.md`
- `docs/specs/SPEC-20261103-gemini-native-tools.md`
- `docs/specs/SPEC-20261103-gemini-interactions-api.md`
- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs`
- `src/OpenWebUI.Infrastructure/Services/ModelExecutionProfileResolver.cs`
- `src/OpenWebUI.Infrastructure/Services/ModelVariantService.cs`

## 4. Requirements

### RF-001: Pure normalized effort decision

- **Description:** Normalize requested reasoning effort independent of provider transport.
- **Rules:**
  - Accepted canonical values are `none`, `low`, `medium`, `high`, `xhigh`, `max`; comparison is case-insensitive and surrounding whitespace is ignored internally.
  - Invalid/non-string values produce `invalid` and are not serialized.
  - Exact supported values serialize unchanged.
  - When exact-only is false, an unsupported positive value degrades to the nearest lower supported positive level; `none` never upgrades to a positive level.
  - When exact-only is true, or no lower supported positive level exists, the request effort is omitted with reason `unsupported`.
  - An empty profile effort set means unknown/unsupported and must not silently fabricate support.
- **Input → Output:** raw effort + profile + exact-only flag → decision `{status, requested, effective, reason}`.

### RF-002: Capability baseline

- **Description:** Populate profile reasoning support without inventing precise provider claims.
- **Rules:**
  - Explicit `reasoningEfforts` in `models:execution-profiles` remains the strongest local layer.
  - Catalog entries for known thinking families may declare conservative positive levels explicitly.
  - A reported/catalog `thinking` capability without explicit levels implies only conservative baseline support for `low`; it never implies `xhigh`/`max`.
  - Absence of evidence leaves the set empty/unknown rather than fabricating support.
  - Existing custom-model variant admission remains unchanged, but canonical serialization still depends on the execution profile or operator override.
- **Input → Output:** catalog/reported/override metadata → effective reasoning effort set.

### RF-003: Provider serialization

- **Description:** Serialize the normalized effective effort through existing native knobs.
- **Rules:**
  - OpenAI-compatible chat payload carries canonical lowercase `reasoning_effort` only when the decision has a positive/non-none effective value supported by the profile; `none` is serialized only when explicitly supported.
  - Anthropic maps positive effective effort to baseline budget tokens and uses existing `thinking` clamp/max-token logic; `none` omits thinking.
  - Gemini generateContent maps positive effective effort to the same canonical baseline budgets; `none` maps to `thinkingBudget=0` only when support is known.
  - Gemini Interactions maps positive effective effort to `thinking_level`; `none` maps to `thinking_budget=0` when support is known.
  - Ollama native maps any positive effective effort to `think=true` and `none` to `think=false`; unsupported/invalid effort is omitted.
  - Direct numeric `thinking_budget` remains a provider-native override and wins when explicitly supplied without `reasoning_effort`; when both exist, normalized `reasoning_effort` wins and duplicate native reasoning keys (`thinking_budget`, `thinking_level`, `think`) are removed to avoid conflicting intent.
  - Legacy custom `compatibility.reasoningField` keys other than canonical `reasoning_effort` are not reinterpreted in this slice.
- **Input → Output:** normalized decision + request params → provider payload with one unambiguous reasoning control.

### RF-004: Telemetry and content separation

- **Description:** Degradation is observable without leaking sensitive content.
- **Rules:**
  - Emit structured debug telemetry for `invalid`, `unknown`, `degraded`, and `dropped` decisions with safe fields only.
  - Exact decisions do not need noisy per-request logging.
  - Existing reasoning stream separation remains unchanged: reasoning tokens/content never enter final visible content because of this slice.
  - No provider payload/message content is copied into telemetry.
- **Input → Output:** normalization decision → safe diagnostic signal.

### RF-005: Documentation

- **Description:** bilingual docs explain normalized effort, exact-only mode, baseline budget mapping, degradation and operator overrides.

## 5. API Contract

No public HTTP endpoint changes. Existing internal parameter:

```json
{ "reasoning_effort": "high" }
```

Operator controls:

```json
{
  "models:reasoning-exact-only": false,
  "models:execution-profiles": {
    "openai:gpt-5*": { "reasoningEfforts": ["low", "medium", "high"] },
    "anthropic:claude-sonnet-4*": { "reasoningEfforts": ["low", "medium", "high"] }
  }
}
```

Canonical baseline budget mapping for token-budget serializers:

| normalized effort | budget tokens |
| --- | ---: |
| low | 1024 |
| medium | 2048 |
| high | 4096 |
| xhigh | 8192 |
| max | 16384 |

## 6. Acceptance Criteria

- [x] **Given** `reasoning_effort:"HIGH"` and profile `[low,medium,high]` **when** an OpenAI-compatible payload is built **then** the wire value is exactly `high`.
- [x] **Given** request `xhigh`, profile `[low,medium,high]` and exact-only false **when** normalization runs **then** effective effort is `high` and telemetry marks degradation.
- [x] **Given** the same input with exact-only true **when** normalization runs **then** no reasoning effort is serialized and telemetry marks dropped/unsupported.
- [x] **Given** invalid effort `turbo` **when** normalization runs **then** no reasoning control is serialized and telemetry marks invalid.
- [x] **Given** Anthropic profile support and `high` **when** payload is built **then** `thinking.budget_tokens` is `4096` and existing max-token clamp rules apply.
- [x] **Given** Gemini generateContent support and `medium` **when** payload is built **then** `thinkingConfig.thinkingBudget` is `2048`.
- [x] **Given** Gemini Interactions support and `medium` **when** payload is built **then** `generation_config.thinking_level` is `medium`.
- [x] **Given** Ollama native support and any positive effective effort **when** payload is built **then** `think` is true; `none` produces false.
- [x] **Given** both `reasoning_effort` and `thinking_budget` **when** payload is built **then** normalized effort wins and only one reasoning control family is present.
- [x] **Given** a `thinking` capability but no explicit levels **when** profile resolution runs **then** only conservative baseline support is inferred, never `xhigh`/`max`.
- [x] **Given** a degraded/dropped decision **when** telemetry is inspected **then** no prompt, provider payload, API key, credential-bearing URL or user content appears.
- [x] **Given** existing reasoning stream fixtures **when** regression tests run **then** reasoning remains outside final content.

## 7. Task Plan

- [x] **T1 — Policy red/green:** pure tests and implementation for parse/exact/degrade/drop decisions.
- [x] **T2 — Profile baseline:** resolver/catalog tests and metadata updates.
- [x] **T3 — Provider normalization red:** wire tests proving current raw/conflicting behavior is wrong per provider.
- [x] **T4 — Provider serialization green:** integrate resolver/policy in provider paths and native serializers.
- [x] **T5 — Regression/docs:** stream-separation regression, bilingual docs, SPEC checklist update.
- [x] **T6 — Validation/PR/bookkeeping:** focused regression, Release build, guards, review, green PR merge, post-merge validation, separate archive PR.

## 8. Organization Guardrails

- Never commit directly to `main`; use this branch and PR.
- Do not modify `.github/workflows/` in this slice.
- Do not commit secrets, `.env`, SQLite databases, or credentials.
- Production changes require tests; use TDD red→green.
- Public APIs require XML documentation.
- User/operator docs in `docs/` must exist in pt-BR and en-US; test names/comments in pt-BR; code/commits in English.
- Do not copy prompts, provider payloads, API keys, credential-bearing URLs, file contents or user output into telemetry/metadata.
- This SPEC is implementation source of truth; deviations require updating the SPEC before or with the code.

## 9. Definition of Done

- [x] RF-001–RF-005 implemented or deliberate deviations documented here before implementation.
- [x] Focused pure/provider tests green.
- [x] Existing reasoning stream, variant, Anthropic/Gemini/Ollama/OpenAI regression tests green.
- [x] `dotnet build OpenWebUI.slnx -c Release --no-incremental` clean.
- [x] Drift guards (`check-spec-status.py`, docs parity, client guards when applicable) green.
- [x] PR created with template and validated by CI/Qodana/review.
- [x] PR merged only when green.
- [x] Post-merge `main` validated green.
- [x] SPEC moved to `docs/specs/`, marked `Done`, and bookkeeping merged in a separate PR.

## Delivered

Implemented in PR [#1099](https://github.com/afonsoft/OpenWebUiCode/pull/1099), squash-merged as `c7e8c7de` (`feat: normalize provider reasoning effort`). The final implementation head was `b5e1b858` after the pre-merge Qodana cleanup commit.

Local validation on the final head: Release `--no-incremental` build clean with 0 warnings/0 errors; focused pure/provider/reasoning regression validation 305/305 green; SPEC/docs/i18n/client guards green. The full suite/coverage was intentionally left to CI.

The PR initially reported 6 new Qodana problems in resolver tests; they were fixed before merge in `b5e1b858`. Final PR validation completed green before merge with 26 checks passing, 0 failing and 2 skipped, including `Tests + Coverage Gate (NUnit)`, Qodana, CodeQL, SonarQube, secret scan, client validation, Docker build, visual smoke, axe-core and real-provider chat E2E.

Authoritative post-merge validation of integrated `main` commit `c7e8c7de861c339af59e9e4dc16738a622f19de0` completed with 26 checks passing, 0 failing, and only the expected `PR test policy` skipped, including `Tests + Coverage Gate (NUnit)`, Qodana, CodeQL, Trivy, SonarQube, secret scan, client validation, visual smoke, axe-core and real-provider chat E2E. Independent Devin Review/child review remained unavailable because prior attempts in this organization returned HTTP 402 trial/quota exhaustion; this is recorded as an availability limitation, not as a review pass.

## Open Questions / Pending Ambiguity

- Provider-native structured-output negotiation is implemented in the follow-on `structured-output-negotiation` slice rather than this reasoning slice.
- Typed routing/fallback policy remains a later blueprint slice.
- Anthropic signed thinking-block persistence/replay remains an existing documented limitation outside this slice.

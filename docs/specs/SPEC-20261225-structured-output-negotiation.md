# SPEC-20261225-structured-output-negotiation

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `structured-output-negotiation` |
| Type | `Feature / Infra` |
| Stack | `.NET 10 / ASP.NET Core / NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798219763-structured-output-negotiation` |
| Ticket | blueprint `docs/sdd/specs/spec-05-phased-delivery-plan.md` issue #15 (slice 15c) |
| Status | `Done` |

## 1. User Story

**As an** OpenWebUiCode operator using run-level `outputSchema` contracts across OpenAI-compatible, Anthropic, Gemini and Ollama providers
**I want** the gateway to negotiate provider-native structured-output modes explicitly before falling back to local validation
**So that** compatible schemas use the strongest provider guarantee available, weaker JSON-object modes are visibly distinguished, incompatible/unsupported schemas degrade honestly, and local validation/correction remains the deterministic safety net.

**Problem context:** blueprint `spec-04` RF-004 requires provider-native JSON Schema when supported, provider-native JSON-object as a weaker mode, local validation/corrective retry as fallback, explicit rejection/degradation of incompatible schema features, no remote `$ref` fetching, and preservation of raw text plus parsed-output diagnostics. The merged run structured-output slice validates locally, but its telemetry currently hardcodes `validationMode="local"` and `providerMode="local_fallback"` even when a provider could enforce the format. `ChatCompletionRequest` has no internal structured-output execution seam, and provider serializers do not emit OpenAI `response_format`, Anthropic `output_config.format`, Gemini response schema fields, or Ollama `format` from a run contract.

## 2. Scope

**In scope:**

- A pure negotiation/compatibility policy for run-level structured output, using the already bounded local schema subset as input and never fetching remote references.
- Execution-profile/catalog metadata for conservative provider-native support, while preserving operator overrides through `models:execution-profiles`.
- Internal execution fields on `ChatCompletionRequest` that are ignored by JSON serialization/deserialization and are populated only by the run executor from a validated `StructuredOutputContract`.
- Provider-native serialization when negotiated:
  - OpenAI-compatible chat completions: `response_format={"type":"json_schema","json_schema":{"name":"run_output","schema":<schema>,"strict":true}}`; weaker object mode: `{"type":"json_object"}`.
  - Anthropic Messages API: `output_config={"format":{"type":"json_schema","schema":<schema>}}` when schema mode is negotiated; object-only mode is unsupported and degrades locally.
  - Gemini generateContent: `generationConfig.responseMimeType="application/json"` plus `responseSchema=<schema>` for schema mode; object mode uses only the JSON MIME type.
  - Gemini Interactions API: top-level `response_format={"type":"text","mime_type":"application/json","schema":<schema>}` for schema mode; object mode omits `schema`.
  - Ollama native `/api/chat`: `format=<schema object>` for schema mode; object mode uses `format="json"`.
- Internal run schema negotiation wins over manually supplied conflicting generation keys (`response_format`, `format`, Gemini response schema/MIME fields and Anthropic `output_config`) when a run contract exists; behavior without a run contract remains unchanged.
- Honest structured-output telemetry in run events: `providerMode` becomes `provider_native_json_schema`, `provider_native_json_object`, or remains exactly `local_fallback`; `validationMode` remains exactly `local` because local validation is still authoritative. Telemetry also includes safe structural `negotiationReason` and capability source, never schema/output content.
- The existing prompt contract remains present in all modes in this slice. Provider-native enforcement is additive; local validation and the existing one-shot correction remain the fallback and final validator.
- Provider serializer tests, run executor tests, resolver/catalog tests, bilingual operator documentation.

**Out of scope:**

- Typed routing/fallback policy, exact provider pricing, live probing, migrations, workflows, dependencies, environment variables, public UI editing, sandbox/outposts/remote execution.
- Public direct-chat structured-output API. The new request fields are internal-only and JSON-ignored; direct HTTP callers cannot bind them.
- Removing the existing schema prompt or provider-specific prompt suppression. Gemini documentation recommends not duplicating schemas, but this slice prioritizes a uniform correction/fallback contract; prompt suppression is a later optimization.
- Full JSON Schema support beyond the existing bounded local subset. Unsupported local keywords are still rejected by the existing validator before negotiation.
- Remote `$ref` fetching, network schema resolution, or schema transformation/rewriting.
- Exact support claims that cannot be defended. Absence of evidence means local fallback; operators may override locally.
- Changing the separate child/subagent structured-output retry-run mechanism.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/Services/StructuredOutputNegotiationPolicy.cs` — new pure negotiation and provider compatibility policy.
- `src/OpenWebUI.Infrastructure/Services/StructuredOutputWireFormatter.cs` — bounded provider-native wire serialization after overlays.
- `src/OpenWebUI.Application/Contracts/ModelContracts.cs` — additive JSON-ignored internal execution fields.
- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs` — resolve negotiation and invoke the wire formatter after variant/body overlays.
- `src/OpenWebUI.Infrastructure/Services/model-capabilities.json` — conservative catalog metadata.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — attach internal schema fields, compute negotiation metadata, preserve local validation/correction.
- `tests/OpenWebUI.Api.Tests/` — pure policy, resolver and provider/run regression tests.
- `docs/en/AGENT-FEATURES.md`, `docs/pt/RECURSOS-AGENTE.md`, `docs/en/ADE-HARNESS.md`, `docs/pt/ADE-HARNESS.md`.

**Files to read before implementing:**

- `docs/sdd/specs/spec-04-llm-gateway-and-protocols.md` RF-004
- `docs/specs/SPEC-20261225-run-structured-output.md` (archived #14 contract)
- `.specs/SPEC-20261225-reasoning-baseline.md` (profile/normalization pattern)
- `src/OpenWebUI.Infrastructure/ChatTools/StructuredOutput.cs`
- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs`
- `src/OpenWebUI.Infrastructure/Services/ModelExecutionProfileResolver.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- Official provider evidence already reviewed: OpenAI Chat Completions `response_format`; Anthropic `output_config.format`; Gemini generateContent `responseMimeType`/`responseSchema` and Interactions `response_format`; Ollama `/api/chat` `format`.

## 4. Requirements

### RF-001: Pure negotiation decision

- **Description:** Decide the strongest honest execution mode independent of transport.
- **Rules:**
  - Inputs are schema JSON, schema contract mode (`strict`/`permissive`), provider family and resolved execution profile.
  - `ProviderNativeJsonSchema` capability plus a provider-compatible schema selects schema mode.
  - Otherwise `ProviderNativeJsonObject` capability selects weaker object mode when the provider transport has a documented JSON-object mode.
  - Otherwise execution remains local fallback. This is explicit degradation, not failure, because the existing contract already defines local validation/correction as the fallback.
  - Invalid JSON or a non-object/nonexistent schema never reaches provider serialization; result is local fallback with a safe structural reason.
  - No remote `$ref` is fetched. The existing local subset already rejects `$ref`; negotiation must not add fetching or transformation.
- **Input → Output:** contract + profile + provider → `{executionMode, providerMode, reason, capabilitySource}`.

### RF-002: Conservative provider schema compatibility

- **Description:** Native schema mode is used only for a conservative subset whose semantics the provider can enforce without silent loss.
- **Rules:**
  - The root schema must be an object schema for native schema mode in this slice.
  - Keywords outside the existing local subset never occur because validation rejects them first. For native schema mode, the conservative annotation/structure keys considered are `$schema`, `title`, `description`, `type`, `properties`, `required`, `items`, `enum`, `additionalProperties` and `anyOf`; `oneOf`, `nullable`, `default` and `examples` degrade to local fallback rather than being rewritten.
  - OpenAI strict mode additionally requires `additionalProperties:false` on every object node and every key in `properties` to be listed in `required`; otherwise degrade locally.
  - Anthropic additionally requires `additionalProperties:false` on every object node; `oneOf`/`nullable` are unsupported, and `anyOf` combined with structural keywords on the same schema node degrades locally.
  - Gemini documented structured-output fields omit `additionalProperties`; because Gemini ignores unsupported fields rather than enforcing them, any `additionalProperties` key degrades Gemini schema mode locally. `oneOf` also degrades.
  - Ollama accepts a raw JSON schema in `format`; absent documented feature limitations, this slice permits the same conservative subset but still rejects `oneOf`/`nullable`/object-valued `additionalProperties` rather than guessing. Hosted cloud transport is an explicit exception and degrades locally.
  - JSON-object mode does not enforce schema semantics; it may be selected even when schema features are incompatible, but metadata must identify it as the weaker object mode and local validation remains mandatory.
- **Input → Output:** parsed schema + provider → compatible/incompatible + structural reason.

### RF-003: Execution-profile metadata

- **Description:** Resolve provider-native capability without inventing support.
- **Rules:**
  - Explicit `structuredOutput` in `models:execution-profiles` remains the strongest local layer and uses existing enum parsing (`provider-native-json-schema`, `provider-native-json-object`, `local-validation-only`, `unsupported` and tolerant spellings already supported by the resolver).
  - Curated catalog metadata is conservative:
    - OpenAI `gpt-4o*`, `chatgpt-4o*`, `gpt-4.1*`, `gpt-5*`: schema mode.
    - OpenAI `gpt-4-turbo*`, `gpt-3.5-turbo*`: object mode.
    - Anthropic Claude catalog families: schema mode, serialized only through the documented `output_config.format` path.
    - Google `gemini*`: schema mode.
    - Ollama local model families already present in the catalog: schema mode. Direct hosted `ollama.com` connections and `:cloud` model ids are transport-level exceptions because Ollama documents that cloud structured outputs are currently unsupported; they degrade locally despite catalog metadata.
  - Unsupported/unknown absence means local fallback. Operator overrides can explicitly broaden or narrow support.
  - `capabilitySource` identifies the layer that contributed the structured-output mode specifically; unrelated reported/profile facts must not relabel catalog or override provenance.
  - No live probing is added.
- **Input → Output:** catalog/reported/override metadata → effective structured-output mode.

### RF-004: Internal request seam and precedence

- **Description:** Carry the validated run contract to serializers without exposing a new public JSON binding.
- **Rules:**
  - `ChatCompletionRequest` gains additive JSON-ignored internal fields for schema JSON, schema contract mode and negotiated execution mode.
  - The run executor populates schema JSON/mode only from `StructuredOutputContract` after the existing bounded validation; external request JSON cannot bind these fields.
  - ProviderService computes the execution mode after provider overlay resolution and stores only the enum-like mode in the internal request field; schema content is never logged or copied into metadata.
  - Internal structured-output serialization is applied after `ExtraBody`/variant overlay merge, so the run contract wins over conflicting manual generation keys and overlays.
  - Requests without a run contract keep existing passthrough behavior unchanged, including direct user-supplied `response_format`/`format`.
- **Input → Output:** validated contract → internal request state → unambiguous provider payload.

### RF-005: Provider serialization

- **Description:** Emit exact documented native shapes for the negotiated mode.
- **Rules:**
  - OpenAI-compatible schema mode emits `response_format.type="json_schema"`, fixed name `run_output`, schema object and `strict=true`; object mode emits only `type="json_object"`.
  - Anthropic schema mode emits `output_config.format.type="json_schema"` and `schema`; requests using that field use the documented newer Anthropic API version header, while ordinary requests keep the existing version behavior.
  - Gemini generateContent schema mode emits both `responseMimeType="application/json"` and `responseSchema`; object mode emits only the MIME type.
  - Gemini Interactions schema mode emits top-level `response_format` with `type="text"`, `mime_type="application/json"` and `schema`; object mode omits `schema`.
  - Ollama schema mode passes the schema object in `format`; object mode passes string `json`.
  - Unsupported provider transport/capability emits nothing and remains local fallback.
  - Serialization never copies schema content into logs or telemetry.
- **Input → Output:** internal execution state → provider payload field(s).

### RF-006: Run integration and telemetry

- **Description:** Metadata must describe what actually happened while preserving local validation.
- **Rules:**
  - The executor attaches internal schema fields before enrichment so ordinary completions, streamed completions and tool-loop completions all inherit them.
  - Before validation, the executor resolves negotiation through the same effective provider/overlay path used by ProviderService. Duplicate model-discovery cost is avoided by existing cache; no additional probe endpoint is introduced.
  - `structured_output` success/error event metadata keeps `validationMode="local"` and uses exact `providerMode` values `provider_native_json_schema`, `provider_native_json_object`, or `local_fallback`.
  - Add safe `negotiationReason` and `capabilitySource` strings. Never include schema JSON, raw output, prompts, provider payloads, API keys, URLs with credentials or user content.
  - The existing raw final text remains the source for validation and correction; parsed output diagnostics remain additive. Provider-native enforcement does not bypass local validation.
  - Strict mode keeps the existing one silent non-streaming no-tools correction in the same run. The correction request preserves the internal structured-output fields, so native enforcement also applies to correction when supported.
- **Input → Output:** final text + contract + negotiation → validated output + honest structural metadata.

### RF-007: Documentation

- **Description:** bilingual docs explain provider modes, compatibility/degradation, catalog/override controls, telemetry and the continued local validator/corrector role.

## 5. API Contract

No public HTTP endpoint changes and no new public request binding. Existing run contract remains:

```json
{
  "outputSchema": { "type": "object", "properties": {} },
  "schemaMode": "strict"
}
```

Operator profile override example:

```json
{
  "models:execution-profiles": {
    "openai:gpt-5*": { "structuredOutput": "provider-native-json-schema" },
    "ollama:qwen3*": { "structuredOutput": "provider-native-json-schema" },
    "proxy:*": { "structuredOutput": "local-validation-only" }
  }
}
```

Structured event metadata additions/changes:

```json
{
  "validationMode": "local",
  "providerMode": "provider_native_json_schema",
  "negotiationReason": "compatible",
  "capabilitySource": "catalog"
}
```

Allowed `providerMode` values are exactly `provider_native_json_schema`, `provider_native_json_object`, and `local_fallback` (the existing spelling is preserved for fallback compatibility).

## 6. Acceptance Criteria

- [x] **Given** a compatible object schema and OpenAI schema capability **when** a payload is built **then** `response_format` uses `json_schema`, fixed name `run_output` and `strict=true`.
- [x] **Given** an OpenAI schema whose object omits `additionalProperties:false` or optional properties **when** negotiation runs **then** execution degrades explicitly to local fallback or object mode according to capability, never silent schema mode.
- [x] **Given** object-mode-only capability **when** negotiation runs **then** the provider receives its documented JSON-object control and event metadata says `provider_native_json_object`, not schema mode.
- [x] **Given** unsupported/unknown capability **when** a run finishes **then** no provider format field is emitted and metadata remains exactly `local_fallback`.
- [x] **Given** Anthropic schema capability and compatible schema **when** payload is built **then** `output_config.format` contains the schema and ordinary non-structured requests keep existing wire behavior.
- [x] **Given** Gemini generateContent schema mode **when** payload is built **then** both JSON MIME type and response schema are present; object mode has only the MIME type.
- [x] **Given** Gemini Interactions schema mode **when** payload is built **then** top-level `response_format` has the documented shape.
- [x] **Given** Ollama schema/object mode **when** payload is built **then** `format` is respectively the schema object or string `json`.
- [x] **Given** a run contract plus manually conflicting `response_format`/`format`/overlay keys **when** payload is built **then** the run contract wins; without a run contract existing passthrough behavior is unchanged.
- [x] **Given** schema containing `oneOf`, `nullable`, object-valued `additionalProperties` or a non-object root **when** schema-mode negotiation runs **then** it degrades explicitly with a structural reason and no remote fetch/transformation occurs.
- [x] **Given** a strict run with provider-native mode and invalid output **when** validation fails **then** the existing same-run correction still runs with tools disabled and the correction request preserves native execution.
- [x] **Given** event metadata **when** inspected **then** `validationMode` is `local`, `providerMode` is honest, and neither schema content nor output/user content appears in `negotiationReason`/source fields.
- [x] **Given** external JSON containing the internal field names **when** a request is deserialized **then** those fields are not bound.
- [x] **Given** direct hosted Ollama cloud or a `:cloud` model id **when** negotiation runs **then** catalog schema support is not used and execution degrades locally.
- [x] **Given** docs in English and Portuguese **when** read **then** they describe native schema/object/local fallback, conservative compatibility, overrides, telemetry and local correction.

## 7. Task Plan

- [x] **T1 — Policy red/green:** pure tests and implementation for capability selection, provider compatibility and explicit degradation.
- [x] **T2 — Internal seam:** JSON-ignore binding tests and additive request fields.
- [x] **T3 — Catalog/resolver:** conservative catalog metadata and override regression tests.
- [x] **T4 — Provider serialization red:** wire-shape tests for all five provider paths and conflict precedence.
- [x] **T5 — Provider serialization green:** integrate negotiation after overlays and implement serializers.
- [x] **T6 — Executor integration:** attach fields, honest metadata, correction preservation and leak tests.
- [x] **T7 — Docs/regression:** bilingual docs, focused and broader regressions, SPEC checklist update.
- [x] **T8 — Validation/PR/bookkeeping:** Release build, guards, review, green PR merge, post-merge validation, separate archive PR.

## 8. Organization Guardrails

- Never commit directly to `main`; use this branch and PR.
- Do not modify `.github/workflows/` in this slice.
- Do not commit secrets, `.env`, SQLite databases, or credentials.
- Production changes require tests; use TDD red→green.
- Public APIs require XML documentation.
- User/operator docs in `docs/` must exist in pt-BR and en-US; test names/comments in pt-BR; code/commits in English.
- Do not copy schemas, prompts, provider payloads, API keys, credential-bearing URLs, file contents or user output into telemetry/metadata.
- This SPEC is implementation source of truth; deviations require updating the SPEC before or with the code.

## 9. Definition of Done

- [x] RF-001–RF-007 implemented or deliberate deviations documented here before implementation.
- [x] Focused pure/provider/executor tests green.
- [x] Existing structured-output, reasoning stream, provider, variant and run regression tests green.
- [x] `dotnet build OpenWebUI.slnx -c Release --no-incremental` clean.
- [x] Drift guards (`check-spec-status.py`, docs parity, client guards when applicable) green.
- [x] PR created with template and validated by CI/Qodana/review.
- [x] PR merged only when green.
- [x] Post-merge `main` validated green.
- [x] SPEC moved to `docs/specs/`, marked `Done`, and bookkeeping merged in a separate PR.

## Delivered

Implemented in PR [#1101](https://github.com/afonsoft/OpenWebUiCode/pull/1101), squash-merged as `e06491a9e6889b8b6ac46a8fc87dd1f427ba3ece` (`feat: negotiate provider structured outputs`). The final implementation head was `b1187dba46a233c3bdb55ec568b1e43e9ca4c19e` after the pre-merge Qodana cleanup commit.

Local validation before PR: Release `--no-incremental` build clean with 0 warnings/0 errors; focused structured-output/reasoning/profile regression 82/82 green; provider namespace regression 90/90 green; SPEC/docs/i18n/client guards green. The final Qodana cleanup commit was revalidated with a clean build and 82/82 focused tests. The full suite/coverage was intentionally left to CI.

The first PR validation reported 11 new Qodana problems across the negotiation policy, XML documentation and tests; they were fixed before merge in `b1187dba`. Final PR validation completed green with 26 checks passing, 0 failing and 2 skipped, including `Tests + Coverage Gate (NUnit)`, Qodana, CodeQL, SonarQube, secret scan, client validation, Docker build, visual smoke, axe-core and real-provider chat E2E. Devin Review completed with no new findings.

Authoritative post-merge validation of integrated `main` commit `e06491a9e6889b8b6ac46a8fc87dd1f427ba3ece` completed with 26 checks passing, 0 failing and only the expected `PR test policy` skipped, including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, `Coverage Baseline Ratchet`, Qodana, CodeQL, Trivy, SonarQube, secret scan, client validation, visual smoke, axe-core and real-provider chat E2E. Independent Devin Review/child review remained unavailable because prior attempts in this organization returned HTTP 402 trial/quota exhaustion; this is recorded as an availability limitation, not as a review pass.

## Open Questions / Pending Ambiguity

- Typed routing/fallback policy remains the final later blueprint slice for issue #15.
- Provider-specific prompt suppression remains a later optimization; this slice intentionally keeps the uniform schema prompt in all modes.

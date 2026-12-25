# SPEC-20261225-prompt-manifest-telemetry

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `prompt-manifest-telemetry` |
| Type | `Feature / Infra` |
| Stack | `.NET 10 / ASP.NET Core / NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798183490-prompt-manifest-telemetry-clean` |
| Ticket | TBD — blueprint `docs/sdd/specs/spec-05-phased-delivery-plan.md` issue #12 |
| Status | `Done` |

## 1. User Story

**As an** OpenWebUiCode agent-platform maintainer
**I want** a durable, content-safe prompt manifest and provider-reported cache telemetry for each run
**So that** prompt growth, static/dynamic cache stability, allocation pressure, and cache hit/write behavior can be measured before enabling budget enforcement or context-window coordination.

**Problem context:**

The previous slice added contributor budget metadata and a deterministic shadow `PromptBudgeter`, but its result is only ephemeral debug logging. Provider parsing already preserves cache token fields (`CachedTokens`/`CacheWriteTokens`) when Anthropic/Gemini/reporting providers send them, yet the run event stream does not expose whether cache was read or written. Blueprint `spec-02` RF-004 requires a per-run prompt manifest; phased plan item #12 scopes the next implementation step as prompt manifests plus cache telemetry.

This slice deliberately uses durable run events rather than a public artifact/UI so the measurement contract can land without changing user-facing behavior.

## 2. Scope

**In scope:**

- Internal prompt-composition diagnostics captured by `ChatPipeline.EnrichRequestAsync` without changing the provider-bound request.
- Per-section manifest entries derived from the shadow allocation: contributor id, cache tier, trust, priority, original and shadow-allocated characters, deterministic estimated tokens, content hash, allocation decision, allocation reason, and truncation reason when applicable.
- Aggregate composed-system fingerprint: stable-prefix characters/hash, dynamic-suffix characters/hash, total composed-system characters, deterministic estimated tokens, and token-estimator label. Runtime-only context notes or resume reconstruction applied after the enrichment seam are outside this slice.
- Durable additive `prompt_manifest` run event emitted after enrichment for runs that reach prompt composition, including multiple composition attempts when a run is retried through model fallback.
- Durable additive per-step `prompt_cache_telemetry` run event with provider-reported `cacheReadInputTokens`/`cacheCreationInputTokens` when present and explicit `unknown` outcome when absent.
- Tests proving manifest determinism, hash-only/no-content safety, unknown cache telemetry, exact reported cache values, and non-enforcement of the composed prompt.
- Bilingual documentation of the internal event contract and its measurement-only scope.

**Out of scope:**

- Enforcing allocation decisions or changing prompt content/order/cache breakpoint behavior.
- Tokenizer-accurate provider-specific token counting; this slice uses the repository's existing deterministic chars/4 ceiling estimator and labels it as an estimate.
- Context-window coordination, compaction threshold changes, tool-schema/history/media/output-reserve budget coordination, model fallback recompute, or `extend_context` behavior.
- Public artifacts, artifact endpoints, UI diagnostics, OpenTelemetry, migrations, workflows, dependencies, environment variables, sandbox/outposts/remote execution.
- Copying prompt content, user text, file content, command text, arguments, secrets, URLs, provider payloads, or binary media into manifests/events/logs.
- Fabricating zero cache usage when the provider omits cache fields.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgetContracts.cs` — additive composition diagnostics contract.
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs` — shadow-allocation capture, system fingerprinting, diagnostics sink.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — `prompt_manifest` and per-step cache telemetry event emission.
- `src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs` — additive event type names only.
- `tests/OpenWebUI.Api.Tests/` — focused contract/pipeline/run-event regression coverage.
- `docs/en/AGENT-FEATURES.md` and `docs/pt/RECURSOS-AGENTE.md` — bilingual operator docs.

**Files to read before implementing:**

- `docs/specs/SPEC-20261225-prompt-budgeter-shadow.md` when archived, otherwise `.specs/SPEC-20261225-prompt-budgeter-shadow.md`
- `docs/sdd/specs/spec-02-prompt-and-context-engine.md` RF-004
- `docs/sdd/specs/spec-04-llm-gateway-and-protocols.md` RF-006
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgetContracts.cs`
- `src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgeter.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs`
- `tests/OpenWebUI.Api.Tests/AgentPromptCacheTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261225-prompt-manifest-telemetry.md
src/OpenWebUI.Infrastructure/SystemPrompt/PromptBudgetContracts.cs
src/OpenWebUI.Api/Completions/ChatPipeline.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
src/OpenWebUI.Api/Runs/PromptRunTelemetryPayloads.cs
src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs
tests/OpenWebUI.Api.Tests/AgentPromptCacheTests.cs
tests/OpenWebUI.Api.Tests/PromptManifestTelemetryTests.cs
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

## 4. Requirements

### RF-001: Content-safe composition diagnostics

- **Description:** Expose an internal diagnostics snapshot for the enriched prompt without changing runtime behavior.
- **Rules:**
  - The existing `EnrichRequestAsync` return shape and all existing callers remain source-compatible.
  - Diagnostics include the fixed shadow budget, nullable typed budget status, original/allocated characters when allocation succeeds, allocation sections, system fingerprint counters/hashes, total characters, deterministic estimated tokens, and estimator label.
  - Missing/failed allocation is represented as unknown/unavailable, never as a fabricated successful allocation.
  - Diagnostics never include section content, prompt text, user text, file content, commands, arguments, URLs, secrets, provider payloads, or binary media.
- **Input → Output:** enriched request + shadow allocation + final system-message layout → safe diagnostics snapshot.

### RF-002: Stable/dynamic system fingerprint

- **Description:** Measure the cache-relevant system-prefix boundary deterministically.
- **Rules:**
  - When static sections exist, the first final system block is the stable prefix; remaining system blocks form the dynamic suffix fingerprint.
  - Without static sections, all final system blocks are dynamic.
  - Hashes are lowercase SHA-256 hex over the exact joined block text, but the text itself is never stored in diagnostics/events.
  - Character counts and hashes are deterministic for identical final system messages.
- **Input → Output:** final enriched system messages + static-boundary fact → stable/dynamic fingerprint.

### RF-003: Durable prompt manifest event

- **Description:** Emit one additive durable `prompt_manifest` event for each prompt composition performed by a chat run.
- **Rules:**
  - Event payload has `version=1`, aggregate budget/system data, and a `sections` array.
  - Per-section fields use stable machine names: `contributorId`, `cacheTier`, `trust`, `priority`, `chars`, `allocatedChars`, `estimatedTokens`, `hash`, `allocationDecision`, `allocationReason`, `truncationReason`.
  - `estimatedTokens` uses `ContextTokens.Estimate` (chars/4 ceiling) and the aggregate labels the estimator explicitly.
  - Enumeration values are lowercase stable machine spellings.
  - Event emission is best-effort like other run events and never changes the provider request or fails the run.
- **Input → Output:** composition diagnostics + run id → durable `prompt_manifest` event.

### RF-004: Provider cache telemetry event

- **Description:** Emit additive per-step telemetry for provider cache outcomes.
- **Rules:**
  - Each completed provider step emits `prompt_cache_telemetry` with round/step number, outcome, `cacheReadInputTokens`, and `cacheCreationInputTokens`.
  - When either cache field is reported, the reported integer is copied exactly and outcome is `reported`.
  - When usage or cache fields are absent, cache token fields are null/absent and outcome is `unknown`; zero is never fabricated.
  - No provider payload, prompt, response text, URLs, headers, or secrets are included.
- **Input → Output:** provider completion usage → durable per-step cache telemetry event.

### RF-005: Documentation

- **Description:** Document the measurement-only contract in English and pt-BR.
- **Rules:**
  - State that manifests are durable run events, not public artifacts/UI in this slice.
  - Document chars/4 as an estimate, not provider-accurate tokenization.
  - Document unknown-vs-reported cache outcome semantics.
  - Do not claim context-window coordination, enforcement, artifact UI, exact token counts, or media/history/tool budget coordination.

## 5. API Contract (if applicable)

No public API is added. Two durable internal run-event types are additive:

- `prompt_manifest`
- `prompt_cache_telemetry`

The payload contract is internal/versioned (`version=1` for the manifest) and must remain free of content and secrets.

## 6. Acceptance Criteria

- [x] **Given** identical contributors and request **when** enrichment runs repeatedly with diagnostics enabled **then** section hashes, ordering, fingerprints, counts, and estimates are identical and the enriched messages remain unchanged.
- [x] **Given** static and dynamic contributors **when** diagnostics are captured **then** the stable-prefix hash/chars and dynamic-suffix hash/chars match the exact final system blocks without exposing their text.
- [x] **Given** sensitive sentinel text in a contributor **when** diagnostics or manifest payloads are serialized **then** the sentinel is absent.
- [x] **Given** a provider step without usage/cache fields **when** step telemetry is built/emitted **then** outcome is `unknown` and cache token counts are not zero.
- [x] **Given** provider-reported cache read/write values **when** step telemetry is built/emitted **then** those exact integers appear under `cacheReadInputTokens`/`cacheCreationInputTokens` with outcome `reported`.
- [x] **Given** an over-budget shadow allocation **when** a run composes its prompt **then** manifest emission does not omit, truncate, reorder, or rewrite any provider-bound prompt content.
- [x] **Given** allocation metadata invalid for the shadow allocator **when** diagnostics are captured **then** the prompt still composes and budget status is unknown/unavailable rather than a fabricated success.
- [x] **Given** documentation in `docs/en` and `docs/pt` **when** docs guards run **then** bilingual parity and SPEC bookkeeping checks pass.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| No system blocks | contributor list empty in a bare/headless request handled outside fallback | null hashes and zero system chars |
| Static sections absent | only dynamic/request system content | stable hash null; all system content counted dynamic |
| Multiple composition attempts | model fallback re-enriches | one additive manifest event per composition attempt |
| Provider omits usage | step completion usage null | cache outcome `unknown`, no zero values |
| Provider reports only one cache direction | read or write present | outcome `reported`, missing direction remains null |
| Sensitive content in any section | sentinel string | only hash/count metadata serialized |

## 7. Task Plan (agent execution)

- [x] **T1 — Red contract tests:** add failing tests for diagnostics shape, fingerprint determinism, no-content serialization, and cache payload unknown/reported mapping.
- [x] **T2 — Diagnostics pipeline:** implement content-safe diagnostics capture and fingerprinting without behavior change.
- [x] **T3 — Run events:** add `prompt_manifest` and per-step `prompt_cache_telemetry` emission.
- [x] **T4 — Integration/regression coverage:** cover exact reported cache values, unknown outcomes, invalid allocation metadata, and non-enforcement.
- [x] **T5 — Docs/validation/PR:** update bilingual docs; run focused tests, regression tests, Release build, guards, QA/review; open PR and merge only when green; validate post-merge main before archival.

**7.1 Validation strategy by type/stack**

- .NET unit tests for diagnostics/fingerprint/cache payload shape.
- Pipeline regression tests for unchanged static/dynamic ordering and shadow non-enforcement.
- Existing run-loop integration suites for durable event wiring.
- `dotnet build OpenWebUI.slnx -c Release --no-incremental` clean.
- `python3 tools/check-spec-status.py`, `check-docs-parity.py`, client drift guards when applicable, and `git diff --check` green.
- Coverage/critical gates left to CI when the full suite is impractical locally; post-merge main must be validated before archival.

## 8. Organization Guardrails (mandatory when provided)

- **Branches:** never commit directly to `main`; use the implementation branch in section 0 and a PR.
- **Workflows:** do not modify `.github/workflows/`.
- **Security:** do not log/persist prompt content, user text, secrets, tokens, file contents, command arguments, URLs, provider payloads, or binary media in diagnostics/events.
- **Scope:** do not implement enforcement, context-window coordination, provider capabilities, artifact UI, migrations, or remote execution in this slice.
- **Architecture:** additive internal diagnostics/events only; Application/Domain dependency directions remain unchanged.
- **Tests:** implement red→green where practical; every acceptance criterion maps to a test or documented validation.

## 9. Definition of Done

- [x] All requirements (section 4) implemented.
- [x] All acceptance criteria (section 6) covered by passing tests or equivalent validation evidence.
- [x] Edge cases handled.
- [x] Build, focused tests, regression tests, and applicable guards pass locally.
- [x] Guardrails in section 8 respected.
- [x] Logs/events/metadata contain no prompt content, PII, tokens, secrets, file contents, URLs, command arguments, provider payloads, or binary media.
- [x] PR merged only when green; post-merge main validated before archival.

## Delivered

Implemented in PR [#1091](https://github.com/afonsoft/OpenWebUiCode/pull/1091), squash-merged as `5803f93c` (`feat: add prompt manifest cache telemetry`). The final implementation head was `119b03cc`: clean-base implementation commit `631c0b24` plus the pre-merge Qodana cleanup commit `119b03cc`.

Local validation on the final head: Release `--no-incremental` build clean with 0 warnings/0 errors; focused/regression NUnit validation 157/157 green; SPEC/docs/diff guards green. The full suite/coverage was intentionally left to CI.

The first PR attempt ([#1090](https://github.com/afonsoft/OpenWebUiCode/pull/1090)) was closed unmerged because gitleaks scans repository refs/history and kept finding a false-positive test literal in the original branch history. The same validated tree was reapplied as a clean-history branch in PR #1091, and the superseded remote branch was deleted. PR #1091 initially found 7 new Qodana warnings (`CancellationToken.None` style and redundant qualifiers), fixed before merge in `119b03cc`.

Final PR validation completed with 26 checks passing, 0 failing, and 2 skipped (`Trivy Container Scan`, `Coverage Baseline Ratchet` in the PR context), including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, Qodana, CodeQL, SonarQube, secret scan, client validation, Docker build, visual smoke, axe-core and real-provider chat E2E.

Authoritative post-merge validation of integrated `main` commit `5803f93c` completed with 26 checks passing, 0 failing, and only the expected `PR test policy` skipped, including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, `Coverage Baseline Ratchet`, Qodana, CodeQL, Trivy, SonarQube, secret scan, client validation, visual smoke, axe-core and real-provider chat E2E. Independent Devin Review/child review remained unavailable because prior attempts in this organization returned HTTP 402 trial/quota exhaustion; this is recorded as an availability limitation, not as a review pass.

## Open Questions / Pending Ambiguity

- Public artifact/UI inspection is deferred until the event contract proves useful and stable.
- Exact provider tokenization remains deferred; the manifest explicitly labels the deterministic chars/4 estimate.
- Tool-schema/history/media/output-reserve aggregate estimation belongs to the future context-window coordinator slice.

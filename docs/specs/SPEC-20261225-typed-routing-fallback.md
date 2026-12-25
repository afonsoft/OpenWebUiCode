# SPEC-20261225-typed-routing-fallback

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `typed-routing-fallback` |
| Type | `Feature / Infra` |
| Stack | `.NET 10 / ASP.NET Core / NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798228712-typed-routing-fallback` |
| Ticket | blueprint `docs/sdd/specs/spec-05-phased-delivery-plan.md` issue #15 (final slice); `spec-04` RF-005 |
| Status | `Done` |

## 1. User Story

**As an** OpenWebUiCode operator using `fusion:`, `chain:` and `adaptive:` model references across unstable providers
**I want** routing and fallback decisions to be explicit typed policy decisions instead of implicit exception/type branches
**So that** retryable provider failures advance only when safe, permanent auth/request/permission failures do not burn every fallback candidate, timeout/retry budgets reset per candidate, cost and quality constraints remain explicit, and every transition leaves machine-readable structural evidence.

**Problem context:** blueprint `spec-04` RF-005 requires a typed routing/fallback policy with ordered candidates, sticky/probe behavior, per-candidate timeout/retry limits, explicit retryable/non-retryable classes, cost ceiling and quality floor metadata, child-model inheritance rules, recomputation of prompt/context and provider serialization for the new model, and backward-compatible `fusion:`/`chain:`/`adaptive:` syntax. The current executor implements useful fallback behavior, but the decision is spread across ad-hoc branches. In particular `IsProviderFailure` accepts every `ProviderHttpException`, so permanent 4xx failures can incorrectly consume all fallback positions, and routing evidence exists mainly as human-oriented phase labels rather than a typed structural decision event.

## 2. Scope

**In scope:**

- A pure/internal typed routing plan and decision policy for `fusion:`, `chain:`, `adaptive:` and single-model refs, preserving current syntax and user-visible ordering semantics.
- Typed failure classification for provider/runtime exceptions with explicit retryable, fallback-eligible and terminal classes.
- Executor integration so chain/fusion/adaptive fallback decisions and combo candidate retry decisions consume the same policy instead of broad exception-type checks.
- Explicit per-candidate timeout/retry metadata derived from the existing provider timeout and retry configuration. Every candidate still receives a fresh provider retry/timeout budget; this slice does not add per-model custom timeout configuration.
- Explicit cost-ceiling and quality-floor metadata: cost ceiling names the existing budget-tier gate (`budget_tier_gate`) and quality floor names the declared candidate order (`declared_order`). No provider quality score or exact price is invented.
- Machine-readable additive `routing_decision` telemetry for candidate start/advance/exhaustion/permanent failure, with structural metadata only.
- Regression proof that fallback re-enters per-attempt context preparation/provider serialization with the active candidate model, so context-window planning, reasoning and structured-output negotiation are recomputed rather than reused from the failed candidate.
- Bilingual operator documentation.

**Out of scope:**

- New public routing syntax, UI model-selector changes, migrations, workflows, dependencies or environment variables.
- Exact provider pricing, quality benchmarking/scoring, live probing, latency-based reordering, sandbox/outposts/remote execution.
- Changing adaptive sticky/probe constants or fusion inheritance order.
- Cross-run global adaptive reputation; state remains per chat.
- Fallback after tool side effects; the existing side-effect-free gate remains mandatory.
- Server-resolved combo strategy redesign. This slice only makes combo candidate failure classification consistent with the typed policy.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/Services/ModelRoutingPolicy.cs` — new pure/internal typed routing plan, failure taxonomy and fallback decision policy.
- `src/OpenWebUI.Infrastructure/Services/ProviderRetryPolicy.cs` — align same-candidate retry classification with the typed retryable classes, including HTTP 425 where appropriate.
- `src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs` — additive `routing_decision` durable event type.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — consume typed routing decisions; emit structural telemetry; preserve context/provider re-entry per attempt.
- `src/OpenWebUI.Infrastructure/Services/AutomationService.cs` — align direct prompt automation combo failover with the same typed candidate failure classification.
- `tests/OpenWebUI.Api.Tests/` — pure policy tests plus fusion/chain/adaptive/executor regressions.
- `docs/en/AGENT-FEATURES.md`, `docs/pt/RECURSOS-AGENTE.md` — bilingual routing policy documentation.

**Files to read before implementing:**

- `docs/sdd/specs/spec-04-llm-gateway-and-protocols.md` RF-005
- `docs/specs/SPEC-20261110-fusion-fallback-chain.md`
- `docs/specs/SPEC-20261110-adaptive-model-pool.md`
- `src/OpenWebUI.Application/Contracts/FusionModelRef.cs`
- `src/OpenWebUI.Application/Contracts/AdaptiveModelRef.cs`
- `src/OpenWebUI.Infrastructure/Services/ProviderRetryPolicy.cs`
- `src/OpenWebUI.Infrastructure/Services/ProviderHttpException.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `tests/OpenWebUI.Api.Tests/RunCoverageTests.cs`

## 4. Requirements

### RF-001: Typed routing plan

- **Description:** Parse existing model refs into an explicit typed routing plan.
- **Rules:**
  - `fusion:{L1,L2}>{S1,S2}` produces ordered candidates `L1,L2,S1,S2`, role metadata for leader/sidekick and explicit child inheritance `sidekicks_then_leaders_chain`.
  - `chain:{m1,m2,…}` produces ordered candidates with no orchestration and no cross-run memory.
  - `adaptive:{m1,…,m4}` produces ordered candidates plus sticky/probe policy metadata; the existing per-chat state remains authoritative.
  - A plain model produces a one-candidate plan and cannot fallback.
  - Existing malformed-ref behavior is unchanged: invalid composite refs are treated as before by the executor/providers rather than silently reinterpreted.
  - Every candidate carries a quality ordinal equal to its declared position. This is preference metadata only; no quality score is fabricated.
  - The plan carries structural cost/quality policy names (`budget_tier_gate`, `declared_order`) and the existing per-candidate provider timeout/retry limits.
- **Input → Output:** model ref + provider timeout/retry configuration → typed plan.

### RF-002: Failure taxonomy

- **Description:** Classify provider/runtime failures into stable structural classes.
- **Rules:**
  - Retryable/fallback-eligible classes include network timeout/reset, HTTP 408, HTTP 409, HTTP 425, HTTP 429, selected HTTP 5xx, provider overload and stream interruption before meaningful output.
  - Context overflow remains fallback-eligible to a different candidate because a different model/profile may have a larger effective window, but it is not retried against the same candidate by the ordinary retry loop.
  - Terminal classes include authentication, authorization/model permission, invalid schema/request, model unavailable because of permission/catalog policy, malformed provider response after parser correction fails, cancellation and unknown application errors.
  - HTTP 401/403/400/404/422 are terminal for fallback in this slice; they must not consume every candidate merely because the ref has fallbacks.
  - Classification may inspect status/type/safe structural flags. Error body snippets may be used only internally for existing context-overflow/overload detection and are never copied into routing telemetry.
- **Input → Output:** exception + whether meaningful output/side effects occurred → class + retryability/fallback eligibility.

### RF-003: Executor decision integration

- **Description:** `ChatRunExecutor` uses typed routing decisions instead of broad exception-type fallback branches.
- **Rules:**
  - Fusion/chain/adaptive advance only when the typed failure class is fallback-eligible, a next candidate exists, no tool side effects have executed and cancellation did not occur.
  - Partial assistant content may still be carried forward exactly as today; tool side effects remain a hard blocker.
  - Combo candidate retry uses the same taxonomy, so permanent provider HTTP failures do not consume all combo candidates.
  - Same-candidate retry behavior remains owned by `ProviderRetryPolicy`; routing fallback happens only after that per-candidate budget is exhausted.
  - Existing malformed composite refs, catalog validation, budget-tier checks and cancellation semantics remain unchanged.
- **Input → Output:** typed plan + failure classification + side-effect state → start/retry/advance/fail decision.

### RF-004: Per-candidate recomputation

- **Description:** A fallback candidate is a fresh execution attempt, not a continuation with stale provider metadata.
- **Rules:**
  - The active candidate model is written into the request before `PrepareRunContextAsync` and before provider serialization for that attempt.
  - Context-window planning/compaction measurement uses the active candidate model.
  - Reasoning normalization and structured-output negotiation/serialization are resolved for the active candidate profile.
  - Fusion child inheritance remains explicitly `chain:{sidekicks…,leaders…}` and adaptive child inheritance remains the full adaptive ref behavior already documented.
- **Input → Output:** advanced candidate → fresh context/provider execution profile for that candidate.

### RF-005: Routing telemetry

- **Description:** Emit machine-readable structural evidence for routing decisions.
- **Rules:**
  - Add durable `routing_decision` events and additive SSE equivalents for candidate start, fallback advance, exhaustion and permanent non-retryable rejection.
  - Payload metadata is limited to structural fields such as kind, action, ordinal/count, active/next candidate id, failure class, retryable, side-effect-free state, cost policy, quality policy and timeout/retry limits.
  - Never include provider response bodies, exception messages, prompts, content, tool arguments, commands, URLs, credentials or schema content.
  - Existing human-readable stream phases remain unchanged; typed telemetry is additive.
- **Input → Output:** typed routing decision → safe structural telemetry.

### RF-006: Documentation

- **Description:** bilingual docs explain typed routing decisions, retryable/permanent classes, candidate budgets, cost/quality metadata, recomputation and telemetry.

## 5. API Contract

No public HTTP endpoint or request schema changes. Existing model refs remain valid:

```text
fusion:{L1,L2}>{S1,S2}
chain:{m1,m2,…}
adaptive:{m1,…,m4}
```

Additive run event shape:

```json
{
  "type": "routing_decision",
  "runId": "run-id",
  "kind": "chain",
  "action": "advance_candidate",
  "candidate": "gpt-a",
  "nextCandidate": "gpt-b",
  "position": 0,
  "nextPosition": 1,
  "candidateCount": 2,
  "failureClass": "http_429",
  "retryable": true,
  "sideEffectFree": true,
  "costPolicy": "budget_tier_gate",
  "qualityPolicy": "declared_order",
  "maxAttemptsPerCandidate": 6,
  "maxConsecutiveTimeoutsPerCandidate": 3,
  "requestTimeoutSeconds": 100,
  "streamIdleTimeoutSeconds": 45
}
```

Exact `failureClass` values are lowercase snake_case structural tokens. Candidate model ids are allowed because they are already structural routing identifiers; content and provider error details are forbidden.

## 6. Acceptance Criteria

- [x] **Given** `chain:a,b` **when** the plan is parsed **then** candidates are ordered `a,b`, kind is `chain`, quality ordinals are declared positions and child inheritance is `none`.
- [x] **Given** `fusion:L1,L2>S1,S2` **when** the plan is parsed **then** candidates are `L1,L2,S1,S2` and child inheritance is `sidekicks_then_leaders_chain`.
- [x] **Given** `adaptive:a,b` **when** the plan is parsed **then** sticky/probe metadata is present and existing per-chat state semantics are unchanged.
- [x] **Given** HTTP 408/409/425/429 or a selected 5xx **when** classified **then** the failure is retryable/fallback-eligible.
- [x] **Given** HTTP 400/401/403/404/422 **when** a chain candidate fails **then** the routing decision is terminal and later candidates are not consumed.
- [x] **Given** network timeout/reset or stream interruption before meaningful output **when** no tool side effects occurred **then** fallback may advance.
- [x] **Given** context overflow **when** the same-candidate retry policy runs **then** it does not retry that candidate normally, but chain fallback may advance to another candidate.
- [x] **Given** any fallback-eligible failure after a tool result exists **when** routing decides **then** it does not advance.
- [x] **Given** cancellation **when** routing decides **then** no fallback occurs.
- [x] **Given** combo candidates and a permanent provider HTTP failure **when** the combo path fails **then** it does not burn remaining candidates as if the failure were transient.
- [x] **Given** a chain/fusion/adaptive fallback **when** the next attempt runs **then** the active candidate id is visible in the provider request and context/provider metadata are recomputed for it.
- [x] **Given** routing telemetry **when** inspected **then** `routing_decision` events are structural, include class/action/policy/budget metadata and contain no exception message, provider body, prompt, content, tool arguments or secrets.
- [x] **Given** existing fusion/chain/adaptive happy paths **when** regression tests run **then** ordering, partial-content carry-forward, sticky/probe behavior and child inheritance remain unchanged.
- [x] **Given** docs in English and Portuguese **when** read **then** they describe the typed policy and operator-visible telemetry.

## 7. Task Plan

- [x] **T1 — Policy red/green:** pure tests and implementation for typed plans, candidate metadata, sticky/probe descriptors and failure taxonomy.
- [x] **T2 — Retry alignment:** align same-candidate retry classification (including HTTP 425) while preserving existing backoff/caps.
- [x] **T3 — Executor integration red:** regression tests proving permanent 4xx does not consume fallback candidates and typed events are expected.
- [x] **T4 — Executor integration green:** consume typed decisions in chain/fusion/adaptive/combo paths; preserve side-effect/cancellation gates and inheritance.
- [x] **T5 — Recompute regression:** prove active candidate reaches provider payload/context preparation and reasoning/structured-output resolution after fallback.
- [x] **T6 — Telemetry/docs/regression:** structural leak tests, bilingual docs, focused and broader regressions, SPEC checklist update.
- [x] **T7 — Validation/PR/bookkeeping:** Release build, guards, review, green PR merge, post-merge validation, separate archive PR.

## 8. Organization Guardrails

- Never commit directly to `main`; use this branch and PR.
- Do not modify `.github/workflows/` in this slice.
- Do not commit secrets, `.env`, SQLite databases, or credentials.
- Production changes require tests; use TDD red→green.
- Public APIs require XML documentation.
- User/operator docs in `docs/` must exist in pt-BR and en-US; test names/comments in pt-BR; code/commits in English.
- Do not copy provider response bodies, exception messages, prompts, provider payloads, API keys, credential-bearing URLs, tool arguments, file contents or user output into telemetry/metadata.
- This SPEC is implementation source of truth; deviations require updating the SPEC before or with the code.

## 9. Definition of Done

- [x] RF-001–RF-006 implemented or deliberate deviations documented here before implementation.
- [x] Focused pure/executor tests green.
- [x] Existing fusion/chain/adaptive/provider/run regression tests green.
- [x] `dotnet build OpenWebUI.slnx -c Release --no-incremental` clean.
- [x] Drift guards (`check-spec-status.py`, docs parity, client guards when applicable) green.
- [x] PR created with template and validated by CI/Qodana/review.
- [x] PR merged only when green.
- [x] Post-merge `main` validated green.
- [x] SPEC moved to `docs/specs/`, marked `Done`, and bookkeeping merged in a separate PR.

## Delivered

Implemented in PR [#1103](https://github.com/afonsoft/OpenWebUiCode/pull/1103), squash-merged as `68e2f2a9910e7598b125ffc099b81555822b436c` (`feat: add typed routing fallback policy`). The final implementation head was `7ca87e699a109ce846385c9039f9bbbc12aac93a` after the pre-merge Qodana cleanup commit.

Local validation before PR: Release `--no-incremental` build clean with 0 warnings/0 errors; focused routing/provider/reasoning/structured-output/combo/automation regression 348/348 green; post-edit focused regression 2/2 green; SPEC/docs/i18n/client guards green. The full suite/coverage was intentionally left to CI.

The first PR validation reported 20 new Qodana problems across the new policy records, enum naming, test assertions and analyzer style; they were fixed before merge in `7ca87e69`. After that cleanup, the final local validation remained green with a clean Release build and 348/348 focused regression tests. Final PR validation completed green with 26 checks passing, 0 failing and 2 skipped, including `Tests + Coverage Gate (NUnit)`, Qodana, CodeQL, SonarQube, secret scan, client validation, Docker build, visual smoke, axe-core and real-provider chat E2E. Devin Review completed with no new findings.

Authoritative post-merge validation of integrated `main` commit `68e2f2a9910e7598b125ffc099b81555822b436c` completed with 26 checks passing, 0 failing and only the expected `PR test policy` skipped, including `Tests + Coverage Gate (NUnit)`, `Gate / CI`, `Coverage Baseline Ratchet`, Qodana, CodeQL, Trivy, SonarQube, secret scan, client validation, visual smoke, axe-core and real-provider chat E2E. Independent Devin Review/child review remained unavailable because prior attempts in this organization returned HTTP 402 trial/quota exhaustion; this is recorded as an availability limitation, not as a review pass.

## Open Questions / Pending Ambiguity

- No remaining implementation question is open for this slice. Single-model refs are represented by the typed plan, but emit no routing transition telemetry because there is no fallback decision to record.

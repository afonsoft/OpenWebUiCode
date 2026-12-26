# SPEC-20261226-media-aware-prompt-reserve

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `media-aware-prompt-reserve` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798265066-media-aware-prompt-reserve` |
| Ticket | `roadmap phase 2 item #11 / spec-02 RF-009` |
| Status | `Done` |

## 1. User Story

**As a** workspace operator running multimodal/file-enabled agents with finite context windows
**I want** prompt-budget media pressure to reflect deterministic attachment size estimates instead of only a fixed presence-based reserve
**So that** large attachments protect enough context window for history/compaction, small attachments keep the existing conservative floor, and telemetry remains numeric and content-free.

**Problem context:**

`ChatPipeline` currently subtracts `prompt_budget:media_reserve_tokens` (default 4096) whenever any file/image attachment exists, regardless of whether the attachment is tiny or very large. `ContextCompactionService` already has a deterministic media-byte estimator used for window pressure, but that estimate is not shared with prompt-budget enforcement. Large attachments can therefore consume far more window than the fixed reserve accounts for, while binary payloads and file contents must still never appear in manifests or logs.

## 2. Scope

**In scope:**

- Share the existing deterministic attachment/media token estimation logic so prompt-budget resolution and compaction pressure use the same byte→token conversion.
- Project request-level `FileIds` onto the last user message solely for estimation, matching the ownership rule used by attachment injection; estimation never mutates the prompt or emits the synthetic projection.
- Use attachment-aware media pressure in `ResolvePromptBudgetCharsAsync`: no attachments → zero; attachments → `max(configured media reserve floor, deterministic measured media tokens)`.
- Preserve the existing `prompt_budget:media_reserve_tokens` default/clamp as a conservative floor, not as a cap.
- Regression coverage for no attachments, small attachments/floor, large file metadata, request-level `FileIds`, inline images, missing file metadata fallback, deterministic repeated input, numeric/content-free diagnostics and bilingual docs.

**Out of scope:**

- Provider-exact image token pricing, OCR, document parsing, or tokenizer implementation.
- Reordering media injection before system-prompt composition or changing provider wire format.
- Changing text/file extraction caps already enforced by `AttachmentContentService`.
- Compaction trigger redesign, migrations, workflows, dependencies, environment variables or remote/sandbox execution.
- Copying attachment bytes, file text, filenames, URLs or binary payload into prompt manifests/logs.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):

The reusable numeric estimator belongs in Infrastructure because it already owns EF file metadata access in `src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs`. `src/OpenWebUI.Api/Completions/ChatPipeline.PromptBudget.cs` consumes that numeric estimate when resolving prompt budget input. `AttachmentContentService` remains responsible for injection/caps and is not reordered.

The implementation should extract the existing instance estimator into a static/shared seam on `ContextCompactionService` (or an equivalently small Infrastructure helper) and keep the existing instance method as a compatibility delegate. `ChatPipeline` passes only the request/history projection and `AppDbContext`; no content is logged or returned beyond token counts.

**Files to read before implementing:**

- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `docs/sdd/specs/spec-02-prompt-and-context-engine.md` (RF-009)
- `docs/specs/SPEC-20261225-prompt-budget-enforcement.md`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Api/Completions/ChatPipeline.PromptBudget.cs`
- `src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs`
- `src/OpenWebUI.Infrastructure/Services/AttachmentContentService.cs`
- `tests/OpenWebUI.Api.Tests/PromptBudgetEnforcementTests.cs`
- `tests/OpenWebUI.Api.Tests/ContextCompactionServiceTests.cs` (or current neighboring compaction tests)
- `docs/en/AGENT-FEATURES.md` · `docs/pt/RECURSOS-AGENTE.md`

**Files to create or modify:**

```text
.specs/SPEC-20261226-media-aware-prompt-reserve.md
src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs
src/OpenWebUI.Api/Completions/ChatPipeline.PromptBudget.cs
tests/OpenWebUI.Api.Tests/PromptBudgetEnforcementTests.cs
tests/OpenWebUI.Api.Tests/ContextWindowCompactionIntegrationTests.cs
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

## 4. Requirements

### RF-001: Shared deterministic media measurement

- **Description:** Attachment/media token estimation must be reusable without duplicating byte/accounting logic.
- **Rules:**
  - Inline image base64 payload contributes the existing decoded-byte estimate (`base64 length × 3/4`) before byte→token conversion.
  - Distinct `FileIds` resolve file sizes from `FileEntry.Size` in one EF query; missing file records keep the existing fallback based on the owning message content length.
  - Prompt-budget measurement scopes file metadata to the requesting user; unowned ids follow the same missing-record fallback as unknown ids and must not become cross-user existence/size oracles.
  - Byte→token conversion remains deterministic `ceil(bytes / 3)` and never copies content.
  - The existing compaction instance behavior remains compatible.

### RF-002: Request-level attachment projection

- **Description:** Budget estimation must see the same attachment ownership that injection will use.
- **Rules:**
  - `request.FileIds` are combined with the last user message's `FileIds` only in a temporary estimation projection.
  - If no user message exists, the request-level ids are represented by a synthetic empty user message used only for estimation.
  - The projection is never emitted, persisted or used to mutate prompt messages.
  - Duplicate ids are counted once.

### RF-003: Media-aware prompt-budget input

- **Description:** Prompt budget enforcement must account for measured attachment pressure without weakening the existing conservative floor.
- **Rules:**
  - No attachments in request/history → `MediaTokens = 0`.
  - Any attachment → `MediaTokens = max(clamped prompt_budget:media_reserve_tokens, measuredMediaTokens)`.
  - Config default `4096` and clamp `0..32768` remain unchanged; a configured value of zero disables the floor but not measured media pressure.
  - The value remains a deterministic estimate, recomputed for every enrichment attempt/model fallback.
  - Provider-exact media tokenization is not invented.

### RF-004: Observability and documentation

- **Description:** Operators must understand that media budget pressure is deterministic and content-free.
- **Rules:**
  - Diagnostics/manifests continue exposing numeric `MediaTokens` and no filenames, file text, binary payload, URLs or secrets.
  - Numeric pressure must not reveal whether a file id exists under another user's ownership.
  - English and Portuguese docs explain the floor-plus-measured-estimate behavior and its non-provider-exact boundary.

## 5. API Contract (if applicable)

Not applicable. No endpoint, migration, environment variable or provider wire contract changes.

## 6. Acceptance Criteria

- [x] **Given** no file or image attachments **when** prompt budget resolves **then** media pressure is zero and no file metadata query is required.
- [x] **Given** a small attachment whose measured estimate is below the default **when** prompt budget resolves **then** media pressure remains the configured floor.
- [x] **Given** a large file attachment whose measured estimate exceeds the default **when** prompt budget resolves **then** media pressure uses the measured estimate.
- [x] **Given** request-level `FileIds` absent from message `FileIds` **when** prompt budget resolves **then** those files are counted once as owned by the last user message.
- [x] **Given** duplicate file ids across request and message **when** measurement runs **then** file size is counted once.
- [x] **Given** an inline base64 image **when** measurement runs **then** it contributes the deterministic decoded-byte estimate without copying payload.
- [x] **Given** a missing file record **when** measurement runs **then** the existing content-length fallback applies.
- [x] **Given** repeated identical inputs **when** budget resolution runs twice **then** media pressure and prompt composition decisions are deterministic.
- [x] **Given** serialized prompt diagnostics **when** attachments are present **then** no filename, file text, binary payload, URL or secret appears.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Configured media reserve is zero | small attachment | measured estimate still applies |
| Missing file metadata | unknown id | fallback estimate, no failure |
| No user message | request-level ids | synthetic estimation-only projection |
| Empty/orphaned attachment lists | no effective attachment | zero media pressure |
| Very large file size | near integer boundary | conversion saturates at `int.MaxValue` as existing logic does |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery:** confirm current fixed-reserve behavior and reusable compaction estimator semantics.
- [x] **T2 — Estimator tests red:** add failing coverage for measurement projection, large/small attachments, duplicates, missing metadata and inline images.
- [x] **T3 — Estimator sharing:** extract/reuse the deterministic estimator with minimal production changes.
- [x] **T4 — Budget integration:** wire floor-plus-measured media pressure into prompt-budget input and composition diagnostics.
- [x] **T5 — Documentation:** update pt-BR/en-US operator docs.
- [x] **T6 — Verification:** run focused tests, broad affected regression, Release build, docs/client/spec guards; fix regressions.
- [x] **T7 — Done + PR:** complete DoD, open the PR and merge only when green.

**7.1 Validation strategy by type/stack**

.NET: unit/integration tests through prompt enrichment and existing compaction estimator seams; broad prompt/compaction regression plus Release build. Drift guards: `check-spec-status.py`, `check-docs-parity.py`, `check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py` when applicable.

## 8. Organization Guardrails (mandatory)

- Never commit directly to `main`; use the implementation branch and PR flow.
- Do not modify `.github/workflows/` without explicit human review.
- Do not log or commit secrets, tokens, `.env`, SQLite databases, attachment bytes, file text or prompt bodies.
- Do not implement provider-exact image pricing, OCR/document parsing, provider wire changes or media injection reordering in this slice.
- EF access stays in Infrastructure; API composition consumes only numeric estimates.
- Logs/telemetry/manifests must remain content-free.

## 9. Definition of Done

- [x] All requirements (section 4) implemented.
- [x] All acceptance criteria (section 6) covered by passing tests or equivalent validation evidence.
- [x] Edge cases handled.
- [x] Release build and focused/broad tests pass locally; CI/coverage/Qodana are green before merge or post-merge fix-forward is opened.
- [x] Guardrails in section 8 respected.
- [x] Logs/telemetry contain no PII/tokens/secrets/prompt bodies/attachment bytes.
- [x] pt-BR and en-US documentation are updated consistently.

**Next action after DoD is complete:** delivered; see below.

## Delivered

- Implementation PR: [#1112](https://github.com/afonsoft/OpenWebUiCode/pull/1112), squash-merged as `b3eb75b37637a1e73b661b9400bc20bab2078496`.
- Final PR evidence before merge: 24 checks passing, 0 failing, 1 expected skip (`Trivy`); Qodana, coverage/NUnit, security, build, E2E and review gates green.
- Post-merge integrated `main` evidence at `b3eb75b37637a1e73b661b9400bc20bab2078496`: Build/OpenSSF/security/accessibility/code-quality/Chat E2E/dependency validation green; NUnit coverage gate completed successfully at `2026-12-26T08:25:29Z`; 0 failing checks observed.
- Independent child review remained unavailable because of org billing/quota; automated Devin Review findings were triaged and the ownership-isolation security finding was fixed before merge.

## Open Questions / Pending Ambiguity

- None.

# SPEC-20261224-transport-output-recovery

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `transport-output-recovery` |
| Type | `Feature / Refactor` |
| Stack | `.NET 10 / ASP.NET Core / NUnit / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798081007-transport-output-recovery` |
| Ticket | `spec-01-unified-tool-runtime` |
| Status | `Done` |

## 1. User Story

**As a** user or operator of OpenWebUiCode
**I want** large outputs from MCP, Python and HTTP tools to use the same bounded recovery-handle contract as builtin tools
**So that** the model receives a bounded result without silently losing the complete output and without bypassing user/chat authorization.

**Problem context:**
`spec-01-unified-tool-runtime` RF-002 requires truthful output budgets and recovery handles. The central `ToolOutputService` now writes large outputs under opaque owner-scoped `tool-output://` handles, but MCP, Python and generic HTTP tools still apply their own 4000-character cap before returning to `ToolExecutor`. The central service never sees the already discarded tail, so these transports cannot expose a recovery handle even when the output is large. This slice intentionally replaces those legacy pre-caps with central bounded output when an owner scope is available, while preserving the legacy cap as a defensive fallback when the central service or scope is absent.

## 2. Scope

**In scope:**

- Route MCP `tools/call` output text, MCP `read_resource` output text, Python tool output text and generic HTTP tool response bodies through the central `ToolOutputService` when both the service and execution owner scope are available.
- Remove the transport-level 4000-character pre-cap only on the central path; when central bounding is unavailable, preserve the legacy 4000-character truncation behavior as a conservative fallback.
- Merge central bounded metadata (`truncated`, `outputHandle`, `totalLines`, `totalBytes`) into existing additive structured results without dropping MCP `mcp` inventory or error taxonomy metadata.
- Preserve exact accounting: central truncation sets `OutputTruncated=true` and `OriginalOutputChars` to the full pre-bound character count; small outputs remain byte-for-byte unchanged.
- Preserve MCP structured-output normalization and error classification introduced by the preceding MCP slice.
- Focused tests for MCP, Python, HTTP, fallback compatibility, error propagation and runtime envelope leakage constraints.
- Update bilingual operational documentation.

**Out of scope:**

- Changing `builtinTools.outputMaxLines`, `builtinTools.outputMaxBytes`, retention, scrub behavior, handle format, ownership semantics or `file_read` authorization.
- Streaming large HTTP bodies directly to disk, changing HTTP client timeouts, redirects, SSRF guards or request behavior.
- Changing MCP protocol discovery/auth, `structuredContent` inventory caps, Python interpreter behavior, timeout semantics or error taxonomy.
- Canonical execution context, invocation id redesign, shell persistent-output recovery, sandbox/outposts/remote execution, ACP, UI changes, workflows/CI, migrations or new environment variables.
- Rewriting historical outputs/messages or recovering output that was already discarded before this slice.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs` — common post-transport bounding/fallback path for MCP, Python and HTTP outcomes.
- `src/OpenWebUI.Infrastructure/Services/McpClientService.cs` — return full normalized text and let the executor apply the output policy.
- `src/OpenWebUI.Infrastructure/Services/PythonToolExecutor.cs` — return full parsed output/error text and let the executor apply the output policy.
- `tests/OpenWebUI.Api.Tests/McpTests.cs`, `ToolErrorTaxonomyTests.cs`, tool-output tests and focused HTTP/Python executor tests.
- `docs/pt/ADE-HARNESS.md` and `docs/en/ADE-HARNESS.md`.

**Files to read before implementing:**

- `CLAUDE.md` and `.claude/rules/global-rules.md`
- `docs/specs/SPEC-20261224-output-handle-ownership.md` when archived, or its active `.specs` copy before bookkeeping completes
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolOutputService.cs`
- `src/OpenWebUI.Infrastructure/Services/McpClientService.cs`
- `src/OpenWebUI.Infrastructure/Services/McpToolResultNormalizer.cs`
- `src/OpenWebUI.Infrastructure/Services/PythonToolExecutor.cs`
- existing MCP/Python/output-accounting tests

**Files to create or modify:**

```text
.specs/SPEC-20261224-transport-output-recovery.md
src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs
src/OpenWebUI.Infrastructure/Services/McpClientService.cs
src/OpenWebUI.Infrastructure/Services/PythonToolExecutor.cs
tests/OpenWebUI.Api.Tests/<focused test files>
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001 — Central transport output policy

- **Description:** MCP, Python and generic HTTP tool outcomes must use the central output-bounding service whenever an execution owner scope and service are available.
- **Rules:** the full post-transport text is passed to `ToolOutputService.BoundAsync` before becoming model-visible; central spill artifacts use the existing opaque owner-scoped handle path; bounded metadata is merged into any existing structured result object without deleting transport-specific fields.
- **Input → Output:** full transport text + owner scope → bounded text + optional `tool-output://` handle + exact metadata.

### RF-002 — Conservative compatibility fallback

- **Description:** when central bounding cannot be applied because the executor lacks the service or owner scope, the legacy 4000-character output cap remains in force.
- **Rules:** fallback truncation must set `OutputTruncated=true` and exact `OriginalOutputChars`; it must not fabricate a handle; behavior for outputs at or below 4000 characters remains unchanged; this fallback is compatibility-only and production chat execution should use the central path.
- **Input → Output:** full transport text without central scope/service → legacy bounded text + exact truncation accounting.

### RF-003 — MCP structured output preservation

- **Description:** MCP normalized content and additive `mcp` inventory must survive central output bounding and error metadata merging.
- **Rules:** unknown/future content placeholders remain concise; `structuredContent` rules stay unchanged; central bounding must not copy text/base64/blob/resource URI/name/arguments/secrets into inventory or metadata; MCP error taxonomy remains unchanged.
- **Input → Output:** MCP result with `mcp` payload → same payload plus central bounded output metadata when truncated.

### RF-004 — Error and small-output regression compatibility

- **Description:** error classification, timeout behavior, upstream failures and outputs within budget must not change except for intentional large-output recovery.
- **Rules:** small outputs are byte-for-byte identical; error codes/retryability remain as currently classified; refused/missing/disabled server paths are not converted into success; no secret-bearing transport text is written before the existing scrub in `ToolOutputService`.
- **Input → Output:** transport success/error → existing semantic outcome with only large-output representation changed.

### RF-005 — Documentation

- **Description:** pt-BR/en-US operational docs must state that MCP, Python and HTTP tool outputs use central bounded output with owner-scoped recovery handles when available.
- **Rules:** document the legacy 4000-character fallback only as a compatibility path; do not document absolute host paths as a supported recovery contract.
- **Input → Output:** operator reading docs → accurate recovery/authorization behavior.

## 5. API Contract

Não há endpoint novo nem mudança REST/SSE. O contrato estruturado interno de `tool_result` pode ganhar os mesmos campos aditivos já usados por builtins quando uma saída de transporte excede o budget central: `truncated`, `outputHandle`, `totalLines` e `totalBytes`. O texto visível ao modelo passa a poder conter `tool-output://{id}` para outputs novos. Nenhum path absoluto novo pode ser emitido.

## 6. Acceptance Criteria

- [x] **Given** MCP output maior que o budget central **when** executado com owner scope e `ToolOutputService` **then** o texto final é bounded, contém handle opaco e o resultado estruturado preserva `mcp` além dos campos centrais.
- [x] **Given** MCP output maior que 4000 mas menor que o budget central **when** executado no caminho central **then** o modelo recebe o texto completo sem marcar truncamento.
- [x] **Given** Python output maior que o budget central **when** executado no caminho central **then** `OutputTruncated=true`, `OriginalOutputChars` é o tamanho pré-bound e `outputHandle` resolve no escopo user/chat correto.
- [x] **Given** HTTP response body maior que o budget central **when** executado no caminho central **then** o body completo é spillado após scrub e o modelo recebe head/tail com handle opaco.
- [x] **Given** qualquer transporte sem `ToolOutputService` ou sem owner scope **when** output excede 4000 chars **then** o fallback legacy trunca em 4000 com accounting exato e sem handle fabricado.
- [x] **Given** MCP `isError=true` com payload estruturado **when** central truncation ocorre **then** `errorCode`, `errorRetryable`, `mcp` e bounded metadata coexistem no resultado estruturado.
- [x] **Given** outputs pequenos de MCP/Python/HTTP **when** executados **then** texto e metadata permanecem compatíveis com o comportamento anterior.
- [x] **Given** envelope runtime **when** um handle é emitido **then** `runtime.output` contém somente metadata segura e nunca output content, base64, URI de resource, argumentos, comando, URL ou secret.
- [x] **Given** `read_resource` MCP com texto grande **when** executado no caminho central **then** ele segue o mesmo contrato de recovery handle.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| output exactly 4000 chars | MCP/Python/HTTP | unchanged and not truncated |
| output 4001 chars, central budget 50 KiB | central path | full text returned, no truncation |
| output write failure | readonly data dir | existing no-handle central fallback remains |
| null/empty output | any transport | unchanged empty outcome, no artifact |
| MCP unknown/future block with large text neighbors | mixed content | placeholder rules unchanged; central bound applies to final normalized text |
| invalid Python result or timeout | Python transport | existing error code/text semantics preserved before output policy |

## 7. Task Plan

- [x] **T1 — Red:** add focused failing tests proving MCP/Python/HTTP large outputs currently lose tails before central recovery and cannot emit handles.
- [x] **T2 — Implementação:** introduce a shared executor post-transport output-policy path and switch MCP/Python/HTTP detailed outcomes to full text on the central path.
- [x] **T3 — Integração:** verify structured MCP/error metadata merging, runtime envelope safety and legacy fallback accounting.
- [x] **T4 — Docs:** update pt-BR/en-US operational documentation and run documentation guards.
- [x] **T5 — Validation:** build Release `--no-incremental`, focused regressions, QA review, PR, CI/Qodana/review, green merge, post-merge validation and archival.

**7.1 Validation strategy (.NET):**

- Unit/integration tests with reduced central output budgets to make spill behavior deterministic.
- Existing MCP structured-output, Python taxonomy, HTTP executor, output-handle and runtime-envelope regressions must remain green.
- No production behavior may be asserted only through mocks when a focused end-to-end executor path is practical.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; branch + PR.
- Não modificar `.github/workflows/`.
- Não commitar secrets, `.env` ou bases SQLite.
- Comentários e nomes de testes em pt-BR; código/commits em inglês; documentação operacional em pt-BR/en-US.
- Sem supressões, NOSONAR, pragmas ou `ExcludeFromCodeCoverage`.
- Não expandir escopo para canonical execution context, shell persistent-output recovery, sandbox/outposts/remote execution ou ACP nesta fatia.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Todos os acceptance criteria cobertos por testes/validação.
- [x] Edge cases tratados.
- [x] Build Release `--no-incremental` limpo e testes focados/regressões verdes.
- [x] Guards `check-spec-status` e `check-docs-parity` verdes.
- [x] Nenhum cap central, scrub, retenção, UI, workflow, env var ou migration alterado fora do escopo.
- [x] Handles/metadata não contêm output, comandos, args, URLs, resource URIs/names, base64/data bytes, paths absolutos ou secrets.

**Next action after DoD is complete:** avaliar canonical execution context ou outra lacuna pequena de `spec-01`/`spec-03`, preservando a exclusão de sandbox/outposts.

## Open Questions / Pending Ambiguity

- Nenhuma.

## Delivered

- Implementation PR: [afonsoft/OpenWebUiCode#1064](https://github.com/afonsoft/OpenWebUiCode/pull/1064), squash merge `653c6279` (`feat: recover transport tool outputs`).
- Quality/review iterations: the end-to-end HTTP regression was corrected in `52183918` for the central recovery contract; final independent re-review reported no Critical/Important/Minor findings, and final Devin Review had zero findings.
- Local validation before PR: Release `--no-incremental` build clean; focused regression 71/71 green; expanded regression 335/335 green; spec/docs/client guards green.
- Final PR validation before merge: 26 checks passing, 0 failures, 2 skipped.
- Post-merge validation: integrated main `653c627963345669de58b125c5acefbf3630b3b7` completed green — 26 checks passing, 0 failures, 1 skipped, including `Tests + Coverage Gate (NUnit)` started at `2026-12-24T04:54:46Z` and completed successfully at `2026-12-24T05:27:09Z`.

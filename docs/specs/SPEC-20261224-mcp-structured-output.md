# SPEC-20261224-mcp-structured-output

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `mcp-structured-output` |
| Type | `Feature / Refactor` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798076835-mcp-structured-output` |
| Ticket | `spec-01-unified-tool-runtime` |
| Status | `Done` |

## 1. User Story

**As a** runtime/client consumer of MCP tool results
**I want** mixed MCP content blocks normalized into concise model text plus a bounded structured payload preserving block type, MIME type, sizes and small structured JSON content
**So that** base64/binary payloads do not flood the model transcript while the client/runtime still receives machine-readable type metadata without relying on text parsing.

**Problem context:**
`spec-01-unified-tool-runtime` RF-010 requires MCP tools to normalize content blocks into concise text plus structured payload while preserving MIME/type metadata where feasible. Today `McpClientService.SerializeResult` appends text blocks directly but serializes every non-text block as raw JSON into model-visible text. Image/audio/blob base64 can consume the 4000-char MCP output cap without being useful to the model, and `ToolExecutor` drops any structured result shape because MCP outcomes only carry text/error/truncation metadata.

## 2. Scope

**In scope:**

- Normalize `tools/call` content blocks into concise model-visible lines:
  - text blocks remain text;
  - image/audio blocks become compact placeholders with type/MIME/decoded byte count;
  - embedded text resources contribute their text;
  - embedded blob resources become compact placeholders with MIME/decoded byte count;
  - resource links become compact placeholders that retain the resource URI needed for follow-up `read_resource` calls;
  - tool-use/tool-result/unknown future block types become compact type-only placeholders instead of raw serialized JSON.
- Add an additive structured result payload for MCP `tools/call` outcomes under `mcp`:
  - bounded per-block inventory with `type`, `mimeType` when known, and size/count fields;
  - no output text, base64/data bytes, resource URIs, resource names/descriptions, arguments or secrets copied into the inventory;
  - exact `structuredContent` JSON preserved when its serialized size is at most 16 KiB;
  - oversized structured content represented only by `structuredContentChars` and `structuredContentOmitted=true`;
  - inventory limited to the first 64 blocks plus `contentBlocksOmitted` count.
- Propagate that structured MCP payload through `ToolExecutor` into the existing runtime envelope while preserving existing `errorCode`/`errorRetryable` merge behavior.
- Cover the behavior with focused fake-MCP integration/unit regression tests and update bilingual harness docs.

**Out of scope:**

- Changing the MCP model-visible 4000-char output cap or its truthful truncation accounting.
- Changing `read_resource` virtual-tool behavior; it already emits text directly and blob size/MIME notes.
- Persisting binary MCP content, recovery handles, artifact storage or client rendering of image/audio blocks.
- Canonical execution context, invocation id redesign, sandbox/outposts/remote execution, ACP, UI, workflows, migrations, env vars, approval semantics or MCP server discovery/auth behavior.
- Rewriting historical transcripts.

## 3. Technical Context

**Files to read first:**

- `src/OpenWebUI.Infrastructure/Services/McpClientService.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolTextOutcome.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs`
- `tests/OpenWebUI.Api.Tests/McpTests.cs`
- `tests/OpenWebUI.Api.Tests/ToolResultRuntimeEnvelopeTests.cs`
- `docs/pt/ADE-HARNESS.md`
- `docs/en/ADE-HARNESS.md`

**Files expected to change:**

- `src/OpenWebUI.Infrastructure/Services/McpClientService.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolTextOutcome.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `tests/OpenWebUI.Api.Tests/McpTests.cs`
- `tests/OpenWebUI.Api.Tests/FakeMcpServer.cs` (extração do fixture compartilhado)
- `tests/OpenWebUI.Api.Tests/ToolErrorTaxonomyTests.cs` para regressão aditiva
- possibly focused runtime-envelope tests if propagation requires it
- `docs/pt/ADE-HARNESS.md` and `docs/en/ADE-HARNESS.md`
- this SPEC only for status/checkbox bookkeeping before archival

## 4. Requirements

### RF-001 — Concise mixed-block model text

- **Description:** MCP `tools/call` results must no longer serialize raw non-text JSON blocks into the model-visible text.
- **Rules:**
  - text block content remains unchanged;
  - binary/image/audio/blob content becomes a compact placeholder with block type, MIME type when known and decoded byte count when known;
  - embedded text resource content remains available as text;
  - resource-link placeholders retain the URI needed for follow-up reads;
  - unknown/future block types degrade to compact type-only placeholders;
  - final output cap and truncation accounting remain exactly the existing `ToolTextOutcome.Bounded(..., 4000)` behavior.
- **Input → Output:** mixed MCP `CallToolResult.Content` → concise joined model text.

### RF-002 — Bounded structured MCP payload

- **Description:** successful or error MCP tool outcomes must expose additive structured metadata under `mcp` whenever a content/structured result exists.
- **Rules:**
  - `contentBlocks` contains at most 64 entries; additional blocks are represented only by `contentBlocksOmitted`;
  - entries may contain only `type`, `mimeType`, `resourceKind`, `textChars`, `dataBytes`, `blobBytes`, and `sizeBytes` when those facts are known;
  - entries must not contain text/data/base64/blob bytes, URIs, names, titles, descriptions, annotations, tool input, tool output or secrets;
  - `structuredContent` is copied exactly when its serialized length is ≤ 16 KiB;
  - `structuredContentChars` is emitted whenever structured content exists; oversized content sets `structuredContentOmitted=true` and omits the raw value;
  - payload generation failure must not break tool execution; fall back to no structured payload rather than failing the call.
- **Input → Output:** MCP result object → bounded `JsonElement` structured result.

### RF-003 — Executor/envelope propagation

- **Description:** MCP structured results must survive dispatch through `ToolExecutor` and the existing additive runtime envelope.
- **Rules:**
  - existing MCP/Python text, truncation and error classification behavior remains unchanged;
  - when an MCP error also has a structured payload, `errorCode`/`errorRetryable` are merged without dropping the `mcp` object;
  - `ToolResultRuntimeEnvelope` continues to own only identity/status/output/error metadata and does not copy MCP content into `runtime.output`.
- **Input → Output:** MCP outcome → `ToolExecutionOutcome.Result` → additive `tool_result` envelope.

## 5. API Contract

Não há endpoint novo nem mudança REST/SSE. O payload estruturado opcional de `tool_result` pode passar a conter um objeto de raiz `mcp` com esta forma ilustrativa:

```json
{
  "mcp": {
    "contentBlocks": [
      { "type": "text", "textChars": 12 },
      { "type": "image", "mimeType": "image/png", "dataBytes": 42 }
    ],
    "contentBlocksOmitted": 0,
    "structuredContent": { "answer": "ok" },
    "structuredContentChars": 18,
    "structuredContentOmitted": false
  }
}
```

Todos os campos são aditivos; consumidores antigos podem ignorá-los. Blocos acima de 64 e structured content acima de 16 KiB são representados somente por contadores/flags.

## 6. Acceptance Criteria

- [x] **Given** MCP result com text+image/audio/blob misturados **when** a tool executa **then** o texto ao modelo contém placeholders compactos e não contém base64 nem JSON bruto do bloco.
- [x] **Given** o mesmo resultado misto **when** o executor retorna **then** `Result.mcp.contentBlocks` preserva type/MIME/counts sem copiar data/text/URI/nome.
- [x] **Given** structured content pequeno **when** a tool executa **then** ele é preservado exatamente em `Result.mcp.structuredContent` com `structuredContentOmitted=false`.
- [x] **Given** structured content acima de 16 KiB **when** a tool executa **then** o payload omite o valor bruto e expõe somente chars/omitted.
- [x] **Given** mais de 64 content blocks **when** a tool executa **then** somente 64 entradas são emitidas e o restante vira `contentBlocksOmitted`.
- [x] **Given** um MCP result `isError=true` com payload estruturado **when** o executor classifica `mcp_tool_error` **then** o resultado preserva `mcp` e também contém `errorCode/errorRetryable`.
- [x] **Given** um resultado de texto simples existente **when** a regressão executa **then** texto, cap de 4000, `OutputTruncated` e `OriginalOutputChars` permanecem inalterados.
- [x] **Given** envelope runtime do resultado MCP **when** serializado **then** o objeto `mcp` permanece aditivo no payload e `runtime.output` continua apenas com contadores/truncation/handle metadata existente.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| invalid/opaque base64 | decoded byte count unavailable | placeholder/inventory omit byte count instead of throwing |
| unknown future block | new MCP block type | compact type-only placeholder; no raw JSON dump |
| payload builder failure | unexpected serialization/reflection failure | text outcome still returns; no structured payload fabricated |
| empty content with structured JSON | no content blocks | structured JSON still drives current legacy text fallback and structured payload |

## 7. Task Plan

- [x] **T1 — Red:** estender o fake MCP e adicionar testes focados dos critérios antes da implementação.
- [x] **T2 — Contrato:** estender `ToolTextOutcome` com resultado estruturado opcional sem alterar Python/HTTP.
- [x] **T3 — Implementação MCP:** normalizar texto conciso e construir payload bounded em `McpClientService`.
- [x] **T4 — Propagação/envelope:** mesclar metadata estruturada no `ToolExecutor` e validar envelope aditivo.
- [x] **T5 — Docs/validation:** atualizar pt/en, rodar build Release `--no-incremental`, regressões focadas, guards, QA review, PR, CI/Qodana/review, merge verde, validação pós-merge e archival.

**7.1 Validation strategy (.NET):**

- Integration coverage through the existing fake MCP server for mixed content, structured content, oversized structured content, block cap and error merge.
- Regression coverage for existing text/long-output MCP accounting.
- Runtime-envelope coverage proving additive propagation without output-content copying.
- Full API suite is covered by CI when local full-suite execution is disproportionate on the VM.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; branch + PR.
- Não modificar `.github/workflows/`.
- Não commitar secrets, `.env` ou bases SQLite.
- Comentários e nomes de testes em pt-BR; código/commits em inglês; documentação operacional em pt-BR/en-US.
- Sem supressões, NOSONAR, pragmas ou `ExcludeFromCodeCoverage`.
- Não expandir escopo para canonical execution context, artifact recovery handles, `read_resource`, UI rendering, sandbox/outposts/remote execution ou ACP nesta fatia.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Todos os acceptance criteria cobertos por testes/validação.
- [x] Edge cases tratados.
- [x] Build Release `--no-incremental` limpo e testes focados/regressões verdes.
- [x] Guards `check-spec-status` e `check-docs-parity` verdes.
- [x] Nenhum cap, truncamento contábil, erro taxonomy, MCP discovery/auth, UI, workflow, env var ou migration alterado fora do escopo.
- [x] Metadata `mcp.contentBlocks` não contém texto, data/base64/blob, URI, nome, descrição, argumentos, output ou secrets.

**Next action after DoD is complete:** avaliar canonical execution context ou uma fatia de artifacts/rendering para conteúdo binário MCP conforme o próximo menor incremento de `spec-01`.

## Open Questions / Pending Ambiguity

- Nenhuma.

## Delivered

- Implementation PR: [afonsoft/OpenWebUiCode#1062](https://github.com/afonsoft/OpenWebUiCode/pull/1062), squash merge `24b7d0e9` (`feat: normalize structured mcp tool output`).
- Quality iteration: Qodana warnings were cleaned in commit `2588c2f9` without suppressions; final Devin Review on `2588c2f9` reported no issues.
- Local validation before PR: Release `--no-incremental` build clean; focused regression 383/383 green; spec/docs/client guards green.
- Final PR validation before merge: 26 checks passing, 0 failures, 2 skipped.
- Post-merge validation: integrated main `36d2238eac30ff718b6e6cc54a5d5768f384f36e` completed green — 26 checks passing, 0 failures, 1 skipped, including `Tests + Coverage Gate (NUnit)` job `159165610570`. The first coverage job on `24b7d0e9` was superseded when `36d2238e` advanced main with docs-only archival, so the integrated-main result is the authoritative post-merge evidence.

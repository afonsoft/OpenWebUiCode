# SPEC-20261224-output-handle-ownership

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `output-handle-ownership` |
| Type | `Feature / Refactor` |
| Stack | `.NET 10 / ASP.NET Core / NUnit / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798071070-output-handle-ownership` |
| Ticket | `spec-01-unified-tool-runtime` |
| Status | `Done` |

## 1. User Story

**As a** operator and runtime consumer of OpenWebUiCode
**I want** large tool outputs spilled by the runtime to be retrievable through opaque, owner-scoped handles instead of absolute server paths
**So that** continuation remains useful without exposing host filesystem layout or weakening user/chat isolation.

**Problem context:**
`spec-01-unified-tool-runtime` RF-002 requires recovery handles that are opaque, expire by retention policy, and preserve the owning user/chat/run authorization scope. The current `ToolOutputService` already spills oversized builtin output to `{data}/tool-output/tool_*.txt`, but the model-visible marker and structured metadata expose the absolute server path. `file_read` then accepts that path solely because it is under the managed directory. The random filename makes casual guessing hard, but the contract still leaks host layout and has no explicit ownership binding.

## 2. Scope

**In scope:**

- Add an opaque handle contract for newly spilled managed outputs, using a URI-shaped handle such as `tool-output://{32 lowercase hex}`.
- Persist minimal ownership metadata for newly spilled outputs: owner user id, owning chat id when known, originating run id when known, creation time, tool name and expiry time. No output content, command text, arguments, paths, URLs or secrets may be copied into this metadata.
- Change newly generated model-visible truncation markers and structured metadata to expose the opaque handle instead of the absolute output path.
- Extend `file_read` so a valid handle resolves only for the owning user and owning chat when a chat scope exists. Run id is retained for audit/correlation; same-chat continuation in a later run remains allowed because chat membership is the durable authorization boundary.
- Preserve legacy absolute-path access for pre-existing managed files during the existing 7-day retention window, without expanding it.
- Update cleanup so ownership sidecar files expire together with their output files.
- Focused unit/integration tests and bilingual harness documentation.

**Out of scope:**

- Rewriting historical chat messages or previously emitted absolute paths.
- Retroactively inferring ownership of legacy files that predate this slice.
- Extending the central output-bounding path to HTTP/MCP/Python tools, changing output budgets, changing retention duration, changing scrub behavior, sandbox/outposts/remote execution or ACP.
- Canonical execution context, invocation id redesign, approval taxonomy, UI changes, workflows/CI, migrations or env vars.
- Copying output content, commands, arguments, URLs, host paths or secrets into handle metadata.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/Services/ToolOutputService.cs` — spill/write/bound/cleanup/resolution contract.
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs` — ownership scope handoff and structured bound metadata.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/FileBuiltinTools.cs` — `file_read` handle resolution.
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs` — additive copying of safe handle metadata when present.
- `tests/OpenWebUI.Api.Tests/ToolOutputServiceTests.cs`, `BuiltinToolsTests.cs` and focused runtime-envelope tests.
- `docs/pt/ADE-HARNESS.md` and `docs/en/ADE-HARNESS.md`.

**Files to read before implementing:**

- `CLAUDE.md` and `.claude/rules/global-rules.md`
- `src/OpenWebUI.Infrastructure/Services/ToolOutputService.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/FileBuiltinTools.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolContext.cs`
- existing output-bounding and file-read tests

**Files to create or modify:**

```text
.specs/SPEC-20261224-output-handle-ownership.md
src/OpenWebUI.Infrastructure/Services/ToolOutputService.cs
src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/FileBuiltinTools.cs
src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs
tests/OpenWebUI.Api.Tests/<focused test files>
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001 — Opaque managed-output handles

- **Description:** every newly spilled managed output must have an opaque URI-shaped handle containing no host path, workspace path, user id, chat id, run id or tool arguments.
- **Rules:** handle identifiers must be random enough for unguessability (use the existing GUID-sized random component); the absolute path remains internal to the service and must not appear in newly generated model-visible marker text or structured output metadata.
- **Input → Output:** oversized builtin output → bounded text + opaque continuation handle.

### RF-002 — Ownership metadata and scoped resolution

- **Description:** newly spilled outputs must persist minimal ownership metadata and `file_read` must enforce it when resolving handles.
- **Rules:** owner user id always enforced; owning chat id enforced when present; run id stored for audit/correlation but same-chat continuation in a later run remains valid; missing/invalid/expired/sidecar-less handle metadata fails closed for handle URIs; metadata contains no content or secrets.
- **Input → Output:** `tool-output://{id}` + current builtin context → managed file only when the ownership scope matches.

### RF-003 — Backward-compatible legacy boundary

- **Description:** pre-existing absolute managed paths remain readable only through the current strict managed-path allowlist during their short retention window.
- **Rules:** no new absolute path is exposed after this slice; legacy path support is compatibility-only and must not bypass workspace/ref/external-path validation; cleanup continues to expire legacy files.
- **Input → Output:** legacy absolute managed path → existing behavior; new spill → handle-only public contract.

### RF-004 — Retention and cleanup parity

- **Description:** ownership sidecars must be removed together with expired output files and must not become orphaned persistent metadata.
- **Rules:** cleanup removes expired output and sidecar files; missing output with remaining sidecar is also collected; cleanup remains best-effort and never throws on readonly data directories.
- **Input → Output:** retention cleanup → expired handles become unresolvable and their artifacts disappear.

### RF-005 — Envelope and documentation

- **Description:** when present, the safe `outputHandle` metadata must be copied into `runtime.output`; operational docs must explain opaque scoped continuation in pt-BR/en-US.
- **Rules:** no absolute host path is copied into `runtime.output` for new spills; visible marker wording may change only to replace the path with the handle; retention, caps and scrub semantics remain unchanged.
- **Input → Output:** structured bound metadata → additive safe runtime output metadata.

## 5. API Contract

Não há endpoint novo nem mudança REST/SSE. O contrato interno/estruturado de `tool_result` passa a preferir `outputHandle` para outputs novos; o texto do marcador passa a referenciar `tool-output://{id}` em vez de um path absoluto. `file_read` aceita esse URI em `path` ou em itens de `paths[]`.

## 6. Acceptance Criteria

- [x] **Given** builtin output acima do bound **when** o runtime grava o spill **then** o marcador visível contém um handle `tool-output://` e não contém o path absoluto.
- [x] **Given** builtin output acima do bound **when** o resultado estruturado é emitido **then** ele contém `outputHandle`, `totalLines`, `totalBytes` e `truncated=true`, sem `outputPath` absoluto novo.
- [x] **Given** o dono correto no mesmo chat **when** `file_read` recebe o handle **then** o arquivo gerenciado é lido com paginação normal.
- [x] **Given** outro usuário ou outro chat **when** `file_read` recebe o handle **then** a leitura falha fechada sem revelar path, owner ou conteúdo.
- [x] **Given** handle inexistente, expirado, malformado ou sem sidecar válido **when** `file_read` resolve **then** ele falha fechado sem cair para workspace/path traversal.
- [x] **Given** um arquivo legado `tool_*.txt` sem sidecar referenciado por path absoluto **when** ainda está dentro da retenção **then** o comportamento legacy estrito permanece compatível.
- [x] **Given** um arquivo novo com sidecar referenciado por path absoluto **when** o requester não é o dono user/chat **then** a leitura falha fechada como no handle opaco.
- [x] **Given** cleanup de retenção **when** roda **then** output expirado e sidecar são removidos juntos.
- [x] **Given** envelope runtime de um output novo **when** serializado **then** `runtime.output.outputHandle` existe e nenhum path absoluto novo aparece em `runtime.output`.
- [x] **Given** output contendo secret-like material **when** o spill é gravado **then** o scrub existente continua ocorrendo antes da escrita.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| contexto sem chat/run | endpoint/teste com só user id | user id enforced; no chat constraint invented |
| sidecar corrupt JSON | valid handle filename but invalid metadata | fail closed |
| output write failure | readonly data dir | existing fallback without handle/path remains |
| legacy file without sidecar | old absolute path | existing strict managed-path behavior during retention |
| new file with sidecar via absolute path | owner vs non-owner absolute-path read | same user/chat ownership enforcement as opaque handles |
| batch `file_read` | one valid handle plus one workspace file | per-item isolation remains; valid handle reads normally |

## 7. Task Plan

- [x] **T1 — Red:** adicionar testes de handle opaco, ownership, fallback legacy, cleanup e envelope antes da implementação.
- [x] **T2 — Implementação:** estender `ToolOutputService` com scope/handle/sidecar e resolver handles no `file_read`.
- [x] **T3 — Integração:** propagar scope pelo executor e trocar metadata/marcador para handle sem alterar caps/scrub.
- [x] **T4 — Docs:** atualizar documentação pt/en e guards.
- [x] **T5 — Validation:** build Release `--no-incremental`, regressões focadas, QA review, PR, CI/Qodana/review, merge verde, validação pós-merge e archival.

**7.1 Validation strategy (.NET):**

- Unit tests for handle format/sidecar parsing/cleanup/ownership matrix.
- Executor integration coverage proving no new absolute path leaks.
- Existing output-bounding, file-read and runtime-envelope regressions must remain green.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; branch + PR.
- Não modificar `.github/workflows/`.
- Não commitar secrets, `.env` ou bases SQLite.
- Comentários e nomes de testes em pt-BR; código/commits em inglês; documentação operacional em pt-BR/en-US.
- Sem supressões, NOSONAR, pragmas ou `ExcludeFromCodeCoverage`.
- Não expandir escopo para canonical execution context, MCP/HTTP/Python bounding, sandbox/outposts/remote execution ou ACP nesta fatia.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Todos os acceptance criteria cobertos por testes/validação.
- [x] Edge cases tratados.
- [x] Build Release `--no-incremental` limpo e testes focados/regressões verdes.
- [x] Guards `check-spec-status` e `check-docs-parity` verdes.
- [x] Nenhum cap, scrub, retenção, UI, workflow, env var ou migration alterado fora do escopo.
- [x] Handles/metadata não contêm output, comandos, args, URLs, paths absolutos, owner em texto visível ou secrets.

**Next action after DoD is complete:** avaliar canonical execution context ou expansão controlada de bounded outputs conforme o próximo menor incremento de `spec-01`.

## Open Questions / Pending Ambiguity

- Nenhuma.

## Delivered

- Implementation PR: [afonsoft/OpenWebUiCode#1060](https://github.com/afonsoft/OpenWebUiCode/pull/1060), squash merge `d27e4cfc` (`feat: scope managed output handles`).
- Security/review iteration: Devin Review identified the legacy absolute-path ownership gap; the fix-forward commit `2b8ce117` added sidecar-aware managed-path enforcement and sidecar-first write ordering. Final Devin Review on `ed461967` reported no issues.
- Quality iteration: Qodana warnings were cleaned in commit `ed461967` without suppressions.
- Local validation before PR: Release `--no-incremental` build clean; focused regression 316/316 green; spec/docs/client guards green.
- Final PR validation before merge: 26 checks passing, 0 failures, 2 skipped.
- Post-merge validation: integrated main `c12c3eda556f5309af982bc43159d1f87b27eb18` completed green — 26 checks passing, 0 failures, 1 skipped, including `Tests + Coverage Gate (NUnit)` job `159127460291` after rerun. The first `d27e4cfc` coverage job was superseded when `c12c3eda` advanced main, so the integrated-main result is the authoritative post-merge evidence.

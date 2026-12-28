# SPEC-20261223-approval-error-taxonomy

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `approval-error-taxonomy` |
| Type | `Feature / Refactor` |
| Stack | `.NET 10 / ASP.NET Core / NUnit / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/<timestamp>-approval-error-taxonomy` |
| Ticket | `spec-01-unified-tool-runtime` |
| Status | `Done` |

## 1. User Story

**As a** operator and runtime consumer of OpenWebUiCode
**I want** approval-driven tool denials to carry precise machine-readable reason codes
**So that** runners, evaluators and future recovery flows can distinguish owner rejection, approval timeout, cancellation and preset denial without parsing human-readable text.

**Problem context:**

The runtime now propagates structured error codes for local executor, MCP and Python failures. Approval failures still collapse to generic visible text such as “execução negada pelo usuário”. `ChatRunApprovals` also cannot distinguish explicit owner rejection from timeout, cancellation or an internal conflicting pending call. The visible text is useful to the model, but it is not a stable machine contract.

## 2. Scope

**In scope:**

- Additive structured error metadata for denial paths mediated by `ToolGateDecision` when the reason is proven.
- Provenance in `ChatRunApprovals.ApprovalResult` for explicit rejection, timeout, cancellation and duplicate/conflicting pending registration.
- Classification of the deterministic `allow-readonly` preset denial.
- Focused unit tests plus integration evidence that the metadata reaches `tool_result.result.runtime.error` through the unified envelope.
- Bilingual harness documentation update.

**Out of scope:**

- Hook/interceptor/admin-policy/user-permission-rule taxonomy; those deterministic gates are the next slice.
- Changing visible model-facing text, approval timeout duration, approval UI, remember/saved-approval semantics, cancellation semantics, retry behavior or prompt flow.
- `plan_exit` and `ask_user` conversational outcomes, which are not tool execution failures.
- Hook `ask` semantics, sandbox/outposts/remote execution, ACP, workflows/CI, migrations, env vars and UI changes.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Api/Completions/ChatPipeline.cs` — denial shortcut currently drops `ToolGateDecision.Result`.
- `src/OpenWebUI.Api/Runs/ChatRunApprovals.cs` — wait/resolve/cancel/timeout provenance.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — converts approval outcomes and preset denial into gate metadata.
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs` — already lifts safe `errorCode`/`errorRetryable` into `runtime.error`; no behavior change expected.
- `tests/OpenWebUI.Api.Tests/ChatRunApprovalsTests.cs` and `ProviderServiceTests.cs` — focused unit/pipeline coverage.
- `tests/OpenWebUI.Api.Tests/AgentModeE2ETests.cs` — integration evidence when practical.
- `docs/pt/ADE-HARNESS.md` and `docs/en/ADE-HARNESS.md` — operational taxonomy documentation.

**Files to read before implementing:**

- `CLAUDE.md` and `.claude/rules/global-rules.md`
- `src/OpenWebUI.Application/Contracts/ChatRunContracts.cs`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Api/Runs/ChatRunApprovals.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs`
- `tests/OpenWebUI.Api.Tests/ChatRunApprovalsTests.cs`
- `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs`
- `.specs/SPEC-20261223-mcp-python-error-taxonomy.md`

**Files to create or modify:**

```text
.specs/SPEC-20261223-approval-error-taxonomy.md
src/OpenWebUI.Api/Completions/ChatPipeline.cs
src/OpenWebUI.Api/Runs/ChatRunApprovals.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
tests/OpenWebUI.Api.Tests/ChatRunApprovalsTests.cs
tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs
tests/OpenWebUI.Api.Tests/AgentModeE2ETests.cs
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001 — Propagação de metadata em denial do gate

- **Description:** quando `ToolGateDecision.Approved=false` trouxer `Result`, `ChatPipeline` deve propagar esse payload estruturado para `ToolExecutionOutcome.Result` exatamente como já faz para shortcuts com `Output`.
- **Rules:** o texto visível ao modelo permanece o texto atual de negação; ausência de `Result` continua sem metadata; nenhum erro é inventado para approvals bem-sucedidos.
- **Input → Output:** denial com metadata estruturada → envelope `runtime.error` equivalente.

### RF-002 — Proveniência de approvals

- **Description:** `ChatRunApprovals.ApprovalResult` deve carregar proveniência machine-readable suficiente para distinguir rejeição explícita, timeout, cancelamento e conflito de pendência duplicada.
- **Rules:** a mudança é aditiva e não altera duração de timeout, remember, persistência, sibling rejection ou cancelamento; caminhos aprovados não carregam denial reason.
- **Input → Output:** wait/resolve/cancel/timeout → resultado com razão estrutural comprovada.

### RF-003 — Taxonomia de erros de approval/preset

- **Description:** `ChatRunExecutor` deve classificar somente razões comprovadas:
  - rejeição explícita do dono ou sibling rejection: `approval_denied`, não retryable;
  - timeout aguardando decisão: `approval_timeout`, retryable;
  - cancelamento da run/approval: `approval_cancelled`, não retryable;
  - registro conflitante de pendência: `approval_conflict`, não retryable;
  - negação determinística do preset `allow-readonly`: `permission_preset_denied`, não retryable.
- **Rules:** se a proveniência estiver ausente ou ambígua, nenhum código é fabricado; retryable não significa que a mesma ação foi autorizada — apenas que uma nova tentativa/prompt pode ter resultado diferente.
- **Input → Output:** denial de approval/preset → `errorCode`/`errorRetryable` no resultado estruturado.

### RF-004 — Segurança e formato da metadata

- **Description:** a metadata intermediária deve conter somente `errorCode` e `errorRetryable`; o envelope final deve expor somente `runtime.error.code` e `runtime.error.retryable`.
- **Rules:** nunca copiar mensagem do dono, motivo, tool arguments, paths, comandos, conteúdo de output, secrets ou identificadores de regra para os campos de erro; códigos seguem o formato seguro já existente (lowercase/digits/underscore, máximo 128 chars).
- **Input → Output:** razões sensíveis operacionais → apenas código seguro e flag booleana.

### RF-005 — Documentação operacional

- **Description:** `docs/pt/ADE-HARNESS.md` e `docs/en/ADE-HARNESS.md` devem documentar os novos códigos e o fato de hooks/policies ainda não classificados permanecerem sem `runtime.error` até a próxima fatia.
- **Rules:** pt-BR e en-US sincronizados; sem prometer classificação fora do escopo implementado.

**Business rules / invariants:**

- Nenhum texto visível ao modelo muda nesta fatia.
- Nenhum caminho de sucesso/approval allow recebe `runtime.error`.
- Ausência de razão comprovada produz ausência de erro estruturado.
- `plan_exit`/`ask_user` continuam fora desta taxonomia.

## 5. API Contract

Não há endpoint novo nem mudança de contrato REST. A mudança é aditiva no payload estruturado de `tool_result` já emitido pela run/SSE.

## 6. Acceptance Criteria

- [x] **Given** um gate `Approved=false` com metadata estruturada **when** o pipeline publica o tool result **then** o resultado estruturado preserva somente os campos seguros e o envelope unificado emite `runtime.error` correspondente.
- [x] **Given** uma approval rejeitada explicitamente pelo dono **when** a espera resolve **then** a proveniência é `Rejected` e o gate produz `approval_denied` não retryable.
- [x] **Given** uma approval que expira sem decisão **when** o timeout interno curto de teste dispara **then** a proveniência é `Timeout` e o gate produz `approval_timeout` retryable.
- [x] **Given** uma approval cancelada pela run **when** a espera resolve **then** a proveniência é `Cancelled` e o gate produz `approval_cancelled` não retryable.
- [x] **Given** o preset `allow-readonly` bloqueando uma tool mutável **when** o gate decide **then** o resultado estruturado usa `permission_preset_denied` sem alterar o texto visível.
- [x] **Given** uma approval aprovada ou uma denial sem proveniência **when** o resultado é publicado **then** nenhum `runtime.error` é fabricado.
- [x] **Given** um caminho de integração de approval/preset coberto **when** o SSE emite `tool_result` **then** o código seguro aparece no payload estruturado e nenhum texto/motivo/args vazam na metadata.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| sibling rejection | rejeição de uma approval com outras pendentes | siblings negadas compartilham `approval_denied` |
| cancelamento externo | token da run cancelado | `approval_cancelled`, sem retry |
| timeout | sem decisão dentro da janela | `approval_timeout`, retryable |
| pendência duplicada | mesma run/call registrada duas vezes | `approval_conflict`, não retryable |
| denial legado sem reason | `ToolGateDecision.Deny` estático | texto preservado, sem metadata inventada |

## 7. Task Plan

- [x] **T1 — Discovery:** reler arquivos da seção 3 e mapear todos os construtores/usos de `ApprovalResult` e `ToolGateDecision.Deny`.
- [x] **T2 — Red unit/pipeline:** adicionar testes de proveniência e de propagação de metadata antes da implementação.
- [x] **T3 — Implementação:** adicionar proveniência, propagação e classificação de approval/preset sem alterar texto visível.
- [x] **T4 — Integração/documentação:** cobrir pelo menos um caminho SSE real ou integração equivalente; atualizar docs pt/en.
- [x] **T5 — Validation:** build Release `--no-incremental`, testes focados e regressões de approvals/pipeline, guards documentais/SPEC; abrir PR somente com validação local verde.

**7.1 Validation strategy (.NET):**

- Unit tests for approval provenance and pipeline propagation.
- Integration coverage for at least one user-visible denial path where practical.
- Existing approval/agent-mode regression suites must remain green.
- Full API suite is covered by CI when local full-suite execution is disproportionate on the VM.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; branch + PR.
- Não modificar `.github/workflows/`.
- Não commitar secrets, `.env` ou bases SQLite.
- Comentários e nomes de testes em pt-BR; código/commits em inglês; documentação operacional em pt-BR/en-US.
- Sem supressões, NOSONAR, pragmas ou `ExcludeFromCodeCoverage`.
- Não expandir escopo para hooks/policies nesta fatia.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Todos os acceptance criteria cobertos por testes/validação.
- [x] Edge cases tratados.
- [x] Build Release `--no-incremental` limpo e testes focados/regressões verdes.
- [x] Guards `check-spec-status` e `check-docs-parity` verdes.
- [x] Nenhum texto visível, timeout, retry behavior, UI, workflow, env var ou migration alterado fora do escopo.
- [x] Metadata não contém mensagem do dono, motivo, args, paths, comandos, output ou secrets.

**Next action after DoD is complete:** abrir PR verde, aguardar CI/Qodana/Devin Review, mergear somente se verde, validar a `main` pós-merge e arquivar a SPEC.

## Delivered

Entregue em [PR #1052](https://github.com/afonsoft/OpenWebUiCode/pull/1052) (`feat: classify approval tool errors`, mergeado com CI verde). Validação local antes do PR: build Release `--no-incremental` limpo e regressão focada 183/183 verde (`ProviderServiceTests`, `AgentModeE2ETests`, `ChatRunApprovalsTests`); após a correção test-only dos achados Qodana em `1f382707`, os 2 testes afetados permaneceram verdes. O branch terminou com 26 checks passando, 0 falhas e 2 skips, incluindo Qodana limpo; Devin Review reportou ausência de achados no commit revisado. A validação pós-merge da `main` integrada no commit `7dc914dcd07c42359b8ff757e4142bd6a3e851ed` terminou verde com 26 checks passando, 0 falhas e 1 skip, incluindo `Tests + Coverage Gate (NUnit)` e `Qodana Community for .NET`.


## Open Questions / Pending Ambiguity

- Nenhuma.

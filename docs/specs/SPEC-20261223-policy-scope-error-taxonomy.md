# SPEC-20261223-policy-scope-error-taxonomy

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `policy-scope-error-taxonomy` |
| Type | `Feature / Refactor` |
| Stack | `.NET 10 / ASP.NET Core / NUnit / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/<timestamp>-policy-scope-error-taxonomy` |
| Ticket | `spec-01-unified-tool-runtime` |
| Status | `Done` |

## 1. User Story

**As a** operator and runtime consumer of OpenWebUiCode
**I want** smart-permission and PR-review scope denials to carry precise machine-readable reason codes
**So that** runners and evaluators can distinguish those policy denials without parsing human-readable text.

**Problem context:**
Deterministic hook, interceptor, admin-policy, mode and user-permission gates now expose safe taxonomy. Two remaining gate decisions are still text-only: smart-permission LLM denials and the security confinement of automated PR-review runs. Both have proven causes at the decision point and can be classified without changing their behavior.

## 2. Scope

**In scope:**

- Additive safe error metadata for proven smart-permission `deny` verdicts.
- Additive safe error metadata for automated PR-review scope confinement denials (`gh_pulls`, out-of-target `gh_view`/`gh_diff`, or cross-repository `delegate_task`).
- Focused unit/pipeline coverage plus integration coverage where practical.
- Bilingual harness documentation update.

**Out of scope:**

- Sandbox/autonomous denials, builtin self-refusals, approval/hook/interceptor/admin/mode/user-rule taxonomy already delivered, schema validation and executor/MCP/Python taxonomy already delivered.
- Changing smart judge semantics, model, cache/dedup, visible text, PR-review confinement rules, approval flow, retry behavior, UI, workflows/CI, migrations, env vars, sandbox/outposts/remote execution or ACP.
- Copying smart-judge reasons, PR numbers, repositories, tool arguments, paths, commands, output or secrets into error metadata.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — `SmartJudgeDecisionAsync` and the PR-review confinement gate in `GateToolCallAsync`.
- `src/OpenWebUI.Api/Runs/PrReviewToolAccess.cs` — existing pure confinement validation.
- `tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs` — integration fixture whose mock can distinguish judge requests.
- `tests/OpenWebUI.Api.Tests/PrReviewRunNotifierIntegrationTests.cs` — existing confinement validation coverage.
- `docs/pt/ADE-HARNESS.md` and `docs/en/ADE-HARNESS.md`.

**Files to read before implementing:**

- `CLAUDE.md` and `.claude/rules/global-rules.md`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Api/Runs/PrReviewToolAccess.cs`
- `src/OpenWebUI.Infrastructure/Services/SmartPermissionClassifier.cs`
- `tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs`
- `tests/OpenWebUI.Api.Tests/PrReviewRunNotifierIntegrationTests.cs`
- `.specs/SPEC-20261223-gate-error-taxonomy.md` when present, or its archived version after bookkeeping

**Files to create or modify:**

```text
.specs/SPEC-20261223-policy-scope-error-taxonomy.md
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs
tests/OpenWebUI.Api.Tests/PrReviewRunNotifierIntegrationTests.cs
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001 — Smart permission denial

- **Description:** quando o juiz smart devolver verdict comprovado `deny`, o gate deve anexar metadata segura `smart_permission_denied`, não retryable.
- **Rules:** `allow`/`ask`, cache hits/misses e fail-safe permanecem semanticamente iguais; o motivo textual do juiz nunca entra na metadata.
- **Input → Output:** verdict `deny` → código seguro no resultado estruturado.

### RF-002 — PR-review scope denial

- **Description:** quando o confinamento automatizado de PR-review negar a call, o gate deve anexar metadata segura `pr_review_scope_denied`, não retryable.
- **Rules:** cobre `gh_pulls`, `gh_view`/`gh_diff` fora do PR alvo e `delegate_task` que tenta sair do escopo; validações permitidas continuam sem erro; PR number/repository/tool arguments nunca entram na metadata.
- **Input → Output:** confinamento comprovado → código seguro no resultado estruturado.

### RF-003 — Envelope e segurança

- **Description:** o envelope final deve expor somente `runtime.error.code` e `runtime.error.retryable`; metadata intermediária deve conter somente `errorCode` e `errorRetryable`.
- **Rules:** não fabricar códigos para verdict `ask`, calls permitidas, builtin refusals ou sandbox/autonomous nesta fatia; texto visível permanece byte-compatível.
- **Input → Output:** `ToolGateDecision.Result` → `runtime.error` equivalente.

### RF-004 — Documentação operacional

- **Description:** documentar os dois novos códigos em pt-BR/en-US e manter builtin/sandbox/autonomous como ainda não classificados.
- **Rules:** paridade documental verde.

## 5. API Contract

Não há endpoint novo nem mudança REST/SSE. A mudança é aditiva no payload estruturado de `tool_result` já emitido pela run.

## 6. Acceptance Criteria

- [x] **Given** smart preset e verdict `deny` comprovado **when** o gate decide **then** o envelope classifica `smart_permission_denied` e omite o motivo do juiz da metadata.
- [x] **Given** verdict `allow` ou `ask` **when** o fluxo continua **then** nenhum código novo é fabricado.
- [x] **Given** uma run de PR-review que chama `gh_pulls` **when** o confinamento nega **then** o resultado estruturado classifica `pr_review_scope_denied`.
- [x] **Given** `gh_view`/`gh_diff` para PR diferente do alvo **when** o confinamento nega **then** o resultado estruturado classifica `pr_review_scope_denied` sem expor número/repositório na metadata.
- [x] **Given** call permitida dentro do escopo **when** executa/segue o fluxo **then** nenhum código novo é fabricado.
- [x] **Given** qualquer metadata produzida **when** o envelope serializa **then** ela contém somente código + boolean retryable.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| smart deny vindo do cache | fingerprint repetido | mesma classificação, sem nova chamada ao juiz |
| smart fail-safe | provider falha/JSON inválido | fluxo ask atual sem código de denial |
| PR alvo ausente | run não é pr-review/delegada | confinamento não aplica nem classifica |
| delegate_task dentro do escopo | mesmo repo/sem troca | sem erro novo |

## 7. Task Plan

- [x] **T1 — Discovery:** confirmar formato das requests do juiz no mock e cobertura possível de PR-review.
- [x] **T2 — Red:** adicionar teste de metadata/envelope para smart deny e cobertura focada de PR scope antes da implementação.
- [x] **T3 — Implementação:** anexar metadata segura aos dois gates sem alterar texto/semantics.
- [x] **T4 — Docs:** atualizar pt/en e guards.
- [x] **T5 — Validation:** build Release `--no-incremental`, testes focados/regressões, guards, QA review, PR, CI/Qodana/review, merge verde, validação pós-merge e archival.

**7.1 Validation strategy (.NET):**

- Integration coverage for smart deny through the existing Ollama-mock run fixture when practical.
- Focused coverage for PR-review confinement metadata; use an integration path if the existing webhook fixture proves practical without broad refactoring.
- Existing smart classifier, PR-review, gate and agent-loop regression suites must remain green.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; branch + PR.
- Não modificar `.github/workflows/`.
- Não commitar secrets, `.env` ou bases SQLite.
- Comentários e nomes de testes em pt-BR; código/commits em inglês; documentação operacional em pt-BR/en-US.
- Sem supressões, NOSONAR, pragmas ou `ExcludeFromCodeCoverage`.
- Não expandir escopo para sandbox/autonomous ou builtin refusals nesta fatia.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Todos os acceptance criteria cobertos por testes/validação.
- [x] Edge cases tratados.
- [x] Build Release `--no-incremental` limpo e testes focados/regressões verdes.
- [x] Guards `check-spec-status` e `check-docs-parity` verdes.
- [x] Nenhum texto visível, smart judge semantics, PR confinement rule, UI, workflow, env var ou migration alterado fora do escopo.
- [x] Metadata não contém smart reason, PR number, repository, args, paths, comandos, output ou secrets.

**Next action after DoD is complete:** avaliar builtin self-refusal taxonomy ou iniciar canonical execution context conforme o próximo menor incremento de `spec-01`.

## Delivered

Entregue em [PR #1056](https://github.com/afonsoft/OpenWebUiCode/pull/1056) (`feat: classify policy scope denials`, squash merge `68664d9d`), inicialmente empilhado sobre o PR #1054 e integrado após esse merge. Validação local antes do PR: build Release `--no-incremental` limpo e regressão focada 100/100 verde (`AgentLoopAutoChainTests`, `AgentModeE2ETests`, `PrReviewRunNotifierIntegrationTests`, `AutomationHookPrReviewTests`); após a correção test-only dos achados Qodana em `d101d17b`, o teste afetado permaneceu verde. O branch terminou com 27 checks passando, 0 falhas e 2 skips, incluindo `Tests + Coverage Gate (NUnit)` e Qodana limpo; Devin Review reportou ausência de achados. A validação pós-merge final da `main` integrada em `1ddc970ac1dd904fe6f116e0c6e43bd7ba6ec2e3` terminou verde com 26 checks passando, 0 falhas e 1 skip, incluindo testes/cobertura e `Qodana Community for .NET`.

## Open Questions / Pending Ambiguity

- Nenhuma.

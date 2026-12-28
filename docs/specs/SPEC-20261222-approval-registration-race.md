# SPEC-20261222-approval-registration-race

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `approval-registration-race` |
| Type | `Bugfix` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1797982885-approval-registration-race` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** usuário/dono de uma run agentic
**I want** que minha decisão de aprovação/pergunta seja aceita mesmo quando eu clico imediatamente após o evento `approval_asked`/`question_asked`
**So that** uma resposta rápida nunca caia em 404 falso nem deixe a run presa até timeout.

**Problem context:**
`AskToolApprovalAsync`, `PlanExitAsync` e `AskUserAsync` publicam o evento antes de `WaitApprovalAsync` registrar a pendência em `ChatRunApprovals`. Um cliente rápido pode observar o evento e chamar o endpoint de decisão antes do registro; o endpoint retorna 404 embora a pendência esteja prestes a existir. Este é um resíduo técnico confirmado, independente dos blueprints arquiteturais.

## 2. Scope

**In scope:**
- Garantir que a pendência seja registrada antes de qualquer publicação observável de `approval_asked`/`question_asked`.
- Preservar timeout, cancelamento, remember/saved approvals, reject-siblings e payloads de pendência para polling.
- Cobrir os três caminhos que usam `WaitApprovalAsync`: aprovação de tool, `plan_exit` e `ask_user`.
- Testes NUnit unitários do gate e regressão focada.

**Out of scope:**
- Mudança no endpoint HTTP, formato dos eventos SSE/bus, UX/cliente ou payloads.
- Persistência nova de pendências ou recuperação após restart.
- Canonical event taxonomy/envelope, sandbox/outposts/remote execution.
- Mudanças em workflows/CI ou UI.

## 3. Technical Context

**Where the change happens:**
- `src/OpenWebUI.Api/Runs/ChatRunApprovals.cs` — registro/espera/resolução de pendências.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — publicação dos eventos e chamada de `WaitApprovalAsync` nos três gates.
- `tests/OpenWebUI.Api.Tests/ChatRunApprovalsTests.cs` — regressão unitária.
- Testes integrados existentes de aprovação/ask_user devem permanecer verdes.

**Files to read before implementing:**
- `src/OpenWebUI.Api/Runs/ChatRunApprovals.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs`
- `tests/OpenWebUI.Api.Tests/ChatRunApprovalsTests.cs`
- `tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs`

**Files to create or modify:**
```text
.specs/SPEC-20261222-approval-registration-race.md
src/OpenWebUI.Api/Runs/ChatRunApprovals.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
tests/OpenWebUI.Api.Tests/ChatRunApprovalsTests.cs
docs/pt/RECURSOS-AGENTE.md
docs/en/AGENT-FEATURES.md
```

## 4. Requirements

### RF-001: Registro antes da publicação
- **Description:** A entrada pendente em `ChatRunApprovals` deve existir antes que `approval_asked` ou `question_asked` seja publicado no broadcaster/run bus.
- **Rules:** nenhum evento observável pode ser emitido para uma call ainda não registrada; se a publicação falhar/cancelar, a pendência é removida no caminho de saída e não vaza entrada órfã permanente.
- **Input → Output:** call exigindo decisão → pendência registrada → evento publicado → espera.

### RF-002: Decisão rápida não retorna 404 falso
- **Description:** Uma decisão que chegue imediatamente após a publicação deve encontrar a pendência e resolvê-la.
- **Rules:** a resolução continua validando run/chat/call e owner no endpoint; `remember`, persistência e mensagens seguem as regras atuais.
- **Input → Output:** publish + POST de decisão imediato → pending resolvido, sem 404 por janela de registro.

### RF-003: Compatibilidade comportamental
- **Description:** Não alterar semântica de timeout, cancelamento, reject-siblings, ask_user multi-form, plan_exit ou auto-presets.
- **Rules:** calls duplicadas continuam fail-closed; perguntas não são negadas por reject de tool sibling; `PendingAsked`/`PendingChatIds` continuam expondo a pendência durante a espera.
- **Input → Output:** cenários existentes → mesmos resultados, exceto remoção da race.

## 5. API Contract

Sem mudança de API externa. A alteração é interna: o contrato interno de espera passa a garantir registro síncrono antes de devolver a task, permitindo iniciar a espera, publicar o evento e só então aguardar a decisão.

## 6. Acceptance Criteria

- [x] **Given** uma aprovação registrada com publicação posterior **when** a publicação dispara uma decisão imediata **then** `Resolve` retorna true e a espera conclui com a decisão.
- [x] **Given** `approval_asked` de tool **when** o gate executa **then** o pending já existe antes do evento ser publicado.
- [x] **Given** `question_asked` de `ask_user` **when** o gate executa **then** o pending já existe antes do evento ser publicado.
- [x] **Given** `plan_exit` manual **when** o gate executa **then** o pending já existe antes do evento ser publicado.
- [x] **Given** testes existentes de reject-siblings/remember/cancelamento **when** executados **then** permanecem verdes.
- [x] **Given** documentação pt/en **when** inspecionada **then** menciona decisão imediata aceita sem corrida de registro.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Publicação cancelada | ct cancelado durante publish | pendência removida; espera falha fechada |
| Call duplicada | mesmo run/call registrado duas vezes | segunda espera fail-closed, sem substituir a primeira |
| Reject de tool | várias aprovações pendentes | siblings de tool negados; perguntas preservadas |
| Cliente atrasado | polling sem SSE | `PendingAsked` continua retornando o payload enquanto pendente |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests:** adicionar teste unitário que prova a janela de registro e falha antes da alteração.
- [x] **T2 — Registro síncrono:** ajustar `ChatRunApprovals.WaitAsync` para registrar a pendência antes de devolver a task, com limpeza em falha/cancelamento.
- [x] **T3 — Executor:** iniciar a espera antes das publicações dos três gates sem mudar payloads.
- [x] **T4 — Regression/docs:** rodar testes focados/existentes e atualizar documentação operacional pt/en.
- [x] **T5 — Validation/PR:** build Release, regressão focada, guards, PR e CI verdes.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green-refactor; build Release limpo.
- Docs: `check-docs-parity.py` verde.
- Sem migration, UI change, env var ou workflow change.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não introduzir sandbox/outposts/remote execution.
- Não persistir/logar arguments completos nem segredos.
- Não alterar autenticação/autorização do endpoint de decisão.
- Não usar suppressions/NOSONAR/pragma/ExcludeFromCodeCoverage.
- Documentação operacional em pt-BR e en-US.

## 9. Definition of Done

- [x] Pendência registrada antes de qualquer evento de decisão observável.
- [x] Decisão imediata não retorna 404 por janela de registro.
- [x] Timeout/cancelamento/reject-siblings/remember continuam compatíveis.
- [x] Testes novos/atualizados verdes.
- [x] Documentação pt-BR/en-US atualizada.
- [x] CI/review verdes antes do merge.

**Next action after DoD is complete:** archive this SPEC and continue with the next architectural slice.

## Delivered

- Implementação entregue na `main` pelo PR #1019 (commit squash `a3a26ac1`): `ChatRunApprovals.WaitAsync` registra a pendência sincronamente antes de devolver a task, e o executor inicia essa espera antes de publicar `approval_asked`/`question_asked` nos gates de tool, `plan_exit` e `ask_user`.
- Uma decisão imediata agora encontra a pendência registrada e resolve a espera sem 404 falso; calls duplicadas continuam fail-closed, cancelamento/timeout limpa a pendência no caminho de saída, e reject-siblings/remember/polling preservam o comportamento existente.
- Testes adicionados/atualizados em `tests/OpenWebUI.Api.Tests/ChatRunApprovalsTests.cs` e regressão integrada existente; documentação operacional bilíngue atualizada em `docs/pt/RECURSOS-AGENTE.md` e `docs/en/AGENT-FEATURES.md`.
- Validação antes do merge: build Release não incremental limpo, regressão focada 26/26 verde e guards CSS/a11y/i18n/SPEC/docs verdes. Devin Review reportou “No Issues Found” e Qodana ficou verde no PR.
- Validação pós-merge da `main` integrada `3e94ad62` (que contém `a3a26ac1`): 26 checks com sucesso, 0 falhas e 1 skip esperado (`PR test policy`), incluindo `Tests + Coverage Gate (NUnit)`, Qodana, CodeQL, SonarQube, Docker, segurança e validação Blazor.
- Permanecem fora por escopo: mudança de endpoint/UX/payloads, persistência de pendências para restart, canonical event taxonomy/envelope, sandbox/outposts/remote execution e mudanças de workflows/CI.

## Open Questions / Pending Ambiguity

- Nenhuma. O usuário autorizou implementação sequencial dos gaps/resíduos aprovados; sandbox/outposts continuam fora de escopo.

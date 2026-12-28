# SPEC-20261223-pr-review-inline-comments-update

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `pr-review-inline-comments-update` |
| Type | `API` |
| Stack | `.NET 10, C# 14, ASP.NET Core Minimal APIs, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1797985000-pr-review-inline-comments-update` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** dono de um hook `pr-review` já existente
**I want** habilitar, ajustar ou desabilitar inline comments sem recriar o hook nem rotacionar seu signing secret
**So that** hooks legados possam adotar a capacidade entregue em REV-inline sem migração manual de dados.

**Problem context:**
A SPEC de inline comments entregou opt-in apenas no create (`POST /api/v1/hooks`). Hooks `pr-review` criados antes permanecem summary-only porque não há endpoint de update. O residual está documentado na SPEC entregue. Esta fatia é deliberadamente estreita: expõe somente a configuração de inline comments, sem virar um CRUD genérico de hooks.

## 2. Scope

**In scope:**
- Endpoint autenticado `PUT /api/v1/hooks/{id}/inline-comments`, owner-only, substituindo a configuração completa de inline comments.
- Request/response compartilhados em `AutomationContracts.cs`.
- Validação de alvo `pipeline=pr-review` + `provider=github`, caps dentro dos tetos existentes e combinação inválida caps+disabled.
- Persistência dos campos existentes `InlineComments`, `InlineMaxPerReview`, `InlineMaxPerFile`; sem migration.
- Testes de integração NUnit para owner/non-owner, enable/disable, caps inválidos, alvo inválido e JSON malformado.
- Documentação operacional/API em pt-BR e en-US.

**Out of scope:**
- Update genérico de nome, enabled, provider, secret, template, filtros, labels, modelo ou pipeline.
- UI para editar hooks.
- Mudança no comportamento de publicação inline já entregue.
- Migration, rotação de secret, auditoria nova, workflows/CI.
- Inline comments fora de GitHub `pr-review` ou eventos `APPROVE`/`REQUEST_CHANGES`.

## 3. Technical Context

**Where the change happens:**
- `src/OpenWebUI.Api/Endpoints/AutomationHookEndpoints.cs` — rota/validação/persistência owner-only.
- `src/OpenWebUI.Application/Contracts/AutomationContracts.cs` — request do update.
- `tests/OpenWebUI.Api.Tests/AutomationHookPrReviewTests.cs` — regressão de API.
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md` — operação e contrato.
- `docs/pt/api.md`, `docs/en/api.md` — referência de endpoint se o formato resumido exigir detalhe.

**Files to read before implementing:**
- `src/OpenWebUI.Api/Endpoints/AutomationHookEndpoints.cs`
- `src/OpenWebUI.Application/Contracts/AutomationContracts.cs`
- `tests/OpenWebUI.Api.Tests/AutomationHookPrReviewTests.cs`
- `src/OpenWebUI.Infrastructure/Services/PrReviewInlineCommentService.cs`
- `docs/specs/SPEC-20261222-pr-review-inline-comments.md`

**Files to create or modify:**
```text
.specs/SPEC-20261223-pr-review-inline-comments-update.md
src/OpenWebUI.Api/Endpoints/AutomationHookEndpoints.cs
src/OpenWebUI.Application/Contracts/AutomationContracts.cs
tests/OpenWebUI.Api.Tests/AutomationHookPrReviewTests.cs
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
docs/pt/api.md
docs/en/api.md
```

## 4. Requirements

### RF-001: Endpoint owner-only de substituição da configuração inline
- **Description:** `PUT /api/v1/hooks/{id}/inline-comments` substitui a configuração inline completa de um hook do usuário autenticado; `inlineComments` é obrigatório no body.
- **Rules:** usuário não autenticado recebe 401; hook inexistente ou de outro usuário retorna 404; a resposta é o `AutomationHookResponse` atualizado; signing secret e demais campos não são alterados nem expostos.
- **Input → Output:** dono + id + configuração válida → 200 com response persistido.

### RF-002: Apenas hooks GitHub pr-review são elegíveis
- **Description:** O endpoint rejeita hooks que não sejam `pipeline=pr-review` e `provider=github`.
- **Rules:** rejeição retorna 400 e não altera o registro; a validação usa os valores persistidos, não campos enviados pelo cliente.
- **Input → Output:** hook generic/github não-pr-review + config → 400 sem escrita.

### RF-003: Caps e disabled seguem a mesma validação do create
- **Description:** `inlineMaxPerReview`/`inlineMaxPerFile` aceitos somente dentro dos tetos existentes; caps com `inlineComments=false` são inválidos.
- **Rules:** `null` preserva o default seguro; desabilitar limpa caps persistidos; valores fora de faixa retornam 400 sem escrita parcial.
- **Input → Output:** config inválida → 400 e estado anterior intacto; config válida → campos substituídos atomicamente.

### RF-004: Compatibilidade e fail-closed de entrada
- **Description:** JSON malformado, body ausente ou `inlineComments` ausente/nulo não altera o hook; hooks existentes sem chamada ao endpoint permanecem inalterados.
- **Rules:** nenhum disparo ou run é executado no endpoint; nenhum conteúdo untrusted de PR é processado; não há nova persistência nem secret plaintext.
- **Input → Output:** body inválido/incompleto → 400 sem escrita; hook não atualizado → comportamento atual.

## 5. API Contract

`PUT /api/v1/hooks/{id}/inline-comments` — autenticado, owner-only.

Request:
```json
{
  "inlineComments": true,
  "inlineMaxPerReview": 5,
  "inlineMaxPerFile": 2
}
```

Responses:
- `200` — `AutomationHookResponse` atualizado.
- `400` — JSON inválido, `inlineComments` ausente/nulo, hook inelegível, caps fora dos tetos ou caps com inline desabilitado.
- `401` — não autenticado.
- `404` — hook inexistente ou de outro usuário.

## 6. Acceptance Criteria

- [x] **Given** hook `pr-review` existente sem opt-in **when** o dono envia PUT com `inlineComments=true` e caps válidos **then** retorna 200 e os três campos ficam persistidos.
- [x] **Given** hook com inline habilitado **when** o dono envia `inlineComments=false` sem caps **then** retorna 200, desabilita e limpa caps.
- [x] **Given** caps fora dos tetos ou caps com disabled **when** PUT é enviado **then** retorna 400 e o estado anterior permanece.
- [x] **Given** hook de outro usuário ou inexistente **when** PUT é enviado **then** retorna 404 sem vazar existência.
- [x] **Given** hook não `pr-review`/GitHub **when** PUT é enviado **then** retorna 400 sem escrita.
- [x] **Given** JSON malformado ou `inlineComments` ausente **when** PUT é enviado **then** retorna 400 sem escrita.
- [x] **Given** documentação pt/en **when** inspecionada **then** descreve o endpoint e seus erros.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Caps nulos | `inlineComments=true`, caps ausentes | usa defaults seguros persistindo null |
| Hook legado inconsistente | pipeline/provider persistidos divergentes | 400 sem alteração |
| Repetição idempotente | mesma config enviada duas vezes | mesmo estado final, 200 |
| Outros campos no JSON | campos desconhecidos | ignorados pelo contrato, nunca alteram hook |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests:** adicionar testes de integração cobrindo RF-001…RF-004 e confirmar falha por endpoint ausente.
- [x] **T2 — Contract/endpoint:** adicionar request compartilhado e implementar PUT owner-only com validações.
- [x] **T3 — Docs:** documentar contrato/operação em pt-BR e en-US.
- [x] **T4 — Validation/PR:** build Release `--no-incremental`, regressão focada, guards, PR e CI verdes.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green; build Release limpo.
- API: testes `WebApplicationFactory` owner/non-owner e estado persistido.
- Docs: `check-docs-parity.py` verde.
- Sem migration, UI, env var ou workflow change.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não introduzir sandbox/outposts/remote execution.
- Não persistir/logar signing secret, token ou payload de PR.
- Não alterar autenticação/anônimo do endpoint de disparo.
- Não usar suppressions/NOSONAR/pragma/ExcludeFromCodeCoverage.
- Documentação operacional em pt-BR e en-US.

## 9. Definition of Done

- [x] Hook `pr-review` existente pode habilitar/desabilitar inline comments sem recriação.
- [x] Apenas o dono altera; hooks inelegíveis e configs inválidas falham sem escrita parcial.
- [x] Testes novos/atualizados verdes.
- [x] Documentação pt-BR/en-US atualizada.
- [x] CI/review verdes antes do merge.

**Next action after DoD is complete:** archive this SPEC and continue with the next architectural/residual slice.

## Delivered

- Implementação entregue na `main` pelo PR #1020 (commit squash `3e94ad62`): `PUT /api/v1/hooks/{id}/inline-comments` permite ao dono substituir a configuração inline completa de um hook GitHub `pr-review` existente, sem recriar o hook, rotacionar signing secret nem expor campos sensíveis.
- O endpoint valida owner-only/404 opaco, exige `inlineComments` booleano no body, rejeita hooks inelegíveis e aplica os mesmos tetos de caps do create; desabilitar limpa os caps persistidos, e entradas inválidas retornam 400 sem escrita parcial.
- Testes de integração adicionados em `tests/OpenWebUI.Api.Tests/AutomationHookPrReviewTests.cs`; documentação operacional/API bilíngue atualizada em `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md`, `docs/pt/api.md` e `docs/en/api.md`.
- Validação antes do merge: build Release não incremental limpo, regressão focada do fixture 25/25 verde e guards CSS/a11y/i18n/SPEC/docs verdes. Devin Review reportou “No Issues Found” e Qodana ficou verde no PR.
- Validação pós-merge da `main` `3e94ad62`: 26 checks com sucesso, 0 falhas e 1 skip esperado (`PR test policy`), incluindo `Tests + Coverage Gate (NUnit)`, Qodana, CodeQL, SonarQube, Docker, segurança e validação Blazor.
- Permanecem fora por escopo: update genérico de hooks, UI de edição, migration/rotação de secret, mudança na publicação inline já entregue, eventos `APPROVE`/`REQUEST_CHANGES`, inline comments fora de GitHub `pr-review`, sandbox/outposts/remote execution e workflows/CI.

## Open Questions / Pending Ambiguity

- Nenhuma. O usuário autorizou implementação sequencial dos gaps/resíduos aprovados; a fatia é intencionalmente restrita ao residual documentado de update de inline comments.

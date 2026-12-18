# SPEC-20261218-fewer-permission-prompts

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `fewer-permission-prompts` |
| Type | Feature / Agent permissions |
| Stack | .NET 10 / ASP.NET Core / Blazor WASM |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/1797611000-fewer-permission-prompts` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sessão |
| Status | Done |

## 1. User Story

**As a** usuário que aprova repetidamente a mesma classe restrita de tool call
**I want** que o sistema analise minhas decisões e sugira regras de permissão estreitas
**So that** eu reduza prompts repetitivos sem ampliar shell arbitrário, sem bypassar denials e sem perder controle explícito sobre permissões.

## 2. Scope

**In scope:**

- Auditoria durável e estrutural de decisões manuais de aprovação em `ChatRunEvents`, sem migration e sem persistir argumentos brutos/mensagens.
- Serviço determinístico de análise dos últimos N dias, agrupando aprovações manuais por `(action, resource)` derivados de tool + `ArgPattern`.
- Endpoint owner-only `GET /api/v1/permissions/prompt-suggestions` com validação de parâmetros.
- Slash control-plane `/fewer-permission-prompts` read-only exibindo sugestões e evidências no modal efêmero.
- Regras conservadoras de elegibilidade: somente escopos estreitos de escrita por diretório, fetch por host ou delegação por agente; nunca shell/exec, `*`, path root/traversal, pergunta/plan_exit, regra já coberta ou aprovação salva equivalente.
- Testes NUnit/bUnit, documentação EN/PT e i18n nos 8 locales.

**Out of scope:**

- Aplicar/criar automaticamente qualquer regra ou aprovação; v1 é somente sugestão read-only.
- Sugestões para shell/exec, inclusive `python:*`, `bash:*` ou qualquer padrão amplo de comando.
- Reconstrução retroativa de prompts antigos antes da auditoria nova existir.
- LLM, scoring probabilístico, telemetria adicional, migration/schema novo, UI de Settings ou workflow.
- Bypass de admin policy, regra deny do usuário, modo do agente ou preset de aprovação.
- `/goal` real, Ship/Steward ou command maps por subdiretório.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs` — grava evento durável `approval_decision` quando uma pendência real é resolvida.
- `src/OpenWebUI.Api/Endpoints/PermissionEndpoints.cs` — endpoint de sugestões.
- `src/OpenWebUI.Infrastructure/Services/PermissionPromptSuggestionService.cs` — análise/agrupamento determinístico.
- `src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs` — serialização de `max(seq)+insert` entre writers de scopes distintos.
- `src/OpenWebUI.Infrastructure/ChatTools/PermissionRuleset.cs` — porta não-default entra na assinatura de fetch para não ampliar host indevidamente.
- `src/OpenWebUI.Infrastructure/Services/PermissionRuleEvaluator.cs` — aliases `builtin:`/`builtin_` casam a forma canônica documentada das regras.
- `src/OpenWebUI.Application/Contracts/` — contratos do endpoint.
- `src/OpenWebUI.Client/Services/SlashControlCommands.cs`, `ApiService.cs` e `Components/ChatView.razor` — comando/modal.
- `tests/OpenWebUI.Api.Tests/`, `tests/OpenWebUI.Client.Tests/` — testes.
- `docs/en/AGENT-FEATURES.md`, `docs/pt/RECURSOS-AGENTE.md` — documentação.

## 4. Requirements

### RF-001: Auditoria estrutural de decisões manuais

- Quando o endpoint de decisão resolve uma aprovação realmente pendente, persistir evento `approval_decision` em `ChatRunEvents` pelo `RunEventWriter` existente.
- Payload contém somente dados estruturais: `callId`, `tool`, `argPattern`, `approved`, `remember`, `rememberPersist`, `workdir`, `action` e `resource`.
- Não persistir `argumentsJson`, preview de argumentos, mensagem do usuário, secrets ou conteúdo de arquivos; o writer continua aplicando `SecretScrubber` e falha de escrita nunca derruba a decisão/run.
- Não alterar a semântica atual de approve/deny/remember nem persistir auditoria para chamada inexistente/expirada (404), rejeição de validação (400) ou run finalizada (410).

### RF-002: Análise determinística de repetição

- Analisar somente eventos `approval_decision` do próprio usuário dentro da janela solicitada (default 30 dias), no máximo 5.000 eventos recentes.
- Considerar apenas `approved=true`; ignorar malformed JSON, campos ausentes, `ask_user`, `plan_exit` e eventos sem tool/argPattern/resource válidos.
- Agrupar por `(action, resource)` e sugerir quando houver pelo menos 3 aprovações manuais na janela.
- Evidência retornada: `approvalCount`, `distinctWorkdirs`, `firstSeenAt`, `lastSeenAt`; nunca argumentos brutos nem mensagens.
- Ordenar por `approvalCount` desc, `lastSeenAt` desc e aplicar limite validado (default 10, máximo 20).

### RF-003: Elegibilidade conservadora

- Elegíveis somente:
  - `file_write`/`file_edit` com `write:{dir}/**` onde `{dir}` é relativo, não vazio, não root/`.`/`**` e sem traversal;
  - `fetch_url` com `fetch:http(s)://{host}/**` e host válido (incluindo porta não-default quando presente);
  - `delegate_task` com `agent:{name}` simples e limitado.
- Inelegíveis sempre: shell/exec/code interpreter, resources `*`, external directory, MCP/HTTP/python genéricos, perguntas, plan mode, qualquer pattern com traversal ou shape inesperado.
- Não sugerir quando uma regra allow/deny do usuário já cobre o resource ou quando existe `SavedApproval` allow/deny equivalente para `(userId, tool, argPattern)`.
- A sugestão é `effect=allow` com o mesmo `action`/`resource` avaliado pelo runtime; ela nunca remove admin policies nem regras deny mais amplas já existentes.

### RF-004: Endpoint owner-only

- `GET /api/v1/permissions/prompt-suggestions` exige autenticação e analisa apenas o usuário autenticado.
- Query opcional `days` default 30, faixa 1–90; `limit` default 10, faixa 1–20. Valores fora retornam 400.
- Resposta contém `days`, `inspectedDecisions` e lista `suggestions` com a regra sugerida e evidência estrutural.
- Não há endpoint de apply nem efeito colateral de escrita.

### RF-005: Slash command read-only

- `/fewer-permission-prompts` entra no registry do control-plane, nunca vira mensagem/run nem entra no contexto do modelo.
- O modal markdown efêmero lista até o limite retornado, com contagem, regra sugerida (`action`, `resource`, `effect`) e nota explícita de que é somente sugestão/read-only.
- Sem sugestões, exibir estado vazio explicando que a auditoria passa a contar decisões novas.
- O comando não exige chat persistido nem repositório vinculado.

### RF-006: Documentação e i18n

- Documentar EN/PT a finalidade, a janela, o caráter read-only, a ausência de sugestões shell e o fato de que só decisões novas são analisadas.
- Labels/descrições visíveis existem nos 8 locales com paridade validada.

## 5. API Contract

`GET /api/v1/permissions/prompt-suggestions?days=30&limit=10`

```json
{
  "days": 30,
  "inspectedDecisions": 12,
  "suggestions": [
    {
      "action": "edit",
      "resource": "file_write:write:src/**",
      "effect": "allow",
      "tool": "file_write",
      "argPattern": "write:src/**",
      "approvalCount": 4,
      "distinctWorkdirs": 1,
      "firstSeenAt": 1766000000,
      "lastSeenAt": 1766100000
    }
  ]
}
```

Erros: 401 sem autenticação; 400 para `days`/`limit` fora da faixa.

## 6. Acceptance Criteria

- [x] **Given** uma decisão manual resolvida para aprovação pendente, **when** o endpoint conclui, **then** `ChatRunEvents` contém `approval_decision` estrutural sem argumentos brutos/mensagem.
- [x] **Given** 3 aprovações manuais elegíveis do mesmo `(action, resource)` na janela, **when** consulta sugestões, **then** a regra aparece com evidência agregada.
- [x] **Given** aprovações shell/exec, resource `*`, write root/traversal ou shape inválido, **when** consulta sugestões, **then** nada disso é sugerido.
- [x] **Given** regra allow/deny existente ou SavedApproval equivalente, **when** consulta sugestões, **then** o item é omitido.
- [x] **Given** usuário autenticado diferente, **when** consulta o endpoint, **then** nenhum evento de outro usuário aparece.
- [x] **Given** `/fewer-permission-prompts` no composer, **when** executado, **then** abre modal read-only e nenhuma mensagem/run é criada.

## 7. Task Plan

- [x] **T1 — Red análise/auditoria:** testes do agrupamento, filtros conservadores e payload/evento de decisão.
- [x] **T2 — Green análise/auditoria:** implementar serviço e gravação estrutural da decisão.
- [x] **T3 — Red endpoint/slash:** testes do endpoint owner-only/validação e do comando/modal sem run.
- [x] **T4 — Green endpoint/slash:** implementar contrato, endpoint, registry, formatador, client e i18n.
- [x] **T5 — Docs/validação:** docs EN/PT, build/testes, guards e PR.
- [x] **T6 — CI/review/pós-merge:** corrigir findings e verificar CI final.

## 8. Organization Guardrails

- Nunca commit direto em `main`; usar a branch do metadata.
- Não modificar `.github/workflows/` nesta fatia.
- Nunca commitar secrets, `.env`, `webui.db` ou bases SQLite.
- Não usar `--no-verify` ou `--force` sem aprovação explícita.
- Não adicionar suppressions/`NOSONAR`/`ExcludeFromCodeCoverage`.
- Mudanças seguem TDD estrito: teste falhando antes de produção.
- Classes novas em `.razor` exigem regeneração de `tailwind.css`.

## 9. Definition of Done

- [x] RF-001…RF-006 implementados.
- [x] Testes novos/adaptados verdes localmente e no CI.
- [x] Build Release sem warnings.
- [x] Docs EN/PT atualizadas.
- [x] Drift guards aplicáveis verdes, incluindo CSS/a11y/i18n/SPEC.
- [x] Qodana/security/Devin Review sem findings abertos ou com findings triados.
- [x] CI pós-merge da `main` verificado verde.
- [x] SPEC movida para `docs/specs/` com Status `Done` e seção `Delivered` em PR de bookkeeping posterior.

## Delivered

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/928 (merged)
- Correções de compatibilidade/segurança de permissões: https://github.com/afonsoft/OpenWebUiCode/pull/929 e https://github.com/afonsoft/OpenWebUiCode/pull/930 (merged)
- Correção dos achados Qodana pós-merge: https://github.com/afonsoft/OpenWebUiCode/pull/931 (merged)
- Findings de Devin Review das rodadas de permissões foram triados/resolvidos; as revisões finais dos PRs #930/#931 terminaram sem findings.
- CI pós-merge na `main` verificado verde no commit `b0a5b667` (26 passaram / 0 falharam / 1 skipped).

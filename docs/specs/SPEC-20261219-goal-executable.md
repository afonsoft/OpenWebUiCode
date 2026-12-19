# SPEC-20261219-goal-executable

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `goal-executable` |
| Type | Feature / Agent control loop |
| Stack | .NET 10 / ASP.NET Core / built-in agent tools |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/1797691000-goal-executable` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sequência da análise Claude/Devin |
| Status | Done |

## 1. User Story

**As a** usuário que define um objetivo para o agente
**I want** `/goal` e `builtin:goal` com estado executável, limite e auditoria
**So that** o agente não pare cedo demais, mas também não entre em loop autônomo ilimitado nem esconda as continuações do dono.

## 2. Scope

**In scope:**

- Evoluir `builtin:goal` de nota textual para controle de estado por run: definir objetivo ativo, concluir com evidência e consultar estado.
- Interceptar tentativa de parada da run enquanto houver objetivo ativo, injetando instrução de continuação até o limite configurado.
- Auditoria durável em eventos da run para objetivo definido, concluído, continuações e limite atingido.
- Novo `/goal` built-in em modo `build`, com prompt que exige objetivo concreto, uso da tool e evidência final.
- i18n dos 8 locales e documentação EN/PT.

**Out of scope:**

- Juiz externo/LLM separado para avaliar verdade objetiva em v1.
- Execução arbitrária de comandos de verificação declarados pelo usuário.
- Metas persistentes por chat fora da run atual, cron ou retomada automática depois da run terminar.
- Alterar workflows, credenciais ou migrations.

## 3. Technical Context

- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ThinkGoalBuiltinTools.cs` — tool atual apenas registra texto.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — Stop hook atual injeta continuação com teto fixo de 3.
- `src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs` — eventos duráveis append-only da run.
- `src/OpenWebUI.Infrastructure/Services/EngineeringCommandPack.cs` — commands built-in de baixa precedência.
- `tests/OpenWebUI.Api.Tests/ThinkGoalBuiltinToolsTests.cs` e `AgentLoopAutoChainTests.cs` — contratos unitário/integração.

## 4. Requirements

### RF-001: estado executável owner/run-scoped

- `builtin:goal` aceita `action` opcional (`set` default, `complete`, `status`) além do formato legado `{goal}`.
- `set` exige `goal` não vazio (cap 300 chars), grava estado da run com status `active` e `maxContinuations` opcional clampado em 1–5 (default 3); redefinições preservam o contador cumulativo de continuações da run para impedir reset do limite.
- `complete` exige objetivo ativo e `evidence` não vazia (cap 1000 chars), grava status `completed` sem apagar a condição auditada.
- `status` devolve estado estrutural sem alterar nada.
- O estado usa chave da run atual (`r:{runId}:goal.state`); sem `RunId` a tool falha de forma controlada.
- A tool permanece `ApprovalTier.Read` porque altera apenas estado interno de orquestração da própria run, não workspace nem dados do usuário.

### RF-002: parada interceptada com limite

- Quando o loop chega a `end_turn`, antes dos Stop hooks externos, o executor consulta o estado da run.
- Objetivo `active` gera uma continuação: incrementa contador, audita, publica fase visível e injeta instrução `user` exigindo continuar ou concluir com evidência via `goal`.
- Continuações respeitam `maxContinuations`; ao atingir o limite a run pode parar e o limite é auditado.
- Objetivo `completed`, inexistente ou estado inválido não bloqueia parada.
- Stop hooks externos continuam funcionando depois do gate de goal, com o teto independente já existente.

### RF-003: auditoria e transparência

- Adicionar tipo durável `goal` aos eventos da run.
- Payloads registram transição (`active`, `completed`, `continuation`, `limit_reached`), contador, limite, objetivo truncado e evidência truncada quando aplicável.
- Nunca registrar secrets; `RunEventWriter` já faz scrubbing.
- A fase SSE/publicada deixa claro `goal continuation n/m` ou limite atingido.

### RF-004: `/goal` first-class

- `/goal` é built-in de baixa precedência, mode `build`, e preserva `$ARGUMENTS`.
- O prompt exige condição concreta, primeiro `goal` `set`, trabalho até satisfação objetiva, `complete` com evidência e resposta final com evidência/limite.
- Comando não cria shell, merge, auto-chain ilimitado nem bypass de aprovações.
- A execução do command builtin acrescenta `builtin:goal` quando necessário como capability read-only aditiva; isso nunca restringe as tools escolhidas pelo usuário nem amplia agents com allowlist explícita.
- Contagem/catálogo/endpoint/commands docs são atualizados de 9 para 10 builtins.

### RF-005: documentação e descoberta

- Adicionar `chat.cmd_pack_goal` nos 8 locales.
- Documentar EN/PT o fluxo, limites, auditoria e a diferença entre condição executável e garantia de verdade objetiva.
- Não alterar `.github/workflows/`.

## 5. API Contract

`builtin:goal` schema v1:

```json
{
  "action": "set|complete|status",
  "goal": "objective when action=set",
  "evidence": "concrete evidence when action=complete",
  "maxContinuations": 3
}
```

Estado persistido:

```json
{
  "goal": "...",
  "status": "active|completed|limit_reached",
  "continuations": 0,
  "maxContinuations": 3,
  "evidence": null,
  "updatedAt": 123
}
```

Erros de validação retornam texto de tool sem derrubar a run.

## 6. Acceptance Criteria

- [x] **Given** `{goal:"x"}` legado, **when** a tool executa dentro de uma run, **then** o objetivo vira `active` e o resultado estruturado expõe estado/contador.
- [x] **Given** objetivo ativo, **when** `complete` chega sem evidência, **then** a tool recusa sem alterar o estado.
- [x] **Given** objetivo ativo e `end_turn`, **when** a run tenta parar, **then** o executor injeta continuação auditada até o limite.
- [x] **Given** objetivo completado com evidência, **when** a run tenta parar, **then** nenhuma continuação adicional é injetada.
- [x] **Given** contador no limite, **when** a run tenta parar, **then** ela pode parar e existe evento `limit_reached`.
- [x] **Given** `/goal`, **when** commands são listados/expandidos, **then** ele aparece como builtin mode `build` e totaliza 10 commands.
- [x] **Given** docs/i18n, **when** validação roda, **then** paridade das 8 locales e docs EN/PT passam.

## 7. Task Plan

- [x] **T1 — Red tool:** testes de schema/estado/complete/status/erros.
- [x] **T2 — Green tool:** estado ConfigService, eventos e schema.
- [x] **T3 — Red loop/command:** integração de continuação/limite e catálogo `/goal`.
- [x] **T4 — Green loop/command:** gate no executor, command, i18n e docs.
- [x] **T5 — Validation:** build/focused tests/guards, PR, CI/Qodana/review, fixes, merge e pós-merge.

## 8. Organization Guardrails

- Nunca commit direto em `main`; usar a branch do metadata.
- Não modificar `.github/workflows/` nesta fatia.
- Nunca commitar secrets, `.env`, `webui.db` ou bases SQLite.
- Não usar `--no-verify` ou `--force` sem aprovação explícita.
- Não adicionar suppressions/`NOSONAR`/`ExcludeFromCodeCoverage`.
- Mudanças seguem TDD estrito: teste falhando antes de produção.

## 9. Definition of Done

- [x] RF-001…RF-005 implementados.
- [x] Testes novos/adaptados verdes localmente e no CI.
- [x] Build Release sem warnings.
- [x] Docs EN/PT e i18n atualizados.
- [x] Drift guards aplicáveis verdes.
- [x] Qodana/security/Devin Review sem findings abertos ou com findings triados.
- [x] CI pós-merge da `main` verificado verde.
- [x] SPEC movida para `docs/specs/` com Status `Done` e seção `Delivered` em PR de bookkeeping posterior.

## Delivered

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/949 (merged)
- Hardening pós-merge e correção Qodana: https://github.com/afonsoft/OpenWebUiCode/pull/951 (merged)
- Finding de segurança corrigido no PR #951: estado efêmero `r:{runId}:*` deixou de ser exposto na exportação admin de configuração; regressão cobre que objetivos/evidências de runs não vazam como config durável.
- Findings Qodana herdados do merge inicial foram resolvidos no PR #951 sem supressões; `updatedAt` passou a fazer parte dos payloads auditáveis.
- Revisões finais sem findings; Qodana final sem novos problemas.
- CI pós-merge na `main` verificado verde no commit `e130dc9a` (26 passaram / 0 falharam / 1 skipped).

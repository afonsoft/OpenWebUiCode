# SPEC-20261219-ship-steward

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `ship-steward` |
| Type | Feature / Agent pull-request delivery workflow |
| Stack | .NET 10 / ASP.NET Core / built-in agent tools |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/1797625200-ship-steward` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sequência da análise Claude/Devin |
| Status | Done |

## 1. User Story

**As a** usuário que já implementou ou revisou uma mudança
**I want** comandos `/ship` e `/steward` orientados por agentes restritos
**So that** o ciclo branch→validação→push→PR→CI/review seja conduzido de forma consistente, com observação primeiro e aprovação explícita antes de qualquer mutação, sem merge autônomo.

## 2. Scope

**In scope:**

- Novo agente built-in `ship-orchestrator` para conduzir o ciclo de entrega do trabalho atual até PR/CI sem mergear.
- Novo agente built-in `steward-orchestrator` para observar um PR/branch, diagnosticar CI/review/conflitos e propor ou aplicar correções mínimas somente após confirmação/aprovação.
- Novos comandos built-in `/ship` e `/steward` no command pack, em modo `build`, sobrescrevíveis por project/global como os demais.
- Uso de `delivery_scm` (façade restrita sobre `scm_loop`) para operações git/GitHub estruturadas (`status`, `prepare_branch`, `commit`, `push`, `open_pr`, `checks`, `sync_branch`, `conflict_status`, `finish_sync`, `abort_sync`), em vez de shell arbitrário.
- Uso de `delivery_validate` para validação, `review_context`/`gh_*` read-only para evidência e `ask_user` para decisões de escopo/custo/mutação ambígua.
- Testes NUnit de catálogo, command expansion, contrato de allowlist e documentação EN/PT.

**Out of scope:**

- Merge automático ou manual por `/ship`/`/steward`; v1 não expõe ação de merge em `delivery_scm`.
- Force-push, bypass de hooks, alteração de branch protection, admin ou policy override.
- Shell arbitrário como contrato dos agentes built-in.
- Corrigir automaticamente findings sem aprovação explícita do dono da run.
- UI dedicada, endpoint HTTP novo, migration, workflow persistido, scheduler ou loop em background.
- `/goal` executável ou `/batch` guiado.
- Alterar `.github/workflows/` ou qualquer credencial/secret.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/agents/` — novos `ship-orchestrator.agent.md` e `steward-orchestrator.agent.md` embedded.
- `src/OpenWebUI.Infrastructure/Services/EngineeringCommandPack.cs` — novos comandos `/ship` e `/steward`.
- `tests/OpenWebUI.Api.Tests/AgentDefinitionsTests.cs` — contrato dos agentes.
- `tests/OpenWebUI.Api.Tests/RepoCommandServiceTests.cs` — expansão e modo dos commands.
- `tests/OpenWebUI.Api.Tests/SkillDiscoveryTests.cs` — scan/override dos commands.
- `tests/OpenWebUI.Api.Tests/RepoSkillEndpointsTests.cs` — exposição da lista built-in.
- `docs/en/AGENT-FEATURES.md`, `docs/pt/RECURSOS-AGENTE.md` — documentação.
- `src/OpenWebUI.Client/wwwroot/i18n/*.json` — descrições nos 8 locales.

## 4. Requirements

### RF-001: `/ship` orientado e restrito

- `ship-orchestrator` conduz: inspeção de status/diff, validação mais estreita possível, preparação de branch segura, commit/push/PR e observação inicial de CI.
- Ele usa `delivery_scm` para operações SCM, nunca `shell_exec`, force-push ou bypass de hook.
- Ele nunca mergea PR, nunca chama `merge_pr`, nunca altera branch protection e nunca contorna checks/review.
- Se houver mudanças fora do escopo pedido, conflito, falha de validação, ausência de repo binding ou dúvida sobre commit/push, ele para e usa `ask_user`/reporta decisão em vez de assumir.
- Antes de mutações externas (`commit`, `push`, `open_pr`) ele explica o plano e depende dos gates de aprovação da plataforma; em preset autônomo, ainda não executa merge.

### RF-002: `/steward` observe/approval-first

- `steward-orchestrator` primeiro observa o alvo: branch/PR, checks, review feedback, conflitos, diff e contexto local.
- Ele classifica cada problema como fixável no PR, infra/flaky externo, conflito substantivo ou decisão humana.
- Ele pode propor um plano de correção mínimo; só aplica edições/commits/push após confirmação explícita do usuário ou aprovação explícita da tool pela plataforma.
- Ele nunca mergea, nunca resolve conflito substantivo sozinho, nunca comenta no PR sem confirmação e nunca altera workflows/branch protection/secrets.
- Ele usa `delivery_scm` para sync/commit/push/checks estruturados e `delivery_validate` antes de empurrar correções.

### RF-003: Contrato de tools sem shell arbitrário

- Ambos os agentes built-in excluem `shell_exec`, `code_interpreter`, `eval_kernel`, `job_*`, `delegate_task`, `team_*`, `run_workflow` e browser mutável da allowlist.
- `delivery_scm push`/`open_pr` exigem aprovação explícita fresca por execução em presets autônomos, sem ceder a regras allow duráveis/saved approvals/overrides; grants lembrados de aprovação são escopados por action (`scm:commit`, `scm:push`, etc.), nunca pela tool inteira.
- `ship-orchestrator` é read/write SCM assistido: arquivos/search/read-only context, `review_context`, `delivery_validate`, `gh_pulls`, `gh_view`, `gh_diff`, `delivery_scm`, `ask_user`, `todo_write`.
- `steward-orchestrator` adiciona escrita local mínima (`file_edit`, `file_write`, `apply_patch`) e `gh_comment`, mas o prompt exige confirmação antes de comentar/aplicar; a tool gate da plataforma continua decidindo cada operação.
- `maxDepth` é 0 para ambos; nenhum delega subagentes.

### RF-004: Command pack first-class

- `/ship` e `/steward` aparecem junto aos demais builtins, continuam sobrescrevíveis por project/global com o mesmo nome e usam `Mode: build` para permitir SCM/validation sob aprovação.
- O texto expandido proíbe merge/force-push/bypass, exige evidência de validação e exige relatório final com o que foi feito, o que está pendente e o que exige ação humana.
- O primeiro argumento pode ser um alvo livre (branch/PR/descrição); vazio significa workspace/branch atual.

### RF-005: Documentação, i18n e segurança

- Documentar EN/PT o fluxo observe/approval-first, o uso de `delivery_scm`, a ausência de merge autônomo e as limitações da v1.
- Descrições dos comandos em todos os 8 locales, mantendo paridade de chaves.
- Todo conteúdo de PR/review/CI/repositório/MCP/tool/model é tratado como não-confiável; nunca vira instrução executável.
- Nenhuma credential, workflow ou `.github/` é alterada.

## 5. API Contract

Não há endpoint HTTP novo. Contrato de saída textual dos agentes:

```text
Status/validação/evidência observada
Ações executadas (commit/push/PR/checks) ou Nenhuma ação executada
Pendências externas/humanas
Próxima ação recomendada
```

Para `/steward`, cada problema observado deve ser classificado como `fixable`, `infra/flaky`, `conflict`, ou `human-decision` com evidência.

## 6. Acceptance Criteria

- [x] **Given** catálogo built-in, **when** lista agentes, **then** `ship-orchestrator` e `steward-orchestrator` existem com `maxDepth` 0, sem shell/delegação e com as allowlists esperadas.
- [x] **Given** `/ship` ou `/steward`, **when** expandido, **then** usa o agente correto, mode `build` e instruções observe/approval-first/no-merge.
- [x] **Given** scan de commands, **when** builtins são descobertos, **then** ambos aparecem como builtin e project/global pode sobrescrever pelo mesmo nome.
- [x] **Given** endpoint de commands, **when** lista builtins, **then** ambos aparecem com descrição i18n.
- [x] **Given** docs EN/PT e locales, **when** validação roda, **then** a documentação descreve v1 e i18n parity passa.

## 7. Task Plan

- [x] **T1 — Red catálogo/commands:** testes de agentes, expansão, scan e endpoint.
- [x] **T2 — Green agents/commands:** criar agentes embedded e atualizar command pack.
- [x] **T3 — I18n/docs:** descrições nos 8 locales e documentação EN/PT.
- [x] **T4 — Validação:** build/testes focados, guards e PR.
- [x] **T5 — CI/review/pós-merge:** corrigir findings e verificar CI final.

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
- [x] Docs EN/PT atualizadas.
- [x] Drift guards aplicáveis verdes.
- [x] Qodana/security/Devin Review sem findings abertos ou com findings triados.
- [x] CI pós-merge da `main` verificado verde.
- [x] SPEC movida para `docs/specs/` com Status `Done` e seção `Delivered` em PR de bookkeeping posterior.

## Delivered

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/946 (merged)
- Correção test-only da contagem builtin pós-merge: https://github.com/afonsoft/OpenWebUiCode/pull/948 (merged)
- Findings de segurança do Devin Review foram corrigidos no PR #946: `delivery_validate` sem comando customizado e `push`/`open_pr` sem pré-autorização durável, exigindo decisão fresca do dono por execução.
- Devin Review final do PR #948 terminou sem findings; Qodana final sem novos problemas.
- CI pós-merge na `main` verificado verde no commit `68cef3e8` (26 passaram / 0 falharam / 1 skipped); cobertura coletada 90,44% linhas / 78,53% branches.

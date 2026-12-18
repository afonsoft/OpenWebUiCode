# SPEC-20261218-skill-rehydration

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `skill-rehydration` |
| Type | Feature / Agent context |
| Stack | .NET 10 / ASP.NET Core |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/1797601000-skill-rehydration` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sessão |
| Status | Done |

## 1. User Story

**As a** usuário de uma run longa com skills procedurais
**I want** skills carregadas via `builtin:skill` reapresentadas depois da compactação
**So that** o agente continue seguindo convenções/runbooks ativos em vez de perder o conteúdo quando o tool result original é resumido ou podado.

## 2. Scope

**In scope:**

- Extração mecânica e tolerante a falhas dos nomes de skills invocados por `builtin:skill`/`builtin_skill` no trecho compactado.
- Persistência dos nomes no estado de compactação já existente (kv por chat), sem migration nem endpoint novo.
- Reidratação dentro da própria mensagem sintética de resumo (`role=user`) quando `ApplyAsync` projeta a janela compactada, resolvendo as skills ativas no catálogo efetivo atual e injetando corpos limitados sem elevar o conteúdo ao system prompt.
- Respeito aos gates atuais: skill oculta pelo usuário, desabilitada pelo admin, negada por policy ou `autoinvoke:true` não é reidratada por este caminho (`autoinvoke` já entra pelo contributor próprio).
- Limites determinísticos de custo: no máximo 3 skills, 2.000 caracteres por skill e 5.000 caracteres no bloco total; truncamento aponta reload explícito com `builtin:skill`.
- Testes NUnit e documentação EN/PT.

**Out of scope:**

- Tracking de skills injetadas manualmente no composer via `!skill` — v1 não tem proveniência confiável para distinguir corpo de skill de texto do usuário.
- Novo endpoint, migration, mudança de schema, UI administrativa ou workflows.
- Reexecução de tool calls, hooks, scripts ou qualquer conteúdo de skill como comando.
- `/goal` real, Ship/Steward ou mudanças no loop de tools.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs` — extrai nomes de `ToolCallsJson`, preserva no `CompactionState` e reidrata os corpos na projeção da janela compactada.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — passa usuário/workdir efetivos para a projeção da compactação.
- `tests/OpenWebUI.Api.Tests/` — testes de extração, compactação, projeção e gates.
- `docs/en/AGENT-FEATURES.md`, `docs/pt/RECURSOS-AGENTE.md` — documentação.

## 4. Requirements

### RF-001: Extração mecânica de skills ativas

- Varre `ToolCallsJson` das mensagens do trecho compactado e reconhece chamadas cuja função normalize para `skill` nas formas `skill`, `builtin:skill` ou `builtin_skill`.
- Parseia o shape OpenAI `{function:{name,arguments}}`; `arguments` pode ser string JSON ou objeto. Malformado é ignorado sem falhar a compactação.
- Extrai `name` não vazio e trimado; nomes acima de 128 caracteres são descartados (nunca truncados para colidir com outra skill). Deduplica case-insensitive preservando ordem de primeira ocorrência e limita o snapshot interno a 16 nomes.
- Não executa nem interpreta o conteúdo da skill.

### RF-002: Persistência no estado de compactação

- `CompactionState` passa a carregar os nomes extraídos; estados antigos sem o campo permanecem compatíveis.
- Tanto compactação síncrona quanto resumo em background aplicado na fronteira preservam os nomes.
- Não há escrita separada antes da aplicação da compactação.

### RF-003: Reidratação na janela compactada

- `ApplyAsync` só reidrata quando o estado aplicado é válido para a contagem atual (`cutoff > 0`, dentro do range e com resumo), ou seja, quando a janela realmente vira `[resumo] + tail`.
- O conteúdo vai dentro da mensagem sintética de resumo `role=user`, não no system prompt, preservando o nível de confiança de contexto/tool result e evitando escalada de privilégio.
- Resolve o catálogo efetivo do workdir atual; skills `autoinvoke` são ignoradas aqui para evitar duplicação.
- Aplica gates de usuário/admin/policy atuais antes de injetar.
- Injeta no máximo 3 skills, 2.000 caracteres por corpo e 5.000 caracteres no bloco total; corpo truncado recebe marcador orientando reload por `builtin:skill`.
- Ausência de skill, erro de scan ou catálogo vazio nunca falha a run; apenas omite a seção.

### RF-004: Segurança e custo

- A reidratação é texto de instrução procedural, nunca executável; não altera permissões, hooks, trust ou ToolIds.
- Não persiste corpos no kv — apenas nomes — para evitar crescimento de estado e para respeitar a versão/visibilidade atual da skill.
- Skills negadas/indisponíveis são omitidas silenciosamente do prompt; a compactação em si nunca falha por isso.

### RF-005: Documentação

- Documentação EN/PT explica que `builtin:skill` é recuperado após compactação, os limites e a exclusão de `!skill` manual no v1.

## 5. API Contract

Nenhum endpoint/contrato externo novo. Apenas comportamento interno da projeção compactada e formato backward-compatible do kv interno de compactação.

## 6. Acceptance Criteria

- [x] **Given** histórico com `builtin_skill` chamando `{"name":"repo-rules"}`, **when** compacta e aplica, **then** a mensagem sintética de resumo contém o corpo atual de `repo-rules` dentro dos limites, sem entrar no system prompt.
- [x] **Given** chamada malformada ou arguments inválidos, **when** compacta, **then** a compactação continua e a entrada inválida é ignorada.
- [x] **Given** skill oculta, admin-disabled, policy-denied ou `autoinvoke`, **when** reidrata, **then** ela não é duplicada/injetada por este caminho.
- [x] **Given** mais de 3 skills ou corpo longo, **when** reidrata, **then** aplica caps determinísticos e marcador de truncamento.
- [x] **Given** chat sem compactação válida para a janela, **when** aplica a projeção, **then** nenhuma seção de reidratação aparece.

## 7. Task Plan

- [x] **T1 — Red extração/estado:** testes de parsing e preservação dos nomes na compactação.
- [x] **T2 — Green extração/estado:** implementar extração e estado backward-compatible.
- [x] **T3 — Red projeção:** testes de reidratação, gates, caps e janela inválida.
- [x] **T4 — Green projeção:** implementar reidratação na janela e passar contexto efetivo no executor.
- [x] **T5 — Docs/validação:** docs EN/PT, build/testes focados, guards e PR.
- [x] **T6 — CI/review/pós-merge:** corrigir findings e verificar CI final.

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

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/924 (merged)
- Correção dos achados Qodana: https://github.com/afonsoft/OpenWebUiCode/pull/925 (merged)
- Devin Review dos PRs #924/#925 concluído sem findings.
- CI pós-merge na `main` verificado verde no commit `b9a9b51d` (26 passaram / 0 falharam / 1 skipped).


# SPEC-20261218-slash-conversation

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `slash-conversation` |
| Type | Feature / Frontend |
| Stack | .NET 10 / Blazor WASM |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/1797594300-slash-conversation` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sessão |
| Status | Done |

## 1. User Story

**As a** usuário do chat agente
**I want** comandos `/ask` e `/btw` para perguntas one-shot que não viram mensagem persistente nem run
**So that** eu possa consultar o modelo lateralmente sem poluir o contexto principal, sem alterar modo/workspace e sem pagar tokens de histórico desnecessário.

## 2. Scope

**In scope:**

- Registry client-side separado para slash conversation commands: `/ask` e `/btw`.
- `/ask <pergunta>` usa contexto recente da conversa ativa, com limites determinísticos.
- `/btw <pergunta>` envia somente a pergunta lateral, sem histórico do chat.
- Ambos chamam o endpoint SSE de completion existente sem `ToolIds`, portanto sem capacidade de mutação de workspace e com custo/latência deterministicamente limitados à completion.
- Resposta aparece em output modal efêmero, igual ao slash control-plane; nada é persistido como mensagem/run.
- Testes unitários/componentes e documentação EN/PT.

**Out of scope:**

- Novo endpoint servidor, subagente real, fork persistido ou ferramentas read-only server-side.
- Streaming token-a-token dentro do modal; v1 agrega e exibe ao final.
- `/goal` real, Ship/Steward ou mudanças no executor de runs.
- Mudanças de workflows `.github/workflows/`, schema/migrations ou endpoints.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Client/Services/SlashConversationCommands.cs` — novo registry/parsing/c construção de requests.
- `src/OpenWebUI.Client/Components/ChatView.razor` — autocomplete, interceptação antes do envio normal, execução SSE e output efêmero.
- `src/OpenWebUI.Client/wwwroot/i18n/*.json` — descrições/estados localizados.
- `tests/OpenWebUI.Client.Tests/` — testes do helper e do componente.
- `docs/en/AGENT-FEATURES.md`, `docs/pt/RECURSOS-AGENTE.md` — documentação.

## 4. Requirements

### RF-001: Registry e autocomplete

- `/ask` e `/btw` aparecem nas sugestões slash com source própria e descrição i18n.
- Parsing exige comando exato no início do texto e argumentos não vazios para executar.

### RF-002: `/ask` com contexto limitado

- Constrói request com system instruction read-only, até 12 mensagens recentes user/assistant e no máximo 24.000 caracteres de histórico.
- Seleciona mensagens da mais recente para a mais antiga sem exceder os limites; mensagens vazias ou de sistema do transcript local não entram.
- A pergunta atual é sempre a última mensagem user.

### RF-003: `/btw` sem histórico

- Constrói request com system instruction de pergunta lateral efêmera e somente a pergunta como user message.
- Não inclui mensagens do chat, anexos, mentions nem tool ids.

### RF-004: Execução efêmera e segurança

- Ambos usam `ChatStreamService.StreamCompletionAsync` com `Stream=true` e `ToolIds=null`.
- Nenhuma mensagem é adicionada ao transcript local, nenhum POST de chat message/run é feito e o modo/preset do chat não muda.
- O composer é limpo quando o comando é consumido. Pergunta vazia vira aviso localizado e não chama o modelo.
- Falha do provider vira toast de erro e não deixa resposta parcial como se fosse sucesso.

### RF-005: Output e documentação

- O modal efêmero mostra um estado de consulta e, ao final, a resposta markdown agregada.
- Documentação EN/PT explica a diferença: `/ask` carrega contexto recente limitado; `/btw` não carrega histórico; ambos não persistem mensagem nem executam tools.

## 5. API Contract

Nenhum endpoint/contrato servidor novo. O client usa `POST /api/chat/completions` já existente.

## 6. Acceptance Criteria

- [x] **Given** `/ask qual é o resumo?` num chat com histórico, **when** enviado, **then** o request SSE inclui histórico recente limitado e pergunta, sem `ToolIds`, e nenhum POST de mensagem/run ocorre.
- [x] **Given** `/btw pergunta lateral`, **when** enviado, **then** o request SSE contém apenas system + pergunta e nenhum histórico do chat.
- [x] **Given** `/ask` sem pergunta, **when** enviado, **then** nenhuma chamada HTTP de completion acontece.
- [x] **Given** resposta SSE válida, **when** concluída, **then** o modal efêmero exibe o texto agregado.
- [x] **Given** autocomplete, **when** usuário digita `/as` ou `/bt`, **then** os comandos correspondentes aparecem com descrição localizada.

## 7. Task Plan

- [x] **T1 — Red helper:** testes de parsing, autocomplete registry e construção `/ask`/`/btw`.
- [x] **T2 — Green helper:** implementar `SlashConversationCommands`.
- [x] **T3 — Red componente:** testes de envio digitado, SSE mockado, ausência de run e pergunta vazia.
- [x] **T4 — Green componente:** integrar ChatView/i18n.
- [x] **T5 — Docs/validação:** docs EN/PT, build/testes, drift guards e PR.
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

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/921 (merged)
- Correção dos achados Qodana dos testes: https://github.com/afonsoft/OpenWebUiCode/pull/922 (merged)
- Devin Review dos PRs #921/#922 concluído sem findings.
- CI pós-merge na `main` verificado verde no commit `1b5c8bab` (26 passaram / 0 falharam / 1 skipped).

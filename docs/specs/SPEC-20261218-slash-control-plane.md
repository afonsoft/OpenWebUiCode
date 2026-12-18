# SPEC-20261218-slash-control-plane

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `slash-control-plane` |
| Type | Feature / Frontend / API |
| Stack | .NET 10 / Blazor WASM / ASP.NET Core |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/1797578765-slash-control-plane` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sessão |
| Status | Done |

## 1. User Story

**As a** usuário do chat agente
**I want** comandos slash de controle e transparência que mostrem contexto, uso, modo, permissões, hooks, tasks, diff e checkpoints sem virar mensagem para o modelo
**So that** eu consiga inspecionar o estado do agente rapidamente, sem poluir o contexto nem gastar tokens.

**Problem context:**
A análise Claude/Devin aprovada pelo usuário identificou que o OpenWebUiCode já possui as capacidades subjacentes, mas o composer só expõe `/plan`, `/build`, `/code`, `/chat`, `/compact` e `/loop`. Hoje o usuário precisa caçar essas informações em painéis ou endpoints. Esta fatia implementa o primeiro control-plane de slash commands: registry explícito, help/autocomplete e uma leva read-only de comandos de transparência.

## 2. Scope

**In scope:**

- Registry client-side único de builtins de controle, com nome, descrição i18n e tipo.
- Autocomplete usando o registry para `/help`, `/context`, `/usage`, `/model`, `/mode`, `/permissions`, `/hooks`, `/tasks`, `/diff`, `/rewind`.
- Execução read-only desses comandos antes de criar run/mensagem.
- Output em modal markdown efêmero, copiável, fechável por Esc/backdrop/botão; nada é persistido no chat nem entra no contexto do modelo.
- `/help` lista comandos e uso básico.
- Resumo read-only de contexto/modo/modelo local, uso mensal/chat, regras de permissão/aprovações, hooks e trust, task lists, diff da run ativa/mais recente e checkpoints existentes.
- Wrapper tipado do endpoint existente de hooks para compartilhar contrato server/client.
- Testes client/unit, testes de integração API para contrato de hooks quando alterado, i18n nos 8 locales e documentação EN/PT.

**Out of scope:**

- Mutar modelo/modo/permissões/hooks/checkpoints pelos comandos.
- Revert de checkpoint por `/rewind` (o comando só lista/orienta; revert continua na UI existente com confirmação).
- Registry server-side dinâmico, comandos customizados de controle por repo, execução de prompts ou novas ações destrutivas.
- `/ask`, `/btw`, `/goal`, `/verify`, `/review`, `/ship` ou `/steward`.
- Mudanças em workflows `.github/workflows/` ou schema/migrations.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Client/Services/RepoSlashCommands.cs` — registry/builtins/autocomplete.
- Novo serviço client de comandos de controle/formatadores puros.
- `src/OpenWebUI.Client/Components/ChatView.razor` — interceptar comandos digitados/selecionados antes do envio e abrir output efêmero.
- Novo modal client para markdown efêmero.
- `src/OpenWebUI.Client/Services/ApiService.cs` — wrappers de runs/hooks já existentes no backend.
- `src/OpenWebUI.Application/Contracts/WorkspaceFileContracts.cs` ou contrato específico — resposta tipada de hooks.
- `src/OpenWebUI.Api/Endpoints/HookEndpoints.cs` — usar o contrato tipado sem mudar shape/semântica.
- `src/OpenWebUI.Client/wwwroot/i18n/*.json` — chaves dos 8 locales.

**Files to read before implementing:**

- `CLAUDE.md`, `.claude/rules/`
- `src/OpenWebUI.Client/Services/RepoSlashCommands.cs`
- `src/OpenWebUI.Client/Components/ChatView.razor`
- `src/OpenWebUI.Client/Services/ApiService.cs`
- `src/OpenWebUI.Api/Endpoints/HookEndpoints.cs`
- `src/OpenWebUI.Api/Endpoints/UsageEndpoints.cs`
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs`
- `tests/OpenWebUI.Client.Tests/RepoSlashCommandsTests.cs`
- `tests/OpenWebUI.Api.Tests/HookEndpointTests.cs` ou fixture equivalente

**Files to create or modify:**

```text
.specs/SPEC-20261218-slash-control-plane.md
src/OpenWebUI.Client/Services/RepoSlashCommands.cs
src/OpenWebUI.Client/Services/SlashControlCommands.cs (novo)
src/OpenWebUI.Client/Components/SlashControlOutputModal.razor (novo)
src/OpenWebUI.Client/Components/ChatView.razor
src/OpenWebUI.Client/Services/ApiService.cs
src/OpenWebUI.Application/Contracts/WorkspaceFileContracts.cs (ou HookContracts.cs novo)
src/OpenWebUI.Api/Endpoints/HookEndpoints.cs
src/OpenWebUI.Client/wwwroot/i18n/{en-US,pt-BR,es-ES,fr-FR,de-DE,it-IT,ja-JP,zh-CN}.json
tests/OpenWebUI.Client.Tests/RepoSlashCommandsTests.cs
tests/OpenWebUI.Client.Tests/SlashControlCommandsTests.cs (novo)
tests/OpenWebUI.Client.Tests/SlashControlOutputModalTests.cs (novo, se viável)
tests/OpenWebUI.Api.Tests/HookEndpointTests.cs (ou fixture existente)
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

## 4. Requirements

### RF-001: Registry único de comandos de controle

- **Description:** comandos builtin de controle devem ser declarados em um registry único e reutilizado por autocomplete/help/execução.
- **Rules:** nomes lowercase estáveis; `/code` permanece alias de `/build`; comandos de repo/MCP/prompts continuam funcionando; conflito de nome mantém precedência atual de builtins.
- **Input → Output:** prefixo digitado → sugestões builtin + fontes existentes, sem duplicar comandos.

### RF-002: Execução antes da run

- **Description:** comandos de controle digitados ou selecionados são consumidos pelo client antes de persistir mensagem/criar run.
- **Rules:** comando reconhecido nunca entra no histórico do modelo; composer é limpo; args inesperados não executam ação destrutiva; em playground sem chat persistido, comandos que dependem de chat mostram erro claro; `/help`, `/model` e `/mode` funcionam sem chat.
- **Input → Output:** `/usage` + Enter → composer limpo + modal de uso; nenhuma mensagem user/assistant é adicionada.

### RF-003: Output efêmero em markdown

- **Description:** saída deve aparecer em modal markdown copiável e acessível.
- **Rules:** renderizar pelo pipeline markdown existente; não persistir conteúdo; fechar por Esc/backdrop/botão; output de erro também é efêmero ou toast localizado; conteúdo potencialmente grande deve ser resumido/truncado com indicação.
- **Input → Output:** dados das APIs → markdown estruturado com seções/tabelas curtas.

### RF-004: `/help`

- **Description:** listar os comandos builtin de controle e ações existentes com uso básico.
- **Rules:** vem do mesmo registry do autocomplete; inclui comandos de modo/compact/loop e a leva de transparência; texto localizado.
- **Input → Output:** `/help` → markdown com tabela comando/descrição.

### RF-005: Comandos de transparência read-only

- **Description:** implementar `/context`, `/usage`, `/model`, `/mode`, `/permissions`, `/hooks`, `/tasks`, `/diff`, `/rewind` como inspeção read-only.
- **Rules:**
  - `/context`: estado local da conversa/run, modo, preset, modelo, contagem de mensagens carregadas e vínculo de chat/repo quando disponível.
  - `/usage`: uso do chat quando houver chat persistido + uso mensal do usuário/cap quando disponível.
  - `/model`: modelo efetivo atual, incluindo referência Fusion quando aplicável, sem alterar seleção.
  - `/mode`: modo agente e preset de aprovação atuais, sem alterar estado.
  - `/permissions`: regras e aprovações duráveis existentes, sem expor secrets.
  - `/hooks`: hooks resolvidos e flags trusted/userConfig/scope, usando contrato tipado; comando/command truncado se necessário.
  - `/tasks`: último snapshot de task lists do chat; vazio explicado quando não houver.
  - `/diff`: resumo git da run ativa ou mais recente do chat; sem run/chat mostra erro claro.
  - `/rewind`: checkpoints disponíveis; informa que revert continua exigindo ação confirmada na UI.
- **Input → Output:** chamada de API existente → resumo markdown; falha/404 → erro localizado sem run.

### RF-006: Contrato tipado de hooks

- **Description:** a resposta de `GET /api/v1/workspace/repo/hooks` deve ter contrato compartilhado server/client.
- **Rules:** shape JSON permanece compatível com os campos atuais; filtros de admin/trust não mudam; nenhum secret é adicionado; teste de integração confirma campos essenciais.
- **Input → Output:** GET hooks → array tipado com event/matcher/type/command/timeout/source/trustHash/trusted/trustScope/userConfig.

### RF-007: i18n, docs e guardrails de UI

- **Description:** todos os textos estáticos novos devem ter chaves nos 8 locales e documentação EN/PT.
- **Rules:** seguir padrão `L.T`/`L[key]`; regenerar `tailwind.css` após alterar `.razor`; drift guards CSS/a11y/i18n verdes; docs explicam que a v1 é read-only e efêmera.

**Business rules / invariants:**

- Comandos de controle nunca entram no contexto do modelo nem criam run.
- Nenhum comando v1 muta estado, executa hook, reverte checkpoint ou altera permissão.
- Dados exibidos continuam sujeitos aos mesmos controles de auth/ownership dos endpoints existentes.
- Secrets nunca são exibidos; outputs grandes são resumidos/truncados.

## 5. API Contract

Nenhum endpoint novo é necessário.

Contrato tipado do endpoint existente:

**GET `/api/v1/workspace/repo/hooks?chatId={id}`** — autenticado.

```json
[
  {
    "event": "PreToolUse",
    "matcher": "shell_exec",
    "type": "command",
    "command": "./check.sh",
    "timeoutSeconds": 60,
    "source": ".openwebui/hooks.json",
    "trustHash": "sha256...",
    "trusted": true,
    "trustScope": "repo:path",
    "userConfig": false
  }
]
```

Erros permanecem os existentes: 401 sem autenticação; hooks da conta do servidor só aparecem para admin.

## 6. Acceptance Criteria

- [x] **Given** `/` no composer, **when** o usuário digita `us`, **then** `/usage` aparece no autocomplete com descrição localizada.
- [x] **Given** `/help`, **when** enviado, **then** abre modal com tabela dos comandos e nenhuma mensagem/run é criada.
- [x] **Given** `/usage` num chat persistido, **when** enviado, **then** o modal mostra totais do chat e do mês/cap quando disponíveis.
- [x] **Given** `/model` ou `/mode`, **when** enviado sem chat, **then** mostra estado local sem erro de chat ausente.
- [x] **Given** `/permissions`, **when** enviado, **then** lista regras/aprovações sem expor valores sensíveis.
- [x] **Given** `/hooks`, **when** enviado com repo vinculado, **then** mostra hooks e estado trusted/userConfig; sem repo mostra mensagem clara.
- [x] **Given** `/tasks` sem snapshots, **when** enviado, **then** informa vazio sem falhar.
- [x] **Given** `/diff` com run ativa/recente, **when** enviado, **then** mostra branch/base/added/removed/arquivos; sem run mostra erro claro.
- [x] **Given** `/rewind`, **when** enviado, **then** lista checkpoints e informa que não reverte automaticamente.
- [x] **Given** qualquer comando de controle reconhecido, **when** enviado, **then** o histórico do chat não recebe mensagem de usuário nem assistant.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Prefixo parecido | `/usagestats` | não é tratado como `/usage`; segue fluxo normal/prompt de repo |
| Args extras | `/diff abc` | comando ainda é read-only; args ignorados ou help inline, nunca ação destrutiva |
| Playground | `/usage` | erro claro de dependência de chat persistido |
| Falha transitória de API | `/tasks` | toast/modal de erro; composer limpo; nenhuma run |
| Output grande | muitas hooks/tasks/files | resumo truncado com contagem total |

## 7. Task Plan (agent execution)

- [x] **T1 — Red registry/parser/formatters:** testes falhando de autocomplete/registry, parsing exato e formatadores markdown.
- [x] **T2 — Green registry/parser/formatters:** implementar serviço puro e contratos/formatadores.
- [x] **T3 — Red API/modal:** testes falhando do contrato tipado de hooks e renderização do modal efêmero.
- [x] **T4 — Green API/modal:** contrato compartilhado, wrappers client e modal acessível.
- [x] **T5 — Integração ChatView:** autocomplete, seleção, interceptação no envio e carregamento dos dados por comando.
- [x] **T6 — i18n/docs/guards:** 8 locales, documentação EN/PT, Tailwind/drift guards.
- [x] **T7 — Validação/PR:** build, testes focados, suíte ampla/CI/review/pós-merge.

**7.1 Validation strategy**

| Type / Stack | Required evidence |
|---|---|
| **Client/.NET** | Unit tests do registry/parser/formatters; bUnit ou testes equivalentes do modal; build Release limpo. |
| **API** | Integration test do shape/segurança do endpoint de hooks quando tipado; nenhum endpoint novo. |
| **UI/i18n** | Drift guards CSS/a11y/i18n; Tailwind regenerado; revisão visual se necessário. |
| **Segurança** | Teste prova que comando reconhecido não vira mensagem/run; docs/testes sem secrets. |

## 8. Organization Guardrails

- Nunca commit direto em `main`; usar a branch do metadata.
- Não modificar `.github/workflows/`.
- Não commitar secrets reais; exemplos usam sentinelas fictícias.
- Não usar suppressions nem reduzir gates.
- Mudança `.razor` exige regeneração de `tailwind.css` e drift guards.
- Comandos v1 são read-only; qualquer mutação futura exige SPEC separada e confirmação.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Acceptance criteria cobertos por testes passando.
- [x] Edge cases tratados.
- [x] Build/testes focados verdes e guards limpos.
- [x] Documentação EN/PT atualizada.
- [x] Nenhum secret/conteúdo sensível em outputs, logs, testes ou docs.
- [x] PR aberto e CI/review acompanhados.

## Open Questions / Pending Ambiguity

Nenhuma bloqueante. O usuário aprovou a implementação sequencial das recomendações com “Aprovado, pode implementar”. Esta SPEC escolhe conscientemente uma v1 read-only/client-side porque os dados já existem em endpoints autenticados; um registry server-side dinâmico e comandos mutáveis ficam para evolução posterior.


## Delivered

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/913 (merged)
- CI pós-merge na `main` verificado verde no commit `f2383676`.

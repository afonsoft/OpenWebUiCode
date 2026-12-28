# Implementation Plan: subagent-parallel-workspace

Fonte da verdade: `.specs/SPEC-20261228-subagent-parallel-workspace.md` (`Status: Draft` no momento desta escrita).  
Escopo decidido: implementação completa em uma única entrega futura, sem MVP reduzido.

## Overview

Construir o workspace multi-agente do chat: thread principal + até 3 painéis de conversa de sub-agentes, resumo consolidado na thread principal, máquina canônica de 10 estados, snapshot/stream estrutural no backend, ações de lifecycle, artifacts, retry e síntese final gerada por LLM. A implementação deve reutilizar a infraestrutura já existente de `Chat`, `ChatRun`, `delegate_task`, SSE por run, artifacts e lifecycle, evitando múltiplas instâncias do componente monolítico `ChatView`.

## Architecture Decisions

- **Workspace dedicado, não vários `ChatView`:** `ChatPage` montará `SubagentWorkspaceShell`; a thread principal continua usando `ChatView`, mas os painéis filhos serão componentes leves dedicados.
- **Estado canônico server-side:** backend projeta `SubagentCanonicalStatus` a partir de `ChatRun.Status`, eventos `phase/run_state` e pendências de approval/question. O cliente não inventa uma segunda máquina divergente.
- **Dois tipos de stream:** stream estrutural agregado por chat pai para status/progresso/artifacts/síntese; SSE individual por run somente nos painéis visíveis para transcript/content deltas.
- **Artifacts existentes:** síntese final e evidências usam `RunArtifact`; nenhuma migration é planejada inicialmente.
- **Retry como nova run na mesma child chat:** preserva `ParentRunId` lógico, constraints e permissões, reconstruindo histórico atual em vez de repetir transcript antigo.
- **Layout adaptativo deterministicamente:** `>=1600px` até 3 painéis; `1280–1599px` até 2; `900–1279px` 1 painel + abas; `<900px` abas principais.
- **Persistência local apenas para preferência visual:** layout/pin/foco são preferências de UI; estado de execução nunca é persistido apenas no navegador.

## Dependency Graph

```text
Contratos/DTOs Application
    │
    ├── Projeção backend + snapshot
    │       │
    │       ├── SSE estrutural do workspace
    │       ├── Retry de run terminal
    │       └── Síntese final por LLM/artifact
    │
    └── Cliente API/state compartilhado
            │
            ├── Reducer/projeção de stream de run filha
            ├── Shell/layout/responsivo/overflow
            ├── Resumo/detalhe/síntese na thread principal
            └── Painéis de conversa/interações/lifecycle
```

Os contratos e a projeção backend precisam ser definidos antes da UI. Sidebar/i18n/acessibilidade entram depois que os componentes principais existirem.

## Sub-agent Orchestration Strategy

A implementação futura deve seguir `subagent-driven-development`:

1. **Controlador principal:** o agente principal lê este plano e a SPEC uma única vez, extrai o texto completo da tarefa atual e mantém `tasks/todo.md` atualizado como quadro de execução.
2. **Um implementer por vez:** nunca despachar implementer subagents em paralelo, porque backend/cliente compartilham contratos e vários arquivos comuns (`ApiService`, `ChatView`, endpoints, i18n).
3. **Fresh context:** cada tarefa usa um implementer subagent novo, com prompt contendo: objetivo, trecho da SPEC relevante, arquivos a ler, arquivos permitidos/prováveis, comandos de verificação e restrições.
4. **Revisão em dois estágios por tarefa:**
   - primeiro `spec reviewer` verifica conformidade com SPEC/aceite, sem revisar estilo;
   - somente depois de spec compliance aprovada, `code quality reviewer` revisa qualidade, segurança, simplicidade e aderência ao repositório.
5. **Loop de correção:** se qualquer reviewer encontrar problema, o implementer corrige e o reviewer correspondente reavalia antes de passar para a próxima tarefa.
6. **Sem pausa entre tarefas:** o controlador não pergunta “posso continuar?”; só para em blocker real, ambiguidade que impeça progresso ou conclusão total.
7. **Checkpoints explícitos:** após T03, T07 e T11 o controlador executa build/testes/drift guards e registra evidências em `tasks/todo.md`.
8. **Revisão final integrada:** depois de todas as tarefas, um reviewer final examina a implementação inteira contra a SPEC e outro examina qualidade/segurança do diff completo.
9. **Nenhuma implementação nesta sessão documental:** este plano só será executado após aprovação explícita da SPEC.

### Tabela operacional para o agente principal

| Papel | Quando usar | Perfil sugerido |
| --- | --- | --- |
| Implementer | uma tarefa por vez, sequencial | `subagent_general` |
| Spec reviewer | imediatamente após implementer reportar DONE | `subagent_explore` |
| Code quality reviewer | somente após spec reviewer aprovar | `subagent_explore` |
| Final implementation reviewer | após T14, antes de PR final | `subagent_explore` |

## Task List

### Phase 1: Contratos e projeção backend

#### Task 1: Contratos do workspace e máquina canônica de estados

**Description:** Criar os DTOs/contratos em `OpenWebUI.Application` e o projetor puro que converte status/fase/pendências em `SubagentCanonicalStatus`, incluindo agregação de contadores e precedência terminal/attenção.

**Acceptance criteria:**
- [ ] Contratos cobrem snapshot, item de sub-agente, consolidação, síntese e eventos estruturais da SPEC.
- [ ] Máquina implementa os 10 estados e precedência definidos na SPEC.
- [ ] Testes cobrem pelo menos: queued→waiting, running+analyzing→deciding, running+running_tool→running, pending approval/question→awaiting_input, paused/stopped/failed/interrupted/completed.

**Verification:**
- [ ] `dotnet test tests/OpenWebUI.Api.Tests --filter SubagentWorkspaceProjection` passa.
- [ ] `dotnet build OpenWebUI.slnx --configuration Release` passa.

**Dependencies:** None

**Files likely touched:**
- `src/OpenWebUI.Application/Contracts/SubagentWorkspaceContracts.cs`
- `src/OpenWebUI.Api/Runs/SubagentWorkspaceProjection.cs` (ou Infrastructure, conforme padrão encontrado)
- `tests/OpenWebUI.Api.Tests/SubagentWorkspaceProjectionTests.cs`

**Estimated scope:** M

#### Task 2: Snapshot owner-scoped do workspace

**Description:** Implementar `GET /api/v1/chats/{chatId}/subagents/workspace` com query owner-scoped de chats filhos/run atual, artifacts compactos, pendências recuperadas e consolidação.

**Acceptance criteria:**
- [ ] Endpoint retorna todos os sub-agentes diretos ordenados deterministicamente.
- [ ] Inclui no máximo 5 artifacts recentes por sub-agente, sem conteúdo completo.
- [ ] Retorna 404 para chat inexistente/de outro usuário e não vaza existência.
- [ ] Consolidação calcula `needs_attention`, `completed` e `completed_with_errors` conforme invariantes.

**Verification:**
- [ ] Testes de endpoint/projeção passam.
- [ ] Build Release passa.

**Dependencies:** Task 1

**Files likely touched:**
- `src/OpenWebUI.Api/Endpoints/SubagentWorkspaceEndpoints.cs`
- `src/OpenWebUI.Api/Runs/SubagentWorkspaceService.cs`
- `src/OpenWebUI.Api/Program.cs`
- `tests/OpenWebUI.Api.Tests/SubagentWorkspaceEndpointsTests.cs`

**Estimated scope:** M

#### Task 3: Stream estrutural SSE do workspace

**Description:** Implementar stream `GET /api/v1/chats/{chatId}/subagents/events` com seq monotônico, snapshot inicial, replay por `lastSeq`, heartbeat e eventos estruturais sem content deltas/tool output bruto.

**Acceptance criteria:**
- [ ] Primeiro evento é `workspace_snapshot`.
- [ ] Eventos obrigatórios da SPEC existem e são owner-scoped.
- [ ] Replay/lastSeq funciona e eventos antigos não são reaplicados indevidamente.
- [ ] Payloads não contêm transcript completo, tool output bruto ou secrets.

**Verification:**
- [ ] Testes de stream/replay passam.
- [ ] Build Release passa.

**Dependencies:** Task 2

**Files likely touched:**
- `src/OpenWebUI.Api/Endpoints/SubagentWorkspaceEndpoints.cs`
- `src/OpenWebUI.Api/Runs/SubagentWorkspaceBroadcaster.cs`
- `src/OpenWebUI.Infrastructure/Services/ChatRunBroadcaster.cs` (somente se reutilização exigir ajuste)
- `tests/OpenWebUI.Api.Tests/SubagentWorkspaceEventsTests.cs`

**Estimated scope:** M

### Checkpoint: After Tasks 1-3

- [ ] `dotnet test tests/OpenWebUI.Api.Tests` passa.
- [ ] `dotnet build OpenWebUI.slnx --configuration Release` passa.
- [ ] Snapshot/stream não expõem dados cross-user em testes.
- [ ] Spec reviewer e code quality reviewer aprovaram as três tarefas.

### Phase 2: Lifecycle avançado e síntese backend

#### Task 4: Endpoint de retry de run terminal

**Description:** Implementar `POST /api/v1/chats/{chatId}/runs/{runId}/retry` criando nova run na mesma child chat, preservando vínculo e constraints, com histórico reconstruído do estado atual.

**Acceptance criteria:**
- [ ] Retry permitido apenas para `failed`, `stopped` ou `interrupted`.
- [ ] Retorna `409` para run ativa/completed e para corrida inválida.
- [ ] Nova run preserva `ParentRunId` original e registra `retryOfRunId` em metadata segura.
- [ ] Não amplia model/tools/approval/isolation/depth.

**Verification:**
- [ ] Testes `SubagentRetryTests` passam.
- [ ] Build Release passa.

**Dependencies:** Task 2

**Files likely touched:**
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs`
- `src/OpenWebUI.Api/Runs/ChatRunControlService.cs` ou serviço equivalente
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` (somente extração/reuso de lógica existente)
- `tests/OpenWebUI.Api.Tests/SubagentRetryTests.cs`

**Estimated scope:** M

#### Task 5: Serviço de síntese final por LLM

**Description:** Implementar geração de síntese final por LLM adicional quando todos os sub-agentes diretos estiverem terminais, persistindo Markdown como artifact versionado no chat pai e expondo estado no snapshot.

**Acceptance criteria:**
- [ ] Geração é idempotente para a mesma composição terminal de runs.
- [ ] Artifact contém seções exigidas: visão geral, resultados, convergências, divergências, pendências, próximos passos.
- [ ] Falha de provider produz status/erro estrutural e fallback determinístico, sem valor enlatado enganoso.
- [ ] Prompt não inclui secrets/tool outputs brutos/transcripts completos desnecessários.

**Verification:**
- [ ] Testes `SubagentSynthesisTests` passam com provider fake.
- [ ] Build Release passa.

**Dependencies:** Tasks 2 e 4

**Files likely touched:**
- `src/OpenWebUI.Api/Runs/SubagentSynthesisService.cs`
- `src/OpenWebUI.Api/Endpoints/SubagentWorkspaceEndpoints.cs`
- `src/OpenWebUI.Api/Program.cs`
- `tests/OpenWebUI.Api.Tests/SubagentSynthesisTests.cs`

**Estimated scope:** M

#### Task 6: Endpoint manual de regeneração da síntese

**Description:** Implementar `POST /api/v1/chats/{chatId}/subagents/synthesis` com idempotência enquanto pendente e versionamento explícito em regeneração forçada.

**Acceptance criteria:**
- [ ] Chamada com geração pendente retorna estado atual sem duplicar trabalho.
- [ ] `force=true` cria nova versão de artifact quando já existir síntese pronta.
- [ ] Owner scoping e erros genéricos seguem a SPEC.

**Verification:**
- [ ] Testes de endpoint passam.
- [ ] Build Release passa.

**Dependencies:** Task 5

**Files likely touched:**
- `src/OpenWebUI.Api/Endpoints/SubagentWorkspaceEndpoints.cs`
- `src/OpenWebUI.Api/Runs/SubagentSynthesisService.cs`
- `tests/OpenWebUI.Api.Tests/SubagentSynthesisTests.cs`

**Estimated scope:** S

### Checkpoint: After Tasks 4-6

- [ ] `dotnet test tests/OpenWebUI.Api.Tests` passa.
- [ ] `dotnet build OpenWebUI.slnx --configuration Release` passa.
- [ ] Retry e síntese possuem cobertura de erros/owner scoping/idempotência.
- [ ] Spec reviewer e code quality reviewer aprovaram.

### Phase 3: Estado cliente e shell do workspace

#### Task 7: DTOs cliente, ApiService e `SubagentWorkspaceState`

**Description:** Criar modelos cliente, métodos `ApiService` para snapshot/stream/ações e serviço central `SubagentWorkspaceState` com layout, slots visíveis, pin, focus request, reconexão e cache de preferências.

**Acceptance criteria:**
- [ ] Cliente carrega snapshot antes de montar painéis e descarta eventos antigos por seq.
- [ ] Estado central expõe contadores/status agregado/síntese e seleção de até 3 slots.
- [ ] Preferência de layout persiste localmente e abertura automática respeita escolha manual.
- [ ] Nenhum transcript completo passa pelo stream estrutural.

**Verification:**
- [ ] `dotnet build src/OpenWebUI.Client` passa.
- [ ] Smoke manual com API local mostra snapshot carregado no console/estado.

**Dependencies:** Tasks 1-3

**Files likely touched:**
- `src/OpenWebUI.Client/Services/SubagentWorkspaceState.cs`
- `src/OpenWebUI.Client/Services/SubagentWorkspaceModels.cs` (ou contratos compartilhados)
- `src/OpenWebUI.Client/Services/ApiService.cs`
- `src/OpenWebUI.Client/Program.cs`

**Estimated scope:** M

#### Task 8: Reducer compartilhado de stream de run filha

**Description:** Extrair/criar `RunStreamEventReducer` e `SubagentRunProjection` para transformar eventos SSE tipados em estado renderizável reutilizável pelos painéis, sem duplicar a lógica monolítica de `ChatView`.

**Acceptance criteria:**
- [ ] Reducer trata delta, reasoning, tool call/result, phase, approval/question, tasks e erro.
- [ ] Projeção por sub-agente preserva rascunho/scroll e permite attach/detach independente.
- [ ] `ChatView` não é instanciado nos painéis filhos.

**Verification:**
- [ ] Build cliente passa.
- [ ] Teste/smoke com SSE local mostra eventos aplicados no estado do painel.

**Dependencies:** Task 7

**Files likely touched:**
- `src/OpenWebUI.Client/Services/RunStreamEventReducer.cs`
- `src/OpenWebUI.Client/Services/SubagentRunProjection.cs`
- `src/OpenWebUI.Client/Services/ChatStreamService.cs` (somente extração/reuso)
- `src/OpenWebUI.Client/Components/ChatView.razor` (somente integração mínima, se necessário)

**Estimated scope:** M

#### Task 9: Shell responsivo, overflow e controle de layout

**Description:** Implementar `SubagentWorkspaceShell`, `SubagentSplitViewport`, `SubagentOverflowBar` e integração em `ChatPage`, cobrindo abertura automática, breakpoints, pin/focus, minimização e modo foco.

**Acceptance criteria:**
- [ ] Layout segue os 4 breakpoints da SPEC sem scroll horizontal indesejado.
- [ ] Máximo 3 painéis completos montados; overflow traz item oculto para slot visível.
- [ ] Alternância `1+3`, `1+1`, `Somente Principal` preserva rascunhos/scroll/streams.
- [ ] Empty state sem sub-agentes mantém layout atual.

**Verification:**
- [ ] Build cliente passa.
- [ ] Drift guard CSS passa após regenerar Tailwind.
- [ ] Evidência visual manual em 1920/1366/1024/390px.

**Dependencies:** Tasks 7-8

**Files likely touched:**
- `src/OpenWebUI.Client/Pages/ChatPage.razor`
- `src/OpenWebUI.Client/Components/SubagentWorkspaceShell.razor`
- `src/OpenWebUI.Client/Components/SubagentSplitViewport.razor`
- `src/OpenWebUI.Client/Components/SubagentOverflowBar.razor`
- `src/OpenWebUI.Client/wwwroot/css/tailwind.css` (gerado)

**Estimated scope:** L

### Checkpoint: After Tasks 7-9

- [ ] `dotnet build OpenWebUI.slnx --configuration Release` passa.
- [ ] `python3 tools/check-css-classes.py` passa.
- [ ] Layout básico abre/fecha com chat fake/local e não monta >3 painéis.
- [ ] Spec reviewer e code quality reviewer aprovaram.

### Phase 4: UI funcional de acompanhamento

#### Task 10: Cartão consolidado e detalhes expansíveis na thread principal

**Description:** Implementar `SubagentsSummaryCard`, `SubagentStatusBadge`, `SubagentDetailAccordionList` e bloco de síntese dentro da thread principal, integrados ao estado central.

**Acceptance criteria:**
- [ ] Cartão único exibe progresso segmentado, contadores e foco rápido sem duplicar instâncias.
- [ ] Accordion mostra escopo, estado, tempo, resumo, erro/pendência, artifacts e ações conforme RF-004.
- [ ] Atualizações não resetam expansão/seleção.
- [ ] Bloco de síntese mostra pending/ready/fallback/regenerar conforme estado.

**Verification:**
- [ ] Build cliente passa.
- [ ] Drift guards CSS/a11y passam.
- [ ] Smoke visual/manual mostra contadores atualizando.

**Dependencies:** Task 9

**Files likely touched:**
- `src/OpenWebUI.Client/Components/ChatView.razor`
- `src/OpenWebUI.Client/Components/SubagentsSummaryCard.razor`
- `src/OpenWebUI.Client/Components/SubagentDetailAccordionList.razor`
- `src/OpenWebUI.Client/Components/SubagentStatusBadge.razor`
- `src/OpenWebUI.Client/Components/SubagentSynthesisBlock.razor`

**Estimated scope:** M

#### Task 11: Painel de conversa do sub-agente — transcript, streaming e composer

**Description:** Implementar `SubagentConversationPane`, `SubagentPaneHeader`, `SubagentMessageStream` e `SubagentPromptComposer` com carregamento paginado, SSE individual, auto-scroll inteligente e envio de instruções.

**Acceptance criteria:**
- [ ] Painel exibe transcript paginado sem quebrar tool groups e anexa SSE da run ativa.
- [ ] Composer escolhe steer/queue/new message conforme estado e bloqueia envio vazio/duplicado.
- [ ] `awaiting_input` destaca pendência e prioriza resposta/aprovação.
- [ ] Auto-scroll só acompanha se usuário estiver no final; caso contrário mostra botão de novas mensagens.

**Verification:**
- [ ] Build cliente passa.
- [ ] Smoke manual com sub-agente real/fake mostra streaming e envio de instrução.

**Dependencies:** Tasks 8-10

**Files likely touched:**
- `src/OpenWebUI.Client/Components/SubagentConversationPane.razor`
- `src/OpenWebUI.Client/Components/SubagentPaneHeader.razor`
- `src/OpenWebUI.Client/Components/SubagentMessageStream.razor`
- `src/OpenWebUI.Client/Components/SubagentPromptComposer.razor`

**Estimated scope:** L

#### Task 12: Ações de lifecycle e artifacts nos painéis/detalhes

**Description:** Implementar pause/resume/stop/retry nos cabeçalhos e accordions, confirmação inline de stop, strip de artifacts por sub-agente e abertura segura de artifacts existentes.

**Acceptance criteria:**
- [ ] Pause/resume/stop usam endpoints existentes e refletem estado canônico sem reload.
- [ ] Retry aparece apenas para `failed`, `stopped`, `interrupted` e cria nova run conforme backend.
- [ ] Stop exige confirmação inline e não afeta outros sub-agentes.
- [ ] Artifacts aparecem sem conteúdo bruto inseguro e atualizam via eventos estruturais.

**Verification:**
- [ ] Build cliente passa.
- [ ] Testes backend de retry continuam verdes.
- [ ] Smoke manual das ações contra API local.

**Dependencies:** Tasks 4-6 e 11

**Files likely touched:**
- `src/OpenWebUI.Client/Components/SubagentPaneHeader.razor`
- `src/OpenWebUI.Client/Components/SubagentDetailAccordionList.razor`
- `src/OpenWebUI.Client/Components/SubagentArtifactsStrip.razor`
- `src/OpenWebUI.Client/Components/RunArtifactsPanel.razor` (adapter/reuso, se necessário)
- `src/OpenWebUI.Client/Services/ApiService.cs`

**Estimated scope:** M

### Checkpoint: After Tasks 10-12

- [ ] `dotnet build OpenWebUI.slnx --configuration Release` passa.
- [ ] `dotnet test tests/OpenWebUI.Api.Tests` passa.
- [ ] `python3 tools/check-css-classes.py` e `python3 tools/check-form-a11y.py` passam.
- [ ] Fluxo principal end-to-end funciona: delegar → acompanhar → responder → concluir → síntese.
- [ ] Spec reviewer e code quality reviewer aprovaram.

### Phase 5: Consistência, acessibilidade e entrega

#### Task 13: Sincronização da sidebar e i18n completo

**Description:** Ajustar sidebar/runs console para consumir status canônico suficiente e adicionar todas as novas strings nos 8 locales com paridade.

**Acceptance criteria:**
- [ ] Sidebar não diverge do painel/resumo para o mesmo sub-agente/run.
- [ ] Todos os textos novos possuem chaves i18n; nenhum texto hardcoded novo.
- [ ] Paridade dos 8 locales passa no drift guard.

**Verification:**
- [ ] `python3 tools/check-i18n-parity.py` passa.
- [ ] Build cliente passa.

**Dependencies:** Tasks 10-12

**Files likely touched:**
- `src/OpenWebUI.Client/Components/Sidebar.razor`
- `src/OpenWebUI.Client/wwwroot/i18n/de-DE.json`
- `src/OpenWebUI.Client/wwwroot/i18n/en-US.json`
- `src/OpenWebUI.Client/wwwroot/i18n/es-ES.json`
- `src/OpenWebUI.Client/wwwroot/i18n/fr-FR.json`
- `src/OpenWebUI.Client/wwwroot/i18n/it-IT.json`
- `src/OpenWebUI.Client/wwwroot/i18n/ja-JP.json`
- `src/OpenWebUI.Client/wwwroot/i18n/pt-BR.json`
- `src/OpenWebUI.Client/wwwroot/i18n/zh-CN.json`

**Estimated scope:** M (muitos arquivos, mas mudança mecânica)

#### Task 14: Acessibilidade, responsividade e polish final

**Description:** Implementar/validar atalhos `Alt+0..3`, `Esc`, aria-live, foco visível, contraste, labels, tooltips e comportamento nos 4 breakpoints.

**Acceptance criteria:**
- [ ] Todos os controles interativos têm nome acessível.
- [ ] Mudanças críticas anunciadas via aria-live sem flood de cronômetro.
- [ ] Não há scroll horizontal indesejado nos breakpoints exigidos.
- [ ] Contraste e foco visível atendem WCAG 2.1 AA dentro do tema atual.

**Verification:**
- [ ] `python3 tools/check-form-a11y.py` passa.
- [ ] Evidência visual/manual em 1920/1366/1024/390px anexada ao PR.
- [ ] Build/testes verdes.

**Dependencies:** Tasks 9-13

**Files likely touched:**
- `src/OpenWebUI.Client/Components/SubagentWorkspaceShell.razor`
- `src/OpenWebUI.Client/Components/SubagentConversationPane.razor`
- `src/OpenWebUI.Client/Components/SubagentsSummaryCard.razor`
- `src/OpenWebUI.Client/wwwroot/css/tailwind.css` (gerado)

**Estimated scope:** M

#### Task 15: Documentação pt/en e verificação integrada final

**Description:** Atualizar documentação de usuário/operação em pt-BR/en-US, executar verificação completa e preparar evidências para PR.

**Acceptance criteria:**
- [ ] `docs/pt/RECURSOS-AGENTE.md` e `docs/en/AGENT-FEATURES.md` documentam workspace, ações, estados e limitações.
- [ ] Build/testes/drift guards/documentação passam.
- [ ] Checklist da SPEC é revisado e lacunas são corrigidas ou explicitamente reportadas.

**Verification:**
- [ ] `python3 tools/check-docs-parity.py` passa.
- [ ] `python3 tools/check-spec-status.py` passa.
- [ ] `dotnet test tests/OpenWebUI.Api.Tests` passa.
- [ ] `dotnet build OpenWebUI.slnx --configuration Release` passa.

**Dependencies:** Task 14

**Files likely touched:**
- `docs/pt/RECURSOS-AGENTE.md`
- `docs/en/AGENT-FEATURES.md`
- `.specs/SPEC-20261228-subagent-parallel-workspace.md` (somente status/DoD quando apropriado)
- `tasks/todo.md`

**Estimated scope:** S

### Checkpoint: Complete

- [ ] Todos os RFs/INVs implementados ou desvio explicitamente aprovado pelo usuário.
- [ ] Todos os BDD/edge cases cobertos por testes ou evidência manual.
- [ ] Reviewer final de conformidade com SPEC aprova.
- [ ] Reviewer final de qualidade/segurança aprova.
- [ ] PR final pronto com screenshots e test plan.

## Risks and Mitigations

| Risk | Impact | Mitigation |
| --- | --- | --- |
| `ChatView` monolítico dificulta extração do streaming | High | Criar reducer novo incrementalmente; não tentar reutilizar `ChatView` inteiro nos painéis |
| Status canônico divergir por dados insuficientes | High | Projeção server-side única + testes de matriz de estados + seq/timestamp em eventos |
| SSE agregado vazar conteúdo sensível ou escalar mal | High | Apenas eventos estruturais; transcript permanece no SSE individual owner-scoped |
| Retry repetir contexto antigo ou ampliar permissões | High | Reusar lógica de continuação existente; testes de constraints/owner scoping |
| Síntese LLM custosa/duplicada | Medium | Idempotência por composição terminal; artifact versionado; prompt limitado a resumos |
| Layout `1+3` inviável em desktop comum | Medium | Breakpoints determinísticos e modo foco/overflow; evidência visual obrigatória |
| Muitos sub-agentes degradarem performance | Medium | Máximo 3 painéis montados, transcripts paginados, tool groups colapsados |
| i18n/docs parciais quebrarem drift guards | Low | Atualizar todos os locales e docs em tarefas dedicadas antes do checkpoint final |

## Open Questions

- Nenhuma pergunta bloqueante registrada. Se discovery provar necessidade de migration, pausar a tarefa afetada e atualizar a SPEC antes de implementar.

# SPEC-20261228-subagent-parallel-workspace

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `subagent-parallel-workspace` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `OpenWebUiCode` |
| Branch | `feature/devin-20261228-subagent-execution-screen` |
| Ticket | `será criado após aprovação via create-issues` |
| Status | `Approved` |

## 1. User Story

**As a** engenheiro de software ou tech lead operando uma conversa principal que delega trabalho a sub-agentes no OpenWebUI .NET  
**I want** visualizar a thread principal e até 3 conversas de sub-agentes lado a lado, com resumo consolidado, estados sincronizados, artefatos, ações de lifecycle e síntese final  
**So that** eu acompanhe execuções paralelas sem trocar de chat, intervenha rapidamente quando um sub-agente aguardar entrada ou falhar, e consuma uma consolidação final confiável sem perder o contexto da orquestração.

### Contexto do problema

As capturas `01.png` e `02.png` fornecidas pelo usuário mostram o comportamento desejado no Devin Cloud: uma sessão pai cria várias sessões filhas e o operador acompanha execução/awaiting instructions na navegação e na conversa principal. A proposta de referência colada pelo usuário descreve um workspace `1 + 3`, cartão consolidado, detalhe por sub-agente, síntese final e uma máquina de estados unificada.

A análise do repositório mostra que parte da fundação já existe, mas a experiência ainda é fragmentada:

1. `delegate_task` já cria chat filho e run filha com vínculo `Chat.ParentChatId`/`ChatRun.ParentRunId`.
2. A sidebar já mostra chats filhos aninhados e uma seção de runs ativas, mas são duas superfícies separadas e com status apenas coarse.
3. `ToolCallCard` já incorpora `SubConversationPanel` abaixo de uma chamada `delegate_task`, porém é uma visão estática/condensada, sem streaming, composer, ações ou comparação paralela.
4. `ChatView` já consome SSE de UMA run por vez e implementa retry de attach/polling fallback, pause/resume/stop, approvals/questions, tasks, artifacts e workspace panel.
5. O backend já possui endpoints owner-scoped de runs, steer, pause/resume/stop, artifacts first-class e lifecycle interno via `subagent_manage`, mas não existe uma projeção consolidada de workspace por chat pai nem stream estrutural agregado.
6. Não existe hoje uma fonte única de estado visual para sub-agentes. Estados derivados como “aguardando aprovação/pergunta”, “decidindo”, “executando tool”, “pausado” e “interrompido” não aparecem de forma consistente em sidebar, thread principal e conversa filha.

### Decisões de produto confirmadas com o usuário

- A referência do Devin Cloud será **adaptada** ao modelo real deste repositório (`Chat`, `ChatRun`, `delegate_task`), não copiada literalmente.
- A máquina de estados terá **10 estados canônicos**, incluindo `paused` e `interrupted` além dos 8 estados da referência.
- O escopo será implementado completo, incluindo layout paralelo, interações, retry, artifacts e síntese final. **Ajuste aprovado em 2027-01-01:** a entrega é fatiada em múltiplos PRs pequenos (projeção/contratos → snapshot → stream → retry/síntese → cliente), conforme a preferência operacional do repositório — a redação anterior de "uma única entrega" referia-se ao escopo total da feature, não a um único PR/branch.
- Enviar instrução, pausar, retomar, parar/cancelar e reexecutar são obrigatórios.
- A síntese final será gerada por **chamada LLM adicional**, com fallback determinístico quando a geração falhar.
- O workspace paralelo abre **automaticamente** quando há sub-agente ativo/recente, com controle do usuário e preferência persistida.

## 2. Scope

### In scope

- Workspace multi-agente na rota de chat (`/c/{chatId}`): thread principal à esquerda e até 3 painéis de conversa de sub-agentes à direita em desktop amplo.
- Abertura automática do workspace quando o chat possuir ao menos um sub-agente ativo ou terminal recente, com alternância de layout `1+3`, `1+1` e `Somente Principal` e persistência local da preferência.
- Overflow para mais de 3 sub-agentes com paginação/seleção, pin de prioridade e indicadores de atenção para itens fora da janela visível.
- Cartão estruturado na thread principal com resumo consolidado, progresso segmentado, contadores por estado, ação de foco rápido e detalhe expansível por sub-agente.
- Painel de conversa por sub-agente com transcript paginado/streaming, tool calls condensadas, approvals/questions, artifacts, composer direto e auto-scroll inteligente.
- Ações owner-scoped de lifecycle: enviar instrução (nova mensagem ou steer/queue), pausar, retomar, parar/cancelar e reexecutar run terminal elegível.
- Máquina de 10 estados canônicos compartilhada entre sidebar, cartão consolidado, detalhes, cabeçalhos dos painéis e APIs de projeção.
- Endpoint de snapshot consolidado e stream estrutural SSE por chat pai, sem duplicar transcript/content de alta frequência.
- Integração com artifacts first-class existentes (`RunArtifacts`) e exposição de evidências por sub-agente.
- Síntese final consolidada gerada por LLM adicional, persistida como artifact versionado no chat pai, com fallback determinístico e opção de regenerar.
- Responsividade em desktop ultra-wide, desktop padrão, tablet/laptop e mobile; acessibilidade WCAG 2.1 AA; i18n nos 8 locales.
- Testes de backend para projeção, endpoints, retry e síntese; drift guards e validações do cliente.

### Out of scope

- Alterar a semântica principal de `delegate_task`, profundidade máxima, matriz de isolamento ou engine de orquestração de LLM.
- IDE/editor inline completo dentro dos painéis de sub-agentes.
- Exibir netos (sub-agentes de sub-agentes) como colunas adicionais no grid; netos continuam navegáveis dentro do transcript do sub-agente pai.
- Colaboração multiusuário em tempo real, compartilhamento público ou permissões cross-user.
- Streaming agregado de conteúdo completo de todos os sub-agentes pelo endpoint estrutural do workspace; transcripts continuam usando o SSE individual por run.
- Mudanças em billing/ACUs, políticas de permissão de repositório ou workflows GitHub.
- Nova migration obrigatória. A implementação deve preferir os campos/artifacts/eventos existentes; se discovery provar que uma migration é indispensável, a SPEC precisa ser atualizada antes de codificá-la.

## 3. Technical Context

### Mapeamento de domínio

| Conceito da referência Devin Cloud | Conceito real neste repositório |
| --- | --- |
| Parent session | `Chat` pai (`Chat.Id`) |
| Child/Devin session | `Chat` filho (`Chat.ParentChatId`) |
| Execução da child session | `ChatRun` filha (`ChatRun.ParentRunId`) |
| Created N sessions | Uma ou mais tool calls `delegate_task` no chat/run pai |
| Waiting/deciding/running/awaiting input | Projeção derivada de `ChatRun.Status`, eventos `phase`, `run_state` e gates `approval_gate_opened` pendentes |
| Artifact/evidence | `RunArtifact` existente, mais links internos para transcript/diff |
| Cancel | `ChatRunStatus.Stopped` via endpoint `stop` existente |

### Estado atual relevante

- `src/OpenWebUI.Client/Pages/ChatPage.razor` renderiza apenas `<ChatView ChatId>`.
- `src/OpenWebUI.Client/Components/ChatView.razor` é o shell monolítico da conversa principal e já gerencia streaming, attach, pause/resume/stop, approvals, tasks e workspace panel.
- `src/OpenWebUI.Client/Components/SubConversationPanel.razor` embute uma thread filha estática e condensada.
- `src/OpenWebUI.Client/Components/RunActivityFeed.razor` e `ToolCallCard.razor` já renderizam tool calls/results e links para child transcript.
- `src/OpenWebUI.Client/Services/ChatStreamService.cs` já suporta enqueue, attach SSE tipado, polling fallback, approvals, pause/resume/stop e steer.
- `src/OpenWebUI.Client/Services/RealtimeService.cs` recebe `run.completed` via SignalR, mas não cobre mudanças de fase/status em tempo real.
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs` expõe endpoints de runs, stream SSE, events fallback, approvals, steer, pause/resume/stop.
- `src/OpenWebUI.Api/Endpoints/ChatEndpoints.cs` expõe `GET /api/v1/chats/{id}/children` e hierarquia de chats.
- `src/OpenWebUI.Api/Endpoints/ArtifactEndpoints.cs` e `src/OpenWebUI.Client/Components/RunArtifactsPanel.razor` já implementam artifacts first-class.
- `src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs` grava eventos append-only com seq monotônico por run, incluindo `phase`, `run_state` e `approval_gate_opened`.
- `src/OpenWebUI.Infrastructure/Services/ChatRunBroadcaster.cs` já implementa fan-out SSE com backlog por run e pode inspirar o broadcaster estrutural do workspace.

### Arquitetura proposta

A implementação deve evitar instanciar múltiplos `ChatView` completos. `ChatView` é grande, acoplado à rota e possui estado global de composer/workspace. Em vez disso:

1. `ChatPage` passa a renderizar um `SubagentWorkspaceShell` para chats persistidos.
2. `SubagentWorkspaceShell` renderiza a thread principal (`ChatView`) em uma coluna e um `SubagentSplitViewport` dedicado na área direita.
3. Um serviço cliente `SubagentWorkspaceState` centraliza snapshot, stream estrutural, seleção de slots, layout, pin, focus requests e reconexão.
4. `ChatView` recebe uma integração estreita para renderizar `SubagentsSummaryCard` na thread principal sem duplicar estado: o componente lê o mesmo `SubagentWorkspaceState`.
5. `SubagentConversationPane` implementa uma conversa filha dedicada, reutilizando componentes menores (`MessageBubble`, `RunActivityFeed`, `ToolCallCard`, artifact UI) e um redutor client-side compartilhado para eventos SSE.
6. O backend expõe uma projeção de workspace e eventos estruturais. O conteúdo completo da conversa de cada sub-agente continua trafegando pelos endpoints/SSE já existentes da run filha.

#### Wireframe conceitual adaptado

```text
+--------------------------------------------------------------------------------------------------+
| Topbar do chat principal                                                                         |
+----------+--------------------------------------+------------------------------------------------+
| Sidebar  | THREAD PRINCIPAL                     | SUB-AGENTS                                     |
|          |                                      | [Overflow/tabs quando N > 3]                   |
| Pai      | [Sticky/inline: RESUMO SUB-AGENTS]   +----------------+---------------+---------------+
|  ↳ Sub1  |  status agregado | progresso         | Sub-Agent #1   | Sub-Agent #2  | Sub-Agent #3  |
|  ↳ Sub2  |  contadores      | foco rápido       | header status  | header status | header status |
|  ↳ Sub3  |  detalhes expansíveis por sub-agent  +----------------+---------------+---------------+
|          |                                      | transcript     | transcript    | transcript    |
|          | [mensagens do orquestrador]          | tools compact. | tools compact.| tools compact.|
|          |                                      | approval/input | approval/input| approval/input|
|          | [Síntese Final Consolidada]          | artifacts      | artifacts     | artifacts     |
|          |                                      +----------------+---------------+---------------+
|          | [composer principal]                 | composer sub1  | composer sub2 | composer sub3 |
+----------+--------------------------------------+----------------+---------------+---------------+
```

Quando o workspace paralelo estiver ativo, o workspace panel tradicional da thread principal não deve competir por largura persistente em telas estreitas: ele permanece disponível no modo `Somente Principal` ou como drawer/overlay conforme breakpoint.

### Hierarquia de componentes cliente

- `SubagentWorkspaceShell`
  - `ChatView` (thread principal existente)
    - `SubagentsSummaryCard`
      - `SubagentStatusBadge`
      - `SubagentDetailAccordionList`
      - `SubagentSynthesisBlock`
  - `SubagentSplitViewport`
    - `SubagentOverflowBar`
    - `SubagentConversationPane` (máximo 3 instâncias montadas)
      - `SubagentPaneHeader`
      - `SubagentMessageStream`
      - `SubagentPromptComposer`
      - `SubagentArtifactsStrip`

Serviços/modelos cliente novos:

- `SubagentWorkspaceState` — snapshot, stream estrutural, seleção/pin/layout, focus requests, reconexão.
- `SubagentRunProjection` — estado client-side de transcript/stream de uma run filha.
- `RunStreamEventReducer` — reduz eventos tipados (`Delta`, `ToolCall`, `ToolResult`, `Phase`, `ApprovalAsked`, `QuestionAsked`, `Tasks`) para estado renderizável, extraído de lógica hoje embutida em `ChatView`.

### Modelo de dados conceitual do cliente

```csharp
enum SubagentCanonicalStatus
{
    Loading,
    Waiting,
    Deciding,
    Running,
    AwaitingInput,
    Paused,
    Finished,
    Error,
    Cancelled,
    Interrupted,
}

sealed record SubagentWorkspaceItem(
    string ChatId,
    string? RunId,
    string? ParentRunId,
    int Order,
    string Title,
    string TargetScope,
    string? AgentName,
    string? IsolationKind,
    SubagentCanonicalStatus Status,
    string CoarseStatus,
    string? Phase,
    long CreatedAt,
    long? StartedAt,
    long? CompletedAt,
    long ActiveElapsedSeconds,
    string? CurrentStepLabel,
    int? Step,
    int? MaxSteps,
    string? SummaryPreview,
    bool HasPendingApproval,
    bool HasPendingQuestion,
    IReadOnlyList<RunArtifactListItem> Artifacts,
    int UnreadCount);
```

### Máquina de estados canônica

| Estado canônico | Derivação determinística | Rótulo pt-BR | Cronômetro |
| --- | --- | --- | --- |
| `loading` | chat filho existe, mas ainda não há run projetada/snapshot completo | Inicializando | `00:00` |
| `waiting` | `ChatRun.Status = queued` | Aguardando fila | pausado |
| `deciding` | run `running`, sem pendência, fase `analyzing`/`generating` ou fase ainda desconhecida antes do primeiro tool | Decidindo ação | ativo |
| `running` | run `running`, sem pendência, fase `running_tool`/`retrying` ou execução de tool em curso | Em execução | ativo |
| `awaiting_input` | approval/question pendente reidratado ou vivo, independentemente da fase atual | Aguardando instrução | pausado |
| `paused` | `ChatRun.Status = paused` sem approval/question pendente | Pausado | pausado |
| `finished` | `ChatRun.Status = completed` | Concluído | congelado |
| `error` | `ChatRun.Status = failed` | Erro | congelado |
| `cancelled` | `ChatRun.Status = stopped` | Cancelado | congelado |
| `interrupted` | `ChatRun.Status = interrupted` | Interrompido | congelado |

Precedência obrigatória quando múltiplas condições forem verdadeiras: terminal (`finished/error/cancelled/interrupted`) > `awaiting_input` > `paused` > `waiting` > `running`/`deciding` > `loading`.

### Arquivos para ler antes de implementar

- `CLAUDE.md` · `.claude/rules/global-rules.md` · `.claude/MEMORY.md`
- `.specs/README.md`
- `docs/specs/SPEC-20261010-runs-hierarchy.md`
- `docs/specs/SPEC-20261010-async-delegate.md`
- `docs/specs/SPEC-20261010-parallel-runs-console.md`
- `docs/specs/SPEC-20261010-subrun-parent-notify.md`
- `docs/specs/SPEC-20261226-subagent-lifecycle-control.md`
- `src/OpenWebUI.Client/Pages/ChatPage.razor`
- `src/OpenWebUI.Client/Components/ChatView.razor`
- `src/OpenWebUI.Client/Components/Sidebar.razor`
- `src/OpenWebUI.Client/Components/SubConversationPanel.razor`
- `src/OpenWebUI.Client/Components/RunActivityFeed.razor`
- `src/OpenWebUI.Client/Components/ToolCallCard.razor`
- `src/OpenWebUI.Client/Components/RunArtifactsPanel.razor`
- `src/OpenWebUI.Client/Services/ApiService.cs`
- `src/OpenWebUI.Client/Services/ChatStreamService.cs`
- `src/OpenWebUI.Client/Services/RealtimeService.cs`
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs`
- `src/OpenWebUI.Api/Endpoints/ChatEndpoints.cs`
- `src/OpenWebUI.Api/Endpoints/ArtifactEndpoints.cs`
- `src/OpenWebUI.Api/Runs/SubagentLifecycleService.cs`
- `src/OpenWebUI.Infrastructure/Services/ChatRunBroadcaster.cs`
- `src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs`
- `src/OpenWebUI.Infrastructure/Services/ApprovalGateRecovery.cs`

### Arquivos prováveis a criar ou modificar

```text
.specs/SPEC-20261228-subagent-parallel-workspace.md
tasks/plan.md
tasks/todo.md
src/OpenWebUI.Application/Contracts/SubagentWorkspaceContracts.cs (novo)
src/OpenWebUI.Api/Endpoints/SubagentWorkspaceEndpoints.cs (novo)
src/OpenWebUI.Api/Runs/SubagentWorkspaceService.cs (novo)
src/OpenWebUI.Api/Runs/SubagentSynthesisService.cs (novo)
src/OpenWebUI.Api/Runs/SubagentWorkspaceBroadcaster.cs (novo ou adaptação de ChatRunBroadcaster)
src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs
src/OpenWebUI.Api/Program.cs
src/OpenWebUI.Client/Pages/ChatPage.razor
src/OpenWebUI.Client/Components/ChatView.razor
src/OpenWebUI.Client/Components/Sidebar.razor
src/OpenWebUI.Client/Components/SubagentWorkspaceShell.razor (novo)
src/OpenWebUI.Client/Components/SubagentsSummaryCard.razor (novo)
src/OpenWebUI.Client/Components/SubagentDetailAccordionList.razor (novo)
src/OpenWebUI.Client/Components/SubagentSplitViewport.razor (novo)
src/OpenWebUI.Client/Components/SubagentOverflowBar.razor (novo)
src/OpenWebUI.Client/Components/SubagentConversationPane.razor (novo)
src/OpenWebUI.Client/Components/SubagentPaneHeader.razor (novo)
src/OpenWebUI.Client/Components/SubagentMessageStream.razor (novo)
src/OpenWebUI.Client/Components/SubagentPromptComposer.razor (novo)
src/OpenWebUI.Client/Components/SubagentStatusBadge.razor (novo)
src/OpenWebUI.Client/Components/SubagentSynthesisBlock.razor (novo)
src/OpenWebUI.Client/Services/SubagentWorkspaceState.cs (novo)
src/OpenWebUI.Client/Services/SubagentRunProjection.cs (novo)
src/OpenWebUI.Client/Services/RunStreamEventReducer.cs (novo)
src/OpenWebUI.Client/Services/ApiService.cs
src/OpenWebUI.Client/Services/ChatStreamService.cs (somente se algum helper de stream precisar ser extraído)
src/OpenWebUI.Client/wwwroot/i18n/de-DE.json
src/OpenWebUI.Client/wwwroot/i18n/en-US.json
src/OpenWebUI.Client/wwwroot/i18n/es-ES.json
src/OpenWebUI.Client/wwwroot/i18n/fr-FR.json
src/OpenWebUI.Client/wwwroot/i18n/it-IT.json
src/OpenWebUI.Client/wwwroot/i18n/ja-JP.json
src/OpenWebUI.Client/wwwroot/i18n/pt-BR.json
src/OpenWebUI.Client/wwwroot/i18n/zh-CN.json
src/OpenWebUI.Client/wwwroot/css/tailwind.css (gerado pelo tailwindcss, nunca editado manualmente)
tests/OpenWebUI.Api.Tests/SubagentWorkspaceEndpointsTests.cs (novo)
tests/OpenWebUI.Api.Tests/SubagentWorkspaceProjectionTests.cs (novo)
tests/OpenWebUI.Api.Tests/SubagentRetryTests.cs (novo)
tests/OpenWebUI.Api.Tests/SubagentSynthesisTests.cs (novo)
tests/OpenWebUI.Api.Tests/ChatRunEndpointsTests.cs
docs/pt/RECURSOS-AGENTE.md
docs/en/AGENT-FEATURES.md
```

## 4. Requirements

### RF-001: Workspace automático com thread principal + até 3 sub-agentes

- **Description:** O sistema deve transicionar automaticamente a rota de um chat pai para o workspace multi-agente quando houver ao menos um sub-agente ativo ou terminal recente associado a esse chat.
- **Rules:**
  - Em desktop ultra-wide (`≥1600px`), o layout padrão é thread principal à esquerda + até 3 painéis de sub-agentes à direita.
  - Com 1 ou 2 sub-agentes, os painéis ocupam proporcionalmente o espaço disponível, sem colunas vazias.
  - O usuário pode alternar entre `1+3`, `1+1` e `Somente Principal`; a escolha é persistida localmente por usuário/navegador.
  - A abertura automática não pode ocorrer mais de uma vez por navegação se o usuário já tiver escolhido `Somente Principal` naquela sessão.
  - Nenhum painel visível pode ter largura útil inferior a `320px` no modo ultra-wide; se não houver espaço, o layout deve degradar para menos colunas conforme RF-013.
- **Input → Output:** chat pai com `N` sub-agentes (`1 ≤ N ≤ 3`) → workspace abre em layout paralelo adequado sem navegar para `/c/{childChatId}`.

### RF-002: Overflow para mais de 3 sub-agentes

- **Description:** Quando houver mais de 3 sub-agentes diretos, o workspace deve manter no máximo 3 painéis montados simultaneamente e expor uma barra de overflow.
- **Rules:**
  - A barra deve listar todos os sub-agentes com estado, título truncado, badge de atenção e indicador de pin.
  - Deve suportar paginação/seleção de slots e pin de até 3 sub-agentes prioritários.
  - Um sub-agente oculto que entrar em `awaiting_input`, `error` ou `interrupted` deve receber badge de atenção na barra de overflow e no resumo principal.
  - Clicar em um item oculto deve trazê-lo para um slot visível, substituindo o slot não fixado menos recentemente focado, e destacar temporariamente a borda do painel.
  - Nunca montar mais de 3 streams/transcripts pesados simultaneamente; painéis ocultos usam apenas projeção estrutural.
- **Input → Output:** sessão com 5 sub-agentes; usuário clica no #5 → painel #5 entra em um dos 3 slots visíveis com foco visual e stream ativo.

### RF-003: Cartão de Resumo Consolidado na thread principal

- **Description:** A thread principal deve renderizar um único cartão estruturado de resumo dos sub-agentes sempre que houver ao menos um sub-agente direto no workspace.
- **Rules:**
  - O cartão deve ser inline no fluxo da conversa e sticky quando necessário para permanecer visível durante a rolagem, sem duplicar instâncias.
  - Deve exibir status agregado, barra de progresso segmentada por estado, contadores (`ativos`, `aguardando instrução`, `concluídos`, `erros`, `cancelados`, `pausados`, `interrompidos`), tempo máximo/decorridos e ação de foco rápido por sub-agente.
  - Deve listar todos os sub-agentes em formato compacto, incluindo ocultos/overflow, com ícone + rótulo textual de estado.
  - Atualizações devem ocorrer em tempo real efetivo (evento estrutural ou fallback de polling) sem recriar o cartão nem perder expansão/seleção do usuário.
- **Input → Output:** evento de mudança de estado/progresso de qualquer sub-agente → contadores, barra e status agregado atualizam atomicamente.

### RF-004: Detalhamento estruturado por sub-agente na thread principal

- **Description:** O usuário deve poder expandir cada sub-agente no resumo principal e inspecionar detalhes sem abrir o transcript bruto completo.
- **Rules:**
  - Cada item expansível deve exibir título, escopo/repo, agent/persona quando houver, isolation kind, estado canônico, último passo, step/maxSteps quando disponível, tempo ativo decorrido, resumo parcial/final, erro amigável e pergunta/aprovação pendente.
  - Deve listar artifacts/evidências usando `RunArtifactListItem` existente, com link/ação para abrir detalhe seguro.
  - Ações rápidas obrigatórias conforme estado: `Focar conversa`, `Responder`, `Pausar`, `Retomar`, `Parar`, `Reexecutar`, `Abrir transcript completo`.
  - O accordion não pode fechar ou resetar ao receber eventos de progresso.
- **Input → Output:** usuário expande Sub-Agent #2 → vê estado, resumo, artifacts e ações sem sair da thread principal.

### RF-005: Síntese Final Consolidada gerada por LLM

- **Description:** Quando todos os sub-agentes diretos atingirem estado terminal, o backend deve gerar uma síntese final consolidada por LLM adicional e persisti-la como artifact versionado no chat pai.
- **Rules:**
  - A geração usa o modelo efetivo do chat pai ou role/modelo de tarefa resolvido pelo backend; nunca faz upgrade silencioso de modelo.
  - O prompt enviado ao LLM deve conter apenas resumos finais/parciais necessários, summaries de artifacts e metadados estruturais; não deve enviar secrets, tool outputs brutos ou transcripts completos quando um resumo bastar.
  - A saída esperada é Markdown estruturado com seções mínimas: visão geral, resultados por sub-agente, convergências, divergências, pendências/falhas e próximos passos.
  - O artifact deve ser idempotente para a mesma composição terminal de runs (`runIds + completedAt`); reexecução/regeneração cria nova versão explicitamente.
  - Se todos terminarem `finished`, estado agregado final é `completed`; se houver `error`, `cancelled` ou `interrupted`, a síntese deve ser marcada como `completed_with_errors` e destacar pendências.
  - Se a chamada LLM falhar, a UI deve exibir fallback determinístico com resumos/artifacts disponíveis, aviso de falha da síntese e ação `Regenerar síntese`.
  - A síntese nunca deve bloquear a visualização dos resultados individuais.
- **Input → Output:** último sub-agente entra em estado terminal → backend gera/persiste artifact de síntese → resumo principal exibe bloco final ou fallback.

### RF-006: Máquina de 10 estados unificada e sincronizada

- **Description:** Sidebar, resumo principal, detalhes, cabeçalho dos painéis e contratos de API devem consumir a mesma projeção canônica de estado de sub-agente.
- **Rules:**
  - Os 10 estados são `loading`, `waiting`, `deciding`, `running`, `awaiting_input`, `paused`, `finished`, `error`, `cancelled`, `interrupted`.
  - A projeção deve seguir a tabela e precedência definidas na seção 3.
  - É proibido exibir simultaneamente `finished` em uma superfície e `awaiting_input`/`running` em outra para o mesmo `runId` e seq/timestamp de snapshot.
  - Eventos fora de ordem devem ser descartados quando tiverem seq/timestamp inferior ao último aplicado.
  - `GET /api/v1/chats/runs` e/ou a projeção usada pela sidebar deve expor status canônico suficiente para evitar divergência visual na navegação.
- **Input → Output:** evento `subagent.status_changed` com seq `N` → todas as superfícies carregadas na mesma sessão passam a exibir o mesmo estado canônico.

### RF-007: Conversa interativa completa em cada painel visível

- **Description:** Cada painel de sub-agente deve operar como conversa interativa independente, sem exigir navegação para o chat filho.
- **Rules:**
  - Deve carregar a cauda do transcript pelo endpoint paginado existente e permitir carregar mensagens anteriores sem quebrar grupos de tool messages.
  - Deve anexar ao SSE da run ativa do sub-agente visível e aplicar deltas, tool calls/results, phases, approvals, questions, tasks e errors usando o mesmo formato visual condensado do chat principal.
  - Auto-scroll inteligente: só rola automaticamente se o usuário estiver no final; ao rolar para cima, exibir botão `Novas mensagens ↓` com contador.
  - Composer próprio no rodapé do painel deve enviar instrução ao sub-agente: `steer` para run running, `queue` para queued/paused quando aplicável, ou nova mensagem/run para chat idle/terminal conforme semântica dos endpoints existentes.
  - Quando `awaiting_input`, composer/banner do painel deve destacar a pergunta/aprovação pendente e priorizar a ação necessária.
  - O painel deve manter rascunho por `chatId` ao alternar slot, layout ou viewport.
- **Input → Output:** usuário envia instrução no painel #3 → mensagem aparece no painel, estado sai de `awaiting_input` para `deciding`/`running` e os contadores do resumo são atualizados.

### RF-008: Foco, expansão, minimização e preservação de estado visual

- **Description:** O usuário deve alternar entre visão paralela e foco sem perder rascunhos, posição de scroll, expansões de accordion ou streams ativos.
- **Rules:**
  - `Expandir` em um painel muda para `1+1` focado naquele sub-agente; `Restaurar` retorna ao layout anterior.
  - `Minimizar` recolhe o painel para uma faixa compacta clicável sem desmontar completamente seu estado local.
  - Alternar layout, redimensionar viewport ou trocar overflow não pode limpar texto digitado nem reiniciar SSE já saudável.
  - Abrir transcript completo deve navegar explicitamente para `/c/{childChatId}` apenas quando o usuário escolher essa ação.
- **Input → Output:** usuário digita rascunho no painel #1, expande e restaura → rascunho e scroll permanecem preservados.

### RF-009: Ações de lifecycle pause/resume/stop/retry

- **Description:** O usuário deve controlar a execução de cada sub-agente diretamente do painel e do resumo principal.
- **Rules:**
  - `Pausar` usa `POST /api/v1/chats/{chatId}/runs/{runId}/pause`; `Retomar` usa `resume`; `Parar/Cancelar` usa `stop`, sempre owner-scoped.
  - `Parar/Cancelar` exige confirmação inline rápida e nunca afeta outros sub-agentes nem a run pai.
  - `Reexecutar` fica habilitado apenas para run terminal `failed`, `stopped` ou `interrupted` e usa o novo endpoint de retry definido na seção 5.
  - Retry deve criar nova run na mesma child chat, vinculada ao mesmo `ParentRunId` lógico do sub-agente, preservando model/tool/schema/approval envelope e sem ampliar permissões.
  - Retry deve reconstruir o histórico a partir do estado atual da child chat, incluindo instruções posteriores, em vez de repetir cegamente um transcript antigo.
  - A ação deve ser idempotente contra clique duplo enquanto o request estiver pendente; `409` deve ser tratado como estado terminal/transição inválida.
- **Input → Output:** usuário confirma stop no sub-agente #1 → somente #1 muda para `cancelled`; demais continuam; resumo recalcula contadores.

### RF-010: Artifacts e evidências por sub-agente

- **Description:** A UI deve integrar artifacts first-class existentes como evidências navegáveis de cada sub-agente.
- **Rules:**
  - Snapshot do workspace deve incluir no máximo 5 artifacts recentes por sub-agente, sem conteúdo completo, ordenados por `UpdatedAt` descrescente.
  - Painel e detalhe devem permitir abrir artifact em visualização segura sanitizada, reutilizando `RunArtifactsPanel` ou um adapter compacto.
  - Tipos visíveis devem combinar ícone/rótulo (`plan`, `report`, `browser-verification`, `worktree`, `review`, etc.) e status de revisão quando existir.
  - Links para diffs/PRs dentro de artifacts devem abrir em nova aba somente quando já forem URLs externas sanitizadas; paths locais nunca devem ser navegáveis diretamente.
- **Input → Output:** sub-agente produz artifact durante execução → strip/detail do painel mostra o artifact sem reload e atualiza contador de evidências.

### RF-011: Snapshot, stream estrutural e reconexão

- **Description:** O workspace deve ter uma fonte server-side consolidada para estado agregado, com stream estrutural e recuperação resiliente.
- **Rules:**
  - Ao abrir o workspace, o cliente carrega primeiro `GET /api/v1/chats/{id}/subagents/workspace` e só depois abre streams individuais dos painéis visíveis.
  - O stream estrutural `GET /api/v1/chats/{id}/subagents/events` deve publicar eventos de criação, status/fase, pendência, artifacts, consolidação e síntese, com seq monotônico e heartbeat.
  - O stream estrutural não deve carregar content deltas de transcript nem tool output bruto; esses permanecem no SSE individual da run filha.
  - Em queda de SSE/rede, exibir banner discreto `Conexão instável — reconectando...`, preservar último estado conhecido, retomar com `lastSeq` e, se necessário, recarregar snapshot.
  - Se o stream estrutural falhar repetidamente, polling fallback do snapshot pode ocorrer no máximo a cada 2s enquanto a página estiver visível.
- **Input → Output:** rede cai por 20s e retorna → UI não perde mensagens/rascunhos; snapshot ressincroniza estados e streams individuais retomam.

### RF-012: Empty, loading, erro parcial e performance

- **Description:** A experiência deve tratar explicitamente ausência de sub-agentes, inicialização, streams longos e falhas parciais.
- **Rules:**
  - Sem sub-agentes, a rota permanece no layout de chat único atual e nenhum resumo/painel vazio é exibido.
  - Sub-agente recém-criado sem transcript exibe skeleton com título/escopo e texto `Inicializando sessão do sub-agente...`.
  - Falha/403/404 em um painel não pode quebrar os demais painéis nem o resumo; exibe erro contido e ação de recarregar.
  - Transcripts com muitas mensagens devem usar janela/paginação e tool groups colapsados por padrão; máximo 3 transcripts pesados montados.
  - Eventos de cronômetro não devem causar re-render completo da árvore; atualização visual deve ser limitada a cabeçalho/badge.
- **Input → Output:** um sub-agente retorna 404 por ter sido excluído → painel afetado mostra estado indisponível, demais seguem operacionais.

### RF-013: Responsividade por breakpoint

- **Description:** O layout deve adaptar número de colunas conforme viewport, preservando acesso total à thread principal e a todos os sub-agentes.
- **Rules:**

| Breakpoint | Largura | Layout obrigatório |
| --- | --- | --- |
| Desktop ultra-wide | `≥1600px` | Sidebar normal/colapsável + thread principal + até 3 painéis |
| Desktop padrão | `1280px–1599px` | Sidebar preferencialmente colapsada + thread principal + até 2 painéis; usuário pode usar overflow/foco |
| Laptop/tablet horizontal | `900px–1279px` | Thread principal + 1 painel ativo com abas/seletor |
| Tablet vertical/mobile | `<900px` | Abas de topo `Principal`, `Sub 1`, `Sub 2`, `...`; somente uma conversa visível por vez |

  - Não pode haver scroll horizontal indesejado do workspace em nenhum breakpoint.
  - A sidebar mobile continua usando drawer existente; badges de atenção devem permanecer visíveis nas abas.
- **Input → Output:** viewport redimensionada de 1920px para 1024px → layout muda de `1+3` para `Principal + 1 com abas` sem perda de rascunho ou overflow horizontal.

### RF-014: Acessibilidade e i18n

- **Description:** A experiência deve ser operável por teclado/leitores de tela e localizada nos 8 idiomas existentes.
- **Rules:**
  - Atalhos: `Alt+0` foca thread principal; `Alt+1..3` focam painéis visíveis; `Esc` sai do modo expandido ou fecha overlay conforme contexto.
  - Todo status usa ícone + rótulo textual, nunca apenas cor; contraste mínimo WCAG 2.1 AA.
  - Mudanças críticas (`awaiting_input`, `error`, conclusão terminal do conjunto, falha de síntese) devem ser anunciadas via `aria-live="polite"`; erro bloqueante pode usar `assertive`.
  - Cronômetros não devem gerar anúncios aria-live repetidos.
  - Todas as novas strings devem existir nos 8 locales (`pt-BR`, `en-US`, `es-ES`, `fr-FR`, `de-DE`, `it-IT`, `ja-JP`, `zh-CN`) com paridade validada pelo drift guard.
- **Input → Output:** usuário pressiona `Alt+2` → foco vai ao painel visível #2 com anel visível e leitura correta de título/estado.

### RF-015: Segurança, autorização e privacidade

- **Description:** Toda projeção, stream, ação e síntese deve manter o isolamento owner-scoped atual.
- **Rules:**
  - Todos os endpoints novos devem exigir autenticação e retornar 404/403 sem vazar existência de chats/runs de outro usuário.
  - Eventos estruturais nunca devem incluir secrets, tokens, URLs internas sensíveis, paths brutos ou conteúdo de mensagens além dos previews explicitamente necessários e owner-scoped.
  - Retry/message/pause/resume/stop não podem ampliar tools, approval preset, model tier, isolation kind, profundidade ou escopo de equipe do sub-agente.
  - Logs e telemetria devem conter apenas ids estruturais, operation/outcome/actor/reason.
- **Input → Output:** usuário sem posse do chat filho tenta acessar snapshot/ação → resposta indistinguível de recurso inexistente e nenhuma mutação ocorre.

### Regras de negócio / invariantes

- **INV-001:** Todo sub-agente exibido no workspace pertence a exatamente um chat pai direto (`ParentChatId`) e sua run atual elegível preserva vínculo estrutural (`ParentRunId`) quando aplicável.
- **INV-002:** O estado agregado é `completed` somente quando todos os sub-agentes estiverem `finished`; quando todos estiverem terminais com ao menos um `error`, `cancelled` ou `interrupted`, o estado é `completed_with_errors`.
- **INV-003:** Se ao menos um sub-agente estiver em `awaiting_input`, `error` ou `interrupted`, o estado agregado deve ser `needs_attention`, independentemente de outros ainda ativos. **Precedência (esclarecido em 2027-01-01):** INV-002 é avaliado antes — quando todos os sub-agentes já estão terminais, o agregado é `completed`/`completed_with_errors` mesmo havendo `error`/`interrupted` (o `needs_attention` cobre apenas a situação com trabalho ainda em curso, conforme o cenário de aceite "#2 termina error e #1/#3 terminam finished → completed_with_errors").
- **INV-004:** O cronômetro ativo só incrementa em `deciding`/`running`; fica pausado em `waiting`, `awaiting_input` e `paused`; congela nos estados terminais.
- **INV-005:** Nenhuma ação pode ocorrer sem autenticação e posse do chat/run alvo.
- **INV-006:** Nenhuma ação de lifecycle pode ampliar permissões, modelo, tools, isolation ou profundidade original do sub-agente.
- **INV-007:** Para um mesmo run, evento com seq/timestamp mais antigo nunca sobrescreve estado mais novo.
- **INV-008:** No máximo 3 painéis de conversa completos e streams SSE individuais pesados podem estar montados simultaneamente.

## 5. API Contract

### 5.1 Snapshot consolidado do workspace

**Endpoint:** `GET /api/v1/chats/{chatId}/subagents/workspace`  
**Auth:** Bearer JWT/session existente  
**Regras:** owner-scoped; `404` para chat inexistente ou de outro usuário.

**Response (200 OK):**

```json
{
  "parentChatId": "chat_parent",
  "generatedAt": 1798540000,
  "consolidation": {
    "overallStatus": "needs_attention",
    "totalCount": 3,
    "terminalCount": 0,
    "completedCount": 0,
    "activeCount": 2,
    "awaitingInputCount": 1,
    "pausedCount": 0,
    "errorCount": 0,
    "cancelledCount": 0,
    "interruptedCount": 0,
    "updatedAt": 1798540000
  },
  "synthesis": {
    "status": "not_required",
    "artifactId": null,
    "markdown": null,
    "error": null,
    "updatedAt": null
  },
  "subAgents": [
    {
      "chatId": "chat_child_1",
      "runId": "run_child_1",
      "parentRunId": "run_parent",
      "order": 1,
      "title": "agent:reviewer: validar contrato",
      "targetScope": "org/repo",
      "agentName": "reviewer",
      "isolationKind": "fresh",
      "status": "awaiting_input",
      "coarseStatus": "running",
      "phase": "awaiting_approval",
      "createdAt": 1798539000,
      "startedAt": 1798539002,
      "completedAt": null,
      "activeElapsedSeconds": 145,
      "currentStepLabel": "Aguardando aprovação de file_write",
      "step": 3,
      "maxSteps": 25,
      "summaryPreview": "Contrato parcialmente validado; falta confirmar escrita do relatório.",
      "hasPendingApproval": true,
      "hasPendingQuestion": false,
      "artifacts": [],
      "unreadCount": 0
    }
  ]
}
```

**Expected errors:** `401 auth` | `404 not found` — erro genérico, sem PII.

### 5.2 Stream estrutural do workspace

**Endpoint:** `GET /api/v1/chats/{chatId}/subagents/events?lastSeq={seq}`  
**Auth:** Bearer JWT/session existente  
**Transport:** SSE com `id:` monotônico, heartbeat e replay por `lastSeq`/Last-Event-ID.

**Eventos obrigatórios:**

| Evento | Payload mínimo | Observação |
| --- | --- | --- |
| `workspace_snapshot` | objeto equivalente ao snapshot 5.1 | primeiro evento após attach |
| `subagent_created` | `chatId`, `runId`, `parentRunId`, `order`, `title`, `targetScope`, `status` | sem prompt completo |
| `subagent_status_changed` | `chatId`, `runId`, `status`, `coarseStatus`, `phase`, `currentStepLabel`, `activeElapsedSeconds` | única fonte de mudança de estado |
| `subagent_progress` | `chatId`, `runId`, `phase`, `label`, `step`, `maxSteps` | throttled/coalesced quando necessário |
| `subagent_input_pending` | `chatId`, `runId`, `kind`, `callId` | approval/question |
| `subagent_input_resolved` | `chatId`, `runId`, `kind`, `callId` | sem resposta livre do usuário |
| `subagent_artifact_changed` | `chatId`, `runId`, `artifactId`, `type`, `title`, `status`, `version` | sem conteúdo |
| `consolidation_updated` | contadores/status agregado | derivado atomicamente |
| `synthesis_updated` | `status`, `artifactId`, `error` | markdown completo pode ser buscado via artifact/workspace |

**Expected errors:** `401 auth` | `404 not found`. Eventos não carregam content deltas de transcript nem tool output.

### 5.3 Enviar instrução a um sub-agente

**Run ativa:** usar endpoint existente `POST /api/v1/chats/{childChatId}/runs/{runId}/steer`

```json
{ "message": "Considere apenas o contrato v2.", "mode": "steer" }
```

**Chat idle/terminal:** usar endpoint existente `POST /api/v1/chats/{childChatId}/messages`

```json
{ "content": "Considere apenas o contrato v2.", "model": "modelo-resolvido" }
```

**Response:** contratos existentes de `ChatRunResponse`/steer. Erros esperados: `400 validation`, `401 auth`, `404 not found`, `409 conflict`, `429 queue limit`.

### 5.4 Pause/resume/stop existentes

- `POST /api/v1/chats/{childChatId}/runs/{runId}/pause`
- `POST /api/v1/chats/{childChatId}/runs/{runId}/resume`
- `POST /api/v1/chats/{childChatId}/runs/{runId}/stop`

A UI deve tratar `404` como estado indisponível e recarregar snapshot; `409` como transição inválida/corrida de estado.

### 5.5 Retry de run terminal

**Endpoint novo:** `POST /api/v1/chats/{childChatId}/runs/{runId}/retry`  
**Auth:** owner-scoped

**Regras:**

- Permitido apenas quando a run alvo está `failed`, `stopped` ou `interrupted`.
- Cria nova `ChatRun` na mesma child chat, com `ParentRunId` igual ao da run original, preservando model/tools/schema/params aplicáveis.
- Reconstrói mensagens a partir do histórico atual da child chat e copia constraints por-run necessárias sem ampliar permissões.
- Retorna `202 Accepted` com `ChatRunResponse` da nova run.
- Resposta deve incluir ou permitir derivar `retryOfRunId` em metadata estrutural segura.

**Expected errors:** `401 auth` | `404 not found` | `409 conflict` para run não terminal ou retry concorrente inválido.

### 5.6 Regenerar síntese final

**Endpoint novo:** `POST /api/v1/chats/{chatId}/subagents/synthesis`  
**Auth:** owner-scoped

**Request:**

```json
{ "force": true }
```

**Response (202 Accepted):**

```json
{ "status": "pending" }
```

**Regras:** regeneração manual cria nova versão do artifact de síntese; chamadas duplicadas enquanto `pending` são idempotentes e retornam o estado atual.

## 6. Acceptance Criteria

### Cenários BDD

- [ ] **Dado** um chat pai em viewport `1920px` sem sub-agentes, **quando** o orquestrador cria 3 sub-agentes em paralelo, **então** a tela transiciona para thread principal + 3 painéis e o cartão consolidado aparece sem reload.
- [ ] **Dado** 3 sub-agentes ativos, **quando** o sub-agente #3 recebe approval/question pendente, **então** sidebar, resumo principal, detalhe e cabeçalho do painel #3 exibem `Aguardando instrução` com a mesma fonte de estado e o status agregado vira `needs_attention`.
- [ ] **Dado** o sub-agente #3 em `awaiting_input`, **quando** o usuário responde pelo composer do painel #3, **então** a mensagem aparece no transcript do painel, a pendência é resolvida/atualizada, o estado volta para `deciding`/`running` e o contador de atenção decrementa.
- [ ] **Dado** 3 sub-agentes em execução, **quando** o usuário expande o detalhe do #1 no resumo principal, **então** são exibidos escopo, estado, tempo ativo, resumo, artifacts e ações rápidas sem necessidade de abrir o chat filho.
- [ ] **Dado** 3 sub-agentes, **quando** todos terminam em `finished`, **então** o backend gera artifact de síntese por LLM e a thread principal exibe a Síntese Final Consolidada com referências aos sub-agentes.
- [ ] **Dado** 3 sub-agentes, **quando** #2 termina `error` e #1/#3 terminam `finished`, **então** o estado agregado é `completed_with_errors`, a síntese destaca pendência e a ação `Reexecutar` fica disponível para #2.
- [ ] **Dado** uma sessão com 5 sub-agentes, **quando** o workspace renderiza em desktop, **então** no máximo 3 painéis completos existem no DOM e clicar no #5 na barra de overflow o traz para um slot visível.
- [ ] **Dado** um sub-agente `running`, **quando** o usuário confirma `Parar` no painel, **então** somente esse sub-agente vira `cancelled`, os demais continuam ativos e o resumo atualiza contadores.
- [ ] **Dado** um sub-agente `failed`, **quando** o usuário clica em `Reexecutar`, **então** uma nova run é criada no mesmo child chat preservando vínculo e constraints, e o painel passa para `waiting`/`deciding`.
- [ ] **Dado** um rascunho digitado no composer do sub-agente #1, **quando** o usuário expande, restaura e alterna abas de overflow, **então** o rascunho e a posição de scroll são preservados.
- [ ] **Dado** viewport `1024px` com 3 sub-agentes, **quando** o workspace abre, **então** a UI exibe thread principal + 1 painel ativo com abas/seletor e nenhum scroll horizontal indesejado.
- [ ] **Dado** navegação por teclado, **quando** o usuário pressiona `Alt+0`, `Alt+1`, `Alt+2` e `Alt+3`, **então** o foco alterna entre thread principal e painéis visíveis com indicador de foco e ARIA válidos.
- [ ] **Dado** queda de rede por 20 segundos, **quando** a conexão retorna, **então** banner de reconexão desaparece, o snapshot é ressincronizado e os streams visíveis retomam sem perda de rascunhos.
- [ ] **Dado** um sub-agente produzindo artifact, **quando** o artifact é persistido, **então** ele aparece no detalhe/painel correspondente sem reload e sem expor conteúdo bruto inseguro.
- [ ] **Dado** um usuário sem posse do chat, **quando** tenta acessar snapshot/stream/ação de outro usuário, **então** recebe 404/403 genérico e nenhum dado ou mutação ocorre.

### Edge cases

| Cenário | Entrada / condição | Comportamento esperado |
| --- | --- | --- |
| 0 sub-agentes | chat comum sem `delegate_task` | layout atual de conversa única permanece; nenhum cartão/painel vazio |
| 1 ou 2 sub-agentes | `N = 1` ou `2` | área direita usa 1 ou 2 colunas reais; nenhuma coluna placeholder vazia |
| `N > 10` | 12 sub-agentes diretos | máximo 3 painéis montados, overflow com filtro/paginação e lista virtualizada/compacta |
| eventos fora de ordem | `subagent_status_changed` antigo chega depois de `finished` | cliente descarta pelo seq/timestamp e mantém `finished` |
| queda de SSE estrutural | proxy mata conexão repetidamente | banner de reconexão + fallback de snapshot ≤1 poll/2s; transcripts visíveis usam retry/polling existente |
| transcript longo | >500 mensagens/tool calls | janela/paginação, grupos de tools colapsados, sem bloquear UI |
| envio vazio/duplo clique | Enter vazio ou dois cliques em Enviar | botão desabilitado para whitespace; request pendente bloqueia segundo envio |
| sub-agente cancelado durante digitação | stop externo enquanto usuário digita | composer desabilita com aviso, preserva texto para cópia e oferece retry quando elegível |
| permissão negada em um painel | `403/404` em 1 de 3 painéis | erro contido no painel, demais painéis e resumo continuam |
| títulos/repos longos | >80 caracteres | truncamento com ellipsis + tooltip acessível |
| síntese LLM falha | provider indisponível/timeout | fallback determinístico visível + aviso + ação regenerar; resultados individuais permanecem |
| síntese duplicada | dois eventos terminais quase simultâneos | somente uma geração pendente para a mesma composição de runs; artifact versionado sem duplicidade |
| retry de completed | run `finished` | ação oculta/desabilitada; endpoint retorna `409` se chamado diretamente |
| painel minimizado recebe atenção | sub-agente minimizado entra `awaiting_input` | faixa minimizada recebe badge âmbar e anúncio aria-live |

## 7. Task Plan (agent execution)

> A entrega desta SPEC é documental. O plano operacional detalhado está em `tasks/plan.md` e a checklist viva em `tasks/todo.md`. A implementação futura deve usar slices verticais e checkpoints, mas cobrir o escopo completo em uma única feature branch/PR conforme decisão do usuário.

- [ ] **T1 — Discovery e contratos:** validar arquivos da seção 3, criar contratos `SubagentWorkspaceContracts` e testes da máquina de estados/projeção.
- [ ] **T2 — Snapshot backend:** implementar endpoint de workspace owner-scoped com projeção, artifacts compactos, pending input e consolidação.
- [ ] **T3 — Stream estrutural backend:** implementar SSE de workspace com seq/replay/heartbeat e publicação de eventos estruturais.
- [ ] **T4 — Retry e síntese backend:** implementar retry de run terminal e serviço de síntese LLM persistida como artifact, com fallback/idempotência.
- [ ] **T5 — Estado cliente e API client:** implementar `SubagentWorkspaceState`, DTOs, consumo de snapshot/stream e reducer compartilhado.
- [ ] **T6 — Shell/layout responsivo:** implementar `SubagentWorkspaceShell`, breakpoints, overflow, pin/focus e preservação de preferência.
- [ ] **T7 — Resumo/detalhe/síntese na thread principal:** implementar cartão, accordions, ações rápidas e bloco de síntese.
- [ ] **T8 — Painéis de conversa interativos:** implementar transcript, streaming, composer, approvals/questions, auto-scroll e ações lifecycle.
- [ ] **T9 — Sidebar/i18n/acessibilidade:** sincronizar status da sidebar, adicionar strings nos 8 locales, atalhos, ARIA e contrastes.
- [ ] **T10 — Verificação completa:** cobrir BDD/edge cases, build/testes/drift guards, screenshots e documentação pt/en.
- [ ] **T11 — Done + PR:** preencher DoD, atualizar SPEC para `Done` quando implementado e abrir PR.

### 7.1 Validation strategy

- **Para esta entrega documental (`Docs`):** estrutura SDD completa, consistência interna, `python3 tools/check-spec-status.py` verde e revisão/aprovação do usuário.
- **Para a implementação futura (`.NET`):**
  - Testes unitários/integração NUnit para projeção de estados, endpoints, owner scoping, retry, síntese e ordering de eventos.
  - `dotnet restore OpenWebUI.slnx`, `dotnet build OpenWebUI.slnx --configuration Release`, `dotnet test tests/OpenWebUI.Api.Tests` verdes.
  - Drift guards `python3 tools/check-css-classes.py`, `python3 tools/check-form-a11y.py`, `python3 tools/check-i18n-parity.py`, `python3 tools/check-spec-status.py`, `python3 tools/check-docs-parity.py` verdes quando UI/i18n/docs mudarem.
  - Evidência visual/manual nos viewports `1920px`, `1366px`, `1024px` e `390px`.

## 8. Organization Guardrails

- **Branches:** nunca commitar direto em `main`, `master` ou `develop`; usar `feature/{AgentLLM}-{YYYYMMDD}-{short-description}`.
- **Workflows:** não modificar `.github/workflows/`.
- **Security & Privacy:** não logar tokens, secrets, PII, conteúdo bruto de prompts/mensagens ou paths internos em telemetria; erros sempre genéricos.
- **Scope:** não expandir para IDE inline, recursão visual de netos ou mudanças na engine de delegação sem atualizar esta SPEC.
- **Architecture:** `Api → Infrastructure → Application → Domain`; cliente referencia apenas `Application`; nenhuma regra de negócio em componentes `.razor` além de projeção/apresentação.
- **Dependencies:** não adicionar dependência NuGet/npm sem justificativa e verificação de breaking changes; preferir infraestrutura SSE/SignalR/Tailwind já existente.
- **CSS:** após alterar classes em `.razor`, regenerar Tailwind com o comando documentado e commitar a saída gerada.
- **Docs:** documentação de usuário/operação em `docs/` deve manter paridade pt-BR/en-US.

## 9. Definition of Done

> Preenchido durante e após a implementação, não na aprovação inicial.

- [ ] Todos os requisitos funcionais `RF-001` a `RF-015` implementados.
- [ ] Todas as invariantes `INV-001` a `INV-008` atendidas.
- [ ] Todos os critérios BDD da seção 6 cobertos por testes automatizados ou evidência equivalente.
- [ ] Todos os edge cases tratados e verificados.
- [ ] `dotnet build` e `dotnet test` verdes localmente.
- [ ] Drift guards de CSS, a11y, i18n, SPEC e docs verdes quando aplicável.
- [ ] Nenhum secret, token, PII ou conteúdo sensível exposto em logs, erros, eventos estruturais ou documentação.
- [ ] Screenshots/evidência visual dos 4 breakpoints anexados ao PR.
- [ ] Documentação pt-BR/en-US atualizada.
- [ ] Guardrails da seção 8 respeitados.

**Próxima ação após DoD completo:** atualizar `Status = Done` na seção 0, mover a SPEC para `docs/specs/` conforme convenção e abrir PR na branch `feature/devin-20261228-subagent-execution-screen` referenciando o ticket.

## Open Questions / Pending Ambiguity

- Nenhuma pergunta bloqueante aberta. Ticket GitHub será criado após aprovação, conforme fluxo `create-issues`.

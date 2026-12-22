# SPEC-20261201-chat-delete-cascade — delete em cascata + workspace compartilhado dos sub-agentes

## 0. Metadata

- **Feature**: `chat-delete-cascade`
- **Type**: `Bugfix + Feature`
- **Stack**: .NET 10 / ASP.NET Core / EF Core / Blazor WASM
- **Repository**: `afonsoft/OpenWebUiCode`
- **Branch de implementação**: `feature/Devin-20261201-chat-delete-cascade`
- **Ticket**: `[A DEFINIR]`
- **Status**: `Done`

## 1. User Story

Como usuário, quero que deletar um chat também delete os chats delegados (sub-agentes, `ParentChatId`) para não ficarem órfãos na sidebar e no disco, e quero que os sub-agentes trabalhem no **mesmo** worktree/workspace do chat principal, para que o trabalho delegado apareça diretamente no repo em que estou trabalhando.

Bug associado (produção, `open-webui.afonsoft.dev`): `DELETE /api/v1/chats/{id}` retorna 500 com `UNIQUE constraint failed: ChatArchiveMetas.ChatId` quando dois DELETEs concorrem (double-click/retry do client) — ambos leem "meta inexistente" e os dois tentam `INSERT`. O mesmo race produz `DbUpdateConcurrencyException` recorrente no `Remove(chat)`+`SaveChanges`.

## 2. Scope

### In scope

- `DELETE /api/v1/chats/{id}` apaga o chat **e todos os descendentes** (`ParentChatId`, BFS — netos incluídos), com limpeza completa por chat: meta `deleted`, disco (PTY, worktrees de run, checkpoints, workspace), attention, notificações que apontam para o chat e histórico/dados derivados pesados.
- Delete idempotente sob concorrência: `ExecuteDeleteAsync` em lote (sem `DbUpdateConcurrencyException`) e `RecordMetaAsync` com retry-para-update no unique violation de `ChatArchiveMetas.ChatId`.
- `workspace.parent` (kv) vira a marca universal de chat delegado: `delegate_task` e command subagent sempre registram o pai; `ResolveWorkdirAsync` sobe a cadeia até o ancestral com binding (worktree compartilhado) ou a raiz (`scratch/{raiz}`).
- Run filha (`ParentRunId`) herda o worktree isolado do ancestral mais próximo quando existe; nunca força isolamento próprio.
- Binding explícito via `repo:` do `delegate_task` continua vencendo (worktree próprio do filho).
- Sidebar: ao deletar um chat enquanto um descendente dele está aberto, navegar para `/`.

### Out of scope

- DevPipeline (já orquestra workdirs próprios via `InheritChatBinding`).
- UI adicional na sidebar — o agrupamento pai↔filho com chevron já existe.
- Migração de dados legados (`scratch/{pai}/agents/{filho}` de chats antigos fica órfãa em disco até o sweeper; cleanup do delete já cobre o caminho legado).

## 3. Technical Context

- `src/OpenWebUI.Api/Endpoints/ChatEndpoints.cs` — `DeleteChatAsync` (≈849), `DeleteAllChatsAsync` (≈877), `RecordDeletedMetaAsync` (≈945), `ReleaseChatDiskAsync` (≈911), `DeleteChatDeps` (≈1681).
- `src/OpenWebUI.Infrastructure/Services/ChatLifecycleService.cs` — `RecordMetaAsync` (≈89), `PurgeHistoryAsync` (≈130).
- `src/OpenWebUI.Infrastructure/Services/WorkspaceRepoService.cs` — `ResolveWorkdirAsync` (≈124), `EnsureScratchAsync` (≈162), `GetScratchStatusAsync` (≈189), `SetScratchParentAsync`/`GetScratchParentAsync` (≈63-69), `InheritChatBinding` (≈297).
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs` — `InheritWorkspaceAsync` (≈1005), `BindTargetRepoAsync` (≈1058), call site ≈516-522.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — `BuildToolContextAsync` (≈2309-2347), `SpawnCommandSubagentAsync` (≈2438-2487).
- `src/OpenWebUI.Client/Components/Sidebar.razor` — `DeleteAsync` (≈885), `ChildrenOf`/`_expandedParents` (≈486-491).
- Testes: `tests/OpenWebUI.Api.Tests/GitHubWorkspaceTests.cs` (fixture de `WorkspaceRepoService` com `StubEnv`+temp dir), `ChatEndpointsTests.cs` (padrão `WebApplicationFactory<Program>` + SQLite temp).

## 4. Requirements

- **RF-001**: `DELETE /chats/{id}` deve remover o chat e todos os descendentes (`ParentChatId`) em cascata, devolvendo 200; descendentes nunca ficam órfãos.
- **RF-002**: a limpeza por chat deve cobrir meta `deleted`, PTYs, worktrees de run, checkpoints, workspace/scratch, attention e histórico pesado (`PurgeHistoryAsync`); `RunUsageRecord`s são preservados.
- **RF-009**: o delete deve remover todas as notificações do feed in-app cujo `Link` aponta para qualquer chat da família (`/c/{chatId}`), inclusive notificações já lidas; notificações de outros chats e eventos sem link de chat permanecem. O feed também remove preguiçosamente órfãs legadas (`/c/{id}` sem chat existente) ao ser listado, cobrindo linhas criadas antes desta correção.
- **RF-010**: o delete (não o archive) deve remover dados derivados/pesados do chat que não têm FK cascade confiável: snapshots de tarefas (`ChatTaskLists`), snapshots de contexto (`ContextSnapshots`), insights materializados (`ChatInsights`), feedbacks de mensagens (`Feedbacks`), artifacts/comentários (`RunArtifacts`/`RunArtifactComments`), jobs (`ChatJobs`), hooks/entregas (`AutomationHooks`/`AutomationHookDeliveries`), auditorias com trechos ligadas às runs/sessões (`AgentTurns`, `GatewayDeliveries`), vínculos de sessão que apontam para o chat (`AgentPersonaSessions`, `GatewaySessions`) e entradas kv exclusivas `chat:{id}:` (`ConfigEntries`).
- **RF-011**: após o delete só podem permanecer, como dados do chat, `ChatArchiveMeta` (título/resumo/status/timestamps) e `RunUsageRecord` (tokens/custo/uso para analytics). Entidades de autonomia do usuário não pertencentes ao chat (automações, tarefas de team, evals/agregados externos) não são apagadas por esse endpoint.
- **RF-003**: DELETEs concorrentes (ou delete após archive) não podem retornar 500 — `RecordMetaAsync` converte unique violation de `ChatId` em update, e a remoção usa `ExecuteDeleteAsync`.
- **RF-004**: chat delegado sem binding próprio resolve o workdir pela cadeia `workspace.parent`: primeiro ancestral com binding → worktree desse ancestral; cadeia sem binding → `scratch/{raiz}`.
- **RF-005**: `delegate_task` e command subagent registram `workspace.parent` sempre; `repo:` explícito continua vencendo (binding próprio do filho precede a cadeia).
- **RF-006**: run filha nunca força worktree próprio; herda o worktree isolado do ancestral mais próximo (`ParentRunId`) quando existe, senão compartilha o workdir resolvido.
- **RF-007**: deletar um chat cujo descendente está aberto no client deve navegar para `/` (o filho deixou de existir).
- **RF-008**: testes NUnit cobrindo cascade (filho+neto), double-delete idempotente, delete sobre meta existente, resolução de workdir pela cadeia e precedência do binding explícito.

## 5. API Contract

Sem mudança de contrato: `DELETE /api/v1/chats/{id}` → `200 StatusResponse(true)` | `404`. O comportamento novo é interno (cascata).

## 6. Acceptance Criteria

- **Given** chat pai com 2 filhos e 1 neto, **when** DELETE no pai, **then** os 4 chats somem do banco e da listagem, e cada um tem meta `deleted` registrada.
- **Given** dois DELETEs concorrentes/sequenciais no mesmo chat, **when** o segundo executa, **then** resposta é 404 (não 500) e nenhuma `DbUpdateException`/`DbUpdateConcurrencyException` sobe.
- **Given** chat com `ChatArchiveMeta` já existente (archive prévio), **when** DELETE, **then** 200 e meta atualizado para `deleted` (sem unique violation).
- **Given** pai com binding de repo, **when** `delegate_task` cria filho e a run filha resolve workdir, **then** o workdir é o worktree do pai (mesma pasta).
- **Given** pai sem repo (scratch), **when** filho resolve workdir, **then** o workdir é `scratch/{raiz}` — a mesma pasta do pai.
- **Given** `delegate_task` com `repo:` explícito, **when** filho resolve workdir, **then** o worktree próprio do filho vence a cadeia.
- **Given** run com `ParentRunId` cujo ancestral isolou worktree, **when** `BuildToolContextAsync` executa, **then** `WorkspacePath` é o worktree do ancestral.
- **Given** notificações lidas/não lidas apontando para pai e filho, **when** DELETE no pai, **then** todas saem do feed; uma notificação de outro chat e uma sem link permanecem.
- **Given** dados derivados de um chat (tarefas, snapshots, insight, feedback, artifact, job e sessões), **when** DELETE, **then** todos saem do banco; meta `deleted` e `RunUsageRecord` permanecem.

## 7. Task Plan

1. `ChatLifecycleService.RecordMetaAsync`: race-safe upsert (extrair `ApplyMeta`, catch `DbUpdateException` no insert → detach + re-read + update).
2. `WorkspaceRepoService.ResolveWorkdirAsync`: caminhada pela cadeia `workspace.parent` até ancestral com binding ou raiz; `GetScratchStatusAsync` resolve pelo dono da cadeia; simplificar `EnsureScratchAsync` (branch de `agents/` fica morto).
3. `DelegateTaskBuiltinTool.InheritWorkspaceAsync`: sempre `SetScratchParentAsync`; remover `InheritChatBinding` daqui (fica no DevPipeline).
4. `ChatRunExecutor`: `SpawnCommandSubagentAsync` marca `workspace.parent`; `BuildToolContextAsync` herda worktree do ancestral e nunca força isolamento de run filha.
5. `ChatEndpoints`: `LoadChatFamilyAsync` (BFS), `DeleteChatFamilyAsync` (limpeza filho→pai + `ExecuteDeleteAsync`), `DeleteChatAsync`/`DeleteAllChatsAsync` reescritos sobre o helper.
6. `Sidebar.razor`: conjunto de descendentes antes do delete → `NavigateTo("/")` se um deles estiver aberto.
7. Testes NUnit (endpoint cascade + workdir chain + notificações/dados derivados) → red → green.
8. `dotnet build` + `dotnet test` + drift guards → commit + push + PR.

## 8. Organization Guardrails

- Branch dedicada; nunca commit/push direto em `main`.
- Não alterar `.github/workflows/`.
- Docs/comentários/test names em pt-BR; código/commits em inglês (Conventional Commits).
- Sem migration: só leitura/escrita em entidades existentes (`ChatArchiveMetas`, kv `workspace.parent`).
- `RunUsageRecord` nunca é apagado no delete (métricas).

## 9. Definition of Done

- [x] Implementação em branch dedicada.
- [x] Testes NUnit verdes, incluindo cascade e idempotência do delete.
- [x] `dotnet build -c Release` verde.
- [x] Drift guards aplicáveis verdes.
- [x] PR aberto para `main`.

## Delivered

- Entrega/decisão registrada na `main` pelo PR #820/#825 (`4a58b8b1/ed7f5c27`): delete em cascata de chats delegados, limpeza profunda de dados derivados e compartilhamento de workspace por subagentes.
- Bookkeeping reconciliado em 2026-12-21: SPEC movida de `.specs/` para `docs/specs/` e marcada como `Done`; nenhum código adicional foi alterado neste arquivamento.

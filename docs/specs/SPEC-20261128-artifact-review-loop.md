# SPEC-20261128-artifact-review-loop — artifacts first-class e feedback humano

## 0. Metadata

- **Feature**: `artifact-review-loop`
- **Type**: `Feature` / `Frontend` / `API`
- **Stack**: .NET 10 / ASP.NET Core / EF Core / Blazor WASM
- **Repository**: `afonsoft/OpenWebUiCode`
- **Branch de implementação futura**: `feature/Devin-20261128-artifact-review-loop`
- **Ticket**: `[A DEFINIR]`
- **Status**: `Completed`

## 1. User Story

Como usuário supervisionando uma run longa, quero revisar planos, diffs, evidências e walkthroughs como artifacts estruturados com comentários/aprovação, para que eu não precise inferir o estado do trabalho apenas pelo transcript de tool calls.

Problema atual: o OpenWebUiCode produz planos em arquivos, diffs/checkpoints, run events e mensagens, mas não há uma entidade unificada de artifact com lifecycle (`draft/in_review/approved/rejected/superseded`), comentários e associação clara à run. Antigravity faz de artifacts a interface principal de colaboração assíncrona.

## 2. Scope

### In scope

- Modelo persisted `RunArtifact` com tipo, título, status, versão, paths/conteúdo, metadata, chat/run/step e timestamps.
- Tipos iniciais: `plan`, `diff`, `verification`, `walkthrough`, `image`, `browser_evidence`, `document`.
- Endpoints API para listar/obter/comentar/alterar status dentro de permissões do usuário.
- UI Blazor: painel/tabela de artifacts por chat/run, preview Markdown/diff/imagem e ações aprovar/rejeitar/comentar.
- Integração inicial: `write_plan`, `worktree_diff`, checkpoints e `browser_verify` (quando implementado) registram artifacts.
- Feedback humano vira input estruturado para a run ativa ou para follow-up (`unseen_messages`/evento/queue, conforme canal existente).
- Versionamento simples: nova versão do mesmo artifact supersede a anterior sem apagar histórico.

### Out of scope

- Editor colaborativo multiusuário em tempo real.
- Renderização interativa arbitrária de HTML externo no primeiro ciclo.
- Comentários inline por linha de diff (pode ser fase 2; nesta SPEC comentários são por artifact).
- Artifact center global cross-workspace.

## 3. Technical Context

Arquivos para ler:

- `src/OpenWebUI.Api/Endpoints/ChatEndpoints.cs`
- `src/OpenWebUI.Api/Runs/RunEventWriter.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/WritePlanBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/WorktreeDiffBuiltinTool.cs`
- `src/OpenWebUI.Api/Endpoints/CheckpointEndpoints.cs`
- `src/OpenWebUI.Client/Components/ChatView.razor`
- `src/OpenWebUI.Client/Components/ChatWorkspacePanel.razor`
- models EF/migrations existentes

Arquivos prováveis:

- `src/OpenWebUI.Domain/Entities/RunArtifact*.cs`
- migration EF
- `src/OpenWebUI.Api/Endpoints/ArtifactEndpoints.cs`
- `src/OpenWebUI.Client/Components/ArtifactsPanel.razor`
- testes API e bUnit

## 4. Requirements

- **RF-001**: persistir artifacts com `Id`, `ChatId`, `RunId`, `Type`, `Title`, `Status`, `Version`, `ContentRef`, `Summary`, `CreatedAt`, `UpdatedAt` e metadata JSON.
- **RF-002**: endpoints autenticados devem listar artifacts por chat/run e retornar conteúdo com limite e media type seguro.
- **RF-003**: usuário autorizado pode aprovar/rejeitar/comentar; alterações devem registrar autor/timestamp.
- **RF-004**: a run ativa deve observar feedback de artifact sem depender de polling manual do modelo.
- **RF-005**: `write_plan` deve criar/atualizar artifact `plan`; diffs/checkpoints devem poder registrar artifact `diff` com summary.
- **RF-006**: UI deve mostrar artifacts por run com status, preview e acesso rápido à evidência.
- **RF-007**: conteúdo HTML/Markdown deve ser sanitizado; links/arquivos locais não devem virar navegação insegura.
- **RF-008**: artifacts grandes devem ser truncados no preview e servidos por endpoint com range/limite configurável.
- **RF-009**: apagar chat/run deve respeitar cascade/retention definido; artifacts sensíveis não podem vazar entre usuários.
- **RF-010**: testes devem cobrir API, autorização, lifecycle, sanitização, UI básica e integração de `write_plan`.

## 5. API Contract

Contratos propostos:

```http
GET /api/v1/chats/{chatId}/artifacts?runId=...
GET /api/v1/artifacts/{artifactId}
POST /api/v1/artifacts/{artifactId}/comments
POST /api/v1/artifacts/{artifactId}/status
```

Payload de status:

```json
{"status":"approved|rejected|in_review","comment":"texto opcional"}
```

Erros: `401` não autenticado, `403` sem acesso ao chat/run, `404` artifact inexistente, `413` conteúdo acima do limite.

## 6. Acceptance Criteria

- **Given** uma run em plan mode, **when** `write_plan` grava plano, **then** um artifact `plan` aparece no painel com status inicial adequado.
- **Given** usuário com acesso ao chat, **when** aprova artifact, **then** status fica `approved`, comentário é persistido e a run recebe sinal estruturado.
- **Given** usuário sem acesso ao chat, **when** chama endpoint, **then** recebe `403`/`404` sem vazamento de metadata.
- **Given** markdown com script/link perigoso, **when** preview renderiza, **then** conteúdo é sanitizado.
- **Given** duas versões de plano, **when** a segunda é gravada, **then** a primeira fica `superseded` e o histórico permanece consultável.
- **Given** artifact grande, **when** listado no painel, **then** preview usa summary/truncamento e não bloqueia a UI.

## 7. Task Plan

1. Definir entidade/EF migration e authorization scoping.
2. Implementar endpoints CRUD/status/comments com testes API.
3. Implementar serviço interno de criação/versionamento/sanitização.
4. Integrar `write_plan` e worktree diff/checkpoints.
5. Implementar painel Blazor com preview e ações.
6. Implementar canal de feedback para run ativa.
7. Testes bUnit/API + drift guards + tailwind se `.razor` mudar.
8. Validar build, testes, coverage e abrir PR.

## 8. Organization Guardrails

- Não alterar workflows GitHub.
- Não baixar coverage baselines.
- Não renderizar HTML arbitrário sem sanitização.
- Respeitar ownership multiusuário e auth.
- Mudanças `.razor` exigem regeneração Tailwind e drift guards.
- Implementação só após aprovação.

## 9. Definition of Done

- [ ] SPEC aprovada.
- [ ] Migration reversível criada conforme regra do repo.
- [ ] Endpoints e UI testados.
- [ ] Feedback humano integrado à run ativa ou follow-up documentado.
- [ ] Build/testes/coverage/drift verdes.
- [ ] PR aberto para `main` com template.

## Delivered

- PR #814 merged; implementation and regression tests are in `main`.

# API

> 🇺🇸 [English version](../en/api.md)

Base: `/api/v1` — Minimal APIs em `src/OpenWebUI.Api/Endpoints/`. Auth: `Authorization: Bearer <jwt>` ou `Bearer sk-*`.

| Grupo | Escopo |
|---|---|
| `AuthEndpoints` | registro, login, perfil, logout |
| `UserEndpoints` | perfil, senha, chaves `sk-*`, admin de usuários |
| `GroupEndpoints` | grupos e RBAC |
| `ChatEndpoints` | CRUD de chats/mensagens, completions (SSE), share, fixar, pastas, arquivos |
| `ChatRunEndpoints` | runs desacopladas: steer/queue, stream replay (`lastSeq`), diff, pause/resume |
| `ChatJobEndpoints` | jobs em background de runs (`shell_exec` & cia.) |
| `SubagentWorkspaceEndpoints` | workspace paralelo de sub-agentes: snapshot owner-scoped, stream estrutural (SSE com replay `lastSeq`), retry de run terminal e síntese final |
| `CheckpointEndpoints` | checkpoints/revert do workspace |
| `WorkspaceEndpoints` | folders, prompts, memories, notes, models custom |
| `WorkspaceFileEndpoints` | arquivos do workspace |
| `FileEndpoints` | upload/listagem/conteúdo/exclusão de arquivos do usuário em `/api/v1/files` |
| `WorkspaceTestRunEndpoints` | execução de testes da worktree (aba Testes) |
| `ModelEndpoints` | listagem e modelos custom |
| `ComboEndpoints` | combos de modelos com failover (strategies, RPM/TPM, cooldown) |
| `AgentEndpoints` | catálogo de agentes do workspace (`*.agent.md` + builtin) |
| `AgentPersonaEndpoints` | personas de agente (prompt, modelo, guardrails, audit, dispatch) |
| `ExternalAgentEndpoints` | detecção de CLIs de agente locais (Claude Code, OpenCode, …) |
| `RepoSkillEndpoints` | skills/commands do repo vinculado + escopo `~/.agents` |
| `ToolEndpoints` | registro/invocação de tools builtin |
| `McpEndpoints` / `UserMcpEndpoints` | servidores MCP (admin + por usuário) |
| `SecretEndpoints` | secrets de agente (global admin + override por usuário) |
| `AutomationEndpoints` | automações agendadas (prompt/skill/mcp/reminder/webhook) |
| `AutomationHookEndpoints` | webhooks inbound vinculados a chats, incluindo configuração inline de pr-review |
| `HookEndpoints` | lifecycle hooks do workspace/repo: resolução, escrita admin, trust e dry-run |
| `CalendarEndpoints` | calendário mensal de execuções |
| `NotificationEndpoints` | notificações in-app + Web Push (VAPID) |
| `ChannelEndpoints` | canais/DMs com realtime |
| `KnowledgeEndpoints` / `RetrievalEndpoints` | coleções, embeddings, retrieval (RAG) |
| `EvaluationEndpoints` | feedback 👍/👎 de mensagens |
| `TaskEndpoints` | título, follow-ups, tags via LLM |
| `AnalyticsEndpoints` | tokens/custos/runs, leaderboard (admin); observabilidade operacional de runs agentic em `GET /analytics/agentic` — ver [runbook](runbooks/agentic-observability.md) |
| `IdeEndpoints` | backend da Web IDE (`/ide`) |
| `LspEndpoints` | status, sync de doc, diagnósticos, hover |
| `TerminalEndpoints` / `TerminalPtyEndpoints` | config + sessões PTY (WS) |
| `BrowserToolEndpoints` | config/sessão do browser do agente (Playwright) |
| `N8nEndpoints` | integração n8n (list/trigger workflows) |
| `ImageEndpoints` / `VideoEndpoints` | geração de imagem/vídeo |
| `AudioEndpoints` | STT/TTS server-side |
| `OAuthEndpoints` / `SamlEndpoints` / `ScimEndpoints` | SSO corporativo + provisioning |
| `GitHubEndpoints` | integração GitHub (repos, PRs, token) |
| `PluginEndpoints` | plugins/functions externas |
| `PreviewEndpoints` | preview de apps/artefatos |
| `MaintenanceEndpoints` | retenção de chats/memórias (dry-run + run-now) |
| `PassthroughEndpoints` | proxy Ollama/OpenAI (`/ollama/...`, `/openai/...`) |
| `ConfigEndpoints` | `/api/config` feature flags, conexões diretas |
| `ApiEndpoints` | `/api/config`, `/health`, conexões de providers |
| `UtilsEndpoints` | utilitários diversos |
| `AdminPolicyEndpoints` | políticas administrativas, simulação e denials |
| `ArtifactEndpoints` | artifacts de chat, comentários e status |
| `AttentionEndpoints` | inbox de atenção e marcação de visto |
| `CustomizeEndpoints` | hub Customize: knowledge, skills e importação admin |
| `EvalEndpoints` | datasets, casos, runs, resultados e baselines de evals |
| `FeatureFlagEndpoints` | leitura efetiva e escrita admin de feature flags |
| `FrameworkAssetsEndpoints` | infraestrutura interna de boot WASM (`/framework-assets`) |
| `GatewayEndpoints` | canais/peers do messaging gateway, pairing, deliveries e webhook inbound |
| `GenContextEndpoints` | contexto gerado/upsert do usuário |
| `InsightsEndpoints` | insights por chat e agregados admin |
| `InstinctEndpoints` | instincts aprendidos e evolução para skills |
| `LoopEndpoints` | loops de sessão por chat |
| `McpOAuthEndpoints` | OAuth de servidores MCP do usuário + callback |
| `PermissionEndpoints` | regras, aprovações e sugestões de permissões |
| `PlanEndpoints` | listagem de planos do workspace/repo |
| `ReferenceEndpoints` | referências externas, aliases, tree e refresh |
| `RepoWikiEndpoints` | wiki organizacional por repositório e sugestões admin |
| `RpcEndpoints` | `POST /api/v1/rpc` JSON-RPC 2.0 |
| `SandboxEndpoints` | status/configuração de sandbox em `/api/v1/system` |
| `ThemeEndpoints` | temas customizados e tema ativo |
| `UsageEndpoints` | uso/budget do usuário, lifecycle e políticas admin |

## Convenções

- Erros de provider → status de erro (`404`/`502`), nunca payload enlatado.
- Seed de conexões por env na primeira inicialização.
- `DatabaseMigrator` aplica EF Core Migrations no startup; bases legadas (sem `__EFMigrationsHistory`) são baselinadas sem recriar tabelas.

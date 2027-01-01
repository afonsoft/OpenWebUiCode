# API

> 🇧🇷 [Versão em português](../pt/api.md)

Base: `/api/v1` — Minimal APIs in `src/OpenWebUI.Api/Endpoints/`. Auth: `Authorization: Bearer <jwt>` or `Bearer sk-*`.

| Group | Scope |
|---|---|
| `AuthEndpoints` | registration, login, profile, logout |
| `UserEndpoints` | profile, password, `sk-*` keys, user admin |
| `GroupEndpoints` | groups and RBAC |
| `ChatEndpoints` | chat/message CRUD, completions (SSE), share, pin, folders, files |
| `ChatRunEndpoints` | detached runs: steer/queue, stream replay (`lastSeq`), diff, pause/resume |
| `ChatJobEndpoints` | background run jobs (`shell_exec` etc.) |
| `SubagentWorkspaceEndpoints` | parallel subagent workspace: owner-scoped snapshot, structural stream (SSE with `lastSeq` replay), terminal run retry and final synthesis |
| `CheckpointEndpoints` | workspace checkpoints/revert |
| `WorkspaceEndpoints` | folders, prompts, memories, notes, custom models |
| `WorkspaceFileEndpoints` | workspace files |
| `FileEndpoints` | user file upload/listing/content/deletion under `/api/v1/files` |
| `WorkspaceTestRunEndpoints` | worktree test execution (Tests tab) |
| `ModelEndpoints` | listing and custom models |
| `ComboEndpoints` | failover model combos (strategies, RPM/TPM, cooldown) |
| `AgentEndpoints` | workspace agent catalog (`*.agent.md` + builtin) |
| `AgentPersonaEndpoints` | agent personas (prompt, model, guardrails, audit, dispatch) |
| `ExternalAgentEndpoints` | local agent CLI detection (Claude Code, OpenCode, …) |
| `RepoSkillEndpoints` | linked-repo skills/commands + `~/.agents` scope |
| `ToolEndpoints` | builtin tool registration/invocation |
| `McpEndpoints` / `UserMcpEndpoints` | MCP servers (admin + per-user) |
| `SecretEndpoints` | agent secrets (admin-global + per-user override) |
| `AutomationEndpoints` | scheduled automations (prompt/skill/mcp/reminder/webhook) |
| `AutomationHookEndpoints` | inbound webhooks bound to chats, including pr-review inline configuration |
| `HookEndpoints` | workspace/repo lifecycle hooks: resolution, admin writes, trust and dry-run |
| `CalendarEndpoints` | monthly execution calendar |
| `NotificationEndpoints` | in-app notifications + Web Push (VAPID) |
| `ChannelEndpoints` | realtime channels/DMs |
| `KnowledgeEndpoints` / `RetrievalEndpoints` | collections, embeddings, retrieval (RAG) |
| `EvaluationEndpoints` | 👍/👎 message feedback |
| `TaskEndpoints` | LLM title, follow-ups, tags |
| `AnalyticsEndpoints` | tokens/costs/runs, leaderboard (admin); agentic-run operational observability at `GET /analytics/agentic` — see [runbook](runbooks/agentic-observability.md) |
| `IdeEndpoints` | Web IDE backend (`/ide`) |
| `LspEndpoints` | status, document sync, diagnostics, hover |
| `TerminalEndpoints` / `TerminalPtyEndpoints` | config + PTY sessions (WS) |
| `BrowserToolEndpoints` | agent browser config/session (Playwright) |
| `N8nEndpoints` | n8n integration (list/trigger workflows) |
| `ImageEndpoints` / `VideoEndpoints` | image/video generation |
| `AudioEndpoints` | server-side STT/TTS |
| `OAuthEndpoints` / `SamlEndpoints` / `ScimEndpoints` | enterprise SSO + provisioning |
| `GitHubEndpoints` | GitHub integration (repos, PRs, token) |
| `PluginEndpoints` | external plugins/functions |
| `PreviewEndpoints` | app/artifact previews |
| `MaintenanceEndpoints` | chat/memory retention (dry-run + run-now) |
| `PassthroughEndpoints` | Ollama/OpenAI proxy (`/ollama/...`, `/openai/...`) |
| `ConfigEndpoints` | `/api/config` feature flags, direct connections |
| `ApiEndpoints` | `/api/config`, `/health`, provider connections |
| `UtilsEndpoints` | miscellaneous utilities |
| `AdminPolicyEndpoints` | admin policies, simulation and denials |
| `ArtifactEndpoints` | chat artifacts, comments and status |
| `AttentionEndpoints` | attention inbox and mark-as-seen |
| `CustomizeEndpoints` | Customize hub: knowledge, skills and admin import |
| `EvalEndpoints` | eval datasets, cases, runs, results and baselines |
| `FeatureFlagEndpoints` | effective read and admin write of feature flags |
| `FrameworkAssetsEndpoints` | internal WASM boot infrastructure (`/framework-assets`) |
| `GatewayEndpoints` | messaging gateway channels/peers, pairing, deliveries and inbound webhook |
| `GenContextEndpoints` | user generated context get/upsert |
| `InsightsEndpoints` | per-chat insights and admin aggregates |
| `InstinctEndpoints` | learned instincts and evolution into skills |
| `LoopEndpoints` | per-chat session loops |
| `McpOAuthEndpoints` | user MCP server OAuth + callback |
| `PermissionEndpoints` | permission rules, approvals and suggestions |
| `PlanEndpoints` | workspace/repo plan listing |
| `ReferenceEndpoints` | external references, aliases, tree and refresh |
| `RepoWikiEndpoints` | per-repository organizational wiki and admin suggestions |
| `RpcEndpoints` | `POST /api/v1/rpc` JSON-RPC 2.0 |
| `SandboxEndpoints` | sandbox status/configuration in `/api/v1/system` |
| `ThemeEndpoints` | custom themes and active theme |
| `UsageEndpoints` | user usage/budget, lifecycle and admin policies |

## Conventions

- Provider errors → error status (`404`/`502`), never a canned payload.
- Connection seeding through env happens on first startup.
- `DatabaseMigrator` applies EF Core Migrations at startup; legacy databases (without `__EFMigrationsHistory`) are baselined without recreating tables.

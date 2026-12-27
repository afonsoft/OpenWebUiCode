# OpenWebUiCode - Open-WebUI+Code — .NET (Coding Agent Edition)

A migration of [Open WebUI](https://github.com/open-webui/open-webui) to
**.NET 10 · C# 14 · Blazor WebAssembly** (SvelteKit + FastAPI → ASP.NET Core + Blazor),
faithful to the original layout and configuration — **extended into a full coding-agent
platform** in the spirit of [opencode](https://github.com/sst/opencode): repo-bound
chats running on dedicated git worktrees, sub-agents in parallel, mid-run steering,
durable memory, scheduled routines, a VS Code-style IDE and a worktree review
pipeline.

[![CI Build & Test](https://github.com/afonsoft/OpenWebUiCode/actions/workflows/ci-build-test.yml/badge.svg)](https://github.com/afonsoft/OpenWebUiCode/actions/workflows/ci-build-test.yml)
[![Code Quality](https://github.com/afonsoft/OpenWebUiCode/actions/workflows/code-quality.yml/badge.svg)](https://github.com/afonsoft/OpenWebUiCode/actions/workflows/code-quality.yml)
[![Security Scan](https://github.com/afonsoft/OpenWebUiCode/actions/workflows/security-scan.yml/badge.svg)](https://github.com/afonsoft/OpenWebUiCode/actions/workflows/security-scan.yml)
[![Accessibility Audit](https://github.com/afonsoft/OpenWebUiCode/actions/workflows/a11y-audit.yml/badge.svg)](https://github.com/afonsoft/OpenWebUiCode/actions/workflows/a11y-audit.yml)
[![Quality Gate](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=alert_status)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Bugs](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=bugs)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Vulnerabilities](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=vulnerabilities)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Code Smells](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=code_smells)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Coverage](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=coverage)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Duplicated Lines](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=duplicated_lines_density)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Maintainability Rating](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=sqale_rating)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Reliability Rating](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=reliability_rating)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Security Rating](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=security_rating)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Technical Debt](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=sqale_index)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Lines of Code](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=ncloc)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)

> **Versão em português:** [README.pt-BR.md](README.pt-BR.md)

## Vision

**Business vision:** turn Open WebUI into a dependable coding-agent control plane for
individuals and teams: every coding run is isolated in its own repository worktree,
auditable through durable run events, reviewable before merge and safe to operate with
explicit permission boundaries.

**Technical vision:** preserve upstream Open WebUI parity while evolving the .NET fork as
a modular agent runtime. Domain and application contracts stay framework-independent;
infrastructure owns persistence, providers, sandboxing and external integrations; the API
hosts durable orchestration; the Blazor client remains a thin operational interface.

## Open WebUI (original) vs opencode vs oh-my-pi vs this fork

The agent roadmap was benchmarked against [opencode](https://github.com/sst/opencode)
(incl. the [alltomatos/opencode](https://github.com/alltomatos/opencode) fork —
see [the full analysis](docs/analise-fork-alltomatos-opencode.md)) and
[oh-my-pi](https://github.com/can1357/oh-my-pi), whose session-tree, advisor and
context-tooling design shaped several features below.

| Capability | Open WebUI | opencode | oh-my-pi | **This fork (.NET/Blazor)** |
|---|---|---|---|---|
| Chat + streaming,<br>multi-provider | ✅ Ollama/OpenAI,<br>RAG/pipelines | ✅ any LLM<br>via gateway | ✅ multi-provider<br>(TUI) | ✅ parity +<br>OmniRoute-friendly |
| Repo/workspace<br>bound to session | ❌ single<br>workspace | ✅ per-project | ✅ per-project | ✅ **per-chat git<br>worktree** — strict<br>scope, global<br>never leaks |
| Sub-agents /<br>parallel sessions | ❌ | ✅ task tool<br>+ sessions | ✅ declarative<br>`.md` task agents | ✅ `delegate_task`<br>(+ `*.agent.md`),<br>depth ≤3, worktree-<br>isolated |
| Declarative<br>workflow engine | ❌ | ❌ | ❌ | ✅ `run_workflow` — llm/<br>parallel/tool/validate/<br>commit/gate steps,<br>`when` conditions,<br>named workflows |
| Review before<br>merge | ❌ | ✅ orchestrator<br>reviews diffs | ❌ | ✅ `worktree_diff` /<br>`worktree_merge` +<br>auto-merge opt-in |
| Steer/queue<br>mid-run input | ❌ | ✅ durable<br>steer/queue | ❌ | ✅ `…/runs/{id}/steer`<br>(steer + queue) |
| Durable agent<br>memory | ❌ | ✅ memory tools<br>+ auto-sync | ✅ memory tools | ✅ `memory_save` /<br>`memory_search` + 6h<br>auto-distill `auto:*` |
| Routines /<br>reminders | ❌ | ✅ routine tool<br>+ scheduler | ❌ | ✅ `routine`/`reminder`<br>+ `once` schedules |
| Task list tool | ❌ | ✅ todo write | ✅ | ✅ `todo_write`,<br>stable ids |
| Context<br>compaction | ❌ | ✅ auto-summarize | ✅ auto + on-demand,<br>with pruning | ✅ LLM summary +<br>pruning + digest +<br>`history://` recovery |
| Parent/child<br>run tree UI | ❌ | ✅ session tree | ✅ session tree | ✅ sidebar tree +<br>badge + parent<br>markers |
| Parallel runs<br>console | ❌ | ✅ | ✅ | ✅ "Active runs"<br>sidebar |
| Runs survive<br>browser close | partial | ✅ | ✅ | ✅ server-side +<br>`Last-Event-ID` |
| Session branching<br>(fork any turn) | ❌ | ❌ | ✅ `parentId` +<br>`/fork` | ✅ `ParentId`/`Leaf`<br>tree + "branch<br>from here" + summary |
| Model roles +<br>fallback chains | ❌ single model | partial | ✅ `modelRoles` +<br>`fallbackChains` | ✅ `tasks`/`memory` /<br>`advisor` + vision<br>capability map |
| Tool approval<br>tiers | binary<br>approve-all | ✅ permission<br>model | ✅ tier + tool policy<br>+ user override | ✅ `Read`/`Write`/`Exec`,<br>fail-closed, per-tool<br>overrides |
| Advisor /<br>watchdog | ❌ | ❌ | ✅ read-only 2nd<br>opinion | ✅ advisor inspects<br>runs + stale-run<br>watchdog replaces<br>stalled runs |
| Agent-directed<br>context | ❌ | partial | ✅ `checkpoint`/`rewind`,<br>`context_notes`,<br>`new_context`,<br>`context_save`/`recovery`/`<br>compact` | ✅ same trio + pruning<br>+ `history://` |
| Layered config +<br>provenance | env + admin UI | partial | ✅ env>runtime>overlay><br>project>global | ✅ global/admin/user<br>layers + source |
| Declarative<br>agent defs | ❌ | ✅ AgentUI | ✅ `.md` + frontmatter | ✅ `*.agent.md` (tools,<br>model, spawns) via<br>`delegate_task` |
| Plan mode →<br>structured output | ❌ | ✅ plan/build<br>modes | ❌ | ✅ `/plan` → **SPEC SDD**<br>markdown; `plan_exit`<br>validates + saves to<br>`.openwebui/plans/` |
| Media attachments<br>in chat | ✅ uploads | partial | ❌ | ✅ composer thumbnails,<br>inline + click-enlarge,<br>vision analysis |

## Screenshots

| Adaptive/Fusion picker | Leader + Sidekick pair |
|---|---|
| ![Fusion first in the model selector](docs/screenshots/fusion-selector.png) | ![Leader and Sidekick selects](docs/screenshots/fusion-pair.png) |

| Leader delegating to a sub-agent | Reviewed fusion answer |
|---|---|
| ![builtin_delegate_task mid-run](docs/screenshots/fusion-delegation.png) | ![completed fusion run](docs/screenshots/fusion-completed.png) |

| Delegated sub-agents in parallel | Session tree + completion markers |
|---|---|
| ![delegate_task spawning two child runs](docs/screenshots/delegate-parallel.png) | ![parent markers + subtask tree](docs/screenshots/parent-notify.png) |

| Active-runs console | Sub-session with parent link + approval |
|---|---|
| ![sidebar active runs](docs/screenshots/runs-parallel.png) | ![child chat approval card](docs/screenshots/subsession-approval.png) |

| Per-chat repo binding | Routines & reminders |
|---|---|
| ![workspace repo picker](docs/screenshots/repo-binding-picker.png) | ![automations page](docs/screenshots/automations.png) |

| VS Code-style IDE | Model combos | Agents & personas |
|---|---|---|
| ![IDE workbench](docs/screenshots/ide-workbench.png) | ![Settings → Combos](docs/screenshots/settings-combos.png) | ![Settings → Agentes](docs/screenshots/settings-agents.png) |

| Chat (light/dark) | Workspace panel | Terminal PTY |
|---|---|---|
| ![chat](docs/screenshots/chat-light.png) | ![workspace](docs/screenshots/workspace-panel.png) | ![terminal](docs/screenshots/terminal.png) |

| Permissions v2 rules | Auth (pt-BR) |
|---|---|
| ![Settings → Permissões](docs/screenshots/settings-permissions.png) | ![auth](docs/screenshots/auth-light.png) |

## Agent features (new — additive layer over upstream parity)

- **Server-side dev orchestrator (`dev_pipeline` / `run_workflow`)** — a chat
  prompt can launch a durable pipeline that runs entirely on the server:
  implement → test → validate → commit (+ optional push), reporting back to the
  parent chat. `run_workflow` declares custom step graphs — `llm`, `parallel`
  (fan-out to worktree-isolated sibling workers with a shared
  `pipeline_board` coordination board and merge on join), `tool`, `validate`,
  `commit`, `gate` (human approval that parks the run until answered) —
  with `when:` conditions (`passed:key`/`failed:key`), `optional` steps,
  per-step `timeout_sec`, named workflows saved per user, `sub` workflow
  composition and surgical per-item retry on resume. Stalled runs are detected
  by a heartbeat watchdog and replaced along the model chain.
- **Adaptive/Fusion model pair** — first item of the chat model picker: a
  virtual `fusion:{leader}>{sidekick}` ref whose **Leader** (reasoning, plan,
  review) orchestrates the run while every `delegate_task` sub-agent defaults
  to the cheaper **Sidekick**. Both picks are restricted to the effective
  `/api/models` catalog — re-validated server-side against spoofed refs; the
  pair persists per chat (`ModelsJson`) and per browser (`webui.model`,
  `webui.fusion.{leader,sidekick}`), gates budget on both models, auto-injects
  the orchestration toolset (`delegate_task`, `team_task`, `team_message`,
  `team_status`, `agent_catalog`, `run_result`, `todo_write`) plus a
  coordination prompt, and publishes a `fusion` phase + note carrying the
  active pair. Sub-agents communicate through the shared team task list and
  member inboxes; the Leader keeps judgment calls and writes the final answer.
- **`delegate_task`** — spawns a child chat + server-side run: `wait:false` returns
  `childRunId` immediately, `wait:true` (default) blocks up to 300s; `repo` and
  `persona` (a workspace Skill as system prompt) params; depth ≤ 3; each sub-agent
  inherits the parent repo but works in its **own chat-scoped worktree**.
- **Per-chat repo worktrees** — binding a chat to `owner/repo` creates an exclusive
  worktree (`workspaces/{user}/worktrees/{owner}__{repo}/{chatId}`, branch
  `chat/{chatId}`) over a shared base checkout; resolution is strict per chat —
  a new conversation never inherits your global binding. Unbind/archive/delete
  releases the worktree; the base checkout leaves disk when unreferenced, and a
  diverged base self-heals (diverged HEAD preserved as `backup/*`).
- **Three agent modes** — composer selector `chat` / `plan` / `build`: `chat` is
  repo-free (workspace tools denied), `build` requires a bound repo (`PATCH` 400
  otherwise; unbind drops `build`→`chat`; `plan_exit` only promotes with binding).
  Workspace gate covers `delegate_task`, `lsp_*` and `skill`; the format hook
  honors the chat binding's `FormatCommand`.
- **Autonomous decisions** — `smart`/`auto`/`always-allow` presets auto-answer
  `ask_user` prompts that carry options (recommended option, else first) without
  pausing the run; every auto choice emits an auditable `decision_auto` event.
- **Mobile workspace** — touch targets and collapsing chips keep the workspace
  panel, repo picker and IDE reachable on small screens.
- **`run_result` / `worktree_diff` / `worktree_merge`** — collect async results,
  review the child diff, merge explicitly (or `auto_merge` opt-in).
- **Steer & queue** — `POST /api/v1/chats/{id}/runs/{runId}/steer` injects a user
  message into a live run (`steer` = next turn boundary, `queue` = when idle).
- **Agent memory** — `memory_save`/`memory_search`/`memory_learn` with global or
  repository scope, auto-injected `<agent_memory>` block; 6h scheduler distills durable facts into
  `auto:*` memories with per-user watermark + opt-out.
- **Repository wiki** — bound chats receive budgeted `<repo_context>` from
  DeepWiki (public repos only), the organization-wide approved wiki and a compact
  `.agents`/`.claude` memory/wiki index; missing coverage is bootstrapped into
  admin-approved suggestions and managed in `/customize/wiki`.
- **Routines & reminders** — `routine` tool (list/create/update/delete/run_now,
  `once`/`interval`/`daily`/`weekly`) and `reminder` (fires an
  `automation.reminder` notification) over the built-in Automations engine.
- **Context compaction** — when history grows, the pipeline summarizes old turns
  through the configured model and keeps a cutoff kv per chat.
- **Plan mode → SPEC SDD** — `plan` mode (or the `/plan` slash builtin) analyses
  the requirement read-only, then emits a full SPEC SDD markdown: metadata,
  user story, scope, `RF-###` requirements, BDD acceptance criteria, task plan,
  DoD and open questions. `plan_exit` validates the structure (incomplete plans
  are refused with the missing sections), persists to `.openwebui/plans/` and
  only promotes to `build` on user approval.
- **Model roles + fallback chains** — dedicated models for `tasks` (titles,
  follow-ups, tags, compaction), `memory` (distillation) and `advisor`; each
  role resolves through a capability map (e.g. vision) with an ordered fallback
  chain, configurable per layer.
- **Fine-grained tool approval tiers** — every tool declares `Read`/`Write`/
  `Exec` (fail-closed `Exec`); per-tool user overrides can relax but never
  weaken a tool-level deny.
- **Run advisor (watchdog)** — a secondary, read-only model reviews the live
  transcript, can inspect the workspace with its own read tools and injects
  guidance mid-run — with no approval or mutation power.
- **Agent-directed context** — `checkpoint`/`rewind` tool pair (mark → explore
  → collapse), `context_notes` (per-branch notebook that survives rollover) and
  `new_context` (on-request compaction); mechanical pruning elides superseded
  tool results and `history://` URIs recover full pre-compaction turns.
  `context_save`/`context_recovery`/`context_compact` persist versioned context
  snapshots per chat (table `ContextSnapshots`) and compaction auto-triggers at
  `compaction:threshold_tokens` estimated tokens (~256k-token window).
- **Chat branching** — messages form a tree (`ParentId`/`LeafMessageId`);
  "branch from here" forks any turn into a sibling chat, with a branch summary
  for the abandoned path.
- **Declarative agents** — `*.agent.md` files (frontmatter: tools, model,
  spawns) discovered in the repo define named sub-agents, spawnable through
  `delegate_task(agent: "…")`.
- **Layered configuration** — effective settings resolve through
  global → admin → user layers with per-key provenance.
- **Memory pipeline** — scheduled consolidation distills session outcomes into
  the durable memory layers that are re-injected into new runs.
- **Chat media attachments** — image/video thumbnails inside the composer,
  acceptable inline size after send, click-to-enlarge; attached images are
  always analyzed together with the prompt by a vision-capable model.
- **Model combos (failover)** — `priority` / `round-robin` /
  `priority-round-robin` strategies over ordered model lists, shared RPM/TPM
  limits and per-model cooldown; user-scoped or admin-global, managed under
  Settings → Combos.
- **Agent personas** — named personas (system prompt, model, guardrail level,
  tool allowlist) invocable via channels/hooks with a per-persona audit log.
- **External agent registry** — detects local agent CLIs (Claude Code, Codex,
  OpenCode, Devin, Gemini) and bridges them into delegated runs.
- **Global `~/.agents` scope** — skills, commands and `mcp.json` are discovered
  from `~/.agents` plus project `.claude`/`.agents` dirs and merged with the
  workspace catalog.
- **Multi-question `ask_user` forms** — one prompt can carry several questions
  with `options`/`multiple`/`reject`; autonomy presets auto-answer per
  question.
- **Parallel tool calls** — tools marked `SafeInParallel` execute
  concurrently inside a single provider round.
- **Provider resilience** — retry with backoff, `finish_reason=length`
  continuation and context-overflow recovery inside the run pipeline;
  fake-200 billing notices (provider returns HTTP 200 with a "not enough
  credits" body) are reclassified as 402 so the model chain falls through to
  the next provider instead of surfacing the notice as an answer.
- **Headless/API surfaces** — `--headless` one-shot mode (JSON Lines stdout,
  exit code = run status), `POST /api/v1/rpc` (JSON-RPC 2.0) and an ACP
  stdio host (`src/OpenWebUI.Acp`) for editor integration; webhook-triggered
  runs via provider-aware `AutomationHook` with HMAC verification.
- **Automated pull request review** — provider-aware GitHub `pull_request`
  automation hooks run read-only review orchestration, publish versioned
  artifacts and one idempotent PR summary comment; dedicated security review
  and versioned eval datasets/runner are available as an opt-in layer.
- **Messaging gateway** — Telegram, Slack and Microsoft Teams channels with
  signature/JWT validation, mandatory pairing, dedup, thread/conversation
  replies, control-plane commands (`status`, `stop`/`cancel`, `respond`) and
  attention notifications; mutable tool approvals stay web-authenticated only.
- **Durable runs** — persisted run events, checkpoint replay and heartbeat
  ownership: a live run survives an API restart and resumes on drain.
- **Run steps + usage/cost** — per-agent step feed, last-step wrap-up and
  usage/cost metadata per run; the workspace **Changes** tab shows the run
  diff including changes the agent committed.
- **Command expansion** — server-side expansion of repo/workspace slash
  commands with per-run overrides.
- **Web search failover** — `auto` mode rotates across configured providers
  with a per-provider cooldown.
- **Bounded tool output** — oversized tool results spill to a managed file
  (`builtin:big_output`) instead of flooding the context window.
- **Markdown source view** — view/source toggle and copy on assistant
  messages.
- **Encrypted agent secrets vault** — key→value secrets (admin-global + per-user
  overrides) encrypted at rest with ASP.NET Core Data Protection and injected
  into agent process surfaces, with optional per-secret scopes (`shell`,
  `terminal`, `eval`, `scm`); unscoped legacy secrets keep all scopes for
  compatibility. Scopes reduce exposure but are not a credential proxy. The
  GitHub token from the integration is included by default.
- **Browser visual loop** — Playwright browser tools
  (`browser_navigate`/`browser_observe`/`browser_act`/`browser_screenshot`)
  with local OCR for visual-reasoning loops.
- **Settings redesign** — categorized sections (Combos, Agentes, Manutenção,
  …) with a unified save bar.
- **Retention** — daily purge (automation runs >90d, notifications >60d, steers of
  terminal runs >30d) + worktree orphan prune + WAL checkpoint + weekly VACUUM;
  the **Manutenção** settings tab adds chat/memory retention with dry-run and
  "run now".
- **Chat hierarchy** — `ParentChatId`/`ParentRunId`, `GET /chats/{id}/children`,
  nested sidebar tree, completion markers posted back to the parent chat.
- **Persistent sidekick sub-agents** — `delegate_task` with `persistent` +
  `sidekick_id` reuses a named child chat (kv-backed) with a serialized
  `SidekickGate`; builtin `explore`/`general` profiles, `max_nesting` alias and
  foreground/background approval switch (`approve-mutations`/`allow-readonly`).
- **Deferred tool loading** — core/deferred tiers (opt-in `BuiltinTools:Deferred`)
  keep the system prompt light: a `## Available on demand` index plus the
  `builtin_tool_search` loader reveals schemas on demand and merges them per
  iteration; MCP servers defer by volume.
- **Plan mode v2** — builtin `write_plan` tool, 5-phase plan-mode prompt and
  `GET /workspace/repo/plans` listing; approved plans save to
  `.openwebui/plans/`.
- **Lifecycle hooks** — command (`{matcher, command}`) and prompt hooks across
  `PreToolUse`/`PostToolUse`/`Stop`/`SessionStart`/`SessionEnd`/`SubagentStop`/
  `Notification`/`UserPromptSubmit`/`PreCompact`, configured via `.openwebui/
  hooks.json`; workspace/repo hooks execute only after their exact content hash
  is approved for the user+repo/path scope, with failures audited as `untrusted`
  instead of blocking the run. Block decisions inject steering notes into the
  next round.
- **Prompt-injection probe** — tool results pass through a deterministic
  read-only scan before returning to the model. Suspicious content is preserved
  but marked with a compact untrusted-data warning; audits carry only metadata.
  Enabled by default, admin-configurable at `/api/v1/configs/prompt_injection_probe`.
- **Smart permission (LLM judge)** — `smart` preset auto-answers low-risk asks
  and escalates the rest through a per-run LLM classifier with nonce prompt and
  session dedup.
- **Sandboxed execution** — `Sandbox:Enabled` confines `shell_exec`/background
  jobs and lifecycle `command` hooks inside `bubblewrap` (fake home, ro-binds,
  net off) behind a domain-allowlist network proxy; per-scope tool exclusions
  (`lifecycle_hook` exempts hooks deliberately) and a matching `autonomous`
  approval preset; `GET /api/v1/system/sandbox` reports status.
- **Permissions v2** — ordered user rules `{action, resource glob, effect}`
  (last match wins) evaluated between admin policies and risk presets; "Sempre"
  answers persist as per-workdir `SavedApproval`s revocable individually;
  `external_directory` boundary covers file tools + `apply_patch`; all managed
  in Settings → Permissões (see screenshot below).
- **Agent loop pack** — parallelism footer on tool results, `unseen_messages`
  steer readback, `instant_context` restricted-exec collector (`<ANSWER>`
  XML), `extend_context` budget (skips 1 emergency compaction, cap 2), stall
  watchdog nudge (threshold 4) and prompt-cache keepalive during approvals.
- **Token optimization** — Docker images ship RTK (OSS edition) and Caveman
  (`scripts/install-token-optimizers.sh` also installs them manually);
  `shell_exec` rewrites commands through `rtk rewrite` after approval/risk
  gates and compresses large foreground/background shell outputs through
  recoverable Caveman CCR. Admin → Configurações → Features has
  master/RTK/Caveman toggles; provider proxying is intentionally out of the
  default path.

Full details per feature (with screenshots): [docs/en/AGENT-FEATURES.md](docs/en/AGENT-FEATURES.md) · [docs/pt/RECURSOS-AGENTE.md](docs/pt/RECURSOS-AGENTE.md) · Slash command reference: [docs/en/SLASH-COMMANDS.md](docs/en/SLASH-COMMANDS.md) · [docs/pt/COMANDOS-SLASH.md](docs/pt/COMANDOS-SLASH.md)

## Classic features (upstream parity)

- **Chat** with SSE streaming (Ollama / OpenAI-compat), attachments, 👍/👎,
  editing, regeneration, LLM-generated title/follow-ups/tags
- **Decoupled runs** — responses execute server-side; closing/reloading the tab
  does not interrupt; on reopen the client reattaches with `Last-Event-ID` replay
- **Notifications** — in-app toasts, Notification API and Web Push (VAPID)
- **Tool streaming + approval gate** — `tool_call`/`tool_result` on SSE, approval
  presets per chat (readonly/approve/always/**auto by risk** LOW-MED-HIGH), deny
  with instructions for the model to correct course
- **Builtin tools** — `shell_exec` + background jobs, `file_*` (list/read/grep/
  glob/write/edit with diff), `code_interpreter`, `fetch_url`, `web_search`,
  `generate_image`/`generate_video`, `browser_screenshot`, `ask_user`,
  `n8n_list_workflows`/`n8n_trigger`, `todo_write`, `skill`, `lsp_*`, `plan_exit`
- **Workspace panel** — Tasks, Changes (git diff), Jobs, MCPs, Terminal (PTY) and
  run Info; draggable resizer; `/ide` full-screen view
- **Chat/Plan/Build agent modes** + permission modes; **checkpoints & revert**;
  **pause/resume** runs; slash commands from repo skills
- **RAG, Knowledge, Arena, Channels/Notes/Calendar, Admin (users, connections,
  MCP servers, integrations), i18n in 8 locales, PWA offline shell**

## Repository structure

| Path | Responsibility |
|---|---|
| `src/OpenWebUI.Domain` | Framework-independent entities and domain state |
| `src/OpenWebUI.Application` | DTOs, contracts and service interfaces shared by API/client |
| `src/OpenWebUI.Infrastructure` | EF Core/SQLite, providers, agent tools, SCM/worktrees, sandbox, memory, automation and operational services |
| `src/OpenWebUI.Api` | Minimal APIs, durable run orchestration, SSE/SignalR, authentication and WASM hosting |
| `src/OpenWebUI.Client` | Blazor WebAssembly UI, workspace panels, chat streaming and settings screens |
| `src/OpenWebUI.Acp` | ACP stdio host for editor integration |
| `src/OpenWebUI.Mcp` | MCP server exposing Open WebUI capabilities to external agents |
| `tests/` | NUnit API/infrastructure tests plus bUnit client tests |
| `docs/` | Architecture, deployment, CI/CD, agent features, analyses and delivered SPECs |
| `.specs/` | In-flight SPEC SDD documents; delivered SPECs are archived in `docs/specs/` |
| `tools/`, `scripts/` | CI drift guards, quality checks, performance harnesses and maintenance utilities |

## Quickstart

```bash
dotnet restore OpenWebUI.slnx
dotnet build OpenWebUI.slnx --configuration Release
dotnet run --project src/OpenWebUI.Api   # http://localhost:8080
```

Docker (`:3032 → :8080`) — published **multi-arch image (amd64 + arm64)** on
[Docker Hub](https://hub.docker.com/r/afonsoft/open-webui) and GHCR:

```bash
docker run -d -p 3032:8080 -v openwebui-data:/data afonsoft/open-webui
# or compose against the published image (no clone needed)
curl -LO https://raw.githubusercontent.com/afonsoft/OpenWebUiCode/main/docker-compose.hub.yaml
docker compose -f docker-compose.hub.yaml up -d
# or build from source
docker compose up -d --build
```

`docker-compose.prod.yaml` ships a production layout with watchtower
auto-updates (5min poll).

Full Docker guide: [docs/en/DEPLOY-DOCKER.md](docs/en/DEPLOY-DOCKER.md) ·
[docs/pt/DEPLOY-DOCKER.md](docs/pt/DEPLOY-DOCKER.md)

## Tests

```bash
dotnet test OpenWebUI.slnx   # 3000+ API tests + client tests (NUnit)
```

Coverage gate via Coverlet + ratchet (`.ci/coverage-baseline.txt` only goes up).

| Suite | Scale | Coverage measurement |
|---|---:|---|
| API + infrastructure | 3,500+ NUnit tests | Coverlet XML, excluding client/test/migration/generated code |
| Client WASM | 184 bUnit/NUnit tests | Executed in the same solution run; client assembly is excluded from the line-rate gate |
| Gate baseline | ratcheted upward on `main` | 89.87% line / 77.82% branch at the current baseline |


## Quality & CI

| Workflow | Covers |
|---|---|
| `ci-build-test.yml` | Release build, all tests + coverage gate (Coverlet + baseline ratchet in `.ci/`), WASM drift guards, Tailwind freshness, Docker build, admission gate |
| `a11y-audit.yml` | axe-core + usability/visual smoke (Playwright, mobile+desktop) |
| `chat-e2e.yml` | Real-provider chat E2E (secrets-gated, skips green without `LLM_*`) |
| `code-quality.yml` | Qodana + [SonarCloud](https://sonarcloud.io/project/overview?id=afonsoft_open-webui) |
| `security-scan.yml` | CodeQL (C#+JS), gitleaks, actionlint+zizmor, OSV-Scanner, hadolint, Snyk, Trivy |
| `scorecard.yml` | OpenSSF Scorecard (SARIF, weekly) |
| `perf.yml` | Weekly load test — aiohttp harness in `tools/perf/` + aggregate-rps gate |
| `release.yml` | Tag `vX.Y.Z` → artifacts + multi-arch (amd64+arm64) GHCR + Docker Hub image |
| `dockerhub-overview.yml` | Syncs `docs/dockerhub/overview.md` to Docker Hub (manual) |
| `cleanup-artifacts.yml` | Nightly cleanup of artifacts older than 30 days |

Full pipeline & tooling map: [docs/en/CI-CD.md](docs/en/CI-CD.md) ·
[docs/pt/CI-CD.md](docs/pt/CI-CD.md)

## Documentation

- [docs/en/AGENT-FEATURES.md](docs/en/AGENT-FEATURES.md) — agent platform details (EN)
- [docs/pt/RECURSOS-AGENTE.md](docs/pt/RECURSOS-AGENTE.md) — detalhes do modo agente (PT-BR)
- [docs/en/SLASH-COMMANDS.md](docs/en/SLASH-COMMANDS.md) — detailed slash command reference (EN)
- [docs/pt/COMANDOS-SLASH.md](docs/pt/COMANDOS-SLASH.md) — referência detalhada dos comandos slash (PT-BR)
- [docs/en/DOTNET-MIGRATION.md](docs/en/DOTNET-MIGRATION.md) — upstream → .NET parity map (EN) · [pt-BR](docs/pt/MIGRACAO-DOTNET.md)
- [docs/en/architecture/architecture.md](docs/en/architecture/architecture.md) — architecture (Mermaid, EN) · [pt-BR](docs/pt/architecture/architecture.md)
- [docs/en/architecture/implementation-status.md](docs/en/architecture/implementation-status.md) — implementation status of the architectural slices (EN) · [pt-BR](docs/pt/architecture/implementation-status.md)
- [docs/en/runbooks/agentic-observability.md](docs/en/runbooks/agentic-observability.md) — operations runbook for agentic runs (EN) · [pt-BR](docs/pt/runbooks/agentic-observability.md)
- [docs/analise-fork-alltomatos-opencode.md](docs/analise-fork-alltomatos-opencode.md) — opencode-fork analysis that drove the agent roadmap
- `.specs/` — in-flight SPECs; `docs/specs/` — delivered SPECs
- [CHANGELOG.md](CHANGELOG.md)

## Star History

[![Star History Chart](https://api.star-history.com/chart?repos=afonsoft/OpenWebUiCode&type=date&legend=bottom-right)](https://www.star-history.com/?repos=afonsoft%2FOpenWebUiCode&type=date&legend=bottom-right)

## License

MIT — see [LICENSE](LICENSE). Fork of [Open WebUI](https://github.com/open-webui/open-webui); upstream license terms preserved in [LICENSE_NOTICE](LICENSE_NOTICE)/[LICENSE_HISTORY](LICENSE_HISTORY).

# Features

> 🇧🇷 [Versão em português](../pt/features.md)

Detailed upstream parity status: see `docs/en/DOTNET-MIGRATION.md`.

## Implemented

- **Auth**: JWT registration/login, `sk-*` API keys, first user = admin, upstream-faithful auth page.
- **Chat**: streaming conversations (SSE), attachments, 👍/👎 feedback, per-message edit/regenerate, follow-ups, prompt autocomplete, public sharing (`/s/{id}`).
- **Sidebar**: pinned chats, folders, per-chat context menu, search, sections, collapsed rail, user menu.
- **Models**: provider-grouped dropdown selector; custom models; managed or env-seeded Ollama/OpenAI connections.
- **Users**: profile, password, keys; user admin (`/admin`).
- **Workspace**: prompts, custom models, files (`/workspace`).
- **Notes** (`/notes`), **Memories**, **Archived** (`/archived`).
- **Tasks**: LLM-generated titles, follow-ups and tags (`/api/v1/tasks`).
- **IDE/LSP**: diagnostics (squiggles + Problems panel), hover and symbols through per-workdir language servers — `Lsp:*` config (defaults csharp-ls, typescript-language-server, pylsp, vscode-json-languageserver; missing binaries degrade to `unavailable`).
- **Web IDE** (`/ide`): VS Code-style workbench — Explorer/Search/SCM/Outline/Zen views, editor tabs, side Chat/PRs/Tests panels, workspace git diff, real PTY terminal through WebSocket + xterm.js.
- **Detached runs**: responses run on the server — reloading the tab reattaches with stream replay; durable events + heartbeat ownership let a run survive an API restart; cooperative pause/resume; `delegate_task` for subtasks.
- **Provider resilience**: retry with backoff, `finish_reason=length` continuation, context-overflow recovery; concurrent `SafeInParallel` tool calls; bounded tool output with overflow file (`builtin:big_output`).
- **Model combos**: ordered lists with `priority`/`round-robin`/`priority-round-robin` strategies, RPM/TPM limits and per-model cooldown; user or global scope (Settings → Combos).
- **Adaptive model refs**: `fusion:{L1,L2}>{S1,S2}` (Leader/Sidekick orchestration with fallback chains), `chain:{m1,…}` (intra-run fallback) and `adaptive:{m1,…,m4}` (2–4 model pool with per-chat memory — after 3 failures the preferred model yields the start to the last working one, and a 30-minute probe retries M1); phases are published in the stream.
- **Agent personas**: named profiles (system prompt, model, guardrails, tool allowlist) with channel/hook dispatch and audit log (Settings → Agents).
- **External agents**: detection of local CLIs (Claude Code, Codex, OpenCode, Devin, Gemini) enabled per user; global `~/.agents` scope merges skills/commands/`mcp.json` into the workspace.
- **Builtin agent tools**: 30+ tools (`shell_exec` + jobs, `file_*` with diff, `code_interpreter`, `web_search` with `auto` failover, `fetch_url`, `todo_write`, multi-question `ask_user`, `delegate_task`, `agent_catalog`, `apply_patch`, `browser_screenshot`, `browser_navigate`/`browser_act`/`browser_observe`/`browser_close` (per-chat Playwright session, Chromium auto-install/auto-bake in the image, text/OCR self-healing with tesseract), `generate_image`/`generate_video`, `memory_*`, `routine`/`reminder`, `skill`, `lsp_*`, `checkpoint`/`rewind`, `context_notes`, `new_context`, `context_save`/`context_recovery`/`context_compact` (versioned per-chat snapshots), `plan_exit`, `worktree_diff`/`worktree_merge`, n8n), approval gate by preset and LOW-MED-HIGH risk.
- **Workspace panel** in chat: Tasks/Changes (run diff)/Jobs/MCPs/Info tabs, draggable divider.
- **Slash commands**: `/` in the composer — workspace prompts + linked-repo skills/commands, with server-side expansion and per-run overrides.
- **`@` mentions**: `@query` in the composer lists linked-repo files and references (chips, dirs-first, debounce, keyboard selection).
- **Skill `!` trigger**: `!` in the composer lists the effective skill catalog, respects admin/user denials and restrictions, and injects the selected skill content into the prompt.
- **Customize hub** (`/customize`): Knowledge tabs (organizational/personal notes with pin, trigger and per-repo scope), Skills (unified global/personal/repo catalog, import and admin deny), MCPs and Wiki.
- **Session Insights v2**: per-chat XS–XL/category/issue/timeline heuristic classification, on-demand LLM analysis with applicable action items and admin aggregates.
- **Agent secrets**: key→value vault (admin-global + per-user override) encrypted at rest with ASP.NET Core Data Protection, scoped injection (`shell`, `terminal`, `eval`, `scm`) and the integration `GITHUB_TOKEN` included by default. Connector and automation-hook credentials use the internal `server` scope: they are resolved only by the audited server-side broker, never injected into agent processes, and never returned by the API.
- **Settings**: modal with categorized sections (General, Account, Memories, Models, Combos, Agents, Connections, Admin, Maintenance, …) and unified save bar.
- **Maintenance**: per-user chat/memory retention with dry-run and manual execution (Settings → Maintenance).
- **Base prompt**: quality system prompt injected by the server before the custom model prompt.
- **Group channels** with SignalR realtime (`/ws`), `@model` mention, typing/presence.
- **Knowledge/RAG**: collections, embeddings, hybrid vector retrieval (cosine + BM25).
- **Repository context/wiki**: DeepWiki → internal organizational wiki → curated-file index chain; DeepWiki is queried only for verified public repositories, wiki suggestions require admin approval, bootstrap runs in background and the UI lives at `/customize/wiki`; the DeepWiki MCP server is also seeded as a global default.
- **i18n**: 8 locales with no-reload switching.
- **PWA**: manifest + dual-cache service worker (network-first shell / cache-first fingerprinted framework), offline-safe.
- **Voice**: STT/TTS/Call through browser Web Speech API, with configurable server-side fallback/engines (Whisper for STT; ElevenLabs/Azure for TTS).
- **Media generation**: images (OpenAI/ComfyUI) and video (Sora).
- **Automations**: scheduled runs + monthly calendar; inbound webhooks (`/api/v1/hooks/{token}`) with signed first-class Jira, Linear and PagerDuty triggers, provider dedup, structured filters and safe provenance-marked templates.
- **Automated PR review**: provider-aware GitHub hooks for opt-in `pull_request` events, read-only `review-orchestrator` run, versioned artifact, idempotent PR summary comment, optional dedicated security review, opt-in diff-validated inline review comments (formal `COMMENT` reviews only, with caps/fingerprint dedup), and versioned eval dataset/harness.
- **Messaging gateway**: Telegram, Slack and Microsoft Teams channels with signature/JWT validation, mandatory pairing, dedup, rate limit, thread/conversation replies, control-plane commands (`status`, `stop`/`cancel`, `respond`) and attention notifications; mutable tool approvals remain web-authenticated only.
- **Headless/API surfaces**: `--headless` mode, `POST /api/v1/rpc` (JSON-RPC 2.0), ACP stdio host for editors and MCP server for external agents.
- **Auth**: OAuth/OIDC (Google/GitHub/Microsoft), SAML, LDAP, SCIM, groups/RBAC.
- **Admin analytics**: tokens/costs/runs, leaderboard.
- **Notifications**: toast, Notification API and Web Push (VAPID).
- **Theme**: dark/light/system through `.dark` + `localStorage webui.theme`.

## Partial / pending (roadmap)

Boards — see the parity table. Capabilities previously listed here as pending (Customize hub, skill `!` trigger, Session Insights v2 and DeepWiki/wiki context) have already been delivered and are listed under “Implemented”.

# Open WebUI → .NET 10 / Blazor WebAssembly Migration

> 🇧🇷 [Versão em português](../pt/MIGRACAO-DOTNET.md)

Tracking document for the Open WebUI technology migration
(SvelteKit + FastAPI/Python) to **.NET 10 · C# 14 · Blazor WebAssembly**.

> Oct/2026 audit against `open-webui/open-webui` upstream (~v0.11.x,
> 33 routers / ~500 endpoints, 47 page routes, ~250 `DEFAULT_CONFIG` keys).
> The 13 slices of epic `gap-analysis-20261001` were delivered (PRs #29–#41);
> the table below reflects the **current** real state, including what is still
> missing for full parity.

## Target architecture

```
┌─────────────────────────────────────────────┐
│ OpenWebUI.Api (ASP.NET Core 10)             │
│  ├── serves OpenWebUI.Client (Blazor WASM)  │
│  ├── /api/v1/*  (70+ endpoint groups)       │
│  ├── /api/chat/completions  (SSE)           │
│  ├── /ws  (SignalR — realtime channels)     │
│  └── EF Core SQLite (data/openwebui.db)     │
└─────────────────────────────────────────────┘
              │                │
        Ollama /api/*    OpenAI /v1/*
```

## Quantitative summary (audit vs upstream)

| Surface | Upstream | Covered | Gap |
|---|---|---|---|
| Routers (endpoint groups) | 33 | ~31 ✅ / ~2 🟡 documented decision / 0 ⬜ | see table |
| Page routes | 47 | ~46 | only inline functions editing (admin) missing |
| Integration engines | ~15 | ~14 | advanced engine-specific variations |

## Parity by area (upstream router → .NET)

### Migrated ✅

| Area | Notes |
|---|---|
| `auths` — signup/signin/profile/api-key/admin | JWT, first user admin, `sk-*`, pending-user approval |
| `chats` — core | CRUD, search, pin/archive, folders, tags, `/s/{id}` share, clone, import/export, edit/regenerate message |
| `users` — core | Profile, password, timezone, admin CRUD |
| `models` — custom | Workspace CRUD, system prompt + params, toggle |
| `evaluations` — feedback | 👍/👎 + paginated admin list + export + arena battles + ELO leaderboard |
| `files` — upload/serve | Text extraction, `data/uploads/{user}/` outside wwwroot |
| `knowledge` — RAG | Collections, items, embeddings (Ollama/OpenAI), cosine retrieval + `file/add`, `reindex`, `batch/delete` |
| `channels` — group + DM | SignalR `/ws`: `message:new`, `typing`, `presence`, `@model` invokes provider; DMs, threads, reactions, reads, pins, per-channel access grants |
| `groups` — RBAC | CRUD + members + workspace/sharing/chat flags |
| `folders`, `memories`, `notes`, `prompts` | Complete CRUD |
| `tasks` — LLM | Automatic title, follow-ups, tags |
| `tools` — HTTP | Function calling with server-side loop (max 5), URL never exposed |
| `functions`/`pipelines`/`skills` | Admin function registry (manifest+valves), external pipeline servers (pipes as `pipeline:{id}`), skills attachable to models (plugin-ecosystem slice) |
| `images` — OpenAI Images | Generation + admin config + chat button |
| `configs` — core | Connections (masked keys), admin config, feature flags, export/import |
| `analytics` | Admin-only dashboard |
| `notifications` (7 eps) | User/global webhooks, events (`user.pending`, `user.approved`, `automation.failed`), HMAC `X-Webhook-Signature`, `/test`, Settings field |
| `automations` | Schedules (interval/daily/weekly UTC) + runs + run-now + calendar view |
| `calendar` | Real calendars (CRUD) + events + access grants |
| OAuth/OIDC + LDAP | Google/GitHub/Microsoft/OIDC + LDAP bind (auth-sso-rbac slice) |
| SAML 2.0 | SP-initiated (HTTP-POST): metadata, login redirect, ACS with signature/issuer/audience validation + JIT user (enterprise-sso slice) |
| `scim` | Users CRUD + Groups + ServiceProviderConfig + `userName eq` filter, dedicated token (`scim.token`), `active=false` → deactivate |
| EF Migrations | `DatabaseMigrator` + baseline for legacy `webui.db` databases |
| Docker | Multi-stage Dockerfile + simple compose (`.env`) + `docker-compose.full.yaml` (Ollama/Whisper for tests) |

### Partial 🟡 (documented decisions)

| Area | Done | Residual |
|---|---|---|
| `tools` (15 eps) | HTTP tools with server-side loop + **MCP tool servers** (admin registry, `tools/list` discovery, `tools/call` execution — SPEC-20261003) | Arbitrary-code filters/pipes — plugin-ecosystem decision: .NET does not execute user code; filters are declarative |
| `terminals` | Admin terminal servers + HTTP/WS proxy, Jupyter engine in chat, configurable local spawn and embedded Web IDE PTY terminal | Advanced kernel/terminal-server integrations remain dependent on external deployment/configuration |
| Multi-instance | Not implemented — single SQLite persistence (`data/openwebui.db`), local disk uploads and SignalR without backplane (presence/collab notes in memory, single-instance) | `DATABASE_PROVIDER` (Postgres), `REDIS_URL` (backplane), `IFileStorage` S3 and orchestration `/health` — depend on roadmap decision and do not exist in code |

### Phase 3 delivered (Epic #79)

| Area | Delivery |
|---|---|
| Advanced `chats` | Message versions, realtime chat-events, admin list of all chats |
| `knowledge` v2 | `file/add`, `reindex`, `batch/delete` |
| `ollama` management | `pull/create/delete/copy` + `blobs/*` + media passthrough |
| `audio` engines | External Whisper (STT), ElevenLabs and Azure (TTS) |
| `retrieval` v2 | Remaining search engines + rerank through external provider |
| `notes` collab | SignalR collaborative editing (LWW by `UpdatedAt`, presence, cursors) |
| `permissions` | Per-user override beats group + group domains with auto-membership |
| `models` filters | `system_inject`, `params_override`, `regex_redact` (inlet/outlet), `max_tokens_cap` |
| `i18n` | 8 locales (pt-BR, en-US, es, fr, de, it, ja, zh) + manifest + translated `error_code` |
| `utils` | Gravatar (SHA256 identical to upstream), code format, openwebui.com share |
| Rate limiting | Login lockout + token bucket in completions |

## Page routes (frontend)

| Original (SvelteKit) | Blazor | Status |
|---|---|---|
| `/`, `/c/{id}`, `/auth`, `/s/{id}`, `/error` | identical | ✅ |
| `/admin` (users, evals, settings, analytics) | `/admin` (users, groups, analytics, evaluations, flags) | ✅ |
| `/workspace` (models, prompts, knowledge, tools, files) + `create`/`{id}` | `/workspace` + dedicated `create`/`{id}` routes | ✅ |
| `/notes`, `/notes/{id}`, `/notes/new` | identical | ✅ |
| Archived | `/archived` | ✅ |
| `/channels/{id}` | `/channels/{id}` | ✅ |
| `/playground` (+`/completions`,`/images`) | `/playground`, `/playground/completions`, `/playground/images` | ✅ |
| `/automations`, `/automations/{id}` | identical | ✅ |
| `/calendar` | `/calendar` | ✅ |
| `/folders/{id}` | `/folders/{id}` | ✅ |
| `/admin/functions`, `/workspace/functions/*`, `/workspace/skills/*` | admin Functions/Pipelines + `/workspace/skills` (tab) | 🟡 functions through admin tab (inline editing, no dedicated routes) |
| `/watch` | `/watch?v=` | ✅ |

## Design decisions

- **EF Core Migrations** — `DatabaseMigrator` applies `Migrate()` at startup and
  baselines legacy databases created without history.
- **SSE streaming** for completions; **SignalR** for multi-user realtime.
- **Server-only secrets** — the UI never receives keys; tools execute
  server-side with hidden URLs.
- **`data/` outside `wwwroot`** — `openwebui.db` and uploads are never served
  statically (same `.data/` pattern as agent-harness).
- **`UseForwardedHeaders`** — `X-Forwarded-For/Proto/Host` honored for OAuth
  `redirect_uri` and correct cookies behind a proxy.
- **Hybrid voice and execution** — Web Speech, Web Worker and Pyodide WASM remain
  the no-extra-infrastructure client-side path; provider-backed server-side STT/TTS,
  Jupyter through configurable proxy/spawn and the embedded PTY terminal already
  exist as hosted/server-side surfaces when enabled.

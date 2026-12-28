# Migração Open WebUI → .NET 10 / Blazor WebAssembly

> 🇺🇸 [English version](../en/DOTNET-MIGRATION.md)

Documento de acompanhamento da migração de tecnologia do Open WebUI
(SvelteKit + FastAPI/Python) para **.NET 10 · C# 14 · Blazor WebAssembly**.

> Auditoria out/2026 contra `open-webui/open-webui` upstream (~v0.11.x,
> 33 routers / ~500 endpoints, 47 rotas de página, ~250 chaves de
> `DEFAULT_CONFIG`). As 13 slices do epic `gap-analysis-20261001` foram
> entregues (PRs #29–#41); a tabela abaixo reflete o estado real **atual**,
> incluindo o que ainda falta para paridade total.

## Arquitetura alvo

```
┌─────────────────────────────────────────────┐
│ OpenWebUI.Api (ASP.NET Core 10)             │
│  ├── serve OpenWebUI.Client (Blazor WASM)   │
│  ├── /api/v1/*  (70+ grupos de endpoints)   │
│  ├── /api/chat/completions  (SSE)           │
│  ├── /ws  (SignalR — canais realtime)       │
│  └── EF Core SQLite (data/openwebui.db)     │
└─────────────────────────────────────────────┘
              │                │
        Ollama /api/*    OpenAI /v1/*
```

## Resumo quantitativo (auditoria vs upstream)

| Superfície | Upstream | Coberto | Gap |
|---|---|---|---|
| Routers (grupos de endpoints) | 33 | ~31 ✅ / ~2 🟡 decisão documentada / 0 ⬜ | ver tabela |
| Rotas de página | 47 | ~46 | falta apenas edição inline de functions (admin) |
| Engines de integração | ~15 | ~14 | variações avançadas por engine |

## Paridade por área (router upstream → .NET)

### Migrado ✅

| Área | Observação |
|---|---|
| `auths` — signup/signin/profile/api-key/admin | JWT, primeiro usuário admin, `sk-*`, aprovação de pendentes |
| `chats` — core | CRUD, busca, pin/archive, pastas, tags, share `/s/{id}`, clone, import/export, editar/regenerar mensagem |
| `users` — core | Perfil, senha, timezone, admin CRUD |
| `models` — custom | CRUD workspace, system prompt + params, toggle |
| `evaluations` — feedbacks | 👍/👎 + lista admin paginada + export + arena battles + leaderboard ELO |
| `files` — upload/serve | Extração de texto, `data/uploads/{user}/` fora do wwwroot |
| `knowledge` — RAG | Coleções, itens, embeddings (Ollama/OpenAI), retrieval por cosseno + `file/add`, `reindex`, `batch/delete` |
| `channels` — grupo + DM | SignalR `/ws`: `message:new`, `typing`, `presence`, `@modelo` invoca provider; DMs, threads, reações, lidos, pins, access grants por canal |
| `groups` — RBAC | CRUD + membros + flags workspace/sharing/chat |
| `folders`, `memories`, `notes`, `prompts` | CRUD completo |
| `tasks` — LLM | Título, follow-ups, tags automáticas |
| `tools` — HTTP | Function calling com loop server-side (máx. 5), URL nunca exposta |
| `functions`/`pipelines`/`skills` | Registry admin de functions (manifest+valves), servidores de pipelines externos (pipes como `pipeline:{id}`), skills anexáveis a modelos (slice plugin-ecosystem) |
| `images` — OpenAI Images | Geração + config admin + botão no chat |
| `configs` — core | Conexões (chaves mascaradas), admin config, feature flags, export/import |
| `analytics` | Dashboard admin-only |
| `notifications` (7 eps) | Webhooks user/global, eventos (`user.pending`, `user.approved`, `automation.failed`), HMAC `X-Webhook-Signature`, `/test`, campo em Settings |
| `automations` | Agendas (interval/daily/weekly UTC) + runs + run-now + visão calendário |
| `calendar` | Calendários reais (CRUD) + events + access grants |
| OAuth/OIDC + LDAP | Google/GitHub/Microsoft/OIDC + bind LDAP (slice auth-sso-rbac) |
| SAML 2.0 | SP-initiated (HTTP-POST): metadata, login redirect, ACS com validação de assinatura/issuer/audience + JIT user (slice enterprise-sso) |
| `scim` | Users CRUD + Groups + ServiceProviderConfig + filtro `userName eq`, token dedicado (`scim.token`), `active=false` → desativa |
| EF Migrations | `DatabaseMigrator` + baseline de `webui.db` legadas |
| Docker | Dockerfile multi-stage + compose simples (`.env`) + `docker-compose.full.yaml` (Ollama/Whisper p/ testes) |

### Parcial 🟡 (decisões documentadas)

| Área | Feito | Residual |
|---|---|---|
| `tools` (15 eps) | Tools HTTP com loop server-side + **MCP tool servers** (registry admin, discovery `tools/list`, execução `tools/call` — SPEC-20261003) | Filters/pipes em código arbitrário — decisão do plugin-ecosystem: .NET não executa código do usuário; filters são declarativos |
| `terminals` | Terminal servers admin + proxy HTTP/WS, engine Jupyter no chat, spawn local configurável e terminal PTY embutido da Web IDE | Integrações avançadas de kernels/terminal servers seguem dependentes de deployment/configuração externa |
| Multi-instância | Não implementado — persistência única em SQLite (`data/openwebui.db`), uploads em disco local e SignalR sem backplane (presença/notas colab em memória, single-instance) | `DATABASE_PROVIDER` (Postgres), `REDIS_URL` (backplane), `IFileStorage` S3 e `/health` de orquestração — dependem de decisão de roadmap, não existem no código |

### Fase 3 entregue (Epic #79)

| Área | Entrega |
|---|---|
| `chats` avançado | Versões de mensagens, chat-events realtime, lista admin de todos os chats |
| `knowledge` v2 | `file/add`, `reindex`, `batch/delete` |
| `ollama` gerenciamento | `pull/create/delete/copy` + `blobs/*` + passthrough de mídia |
| `audio` engines | Whisper externo (STT), ElevenLabs e Azure (TTS) |
| `retrieval` v2 | Engines de busca restantes + rerank por provider externo |
| `notes` collab | Edição colaborativa SignalR (LWW por `UpdatedAt`, presença, cursores) |
| `permissions` | Override por usuário vence grupo + domínios de grupo com auto-membership |
| `models` filters | `system_inject`, `params_override`, `regex_redact` (inlet/outlet), `max_tokens_cap` |
| `i18n` | 8 locales (pt-BR, en-US, es, fr, de, it, ja, zh) + manifesto + `error_code` traduzido |
| `utils` | Gravatar (SHA256 idêntico ao upstream), code format, share openwebui.com |
| Rate limiting | Lockout de login + token-bucket em completions |

## Rotas de página (frontend)

| Original (SvelteKit) | Blazor | Status |
|---|---|---|
| `/`, `/c/{id}`, `/auth`, `/s/{id}`, `/error` | idênticos | ✅ |
| `/admin` (users, evals, settings, analytics) | `/admin` (usuários, grupos, analytics, avaliações, flags) | ✅ |
| `/workspace` (models, prompts, knowledge, tools, files) + `create`/`{id}` | `/workspace` + rotas dedicadas `create`/`{id}` | ✅ |
| `/notes`, `/notes/{id}`, `/notes/new` | idênticos | ✅ |
| Arquivadas | `/archived` | ✅ |
| `/channels/{id}` | `/channels/{id}` | ✅ |
| `/playground` (+`/completions`,`/images`) | `/playground`, `/playground/completions`, `/playground/images` | ✅ |
| `/automations`, `/automations/{id}` | idênticos | ✅ |
| `/calendar` | `/calendar` | ✅ |
| `/folders/{id}` | `/folders/{id}` | ✅ |
| `/admin/functions`, `/workspace/functions/*`, `/workspace/skills/*` | admin Functions/Pipelines + `/workspace/skills` (aba) | 🟡 functions por aba admin (edição inline, sem rotas dedicadas) |
| `/watch` | `/watch?v=` | ✅ |

## Decisões de design

- **EF Core Migrations** — `DatabaseMigrator` aplica `Migrate()` no startup e faz
  baseline de bases legadas criadas sem histórico.
- **Streaming SSE** para completions; **SignalR** para realtime multiusuário.
- **Segredos somente no servidor** — UI nunca recebe chaves; tools executam
  server-side com URL oculta.
- **`data/` fora do `wwwroot`** — `openwebui.db` e uploads nunca são servidos
  estaticamente (mesmo padrão `.data/` do agent-harness).
- **`UseForwardedHeaders`** — `X-Forwarded-For/Proto/Host` honrados para
  `redirect_uri` de OAuth e cookies corretos atrás de proxy.
- **Voz e execução híbridas** — Web Speech, Web Worker e Pyodide WASM continuam
  como caminho client-side sem infra extra; STT/TTS server-side por providers,
  Jupyter via proxy/spawn configurável e terminal PTY embutido já existem como
  superfícies server-side/hospedadas quando habilitadas.

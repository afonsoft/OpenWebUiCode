# Architecture — Open WebUI .NET

> 🇧🇷 [Versão em português](../../pt/architecture/architecture.md)

Migration of Open WebUI to .NET 10 / Blazor WebAssembly in Clean Architecture.
The `gap-analysis-20261001` parity Epic (13 slices, PRs #29–#41) is delivered.
ADRs for the key decisions are in [README.md](README.md).

## Overview

```mermaid
flowchart LR
    subgraph Browser["Browser (Blazor WebAssembly)"]
        UI["OpenWebUI.Client<br/>Pages + Components"]
        subgraph ClientJS["JS interop (wwwroot/js)"]
            JS1["app.js — theme, scroll, copy,<br/>focus/menu/dialog helpers"]
            JS2["audio.js — STT/TTS (Web Speech)"]
            JS3["codeexec.js — JS Web Worker"]
            JS4["py-worker.js — Python via Pyodide WASM"]
            JS5["terminal.js — xterm lazy-load"]
            SW["service-worker.js — shell cache (PWA)"]
        end
        ApiS["ApiService + ChatStreamService<br/>(HTTP + SSE)"]
        Hub["SignalR client → /ws"]
    end

    subgraph Server["ASP.NET Core 10 (OpenWebUI.Api)"]
        FH["UseForwardedHeaders<br/>(X-Forwarded-For/Proto/Host)"]
        EP["Minimal APIs — 70+ groups<br/>(auth, chats, users, files, models,<br/>knowledge, tools, mcp, n8n,<br/>channels, calendar, automation,<br/>terminal, video, audio, saml, scim…)"]
        WS["SignalR Hub /ws<br/>(realtime channels + terminal PTY)"]
        AuthMW["JWT Bearer + sk-* keys"]
        OAuth["OAuth/OIDC + SAML + SCIM + LDAP"]
        Sched["AutomationScheduler<br/>(BackgroundService, 15s)"]
    end

    subgraph Infra["OpenWebUI.Infrastructure"]
        DB["AppDbContext (EF Core + Migrations)"]
        Prov["ProviderService<br/>Ollama / OpenAI / tool loop"]
        Emb["EmbeddingService + RagService<br/>(vector retrieval)"]
        Img["ImageGenService / AudioService<br/>VideoEngine"]
        Cfg["ConfigService (kv)"]
    end

    subgraph Domain["OpenWebUI.Domain / Application"]
        Ent["Entities (~20 aggregates)"]
        Dto["Contracts/DTOs"]
    end

    subgraph Store["Disk (outside wwwroot — never served)"]
        Vol[("data/openwebui.db<br/>data/uploads/{user}/")]
    end

    UI --> ApiS --> EP
    UI --> Hub --> WS
    UI -.-> ClientJS
    FH --> EP
    EP --> AuthMW
    EP --> DB
    EP --> Prov
    EP --> Img
    EP --> Emb
    Sched --> Prov
    DB --> Ent
    DB --> Vol
    Prov --> Dto
    EP --> Cfg
    WS --> DB

    Prov <--> Ext1["Ollama / OpenAI-compat"]
    Img <--> Ext2["OpenAI Images / provider APIs"]
    Emb <--> Ext1
    OAuth <--> Ext3["Google / GitHub / Microsoft / OIDC / LDAP"]
```

## Layers (Clean Architecture)

| Layer | Project | Contents | Depends on |
|-------|---------|----------|------------|
| Domain | `src/OpenWebUI.Domain` | EF entities (User, Chat, Channel, Knowledge, Tool, Automation…) | — |
| Application | `src/OpenWebUI.Application` | Contracts/DTOs and service interfaces | Domain |
| Infrastructure | `src/OpenWebUI.Infrastructure` | `AppDbContext`, EF Migrations, services (JWT, providers, embeddings, images, automations, LDAP), agent tools, shell/eval/debug kernels, SCM/worktrees and sandbox | Application |
| Api | `src/OpenWebUI.Api` | Host, minimal endpoints, SignalR, WASM hosting | Infrastructure |
| Client | `src/OpenWebUI.Client` | Blazor WASM (pages, components, ApiService, LocalizationService) | Application |

## Coding agent runtime

In addition to the classic layers, the infrastructure contains an agent runtime composed of:

- **Builtin chat tools** (`src/OpenWebUI.Infrastructure/ChatTools`) for files, shell,
  SCM, LSP, eval, debug, browser and workflows. Each tool declares an approval tier
  (`Read`/`Write`/`Exec`) and goes through workspace/permission policies.
- **Per-chat worktrees** (`WorkspaceRepoService`/`WorktreeService`) isolating
  parallel changes in their own branches and directories, with explicit merge/review.
- **Confined execution** (`Sandbox`) using bubblewrap when available, fake HOME,
  read-only binds, proxy with allowlist and minimal `/dev`.
- **Persistent loops** for shell, Python eval and DAP debug, keeping state between
  calls without leaking removed credentials or allowing cross-user eviction.
- **Durable run pipeline** in the API, with persisted events, steering/queue,
  checkpoint/replay, heartbeat ownership and recovery after restart.

## Sequence — chat completion with RAG + tools

```mermaid
sequenceDiagram
    participant U as Client (Blazor)
    participant A as OpenWebUI.Api
    participant S as Infra Services
    participant P as Provider (Ollama/OpenAI)
    participant T as Tool URL (server-side)

    U->>A: POST /api/chat/completions (JWT/sk-*)
    A->>S: resolve custom model + memories + attachments
    S->>S: RagService: embeddings → top-k excerpts
    A->>P: POST /chat/completions (stream)
    loop tool calling (max. 5 rounds)
        P-->>A: tool_calls
        A->>T: POST tool.url (args) — URL never leaves the server
        T-->>A: result → injected as tool message
        A->>P: continue stream
    end
    P-->>U: SSE tokens → MessageBubble
    A->>S: persist Chat + Messages (composite PK ChatId,Id)
    A-->>U: follow-ups + title (tasks endpoints)
```

## Deployment

```mermaid
flowchart TB
    subgraph Proxy["Reverse proxy (nginx/Cloudflare)"]
        RP["TLS termination<br/>X-Forwarded-For/Proto/Host"]
    end
    subgraph App["openwebui container"]
        Api["OpenWebUI.Api :8080"]
        Vol[("/app/data (volume)<br/>openwebui.db + uploads/")]
        Api --- Vol
    end
    Ollama["ollama (optional)<br/>OLLAMA_BASE_URL"]

    Browser["Browser"] -->|"HTTPS + WSS"| RP --> Api
    Api --> Ollama
```

Behind a proxy the app needs `UseForwardedHeaders` — without it `Request.Scheme`
returns `http` and the OAuth `redirect_uri` is generated incorrectly (same pattern
as `agent-harness`). The `data/` directory stays outside `wwwroot`: neither
`MapStaticAssets` nor `MapFallbackToFile` exposes it.

## WASM boot (client)

Blazor WebAssembly loading path, with the `/framework-assets/{stem}/{ext}`
mirror that survives proxies blocking `.dat`/`.wasm`, and the modules kept off
the critical boot path (xterm.js, Pyodide — loaded on demand):

```mermaid
flowchart TD
    IDX["index.html<br/>(defer scripts · splash · no xterm at boot)"]
    IDX --> BOOT["js/boot.js<br/>(autostart=false — manual boot)"]
    IDX --> CSS["css/tailwind.css<br/>(generated and committed Tailwind v4)"]

    BOOT --> FA{"asset _framework/*<br/>has .js extension?"}
    FA -->|"yes (.js)"| DIR["GET /_framework/*<br/>(MapStaticAssets + fingerprint)"]
    FA -->|"no (.dat/.wasm/…)"| MIR["GET /framework-assets/{stem}/{ext}<br/>(mirror without original extension)<br/>?enc=b64 anti-sniffing fallback"]

    DIR --> WASM["blazor.webassembly.js<br/>→ dotnet.wasm → *.dll"]
    MIR --> WASM

    WASM --> ROUTER["App.razor / Router<br/>FocusOnNavigate → h1[tabindex=-1]"]
    I18N["i18n/{lang}.json<br/>(8 locales · loaded at boot<br/>switch without reload)"] --> ROUTER
    ROUTER --> READY["✅ interactive UI"]

    subgraph Lazy["Lazy on demand (outside boot)"]
        XT["terminal.js → xterm.js<br/>(only when opening TerminalView)"]
        PY["py-worker.js → Pyodide WASM<br/>(only when executing Python)"]
        SW["service-worker.js<br/>shell cache (PWA)"]
    end
    READY -.-> Lazy

    BOOT -->|fatal failure| ERR["boot error-ui<br/>(localized en/pt copy)"]
```

Editable source: [openwebui_flow_client-boot.mmd](openwebui_flow_client-boot.mmd).

## CI/CD pipeline

GitHub Actions workflows and their gates. The `Tests + Coverage Gate` blocks
merge below the `.ci/` baselines; the `Coverage Baseline Ratchet` only runs on
push to `main` and raises the baseline automatically; the drift guards
(css-classes · form-a11y · i18n-parity) run inside
`Blazor WASM Client Validation`:

```mermaid
flowchart LR
    PR["push / pull_request"] --> CI["ci-build-test.yml"]
    PR --> SEC["security-scan.yml"]
    PR --> QUAL["code-quality.yml"]
    PR --> A11Y["a11y-audit.yml"]
    PR --> E2E["chat-e2e.yml"]
    TAG["tag v*"] --> REL["release.yml"]
    MAN["workflow_dispatch"] --> DH["dockerhub-overview.yml"]

    subgraph CI["ci-build-test.yml"]
        B["Build OpenWebUI (.NET 10)"]
        T["Tests + Coverage Gate (NUnit)<br/>line ≥ baseline · branch ≥ baseline"]
        R["Coverage Baseline Ratchet<br/>(only push to main — raises baseline)"]
        TW["Tailwind CSS up to date"]
        WV["Blazor WASM Client Validation<br/>+ drift guards"]
        DK["Docker Image Build"]
        B --> T --> R
        B --> WV
        B --> DK
    end

    subgraph SEC["security-scan.yml"]
        CQ["CodeQL (csharp + javascript)"]
        TV["Trivy Container Scan"]
        SN["Snyk Security"]
    end

    subgraph EXT["external checks (apps)"]
        GG["GitGuardian Security Checks"]
        DV["Devin Review"]
    end
    PR --> EXT

    subgraph QUAL["code-quality.yml"]
        QD["Qodana Analysis"]
        SQ["SonarQube Analysis"]
    end

    subgraph A11Y["a11y-audit.yml"]
        AX["axe-core<br/>(mobile 375px + desktop)"]
    end

    subgraph E2E["chat-e2e.yml"]
        CE["Chat E2E with real provider<br/>(LLM_* secrets gate)"]
    end

    subgraph REL["release.yml"]
        VT["Validate Version Tag"]
        BR["Build Release Artifacts<br/>(binaries by RID)"]
        PB["Publish → GHCR + Release"]
        VT --> BR --> PB
    end
```

Editable source: [openwebui_flow_ci-pipeline.mmd](openwebui_flow_ci-pipeline.mmd).
The three classic diagrams also have `.mmd` sources:
[system-overview](openwebui_flow_system-overview.mmd),
[chat-rag-tools](openwebui_sequence_chat-rag-tools.mmd),
[deploy](openwebui_flow_deploy.mmd).

## Key decisions

- **Persistence**: SQLite through EF Core Migrations (`DatabaseMigrator` creates
  a baseline for legacy `webui.db`). Composite key `(ChatId, Id)` in messages.
- **Secrets**: provider keys stay on the server (`ConfigEntry` kv,
  masked in the API); tool URLs never return to the client.
- **Realtime**: SignalR `/ws` for channels — `message:new`, `typing`, `presence`.
- **RAG**: provider embeddings + cosine search in SQLite
  (without external vector store).
- **Voice/execution**: Web Speech API, JS Web Worker and Pyodide WASM as the
  client-side path; server-side STT/TTS, configurable Jupyter and embedded PTY
  terminal as hosted surfaces when enabled.
- **PWA**: manifest + shell service worker; `Cache-Control: no-cache` on the
  document to avoid reload loops.
- **i18n**: dictionaries `wwwroot/i18n/{lang}.json` loaded during WASM boot,
  language switch without reload.
- **CI/CD**: `ci-build-test` (coverage gate + ratchet), `code-quality`
  (Qodana/Sonar), `security-scan` (CodeQL/Trivy), `release` (GHCR + binaries).

## Out of scope (deferred in SPECs / gap-analysis)

The known remaining gaps are narrower: Postgres/Redis backplane for
multi-instance, openwebui.com community, execution of arbitrary user-code
pipes/filters (declarative filters already exist) and specific advanced provider
parities. See `../DOTNET-MIGRATION.md` as the updated operational source.

# System Documentation

> 🇧🇷 [Versão em português](../pt/SYSTEM-OVERVIEW.md)

## Overview

Open WebUI ported to **.NET 10 / C# 14 / Blazor WebAssembly** — same interface, features and configuration model as upstream `open-webui/open-webui`, with ASP.NET Core Minimal APIs replacing FastAPI and Blazor WASM replacing Svelte.

## Bilingual convention

User and operator documentation must exist in **pt-BR and en-US**. The core documents below have versions in both languages; legacy filenames at the root of `docs/` are small redirects that preserve historical links. Dated REA/analysis reports may remain in their source language when they are point-in-time records rather than living operational documentation.

## Architecture

Clean Architecture across the main projects, with complementary integration hosts:

```
Api ──▶ Infrastructure ──▶ Application ──▶ Domain
Client ──▶ Application
Acp/Mcp ──▶ Api/Infrastructure (external integration)
```

- **Domain**: entities (users, chats, messages, folders, files, custom models, memories, notes, evaluations, connections).
- **Application**: contracts/DTOs and service interfaces.
- **Infrastructure**: EF Core + SQLite (`data/openwebui.db`, schema evolved through EF Migrations with baseline for legacy `webui.db` databases), JWT, providers (Ollama, OpenAI-compatible), agent tools, worktrees/SCM, sandbox, memory, automations and env-based connection seeding.
- **Api**: Minimal APIs (`/api/v1/*`, `/api/config`) + WASM hosting via `MapStaticAssets` + the `/framework-assets/{stem}/{ext}` mirror (boot resilience for proxies that block `.dat`/`.wasm`).
- **Client**: Blazor WASM with Tailwind v4 (upstream theme, `.dark` class, Inter).

## Directory structure

| Dir | Contents |
|---|---|
| `src/` | .NET projects (`Domain`, `Application`, `Infrastructure`, `Api`, `Client`, `Acp`, `Mcp`) |
| `tests/` | `OpenWebUI.Api.Tests` and `OpenWebUI.Client.Tests` (NUnit/bUnit) |
| `docs/pt/` + `docs/en/` | living bilingual system documentation |
| `docs/pt/architecture/` + `docs/en/architecture/` | bilingual architecture, ADRs and diagrams; `docs/architecture/` preserves redirects and the archify artifact |
| `docs/specs/` | delivered SPECs |
| `.claude/` | agent harness (rules, agents, skills, memory) |
| `.devin/` | `blueprint.yaml`, `config.json`, `skills/` (afonsoft/skills catalog) |
| `.specs/` | in-flight SDD SPECs — executed in the ADD model |

## Quick Start

```bash
dotnet run --project src/OpenWebUI.Api   # http://localhost:8080
# or
cp .env.exemplo .env && docker compose up -d   # http://localhost:3032
```

The first registered user becomes admin — or is seeded on first boot through `ADMIN_NAME`/`ADMIN_EMAIL`/`ADMIN_PASSWORD` (see `.env.exemplo`). Provider connections can be seeded through env (`OLLAMA_BASE_URL`, `OPENAI_API_KEY`, ...) — see `.env.exemplo`. For tests with full infrastructure (Ollama + Whisper): `docker compose -f docker-compose.full.yaml up -d`.

## Quality and coverage

- Expected Release build: **0 warnings / 0 errors**.
- Coverage is measured by Coverlet; the gate uses `.ci/coverage-baseline.txt` (line) and `.ci/coverage-branch-baseline.txt` (branch).
- CI runs API and client tests, CSS/i18n/SPEC drift guards, SonarQube/Qodana analysis, security scanners and real-provider chat E2E when credentials are available.
- Before documentation PRs, run `python3 tools/check-docs-parity.py` to validate required bilingual pairs, simple internal links, endpoint-inventory coverage and configured staleness markers.
- XML `<summary>` documentation is expected on production methods and constructors, including internal helpers, to keep navigation and operational contracts clear.

## Living bilingual documentation

| Topic | pt-BR | en-US |
|---|---|---|
| System overview | [pt/SYSTEM-OVERVIEW.md](../pt/SYSTEM-OVERVIEW.md) | [en/SYSTEM-OVERVIEW.md](./SYSTEM-OVERVIEW.md) |
| Features | [pt/features.md](../pt/features.md) | [en/features.md](./features.md) |
| API | [pt/api.md](../pt/api.md) | [en/api.md](./api.md) |
| Technologies | [pt/technologies.md](../pt/technologies.md) | [en/technologies.md](./technologies.md) |
| Packages | [pt/packages.md](../pt/packages.md) | [en/packages.md](./packages.md) |
| Integrations | [pt/plugins.md](../pt/plugins.md) | [en/plugins.md](./plugins.md) |
| Upstream parity | [pt/MIGRACAO-DOTNET.md](../pt/MIGRACAO-DOTNET.md) | [en/DOTNET-MIGRATION.md](./DOTNET-MIGRATION.md) |
| ADD/SDD | [pt/AI-DRIVEN-DEVELOPMENT.md](../pt/AI-DRIVEN-DEVELOPMENT.md) | [en/AI-DRIVEN-DEVELOPMENT.md](./AI-DRIVEN-DEVELOPMENT.md) |
| CI/CD | [pt/CI-CD.md](../pt/CI-CD.md) | [en/CI-CD.md](./CI-CD.md) |
| Docker deploy | [pt/DEPLOY-DOCKER.md](../pt/DEPLOY-DOCKER.md) | [en/DEPLOY-DOCKER.md](./DEPLOY-DOCKER.md) |
| Agent features | [pt/RECURSOS-AGENTE.md](../pt/RECURSOS-AGENTE.md) | [en/AGENT-FEATURES.md](./AGENT-FEATURES.md) |
| ADE/Harness | [pt/ADE-HARNESS.md](../pt/ADE-HARNESS.md) | [en/ADE-HARNESS.md](./ADE-HARNESS.md) |
| Slash commands | [pt/COMANDOS-SLASH.md](../pt/COMANDOS-SLASH.md) | [en/SLASH-COMMANDS.md](./SLASH-COMMANDS.md) |
| Prompt variants | [pt/PROMPT-VARIANTS.md](../pt/PROMPT-VARIANTS.md) | [en/PROMPT-VARIANTS.md](./PROMPT-VARIANTS.md) |
| Architecture/ADRs | [pt/architecture/README.md](../pt/architecture/README.md) | [en/architecture/README.md](./architecture/README.md) |

## Auxiliary references

- [dockerhub/overview.md](../dockerhub/overview.md) — overview published on the Docker Hub page
- [architecture/architecture.md](architecture/architecture.md) — architecture and diagrams in en-US; pt-BR version at [../pt/architecture/architecture.md](../pt/architecture/architecture.md)
- [../specs/](../specs/) — delivered SPECs
- [../qa/test-plan-repo-wiki.md](../qa/test-plan-repo-wiki.md), [../perf/loadtest-2026-10-10.md](../perf/loadtest-2026-10-10.md) — point-in-time/historical reports

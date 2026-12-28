# Documentação do Sistema

> 🇺🇸 [English version](../en/SYSTEM-OVERVIEW.md)

## Overview

Open WebUI portado para **.NET 10 / C# 14 / Blazor WebAssembly** — mesma interface, funcionalidades e configuração do upstream `open-webui/open-webui`, com backend ASP.NET Core Minimal APIs substituindo o FastAPI e frontend Blazor WASM substituindo o Svelte.

## Convenção bilíngue

Documentação operacional e de usuário deve existir em **pt-BR e en-US**. Os documentos centrais abaixo têm versões nos dois idiomas; os arquivos na raiz de `docs/` que ainda preservam nomes antigos são redirecionamentos pequenos para manter links históricos. Relatórios REA/análises históricas datadas podem permanecer no idioma de origem quando forem registros pontuais, não documentação operacional viva.

## Arquitetura

Clean Architecture nos projetos principais, com hosts complementares de integração:

```
Api ──▶ Infrastructure ──▶ Application ──▶ Domain
Client ──▶ Application
Acp/Mcp ──▶ Api/Infrastructure (integração externa)
```

- **Domain**: entidades (usuários, chats, mensagens, pastas, arquivos, modelos custom, memórias, notas, avaliações, conexões).
- **Application**: contratos/DTOs e interfaces de serviços.
- **Infrastructure**: EF Core + SQLite (`data/openwebui.db`, schema evoluído por EF Migrations com baseline de `webui.db` legadas), JWT, providers (Ollama, OpenAI-compatível), tools do agente, worktrees/SCM, sandbox, memória, automações e seed de conexões por env.
- **Api**: Minimal APIs (`/api/v1/*`, `/api/config`) + hosting do WASM via `MapStaticAssets` + espelho `/framework-assets/{stem}/{ext}` (boot resiliente a proxies que bloqueiam `.dat`/`.wasm`).
- **Client**: Blazor WASM com Tailwind v4 (tema upstream, `.dark` class, Inter).

## Estrutura de diretórios

| Dir | Conteúdo |
|---|---|
| `src/` | Projetos .NET (`Domain`, `Application`, `Infrastructure`, `Api`, `Client`, `Acp`, `Mcp`) |
| `tests/` | `OpenWebUI.Api.Tests` e `OpenWebUI.Client.Tests` (NUnit/bUnit) |
| `docs/pt/` + `docs/en/` | documentação viva bilíngue do sistema |
| `docs/pt/architecture/` + `docs/en/architecture/` | arquitetura, ADRs e diagramas bilíngues; `docs/architecture/` preserva redirects e artefato archify |
| `docs/specs/` | SPECs entregues |
| `.claude/` | harness de agentes (rules, agents, skills, memory) |
| `.devin/` | `blueprint.yaml`, `config.json`, `skills/` (catálogo afonsoft/skills) |
| `.specs/` | SPECs SDD em andamento — executadas no modelo ADD |

## Quick Start

```bash
dotnet run --project src/OpenWebUI.Api   # http://localhost:8080
# ou
cp .env.exemplo .env && docker compose up -d   # http://localhost:3032
```

Primeiro usuário registrado vira admin — ou semeado no primeiro boot via `ADMIN_NAME`/`ADMIN_EMAIL`/`ADMIN_PASSWORD` (ver `.env.exemplo`). Conexões de providers podem ser semeadas por env (`OLLAMA_BASE_URL`, `OPENAI_API_KEY`, ...) — ver `.env.exemplo`. Para testes com infra completa (Ollama + Whisper): `docker compose -f docker-compose.full.yaml up -d`.

## Qualidade e cobertura

- Build Release esperado: **0 warnings / 0 errors**.
- Cobertura medida por Coverlet; o gate usa `.ci/coverage-baseline.txt` (linha) e `.ci/coverage-branch-baseline.txt` (branch).
- O workflow de CI executa testes de API e cliente, drift guards de CSS/i18n/SPEC, análise SonarQube/Qodana, scanners de segurança e E2E de chat com provider real quando credenciais estão disponíveis.
- Antes de PRs documentais, rode `python3 tools/check-docs-parity.py` para validar os pares bilíngues obrigatórios, links internos simples, cobertura do inventário de endpoints e marcadores de desatualização configurados.
- Documentação XML `<summary>` é esperada em métodos e construtores do código de produção, inclusive helpers internos, para manter navegabilidade e contratos operacionais claros.

## Documentação viva bilíngue

| Tema | pt-BR | en-US |
|---|---|---|
| Visão do sistema | [pt/SYSTEM-OVERVIEW.md](./SYSTEM-OVERVIEW.md) | [en/SYSTEM-OVERVIEW.md](../en/SYSTEM-OVERVIEW.md) |
| Funcionalidades | [pt/features.md](./features.md) | [en/features.md](../en/features.md) |
| API | [pt/api.md](./api.md) | [en/api.md](../en/api.md) |
| Tecnologias | [pt/technologies.md](./technologies.md) | [en/technologies.md](../en/technologies.md) |
| Pacotes | [pt/packages.md](./packages.md) | [en/packages.md](../en/packages.md) |
| Integrações | [pt/plugins.md](./plugins.md) | [en/plugins.md](../en/plugins.md) |
| Paridade upstream | [pt/MIGRACAO-DOTNET.md](./MIGRACAO-DOTNET.md) | [en/DOTNET-MIGRATION.md](../en/DOTNET-MIGRATION.md) |
| ADD/SDD | [pt/AI-DRIVEN-DEVELOPMENT.md](./AI-DRIVEN-DEVELOPMENT.md) | [en/AI-DRIVEN-DEVELOPMENT.md](../en/AI-DRIVEN-DEVELOPMENT.md) |
| CI/CD | [pt/CI-CD.md](./CI-CD.md) | [en/CI-CD.md](../en/CI-CD.md) |
| Deploy Docker | [pt/DEPLOY-DOCKER.md](./DEPLOY-DOCKER.md) | [en/DEPLOY-DOCKER.md](../en/DEPLOY-DOCKER.md) |
| Recursos de agente | [pt/RECURSOS-AGENTE.md](./RECURSOS-AGENTE.md) | [en/AGENT-FEATURES.md](../en/AGENT-FEATURES.md) |
| ADE/Harness | [pt/ADE-HARNESS.md](./ADE-HARNESS.md) | [en/ADE-HARNESS.md](../en/ADE-HARNESS.md) |
| Slash commands | [pt/COMANDOS-SLASH.md](./COMANDOS-SLASH.md) | [en/SLASH-COMMANDS.md](../en/SLASH-COMMANDS.md) |
| Variantes de prompt | [pt/PROMPT-VARIANTS.md](./PROMPT-VARIANTS.md) | [en/PROMPT-VARIANTS.md](../en/PROMPT-VARIANTS.md) |
| Arquitetura/ADRs | [pt/architecture/README.md](./architecture/README.md) | [en/architecture/README.md](../en/architecture/README.md) |

## Referências auxiliares

- [dockerhub/overview.md](../dockerhub/overview.md) — overview publicado na página do Docker Hub
- [architecture/architecture.md](architecture/architecture.md) — arquitetura e diagramas em pt-BR; versão en-US em [../en/architecture/architecture.md](../en/architecture/architecture.md)
- [../specs/](../specs/) — SPECs entregues
- [../qa/test-plan-repo-wiki.md](../qa/test-plan-repo-wiki.md), [../perf/loadtest-2026-10-10.md](../perf/loadtest-2026-10-10.md) — relatórios pontuais/históricos

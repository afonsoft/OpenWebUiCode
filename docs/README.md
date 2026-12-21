# Documentação do Sistema

## Overview

Open WebUI portado para **.NET 10 / C# 14 / Blazor WebAssembly** — mesma interface, funcionalidades e configuração do upstream `open-webui/open-webui`, com backend ASP.NET Core Minimal APIs substituindo o FastAPI e frontend Blazor WASM substituindo o Svelte.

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
| `docs/` | documentação do sistema + `MIGRACAO-DOTNET.md` |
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
- Documentação XML `<summary>` é esperada em métodos e construtores do código de produção, inclusive helpers internos, para manter navegabilidade e contratos operacionais claros.

## Referências

- [en/CI-CD.md](./en/CI-CD.md) / [pt/CI-CD.md](./pt/CI-CD.md) — mapa de CI/CD: os 10 workflows, tools de cada pipeline, gate de cobertura/ratchet e catálogo de `tools/` + `scripts/`
- [en/DEPLOY-DOCKER.md](./en/DEPLOY-DOCKER.md) / [pt/DEPLOY-DOCKER.md](./pt/DEPLOY-DOCKER.md) — deploy com Docker (imagem publicada, compose, `.env`, volumes)
- [en/AGENT-FEATURES.md](./en/AGENT-FEATURES.md) / [pt/RECURSOS-AGENTE.md](./pt/RECURSOS-AGENTE.md) — catálogo detalhado das capacidades do agente de codificação
- [en/ADE-HARNESS.md](./en/ADE-HARNESS.md) / [pt/ADE-HARNESS.md](./pt/ADE-HARNESS.md) — ADE / AI Orchestrator: event seams, superfícies (headless, RPC, ACP, MCP), webhooks v2, agent teams, terminal ADE, inbox de atenção
- [dockerhub/overview.md](./dockerhub/overview.md) — overview publicado na página do Docker Hub
- [technologies.md](./technologies.md) — tecnologias e versões
- [packages.md](./packages.md) — dependências NuGet
- [plugins.md](./plugins.md) — integrações e extensões
- [features.md](./features.md) — funcionalidades implementadas
- [api.md](./api.md) — endpoints da API
- [MIGRACAO-DOTNET.md](./MIGRACAO-DOTNET.md) — paridade com o upstream
- [AI-DRIVEN-DEVELOPMENT.md](./AI-DRIVEN-DEVELOPMENT.md) — modelo ADD: SDD na especificação, agentes na execução

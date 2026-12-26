# Architecture

> 🇧🇷 [Versão em português](../../pt/architecture/README.md)

Documents that describe and decide the Open WebUI .NET architecture.

## ADRs

| ADR | Decision |
|-----|----------|
| [AD-0001](AD-0001-clean-architecture.md) | Clean Architecture in 5 projects (Domain → Application → Infrastructure → Api; WASM Client references only Application) |
| [AD-0002](AD-0002-sqlite-ef-migrations.md) | SQLite + EF Core Migrations with baseline for legacy databases |
| [AD-0003](AD-0003-server-held-secrets.md) | Server-held secrets only (provider keys, tool URLs) |
| [AD-0004](AD-0004-realtime-signalr.md) | Realtime through SignalR `/ws`; SSE for chat streaming |
| [AD-0005](AD-0005-client-side-media-exec.md) | Browser-first voice and execution with optional server-side/hosted surfaces |
| [AD-0006](AD-0006-run-failure-visibility.md) | Visible run failures: SSE `{error}`, persisted `⚠️` message and real upstream detail |

## Diagrams and design

- [architecture.md](architecture.md) — system overview, layers, chat sequence, deployment, WASM boot and CI/CD pipeline (Mermaid)
- Editable `.mmd` sources:
  - [openwebui_flow_system-overview.mmd](openwebui_flow_system-overview.mmd) — overview (browser/WASM ↔ API ↔ infrastructure ↔ disk)
  - [openwebui_sequence_chat-rag-tools.mmd](openwebui_sequence_chat-rag-tools.mmd) — chat sequence with RAG + tool loop
  - [openwebui_flow_deploy.mmd](openwebui_flow_deploy.mmd) — deployment through reverse proxy + container + volume
  - [openwebui_flow_client-boot.mmd](openwebui_flow_client-boot.mmd) — WASM boot (framework-assets mirror, lazy xterm/Pyodide)
  - [openwebui_flow_ci-pipeline.mmd](openwebui_flow_ci-pipeline.mmd) — GitHub Actions workflows and gates
- [implementation-status.md](implementation-status.md) — living map of implemented architectural capabilities and pending slices
- [runtime-architecture.html](../../architecture/runtime-architecture.html) — standalone interactive diagram (archify). This generated visual artifact is currently maintained in pt-BR only as an auxiliary view; its substantive architectural content is documented bilingually in this directory.
- [../DOTNET-MIGRATION.md](../DOTNET-MIGRATION.md) — upstream parity map

## Bilingual maintenance

Architecture documentation is canonical in `docs/pt/architecture/` and `docs/en/architecture/`. New ADRs and living architecture documents must be created in pt-BR and en-US before merge. The legacy `docs/architecture/*.md` paths are compatibility redirects only; do not add substantive content there.

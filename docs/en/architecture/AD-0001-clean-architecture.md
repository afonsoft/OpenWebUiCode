# AD-0001 — Clean Architecture in 5 projects

> 🇧🇷 [Versão em português](../../pt/architecture/AD-0001-clean-architecture.md)

## Context

The Open WebUI migration (FastAPI + SvelteKit monolith) needed a .NET
structure that separated domain, contracts, infrastructure and presentation,
while keeping the Blazor WASM client decoupled from the server.

## Decision

Five projects with inward-only dependencies:

- `OpenWebUI.Domain` — EF entities, no dependencies.
- `OpenWebUI.Application` — contracts/DTOs and interfaces.
- `OpenWebUI.Infrastructure` — `AppDbContext`, migrations, services.
- `OpenWebUI.Api` — ASP.NET Core host, Minimal APIs, SignalR, WASM hosting.
- `OpenWebUI.Client` — Blazor WASM; references **only** Application
  (the browser never touches Infrastructure).

## Consequences

- Positive: independently testable layers; WASM does not carry EF Core/providers;
  dependency direction is enforced by the project graph.
- Trade-off: endpoints live in `Api/Endpoints/*.cs` as boundary functions —
  shared logic must be consciously promoted to Application/Infrastructure.

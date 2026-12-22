# AD-0002 — SQLite + EF Core Migrations with baseline for legacy databases

> 🇧🇷 [Versão em português](../../pt/architecture/AD-0002-sqlite-ef-migrations.md)

## Context

Upstream uses SQLite through Alembic with automatic `ensure_created`. The
migration needed to evolve schema without manual migrations and without losing
data from `webui.db` databases already created outside migration history.

## Decision

- SQLite in `data/openwebui.db` (outside `wwwroot` — never served statically;
  `data/`, `*.db*` in `.gitignore`/`.dockerignore`, `VOLUME /app/data` in Docker).
- EF Core Migrations as the only schema-evolution mechanism.
- `DatabaseMigrator` at boot: runs `Migrate()` and creates a baseline — if the
  database already has the tables but does not have `__EFMigrationsHistory`,
  it marks the migrations as applied without recreating anything.
- Composite key `(ChatId, Id)` in `ChatMessages` (same semantics as upstream).

## Consequences

- Positive: automatic and idempotent upgrades; zero loss in legacy databases;
  multi-DB becomes possible by changing `ConnectionStrings__Default`.
- Trade-off: single-writer SQLite — does not scale multi-instance (upstream has
  the same limit); Postgres is not supported today.

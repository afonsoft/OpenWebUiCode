# AD-0003 — Server-held secrets only

> 🇧🇷 [Versão em português](../../pt/architecture/AD-0003-server-held-secrets.md)

## Context

Provider keys (OpenAI, images), the JWT secret and tool execution URLs are
credentials that must not leak to the browser — the WASM client is public code
by nature.

## Decision

- `ConfigService` persists secrets in the server-side `config` (kv) table.
- Configuration responses expose only *flags* (`OpenAiKeyConfigured`), never the value.
- HTTP tools: the execution `url` stays on the server; the client only receives
  `has_url`, and the tool loop runs inside the completions endpoint.
- JWT secret generated on first run and persisted in `webui.jwt.secret`
  (same pattern as upstream `WEBUI_SECRET_KEY`).

## Consequences

- Positive: no secret reaches WASM/network; rotation through admin without rebuild.
- Trade-off: secrets at rest in SQLite — a volume with restricted permissions
  and encrypted backup is recommended (same model as upstream).

# Integrations and Extensions

> 🇧🇷 [Versão em português](../pt/plugins.md)

## AI providers

| Provider | Configuration |
|---|---|
| Ollama | `OLLAMA_BASE_URL` / `OLLAMA_BASE_URLS` (`;`-separated) |
| OpenAI-compatible | `OPENAI_API_BASE_URL(S)`, `OPENAI_API_KEY(S)` |

Connection seeding happens only on first boot (env → connections table). Afterwards, connections are managed in Settings → Connections.

## Agent and automation surfaces

| Integration | Surface |
|---|---|
| GitHub | repositories, PRs, integration token and provider-aware hooks |
| Messaging gateway | Telegram, Slack and Microsoft Teams with pairing, dedup, commands and replies |
| Automation hooks | signed inbound webhooks for scheduled/external runs, including first-class Jira/Linear/PagerDuty triggers |
| n8n | workflow listing and triggering |
| MCP | admin/user MCP servers, MCP OAuth and the built-in MCP server in `src/OpenWebUI.Mcp` |
| ACP | stdio host in `src/OpenWebUI.Acp` for editors |
| JSON-RPC/headless | `POST /api/v1/rpc` and `--headless` mode |
| Skills/plugins | skill catalog, declarative functions/pipelines and admin imports |
| Jupyter/terminal | proxied terminal/Jupyter servers, configurable local spawn and embedded PTY |

## MCP: capability matrix and discovery

- After `initialize`, refresh persists a sanitized matrix with the protocol version, structural tools/resources/prompts/logging/completions support, `listChanged`/`subscribe` flags, experimental capability count, and capture timestamp.
- The matrix appears as the additive `capabilities` field in admin/user MCP server responses. It is self-reported by the server and is diagnostic/compatibility metadata — never authorization evidence or a security boundary.
- When the matrix says resources or prompts are unsupported, discovery does not call `resources/list`/`prompts/list`, and the virtual `read_resource` tool is not materialized merely from that server. Legacy servers without a matrix keep the tolerant probe behavior until refreshed.
- MCP list-change notifications invalidate discovery caches best-effort while the short-lived connection is alive; persistent listeners are outside this slice.
- The matrix never persists headers, env values, server instructions, command arguments/URLs, secrets, or experimental free text. Sampling and roots remain out of scope (policy below); elicitation is now served by the bridge described below.
- Concrete resources and resource templates use separate caches (`resources/list` vs `resources/templates/list`) and best-effort list-change invalidation. The virtual `read_resource` tool is only for a concrete URI already listed; `read_resource_template` is distinct, expands only discovered templates, and summarizes name/URI/variables in model-facing form without copying free-form server descriptions.
- Template expansion is validated client-side before any `resources/read`: template length up to 512 chars, at most 8 variables, variable names up to 64 chars, strings up to 256 chars, and final URI up to 2048 chars. Missing/extra variables, composite types, control characters, malformed braces, reserved/explode/prefix-modifier operators, and invalid names return `mcp_resource_template_invalid` without executing a read.
- Only scalar string/number/boolean values are supported; arrays/objects and composite RFC 6570 shapes remain outside this slice. The read is always mediated by the MCP server that owns the template — OpenWebUiCode never fetches the expanded URI directly.

### Elicitation bridge

- When an MCP tool executes inside a chat run, the client advertises the `elicitation` capability in form mode only — never url mode — and the server may request structured input from the owner mid-call. Discovery, refresh, resource/prompt reads, and non-run callers never advertise the capability.
- The request becomes the same canonical question gate as `ask_user` (durable fact, `question_asked`, bounded owner wait) — no new UI surface and no approval bypass. Server text is treated as untrusted (same scrub/truncate as `ask_user`).
- Schema scope: flat objects with up to 5 properties of types string, number/integer, boolean, or single-select enum. Multi-select, nested objects, arrays, url mode, and larger schemas are declined before any interaction.
- Answers are validated against the server-provided schema before returning: type, required-ness, length, numeric range, and enum membership. Violations, refusal, cancellation, timeout, or restart become `decline`/`cancel` with no content — never affirmative, never malformed data.
- Secrets are never auto-filled and autonomous presets never answer elicitations: content always originates from explicit owner input. Calls with a live bridge use a bounded extended timeout covering the interaction window; all other calls keep the 30s ceiling.

### Roots and sampling

- Roots is **never** advertised or served: the capability was deprecated in MCP specification 2026-07-28 (SEP-2577) and implementing it would add attack surface with no future. If a server sends `roots/list` anyway, it receives a method-not-supported error — no `file://` URI or host path ever leaves the client.
- Sampling remains disabled and is never advertised or handled: enabling it requires explicit admin/user opt-in, cost ceilings, model restrictions and its own threat review (spec-04 RF-010).

## Enterprise auth and media

- OAuth/OIDC: Google, GitHub, Microsoft and generic OIDC.
- SAML, LDAP and SCIM for enterprise SSO/provisioning.
- Images: OpenAI Images/ComfyUI; video: Sora; audio: browser Web Speech plus configurable server-side providers.

## Agent harness

| Component | Source |
|---|---|
| `.devin/skills/` | `afonsoft/skills` catalog (spec-driven: orchestrator, write-specs, execute-specs, qa-analyst, gap-analysis, code-review-and-quality, create-issues, architecture, design, diagnose, ...) |
| `.devin/blueprint.yaml` | Devin environment setup (git-managed) |
| `.claude/` | local harness (rules, sub-agents, repo skills, knowledge, memory) |

## Docker

Multi-stage `Dockerfile` (SDK → publish → ASP.NET runtime). Two compose files:
`docker-compose.yaml` (app only, reads `.env` — see `.env.exemplo`) and
`docker-compose.full.yaml` (app + Ollama + Whisper for tests). The `/data` volume
persists `openwebui.db` and uploads; the default published port is `3032:8080`
(`WEBUI_PORT`).

# ADE / Harness — Agentic Development Environment

> 🇧🇷 [Versão em português](../pt/ADE-HARNESS.md)

This fork operates as an **ADE (Agentic Development Environment)** — *The AI
Orchestrator*: runs execute on the server independent of any client, are
extensible through documented seams, and controllable from multiple surfaces
(web, headless, JSON-RPC, ACP, MCP, terminal, webhooks). Inspired by
`deepseek-ai/deepseek-harness` (plugin kernel + event seams) and
`afonsoft/agent-harness` (multiplexed terminal + MCP server + attention).

Implemented by `SPEC-20261021-harness-seams` (seams + surfaces + webhooks +
teams) and `SPEC-20261022-ade-surfaces` (ADE terminal + MCP + attention).

## 1. Server-side background execution

- `ChatRunDispatcher` processes queues on the server — closing the tab does
  not kill a run.
- Durable snapshots + events (`RunEventWriter`) allow replay when reopening
  from any device (`GET /api/v1/chats/{id}/runs/{runId}/stream?lastSeq=`).
- A sweeper resumes orphaned `Running`/`Queued` runs after restart
  (`ChatRuns:ResumeStaleSeconds`, default 60s).
- Web push notifies when a run finishes while the app is closed
  (`WebPushChatRunNotifier`).

## 2. Event seams — `IAgentRunObserver` + `IRunInterceptor`

Two internal extension points, both via DI:

```csharp
// Read-only: receives every run event, cannot mutate it.
// A slow/faulty observer is isolated with a timeout (5s) + LogWarning — never aborts a run.
public interface IAgentRunObserver
{
    Task OnRunEventAsync(AgentRunEvent e, CancellationToken ct);
}

// Ordered waterfall at decision points (pre-step, tool.call).
// May veto; a veto becomes the durable interceptor_veto event.
public interface IRunInterceptor
{
    int Order { get; }
    Task<InterceptionResult> OnEventAsync(
        InterceptionContext ctx, CancellationToken ct);
}
```

- Event types: `run.started`, `run.completed`, `run.failed`,
  `run.stopped`, `run.steer`, `interceptor.veto`, `step_started`,
  `step_finished`, `tool_call`, `tool_result`, `messages_added`,
  `content_delta`, `phase`, `note`, `snapshot`, `run_state`,
  `structured_output`, `structured_output_error`,
  `output_truncation_continued`, `output_truncation_exhausted`.
- `run_state` is the additive audit trail for persisted coarse-state
  transitions (`queued`, `running`, `paused`, `completed`, `failed`,
  `stopped`, `interrupted`). The payload contains only `from`, `to`,
  `actor`, `reason`, and `correlationId`; `actor` is `system` or `user`
  and `reason` uses controlled snake_case values (`user_pause`,
  `user_resume`, `user_stop`, `dispatcher_claim`, `dispatcher_queue_full`,
  `dispatcher_failure`, `watchdog_orphan`, `watchdog_unresponsive`,
  `executor_preflight_failure`, `executor_failure`, `executor_completed`,
  `executor_stopped`, `resume_snapshot_corrupted`,
  `dev_pipeline_stall_replace`, `delegate_bind_failure`,
  `structured_retry_queue_full`). The write is best-effort after the
  winning mutation — it is not transactional with that mutation — and
  never carries error text, prompts, output, arguments, commands, URLs,
  file contents, raw paths, or secrets.
- Payloads go through the `SecretScrubber` — observers never see secrets.
- Built-ins: `TelemetryObserver` (logs/metrics), `AttentionObserver`
  (persisted inbox), `RepeatToolGuard` (vetoes the 3rd identical
  consecutive tool call — loop protection).

## 2.1 Central tool-argument validation

After deterministic JSON repair and the deferred-tool schema-load protocol,
the executor validates effective tool arguments against the schema announced
for the tool before policy, permissions, approvals, or execution. Validation
covers builtins, MCP, HTTP, and python tools with a usable schema; builtins
use the same bounded double-encoded-argument normalization as execution. A
violation becomes a retryable structured `tool_result` (`validationError`,
`reason=tool_arguments_invalid`) without executing the tool, consuming an
approval, or echoing raw arguments, commands, file contents, or secrets.
Residual malformed JSON also fails closed at this boundary without parser
details that could leak input fragments.

The production builtin inventory is covered by executable contract tests:
registered names must be unique provider-safe snake_case, descriptions are
nonempty and bounded, parameter schemas are parseable objects, declared
approval tiers must agree with the effective policy, and typed schemas must
reject local type-mismatch probes. Controlled fake-tool boundaries also cover
central output bounding and safe error metadata without executing production
tools or external side effects.

## 2.2 Normalized finish/malformed seam

Providers still expose the raw terminal reason (`finish_reason`,
`stop_reason`, `done_reason`, `finishReason`, or `status`) in
`ProviderCompletion.FinishReason`. Internal loop decisions use the additive
`FinishKind` classification: `none`, `stop`, `length`, `tool_calls`,
`content_filter`, `cancelled`, `error`, or `unknown`. Mapping is exact and
documented for the providers already implemented; unknown tokens never become
`length` by substring matching and never trigger automatic continuation. The
raw value remains preserved for diagnostics/compatibility.

`ProviderToolCall.ParseKind` classifies a call only from safe structural
facts: `valid`, `invalid_json`, `output_truncated`, or `missing_name`. Output
truncation dominates invalid JSON because truncated arguments are not
semantically complete; empty arguments keep the historical `{}` compatibility.
This classification is a safe enum and never carries arguments, content,
prompts, commands, URLs, raw paths, or secrets. In this slice it is the parser
seam — it does not alter repair, stream intervention, schema validation,
dispatch, approvals, or the current handling of missing-name fragments
filtered by adapters.

## 2.3 Additive `tool_result` envelope

Detached runs add `runtime` to every structured `tool_result` payload without
removing legacy fields. The initial envelope (`schemaVersion=1`) contains a
canonical `invocationId` in the format `inv-` followed by 32 lowercase
hexadecimal characters, `tool`, a minimal `status` (`success`, `error`, or
`denied`), execution `wallTimeMs` (excluding gate/approval wait), and
`output` with `chars`/`bytes` UTF-8 for the final model-visible text. The
canonical identity is assigned by the pipeline before gate, repair, and
execution, stays stable across internal retries, and is unique even when
provider id, name, and arguments repeat across parallel calls. The outer SSE
`callId` and the raw provider `tool_call` id remain unchanged; when the
provider id is safe (nonempty, at most 128 characters, and only lowercase
letters/digits/hyphen/underscore), it appears only as the additive
`runtime.providerCallId`. Builtin tools receive these two fields only in an
immutable per-invocation `BuiltinToolContext` snapshot; the run-level base
context remains invocation-identity-free and is never mutated. Historical
events emitted before this slice may have `runtime.invocationId` equal to
the provider id; for legacy replay/correlation, the outer `callId` remains
the compatible key. The envelope never copies output, arguments, commands,
file contents, or secrets — only counters, identifiers, and truncation
metadata already proven by the runtime.

`output.truncated` is tri-state: `true` when the transport/runtime proves
truncation, `false` when it proves no truncation happened, and `null` with
`truncationKnown=false` when the implementation does not know yet. Consumers
must not treat `null` as false. Producer migration status
(2026-12-27 audit): MCP, python/HTTP and the file/search tools declare proven
truncation end-to-end; builtins under the central output policy emit explicit
`false` when nothing was cut; `debug_session` declares
`truncated`/`originalOutputChars` when the 4000-char model-text cap fires. Known
residual gaps without their own declaration: the DOM element cap in
`browser_observe`/`browser_act` (ocr_text at 2000 chars) and the `.Take(80)`
variables-per-frame cap in `debug_session` — indirectly covered by the text cap
whenever they affect the visible output. When present in legacy metadata, `outputHandle`,
`totalLines`, and `totalBytes` are also mirrored under `runtime.output`; legacy
`outputPath` values remain mirrored only for pre-existing historical payloads;
`originalChars` appears when the pre-truncation size is known. Primitive/array
results are preserved under `value` because the envelope requires an object.
The `agentRuntime.unifiedEnvelope` flag (global or
`u:{userId}:agentRuntime.unifiedEnvelope`) is enabled by default and can be
turned off for rollback without a deploy; old events without `runtime`
remain valid.

When an error classification is already proven by structured legacy metadata,
`runtime.error` contains only `code` and `retryable`; it never copies the
human-readable error message, arguments, commands, URLs, output, or secrets.
Central argument validation maps `validationError`/`reason` to
`runtime.error.code`, including `tool_arguments_invalid`. Local executor
failures also classify `tool_not_found`, `missing_execution_context`,
`unknown_builtin_tool`, `mcp_server_missing`, `tool_upstream_error`,
`tool_timeout`, or `tool_cancelled` when that exact cause is proven. Proven
MCP/python failures classify `mcp_server_disabled`, `tool_arguments_invalid`,
`mcp_tool_error`, `mcp_protocol_error`, `python_interpreter_missing`,
`python_tool_error`, or `python_invalid_result`; `tool_upstream_error` and
`tool_timeout` also cover MCP/Python transport failures and local timeouts.
Approval denials with proven provenance classify `approval_denied` (explicit
owner rejection or sibling rejection, non-retryable), `approval_timeout` (timeout
waiting for a decision, retryable), `approval_cancelled` (run/approval
cancellation, non-retryable), and `approval_conflict` (duplicate pending call,
non-retryable). Deterministic denial by the `allow-readonly` preset classifies
`permission_preset_denied`, non-retryable. Gates with a proven cause classify `hook_denied` (`PreToolUse` hook block/ask, non-retryable),
`interceptor_denied` (`tool.call` interceptor veto, non-retryable),
`admin_policy_denied` (admin-policy hard deny, non-retryable),
`permission_mode_denied` (agent-mode ruleset, non-retryable),
`permission_rule_denied` (ordered user rule deny, non-retryable),
`external_directory_denied` (external-boundary deny, non-retryable),
`saved_approval_denied` (permanent saved-approval deny, non-retryable),
`tool_override_denied` (persistent per-tool override deny, non-retryable),
`smart_permission_denied` (proven smart-judge deny verdict, non-retryable), and
`pr_review_scope_denied` (automated PR-review confinement, non-retryable).
Builtin security/policy refusals with a proven cause classify
`ssrf_guard_denied` (private/loopback host in the SSRF guard),
`redirect_limit_denied` (redirect limit), `invalid_redirect_denied` (invalid
redirect target), `tls_downgrade_denied` (HTTPS-to-HTTP redirect),
`shell_command_denied` (forbidden command-classifier verdict),
`secret_path_denied` (git secret-staging guard), `protected_branch_denied`
(protected branch), `delivery_action_denied` (action outside the delivery
facade), or `custom_validation_command_denied` (disabled validation-command
override), all non-retryable for the same invocation. Builtin refusals
without a proven cause and sandbox/autonomous denials that do not yet carry
proven reason codes intentionally omit `runtime.error` rather than inventing a
classification.

When the run token cancels invocations already in flight, the loop drains only
the current group before propagating cancellation: every scheduled invocation
receives its own terminal outcome, including an invocation still waiting for
the parallelism cap; calls in later groups never receive fabricated outcomes.
The cancellation outcome is non-retryable, uses `errorCode=tool_cancelled` and,
with the unified envelope enabled, `runtime.status=cancelled`; publication of
that terminal outcome uses a boundary tolerant to the already-cancelled token
and then the run continues shutting down as cancelled. OTel telemetry preserves
the `cancelled` outcome on the tool span (metrics normalize it to the controlled
`stopped` bucket). This metadata remains structural: it does not copy the
exception message, arguments, commands, URLs, output, raw paths, or secrets.

MCP `tools/call` blocks are normalized before becoming model-visible text:
text remains text; image/audio and embedded blobs become compact placeholders
with type/MIME/decoded byte count; embedded text resources contribute their
text; `resource_link` preserves the URI because it is required for a follow-up
`read_resource` call; future or unknown blocks become type-only placeholders.
No base64, data bytes, or raw JSON of non-textual blocks is exposed to the
model. The structured result also receives an additive `mcp` object with a
bounded inventory of the first 64 blocks (`type`, `mimeType` when known, and
sizes/counts), plus `contentBlocksOmitted` for the remainder.
`structuredContent` is preserved exactly when it serializes to at most 16 KiB;
above that only `structuredContentChars` and `structuredContentOmitted=true`
are present. This inventory never copies text, base64/data bytes, resource
URIs, resource names/descriptions, arguments, or secrets.
MCP `tools/call`/`read_resource`, python tools, and generic HTTP responses
compose the complete final text first. When the executor has
`ToolOutputService` and the execution owner scope, that text passes through
the central line/byte budget before becoming model-visible; as a result,
outputs above 4,000 characters but within the central budget arrive complete,
and overflows can be recovered through the central handle. The legacy
4,000-character cap remains only as a compatibility fallback when the central
service or owner scope is absent; that fallback accounts for the cut exactly
and never fabricates a handle. Policy, transport, timeout, and pre-execution
errors remain explicitly non-truncated. `file_read`, `file_grep`,
`file_glob`, and `file_list` expose structural `truncated` metadata for pagination or entry /
match caps; batched reads aggregate per-item truncation at the root. These
semantically partial outputs still pass through the central line/byte budget,
because structural truncation means omitted data rather than proof that the
returned text is already size-bounded. The additive `partialResult=true`
marker identifies that contract internally; it carries no content and does
not change authorization or legacy text.

When the central line/byte budget cuts output, the marker and structured
metadata expose an opaque `outputHandle` (`tool-output://` followed by 32
lowercase hexadecimal characters), never an absolute filesystem path. A
minimal ownership sidecar binds the artifact to owner user, chat when known,
run, tool, creation time, and expiry time; it never stores output content,
arguments, commands, URLs, or secrets. `file_read` resolves the handle only
for the owning user and, when chat scope exists, the same chat; a later run in
that chat may continue the output. Historical absolute paths under the managed
output directory remain readable during the seven-day retention window, and
cleanup deletes each output artifact together with its ownership sidecar.

`shell_exec` (persistent and one-shot) follows the same central recovery
contract when `ToolOutputService` is available: the shell layer captures the
complete stdout/stderr for the invocation and the central budget can spill it
to an owner-scoped handle. The legacy 16 KiB shell cap remains only when that
central recovery service is unavailable. The durable artifact represents the raw
shell output after secret scrubbing; token-optimizer compression may shorten the model-visible
text, but cannot erase the recovery handle or the original-size accounting.
Shell results also expose additive audit/correlation telemetry: `shellMode`
(`persistent` or `one-shot`), non-negative command-level `shellWallTimeMs`,
and, for persistent sessions only, an opaque stable `sessionId`, unique
`chunkId`, and monotonically increasing `chunkSequence` within the live shell
generation. These identifiers never embed the raw user/chat/run/workspace or
session name. The additive `runtime.shell` projection copies only these safe
scalar fields; it is replay/audit metadata, not an interactive PTY or output
continuation API. `shell_exec`, `code_interpreter`, and `fetch_url` also
propagate additive
`originalOutputChars` metadata when their output is cut. `lsp_symbols` and
`lsp_workspace_symbols` probe one extra item internally, so exactly 50
symbols report `truncated=false` and 51 or more report `truncated=true`
while returning only 50. The positional LSP tools (`lsp_definition`,
`lsp_references`, `lsp_implementation`, and `lsp_type_definition`) expose
`count`/`truncated` with the same extra-item proof; `lsp_diagnostics`
exposes `count`, `total`, and `truncated` from its known diagnostics.
`job_output` uses the log size known before applying `tail_chars`: an exact
tail reports `truncated=false`, a longer log reports `truncated=true` with
`originalOutputChars`, and token-optimizer compression cannot erase that
accounting by removing the leading ellipsis. `read_archive` reports
`count`/`total`/`truncated` for entry listings and
`truncated`/`originalBytes`/`capBytes` when extracting a member; those
reader sizes are bytes in the compressed archive member, not Unicode
characters in the decoded text. `read_sqlite` reports
`count`/`total`/`truncated` for table listings and, for SELECT queries,
`rows`/`rowTruncated`, `columns`/`totalColumns`/`columnTruncated`, plus
aggregate `truncated` when rows or columns were omitted. `read_pdf` reports
`pageTruncated` when pages remain after the returned window, `charTruncated`
when the 64 KiB text cap cuts extracted text, aggregate `truncated`, and
`partialResult=true` because every successful call is explicitly partial.
`gh_pulls` probes
one extra pull request in the GitHub API and returns at most 30, reporting
exact `count`/`truncated` for the first page; `gh_view` reports
`truncated`/`originalBodyChars` when the pull request body exceeds 4,000
characters; `gh_diff` preserves its existing `truncated`, and all three carry
`partialResult=true` because they are semantically partial. `run_result` reports
`partialResult=true` plus exact `truncated` accounting for the child-run text it
caps at 6,000 characters: exactly 6,000 characters is non-truncated, while a
longer legacy completion, valid canonical structured JSON, or permissive
invalid original output reports `originalOutputChars`. Strict validation
failures, running/pending runs, and failed runs do not invent positive
truncation; a valid `structured_output` payload remains complete. `delegate_task`
with `wait=true` applies the same accounting to child-run content it returns
synchronously under the same cap; strict validation failures, failed runs, and
timeout/running responses likewise omit invented positive truncation.
These counters are numeric metadata only; they do not expose command output, URLs, file contents,
symbols, diagnostics, or secrets, and they do not change the model-visible
text or any existing cap.


## 2.4 Run-level structured output

`POST /api/v1/chats/{chatId}/messages` accepts optional camelCase
`outputSchema` (a JSON Schema object) and `schemaMode` (`permissive`, the
default, or `strict`). `schemaMode` without a schema, an unsupported mode, a
schema above 16,384 canonical characters, nesting deeper than 32 levels,
remote/external `$ref`s, non-local references, or unsupported schema keywords
are rejected with HTTP 400 and `error_code=output_schema_invalid` before the
user message or run is mutated. Runs without a schema keep the legacy prose
path unchanged.

When a contract is accepted, the executor adds a hidden internal system
instruction and JSON-ignored internal execution fields to the effective
provider request; the persisted user message is not rewritten. Provider
negotiation runs after connection/model resolution and variant/body overlays.
A compatible schema can be enforced natively as follows:

- OpenAI-compatible chat completions: schema mode emits
  `response_format.type="json_schema"` with fixed name `run_output` and
  `strict=true`; object mode emits `{"type":"json_object"}`.
- Anthropic Messages: schema mode emits `output_config.format` with
  `type="json_schema"` and the schema, using the documented newer
  `anthropic-version` only for structured requests; object mode is unsupported.
- Gemini generateContent: schema mode emits
  `generationConfig.responseMimeType="application/json"` plus `responseSchema`;
  object mode emits only the JSON MIME type. Gemini Interactions uses the
  documented top-level `response_format` object and omits `schema` in object mode.
- Ollama native chat: schema mode passes the schema object in `format`; object
  mode passes `format="json"`. Direct hosted `ollama.com` connections and
  `:cloud` model ids are transport exceptions and degrade locally.

Schema mode is conservative: the root must be an object, unsupported features
such as `oneOf`, `nullable`, `default`, examples, object-valued
`additionalProperties`, non-object roots, or provider-incompatible closedness
requirements degrade explicitly. JSON-object mode is weaker: it only asks the
provider for JSON and is reported separately from schema mode. A run contract
wins over conflicting manually supplied `response_format`/`format`, Gemini
response fields, Anthropic `output_config`, and overlays; without a run
contract existing passthrough behavior is unchanged.

Capability is resolved through `ModelExecutionProfileResolver`: operator kv
`models:execution-profiles` wins, then already available provider-reported
facts, the curated embedded catalog, conservative inference, and unknown. The
catalog is intentionally narrow: current OpenAI schema families, older OpenAI
JSON-object families, Anthropic Claude families, Gemini families, and local
Ollama families are annotated only as documented in this slice; unknown or
unsupported absence means local fallback. Operators can narrow or broaden a
model explicitly, for example
`"ollama:qwen3*":{"structuredOutput":"provider-native-json-object"}` or
`"proxy:*":{"structuredOutput":"local-validation-only"}`. `capabilitySource`
names the layer that contributed the structured-output mode specifically;
unrelated reported facts do not relabel catalog/override provenance. No live
probe is performed.

Local validation remains authoritative in every mode. Valid final answers are
emitted as terminal-adjacent durable/live `structured_output` before terminal
status/done, with parsed `output`, `schemaMode`, and `corrected`; normal final
content remains the raw model answer. Event metadata keeps
`validationMode="local"` and reports one exact `providerMode` value:
`provider_native_json_schema`, `provider_native_json_object`, or
`local_fallback`, plus safe structural `negotiationReason` and
`capabilitySource`. Schema JSON, prompts, output text, provider payloads,
credentials, URLs, and user content are never copied into those fields.

In `strict` mode an invalid first answer triggers at most one silent
non-streaming corrective completion inside the same run, with no tools
announced or executed and no repeated tool side effects. The correction request
preserves the internal structured-output fields, so native enforcement applies
there too when supported. A valid correction becomes the final answer and
reports `corrected=true`. If the first answer remains invalid in `permissive`
mode, or strict correction still does not validate, the run still completes as
prose and emits `structured_output_error` instead of failing the whole run.
Error payloads carry only bounded structural validation diagnostics and never
copy the prose answer, prompts, tool arguments, commands, URLs, or secrets.

## 2.5 Model execution profiles and cache mode

`ModelExecutionProfileResolver` is the additive typed seam for provider/model
execution facts. Resolution is local-only, supports partial operator overrides
in `models:execution-profiles`, and keeps provenance (`override`, `reported`,
`catalog`, `inferred`, or `unknown`) without network probes. Serialized cache
modes are `unknown`, `disabled`, `client-controlled`, and `provider-managed`;
structured-output modes now drive conservative provider-native negotiation,
with local validation still authoritative. Reasoning effort is now
behaviorally normalized before provider serialization.

Cache behavior remains wired: `client-controlled` permits the existing
Anthropic cache markers, while `provider-managed`/`disabled` forbid them and
also skip cache warming. If the mode remains `unknown`, the legacy OmniRoute
URL substring heuristic remains only as a migration fallback. `model#variant`
lookups use the base model id, and diagnostics do not copy credential-bearing
URLs, API keys, prompts, payloads, or secrets.

Canonical `reasoning_effort` is capability-aware: invalid, unknown, or
unsupported values are omitted with safe debug telemetry; unsupported positive
values degrade to the nearest lower supported level unless kv
`models:reasoning-exact-only` is true. Serialization reuses existing native
knobs (`reasoning_effort` for OpenAI-compatible providers, Anthropic thinking
budgets, Gemini thinking budget/level, and Ollama `think`). The canonical
baseline budgets are low/medium/high/xhigh/max = 1024/2048/4096/8192/16384
tokens. Existing streaming separation of reasoning and final content is
unchanged.

## 3. System prompt contributors — `ISystemPromptContributor`

System prompt assembly moved out of the monolithic method into DI-ordered
contributors (`Order`). The original blocks became `BaseAgentContributor`,
`AlwaysAllowContributor`, `CustomModelContributor`, persona, memory, tools,
workspace, mode directives, etc. — the effective order is byte-identical to
before (golden test), so adding new context means registering a contributor
without touching the pipeline.

## 4. Control surfaces

### 4.1 Headless one-shot

```bash
dotnet run --project src/OpenWebUI.Api -- --headless \
  --user-email admin@local --prompt "summarize the README" [--model m] [--chat-id c]
```

- Runs the request on the server and exits; stdout is **JSON-lines**
  (`JsonLinesRunObserver`) — one event per line.
- Exit codes: `0` success, `2` usage/user error, `1` run failure.

### 4.2 JSON-RPC 2.0 — `POST /api/v1/rpc`

```jsonc
{ "jsonrpc": "2.0", "id": 1, "method": "runs.start",
  "params": { "chatId": "...", "content": "hi" } }
```

- Methods: `chats.create`, `runs.start`, `runs.get`.
- Standard errors: `-32700` parse, `-32600` invalid request, `-32601`
  unknown method, `-32602` invalid params, `-32000` domain error.
- Same Bearer auth as REST endpoints.

### 4.3 ACP — `src/OpenWebUI.Acp` (Agent Client Protocol)

**stdio** host for editors (Zed and similar) implementing the stable ACP v1
baseline: `initialize` negotiates protocol version 1 and honest capabilities,
`session/new` creates a chat, `session/prompt` starts a detached run,
`session/cancel`/`session/close` stop work fail-closed, and durable run events
become `session/update` notifications. Sensitive tool approvals use the
official `session/request_permission` round-trip; timeout, disconnect or
client errors never approve. Canonical run questions (`question_asked`
from `ask_user`, plan exit and MCP elicitation) travel the same round-trip
when single-select with options — the choice returns as
`decision=approve` + `message` on the canonical endpoint. Shapes ACP v1
cannot represent (multi-question forms, multi-select, free text) degrade
into a visible note pointing at the web UI — never a fabricated
permission or invented answer. Auto-approvals via remembered rule/preset
emit a transparency note on the tool call. Machine-internal events
(`decision_auto`, `mode`, `checkpoint`, `combo`, `steer`, `changes`) are
intentionally not forwarded: they have no ACP v1 representation and the
final status already carries visible outcomes. Bearer via `OPENWEBUI_ACP_TOKEN`, URL via
`OPENWEBUI_URL`. ACP v1 has no standard model selector: the legacy top-level
`model` field is honored when present, otherwise the first effective backend
catalog model is used; `_meta` is never interpreted as a model channel.
Dynamic MCP servers, session resume/list/load and remote ACP transports are
intentionally not advertised.

### 4.4 MCP — `src/OpenWebUI.Mcp` (Model Context Protocol)

**stdio** MCP server — exposes the product as a tool for external agents
(Claude Code, OpenCode):

| Tool | Action |
|---|---|
| `chats.list` / `chats.create` | list / create chats |
| `runs.start` / `runs.status` / `runs.stop` | control runs |
| `teams.status` | roster/tasks of a team |
| `attention.list` | unified attention inbox |

```bash
export OPENWEBUI_URL=http://localhost:8080
export OPENWEBUI_API_KEY=sk-...   # required — fail-closed without it
dotnet run --project src/OpenWebUI.Mcp
```

## 5. Webhooks v2 — `POST /api/v1/hooks/{token}`

Extension of the existing `AutomationHook`:

- `Provider`: `generic` (`X-Event-Type`/`X-Delivery-Id`) or `github`
  (`X-GitHub-Event`/`X-GitHub-Delivery`).
- `Secret`: HMAC-SHA256 in `X-Hub-Signature-256`, timing-safe verification;
  secret-less hooks still accepted (flagged `unsigned` in the audit). New
  signing secrets submitted at hook creation are stored only as server-only
  vault entries referenced by `SecretRef`; the plaintext column remains only
  as a rollout fallback for unmigrated legacy rows. Startup backfill copies
  legacy plaintext into the encrypted vault, verifies the copy, clears the
  column and is idempotent. Inbound verification resolves `SecretRef`
  through the server-side broker, so the signing secret is never injected
  into agent processes or returned by APIs. Deleting the hook also removes
  its server-only vault entry.
- `EventsJson`: event filter — out-of-list events become `filtered`
  deliveries.
- `PromptTemplate`: `{{path.dotted}}` rendered against the JSON payload.
  Rendered or legacy prompt content is scrubbed against the resolved signing
  secret before persistence, so payloads echoing that credential cannot
  propagate it into model context.
- Optional repo/persona/mode binding for the triggered run.
- `AutomationHookDelivery`: per-delivery audit (`accepted`/`rejected`/
  `filtered`) + idempotency — a repeated delivery id returns the original
  run.
- Payload capped at 256 KiB (413 above). Audit via
  `GET /api/v1/hooks/{id}/deliveries`.


### 5.1 First-class Jira, Linear and PagerDuty triggers

`provider` may also be `jira`, `linear` or `pagerduty`. These providers
require a signing secret at creation; there is no unsigned fallback. New
secrets are write-only in the API and are stored as server-only encrypted
vault entries referenced by `SecretRef`.

| Provider | Signature header | Event/delivery keys | Default template |
|---|---|---|---|
| `jira` | `X-Hub-Signature: sha256=<hex HMAC-SHA256>` | `webhookEvent` + `X-Atlassian-Webhook-Identifier` | `jira.issue.default` |
| `linear` | `Linear-Signature: <hex HMAC-SHA256>` | `Linear-Event`/`action` + `Linear-Delivery` | `linear.issue.default` |
| `pagerduty` | `X-PagerDuty-Signature: v1=<hex>, v1=<hex>` | `event.event_type` + `event.id` | `pagerduty.incident.default` |

All HMACs are calculated over the exact raw UTF-8 request body and compared
in fixed time. Linear payloads with `webhookTimestamp` are rejected when the
timestamp is more than five minutes old or in the future. PagerDuty accepts
any matching `v1=` entry, supporting secret rotation.

Operational setup: generate a random signing secret, create the hook with the
JSON below, copy the returned hook URL into the provider webhook configuration
and paste the same secret only into that provider. PagerDuty can overlap
multiple `v1=` signatures during provider-side rotation. Because this slice
does not add a hook update endpoint, changing the stored secret requires
creating a replacement hook and updating the provider webhook configuration;
operators never read the stored value back from OpenWebUiCode.

Example creation:

```json
{
  "name": "linear issue triage",
  "provider": "linear",
  "secret": "<webhook-signing-secret>",
  "events": ["Issue"],
  "templateKey": "linear.issue.default",
  "filters": {
    "action": { "in": ["create", "update"] },
    "data.team.key": { "eq": "ENG" },
    "data.assignee.displayName": { "exists": true },
    "data.title": { "contains": "bug" }
  },
  "chatId": null
}
```

`templateKey` selects a versioned built-in template. The `*.default` keys are
stable aliases for the current `*.v1` implementations; explicit v1 keys
(`jira.issue.v1`, `linear.issue.v1`, `pagerduty.incident.v1`) are also accepted.
The templates only read
whitelisted fields, wrap every external value as `<untrusted_input>`, truncate
long strings and never include the full payload. A custom `promptTemplate` may
override them, but it is mutually exclusive with `templateKey`, capped at 4000
characters and still subject to provenance wrapping, render caps and signing
secret redaction.

`filters` are provider-allowlisted dotted payload paths evaluated before a
run is created. Supported operators are `eq`, `in`, `contains` (ordinal string
operations) and `exists`; all fields are combined with AND. A non-matching
delivery is audited as `filtered` with a generic reason and creates no run.
The complete payload is never persisted in delivery audit.

### 5.2 Automated PR review pipeline

An `AutomationHook` may opt into `pipeline: "pr-review"` with
`provider: "github"`. This creates a dedicated chat and accepts only GitHub
`pull_request` events (`opened`, `synchronize`, `reopened`) for the configured
`owner/repo`, optionally intersected by label names. `modelId` is mandatory;
custom prompt, persona, and mode templates are rejected so the reviewed
repository cannot redefine the pipeline. `securityReview` is an optional
boolean defaulting to `false`; it is valid only for this pipeline.

Accepted deliveries enqueue the embedded canonical `review-orchestrator` in
the normal durable run dispatcher with read-only tools, strict delegation
limits, and a scratch/light workspace binding (`gh_view`/`gh_diff` are the
source of truth; there is no PR checkout in v1). GitHub read tools are
confined to the PR number that fired the hook, including delegated lenses, and
delegation cannot override the webhook repository or clone URL. Scratch-backed
light bindings are recreated after archival instead of falling back to the
workspace root, so untrusted diff content cannot pivot the reviewer into other
pull requests or files. Terminal runs are handled by
`PrReviewRunNotifier`, which independently fetches the diff, hashes it
(SHA-256), parses exactly one strict JSON output object, upserts a versioned
RunArtifact keyed by `pr-review:{hookId}:{prNumber}`, and creates or updates
one marker-based summary issue comment per hook/PR. Existing markers are
trusted only when authored by the effective GitHub token login; newer runs win
stale updates, and model, parse, and GitHub failures remain auditable in artifact
metadata. Text from the model is flattened, Markdown-escaped and stripped of
HTTP(S) URLs before inline publication. Automated review never writes files, executes shell commands,
pushes, merges, approves, or requests changes. `inlineComments` is a second
optional boolean defaulting to `false`, valid only for this pipeline. When it
is enabled, terminal publication validates structured finding fields
(`path`, `line`, `side`, `severity`, `confidence`, `title`, `body`,
`fingerprint`) against the GitHub pull-file patches before posting anything.
Only high/medium-severity findings with high confidence are eligible;
deterministic caps default to 10 comments per review and 3 per file, and the
optional `inlineMaxPerReview`/`inlineMaxPerFile` hook fields are bounded by the
safe ceilings of 20 per review and 3 per file. Valid findings are published in
one formal Pull Request Review whose event is always `COMMENT`, each body
carries a stable server-scoped
fingerprint, existing fingerprints are not duplicated, and invalid positions,
binary/truncated patches or GitHub API failures degrade to the auditable
summary-only path without deleting the artifact. The summary comment remains
in either mode.

Pull-file reading is paginated through at most ten pages of 100 files
(a defensive ceiling of 1000). The unified patch text remains limited to
16 KiB, but that cutoff does not interrupt the structured inventory used for
inline validation; when a ceiling may leave content out, the response marks
the diff as truncated and coverage remains explicitly partial.

Existing `pr-review` hooks can replace this configuration without recreating
the webhook through `PUT /api/v1/hooks/{id}/inline-comments` (authenticated and
owner-only). The body requires an explicit `inlineComments` value and may
include `inlineMaxPerReview`/`inlineMaxPerFile`; hooks outside GitHub
pr-review, caps outside the safe ceilings, or incomplete configuration return
400 without a partial write, and disabling clears the persisted caps.

When `securityReview` is enabled, the same root review run delegates the
embedded canonical `security-review-orchestrator` for one additional
standard-depth pass and merges verified findings into the same strict JSON
object. The parent toolset becomes the minimal read-only union needed by both
orchestrators (including read-only web lookup for concrete supply-chain
verification), while delegation, strict-tool and repository/PR confinement are
unchanged. There is still exactly one artifact key and one summary comment;
both audit `securityReview` and the artifact metadata counts `security-*`
findings when structured output is available. A corrupt installation missing
the embedded security orchestrator fails the delivery auditably rather than
falling back to a project override.

The versioned quality ruler lives in
`evals/datasets/pr-review-security.v1.jsonl` (8 synthetic cases covering true
positives, forbidden false positives, prompt injection, JSON schema,
truncated coverage and read-only trajectory) plus behavioral scenarios in
`evals/scenarios/pr-review-*.eval.json` and
`evals/scenarios/security-review-*.eval.json`. The mock scenarios run through
`tools/run_agent_evals.py`; the JSONL dataset is documentation/input for
owner-approved real-model evaluations only and is never executed automatically
by CI or webhooks. See `evals/README.md` for import/run steps.

### 5.2 Messaging gateway — Slack/Teams/Telegram commands

The messaging gateway accepts exact control commands only after signature
verification, dedup and peer pairing. `status` reports the active/latest run;
`stop`/`cancel` use the same canonical stop semantics as the REST endpoint;
`respond <answer>` resolves only a pending `question_asked` through the
canonical approval gate. Mutable tool approvals are never approved inline —
the external reply directs the owner to the authenticated web UI.

Runs created from a gateway carry their external target in `MetaJson.gateway`.
When they emit `approval_asked` or `question_asked`, the gateway attention
observer sends a sanitized notification to that same external chat/thread;
arguments, paths, stack traces and internals are not forwarded. Configure
`WEBUI_PUBLIC_URL` (or `Webui__PublicUrl`) with an absolute HTTP(S) base URL,
without user-info/query/fragment, to include the canonical `/c/{chatId}` link.
Missing or invalid configuration only omits the link.
Teams setup uses the same Settings → Gateway flow. Register a Bot Framework
bot with a Microsoft App ID, add the Microsoft Teams channel to that bot,
copy the generated client secret, and configure the messaging endpoint as the
channel webhook shown by OpenWebUI. In Settings,
choose `teams` and enter the Microsoft App ID, tenant id (or `botframework.com`
for the multi-tenant registration) and client secret. The client secret and
bot token bundle are stored encrypted in the server-side vault as
server-only entries and never returned by the API or injected into agent
processes; only the public Microsoft App ID is reused as the inbound
JWT audience. Teams v1 is text-only: personal conversations are accepted
directly, while channel/group messages require a bot mention. Replies and
attention notifications use the incoming Activity `serviceUrl` and preserve
the root thread when present.


## 6. Agent teams

No Team entity — the existing chat hierarchy is the roster:

- `Chat.TeamId` = root chat id; `TeamRole` = `leader` | `member`.
- `delegate_task` with `"team": true` materializes the team on the root
  (`EnsureRootTeamAsync`, idempotent); `"resume_chat_id"` resumes an
  existing member instead of creating a new chat.
- `TeamTask` — durable shared task list (`pending`/`in_progress`/`done`).
- Tools: `team_task` (create/claim/complete), `team_message` (a durable
  message to an idle member becomes a `ChatMessage` + notification),
  `team_status` (roster + tasks + active runs).
- Inbox = the existing steer/queue; status at `GET /api/v1/chats/{id}/team`.
- `TeamService.ResolveTeamIdAsync` walks `ParentChatId` for legacy chats
  without the column.

## 7. ADE terminal

- `POST /api/v1/terminal/sessions` accepts `chatId`, `runId`, `workdir` —
  resolution order: explicit workdir (must be inside `data/`) → isolated
  run worktree → chat-bound workspace → default user workspace.
- `GET /api/v1/terminal/sessions?chatId=` filters by chat.
- **`/ws/terminal`** multiplexes N sessions on one connection:
  `{op, sid, ...}` frames with `attach`/`detach`/`input`/`resize`/
  `create`/`kill`; replies `sessions`/`output`/`exit`/`created`/`error`.
  Disconnect only detaches — sessions survive for reattach (64 KiB
  scrollback).
- Legacy `/ws/terminal/{id}` endpoint keeps working.
- The **Terminal** tab inside the chat view opens a session bound to the
  conversation's worktree.
- Deleting a chat kills bound PTYs **before** removing directories.

## 8. Attention inbox

One badge fed by two sources:

- **Persisted** (`UserAttention`): `run:{id}` (`run_completed`/`run_failed`
  via `AttentionObserver`), `term:{id}` (spontaneously exited PTY —
  kill/reap/delete does not raise an item).
- **Synthetic**: `chat:{id}` (`approval`) — chats with a run awaiting
  decision, from the in-memory `ChatRunApprovals`.

```
GET  /api/v1/attention            → merged list (approvals first)
POST /api/v1/attention/{key}/seen → dismisses a persisted item (404 if absent)
GET  /api/v1/chats/attention/count → approvals + persisted (badge)
```

- Upsert by `(UserId, Key)` — re-raising the same source never duplicates.
- Deleting a chat wipes its bound items.
- The observer writes through an independent DI scope — it never flushes
  the run's shared `DbContext`.

## 9. Workspace cleanup on chat delete

Guaranteed order in `ChatEndpoints.ReleaseChatDiskAsync`:

1. `TerminalSessionManager.KillForChatAsync` — PTYs before removing dirs.
2. Per-run isolated worktrees — `git worktree remove --force` + `prune`
   (direct removal fallback if git fails).
3. `CheckpointService.DeleteForWorkdir` — checkpoint repos and file
   manifests for each workdir.
4. `WorkspaceRepoService.ReleaseChatWorkspaceAsync` — binding + main
   directory (base repo preserved until worktrees are gone).

Same routine on delete-all. Locked directories are left for the retention
sweeper (best-effort).

## 10. Bilingual architecture documentation

Living architecture has canonical pairs in `docs/pt/architecture/` and
`docs/en/architecture/`. New ADRs, design documents and Mermaid sources must
be created/updated in both languages before merge; translation is not an
architectural redecision. Legacy `docs/architecture/*.md` paths are
compatibility redirects and must not receive substantive content. The
`runtime-architecture.html/json` archify artifact is an auxiliary visual view
maintained in pt-BR; substantive content must exist in bilingual Markdown.
Before documentation PRs, run `python3 tools/check-docs-parity.py`.

The checker also inventories `.specs/SPEC-*.md` and `docs/specs/SPEC-*.md` and
fails when a terminal SPEC is referenced as pending/roadmap/planned in living
documentation. Historical reports and archived SPECs are outside the scan;
`docs/sdd/specs/spec-*.md` blueprints in `Draft` must not be presented as
approved or executable. Use `python3 tools/check-docs-parity.py --warn-only`
to also show lower-confidence heuristic warnings; strict findings still fail.
When changing the checker, run
`python3 -m unittest discover -s tests/tools -p 'test_*.py'`.

Index: [architecture/README.md](architecture/README.md) ·
[pt-BR version](../pt/architecture/README.md).

## Quick reference

| Surface | Detail |
|---|---|
| Observer | `IAgentRunObserver` via DI (scoped) |
| Interceptor | `IRunInterceptor` (`Order`, veto) |
| Tool result | additive `runtime` envelope (`agentRuntime.unifiedEnvelope`) |
| Prompt | `ISystemPromptContributor` (`Order`) |
| Headless | `--headless --user-email --prompt` |
| RPC | `POST /api/v1/rpc` |
| ACP | `open-webui-acp` binary (stdio) |
| MCP | `dotnet run --project src/OpenWebUI.Mcp` |
| Webhook | `POST /api/v1/hooks/{token}` + `X-Hub-Signature-256` |
| Team | `GET /api/v1/chats/{id}/team` |
| Terminal | `/ws/terminal` (mux) · `/ws/terminal/{id}` (legacy) |
| Attention | `GET /api/v1/attention` · `POST /{key}/seen` |

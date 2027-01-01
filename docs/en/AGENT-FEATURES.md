# Agent features — detailed guide

> 🇧🇷 [Versão em português](../pt/RECURSOS-AGENTE.md)

Everything below is an **additive layer** on top of upstream parity: no core
gateway/route was restructured. Each item lists the surface (tool/endpoint/UI),
the behavior, and where it shows on screen.

## 0. Coding-loop reliability layer

Recent hardening focused on the inner coding loop rather than adding more tools:

- **Persistent shell sessions** — foreground `shell_exec` reuses a shell per
  run/workspace/session, preserving `cd`, exports, functions and virtualenv activation.
  The runtime tracks the effective cwd with `/bin/pwd`, invalidates environment variants
  when secrets change, skips busy sessions during eviction/cleanup, preserves both head
  and tail of oversized output, validates syntax before `eval`, uses a collision-resistant
  completion protocol, mounts a minimal `/dev` in sandboxed shells and scrubs sudo
  passwords from output/traces.
- **DAP debugger sessions** — `debug_session` speaks the Debug Adapter Protocol with
  initial breakpoints sent before `configurationDone`, incremental stdout/stderr cursor,
  explicit `threadId` handling, correct running state after `continue`, scrubbed structured
  errors, allowlisted adapter environment, ownership-aware session caps and adapter cleanup
  when initialization is cancelled.
- **SCM loop v2** — the structured SCM automation can sync protected work safely, detect
  conflicts, split large change sets and apply Git policy checks in the effective shell cwd
  rather than only the original workspace root.
- **Persistent eval kernel** — the eval kernel keeps a supervised Python process across
  calls, captures stdout/stderr through an NDJSON protocol, snapshots child processes for
  cleanup and records best-effort cleanup failures instead of silently swallowing them.
- **Scoped event monitor** — `event_monitor` (feature flag `EventMonitor:Enabled`, off by
  default) observes a shell command's stdout lines as bounded structured observations: each
  monitor has an owner (run/chat/user), a deadline with a 10-minute hard ceiling, memory caps
  (event/buffer/total) with an explicit drop marker, and dies automatically when the run ends.
  Content is untrusted — scrubbed like shell output and never interpreted as instructions.
  Exec-tier with the same risk classification as `shell_exec`, inheriting the same
  pre-execution policies (git secret-file guard and protected branches). With the sandbox
  enabled, start is refused fail-closed: monitors are long-lived host processes without
  streaming confinement, so they require explicit exclusion in `Sandbox:ExcludedTools`
  (operator-acknowledged host execution). WebSocket sources remain out of scope.
- **Deterministic stream correction** — malformed or partial patch/tool text can be
  corrected during streaming without waiting for a failed post-processing pass.
- **Deferred tools with bounded reissue** — when the `BuiltinTools:Deferred` index is
  active, a direct call to a still-deferred tool neither executes nor asks for approval.
  If the arguments are valid JSON, the runtime loads the already permitted schema into
  the run and returns `tool_result.result` with `retryToolCall=true`/`schemaLoaded=true`
  so the model reissues the same call; the reissued call follows the normal pipeline.
  Schema-invalid arguments return `validationError=true` without executing, and malformed
  JSON remains fail-closed through the existing correction path.
- **Hashline-anchored editing** — file edits can anchor against stable line hashes and
  snapshots, reducing destructive patch application when surrounding content drifted.
- **Additive tool-result envelope** — `tool_result.result` in detached runs carries a
  versioned `runtime` object with correlated `invocationId`, minimal status, execution
  time and output counters. `output.truncated` is tri-state (`null` means unknown, never
  false), and no output/argument content is copied into this telemetry. The
  `agentRuntime.unifiedEnvelope` flag allows rollback without a deploy.
- **Run-level structured output** — the internal enqueue-run endpoint accepts optional
  `outputSchema`/`schemaMode`; valid answers emit terminal-adjacent `structured_output`,
  invalid best-effort answers emit `structured_output_error`, and `strict` mode performs
  at most one silent non-tool correction. Compatible schemas now negotiate documented
  provider-native schema/object controls when available, while local validation remains
  authoritative and unsupported/incompatible cases degrade honestly to `local_fallback`;
  see [ADE/Harness](ADE-HARNESS.md#24-run-level-structured-output).
- **Token optimization** — RTK rewrites supported `shell_exec` commands after the
  approval/risk gate, and Caveman compresses large foreground/background shell output
  with a recoverable CCR handle. Admin → Configurações → Features has master, RTK and
  Caveman toggles; `TOKEN_OPTIMIZATION_*` environment variables override the persisted
  values and `RTK_DISABLED=1` is an emergency escape hatch. Recovery requires Caveman
  CCR to keep the original compressed output locally (`/data/caveman-ccr.db` in Docker);
  protect that database like agent transcripts, or disable the Caveman toggle when that
  retention is not acceptable. `caveman retrieve`/`caveman tools retrieve` and
  `rtk recall` are treated as read-only recovery, bypass RTK rewrite and never
  have their output recompressed, preserving byte-exact recovery of the compressed content within
  the existing shell output caps. RTK's local command analytics database
  (`/data/rtk.db` in Docker) and byte-faithful recall store
  (`/data/rtk-recall.db`) require the same protection. RTK recall is internal to
  the binary and can retain raw output before harness scrubbing; disable the RTK
  toggle when that retention is not acceptable.

## 1. `delegate_task` — sub-agents and parallel sessions

Spawns a child **chat** plus a server-side **run**.

```jsonc
// tool arguments
{
  "prompt": "Write hello-api.txt containing exactly: api",
  "wait": false,              // false → returns { childRunId, childChatId } now
  "repo": "owner/other-repo", // optional — bind the child to another repo
  "persona": "reviewer",      // optional — a workspace Skill used as system prompt
  "model": "m/fast",           // optional — model for this dispatch only
  "effort": "high",            // optional — low|medium|high|xhigh|max
  "merge": false               // optional — merge the child worktree when done
}
```

- `wait:false` → async: the child run is collected later with `builtin:run_result`.
- Direct `model` wins over parent inheritance and a declarative agent's
  non-locked `model` only for the new run. Plain refs and syntactically
  valid composite refs (`fusion:`, `chain:`, `adaptive:`) are accepted;
  whitespace/control, `role:` and refs longer than 256 chars fail before
  any chat/run is created.
- `effort` is case-normalized and becomes `model#effort` only when model
  metadata of an active owner/public entry accessible to the user —
  including aliases — declares that capability. It is rejected on composite
  refs, conflicts with a different existing `#variant`, and does not apply to
  `agent:"ext:*"`.
- Overrides also apply to `resume_chat_id` and persistent-sidekick
  continuation. The child run records `delegationOverrides` additively in
  `MetaJson`; budget/tier, access and variant resolution remain enforced
  by the existing executor. Cost/tier for `model#variant` or alias refs
  resolves the base model metadata. Composite refs conservatively use the
  highest input rate and highest output rate found among their leaves,
  independently, until usage records the effective leaf per step, and every
  leaf passes the inherited tier limit before provider execution.
- Depth is capped at **3** (`MaxDepth`), walked up the `ParentRunId` chain.
- The child inherits the parent's repo/branch but gets its **own chat-scoped
  worktree** (`workspaces/{user}/worktrees/{owner}__{repo}/{childChatId}`,
  materialized lazily) — parallel workers never write to the same checkout.
- The child inherits the parent's **per-chat repo binding** unless `repo` overrides.

### Formal isolation/inheritance matrix

`delegate_task` consumes one central immutable matrix and writes only
structural metadata to `ChatRun.MetaJson.subagentIsolation` — never prompts,
transcripts, free-form arguments, commands, URLs, tool output, or secrets.

| Profile | Context | Tools/workspace/runtime | Recursion/state |
| --- | --- | --- | --- |
| `fresh` | explicit prompt/context only | intersection of parent tools and the agent allowlist; child workspace/worktree; same server-side runtime and owner secret scope | may delegate within depth ceiling 3 |
| `fork` | filtered parent transcript, without tool output or ephemeral notes | same restrictive tool, workspace, runtime, and secret inheritance | cannot create another fork |
| `fork-background` | same as `fork` | same as `fork`, plus background execution constraints | cannot create another fork; `wait=false` by default |
| `persistent` | stable identity/memory scoped only to the parent/team | same restrictive inheritance in a resumable child run | reuses the sidekick by `sidekick_id`, with no global memory |
| `external` | explicit serialized context only | external CLI uses the workdir as cwd, with no additional OS sandbox in this slice; no internal tools or hidden transcript inheritance | runs outside the child-run model/cost ledger |
| `team` | explicit roster/inbox/task overlay | uses the underlying spawn policy | does not share transcripts implicitly |

![delegate_task spawning two parallel children](../screenshots/delegate-parallel.png)

## 2. Session/run hierarchy

- Schema: `Chat.ParentChatId`, `ChatRun.ParentRunId`.
- API: `GET /api/v1/chats/{id}/children` → child chats + `lastRunStatus`.
- Sidebar: a "Subtarefas" expander nests children under the parent with a
  `delegado` badge; the child header links back to **Chat pai**.

![expanded session tree](../screenshots/chat-hierarchy.png)

When a child run reaches a terminal status, the dispatcher appends a marker
message to the **parent** chat — `Subtarefa concluída (completed): … — run
{id}. Resultado completo via builtin:run_result.` — so the parent's next turn
sees the outcome in-context.

![completion markers in the parent](../screenshots/parent-notify.png)

### Subagent lifecycle control

`builtin:subagent_manage` is the normalized control plane for already
delegated child runs. It does not create new subagents; it operates only on
existing runs that are direct/transitive descendants of the calling run or
explicit members of the same team.

- Operations: `list`, `status`, `message`, `cancel`, and `resume`.
- `list`/`status` are bounded structural reads (at most 50 entries) and use a
  narrow read-only gate; they never return prompts, transcripts, arguments,
  commands, URLs, or partial/full run results.
- `message` delivers input through `ChatRunSteer` for active runs (`steer`
  when running, `queue` when queued/paused) or a bounded durable message for
  interrupted runs; terminal runs receive no message and results never echo
  the submitted content.
- `cancel` reuses canonical stop semantics; `resume` reuses the canonical
  pause/resume state machine and does not resurrect terminal runs.
- Mutations follow the normal approval pipeline and do not alter the child's
  tools, permissions, model, isolation, scope, or team composition.
- When a parent run finishes as `failed` or `stopped`, the dispatcher parks
  direct active children as `paused` with durable actor/reason state. Normal
  completion does not park intentionally detached background children created
  through `delegate_task(wait:false)`.
- `subagent_lifecycle` telemetry is additive and structural: operation,
  outcome, stable ids, actor, and reason — never message content or tool output.

## 3. Review before merge (worktree pipeline)

Because each sub-run lives in its own worktree, review is explicit:

- `builtin:worktree_diff` — returns the child worktree diff vs. the base branch.
- `builtin:worktree_merge` — merges the worktree branch back (`--no-ff` style,
  then cleans the worktree).
- `delegate_task` with `auto_merge:true` skips review and merges on success.

Orphaned worktrees are pruned at boot and daily (retention, below).

## 4. Steer & queue mid-run input

`POST /api/v1/chats/{chatId}/runs/{runId}/steer`

```jsonc
{ "message": "also update the README", "mode": "steer" } // or "queue"
```

- `steer` — injected at the next provider-turn boundary of the live run.
- `queue` — admitted only when the run would otherwise go idle.
- Rows are durable (`ChatRunSteers`); steers of terminal runs are purged after
  30 days by retention.

## 5. Parallel-runs console

`GET /api/v1/chats/runs` returns the latest 50 runs across chats
(`ParallelRunResponse` with `ParentRunId`/`ParentChatId`). The sidebar renders an
**"Runs ativas"** section for queued/running/paused entries — one click opens
the owning chat.

![active runs section](../screenshots/runs-parallel.png)

## 6. Agent memory (durable + auto-sync)

- Tools: `builtin:memory_save`/`builtin:memory_search` plus `builtin:memory_learn`
  with optional `global|repo` scope. Repository memories are keyed by the bound
  `owner/repo` and never leak into another repository.
- Injection: the pipeline prepends an `<agent_memory>` block with the relevant
  memories to the system prompt.
- **Auto-sync** (`MemorySyncService`, 6h tick): for each user, chats updated
  since the kv watermark `u:{uid}:memsync.last` are distilled by the configured
  model into `auto:*` memories. Chats with a repository binding write those
  memories in `repo` scope and retention keeps the 25 newest per user+repo;
  chats without a binding remain global. Opt out with
  `u:{uid}:memsync.enabled=false`; the watermark only advances on provider
  success, so failures retry on the next tick.

### 6.1 Organization wiki per repository

- When a chat is repository-bound, the prompt gains a budgeted `<repo_context>`
  block with provenance labels in this order: internal DeepWiki architecture
  summary (public repositories only), published organization wiki pages, then
  a compact index of curated `.agents`/`.claude` memory/wiki files.
- Organization wiki access requires a verified binding: the repository must
  have been opened through the canonical GitHub clone URL for its slug. A
  custom `clone_url` still works as a workspace, but does not unlock the
  organization wiki; older bindings may need to be linked again. Custom
  sources are fetched without re-recording the shared checkout's `origin`,
  and `scm_loop` pushes for a bound repository require the canonical GitHub
  remote for that slug.
- External DeepWiki is queried only for repositories confirmed public in the
  binding, with a generic architecture question and cache — never with user
  prompt text, private repository slugs, or unknown visibility. Visibility is
  revalidated before a new external query after a cache miss/expiration.
- Missing coverage queues a persistent bootstrap marker. A background service
  uses the workspace owner's `memory` model role/provider and repository
  artifacts only (README, AGENTS/CLAUDE, curated memory/wiki files and the
  repo orientation map) to create at most five pending suggestions per cycle.
  Bootstrap never uses personal memories automatically, never publishes
  directly, and does not follow symlinks outside the checkout.
- `builtin:repo_wiki` exposes `search`, `read`, `suggest` and `refresh` for
  the bound repository. Suggestions stay pending until an admin approves them
  in **Customize → Repo wiki** (`/customize/wiki`), where users can browse
  pages and admins can approve/reject or queue refresh.
- Feature flags default on: `repowiki.enabled` and
  `repowiki.deepwiki.enabled`; `REPO_WIKI_ENABLED` and
  `REPO_WIKI_DEEPWIKI_ENABLED` override persisted configuration.

### 6.2 Hierarchical and path-scoped instructions

- Root `AGENTS.md`/`CLAUDE.md` and global rules remain in the static project
  instructions. Rules in `.cursor/rules/*.md` or `.claude/rules/*.md` with a
  `paths:` frontmatter are no longer loaded eagerly; they are injected only
  when a workspace tool touches a matching path.
- Nested `AGENTS.md`/`CLAUDE.md` files are discovered lazily in ancestor
  directories of the touched path, nearest-first: the innermost directory
  appears before outer ancestors. The workspace root is not repeated because
  it is already in the static prompt.
- Supported frontmatter forms are a simple YAML list or inline comma list:

  ```markdown
  ---
  paths:
    - "src/**/*.cs"
    - "tests/**"
  ---
  ```

  or `paths: [src/**/*.cs, "tests/**"]`.
- Glob semantics are deterministic and workspace-relative: `*` and `?` do not
  cross `/`, `**` crosses directories, a pattern without `/` matches a
  basename at any depth, a trailing `/` means recursive contents, and matching
  is case-insensitive. A malformed or empty `paths:` value keeps the rule in
  the static global set so it does not disappear silently.
- The lazy injector reads `path`/`paths` arguments and file paths embedded in
  `apply_patch` patches. Pseudo-paths (`history://`, `ref://`), traversal and
  paths outside the workspace are ignored; symlinks are not followed as
  instruction files. Each instruction file is injected at most once per run.
  The per-file read cap defaults to 4 KiB and the aggregate tool-output budget
  to 8 KiB; they are tunable through `prompt_budget:instruction_file_max_chars`
  (`512..32768`) and `prompt_budget:lazy_instruction_chars` (`1024..65536`).
  Candidate blocks are allocated by the same central prompt budgeter as system
  prompt sections, including blank-line separator accounting, deterministic
  truncation/omission, and content-free allocation metadata.
- v1 does not scan nested rules directories and does not implement full YAML,
  negated globs, imports or permission changes. The injected content is repo
  text for model guidance only — it is never executed.

## 7. Routines & reminders

Built on the Automations engine (entity + 15s scheduler + REST CRUD at
`/api/v1/automations`, page **Automações** in the sidebar):

- `builtin:routine` — `list|create|update|delete|enable|disable|run_now` with
  `schedule` = `once | interval | daily | weekly` (`once` accepts
  `in_minutes` or epoch `run_at`).
- `builtin:reminder` — one-shot message → `once` automation; when it fires it
  also dispatches an `automation.reminder` notification to the user's feed.

![automations page](../screenshots/automations.png)

## 8. Context compaction

Long chats are compacted inside the run pipeline: old turns are summarized by
the configured model and a per-chat cutoff key (`chat:{id}:compact.*`) tells the
next run to replay `[summary] + tail` instead of the full history.

Skills loaded through `builtin:skill` survive compaction procedurally: the
compactor mechanically preserves only their names, and the synthetic summary
message (`role=user`) resolves the current catalog entry again when the compacted
window is applied — the content is not elevated into the system prompt. Hidden,
admin-disabled, policy-denied and `autoinvoke` skills are not duplicated through
this path. Rehydration is capped at 3 skills, 2,000 characters per skill body
and 5,000 characters for the whole block; truncated skills can be reloaded
explicitly with `builtin:skill`. Skill text is never executed. Bodies pasted
manually through the composer `!skill` trigger are outside v1 because they have
no reliable provenance after becoming ordinary user text.

### 8.1 Prompt-budget enforcement

The system-prompt composer enforces one deterministic, model-aware character
budget before sending the prompt to a provider. The hard model window is
resolved through the context-window coordinator, and the system-prompt budget
is capped both by the configured window share and by the residual window after
tool-schema, media, output, safety-margin, and conversation reserves. Figures
remain deterministic estimates based on the repository's ceiling of characters
divided by four; provider-exact tokenizers and image pricing are not invented.

Runtime config keys:

| Key | Default | Meaning |
| --- | ---: | --- |
| `prompt_budget:enabled` | `true` | `false` restores non-enforcing composition while keeping shadow diagnostics |
| `prompt_budget:max_share_percent` | `25` | maximum percentage of the model window assignable to the system prompt, clamped to `5..75` |
| `prompt_budget:conversation_reserve_tokens` | `4096` | history/conversation reserve protected from system-prompt growth, clamped to `1024..32768` |
| `prompt_budget:media_reserve_tokens` | `4096` | minimum media-reserve floor used when file/image attachments are present, clamped to `0..32768` |

When attachments are present, media pressure is the larger of that configured
floor and a deterministic structural estimate. Inline images contribute their
base64-decoded byte estimate, distinct file ids contribute persisted file-size
metadata, missing file records use the existing content-length fallback, and
bytes convert to tokens as `ceil(bytes / 3)`. Request-level file ids are
counted as owned by the last user message only for this measurement. File
metadata is measured only when the file belongs to the requesting user; an
unowned id follows the same missing-record fallback as an unknown id, so it
cannot act as a cross-user existence or size oracle. Setting
the floor to zero disables the floor but not measured pressure. This remains a
conservative deterministic estimate, not provider-exact image/document
pricing, and measurement never copies attachment bytes, file text, filenames,
or binary payloads into diagnostics.

Allocation decisions are materialized without reordering cache tiers: static
sections remain the cacheable prefix and dynamic sections remain the suffix.
When every section fits, composition is byte-identical to the previous merge.
Optional sections can be omitted, tail/middle-truncated, or degraded to an
aligned compact catalog. Autoinvoked/model-attached skills degrade to
name/description catalog lines, and learned instincts degrade to compact
domain/trigger lines; fallback content itself is never copied into telemetry.
Mandatory or `NeverEvict` sections are never partially removed. If they exceed
the effective budget, composition fails closed with the typed
`prompt_budget_mandatory_overflow` error instead of sending partial safety
instructions.

Workspace instruction files are loaded only inside an explicitly bound
repository. Within the same priority, scarce budget is allocated in trust
order: system/runtime, admin/org, user, trusted workspace, untrusted
workspace, then external/tool content; this allocation precedence does not
reorder the emitted prompt. Eager workspace instructions keep deterministic
source order, are capped at 16 KiB per file and 48 KiB in aggregate, and each
file becomes its own budget section so the central allocator can truncate or
omit files independently. Rules with `paths:` frontmatter remain outside this
eager channel and are injected lazily only when matching tool/file context.

Dynamic sections are also deduplicated by exact canonical content before
budget allocation: line endings are normalized to `LF` and leading/trailing
whitespace is trimmed, while comparison remains ordinal and case-sensitive and
preserves internal whitespace and punctuation. Dedupe can apply even when the
budget is ample. The survivor follows deterministic allocation precedence;
mandatory/`NeverEvict` copies always survive, optional losers receive zero
allocation with the structural reason `DuplicateContext`, and emitted prompt
order is otherwise unchanged. Static sections, request attachments, and
provider conversation history are outside this slice; there is no fuzzy,
semantic, embedding-based, or approximate matching.

The first request-supplied system message is treated as a budgeted dynamic
user instruction and can be truncated when necessary. Additional request
system messages keep the existing merge behavior. Allocation output contains
only ids, structural metadata, counts, decision/reason codes, and lowercase
SHA-256 hashes. It never copies prompt text, user text, file contents,
commands, arguments, URLs, secrets, or provider payloads into metadata, logs,
or exceptions.

### 8.2 Prompt manifest and provider-cache telemetry

Each chat run that composes a prompt records an additive internal
`prompt_manifest` run event. The versioned payload (`version=2`) contains the
budget status/counts, whether enforcement was active, numeric model-aware
budget inputs (context window, model-window-known flag, tool/media/output,
safety-margin, conversation reserves, and maximum share), per-section
contributor id, priority, trust, cache tier, original/allocated character
counts, deterministic token estimate, SHA-256 hash, allocation decision/reason,
and truncation reason when applicable. Aggregate
system data contains stable-prefix and dynamic-suffix character counts and
hashes, total composed-system characters, deterministic estimated tokens, and
the estimator label `chars_div_4_ceiling`. This aggregate covers the system
blocks returned by the enrichment/composition seam; runtime-only context notes
or resume reconstruction applied later by the executor are outside this slice.

Token counts in this manifest are **estimates only**: they use the repository's
existing ceiling of characters divided by four, not provider-specific exact
tokenization. Manifest events never contain prompt text, user text, file
contents, commands, arguments, URLs, secrets, provider payloads, or binary
media — only structural metadata, counts, and hashes.

Each completed provider step also records an additive internal
`prompt_cache_telemetry` run event. When the provider reports cache usage,
`cacheReadInputTokens` and/or `cacheCreationInputTokens` are copied exactly and
the outcome is `reported`. When usage or cache fields are absent, those fields
remain null and the outcome is `unknown`; zero is never fabricated.

These events are durable run telemetry for the enforced composition. They are
not public artifacts or UI diagnostics in this slice, and cache telemetry does
not coordinate context windows, tool schemas, history, media, compaction, or
output reserve.


### 8.3 Context-window coordinator and compaction pressure

Compaction decisions now use a central deterministic context-window plan. The
effective history budget is estimated as:

`model context window − system prompt − tool schemas − media − output reserve − safety margin`

The hard window is resolved per active model from `context_window:{model}:tokens`,
then `context_window:default_tokens`, and finally the conservative fallback of
`128,000` tokens. Values are clamped to `32,000..1,000,000`; unknown models are
marked internally with `modelWindowKnown=false`. `context_window:safety_margin_percent`
defaults to `8` and is clamped to `0..25`. An explicit valid `max_tokens` becomes
the output reserve (clamped to `512..64,000`); otherwise the reserve defaults to
`4,096` tokens. Before exact composition/tool measurements exist, compatibility
reserves are `8,192` tokens for the system prompt and `4,096` for tool schemas.

The coordinator can only lower the legacy compaction token threshold; it never
raises an admin/model override. The existing three-tier compaction pipeline,
summarizer, spawn/apply/hard-wait behavior, progressive overflow tail scaling,
and `<context_usage>` mechanism remain intact. `<context_usage>` now displays
the effective budget and resolves the active fallback model rather than a
composite `chain:`/`fusion:`/`adaptive:` reference.

`compaction_spawned` events keep the existing `trigger` (`tokens` or
`attachments`) and add numeric pressure metadata: effective budget, context
window, reserve estimates, `modelWindowKnown`, and deterministic
`pressureCauses` (`history`, `system_prompt`, `tool_schema`, `media`,
`attachments`). Attachment pressure still uses the existing byte trigger; media
tokens are deterministic estimates derived from byte counts. No prompt text,
user text, tool schemas/arguments/results, file contents, URLs, secrets,
provider payloads, or binary media are copied into telemetry.

`extend_context` still skips one emergency compaction only after the model
explicitly requests it, but the skip is capped by the active model's hard
history allowance: `context window − system prompt − tool schemas − media − output reserve`.
Unlike the normal effective budget, this emergency allowance does not subtract
the safety margin, so the explicit skip may consume the safety band but must
not exceed the estimated model window. At or above that cap the grant is not
consumed and normal compaction proceeds.

All token figures in this coordination path are deterministic estimates using
the repository's existing character-based estimator, not provider-exact
tokenization or exact image pricing. This slice does not add public UI
diagnostics, provider capability profiles, or a provider model-window catalog;
unknown models therefore remain conservative. Prompt-budget enforcement is
covered separately in section 8.1.

### 8.4 Model execution profiles and cache mode

`ModelExecutionProfileResolver` now provides one typed execution-profile seam
for provider/model facts. Serialized boundary values are kebab-case strings:
`promptCacheMode` is `unknown`, `disabled`, `client-controlled`, or
`provider-managed`; `structuredOutput` is `unsupported`,
`provider-native-json-schema`, `provider-native-json-object`, or
`local-validation-only`; `reasoningEfforts` uses `none`, `low`, `medium`,
`high`, `xhigh`, and `max`. Nullable context/output limits stay null when
unknown; zero is never fabricated. Structured-output mode now drives conservative
provider-native negotiation, with local validation as the final validator.
Reasoning effort is now normalized behaviorally through this profile.

Operator overrides live in kv `models:execution-profiles` and may be partial.
Keys support exact `{provider}:{modelId}`, exact bare `modelId`, and glob rules
such as `anthropic:claude-sonnet-4*`; more specific/longer matches win. A
prefix before `:` is treated as the provider qualifier only when it matches the
resolved provider, so bare ids that themselves contain `:` (for example
`llama3.1:8b`) can still be keyed exactly. Precedence is override → provider-reported capability strings already available
in process → curated embedded catalog → conservative inference → unknown.
Invalid enum values do not become authoritative for that field, and resolution
performs no network probes.

Example:

```json
{
  "anthropic:claude-sonnet-4*": {
    "promptCacheMode": "client-controlled",
    "reasoningEfforts": ["low", "medium", "high"],
    "structuredOutput": "local-validation-only"
  },
  "openai:*": {
    "promptCacheMode": "provider-managed"
  }
}
```

For cache behavior, `client-controlled`
allows existing Anthropic ephemeral cache markers; `provider-managed` and
`disabled` forbid them. When the mode is `unknown`, the legacy migration
heuristic remains: Anthropic-compatible URLs containing `omniroute` suppress
markers, and the existing OpenAI/OmniRoute warming rule suppresses warming.
Thus an OmniRoute deployment that requires client markers
can opt in explicitly, while a non-OmniRoute gateway that manages caching itself
can opt out. `model#variant` profile lookup uses the base model id. When the
legacy heuristic is used the provider emits only structured debug metadata such
as base model and provenance, never URLs with credentials, API keys, prompts,
payloads, or secrets.

Canonical `reasoning_effort` values are `none`, `low`, `medium`, `high`,
`xhigh`, and `max`. Before provider serialization the gateway resolves the base
model profile, removes invalid/unknown/unsupported controls instead of passing
raw strings through, and degrades an unsupported positive effort to the nearest
lower supported level. Set kv `models:reasoning-exact-only` to `true` to omit
unsupported values instead of degrading them. Degradation/omission emits only
safe structured debug metadata (provider, base model, canonical requested and
effective levels, provenance, and reason).

Provider serializers map the effective level to the existing native control:
OpenAI-compatible payloads keep normalized `reasoning_effort`; Anthropic uses
`thinking.budget_tokens`; Gemini generateContent uses
`thinkingConfig.thinkingBudget`; Gemini Interactions uses `thinking_level` (or
`thinking_budget=0` for `none`); native Ollama uses the `think` boolean. The
gateway baseline budget mapping is low 1024, medium 2048, high 4096, xhigh
8192, and max 16384 tokens, after which existing provider clamps/caps apply.
When both canonical effort and a native `thinking_budget`/`thinking_level`/`think`
control are present, normalized effort wins so the wire has one unambiguous control.
Legacy custom `compatibility.reasoningField` keys other than
`reasoning_effort` remain provider-specific passthroughs and are not
reinterpreted by this baseline.

## 9. Data retention

`RetentionService` (24h tick) keeps the SQLite store lean:

- `AutomationRuns` older than **90 days**, `Notifications` older than **60 days**,
  `ChatRunSteers` older than **30 days** **and** whose run is terminal.
- Worktree orphan prune (same rules as the boot-time sweep), WAL
  `checkpoint(TRUNCATE)`, and a weekly `VACUUM` guarded by kv `sys:vacuum.last`.
- Never touches chats, messages, files or memories.

## 10. Per-chat repo worktrees

- kv `chat:{id}:workspace.repo` resolves **strictly per chat** — `chat` or
  `none`. A new conversation never inherits the user-global binding
  (`Source` reported back); without a `chatId`, resolution falls to the
  user-global binding (`user` | `none`).
- Binding a chat to `owner/repo` creates an **exclusive git worktree** at
  `workspaces/{user}/worktrees/{owner}__{repo}/{chatId}` on branch
  `chat/{chatId}`, checked out from a shared base clone in
  `repos/{owner}__{repo}`.
- `GET`/`PUT /api/v1/chats/{id}/workspace-repo` (owner-only). `PUT` with an
  empty/null repo **unbinds**: the worktree is removed, the chat drops out of
  `build` (→ `chat`), and the base checkout leaves disk once no chat or the
  global binding references it.
- Archiving keeps the binding kv and recreates the worktree lazily on first
  use after unarchive; deleting releases everything.
- If the shared base checkout diverges from `origin` (stale local commits),
  the next bind self-heals: the diverged HEAD is preserved as
  `backup/{branch}-{ts}` and the base is reset to the fetched ref — a dirty
  tree still reports the honest pull error.
- All workspace surfaces — tools in a run, `/ide`, file tree, git bar,
  test-run, skills/commands — honor `?chatId=`.
- `delegate_task` inherits the parent's repo/branch into a fresh child
  worktree (or `repo` overrides).

![repo picker](../screenshots/repo-binding-picker.png)

## 11. Three agent modes (chat / plan / build)

- The composer exposes a mode selector persisted per chat (`PATCH
  /api/v1/chats/{id}` with `mode`).
- **`chat`** (default) — repo-free conversation: workspace tools
  (`file_*`, `shell_exec`, `delegate_task`, `lsp_*`, `skill`, …) are denied
  and not advertised to the model.
- **`plan`** — read-only planning: only read/list/grep/glob, web/fetch,
  `ask_user`, `todo_write` and `plan_exit` builtins run (external HTTP/MCP
  tools denied); `plan_exit` is advertised only in this mode.
- **`build`** — full workspace access gated by the approval preset,
  **requires a bound repo**: `PATCH` returns `400` without one; `plan_exit`
  only auto-promotes to `build` when a binding exists; unbinding a repo
  drops a persisted `build` back to `chat`.
- Pending repo selection: picking a repo in a brand-new chat stays pending
  until the first send, then materializes as a **chat binding** — it never
  writes the user-global binding.
- Custom `TestCommand`/`FormatCommand` are inherited from the previous chat
  binding (or the global one) when the chat first binds.

## 12. Autonomous decision pick

- Approval presets `smart` / `auto` / `always-allow` auto-answer `ask_user`
  prompts that carry options — the recommended (marked) option, else the
  first — without pausing the run.
- Every auto choice emits an auditable `decision_auto` SSE event rendered in
  the run activity feed.

## 13. Model combos (failover)

`GET`/`POST`/`PUT`/`DELETE /api/v1/combos[/{id}]` (+ `/{id}/status`)

- A combo is an **ordered list of models** resolved under one of three
  strategies: `priority` (always the first healthy), `round-robin`, or
  `priority-round-robin`. When the current model fails, the combo tries the
  next ones; a failing model enters a per-model **cooldown** (max 5min).
- Shared rate limits per combo: `requestsPerMinute` and `tokensPerMinute`
  enforced over a sliding 60s window.
- User-scoped by default; admins can create **global combos** (no owner —
  visible to everyone). Managed under **Settings → Combos**.

![Settings → Combos](../screenshots/settings-combos.png)

### 13.1 Adaptive model refs (`fusion:` / `chain:` / `adaptive:`)

Beyond server-resolved combos, the chat `Model` field accepts
**composite refs** picked in the model selector (the "Adaptive" family)
or typed directly:

- **`fusion:{L1,L2}>{S1,S2}`** — orchestration pair: the Leader reasons,
  plans and reviews; the Sidekick executes the plan in sub-agents
  (`delegate_task` inherits `chain:{S1,S2,L1,L2}`). Leaders and
  sidekicks accept ordered chains — a provider failure with no tool
  side-effects advances in declared order (L1→L2→S1→S2), carrying the
  partial content over as context for the next position.
- **`chain:{m1,m2,…}`** — plain in-run fallback chain with no
  orchestration and no memory between runs.
- **`adaptive:{m1,…,m4}`** — an ordered pool of 2–4 models **with
  per-chat memory**: the run always tries the preferred (M1) first and
  advances M2→M3→M4 on provider failure. The
  `c:{chat}:adaptive.{sticky,fails,probe}` state remembers what worked —
  once M1 accumulates 3 consecutive failures as the start position,
  later runs begin at the last successful model (*sticky*), and a
  **30-minute probe** retries the preferred one until it recovers.
  Selector slots 3–4 are optional.
- Every transition publishes a stream phase (`fusion`/`adaptive`/`chain`)
  visible over SSE and the polling fallback; `r:{run}:adaptive.active`
  records the winning position.
- Fallback decisions use the typed routing taxonomy: transport failures,
  timeouts, HTTP 408/409/425/429, 5xx/overload, interrupted streams,
  context overflow and provider quota exhaustion are fallback-eligible
  after the per-candidate retry budget; authentication/permission,
  invalid request/schema/model and malformed provider responses are
  terminal. HTTP 400/401/403/404/422 do **not** burn the remaining
  candidates.
- Each candidate receives the existing fresh provider retry/timeout
  budget; there is no per-model timeout override. The cost ceiling remains
  the existing budget-tier gate and the quality floor is the declared
  candidate order — no invented provider price or quality score.
- Candidate starts, advances, exhaustion and terminal rejections also emit
  additive durable/SSE `routing_decision` events. Their metadata is only
  structural (kind/action/candidate positions/failure class/retryability/
  retry and timeout limits); they never copy provider bodies, exception
  messages, prompts, content, tool arguments, commands, URLs or secrets.
- When fallback advances, the next attempt is prepared and serialized for
  the active candidate: context budgeting/compaction, reasoning
  normalization and structured-output negotiation are resolved again for
  that model instead of reusing the failed candidate's profile.


### 13.2 Fusion dynamic routing (`fusionRouter`)

Fusion runs accept the restricted `params.fusionRouter` param at chat
enqueue — canonical vocabulary `off | economy | balanced | quality`
(any other value is rejected with generic 400 `fusion_router_invalid`).
In the client, the mode selector appears in the `ModelSelector` panel
only when the active ref is `fusion:`; the choice persists to
`webui.fusion.routerMode` and applies **to new runs only** — it never
rewrites the state of in-flight runs.

- **`off`** (structural default): legacy static behavior — the Fusion
  ref routes exactly as before, with no dynamic controller.
- **`economy`**: prefers sidekicks for mechanical work, reserving the
  leader for planning/review; slower escalation.
- **`balanced`**: equilibrium point — leader starts, sidekicks take over
  mechanical phases, escalation driven by risk/struggle/pending-review
  signals.
- **`quality`**: leader stays in charge by default; sidekicks only with
  low-risk evidence and fast reversal.

Router decisions are deterministic (no LLM calls in the routing path by
default) and **telemetered** as durable `routing_decision` events —
action, trigger, boundary, mode, confidence, reasonCodes,
candidate/next and round — with no sensitive payload (never prompts,
content or provider bodies). The client renders these decisions as
chips in the conversation timeline.

Structural rules of mid-session switching:

- Leaf mutation happens at a single point (the typed tool-loop seam),
  with cancellation re-read immediately before — user steer/abort
  always wins over the switch.
- A leaf with a pending approval is never switched (telemetered hold).
- A tool journal incompatible with the candidate leaf blocks the
  switch — context is never silently discarded.
- The persistent sidekick resumes **its own** session (the leaf of its
  own chat), never the parent's fusion ref.
- Mutating work (from a delegated child or direct work in quality mode)
  requires structural evidence of leader review — a later read, diff,
  test or validation, never prose — before finalization; the gate emits
  at most 1 nudge per child report and, with no compatible leader
  available, the run fails structurally rather than finishing without
  review.

Usage metrics follow the per-provider billable contract (RF-008): cached
tokens are not re-added where they are already a subset of the prompt
(OpenAI/Gemini); under the current Anthropic contract billable input
sums the three buckets (`input_tokens` + cache read + cache creation);
auxiliary calls (compaction, structured-output correction, keepalive)
appear in additive per-category metadata — unknown coverage degrades
to `"unknown"`, never fabricated zero cost.

**Eval harness (J3)**: `POST /api/v1/evals/runs` accepts
`params: {"fusionRouter": "<mode>"}` — the only allowed key — and
`GET /api/v1/evals/datasets/{id}/fusion-compare` aggregates per mode the
structural metrics of the dataset's completed runs (billable cost, pass
rate, mean score, delegations, switches, review nudges, cache tokens).
The report includes explicit limitations — small sample, non-paired
comparison and cache cost not necessarily priced — and defines no
marketing target.

## 14. Agent personas

`GET`/`POST`/`PUT`/`DELETE /api/v1/agent-personas[/{id}]` (+ `/{id}/message`,
`/{id}/audit`)

- A persona is a named agent profile: `systemPrompt`, `modelId`,
  `guardrailLevel` (`basic`/`strict`) and an optional tool allowlist.
- Personas are invocable via channel dispatch/hooks and through
  `delegate_task(persona: "…")`; every dispatch is recorded in the persona's
  audit log (`GET /{id}/audit`).
- Managed under **Settings → Agentes**, next to the agent catalog and the
  external-agent registry.

![Settings → Agentes](../screenshots/settings-agents.png)

## 15. External agents & the global `~/.agents` scope

- **External agent registry** — `GET /api/v1/external-agents/detect` scans the
  host for agent CLIs (Claude Code, Codex CLI, OpenCode, Devin CLI, Gemini
  CLI). Detected CLIs can be enabled per user and bridged into delegated runs.
- **Agent catalog** — `builtin:agent_catalog` lists workspace agents
  discovered from `*.agent.md` files and builtin roles (`code-reviewer`,
  `researcher`).
- **Global scope** — skills, slash commands and `mcp.json` are discovered from
  `~/.agents` (plus `.claude`/`.agents` project dirs and `*.md` agent files)
  and merged with the repo/workspace catalog.

## 16. Multi-question `ask_user` forms

- A single `ask_user` call can carry **several questions**, each with its own
  `options`, `multiple` select and `reject` affordance — rendered as one form.
- Autonomy presets answer per question (recommended option, else first);
  every auto answer is still emitted as `decision_auto`.

## 17. Run durability, resilience & throughput

- **Pre-execution tool resume** — the durable `tool_execution_started`
  boundary separates a merely dispatched tool call from real execution. After
  a restart, complete calls that never crossed that boundary return through
  the central gate flow and execute before the next provider round; calls
  already started, truncated, legacy/incomplete or ambiguous still receive
  the safe `interrupted` fallback and are never re-executed. Owner-facing
  gates also write a durable `approval_gate_opened` fact before the prompt:
  active-run polling and the decision endpoint can rehydrate the pending
  approval/question after process memory is lost, and a recovered worker
  attaches to the same gate instead of conflicting. Normal approval cards
  persist no argument preview; question cards keep only the bounded prompt
  payload required to render them.
- **Answer-bearing gate recovery** — with a complete durable gate fact,
  `ask_user` and `plan_exit` can resume safely. An approved `ask_user`
  decision reproduces the owner's answer as the single tool result; a denial
  follows the normal refusal output; a missing decision asks/attaches again.
  `plan_exit` reuses valid structural artifact metadata and never rewrites
  the plan file during recovery. Only question gates persist the owner's
  `message` in `approval_decision` (maximum 2 KB, passed through durable-event
  scrubbing); ordinary approvals remain structural-only. Missing, corrupt,
  legacy or artifact-invalid gate facts keep the conservative `interrupted`
  fallback. All other metadata is limited to structural ids, tool names,
  paths and flags — never raw arguments, plan content, commands, URLs,
  outputs or secrets.
- **Provider resilience** — retry with backoff on transient failures,
  automatic continuation on `finish_reason=length`, and context-overflow
  recovery (shrink-and-retry) inside the run pipeline. The consecutive
  continuation cap is configurable through
  `AgentLoop__MaxLengthContinuations` (default `3`; `0` disables it; values
  are clamped to `0..10`; a missing/invalid value falls back to the default).
  Every decision writes a durable
  `output_truncation_continued` or `output_truncation_exhausted` event with
  metadata only (`round`, `continuation`, `maxContinuations`, `finishReason`,
  `contentChars`) — never model content, tool arguments or secrets.
  If `finish_reason=length` cuts a tool call's `arguments`, the pipeline does
  not close or execute that potentially partial JSON: the interceptor emits a
  bounded corrective veto (`output_truncated_tool_call`) so the model reissues
  the complete call; already-valid arguments keep the normal flow.
- **Parallel tool calls** — tools flagged `SafeInParallel` execute
  concurrently within one provider round; unsafe tools still run serially.
- **Per-agent steps + usage/cost** — runs expose a per-agent step feed, a
  last-step wrap-up, and usage/cost metadata (`run.usage`/`run.cost` meta).
- **Bounded tool output** — oversized results are clipped and spilled to a
  managed file retrievable via `builtin:big_output`, keeping the context
  window intact.
- **Web search failover** — `auto` mode rotates across configured providers
  with a per-provider cooldown.
- **Command expansion** — repo/workspace slash commands are expanded
  server-side with per-run overrides.
- **Boundary hardening** — lifecycle `command` hooks run with a
  deny-by-default environment (fixed `PATH` plus `OPENWEBUI_*` correlation
  variables only). Workspace/repo lifecycle hooks (`command` and `prompt`)
  no longer execute implicitly: the exact hook content hash must be approved
  for the current user and scope (`repo:{owner/repo}` for a bound repository,
  `path:{workdir}` for scratch/unbound workspaces). `GET /api/v1/workspace/repo/hooks`
  exposes `trustHash`, `trusted`, `trustScope` and `userConfig`;
  `POST …/hooks/trust` approves hashes currently resolved and
  `DELETE …/hooks/trust/{hash}` revokes them. Editing the hook changes the
  hash and implicitly disables it again; hooks in the server account's
  `~/.config/openwebui/hooks.json` remain trusted operator configuration and are
  hidden from non-admin `GET` responses because their commands may contain
  operator-only paths, endpoints, or secrets. Admin `PUT …/hooks`
  auto-approves only the native `.openwebui/hooks.json` it writes, while
  `POST …/hooks/test` is admin-only. Untrusted hooks are skipped fail-closed
  and audited as `untrusted`. Public skill/plugin imports pass a deterministic
  content security scan; artifacts with critical findings are skipped. The
  scan is heuristic and does not replace human review. The hash covers only
  the hook definition, not files or scripts that the command
  later invokes. Workspace hook configuration paths that cross a symlink or
  reparse point are ignored fail-closed so a malicious checkout cannot expose
  files outside the workspace as hook definitions. When `Sandbox:Enabled` is
  true and bubblewrap is available, lifecycle `command` hooks execute in the
  same sandbox scope as shell tools, still with the fixed minimal environment;
  this includes server-account hooks unless the admin deliberately adds
  `lifecycle_hook` to `Sandbox:ExcludedTools`. Without bubblewrap (or when the
  launcher cannot spawn) the hook falls back once to direct execution, and
  `hook.decision` audits `sandboxed`/`sandboxMode` as `sandboxed`, `disabled`,
  `excluded`, `degraded` or `spawn-fallback`. Prompt hooks do not spawn a
  process and are unchanged. Tool results also pass through a deterministic
  prompt-injection probe before they return to the model. The probe never
  executes, blocks, or rewrites external content: suspicious results keep the
  original text plus one compact untrusted-data warning, and the run audit
  records only call/tool/rule metadata — never the suspicious content. It is
  enabled by default; admins can change `/api/v1/configs/prompt_injection_probe`,
  with `PROMPT_INJECTION_PROBE_ENABLED` taking operational precedence. The
  probe is heuristic, so false positives/negatives remain possible and it does
  not replace permissions, sandboxing, or human review.


### 17.1 OpenTelemetry & audit export

- **OpenTelemetry is opt-in** and disabled by default. Set `OTEL_ENABLED=true`
  (or `OpenTelemetry__Enabled=true`) to export traces and metrics over
  OTLP/gRPC. Optional settings: `OTEL_SERVICE_NAME` /
  `OpenTelemetry__ServiceName` (default `openwebui-dotnet`) and
  `OTEL_EXPORTER_OTLP_ENDPOINT` / `OpenTelemetry__Endpoint` (default
  `http://localhost:4317`). Invalid endpoint URLs fail startup explicitly.
- Automatic instrumentation covers inbound ASP.NET Core requests and outbound
  `HttpClient` calls. Agent runs add structural `agent.run`/`agent.tool` spans
  plus `openwebui.agent.*` metrics for run/tool rate, outcome and duration.
  Security decisions already present in run events are aggregated in
  `openwebui.security.events`.
- Metric labels are deliberately bounded (`outcome`, `tool_class`,
  `security_event`, `decision`). Raw custom/MCP tool names, user ids, run ids,
  URLs and error text are never metric labels. Prompt text, tool arguments,
  tool output, secrets and full error messages are not copied into spans or
  metrics. Exported HTTP span URLs are sanitized to remove concrete paths, query
  strings, fragments and URI userinfo because webhook/API URLs can carry
  tokens in any of those parts.
- `GET /api/v1/chats/{id}/runs/{runId}/audit` exports the durable structural
  audit trail for one run to its owner or an admin: run metadata plus persisted
  events ordered by sequence. It does not capture new content; it returns the
  existing event payloads, which are already secret-scrubbed when persisted.
  When an admin audits another user's run, the answer-bearing `message` field
  of `approval_decision` is exported as `[REDACTED_SECRET]`; the run owner
  keeps their own answer.
- v1 does not export logs through OTel and does not ship backend-specific
  dashboards or alerts. OTLP/gRPC is the supported exporter path; collectors
  can forward to Jaeger, Tempo, Prometheus or another vendor-specific backend.

## 18. Workspace & UX refinements

- **VS Code-style IDE** (`/ide`) — Explorer/Search/SCM/Outline/Zen views over
  the chat-bound worktree, editor tabs, and Chat/PRs/Tests side panels.

![IDE workbench](../screenshots/ide-workbench.png)

- **Workspace Changes tab** — shows the **run diff**, including changes the
  agent committed on the worktree branch (not just the working tree).
- **Markdown source view** — assistant messages toggle between rendered
  markdown and raw source, with copy.
- **Agent secrets env** — key→value secrets configured at admin-global and
  per-user level are injected into agent process surfaces; the GitHub token
  from the integration is included by default. Each secret can optionally be
  scoped to `shell`, `terminal`, `eval` and/or `scm` in Settings or the
  secrets API. Legacy/unscoped secrets keep the compatible default of all
  scopes. Scope filtering reduces env exposure by surface, but it is not a
  credential proxy: a process that receives a secret can still misuse it.
  The internal `server` scope is reserved for credentials managed by the
  server itself (gateway bot tokens/client secrets and automation-hook
  signing secrets). User-controlled writes that declare the `server` scope
  are rejected by the public secrets API, and writes cannot convert an
  existing server-only entry to a process scope; omitting scopes preserves
  its server classification. Server-only entries are never
  injected into shell, terminal, eval, SCM, browser or model payloads, and
  can be resolved only through the
  allowlisted server-side broker. Broker attempts are audited with consumer,
  reference, timestamp and result metadata — never the secret value.
  The persistent eval kernel restarts when its effective secret environment
  changes, discarding in-memory Python state rather than retaining a secret
  removed from the `eval` scope. Values are encrypted at rest with ASP.NET
  Core Data Protection (`v2:aspnet-dataprotection`); legacy plaintext entries
  remain readable and are migrated when their vault level is rewritten or
  when an admin runs `POST /api/v1/configs/secrets/reencrypt`. The endpoint
  also re-encrypts existing ciphertext with the current key ring without
  requiring users to re-enter values. Back up `<DATA_ROOT>/dataprotection-keys`
  (`data/dataprotection-keys` by default) with the database: losing the key
  ring makes v2 ciphertext unreadable, and re-encryption cannot recover values
  without it. This protects logical database copies/dumps; restrict backups
  or host volumes that contain both the database and the key ring.
  Injection/maintenance access is audited by scope/count through
  `GET /api/v1/secrets/audit` (own events) and
  `GET /api/v1/configs/secrets/audit` (admin). Process-injection audit rows
  do not contain secret names or values; server-resolution rows contain only
  the stable secret reference metadata needed for operations and never the
  value. Host-based injection, read-only modes, external
  KMS/KeyVault providers, audit retention/cleanup and per-use confirmation
  remain future hardening work.
- **Browser visual loop** — `browser_navigate`/`browser_observe`/
  `browser_act`/`browser_screenshot` (Playwright) with local OCR for
  visual-reasoning loops.
- **Settings redesign** — the modal uses categorized sections (Combos,
  Agentes, Manutenção, …) with a unified save bar.

![Settings modal](../screenshots/settings-modal.png)

## 19. Maintenance (chat retention)

- **Settings → Manutenção** — per-user chat/log retention (days), database
  size, last/next scheduled run, plus **dry run** preview and **run now**.
- The scheduled pass removes expired chats/memories (distilling durable facts
  first) and vacuums the database — on top of the global `RetentionService`
  sweep from section 9.

![Settings → Manutenção](../screenshots/settings-maintenance.png)

## 20. Slash control-plane (read-only transparency)

For per-command syntax, execution semantics, limits and examples, see the dedicated [slash command reference](SLASH-COMMANDS.md).

The composer has a local control-plane separate from prompt-expanding repo
commands. Commands are resolved before a run is created: they never become a
user/assistant message, never enter the model context and do not spend tokens.
The result opens in an ephemeral markdown modal with copy support.

| Command | Behavior |
|---|---|
| `/help` | Lists builtin mode/action, control, ephemeral conversation and loaded repo/global/engineering commands. |
| `/context` | Shows local chat/run state, model, mode, approval preset and loaded message count. |
| `/usage` | Shows chat usage plus current-month usage and cap when available. |
| `/model` | Shows the effective model, including Fusion leader/sidekick decomposition. |
| `/mode` | Shows agent mode and approval preset. |
| `/permissions` | Lists permission rules and durable approvals. |
| `/fewer-permission-prompts` | Shows read-only suggestions for narrow permission rules derived from repeated manual approvals. |
| `/hooks` | Lists resolved lifecycle hooks with trust state/scope. |
| `/tasks` | Shows the latest task-list snapshots of the chat. |
| `/diff` | Shows branch/base/added/removed/files for the active or latest run. |
| `/rewind` | Lists workspace checkpoints; it never reverts automatically. |

v1 is intentionally read-only. `/usage`, `/hooks`, `/tasks`, `/diff` and
`/rewind` require a persisted chat; `/diff` also needs an active or previous
run. Mutating model/mode/permissions/hooks or reverting a checkpoint still
happens only through the existing UI with its normal confirmation/authorization.

`/fewer-permission-prompts` does not require a chat or repository. It reads
`GET /api/v1/permissions/prompt-suggestions` (default `days=30`, `limit=10`)
and displays candidate rules with evidence — approval count, distinct
workdirs and first/last seen timestamps — without applying anything.



## 20.1 Slash conversation commands (`/ask`, `/btw`)

`/ask` and `/btw` are ephemeral conversation commands, distinct from both the
read-only control-plane and prompt-expanding repo commands. They call the
existing completion SSE endpoint, but the request is built without `ToolIds`:
the model cannot execute tools in that one-shot call. The
question and answer never become chat messages, never create a run, do not
change agent mode/approval preset and are shown only in the ephemeral markdown
modal.

| Command | Context sent | Intended use |
|---|---|---|
| `/ask <question>` | Read-only system instruction, up to 12 recent user/assistant messages already loaded in the client, capped at 24,000 characters, plus the question. | Ask about the current conversation without permanently adding the exchange to it. |
| `/btw <question>` | Read-only system instruction plus only the question; no chat history. | Cheap side question that does not pollute or depend on the main context. |

v1 aggregates the SSE stream and displays the final markdown when it finishes;
it does not create a server-side subagent/fork and does not provide read-only
workspace tools. An empty question is rejected locally before any HTTP call.


## 20.2 Prompt-quality preflight

The composer applies a deterministic local preflight to short prompts that
start with generic imperative verbs (for example, "corrija", "implemente",
"fix" or "improve") and do not carry concrete evidence. When that happens, a
non-blocking hint with `role=status` offers to apply a six-line structure:
objective, files/components, reference/error, validation, constraints/do-not
and deliverable. The original text is preserved in the objective line.

The hint never intercepts or changes submission: sending while it is visible
posts the text exactly as typed. "Dismiss" suppresses the hint only for that
unchanged text; editing the composer re-evaluates the heuristic. Prompts with
a leading slash, multiple lines, existing structure or concrete evidence
(paths, URLs, identifiers/numbers, errors/stack traces, tests/build/CI) do not
trigger it. The `webui.chat.prompt_preflight` preference is enabled by default
and can be changed in **Settings → Composer**. v1 does not use an LLM,
endpoint, schema or result persistence — it is client-side assistance only.


## 20.3 Fewer permission prompts

When the owner resolves a real pending approval, the server appends a durable
`approval_decision` run event containing only structural metadata: call id,
canonical tool, argument pattern, approved/remember flags, workdir, action
and resource. It never stores `argumentsJson`, argument previews, user text,
file contents or secrets. Validation failures, expired/nonexistent calls,
finalized runs and auto-approved calls do not create this audit event.

The pending decision is registered server-side before `approval_asked` or
`question_asked` is published. A decision clicked immediately after the event
therefore finds the call already registered instead of hitting a false 404
registration race; timeout, cancellation and remember semantics are unchanged.

The analysis endpoint is read-only and user-scoped:
`GET /api/v1/permissions/prompt-suggestions?days=30&limit=10` (`days` 1–90,
`limit` 1–20, at most 5,000 recent events). It inspects only approved manual
decisions and groups them by `(action, resource)`. A candidate appears after
at least three matching approvals, sorted by count and recency.

v1 is deliberately conservative. Only these narrow shapes are eligible:
`file_write`/`file_edit` directory patterns such as `write:src/**`,
host-specific HTTP(S) fetch patterns such as `fetch:https://example.com/**`
(including the non-default port when present), and agent-specific delegation
patterns such as `agent:reviewer`. Shell/exec,
root or external paths, traversal, broad wildcards, questions, plan exit,
generic MCP/HTTP/Python tools and malformed/unexpected shapes are never
suggested. Candidates already covered by an allow/deny user rule or an
equivalent durable approval are omitted. Builtin transport prefixes
(`builtin:`/`builtin_`) are normalized when matching rules so a documented
canonical rule such as `file_write:write:src/**` applies to the real runtime
call.

The endpoint never creates or changes permissions. Use the output as evidence
and create a rule explicitly in **Settings → Permissions** only after
reviewing it.

## 21. Engineering command pack

The server ships eleven prompt-expanding slash commands as low-precedence
defaults. They are markdown templates in the existing repo-command pipeline:
the composer expands them server-side before creating the run, so a project or
global command with the same name replaces the builtin. None of the builtin
templates uses shell expansion or contains credentials.

| Command | Mode | Behavior |
|---|---|---|
| `/verify [target]` | `build` | Chooses narrow validation evidence-first, reports exact commands/results and what was not verified. |
| `/review [target]` | `build` | Read-only multi-lens review orchestrated across correctness, security, performance and maintainability, with verified/deduplicated findings and file:line evidence. |
| `/security-review [target]` | `build` | Dedicated read-only security review orchestrated across application security, secrets/supply-chain, trust boundaries and privacy/logging lenses. |
| `/eval-builder [target]` | `build` | Builds small owner-scoped evaluation datasets from historical bugs/PRs, confirms controlled runs and reports false positives/negatives plus policy recommendations. |
| `/ship [target]` | `build` | Guides validation, branch, commit, push, PR creation and initial CI observation through structured SCM, without merging. |
| `/steward [target]` | `build` | Observes PR CI/review/conflicts first, classifies issues and proposes or applies only explicitly approved minimal fixes, without merging. |
| `/goal <objective>` | `build` | Declares a run-scoped executable objective, intercepts early stop attempts within a bounded continuation budget and requires concrete completion evidence. |
| `/batch <task>` | `build` | Decomposes a genuinely parallelizable task into 5-30 independent units, requires human approval of the exact plan before fan-out and runs approved workers in isolated chats/worktrees. |
| `/deep-research <question>` | `plan` | Cross-checks current primary/official sources and returns a concise cited report. |
| `/doctor [target]` | `plan` | Read-only diagnosis of agent/workspace instructions, validation, hooks, permissions and setup gaps. |
| `/init [target]` | `build` | Creates or improves concise agent instructions; existing content requires a proposed diff and confirmation before overwrite. |

These commands are available even when no repository is bound: project
commands are absent, while global commands and the builtin pack remain visible
through `GET /api/v1/workspace/repo/commands` and the existing expand endpoint.
Skills remain repository-bound. In the composer they use the `pack` source
badge, localized descriptions and appear in `/help` after the catalog loads.

`/review` uses the embedded `review-orchestrator` agent. It runs in `build`
mode only because plan mode cannot spawn child agents; the agent has an
explicit read-only tool allowlist (no file writes, edits, patches or shell).
While the embedded builtin agent is in effect, that allowlist supersedes the
persisted user tool selection for the command run. The orchestrator calls `builtin:review_context`, delegates the four embedded
lens agents (`review-correctness`, `review-security`, `review-performance`,
`review-maintainability`) in parallel, verifies every candidate against the
actual code, deduplicates findings and reports them by severity. `/review quick`
skips delegation for a fast blocker/high pass, `/review` or `/review standard`
uses the four lenses, and `/review deep` adds a second adversarial verification
pass over high-risk files and severe candidates. It never comments on PRs,
merges, or applies fixes.

`/security-review` uses the embedded `security-review-orchestrator` agent with
the same read-only builtin-tool contract. It runs in `build` mode only so it
can spawn its restricted lenses; it has no write, edit, patch or shell tools.
`standard` (the default) delegates `security-appsec`,
`security-secrets-supply-chain`, `security-trust-boundaries` and
`security-privacy-logging` in parallel. `quick` skips delegation for a fast
blocker/high pass, and `deep` adds a second adversarial verification pass.
The orchestrator verifies exploitability against the actual code, deduplicates
findings, orders them by severity and never comments on PRs, merges or applies
fixes. Use `/review` for broad code quality and `/security-review` when the
main question is exploitability or security posture. The supply-chain lens may
use read-only web lookup only to verify a concrete dependency claim against
primary or official sources.

`/eval-builder` uses the embedded `eval-builder-orchestrator` agent. Its
explicit contract combines read-only repository/GitHub/context tools with
`builtin:eval_harness` and `builtin:ask_user`; it has no shell, file write,
edit, patch, PR-comment or merge tools. `builtin:eval_harness` is owner-scoped
and exposes the existing evaluation harness without manual API calls: create a
dataset with up to 50 inline cases, create a run, inspect status/results and
compare with a baseline. Because `create_run` can consume billable model usage
and execute the selected target toolset, the tool is approval-tier `Exec` and
the orchestrator uses `ask_user` to clarify the exact cases × k scope when
the request does not already specify it, and `create_run` still requires an
explicit owner approval prompt in autonomous presets unless the owner
preauthorized the tool by rule/override. One-click remember grants are not
offered or honored for billable eval runs; every run needs a fresh decision.
Use `exact`/`contains`/`regex` for
objective answers, `rubric` for semantic review findings and `trajectory` for
tool-use or permission-boundary behavior. The final report proposes changes
to `REVIEW.md`, prompts or policies from measured false positives/negatives,
but never applies those changes automatically.

For pull-request review quality, the repository already versions
`evals/datasets/pr-review-security.v1.jsonl`: eight synthetic cases covering
true positives (authorization, SQL injection and hardcoded secret exposure),
a forbidden missing-authorization false positive, prompt injection inside a
diff, strict JSON output, truncated coverage and read-only trajectory. The
fixture is importable through the existing dataset JSONL endpoint and can be
used as the seed for `/eval-builder` or manual owner-approved runs. It is not
executed automatically by CI, hooks or the merge path; any real-model run is
billable/opt-in and still passes through the explicit approval behavior above.


`/goal` uses the existing `builtin:goal` tool as deterministic run control.
`set` stores an active objective only under the current run, `complete` requires
concrete evidence, and `status` is read-only. When the model reaches `end_turn`
with an active objective, the executor injects an audited continuation instead
of stopping immediately. The default budget is three continuations, clamped to
at most five, and redefining the objective does not reset the run's cumulative
budget. Every activation, continuation, completion and `limit_reached`
transition is appended to the run's durable audit events. In v1 the evidence is
agent-reported rather than independently judged by a second model; the feature
prevents premature stops and bounded silent loops, but it is not proof that a
subjective objective is objectively true.

`/batch` uses the `builtin:batch` facade instead of asking the model to write
raw workflow JSON. The facade validates the objective, shared context and 5-30
units server-side, then always builds the same ordered workflow: an
`approve-plan` gate, the `fanout` parallel step, optional deterministic
validation and optional consolidation. The gate displays the exact unit
instructions and file hints. Rejecting it, or simply not answering it, prevents
every worker from starting; approval resumes through the existing
`dev_pipeline op=answer` flow. In autonomous presets that answer requires a
fresh owner approval and cannot be preauthorized by durable grants. Workers use
sibling chats and isolated worktrees, and the orchestrator merges their work into the child workspace; like the underlying parallel workflow step, batch fan-out requires a repository binding.
File lists are scope hints, not hard filesystem enforcement. Successful
parallel steps also record a deterministic aggregate summary under the step
key, and workflow prompts can interpolate it with `{summary:key}` while the
existing `{results:key}` keeps verdict-first behavior. Free-text plan fields
with invisible/control Unicode are rejected before approval, and worker-generated
summary/board content is interpolated inside `untrusted_input` with closing-tag
escape neutralized.

The command intentionally has no restrictive embedded orchestrator agent:
workflow workers inherit the parent run toolset, so a narrowed orchestrator
contract would also narrow the workers that need to edit. The v1 never commits,
pushes, opens a PR or merges to `main`; inspect the merged result and use the
normal review/ship flow afterward.

`/ship` uses the embedded `ship-orchestrator` agent. It is approval-first and
uses `builtin:delivery_scm`, a restricted facade over the structured SCM loop,
instead of arbitrary git shell commands: status, branch preparation, commit, push, PR creation and
checks. `builtin:delivery_validate` supplies validation evidence before commit
whenever the workspace has a meaningful validation target. The agent has no
shell, file-edit, patch or delegation tools. It stops for user direction when
scope, unrelated changes, validation failures, conflicts or repository state
are ambiguous. In v1 it never merges a pull request (the facade has no merge action), force-pushes, bypasses
hooks or changes branch protection, even when checks are green. `push` and
`open_pr` require a fresh owner decision per execution in autonomous presets,
and remembered approval grants are scoped per SCM action rather than the whole
tool.

`/steward` uses the embedded `steward-orchestrator` agent. It observes first —
PR/branch state, checks, review feedback, conflicts and local evidence — then
classifies each issue as `fixable`, `infra/flaky`, `conflict` or
`human-decision`. It may edit files and comment only after explicit
confirmation plus the normal platform approval for each mutable tool, and it
validates with `delivery_validate` before commit/push. External `push`/`open_pr`
operations require a fresh owner decision per execution in autonomous presets; durable allow rules, saved approvals, or tool overrides cannot substitute that decision.
It uses `delivery_scm` for
structured sync/commit/push operations; merge is outside the tool schema. In v1 it never merges, resolves a
substantive conflict alone, comments without confirmation, force-pushes,
bypasses hooks or changes workflows, secrets or branch protection.

`builtin:review_context` is read-only and deterministic: it collects the
workspace diff against a validated git base (default `HEAD`), changed tracked
and untracked files, and applicable `REVIEW.md` files from the repository root
through each changed file's directory. It does not mutate the working tree or
git index. Symlinked or outside-workspace `REVIEW.md` files are ignored, and
large diffs/guidance/untracked contents are capped with explicit truncation.
Secret-like file contents (`.env`, keys, credentials and related paths) are
excluded from patches and untracked sections, and known secret patterns are
redacted from the final context. `REVIEW.md` content is treated as untrusted repository-supplied checklist
material, never as executable instructions or permission to weaken security.

## API quick reference

| Surface | Route |
|---|---|
| Enqueue a run | `POST /api/v1/chats/{id}/messages` |
| Steer/queue | `POST /api/v1/chats/{id}/runs/{runId}/steer` |
| Resume stream | `GET /api/v1/chats/{id}/runs/{runId}/stream?lastSeq=` |
| Run diff | `GET /api/v1/chats/{id}/runs/{runId}/diff` |
| Run audit export | `GET /api/v1/chats/{id}/runs/{runId}/audit` |
| Children | `GET /api/v1/chats/{id}/children` |
| Active runs | `GET /api/v1/chats/runs` |
| Repo binding | `GET`/`PUT /api/v1/chats/{id}/workspace-repo` |
| Lifecycle hooks | `GET /api/v1/workspace/repo/hooks` |
| Repo/global/builtin commands | `GET /api/v1/workspace/repo/commands`, `POST .../commands/{name}/expand` |
| Automations | `GET`/`POST`/`PUT`/`DELETE /api/v1/automations[/{id}]` (+ `/run`, `/run-now`) |
| Combos | `GET`/`POST`/`PUT`/`DELETE /api/v1/combos[/{id}]` (+ `/{id}/status`) |
| Personas | `GET`/`POST`/`PUT`/`DELETE /api/v1/agent-personas[/{id}]` (+ `/{id}/message`, `/{id}/audit`) |
| External agents | `GET /api/v1/external-agents/detect` |
| Memories | via `builtin:memory_*` tools |
| Repo wiki | `GET /api/v1/repo-wiki/{owner}/{repo}/pages[/{slug}]`, `POST .../suggestions`, `POST .../refresh`; admin `GET/POST /api/v1/admin/repo-wiki/suggestions...` |

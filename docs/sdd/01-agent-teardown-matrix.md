# Agent Teardown Matrix — Claude Code, Codex CLI, Antigravity `agy`, Devin CLI

**Analysis date:** 2026-12-21
**Host:** Ubuntu ARM64 VPS (`aarch64`)
**Status:** Evidence report for SDD blueprint — not an implementation spec
**Method:** read-only inspection of installed artifacts, `--help` runtime surfaces, generated protocol schemas, readable type/documentation files, embedded strings/symbols, and REA evidence captured under `/tmp/re-analysis/`. No binary, config, credential, or session database was modified. Credential-bearing files were not read.

## Evidence legend

- **Direct:** observed in a readable file, generated schema, `--help` output, or embedded symbol/string cited below.
- **Runtime:** observed through a non-mutating CLI command/help/schema generation on this VPS.
- **`[INFERRED]`:** architectural interpretation of direct evidence; implementation details may differ inside stripped/compiled code.
- Scratch paths such as `/tmp/re-analysis/...` are analysis artifacts on this VPS. They are intentionally not committed because runtime probes/string captures can contain proprietary prompt text or user/session-adjacent data; they are provenance references for this analysis and may be removed after Phase 4. Installed paths are cited where possible so the evidence can be re-derived.

Citation shorthands used below:

- `Claude sdk-tools` = `/home/ubuntu/.nvm/versions/node/v24.22.1/lib/node_modules/@anthropic-ai/claude-code/sdk-tools.d.ts`.
- `Devin installed docs` = `/home/ubuntu/.local/share/devin/cli/_versions/3000.17.27/share/devin/docs`.

Primary scratch evidence:

| Evidence bundle | Contents |
|---|---|
| `/tmp/re-analysis/help/` | Non-mutating CLI help captures for all four agents. |
| `/tmp/re-analysis/rea-evidence/` | REA JSON evidence for Claude, Codex, `agy`, and Devin binaries/JS artifacts. |
| `/tmp/re-analysis/claude-tool-schema-index.txt` | Indexed excerpts from Claude's readable `sdk-tools.d.ts`. |
| `/tmp/re-analysis/codex-prompt-input.json` + `codex-exec-tool-detail.txt` | Exact model-visible Codex prompt-input probe and orchestration-tool detail. |
| `/tmp/re-analysis/codex-schema/` | Generated Codex app-server JSON-RPC schemas. |
| `/tmp/re-analysis/agy-proto-symbols.txt` | Go/protobuf symbols extracted from the stripped `agy` binary. |
| `docs/CLAUDE-CODE-REA-ANALYSIS.md` | Prior repository-local Claude binary analysis, including system-prompt assembly and compaction evidence. |
| `docs/DEVIN-CLI-REA-ANALYSIS.md`, `docs/DEVIN-CLI-REA-ANALYSIS-V2.md` | Prior repository-local Devin binary analyses, including verbatim prompt fragments and compaction mechanics. |

REA-specific limitations captured during analysis:

- `inspect_rust_binary`/`inspect_go_binary` in the installed REA release have a fixed 268,435,456-byte input allowance. Codex (309,405,088 bytes) and `agy` (347,755,496 bytes) exceeded it, so their deep evidence comes from read-only help/runtime probes plus strings/symbol mining rather than REA decompilation (`/tmp/re-analysis/rea-evidence/codex-rust.json`, `/tmp/re-analysis/rea-evidence/agy-go.json`).
- Claude's artifact inspection established format/hash/size but not application control flow; the strongest Claude evidence remains the readable `sdk-tools.d.ts` plus prior string mining (`/tmp/re-analysis/rea-evidence/claude-artifact.json`).
- Devin is below the size cap, but REA Rust inspection recovered only metadata/dependency evidence, not functions or runtime control flow (`/tmp/re-analysis/rea-evidence/devin-rust.json`). Behavioral claims therefore rely on installed docs plus prior verbatim string analysis.

---

## 1. Unified side-by-side matrix

| Dimension | Claude Code 2.1.354 | Codex CLI 0.179.0 | Antigravity `agy` 1.6.1 | Devin CLI 3000.17.27 |
|---|---|---|---|---|
| **1. Tool runtime & approvals** | Rich typed tool catalog in `sdk-tools.d.ts`: file Read/Write/Edit, Glob/Grep, Bash/background Bash, WebFetch/WebSearch, NotebookEdit, MCP resource tools, TodoWrite, AskUserQuestion, Agent/Task tools, Workflow, Monitor, cron/wakeup, worktree control. Strong mode model (`default`, `plan`, `acceptEdits`, `auto`, bypass variants in schema). Evidence: original `Claude sdk-tools` lines 785-1156, 2769-2964, and 3409-3419, indexed in `/tmp/re-analysis/claude-tool-schema-index.txt`. | Two-level runtime: normal tool declarations plus a custom **`exec` JavaScript orchestration tool** running in a fresh V8 isolate. Nested tools are available as `tools.*`; the script can store/load session state, emit partial output, yield control, and bound output tokens. PTY shell has `exec_command`/`write_stdin`, session ids, output token budgets, escalation fields, and sandbox overrides. Evidence: `/tmp/re-analysis/codex-exec-tool-detail.txt:1-34,124-164,227-255`. Sandbox modes from help: `read-only`, `workspace-write`, `danger-full-access`; approvals may be automatic with `--approve-for-me`. | Protobuf evidence shows typed tool-call/result steps for filesystem, edit diff, directory listing, shell command, task management, tool search, MCP, code execution, URL context, file search, and agent tools. Permission modes map to CLI `--mode accept-edits\|auto\|plan`; `--dangerously-skip-permissions` bypasses prompts. Evidence: `/tmp/re-analysis/agy-proto-symbols.txt` entries around lines 638-712, 816-871, 1045-1161, 1370-1465, 1645-1741; `/tmp/re-analysis/help/agy.txt`. | Permission/tool governance uses typed scopes (`Read`, `Write`, `Exec`) and durable approvals. Sandbox derives writable paths from scopes and `Read(...)` deny rules; `sandbox.excluded` uses command-level `Exec(...)` rules with most-specific-match and `deny > ask > allow`. Evidence: installed docs `Devin installed docs/sandbox.mdx:7-24,69-99,118-157`; strings `/tmp/re-analysis/devin-string-candidates.txt`. |
| **2. Prompt & context assembly** | System prompt is assembled conditionally each call, with `__SYSTEM_PROMPT_STATIC_BREAKPOINT__` separating cache-stable and dynamic content. Sections include identity, tool-use doctrine, tone, task discipline, destructive-action guardrails, output styles, surface-specific behavior, autonomous-mode end-of-turn guard. Evidence: `docs/CLAUDE-CODE-REA-ANALYSIS.md:9-39`. | Exact prompt probe shows a model-visible message sequence: additional tool namespace first, then developer personality/working rules, then skills instructions, then project `AGENTS.md` and environment context. Compaction is explicitly explained to the model; commentary/final channels structure user communication. Evidence: `/tmp/re-analysis/codex-prompt-analysis.txt:2-68`, `/tmp/re-analysis/codex-context-item2.txt:59-262`. | Google interaction protobufs model content as typed parts (`Text`, `Image`, `Audio`, `Document`, `Video`, `Thought`, `ToolCall`, `ToolResult`). CLI accepts skills/agents/customizations and project instructions through Gemini/Antigravity config trees. Detailed assembly is mostly compiled; ordering is `[INFERRED]` from config/docs/log behavior. | Modular system prompt assembled from harness rules, skills catalog, environment info, mode-specific instructions, project instructions, and fusion/subagent framing. Compaction injects `<context_usage>` every turn; `extend_context` is a lead-only escape valve. Evidence: `docs/DEVIN-CLI-REA-ANALYSIS-V2.md:23-161`; embedded strings in `/tmp/re-analysis/devin-string-candidates.txt`. |
| **3. Agent loop, streaming & recovery** | Loop uses stream parsing, tool gates, parallel independent calls, user interruption, background tasks, and explicit loop-state tools. Compaction is positioned as invisible infrastructure: the model is told the conversation is not limited by context. Workflow calls can replay/cache completed steps and resume from a prior run. Evidence: `docs/CLAUDE-CODE-REA-ANALYSIS.md:62-101`; `WorkflowInput` at `Claude sdk-tools:2836-2867`. | Model communicates in commentary/final channels. Prompt instructs parallelization when independent. Unified PTY calls can yield partial output and continue through `write_stdin`; `exec` scripts can batch/compose nested tool calls in one model roundtrip. Codex supports JSONL event output and final-output JSON schema in non-interactive mode. Evidence: `/tmp/re-analysis/help/codex-exec---help.txt:128-139`, `/tmp/re-analysis/codex-exec-tool-detail.txt:124-164,227-255`. | Supports print/NDJSON streaming (`--input-format stream-json`, `--output-format stream-json`) and structured final output through `--json-schema`. ACP exposes a stdio JSON-RPC server, optionally isolating each session in a worker process with `--process-per-session`. Evidence: `/tmp/re-analysis/help/agy.txt:10-24`, `/tmp/re-analysis/help/agy-acp---help.txt:1-33`. | Loop includes foreground/background subagent notification, durable session state, compaction epochs, steer/handoff state, keepalive behavior, and stall/background shell concepts in embedded strings. `DEVIN_CONTINUE_ON_OUTPUT_TRUNCATION` continues a turn after max-output truncation up to two times. Evidence: `docs/DEVIN-CLI-REA-ANALYSIS-V2.md:249-264` and embedded strings in `/tmp/re-analysis/devin-string-candidates.txt`. |
| **4. Model abstraction & protocols** | Anthropic-native; prompt caching guided by static/dynamic breakpoint; reasoning effort exposed in agent schema (`low\|medium\|high\|xhigh\|max`); model aliases in `AgentInput` (`sonnet\|opus\|haiku\|fable`). MCP tools/resources integrated. Evidence: `Claude sdk-tools:799-805`; prior binary analysis. | OpenAI Responses-style item stream; tools can be normal function tools or custom raw-text tools. `model_reasoning_effort` and feature flags appear in config/help; structured output is file-based JSON Schema. App-server protocol is explicit generated JSON-RPC schema. Evidence: `/tmp/re-analysis/codex-schema/*.json`; `/tmp/re-analysis/help/codex-features-list.txt`. | Google/Gemini protocol typed content and tool metadata; reasoning effort flags include `none\|low\|medium\|high\|xhigh\|max`. Native tools include code execution, URL context, file search, Google search types. MCP server definitions include stdio/HTTP transports and auth-provider typing in protobuf symbols. | Multi-model routing with Fusion lead/sidekick, subagent router, admin-pinned defaults, per-profile model pinning, refusal fallback knobs, compaction thresholds, and model effort/cost controls. Evidence: `Devin installed docs/subagents.mdx:47-84`; `docs/DEVIN-CLI-REA-ANALYSIS-V2.md:249-264`. |
| **5. Multi-agent & workflow orchestration** | `AgentInput` supports subagent type, model/effort override, background-by-default execution, addressable `name`, worktree or remote isolation. `fork` inherits parent context while filtering tool output. `Workflow` scripts compose `agent()/parallel()/pipeline()/phase()` and cache completed positional steps for resume. `TaskStop` manages background work. Evidence: `Claude sdk-tools:785-826,2836-2867`. | `multi_agent_v1` deferred namespace exists in prompt probe; feature flags show `multi_agent_v2`, dynamic tools, subagent context limits and thread environments under development. Session fork/resume are first-class CLI operations. The most distinctive orchestration primitive is the `exec` meta-tool rather than a declarative agent graph. | Runtime agent tools are explicit protobuf messages: `DefineSubagent(name, description, systemPrompt)`, `InvokeSubagent(typeName, role, prompt)`, `SendMessage(recipient,message)`, `ManageSubagents(action, interactionIds)`. Result objects expose interaction ids and status. Evidence: `/tmp/re-analysis/agy-proto-symbols.txt` entries at lines 624-712 and 1712-1757. | Built-in `subagent_explore` (read-only, router/default model) and `subagent_general` (write-capable, parent model), custom profiles with tools/model/max-nesting, foreground/background semantics, resume, cancellation, parking on interruption, and persistent lead↔sidekick doctrine. Evidence: `Devin installed docs/subagents.mdx:10-29,46-99,122-148,179-243`; `docs/DEVIN-CLI-REA-ANALYSIS-V2.md:182-230`. |
| **Isolation & operational safety** | Worktree isolation in Agent schema; destructive-action doctrine in prompt; sandbox bypass is explicitly dangerous per Bash schema. | Strong CLI sandbox modes, managed worktrees, ephemeral sessions, project trust, hook trust, strict config, automatic review approvals. | `--sandbox`, worker process per ACP session, plan mode, remote-control separation, dangerous permission bypass flag. | Strongest enterprise sandbox semantics: fail-closed startup, OS-level writable/read-deny enforcement, domain filtering, excluded-command rules, org policy precedence. |
| **Extensibility** | Agents, skills, hooks, plugins, MCP, workflows, output styles. | Plugins, skills, feature flags, MCP servers, app-server API, remote control. | Plugins, agents, MCP, shared server/hub, ACP. | Skills/rules/hooks/MCP/plugins/custom subagents, enterprise policy, ACP, cloud handoff. |

---

## 2. Claude Code deep dive

### 2.1 Installation and readability

- npm package: `/home/ubuntu/.nvm/versions/node/v24.22.1/lib/node_modules/@anthropic-ai/claude-code/`
- Core binary: `bin/claude.exe`, ELF aarch64, Bun-compiled, not stripped.
- Readable schema source: `sdk-tools.d.ts` (178.1 KiB). This is the strongest direct evidence for tool contracts.
- Prior binary-mined analysis: `docs/CLAUDE-CODE-REA-ANALYSIS.md`.

### 2.2 Tool registry and schemas

Direct schema evidence from `sdk-tools.d.ts`, indexed in `/tmp/re-analysis/claude-tool-schema-index.txt`:

| Tool area | Contract highlights | Evidence |
|---|---|---|
| Agent spawning | `description`, `prompt`, `subagent_type`, optional model and effort, `run_in_background` default true, addressable `name`, `isolation: worktree\|remote`. Forks inherit parent context/model and filter tool output. | lines 785-826 |
| Shell | `command`, optional timeout, user-facing `description`, `run_in_background`, `dangerouslyDisableSandbox`; foreground cap 600000 ms, background default 1800000/max 7200000 ms. | lines 827-860 |
| File edit/read/write | Edit uses exact `old_string`/`new_string`/`replace_all`; read supports offset/limit, PDF page ranges, large-file opt-in; write requires absolute path. | lines 877-926 |
| Search | Glob pattern/path; Grep mirrors ripgrep flags: output modes, context, case, file type, head/offset, multiline. Default head limit 250. | lines 927-998 |
| User interaction | `AskUserQuestion` supports 1-4 questions, 2-4 options each, optional preview content. | lines 1157-2733 |
| Todo state | `TodoWrite` stores content/status/activeForm. | lines 1119-1128 |
| Workflow | Self-contained workflow script with `meta`; predefined name; arbitrary JSON `args`; script persisted to disk; `resumeFromRunId` replays cache positionally until the first mismatch/failure. | lines 2836-2867 |
| Monitoring | `Monitor` emits events from shell stdout lines or WebSocket frames, with timeout/capping. | lines 2944-2964 |
| Worktree | `EnterWorktree` by generated/explicit name or existing path. | lines 3409-3419 |

### 2.3 Prompt assembly and compaction

Direct binary-mined evidence summarized in `docs/CLAUDE-CODE-REA-ANALYSIS.md:9-39`:

- Conditional assembly rather than one fixed prompt.
- Static/dynamic cache breakpoint: `__SYSTEM_PROMPT_STATIC_BREAKPOINT__`.
- Sections for system/harness behavior, tone/style, dedicated-tool preference, task discipline, delivery, corrections, surface-specific behavior.
- Explicit prompt-injection warning doctrine: suspicious tool output must be flagged to the user.
- Autonomous mode changes the questioning posture: proceed for reversible in-scope actions; stop for destructive actions or genuine scope changes.
- End-of-turn guard prevents the model from ending with only a plan/promise.
- Prompt telemetry records hash/change events for system prompt, tools, and model — a cache-invalidation observability signal.

Compaction evidence in the same file (`docs/CLAUDE-CODE-REA-ANALYSIS.md:71-101`) shows summary preservation, transcript continuation, and context pressure handling. The detailed design is partly `[INFERRED]` because the implementation is compiled/minified.

### 2.4 Loop and orchestration

- Parallel independent tool calls are prompt doctrine; sequential calls for dependencies.
- Background-first subagent spawning reduces blocking; parent is notified on completion.
- Worktree and remote isolation are part of the tool schema, not an external convention.
- Workflow orchestration is unusual and important: workflows are executable scripts with positional replay caching. This is different from a simple DAG runner because the workflow itself is authored as code and can be iterated on disk.

### 2.5 Architectural lessons

1. **Typed contracts matter.** Even when the core is compiled, a public `.d.ts` makes the tool surface testable and reviewable.
2. **Cache-aware prompt assembly is a first-order architectural constraint.**
3. **Workflow replay/resume should be positional and deterministic** if workflow scripts are editable.
4. **User-interaction tools are part of the agent loop**, not UI-only embellishments.
5. **Isolation is explicit in the subagent contract** (`worktree`/`remote`), not hidden in implementation.

---

## 3. Codex CLI deep dive

### 3.1 Installation and readability

- npm launcher: `@openai/codex/bin/codex.js` — plain readable JavaScript.
- Core binary: `@openai/codex-linux-arm64/vendor/aarch64-unknown-linux-musl/bin/codex`, stripped static Rust ELF.
- Additional generated protocol schemas captured in `/tmp/re-analysis/codex-schema/`.

### 3.2 Tool runtime: the `exec` meta-tool

Direct runtime evidence from `codex debug prompt-input` (`/tmp/re-analysis/codex-exec-tool-detail.txt:1-34`):

- `functions.exec` is a **custom raw-text tool** whose input is JavaScript, not JSON.
- It evaluates the source in a fresh V8 isolate as an async module.
- No Node, filesystem, network, or console access inside the isolate.
- Nested enabled tools are exposed on a global `tools` object with normalized JavaScript identifiers.
- First-line pragma controls execution, e.g. `// @exec: {"yield_time_ms":10000,"max_output_tokens":1000}`.
- Defaults observed: `yield_time_ms=30000`, `max_output_tokens=10000`.
- Helpers include `exit`, `text`, `image`, `audio`, `store`, `load`, `notify`, `setTimeout`, `clearTimeout`, `ALL_TOOLS`, and `yield_control`.
- Deferred tools may be absent from the description but still appear in `ALL_TOOLS` and on `tools`.
- Tool availability can change between calls.

This is a major architectural distinction: instead of asking the model to emit N independent tool calls and paying N model-visible roundtrips, Codex lets the model write a small orchestration program that fans out, branches, stores intermediate state, and returns a compact synthesized observation.

### 3.3 Shell/PTY contract

Direct evidence in `/tmp/re-analysis/codex-exec-tool-detail.txt:124-164,227-255`:

- `exec_command` accepts `cmd`, `workdir`, `shell`, `login`, `tty`, `yield_time_ms`, `max_output_tokens`, `sandbox_permissions`, `justification`, and reusable `prefix_rule`.
- Result includes `output`, `exit_code`, `session_id`, `chunk_id`, `original_token_count`, and `wall_time_seconds`.
- `write_stdin` writes to or polls a running unified exec session.
- Output truncation is explicit and measurable through token counts/chunk/session metadata.

### 3.4 Prompt and context assembly

Exact probe evidence:

- First item is `additional_tools` with namespace `functions` containing `exec` and `wait` (`/tmp/re-analysis/codex-prompt-analysis.txt:2-10`).
- Developer message covers personality, communication, channels, parallelization, file editing constraints, autonomy, destructive actions, skills, and plugin management (`/tmp/re-analysis/codex-prompt-analysis.txt:12-68`).
- Skills are injected as a catalog with root aliases (`r0`, `r1`, `r2`) and paths instead of full bodies (`/tmp/re-analysis/codex-context-item2.txt:59-110`).
- Project instructions are injected in a tagged `# AGENTS.md instructions for <cwd>` block (`/tmp/re-analysis/codex-context-item2.txt:233-254`).
- Environment context carries cwd/shell and related metadata (`/tmp/re-analysis/codex-context-item2.txt:255-262`).
- Deferred namespaces are explicitly listed, including `multi_agent_v1` and MCP/app namespaces (`/tmp/re-analysis/codex-context-item2.txt:203-232`).

### 3.5 Protocol and operational surface

- JSONL event output: `--json` (`/tmp/re-analysis/help/codex-exec---help.txt:138-139`).
- Final-output schema: `--output-schema <FILE>` (`/tmp/re-analysis/help/codex-exec---help.txt:128-130`).
- Sandbox modes: `read-only`, `workspace-write`, `danger-full-access` (`/tmp/re-analysis/help/codex-exec---help.txt:78-84`).
- Approval automation: `--approve-for-me` routes approval requests through automatic review using workspace-write sandbox (`/tmp/re-analysis/help/codex-exec---help.txt:83-84`).
- Worktree support: `--worktree` (`/tmp/re-analysis/help/codex-exec---help.txt:97-98`).
- Config layering and profiles: `--profile` layers `$CODEX_HOME/<name>.config.toml` (`/tmp/re-analysis/help/codex-exec---help.txt:75-76`).
- Feature flags expose stability states (`stable`, `experimental`, `under development`, `deprecated`, `removed`) in `/tmp/re-analysis/help/codex-features-list.txt`.

### 3.6 Architectural lessons

1. **A constrained meta-orchestration tool can collapse many roundtrips** without giving the model direct host access.
2. **Output budgets belong in the tool contract**, not only in hidden post-processing.
3. **PTY/session identity and chunk identity should be explicit** in shell results.
4. **Feature flags need lifecycle states** so experimental capabilities do not become invisible permanent complexity.
5. **Generated protocol schemas are a forcing function for interoperable clients.**

---

## 4. Antigravity `agy` deep dive

### 4.1 Installation and readability

- Binary: `/home/ubuntu/.local/bin/agy`, stripped Go ELF aarch64.
- Strongest evidence is embedded protobuf symbol names plus runtime help.
- Runtime support/configuration trees: `~/.antigravity/`, `~/.config/antigravity/`, `~/.gemini/antigravity-cli/`.

### 4.2 CLI/runtime surface

Direct help evidence (`/tmp/re-analysis/help/agy.txt`):

- Reasoning effort: `--effort none\|low\|medium\|high\|xhigh\|max`.
- Modes: `--mode accept-edits\|auto\|plan`.
- Sandboxing: `--sandbox`.
- Non-interactive output: `--print`, `--output-format text|json|stream-json`.
- Streaming input: `--input-format text|stream-json`; stream-json reads one NDJSON message per line and requires stream-json output.
- Structured output: `--json-schema` string or file.
- Web UI hub: `--hub`, `--hub-port`.
- Subcommands: `acp`, `agent(s)`, `agentview`, `conversations`, `mcp`, `plugin(s)`, `server`, `remote-control`, `models`, `usage`.

### 4.3 Tool and protocol evidence from protobuf symbols

Direct symbol evidence in `/tmp/re-analysis/agy-proto-symbols.txt`:

| Area | Evidence |
|---|---|
| Typed content | `Content` has text/image/audio/document/video/thought/tool-call/tool-result getters; lines around 75-130 in extracted output. |
| Agent tools | `AgentToolCallStep`/`AgentToolResultStep` include `InvokeSubagent`, `ManageSubagents`, `DefineSubagent`, `SendMessage`; lines 638-651. |
| Invoke subagent | fields include `typeName`, `role`, `prompt`; result returns subagent interaction ids/types/roles; lines 653-709. |
| Define subagent | fields `name`, `description`, `systemPrompt`; lines 692-699 and cortex `DefineSubagent` lines 1750-1757. |
| Send message | fields `recipient`/`recipientName`/`message`; lines 665-674 and 1712-1719. |
| Manage subagents | enum action + interaction/conversation ids; lines 624-640,675-685,1720-1726. |
| Tool search | dynamic tool descriptors include `name`, `description`, `parameters`, `execution`; lines 816-871 and step symbols 1120/1151/1210-1218. |
| File system | `ListDirectory` step fields and entry metadata; lines 1370-1554. `ReadFile` fields include path/start/end/line-range bytes; lines 1645-1655. |
| Edit file | edit call/result steps and diff-line action; lines 1408-1560. |
| Shell | cortex `RunCommand` exposes exit code, timeout, sandbox details, trust, shell, command line, cwd; lines 1728-1741. |
| Tasks | `ManageTaskTool` and `ManageTaskCallStep` actions/status; lines 856-942 and 1045-1161. |
| MCP | MCP tool call/result content includes server name, tool name, arguments, structured/string/content-list results; lines 343-359. Server transport/auth typing lines 821-884. |
| Native model tools | code execution, URL context, file search and Google search types are first-class protocol content; lines 67-76,284-342,493-504,520-523,894-900. |

### 4.4 ACP and process isolation

Direct help evidence (`/tmp/re-analysis/help/agy-acp---help.txt`):

- ACP is a stdio JSON-RPC server by default.
- `--process-per-session` serves each session from an isolated worker process.
- `--worker` is an internal single-session worker entrypoint.
- `--ide-mcp-port` can expose host IDE tools through MCP.
- `--dangerously-skip-permissions` and `--sandbox` carry into ACP sessions.

### 4.5 Architectural lessons

1. **Runtime-defined subagents are a distinct capability** from statically installed agent files.
2. **Subagent management belongs in the protocol**: invoke, message, list/manage/cancel, and status are separate operations.
3. **Typed interaction steps preserve causality** — calls, results, diffs, thoughts, tasks, and subagent state transitions are structured protocol data.
4. **Process-per-session isolation is a useful blast-radius boundary** for IDE/ACP hosts, though it may be too heavyweight for a multi-tenant web service.
5. **Structured final output is a first-class CLI/machine-integration feature.**

---

## 5. Devin CLI deep dive

### 5.1 Installation and readability

- Binary: `/home/ubuntu/.local/share/devin/cli/_versions/3000.17.27/bin/devin`, stripped static Rust ELF.
- Readable installed docs: `/home/ubuntu/.local/share/devin/cli/_versions/3000.17.27/share/devin/docs/*.mdx`.
- Prior binary-mined repository analyses: `docs/DEVIN-CLI-REA-ANALYSIS.md` and `docs/DEVIN-CLI-REA-ANALYSIS-V2.md`.

### 5.2 Subagent architecture

Direct installed-doc evidence (`Devin installed docs/subagents.mdx`):

| Capability | Direct behavior |
|---|---|
| Context model | Subagent has its own conversation chain; it does not inherit parent conversation history (`Devin installed docs/subagents.mdx:10`). |
| Foreground | Parent waits; user can approve/deny tools (`Devin installed docs/subagents.mdx:23-25`). |
| Background | Parent continues; completion notification; unapproved tools automatically denied (`Devin installed docs/subagents.mdx:27-29`). |
| `subagent_explore` | Read-only codebase tools + web search; no edits/arbitrary URL fetches; uses default subagent model (`Devin installed docs/subagents.mdx:124-129`). |
| `subagent_general` | Full tool access in foreground or pre-approved-only in background; inherits parent model (`Devin installed docs/subagents.mdx:124-129`). |
| Custom profiles | Markdown-defined agents can pin system prompt, tools, model, permissions, and `max-nesting` (`Devin installed docs/subagents.mdx:227-243` and following). |
| Permissions | Foreground prompts user; background inherits only pre-approved permissions and cannot ask (`Devin installed docs/subagents.mdx:139-148`). |
| Resume | Cancelled/failed/completed subagents can resume in foreground with a new prompt (`Devin installed docs/subagents.mdx:194-203`). |
| Interruption | Interrupting parent parks running subagents with state intact (`Devin installed docs/subagents.mdx:179-182`). |
| Nesting | Disabled by default; custom profiles can opt into bounded nesting via `max-nesting` (`Devin installed docs/subagents.mdx:206-224`). |
| Enterprise control | Admin can select router, pin a model, or disable subagents entirely (`Devin installed docs/subagents.mdx:85-99`). |

### 5.3 Lead↔sidekick doctrine

Binary-mined verbatim evidence summarized in `docs/DEVIN-CLI-REA-ANALYSIS-V2.md:182-230`:

- Lead owns user-facing actions, planning, judgment, correctness-critical work, and final diff review.
- Hands-on implementation, verification, and environment repair are delegated by default.
- Derived results are passed as frozen data so the sidekick does not recompute them.
- Blocking dispatch is the default; asynchronous dispatch only when real parallel work exists.
- Sidekick runtime state persists between handoffs; briefs should account for existing servers/processes.
- The sidekick never sees the user; the lead relays necessary context.
- Reporting contract is standalone: done/evidence/deviations/pending with paths and commands.

### 5.4 Compaction and context control

Direct evidence summarized in `docs/DEVIN-CLI-REA-ANALYSIS-V2.md:32-161,265-272`:

- Three thresholds: spawn → apply → hard. A background summarizer starts before the hard limit; completed summaries apply at boundaries; hard cap waits or falls back.
- Summaries preserve breadcrumbs, user messages verbatim, todo state, edited files, handoff history, and a history-file path.
- `<context_usage>` is injected per turn and tells the model not to mention it.
- `extend_context` is lead-only, reasoned, and bounded by a ceiling.
- Context telemetry tracks token/byte growth by source.

### 5.5 Sandbox and enterprise policy

Direct installed-doc evidence (`Devin installed docs/sandbox.mdx:7-24,32-47,69-99,101-157`):

- Writable paths derive from granted `Write(...)` scopes plus workspace; all else read-only.
- `Read(...)` deny rules hide sensitive paths for the whole session.
- Mid-session write grants dynamically expand the sandbox.
- Sandbox initialization failure refuses startup — fail closed.
- Linux requires `bubblewrap` and `socat`.
- Domain filtering supports exact, subdomain, and apex+subdomain patterns; deny rules beat allow rules.
- `network_mode` can be `full` or `limited` (GET/HEAD/OPTIONS only).
- Command exclusions use `Exec(...)` rules; most specific rule wins within a source, and across user/team sources `deny > ask > allow`.
- Enterprise allowlists replace user allowlists; enterprise denylists merge additively with user denylists.

### 5.6 Architectural lessons

1. **Permission scopes and sandbox scopes should be the same security lattice.** Approval is not just UI consent; it changes OS-level isolation.
2. **Background subagents must fail closed when they cannot ask.**
3. **Async compaction is a scheduler problem, not merely a summarizer prompt.**
4. **Model-cost routing is part of orchestration**, not just provider configuration.
5. **Enterprise policy must compose monotonically toward more restriction.**

---

## 6. Cross-agent architectural invariants

Across all four agents, the strongest recurring design invariants are:

1. **Typed tool contracts with explicit safety metadata.** Tools are not bare functions; they carry risk, approval, parallelism, schema, timeout, and output-budget semantics.
2. **Dedicated tools over shell for file operations.** Shell remains necessary but is treated as a high-risk execution primitive.
3. **Prompt assembly is cache-aware and layered.** Stable identity/doctrine first; volatile repo/user/task context later.
4. **Context compression is systemic.** It includes scheduling, structured summaries, preservation of user intent/todos/files, and continuation guarantees.
5. **Subagents are separate context windows with explicit inheritance rules.** They are not just asynchronous function calls.
6. **Approval, sandboxing, and worktree isolation are complementary.** No single layer is sufficient.
7. **Machine interfaces matter.** JSONL/NDJSON, JSON-RPC, ACP, output schemas, and generated protocol types make agents embeddable.
8. **Extensibility is layered.** Skills, rules, hooks, plugins, MCP servers, and agent definitions have precedence and trust boundaries.
9. **Observability is protocol-level.** Tool calls, phase transitions, compaction, cache invalidation, model fallback, and cost are events, not only logs.
10. **Interruption is a first-class state transition.** Steering, parking, resuming, and cancelling must preserve useful work.

---

## 7. Patterns worth porting or strengthening in OpenWebUiCode

Ranked by architectural leverage, independent of implementation effort:

| Rank | Pattern | Source agents | Why it matters |
|---:|---|---|---|
| 1 | Unified tool-result envelope with explicit truncation, output budget, session/chunk ids, refusal metadata, and recovery handles | Codex, Claude, `agy` | Prevents silent context loss and makes tool behavior observable/replayable. |
| 2 | Deferred-tool blind-call reissue: load schema on demand and tell the model to re-issue, rather than wasting a roundtrip on a didactic error | Devin, Codex | Directly reduces latency/cost and makes large tool catalogs practical. |
| 3 | Constrained meta-orchestration tool for multi-step tool composition | Codex | Collapses fan-out/filter/reduce sequences into one controlled execution boundary. |
| 4 | Async compaction quality preservation (already substantially present in OpenWebUiCode) plus continued hardening | Devin, Claude | Long-running coding sessions depend on invisible continuity. |
| 5 | First-class structured final output schema for runs/machine clients | Codex, `agy` | Required for reliable orchestration, ACP clients, and machine-to-machine use. |
| 6 | Runtime subagent definition + explicit subagent lifecycle management | `agy`, Claude, Devin | Enables adaptive specialization and controlled parallel teams. |
| 7 | Enterprise-grade sandbox composition: fail-closed modes, command-level exclusions, domain denies, admin precedence | Devin | Converts approvals into OS-enforced containment. |
| 8 | MCP advanced capabilities: elicitation, sampling/roots where appropriate, list-change invalidation, resource templates | Codex, Claude, `agy` | Prevents MCP from being a tools-only subset of the protocol. |
| 9 | Explicit prompt-cache observability and centrally budgeted contributor allocation | Claude, Devin | Controls cost/latency as the prompt grows. |
| 10 | Event monitors/watchers as model-visible tools | Claude | Avoids polling loops and enables reactive long-running workflows. |

---

## 8. Patterns not recommended for blind copying

| Pattern | Reason for caution |
|---|---|
| Vendor-specific personality/style blocks | High prompt cost, low architectural value, and potentially incompatible with OpenWebUiCode's neutral product identity. |
| Cloud/remote-agent control planes | OpenWebUiCode is self-hosted/multi-user; remote control requires a different tenancy and consent model. |
| Process-per-session for every web chat | Strong isolation but operationally expensive for a multi-user Blazor/ASP.NET service; use only for high-risk external agent execution. |
| Unbounded feature-flag surface | Codex's flags are powerful but create combinatorial behavior. OpenWebUiCode should centralize stability metadata rather than copy the sprawl. |
| Hidden sandbox fallback to unsandboxed execution | Devin explicitly rejects this in required mode. OpenWebUiCode currently degrades for availability in some paths; policy should make the tradeoff explicit. |
| Large verbatim proprietary prompt text | Extract design principles, not vendor prompt identity. |

---

## 9. Conclusion

The four agents converge on a common architecture: a typed, policy-mediated tool runtime; cache-aware modular prompt assembly; a durable streaming state machine; provider-independent model routing; and explicit multi-agent context isolation. They differ mainly in where they invest:

- **Claude Code:** polished tool contracts, workflows, prompt doctrine, background agents.
- **Codex CLI:** meta-orchestration, PTY/session output accounting, generated machine protocols, feature lifecycle management.
- **Antigravity `agy`:** typed interaction protocols, runtime-defined subagents, structured streaming/final output, ACP worker isolation.
- **Devin CLI:** enterprise sandboxing, subagent profile/model governance, lead↔sidekick doctrine, sophisticated asynchronous compaction.

OpenWebUiCode already implements a substantial portion of this landscape. The correct next step is therefore not wholesale imitation, but targeted convergence around the remaining high-leverage gaps documented in `02-gap-analysis-openwebuicode.md` and specified in `specs/spec-01` through `specs/spec-05`.

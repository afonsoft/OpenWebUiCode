# Gap Analysis — OpenWebUiCode vs. Four Reference Coding Agents

**Analysis date:** 2026-12-21
**Repository:** `afonsoft/OpenWebUiCode`
**Branch:** `feature/devin-20261221-agent-sdd-blueprint`
**Status:** Evidence report for SDD blueprint — Draft recommendations, no implementation approved by this document

## Method

This analysis compares the reverse-engineered reference-agent patterns in `01-agent-teardown-matrix.md` with the current OpenWebUiCode implementation. Every gap cites:

1. **AS-IS evidence** — current repository file/line evidence.
2. **Reference pattern** — evidence from Claude Code, Codex CLI, Antigravity `agy`, or Devin CLI.
3. **Delta** — the missing or weaker behavior.
4. **Impact** (`High/Med/Low`) and **Effort** (`S/M/L`).

Important: OpenWebUiCode is already much closer to the reference agents than a greenfield system. This document deliberately avoids re-proposing capabilities that are already implemented.

Evidence shorthands (same as `01-agent-teardown-matrix.md`): `Claude sdk-tools` = `/home/ubuntu/.nvm/versions/node/v24.22.1/lib/node_modules/@anthropic-ai/claude-code/sdk-tools.d.ts`; `Devin installed docs` = `/home/ubuntu/.local/share/devin/cli/_versions/3000.17.27/share/devin/docs`.

---

## 1. Source inventory

| Source | State | Use in this audit |
|---|---|---|
| `src/OpenWebUI.Infrastructure/ChatTools/` | present | Tool contracts, registry, permissions, shell, subagents, workflows, browser, LSP, MCP-facing execution. |
| `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` | present | Canonical agent loop, streaming, compaction integration, fusion/chain/adaptive routing, steering, tool gating. |
| `src/OpenWebUI.Api/Completions/` | present | Prompt contributors, cache-tier split, media/context injection. |
| `src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs` | present | 3-tier async compaction, context usage, structured summary, per-model thresholds, skill rehydration. |
| `src/OpenWebUI.Infrastructure/Sandbox/` | present | bwrap sandbox, network proxy, scope grants, exclusions. |
| `src/OpenWebUI.Infrastructure/Services/McpClientService.cs` | present | MCP client tools/resources/prompts. |
| `src/OpenWebUI.Acp/` | present | ACP v1 stdio adapter. |
| `docs/en/AGENT-FEATURES.md` | present | Product-level feature inventory. |
| `docs/specs/` | present | Implemented SPEC history; used for deduplication. |
| `docs/CLAUDE-CODE-REA-ANALYSIS.md` | present | Prior Claude reverse-engineering evidence. |
| `docs/DEVIN-CLI-REA-ANALYSIS*.md` | present | Prior Devin reverse-engineering evidence. |
| `/tmp/re-analysis/` | present on VPS during analysis; ephemeral, not committed | Fresh evidence captures for the four reference agents. |

---

## 2. Current capability baseline — do not re-propose

| Capability | Current state | Evidence |
|---|---|---|
| Typed builtin tool interface | Exists: `IBuiltinChatTool` has name/description/JSON schema/tier/parallel flag/execution contract; explicit approval contract exists separately. | `src/OpenWebUI.Infrastructure/ChatTools/IBuiltinChatTool.cs:13-111` |
| Approval tiers and policy | Exists: Read/Write/Exec tiers; MCP defaults Write; python/code defaults Exec; overrides allow/deny/prompt. | `src/OpenWebUI.Infrastructure/ChatTools/ToolApprovalPolicy.cs:1-80` |
| Mode-aware permission ruleset | Exists: chat/plan/build modes, plan write restrictions, `plan_exit` gate. | `src/OpenWebUI.Infrastructure/ChatTools/PermissionRuleset.cs:35-110,290-310` |
| Granular user permission rules | Exists: ordered user rules, actions/resources, durable saved approvals. | `src/OpenWebUI.Infrastructure/Services/PermissionRuleEvaluator.cs:1-151` |
| Parallel tool execution | Exists: registry `MaxParallel`, `SafeInParallel`, contiguous `delegate_task` fan-out. | `src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolRegistry.cs:59-61`; `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs:69-78` |
| Large builtin toolset | Exists: file, patch, shell, browser, LSP, debug, checkpoint, repo map/wiki, GitHub, delivery, workflows, batch, teams, memory, skills, context, wait/jobs, external agents. | `src/OpenWebUI.Infrastructure/ChatTools/Tools/` inventory |
| Deferred tool catalog | Exists: `tool_search` and deferred-only tracking. | `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs:1402-1505`; `src/OpenWebUI.Infrastructure/ChatTools/Tools/ToolSearchBuiltinTool.cs` |
| Subagents | Exists: `delegate_task` with fresh/fork/fork-background, worktree isolation, persistent sidekicks, team membership, resume, structured child output, max depth. | `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs:78-167,358-471` |
| Declarative agents | Exists: `*.agent.md` catalog with model/tools/spawns/max depth/skills and layered precedence. | `src/OpenWebUI.Infrastructure/Services/AgentDefinitionService.cs:1-180` |
| Lead↔sidekick doctrine | Exists in prompt contributors and fusion prompt: delegation, frozen inputs, exact commands, report contract, lead retention. | `src/OpenWebUI.Api/Completions/Contributors/SystemPromptContributors.cs:652-720`; `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs:1140-1175` |
| Team coordination | Exists: durable team task list, member inbox, roster/status. | `src/OpenWebUI.Infrastructure/ChatTools/Tools/TeamBuiltinTools.cs:1-220` |
| Workflows | Exists: declarative `run_workflow`, named workflows, nested `sub` workflows, gates, parallel workers, batch-guided human gate. | `src/OpenWebUI.Api/DevPipeline/RunWorkflowBuiltinTool.cs`; `src/OpenWebUI.Api/DevPipeline/DevPipelineService.cs` |
| 3-tier async compaction | Exists: spawn in background, apply at boundary, hard wait, attachment trigger, transcript diet, per-model thresholds. | `src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs:649-723,850-883,1265-1405,1734-1778` |
| Rich compaction summary | Exists: state, breadcrumbs, errors, next-step quote, verbatim user records, todo JSON, skill rehydration. | `src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs:18-42,371-384,554-647` |
| `<context_usage>` injection | Exists. | `src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs:1282-1315`; wired in `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs:1723-1728` |
| `extend_context` | Exists as bounded tool/budget and overflow escape. | `src/OpenWebUI.Infrastructure/ChatTools/Tools/AgentLoopTools.cs:78-130`; `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs:1841-1885` |
| User edit injection | Exists as `<user_edits>` workspace edit notes. | `src/OpenWebUI.Api/Completions/ChatPipeline.cs:910-915,1595`; `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs:1449` |
| Mode transitions | Exists. | `src/OpenWebUI.Infrastructure/Services/ChatModeTransitions.cs`; `src/OpenWebUI.Infrastructure/ChatTools/Tools/ModeSwitchBuiltinTool.cs` |
| Fusion/chain/adaptive routing | Exists. | `src/OpenWebUI.Application/Contracts/FusionModelRef.cs`; `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs:184-244` |
| Prompt-cache tier split | Exists: contributors have static/dynamic tier and ordered composition. | `src/OpenWebUI.Api/Completions/ChatPipeline.cs:207-245`; `src/OpenWebUI.Infrastructure/SystemPrompt/ISystemPromptContributor.cs` |
| Hierarchical/path-scoped instructions | Exists. | `src/OpenWebUI.Infrastructure/Services/HierarchicalContextService.cs` |
| Sandbox | Exists: bwrap, write/read scopes, network proxy, domain grants, tool exclusions. | `src/OpenWebUI.Infrastructure/Sandbox/SandboxScope.cs`; `SandboxExec.cs`; `BwrapBuilder.cs` |
| ACP v1 | Exists and explicitly marked done: sessions, permissions, cancellation, SSE translation, polling fallback. | `docs/specs/SPEC-20261220-acp-v1-completion.md`; `src/OpenWebUI.Acp/` |
| MCP basic tools/resources/prompts | Exists. | `src/OpenWebUI.Infrastructure/Services/McpClientService.cs:1-180` |

---

## 3. Confirmed gaps — ranked

| Rank | Gap key | Gap | Impact | Effort | Target spec |
|---:|---|---|---|---|---|
| 1 | `GAP-TOOL-RESULT-ENVELOPE` | No unified tool-result envelope with output budget/truncation provenance, recovery handles, invocation ids, and normalized structured metadata | High | M | `spec-01` |
| 2 | `GAP-TOOL-BLIND-REISSUE` | Deferred-tool blind calls are rejected with a didactic error instead of loading the schema and asking the model to re-issue | High | S | `spec-01` / `spec-03` |
| 3 | `GAP-SANDBOX-POLICY-HARDENING` | Sandbox is useful but not composable/fail-closed at enterprise grade: degraded unsandboxed fallback, tool-level exclusions only, no denied-domain list or command-pattern exclusion lattice | High | M | `spec-01` |
| 4 | `GAP-PROMPT-BUDGETER` | Prompt contributors are modular and cache-tiered, but there is no central token/character budgeter, priority eviction, or cache-effectiveness telemetry | High | M | `spec-02` |
| 5 | `GAP-STRUCTURED-FINAL-OUTPUT` | Structured output exists for subagent harvest, not as a first-class run/final-response contract for machine clients | High | M | `spec-03` / `spec-04` |
| 6 | `GAP-OUTPUT-TRUNCATION-CONTINUATION` | No controlled continuation when the provider stops at max output before completing the turn/tool call | Med | S | `spec-03` |
| 7 | `GAP-OMNIROUTE-CACHE-CAPABILITY` | Prompt-cache behavior depends on a URL substring heuristic for OmniRoute rather than explicit connection capability metadata | Med | S | `spec-04` |
| 8 | `GAP-MCP-ADVANCED-CAPABILITIES` | MCP support covers tools/resources/prompts but not advanced protocol behavior such as elicitation, resource templates, list-change invalidation, and client capability negotiation hardening | Med | M | `spec-04` |
| 9 | `GAP-SUBAGENT-RUNTIME-LIFECYCLE` | Subagents are powerful, but runtime-defined agents and explicit model-visible lifecycle management (list/cancel/resume/message) are incomplete compared with `agy`/Claude/Devin | Med | M | `spec-03` |
| 10 | `GAP-META-ORCHESTRATION` | No constrained ad-hoc tool-composition meta-tool comparable to Codex `exec`; current workflows are declarative/preplanned rather than model-authored ephemeral programs | Med | L | `spec-01` / `spec-03` |
| 11 | `GAP-EVENT-MONITOR` | No model-visible event monitor primitive that emits shell/WebSocket events; current `wait`/jobs/reminders are poll/schedule oriented | Med | M | `spec-03` |
| 12 | `GAP-DELEGATE-MODEL-EFFORT` | `delegate_task` can select declarative agents but has no direct per-dispatch `model`/`effort` override like Claude/Devin profiles | Low | S | `spec-03` |

---

## 4. Detailed gap records

### GAP-TOOL-RESULT-ENVELOPE — Unified tool result and output accounting

**Impact: High · Effort: M · Target: `spec-01-unified-tool-runtime.md`**

**AS-IS evidence:**

- `BuiltinToolResult` carries `Text`, optional structured `Result`, `Refused`, and `RefuseReason` only (`src/OpenWebUI.Infrastructure/ChatTools/IBuiltinChatTool.cs:13-23`).
- Output caps are inconsistent: external/MCP/python paths use 4,000 chars (`src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs:33-34`, `McpClientService.cs:43,58`, `PythonToolExecutor.cs:22-23`); process execution defaults to 16,000 (`ChatProcessRunner.cs:23-35`); fetch uses 8,000 (`FetchUrlBuiltinTool.cs:20`).
- Some process outcomes expose truncation, but there is no common envelope carrying original size, retained size, truncation strategy, invocation id, session/chunk id, or a recovery handle.

**Reference pattern:**

- Codex shell results include `output`, `exit_code`, `session_id`, `chunk_id`, `original_token_count`, and `wall_time_seconds` (`/tmp/re-analysis/codex-exec-tool-detail.txt:150-163,241-254`).
- `exec` has direct token budgets (`max_output_tokens`) and yield semantics (`/tmp/re-analysis/codex-exec-tool-detail.txt:12-14`).

**Delta:** OpenWebUiCode truncates heterogeneously and often loses machine-readable provenance needed for continuation, auditing, and context budgeting.

**Recommendation:** define a normalized `AgentToolResult` envelope while preserving the existing text channel for model compatibility.

---

### GAP-TOOL-BLIND-REISSUE — Deferred tool schema reissue

**Impact: High · Effort: S · Target: `spec-01` + loop integration in `spec-03`**

**AS-IS evidence:**

- Direct calls to deferred-only tools return: “tool is not loaded — call builtin_tool_search … before using” (`src/OpenWebUI.Api/Runs/ChatRunExecutor.cs:3178-3187`).
- This costs at least one extra model roundtrip and depends on the model correctly recovering.

**Reference pattern:**

- Devin CLI loads the schema on demand and returns a protocol message equivalent to: schema is now loaded — re-issue the call (`docs/DEVIN-CLI-REA-ANALYSIS-V2.md:161-180`).
- Devin also distinguishes validated blind calls from rejected unsearched calls.

**Delta:** OpenWebUiCode has the deferred catalog but not the low-friction reissue protocol.

**Recommendation:** when a blind call is well-formed, load the tool schema, optionally validate arguments, and return a deterministic `retry_tool_call` observation rather than a terminal error.

---

### GAP-SANDBOX-POLICY-HARDENING — Enterprise-grade sandbox composition

**Impact: High · Effort: M · Target: `spec-01`**

**AS-IS evidence:**

- `SandboxedProcessRunner` reports `Mode: degraded` when bwrap is absent and execution continues without confinement (`src/OpenWebUI.Infrastructure/Sandbox/SandboxedProcessRunner.cs:8-44`).
- `shell_exec` similarly falls back with `[sandbox] bwrap indisponível — execução sem confinamento` (`src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs:342-367`).
- Exclusions are tool-level (`Sandbox:ExcludedTools`) rather than command-pattern-level (`src/OpenWebUI.Infrastructure/Sandbox/SandboxExec.cs:32-58`).
- `SandboxScope` supports allowed domains and session domain grants but no explicit denied-domain collection or network mode (`src/OpenWebUI.Infrastructure/Sandbox/SandboxScope.cs:8-88`).

**Reference pattern:**

- Devin sandbox fails closed when required isolation cannot initialize; writable paths derive from scopes; read denies remain hidden; command exclusions use `Exec(...)` patterns with most-specific-wins and `deny > ask > allow`; enterprise allowlists replace user allowlists while denylists merge (`Devin installed docs/sandbox.mdx:7-24,69-99,118-157`).

**Delta:** OpenWebUiCode implements useful sandbox machinery but not the policy composition and enforcement modes needed for high-assurance multi-user operation.

**Recommendation:** add enforcement modes (`disabled`, `optional-degraded`, `required`, `strict`), denied domains, network modes, command-pattern exclusions, and admin/user precedence rules.

---

### GAP-PROMPT-BUDGETER — Central prompt budget and cache observability

**Impact: High · Effort: M · Target: `spec-02-prompt-and-context-engine.md`**

**AS-IS evidence:**

- Contributors are ordered and split into static/dynamic cache tiers (`src/OpenWebUI.Api/Completions/ChatPipeline.cs:207-245`).
- Individual contributors use ad-hoc caps such as skill catalog 2,000 chars, knowledge notes 4,000, instincts 1,200, hierarchical injection 8 KiB (`src/OpenWebUI.Api/Completions/Contributors/SkillCatalogContributor.cs:24-59`; `KnowledgeNotesContributor.cs:26-60`; `InstinctContributor.cs:24-64`; `HierarchicalContextService.cs:18-24`).
- There is no central allocation policy deciding which sections survive when the combined prompt exceeds a budget, nor telemetry tying section hashes/sizes to cache hits/misses.

**Reference pattern:**

- Claude uses explicit static/dynamic cache breakpoints and telemetry for prompt/tool/model changes (`docs/CLAUDE-CODE-REA-ANALYSIS.md:9-39`).
- Devin tracks context bytes/tokens by source and exposes budget state (`docs/DEVIN-CLI-REA-ANALYSIS-V2.md:265-272`).

**Delta:** the composition mechanism exists, but allocation and observability are decentralized.

**Recommendation:** introduce a `PromptBudgeter` with per-contributor priority, minimum guaranteed allocation, eviction/truncation policy, stable ordering, and per-section hash/size/cache telemetry.

---

### GAP-STRUCTURED-FINAL-OUTPUT — Run-level structured output contract

**Impact: High · Effort: M · Target: `spec-03` + `spec-04`**

**AS-IS evidence:**

- `delegate_task` supports `output_schema` and `schema_mode` for child final answers (`src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs:99-106`).
- Validation exists in `src/OpenWebUI.Infrastructure/ChatTools/StructuredOutput.cs`.
- No equivalent first-class `outputSchema`/`responseFormat` contract exists for top-level runs or machine-facing final responses; grep hits are confined to subagents/review parsing and unrelated image generation.

**Reference pattern:**

- Codex supports `--output-schema <FILE>` for final responses (`/tmp/re-analysis/help/codex-exec---help.txt:128-130`).
- `agy` supports `--json-schema` for structured output, including stream-json final results (`/tmp/re-analysis/help/agy.txt`).

**Delta:** OpenWebUiCode can validate delegated structured output but cannot offer the same contract to API/ACP/CLI-style machine consumers of a top-level run.

**Recommendation:** add run-level output schema metadata, validation/corrective retry policy, structured result persistence, and machine API exposure.

---

### GAP-OUTPUT-TRUNCATION-CONTINUATION — Continue after max-output truncation

**Impact: Med · Effort: S · Target: `spec-03`**

**AS-IS evidence:**

- No implementation references to continuation after output truncation were found in `src/OpenWebUI.Api` or `src/OpenWebUI.Infrastructure` beyond ordinary shell output truncation.
- The loop has continuation machinery for executable goals (`src/OpenWebUI.Api/Runs/ChatRunExecutor.cs:504-611`) but not provider max-output recovery.

**Reference pattern:**

- Devin CLI has `DEVIN_CONTINUE_ON_OUTPUT_TRUNCATION`, continuing the turn up to two times when max output is hit before a tool call (`docs/DEVIN-CLI-REA-ANALYSIS-V2.md:249-264`).

**Delta:** a provider `length`/max-output stop can prematurely end a turn even when the model was about to call a tool or complete required work.

**Recommendation:** add bounded continuation for provider length stops with a retry cap, event telemetry, and loop-detector integration.

---

### GAP-OMNIROUTE-CACHE-CAPABILITY — Explicit cache capability instead of URL heuristic

**Impact: Med · Effort: S · Target: `spec-04`**

**AS-IS evidence:**

- OmniRoute detection is a substring test on the base URL (`src/OpenWebUI.Infrastructure/Services/ProviderService.cs:5271`).
- That heuristic disables local prompt-cache injection because OmniRoute manages its own cache (`ProviderService.cs:2873-3012`; `ModelVariantService.cs:63-68`).

**Reference pattern:**

- Reference agents make cache behavior part of provider/session capability and prompt assembly rather than inferring vendor identity from hostnames.

**Delta:** URL naming is fragile, non-explicit, hard to audit, and can misclassify proxies, mirrors, or renamed gateways.

**Recommendation:** add explicit connection/model capability metadata: `promptCacheMode = client-controlled | provider-managed | disabled | unknown`, with admin override and provider-reported detection.

---

### GAP-MCP-ADVANCED-CAPABILITIES — Beyond tools/resources/prompts

**Impact: Med · Effort: M · Target: `spec-04`**

**AS-IS evidence:**

- MCP client connects stdio/streamable HTTP, lists/calls tools, reads resources, lists/resolves prompts, caches discovery for 60 seconds (`src/OpenWebUI.Infrastructure/Services/McpClientService.cs:1-180`).
- No implementation evidence found for MCP elicitation, resource templates, list-change notifications/invalidation, roots, or sampling.

**Reference pattern:**

- Codex generated schemas include MCP elicitation request/response types (`/tmp/re-analysis/codex-schema/McpServerElicitationRequestParams.json`).
- Codex prompt probe exposes MCP resource/template listing and deferred MCP namespaces.
- `agy` protobuf symbols include typed MCP server transport/auth and structured MCP results.

**Delta:** OpenWebUiCode implements a useful MCP subset but not the dynamic/interoperable portions increasingly used by modern MCP servers.

**Recommendation:** implement capability negotiation, resource templates, list-change invalidation, elicitation bridging to `ask_user`/approval UX, and explicit decisions on roots/sampling.

---

### GAP-SUBAGENT-RUNTIME-LIFECYCLE — Runtime-defined agents and management tools

**Impact: Med · Effort: M · Target: `spec-03`**

**AS-IS evidence:**

- Declarative file-backed agents exist with model/tools/spawns/max depth (`src/OpenWebUI.Infrastructure/Services/AgentDefinitionService.cs:1-180`).
- `delegate_task` supports persistent sidekicks, resume chat, teams, and fork modes (`DelegateTaskBuiltinTool.cs:78-167`).
- Team messaging/status exists (`TeamBuiltinTools.cs`).
- No direct `define_subagent` or `manage_subagents` builtin exists; grep for `manage_subagents`, `send_message`, `resume_subagent` returns no tool implementation.

**Reference pattern:**

- `agy` protobuf evidence includes `DefineSubagent`, `InvokeSubagent`, `SendMessage`, and `ManageSubagents` with interaction ids (`/tmp/re-analysis/agy-proto-symbols.txt` lines 624-712).
- Claude agents are addressable by `name` and background-by-default (`Claude sdk-tools:807-813`).
- Devin supports cancel/resume/park semantics (`Devin installed docs/subagents.mdx:179-224`).

**Delta:** OpenWebUiCode has strong delegation but not a uniform model-visible lifecycle control plane.

**Recommendation:** add a conservative `subagent_manage` tool (`list/status/cancel/resume/message`) and optional runtime agent definitions scoped to the parent run, with depth/cost caps.

---

### GAP-META-ORCHESTRATION — Constrained ad-hoc tool composition

**Impact: Med · Effort: L · Target: later phase in `spec-01`/`spec-03`**

**AS-IS evidence:**

- OpenWebUiCode has declarative workflows (`run_workflow`), batch fan-out, shell execution, persistent eval kernel, and parallel tool calls.
- There is no equivalent of a model-authored ephemeral program that can call multiple approved tools inside one isolated execution context and return a compact synthesized result.

**Reference pattern:**

- Codex `exec` evaluates JavaScript in a fresh V8 isolate without filesystem/network/Node access, exposes approved nested tools, supports store/load/yield/notify, and bounds output (`/tmp/re-analysis/codex-exec-tool-detail.txt:1-34`).

**Delta:** repetitive fan-out/filter/reduce tool sequences still cost multiple model-visible roundtrips unless pre-encoded as workflows.

**Recommendation:** treat this as a later-phase high-risk/high-value capability. Prefer a tightly sandboxed .NET-hosted JavaScript engine or a supervised Python kernel extension with explicit tool mediation, no direct host access, per-call quotas, and approval inheritance.

---

### GAP-EVENT-MONITOR — Reactive monitors instead of polling

**Impact: Med · Effort: M · Target: `spec-03`**

**AS-IS evidence:**

- OpenWebUiCode has `wait`, background jobs, reminders/routines, and run event streams.
- No model-visible tool exists that creates a scoped monitor whose stdout lines or WebSocket frames become events injected into the run.

**Reference pattern:**

- Claude `MonitorInput` accepts either a shell command whose stdout lines are events or a WebSocket whose text frames are events, with a bounded timeout (`Claude sdk-tools:2944-2964`).

**Delta:** agents must poll job/process state or rely on coarse waits rather than subscribing to event sources.

**Recommendation:** implement `event_monitor` with lifecycle caps, run-scoped cancellation, output truncation, approval tier Exec/Write depending on source, and durable event injection.

---

### GAP-DELEGATE-MODEL-EFFORT — Direct per-dispatch model/effort controls

**Impact: Low · Effort: S · Target: `spec-03`**

**AS-IS evidence:**

- `delegate_task` accepts `agent`, but not direct `model` or `effort` parameters (`DelegateTaskBuiltinTool.cs:90-167`).
- Declarative agent definitions can pin `model` (`AgentDefinitionService.cs`).

**Reference pattern:**

- Claude `AgentInput` accepts optional model and effort overrides (`Claude sdk-tools:799-805`).
- Devin custom subagents can pin model in profile frontmatter (`Devin installed docs/subagents.mdx`).

**Delta:** users/models must create or reuse a declarative agent to control cost/quality per dispatch even for one-off work.

**Recommendation:** add optional `model` and `effort` fields with policy validation and cost warnings; do not allow them to bypass admin model restrictions.

---

## 5. Rejected or already-covered candidates

| Candidate | Verdict | Evidence |
|---|---|---|
| Async 3-tier compaction | Already covered | `ContextCompactionService.cs:649-723,850-883,1265-1405` |
| `<context_usage>` per turn | Already covered | `ContextCompactionService.cs:1282-1315`; `ChatRunExecutor.cs:1723-1728` |
| `extend_context` | Already covered | `AgentLoopTools.cs:78-130`; `ChatRunExecutor.cs:1841-1885` |
| User-message/todo preservation in compaction | Already covered | `ContextCompactionService.cs:554-647` |
| Per-model compaction thresholds | Already covered | `ContextCompactionService.cs:1734-1778` |
| Lead↔sidekick doctrine | Mostly covered | `SystemPromptContributors.cs:652-720`; `ChatRunExecutor.cs:1140-1175` |
| Hierarchical/path-scoped instructions | Already covered | `HierarchicalContextService.cs` |
| ACP v1 transport/permission/cancel baseline | Already covered | `docs/specs/SPEC-20261220-acp-v1-completion.md`; `src/OpenWebUI.Acp/` |
| Basic MCP tools/resources/prompts | Already covered | `McpClientService.cs:1-180` |
| Fusion/chain/adaptive failover | Already covered | `FusionModelRef.cs`; `ChatRunExecutor.cs:184-244` |
| Sandbox existence | Already covered, but policy hardening remains a gap | `src/OpenWebUI.Infrastructure/Sandbox/` |
| Declarative workflows and batch fan-out | Already covered | `src/OpenWebUI.Api/DevPipeline/` |

---

## 6. Priority interpretation

### Immediate high-leverage/low-risk slice

1. `GAP-TOOL-BLIND-REISSUE` — small change, immediate latency/UX benefit.
2. `GAP-OUTPUT-TRUNCATION-CONTINUATION` — bounded loop improvement.
3. `GAP-OMNIROUTE-CACHE-CAPABILITY` — small correctness/operability improvement.
4. `GAP-DELEGATE-MODEL-EFFORT` — small orchestration control improvement.

### Foundational platform slice

1. `GAP-TOOL-RESULT-ENVELOPE` — normalizes evidence, budgets, replay, and auditing.
2. `GAP-PROMPT-BUDGETER` — controls prompt growth and cache efficiency.
3. `GAP-SANDBOX-POLICY-HARDENING` — required before broader autonomous execution.
4. `GAP-STRUCTURED-FINAL-OUTPUT` — unlocks machine consumers and reliable orchestration.

### Strategic/later slice

1. `GAP-MCP-ADVANCED-CAPABILITIES` — protocol depth.
2. `GAP-SUBAGENT-RUNTIME-LIFECYCLE` — richer multi-agent control.
3. `GAP-EVENT-MONITOR` — reactive automation.
4. `GAP-META-ORCHESTRATION` — highest upside but largest safety/design effort.

---

## 7. Top five highest-leverage architectural changes

1. **Unified tool runtime envelope and policy metadata** — make every tool result auditable, budgeted, truncatable, resumable, and replayable.
2. **Central prompt/context budgeter with cache observability** — keep prompt growth controlled as skills, memory, repo context, and tools expand.
3. **Enterprise-grade sandbox/permission composition** — move from useful sandboxing to policy-driven, fail-closed containment.
4. **Run-level structured output and machine contracts** — make OpenWebUiCode runs reliable building blocks for other systems.
5. **Subagent lifecycle/control-plane hardening** — manage dynamic teams as first-class durable actors rather than one-shot child runs.

These five items shape the implementation-oriented specifications in `docs/sdd/specs/`.

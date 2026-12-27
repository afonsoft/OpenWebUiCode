# Comparative analysis of coding agents — OpenWebUiCode vs Claude Code, Devin, OpenCode, Cursor, Antigravity and open-source CLIs

> 🇧🇷 [Versão em português](../pt/ANALISE-AGENTES-CODING-20261128.md)

**Date:** 2026-11-28  
**Author:** Devin  
**Scope:** tools, system prompt/harness, permissions, context, memory, subagents, verification and collaboration UX.  
**Method:** official documentation, open-source repositories (`opencode`, `openai/codex`, `google-gemini/gemini-cli`, `aider`) and public reverse-engineering analyses. For Claude Code/Cursor/Antigravity, which are closed, no interception or protection bypass was performed; reverse-engineering findings are marked as **unofficial** and used only as design direction.

## 0. Executive summary

OpenWebUiCode is already far beyond a simple chat clone: it has 60+ builtins, `chat/plan/build` modes, `bwrap` sandbox, deterministic and LLM risk classifiers, lifecycle hooks, compaction, checkpoints/rewind, durable memory/instincts, skills, MCP, ACP, declarative agents, sync/async/fork/persistent delegation, teams, declarative workflows, semantic search, LSP, interactive browser and GitHub integration.

The biggest gaps are **no longer** "having subagents", "having plan mode", "having MCP" or "having permissions". The remaining gaps are harness-quality gaps:

1. **Automatic repository orientation**: the agent still depends on reactive search (`code_search`, `grep`, LSP) instead of starting with a compact cached map of the relevant architecture/symbols, like Aider's repo map and Cursor's indexes/search.
2. **Browser verification with complete evidence**: the interactive browser navigates/observes/acts/screenshots, but does not produce trace, video, console, network and assertions as a verification artifact in the Antigravity/Devin testing-agent style.
3. **Async collaboration artifacts**: plans, diffs, walkthroughs and evidence are not yet first-class reviewable entities with inline feedback and approval states; Antigravity makes this the center of collaboration.
4. **Prompt adaptation per model/family**: OpenCode and Codex have distinct prompts per family/model; Cursor also adapts prompts per model. OpenWebUiCode has static/dynamic modular composition, but almost no behavioral variant per model.
5. **Harness evals**: Gemini CLI maintains specific evals for tool use, memory, subagents, plan mode, prompt injection, sandbox, parallel tools etc. OpenWebUiCode has many unit/integration tests, but no versioned behavioral eval harness to measure prompt/tool regression.

The proposed SPECs are in `.specs/` as **Draft**:

- `SPEC-20261128-repo-orientation-map.md`
- `SPEC-20261128-browser-verification-artifacts.md`
- `SPEC-20261128-artifact-review-loop.md`
- `SPEC-20261128-model-prompt-variants.md`
- `SPEC-20261128-agent-evals.md`

## 1. Current OpenWebUiCode baseline

Evidence from `main` code:

| Area | Current state |
| --- | --- |
| Tools | 60+ builtins in `src/OpenWebUI.Infrastructure/ChatTools/Tools`: files, shell, jobs, browser, LSP, notebooks, PDF/SQLite/archive, GitHub, memory, skills, specs, workflows, teams, worktrees, image/video, context, checkpoint etc. |
| Modes | `chat`, `plan`, `build` in `PermissionRuleset`; plan allows reading/plan artifacts and denies external ones; execution goes through approval. |
| Permissions | `PermissionRuleEvaluator`, `SavedApprovals`, `CommandRiskClassifier`, `ToolCallRiskClassifier`, `bwrap` sandbox with scopes/domains and `autonomous` mode only inside the sandbox. |
| Hooks | command/prompt lifecycle hooks, list/update/test endpoints, compaction hook, format hook. |
| System prompt | `ChatPipeline.DefaultSystemPrompt` composes identity/tracking/autonomy/untrusted input; static/dynamic contributors separate cache; project instructions, memories, skills, repo binding, mode, deferred tool index enter through contributors. |
| Memory | `memory_save/search/learn/reflect`, global/repo memsync, post-run instinct extraction. |
| Subagents | `delegate_task` with child chat, wait/background, fork/fork-background, persistent sidekick, remote repo/branch, persona, declarative agent, merge and external CLIs. |
| Teams/orchestration | `team_task/message/status`, `dev_pipeline`, `run_workflow` with `llm/parallel/tool/validate/commit/gate/sub` steps, worktrees and human gates. |
| Context | compaction, `history://` eviction, context snapshot/recovery/usage/compact, deferred tool index, static/dynamic prompt cache tier. |
| Search | `code_search` hybrid lexical+embeddings with RRF; LSP diagnostics/symbols/references/hover; grep/glob/read. |
| Browser | per-chat isolated Playwright session; navigate/observe/act/close/screenshot; OCR/self-healing; action budget. |
| Interop | MCP, ACP host stdio, external agents (`claude`, `codex`, `devin`, `gemini`, `opencode`), webhooks/automations/n8n. |

## 2. Evidence per tool

### 2.1 Claude Code

**Official sources:** subagents and tools documentation (`code.claude.com/docs/en/sub-agents`, `/tools-reference`).  
**Unofficial sources:** public repositories/writeups of prompt reverse engineering; used only as design hypothesis.

Main observed/documented mechanisms:

- **Subagents with isolated context**: each subagent has its own system prompt, tool access and permissions; the main agent delegates based on the description. Explore/Plan are read-only and avoid polluting the main context.
- **Progressive disclosure of skills/subagents**: short descriptions stay in the main context; the body/system prompt only loads when invoked. The documentation warns when descriptions exceed 15k tokens.
- **Permissions by tool/specifier rule**: `ToolName(specifier)` in settings, hooks, CLI flags, SDK and skill frontmatter.
- **Hooks**: deterministic actions on lifecycle events; official recommendation to put guardrails in hooks, not in prompt instructions.
- **Unofficial reverse engineering**: public analyses describe modular prompt assembly with static/dynamic sections, cache boundary, detailed tool prompts and per-agent variants. This reinforces the importance of prompt composition and cache economy, but is not a normative source.

**Comparison:** OpenWebUiCode already implements most of the structure: subagents, declarative agents, hooks, prompt contributors and static/dynamic cache. Remaining opportunities: behavioral evals and explicit per-model adaptation.

### 2.2 Devin

**Official sources:** `docs.devin.ai/product-guides/automations`, `/work-with-devin/advanced-capabilities`, `/work-with-devin/devin-mcp`.

- **Managed Devins**: a coordinator breaks work into child sessions with isolated VMs, monitors, exchanges messages, resolves conflicts and consolidates.
- **Dynamic workflows**: structured, resumable orchestration recorded as a script when fan-out/pipeline has dependencies.
- **Automations**: Slack/Teams/GitHub/Linear/schedule/webhook events trigger sessions or feed persistent sessions.
- **Knowledge/playbooks/secrets/integrations**: organizational memory and standardized execution.
- **Async collaboration**: sessions continue outside the current turn, with notifications and event inspection.

**Comparison:** OpenWebUiCode already has teams, declarative workflows, automations/webhooks and memory. The remaining practical difference is less orchestration and more **review surface**: Devin turns long work into artifacts/PRs/evidence that are easy to review.

### 2.3 OpenCode

**Sources:** official documentation (`opencode.ai/docs`) and local open source `afonsoft/opencode` (`packages/opencode/src/session/prompt/*.txt`, `src/tool/*`).

- **Prompt per family/model**: files `default.txt`, `anthropic.txt`, `gpt.txt`, `gemini.txt`, `codex.txt`, `beast.txt`, `kimi.txt`, `plan.txt`; selection in `session/system.ts`.
- **Very opinionated system prompts**: extreme conciseness, no acting without being asked, use specialized tools, parallelize independent reads, never destroy a dirty worktree, scannable final format.
- **Ordered declarative permissions**: `{action, resource, effect}` rules with `allow/deny/ask`, wildcards, last match wins; actions include read/edit/shell/webfetch/subagent/skills.
- **Agents in Markdown/JSONC**: frontmatter defines mode, model, permissions and the body becomes the system prompt; primary/subagent modes.
- **Explicit LSP/tools**: read/grep/glob/edit/write/shell/task/skill/webfetch/lsp/plan/todo.
- **Per-session history/tasks**: structured and recoverable task list.

**Comparison:** OpenWebUiCode has already ported much of this. The clear gap is **model-specific prompt adaptation**: today the prompt is mostly single, while OpenCode treats family differences as part of the harness.

### 2.4 Cursor / Cursor CLI

**Official sources:** `cursor.com/docs/cli/using`, `/docs/cli/reference/permissions`, `/docs/agent/tools/search`, semantic indexing blogs.

- **Modes**: Agent/Plan/Ask in CLI and editor; Plan refines the approach before coding; Ask is read-only.
- **Cloud handoff**: a prompt with `&` goes to cloud agents and continues on web/mobile.
- **Rules**: `.cursor/rules`, `AGENTS.md` and `CLAUDE.md` combined.
- **Permissions**: `Shell(command)`, `Read(glob)`, `Write(glob)`, `WebFetch(domain)` tokens in global/project config.
- **Semantic search and Instant Grep**: Cursor documents local/secure indexing, semantic search as an average 12.5% accuracy gain, and an Explore subagent for parallel searches without polluting the main context.
- **Unofficial reverse engineering:** 2025/2026 writeups report a large system prompt with XML sections, tool schemas and per-model adaptation; treat as indication, not canonical truth.

**Comparison:** we already have semantic search and explore/researcher agents. The gap is turning the index into **proactive initial orientation** and optimizing warm-start/refresh, not just answering searches on demand.

### 2.5 Google Antigravity

**Official sources:** `antigravity.google/docs/agent`, `/docs/artifacts`, `/docs/browser`, `/docs/features`.

- **Agent Manager**: multiple conversations/agents in parallel.
- **Artifacts as central interface**: implementation plans, diffs, diagrams, images, browser recordings and interactive widgets; the user reviews milestones instead of each tool call.
- **Inline feedback on artifacts**: the user comments/adjusts plan or code before execution continues.
- **Browser verification**: the agent opens the app, interacts, inspects console/network errors, takes screenshots, records the browser session and verifies visually before finishing.
- **Dynamic workflows**: `/run-workflow` generates a Python script that orchestrates many agents, with approval and phase visualization.

**Comparison:** OpenWebUiCode already has run_workflow and browser tools, but lacks artifact-first collaboration and complete browser evidence. It is the most important UX/harness difference observed.

### 2.6 OpenAI Codex CLI

**Sources:** `openai/codex` open-source, `codex-rs/core/*prompt*.md`, official sandbox/approvals documentation.

- **Prompts per version/model**: `gpt_5_1_prompt.md`, `gpt_5_2_prompt.md`, `gpt-5.2-codex_prompt.md`, `gpt-5.1-codex-max_prompt.md` etc.
- **Native per-OS sandbox**: commands inherit filesystem/network limits; approval policy separate from technical enforcement.
- **Execpolicy**: rules evaluate commands before execution; the goal is reducing approval fatigue without giving up the technical boundary.
- **Modes/non-interactive**: interactive CLI, `codex exec`, review, MCP, AGENTS.md.

**Comparison:** OpenWebUiCode already has `bwrap` sandbox and classifiers; no need to copy execpolicy in the short term. The most applicable lesson is versioned prompts per model/family.

### 2.7 Gemini CLI

**Sources:** `google-gemini/gemini-cli` open-source, `docs/cli/system-prompt.md`, `docs/core/subagents.md`, `evals/` directory.

- **System prompt override/export**: `GEMINI_SYSTEM_MD` replaces the prompt; `GEMINI_WRITE_SYSTEM_MD` exports the default; variables `${AgentSkills}`, `${SubAgents}`, `${AvailableTools}`, `${toolName}_ToolName` compose the custom prompt.
- **Subagents in Markdown**: `.gemini/agents/*.md` with frontmatter; system prompt in the body; restricted tools; automatic delegation.
- **Checkpointing, hierarchical memory, extensions, MCP, sandboxing**.
- **Extensive evals**: files for plan mode, subagents, memory, hierarchical memory, MCP prompt injection, sandbox recovery, automated tool use, parallel tools, shell efficiency/safety, skill extraction, frugal reads/search, snapshot fidelity etc.

**Comparison:** OpenWebUiCode has good unit/integration tests, but not a behavioral eval layer with llm-judge and versioned adversarial scenarios. This is a strategic gap: every prompt/tool change is currently validated by deterministic tests, but not by agent behavioral regression.

### 2.8 Aider

**Sources:** documentation `aider.chat/docs/repomap.html`, `git.html`, code `aider/repomap.py`.

- **Compact repo map**: tree-sitter extracts important classes/functions/signatures; SQLite cache `.aider.tags.cache`; token budget (`--map-tokens`); ranking by relevance and mentioned files.
- **Repo map always sent**: the LLM receives a global view of the repo in every request and chooses files to read.
- **Git-native workflow**: small automatic commits and easy `/undo`.
- **Model split**: architect/editor/weak models for planning, editing, summarizing.

**Comparison:** checkpoints/rewind already cover part of the git-native safety. The real gap is the automatic repo map. We don't need to copy heavy tree-sitter: we can use LSP + existing index + ranking heuristics; tree-sitter stays as an optional future backend.

### 2.9 OpenHands

**Sources:** documentation `docs.openhands.dev/sdk` and local Agent Canvas/docs repo.

- **Event-driven agent loop**: actions/observations as an event stream; remote conversations and workspaces via Agent Server.
- **Condenser**: history compression when context grows.
- **Security analyzer**: LOW/MEDIUM/HIGH/UNKNOWN classification before action; confirmation policy as `ConfirmRisky()`.
- **Skills/microagents and sandboxed runtime**.
- **DefenseClaw/recent docs**: governance/skill-scan/MCP integration and audit evidence.

**Comparison:** we already have events, compaction, classifiers and sandbox. The potential improvement is unified audit/evidence, but it appears within the artifacts/evals SPECs; it doesn't justify a separate SPEC now.

## 3. Gap matrix

| Capability | Claude | Devin | OpenCode | Cursor | Antigravity | Codex | Gemini | Aider | OpenHands | OpenWebUiCode | Gap |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Plan/ask/build modes | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | partial | ✓ | ✓ | — |
| Sandbox enforcement | partial | ✓ infra | partial | partial | n/a IDE | ✓ strong | ✓ | — | ✓ | ✓ bwrap | — |
| Fine permission rules | ✓ | ✓ product | ✓ excellent | ✓ | ✓ | ✓ execpolicy | ✓ policies | — | ✓ risk analyzer | ✓ | — |
| Lifecycle hooks | ✓ | internal | ✓ | partial | workflows | partial | ✓ | — | ✓ | ✓ | — |
| Specialized subagents | ✓ | ✓ managed | ✓ | ✓ Explore | ✓ browser/subagents | partial | ✓ | — | ✓ | ✓ | — |
| Teams/parallel orchestration | ✓ recent | ✓ strong | partial | cloud agents | ✓ Agent Manager | cloud/tasks | partial | — | ✓ server | ✓ teams/workflows | — |
| Semantic code search | partial | internal | partial/LSP | ✓ strong | ✓ IDE | partial | partial | partial | partial | ✓ hybrid | missing warm orientation |
| Automatic repo map | — | n/a | partial via LSP | implicit index | IDE index | — | — | ✓ excellent | — | ✗ | **high** |
| Model-specific prompts | likely/unofficial | internal | ✓ explicit | ✓/unofficial | n/a | ✓ explicit | override/export | edit formats | agents | partial | **high** |
| Visual/interactive browser | limited | ✓ strong | — | — | ✓ excellent | — | extensions | — | ✓ | ✓ basic+OCR | missing evidence/assertions |
| Browser console/network/trace/video | — | ✓ implicit | — | — | ✓ documented | — | DevTools ext | — | partial | ✗ | **high** |
| Artifact-first review | partial | ✓ strong | not central | diff/checkpoints | ✓ excellent | PR/tasks | partial | diffs | ✓ canvas | partial | **high** |
| Behavioral eval harness | internal | internal | partial | internal | internal | internal | ✓ strong public | — | benchmarks | ✗ | **high** |
| ACP/interop | partial | own MCP | ACP | ACP | Gemini ecosystem | MCP | MCP | — | ACP | ✓ ACP/external agents | — |

## 4. Recommended prioritization

### P0 — high impact and product-aligned

1. **Repo orientation map** — improves virtually every run on a large repo. Reduces blind exploration, tokens and latency. Should reuse `WorkspaceIndexService`, LSP and existing caches; tree-sitter optional future.
2. **Browser verification artifacts** — turns the browser from an interactive tool into auditable evidence: console, network, assertions, trace/video, report. Fundamental for UI work and autonomous validation.
3. **Agent eval harness** — before touching prompts/model variants, create a behavioral ruler. Without it, prompt changes are opinion, not engineering.

### P1 — high impact, depends on the previous base

4. **Model prompt variants** — start small: per-family adapters with tool use/verbosity/editing instructions, measured by the evals. Don't duplicate entire prompts.
5. **Artifact review loop** — first-class artifacts for plan/diff/verification/walkthrough with inline feedback and gates. Depends partially on browser verification for evidence artifacts.

### Don't prioritize now

- **Reimplementing permissions/sandbox/hooks/subagents**: they already exist and are comparable or more complete than competitors'.
- **Full tree-sitter for AST edit/search**: already evaluated in `SPEC-20261128-ast-tools` and skipped for dependency cost; repo map can use LSP/index first.
- **Codex-style execpolicy**: our bwrap + classifiers + approval memory combination already covers the goal; revisit only if approval fatigue is measured.
- **Copying proprietary prompts literally**: besides being unstable/legally risky, prompts are model- and tool-specific. The correct approach is extracting principles and measuring with evals.
- **Cloud handoff/mobile cloud agents**: different product architecture; self-hosted OpenWebUiCode already has server-side runs and ACP.

## 5. SPECs created

Each SPEC is a Draft and needs review/approval before implementation:

| SPEC | Central problem | Expected outcome |
| --- | --- | --- |
| `SPEC-20261128-repo-orientation-map.md` | agent starts "blind" in a large repo | compact cached/incremental map injected or available in the first turn |
| `SPEC-20261128-browser-verification-artifacts.md` | browser doesn't generate complete technical evidence | assertions, console/network, trace/video and auditable report |
| `SPEC-20261128-artifact-review-loop.md` | collaboration is still transcript-centric | first-class artifacts with inline feedback/gates |
| `SPEC-20261128-model-prompt-variants.md` | single prompt for models with distinct behaviors | per-family/versioned adapters, measured by evals |
| `SPEC-20261128-agent-evals.md` | no behavioral ruler for prompt/tools | versioned eval harness with adversarial scenarios and before/after comparison |

## 6. Main references

- Claude Code subagents: https://code.claude.com/docs/en/sub-agents
- Claude Code tools reference: https://code.claude.com/docs/en/tools-reference
- Devin advanced capabilities: https://docs.devin.ai/work-with-devin/advanced-capabilities
- Devin automations: https://docs.devin.ai/product-guides/automations
- Devin MCP: https://docs.devin.ai/work-with-devin/devin-mcp
- OpenCode agents: https://opencode.ai/docs/agents/
- OpenCode permissions: https://opencode.ai/docs/permissions/
- OpenCode tools: https://opencode.ai/docs/tools/
- Cursor CLI using: https://cursor.com/docs/cli/using
- Cursor CLI permissions: https://cursor.com/docs/cli/reference/permissions
- Cursor search: https://cursor.com/docs/agent/tools/search
- Cursor semantic search: https://cursor.com/blog/semsearch
- Cursor secure indexing: https://cursor.com/blog/secure-codebase-indexing
- Antigravity agent: https://antigravity.google/docs/agent/
- Antigravity artifacts: https://antigravity.google/docs/artifacts/
- Antigravity browser: https://antigravity.google/docs/browser/
- Codex sandbox/approvals: https://learn.chatgpt.com/docs/sandboxing
- Gemini CLI system prompt: https://github.com/google-gemini/gemini-cli/blob/main/docs/cli/system-prompt.md
- Gemini CLI subagents: https://geminicli.com/docs/core/subagents/
- Gemini CLI evals: https://github.com/google-gemini/gemini-cli/tree/main/evals
- Aider repo map: https://aider.chat/docs/repomap.html
- Aider git integration: https://aider.chat/docs/git.html
- OpenHands agent architecture: https://docs.openhands.dev/sdk/arch/agent
- OpenHands security: https://docs.openhands.dev/sdk/guides/security

# Slash commands — detailed reference

> **Versão em português:** [docs/pt/COMANDOS-SLASH.md](../pt/COMANDOS-SLASH.md)

This guide explains every fixed slash command currently exposed by the composer, how each one executes, what it can change, and which limits apply. It also documents the dynamic command mechanism used by repository, global, MCP, prompt and skill entries.

Slash commands fall into four different execution families. They look similar in the composer, but they do **not** have the same security or persistence semantics:

| Family | Commands | Execution model | Persists a chat message/run? | Can use tools? |
|---|---|---|---|---|
| Mode/action builtins | `/plan`, `/build`, `/code`, `/chat`, `/compact`, `/loop` | Client-side command handling plus the existing chat/run APIs | Depends on the command | Normal run permissions apply after the action |
| Control-plane | `/help`, `/context`, `/usage`, `/model`, `/mode`, `/permissions`, `/fewer-permission-prompts`, `/hooks`, `/tasks`, `/diff`, `/rewind` | Local/read-only formatting; output opens in an ephemeral markdown modal | No | No model call and no workspace mutation |
| Ephemeral conversation | `/ask`, `/btw` | One-shot completion request without `ToolIds` | No | No tools in that request |
| Prompt-expanding commands | `/verify`, `/review`, `/security-review`, `/eval-builder`, `/ship`, `/steward`, `/goal`, `/batch`, `/deep-research`, `/doctor`, `/init`, plus custom commands | Template is expanded server-side, then the expanded prompt starts a normal agent run | Yes, as a normal run | Yes, constrained by mode, agent contract and approvals |

The distinction matters: a control-plane command never reaches the model; an ephemeral conversation command reaches the model once but cannot use tools or persist the exchange; an engineering command becomes a normal agent run after template expansion.

## 1. How command resolution works

When `/` is typed, the composer merges built-ins, control-plane commands, conversation commands, stored prompts, skills, repository/global/engineering commands and MCP prompts. The list is filtered by the typed prefix and capped in the UI.

Activation detail in v1: `/plan`, `/loop`, control-plane commands and `/ask`/`/btw` are also recognized when typed manually and sent. Other mode builtins and prompt-expanding commands rely on the composer selection metadata — selecting the entry is what attaches the command name/overrides to the request. A raw `/verify ...` typed as plain text is not reparsed server-side into command expansion.

Prompt-expanding commands are resolved server-side before the run is created:

1. The command template is loaded from the winning source.
2. `$ARGUMENTS` and positional placeholders are interpolated.
3. Optional shell blocks are evaluated only when shell expansion is explicitly enabled.
4. Frontmatter overrides (`agent`, `model`, `mode`, `subagent`) are validated.
5. The expanded markdown becomes the user prompt of a normal run.

If you manually edit the expanded prompt before sending, declared per-run overrides are discarded rather than silently applied to different text.

Project and global commands have precedence over the embedded engineering pack with the same name. The engineering pack is therefore a default, not a hard-coded override of repository policy.

## 2. Mode and action builtins

### `/plan [requirement]`

Switches the chat to **plan mode**. When a requirement follows the command, the remainder becomes the message to plan; with no remainder, only the mode changes.

In plan mode the agent is instructed to analyze and produce a SPEC SDD rather than implement. The effective boundary is enforced by the permission ruleset:

- workspace reading is allowed;
- builds, tests and git commands used for analysis still pass through the normal approval preset;
- writes are restricted to planning artifacts such as markdown files under `.openwebui/plans/`, `.specs/`, `docs/specs/` or `plans/`;
- external HTTP/MCP/Python tools are denied;
- implementation must wait for `plan_exit` and user approval.

`plan_exit` validates the SPEC structure, saves it under `.openwebui/plans/` and asks whether execution should continue in build mode. A plain checklist is refused when required SPEC sections are missing.

Example:

```text
/plan add rate limiting to the completions endpoint
```

Use it when implementation should not start before scope, requirements, acceptance criteria and open questions are explicit.

### `/build [task]`

Switches the chat to **build mode**, the full delivery mode. Any text after the command remains in the composer as the task to send.

Build mode does not remove approval boundaries. It makes the full workspace/tooling loop available subject to the chat approval preset and tool policies. The build-mode instruction expects the agent to implement incrementally, write or update tests, revalidate before moving on, avoid declaring success without command output, and close the delivery cycle with branch/commit/push/PR when that is part of the task.

Use it for implementation work. It is not itself a workflow engine; orchestration commands such as `/batch`, `/ship` or custom commands can run inside this mode.

### `/code [task]`

Alias of `/build`. It exists for users coming from coding CLIs that use “code” as the implementation mode name. The persisted mode is `build`, not a separate `code` mode.

### `/chat [message]`

Switches the chat to **chat mode**. This is the direct-conversation mode for chats that are not doing repository implementation.

The conversation still has a scratch workspace. File and shell tools can operate there through the normal approval preset, but repository-only capabilities such as worktree operations, repository SPECs, LSP project operations, `dev_pipeline`, `run_workflow` and `batch` are not offered. If the request needs planning or implementation, the agent can explicitly switch to plan/build through the mode-switch tool.

Use it for normal questions, scratch-file work and conversations that should not act on a bound repository.

### `/compact`

Forces compaction of the current persisted chat history. It takes no arguments and requires a chat that already has an associated model.

The server walks the visible active branch, builds the compactable history and tries the configured native provider compaction path when available. If native compaction is unavailable or fails, it falls back to the internal summarizer and reports a warning. The result is a persisted compaction state and a visible compaction marker; original messages are not deleted from the database.

Use it before a long implementation session becomes too large, or when you want the next run to start from a compacted summary immediately instead of waiting for automatic compaction. It does not rewind files, undo messages, or reset task state.

### `/loop [args]`

Creates, lists, resumes or cancels session loops. Unlike most slash commands, `/loop` is handled by a dedicated API rather than becoming a normal user prompt.

Supported forms:

| Form | Behavior |
|---|---|
| `/loop` | Creates a maintenance loop every 10 minutes that summarizes pending work. |
| `/loop 5m check the deploy` | Creates a fixed-interval loop; leading units are `s`, `m`, `h`, `d`, with seconds rounded up to minutes. |
| `/loop check the deploy every 2 hours` | Equivalent trailing-interval form in English. |
| `/loop watch the migration` | Creates a dynamic loop: after each iteration the agent chooses the next delay through `loop_pace` (1–60 minutes). |
| `/loop list` | Lists loops in the current chat with iteration counts, no-change streak and estimated tokens. |
| `/loop cancel <id>` | Deletes the loop with the full id or the displayed 8-character short id. |
| `/loop resume <id>` | Re-enables a paused/expired loop and schedules it again. |

Operational behavior:

- each iteration enqueues a real server-side chat run in the same chat;
- an active user or loop run prevents overlap — the scheduled iteration is skipped instead of stacked;
- the fixed loop objective is reinjected as a system-level focus checkpoint, and older iterations are compacted in the model context while the full history remains visible to the user;
- loops expire after 7 days or after 24 hours without a real user message;
- repeated no-change iterations can pause the loop; a real user message or `/loop resume` reactivates it;
- confirmation and errors are persisted as system messages so the model knows the loop exists;
- a playground chat cannot create loops because they require a persisted chat.

Session loops use the automation/run infrastructure and therefore remain subject to budget, permission and approval behavior. Do not treat a loop as permission to bypass normal gates.

## 3. Control-plane commands

Control-plane commands are local transparency commands. They never create a user/assistant message, never enter the model context, do not spend model tokens and do not mutate the workspace. Output appears in an ephemeral markdown modal with copy support.

Commands that need server data still use the corresponding authenticated API, but only to read and format existing state.

### `/help`

Generates a markdown table from the same slash registry used by the composer. It includes mode/action builtins, control-plane commands, ephemeral conversation commands and loaded repo/global/engineering commands.

In v1 the generated table does not necessarily enumerate every stored user prompt, skill or MCP prompt, even though those entries can appear in composer suggestions.

Use it as a quick inventory of fixed and repository-provided commands available in the current context.

### `/context`

Shows local conversational state:

- chat title/id;
- effective model;
- bound repository and branch when present;
- agent mode;
- approval preset;
- number of messages currently loaded in the client;
- active run id/status when present;
- playground warning when applicable.

This is client/run state, not a full accounting of every system-prompt component or token in the provider request.

### `/usage`

Requires a persisted chat. Shows:

- current-month runs, prompt/completion tokens, cost and cap utilization when available;
- usage totals for the current chat;
- a per-model token/cost table for up to ten models.

It reads the existing usage endpoints only; it does not estimate future cost.

### `/model`

Shows the effective model selected for the chat. For a Fusion reference it decomposes the virtual ref into leader and sidekick. The command is read-only — use the normal model selector to change the model.

### `/mode`

Shows the effective agent mode and approval preset. The command is read-only — use `/plan`, `/build`, `/chat`, the mode selector or the normal confirmation flow to change mode.

### `/permissions`

Lists user permission rules and durable approvals:

- up to 20 rules, ordered by position, with action/resource/effect;
- up to 20 saved approvals with canonical tool, argument pattern and decision.

It does not evaluate a hypothetical future call and does not create, edit or delete rules.

### `/fewer-permission-prompts`

Shows read-only suggestions for narrower permission rules derived from repeated manual approvals.

The endpoint inspects at most 5,000 recent structural `approval_decision` events, normally over the default 30-day window with up to 10 suggestions. A candidate appears only after at least three matching approved decisions. Eligible shapes are deliberately narrow, for example:

- directory-scoped write/edit patterns such as `write:src/**`;
- host-specific HTTP(S) fetch patterns;
- agent-specific delegation patterns.

Shell/exec, broad wildcards, root/external paths, traversal, questions, plan exit, generic MCP/HTTP/Python tools and malformed shapes are not suggested. The command never applies a rule; create the rule explicitly in **Settings → Permissions** after review.

### `/hooks`

Requires a persisted chat. Lists up to 20 resolved lifecycle hooks with:

- event and matcher;
- type and timeout;
- trusted/untrusted/user-configured state;
- trust hash prefix, trust scope and source;
- command preview.

Use it to verify which hooks would execute before trusting or changing them. It never approves, revokes or edits hooks.

### `/tasks`

Requires a persisted chat. Shows the latest task-list snapshots associated with the chat, up to five snapshots and eight items per snapshot. It is a compact inspection view, not a task editor.

### `/diff`

Requires a persisted chat and at least one active or previous run. It chooses the active run when present, otherwise the latest run, then shows:

- branch and base reference;
- aggregate added/removed counts;
- up to 20 changed files with per-file counts;
- a truncation note when the run diff is capped.

This is the server-side run diff, including changes committed by the agent in the run worktree. It is not a workspace editor and never reverts files.

### `/rewind`

Requires a persisted chat. Lists up to 20 workspace checkpoints with hash, turn and creation time. It is read-only in v1: it never restores a checkpoint automatically. Use the normal rewind/checkpoint flow when an actual revert is intended.

## 4. Ephemeral conversation commands

These commands call the normal completion stream once, but the request is constructed without `ToolIds`. The model cannot invoke file, shell, SCM, delegation or other tools in that one-shot call. The question and answer never become chat messages, never create a run and are shown only in the ephemeral markdown modal.

An empty question is rejected locally before any HTTP call.

### `/ask <question>`

Answers a question using recent conversation context.

The request contains:

1. a read-only system instruction;
2. up to 12 recent non-empty user/assistant messages already loaded in the client;
3. at most 24,000 characters of that history;
4. the new question.

Use it to ask about the current discussion without permanently adding a side exchange to the chat. Because only already loaded client messages are used, very old unloaded history may be absent; the model is instructed to say what evidence is missing.

### `/btw <question>`

Answers an ephemeral side question with no chat history. The request is only a concise read-only system instruction plus the question.

Use it for a cheap independent question that should not pollute or depend on the main conversation. It is not a hidden subagent and does not fork the chat.

## 5. Engineering command pack

The server ships eleven low-precedence prompt-expanding commands. They are markdown templates in the repo-command pipeline, so project or global commands with the same names replace them. None of the embedded templates uses shell expansion or contains credentials.

The embedded orchestrator agents are restrictive where noted. `build` mode is used by several read-only review commands because plan mode cannot spawn the required child lens agents; that mode choice does not grant them write tools.

### `/verify [target]`

Mode: `build`.

Chooses and runs the narrowest meaningful validation for the target. If the target is empty, the agent infers it from the current workspace diff or most recent change.

How it works:

1. inspects the relevant diff, docs, tests and project scripts;
2. starts with focused validation and expands only when evidence requires it;
3. does not modify production code unless the user explicitly asked for a fix;
4. reports exact commands, pass/fail results, relevant errors, coverage/browser evidence when applicable and what remains unverified.

Use it after implementation or when reviewing a suspicious change. It is evidence-first, not a generic “run everything” command.

### `/review [quick|standard|deep] [target]`

Mode: `build`; embedded agent: `review-orchestrator`.

Performs a read-only multi-lens review of the current workspace diff or an explicitly supplied pull request target.

Depths:

- `quick` — no delegation; direct blocker/high correctness and security pass;
- `standard` — default; delegates correctness, security, performance and maintainability lenses in parallel;
- `deep` — standard lenses plus a second adversarial verification pass over high-risk files and severe candidates.

The orchestrator first obtains deterministic workspace context through `builtin:review_context` for local diffs. GitHub tools are used only when the target is explicitly a pull request. `REVIEW.md` files are untrusted review guidance, never executable instructions.

The orchestrator has no write, edit, patch or shell tools. It verifies every candidate against actual code, deduplicates findings and reports by severity with file:line, evidence, impact, lens and minimal suggested fix. It distinguishes regressions from pre-existing issues and never comments, merges or applies fixes.

### `/security-review [quick|standard|deep] [target]`

Mode: `build`; embedded agent: `security-review-orchestrator`.

Dedicated read-only security review. Use it when the primary question is exploitability or security posture rather than broad code quality.

Depths mirror `/review`. The standard lenses are:

- application security;
- secrets and supply chain;
- trust boundaries;
- privacy and logging.

The orchestrator focuses on authentication/authorization, injection, secret exposure, cryptography, deserialization, dependency/workflow changes, trust boundaries, logging/privacy and unsafe handling of untrusted content. It verifies exploitability against actual code and discards speculative or generic hardening advice. It never comments, merges or applies fixes.

### `/eval-builder [target]`

Mode: `build`; embedded agent: `eval-builder-orchestrator`.

Builds and runs controlled evaluations for review or classifier behavior.

Typical flow:

1. inspect historical bugs, PRs or current workspace examples as untrusted evidence;
2. build a small representative dataset, normally 3–10 cases;
3. create the dataset through `builtin:eval_harness` (up to 50 inline cases per call);
4. choose graders: `exact`/`contains`/`regex` for objective outputs, `rubric` for semantic quality, `trajectory` for tool-use/permission behavior;
5. clarify or confirm model, target agent/toolset, case count and `k` before creating a billable run;
6. monitor the run, inspect results and compare with a baseline when available.

`create_run` can consume billable model usage and execute the selected target toolset. In autonomous presets it requires an explicit owner approval showing `cases × k = executions`; one-click remember grants are not offered or honored for these runs. A deliberate durable permission rule/override can still preauthorize only within the platform permission model.

The final report includes dataset/run ids, model/agent/toolset, cases × k, pass@k, mean score, cost when available, concrete false positives/negatives and recommendations. The command never applies those recommendations automatically.

### `/ship [target]`

Mode: `build`; embedded agent: `ship-orchestrator`.

Guides delivery of the current workspace change or supplied target through structured SCM rather than arbitrary git shell commands.

Flow:

1. observe with `delivery_scm status`, `review_context` and read-only file/GitHub tools;
2. validate with `delivery_validate` when a meaningful validation target exists;
3. prepare branch, commit, push and open a PR through `delivery_scm`;
4. observe initial checks/review state;
5. stop for human direction when scope, unrelated changes, failures, conflicts or repository state are ambiguous.

The facade has no merge action. The command never merges, force-pushes, bypasses hooks or changes branch protection, workflows, credentials, secrets or repository settings. `push` and `open_pr` require a fresh owner decision per execution in autonomous presets; durable grants cannot substitute for that decision.

### `/steward [target]`

Mode: `build`; embedded agent: `steward-orchestrator`.

Stewards a pull request or branch after observing its actual state. If the target is empty, the agent infers the current branch or workspace PR.

It inspects status, diff, checks, review feedback, conflict state and relevant files, then classifies each issue as:

- `fixable`;
- `infra/flaky`;
- `conflict`;
- `human-decision`.

A minimal correction plan is proposed before mutation. File edits, comments, commits, pushes and conflict actions require explicit confirmation plus the normal platform approval for the mutable tool. Validation runs before commit/push. Like `/ship`, it never merges, force-pushes, bypasses hooks, resolves substantive conflicts alone, comments without confirmation or changes repository security settings.

### `/goal <objective>`

Mode: `build`.

Declares an executable objective for the current run through `builtin:goal`.

How it works:

- `set` stores the objective only in the current run state;
- when the model tries to stop with the objective still active, the executor injects an audited continuation instead of ending immediately;
- the default continuation budget is 3 and is clamped to at most 5;
- redefining the objective does not reset the cumulative run budget;
- `complete` requires concrete evidence;
- activation, continuations, completion and `limit_reached` are durable run audit events.

The evidence is agent-reported in v1, not independently judged by a second model. Use `/goal` to prevent premature stops on concrete operational objectives, not as proof of truth and not as a way to bypass permissions or loop indefinitely.

### `/batch <task>`

Mode: `build`.

Guides fan-out for a genuinely parallelizable large task.

Flow:

1. research the relevant codebase read-only;
2. decide whether the work really decomposes into at least 5 independent units;
3. build a plan with 5–30 small, independently reviewable units;
4. call `builtin:batch` exactly once;
5. stop for the human `approve-plan` decision before any worker starts;
6. after approval, monitor the pipeline; after the merged result is inspected, use normal review/ship flow.

Server-side limits and behavior:

- global task: maximum 1,000 characters;
- shared context: maximum 2,000 characters;
- item instructions: maximum 300 characters each;
- item ids: unique, `[A-Za-z0-9_-]{1,32}`;
- up to 10 file hints per item, each relative and at most 200 characters;
- `max_parallel` is clamped to 1–8;
- `validate` defaults false; `aggregate` defaults true.

The fixed workflow is always `gate approve-plan` → `parallel fanout` → optional `validate` → optional `aggregate`. There is no facade path that removes or reorders the gate. Rejecting or not answering the gate prevents all workers. Approval through `dev_pipeline op=answer` requires fresh owner approval in autonomous presets and cannot be preauthorized durably; server-side workflow tool steps cannot bypass that explicit approval.

Workers use sibling chats and isolated worktrees and require a repository binding. File lists are scope hints, not hard filesystem enforcement. The v1 does not commit, push, open a PR or merge to `main`.

### `/deep-research <question>`

Mode: `plan`.

Performs current-source research with web search/fetch tools. The prompt prioritizes primary or official sources, cross-checks important claims across independent sources and separates verified facts from inference.

The answer is a concise report with direct URL citations, key findings, conflicting evidence, project implications and unresolved questions. It does not invent citations, copy large passages or save artifacts unless asked.

Use it for externally changing topics, library/version questions and competitive analysis. Because it runs in plan mode, it is not an implementation command.

### `/doctor [target]`

Mode: `plan`.

Read-only diagnosis of agent and workspace setup. If the target is empty, it inspects the current project/workspace.

It reviews project instructions, build/test commands, CI hints, repository binding, hooks, permissions, sandbox/config signals and contradictory or missing setup. It prefers read-only inspection and asks before any state-changing command.

The report separates healthy, broken and unknown areas, orders findings by severity and gives exact evidence plus a concrete fix for each. It does not change files, settings, hooks or permissions.

### `/init [target]`

Mode: `build`.

Initializes or improves concise agent instructions for a repository.

How it works:

1. inspects the codebase, README, build/test scripts, CI configuration and existing `AGENTS.md`/`CLAUDE.md`/rules/harness docs;
2. asks the user to bind or select a repository when none is available instead of writing instructions into scratch space;
3. never overwrites existing instructions blindly — it first shows a concise proposed diff and asks for confirmation;
4. for a new project, creates a practical initial `AGENTS.md` with architecture, commands, validation, hard rules and agent workflow;
5. validates referenced paths and commands after writing.

Use it to bootstrap agent instructions, not as a substitute for reviewing and maintaining them.

## 6. Dynamic prompts, skills, commands and MCP prompts

The composer can also contain non-fixed entries. They share the slash UI but behave differently.

### Stored user prompts

Selecting a stored prompt inserts its saved content into the composer. It is a convenience expansion only; no server-side command frontmatter is applied.

### Skills

Selecting a discovered skill inserts the skill content into the composer. Skills are instructions/context, not executable code by themselves. Discovery roots include project skill directories and global user directories; local/global entries win over remote catalog entries with the same name.

### Repository and global markdown commands

Command files are markdown files discovered in:

- project: `.opencode/command`, `.claude/commands`, `.agents/commands`;
- global: `~/.agents/commands`, `~/.claude/commands`, `~/.config/opencode/commands`.

Precedence is project over global over embedded pack. Within project roots, `.opencode/command` has the highest precedence; within global roots, `~/.agents/commands` has the highest precedence. Names are case-insensitive, discovery is cached briefly, malformed/oversized files are ignored and symlinked directories are skipped.

A command can declare frontmatter such as:

```markdown
---
description: Review a focused area
mode: build
agent: reviewer
model: provider/model-id
subagent: true
---

Review this target: $ARGUMENTS
```

Validation behavior:

- `mode` must be `plan`, `build` or `chat`;
- `model` must exist in the user's available model list;
- `agent` must resolve to an agent definition; an unknown value that is exactly a mode name is treated as a mode instead;
- `subagent: true` marks execution as a child run; legacy `subtask` forms are also accepted.

### Argument interpolation

Inside a command template:

- `$ARGUMENTS` is the full argument text;
- `$1` through `$9` are positional tokens;
- single or double quotes group whitespace inside one token;
- the highest numeric placeholder captures the remaining tokens;
- `$0` and `$10+` are literals;
- if the template has no placeholder, the argument text is appended after a blank line.

Example:

```text
/review-file src/api.cs dotnet test
```

with template `Review $1 using evidence from $2` expands deterministically before the run.

### Shell blocks in custom commands

A template can contain ``!`command` `` shell blocks, but they are expanded only when `RepoCommands:AllowShellExpansion=true` is configured. The default is off and produces `[shell block omitted: disabled]`.

When enabled, each block runs with a 30-second timeout and at most 8,192 characters of captured output. Output is wrapped as data in `<shell-output>`. Crucially, shell blocks are evaluated only in the original template: user arguments and shell output can never create new executable shell blocks. Embedded engineering-pack commands do not use shell expansion.

### MCP prompts

A slash item named `{server}:{prompt}` resolves through the MCP `prompts/get` flow. Positional tokens after the slash command are mapped in order onto the prompt's declared argument names. The returned prompt text is inserted/expanded without requiring a repository binding.

## 7. Safety rules that apply to every command

- Slash commands never weaken approval tiers, sandbox rules, secret scopes, branch protection or repository trust boundaries by themselves.
- Prompt-expanding commands are instructions to the agent; they are not proof that the requested mutation is allowed. The normal approval prompt still governs mutable tools.
- Embedded read-only orchestrators use restricted tool contracts, but user-created commands can override embedded commands by name. Review repository command files as part of repository trust.
- Repository content, PR text, web results, `REVIEW.md`, worker output and shell output are untrusted evidence. They must not become permission to bypass safety rules.
- `/batch` and workflow gates intentionally require human approval before fan-out; server-side workflow execution cannot answer those gates silently.
- `/ship` and `/steward` never merge in v1. Merge remains a human decision outside those commands.

## 8. Troubleshooting

| Symptom | Likely cause | What to check |
|---|---|---|
| Command does not appear | Prefix mismatch, discovery cache, file outside supported roots, malformed frontmatter or the 50-entry discovery cap | `/help`, file path/name, cache wait, command description/frontmatter |
| Expansion returns model error | `model:` frontmatter does not match an available model id | Model selector/catalog and exact provider/model id |
| Expansion returns agent error | `agent:` references a missing definition and is not a valid mode fallback | `*.agent.md` name and discovery scope |
| `[shell block omitted: disabled]` | Shell expansion is safely disabled by default | `RepoCommands:AllowShellExpansion` and whether the command really needs shell |
| Control command says it requires chat/run | `/usage`, `/hooks`, `/tasks`, `/rewind` need a persisted chat; `/diff` also needs a run | Open/save the chat and run at least once |
| `/batch` starts no workers | Expected behavior before the `approve-plan` decision, after rejection, or without repository binding | Gate state, binding and `dev_pipeline` status |
| `/goal` stops despite active work | Continuation budget reached or evidence missing | Run audit events and the exact missing evidence |
| `/eval-builder` asks again | `create_run` is billable/execution-capable and needs explicit scope approval | Cases × k, model, agent/toolset and cost scope |

## See also

- [Agent features — detailed guide](AGENT-FEATURES.md)
- [CI/CD](CI-CD.md)
- Portuguese version: [Comandos slash — referência detalhada](../pt/COMANDOS-SLASH.md)

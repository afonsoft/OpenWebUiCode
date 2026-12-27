# Architecture implementation status

> 🇧🇷 [Versão em português](../../pt/architecture/implementation-status.md)

## Purpose and cut-off date

This document is the living operational map of delivered architectural slices and the work that remains. It exists to guide maintenance and planning; it does not replace the architectural blueprints in `docs/sdd/specs/` or the terminal delivery history in `docs/specs/`.

Cut-off date: **2026-12-26**, on integrated `main` commit `af0b67fa0b1953433d8d29dd0dd07dc495fb2919`, validated with 26 green checks, 0 failures and 1 expected skip. Update this file in pt-BR and en-US whenever an architectural slice is merged, rescoped, or explicitly deferred.

## Implemented and validated

The rows below group operational capabilities already merged and validated on `main`. Grouping does not mean each row was a single PR; it means the final behavior is integrated.

### Runtime, loop, and recovery

| Capability | Operational result |
|---|---|
| Deferred-tool reissue | Lazily loaded schemas return to the provider in a controlled round, with central argument validation. |
| Output accounting and error taxonomy | Outputs are measured at structural boundaries and errors use safe codes/retryability without copying content, commands, URLs, or secrets into metadata. |
| Large-output handles/recovery | Shell/PTY, MCP, Python, HTTP, and transports preserve large outputs through handle/recovery without silent loss. |
| Tool identity and contracts | Invocations have canonical identity and the executable inventory covers names, descriptions, schemas, and declared tiers. |
| Terminal cancellation | Cancellations publish an explicit terminal outcome instead of leaving calls open. |
| Run-state transitions | Coarse state changes are additive durable events with structural metadata and no error text or sensitive payload. |
| Stream finish/malformed contract | Raw `finish_reason` is preserved while the loop uses structural classification; malformed tool calls have a safe `ParseKind`. |
| Delegate overrides | `delegate_task` accepts auditable model/effort overrides within allowed bounds. |
| Pre-execution recovery | Complete calls that never started executing can resume after restart; calls already started are never re-executed. |
| Approval/recovery hardening | Approval/question gates write sanitized durable facts, rehydrate after restart, and resume `ask_user`/`plan_exit` exactly once without re-executing started calls. |

### Prompt, context, and providers

| Capability | Operational result |
|---|---|
| Prompt manifest and cache telemetry | The final prompt has a structural manifest and cache hit/miss telemetry per contributor without copying prompt content. |
| Context coordinator | Compaction, dynamic contributors, and window usage are centrally coordinated. |
| Run structured output | Structured outputs have validation, correction, and auditable errors without mixing free-form content with metadata. |
| Execution/cache profiles | Profiles control explicit cache and execution parameters by surface/model when supported. |
| Reasoning baseline | Preserved/serialized reasoning remains separate from final content and does not contaminate the logical transcript. |
| Structured-output negotiation | Providers negotiate native capabilities when available, with explicit fallback. |
| Typed routing/fallback | Typed routes avoid improper fallback for permanent errors and record structural routing decisions. |
| Model-aware budgeter | The prompt budget left shadow mode and materializes eviction/truncation decisions against model limits. |
| Budgeted project instructions | Instruction files become priority/trust/budget-aware sections instead of unbounded implicit text. |
| Exact/canonical dedupe | Duplicate dynamic context is removed deterministically; losers remain in the manifest without copied content. |
| Media reserve | Attachments measure media pressure before final budget assembly. |
| Manifest goldens | Golden tests pin ordering, priorities, and manifest decisions against silent regressions. |
| Central lazy/path-scoped budget | Lazy and path-scoped instructions obey the central budget and nearest-first specificity. |

### Protocols, integrations, and governance

| Capability | Operational result |
|---|---|
| MCP capability matrix | Refresh persists a sanitized capability matrix, skips optional discovery that was not advertised, and best-effort invalidates cache on list-change notifications. |
| MCP resource templates | `resources/templates/list` is cached separately from concrete resources; `read_resource_template` validates scalar variables client-side with structural caps and never executes a read after invalid validation. |
| MCP elicitation bridge | MCP servers request structured input through the canonical question gate — fail-closed form mode, sanitized answers never persisted in audit, full decline/cancel matrix. |
| Operational observability | Admin endpoint `/api/v1/analytics/agentic` with aggregate counts of runs/events/approvals/compactions/recovery/probes — never payload — plus [bilingual runbooks](../runbooks/agentic-observability.md) for the 5 operational scenarios. |
| Chaos/resume matrix | Executable matrix pinning exactly-once, append-only, and no-zombie invariants across process-death boundaries, documented [cell by cell](chaos-resume-matrix.md). |
| Shell `event_monitor` | Scoped event-monitor primitive (shell source): per-run/chat/user ownership, capped deadline, byte caps with drop markers, collective kill at run end, fail-closed under sandbox, feature flag off by default. |
| Unified envelope complete | All output producers declare truncation/error in the structured envelope — `debug_session` was the last silent producer and now declares the 4000-char cap with counters. |
| MCP roots/sampling policy | Roots (deprecated upstream in SEP-2577) and sampling are never advertised — the non-advertisement policy is pinned end-to-end; non-conformant `roots/list` gets method-not-found with no filesystem leakage. |
| ACP canonical events | `question_asked` round-trips via `session/request_permission` (selection becomes approve+message, cancel becomes deny, free text degrades into an honest note) and auto-approvals surface as transparency notes; machine-only events stay intentionally off the v1 wire. |
| Subagent isolation matrix | Context, secrets, tools, runtime, workspace, and inherited/non-inherited boundaries have explicit central policy for fresh/fork/background/persistent/external/team. |
| Subagent lifecycle | `subagent_manage` provides `list`, `status`, `message`, `cancel`, and `resume` with owner/lineage/team scoping, structural payloads, and best-effort parking of active children when a parent is interrupted. |
| ACP v1 | The stdio relay consumes existing canonical events and translates approvals/tool calls into `session/update`. |
| Server-only secrets | Sensitive credentials stay in the server-side vault/broker and are not exposed to clients or injected into agent processes. |
| Gateways and automations | Slack/Teams/commands, external triggers, PR review/security review, and inline comments operate through auditable surfaces. |
| Bilingual documentation | Living pt-BR/en-US docs have parity, link, and staleness checkers to reduce operational drift. |

## Pending: no central slices

All central slices of the architectural blueprints have been implemented and archived. Known residuals are documented as follow-ups in the corresponding archived SPECs (e.g. residual browser/variables caps in the envelope).

## Deferred or conditional

These items are not counted because they remain outside the currently approved scope or require a separate threat decision.

| Item | State |
|---|---|
| Sandbox lattice, modes, network/domain policy, and command exclusions | Deferred; do not reopen without explicit owner approval. |
| Runtime-defined subagents | Conditional on threat review and isolation policy. |
| Meta-orchestration | Conditional on threat review, unified envelope, and lifecycle-control proof. |

## Operational update rule

Every new slice must start as an executable SPEC, follow TDD when behavior changes, land through a green PR, and be archived only after post-merge `main` validation. When a slice listed here merges, move it from the pending table to the implemented section or adjust its scope with the decision recorded.

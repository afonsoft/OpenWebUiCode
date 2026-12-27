# SPEC-20261227-event-monitor

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `event-monitor` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798351000-event-monitor` |
| Ticket | `spec-03 RF-012 / spec-05 phase-4 item 27` |
| Status | `Implemented` (merge #1134) |

## 1. User Story

**As an** agent driving long-running operations
**I want** a scoped primitive to monitor reactive event sources (shell stdout lines, later WebSocket text frames)
**So that** runs can react to asynchronous operational events with bounded cost and lifecycle — instead of blind polling or unbounded streaming that becomes an exfiltration channel.

**Problem context:**

`spec-03` RF-012 requires the monitor primitive; `spec-05` item 27 depends on item 26 — **threat modeling first**. The threat model is section 5 of this SPEC and must be signed off in the PR review before implementation merges. Feature flag `EventMonitor:Enabled` off by default.

## 2. Threat model (item 26 — prerequisite)

### Assets at risk

- Host filesystem/process table contents (shell monitor commands execute with the run's workspace confinement but stdout content is arbitrary).
- Network egress (WebSocket monitors connect to arbitrary endpoints — potential exfiltration channel: attacker-influenced model could stream secrets out via a shell command that reads secrets into stdout… but note: the model already controls shell_exec with the same tier; the monitor adds **duration and volume**, not new capability).
- Run budget/CPU: long-lived monitors consume resources across the whole run.
- Prompt budget: unbounded event injection floods context.

### Adversaries

- Prompt-injected or compromised model invoking monitors to (a) exfiltrate data slowly below output-truncation radar, (b) waste cost/CPU, (c) flood context to evict instructions.
- Malicious event source (compromised server/process) injecting adversarial content into the run's context — indirect prompt injection.

### Mitigations (binding requirements)

| Threat | Control |
| --- | --- |
| Exfiltration via volume | Per-monitor caps: max buffered events, max bytes per event and total; lifecycle bound to run with hard deadline ceiling; monitor count per run capped. Shell monitor is Exec-tier — same tier as the shell that could already exfiltrate; no privilege gain. |
| Context flooding | Events enter as bounded structured observations: per-event truncation + scrubbing identical to tool outputs; total injection budgeted per round. |
| Indirect prompt injection | Event payloads are untrusted content, scrubbed/truncated exactly like shell output; never interpreted as instructions — marked as observation data. |
| Orphaned processes/sockets | Monitors cancel on run completion/cancellation; deadline enforced; kill process tree best-effort; sockets closed. |
| Approval bypass | Shell monitors Exec-tier approval identical to shell_exec; WebSocket monitors additionally require the network/domain permission path (same as http/webfetch) and are Exec-tier. |
| Feature risk pre-maturity | `EventMonitor:Enabled` off by default; when disabled the tool is not even registered in the catalog. |

### Explicit non-goals / accepted residual risk

- Binary frames rejected or summarized (never injected raw).
- No persistent monitors surviving run end; no cross-run subscriptions.
- WebSocket mutation-capable endpoints: the monitor is read-only observation; sending frames is out of scope entirely.
- Residual: a determined attacker with Exec-tier approval can already exfiltrate via shell — the monitor does not worsen this.

## 3. Scope (item 27 — implementation)

**In scope (this slice):**

- `builtin:event_monitor` tool with operations `start`/`poll`/`stop` for **shell stdout line sources only** (WebSocket deferred to a follow-up slice — the phased plan says "shell first, then optionally WebSocket").
- Lifecycle caps: monitor id, owner run/chat/user, deadline (hard ceiling), max buffered events, max bytes/event + total, cancellation on run end.
- Events surface as bounded structured observations on poll; scrubbed/truncated like tool outputs.
- Exec-tier approval; feature-flagged registration off by default.
- Focused tests + bilingual docs.

**Out of scope:** WebSocket sources (follow-up), binary frames beyond rejection, persistent/cross-run monitors, sending frames, meta-orchestration, runtime define.

## 4. Requirements

### RF-001: Scoped lifecycle

- Each monitor: id, owner (run/chat/user), deadline ≤ hard ceiling, max buffered events, per-event and total byte caps, cancellation token tied to run cancellation/completion.
- Monitors stop automatically at run cancellation/completion or deadline; process tree killed best-effort.

### RF-002: Bounded observation

- Stdout lines are events; per-event truncation + secret scrubbing identical to shell output; binary-ish/non-text lines rejected or summarized.
- Buffered events beyond cap drop oldest with an explicit dropped-count marker — never unbounded memory.

### RF-003: Approval and registration

- Exec-tier; feature flag `EventMonitor:Enabled` (default off) gates catalog registration entirely.

### RF-004: Trust boundaries

- Event content is untrusted observation data — never auto-interpreted as instructions; scrubbed; never persisted beyond the standard tool-output envelope.

## 5. Acceptance Criteria

- [ ] start/poll/stop lifecycle end-to-end with a fake shell source.
- [ ] caps enforced: deadline, buffered events, per-event bytes, total bytes, dropped-count marker.
- [ ] cancellation on run end kills the monitor.
- [ ] Exec-tier + flag off → not registered.
- [ ] scrubbing parity with shell output.

## 6. Task Plan

- [ ] T1 threat-model sign-off in PR review (this SPEC section 2).
- [x] T2 red tests (lifecycle/caps/scrub).
- [x] T3 implementation.
- [x] T4 green + regression; docs pt/en.
- [ ] T5 validation, PR, merge-green, post-merge validation, archival.

## 7. Organization Guardrails / DoD

- As in the parent blueprint: no direct main commits, no secrets, tests mandatory, pt/en parity.

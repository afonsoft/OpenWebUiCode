# SPEC-20261224-shell-output-recovery

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `shell-output-recovery` |
| Type | `Feature / Refactor` |
| Stack | `.NET 10 / ASP.NET Core / NUnit / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798182000-shell-output-recovery` |
| Ticket | `spec-01-unified-tool-runtime` |
| Status | `Done` |

## 1. User Story

**As a** user or operator of OpenWebUiCode
**I want** large shell/PTY outputs to use the same bounded recovery-handle contract as other tool outputs
**So that** the model receives a bounded result without silent middle-loss and can recover the complete authorized output through an opaque owner-scoped handle.

**Problem context:**
`spec-01-unified-tool-runtime` RF-002/RF-007 require truthful shell output budgets and recovery handles. Today `shell_exec` truncates at 16 KiB before the central `ToolOutputService` can see the output. The persistent shell additionally keeps only a bounded in-memory circular buffer; when that buffer overflows it removes bytes from the middle, so even the pre-truncation text is not a faithful complete output. This slice makes persistent-command capture faithful, routes shell output through the central owner-scoped output policy when available, and keeps the legacy 16 KiB cap only as a conservative fallback when central recovery is unavailable.

## 2. Scope

**In scope:**

- Capture persistent-shell command output faithfully per invocation, including output larger than the current 64 KiB in-memory buffer and partial output on timeout/shell exit.
- Route successful shell output through the central `ToolOutputService` when the production executor provides service and owner scope, so large outputs can emit the existing opaque `tool-output://` handle.
- Preserve the legacy 16 KiB shell cap as fallback when central output recovery is unavailable.
- Keep exact accounting: `truncated`, `originalOutputChars`, central `totalLines`/`totalBytes`, and no fabricated recovery handle when the full output was not captured or cannot be spilled.
- Keep existing shell semantics: persistent cwd/env mutation, session reuse/reset behavior, timeout behavior, secret scrub before persistence, sandbox behavior, approval/risk gates, token optimization input semantics, and command stdout/stderr representation as currently combined.
- Leave no per-command capture artifact in the workspace after any invocation, including timeout, cancellation and shell-exit paths.
- Focused tests plus bilingual operational documentation.

**Out of scope:**

- Changing approval tiers, command risk classification, sandbox/outposts/remote execution, network policy, persistent shell lifecycle limits, timeout caps, command schema, UI, migrations, workflows/CI or environment variables.
- Implementing full PTY/interactive streaming, incremental output polling, client live rendering, or a streaming/spooled central output pipeline; this slice follows the existing in-memory `ToolOutputService.BoundAsync` contract.
- Canonical execution context redesign, invocation-id redesign, unified shell `sessionId`/`chunkId` telemetry or other `spec-01` slices.
- Recovering output already discarded by historical runs.
- Guaranteeing recovery when the executed command itself deletes or corrupts its own capture file before completion; this is a best-effort adversarial edge and must fail closed without a fabricated handle.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/ChatTools/PersistentShellService.cs` — per-command faithful output capture and cleanup.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs` — central-vs-fallback output policy selection.
- `src/OpenWebUI.Infrastructure/ChatTools/ChatProcessRunner.cs` — non-persistent full-output capture path when central recovery is available.
- `tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs` and/or a new focused shell-output test file.
- `docs/pt/ADE-HARNESS.md` and `docs/en/ADE-HARNESS.md`.

**Files to read before implementing:**

- `CLAUDE.md` and `.claude/rules/global-rules.md`
- `docs/specs/SPEC-20261224-output-handle-ownership.md`
- `docs/specs/SPEC-20261224-transport-output-recovery.md`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolOutputService.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/PersistentShellService.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ChatProcessRunner.cs`
- existing shell/persistent-shell/output-accounting tests

**Files to create or modify:**

```text
.specs/SPEC-20261224-shell-output-recovery.md
src/OpenWebUI.Infrastructure/ChatTools/PersistentShellService.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/ChatProcessRunner.cs
tests/OpenWebUI.Api.Tests/<focused shell output tests>
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001 — Faithful persistent-command capture

- **Description:** persistent shell executions must capture the complete output of each command invocation without the current circular-buffer middle-loss.
- **Rules:** capture is per invocation; session state/cwd mutation semantics stay unchanged; timeout and shell-exit paths return all partial output available in the capture; the capture mechanism must not create model-visible workspace files or leave any temporary artifact behind in success, timeout, cancellation and shell-exit paths.
- **Input → Output:** shell command + persistent session → complete stdout/stderr text available to the shell tool before output budgeting.

### RF-002 — Central shell output policy

- **Description:** when `ToolOutputService` and execution owner scope are available, shell output must use the existing central bounded recovery path instead of being pre-truncated by the shell tool.
- **Rules:** the shell tool passes the full post-scrub raw output to `ToolOutputService` before token optimization; the durable artifact represents the raw output, while token optimization may still compress the bounded model-visible text; central metadata is authoritative for truncation; no absolute host path may be exposed.
- **Input → Output:** full shell output + owner scope → bounded text + optional recovery handle + exact central metadata.

### RF-003 — Conservative compatibility fallback

- **Description:** when central output recovery is unavailable, shell execution retains the legacy 16 KiB output cap.
- **Rules:** fallback truncation is exact and does not fabricate a handle; small outputs remain byte-for-byte compatible except for intentional metadata corrections; refusal/error paths remain unchanged.
- **Input → Output:** shell output without central service/scope → legacy bounded output + exact accounting.

### RF-004 — Secret and metadata safety

- **Description:** shell output must be scrubbed before any durable write and structured metadata must stay non-sensitive.
- **Rules:** existing secret scrubbing happens before central spill; temporary capture is transient and deleted before returning; `runtime.output`/result metadata may contain only safe numeric/boolean/handle fields and must never copy command, arguments, output content, URLs, file contents or secrets.
- **Input → Output:** output containing configured secret → masked text both model-visible and in any spill artifact.

### RF-005 — Documentation

- **Description:** pt-BR/en-US operational docs must accurately describe shell output recovery and its fallback.
- **Rules:** document opaque handles, owner scope and legacy fallback; do not document temporary capture files or absolute host paths as a supported recovery contract.
- **Input → Output:** operator reading docs → accurate shell output recovery behavior.

## 5. API Contract

Não há endpoint novo nem mudança REST/SSE. O resultado estruturado de `shell_exec` pode passar a carregar os campos centrais aditivos já existentes (`outputHandle`, `totalLines`, `totalBytes`) quando o output excede o budget central. O texto visível ao modelo pode conter `tool-output://{id}` em outputs novos. Nenhum path absoluto ou path temporário de captura pode ser emitido.

## 6. Acceptance Criteria

- [x] **Given** persistent shell output maior que 64 KiB **when** executado no caminho central **then** não há perda de miolo e o output completo é disponibilizado ao bound central.
- [x] **Given** persistent shell output maior que o budget central **when** executado com owner scope e `ToolOutputService` **then** o texto final é bounded, contém handle opaco e o artifact resolve no escopo user/chat correto.
- [x] **Given** output de shell não persistente maior que o budget central **when** executado no caminho central **then** o output completo também segue o mesmo contrato de recovery.
- [x] **Given** timeout de shell persistente **when** o comando já produziu output grande **then** o partial output capturado é devolvido ao bound central e pode ser recuperado sem fabricar conteúdo ausente.
- [x] **Given** shell sem `ToolOutputService` ou sem owner scope **when** output excede 16 KiB **then** o fallback legacy trunca exatamente e não emite handle.
- [x] **Given** output contendo secret configurado **when** central spill ocorre **then** tanto o texto bounded quanto o artifact contêm somente a forma mascarada.
- [x] **Given** execução persistente normal **when** termina **then** nenhum arquivo temporário `.owui-shell-*` permanece no workspace.
- [x] **Given** cwd/env/session reuse **when** comandos persistentes executam em sequência **then** comportamento existente de cwd e reutilização permanece coberto pelos testes atuais.
- [x] **Given** envelope runtime **when** shell emite handle **then** metadata estruturada não contém comando, argumentos, output, URL, path absoluto ou secret.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| output exactly at legacy cap | shell central/fallback | exact accounting, no off-by-one regression |
| empty output | any shell path | unchanged empty outcome, no artifact |
| shell exits before marker | persistent path | partial captured output returned, shellExited semantics unchanged |
| cancellation | persistent path | process tree killed and capture file cleaned |
| capture storage interrupted/corrupted | adversarial or runtime failure | fail closed: no fabricated complete handle |
| multibyte output | unicode text | `OriginalOutputChars` in .NET chars and central `totalBytes` in UTF-8 bytes remain distinct and exact |

## 7. Task Plan

- [x] **T1 — Red:** add focused failing tests proving persistent output larger than the circular buffer loses content / cannot emit recovery handles.
- [x] **T2 — Implementação:** add faithful per-command capture and cleanup in `PersistentShellService`.
- [x] **T3 — Integração:** route shell output through central recovery when available and preserve legacy fallback otherwise.
- [x] **T4 — Docs:** update pt-BR/en-US operational documentation and run documentation guards.
- [x] **T5 — Validation:** build Release `--no-incremental`, focused regressions, QA review, PR, CI/Qodana/review, green merge, post-merge validation and archival.

**7.1 Validation strategy (.NET):**

- Unit/integration tests with reduced central output budgets to make spill behavior deterministic.
- Existing shell/session/sandbox/output-accounting regressions must remain green.
- No production behavior may be asserted only through mocks when a focused executor path is practical.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; branch + PR.
- Não modificar `.github/workflows/`.
- Não commitar secrets, `.env` ou bases SQLite.
- Comentários e nomes de testes em pt-BR; código/commits em inglês; documentação operacional em pt-BR/en-US.
- Sem supressões, NOSONAR, pragmas ou `ExcludeFromCodeCoverage`.
- Não expandir escopo para canonical execution context, unified telemetry, sandbox/outposts/remote execution ou ACP nesta fatia.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Todos os acceptance criteria cobertos por testes/validação.
- [x] Edge cases tratados.
- [x] Build Release `--no-incremental` limpo e testes focados/regressões verdes.
- [x] Guards `check-spec-status` e `check-docs-parity` verdes.
- [x] Nenhum cap central, scrub, retenção, schema de comando, UI, workflow, env var ou migration alterado fora do escopo.
- [x] Handles/metadata não contêm output, comandos, args, URLs, paths absolutos/temporários ou secrets.

**Next action after DoD is complete:** avaliar canonical execution context ou telemetria unificada shell/PTY como próxima fatia pequena de `spec-01`.

## Open Questions / Pending Ambiguity

- Nenhuma.

## Delivered

- Implementation PR: [afonsoft/OpenWebUiCode#1069](https://github.com/afonsoft/OpenWebUiCode/pull/1069), squash merge `20eef4e9` (`feat: recover shell tool outputs`).
- Qodana initially reported 13 new test hygiene warnings; they were fixed without suppressions in `0ed8e961`, and the final Qodana checks were green.
- Local validation: Release `--no-incremental` build clean; `BuiltinToolsTests` regression 285/285 green; spec/docs/client guards green.
- Final PR validation before merge: 26 checks passing, 0 failures, 2 skipped, including Qodana and `Tests + Coverage Gate (NUnit)`.
- Post-merge validation: integrated main commit `20eef4e96e3f7595829283312ab042b714fb84f0` completed green — 26 checks passing, 0 failures, 1 skipped, including `Tests + Coverage Gate (NUnit)`.
- Independent child-session review and manual Devin Review were unavailable because the organization quota/billing was exhausted; the merge proceeded under the user's explicit green-merge authorization after CI, Qodana, SonarQube, CodeQL and security scans were green.

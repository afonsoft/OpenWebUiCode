# SPEC-20261224-shell-runtime-telemetry

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `shell-runtime-telemetry` |
| Type | `Feature / Refactor` |
| Stack | `.NET 10 / ASP.NET Core / NUnit / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798111043-shell-runtime-telemetry` |
| Ticket | `spec-01-unified-tool-runtime` |
| Status | `Done` |

## 1. User Story

**As a** user or operator of OpenWebUiCode
**I want** shell executions to expose stable, non-sensitive session/chunk/wall-time telemetry in the additive runtime envelope
**So that** parallel or sequential tool results can be correlated for audit/replay without exposing users, workspaces, commands, paths, or output content.

**Problem context:**
`spec-01-unified-tool-runtime` RF-007/RF-012 require shell/session telemetry. `shell_exec` already exposes `session`, reuse/reset state and the generic runtime envelope has invocation id and end-to-end wall time, but there is no opaque stable shell session id, no per-command chunk identity/sequence, and no command-level wall time in structured metadata. This slice adds only additive safe telemetry; it does not implement interactive PTY streaming or continuation semantics.

## 2. Scope

**In scope:**

- Stable opaque `sessionId` for persistent shell logical sessions, derived without exposing user/chat/run/workspace/session components.
- Unique `chunkId` and monotonic `chunkSequence` for each persistent command within a live shell generation.
- Command-level `shellWallTimeMs` for persistent and one-shot shell execution.
- Additive `shellMode` metadata (`persistent` or `one-shot`).
- Copy of these safe scalar fields into the versioned runtime envelope without copying output, commands, arguments, URLs, absolute paths, user ids, workspace paths, or secrets.
- Focused tests plus bilingual operational documentation.

**Out of scope:**

- Canonical execution context redesign, invocation-id redesign, output recovery policy changes, approval/risk/sandbox changes, command schema changes, UI, migrations, workflows/CI, or environment variables.
- Full PTY/interactive streaming, incremental polling, live rendering, terminal continuation commands, or cross-process durable chunk retrieval.
- Sandbox/outposts/remote execution.
- Changing existing `session`, `shellReused`, `shellReset`, `shellExited`, timeout, exit-code, output-accounting, recovery-handle, or token-optimization behavior.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/ChatTools/PersistentShellService.cs` — shell-generation chunk identity/sequence and command timing.
- `src/OpenWebUI.Infrastructure/ChatTools/ChatProcessRunner.cs` — one-shot process timing if implemented centrally there.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs` — additive shell metadata.
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs` — safe shell telemetry projection.
- `tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs` and/or focused executor/envelope tests.
- `docs/pt/ADE-HARNESS.md` and `docs/en/ADE-HARNESS.md`.

**Files to read before implementing:**

- `docs/specs/SPEC-20261224-shell-output-recovery.md`
- `docs/specs/SPEC-20261224-unified-tool-runtime-envelope.md` if present, otherwise the archived runtime-envelope SPEC
- the implementation files listed above
- existing shell recovery/persistent-session/runtime-envelope tests

## 4. Requirements

### RF-001 — Opaque persistent session identity

- **Description:** persistent shell results include a stable `sessionId` for the logical session name within the owning execution scope.
- **Rules:** the id is opaque, lowercase, bounded, and derived so it does not expose raw user/chat/run/workspace/session values; equal logical sessions in the same scope produce the same id; different session names produce different ids; one-shot executions do not fabricate a session id.
- **Input → Output:** persistent shell execution → metadata containing `sessionId`.

### RF-002 — Per-command chunk identity

- **Description:** every persistent shell command receives unique telemetry identity.
- **Rules:** `chunkId` is opaque and unique for a live shell generation; `chunkSequence` starts at 1 and increases by 1 per command in that generation while commands remain serialized; reset may keep or create a generation as long as chunk ids never collide; cancellation has no result telemetry because no result is returned.
- **Input → Output:** two commands in one persistent session → increasing sequences and distinct chunk ids.

### RF-003 — Shell wall-time telemetry

- **Description:** shell results include command-level elapsed wall time in milliseconds.
- **Rules:** persistent and one-shot executions both emit non-negative `shellWallTimeMs`; timeout/cancellation semantics remain unchanged; command-level wall time is telemetry and may differ from the outer runtime wall time because output policy/optimization happen outside the process.
- **Input → Output:** shell execution → metadata containing non-negative elapsed milliseconds.

### RF-004 — Runtime-envelope projection safety

- **Description:** the additive `runtime` envelope projects shell telemetry as safe scalars.
- **Rules:** only `shellMode`, `sessionId`, `chunkId`, `chunkSequence`, and `shellWallTimeMs` are copied; no output text, command, argument, URL, absolute path, user id, workspace path, secret, or free-form warning is copied; absence of fields remains valid for non-shell tools.
- **Input → Output:** shell structured result → runtime shell telemetry object without sensitive content.

### RF-005 — Documentation

- **Description:** pt-BR/en-US operational docs describe the additive telemetry and explicitly state that it is audit/correlation metadata, not an interactive continuation API.
- **Input → Output:** operator reading docs → correct expectations and no confusion with full PTY support.

## 5. API Contract

Sem endpoint novo. `tool_result.result` pode ganhar os campos aditivos:

```json
{
  "shellMode": "persistent",
  "sessionId": "sh-0123456789abcdef",
  "chunkId": "chk-0123456789ab-0001",
  "chunkSequence": 1,
  "shellWallTimeMs": 42,
  "runtime": {
    "shell": {
      "mode": "persistent",
      "sessionId": "sh-0123456789abcdef",
      "chunkId": "chk-0123456789ab-0001",
      "chunkSequence": 1,
      "wallTimeMs": 42
    }
  }
}
```

Todos os campos são opcionais/additivos. `sessionId`, `chunkId` e `chunkSequence` só são obrigatórios para execução persistente que produz resultado; `shellWallTimeMs` é obrigatório para persistente e one-shot que produz resultado.

## 6. Acceptance Criteria

- [x] **Given** dois comandos na mesma sessão persistente **when** executam sequencialmente **then** ambos têm o mesmo `sessionId`, `chunkId` distintos e `chunkSequence` 1 depois 2.
- [x] **Given** duas sessões nomeadas diferentes no mesmo escopo **when** executam **then** os `sessionId` são distintos e não contêm nome da sessão, user id, chat id, run id ou workspace.
- [x] **Given** execução persistente com `reset=true` **when** conclui **then** o resultado continua tendo chunk identity única e o comportamento de `shellReset` permanece inalterado.
- [x] **Given** execução one-shot **when** conclui **then** `shellMode` é `one-shot`, `shellWallTimeMs` é não negativo e não há `sessionId`/`chunkId` fabricados.
- [x] **Given** timeout persistente ou one-shot **when** resultado existe **then** `shellWallTimeMs` existe e timeout/output recovery anteriores permanecem inalterados.
- [x] **Given** runtime envelope de shell **when** serializado **then** contém somente os campos seguros de telemetria shell e nenhum comando/output/path absoluto/secret.
- [x] **Given** tool não shell **when** envelope é aplicado **then** nenhum objeto shell é adicionado.

## 7. Task Plan

- [x] **T1 — Red:** testes focados de sequência/identidade persistente, one-shot e projeção segura do envelope.
- [x] **T2 — Implementação:** medir wall time e gerar session/chunk metadata segura.
- [x] **T3 — Envelope:** projetar somente campos seguros no runtime.
- [x] **T4 — Docs:** atualizar pt-BR/en-US.
- [x] **T5 — Validation:** build Release `--no-incremental`, regressões focadas, QA review, PR, CI/Qodana/review, merge verde, validação pós-merge e archival.

**7.1 Validation strategy (.NET):**

- Testes de integração no executor real sempre que prático; sem depender de sleeps longos.
- Regressões de shell recovery/persistent/session/envelope devem permanecer verdes.
- Guards `check-spec-status` e `check-docs-parity` verdes.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; branch + PR.
- Não modificar `.github/workflows/`.
- Não commitar secrets, `.env` ou bases SQLite.
- Comentários e nomes de testes em pt-BR; código/commits em inglês; documentação operacional em pt-BR/en-US.
- Sem supressões, NOSONAR, pragmas ou `ExcludeFromCodeCoverage`.
- Não expandir escopo para sandbox/outposts/remote execution, canonical execution context, streaming PTY ou ACP nesta fatia.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Todos os acceptance criteria cobertos por testes/validação.
- [x] Build Release `--no-incremental` limpo e regressões focadas verdes.
- [x] Guards documentais/SPEC verdes.
- [x] Nenhum schema de comando, política de output, approval/risk/sandbox, UI, workflow, env var ou migration alterado fora do escopo.
- [x] Telemetria não contém output, comandos, args, URLs, paths absolutos, ids crus de usuário/chat/run/workspace ou secrets.

**Next action after DoD is complete:** avaliar canonical execution context/invocation identity como próxima fatia de `spec-01`.

## Open Questions / Pending Ambiguity

- Nenhuma.

## Delivered

- Implementation PR: [afonsoft/OpenWebUiCode#1070](https://github.com/afonsoft/OpenWebUiCode/pull/1070), squash merge `fca7d36a` (`feat: add shell runtime telemetry`).
- Qodana initially reported 10 new warnings/notices; they were fixed without suppressions in `78a08b2d`, and the final Qodana checks were green.
- Local validation: Release `--no-incremental` build clean; `BuiltinToolsTests` regression 239/239 green before the PR; after the Qodana cleanup, the 7 directly affected tests were green and the final clean build passed with 0 warnings.
- Final PR validation before merge: 26 checks passing, 0 failures, 2 skipped, including Qodana, SonarQube, CodeQL and `Tests + Coverage Gate (NUnit)`.
- Post-merge validation: integrated main commit `fca7d36a` completed green — 26 checks passing, 0 failures, 1 skipped, including `Tests + Coverage Gate (NUnit)`.
- Independent child-session review and manual Devin Review were unavailable because the organization quota/billing was exhausted; the merge proceeded under the user's explicit green-merge authorization after CI, Qodana, SonarQube, CodeQL and security scans were green.

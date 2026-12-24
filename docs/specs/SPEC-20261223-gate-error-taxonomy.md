# SPEC-20261223-gate-error-taxonomy

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `gate-error-taxonomy` |
| Type | `Feature / Refactor` |
| Stack | `.NET 10 / ASP.NET Core / NUnit / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/<timestamp>-gate-error-taxonomy` |
| Ticket | `spec-01-unified-tool-runtime` |
| Status | `Done` |

## 1. User Story

**As a** operator and runtime consumer of OpenWebUiCode
**I want** deterministic gate denials to carry precise machine-readable reason codes
**So that** runners, evaluators and future recovery flows can distinguish hook, interceptor, admin-policy, mode and user-permission denials without parsing human-readable text.

**Problem context:**
Approval denials now carry structured reason codes. Other deterministic gate denials still surface only model-visible text in `ToolGateDecision.Output`. These paths are intentional denials, not execution failures, but consumers need a stable machine contract. The unified envelope already knows how to lift safe `errorCode`/`errorRetryable` metadata into `runtime.error`.

## 2. Scope

**In scope:**

- Additive safe error metadata for deterministic gate denials whose cause is proven at the decision point.
- Classification of lifecycle-hook `PreToolUse` block/ask outcomes and `tool.call` interceptor vetoes.
- Classification of admin-policy hard denials, agent-mode ruleset denials, ordered user-permission-rule denials, `external_directory` denials, saved-approval permanent denials and per-tool override denials.
- Focused unit/pipeline tests plus integration evidence through `tool_result.result.runtime.error` where practical.
- Bilingual harness documentation update.

**Out of scope:**

- Approval/approval-preset taxonomy already delivered in the previous slice, except regression coverage.
- `plan_exit`/`ask_user` conversational outcomes.
- Smart judge LLM denials, PR-review scope confinement, sandbox/autonomous denials, schema validation, deferred-tool reissue, executor/MCP/Python errors and builtin self-refusals.
- Changing visible model-facing text, hook/interceptor semantics, policy/rule evaluation order, approval flow, retry behavior, timeout duration, UI, workflows/CI, migrations, env vars, sandbox/outposts/remote execution or ACP.
- Copying hook reasons, policy/rule identifiers, tool arguments, paths, commands, output or secrets into error metadata.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — deterministic gate decision construction in `GateWithInterceptorsAsync`, `GateToolCallAsync`, `PolicyDeniedAsync`, `ApplyPermissionRulesAsync`, `GateExternalPathAsync` and `ApplyUserOverrideAsync`.
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs` — already propagates `ToolGateDecision.Result` for shortcut/denial outcomes; no behavior change expected.
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs` — already lifts safe metadata into `runtime.error`; no behavior change expected.
- `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs` — pipeline metadata propagation regression.
- `tests/OpenWebUI.Api.Tests/AgentModeE2ETests.cs` — existing mode/override integration paths.
- Additional focused tests in `tests/OpenWebUI.Api.Tests/` for hook/interceptor/policy/rule gates where existing fixtures make the path practical.
- `docs/pt/ADE-HARNESS.md` and `docs/en/ADE-HARNESS.md` — operational taxonomy documentation.

**Files to read before implementing:**

- `CLAUDE.md` and `.claude/rules/global-rules.md`
- `src/OpenWebUI.Application/Contracts/ChatRunContracts.cs`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs`
- `tests/OpenWebUI.Api.Tests/AgentModeE2ETests.cs`
- `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs`
- `.specs/SPEC-20261223-approval-error-taxonomy.md` when present, or its archived version after bookkeeping

**Files to create or modify:**

```text
.specs/SPEC-20261223-gate-error-taxonomy.md
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
tests/OpenWebUI.Api.Tests/AgentModeE2ETests.cs
tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs
tests/OpenWebUI.Api.Tests/<focused gate taxonomy test file or existing fixture>
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001 — Metadata segura compartilhada

- **Description:** gate denials devem reutilizar um construtor/ formato comum que produza somente `errorCode` e `errorRetryable` válidos.
- **Rules:** códigos seguem lowercase/digits/underscore, máximo 128 chars; ausência de causa comprovada produz ausência de metadata; nenhum campo extra é adicionado.
- **Input → Output:** causa comprovada → metadata mínima consumível pelo envelope.

### RF-002 — Hooks e interceptors

- **Description:** classificar somente vetos comprovados antes da execução:
  - `PreToolUse` com decisão `Block` ou `Ask` que interrompe a call: `hook_denied`, não retryable;
  - interceptor `tool.call` com veto: `interceptor_denied`, não retryable.
- **Rules:** rewrite/allow continuam sem erro; o nome/reason do hook/interceptor nunca entra na metadata; semantics atuais de `Output` não mudam.
- **Input → Output:** veto comprovado → código seguro no resultado estruturado.

### RF-003 — Policies, modo e regras do usuário

- **Description:** classificar somente denials determinísticas comprovadas:
  - hard deny de admin policy: `admin_policy_denied`, não retryable;
  - ruleset do modo agente (`plan`/`build`/`chat`): `permission_mode_denied`, não retryable;
  - regra ordenada do usuário com efeito `deny`: `permission_rule_denied`, não retryable;
  - regra `external_directory` com efeito `deny`: `external_directory_denied`, não retryable;
  - aprovação salva permanente com decisão `deny`: `saved_approval_denied`, não retryable;
  - override persistente por ferramenta com `deny`: `tool_override_denied`, não retryable.
- **Rules:** `ask`/`prompt`/allow não recebem erro; a ordem de avaliação e os textos visíveis permanecem inalterados; rule IDs, patterns, paths e nomes de policy não entram na metadata.
- **Input → Output:** denial determinística → código seguro no resultado estruturado.

### RF-004 — Envelope e compatibilidade

- **Description:** quando o resultado estruturado passar pelo envelope unificado, `runtime.error` deve expor somente `code` e `retryable`; caminhos legacy sem envelope continuam compatíveis.
- **Rules:** nenhum denial aprovado/executado recebe erro; nenhum código é fabricado para smart judge, PR-review scope, sandbox/autonomous ou builtin refusal nesta fatia.
- **Input → Output:** `ToolGateDecision.Result` → `runtime.error` equivalente.

### RF-005 — Documentação operacional

- **Description:** `docs/pt/ADE-HARNESS.md` e `docs/en/ADE-HARNESS.md` devem documentar os códigos implementados e as categorias ainda não classificadas.
- **Rules:** pt-BR/en-US sincronizados; sem prometer smart judge/PR-review scope/sandbox/builtin refusal.

## 5. API Contract

Não há endpoint novo nem mudança de contrato REST/SSE. A mudança é aditiva no payload estruturado de `tool_result` já emitido pela run.

Exemplo:

```json
{
  "runtime": {
    "error": {
      "code": "admin_policy_denied",
      "retryable": false
    }
  }
}
```

## 6. Acceptance Criteria

- [x] **Given** um hook `PreToolUse` que bloqueia uma call **when** o gate decide **then** o resultado estruturado classifica `hook_denied` sem copiar reason/nome do hook.
- [x] **Given** um interceptor `tool.call` que veta uma call **when** o gate decide **then** o resultado estruturado classifica `interceptor_denied`.
- [x] **Given** admin policy hard-deny **when** o gate decide **then** o resultado estruturado classifica `admin_policy_denied`.
- [x] **Given** uma tool bloqueada pelo modo `plan` **when** o SSE publica `tool_result` **then** o envelope contém `permission_mode_denied` e somente `code`/`retryable`.
- [x] **Given** uma regra ordenada `deny` do usuário **when** o gate decide **then** o resultado estruturado classifica `permission_rule_denied` sem expor pattern/path.
- [x] **Given** `external_directory=deny` **when** uma call sai do workspace **then** o resultado estruturado classifica `external_directory_denied` sem expor o path.
- [x] **Given** saved approval permanente `deny` **when** a mesma call é tentada **then** o resultado estruturado classifica `saved_approval_denied`.
- [x] **Given** override persistente `deny` **when** o SSE publica `tool_result` **then** o envelope contém `tool_override_denied`.
- [x] **Given** allow/ask/prompt ou caminho fora do escopo **when** o resultado é publicado **then** nenhum código novo é fabricado.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| hook rewrite | updatedInput sem block/ask | nenhum erro; args reescritos como hoje |
| interceptor rewrite | arguments rewritten sem veto | nenhum erro |
| regra `ask` | usuário configurou ask | fluxo de aprovação atual sem código gate |
| denial sem proveniência | shortcut arbitrário sem metadata | texto preservado, sem metadata inventada |
| reason/path sensível | motivo contém path/args/secret | metadata continua somente código + boolean |

## 7. Task Plan

- [x] **T1 — Discovery:** mapear todos os construtores de denials determinísticas em `ChatRunExecutor` e fixtures existentes.
- [x] **T2 — Red unit/pipeline:** adicionar testes da metadata/envelope para pelo menos um caminho representativo antes da implementação.
- [x] **T3 — Implementação:** anexar metadata segura aos gates comprovados sem alterar texto/ordem/semantics.
- [x] **T4 — Integração/docs:** ampliar integração mode/override existente e documentar pt/en.
- [x] **T5 — Validation:** build Release `--no-incremental`, testes focados/regressões, guards documentais/SPEC, QA review, PR, CI/Qodana/review, merge verde, validação pós-merge e archival.

**7.1 Validation strategy (.NET):**

- Unit tests for the safe metadata shape and gate classification.
- Integration coverage for mode/override denial and at least one additional practical deterministic gate.
- Existing approval/agent-mode/hook/interceptor regression suites must remain green.
- Full API suite is covered by CI when local full-suite execution is disproportionate on the VM.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; branch + PR.
- Não modificar `.github/workflows/`.
- Não commitar secrets, `.env` ou bases SQLite.
- Comentários e nomes de testes em pt-BR; código/commits em inglês; documentação operacional em pt-BR/en-US.
- Sem supressões, NOSONAR, pragmas ou `ExcludeFromCodeCoverage`.
- Não expandir escopo para smart judge, PR-review scope, sandbox/autonomous ou builtin refusals nesta fatia.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Todos os acceptance criteria cobertos por testes/validação.
- [x] Edge cases tratados.
- [x] Build Release `--no-incremental` limpo e testes focados/regressões verdes.
- [x] Guards `check-spec-status` e `check-docs-parity` verdes.
- [x] Nenhum texto visível, ordem de policy/rule, hook/interceptor semantics, UI, workflow, env var ou migration alterado fora do escopo.
- [x] Metadata não contém reason, policy/rule id, args, paths, comandos, output ou secrets.

**Next action after DoD is complete:** avaliar smart-judge/PR-review-scope taxonomy, canonical execution context ou recovery handles conforme o próximo menor incremento de `spec-01`.

## Delivered

Entregue em [PR #1054](https://github.com/afonsoft/OpenWebUiCode/pull/1054) (`feat: classify deterministic gate denials`, squash merge `ab8c82c2`). Validação local antes do PR: build Release `--no-incremental` limpo e regressão focada 209/209 verde (`AgentLoopAutoChainTests`, `AgentModeE2ETests`, `ProviderServiceTests`). O branch terminou com 26 checks passando, 0 falhas e 2 skips, incluindo `Tests + Coverage Gate (NUnit)` e Qodana limpo; Devin Review reportou ausência de achados. A validação pós-merge final da `main` integrada em `1ddc970ac1dd904fe6f116e0c6e43bd7ba6ec2e3` terminou verde com 26 checks passando, 0 falhas e 1 skip, incluindo testes/cobertura e `Qodana Community for .NET`.

## Open Questions / Pending Ambiguity

- Nenhuma.

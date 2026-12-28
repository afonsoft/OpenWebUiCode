# SPEC-20261223-builtin-policy-error-taxonomy

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `builtin-policy-error-taxonomy` |
| Type | `Feature / Refactor` |
| Stack | `.NET 10 / ASP.NET Core / NUnit / Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798126000-builtin-policy-error-taxonomy` |
| Ticket | `spec-01-unified-tool-runtime` |
| Status | `Done` |

## 1. User Story

**As a** operator and runtime consumer of OpenWebUiCode
**I want** security-policy refusals emitted by builtin tools to carry precise machine-readable reason codes
**So that** runners and evaluators can distinguish policy refusals without parsing human-readable text or scraping unsafe details.

**Problem context:**
Gate, approval, executor, MCP/Python, smart-permission and PR-review-scope denials already expose safe taxonomy. Builtin tools can also refuse execution after the gate, but `BuiltinToolResult.Refused` currently drops the proven cause before the unified envelope is built. A focused set of these refusals has deterministic security/policy causes and can be classified without changing visible behavior.

## 2. Scope

**In scope:**

- Additive safe error metadata propagation from `BuiltinToolResult` through `ToolExecutor` into the unified `tool_result` envelope.
- Classification of proven builtin security/policy refusals:
  - `fetch_url` SSRF/private-address guard;
  - `fetch_url` redirect limit, invalid redirect target and HTTPS→HTTP downgrade;
  - `shell_exec` command-policy forbidden verdicts;
  - `shell_exec` git secret-staging guard;
  - `shell_exec` protected-branch guard;
  - `delivery_scm` facade action outside the delivery cycle;
  - `delivery_validate` custom-command refusal when custom commands are disabled;
  - `delivery_validate` command-policy forbidden verdicts.
- Focused unit tests plus integration/envelope coverage where practical.
- Bilingual harness documentation update.

**Out of scope:**

- Input-validation-only conversational refusals (`plan_exit`, `write_plan`, missing goal run context), general `scm_loop` execution failures, LSP mutation failures, sandbox/autonomous denials, approval/gate/smart/PR-review taxonomy already delivered, schema validation and executor/MCP/Python taxonomy already delivered.
- Changing refusal text, policy rules, command risk classification, redirect behavior, SSRF rules, protected-branch rules, delivery facade semantics, approval flow, retry behavior, UI, workflows/CI, migrations, env vars, sandbox/outposts/remote execution or ACP.
- Copying command text, command risk reasons, URLs, hostnames, redirect targets, paths, branch names, actions, arguments, output or secrets into error metadata.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/ChatTools/IBuiltinChatTool.cs` — `BuiltinToolResult` contract.
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs` — builtin outcome-to-`ToolExecutionOutcome` adaptation.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/FetchUrlBuiltinTool.cs`.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs`.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DeliveryScmBuiltinTool.cs`.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/AgentValidateBuiltinTool.cs`.
- `tests/OpenWebUI.Api.Tests/` — focused builtin/tool-executor/envelope tests.
- `docs/pt/ADE-HARNESS.md` and `docs/en/ADE-HARNESS.md`.

**Files to read before implementing:**

- `CLAUDE.md` and `.claude/rules/global-rules.md`
- `src/OpenWebUI.Infrastructure/ChatTools/IBuiltinChatTool.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/CommandRiskClassifier.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ProtectedBranchGuard.cs`
- the tool files listed above
- existing taxonomy tests in `tests/OpenWebUI.Api.Tests/`

**Files to create or modify:**

```text
.specs/SPEC-20261223-builtin-policy-error-taxonomy.md
src/OpenWebUI.Infrastructure/ChatTools/IBuiltinChatTool.cs
src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/FetchUrlBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/DeliveryScmBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/AgentValidateBuiltinTool.cs
tests/OpenWebUI.Api.Tests/<focused test files>
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001 — Builtin refusal metadata propagation

- **Description:** `BuiltinToolResult` deve poder carregar um código seguro opcional e um booleano retryable; `ToolExecutor` deve propagar essa metadata sem apagar o payload estruturado já existente.
- **Rules:** resultado sem código permanece inalterado; recusas sem código comprovado continuam sem `runtime.error`; o payload legado preserva seus campos; metadata intermediária contém somente `errorCode` e `errorRetryable` além dos campos legados.
- **Input → Output:** refusal builtin classificada → `runtime.error` equivalente no envelope final.

### RF-002 — Fetch URL policy refusals

- **Description:** recusas comprovadas de `fetch_url` devem usar códigos seguros: `ssrf_guard_denied`, `redirect_limit_denied`, `invalid_redirect_denied` ou `tls_downgrade_denied`, todos não retryable para a mesma invocation.
- **Rules:** redirects permitidos e respostas HTTP normais continuam semanticamente iguais; hostname/URL/destino nunca entram na metadata.
- **Input → Output:** decisão de política de rede → código seguro no resultado estruturado.

### RF-003 — Shell git/policy refusals

- **Description:** recusas comprovadas de `shell_exec` devem usar códigos seguros: `shell_command_denied` para verdict `Forbidden` do classifier, `secret_path_denied` para o git secret-staging guard e `protected_branch_denied` para o protected-branch guard; todas não retryable para a mesma invocation.
- **Rules:** comandos permitidos, comandos perigosos que apenas exigem aprovação e execuções fora de repo permanecem semanticamente iguais; comando, motivo, path ou branch nunca entram na metadata.
- **Input → Output:** política shell comprovada → código seguro no resultado estruturado.

### RF-004 — Delivery policy refusals

- **Description:** `delivery_scm` deve classificar ação fora da façade como `delivery_action_denied`; `delivery_validate` deve classificar comando customizado desabilitado como `custom_validation_command_denied` e verdict `Forbidden` do classifier como `shell_command_denied`; todos não retryable para a mesma invocation.
- **Rules:** ações permitidas e validação auto-detectada permanecem semanticamente iguais; nome da ação/comando/motivo nunca entram na metadata.
- **Input → Output:** política delivery comprovada → código seguro no resultado estruturado.

### RF-005 — Envelope e documentação operacional

- **Description:** o envelope final deve expor somente `runtime.error.code` e `runtime.error.retryable`; documentar os novos códigos em pt-BR/en-US.
- **Rules:** não fabricar códigos para recusas fora de escopo; texto visível permanece byte-compatível; paridade documental verde.
- **Input → Output:** metadata intermediária → `runtime.error` equivalente.

## 5. API Contract

Não há endpoint novo nem mudança REST/SSE. A mudança é aditiva no payload estruturado de `tool_result` já emitido pela run e no contrato interno `BuiltinToolResult`.

## 6. Acceptance Criteria

- [x] **Given** `fetch_url` para host bloqueado pelo SSRF guard **when** a tool recusa **then** o envelope classifica `ssrf_guard_denied` sem hostname/URL na metadata.
- [x] **Given** redirect inválido, excesso de redirects ou downgrade HTTPS→HTTP **when** `fetch_url` recusa **then** o envelope classifica respectivamente `invalid_redirect_denied`, `redirect_limit_denied` ou `tls_downgrade_denied`.
- [x] **Given** comando `shell_exec` com verdict `Forbidden` **when** a tool recusa **then** o envelope classifica `shell_command_denied` sem comando/motivo na metadata.
- [x] **Given** `git add/commit` envolvendo arquivo de credenciais **when** o secret-staging guard recusa **then** o envelope classifica `secret_path_denied` sem path na metadata.
- [x] **Given** operação git mutante mirando branch protegida **when** o guard recusa **then** o envelope classifica `protected_branch_denied` sem branch na metadata.
- [x] **Given** ação fora da façade `delivery_scm` **when** a tool recusa **then** o envelope classifica `delivery_action_denied` sem ação na metadata.
- [x] **Given** `delivery_validate` com comando customizado desabilitado **when** a tool recusa **then** o envelope classifica `custom_validation_command_denied`.
- [x] **Given** uma recusa builtin fora do escopo ou sem causa comprovada **when** o envelope serializa **then** nenhum código novo é fabricado.
- [x] **Given** uma tool builtin com payload estruturado existente **when** a recusa é classificada **then** os campos legados do payload permanecem presentes junto da metadata segura.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| redirect chain permitida | redirects dentro do limite e sem downgrade/SSRF | sem erro novo |
| comando perigoso aprovado | verdict `Dangerous`, não `Forbidden` | fluxo atual sem `shell_command_denied` |
| git fora de repo | guard não consegue provar branch/staging | sem classificação nova |
| payload builtin primitivo/nulo | refusal classificada | metadata ainda aparece sem quebrar serialização |

## 7. Task Plan

- [x] **T1 — Red:** adicionar testes focados de propagação e das recusas fetch/shell/delivery antes da implementação.
- [x] **T2 — Implementação:** estender `BuiltinToolResult`, propagar metadata no executor e classificar os pontos comprovados.
- [x] **T3 — Integração/regressão:** cobrir envelope final e rodar regressões focadas existentes.
- [x] **T4 — Docs:** atualizar pt/en e guards.
- [x] **T5 — Validation:** build Release `--no-incremental`, testes focados/regressões, guards, QA review, PR, CI/Qodana/review, merge verde, validação pós-merge e archival.

**7.1 Validation strategy (.NET):**

- Unit tests for metadata merging and individual tool refusals.
- Integration/envelope coverage for at least one builtin refusal path when practical.
- Existing shell/fetch/delivery/secret-file-guard and runtime-envelope regression suites must remain green.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; branch + PR.
- Não modificar `.github/workflows/`.
- Não commitar secrets, `.env` ou bases SQLite.
- Comentários e nomes de testes em pt-BR; código/commits em inglês; documentação operacional em pt-BR/en-US.
- Sem supressões, NOSONAR, pragmas ou `ExcludeFromCodeCoverage`.
- Não expandir escopo para input-validation-only refusals, sandbox/autonomous ou canonical execution context nesta fatia.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Todos os acceptance criteria cobertos por testes/validação.
- [x] Edge cases tratados.
- [x] Build Release `--no-incremental` limpo e testes focados/regressões verdes.
- [x] Guards `check-spec-status` e `check-docs-parity` verdes.
- [x] Nenhum texto visível, política, classificador, redirect/SSRF rule, protected-branch rule, UI, workflow, env var ou migration alterado fora do escopo.
- [x] Metadata não contém comando, motivo, URL, hostname, redirect target, path, branch, action, args, output ou secrets.

**Next action after DoD is complete:** avaliar canonical execution context ou recovery-handle ownership conforme o próximo menor incremento de `spec-01`.

## Delivered

Entregue em [PR #1058](https://github.com/afonsoft/OpenWebUiCode/pull/1058) (`feat: classify builtin policy refusals`, squash merge `db68eb74`). Validação local antes do PR: build Release `--no-incremental` limpo e regressão focada 431/431 verde (`ToolErrorTaxonomyTests`, `BuiltinToolsTests`, `SecretFileGuardTests`, `AutonomousDeliveryTests`, `ScmLoopBuiltinToolTests`, `DevPipelineUnitTests`, `WritePlanTests`). Devin Review reportou ausência de achados; o merge ocorreu com testes/cobertura verdes, mas antes da conclusão do Qodana, que então falhou por 2 warnings em código alterado. O fix-forward [PR #1059](https://github.com/afonsoft/OpenWebUiCode/pull/1059) (`fix: clean up tool executor qodana warnings`, squash merge `1ddc970a`) corrigiu esses 2 warnings e terminou com 26 checks passando, 0 falhas e 2 skips. A validação pós-merge final da `main` integrada em `1ddc970ac1dd904fe6f116e0c6e43bd7ba6ec2e3` terminou verde com 26 checks passando, 0 falhas e 1 skip, incluindo testes/cobertura e `Qodana Community for .NET`.

## Open Questions / Pending Ambiguity

- Nenhuma.

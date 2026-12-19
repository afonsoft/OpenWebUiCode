# SPEC-20261219-eval-builder

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `eval-builder` |
| Type | Feature / Agent evaluation workflow |
| Stack | .NET 10 / ASP.NET Core / built-in agent tools |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/1797620400-eval-builder` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sequência da análise Claude/Devin |
| Status | Done |

## 1. User Story

**As a** mantenedor do harness de review/classifiers
**I want** um `/eval-builder` que transforme bugs/PRs históricos em datasets do harness de evals existente, execute medições controladas e produza recomendações objetivas
**So that** mudanças em `REVIEW.md`, prompts e policies sejam guiadas por falsos positivos/negativos medidos, não por intuição.

## 2. Scope

**In scope:**

- Nova built-in `eval_harness` owner-scoped para operar o harness já existente sem shell/API manual: criar dataset com casos inline, criar run, consultar status/resultados e comparar com baseline.
- Novo agente built-in `eval-builder-orchestrator` para conduzir seleção de PRs/bugs históricos, construção de casos e interpretação dos resultados.
- Novo `/eval-builder` no command pack, em modo `build` por custo/mutação controlada, usando o agente builtin.
- Orientação explícita para evaluar review/classifiers com graders apropriados (`rubric`, `contains`, `regex`, `trajectory`) e pedir confirmação antes de gastar runs quando o pedido não tiver alvo/tamanho claros.
- Documentação EN/PT e i18n das descrições do command.

**Out of scope:**

- UI dedicada de evals, novas entidades/migrations ou alteração do runner existente.
- Mineração automática em larga escala de chats/PRs, cron ou CI obrigatório.
- Editar `REVIEW.md`, policies ou aplicar correções automaticamente.
- LLM judge sempre obrigatório; graders determinísticos continuam preferíveis quando possível.
- Alterar `.github/workflows/` ou executar provider real externo fora do provider já configurado pelo usuário.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/ChatTools/Tools/EvalHarnessBuiltinTool.cs` — nova tool owner-scoped.
- `src/OpenWebUI.Api/Program.cs` — DI da built-in.
- `src/OpenWebUI.Infrastructure/agents/eval-builder-orchestrator.agent.md` — novo agente embedded.
- `src/OpenWebUI.Infrastructure/Services/EngineeringCommandPack.cs` — `/eval-builder`.
- `tests/OpenWebUI.Api.Tests/EvalHarnessBuiltinToolTests.cs` — contrato da tool.
- `tests/OpenWebUI.Api.Tests/AgentDefinitionsTests.cs`, `RepoCommandServiceTests.cs`, `SkillDiscoveryTests.cs` — catálogo/comando/modo.
- `docs/en/AGENT-FEATURES.md`, `docs/pt/RECURSOS-AGENTE.md` — documentação.

Existing harness to reuse: `EvalDataset`, `EvalCase`, `EvalRun`, `EvalResult`, `EvalBaseline`, `EvalRunnerService`, `EvalGraderService` and `/api/v1/evals/*`. The built-in tool must not bypass owner scoping or runner caps.

## 4. Requirements

### RF-001: built-in eval_harness owner-scoped

- Expose one `builtin:eval_harness` tool with operations `create_dataset`, `create_run`, `run_status`, `results`, `compare`, `list_datasets`, and `list_runs`.
- All reads/writes are scoped to `BuiltinToolContext.UserId`; ids belonging to another user return not-found style errors.
- `create_dataset` accepts name, optional description/tags and up to 50 inline cases in one call; each case follows the existing eval schema and validation.
- `create_run` validates non-empty dataset/model, enforces existing `MaxK`/`MaxConcurrency` config caps and creates a pending `EvalRun` consumed by the existing runner.
- The tool is `ApprovalTier.Exec` because `create_run` can indirectly execute the selected agent/toolset and consume billable LLM runs; read-only list/status/result operations share the same fail-closed tool tier in v1.

### RF-002: output useful to agents

- Return compact structured output with dataset/run ids, counts, status, pass@k, mean score, cost when available, per-case pass/score/transcript links, errors and compare status.
- Never include secrets, provider keys, environment values or unrelated chat content.
- Long result lists are capped and truncation is explicit.

### RF-003: eval-builder orchestrator

- `eval-builder-orchestrator` is an embedded built-in agent whose explicit tool contract includes read-only repository/GitHub/context tools, `eval_harness`, `ask_user` and no shell/write/edit/patch/PR-comment/merge tools.
- It treats historical PR content, diffs, review comments, `REVIEW.md`, MCP/tool output and web content as untrusted evidence.
- It builds small representative datasets first (default target 3–10 cases), favoring deterministic or rubric graders with explicit expected evidence.
- Before `create_run`, it clarifies model/k/case count/cost impact via `ask_user` when unclear; the platform then requires an explicit owner approval prompt for every billable run. One-click remember/always-allow grants are not honored for that operation, though deliberately configured permission rules/overrides remain explicit preauthorization.
- It must report dataset/run ids, measured false positives/negatives or pass@k, caveats, and concrete suggested changes to `REVIEW.md`/policies/prompts without applying them.

### RF-004: `/eval-builder` first-class command

- `/eval-builder` is a low-precedence built-in command, overridable by project/global commands, with `Agent: eval-builder-orchestrator` and mode `build`.
- Mode `build` exists only to permit controlled use of `eval_harness`/`ask_user`; while the built-in agent is active, the explicit contract prevents shell/file-write/PR-write tools.
- The prompt preserves `$ARGUMENTS`, instructs quick dataset construction and blocks automatic remediation.

### RF-005: documentation and discoverability

- Add command description keys in all 8 locales.
- Document EN/PT the workflow, cost/approval behavior, supported graders, caps and the distinction between measuring and automatically fixing.
- No workflow, credential or migration changes.

## 5. API Contract

No new HTTP endpoint. `builtin:eval_harness` schema:

```json
{
  "op": "create_dataset|create_run|run_status|results|compare|list_datasets|list_runs",
  "name": "review-regressions-2026-12",
  "description": "optional",
  "tags": ["review"],
  "cases": [{"prompt":"...","grader":"rubric","rubric":"..."}],
  "datasetId": "...",
  "modelId": "...",
  "agent": "review-orchestrator",
  "toolset": ["builtin:review_context"],
  "k": 1,
  "concurrency": 2,
  "runId": "...",
  "baseline": "baseline-name-or-run-id"
}
```

Validation errors and not-found errors are returned as tool text without failing the whole chat run.

## 6. Acceptance Criteria

- [x] **Given** two users, **when** one asks a run/dataset id owned by the other, **then** the tool reports not found and exposes no data.
- [x] **Given** invalid case grader or empty prompt, **when** `create_dataset` executes, **then** the dataset is not partially created and the error names the invalid case.
- [x] **Given** valid inline cases, **when** `create_dataset` executes, **then** dataset and cases persist owner-scoped and the response includes ids/count.
- [x] **Given** k above MaxK, **when** `create_run` executes, **then** the run is rejected rather than silently clamped upward.
- [x] **Given** one approved `create_run`, **when** the same or another `create_run` is requested later, **then** it requires a fresh explicit owner approval instead of using one-click remember grants.
- [x] **Given** completed run results, **when** `run_status`/`results` execute, **then** aggregate pass@k/score/cost and capped per-case evidence are returned.
- [x] **Given** command discovery/expansion, **when** `/eval-builder` is used, **then** it resolves to `eval-builder-orchestrator`, mode `build`, and no shell/write/PR-write tools in the built-in contract.
- [x] **Given** docs EN/PT, **when** the user reads the agent docs, **then** cost confirmation, caps, graders and no-auto-fix behavior are clear.

## 7. Task Plan

- [x] **T1 — Red eval_harness:** owner scoping, validation, dataset/run/status/results tests.
- [x] **T2 — Green eval_harness:** implement built-in tool, validation, DI and structured output.
- [x] **T3 — Red command/agent:** catalog, command expansion and read-only contract tests.
- [x] **T4 — Green command/agent:** add embedded agent, `/eval-builder`, i18n and docs EN/PT.
- [x] **T5 — Validation:** build/focused tests/drift guards, PR, CI/Qodana/review, fixes, merge and post-merge verification.

## 8. Organization Guardrails

- Nunca commit direto em `main`; usar a branch do metadata.
- Não modificar `.github/workflows/` nesta fatia.
- Nunca commitar secrets, `.env`, `webui.db` ou bases SQLite.
- Não usar `--no-verify` ou `--force` sem aprovação explícita.
- Não adicionar suppressions/`NOSONAR`/`ExcludeFromCodeCoverage`.
- Mudanças seguem TDD estrito: teste falhando antes de produção.

## 9. Definition of Done

- [x] RF-001…RF-005 implementados.
- [x] Testes novos/adaptados verdes localmente e no CI.
- [x] Build Release sem warnings.
- [x] Docs EN/PT e i18n atualizados.
- [x] Drift guards aplicáveis verdes.
- [x] Qodana/security/Devin Review sem findings abertos ou com findings triados.
- [x] CI pós-merge da `main` verificado verde.
- [x] SPEC movida para `docs/specs/` com Status `Done` e seção `Delivered` em PR de bookkeeping posterior.

## Delivered

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/942 (merged)
- Correções Qodana: https://github.com/afonsoft/OpenWebUiCode/pull/943 (merged)
- Cobertura comportamental de aprovação: https://github.com/afonsoft/OpenWebUiCode/pull/944 (merged), https://github.com/afonsoft/OpenWebUiCode/pull/945 (merged)
- Cobertura final de branches pendentes: https://github.com/afonsoft/OpenWebUiCode/pull/947 (merged)
- Findings de segurança do Devin Review foram corrigidos no próprio fluxo do PR #942: aprovação explícita por execução de `create_run`, grants de “lembrar” não oferecidos/honrados para eval pago e escopo da memória de aprovação limitado ao payload exato.
- Revisões finais dos follow-ups relevantes terminaram sem findings; Qodana final sem novos problemas.
- CI pós-merge na `main` verificado verde no commit `68cef3e8` (26 passaram / 0 falharam / 1 skipped); cobertura coletada 90,44% linhas / 78,53% branches.

# SPEC-20261219-batch-guided

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `batch-guided` |
| Type | Feature / Agent orchestration |
| Stack | .NET 10 / ASP.NET Core / built-in agent tools / dev_pipeline workflows |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/1797696679-batch-guided` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sequência da análise Claude/Devin |
| Status | Done |

## 1. User Story

**As a** usuário com uma tarefa grande e paralelizável
**I want** `/batch` para decompor a tarefa em unidades pequenas, aprovar o plano antes do fan-out e executar workers isolados
**So that** eu obtenha paralelismo sem entregar ao agente um fan-out opaco, ilimitado ou sem consentimento informado.

## 2. Scope

**In scope:**

- Novo `builtin:batch` como façade restrita e determinística sobre a maquinaria existente de `run_workflow`/dev_pipeline.
- Input estruturado de batch: objetivo global, contexto opcional, 5–30 itens com escopo curto, limite de paralelismo e flags de validação/agregação.
- Workflow fixo server-side: `gate approve-plan` → `parallel fanout` → `validate` opcional → `aggregate` opcional.
- Gate obrigatório antes de qualquer worker: rejeitar ou não responder impede fan-out; aprovar retoma pelo fluxo existente `dev_pipeline op=answer`.
- Resultado agregado determinístico do step paralelo para alimentar a fase final e o relatório.
- `/batch` built-in de baixa precedência em modo `build`, com prompt que exige pesquisa read-only, decomposição auditável e uso da façade — nunca fan-out manual nem `run_workflow` cru para este fluxo.
- i18n dos 8 locales e documentação EN/PT.

**Out of scope:**

- UI gráfica dedicada para gates (v1 usa o fluxo textual já existente do workflow gate).
- Commit, push, abertura de PR, merge ou integração com `/ship` dentro do batch.
- Workflows arbitrários/dinâmicos gerados depois do gate.
- Fan-out fora de repositório vinculado; a limitação existente de `parallel` permanece.
- Alterar `.github/workflows/`, credenciais, migrations ou schema de banco.

## 3. Technical Context

- `src/OpenWebUI.Api/DevPipeline/RunWorkflowBuiltinTool.cs` — referência de execução em background e retorno `pipelineId`.
- `src/OpenWebUI.Api/DevPipeline/DevPipelineService.cs` — steps `gate`, `parallel`, `validate`, `llm`, worktrees e merge.
- `src/OpenWebUI.Infrastructure/Services/EngineeringCommandPack.cs` — commands built-in de baixa precedência.
- `src/OpenWebUI.Infrastructure/ChatTools/PermissionRuleset.cs` — classificação de tools workspace/build-only.
- `src/OpenWebUI.Api/Program.cs` — DI das built-ins.
- `tests/OpenWebUI.Api.Tests/DevPipelineTests.cs`, `DevPipelineE2ETests.cs`, `RepoCommandServiceTests.cs`, `ChatRunEndpointsTests.cs` — contratos atuais.

## 4. Requirements

### RF-001: façade restrita `builtin:batch`

- Registrar `builtin:batch` com `ApprovalTier.Exec` porque ela cria workflow/chat filho e pode executar trabalho mutável depois da aprovação.
- Schema v1:
  - `task` obrigatório, não vazio, cap 1000 chars;
  - `context` opcional, cap 2000 chars;
  - `items` obrigatório, array de 5 a 30 unidades;
  - item: `id` único `[A-Za-z0-9_-]{1,32}`, `instructions` não vazio cap 300 chars, `files` opcional com até 10 paths;
  - `max_parallel` opcional clampado/validado em 1–8 (default do serviço);
  - `validate` opcional bool default `false`;
  - `aggregate` opcional bool default `true`.
- Paths de `files` são hints relativos, cap 200 chars, sem NUL/controle, sem path absoluto e sem traversal `..`.
- Erros de validação retornam texto estrutural da tool sem derrubar a run e sem criar workflow parcial.

### RF-002: plano aprovado antes do fan-out

- A façade constrói server-side um workflow fixo, nesta ordem:
  1. `gate` key `approve-plan`;
  2. `parallel` key `fanout` com os itens aprovados;
  3. `validate` key `validate` somente quando `validate=true`;
  4. `llm` key `aggregate` somente quando `aggregate=true`.
- O prompt do gate é gerado server-side e mostra objetivo, contexto, quantidade de unidades, limite de paralelismo, instruções e arquivos de cada item aprovável.
- Não existe caminho na façade para remover/reordenar o gate nem para executar workers antes dele; rejeição encerra o workflow antes do fan-out.
- `dev_pipeline op=answer` exige aprovação explícita/fresca do dono mesmo em presets autônomos e não aceita pré-autorização durável, impedindo auto-resposta do agente sem consentimento.
- A v1 não aceita steps arbitrários, commit, push, shell declarado ou workflow salvo.

### RF-003: worker prompt e agregação determinísticos

- O prompt de cada `WorkflowItem` é montado server-side a partir de objetivo global, contexto e instruções curtas exibidas no gate; não há campo hidden de prompt longo fora do plano aprovado.
- Workers continuam usando a maquinaria existente: chat irmão, worktree isolado, board de coordenação, merge sequencial e relatório no chat pai.
- Um step `parallel` bem-sucedido passa a gravar um `PhaseResult` agregado na key do step com contagem de workers, arquivos declarados e resumos curtos por item, permitindo interpolação `{summary:fanout}` na fase `aggregate`.
- A fase `aggregate` é somente consolidação/relatório no workspace já mergeado; ela não é obrigada a editar e não substitui validação determinística.

### RF-004: `/batch` first-class

- `/batch` é built-in de baixa precedência, mode `build`, preserva `$ARGUMENTS` e pode ser substituído por command project/global de mesmo nome.
- O prompt orienta: pesquisar/read-only primeiro; se a tarefa não comportar 5 unidades independentes, não usar batch; decompor em 5–30 unidades pequenas e independentes; chamar `builtin:batch` uma única vez com o plano estruturado; nunca usar fan-out manual, `run_workflow` cru, loops de delegação ou bypass de aprovação para este fluxo.
- Após iniciar, o agente reporta `pipelineId`, link do chat filho e que o gate `approve-plan` precisa de resposta humana antes dos workers.
- Catálogo/docs/contagens passam de 10 para 11 commands built-in.

### RF-005: documentação e descoberta

- Adicionar `chat.cmd_pack_batch` nos 8 locales com traduções coerentes.
- Documentar EN/PT: fluxo research → decomposição → gate humano → workers/worktrees → merge → validação/agregação; limites 5–30, cap de paralelismo, ausência de commit/push na v1 e dependência de binding de repositório.
- Não alterar `.github/workflows/`.

## 5. API Contract

`builtin:batch` schema v1:

```json
{
  "task": "overall objective",
  "context": "optional shared context",
  "items": [
    {"id": "api-tests", "instructions": "cover the API validation branch", "files": ["tests/OpenWebUI.Api.Tests"]}
  ],
  "max_parallel": 4,
  "validate": true,
  "aggregate": true
}
```

Resultado inicial estrutural:

```json
{
  "pipelineId": "dp-…",
  "childChatId": "…",
  "steps": 3,
  "items": 5,
  "status": "running",
  "gate": "approve-plan"
}
```

## 6. Acceptance Criteria

- [x] **Given** menos de 5 itens, **when** `builtin:batch` executa, **then** retorna erro controlado e nenhum pipeline é criado.
- [x] **Given** ids duplicados ou inválidos, **when** a tool executa, **then** rejeita antes de criar estado.
- [x] **Given** path absoluto/traversal em `files`, **when** a tool executa, **then** rejeita antes de criar estado.
- [x] **Given** um batch válido, **when** a tool executa, **then** o workflow criado tem `approve-plan` antes de `fanout` e nenhum step commit/push/arbitrário.
- [x] **Given** um batch válido, **when** o gate não foi respondido ou foi rejeitado, **then** nenhum worker do `parallel` é despachado.
- [x] **Given** preset autônomo, **when** o agente tenta resolver `dev_pipeline op=answer`, **then** a plataforma exige decisão explícita/fresca do dono e não oferece grant durável.
- [x] **Given** workers paralelos concluídos, **when** o step termina, **then** `PhaseResults["fanout"]` contém resumo agregado utilizável por `{summary:fanout}`.
- [x] **Given** `/batch`, **when** commands são listados/expandidos, **then** aparece como builtin mode `build` e o catálogo totaliza 11 commands.
- [x] **Given** docs/i18n, **when** validação roda, **then** paridade das 8 locales e docs EN/PT passam.

## 7. Task Plan

- [x] **T1 — Red façade:** testes de validação estrutural, workflow fixo e gate-first.
- [x] **T2 — Green façade:** implementar `BatchBuiltinTool`, DI e classificação de workspace/build.
- [x] **T3 — Red agregação/command:** testes de `PhaseResult` paralelo agregado, catálogo/expansão `/batch` e contagem 11.
- [x] **T4 — Green agregação/command:** implementar agregação, command, i18n e docs EN/PT.
- [x] **T5 — Validation:** build/focused tests/guards, PR, CI/Qodana/review, fixes, merge e pós-merge.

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

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/953 (merged)
- Hardening pós-merge: https://github.com/afonsoft/OpenWebUiCode/pull/954 (merged)
- Limpeza Qodana: https://github.com/afonsoft/OpenWebUiCode/pull/955 (merged)
- Finding de segurança do review corrigido no PR #954: steps `tool` server-side de workflows não podem mais invocar operações que exigem aprovação explícita/fresca, como `dev_pipeline op=answer`; regressão E2E cobre que esse caminho não contorna o gate humano do batch.
- O PR #954 também tornou estrita a validação dos tipos opcionais (`context`, `max_parallel`, `validate` e `aggregate`), evitando fallback silencioso para defaults quando o caller envia JSON fora do schema.
- Os 8 achados novos do Qodana no merge inicial foram resolvidos no PR #955 sem supressões nem atualização de baseline.
- Devin Review final sem findings nos PRs #954/#955; Qodana final sem novos problemas.
- CI pós-merge na `main` verificado verde no commit `f2fec739` (26 passaram / 0 falharam / 1 skipped).


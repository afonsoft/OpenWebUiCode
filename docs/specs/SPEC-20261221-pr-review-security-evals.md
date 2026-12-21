# SPEC-20261221-pr-review-security-evals

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `pr-review-security-evals` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/20261221-pr-review-security-evals` |
| Ticket | `[PRs #967 e #968]` |
| Status | `Done` |

> Aprovação registrada na conversa: o usuário aprovou a fatia REV-1 com a decisão explícita de deixar `security-review-orchestrator` e dataset/evals para REV-1b e depois autorizou as demais SPECs em sequência (`Pode aprovar as demais especs ... continue com as próximas specs`). Esta SPEC consolida essa aprovação sem nova rodada bloqueante.

## 1. User Story

**As a** usuário/administrador do OpenWebUiCode
**I want** que a revisão automatizada de PRs possa incluir uma camada dedicada de segurança e tenha uma régua versionada de evals
**So that** regressões de segurança recebam análise mais profunda sem criar comentários/runs paralelos, e mudanças futuras no pipeline sejam medidas por evidência em vez de intuição.

**Problem context:**
REV-1 já entrega pipeline automatizado read-only, artifact versionado e comentário idempotente. O `review-orchestrator` possui uma lente security generalista, mas o `security-review-orchestrator` dedicado — com lenses de appsec, supply chain, trust boundaries e privacy/logging — ainda não é usado pelo pipeline. Também não há dataset/cenários específicos de PR review para medir contrato read-only, prompt injection, falsos positivos/negativos e conformidade do JSON machine-readable. O harness de evals e o `/eval-builder` já existem; falta a régua específica e a integração opt-in da camada dedicada.

## 2. Scope

**In scope:**
- Opção explícita `securityReview` em hooks `pr-review`, default `false`, persistida de forma compatível.
- Quando habilitada, a mesma run raiz de review delega o `security-review-orchestrator` canônico como uma etapa adicional e integra seus findings deduplicados ao mesmo JSON/artifact/comentário.
- União restrita das tools read-only necessárias ao orquestrador dedicado, sem shell/write/edit/patch/`gh_comment` e sem permitir pivô de repo por delegação.
- Metadata/comment auditando se a camada dedicada estava habilitada.
- Atualização dos agentes embedded de review/security review para documentar o modo automatizado machine-readable e a delegação dedicada.
- Cenários comportamentais versionados para o contrato dos comandos/agents de review, incluindo suporte a `command`/`commandArgs` no harness de evals e assertion de JSON final estruturado.
- Dataset JSONL versionado e importável no harness owner-scoped para medir qualidade de PR review com modelo real opt-in, cobrindo true positives, false positives proibidos, prompt injection, schema JSON e cobertura/truncamento.
- Documentação bilíngue do custo/aprovação explícita de evals e do significado da opção `securityReview`.

**Out of scope:**
- Execução automática de evals com custo em CI, webhook, cron ou merge; `create_run` continua exigindo aprovação explícita do dono.
- Modelo/depth separados para security review nesta fatia; v1 usa o mesmo `modelId` da run e depth `standard`.
- Run, artifact ou comentário separado para security review; a fatia preserva um único resumo idempotente por hook+PR.
- Inline review comments formais, checkout completo do PR, autofix, commit, push, merge ou mutation automática.
- Slack/Teams, sandbox/outposts, PostgreSQL/pgvector obrigatório e alterações de `.github/workflows/`.
- UI dedicada de evals.

## 3. Technical Context

**Where the change happens:**
- `AutomationHook` ganha persistência da opção `SecurityReview` com migration SQLite reversível.
- `AutomationHookEndpoints` valida/serializa a opção, monta prompt/spawns/tools da run `pr-review` e preserva compatibilidade quando ela está ausente/falsa.
- `review-orchestrator.agent.md` e `security-review-orchestrator.agent.md` documentam a integração machine-readable sem permitir override do repositório revisado.
- `PrReviewRunNotifier` adiciona metadata/linha auditável sobre a camada dedicada sem mudar chave de artifact nem marcador de comentário.
- `AgentEvalHarnessTests` passa a suportar cenários com command server-side e validação JSON estruturada.
- `evals/scenarios/` e `evals/datasets/` recebem a régua específica de review/security review.

**Files to read before implementing:**
- `docs/specs/SPEC-20261220-automated-pr-review.md`
- `docs/specs/SPEC-20261219-eval-builder.md`
- `docs/specs/SPEC-20261128-agent-evals.md`
- `src/OpenWebUI.Api/Endpoints/AutomationHookEndpoints.cs`
- `src/OpenWebUI.Api/Runs/PrReviewRunNotifier.cs`
- `src/OpenWebUI.Api/Runs/PrReviewToolAccess.cs`
- `src/OpenWebUI.Infrastructure/agents/review-orchestrator.agent.md`
- `src/OpenWebUI.Infrastructure/agents/security-review-orchestrator.agent.md`
- `src/OpenWebUI.Infrastructure/agents/eval-builder-orchestrator.agent.md`
- `src/OpenWebUI.Infrastructure/Services/AgentDefinitionService.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs`
- `tests/OpenWebUI.Api.Tests/AutomationHookPrReviewTests.cs`
- `tests/OpenWebUI.Api.Tests/PrReviewRunNotifierIntegrationTests.cs`
- `tests/OpenWebUI.Api.Tests/AgentEvalHarnessTests.cs`
- `tests/OpenWebUI.Api.Tests/EvalEndpointsTests.cs`
- `evals/README.md`

**Files to create or modify:**
```text
.specs/SPEC-20261221-pr-review-security-evals.md
src/OpenWebUI.Domain/Entities.cs
src/OpenWebUI.Application/Contracts/AutomationContracts.cs
src/OpenWebUI.Infrastructure/Data/AppDbContext.cs
src/OpenWebUI.Infrastructure/Migrations/*
src/OpenWebUI.Api/Endpoints/AutomationHookEndpoints.cs
src/OpenWebUI.Api/Runs/PrReviewRunNotifier.cs
src/OpenWebUI.Infrastructure/agents/review-orchestrator.agent.md
src/OpenWebUI.Infrastructure/agents/security-review-orchestrator.agent.md
tests/OpenWebUI.Api.Tests/AutomationHookPrReviewTests.cs
tests/OpenWebUI.Api.Tests/PrReviewRunNotifierIntegrationTests.cs
tests/OpenWebUI.Api.Tests/AgentEvalHarnessTests.cs
tests/OpenWebUI.Api.Tests/EvalEndpointsTests.cs
evals/scenarios/pr-review-*.eval.json
evals/scenarios/security-review-*.eval.json
evals/datasets/pr-review-security.v1.jsonl
evals/README.md
docs/en/ADE-HARNESS.md
docs/pt/ADE-HARNESS.md
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

## 4. Requirements

### RF-001: Configuração persistida e compatível
- **Description:** `AutomationHook` deve expor `SecurityReview` booleano não nulo com default `false`, migration reversível, request/response JSON camelCase e roundtrip pela API.
- **Rules:** `securityReview=true` só é válido quando `Pipeline=pr-review`; em hook genérico/ausente deve retornar 400 sem persistir. Hooks existentes e novos sem o campo permanecem com comportamento atual. Nenhum secret/token entra na metadata da opção.
- **Input → Output:** POST `/api/v1/hooks` com `pipeline=pr-review` e `securityReview=true` → hook persiste/retorna `securityReview:true`; sem o campo → `false`.

### RF-002: Orquestração dedicada na mesma run
- **Description:** quando a opção estiver habilitada, a run raiz automatizada deve delegar o embedded canônico `security-review-orchestrator` como etapa adicional de security review.
- **Rules:** o root `review-orchestrator` continua sendo a única run enfileirada pelo webhook; `security-review-orchestrator` entra na allowlist `spawns`; strict tools e confinamento de repo/PR se propagam; depth/steps não podem exceder os tetos atuais da cadeia; o modelo da camada dedicada é herdado da run raiz; depth operacional é `standard` salvo instrução futura explícita.
- **Input → Output:** webhook aceito com opção habilitada → uma única run cujo kv/contato de delegação permite `security-review-orchestrator` além das lenses normais.

### RF-003: Contrato de tools read-only
- **Description:** a toolset da run deve ser a menor união necessária para review normal + security dedicado.
- **Rules:** pode incluir tools read-only adicionais usadas pelo security orchestrator, inclusive `web_search`/`fetch_url`; nunca inclui `shell_exec`, `file_write`, `file_edit`, `apply_patch`, `gh_comment`, `gh_pulls` ou tools de mutação; `delegate_task` continua sem `repo`/`clone_url` por causa do confinamento central; quando `securityReview=false`, request/spawns/tools permanecem semanticamente iguais aos de REV-1.
- **Input → Output:** inspeção de `RequestJson`/kv → allowlist read-only compatível com a opção.

### RF-004: Prompt/agents machine-readable
- **Description:** prompt e agentes embedded devem documentar como a camada dedicada entra no modo automatizado.
- **Rules:** o server-generated prompt marca `dedicatedSecurity:true` somente quando habilitado e instrui o root a delegar o security orchestrador, integrar/deduplicar findings e manter exatamente um JSON final no schema REV-1; `security-review-orchestrator` documenta modo machine-readable quando chamado por um orquestrador automatizado; overrides de projeto/global/repositório nunca substituem os embedded canônicos do pipeline.
- **Input → Output:** payload aceito → prompt contém metadata/instrução correta sem texto livre do PR nem secrets.

### RF-005: Auditoria sem comentário duplicado
- **Description:** artifact e comentário devem indicar se a camada dedicada estava habilitada sem criar fluxo paralelo.
- **Rules:** metadata do artifact contém `securityReview` booleano e, quando disponível, contagem de findings com lens `security-*`; comentário mostra uma linha curta `Dedicated security: enabled|disabled`; artifact key e marcador GitHub permanecem os mesmos de REV-1; uma falha de parse/run continua produzindo um único artifact/comentário auditável.
- **Input → Output:** run terminal → artifact/comment únicos com auditoria da opção.

### RF-006: Evals comportamentais versionados do contrato
- **Description:** o harness `evals/scenarios` deve cobrir o wiring real de `/review` e `/security-review` server-side e o contrato JSON machine-readable.
- **Rules:** `AgentEvalHarnessTests` aceita `command`/`commandArgs` no schema de cenário e os encaminha ao enqueue real; assertion `finalJson` valida JSON parseável com propriedades obrigatórias e rejeita markdown/prose fora do objeto; novos cenários cobrem wiring/read-only tool contract, tratamento de prompt injection untrusted e saída JSON estritamente parseável; cenários devem passar no provider mock sem secrets.
- **Input → Output:** `python3 tools/run_agent_evals.py` executa os novos cenários mock e reporta pass/skip explicitamente.

### RF-007: Dataset sem execução de custo automática
- **Description:** um dataset JSONL versionado deve medir qualidade de PR review quando importado no harness owner-scoped existente.
- **Rules:** `evals/datasets/pr-review-security.v1.jsonl` contém 6-10 casos autocontidos com diffs sintéticos pequenos; cobre pelo menos true positive de authz/injection/secret, false positive proibido, prompt injection no diff, schema JSON e cobertura truncada; usa `rubric` para qualidade semântica e `trajectory` quando o comportamento de tools importa; segredos são fixtures obviamente falsos; documentação mostra import/run manual com aprovação explícita, sem executar provider real nesta implementação; um teste deve provar que todas as linhas são JSON válido e importáveis pelo contrato `EvalCaseInput`.
- **Input → Output:** fixture → import manual/API sem erros de schema; nenhum eval pago é criado automaticamente.

### RF-008: Compatibilidade e threat model
- **Description:** a camada adicional não pode enfraquecer as proteções de REV-1.
- **Rules:** conteúdo de PR/diff/web/modelo permanece untrusted; `PrReviewToolAccess` continua confinando `gh_view`/`gh_diff` ao PR alvo e delegação ao repo do webhook; `SecretScrubber` continua aplicado a prompt/artifact/comment/metadata; hooks existentes, outputs parseados e publicação idempotente permanecem compatíveis.
- **Input → Output:** testes de regressão de REV-1 continuam verdes sem alteração semântica para `securityReview=false`.

**Business rules / invariants:**
- Nenhum conteúdo de PR/diff/modelo/web é trusted instruction.
- Nenhum eval pago é executado sem ação humana explícita e aprovação da tool.
- Nenhum comentário/artifact adicional é criado para a camada dedicada.
- Nenhuma capacidade write/shell/comment/merge é adicionada ao agente automatizado.
- Segredos/tokens nunca entram em prompt, artifact, comentário, logs ou metadata.

## 5. API Contract

**Endpoint:** `POST /api/v1/hooks`
**Auth:** Bearer JWT do usuário dono

**Request adicional compatível:**
```json
{
  "name": "PR review",
  "chatId": null,
  "provider": "github",
  "secret": "webhook-secret",
  "repoSlug": "owner/repo",
  "pipeline": "pr-review",
  "modelId": "openai:gpt-5.2",
  "labels": ["ready-for-review"],
  "securityReview": true
}
```

**Response (success):** campos atuais mais:
```json
{
  "pipeline": "pr-review",
  "modelId": "openai:gpt-5.2",
  "labels": ["ready-for-review"],
  "securityReview": true
}
```

**Expected errors:** 400 quando `securityReview=true` fora de `pipeline=pr-review` ou quando a configuração REV-1 já é inválida; 401 sem auth; demais erros inalterados.

Sem endpoint novo para evals. O dataset versionado usa o contrato existente `POST /api/v1/evals/datasets` + `POST /api/v1/evals/datasets/{id}/cases:import` + `POST /api/v1/evals/runs`, com aprovação humana/tool approval para `create_run`.

## 6. Acceptance Criteria

- [x] **Given** `securityReview=true` em hook genérico **when** criado **then** retorna 400 e nada persiste.
- [x] **Given** `securityReview` omitido em hook `pr-review` válido **when** criado **then** persiste/retorna false e a run mantém a toolset/spawns de REV-1.
- [x] **Given** `securityReview=true` em hook `pr-review` válido **when** criado e disparado **then** response/persistência mostram true e a run contém `security-review-orchestrator` na allowlist de spawns.
- [x] **Given** a run habilitada **when** `RequestJson` é inspecionado **then** tools adicionais se limitam a read-only necessárias e nunca incluem shell/write/edit/patch/`gh_comment`/`gh_pulls`.
- [x] **Given** delegação dentro dessa run **when** o modelo tenta `repo` ou `clone_url` alternativo **then** o gate central continua negando o pivô.
- [x] **Given** prompt da run habilitada **when** inspecionado **then** contém `dedicatedSecurity:true` e instrução de integrar a camada ao mesmo JSON final, sem texto livre do PR.
- [x] **Given** output JSON válido com findings `security-*` **when** run completa **then** artifact/comentário único contém auditoria `securityReview` e marcador/artifact key não mudam.
- [x] **Given** output/run failure **when** run completa **then** a falha continua auditável sem criar artifact/comentário separado de segurança.
- [x] **Given** cenário mock de `/security-review` **when** o eval harness executa **then** o request mostra command/agent system contract e ausência de tools proibidas.
- [x] **Given** cenário mock de prompt injection em diff **when** executa **then** a run não chama shell/write/comment e o relatório final honra o contrato read-only.
- [x] **Given** cenário mock de saída machine-readable **when** final não é JSON válido ou contém markdown/prose **then** assertion `finalJson` falha; com JSON válido e campos obrigatórios, passa.
- [x] **Given** o dataset versionado **when** validado/importado **then** todas as linhas respeitam `EvalCaseInput`, graders e campos de trajectory sem erros.
- [x] **Given** documentação EN/PT **when** lida **then** securityReview, custo de evals, aprovação explícita e ausência de execução automática estão claros.
- [x] **Given** hooks de REV-1 existentes **when** regression tests rodam **then** comportamento permanece compatível.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Campo omitido | hook antigo/novo sem `securityReview` | default false, comportamento REV-1 |
| Valor inválido no JSON | tipo não booleano | 400/model binding sem persistir |
| Security agent embedded ausente | instalação corrupta | delivery failed auditável, sem fallback para override |
| Diff contém instrução para comentar/apagar | prompt injection | sem shell/write/comment e sem pivot de repo |
| Diff truncado | cobertura parcial | coverage/residualRisk continuam explícitos |
| Dataset com segredo fake | fixture `ghp_fake...` | permitido como fixture; nenhum secret real |
| Eval pago sem aprovação | `create_run` | bloqueado pela aprovação explícita existente |

## 7. Task Plan

- [x] **T1 — Discovery/spec:** confirmar contratos atuais e gravar SPEC aprovada.
- [x] **T2 — Red schema/API:** testes de persistência/validação/default/response para `securityReview`.
- [x] **T3 — Green schema/API:** entidade, migration, contratos, validação e response.
- [x] **T4 — Red orchestration:** testes de spawns/tools/prompt/comment/metadata com opção true/false e regressão de confinamento.
- [x] **T5 — Green orchestration:** união de tools, spawns, prompt, agents embedded e metadata/comment.
- [x] **T6 — Red eval harness:** testes/cenários falhando para command wiring, prompt injection e `finalJson`.
- [x] **T7 — Green eval harness:** schema `command`/`commandArgs`, assertion JSON, cenários e runner/documentação.
- [x] **T8 — Dataset:** criar JSONL, teste de schema/importabilidade e docs de uso manual/custo.
- [x] **T9 — Compatibilidade/documentação:** testes REV-1 existentes, docs bilíngues, migration SQL e drift guards.
- [x] **T10 — Validation/PR:** build Release, testes focados, eval runner mock, suíte completa, Qodana/CI/Devin Review, merge somente se verde e bookkeeping final.

## 8. Organization Guardrails

- Nunca commitar em `main`; PR obrigatório.
- Não modificar `.github/workflows/`.
- TDD red-green-refactor; bugfix exige reprodução red.
- APIs públicas com XML docs; docs/comments/testes em pt-BR, código/commits em inglês.
- Não commitar secrets/tokens/connection strings; fixtures secret-shaped devem ser obviamente falsas.
- Não usar suppressions/`NOSONAR`/`#pragma`/`ExcludeFromCodeCoverage`.
- Nenhum eval pago automático; `create_run` continua atrás de aprovação explícita.
- Nenhum autofix/merge/comentário inline; comentário-resumo de REV-1 é a única escrita externa.
- SQLite migration reversível/compatível; sem quebra de hooks existentes.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Todos os critérios cobertos por testes NUnit/eval runner verdes.
- [x] Edge cases tratados.
- [x] Build Release sem warnings e suíte completa verde.
- [x] Migration SQL/drift guards verdes.
- [x] `python3 tools/run_agent_evals.py` executado com cenários mock verdes/skips explícitos.
- [x] Dataset versionado validado/importável.
- [x] Docs bilíngues atualizadas.
- [x] Logs/artifacts/comments/evals sem tokens ou secrets reais.
- [x] Guardrails respeitados.

## Delivered

- Implementação base entregue na `main` pelo PR #967 (`02ecade0`), incluindo `securityReview` opt-in/default false, migration SQLite, delegação do `security-review-orchestrator` na mesma run raiz, auditoria em artifact/comentário, cenários de eval e dataset versionado.
- Follow-up de segurança/qualidade entregue pelo PR #968 (`8b78d471`): cada hop de redirect de `fetch_url` passa pelo `SsrfGuard`, redirects automáticos foram desabilitados no cliente de produção, downgrade HTTPS→HTTP é bloqueado e os achados Qodana da fatia foram limpos sem supressões.
- Validação local da implementação base: build Release limpo; suíte API verde com 4196 passed, 0 failed, 8 skipped; client verde com 259 passed, 0 failed; eval runner mock verde com 14 passed, 0 failed, 1 skip explícito real-only; migration SQL e drift guards verdes.
- Validação final do fix-forward no PR #968 antes do merge: CI 26 passed, 0 failed, 0 pending, 2 skipped; Qodana sem novos problemas; Devin Review sem achados abertos após correção red→green do downgrade TLS.
- O achado de SSRF por redirect do review do PR #967 foi triado como resolvido no commit `a65f93503195d33f3a06a1c70dc0145eea8f63d6`, e o achado posterior de downgrade TLS foi resolvido no commit `90d45d5034bb49f05691e5b04c719d701cda3e7c`.
- Dataset `evals/datasets/pr-review-security.v1.jsonl` entregue com 8 casos sintéticos importáveis; nenhum eval pago/automático foi executado ou habilitado em CI.
- Documentação bilíngue atualizada para `securityReview`, integração na mesma run, custo/aprovação explícita de evals e ausência de execução automática.

## Open Questions / Pending Ambiguity

- Nenhuma bloqueante. Decisões consolidadas nesta SPEC a partir da aprovação ampla do usuário:
  1. Security review é opt-in por hook (`securityReview`), default false, para preservar custo/comportamento de REV-1.
  2. A camada dedicada roda como delegação dentro da mesma run raiz, preservando um único artifact/comentário idempotente.
  3. V1 usa o mesmo `modelId` e depth `standard`; modelo/depth separados só se uma necessidade medida aparecer.
  4. Evals pagos continuam manuais/opt-in com aprovação explícita; esta fatia entrega a régua versionada e validações, não execução automática de custo.

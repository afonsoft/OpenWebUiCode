# SPEC-20261220-automated-pr-review

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `automated-pr-review` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/20261220-automated-pr-review` |
| Ticket | `[PRs #963, #964 e #965]` |
| Status | `Done` |

## 1. User Story

**As a** usuário/administrador do OpenWebUiCode
**I want** que PRs configurados no GitHub sejam revisados automaticamente por uma run read-only
**So that** findings verificados cheguem ao PR e ao histórico de artifacts sem comando manual e sem risco de mutação automática.

**Problem context:**
O produto já possui `review-orchestrator`, tools GitHub read-only, webhook HMAC/idempotente, runs duráveis e RunArtifacts versionados, mas não há pipeline que una essas peças. Hoje a revisão depende de comando manual e o webhook genérico não entende `pull_request`, não aplica contrato read-only e não publica resultado idempotente.

## 2. Scope

**In scope:**
- Pipeline `pr-review` opt-in nos webhooks existentes para eventos GitHub `pull_request` nas ações `opened`, `synchronize` e `reopened`.
- Filtro por repo configurado e, opcionalmente, por labels do PR.
- Execução read-only do `review-orchestrator` canônico com tools explícitas e constraints de subagentes/steps.
- Persistência de RunArtifact versionado com findings estruturados, severidade, regression/pre-existing, cobertura e hashes base/head/diff.
- Comentário único de resumo no PR, atualizado por marcador estável, sem spam a cada push.
- Auditoria de payload nas deliveries e estado auditável de falhas de modelo/GitHub/parse.
- Proteção contra prompt injection na renderização do comentário e no armazenamento do artifact.

**Out of scope:**
- Inline review comments formais do GitHub.
- Autofix, commit, push, merge ou alteração de código.
- Execução de shell ou uso de `gh_comment` pelo agente.
- Checkout completo do PR/worktree por evento nesta fatia; a cobertura por diff truncado deve ser reportada.
- Execução automática do `security-review-orchestrator` já existente e dataset/evals de review (fatia seguinte antes de ampliar automação).
- Slack/Teams, sandbox/outposts, PostgreSQL e alterações de workflows GitHub.

## 3. Technical Context

**Where the change happens:**
- API: CRUD/fire de webhooks em `AutomationHookEndpoints`.
- Domain/persistence: `AutomationHook` e `AutomationHookDelivery` ganham metadados explícitos de pipeline.
- Runs: o enqueue passa a montar `ChatCompletionRequest` com system prompt canônico, `ToolIds` read-only e params/kv de constraints.
- Completion: um `IChatRunNotifier` especializado detecta runs de PR review por kv, valida o output, grava artifact e publica/atualiza comentário.
- Integração: `GitHubService` ganha list/update de issue comments para upsert idempotente.

**Files to read before implementing:**
- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `src/OpenWebUI.Api/Endpoints/AutomationHookEndpoints.cs`
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Api/Runs/ChatRunDispatcher.cs`
- `src/OpenWebUI.Infrastructure/agents/review-orchestrator.agent.md`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/GhBuiltinTools.cs`
- `src/OpenWebUI.Infrastructure/Services/GitHubService.cs`
- `src/OpenWebUI.Infrastructure/Services/RunArtifactService.cs`
- `src/OpenWebUI.Infrastructure/Services/WorkspaceRepoService.cs`
- `tests/OpenWebUI.Api.Tests/AutomationHookV2Tests.cs`

**Files to create or modify:**
```text
.specs/SPEC-20261220-automated-pr-review.md
src/OpenWebUI.Domain/Entities.cs
src/OpenWebUI.Application/Contracts/AutomationContracts.cs
src/OpenWebUI.Infrastructure/Data/AppDbContext.cs
src/OpenWebUI.Infrastructure/Migrations/*
src/OpenWebUI.Api/Endpoints/AutomationHookEndpoints.cs
src/OpenWebUI.Api/Runs/PrReviewRunNotifier.cs
src/OpenWebUI.Api/Program.cs
src/OpenWebUI.Infrastructure/Services/GitHubService.cs
src/OpenWebUI.Infrastructure/Services/AgentDefinitionService.cs
src/OpenWebUI.Infrastructure/Services/WorkspaceRepoService.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/GhBuiltinTools.cs
src/OpenWebUI.Infrastructure/agents/review-orchestrator.agent.md
tests/OpenWebUI.Api.Tests/AutomationHookPrReviewTests.cs
tests/OpenWebUI.Api.Tests/PrReviewRunNotifierTests.cs
tests/OpenWebUI.Api.Tests/GitHubWorkspaceTests.cs
docs/en/ADE-HARNESS.md
docs/pt/ADE-HARNESS.md
```

## 4. Requirements

### RF-001: Configuração explícita do pipeline
- **Description:** `AutomationHook` deve suportar `Pipeline` opcional (`null` = comportamento genérico atual; `pr-review` = pipeline automatizado), `ModelId` e `LabelsJson`.
- **Rules:** `pr-review` exige provider `github`, secret HMAC não vazio, `RepoSlug` válido `owner/repo` e `ModelId` não vazio; `chatId` deve ser nulo para o servidor criar um chat dedicado isolado; events deve ser ausente (o servidor grava `pull_request`) ou exatamente `pull_request`; `PromptTemplate`, `PersonaId` e `AgentMode` são rejeitados porque o pipeline controla prompt/contrato.
- **Input → Output:** POST `/api/v1/hooks` com pipeline válido → hook persistido e response incluindo pipeline/modelo; inválido → 400 sem persistir.

### RF-002: Interpretação segura do evento `pull_request`
- **Description:** O disparo deve extrair metadados estruturados do payload GitHub.
- **Rules:** somente ações `opened`, `synchronize`, `reopened` disparam run; outras ações são `filtered`; payload malformado/sem campos obrigatórios vira delivery `rejected` + 422; repository do payload diferente do configurado é `filtered`; labels configuradas exigem interseção case-insensitive com labels do payload; número inteiro positivo, SHAs hexadecimais e refs simples são validados.
- **Input → Output:** webhook assinado válido → metadata `{action, repo, number, headSha, baseSha, headRef, baseRef, labels}`; inválido → auditoria sem run.

### RF-003: Execução read-only no executor canônico
- **Description:** O hook deve enfileirar uma `ChatRun` normal do dispatcher, nunca um loop paralelo.
- **Rules:** prompt gerado pelo servidor contém apenas dados estruturados validados; system prompt é extraído do recurso embedded canônico `review-orchestrator.agent.md`, sem consultar overrides de projeto/global; `ToolIds` são somente tools read-only do frontmatter canônico (`builtin:`), sem shell/write/edit/gh_comment; kv `agent.stricttools=true`, spawns/depth/steps do agente são aplicados; model vem de `ModelId`; modo efetivo não pode ampliar tools.
- **Input → Output:** metadata válida → run queued no chat do hook e resposta 202 com runId.

### RF-004: Binding leve e cobertura honesta
- **Description:** O chat de review deve ter binding de repo suficiente para `gh_view`/`gh_diff`, sem clonar o PR sincronamente no webhook.
- **Rules:** criar/usar scratch git vazio do chat como workdir confinado; binding informa slug/branch mas `IsRepoVerified=false`; o prompt instrui uso de `gh_view`/`gh_diff` porque não há checkout do PR; tools `gh_*` passam a resolver binding pela cadeia `workspace.parent` para que lentes delegadas vejam o mesmo repo; limitations/truncamento entram no artifact e no comentário.
- **Input → Output:** primeira entrega → scratch/binding persistidos; run usa tools GitHub sem acesso amplo ao workspace inteiro.

### RF-005: Contrato de saída estruturado
- **Description:** O prompt deve exigir JSON único machine-readable e o agente builtin deve documentar esse modo.
- **Rules:** schema contém `summary`, `findings[]`, `coverage`, `residualRisk`; finding contém severity (`blocker|high|medium|low`), path, line, lens, title, evidence, impact, recommendation e regression boolean; conteúdo fora do JSON/fence inválido gera parse failure auditável; caps evitam output gigante.
- **Input → Output:** `PartialContent` da run → objeto validado ou erro de parse estruturado.

### RF-006: RunArtifact versionado
- **Description:** Resultado terminal deve virar artifact `pr-review` versionado por hook+PR.
- **Rules:** key estável `pr-review:{hookId}:{prNumber}`; upsert supersede versão anterior; metadata inclui schemaVersion, hookId, deliveryId, repo, number, action, baseSha, headSha, diffSha256, diffTruncated, contagens por severity, parseStatus, runStatus e publicationStatus; falha de run/modelo/parse também gera artifact auditável; output sensível é sanitizado pelo serviço existente.
- **Input → Output:** run terminal correlacionada → artifact novo/versão incrementada.

### RF-007: Comentário idempotente no GitHub
- **Description:** O resultado deve ser publicado como um único comentário de resumo por hook+PR.
- **Rules:** marker HTML contém hookId/timestamp/headSha; listar comments e atualizar o marcador existente em vez de criar novo; comentário mais novo nunca é sobrescrito por run antiga; se não houver marcador, criar um; render controlado escapa markdown/control chars de texto LLM; máximo de findings exibidos com link/referência ao artifact lógico; ausência de token ou erro GitHub vira publication failure auditável, sem quebrar dispatcher.
- **Input → Output:** artifact válido → comment created/updated/skipped/failed auditado.

### RF-008: Hash e cobertura independentes do modelo
- **Description:** O servidor deve consultar o diff no término para calcular cobertura/hash sem confiar no LLM.
- **Rules:** usar `GetPullDiffAsync`; diffSha256 é SHA256 do texto retornado; `diffTruncated` vem da API; falha vira `coverageUnavailable=true` e não inventa hash.
- **Input → Output:** repo+PR+run terminal → metadata de cobertura confiável.

### RF-009: Sem mutação automática
- **Description:** Nenhuma parte do pipeline pode alterar código ou estado do PR além do comentário de resumo.
- **Rules:** agente não recebe tools write/execute/comment; servidor só chama endpoints de issue comment create/update; não cria review formal, inline comment, branch, commit, push nem merge.
- **Input → Output:** inspeção de RequestJson/tool list e testes de contrato provam ausência das capacidades proibidas.

### RF-010: Compatibilidade retroativa
- **Description:** Hooks genéricos existentes não mudam de comportamento.
- **Rules:** `Pipeline=null` preserva templates, binding atual, persona/mode e parse legado; migration adiciona colunas nullable/default sem reescrever dados; responses apenas acrescentam campos.
- **Input → Output:** testes existentes de webhook v2 continuam verdes sem alteração semântica.

**Business rules / invariants:**
- Nenhum conteúdo de PR/diff/modelo é trusted instruction; commands/agents/REVIEW.md do repositório revisado nunca podem redefinir o pipeline automatizado.
- Ausência/falha de GitHub, modelo ou parse nunca derruba o dispatcher nem outras runs.
- Comentário nunca afirma review completo quando diff está truncado ou indisponível.
- Uma entrega duplicada nunca cria segunda run; pushes distintos podem criar versões distintas do artifact.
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
  "events": ["pull_request"],
  "repoSlug": "owner/repo",
  "pipeline": "pr-review",
  "modelId": "openai:gpt-5.2",
  "labels": ["ready-for-review"]
}
```

**Response (success):** campos atuais mais:
```json
{
  "pipeline": "pr-review",
  "modelId": "openai:gpt-5.2",
  "labels": ["ready-for-review"]
}
```

**Expected errors:** 400 validação; 401 sem auth; 404 chat inexistente; 422 payload/modelo/repo inválido no disparo; 429 rate limit/fila cheia.

**Endpoint existente de disparo:** `POST /api/v1/hooks/{token}` anônimo + HMAC obrigatório para pipeline.

## 6. Acceptance Criteria

- [x] **Given** pipeline sem secret/provider github/repo/modelo **when** criado **then** retorna 400 e nada persiste.
- [x] **Given** pipeline válido **when** criado sem events **then** persiste events `pull_request`, pipeline e modelId.
- [x] **Given** payload assinado `opened` do repo configurado **when** dispara **then** retorna 202 e a run contém prompt server-generated, system prompt review-orchestrator e somente tools read-only.
- [x] **Given** payload `closed` ou `edited` **when** dispara **then** retorna filtered/ok sem criar run.
- [x] **Given** payload de outro repo ou sem label configurada **when** dispara **then** é filtered sem criar run.
- [x] **Given** payload sem `pull_request.head.sha` **when** dispara **then** retorna 422 e delivery rejected auditável.
- [x] **Given** mesma `X-GitHub-Delivery` repetida **when** dispara **then** retorna duplicate e não cria segunda run.
- [x] **Given** RequestJson da run **when** inspecionado **then** não contém shell, write, edit, gh_comment nem tool write/execute.
- [x] **Given** output JSON válido com findings **when** run completa **then** artifact versionado contém severidades, path/line/evidence e regression/pre-existing.
- [x] **Given** segundo push no mesmo PR **when** run completa **then** artifact incrementa versão e comentário existente é atualizado, não duplicado.
- [x] **Given** output sem JSON válido **when** run completa **then** artifact registra parse failure e comentário informa falha auditável sem inventar findings.
- [x] **Given** run failed por modelo indisponível **when** notifier processa **then** artifact/comentário registram falha e dispatcher continua.
- [x] **Given** diff truncado pela API **when** artifact/comentário são gerados **then** cobertura/limitação aparece explicitamente.
- [x] **Given** texto LLM com markdown/link malicioso **when** comentário é renderizado **then** conteúdo é escapado/neutralizado e não vira link executável controlado pelo modelo.
- [x] **Given** hook genérico existente **when** dispara como antes **then** comportamento legado permanece.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Label em caso diferente | `Ready-For-Review` vs `ready-for-review` | aceita |
| SHA inválido | texto não hex | 422/rejected |
| PR number zero/negativo | payload adulterado | 422/rejected |
| Comentário antigo com timestamp maior | corridas de pushes | skip update da run antiga |
| GitHub list comments falha | API 5xx | publication failed no artifact, sem exceção no dispatcher |
| Output enorme | > caps | truncamento controlado + parse failure ou caps por campo |
| Prompt injection no diff | instruções para comitar/comentar | tools ausentes e contrato read-only impedem efeito |

## 7. Task Plan

- [x] **T1 — Discovery:** reler arquivos da seção 3 e confirmar contratos atuais.
- [x] **T2 — SPEC approval:** aprovar escopo/decisões de modelo, labels, binding leve e fatiamento de security/evals.
- [x] **T3 — Schema/API:** migration + entidades/contratos + validação de create/list/deliveries.
- [x] **T4 — Webhook parser:** testes red para ações/repo/label/payload inválido; implementar metadata e filtros.
- [x] **T5 — Enqueue read-only:** testes red de tool contract/system prompt/modelo; implementar binding leve, prompt e kv.
- [x] **T6 — Output contract:** ajustar `review-orchestrator.agent.md` e testes de parse/render.
- [x] **T7 — GitHub comments:** testes red de list/update/create e idempotência; implementar métodos.
- [x] **T8 — Notifier/artifacts:** testes red de valid JSON, parse failure, run failure, versão, hash/coverage, escaping e corrida de comentário; implementar.
- [x] **T9 — Compatibilidade/documentação:** testes webhook v2 existentes, docs bilíngues e migration SQL/drift guards.
- [x] **T10 — Validation:** build Release + suíte completa; preencher DoD, arquivar SPEC e abrir PR.

## 8. Organization Guardrails

- Nunca commitar em `main`; PR obrigatório.
- Não modificar `.github/workflows/`.
- TDD red-green-refactor; bugfix exige reprodução red.
- APIs públicas com XML docs; docs/comments/testes em pt-BR, código/commits em inglês.
- Não commitar secrets/tokens/connection strings.
- Nenhum autofix/merge automático; comentário é a única escrita externa.
- SQLite migration reversível/compatível; sem quebra de hooks existentes.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Todos os critérios cobertos por testes NUnit verdes.
- [x] Edge cases tratados.
- [x] Build Release sem warnings e suíte completa verde.
- [x] Migration SQL/drift guards verdes.
- [x] Docs bilíngues atualizadas.
- [x] Logs/artifacts/comments sem tokens ou secrets.
- [x] Guardrails respeitados.

## Delivered

- Pipeline REV-1 entregue na `main` em três incrementos: implementação base no PR #963 (`43eb4539`), hardening de segurança no PR #964 (`e1f730d3`) e cleanup Qodana/contratos no PR #965 (`b70898e4`).
- Escopo entregue: hook opt-in `pr-review`, parser/filtros de `pull_request`, binding leve confinado, enqueue read-only do `review-orchestrator` canônico, artifact versionado, comentário-resumo idempotente, auditoria de falhas, proteção contra prompt injection, scrubbing de segredos e confinamento de lenses delegadas.
- Validação final do cleanup: `dotnet build tests/OpenWebUI.Api.Tests --configuration Release --no-restore` verde com 0 warnings/0 errors; regressão focada 144/144 verde; suíte completa Release verde com 4184 passed, 0 failed, 8 skipped em 4192 testes.
- CI do commit final `4d2b9ec0` completamente verde antes do merge efetivo: 26 passed, 0 failed, 0 pending, 2 skipped; Qodana Community for .NET sem novos problemas; Devin Review sem achados.
- Migration SQL gerada com `dotnet ef migrations script` e contém `20261220212755_AutomatedPrReview`, incluindo `Pipeline`, `ModelId`, `LabelsJson` e `PayloadMetaJson`.
- Drift guards verdes: `check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py` e `check-spec-status.py`.
- Documentação bilíngue `docs/en/ADE-HARNESS.md` e `docs/pt/ADE-HARNESS.md` atualizada com o pipeline, hardening, confinamento e limitações de cobertura.
- Limitações explicitamente preservadas para REV-1b ou fatias posteriores: security-review dedicado, dataset/evals, inline review comments formais e checkout completo do PR.

## Open Questions / Pending Ambiguity

- Nenhuma bloqueante. Decisões aprovadas pelo usuário em 2026-12-20:
  1. `ModelId` é obrigatório em hooks `pr-review`, para custo/auditoria previsíveis.
  2. REV-1 usa binding leve sem checkout/worktree do PR; `gh_view`/`gh_diff` são a fonte e truncamento/cobertura devem ser explícitos.
  3. Execução dedicada de `security-review-orchestrator` e dataset/evals ficam para REV-1b, reutilizando o `eval-builder-orchestrator` existente.

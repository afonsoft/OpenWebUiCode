# SPEC-20261229-fusion-dynamic-routing

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `fusion-dynamic-routing` |
| Type | `Feature` |
| Stack | `.NET 10 / ASP.NET Core / Blazor WebAssembly / NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/devin-20261229-fusion-dynamic-routing-spec` |
| Ticket | `será criado após aprovação via create-issues` |
| Status | `Approved` |

## 1. User Story

**As a** usuário operando o modo Fusion com um Leader frontier e um ou mais Sidekicks econômicos

**I want** que o harness roteie trabalho dinamicamente entre Leader, Sidekicks e candidatos declarados durante a própria sessão — escolhendo o candidato inicial de cada delegação, incentivando delegação de trabalho mecânico/verificação, trocando o modelo ativo em fronteiras seguras e preferencialmente na compactação, e exigindo revisão do Leader para trabalho crítico

**So that** eu obtenha grande parte da economia de custo do Devin Fusion sem perder a qualidade frontier em ambiguidade, planejamento, correção e revisão final, e sem aceitar decisões opacas ou troca/retry insegura de ferramentas.

**Problem context:**

O artigo público da Cognition sobre Devin Fusion descreve dois mecanismos centrais:

1. um **Leader/main agent frontier** que planeja, resolve ambiguidade, supervisiona e revisa, delegando execução a um **Sidekick econômico persistente** com contexto/cache próprios;
2. **dynamic mid-session routing** por classificadores leves, que movem trabalho entre Leader/Sidekick ou trocam o modelo em charge conforme a tarefa muda de complexidade — idealmente durante compactação de contexto, quando o cache já seria invalidado.

O repositório já entregou partes importantes dessa arquitetura:

- `fusion:{L1,L2}>{S1,S2}` e `chain:{m1,m2,...}` com fallback ordenado por falha de provedor (`SPEC-20261106-adaptive-fusion-mode`, `SPEC-20261110-fusion-fallback-chain`, `SPEC-20261225-typed-routing-fallback`);
- prompt de orquestração Fusion, `delegate_task`, sidekick persistente, handoff disciplinado e contrato de relatório (`SPEC-20261031-sidekick-orchestration`);
- compactação robusta 3-tier, overflow compaction e eventos `compaction_spawned/applied/failed`;
- perfis de execução, context window, reasoning, structured output e prompt-cache por candidato;
- ledger de uso/custo por run e eval harness owner-scoped.

Entretanto, o comportamento atual ainda é majoritariamente **estático e reativo**:

- o candidato inicial do Leader é sempre o primeiro declarado e o fallback só avança por falha técnica do provedor;
- o modelo ativo não muda em compaction nem quando o trabalho vira mecânico, difícil ou repetidamente malsucedido;
- `delegate_task` herda uma cadeia fixa começando no primeiro sidekick; não há classificação da subtarefa para escolher um candidato inicial adequado ao risco/capacidade do trabalho;
- sidekick persistente reutiliza o chat, mas o resume sem `model`/`agent` explícito volta a herdar o ref Fusion do pai em vez da cadeia concreta já escolhida para aquele chat filho;
- `StepUsage`/`RoundUsage` não carregam o leaf model nem os contadores de cache já reportados pelo provider, e o custo da run composta é calculado pelo ref Fusion inteiro (upper bound conservador), impedindo medir economia real por candidato;
- `routing_decision` cobre fallback/falha, mas não decisões positivas como `select_child_candidate`, `recommend_delegation`, `switch_candidate` ou `require_leader_review`;
- a UI permite escolher Leader/Sidekick, mas não controla a agressividade do roteador nem explica por que o Fusion delegou/escalou/trocou modelo;
- não há avaliação sistemática de custo versus qualidade para detectar o risco observado no artigo: delegação incorreta de tarefa difícil pode degradar fortemente o resultado.

Esta SPEC define uma melhoria incremental e segura do Fusion existente. Ela **não** copia o Devin Cloud literalmente; adapta os princípios ao modelo real deste repositório (`Chat`, `ChatRun`, `delegate_task`, compaction, fallback tipado e eval harness).

## 2. Scope

**In scope:**

- Controlador interno de roteamento dinâmico para runs `fusion:` e runs filhas `chain:` herdadas de Fusion, sempre restrito aos candidatos já declarados pelo usuário no par/cadeia.
- Classificador leve de sinais estruturais da tarefa/run: tipo de trabalho, complexidade, risco, struggle, pressão de contexto/cache, pressão de budget, capacidades exigidas e estado de delegação/revisão.
- Política de roteamento tipada e auditável com ações `keep_candidate`, `select_child_candidate`, `recommend_delegation`, `switch_candidate`, `require_leader_review` e `hold`.
- Modos de usuário `off`, `economy`, `balanced` e `quality`, com `balanced` como default para runs explicitamente Fusion e kill-switch operacional.
- Escolha dinâmica do candidato inicial de runs filhas delegadas quando o Leader não especificar `model` nem um `agent` com modelo/papel resolvível, preservando precedência de escolhas explícitas e herdando constraints.
- Correção do ciclo de vida do sidekick persistente: resume sem override deve preservar o modelo/cadeia do chat filho persistente, não voltar silenciosamente ao ref Fusion do pai.
- Troca dinâmica do modelo ativo mid-session somente em fronteiras seguras: início de run, antes da próxima chamada de provider numa fronteira de rodada, ou imediatamente após compactação; preferência por compactação para minimizar cache miss.
- Re-resolução completa do perfil do novo candidato após switch: context window, output reserve, max tokens, reasoning/effort, structured output, outlet rules, compaction/summarizer e custo/budget.
- Revisão de qualidade Leader/Sidekick: incentivo estrutural à delegação de trabalho mecânico, validação do contrato de relatório do sidekick e gate de revisão do Leader antes da resposta final quando trabalho mutante/de risco foi delegado ou executado por leaf sidekick.
- Telemetria estrutural aditiva em `routing_decision` e explicabilidade mínima na UI, sem prompt, conteúdo, argumentos, comandos, URLs, segredos ou payload de provider.
- Atribuição de uso por step/leaf model e por chamadas auxiliares controladas pela run (compactação/summarizer e classificador do router), contadores de cache reportados pelo provider, agregados `perModel`, alocação de custo por leaf segundo taxas configuradas quando conhecidas, rótulo explícito de estimativa para cache sem tarifa e fallback conservador quando dados faltam.
- Métricas de economia/ROI transparentes e rotuladas como estimativa quando derivadas de baseline de Leader; nunca inventar preço, cache pricing ou qualidade.
- Agregação de uso da cadeia de delegação: o painel/bloco Fusion do chat raiz deve considerar runs filhas/descendentes owner-scoped, não apenas rows cujo `ChatId` é o chat raiz.
- Extensão do eval harness existente com um conjunto de casos para comparar Leader-only, Fusion com router `off`, `balanced`, `economy` e `quality` em custo, qualidade, delegação, switching e revisão.
- Persistência aditiva dos params de eval necessários para reproduzir o modo do router em runs de avaliação.
- Documentação bilíngue pt-BR/en-US da feature quando implementada.

**Out of scope:**

- `fusion:auto`, autopilot catálogo-wide, market de especialistas ou escolha automática de um par Leader/Sidekick fora dos candidatos declarados pelo usuário. Isso exigiria metadata declarativa de qualidade/especialidade e deve ser tratado em SPEC futura.
- Inferir score de qualidade ou especialidade de modelos a partir de nome, provider, custo ou benchmark externo. A ordenação declarada pelo usuário e os papéis Leader/Sidekick são a única fonte de verdade nesta fatia.
- Reescrever o sistema de fallback por falha de provedor já entregue; esta SPEC integra e preserva esse comportamento.
- Substituir o motor de compactação, reidratação de skills, context window coordinator ou recovery planner.
- Fallback/retry após efeitos colaterais de tools; o gate existente continua absoluto.
- Trocar para modelos fora do catálogo visível do usuário, fora da cadeia declarada, acima do tier permitido ou com capabilities incompatíveis.
- Pricing exato inventado, cache pricing inventado, benchmark público FrontierCode ou qualquer promessa numérica de economia estilo marketing.
- Roteamento cross-user/global, reputação global por modelo ou aprendizado entre usuários.
- Novas permissões, ampliação de toolset, bypass de approval/strict-tools ou alteração de workflows CI. Execução remota/outposts e agentes `ext:*` ficam fora do dynamic routing nesta fatia; suas regras próprias de modelo/execução continuam intactas.
- Migration destrutiva, tabela nova de uso ou backfill obrigatório nesta fatia. O núcleo de routing/usage deve ser aditivo em metadata/checkpoint/ledger existentes. Uma única migration aditiva para persistir `EvalRun.ParamsJson` é aceita porque o runner é background e precisa reproduzir os params da avaliação; uma tabela relacional de uso por step fica para follow-up somente se a solução em metadata se provar insuficiente.
- Dynamic routing em `combo:{...}` ou no endpoint legado `/api/chat/completions` sem run desacoplada; esses caminhos continuam com a semântica/degradação atual. Se um combo resolver para ref composta, esta SPEC não adiciona roteamento dinâmico extra além do comportamento já existente.
- Suporte novo a `effort` em refs compostas (`fusion:`/`chain:`/`adaptive:`). A restrição atual permanece; switching preserva o leaf exato, inclusive variant já declarada.

## 3. Technical Context

**Where the change happens** (arquitetura e integrações):

- `src/OpenWebUI.Application/Contracts/FusionModelRef.cs` — parse atual de `fusion:`/`chain:`; deve permanecer retrocompatível.
- `src/OpenWebUI.Infrastructure/Services/ModelRoutingPolicy.cs` — plano tipado de candidatos, roles, custo/qualidade declarada e decisões de fallback existentes; o roteador dinâmico deve consumir esse plano, não criar uma gramática paralela.
- Novo serviço interno/puro proposto `src/OpenWebUI.Infrastructure/Services/FusionRoutingController.cs` — combina sinais, política e modo em decisões tipadas. Regras determinísticas devem ser testáveis sem provider.
- Novos contratos internos em `src/OpenWebUI.Application/Contracts/FusionRoutingContracts.cs` — enums/records compartilhados por executor, delegate tool e telemetria.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — principal ponto de integração: `ApplyFusionPairingAsync`, preparação de contexto, callbacks do tool loop, compaction overflow, turn-end guard, publicação de `routing_decision`, checkpoint/recovery e usage metadata.
- `ChatRunExecutor.ResolveExecutionPlanAsync`/`RunWithFallbackAsync` é o controle externo de tentativas: hoje monta `ExecutionPlan` com `ComboRef`, `FusionChain`, `PlainChain`, `AdaptivePool`, `ModelChain`, `AdaptiveState`, `StartPos` e `Routing`, depois trata falha/fallback por posição. Dynamic routing deve reutilizar essa infraestrutura sem quebrar `combo:`/`adaptive:` nem reinterpretar chains manuais. Como o pipeline pode trocar o leaf no meio de uma tentativa, executor e pipeline não podem continuar dependendo do `request`/`chainPos` capturados no início da tentativa: é obrigatório introduzir um estado de routing compartilhado por run que o pipeline atualize na seam segura e que o handler externo de fallback leia ao tratar a falha.
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs` — loop de tool calling, fronteiras de rodada, `RoundUsage`, callbacks e mutação controlada do request/modelo ativo antes da próxima chamada ao provider.
- `src/OpenWebUI.Api/Completions/Contributors/SystemPromptContributors.cs` — prompt de orquestração Fusion/report contract; deve permanecer role-based e verdadeiro após switching.
- `src/OpenWebUI.Application/Contracts/RunRecoveryContracts.cs` e `src/OpenWebUI.Infrastructure/Services/RunRecoveryPlanner.cs` — snapshots/checkpoints precisam preservar leaf ativo e contadores aditivos sem quebrar snapshots antigos.
- `src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs` — eventos e fronteiras de compactação; a troca dinâmica deve ser acoplada às fronteiras existentes, sem substituir o serviço.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs` — seleção do candidato inicial de delegação, persistência/reuso de sidekick, precedência de `model`/`agent`, constraints e metadata de dispatch.
- `src/OpenWebUI.Infrastructure/Services/ModelExecutionProfileResolver.cs`, `src/OpenWebUI.Infrastructure/Services/model-capabilities.json`, `src/OpenWebUI.Infrastructure/Context/ContextWindowCoordinator.cs` — re-resolução obrigatória de capacidades/janela/cache quando o leaf muda.
- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs` — serialização provider-specific; precisa filtrar chaves internas de routing e respeitar compatibilidade de tool journal ao trocar de family.
- `src/OpenWebUI.Infrastructure/Services/BudgetPolicyService.cs` e `RunUsageLedgerService.cs` — alocação de custo por leaf quando possível; enforcement conservador quando parcial/desconhecido.
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs` — boundary de enqueue onde `fusionRouter` deve ser validado depois de hooks/command merge e antes de persistir/enfileirar a run.
- `src/OpenWebUI.Api/Endpoints/UsageEndpoints.cs` e `src/OpenWebUI.Application/Contracts/UsageContracts.cs` — superfície aditiva de uso Fusion/per-leaf, sem quebrar contratos existentes.
- `src/OpenWebUI.Client/Services/ChatStreamService.cs` — parser de `routing_decision` atualmente inexistente no cliente.
- `src/OpenWebUI.Client/Components/ModelSelector.razor` — seleção manual atual de Leader/Leader2/Sidekick/Sidekick2; deve ganhar controle de modo do router.
- `src/OpenWebUI.Client/Components/ChatView.razor`, `RunActivityFeed.razor`, `ChatWorkspacePanel.razor` — exibição de decisões/estado de roteamento e métricas de uso/custo.
- `src/OpenWebUI.Client/wwwroot/i18n/*.json` — 8 locales.
- `src/OpenWebUI.Infrastructure/Services/EvalRunnerService.cs`, `src/OpenWebUI.Api/Endpoints/EvalEndpoints.cs` e `src/OpenWebUI.Infrastructure/ChatTools/Tools/EvalHarnessBuiltinTool.cs` — harness existente a reutilizar para custo/qualidade.
- `tests/OpenWebUI.Api.Tests/FusionModeTests.cs`, `RunCoverageTests.cs`, `BuiltinToolsTests.cs`, `AgentDefinitionsTests.cs`, `ToolStreamingTests.cs`, `UsageEndpointsTests.cs`, `EvalEndpointsTests.cs` e testes client existentes — regressões e novas provas.

**Files to read before implementing:**

- `CLAUDE.md` · `.claude/rules/global-rules.md` e regras específicas de backend/frontend/testes.
- `docs/specs/SPEC-20261031-sidekick-orchestration.md` · `docs/specs/SPEC-20261106-adaptive-fusion-mode.md` · `docs/specs/SPEC-20261110-fusion-fallback-chain.md` · `docs/specs/SPEC-20261225-typed-routing-fallback.md`.
- `src/OpenWebUI.Application/Contracts/FusionModelRef.cs` e `tests/OpenWebUI.Api.Tests/FusionModeTests.cs`.
- `src/OpenWebUI.Infrastructure/Services/ModelRoutingPolicy.cs`.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`, `src/OpenWebUI.Api/Completions/ChatPipeline.cs` e `src/OpenWebUI.Api/Completions/Contributors/SystemPromptContributors.cs` (tool loop, callbacks, prompt Fusion, compaction overflow, turn-end guard, usage e checkpoints).
- `src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs`, `src/OpenWebUI.Infrastructure/Context/ContextWindowCoordinator.cs`, `src/OpenWebUI.Infrastructure/Services/ModelExecutionProfileResolver.cs` e `src/OpenWebUI.Infrastructure/Services/model-capabilities.json`.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs`, `src/OpenWebUI.Infrastructure/ChatTools/CommandRiskClassifier.cs` e `tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs` (sidekick persistente, handoff, report contract, mutation/risk signals e constraints).
- `src/OpenWebUI.Application/Contracts/RunRecoveryContracts.cs` e `src/OpenWebUI.Infrastructure/Services/RunRecoveryPlanner.cs`.
- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs`, `BudgetPolicyService.cs`, `RunUsageLedgerService.cs`, `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs`, `src/OpenWebUI.Api/Endpoints/UsageEndpoints.cs` e `src/OpenWebUI.Application/Contracts/UsageContracts.cs`.
- `src/OpenWebUI.Infrastructure/Services/EvalRunnerService.cs`, `src/OpenWebUI.Api/Endpoints/EvalEndpoints.cs` e `src/OpenWebUI.Infrastructure/ChatTools/Tools/EvalHarnessBuiltinTool.cs`.
- `src/OpenWebUI.Client/Services/ChatStreamService.cs`, `src/OpenWebUI.Client/Components/ModelSelector.razor`, `ChatView.razor`, `RunActivityFeed.razor` e `ChatWorkspacePanel.razor`.

**Files to create or modify (implementação futura):**

```text
src/OpenWebUI.Application/Contracts/FusionRoutingContracts.cs     (criar)
src/OpenWebUI.Infrastructure/Services/FusionRoutingController.cs  (criar)
src/OpenWebUI.Domain/Entities.cs                                  (modificar — apenas EvalRun.ParamsJson)
src/OpenWebUI.Infrastructure/Migrations/                          (1 migration aditiva de eval params)
src/OpenWebUI.Infrastructure/Data/AppDbContext.cs                 (modificar — mapeamento aditivo)
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs                         (modificar)
src/OpenWebUI.Api/Completions/ChatPipeline.cs                     (modificar)
src/OpenWebUI.Api/Completions/ChatPipeline.PromptBudget.cs        (modificar)
src/OpenWebUI.Api/Completions/Contributors/SystemPromptContributors.cs (modificar)
src/OpenWebUI.Infrastructure/Services/ModelRoutingPolicy.cs       (modificar)
src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs (modificar)
src/OpenWebUI.Application/Contracts/RunRecoveryContracts.cs       (modificar aditivo)
src/OpenWebUI.Infrastructure/Services/RunRecoveryPlanner.cs       (modificar)
src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs (modificar)
src/OpenWebUI.Infrastructure/Services/ProviderService.cs          (modificar)
src/OpenWebUI.Infrastructure/Services/BudgetPolicyService.cs      (modificar)
src/OpenWebUI.Infrastructure/Services/RunUsageLedgerService.cs    (modificar)
src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs                   (modificar)
src/OpenWebUI.Api/Endpoints/UsageEndpoints.cs                     (modificar)
src/OpenWebUI.Application/Contracts/UsageContracts.cs             (modificar aditivo)
src/OpenWebUI.Infrastructure/Services/EvalRunnerService.cs        (modificar)
src/OpenWebUI.Api/Endpoints/EvalEndpoints.cs                      (modificar)
src/OpenWebUI.Infrastructure/ChatTools/Tools/EvalHarnessBuiltinTool.cs (modificar)
src/OpenWebUI.Client/Services/ChatStreamService.cs                (modificar)
src/OpenWebUI.Client/Components/ModelSelector.razor               (modificar)
src/OpenWebUI.Client/Components/ChatView.razor                    (modificar)
src/OpenWebUI.Client/Components/RunActivityFeed.razor             (modificar)
src/OpenWebUI.Client/Components/ChatWorkspacePanel.razor          (modificar)
src/OpenWebUI.Client/wwwroot/i18n/*.json                          (8 locales)
tests/OpenWebUI.Api.Tests/FusionDynamicRoutingTests.cs            (criar)
tests/OpenWebUI.Api.Tests/FusionUsageAttributionTests.cs          (criar)
tests/OpenWebUI.Client.Tests/                                    (adicionar testes aplicáveis)
docs/en/AGENT-FEATURES.md                                        (modificar)
docs/pt/RECURSOS-AGENTE.md                                       (modificar)
```

**Não criar nesta fatia:** nova tabela obrigatória, novo endpoint de routing, nova sintaxe `fusion:auto`, alteração em `.github/workflows/`, dependência externa ou probe de rede para medir qualidade/latência.

## 4. Requirements

### RF-001: Controlador de roteamento dinâmico tipado

- **Description:** Criar um controlador interno de roteamento dinâmico que consuma o `ModelRoutingPlan` já tipado, sinais estruturais da run e o modo efetivo do usuário, produzindo decisões explícitas e auditáveis.
- **Rules:**
  - O controlador deve ser majoritariamente puro/determinístico e testável sem provider nem banco.
  - Ações canônicas mínimas:
    - `keep_candidate` — manter o candidato atual;
    - `select_child_candidate` — escolher o candidato inicial de uma run filha delegada;
    - `recommend_delegation` — injetar recomendação estrutural para o Leader delegar;
    - `switch_candidate` — trocar o leaf ativo da mesma run na próxima fronteira segura;
    - `require_leader_review` — exigir uma passada de revisão do Leader antes da finalização;
    - `hold` — nenhuma ação por baixa confiança, cooldown ou veto de segurança quando o roteador está ativo.
  - Toda decisão deve carregar: ação, trigger, boundary, modo, fonte (`deterministic`, `llm_assisted` ou `policy_veto`), confidence (`low|medium|high`), reason codes estruturais, candidate/nextCandidate, roles, positions, `sideEffectFree` (estado do journal para fallback técnico), `boundarySafe` (fronteira válida para dynamic switch) e política de cache.
  - Políticas de cache canônicas: `compaction_required` (só trocar em compaction), `compaction_preferred` (preferir compaction, mas round boundary é permitida quando o modo autoriza), `round_boundary_allowed` (round boundary explícita) e `not_applicable`.
  - A decisão nunca pode escolher candidato fora do `ModelRoutingPlan.Candidates` da run; candidatos inválidos são vetados antes da ação.
  - Dentro de cada papel, a ordem declarada pelo usuário é a ordenação default de preferência: escalada usa o primeiro leader compatível declarado; downgrade usa o primeiro sidekick compatível declarado. A única exceção é cache affinity explícita: manter o leaf atual/último leaf válido quando ele já é compatível, resolve para o mesmo provider/connection com modo de cache compatível e nenhuma escalada é exigida. O roteador não infere “mais forte”, “mais barato” ou especialidade por nome/provider/preço.
  - Triggers canônicos iniciais: `run_start`, `delegate_dispatch`, `child_resume`, `round_boundary`, `user_steer`, `compaction_applied`, `overflow_compaction`, `repeated_tool_failure`, `verification_failure`, `delegation_report`, `turn_end`, `budget_pressure`, `capability_gap` e `explicit_override`.
  - Boundaries canônicas: `run_start`, `dispatch`, `round_boundary`, `compaction`, `overflow_compaction`, `turn_end` e `recovery`.
  - Vocabulário inicial de `reasonCodes` (snake_case, fechado; novos códigos exigem atualização desta SPEC): `mechanical_task`, `verification_task`, `exploration_task`, `feature_implementation`, `ui_verification`, `data_analysis`, `security_sensitive`, `correctness_critical`, `ambiguous_requirements`, `high_complexity`, `low_complexity`, `repeated_tool_failure`, `repeated_test_failure`, `no_progress_loop`, `capability_gap`, `context_pressure`, `cache_opportunity`, `cache_affinity`, `budget_pressure`, `report_incomplete`, `unreviewed_mutating_work`, `leader_micromanagement`, `explicit_model_override`, `cooldown_active`, `low_confidence`, `budget_tier_veto` e `permission_veto`.
  - A política deve separar recomendação de enforcement: `recommend_delegation` é advisory ao Leader; `select_child_candidate` é enforcement do default server-side; `switch_candidate` é enforcement do executor; `require_leader_review` é enforcement limitado por turn-end guard.
- **Input → Output:** `ModelRoutingPlan + FusionRoutingSignals + FusionRouterMode` → `FusionRoutingDecision` tipada.
- **Contrato interno conceitual mínimo** (nomes C# podem ser ajustados sem mudar semântica):

```csharp
enum FusionRouterMode { Off, Economy, Balanced, Quality }
enum FusionRoutingAction { KeepCandidate, SelectChildCandidate, RecommendDelegation, SwitchCandidate, RequireLeaderReview, Hold }
enum FusionTaskClass { Mechanical, Verification, Exploration, Debugging, FeatureImplementation, UiVerification, DataAnalysis, SecuritySensitive, CorrectnessCritical, UserDialogue, Unknown }
enum FusionRiskClass { Low, Medium, High, Critical }
enum FusionDecisionSource { Deterministic, LlmAssisted, PolicyVeto }
enum FusionConfidence { Low, Medium, High }
enum FusionComplexity { Low, Medium, High, Unknown }
enum FusionCachePolicy { CompactionRequired, CompactionPreferred, RoundBoundaryAllowed, NotApplicable }

record FusionRoutingSignals(
    FusionTaskClass TaskClass,
    FusionRiskClass RiskClass,
    FusionComplexity Complexity,
    FusionConfidence ClassificationConfidence,
    bool Struggle,
    bool ContextPressure,
    bool CacheOpportunity,
    bool CacheAffinity,
    bool DelegationActive,
    bool ReportIncomplete,
    bool MutatingWorkUnreviewed,
    double? BudgetUsedPct,
    IReadOnlySet<string> RequiredCapabilities,
    string? CurrentLeaf,
    string? CurrentLeafRole,
    int ProviderRound,
    int RoundsSinceLastSwitch,
    bool SideEffectFree,
    bool BoundarySafe);

record FusionRoutingDecision(
    FusionRoutingAction Action,
    string Trigger,
    string Boundary,
    FusionRouterMode Mode,
    FusionDecisionSource Source,
    FusionConfidence Confidence,
    IReadOnlyList<string> ReasonCodes,
    string? Candidate,
    string? NextCandidate,
    string? CandidateRole,
    string? NextCandidateRole,
    int? Position,
    int? NextPosition,
    int? DeclaredIndex,
    int? NextDeclaredIndex,
    bool SideEffectFree,
    bool BoundarySafe,
    FusionCachePolicy CachePolicy,
    bool CooldownActive);
```

### RF-002: Classificador leve de sinais

- **Description:** Implementar um classificador leve híbrido, sempre com camada determinística estrutural e com camada LLM opcional explicitamente configurável, para classificar trabalho e risco sem custo oculto.
- **Rules:**
  - A camada determinística é obrigatória e deve funcionar mesmo sem modelo auxiliar.
  - A camada LLM assistiva fica desligada por default (`fusion.routing.llmClassifier=false`) e só pode usar modelo elegível pelo tier/budget do usuário; falha/timeout dela nunca falha a run e degrada para a camada determinística.
  - Quando habilitada, a camada LLM recebe apenas um digest estrutural minimizado (contadores, classes já detectadas, nomes de tools/resultado status e flags de risco), nunca transcript integral, secrets, paths sensíveis ou argumentos brutos. O modelo/classificador pode ser configurado por `fusion.routing.classifierModel`; ausente, usa o papel `advisor` quando elegível.
  - A saída LLM deve ser JSON estruturado fechado (`taskClass`, `riskClass`, `complexity`, `confidence`, reason codes permitidos) validado contra schema/vocabulário; texto livre, campos desconhecidos ou labels fora do enum são descartados e degradam para determinístico.
  - Chamadas LLM do classificador são capadas (`fusion.routing.llmClassifierMaxCallsPerRun`, default 4), cacheadas por boundary/fingerprint estrutural e nunca executadas a cada round por default. O digest estrutural enviado ao classificador deve ser capado (máx. 4.000 chars) e vetos determinísticos de segurança/tier/permissão sempre prevalecem sobre a recomendação LLM.
  - Custo do classificador nunca pode ser invisível: chamadas assistivas devem ser agregadas em metadata aditiva `usage.classifier` (calls/tokens/custo quando conhecido) e incluídas no custo total da run quando houver taxa; se o provider não reportar uso/taxa, a cobertura deve degradar para parcial/desconhecida em vez de omitir o custo.
  - A camada determinística não pode adicionar chamadas de rede/provider nem queries pesadas por round: usa journal/checkpoint/usage já disponíveis e no máximo uma janela cauda limitada (ex.: últimos 20 eventos estruturais) para manter custo negligível.
  - Sinais mínimos:
    - `taskClass`: `mechanical`, `verification`, `exploration`, `debugging`, `feature_implementation`, `ui_verification`, `data_analysis`, `security_sensitive`, `correctness_critical`, `user_dialogue`, `unknown`;
    - `riskClass`: `low`, `medium`, `high`, `critical`;
    - `struggle`: falhas repetidas de teste/comando/tool, timeout, loop sem progresso, advisor blocker;
    - `contextPressure`: compaction spawned/applied/failed, overflow retry, razão de uso da janela;
    - `cacheOpportunity`/`cacheAffinity`: compaction aplicada/pendente, fronteira de overflow, provider/connection do leaf anterior, warm persistent sidekick e modo de prompt-cache conhecido;
    - `delegationState`: sidekick persistente ativo, relatório completo/incompleto, trabalho mutante delegado, revisão pendente;
    - `costPressure`: percentual aproximado de budget usado quando disponível;
    - `capabilityRequirements`: tools, visão, documentos, structured output, contexto mínimo, streaming/cache.
  - O classificador pode inspecionar conteúdo internamente para classificar, mas telemetria e logs só podem conter códigos estruturais.
  - Confiança `low` nunca causa downgrade/switch; pode apenas segurar ou gerar recomendação informativa conforme ação.
  - Regras determinísticas iniciais devem ser testáveis com esta precedência:
    1. hard requirements de capability/contexto filtram candidatos antes de qualquer inferência de custo;
    2. marcadores de irreversibilidade/segurança/correção crítica (secrets, produção, destruição de dados, auth/permissions, pagamentos, migração de dados, compliance) elevam risco para `high` ou `critical` e têm precedência sobre sinais de economia;
    3. comandos/verificações estruturais (`test`, `build`, `lint`, typecheck, CI-like) indicam `verification`;
    4. edições repetitivas/mecânicas, formatação, renomeação/remoção bem delimitada com done criteria explícito indicam `mechanical`;
    5. leitura/busca/mapeamento sem mutation indica `exploration`;
    6. falhas repetidas de teste/comando ou loop sem progresso elevam `struggle` e podem transformar `verification`/`mechanical` em `debugging`;
    7. implementação mutante multi-arquivo sem evidência contrária é `feature_implementation` com risco mínimo `medium`;
    8. `unknown` não vira `low` por ausência de evidência.
  - Confiança inicial: `high` exige pelo menos 2 sinais estruturais independentes e concordantes (ou um contrato/handoff explícito); `medium` exige 1 sinal forte sem contradição; sinais mistos/ausentes são `low`.
  - Limiares iniciais de struggle para testes determinísticos: 2 falhas consecutivas da mesma verificação/comando de teste ou 3 rounds com tool failure/sem progresso material. Eles são constantes de política nesta fatia, não novas chaves de configuração.
  - Deve haver cooldown e histerese: no máximo 1 switch não crítico a cada 2 rounds de provider, e nenhum downgrade nos 3 rounds seguintes a um upgrade, salvo veto crítico de budget/compatibilidade. Escalada high/critical/capability gap pode furar cooldown, mas nunca a exigência de fronteira segura.
- **Input → Output:** transcript/tool journal estrutural + estado da run → `FusionRoutingSignals` sem conteúdo sensível persistido.

### RF-003: Modos de roteamento e controle do usuário

- **Description:** Expor controle explícito de agressividade do roteador, preservando a possibilidade de comportamento atual.
- **Rules:**
  - Modos canônicos: `off`, `economy`, `balanced`, `quality`.
  - Default: `balanced` quando o modelo da run é explicitamente `fusion:`; para modelos não-Fusion não há router dinâmico Fusion.
  - Kill-switch global/admin: `fusion.routing.enabled` (default `true`). Quando `false` — ou modo efetivo `off` — o controlador faz short-circuit antes de classificar/agir e não emite eventos dinâmicos `routing_decision`; o comportamento observável é exatamente o Fusion atual + fallback por falha. Desligar o kill-switch no meio de uma run passa a valer na próxima fronteira segura; ligar novamente não reescreve decisões passadas nem troca leaf fora de fronteira.
  - Chaves operacionais canônicas (globais/admin, salvo indicação contrária): `fusion.routing.enabled=true`, `fusion.routing.llmClassifier=false`, `fusion.routing.classifierModel=null` (fallback para papel `advisor` quando elegível), `fusion.routing.llmClassifierMaxCallsPerRun=4` e `fusion.routing.delegationAdviceThreshold=3`. Nenhuma chave cria custo de LLM por default.
  - Precedência do modo efetivo: `params.fusionRouter` da run → modo herdado da run pai em delegações → `balanced` para ref explicitamente Fusion. Não há modo global oculto por usuário nesta fatia; a preferência da UI é local e materializada no enqueue.
  - Modo por run: `Params["fusionRouter"]` no enqueue existente; valores inválidos devem ser rejeitados com erro de validação genérico depois de hooks/command merge e antes de criar a row/enfileirar gasto de provider.
  - `fusionRouter` é chave interna de control-plane: ela nunca pode ser serializada/encaminhada no payload de nenhum provider. O executor/provider deve filtrá-la junto das demais chaves internas antes de montar o corpo da chamada.
  - Runs filhas delegadas herdam o modo efetivo da run pai via metadata/kv; parâmetro explícito da filha vence quando presente e permitido.
  - Seletor Fusion na UI deve persistir preferência local `webui.fusion.routerMode`; mudança afeta runs novas, não reescreve retroativamente decisões de runs antigas.
  - Matriz mínima de política:

| Modo | Delegação | Escalada | Downgrade | Boundary preferida | Revisão |
| --- | --- | --- | --- | --- | --- |
| `quality` | conservadora, só trabalho claramente mecânico/verificação | imediata na próxima fronteira de rodada ao primeiro sinal high/critical | proibido | round ou compaction | estrita |
| `balanced` | normal para mecânico/verificação/exploração/feature bem delimitada | compaction preferida; round após struggle repetido, capability gap ou high/critical | só low-risk mechanical/verification em compaction | compaction | obrigatória para trabalho mutante delegado |
| `economy` | agressiva para mecânico/verificação/exploração/feature bem delimitada | só high/critical, capability gap ou falha repetida | low/medium mechanical/verification/exploration em compaction | compaction | obrigatória para trabalho mutante delegado |
| `off` | comportamento atual estático | apenas fallback técnico existente | nunca | n/a | regras atuais |

  - A revisão final do Leader para trabalho mutante delegado é obrigatória mesmo em `economy`.
- **Input → Output:** escolha do usuário/configuração → modo efetivo auditável na decisão e no comportamento do executor.

### RF-004: Roteamento dinâmico de delegação

- **Description:** Quando `delegate_task` não especificar `model` nem um `agent` com modelo/papel resolvível, escolher dinamicamente o candidato inicial da run filha dentro da cadeia Fusion herdada, em vez de sempre começar pelo primeiro sidekick.
- **Rules:**
  - `model` explícito no dispatch nunca é sobrescrito pelo roteador; quando o roteador está ativo, a decisão vira `hold` telemetrado com `trigger=explicit_override` e `reasonCodes=[explicit_model_override]`. `agent` explícito sempre preserva prompt/tools/constraints da persona; quando o agente declara `model`/`role:` resolvível, esse modelo também vence o roteador. Quando o agente não declara modelo, o roteador pode escolher o leaf/cadeia sem alterar a persona.
  - `effort` explícito em delegação não pode ser usado para contornar a restrição atual `delegate_effort_composite_unsupported`: se a resolução herdada seria uma ref composta, o dispatch mantém o erro existente; o roteador só pode operar quando a resolução de modelo/effort já é válida sem override composto.
  - Quando `model` explícito ou `agent` com modelo/papel resolvível vence, a run filha correspondente não herda o plano dinâmico do pai; ela segue o contrato explícito existente. Se esse contrato for um modelo plain/chain manual, não há switching dinâmico; se for ele mesmo uma ref `fusion:` válida, a ref explícita forma seu próprio plano e pode receber dynamic routing dentro dos candidatos nela declarados. O `hold` telemetrado é apenas auditoria da precedência sobre a herança do pai.
  - Sem override explícito, o roteador classifica a subtarefa usando prompt/objetivo/constraints estruturais e seleciona um candidato compatível:
    - `verification`, `mechanical` e `exploration` de baixo risco preferem o primeiro sidekick compatível;
    - `feature_implementation` low/medium bem delimitada (frozen inputs + done criteria claros, sem marcadores high/critical) prefere sidekick em `balanced`/`economy`; em `quality` a escolha é conservadora e preserva leader quando houver qualquer ambiguidade material;
    - `debugging` com struggle repetido, `feature_implementation` complexa/ambígua, `data_analysis`, `security_sensitive`, `correctness_critical`, `user_dialogue` ou ambiguidade alta preferem o primeiro leader compatível;
    - capacidades obrigatórias (tools/visão/documentos/structured output/contexto) filtram candidatos antes de custo, seguindo a semântica fail-closed do `ModelExecutionProfileResolver`: capacidade desconhecida não prova suporte; o operador pode destravar via override de execution profile, sem probe de rede;
    - baixa confiança, `unknown`, sinais contraditórios ou ausência de done criteria suficientes não podem ser tratados como evidência de trabalho sidekick-safe: a escolha conservadora é o primeiro leader compatível, com `low_confidence`/`ambiguous_requirements` na telemetria; somente evidência positiva de trabalho bem delimitado/low-risk pode iniciar em sidekick.
  - A run filha deve receber uma cadeia reordenada `chain:{escolhido,...}` sem duplicados, preservando fallback técnico apenas entre candidatos permitidos pelo risco classificado. Para trabalho low/medium, a ordem dos não escolhidos permanece sidekicks depois leaders, como hoje. Para trabalho high/critical, security-sensitive ou correctness-critical, a cadeia deve conter somente candidatos leader compatíveis; se o(s) leader(s) falharem tecnicamente, a run falha em vez de fazer downgrade automático para sidekick.
  - Como `chain:` serializada perde a fronteira Leader/Sidekick, o dispatch deve persistir um plano estrutural aditivo na run filha — por exemplo kv `r:{run}:fusion.plan` com `{source,routerMode,candidates:[{model,role,declaredIndex}]}` — `source` fechado como `inherited_fusion` ou `explicit_fusion`, contendo somente ids, roles fechados (`leader|sidekick`) e índices. Routing, recovery e telemetria da filha usam esse plano; ausência do plano em chains antigas/manuais significa comportamento estático legado. O plano deve ser gravado antes de a run filha ser enfileirada/iniciada; se essa persistência falhar, o dispatch falha em vez de iniciar uma chain dinâmica sem roles.
  - Delegações aninhadas dentro do depth permitido devem propagar esse plano (ou subconjunto filtrado por constraints) para descendentes. Uma run filha `chain:` herdada não volta a depender apenas de `fusion.sidekick` do pai imediato; o roteador resolve o default do próximo nível a partir do plano herdado, respeitando maxDepth/spawns/tier. Chain manual sem plano continua fora do dynamic routing.
  - Constraints já existentes (`strictTools`, `maxDepth`, max tier herdado, output schema, isolation profile, workspace, approval preset) devem continuar propagadas sem ampliação.
  - Se tier/capability filtering não deixar nenhum candidato que satisfaça o mínimo exigido pelo risco, o dispatch falha com erro estrutural claro em vez de degradar silenciosamente a qualidade. Códigos estruturais iniciais fechados: `no_model_in_tier`, `capability_gap`, `fusion_plan_persist_failed` e `invalid_routing_state`; eles não podem incluir prompt/conteúdo do handoff.
  - Correção de persistent sidekick: no resume de chat persistente sem override explícito, o default deve ser o primeiro modelo/cadeia persistida em `childChat.ModelsJson` (ou metadata equivalente), não o ref Fusion do pai. O override explícito continua vencendo.
  - Warm-cache affinity do persistent sidekick: o executor deve persistir o último leaf dinâmico conhecido do chat em kv aditivo `c:{chat}:routing.lastLeaf` (atualizado em switch/conclusão). Se o leaf usado pela última run daquele chat ainda for válido/compatível e o novo handoff não exigir escalada por risco, complexidade, struggle ou capability, o resume deve manter esse leaf como primeiro candidato em vez de reordenar para outro sidekick declarado. A preferência declarada entre sidekicks nunca vence warm affinity no dispatch; uma troca dentro do mesmo role só pode ocorrer depois, numa compaction segura da run retomada. Mudança obrigatória por escalada/capability/invalidade registra os códigos estruturais da causa; manutenção do leaf registra `cache_affinity`, e troca aproveitando compaction registra `cache_opportunity`.
  - Para sidekick persistente, classificação/seleção/resume devem ocorrer dentro do `SidekickGate` já existente, evitando que dispatches concorrentes escolham cadeias divergentes para o mesmo chat.
  - O primeiro dispatch e resumes subsequentes devem registrar telemetria `select_child_candidate` com trigger `delegate_dispatch` ou `child_resume`, reason codes e confidence.
- **Input → Output:** dispatch `delegate_task` sem override → child run com cadeia inicial compatível e auditável.

### RF-005: Switching seguro mid-session

- **Description:** Permitir trocar o leaf ativo da mesma run durante a sessão em fronteiras seguras, especialmente quando compaction já invalida cache, sem repetir ferramentas nem perder o histórico.
- **Rules:**
  - `switch_candidate` só pode ocorrer:
    1. no início da run antes da primeira chamada;
    2. imediatamente antes da próxima chamada ao provider numa fronteira de rodada, depois que todas as tool calls da rodada anterior já foram concluídas;
    3. imediatamente após `compaction_applied`/overflow compaction, antes da retry/provider call que consumirá a janela compactada.
  - Seam interna obrigatória: adicionar um callback tipado de routing ao tool loop executado depois de steer/context notes/user-edits e antes de `SnapshotLoopAsync`, `CheckBudgetAsync` e `AnnounceRoundAsync`. Somente esse callback pode mutar `ToolLoopMutable.Request` para o novo leaf, garantindo que checkpoint, budget, context usage e provider call da mesma rodada já usem o leaf novo. Em overflow compaction, a decisão deve ser aplicada dentro/imediatamente após `CompactOverflowAsync` e antes da retry; callbacks como `CompactOverflowAttemptAsync` não podem continuar capturando o request antigo.
  - Na run raiz, o candidato declarado inicial é o baseline conservador. Downgrade já em `run_start` exige confiança `high`, sinais estruturais independentes e classe/risco permitidos pela matriz do modo; confiança low/medium ou ambiguidade preserva o primeiro leader declarado. Em modo `quality`, não há downgrade inicial.
  - Nunca trocar durante streaming ativo, execução de tool, batch paralelo de tools, aprovação pendente, cancellation/stop/pause terminal ou recovery inconsistente. O executor deve reler cancellation/status imediatamente antes de mutar o leaf; decisão calculada antes de um cancelamento não pode ser aplicada depois dele.
  - Dynamic switch não é fallback/retry: ele continua a mesma run e o mesmo journal de tools. Portanto tool side effects já ocorridos não bloqueiam o switch em si, mas aumentam o risco e devem ser considerados pelo classificador.
  - Antes de trocar para um candidato de outro provider/family, o executor deve validar que o histórico de tool calls/results atual pode ser serializado pelo novo provider sem perda semântica. Se não puder, downgrade/switch em round boundary é proibido; em compaction só é permitido se a janela compactada preservar o journal/resultados necessários em forma compatível. Nunca descartar tool results, ids ou mutations silenciosamente para viabilizar a troca; incompatibilidade gera `hold`/`capability_gap` ou falha estrutural quando não houver candidato utilizável.
  - Fallback técnico por falha de provedor continua separado e conservador: ele só avança candidatos enquanto `sideEffectFree` conforme SPEC-20261225 e nunca após cancelamento.
  - Escalada para candidato com role Leader é permitida por high/critical risk, alta complexidade, struggle repetido, relatório/incorrectness crítico ou capability gap.
  - Downgrade para candidato com role Sidekick só é permitido quando:
    - modo permite conforme RF-003;
    - risco e `taskClass` estão dentro do permitido para downgrade pelo modo efetivo na matriz do RF-003;
    - não há trabalho correctness-critical, security-sensitive, migração/destruição de dados, permissões, secrets ou ambiguidade pendente;
    - a janela efetiva do novo leaf comporta a próxima chamada com output reserve/safety margin, ou a compaction recém-aplicada/pendente reduz o contexto o suficiente antes da chamada; caso contrário a decisão é `hold` com `context_pressure`/`capability_gap`;
    - boundary é compaction, salvo seleção inicial em `run_start` (ainda sem cache a preservar) ou exceção crítica de budget/compatibilidade devidamente telemetrada.
  - Se o Leader conceptual foi rebaixado para executar trabalho mecânico e depois há trabalho mutante/de risco a finalizar, o router deve planejar retorno a um leader antes da revisão final quando houver candidato leader compatível. Quando `require_leader_review` dispara com leaf atual não-leader, a decisão deve carregar `nextCandidate` leader e o switch deve ocorrer antes da rodada de revisão.
  - Mapeamento mínimo de `cachePolicy`: downgrade normal usa `compaction_required`; escalada em `balanced` usa `compaction_preferred`; escalada high/critical/capability gap em `quality`/`economy` pode usar `round_boundary_allowed`; decisões que não trocam leaf usam `not_applicable`. Exceção crítica de budget/compatibilidade deve ser telemetrada com `budget_pressure`/`capability_gap` e não pode violar hard risk.
  - Trocas devem respeitar cooldown/histerese do RF-002 e nunca oscilar A→B→A sem mudança material de sinais.
  - Dynamic switch não pode transformar a ordem original em armadilha de fallback: como a cadeia Fusion principal é leaders→sidekicks e a cadeia filha típica é sidekicks→leaders, o executor deve recomputar a sequência de fallback técnico de forma role-aware após cada switch. Regra determinística:
    1. trabalho high/critical/security-sensitive/correctness-critical só pode cair para leaders compatíveis;
    2. trabalho low/medium pode usar todos os candidatos compatíveis, ordenados primeiro pelos candidatos ainda não esgotados do mesmo role do leaf atual na ordem declarada e depois pelos candidatos do outro role na ordem declarada;
    3. candidatos que já sofreram falha técnica terminal nesta run ficam excluídos; candidatos abandonados apenas por dynamic switch permanecem elegíveis;
    4. capabilities/tier/contexto filtram antes da ordem.
    Exemplo obrigatório: se a run principal low/medium foi rebaixada para `S1` e `S1` falha tecnicamente antes de side effects, os candidatos restantes compatíveis (`S2`, depois leaders ainda não esgotados) não podem ser descartados só porque leaders apareciam antes de `S1` na ref original. Em trabalho high/critical, a sequência nunca inclui downgrade para sidekick.
  - A posição/índice telemetrado deve identificar o candidato no plano dinâmico e, quando houver reordenação, preservar também `declaredIndex`/posição declarada para auditoria. Nunca reinterpretar switch dinâmico como consumo de tentativa de fallback técnico.
  - Contadores de retry/timeout/falha devem ser por leaf e persistir se o router sair e voltar para o mesmo candidato na mesma run; dynamic switch não reseta nem consome esses contadores. Um leaf que esgotou seu orçamento técnico fica marcado como esgotado para a sequência role-aware daquela run.
  - Falhas técnicas devem ser atribuídas ao leaf ativo no momento da chamada que falhou, lido do `FusionRoutingState`; nunca ao leaf inicial capturado no request. Se a falha acontecer antes da primeira mutação dinâmica, a atribuição coincide com o leaf inicial.
- **Input → Output:** sinais + boundary segura → leaf ativo alterado ou mantido com evidência estrutural.

### RF-006: Re-resolução de perfil, contexto e recovery após switch

- **Description:** Trocar o leaf ativo deve reresolver todos os parâmetros dependentes de modelo e persistir o estado necessário para recovery consistente.
- **Rules:**
  - Após qualquer switch, antes da próxima chamada ao provider, devem ser recalculados para o novo leaf: execution profile, context window, output reserve, safety margin, max output tokens, reasoning/effort variant, structured output mode, outlet rules, estimativa de janela e planeamento de compaction.
  - O prompt de orquestração Fusion não pode afirmar que o leaf inicial é permanentemente o Leader nem conter identidade de modelo que fique falsa após switch. Ele deve ser reescrito de forma role-based/estável; quando necessário, o executor injeta uma nota estrutural curta de mudança de leaf em vez de reescrever o histórico inteiro fora de compaction.
  - O `ContextCompactionService`, hard wait, overflow compaction e summarizer devem passar a usar o leaf ativo efetivo, não `run.Model` composto nem o leaf antigo. Quando a decisão de switch já foi tomada antes da compactação ser executada, a própria compactação/summarizer já usa o novo leaf; quando a decisão só surge depois de `compaction_applied`, a próxima chamada usa o novo leaf e o evento deixa essa ordem explícita.
  - `ChatCompletionRequest` é um record imutável e callbacks atuais capturam o request inicial. A implementação não pode depender desses captures para modelo/custo/contexto: executor/pipeline devem compartilhar um estado de routing ativo ou resolver o leaf no momento de cada callback (`OnOverflowCompactAsync`, `OnContextUsageAsync`, budget, outlet rules, checkpoint e telemetria).
  - Estado em memória: criar um `FusionRoutingState` interno por execução, compartilhado entre `RunWithFallbackAsync` e o tool loop. Ele deve conter leaf/candidato ativo, papel, posição dinâmica, `declaredIndex`, sequência efetiva, cooldown/histerese, contadores por leaf e fingerprint da última decisão. O pipeline só muta esse estado dentro da seam segura; o fallback técnico lê esse estado ao calcular a próxima posição. Nunca usar o `request.Model` inicial como verdade depois que uma tentativa começou.
  - `run.Model` permanece o ref original para proveniência/auditoria; o leaf ativo deve ser persistido em kv/metadata compatível:
    - manter `r:{run}:fusion.active` para refs Fusion;
    - adicionar `r:{run}:routing.active` como contrato neutro para fusion/chain/adaptive quando aplicável;
    - adicionar `c:{chat}:routing.lastLeaf` para warm-cache affinity em resumes posteriores;
    - quando ambos existirem, `r:{run}:routing.active` é o valor autoritativo e `r:{run}:fusion.active` é um espelho de compatibilidade que deve receber o mesmo leaf; leitores antigos continuam funcionando e se apenas uma existir, ela pode ser usada; divergência entre as duas deve ser tratada como recovery inconsistente/hold, nunca escolha silenciosa;
    - preservar compatibilidade com leitores existentes.
  - `RunLoopCheckpoint` e `RunResumePlan` devem incluir de forma aditiva e backward-compatible: leaf ativo, contadores/exhaustion por leaf, cooldown/histerese e fingerprint da última decisão relevante. Ao retomar, o executor não pode reverter silenciosamente para o primeiro candidato, resetar falhas já esgotadas nem repetir/oscilar decisões se o kv/checkpoint indicar estado válido.
  - Se o leaf persistido ficou inválido/indisponível/fora do tier no momento da retomada, deve haver decisão estrutural de `hold`/`switch_candidate` para candidato válido dentro do plano, nunca falha silenciosa nem uso fora da cadeia; se nenhum candidato válido restar, a retomada falha com erro estrutural claro.
  - A representação deve ser aditiva sem migration: campos novos em JSON devem ter default/null tolerado por snapshots antigos.
- **Input → Output:** switch persistido → próxima chamada e resume usam o leaf correto com perfil recalculado.

### RF-007: Gates de qualidade Leader/Sidekick

- **Description:** Incorporar guardrails que preservem a doutrina central do Fusion: o Leader planeja, resolve ambiguidade, delega, monitora e revisa; o Sidekick executa trabalho bem delimitado.
- **Rules:**
  - Atualizar o prompt Fusion para orientar que trabalho mecânico/verificação recorrente use preferencialmente sidekick persistente por workstream (`persistent:true` + `sidekick_id` estável), com handoff congelado e relatório estruturado.
  - Se o Leader executar diretamente 3 ou mais ações mecânicas/mutantes consecutivas sem delegar (default configurável `fusion.routing.delegationAdviceThreshold=3`), o sistema pode injetar uma nota `[fusion_router]` recomendando delegação; essa recomendação não deve se repetir mais de uma vez a cada 4 rounds.
  - Classificar trabalho mutante do filho por evidência estrutural do journal/tools — edições/escritas/remoções de arquivo, comandos classificados como mutantes/destrutivos pelo `CommandRiskClassifier`, diffs/artefatos produzidos — não apenas por prosa do relatório.
  - Validar estruturalmente o contrato de relatório do sidekick em waits/results síncronos: seções mínimas `## Done`, `## Evidence`, `## Deviations`, `## Pending`.
  - Relatório incompleto não pode ser tratado como plenamente confiável: o tool result deve conter aviso estrutural `report_contract_status=incomplete` e a decisão deve ser telemetrada. Não é obrigatório reescrever ou executar uma nova chamada automaticamente nesta fatia.
  - Turn-end guard de Fusion: a revisão exigida é da run orquestradora/pai, não uma auto-revisão do sidekick. Se um sidekick executou trabalho mutante ou correctness-relevant e não houve evidência estrutural de revisão posterior do Leader/main agent (leitura/diff/teste/validação ou follow-up de correção), a primeira tentativa da run pai de finalizar deve receber um reminder de revisão. Se o leaf ativo da run pai estiver rebaixado para sidekick, o router deve planejar retorno a um leader compatível antes dessa rodada de revisão conforme RF-005.
  - O gate é capado em 1 nudge por relatório filho para evitar loop. Ele não tenta provar correção nem parsear justificativa livre: evidência estrutural de revisão evita o nudge; após o nudge, a finalização posterior só é permitida quando o leaf ativo é de role leader. Um leaf sidekick não pode satisfazer o gate com prosa — é preciso escalar para leader compatível antes da rodada de revisão. Se não houver leader compatível disponível para a revisão obrigatória, a run deve falhar/parar com erro estrutural claro em vez de finalizar silenciosamente sem revisão.
  - Em modo `quality`, o gate também dispara para trabalho mutante direto de alto risco ainda não verificado. Em `balanced`/`economy`, o foco é trabalho mutante delegado, mas trabalho mutante direto executado enquanto o leaf ativo da run pai é sidekick também exige retorno a leader para revisão; trabalho estritamente read-only/verificação sem mutations não dispara só por estar em sidekick.
  - Nada nesse RF pode ampliar permissões/tools, ignorar approval, executar comandos extras fora do contrato do agente ou transformar relatório textual em prova de correção.
- **Input → Output:** sidekick report + journal da run → revisão exigida/recomendada ou finalização permitida com evidência.

### RF-008: Atribuição de uso por leaf/step e cache

- **Description:** Medir corretamente o uso de cada candidato concreto, incluindo tokens de cache reportados pelo provider, para viabilizar análise de custo do Fusion.
- **Rules:**
  - Estender de forma aditiva `RoundUsage`, `StepUsage` e checkpoint/recovery com:
    - `modelId` do leaf efetivo no step, preservando a variante exata do candidato (ex.: `model#high`); a resolução de tarifa continua usando o base model conforme regra atual de custo;
    - `cachedTokens` e `cacheWriteTokens` quando reportados pelo provider.
  - Campos novos devem ser opcionais/nullable e snapshots antigos devem continuar deserializando.
  - `ProviderUsage`/usage de step deve ganhar contadores aditivos normalizados `billableInputTokens` e `billableOutputTokens` (ou equivalente) sem substituir `promptTokens`/`completionTokens` crus reportados. A normalização é provider-specific e precisa ser pinada por fixtures/docs oficiais:
    - em contratos onde cached tokens são subconjunto do prompt total (ex.: OpenAI e Gemini no contrato atual), não somar cache outra vez;
    - no contrato Anthropic atual, `input_tokens` exclui `cache_read_input_tokens` e `cache_creation_input_tokens`; o total billable de input é a soma das três buckets;
    - reasoning/thinking segue a semântica do provider: quando o campo de output já é o total billable inclusivo, não somar reasoning de novo; quando o provider separa thoughts billable de candidates, incluí-los no output billable. Se a sobreposição não for comprovada, degradar cobertura em vez de arriscar dupla contagem.
  - A medição por leaf deve cobrir todas as chamadas de provider controladas pela run que esta SPEC movimenta: steps do tool loop, compactação nativa/fallback/summarizer e classificador LLM do router. Chamadas auxiliares não devem ser fingidas como steps do tool loop; elas precisam aparecer em metadata/agregados aditivos por categoria (`compaction`, `router_classifier`), com leaf/modelo exato e os mesmos contadores de tokens/cache/cobertura. Se a seam non-streaming atual de `ProviderService.CompleteAsync` descartar usage ao retornar apenas texto, a implementação deve estender essa seam interna para preservar `ProviderUsage`; quando o provider realmente não reportar usage, a cobertura degrada para parcial/desconhecida em vez de tratar a chamada como custo zero.
  - `run.MetaJson.usage.perStep[]` deve incluir `model`, `billableInputTokens`, `billableOutputTokens`, `cachedTokens` e `cacheWriteTokens` quando conhecidos. Para evitar crescimento ilimitado de metadata, essa lista é diagnóstica e capada em 200 entradas (primeiras 100 + últimas 100, ordenadas por step), com `perStepTruncated=true` quando houver omissão.
  - `run.MetaJson.usage.perModel[]` é o agregado autoritativo e completo de steps/tokens billable/cache/custo por leaf; cálculo de custo e budget não podem depender da lista capada `perStep`. Ele agrega steps e chamadas auxiliares capturadas no total do leaf, enquanto `usage.auxiliary[]` separa as auxiliares por categoria+leaf. `steps` nunca conta compactação/classificador; chamadas auxiliares não representam progresso do tool loop.
  - `usage.auxiliary[]` é uma lista agregada por `(category, model)` com categorias fechadas iniciais `compaction` e `router_classifier`, campos `calls`, `model`, contadores crus/billable/cache quando reportados e `costUsd` quando calculável. Uma chamada executada sem usage reportado pode aparecer com `calls` e campos de tokens/custo omitidos/null; isso contribui para cobertura parcial/desconhecida, nunca para zero inventado.
  - `RunUsageRecord.ModelId` permanece o ref original por compatibilidade; o detalhe leaf fica em metadata. Não há migration de usage nesta fatia. Quando houver cobertura parcial ou cache sem tarifa, `RunUsageRecord.CostUsd` deve preservar o melhor valor conservador disponível para enforcement mensal/cadeia, sem apresentá-lo como exato; quando não houver base nenhuma de custo, permanece `null`. O significado exato/estimado é explicado em `run.MetaJson.usage.costCoverage`/`costMethod` e na superfície Fusion.
  - Durante a run, o veto de budget por rodada deve manter acumulador por leaf a partir dos steps já atribuídos. Ele usa a soma alocada por leaf quando todas as folhas acumuladas têm taxa input/output conhecida — com `cache_unpriced` tratado como estimativa de enforcement, não garantia matemática de upper bound — e fallback conservador quando qualquer folha é desconhecida. A atribuição por leaf não pode enfraquecer o enforcement existente por run/cadeia: limites `usdPerRun`/mensais continuam incluindo descendentes finalizados conforme a implementação atual.
  - Cálculo de custo:
    - quando todas as folhas usadas possuem taxas `cost.input`/`cost.output` conhecidas, `costUsd` da run deve ser a soma por leaf de `billableInputTokens × inputRate + billableOutputTokens × outputRate`;
    - quando alguma folha não possui taxa, não inventar zero nem preço: marcar cobertura como parcial e manter enforcement/conservadorismo separado;
    - budget enforcement deve usar custo alocado quando completo/`cache_unpriced` e fallback conservador por ref composto quando parcial/desconhecido. Esse enforcement permanece best-effort nas dimensões de cache sem tarifa ou quando chamadas controladas não reportam usage: ele não pode prometer upper bound matemático quando o provider tem multiplicadores/descontos de cache não representados na metadata ou quando uma chamada billable não expõe contadores.
  - O tratamento de cached tokens para custo não deve ser inventado. Nesta fatia, eles são métricas obrigatórias quando reportados; tarifas diferenciadas de cache só poderão entrar se metadata explícita futura definir `cacheRead`/`cacheWrite`. Ausência de campo do provider é `null`/omitido, nunca zero; zero só pode ser persistido quando o provider explicitamente reportou zero.
  - `costCoverage` e `costMethod` têm semânticas distintas e fechadas:
    - `costCoverage`: `leaf_exact` (todas as chamadas controladas atribuíveis reportaram usage e todas as folhas/dimensões billable usadas têm taxa suficiente), `cache_unpriced` (há alocação completa por leaf, mas tokens de cache reportados não têm tarifa explícita; o total é estimativa, não exato nem upper bound garantido), `partial_leaf_known` (apenas parte das folhas/chamadas controladas tem usage e taxa input/output suficientes) ou `unknown` (sem base suficiente). Quando mais de uma condição de degradação existir, usar a cobertura mais conservadora na ordem `unknown` > `partial_leaf_known` > `cache_unpriced` > `leaf_exact`;
    - `costMethod`: `leaf_allocated` (soma por leaf segundo taxas configuradas; quando coverage é `cache_unpriced`, esse total é estimativa), `composite_upper_bound` (fallback conservador pelo maior input/output entre folhas declaradas — upper bound apenas para a dimensão de escolha do leaf, não para multiplicadores/descontos de cache ausentes) ou `unavailable` (não publicar total).
  - Se houver tokens de cache reportados sem tarifas explícitas de cache, `costCoverage=cache_unpriced` mesmo quando a alocação por leaf é conhecida; nesse caso `costMethod` permanece `leaf_allocated`, mas consumidores devem rotular o total como estimativa e nunca como custo exato/upper bound garantido.
- **Input → Output:** provider usage + leaf ativo por step/chamada auxiliar → usage metadata e ledger coerentes, sem custo inventado.

### RF-009: Métricas de economia/ROI e superfície de usage

- **Description:** Expor métricas transparentes de custo/delegação/cache para comprovar ou refutar a economia do Fusion, sem afirmações de marketing.
- **Rules:**
  - Adicionar ao response existente de usage do chat um objeto aditivo `fusion` quando houver runs Fusion/chain associadas, sem remover ou alterar campos já consumidos. O bloco deve agregar runs diretas do chat e descendentes owner-scoped pela cadeia `ParentRunId` com profundidade máxima 4, reutilizando a mesma disciplina de `RunUsageLedgerService.ChainCostUsdAsync`. Clientes antigos devem ignorar o objeto; o cliente deste repo deve tolerar respostas antigas sem `fusion`.
  - Métricas mínimas:
    - quantidade de runs filhas delegadas dentro do plano Fusion/chain herdado, excluindo delegações externas/manuais sem plano;
    - tokens/steps/custo por leaf model exato (incluindo variant/effort) quando conhecido;
    - tokens lidos/gravados em cache quando reportados;
    - contagem de decisões por ação (`select_child_candidate`, `switch_candidate`, `recommend_delegation`, `require_leader_review`);
    - razão de tokens/steps executados por sidekick versus leader quando atribuíveis;
    - reutilização de sidekick persistente (`persistentSidekickReuseCount`) e dispatches cold start versus warm resume quando inferíveis estruturalmente;
    - calls/tokens/custo do classificador LLM quando habilitado e das chamadas de compactação/summarizer atribuíveis à run, por categoria e leaf quando conhecido;
    - `leaderBaselineCostUsd` e `estimatedAvoidedCostUsd` quando taxas do primeiro leader e das folhas forem conhecidas.
  - Fórmula obrigatoriamente transparente: baseline usa os mesmos tokens observados tarifados como se tudo tivesse executado no primeiro leader; o resultado é uma estimativa de upper-bound/avoided cost, não ROI exato nem promessa de economia.
  - Se qualquer taxa necessária estiver ausente, os campos estimados devem ser omitidos/null e `costCoverage` deve indicar parcial/desconhecido. Quando houver cache reportado sem tarifa explícita (`cache_unpriced`), `estimatedAvoidedCostUsd` também deve ser omitido; tokens de cache continuam visíveis como métrica operacional, mas não viram economia monetária inventada.
  - A UI pode exibir essas métricas no painel de workspace/usage com label explícito de estimativa; nunca como economia garantida.
- **Input → Output:** usage/ledger/metadata → métricas auditáveis de Fusion por chat/run.

### RF-010: Telemetria estrutural e explicabilidade na UI

- **Description:** Estender `routing_decision` e a UI para explicar decisões positivas do roteador dinâmico, mantendo compatibilidade com consumidores existentes.
- **Rules:**
  - O evento `routing_decision` existente deve aceitar novas ações e campos aditivos, sem remover os atuais.
  - Emissão deve ser significativa, não um evento por round: publicar ações efetivas (`select_child_candidate`, `switch_candidate`, `require_leader_review`, `recommend_delegation` quando injetada), vetos/holds materiais e mudanças de estado; `keep_candidate` repetido sem mudança de sinais não deve ir ao log/SSE. Um `hold` repetido pelo mesmo fingerprint/cooldown é coalescido.
  - Campos aditivos mínimos: `routerMode`, `decisionSource`, `trigger`, `boundary`, `reasonCodes`, `confidence`, `cachePolicy`, `candidateRole`, `nextCandidateRole`, `boundarySafe`, `cooldownActive`, `effectiveCandidateCount` quando houver sequência dinâmica, `childRunId`/`childChatId` quando aplicável, `reportContractStatus` quando aplicável.
  - `candidateCount` permanece o total do plano original por compatibilidade; o campo aditivo `effectiveCandidateCount` reflete a sequência dinâmica efetiva da decisão. `position`/`nextPosition` identificam a posição zero-based nessa sequência efetiva; `declaredIndex`/`nextDeclaredIndex` preservam a posição zero-based no par Fusion original declarado pelo usuário. Sem reordenação, os valores coincidem.
  - O publisher não pode continuar resolvendo `candidate`/`nextCandidate` apenas pela lista estática original do `ModelRoutingPlan`; ele deve receber a sequência dinâmica efetiva/`FusionRoutingState` da decisão. Quando a decisão for fallback técnico sem reordenação, a sequência efetiva coincide com a original e o payload permanece compatível.
  - `reportContractStatus`, quando presente, é fechado: `complete`, `incomplete` ou `not_applicable`.
  - `reasonCodes` são tokens snake_case fechados/controlados; nunca texto livre derivado de prompt.
  - `ChatStreamService` deve parsear `routing_decision`; eventos desconhecidos continuam forward-compatible.
  - `ChatView`/`RunActivityFeed` deve exibir uma trilha compacta de routing com texto localizado, por exemplo:
    - `Fusion: sidekick promovido ao leader após compactação — alta complexidade`;
    - `Fusion: delegação recomendada — trabalho mecânico`;
    - `Fusion: revisão do leader exigida — relatório delegado mutante`.
  - O painel deve permitir abrir metadados estruturais da decisão sem expor payload sensível.
  - `ModelSelector` deve exibir o seletor de modo do router apenas quando Fusion estiver selecionado e persistir a preferência localmente; o texto deve deixar claro que a escolha vale para runs novas e não altera retroativamente a run ativa.
  - i18n deve ser completo nos 8 locales; a11y com rótulos claros e foco/teclado preservados.
- **Input → Output:** evento estrutural → timeline/chip explicativo e controle compreensível do usuário.

### RF-011: Eval harness de custo/qualidade do router

- **Description:** Reutilizar o eval harness existente para medir impacto do dynamic routing em qualidade, custo, cache, delegação e revisão.
- **Rules:**
  - Criar dataset/fixture owner-scoped com categorias mínimas:
    1. remoção/renomeação mecânica;
    2. verificação lenta/test/build;
    3. exploração de código;
    4. feature implementation média;
    5. feature implementation difícil/ambígua;
    6. correctness-critical/data-analysis/security-sensitive;
    7. follow-up que muda de complexidade no meio;
    8. tarefa com contexto longo que força compaction.
  - Comparar no mínimo: leader-only, `fusion` router `off`, `balanced`, `economy`, `quality` quando houver modelos configurados. `EvalRunInput` deve aceitar `params.fusionRouter` de forma aditiva; `builtin:eval_harness` deve expor `fusionRouter` como argumento scalar opcional de `create_run`, com a mesma validação; `EvalRun.ParamsJson` deve persistir o mapa validado para o runner background reproduzir exatamente o modo avaliado. `agent` permanece apenas no campo top-level já existente; `params.agent` é reservado/proibido para evitar precedência ambígua.
  - Métricas reportadas: pass@k/mean score, custo total conhecido e `costCoverage`/`costMethod`, tokens por papel/leaf, razão de delegação, switches por run, switches em compaction, cache read/write, review gates, falhas e relatórios incompletos.
  - Deve haver testes determinísticos de policy independentes de provider real; eval real é evidência complementar, não prerequisito para testes unitários.
  - Nenhuma meta numérica de economia pode ser copiada do blog. O relatório deve apresentar resultado medido e limitações; como gate mínimo de aceite, a suíte correctness-critical não pode apresentar regressão em relação ao baseline leader-only no harness de referência configurado.
  - Falhas/instabilidade de provider devem ser classificadas separadamente de regressão causada por routing.
- **Input → Output:** eval runs comparativos → relatório de custo/qualidade e evidência de segurança do router.

### RF-012: Segurança, privacidade e degradação controlada

- **Description:** O router deve degradar para o comportamento estático atual em qualquer falha interna e nunca comprometer segurança/permissões/privacidade.
- **Rules:**
  - Erro de classificador, erro de leitura de configuração ou payload LLM inválido → `hold` determinístico e comportamento atual; nunca falhar a run por routing advisory.
  - Nenhum candidato pode ser inventado. Todo leaf precisa existir no plano declarado e passar pelos gates existentes de catálogo, budget/tier, visão/tools/contexto/structured output.
  - Strict tools, allowlist de comandos/agents, approval preset, max tier, profundidade máxima e isolation profile herdados não podem ser ampliados por routing.
  - Cancellation nunca causa switch/advance; pause/resume não pode trocar leaf fora de fronteira válida.
  - Telemetria/logs devem passar por teste de vazamento estrutural: proibido incluir prompts, conteúdo de mensagens, corpos de provider, exceções, comandos, argumentos de tools, URLs com credenciais, arquivos, segredos, cookies ou PII.
  - Não persistir transcript adicional para classificação além do que a run já persiste; sinais derivados devem ser estruturais e de vida útil da run.
  - Documentação deve deixar claro que dynamic routing é uma política local da run/chat, não aprendizado global nem garantia de qualidade/custo.
- **Input → Output:** falha ou input adverso → hold/fallback seguro e telemetria estrutural limpa.

**Business rules / invariants:**

- **INV-001:** Nunca reexecutar tool side effects nem reinterpretar dynamic switch como retry/fallback técnico.
- **INV-002:** Nunca avançar/trocar candidato após cancelamento nem durante execução de tool/streaming ativo.
- **INV-003:** O roteador dinâmico nunca escolhe candidato fora da cadeia declarada, fora do catálogo visível ou acima do tier permitido. Isso não altera o caminho existente de `model`/`agent` explícito: escolhas explícitas podem referenciar modelos válidos fora do plano Fusion e continuam sujeitas apenas às validações atuais de catálogo/tier/constraints.
- **INV-004:** Escolha explícita de `model` ou de `agent` com modelo/papel resolvível vence o roteador; `agent` sem modelo preserva persona/constraints mas não impede seleção dinâmica do leaf. Seleção manual Fusion permanece disponível.
- **INV-005:** Nunca fazer downgrade de trabalho `high`/`critical`, security-sensitive ou correctness-critical; revisão final do Leader é obrigatória para trabalho mutante delegado ou executado enquanto o leaf ativo é sidekick.
- **INV-006:** Telemetria é estritamente estrutural e sem conteúdo sensível; chaves internas de routing não vazam para payloads de provider.
- **INV-007:** Custo, cache e savings nunca são inventados; ausência de dados é explícita.
- **INV-008:** O fallback técnico existente por falha de provider permanece compatível e não pode ser enfraquecido.
- **INV-009:** Compactação/reidratação/recovery existentes não podem perder mensagens, tool journal, constraints ou leaf ativo válido; dynamic switch também não pode descartar ou reescrever tool results/ids de forma semanticamente lossy apenas para agradar outro provider.
- **INV-010:** O roteador é uma política local da run/chat; nada de reputação global ou compartilhamento de sinais entre usuários.

## 5. API Contract

### 5.1 Enqueue de run com modo do router

Não há endpoint novo. O contrato existente `POST /api/v1/chats/{chatId}/messages` passa a aceitar semanticamente a chave `fusionRouter` dentro do objeto `params` já existente.

**Auth:** `Bearer` da sessão corporativa / JWT.

**Request:**

```json
{
  "content": "Refatore e verifique o módulo de autenticação.",
  "model": "fusion:leader-1,leader-2>sidekick-1,sidekick-2",
  "params": {
    "fusionRouter": "balanced"
  }
}
```

**Valores aceitos:** `off`, `economy`, `balanced`, `quality` (case-insensitive; persistir token minúsculo).

**Expected errors:** `400 validation` para valor inválido; `401 auth`; `403 forbidden`; `404 not found`; `409 conflict` conforme contrato atual. Erros usam o shape já existente do endpoint, sem novo contrato nem conteúdo do prompt/segredos.

### 5.2 Evento aditivo `routing_decision`

SSE/backlog existente da run. Exemplo de decisão dinâmica de switch em compaction:

```json
{
  "type": "routing_decision",
  "runId": "run-123",
  "kind": "fusion",
  "action": "switch_candidate",
  "candidate": "sidekick-1",
  "nextCandidate": "leader-1",
  "position": 2,
  "nextPosition": 0,
  "declaredIndex": 2,
  "nextDeclaredIndex": 0,
  "candidateCount": 4,
  "failureClass": null,
  "retryable": null,
  "sideEffectFree": false,
  "boundarySafe": true,
  "costPolicy": "budget_tier_gate",
  "qualityPolicy": "declared_order",
  "maxAttemptsPerCandidate": 6,
  "maxConsecutiveTimeoutsPerCandidate": 3,
  "requestTimeoutSeconds": 100,
  "streamIdleTimeoutSeconds": 45,
  "routerMode": "balanced",
  "decisionSource": "deterministic",
  "trigger": "repeated_tool_failure",
  "boundary": "overflow_compaction",
  "reasonCodes": ["high_complexity", "repeated_tool_failure"],
  "confidence": "high",
  "cachePolicy": "compaction_preferred",
  "candidateRole": "sidekick",
  "nextCandidateRole": "leader",
  "cooldownActive": false
}
```

Outras ações usam o mesmo envelope:

```json
{
  "type": "routing_decision",
  "runId": "parent-run",
  "kind": "fusion",
  "action": "select_child_candidate",
  "candidate": null,
  "nextCandidate": "leader-1",
  "position": null,
  "nextPosition": 0,
  "nextDeclaredIndex": 0,
  "candidateCount": 4,
  "routerMode": "balanced",
  "decisionSource": "deterministic",
  "trigger": "delegate_dispatch",
  "boundary": "dispatch",
  "reasonCodes": ["correctness_critical", "high_complexity"],
  "confidence": "high",
  "candidateRole": null,
  "nextCandidateRole": "leader",
  "childRunId": "child-run",
  "sideEffectFree": true,
  "boundarySafe": true
}
```

**Semântica de segurança:** `sideEffectFree` continua descrevendo o gate de fallback técnico; ele não é pré-requisito de dynamic switch. `boundarySafe` é o campo que afirma que a troca ocorreu numa fronteira válida sem ferramenta/streaming em voo.

**Privacidade:** model ids e reason codes são permitidos por serem estruturais; prompts, mensagens, exceções, corpos de provider, argumentos, comandos, URLs e conteúdo são proibidos.

### 5.3 Metadata de usage por run

**Auth:** `Bearer` da sessão corporativa / JWT, owner-scoped.

`GET /api/v1/chats/{chatId}/runs/{runId}` continua com o envelope atual. `meta.usage` passa a admitir campos aditivos:

```json
{
  "usage": {
    "steps": 7,
    "promptTokens": 120000,
    "completionTokens": 9000,
    "reasoningTokens": 1500,
    "billableInputTokens": 120000,
    "billableOutputTokens": 9000,
    "cachedTokens": 82000,
    "cacheWriteTokens": 30000,
    "costUsd": 0.184321,
    "costCoverage": "cache_unpriced",
    "costMethod": "leaf_allocated",
    "perStep": [
      {
        "step": 3,
        "model": "sidekick-1",
        "promptTokens": 18000,
        "completionTokens": 1200,
        "reasoningTokens": 100,
        "billableInputTokens": 18000,
        "billableOutputTokens": 1200,
        "cachedTokens": 14000,
        "cacheWriteTokens": 3000
      }
    ],
    "perStepTruncated": false,
    "perModel": [
      {
        "model": "leader-1",
        "steps": 2,
        "promptTokens": 45000,
        "completionTokens": 3500,
        "billableInputTokens": 45000,
        "billableOutputTokens": 3500,
        "cachedTokens": 20000,
        "cacheWriteTokens": 5000,
        "costUsd": 0.11
      },
      {
        "model": "sidekick-1",
        "steps": 5,
        "promptTokens": 75000,
        "completionTokens": 5500,
        "billableInputTokens": 75000,
        "billableOutputTokens": 5500,
        "cachedTokens": 62000,
        "cacheWriteTokens": 25000,
        "costUsd": 0.074321
      }
    ],
    "auxiliary": [
      {
        "category": "compaction",
        "model": "leader-1",
        "calls": 1,
        "promptTokens": 10000,
        "completionTokens": 1000,
        "billableInputTokens": 10000,
        "billableOutputTokens": 1000,
        "cachedTokens": 5000,
        "cacheWriteTokens": 2000,
        "costUsd": 0.02
      }
    ]
  }
}
```

Se dados faltarem, campos são omitidos/null e nunca substituídos por zero inventado. No exemplo, `perModel` inclui steps e a compactação capturada; `auxiliary` separa essa chamada por categoria+leaf e `steps` continua contando somente rounds do tool loop.

### 5.4 Usage agregado de chat com bloco Fusion

**Auth:** `Bearer` da sessão corporativa / JWT, owner-scoped.

`GET /api/v1/usage/chats/{chatId}` mantém `totals`, `models` e `runs`. Bloco aditivo:

```json
{
  "chatId": "chat-1",
  "totals": {},
  "models": [],
  "runs": [],
  "fusion": {
    "delegatedRuns": 3,
    "leafModels": [
      {
        "modelId": "leader-1",
        "steps": 4,
        "promptTokens": 50000,
        "completionTokens": 4000,
        "billableInputTokens": 50000,
        "billableOutputTokens": 4000,
        "cachedTokens": 10000,
        "cacheWriteTokens": 4000,
        "costUsd": 0.12
      }
    ],
    "routingDecisions": {
      "select_child_candidate": 3,
      "recommend_delegation": 2,
      "switch_candidate": 1,
      "require_leader_review": 1
    },
    "persistentSidekickReuseCount": 2,
    "warmResumeCount": 2,
    "coldStartCount": 1,
    "auxiliaryUsage": [
      {
        "category": "compaction",
        "modelId": "leader-1",
        "calls": 1,
        "promptTokens": 10000,
        "completionTokens": 1000,
        "billableInputTokens": 10000,
        "billableOutputTokens": 1000,
        "costUsd": 0.02
      }
    ],
    "cachedTokens": 82000,
    "cacheWriteTokens": 30000,
    "leaderBaselineCostUsd": null,
    "estimatedAvoidedCostUsd": null,
    "costCoverage": "cache_unpriced",
    "costMethod": "leaf_allocated"
  }
}
```

`leafModels` agrega tokens/custo de steps e auxiliares capturados por leaf; `steps` permanece restrito ao tool loop e `auxiliaryUsage` separa chamadas de compactação/classificador por categoria+leaf. `leaderBaselineCostUsd`/`estimatedAvoidedCostUsd` são estimativas explicadas pela fórmula do RF-009 e devem ser omitidos quando a cobertura de taxas for insuficiente — inclusive no exemplo acima, porque há cache reportado sem tarifa explícita.

### 5.5 Eval run com params reproduzíveis

**Auth:** `Bearer` da sessão corporativa / JWT, owner-scoped.

`POST /api/v1/evals/runs` mantém campos atuais e passa a aceitar o objeto aditivo `params` para reproduzir o modo avaliado. Nesta SPEC, a única chave permitida é `fusionRouter`; chaves desconhecidas são rejeitadas para não criar um canal persistente/amplo de parâmetros sem revisão.

**Request:**

```json
{
  "datasetId": "dataset-123",
  "modelId": "fusion:leader-1>sidekick-1",
  "agent": null,
  "k": 1,
  "concurrency": 2,
  "toolset": null,
  "params": {
    "fusionRouter": "balanced"
  }
}
```

**Regras de contrato:**

- `params` é opcional; ausência preserva exatamente o comportamento atual.
- Valores devem ser escalares JSON (`string`, `number`, `boolean` ou `null`); arrays/objetos aninhados são rejeitados na borda com `400 validation` para evitar contrato implícito instável.
- `params` aceita somente a chave `fusionRouter` nesta fatia; qualquer chave desconhecida retorna `400 validation`. Novas chaves exigem atualização explícita desta SPEC/contrato.
- `fusionRouter` aceita somente `off`, `economy`, `balanced`, `quality`; valores inválidos retornam `400 validation` antes de enfileirar trabalho.
- `EvalRun.ParamsJson` persiste o mapa validado de forma aditiva e `GET /api/v1/evals/runs/{id}` o ecoa como `params` para auditoria/reprodução; listagens compactas podem omiti-lo.
- `params.agent` é reservado e retorna `400 validation`; o campo top-level `agent` continua sendo a única forma de escolher a persona da avaliação. O runner background mescla esse campo top-level no request final sem permitir duplicidade.

**Expected errors:** `400 validation` | `401 auth` | `404 dataset_not_found` — sempre em formato genérico e sem incluir conteúdo sensível dos params.

## 6. Acceptance Criteria

### Cenários BDD

- [ ] **Dado** uma run `fusion:L1,L2>S1,S2` em modo `balanced`, **quando** o Leader despacha `delegate_task` sem `model`/`agent` para uma subtarefa mecânica de baixo risco, **então** a run filha usa cadeia iniciada em `S1` e o evento `select_child_candidate` registra razão `mechanical_task`.
- [ ] **Dado** a mesma configuração, **quando** a subtarefa é classificada como correctness-critical/high complexity com alta confiança, **então** a cadeia filha começa no primeiro leader compatível e o evento explica `correctness_critical`/`high_complexity` sem expor o prompt.
- [ ] **Dado** um dispatch com `model` explícito válido — mesmo fora do plano Fusion — **quando** o roteador discordaria da escolha, **então** o modelo explícito é preservado e a decisão aparece apenas como telemetria/hold.
- [ ] **Dado** um dispatch com `agent` que declara `model`/`role:` resolvível, **quando** o roteador recomendaria outro candidato, **então** o modelo do agente prevalece; se o agente não declara modelo, o roteador pode escolher o candidato sem alterar prompt/tools/constraints da persona.
- [ ] **Dado** um sidekick persistente criado com cadeia sidekick, **quando** um dispatch posterior resume o mesmo chat sem override, **então** a run retomada usa a cadeia/modelo do chat filho persistente em vez do ref Fusion do pai.
- [ ] **Dado** um persistent sidekick cuja última leaf válida foi `S2`, **quando** um novo handoff low/medium sem requisitos novos resume o chat, **então** o candidato inicial permanece `S2` por cache affinity em vez de saltar para outro sidekick declarado sem necessidade.
- [ ] **Dado** uma run filha criada por delegação dinâmica, **quando** seu modelo serializado é `chain:`, **então** o kv/metadata do plano preserva roles Leader/Sidekick, índices declarados e modo do router para switching, recovery e telemetria sem depender de heurística pela ordem.
- [ ] **Dado** uma run raiz cujo pedido inicial é mecânico/low-risk com evidência estrutural alta, **quando** o modo permite downgrade em `run_start`, **então** o router pode iniciar no sidekick compatível; com confiança low/medium ou ambiguidade, o primeiro leader declarado é preservado.
- [ ] **Dado** uma run filha em `S1` com falhas repetidas de teste e alta confiança, **quando** uma compaction é aplicada antes da próxima chamada, **então** o executor pode trocar o leaf para um leader compatível, emite `switch_candidate` com `boundary=overflow_compaction`/`compaction` e continua o mesmo journal de tools sem reexecutá-lo.
- [ ] **Dado** uma tentativa de switch durante execução de tool ou batch paralelo, **quando** a fronteira não é segura, **então** a decisão fica `hold` e nenhuma troca ocorre até a próxima fronteira válida.
- [ ] **Dado** trabalho high/critical, **quando** o modo é `economy` ou `balanced`, **então** nenhum downgrade é executado, mesmo que a tarefa pareça mecânica.
- [ ] **Dado** uma run principal dinamicamente rebaixada para `S1`, **quando** `S1` sofre falha técnica de provedor antes de qualquer tool side effect, **então** o fallback técnico considera `S2` e os leaders compatíveis conforme a sequência role-aware, em vez de falhar apenas porque os leaders apareciam antes de `S1` na ref Fusion original.
- [ ] **Dado** uma run escalada para leader por trabalho high/critical, **quando** esse leader falha tecnicamente, **então** o fallback automático não desce para sidekick; ele usa outro leader compatível ou falha com evidência estrutural.
- [ ] **Dado** modo `quality`, **quando** struggle/high risk é detectado, **então** a escalada pode ocorrer na próxima fronteira de rodada sem esperar compaction, mas nunca durante tool execution.
- [ ] **Dado** um leaf alterado mid-run, **quando** a próxima chamada ao provider é montada, **então** o payload usa o novo leaf e context window/output reserve/reasoning/structured output são recalculados para ele.
- [ ] **Dado** um candidato sem suporte conhecido a tools, **quando** a run depende de tool calling, **então** o router não seleciona nem troca para esse candidato; a decisão registra `capability_gap` e o comportamento permanece em candidato compatível ou falha de validação existente.
- [ ] **Dado** uma run reiniciada após checkpoint com leaf dinâmico, **quando** o recovery planner reconstrói a run, **então** o leaf persistido válido é preservado e não ocorre reversão silenciosa ao primeiro candidato.
- [ ] **Dado** um sidekick que produziu trabalho mutante com relatório completo, **quando** o Leader tenta finalizar sem nenhuma evidência estrutural de revisão posterior, **então** o turn-end guard injeta no máximo um reminder `require_leader_review` por relatório e registra evento estrutural.
- [ ] **Dado** a run raiz dinamicamente rebaixada para sidekick que executou mutations, **quando** ela tenta finalizar sem revisão em leader, **então** o guard exige retorno a um leader compatível antes da revisão final; se não executou mutations, o gate não dispara apenas pelo downgrade.
- [ ] **Dado** um relatório de sidekick sem `## Evidence` ou outra seção obrigatória, **quando** o wait/result retorna ao Leader, **então** o resultado contém aviso `report_contract_status=incomplete` e o roteador não o trata como evidência plena.
- [ ] **Dado** um Leader executando três ações mecânicas/mutantes consecutivas sem delegar, **quando** o limiar configurado é atingido, **então** uma recomendação `[fusion_router]` de delegação é injetada no máximo uma vez a cada quatro rounds.
- [ ] **Dado** steps executados por dois leaf models diferentes, **quando** a run termina e todas as taxas input/output são conhecidas, **então** `meta.usage.perStep` identifica o leaf por step, `perModel` agrega cada leaf e `costUsd` é a soma alocada por leaf segundo essas taxas.
- [ ] **Dado** uma compactação/summarizer ou classificador LLM executada pela run, **quando** a metadata final de usage é gravada, **então** a chamada auxiliar aparece por categoria e leaf sem virar step fictício; se o provider não reportar usage, a cobertura degrada explicitamente em vez de registrar custo zero inventado.
- [ ] **Dado** cache read/write reportado sem tarifas explícitas de cache, **quando** o custo é calculado, **então** a alocação por leaf permanece disponível, mas `costCoverage` é `cache_unpriced` e a UI/contrato tratam o total como estimativa, não exato nem upper bound garantido.
- [ ] **Dado** uma folha sem taxa de custo conhecida, **quando** a run termina, **então** o sistema não inventa preço, marca cobertura parcial/desconhecida e budget enforcement usa fallback conservador documentado.
- [ ] **Dado** provider Anthropic/Gemini reportando cache read/write, **quando** o step é persistido, **então** os contadores aparecem em usage metadata sem alterar custo inventado.
- [ ] **Dado** eventos `routing_decision` no SSE/backlog, **quando** o cliente consome o stream, **então** o parser reconhece o evento e a UI exibe uma explicação compacta localizada sem dados sensíveis.
- [ ] **Dado** o seletor Fusion aberto, **quando** o usuário escolhe modo `economy`, **então** a preferência é persistida localmente e o próximo enqueue envia `params.fusionRouter=economy`.
- [ ] **Dado** um eval run criado com `params.fusionRouter=economy`, **quando** o runner background executa os casos, **então** cada chat efêmero recebe o mesmo modo persistido em `EvalRun.ParamsJson` e `GET /api/v1/evals/runs/{id}` expõe o mapa para auditoria.
- [ ] **Dado** uma run com `params.fusionRouter`, **quando** o payload de qualquer provider é montado, **então** a chave interna `fusionRouter` não aparece no corpo serializado nem vaza para logs/telemetria de provider.
- [ ] **Dado** um payload de telemetria de routing, **quando** auditado, **então** não contém prompt, conteúdo, comando, argumento de tool, exceção, corpo de provider, URL sensível, segredo ou PII.
- [ ] **Dado** o eval dataset de referência, **quando** executado contra leader-only e modos do router em ambiente configurado, **então** o relatório compara score/custo/delegação/switches/cache/revisões e separa falha de provider de regressão de routing.
- [ ] **Dado** a suíte correctness-critical de referência, **quando** o modo `balanced` é avaliado no harness configurado, **então** não há regressão de score em relação ao baseline leader-only ou a divergência é documentada como bloqueadora antes da aprovação final da implementação.
- [ ] **Dado** classificador LLM desligado/indisponível, **quando** a run executa, **então** a camada determinística continua funcionando e a indisponibilidade não falha a run.
- [ ] **Dado** `fusion.routing.enabled=false`, **quando** uma run Fusion executa, **então** o comportamento é indistinguível do Fusion estático atual, incluindo apenas o fallback técnico já existente e nenhuma decisão dinâmica.
- [ ] **Dado** cancelamento/stop da run, **quando** há decisão pendente de switch/advance, **então** nenhuma troca é executada e o status final permanece compatível com cancelamento.

### Edge cases

| Cenário | Entrada / condição | Comportamento esperado |
| --- | --- | --- |
| Confiança baixa | sinais contraditórios ou insuficientes | `hold`; preserva ordem/candidato atual; telemetria opcional sem ação |
| Cooldown ativo | switch recente há menos de 2 rounds | nova decisão de switch vira `hold` com `cooldownActive=true`, salvo escalada critical/compatibilidade |
| Oscilação A→B→A | sinais não mudaram materialmente | bloquear reversão por histerese |
| Leaf persistido inválido | modelo removido do catálogo ou tier reduzido antes do resume | escolher próximo candidato válido do plano ou falhar com erro estrutural sem sair da cadeia |
| Nenhum candidato no mínimo de risco | max tier herdado exclui todos os leaders em tarefa critical | dispatch falha estruturalmente; nunca degrada para sidekick silenciosamente |
| Provider failure + dynamic switch simultâneos | falha técnica ocorre antes da fronteira | fallback técnico segue regra `sideEffectFree`; dynamic switch não mascara nem duplica a decisão |
| Sem compaction disponível | compaction falha ou não dispara | `balanced`/`economy` não fazem downgrade; escalada pode ocorrer em round conforme modo |
| Capacidade desconhecida | modelo custom sem metadata de tools/vision | fail-closed para seleção dinâmica; operador pode configurar execution-profile override, sem probe automático |
| Tool journal incompatível | switch cross-provider não consegue serializar calls/results sem perda | `hold`/`capability_gap` ou falha estrutural; nunca descartar/reescrever tool results silenciosamente |
| Relatório incompleto repetido | sidekick omite seções em múltiplos relatórios | aviso estrutural em cada resultado, mas review nudge capado por relatório; Leader decide correção |
| Sidekick sem mutations | exploração/read-only | review gate não dispara só por delegação; telemetria permanece |
| Cost metadata parcial | um leaf conhecido e outro desconhecido | não publicar custo total como exato; marcar parcial e usar fallback conservador best-effort para enforcement |
| Cache não reportado | provider sem campos | omitir métricas de cache; nunca assumir zero como hit/miss |
| Usage auxiliar indisponível | provider non-streaming não reporta usage para compaction/classificador | marcar cobertura parcial/desconhecida; nunca contabilizar a chamada como zero nem fingir step de tool loop |
| Router mode inválido | `params.fusionRouter="fast"` | rejeição 400/validation antes de criar run/gasto |
| Eval params aninhados | `params={"fusionRouter":{"mode":"economy"}}` | rejeição 400/validation na borda; nenhum EvalRun é enfileirado |
| Evento fora de ordem/replay | backlog SSE reapresenta decisões antigas | UI usa seq/timestamp do evento e não reexecuta efeitos locais duplicados |
| Chain não herdada de Fusion | `chain:a,b` digitado manualmente | dynamic routing Fusion está fora desta fatia; vale somente o fallback técnico já existente, sem delegação/review Fusion |
| Mensagem direta no chat do sidekick | usuário envia mensagem manualmente num persistent sidekick fora de um dispatch/resume | comportamento de chain manual existente; dynamic routing só retorna quando um dispatch/resume dentro do `SidekickGate` gravar o plano da nova run |
| Adaptive pool | `adaptive:m1,m2` | fora do router Fusion nesta fatia; sticky/fallback existentes preservados |
| Combo | `combo:{id}` | fora do router Fusion nesta fatia; seleção/cooldown do combo e comportamento composto existente não ganham routing dinâmico extra |
| Agente externo | `agent:"ext:..."` ou outpost | roteador Fusion não interfere; modelo/execução seguem o contrato do agente externo |
| Effort com cadeia herdada | `delegate_task` com `effort` mas sem direct model válido | preserva `delegate_effort_composite_unsupported`; router não contorna a restrição |
| Modo válido em modelo não composto | `model="plain-model"`, `fusionRouter=economy` | valor é validado mas não produz dynamic routing; nenhum erro depois da validação do token |

## 7. Task Plan (agent execution)

> Esta entrega imediata produz apenas a SPEC (`Docs`). As tarefas abaixo orientam a implementação futura após aprovação explícita e fragmentação em issues.

- [ ] **T1 — Discovery e contrato de sinais:** reler os arquivos da seção 3, confirmar nomes/seams atuais, desenhar `FusionRoutingContracts` e casos de teste puros do controlador.
- [ ] **T2 — Policy/classifier red-green:** implementar controlador determinístico, modos, cooldown/histerese, reason codes, vetoes e testes unitários sem provider.
- [ ] **T3 — Delegação dinâmica:** integrar `DelegateTaskBuiltinTool`, seleção/reordenação da cadeia filha, precedência explícita, constraints e correção de resume persistente.
- [ ] **T4 — Switching executor:** integrar fronteiras de rodada/compaction no `ChatPipeline`/`ChatRunExecutor`, mutação segura do leaf ativo, re-resolução de perfil/contexto e eventos.
- [ ] **T5 — Recovery/persistência:** persistir leaf ativo em kv/checkpoint, compatibilizar snapshots antigos, testar restart/resume e leaf inválido.
- [ ] **T6 — Quality gates:** atualizar prompt Fusion, detector de trabalho mecânico direto, parser do contrato de relatório, warning estrutural e turn-end review gate capado.
- [ ] **T7 — Usage/cache/cost:** propagar leaf/cache em `RoundUsage`/`StepUsage`, atualizar meta/ledger/budget, perModel/perStep, costCoverage e testes de não-invenção de custo.
- [ ] **T8 — API/UI/telemetria:** parser cliente de `routing_decision`, timeline/chips, seletor de modo, painel de usage Fusion, i18n e a11y.
- [ ] **T9 — Eval harness e regressão:** montar dataset/fixture de referência, comparar baselines/modos, documentar resultados e bloquear regressão correctness-critical.
- [ ] **T10 — Validação final e PR:** build/testes completos, drift guards, docs bilíngues, revisão de segurança/privacidade, merge somente com CI verde e bookkeeping posterior da SPEC.

### 7.1 Validation Strategy

**Para esta entrega documental (`Docs`):**

- `python3 tools/check-spec-status.py` deve passar.
- `git diff --check` deve passar.
- Verificação estrutural: seções 0–9 presentes, requisitos numerados, invariants, contratos, BDD e edge cases consistentes.
- Nenhum segredo, token, credencial ou PII incluído.

**Para a implementação futura (`.NET` + `Blazor WASM`):**

- TDD: teste falhando antes de implementação em cada fatia.
- Testes unitários puros para policy/classifier/histerese/vetoes/seleção de candidato/cálculo de custo.
- Testes de integração de executor para compaction switch, tool-boundary safety, fallback técnico, recovery, delegate routing, persistent sidekick e review gates.
- Testes de contrato/API para `params.fusionRouter`, usage metadata, usage endpoint e evento SSE.
- Testes client para parser `routing_decision`, seleção/persistência de modo e renderização acessível.
- Cobertura mínima conforme gates do repositório; build Release sem warnings.
- Drift guards aplicáveis: `check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py`, `check-spec-status.py`, `check-docs-parity.py`.
- Eval harness documentado com resultados e limitações antes de considerar DoD completo.

## 8. Organization Guardrails

- **Branches:** nunca commitar diretamente em `main`, `master` ou `develop`; a implementação usará branch derivada aprovada após esta SPEC.
- **Workflows:** não modificar `.github/workflows/` nesta feature.
- **Registries:** não adicionar dependências externas; se uma dependência futura for proposta, exigir revisão humana e fonte aprovada.
- **API headers/auth:** preservar autenticação e owner scoping existentes; nenhum endpoint público novo sem revisão.
- **Security & Privacy:** não logar/persistir prompts, conteúdo, comandos, argumentos de tools, segredos, cookies, URLs credenciadas, corpos de provider ou PII em telemetria de routing.
- **Scope:** não expandir para `fusion:auto`, especialidades inferidas, aprendizado global ou benchmark público sem nova SPEC.
- **Architecture:** regras puras de policy fora do executor; executor apenas orquestra fronteiras/enforcement; UI consome eventos estruturais sem lógica de routing duplicada.
- **Data/migrations:** preferir contratos aditivos sem migration nesta fatia. A única exceção contemplada por esta SPEC é a migration aditiva de `EvalRun.ParamsJson`; qualquer migration adicional exige justificativa, rollback e revisão humana.
- **Fallback safety:** não contornar o gate de side effects, cancellation, strict tools, max tier, approval ou isolation profiles.
- **Tests:** produção exige testes; bugfix exige reprodução red primeiro.

## 9. Definition of Done

> Preenchido durante e após a implementação futura, não na aprovação inicial desta SPEC.

- [ ] Todos os requisitos RF-001 a RF-012 implementados ou desvios aprovados/documentados antes da implementação.
- [ ] Todos os invariantes INV-001 a INV-010 preservados.
- [ ] Todos os cenários BDD e edge cases da seção 6 cobertos por testes automatizados ou evidência equivalente.
- [ ] Dynamic switch comprovado em compaction/round boundary sem reexecução de tools e com perfil/contexto recalculados.
- [ ] Resume/recovery preserva leaf ativo válido e constraints.
- [ ] Usage/cost/cache por leaf comprovados sem invenção de dados.
- [ ] Telemetria estrutural passa por auditoria de vazamento.
- [ ] UI explica/controla routing com i18n completo e a11y preservada.
- [ ] Eval harness comparativo executado; regressão correctness-critical ausente ou bloqueadora documentada.
- [ ] Build, testes, drift guards e documentação bilíngue aprovados.
- [ ] Guardrails da seção 8 respeitados integralmente.

**Próxima ação após DoD completo:** atualizar `Status = Done`, arquivar a SPEC em `docs/specs/` em PR de bookkeeping e referenciar o PR de implementação.

## Open Questions / Pending Ambiguity

- Nenhuma bloqueante para manter esta SPEC como `Draft`. As decisões acima são propostas explícitas aguardando aprovação humana antes de implementação.

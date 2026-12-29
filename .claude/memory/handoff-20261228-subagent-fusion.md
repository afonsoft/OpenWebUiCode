# Handoff 2026-12-28 — SPEC subagent workspace + pesquisa Fusion

> Pausa solicitada pelo usuário: “faz uma pausa e salve em memoria tudo”. Não implementar código ao retomar; primeiro reconciliar estado do PR e confirmar próxima instrução.

## 1. Estado do trabalho já commitado — SPEC subagent parallel workspace

- Branch atual: `feature/devin-20261228-subagent-execution-screen`.
- Commit criado e pushed: `fce83a65c docs: specify subagent parallel workspace`.
- PR aberto: https://github.com/afonsoft/OpenWebUiCode/pull/1155 (`docs: specify subagent parallel workspace`).
- Arquivos criados no commit:
  - `.specs/SPEC-20261228-subagent-parallel-workspace.md` — SPEC completa, `Status: Draft`.
  - `tasks/plan.md` — plano de implementação com slices verticais e orquestração de sub-agentes.
  - `tasks/todo.md` — task board inicial.
- Validação local antes do commit:
  - `python3 tools/check-spec-status.py` → `OK: 1 SPECs em voo, 390 arquivados`.
  - `git diff --check` → OK.
  - Verificação estrutural das seções 0–9/RFs/INVs → OK.
- Não há implementação de código nesta entrega. A SPEC é documental e permanece `Draft` até aprovação explícita do usuário.

### Decisões de produto já confirmadas para a SPEC de sub-agentes

1. Adaptar a referência do Devin Cloud ao modelo real do repo (`Chat`, `ChatRun`, `delegate_task`), não copiar literalmente.
2. Usar máquina de **10 estados**: `loading`, `waiting`, `deciding`, `running`, `awaiting_input`, `paused`, `finished`, `error`, `cancelled`, `interrupted`.
3. Implementar escopo completo em uma única entrega futura, não MVP reduzido.
4. Enviar instrução, pausar, retomar, parar/cancelar e reexecutar são obrigatórios.
5. Síntese final consolidada por **LLM adicional**, persistida como artifact versionado, com fallback determinístico.
6. Workspace paralelo abre automaticamente quando há sub-agente ativo/recente, mas com controle/preferência do usuário.
7. Netos não viram colunas adicionais; ficam navegáveis dentro do transcript do sub-agente pai.
8. Máximo 3 painéis de conversa completos montados; overflow para N>3.
9. Retry de sub-agente deve criar nova run na mesma child chat, preservar constraints/vínculo e reconstruir histórico atual; não repetir transcript antigo cegamente nem ampliar permissões.

## 2. Estado do PR #1155 no momento da pausa

Snapshot de checks (`gh pr view 1155`):

- Sucesso: `submit-nuget`, CodeQL csharp/js, `Change classification`, secret scan, build .NET, workflow lint, Tailwind, dependency vulnerabilities, hadolint, Snyk, Blazor WASM Client Validation, CodeQL, GitGuardian.
- Falha: `PR test policy`.
- Ainda em andamento/fila no snapshot: `Tests + Coverage Gate (NUnit)`, `Docker Image Build`, `Gate / Security`.
- `mergeable=MERGEABLE`, `mergeStateStatus=UNSTABLE` por causa dos checks.

### Causa diagnosticada da falha `PR test policy`

- Job: https://github.com/afonsoft/OpenWebUiCode/actions/runs/52394025004/job/162065617918
- Log: `PR changes 8 production .cs file(s) but no file under tests/.`
- Isso é falso positivo de branch desatualizada, não mudança real deste PR.
- `scripts/check-pr-test-policy.sh` compara `git diff BASE HEAD` diretamente. Como `origin/main` avançou depois que a branch foi criada, o diff direto inclui arquivos de produção que já entraram na main.
- Estado local:
  - merge-base da branch com `origin/main`: `d1f1e1bcb test: resolve unused streaming captures (#1148)`.
  - `origin/main` atual no snapshot: `124a78d48 refactor(sonar): remove redundant null-forgiving operators (#1153)`.
  - `git diff --name-status origin/main...HEAD` mostra somente os 3 arquivos documentais deste PR.
- Próxima ação ao retomar: atualizar a branch com `main` (merge ou rebase, conforme preferência do repo/usuário) e push para recalcular o diff do PR; depois aguardar checks e tentar merge. Não modificar workflows nem contornar gates.

## 3. Pedido novo pendente — SPEC de melhorias do modo Fusion

Usuário pediu: “depois veja como melhorar o modo funsion, https://cognition.com/blog/devin-fusion baseado no devin cloud, crie uma nova specs com as melhorias para o modo funsion. e faz o commit e push na main desta specs.”

Interpretação: “funsion” = **Fusion**. Criar nova SPEC documental de melhorias do modo Fusion, commitar/pushar e mergear na main via PR (nunca push direto na main). Idealmente fazer isso depois de resolver/mergear o PR #1155, em branch separada baseada na main atualizada.

## 4. Pesquisa do artigo Devin Fusion já feita

Fonte: `https://cognition.com/blog/devin-fusion`, extraída com `npx defuddle parse ... --md` para `/tmp/devin-fusion.md` (arquivo temporário pode não persistir). Pontos essenciais:

- Devin Fusion é um harness multi-modelo que busca performance frontier com até ~60% menor custo.
- Duas técnicas centrais:
  1. **Sidekick approach**: dois agentes paralelos — um frontier/main agent e um sidekick econômico. Ambos são agentes capazes, com toolsets e contextos cacheados próprios.
  2. **Dynamic mid-session routing**: classificadores leves avaliam durante a execução quando mover trabalho entre main/sidekick ou trocar de modelo.
- O main/leader deve agir pouco diretamente: planejar, interpretar ambiguidade, decidir, revisar; por default delega e monitora.
- Benefício importante contra routers simples:
  - preserva inteligência frontier real;
  - lida com follow-ups/tarefas que mudam de complexidade no meio;
  - evita cache misses caros porque main e sidekick mantêm contextos persistentes/cacheados.
- Troca de modelo idealmente ocorre **durante compactação de contexto**, porque a compactação já causaria cache miss; assim o switch é “de graça”. Pode até fazer upgrade do sidekick sem voltar ao main.
- Exemplos do artigo: delegar testes lentos/verificação economizou ~62%; trabalho mecânico de remoção economizou ~32%; tarefas hard/mechanical podem até superar baseline, mas delegação incorreta em feature hard reduziu score — precisa de safeguard/classificador.
- Uso interno Cognition: 88% dos PRs mergeados foram dirigidos pelo router automatizado do Fusion.
- Lição estratégica: harness híbrido deve capturar forças relativas de modelos (UI testing, bug review, custo, open-source etc.).

## 5. Estado atual do Fusion no repositório — já mapeado

### SPECs implementadas relevantes

- `docs/specs/SPEC-20261106-adaptive-fusion-mode.md` (`Completed`) — cria ref virtual `fusion:{leader}>{sidekick}`; leader orquestra, sidekick é default dos sub-agentes.
- `docs/specs/SPEC-20261110-fusion-fallback-chain.md` (`Completed`) — aceita `fusion:{L1,L2}>{S1,S2}` com fallback ordenado; filhos herdam `chain:{sidekicks...,leaders...}`.
- `docs/specs/SPEC-20261225-typed-routing-fallback.md` (`Done`) — `ModelRoutingPolicy` tipada, falhas classificadas, evento `routing_decision`, gate de side effects.
- `docs/specs/SPEC-20261031-sidekick-orchestration.md` (`Completed`) — persistent sidekick, profiles `explore`/`general`, handoff disciplinado, retenção do lead, report contract.
- `docs/specs/SPEC-20261225-provider-cache-profiles.md` (`Done`) — execution profiles e prompt-cache mode explícito.
- `docs/specs/SPEC-20261013-model-roles.md` (`Completed`) — papéis `tasks`, `memory`, `advisor`; roteamento automático por conteúdo estava explicitamente fora de escopo na época.

### Implementação atual relevante

- `src/OpenWebUI.Application/Contracts/FusionModelRef.cs`
  - `fusion:{L1,L2}>{S1,S2}`, `chain:{m1,m2,...}`, `EffectiveChain`, `LeaderOrSelf`.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
  - `ApplyFusionPairingAsync` valida catálogo/budget, grava kvs `r:{run}:fusion.leader`, `fusion.sidekick`, `fusion.active`, injeta `FusionPrompt` e tools de orquestração.
  - fallback atual avança cadeia principalmente por falha de provedor, não por complexidade/qualidade.
  - `FusionPrompt` já orienta leader a planejar/revisar e delegar execução via `delegate_task`, com `team:true`, `persistent:true`, handoff `## Goal / ## Frozen inputs / ## Exact commands / ## Done criteria` e relatório `## Done / ## Evidence / ## Deviations / ## Pending`.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs`
  - filho herda kv `fusion.sidekick` quando não há `model`/`agent` explícito; persistent sidekick existe via `persistent:true` + `sidekick_id`.
- `src/OpenWebUI.Client/Components/ModelSelector.razor`
  - UI já tem seleção manual de Leader, Leader 2, Sidekick, Sidekick 2.
- `src/OpenWebUI.Infrastructure/Services/ModelRoutingPolicy.cs`
  - plano tipado para fusion/chain/adaptive, classes de falha, fallback por falha; não faz roteamento dinâmico por conteúdo/complexidade.
- `src/OpenWebUI.Infrastructure/Services/RunAdvisorService.cs`
  - advisor leve já lê transcript tail e aconselha; pode inspirar classificador de routing, mas hoje não decide modelo.
- `src/OpenWebUI.Infrastructure/Services/RunUsageLedgerService.cs`
  - ledger por run com tokens/custo quando provider reporta; `ChainCostUsdAsync` agrega filhos.
  - Atenção: `StepUsage` não carrega modelo por step; `ApplyUsageMetaAsync` registra `run.Model` composto e calcula custo por esse ref. Isso parece insuficiente para medir custo real por leaf ativa em fusion/chain/adaptive.
- `ChatWorkspacePanel` já exibe uso/custo por chat/modelo agregado, mas não routing explainability específica de Fusion.
- Compaction 3-tier existe (`ContextCompactionService`, spawn/apply/hard, overflow). Há seams em `PrepareRunContextAsync`, `CompactOverflowAttemptAsync` e `DrainContextNotesAsync`, mas nenhuma troca de modelo Fusion acoplada à compactação.

## 6. Gaps candidatos para a nova SPEC Fusion

Não escrever ainda como requisito final sem revisar/confirmar; estas são hipóteses fortes baseadas no artigo e no código:

1. **Dynamic mid-session routing ausente** — hoje fallback é reativo a falha de provedor. Não há classificadores leves que decidam escalar sidekick→leader, devolver leader→sidekick, trocar para modelo especialista ou ajustar candidato por tipo/complexidade da tarefa.
2. **Troca de modelo em compactação ausente** — o artigo recomenda trocar modelo quando compaction já invalida cache. Repo tem compactação robusta, mas não usa esses pontos como oportunidade de roteamento.
3. **Auto-pair/auto-router ausente** — picker exige seleção manual de leader/sidekick. Não há `fusion:auto`/política que escolha par por custo, capacidade, tier, cache, contexto, tools, visão ou especialidade.
4. **Telemetria/explicabilidade de decisões de roteamento insuficiente** — `routing_decision` cobre fallback/falha, mas não registra decisões positivas do tipo `delegate`, `keep_leader`, `escalate`, `downgrade`, `switch_at_compaction`, com razão estrutural/confiança/custo esperado.
5. **Custo real por leaf ativa provavelmente incorreto/incompleto** — usage ledger e `perStep` não distinguem qual candidato concreto executou cada step. Sem isso não dá para provar economia estilo Devin Fusion nem alimentar routing por custo.
6. **Qualidade/segurança do roteador ausente** — não há eval harness específico para medir regressão de qualidade por delegação/escalonamento, nem política de rollback para tarefas correctness-critical.
7. **Controle de usuário/transparência** — UI não mostra claramente por que o Fusion escolheu/delegou/trocou modelo, nem permite ajustar agressividade do router (`economizar`, `balanceado`, `qualidade máxima`).
8. **Sidekick persistente existe, mas talvez subutilizado** — prompt recomenda persistent quando precisa memória, mas não há política clara de sidekick padrão por missão/workstream, métricas de cache/contexto reutilizado ou lifecycle explícita.
9. **Doutrina lead/sidekick já parcialmente implementada** — handoff/frozen inputs/lead retention existem; não duplicar isso na nova SPEC. Melhorias devem focar no que falta: routing dinâmico, switching cache-efficient, medição, controle e eval.
10. **Task-type/model-specialty routing** — artigo menciona modelos melhores em UI testing, bug review etc.; repo tem capabilities/execution profiles, mas não especialidades declarativas consumidas pelo Fusion.

## 7. Leituras ainda recomendadas antes de escrever a SPEC Fusion

- `tests/OpenWebUI.Api.Tests/FusionModeTests.cs` — cobertura atual e comportamento esperado.
- Restante de `src/OpenWebUI.Infrastructure/Services/ModelRoutingPolicy.cs` — eventos/contratos tipados.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` regiões de fallback/compaction/usage — confirmar exatamente onde plugar switching.
- `src/OpenWebUI.Infrastructure/Services/ContextCompactionService.cs` — hooks/eventos de compaction e possibilidade de callback.
- `src/OpenWebUI.Infrastructure/Services/ModelExecutionProfileResolver.cs` + `model-capabilities.json` — capacidades disponíveis para auto-pair.
- `src/OpenWebUI.Infrastructure/Services/BudgetPolicyService.cs` — tiers/cost rates.
- `src/OpenWebUI.Api/Endpoints/UsageEndpoints.cs` e `ChatWorkspacePanel.razor` — superfícies de usage/cost existentes.
- `docs/specs/SPEC-20261219-eval-builder.md` e eval harness — como medir quality regressions do router.

## 8. Slug e escopo prováveis da nova SPEC

Slug sugerido: `fusion-dynamic-routing` (ou `fusion-mid-session-routing`).

Escopo provável:
- classificador leve de roteamento por task/complexidade/risco;
- decisões tipadas `delegate/keep/escalate/downgrade/switch` com telemetria estrutural;
- switching em compaction/fronteiras seguras, nunca no meio de efeitos colaterais;
- auto-pair/autopilot opcional preservando seleção manual;
- usage/cost accounting por leaf/modelo efetivo por step;
- UI mínima de explicabilidade/controle;
- eval harness para custo/qualidade;
- segurança: nunca downgradear correctness-critical sem leader review, nunca ampliar permissões/tier.

Fora de escopo provável:
- copiar Devin Cloud literalmente;
- benchmark público FrontierCode;
- trocar engine de compaction;
- pricing exato inventado;
- roteamento cross-user/global;
- alterar fallback já entregue exceto integração.

## 9. Estado de processo

- O watcher local `gh pr checks 1155 --watch` foi morto intencionalmente na pausa; isso não afeta o CI no GitHub.
- Não houve implementação de código nesta sessão.
- Ao retomar, primeiro rodar:
  - `git status --short --branch`
  - `gh pr view 1155 --json state,mergeable,mergeStateStatus,statusCheckRollup`
  - decidir se atualiza branch com main e continua merge do PR #1155.
- Depois criar branch nova a partir da main atualizada para a SPEC Fusion, por exemplo `feature/devin-20261228-fusion-dynamic-routing-spec` (ou data corrente se mudar).

## 10. Resolução da retomada (2026-12-29)

- O PR #1155 já estava `MERGED` ao reconstruir o estado; não foi necessário reabrir nem criar PR substituto.
- A branch Fusion foi atualizada sem conflitos para a `main` vigente, recebeu a SPEC completa `.specs/SPEC-20261229-fusion-dynamic-routing.md` como documento `Draft` e o PR #1184 foi mergeado em `main` em 2026-12-29 (`8a06feee1`).
- Uma revisão adversarial final identificou e corrigiu uma lacuna material: `CompleteAsync`/compactação/summarizer podiam descartar usage ao retornar apenas texto. A SPEC agora exige atribuição de chamadas auxiliares (`compaction`, `router_classifier`) por categoria+leaf, com degradação explícita de cobertura quando o provider não reporta usage.
- Nenhum código de produção foi implementado. A implementação continua bloqueada até aprovação explícita da SPEC.

# SPEC-20261205-stream-correction

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `stream-correction` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/Devin-20261205-stream-correction` |
| Ticket | `[sem Issue — usuário aprovou implementação direta em sequência]` |
| Status | `In implementation` |

## 1. User Story

**As a** usuário do agente de codificação
**I want** que o sistema detecte e corrija chamadas de ferramenta problemáticas o mais cedo possível
**So that** a run evite mutações erradas, loops de retry caros e desperdício de tokens antes que uma ação ruim seja executada.

**Problem context:**
A comparação aprovada em 2026-12-05 identificou TTSR do oh-my-pi como capacidade diferenciada: observar streams, interromper, injetar correção e tentar de novo. O OpenWebUiCode já possui hooks `PreToolUse`, advisor e waterfall de interceptors com veto/rewrite antes do dispatch; portanto a lacuna real é mais estreita que “não existe correção”: faltam regras determinísticas estruturadas, observação antecipada do stream de tool arguments quando viável e uma política explícita de intervenção/retry persistida.

## 2. Scope

**In scope:**
- Serviço de regras determinísticas de intervenção para tool calls críticas.
- Integração com o waterfall `tool.call` existente para veto/rewrite com mensagem corretiva estruturada.
- Observação incremental dos buffers de tool calls no streaming OpenAI-compatible para detectar problemas evidentes antes da completion quando arquiteturalmente contido.
- Política de retry/correção curta para erros recuperáveis de argumentos (JSON incompleto, patch malformado, path proibido, comando claramente destrutivo, segredo literal).
- Persistência mínima de intervenções na run/eventos para evitar repetição após compaction.
- Testes NUnit unitários e de pipeline/executor.

**Out of scope:**
- Implementação completa de TTSR com regex/AST/question engine e DSL de regras do oh-my-pi.
- Interrupção multi-provider garantida em Anthropic/Google/Ollama nesta v1 quando o streaming não expõe hook comum.
- Uso obrigatório de LLM auxiliar para avaliar stream.
- Alteração de protocolo de providers ou UI visual nova.
- Reescrita de comandos shell destrutivos para “tornar seguros”; ação default é veto/approval, não sanitização criativa.

## 3. Technical Context

**Where the change happens:** `OpenWebUI.Infrastructure/Runs`, `OpenWebUI.Infrastructure/Services/ProviderService.cs`, `OpenWebUI.Api/Runs/ChatRunExecutor.cs`, `OpenWebUI.Api/Completions/ChatPipeline.cs` e testes em `tests/OpenWebUI.Api.Tests`.

**Files to read before implementing:**
- `.specs/SPEC-20261205-stream-correction.md`
- `src/OpenWebUI.Infrastructure/Runs/RunInterceptorRunner.cs`
- `src/OpenWebUI.Infrastructure/Runs/RepeatToolGuard.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolArgRepair.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/CommandRiskClassifier.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/SecretScrubber.cs`
- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `tests/OpenWebUI.Api.Tests/RunInterceptorTests.cs` ou suíte equivalente existente

**Files to create or modify:**
```text
src/OpenWebUI.Infrastructure/Runs/StreamInterventionRuleService.cs
src/OpenWebUI.Infrastructure/Runs/CriticalToolCallGuard.cs
src/OpenWebUI.Infrastructure/Services/ProviderService.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
src/OpenWebUI.Api/Program.cs
tests/OpenWebUI.Api.Tests/StreamCorrectionTests.cs
```

## 4. Requirements

### RF-001: Regras determinísticas de intervenção
- **Description:** regras locais avaliam tool calls críticas e produzem decisão estruturada.
- **Input → Output:** `{toolName,argumentsJson,partial?}` retorna `{action:"pass|rewrite|veto|wait",reason,code,confidence}`.
- **Rules:** regras cobrem no mínimo JSON de arguments inválido/incompleto, patch claramente malformado, path proibido/secret path, comando destrutivo de alto risco e presença de secret literal; decisões são determinísticas e testáveis; nenhuma regra executa código arbitrário.

### RF-002: Integração com waterfall pre-dispatch
- **Description:** o guard vira interceptor no pipeline existente.
- **Rules:** veto retorna mensagem corretiva acionável ao modelo; rewrite só é permitido para reparos já determinísticos e seguros; falha interna do guard é fail-closed conforme `RunInterceptorRunner`; ordem/coexistência com `RepeatToolGuard` preservada.

### RF-003: Observação incremental contida
- **Description:** no streaming OpenAI-compatible, buffers parciais de tool calls alimentam o avaliador antes da completion quando isso não exigir alterar contratos externos.
- **Rules:** observação parcial nunca executa nem muta; só pode sinalizar `wait`/`veto` interno para decisão posterior ou abortar stream em caso implementado explicitamente; providers sem hook comum continuam cobertos pelo waterfall pre-dispatch.
- **Rules:** não emitir falsos positivos por fragmentos JSON parciais naturais; regras que dependem de JSON completo só disparam quando há evidência inequívoca.

### RF-004: Correção e retry curto
- **Description:** quando veto é recuperável, o resultado da tool orienta o modelo a corrigir e tentar novamente.
- **Rules:** mensagem inclui código do erro, campo/fragmento problemático truncado e instrução curta; intervenções repetidas com mesma assinatura não geram loop infinito — após limite configurável o veto é final; eventos estruturados registram `stream_intervention`/interceptor veto.

### RF-005: Persistência mínima através de compaction
- **Description:** assinaturas de intervenção relevantes sobrevivem no estado da run o suficiente para impedir repetição.
- **Rules:** usar eventos duráveis/snapshot de loop existentes; não criar migration SQLite; payload não contém segredos; compaction não remove o contador/assinatura necessário para o limite de repetição.

### RF-006: Segurança e observabilidade
- **Description:** intervenções são auditáveis e não vazam dados sensíveis.
- **Rules:** segredos detectados são redacted em logs/eventos; nenhum stream é gravado integralmente; métricas/logs incluem tool, código da regra e decisão, não argumentos completos; behavior default sem regras disparadas é custo próximo de zero.

## 5. API Contract

Não expõe endpoints HTTP novos. A interface é interna ao pipeline de runs/tools. Eventos SSE/duráveis podem incluir `stream_intervention` com `{tool,rule,action,reason}` truncado/scrubbed.

## 6. Acceptance Criteria

- [ ] **Given** arguments JSON deterministically reparável **when** tool call crítica passa pelo waterfall **then** rewrite usa o reparo existente e registra decisão.
- [ ] **Given** `apply_patch` com patch sem terminador/estrutura inválida **when** avaliado **then** veto corretivo ocorre antes do dispatch.
- [ ] **Given** `file_edit`/`apply_patch` mirando secret path **when** avaliado **then** veto ocorre antes da tool executar.
- [ ] **Given** `shell_exec` com comando claramente destrutivo fora de escopo permitido **when** avaliado **then** veto ou exigência de aprovação estruturada aparece antes da execução conforme política.
- [ ] **Given** arguments contendo secret literal conhecido **when** avaliado **then** veto/log/evento ficam redacted.
- [ ] **Given** fragmento parcial natural de JSON durante streaming **when** observado **then** não gera falso veto.
- [ ] **Given** evidência inequívoca em buffer parcial no streaming OpenAI-compatible **when** observada **then** decisão estruturada é produzida antes da execução final ou documentada como `wait` quando só pre-dispatch é possível.
- [ ] **Given** mesma assinatura de intervenção repetida além do limite **when** ocorre **then** veto final impede loop de retry.
- [ ] **Given** compaction da conversa **when** run continua **then** contador/assinatura mínima permanece disponível.
- [ ] **Given** falha interna do guard **when** waterfall executa **then** comportamento fail-closed existente é preservado.
- [ ] **Given** providers sem hook incremental **when** tool call completa **then** pre-dispatch continua protegendo a execução.

## 7. Task Plan

- [ ] **T1 — Red tests:** escrever testes das regras, veto/rewrite, anti-loop e não falsos positivos parciais.
- [ ] **T2 — Rule service:** implementar avaliador determinístico e assinatura de intervenção.
- [ ] **T3 — Interceptor:** integrar ao waterfall existente com mensagens corretivas.
- [ ] **T4 — Stream probe:** adicionar observação incremental contida no streaming OpenAI-compatible.
- [ ] **T5 — Persistence/events:** registrar intervenções e preservar contadores mínimos.
- [ ] **T6 — Validation:** testes focados, build Release e regressão ampla.
- [ ] **T7 — PR:** abrir PR dedicado, revisar, corrigir e mergear.

**Validation:** unit/integration tests; quality gate sem reduzir cobertura.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; PR dedicado por SPEC.
- Não alterar workflows do GitHub nem commitar secrets.
- Não executar código de regras externas nem LLM auxiliar obrigatório nesta v1.
- Não contornar approvals, hooks, interceptors existentes ou sandbox.
- Não gravar argumentos completos nem segredos em logs/eventos.
- Sem expandir escopo; mudanças relevantes exigem atualizar a SPEC primeiro.

## 9. Definition of Done

- [ ] Requisitos implementados.
- [ ] Critérios cobertos por testes.
- [ ] Edge cases tratados.
- [ ] Build/testes locais verdes.
- [ ] Guardrails respeitados.
- [ ] Sem PII/tokens em logs.

## Open Questions / Pending Ambiguity

- A interrupção física do stream antes do fim será implementada somente quando for arquiteturalmente contida no streaming OpenAI-compatible; quando não for segura, a v1 registra a observação e garante proteção pre-dispatch. Essa limitação é explícita e não altera o objetivo de evitar execução da ação ruim.

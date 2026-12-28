# SPEC-20261222-output-continuation-hardening

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `output-continuation-hardening` |
| Type | `Feature` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1797965824-output-continuation-hardening` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** operador/mantenedor do OpenWebUiCode
**I want** que a continuação existente após `finish_reason=length` tenha cap configurável e telemetria durável tipada
**So that** truncamentos de saída sejam auditáveis, limitados por política operacional e não dependam apenas de logs efêmeros.

**Problem context:**
`ChatPipeline` já implementa continuação automática após `finish_reason=length` com constante interna `MaxLengthContinuations = 3`. A análise dos blueprints `SPEC-SDD-03/05` mostrou que não é correto tratar essa continuação como inexistente; o gap real é hardening: cap configurável, eventos duráveis tipados e preservação explícita do comportamento atual. Esta é a primeira fatia executável dos blueprints arquiteturais, deliberadamente pequena e independente.

## 2. Scope

**In scope:**
- Tornar o cap de continuações por truncamento configurável pelo canal de configuração `AgentLoop:MaxLengthContinuations` / env `AgentLoop__MaxLengthContinuations`.
- Preservar default compatível `3`; permitir `0` como desligamento explícito; aplicar hard cap operacional máximo `10` com clamp determinístico.
- Emitir telemetria durável tipada `output_truncation_continued` quando uma continuação é injetada e `output_truncation_exhausted` quando o cap é atingido.
- Incluir somente metadata não sensível: round, continuation, maxContinuations, finishReason e contentChars; nunca incluir conteúdo do modelo.
- Testes NUnit do pipeline/callback e documentação pt-BR/en-US + `.env.exemplo`.

**Out of scope:**
- Alterar o comportamento default de continuar automaticamente.
- Continuar tool calls parciais ou malformed JSON; isso fica para slice posterior.
- Provider capability registry, structured output, prompt budgeter, sandbox/outposts/remote execution.
- Nova configuração user-facing em UI ou preferência por usuário.
- Modificar `.github/workflows/`.

## 3. Technical Context

**Where the change happens:**
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs` — cap efetivo, callback de truncamento e erro `output-limit`.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — leitura de `IConfiguration` e escrita dos eventos duráveis.
- `src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs` — novos tipos canônicos de evento.
- `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs` — fixtures existentes de continuação/output-limit.
- `.env.exemplo`, `docs/pt/RECURSOS-AGENTE.md`, `docs/en/AGENT-FEATURES.md` — documentação operacional bilíngue.

**Files to read before implementing:**
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs`
- `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs`
- `docs/sdd/specs/spec-03-agent-loop-and-orchestrator.md`
- `docs/sdd/specs/spec-05-phased-delivery-plan.md`

**Files to create or modify:**
```text
.specs/SPEC-20261222-output-continuation-hardening.md
src/OpenWebUI.Api/Completions/ChatPipeline.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
src/OpenWebUI.Infrastructure/Services/RunEventWriter.cs
tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs
.env.exemplo
docs/pt/RECURSOS-AGENTE.md
docs/en/AGENT-FEATURES.md
```

## 4. Requirements

### RF-001: Cap configurável com compatibilidade
- **Description:** O número máximo de continuações consecutivas por truncamento deve ser configurável sem alterar o default atual.
- **Rules:** default `3`; valor `0` desliga continuação; valores válidos passam por clamp para `[0,10]`; valor ausente/invaso não quebra a run; contagem continua resetando em steer/round boundary como hoje.
- **Input → Output:** configuração + finish reason `length` → cap efetivo usado pelo loop.

### RF-002: Telemetria durável tipada
- **Description:** Toda decisão de continuar ou exaurir o cap deve ser auditável em eventos duráveis.
- **Rules:** `output_truncation_continued` antes/ao injetar a continuação; `output_truncation_exhausted` antes de lançar `output-limit`; payload sem conteúdo do modelo nem args/secrets; falha de escrita segue o comportamento não fatal do `RunEventWriter`.
- **Input → Output:** truncamento detectado → evento persistido com metadata estruturada.

### RF-003: Preservação da semântica atual
- **Description:** A implementação não pode mudar quando continuações são permitidas.
- **Rules:** continuar somente quando finish reason normalizado indicar length/max tokens e `step.ToolCalls.Count == 0`; texto truncado entra como mensagem assistant; prompt de continuação permanece o mesmo; continuações contam no snapshot de recovery.
- **Input → Output:** mesma sequência de mensagens/requests para o caminho default.

### RF-004: Testes e documentação bilíngue
- **Description:** O hardening deve ser coberto por testes e operável sem leitura do código.
- **Rules:** testar default compatível, cap customizado, cap zero, payload de callback e preservação do prompt; documentar env var e eventos em pt-BR/en-US; documentar env var em `.env.exemplo`.
- **Input → Output:** fixtures → evidência verde; operador → configuração compreensível.

## 5. API Contract (if applicable)

Sem endpoint novo. Contratos internos aditivos:

```csharp
public sealed record OutputTruncationNotice(
    int Round,
    int Continuation,
    int MaxContinuations,
    string? FinishReason,
    int ContentChars,
    bool WillContinue);
```

Eventos duráveis:

```json
{
  "round": 1,
  "continuation": 1,
  "maxContinuations": 3,
  "finishReason": "length",
  "contentChars": 512
}
```

## 6. Acceptance Criteria

- [x] **Given** nenhuma configuração customizada **when** quatro respostas consecutivas terminam em `length` **then** o comportamento continua sendo 3 continuações e erro `output-limit` na quarta truncada.
- [x] **Given** cap efetivo `1` **when** duas respostas consecutivas terminam em `length` **then** somente uma continuação é injetada e a segunda encerra com `output-limit`.
- [x] **Given** cap efetivo `0` **when** a primeira resposta termina em `length` **then** nenhum prompt de continuação é enviado e o erro é `output-limit`.
- [x] **Given** uma continuação injetada **when** o callback é observado **then** o payload contém round/continuation/max/finishReason/contentChars e `WillContinue=true`, sem content.
- [x] **Given** cap atingido **when** o callback é observado **then** o payload tem `WillContinue=false` antes do erro.
- [x] **Given** uma run server-side **when** ocorre continuação ou exaustão **then** o executor grava o tipo durável correspondente via `RunEventWriter`.
- [x] **Given** documentação pt/en e `.env.exemplo` **when** inspecionadas **then** explicam default, zero, hard cap e eventos.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Finish `length` com tool calls | `step.ToolCalls.Count > 0` | não conta como continuação nem emite telemetry de continuação |
| Steer do usuário | boundary com nova mensagem | contador zera como hoje |
| Configuração ausente/inválida | env vazio/não numérico | default 3 sem falhar a run |
| Valor acima do hard cap | `99` | clamp para 10 |
| Payload de modelo sensível | texto truncado contém secret aparente | telemetria só carrega contagem/metadata, nunca content |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests:** adicionar fixtures de cap customizado/zero e payload de callback em `ProviderServiceTests`.
- [x] **T2 — Pipeline:** implementar opção/cap efetivo e callback `OnOutputTruncationAsync` preservando a semântica atual.
- [x] **T3 — Durable events:** adicionar tipos em `RunEventWriter` e wiring no `ChatRunExecutor` com leitura de configuração.
- [x] **T4 — Docs/env:** documentar variável, eventos e default em `.env.exemplo` + docs pt/en.
- [x] **T5 — Validation:** build Release, testes focados, suíte API conforme viabilidade, drift guards e PR verde.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green-refactor; build Release limpo.
- Docs: `check-docs-parity.py` e validação bilíngue.
- Sem migration, sem mudança de UI e sem workflow change.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não introduzir sandbox/outposts/remote execution.
- Não expor conteúdo truncado ou segredos em telemetria.
- Não alterar default operacional existente.
- Não usar suppressions/NOSONAR/pragma/ExcludeFromCodeCoverage.
- Documentação operacional em pt-BR e en-US.

## 9. Definition of Done

- [x] Cap configurável implementado e documentado.
- [x] Telemetria durável continuada/exaurida implementada.
- [x] Sem regressão na semântica default de continuação.
- [x] Testes novos/atualizados verdes.
- [x] Documentação pt-BR/en-US e `.env.exemplo` atualizados.
- [x] CI/review verdes antes do merge.

**Next action after DoD is complete:** archive this SPEC and continue with the next architectural slice.

## Delivered

- Implementação entregue na `main` pelo PR #1012 (commit squash `080f9e92`): `AgentLoop:MaxLengthContinuations` / `AgentLoop__MaxLengthContinuations` controla o cap efetivo de continuações por `finish_reason=length`, preservando default `3`, permitindo `0` como desligamento e aplicando clamp `0..10` para valores numéricos.
- `ChatPipeline` emite `OutputTruncationNotice` somente com metadata (`round`, `continuation`, `maxContinuations`, `finishReason`, `contentChars`, `willContinue`); o executor grava `output_truncation_continued` ou `output_truncation_exhausted` via `RunEventWriter` sem copiar conteúdo truncado do modelo.
- Testes adicionados em `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs` cobrem default compatível, cap customizado, cap zero, clamp e payload do callback; `tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs` cobre integração server-side com três eventos `continued`, um `exhausted` e ausência do texto truncado nos payloads duráveis.
- Documentação operacional bilíngue atualizada em `docs/pt/RECURSOS-AGENTE.md`, `docs/en/AGENT-FEATURES.md`, `docs/pt/ADE-HARNESS.md` e `docs/en/ADE-HARNESS.md`; `.env.exemplo` documenta a variável.
- Validação antes do merge: build Release não incremental limpo (0 warnings/0 errors), regressão focada verde, guards documentais/de ambiente verdes, CI do PR 26 verdes/0 falhas/2 skips, Qodana sem novos problemas e Devin Review sem achados no commit principal. Achados menores do Qodana foram corrigidos no commit `f0177c0a` antes do merge.
- Permanecem fora por escopo: continuação/recuperação de tool calls parciais ou malformed JSON, capability registry, structured output, prompt budgeter, sandbox/outposts/remote execution e UI user-facing.

## Open Questions / Pending Ambiguity

- Nenhuma. O usuário aprovou implementação dos itens arquiteturais fatiados nesta sessão; sandbox/outposts continuam fora de escopo.

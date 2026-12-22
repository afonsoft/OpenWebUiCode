# SPEC-20261222-truncated-tool-call-recovery

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `truncated-tool-call-recovery` |
| Type | `Feature` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1797972121-truncated-tool-call-recovery` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** operador/mantenedor do OpenWebUiCode
**I want** que tool calls cujos `arguments` foram cortados por `finish_reason=length` não sejam reparadas e executadas como se estivessem completas
**So that** ações mutáveis nunca apliquem conteúdo parcial por acidente e o modelo receba uma observação corretiva bounded para reemitir a chamada completa.

**Problem context:**
`ToolArgRepair` fecha JSON truncado por design e o pipeline repara argumentos antes do gate/interceptors. Isso é correto para malformed JSON comum, mas inseguro quando o próprio provider terminou por limite de output: um JSON estruturalmente fechado pode estar semanticamente incompleto (ex.: conteúdo de arquivo cortado). Os blueprints `spec-03`/`spec-05` exigem que partial tool-call JSON em length-stop não execute e siga caminho de recuperação corretiva. Esta é a segunda fatia arquitetural, pequena e independente.

## 2. Scope

**In scope:**
- Propagar o sinal interno de output truncado da completion até o interceptor `tool.call`.
- Não aplicar o reparo determinístico automático do pipeline em arguments inválidos quando `finish_reason` normalizado indica length/max tokens.
- No `CriticalToolCallGuard`, transformar rewrite de JSON reparável em veto fail-closed somente quando a call vier de output truncado.
- Manter o comportamento atual de reparo/rewrite para malformed JSON quando o finish reason não é length/max tokens.
- Manter o anti-loop existente do guard e o evento durável `interceptor_veto` como telemetria suficiente nesta fatia.
- Testes NUnit unitários/pipeline e documentação operacional bilíngue curta.

**Out of scope:**
- Detector semântico de JSON válido mas conteúdo textualmente incompleto; esta fatia trata apenas arguments JSON inválidos/reparáveis por truncamento estrutural.
- Nova continuação do provider, mudança do prompt de continuação ou alteração do cap `AgentLoop:MaxLengthContinuations`.
- Normalized stream parser completo, unified envelope, capability registry, structured output ou prompt budgeter.
- Sandbox/outposts/remote execution.
- Workflows/CI e UI nova.

## 3. Technical Context

**Where the change happens:**
- `src/OpenWebUI.Infrastructure/Services/ProviderService.cs` — `ProviderToolCall` carrega metadata interna aditiva da completion.
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs` — marca calls de steps length e preserva args brutos nesse caso.
- `src/OpenWebUI.Application/Interfaces/IRunInterceptor.cs` — `ToolCallContext` recebe o sinal aditivo.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — propaga o sinal ao interceptor.
- `src/OpenWebUI.Infrastructure/Runs/CriticalToolCallGuard.cs` — rewrite vira veto corretivo em output truncado.
- `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs` e `tests/OpenWebUI.Api.Tests/StreamCorrectionTests.cs` — evidência unitária/pipeline.
- `docs/pt/RECURSOS-AGENTE.md` e `docs/en/AGENT-FEATURES.md` — comportamento operacional.

**Files to read before implementing:**
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolArgRepair.cs`
- `src/OpenWebUI.Infrastructure/Runs/CriticalToolCallGuard.cs`
- `src/OpenWebUI.Infrastructure/Runs/StreamInterventionRuleService.cs`
- `tests/OpenWebUI.Api.Tests/StreamCorrectionTests.cs`
- `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs`

**Files to create or modify:**
```text
.specs/SPEC-20261222-truncated-tool-call-recovery.md
src/OpenWebUI.Infrastructure/Services/ProviderService.cs
src/OpenWebUI.Api/Completions/ChatPipeline.cs
src/OpenWebUI.Application/Interfaces/IRunInterceptor.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
src/OpenWebUI.Infrastructure/Runs/CriticalToolCallGuard.cs
tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs
tests/OpenWebUI.Api.Tests/StreamCorrectionTests.cs
docs/pt/RECURSOS-AGENTE.md
docs/en/AGENT-FEATURES.md
```

## 4. Requirements

### RF-001: Sinal interno de output truncado na tool call
- **Description:** A completion deve poder indicar, internamente, que uma tool call veio de resposta com finish reason length/max tokens.
- **Rules:** metadata aditiva e interna; default false preserva compatibilidade; não altera payload externo exigido de providers nem vaza em telemetria conteúdo/arguments.
- **Input → Output:** finish reason normalizado + parsed calls → calls marcadas como output-truncated.

### RF-002: Não reparar/execução estruturalmente incompleta no pipeline
- **Description:** Quando a call está marcada como output-truncated, o pipeline não deve aplicar `ToolArgRepair.TryRepair` antes do gate.
- **Rules:** args originais chegam ao interceptor/gate; calls sem marca seguem reparo atual; schema defaults não inventam campos em calls truncadas inválidas.
- **Input → Output:** output-truncated + JSON inválido → argumentos brutos para decisão fail-closed.

### RF-003: Veto corretivo bounded no CriticalToolCallGuard
- **Description:** Em output truncado, rewrite por `json_repaired` deve virar veto corretivo em vez de executar conteúdo possivelmente parcial.
- **Rules:** razão menciona `output_truncated_tool_call`; não inclui arguments nem conteúdo; anti-loop/persistência do guard continuam valendo; vetos de segurança existentes têm precedência natural por já serem veto.
- **Input → Output:** rewrite candidato em call truncada → `ToolCallDecision.Veto` com instrução curta para reemitir a chamada completa.

### RF-004: Compatibilidade e evidência
- **Description:** Malformed JSON fora de output truncado e JSON válido não mudam de comportamento.
- **Rules:** testar rewrite normal preservado, veto truncado, pipeline não executando tool mutável com args truncados e documentação pt-BR/en-US.
- **Input → Output:** fixtures red→green + docs operacionais.

## 5. API Contract (if applicable)

Sem endpoint novo. Contrato interno aditivo proposto:

```csharp
public sealed record ProviderToolCall(
    string Id,
    string Name,
    string ArgumentsJson,
    bool OutputTruncated = false);

public sealed record ToolCallContext(
    string RunId,
    string? ChatId,
    string? UserId,
    string ToolName,
    string ArgumentsJson,
    bool OutputTruncated = false);
```

O evento durável existente `interceptor_veto` permanece suficiente; o campo `reason` conterá apenas o código/mensagem corretiva curta, sem arguments.

## 6. Acceptance Criteria

- [x] **Given** `finish_reason=length` com arguments JSON truncados mas reparáveis **when** a call chega ao guard **then** a decisão é veto com `output_truncated_tool_call`, não rewrite.
- [x] **Given** os mesmos arguments inválidos com finish reason não-length **when** a call chega ao guard **then** o comportamento atual de rewrite é preservado.
- [x] **Given** finish length com arguments JSON válidos **when** a call é processada **then** o fluxo atual permanece permitido/gateado normalmente.
- [x] **Given** pipeline com tool mutável e args truncados por length **when** o batch é processado **then** o executor não é chamado com o JSON reparado e os args brutos permanecem disponíveis para decisão.
- [x] **Given** documentação pt/en **when** inspecionada **then** explica que partial tool-call JSON em output truncado não executa e recebe correção bounded.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| JSON válido em length | arguments parseáveis | fluxo atual; sem veto automático |
| JSON inválido não reparável | length ou não | veto/erro fail-closed existente |
| Veto de segurança independente | secret/path/destructive | veto existente prevalece |
| Mesmo erro repetido | assinatura repetida | anti-loop final do guard continua |
| Arguments enormes | acima do cap de repair | sem reparo; erro/veto fail-closed |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests:** adicionar testes de guard e pipeline para rewrite normal preservado × veto truncado/não execução.
- [x] **T2 — Contracts:** adicionar metadata aditiva em `ProviderToolCall` e `ToolCallContext` com default compatível.
- [x] **T3 — Pipeline/executor:** marcar calls de finish length, preservar args brutos e propagar o sinal.
- [x] **T4 — Guard:** converter rewrite de output truncado em veto corretivo bounded.
- [x] **T5 — Docs/validation:** documentar em pt/en; build Release, testes focados, guards e PR verde.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green-refactor; build Release limpo.
- Docs: `check-docs-parity.py` verde.
- Sem migration, UI change ou workflow change.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não introduzir sandbox/outposts/remote execution.
- Não persistir/logar arguments completos nem segredos em eventos.
- Não executar conteúdo potencialmente parcial para “ajudar” o modelo.
- Não usar suppressions/NOSONAR/pragma/ExcludeFromCodeCoverage.
- Documentação operacional em pt-BR e en-US.

## 9. Definition of Done

- [x] Output truncado propagado internamente até tool.call.
- [x] Pipeline não auto-repara calls truncadas inválidas.
- [x] Guard veta rewrite corretivamente e mantém anti-loop.
- [x] Comportamento fora de length permanece compatível.
- [x] Testes novos/atualizados verdes.
- [x] Documentação pt-BR/en-US atualizada.
- [x] CI/review verdes antes do merge.

**Next action after DoD is complete:** archive this SPEC and continue with the next architectural slice.

## Delivered

- Implementação entregue na `main` pelo PR #1014 (commit squash `13a21ff6`): completions com finish reason length/max tokens marcam internamente as `ProviderToolCall` como output-truncated; o pipeline preserva os arguments brutos nesse caso em vez de aplicar `ToolArgRepair.TryRepair`; `ChatRunExecutor` propaga o sinal aditivo ao `ToolCallContext` dos interceptors.
- `CriticalToolCallGuard` converte rewrite de `json_repaired` em veto corretivo bounded (`stream_intervention.output_truncated_tool_call`) somente para calls truncadas, sem copiar arguments/conteúdo para o motivo e mantendo o anti-loop persistido; malformed JSON fora de truncamento continua no caminho de rewrite existente e JSON já válido permanece no fluxo normal.
- Testes adicionados em `tests/OpenWebUI.Api.Tests/StreamCorrectionTests.cs`, `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs` e `tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs` cobrem veto no guard, não execução de tool mutável com JSON parcial, compatibilidade de arguments válidos e integração server-side com evento durável `interceptor_veto` sem vazamento de args.
- Documentação operacional bilíngue atualizada em `docs/pt/RECURSOS-AGENTE.md` e `docs/en/AGENT-FEATURES.md`.
- Validação antes do merge: build Release não incremental limpo (0 warnings/0 errors), regressão focada 69/69 verde, guards CSS/a11y/i18n/SPEC/docs verdes e Devin Review sem achados. O Qodana do PR #1014 falhou apenas por dois warnings em linhas preexistentes deslocadas; o fix-forward test-only PR #1015 (commit squash `14b83b37`) removeu esses warnings com testes focados verdes, Qodana verde, gate completo de testes/cobertura verde e Devin Review sem achados.
- Permanecem fora por escopo: detector semântico de JSON válido mas textualmente incompleto, normalized stream parser completo, unified envelope, capability registry, structured output, prompt budgeter e sandbox/outposts/remote execution.

## Open Questions / Pending Ambiguity

- Nenhuma. O usuário aprovou implementação sequencial das fatias arquiteturais; sandbox/outposts continuam fora de escopo.

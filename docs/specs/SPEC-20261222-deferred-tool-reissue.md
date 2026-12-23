# SPEC-20261222-deferred-tool-reissue

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `deferred-tool-reissue` |
| Type | `Feature` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1797978289-deferred-tool-reissue` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** operador/mantenedor do OpenWebUiCode
**I want** que uma chamada direta a uma tool deferida carregue o schema sob demanda e retorne uma observação de reemissão estruturada
**So that** o modelo corrija a chamada em uma rodada, sem perder o fluxo com uma rejeição terminal didática e sem executar uma tool antes do schema/permissões normais.

**Problem context:**
`tool_search` já implementa deferral por run e carrega schemas sob demanda. Hoje, uma blind call em tool ainda deferida termina apenas com erro didático pedindo `builtin_tool_search`. O blueprint `spec-01` RF-006 pede um protocolo de reissue de baixo atrito: se os arguments são JSON sintaticamente válido, carregar o schema, validar quando possível e instruir o modelo a reemitir a mesma chamada lógica. Esta é uma fatia pequena da fase 1, sem envelope unificado nem sandbox.

## 2. Scope

**In scope:**
- Substituir a rejeição didática terminal da blind call por um caminho determinístico de schema-load + retry observation.
- Carregar a tool deferida somente quando ela já pertence ao conjunto permitido da run; nunca criar acesso a tools fora desse conjunto.
- Validar arguments contra `function.parameters` quando o schema puder ser extraído, usando o subset local já existente de validação JSON Schema.
- Emitir metadata estruturada aditiva em `tool_result.result` com `retryToolCall=true` para reemissão bem-sucedida de schema-load.
- Preservar `builtin_tool_search` e o comportamento de execução/aprovação/permissões da chamada reemitida.
- Testes NUnit unitários/pipeline e documentação operacional bilíngue curta.

**Out of scope:**
- Execução automática da blind call na mesma invocação; a chamada sempre precisa ser reemitida pelo modelo.
- Unified `AgentToolResult` envelope, output accounting, invocation id/correlation ou recovery handles.
- Mudanças no protocolo MCP, catálogo de tools, UI ou cliente.
- Sandbox/outposts/remote execution.
- Workflows/CI.

## 3. Technical Context

**Where the change happens:**
- `src/OpenWebUI.Application/Contracts/ChatRunContracts.cs` — `ToolGateDecision` pode carregar metadata estruturada aditiva para shortcuts de gate.
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs` — propaga essa metadata para `ToolExecutionOutcome` quando o gate devolve `Output`.
- `src/OpenWebUI.Infrastructure/ChatTools/ToolSchemaValidator.cs` — extrai `function.parameters`/`parameters` e valida arguments com o subset local existente.
- `src/OpenWebUI.Infrastructure/ChatTools/DeferredToolReissue.cs` — decide/gera a observação de reemissão sem executar a tool.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — substitui a rejeição terminal de blind call pelo protocolo.
- `tests/OpenWebUI.Api.Tests/ToolSearchTests.cs` e `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs` — evidência unitária/pipeline.
- `docs/pt/RECURSOS-AGENTE.md` e `docs/en/AGENT-FEATURES.md` — comportamento operacional.

**Files to read before implementing:**
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/DeferredToolState.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolIndexService.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ToolSearchBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/StructuredOutput.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `src/OpenWebUI.Application/Contracts/ChatRunContracts.cs`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `tests/OpenWebUI.Api.Tests/ToolSearchTests.cs`

**Files to create or modify:**
```text
.specs/SPEC-20261222-deferred-tool-reissue.md
src/OpenWebUI.Application/Contracts/ChatRunContracts.cs
src/OpenWebUI.Api/Completions/ChatPipeline.cs
src/OpenWebUI.Infrastructure/ChatTools/ToolSchemaValidator.cs
src/OpenWebUI.Infrastructure/ChatTools/DeferredToolReissue.cs
src/OpenWebUI.Infrastructure/ChatTools/DeferredToolState.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
tests/OpenWebUI.Api.Tests/ToolSearchTests.cs
tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs
docs/pt/RECURSOS-AGENTE.md
docs/en/AGENT-FEATURES.md
```

## 4. Requirements

### RF-001: Blind call carrega schema sem executar
- **Description:** Quando uma tool ainda deferida é chamada diretamente com JSON sintaticamente válido, o runtime promove o schema da tool para o estado carregado da run e retorna uma observação de retry, sem executar a tool nem pedir aprovação nessa invocação.
- **Rules:** a promoção usa `DeferredToolState.Load` e falha fechada para o erro didático existente se a tool não puder ser carregada; a tool precisa já estar no conjunto permitido da run; nenhum efeito colateral da tool ocorre.
- **Input → Output:** blind deferred call + JSON válido → schema carregado + resultado de gate sem execução.

### RF-002: Observação estruturada de reemissão
- **Description:** A observação de retry deve ser compreensível pelo modelo e machine-readable para clientes/telemetria.
- **Rules:** `tool_result.result` contém `retryToolCall=true`, `schemaLoaded=true` e um código curto `deferred_tool_schema_loaded`; o texto instrui o modelo a reemitir a mesma chamada lógica, sem copiar os arguments no payload estruturado; `tool_search` permanece disponível e inalterado.
- **Input → Output:** schema-load bem-sucedido → `ToolGateDecision.Output` + metadata estruturada propagada ao evento `tool_result`.

### RF-003: Validação bounded de arguments após schema-load
- **Description:** Quando `function.parameters`/`parameters` estiver disponível, os arguments sintaticamente válidos são validados contra o subset local de JSON Schema antes da observação de reemissão.
- **Rules:** required/type/enum/anyOf/oneOf/additionalProperties seguem o validator local existente; erro de validação não executa a tool e informa a correção; schema ausente/malformado não impede o reissue porque a validação não está disponível; nenhum campo é inventado.
- **Input → Output:** arguments + schema → retry observation ou erro estruturado de validação.

### RF-004: Compatibilidade e anti-loop estrutural
- **Description:** A chamada reemitida segue o pipeline normal exatamente como se tivesse sido carregada por `builtin_tool_search`.
- **Rules:** como a tool já não está mais deferred-only, a segunda chamada passa por interceptors, policy, permissions e aprovação normalmente; não há caminho de reissue recursivo; JSON sintaticamente inválido preserva falha fail-closed sem executar; chamadas a tools não deferidas permanecem inalteradas.
- **Input → Output:** reissued call → execução/erro/aprovação normal; repeated blind call não fica presa no mesmo veto.

## 5. API Contract (if applicable)

Sem endpoint novo. Contrato interno aditivo proposto:

```csharp
public sealed record ToolGateDecision(
    bool Approved,
    string? DenyMessage = null,
    string? Output = null,
    string? RewriteArgsJson = null,
    JsonElement? Result = null);
```

`Result` é usado apenas quando `Output` substitui a execução, permitindo que o pipeline propague metadata para `tool_result.result`. Exemplo de payload da reemissão:

```json
{
  "retryToolCall": true,
  "schemaLoaded": true,
  "reason": "deferred_tool_schema_loaded"
}
```

## 6. Acceptance Criteria

- [x] **Given** uma tool deferida chamada diretamente com JSON válido **when** o gate avalia a call **then** o schema é carregado, a tool não executa e o resultado estruturado contém `retryToolCall=true`.
- [x] **Given** a mesma tool reemitida na rodada seguinte **when** o gate avalia a call **then** ela segue permissions/aprovação/execução normais sem novo reissue.
- [x] **Given** arguments válidos sintaticamente mas violando `required`/tipo do schema carregado **when** a blind call é avaliada **then** a resposta é erro de validação sem efeito colateral e sem `retryToolCall=true`.
- [x] **Given** JSON sintaticamente inválido numa blind call **when** o gate avalia a call **then** o fluxo permanece fail-closed e nenhuma execução ocorre.
- [x] **Given** `builtin_tool_search` existente **when** usado antes da blind call **then** seu comportamento permanece compatível.
- [x] **Given** documentação pt/en **when** inspecionada **then** explica que blind calls carregam schema e exigem reemissão, sem execução imediata.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Tool fora do permitido | nome não presente no escopo da run | nunca é carregada nem executada |
| Schema ausente/malformado | spec sem `parameters` objeto | reissue permitido sem validação local |
| Arguments com campos extras | `additionalProperties=false` | erro de validação; sem side effects |
| Dois blind calls na mesma run | mesmo tool após primeira carga | segunda segue fluxo normal, sem reissue recursivo |
| Arguments com secret literal | JSON válido com token | scrub/avisos existentes continuam; payload estruturado não copia arguments |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests:** adicionar testes do helper/protocolo e da propagação de metadata estruturada no pipeline.
- [x] **T2 — Contracts/pipeline:** adicionar `Result` aditivo ao gate shortcut e propagá-lo a `ToolExecutionOutcome`.
- [x] **T3 — Validator/reissue:** implementar extração/validação de schema e observação de reemissão sem execução.
- [x] **T4 — Executor:** substituir a rejeição terminal pelo protocolo e cobrir compatibilidade.
- [x] **T5 — Docs/validation:** documentar em pt/en; build Release, testes focados, guards e PR verde.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green-refactor; build Release limpo.
- Docs: `check-docs-parity.py` verde.
- Sem migration, UI change, env var ou workflow change.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não introduzir sandbox/outposts/remote execution.
- Não executar a tool na blind call nem contornar interceptors/permissões/aprovações da reissued call.
- Não copiar arguments completos nem segredos para metadata estruturada/eventos.
- Não usar suppressions/NOSONAR/pragma/ExcludeFromCodeCoverage.
- Documentação operacional em pt-BR e en-US.

## 9. Definition of Done

- [x] Blind call com JSON válido carrega schema e retorna retry observation estruturada.
- [x] Arguments são validados quando schema está disponível.
- [x] Reissued call segue pipeline normal sem recursão.
- [x] `tool_search` e comportamento fora de deferral permanecem compatíveis.
- [x] Testes novos/atualizados verdes.
- [x] Documentação pt-BR/en-US atualizada.
- [x] CI/review verdes antes do merge.

**Next action after DoD is complete:** archive this SPEC and continue with the next architectural slice.

## Delivered

- Implementação entregue na `main` pelo PR #1017 (commit squash `60d96cff`): blind calls de tools deferidas com JSON sintaticamente válido carregam o schema no escopo já permitido da run e retornam observação bounded de reemissão, sem executar a tool nem pedir aprovação na invocação original.
- `ToolGateDecision.Result` e a propagação no pipeline/executor permitem metadata estruturada aditiva em `tool_result.result`: sucesso usa `retryToolCall=true`, `schemaLoaded=true` e `reason=deferred_tool_schema_loaded`; arguments inválidos contra o schema retornam `retryToolCall=false`, `validationError=true` e `reason=deferred_tool_arguments_invalid`, sem copiar arguments nem executar efeitos colaterais.
- `ToolSchemaValidator` reusa o subset local de JSON Schema para validar `function.parameters`/`parameters` quando disponível; schema ausente/malformado não bloqueia o reissue, e malformed JSON permanece fail-closed pelo interceptor existente. A chamada reemitida segue interceptors, policy, permissions e aprovações normais, sem recursão de reissue.
- Testes adicionados/atualizados em `tests/OpenWebUI.Api.Tests/ToolSearchTests.cs`, `tests/OpenWebUI.Api.Tests/ProviderServiceTests.cs` e `tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs`; documentação operacional bilíngue atualizada em `docs/pt/RECURSOS-AGENTE.md` e `docs/en/AGENT-FEATURES.md`.
- Validação antes do merge: build Release não incremental limpo, regressão focada 39/39 verde e guards CSS/a11y/i18n/SPEC/docs verdes. Devin Review reportou “No Issues Found”; Qodana ficou limpo após o cleanup test-only `c048ee43` no próprio PR.
- Validação pós-merge da `main` `60d96cff`: 23 checks com sucesso, 0 falhas e 1 skip esperado (`PR test policy`), incluindo `Tests + Coverage Gate (NUnit)`, Qodana, CodeQL, SonarQube, Docker, segurança e validação Blazor.
- Permanecem fora por escopo: unified `AgentToolResult` envelope, output accounting/invocation id/recovery handles, sandbox/outposts/remote execution e mudanças de MCP/UI/CI.

## Open Questions / Pending Ambiguity

- Nenhuma. O usuário aprovou implementação sequencial das fatias arquiteturais; sandbox/outposts continuam fora de escopo.

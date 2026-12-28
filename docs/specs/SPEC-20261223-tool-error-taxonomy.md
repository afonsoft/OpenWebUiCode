# SPEC-20261223-tool-error-taxonomy

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `tool-error-taxonomy` |
| Type | `Feature` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798043950-tool-error-taxonomy` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** consumidor machine/API de runs agentic
**I want** que erros estruturados de tools exponham `runtime.error.code` e `retryable` sem depender de parsing de texto
**So that** clientes, avaliadores e automações possam distinguir argumento inválido, tool ausente, indisponibilidade upstream e timeout de forma auditável.

**Problem context:**
O envelope `runtime` já possui status mínimo (`success`/`error`/`denied`), mas erros ainda dependem de prefixo textual em pt-BR. A validação central de arguments já produz metadata estruturada (`validationError`, `reason`, `retryable`), porém o envelope não a expõe como erro canônico. Erros locais do `ToolExecutor` também não carregam classificação machine-readable. Esta fatia implementa um incremento pequeno da taxonomia de erros de `spec-01`, sem reclassificar approvals/hooks nem migrar MCP/python.

## 2. Scope

**In scope:**
- Adicionar objeto aditivo `runtime.error` com `code` e `retryable` quando houver classificação comprovada.
- Mapear metadata legada de validação (`validationError=true`, `reason`, `retryable`) para `runtime.error` sem copiar mensagem/arguments.
- Classificar erros locais do `ToolExecutor`: tool ausente, contexto builtin ausente, builtin não registrada, servidor MCP ausente, HTTP não-2xx, timeout/cancelamento/erro de transporte HTTP.
- Testes unitários/focados red→green e documentação operacional pt-BR/en-US.

**Out of scope:**
- Não mudar `runtime.status`, texto visível ao modelo, retry automático, aprovações, hooks, policies ou gates.
- Não classificar ainda denial genérico de aprovação/policy/hook, exceções após retry no `ChatPipeline`, erros internos MCP/python nem cancellation completo de run.
- Não implementar canonical execution context, invocation ids novos, recovery handles, sandbox/outposts/remote execution ou ACP.
- Não alterar UI, migrations, env vars, workflows/CI ou contratos públicos REST.

## 3. Technical Context

Arquivos a ler antes de implementar:
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `tests/OpenWebUI.Api.Tests/ToolResultRuntimeEnvelopeTests.cs`
- `tests/OpenWebUI.Api.Tests/EndpointEdgeTests.cs`
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md`

Arquivos previstos para modificação:
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `tests/OpenWebUI.Api.Tests/ToolResultRuntimeEnvelopeTests.cs`
- `tests/OpenWebUI.Api.Tests/ToolErrorTaxonomyTests.cs`
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md`

## 4. Requirements

### RF-001 — Envelope expõe erro canônico comprovado

Quando o payload estruturado legado contiver classificação de erro comprovada, `runtime.error` deve conter somente `code` e `retryable`, sem mensagem, arguments, comando, URL, conteúdo de output ou secrets. Ausência de classificação não deve fabricar erro.

### RF-002 — Validação de arguments vira erro canônico

Metadata legada `validationError=true` com `reason` string e `retryable` booleano deve virar `runtime.error.code=<reason>` e `runtime.error.retryable` correspondente. Isso cobre a validação central e a validação de deferred tools sem mudar seu texto nem fluxo.

### RF-003 — Erros locais do executor são classificados

`ToolExecutor` deve anexar metadata estruturada aditiva nos erros locais antes/durante transporte:
- `tool_not_found` quando a function não resolve em tool habilitada;
- `missing_execution_context` quando builtin exige contexto ausente;
- `unknown_builtin_tool` quando a URL builtin não resolve no registry;
- `mcp_server_missing` quando o servidor MCP virtual não existe mais;
- `tool_upstream_error` para HTTP não-2xx ou falha de rede;
- `tool_timeout` para timeout HTTP sem cancelamento externo;
- `tool_cancelled` para cancelamento externo observado no transporte.

`retryable` deve ser conservador: timeout/transporte/HTTP 429/5xx são retryable; validação/ausência/4xx/cancelamento não são.

### RF-004 — Erros sem classificação permanecem honestos

Erros MCP/python, refusals de builtins, approvals/hooks/policies e exceções após retry fora do executor não devem receber código inventado nesta fatia. Eles podem permanecer apenas com `runtime.status` legado até uma fatia futura.

## 5. API Contract

Exemplo aditivo dentro de `tool_result.result.runtime`:

```json
{
  "status": "error",
  "error": {
    "code": "tool_arguments_invalid",
    "retryable": true
  }
}
```

Não há endpoint novo, migration, mudança de SSE externo nem remoção de campos legados.

## 6. Acceptance Criteria

- [x] **Given** metadata `validationError=true`, `reason=tool_arguments_invalid`, `retryable=true` **when** o envelope é aplicado **then** `runtime.error.code=tool_arguments_invalid` e `retryable=true`.
- [x] **Given** tool ausente **when** `ToolExecutor` executa **then** o resultado estruturado contém classificação `tool_not_found` não retryable.
- [x] **Given** HTTP 500 **when** `ToolExecutor` executa **then** a classificação é `tool_upstream_error` retryable.
- [x] **Given** HTTP 400 **when** `ToolExecutor` executa **then** a classificação é `tool_upstream_error` não retryable.
- [x] **Given** timeout HTTP sem cancelamento externo **when** `ToolExecutor` executa **then** a classificação é `tool_timeout` retryable.
- [x] **Given** output/arguments com conteúdo sensível **when** o envelope é inspecionado **then** `runtime.error` contém somente código/retryable.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| success sem metadata | resultado comum | nenhum `runtime.error` |
| reason malformado/ausente | validationError sem reason válida | nenhum código inventado |
| cancellation externo | token cancelado antes/durante HTTP | `tool_cancelled`, não retryable |
| erro MCP/python | texto de erro sem metadata | nenhum código inventado nesta fatia |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests:** adicionar testes de envelope/executor para RF-001…RF-003 e confirmar red.
- [x] **T2 — Adapter:** implementar extração segura de erro no envelope.
- [x] **T3 — Executor:** anexar metadata aditiva nos erros locais classificados.
- [x] **T4 — Docs/validation:** documentar pt/en, rodar build Release `--no-incremental`, regressões focadas, guards, PR e CI verdes.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green; build Release limpo.
- Testes herméticos com `HttpMessageHandler` fake, sem rede externa.
- Docs/guards: `check-docs-parity.py`, `check-spec-status.py` e demais guards aplicáveis.
- Sem migration, UI, env var, workflow ou dependency nova.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não introduzir sandbox/outposts/remote execution.
- Não copiar mensagens de erro completas, arguments, comandos, URLs, output ou secrets para `runtime.error`.
- Não usar suppressions/NOSONAR/pragma/ExcludeFromCodeCoverage.
- Documentação operacional em pt-BR e en-US.

## 9. Definition of Done

- [x] RF-001…RF-004 implementados.
- [x] AC-01…AC-06 passando com cobertura NUnit.
- [x] Nenhum texto visível ao modelo ou fluxo de aprovação alterado.
- [x] Nenhuma mudança de workflow/CI, sandbox/outposts/remote execution, eval pago ou issue automática.
- [x] `dotnet build OpenWebUI.slnx --configuration Release --no-incremental` limpo.
- [x] Regressões focadas verdes localmente; suíte completa verde em CI ou localmente quando prático.
- [x] PR mergeado somente com CI/review verdes; validação pós-merge da `main` verde.
- [x] SPEC arquivada em `docs/specs/` com seção `Delivered` precisa após validação pós-merge.

**Next action after DoD is complete:** avaliar classificação explícita de approvals/hooks/policies e erros MCP/python ou `run_result`/`delegate_task` output accounting conforme o próximo menor incremento de `spec-01`.

## Open Questions / Pending Ambiguity

- Nenhuma nesta fatia. A taxonomia de denials de aprovação/policy/hook exige decision reason codes no gate e fica explicitamente adiada.

## Delivered

Entregue em [PR #1043](https://github.com/afonsoft/OpenWebUiCode/pull/1043), mergeado como `6e3d25f7 feat: classify structured tool errors (#1043)`. O merge ocorreu externamente enquanto o gate final de testes/cobertura ainda estava pendente; os checks do head `f33a1e94` continuaram e terminaram verdes (26 passando, 0 falhas, 2 skipped), com Qodana limpo e Devin Review sem achados.

Validação local registrada no PR: build Release `--no-incremental` limpo com 0 warnings, 316/316 regressões focadas de ToolExecutor/builtins/MCP/edge cases, 58/58 regressões de agent-loop/tool-search/jobs/coverage e guards documentais/cliente verdes.

Validação pós-merge da `main` integrada em `c0c8789288231491838fb8dc9566e096dbb928ec`: 26 checks passando, 0 falhas, 1 skipped, incluindo Tests + Coverage Gate, Docker Image Build, CodeQL e Qodana. Nenhum fix-forward foi necessário.

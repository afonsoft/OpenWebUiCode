# SPEC-20261223-mcp-python-error-taxonomy

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `mcp-python-error-taxonomy` |
| Type | `Feature` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798062000-transport-error-taxonomy` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** consumidor machine/API de runs agentic
**I want** que falhas internas de tools MCP/Python exponham `runtime.error.code` e `retryable` sem depender de parsing de texto
**So that** clientes, avaliadores e automações possam distinguir erro da tool remota, falha de protocolo/transporte, interpretador ausente e timeout de forma auditável.

**Problem context:**
A fatia `tool-error-taxonomy` classificou erros locais do `ToolExecutor` e transporte HTTP comum, mas MCP e Python ainda retornam apenas texto. `McpClientService` e `PythonToolExecutor` já preservam contabilidade de truncamento em `ToolTextOutcome`; esse tipo pode carregar classificação aditiva sem alterar o texto visível ao modelo nem os caps. Esta fatia implementa o próximo incremento pequeno da taxonomia de `spec-01-unified-tool-runtime`, sem reclassificar approvals/hooks/policies.

## 2. Scope

**In scope:**
- Estender `ToolTextOutcome` com metadata opcional `ErrorCode`/`ErrorRetryable` sem mudar construções existentes de sucesso.
- Propagar essa metadata no `ToolExecutor` para `errorCode`/`errorRetryable`, permitindo que `runtime.error` exponha somente código/retryable.
- Classificar falhas comprovadas MCP: servidor desabilitado, argumento obrigatório ausente em `read_resource`, resultado MCP `IsError`, timeout, falha de transporte HTTP e erro de protocolo/cliente MCP.
- Classificar falhas comprovadas Python: interpretador ausente, timeout local, exceção/falha da tool, ausência de resultado e resultado marcado inválido.
- Testes NUnit red→green e documentação operacional pt-BR/en-US.

**Out of scope:**
- Não alterar texto visível ao modelo, caps de output, retry automático, cancellation semantics, schema validation ou o contrato REST/SSE.
- Não reclassificar approvals, hooks, policies, builtin refusals ou denials do gate de permissões.
- Não alterar descoberta/refresh de servers MCP, OAuth MCP, resources/prompts fora dos caminhos de erro já existentes, UI, migrations, env vars, workflows/CI, sandbox/outposts/remote execution ou ACP.
- Não copiar exception messages, arguments, código Python, URLs, output ou secrets para `runtime.error`.

## 3. Technical Context

Arquivos a ler antes de implementar:
- `src/OpenWebUI.Infrastructure/Services/ToolTextOutcome.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `src/OpenWebUI.Infrastructure/Services/McpClientService.cs`
- `src/OpenWebUI.Infrastructure/Services/PythonToolExecutor.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs`
- `tests/OpenWebUI.Api.Tests/ToolErrorTaxonomyTests.cs`
- `tests/OpenWebUI.Api.Tests/PythonToolExecutorTests.cs`
- `tests/OpenWebUI.Api.Tests/McpTests.cs` e o fake MCP local compartilhado
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md`

Arquivos previstos para modificação:
- `src/OpenWebUI.Infrastructure/Services/ToolTextOutcome.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `src/OpenWebUI.Infrastructure/Services/McpClientService.cs`
- `src/OpenWebUI.Infrastructure/Services/PythonToolExecutor.cs`
- `tests/OpenWebUI.Api.Tests/ToolErrorTaxonomyTests.cs`
- `tests/OpenWebUI.Api.Tests/PythonToolExecutorTests.cs` ou fixture focado equivalente
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md`

## 4. Requirements

### RF-001 — Metadata de erro no outcome textual

`ToolTextOutcome` deve aceitar classificação opcional aditiva (`ErrorCode`, `ErrorRetryable`) sem alterar `Text`, `OutputTruncated` ou `OriginalOutputChars`. Resultados de sucesso e caminhos não classificados continuam sem erro.

### RF-002 — ToolExecutor propaga classificação MCP/Python

Quando o outcome detalhado MCP/Python contiver código válido, `ToolExecutor` deve produzir `Result` com somente `errorCode` e `errorRetryable`, no mesmo formato já consumido por `ToolResultRuntimeEnvelope`. Caminhos sem classificação não devem fabricar `runtime.error`.

### RF-003 — MCP classifica falhas comprovadas

Classificação conservadora:
- servidor desabilitado: `mcp_server_disabled`, não retryable;
- `read_resource` sem `uri`: `tool_arguments_invalid`, retryable;
- resultado MCP com `IsError=true`: `mcp_tool_error`, não retryable;
- timeout local sem cancelamento externo: `tool_timeout`, retryable;
- falha HTTP/rede: `tool_upstream_error`, retryable;
- erro de JSON/protocolo/cliente MCP: `mcp_protocol_error`, não retryable.

### RF-004 — Python classifica falhas comprovadas

Classificação conservadora:
- interpretador ausente/inexecutável: `python_interpreter_missing`, não retryable;
- timeout local sem cancelamento externo: `tool_timeout`, retryable;
- exceção da tool, stderr fatal ou saída sem resultado: `python_tool_error`, não retryable;
- resultado marcado com JSON inválido: `python_invalid_result`, não retryable.

Um retorno de sucesso cujo texto apenas comece com “Erro” não deve ser classificado como falha estrutural.

### RF-005 — Segurança e compatibilidade

Nenhum campo novo pode copiar exception message, arguments, código, URL, output ou secrets. O texto visível ao modelo permanece byte-compatível com o comportamento anterior; apenas metadata estruturada aditiva é anexada.

## 5. API Contract

Exemplo aditivo dentro de `tool_result.result.runtime` para uma exceção Python:

```json
{
  "status": "error",
  "error": {
    "code": "python_tool_error",
    "retryable": false
  }
}
```

Não há endpoint novo, migration, mudança de SSE externo nem remoção de campos legados.

## 6. Acceptance Criteria

- [x] **Given** uma tool Python que levanta exceção **when** o executor roda **then** o resultado estruturado classifica `python_tool_error` não retryable e o texto visível permanece o mesmo.
- [x] **Given** interpretador Python configurado para um executável inexistente/incompatível **when** o executor roda **then** a classificação é `python_interpreter_missing` não retryable.
- [x] **Given** processo Python que termina sem resultado marcado **when** o executor roda **then** a classificação é `python_tool_error` não retryable.
- [x] **Given** tool MCP fake que retorna `IsError=true` **when** `tools/call` executa **then** a classificação é `mcp_tool_error` não retryable.
- [x] **Given** `read_resource` sem `uri` **when** MCP executa **then** a classificação é `tool_arguments_invalid` retryable.
- [x] **Given** servidor MCP desabilitado **when** a tool executa **then** a classificação é `mcp_server_disabled` não retryable.
- [x] **Given** output/arguments/exceptions com conteúdo sensível **when** o envelope é inspecionado **then** `runtime.error` contém somente código/retryable.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| sucesso Python com texto começando “Erro” | função retorna string normal | nenhum código inventado |
| cancelamento externo | token externo cancelado | comportamento atual preservado; não converter em timeout |
| MCP policy denial | policy admin nega integração | fora desta fatia; nenhum código inventado |
| MCP server removido antes da execução | `mcp_server_missing` existente | classificação anterior preservada |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests:** adicionar testes MCP/Python/executor para RF-002…RF-005 e confirmar red.
- [x] **T2 — Outcome/metadata:** estender `ToolTextOutcome` e propagar no `ToolExecutor`.
- [x] **T3 — MCP/Python:** classificar os caminhos comprovados sem mudar texto/caps.
- [x] **T4 — Docs/validation:** documentar pt/en, rodar build Release `--no-incremental`, regressões focadas, guards, PR e CI verdes.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green; build Release limpo.
- Testes herméticos com Python local/fake executável e fake MCP local já existente, sem rede externa.
- Timeout pode ser coberto por teste de classificação/seam interna quando o wait real de 30s for desproporcional; não adicionar nova env var pública só para teste.
- Docs/guards: `check-docs-parity.py`, `check-spec-status.py` e demais guards aplicáveis.
- Sem migration, UI, env var, workflow ou dependency nova.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não introduzir sandbox/outposts/remote execution.
- Não copiar mensagens de erro completas, arguments, código, URLs, output ou secrets para `runtime.error`.
- Não usar suppressions/NOSONAR/pragma/ExcludeFromCodeCoverage.
- Documentação operacional em pt-BR e en-US.

## 9. Definition of Done

- [x] RF-001…RF-005 implementados.
- [x] AC-01…AC-07 passando com cobertura NUnit.
- [x] Nenhum texto visível ao modelo, cap ou fluxo de aprovação/policy/hook alterado.
- [x] Nenhuma mudança de workflow/CI, sandbox/outposts/remote execution, eval pago ou issue automática.
- [x] `dotnet build OpenWebUI.slnx --configuration Release --no-incremental` limpo.
- [x] Regressões focadas verdes localmente; suíte completa verde em CI ou localmente quando prático.
- [x] PR mergeado somente com CI/review verdes; validação pós-merge da `main` verde.
- [x] SPEC arquivada em `docs/specs/` com seção `Delivered` precisa após validação pós-merge.

**Next action after DoD is complete:** avaliar taxonomia explícita de approvals/hooks/policies, canonical execution context ou recovery handles conforme o próximo menor incremento de `spec-01`.

## Open Questions / Pending Ambiguity

- `retryable` para erros de protocolo MCP e exceções Python permanece conservadoramente `false` porque não há evidência de que repetir a mesma call seja seguro ou útil.


## Delivered

Entregue em [PR #1050](https://github.com/afonsoft/OpenWebUiCode/pull/1050) (`feat: classify mcp python tool errors`, mergeado com CI verde). Validação local antes do PR: build Release `--no-incremental` limpo, regressão focada MCP/Python/executor 42/42 verde; após a correção do achado Qodana em `e4c4977d`, os 21/21 testes da taxonomia permaneceram verdes. O branch terminou com 26 checks passando, 0 falhas, 0 pendentes e 2 skips, incluindo Qodana limpo; Devin Review não reportou achados no commit revisado. A validação pós-merge da `main` integrada no commit `026840b6b75548244988ec7f74e02b42dfbce6a2` terminou verde com 26 checks passando, 0 falhas e 1 skip, incluindo `Tests + Coverage Gate (NUnit)` e `Qodana Community for .NET`.

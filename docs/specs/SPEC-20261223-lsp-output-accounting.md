# SPEC-20261223-lsp-output-accounting

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `lsp-output-accounting` |
| Type | `Feature` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798024518-lsp-output-accounting` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** consumidor machine/API de runs agentic
**I want** que outputs de lista das tools LSP informem truncamento estrutural e exato
**So that** o envelope `runtime.output` diferencie cap exato de resultado incompleto, sem depender de inferência textual nem marcar essas tools como desconhecidas.

**Problem context:**
`lsp_symbols` e `lsp_workspace_symbols` já foram corrigidos na fatia anterior. Restam `lsp_diagnostics`, `lsp_definition`, `lsp_references`, `lsp_implementation` e `lsp_type_definition`: todos são autolimitados por `LspOptions.ResultCap`, mas devolvem apenas texto ou não expõem metadata estruturada. `FormatLocations` também usa o cap diretamente, sem provar a existência de um item adicional; consequentemente o executor/envelope não sabe se o output está truncado. Esta é uma fatia pequena de RF-002 do blueprint `spec-01-unified-tool-runtime`, restrita a accounting estrutural de listas LSP.

## 2. Scope

**In scope:**
- Adicionar flattening com prova `cap + 1` para `Location`/`LocationLink` em `LspResponse`.
- Retornar metadata estruturado aditivo `count` e `truncated` em `lsp_definition`, `lsp_references`, `lsp_implementation` e `lsp_type_definition`.
- Retornar metadata estruturado aditivo `count`, `total` e `truncated` em `lsp_diagnostics`.
- Preservar exatamente o texto visível ao modelo e os caminhos/linhas já formatados.
- Testes unitários de parsing/accounting e testes das tools ou camada equivalente.
- Documentação operacional pt-BR/en-US.

**Out of scope:**
- `lsp_hover` (não é uma lista limitada por `ResultCap`), renomeações/mutações LSP e code actions.
- Recuperação de itens omitidos, paginação nova, continuation handles ou mudança de `ResultCap`.
- `job_output`, rich readers, `gh_*` e demais builtins autolimitados.
- Mudanças de protocolo LSP, servers, lifecycle, UI, migrations, env vars, workflows/CI, sandbox/outposts/remote execution ou ACP v2.

## 3. Technical Context

**Where the change happens:**
- `src/OpenWebUI.Infrastructure/Lsp/LspResponse.cs` — parsing/flattening de locations e accounting.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/LspBuiltinTools.cs` — metadata de diagnostics/definition/references.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/LspMutationBuiltinTools.cs` — metadata de implementation/typeDefinition.
- `tests/OpenWebUI.Api.Tests/LspResponseTests.cs` e `tests/OpenWebUI.Api.Tests/LspTests.cs` — regressões.
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md` — contrato operacional.

**Files to read before implementing:**
- `docs/specs/SPEC-20261223-builtin-output-accounting.md` ou o arquivo arquivado equivalente quando disponível.
- `docs/specs/SPEC-20261223-tool-output-accounting-migration.md`
- `docs/specs/SPEC-20261223-tool-result-runtime-envelope.md`
- `docs/sdd/specs/spec-01-unified-tool-runtime.md`
- arquivos listados acima.

**Files to create or modify:**
```text
.specs/SPEC-20261223-lsp-output-accounting.md
src/OpenWebUI.Infrastructure/Lsp/LspResponse.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/LspBuiltinTools.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/LspMutationBuiltinTools.cs
tests/OpenWebUI.Api.Tests/LspResponseTests.cs
tests/OpenWebUI.Api.Tests/LspTests.cs
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001 — Locations têm accounting exato
`LspResponse` deve expor uma API aditiva que consulte/achate `cap + 1` candidatos válidos, devolva no máximo `cap` itens e marque `truncated=true` somente quando houver pelo menos uma localização válida além do cap.

**Input:** array com exatamente 50 locations válidas e cap 50  
**Output:** 50 itens retornados, `truncated=false`.

**Input:** array com 51 locations válidas e cap 50  
**Output:** 50 itens retornados, `truncated=true`.

### RF-002 — Tools posicionais propagam metadata estruturada
`lsp_definition`, `lsp_references`, `lsp_implementation` e `lsp_type_definition` devem retornar `count` e `truncated` no payload estruturado sempre que executarem uma consulta posicional com sucesso, inclusive quando não houver localizações.

### RF-003 — Diagnostics informam total e corte real
`lsp_diagnostics` deve retornar `count` igual ao número exibido, `total` igual ao número de diagnostics conhecidos e `truncated=true` somente quando `total > count`. O texto existente, incluindo o sufixo `[...N mais]`, permanece inalterado.

### RF-004 — Erros e guards não fabricam truncamento
Quando a tool falhar por guard, path inválido, servidor indisponível ou ausência de servidor em workspace-wide diagnostics, ela pode manter resultado somente texto; esses erros não devem receber `truncated=true`.

### RF-005 — Sem regressão visível ou vazamento
Nenhum texto visível ao modelo muda; nenhum conteúdo adicional de símbolo, path, diagnostic, command, argument ou secret é copiado para metadata além dos contadores numéricos e booleanos definidos.

## 5. API Contract

Payloads estruturados aditivos:

```json
{
  "count": 50,
  "truncated": true
}
```

```json
{
  "count": 50,
  "total": 73,
  "truncated": true
}
```

Não há endpoint HTTP novo nem mudança de schema persistido. O envelope runtime existente consome `truncated` por `ToolExecutor`; nenhum campo novo é exigido no executor.

## 6. Acceptance Criteria

- [x] **Given** exatamente `ResultCap` locations válidas **when** `FlattenLocationsWithAccounting` executa **then** retorna todos os itens e `truncated=false`.
- [x] **Given** `ResultCap + 1` locations válidas **when** `FlattenLocationsWithAccounting` executa **then** retorna `ResultCap` itens e `truncated=true`.
- [x] **Given** entradas inválidas entre locations **when** há ou não excedente válido **then** apenas locations válidas contam para a prova de truncamento.
- [x] **Given** `lsp_definition` ou `lsp_references` com resultado truncado **when** executada **then** metadata contém `count` e `truncated=true` sem alterar o texto.
- [x] **Given** `lsp_implementation` ou `lsp_type_definition` com resultado no cap exato **when** executada **then** metadata contém `truncated=false`.
- [x] **Given** 73 diagnostics e cap 50 **when** `lsp_diagnostics` executa **then** metadata contém `count=50`, `total=73`, `truncated=true`.
- [x] **Given** exatamente 50 diagnostics e cap 50 **when** `lsp_diagnostics` executa **then** `truncated=false`.
- [x] **Given** erro de guard/path/server **when** a tool executa **then** não há truncamento estrutural fabricado.
- [x] **Given** envelope final de uma tool LSP autolimitada **when** inspecionado **then** `truncated` é conhecido (`true`/`false`) em vez de `null` para execuções com payload estruturado.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| resultado `null`/undefined | LSP sem resposta | lista vazia, `truncated=false` |
| objeto único | uma `Location` | `count=1`, `truncated=false` |
| `LocationLink` | `targetUri` + ranges | tratado como location válida |
| cap `int.MaxValue` | probe accounting | sem overflow |
| diagnostics vazios | nenhum diagnostic | texto existente e `truncated=false` |
| erro antes da consulta | server ausente/path inválido | sem metadata de truncamento positiva |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests de locations:** criar testes de `FlattenLocationsWithAccounting` para cap exato, excedente, entradas inválidas e `int.MaxValue`; confirmar red.
- [x] **T2 — Implementar accounting de locations:** adicionar API/probe e integrar à formatação posicional sem mudar texto.
- [x] **T3 — Red/green tools posicionais:** cobrir metadata das quatro tools posicionais ou camada compartilhada equivalente.
- [x] **T4 — Red/green diagnostics:** cobrir metadata `count/total/truncated` e cap exato; implementar.
- [x] **T5 — Docs/validation:** documentar pt/en, rodar build Release `--no-incremental`, regressões focadas, guards, PR e CI verdes.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green; build Release limpo.
- Unitário: `LspResponse` com JSON sintético de `Location`/`LocationLink`.
- Integração/hermética: tools LSP com clientes/serviços fake ou testes existentes da camada compartilhada.
- Docs: `check-docs-parity.py` e `check-spec-status.py` verdes.
- Sem migration, UI, env var, workflow ou dependency nova.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não introduzir sandbox/outposts/remote execution.
- Não copiar output/arguments/conteúdo/comandos para telemetria além de contadores numéricos.
- Não persistir/logar secrets além do mecanismo existente.
- Não usar suppressions/NOSONAR/pragma/ExcludeFromCodeCoverage.
- Documentação operacional em pt-BR e en-US.

## 9. Definition of Done

- [x] RF-001…RF-005 implementados.
- [x] AC-01…AC-09 passando com cobertura NUnit.
- [x] Nenhum texto visível ao modelo alterado.
- [x] Nenhuma mudança de workflow/CI, sandbox/outposts/remote execution, eval pago ou issue automática.
- [x] `dotnet build OpenWebUI.slnx --configuration Release --no-incremental` limpo.
- [x] Regressões focadas verdes localmente; suíte completa verde em CI ou localmente quando prático.
- [x] PR mergeado somente com CI/review verdes; validação pós-merge da `main` verde.
- [x] SPEC arquivada em `docs/specs/` com seção `Delivered` precisa após validação pós-merge.

**Next action after DoD is complete:** avaliar `job_output`/rich readers/gh ou avançar para canonical execution context/error taxonomy, conforme o próximo menor incremento de `spec-01`.


## Delivered

Entregue no PR #1032. Devin Review não encontrou achados. O PR foi mergeado externamente antes do término de todos os checks da branch; por isso a evidência final é a validação pós-merge da `main` `08da695c`: 25 checks verdes e 2 skips esperados, incluindo testes/cobertura, Qodana, build e gates de segurança. Validação local antes do PR: build Release `--no-incremental` limpo, 185/185 testes LSP verdes e guards documentais/client verdes.

## Open Questions / Pending Ambiguity

- Nenhuma nesta fatia. `lsp_hover` permanece fora porque não há cap de lista equivalente; se surgir truncamento textual específico de hover, ele exigirá evidência e fatia própria.

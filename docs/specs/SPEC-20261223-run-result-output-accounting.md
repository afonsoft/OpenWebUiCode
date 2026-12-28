# SPEC-20261223-run-result-output-accounting

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `run-result-output-accounting` |
| Type | `Feature` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798048200-run-result-accounting` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** consumidor machine/API de runs agentic
**I want** que `builtin:run_result` informe quando o cap interno de 6.000 caracteres omitir conteúdo da run filha
**So that** o envelope `runtime.output` e clientes machine-readable não confundam uma colheita parcial com o resultado completo.

**Problem context:**
`run_result` aplica `MaxResultChars=6000` e reticências em conteúdo legado, structured output válido e output inválido permissivo, mas não emite `truncated`, `originalOutputChars` nem `partialResult`. Sem contabilidade, um resultado cortado pode ser tratado como completo/self-bounded. Esta fatia implementa o próximo incremento pequeno de RF-002 do blueprint `spec-01-unified-tool-runtime`, sem alterar texto visível, caps ou o protocolo de retentativa estruturada.

## 2. Scope

**In scope:**
- Metadata aditivo exato de truncamento para conteúdo retornado por `run_result` quando o cap de 6.000 caracteres se aplica.
- Separar cobertura de: conteúdo legado de run concluída, JSON canônico de structured output válido e output original inválido em modo permissivo.
- `partialResult=true` nesses resultados de conteúdo porque a tool é intrinsicamente capada.
- Testes NUnit red→green para boundary exato/overflow e caminhos que não devem fabricar truncamento.
- Documentação operacional pt-BR/en-US.

**Out of scope:**
- Não alterar texto visível ao modelo, cap de 6.000 caracteres, reticências, retry/correction chain, `output_schema`, status da run ou autoridade owner-scoped.
- Não implementar continuation handle nem recuperação do conteúdo omitido.
- Não alterar `delegate_task wait=true`, erros de runs truncados a 500 caracteres, UI, migrations, env vars, workflows/CI, sandbox/outposts/remote execution ou ACP.

## 3. Technical Context

Arquivos a ler antes de implementar:
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/RunResultBuiltinTool.cs`
- `tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs` (somente como referência de fixture/contratos existentes)
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md`

Arquivos previstos para modificação:
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/RunResultBuiltinTool.cs`
- `tests/OpenWebUI.Api.Tests/RunResultOutputAccountingTests.cs`
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md`

## 4. Requirements

### RF-001 — Conteúdo legado concluído tem contabilidade exata

Quando uma run concluída sem `output_schema` retornar conteúdo, o payload estruturado deve incluir `partialResult=true`, `truncated=false` no boundary exato/abaixo do cap e `truncated=true` + `originalOutputChars` quando o conteúdo original exceder 6.000 caracteres.

### RF-002 — Structured output válido tem contabilidade exata

Quando uma run concluída com contrato estruturado válido retornar JSON canônico, o payload estruturado deve aplicar a mesma contabilidade sobre o JSON canônico antes do cap, sem alterar `structured_output` completo já presente no payload.

### RF-003 — Output permissivo inválido tem contabilidade exata

Quando o modo permissivo retornar o output original inválido truncado com warning, o payload deve aplicar a mesma contabilidade sobre esse output original. Em modo strict, a mensagem objetiva de validation failure não é conteúdo da run e não deve fabricar truncamento.

### RF-004 — Estados sem conteúdo não fabricam truncamento

Runs pendentes/correndo/corrigindo, falhas/paradas, run ausente, argumento inválido e strict validation failure devem preservar o contrato atual e não receber `truncated=true` inventado. Campos de accounting podem ser omitidos nesses caminhos.

## 5. API Contract

Exemplo aditivo de metadata em uma colheita concluída:

```json
{
  "runId": "child",
  "chatId": "chat",
  "status": "completed",
  "hasWorktreeChanges": false,
  "truncated": true,
  "originalOutputChars": 6001,
  "partialResult": true
}
```

Não há endpoint novo, migration, mudança de SSE externo nem schema persistido.

## 6. Acceptance Criteria

- [x] **Given** conteúdo legado de exatamente 6.000 caracteres **when** `run_result` executa **then** `truncated=false` e `partialResult=true`.
- [x] **Given** conteúdo legado de 6.001 caracteres **when** `run_result` executa **then** `truncated=true`, `originalOutputChars=6001` e `partialResult=true`.
- [x] **Given** JSON canônico estruturado acima do cap **when** a colheita é válida **then** a mesma contabilidade aparece sem alterar `structured_output`.
- [x] **Given** output original inválido permissivo acima do cap **when** a retentativa falha **then** a mesma contabilidade aparece.
- [x] **Given** strict validation failure, running ou failed **when** `run_result` executa **then** não há `truncated=true` fabricado.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| exact cap | 6.000 chars | `truncated=false` |
| overflow mínimo | 6.001 chars | `truncated=true`, `originalOutputChars=6001` |
| sem conteúdo | completed com `PartialContent=null` | fallback existente, `truncated=false` |
| erro/pendência | failed/running/correcting | nenhum truncamento positivo inventado |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests:** criar testes de boundary/caminhos estruturados e confirmar red.
- [x] **T2 — Accounting:** implementar RF-001…RF-003 preservando texto/caps.
- [x] **T3 — Negative paths:** cobrir RF-004 e regressões existentes.
- [x] **T4 — Docs/validation:** documentar pt/en, rodar build Release `--no-incremental`, regressões focadas, guards, PR e CI verdes.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green; build Release limpo.
- Testes herméticos com SQLite temporário e dispatcher fake, sem rede externa.
- Docs/guards: `check-docs-parity.py`, `check-spec-status.py` e demais guards aplicáveis.
- Sem migration, UI, env var, workflow ou dependency nova.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não introduzir sandbox/outposts/remote execution.
- Não copiar conteúdo da run para metadata além de contadores/booleanos.
- Não persistir/logar secrets.
- Não usar suppressions/NOSONAR/pragma/ExcludeFromCodeCoverage.
- Documentação operacional em pt-BR e en-US.

## 9. Definition of Done

- [x] RF-001…RF-004 implementados.
- [x] AC-01…AC-05 passando com cobertura NUnit.
- [x] Nenhum texto visível ao modelo ou comportamento de retry/autorização alterado.
- [x] Nenhuma mudança de workflow/CI, sandbox/outposts/remote execution, eval pago ou issue automática.
- [x] `dotnet build OpenWebUI.slnx --configuration Release --no-incremental` limpo.
- [x] Regressões focadas verdes localmente; suíte completa verde em CI ou localmente quando prático.
- [x] PR mergeado somente com CI/review verdes; validação pós-merge da `main` verde.
- [x] SPEC arquivada em `docs/specs/` com seção `Delivered` precisa após validação pós-merge.

**Next action after DoD is complete:** avaliar `delegate_task wait=true` output accounting, taxonomia explícita de approvals/hooks/policies ou canonical execution context conforme o próximo menor incremento de `spec-01`.

## Open Questions / Pending Ambiguity

- Nenhuma nesta fatia. Recuperar conteúdo omitido permanece fora porque exige continuation handle/paginação própria.

## Delivered

Entregue em [PR #1045](https://github.com/afonsoft/OpenWebUiCode/pull/1045), mergeado como `dfa98a9c feat: account for run result output truncation (#1045)`. O merge ocorreu externamente antes do gate final; o head `1f8332b7` terminou com 23 checks passando, 2 falhas de Qodana e 2 skipped. As falhas eram exatamente dois warnings novos no teste recém-criado (`Enqueued` do dispatcher fake não consultado/passível de private), sem falha funcional.

O fix-forward test-only [PR #1046](https://github.com/afonsoft/OpenWebUiCode/pull/1046) removeu esse estado desnecessário e foi mergeado como `07d51a61 test: clean up run result qodana warnings (#1046)`. Devin Review do PR de implementação não encontrou achados.

Validação local registrada no PR: build Release `--no-incremental` limpo, 267/267 regressões focadas em `RunResultOutputAccountingTests`, `BuiltinToolsTests` e `ToolSearchTests`, além de guards documentais/cliente verdes.

Validação pós-merge da `main` integrada em `c0c8789288231491838fb8dc9566e096dbb928ec`: 26 checks passando, 0 falhas, 1 skipped, incluindo Tests + Coverage Gate, Docker Image Build, CodeQL e Qodana limpos após o fix-forward.

# SPEC-20261223-delegate-output-accounting

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `delegate-output-accounting` |
| Type | `Feature` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798050600-delegate-output-accounting` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** consumidor machine/API de subagentes
**I want** que `builtin:delegate_task` com `wait=true` informe quando o cap interno de 6.000 caracteres omitir conteúdo da run filha
**So that** o envelope `runtime.output` e clientes machine-readable não confundam uma delegação parcial com o resultado completo.

**Problem context:**
`delegate_task wait=true` aplica `MaxResultChars=6000` e reticências ao conteúdo legado, ao JSON canônico estruturado válido e ao output original inválido permissivo, mas não emite `truncated`, `originalOutputChars` nem `partialResult`. Esta fatia estende o accounting já entregue em `run_result` para o caminho síncrono de delegação, sem alterar texto visível, caps, auto-merge ou a retentativa estrutural.

## 2. Scope

**In scope:**
- Metadata aditivo exato de truncamento para conteúdo retornado por `delegate_task wait=true` quando o cap de 6.000 caracteres se aplica.
- Cobrir conteúdo legado concluído, JSON canônico de structured output válido e output original inválido em modo permissivo.
- `partialResult=true` nesses resultados de conteúdo porque a tool é intrinsicamente capada.
- Testes NUnit red→green para boundary exato/overflow e caminhos que não devem fabricar truncamento.
- Documentação operacional pt-BR/en-US.
- Cleanup mínimo dos warnings Qodana já baselineados em `DelegateTaskBuiltinTool.cs` quando necessário para evitar regressão por deslocamento de linhas.

**Out of scope:**
- Não alterar texto visível ao modelo, cap de 6.000 caracteres, reticências, polling/timeout, auto-merge, retry/correction chain, `output_schema`, autorização ou profundidade de delegação.
- Não alterar `wait=false`, `run_result`, erros de runs truncados a 500 caracteres, UI, migrations, env vars, workflows/CI, sandbox/outposts/remote execution ou ACP.
- Não implementar continuation handle nem recuperação do conteúdo omitido.

## 3. Technical Context

Arquivos a ler antes de implementar:
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs`
- `tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs` (somente como referência de fixture/contratos existentes)
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md`

Arquivos previstos para modificação:
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs`
- `tests/OpenWebUI.Api.Tests/DelegateTaskOutputAccountingTests.cs`
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md`

## 4. Requirements

### RF-001 — Conteúdo legado concluído tem contabilidade exata

Quando `wait=true` colher uma run filha concluída sem `output_schema`, o payload estruturado deve incluir `partialResult=true`, `truncated=false` no boundary exato/abaixo do cap e `truncated=true` + `originalOutputChars` quando o conteúdo original exceder 6.000 caracteres.

### RF-002 — Structured output válido tem contabilidade exata

Quando a run filha concluída com contrato estruturado válido retornar JSON canônico, o payload estruturado deve aplicar a mesma contabilidade sobre o JSON canônico antes do cap, sem alterar `structured_output` completo já presente no payload.

### RF-003 — Output permissivo inválido tem contabilidade exata

Quando o modo permissivo retornar o output original inválido truncado com warning, o payload deve aplicar a mesma contabilidade sobre esse output original. Em modo strict, a mensagem objetiva de validation failure não é conteúdo da run e não deve fabricar truncamento.

### RF-004 — Estados sem conteúdo não fabricam truncamento

Timeout ainda running, falhas/paradas, argumento inválido e strict validation failure devem preservar o contrato atual e não receber `truncated=true` inventado. Campos de accounting podem ser omitidos nesses caminhos.

## 5. API Contract

Exemplo aditivo de metadata em uma delegação concluída:

```json
{
  "childChatId": "chat",
  "childRunId": "run",
  "status": "completed",
  "truncated": true,
  "originalOutputChars": 6001,
  "partialResult": true
}
```

Não há endpoint novo, migration, mudança de SSE externo nem schema persistido.

## 6. Acceptance Criteria

- [x] **Given** conteúdo legado de exatamente 6.000 caracteres **when** `delegate_task wait=true` conclui **then** `truncated=false` e `partialResult=true`.
- [x] **Given** conteúdo legado de 6.001 caracteres **when** `delegate_task wait=true` conclui **then** `truncated=true`, `originalOutputChars=6001` e `partialResult=true`.
- [x] **Given** JSON canônico estruturado acima do cap **when** a delegação é válida **then** a mesma contabilidade aparece sem alterar `structured_output`.
- [x] **Given** output original inválido permissivo acima do cap **when** a retentativa falha **then** a mesma contabilidade aparece.
- [x] **Given** strict validation failure, failed ou timeout running **when** `delegate_task` retorna **then** não há `truncated=true` fabricado.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| exact cap | 6.000 chars | `truncated=false` |
| overflow mínimo | 6.001 chars | `truncated=true`, `originalOutputChars=6001` |
| sem conteúdo | completed com `PartialContent=null` | fallback existente, `truncated=false` |
| erro/timeout | failed/stopped/running após timeout | nenhum truncamento positivo inventado |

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
- Não copiar conteúdo da run filha para metadata além de contadores/booleanos.
- Não persistir/logar secrets.
- Não usar suppressions/NOSONAR/pragma/ExcludeFromCodeCoverage.
- Documentação operacional em pt-BR e en-US.

## 9. Definition of Done

- [x] RF-001…RF-004 implementados.
- [x] AC-01…AC-05 passando com cobertura NUnit.
- [x] Nenhum texto visível ao modelo ou comportamento de retry/auto-merge/autorização alterado.
- [x] Nenhuma mudança de workflow/CI, sandbox/outposts/remote execution, eval pago ou issue automática.
- [x] `dotnet build OpenWebUI.slnx --configuration Release --no-incremental` limpo.
- [x] Regressões focadas verdes localmente; suíte completa verde em CI ou localmente quando prático.
- [x] PR mergeado somente com CI/review verdes; validação pós-merge da `main` verde.
- [x] SPEC arquivada em `docs/specs/` com seção `Delivered` precisa após validação pós-merge.

**Next action after DoD is complete:** avaliar taxonomia explícita de approvals/hooks/policies ou canonical execution context conforme o próximo menor incremento de `spec-01`.

## Open Questions / Pending Ambiguity

- Nenhuma nesta fatia. Recuperar conteúdo omitido permanece fora porque exige continuation handle/paginação própria.

## Delivered

Entregue em [PR #1047](https://github.com/afonsoft/OpenWebUiCode/pull/1047), mergeado como `22fb1cbb feat: account for delegate output truncation (#1047)`. O merge ocorreu externamente antes do gate final; o head `29973f78` terminou com 23 checks passando, 2 falhas de Qodana e 2 skipped. As falhas eram exatamente dois warnings novos de `RedundantNameQualifier` no teste recém-criado, sem falha funcional; Devin Review não encontrou achados.

O fix-forward test-only [PR #1048](https://github.com/afonsoft/OpenWebUiCode/pull/1048) removeu as qualificações redundantes, foi validado completamente verde no branch (24 passando, 0 falhas, 2 skipped, Qodana limpo) e mergeado como `c0c87892 test: clean up delegate qodana warnings (#1048)`.

Validação local registrada no PR: build Release `--no-incremental` limpo, 10/10 testes focados pós-rebase (`delegate_task` + `run_result`), regressão pré-rebase 249/249 com builtins e guards documentais/cliente verdes.

Validação pós-merge da `main` em `c0c8789288231491838fb8dc9566e096dbb928ec`: 26 checks passando, 0 falhas, 1 skipped, incluindo Tests + Coverage Gate, Docker Image Build, CodeQL e Qodana limpos após o fix-forward.

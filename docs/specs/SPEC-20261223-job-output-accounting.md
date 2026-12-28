# SPEC-20261223-job-output-accounting

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `job-output-accounting` |
| Type | `Feature` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798027892-job-output-accounting` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** consumidor machine/API de runs agentic
**I want** que `job_output` informe truncamento real da cauda do log e o tamanho original conhecido
**So that** o envelope `runtime.output` diferencie log completo de cauda parcial sem depender do prefixo textual `…`, que pode ser removido ou alterado pela compressão.

**Problem context:**
`job_output` lê no máximo `tail_chars` do log persistido. Hoje o payload usa `output.StartsWith('…')` como proxy de truncamento. Isso é frágil porque a compressão opcional pode remover o prefixo, e outputs completos que comecem com `…` podem ser classificados errado. `ChatJobService` conhece o tamanho completo do arquivo antes de aplicar a cauda, portanto a contabilidade pode ser exata. Esta é a próxima fatia pequena de RF-002 do blueprint `spec-01-unified-tool-runtime`, restrita a `job_output`.

## 2. Scope

**In scope:**
- Retornar contabilidade exata da leitura de log em `ChatJobService` sem alterar endpoints existentes.
- Propagar metadata aditivo `truncated` e, quando houver corte, `originalOutputChars` em `builtin:job_output`.
- Preservar o texto visível ao modelo, o comportamento de compressão e os endpoints HTTP existentes.
- Testes red→green de cap exato, excedente, prefixo `…` em log curto e compressão.
- Documentação operacional pt-BR/en-US.

**Out of scope:**
- Mudanças em `job_list`, `job_kill`, `shell_exec`, `wait_for`, lifecycle/sandbox de jobs ou endpoints HTTP.
- Paginação/continuation handle para recuperar partes anteriores do log.
- Compressão token optimizer além de preservar seu comportamento existente.
- Rich readers, `gh_*`, canonical execution context/error taxonomy, UI, migrations, env vars, workflows/CI, sandbox/outposts/remote execution ou ACP v2.

## 3. Technical Context

**Where the change happens:**
- `src/OpenWebUI.Infrastructure/ChatTools/ChatJobService.cs` — leitura do arquivo e tamanho original antes da cauda.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/JobBuiltinTools.cs` — payload estruturado de `job_output`.
- `tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs` — regressões existentes de jobs/output.
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md` — contrato operacional.

**Files to read before implementing:**
- `docs/specs/SPEC-20261223-builtin-output-accounting.md` ou arquivado equivalente quando disponível.
- `docs/specs/SPEC-20261223-tool-output-accounting-migration.md`
- `docs/specs/SPEC-20261223-tool-result-runtime-envelope.md`
- `docs/sdd/specs/spec-01-unified-tool-runtime.md`
- arquivos listados acima.

**Files to create or modify:**
```text
.specs/SPEC-20261223-job-output-accounting.md
src/OpenWebUI.Infrastructure/ChatTools/ChatJobService.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/JobBuiltinTools.cs
tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001 — ChatJobService conhece o corte da cauda
A leitura de output deve medir o tamanho total do arquivo antes de aplicar `tail_chars` e expor essa contabilidade sem mudar o contrato dos consumidores HTTP existentes.

### RF-002 — `job_output` propaga metadata exato
`builtin:job_output` deve retornar `truncated=true` somente quando o log completo for maior que a cauda solicitada; quando verdadeiro, deve incluir `originalOutputChars` com o tamanho total conhecido do log lido.

### RF-003 — Compressão não apaga contabilidade
Quando o token optimizer comprimir a saída, `truncated` e `originalOutputChars` devem continuar descrevendo o corte da cauda do log original, sem inferir truncamento do texto comprimido.

### RF-004 — Cap exato e logs iniciados por reticências
Log com tamanho exatamente igual a `tail_chars` deve reportar `truncated=false`; log curto cujo primeiro caractere seja `…` também deve reportar `false`.

### RF-005 — Erros não fabricam truncamento
`job_id` ausente/inexistente ou arquivo de log inexistente não devem receber `truncated=true`; o texto e status de erro existentes permanecem.

## 5. API Contract

Payload estruturado aditivo de `builtin:job_output` em log truncado:

```json
{
  "jobId": "job-id",
  "status": "completed",
  "exitCode": 0,
  "truncated": true,
  "originalOutputChars": 12000
}
```

Não há endpoint HTTP novo nem mudança de schema persistido. O envelope runtime existente consome `truncated`/`originalOutputChars` por `ToolExecutor`; nenhum campo novo é exigido no executor.

## 6. Acceptance Criteria

- [x] **Given** log maior que `tail_chars` **when** `job_output` executa **then** metadata contém `truncated=true` e `originalOutputChars` igual ao tamanho total do log.
- [x] **Given** log exatamente igual a `tail_chars` **when** `job_output` executa **then** metadata contém `truncated=false` e omite `originalOutputChars`.
- [x] **Given** log curto iniciado por `…` **when** `job_output` executa **then** `truncated=false`.
- [x] **Given** log truncado comprimido pelo token optimizer **when** `job_output` executa **then** `truncated=true` mesmo se o texto comprimido não começar com `…`.
- [x] **Given** log inexistente ou vazio **when** `job_output` executa **then** `truncated=false` e nenhum tamanho original é inventado.
- [x] **Given** `job_id` inexistente/ausente **when** a tool executa **then** não há truncamento estrutural positivo fabricado.
- [x] **Given** envelope final de `job_output` truncado **when** inspecionado **then** `truncated` e `originalChars` são conhecidos sem copiar output/comando/secret.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| arquivo de log ausente | job sem output persistido | output vazio existente, `truncated=false` |
| exact cap | log length == tail_chars | `truncated=false`, sem `originalOutputChars` |
| unicode/multibyte | tamanho em chars .NET | contabilidade em `string.Length`, consistente com envelope |
| compressão desabilitada/indisponível | optimizer null ou recovery command | contabilidade da cauda permanece |
| erro antes da leitura | job inexistente/outro usuário | somente texto de erro existente |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests:** cobrir excedente, cap exato, log curto com `…`, compressão e erro; confirmar red antes da implementação.
- [x] **T2 — Contabilidade no service:** medir tamanho completo e expor resultado detalhado sem quebrar consumidores existentes.
- [x] **T3 — Metadata na tool:** propagar `truncated`/`originalOutputChars` preservando compressão/texto.
- [x] **T4 — Executor/envelope:** validar composição final quando prático usando o fluxo genérico existente.
- [x] **T5 — Docs/validation:** documentar pt/en, rodar build Release `--no-incremental`, regressões focadas, guards, PR e CI verdes.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green; build Release limpo.
- Integração/hermética: jobs reais em workspace temporário usando os testes existentes.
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
- [x] AC-01…AC-07 passando com cobertura NUnit.
- [x] Nenhum texto visível ao modelo alterado.
- [x] Nenhuma mudança de workflow/CI, sandbox/outposts/remote execution, eval pago ou issue automática.
- [x] `dotnet build OpenWebUI.slnx --configuration Release --no-incremental` limpo.
- [x] Regressões focadas verdes localmente; suíte completa verde em CI ou localmente quando prático.
- [x] PR mergeado somente com CI/review verdes; validação pós-merge da `main` verde.
- [x] SPEC arquivada em `docs/specs/` com seção `Delivered` precisa após validação pós-merge.

**Next action after DoD is complete:** avaliar rich readers/`gh_*` ou avançar para canonical execution context/error taxonomy, conforme o próximo menor incremento de `spec-01`.


## Delivered

Entregue no PR #1034, com fix-forward de Qodana/teste no PR #1036. O PR #1034 foi mergeado externamente antes do término de todos os checks da branch; a validação pós-merge encontrou 1 achado novo do Qodana em `ChatJobService`, corrigido pelo PR #1036 com CI 26/26 verde e Devin Review sem achados. Validação final da `main` no commit `2e82bde7`: 26 checks verdes e 1 skip esperado, incluindo testes/cobertura, Qodana, build e gates de segurança. Validação local antes do PR #1034: build Release `--no-incremental` limpo, 7/7 testes novos, 32/32 regressões de jobs, 21/21 testes de workspace test-run e guards documentais/client verdes.

## Open Questions / Pending Ambiguity

- Nenhuma nesta fatia. Recuperação de trechos anteriores do log permanece fora porque exige paginação/continuation handle própria.

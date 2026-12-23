# SPEC-20261223-builtin-output-accounting

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `builtin-output-accounting` |
| Type | `Feature` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798019633-builtin-output-accounting` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** consumidor machine/API de runs agentic
**I want** que outputs autolimitados de builtins de execução/web carreguem tamanho original comprovável e que caps de itens LSP sejam exatos
**So that** o envelope `runtime.output` informe truncamento real, sem falsos positivos em cap exato e sem perder a magnitude do corte.

**Problem context:**
`SPEC-20261223-tool-output-accounting-migration` migrou MCP/python/file/search para contabilidade explícita. Restam builtins que já aplicam cap próprio: shell/processos e `fetch_url` sabem quando cortam, mas não informam o tamanho original; `lsp_symbols` e `lsp_workspace_symbols` marcam `truncated=true` no cap exato porque usam `count >= cap` sem provar a existência de um item adicional. Esta é uma fatia pequena do blueprint `spec-01` RF-002, focada em contabilidade e exatidão — não em recuperação de output nem em runtime unificado completo.

## 2. Scope

**In scope:**
- Estender `ProcessOutcome` e `PersistentShellOutcome` com `OriginalOutputChars` aditivo quando o cap de output corta stdout/stderr.
- Propagar `originalOutputChars` no metadata estruturado de `shell_exec` (one-shot e persistente), `code_interpreter` e `fetch_url` quando houver corte comprovado.
- Corrigir `lsp_symbols` e `lsp_workspace_symbols` para consultar `cap + 1` internamente e marcar `truncated=true` somente quando existir pelo menos um símbolo adicional além do cap.
- Fazer `ToolExecutor` extrair `originalOutputChars` de metadata estruturado bem tipado e propagá-lo para `runtime.output.originalChars` quando aplicável.
- Manter compatibilidade dos textos visíveis ao modelo e dos campos estruturados existentes.
- Documentação operacional pt-BR/en-US.

**Out of scope:**
- Recuperação de output completo, recovery handles/opaque artifacts ou continuação de leitura.
- `job_output`, `gh_*`, `read_pdf`/rich readers, diagnostics/locations/hover LSP ou outros self-limiting builtins não listados.
- Alteração dos caps existentes, do orçamento central de linhas/bytes ou do texto visível ao modelo.
- Sandbox/outposts/remote execution, ACP v2/remote, workflows/CI, migrations, env vars ou UI.

## 3. Technical Context

**Where the change happens:**
- `src/OpenWebUI.Infrastructure/ChatTools/ChatProcessRunner.cs` — contabilidade de processo one-shot.
- `src/OpenWebUI.Infrastructure/ChatTools/PersistentShellService.cs` — contabilidade de processo persistente.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs` — metadata de shell.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/CodeInterpreterBuiltinTool.cs` — metadata do interpretador.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/FetchUrlBuiltinTool.cs` — metadata de fetch.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/LspBuiltinTools.cs` — cap exato de símbolos.
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs` — extração/propagação de metadata.
- `tests/OpenWebUI.Api.Tests/` — regressões focadas.
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md` — contrato operacional.

**Files to read before implementing:**
- `docs/specs/SPEC-20261223-tool-output-accounting-migration.md`
- `docs/specs/SPEC-20261223-tool-result-runtime-envelope.md`
- `docs/sdd/specs/spec-01-unified-tool-runtime.md`
- arquivos listados acima.

**Files to create or modify:**
```text
.specs/SPEC-20261223-builtin-output-accounting.md
src/OpenWebUI.Infrastructure/ChatTools/ChatProcessRunner.cs
src/OpenWebUI.Infrastructure/ChatTools/PersistentShellService.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/CodeInterpreterBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/FetchUrlBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/LspBuiltinTools.cs
src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs
tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs
tests/OpenWebUI.Api.Tests/LspResponseTests.cs
tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs ou teste equivalente do executor/envelope
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001 — Processos contam o tamanho original do output cortado
`ChatProcessRunner` deve preservar o tamanho combinado de stdout/stderr antes do corte em `ProcessOutcome.OriginalOutputChars` somente quando `Truncated=true`. Sem corte, o campo permanece `null`. O mesmo vale para `PersistentShellService`/`PersistentShellOutcome`.

**Input:** comando que emite mais de `maxOutputChars`  
**Output:** `Truncated=true`, `Output.Length <= maxOutputChars`, `OriginalOutputChars` igual ao tamanho combinado antes do corte.

### RF-002 — Builtins de execução propagam o tamanho original
`shell_exec` e `code_interpreter` devem incluir `originalOutputChars` no payload estruturado quando o runner reportar corte. O campo é aditivo e não deve aparecer quando não houve corte.

### RF-003 — `fetch_url` informa o tamanho original do texto cortado
Quando o texto extraído exceder `max_chars`, `fetch_url` deve incluir `originalOutputChars` com o tamanho do texto antes do corte. O comportamento SSRF, redirects, scrub e texto visível permanecem inalterados.

### RF-004 — Caps de símbolos LSP são exatos
`lsp_symbols` e `lsp_workspace_symbols` devem provar a existência de um item adicional consultando `cap + 1` internamente. Exatamente `cap` símbolos retorna `truncated=false`; `cap + 1` ou mais retorna `truncated=true` e expõe somente `cap` itens.

### RF-005 — Executor propaga metadata bem tipada
`ToolExecutor` deve ler `originalOutputChars` somente quando o payload estruturado for objeto e o valor for inteiro não negativo. Quando houver truncamento comprovado e nenhum tamanho mais específico do bound central, esse valor deve chegar a `ToolExecutionOutcome.OriginalOutputChars` e ao envelope `runtime.output.originalChars`.

### RF-006 — Sem vazamento de conteúdo ou mudança visível
Nenhum conteúdo, comando, argumento, URL completa sensível ou secret pode ser copiado para telemetria. Os textos retornados ao modelo não mudam nesta fatia.

## 5. API Contract

Sem endpoint público novo. Contrato interno/aditivo:

```csharp
public sealed record ProcessOutcome(
    int ExitCode,
    string Output,
    bool Truncated,
    bool TimedOut)
{
    public int? OriginalOutputChars { get; init; }
}
```

Payload estruturado aditivo quando há corte comprovado:

```json
{
  "truncated": true,
  "originalOutputChars": 18432
}
```

Envelope já existente passa a refletir esse valor quando aplicável:

```json
{
  "runtime": {
    "output": {
      "truncated": true,
      "truncationKnown": true,
      "originalChars": 18432
    }
  }
}
```

## 6. Acceptance Criteria

- [x] **Given** processo com saída abaixo do cap **when** executado **then** `truncated=false` e `originalOutputChars` ausente/null.
- [x] **Given** processo com saída acima do cap **when** executado **then** `truncated=true` e o tamanho original combinado é contabilizado.
- [x] **Given** shell persistente com saída acima do cap **when** executado **then** o metadata estruturado preserva o tamanho original sem alterar o texto.
- [x] **Given** `code_interpreter` com saída acima do cap **when** executado **then** o metadata estruturado preserva o tamanho original.
- [x] **Given** URL cujo texto excede `max_chars` **when** `fetch_url` executa **then** `truncated=true` e `originalOutputChars` corresponde ao texto antes do corte.
- [x] **Given** exatamente 50 símbolos de documento/workspace **when** LSP formata a resposta **then** `truncated=false`.
- [x] **Given** 51 símbolos de documento/workspace **when** LSP formata a resposta **then** retorna 50 e `truncated=true`.
- [x] **Given** metadata `originalOutputChars` inválido/string/negativo **when** executor processa **then** ele é ignorado sem falhar a tool.
- [x] **Given** builtin truncado com metadata válida **when** envelope é composto **then** `runtime.output.originalChars` contém o valor.
- [x] **Given** output/argumentos contendo secrets **when** envelope/metadata inspecionado **then** não há conteúdo, argumentos, comandos ou secrets copiados.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| stdout vazio + stderr longo | erro extenso | tamanho combinado inclui separador/ stderr conforme composição existente |
| exact cap de processo | output length == cap | `truncated=false`, sem `originalOutputChars` |
| exact cap de fetch | text length == max_chars | `truncated=false`, sem `originalOutputChars` |
| exact cap LSP | 50 símbolos | `truncated=false` |
| símbolos inválidos após o cap | item extra inválido | não conta como truncamento provado |
| central budget também corta | metadata original + bound central | envelope não rega metadados; valor mais representativo é preservado sem inventar tamanho desconhecido |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests de processo/fetch:** testes de `ChatProcessRunner`, shell/code interpreter e `fetch_url` para `originalOutputChars`; confirmar red.
- [x] **T2 — Contabilidade dos runners/builtins:** implementar campos aditivos e metadata.
- [x] **T3 — Red/green LSP cap exato:** testes de `FlattenSymbols`/`FlattenWorkspaceSymbols` e integração mínima das tools; implementar probe `cap + 1`.
- [x] **T4 — Red/green executor/envelope:** teste de extração de metadata válida/inválida e composição do envelope; implementar helper no executor.
- [x] **T5 — Docs/validation:** documentar pt/en, rodar build Release `--no-incremental`, regressões focadas, guards, PR e CI verdes.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green; build Release limpo.
- Unitário: runners puros e `LspResponse`/tools.
- Integração: `ToolExecutor` + envelope com builtin fake/metadata estruturado.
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

- [x] RF-001…RF-006 implementados.
- [x] AC-01…AC-10 passando com cobertura NUnit.
- [x] Nenhum conteúdo de output, raw arguments, comando ou secret copiado para metadata/telemetria.
- [x] Nenhuma mudança de workflow/CI, sandbox/outposts/remote execution, eval pago ou issue automática.
- [x] `dotnet build OpenWebUI.slnx --configuration Release --no-incremental` limpo.
- [x] Regressões focadas verdes localmente; suíte completa verde em CI ou localmente quando prático.
- [x] PR mergeado somente com CI/review verdes; validação pós-merge da `main` verde.
- [x] SPEC arquivada em `docs/specs/` com seção `Delivered` precisa após validação pós-merge.

**Next action after DoD is complete:** avaliar a próxima fatia de accounting/recuperação para `job_output`, rich readers e demais self-limiting builtins ou avançar para canonical execution context/error taxonomy.


## Delivered

Entregue no PR #1031. Validação do PR: 26 checks verdes, Qodana limpo e Devin Review sem achados no commit final; o cleanup Qodana foi test-only e validado pela esteira. Validação local: build Release `--no-incremental` limpo, regressão focada 9/9, regressão ampliada 253/253 e guards documentais/client verdes. A suíte completa foi validada pelo gate de testes/cobertura em CI. Validação pós-merge da `main` `de1da364`: 26 checks verdes, incluindo testes/cobertura e Qodana.

## Open Questions / Pending Ambiguity

- Nenhuma nesta fatia. Outputs sem tamanho original comprovável permanecem sem `originalChars`; não inventar valores.

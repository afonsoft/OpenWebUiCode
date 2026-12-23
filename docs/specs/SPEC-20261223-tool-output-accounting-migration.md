# SPEC-20261223-tool-output-accounting-migration

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `tool-output-accounting-migration` |
| Type | `Feature` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798011672-tool-output-accounting` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** consumidor machine/API de runs agentic
**I want** que MCP, Python e tools builtin de file/search reportem truncamento de output de forma verdadeira e estruturada
**So that** o envelope `runtime.output` não marque esses transportes como desconhecidos quando o runtime já sabe que houve corte, paginação ou cap de resultados.

**Problem context:**
A fatia anterior (`tool-result-runtime-envelope`) tornou o truncamento tri-state explícito. Builtin/HTTP já propagam alguns casos, mas MCP e Python ainda truncam silenciosamente em 4000 chars dentro de helpers que retornam apenas `string`. Além disso, tools de file/search expõem continuação textual (`file_read`, `file_grep`, `file_glob`, `file_list`) sem metadata estruturada `truncated`, fazendo o envelope reportar `false` para outputs que são uma página/capa parcial.

Esta é uma fatia vertical de RF-002 de `docs/sdd/specs/spec-01-unified-tool-runtime.md`: accounting verdadeiro nos pontos onde o runtime já conhece o corte. Ela não implementa recovery handles opacos nem migra todo o runtime para um envelope canônico interno.

## 2. Scope

**In scope:**
- Adicionar um outcome detalhado de texto compartilhado para transportes que aplicam cap de output.
- MCP `tools/call` e `read_resource`: propagar `OutputTruncated` e `OriginalOutputChars` quando o cap de 4000 chars corta o texto final; `false` quando não corta.
- Python tools: propagar a mesma contabilidade para resultado serializado e erros longos; manter API string existente como wrapper compatível.
- `ToolExecutor`: usar os outcomes detalhados MCP/Python em vez de marcar successful MCP/python como `unknown`.
- File/search builtins cobertos nesta fatia: `file_read`, `file_grep`, `file_glob`, `file_list` devem marcar `truncated` estruturalmente quando sua paginação/cap de resultado omitir dados.
- Testes unitários/integração cobrindo MCP, Python, file/search e envelope final.
- Documentação operacional/arquitetural pt-BR/en-US.

**Out of scope:**
- Mudança do cap hardcoded de 4000 chars de MCP/Python/HTTP ou do `ToolOutputService` central.
- Recovery handles/opacidade de artifact, continuação MCP/python ou leitura incremental desses outputs.
- Envelope canônico interno completo, error taxonomy rica, sandbox/outposts/remote execution.
- Metadata exata de truncamento para todos os demais builtins que já se autolimitam (`fetch_url`, LSP, shell, etc.); eles permanecem fora desta fatia.
- Mudanças em `.github/workflows/`, enforcement em CI, evals pagos ou issues automáticas.

## 3. Technical Context

**Where the change happens:**
- `src/OpenWebUI.Infrastructure/Services/McpClientService.cs` — caps silenciosos de tools/resources MCP.
- `src/OpenWebUI.Infrastructure/Services/PythonToolExecutor.cs` — cap silencioso de resultado/stderr Python.
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs` — integração dos outcomes detalhados em `ToolExecutionOutcome`.
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/FileBuiltinTools.cs` — metadata estrutural de truncamento/paginação.
- `tests/OpenWebUI.Api.Tests/` — regressões MCP/Python/builtin/envelope.

**Files to read before implementing:**
- `src/OpenWebUI.Infrastructure/Services/McpClientService.cs`
- `src/OpenWebUI.Infrastructure/Services/PythonToolExecutor.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/FileBuiltinTools.cs`
- `tests/OpenWebUI.Api.Tests/PythonToolExecutorTests.cs`
- `tests/OpenWebUI.Api.Tests/AgentPolishTests.cs`
- `tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs`
- `tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs`
- `docs/sdd/specs/spec-01-unified-tool-runtime.md`

**Files to create or modify:**
```text
.specs/SPEC-20261223-tool-output-accounting-migration.md
src/OpenWebUI.Infrastructure/Services/ToolTextOutcome.cs
src/OpenWebUI.Infrastructure/Services/McpClientService.cs
src/OpenWebUI.Infrastructure/Services/PythonToolExecutor.cs
src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/FileBuiltinTools.cs
tests/OpenWebUI.Api.Tests/PythonToolExecutorTests.cs
tests/OpenWebUI.Api.Tests/AgentPolishTests.cs
tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs
tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001: Outcome textual compartilhado
- **Description:** criar um contrato interno pequeno para texto final visível ao modelo, flag de truncamento e tamanho original conhecido.
- **Rules:** não copiar output para metadata adicional; `OriginalOutputChars` só existe quando houve corte conhecido; APIs antigas que retornam `string` permanecem compatíveis como wrappers.
- **Input → Output:** texto de 9000 chars + cap 4000 → `Text.Length=4000`, `OutputTruncated=true`, `OriginalOutputChars=9000`.

### RF-002: MCP accounting verdadeiro
- **Description:** `McpClientService` deve expor execução detalhada para `tools/call`, incluindo a tool virtual `read_resource`.
- **Rules:** compor primeiro o texto final que o modelo veria (incluindo prefixo de erro quando aplicável), aplicar o cap sobre esse texto final e reportar o tamanho anterior ao corte; erros antes da execução/output não são truncamento (`false`); comportamento da API string existente permanece para consumidores fora do loop agentic.
- **Input → Output:** MCP retorna 4500 chars → `ToolExecutionOutcome.OutputTruncated=true`, `OriginalOutputChars=4500`; envelope final `truncated=true`, `truncationKnown=true`.

### RF-003: Python accounting verdadeiro
- **Description:** `PythonToolExecutor` deve expor execução detalhada sem perder a compatibilidade da API `ExecuteAsync` string.
- **Rules:** resultado serializado, stderr longo e erro de execução passam pelo mesmo bounded final; não inventar truncamento em timeout, interpretador ausente ou erro curto; cancelamento continua propagando exceção.
- **Input → Output:** resultado Python de 9000 chars → texto final 4000 chars, outcome `true/9000` e envelope final com os mesmos valores.

### RF-004: File/search metadata estrutural
- **Description:** `file_read`, `file_grep`, `file_glob` e `file_list` devem incluir `truncated` booleano estrutural quando a resposta omite linhas/entradas/matches por paginação ou cap.
- **Rules:** `truncated=true` somente quando há evidência de pelo menos um item omitido; caps exatos sem item adicional devem ser `false` sempre que for possível determinar; o texto legado e os campos existentes permanecem; `totalLines`/offsets existentes não são renomeados.
- **Input → Output:** arquivo com 500 linhas lido com `limit=400` → metadata `truncated=true`; arquivo com 400 linhas lido com `limit=400` → `truncated=false`.

### RF-005: Integração com envelope existente
- **Description:** `ToolExecutor` deve propagar os outcomes MCP/Python e reconhecer o metadata estrutural file/search sem re-truncar saídas já limitadas.
- **Rules:** outputs self-truncated continuam fora do bound central para não perder o formato legado; quando não houver tamanho original conhecido em file/search, `originalChars` fica ausente; nunca fabricar contadores.
- **Input → Output:** grep truncado pelo cap → envelope `truncated=true`, `truncationKnown=true`, sem `originalChars` obrigatório.

### RF-006: Segurança e compatibilidade
- **Description:** a contabilidade não deve expor conteúdo adicional nem alterar autorização.
- **Rules:** não copiar output/arguments/comandos/secrets para runtime; não mudar visibilidade de servers MCP, workspace jail, approvals ou policies; consumidores antigos que esperam string continuam compilando.
- **Input → Output:** output com secret truncado → envelope contém somente tamanhos/flags, não conteúdo.

## 5. API Contract

Sem endpoint público novo. Contrato interno aditivo:

```csharp
public sealed record ToolTextOutcome(
    string Text,
    bool OutputTruncated,
    int? OriginalOutputChars);
```

Metadata estrutural aditiva de file/search passa a incluir `truncated` quando aplicável.
File/search também marca `partialResult=true` como contrato interno para distinguir paginação
sem cap de bytes de outputs self-bounded legados; esse marcador não copia conteúdo e permite
que o bound central continue protegendo o tamanho final. O payload `runtime.output` já
existente passa a observar esses valores:

```json
{
  "runtime": {
    "output": {
      "chars": 4000,
      "bytes": 4000,
      "truncated": true,
      "truncationKnown": true,
      "originalChars": 9000
    }
  }
}
```

## 6. Acceptance Criteria

- [x] **Given** MCP tool com output acima de 4000 chars **when** executada via `ToolExecutor` **then** outcome e envelope marcam truncamento conhecido com `originalChars` correto.
- [x] **Given** MCP tool com output curto **when** executada **then** outcome marca `OutputTruncated=false` e envelope não reporta unknown.
- [x] **Given** `read_resource` MCP acima do cap **when** executado **then** a mesma contabilidade é propagada.
- [x] **Given** Python tool retornando string acima de 4000 chars **when** executada **then** o wrapper string retorna 4000 chars e o outcome detalhado informa tamanho original.
- [x] **Given** stderr Python longo **when** a tool falha antes do marcador **then** o texto final continua bounded e o truncamento é conhecido.
- [x] **Given** `file_read` paginado com linhas restantes **when** executado **then** metadata contém `truncated=true`; sem linhas restantes contém `false`.
- [x] **Given** `file_grep`/`file_glob` no cap exato sem item adicional **when** executado **then** metadata não fabrica truncamento; com item adicional marca `true`.
- [x] **Given** `file_list` atingindo cap com entradas adicionais **when** executado **then** metadata marca `true`.
- [x] **Given** envelope final de MCP/python **when** inspecionado **then** `truncated` não é `null` para execuções concluídas.
- [x] **Given** consumidores antigos de MCP/Python **when** compilam/usam APIs string existentes **then** não exigem mudança de chamada.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| MCP server desabilitado/inexistente | erro antes da execução | `OutputTruncated=false` |
| MCP result `IsError` longo | prefixo + corpo | cap aplicado ao texto final, tamanho original do texto composto |
| Python timeout/intérprete ausente | erro local | `OutputTruncated=false` |
| Python cancelado pelo caller | cancellation token | exceção de cancelamento preservada |
| File read na última página exata | `offset+limit == totalLines` | `truncated=false` |
| Result cap exato | exatamente N itens e nenhum adicional | `truncated=false` quando detectável |
| Output com unicode | chars ≠ bytes UTF-8 | envelope mantém chars/bytes finais exatos |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests:** adicionar testes de outcome detalhado MCP/Python, metadata file/search e envelope final; confirmar red antes da implementação.
- [x] **T2 — Contrato compartilhado:** implementar `ToolTextOutcome` e helper de cap sem quebrar APIs string.
- [x] **T3 — MCP/Python:** migrar internals para outcomes detalhados e integrar `ToolExecutor`.
- [x] **T4 — File/search:** tornar caps/paginação estruturalmente verdadeiros nos quatro builtins cobertos.
- [x] **T5 — Docs/validation:** documentar pt/en, build Release `--no-incremental`, regressões focadas, guards, PR e CI verdes.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green; build Release limpo.
- Unitário: Python real quando disponível, MCP fake server existente, file tools em workspace temporário.
- Integração: envelope/eventos duráveis em `AgentLoopAutoChainTests` quando o custo for razoável.
- Docs: `check-docs-parity.py` verde.
- Sem migration, UI, env var, workflow ou dependency nova.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não introduzir sandbox/outposts/remote execution.
- Não copiar output/arguments/conteúdo para telemetria.
- Não persistir/logar secrets além do mecanismo existente.
- Não usar suppressions/NOSONAR/pragma/ExcludeFromCodeCoverage.
- Documentação operacional em pt-BR e en-US.

## 9. Definition of Done

- [x] RF-001…RF-006 implementados.
- [x] AC-01…AC-10 passando com cobertura NUnit.
- [x] Nenhum conteúdo de output, raw arguments, comando, arquivo ou secret copiado para `runtime`.
- [x] Nenhuma mudança de workflow/CI, sandbox/outposts/remote execution, eval pago ou issue automática.
- [x] `dotnet build OpenWebUI.slnx --configuration Release --no-incremental` limpo.
- [x] Regressões focadas verdes localmente; suíte completa verde em CI ou localmente quando prático.
- [x] PR mergeado somente com CI/review verdes; validação pós-merge da `main` verde.
- [x] SPEC arquivada em `docs/specs/` com seção `Delivered` precisa após validação pós-merge.

**Next action after DoD is complete:** archive this SPEC and continue with canonical execution context/error taxonomy or the next executable vertical of `spec-01`/`spec-05`.

## Delivered

Entregue no PR #1029. Validação do PR: 26 checks verdes, Qodana limpo, cobertura aprovada e Devin Review sem achados no commit de implementação; o commit seguinte foi test-only e validado pelo CI completo. Validação local: build Release `--no-incremental` limpo, regressão focada 15/15, regressão ampliada MCP/Python/builtin 315/315 e guards documentais/client verdes. A suíte completa foi validada pelo gate de testes/cobertura em CI. Validação pós-merge da `main` `a2e40134`: 26 checks verdes, incluindo testes/cobertura e Qodana.

## Open Questions / Pending Ambiguity

- Nenhuma para esta fatia. Demais builtins autolimitados (`fetch_url`, shell, LSP) ficam explicitamente fora e podem receber fatia posterior de metadata estrutural.

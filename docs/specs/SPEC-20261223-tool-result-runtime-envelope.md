# SPEC-20261223-tool-result-runtime-envelope

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `tool-result-runtime-envelope` |
| Type | `Feature` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798011200-tool-result-envelope` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** consumidor machine/API de runs agentic
**I want** que todo `tool_result` carregue um envelope aditivo com identidade de invocação, status normalizado, tempo de execução e contabilidade explícita de output
**So that** clientes possam correlacionar call/result, auditar truncamento e consumir resultados sem depender de formatos heterogêneos por transporte.

**Problem context:**
`docs/sdd/specs/spec-01-unified-tool-runtime.md` RF-002/RF-006 e `spec-05` exigem envelope de resultado, identidade de invocação e telemetria mínima. O runtime atual já possui correlação externa por `callId` e metadados legados de truncamento para alguns builtins, mas não há um contrato uniforme dentro do payload estruturado. Também há uma divergência de medição: o caminho sequencial inclui tempo de gate/aprovação no elapsed, enquanto o paralelo mede somente execução.

Esta é uma fatia vertical apenas do contrato/adaptador legado e correlação. Ela não migra todos os transports para accounting completo nem implementa o runtime unificado inteiro.

## 2. Scope

**In scope:**
- Adicionar envelope aditivo `runtime` ao payload estruturado de `tool_result` das runs desacopladas.
- Usar `call.Id` como `invocationId` inicial, preservando correlação 1:1 com o `callId` já emitido em `tool_call`/`tool_result`.
- Incluir `schemaVersion`, `tool`, `status`, `wallTimeMs` e `output` com contadores finais.
- Medir `wallTimeMs` apenas da execução da tool no caminho sequencial e paralelo, excluindo espera de gate/aprovação.
- Representar truncamento desconhecido como `null`/`truncationKnown:false`, nunca fabricar `false`.
- Propagar contabilidade comprovável de builtins e tools HTTP quando já disponível no ponto de execução.
- Preservar campos legados do payload estruturado e extrair `tasks` exatamente como antes.
- Feature flag `agentRuntime.unifiedEnvelope`, default habilitado para runs desacopladas e rollback sem deploy.
- Documentação operacional/arquitetural pt-BR/en-US.

**Out of scope:**
- Migração completa de MCP/python/file/search para accounting/truncation metadata; eles podem permanecer explicitamente `unknown` nesta fatia.
- Novo envelope externo de SSE/evento, mudança de endpoint público ou quebra de consumidores existentes.
- Canonical execution context completo, error taxonomy rica, retry taxonomy, sandbox/outposts/remote execution ou runtime-defined subagents.
- Mudanças em `.github/workflows/`, enforcement em CI, evals pagos ou criação automática de GitHub Issues.
- Alteração do texto visível ao modelo ou dos campos legados `truncated`, `outputPath`, `totalLines` e `totalBytes`.

## 3. Technical Context

**Where the change happens:**
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs` — ponto central de publicação de resultados e correção da janela de medição.
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs` — propagação mínima de truncamento conhecido em builtin/HTTP.
- `src/OpenWebUI.Infrastructure/ChatTools/` — helper puro do envelope/adaptador legado.
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — feature flag e passagem para o loop.
- `tests/OpenWebUI.Api.Tests/` — testes unitários do envelope e integração com mock provider/eventos duráveis.
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md` — contrato operacional.

**Files to read before implementing:**
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolOutputService.cs`
- `src/OpenWebUI.Infrastructure/Services/McpClientService.cs`
- `src/OpenWebUI.Infrastructure/Services/PythonToolExecutor.cs`
- `tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs`
- `docs/sdd/specs/spec-01-unified-tool-runtime.md`
- `docs/sdd/specs/spec-05-phased-delivery-plan.md`

**Files to create or modify:**
```text
.specs/SPEC-20261223-tool-result-runtime-envelope.md
src/OpenWebUI.Infrastructure/ChatTools/ToolResultRuntimeEnvelope.cs
src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs
src/OpenWebUI.Api/Completions/ChatPipeline.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
tests/OpenWebUI.Api.Tests/ToolResultRuntimeEnvelopeTests.cs
tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001: Envelope aditivo e versionado
- **Description:** todo `tool_result` das runs desacopladas deve carregar um payload estruturado objeto com propriedade aditiva `runtime` quando a flag estiver habilitada.
- **Rules:** campos legados são preservados; se o resultado legado for objeto, `runtime` é adicionado no mesmo objeto; se for primitivo/array, o valor legado é preservado em `value` dentro do objeto envelope porque o contrato exige objeto; se era `null`, o envelope passa a existir como objeto novo; `schemaVersion` inicial é `1`.
- **Input → Output:** `JsonElement?` legado + metadados da invocação → `JsonElement` objeto com campos legados/envelope.

### RF-002: Identidade e correlação
- **Description:** `runtime.invocationId` deve ser exatamente o `ProviderToolCall.Id` usado em `tool_call` e no envelope externo `callId` do `tool_result`.
- **Rules:** não gerar UUID novo nesta fatia; ids vazios continuam sendo propagados como estão porque são a identidade recebida do provider; `runtime.tool` é o nome exato chamado pelo modelo.
- **Input → Output:** call id `call-1` → `runtime.invocationId="call-1"` e mesmo `callId` externo.

### RF-003: Status e tempo mínimos
- **Description:** `runtime.status` usa taxonomia mínima `success`, `error` ou `denied`; `runtime.wallTimeMs` mede somente o tempo de execução da tool.
- **Rules:** decisões negadas pelo usuário/policy são `denied`; resultados gerados localmente pelo gate seguem o texto/outcome (`error` quando começam com prefixo de erro do runtime); a taxonomia é adaptadora legada, não uma classificação semântica perfeita; o caminho sequencial inicia o cronômetro após `PrepareCallAsync`/gate, assim como o paralelo já faz.
- **Input → Output:** execução aprovada concluída sem prefixo de erro → `success`; denial de gate → `denied`.

### RF-004: Contabilidade final e truncamento honesto
- **Description:** `runtime.output` deve conter `chars` e `bytes` UTF-8 do texto final visível ao modelo após transformações/avisos aplicáveis, antes do footer de histórico.
- **Rules:** `truncated` é `true` somente quando a fonte comprova truncamento; `false` somente quando o transporte/execução prova que não houve truncamento; caso contrário é `null` e `truncationKnown=false`; copiar para `runtime.output` os campos comprováveis já existentes `outputPath`, `totalLines` e `totalBytes` quando presentes e bem tipados; não copiar conteúdo de output.
- **Input → Output:** output de 10 chars ASCII → `chars=10`, `bytes=10`; transporte sem metadata → `truncated=null`, `truncationKnown=false`.

### RF-005: Propagação mínima de truncamento conhecido
- **Description:** `ToolExecutionOutcome` pode carregar `OutputTruncated`/`OriginalOutputChars` opcionais sem quebrar construtores existentes.
- **Rules:** builtins definem `true` quando o bound genérico trunca ou quando a própria tool já declarou `truncated:true`; definem `false` quando o bound genérico executou e não truncou; tools HTTP definem `true` com `OriginalOutputChars` quando o cap de 4000 chars corta o body e `false` caso contrário; erros locais antes de execução não são truncamento de output; MCP/python permanecem `unknown` nesta fatia.
- **Input → Output:** body HTTP de 5000 chars → texto final 4000 chars, `OutputTruncated=true`, `OriginalOutputChars=5000`.

### RF-006: Compatibilidade e rollback
- **Description:** o envelope não altera `output`, histórico persistido, extração de `tasks`, imagem/vídeo ou comportamento de aprovações.
- **Rules:** `agentRuntime.unifiedEnvelope` default `true` nas runs desacopladas; valor `false` global ou por usuário desliga apenas o envelope aditivo; endpoints OpenAI-compatíveis legados não precisam habilitá-lo porque não expõem esse payload estruturado; rollback não exige migration nem limpeza porque eventos antigos permanecem válidos.
- **Input → Output:** flag false → resultado estruturado permanece no formato legado.

### RF-007: Segurança e privacidade
- **Description:** o envelope carrega apenas contadores, identificadores, status e caminhos já expostos pelo metadata legado.
- **Rules:** nunca copiar output text, raw arguments, conteúdo de arquivo, comandos, secrets ou reasoning para `runtime`; eventos duráveis continuam passando pelo scrubbing existente; `outputPath` só é copiado quando já existia no resultado legado produzido pelo bound.
- **Input → Output:** output contendo secret → envelope contém tamanho, não conteúdo.

## 5. API Contract

Sem endpoint público novo e sem remoção de campos. Payload estruturado `result` de `tool_result` ganha forma aditiva:

```json
{
  "tasks": [],
  "truncated": true,
  "outputPath": "tool-output/tool_x.txt",
  "totalLines": 120,
  "totalBytes": 8192,
  "runtime": {
    "schemaVersion": 1,
    "invocationId": "call-1",
    "tool": "builtin:todo_write",
    "status": "success",
    "wallTimeMs": 3,
    "output": {
      "chars": 42,
      "bytes": 42,
      "truncated": true,
      "truncationKnown": true,
      "originalChars": 5000,
      "outputPath": "tool-output/tool_x.txt",
      "totalLines": 120,
      "totalBytes": 8192
    }
  }
}
```

`truncated=null` significa explicitamente desconhecido; consumidores não devem tratá-lo como false. Propriedades opcionais ausentes não devem ser inferidas. Eventos antigos sem `runtime` continuam válidos.

## 6. Acceptance Criteria

- [x] **Given** um resultado builtin objeto **when** publicado com envelope **then** preserva campos legados, adiciona `runtime` e a extração de `tasks` continua funcionando.
- [x] **Given** um resultado estruturado nulo **when** publicado com envelope **then** vira objeto contendo apenas o envelope/versionamento exigido.
- [x] **Given** um resultado primitivo/array **when** adaptado **then** o valor legado aparece em `value` e o envelope é objeto.
- [x] **Given** uma execução sequencial aprovada **when** medida **then** `wallTimeMs` não inclui espera anterior de gate/aprovação.
- [x] **Given** um body HTTP acima de 4000 chars **when** executado **then** o envelope registra truncamento conhecido e `originalChars` sem expor conteúdo.
- [x] **Given** MCP/python sem metadata de truncamento **when** executado **then** o envelope registra `truncated=null`/`truncationKnown=false`.
- [x] **Given** flag `agentRuntime.unifiedEnvelope=false` **when** a run executa **then** nenhum `runtime` é adicionado.
- [x] **Given** output contendo unicode **when** contabilizado **then** `chars` e `bytes` refletem chars .NET e bytes UTF-8 respectivamente.
- [x] **Given** output/arguments contendo secrets ou comandos **when** envelope inspecionado **then** não há conteúdo, argumentos nem comandos copiados.
- [x] **Given** documentação pt/en **when** inspecionada **then** descreve o envelope, o significado de truncamento desconhecido e a flag de rollback.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Resultado legado primitivo | string/número/array | preservado em `value` dentro do objeto |
| Resultado legado já tem metadata de truncamento | `truncated`, `outputPath`, `totalLines`, `totalBytes` | preservado e copiado para `runtime.output` quando bem tipado |
| Output unicode | acentos/emoji | `bytes` UTF-8 pode exceder `chars` |
| Gate denial | usuário/policy nega | `status=denied`, truncamento local `false` |
| Erro local antes de transporte | tool ausente/contexto ausente | `status=error`, truncamento `false` |
| Call id vazio | provider falho | propagado vazio; não inventar identidade |
| Flag desligada | config false | nenhum campo `runtime` adicionado |

## 7. Task Plan (agent execution)

- [x] **T1 — Red unit/integration tests:** criar testes do adaptador, contadores, compatibilidade de resultado, truncamento HTTP/builtin e evento durável com `runtime`; confirmar red antes da implementação.
- [x] **T2 — Adapter puro:** implementar `ToolResultRuntimeEnvelope` sem dependência de transporte.
- [x] **T3 — Propagação mínima:** estender `ToolExecutionOutcome` e propagar truncamento conhecido builtin/HTTP.
- [x] **T4 — Integração pipeline/executor:** corrigir cronômetro sequencial, aplicar envelope sob flag e passar configuração da run.
- [x] **T5 — Docs/validation:** documentar pt/en, rodar build Release `--no-incremental`, regressões focadas, guards, PR e CI verdes.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green; build Release limpo.
- Integração: mock provider/eventos duráveis em `AgentLoopAutoChainTests`.
- Unitário: adapter puro com objetos, nulos, primitivos, unicode e metadata legada.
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

- [x] RF-001…RF-007 implementados.
- [x] AC-01…AC-10 passando com cobertura NUnit.
- [x] Nenhum conteúdo de output, raw arguments, comando, arquivo ou secret copiado para `runtime`.
- [x] Nenhuma mudança de workflow/CI, sandbox/outposts/remote execution, eval pago ou issue automática.
- [x] `dotnet build OpenWebUI.slnx --configuration Release --no-incremental` limpo.
- [x] Regressões focadas verdes localmente; suíte completa verde em CI ou localmente quando prático.
- [x] PR mergeado somente com CI/review verdes; validação pós-merge da `main` verde.
- [x] SPEC arquivada em `docs/specs/` com seção `Delivered` precisa após validação pós-merge.

**Next action after DoD is complete:** archive this SPEC and continue with output-accounting migration for MCP/python/file/search paths.

## Delivered

Entregue no PR #1027 e validado na `main` `ef6a18c1` com 26 checks verdes no PR, Qodana limpo, cobertura aprovada e Devin Review sem achados. A validação local cobriu build Release `--no-incremental`, integração executor 32/32, regressões focadas 245/245, `ProviderServiceTests` 160/160, guards documentais/client e drift de env var. A suíte completa foi validada pelo gate de testes/cobertura em CI.

## Open Questions / Pending Ambiguity

- Nenhuma para esta fatia. `truncated=null` é contrato explícito; preencher MCP/python/file/search com verdade completa fica para a próxima fatia.

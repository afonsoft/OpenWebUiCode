# SPEC-20261223-tool-arguments-schema-validation

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `tool-arguments-schema-validation` |
| Type | `Feature` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1797990800-tool-schema-validation` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** operador rodando chats agentic com tools mutáveis
**I want** que arguments emitidos pelo modelo sejam validados contra o schema anunciado antes de permissões, aprovações ou execução
**So that** chamadas semanticamente inválidas não consumam prompts de aprovação, não alcancem efeitos colaterais e recebam feedback corretivo conciso que o modelo possa tentar novamente.

**Problem context:**
`docs/sdd/specs/spec-01-unified-tool-runtime.md` RF-005 exige validação de schema antes da avaliação de permissão. O runtime atual já tem reparo determinístico de JSON malformado, fail-closed para tool calls truncadas por output-limit e validação específica no protocolo deferred-tool reissue. Entretanto uma chamada direta com JSON sintaticamente válido mas semanticamente inválido ainda pode passar por policy/permissão/aprovação e chegar ao transporte, produzindo comportamento dependente de cada implementação.

Esta é uma fatia vertical apenas de RF-005. Ela não implementa envelope canônico completo, argumentos tipados, accounting de output nem migração para sandbox.

## 2. Scope

**In scope:**
- Validar arguments resolvidos em `ChatRunExecutor` antes de policy/permissão/aprovação/execução.
- Aplicar a validação a tools regulares resolvidas independentemente da família de transporte (`builtin`, MCP, HTTP ou python) quando houver schema utilizável.
- Validar builtins usando a mesma normalização bounded de objetos double-encoded usada na execução, sem reescrever os arguments crus downstream.
- Preservar o protocolo deferred: blind calls em tools ainda deferidas carregam schema/reemitem primeiro; tools já carregadas passam pela validação central.
- Rejeição estruturada, concisa e retryable, sem ecoar valores de arguments, comandos, conteúdo de arquivo, secrets ou JSON completo.
- Provar que chamada mutável schema-inválida não executa nem gera prompt de aprovação.
- Provar compatibilidade de chamada builtin válida double-encoded e de tool não-builtin com schema.
- Documentação operacional/arquitetural pt-BR/en-US quando o contrato já estiver documentado nesses arquivos.

**Out of scope:**
- Mudar interception/reparo de JSON truncado ou malformado já existente.
- Endurecer schemas, adicionar `additionalProperties` globalmente ou redesenhar schema generation.
- Envelope canônico de invocação, objetos tipados de arguments, redesign de output bounding/accounting ou refatoração dos transports.
- Validação de invocações server-side fora do gate de tool calls emitidas pelo modelo.
- Sandbox, outposts, remote execution, `.github/workflows/`, enforcement em CI, evals pagos ou criação automática de GitHub Issues.

## 3. Technical Context

**Where the change happens:**
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs` — fronteira central antes de policy/permissão/aprovação/execução.
- `src/OpenWebUI.Infrastructure/ChatTools/ToolSchemaValidator.cs` — validador JSON-schema subset já existente.
- `src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolRegistry.cs` — normalização bounded double-encoded já existente.
- `tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs` — integração executor/mock provider.
- `tests/OpenWebUI.Api.Tests/ToolSearchTests.cs` — compatibilidade deferred/schema validation.
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md` — contrato operacional do runtime.

**Files to read before implementing:**
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolSchemaValidator.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolArgRepair.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/DeferredToolReissue.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolRegistry.cs`
- `tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs`
- `docs/sdd/specs/spec-01-unified-tool-runtime.md`

**Files to create or modify:**
```text
.specs/SPEC-20261223-tool-arguments-schema-validation.md
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
tests/OpenWebUI.Api.Tests/AgentLoopAutoChainTests.cs
tests/OpenWebUI.Api.Tests/ToolSearchTests.cs (se necessário)
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001: Fronteira central antes de permissão
- **Description:** `ChatRunExecutor` deve validar os arguments da tool resolvida depois da confinamentação de segurança de runs de review e depois da exclusão/schema-load de blind calls deferred, mas antes de gates conversacionais, policy genérica, permissão, aprovação ou execução.
- **Rules:** usar `SpecJson` da `Tool` resolvida quando contiver `function.parameters` ou wrapper `parameters` utilizável; tools sem schema utilizável mantêm comportamento atual porque não há contrato local para enforcement; confinamentação de segurança existente continua fail-closed antes da validação; nenhum transporte pode bypassar a fronteira apenas por sua família de implementação.
- **Input → Output:** `call.ArgumentsJson` + `Tool` resolvida → continuação normal ou rejeição estruturada de validação.

### RF-002: Paridade double-encoded de builtins
- **Description:** a validação de builtins deve inspecionar o mesmo objeto normalizado bounded que a execução inspeciona quando o modelo emite arguments como string JSON double-encoded.
- **Rules:** normalização é somente para validação e não reescreve o raw downstream; tools não-builtin são validadas pelo JSON bruto porque seus transports não implementam unwrapping builtin; arguments vazios/whitespace seguem a convenção de zero-argument object (`{}`) apenas para validação.
- **Input → Output:** string JSON contendo objeto válido para builtin → validação passa e execução existente continua.

### RF-003: Rejeição estruturada, concisa e retryable
- **Description:** chamadas schema-inválidas terminam como tool result, nunca como exceção de processo, crash de run ou espera de aprovação.
- **Rules:** metadata estruturada inclui pelo menos `validationError: true`, `retryable: true` e `reason: "tool_arguments_invalid"`; o texto visível ao modelo diz que a tool não foi executada, resume o mismatch e instrui correção/reemissão; não ecoar valores de arguments, comandos, conteúdo, secrets ou JSON completo; repetições continuam sujeitas às proteções existentes de loop/budget.
- **Input → Output:** tipo errado/campo required ausente/enum inválido → tool result de erro retryable com metadata estruturada.

### RF-004: Sem efeito colateral nem consumo de aprovação
- **Description:** uma chamada mutável schema-inválida não pode executar, mutar workspace, fazer side effect de processo/rede nem consumir prompt de aprovação.
- **Rules:** validação ocorre antes de approval persistence, approval memory, policy/risk evaluation que presume arguments executáveis e dispatch de transporte; denials de policy/permissão existentes continuam fail-closed; chamada válida sob o mesmo preset mantém comportamento de aprovação existente.
- **Input → Output:** `shell_exec` com `background` string sob `approve-mutations` → sem arquivo criado, sem `approval_asked`, run continua com feedback corretivo.

### RF-005: Compatibilidade deferred-tool
- **Description:** schema-load/reissue continua sendo o primeiro tratamento de blind calls em tools ainda deferidas.
- **Rules:** blind call deferred-only continua recebendo observação de schema carregado ou erro específico deferred; chamada direta/reemitida para tool já carregada é validada centralmente; metadata/reason do erro blind deferred existente não muda.
- **Input → Output:** primeira blind call válida → `deferred_tool_schema_loaded`; reemissão inválida após load → `tool_arguments_invalid` central.

### RF-006: Malformed JSON como backstop sem vazamento
- **Description:** stream interception, deterministic repair e deferred malformed handling continuam sendo os primeiros caminhos; a fronteira central é apenas backstop fail-closed para JSON ainda malformado que chegue ao gate.
- **Rules:** não introduzir canal detalhado de parser error com posição/fragmento de input; JSON não parseável que escape do reparo/interception é rejeitado com o mesmo outcome genérico estruturado; output truncado pelo provider continua fail-closed por `output_truncated_tool_call`.
- **Input → Output:** JSON malformado residual → rejeição genérica sem parser details nem fragmentos de input.

## 5. API Contract

Sem endpoint público novo e sem mudança de shape externo. O payload estruturado opcional de `tool_result` pode incluir metadata aditiva:

```json
{
  "validationError": true,
  "retryable": true,
  "reason": "tool_arguments_invalid"
}
```

O texto da tool result é corretivo e não contém raw arguments. Campos desconhecidos permanecem regidos exatamente pelo schema anunciado: schemas sem `additionalProperties: false` continuam tolerando extensão; schemas strict que declarem essa restrição rejeitam pelo validador existente.

## 6. Acceptance Criteria

- [x] **Given** `shell_exec` com `background` string sob `approve-mutations` **when** a run executa **then** termina com tool result estruturado de validação, não cria o arquivo alvo e não emite prompt de aprovação.
- [x] **Given** uma chamada builtin válida **when** sob a mesma configuração de permissão **then** mantém comportamento existente de aprovação/execução.
- [x] **Given** arguments builtin válidos double-encoded como string JSON **when** validados **then** passam e executam como antes.
- [x] **Given** tool não-builtin com schema **when** arguments violam o schema **then** a chamada é rejeitada antes do dispatch de transporte.
- [x] **Given** blind call deferred-only **when** ainda não carregada **then** recebe primeiro a observação de schema-load; reemissão inválida após load recebe validação central.
- [x] **Given** testes existentes de malformed/truncated JSON **when** executados **then** permanecem verdes sem mudar o comportamento de interception esperado.
- [x] **Given** output/metadata de validação **when** inspecionados **then** não contêm raw command strings, file contents, secrets ou JSON completo de arguments.
- [x] **Given** documentação pt/en **when** inspecionada **then** informa que arguments de tools emitidos pelo modelo são validados antes de permissões/aprovações/execução.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Tool sem schema utilizável | `SpecJson` vazio/malformado/sem parameters | comportamento atual preservado |
| JSON root não-objeto | array/string/número | rejeição de validação quando schema exige object |
| Arguments vazios | `""`/whitespace | validados como `{}` para compatibilidade zero-arg |
| Double-encoded builtin | string contendo objeto JSON | normalização validation-only |
| Hook/interceptor rewrite | rewrite aplicável antes do gate | validação usa effective args sem mudar precedência de rewrite |
| PR review scoped call | arguments fora do escopo | confinamentação fail-closed antes da validação |

## 7. Task Plan (agent execution)

- [x] **T1 — Red integration tests:** adicionar testes para shell mutável schema-inválido, builtin double-encoded válido, não-builtin com schema e compatibilidade deferred; confirmar red na fronteira ausente.
- [x] **T2 — Central gate:** implementar validação em `ChatRunExecutor` na ordem documentada, com normalização validation-only e metadata estruturada.
- [x] **T3 — Regression/docs:** rodar regressão executor/deferred/truncation/tool-loop e atualizar documentação pt/en se aplicável.
- [x] **T4 — Validation/PR:** build Release `--no-incremental`, regressão focada, guards, PR e CI verdes.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green; build Release limpo.
- Integração: mock provider em `AgentLoopAutoChainTests` com eventos duráveis e workspace real de teste.
- Docs: `check-docs-parity.py` verde.
- Sem migration, UI, env var ou workflow change.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não introduzir sandbox/outposts/remote execution.
- Conteúdo do modelo/arguments permanece untrusted; validação não executa nem concede capacidade adicional.
- Não persistir/logar secrets nem raw arguments em eventos duráveis.
- Não usar suppressions/NOSONAR/pragma/ExcludeFromCodeCoverage.
- Documentação operacional em pt-BR e en-US.

## 9. Definition of Done

- [x] RF-001…RF-006 implementados.
- [x] AC-01…AC-08 passando com cobertura NUnit.
- [x] Nenhum secret, payload bruto de arguments, comando, conteúdo de arquivo ou JSON completo exposto por output/metadata.
- [x] Nenhuma mudança de workflow/CI, sandbox/outposts/remote execution, eval pago ou issue automática.
- [x] `dotnet build OpenWebUI.slnx --configuration Release --no-incremental` limpo.
- [x] Regressões focadas verdes localmente; suíte completa verde em CI ou localmente quando prático.
- [x] PR mergeado somente com CI/review verdes; validação pós-merge da `main` verde.
- [x] SPEC arquivada em `docs/specs/` com seção `Delivered` precisa após validação pós-merge.

**Next action after DoD is complete:** archive this SPEC and continue with the next architectural/residual slice.

## Delivered

Entregue no PR #1025 e validado na `main` `50209b41` com 26 checks verdes, Qodana limpo, cobertura aprovada e Devin Review sem achados. A validação local cobriu build Release `--no-incremental`, regressão focada/ampliada de 278 testes, guards documentais/client e drift de env var.

## Open Questions / Pending Ambiguity

- Nenhuma. A strictness é exatamente a do schema anunciado; esta fatia não reescreve schemas nem inventa tolerância adicional.

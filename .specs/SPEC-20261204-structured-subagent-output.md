# SPEC-20261204-structured-subagent-output

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `structured-subagent-output` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/Devin-20261204-structured-subagent-output` |
| Ticket | `[sem Issue — usuário aprovou implementação direta em sequência]` |
| Status | `Approved` |

## 1. User Story

**As a** usuário do agente de codificação
**I want** que subagentes possam devolver JSON estruturado validado por schema
**So that** fan-outs de código produzam findings, arquivos, testes, riscos e recomendações consumíveis por máquina em vez de texto truncado.

**Problem context:**
`delegate_task` e `run_result` retornam principalmente texto livre limitado a 6k chars. oh-my-pi permite `outputSchema` por task e leitura estruturada do resultado, o que torna orquestração multiagente muito mais confiável.

## 2. Scope

**In scope:**
- Novo parâmetro opcional `output_schema` em `builtin:delegate_task` (aceitar alias `outputSchema` por compatibilidade com a referência).
- Validação do schema no dispatch, antes de criar a run filha.
- Instrução automática no prompt do filho para responder somente JSON compatível.
- Transporte interno do schema no snapshot da run (`ChatCompletionRequest`) sem enviá-lo como parâmetro arbitrário ao provider.
- Extração tolerante do JSON final (resposta pura, fenced block `json` ou tag `<structured_output>`), validação de um subset útil de JSON Schema e persistência em `ChatRun.MetaJson` sem migration.
- Exposição do resultado estruturado/erro de validação em `delegate_task wait=true` e `builtin:run_result`.
- Testes NUnit do parser/validator, do round-trip interno do request e da exposição nos resultados.

**Out of scope:**
- Retry automático do filho quando o JSON é inválido.
- Suporte completo a JSON Schema Draft 2020-12 (formatos, refs remotas, composition avançada).
- Mudança de status terminal da run por falha de validação na v1.
- UI dedicada para visualizar `structuredOutput`.
- Agentes externos `ext:*`.

## 3. Technical Context

**Where the change happens:** contratos de completion, execução/finalização de runs e builtin tools de delegação/resultado, com validação em `OpenWebUI.Infrastructure` e persistência em metadados da run.

**Files to read before implementing:**
- `CLAUDE.md`, `.claude/rules/global-rules.md`
- `src/OpenWebUI.Application/Contracts/ModelContracts.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/RunResultBuiltinTool.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Domain/Entities.cs`

**Files to create or modify:**
```text
src/OpenWebUI.Application/Contracts/ModelContracts.cs
src/OpenWebUI.Infrastructure/Services/StructuredOutputService.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/RunResultBuiltinTool.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
tests/OpenWebUI.Api.Tests/StructuredSubagentOutputTests.cs
```

## 4. Requirements

### RF-001: Parâmetro de schema no delegate
- **Description:** `delegate_task` deve aceitar `output_schema`/`outputSchema` como objeto JSON Schema válido e limitado.
- **Rules:** schema ausente preserva comportamento atual; schema inválido, não-objeto ou acima de 8 KiB falha antes de criar chat/run filha; `ext:*`, `persistent` e `resume_chat_id` rejeitam o parâmetro com erro claro na v1.
- **Input → Output:** schema JSON Schema → run filha criada com contrato estruturado.

### RF-002: Prompt e transporte interno
- **Description:** o prompt do filho deve instruir resposta final somente em JSON compatível; o schema deve viajar no snapshot interno da run sem virar `Params` nem payload arbitrário do provider.
- **Rules:** instrução não substitui o prompt original; request serializado/desserializado preserva o schema; nenhum provider recebe `outputSchema` implicitamente.

### RF-003: Extração e validação estruturada
- **Description:** ao finalizar uma run com schema, o executor deve extrair o JSON final e validar subset útil: `type`, `properties`, `required`, `items`, `enum`, `additionalProperties`, `minItems`/`maxItems`, `minLength`/`maxLength`, `minimum`/`maximum`.
- **Rules:** keywords fora do subset não invalidam o schema; validação nunca lança exception na finalização; resultado ou erro é persistido em `MetaJson.structuredOutput` / `MetaJson.structuredOutputError`.

### RF-004: Exposição ao pai
- **Description:** `delegate_task wait=true` e `run_result` devem incluir o JSON validado no payload estruturado e um resumo textual claro.
- **Rules:** JSON válido não é truncado pelo cap textual de 6k dentro do payload estruturado; conteúdo textual permanece compatível; validação inválida/ausente aparece como erro explícito sem alterar o status terminal da run na v1.

### RF-005: Testes
- **Description:** adicionar testes unitários/integrados cobrindo schema inválido, extração pura/fenced/tag, validação de required/type/additionalProperties/items, preservação no request e exposição nos resultados.

## 6. Acceptance Criteria

- [ ] **Given** `delegate_task` recebe schema malformado **when** a tool executa **then** retorna erro antes de criar run filha
- [ ] **Given** um schema válido **when** a run filha termina com JSON puro compatível **then** `MetaJson.structuredOutput` contém o objeto validado
- [ ] **Given** a resposta final usa fenced block `json` **when** a run termina **then** o JSON é extraído e validado
- [ ] **Given** falta propriedade required **when** a run termina **then** `structuredOutputError` descreve a falha e o status da run permanece `completed`
- [ ] **Given** `run_result` lê uma run com saída válida **when** o pai colhe o resultado **then** o payload contém `structuredOutput` além do texto legado
- [ ] **Given** nenhum schema é passado **when** a run termina **then** comportamento e payloads permanecem compatíveis com a versão anterior

## 7. Task Plan

- [ ] **T1 — Discovery:** confirmar contratos e caminho de finalização das runs.
- [ ] **T2 — Implementation:** implementar schema no delegate/request, parser/validator, persistência em meta e exposição nos resultados.
- [ ] **T3 — Tests:** adicionar testes NUnit cobrindo critérios e edge cases.
- [ ] **T4 — Validation:** `dotnet build OpenWebUI.slnx` e testes focados/regressões verdes.
- [ ] **T5 — PR:** abrir PR dedicado e atualizar a SPEC conforme entrega.

**Validation:** unit/integration tests; quality gate sem reduzir cobertura.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; PR dedicado por SPEC.
- Não alterar workflows do GitHub nem commitar secrets.
- Schema e saída estruturada não devem vazar secrets em logs; previews textuais seguem caps existentes.
- Sem expandir escopo; mudanças relevantes exigem atualizar a SPEC primeiro.

## 9. Definition of Done

- [ ] Requisitos implementados.
- [ ] Critérios cobertos por testes.
- [ ] Edge cases tratados.
- [ ] Build/testes locais verdes.
- [ ] Guardrails respeitados.
- [ ] Sem PII/tokens em logs.

## Open Questions / Pending Ambiguity

- Nenhuma. Direção aprovada pelo usuário em 2026-12-04.

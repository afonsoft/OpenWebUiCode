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
| Status | `In implementation` |

## 1. User Story

**As a** usuário do agente de codificação
**I want** resultados de subagentes em JSON validado por schema
**So that** fan-outs paralelos produzam achados, arquivos, testes e recomendações consumíveis deterministicamente pelo agente pai.

**Problem context:**
`delegate_task` e `run_result` retornam principalmente texto livre truncado. oh-my-pi expõe `outputSchema`/`schemaMode` por subagente e valida o resultado antes de devolvê-lo. Sem isso, fan-out de código depende de parsing informal e perde confiabilidade.

## 2. Scope

**In scope:**
- Novo parâmetro opcional `output_schema` em `delegate_task`.
- Novo parâmetro opcional `schema_mode` (`permissive` default, `strict`).
- Instrução explícita ao subagente para responder somente JSON conforme o schema.
- Extração/validação local do JSON final do subagente.
- Retry corretivo interno quando o output inicial não valida.
- Resultado estruturado no `BuiltinToolResult.Result` e na colheita via `run_result`.
- Comportamento compatível com `wait=true`, `wait=false`, fresh/fork e persistent/resumed child quando aplicável.

**Out of scope:**
- `yield` tool interna obrigatória para todos os subagentes.
- Structured output nativo provider-specific (`response_format`) como requisito universal.
- Batch task syntax do oh-my-pi.
- Output schemas declarados em agent definitions/personas.
- Mudanças no protocolo SSE do cliente além do payload estruturado já existente de tools.

## 3. Technical Context

**Where the change happens:** `delegate_task`, `run_result` e infraestrutura de validação JSON em `OpenWebUI.Infrastructure`, com NUnit coverage em `tests/OpenWebUI.Api.Tests`.

**Files to read before implementing:**
- `CLAUDE.md`, `.claude/rules/global-rules.md`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/RunResultBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/IBuiltinChatTool.cs`
- `src/OpenWebUI.Infrastructure/Services/ChatRunExecutor.cs`
- `oh-my-pi/docs/tools/task.md` apenas como referência conceitual

**Files to create or modify:**
```text
src/OpenWebUI.Infrastructure/ChatTools/Tools/DelegateTaskBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/RunResultBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/StructuredOutput*.cs (novo helper se necessário)
tests/OpenWebUI.Api.Tests/
```

## 4. Requirements

### RF-001: Schema por delegação
- **Description:** `delegate_task` aceita `output_schema` como JSON Schema object serializável e `schema_mode` opcional.
- **Input → Output:** schema válido → delegação segue com contrato; schema malformado/inespecificável → erro antes de criar run filha.
- **Rules:** `schema_mode` aceita somente `permissive` e `strict`; default `permissive`; parâmetros são ignorados apenas quando ausentes, nunca silenciosamente quando inválidos.

### RF-002: Prompt contratual
- **Description:** quando `output_schema` existe, o prompt da run filha instrui resposta final somente JSON, sem Markdown/fences/prosa, conforme o schema.
- **Rules:** não remover instruções de segurança/contexto; o contrato é anexado de forma explícita e auditável.

### RF-003: Extração e validação
- **Description:** a resposta final é parseada como JSON e validada contra o schema.
- **Rules:** v1 suporta o subconjunto JSON Schema usado pelo harness: `type`, `properties`, `required`, `items`, `enum`, `additionalProperties`, `nullable` e composições `anyOf`/`oneOf`; schema fora do subconjunto é rejeitado antes da delegação com erro claro.
- **Rules:** o JSON validado é devolvido em `Result.structured_output`; o texto ao modelo inclui o JSON canônico ou erro objetivo.

### RF-004: Retry corretivo
- **Description:** output inválido dispara uma tentativa corretiva interna na mesma chat filha quando possível.
- **Input → Output:** falha de parse/validação → prompt corretivo curto com erro → nova resposta.
- **Rules:** máximo 1 retry; em `strict`, segunda falha marca resultado como erro sem aceitar payload inválido; em `permissive`, segunda falha devolve texto original com `structured_output=null`, `validation_status="invalid"` e warning explícito.

### RF-005: Async/run_result
- **Description:** delegações `wait=false` preservam o contrato e `run_result` valida/devolve o mesmo formato ao colher a run.
- **Rules:** metadata da delegação precisa ser recuperável sem migration nova; se o run record não puder guardar schema/mode, o payload estruturado final precisa ser persistido de forma compatível em campos existentes.
- **Rules:** `run_result` nunca inventa payload ausente; ausência vira `structured_output=null` com status explicável.

### RF-006: Compatibilidade
- **Description:** delegações sem `output_schema` mantêm exatamente o formato atual.
- **Rules:** caps existentes continuam; nenhum comportamento de worktree/merge/team/persistent é removido.

## 6. Acceptance Criteria

- [ ] **Given** um schema simples de objeto **when** a child responde JSON válido **then** o pai recebe `structured_output` validado e `validation_status="valid"`
- [ ] **Given** uma resposta com Markdown/prosa **when** strict mode é usado **then** o harness executa retry corretivo e falha objetivamente se continuar inválida
- [ ] **Given** uma resposta inválida em permissive mode **when** retry também falha **then** o pai recebe warning estruturado sem confundir texto inválido com JSON válido
- [ ] **Given** `wait=false` **when** `run_result` colhe uma child concluída **then** o contrato estruturado é aplicado da mesma forma
- [ ] **Given** um schema fora do subconjunto suportado **when** `delegate_task` é chamado **then** nenhum chat/run filho é criado e o erro explica a limitação
- [ ] **Given** delegação sem schema **when** executada **then** texto e payload seguem compatíveis com o comportamento anterior

## 7. Task Plan

- [ ] **T1 — Discovery:** confirmar ciclo de `ChatRun`/result persistence e pontos de retry em child chats.
- [ ] **T2 — Validation helper:** implementar parser/validator do subconjunto JSON Schema com testes unitários.
- [ ] **T3 — delegate_task:** adicionar parâmetros, prompt contratual, validação e retry sync.
- [ ] **T4 — async:** persistir/recuperar contrato e integrar `run_result`.
- [ ] **T5 — Regression:** cobrir compatibilidade sem schema, fork/persistent e erros de schema.
- [ ] **T6 — Validation:** `dotnet build OpenWebUI.slnx` e testes NUnit focados/regressão verdes.
- [ ] **T7 — PR:** abrir PR dedicado e atualizar a SPEC conforme entrega.

**Validation:** unit/integration tests; quality gate sem reduzir cobertura.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; PR dedicado por SPEC.
- Não alterar workflows do GitHub nem commitar secrets.
- Evitar dependency nova se o subconjunto puder ser validado com código pequeno e auditável.
- Não executar código arbitrário do schema ou do output do subagente.
- Sem expandir escopo; mudanças relevantes exigem atualizar a SPEC primeiro.

## 9. Definition of Done

- [ ] Requisitos implementados.
- [ ] Critérios cobertos por testes.
- [ ] Edge cases tratados.
- [ ] Build/testes locais verdes.
- [ ] Guardrails respeitados.
- [ ] Sem PII/tokens em logs.

## Open Questions / Pending Ambiguity

- Persistência do contrato async: escolher o mecanismo compatível existente durante T1 sem migration nova.

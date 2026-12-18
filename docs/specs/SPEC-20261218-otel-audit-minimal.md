# SPEC-20261218-otel-audit-minimal

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `otel-audit-minimal` |
| Type | `Feature` + `API` + `Infra` |
| Stack | .NET 10 / ASP.NET Core Minimal APIs / OpenTelemetry |
| Repository | `/home/ubuntu/repos/OpenWebUiCode` |
| Branch | `devin/1797569964-otel-audit-minimal` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sessão |
| Status | Done |

## 1. User Story

**As a** operador/admin do OpenWebUiCode
**I want** exportar telemetria OpenTelemetry e auditoria estrutural de runs sem conteúdo sensível
**So that** eu consiga responder se runs estão falhando/lentas, onde o tempo é gasto e quais decisões de segurança aconteceram, usando ferramentas externas de observabilidade.

**Problem context:** a plataforma já persiste eventos de run e tem um `TelemetryObserver` baseado em log, mas não exporta traces/métricas vendor-neutral nem oferece um endpoint de auditoria consolidada por run. A análise Claude/Devin recomendou OTel/audit mínimo como último item da Wave 0 antes de aumentar autonomia. Perguntas operacionais-alvo: (1) qual é a taxa/duração de runs por outcome? (2) quais tools contribuem para latência/falha sem vazar conteúdo? (3) quais decisões de segurança ocorreram? (4) é possível exportar a trilha estrutural de uma run específica?

## 2. Scope

**In scope:**
- Instrumentação OpenTelemetry opcional e backward-compatible, desligada por default.
- Traces automáticos ASP.NET Core/HttpClient e spans estruturais de run/tool call.
- Métricas RED de runs/tools com labels de cardinalidade controlada.
- Contadores de eventos de segurança já existentes (`hook.decision`, decisões de permissão e prompt-injection) sem payload/content.
- Endpoint owner/admin de exportação de auditoria estrutural por run a partir dos eventos duráveis já persistidos.
- Documentação EN/PT de configuração, limites de privacidade e exemplos de variáveis.

**Out of scope:**
- Logs OTel, exemplars, baggage, tail-sampling, alertas/dashboards ou backend específico (Jaeger/Tempo/Prometheus).
- Instrumentação EF Core/SQLite, tracing do browser/WASM, tracing de filas externas ou MCP distribuído.
- Métricas com user id, run id, tool name bruto, URL bruta ou mensagens de erro como labels.
- UI de observabilidade, retenção nova, migrations EF ou mudanças em workflows CI.
- Alterar payloads de eventos de run existentes.

## 3. Technical Context

- `src/OpenWebUI.Api/Program.cs` — composição de serviços e configuração.
- `src/OpenWebUI.Infrastructure/Runs/TelemetryObserver.cs` — observer existente por run.
- `src/OpenWebUI.Infrastructure/Runs/AgentRunEventBus.cs` — fan-out de eventos, observers isolados e scoped.
- `src/OpenWebUI.Application/Interfaces/IAgentRunObserver.cs` — contrato de eventos internos.
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs` — ownership de runs e endpoints de eventos.
- `src/OpenWebUI.Infrastructure/Data/AppDbContext.cs` + `ChatRunEvent` — eventos duráveis já persistidos.
- `.env.exemplo`, `docs/en/AGENT-FEATURES.md`, `docs/pt/RECURSOS-AGENTE.md`.

**Files to create or modify:**
```text
.specs/SPEC-20261218-otel-audit-minimal.md
src/OpenWebUI.Api/OpenWebUI.Api.csproj
src/OpenWebUI.Api/Program.cs
src/OpenWebUI.Api/Telemetry/SanitizingHttpActivityProcessor.cs
src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs
src/OpenWebUI.Application/Contracts/ChatRunContracts.cs
src/OpenWebUI.Infrastructure/Runs/AgentTelemetry.cs
src/OpenWebUI.Infrastructure/Runs/OpenTelemetryRunObserver.cs
tests/OpenWebUI.Api.Tests/OpenTelemetryRunObserverTests.cs
tests/OpenWebUI.Api.Tests/OpenTelemetryConfigurationTests.cs
tests/OpenWebUI.Api.Tests/RunAuditEndpointsTests.cs
tests/OpenWebUI.Api.Tests/ChatRunEndpointsTests.cs (ou fixture existente equivalente)
.env.exemplo
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

## 4. Requirements

### RF-001: Configuração OTel opcional

- **Description:** a exportação OTel é opt-in e não altera comportamento quando desligada.
- **Rules:** `OpenTelemetry:Enabled`/`OpenTelemetry__Enabled` ou `OTEL_ENABLED=true` habilita; service name vem de `OpenTelemetry:ServiceName` ou `OTEL_SERVICE_NAME`, default `openwebui-dotnet`; endpoint OTLP/gRPC vem de `OpenTelemetry:Endpoint` ou `OTEL_EXPORTER_OTLP_ENDPOINT`, default `http://localhost:4317`; configuração inválida de URL falha o startup de forma explícita, não silenciosa.
- **Input → Output:** app sem variáveis → nenhum exporter registrado; app com enabled+endpoint válido → traces/metrics OTLP ativos.

### RF-002: Traces estruturais de run/tool

- **Description:** spans vendor-neutral representam lifecycle da run e latência de tool calls.
- **Rules:** usar `ActivitySource` próprio; span raiz `agent.run` abre em `run.started` e fecha no terminal (`completed/failed/stopped`); spans `agent.tool` correlacionam `tool_call`→`tool_result` por call id; atributos limitados a ids técnicos, outcome, type e classe da tool; nunca incluir prompt, tool arguments, output, secrets, tokens ou mensagem de erro completa.
- **Input → Output:** eventos sintéticos de run/tool no observer → spans filhos com duração e outcome esperados.

### RF-003: Métricas RED com cardinalidade controlada

- **Description:** métricas agregáveis cobrem volume, erro e duração de runs/tools.
- **Rules:** métricas mínimas `openwebui.agent.runs`, `openwebui.agent.run.duration`, `openwebui.agent.tool.calls`, `openwebui.agent.tool.duration`; labels apenas de conjuntos controlados (`outcome`, `tool_class`, `security_event`, `decision`); tool names customizados/MCP nunca viram label — são agrupados em `builtin`, `mcp`, `custom` ou `unknown`.
- **Input → Output:** run terminal falha → incremento com `outcome=failed`; tool custom → label `tool_class=custom`, nunca o nome bruto.

### RF-004: Eventos de segurança mensuráveis

- **Description:** decisões de segurança já auditadas em eventos de run viram contadores agregáveis.
- **Rules:** observar tipos existentes de hook/permission/prompt-injection sem criar novo payload; contar somente tipos conhecidos/normalizados; outcome/decision de conjunto pequeno; ausência de payload ou payload inválido não quebra observer nem a run.
- **Input → Output:** `hook.decision` com outcome `untrusted` → incremento `security_event=hook`, `decision=untrusted`.

### RF-005: Endpoint de exportação de auditoria por run

- **Description:** `GET /api/v1/chats/{id}/runs/{runId}/audit` devolve a trilha durável estrutural da run.
- **Rules:** acesso para dono da run ou admin; 404 para run inexistente/não autorizada; resposta inclui metadata da run e eventos em ordem de `seq` com `seq/type/createdAt/payload`; payload JSON é preservado como objeto quando parseável, sem segredos além do mascaramento já existente; nenhum conteúdo novo é capturado para esta exportação.
- **Input → Output:** run com dois eventos persistidos → JSON com dois itens ordenados e metadata de status.

### RF-006: Documentação operacional

- **Description:** operadores devem conseguir habilitar e entender limites da telemetria.
- **Rules:** `.env.exemplo` documenta as variáveis; docs EN/PT explicam opt-in, OTLP/gRPC, ausência de logs OTel na v1, cardinalidade controlada e que payloads exportados são os já existentes/mascarados; não documentar secrets reais.

**Business rules / invariants:**
- OTel desligado por default e sem custo de exportação quando desligado.
- Telemetria nunca pode quebrar run/request; observer segue best-effort do bus.
- Nenhum secret/conteúdo de prompt/tool output vai para atributos, métricas ou novos logs.
- Labels de métricas são bounded; ids de alta cardinalidade só podem existir em traces quando necessários à correlação.
- Nada de migrations: a exportação usa `ChatRunEvents` já persistidos.

## 5. API Contract

**GET `/api/v1/chats/{id}/runs/{runId}/audit`** — autenticado; dono ou admin.

```json
{
  "run": {
    "id": "run-id",
    "chatId": "chat-id",
    "userId": "user-id",
    "status": "completed",
    "createdAt": 1766000000,
    "updatedAt": 1766000100,
    "error": null
  },
  "events": [
    {
      "seq": 1,
      "type": "step_started",
      "createdAt": 1766000001,
      "payload": { "step": 1 }
    }
  ]
}
```

Erros esperados: 401 sem autenticação; 404 quando a run não existe ou não é visível ao sujeito.

## 6. Acceptance Criteria

- [ ] **Given** app sem config OTel, **when** inicia, **then** não registra exporter nem altera endpoints.
- [ ] **Given** endpoint OTel inválido, **when** a composição é validada, **then** o startup falha com erro claro de configuração.
- [ ] **Given** eventos `run.started`/`tool_call`/`tool_result`/`run.completed`, **when** o observer processa, **then** cria spans/metrics com outcome e sem conteúdo sensível.
- [ ] **Given** tool MCP/custom com nome arbitrário, **when** métrica é gravada, **then** a label permanece na classe controlada e nunca no nome bruto.
- [ ] **Given** evento de segurança conhecido, **when** processado, **then** contador correspondente é incrementado; payload inválido é ignorado sem exceção.
- [ ] **Given** uma run com eventos persistidos, **when** o dono exporta auditoria, **then** recebe metadata e eventos ordenados por seq.
- [ ] **Given** outro usuário não-admin, **when** exporta a mesma run, **then** recebe 404.
- [ ] **Given** admin, **when** exporta run de terceiro, **then** recebe a auditoria.
- [ ] **Given** docs/env, **when** inspecionados, **then** variáveis e limitações estão documentadas em EN/PT.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Payload vazio | `PayloadJson=""` | observer ignora enrichment sem falhar |
| Payload JSON inválido | `"{broken"` | observer usa outcome default/ignora sem falhar |
| Tool result sem call | callId ausente/desconhecido | não cria span órfão nem falha |
| OTel enabled sem endpoint | somente enabled | usa localhost:4317 documentado |
| Run sem eventos | audit export | `events: []` com metadata |

## 7. Task Plan (agent execution)

- [x] **T1 — Red observer/config:** testes de configuração, spans, métricas e cardinalidade falhando.
- [x] **T2 — Green observer/config:** `AgentTelemetry`, observer e composição OTel.
- [x] **T3 — Red audit endpoint:** testes de owner/admin/outro usuário, ordenação e payload.
- [x] **T4 — Green audit endpoint:** contrato + endpoint.
- [x] **T5 — Docs/env:** variáveis e documentação EN/PT.
- [x] **T6 — Validação/PR:** build, testes focados, guards, CI/review.

**7.1 Validation strategy**

| Type / Stack | Required evidence |
|---|---|
| **.NET** | Unit tests do observer com `ActivityListener`/`MeterListener`; integration tests do endpoint; build Release limpo. |
| **Security/privacy** | Testes explicitamente verificam ausência de tool name bruto/conteúdo sensível em atributos/labels; scan de diff sem secrets. |
| **Docs/config** | `./scripts/check-env-drift.sh` e documentação EN/PT. |

## 8. Organization Guardrails

- Nunca commit direto em `main`; usar a branch do metadata.
- Não modificar `.github/workflows/`.
- Não commitar secrets reais nem endpoints internos sensíveis; exemplos usam localhost.
- Não usar suppressions nem reduzir gates.
- Dependências novas devem ser oficiais OpenTelemetry e versões estáveis.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Acceptance criteria cobertos por testes passando.
- [x] Edge cases tratados.
- [x] Build/testes focados verdes e guards limpos.
- [x] Documentação EN/PT atualizada.
- [x] Nenhum secret/conteúdo sensível em telemetria, API, logs, testes ou docs.
- [x] PR aberto e CI/review acompanhados.

## Open Questions / Pending Ambiguity

- OTLP/HTTP/protobuf, Prometheus endpoint e logs OTel ficam para evolução posterior conforme a infraestrutura real dos operadores.

## Delivered

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/911 (merged)
- CI pós-merge na `main` verificado verde.

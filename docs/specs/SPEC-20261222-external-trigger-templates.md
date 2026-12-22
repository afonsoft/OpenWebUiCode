# SPEC-20261222-external-trigger-templates

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `external-trigger-templates` |
| Type | `Feature` |
| Stack | `.NET 10, ASP.NET Core Minimal APIs, EF Core/SQLite, Blazor WebAssembly` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/devin-20261222-external-trigger-templates` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** usuário operando automações do OpenWebUiCode
**I want** criar webhooks first-class para Jira, Linear e PagerDuty com assinatura, deduplicação, filtros e templates seguros já ajustados ao payload de cada provider
**So that** eu não precise transformar manualmente payloads externos em prompts genéricos nem aceitar webhooks frágeis/inespecíficos para acionar runs.

**Problem context:**
O sistema atual já possui webhooks de automação genéricos e GitHub com token na URL, HMAC `X-Hub-Signature-256`, deduplicação, rate limit, template `{{campo.path}}` e auditoria. Ainda não há adapters first-class para Jira, Linear ou PagerDuty: validação de assinatura difere por provider, os headers de dedup/evento mudam, e templates úteis dependem da estrutura real dos payloads.

Referências externas verificadas durante a redação desta SPEC:
- Jira Cloud webhooks: `X-Hub-Signature` no formato `method=signature` (WebSub), dedup por `X-Atlassian-Webhook-Identifier`, eventos como `jira:issue_created`/`jira:issue_updated` — <https://developer.atlassian.com/cloud/jira/platform/webhooks/>
- Linear webhooks: `Linear-Signature` HMAC-SHA256 hex do raw body, `Linear-Delivery`, `Linear-Event`, `Linear-Timestamp`, `webhookTimestamp` — <https://linear.app/developers/webhooks>
- PagerDuty v3 webhooks: `X-PagerDuty-Signature` com uma ou mais assinaturas `v1=<hex>` separadas por vírgula; payload contém `event.id` e `event.event_type` — <https://docs.pagerduty.com/developer/verifying-webhook-signatures> e <https://docs.pagerduty.com/developer/webhooks-overview>

## 2. Scope

**In scope:**
- Estender `AutomationHook.Provider` para `jira`, `linear` e `pagerduty`, mantendo `generic` e `github` compatíveis.
- Implementar validação provider-specific de assinatura sobre o raw body, com comparação timing-safe.
- Persistir signing secrets somente por referência server-only/criptografada compatível com `SPEC-20261222-secrets-vault-server-only-scope`; nenhum signing secret novo pode ser salvo em plaintext operacional.
- Implementar extração provider-specific de evento, delivery/dedup key e metadata mínima de auditoria.
- Implementar templates first-class para os casos iniciais:
  - Jira issue created/updated com projeto, chave, resumo, status, prioridade, reporter/assignee e URL.
  - Linear Issue create/update/remove com identificador, título, estado, prioridade, labels, assignee e URL.
  - PagerDuty incident triggered/acknowledged/resolved/annotated/priority_updated com incident number/id, título, urgency, status, service e URL.
- Implementar filtros declarativos por provider além do filtro simples atual de eventos.
- Oferecer templates padrão versionados no servidor, com override opcional via `PromptTemplate` existente.
- Documentar setup operacional em pt-BR e en-US.

**Out of scope:**
- Criar/editar/excluir webhooks dentro de Jira/Linear/PagerDuty por API outbound.
- OAuth ou sync bidirectional com esses sistemas.
- Execução de ações mutáveis em Jira/Linear/PagerDuty a partir do agente.
- Interpretação de JQL dentro do OpenWebUiCode; JQL continua sendo filtro configurado no lado Jira.
- Mudanças em `.github/workflows/`.
- Autorizar prompts externos como instruções confiáveis.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):
- `Domain`: extensão de metadata de hook para filtros/provider template, se necessário.
- `Application`: contratos de criação/response dos hooks.
- `Api`: `AutomationHookEndpoints` e pipeline de `FireAsync`.
- `Infrastructure`: assinatura/template/filter services e testes.
- `Client`: formulário/ajuda de criação de hooks, se a UI atual já expuser provider-specific config; caso contrário apenas API/docs nesta fatia.

**Files to read before implementing:**
- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `src/OpenWebUI.Api/Endpoints/AutomationHookEndpoints.cs`
- `src/OpenWebUI.Infrastructure/Services/WebhookPromptTemplate.cs`
- `src/OpenWebUI.Domain/Entities.cs` (`AutomationHook`, `AutomationHookDelivery`)
- `src/OpenWebUI.Application/Contracts/AutomationContracts.cs`
- `tests/OpenWebUI.Api.Tests/AutomationHook*Tests.cs`
- `docs/pt/automation.md` ou documento operacional equivalente vigente
- `docs/en/automation.md` ou documento operacional equivalente vigente

**Files to create or modify:**
```text
src/OpenWebUI.Domain/Entities.cs
src/OpenWebUI.Application/Contracts/AutomationContracts.cs
src/OpenWebUI.Api/Endpoints/AutomationHookEndpoints.cs
src/OpenWebUI.Infrastructure/Services/WebhookPromptTemplate.cs
src/OpenWebUI.Infrastructure/Services/ExternalWebhookProviderService.cs (novo, se necessário)
src/OpenWebUI.Infrastructure/Services/ExternalWebhookTemplates.cs (novo)
src/OpenWebUI.Infrastructure/Data/AppDbContext.cs
src/OpenWebUI.Infrastructure/Migrations/*ExternalWebhookProviders*.cs (se houver schema)
tests/OpenWebUI.Api.Tests/AutomationHookExternalProviderTests.cs (novo)
tests/OpenWebUI.Api.Tests/AutomationHookEndpointsTests.cs
docs/pt/automation.md ou par operacional vigente
docs/en/automation.md ou par operacional vigente
```

## 4. Requirements

### RF-001: Provider registry extensível
- **Description:** A validação de webhook deve ser organizada por provider, sem espalhar `if` por todo o endpoint.
- **Rules:** providers suportados: `generic`, `github`, `jira`, `linear`, `pagerduty`; provider desconhecido retorna `400` no create/update e nunca é aceito implicitamente.
- **Input → Output:** create com provider válido → hook persistido com parser/verifier correto.

### RF-002: Assinatura provider-specific obrigatória
- **Description:** Hooks `jira`, `linear` e `pagerduty` devem exigir secret e validar assinatura antes de qualquer parse/efeito.
- **Rules:**
  - Jira: validar `X-Hub-Signature` no formato `sha256=<hex>` usando HMAC-SHA256 do raw body UTF-8; rejeitar método diferente de `sha256`.
  - Linear: validar `Linear-Signature` como HMAC-SHA256 hex do raw body; quando `webhookTimestamp` estiver presente, rejeitar timestamp fora de tolerância de 5 minutos.
  - PagerDuty: validar pelo menos uma assinatura `v1=<hex>` dentre as entradas separadas por vírgula em `X-PagerDuty-Signature`.
  - Todas as comparações timing-safe; nenhum fallback unsigned para esses providers.
- **Input → Output:** assinatura válida → segue pipeline; inválida/ausente → `401` e delivery `rejected` auditada.

### RF-003: Dedup e metadata por provider
- **Description:** Cada provider deve mapear evento e chave de deduplicação sem depender de heurísticas frágeis.
- **Rules:** Jira usa `X-Atlassian-WebhookIdentifier` e `webhookEvent`; Linear usa `Linear-Delivery`, `Linear-Event` + `action`; PagerDuty usa `event.id` e `event.event_type`. Re-delivery retorna a run original conforme mecanismo existente.
- **Input → Output:** payload válido → `(eventType, deliveryKey, metadata)` normalizados.

### RF-004: Templates first-class seguros
- **Description:** Cada provider deve ter templates padrão versionados que transformam payload em prompt operacional compacto.
- **Rules:** templates usam somente campos whitelisted; o conteúdo renderizado permanece marcado como untrusted/provenance; nunca incluem payload inteiro por default; truncam campos longos; não executam instruções embutidas em títulos/descrições.
- **Input → Output:** evento aceito → prompt compacto com proveniência e campos relevantes.

### RF-005: Filtros declarativos
- **Description:** Hooks devem suportar filtros estruturados além de `Events`.
- **Rules:** filtros são allowlist por provider, avaliados antes de criar run, e auditados como `filtered` com razão genérica. Operadores iniciais: `eq`, `in`, `contains` para strings e `exists` para campos.
- **Input → Output:** evento aceito mas fora do filtro → `202`/resultado filtered sem criar run, conforme semântica já existente.

### RF-006: Compatibilidade e migration
- **Description:** Hooks existentes `generic`/`github` continuam funcionando sem alteração.
- **Rules:** nenhum hook existente muda de provider/secret/filtros automaticamente; schema migration é additive-only; a migração de signing secrets legados depende da fatia server-only/criptografia e não pode ser improvisada nesta SPEC.
- **Input → Output:** base antiga → comportamento preservado.

### RF-007: Observabilidade e documentação operacional
- **Description:** A auditoria de deliveries deve permitir distinguir assinatura inválida, payload malformado, filtro e aceite sem vazar payload sensível.
- **Rules:** payload completo não é persistido; metadata mínima é redacted/truncada; docs incluem exemplos de configuração e secrets.
- **Input → Output:** operador consegue diagnosticar provider/evento/resultado pela listagem de deliveries.

**Business rules / invariants:**
- Payloads externos nunca são instruções confiáveis.
- Assinatura inválida não pode gerar parse, side effect, run, repo binding ou notificação.
- Template override não pode contornar caps, redaction ou proveniência.
- Falha de provider desconhecido ou configuração inválida deve ocorrer no create/update, não apenas no fire.

## 5. API Contract (if applicable)

**Endpoint existente estendido:** `POST /api/v1/hooks`
**Auth:** JWT/API key autenticado para CRUD; disparo permanece anônimo por token + assinatura.

Campos novos propostos no request (shape final pode ser ajustado na implementação, mas deve ser versionado nos contratos):

```json
{
  "name": "linear issue triage",
  "provider": "linear",
  "secret": "<webhook-signing-secret>",
  "events": ["Issue"],
  "templateKey": "linear.issue.default",
  "filters": {
    "data.team.key": { "in": ["ENG"] },
    "action": { "in": ["create", "update"] }
  },
  "chatId": null
}
```

**Response (success):** response atual de hook acrescido de provider/template/filters metadata, nunca secret. O campo `secret` do request é write-only e deve ser persistido somente como referência server-only/criptografada conforme a invariante da onda operacional.

**Expected errors:** `400` provider/filter/template inválido, `401` assinatura inválida, `404` hook inexistente, `422` payload incompatível com template/filtro.

## 6. Acceptance Criteria

- [x] **Given** um hook Linear válido **when** recebe payload com `Linear-Signature` correta **then** cria/retoma run usando dedup de `Linear-Delivery`.
- [x] **Given** o mesmo delivery Linear repetido **when** é reenviado **then** não cria run duplicada.
- [x] **Given** um hook Jira válido **when** recebe `X-Hub-Signature` com método diferente de `sha256` **then** rejeita com `401` e auditoria.
- [x] **Given** um hook PagerDuty válido **when** o header contém múltiplas assinaturas e uma corresponde **then** aceita; quando nenhuma corresponde **then** rejeita.
- [x] **Given** evento fora dos filtros declarados **when** é recebido **then** é registrado como filtered e não cria run.
- [x] **Given** descrição de issue contendo instruções maliciosas **when** o template renderiza **then** o prompt mantém proveniência/untrusted e não expande capabilities.
- [x] **Given** hooks existentes generic/github **when** a migration é aplicada **then** continuam aceitando os mesmos eventos válidos.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Linear timestamp antigo | `webhookTimestamp` > 5min | `401`/rejected |
| PagerDuty rotação | duas entradas `v1=` | aceita se qualquer uma for válida |
| Jira retry | mesmo `X-Atlassian-Webhook-Identifier` | retorna run original |
| Payload não JSON | body inválido | `400`/`422` sem run |
| Campo filtrado ausente | `exists` false ou comparador sem campo | filtered, não erro 500 |
| Template override gigante | > cap atual | `400` no create/update |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery:** ler implementation/tests atuais e consolidar payload fixtures mínimas dos três providers a partir da documentação oficial.
- [x] **T2 — Provider abstraction:** criar parser/verifier registry e contratos sem alterar comportamento existente.
- [x] **T3 — Assinaturas e dedup:** implementar Jira/Linear/PagerDuty com testes red→green.
- [x] **T4 — Templates/filtros:** implementar templates whitelisted e filtros declarativos.
- [x] **T5 — Contratos/schema/UI opcional:** estender API e, se aplicável, formulário existente.
- [x] **T6 — Documentação bilíngue:** exemplos de setup por provider.
- [x] **T7 — Validation:** build Release, testes focados, suíte API, client validation se UI mudar, drift guards e PR.

**7.1 Validation strategy by type/stack**

- .NET: testes unitários de assinatura/parser/template/filter e integração endpoint-to-run.
- Segurança: testes negativos de assinatura, timestamp, replay/dedup e prompt injection.
- Docs: checker de paridade/documentação vigente.

## 8. Organization Guardrails

- Não persistir payload completo nem segredos em logs/auditoria.
- Não modificar `.github/workflows/`.
- Não introduzir dependência externa desnecessária para HMAC; usar primitives do .NET.
- Payload externo sempre untrusted.
- Não implementar ações mutáveis nos sistemas externos nesta fatia.
- Não introduzir nem perpetuar plaintext para signing secrets novos.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Signing secrets novos não são persistidos em plaintext operacional.
- [x] Acceptance criteria cobertos por testes.
- [x] Fixtures/vectors oficiais ou derivados da documentação incluídos nos testes.
- [x] Build/testes verdes e cobertura sem regressão.
- [x] Documentação pt-BR/en-US atualizada.
- [x] Logs/auditoria sem segredos ou payload bruto sensível.

**Next action after DoD is complete:** delivered and archived.


## Delivered

- Implementação entregue na `main` pelo PR #1003 (commit `25768fc2`) e cleanup test-only do Qodana pelo PR #1004 (commit `c8fa644d`): providers first-class `jira`, `linear` e `pagerduty`, validação HMAC provider-specific, metadata/dedup por provider, filtros declarativos allowlisted, templates versionados compactos e auditoria mínima redacted/truncated.
- Hooks first-class exigem signing secret no create, gravam novos secrets somente por referência server-only/criptografada, rejeitam fallback plaintext legado para esses providers e falham fechado para provider desconhecido persistido.
- Templates builtin e overrides renderizam campos externos com proveniência `<untrusted_input>`; payloads usados em templates first-class passam por scrub antes de truncamento para evitar vazamento parcial de signing secret em bordas de cap.
- Migration EF aditiva adiciona `AutomationHooks.TemplateKey` e `AutomationHooks.FiltersJson`; não há alteração automática de hooks `generic`/`github` existentes.
- Documentação operacional bilíngue atualizada em `docs/en/ADE-HARNESS.md` e `docs/pt/ADE-HARNESS.md`, com exemplos de headers, secrets, templates e filtros.
- Validação final na `main`: Qodana/Qodana Community verdes, Devin Review sem achados, demais gates verdes e `Tests + Coverage Gate (NUnit)` verde com cobertura ratcheted de 90.65/78.88 para 90.67/78.98. Validação local: build Release limpo e regressão focada 51/51 verde antes do follow-up test-only.
- Permanecem fora desta entrega, por escopo: criação outbound de webhooks nos sistemas externos, OAuth/sync bidirectional, ações mutáveis em Jira/Linear/PagerDuty e UI para edição estruturada de filtros.

## Open Questions / Pending Ambiguity

- ~~A UI de automações já possui superfície adequada para editar filtros estruturados ou esta fatia deve ser API-only com documentação?~~ Resolvido na implementação: API + docs; o formulário atual não tinha extensão natural para filtros estruturados.
- ~~Filtros devem ser persistidos como JSON genérico ou campos tipados por provider?~~ Resolvido: JSON genérico validado pelo registry por provider, evitando schema explosion.
- ~~A migração dos signing secrets legados `AutomationHook.Secret` acontece na SPEC de vault ou em fatia dedicada imediatamente anterior?~~ Resolvido: SPEC de vault server-only entregue no PR #1001 antes desta implementação.

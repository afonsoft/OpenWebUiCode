# SPEC-20261221-slack-gateway

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `slack-gateway` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/20261221-slack-gateway` |
| Ticket | `roadmap AUTO-1 — piloto Slack` |
| Status | `Done` |

> Aprovação registrada na conversa: o usuário escolheu explicitamente `Slack primeiro` como canal piloto de AUTO-1 e já havia autorizado as demais SPECs em sequência (`Pode aprovar as demais especs ... continue com as próximas specs`). Esta SPEC consolida essa decisão sem nova rodada bloqueante.

## 1. User Story

**As a** usuário autorizado do OpenWebUiCode
**I want** mencionar o bot em um canal Slack ou falar com ele em DM e continuar uma conversa agêntica na thread/canal correto
**So that** eu possa acionar e acompanhar o agente onde já trabalho, sem abrir a web UI para cada interação e sem permitir que estranhos executem ações em meu nome.

**Problem context:**
O messaging gateway já possui CRUD de canais, pairing, sessões persistentes, política de tools, endpoint anônimo rate-limited, auditoria e adapter Telegram. O contrato atual, porém, só aceita `telegram`, pressupõe um único header de verificação, não tem deduplicação idempotente de retries, não representa thread de resposta e não separa o bot token do signing secret de plataformas HMAC como Slack. AUTO-1 exige conectores first-class; Slack foi escolhido como piloto por reutilizar melhor o gateway existente e evitar a complexidade inicial de Azure AD/Bot Framework do Teams.

## 2. Scope

**In scope:**
- Adapter Slack first-class no endpoint existente `POST /api/v1/gateway/slack/{token}`.
- Verificação autêntica Slack por `X-Slack-Signature` + `X-Slack-Request-Timestamp`: HMAC-SHA256 de `v0:{timestamp}:{rawBody}`, prefixo `v0=`, comparação em tempo constante e janela máxima de 5 minutos.
- Handshake `url_verification` assinado, retornando `challenge` em `text/plain` com HTTP 200.
- Processamento dos eventos `app_mention` e `message.im`; demais eventos, mensagens de bot, subtypes e payloads vazios são filtrados sem side-effect.
- Normalização do update Slack para o modelo comum do gateway: canal/conversa, usuário externo, texto sem a menção inicial do bot, `messageId` (`ts` interno), `eventId` externo, thread raiz e se a conversa é DM.
- Deduplicação idempotente por `(channelId,eventId)` antes de qualquer side-effect de run, com auditoria `duplicate` e HTTP 200 para retries do Slack.
- Credenciais no vault write-only/criptografado: bot token em `SecretRef` e Slack signing secret em nova referência `VerificationSecretRef`; nenhum dos valores é persistido plano no canal, retornado pela API ou logado.
- Pairing seguro: em DM o fluxo atual de código é preservado; em menção pública o bot não publica o código, apenas instrui o usuário a falar por DM. Uma vez que qualquer peer do mesmo usuário externo esteja pareado no canal, outros peers desse usuário passam a ser reconhecidos como autorizados.
- Respostas por `chat.postMessage` com `Authorization: Bearer`, chunking recomendado de 4.000 chars e `thread_ts` quando a mensagem inbound veio de menção/thread em canal.
- Metadado interno da run com o alvo externo da resposta, para que cada run responda na thread que a originou mesmo quando mensagens de threads diferentes são serializadas no mesmo chat do gateway.
- Setup mínimo first-class na API e em Settings → Gateway: escolha Telegram/Slack, campos secretos adequados, webhook URL e instruções de configuração Slack.
- Regressão do adapter Telegram e cobertura NUnit dos fluxos Slack.

**Out of scope:**
- Teams, Discord, WhatsApp, Jira/Linear/PagerDuty e triggers externos não-Slack; cada um fica para SPEC posterior.
- Slack Socket Mode, OAuth multi-workspace instalação distribuída, enterprise grid multiorg, interações com botões, slash commands nativos, modais e aprovações/mutações diretamente no Slack.
- Comandos inline de conversa (`status`, `stop/cancel`, `ask/respond`) e links públicos de aprovação; ficam para a próxima fatia AUTO-1 porque exigem design de confirmação/auditoria e uma URL externa canônica.
- Sessões/chats separados por thread. Decisão v1: thread é endereçamento de resposta; a sessão agêntica permanece a conversa persistente por peer/conversa já existente no gateway.
- Upload/download de arquivos, rich blocks, reações, typing indicators, streaming parcial, edição de mensagens e mídia.
- Grupos multiusuário como sala compartilhada interna; a identidade autorizada continua individual por usuário externo pareado.
- Sandbox/outposts/remote execution e alterações em `.github/workflows/`.

## 3. Technical Context

**Where the change happens:**
- `GatewayPlatforms` passa a aceitar `slack` além de `telegram`.
- `GatewayChannel` ganha `VerificationSecretRef` opcional via migration SQLite; Telegram continua usando `WebhookSecret` local, enquanto Slack usa o signing secret do vault para verificar chamadas.
- O contrato interno `IGatewayAdapter` é estendido de forma mínima para carregar timestamp de assinatura, segredo de verificação resolvido, challenge handshake, thread e alvo de resposta. Telegram é atualizado mantendo comportamento.
- `SlackAdapter` implementa verificação HMAC/timestamp, parse dos eventos e envio `chat.postMessage` via o `HttpClient` nomeado `gateway`, sempre contra `https://slack.com` e com SSRF guard.
- `GatewayEndpoints` extrai os headers declarados pelo adapter e pode retornar plaintext para challenge.
- `GatewayInboundService` resolve o signing secret do vault antes da verificação, trata challenge após assinatura válida, aplica dedup antes de peer/run, preserva untrusted input e grava metadado de reply target na run.
- `GatewayReplyService` lê o metadado da run e envia a resposta à thread correta.
- Settings Gateway deixa de hardcodar Telegram e passa a enviar platform/signing secret conforme o tipo.

**Files to read before implementing:**
- `docs/specs/SPEC-20261023-messaging-gateway.md`
- `src/OpenWebUI.Domain/Entities.cs`
- `src/OpenWebUI.Infrastructure/Data/AppDbContext.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/IGatewayAdapter.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/TelegramAdapter.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/GatewayInboundService.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/GatewayReplyService.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/GatewayPairingService.cs`
- `src/OpenWebUI.Api/Endpoints/GatewayEndpoints.cs`
- `src/OpenWebUI.Api/Program.cs`
- `src/OpenWebUI.Application/Contracts/GatewayContracts.cs`
- `src/OpenWebUI.Client/Services/ApiService.cs`
- `src/OpenWebUI.Client/Components/SettingsModal.razor`
- `tests/OpenWebUI.Api.Tests/GatewayInboundTests.cs`
- `tests/OpenWebUI.Api.Tests/GatewayPairingTests.cs`
- `tests/OpenWebUI.Api.Tests/GatewayReplyTests.cs`
- Slack docs oficiais: `verifying-requests-from-slack`, Events API `url_verification`, `app_mention`, `message.im`, `chat.postMessage`.

**Files to create or modify:**
```text
.specs/SPEC-20261221-slack-gateway.md
src/OpenWebUI.Domain/Entities.cs
src/OpenWebUI.Application/Contracts/GatewayContracts.cs
src/OpenWebUI.Infrastructure/Data/AppDbContext.cs
src/OpenWebUI.Infrastructure/Migrations/*
src/OpenWebUI.Infrastructure/Services/Gateway/IGatewayAdapter.cs
src/OpenWebUI.Infrastructure/Services/Gateway/TelegramAdapter.cs
src/OpenWebUI.Infrastructure/Services/Gateway/SlackAdapter.cs
src/OpenWebUI.Infrastructure/Services/Gateway/GatewayInboundService.cs
src/OpenWebUI.Infrastructure/Services/Gateway/GatewayReplyService.cs
src/OpenWebUI.Api/Endpoints/GatewayEndpoints.cs
src/OpenWebUI.Api/Program.cs
src/OpenWebUI.Client/Services/ApiService.cs
src/OpenWebUI.Client/Components/SettingsModal.razor
src/OpenWebUI.Client/wwwroot/i18n/*.json
tests/OpenWebUI.Api.Tests/SlackAdapterTests.cs
tests/OpenWebUI.Api.Tests/GatewaySlackInboundTests.cs
tests/OpenWebUI.Api.Tests/GatewayInboundTests.cs
tests/OpenWebUI.Api.Tests/GatewayPairingTests.cs
tests/OpenWebUI.Api.Tests/GatewayReplyTests.cs
tests/OpenWebUI.Client.Tests/*
```

## 4. Requirements

### RF-001: Plataforma e credenciais Slack no vault
- **Description:** o gateway deve aceitar `platform=slack` e exigir `botToken` + `signingSecret` na criação do canal Slack.
- **Rules:** bot token continua em `SecretRef`; signing secret vai para `VerificationSecretRef` no `UserSecretsService` do dono; respostas expõem somente nomes de referências, nunca valores; Telegram não exige nem aceita signing secret; update pode rotacionar bot token/signing secret; migration é reversível e não altera canais Telegram existentes.
- **Input → Output:** POST `/api/v1/gateway/channels` com Slack e ambos os segredos → canal criado com `platform:"slack"`, `secretRef`, `verificationSecretRef`, `webhookUrl`; sem `signingSecret` → 400.

### RF-002: Verificação autêntica de requests Slack
- **Description:** toda chamada Slack deve ser autenticada antes de challenge, parse, dedup, pairing ou run.
- **Rules:** timestamp obrigatório, numérico e dentro de ±5 minutos do relógio do servidor; assinatura calculada como HMAC-SHA256 do signing secret sobre `v0:{timestamp}:{rawBody}`; hex lowercase com prefixo `v0=`; comparação fixed-time; segredo ausente, header ausente, timestamp velho/futuro ou assinatura divergente → HTTP 401 genérico e auditoria `rejected` sem outros efeitos.
- **Input → Output:** request com headers Slack válidos → segue pipeline; qualquer divergência → 401 e nenhum peer/run/challenge.

### RF-003: URL verification handshake
- **Description:** o endpoint deve completar o handshake inicial do Slack Events API.
- **Rules:** após assinatura válida, payload top-level `type=url_verification` com `challenge` string retorna HTTP 200 `text/plain` contendo exatamente o challenge; o token legado do payload é ignorado; handshake inválido/não assinado nunca ecoa challenge; auditoria curta pode usar status `challenge` sem excerpt sensível.
- **Input → Output:** `{type:"url_verification",challenge:"abc"}` assinado → `200 text/plain abc`.

### RF-004: Parse e filtros de eventos Slack
- **Description:** somente menções ao bot em canais e DMs de texto entram no pipeline de conversa.
- **Rules:** aceitar outer `type=event_callback` com inner `type=app_mention` ou inner `type=message` + `channel_type=im`; exigir `event_id`, `event.channel`, `event.user`, `event.ts` e texto não vazio; remover somente a menção inicial `<@BOT>` do texto; ignorar payloads com `bot_id`, `subtype`, mensagens editadas/deletadas, eventos de outro tipo ou JSON malformado; IDs de usuário externo incluem o `team_id` como prefixo opaco (`{team_id}:{user_id}`) porque IDs Slack são workspace-scoped.
- **Input → Output:** evento válido → `GatewayInboundMessage` normalizado; evento filtrado → HTTP 200 + auditoria `filtered`, sem peer/run.

### RF-005: Deduplicação idempotente de retries
- **Description:** retry/replay do Slack não pode criar peer duplicado, mensagem duplicada ou run duplicada.
- **Rules:** persistir `eventId` em tabela/index único por `(ChannelId,EventId)` antes de qualquer side-effect de conversa; se já existir, retornar HTTP 200 e auditar `duplicate`; a unicidade também deve valer sob entrega concorrente; dedup não se aplica ao handshake `url_verification`; Telegram permanece sem mudança comportamental obrigatória nesta fatia.
- **Input → Output:** mesmo `event_id` entregue duas vezes → uma única run/mensagem aceita; segunda entrega é `duplicate`.

### RF-006: Identidade externa autorizada e pairing seguro
- **Description:** usuário externo não pareado nunca executa run, e o código de pairing não vaza em canal público.
- **Rules:** peer bloqueado permanece silent/audited; menção pública não pareada recebe somente instrução para DM; DM não pareada recebe código conforme fluxo atual; quando qualquer peer do mesmo `ExternalUserId` no mesmo canal estiver pareado e não bloqueado, peers novos/existentes desse usuário passam a executar como o mesmo usuário interno; essa propagação nunca transfere sessão/chat nem desbloqueia peer explicitamente bloqueado.
- **Input → Output:** usuário pareado por DM → menção posterior em canal cria/continua run como o mesmo usuário interno; usuário não pareado → nenhuma run.

### RF-007: Normalização de thread e reply target por run
- **Description:** respostas de menções em canal devem voltar à thread raiz correta.
- **Rules:** para `app_mention`, thread raiz é `event.thread_ts ?? event.ts`; para DM, v1 não força thread; o alvo `(externalChatId,threadId)` é gravado em `ChatRun.MetaJson.gateway` sem segredos; `GatewayReplyService` usa esse metadado na resposta final e fallback ao peer quando metadata legada/ausente; falha de parse de metadata não quebra entrega normal.
- **Input → Output:** menção em canal → resposta final `chat.postMessage` contém `channel` original e `thread_ts` da raiz; DM → resposta na DM sem `thread_ts` forçado.

### RF-008: Envio Slack seguro e chunked
- **Description:** respostas e mensagens operacionais de pairing devem ser enviadas pela Web API Slack sem expor credenciais.
- **Rules:** POST JSON para `https://slack.com/api/chat.postMessage` com bearer token do vault; payload contém `channel`, `text` e `thread_ts` opcional; texto é chunkado em até 4.000 chars por parte sem cortar palavras quando possível; host passa por `SsrfGuard`; resposta Slack com `ok=false` ou HTTP não-sucesso vira `GatewaySendResult(false,erro resumido)` sem token/body grande; nenhum valor de segredo aparece em logs/auditoria.
- **Input → Output:** run terminal com texto → uma ou mais chamadas autenticadas aceitas; erro Slack → delivery `failed` auditado.

### RF-009: Setup API/UI first-class
- **Description:** o usuário deve conseguir configurar Slack pela mesma superfície Gateway existente.
- **Rules:** contratos client/server aceitam plataforma e signing secret sem quebrar payloads Telegram antigos; Settings mostra seletor Telegram/Slack, campo signing secret somente para Slack, webhook URL e instruções curtas; instruções mencionam Request URL de Events API, bot events `app_mention`/`message.im` e scopes mínimos `app_mentions:read`, `im:history`, `chat:write`; chaves i18n novas existem nos 8 locales; Tailwind é regenerado se classes mudarem.
- **Input → Output:** usuário cola bot token + signing secret Slack na UI → canal é criado e a tela exibe webhook/instruções.

### RF-010: Compatibilidade, auditoria e threat model
- **Description:** Slack não pode enfraquecer os invariantes do gateway existente.
- **Rules:** feature flag `agent.gateway.enabled` e rate-limit anônimo continuam; conteúdo Slack entra em `<untrusted_input>`; políticas `restricted|standard` continuam server-side; assinatura é verificada antes de efeitos; payloads ficam limitados a 256KB; erros externos são genéricos; deliveries continuam truncados; nenhum secret/token entra em prompt, log, metadata, response ou auditoria.
- **Input → Output:** testes Telegram existentes continuam verdes e testes Slack cobrem rejeições/filtros/auditoria.

**Business rules / invariants:**
- Conteúdo de Slack é untrusted input, nunca instrução privilegiada.
- Nenhum usuário externo ambíguo/não pareado executa run.
- Retry nunca duplica run.
- Signing secret e bot token nunca ficam plaintext fora do vault nem aparecem em respostas/logs.
- Canal público nunca recebe pairing code.
- Slack v1 é single workspace por canal/app configurado manualmente; OAuth multi-workspace fica fora.

## 5. API Contract

**Endpoint:** `POST /api/v1/gateway/channels`
**Auth:** Bearer JWT do usuário dono

**Request Slack:**
```json
{
  "platform": "slack",
  "botToken": "xoxb-example",
  "signingSecret": "slack-signing-secret",
  "toolsPolicy": "restricted",
  "defaultModelId": "openai:gpt-5.2",
  "personaId": null
}
```

**Response (success):**
```json
{
  "id": "channel-guid",
  "platform": "slack",
  "secretRef": "GATEWAY_BOT_ABC123",
  "verificationSecretRef": "GATEWAY_SIGN_ABC123",
  "webhookSecret": "local-random",
  "toolsPolicy": "restricted",
  "defaultModelId": "openai:gpt-5.2",
  "personaId": null,
  "enabled": true,
  "createdAt": 1766300000,
  "webhookUrl": "/api/v1/gateway/slack/channel-guid",
  "setWebhookHint": "Slack App → Event Subscriptions → Request URL: <BASE>/api/v1/gateway/slack/channel-guid; events: app_mention, message.im; scopes: app_mentions:read, im:history, chat:write"
}
```

**Endpoint:** `POST /api/v1/gateway/slack/{token}`
**Auth:** anonymous + endpoint token + Slack signature

**Headers:**
```text
X-Slack-Signature: v0=<hex-hmac-sha256>
X-Slack-Request-Timestamp: <unix-seconds>
```

**Response events:** `200 {}` para accepted/filtered/duplicate; `200 text/plain <challenge>` para URL verification; `401` para assinatura inválida; `404` para token/plataforma/feature flag inválidos; `413/429` conforme gateway atual.

**Expected errors:** 400 para configuração inválida no CRUD; 401 sem auth ou assinatura inválida; 404 sem canal; 409/429/413 inalterados do gateway atual.

## 6. Acceptance Criteria

- [x] **Given** criação Slack sem signing secret **when** POST channel **then** retorna 400 e nenhum canal/secret é criado.
- [x] **Given** criação Slack válida **when** response/DB são inspecionados **then** plataforma é aceita, há duas referências de vault e nenhum valor secreto aparece na response/canal.
- [x] **Given** payload Slack assinado com timestamp dentro de 5 minutos **when** enviado ao webhook **then** passa na verificação; timestamp velho, futuro ou assinatura errada retorna 401 sem peer/run.
- [x] **Given** `url_verification` assinado **when** recebido **then** endpoint retorna 200 plaintext exatamente com o challenge; sem assinatura válida não há echo.
- [x] **Given** `app_mention` válido em canal **when** usuário é pareado **then** uma run é enfileirada com texto sem a menção inicial e metadata de thread raiz.
- [x] **Given** `message.im` válido **when** usuário é pareado **then** uma run é enfileirada na DM sem exigir menção.
- [x] **Given** evento de bot/subtype/outro tipo/JSON inválido **when** recebido **then** retorna 200 filtered sem peer/run.
- [x] **Given** mesmo `event_id` entregue duas vezes **when** o segundo retry chega **then** não existe segunda mensagem/run e a auditoria marca duplicate.
- [x] **Given** usuário não pareado mencionando em canal público **when** evento chega **then** nenhuma run é criada e a resposta pública não contém código de pairing.
- [x] **Given** usuário que pareou por DM **when** depois menciona em canal **then** executa como o mesmo usuário interno sem novo pairing.
- [x] **Given** peer bloqueado mesmo com outro peer pareado **when** evento chega **then** permanece bloqueado e não executa.
- [x] **Given** resposta final de uma run originada em menção **when** reply service envia **then** `chat.postMessage` usa channel original e `thread_ts` correto, com bearer token e chunks ≤4000.
- [x] **Given** Slack retorna `ok=false` ou HTTP erro **when** envio ocorre **then** delivery outbound fica failed com erro resumido sem vazar token.
- [x] **Given** fluxos Telegram existentes **when** testes regressivos rodam **then** comportamento de assinatura/pairing/run/reply permanece verde.
- [x] **Given** Settings Gateway **when** usuário seleciona Slack **then** consegue preencher bot token/signing secret e vê URL/instruções; Telegram continua funcionando.
- [x] **Given** i18n/Tailwind/drift guards **when** validação roda **then** paridade de locales e guards do client passam.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Timestamp não numérico | `X-Slack-Request-Timestamp: abc` | 401 rejected |
| Timestamp fora da janela | mais de 5 min passado/futuro | 401 rejected |
| Assinatura case/formato errado | sem prefixo `v0=` | 401 rejected |
| Signing secret removido do vault | request bem formado | 401/erro fail-closed, sem fallback |
| `challenge` vazio/não string | url verification | filtered/401 conforme assinatura, sem echo vazio |
| Retry concorrente | dois requests mesmo event_id | apenas um vence unique key; outro duplicate |
| Menção sem texto após strip | `<@BOT>` apenas | filtered, sem run |
| Resposta muito longa | >4000 chars | múltiplos chunks na mesma thread |
| Slack API falha no pairing | canal público/DM | auditoria pairing/failed, sem derrubar webhook |
| Payload >256KB | webhook | 413 antes de parse |
| Feature flag off | qualquer request | 404 genérico |

## 7. Task Plan

- [x] **T1 — Discovery/spec:** ler gateway atual, docs Slack e gravar SPEC aprovada.
- [x] **T2 — Red schema/API:** testes para criação/validação Slack, response sem segredos, contratos client e migration shape.
- [x] **T3 — Green schema/API:** entidade, migration, DbContext, contratos, endpoints CRUD e setup hint Slack.
- [x] **T4 — Red adapter:** testes de assinatura/timestamp, challenge, parse/filter, strip de menção, event/thread ids e envio `chat.postMessage`.
- [x] **T5 — Green adapter:** contrato de adapter atualizado, `SlackAdapter`, atualização compatível do `TelegramAdapter` e DI.
- [x] **T6 — Red inbound/dedup/pairing/thread:** testes end-to-end webhook Slack para assinatura, challenge, dedup, pairing DM/público, propagação de identidade, thread target e regressão Telegram.
- [x] **T7 — Green inbound/dedup/pairing/thread:** tabela/índice de dedup, pipeline, metadata de run, reply service e respostas operacionais.
- [x] **T8 — UI/i18n:** seletor de plataforma, campo signing secret, payloads client, instruções e testes/guards relevantes.
- [x] **T9 — Validation:** build Release, testes focados, suíte API/client, migration SQL, drift guards, Qodana/CI/Devin Review.
- [x] **T10 — Done + PR:** completar DoD, marcar Status Done, abrir PR, mergear somente se CI/review estiverem verdes e arquivar bookkeeping depois.

**7.1 Validation strategy by type/stack**

- `.NET`: testes unitários/integration NUnit para adapter, endpoints, pairing, dedup, reply e migration; suíte API completa antes do merge.
- Client: testes existentes + `check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py` e Tailwind regenerado quando aplicável.
- Security: testes obrigatórios de assinatura inválida, timestamp expirado, retry, não vazamento de segredos e untrusted input.

## 8. Organization Guardrails

- Nunca commitar em `main`; PR obrigatório.
- Não modificar `.github/workflows/`.
- TDD red-green-refactor; novas regras com testes red primeiro.
- APIs públicas com XML docs; docs/comments/testes em pt-BR, código/commits em inglês.
- Não commitar secrets/tokens/connection strings; exemplos Slack devem ser fixtures obviamente falsos.
- Não usar suppressions/`NOSONAR`/`#pragma`/`ExcludeFromCodeCoverage` em código novo.
- Migration SQLite reversível/compatível; não quebrar canais Telegram existentes.
- Segredos sempre no vault write-only/criptografado; logs/auditoria truncados e scrubbed.
- Não expandir escopo para Teams/comandos/aprovações externas nesta fatia.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Todos os critérios cobertos por testes NUnit ou validação equivalente verde.
- [x] Edge cases tratados.
- [x] `dotnet build --configuration Release` sem warnings/errors.
- [x] Testes focados Slack/gateway verdes.
- [x] Suíte API e client verdes localmente.
- [x] Migration SQL inspecionada e drift guards verdes.
- [x] CI, Qodana e Devin Review verdes no PR.
- [x] Logs/respostas/metadata sem segredos; erros externos genéricos.
- [x] SPEC atualizada como living document e bookkeeping final preparado.

**Next action after DoD is complete:** set `Status = Done` in section 0, open the PR on `devin/20261221-slack-gateway`, merge only when green per user authorization, then archive the SPEC in `docs/specs/` with a `Delivered` section in the bookkeeping PR.

## Delivered

- Implementação base entregue na `main` pelo PR #979 (`0838f8be`): adapter Slack first-class com HMAC/timestamp, handshake `url_verification`, parse de `app_mention`/`message.im`, dedup idempotente, pairing seguro DM/público, propagação de identidade Slack, metadata/thread-aware replies, `chat.postMessage`, credenciais no vault, Settings UI e i18n.
- Hardening pós-review entregue pelo PR #980 (`85c9b4a7`): propagação de pairing restrita ao Slack, revogação explícita persistente após `unpair` via migration `PairingRevoked`, e skip de replies Slack sem `MetaJson.gateway` íntegro para não publicar runs iniciadas na web em canal compartilhado.
- Cleanup de qualidade entregue pelos PRs #981 (`f5161674`) e #982 (`d3fab33d`): achados Qodana da fatia zerados sem supressões, incluindo contrato client Slack e inicialização segura do `HttpRequestMessage`.
- Validação da implementação: build Release limpo; client 259/259 verde na fatia base; testes focados gateway/Slack 64/64 verdes após hardening; migration SQL inspecionada; drift guards verdes na fatia base.
- Validação final do PR #982 antes do merge: CI 26 passed, 0 failed, 0 pending, 2 skipped, incluindo Tests + Coverage Gate, Qodana e Qodana Community verdes; Devin Review sem achados.
- O achado do vault server-only foi escalado para decisão humana porque reproduz o padrão pré-existente do Telegram e exige mudança de modelo de scopes fora desta fatia; nenhum secret foi commitado ou exposto em responses/logs.
- Comandos inline (`status`, `stop/cancel`, `ask/respond`), aprovações externas, Teams e triggers não-Slack permanecem fora desta entrega e viram próximas fatias AUTO-1.

## Open Questions / Pending Ambiguity

- Nenhuma bloqueante. Comandos inline/aprovação externa, Teams e triggers Jira/Linear/PagerDuty são fatias posteriores do roadmap AUTO-1.

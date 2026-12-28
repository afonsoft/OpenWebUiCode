# SPEC-20261221-teams-gateway

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `teams-gateway` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/20261221-teams-gateway` |
| Ticket | `roadmap AUTO-1 — Teams após piloto Slack` |
| Status | `Done` |

> Aprovação registrada na conversa: o usuário autorizou as demais SPECs em sequência (`Pode aprovar as demais especs ... continue com as próximas specs`) e escolheu Slack como primeiro piloto. Com Slack, comandos e notificações entregues, esta SPEC cobre a continuação natural AUTO-1 para Teams sem nova rodada bloqueante.

## 1. User Story

**As a** usuário-dono que opera o OpenWebUiCode por Microsoft Teams
**I want** parear minha identidade, mencionar o bot em um canal ou conversar em DM e receber respostas/status/comandos na mesma conversa
**So that** eu tenha o mesmo loop operacional seguro do gateway Slack/Telegram sem criar um segundo runtime agêntico nem permitir execução por identidade externa ambígua.

**Problem context:**
O gateway já tem pipeline comum de assinatura/dedup/pairing/sessão/run/reply, adapters Telegram/Slack, comandos `status`/`stop`/`cancel`/`respond` e notificações de atenção. Falta o adapter Teams. Teams/Bot Framework usa um modelo diferente: endpoint HTTPS recebe `Activity`, autentica inbound por JWT da plataforma e responde pela REST API do `serviceUrl` usando client credentials Microsoft Entra. Esta fatia adiciona esse transporte preservando o pipeline e threat model existentes.

## 2. Scope

**In scope:**
- Nova plataforma `teams` no contrato de gateway e adapter Teams HTTPS endpoint-first, sem Bot Framework SDK.
- Validação inbound do header `Authorization: Bearer` como JWT Bot Framework/Teams:
  - assinatura por chaves do OpenID metadata `https://login.botframework.com/v1/.well-known/openidconfiguration` com cache;
  - issuer `https://api.botframework.com`;
  - audience igual ao Microsoft App ID configurado;
  - expiração válida;
  - claim `serviceUrl` igual ao `serviceUrl` da Activity.
- Credenciais Teams configuradas na UI/API como `teamsAppId`, `teamsTenantId` e `teamsClientSecret`; segredos ficam no vault criptografado e nunca saem na API.
- Parse de `Activity` `type=message` em DM (`conversationType=personal`) e menção em canal:
  - ids externos estáveis de conversa/usuário/mensagem;
  - remoção segura apenas da menção do bot no início;
  - filtro de mensagens de bot, vazias ou tipos não suportados.
- Envio de respostas pela REST API do `serviceUrl` da Activity com token client credentials (`scope=https://api.botframework.com/.default`), conversa correta, `replyToId`/thread raiz quando existir e chunking seguro.
- Persistência do `serviceUrl` no destino gateway/MetaJson para replies e notificações posteriores.
- Pairing, dedup, comandos, notificações, política de tools, block/revoke, rate limit, cap 256KB, feature flag e auditoria já existentes reutilizados sem duplicação.
- Setup mínimo em Settings → Gateway com seletor Teams, campos específicos e instruções operacionais; i18n EN/PT.
- Testes NUnit de validação JWT, parse/filter, credenciais, endpoint/API, envio, dedup, pairing, thread, comandos e regressão Slack/Telegram.

**Out of scope:**
- Teams Socket Mode, proactive messaging fora de conversa conhecida, Graph API, tabs/apps Teams, adaptive cards, botões, aprovação inline de tools mutáveis, SSO/OAuth do usuário Teams e instalação multi-tenant administrada.
- Slack OAuth multi-workspace, triggers Jira/Linear/PagerDuty, sandbox/outposts/remote execution.
- Suporte a anexos/richtext/cards; v1 permanece texto simples.
- Alteração do modelo de pairing, escopo server-only do vault ou aprovação externa de mutações.

## 3. Technical Context

**Where the change happens:**
A fatia reutiliza `GatewayInboundService`, `GatewayReplyService`, `GatewayRunAttentionObserver`, comandos e pairing existentes. O novo `TeamsAdapter` implementa `IGatewayAdapter`; como validação JWT exige metadata assíncrona, o contrato interno de verificação pode ser ajustado para assíncrono em todos os adapters sem alterar comportamento externo. A resposta final usa `serviceUrl` capturado no inbound e persistido no metadata da run.

**Files to read before implementing:**
- `docs/specs/SPEC-20261221-slack-gateway.md`
- `docs/specs/SPEC-20261221-gateway-commands-approvals.md`
- `src/OpenWebUI.Infrastructure/Services/Gateway/IGatewayAdapter.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/SlackAdapter.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/TelegramAdapter.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/GatewayInboundService.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/GatewayReplyService.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/GatewayRunAttentionObserver.cs`
- `src/OpenWebUI.Api/Endpoints/GatewayEndpoints.cs`
- `src/OpenWebUI.Api/Program.cs`
- `src/OpenWebUI.Domain/Entities.cs`
- `src/OpenWebUI.Application/Contracts/GatewayContracts.cs`
- `src/OpenWebUI.Client/Components/SettingsModal.razor`
- `src/OpenWebUI.Client/Services/ApiService.cs`
- `tests/OpenWebUI.Api.Tests/GatewayInboundTests.cs`
- `tests/OpenWebUI.Api.Tests/GatewayCommandTests.cs`
- Microsoft Learn: Teams agents without SDK; Bot Connector authentication/send-receive.

**Files to create or modify:**
```text
.specs/SPEC-20261221-teams-gateway.md
src/OpenWebUI.Domain/Entities.cs
src/OpenWebUI.Application/Contracts/GatewayContracts.cs
src/OpenWebUI.Infrastructure/Services/Gateway/IGatewayAdapter.cs
src/OpenWebUI.Infrastructure/Services/Gateway/TeamsAdapter.cs
src/OpenWebUI.Infrastructure/Services/Gateway/TelegramAdapter.cs
src/OpenWebUI.Infrastructure/Services/Gateway/SlackAdapter.cs
src/OpenWebUI.Infrastructure/Services/Gateway/GatewayInboundService.cs
src/OpenWebUI.Infrastructure/Services/Gateway/GatewayReplyService.cs
src/OpenWebUI.Infrastructure/Services/Gateway/GatewayRunAttentionObserver.cs
src/OpenWebUI.Api/Endpoints/GatewayEndpoints.cs
src/OpenWebUI.Api/Program.cs
src/OpenWebUI.Client/Components/SettingsModal.razor
src/OpenWebUI.Client/Services/ApiService.cs
src/OpenWebUI.Client/wwwroot/i18n/en.json
src/OpenWebUI.Client/wwwroot/i18n/pt.json (e locales mantidos em paridade)
tests/OpenWebUI.Api.Tests/TeamsAdapterTests.cs
tests/OpenWebUI.Api.Tests/GatewayInboundTests.cs
tests/OpenWebUI.Api.Tests/GatewayCommandTests.cs
tests/OpenWebUI.Client.Tests/* (contrato/payload quando aplicável)
docs/en/ADE-HARNESS.md
docs/pt/ADE-HARNESS.md
```

## 4. Requirements

### RF-001: Plataforma e credenciais Teams
- **Description:** O gateway deve aceitar `platform=teams` com credenciais Microsoft Entra necessárias ao Bot Connector.
- **Rules:** API/UI exigem `teamsAppId`, `teamsTenantId` e `teamsClientSecret` na criação; appId/tenantId validados como GUID/nome de tenant razoável; client secret nunca retorna; material sensível vai ao vault existente; payload backward-compatible com Telegram/Slack.
- **Input → Output:** credenciais Teams → canal criado com refs de vault e instruções de messaging endpoint.

### RF-002: Validação inbound Bot Framework
- **Description:** Toda Activity deve ser autenticada antes de parse/efeitos.
- **Rules:** extrair Bearer do header `Authorization`; validar assinatura com metadata oficial cacheada; issuer/audience/expiração/serviceUrl conforme documentação; rejeitar qualquer falha com 401 genérico e auditoria `rejected`; nunca aceitar token ausente/malformado ou serviceUrl divergente.
- **Input → Output:** Authorization + Activity JSON → aceito ou rejeitado fail-closed.

### RF-003: Parse normalizado de mensagens Teams
- **Description:** Activities elegíveis viram `GatewayInboundMessage` sem criar um pipeline paralelo.
- **Rules:** aceitar `type=message` em `personal` ou menção em `channel`; ignorar outras activities como `filtered`; usar `conversation.id` como chat externo, identidade AAD/ID estável do remetente como usuário externo, `id` como message/event id quando não houver evento maior; `conversationType=personal` marca DM; em canal, thread raiz é `id` da mensagem ou `replyToId` quando presente; remover somente a menção do bot inicial; filtrar vazio/bot/subtipos não suportados.
- **Input → Output:** Activity JSON → mensagem normalizada ou null.

### RF-004: Envio de replies/notificações Teams
- **Description:** O adapter deve enviar texto pela REST API do serviceUrl da conversa.
- **Rules:** obter token client credentials com appId/tenantId/clientSecret e scope Bot Framework; POST em `{serviceUrl}/v3/conversations/{conversationId}/activities[/replyToId]` conforme thread; validar host HTTPS com SSRF guard e allowlist de formato/domínio documentada; chunks sem quebrar limite prático do Teams; erro resumido sem token/segredo; falha audita delivery `failed` e não afeta run.
- **Input → Output:** target + texto + credenciais vault → `GatewaySendResult`.

### RF-005: Persistência de destino gateway
- **Description:** Respostas finais e notificações proativas devem voltar à conversa/thread correta mesmo após a request inbound terminar.
- **Rules:** metadata `gateway` da run passa a incluir `serviceUrl` quando Teams; modelo interno de reply target comporta esse campo opcional sem quebrar Slack/Telegram; runs sem metadata íntegra não publicam em canal compartilhado.
- **Input → Output:** inbound Teams → target durable completo.

### RF-006: Setup UI/API e documentação
- **Description:** Usuário-dono deve configurar Teams sem editar banco/segredos manualmente.
- **Rules:** Settings → Gateway oferece Teams; campos mudam conforme plataforma; response mostra endpoint e instruções Bot Framework/Teams; i18n EN/PT e paridade de chaves; docs operacionais explicam app registration, messaging endpoint e escopo limitado.
- **Input → Output:** formulário Teams → canal operante/instruções.

### RF-007: Segurança, isolamento e regressão
- **Description:** Teams deve preservar invariantes atuais.
- **Rules:** feature flag, rate limit, cap 256KB, dedup antes de efeitos, pairing obrigatório, block/revoke, untrusted input e tool policy inalterados; comandos permanecem control-plane e não aprovam mutação externa; nenhum token/secret em logs/auditoria/metadata; Slack/Telegram regressam verdes.

## 5. API Contract

Nenhum endpoint público novo. O webhook existente passa a aceitar `platform=teams`:

**Endpoint:** `POST /api/v1/gateway/teams/{token}`
**Auth:** `Authorization: Bearer <jwt Bot Framework>` validado conforme RF-002; endpoint anônimo rate-limited.

**Request:** Bot Framework Activity JSON (`type=message` na v1).

**Response (success):** HTTP 200 imediato após aceitar/filtrar; processamento e reply seguem assíncronos.

**Expected errors:** `401` assinatura inválida, `404` canal/plataforma/feature indisponível, `429` rate limit, `413` payload grande — sempre genéricos.

Contratos internos alterados:
```text
GatewayReplyTarget(externalChatId, threadId?, serviceUrl?)
IGatewayAdapter.VerifySignatureAsync(...)
GatewayChannelCreatePayload(..., teamsAppId?, teamsTenantId?, teamsClientSecret?)
GatewayChannelUpdatePayload(..., teamsAppId?, teamsTenantId?, teamsClientSecret?)
```

## 6. Acceptance Criteria

- [x] **Given** feature flag off **when** POST Teams válido chega **then** resposta é 404 genérica sem parse/efeitos.
- [x] **Given** Authorization ausente/malformado/inválido **when** POST Teams chega **then** resposta é 401, auditoria `rejected` e nenhum peer/run é criado.
- [x] **Given** JWT válido com serviceUrl divergente da Activity **when** POST chega **then** resposta é 401.
- [x] **Given** Activity pessoal `type=message` **when** usuário não pareado envia texto **then** recebe código por DM e nenhuma run é criada.
- [x] **Given** menção em canal de usuário não pareado **when** mensagem chega **then** recebe orientação de DM sem vazar código em canal público.
- [x] **Given** peer pareado em DM/canal autorizado **when** menciona/envia texto **then** run restricted/untrusted é enfileirada e resposta final volta na conversa/thread correta.
- [x] **Given** retry da mesma Activity **when** webhook é repetido **then** dedup impede run/comando duplicado.
- [x] **Given** peer pareado **when** envia `status`, `stop` ou `respond <texto>` exato **then** comportamento compartilhado dos comandos funciona sem virar prompt.
- [x] **Given** run gateway Teams pendente de pergunta/aprovação **when** observer processa evento **then** notificação volta ao Teams com serviceUrl/thread correto e conteúdo sanitizado.
- [x] **Given** texto vazio após remover menção ou mensagem de bot **when** parse ocorre **then** Activity é filtrada sem side effects.
- [x] **Given** serviceUrl não HTTPS/fora da forma esperada **when** reply é enviado **then** envio falha fechado/auditado sem SSRF.
- [x] **Given** credenciais Teams na API **when** canal é criado/listado **then** client secret nunca aparece e refs retornam apenas como referências.
- [x] **Given** Slack/Telegram existentes **when** suíte regride **then** assinatura, pairing, replies e comandos permanecem verdes.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| JWT expirado | `exp` passado | 401 rejected |
| Audience errada | appId diferente | 401 rejected |
| Issuer errado | issuer não Bot Framework | 401 rejected |
| Metadata indisponível | cache vazio/falha de rede | fail-closed 401, sem bypass |
| Menção HTML | `<at>Bot</at> texto` | remove só entidade do bot, preserva resto |
| Menção no meio | `texto <at>Bot</at>` | não trata como comando de canal na v1/filtra conforme contrato definido no parse |
| Activity invoke | `type=invoke` | filtered/200 sem side effects na v1 |
| Mensagem vazia | whitespace | filtered |
| serviceUrl trailing slash | variação com/sem `/` | normalizado uma única vez |
| Token outbound expirado | resposta 401 do connector | erro auditado; sem retry infinito |
| Texto muito longo | > limite prático | chunks ordenados |
| Payload >256KB | webhook | 413 antes de parse |

## 7. Task Plan

- [x] **T1 — Discovery/spec:** consolidar contrato Teams/Bot Framework e gravar SPEC aprovada.
- [x] **T2 — Red adapter/auth:** testes de JWT válido/inválido/serviceUrl, parse DM/menção/filter e credenciais.
- [x] **T3 — Green adapter/auth:** `TeamsAdapter`, ajuste assíncrono do contrato se necessário, cache OpenID e parse.
- [x] **T4 — Red pipeline/target:** testes de webhook Teams end-to-end, dedup, pairing, comandos, MetaJson serviceUrl/thread e reply.
- [x] **T5 — Green pipeline/target:** plataforma `teams`, target serviceUrl, inbound/reply/observer e DI.
- [x] **T6 — API/UI/docs:** payload Teams, Settings, i18n e documentação operacional.
- [x] **T7 — Validation:** build Release, testes focados, suíte API/client, drift guards, Qodana/CI/Devin Review.
- [x] **T8 — Done + PR:** completar DoD, marcar Status Done, abrir PR, mergear somente se CI/review estiverem verdes e arquivar bookkeeping depois.

**7.1 Validation strategy by type/stack**

- `.NET`: testes unitários/integration NUnit para JWT, adapter, endpoints, pairing, dedup, comandos, observer e envio; suíte API completa antes do merge.
- Client: contratos do payload + `check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py` e Tailwind regenerado quando aplicável.
- Security: testes obrigatórios de JWT inválido, serviceUrl mismatch, SSRF outbound, retry, segredos fora de responses/logs, untrusted input e comandos sem aprovação inline.

## 8. Organization Guardrails

- Nunca commitar em `main`; PR obrigatório.
- Não modificar `.github/workflows/`.
- TDD red-green-refactor; novas regras com testes red primeiro.
- APIs públicas com XML docs; docs/comments/testes em pt-BR, código/commits em inglês.
- Não commitar secrets/tokens/connection strings; fixtures Teams devem ser obviamente falsos.
- Não usar suppressions/`NOSONAR`/`#pragma`/`ExcludeFromCodeCoverage` em código novo.
- Não criar segundo loop agêntico; Teams traduz para o pipeline canônico existente.
- Não expandir escopo para Socket Mode, Graph, cards, aprovação inline, triggers ou sandbox.
- Não introduzir Bot Framework SDK pesado quando a REST contract simples bastar; bibliotecas Microsoft.IdentityModel já existentes podem ser reutilizadas.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Todos os critérios cobertos por testes NUnit ou validação equivalente verde.
- [x] Edge cases tratados.
- [x] `dotnet build --configuration Release` sem warnings/errors.
- [x] Testes focados Teams/gateway verdes.
- [x] Suíte client verde localmente; suíte API completa verde no gate CI (a VM local atingiu limite de inotify).
- [x] CI/Qodana verdes na revisão final; Devin Review sem achados nos fix-forwards e achado arquitetural do vault escalado/documentado.
- [x] Logs/respostas/metadata sem segredos/tokens; erros externos genéricos.
- [x] Documentação operacional EN/PT atualizada.
- [x] SPEC atualizada como living document e bookkeeping final preparado.

**Next action after DoD is complete:** set `Status = Done` in section 0, open the PR on `devin/20261221-teams-gateway`, merge only when green per user authorization, then archive the SPEC in `docs/specs/` with a `Delivered` section in the bookkeeping PR.

## Delivered

- Implementação base entregue na `main` pelo PR #988 (`258fbe79`): plataforma `teams`, `TeamsAdapter` HTTPS endpoint-first sem Bot Framework SDK, validação JWT Bot Framework com cache OpenID, audience/issuer/expiração/serviceUrl, parse de DM e menção em canal, dedup/pairing/comandos/notificações pelo pipeline canônico, envio Bot Connector com client credentials, `serviceUrl` persistido no alvo, setup Teams na UI, contratos/i18n EN/PT e documentação operacional.
- Cleanup de qualidade entregue pelo PR #989 (`d1e62274`): achados Qodana do adapter/endpoints/testes/contratos zerados sem supressões.
- Cobertura complementar entregue pelo PR #990 (`4d6e5d50`): caminhos de erro do Bot Connector, credenciais malformadas, bearer vazio, Activities inválidas, conversas não suportadas e menções sem match passaram a ter testes focados.
- Cleanup final entregue pelo PR #991 (`123bd4da`): quatro achados Qodana dos testes de cobertura zerados; Devin Review do PR #991 reportou “No Issues Found”.
- Validação final na `main` (`8c5cbe35`): Qodana Analysis/Qodana Community verdes e `Tests + Coverage Gate (NUnit)` verde; os testes focados Teams ficaram 15/15 verdes durante o fix-forward.
- O achado de exposição potencial dos segredos do bot para processos do usuário foi triado como decisão arquitetural pré-existente do vault compartilhada por Slack/Telegram/Teams; permanece escalado para o design server-only do vault e não bloqueou esta fatia.
- Teams Socket Mode, Graph API, proactive messaging fora de conversa conhecida, adaptive cards/botões, aprovação inline, anexos/richtext e sandbox/outposts permanecem fora desta entrega.

## Open Questions / Pending Ambiguity

- Nenhuma bloqueante. Decisões consolidadas nesta SPEC:
  1. Transporte é HTTPS endpoint, não Socket Mode preview.
  2. Implementação é protocolo REST/JWT direto, sem Bot Framework SDK.
  3. Credenciais são app registration de um tenant configurável; multi-tenant usa `botframework.com` como tenant de login quando aplicável.
  4. A v1 é texto simples; cards/adaptive cards e aprovações inline ficam para design posterior.
  5. Teams não altera o veto de segurança: aprovações de tools mutáveis continuam somente na web autenticada.

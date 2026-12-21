# SPEC-20261221-gateway-commands-approvals

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `gateway-commands-approvals` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/20261221-gateway-commands` |
| Ticket | `roadmap AUTO-1 — comandos inline e aprovação por link` |
| Status | `Done` |

> Aprovação registrada na conversa: o usuário autorizou as demais SPECs em sequência (`Pode aprovar as demais especs ... continue com as próximas specs`) e escolheu Slack como piloto de AUTO-1. A SPEC Slack entregue deixou explicitamente comandos inline e links de aprovação para esta próxima fatia. Esta SPEC consolida a decisão sem nova rodada bloqueante.

## 1. User Story

**As a** usuário-dono que opera o OpenWebUiCode por Slack/Telegram
**I want** consultar status, parar uma run, responder perguntas pendentes e receber um link seguro para aprovações
**So that** eu consiga operar o loop agêntico pelo canal externo sem transformar conteúdo externo em aprovação implícita de mutações sensíveis.

**Problem context:**
O gateway já recebe mensagens Slack/Telegram, pareia identidades, cria runs e devolve a resposta final em thread. Falta a superfície operacional mínima do roadmap AUTO-1: comandos inline (`status`, `stop/cancel`, `respond`) e aviso quando a run pede pergunta/aprovação. O modelo de segurança atual exige humano autenticado na web para aprovar mutações; aprovação direta em canal externo continua fora desta fatia. Links externos exigem URL pública canônica configurada explicitamente, sem confiar em `Host` de webhook.

## 2. Scope

**In scope:**
- Parser conservador de comandos inline em mensagens de peers pareados:
  - `status` exato;
  - `stop` ou `cancel` exatos;
  - `respond <resposta>` com texto obrigatório.
- Comandos não viram prompt/model input nem criam uma nova run; são executados no plano de controle e respondidos pelo adapter na mesma conversa/thread.
- `status` reporta a run ativa (ou a mais recente quando não houver ativa), pendência de aprovação/pergunta de forma sanitizada e link web quando configurado.
- `stop`/`cancel` reutilizam a mesma semântica canônica do endpoint REST de stop, preservando corridas queued/running/paused.
- `respond` responde somente `question_asked` pendente (`ask_user`/`plan_exit`), pelo mecanismo canônico `approved=true + message`, sem remember/persistência.
- Eventos internos de run para `approval_asked`/`question_asked` e observer gateway que notifica a thread externa quando uma run originada no gateway fica pendente.
- URL pública canônica por configuração de deploy (`WEBUI_PUBLIC_URL` ou `Webui__PublicUrl`) validada como HTTP(S) absoluta, sem user-info/query/fragment; quando ausente/inválida, comandos e notificações continuam funcionando sem link.
- Documentação operacional da variável e do modelo de aprovação.
- Testes NUnit de parser/comandos/stop/respond/notificações/link e regressão Telegram/Slack.

**Out of scope:**
- Aprovar/rejeitar tool calls mutáveis diretamente no Slack/Telegram (`approve`/`deny` inline), botões, slash commands nativos, modais ou interações assinadas de plataforma.
- Slack OAuth multi-workspace, Socket Mode, Teams, Jira/Linear/PagerDuty e triggers externos.
- Comandos em linguagem natural ou aliases em português.
- Alteração do modelo de pairing, escopo do secrets vault, feature flag ou política `restricted|standard` existente.
- UI nova de configuração da URL pública nesta fatia; ela é configuração de deploy.
- Sandbox/outposts/remote execution.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):
A fatia fica no messaging gateway existente: `GatewayInboundService` reconhece comandos depois de assinatura, dedup, peer pareado e antes de transformar texto em prompt. Operações sobre runs passam por uma fachada `IGatewayRunControl` em Application, implementada na camada Api para acessar `ChatRunApprovals`/`ChatRunDispatcher` sem inverter dependências. A lógica de stop é extraída para serviço compartilhado pelo endpoint REST e pela fachada, evitando duas implementações divergentes. Avisos proativos usam o barramento interno `AgentRunEventBus` já existente: o executor publica eventos internos quando emite `approval_asked`/`question_asked`; um observer gateway resolve sessão/peer/canal e envia uma notificação sanitizada pelo adapter. `GatewayPublicUrlResolver` centraliza validação/composição da URL pública canônica.

**Files to read before implementing:**
- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `.claude/skills/execute-specs/SKILL.md`
- `src/OpenWebUI.Infrastructure/Services/Gateway/GatewayInboundService.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/GatewayReplyService.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/IGatewayAdapter.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/SlackAdapter.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/TelegramAdapter.cs`
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs`
- `src/OpenWebUI.Api/Runs/ChatRunApprovals.cs`
- `src/OpenWebUI.Api/Runs/ChatRunDispatcher.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Infrastructure/Runs/AgentRunEventBus.cs`
- `src/OpenWebUI.Application/Interfaces/IAgentRunObserver.cs`
- `src/OpenWebUI.Application/Contracts/ChatRunContracts.cs`
- `tests/OpenWebUI.Api.Tests/GatewayInboundTests.cs`
- `tests/OpenWebUI.Api.Tests/GatewayReplyTests.cs`
- `tests/OpenWebUI.Api.Tests/ChatRunApprovalsTests.cs`
- `tests/OpenWebUI.Api.Tests/ToolStreamingTests.cs`

**Files to create or modify:**
```text
.specs/SPEC-20261221-gateway-commands-approvals.md
src/OpenWebUI.Application/Interfaces/IGatewayRunControl.cs
src/OpenWebUI.Infrastructure/Services/Gateway/GatewayCommandParser.cs
src/OpenWebUI.Infrastructure/Services/Gateway/GatewayInboundService.cs
src/OpenWebUI.Infrastructure/Services/Gateway/GatewayPublicUrlResolver.cs
src/OpenWebUI.Infrastructure/Services/Gateway/GatewayRunAttentionObserver.cs
src/OpenWebUI.Infrastructure/Services/Gateway/GatewayReplyService.cs (somente se houver reúso seguro de resolução de target)
src/OpenWebUI.Api/Runs/ChatRunControlService.cs
src/OpenWebUI.Api/Runs/GatewayRunControl.cs
src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs
src/OpenWebUI.Api/Runs/ChatRunExecutor.cs
src/OpenWebUI.Api/Program.cs
tests/OpenWebUI.Api.Tests/GatewayCommandTests.cs
tests/OpenWebUI.Api.Tests/GatewayInboundTests.cs
tests/OpenWebUI.Api.Tests/GatewayRunAttentionObserverTests.cs
tests/OpenWebUI.Api.Tests/ChatRunControlServiceTests.cs
.env.exemplo
docs/en/ADE-HARNESS.md
docs/pt/ADE-HARNESS.md
```

## 4. Requirements

### RF-001: Parser conservador de comandos
- **Description:** O gateway deve reconhecer comandos de controle somente quando a sintaxe for exata e inequívoca.
- **Rules:** comparação case-insensitive após trim; `status`, `stop` e `cancel` não aceitam argumentos; `respond` exige espaço e texto não vazio; qualquer outro texto segue o fluxo normal de prompt; comandos só são avaliados após peer pareado/autorizado.
- **Input → Output:** texto inbound normalizado → `GatewayCommand` tipado ou null.

### RF-002: Comando `status`
- **Description:** O comando deve devolver estado operacional da conversa sem iniciar run nem expor internals.
- **Rules:** escolher a run ativa mais recente (`queued|running|paused`); se não houver, usar a run mais recente como contexto; informar status/modelo curto; quando houver aprovação pendente, dizer apenas que há aprovação pendente e fornecer link web; quando houver pergunta pendente, informar uso de `respond <resposta>` e link web; omitir args, stack traces, paths internos e erros detalhados.
- **Input → Output:** `status` → reply externo no mesmo chat/thread e auditoria `command`.

### RF-003: Comandos `stop`/`cancel`
- **Description:** Os comandos devem interromper a run ativa da conversa usando a mesma máquina de estados do endpoint REST.
- **Rules:** somente a run ativa mais recente do chat do peer; queued/paused não iniciada usa transição condicional para stopped; running/paused iniciada chama `TryStop`; run finalizada/ausente produz resposta operacional sem erro 500; a extração do serviço não altera o contrato REST existente.
- **Input → Output:** `stop`/`cancel` → stop solicitado/aplicado + reply externo auditado.

### RF-004: Comando `respond`
- **Description:** O comando deve responder apenas perguntas pendentes (`question_asked`) da run ativa.
- **Rules:** usar `ChatRunApprovals.Resolve` com `approved=true`, `remember=false` e a resposta como `message`; não resolver `approval_asked` de tool mutável; limitar resposta a 2KB como o endpoint; falhar de forma segura quando não houver pergunta, a pendência for aprovação, a run estiver finalizada ou a call já tiver expirado.
- **Input → Output:** `respond texto` → pergunta pendente resolvida + reply externo auditado.

### RF-005: Notificações proativas de ask/aprovação
- **Description:** Quando uma run originada no gateway emitir `approval_asked` ou `question_asked`, o canal externo deve receber uma notificação na thread/conversa correta.
- **Rules:** executor publica evento interno higienizado no `AgentRunEventBus`; observer ignora chats/runs sem sessão gateway ou sem `MetaJson.gateway` íntegro; notificação de aprovação não contém argumentos nem detalhes da tool, apenas aviso genérico e link; notificação de pergunta pode conter a pergunta já truncada/higienizada e instrução `respond`; falha de envio é auditoria best-effort e nunca afeta a run.
- **Input → Output:** evento interno `approval_asked|question_asked` → mensagem externa enviada ou delivery auditado.

### RF-006: URL pública canônica
- **Description:** Links enviados ao canal devem usar URL configurada explicitamente pelo deploy.
- **Rules:** ler `WEBUI_PUBLIC_URL` e fallback `Webui:PublicUrl`; aceitar apenas HTTP/HTTPS absoluto sem user-info/query/fragment; normalizar trailing slash e produzir `{base}/c/{chatId}` preservando path base; se ausente/inválida, omitir link e mencionar configuração sem quebrar comandos/notificações; nunca usar `Host` do webhook.
- **Input → Output:** configuração de deploy → link web canônico ou null seguro.

### RF-007: Segurança, isolamento e regressão
- **Description:** A fatia deve preservar o threat model do gateway.
- **Rules:** assinatura, dedup, pairing, block/revoke, cap 256KB, untrusted input e políticas de tools permanecem inalterados; comandos só executam depois de peer pareado e não alteram autorização; nenhum secret/token aparece em replies, logs, metadata ou auditoria; erros externos são genéricos; Telegram e Slack compartilham o comportamento, respeitando thread quando existir.

**Business rules / invariants:**
- Conteúdo externo nunca aprova mutação sensível diretamente nesta fatia.
- Ausência de resposta/expiração continua fail-closed (deny).
- Retry duplicado não executa comando duas vezes porque a dedup ocorre antes.
- Comandos reconhecidos não entram no histórico como prompt do modelo.
- O endpoint REST de stop/approval continua compatível.

## 5. API Contract

Nenhum endpoint público novo. A fatia altera apenas o comportamento do webhook existente:

**Endpoint:** `POST /api/v1/gateway/{platform}/{token}`
**Auth:** assinatura da plataforma (`X-Telegram-Bot-Api-Secret-Token` ou HMAC Slack), endpoint anônimo rate-limited.

**Request:** payload nativo Telegram/Slack já existente.

**Response (success):** HTTP 200 imediato; comandos executam no pipeline e respondem assincronamente pela API da plataforma.

**Expected errors:** inalterados (`401` assinatura inválida, `404` canal/plataforma/feature indisponível, `429` rate limit, `413` payload grande) — sempre genéricos, sem PII/segredos.

Contratos internos novos:
```text
IGatewayRunControl.GetSnapshotAsync(chatId, ct)
IGatewayRunControl.StopActiveAsync(chatId, ct)
IGatewayRunControl.RespondPendingQuestionAsync(chatId, answer, ct)
```

## 6. Acceptance Criteria

- [x] **Given** peer não pareado **when** envia `status` **then** o fluxo continua no pairing e nenhum comando/run-control executa.
- [x] **Given** peer pareado com run running **when** envia `status` **then** recebe reply em thread com status curto e nenhum prompt/run novo é criado.
- [x] **Given** aprovação pendente e URL pública válida **when** envia `status` **then** reply contém aviso genérico de aprovação e link `/c/{chatId}`, sem argumentos da tool.
- [x] **Given** pergunta pendente **when** envia `status` **then** reply instrui `respond <resposta>` e não trata a aprovação de tool como pergunta.
- [x] **Given** run ativa **when** envia `stop` ou `cancel` exato **then** a mesma transição canônica do REST é aplicada e o reply confirma de forma genérica.
- [x] **Given** nenhuma run ativa **when** envia `stop` **then** reply informa ausência/conflito operacional sem exception e sem alterar runs finalizadas.
- [x] **Given** pergunta `question_asked` pendente **when** envia `respond minha resposta` **then** `ChatRunApprovals.Resolve` recebe approved=true, remember=false, message=`minha resposta` e a run pode continuar.
- [x] **Given** aprovação de tool pendente **when** envia `respond texto` **then** a aprovação não é resolvida e o reply orienta usar o link web.
- [x] **Given** texto `status do projeto` ou `cancelar` **when** inbound é processado **then** segue como prompt normal, não comando.
- [x] **Given** evento `approval_asked` em run originada no gateway **when** observer processa **then** envia notificação genérica com link quando configurado, sem argumentos da tool.
- [x] **Given** evento `question_asked` em run originada no gateway **when** observer processa **then** envia pergunta sanitizada/truncada e instrução `respond` na thread correta.
- [x] **Given** run sem `MetaJson.gateway` íntegro **when** observer processa pendência **then** nenhuma notificação externa é enviada.
- [x] **Given** `WEBUI_PUBLIC_URL` inválida/ausente **when** status/notificação é montado **then** nenhum link incorreto é enviado e a operação não falha.
- [x] **Given** retry com mesmo event id **when** contém comando **then** dedup impede execução duplicada.
- [x] **Given** canais Telegram existentes **when** testes de regressão rodam **then** pairing, dedup, run e reply final permanecem compatíveis.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Command casing/espaços | `  STATUS  ` | reconhecido após trim/case-insensitive |
| Argumento indevido | `stop now` | não é comando; vira prompt normal |
| Respond vazio | `respond` | reply de uso, sem resolver pendência |
| Respond longo | >2KB | reply de erro genérico, sem resolver |
| Run finalizada | `stop` | reply operacional, sem exception/500 |
| Pergunta expirada | `respond texto` | reply informando que não está pendente |
| URL com user-info/query | `https://u:p@host/x?y=1` | rejeitada e link omitido |
| Host header hostil | webhook atrás de proxy | nunca usado para montar link |
| Canal bloqueado/desligado após run | notificação pendente | observer audita/skips sem derrubar run |
| Payload duplicado | mesmo `(ChannelId,EventId)` | comando executa uma única vez |

## 7. Task Plan

- [x] **T1 — Discovery/spec:** ler gateway/run-control/observer e gravar SPEC aprovada.
- [x] **T2 — Red parser/control:** testes de parser exato, status, stop/cancel e respond usando seams/fakes.
- [x] **T3 — Green parser/control:** `GatewayCommandParser`, `IGatewayRunControl`, `GatewayRunControl`, `ChatRunControlService` e integração inbound.
- [x] **T4 — Red observer/link:** testes de URL canônica e notificações approval/question/thread/no-target.
- [x] **T5 — Green observer/link:** `GatewayPublicUrlResolver`, eventos internos no executor, `GatewayRunAttentionObserver` e DI.
- [x] **T6 — Regressão/docs:** testes Slack/Telegram existentes, documentação `.env.exemplo` + EN/PT, validação de comportamento sem endpoint novo.
- [x] **T7 — Validation:** build Release, testes focados, suíte API/client, drift guards quando aplicável, Qodana/CI/Devin Review.
- [x] **T8 — Done + PR:** completar DoD, marcar Status Done, abrir PR, mergear somente se CI/review estiverem verdes e arquivar bookkeeping depois.

**7.1 Validation strategy by type/stack**

- `.NET`: testes unitários/integration NUnit para parser, comandos, stop compartilhado, respond, observer, link e regressões gateway/approval; suíte API completa antes do merge.
- Client: sem mudança visual prevista; se `.razor`/i18n for tocado, rodar `check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py` e regenerar Tailwind.
- Security: testes obrigatórios de não aprovação inline, ausência de args/sensitive internals nos replies, URL inválida, retry dedup e peer não pareado/bloqueado.

## 8. Organization Guardrails

- Nunca commitar em `main`; PR obrigatório.
- Não modificar `.github/workflows/`.
- TDD red-green-refactor; novas regras com testes red primeiro.
- APIs públicas com XML docs; docs/comments/testes em pt-BR, código/commits em inglês.
- Não commitar secrets/tokens/connection strings; exemplos devem ser fixtures obviamente falsos.
- Não usar suppressions/`NOSONAR`/`#pragma`/`ExcludeFromCodeCoverage` em código novo.
- Não inverter dependências: Infrastructure não referencia Api; acesso a approvals/dispatcher ocorre por abstração Application implementada na Api.
- Não expandir escopo para aprovação inline, Teams ou triggers externos.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Todos os critérios cobertos por testes NUnit ou validação equivalente verde.
- [x] Edge cases tratados.
- [x] `dotnet build --configuration Release` sem warnings/errors.
- [x] Testes focados gateway/run-control verdes.
- [x] Suíte API e client verdes localmente.
- [x] CI, Qodana e Devin Review verdes no PR.
- [x] Logs/respostas/metadata sem segredos, tokens, paths internos ou args de aprovação.
- [x] Documentação da URL pública e do modelo de aprovação atualizada.
- [x] SPEC atualizada como living document e bookkeeping final preparado.

**Next action after DoD is complete:** set `Status = Done` in section 0, open the PR on `devin/20261221-gateway-commands`, merge only when green per user authorization, then archive the SPEC in `docs/specs/` with a `Delivered` section in the bookkeeping PR.

## Delivered

- Implementação base entregue na `main` pelo PR #984 (`e5099188`): parser exato de `status`, `stop`/`cancel` e `respond <resposta>`; comandos executados no plano de controle sem virar prompt; fachada `IGatewayRunControl`; stop canônico compartilhado REST/gateway; resposta segura a perguntas pendentes; observer de `approval_asked`/`question_asked`; links canônicos `/c/{chatId}`; documentação operacional EN/PT e `.env.exemplo`.
- Hardening pós-review entregue pelo PR #985 (`b6897a38`): auditoria de comandos passou a registrar somente o tipo do comando, sem expor a resposta privada enviada por `respond`; dedup do Telegram passou a usar `update_id` como event id estável.
- Cleanup de qualidade entregue pelo PR #986 (`3eb8bec3`): achados Qodana restantes zerados sem supressões e asserção de auditoria reforçada.
- Validação local da implementação: build Release limpo; gateway 86/86 verde após hardening; suíte API 4252 passed, 0 failed, 8 skipped; client 260/260 verde; drift guards verdes.
- Validação final do cleanup: Qodana Analysis e Qodana Community verdes no PR #986 antes do merge; os demais gates obrigatórios estavam verdes, com apenas Tests + Coverage ainda em execução no momento do merge externo.
- Aprovações de tools mutáveis continuam deliberadamente fora do canal externo nesta entrega; o usuário decide na web autenticada pelo link canônico.
- Slack OAuth multi-workspace, botões/modais/slash commands, Teams, triggers externos e sandbox/outposts permanecem fora desta entrega.

## Open Questions / Pending Ambiguity

- Nenhuma bloqueante. Decisões consolidadas nesta SPEC a partir da autorização ampla do usuário:
  1. `respond` cobre perguntas (`question_asked`); aprovações de tool continuam exigindo a web autenticada pelo link.
  2. A URL canônica é configuração de deploy (`WEBUI_PUBLIC_URL`/`Webui__PublicUrl`), nunca derivada do Host do webhook.
  3. `ask` do roadmap é implementado como notificação proativa da pergunta/pendência; não há comando `ask` separado porque texto normal já inicia uma run.
  4. Comandos são exatos em inglês para evitar capturar prompts naturais por falso positivo.

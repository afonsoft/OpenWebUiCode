# SPEC-20261220-acp-v1-completion

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `acp-v1-completion` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/20261220-acp-v1-completion` |
| Ticket | `[sem issue — implementação direta aprovada pelo usuário]` |
| Status | `Done` |

> Aprovação registrada na conversa: o usuário aprovou a implementação da roadmap (`Aprovado, pode implementar`) e depois escolheu explicitamente a direção (`Complete a v1 primeiro, depois contine com as demais itens.`). Esta SPEC consolida essa decisão sem bloquear a execução por uma nova rodada de aprovação.

## 1. User Story

**As a** usuário do OpenWebUiCode em um editor/cliente ACP
**I want** que o adaptador stdio implemente corretamente o contrato estável ACP v1
**So that** sessões, streaming, tool calls, permissões e cancelamento funcionem de forma interoperável sem expor capabilities falsas nem criar um segundo loop agêntico.

**Problem context:**
O host `src/OpenWebUI.Acp` já existe, mas hoje é um adaptador mínimo: processa stdin serialmente, trata `session/cancel` como ack sem cancelar nada, não demultiplexa respostas agent→client, traduz formatos SSE sintéticos que não são os eventos reais da run, não implementa `session/request_permission`, não suporta o baseline `resource_link`, e retorna `stopReason`/`error` fora do enum ACP. O backend OpenWebUiCode já possui o loop canônico, eventos duráveis, aprovações e cancelamento; o ACP deve apenas traduzir esse contrato.

## 2. Scope

**In scope:**
- Negociação explícita de protocolo ACP v1 em `initialize`, incluindo matriz de compatibilidade documentada.
- Demultiplexação JSON-RPC stdio de requests, notifications e responses newline-delimited.
- Execução assíncrona/concorrente de `session/prompt`, permitindo receber `session/cancel` e responses do cliente enquanto a run está ativa.
- Implementação obrigatória correta de `session/new`, `session/prompt`, `session/cancel` e `session/update`.
- Tradução dos eventos canônicos reais de run para `agent_message_chunk`, `agent_thought_chunk`, `tool_call`, `tool_call_update` e `plan`.
- Permission flow oficial `session/request_permission`, conectado ao endpoint existente `POST /api/v1/chats/{id}/runs/{runId}/approvals/{callId}`.
- Fail-closed para permissões: cancelamento, erro do cliente, EOF/transporte ou ausência de resposta efetiva nunca aprovam a tool.
- Cancelamento coerente: `session/cancel` interrompe a run backend e faz a request original `session/prompt` terminar com `stopReason: "cancelled"`.
- Baseline de prompt `text` + `resource_link`; uso opcional de `fs/read_text_file` quando o cliente anunciar essa capability.
- `session/close` como capability implementada para liberar estado do host e cancelar prompt ativo sem apagar o chat.
- `auth/status` como diagnóstico do estado da credencial de arranque (`OPENWEBUI_ACP_TOKEN`), sem fingir fluxo interativo de login.
- Golden contract tests de frames JSON-RPC e dos eventos SSE canônicos.
- Fallback de polling do backlog durável quando o attach SSE falhar ou morrer antes do estado terminal.

**Out of scope:**
- Transporte remoto Streamable HTTP/WebSocket para ACP.
- ACP v2.
- `session/list`, `session/resume`, `session/load`, `session/delete`, `session/options`, `session/set_mode`, `session/set_title` e configuração dinâmica de modos — não serão anunciados.
- Execução ou proxy de MCP servers arbitrários recebidos em `session/new`; listas não vazias falham explicitamente.
- Suporte a `image`, `audio` ou `resource` embedded em prompts — não serão anunciados.
- Fluxo interativo `authenticate`/logout/enrollment de credenciais; `OPENWEBUI_ACP_TOKEN` continua sendo credencial de arranque.
- Mudanças no loop agêntico, scheduler, executor, sandbox, outposts ou isolamento de containers.
- Mudanças em `.github/workflows/`.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):
A mudança fica concentrada no processo adaptador `src/OpenWebUI.Acp`. Ele continua consumindo o backend por `POST /api/v1/rpc` e endpoints HTTP de runs já existentes. Nenhum segundo loop agêntico será criado: o adaptador apenas inicia runs, consome eventos SSE/backlog, envia decisões de aprovação e pede stop. O backend permanece a fonte da verdade para persistência, aprovações, execução e terminal states.

**Arquitetura alvo:**
1. `Program.cs` lê stdin newline-delimited e delega cada frame ao host.
2. `AcpHost` demultiplexa frames:
   - request client→agent (`method` + `id`);
   - notification client→agent (`method` sem `id`);
   - response client→agent (`id` + `result`/`error`, sem `method`).
3. `session/prompt` inicia uma task de turno e retorna o controle ao loop stdin; a resposta JSON-RPC original é enviada somente ao fim do turno.
4. `AcpRunRelay` consome SSE real ou polling fallback e traduz payloads canônicos.
5. `approval_asked` gera request agent→client `session/request_permission`; a resposta do cliente completa um `TaskCompletionSource` pendente.
6. `session/cancel` cancela o estado do turno e chama o endpoint backend de stop; o prompt original responde `cancelled`.
7. EOF do stdin dispara shutdown best-effort: parar runs ativas antes de encerrar o processo.

**Files to read before implementing:**
- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `src/OpenWebUI.Acp/Program.cs`
- `src/OpenWebUI.Acp/AcpDispatch.cs`
- `src/OpenWebUI.Acp/AcpHost.cs`
- `src/OpenWebUI.Api/Endpoints/RpcEndpoints.cs`
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs`
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Application/Contracts/ChatRunContracts.cs`
- `src/OpenWebUI.Client/Services/ChatStreamService.cs` (parser de referência dos eventos reais)
- `tests/OpenWebUI.Api.Tests/AcpDispatchTests.cs`
- `tests/OpenWebUI.Api.Tests/AcpTests.cs`
- `tests/OpenWebUI.Api.Tests/Providers/StubHttp.cs`

**Files to create or modify:**
```text
.specs/SPEC-20261220-acp-v1-completion.md
src/OpenWebUI.Acp/Program.cs
src/OpenWebUI.Acp/AcpDispatch.cs
src/OpenWebUI.Acp/AcpHost.cs
src/OpenWebUI.Acp/AcpRunRelay.cs          # novo, se a separação reduzir acoplamento
src/OpenWebUI.Acp/AcpRunTranslation.cs    # novo, se a separação reduzir acoplamento
tests/OpenWebUI.Api.Tests/AcpDispatchTests.cs
tests/OpenWebUI.Api.Tests/AcpTests.cs            # removido: cobria apenas helper legado morto
tests/OpenWebUI.Api.Tests/AcpV1ContractTests.cs  # novo
```

## 4. Requirements

### RF-001: Version negotiation e capabilities honestas
- **Description:** `initialize` deve aceitar `protocolVersion` inteiro e responder `1` como única versão estável suportada. Se o cliente anunciar versão maior, o adaptador responde `1` e o cliente decide se continua. Ausência de `params` é tolerada como draft legado v1; tipo inválido é `-32602`.
- **Rules:** capabilities devem refletir somente o implementado; `loadSession=false`; `promptCapabilities.image/audio/embeddedContext=false`; `mcpCapabilities.http/sse=false`; `sessionCapabilities.close={}`; `auth.status={}`; `authMethods=[]`.
- **Input → Output:** request `initialize` → response `InitializeResponse` JSON-RPC v1.

**Compatibility matrix:**

| Entrada do cliente | Comportamento v1 |
| --- | --- |
| `protocolVersion: 1` | responde `protocolVersion: 1` |
| `protocolVersion > 1` | responde `protocolVersion: 1` (maior suportada) |
| `protocolVersion: 0` | responde `protocolVersion: 1` (maior suportada) |
| `params` ausente | tolerado como draft legado v1 |
| `protocolVersion` não inteiro/fora de uint16 | `-32602` |

### RF-002: Demultiplexação JSON-RPC correta
- **Description:** O adaptador deve distinguir requests, notifications e responses, inclusive ids string ou number.
- **Rules:** responses sem `method` completam requests pendentes agent→client; notifications desconhecidas são ignoradas; requests desconhecidas retornam `-32601`; linhas não-JSON retornam `-32700`; frames não-objeto retornam `-32600`.
- **Input → Output:** linha NDJSON → ação JSON-RPC apropriada, sem travar o loop stdin.

### RF-003: `session/new` v1
- **Description:** Criar uma sessão OpenWebUiCode a partir de `cwd` e `mcpServers`.
- **Rules:** `cwd` deve ser absoluto (POSIX, Windows drive ou UNC); `mcpServers` deve ser array; lista vazia é aceita; lista não vazia retorna `-32602` explicando que MCP dinâmico não é suportado. O chat criado vira o `sessionId` ACP. `cwd` é metadado local do host usado em título/diagnóstico, não um checkout arbitrário do cliente.
- **Input → Output:** `session/new` válido → `{ "sessionId": "<chatId>" }`.

### RF-004: Prompt baseline `text` + `resource_link`
- **Description:** `session/prompt` deve montar texto interno a partir de blocos `text` e `resource_link`.
- **Rules:** blocos `text` entram como texto; `resource_link` exige `name` e `uri`; para `file:`/caminho absoluto, o host tenta `fs/read_text_file` quando `clientCapabilities.fs.readTextFile=true`, com limite de linhas; falha/recusa dessa leitura degrada para referência textual ao URI e nunca é contornada por leitura local; sem essa capability pode ler arquivo local pequeno quando acessível. `image`, `audio` e `resource` retornam `-32602`. Prompt vazio retorna `-32602`.
- **Input → Output:** array `prompt` ACP → string de prompt interno `runs.start`.

### RF-005: Turno assíncrono e concorrência
- **Description:** `session/prompt` deve rodar em background para que o stdin continue processando cancelamento e responses.
- **Rules:** apenas um prompt ativo por sessão; segundo prompt retorna erro `-32002` (`session busy`); prompts de sessões diferentes podem coexistir; a resposta original só é enviada no terminal do turno. Como o ACP v1 não possui seletor de modelo, o adaptador preserva o campo legado top-level `model` quando presente; na ausência dele resolve o primeiro modelo efetivo do catálogo backend. `_meta` é reservado pelo protocolo e não pode ser canal implícito de seleção de modelo.
- **Input → Output:** request `session/prompt` → task de turno + response terminal `PromptResponse` ou erro JSON-RPC.

### RF-006: Tradução de eventos canônicos
- **Description:** O adaptador deve parsear o formato real SSE do backend (`event:` + `data:` e chunks OpenAI-compatíveis) e emitir updates ACP estruturados.
- **Rules:** `delta.content` → `agent_message_chunk`; reasoning → `agent_thought_chunk`; `tool_call` → `tool_call` com `status:"pending"`; `tool_result` → `tool_call_update` `completed`/`failed`; ao aprovar uma tool esperando permissão, emitir `in_progress`; `tasks` → `plan`; eventos desconhecidos são ignorados; terminal `status` não vira update inventado.
- **Input → Output:** linha SSE backend → notification `session/update` schema-compatible.

### RF-007: Permission flow oficial
- **Description:** `approval_asked` deve virar request agent→client `session/request_permission`.
- **Rules:** incluir `toolCallId`, `title`, `name`, `kind`, `status:"pending"` e `rawInput` quando parseável; opções `allow_once`/`reject_once` sempre, e `allow_always`/`reject_always` somente quando `canRemember=true` explicitamente; `selected` mapeia para `decision=approve|deny`, com `remember=true` para `*_always`; `optionId` desconhecido ou não oferecido é inválido e nunca aprova; outcome `cancelled`, erro do cliente ou cancelamento do turno mapeiam fail-closed para deny best-effort; timeout/ausência de resposta nunca aprova.
- **Input → Output:** `approval_asked` SSE → `session/request_permission` → POST approval backend → update `in_progress`/`failed`.

### RF-008: Cancelamento coerente
- **Description:** `session/cancel` é notification e não recebe response própria; ela cancela o turno ativo da sessão.
- **Rules:** chamar `POST /api/v1/chats/{id}/runs/{runId}/stop` assim que `runId` existir; cancelar esperas de permissão pendentes; enviar `$/cancel_request` best-effort para requests agent→client pendentes; a request original `session/prompt` deve terminar com `{ "stopReason": "cancelled" }` mesmo se operações internas lançarem exceção. `$/cancel_request` referenciando o id da request de prompt ativa tem o mesmo efeito.
- **Input → Output:** `session/cancel` → backend stop + response original `cancelled`.

### RF-009: Terminal states e erros
- **Description:** O motivo de término deve derivar dos estados reais da run, não de tipos sintéticos.
- **Rules:** `completed` → `stopReason:"end_turn"`; `stopped` → `stopReason:"cancelled"`; `failed` → response de erro JSON-RPC `-32603` com mensagem sanitizada; `interrupted` também é terminal de falha sanitizada, nunca `end_turn` nem loop infinito; `[DONE]` sem status terminal usa polling/`runs.get` para decidir; `stopReason:"error"` não pode ser emitido porque não pertence ao enum ACP.
- **Input → Output:** terminal backend → response `session/prompt` válida.

### RF-010: Fallback de polling durável
- **Description:** Se o stream SSE falhar ou terminar sem terminal, consumir `GET /api/v1/chats/{id}/runs/{runId}/events?lastSeq=N` até estado terminal.
- **Rules:** reutilizar o mesmo parser de payloads; usar `lastSeq` para evitar duplicatas; respeitar cancelamento; preservar `approval_asked` pendente retornado pelo polling.
- **Input → Output:** SSE indisponível → eventos duráveis traduzidos + terminal correto.

### RF-011: `session/close`
- **Description:** Implementar fechamento lógico da sessão ACP.
- **Rules:** cancela turno ativo e remove estado do host; não apaga chat/mensagens; retorna `{}`; sessão desconhecida retorna `-32602`; `sessionCapabilities.close={}` é anunciado.
- **Input → Output:** `session/close` → `{}` + cleanup/cancel best-effort.

### RF-012: Auth status sem fingir enrollment
- **Description:** Separar a credencial interna de arranque do protocolo ACP.
- **Rules:** `auth/status` retorna `authenticated` quando `OPENWEBUI_ACP_TOKEN` existe e `unauthenticated` quando ausente; `accounts=[]`; método é read-only; não anunciar `authenticate`/`logout`; requests de sessão sem token retornam `-32000` (`Authentication required`).
- **Input → Output:** `auth/status` → `{ "state": "authenticated|unauthenticated", "accounts": [] }`.

### RF-013: Shutdown fail-closed em EOF
- **Description:** EOF do stdin indica cliente desconectado e deve encerrar sessões ativas best-effort.
- **Rules:** parar runs ativas antes de sair; cancelar permissões pendentes; nunca tratar desconexão como aprovação; shutdown não pode pendurar o processo indefinidamente.
- **Input → Output:** EOF stdin → stops HTTP best-effort + encerramento.

### RF-014: Golden contract tests
- **Description:** Criar testes de contrato que fixem frames wire JSON-RPC essenciais.
- **Rules:** validar initialize, session/update de texto/thinking/tool/plan, permission request, cancel response e ausência de capabilities não implementadas; testes devem detectar drift de nomes `sessionUpdate`, enums e discriminatórios.
- **Input → Output:** fixtures/inputs sintéticos → JSON serializado comparável ao contrato.

**Business rules / invariants:**
- O backend é o único executor agêntico; o adaptador não implementa planner, tools, retry de modelo ou loop de execução.
- Nenhuma capability opcional ausente pode ser anunciada.
- Nenhum caminho de erro/cancelamento/desconexão pode virar aprovação.
- Não logar token, secrets ou conteúdo sensível de approval args além do preview já higienizado pelo backend.
- `session/cancel` nunca tem response JSON-RPC própria por ser notification.

## 5. API Contract (if applicable)

O adaptador consome contratos internos existentes; nenhum endpoint backend novo é exigido.

**Endpoint:** `POST /api/v1/rpc`
**Auth:** `Bearer ${OPENWEBUI_ACP_TOKEN}`

Uso:
- `chats.create` — cria chat/sessão.
- `runs.start` — inicia run.
- `runs.get` — consulta terminal fallback.

**Endpoint:** `GET /api/v1/chats/{id}/runs/{runId}/stream`
**Auth:** `Bearer ${OPENWEBUI_ACP_TOKEN}`
Uso: attach SSE com replay e eventos vivos.

**Endpoint:** `GET /api/v1/chats/{id}/runs/{runId}/events?lastSeq=N`
**Auth:** `Bearer ${OPENWEBUI_ACP_TOKEN}`
Uso: polling fallback durável.

**Endpoint:** `POST /api/v1/chats/{id}/runs/{runId}/stop`
**Auth:** `Bearer ${OPENWEBUI_ACP_TOKEN}`
Uso: cancelamento da run.

**Endpoint:** `POST /api/v1/chats/{id}/runs/{runId}/approvals/{callId}`
**Auth:** `Bearer ${OPENWEBUI_ACP_TOKEN}`

**Request:**
```json
{ "decision": "approve|deny", "remember": false }
```

**Expected errors:** `401` credencial inválida; `404` sessão/run/call inexistente; erro HTTP vira erro JSON-RPC ou deny fail-closed conforme o caminho.

## 6. Acceptance Criteria

- [x] **Given** um cliente que envia `initialize` com `protocolVersion=1` **when** o host responde **then** o resultado contém `protocolVersion=1`, `loadSession=false`, `sessionCapabilities.close={}`, `auth.status={}` e não contém capabilities de list/resume/load.
- [x] **Given** um cliente que envia `initialize` com `protocolVersion=2` **when** o host responde **then** o resultado contém `protocolVersion=1` e nenhuma exceção derruba o processo.
- [x] **Given** um frame response sem `method` com id de `session/request_permission` pendente **when** o host processa **then** a espera da permissão é completada e nenhum `-32601` é emitido.
- [x] **Given** um `session/prompt` ativo **when** chega `session/cancel` **then** o backend recebe POST stop e a response original contém somente `stopReason:"cancelled"`.
- [x] **Given** um SSE OpenAI com `delta.content` e reasoning **when** o relay traduz **then** o cliente recebe `agent_message_chunk` e `agent_thought_chunk` com textos correspondentes.
- [x] **Given** eventos reais `tool_call`/`tool_result` **when** o relay traduz **then** o cliente recebe `tool_call` e `tool_call_update` com enums `pending`/`in_progress`/`completed`/`failed` válidos.
- [x] **Given** `approval_asked` com `canRemember=true` **when** o relay traduz **then** o cliente recebe `session/request_permission` com quatro opções na ordem allow/reject once/always definida pelo adaptador.
- [x] **Given** outcome `selected` com `allow_always` **when** o host decide **then** o backend recebe `decision:"approve"` e `remember:true`.
- [x] **Given** outcome `selected` com `optionId` desconhecido ou não oferecido **when** o host decide **then** o backend recebe deny best-effort; nunca approve.
- [x] **Given** outcome `cancelled`, erro do cliente ou cancelamento do turno **when** o host decide **then** o backend recebe deny best-effort ou a run é interrompida; nunca approve.
- [x] **Given** SSE com run `failed` ou payload `{"error":...}` **when** o turno termina **then** a response JSON-RPC é erro `-32603` e não existe `stopReason:"error"`.
- [x] **Given** SSE indisponível mas backlog durável terminal **when** o relay faz polling **then** os eventos são traduzidos sem duplicar seq e o terminal correto é retornado.
- [x] **Given** prompt com `resource_link` de arquivo e client capability fs **when** o host monta o prompt **then** chama `fs/read_text_file` e inclui conteúdo retornado no prompt interno.
- [x] **Given** prompt com bloco `image` **when** o host valida **then** responde `-32602` porque a capability não foi anunciada.
- [x] **Given** `session/new` com `mcpServers` não vazio **when** o host valida **then** responde `-32602` explicando a limitação.
- [x] **Given** EOF do stdin com run ativa **when** o host encerra **then** chama stop backend best-effort antes de terminar.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| id string | response `{"id":"x","result":...}` | completa pending corretamente |
| notification desconhecida | sem `id` | ignora sem erro |
| request desconhecida | com `id` | `-32601` |
| linha inválida | texto não-JSON | `-32700` e loop continua |
| segundo prompt na mesma sessão | prompt ativo | `-32002` |
| cancel antes de `runId` | `session/cancel` imediato | marca cancelamento; não inicia ou para assim que houver run |
| argsPreview truncado | JSON inválido | omite `rawInput` ou usa string sem quebrar frame |
| reasoning em formato alternativo | `reasoning_content`/`reasoning_details` | vira `agent_thought_chunk` |
| `resource_link` inacessível | arquivo ausente | inclui referência ao URI, sem falhar o prompt |
| token ausente | `session/new` | `-32000` |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery:** confirmar schema oficial v1 e formatos reais SSE/backend já lidos; registrar decisões de escopo nesta SPEC.
- [x] **T2 — Red golden tests:** escrever testes falhando para initialize/capabilities, demux, extraction resource_link, translation SSE, cancellation e permission mapping.
- [x] **T3 — Implement JSON-RPC core:** demultiplexação, stdout gate, pending outbound requests, erro padronizado e lifecycle de shutdown.
- [x] **T4 — Implement session lifecycle:** initialize, auth/status, session/new, session/close e validações.
- [x] **T5 — Implement prompt turn assíncrono:** prompt builder, resource links/fs client, início da run e controle de sessão ocupada.
- [x] **T6 — Implement run relay:** parser SSE real, polling fallback, terminal states e traduções ACP.
- [x] **T7 — Implement permission bridge:** request/outcome mapping, decisões backend, cancelamento fail-closed.
- [x] **T8 — Implement cancellation/shutdown:** session/cancel, `$/cancel_request`, stop backend, EOF best-effort.
- [x] **T9 — Verification:** rodar testes focados, corrigir regressões, build Release e suíte relevante completa.
- [x] **T10 — Done + PR:** completar DoD, marcar SPEC `Done`, commit/push e abrir PR.

**7.1 Validation strategy by type/stack**

.NET: testes unitários/integrados NUnit para regras de protocolo e fluxo; build Release limpo; cobertura não pode cair de forma material. Testes golden de contrato devem falhar antes da implementação (TDD). Não há mudança visual WASM; drift guards do client não são esperados, salvo alteração incidental.

## 8. Organization Guardrails (mandatory when provided)

- **Branches:** nunca commitar direto em `main`; trabalho na branch `devin/20261220-acp-v1-completion` e merge apenas via PR.
- **Workflows:** não modificar `.github/workflows/`.
- **Registries:** não adicionar dependência de registry público nova; preferir `System.*`/biblioteca padrão.
- **API headers:** backend interno continua com Bearer token existente; não inventar esquema novo.
- **Security:** não logar token/segredos; não persistir credenciais; não commitar `.env`/SQLite; permission flow fail-closed.
- **Scope:** não implementar v2, remote transport, sandbox/outposts, MCP dinâmico ou capabilities opcionais não anunciadas.
- **Architecture:** sem lógica agêntica no adaptador; adapters translate events, backend owns execution.

## 9. Definition of Done

- [x] All requirements (section 4) implemented.
- [x] All acceptance criteria (section 6) covered by passing tests or equivalent validation evidence for the stack (section 7.1).
- [x] Edge cases handled.
- [x] Build, lint and tests pass locally; focused ACP tests green and full relevant .NET test suite green.
- [x] Guardrails in section 8 respected.
- [x] Logs contain no PII/tokens; errors use generic JSON-RPC/backend error format.
- [x] SPEC atualizada com evidências de entrega antes do PR.

**Next action after DoD is complete:** set `Status = Done` in section 0 and open the PR on branch `devin/20261220-acp-v1-completion`.

## Delivered

- Implementação entregue na branch `devin/20261220-acp-v1-completion` cobrindo RF-001…RF-014: contrato ACP v1 stdio, lifecycle de sessões, prompt assíncrono, tradução canônica de eventos, permission bridge fail-closed, cancelamento/shutdown, resource links/fs, auth/status, close e polling fallback; mergeada na `main` pelo PR #961 (`ee586e3f`).
- `dotnet build OpenWebUI.slnx --configuration Release --no-restore`: verde, 0 warnings e 0 erros.
- `dotnet test tests/OpenWebUI.Api.Tests --configuration Release --no-build --filter 'FullyQualifiedName~Acp'`: verde na revisão final — 82 passed, 0 failed, 0 skipped, incluindo os testes adicionais de ramificação do tradutor.
- Suíte completa Release da API com o código de produção final: verde — 4110 passed, 0 failed, 8 skipped, 4118 total, duração 31m55s. Depois dela apenas testes de cobertura do tradutor foram acrescentados; nenhum arquivo de produção mudou.
- Cobertura filtrada dos testes ACP após os testes adicionais: `open-webui-acp` com 88,4% de linhas e 78,2% de branches no relatório local Cobertura.
- Drift guards executados: `check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py`, `check-spec-status.py` e `scripts/check-env-drift.sh` verdes.
- Documentação EN/PT atualizada com baseline ACP v1, capabilities honestas, semântica de modelo, limitações explícitas e ausência de transporte remoto/v2/MCP dinâmico.

## Open Questions / Pending Ambiguity

- Nenhuma bloqueante. Limitações explícitas: MCP dinâmico, session/list/resume/load e enrollment interativo de auth ficam fora deste incremento por serem opcionais ou exigirem arquitetura separada.

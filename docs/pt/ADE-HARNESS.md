# ADE / Harness — Agentic Development Environment

> 🇺🇸 [English version](../en/ADE-HARNESS.md)

Este fork opera como um **ADE (Agentic Development Environment)** — *The AI
Orchestrator*: runs executam no servidor independente do cliente, são
extensíveis por seams documentados e controláveis por múltiplas superfícies
(web, headless, JSON-RPC, ACP, MCP, terminal, webhooks). Inspirado em
`deepseek-ai/deepseek-harness` (kernel de plugins + event seams) e
`afonsoft/agent-harness` (terminal multiplexado + MCP server + attention).

Implementado por `SPEC-20261021-harness-seams` (seams + superfícies + webhooks
+ teams) e `SPEC-20261022-ade-surfaces` (terminal ADE + MCP + attention).

## 1. Execução em background (server-side)

- `ChatRunDispatcher` processa filas no servidor — fechar a aba não mata a run.
- Snapshots + eventos duráveis (`RunEventWriter`) permitem replay ao reabrir
  de qualquer dispositivo (`GET /api/v1/chats/{id}/runs/{runId}/stream?lastSeq=`).
- Sweeper retoma runs `Running`/`Queued` órfãs após restart
  (`ChatRuns:ResumeStaleSeconds`, default 60s).
- Web push avisa quando a run termina com o app fechado
  (`WebPushChatRunNotifier`).

## 2. Event seams — `IAgentRunObserver` + `IRunInterceptor`

Dois pontos de extensão internos, ambos via DI:

```csharp
// Read-only: recebe cada evento da run sem poder mutá-la.
// Observer lento/falho é isolado com timeout (5s) + LogWarning — nunca aborta a run.
public interface IAgentRunObserver
{
    Task OnRunEventAsync(AgentRunEvent e, CancellationToken ct);
}

// Waterfall ordenado em pontos de decisão (pre-step, tool.call).
// Pode vetar; veto vira evento durável interceptor_veto.
public interface IRunInterceptor
{
    int Order { get; }
    Task<InterceptionResult> OnEventAsync(
        InterceptionContext ctx, CancellationToken ct);
}
```

- Tipos de evento: `run.started`, `run.completed`, `run.failed`,
  `run.stopped`, `run.steer`, `interceptor.veto`, `step_started`,
  `step_finished`, `tool_call`, `tool_result`, `messages_added`,
  `content_delta`, `phase`, `note`, `snapshot`, `run_state`,
  `structured_output`, `structured_output_error`,
  `output_truncation_continued`, `output_truncation_exhausted`.
- `run_state` é a trilha aditiva das transições persistidas do estado
  coarse (`queued`, `running`, `paused`, `completed`, `failed`, `stopped`,
  `interrupted`). O payload é apenas `from`, `to`, `actor`, `reason` e
  `correlationId`; `actor` é `system` ou `user` e `reason` usa snake_case
  controlado (`user_pause`, `user_resume`, `user_stop`, `dispatcher_claim`,
  `dispatcher_queue_full`, `dispatcher_failure`, `watchdog_orphan`,
  `watchdog_unresponsive`, `executor_preflight_failure`, `executor_failure`,
  `executor_completed`, `executor_stopped`, `resume_snapshot_corrupted`,
  `dev_pipeline_stall_replace`, `delegate_bind_failure`,
  `structured_retry_queue_full`). A escrita é
  best-effort depois da mutação vencedora — não é transacional com ela — e
  nunca carrega texto de erro, prompt, output, arguments, comando, URL,
  conteúdo de arquivo, path bruto ou secrets.
- Payloads passam pelo `SecretScrubber` — observers nunca veem secrets.
- Built-ins: `TelemetryObserver` (logs/metrics), `AttentionObserver`
  (inbox persistido), `RepeatToolGuard` (veta a 3ª tool call idêntica
  consecutiva — proteção contra loop de tool).

## 2.1 Validação central de arguments

Depois do reparo determinístico de JSON e do protocolo de schema-load de
tools deferidas, o executor valida os arguments efetivos contra o schema
anunciado da tool antes de policy, permissões, aprovações ou execução. A
validação cobre builtins, MCP, HTTP e python com schema utilizável; builtins
usam a mesma normalização bounded de arguments double-encoded da execução.
Uma violação vira `tool_result` estruturado retryable (`validationError`,
`reason=tool_arguments_invalid`) sem executar a tool, sem consumir aprovação
e sem ecoar raw arguments, comandos, conteúdo de arquivos ou secrets.
Malformed JSON residual também falha fechado nessa fronteira, sem detalhes
de parser que possam vazar fragmentos de input.

O inventário de builtins de produção é coberto por testes executáveis de
contrato: nomes registrados devem ser únicos, provider-safe e snake_case,
descrições são não vazias e bounded, schemas de parâmetros são objetos
parseáveis, tiers de aprovação declarados devem concordar com a política
efetiva e schemas tipados devem rejeitar probes locais de tipo incompatível.
Boundaries controlados com tools fake também cobrem bounding central de
output e metadata segura de erro sem executar tools de produção nem efeitos
externos.

## 2.2 Costura normalizada de finish/malformed

Providers continuam expondo o motivo terminal bruto (`finish_reason`,
`stop_reason`, `done_reason`, `finishReason` ou `status`) em
`ProviderCompletion.FinishReason`. A decisão interna do loop usa a classificação
aditiva `FinishKind`: `none`, `stop`, `length`, `tool_calls`,
`content_filter`, `cancelled`, `error` ou `unknown`. O mapeamento é exato e
documentado para os providers já implementados; tokens desconhecidos nunca
viram `length` por substring e não disparam continuação automática. O valor
bruto permanece preservado para diagnóstico/compatibilidade.

`ProviderToolCall.ParseKind` classifica a call somente por fatos estruturais:
`valid`, `invalid_json`, `output_truncated` ou `missing_name`. Truncamento de
output domina JSON inválido porque arguments cortados não são semanticamente
completos; arguments vazios seguem a compatibilidade histórica com `{}`. Essa
classificação é enum segura e nunca carrega arguments, conteúdo, prompt,
comando, URL, path bruto ou secrets. Nesta fatia ela é a costura de parser —
não altera repair, stream intervention, schema validation, dispatch,
aprovações ou o tratamento atual de fragmentos sem nome filtrados pelos
adapters.

## 2.3 Envelope aditivo de `tool_result`

Runs desacopladas adicionam `runtime` ao payload estruturado de cada
`tool_result` sem remover campos legados. O envelope inicial
(`schemaVersion=1`) contém `invocationId` canônico no formato `inv-` seguido
de 32 caracteres hexadecimais minúsculos, `tool`, `status` mínimo
(`success`, `error` ou `denied`), `wallTimeMs` de execução (sem espera de
gate/aprovação) e `output` com `chars`/`bytes` UTF-8 do texto final visível
ao modelo. A identidade canônica é atribuída pelo pipeline antes de gate,
repair e execução, permanece estável em retries internos e é única mesmo
quando provider id, nome e arguments se repetem em chamadas paralelas. O
`callId` externo do SSE e o id bruto da `tool_call` continuam inalterados;
quando o id do provider é seguro (não vazio, no máximo 128 caracteres e
somente minúsculas/dígitos/hífen/underscore), ele aparece apenas como
`runtime.providerCallId` aditivo. Tools builtins recebem esses dois campos
somente num snapshot imutável por invocation de `BuiltinToolContext`; o
contexto base da run permanece sem identidade de invocation e não é mutado.
Eventos históricos anteriores a essa fatia podem ter `runtime.invocationId`
igual ao id do provider; para replay/correlação legada, o `callId` externo
continua sendo a chave compatível. O envelope nunca copia output, arguments,
comandos, conteúdo de arquivos ou secrets — apenas contadores,
identificadores e metadata de truncamento já comprovada.

`output.truncated` é tri-state: `true` quando o transporte/runtime comprova
corte, `false` quando comprova que não houve corte e `null` com
`truncationKnown=false` quando a implementação ainda não sabe. Consumidores
não devem tratar `null` como false. Estado da migração
por produtor (auditoria 2026-12-27): MCP, python/HTTP e as tools de file/search
declaram truncamento comprovado end-to-end; builtins com política central de output
emitem `false` explícito quando nada cortou; `debug_session` declara
`truncated`/`originalOutputChars` quando o cap de 4000 chars do texto do modelo
dispara. Resíduos conhecidos sem declaração própria: cap de elementos do DOM em
`browser_observe`/`browser_act` (ocr_text em 2000 chars) e o `.Take(80)` de
variáveis por frame no `debug_session` — cobertos indiretamente pelo cap de texto
quando afetam o output visível. Quando presentes no metadata legado,
`outputHandle`, `totalLines` e `totalBytes` também são espelhados em
`runtime.output`; valores legados `outputPath` continuam espelhados apenas
em payloads históricos preexistentes; `originalChars` aparece quando o tamanho original antes do
corte é conhecido. Resultados primitivos/arrays são preservados em `value`
porque o envelope exige um objeto. A flag `agentRuntime.unifiedEnvelope`
(global ou `u:{userId}:agentRuntime.unifiedEnvelope`) vem habilitada por
default e pode ser desligada para rollback sem deploy; eventos antigos sem
`runtime` continuam válidos.

Quando uma classificação de erro já foi comprovada por metadata estruturada
legada, `runtime.error` contém somente `code` e `retryable`; ele nunca copia a
mensagem legível, arguments, comandos, URLs, output ou secrets. A validação
central de arguments mapeia `validationError`/`reason` para
`runtime.error.code`, incluindo `tool_arguments_invalid`. Falhas locais do
executor também classificam `tool_not_found`, `missing_execution_context`,
`unknown_builtin_tool`, `mcp_server_missing`, `tool_upstream_error`,
`tool_timeout` ou `tool_cancelled` quando essa causa exata foi comprovada.
Falhas MCP/python comprovadas classificam `mcp_server_disabled`,
`tool_arguments_invalid`, `mcp_tool_error`, `mcp_protocol_error`,
`python_interpreter_missing`, `python_tool_error` ou `python_invalid_result`;
`tool_upstream_error` e `tool_timeout` também cobrem transporte/timeout MCP ou
Python. Negações de aprovação com proveniência comprovada classificam
`approval_denied` (rejeição explícita do dono ou sibling rejection, não
retryable), `approval_timeout` (timeout aguardando decisão, retryable),
`approval_cancelled` (cancelamento da run/approval, não retryable) e
`approval_conflict` (pendência duplicada, não retryable). A negação
determinística do preset `allow-readonly` classifica `permission_preset_denied`,
não retryable. Gates com causa comprovada classificam
`hook_denied` (bloqueio/ask de hook `PreToolUse`, não retryable),
`interceptor_denied` (veto de interceptor `tool.call`, não retryable),
`admin_policy_denied` (hard deny de admin policy, não retryable),
`permission_mode_denied` (ruleset do modo agente, não retryable),
`permission_rule_denied` (regra ordenada deny do usuário, não retryable),
`external_directory_denied` (boundary externo deny, não retryable),
`saved_approval_denied` (aprovação salva permanente deny, não retryable),
`tool_override_denied` (override persistente por ferramenta deny, não retryable),
`smart_permission_denied` (verdict comprovado deny do juiz smart, não retryable)
e `pr_review_scope_denied` (confinamento automatizado de PR review, não
retryable). Recusas de política/segurança de builtins com causa comprovada
classificam `ssrf_guard_denied` (host privado/loopback no SSRF guard),
`redirect_limit_denied` (limite de redirects), `invalid_redirect_denied`
(destino de redirect inválido), `tls_downgrade_denied` (redirect HTTPS para
HTTP), `shell_command_denied` (verdict proibido do classifier de comandos),
`secret_path_denied` (git secret-staging guard), `protected_branch_denied`
(branch protegida), `delivery_action_denied` (ação fora da façade de entrega)
ou `custom_validation_command_denied` (override de validação desabilitado),
todas não retryable para a mesma invocation. Recusas de builtins sem causa
comprovada e denials de sandbox/autonomous que ainda não carregam reason codes
comprovados omitem `runtime.error` intencionalmente, em vez de inventar uma
classificação.

Quando o token da run cancela invocações já em voo, o loop drena apenas o grupo
corrente antes de propagar o cancelamento: cada invocação escalonada recebe seu
próprio outcome terminal, inclusive uma invocation que ainda aguardava o cap de
paralelismo; calls de grupos posteriores nunca recebem outcomes fabricados. O
outcome de cancelamento é não retryable, usa `errorCode=tool_cancelled` e, com o
envelope unificado ativo, `runtime.status=cancelled`; a publicação desse outcome
terminal usa uma fronteira tolerante ao token já cancelado e depois a run
continua encerrando por cancelamento. A telemetria OTel preserva outcome
`cancelled` no span da tool (as métricas normalizam para o bucket controlado
`stopped`). Essa metadata permanece estrutural: não copia mensagem de exceção,
arguments, comando, URL, output, path bruto ou secrets.

Blocos MCP de `tools/call` são normalizados antes de virar texto visível ao
modelo: texto permanece texto; imagem/áudio e blobs embutidos viram
placeholders compactos com tipo/MIME/contagem de bytes decodificados; resources
embutidos de texto contribuem seu texto; `resource_link` preserva o URI porque
ele é necessário para um `read_resource` posterior; blocos futuros ou
desconhecidos viram placeholders apenas por tipo. Nenhum base64, data bytes ou
JSON bruto de bloco não textual é exposto ao modelo. O resultado estruturado
também recebe um objeto aditivo `mcp` com inventário bounded dos primeiros 64
blocos (`type`, `mimeType` quando conhecido e tamanhos/contagens), mais
`contentBlocksOmitted` para o restante. `structuredContent` é preservado
exatamente quando serializa até 16 KiB; acima disso aparecem somente
`structuredContentChars` e `structuredContentOmitted=true`. Esse inventário
nunca copia texto, base64/data bytes, URIs, nomes/descriptions de resources,
arguments ou secrets.
`tools/call`/`read_resource` MCP, tools python e responses HTTP genéricas
compõem primeiro o texto final completo. Quando o executor tem
`ToolOutputService` e o escopo dono da execução, esse texto passa pelo
orçamento central de linhas/bytes antes de ficar visível ao modelo; assim,
outputs acima de 4.000 caracteres mas dentro do budget central chegam
completos, e overflows podem ser recuperados pelo handle central. O cap
legado de 4.000 caracteres permanece somente como fallback de compatibilidade
quando o serviço central ou o owner scope está ausente; nesse fallback o corte
é exatamente contabilizado e nenhum handle é fabricado. Erros de policy,
transporte, timeout ou anteriores à execução continuam explicitamente não
truncados. `file_read`, `file_grep`, `file_glob` e `file_list` expõem
`truncated` estrutural para
paginação ou caps de entradas/matches; leituras em lote agregam o truncamento
dos itens na raiz. Esses outputs semanticamente parciais ainda passam pelo
orçamento central de linhas/bytes, porque truncamento estrutural significa
dados omitidos — não prova de que o texto retornado já está limitado por
tamanho. O marcador aditivo `partialResult=true` identifica esse contrato
internamente; ele não carrega conteúdo nem altera autorização ou o texto
legado.

Quando o orçamento central de linhas/bytes corta output, o marcador e o
metadata estruturado expõem um `outputHandle` opaco (`tool-output://` seguido
de 32 caracteres hexadecimais minúsculos), nunca um path absoluto. Um sidecar
mínimo de ownership vincula o artefato ao usuário dono, chat quando conhecido,
run, tool, criação e expiração; ele nunca armazena conteúdo do output,
arguments, comandos, URLs ou secrets. `file_read` resolve o handle somente
para o usuário dono e, quando há escopo de chat, no mesmo chat; uma run
posterior no mesmo chat pode continuar o output. Paths absolutos históricos
sob o diretório gerenciado continuam legíveis durante a retenção de sete dias,
e a limpeza remove cada artefato junto com seu sidecar de ownership.

`shell_exec` (persistente e one-shot) segue o mesmo contrato central de
recovery quando `ToolOutputService` está disponível: a camada de shell captura
stdout/stderr completos da invocation e o orçamento central pode gravá-los num
handle com escopo do dono. O cap legado de 16 KiB do shell permanece apenas
quando esse serviço central de recovery está indisponível. O artefato durável representa o output
bruto do shell após o scrub de secrets; a compressão do token-optimizer pode
encurtar o texto visível ao modelo, mas não pode apagar o handle de recovery
nem a contabilidade do tamanho original. Resultados de shell também expõem
telemetria aditiva de auditoria/correlação: `shellMode` (`persistent` ou
`one-shot`), `shellWallTimeMs` não negativo no nível do comando e, somente
em sessões persistentes, `sessionId` opaco estável, `chunkId` único e
`chunkSequence` monotônica dentro da geração viva do shell. Esses
identificadores nunca embutem user/chat/run/workspace ou nome da sessão em
claro. A projeção aditiva `runtime.shell` copia apenas esses escalares
seguros; ela é metadata de replay/auditoria, não uma API interativa de PTY
ou de continuação de output. `shell_exec`, `code_interpreter` e
`fetch_url` também propagam metadata aditivo `originalOutputChars` quando seu
output é cortado. `lsp_symbols` e
`lsp_workspace_symbols` sondam um item adicional internamente; assim,
exatamente 50 símbolos reportam `truncated=false`, enquanto 51 ou mais
reportam `truncated=true` retornando apenas 50. As tools posicionais de LSP
(`lsp_definition`, `lsp_references`, `lsp_implementation` e
`lsp_type_definition`) expõem `count`/`truncated` com a mesma prova de item
adicional; `lsp_diagnostics` expõe `count`, `total` e `truncated` a partir
dos diagnostics conhecidos. `job_output` usa o tamanho do log conhecido
antes de aplicar `tail_chars`: uma cauda exata reporta `truncated=false`,
um log maior reporta `truncated=true` com `originalOutputChars`, e a
compressão do token optimizer não apaga essa contabilidade ao remover as
reticências iniciais. `read_archive` informa `count`/`total`/`truncated`
na listagem de entradas e `truncated`/`originalBytes`/`capBytes` ao extrair
um membro; os tamanhos desse reader são bytes do arquivo compactado, não
caracteres Unicode do texto decodificado. `read_sqlite` informa
`count`/`total`/`truncated` na listagem de tabelas e, em SELECTs,
`rows`/`rowTruncated`, `columns`/`totalColumns`/`columnTruncated` e o
`truncated` agregado quando linhas ou colunas foram omitidas. `read_pdf`
informa `pageTruncated` quando há páginas após a janela retornada,
`charTruncated` quando o cap de 64 KiB corta o texto extraído, o `truncated`
agregado e `partialResult=true` porque toda chamada bem-sucedida é
explicitamente parcial. `gh_pulls`
sonda um PR adicional na API do GitHub e retorna no máximo 30, reportando
`count`/`truncated` exatos para a primeira página; `gh_view` reporta
`truncated`/`originalBodyChars` quando o corpo do PR excede 4.000 caracteres;
`gh_diff` preserva seu `truncated` existente e todos os três carregam
`partialResult=true` por serem semanticamente parciais. `run_result` informa
`partialResult=true` e contabilidade exata de `truncated` para o texto da run
filha limitado em 6.000 caracteres: exatamente 6.000 caracteres não é
truncamento, enquanto uma conclusão legada maior, JSON estruturado canônico
válido ou output original inválido permissivo reporta `originalOutputChars`.
Falhas strict de validação, runs running/pendentes e runs failed não inventam
truncamento positivo; um payload `structured_output` válido permanece completo.
`delegate_task` com `wait=true` aplica a mesma contabilidade ao conteúdo da run
filha retornado sincronamente sob o mesmo cap; falhas strict de validação, runs
failed e respostas de timeout/running igualmente omitem truncamento positivo
inventado.
Esses contadores são apenas metadata numérica: não expõem output de comando, URLs, conteúdo de arquivos, símbolos, diagnostics
ou secrets, e não mudam o texto visível ao modelo nem nenhum cap existente.


## 2.4 Structured output em nível de run

`POST /api/v1/chats/{chatId}/messages` aceita os campos camelCase opcionais
`outputSchema` (um objeto JSON Schema) e `schemaMode` (`permissive`, default,
ou `strict`). `schemaMode` sem schema, modo não suportado, schema acima de
16.384 caracteres canônicos, profundidade maior que 32 níveis, `$ref`
remotas/externas, referências não locais ou keywords de schema não suportadas
são rejeitados com HTTP 400 e `error_code=output_schema_invalid` antes de
mutar a mensagem do usuário ou a run. Runs sem schema mantêm inalterado o
caminho legado de prosa.

Quando um contrato é aceito, o executor adiciona uma instrução interna oculta
de system e campos internos de execução ignorados pelo JSON ao request efetivo
do provider; a mensagem persistida do usuário não é reescrita. A negociação do
provider ocorre depois da resolução de conexão/modelo e dos overlays de
variant/body. Um schema compatível pode ser enforced nativamente assim:

- OpenAI-compatible chat completions: modo schema emite
  `response_format.type="json_schema"` com nome fixo `run_output` e
  `strict=true`; modo objeto emite `{"type":"json_object"}`.
- Anthropic Messages: modo schema emite `output_config.format` com
  `type="json_schema"` e o schema, usando a nova `anthropic-version` documentada
  apenas em requests estruturados; modo objeto não é suportado.
- Gemini generateContent: modo schema emite
  `generationConfig.responseMimeType="application/json"` mais `responseSchema`;
  modo objeto emite apenas o MIME type JSON. Gemini Interactions usa o objeto
  top-level documentado `response_format` e omite `schema` no modo objeto.
- Ollama native chat: modo schema passa o objeto schema em `format`; modo objeto
  passa `format="json"`. Conexões hosted diretas `ollama.com` e ids `:cloud` são
  exceções de transporte e degradam para validação local.

O modo schema é conservador: a raiz precisa ser objeto, e recursos sem suporte
como `oneOf`, `nullable`, `default`, examples, `additionalProperties` com valor
objeto, raiz não-objeto ou requisitos de fechamento incompatíveis com o provider
degradam explicitamente. O modo JSON-object é mais fraco: só pede JSON ao
provider e é reportado separadamente do modo schema. Um contrato de run vence
chaves manuais conflitantes de `response_format`/`format`, campos de resposta
Gemini, `output_config` Anthropic e overlays; sem contrato de run, o passthrough
existente permanece inalterado.

A capability é resolvida pelo `ModelExecutionProfileResolver`: o kv do operador
`models:execution-profiles` vence, depois fatos reportados pelo provider já
disponíveis, catálogo embutido curado, inferência conservadora e unknown. O
catálogo é intencionalmente restrito: famílias OpenAI atuais com schema, famílias
OpenAI antigas com JSON-object, famílias Anthropic Claude, famílias Gemini e
famílias Ollama locais são anotadas apenas conforme documentado nesta fatia;
ausência desconhecida ou sem suporte significa fallback local. Operadores podem
restringir ou ampliar um modelo explicitamente, por exemplo
`"ollama:qwen3*":{"structuredOutput":"provider-native-json-object"}` ou
`"proxy:*":{"structuredOutput":"local-validation-only"}`. `capabilitySource`
identifica a camada que contribuiu especificamente o modo de structured output;
fatos reportados não relacionados não rotulam de novo a proveniência de
catálogo/override. Nenhum probe vivo é executado.

A validação local continua autoritativa em todos os modos. Respostas finais
válidas são emitidas como `structured_output` durável/vivo adjacente ao terminal
antes do status/done final, com `output` parseado, `schemaMode` e `corrected`;
o conteúdo final normal continua sendo a resposta bruta do modelo. A metadata
do evento mantém `validationMode="local"` e reporta um valor exato de
`providerMode`: `provider_native_json_schema`, `provider_native_json_object` ou
`local_fallback`, além de `negotiationReason` e `capabilitySource` estruturais e
seguros. JSON do schema, prompts, texto de output, payloads de provider,
credenciais, URLs e conteúdo do usuário nunca são copiados para esses campos.

Em modo `strict`, uma primeira resposta inválida dispara no máximo uma
completion corretiva silenciosa e não-streaming dentro da mesma run, sem tools
anunciadas ou executadas e sem repetir efeitos colaterais de tools. O request de
correção preserva os campos internos de structured output, então enforcement
nativo também se aplica à correção quando suportado. Uma correção válida vira a
resposta final e reporta `corrected=true`. Se a primeira resposta permanecer
inválida em modo `permissive`, ou a correção strict ainda não validar, a run
ainda completa como prosa e emite `structured_output_error` em vez de falhar a
run inteira. Payloads de erro carregam apenas diagnostics estruturais bounded e
nunca copiam a resposta em prosa, prompts, arguments de tools, comandos, URLs
ou secrets.

## 2.5 Perfis de execução de modelo e modo de cache

`ModelExecutionProfileResolver` é a costura tipada aditiva para fatos de
execução de provider/modelo. A resolução é somente local, aceita overrides
parciais do operador em `models:execution-profiles` e preserva provenance
(`override`, `reported`, `catalog`, `inferred` ou `unknown`) sem probes de
rede. Os modos serializados de cache são `unknown`, `disabled`,
`client-controlled` e `provider-managed`; modos de structured output agora
dirigem a negociação conservadora provider-native, com validação local ainda
autoritativa. Reasoning effort agora é normalizado comportamentalmente antes
da serialização no provider.

O comportamento de cache permanece ligado: `client-controlled` permite os
markers de cache Anthropic existentes, enquanto `provider-managed`/`disabled`
proíbem e também pulam warming. Se o modo permanecer `unknown`, a heurística
legada por substring de URL OmniRoute continua apenas como fallback de
migração. Lookups de `model#variant` usam o id base do modelo, e diagnostics
não copiam URLs com credenciais, API keys, prompts, payloads ou secrets.

`reasoning_effort` canônico é capability-aware: valores inválidos,
desconhecidos ou não suportados são omitidos com telemetria debug segura;
valores positivos não suportados degradam para o nível suportado mais próximo
abaixo, salvo quando o kv `models:reasoning-exact-only` é true. A serialização
reusa os knobs nativos existentes (`reasoning_effort` para providers
OpenAI-compatible, budgets de thinking da Anthropic, budget/level de thinking
do Gemini e `think` do Ollama). Os budgets baseline canônicos são
low/medium/high/xhigh/max = 1024/2048/4096/8192/16384 tokens. A separação já
existente entre reasoning em stream e conteúdo final permanece inalterada.

## 3. Contribuidores de system prompt — `ISystemPromptContributor`

A montagem do system prompt saiu do método monolítico para contributors
ordenados por DI (`Order`). Os blocos originais viraram contributors
`BaseAgentContributor`, `AlwaysAllowContributor`, `CustomModelContributor`,
persona, memória, tools, workspace, diretivas de modo etc. — a ordem efetiva
é byte-idêntica à anterior (golden test), então adicionar contexto novo é
registrar um contributor sem tocar no pipeline.

## 4. Superfícies de controle

### 4.1 Headless one-shot

```bash
dotnet run --project src/OpenWebUI.Api -- --headless \
  --user-email admin@local --prompt "resuma o README" [--model m] [--chat-id c]
```

- Executa a run no servidor e sai; stdout em **JSON-lines**
  (`JsonLinesRunObserver`) — um evento por linha.
- Exit codes: `0` sucesso, `2` erro de uso/usuário, `1` falha da run.

### 4.2 JSON-RPC 2.0 — `POST /api/v1/rpc`

```jsonc
{ "jsonrpc": "2.0", "id": 1, "method": "runs.start",
  "params": { "chatId": "...", "content": "oi" } }
```

- Métodos: `chats.create`, `runs.start`, `runs.get`.
- Erros padrão: `-32700` parse, `-32600` request inválido, `-32601` método
  desconhecido, `-32602` params inválidos, `-32000` erro de domínio.
- Mesma auth Bearer dos endpoints REST.

### 4.3 ACP — `src/OpenWebUI.Acp` (Agent Client Protocol)

Host **stdio** para editores (Zed e similares) implementando o baseline
estável do ACP v1: `initialize` negocia protocolo versão 1 e capabilities
honestas, `session/new` cria um chat, `session/prompt` inicia uma run
destacada, `session/cancel`/`session/close` interrompem trabalho em modo
fail-closed e eventos duráveis da run viram notifications `session/update`.
Aprovações de tools sensíveis usam o round-trip oficial
`session/request_permission`; timeout, desconexão ou erro do cliente nunca
aprovam. Perguntas canônicas da run (`question_asked` do `ask_user`, saída
de plano e elicitation MCP) trafegam pelo mesmo round-trip quando são
single-select com opções — a escolha volta como `decision=approve` +
`message` no endpoint canônico. Formas que o ACP v1 não representa
(multi-pergunta, multi-seleção, texto livre) degradam em nota visível
apontando a UI web — nunca viram permissão fabricada nem resposta
inventada. Auto-aprovações por regra lembrada/preset emitem nota de
transparência na tool call. Eventos machine-internos (`decision_auto`,
`mode`, `checkpoint`, `combo`, `steer`, `changes`) são intencionalmente
não encaminhados: não têm representação no ACP v1 e o status final já
carrega os resultados visíveis. Bearer via `OPENWEBUI_ACP_TOKEN`, URL via `OPENWEBUI_URL`. O ACP v1
não tem seletor padrão de modelo: o campo legado top-level `model` é
respeitado quando presente; caso contrário, usa-se o
primeiro modelo efetivo do catálogo backend. `_meta` nunca é interpretado
como canal de seleção de modelo. MCP dinâmico, session resume/list/load e
transportes remotos ACP não são anunciados intencionalmente.

### 4.4 MCP — `src/OpenWebUI.Mcp` (Model Context Protocol)

Servidor MCP **stdio** — expõe o produto como ferramenta para agentes
externos (Claude Code, OpenCode):

| Tool | Ação |
|---|---|
| `chats.list` / `chats.create` | lista / cria chats |
| `runs.start` / `runs.status` / `runs.stop` | controla runs |
| `teams.status` | roster/tasks de um team |
| `attention.list` | inbox de atenção unificado |

```bash
export OPENWEBUI_URL=http://localhost:8080
export OPENWEBUI_API_KEY=sk-...   # obrigatória — fail-closed sem ela
dotnet run --project src/OpenWebUI.Mcp
```

## 5. Webhooks v2 — `POST /api/v1/hooks/{token}`

Extensão do `AutomationHook` existente:

- `Provider`: `generic` (`X-Event-Type`/`X-Delivery-Id`) ou `github`
  (`X-GitHub-Event`/`X-GitHub-Delivery`).
- `Secret`: HMAC-SHA256 em `X-Hub-Signature-256`, verificação timing-safe;
  hooks sem secret continuam aceitos (marcados `unsigned` na auditoria).
  Novos signing secrets enviados na criação do hook ficam somente no vault
  server-only referenciados por `SecretRef`; a coluna plaintext permanece
  apenas como fallback de rollout para linhas legadas ainda não migradas. O
  backfill de startup copia plaintext legado para o vault criptografado,
  verifica a cópia, limpa a coluna e é idempotente. A verificação inbound
  resolve `SecretRef` pelo broker server-side, então o signing secret nunca
  entra em processos do agente nem é retornado por APIs. Excluir o hook
  também remove a entrada server-only correspondente do vault.
- `EventsJson`: filtro de eventos — fora da lista vira delivery `filtered`.
- `PromptTemplate`: `{{path.dotted}}` renderizado sobre o payload JSON.
  O conteúdo de prompt renderizado ou legado é mascarado contra o signing
  secret resolvido antes de persistir, então payloads que ecoem essa
  credencial não a propagam para o contexto do modelo.
- Binding opcional de repo/persona/mode para a run disparada.
- `AutomationHookDelivery`: auditoria por delivery (`accepted`/`rejected`/
  `filtered`) + idempotência — mesmo delivery id devolve a run original.
- Payload limitado a 256 KiB (413 acima). Auditoria em
  `GET /api/v1/hooks/{id}/deliveries`.


### 5.1 Triggers first-class de Jira, Linear e PagerDuty

`provider` também pode ser `jira`, `linear` ou `pagerduty`. Esses providers
exigem signing secret na criação; não há fallback unsigned. Novos secrets são
write-only na API e ficam em entradas criptografadas server-only do vault,
referenciadas por `SecretRef`.

| Provider | Header de assinatura | Chaves de evento/delivery | Template padrão |
|---|---|---|---|
| `jira` | `X-Hub-Signature: sha256=<hex HMAC-SHA256>` | `webhookEvent` + `X-Atlassian-Webhook-Identifier` | `jira.issue.default` |
| `linear` | `Linear-Signature: <hex HMAC-SHA256>` | `Linear-Event`/`action` + `Linear-Delivery` | `linear.issue.default` |
| `pagerduty` | `X-PagerDuty-Signature: v1=<hex>, v1=<hex>` | `event.event_type` + `event.id` | `pagerduty.incident.default` |

Todos os HMACs são calculados sobre o corpo UTF-8 bruto exato e comparados em
tempo constante. Payloads Linear com `webhookTimestamp` são rejeitados quando
o timestamp tem mais de cinco minutos de atraso ou está no futuro. PagerDuty
aceita qualquer entrada `v1=` correspondente, permitindo rotação de secret.

Setup operacional: gere um signing secret aleatório, crie o hook com o JSON
abaixo, copie a URL retornada para a configuração de webhook do provider e cole
o mesmo secret somente nesse provider. PagerDuty pode sobrepor múltiplas
assinaturas `v1=` durante a rotação no provider. Como esta fatia não adiciona
endpoint de update de hook, trocar o secret armazenado exige criar um hook
substituto e atualizar a configuração do webhook no provider; operadores nunca
leem de volta o valor armazenado no OpenWebUiCode.

Exemplo de criação:

```json
{
  "name": "linear issue triage",
  "provider": "linear",
  "secret": "<webhook-signing-secret>",
  "events": ["Issue"],
  "templateKey": "linear.issue.default",
  "filters": {
    "action": { "in": ["create", "update"] },
    "data.team.key": { "eq": "ENG" },
    "data.assignee.displayName": { "exists": true },
    "data.title": { "contains": "bug" }
  },
  "chatId": null
}
```

`templateKey` seleciona um template builtin versionado. As chaves `*.default`
são aliases estáveis das implementações `*.v1` atuais; chaves v1 explícitas
(`jira.issue.v1`, `linear.issue.v1`, `pagerduty.incident.v1`) também são
aceitas. Os templates leem
somente campos whitelisted, envolvem cada valor externo como
`<untrusted_input>`, truncam strings longas e nunca incluem o payload inteiro.
Um `promptTemplate` customizado pode substituí-los, mas é mutuamente exclusivo
com `templateKey`, limitado a 4000 caracteres e continua sujeito a wrapping de
proveniência, caps de renderização e redaction do signing secret.

`filters` são caminhos pontilhados do payload, allowlisted por provider, e
avaliados antes de criar a run. Operadores suportados: `eq`, `in`, `contains`
(comparação ordinal de strings) e `exists`; todos os campos combinam com AND.
Uma delivery fora do filtro vira auditoria `filtered` com razão genérica e não
cria run. O payload completo nunca é persistido na auditoria.

### 5.2 Pipeline automatizada de PR review

Um `AutomationHook` pode optar por `pipeline: "pr-review"` com
`provider: "github"`. Isso cria um chat dedicado e aceita apenas eventos
GitHub `pull_request` (`opened`, `synchronize`, `reopened`) no `owner/repo`
configurado, com interseção opcional por labels. `modelId` é obrigatório;
templates customizados de prompt, persona e modo são rejeitados para que o
repositório revisado não consiga redefinir a pipeline. `securityReview` é um
booleano opcional com default `false`, válido apenas nesta pipeline.

Deliveries aceitas enfileiram o `review-orchestrator` embedded canônico no
dispatcher durável normal, com tools somente leitura, limites estritos de
delegação e binding workspace leve/em scratch (`gh_view`/`gh_diff` são a fonte
da verdade; não há checkout do PR na v1). As tools GitHub de leitura ficam
confinadas ao número do PR que disparou o hook, inclusive nas lentes delegadas,
e a delegação não pode trocar o repositório/clone URL do webhook. Bindings
leves em scratch são recriados após arquivamento em vez de cair na raiz do
workspace, para que conteúdo malicioso do diff não pivoteie a review para
outros PRs ou arquivos. Ao terminar, `PrReviewRunNotifier`
busca o diff independentemente, calcula SHA-256, faz parse de exatamente um
objeto JSON estrito, faz upsert versionado do RunArtifact com chave
`pr-review:{hookId}:{prNumber}` e cria/atualiza um único comentário-resumo por
hook/PR usando marcador estável. Marcadores existentes só são confiáveis
quando assinados pelo login do token GitHub efetivo; runs mais novas vencem
updates antigos, e falhas de modelo, parse e GitHub permanecem auditáveis nos metadados do
artifact. Texto do modelo é normalizado, escapado e tem URLs HTTP(S) removidas
antes da publicação inline. A review automatizada nunca escreve arquivos, executa shell, faz push/merge,
aprova ou solicita mudanças. `inlineComments` é um segundo booleano opcional
com default `false`, válido apenas nesta pipeline. Quando habilitado, a
publicação terminal valida os campos estruturados do finding (`path`, `line`,
`side`, `severity`, `confidence`, `title`, `body`, `fingerprint`) contra os
patches de arquivos do PR retornados pelo GitHub antes de publicar qualquer
comentário. Somente findings de severidade high/medium com confidence high são
elegíveis; os caps determinísticos usam por default 10 comentários por review e
3 por arquivo, e os campos opcionais `inlineMaxPerReview`/`inlineMaxPerFile` do
hook ficam limitados aos tetos seguros de 20 por review e 3 por arquivo.
Findings válidos são publicados em uma única Pull Request Review formal cujo
evento é sempre `COMMENT`, cada corpo carrega
um fingerprint estável com escopo calculado no servidor, fingerprints já
publicados não são duplicados, e posições inválidas, patches binários/truncados
ou falhas da API do GitHub degradam para o caminho auditável de summary-only
sem apagar o artifact. O comentário-resumo permanece nos dois modos.

A leitura dos arquivos do PR é paginada em até dez páginas de 100 arquivos
(teto defensivo de 1000). O patch textual unificado continua limitado a
16 KiB, mas esse corte não interrompe o inventário estruturado usado na
validação inline; quando um teto pode deixar conteúdo de fora, a resposta
marca o diff como truncado e a cobertura permanece declarada como parcial.

Hooks `pr-review` já existentes podem substituir essa configuração sem recriar
o webhook por `PUT /api/v1/hooks/{id}/inline-comments` (autenticado e restrito
ao dono). O body exige `inlineComments` explícito e pode informar
`inlineMaxPerReview`/`inlineMaxPerFile`; hooks fora de GitHub/pr-review, caps
fora dos tetos ou config incompleta retornam 400 sem escrita parcial, e
desabilitar limpa os caps persistidos.

Quando `securityReview` está habilitado, a mesma run raiz de review delega o
`security-review-orchestrator` embedded canônico para uma passagem adicional
em depth `standard` e integra os achados verificados ao mesmo objeto JSON
estrito. O toolset da run pai vira a menor união read-only necessária aos dois
orquestradores (incluindo consulta web read-only para verificação concreta de
supply-chain), sem alterar delegação, strict tools ou confinamento de
repositório/PR. Continua existindo apenas uma chave de artifact e um
comentário-resumo; ambos auditam `securityReview`, e a metadata do artifact
conta findings `security-*` quando o output estruturado existe. Se a
instalação estiver corrompida e o agente embedded de segurança faltar, a
delivery falha de forma auditável em vez de cair em override de projeto.

A régua versionada de qualidade fica em
`evals/datasets/pr-review-security.v1.jsonl` (8 casos sintéticos cobrindo true
positives, false positives proibidos, prompt injection, schema JSON, cobertura
truncada e trajetória read-only), além dos cenários comportamentais em
`evals/scenarios/pr-review-*.eval.json` e
`evals/scenarios/security-review-*.eval.json`. Os cenários mock rodam via
`tools/run_agent_evals.py`; o JSONL é insumo para avaliações com modelo real
aprovadas pelo dono e nunca é executado automaticamente por CI ou webhooks.
Os passos de import/run estão em `evals/README.md`.

### 5.2 Messaging gateway — comandos Slack/Teams/Telegram

O messaging gateway aceita comandos de controle exatos somente depois da
verificação de assinatura, dedup e pareamento do peer. `status` reporta a run
ativa/mais recente; `stop`/`cancel` usam a mesma semântica canônica de stop do
endpoint REST; `respond <resposta>` resolve apenas uma `question_asked`
pendente pelo gate canônico de aprovações. Aprovações de tools mutáveis nunca
são aprovadas inline — o reply externo orienta o dono a decidir na web UI
autenticada.

Runs criadas pelo gateway carregam o destino externo em `MetaJson.gateway`.
Quando emitem `approval_asked` ou `question_asked`, o observer de atenção do
gateway envia uma notificação sanitizada para o mesmo chat/thread externo;
argumentos, paths, stack traces e internals não são encaminhados. Configure
`WEBUI_PUBLIC_URL` (ou `Webui__PublicUrl`) com uma URL base HTTP(S) absoluta,
sem user-info/query/fragment, para incluir o link canônico `/c/{chatId}`.
Configuração ausente/inválida apenas omite o link.
O setup de Teams usa o mesmo fluxo em Settings → Gateway. Registre um bot do
Bot Framework com Microsoft App ID, adicione o canal Microsoft Teams a esse
bot, copie o client secret gerado e configure o messaging endpoint como a URL
de webhook mostrada pelo OpenWebUI. Em
Settings, escolha `teams` e informe Microsoft App ID, tenant id (ou
`botframework.com` no registro multi-tenant) e client secret. O client secret
e o bundle de credenciais ficam criptografados no vault server-side como
entradas server-only e nunca são retornados pela API nem injetados em
processos do agente; apenas o Microsoft App ID público é reutilizado como
audience do JWT inbound. Teams v1 é somente texto: conversas pessoais são
aceitas diretamente, enquanto canal/grupo exigem menção ao bot. Replies e
notificações de atenção usam o `serviceUrl` da Activity recebida e preservam
a thread raiz quando presente.


## 6. Agent teams

Sem entidade Team — a hierarquia de chats existente é o roster:

- `Chat.TeamId` = id do chat raiz; `TeamRole` = `leader` | `member`.
- `delegate_task` com `"team": true` materializa o team na raiz
  (`EnsureRootTeamAsync`, idempotente); `"resume_chat_id"` retoma um
  membro existente em vez de criar chat novo.
- `TeamTask` — task list compartilhada durável (`pending`/`in_progress`/`done`).
- Tools: `team_task` (create/claim/complete), `team_message` (mensagem
  durável para membro ocioso vira `ChatMessage` + notificação),
  `team_status` (roster + tasks + runs ativas).
- Inbox = steer/queue já existente; status em `GET /api/v1/chats/{id}/team`.
- `TeamService.ResolveTeamIdAsync` sobe `ParentChatId` para chats legados
  sem coluna.

## 7. Terminal ADE

- `POST /api/v1/terminal/sessions` aceita `chatId`, `runId`, `workdir` —
  resolução: workdir explícito (contido em `data/`) → worktree isolado da
  run → workspace bindado do chat → workspace default do usuário.
- `GET /api/v1/terminal/sessions?chatId=` filtra por chat.
- **`/ws/terminal`** multiplexa N sessões numa conexão: frames
  `{op, sid, ...}` com `attach`/`detach`/`input`/`resize`/`create`/`kill`;
  respostas `sessions`/`output`/`exit`/`created`/`error`. Disconnect só
  desanexa — sessões sobrevivem para reattach (scrollback 64 KiB).
- Endpoint legado `/ws/terminal/{id}` continua funcionando.
- Aba **Terminal** na view do chat abre sessão bindada ao worktree da
  conversa.
- Delete de chat mata PTYs bindadas **antes** de remover diretórios.

## 8. Inbox de atenção

Une duas fontes numa badge só:

- **Persistidos** (`UserAttention`): `run:{id}` (`run_completed`/`run_failed`
  via `AttentionObserver`), `term:{id}` (PTY encerrado espontaneamente —
  kill/reap/delete não gera item).
- **Sintéticos**: `chat:{id}` (`approval`) — chats com run esperando
  decisão, vindos do `ChatRunApprovals` em memória.

```
GET  /api/v1/attention            → lista fundida (aprovações primeiro)
POST /api/v1/attention/{key}/seen → dispensa item persistido (404 se ausente)
GET  /api/v1/chats/attention/count → aprovações + persistidos (badge)
```

- Upsert por `(UserId, Key)` — rearmar a mesma origem não duplica.
- Delete de chat limpa os itens ligados a ele.
- Escrita do observer usa scope DI independente — nunca flusha o
  `DbContext` compartilhado da run.

## 9. Limpeza de workspace no delete de chat

Ordem garantida em `ChatEndpoints.ReleaseChatDiskAsync`:

1. `TerminalSessionManager.KillForChatAsync` — PTYs antes de remover diretórios.
2. Worktrees isolados por run — `git worktree remove --force` + `prune`
   (fallback para remoção direta se o git falhar).
3. `CheckpointService.DeleteForWorkdir` — repos e manifests de checkpoint
   de cada workdir.
4. `WorkspaceRepoService.ReleaseChatWorkspaceAsync` — binding + diretório
   principal (repo base preservado até os worktrees saírem).

Mesma rotina no delete-all. Diretórios presos por lock ficam para o sweeper
de retenção (best-effort).

## 10. Documentação de arquitetura bilíngue

Arquitetura viva tem pares canônicos em `docs/pt/architecture/` e
`docs/en/architecture/`. Novas ADRs, documentos de design e fontes Mermaid
devem ser criados/atualizados nos dois idiomas antes do merge; tradução não é
redecisão arquitetural. Os caminhos legados `docs/architecture/*.md` são
redirects de compatibilidade e não devem receber conteúdo substantivo. O
artifact archify `runtime-architecture.html/json` é uma visão visual auxiliar
mantida em pt-BR; o conteúdo substantivo precisa existir no Markdown bilíngue.
Antes de PRs documentais, rode `python3 tools/check-docs-parity.py`.

O checker também inventaria `.specs/SPEC-*.md` e `docs/specs/SPEC-*.md` e falha
quando uma SPEC terminal é citada como pendente/roadmap/planejada em documento
vivo. Relatórios históricos e SPECs arquivadas ficam fora do scan; blueprints
`docs/sdd/specs/spec-*.md` em `Draft` não podem ser apresentados como aprovados
ou executáveis. Use `python3 tools/check-docs-parity.py --warn-only` para exibir
também alertas heurísticos de baixa confiança; achados strict continuam falhando.
Ao alterar o checker, rode
`python3 -m unittest discover -s tests/tools -p 'test_*.py'`.

Índice: [architecture/README.md](architecture/README.md) ·
[versão en-US](../en/architecture/README.md).

## Referência rápida

| Superfície | Detalhe |
|---|---|
| Observer | `IAgentRunObserver` via DI (scoped) |
| Interceptor | `IRunInterceptor` (`Order`, veto) |
| Tool result | envelope aditivo `runtime` (`agentRuntime.unifiedEnvelope`) |
| Prompt | `ISystemPromptContributor` (`Order`) |
| Headless | `--headless --user-email --prompt` |
| RPC | `POST /api/v1/rpc` |
| ACP | binário `open-webui-acp` (stdio) |
| MCP | `dotnet run --project src/OpenWebUI.Mcp` |
| Webhook | `POST /api/v1/hooks/{token}` + `X-Hub-Signature-256` |
| Team | `GET /api/v1/chats/{id}/team` |
| Terminal | `/ws/terminal` (mux) · `/ws/terminal/{id}` (legado) |
| Attention | `GET /api/v1/attention` · `POST /{key}/seen` |

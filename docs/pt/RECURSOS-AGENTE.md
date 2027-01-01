# Recursos de agente — guia detalhado

> 🇺🇸 [English version](../en/AGENT-FEATURES.md)

Tudo abaixo é **camada aditiva** sobre a paridade com o upstream: nenhuma rota
nem o core de gateway foi reestruturado. Cada item lista a superfície
(tool/endpoint/UI), o comportamento e onde aparece na tela.

## 0. Camada de confiabilidade do loop de codificação

O hardening recente focou o loop interno de codificação, e não apenas a adição de novas tools:

- **Sessões shell persistentes** — o `shell_exec` foreground reutiliza um shell por
  run/workspace/sessão, preservando `cd`, exports, funções e ativação de virtualenv.
  O runtime rastreia o cwd efetivo com `/bin/pwd`, invalida variantes de ambiente quando
  segredos mudam, não remove sessões ocupadas durante eviction/cleanup, preserva início e
  fim de saídas grandes, valida sintaxe antes do `eval`, usa protocolo de conclusão resistente
  a colisões, monta um `/dev` mínimo em shells sandboxed e mascara senhas de sudo em saída/traces.
- **Sessões de debugger DAP** — `debug_session` fala Debug Adapter Protocol com breakpoints
  iniciais enviados antes de `configurationDone`, cursor incremental de stdout/stderr,
  respeito a `threadId`, estado running correto após `continue`, erros estruturados com scrub,
  ambiente allowlisted para adapters, cap ownership-aware e cleanup do adapter quando a
  inicialização é cancelada.
- **SCM loop v2** — a automação estruturada de SCM sincroniza trabalho protegido com segurança,
  detecta conflitos, divide changesets grandes e aplica políticas Git no cwd efetivo do shell,
  não apenas no workspace inicial.
- **Kernel persistente de eval** — o kernel de eval mantém um processo Python supervisionado
  entre chamadas, captura stdout/stderr por protocolo NDJSON, faz snapshot de processos filhos
  para cleanup e registra falhas best-effort de cleanup em vez de engolir exceções.
- **Monitor de eventos scoped** — `event_monitor` (feature flag `EventMonitor:Enabled`, off
  por padrão) observa linhas de stdout de um comando shell como observações estruturadas
  limitadas: cada monitor tem dono (run/chat/user), deadline com teto absoluto de 10min,
  caps de memória (evento/buffer/total) com marcador explícito de descarte, e morre
  automaticamente no fim da run. Conteúdo é não-confiável — scrubbed como saída de shell e
  nunca interpretado como instrução. Exec-tier com a mesma classificação de risco do
  `shell_exec`, herdando as mesmas políticas pré-execução (secret-file-guard do git e
  branches protegidas). Com a sandbox ativa, o start é recusado fail-closed: monitores
  são processos host de vida longa sem confinamento streaming, então exigem exclusão
  explícita em `Sandbox:ExcludedTools` (execução host reconhecida pelo operador).
  Fontes WebSocket seguem fora do escopo.
- **Correção determinística durante stream** — texto parcial ou malformado de patch/tool pode
  ser corrigido durante o streaming sem esperar uma falha de pós-processamento.
- **Tools deferidas com reemissão bounded** — quando o índice `BuiltinTools:Deferred`
  está ativo, uma chamada direta a uma tool ainda deferida não executa nem pede aprovação.
  Se os arguments forem JSON válido, o runtime carrega o schema já permitido na run e
  devolve `tool_result.result` com `retryToolCall=true`/`schemaLoaded=true` para o modelo
  reemitir a mesma chamada; a reemissão segue o pipeline normal. Arguments inválidos para
  o schema retornam `validationError=true` sem executar, e JSON malformado continua
  fail-closed no caminho de correção já existente.
- **Edição ancorada por hashline** — edições de arquivo podem ancorar em hashes estáveis de linha
  e snapshots, reduzindo aplicação destrutiva quando o conteúdo ao redor sofreu drift.
- **Envelope aditivo de tool results** — `tool_result.result` em runs desacopladas carrega
  `runtime` versionado com `invocationId` correlacionado, status mínimo, tempo de execução e
  contadores de output. `output.truncated` é tri-state (`null` significa desconhecido, nunca
  false), e nenhum conteúdo de output/arguments é copiado para essa telemetria. A flag
  `agentRuntime.unifiedEnvelope` permite rollback sem deploy.
- **Structured output em nível de run** — o endpoint interno de enqueue aceita
  `outputSchema`/`schemaMode` opcionais; respostas válidas emitem `structured_output`
  adjacente ao terminal, respostas inválidas best-effort emitem
  `structured_output_error` e o modo `strict` executa no máximo uma correção silenciosa
  sem tools. Schemas compatíveis agora negociam controles nativos documentados de
  schema/objeto quando disponíveis, enquanto validação local continua autoritativa e
  casos incompatíveis/sem suporte degradam honestamente para `local_fallback`; veja
  [ADE/Harness](ADE-HARNESS.md#24-structured-output-em-nível-de-run).
- **Otimização de tokens** — o RTK reescreve comandos `shell_exec` suportados depois do
  gate de aprovação/risco, e o Caveman comprime saídas grandes de shell em foreground/background
  com handle CCR recuperável. Admin → Configurações → Features tem toggles master, RTK e
  Caveman; variáveis `TOKEN_OPTIMIZATION_*` substituem os valores persistidos e
  `RTK_DISABLED=1` é escape hatch de emergência. A recuperação exige que o CCR do
  Caveman mantenha localmente a saída original comprimida (`/data/caveman-ccr.db`
  no Docker); proteja esse banco como transcripts do agente ou desligue o toggle
  do Caveman quando essa retenção não for aceitável.
  `caveman retrieve`/`caveman tools retrieve` e `rtk recall` são tratados como
  recuperação somente leitura, pulam o rewrite do RTK e nunca têm suas saídas
  recomprimidas, preservando a recuperação byte-exata do conteúdo comprimido dentro dos limites de saída já
  existentes. O banco local de analytics de comandos do RTK (`/data/rtk.db` no
  Docker) e o recall byte-faithful (`/data/rtk-recall.db`) exigem a mesma
  proteção. O recall do RTK é interno ao binário e pode reter saída bruta antes
  do scrub do harness; desligue o toggle RTK quando essa retenção não for
  aceitável.

## 1. `delegate_task` — sub-agentes e sessões paralelas

Cria um **chat** filho mais uma **run** server-side.

```jsonc
// argumentos da tool
{
  "prompt": "Escreva hello-api.txt contendo exatamente: api",
  "wait": false,              // false → retorna { childRunId, childChatId } na hora
  "repo": "owner/outro-repo", // opcional — vincula o filho a outro repo
  "persona": "reviewer",      // opcional — Skill do workspace como system prompt
  "model": "m/fast",           // opcional — modelo só deste dispatch
  "effort": "high",            // opcional — low|medium|high|xhigh|max
  "merge": false               // opcional — merge da worktree ao terminar
}
```

- `wait:false` → assíncrono: o resultado é colhido depois via `builtin:run_result`.
- `model` direto vence a herança do pai e o `model` não travado de um agente
  declarativo apenas na nova run. Refs simples e refs compostas válidas
  (`fusion:`, `chain:`, `adaptive:`) são aceitas; whitespace/control,
  `role:` e refs com mais de 256 chars falham antes de criar chat/run.
- `effort` normaliza maiúsculas/minúsculas e vira `model#effort` somente
  quando a metadata de uma entry ativa owner/public acessível pelo usuário —
  incluindo aliases — declara a capability. O valor é rejeitado em refs
  compostas, conflita com um `#variant` diferente já presente e não se aplica
  a `agent:"ext:*"`.
- Overrides também valem para `resume_chat_id` e continuação de sidekick
  persistente. A run filha registra `delegationOverrides` de forma aditiva
  no `MetaJson`; budget/tier, acesso e resolução de variant continuam sendo
  aplicados pelo executor existente. Custos/tiers de refs `model#variant` ou
  alias resolvem a metadata do modelo base. Refs compostas usam
  conservadoramente o maior rate de input e o maior rate de output entre as
  folhas, independentemente, enquanto o usage não registra a folha efetiva
  por step, e cada folha passa pelo limite de tier herdado antes do provider.
- Profundidade limitada a **3** (`MaxDepth`), medida pela cadeia `ParentRunId`.
- O filho herda repo/branch do pai mas ganha a **própria worktree de chat**
  (`workspaces/{user}/worktrees/{owner}__{repo}/{childChatId}`, materializada
  sob demanda) — workers paralelos nunca escrevem no mesmo checkout.
- O filho herda o **binding de repo por chat** do pai, a menos que `repo` sobrescreva.

### Matriz formal de isolamento/herança

`delegate_task` consome uma matriz central imutável e grava apenas metadata
estrutural em `ChatRun.MetaJson.subagentIsolation` — nunca prompt,
transcript, argumentos livres, comandos, URLs, outputs de tools ou secrets.

| Perfil | Contexto | Tools/workspace/runtime | Recursão/estado |
| --- | --- | --- | --- |
| `fresh` | somente prompt/contexto explícito | interseção das tools do pai com a allowlist do agente; workspace/worktree do filho; mesmo runtime server-side e escopo de secrets do dono | pode delegar dentro do teto de profundidade 3 |
| `fork` | transcript do pai filtrado, sem output de tools nem notas efêmeras | mesma herança restritiva de tools, workspace, runtime e secrets | não pode criar outro fork |
| `fork-background` | igual a `fork` | igual a `fork`, com constraints de execução em background | não pode criar outro fork; default `wait=false` |
| `persistent` | identidade/memória estável somente no escopo do pai/team | mesma herança restritiva em uma run filha retomável | reutiliza o sidekick por `sidekick_id`, sem memória global |
| `external` | somente contexto serializado explícito | CLI externo usa o workdir como cwd, sem sandbox adicional de OS nesta fatia; não herda tools internas nem transcript oculto | executa fora do ledger de modelo/custo da run filha |
| `team` | overlay explícito de roster/inbox/tarefas | usa a política do spawn subjacente | não compartilha transcript implicitamente |

![delegate_task criando duas filhas em paralelo](../screenshots/delegate-parallel.png)

## 2. Hierarquia de sessões/runs

- Schema: `Chat.ParentChatId`, `ChatRun.ParentRunId`.
- API: `GET /api/v1/chats/{id}/children` → chats filhos + `lastRunStatus`.
- Sidebar: expansor "Subtarefas" aninha os filhos sob o pai com badge `delegado`;
  o header do filho linka de volta pro **Chat pai**.

![árvore de sessões expandida](../screenshots/chat-hierarchy.png)

Quando uma run filha chega a status terminal, o dispatcher anexa um marcador no
chat **pai** — `Subtarefa concluída (completed): … — run {id}. Resultado
completo via builtin:run_result.` — e a próxima rodada do pai já vê o desfecho
em contexto.

![marcadores de conclusão no pai](../screenshots/parent-notify.png)

### Controle de lifecycle de subagentes

`builtin:subagent_manage` é o plano de controle normalizado para runs filhas
já delegadas. Ele não cria novos subagentes; opera apenas sobre runs existentes
que sejam descendentes diretas/transitivas da run chamadora ou membros
explícitos do mesmo team.

- Operações: `list`, `status`, `message`, `cancel` e `resume`.
- `list`/`status` são leituras estruturais bounded (até 50 itens) e passam por
  um gate read-only estreito; eles nunca retornam prompt, transcript,
  argumentos, comando, URL ou resultado parcial/completo.
- `message` entrega input por `ChatRunSteer` em runs ativas (`steer` quando
  running, `queue` quando queued/paused) ou mensagem durável bounded em run
  interrupted; runs terminais não recebem mensagem e o resultado nunca ecoa o
  conteúdo enviado.
- `cancel` reutiliza a semântica canônica de stop; `resume` reutiliza a
  máquina canônica de pausa/resume e não ressuscita runs terminais.
- Mutações seguem o pipeline normal de aprovação e não alteram tools,
  permissões, modelo, isolamento, escopo ou composição de team do filho.
- Quando uma run pai termina como `failed` ou `stopped`, o dispatcher estaciona
  filhas ativas diretas como `paused` com evento durável de ator/razão. Uma
  completion normal não estaciona filhas background intencionalmente
  desacopladas por `delegate_task(wait:false)`.
- Telemetria `subagent_lifecycle` é aditiva e estrutural: operação, outcome,
  ids estáveis, ator e razão — nunca conteúdo da mensagem nem output de tools.

## 3. Revisão antes do merge (pipeline de worktree)

Como cada sub-run vive na sua worktree, a revisão é explícita:

- `builtin:worktree_diff` — diff da worktree do filho contra a branch base.
- `builtin:worktree_merge` — merge da branch da worktree de volta (e limpa a
  worktree depois).
- `delegate_task` com `auto_merge:true` pula a revisão e mergeia no sucesso.

Worktrees órfãs são podadas no boot e diariamente (retenção, abaixo).

## 4. Steer e queue no meio da run

`POST /api/v1/chats/{chatId}/runs/{runId}/steer`

```jsonc
{ "message": "atualiza o README também", "mode": "steer" } // ou "queue"
```

- `steer` — injetado na próxima fronteira de turno da run viva.
- `queue` — só promovido quando a run ficaria ociosa.
- Linhas duráveis (`ChatRunSteers`); steers de runs terminais são expurgados
  após 30 dias pela retenção.

## 5. Console de runs paralelas

`GET /api/v1/chats/runs` devolve as 50 runs mais recentes entre chats
(`ParallelRunResponse` com `ParentRunId`/`ParentChatId`). A sidebar mostra a
seção **"Runs ativas"** para itens queued/running/paused — um clique abre o
chat dono.

![seção de runs ativas](../screenshots/runs-parallel.png)

## 6. Memória do agente (durável + auto-sync)

- Tools: `builtin:memory_save`/`builtin:memory_search` e `builtin:memory_learn`
  com escopo opcional `global|repo`. Memórias de repositório são keyed pelo
  `owner/repo` vinculado e não vazam para outro repositório.
- Injeção: o pipeline prefixa um bloco `<agent_memory>` com as memórias
  relevantes no system prompt.
- **Auto-sync** (`MemorySyncService`, tick de 6h): por usuário, os chats
  atualizados desde o watermark kv `u:{uid}:memsync.last` são destilados pelo
  modelo configurado em memórias `auto:*`. Chats com binding de repositório
  gravam essas memórias no escopo `repo`, e a retenção mantém as 25 mais novas
  por usuário+repo; chats sem binding continuam globais. Opt-out com
  `u:{uid}:memsync.enabled=false`; o watermark só avança quando o provider
  responde — falha = retry no próximo tick.

### 6.1 Wiki organizacional por repositório

- Quando o chat tem repositório vinculado, o prompt recebe um bloco budgeted
  `<repo_context>` com provenance nesta ordem: resumo interno de arquitetura
  do DeepWiki (somente repositórios públicos), páginas publicadas da wiki
  organizacional e índice compacto dos arquivos curados `.agents`/`.claude`.
- O acesso à wiki organizacional exige binding verificado: o repositório
  precisa ter sido aberto pelo clone canônico do GitHub correspondente ao slug.
  Um `clone_url` customizado continua servindo como workspace, mas não libera
  a wiki organizacional; bindings antigos podem precisar ser vinculados de novo.
  Fontes customizadas são fetchadas sem regravar o `origin` do checkout
  compartilhado, e pushes via `scm_loop` em repositório vinculado exigem o
  remote canônico do GitHub correspondente ao slug.
- O DeepWiki externo só é consultado quando a visibilidade do binding está
  confirmada como pública, com pergunta genérica de arquitetura e cache —
  nunca com texto do prompt do usuário, slug privado ou visibilidade desconhecida.
  A visibilidade é revalidada antes de nova consulta externa após miss/expiração
  do cache.
- Cobertura ausente cria um marker persistente de bootstrap. Um serviço em
  background usa o papel de modelo/provider `memory` do dono do workspace e
  somente artefatos do repositório (README, AGENTS/CLAUDE, memory/wiki curados
  e mapa de orientação) para criar no máximo cinco sugestões pendentes por ciclo.
  Bootstrap não usa memórias pessoais automaticamente, não publica direto e não
  segue symlinks para fora do checkout.
- `builtin:repo_wiki` expõe `search`, `read`, `suggest` e `refresh` no repo
  vinculado. Sugestões ficam pendentes até aprovação admin em
  **Customize → Wiki do repo** (`/customize/wiki`), onde usuários navegam nas
  páginas e admins aprovam/rejeitam ou enfileiram refresh.
- Flags default ligadas: `repowiki.enabled` e `repowiki.deepwiki.enabled`;
  `REPO_WIKI_ENABLED` e `REPO_WIKI_DEEPWIKI_ENABLED` têm precedência sobre a
  configuração persistida.

### 6.2 Instruções hierárquicas e com escopo de path

- `AGENTS.md`/`CLAUDE.md` da raiz e regras globais continuam nas instruções
  estáticas do projeto. Regras em `.cursor/rules/*.md` ou `.claude/rules/*.md`
  com frontmatter `paths:` deixam de ser carregadas eager; elas entram apenas
  quando uma tool do workspace toca um path correspondente.
- `AGENTS.md`/`CLAUDE.md` aninhados são descobertos lazy nos diretórios
  ancestrais do path tocado, do mais próximo para o mais externo. A raiz do
  workspace não é repetida porque já está no prompt estático.
- As formas suportadas são lista YAML simples ou lista inline separada por
  vírgula:

  ```markdown
  ---
  paths:
    - "src/**/*.cs"
    - "tests/**"
  ---
  ```

  ou `paths: [src/**/*.cs, "tests/**"]`.
- O glob é determinístico e relativo ao workspace: `*` e `?` não cruzam `/`,
  `**` cruza diretórios, pattern sem `/` casa basename em qualquer profundidade,
  `/` final significa conteúdo recursivo e a comparação é case-insensitive.
  Um `paths:` vazio ou malformado mantém a regra no conjunto global estático
  para que ela não desapareça silenciosamente.
- O injetor lazy lê argumentos `path`/`paths` e paths embutidos em patches do
  `apply_patch`. Pseudo-paths (`history://`, `ref://`), traversal e paths fora
  do workspace são ignorados; symlinks não são seguidos como arquivos de
  instrução. Cada arquivo entra no máximo uma vez por run. O cap de leitura
  por arquivo usa default de 4 KiB e o orçamento agregado por output de tool
  usa default de 8 KiB; ambos são ajustáveis por
  `prompt_budget:instruction_file_max_chars` (`512..32768`) e
  `prompt_budget:lazy_instruction_chars` (`1024..65536`). Os blocos candidatos
  passam pelo mesmo alocador central de system prompt, incluindo contagem dos
  separadores em branco, truncamento/omissão determinística e metadata de
  alocação livre de conteúdo.
- A v1 não varre diretórios de regras aninhados e não implementa YAML completo,
  globs negados, imports ou mudanças de permissão. O conteúdo injetado é texto
  do repositório para orientação do modelo — nunca é executado.

## 7. Rotinas e lembretes

Sobre o engine de Automações (entidade + scheduler de 15s + CRUD REST em
`/api/v1/automations`, página **Automações** na sidebar):

- `builtin:routine` — `list|create|update|delete|enable|disable|run_now` com
  `schedule` = `once | interval | daily | weekly` (`once` aceita `in_minutes`
  ou `run_at` epoch).
- `builtin:reminder` — mensagem única → automação `once`; ao disparar também
  envia notificação `automation.reminder` pro feed do usuário.

![página de automações](../screenshots/automations.png)

## 8. Compactação de contexto

Chats longos são compactados dentro do pipeline: os turnos antigos são
resumidos pelo modelo configurado e um cutoff por chat (`chat:{id}:compact.*`)
faz a próxima run reprocessar `[resumo] + cauda` em vez do histórico inteiro.

Skills carregadas por `builtin:skill` sobrevivem proceduralmente à compactação:
o compactador preserva mecanicamente apenas os nomes, e a mensagem sintética de
resumo (`role=user`) resolve a entrada atual do catálogo quando a janela
compactada é aplicada — o conteúdo não é elevado ao system prompt. Skills
ocultas, desabilitadas pelo admin, negadas por policy ou `autoinvoke` não são
duplicadas por esse caminho. A reidratação é limitada a 3 skills, 2.000
caracteres por corpo e 5.000 caracteres no bloco total; skills truncadas podem
ser recarregadas explicitamente com `builtin:skill`. O texto da skill nunca é
executado. Corpos colados manualmente pelo gatilho `!skill` do composer ficam
fora da v1 porque viram texto comum do usuário, sem proveniência confiável.

### 8.1 Enforcement de orçamento do prompt

O compositor do system prompt aplica um orçamento de caracteres determinístico
e model-aware antes de enviar o prompt ao provider. A janela dura do modelo é
resolvida pelo coordenador de janela de contexto, e o orçamento do system
prompt é limitado tanto pelo share configurado da janela quanto pelo residual
após reservas de schemas de tools, mídia, saída, margem de segurança e
conversa. Os números continuam estimativas determinísticas baseadas no teto de
caracteres dividido por quatro já existente no repositório; tokenizers exatos
de provider e precificação de imagem não são inventados.

Chaves de configuração runtime:

| Chave | Default | Significado |
| --- | ---: | --- |
| `prompt_budget:enabled` | `true` | `false` restaura composição sem enforcement mantendo diagnósticos shadow |
| `prompt_budget:max_share_percent` | `25` | percentual máximo da janela do modelo atribuível ao system prompt, limitado a `5..75` |
| `prompt_budget:conversation_reserve_tokens` | `4096` | reserva de histórico/conversa protegida do crescimento do system prompt, limitada a `1024..32768` |
| `prompt_budget:media_reserve_tokens` | `4096` | piso mínimo de reserva de mídia usado quando há anexos de arquivo/imagem, limitado a `0..32768` |

Quando há anexos, a pressão de mídia é o maior valor entre esse piso
configurado e uma estimativa estrutural determinística. Imagens inline
contribuem pela estimativa de bytes decodificados de base64, ids distintos de
arquivo contribuem pela metadata persistida de tamanho, registros ausentes
usam o fallback existente baseado no tamanho do conteúdo, e bytes viram tokens
por `ceil(bytes / 3)`. FileIds no nível do request são contados como pertencentes
à última mensagem do usuário apenas para essa medição. Metadata de arquivo só
é medida quando o arquivo pertence ao usuário do request; um id de outro dono
segue o mesmo fallback de registro ausente que um id desconhecido, sem virar
oráculo cross-user de existência ou tamanho. Configurar o piso como
zero desativa o piso, mas não a pressão medida. Isso continua uma estimativa
determinística conservadora, não precificação exata de imagem/documento por
provider, e a medição nunca copia bytes de anexos, texto de arquivos, nomes de
arquivos ou payloads binários para diagnósticos.

As decisões de alocação são materializadas sem reordenar os tiers de cache:
seções estáticas permanecem no prefixo cacheável e seções dinâmicas no sufixo.
Quando todas as seções cabem, a composição é byte-idêntica ao merge anterior.
Seções opcionais podem ser omitidas, truncadas no final/meio ou degradadas
para um catálogo compacto alinhado. Skills autoinvoked/anexadas ao modelo
degradam para linhas de catálogo com nome/descrição, e instincts aprendidos
degradam para linhas compactas de domínio/gatilho; o conteúdo de fallback
nunca é copiado para telemetria. Seções obrigatórias ou `NeverEvict` nunca são
removidas parcialmente. Se excederem o orçamento efetivo, a composição falha
fechada com o erro tipado `prompt_budget_mandatory_overflow` em vez de enviar
instruções parciais de segurança.

Arquivos de instrução do workspace são carregados apenas dentro de um
repositório explicitamente vinculado. Na mesma prioridade, orçamento escasso é
alocado na ordem de confiança: sistema/runtime, admin/org, usuário, workspace
confiável, workspace não confiável e então conteúdo externo/tool; essa
precedência de alocação não reordena o prompt emitido. Instruções eager do
workspace preservam ordem determinística de origem, têm cap de 16 KiB por
arquivo e 48 KiB agregado, e cada arquivo vira sua própria seção de orçamento
para que o alocador central possa truncar ou omitir arquivos independentemente.
Regras com frontmatter `paths:` ficam fora desse canal eager e são injetadas
sob demanda apenas quando correspondem ao contexto de tool/arquivo.

Seções dinâmicas também passam por dedupe apenas por conteúdo canônico exato
antes da alocação de orçamento: line endings são normalizados para `LF` e
espaços no início/fim são removidos, enquanto a comparação permanece ordinal,
case-sensitive e preserva whitespace interno e pontuação. O dedupe pode ocorrer
mesmo quando o orçamento é suficiente. O survivor segue a precedência
determinística de alocação; cópias obrigatórias/`NeverEvict` sempre sobrevivem,
losers opcionais recebem zero alocação com o motivo estrutural
`DuplicateContext`, e a ordem de emissão do prompt permanece inalterada. Seções
estáticas, anexos do request e histórico de conversa do provider ficam fora
desta fatia; não há correspondência fuzzy, semântica, por embeddings ou
aproximada.

A primeira mensagem `system` fornecida no request é tratada como instrução de
usuário dinâmica budgeted e pode ser truncada quando necessário. Mensagens
`system` adicionais do request preservam o comportamento atual de merge. A
saída da alocação contém apenas ids, metadata estrutural, contagens, códigos
de decisão/motivo e hashes SHA-256 minúsculos. Ela nunca copia texto do prompt,
texto do usuário, conteúdo de arquivos, comandos, argumentos, URLs, secrets ou
payloads de provider para metadata, logs ou exceções.

### 8.2 Manifesto de prompt e telemetria de cache do provider

Cada run de chat que compõe um prompt grava um evento interno aditivo
`prompt_manifest`. O payload versionado (`version=2`) contém status/contagens
do orçamento, se enforcement estava ativo, inputs numéricos model-aware do
orçamento (janela de contexto, flag de janela conhecida, reservas de
tools/mídia/saída, margem de segurança, reserva de conversa e share máximo) e,
por seção, id do contributor, prioridade, confiança, tier de cache, contagens
de caracteres originais/alocados, estimativa determinística de tokens, hash
SHA-256, decisão/motivo de alocação e motivo de truncamento quando aplicável. Os dados agregados do sistema contêm contagens/hashes de caracteres
do prefixo estável e do sufixo dinâmico, total de caracteres do sistema
composto, tokens estimados deterministicamente e o rótulo de estimador
`chars_div_4_ceiling`. Esse agregado cobre os blocos de sistema retornados
pela costura de enriquecimento/composição; notas de contexto ou reconstrução
de retomada aplicadas depois pelo executor ficam fora desta fatia.

As contagens de tokens nesse manifesto são **apenas estimativas**: usam o
teto de caracteres dividido por quatro já existente no repositório, não uma
tokenização exata específica do provider. Eventos de manifesto nunca contêm
texto do prompt, texto do usuário, conteúdo de arquivos, comandos, argumentos,
URLs, secrets, payloads de provider ou mídia binária — apenas metadata
estrutural, contagens e hashes.

Cada step concluído do provider também grava um evento interno aditivo
`prompt_cache_telemetry`. Quando o provider reporta uso de cache,
`cacheReadInputTokens` e/ou `cacheCreationInputTokens` são copiados exatamente
e o outcome é `reported`. Quando usage ou campos de cache estão ausentes,
esses campos permanecem null e o outcome é `unknown`; zero nunca é fabricado.

Esses eventos são telemetria durável de run da composição enforced. Nesta
fatia eles não são artefatos públicos nem diagnóstico de UI, e a telemetria de
cache não coordena janela de contexto, schemas de tools, histórico, mídia,
compactação ou reserva de saída.


### 8.3 Coordenador de janela de contexto e pressão de compactação

As decisões de compactação agora usam um plano central determinístico de
janela de contexto. O budget efetivo do histórico é estimado como:

`janela de contexto do modelo − system prompt − schemas de tools − mídia − reserva de saída − margem de segurança`

A janela dura é resolvida por modelo ativo em `context_window:{model}:tokens`,
depois `context_window:default_tokens` e por fim o fallback conservador de
`128.000` tokens. Valores são limitados a `32.000..1.000.000`; modelos
desconhecidos são marcados internamente com `modelWindowKnown=false`.
`context_window:safety_margin_percent` tem default `8` e é limitado a `0..25`.
Um `max_tokens` explícito e válido vira a reserva de saída (limitada a
`512..64.000`); sem ele, a reserva default é `4.096` tokens. Antes das medições
reais de composição/tools existirem, as reservas de compatibilidade são
`8.192` tokens para system prompt e `4.096` para schemas de tools.

O coordenador só pode reduzir o threshold legado de tokens da compactação;
ele nunca aumenta um override de admin/modelo. O pipeline de compactação em
três níveis, o summarizer, o comportamento de spawn/apply/hard-wait, a escala
progressiva de tail no overflow e o mecanismo de `<context_usage>` continuam
intactos. `<context_usage>` agora mostra o budget efetivo e resolve o modelo
ativo do fallback em vez de uma referência composta `chain:`/`fusion:`/`adaptive:`.

Eventos `compaction_spawned` preservam o `trigger` existente (`tokens` ou
`attachments`) e adicionam metadata numérica de pressão: budget efetivo, janela
de contexto, estimativas de reservas, `modelWindowKnown` e `pressureCauses`
determinísticas (`history`, `system_prompt`, `tool_schema`, `media`,
`attachments`). Pressão de anexos continua usando o trigger de bytes existente;
tokens de mídia são estimativas determinísticas derivadas de contagens de bytes.
Nenhum texto de prompt, texto do usuário, schemas/argumentos/resultados de
tools, conteúdo de arquivos, URLs, secrets, payloads de provider ou mídia
binária é copiado para a telemetria.

`extend_context` ainda pula uma compactação de emergência somente depois de
pedido explícito do modelo, mas o skip é limitado pelo allowance duro de
histórico do modelo ativo: `janela de contexto − system prompt − schemas de tools − mídia − reserva de saída`.
Diferente do budget efetivo normal, esse allowance emergencial não desconta a
margem de segurança; assim o skip explícito pode consumir a banda de segurança,
mas não pode ultrapassar a janela estimada do modelo. No limite ou acima dele,
a concessão não é consumida e a compactação normal segue.

Todas as contagens de tokens nesse caminho de coordenação são estimativas
determinísticas usando o estimador existente baseado em caracteres do
repositório, não tokenização exata do provider nem precificação exata de
imagem. Esta fatia não adiciona diagnóstico público de UI, perfis de
capacidade de provider ou catálogo de janelas por modelo; modelos
desconhecidos, portanto, continuam conservadores. O enforcement de orçamento
do prompt está coberto separadamente na seção 8.1.

### 8.4 Perfis de execução de modelo e modo de cache

`ModelExecutionProfileResolver` agora oferece uma costura tipada única de
perfil de execução para fatos de provider/modelo. Os valores serializados na
fronteira são strings kebab-case: `promptCacheMode` é `unknown`, `disabled`,
`client-controlled` ou `provider-managed`; `structuredOutput` é `unsupported`,
`provider-native-json-schema`, `provider-native-json-object` ou
`local-validation-only`; `reasoningEfforts` usa `none`, `low`, `medium`,
`high`, `xhigh` e `max`. Limites nullable de contexto/saída permanecem null
quando desconhecidos; zero nunca é fabricado. O modo de structured output agora
dirige a negociação conservadora provider-native, com validação local como
validador final. Reasoning effort agora é normalizado comportamentalmente por
este perfil.

Overrides do operador ficam no kv `models:execution-profiles` e podem ser
parciais. Chaves aceitam `{provider}:{modelId}` exato, `modelId` bare exato e
regras glob como `anthropic:claude-sonnet-4*`; matches mais específicos/mais
longos vencem. O prefixo antes de `:` é tratado como qualificador de provider
somente quando casa o provider resolvido, então ids bare que contêm `:` (por
exemplo `llama3.1:8b`) ainda podem ser chaveados exatamente. A precedência é
override → strings de capability reportadas pelo
provider já disponíveis no processo → catálogo embutido curado → inferência
conservadora → unknown. Valores inválidos de enum não viram autoridade para o
campo e a resolução não faz probes de rede.

Exemplo:

```json
{
  "anthropic:claude-sonnet-4*": {
    "promptCacheMode": "client-controlled",
    "reasoningEfforts": ["low", "medium", "high"],
    "structuredOutput": "local-validation-only"
  },
  "openai:*": {
    "promptCacheMode": "provider-managed"
  }
}
```

Para o comportamento de cache, `client-controlled`
permite os markers ephemeral já existentes da Anthropic; `provider-managed` e
`disabled` proíbem. Quando o modo é `unknown`, a heurística legada de migração
permanece: URLs Anthropic-compatible contendo `omniroute` suprimem markers,
e a regra legacy de warming OpenAI/OmniRoute suprime warming. Assim um
deployment OmniRoute que exige markers do cliente pode optar
explicitamente, enquanto um gateway não-OmniRoute que gerencia cache próprio
pode optar por desligar. Lookup de perfil de `model#variant` usa o id base do
modelo. Quando a heurística legada é usada, o provider emite apenas metadata
estruturada de debug como modelo base e provenance — nunca URLs com credenciais,
API keys, prompts, payloads ou secrets.

Os valores canônicos de `reasoning_effort` são `none`, `low`, `medium`,
`high`, `xhigh` e `max`. Antes da serialização no provider, o gateway resolve
o perfil do modelo base, remove controles inválidos/desconhecidos/não suportados
em vez de repassar strings cruas e degrada um esforço positivo não suportado
para o nível suportado mais próximo abaixo. Defina o kv
`models:reasoning-exact-only` como `true` para omitir valores não suportados em
vez de degradar. Degradação/omissão emite apenas metadata estruturada segura de
debug (provider, modelo base, níveis canônicos pedido/efetivo, provenance e
razão).

Os serializers de provider mapeiam o nível efetivo para o controle nativo já
existente: payloads OpenAI-compatible mantêm `reasoning_effort` normalizado;
Anthropic usa `thinking.budget_tokens`; Gemini generateContent usa
`thinkingConfig.thinkingBudget`; Gemini Interactions usa `thinking_level` (ou
`thinking_budget=0` para `none`); Ollama nativo usa o booleano `think`. O
mapeamento baseline da gateway é low 1024, medium 2048, high 4096, xhigh 8192
e max 16384 tokens; depois os clamps/caps nativos existentes continuam valendo.
Quando esforço canônico e `thinking_budget`/`thinking_level`/`think` nativo
aparecem juntos, o esforço normalizado vence para o wire ter um único controle
sem ambiguidade. Chaves legadas custom `compatibility.reasoningField` diferentes
de `reasoning_effort` continuam passthrough específico de provider e não são
reinterpretadas por este baseline.

## 9. Retenção de dados

`RetentionService` (tick de 24h) mantém o SQLite enxuto:

- `AutomationRuns` com mais de **90 dias**, `Notifications` com mais de
  **60 dias**, `ChatRunSteers` com mais de **30 dias** **e** cuja run terminou.
- Prune de worktrees órfãs (mesmas regras do boot), WAL
  `checkpoint(TRUNCATE)` e `VACUUM` semanal guardado por kv `sys:vacuum.last`.
- Nunca toca em chats, mensagens, arquivos ou memórias.

## 10. Worktrees de repo por chat

- kv `chat:{id}:workspace.repo` resolve **estrito por chat** — `chat` ou
  `none`. Conversa nova nunca herda o binding global do usuário
  (`Source` informado na resposta); sem `chatId`, a resolução cai no
  binding global (`user` | `none`).
- Vincular um chat a `owner/repo` cria uma **worktree git exclusiva** em
  `workspaces/{user}/worktrees/{owner}__{repo}/{chatId}` na branch
  `chat/{chatId}`, a partir do checkout base compartilhado em
  `repos/{owner}__{repo}`.
- `GET`/`PUT /api/v1/chats/{id}/workspace-repo` (owner-only). `PUT` com
  repo vazio/nulo **desvincula**: a worktree é removida, o chat sai de
  `build` (→ `chat`) e o checkout base sai de disco quando nenhuma
  conversa nem o binding global referenciam o repo.
- Arquivar preserva o kv do binding e recria a worktree sob demanda no
  primeiro uso após desarquivar; deletar libera tudo.
- Se o checkout base divergir do `origin` (commits locais velhos), o
  próximo bind se recupera sozinho: o HEAD divergente vira
  `backup/{branch}-{ts}` e o base é resetado para o ref buscado — tree
  suja continua reportando o erro honesto do pull.
- Todas as superfícies de workspace — tools da run, `/ide`, árvore de
  arquivos, barra git, test-run, skills/commands — aceitam `?chatId=`.
- `delegate_task` herda repo/branch do pai numa worktree própria do filho
  (ou `repo` sobrescreve).

![seletor de repositório](../screenshots/repo-binding-picker.png)

## 11. Três modos de agente (chat / plan / build)

- O composer expõe um seletor de modo persistido por chat (`PATCH
  /api/v1/chats/{id}` com `mode`).
- **`chat`** (padrão) — conversa sem repo: tools de workspace
  (`file_*`, `shell_exec`, `delegate_task`, `lsp_*`, `skill`, …) são
  negadas e nem anunciadas ao modelo.
- **`plan`** — planejamento somente-leitura: só rodam os builtins
  read/list/grep/glob, web/fetch, `ask_user`, `todo_write` e `plan_exit`
  (tools externas HTTP/MCP negadas); `plan_exit` só é anunciado nesse modo.
- **`build`** — acesso completo ao workspace mediado pelo preset de
  aprovação, **exige repo vinculado**: `PATCH` devolve `400` sem binding;
  `plan_exit` só promove a `build` quando há binding; desvincular derruba
  um `build` persistido de volta a `chat`.
- Seleção pendente de repo: escolher um repo numa conversa nova fica
  pendente até o primeiro envio e materializa como **binding de chat** —
  nunca escreve o binding global do usuário.
- `TestCommand`/`FormatCommand` customizados são herdados do binding de
  chat anterior (ou do global) no primeiro bind da conversa.

## 12. Escolha autônoma de decisão

- Presets de aprovação `smart` / `auto` / `always-allow` respondem sozinhos
  a prompts `ask_user` que trazem opções — a opção recomendada (marcada),
  senão a primeira — sem pausar a run.
- Toda escolha automática emite evento SSE auditável `decision_auto`
  renderizado no feed de atividade da run.

## 13. Combos de modelos (failover)

`GET`/`POST`/`PUT`/`DELETE /api/v1/combos[/{id}]` (+ `/{id}/status`)

- Um combo é uma **lista ordenada de modelos** resolvida por uma de três
  estratégias: `priority` (sempre o primeiro saudável), `round-robin` ou
  `priority-round-robin`. Quando o modelo atual falha, o combo tenta os
  próximos; um modelo que falha entra em **cooldown** por modelo (máx. 5min).
- Limites de taxa compartilhados por combo: `requestsPerMinute` e
  `tokensPerMinute` numa janela deslizante de 60s.
- Escopo por usuário por padrão; admins podem criar **combos globais** (sem
  dono — visíveis a todos). Gerenciado em **Configurações → Combos**.

![Configurações → Combos](../screenshots/settings-combos.png)

### 13.1 Refs de modelo adaptativas (`fusion:` / `chain:` / `adaptive:`)

Além dos combos (resolvidos no servidor), o campo `Model` do chat aceita
**refs compostas** escolhidas no seletor de modelos (família "Adaptativo")
ou digitadas diretamente:

- **`fusion:{L1,L2}>{S1,S2}`** — par de orquestração: o Leader raciocina,
  planeja e revisa; o Sidekick executa o plano em sub-agentes
  (`delegate_task` herda `chain:{S1,S2,L1,L2}`). Leaders e sidekicks
  aceitam cadeias ordenadas — falha de provedor sem side-effects avança
  na ordem declarada (L1→L2→S1→S2), preservando o conteúdo parcial como
  contexto da próxima posição.
- **`chain:{m1,m2,…}`** — cadeia de fallback pura dentro da run, sem
  orquestração nem memória entre runs.
- **`adaptive:{m1,…,m4}`** — pool ordenado de 2–4 modelos **com memória
  por chat**: a run tenta sempre o preferido (M1) e avança M2→M3→M4 em
  falha de provedor. O estado `c:{chat}:adaptive.{sticky,fails,probe}`
  lembra quem funcionou — quando M1 acumula 3 falhas consecutivas como
  início, as próximas runs começam no último modelo bem-sucedido
  (*sticky*), e uma **sonda de 30min** re-tenta o preferido até ele se
  recuperar. Slots 3–4 do seletor são opcionais.
- Todas as trocas publicam fases no stream (`fusion`/`adaptive`/`chain`)
  visíveis no SSE e no polling-fallback; `r:{run}:adaptive.active`
  registra a posição vencedora.
- As decisões de fallback usam a taxonomia tipada de roteamento: falhas de
  transporte, timeouts, HTTP 408/409/425/429, 5xx/sobrecarga, streams
  interrompidos, overflow de contexto e cota/créditos esgotados do
  provider são elegíveis depois do orçamento de retry do candidato;
  autenticação/permissão, request/schema/modelo
  inválido e resposta malformada do provider são terminais. HTTP
  400/401/403/404/422 **não** queimam os candidatos restantes.
- Cada candidato recebe um novo orçamento de retry/timeout do provider já
  existente; não há override de timeout por modelo. O teto de custo
  continua sendo o gate de tier/budget e o piso de qualidade é a ordem
  declarada — sem preço ou score de qualidade inventado.
- Início, avanço, esgotamento e rejeição terminal de candidatos também
  emitem eventos aditivos `routing_decision` duráveis/SSE. A metadata é
  apenas estrutural (kind/action/posições/classe de falha/retentabilidade/
  limites de retry e timeout); nunca copia corpos do provider, mensagens
  de exceção, prompts, conteúdo, argumentos de tools, comandos, URLs ou
  segredos.
- Quando o fallback avança, a próxima tentativa é preparada e serializada
  para o candidato ativo: budget de contexto/compactação, normalização de
  reasoning e negociação de structured output são resolvidos novamente
  para esse modelo em vez de reutilizar o perfil do candidato que falhou.


### 13.2 Roteamento dinâmico Fusion (`fusionRouter`)

Runs Fusion aceitam o param restrito `params.fusionRouter` no enqueue do
chat — vocabulário canônico `off | economy | balanced | quality` (qualquer
outro valor é rejeitado com 400 genérico `fusion_router_invalid`). No
cliente, o seletor de modo aparece no painel do `ModelSelector` somente
quando a ref ativa é `fusion:`; a escolha persiste em
`webui.fusion.routerMode` e vale **apenas para runs novas** — nunca
reescreve o estado de runs em andamento.

- **`off`** (padrão estrutural): comportamento estático legado — a ref
  Fusion roteia exatamente como antes, sem controlador dinâmico.
- **`economy`**: prefere sidekicks para trabalho mecânico e deixa o
  leader para planejamento/revisão; escalada mais lenta.
- **`balanced`**: ponto de equilíbrio — leader inicia, sidekicks assumem
  fases mecânicas, escalada por sinais de risco/luta/revisão pendente.
- **`quality`**: leader permanece à frente por padrão; sidekicks só com
  evidência de baixo risco e reversão rápida.

Decisões do roteador são determinísticas (nenhuma chamada de LLM no
caminho de roteamento por padrão) e **telemetradas** como eventos
duráveis `routing_decision` — action, trigger, boundary, modo,
confidence, reasonCodes, candidato/próximo e round — sem payload
sensível (nunca prompts, conteúdo ou corpos de provider). O cliente
renderiza essas decisões como chips na timeline da conversa.

Regras estruturais do switching mid-session:

- A mutação do leaf acontece num único ponto (seam tipada do tool loop),
  com cancellation relida imediatamente antes — steer/abort do usuário
  sempre vencem a troca.
- Um leaf com aprovação pendente nunca é trocado (hold telemetrado).
- Journal de tools incompatível com o leaf candidato bloqueia a troca —
  o contexto nunca é descartado silenciosamente.
- O persistent sidekick retoma a **própria** sessão (leaf do próprio
  chat), nunca a ref fusion do pai.
- Trabalho mutante (de filho delegado ou direto em modo quality) exige
  evidência estrutural de revisão do leader — leitura, diff, teste ou
  validação posterior, nunca prosa — antes da finalização; o gate emite
  no máximo 1 nudge por relatório filho e, sem leader compatível
  disponível, a run falha estruturalmente em vez de finalizar sem
  revisão.

Métricas de uso seguem o contrato billable por provider (RF-008): cached
tokens não são re-somados onde já são subconjunto do prompt (OpenAI/
Gemini); no contrato Anthropic o input billable soma as três buckets
(`input_tokens` + cache read + cache creation); chamadas auxiliares
(compaction, correção estruturada, keepalive) aparecem em metadata
aditiva por categoria — cobertura desconhecida degrada para
`"unknown"`, nunca custo zero fabricado.

**Eval harness (J3)**: `POST /api/v1/evals/runs` aceita
`params: {"fusionRouter": "<modo>"}` — única chave permitida — e
`GET /api/v1/evals/datasets/{id}/fusion-compare` agrega por modo as
métricas estruturais das runs concluídas do dataset (custo billable,
pass rate, score médio, delegações, switches, review nudges, tokens de
cache). O relatório inclui limitações explícitas — amostra pequena,
comparação não-pareada e custo de cache não necessariamente precificado
— e não define meta de marketing.

## 14. Personas de agente

`GET`/`POST`/`PUT`/`DELETE /api/v1/agent-personas[/{id}]` (+ `/{id}/message`,
`/{id}/audit`)

- Uma persona é um perfil de agente nomeado: `systemPrompt`, `modelId`,
  `guardrailLevel` (`basic`/`strict`) e uma allowlist de tools opcional.
- Personas são acionáveis via dispatch de canais/hooks e por
  `delegate_task(persona: "…")`; cada dispatch fica registrado no log de
  auditoria da persona (`GET /{id}/audit`).
- Gerenciadas em **Configurações → Agentes**, junto ao catálogo de agentes e
  ao registro de agentes externos.

![Configurações → Agentes](../screenshots/settings-agents.png)

## 15. Agentes externos e o escopo global `~/.agents`

- **Registro de agentes externos** — `GET /api/v1/external-agents/detect`
  varre o host procurando CLIs de agente (Claude Code, Codex CLI, OpenCode,
  Devin CLI, Gemini CLI). CLIs detectados podem ser habilitados por usuário e
  integrados a runs delegadas.
- **Catálogo de agentes** — `builtin:agent_catalog` lista os agentes do
  workspace descobertos em arquivos `*.agent.md` e roles builtin
  (`code-reviewer`, `researcher`).
- **Escopo global** — skills, slash commands e `mcp.json` são descobertos em
  `~/.agents` (mais pastas `.claude`/`.agents` do projeto e arquivos `*.md`
  de agente) e mesclados ao catálogo do repo/workspace.

## 16. Forms multi-pergunta do `ask_user`

- Uma chamada `ask_user` pode carregar **várias perguntas**, cada uma com
  `options`, seleção `multiple` e opção de `reject` — renderizadas num form
  único.
- Presets de autonomia respondem pergunta a pergunta (opção recomendada,
  senão a primeira); cada resposta automática continua emitindo
  `decision_auto`.

## 17. Durabilidade, resiliência e throughput de runs

- **Eventos duráveis de run** — eventos persistidos; **replay de checkpoint**
  reconstrói o estado do stream e **heartbeat ownership** permite que uma API
  reiniciada adote runs órfãs em vez de abandoná-las (`run-recovery`).
- **Retomada de tools antes da execução** — a fronteira durável
  `tool_execution_started` separa uma tool call apenas despachada de uma
  execução real. Após restart, calls completas que não cruzaram essa fronteira
  voltam pelo fluxo central de gates e executam antes do próximo round do
  provider; calls já iniciadas, truncadas, legadas/incompletas ou ambíguas
  continuam recebendo o fallback seguro `interrupted` e nunca são
  reexecutadas. Gates visíveis ao dono também gravam o fato durável
  `approval_gate_opened` antes do prompt: o polling da run ativa e o endpoint
  de decisão conseguem reidratar a aprovação/pergunta pendente quando a
  memória do processo se perde, e o worker recuperado anexa no mesmo gate em
  vez de conflitar. Cards de aprovação comum não persistem preview de
  argumentos; cards de pergunta preservam apenas o payload bounded necessário
  para renderização.
- **Recovery de gates com resposta** — com fato durável completo do gate,
  `ask_user` e `plan_exit` podem ser retomados com segurança. Uma decisão
  aprovada de `ask_user` reproduz a resposta do dono como único resultado da
  tool; recusa segue o output normal de não-resposta; ausência de decisão
  volta a perguntar/anexar. O `plan_exit` reutiliza metadata estrutural
  válida do artifact e nunca reescreve o arquivo do plano durante recovery.
  Somente gates de pergunta persistem o `message` do dono em
  `approval_decision` (máximo de 2 KB, passando pelo scrubber de eventos
  duráveis); aprovações comuns continuam somente estruturais. Fatos de gate
  ausentes, corrompidos, legados ou com artifact inválido mantêm o fallback
  conservador `interrupted`. Os demais metadados ficam limitados a ids
  estruturais, nome da tool, paths e flags — sem argumentos brutos, conteúdo
  de plano, comandos, URLs, outputs ou secrets.
- **Resiliência de provider** — retry com backoff em falhas transientes,
  continuação automática em `finish_reason=length` e recuperação de
  context-overflow (encolher e retentar) dentro do pipeline da run. O cap de
  continuações consecutivas é configurável por
  `AgentLoop__MaxLengthContinuations` (default `3`; `0` desliga; valores são
  limitados ao intervalo `0..10`; valor ausente/inválido cai no default).
  Cada decisão grava evento durável
  `output_truncation_continued` ou `output_truncation_exhausted` com apenas
  metadata (`round`, `continuation`, `maxContinuations`, `finishReason`,
  `contentChars`) — nunca conteúdo do modelo, argumentos de tools ou secrets.
  Se `finish_reason=length` cortar os `arguments` de uma tool call, o pipeline
  não fecha nem executa esse JSON potencialmente parcial: o interceptor emite
  veto corretivo bounded (`output_truncated_tool_call`) para o modelo reemitir
  a chamada completa; arguments já válidos seguem o fluxo normal.
- **Tool calls em paralelo** — tools marcadas `SafeInParallel` executam em
  concorrência numa mesma rodada do provider; tools inseguras seguem seriais.
- **Passos por agente + uso/custo** — runs expõem feed de passos por agente,
  wrap-up do último passo e metadata de uso/custo (`run.usage`/`run.cost`).
- **Saída de tool limitada** — resultados grandes são clipados e transbordam
  para um arquivo gerenciado, recuperável via `builtin:big_output`, sem
  inundar a janela de contexto.
- **Failover de busca web** — o modo `auto` alterna entre providers
  configurados com cooldown por provider.
- **Expansão de commands** — slash commands do repo/workspace são expandidos
  server-side com overrides por run.
- **Hardening de fronteiras** — hooks `command` de ciclo de vida executam com
  ambiente deny-by-default (`PATH` fixo mais variáveis de correlação
  `OPENWEBUI_*` apenas). Hooks de ciclo de vida vindos de workspace/repo
  (`command` e `prompt`) não executam mais implicitamente: o hash exato do
  conteúdo precisa ser aprovado para o usuário e escopo atuais
  (`repo:{owner/repo}` em repositório vinculado, `path:{workdir}` em
  scratch/sem binding). `GET /api/v1/workspace/repo/hooks` expõe
  `trustHash`, `trusted`, `trustScope` e `userConfig`;
  `POST …/hooks/trust` aprova hashes atualmente resolvidos e
  `DELETE …/hooks/trust/{hash}` revoga. Editar o hook muda o hash e o desativa
  implicitamente; hooks da conta do servidor em
  `~/.config/openwebui/hooks.json` continuam confiáveis como configuração do
  operador e ficam ocultos do `GET` para não admins, porque podem conter paths,
  endpoints ou segredos do operador. O `PUT …/hooks`
  admin auto-aprova apenas o `.openwebui/hooks.json` nativo que ele grava, e
  `POST …/hooks/test` passa a ser admin-only. Hooks não confiáveis são pulados
  em fail-closed e auditados como `untrusted`. Imports públicos de
  skills/plugins passam por scan determinístico de segurança; artefatos com
  findings críticos são pulados. O scan é heurístico e não substitui revisão
  humana. O hash cobre apenas a definição do hook, não arquivos ou scripts
  que o comando invoca depois. Caminhos de configuração de hooks do workspace
  que atravessam symlink/reparse point são ignorados em fail-closed para que
  um checkout malicioso não exponha arquivos fora do workspace como definições
  de hook. Quando `Sandbox:Enabled` está ativo e o bubblewrap está disponível,
  hooks `command` de ciclo de vida executam no mesmo escopo de sandbox das
  tools shell, ainda com o ambiente mínimo fixo; isso inclui hooks da conta do
  servidor, salvo se o admin deliberadamente adicionar `lifecycle_hook` a
  `Sandbox:ExcludedTools`. Sem bubblewrap (ou quando o launcher não inicia) o
  hook cai uma única vez para execução direta, e `hook.decision` audita
  `sandboxed`/`sandboxMode` como `sandboxed`, `disabled`, `excluded`,
  `degraded` ou `spawn-fallback`. Hooks `prompt` não criam processo e não
  mudam. Resultados de tools também passam por uma sonda determinística de
  prompt injection antes de voltar ao modelo. A sonda nunca executa, bloqueia
  ou reescreve o conteúdo externo: resultados suspeitos preservam o texto
  original e ganham um aviso compacto de dado não confiável, enquanto a
  auditoria da run registra apenas metadados de call/tool/regra — nunca o
  conteúdo suspeito. Ela fica ligada por padrão; admins podem alterar
  `/api/v1/configs/prompt_injection_probe`, com `PROMPT_INJECTION_PROBE_ENABLED`
  tendo precedência operacional. A sonda é heurística, portanto falsos
  positivos/negativos continuam possíveis e ela não substitui permissões,
  sandbox ou revisão humana.


### 17.1 OpenTelemetry e exportação de auditoria

- **OpenTelemetry é opt-in** e fica desligado por padrão. Defina
  `OTEL_ENABLED=true` (ou `OpenTelemetry__Enabled=true`) para exportar traces
  e métricas via OTLP/gRPC. Configurações opcionais: `OTEL_SERVICE_NAME` /
  `OpenTelemetry__ServiceName` (default `openwebui-dotnet`) e
  `OTEL_EXPORTER_OTLP_ENDPOINT` / `OpenTelemetry__Endpoint` (default
  `http://localhost:4317`). URL de endpoint inválida falha o startup
  explicitamente.
- A instrumentação automática cobre requests ASP.NET Core de entrada e chamadas
  `HttpClient` de saída. Runs do agente adicionam spans estruturais
  `agent.run`/`agent.tool` e métricas `openwebui.agent.*` de taxa, outcome e
  duração. Decisões de segurança já presentes nos eventos de run são agregadas
  em `openwebui.security.events`.
- Labels de métricas são propositalmente limitados (`outcome`, `tool_class`,
  `security_event`, `decision`). Nomes brutos de tools custom/MCP, user ids,
  run ids, URLs e texto de erro nunca viram labels. Texto de prompt, argumentos
  de tool, saída de tool, secrets e mensagens completas de erro não são
  copiados para spans ou métricas. URLs de spans HTTP exportados são
  sanitizadas para remover path concreto, query string, fragmento e userinfo
  da URI, porque URLs de webhook/API podem carregar tokens em qualquer
  uma dessas partes.
- `GET /api/v1/chats/{id}/runs/{runId}/audit` exporta a trilha estrutural
  durável de uma run para o dono ou admin: metadata da run e eventos
  persistidos em ordem de sequência. O endpoint não captura conteúdo novo;
  ele retorna os payloads já existentes, que são mascarados contra secrets
  quando persistidos. Para admin auditando run de outro usuário, o campo
  answer-bearing `message` de `approval_decision` é exportado como
  `[REDACTED_SECRET]`; o dono da run mantém a própria resposta.
- A v1 não exporta logs via OTel nem entrega dashboards/alertas específicos de
  backend. OTLP/gRPC é o caminho suportado; collectors podem encaminhar para
  Jaeger, Tempo, Prometheus ou outro backend.

## 18. Workspace e refinamentos de UX

- **IDE estilo VS Code** (`/ide`) — views Explorer/Busca/SCM/Outline/Zen sobre
  a worktree vinculada ao chat, abas de editor e painéis laterais
  Chat/PRs/Testes.

![Workbench da IDE](../screenshots/ide-workbench.png)

- **Aba Mudanças do workspace** — mostra o **diff da run**, incluindo
  alterações commitadas pelo agente na branch da worktree (não só a árvore de
  trabalho).
- **View de fonte markdown** — mensagens do assistente alternam entre
  markdown renderizado e fonte crua, com copiar.
- **Secrets de agente no env** — secrets chave→valor configurados em nível
  global de admin e por usuário são injetados nas superfícies de processo do
  agente; o token do GitHub da integração entra por padrão. Cada secret pode
  ser opcionalmente limitado a `shell`, `terminal`, `eval` e/ou `scm` em
  Configurações ou na API de secrets. Secrets legados/sem escopo mantêm o
  padrão compatível de todos os escopos. O filtro reduz exposição por
  superfície, mas não é um proxy de credenciais: um processo que recebeu o
  secret ainda pode usá-lo indevidamente. O escopo interno `server` é
  reservado para credenciais gerenciadas pelo próprio servidor (tokens de
  bot/client secrets do gateway e signing secrets de automation hooks).
  Gravações controladas pelo usuário que declaram o escopo `server` são
  rejeitadas na API pública, e gravações não podem converter uma entrada
  server-only existente para escopo de processo; omitir escopos preserva a
  classificação server. Entradas server-only nunca entram em shell,
  terminal, eval, SCM,
  browser ou payloads de modelo e só podem ser resolvidas pelo broker
  server-side allowlisted. Tentativas do broker são auditadas com metadata
  de consumer, referência, timestamp e resultado — nunca o valor do secret.
  O kernel persistente de eval é
  reiniciado quando o ambiente efetivo de secrets muda, descartando o estado
  Python em memória em vez de reter um secret removido do escopo `eval`.
  Os valores ficam criptografados em repouso com ASP.NET Core Data
  Protection (`v2:aspnet-dataprotection`); entradas legadas em plaintext
  continuam legíveis e migram quando o nível do vault é regravado ou quando
  um admin executa `POST /api/v1/configs/secrets/reencrypt`. O endpoint
  também re-criptografa ciphertexts existentes com o key ring atual sem
  exigir que usuários redigitem valores. Faça backup de
  `<DATA_ROOT>/dataprotection-keys` (`data/dataprotection-keys` por padrão)
  junto com o banco: perder o key ring torna os ciphertexts v2 ilegíveis, e a
  re-criptografia não recupera valores sem ele. Isso protege cópias/dumps
  lógicos do banco; restrinja backups ou volumes de host que contenham banco
  e key ring juntos. Acessos de injeção/manutenção são auditados por
  escopo/contagem em `GET /api/v1/secrets/audit` (eventos do
  próprio usuário) e `GET /api/v1/configs/secrets/audit` (admin). Linhas de
  injeção em processos não contêm nomes nem valores de secrets; linhas de
  resolução server-side contêm apenas a referência estável necessária para
  operação e nunca o valor. Injeção por host,
  modo readonly, providers externos de KMS/KeyVault, retenção/limpeza da
  auditoria e confirmação por uso continuam como hardening futuro.
- **Loop visual do browser** — `browser_navigate`/`browser_observe`/
  `browser_act`/`browser_screenshot` (Playwright) com OCR local para loops de
  raciocínio visual.
- **Redesign das Configurações** — o modal usa seções categorizadas (Combos,
  Agentes, Manutenção, …) com barra de salvar unificada.

![Modal de Configurações](../screenshots/settings-modal.png)

## 19. Manutenção (retenção de chats)

- **Configurações → Manutenção** — retenção de chats/logs por usuário (dias),
  tamanho do banco, última/próxima execução agendada, além de prévia **dry
  run** e **executar agora**.
- A passada agendada remove chats/memórias expirados (destilando fatos
  duráveis antes) e faz vacuum do banco — em cima do sweep global do
  `RetentionService` da seção 9.

![Configurações → Manutenção](../screenshots/settings-maintenance.png)

## 20. Control-plane de slash commands (transparência read-only)

Para sintaxe, semântica de execução, limites e exemplos por comando, veja a [referência dedicada de comandos slash](COMANDOS-SLASH.md).

O composer tem um control-plane local separado dos comandos de repo que
expandem prompt. Os comandos são resolvidos antes da criação da run: nunca
viram mensagem de usuário/assistant, nunca entram no contexto do modelo e não
gastam tokens. O resultado abre em um modal markdown efêmero com cópia.

| Comando | Comportamento |
|---|---|
| `/help` | Lista comandos builtin de modo/ação, controle, conversação efêmera e commands de repo/globais/engenharia carregados. |
| `/context` | Mostra estado local do chat/run, modelo, modo, preset de aprovação e contagem de mensagens carregadas. |
| `/usage` | Mostra uso do chat mais uso/cap do mês atual quando disponível. |
| `/model` | Mostra o modelo efetivo, incluindo decomposição Fusion leader/sidekick. |
| `/mode` | Mostra modo do agente e preset de aprovação. |
| `/permissions` | Lista regras de permissão e aprovações duráveis. |
| `/fewer-permission-prompts` | Mostra sugestões read-only de regras estreitas de permissão derivadas de aprovações manuais repetidas. |
| `/hooks` | Lista lifecycle hooks resolvidos com estado/escopo de trust. |
| `/tasks` | Mostra os snapshots mais recentes de task lists do chat. |
| `/diff` | Mostra branch/base/added/removed/arquivos da run ativa ou mais recente. |
| `/rewind` | Lista checkpoints do workspace; nunca reverte automaticamente. |

A v1 é intencionalmente read-only. `/usage`, `/hooks`, `/tasks`, `/diff` e
`/rewind` exigem chat persistido; `/diff` também exige uma run ativa ou
anterior. Alterar modelo/modo/permissões/hooks ou reverter checkpoint continua
acontecendo apenas pela UI existente, com confirmação/autorização normais.

`/fewer-permission-prompts` não exige chat nem repositório. Ele lê
`GET /api/v1/permissions/prompt-suggestions` (default `days=30`, `limit=10`)
e mostra regras candidatas com evidência — contagem de aprovações, workdirs
distintos e timestamps da primeira/última ocorrência — sem aplicar nada.



## 20.1 Slash commands de conversação (`/ask`, `/btw`)

`/ask` e `/btw` são comandos efêmeros de conversação, diferentes tanto do
control-plane read-only quanto dos repo commands que expandem prompt. Eles
chamam o endpoint SSE de completion já existente, mas o request é construído
sem `ToolIds`: o modelo não consegue executar tools nessa
chamada one-shot. Pergunta e resposta nunca viram mensagens do chat, nunca
criam run, não mudam modo do agente/preset de aprovação e aparecem apenas no
modal markdown efêmero.

| Comando | Contexto enviado | Uso pretendido |
|---|---|---|
| `/ask <pergunta>` | Instrução de sistema read-only, até 12 mensagens user/assistant recentes já carregadas no client, limitadas a 24.000 caracteres, mais a pergunta. | Perguntar sobre a conversa atual sem adicionar a troca permanentemente a ela. |
| `/btw <pergunta>` | Instrução de sistema read-only mais apenas a pergunta; sem histórico do chat. | Pergunta lateral barata que não polui nem depende do contexto principal. |

A v1 agrega o stream SSE e exibe o markdown final ao terminar; ela não cria
subagente/fork no servidor nem fornece tools read-only de workspace. Pergunta
vazia é rejeitada localmente antes de qualquer chamada HTTP.


## 20.2 Preflight de qualidade do prompt

O composer aplica um preflight determinístico e local a prompts curtos que
começam com verbos imperativos genéricos (por exemplo, "corrija", "implemente",
"fix" ou "improve") e não trazem evidência concreta. Quando isso acontece, um
hint não bloqueante com `role=status` oferece aplicar uma estrutura de seis
linhas: objetivo, arquivos/componentes, referência/erro, validação,
restrições/não fazer e entregável. O texto original é preservado na linha de
objetivo.

O hint nunca intercepta nem altera o envio: enviar com o hint visível manda o
texto exatamente como digitado. "Dispensar" suprime o hint apenas para aquele
texto inalterado; editar o composer reavalia a heurística. Prompts com slash
inicial, várias linhas, estrutura existente ou evidência concreta (paths,
URLs, identificadores/números, erros/stack traces, testes/build/CI) não
disparam. A preferência `webui.chat.prompt_preflight` fica ligada por default
e pode ser alterada em **Configurações → Composer**. A v1 não usa LLM,
endpoint, schema ou persistência de resultado — é apenas assistência
client-side.


## 20.3 Menos prompts de permissão

Quando o dono resolve uma aprovação real pendente, o servidor grava um evento
durável `approval_decision` na run somente com metadados estruturais: id da
call, tool canônica, padrão de argumento, flags approved/remember, workdir,
action e resource. Ele nunca armazena `argumentsJson`, previews de argumentos,
texto do usuário, conteúdo de arquivos ou secrets. Falhas de validação, calls
expiradas/inexistentes, runs finalizadas e chamadas auto-aprovadas não geram
essa auditoria.

A pendência é registrada no servidor antes de `approval_asked`/`question_asked`
ser publicado. Assim, uma decisão clicada imediatamente após o evento já
encontra a call registrada e não cai num 404 falso por corrida de registro;
timeout, cancelamento e remember seguem as mesmas regras.

O endpoint de análise é read-only e escopado ao usuário:
`GET /api/v1/permissions/prompt-suggestions?days=30&limit=10` (`days` 1–90,
`limit` 1–20, no máximo 5.000 eventos recentes). Ele inspeciona apenas
decisões manuais aprovadas e agrupa por `(action, resource)`. Uma candidata
aparece depois de pelo menos três aprovações iguais, ordenada por contagem e
recência.

A v1 é deliberadamente conservadora. Só são elegíveis shapes estreitos:
padrões de diretório de `file_write`/`file_edit` como `write:src/**`, padrões
de fetch HTTP(S) específicos por host como `fetch:https://example.com/**`
(incluindo a porta não default quando presente) e padrões de delegação por
agente como `agent:reviewer`. Shell/exec, paths raiz
ou externos, traversal, wildcards amplos, perguntas, plan exit, tools MCP/
HTTP/Python genéricas e shapes malformados/inesperados nunca viram sugestão.
Candidatas já cobertas por regra allow/deny do usuário ou por aprovação
durável equivalente são omitidas. Prefixos de transporte builtin
(`builtin:`/`builtin_`) são normalizados no match de regras para que uma
regra canônica documentada como `file_write:write:src/**` valha para a call
real do runtime.

O endpoint nunca cria nem altera permissões. Use a saída como evidência e
crie a regra explicitamente em **Configurações → Permissions** somente após
revisá-la.

## 21. Command pack de engenharia

O servidor traz onze slash commands de expansão de prompt como defaults de
baixa precedência. Eles são templates markdown no pipeline já existente de
repo commands: o composer expande no servidor antes de criar a run, então um
command de projeto/global com o mesmo nome substitui o builtin. Nenhum
template embutido usa shell expansion nem contém credenciais.

| Comando | Modo | Comportamento |
|---|---|---|
| `/verify [alvo]` | `build` | Escolhe validação estreita com evidência primeiro, reporta comandos/resultados exatos e o que não foi verificado. |
| `/review [alvo]` | `build` | Revisão read-only multi-lente orquestrada entre correção, segurança, performance e manutenibilidade, com achados verificados/deduplicados e evidência file:line. |
| `/security-review [alvo]` | `build` | Revisão dedicada read-only de segurança orquestrada pelas lentes application security, secrets/supply-chain, trust boundaries e privacy/logging. |
| `/eval-builder [alvo]` | `build` | Cria datasets pequenos owner-scoped a partir de bugs/PRs históricos, confirma runs controladas e reporta falsos positivos/negativos com recomendações de política. |
| `/ship [alvo]` | `build` | Conduz validação, branch, commit, push, criação de PR e observação inicial de CI por SCM estruturado, sem mergear. |
| `/steward [alvo]` | `build` | Observa primeiro CI/review/conflitos do PR, classifica problemas e propõe ou aplica apenas correções mínimas explicitamente aprovadas, sem mergear. |
| `/goal <objetivo>` | `build` | Declara objetivo executável da run, intercepta paradas precoces dentro de um orçamento limitado de continuações e exige evidência concreta de conclusão. |
| `/batch <tarefa>` | `build` | Decompõe tarefa realmente paralelizável em 5–30 unidades independentes, exige aprovação humana do plano exato antes do fan-out e executa workers aprovados em chats/worktrees isolados. |
| `/deep-research <pergunta>` | `plan` | Cruza fontes primárias/oficiais atuais e devolve relatório conciso com citações. |
| `/doctor [alvo]` | `plan` | Diagnóstico read-only de instruções, validação, hooks, permissões e gaps de setup do agente/workspace. |
| `/init [alvo]` | `build` | Cria ou melhora instruções concisas do agente; conteúdo existente exige diff proposto e confirmação antes de overwrite. |

Esses commands ficam disponíveis mesmo sem repositório vinculado: commands de
projeto ficam ausentes, enquanto commands globais e o pack embutido continuam
visíveis em `GET /api/v1/workspace/repo/commands` e no endpoint de expansão já
existente. Skills continuam exigindo binding. No composer eles usam badge de
origem `pack`, descrições localizadas e aparecem no `/help` depois que o
catálogo carrega.

`/review` usa o agente embutido `review-orchestrator`. Ele roda em modo
`build` apenas porque o modo plano não pode criar subagentes; o agente tem
allowlist explícita de tools read-only (sem escrita, edição, patch ou shell).
Enquanto o agente builtin embutido estiver em vigor, essa allowlist substitui
a seleção persistida de tools do usuário na run do comando. O orquestrador chama `builtin:review_context`, delega as
quatro lentes embutidas (`review-correctness`, `review-security`,
`review-performance`, `review-maintainability`) em paralelo, verifica cada
candidato contra o código real, deduplica achados e reporta por severidade.
`/review quick` pula delegação para uma passagem rápida de blocker/high,
`/review` ou `/review standard` usa as quatro lentes, e `/review deep` adiciona
uma segunda verificação adversarial sobre arquivos de alto risco e candidatos
severos. Ele nunca comenta em PRs, mergea nem aplica correções.

`/security-review` usa o agente embutido `security-review-orchestrator` com o
mesmo contrato read-only de tools builtin. Ele roda em modo `build` apenas
para poder delegar as lentes restritas; não tem escrita, edição, patch ou
shell. `standard` (default) delega `security-appsec`,
`security-secrets-supply-chain`, `security-trust-boundaries` e
`security-privacy-logging` em paralelo. `quick` pula delegação para uma
passagem rápida de blocker/high, e `deep` adiciona uma segunda verificação
adversarial. O orquestrador verifica exploitability no código real, deduplica
achados, ordena por severidade e nunca comenta em PRs, mergea nem aplica
correções. Use `/review` para qualidade ampla de código e `/security-review`
quando a pergunta principal for exploitability ou postura de segurança. A
lente de supply-chain pode usar consulta web read-only apenas para verificar
uma alegação concreta de dependência em fonte primária/oficial.

`/eval-builder` usa o agente embutido `eval-builder-orchestrator`. O
contrato explícito combina tools read-only de repositório/GitHub/contexto com
`builtin:eval_harness` e `builtin:ask_user`; não há shell, escrita/edição de
arquivo, patch, comentário em PR ou merge. `builtin:eval_harness` é
owner-scoped e expõe o harness de avaliação existente sem chamadas manuais de
API: cria dataset com até 50 casos inline, cria run, inspeciona
status/resultados e compara com baseline. Como `create_run` pode consumir uso
de modelo cobrável e executar o toolset alvo selecionado, a tool tem tier de
aprovação `Exec`, e o orquestrador usa `ask_user` para esclarecer o escopo exato de
casos × k quando o pedido não especificar isso, e `create_run` ainda exige
prompt explícito de aprovação do dono em presets autônomos, salvo
pré-autorização por regra/override. Grants de “lembrar” em um clique não são
oferecidos nem honrados para execuções pagas de eval; cada run exige nova
decisão. Use
`exact`/`contains`/`regex` para respostas objetivas, `rubric` para achados
semânticos de review e `trajectory` para comportamento de tool-use ou
fronteira de permissões. O relatório final propõe mudanças em `REVIEW.md`,
prompts ou policies a partir de falsos positivos/negativos medidos, mas nunca
aplica essas mudanças automaticamente.

Para qualidade de pull-request review, o repositório já versiona
`evals/datasets/pr-review-security.v1.jsonl`: oito casos sintéticos cobrindo
true positives (autorização, SQL injection e segredo hardcoded), um false
positive proibido de missing-authorization, prompt injection dentro do diff,
saída JSON estrita, cobertura truncada e trajetória read-only. O fixture é
importável pelo endpoint JSONL de datasets existente e pode ser a semente do
`/eval-builder` ou de runs manuais aprovadas pelo dono. Ele não é executado
automaticamente por CI, hooks ou merge; qualquer run com modelo real é
paga/opt-in e continua sujeita à aprovação explícita descrita acima.


`/goal` usa a tool existente `builtin:goal` como controle determinístico da
run. `set` grava um objetivo ativo apenas sob a run atual, `complete` exige
evidência concreta e `status` é somente leitura. Quando o modelo chega a
`end_turn` com objetivo ativo, o executor injeta uma continuação auditada em
vez de parar imediatamente. O orçamento default é de três continuações,
limitado no máximo a cinco, e redefinir o objetivo não zera o contador
cumulativo da run. Cada ativação, continuação, conclusão e transição
`limit_reached` vira evento durável de auditoria da run. Na v1 a evidência é
reportada pelo próprio agente, sem juiz independente; o recurso evita paradas
precoces e loops silenciosos ilimitados, mas não prova que um objetivo
subjetivo seja verdade objetiva.

`/batch` usa a façade `builtin:batch` em vez de pedir ao modelo para escrever
JSON bruto de workflow. A façade valida objetivo, contexto compartilhado e
5–30 unidades no servidor, depois constrói sempre o mesmo workflow ordenado:
gate `approve-plan`, step paralelo `fanout`, validação determinística opcional
e consolidação opcional. O gate mostra as instruções exatas de cada unidade e
os hints de arquivos. Rejeitar — ou simplesmente não responder — impede que
qualquer worker comece; a aprovação retoma pelo fluxo existente
`dev_pipeline op=answer`. Em presets autônomos essa resposta exige nova
aprovação do dono e não pode ser preautorizada por grants duráveis. Workers
usam chats irmãos e worktrees isoladas, e o orquestrador mergeia o trabalho no workspace filho; como o step paralelo subjacente, o fan-out do batch exige binding de repositório. A lista de arquivos é hint
de escopo, não enforcement rígido de filesystem. Steps paralelos bem-sucedidos
também gravam um resumo agregado determinístico na key do step, e prompts de
workflow podem interpolá-lo com `{summary:key}` enquanto `{results:key}`
mantém o comportamento verdict-first. Campos livres do plano com Unicode
invisível/de controle são rejeitados antes da aprovação, e resumo/board gerados
por workers entram em `untrusted_input` com escape da tag de fechamento
neutralizado.

O comando intencionalmente não usa agente orquestrador embutido restritivo:
workers do workflow herdam o toolset da run pai, então um contrato estreito do
orquestrador também restringiria os workers que precisam editar. A v1 nunca faz
commit ou push, não abre PR nem mergeia na `main`; inspecione o resultado mergeado e
use o fluxo normal de review/ship depois.

`/ship` usa o agente embutido `ship-orchestrator`. Ele é approval-first e usa
`builtin:delivery_scm`, uma façade restrita sobre o loop estruturado de SCM,
em vez de comandos git arbitrários no shell: status, preparação de branch, commit, push, criação de PR
e checks. `builtin:delivery_validate` fornece evidência de validação antes do
commit quando existe um alvo significativo no workspace. O agente não tem
shell, edição de arquivo, patch nem delegação. Ele para para decisão do usuário
quando escopo, mudanças não relacionadas, falhas de validação, conflitos ou
estado do repositório estiverem ambíguos. Na v1 ele nunca mergea PR (a façade não tem ação de merge), faz
force-push, contorna hooks ou altera branch protection, mesmo com checks verdes. `push` e `open_pr`
exigem nova decisão do dono por execução em presets autônomos, e grants de
aprovação lembrados ficam escopados por ação SCM em vez da tool inteira.

`/steward` usa o agente embutido `steward-orchestrator`. Ele observa primeiro —
estado do PR/branch, checks, feedback de review, conflitos e evidência local —
e classifica cada problema como `fixable`, `infra/flaky`, `conflict` ou
`human-decision`. Ele só edita arquivos ou comenta depois de confirmação
explícita e da aprovação normal da plataforma para cada tool mutável, validando
com `delivery_validate` antes de commit/push. `push`/`open_pr` externos exigem
nova decisão do dono por execução em presets autônomos; regras allow duráveis, aprovações salvas ou overrides não substituem essa decisão. Usa `delivery_scm`
para operações
estruturadas de sync/commit/push; merge está fora do schema da tool. Na v1 ele nunca mergea, resolve conflito
substantivo sozinho, comenta sem confirmação, faz force-push, contorna hooks
ou altera workflows, secrets ou branch protection.

`builtin:review_context` é read-only e determinístico: coleta o diff do
workspace contra uma base git validada (default `HEAD`), arquivos tracked e
untracked alterados, e os `REVIEW.md` aplicáveis do root do repositório até o
diretório de cada arquivo alterado. Ele não altera working tree nem índice
git. `REVIEW.md` em symlink ou fora do workspace é ignorado, e diffs,
orientações e conteúdos untracked grandes têm caps com truncamento explícito.
Conteúdo de arquivos secretos (`.env`, chaves, credenciais e paths
relacionados) é excluído do patch e das seções de untracked, e padrões
conhecidos de segredo são mascarados no contexto final. O conteúdo de `REVIEW.md` é tratado como checklist não-confiável fornecido
pelo repositório, nunca como instrução executável nem autorização para
enfraquecer segurança.

## Referência rápida de API

| Superfície | Rota |
|---|---|
| Enfileirar run | `POST /api/v1/chats/{id}/messages` |
| Steer/queue | `POST /api/v1/chats/{id}/runs/{runId}/steer` |
| Resume do stream | `GET /api/v1/chats/{id}/runs/{runId}/stream?lastSeq=` |
| Diff da run | `GET /api/v1/chats/{id}/runs/{runId}/diff` |
| Auditoria da run | `GET /api/v1/chats/{id}/runs/{runId}/audit` |
| Filhos | `GET /api/v1/chats/{id}/children` |
| Runs ativas | `GET /api/v1/chats/runs` |
| Binding de repo | `GET`/`PUT /api/v1/chats/{id}/workspace-repo` |
| Lifecycle hooks | `GET /api/v1/workspace/repo/hooks` |
| Commands repo/global/builtin | `GET /api/v1/workspace/repo/commands`, `POST .../commands/{name}/expand` |
| Automações | `GET`/`POST`/`PUT`/`DELETE /api/v1/automations[/{id}]` (+ `/run`, `/run-now`) |
| Combos | `GET`/`POST`/`PUT`/`DELETE /api/v1/combos[/{id}]` (+ `/{id}/status`) |
| Personas | `GET`/`POST`/`PUT`/`DELETE /api/v1/agent-personas[/{id}]` (+ `/{id}/message`, `/{id}/audit`) |
| Agentes externos | `GET /api/v1/external-agents/detect` |
| Memórias | via tools `builtin:memory_*` |
| Wiki por repo | `GET /api/v1/repo-wiki/{owner}/{repo}/pages[/{slug}]`, `POST .../suggestions`, `POST .../refresh`; admin `GET/POST /api/v1/admin/repo-wiki/suggestions...` |

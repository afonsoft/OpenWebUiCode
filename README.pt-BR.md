# Open-WebUI+Code — .NET (Edição Agente de Código)

Migração do [Open WebUI](https://github.com/open-webui/open-webui) para
**.NET 10 · C# 14 · Blazor WebAssembly** (SvelteKit + FastAPI → ASP.NET Core + Blazor),
fiel ao layout e à configuração do original — **estendida numa plataforma completa de
agente de codificação** no espírito do [opencode](https://github.com/sst/opencode):
conversas vinculadas a repositório rodando em worktrees git dedicadas, sub-agentes
em paralelo, steer no meio da run, memória durável, rotinas agendadas, IDE no
estilo VS Code e pipeline de revisão em worktree.

[![CI Build & Test](https://github.com/afonsoft/OpenWebUiCode/actions/workflows/ci-build-test.yml/badge.svg)](https://github.com/afonsoft/OpenWebUiCode/actions/workflows/ci-build-test.yml)
[![Code Quality](https://github.com/afonsoft/OpenWebUiCode/actions/workflows/code-quality.yml/badge.svg)](https://github.com/afonsoft/OpenWebUiCode/actions/workflows/code-quality.yml)
[![Security Scan](https://github.com/afonsoft/OpenWebUiCode/actions/workflows/security-scan.yml/badge.svg)](https://github.com/afonsoft/OpenWebUiCode/actions/workflows/security-scan.yml)
[![Accessibility Audit](https://github.com/afonsoft/OpenWebUiCode/actions/workflows/a11y-audit.yml/badge.svg)](https://github.com/afonsoft/OpenWebUiCode/actions/workflows/a11y-audit.yml)
[![Quality Gate](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=alert_status)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Bugs](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=bugs)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Vulnerabilities](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=vulnerabilities)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Code Smells](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=code_smells)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Coverage](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=coverage)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Duplicated Lines](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=duplicated_lines_density)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Maintainability Rating](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=sqale_rating)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Reliability Rating](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=reliability_rating)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Security Rating](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=security_rating)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Technical Debt](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=sqale_index)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)
[![Lines of Code](https://sonarcloud.io/api/project_badges/measure?project=afonsoft_open-webui&metric=ncloc)](https://sonarcloud.io/project/overview?id=afonsoft_open-webui)

> **English version:** [README.md](README.md)

## Visão

**Visão de negócio:** transformar o Open WebUI em uma control plane confiável para
agentes de codificação, tanto para uso individual quanto em equipe: cada execução de
código fica isolada em sua própria worktree de repositório, auditável por eventos
duráveis, revisável antes do merge e segura por meio de limites explícitos de permissão.

**Visão técnica:** preservar a paridade com o Open WebUI upstream enquanto o fork .NET
evolui como um runtime modular de agentes. Domínio e contratos de aplicação permanecem
independentes de framework; a infraestrutura concentra persistência, providers, sandbox
e integrações externas; a API hospeda a orquestração durável; o cliente Blazor permanece
como uma interface operacional fina.

## Open WebUI (original) vs opencode vs oh-my-pi vs este fork

O roadmap de agente foi benchmarked contra o [opencode](https://github.com/sst/opencode)
(incl. o fork [alltomatos/opencode](https://github.com/alltomatos/opencode) —
veja a [análise completa](docs/analise-fork-alltomatos-opencode.md)) e o
[oh-my-pi](https://github.com/can1357/oh-my-pi), cujo desenho de árvore de
sessões, advisor e ferramentas de contexto guiou várias features abaixo.

| Capacidade | Open WebUI | opencode | oh-my-pi | **Este fork (.NET/Blazor)** |
|---|---|---|---|---|
| Chat + streaming,<br>multi-provider | ✅ Ollama/OpenAI,<br>RAG/pipelines | ✅ qualquer LLM<br>via gateway | ✅ multi-provider<br>(TUI) | ✅ paridade +<br>OmniRoute-friendly |
| Repo/workspace<br>por sessão | ❌ workspace<br>único | ✅ por projeto | ✅ por projeto | ✅ **worktree git por<br>chat** — escopo<br>estrito, global<br>nunca vaza |
| Sub-agentes /<br>sessões paralelas | ❌ | ✅ task tool<br>+ sessions | ✅ task agents<br>`.md` declarativos | ✅ `delegate_task`<br>(+ `*.agent.md`),<br>depth ≤3, isolado<br>em worktree |
| Engine de workflow<br>declarativo | ❌ | ❌ | ❌ | ✅ `run_workflow` — steps llm/<br>parallel/tool/validate/<br>commit/gate, condições<br>`when`, workflows nomeados |
| Revisão antes<br>do merge | ❌ | ✅ orquestrador<br>revisa diffs | ❌ | ✅ `worktree_diff` /<br>`worktree_merge` +<br>auto-merge opt-in |
| Steer/queue no<br>meio da run | ❌ | ✅ steer/queue<br>durável | ❌ | ✅ `…/runs/{id}/steer`<br>(steer + queue) |
| Memória durável<br>do agente | ❌ | ✅ tools de memória<br>+ auto-sync | ✅ tools de memória | ✅ `memory_save` /<br>`memory_search` +<br>destilação 6h `auto:*` |
| Rotinas /<br>lembretes | ❌ | ✅ routine tool<br>+ scheduler | ❌ | ✅ `routine`/`reminder`<br>+ agenda `once` |
| Tool de lista<br>de tarefas | ❌ | ✅ todo write | ✅ | ✅ `todo_write`,<br>ids estáveis |
| Compactação<br>de contexto | ❌ | ✅ auto-resumo | ✅ auto + sob demanda,<br>com poda | ✅ resumo LLM + poda<br>+ digest + recuperação<br>`history://` |
| Árvore pai/filho<br>de runs | ❌ | ✅ árvore de<br>sessions | ✅ árvore de<br>sessions | ✅ árvore na sidebar<br>+ badge + marcadores<br>no pai |
| Console de runs<br>paralelas | ❌ | ✅ | ✅ | ✅ "Runs ativas"<br>na sidebar |
| Run sobrevive<br>fechar o browser | parcial | ✅ | ✅ | ✅ server-side +<br>`Last-Event-ID` |
| Ramificação de<br>sessão (fork de<br>qualquer turno) | ❌ | ❌ | ✅ `parentId` +<br>`/fork` | ✅ árvore `ParentId`/<br>`Leaf` + "ramificar<br>daqui" + resumo |
| Papéis de modelo<br>+ fallback | ❌ modelo único | parcial | ✅ `modelRoles` +<br>`fallbackChains` | ✅ `tasks`/`memory` /<br>`advisor` + mapa de<br>capacidades (visão) |
| Tiers de aprovação<br>de tools | aprovar-tudo<br>binário | ✅ modelo de<br>permissão | ✅ tier + política<br>por tool + override | ✅ `Read`/`Write`/`Exec`,<br>fail-closed, override<br>por tool |
| Advisor /<br>watchdog | ❌ | ❌ | ✅ 2ª opinião<br>read-only | ✅ advisor inspeciona<br>runs + watchdog<br>substitui runs<br>travadas |
| Contexto dirigido<br>pelo agente | ❌ | parcial | ✅ `checkpoint`/`rewind`,<br>`context_notes`,<br>`new_context` | ✅ mesmo trio + poda<br>+ `history://` |
| Config em camadas<br>+ proveniência | env + UI admin | parcial | ✅ env>runtime>overlay><br>project>global | ✅ global/admin/user<br>+ origem por chave |
| Agentes<br>declarativos | ❌ | ✅ AgentUI | ✅ `.md` + frontmatter | ✅ `*.agent.md` (tools,<br>model, spawns) via<br>`delegate_task` |
| Modo plan →<br>saída estruturada | ❌ | ✅ modos<br>plan/build | ❌ | ✅ `/plan` → **SPEC SDD**<br>markdown; `plan_exit`<br>valida + persiste em<br>`.openwebui/plans/` |
| Anexos de mídia<br>no chat | ✅ uploads | parcial | ❌ | ✅ thumbnails no<br>composer, inline +<br>ampliar, análise<br>por visão |

## Screenshots

| Seletor Adaptive/Fusion | Par Leader + Sidekick |
|---|---|
| ![Fusion como primeiro item do seletor](docs/screenshots/fusion-selector.png) | ![selects de Leader e Sidekick](docs/screenshots/fusion-pair.png) |

| Leader delegando ao sub-agente | Resposta fusion revisada |
|---|---|
| ![builtin_delegate_task em execução](docs/screenshots/fusion-delegation.png) | ![run fusion concluída](docs/screenshots/fusion-completed.png) |

| Sub-agentes delegados em paralelo | Árvore de sessões + marcadores |
|---|---|
| ![delegate_task criando duas runs filhas](docs/screenshots/delegate-parallel.png) | ![marcadores no pai + árvore](docs/screenshots/parent-notify.png) |

| Console de runs ativas | Sub-sessão com link pro pai + aprovação |
|---|---|
| ![runs ativas na sidebar](docs/screenshots/runs-parallel.png) | ![card de aprovação no chat filho](docs/screenshots/subsession-approval.png) |

| Binding de repo por chat | Rotinas e lembretes |
|---|---|
| ![seletor de repositório do workspace](docs/screenshots/repo-binding-picker.png) | ![página de automações](docs/screenshots/automations.png) |

| IDE estilo VS Code | Combos de modelos | Agentes e personas |
|---|---|---|
| ![workbench da IDE](docs/screenshots/ide-workbench.png) | ![Configurações → Combos](docs/screenshots/settings-combos.png) | ![Configurações → Agentes](docs/screenshots/settings-agents.png) |

| Chat (claro/escuro) | Painel Workspace | Terminal PTY |
|---|---|---|
| ![chat](docs/screenshots/chat-light.png) | ![workspace](docs/screenshots/workspace-panel.png) | ![terminal](docs/screenshots/terminal.png) |

| Regras de permissão v2 | Autenticação |
|---|---|
| ![Configurações → Permissões](docs/screenshots/settings-permissions.png) | ![auth](docs/screenshots/auth-light.png) |

## Recursos de agente (novos — camada aditiva sobre a paridade upstream)

- **Orquestrador de dev server-side (`dev_pipeline` / `run_workflow`)** — um
  prompt de chat pode disparar uma pipeline durável que roda inteira no
  servidor: implementar → testar → validar → commitar (+ push opcional),
  reportando de volta ao chat pai. `run_workflow` declara grafos de steps —
  `llm`, `parallel` (fan-out para workers irmãos isolados em worktree, com
  board de coordenação `pipeline_board` e merge no join), `tool`, `validate`,
  `commit`, `gate` (aprovação humana que estaciona a run até a resposta) —
  com condições `when:` (`passed:key`/`failed:key`), steps `optional`,
  `timeout_sec` por step, workflows nomeados por usuário, composição `sub`
  e retry cirúrgico por item no resume. Runs travadas são detectadas por um
  watchdog de heartbeat e substituídas ao longo da cadeia de modelos.
- **Par de modelos Adaptive/Fusion** — primeiro item do seletor de modelos do
  chat: uma ref virtual `fusion:{leader}>{sidekick}` cujo **Leader**
  (raciocínio, plano, revisão) orquestra a run enquanto todo sub-agente criado
  via `delegate_task` roda por padrão no **Sidekick** mais barato. As duas
  escolhas são restritas ao catálogo efetivo de `/api/models` — revalidadas no
  servidor contra refs forjadas; o par persiste por chat (`ModelsJson`) e por
  navegador (`webui.model`, `webui.fusion.{leader,sidekick}`), passa pelo gate
  de budget nos dois modelos, injeta automaticamente o toolset de orquestração
  (`delegate_task`, `team_task`, `team_message`, `team_status`,
  `agent_catalog`, `run_result`, `todo_write`) mais um prompt de coordenação,
  e publica uma fase `fusion` + nota com o par ativo. Os sub-agentes se
  comunicam pela lista de tarefas do time e pelas caixas de mensagem dos
  membros; o Leader mantém as decisões difíceis e escreve a resposta final.
- **`delegate_task`** — cria chat filho + run server-side: `wait:false` retorna
  `childRunId` na hora, `wait:true` (padrão) bloqueia até 300s; parâmetros `repo`
  e `persona` (uma Skill do workspace como system prompt); profundidade ≤ 3;
  cada sub-agente herda o repo do pai mas trabalha na sua **worktree exclusiva**.
- **Worktrees de repo por chat** — vincular um chat a `owner/repo` cria uma
  worktree exclusiva (`workspaces/{user}/worktrees/{owner}__{repo}/{chatId}`,
  branch `chat/{chatId}`) sobre um checkout base compartilhado; a resolução é
  estrita por chat — conversa nova nunca herda o binding global. Desvincular,
  arquivar ou deletar libera a worktree; o checkout base sai de disco quando
  ninguém mais referencia, e um base divergente se recupera sozinho (HEAD
  divergente preservado em `backup/*`).
- **Três modos de agente** — seletor no composer `chat` / `plan` / `build`:
  `chat` é sem repo (tools de workspace negadas), `build` exige repo vinculado
  (`PATCH` 400 sem binding; desvincular derruba `build`→`chat`; `plan_exit` só
  promove a `build` com binding). O gate de workspace cobre `delegate_task`,
  `lsp_*` e `skill`; o hook de formatação honra o `FormatCommand` do binding.
- **Decisões autônomas** — presets `smart`/`auto`/`always-allow` respondem
  sozinhos a prompts `ask_user` que trazem opções (opção recomendada, senão a
  primeira) sem pausar a run; cada escolha automática emite evento auditável
  `decision_auto`.
- **Workspace mobile** — alvos de toque e chips que colapsam mantêm o painel
  workspace, o seletor de repo e a IDE alcançáveis em telas pequenas.
- **`run_result` / `worktree_diff` / `worktree_merge`** — colhe resultados assíncronos,
  revisa o diff do filho e faz merge explícito (ou `auto_merge` opt-in).
- **Steer e queue** — `POST /api/v1/chats/{id}/runs/{runId}/steer` injeta mensagem
  do usuário numa run viva (`steer` = próxima fronteira de turno, `queue` = quando ociosa).
- **Memória do agente** — `memory_save`/`memory_search`/`memory_learn` com escopo
  global ou por repositório, bloco `<agent_memory>` injetado automaticamente; scheduler de 6h destila fatos
  duráveis em memórias `auto:*` com watermark e opt-out por usuário.
- **Wiki por repositório** — chats com binding recebem `<repo_context>` budgeted
  via DeepWiki (somente repos públicos), wiki organizacional aprovada e índice
  compacto de memory/wiki `.agents`/`.claude`; cobertura ausente vira sugestões
  bootstrap aprovadas por admin e gerenciadas em `/customize/wiki`.
- **Rotinas e lembretes** — tool `routine` (list/create/update/delete/run_now,
  `once`/`interval`/`daily`/`weekly`) e `reminder` (dispara notificação
  `automation.reminder`) sobre o engine de Automações embutido.
- **Compactação de contexto** — quando o histórico cresce, o pipeline resume os
  turnos antigos pelo modelo configurado e mantém um cutoff em kv por chat.
- **Modo plan → SPEC SDD** — o modo `plan` (ou o slash builtin `/plan`) analisa
  o requisito em read-only e emite uma SPEC SDD completa em markdown: metadata,
  user story, escopo, requisitos `RF-###`, critérios BDD, task plan, DoD e
  perguntas abertas. O `plan_exit` valida a estrutura (planos incompletos são
  recusados com as seções faltantes), persiste em `.openwebui/plans/` e só
  promove a `build` após aprovação do usuário.
- **Papéis de modelo + cadeias de fallback** — modelos dedicados para `tasks`
  (títulos, follow-ups, tags, compactação), `memory` (destilação) e `advisor`;
  cada papel resolve por mapa de capacidades (ex.: visão) com cadeia de
  fallback ordenada, configurável por camada.
- **Tiers finos de aprovação de tools** — cada tool declara `Read`/`Write`/
  `Exec` (fail-closed `Exec`); overrides por tool do usuário podem relaxar,
  nunca enfraquecer um deny da tool.
- **Run advisor (watchdog)** — um modelo secundário read-only revisa o
  transcript vivo, inspeciona o workspace com tools próprias de leitura e
  injeta orientação no meio da run — sem poder de aprovação ou mutação.
- **Contexto dirigido pelo agente** — par de tools `checkpoint`/`rewind`
  (marca → explora → colapsa), `context_notes` (notebook por ramo que sobrevive
  ao rollover) e `new_context` (compactação sob demanda); poda mecânica elide
  tool results superados e URIs `history://` recuperam turnos pré-compactação.
- **Ramificação de chat** — mensagens formam árvore (`ParentId`/`LeafMessageId`);
  "ramificar daqui" forka qualquer turno num chat irmão, com resumo do ramo
  abandonado.
- **Agentes declarativos** — arquivos `*.agent.md` (frontmatter: tools, model,
  spawns) descobertos no repo definem sub-agentes nomeados, invocáveis por
  `delegate_task(agent: "…")`.
- **Configuração em camadas** — settings efetivos resolvem por
  global → admin → usuário com proveniência por chave.
- **Pipeline de memória** — consolidação agendada destila resultados de sessões
  nas camadas de memória durável reinjetadas em runs novas.
- **Anexos de mídia no chat** — thumbnails de imagem/vídeo dentro do composer,
  tamanho inline adequado após o envio, clique para ampliar; imagens anexadas
  são sempre analisadas junto ao prompt por um modelo com visão.
- **Combos de modelos (failover)** — estratégias `priority` / `round-robin` /
  `priority-round-robin` sobre listas ordenadas de modelos, limites RPM/TPM
  compartilhados e cooldown por modelo; escopo por usuário ou global de admin,
  gerenciados em Configurações → Combos.
- **Personas de agente** — personas nomeadas (system prompt, modelo, nível de
  guardrail, allowlist de tools) acionáveis via canais/hooks, com log de
  auditoria por persona.
- **Registro de agentes externos** — detecta CLIs de agente locais (Claude
  Code, Codex, OpenCode, Devin, Gemini) e os integra em runs delegadas.
- **Escopo global `~/.agents`** — skills, commands e `mcp.json` descobertos em
  `~/.agents` e nas pastas `.claude`/`.agents` do projeto, mesclados ao
  catálogo do workspace.
- **Forms multi-pergunta do `ask_user`** — um prompt carrega várias perguntas
  com `options`/`multiple`/`reject`; presets de autonomia respondem cada uma.
- **Tool calls em paralelo** — tools marcadas `SafeInParallel` executam em
  concorrência dentro de uma única rodada do provider.
- **Resiliência de provider** — retry com backoff, continuação em
  `finish_reason=length` e recuperação de context-overflow dentro do pipeline
  da run; avisos de billing em fake-200 (provider devolve HTTP 200 com corpo
  "sem créditos") são reclassificados como 402 para a cadeia de modelos cair
  no próximo provider em vez de exibir o aviso como resposta.
- **Superfícies headless/API** — modo `--headless` one-shot (JSON Lines em
  stdout, exit code = status da run), `POST /api/v1/rpc` (JSON-RPC 2.0) e host
  ACP stdio (`src/OpenWebUI.Acp`) para integração com editores; runs por
  webhook via `AutomationHook` provider-aware com verificação HMAC.
- **PR review automatizado** — hooks de automação GitHub provider-aware para
  `pull_request` executam orquestração read-only de review, publicam artifacts
  versionados e um único comentário-resumo idempotente no PR; security review
  dedicado e datasets/runner de evals versionados ficam disponíveis como camada opt-in.
- **Messaging gateway** — canais Telegram, Slack e Microsoft Teams com validação
  de assinatura/JWT, pairing obrigatório, dedup, respostas em thread/conversa,
  comandos de controle (`status`, `stop`/`cancel`, `respond`) e notificações de
  atenção; aprovações de tools mutáveis continuam somente na web autenticada.
- **Runs duráveis** — eventos de run persistidos, replay de checkpoint e
  heartbeat ownership: uma run viva sobrevive a restart da API e retoma no
  drain.
- **Passos da run + uso/custo** — feed de passos por agente, wrap-up do último
  passo e metadata de uso/custo por run; a aba **Mudanças** do workspace mostra
  o diff da run incluindo alterações commitadas pelo agente.
- **Expansão de commands** — expansão server-side de slash commands do
  repo/workspace com overrides por run.
- **Failover de busca web** — modo `auto` alterna entre providers configurados
  com cooldown por provider.
- **Saída de tool limitada** — resultados grandes transbordam para um arquivo
  gerenciado (`builtin:big_output`) em vez de inundar a janela de contexto.
- **View de fonte markdown** — toggle view/source e copiar nas mensagens do
  assistente.
- **Vault criptografado de secrets de agente** — secrets chave→valor (global de
  admin + override por usuário) criptografados em repouso com ASP.NET Core Data
  Protection e injetados nas superfícies de processo do agente, com escopos
  opcionais por secret (`shell`, `terminal`, `eval`, `scm`); secrets legados sem
  escopo mantêm todos por compatibilidade. Escopos reduzem a exposição, mas não
  são um proxy de credenciais. O token do GitHub da integração entra por padrão.
- **Loop visual do browser** — tools de browser via Playwright
  (`browser_navigate`/`browser_observe`/`browser_act`/`browser_screenshot`)
  com OCR local para loops de raciocínio visual.
- **Redesign das Configurações** — seções categorizadas (Combos, Agentes,
  Manutenção, …) com barra de salvar unificada.
- **Retenção** — expurgo diário (runs de automação >90d, notificações >60d, steers
  de runs terminais >30d) + prune de worktrees órfãs + WAL checkpoint + VACUUM
  semanal; a aba **Manutenção** das configurações adiciona retenção de
  chats/memórias com dry-run e "executar agora".
- **Hierarquia de chats** — `ParentChatId`/`ParentRunId`, `GET /chats/{id}/children`,
  árvore aninhada na sidebar, marcadores de conclusão postados no chat pai.
- **Sidekicks persistentes** — `delegate_task` com `persistent` + `sidekick_id`
  reutiliza um chat filho nomeado (persistido via kv) com `SidekickGate`
  serializado; profiles builtin `explore`/`general`, alias `max_nesting` e
  alternância fg/bg de aprovação (`approve-mutations`/`allow-readonly`).
- **Carregamento diferido de tools** — tiers core/deferred (opt-in
  `BuiltinTools:Deferred`) mantêm o system prompt enxuto: índice
  `## Available on demand` + a tool `builtin_tool_search` revela schemas sob
  demanda e as funde por iteração; MCPs deferem por volume de servidores.
- **Plan mode v2** — tool builtin `write_plan`, prompt de 5 fases e
  `GET /workspace/repo/plans`; planos aprovados são salvos em
  `.openwebui/plans/`.
- **Hooks de ciclo de vida** — hooks de comando (`{matcher, command}`) e de
  prompt em `PreToolUse`/`PostToolUse`/`Stop`/`SessionStart`/`SessionEnd`/
  `SubagentStop`/`Notification`/`UserPromptSubmit`/`PreCompact`, configurados
  via `.openwebui/hooks.json`; hooks de workspace/repo só executam depois que
  o hash exato do conteúdo é aprovado para o escopo usuário+repo/path, e
  hooks sem trust são auditados como `untrusted` sem bloquear a run. Decisões
  de bloqueio injetam notas de steering na rodada seguinte.
- **Sonda de prompt injection** — resultados de tools passam por scan
  determinístico read-only antes de voltar ao modelo. Conteúdo suspeito é
  preservado, mas marcado com aviso compacto de dado não confiável; auditorias
  carregam só metadados. Ligada por padrão e configurável por admin em
  `/api/v1/configs/prompt_injection_probe`.
- **Permissão inteligente (juiz LLM)** — preset `smart` auto-responde pedidos
  de baixo risco e escala o restante por um classificador LLM por run, com
  nonce no prompt e dedup por sessão.
- **Execução em sandbox** — `Sandbox:Enabled` confina `shell_exec`/jobs e
  hooks `command` de ciclo de vida em `bubblewrap` (home fake, ro-binds, rede
  off) atrás de um proxy de allowlist de domínios; exclusões de tools por
  escopo (`lifecycle_hook` isenta hooks deliberadamente) e preset `autonomous`
  correspondente; `GET /api/v1/system/sandbox` expõe o status.
- **Permissões v2** — regras ordenadas do usuário `{ação, recurso glob, efeito}`
  (última correspondência vence) avaliadas entre as policies de admin e os
  presets de risco; respostas "Sempre" persistem como `SavedApproval`s por
  workdir, revogáveis individualmente; fronteira `external_directory` cobre
  tools de arquivo + `apply_patch`; tudo gerenciado em Configurações →
  Permissões (screenshot abaixo).
- **Pacote de loop do agente** — footer de paralelismo nos resultados de tools,
  `unseen_messages` (steers pendentes), `instant_context` via execução
  restrita (XML `<ANSWER>`), `extend_context` com budget (pula 1 compactação
  emergencial, teto 2), watchdog de stall com nudge (threshold 4) e keepalive
  de prompt-cache durante aprovações.
- **Otimização de tokens** — as imagens Docker trazem RTK (edição OSS) e
  Caveman (`scripts/install-token-optimizers.sh` também instala manualmente);
  `shell_exec` reescreve comandos via `rtk rewrite` depois dos gates de
  aprovação/risco e comprime saídas grandes de shell em foreground/background
  com CCR recuperável do Caveman. Admin → Configurações → Features tem toggles
  master/RTK/Caveman; proxy de providers fica intencionalmente fora do caminho
  padrão.

Detalhes por funcionalidade (com screenshots): [docs/pt/RECURSOS-AGENTE.md](docs/pt/RECURSOS-AGENTE.md) · [docs/en/AGENT-FEATURES.md](docs/en/AGENT-FEATURES.md) · Referência de comandos slash: [docs/pt/COMANDOS-SLASH.md](docs/pt/COMANDOS-SLASH.md) · [docs/en/SLASH-COMMANDS.md](docs/en/SLASH-COMMANDS.md)

## Recursos clássicos (paridade upstream)

- **Chat** com streaming SSE (Ollama / OpenAI-compat), anexos, 👍/👎,
  edição, regeneração, título/follow-ups/tags gerados por LLM
- **Runs desacopladas** — a resposta roda no servidor; fechar/recarregar a aba não
  interrompe; ao reabrir, o cliente reanexa com replay por `Last-Event-ID`
- **Notificações** — toast in-app, Notification API e Web Push (VAPID)
- **Streaming de tools + gate de aprovação** — `tool_call`/`tool_result` no SSE,
  presets de aprovação por conversa (readonly/aprovar/sempre/**auto por risco**
  LOW-MED-HIGH), negar com instrução pro modelo corrigir a rota
- **Tools builtin** — `shell_exec` + jobs em background, `file_*` (list/read/grep/
  glob/write/edit com diff), `code_interpreter`, `fetch_url`, `web_search`,
  `generate_image`/`generate_video`, `browser_screenshot`, `ask_user`,
  `n8n_list_workflows`/`n8n_trigger`, `todo_write`, `skill`, `lsp_*`, `plan_exit`
- **Painel Workspace** — Tasks, Changes (diff git), Jobs, MCPs, Terminal (PTY) e
  Info da run; redimensionador arrastável; tela cheia em `/ide`
- **Modos Chat/Plan/Build** + modos de permissão; **checkpoints e revert**;
  **pause/resume** de runs; slash commands vindos das skills do repo
- **RAG, Knowledge, Arena, Canais/Notas/Calendário, Admin (usuários, conexões,
  servidores MCP, integrações), i18n em 8 locales, shell PWA offline**

## Estrutura do repositório

| Caminho | Responsabilidade |
|---|---|
| `src/OpenWebUI.Domain` | Entidades e estado de domínio independentes de framework |
| `src/OpenWebUI.Application` | DTOs, contratos e interfaces de serviço compartilhados entre API/cliente |
| `src/OpenWebUI.Infrastructure` | EF Core/SQLite, providers, tools de agente, SCM/worktrees, sandbox, memória, automações e serviços operacionais |
| `src/OpenWebUI.Api` | Minimal APIs, orquestração durável de runs, SSE/SignalR, autenticação e hosting do WASM |
| `src/OpenWebUI.Client` | UI Blazor WebAssembly, painéis de workspace, streaming de chat e telas de configuração |
| `src/OpenWebUI.Acp` | Host ACP stdio para integração com editores |
| `src/OpenWebUI.Mcp` | Servidor MCP que expõe capacidades do Open WebUI a agentes externos |
| `tests/` | Testes NUnit de API/infraestrutura e testes bUnit do cliente |
| `docs/` | Arquitetura, deploy, CI/CD, recursos de agente, análises e SPECs entregues |
| `.specs/` | SPECs SDD em andamento; SPECs entregues são arquivadas em `docs/specs/` |
| `tools/`, `scripts/` | Drift guards de CI, verificações de qualidade, harnesses de performance e utilitários de manutenção |

## Início rápido

```bash
dotnet restore OpenWebUI.slnx
dotnet build OpenWebUI.slnx --configuration Release
dotnet run --project src/OpenWebUI.Api   # http://localhost:8080
```

Docker (`:3032 → :8080`) — imagem **multi-arch (amd64 + arm64)** publicada no
[Docker Hub](https://hub.docker.com/r/afonsoft/open-webui) e no GHCR:

```bash
docker run -d -p 3032:8080 -v openwebui-data:/data afonsoft/open-webui
# ou compose com a imagem publicada (sem clone)
curl -LO https://raw.githubusercontent.com/afonsoft/OpenWebUiCode/main/docker-compose.hub.yaml
docker compose -f docker-compose.hub.yaml up -d
# ou build a partir do fonte
docker compose up -d --build
```

O `docker-compose.prod.yaml` traz um layout de produção com watchtower para
auto-update (poll de 5min).

Guia completo de deploy: [docs/pt/DEPLOY-DOCKER.md](docs/pt/DEPLOY-DOCKER.md) ·
[docs/en/DEPLOY-DOCKER.md](docs/en/DEPLOY-DOCKER.md)

## Testes

```bash
dotnet test OpenWebUI.slnx   # 3000+ testes de API + testes de cliente (NUnit)
```

Gate de cobertura via Coverlet + ratchet (`.ci/coverage-baseline.txt` só sobe).

| Suíte | Escala | Medição de cobertura |
|---|---:|---|
| API + infraestrutura | 3.500+ testes NUnit | XML do Coverlet, excluindo cliente/testes/migrations/código gerado |
| Cliente WASM | 184 testes bUnit/NUnit | Executada na mesma solução; o assembly do cliente fica fora do gate de linha |
| Baseline do gate | ratchetado para cima na `main` | 89,87% linha / 77,82% branch no baseline atual |


## Qualidade e CI

| Workflow | O que cobre |
|---|---|
| `ci-build-test.yml` | Build Release, todos os testes + gate de cobertura (Coverlet + ratchet de baseline em `.ci/`), drift guards do WASM, freshness do Tailwind, build Docker, gate de admissão |
| `a11y-audit.yml` | axe-core + smoke de usabilidade/visual (Playwright, mobile+desktop) |
| `chat-e2e.yml` | E2E de chat com provider real (gate por secrets, sai verde sem `LLM_*`) |
| `code-quality.yml` | Qodana + [SonarCloud](https://sonarcloud.io/project/overview?id=afonsoft_open-webui) |
| `security-scan.yml` | CodeQL (C#+JS), gitleaks, actionlint+zizmor, OSV-Scanner, hadolint, Snyk, Trivy |
| `scorecard.yml` | OpenSSF Scorecard (SARIF, semanal) |
| `perf.yml` | Teste de carga semanal — harness aiohttp em `tools/perf/` + gate de rps agregado |
| `release.yml` | Tag `vX.Y.Z` → artefatos + imagem multi-arch (amd64+arm64) GHCR + Docker Hub |
| `dockerhub-overview.yml` | Sincroniza `docs/dockerhub/overview.md` para o Docker Hub (manual) |
| `cleanup-artifacts.yml` | Limpeza noturna de artifacts com mais de 30 dias |

Mapa completo de pipelines e ferramentas: [docs/pt/CI-CD.md](docs/pt/CI-CD.md) ·
[docs/en/CI-CD.md](docs/en/CI-CD.md)

## Documentação

- [docs/pt/RECURSOS-AGENTE.md](docs/pt/RECURSOS-AGENTE.md) — detalhes do modo agente (PT-BR)
- [docs/en/AGENT-FEATURES.md](docs/en/AGENT-FEATURES.md) — agent platform details (EN)
- [docs/pt/COMANDOS-SLASH.md](docs/pt/COMANDOS-SLASH.md) — referência detalhada dos comandos slash (PT-BR)
- [docs/en/SLASH-COMMANDS.md](docs/en/SLASH-COMMANDS.md) — detailed slash command reference (EN)
- [docs/pt/MIGRACAO-DOTNET.md](docs/pt/MIGRACAO-DOTNET.md) — mapa de paridade upstream → .NET · [EN](docs/en/DOTNET-MIGRATION.md)
- [docs/pt/architecture/architecture.md](docs/pt/architecture/architecture.md) — arquitetura (Mermaid, PT-BR) · [EN](docs/en/architecture/architecture.md)
- [docs/pt/architecture/implementation-status.md](docs/pt/architecture/implementation-status.md) — status das fatias arquiteturais · [EN](docs/en/architecture/implementation-status.md)
- [docs/pt/runbooks/agentic-observability.md](docs/pt/runbooks/agentic-observability.md) — runbook operacional de runs agentic · [EN](docs/en/runbooks/agentic-observability.md)
- [docs/analise-fork-alltomatos-opencode.md](docs/analise-fork-alltomatos-opencode.md) — análise do fork do opencode que guiou o roadmap de agente
- `.specs/` — SPECs em andamento; `docs/specs/` — SPECs entregues
- [CHANGELOG.md](CHANGELOG.md)

## Star History

[![Star History Chart](https://api.star-history.com/chart?repos=afonsoft/OpenWebUiCode&type=date&legend=bottom-right)](https://www.star-history.com/?repos=afonsoft%2FOpenWebUiCode&type=date&legend=bottom-right)

## Licença

MIT — ver [LICENSE](LICENSE). Fork do [Open WebUI](https://github.com/open-webui/open-webui); termos de licença do upstream preservados em [LICENSE_NOTICE](LICENSE_NOTICE)/[LICENSE_HISTORY](LICENSE_HISTORY).

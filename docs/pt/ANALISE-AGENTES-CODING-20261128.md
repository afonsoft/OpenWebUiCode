# Análise comparativa de coding agents — OpenWebUiCode vs Claude Code, Devin, OpenCode, Cursor, Antigravity e CLIs open-source


> 🇺🇸 [English version](../en/ANALYSIS-CODING-AGENTS-20261128.md)
**Data:** 2026-11-28  
**Autor:** Devin  
**Escopo:** tools, system prompt/harness, permissões, contexto, memória, subagentes, verificação e UX de colaboração.  
**Método:** documentação oficial, repositórios open-source (`opencode`, `openai/codex`, `google-gemini/gemini-cli`, `aider`) e análises públicas de engenharia reversa. Para Claude Code/Cursor/Antigravity, que são fechados, não foi feita interceptação nem contorno de proteção; achados de engenharia reversa são marcados como **não-oficiais** e usados só como direcionamento de design.

## 0. Sumário executivo

O OpenWebUiCode já está muito mais avançado do que um clone simples de chat: tem 60+ builtins, modos `chat/plan/build`, sandbox `bwrap`, classificadores determinísticos e LLM de risco, hooks de lifecycle, compactação, checkpoints/rewind, memória durável/instincts, skills, MCP, ACP, agentes declarativos, delegação síncrona/assíncrona/fork/persistente, teams, workflows declarativos, busca semântica, LSP, browser interativo e integração com GitHub.

Os maiores gaps **não** são mais “ter subagente”, “ter plan mode”, “ter MCP” ou “ter permissões”. Os gaps restantes são de qualidade de harness:

1. **Orientação automática do repositório**: o agente ainda depende de busca reativa (`code_search`, `grep`, LSP) em vez de começar com um mapa compacto e cacheado da arquitetura/simbolos relevantes, como o repo map do Aider e os índices/search do Cursor.
2. **Verificação browser com evidência completa**: o browser interativo navega/observa/age/screenshot, mas não produz trace, vídeo, console, rede e assertions como artefato de verificação estilo Antigravity/Devin testing agent.
3. **Artifacts de colaboração assíncrona**: planos, diffs, walkthroughs e evidências ainda não são entidades first-class revisáveis com feedback inline e estados de aprovação; o Antigravity faz disso o centro da colaboração.
4. **Adaptação de prompt por modelo/família**: OpenCode e Codex têm prompts distintos por família/modelo; Cursor também adapta prompts por modelo. O OpenWebUiCode tem composição modular static/dynamic, mas quase nenhuma variante comportamental por modelo.
5. **Evals de harness**: Gemini CLI mantém evals específicos para tool use, memory, subagents, plan mode, prompt injection, sandbox, parallel tools etc. O OpenWebUiCode tem muitos testes unit/integration, mas não um harness de evals comportamentais versionado para medir regressão de prompt/tools.

As SPECs propostas estão em `.specs/` como **Draft**:

- `SPEC-20261128-repo-orientation-map.md`
- `SPEC-20261128-browser-verification-artifacts.md`
- `SPEC-20261128-artifact-review-loop.md`
- `SPEC-20261128-model-prompt-variants.md`
- `SPEC-20261128-agent-evals.md`

## 1. Baseline atual do OpenWebUiCode

Evidências do código em `main`:

| Área | Estado atual |
| --- | --- |
| Tools | 60+ builtins em `src/OpenWebUI.Infrastructure/ChatTools/Tools`: arquivos, shell, jobs, browser, LSP, notebooks, PDF/SQLite/archive, GitHub, memória, skills, specs, workflows, teams, worktrees, imagem/vídeo, contexto, checkpoint etc. |
| Modos | `chat`, `plan`, `build` em `PermissionRuleset`; plan permite leitura/plan artifacts e nega externas; execução passa por aprovação. |
| Permissões | `PermissionRuleEvaluator`, `SavedApprovals`, `CommandRiskClassifier`, `ToolCallRiskClassifier`, sandbox `bwrap` com escopo/domínios e modo `autonomous` só dentro do sandbox. |
| Hooks | lifecycle hooks command/prompt, endpoints de list/update/test, hook de compactação, format hook. |
| System prompt | `ChatPipeline.DefaultSystemPrompt` compõe identity/tracking/autonomy/untrusted input; contributors static/dynamic separam cache; project instructions, memórias, skills, repo binding, modo, tool index diferido entram por contributors. |
| Memória | `memory_save/search/learn/reflect`, memsync global/repo, extração de instincts pós-run. |
| Subagentes | `delegate_task` com chat filho, wait/background, fork/fork-background, persistent sidekick, repo/branch remoto, persona, agent declarative, merge e external CLIs. |
| Teams/orquestração | `team_task/message/status`, `dev_pipeline`, `run_workflow` com steps `llm/parallel/tool/validate/commit/gate/sub`, worktrees e gates humanos. |
| Contexto | compactação, eviction `history://`, context snapshot/recovery/usage/compact, deferred tool index, prompt cache tier static/dynamic. |
| Busca | `code_search` híbrido lexical+embeddings com RRF; LSP diagnostics/symbols/references/hover; grep/glob/read. |
| Browser | sessão Playwright isolada por chat; navigate/observe/act/close/screenshot; OCR/self-healing; budget de ações. |
| Interop | MCP, ACP host stdio, external agents (`claude`, `codex`, `devin`, `gemini`, `opencode`), webhooks/automations/n8n. |

## 2. Evidências por ferramenta

### 2.1 Claude Code

**Fontes oficiais:** documentação de subagents e tools (`code.claude.com/docs/en/sub-agents`, `/tools-reference`).  
**Fontes não-oficiais:** repositórios/writeups públicos de engenharia reversa de prompts; usados só como hipótese de design.

Principais mecanismos observados/documentados:

- **Subagentes com contexto isolado**: cada subagent tem system prompt, tool access e permissões próprias; o principal delega com base na descrição. Explore/Plan são read-only e evitam poluir o contexto principal.
- **Progressive disclosure de skills/subagents**: descrições curtas ficam no contexto principal; o corpo/system prompt só carrega quando invocado. A documentação alerta quando descrições passam de 15k tokens.
- **Permissões por regra de tool/specifier**: `ToolName(specifier)` em settings, hooks, CLI flags, SDK e frontmatter de skills.
- **Hooks**: ações determinísticas em eventos do ciclo de vida; recomendação oficial de colocar guardrails em hooks, não em instruções de prompt.
- **Engenharia reversa não-oficial**: análises públicas descrevem prompt assembly modular com seções static/dynamic, boundary de cache, tool prompts detalhados e variantes por agentes. Isso reforça a importância de composição de prompt e economia de cache, mas não é fonte normativa.

**Comparação:** OpenWebUiCode já implementa a maior parte estrutural: subagentes, agents declarativos, hooks, prompt contributors e cache static/dynamic. Oportunidades restantes: evals comportamentais e adaptação explícita por modelo.

### 2.2 Devin

**Fontes oficiais:** `docs.devin.ai/product-guides/automations`, `/work-with-devin/advanced-capabilities`, `/work-with-devin/devin-mcp`.

- **Managed Devins**: coordenador quebra trabalho em sessões filhas com VMs isoladas, monitora, troca mensagens, resolve conflitos e consolida.
- **Dynamic workflows**: orquestração estruturada, resumível e gravada como script quando fan-out/pipeline tem dependências.
- **Automations**: eventos Slack/Teams/GitHub/Linear/schedules/webhooks disparam sessões ou alimentam sessões persistentes.
- **Knowledge/playbooks/secrets/integrations**: memória organizacional e execução padronizada.
- **Colaboração assíncrona**: sessões continuam fora do turno atual, com notificações e inspeção de eventos.

**Comparação:** OpenWebUiCode já tem teams, workflows declarativos, automations/webhooks e memória. A diferença prática restante é menos orquestração e mais **superfície de revisão**: Devin transforma trabalho longo em artefatos/PRs/evidências fáceis de revisar.

### 2.3 OpenCode

**Fontes:** documentação oficial (`opencode.ai/docs`) e código aberto local `afonsoft/opencode` (`packages/opencode/src/session/prompt/*.txt`, `src/tool/*`).

- **Prompt por família/modelo**: arquivos `default.txt`, `anthropic.txt`, `gpt.txt`, `gemini.txt`, `codex.txt`, `beast.txt`, `kimi.txt`, `plan.txt`; seleção em `session/system.ts`.
- **System prompts muito opinativos**: concisão extrema, não agir sem pedido, usar ferramentas especializadas, paralelizar leitura independente, não destruir worktree suja, formato final escaneável.
- **Permissões declarativas ordenadas**: regras `{action, resource, effect}` com `allow/deny/ask`, wildcards, último match vence; ações incluem read/edit/shell/webfetch/subagent/skills.
- **Agents em Markdown/JSONC**: frontmatter define mode, model, permissions e corpo vira system prompt; modes primary/subagent.
- **LSP/tools explícitas**: read/grep/glob/edit/write/shell/task/skill/webfetch/lsp/plan/todo.
- **Histórico/tasks por sessão**: task list estruturada e recuperável.

**Comparação:** OpenWebUiCode já portou grande parte. O gap claro é **model-specific prompt adaptation**: hoje o prompt é majoritariamente único, enquanto OpenCode trata diferenças de família como parte do harness.

### 2.4 Cursor / Cursor CLI

**Fontes oficiais:** `cursor.com/docs/cli/using`, `/docs/cli/reference/permissions`, `/docs/agent/tools/search`, blogs de semantic indexing.

- **Modes**: Agent/Plan/Ask no CLI e editor; Plan refine abordagem antes de codar; Ask é read-only.
- **Cloud handoff**: prompt com `&` vai para cloud agents e continua em web/mobile.
- **Rules**: `.cursor/rules`, `AGENTS.md` e `CLAUDE.md` combinados.
- **Permissions**: tokens `Shell(command)`, `Read(glob)`, `Write(glob)`, `WebFetch(domain)` em config global/projeto.
- **Semantic search e Instant Grep**: Cursor documenta indexação local/segura, semantic search como ganho médio de 12,5% em accuracy, e Explore subagent para buscas paralelas sem poluir o contexto principal.
- **Engenharia reversa não-oficial:** writeups de 2025/2026 relatam system prompt grande com XML sections, tool schemas e adaptação por modelo; tratar como indício, não verdade canônica.

**Comparação:** já temos semantic search e explore/researcher agents. O gap é transformar índice em **orientação inicial proativa** e otimizar warm-start/refresh, não apenas responder buscas sob demanda.

### 2.5 Google Antigravity

**Fontes oficiais:** `antigravity.google/docs/agent`, `/docs/artifacts`, `/docs/browser`, `/docs/features`.

- **Agent Manager**: múltiplas conversas/agents em paralelo.
- **Artifacts como interface central**: implementation plans, diffs, diagrams, images, browser recordings e widgets interativos; usuário revisa milestones em vez de cada tool call.
- **Feedback inline em artifacts**: usuário comenta/ajusta plano ou código antes da execução continuar.
- **Browser verification**: agent abre app, interage, inspeciona console/network errors, tira screenshots, grava browser session e verifica visualmente antes de finalizar.
- **Dynamic workflows**: `/run-workflow` gera script Python que orquestra muitos agents, com aprovação e visualização de fases.

**Comparação:** OpenWebUiCode já tem run_workflow e browser tools, mas não tem artifact-first collaboration nem evidência browser completa. É a diferença de UX/harness mais importante observada.

### 2.6 OpenAI Codex CLI

**Fontes:** `openai/codex` open-source, `codex-rs/core/*prompt*.md`, documentação oficial de sandbox/approvals.

- **Prompts por versão/modelo**: `gpt_5_1_prompt.md`, `gpt_5_2_prompt.md`, `gpt-5.2-codex_prompt.md`, `gpt-5.1-codex-max_prompt.md` etc.
- **Sandbox nativo por OS**: comandos herdam limites de filesystem/network; approval policy separado do enforcement técnico.
- **Execpolicy**: regras avaliam comandos antes de execução; objetivo é reduzir approval fatigue sem abrir mão de boundary técnico.
- **Modos/non-interactive**: CLI interativa, `codex exec`, review, MCP, AGENTS.md.

**Comparação:** OpenWebUiCode já tem sandbox `bwrap` e classificadores; não precisa copiar execpolicy no curto prazo. A lição mais aplicável é prompt versionado por modelo/família.

### 2.7 Gemini CLI

**Fontes:** `google-gemini/gemini-cli` open-source, `docs/cli/system-prompt.md`, `docs/core/subagents.md`, diretório `evals/`.

- **System prompt override/export**: `GEMINI_SYSTEM_MD` substitui o prompt; `GEMINI_WRITE_SYSTEM_MD` exporta o default; variáveis `${AgentSkills}`, `${SubAgents}`, `${AvailableTools}`, `${toolName}_ToolName` compõem prompt customizado.
- **Subagents em Markdown**: `.gemini/agents/*.md` com frontmatter; system prompt no corpo; ferramentas restritas; delegação automática.
- **Checkpointing, memory hierárquica, extensions, MCP, sandboxing**.
- **Evals extensos**: arquivos para plan mode, subagents, memory, hierarchical memory, prompt injection MCP, sandbox recovery, automated tool use, parallel tools, shell efficiency/safety, skill extraction, frugal reads/search, snapshot fidelity etc.

**Comparação:** OpenWebUiCode tem bons testes de unidade/integração, mas não uma camada de evals comportamentais com llm-judge e cenários adversariais versionados. Este é um gap estratégico: toda mudança de prompt/tool atualmente é validada por testes determinísticos, mas não por regressão comportamental do agente.

### 2.8 Aider

**Fontes:** documentação `aider.chat/docs/repomap.html`, `git.html`, código `aider/repomap.py`.

- **Repo map compacto**: tree-sitter extrai classes/funções/assinaturas importantes; cache SQLite `.aider.tags.cache`; token budget (`--map-tokens`); ranking por relevância e arquivos mencionados.
- **Repo map sempre enviado**: o LLM recebe visão global do repo em cada pedido e escolhe arquivos para ler.
- **Git-native workflow**: commits automáticos pequenos e `/undo` fácil.
- **Model split**: architect/editor/weak models para planejar, editar, resumir.

**Comparação:** checkpoints/rewind já cobrem parte do git-native safety. O gap real é o repo map automático. Não precisamos copiar tree-sitter pesado: podemos usar LSP + índice existente + heurísticas de ranking; tree-sitter fica como backend opcional futuro.

### 2.9 OpenHands

**Fontes:** documentação `docs.openhands.dev/sdk` e repo local de Agent Canvas/docs.

- **Event-driven agent loop**: actions/observations como event stream; conversas e workspaces remotos via Agent Server.
- **Condenser**: compressão da história quando o contexto cresce.
- **Security analyzer**: classificação LOW/MEDIUM/HIGH/UNKNOWN antes de ação; confirmation policy como `ConfirmRisky()`.
- **Skills/microagents e runtime sandboxed**.
- **DefenseClaw/docs recentes**: integração de governança/scan de skills/MCP e evidência de auditoria.

**Comparação:** já temos eventos, compactação, classificadores e sandbox. A melhoria potencial é auditoria/evidência unificada, mas ela aparece dentro das SPECs de artifacts/evals; não justifica SPEC separada agora.

## 3. Matriz de gaps

| Capacidade | Claude | Devin | OpenCode | Cursor | Antigravity | Codex | Gemini | Aider | OpenHands | OpenWebUiCode | Gap |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Plan/ask/build modes | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | parcial | ✓ | ✓ | — |
| Sandbox enforcement | parcial | ✓ infra | parcial | parcial | n/a IDE | ✓ forte | ✓ | — | ✓ | ✓ bwrap | — |
| Permission rules finas | ✓ | ✓ produto | ✓ excelente | ✓ | ✓ | ✓ execpolicy | ✓ policies | — | ✓ risk analyzer | ✓ | — |
| Hooks lifecycle | ✓ | interno | ✓ | parcial | workflows | parcial | ✓ | — | ✓ | ✓ | — |
| Subagents especializados | ✓ | ✓ managed | ✓ | ✓ Explore | ✓ browser/subagents | parcial | ✓ | — | ✓ | ✓ | — |
| Teams/parallel orchestration | ✓ recent | ✓ forte | parcial | cloud agents | ✓ Agent Manager | cloud/tasks | parcial | — | ✓ server | ✓ teams/workflows | — |
| Semantic code search | parcial | interno | parcial/LSP | ✓ forte | ✓ IDE | parcial | parcial | parcial | parcial | ✓ híbrido | falta warm orientation |
| Repo map automático | — | n/a | parcial via LSP | implícito index | IDE index | — | — | ✓ excelente | — | ✗ | **alto** |
| Model-specific prompts | provável/não-oficial | interno | ✓ explícito | ✓/não-oficial | n/a | ✓ explícito | override/export | edit formats | agents | parcial | **alto** |
| Browser visual/interativo | limitado | ✓ forte | — | — | ✓ excelente | — | extensões | — | ✓ | ✓ básico+OCR | falta evidence/assertions |
| Browser console/network/trace/video | — | ✓ implícito | — | — | ✓ documentado | — | DevTools ext | — | parcial | ✗ | **alto** |
| Artifact-first review | parcial | ✓ forte | não central | diff/checkpoints | ✓ excelente | PR/tasks | parcial | diffs | ✓ canvas | parcial | **alto** |
| Eval harness comportamental | interno | interno | parcial | interno | interno | interno | ✓ público forte | — | benchmarks | ✗ | **alto** |
| ACP/interop | parcial | MCP próprio | ACP | ACP | Gemini ecosystem | MCP | MCP | — | ACP | ✓ ACP/external agents | — |

## 4. Priorização recomendada

### P0 — alto impacto e alinhado ao produto

1. **Repo orientation map** — melhora praticamente toda run em repo grande. Reduz exploração cega, tokens e latência. Deve reutilizar `WorkspaceIndexService`, LSP e cache existentes; tree-sitter opcional futuro.
2. **Browser verification artifacts** — transforma browser de tool interativa em evidência auditável: console, network, assertions, trace/video, relatório. Fundamental para UI work e validação autônoma.
3. **Agent eval harness** — antes de mexer em prompts/model variants, criar régua comportamental. Sem isso, mudanças de prompt são opinião, não engenharia.

### P1 — alto impacto, depende de base anterior

4. **Model prompt variants** — começar pequeno: adapters por família com instruções de tool use/verbosity/editing, medidos pelos evals. Não duplicar prompts inteiros.
5. **Artifact review loop** — first-class artifacts para plan/diff/verification/walkthrough com feedback inline e gates. Depende parcialmente de browser verification para artifacts de evidência.

### Não priorizar agora

- **Reimplementar permissões/sandbox/hooks/subagents**: já existem e são comparáveis ou mais completos que os concorrentes.
- **Tree-sitter completo para AST edit/search**: já foi avaliado em `SPEC-20261128-ast-tools` e pulado por custo de dependência; repo map pode usar LSP/index primeiro.
- **Execpolicy estilo Codex**: nossa combinação bwrap + classificadores + approval memory já cobre o objetivo; revisitar apenas se houver approval fatigue medida.
- **Copiar prompts proprietários literalmente**: além de instável/legalmente arriscado, prompts são específicos de modelo e ferramenta. O correto é extrair princípios e medir com evals.
- **Cloud handoff/mobile cloud agents**: arquitetura de produto diferente; OpenWebUiCode self-hosted já tem runs server-side e ACP.

## 5. SPECs criadas

Cada SPEC é Draft e precisa de revisão/aprovação antes de implementação:

| SPEC | Problema central | Resultado esperado |
| --- | --- | --- |
| `SPEC-20261128-repo-orientation-map.md` | agente começa “cego” em repo grande | mapa compacto cacheado/incremental injetado ou disponível no primeiro turno |
| `SPEC-20261128-browser-verification-artifacts.md` | browser não gera evidência técnica completa | assertions, console/network, trace/vídeo e relatório auditável |
| `SPEC-20261128-artifact-review-loop.md` | colaboração ainda é transcript-centric | artifacts first-class com feedback inline/gates |
| `SPEC-20261128-model-prompt-variants.md` | prompt único para modelos com comportamentos distintos | adapters por família/versionados, medidos por evals |
| `SPEC-20261128-agent-evals.md` | sem régua comportamental para prompt/tools | harness de evals versionado com cenários adversariais e comparação antes/depois |

## 6. Referências principais

- Claude Code subagents: https://code.claude.com/docs/en/sub-agents
- Claude Code tools reference: https://code.claude.com/docs/en/tools-reference
- Devin advanced capabilities: https://docs.devin.ai/work-with-devin/advanced-capabilities
- Devin automations: https://docs.devin.ai/product-guides/automations
- Devin MCP: https://docs.devin.ai/work-with-devin/devin-mcp
- OpenCode agents: https://opencode.ai/docs/agents/
- OpenCode permissions: https://opencode.ai/docs/permissions/
- OpenCode tools: https://opencode.ai/docs/tools/
- Cursor CLI using: https://cursor.com/docs/cli/using
- Cursor CLI permissions: https://cursor.com/docs/cli/reference/permissions
- Cursor search: https://cursor.com/docs/agent/tools/search
- Cursor semantic search: https://cursor.com/blog/semsearch
- Cursor secure indexing: https://cursor.com/blog/secure-codebase-indexing
- Antigravity agent: https://antigravity.google/docs/agent/
- Antigravity artifacts: https://antigravity.google/docs/artifacts/
- Antigravity browser: https://antigravity.google/docs/browser/
- Codex sandbox/approvals: https://learn.chatgpt.com/docs/sandboxing
- Gemini CLI system prompt: https://github.com/google-gemini/gemini-cli/blob/main/docs/cli/system-prompt.md
- Gemini CLI subagents: https://geminicli.com/docs/core/subagents/
- Gemini CLI evals: https://github.com/google-gemini/gemini-cli/tree/main/evals
- Aider repo map: https://aider.chat/docs/repomap.html
- Aider git integration: https://aider.chat/docs/git.html
- OpenHands agent architecture: https://docs.openhands.dev/sdk/arch/agent
- OpenHands security: https://docs.openhands.dev/sdk/guides/security

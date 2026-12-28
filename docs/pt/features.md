# Funcionalidades

> 🇺🇸 [English version](../en/features.md)

Status detalhado de paridade com o upstream: ver `docs/pt/MIGRACAO-DOTNET.md`.

## Implementado

- **Auth**: registro/login JWT, chaves de API `sk-*`, primeiro usuário = admin, página de auth fiel ao upstream.
- **Chat**: conversas com streaming (SSE), anexos, avaliação 👍/👎, edição e regeneração por mensagem, follow-ups, autocomplete de prompts, compartilhamento público (`/s/{id}`).
- **Sidebar**: fixados, pastas, menu de contexto por chat, busca, seções, rail recolhida, menu do usuário.
- **Modelos**: seletor dropdown agrupado por provider; modelos custom; conexões Ollama/OpenAI gerenciadas ou semeadas por env.
- **Usuários**: perfil, senha, chaves; admin de usuários (`/admin`).
- **Workspace**: prompts, modelos custom, arquivos (`/workspace`).
- **Notas** (`/notes`), **Memórias**, **Arquivados** (`/archived`).
- **Tarefas**: geração de título, follow-ups e tags via LLM (`/api/v1/tasks`).
- **IDE/LSP**: diagnósticos (squiggles + painel Problems), hover e símbolos via language servers por workdir — `Lsp:*` config (defaults csharp-ls, typescript-language-server, pylsp, vscode-json-languageserver; binários ausentes degradam para `unavailable`).
- **Web IDE** (`/ide`): workbench estilo VS Code — views Explorer/Busca/SCM/Outline/Zen, tabs de editor, painéis laterais Chat/PRs/Testes, diff git do workspace, terminal PTY real via WebSocket + xterm.js.
- **Runs desacopladas**: a resposta roda no servidor — recarregar a aba reanexa com replay do stream; eventos duráveis + heartbeat ownership fazem a run sobreviver a restart da API; pause/resume cooperativo; `delegate_task` para subtarefas.
- **Resiliência de provider**: retry com backoff, continuação em `finish_reason=length`, recuperação de context-overflow; tool calls `SafeInParallel` em concorrência; saída de tool limitada com arquivo de overflow (`builtin:big_output`).
- **Combos de modelos**: listas ordenadas com estratégias `priority`/`round-robin`/`priority-round-robin`, limites RPM/TPM e cooldown por modelo; escopo usuário ou global (Settings → Combos).
- **Refs de modelo adaptativas**: `fusion:{L1,L2}>{S1,S2}` (orquestração Leader/Sidekick com cadeias de fallback), `chain:{m1,…}` (fallback intra-run) e `adaptive:{m1,…,m4}` (pool de 2–4 com memória por chat — preferido que falha 3× cede o início ao último que funcionou, sonda de 30min re-tenta o M1); fases publicadas no stream.
- **Personas de agente**: perfis nomeados (system prompt, modelo, guardrails, allowlist de tools) com dispatch por canais/hooks e log de auditoria (Settings → Agentes).
- **Agentes externos**: detecção de CLIs locais (Claude Code, Codex, OpenCode, Devin, Gemini) habilitáveis por usuário; escopo global `~/.agents` mescla skills/commands/`mcp.json` ao workspace.
- **Agent tools builtin**: 30+ tools (`shell_exec` + jobs, `file_*` com diff, `code_interpreter`, `web_search` com failover `auto`, `fetch_url`, `todo_write`, `ask_user` multi-pergunta, `delegate_task`, `agent_catalog`, `apply_patch`, `browser_screenshot`, `browser_navigate`/`browser_act`/`browser_observe`/`browser_close` (sessão Playwright por chat, auto-install/auto-bake de Chromium na imagem, self-healing por texto/OCR tesseract), `generate_image`/`generate_video`, `memory_*`, `routine`/`reminder`, `skill`, `lsp_*`, `checkpoint`/`rewind`, `context_notes`, `new_context`, `context_save`/`context_recovery`/`context_compact` (snapshots versionados por chat), `plan_exit`, `worktree_diff`/`worktree_merge`, n8n), gate de aprovação por preset e risco LOW-MED-HIGH.
- **Painel Workspace** no chat: tabs Tasks/Changes (diff da run)/Jobs/MCPs/Info, divisor arrastável.
- **Slash commands**: `/` no composer — prompts do workspace + skills/commands do repo vinculado, com expansão server-side e overrides por run.
- **Mentions `@`**: `@query` no composer lista arquivos do repo vinculado e referências (chips, dirs-first, debounce, seleção por teclado).
- **Trigger `!` de skills**: `!` no composer lista o catálogo efetivo de skills, respeita denials/restrições e injeta o conteúdo da skill selecionada no prompt.
- **Customize hub** (`/customize`): abas Knowledge (notas organizacionais/pessoais com pin, trigger e escopo por repo), Skills (catálogo unificado global/pessoal/repo, importação e deny admin), MCPs e Wiki.
- **Session Insights v2**: classificação heurística XS–XL/categoria/issues/timeline por chat, análise LLM sob demanda com action items aplicáveis e agregados admin.
- **Secrets de agente**: vault chave→valor (global admin + override por usuário) criptografado em repouso com ASP.NET Core Data Protection, injeção com escopos (`shell`, `terminal`, `eval`, `scm`) e `GITHUB_TOKEN` da integração incluído por padrão. Credenciais de conectores e signing secrets de automation hooks usam o escopo interno `server`: são resolvidas somente pelo broker server-side auditado, nunca injetadas em processos do agente e nunca retornadas pela API.
- **Configurações**: modal com seções categorizadas (Geral, Conta, Memórias, Modelos, Combos, Agentes, Conexões, Admin, Manutenção, …) e barra de salvar unificada.
- **Manutenção**: retenção de chats/memórias por usuário com dry-run e execução manual (Settings → Manutenção).
- **Prompt base**: system prompt de qualidade injetado pelo servidor antes do system do modelo custom.
- **Canais em grupo** com realtime SignalR (`/ws`), menção `@modelo`, typing/presence.
- **Knowledge/RAG**: coleções, embeddings, retrieval vetorial híbrido (cosseno + BM25).
- **Contexto de repositório/wiki**: cadeia DeepWiki → wiki organizacional interna → índice de arquivos curados; consulta DeepWiki somente para repos públicos verificados, sugestões de wiki com aprovação admin, bootstrap em background e UI em `/customize/wiki`; DeepWiki MCP também é semeado como servidor global default.
- **i18n**: 8 locales com troca sem reload.
- **PWA**: manifest + service worker dual-cache (shell network-first / framework cache-first fingerprinted), offline-safe.
- **Voz**: STT/TTS/Call via Web Speech API no navegador, com fallback/engines server-side configuráveis (Whisper para STT; ElevenLabs/Azure para TTS).
- **Geração de mídia**: imagens (OpenAI/ComfyUI) e vídeo (Sora).
- **Automações**: execuções agendadas + calendário mensal; webhooks inbound (`/api/v1/hooks/{token}`) com triggers first-class assinados de Jira, Linear e PagerDuty, dedup por provider, filtros estruturados e templates seguros com proveniência.
- **PR review automatizado**: hooks GitHub provider-aware para eventos `pull_request` opt-in, run read-only do `review-orchestrator`, artifact versionado, comentário-resumo idempotente no PR, security review dedicado opcional, inline review comments opt-in validados contra o diff (somente reviews formais `COMMENT`, com caps/dedup por fingerprint) e dataset/harness de evals versionados.
- **Messaging gateway**: canais Telegram, Slack e Microsoft Teams com validação de assinatura/JWT, pairing obrigatório, dedup, rate limit, replies em thread/conversa, comandos de controle (`status`, `stop`/`cancel`, `respond`) e notificações de atenção; aprovações de tools mutáveis continuam somente na web autenticada.
- **Superfícies headless/API**: modo `--headless`, `POST /api/v1/rpc` (JSON-RPC 2.0), host ACP stdio para editores e servidor MCP para agentes externos.
- **Auth**: OAuth/OIDC (Google/GitHub/Microsoft), SAML, LDAP, SCIM, grupos/RBAC.
- **Analytics admin**: tokens/custos/runs, leaderboard.
- **Notificações**: toast, Notification API e Web Push (VAPID).
- **Tema**: dark/light/system via `.dark` + `localStorage webui.theme`.

## Parcial / pendente (roadmap)

Boards — ver tabela de paridade. Capacidades antes listadas aqui como pendentes (Customize hub, trigger `!`, Session Insights v2 e contexto DeepWiki/wiki) já foram entregues e constam em “Implementado”.

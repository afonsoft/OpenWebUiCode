# Integrações e Extensões

> 🇺🇸 [English version](../en/plugins.md)

## Providers de IA

| Provider | Configuração |
|---|---|
| Ollama | `OLLAMA_BASE_URL` / `OLLAMA_BASE_URLS` (`;`-separados) |
| OpenAI-compatível | `OPENAI_API_BASE_URL(S)`, `OPENAI_API_KEY(S)` |

Seed de conexões acontece apenas no primeiro boot (env → tabela de conexões). Depois, gerenciadas em Configurações → Conexões.

## Superfícies de agente e automação

| Integração | Superfície |
|---|---|
| GitHub | repos, PRs, token da integração e hooks provider-aware |
| Messaging gateway | Telegram, Slack e Microsoft Teams com pairing, dedup, comandos e replies |
| Automation hooks | webhooks inbound assinados para runs agendadas/externas, incluindo triggers first-class de Jira/Linear/PagerDuty |
| n8n | listagem e disparo de workflows |
| MCP | servidores MCP admin/usuário, OAuth de MCP e servidor MCP próprio em `src/OpenWebUI.Mcp` |
| ACP | host stdio em `src/OpenWebUI.Acp` para editores |
| JSON-RPC/headless | `POST /api/v1/rpc` e modo `--headless` |
| Skills/plugins | catálogo de skills, functions/pipelines declarativas e imports admin |
| Jupyter/terminal | servidores terminal/Jupyter por proxy, spawn local configurável e PTY embutido |

## MCP: matriz de capacidades e discovery

- Após o `initialize`, o refresh persiste uma matriz sanitizada com versão de protocolo, suporte estrutural a tools/resources/prompts/logging/completions, flags `listChanged`/`subscribe`, contagem de capacidades experimentais e timestamp de captura.
- A matriz aparece como campo aditivo `capabilities` nas respostas admin/usuário de servidores MCP. Ela é autodeclarada pelo servidor e serve para diagnóstico/compatibilidade — nunca é prova de autorização nem fronteira de segurança.
- Se a matriz diz que resources ou prompts não existem, o discovery não chama `resources/list`/`prompts/list` e a tool virtual `read_resource` não é materializada por ausência de resources. Servidores legados sem matriz continuam no comportamento de probe tolerante até serem refreshed.
- Notificações MCP de mudança de lista invalidam caches de discovery best-effort enquanto a conexão curta está viva; listeners persistentes ficam fora desta fatia.
- A matriz nunca persiste headers, valores de env, instructions do servidor, argumentos/URLs, secrets ou texto livre experimental. Sampling e roots continuam fora do escopo (política abaixo); elicitation passa a ser atendida pela ponte descrita abaixo.
- Resources concretos e resource templates têm caches separados (`resources/list` vs `resources/templates/list`) e invalidação best-effort em list-change. A tool virtual `read_resource` serve apenas para URI concreta já listada; `read_resource_template` é distinta, expande somente templates descobertos e resume nome/URI/variáveis no formato model-facing sem copiar descriptions livres do servidor.
- Expansão de templates é validada client-side antes de qualquer `resources/read`: template máximo de 512 chars, até 8 variáveis, nomes até 64 chars, strings até 256 chars e URI final até 2048 chars. Variáveis ausentes/extras, tipos compostos, caracteres de controle, malformed braces, operadores reservados/explode/prefix modifiers e nomes inválidos retornam `mcp_resource_template_invalid` sem executar leitura.
- Apenas valores escalares string/number/boolean são suportados; arrays/objects e formas compostas de RFC 6570 ficam fora desta fatia. A leitura sempre é mediada pelo servidor MCP dono do template — OpenWebUiCode não busca a URI expandida diretamente.

### Elicitation bridge

- Quando uma tool MCP executa dentro de uma run de chat, o client anuncia a capacidade `elicitation` apenas em form mode — nunca url mode — e o servidor pode pedir dados estruturados ao dono no meio da chamada. Discovery, refresh, leituras de resources/prompts e callers fora de run nunca anunciam a capacidade.
- O pedido vira o mesmo gate canônico de perguntas do `ask_user` (fato durável, `question_asked`, espera limitada do dono) — sem superfície nova de UI e sem bypass de aprovação. Texto do servidor é tratado como não-confiável (scrub/truncate iguais ao ask_user).
- Escopo de schema: objeto plano com até 5 propriedades dos tipos string, number/integer, boolean ou enum de escolha única. Multi-select, objetos aninhados, arrays, url mode e schemas maiores são recusados antes de qualquer interação.
- As respostas são validadas contra o schema do servidor antes de voltar: tipo, obrigatoriedade, comprimento, faixa numérica e pertencimento ao enum. Violação, recusa, cancelamento, timeout ou reinício viram `decline`/`cancel` sem conteúdo — nunca resposta afirmativa nem dado malformado.
- Secrets nunca são preenchidos automaticamente e presets autônomos não respondem elicitation: o conteúdo sempre vem de input explícito do dono. Chamadas com a ponte viva usam timeout estendido limitado para cobrir a janela de interação; as demais seguem nos 30s.

### Roots e sampling

- Roots **nunca** é anunciado nem atendido: a capacidade foi depreciada na especificação MCP 2026-07-28 (SEP-2577) e implementá-la adicionaria superfície de ataque sem futuro. Se um servidor pedir `roots/list` mesmo assim, recebe erro de método não suportado — nenhuma URI `file://` ou caminho do host sai do client.
- Sampling permanece desabilitado e nunca é anunciado nem tratado: habilitá-lo exige opt-in explícito de admin/usuário, tetos de custo, restrição de modelos e threat review próprios (spec-04 RF-010).

## Auth corporativa e mídia

- OAuth/OIDC: Google, GitHub, Microsoft e OIDC genérico.
- SAML, LDAP e SCIM para SSO/provisioning corporativo.
- Imagens: OpenAI Images/ComfyUI; vídeo: Sora; áudio: Web Speech no navegador e providers server-side configuráveis.

## Harness de agentes

| Componente | Origem |
|---|---|
| `.devin/skills/` | catálogo `afonsoft/skills` (spec-driven: orchestrator, write-specs, execute-specs, qa-analyst, gap-analysis, code-review-and-quality, create-issues, architecture, design, diagnose, ...) |
| `.devin/blueprint.yaml` | setup de ambiente Devin (git-managed) |
| `.claude/` | harness local (rules, sub-agents, skills do repo, knowledge, memory) |

## Docker

`Dockerfile` multi-stage (SDK → publish → runtime ASP.NET). Dois compose:
`docker-compose.yaml` (só o app, lê `.env` — ver `.env.exemplo`) e
`docker-compose.full.yaml` (app + Ollama + Whisper para testes). O volume `/data`
persiste `openwebui.db` e uploads; a porta padrão publicada é `3032:8080`
(`WEBUI_PORT`).

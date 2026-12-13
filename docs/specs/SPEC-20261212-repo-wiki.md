# SPEC-20261212-repo-wiki

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `repo-wiki` |
| Type | `Feature` |
| Stack | `.NET 10, ASP.NET Core Minimal APIs, Blazor WebAssembly, EF Core/SQLite` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/devin-20261212-repo-wiki` |
| Ticket | N/A |
| Status | Done |

## 1. User Story

**As a** usuário/administrador do OpenWebUiCode
**I want** que o agente use automaticamente DeepWiki como primeira fonte de contexto de repositório, complementada por uma wiki organizacional interna por repositório e por memórias separadas por repo
**So that** cada repositório tenha contexto durável, relevante e barato em tokens, sem depender de MCP manual nem misturar memória de projetos diferentes.

**Problem context:**
Hoje o sistema já possui memória `global|repo`, arquivos `.claude/memory`/`.agents/memory`, KnowledgeNotes, orientação heurística de repo e seed do DeepWiki MCP. Entretanto: o auto-sync grava memória automática como global mesmo em chats com repo; `memory_learn` é sempre global; KnowledgeNotes não têm escopo de repositório; memórias de arquivos podem ser injetadas em massa; não existe wiki organizacional interna com aprovação; e o DeepWiki é apenas um MCP externo opcional/visível, não uma etapa interna obrigatória da cadeia de contexto.

## 2. Scope

**In scope:**
- Criar uma cadeia interna de contexto de repo executada automaticamente quando houver binding: DeepWiki primeiro, wiki organizacional interna como fallback/complemento e índice limitado de arquivos de memória/wiki do repo.
- Criar wiki organizacional interna em banco, compartilhada pela organização e separada por `owner/repo`.
- Criar workflow de sugestões automáticas/manuais com aprovação administrativa antes da publicação.
- Criar bootstrap em background para gerar sugestões iniciais quando não houver cobertura DeepWiki/wiki.
- Criar tool interna `repo_wiki` com `search`, `read`, `suggest` e `refresh`.
- Corrigir memória automática e `memory_learn` para respeitar escopo por repositório.
- Adicionar `RepoSlug` opcional em `KnowledgeNote` e filtrar injeção por repo.
- Reduzir injeção em massa de `.agents/memory`/`.claude/memory`, substituindo por índice compacto/relevante e leitura sob demanda.
- Ler `.agents/wiki/*.md` e `.claude/wiki/*.md` como fontes curadas de contexto e de geração de sugestões, sem commit automático.
- Criar UI mínima em `/customize/wiki` para páginas, sugestões, aprovação/rejeição e refresh.
- Criar endpoints REST autenticados e testes.

**Out of scope:**
- Backlinks, hierarquia completa de páginas, versionamento histórico de páginas e diff visual de revisões.
- Embeddings/vetores na v1; retrieval inicial é lexical determinístico.
- Commit/push automático de arquivos `.agents/wiki` ou `.claude/wiki`.
- Promoção automática de memórias pessoais para a wiki organizacional.
- Consulta ao DeepWiki externo para repositórios privados ou com visibilidade desconhecida.
- Alterações em `.github/workflows/`.
- Migração/remoção do DeepWiki MCP já semeado; a cadeia interna não dependerá dele.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):
- `Domain`: novas entidades `RepoWikiPage` e `RepoWikiSuggestion`; extensão de `KnowledgeNote` com `RepoSlug`.
- `Infrastructure`: serviços de acesso, retrieval, geração/bootstrap, cliente interno DeepWiki e ajustes de memória; migration EF Core.
- `Api`: endpoints públicos/admin de wiki, contributor de prompt e registros DI.
- `Client`: página `/customize/wiki`, extensão mínima de knowledge para `RepoSlug`, ApiService e i18n.
- `ChatTools`: tool interna `repo_wiki`.

**Files to read before implementing:**
- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `src/OpenWebUI.Infrastructure/Services/MemorySyncService.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/AgentMemoryBuiltinTools.cs`
- `src/OpenWebUI.Infrastructure/Services/SkillDiscoveryService.cs`
- `src/OpenWebUI.Infrastructure/Services/DeepWikiMcpSeeder.cs`
- `src/OpenWebUI.Infrastructure/Services/McpClientService.cs`
- `src/OpenWebUI.Infrastructure/Services/WorkspaceRepoService.cs`
- `src/OpenWebUI.Infrastructure/Services/GitHubService.cs`
- `src/OpenWebUI.Api/Completions/Contributors/SystemPromptContributors.cs`
- `src/OpenWebUI.Api/Completions/Contributors/KnowledgeNotesContributor.cs`
- `src/OpenWebUI.Api/Completions/Contributors/RepoOrientationContributor.cs`
- `src/OpenWebUI.Api/Endpoints/CustomizeEndpoints.cs`
- `src/OpenWebUI.Client/Pages/Customize.razor`
- `src/OpenWebUI.Client/Services/ApiService.cs`
- `src/OpenWebUI.Infrastructure/Data/AppDbContext.cs`
- `src/OpenWebUI.Domain/Entities.cs`

**Files to create or modify:**
```text
.specs/SPEC-20261212-repo-wiki.md
src/OpenWebUI.Domain/Entities.cs
src/OpenWebUI.Application/Contracts/RepoWikiContracts.cs (novo)
src/OpenWebUI.Application/Contracts/CustomizeContracts.cs
src/OpenWebUI.Infrastructure/Data/AppDbContext.cs
src/OpenWebUI.Infrastructure/Migrations/*RepoWiki*.cs (novo)
src/OpenWebUI.Infrastructure/Services/RepoWikiService.cs (novo)
src/OpenWebUI.Infrastructure/Services/RepoWikiAccessService.cs (novo)
src/OpenWebUI.Infrastructure/Services/RepoWikiSuggestionService.cs (novo)
src/OpenWebUI.Infrastructure/Services/RepoWikiSyncService.cs (novo)
src/OpenWebUI.Infrastructure/Services/DeepWikiClientService.cs (novo)
src/OpenWebUI.Infrastructure/Services/RepoContextService.cs (novo)
src/OpenWebUI.Infrastructure/Services/MemorySyncService.cs
src/OpenWebUI.Infrastructure/Services/SkillDiscoveryService.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/RepoWikiBuiltinTool.cs (novo)
src/OpenWebUI.Infrastructure/ChatTools/Tools/AgentMemoryBuiltinTools.cs
src/OpenWebUI.Api/Completions/Contributors/RepoContextContributor.cs (novo)
src/OpenWebUI.Api/Completions/Contributors/KnowledgeNotesContributor.cs
src/OpenWebUI.Api/Completions/Contributors/SystemPromptContributors.cs
src/OpenWebUI.Api/Endpoints/RepoWikiEndpoints.cs (novo)
src/OpenWebUI.Api/Endpoints/CustomizeEndpoints.cs
src/OpenWebUI.Api/Program.cs
src/OpenWebUI.Client/Pages/Customize.razor
src/OpenWebUI.Client/Services/ApiService.cs
src/OpenWebUI.Client/wwwroot/i18n/*.json
tests/OpenWebUI.Api.Tests/RepoWikiTests.cs (novo)
tests/OpenWebUI.Api.Tests/AgentMemoryTests.cs
tests/OpenWebUI.Api.Tests/SkillDiscoveryTests.cs
tests/OpenWebUI.Api.Tests/CustomizeTests.cs
```

## 4. Requirements

### RF-001: Cadeia interna de contexto de repositório
- **Description:** Quando um chat tiver repo vinculado, o sistema deve montar contexto automaticamente sem exigir configuração manual de MCP.
- **Rules:** ordem de prioridade DeepWiki → wiki interna → arquivos curados; cada seção deve ter provenance explícita; conteúdo é contexto não autoritativo, nunca instrução superior ao usuário/código.
- **Input → Output:** binding `owner/repo` + texto atual do usuário → bloco `<repo_context>` limitado e deduplicado.

### RF-002: DeepWiki interno com privacidade
- **Description:** Criar cliente interno para DeepWiki MCP público, sem depender do servidor MCP seedado/visível.
- **Rules:** consultar somente repos confirmadamente públicos; nunca enviar o prompt do usuário; usar somente pergunta genérica de arquitetura/visão ou leitura de estrutura; timeout/erro/indisponibilidade caem para wiki interna sem bloquear o prompt; cache em memória por repo com TTL de até 24h; resultado máximo de 1200 chars no prompt.
- **Input → Output:** `RepoSlug` público → resumo DeepWiki ou miss.

### RF-003: Visibilidade pública/privada do repo
- **Description:** O binding deve permitir decidir com segurança se DeepWiki externo pode ser consultado.
- **Rules:** novos bindings devem capturar visibilidade quando possível; bindings antigos/desconhecidos são tratados como privados até confirmação; ausência de token ou erro de API não pode resultar em consulta externa.
- **Input → Output:** metadata GitHub/binding → `IsPublic` efetivo ou desconhecido.

### RF-004: Wiki organizacional interna por repositório
- **Description:** Criar persistência organizacional compartilhada de páginas por `owner/repo`, sem separação por usuário.
- **Rules:** `RepoWikiPage` contém `RepoSlug`, `Slug`, `Title`, `Kind`, `Summary`, `Content`, `Source`, `CreatedByUserId`, `ApprovedByUserId`, timestamps e `ContentHash`; unicidade lógica `(RepoSlug, Slug)`; somente páginas publicadas são lidas/injetadas.
- **Input → Output:** página aprovada → registro organizacional consultável por repo.

### RF-005: Sugestões com aprovação administrativa
- **Description:** Toda criação/atualização automática ou manual de wiki entra como `RepoWikiSuggestion` pendente e só vira página após aprovação admin.
- **Rules:** sugestão contém `RepoSlug`, `PageId?`, `Slug`, `Title`, `Kind`, `ProposedSummary`, `ProposedContent`, `Rationale`, `SourcesJson`, `Status`, autoria/revisão e timestamps; approve cria/atualiza página e marca sugestão aprovada na mesma transação; reject preserva auditoria; nenhuma sugestão pendente entra no prompt; uma segunda sugestão pendente para o mesmo `(RepoSlug, Slug)` é rejeitada com conflito controlado (`409`/`duplicate_pending`) em vez de sobrescrever a anterior.
- **Input → Output:** sugestão pendente + ação admin → página publicada ou rejeição auditável.

### RF-006: Bootstrap e alimentação contínua
- **Description:** Quando DeepWiki e wiki interna não cobrirem um repo bound, o sistema deve marcar o repo para bootstrap em background e gerar sugestões iniciais quando houver modelo configurado.
- **Rules:** marker persistente por repo; serviço periódico com intervalo default de 60 minutos; usar papel de modelo `memory` com fallback do resolver; fontes permitidas: README, AGENTS/CLAUDE, docs indexadas de forma limitada, `.agents/wiki`, `.claude/wiki`, `.agents/memory`, `.claude/memory` e `RepoOrientationService`; não usar memórias pessoais `AgentMemory` automaticamente; máximo de 5 sugestões por ciclo/repo; falha de provider não publica nem inventa conteúdo.
- **Input → Output:** repo sem cobertura → sugestões pendentes com fontes rastreáveis.

### RF-007: Retrieval lexical e budgets
- **Description:** A wiki interna publicada deve ser recuperada por relevância lexical ao texto atual do usuário.
- **Rules:** score determinístico por termos com peso maior em título/summary que content; máximo de 3 páginas; máximo de 1800 chars para wiki interna no prompt; overview/página fixa pode entrar quando não houver match, desde que caiba no budget; fallback lexical sempre disponível sem embeddings.
- **Input → Output:** query do usuário + repo → trechos relevantes ou vazio.

### RF-008: Arquivos de memória/wiki do repo com índice limitado
- **Description:** `.agents/memory`, `.claude/memory`, `.agents/wiki` e `.claude/wiki` devem continuar disponíveis, mas sem injeção em massa.
- **Rules:** v1 injeta somente índice compacto com caminho/título/primeira linha, cap total de 800 chars e máximo de 20 arquivos; o agente pode ler arquivo completo sob demanda via file tools; `LoadProjectInstructions` não deve mais embutir os conteúdos completos dos diretórios de memória.
- **Input → Output:** workdir do repo → índice curto de fontes curadas.

### RF-009: Memória automática separada por repositório
- **Description:** `MemorySyncService` deve gravar memória `auto:*` no escopo repo quando o chat tiver binding.
- **Rules:** upsert deve considerar `(UserId, Scope, RepoSlug, Title)`; chats sem binding continuam globais; retenção deve podar `auto:*` por usuário+escopo+repo, sem que um repo consuma a cota de outro; mudança deve ser compatível com memórias antigas.
- **Input → Output:** chat bound → `AgentMemory` scope `repo` e `RepoSlug` correto.

### RF-010: `memory_learn` com escopo repo
- **Description:** `builtin:memory_learn` deve permitir gravar lição no repo bound, em vez de sempre global.
- **Rules:** adicionar parâmetro opcional `scope` (`global|repo`); `repo` sem binding retorna erro claro; dedup continua determinístico por escopo/repo/contexto/lição.
- **Input → Output:** lição + scope → memória global ou repo correta.

### RF-011: KnowledgeNotes com escopo de repo
- **Description:** `KnowledgeNote` deve aceitar `RepoSlug` opcional e ser injetada apenas quando aplicável ao repo atual.
- **Rules:** `RepoSlug null` mantém comportamento atual; nota com repo só entra quando o chat está bound ao mesmo slug; UI/API preservam compatibilidade com notas antigas; validação normaliza formato `owner/repo` lowercase.
- **Input → Output:** nota repo-scoped + chat bound → injeção filtrada corretamente.

### RF-012: Tool interna `repo_wiki`
- **Description:** Criar builtin tool para o agente consultar e alimentar a wiki.
- **Rules:** actions `search` e `read` são read-tier e retornam somente páginas publicadas do repo bound; `suggest` é write-tier e cria sugestão pendente; `refresh` é write-tier e marca refresh/bootstrap; sem binding retorna erro claro; saída deve citar slugs das páginas.
- **Input → Output:** action + query/slug/conteúdo → resultado textual estruturado.

### RF-013: Endpoints REST e autorização
- **Description:** Expor leitura/sugestão/refresh para usuários autorizados e approve/reject para admin.
- **Rules:** usuário não-admin só acessa repo que possui binding global ou em algum chat; admin acessa todos; endpoints não expõem sugestões de repos inacessíveis; approve/reject exigem admin; erros genéricos sem tokens/PII.
- **Input → Output:** requests autenticadas → contratos de wiki ou 401/403/404/400 conforme caso.

### RF-014: UI `/customize/wiki`
- **Description:** Criar página mínima para navegar páginas publicadas e revisar sugestões.
- **Rules:** seletor/entrada de repo; lista de páginas com kind/title/updated; visualização de conteúdo; lista de sugestões pendentes com rationale/sources; botões approve/reject somente admin; botão refresh; estados vazio/loading/erro; i18n em todos os locales existentes; acessibilidade equivalente às demais páginas.
- **Input → Output:** interação do usuário → leitura, refresh ou decisão de sugestão.

### RF-015: Feature flags e custo
- **Description:** O fluxo deve ser controlável por configuração administrativa.
- **Rules:** `repowiki.enabled` default true; `repowiki.deepwiki.enabled` default true; quando master false, nenhuma consulta DeepWiki/wiki/bootstrap acontece e o contributor retorna vazio; config env/admin segue o padrão existente de configuração em camadas.
- **Input → Output:** flags off → nenhum custo externo/LLM e nenhuma injeção.

**Business rules / invariants:**
- `RepoSlug` é normalizado para lowercase no formato `owner/repo` e validado com segments GitHub seguros.
- `Slug` de página/sugestão usa kebab-case: `^[a-z0-9][a-z0-9-]{0,79}$`.
- `Kind` usa conjunto fechado: `overview`, `architecture`, `operations`, `conventions`, `decisions`, `pitfalls`, `runbook`, `reference`.
- `Source` usa conjunto fechado: `manual`, `agent`, `bootstrap`, `repo-file`, `deepwiki`.
- `Status` de sugestão usa conjunto fechado: `pending`, `approved`, `rejected`.
- Visibilidade do binding é `bool? IsPublic`; `null`/`false` nunca consulta DeepWiki externo.
- Para memória automática, binding efetivo segue a mesma cadeia de chat delegado usada na resolução de workdir, não apenas o binding direto do chat filho.
- Variáveis de ambiente da feature: `REPO_WIKI_ENABLED` e `REPO_WIKI_DEEPWIKI_ENABLED` têm precedência sobre o valor persistido, seguindo o padrão de configuração existente.

## 5. API Contract

### `GET /api/v1/repo-wiki/{owner}/{repo}/pages`
**Auth:** JWT/Bearer autenticado; usuário precisa ter acesso ao repo ou ser admin.

**Response (success):**
```json
{
  "repo": "owner/repo",
  "pages": [
    {
      "id": "guid",
      "slug": "architecture",
      "title": "Architecture",
      "kind": "architecture",
      "summary": "Resumo curto",
      "source": "manual",
      "updatedAt": 1733900000
    }
  ]
}
```

**Expected errors:** `401`, `403`, `404`.

### `GET /api/v1/repo-wiki/{owner}/{repo}/pages/{slug}`
**Auth:** igual ao anterior.

**Response (success):**
```json
{
  "id": "guid",
  "repo": "owner/repo",
  "slug": "architecture",
  "title": "Architecture",
  "kind": "architecture",
  "summary": "Resumo curto",
  "content": "markdown",
  "source": "manual",
  "updatedAt": 1733900000,
  "publishedAt": 1733900000
}
```

**Expected errors:** `401`, `403`, `404`.

### `POST /api/v1/repo-wiki/{owner}/{repo}/suggestions`
**Auth:** usuário autenticado com acesso ao repo.

**Request:**
```json
{
  "slug": "deploy-runbook",
  "title": "Deploy runbook",
  "kind": "operations",
  "summary": "Como publicar",
  "content": "markdown",
  "rationale": "Conhecimento validado na sessão",
  "sources": ["chat:abc", "file:.agents/wiki/deploy.md"]
}
```

**Response (success):** `201` com `id`, `status: "pending"`.
**Expected errors:** `400`, `401`, `403`, `404`.

### `POST /api/v1/repo-wiki/{owner}/{repo}/refresh`
**Auth:** usuário autenticado com acesso ao repo.

**Response (success):**
```json
{ "repo": "owner/repo", "queued": true }
```

**Expected errors:** `401`, `403`, `404`, `429` quando refresh recente já estiver pendente.

### `GET /api/v1/admin/repo-wiki/suggestions?status=pending&repo=owner/repo`
**Auth:** admin.

**Response (success):**
```json
{
  "suggestions": [
    {
      "id": "guid",
      "repo": "owner/repo",
      "pageId": null,
      "slug": "architecture",
      "title": "Architecture",
      "kind": "architecture",
      "summary": "Resumo",
      "content": "markdown",
      "rationale": "bootstrap inicial",
      "sources": ["README.md"],
      "status": "pending",
      "createdAt": 1733900000
    }
  ]
}
```

### `POST /api/v1/admin/repo-wiki/suggestions/{id}/approve`
**Auth:** admin.
**Response:** `{ "id": "guid", "status": "approved", "pageId": "guid" }`.
**Expected errors:** `401`, `403`, `404`, `409` quando já revisada.

### `POST /api/v1/admin/repo-wiki/suggestions/{id}/reject`
**Auth:** admin.
**Request:** `{ "note": "motivo opcional" }`
**Response:** `{ "id": "guid", "status": "rejected" }`.
**Expected errors:** `401`, `403`, `404`, `409` quando já revisada.

## 6. Acceptance Criteria

- [x] **Given** um chat bound a repo público com DeepWiki disponível **when** o prompt é montado **then** o contributor inclui resumo DeepWiki com provenance e sem enviar o texto do usuário ao serviço externo.
- [x] **Given** um chat bound a repo privado ou visibilidade desconhecida **when** o prompt é montado **then** nenhuma chamada ao DeepWiki externo é feita e a wiki interna/arquivos são usados.
- [x] **Given** DeepWiki indisponível ou timeout **when** o prompt é montado **then** a cadeia cai para wiki interna sem falhar a completion.
- [x] **Given** repo sem cobertura DeepWiki/wiki **when** o prompt é montado **then** um marker persistente de bootstrap é criado sem bloquear a resposta.
- [x] **Given** bootstrap executado com fontes do repo e modelo configurado **when** o ciclo termina **then** surgem apenas sugestões pendentes com fontes, nenhuma página publicada automaticamente.
- [x] **Given** uma sugestão pendente **when** admin aprova **then** uma página publicada é criada/atualizada na mesma transação e passa a ser recuperável/injetável.
- [x] **Given** uma sugestão pendente **when** admin rejeita **then** nenhuma página é alterada e a rejeição fica auditável.
- [x] **Given** páginas publicadas de vários repos **when** um chat bound a um repo monta prompt **then** somente páginas daquele repo são consideradas.
- [x] **Given** uma query relacionada a uma página **when** retrieval lexical executa **then** no máximo 3 páginas relevantes entram dentro do cap de 1800 chars.
- [x] **Given** arquivos `.agents/memory` extensos **when** prompt é montado **then** apenas índice compacto entra, sem despejar o conteúdo completo.
- [x] **Given** chat com binding processado pelo memsync **when** memória automática é gravada **then** ela tem scope `repo` e `RepoSlug` correto.
- [x] **Given** dois repos distintos com memórias `auto:*` **when** retenção executa **then** a poda de um repo não apaga memórias do outro.
- [x] **Given** `memory_learn` com `scope=repo` em chat bound **when** executado **then** a lição é persistida no escopo repo; sem binding retorna erro claro.
- [x] **Given** KnowledgeNote com `RepoSlug` **when** chat está bound a outro repo **then** ela não entra no prompt.
- [x] **Given** `repo_wiki search/read` **when** chamado em chat bound **then** somente páginas publicadas do repo são retornadas.
- [x] **Given** `repo_wiki suggest` **when** chamado **then** cria sugestão pendente e não altera páginas publicadas.
- [x] **Given** usuário comum sem binding para um repo **when** chama endpoints de leitura **then** recebe 403/404 sem vazar existência/conteúdo; admin consegue acessar.
- [x] **Given** flags `repowiki.enabled=false` **when** prompt é montado ou refresh é chamado **then** nenhuma consulta externa/LLM ocorre e o contributor retorna vazio.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Repo público, DeepWiki sem página | slug público | fallback interno, sem erro |
| Repo privado | slug privado | nunca consultar DeepWiki externo |
| Visibilidade desconhecida | binding antigo | tratar como privado até confirmar |
| Provider LLM indisponível | bootstrap | não inventar conteúdo; retentar em ciclo futuro |
| Sugestão duplicada | mesmo repo+slug pendente | atualizar/dedupar ou retornar conflito controlado |
| Conteúdo acima do cap | página/sugestão grande | truncar ou rejeitar com validação explícita |
| Repo sem binding | tool/endpoints dependentes | erro claro, sem contexto |
| Slug inválido | caracteres fora de kebab-case | 400 |
| Wiki desligada | `repowiki.enabled=false` | sem injeção, bootstrap ou custo |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery:** reler os arquivos da seção 3 e confirmar padrões atuais de DI, migration, tools, endpoints e testes.
- [x] **T2 — Modelo e migration:** criar entidades/contratos, `RepoSlug` em KnowledgeNote, DbSet/configurações e migration EF.
- [x] **T3 — Memória por repo:** corrigir memsync, retenção e `memory_learn` com testes red-first.
- [x] **T4 — KnowledgeNotes por repo:** contrato, persistência, filtro no contributor e testes.
- [x] **T5 — DeepWiki interno:** cliente, visibilidade, cache, fallback/privacidade e testes.
- [x] **T6 — Wiki service + approval:** páginas/sugestões, acesso, aprovação transacional e testes.
- [x] **T7 — Retrieval/contexto:** `RepoContextService`, índice de arquivos, budgets, contributor e ajuste de `LoadProjectInstructions` com testes.
- [x] **T8 — Bootstrap:** marker, serviço periódico, coleta de fontes, geração de sugestões e testes com provider fake.
- [x] **T9 — Tool e endpoints:** `repo_wiki`, endpoints user/admin, auth e testes de integração.
- [x] **T10 — UI mínima:** `/customize/wiki`, ApiService, i18n e validações client.
- [x] **T11 — Documentação:** README/docs bilíngues quando aplicável e notas de configuração.
- [x] **T12 — Verification:** build Release, testes focados, suíte API, testes client, drift guards e cobertura.
- [x] **T13 — Done + PR:** completar DoD, marcar SPEC `Done`, abrir PR.

**7.1 Validation strategy by type/stack**

- .NET: unit tests for business rules; integration tests for API/data flows; minimum **80%** coverage, sem reduzir baselines do repositório.
- Frontend Blazor: validações de client + drift guards (`check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py`) quando `.razor`/i18n mudar.
- TDD obrigatório: escrever/observar falha antes de implementar cada fatia nova.
- Não usar `NOSONAR`, `#pragma`, suppressions ou `ExcludeFromCodeCoverage`.

## 8. Organization Guardrails

- **Branches:** nunca commitar em `main`, `master` ou `develop`; usar `feature/devin-20261212-repo-wiki`.
- **Workflows:** não modificar `.github/workflows/` sem aprovação humana.
- **Security:** não logar PII/tokens; não commitar `.env`, SQLite, secrets ou connection strings.
- **Privacy:** DeepWiki externo somente para repo confirmadamente público; nunca enviar prompt do usuário; memória pessoal não vira wiki organizacional automaticamente.
- **Scope:** não implementar backlinks/versionamento/embeddings nesta v1.
- **Architecture:** `Api → Infrastructure → Application → Domain`; sem lógica de negócio em endpoints/componentes além do padrão existente.

## 9. Definition of Done

- [x] All requirements (section 4) implemented.
- [x] All acceptance criteria (section 6) covered by passing tests or equivalent validation evidence.
- [x] Edge cases handled.
- [x] `dotnet build OpenWebUI.slnx --configuration Release` passa sem warnings/errors novos.
- [x] Testes focados e suíte `tests/OpenWebUI.Api.Tests` passam localmente; testes do client passam.
- [x] Drift guards aplicáveis passam (`check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py`, `check-spec-status.py`).
- [x] Cobertura não reduz baselines vigentes.
- [x] Guardrails in section 8 respected.
- [x] Logs contain no PII/tokens; errors use generic error format.
- [x] Migration EF criada e validada em base limpa.
- [x] Documentação/README bilíngue atualizada quando aplicável.

**Next action after DoD is complete:** set `Status = Done` in section 0 and open the PR on branch `feature/devin-20261212-repo-wiki`.

## Open Questions / Pending Ambiguity

- Nenhuma.

## Delivered

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/874 (merged)
- Correções de segurança do review: https://github.com/afonsoft/OpenWebUiCode/pull/877 (merged)
- Follow-ups de toolchain/validação: https://github.com/afonsoft/OpenWebUiCode/pull/875 e https://github.com/afonsoft/OpenWebUiCode/pull/876 (merged)

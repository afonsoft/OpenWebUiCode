# SPEC-20261204-scm-loop-automation

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `scm-loop-automation` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/Devin-20261204-scm-loop-automation` |
| Ticket | `[sem Issue — usuário aprovou implementação direta em sequência]` |
| Status | `In implementation` |

## 1. User Story

**As a** usuário do agente de codificação
**I want** que o agente execute um ciclo SCM confiável de branch, commit, push, PR, CI e merge controlado
**So that** ele entregue mudanças de forma autônoma sem depender de comandos shell/gh ad hoc nem contornar proteções do repositório.

**Problem context:**
A análise comparativa aprovada em 2026-12-04 classificou “loop autônomo de SCM” como prioridade 7, depois de debugger real via DAP. A SPEC-20261124-autonomous-delivery já entregou proteção de branch e diretivas de prompt, além de criação opcional de PR por `gh` no pipeline. O gap restante é que esse fluxo continua disperso: o agente usa shell para git, depende do CLI `gh` e de env vars, não tem uma tool estruturada/idempotente para publicar mudanças, abrir PR, observar CI e mergear sob política explícita. opencode/oh-my-pi tratam o fechamento do ciclo como operação estruturada do agente, não como sequência frágil de comandos.

## 2. Scope

**In scope:**
- Nova built-in tool `scm_loop` para ações estruturadas de SCM no workspace/repo vinculado.
- Ações mínimas: `status`, `prepare_branch`, `commit`, `push`, `open_pr`, `checks` e `merge_pr`.
- Uso do workdir resolvido pelo binding atual e do PAT GitHub já gerenciado por `GitHubService`; sem depender do CLI `gh` para criar/consultar/mergear PR.
- Operações locais git implementadas com argument list, timeout, output truncado/scrubbed e erros claros.
- Merge de PR somente sob gate explícito de configuração e somente quando o PR estiver mergeable, não-draft e sem checks failing/pending após espera opcional limitada.
- Resultado estruturado com action, branch, sha, PR number/url, estado de CI e erro claro.
- Testes NUnit com repositório git local e HTTP GitHub fake/stub.

**Out of scope:**
- Force-push, rebase interativo, rewrite de histórico, deleção remota arbitrária de branches ou bypass de hooks.
- UI visual de SCM.
- Suporte a providers não-GitHub nesta v1.
- Resolução automática de conflitos de merge/rebase.
- Persistência em SQLite ou migrations.
- Merge humano obrigatório como regra fixa: a v1 permite merge autônomo apenas quando a política `Scm:AutoMerge` estiver habilitada e a ação for chamada explicitamente.

## 3. Technical Context

**Where the change happens:** `OpenWebUI.Infrastructure/ChatTools`, `OpenWebUI.Infrastructure/Services/GitHubService.cs`, `OpenWebUI.Infrastructure/Services/WorkspaceGitService.cs`, registro em `OpenWebUI.Api/Program.cs` e testes em `tests/OpenWebUI.Api.Tests`.

**Files to read before implementing:**
- `.specs/SPEC-20261204-scm-loop-automation.md`
- `docs/specs/SPEC-20261124-autonomous-delivery.md`
- `src/OpenWebUI.Infrastructure/ChatTools/ProtectedBranchGuard.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/GhBuiltinTools.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/Services/WorkspaceGitService.cs`
- `src/OpenWebUI.Infrastructure/Services/GitHubService.cs`
- `src/OpenWebUI.Infrastructure/Services/WorkspaceRepoService.cs`
- `src/OpenWebUI.Infrastructure/Services/WorktreeService.cs`
- `tests/OpenWebUI.Api.Tests/AutonomousDeliveryTests.cs`
- `tests/OpenWebUI.Api.Tests/GhBuiltinToolsTests.cs`

**Files to create or modify:**
```text
src/OpenWebUI.Infrastructure/ChatTools/Tools/ScmLoopBuiltinTool.cs
src/OpenWebUI.Infrastructure/Services/GitHubService.cs
src/OpenWebUI.Infrastructure/Services/WorkspaceGitService.cs
src/OpenWebUI.Api/Program.cs
tests/OpenWebUI.Api.Tests/ScmLoopBuiltinToolTests.cs
```

## 4. Requirements

### RF-001: Descoberta e status do ciclo SCM
- **Description:** `scm_loop` resolve o workdir efetivo do chat/run e reporta estado estruturado do repositório.
- **Input → Output:** `status` retorna `{isRepo, branch, protectedBranch, dirty, ahead, behind, remoteSlug, defaultBranch}`.
- **Rules:** detectar repo apenas na raiz efetiva; nunca escalar para um repo pai; parsear upstream/ahead/behind com git por argument list; output não inclui tokens nem userinfo de remote.

### RF-002: Branch de trabalho segura
- **Description:** `prepare_branch` garante branch não protegida antes de alterações/commit.
- **Rules:** se a branch corrente for protegida (`main`, `master` ou lista configurável existente), criar/switch para `feature/agent-{yyyyMMdd}-{slug}` com slug sanitizado; se já estiver em branch não protegida, reutilizá-la; nunca sobrescrever branch existente de nome igual sem sufixo determinístico.
- **Rules:** checkout/switch são permitidos; commits, merges, rebase e push para protegidas permanecem proibidos pelos guards existentes.

### RF-003: Commit e push sem bypass
- **Description:** commitar mudanças e publicar a branch de trabalho.
- **Input → Output:** `commit` recebe `{message, files?[], all?}`; `push` recebe `{setUpstream?}` e retorna remote/branch/refspec resumido.
- **Rules:** mensagem obrigatória e limitada; `files` confinados ao workspace; default é `all=true`; hooks do usuário são executados — nunca usar `--no-verify`; nunca force-push; não commitar/push em branch protegida; output de hook/git truncado e scrubbed.
- **Rules:** push usa credenciais já configuradas no clone/environment sem imprimir userinfo/token; falha de autenticação retorna erro claro e não fatal para a aplicação.

### RF-004: PR idempotente via GitHub API
- **Description:** abrir ou reutilizar PR da branch corrente no repo GitHub vinculado/remoto.
- **Input → Output:** `open_pr` recebe `{title?, body?, base?, draft?}` e retorna `{number,url,createdReused,head,base,draft}`.
- **Rules:** usar `GitHubService`/PAT do usuário ou global; não depender do CLI `gh`; se já existir PR aberto para mesmo head/base, retornar o existente (`createdReused=true`); título/body têm limites razoáveis; base default é a branch do binding ou default branch do repo.
- **Rules:** quando não houver slug GitHub ou token, retornar erro estruturado acionável sem expor o token.

### RF-005: Observação de CI
- **Description:** consultar e opcionalmente aguardar checks do PR/head.
- **Input → Output:** `checks` recebe `{number?, waitSeconds?}` e retorna `{state,total,passing,failing,pending,waited,headSha}`.
- **Rules:** reutilizar o rollup de combined status + check runs já existente; `waitSeconds` limitado a no máximo 600, polling com intervalo pequeno e cancellation token; timeout retorna `state=pending`/`timeout=true`, nunca trava a run.

### RF-006: Merge controlado
- **Description:** mergear PR somente sob política explícita.
- **Input → Output:** `merge_pr` recebe `{number?, method?, deleteBranch?, confirm}` e retorna `{merged,sha?,message}`.
- **Rules:** `confirm=true` obrigatório; configuração `Scm:AutoMerge` ou `scm.auto_merge` deve estar habilitada; método default `squash`, permitindo `merge|squash|rebase`; recusar draft, non-mergeable, checks failing/pending e branch protegida por regra do GitHub conforme erro da API; `deleteBranch` só após merge confirmado.
- **Rules:** resultado nunca assume sucesso sem resposta 2xx da API; erros 403/405/409/422 são propagados como mensagem clara sem stack trace nem secret.

### RF-007: Segurança, aprovação e observabilidade
- **Description:** SCM automation é mutação local/remota e deve seguir guardrails existentes.
- **Rules:** approval tier no mínimo `Exec` para a tool mutante; reutilizar `ProtectedBranchGuard`, secret scrubbing e workspace jail; não anunciar nem aceitar parâmetros de force/verify bypass; não logar token, remote com userinfo ou environment completo.
- **Rules:** ações read-only podem coexistir na mesma tool, mas o tier permanece conservador; prompts/documentação de ferramenta deixam claro que merge autônomo depende de configuração explícita.

### RF-008: Resultado estruturado e integração com o agente
- **Description:** texto curto para o modelo e payload estruturado completo.
- **Rules:** payload inclui action, branch, sha, prNumber/url, ci state e dados específicos; erros são acionáveis; operações parciais reportam até onde foram (ex.: commit criado mas push falhou).
- **Rules:** a tool não executa testes/build por conta própria nesta v1; ela apenas fecha o ciclo SCM depois da validação feita pelo agente.

## 5. API Contract

Não expõe endpoints HTTP novos. A interface é a built-in tool `scm_loop` consumida pelo agente.

## 6. Acceptance Criteria

- [x] **Given** um repo local limpo **when** `status` é chamado **then** branch, dirty e remote sanitizado são retornados sem token/userinfo.
- [x] **Given** HEAD em `main` **when** `prepare_branch` é chamado **then** uma branch `feature/agent-*` é criada e HEAD deixa de ser protegida.
- [x] **Given** HEAD em branch feature existente **when** `prepare_branch` é chamado **then** a branch é reutilizada sem renomear/resetar.
- [x] **Given** mudanças no workspace **when** `commit` é chamado **then** commit acontece sem `--no-verify`, respeitando hooks e retornando sha.
- [x] **Given** hook de pre-commit que falha **when** `commit` é chamado **then** erro é retornado e nenhum commit é criado.
- [x] **Given** branch protegida **when** `commit` ou `push` é chamado diretamente **then** a ação é recusada antes de mutar.
- [x] **Given** remote fake/local **when** `push` é chamado **then** upstream é configurado e force-push não aparece nos argumentos.
- [x] **Given** API GitHub fake sem PR existente **when** `open_pr` é chamado **then** POST correto é feito e number/url são retornados.
- [x] **Given** PR aberto existente para head/base **when** `open_pr` é chamado **then** o PR existente é reutilizado sem duplicar.
- [x] **Given** checks inicialmente pendentes e depois verdes **when** `checks` usa `waitSeconds` **then** polling termina em `success` dentro do limite.
- [x] **Given** checks falhando ou pending além do limite **when** `merge_pr` é chamado **then** merge é recusado e nada é mutado.
- [x] **Given** `Scm:AutoMerge` desabilitado ou `confirm` ausente **when** `merge_pr` é chamado **then** recusa ocorre antes de chamar a API de merge.
- [x] **Given** PR mergeable verde e política habilitada **when** `merge_pr` é chamado com squash **then** API de merge recebe método squash e branch só é deletada quando solicitado/após sucesso.
- [x] **Given** remote ou erro da API contendo token/userinfo **when** retornado **then** texto e payload ficam scrubbed.

## 7. Task Plan

- [x] **T1 — Discovery:** mapear exatamente os métodos git/GitHub existentes reutilizáveis e contratos de binding.
- [x] **T2 — Git local:** estender helpers para status/ahead/behind, branch, commit sem bypass e push seguro.
- [x] **T3 — GitHub API:** adicionar create/find/update/merge PR e polling de checks reutilizando autenticação/scrubbing.
- [x] **T4 — Tool:** implementar `scm_loop` com validação, tier, payload estruturado e integração DI.
- [x] **T5 — Tests:** criar testes NUnit para todos os acceptance criteria com repo local e GitHub fake.
- [ ] **T6 — Validation:** `dotnet build OpenWebUI.slnx` e testes NUnit focados/regressão verdes.
- [ ] **T7 — PR:** abrir PR dedicado e atualizar a SPEC conforme entrega.

**Validation:** unit/integration tests; quality gate sem reduzir cobertura.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; PR dedicado por SPEC.
- Não alterar workflows do GitHub nem commitar secrets.
- Não usar `--no-verify`, force-push ou rewrite de histórico.
- Não persistir estado em SQLite nem criar migration nesta v1.
- Não contornar sandbox, approvals, protected branches ou branch protection do GitHub.
- Não logar tokens, credenciais de remote ou environment completo.
- Sem expandir escopo; mudanças relevantes exigem atualizar a SPEC primeiro.

## 9. Definition of Done

- [ ] Requisitos implementados.
- [ ] Critérios cobertos por testes.
- [ ] Edge cases tratados.
- [ ] Build/testes locais verdes.
- [ ] Guardrails respeitados.
- [ ] Sem PII/tokens em logs.

## Open Questions / Pending Ambiguity

- Nenhuma. Direção e prioridade aprovadas pelo usuário na sequência da análise comparativa de coding agents em 2026-12-04.

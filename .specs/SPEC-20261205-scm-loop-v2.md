# SPEC-20261205-scm-loop-v2

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `scm-loop-v2` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/Devin-20261205-scm-loop-v2` |
| Ticket | `[sem Issue — usuário aprovou implementação direta em sequência]` |
| Status | `In implementation` |

## 1. User Story

**As a** usuário do agente de codificação
**I want** que o ciclo SCM estruturado sincronize branches, exponha conflitos e ajude a separar commits com segurança
**So that** runs autônomas continuem úteis quando o caminho feliz de commit/push/PR encontra branch desatualizada, conflito ou diff misto.

**Problem context:**
A SPEC-20261204-scm-loop-automation entregou `scm_loop` com status, branch, commit, push, PR, checks e merge controlado. A nova comparação aprovada em 2026-12-05 identificou que o loop ainda cobre principalmente o caminho feliz. opencode possui core git/worktree mais rico e Sandcastle trata SCM como fluxo operacional central. O gap prático do OpenWebUiCode é autonomia diante de sync/rebase/conflito/split, sem violar as proteções já estabelecidas.

## 2. Scope

**In scope:**
- Novas actions estruturadas no `scm_loop`: `sync_branch`, `conflict_status`, `finish_sync`, `abort_sync` e `split_plan`.
- `sync_branch` com modo default seguro `ff-only` e modo explícito `rebase`.
- Detecção estruturada de merge/rebase em andamento e arquivos em conflito.
- Continuação/aborto controlados sem editor interativo e sem force/bypass.
- Plano de split de commits como agrupamento sugerido/nomeado de arquivos, sem classificação destrutiva nem rewrite.
- Resultados estruturados acionáveis e testes com repositórios git locais.

**Out of scope:**
- Resolução semântica automática de conflitos por LLM dentro da tool.
- Rebase interativo, rewrite de histórico, force-push ou `--no-verify`.
- UI visual de conflitos.
- Providers SCM não-GitHub.
- Alteração das regras de merge de PR já entregues.
- Persistência em SQLite ou migrations.

## 3. Technical Context

**Where the change happens:** `OpenWebUI.Infrastructure/ChatTools/Tools/ScmLoopBuiltinTool.cs` e testes em `tests/OpenWebUI.Api.Tests`.

**Files to read before implementing:**
- `.specs/SPEC-20261205-scm-loop-v2.md`
- `docs/specs/SPEC-20261204-scm-loop-automation.md`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ScmLoopBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ProtectedBranchGuard.cs`
- `src/OpenWebUI.Infrastructure/Services/WorkspaceGitService.cs`
- `src/OpenWebUI.Infrastructure/Services/WorkspaceRepoService.cs`
- `tests/OpenWebUI.Api.Tests/ScmLoopBuiltinToolTests.cs`

**Files to create or modify:**
```text
src/OpenWebUI.Infrastructure/ChatTools/Tools/ScmLoopBuiltinTool.cs
tests/OpenWebUI.Api.Tests/ScmLoopBuiltinToolTests.cs
```

## 4. Requirements

### RF-001: Sincronização segura da branch
- **Description:** `sync_branch` atualiza a branch de trabalho a partir do upstream/default branch sem rewrite implícito.
- **Input → Output:** `{mode:"ff-only"|"rebase", onto?}` retorna `{synced,mode,branch,onto,beforeSha,afterSha,state,conflicts?}`.
- **Rules:** default `ff-only`; `rebase` só quando explicitamente pedido; recusar dirty worktree antes de iniciar; nunca force-push; nunca sincronizar diretamente branch protegida; nunca usar checkout/reset destrutivo.
- **Rules:** fetch usa argument list e timeout; erros de autenticação/rede são reportados scrubbed; output indica se já estava up-to-date.

### RF-002: Estado de conflito estruturado
- **Description:** `conflict_status` expõe operação em andamento e arquivos em conflito.
- **Input → Output:** retorna `{inProgress,operation,files:[{path,status}],canContinue,canAbort}`.
- **Rules:** detectar rebase (`rebase-merge`/`rebase-apply`) e merge (`MERGE_HEAD`) no gitdir correto, inclusive em worktree; listar unmerged paths via git porcelain ou diff filter; não ler `.git` por path fora do jail real do repo; resultado scrubbed.

### RF-003: Continuar ou abortar sync
- **Description:** `finish_sync` continua operação depois que os arquivos foram resolvidos; `abort_sync` desfaz operação em andamento.
- **Rules:** `finish_sync` recusa se ainda houver unmerged paths; usa `git rebase --continue` ou conclui merge conforme operação, com editor desabilitado (`GIT_EDITOR=true` ou equivalente não interativo); timeout/cancelamento matam processo conforme guardrails.
- **Rules:** `abort_sync` exige `confirm=true`; usa `git rebase --abort` ou `git merge --abort`; nunca remove mudanças fora da operação de sync iniciada; sem operação em andamento retorna erro honesto.

### RF-004: Split seguro de commits
- **Description:** `split_plan` produz um plano estruturado para separar mudanças em commits menores sem mutar nada.
- **Input → Output:** `{groups?}` ou inferência simples por top-level path retorna `{groups:[{name,files[],reason}],unmatched[]}`.
- **Rules:** inferência v1 é determinística e conservadora (por área/top-level path), não “adivinha” intenção sem evidência; todo grupo valida arquivos existentes no worktree/status; a tool nunca reseta, stasha ou reescreve histórico.
- **Rules:** o agente executa o plano usando `commit` existente com lista explícita de arquivos; `split_plan` deixa claro que é dry-run.

### RF-005: Segurança e invariantes do scm_loop
- **Description:** novas actions seguem os guardrails da v1.
- **Rules:** approval tier permanece `Exec`; protected branches não são mutadas; hooks nunca são contornados; force-push/bypass não existem como parâmetros; outputs não expõem tokens/userinfo; cancelamento interrompe processos conforme correção do PR #850.
- **Rules:** erros deixam estado observável via `conflict_status` e não são convertidos em sucesso parcial enganoso.

## 5. API Contract

Não expõe endpoints HTTP novos. A interface é a built-in tool `scm_loop` consumida pelo agente.

## 6. Acceptance Criteria

- [ ] **Given** branch up-to-date e limpa **when** `sync_branch` roda **then** retorna `alreadyUpToDate` sem alterar SHA.
- [ ] **Given** branch behind sem divergência e worktree limpa **when** `sync_branch` roda em default **then** fast-forward acontece e `afterSha` muda.
- [ ] **Given** worktree suja **when** `sync_branch` roda **then** é recusada antes de fetch/rebase mutar estado.
- [ ] **Given** branch protegida **when** `sync_branch` roda **then** é recusada.
- [ ] **Given** divergência com `mode=ff-only` **when** `sync_branch` roda **then** retorna erro estruturado sem merge/rebase implícito.
- [ ] **Given** rebase explícito que gera conflito **when** `sync_branch` termina **then** retorna estado conflicted e `conflict_status` lista arquivos unmerged.
- [ ] **Given** conflito ainda presente **when** `finish_sync` roda **then** recusa continuar.
- [ ] **Given** conflito resolvido e staged **when** `finish_sync` roda **then** rebase continua sem editor interativo.
- [ ] **Given** rebase em andamento **when** `abort_sync` roda sem confirm **then** recusa; com `confirm=true` aborta e volta ao SHA anterior.
- [ ] **Given** arquivos em várias áreas **when** `split_plan` roda **then** retorna grupos determinísticos e não modifica index/worktree.
- [ ] **Given** remote/error contendo credencial **when** qualquer action falha **then** saída está scrubbed.

## 7. Task Plan

- [ ] **T1 — Red tests:** criar testes locais de ff-only, dirty/protected refusal, conflito, abort/continue e split_plan.
- [ ] **T2 — Git helpers:** implementar helpers internos para sync state, unmerged paths e gitdir/worktree correto.
- [ ] **T3 — Actions:** adicionar novas actions ao schema/dispatch do `scm_loop`.
- [ ] **T4 — Safety:** aplicar protected branch, confirm, non-interactive, scrubbing e cancelamento.
- [ ] **T5 — Validation:** testes focados, build Release e regressão ampla.
- [ ] **T6 — PR:** abrir PR dedicado, revisar, corrigir e mergear.

**Validation:** unit/integration tests; quality gate sem reduzir cobertura.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; PR dedicado por SPEC.
- Não alterar workflows do GitHub nem commitar secrets.
- Não usar `--no-verify`, force-push ou rewrite de histórico.
- Não implementar resolução semântica automática de conflitos nesta v2.
- Não contornar approvals, protected branches, sandbox ou secret scrubbing.
- Sem expandir escopo; mudanças relevantes exigem atualizar a SPEC primeiro.

## 9. Definition of Done

- [ ] Requisitos implementados.
- [ ] Critérios cobertos por testes.
- [ ] Edge cases tratados.
- [ ] Build/testes locais verdes.
- [ ] Guardrails respeitados.
- [ ] Sem PII/tokens em logs.

## Open Questions / Pending Ambiguity

- Nenhuma. Direção e prioridade aprovadas pelo usuário na comparação de coding agents em 2026-12-05.

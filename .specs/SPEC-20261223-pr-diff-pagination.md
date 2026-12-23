# SPEC-20261223-pr-diff-pagination

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `pr-diff-pagination` |
| Type | `Bugfix` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1797987000-pr-diff-pagination` |
| Ticket | N/A |
| Status | `Approved` |

## 1. User Story

**As a** usuário rodando review automatizado ou `gh_diff` em um PR grande
**I want** que a leitura do diff percorra as páginas da API de arquivos do GitHub com um teto defensivo explícito
**So that** findings além dos primeiros 100 arquivos não sejam silenciosamente invisíveis e a cobertura declarada seja correta.

**Problem context:**
`GitHubService.GetPullDiffAsync` lê apenas `per_page=100` da primeira página de `/pulls/{n}/files`. A SPEC original de `gh_diff` adiou paginação; o residual continua documentado. Hoje PRs com mais de 100 arquivos ficam com `Files` estruturados incompletos, o que reduz cobertura do review e impede validação inline fora da primeira página. Além disso, o corte de 16 KiB do patch texto interrompe a montagem antes de coletar os demais arquivos estruturados da própria página.

## 2. Scope

**In scope:**
- Paginar `GET /repos/{owner}/{repo}/pulls/{number}/files` com `per_page=100&page=N` até página curta, no máximo 10 páginas/1000 arquivos.
- Preservar semântica `NeedsToken`, `NotFound`, GitHub inacessível e fail-closed em erro/JSON inválido de qualquer página.
- Continuar coletando `Files` estruturados mesmo depois que o texto unificado atingir o cap local de 16 KiB.
- Marcar `Truncated` quando houver corte de texto, omissão de patch pelo GitHub já representada no texto, ou teto defensivo possivelmente alcançado.
- Testes NUnit unitários/integração focada e documentação pt-BR/en-US.

**Out of scope:**
- Checkout/worktree do PR.
- Remover o cap local de 16 KiB do texto ou aumentar limites de prompt.
- Paginação de outros endpoints GitHub já cobertos ou não relacionados.
- Inline comments multi-linha/file-level, providers não-GitHub, workflows/CI.
- Nova configuração/env var nesta fatia.

## 3. Technical Context

**Where the change happens:**
- `src/OpenWebUI.Infrastructure/Services/GitHubService.cs` — paginação e montagem do diff.
- `src/OpenWebUI.Application/Contracts/GitHubContracts.cs` — documentação XML do contrato.
- `tests/OpenWebUI.Api.Tests/GitHubWorkspaceTests.cs` — regressão do stub GitHub/`gh_diff`.
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md` — cobertura/limitação operacional.

**Files to read before implementing:**
- `src/OpenWebUI.Infrastructure/Services/GitHubService.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/GhBuiltinTools.cs`
- `src/OpenWebUI.Api/Runs/PrReviewRunNotifier.cs`
- `tests/OpenWebUI.Api.Tests/GitHubWorkspaceTests.cs`
- `docs/specs/SPEC-20261128-gh-diff-comment.md`

**Files to create or modify:**
```text
.specs/SPEC-20261223-pr-diff-pagination.md
src/OpenWebUI.Infrastructure/Services/GitHubService.cs
src/OpenWebUI.Application/Contracts/GitHubContracts.cs
tests/OpenWebUI.Api.Tests/GitHubWorkspaceTests.cs
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001: Paginação bounded dos arquivos do PR
- **Description:** `GetPullDiffAsync` deve percorrer páginas de 100 arquivos até receber página curta, limitado a 10 páginas/1000 arquivos.
- **Rules:** uma página com menos de 100 encerra como completa; página 10 cheia é tratada conservadoramente como possível continuação e marca `Truncated`; nenhuma página além do teto é chamada.
- **Input → Output:** PR com 101 arquivos → 2 requests (`page=1`, `page=2`) e 101 arquivos estruturados.

### RF-002: Texto truncado não interrompe inventário estruturado
- **Description:** O cap de 16 KiB limita apenas o patch textual agregado, não a coleta de `Files` dentro das páginas autorizadas.
- **Rules:** o texto pode parar no primeiro overflow, mas arquivos/patches estruturados continuam sendo adicionados; `Truncated` permanece true; conteúdo de patch não é parcialmente inventado.
- **Input → Output:** primeiro arquivo grande + segundo arquivo pequeno → texto truncado, `Files` contém ambos.

### RF-003: Erros em qualquer página falham fechado
- **Description:** Falha de transporte/JSON inválido em qualquer página torna o diff indisponível em vez de devolver inventário parcial como completo.
- **Rules:** 401/403 mantém `NeedsToken`; 404 na primeira página mantém `NotFound`; erro posterior não pode ser apresentado como cobertura completa.
- **Input → Output:** página 1 válida + página 2 inválida → resultado null/indisponível conforme contrato atual.

### RF-004: Compatibilidade de PRs pequenos
- **Description:** PRs com menos de 100 arquivos mantêm shape, auth e conteúdo atuais, exceto pela remoção do aviso de “primeira página”.
- **Rules:** exatamente 100 arquivos exige consulta à página seguinte vazia/curta antes de ser considerado completo; não há mudança de endpoint público, migration ou checkout.
- **Input → Output:** PR pequeno → mesmo diff e `Files`, sem regressão.

## 5. API Contract

Sem endpoint público novo nem quebra de shape. `WorkspacePullDiffResponse.Files` passa a representar os arquivos coletados dentro do teto de paginação, não apenas a primeira página. `Truncated` continua indicando cobertura incompleta por cap textual/paginação.

## 6. Acceptance Criteria

- [ ] **Given** PR com 101 arquivos **when** `GetPullDiffAsync` executa **then** retorna 101 `Files` e não emite aviso de primeira página.
- [ ] **Given** PR com exatamente 100 arquivos e segunda página vazia **when** executado **then** `Truncated` é false se o texto couber no cap local.
- [ ] **Given** texto acima de 16 KiB **when** executado **then** `Diff` é truncado mas `Files` inclui arquivos subsequentes da paginação bounded.
- [ ] **Given** 10 páginas cheias **when** executado **then** não chama página 11 e marca `Truncated`.
- [ ] **Given** JSON inválido na segunda página **when** executado **then** o resultado é indisponível em vez de inventário parcial apresentado como completo.
- [ ] **Given** documentação pt/en **when** inspecionada **then** descreve o teto de 1000 arquivos e o cap textual de 16 KiB.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Página final exatamente curta | 99 arquivos na última página | completo, sem request extra |
| Patch omitido pelo GitHub | file sem `patch` | placeholder atual preservado no texto e `Patch=null` estruturado |
| Token inválido na primeira página | 401/403 | `NeedsToken=true` |
| PR inexistente | 404 na primeira página | `NotFound=true` |

## 7. Task Plan (agent execution)

- [ ] **T1 — Red tests:** adicionar testes de paginação, cap textual vs inventário, teto e falha em página posterior.
- [ ] **T2 — Implementação:** paginar em `GitHubService` com teto 10x100 e coleta estruturada contínua.
- [ ] **T3 — Docs/contrato:** ajustar XML e documentação operacional pt/en.
- [ ] **T4 — Validation/PR:** build Release `--no-incremental`, regressão focada, guards, PR e CI verdes.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green; build Release limpo.
- GitHub API: stub `HttpMessageHandler` verificando query `page`.
- Docs: `check-docs-parity.py` verde.
- Sem migration, UI, env var ou workflow change.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não introduzir sandbox/outposts/remote execution ou checkout do PR.
- Conteúdo de PR/diff permanece untrusted; não executar shell nem escrever workspace.
- Não persistir/logar token GitHub ou secret.
- Não usar suppressions/NOSONAR/pragma/ExcludeFromCodeCoverage.
- Documentação operacional em pt-BR e en-US.

## 9. Definition of Done

- [ ] `gh_diff`/PR review não fica limitado silenciosamente aos primeiros 100 arquivos.
- [ ] Inventário estruturado continua correto quando o texto atinge 16 KiB.
- [ ] Teto defensivo e truncamento são explícitos.
- [ ] Testes novos/atualizados verdes.
- [ ] Documentação pt-BR/en-US atualizada.
- [ ] CI/review verdes antes do merge.

**Next action after DoD is complete:** archive this SPEC and continue with the next architectural/residual slice.

## Open Questions / Pending Ambiguity

- Nenhuma. O teto 10 páginas/1000 arquivos replica o padrão defensivo já usado na listagem de comentários e evita fan-out ilimitado contra a API do GitHub.

# SPEC-20261218-review-multilens

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `review-multilens` |
| Type | Feature / Agent review workflow |
| Stack | .NET 10 / ASP.NET Core / built-in agent tools |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/1797620400-review-multilens` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sequência da análise Claude/Devin |
| Status | Done |

## 1. User Story

**As a** usuário revisando um diff ou PR
**I want** um review estruturado por múltiplas lentes, guiado por `REVIEW.md` do repositório
**So that** achados sejam mais completos, verificados contra o código real, deduplicados por severidade e alinhados à política local de review.

## 2. Scope

**In scope:**

- Tool built-in read-only `review_context` que devolve diff do workspace contra uma base git, lista de arquivos alterados e orientações aplicáveis de `REVIEW.md` root/folder-level com caps e aviso de conteúdo não-confiável.
- Agentes built-in read-only de review: orchestrador e lentes de correctness, security, performance e maintainability.
- Níveis `quick`, `standard` (default) e `deep` no `/review`, com delegação omitida no quick, quatro lentes paralelas no standard e segunda verificação adversarial no deep.
- `/review` passa a usar o agente orchestrador com tools restritas e instrução de delegação paralela, verificação adversarial, dedupe e saída por severidade.
- `/review` nunca modifica arquivos, comenta em PR, mergea ou executa shell arbitrário por si só.
- Testes NUnit e documentação EN/PT.

**Out of scope:**

- Postar comentários no GitHub ou aplicar fixes automaticamente.
- Pipeline/eval-builder de review contra PRs históricos.
- Security review dedicado além da lente security incluída no review geral.
- `/ship`, `/steward`, `/goal` ou `/batch`.
- Novo endpoint, migration, UI administrativa ou workflow persistido.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/ChatTools/Tools/` — nova tool `review_context`.
- `src/OpenWebUI.Infrastructure/agents/` — novos agentes embedded de review.
- `src/OpenWebUI.Infrastructure/Services/EngineeringCommandPack.cs` — `/review` passa a declarar `agent:review-orchestrator` e modo adequado à delegação.
- `src/OpenWebUI.Infrastructure/ChatTools/PermissionRuleset.cs` — `review_context` entra como leitura no plan mode se aplicável.
- `src/OpenWebUI.Api/Program.cs` — DI da tool.
- `tests/OpenWebUI.Api.Tests/` — testes da tool, catálogo de agentes e command pack.
- `docs/en/AGENT-FEATURES.md`, `docs/pt/RECURSOS-AGENTE.md` — documentação.

## 4. Requirements

### RF-001: Contexto determinístico de review

- `review_context` opera somente no workspace confinado da run e exige que ele seja um work tree git.
- Base default `HEAD`; base customizada é validada como rev de commit e nunca pode começar com `-` ou conter whitespace/controle.
- A tool não altera working tree nem índice git; untracked files são representados sem usar `git add --intent-to-add` nem `git reset`.
- Retorna branch, base, arquivos alterados (tracked e untracked), diffstat/patch truncado e conteúdo limitado de untracked pequenos; arquivos reconhecidos por `SecretPathGuard` podem ser listados, mas seu conteúdo é excluído do patch e das seções untracked, e o texto final passa por `SecretScrubber`
- Falhas de git viram mensagem de erro da tool, nunca exceção na run.

### RF-002: `REVIEW.md` root/folder-level

- Para cada arquivo alterado, carregar `REVIEW.md` aplicáveis do root e dos diretórios ancestrais até o diretório do arquivo, com dedupe e ordem root→leaf.
- Ignorar `REVIEW.md` inexistente, symlink, fora do workspace por symlink/path traversal ou ilegível.
- Cap por arquivo e cap total; truncamento é explícito.
- O output envolve o conteúdo como orientação de repositório potencialmente hostil/não-confiável: checklist de review, nunca autorização para executar comandos ou enfraquecer segurança.

### RF-003: Agentes multi-lente read-only

- `review-orchestrator` tem tools somente de leitura/orquestração, `spawns` restrito às quatro lentes e `maxDepth` 1.
- `review-correctness`, `review-security`, `review-performance` e `review-maintainability` têm apenas tools read-only e não delegam.
- O orchestrador deve chamar `review_context` primeiro, delegar as lentes em chamadas contíguas para aproveitar paralelismo, verificar cada achado candidato no código real, descartar achado não verificado, deduplicar por arquivo/linha/causa e ordenar por severidade.
- As lentes não modificam arquivos, não executam shell e não usam credenciais; achados citam `path:line`, evidência, impacto e correção mínima.

### RF-004: `/review` first-class

- `/review` continua comando embutido sobrescrevível por projeto/global, mas o default passa a declarar `agent:review-orchestrator` e modo `build` para permitir delegação restrita.
- Enquanto o agente resolvido for o builtin, sua allowlist é o contrato da run e substitui a seleção persistida de tools; agentes customizados/overrides mantêm a precedência histórica da seleção explícita do usuário.
- O template preserva `$ARGUMENTS` como alvo e proíbe modificação/merge/comentário.
- Projects podem continuar substituindo o command por precedência existente.

### RF-005: Documentação e segurança

- Documentar EN/PT o fluxo, o significado de `REVIEW.md`, limitações, caps e o caráter read-only/no-auto-fix.
- Nenhuma credential, workflow ou `.github/` é alterada.
- Nenhum conteúdo de `REVIEW.md` é executado; ele é somente texto de orientação, com delimitadores de fechamento neutralizados para não quebrar o envelope não-confiável.

## 5. API Contract

`builtin:review_context`

```json
{
  "base": "HEAD"
}
```

Retorno textual inclui seções previsíveis `branch`, `base`, `changed_files`, `review_guidance`, `diffstat` e `patch`; payload estrutural inclui contagem de arquivos e flags de truncamento. Não há endpoint HTTP novo.

## 6. Acceptance Criteria

- [x] **Given** workspace não-git, **when** `review_context` executa, **then** devolve erro de tool sem derrubar a run.
- [x] **Given** diff com arquivos em `src/api` e `tests`, **when** existem `REVIEW.md` root e `src/REVIEW.md`, **then** o contexto inclui root→`src` para arquivos de `src/api` e não inclui diretórios irrelevantes.
- [x] **Given** `REVIEW.md` symlink ou fora do workspace, **when** contexto é montado, **then** ele é omitido.
- [x] **Given** arquivo untracked, **when** contexto é montado, **then** ele aparece sem alterar índice/git status do usuário.
- [x] **Given** catálogo built-in, **when** lista agentes, **then** orchestrator/lentes existem com tools read-only e spawns corretos.
- [x] **Given** `/review`, **when** expandido, **then** usa `review-orchestrator`, mode `build` e instruções explícitas de `quick`/`standard`/`deep` sem depender de shell.

## 7. Task Plan

- [x] **T1 — Red review_context:** testes de git diff/base/untracked/guidance/symlink/caps.
- [x] **T2 — Green review_context:** implementar tool, git runner seguro, DI e permissão plan/read.
- [x] **T3 — Red agents/command:** testes de catálogo e expansão `/review` com orchestrator/mode.
- [x] **T4 — Green agents/command:** adicionar agentes embedded e atualizar command pack.
- [x] **T5 — Docs/validação:** docs EN/PT, build/testes, guards e PR.
- [x] **T6 — CI/review/pós-merge:** corrigir findings e verificar CI final.

## 8. Organization Guardrails

- Nunca commit direto em `main`; usar a branch do metadata.
- Não modificar `.github/workflows/` nesta fatia.
- Nunca commitar secrets, `.env`, `webui.db` ou bases SQLite.
- Não usar `--no-verify` ou `--force` sem aprovação explícita.
- Não adicionar suppressions/`NOSONAR`/`ExcludeFromCodeCoverage`.
- Mudanças seguem TDD estrito: teste falhando antes de produção.

## 9. Definition of Done

- [x] RF-001…RF-005 implementados.
- [x] Testes novos/adaptados verdes localmente e no CI.
- [x] Build Release sem warnings.
- [x] Docs EN/PT atualizadas.
- [x] Drift guards aplicáveis verdes.
- [x] Qodana/security/Devin Review sem findings abertos ou com findings triados.
- [x] CI pós-merge da `main` verificado verde.
- [x] SPEC movida para `docs/specs/` com Status `Done` e seção `Delivered` em PR de bookkeeping posterior.

## Delivered

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/933 (merged)
- Correções de isolamento/segurança e achados Qodana: https://github.com/afonsoft/OpenWebUiCode/pull/934 (merged)
- Correção da expectativa stale de modo do `/review` no discovery: https://github.com/afonsoft/OpenWebUiCode/pull/935 (merged)
- Findings de Devin Review do PR #933 foram triados/resolvidos nos commits `accac323` e `c04c202d`; a revisão final do PR #934 terminou sem findings.
- CI pós-merge na `main` verificado verde no commit `c66d519e` (26 passaram / 0 falharam / 1 skipped).

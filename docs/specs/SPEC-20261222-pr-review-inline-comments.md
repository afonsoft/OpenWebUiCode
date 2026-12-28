# SPEC-20261222-pr-review-inline-comments

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `pr-review-inline-comments` |
| Type | `Feature` |
| Stack | `.NET 10, ASP.NET Core Minimal APIs, EF Core/SQLite, GitHub REST API` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/devin-20261222-pr-review-inline-comments` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** mantenedor usando PR review automatizado
**I want** que findings acionáveis e de alta confiança sejam publicados como inline review comments formais no diff do PR
**So that** o autor veja cada problema no arquivo/linha correto, sem depender apenas de um comentário-resumo agregado.

**Problem context:**
REV-1 e REV-1b entregaram hook provider-aware, run read-only do `review-orchestrator`, artifact versionado, security review opcional e um comentário-resumo idempotente. As SPECs entregues deixaram explicitamente fora inline review comments formais. Hoje o modelo pode identificar arquivo/linha, mas o sistema não publica uma Pull Request Review estruturada nem valida posições contra o diff. Como conteúdo de PR/modelo é untrusted, inline comments exigem validação rigorosa para evitar spam, comentários fora do diff, duplicidade ou vazamento de dados.

## 2. Scope

**In scope:**
- Adicionar modo opt-in de inline comments à pipeline `pr-review` existente.
- Publicar uma GitHub Pull Request Review com evento `COMMENT` contendo comentários inline validados.
- Validar path/linha/side contra o diff do PR antes de publicar.
- Manter o comentário-resumo existente como fallback e como índice agregado.
- Implementar limites, deduplicação, redaction e feature flag/config por hook.
- Registrar metadata versionada no artifact de review.
- Documentar operação em pt-BR e en-US.

**Out of scope:**
- `APPROVE`, `REQUEST_CHANGES`, autofix, commit, push, merge ou mutation no branch.
- Checkout completo do PR/worktree (segue fora desta fatia).
- Comentários inline em security-review separado se o artifact não contiver posição validável.
- Inline comments para providers Git diferentes de GitHub.
- Alterar `.github/workflows/`.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):
- `Api`: execução da run de review e classificação do hook.
- `Infrastructure`: parse/normalização dos findings, validação contra diff, publicação GitHub.
- `Application`: contratos de configuração/artifact metadata.
- `GitHub REST API`: criação de Pull Request Review e consulta de arquivos/diff do PR.

**Files to read before implementing:**
- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `src/OpenWebUI.Api/Runs/PrReviewRunNotifier.cs`
- `src/OpenWebUI.Api/Endpoints/AutomationHookEndpoints.cs`
- `src/OpenWebUI.Infrastructure/Services/GitHubService.cs`
- `src/OpenWebUI.Infrastructure/Services/RunArtifactService.cs`
- `src/OpenWebUI.Infrastructure/Services/EngineeringCommandPack.cs`
- `src/OpenWebUI.Application/Contracts/AutomationContracts.cs`
- `tests/OpenWebUI.Api.Tests/PrReviewRunNotifierIntegrationTests.cs`
- `docs/specs/SPEC-20261220-automated-pr-review.md`
- `docs/specs/SPEC-20261221-pr-review-security-evals.md`

**Files to create or modify:**
```text
src/OpenWebUI.Application/Contracts/AutomationContracts.cs
src/OpenWebUI.Application/Contracts/PrReviewContracts.cs (novo, se necessário)
src/OpenWebUI.Api/Endpoints/AutomationHookEndpoints.cs
src/OpenWebUI.Api/Runs/PrReviewRunNotifier.cs
src/OpenWebUI.Infrastructure/Services/GitHubService.cs
src/OpenWebUI.Infrastructure/Services/PrReviewInlineCommentService.cs (novo)
src/OpenWebUI.Infrastructure/Services/PrReviewArtifactParser.cs (novo, se necessário)
tests/OpenWebUI.Api.Tests/PrReviewRunNotifierIntegrationTests.cs
tests/OpenWebUI.Api.Tests/PrReviewInlineCommentServiceTests.cs (novo)
docs/pt/pr-review.md ou par operacional vigente
docs/en/pr-review.md ou par operacional vigente
docs/pt/features.md
docs/en/features.md
```

## 4. Requirements

### RF-001: Configuração opt-in
- **Description:** Inline comments devem ser desabilitados por padrão e habilitados explicitamente por hook/config.
- **Rules:** create/update valida a combinação com `pipeline=pr-review`; config inválida retorna `400`; hooks existentes não mudam de comportamento.
- **Input → Output:** hook com inline habilitado → runs subsequentes tentam publicar review estruturada.

### RF-002: Extração estruturada de findings
- **Description:** O sistema deve extrair findings inline apenas de formato estruturado/versionado no artifact ou saída machine-readable definida.
- **Rules:** não fazer parse livre de markdown como fonte primária; campos mínimos: `path`, `line`, `side`, `severity`, `confidence`, `title`, `body`, `fingerprint`; campos inválidos são descartados com contagem auditada.
- **Input → Output:** artifact de review → coleção normalizada de candidatos inline.

### RF-003: Validação contra diff
- **Description:** Todo candidato deve ser validado contra os arquivos/linhas do diff do PR antes de publicar.
- **Rules:** path precisa existir no diff; linha/side precisa ser comentável pela API do GitHub; fora do diff, arquivo binário, linha inválida ou hunk truncado → fallback summary-only para aquele finding.
- **Input → Output:** candidato válido → comentário inline; candidato inválido → omitido do review e contado/observado.

### RF-004: Limites e priorização
- **Description:** Inline comments devem ter cap e prioridade para evitar spam.
- **Rules:** defaults propostos: máximo 10 comentários por review, máximo 3 por arquivo, somente `high`/`medium` severity com confidence `high` ou explicitamente aprovada; ordenação determinística por severity/confidence/path/line; configuração pode reduzir, não aumentar acima de teto absoluto.
- **Input → Output:** findings priorizados dentro do cap → review publicada; excedentes permanecem no artifact/resumo.

### RF-005: Publicação GitHub Pull Request Review
- **Description:** Findings válidos devem ser publicados como uma única Pull Request Review com evento `COMMENT`.
- **Rules:** nunca usar `APPROVE`/`REQUEST_CHANGES`; cada comentário inclui marcador/fingerprint estável; falha parcial/total da API não deve apagar o artifact nem a execução da run; fallback summary-only com status auditado.
- **Input → Output:** review criada → metadata persistida com review id, count, omitted count e artifact hash.

### RF-006: Idempotência e sincronizações repetidas
- **Description:** Reexecuções não devem duplicar comentários sem necessidade.
- **Rules:** fingerprint incorpora repo, PR, path, line/side e normalized finding; antes de publicar, comparar com comments/reviews existentes quando API permitir; para `synchronize`, novos comentários só para findings ainda presentes/não cobertos.
- **Input → Output:** mesmo finding repetido → no máximo uma publicação ativa.

### RF-007: Segurança/redaction
- **Description:** Inline comments devem passar pelo mesmo redaction/scrubbing do artifact e nunca conter secrets, tokens, URLs internas sensíveis ou payloads brutos grandes.
- **Rules:** body truncado de forma determinística; trechos de diff/modelo permanecem untrusted e não executáveis; não expor chain-of-thought/raciocínio interno.
- **Input → Output:** body sanitizado → publicação; conteúdo irredutivelmente sensível → omitido.

**Business rules / invariants:**
- Inline comments são sugestões/comentários, nunca decisão formal de aprovação/reprovação.
- O sistema não pode comentar fora do diff validado.
- O comentário-resumo permanece mesmo quando inline está habilitado.
- Nenhum texto do modelo pode alterar regras de publicação, caps, fingerprinting ou escopo do PR.

## 5. API Contract (if applicable)

### Hook creation/update interno

`POST /api/v1/hooks` deve aceitar um campo opt-in como `inlineComments` ou `prReview.inlineComments` (shape final definido na implementação):

```json
{
  "pipeline": "pr-review",
  "provider": "github",
  "repoSlug": "owner/repo",
  "modelId": "model-ref",
  "inlineComments": true
}
```

### GitHub REST API externa

Uso planejado: `POST /repos/{owner}/{repo}/pulls/{pull_number}/reviews` com `event: "COMMENT"` e `comments[]` contendo `path`, `line`, `side`/`start_line` conforme suporte do diff. Implementação deve validar a documentação vigente antes de codar e tratar erros `403`, `404`, `422` e rate limit sem retry infinito.

## 6. Acceptance Criteria

- [x] **Given** hook existente sem opt-in **when** uma run de review termina **then** somente o comentário-resumo atual é publicado.
- [x] **Given** hook com inline habilitado e finding válido **when** a posição existe no diff **then** uma Pull Request Review `COMMENT` é criada com o comentário inline.
- [x] **Given** finding com linha fora do diff **when** a review é preparada **then** ele não é publicado inline e aparece apenas no resumo/artifact.
- [x] **Given** 30 findings elegíveis **when** a review é preparada **then** no máximo o cap configurado é publicado e o restante é contado como omitido.
- [x] **Given** a mesma run/delivery repetida **when** a publicação é reprocessada **then** não há inline comments duplicados.
- [x] **Given** body contendo token/secret detectável **when** sanitização executa **then** o comentário é redigido ou omitido, nunca publicado com o valor.
- [x] **Given** falha `422` da API por posição inválida **when** publicação ocorre **then** o sistema registra fallback/degradação sem falhar a run inteira.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Arquivo renomeado | path old/new | validar com o path exigido pela API vigente; inválido → omitir inline |
| Diff truncado | muitos arquivos/linhas | usar coverage explícita; não inventar posição |
| PR synchronize | comentários antigos ficam outdated | não replicar outdated; publicar só findings atuais |
| Finding sem fingerprint | artifact legado | não inline na v1 |
| Muitos findings no mesmo arquivo | >3 | cap por arquivo |
| Security finding sensível | exploit detail/secret | redaction/omissão |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery:** ler pipeline atual, artifact schema e GitHubService; confirmar contrato atual da API de reviews.
- [x] **T2 — Structured findings:** definir/extrair formato machine-readable com fingerprint.
- [x] **T3 — Diff validator:** implementar validação path/line/side com fixtures.
- [x] **T4 — Publisher:** implementar criação de review `COMMENT`, caps, redaction e fallback.
- [x] **T5 — Idempotency:** implementar fingerprint/dedup e testes de reexecução.
- [x] **T6 — Config/docs:** adicionar opt-in no hook e documentação bilíngue.
- [x] **T7 — Validation:** build Release, testes focados, suíte API, drift guards e PR.

**7.1 Validation strategy by type/stack**

- .NET: testes unitários para parser/validator/redaction/caps e integração com HTTP stubs do GitHub.
- Segurança: testes de prompt injection/secret redaction e ausência de eventos mutáveis.
- Contrato externo: validar docs oficiais antes de implementar chamadas de estado.

## 8. Organization Guardrails

- Não executar autofix, commit, push, merge ou aprovação/reprovação formal.
- Não modificar `.github/workflows/`.
- Não logar tokens, payload bruto ou segredos.
- Não expandir escopo de repo/PR além do target validado.
- Não suprimir achados de segurança com NOSONAR/pragma/ExcludeFromCodeCoverage.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Acceptance criteria cobertos por testes.
- [x] Edge cases tratados.
- [x] Build/testes verdes e cobertura sem regressão.
- [x] Documentação pt-BR/en-US atualizada.
- [x] Comentários publicados passam por redaction e validação de diff.

**Next action after DoD is complete:** delivered and archived.

## Delivered

- Implementação entregue na `main` pelo PR #1006 (commit squash `3234051e`): opt-in `inlineComments` em hooks `pr-review`, caps configuráveis limitados por tetos seguros, validação estrutural de findings contra patches de arquivos do PR e publicação de uma única Pull Request Review formal restrita ao evento `COMMENT`.
- O publisher aplica caps determinísticos default 10/review e 3/arquivo, fingerprint composto no servidor com escopo repo/PR/path/line/side/finding normalizado, dedupe de comentários existentes do mesmo hook/autor, renovação quando o comentário anterior está outdated e fallback auditado summary-only sem apagar run/artifact em posições inválidas ou falhas da API.
- A validação de diff não inventa posições: path ausente, patch binário/indisponível, linha fora do hunk ou hunk truncado/inconsistente são omitidos do review inline e contados em metadata. Context lines são aceitas apenas no side `RIGHT`, conforme a semântica documentada da API GitHub.
- Bodies passam por scrubbing de segredos, remoção de URLs HTTP(S), escape de markdown e truncamento determinístico com marcador estável; `APPROVE`/`REQUEST_CHANGES`, autofix, push, merge e mutations de branch permanecem fora do fluxo.
- Migration EF aditiva `20261222115812_PrReviewInlineComments` adiciona `InlineComments`, `InlineMaxPerReview` e `InlineMaxPerFile`; hooks existentes permanecem summary-only porque o default persistido é `false` e não há endpoint de update nesta fatia.
- Documentação operacional bilíngue atualizada em `docs/en/ADE-HARNESS.md`, `docs/pt/ADE-HARNESS.md`, `docs/en/features.md` e `docs/pt/features.md`.
- Validação local antes do merge: build Release limpo sem warnings, suíte API 4363/4363 com 8 skips esperados, regressão focada 58/58, client 262/262, migration SQL inspecionada e drift guards verdes. Validação final do PR: CI 26 verdes, 0 falhas, 2 skips; Qodana/Qodana Community verdes; Devin Review concluído com 0 achados.
- Permanecem fora desta entrega, por escopo: endpoint de update para habilitar inline em hooks existentes, inline em providers Git não-GitHub, checkout completo/worktree do PR, comentários multi-linha/file-level e qualquer decisão formal de aprovação/reprovação.

## Open Questions / Pending Ambiguity

- ~~O artifact atual já possui formato machine-readable suficientemente estável ou será necessário introduzir `inlineFindings` no contrato?~~ Resolvido: a saída machine-readable existente foi estendida de forma aditiva com `side`, `confidence`, `fingerprint` e `body`; o artifact permanece `schemaVersion=1` e guarda metadata auditável de inline comments.
- ~~O cap default deve ser 10/review + 3/arquivo ou mais conservador na v1?~~ Resolvido: defaults 10/review + 3/arquivo, com hard cap absoluto de 20/review e 3/arquivo para configuração.

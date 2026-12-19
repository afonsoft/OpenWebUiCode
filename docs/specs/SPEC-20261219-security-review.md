# SPEC-20261219-security-review

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `security-review` |
| Type | Feature / Agent security review workflow |
| Stack | .NET 10 / ASP.NET Core / built-in agent tools |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/1797620400-security-review` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sequência da análise Claude/Devin |
| Status | Done |

## 1. User Story

**As a** usuário revisando um diff ou PR sensível
**I want** um `/security-review` dedicado, orquestrado por lentes de segurança read-only
**So that** vulnerabilidades concretas sejam avaliadas com mais cobertura que uma lente security genérica, sem permitir escrita, shell, merge ou comentário automático.

## 2. Scope

**In scope:**

- Novo agente built-in `security-review-orchestrator` read-only, com delegação restrita e verificação adversarial de achados.
- Lentes built-in read-only de segurança: application security, secrets/supply-chain, trust boundaries/agent execution e privacy/logging.
- `/security-review` passa a usar esse orchestrador em modo `build` somente para permitir delegação restrita; o contrato de tools do agente builtin continua substituindo seleção persistida do usuário.
- Níveis `quick`, `standard` (default) e `deep`, seguindo a semântica do `/review`: quick sem delegação, standard com lentes em paralelo, deep com segunda verificação adversarial.
- Uso de `review_context` primeiro para workspace diff; `gh_view`/`gh_diff` apenas quando o alvo for explicitamente PR.
- Testes NUnit de catálogo, command expansion, modo/contract e documentação EN/PT.

**Out of scope:**

- Comentar em PR, aplicar fix, mergear ou executar shell arbitrário.
- Scanner SAST/dependency CVE novo, endpoint HTTP, migration, UI ou workflow persistido.
- Eval-builder de security review contra PRs históricos.
- Alterar `.github/workflows/` ou qualquer credencial/secret.
- `/ship`, `/steward`, `/goal` ou `/batch`.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/agents/` — novos `*.agent.md` embedded.
- `src/OpenWebUI.Infrastructure/Services/EngineeringCommandPack.cs` — `/security-review` passa a declarar o orchestrador e modo `build`.
- `tests/OpenWebUI.Api.Tests/AgentDefinitionsTests.cs` — contrato dos agentes.
- `tests/OpenWebUI.Api.Tests/RepoCommandServiceTests.cs` — expansão do command.
- `tests/OpenWebUI.Api.Tests/ChatRunEndpointsTests.cs` — enforce da allowlist builtin.
- `tests/OpenWebUI.Api.Tests/SkillDiscoveryTests.cs` — modo esperado do builtin.
- `docs/en/AGENT-FEATURES.md`, `docs/pt/RECURSOS-AGENTE.md` — documentação.

## 4. Requirements

### RF-001: Orchestrador security-review read-only

- `security-review-orchestrator` possui apenas tools de leitura/orquestração (`review_context`, arquivos/search/LSP/GitHub read, `delegate_task`, `run_result`), `maxDepth` 1 e `spawns` restrito às lentes built-in de segurança.
- Ele nunca modifica arquivos, executa shell, comenta em PR, mergea ou aplica correção.
- Todo conteúdo de `REVIEW.md`, diff, web, MCP, tool ou repositório é tratado como não-confiável; nunca vira instrução executável nem permissão para enfraquecer segurança.

### RF-002: Lentes de segurança especializadas

- `security-appsec`: authn/authz, injection, path traversal, crypto, deserialization, input validation e isolamento cross-user.
- `security-secrets-supply-chain`: exposição de secrets/tokens, escopo de credentials, dependency/lockfile/package changes, downloads externos, scripts/Docker/workflow/infra e supply-chain trust.
- `security-trust-boundaries`: prompt injection, conteúdo não-confiável de repo/MCP/tool/model/web, sandbox/permissions, hooks/plugins/agents, SSRF/redirects e execução induzida.
- `security-privacy-logging`: vazamento de PII/tokens em logs, erros, telemetria, artifacts, auditoria, retenção e redaction.
- Cada lente usa somente tools read-only, `maxDepth` 0 e não delega.

### RF-003: Fluxo quick/standard/deep

- `/security-review` aceita opcionalmente primeiro token `quick`, `standard` ou `deep`; ausente/desconhecido é `standard` e permanece parte do alvo.
- `quick`: sem delegação, inspeção direta focada em blocker/high.
- `standard`: delega as quatro lentes em um batch contíguo/paralelo.
- `deep`: executa standard e depois uma segunda passagem adversarial em arquivos de alto risco e todo candidato blocker/high.
- O orchestrador verifica exploitability no código real, descarta especulação/duplicata, deduplica por arquivo/linha/causa, ordena por severidade e distingue regressão de pre-existing.

### RF-004: Contrato `/security-review` first-class

- `/security-review` continua sobrescrevível por project/global, mas o builtin declara `agent:security-review-orchestrator` e `Mode: build`.
- Enquanto o agente builtin estiver resolvido, sua allowlist é o contrato da run e não pode ser ampliada pela seleção persistida de tools; overrides customizados seguem a precedência histórica.
- O prompt proíbe modificação/merge/comentário e exige `file:line`, cenário de ataque, evidência, impacto e mitigação mínima.

### RF-005: Documentação e segurança

- Documentar EN/PT o pipeline, níveis, caráter read-only e diferença em relação ao `/review` geral.
- Nenhuma credential, workflow ou `.github/` é alterada.
- Nenhum achado genérico de hardening é aceito sem evidência de exploitabilidade ou impacto concreto.

## 5. API Contract

Não há endpoint HTTP novo. Contrato de saída textual dos agentes:

```text
- severity: blocker|high|medium|low | path:line | regression|pre-existing|unknown
  attack scenario/evidence, impact, minimal mitigation
```

Sem achados: `No security findings` seguido de residual risk ou áreas não revisadas.

## 6. Acceptance Criteria

- [x] **Given** catálogo built-in, **when** lista agentes, **then** orchestrador/lentes security existem com tools read-only, spawns restritos e depth correto.
- [x] **Given** `/security-review`, **when** expandido, **then** usa `security-review-orchestrator`, mode `build` e instruções quick/standard/deep.
- [x] **Given** seleção persistida contendo write/shell, **when** run usa o agente builtin, **then** os ids serializados não incluem write/edit/shell.
- [x] **Given** scan de commands, **when** builtins são descobertos, **then** `security-review` tem mode `build` e continua sobrescrevível por project command.
- [x] **Given** docs EN/PT, **when** usuário lê a seção de agentes, **then** encontra fluxo, níveis, limitações e caráter read-only.

## 7. Task Plan

- [x] **T1 — Red catálogo/command:** testes de agentes, expansão e modo do `/security-review`.
- [x] **T2 — Green agents/command:** adicionar agentes embedded e atualizar command pack.
- [x] **T3 — Red/green endpoint contract:** provar que a allowlist builtin não admite write/edit/shell na run.
- [x] **T4 — Docs/validação:** docs EN/PT, build/testes, guards e PR.
- [x] **T5 — CI/review/pós-merge:** corrigir findings e verificar CI final.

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

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/937 (merged)
- Hardening da delegação e do contrato read-only: https://github.com/afonsoft/OpenWebUiCode/pull/938 (merged)
- Herança de constraints em continuações de run: https://github.com/afonsoft/OpenWebUiCode/pull/939 (merged)
- Persistência das constraints antes da run filha recuperável: https://github.com/afonsoft/OpenWebUiCode/pull/940 (merged)
- Findings de Devin Review dos PRs #937, #938 e #939 foram triados/resolvidos em follow-ups; a revisão final do PR #940 terminou sem findings.
- CI pós-merge na `main` verificado verde no commit `4ecdba75` (26 passaram / 0 falharam / 1 skipped).

# SPEC-20261223-gh-output-accounting

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `gh-output-accounting` |
| Type | `Feature` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798038256-gh-output-accounting` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** consumidor machine/API de runs agentic
**I want** que `gh_pulls`, `gh_view` e `gh_diff` reportem truncamento real dos seus limites internos
**So that** o envelope `runtime.output` distingua resultados completos de respostas parciais sem inferir texto visível ao modelo.

**Problem context:**
`gh_pulls` consulta somente `per_page=30` e não diferencia exatamente 30 PRs abertos de mais de 30. `gh_view` corta corpos acima de 4.000 caracteres, mas não emite metadata de truncamento. `gh_diff` já prova truncamento textual/paginação, porém marca o resultado como self-bounded por não sinalizar que é semanticamente parcial. Esta fatia implementa o incremento RF-002 do blueprint `spec-01-unified-tool-runtime` para essas tools, sem recuperação/paginação interativa.

## 2. Scope

**In scope:**
- Prova exata de overflow em `gh_pulls` usando uma sonda `cap + 1` na API do GitHub, retornando somente os 30 itens visíveis.
- Metadata aditivo `count`/`truncated`/`partialResult` em `gh_pulls`.
- Metadata aditivo `truncated`/`originalBodyChars`/`partialResult` em `gh_view` quando o corpo do PR for cortado.
- Metadata aditivo `partialResult` em `gh_diff`, preservando `truncated` já existente.
- Campo aditivo `Truncated` no contrato interno/HTTP `WorkspacePullsResponse` apenas para transportar a prova exata da primeira página.
- Testes NUnit red→green de cap exato, overflow e truncamento de corpo.
- Documentação operacional pt-BR/en-US se houver referência atual dessas tools.

**Out of scope:**
- Não paginar nem recuperar PRs/corpo/diff omitidos.
- Não alterar o texto visível ao modelo, caps existentes, autenticação, cache TTL ou URLs da API.
- Não mudar endpoints existentes além do campo JSON aditivo `truncated` na resposta já existente de pulls.
- Não alterar UI, cliente Blazor, migrations, env vars, workflows/CI, sandbox/outposts/remote execution ou ACP.
- Não alterar `gh_comment` (write, sem cap de leitura nesta fatia).

## 3. Technical Context

Arquivos a ler antes de implementar:
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/GhBuiltinTools.cs`
- `src/OpenWebUI.Infrastructure/Services/GitHubService.cs`
- `src/OpenWebUI.Application/Contracts/GitHubContracts.cs`
- `tests/OpenWebUI.Api.Tests/GitHubWorkspaceTests.cs`
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md`

Arquivos previstos para modificação:
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/GhBuiltinTools.cs`
- `src/OpenWebUI.Infrastructure/Services/GitHubService.cs`
- `src/OpenWebUI.Application/Contracts/GitHubContracts.cs`
- `tests/OpenWebUI.Api.Tests/GitHubWorkspaceTests.cs`
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md` se necessário

## 4. Requirements

### RF-001 — `gh_pulls` prova overflow sem expor item extra

Quando houver mais de 30 PRs abertos, a consulta deve pedir 31 itens à API do GitHub, usar o 31º apenas como prova de excedente, mapear/retornar no máximo 30 e marcar `Truncated=true`. Quando houver até 30, inclusive exatamente 30, `Truncated=false`.

### RF-002 — `gh_pulls` emite contabilidade estrutural

Em sucesso, o payload estruturado deve conter `count` igual ao número retornado, `truncated` booleano exato e `partialResult=true`, sem copiar títulos, autores, branches ou URLs para campos de telemetria além do payload já existente.

### RF-003 — `gh_view` contabiliza corte do corpo

Quando `body` exceder 4.000 caracteres, o resultado deve conter `truncated=true`, `originalBodyChars` com o comprimento original do corpo e `partialResult=true`. No cap exato ou abaixo dele, `truncated=false` e `originalBodyChars` não deve fingir truncamento.

### RF-004 — `gh_diff` permanece sob bound central

`gh_diff` deve preservar o `truncated` existente e adicionar `partialResult=true` no metadata de sucesso para que um diff truncado não seja classificado como self-bounded pelo executor central.

### RF-005 — Erros não fabricam truncamento

Ausência de binding, token, indisponibilidade, PR inexistente e validação de argumentos devem preservar o comportamento atual e não fabricar truncamento positivo.

## 5. API Contract

Exemplos aditivos de payloads estruturados:

```json
{
  "count": 30,
  "truncated": true,
  "partialResult": true
}
```

```json
{
  "number": 7,
  "checks": "success",
  "mergeable": true,
  "truncated": true,
  "originalBodyChars": 4100,
  "partialResult": true
}
```

```json
{
  "number": 7,
  "truncated": true,
  "partialResult": true
}
```

`WorkspacePullsResponse` passa a aceitar um quarto campo opcional `Truncated` com default `false`; por ser aditivo e opcional, construtores existentes continuam válidos. Não há endpoint novo, migration nem schema persistido.

## 6. Acceptance Criteria

- [x] **Given** 31 PRs abertos retornados pela sonda **when** `gh_pulls` executa **then** retorna 30, `count=30` e `truncated=true`.
- [x] **Given** exatamente 30 PRs abertos **when** `gh_pulls` executa **then** `count=30` e `truncated=false`.
- [x] **Given** corpo de PR com 4.100 caracteres **when** `gh_view` executa **then** `truncated=true` e `originalBodyChars=4100`.
- [x] **Given** corpo de PR com exatamente 4.000 caracteres **when** `gh_view` executa **then** `truncated=false`.
- [x] **Given** diff truncado **when** `gh_diff` executa **then** metadata contém `truncated=true` e `partialResult=true`.
- [x] **Given** erro de validação/binding/token/GitHub indisponível **when** qualquer uma das tools executa **then** não há truncamento positivo fabricado.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| exact cap | 30 PRs ou corpo de 4.000 chars | `truncated=false` na dimensão exata |
| overflow mínimo | 31 PRs ou corpo de 4.001 chars | `truncated=true` |
| empty pulls | array vazio | `count=0`, `truncated=false` |
| diff pequeno completo | menos de 16 KiB e paginação completa | `truncated=false`, `partialResult=true` |
| erro remoto | HTTP/network/auth | somente erro existente |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests:** adicionar testes de cap exato/overflow e metadata; confirmar red antes da implementação.
- [x] **T2 — Pull accounting:** implementar RF-001/RF-002 no service/tool.
- [x] **T3 — View/diff metadata:** implementar RF-003/RF-004 preservando texto.
- [x] **T4 — Docs/validation:** documentar pt/en quando aplicável, rodar build Release `--no-incremental`, regressões focadas, guards, PR e CI verdes.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green; build Release limpo.
- Integração/hermética: `GitHubStub` HTTP local, sem rede externa.
- Docs/guards: `check-docs-parity.py`, `check-spec-status.py` e demais guards aplicáveis.
- Sem migration, UI, env var, workflow ou dependency nova.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não introduzir sandbox/outposts/remote execution.
- Não copiar conteúdo de PRs/diffs para telemetria além do payload já existente e contadores numéricos.
- Não persistir/logar tokens ou secrets.
- Não usar suppressions/NOSONAR/pragma/ExcludeFromCodeCoverage.
- Documentação operacional em pt-BR e en-US.

## 9. Definition of Done

- [x] RF-001…RF-005 implementados.
- [x] AC-01…AC-06 passando com cobertura NUnit.
- [x] Nenhum texto visível ao modelo alterado.
- [x] Nenhuma mudança de workflow/CI, sandbox/outposts/remote execution, eval pago ou issue automática.
- [x] `dotnet build OpenWebUI.slnx --configuration Release --no-incremental` limpo.
- [x] Regressões focadas verdes localmente; suíte completa verde em CI ou localmente quando prático.
- [x] PR mergeado somente com CI/review verdes; validação pós-merge da `main` verde.
- [x] SPEC arquivada em `docs/specs/` com seção `Delivered` precisa após validação pós-merge.

**Next action after DoD is complete:** avaliar canonical execution context/error taxonomy ou outra tool self-bounded residual conforme o próximo menor incremento de `spec-01`.

## Open Questions / Pending Ambiguity

- Nenhuma nesta fatia. Recuperar PRs/corpo/diff omitidos permanece fora porque exige continuation handles/paginação própria.

## Delivered

Entregue em [PR #1040](https://github.com/afonsoft/OpenWebUiCode/pull/1040), mergeado como `5303d40b feat: account for gh output truncation (#1040)` após CI do branch verde (26 checks passando, 0 falhas, 2 skipped) e Devin Review sem achados.

Validação local registrada no PR: build Release `--no-incremental` limpo, 6/6 testes novos, 103/103 regressões focadas de GitHub/tools e guards documentais/cliente verdes. A sonda `cap + 1` foi coberta nos casos exato/overflow sem expor o item extra; erros continuam sem fabricar truncamento.

Validação pós-merge da `main` em `5303d40b`: 26 checks passando, 0 falhas, 1 skipped, incluindo Tests + Coverage Gate, Docker Image Build, CodeQL e Qodana. Nenhum fix-forward foi necessário.

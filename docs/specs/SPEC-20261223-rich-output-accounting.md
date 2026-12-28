# SPEC-20261223-rich-output-accounting

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `rich-output-accounting` |
| Type | `Feature` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798029632-rich-output-accounting` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** consumidor machine/API de runs agentic
**I want** que `read_archive` e `read_sqlite` informem truncamento real dos seus caps internos
**So that** o envelope `runtime.output` distingua resultados completos de listas/consultas parciais sem inferir texto visível ao modelo.

**Problem context:**
`read_archive` limita listagem a 500 entradas e membros a 64 KiB, mas não emite payload estruturado. `read_sqlite` limita tabelas a 100, linhas a 200 e colunas a 20, também sem metadata estruturado; a listagem de tabelas usa `LIMIT 100` sem prova de excedente. Esses outputs são self-bounded e fazem parte da migração incremental de RF-002 do blueprint `spec-01-unified-tool-runtime`.

## 2. Scope

**In scope:**
- Metadata aditivo e exato para listagem/extração de `read_archive`.
- Metadata aditivo e exato para listagem de tabelas e SELECT de `read_sqlite`.
- Prova de excedente/cap exato quando aplicável, sem copiar conteúdo para telemetria.
- Testes red→green de cap exato, excedente, zero resultados e erros.
- Documentação operacional pt-BR/en-US.

**Out of scope:**
- Mudanças no texto visível ao modelo, formato Markdown, caps ou comportamento de leitura.
- `read_pdf` (já emite `truncated` estrutural), `gh_*`, paginação/continuation handles ou recuperação de conteúdo omitido.
- Canonical execution context/error taxonomy, UI, migrations, env vars, workflows/CI, sandbox/outposts/remote execution ou ACP v2.

## 3. Technical Context

**Where the change happens:**
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ReadRichBuiltinTools.cs` — implementação dos readers.
- `tests/OpenWebUI.Api.Tests/ReadRichBuiltinToolsTests.cs` — testes existentes de archive/sqlite.
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md` — contrato operacional.

**Files to read before implementing:**
- `docs/specs/SPEC-20261223-tool-output-accounting-migration.md`
- `docs/specs/SPEC-20261223-tool-result-runtime-envelope.md`
- `docs/specs/SPEC-20261223-builtin-output-accounting.md`
- `docs/specs/SPEC-20261223-lsp-output-accounting.md`
- arquivos listados acima.

**Files to create or modify:**
```text
.specs/SPEC-20261223-rich-output-accounting.md
src/OpenWebUI.Infrastructure/ChatTools/Tools/ReadRichBuiltinTools.cs
tests/OpenWebUI.Api.Tests/ReadRichBuiltinToolsTests.cs
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
```

## 4. Requirements

### RF-001 — Archive listing exato
A listagem de `.zip` deve retornar metadata com quantidade exibida, total de entradas e `truncated=true` somente quando o total exceder `MaxEntries`.

### RF-002 — Archive member exato
A extração de membro deve retornar `truncated=true` somente quando o tamanho do membro exceder o cap de leitura; cap exato deve ser `false`. Quando o tamanho original for conhecido, pode ser exposto em campo específico de bytes sem confundi-lo com `originalOutputChars` de caracteres Unicode.

### RF-003 — SQLite tables exato
A listagem de tabelas deve medir o total real filtrado e retornar quantidade exibida/total/truncamento; exatamente 100 tabelas não pode ser tratada como truncada.

### RF-004 — SQLite SELECT exato
O SELECT deve retornar metadata com linhas exibidas, truncamento de linhas provado pela leitura de uma linha extra, colunas exibidas/totais e truncamento de colunas quando `FieldCount > MaxCols`. O campo raiz `truncated` deve ser verdadeiro se linhas ou colunas foram omitidas.

### RF-005 — Erros não fabricam truncamento
Erros de path, zip inválido, membro ausente, query não-SELECT ou erro SQLite devem preservar o texto existente e não devem fabricar metadata de truncamento positivo.

## 5. API Contract

Exemplos aditivos de payloads estruturados:

```json
{
  "count": 500,
  "total": 501,
  "truncated": true,
  "partialResult": true
}
```

```json
{
  "truncated": true,
  "originalBytes": 70000,
  "capBytes": 65536,
  "partialResult": true
}
```

```json
{
  "rows": 200,
  "rowTruncated": true,
  "columns": 20,
  "totalColumns": 21,
  "columnTruncated": true,
  "truncated": true,
  "partialResult": true
}
```

Não há endpoint novo nem mudança de schema persistido. O envelope runtime existente consome `truncated` por `ToolExecutor`; campos numéricos adicionais são informativos e não copiam conteúdo. Como esses outputs são semanticamente parciais, o metadata inclui `partialResult=true` para preservar o bound central de linhas/bytes em vez de tratá-los como self-bounded.

## 6. Acceptance Criteria

- [x] **Given** zip com mais de 500 entradas **when** listado **then** metadata contém `count=500`, `total` real e `truncated=true`.
- [x] **Given** zip com exatamente 500 entradas **when** listado **then** `truncated=false`.
- [x] **Given** membro maior que 64 KiB **when** extraído **then** `truncated=true` e tamanho original em bytes é exposto sem confundir bytes/chars.
- [x] **Given** membro de exatamente 64 KiB **when** extraído **then** `truncated=false`.
- [x] **Given** SQLite com mais de 100 tabelas **when** listado **then** metadata distingue total real de exibidos e marca truncamento.
- [x] **Given** SQLite com exatamente 100 tabelas **when** listado **then** `truncated=false`.
- [x] **Given** SELECT com mais de 200 linhas ou mais de 20 colunas **when** executado **then** metadata prova truncamento de linhas/colunas.
- [x] **Given** SELECT sem linhas ou erros de validação **when** executado **then** não há truncamento positivo fabricado.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| exact cap | 500 entradas, 64 KiB, 100 tabelas ou 200 linhas | `truncated=false` para a dimensão exata |
| unicode no membro | UTF-8 multibyte | truncamento permanece medido em bytes do membro, não em chars do texto decodificado |
| zero rows | SELECT válido sem linhas | metadata estrutural com `truncated=false` |
| query inválida | erro SQLite | somente erro existente |
| arquivo binário inválido | zip inválido | somente erro existente |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests:** adicionar testes de caps exatos/excedentes e erros; confirmar red antes da implementação.
- [x] **T2 — Archive metadata:** implementar RF-001/RF-002 preservando texto.
- [x] **T3 — SQLite metadata:** implementar RF-003/RF-004 preservando texto.
- [x] **T4 — Executor/envelope:** validar composição quando prático usando fluxo genérico existente.
- [x] **T5 — Docs/validation:** documentar pt/en, rodar build Release `--no-incremental`, regressões focadas, guards, PR e CI verdes.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green; build Release limpo.
- Integração/hermética: zips e SQLite reais em workspace temporário.
- Docs: `check-docs-parity.py` e `check-spec-status.py` verdes.
- Sem migration, UI, env var, workflow ou dependency nova.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não introduzir sandbox/outposts/remote execution.
- Não copiar conteúdo de arquivos/consultas para telemetria além de contadores numéricos.
- Não persistir/logar secrets além do mecanismo existente.
- Não usar suppressions/NOSONAR/pragma/ExcludeFromCodeCoverage.
- Documentação operacional em pt-BR e en-US.

## 9. Definition of Done

- [x] RF-001…RF-005 implementados.
- [x] AC-01…AC-08 passando com cobertura NUnit.
- [x] Nenhum texto visível ao modelo alterado.
- [x] Nenhuma mudança de workflow/CI, sandbox/outposts/remote execution, eval pago ou issue automática.
- [x] `dotnet build OpenWebUI.slnx --configuration Release --no-incremental` limpo.
- [x] Regressões focadas verdes localmente; suíte completa verde em CI ou localmente quando prático.
- [x] PR mergeado somente com CI/review verdes; validação pós-merge da `main` verde.
- [x] SPEC arquivada em `docs/specs/` com seção `Delivered` precisa após validação pós-merge.

**Next action after DoD is complete:** avaliar `gh_*` output accounting ou avançar para canonical execution context/error taxonomy, conforme o próximo menor incremento de `spec-01`.

## Open Questions / Pending Ambiguity

- Nenhuma nesta fatia. Recuperar entradas/linhas/colunas omitidas permanece fora porque exige continuation handles/paginação própria.


## Delivered

Entregue em [PR #1038](https://github.com/afonsoft/OpenWebUiCode/pull/1038) (`feat: account for rich reader output truncation`, mergeado externamente antes de todos os checks de branch terminarem). Validação local antes do PR: build Release `--no-incremental` limpo, regressão focada 27/27 verde, regressão ampliada `BuiltinToolsTests` 244/244 verde e guards documentais/SPEC/client verdes. Devin Review não reportou achados. A análise Qodana do branch falhou por um achado stale de escopo de `outputPath` já corrigido na `main` pelo [PR #1036](https://github.com/afonsoft/OpenWebUiCode/pull/1036) antes do merge; a validação pós-merge da `main` no commit `7963e783` terminou integralmente verde com 26 checks passando, 0 falhas e 1 skip, incluindo `Qodana Community for .NET` e `Tests + Coverage Gate (NUnit)`.

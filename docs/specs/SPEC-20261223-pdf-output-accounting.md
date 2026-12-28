# SPEC-20261223-pdf-output-accounting

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `pdf-output-accounting` |
| Type | `Feature` |
| Stack | `.NET 10, C# 14, ASP.NET Core, NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798041002-pdf-output-accounting` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** consumidor machine/API de runs agentic
**I want** que `read_pdf` informe com precisão as dimensões de truncamento/paginação do seu cap interno
**So that** o envelope `runtime.output` não trate um PDF parcial como output completo/self-bounded e o modelo possa continuar por `startPage` com contabilidade confiável.

**Problem context:**
`read_pdf` já limita a chamada a 20 páginas e 64 KiB e emite `truncated`, mas não distingue corte por páginas de corte por caracteres nem sinaliza `partialResult=true`. Sem esse marcador, um resultado semanticamente parcial pode ser tratado como self-bounded pelo executor central. Esta fatia implementa o próximo incremento pequeno de RF-002 do blueprint `spec-01-unified-tool-runtime`, sem mudar caps, texto visível ou paginação.

## 2. Scope

**In scope:**
- Metadata aditivo `partialResult=true` em sucesso de `read_pdf`.
- Metadata aditivo `pageTruncated` e `charTruncated` separando corte por páginas de corte por texto.
- Testes NUnit red→green cobrindo PDF completo, cap de páginas e cap de caracteres.
- Documentação operacional pt-BR/en-US do contrato de metadata.

**Out of scope:**
- Não alterar texto visível ao modelo, cap de 20 páginas, cap de 64 KiB, sandbox ou formato de erro.
- Não extrair páginas além do cap nem implementar continuation handle opaco/recuperação de conteúdo omitido.
- Não alterar `read_archive`, `read_sqlite`, outros readers, UI, migrations, env vars, workflows/CI, sandbox/outposts/remote execution ou ACP.

## 3. Technical Context

Arquivos a ler antes de implementar:
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ReadRichBuiltinTools.cs`
- `tests/OpenWebUI.Api.Tests/ReadPdfBuiltinToolTests.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md`

Arquivos previstos para modificação:
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ReadRichBuiltinTools.cs`
- `tests/OpenWebUI.Api.Tests/ReadPdfBuiltinToolTests.cs`
- `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md`

## 4. Requirements

### RF-001 — Sucesso de `read_pdf` é explicitamente parcial

Todo resultado de sucesso de `read_pdf` deve carregar `partialResult=true` porque a ferramenta é intrinsecamente paginada/capada e não representa necessariamente o documento inteiro.

### RF-002 — Dimensões de truncamento são separadas

O metadata de sucesso deve incluir `pageTruncated=true` somente quando houver páginas após o intervalo retornado e `charTruncated=true` somente quando o cap de 64 KiB cortar texto dentro do intervalo. O agregado `truncated` existente deve permanecer verdadeiro quando qualquer dimensão omitir conteúdo.

### RF-003 — Erros não fabricam truncamento

Ausência de arquivo, path inválido/fora do workspace, `startPage` inválido/além do fim, PDF criptografado/formato inválido e erro de I/O devem preservar o comportamento atual e não fabricar truncamento positivo.

## 5. API Contract

Exemplo aditivo de metadata em sucesso:

```json
{
  "pages": 23,
  "startPage": 1,
  "endPage": 20,
  "truncated": true,
  "pageTruncated": true,
  "charTruncated": false,
  "partialResult": true
}
```

Não há endpoint novo, contrato HTTP novo, migration nem schema persistido.

## 6. Acceptance Criteria

- [x] **Given** PDF de 2 páginas abaixo dos caps **when** `read_pdf` executa **then** `truncated=false`, `pageTruncated=false`, `charTruncated=false` e `partialResult=true`.
- [x] **Given** PDF de 23 páginas **when** `read_pdf` executa na página 1 **then** retorna até a página 20, `truncated=true`, `pageTruncated=true`, `charTruncated=false` e `partialResult=true`.
- [x] **Given** texto que excede 64 KiB na primeira página **when** `read_pdf` executa **then** `truncated=true`, `charTruncated=true` e `partialResult=true`.
- [x] **Given** erro de validação/leitura **when** `read_pdf` executa **then** não há metadata de truncamento positivo fabricado.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| exact page count | exatamente 20 páginas sem corte de texto | `pageTruncated=false`, `truncated=false` |
| página inicial posterior | `startPage` menor que total, sem páginas restantes após intervalo | `pageTruncated=false` |
| erro remoto/local | arquivo ausente/PDF inválido | somente erro existente |

## 7. Task Plan (agent execution)

- [x] **T1 — Red tests:** adicionar assertions de metadata aos cenários existentes e um caso exato; confirmar red antes da implementação.
- [x] **T2 — Metadata:** implementar RF-001/RF-002 preservando texto/caps.
- [x] **T3 — Docs/validation:** documentar pt/en, rodar build Release `--no-incremental`, regressões focadas, guards, PR e CI verdes.

**7.1 Validation strategy by type/stack**
- .NET: NUnit red-green; build Release limpo.
- Testes herméticos com PDFs gerados localmente via PdfPig, sem rede externa.
- Docs/guards: `check-docs-parity.py`, `check-spec-status.py` e demais guards aplicáveis.
- Sem migration, UI, env var, workflow ou dependency nova.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não introduzir sandbox/outposts/remote execution.
- Não copiar texto do PDF para telemetria além dos contadores/booleanos.
- Não persistir/logar secrets.
- Não usar suppressions/NOSONAR/pragma/ExcludeFromCodeCoverage.
- Documentação operacional em pt-BR e en-US.

## 9. Definition of Done

- [x] RF-001…RF-003 implementados.
- [x] AC-01…AC-04 passando com cobertura NUnit.
- [x] Nenhum texto visível ao modelo alterado.
- [x] Nenhuma mudança de workflow/CI, sandbox/outposts/remote execution, eval pago ou issue automática.
- [x] `dotnet build OpenWebUI.slnx --configuration Release --no-incremental` limpo.
- [x] Regressões focadas verdes localmente; suíte completa verde em CI ou localmente quando prático.
- [x] PR mergeado somente com CI/review verdes; validação pós-merge da `main` verde.
- [x] SPEC arquivada em `docs/specs/` com seção `Delivered` precisa após validação pós-merge.

**Next action after DoD is complete:** avaliar `run_result`/`delegate_task` output accounting ou canonical execution context/error taxonomy conforme o próximo menor incremento de `spec-01`.

## Open Questions / Pending Ambiguity

- Nenhuma nesta fatia. Recuperar texto/páginas omitidas permanece fora porque já existe paginação explícita por `startPage` e continuation handles opacos são um incremento separado.

## Delivered

Entregue em [PR #1041](https://github.com/afonsoft/OpenWebUiCode/pull/1041), mergeado como `e742ce34 feat: account for pdf output truncation (#1041)` após CI do branch verde (26 checks passando, 0 falhas, 2 skipped) e Devin Review sem achados.

Validação local registrada no PR: build Release `--no-incremental` limpo, 12/12 testes focados de `read_pdf`, 256/256 regressões focadas de builtins/readers e guards documentais/cliente verdes. Os casos cobriram PDF completo, cap exato de 20 páginas, overflow de páginas, corte de texto e erros sem truncamento fabricado.

Validação pós-merge da `main` integrada em `69359b1a`: 26 checks passando, 0 falhas, 1 skipped, incluindo Tests + Coverage Gate, Docker Image Build, CodeQL e Qodana. Os checks do commit imediato `e742ce34` foram substituídos/cancelados quando `69359b1a` avançou a `main`; a validação operacional final usou o commit integrado mais recente e não exigiu fix-forward.

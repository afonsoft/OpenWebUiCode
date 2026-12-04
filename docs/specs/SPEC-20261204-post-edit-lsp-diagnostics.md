# SPEC-20261204-post-edit-lsp-diagnostics

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `post-edit-lsp-diagnostics` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/Devin-20261204-post-edit-lsp-diagnostics` |
| Ticket | `[sem Issue — usuário aprovou implementação direta em sequência]` |
| Status | `Completed` |

## 1. User Story

**As a** usuário do agente de codificação
**I want** diagnósticos LSP frescos imediatamente após writes/edits/patches
**So that** corrija erros no mesmo turno sem depender do modelo lembrar de consultar o LSP.

**Problem context:**
`file_write` e `file_edit` apenas sincronizam documentos e formatam; a resposta não informa erros introduzidos. opencode fecha esse loop com diagnostics no resultado da edição.

## 2. Scope

**In scope:**
- Sincronizar arquivos alterados com o LSP e aguardar diagnostics curtos após `file_write`, `file_edit` e `apply_patch`.
- Incluir no output/Details um bloco compacto por arquivo com severity, range e mensagem.
- Timeout/failure do LSP degrada sem bloquear a edição bem-sucedida.
- Arquivos sem linguagem LSP mapeada não emitem ruído de indisponibilidade.

**Out of scope:**
- Auto-fix sem ação do modelo.
- Novo backend LSP ou linguagens adicionais.
- Renames/code actions.

## 3. Technical Context

**Where the change happens:** builtin chat tools and tool-output shaping in `OpenWebUI.Infrastructure`, with NUnit coverage in `tests/OpenWebUI.Api.Tests`.

**Files to read before implementing:**
- `CLAUDE.md`, `.claude/rules/global-rules.md`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/FileBuiltinTools.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ApplyPatchBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/LspBuiltinTools.cs`
- `src/OpenWebUI.Infrastructure/Lsp/LspService.cs`

**Files to create or modify:**
```text
src/OpenWebUI.Infrastructure/ChatTools/Tools/FileBuiltinTools.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/ApplyPatchBuiltinTool.cs
src/OpenWebUI.Infrastructure/Lsp/*
tests/OpenWebUI.Api.Tests/
```

## 4. Requirements

### RF-001: Diagnostics após write/edit
- **Description:** toda mutação de arquivo deve disparar sync LSP e coletar diagnostics atualizados.
- **Rules:** respeitar timeout curto; nunca duplicar diagnostics idênticos; não expor caminhos fora do workspace.
- **Input → Output:** arquivo alterado → output textual/Details com diagnostics ou indicação de indisponibilidade.
### RF-002: Diagnostics após patch multi-arquivo
- **Description:** `apply_patch` deve agregar diagnostics por arquivo alterado.
- **Rules:** atomicidade existente preservada; diagnostics não alteram o resultado da mutação.
### RF-003: Testes
- **Description:** testes unitários devem provar inclusão de erro novo, ausência de erro, timeout/degradação e multi-arquivo.

## 6. Acceptance Criteria

- [ ] **Given** um edit introduz erro C# **when** `file_edit` conclui **then** a resposta contém o diagnostic do arquivo
- [ ] **Given** um edit válido **when** `file_write` conclui **then** não há bloco falso de erro
- [ ] **Given** o LSP falha **when** a mutação ocorre **then** a mutação continua bem-sucedida e a resposta degrada sem exception
- [ ] **Given** um patch altera dois arquivos **when** `apply_patch` conclui **then** diagnostics são agrupados por arquivo

## 7. Task Plan

- [x] **T1 — Discovery:** confirmar APIs/contratos existentes.
- [x] **T2 — Implementation:** implementar o mínimo completo da SPEC.
- [x] **T3 — Tests:** adicionar testes NUnit cobrindo critérios e edge cases.
- [x] **T4 — Validation:** `dotnet build OpenWebUI.slnx` e `dotnet test tests/OpenWebUI.Api.Tests` verdes.
- [x] **T5 — PR:** abrir PR dedicado e atualizar a SPEC conforme entrega.

**Validation:** unit/integration tests; quality gate sem reduzir cobertura.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; PR dedicado por SPEC.
- Não alterar workflows do GitHub nem commitar secrets.
- Paths devem permanecer confinados ao workspace (`LocalPathGuard`).
- Sem expandir escopo; mudanças relevantes exigem atualizar a SPEC primeiro.

## 9. Definition of Done

- [x] Requisitos implementados.
- [x] Critérios cobertos por testes.
- [x] Edge cases tratados.
- [x] Build/testes locais verdes.
- [x] Guardrails respeitados.
- [x] Sem PII/tokens em logs.

## Open Questions / Pending Ambiguity

- Nenhuma. Direção aprovada pelo usuário em 2026-12-04.

## Delivered

- [PR #828](https://github.com/afonsoft/OpenWebUiCode/pull/828) merged into `main`.

# SPEC-20261204-lsp-mutation-tools

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `lsp-mutation-tools` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/Devin-20261204-lsp-mutation-tools` |
| Ticket | `[sem Issue — usuário aprovou implementação direta em sequência]` |
| Status | `Completed` |

## 1. User Story

**As a** usuário do agente de codificação
**I want** renomes e code actions semanticamente corretos via LSP
**So that** execute refactors seguros sem reimplementar análise de linguagem no harness.

**Problem context:**
As tools LSP atuais são read-only. oh-my-pi expõe rename, rename_file e code_actions com write approval. A decisão anterior contra tree-sitter permanece correta: LSP entrega o valor sem runtime nativo pesado.

## 2. Scope

**In scope:**
- Novas actions LSP para `rename`, `implementation` e `type_definition`.
- Novo builtin `lsp_rename_file` ou action equivalente para rename/move de arquivo com atualização de references quando o servidor suportar.
- Novo builtin/action `lsp_code_actions` para listar e aplicar code actions selecionadas.
- Write approval/checkpoint antes de mutações e rollback seguro em falha parcial.

**Out of scope:**
- Rename cross-language custom além do servidor LSP.
- Formatadores ou quick fixes específicos por linguagem.
- AST/tree-sitter.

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
src/OpenWebUI.Infrastructure/ChatTools/Tools/LspBuiltinTools.cs
src/OpenWebUI.Infrastructure/Lsp/LspService.cs
src/OpenWebUI.Infrastructure/Lsp/LspClient.cs
tests/OpenWebUI.Api.Tests/
```

## 4. Requirements

### RF-001: LSP navigation v2
- **Description:** expor `implementation` e `type_definition` como read-only.
- **Input → Output:** path/posição → locations serializadas no formato existente.
### RF-002: Rename símbolo
- **Description:** aplicar `textDocument/rename` e materializar WorkspaceEdit dentro do workspace.
- **Rules:** requer write approval; paths validados; falha parcial faz rollback; resultado lista arquivos alterados.
### RF-003: Rename arquivo
- **Description:** usar operação de rename/move com `willRenameFiles`/WorkspaceEdit quando suportado; fallback manual apenas se não houver edits semânticos.
- **Rules:** destino dentro do workspace; não sobrescreve arquivo existente; rollback atômico.
### RF-004: Code actions
- **Description:** listar actions por range/diagnostics e aplicar uma action explicitamente selecionada.
- **Rules:** apenas actions com WorkspaceEdit executável; commands externos ficam fora da v1.

## 6. Acceptance Criteria

- [x] **Given** um símbolo C# é renomeado **when** rename é aprovado **then** todas as references no workspace são atualizadas
- [x] **Given** servidor não suporta rename de arquivo **when** rename_file é chamado **then** erro claro sem mutação parcial
- [x] **Given** uma code action com WorkspaceEdit é aplicada **when** execution ocorre **then** arquivos alterados são reportados
- [x] **Given** target fora do workspace é retornado **when** WorkspaceEdit é validado **then** operação é rejeitada antes de escrever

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

- [PR #832](https://github.com/afonsoft/OpenWebUiCode/pull/832) merged into `main`.


# SPEC-20261204-resilient-edit-matching

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `resilient-edit-matching` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/Devin-20261204-resilient-edit-matching` |
| Ticket | `[sem Issue — usuário aprovou implementação direta em sequência]` |
| Status | `In implementation` |

## 1. User Story

**As a** usuário do agente de codificação
**I want** um motor de edição tolerante a pequenas variações de whitespace/contexto
**So that** reduza falhas `old_string not found` e retrabalho de leitura/reenvio de arquivos.

**Problem context:**
`file_edit` exige match ordinal exato; opencode mantém exact-first e fallbacks line-trimmed/block-anchor. oh-my-pi vai além com hashlines, mas a v1 segura é fallback textual explicável.

## 2. Scope

**In scope:**
- Exact match continua prioridade absoluta.
- Fallback deterministico line-trimmed para `file_edit`.
- Fallback block-anchor usando primeira/última linha não vazia para blocos multi-linha.
- Resultado indica qual estratégia aplicou e falha quando houver ambiguidade.

**Out of scope:**
- Hashline edit format/model-specific grammars.
- Fuzzy replacement irrestrito por similaridade.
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
src/OpenWebUI.Infrastructure/ChatTools/Tools/FileBuiltinTools.cs
src/OpenWebUI.Infrastructure/ChatTools/ApplyPatch.cs
tests/OpenWebUI.Api.Tests/
```

## 4. Requirements

### RF-001: Exact-first preservado
- **Description:** se houver match exato válido, comportamento atual não muda.
- **Rules:** exact nunca é substituído por fallback; `replace_all` mantém semântica.
### RF-002: Line-trimmed fallback
- **Description:** quando exact falha, comparar linhas com trim de pontas e exigir exatamente um match estrutural.
- **Input → Output:** old_string com whitespace divergente → replace aplicado preservando indentação atual quando possível.
- **Rules:** fallback só é usado quando exact falha e existe exatamente uma região candidata, independentemente de `replace_all`.
### RF-003: Block-anchor fallback
- **Description:** para blocos multi-linha, primeira/última linha não vazia devem ancorar exatamente uma região candidata; conteúdo interno não-vazio deve ter correspondência linha-a-linha após trim; linhas whitespace-only podem variar.
- **Rules:** zero ou múltiplos matches → erro explicando ambiguidade/ausência.
### RF-004: Observabilidade mínima
- **Description:** output/Details deve informar `match_strategy` (`exact`, `line_trimmed`, `block_anchor`).

## 6. Acceptance Criteria

- [ ] **Given** whitespace final difere **when** edit ocorre **then** fallback aplica exatamente uma substituição
- [ ] **Given** duas regiões candidatas existem **when** fallback é necessário **then** erro de ambiguidade sem mutação
- [ ] **Given** match exato existe **when** edit ocorre **then** estratégia reportada é exact
- [ ] **Given** nenhuma região existe **when** edit ocorre **then** erro preserva diagnóstico útil

## 7. Task Plan

- [ ] **T1 — Discovery:** confirmar APIs/contratos existentes.
- [ ] **T2 — Implementation:** implementar o mínimo completo da SPEC.
- [ ] **T3 — Tests:** adicionar testes NUnit cobrindo critérios e edge cases.
- [ ] **T4 — Validation:** `dotnet build OpenWebUI.slnx` e `dotnet test tests/OpenWebUI.Api.Tests` verdes.
- [ ] **T5 — PR:** abrir PR dedicado e atualizar a SPEC conforme entrega.

**Validation:** unit/integration tests; quality gate sem reduzir cobertura.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; PR dedicado por SPEC.
- Não alterar workflows do GitHub nem commitar secrets.
- Paths devem permanecer confinados ao workspace (`LocalPathGuard`).
- Sem expandir escopo; mudanças relevantes exigem atualizar a SPEC primeiro.

## 9. Definition of Done

- [ ] Requisitos implementados.
- [ ] Critérios cobertos por testes.
- [ ] Edge cases tratados.
- [ ] Build/testes locais verdes.
- [ ] Guardrails respeitados.
- [ ] Sem PII/tokens em logs.

## Open Questions / Pending Ambiguity

- Nenhuma. Direção aprovada pelo usuário em 2026-12-04.

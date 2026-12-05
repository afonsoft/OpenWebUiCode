# SPEC-20261205-hashline-editing

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `hashline-editing` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/Devin-20261205-hashline-editing` |
| Ticket | `[sem Issue — usuário aprovou implementação direta em sequência]` |
| Status | `In implementation` |

## 1. User Story

**As a** usuário do agente de codificação
**I want** que leituras e edições de arquivos usem snapshots endereçáveis e rejeitem bases desatualizadas
**So that** o agente edite código com menos tokens, menos ambiguidade e sem sobrescrever silenciosamente mudanças feitas depois da leitura.

**Problem context:**
A comparação aprovada em 2026-12-05 com opencode, oh-my-pi e Sandcastle identificou o hashline editing do oh-my-pi como a próxima melhoria de maior ROI. O OpenWebUiCode já tem `file_edit` exact-first, fallbacks determinísticos e `apply_patch` multi-arquivo, mas não há vínculo explícito entre a versão lida e a versão editada. Se humano, hook ou outra run alterar o arquivo depois do `file_read`, o match pode acontecer numa base diferente daquela vista pelo modelo.

## 2. Scope

**In scope:**
- Snapshot hash estável por conteúdo em leituras de arquivo.
- Modo hashline opcional no `file_read`, com linhas endereçáveis e identificador curto de snapshot.
- Nova built-in `hashline_edit` com operações estruturadas por intervalo de linhas.
- Guarda `expected_hash`/`snapshot` com rejeição explícita de base stale antes de qualquer escrita.
- Operações mínimas: substituir intervalo, inserir antes/depois, remover intervalo e mover intervalo.
- Retorno com diff unificado, hash novo, estratégia e diagnósticos pós-edição existentes.
- Integração com jail de workspace, secret path guard, format hook, LSP diagnostics e aprovação por tier existentes.
- Testes NUnit cobrindo operações, overlaps, stale snapshot, ambiguidade e diff.

**Out of scope:**
- DSL textual completo do oh-my-pi (`PUT/CUT/REM/MV`, registradores nomeados).
- Edição AST/tree-sitter.
- Transação multi-arquivo com rollback completo.
- UI visual específica de hashlines.
- Mudança no formato atual de `file_edit` sem hash — compatibilidade preservada.

## 3. Technical Context

**Where the change happens:** `OpenWebUI.Infrastructure/ChatTools/Tools/FileBuiltinTools.cs`, novo tool/service de hashline, registro DI em `OpenWebUI.Api/Program.cs` e testes em `tests/OpenWebUI.Api.Tests`.

**Files to read before implementing:**
- `.specs/SPEC-20261205-hashline-editing.md`
- `docs/specs/SPEC-20261204-resilient-edit-matching.md`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/FileBuiltinTools.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ResilientEditMatcher.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ApplyPatchBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/PostEditLspDiagnostics.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/WorkspaceFiles.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/UnifiedDiff.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/SecretPathGuard.cs`
- `tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs`
- `tests/OpenWebUI.Api.Tests/ResilientEditMatchingTests.cs`

**Files to create or modify:**
```text
src/OpenWebUI.Infrastructure/ChatTools/HashlineSnapshot.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/HashlineEditBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/FileBuiltinTools.cs
src/OpenWebUI.Api/Program.cs
tests/OpenWebUI.Api.Tests/HashlineEditingTests.cs
```

## 4. Requirements

### RF-001: Snapshot hash estável
- **Description:** leitura de arquivo gera identificador curto e estável do conteúdo completo.
- **Input → Output:** conteúdo UTF-8 normalizado (`\r\n`→`\n`) produz hash SHA-256 truncado em pelo menos 8 caracteres hex.
- **Rules:** o hash cobre o arquivo inteiro, inclusive linhas fora da página; conteúdo igual gera hash igual; qualquer alteração gera hash diferente; binary/read failure não inventa hash.

### RF-002: Modo hashline no `file_read`
- **Description:** `file_read` aceita `hashline:true` e retorna linhas endereçáveis junto com snapshot.
- **Input → Output:** resposta textual inclui cabeçalho `[path#HASH]` ou equivalente explícito e linhas numeradas; payload estruturado inclui `{path,snapshot,totalLines,offset,limit}`.
- **Rules:** default permanece o formato atual; batch `paths[]` aceita o modo por item ou global; truncamento/paginação não altera o snapshot do arquivo completo.

### RF-003: Nova tool `hashline_edit`
- **Description:** aplica edições por linhas contra uma base explicitamente identificada.
- **Input:** `{path,snapshot,operations:[{op,start,end?,before?,after?,text?}]}`. Formas válidas: `replace(start,end,text)`, `insert(before|after,text)`, `delete(start,end)`, `move(start,end,before|after)`.
- **Output:** texto curto + payload `{path,snapshot,newSnapshot,operations,added,removed,diff,lspDiagnostics?}`.
- **Rules:** linhas são 1-based; intervalos são inclusivos; exatamente uma âncora `before` ou `after` por insert/move; campos inválidos falham antes de qualquer escrita.

### RF-004: Rejeição de base stale
- **Description:** nenhuma escrita ocorre quando o snapshot não corresponde ao arquivo atual.
- **Rules:** mismatch retorna erro `snapshot_stale` com hash atual e instrução curta para reler; não tenta fallback fuzzy nem aplica parcialmente.
- **Rules:** `file_edit` também aceita `expected_hash` opcional e aplica a mesma rejeição quando presente; ausência preserva comportamento existente.

### RF-005: Aplicação determinística das operações
- **Description:** operações são validadas como um plano antes da escrita.
- **Rules:** validar existência, jail, secret path, arquivo não binário, ranges dentro do arquivo, overlap proibido para operações mutando o mesmo intervalo; plano inválido não escreve nada.
- **Rules:** aplicar em ordem determinística que preserve os números da base original (preferencialmente de baixo para cima); mover não pode ter origem e destino overlapping inválido; resultado final deve ser reproduzível.

### RF-006: Integração e segurança
- **Description:** hashline edit segue os guardrails das tools de escrita existentes.
- **Rules:** tier `Write`; passa por approval/policies como `file_edit`; respeita workspace/external access, `ref://` read-only, `SecretPathGuard`, size caps, format hook como warning e diagnósticos LSP pós-escrita.
- **Rules:** saída/diff truncados de forma honesta; nenhum segredo é exposto além do comportamento já permitido para leitura/edição de arquivos do workspace.

### RF-007: Compatibilidade e adoção incremental
- **Description:** o modelo pode continuar usando `file_edit`/`apply_patch` sem hashline.
- **Rules:** nenhuma chamada existente quebra; descrições das tools orientam o agente a preferir hashline quando leu com snapshot; testes existentes de edição continuam verdes.

## 5. API Contract

Não expõe endpoints HTTP novos. A interface é composta pelas built-in tools `file_read`, `file_edit` e `hashline_edit` consumidas pelo agente.

## 6. Acceptance Criteria

- [ ] **Given** um arquivo textual **when** `file_read` roda com `hashline:true` **then** retorna snapshot estável e linhas numeradas sem mudar o formato default quando o flag está ausente.
- [ ] **Given** duas leituras do mesmo conteúdo **when** `hashline:true` é usado **then** o snapshot é idêntico; depois de alterar o arquivo, o snapshot muda.
- [ ] **Given** snapshot correto **when** `hashline_edit` substitui um intervalo **then** apenas aquele intervalo muda e o diff unificado é retornado.
- [ ] **Given** snapshot correto **when** insert/delete/move são aplicados **then** a numeração da base original é respeitada e o conteúdo final corresponde ao plano esperado.
- [ ] **Given** arquivo alterado depois da leitura **when** `hashline_edit` usa o snapshot antigo **then** retorna `snapshot_stale`, informa o hash atual e não escreve nada.
- [ ] **Given** `file_edit` com `expected_hash` stale **when** chamado **then** falha antes de procurar `old_string`.
- [ ] **Given** ranges fora do arquivo, overlap ou operação malformada **when** `hashline_edit` é chamado **then** retorna erro de validação sem escrita parcial.
- [ ] **Given** path fora do jail ou secret path **when** `hashline_edit` é chamado **then** é recusado pelos guards existentes.
- [ ] **Given** LSP disponível **when** edição é aplicada **then** diagnósticos pós-edição aparecem no resultado como em `file_edit`.
- [ ] **Given** suite de edição existente **when** regressão roda **then** `file_edit` e `apply_patch` permanecem compatíveis.

## 7. Task Plan

- [ ] **T1 — Red tests:** escrever testes de snapshot/hashline e operações básicas antes da implementação.
- [ ] **T2 — Snapshot utility:** implementar hash estável e integração opcional no `file_read`.
- [ ] **T3 — Planner:** implementar parsing/validação/aplicação determinística das operações.
- [ ] **T4 — Tool:** implementar `hashline_edit`, `expected_hash` em `file_edit`, DI e documentação da tool.
- [ ] **T5 — Integration:** format hook, LSP diagnostics, guards e payload estruturado.
- [ ] **T6 — Validation:** testes focados, build Release e regressão ampla.
- [ ] **T7 — PR:** abrir PR dedicado, revisar, corrigir e mergear.

**Validation:** unit/integration tests; quality gate sem reduzir cobertura.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; PR dedicado por SPEC.
- Não alterar workflows do GitHub nem commitar secrets.
- Não contornar approvals, workspace jail, secret guards ou sandbox.
- Não implementar DSL completo/tree-sitter fora do escopo.
- Documentação/comentários de teste em pt-BR; código e commits em inglês.
- Sem expandir escopo; mudanças relevantes exigem atualizar a SPEC primeiro.

## 9. Definition of Done

- [ ] Requisitos implementados.
- [ ] Critérios cobertos por testes.
- [ ] Edge cases tratados.
- [ ] Build/testes locais verdes.
- [ ] Guardrails respeitados.
- [ ] Sem PII/tokens em logs.

## Open Questions / Pending Ambiguity

- Nenhuma. Direção e prioridade aprovadas pelo usuário na comparação de coding agents em 2026-12-05.

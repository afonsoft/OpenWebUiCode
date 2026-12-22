# SPEC-20261222-docs-staleness-checker-coverage

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `docs-staleness-checker-coverage` |
| Type | `Infra` |
| Stack | `Python 3, Markdown tooling` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/devin-20261222-docs-staleness-checker` |
| Ticket | N/A |
| Status | `In implementation` |

## 1. User Story

**As a** mantenedor do OpenWebUiCode
**I want** que o checker de documentação detecte automaticamente referências vivas a SPECs já entregues como se fossem pendentes/roadmap
**So that** `features.md`, documentação operacional e futuras páginas bilíngues não voltem a divergir silenciosamente do estado real do produto.

**Problem context:**
`tools/check-docs-parity.py` já valida pares bilíngues obrigatórios, links internos, inventário de endpoints e alguns marcadores obsoletos hardcoded. A auditoria de 2026-12-21 encontrou drift factual real: `features.md` listava Customize hub, trigger `!`, Session Insights v2 e DeepWiki como pendentes embora as SPECs estivessem entregues/arquivadas. O checker atual não inventaria status de SPECs nem entende seções semânticas como “Parcial / pendente”, e `tools/check-spec-status.py` cobre apenas localização/status de SPECs, não referências documentais a essas SPECs.

## 2. Scope

**In scope:**
- Evoluir `tools/check-docs-parity.py` ou adicionar ferramenta complementar local para detectar documentação viva que referencia SPECs terminais como pendentes/em roadmap/em SPEC aprovada.
- Criar inventário machine-readable das SPECs ativas/arquivadas e seus status.
- Definir allowlist de zonas históricas/arquivos excluídos para evitar falsos positivos.
- Adicionar testes/fixtures para o checker, incluindo casos positivos e negativos.
- Documentar uso em pt-BR e en-US.
- Manter execução local/manual nesta fatia.

**Out of scope:**
- Modificar `.github/workflows/` ou adicionar gate de CI nesta fatia.
- Reescrever automaticamente documentação ou inferir roadmap de produto por LLM.
- Escanear todo histórico git ou alterar SPECs arquivadas.
- Detectar qualquer afirmação factual possível; foco em SPECs/status e marcadores objetivamente verificáveis.
- Implementar os gaps arquiteturais `docs/sdd/specs/spec-01…05`.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):
- `tools/`: checker documental e utilitários de parsing.
- `docs/pt/` + `docs/en/`: documentação viva avaliada.
- `.specs/` + `docs/specs/`: fonte machine-readable de status/terminalidade.
- `docs/sdd/specs/`: blueprints arquiteturais fora do lifecycle oficial; devem ser classificados explicitamente para não poluir o inventário.

**Files to read before implementing:**
- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `tools/check-docs-parity.py`
- `tools/check-spec-status.py`
- `.specs/README.md`
- `docs/pt/features.md`
- `docs/en/features.md`
- `docs/pt/ADE-HARNESS.md`
- `docs/en/ADE-HARNESS.md`
- exemplos representativos em `docs/specs/SPEC-*.md`

**Files to create or modify:**
```text
tools/check-docs-parity.py
tools/check-spec-status.py (somente se houver utilitário compartilhado; preferível extrair parser)
tools/spec_status_inventory.py (novo, se necessário)
tools/test_check_docs_parity.py ou tests/tools/test_check_docs_parity.py (novo)
tools/fixtures/docs-parity/... (novo)
docs/pt/ADE-HARNESS.md
docs/en/ADE-HARNESS.md
docs/pt/CI-CD.md (apenas documentação operacional, sem workflow)
docs/en/CI-CD.md
```

## 4. Requirements

### RF-001: Inventário canonical de SPECs
- **Description:** O checker deve construir um inventário de SPECs a partir de `.specs/SPEC-*.md` e `docs/specs/SPEC-*.md`.
- **Rules:** extrair nome, caminho, status e terminalidade usando a mesma classificação terminal de `check-spec-status.py`; nomes duplicados em ambos os locais são falha; arquivos sem status são falha no inventário ou delegados ao checker específico conforme separação de responsabilidades.
- **Input → Output:** filesystem → mapa `spec-id -> {location,status,terminal}`.

### RF-002: Detecção de referência pendente a SPEC terminal
- **Description:** Documentação viva não pode mencionar uma SPEC terminal como pendente, roadmap, aprovada para implementação futura ou “em SPEC aprovada” quando o contexto indica trabalho ainda não entregue.
- **Rules:** detectar pelo menos seções/linhas com `pendente`, `pending`, `roadmap`, `planned`, `planejado`, `em SPEC aprovada`, `approved SPEC` próximas a um identificador `SPEC-...`; não falhar quando o texto diz explicitamente que foi entregue/implementado/arquivado.
- **Input → Output:** docs vivos + inventário → lista de drift com arquivo/linha/regra.

### RF-003: Escopo de scan e allowlist
- **Description:** O scan deve cobrir documentos vivos bilíngues e opt-in adicional, sem acusar relatórios históricos ou SPECs arquivadas.
- **Rules:** pares obrigatórios sempre scanneados; `docs/specs/`, relatórios datados e blueprints arquiteturais não são tratados como living product docs por default; allowlist versionada exige justificativa curta no próprio config/código.
- **Input → Output:** classificação de caminho → scanned/excluded justificado.

### RF-004: Integração com `docs/sdd/specs`
- **Description:** Blueprints `docs/sdd/specs/spec-*.md` devem ser classificados sem confundi-los com SPECs executáveis `.specs/SPEC-*.md`.
- **Rules:** o checker deve pelo menos detectar referências que apresentem esses blueprints como aprovados/executáveis enquanto estiverem `Draft`; não deve exigir que sigam naming `.specs` se a decisão for mantê-los como blueprints.
- **Input → Output:** referência a blueprint Draft chamada de aprovada/implementação → drift.

### RF-005: Saída acionável e modos
- **Description:** O checker deve imprimir erros acionáveis e um resumo compatível com uso local.
- **Rules:** modo default strict para regras high-confidence; modo `--warn-only` opcional para regras heurísticas; exit `1` somente para strict failures; mensagens incluem arquivo, linha, SPEC e status terminal.
- **Input → Output:** drift → output legível + exit code correto.

### RF-006: Testes da própria ferramenta
- **Description:** Regras novas devem ter fixtures positivas e negativas.
- **Rules:** incluir caso real simplificado inspirado em `features.md` com SPEC terminal listada como pendente; incluir false-positive guard para texto histórico que diz “foi entregue”; testes devem rodar sem depender de rede nem do estado mutável de `.specs` real quando usarem fixtures.
- **Input → Output:** fixture inválida → falha esperada; fixture válida → passa.

**Business rules / invariants:**
- O checker nunca edita documentação.
- Regras heurísticas de baixa confiança não podem bloquear no modo strict sem evidência objetiva.
- A fonte de terminalidade é o status/location das SPECs, não texto livre em docs.
- Não alterar workflows/CI nesta fatia.

## 5. API Contract (if applicable)

Não aplicável; ferramenta CLI local. Contrato operacional:

```bash
python3 tools/check-docs-parity.py
python3 tools/check-docs-parity.py --warn-only
```

Exit codes: `0` sem strict drift; `1` com strict drift; `2` uso/configuração inválida se argumentos forem introduzidos.

## 6. Acceptance Criteria

- [ ] **Given** uma SPEC terminal arquivada **when** `features.md` a lista em seção “pendente/roadmap” **then** o checker falha com arquivo/linha e status terminal.
- [ ] **Given** o mesmo identificador de SPEC **when** o texto diz “entregue/implementado” em seção implemented **then** o checker não falha.
- [ ] **Given** relatório histórico datado **when** menciona SPECs antigas como planejadas **then** não há falha por escopo/allowlist.
- [ ] **Given** blueprint `docs/sdd/specs` em Draft **when** docs vivos o chamam de SPEC aprovada/executável **then** o checker falha ou alerta conforme severidade configurada.
- [ ] **Given** fixture negativa válida **when** testes da ferramenta rodam **then** nenhum falso positivo é reportado.
- [ ] **Given** o repositório atual **when** o checker executa **then** retorna verde após correções documentais existentes.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| SPEC sem status | `.specs/SPEC-x.md` sem header | erro delegado/inventário fail-safe |
| Mesmo nome em active+archive | duplicado | strict failure |
| Menção histórica | “antes pendente, hoje entregue” | não falha |
| Comentário em inglês/pt | pending/pendente/roadmap | ambos detectados |
| Link para spec arquivada | markdown link sem contexto pendente | não falha |
| `docs/sdd` draft | referência como blueprint draft | permitido |

## 7. Task Plan (agent execution)

- [ ] **T1 — Discovery:** comparar parsing atual de `check-docs-parity.py` e `check-spec-status.py`; decidir extração compartilhada mínima.
- [ ] **T2 — Inventory:** implementar parser/inventário canonical com testes.
- [ ] **T3 — Rules:** implementar detecção strict high-confidence e allowlist.
- [ ] **T4 — SDD blueprints:** classificar Draft blueprints sem misturar lifecycle.
- [ ] **T5 — Fixtures/tests:** criar testes positivos/negativos isolados.
- [ ] **T6 — Docs bilíngues:** documentar uso, escopo e limitações.
- [ ] **T7 — Validation:** rodar checker atual, testes Python, `check-spec-status.py`, `git diff --check` e PR.

**7.1 Validation strategy by type/stack**

- Python tooling: testes unitários/fixtures, sem exigir coverage de aplicação .NET.
- Docs: markdown/link/parity checker.
- Não aplicável: build .NET completo, salvo impacto incidental inexistente.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não implementar auto-rewrite de docs.
- Não introduzir dependência Python externa sem justificativa; preferir stdlib.
- Não tratar blueprints arquiteturais como aprovados implicitamente.
- Commits em inglês; documentação operacional em pt-BR/en-US.

## 9. Definition of Done

- [ ] Inventário de SPECs implementado e testado.
- [ ] Regras strict e allowlist implementadas.
- [ ] Fixtures positivas/negativas passam.
- [ ] Checker verde no repositório atual.
- [ ] Documentação pt-BR/en-US atualizada.
- [ ] Nenhuma alteração em workflows/CI.

**Next action after DoD is complete:** set `Status = Done` in section 0 and open the PR.

## Open Questions / Pending Ambiguity

- A regra para blueprints `docs/sdd/specs` deve ser strict ou warn-only inicialmente? Recomendação: strict quando a doc os chamar explicitamente de aprovados/executáveis; warn-only para menções ambíguas.
- O inventário deve ser compartilhado com `check-spec-status.py` em módulo comum ou duplicado minimamente? Recomendação: módulo comum pequeno se não aumentar complexidade; caso contrário duplicar parsing simples com testes.

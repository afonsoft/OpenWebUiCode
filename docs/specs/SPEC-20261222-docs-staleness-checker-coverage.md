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
| Status | `Done` |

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

- [x] **Given** uma SPEC terminal arquivada **when** `features.md` a lista em seção “pendente/roadmap” **then** o checker falha com arquivo/linha e status terminal.
- [x] **Given** o mesmo identificador de SPEC **when** o texto diz “entregue/implementado” em seção implemented **then** o checker não falha.
- [x] **Given** relatório histórico datado **when** menciona SPECs antigas como planejadas **then** não há falha por escopo/allowlist.
- [x] **Given** blueprint `docs/sdd/specs` em Draft **when** docs vivos o chamam de SPEC aprovada/executável **then** o checker falha ou alerta conforme severidade configurada.
- [x] **Given** fixture negativa válida **when** testes da ferramenta rodam **then** nenhum falso positivo é reportado.
- [x] **Given** o repositório atual **when** o checker executa **then** retorna verde após correções documentais existentes.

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

- [x] **T1 — Discovery:** comparar parsing atual de `check-docs-parity.py` e `check-spec-status.py`; decidir extração compartilhada mínima.
- [x] **T2 — Inventory:** implementar parser/inventário canonical com testes.
- [x] **T3 — Rules:** implementar detecção strict high-confidence e allowlist.
- [x] **T4 — SDD blueprints:** classificar Draft blueprints sem misturar lifecycle.
- [x] **T5 — Fixtures/tests:** criar testes positivos/negativos isolados.
- [x] **T6 — Docs bilíngues:** documentar uso, escopo e limitações.
- [x] **T7 — Validation:** rodar checker atual, testes Python, `check-spec-status.py`, `git diff --check` e PR.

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

- [x] Inventário de SPECs implementado e testado.
- [x] Regras strict e allowlist implementadas.
- [x] Fixtures positivas/negativas passam.
- [x] Checker verde no repositório atual.
- [x] Documentação pt-BR/en-US atualizada.
- [x] Nenhuma alteração em workflows/CI.

**Next action after DoD is complete:** set `Status = Done` in section 0 and open the PR.

## Delivered

- Implementação entregue na `main` pelo PR #1010 (commit squash `91123f07`): `tools/check-docs-parity.py` agora constrói inventário canonical de `.specs/SPEC-*.md` e `docs/specs/SPEC-*.md`, compartilha parsing/terminalidade com `tools/check-spec-status.py` via `tools/spec_status_inventory.py` e falha em referências high-confidence a SPECs terminais ainda apresentadas como pendentes/roadmap/planejadas em documentos vivos bilíngues.
- O scan cobre os pares bilíngues obrigatórios já governados pelo checker documental. `docs/specs/`, `docs/sdd/specs/`, `docs/qa/` e `docs/perf/` ficam explicitamente fora do escopo de living product docs com justificativas versionadas em `STALENESS_EXCLUDED_ZONES`; nomes duplicados entre active/archive são strict failures. Headers `Status` ausentes continuam delegados ao `check-spec-status.py`.
- Blueprints `docs/sdd/specs/spec-*.md` são classificados separadamente das SPECs executáveis: referências que apresentem blueprint `Draft` como aprovado/executável são strict failures; wording ambíguo de implementação vira warning heurístico somente visível com `--warn-only`. O modo `--warn-only` não rebaixa achados strict, preservando exit `1` para drift high-confidence.
- Mensagens de drift incluem arquivo, linha, identificador e status terminal/Draft. Uso inválido da CLI retorna exit `2`; não há dependência Python externa nem alteração de workflow/CI.
- `tests/tools/test_check_docs_parity.py` adiciona 16 fixtures isoladas cobrindo inventário, parsing dos três formatos de status, duplicidade active/archive, SPEC terminal em seção pendente, texto entregue/implementado, link neutro, menção histórica “antes pendente, hoje entregue”, blueprint Draft aprovado/executável, aliases `SPEC-SDD-01`/`spec-01`, warning ambíguo, blueprint explicitamente Draft, zona histórica excluída e composição da CLI.
- Documentação operacional bilíngue atualizada em `docs/pt/ADE-HARNESS.md`, `docs/en/ADE-HARNESS.md`, `docs/pt/CI-CD.md` e `docs/en/CI-CD.md` com escopo, modo `--warn-only` e comando de testes.
- Validação local antes do merge: 16/16 testes Python, `check-docs-parity` default e `--warn-only` verdes com 22 pares bilíngues/5 pares Mermaid/236 links/73 grupos de endpoints, `check-spec-status` verde, sintaxe Python válida, exit 2 para argumento inválido e `git diff --check` limpo. Uma referência temporária injetada em `docs/pt/features.md` a uma SPEC terminal em roadmap falhou com arquivo/linha/status inclusive em `--warn-only` e foi restaurada.
- Validação final do PR #1010: CI 23 verdes, 0 falhas, 2 skips; Qodana/Qodana Community sem novos problemas; Devin Review sem achados.
- Permanecem fora desta entrega, por escopo: gate obrigatório em CI, scan de documentos fora dos pares bilíngues obrigatórios sem opt-in futuro, reescrita automática de docs, inferência semântica por LLM e implementação dos blueprints arquiteturais `docs/sdd/specs/spec-01…05`.

## Open Questions / Pending Ambiguity

- ~~A regra para blueprints `docs/sdd/specs` deve ser strict ou warn-only inicialmente?~~ Resolvido: strict quando a documentação os chama explicitamente de aprovados/executáveis; warning heurístico apenas para wording ambíguo e somente visível com `--warn-only`.
- ~~O inventário deve ser compartilhado com `check-spec-status.py` em módulo comum ou duplicado minimamente?~~ Resolvido: módulo comum pequeno `tools/spec_status_inventory.py`, com testes de parsing/inventário e sem duplicar a classificação terminal.

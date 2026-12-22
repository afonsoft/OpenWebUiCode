# SPEC-20261222-architecture-docs-bilingual

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `architecture-docs-bilingual` |
| Type | `Docs` |
| Stack | `Markdown, Mermaid, archify-generated HTML/JSON` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/devin-20261222-architecture-docs-bilingual` |
| Ticket | N/A |
| Status | `In implementation` |

## 1. User Story

**As a** usuário/operador ou agente trabalhando no OpenWebUiCode
**I want** que a documentação de arquitetura esteja disponível em pt-BR e en-US com estrutura previsível e links preservados
**So that** decisões arquiteturais, diagramas e ADRs sejam consumíveis pelos dois públicos sem depender de um diretório majoritariamente pt-BR fora da estrutura bilíngue operacional.

**Problem context:**
A documentação operacional viva já foi migrada para pares `docs/pt/` e `docs/en/`, com checker de paridade. Entretanto `docs/architecture/` permanece majoritariamente pt-BR e fora dessa estrutura. O próprio `docs/pt/SYSTEM-OVERVIEW.md` aponta `docs/architecture/architecture.md` como “atualmente pt-BR; candidato prioritário a tradução futura”. O diretório contém `README.md`, `architecture.md`, seis ADRs, cinco fontes `.mmd` e um diagrama interativo archify (`runtime-architecture.json/html`).

## 2. Scope

**In scope:**
- Definir e implementar estrutura bilíngue canônica para arquitetura.
- Traduzir `README.md`, `architecture.md` e ADRs `AD-0001` a `AD-0006` para en-US.
- Preservar pt-BR como conteúdo canônico existente, movendo ou espelhando conforme a estrutura decidida.
- Tratar fontes Mermaid `.mmd` e diagrama archify com estratégia explícita de paridade.
- Atualizar links internos e crosslinks de idioma.
- Estender a lista de pares/cobertura do checker documental quando aplicável.
- Documentar o processo de atualização futura em pt-BR/en-US.

**Out of scope:**
- Mudar decisões arquiteturais ou reescrever ADRs conceitualmente.
- Atualizar o sistema/produto para refletir blueprint `docs/sdd/specs/spec-01…05`.
- Traduzir relatórios históricos point-in-time.
- Modificar `.github/workflows/`.
- Redesenhar o diagrama interativo ou trocar a ferramenta archify.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):
- `docs/architecture/`: conteúdo atual.
- `docs/pt/architecture/` e `docs/en/architecture/`: estrutura canônica proposta.
- Redirect stubs em caminhos legados podem ser necessários para compatibilidade.
- `tools/check-docs-parity.py`: incorporação dos novos pares obrigatórios e links.
- Referências em `docs/pt/SYSTEM-OVERVIEW.md` e `docs/en/SYSTEM-OVERVIEW.md`.

**Files to read before implementing:**
- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `docs/architecture/README.md`
- `docs/architecture/architecture.md`
- `docs/architecture/AD-0001-clean-architecture.md`
- `docs/architecture/AD-0002-sqlite-ef-migrations.md`
- `docs/architecture/AD-0003-server-held-secrets.md`
- `docs/architecture/AD-0004-realtime-signalr.md`
- `docs/architecture/AD-0005-client-side-media-exec.md`
- `docs/architecture/AD-0006-run-failure-visibility.md`
- `docs/architecture/*.mmd`
- `docs/architecture/runtime-architecture.json`
- `docs/pt/SYSTEM-OVERVIEW.md`
- `docs/en/SYSTEM-OVERVIEW.md`
- `tools/check-docs-parity.py`

**Files to create or modify:**
```text
docs/pt/architecture/README.md
docs/pt/architecture/architecture.md
docs/pt/architecture/AD-0001-clean-architecture.md
docs/pt/architecture/AD-0002-sqlite-ef-migrations.md
docs/pt/architecture/AD-0003-server-held-secrets.md
docs/pt/architecture/AD-0004-realtime-signalr.md
docs/pt/architecture/AD-0005-client-side-media-exec.md
docs/pt/architecture/AD-0006-run-failure-visibility.md
docs/en/architecture/README.md
docs/en/architecture/architecture.md
docs/en/architecture/AD-0001-clean-architecture.md
docs/en/architecture/AD-0002-sqlite-ef-migrations.md
docs/en/architecture/AD-0003-server-held-secrets.md
docs/en/architecture/AD-0004-realtime-signalr.md
docs/en/architecture/AD-0005-client-side-media-exec.md
docs/en/architecture/AD-0006-run-failure-visibility.md
docs/pt/architecture/*.mmd ou docs/pt/architecture/diagrams/*.mmd
docs/en/architecture/*.mmd ou docs/en/architecture/diagrams/*.mmd
docs/pt/architecture/runtime-architecture.json/html (se a estratégia exigir par gerado)
docs/en/architecture/runtime-architecture.json/html (se a estratégia exigir par gerado)
docs/architecture/*.md (redirect stubs de compatibilidade, se arquivos forem movidos)
docs/pt/SYSTEM-OVERVIEW.md
docs/en/SYSTEM-OVERVIEW.md
tools/check-docs-parity.py
```

## 4. Requirements

### RF-001: Estrutura canônica bilíngue
- **Description:** Arquitetura deve passar a ter pares canônicos em `docs/pt/architecture/` e `docs/en/architecture/`.
- **Rules:** o conteúdo pt-BR existente preserva autoria/ significado; en-US é tradução fiel, não redecisão; cada documento vivo tem crosslink recíproco no topo.
- **Input → Output:** arquivo arquitetural → par pt/en navegável.

### RF-002: Compatibilidade de links legados
- **Description:** Links existentes para `docs/architecture/*.md` não podem quebrar.
- **Rules:** se arquivos forem movidos, deixar redirects/stubs pequenos nos caminhos legados apontando para os pares; se forem mantidos, devem virar índice/redirect consistente e não fonte duplicada de verdade.
- **Input → Output:** link legado → destino válido sem conteúdo divergente duplicado.

### RF-003: Tradução de ADRs e visão geral
- **Description:** `README`, `architecture.md` e ADRs 0001–0006 devem existir em pt-BR e en-US.
- **Rules:** tradução preserva status, contexto, decisão, consequências e referências; termos técnicos podem permanecer em inglês quando forem nomes próprios; heading counts devem permanecer compatíveis quando exigido pelo checker.
- **Input → Output:** documentos arquiteturais bilíngues completos.

### RF-004: Estratégia para diagramas `.mmd`
- **Description:** As fontes Mermaid devem ter paridade de conteúdo/idioma definida.
- **Rules:** implementar uma das opções de forma consistente: (a) duplicar `.mmd` por idioma traduzindo labels, ou (b) tornar labels language-neutral e documentar isso; links no README correspondente apontam para a versão correta.
- **Input → Output:** cada diagrama referenciado possui estratégia bilíngue verificável.

### RF-005: Estratégia para archify runtime
- **Description:** `runtime-architecture.json/html` deve ter paridade ou exceção documentada.
- **Rules:** se for documento vivo de usuário/operação, criar par en-US ou mecanismo de geração parametrizado por idioma; se for artefato auxiliar/visual, documentar claramente a exceção e garantir que o conteúdo substantivo exista em Markdown bilíngue.
- **Input → Output:** runtime archify classificado e coberto por decisão explícita.

### RF-006: Checker e links atualizados
- **Description:** `tools/check-docs-parity.py` deve reconhecer os pares arquiteturais vivos e validar links/crosslinks.
- **Rules:** pares arquiteturais entram na lista obrigatória ou em grupo equivalente; não criar regra frágil para HTML gerado; checker permanece local e verde.
- **Input → Output:** `python3 tools/check-docs-parity.py` passa incluindo arquitetura.

### RF-007: Documentação do processo
- **Description:** O processo de manter arquitetura bilíngue deve ser documentado.
- **Rules:** instruções curtas em `docs/pt/ADE-HARNESS.md`/`docs/en/ADE-HARNESS.md` ou READMEs apropriados; novas ADRs nascem em pt/en ou com tradução antes do merge.
- **Input → Output:** futuros agentes sabem onde colocar arquitetura e traduzir.

**Business rules / invariants:**
- Tradução não é redecisão arquitetural.
- Nenhum link interno pode quebrar.
- Redirects não podem duplicar conteúdo substantivo.
- Checker deve continuar verde antes do PR.

## 5. API Contract (if applicable)

Não aplicável; mudança documental/estrutural.

## 6. Acceptance Criteria

- [ ] **Given** um leitor pt-BR **when** abre `docs/pt/architecture/README.md` **then** encontra ADRs, diagramas e link para versão en-US.
- [ ] **Given** um leitor en-US **when** abre `docs/en/architecture/README.md` **then** encontra o mesmo inventário estrutural e link para pt-BR.
- [ ] **Given** link antigo `docs/architecture/architecture.md` **when** resolvido no repositório **then** não está quebrado e leva ao conteúdo canônico adequado.
- [ ] **Given** `architecture.md` en-US **when** comparado ao pt-BR **then** cobre as mesmas seções/decisões sem alteração conceitual.
- [ ] **Given** os `.mmd` **when** inspecionados **then** seguem uma estratégia consistente de idioma/paridade.
- [ ] **Given** o checker documental **when** executado **then** inclui os pares de arquitetura e retorna verde.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Link externo antigo para ADR | `docs/architecture/AD-0001...` | redirect válido |
| HTML archify enorme | generated artifact | não traduzir manualmente linha a linha; usar fonte JSON/geração ou exceção documentada |
| Diagrama com labels longos | tradução altera layout | aceitável se fonte Mermaid continua renderizável |
| Nova ADR futura | somente pt ou en | checker/processo orienta complemento antes do merge |
| Links relativos em redirects | profundidade diferente | links resolvíveis a partir do stub |

## 7. Task Plan (agent execution)

- [ ] **T1 — Inventory/decision:** confirmar inventário e escolher estratégia de redirect + `.mmd` + archify.
- [ ] **T2 — Move/canonical structure:** criar `docs/pt/architecture` preservando conteúdo e stubs legados.
- [ ] **T3 — Translation:** criar `docs/en/architecture` para README, architecture e ADRs.
- [ ] **T4 — Diagrams/runtime:** aplicar estratégia `.mmd` e archify.
- [ ] **T5 — Links/checker:** atualizar links, SYSTEM-OVERVIEW e `check-docs-parity.py`.
- [ ] **T6 — Validation:** rodar checker, link validation, `git diff --check` e revisar amostras renderizadas.
- [ ] **T7 — PR:** abrir PR documental.

**7.1 Validation strategy by type/stack**

- Docs: checker de paridade, validação de links, revisão manual de amostras e renderização Mermaid quando possível.
- Não aplicável: testes .NET/produção.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não alterar decisões de ADRs durante tradução.
- Não duplicar conteúdo substantivo em redirects.
- Documentação viva em pt-BR/en-US.
- Não usar HTML gerado como substituto de conteúdo textual essencial.

## 9. Definition of Done

- [ ] Estrutura canônica bilíngue criada.
- [ ] README/architecture/ADRs traduzidos.
- [ ] Estratégia `.mmd` e archify implementada/documentada.
- [ ] Links legados preservados.
- [ ] Checker documental verde incluindo arquitetura.
- [ ] Processo futuro documentado em pt/en.

**Next action after DoD is complete:** set `Status = Done` in section 0 and open the PR.

## Open Questions / Pending Ambiguity

- Duplicar `.mmd` por idioma ou manter labels language-neutral? Recomendação: duplicar apenas quando labels forem substantivos para entendimento; manter uma fonte comum se a tradução gerar drift excessivo.
- `runtime-architecture` deve ser regenerado por idioma ou tratado como artefato visual auxiliar? Recomendação: artefato auxiliar com fonte JSON versionada; conteúdo substantivo permanece em Markdown bilíngue, salvo se o HTML for efetivamente usado como documento principal.

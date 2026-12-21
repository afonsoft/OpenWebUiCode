# SPEC-20261221-docs-bilingual-truth

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `docs-bilingual-truth` |
| Type | `Docs` |
| Stack | `Documentation` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/20261221-docs-truth` |
| Ticket | `roadmap pós-AUTO-1 — revisão documental pt-BR/en-US` |
| Status | `Done` |

> Aprovação registrada na conversa: após receber o relatório bilíngue de gaps, o usuário respondeu `Aprovado, pode implementar`. A aprovação cobre a recomendação do relatório: corrigir a verdade operacional, alinhar a política bilíngue, criar paridade estrutural incrementalmente e adicionar prevenção contra drift.

## 1. User Story

**As a** usuário, mantenedor ou agente operando o OpenWebUiCode
**I want** documentação factualmente atualizada, navegável em pt-BR e en-US, com regras claras e proteção contra drift
**So that** eu consiga operar, integrar e evoluir o produto sem depender de conhecimento implícito nem contradizer capacidades já entregues.

**Problem context:**
A revisão documental encontrou drift factual em API/features/arquitetura, documentos operacionais sem par inglês, links cruzados inconsistentes e uma regra do harness que ainda manda documentar apenas em pt-BR. O produto evoluiu rapidamente com vault criptografado, PR review automatizado e gateways Slack/Teams/Telegram, mas partes centrais da documentação ainda refletem estados anteriores.

## 2. Scope

**In scope:**
- Corrigir fatos operacionais obsoletos em documentos centrais sem reescrever a arquitetura.
- Atualizar `CLAUDE.md` e `.claude/rules/global-rules.md` para exigir documentação de usuário/operação em pt-BR e en-US.
- Atualizar READMEs com entregas recentes relevantes.
- Completar/indexar superfícies de API omitidas, priorizando grupos ativos voltados a usuário/integração.
- Corrigir inconsistências de banco (`openwebui.db` atual vs `webui.db` legado), terminal/execução e STT/TTS.
- Adicionar links recíprocos de idioma nos pares existentes.
- Criar pares bilíngues para documentação operacional de alta consulta, de forma incremental.
- Criar um checker local de paridade/atualidade documental.
- Arquivar esta SPEC em `docs/specs/` após entrega.

**Out of scope:**
- Tradução completa de relatórios históricos/REA/análises exploratórias.
- Reescrita integral de todos os documentos ou redesign do portal de docs.
- Alteração de workflows CI/CD (`.github/workflows/`).
- Mudanças de código de produto, API, UI ou comportamento.
- Implementar server-only vault scope ou sandbox/outposts.
- Tradução literal de conteúdo obsoleto sem antes corrigir o conteúdo-fonte.

## 3. Technical Context

**Where the change happens:**
Somente documentação, regras de harness e ferramentas locais de validação em `tools/`. A implementação deve preservar links existentes sempre que possível e evitar movimentações destrutivas; quando mover arquivos, atualizar referências.

**Files to read before implementing:**
- `docs/README.md`
- `docs/features.md`
- `docs/api.md`
- `docs/MIGRACAO-DOTNET.md`
- `docs/architecture/architecture.md`
- `docs/architecture/AD-0005-client-side-media-exec.md`
- `README.md`
- `README.pt-BR.md`
- `CLAUDE.md`
- `.claude/rules/global-rules.md`
- `docs/en/*.md`
- `docs/pt/*.md`
- `src/OpenWebUI.Api/Endpoints/*Endpoints.cs`
- `tools/check-spec-status.py`

**Files to create or modify:**
```text
.specs/SPEC-20261221-docs-bilingual-truth.md
CLAUDE.md
.claude/rules/global-rules.md
README.md
README.pt-BR.md
docs/README.md
docs/features.md
docs/api.md
docs/MIGRACAO-DOTNET.md
docs/architecture/architecture.md
docs/architecture/AD-0005-client-side-media-exec.md
docs/en/*.md
docs/pt/*.md
tools/check-docs-parity.py
```

## 4. Requirements

### RF-001: Verdade operacional corrigida
- **Description:** Documentos centrais não podem afirmar como pendente/ausente algo já entregue.
- **Rules:** vault criptografado, PR review automatizado, gateways Slack/Teams/Telegram e superfícies de API ativas devem aparecer corretamente; números derivados do código devem ser atualizados ou reformulados sem contagens frágeis quando a precisão não agregar valor.
- **Input → Output:** documentos stale → documentos factualmente alinhados ao código atual.

### RF-002: Política bilíngue explícita
- **Description:** O harness deve orientar agentes a manter documentação de usuário/operação em pt-BR e en-US.
- **Rules:** não mudar idioma de código/commits; comentários e nomes de testes permanecem pt-BR; documentação operacional e de usuário em `docs/` deve ter par ou decisão explícita de exceção histórica.
- **Input → Output:** regra antiga pt-BR-only → regra bilíngue precisa.

### RF-003: API reference cobre superfícies ativas
- **Description:** `docs/api.md` deve documentar ou indexar grupos de endpoints omitidos.
- **Rules:** priorizar Gateway, RPC, Plan, Eval, Permission, Attention, Usage, Customize, RepoWiki, AdminPolicy, Artifact, FeatureFlag, McpOAuth, Reference, Sandbox, Theme, Insights, Instinct, Loop e GenContext; marcar grupos internos/inframarginais quando aplicável em vez de inventar contratos detalhados sem leitura.
- **Input → Output:** 21 grupos omitidos → cobertura explícita e honesta.

### RF-004: Estrutura bilíngue incremental
- **Description:** Documentos operacionais de alta consulta devem ter navegação/paridade bilíngue.
- **Rules:** adicionar links recíprocos nos pares existentes; criar traduções/versões inglesas dos documentos operacionais centrais ou movê-los para estrutura canônica com links atualizados; relatórios históricos podem ser classificados como exceções sem tradução completa.
- **Input → Output:** documentação raiz monolíngue → núcleo operacional bilíngue navegável.

### RF-005: Checker de drift documental
- **Description:** Criar `tools/check-docs-parity.py` para detectar regressões documentais.
- **Rules:** validar links internos Markdown simples, pares obrigatórios configurados no script, presença de links cruzados e cobertura de nomes `*Endpoints.cs` em docs de API; saída clara e exit code != 0 em falha; não modificar workflows.
- **Input → Output:** drift manual → verificação automatizada local.

## 5. API Contract

Nenhum endpoint novo ou alterado. A documentação de API deve refletir contratos existentes sem mudar comportamento.

## 6. Acceptance Criteria

- [x] **Given** `docs/features.md` **when** lido **then** vault, PR review e gateways entregues não aparecem como pendentes/ausentes.
- [x] **Given** `docs/api.md` **when** comparado ao inventário `*Endpoints.cs` **then** nenhum grupo ativo relevante fica sem menção/indexação explícita.
- [x] **Given** `docs/MIGRACAO-DOTNET.md` e `docs/architecture/architecture.md` **when** lidos **then** não repetem contagens/capacidades obsoletas de endpoints, terminal ou STT/TTS.
- [x] **Given** `CLAUDE.md` e `.claude/rules/global-rules.md` **when** lidos **then** a regra bilíngue de documentação está clara e não contradiz comentários/testes pt-BR.
- [x] **Given** pares existentes em `docs/en`/`docs/pt` **when** abertos **then** possuem link recíproco de idioma.
- [x] **Given** documentação operacional central **when** navegada **then** existe caminho pt-BR/en-US ou exceção histórica explícita.
- [x] **Given** `python3 tools/check-docs-parity.py` **when** executado **then** passa no estado final ou reporta apenas exceções explicitamente permitidas.
- [x] **Given** mudanças da SPEC **when** finalizadas **then** `python3 tools/check-spec-status.py` passa.

## 7. Task Plan

- [x] **T1 — SPEC:** registrar escopo aprovado e validar `check-spec-status`.
- [x] **T2 — Verdade operacional:** corrigir features/API/migração/arquitetura/AD-0005/READMEs/regras e links cruzados.
- [x] **T3 — PR verdade documental:** validar guards/documentos e abrir PR separado.
- [x] **T4 — Paridade estrutural:** criar pares bilíngues centrais e atualizar índices/links.
- [x] **T5 — PR paridade estrutural:** validar links e abrir PR separado.
- [x] **T6 — Checker:** implementar `tools/check-docs-parity.py` e documentar uso.
- [x] **T7 — PR checker:** validar checker e abrir PR separado.
- [x] **T8 — Bookkeeping:** após entregas, marcar DoD/Delivered e arquivar SPEC em PR separado.

**7.1 Validation strategy by type/stack**

- Documentation: revisão factual contra código, links internos e paridade de idiomas.
- Tools: executar `python3 tools/check-docs-parity.py` e `python3 tools/check-spec-status.py`.
- Client/build: não aplicável salvo alteração inadvertida em código/UI; não alterar workflows.

## 8. Organization Guardrails

- Nunca commitar em `main`; PR obrigatório.
- Não modificar `.github/workflows/`.
- Documentação de usuário/operação em pt-BR/en-US; comentários e nomes de testes continuam pt-BR; código/commits em inglês.
- Não commitar secrets/tokens/connection strings.
- Não usar suppressions/`NOSONAR`/`#pragma`/`ExcludeFromCodeCoverage` em código novo.
- Não traduzir documento obsoleto antes de corrigi-lo.
- Não inventar detalhes de endpoints; indexar honestamente quando contrato detalhado exigir leitura adicional.
- Não alterar comportamento do produto nesta SPEC.

## 9. Definition of Done

- [x] Todos os requisitos implementados ou exceção explícita registrada.
- [x] Fatos documentais centrais corrigidos.
- [x] Núcleo operacional bilíngue navegável.
- [x] Checker documental verde no estado final.
- [x] `python3 tools/check-spec-status.py` verde.
- [x] PRs pequenos/separados por fase, com CI/review verdes antes de merge.
- [x] SPEC atualizada como living document e arquivada com seção `Delivered`.

**Next action after DoD is complete:** archive this SPEC in `docs/specs/` with a `Delivered` section in a separate bookkeeping PR.

## Delivered

- Verdade operacional e política bilíngue entregues na `main` pelo PR #993: `features`, API, migração/paridade, arquitetura/AD-0005, READMEs, `CLAUDE.md` e regras globais passaram a refletir vault criptografado, PR review automatizado, messaging gateway e superfícies headless já implementados; links recíprocos foram adicionados aos pares bilíngues existentes.
- Paridade estrutural entregue na `main` pelo PR #994: o núcleo operacional passou a viver em `docs/pt/` e `docs/en/`, com redirects pequenos nos caminhos históricos, versões en-US dos documentos centrais e README/referências atualizados para os caminhos canônicos.
- Prevenção contra drift entregue na `main` pelo PR #995: `tools/check-docs-parity.py` valida 14 pares bilíngues obrigatórios, links cruzados, paridade estrutural de headings, links Markdown internos simples, inventário de 73 grupos `*Endpoints.cs` nas referências de API e marcadores de desatualização configurados.
- O primeiro uso estrito do checker encontrou dois gaps reais de inventário (`FileEndpoints` e `HookEndpoints`), corrigidos nos documentos de API pt-BR/en-US no próprio PR #995.
- Validação final local antes do bookkeeping: `python3 tools/check-docs-parity.py` retornou `OK: 14 bilingual pairs, 174 internal links, 73 endpoint groups documented, no configured stale markers`; `python3 tools/check-spec-status.py` retornou verde; sondas negativas do checker retornaram exit 1 para par ausente, link quebrado, endpoint omitido e marcador obsoleto.
- Exceções explicitamente preservadas: relatórios datados/históricos continuam classificados como registros pontuais sem tradução completa obrigatória; `docs/architecture/` permanece majoritariamente pt-BR e foi identificado como candidato prioritário a tradução futura; nenhum workflow em `.github/workflows/` foi alterado.

## Open Questions / Pending Ambiguity

- Nenhuma bloqueante. Decisões consolidadas:
  1. Relatórios históricos/REA não precisam de tradução completa imediata; devem ser classificados como históricos/exceção no índice.
  2. O primeiro incremento corrige verdade factual e política antes de traduzir em massa.
  3. O checker é ferramenta local nesta fatia; integração em CI exigiria revisão humana de workflow e fica fora.

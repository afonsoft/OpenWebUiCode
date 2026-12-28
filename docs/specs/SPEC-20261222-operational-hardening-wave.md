# SPEC-20261222-operational-hardening-wave

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `operational-hardening-wave` |
| Type | `Feature` |
| Stack | `.NET 10, Python tooling, Markdown/Docs` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/devin-20261222-operational-hardening-wave` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** mantenedor do OpenWebUiCode
**I want** uma onda coordenada de hardening operacional que ordene e integre os cinco gaps confirmados sem transformar blueprints arquiteturais amplos em implementação implícita
**So that** segurança de credenciais, triggers externos, PR review, documentação bilíngue e prevenção de drift avancem na ordem correta, sem contradições nem regressões de segurança.

**Problem context:**
Cinco Draft SPECs operacionais foram geradas a partir da auditoria de gaps:

1. `SPEC-20261222-secrets-vault-server-only-scope.md` — resolver credenciais server-side sem expô-las a processos do agente.
2. `SPEC-20261222-external-trigger-templates.md` — adapters first-class para Jira/Linear/PagerDuty.
3. `SPEC-20261222-pr-review-inline-comments.md` — inline review comments formais e validados.
4. `SPEC-20261222-architecture-docs-bilingual.md` — paridade pt/en da documentação de arquitetura.
5. `SPEC-20261222-docs-staleness-checker-coverage.md` — checker local para impedir drift documental/SPEC.

A análise conjunta mostra dependências e riscos que não aparecem quando cada SPEC é lida isoladamente:
- triggers externos dependem de uma decisão segura de armazenamento para signing secrets;
- `AutomationHook.Secret` já é uma credencial sensível e não deve ser perpetuado como plaintext operacional sem decisão explícita;
- inline comments aumentam a superfície de escrita no GitHub e precisam permanecer estritamente `COMMENT`;
- o checker de staleness é mais útil depois que a estrutura final de arquitetura bilíngue existir;
- nenhuma dessas SPECs autoriza implementar os blueprints amplos `docs/sdd/specs/spec-01…05`.

## 2. Scope

**In scope:**
- Definir ordem, dependências, gates e invariantes transversais para implementar os cinco Draft SPECs operacionais.
- Exigir reconciliação dos pontos de segurança/escopo antes de aprovação das SPECs filhas.
- Definir o resultado integrado esperado ao final da onda.
- Servir como SPEC/Epic de coordenação; cada implementação real ocorre em PRs próprios governados pelas SPECs filhas.

**Out of scope:**
- Implementar diretamente qualquer código, migration, checker, documentação ou integração nesta SPEC.
- Implementar os blueprints arquiteturais `docs/sdd/specs/spec-01…05`.
- Sandbox/outposts/remote execution.
- Criar GitHub Issues automaticamente.
- Modificar `.github/workflows/` ou adicionar gates de CI.
- Aprovar automaticamente as SPECs filhas.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):
Esta é uma SPEC de coordenação. O impacto técnico real ocorre nas SPECs filhas:

- segurança de credenciais: vault, gateway, automation hooks;
- automações inbound: Jira/Linear/PagerDuty;
- PR review: artifact, diff validation e GitHub review publication;
- documentação: arquitetura bilíngue e checker local;
- governança: `.specs/` como lifecycle executável e `docs/sdd/specs/` como blueprints não executáveis até fatiamento.

**Files to read before implementing:**
- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `.specs/SPEC-20261222-secrets-vault-server-only-scope.md`
- `.specs/SPEC-20261222-external-trigger-templates.md`
- `.specs/SPEC-20261222-pr-review-inline-comments.md`
- `.specs/SPEC-20261222-architecture-docs-bilingual.md`
- `.specs/SPEC-20261222-docs-staleness-checker-coverage.md`
- `/home/ubuntu/openwebuicode-specs-gap-analysis-20261221.md` (artefato externo de auditoria, se disponível)
- `docs/sdd/specs/spec-01-unified-tool-runtime.md` até `spec-05-phased-delivery-plan.md` somente para evitar duplicidade, não para execução

**Files to create or modify:**
```text
Nenhum arquivo de produto é modificado por esta SPEC de coordenação.
As SPECs filhas podem ser editadas antes de aprovação para reconciliar escopo/dependências.
```

## 4. Requirements

### RF-001: Inventário canônico da onda
- **Description:** A onda deve conter exatamente os cinco gaps operacionais listados na seção 1 como filhos iniciais.
- **Rules:** novos filhos exigem justificativa explícita do usuário ou uma nova auditoria; gaps arquiteturais amplos não entram implicitamente.
- **Input → Output:** lista de SPECs filhas → escopo controlado da onda.

### RF-002: Ordem e dependências obrigatórias
- **Description:** A implementação deve respeitar dependências de segurança e documentação.
- **Rules:**
  1. `secrets-vault-server-only-scope` é P0 e deve ser a primeira fatia de produto.
  2. `external-trigger-templates` pode ser especificado/desenhado em paralelo, mas não deve mergear persistindo novos signing secrets em plaintext nem contornar o modelo server-only.
  3. `pr-review-inline-comments` é independente das duas primeiras, mas não pode expandir evento GitHub além de `COMMENT`.
  4. `architecture-docs-bilingual` é independente e pode ser executada em paralelo.
  5. `docs-staleness-checker-coverage` deve mergear depois da estrutura arquitetural bilíngue ou implementar explicitamente suporte ao estado transicional.
- **Input → Output:** ordem de PRs → integração sem retrabalho estrutural.

### RF-003: Invariante de credenciais de automação
- **Description:** Nenhuma credencial nova de provider externo pode ser persistida em plaintext operacional.
- **Rules:** antes de aprovar `external-trigger-templates`, decidir e registrar se `AutomationHook.Secret` entra na migração do vault server-only ou se recebe uma fatia dedicada; a opção “continuar plaintext indefinidamente” é rejeitada.
- **Input → Output:** decisão registrada na SPEC filha → implementação coerente.

### RF-004: Invariantes de segurança transversais
- **Description:** Todas as implementações devem preservar o threat model de conteúdo externo não confiável.
- **Rules:** payloads de webhook, diffs, títulos, descrições, comentários e saída de modelo são untrusted; nenhum conteúdo externo pode elevar permissões, alterar escopo de repo/PR, executar shell ou publicar mutações fora do contrato aprovado; logs/auditoria não contêm secrets.
- **Input → Output:** implementação filha → threat model preservado.

### RF-005: Invariante bilíngue e documental
- **Description:** Toda mudança user-facing/operacional deve atualizar documentação pt-BR e en-US quando aplicável.
- **Rules:** docs novas nascem em pares; checker local deve permanecer verde; arquitetura bilíngue deve ser tratada antes de endurecer regras de staleness específicas.
- **Input → Output:** PRs da onda → documentação consistente nos dois idiomas.

### RF-006: Governança SPECs
- **Description:** As SPECs filhas devem permanecer `Draft` até aprovação explícita individual ou aprovação explícita da onda que as cubra nominalmente.
- **Rules:** esta SPEC não implementa código; nenhum código nasce apenas desta SPEC; `docs/sdd/specs/spec-01…05` continuam blueprints de referência e não SPECs executáveis.
- **Input → Output:** aprovação → implementação somente da(s) SPEC(s) explicitamente aprovadas.

### RF-007: Definition of Done integrado
- **Description:** A onda só está completa quando cada filha estiver entregue/arquivada e a integração final for verificada.
- **Rules:** ao final, `.specs/` não deve conter SPECs terminais; `check-spec-status.py` e `check-docs-parity.py` devem estar verdes; documentação `features.md` reflete o estado final; nenhum workflow foi alterado.
- **Input → Output:** fim da onda → bookkeeping consistente.

**Business rules / invariants:**
- Segurança de credenciais precede expansão de integrações externas.
- Nenhum blueprint amplo vira implementação por osmose.
- Cada PR deve ser pequeno, validado e mergeado somente se verde conforme a instrução operacional vigente.
- A onda não autoriza CI changes.

## 5. API Contract (if applicable)

Não aplicável a esta SPEC de coordenação. Contratos concretos pertencem às SPECs filhas.

## 6. Acceptance Criteria

- [x] **Given** as cinco SPECs filhas **when** a onda é planejada **then** cada uma tem ordem/dependência explícita e nenhuma é implementada sem aprovação.
- [x] **Given** `external-trigger-templates` **when** aprovada **then** seu tratamento de signing secrets é compatível com a decisão server-only/criptografia registrada.
- [x] **Given** `pr-review-inline-comments` **when** implementada **then** nenhuma chamada usa `APPROVE` ou `REQUEST_CHANGES`.
- [x] **Given** `architecture-docs-bilingual` e `docs-staleness-checker-coverage` **when** ambas terminam **then** o checker cobre a estrutura final sem regras transitórias ambíguas.
- [x] **Given** o fim da onda **when** guards locais rodam **then** `check-spec-status.py` e `check-docs-parity.py` estão verdes.
- [x] **Given** `docs/sdd/specs` **when** consultados durante a onda **then** são usados apenas como referência e não viram implementação implícita.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Usuário pede trigger antes do vault | ordem solicitada | permitir design/implementação somente se não introduzir plaintext nem conflito; caso contrário bloquear/confirmar |
| Checker pronto antes da arquitetura | ordem invertida | implementar modo transition-aware ou adiar merge |
| Nova gap descoberta | fora dos cinco itens | criar nova SPEC separada; não inflar esta onda |
| Blueprint SDD citado como fonte | `spec-01…05` | usar como contexto, não como requisito executável |
| Secret legado plaintext | `AutomationHook.Secret` | exigir decisão registrada antes de expandir providers |

## 7. Task Plan (agent execution)

- [x] **T1 — Reconcile drafts:** ajustar as SPECs filhas para refletir as invariantes desta onda, especialmente signing secrets.
- [x] **T2 — User approval:** apresentar a onda e as SPECs filhas para aprovação explícita antes de implementação.
- [x] **T3 — Security foundation:** executar `secrets-vault-server-only-scope` como primeira fatia de produto quando aprovada.
- [x] **T4 — Integrations/features:** executar `external-trigger-templates` e/ou `pr-review-inline-comments` conforme aprovação/dependências.
- [x] **T5 — Documentation structure:** executar `architecture-docs-bilingual`.
- [x] **T6 — Drift prevention:** executar `docs-staleness-checker-coverage` sobre a estrutura final.
- [x] **T7 — Bookkeeping:** arquivar SPECs entregues, validar guards e atualizar documentação de status.

**7.1 Validation strategy by type/stack**

- Coordenação: evidência é a trilha de SPECs/PRs e guards verdes.
- Produto .NET, tooling Python e docs seguem as estratégias das SPECs filhas.
- Não há implementação direta nesta SPEC.

## 8. Organization Guardrails

- Não modificar `.github/workflows/`.
- Não implementar sem aprovação explícita das SPECs filhas ou desta onda nominalmente.
- Não commitar secrets ou bancos SQLite.
- Não usar suppressions/NOSONAR/pragma para esconder achados.
- Não expandir para sandbox/outposts/remote execution.

## 9. Definition of Done

- [x] Todas as cinco SPECs filhas entregues ou explicitamente canceladas/replanejadas.
- [x] Nenhuma credencial nova persistida em plaintext operacional.
- [x] Documentação pt/en consistente com o estado entregue.
- [x] Checker de staleness integrado à estrutura final.
- [x] SPECs terminais arquivadas corretamente.
- [x] Guards locais verdes.

**Next action after DoD is complete:** set `Status = Done` in section 0 and archive this coordination SPEC.

## Delivered

- Onda concluída como Epic de coordenação: as cinco SPECs filhas foram implementadas na ordem aprovada e arquivadas em `docs/specs/` — vault server-only (#1001, bookkeeping #1002), triggers first-class Jira/Linear/PagerDuty (#1003/#1004, bookkeeping #1005), inline PR review comments (#1006, bookkeeping #1007), arquitetura bilíngue (#1008, bookkeeping #1009) e checker de staleness documental (#1010, arquivado neste PR).
- A dependência de segurança foi respeitada: o vault server-only mergeou antes dos triggers externos; hooks first-class gravam signing secrets novos somente por referência server-only/criptografada e rejeitam fallback plaintext legado para esses providers. Nenhum blueprint `docs/sdd/specs/spec-01…05` virou implementação implícita.
- A expansão de PR review permaneceu estritamente read-only/auditoria mais Pull Request Review formal `COMMENT`; `APPROVE`, `REQUEST_CHANGES`, autofix, push, merge e mutations de branch ficaram fora do fluxo entregue.
- A estrutura final de arquitetura bilíngue foi concluída antes do checker de staleness; o checker agora cobre os 22 pares bilíngues obrigatórios, o inventário canonical de SPECs e a classificação separada dos blueprints SDD Draft.
- `docs/pt/features.md` e `docs/en/features.md` refletem o estado final user-facing: vault server-only/criptografado, triggers Jira/Linear/PagerDuty, PR review com inline comments opt-in e demais capacidades entregues; documentação operacional pt/en foi atualizada pelas SPECs filhas.
- Validação integrada antes deste arquivamento: `check-spec-status.py` verde com 1 SPEC em voo/328 arquivadas imediatamente antes de arquivar esta Epic, `check-docs-parity.py` verde com 22 pares bilíngues, 5 pares Mermaid, 236 links internos, 73 grupos de endpoints e 0 warnings de staleness. Não houve alteração em `.github/workflows/` nesta onda.
- Permanecem fora desta onda, por escopo/decisão: sandbox/outposts/remote execution, implementação dos blueprints arquiteturais `spec-01…05`, gates novos de CI, criação automática de GitHub Issues e execução de evals pagas.

## Open Questions / Pending Ambiguity

- ~~Esta SPEC deve ser tratada como Epic long-lived ou como documento de sequenciamento que vira `Done` quando as filhas forem aprovadas/executadas?~~ Resolvido: tratada como Epic long-lived e arquivada somente após a entrega/arquivamento do último filho.
- ~~A aprovação da onda deve aprovar todas as filhas nominalmente ou apenas a ordem/gates?~~ Resolvido: a aprovação explícita da onda cobriu as cinco filhas nominalmente e a ordem/gates; a execução ocorreu em PRs separados com validação verde.

# Task Board: subagent-parallel-workspace

Fonte da verdade: `.specs/SPEC-20261228-subagent-parallel-workspace.md` + `tasks/plan.md`.  
Estado atual: **planejamento documental; nenhuma implementação iniciada**.

Legenda: `pending` = não iniciado · `in_progress` = implementer ativo · `spec_review` = revisão de conformidade · `quality_review` = revisão de qualidade · `done` = aprovado nos dois reviews e verificado.

## Phase 1: Contratos e projeção backend

- [ ] **T01 — Contratos do workspace e máquina canônica de estados** · status: `pending` · owner: `unassigned`
  - Implementer pendente; spec review pendente; quality review pendente.
- [ ] **T02 — Snapshot owner-scoped do workspace** · status: `pending` · owner: `unassigned`
  - Implementer pendente; spec review pendente; quality review pendente.
- [ ] **T03 — Stream estrutural SSE do workspace** · status: `pending` · owner: `unassigned`
  - Implementer pendente; spec review pendente; quality review pendente.

### Checkpoint CP1 — backend de projeção

- [ ] `dotnet test tests/OpenWebUI.Api.Tests` verde.
- [ ] `dotnet build OpenWebUI.slnx --configuration Release` verde.
- [ ] Testes provam owner scoping do snapshot/stream.
- [ ] Spec reviewer aprovou T01–T03.
- [ ] Code quality reviewer aprovou T01–T03.

## Phase 2: Lifecycle avançado e síntese backend

- [ ] **T04 — Endpoint de retry de run terminal** · status: `pending` · owner: `unassigned`
  - Implementer pendente; spec review pendente; quality review pendente.
- [ ] **T05 — Serviço de síntese final por LLM** · status: `pending` · owner: `unassigned`
  - Implementer pendente; spec review pendente; quality review pendente.
- [ ] **T06 — Endpoint manual de regeneração da síntese** · status: `pending` · owner: `unassigned`
  - Implementer pendente; spec review pendente; quality review pendente.

### Checkpoint CP2 — lifecycle/síntese backend

- [ ] `dotnet test tests/OpenWebUI.Api.Tests` verde.
- [ ] `dotnet build OpenWebUI.slnx --configuration Release` verde.
- [ ] Retry cobre estados inválidos, constraints e owner scoping.
- [ ] Síntese cobre idempotência, fallback e versionamento.
- [ ] Spec reviewer aprovou T04–T06.
- [ ] Code quality reviewer aprovou T04–T06.

## Phase 3: Estado cliente e shell do workspace

- [ ] **T07 — DTOs cliente, ApiService e `SubagentWorkspaceState`** · status: `pending` · owner: `unassigned`
  - Implementer pendente; spec review pendente; quality review pendente.
- [ ] **T08 — Reducer compartilhado de stream de run filha** · status: `pending` · owner: `unassigned`
  - Implementer pendente; spec review pendente; quality review pendente.
- [ ] **T09 — Shell responsivo, overflow e controle de layout** · status: `pending` · owner: `unassigned`
  - Implementer pendente; spec review pendente; quality review pendente.

### Checkpoint CP3 — shell/layout

- [ ] `dotnet build OpenWebUI.slnx --configuration Release` verde.
- [ ] `python3 tools/check-css-classes.py` verde.
- [ ] Layout abre/fecha sem montar mais de 3 painéis.
- [ ] Spec reviewer aprovou T07–T09.
- [ ] Code quality reviewer aprovou T07–T09.

## Phase 4: UI funcional de acompanhamento

- [ ] **T10 — Cartão consolidado e detalhes expansíveis na thread principal** · status: `pending` · owner: `unassigned`
  - Implementer pendente; spec review pendente; quality review pendente.
- [ ] **T11 — Painel de conversa do sub-agente: transcript, streaming e composer** · status: `pending` · owner: `unassigned`
  - Implementer pendente; spec review pendente; quality review pendente.
- [ ] **T12 — Ações de lifecycle e artifacts nos painéis/detalhes** · status: `pending` · owner: `unassigned`
  - Implementer pendente; spec review pendente; quality review pendente.

### Checkpoint CP4 — fluxo end-to-end

- [ ] `dotnet build OpenWebUI.slnx --configuration Release` verde.
- [ ] `dotnet test tests/OpenWebUI.Api.Tests` verde.
- [ ] `python3 tools/check-css-classes.py` verde.
- [ ] `python3 tools/check-form-a11y.py` verde.
- [ ] Fluxo delegar → acompanhar → responder → concluir → síntese verificado localmente.
- [ ] Spec reviewer aprovou T10–T12.
- [ ] Code quality reviewer aprovou T10–T12.

## Phase 5: Consistência, acessibilidade e entrega

- [ ] **T13 — Sincronização da sidebar e i18n completo** · status: `pending` · owner: `unassigned`
  - Implementer pendente; spec review pendente; quality review pendente.
- [ ] **T14 — Acessibilidade, responsividade e polish final** · status: `pending` · owner: `unassigned`
  - Implementer pendente; spec review pendente; quality review pendente.
- [ ] **T15 — Documentação pt/en e verificação integrada final** · status: `pending` · owner: `unassigned`
  - Implementer pendente; spec review pendente; quality review pendente.

### Checkpoint final — pronto para PR de implementação

- [ ] Todos os RFs/INVs implementados ou desvio explicitamente aprovado.
- [ ] Todos os BDD/edge cases cobertos por testes ou evidência manual.
- [ ] `dotnet test tests/OpenWebUI.Api.Tests` verde.
- [ ] `dotnet build OpenWebUI.slnx --configuration Release` verde.
- [ ] `python3 tools/check-css-classes.py` verde.
- [ ] `python3 tools/check-form-a11y.py` verde.
- [ ] `python3 tools/check-i18n-parity.py` verde.
- [ ] `python3 tools/check-spec-status.py` verde.
- [ ] `python3 tools/check-docs-parity.py` verde.
- [ ] Screenshots/evidência visual em 1920px, 1366px, 1024px e 390px.
- [ ] Reviewer final de conformidade com SPEC aprovou.
- [ ] Reviewer final de qualidade/segurança aprovou.

## Orquestração corrente

| Item | Valor |
| --- | --- |
| Controlador principal | sessão futura de implementação |
| Estratégia | `subagent-driven-development` |
| Implementers paralelos | proibido |
| Implementer ativo | nenhum |
| Spec reviewer ativo | nenhum |
| Quality reviewer ativo | nenhum |
| Bloqueios | SPEC ainda em `Draft`; implementação não autorizada |

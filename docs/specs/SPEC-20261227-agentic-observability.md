# SPEC-20261227-agentic-observability

| Campo | Valor |
|---|---|
| Status | `Implemented` (merge #1137) |
| Criada | 2026-12-27 |
| Fatia | #117 — observabilidade operacional e runbooks |
| Blueprint | `docs/sdd/specs/spec-05` (observabilidade operacional) |

## 1. User Story

**As a** operador/admin do OpenWebUiCode
**I want** contagens operacionais das runs agentic (status, approvals, eventos de recovery, compactação, cache, MCP) num endpoint admin e runbooks pt/en explicando como ler e agir
**So that** degradações operacionais sejam visíveis sem inspecionar banco ou conteúdo de conversas.

**Problem context:**
Runs desacopladas gravam fatos duráveis completos (`ChatRun.Status`, `ChatRunEvent.Type`), mas não há superfície operacional: o `/api/v1/analytics` existente cobre apenas mensagens/chats/modelos. O operador não consegue responder perguntas básicas — quantas runs falharam hoje, quantos gates de aprovação estão abertos, com que frequência recovery/park acontece, quantas compactações ocorreram — sem SQL manual. Fatia fina: contagens agregadas, nunca conteúdo; dashboards visuais completos ficam como follow-up.

## 2. Scope

**In scope:**
- Endpoint admin `GET /api/v1/analytics/agentic?days=` com contagens por dia e totais: runs por status terminal, gates de aprovação abertos/resolvidos (por tipo de evento durável), eventos de recovery/resume/park, compactações, transições de estado, erros MCP — derivados de `ChatRuns`/`ChatRunEvents` sem copiar payload.
- Contrato versionado, counts-only, admin-only (mesmo padrão do analytics existente).
- Runbooks `docs/pt/runbooks/` + `docs/en/runbooks/` para: run presa/stuck, backlog de approvals, tempestade de recovery, regressão de cache, erros MCP.
- Testes de contrato do endpoint (seed de runs/eventos em sqlite temp).

**Out of scope:**
- UI de dashboard visual, alertas/alertmanager, métricas prometheus, tracing distribuído.
- Qualquer conteúdo de payload, texto de erro completo ou dados por usuário individual além de contagens agregadas.
- Mudanças no pipeline de eventos.

## 3. Requisitos funcionais

- RF-001: endpoint retorna, para a janela pedida (default 7d, clamp 1..90): `runsByStatus` (contagens por status atual), `runsByDay` (criadas por dia), `eventsByType` (top tipos com contagem — apenas tipos operacionais conhecidos, nunca payload), `openApprovalGates` (gates abertos sem resolução posterior na mesma run — contagem), `recoveryEvents` (resume/park/recovered counts), `compactions`.
- RF-002: apenas admin; não-admin 403; não autenticado 401.
- RF-003: nenhum payload/conteúdo é copiado — só contagens por tipo/status/dia.
- RF-004: runbooks bilíngues cobrindo os 5 cenários com passos operacionais concretos (onde olhar, o que significa, ação padrão).

## 4. Critérios de aceite

- AC-01: teste com seed de 3 runs (completed/failed/running) + eventos variados pinando contagens exatas.
- AC-002: teste de autorização (admin ok, user 403).
- AC-03: serializado não contém nenhuma substring de payload de evento semeado.
- AC-04: paridade documental pt/en verde.

## 5. Tarefas

- [x] T1 SPEC.
- [x] T2 red: testes de contrato do endpoint.
- [x] T3 implementação do endpoint.
- [x] T4 runbooks pt/en.
- [x] T5 green + regressão + guards.

## 6. Riscos

- Gates "abertos" são derivados (evento de abertura sem resolução posterior) — a contagem é best-effort analítica, não fonte de verdade operacional; documentar isso no runbook.
- `eventsByType` deve filtrar para tipos operacionais conhecidos para não vazar tipos futuros com semântica inesperada — lista explícita.

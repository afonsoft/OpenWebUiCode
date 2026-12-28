# SPEC-20261128-task-history-test-flake — filtro robusto da request da run

**Status**: Done — implementação/decisão entregue na `main`; bookkeeping reconciliado em 2026-12-21.

## Objetivo

Tornar `SegundaRun_RecebePreviousTasksDoChat` robusto a requests assíncronas
de pós-processamento (extração de instincts/advisor) que podem chegar ao mock
depois de `_bodies.Clear()` e antes da primeira request da run 2.

## Evidência

Suíte completa local: 3255 passed, 7 skipped, 1 failed. O corpo escolhido pelo
teste era uma request de extração de instincts (`messages` + `stream`, sem
`tools`), não a request real da run 2.

## Requisitos

- RF-001: o teste seleciona apenas requests de chat com tools, além de excluir
  o advisor, antes de validar `previous_tasks` e `tarefa A`.
- RF-002: o comportamento de produção não muda.
- RF-003: o teste focado passa localmente; build e drift guards passam.

## Não-escopo

- Alterar a extração de instincts, advisor ou o conteúdo de `previous_tasks`.

## Delivered

- Entrega/decisão registrada na `main` pelo PR #809 (`58134950`): flake do teste de histórico de tarefas corrigida filtrando requests reais de tools.
- Bookkeeping reconciliado em 2026-12-21: SPEC movida de `.specs/` para `docs/specs/` e marcada como `Done`; nenhum código adicional foi alterado neste arquivamento.

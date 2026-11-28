# SPEC-20261128-task-history-test-flake — filtro robusto da request da run

**Status**: Approved — plano de melhorias aprovado 2026-11-28 (correção de flake encontrada na suíte local).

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

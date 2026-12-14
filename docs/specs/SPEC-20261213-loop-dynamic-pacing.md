# SPEC-20261213-loop-dynamic-pacing — `/loop` com pacing dinâmico

**Status**: Completed
**Tipo**: Feature | **Stack**: .NET 10 | **Depende**: SPEC-20261213-loop-command

## Objetivo

Quando `/loop` é chamado **sem intervalo**, o próprio agente escolhe o
intervalo a cada iteração — como no Claude Code: após cada rodada ele
define um delay entre 1 minuto e 1 hora baseado no que observou
(espera curta enquanto build/PR está ativo, longa quando nada pendente),
imprimindo delay escolhido + motivo ao final da iteração.

## Requisitos

1. `/loop <prompt>` sem intervalo cria loop com `PacingKind=dynamic`.
2. Mecanismo: ao fim de cada ChatRun de loop dinâmico, um hook
   (`LoopPacingService`) extrai a decisão de pacing:
   - builtin read-only `loop_pace` (`ApprovalTier.Read`, args
     `{minutes: 1..60, reason}`) que o modelo é instruído a chamar ao
     final da iteração (instrução injetada no prompt do loop);
   - fallback: se a run terminar sem `loop_pace`, default 10 min.
3. Reagendamento: loop dinâmico é implementado como cadeia de `once`
   (`RunAt` re-agendado a cada iteração) — não intervalo fixo.
4. O delay escolhido + reason aparecem no feed de atividade
   (`chat.activity.loop_pace`, 8 locales) e como nota de sistema.
5. Hard bounds: mínimo 1 min, máximo 60 min; valores fora clamam.
6. Escalonamento de backoff: 3 iterações consecutivas com verdict
   "nada mudou" (sem tool calls mutantes e sem novidade) dobram o delay
   (até o teto de 60 min) — reduz custo/ruído.
7. Testes NUnit: extração de pacing, clamp, fallback, backoff, re-arm
   do `once`, cancelamento no meio da cadeia.

## Não-escopo

- Monitor tool (streaming de script em vez de polling) — fase posterior.
- Pacing adaptativo por custo de tokens.

## Aceite

- `/loop check whether CI passed` roda iterativamente com delays
  variáveis visíveis no chat; quiet periods aumentam o intervalo.

## Delivered

- PR: https://github.com/afonsoft/OpenWebUiCode/pull/886 (merged)

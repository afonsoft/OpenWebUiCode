# Runbook — Observabilidade de runs agentic


> 🇺🇸 [English version](../../en/runbooks/agentic-observability.md)
Endpoint admin: `GET /api/v1/analytics/agentic?days=N` (N de 1 a 90, padrão 7).
A resposta contém **apenas contagens agregadas** — nunca conteúdo de payload:

- `runsByStatus` / `runsCreatedByDay` — volume e estado das runs na janela;
- `eventsByType` — contagem por tipo de evento durável (top 40);
- `approvalGatesOpened` — gates de aprovação/pergunta abertos;
- `compactions` — `applied`/`failed`/`spawned`/`hardWait`;
- `recovery` — continuações/exaustões de output truncado;
- `securityProbes` — `promptInjection` e vetos de interceptor;
- `budgets.warnings` — avisos de teto de budget.

## Cenário 1 — Run presa (stuck)

1. Confira `runsByStatus.running` crescendo sem `completed` correspondente.
2. Abra a run (`GET /api/v1/runs/{id}/events`) e veja o último evento:
   - `approval_gate_opened` sem resolução → gate pendente (cenário 2);
   - `tool_execution_started` sem `tool_result` → tool travada; cancele a run.
3. Se o processo reiniciou, eventos `resumed`/`recovered` indicam retomada automática.

## Cenário 2 — Backlog de aprovações

1. `approvalGatesOpened` alto com poucas resoluções por dia sinaliza backlog.
2. As pendências aparecem para o usuário na UI de chat; após restart elas são
   reidratadas (recovery de gates). Se acumulam, verifique se os usuários
   estão recebendo a notificação do gate.

## Cenário 3 — Tempestade de recovery

1. `recovery.truncationContinued` e `truncationExhausted` altos indicam loops
   de continuação — investigue prompts/tools com outputs grandes demais.
2. Eventos de resume repetidos por run indicam instabilidade do processo:
   verifique logs de crash/OOM do host.

## Cenário 4 — Regressão de cache

1. `eventsByType.cache_outcome` (por step) deve mostrar hit-rate estável;
   queda abrupta após deploy indica regressão de invalidação.
2. `compactions.spawned`/`hardWait` altos indicam pressão de contexto —
   avalie budgets de prompt do modelo em uso.

## Cenário 5 — Erros de MCP

1. Erros de tool MCP aparecem como `tool_result` com erro — `eventsByType`
   não distingue; cruze com `runsByStatus.failed`.
2. Falhas de handshake/elicitation encerram a tool call com erro estrutural;
   verifique a capability matrix do server (`plugins.md`).

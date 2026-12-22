# SPEC-20261128-memory-reflect — `builtin memory_reflect`

**Status**: Done — implementação/decisão entregue na `main`; bookkeeping reconciliado em 2026-12-21.

## Objetivo

Síntese sobre muitas memórias: digest determinístico do banco de
memórias do usuário para o agente refletir antes de agir ou consolidar
duplicatas — sem chamada de LLM (o agrupamento é por máquina e o modelo
reflete sobre o digest).

## Escopo

- `memory_reflect` (`ApprovalTier.Read`), mesmo filtro de escopo do
  `memory_search` (`default`/`global`/`repo`/`all`):
  - contagens por escopo/repo + título da entrada mais recente por
    grupo (cap 25 grupos);
  - candidatas a staleness: entradas sem update há >30 dias (cap 10).
- Registro em `Program.cs`, `PlanAllowed`, rótulo
  `chat.activity.memory_reflect` nos 8 locales.
- Testes: digest com grupo + stale; escopo vazio.

## Não-escopo

- Consolidação/merge de memórias (ação do agente via `memory_save`
  upsert) e `retain` proativo — instrução já existe no TrackingPrompt.

## Delivered

- Entrega/decisão registrada na `main` pelo PR #797 (`93f97b27`): `memory_reflect` com digest determinístico por escopo/repo e candidatas a staleness.
- Bookkeeping reconciliado em 2026-12-21: SPEC movida de `.specs/` para `docs/specs/` e marcada como `Done`; nenhum código adicional foi alterado neste arquivamento.

# SPEC-20261128-think-goal-tools — tools think/goal

**Status**: Done — implementação/decisão entregue na `main`; bookkeeping reconciliado em 2026-12-21.

## Objetivo

Duas builtins read-only inspiradas no Devin/opencode: `think` registra
uma nota de raciocínio privada no histórico da run; `goal` declara o
objetivo atual — ambas ficam no transcript, alinhando os próximos
rounds e aparecendo no feed de atividade.

## Requisitos

1. `builtin_think` {thought} — devolve nota registrada + payload
   `{thought}`; cap 2000 chars.
2. `builtin_goal` {goal} — devolve objetivo + payload `{goal}`; cap
   300 chars.
3. Ambas `ApprovalTier.Read`, permitidas no modo plan (`PlanAllowed`).
4. Feed de atividade: labels `chat.activity.think`/`chat.activity.goal`
   nos 8 locales.
5. Testes NUnit: validação de args, caps, payload, tier.

## Aceite

- Build 0 warnings; 6 testes novos verdes.

## Delivered

- Entrega/decisão registrada na `main` pelo PR #795 (`07d094a0`): builtins `think`/`goal` para raciocínio privado e objetivo da run.
- Bookkeeping reconciliado em 2026-12-21: SPEC movida de `.specs/` para `docs/specs/` e marcada como `Done`; nenhum código adicional foi alterado neste arquivamento.

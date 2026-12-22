# SPEC-20261128-wait-tool — builtin `wait`

**Status**: Done — implementação/decisão entregue na `main`; bookkeeping reconciliado em 2026-12-21.

## Objetivo

Tool `builtin wait` para o agente aguardar um processo/condição sem
sair do loop — metade "processo" do wait/yield do plano de melhorias
(comparação com opencode/oh-my-pi/Devin). Ceder o turno ao usuário sem
terminar a run (metade "yield") já é coberto por `ask_user`/`plan_exit`.

## Escopo

- `wait` (`ApprovalTier.Read`):
  - `seconds` (1–60, default 60): aguarda a duração.
  - `job_id` opcional: faz poll do `ChatJobService` até o job sair de
    `running` ou o prazo de `seconds` expirar, retornando o status
    terminal (`completed`/`failed`/`killed`) ou "ainda em execução".
- Registro em `Program.cs`, `PlanAllowed` (plan mode), rótulo de
  atividade `chat.activity.wait` nos 8 locales.
- Testes: aguarda N segundos; job inexistente; job já terminado.

## Não-escopo

- Yield ao usuário (coberto por `ask_user`).
- Auto-parallel, memory_reflect, read_* tools (PRs seguintes).

## Delivered

- Entrega/decisão registrada na `main` pelo PR #796 (`9f61f1d8`): builtin `wait` para aguardar segundos ou job de background.
- Bookkeeping reconciliado em 2026-12-21: SPEC movida de `.specs/` para `docs/specs/` e marcada como `Done`; nenhum código adicional foi alterado neste arquivamento.

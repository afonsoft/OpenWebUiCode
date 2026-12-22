# SPEC-20261203-gh-tool-terminal-output — bloco GitHub estilo terminal

**Status**: Done — implementação/decisão entregue na `main`; bookkeeping reconciliado em 2026-12-21.

## Objetivo

Renderizar os cards das tools `builtin_gh_*` no mesmo formato legível de
terminal adotado para `builtin_shell_exec`: comando/pseudocomando claro no
topo, sem JSON cru de argumentos, e saída com whitespace preservado e
coloração semântica.

## Evidência

Chat `03298265-e870-4ca3-8da4-4334ca105cff`: chamadas reais incluem
`builtin_gh_pulls` com args `{}`, `builtin_gh_view` com
`{"number":485}` e `builtin_gh_comment` com `number`/`body`. Hoje elas caem
no renderizador genérico, expondo JSON de entrada em vez de uma ação GitHub
legível. As saídas já são texto rico gerado pelo backend (`# ...`,
listas de PRs, metadados, diff truncado).

## Requisitos

- RF-001: `gh_pulls` deve aparecer como `gh pr list --state open`.
- RF-002: `gh_view`/`gh_diff` devem aparecer como `gh pr view <n>` /
  `gh pr diff <n>` usando o campo `number` decodificado dos argumentos.
- RF-003: `gh_comment` deve aparecer como `gh pr comment <n> --body "..."`,
  preservando o corpo de forma legível e sem escapes JSON.
- RF-004: a saída deve usar painel terminal dark com scroll interno,
  preservando quebras de linha; cabeçalhos Markdown simples, linhas de
  sucesso/erro e diff unificado recebem cores distintas.
- RF-005: nomes `builtin_gh_*`, `builtin:gh_*` e `builtin/gh_*` seguem a
  normalização já existente.
- RF-006: testes bUnit cobrem os quatro comandos e a coloração de saída;
  Tailwind regenerado se novas classes forem usadas.

## Não-escopo

- Executar ou reescrever as tools de GitHub no backend.
- Renderizar Markdown completo do corpo de PR/comentário.
- Alterar contratos SSE/API ou o formato persistido dos eventos.

## Critérios de aceite

- Nenhum card `builtin_gh_*` exibe `{}`/`{"number":...}` como entrada.
- O usuário consegue entender a operação GitHub como um comando equivalente.
- Saídas de lista/detalhe/diff/comentário continuam integralmente visíveis
  no painel expansível.
- Build, testes do client e drift guards verdes.

## Delivered

- Entrega/decisão registrada na `main` pelo PR #826 (`bac69ab9`): renderização de tools GitHub como comandos de terminal.
- Bookkeeping reconciliado em 2026-12-21: SPEC movida de `.specs/` para `docs/specs/` e marcada como `Done`; nenhum código adicional foi alterado neste arquivamento.

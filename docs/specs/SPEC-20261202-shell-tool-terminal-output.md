# SPEC-20261202-shell-tool-terminal-output — bloco shell estilo terminal

**Status**: Done — implementação/decisão entregue na `main`; bookkeeping reconciliado em 2026-12-21.

## Objetivo

Corrigir o card de execução de shell no chat para reconhecer o nome real
emitido ao provider (`builtin_shell_exec`) e renderizar comando/saída em
formato legível de terminal, em vez de JSON cru com chaves e escapes.

## Evidência

Chat `94b4937f-0e2a-4494-a8b0-13ba358af70c`, run
`823de72a-e487-486d-bbe7-6a456d38687a`: eventos `tool_call` usam
`name="builtin_shell_exec"` e args como
`{"command":"git remote -v \u0026\u0026 git fetch ..."}`. O card reconhecia apenas
`builtin:shell_exec`, caía no corpo genérico e exibia o JSON de argumentos.

## Requisitos

- RF-001: normalizar nomes de tools builtin nas formas `builtin:x`,
  `builtin/x` e `builtin_x` para classificar corretamente shell, código,
  diff e delegate no `ToolCallCard`.
- RF-002: o comando do shell deve ser extraído do campo `command` e exibido
  decodificado (`\u0026\u0026` → `&&`), sem chaves JSON, com prompt `$` e
  coloração sutil de operadores, flags, strings e variáveis.
- RF-003: a saída do shell deve separar a linha de status (`[exit N]` /
  `[timeout...]`), colorir sucesso/erro e preservar o conteúdo com scroll.
- RF-004: quando o corpo principal da saída for JSON objeto/array, exibi-lo
  pretty-printed e com coloração sintática; qualquer texto posterior (ex.
  footer de sandbox/nota de repair) permanece visível como texto comum.
- RF-005: testes bUnit/unitários cobrem o nome com underscore, escapes de
  comando, JSON de saída com footer e status de erro/timeout.
- RF-006: regenerar Tailwind se classes novas forem usadas; drift guards de
  CSS/a11y/i18n/spec verdes.

## Não-escopo

- Interpretar ANSI escape sequences como cores.
- Transformar o conteúdo de strings JSON em Markdown renderizado.
- Alterar contratos SSE/API ou o formato persistido das tool calls.
- Redesenhar o `RunActivityFeed` fora do card de shell.

## Critérios de aceite

- O exemplo `git remote -v && git fetch origin ...` aparece como comando
  terminal, sem `{}`/`\u0026`.
- Saída JSON de `gh pr view ... --json ...` aparece indentada e colorida,
  com `[exit 0]` destacado.
- Saída comum continua com quebras de linha e conteúdo preservado.
- Build e testes relevantes verdes.

## Delivered

- Entrega/decisão registrada na `main` pelo PR #824 (`062c0240`): renderização de chamadas shell como saída de terminal.
- Bookkeeping reconciliado em 2026-12-21: SPEC movida de `.specs/` para `docs/specs/` e marcada como `Done`; nenhum código adicional foi alterado neste arquivamento.

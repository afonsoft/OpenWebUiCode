# SPEC-20261213-loop-command — comando `/loop` no chat

**Status**: Completed
**Tipo**: Feature | **Stack**: .NET 10 / Blazor WASM

## Objetivo

Comando `/loop` no chat, inspirado no Claude Code
(`code.claude.com/docs/en/scheduled-tasks`): agenda a repetição de um
prompt **dentro do contexto do chat atual**, em intervalo fixo, sem
verificar condição de término — diferente de `goal` (loop por condição)
e das automações (agendamento persistente cross-chat). Casos de uso:
vigiar deploy/build, babysitter de PR, lembretes, resumos periódicos.

## Contexto técnico

O OpenWebUiCode já possui 90% da infra necessária:

- `AutomationService` (`src/OpenWebUI.Infrastructure/Services/AutomationService.cs`)
  — scheduler persistente com `ScheduleKind` interval/daily/weekly/once/cron,
  `MisfirePolicy`, `ChatId` reutilizado, `ActionKind` prompt/run.
- `CommandExpansion` — expansão server-side de commands.
- `ChatJobService` — jobs de background por chat.
- Feed de atividade + labels i18n (8 locales).

O delta é a **experiência in-chat**: criar/gerenciar loops sem sair da
conversa, com escopo de sessão de chat e defaults efêmeros.

## Requisitos

1. `/loop <intervalo> <prompt>` — cria loop no chat atual. Intervalo na
   frente como token bare (`5m`, `2h`, `30s`, `1d`) ou atrás como
   cláusula (`every 2 hours`). Unidades `s/m/h/d`; segundos arredondam
   para cima (granularidade de 1 min); intervalos sem step cron limpo
   (ex.: `7m`, `90m`) arredondam para o mais próximo e o sistema informa
   o escolhido. Mínimo 1 minuto.
2. `/loop <prompt>` (sem intervalo) — rejeitado nesta fase com mensagem
   apontando o formato (dynamic pacing é SPEC-20261213-loop-dynamic-pacing).
3. `/loop` (puro) — roda o prompt de manutenção embutido (resumo de
   pendências do chat: jobs ativos, artifacts, últimas ações) no
   intervalo default de 10 minutos.
4. `/loop list` — lista loops ativos do chat: id (8 chars), intervalo,
   prompt capado, próxima execução, iterações já rodadas.
5. `/loop cancel <id>` — cancela e remove o loop.
6. Implementação sobre `AutomationService`: loop = automação com
   `ScheduleKind=interval`, `ChatId` = chat atual, `ActionKind=prompt`,
   flag nova `IsSessionLoop=true` (efêmera: escondida da tela de
   Automações, gerenciada no chat).
7. Expiração: loop expira após 24h sem interação do usuário no chat ou
   7 dias absolutos, o que vier primeiro; ao expirar, `Enabled=false` e
   mensagem no chat.
8. Confirmação na criação: mensagem de sistema no chat com cadência,
   id e horário da próxima execução.
9. Cada disparo enfileira uma ChatRun normal no mesmo chat (herda
   modelo, tools e permissões da sessão), tagueada `loop:{id}` nos
   metadados, com prefixo `[loop N]` oculto no prompt para o modelo
   saber que é uma iteração agendada.
10. Concorrência: se a iteração anterior ainda estiver rodando, o
    disparo é pulado (misfire skip) e registrado.
11. Testes NUnit: parsing de intervalos (bare, cláusula, arredondamento,
    segundos→minuto), criação/list/cancel, expiração, skip de overlap,
    isolamento por chat/usuário.

## Não-escopo

- Dynamic pacing (SPEC-20261213-loop-dynamic-pacing).
- Higiene de contexto/anti-ruído (SPEC-20261213-loop-context-hygiene).
- UI dedicada fora do chat (a tela de Automações já existe).
- Skills como prompt (`/loop 20m /review-pr`) — fase posterior.
- Channels/webhooks (reação a eventos — já coberto por automações webhook).

## Aceite

- Build 0 warnings; testes novos verdes; labels i18n nos 8 locales.
- `/loop 5m check the deploy` cria loop, dispara no intervalo, aparece
  no chat como mensagem de usuário agendada + resposta do assistente.

## Delivered

- PR: https://github.com/afonsoft/OpenWebUiCode/pull/885 (merged)

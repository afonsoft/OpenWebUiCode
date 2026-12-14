# SPEC-20261213-loop-context-hygiene — anti-ruído de loops longos

**Status**: Draft — aguardando aprovação.
**Tipo**: Feature | **Stack**: .NET 10 | **Depende**: SPEC-20261213-loop-command

## Objetivo

Mitigar o problema documentado do `/loop` no Claude Code: em loops
longos o contexto acumula ruído e desvia do foco original. Em vez de
exigir reiniciar a sessão, o OpenWebUiCode gerencia o ciclo de vida do
contexto das iterações.

## Requisitos

1. **Compactação de iterações**: iterações de loop anteriores à última
   são colapsadas no contexto enviado ao modelo — cada uma vira um
   resumo de 1 linha (timestamp + verdict + tokens-chave), preservando
   a íntegra no histórico visível ao usuário. Reusa
   `ContextCompactionService`/`ContextPruner` com regra `loop`.
2. **Checkpoint de foco**: o prompt original do loop é re-injetado como
   system-reminder a cada iteração ("objetivo fixo do loop: ..."), com
   cap de 300 chars — evita drift de foco.
3. **Auto-pausa por no-change**: N (default 5, configurável) iterações
   consecutivas sem novidade (sem tool mutante, resposta semelhante à
   anterior — similarity hash) → loop pausado com mensagem no chat;
   qualquer mensagem do usuário o retoma.
4. **Auto-pausa por erro**: 3 iterações consecutivas com falha de
   provider/tool → pausa + notificação (reusa `ConsecutiveFailures`
   das automações).
5. **Resumo de retomada**: quando o usuário volta a um chat com loop
   pausado/expirado, banner no chat oferece retomar (`/loop resume <id>`)
   ou encerrar.
6. Contadores visíveis: `/loop list` mostra iterações, no-change
   streak, tokens acumulados estimados por loop.
7. Testes NUnit: compactação preserva última iteração íntegra;
   similarity detecta no-change; pausa/retomada; checkpoint injetado.

## Não-escopo

- Resumo semântico por LLM das iterações (usa compressão estrutural,
  não uma chamada extra de modelo — custo).
- GC de chats inteiros por inatividade.

## Aceite

- Loop de 50+ iterações não estoura a janela de contexto; foco do
  prompt original se mantém; custo de tokens por iteração decresce
  após compactação.

## Delivered

- PR: https://github.com/afonsoft/OpenWebUiCode/pull/887 (merged)
- PR: Correção de segurança do review (ownership do ChatId): https://github.com/afonsoft/OpenWebUiCode/pull/889 (merged)

# SPEC-20261128-gh-tools-coverage — cobertura comportamental dos builtins gh_*

**Status**: Done — implementação/decisão entregue na `main`; bookkeeping reconciliado em 2026-12-21.

## Objetivo

Recuperar o gate de cobertura da `main` sem baixar baseline e sem alterar
`.github/workflows/`, cobrindo os caminhos comportamentais dos builtins
`gh_pulls`, `gh_view`, `gh_diff` e `gh_comment` que hoje aparecem sem execução
no relatório de cobertura.

## Evidência

Run da `main` após #807: testes verdes, mas gate falhou com linha 89,49% <
baseline 89,78% e branch 77,06% < baseline 77,52%. O XML de cobertura mostra
os `ExecuteAsync` dos quatro builtins `gh_*` sem cobertura relevante.

## Requisitos

- RF-001: testar `gh_pulls` com sucesso, lista vazia, ausência de binding,
  ausência de token e falha de rede/GitHub.
- RF-002: testar `gh_view` com sucesso, corpo truncado, validação de `number`,
  PR inexistente, ausência de binding/token e indisponibilidade.
- RF-003: testar `gh_diff` com sucesso truncado/não truncado, validação de
  `number`, PR inexistente, ausência de binding/token e indisponibilidade.
- RF-004: testar `gh_comment` com sucesso, validação de argumentos, falha de
  criação, ausência de binding/token e indisponibilidade.
- RF-005: a suíte focada de API passa localmente; build e drift guards passam.
- RF-006: não editar workflows nem reduzir `.ci/coverage-baseline.txt` ou
  `.ci/coverage-branch-baseline.txt`.

## Não-escopo

- Mudar comportamento de produção dos builtins, salvo bug demonstrado por
  teste durante a cobertura.
- Cobertura ampla de DevPipeline/ProviderService, que fica para trabalho
  futuro se o gate ainda não fechar.

## Delivered

- Entrega/decisão registrada na `main` pelo PR #808 (`9971d8d2`): cobertura de testes dos caminhos de execução dos builtins GitHub.
- Bookkeeping reconciliado em 2026-12-21: SPEC movida de `.specs/` para `docs/specs/` e marcada como `Done`; nenhum código adicional foi alterado neste arquivamento.

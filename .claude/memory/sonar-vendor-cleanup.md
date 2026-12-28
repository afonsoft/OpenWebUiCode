# SonarCloud — cleanup de issues vendor stale

Data da análise original: 2026-10-17 · projeto `afonsoft_open-webui` (SonarCloud).

## Execução concluída — 2026-12-28

Cleanup executado pela API do SonarCloud com token válido, seguindo a opção 2
abaixo. Foram resolvidas como **Won't Fix** 2293 issues OPEN em paths já
excluídos (`docs/`, `skills/`, `.agents/`, `.claude/`, `.devin/`, `.ci/`).
O board caiu de 2391 para 98 issues abertas: `src/` 91, `tools/` 5 e
`Dockerfile` 2. Não repetir o bulk cleanup cegamente; novas issues nesses
paths devem indicar drift de exclusão ou análise fora do pipeline.

## Triagem de vulnerabilidades concluída — 2026-12-28

As 6 vulnerabilidades restantes foram resolvidas pela API com comentários
rastreáveis: 4 como **False positive** (`csharpsquid:S5693`, com cap
client/server de 100MB, e 3 `json:S2068` de labels i18n) e 2 como
**Accepted** (`csharpsquid:S7039`, trade-off de CSP documentado, e
`docker:S6471`, `USER root` por decisão de design single-tenant). O board
ficou com 92 issues abertas, todas `CODE_SMELL`; bugs, vulnerabilidades e
security hotspots ficaram em zero e o Quality Gate voltou para **OK**.

## Contexto

O board tem ~2900 issues OPEN. **~2260 (78%) são de `docs/` e `skills/`** —
código vendor/documentação criado entre 08–10/out, **antes** das exclusões
do PR #397 (`sonar.exclusions` cobrindo `docs/**` e `skills/**`). As
exclusões funcionam — o scan de 17/out só criou issues em `src/` — mas o
SonarCloud **não fecha automaticamente** issues de arquivos que saíram do
escopo da análise; elas ficam OPEN até resolução manual.

Requer token SonarCloud válido; nunca gravar o token em arquivos do repo.

## Opção 1 — UI do SonarCloud (recomendada, sem scripting)

1. https://sonarcloud.io/project/issues?id=afonsoft_open-webui&resolved=false
2. Filtro **Directories**: selecionar `docs` → bulk change: selecionar tudo
   (checkbox do header) → "Resolve as Won't Fix". Repetir para `skills`.
3. (Opcional) filtro `tools/` — avaliar se é código mantido ou vendor antes
   de resolver.

## Opção 2 — API bulk_change (scriptável)

```bash
export SONAR_TOKEN="<token>"
PROJECT=afonsoft_open-webui
for DIR in docs skills; do
  # pagina em blocos de 500 issues por chamada
  while true; do
    KEYS=$(curl -s -u "$SONAR_TOKEN:" \
      "https://sonarcloud.io/api/issues/search?componentKeys=$PROJECT&directories=$DIR&resolved=false&ps=500&p=1" \
      | python3 -c "import sys,json;print(','.join(i['key'] for i in json.load(sys.stdin)['issues']))")
    [ -z "$KEYS" ] && break
    curl -s -u "$SONAR_TOKEN:" -X POST \
      "https://sonarcloud.io/api/issues/bulk_change" \
      -d "issues=$KEYS&do_transition=wontfix" >/dev/null
  done
done
```

## Resultado esperado histórico

A estimativa original era reduzir o board para as issues de produto. Na
execução de 2026-12-28 o resultado real inicial foi 98 issues abertas (`src/`
91, `tools/` 5, `Dockerfile` 2); depois da triagem de vulnerabilidades no
mesmo dia restaram 92 `CODE_SMELL`. Métricas de reliability/security/
maintainability voltam a refletir o código real.

## Triagem das issues de produto (pós-cleanup)

- **Vulnerabilidades**: triagem concluída em 2026-12-28; não reabrir sem
  evidência nova de regressão ou mudança de design.
- **Restante**: 92 `CODE_SMELL` de produto/ferramentas. Tratar por grupos
  pequenos e mecânicos, sem bulk cego e com testes focados.

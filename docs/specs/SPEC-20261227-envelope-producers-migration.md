# SPEC-20261227-envelope-producers-migration

| Campo | Valor |
|---|---|
| Status | `Implemented` (merge #1136) |
| Criada | 2026-12-27 |
| Fatia | #116 — completar migração do envelope unificado nas tools restantes |
| Blueprint | `docs/sdd/specs/spec-01-unified-tool-runtime.md` RF-002/RF-006; `spec-05` |
| Predecessora | `docs/specs/SPEC-20261223-tool-result-runtime-envelope.md` (arquivada), `SPEC-20261223-tool-output-accounting-migration.md` (arquivada) |

## 1. User Story

**As a** consumidor machine/API de runs agentic
**I want** que MCP, python/eval e as tools de file/search reportem contabilidade de output comprovável no envelope `runtime` — nunca `truncationKnown:false` quando o próprio runtime aplicou o corte
**So that** auditoria e clientes machine possam distinguir output completo de output cortado em todos os transportes, sem heurística textual.

**Problem context:**
O envelope aditivo `runtime` já carrega `output.chars/bytes/truncated/truncationKnown`. Auditoria evidence-based do estado atual (2026-12-27, main `f4546842`):

1. **MCP — já migrado.** `ToolTextOutcome.Bounded` propaga `OutputTruncated`/`OriginalOutputChars` end-to-end; `McpTests` pina `truncationKnown:true` para outputs cortados e completos.
2. **Python/HTTP — já migrados** pelo mesmo `ApplyTransportOutputPolicyAsync`.
3. **File/search — majoritariamente migrados.** `file_list`/`file_read`/`file_grep` declaram `truncated`/`partialResult` no resultado estruturado.
4. **Gap residual real:** o inventário de builtins com caps internos silenciosos não é completo — ferramentas fora do eixo file/shell (browser, fetch, debug, eval, agent-*) podem cortar output sem declarar. Além disso, no caminho sem dono de execução (`toolOutputs` null), tools sem declaração própria emitem `truncationKnown:false` mesmo quando nada cortou.

Esta fatia é portanto de **auditoria + honestidade de completude**, não de migração em massa.

Esta fatia não redesenha o envelope nem muda texto visível ao modelo — só torna a contabilidade comprovável end-to-end nos transportes restantes.

## 2. Scope

**In scope:**
- MCP: threading da contabilidade de truncamento do ponto de corte até o produtor do envelope (metadata estruturada, não prefixo textual).
- Python/eval: mesma contabilidade quando o cap é aplicado pelo runtime.
- File/search: `truncated:true` estruturado quando a resposta é página/capa parcial com continuação conhecida; `truncated:false` explícito quando o conteúdo é completo.
- Testes red-first por transporte + integração pinando `truncationKnown:true` nos casos cortados e completos.
- Documentação operacional pt-BR/en-US do contrato final.

**Out of scope:**
- Mudança no texto visível ao modelo, em endpoints públicos ou no schema do envelope (aditivo apenas).
- Error taxonomy rica, retry, sandbox/outposts, runtime-defined subagents.
- Reclassificação de approvals/hooks.

## 3. Requisitos funcionais

- RF-001: matriz de auditoria — teste de caracterização que executa cada builtin com input pequeno/grande e falha listando qualquer tool que corte output sem declarar `truncated` no resultado estruturado (a lista de exceções documentadas encolhe a zero).
- RF-002: toda builtin com cap interno passa a declarar `truncated` + `originalChars` no resultado estruturado, começando pelas apontadas pela matriz.
- RF-003: no caminho com dono de execução, output que atravessou a política central sem corte e sem declaração da tool emite `truncated:false` explícito — `truncationKnown:false` só quando genuinamente desconhecido.
- RF-004: nenhum consumidor legado quebra — campos aditivos apenas; texto visível ao modelo inalterado.
- RF-005: `truncationKnown:false` permanece apenas para transportes onde o runtime genuinamente não sabe (ex.: cortes aplicados pelo servidor MCP remoto dentro do conteúdo).

## 4. Critérios de aceite

- AC-01: teste de integração com fake MCP cujo output excede 4000 chars pinando envelope `truncated:true`/`originalChars`.
- AC-02: teste de file_read paginado pinando `truncated:true` estruturado.
- AC-03: regressão dos consumidores do envelope (incluindo goldens de auditoria) verde sem alteração de texto visível.

## 5. Tarefas

- [x] T1 auditoria evidence-based do estado real (documentada no problem context).
- [x] T2 red→green: debug_session declara `truncated`/`originalOutputChars` quando o cap de 4000 chars do texto do modelo dispara.
- [x] T4 regressão focada + docs pt/en.

**Residuos documentados (follow-up explícito, fora desta fatia fina):**
- `browser_observe`/`browser_act`: cap de `MaxElements` do DOM e corte de `ocr_text` em 2000 chars não declaram truncamento no payload.
- `DebugSession.ExpandVariablesAsync`: `.Take(80)` de variáveis por frame não declara quando há mais; caps de 16k por valor dentro do payload estruturado são cobertos indiretamente pelo cap de texto, mas não têm marcador próprio.
- Matriz de auditoria automatizada (teste de caracterização iterando todo o catálogo) segue como incremento futuro — o inventário manual desta fatia cobriu os produtores de alto volume.

## 6. Riscos

- Helpers que retornam `string` precisam de threading de metadata sem quebrar assinaturas públicas — preferir metadata no resultado estruturado a mudança de tipo de retorno.
- Dupla contagem: cap central de output (`ApplyCentralOutputPolicyAsync`) não deve ser reportado duas vezes como truncamento de transporte.

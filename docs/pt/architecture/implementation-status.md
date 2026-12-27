# Status das implantações arquiteturais

> 🇺🇸 [English version](../../en/architecture/implementation-status.md)

## Propósito e data de corte

Este documento é o mapa operacional vivo das fatias arquiteturais entregues e das que ainda faltam. Ele existe para orientar manutenção e planejamento; não substitui os blueprints arquiteturais em `docs/sdd/specs/`, nem o histórico terminal em `docs/specs/`.

Data de corte: **2026-12-27**, na `main` integrada `ea80334e` (pós-merge das fatias MCP elicitation bridge e ACP eventos canônicos), validada com os gates verdes do pipeline completo. Atualize este arquivo em pt-BR e en-US sempre que uma fatia arquitetural for mergeada, reescopada ou explicitamente deferida.

## Implementado e validado

As linhas abaixo agrupam capacidades operacionais já mergeadas e validadas na `main`. Agrupamento não significa que cada linha foi um único PR; significa que o comportamento final está integrado.

### Runtime, loop e recovery

| Capacidade | Resultado operacional |
|---|---|
| Reemissão de tools deferidas | Schemas carregados sob demanda voltam ao provider em rodada controlada, com validação central de arguments. |
| Contabilidade e taxonomia de output | Outputs são medidos por fronteira estrutural e erros usam códigos/retryability seguros, sem copiar conteúdo, comando, URL ou secret em metadata. |
| Handles/recovery de outputs grandes | Shell/PTY, MCP, Python, HTTP e transportes preservam outputs grandes por handle/recovery sem perda silenciosa. |
| Identidade e contratos de tools | Invocações têm identidade canônica e o inventário executável cobre nomes, descrições, schemas e tiers declarados. |
| Cancelamento terminal | Cancelamentos publicam outcome terminal explícito em vez de deixar calls abertas. |
| Transições de run-state | Mudanças coarse de estado são eventos duráveis aditivos, com metadata estrutural e sem texto de erro ou payload sensível. |
| Contrato finish/malformed do stream | `finish_reason` bruto é preservado, mas o loop usa classificação estrutural; tool calls malformed têm `ParseKind` seguro. |
| Overrides de delegate | `delegate_task` aceita overrides auditáveis de modelo/esforço dentro dos limites permitidos. |
| Recovery pré-execução | Calls completas que nunca iniciaram execução podem ser recuperadas após restart; calls já iniciadas nunca são reexecutadas. |
| Hardening de approvals/recovery | Gates de aprovação/pergunta abrem fatos duráveis sanitizados, são reidratados após restart e retomam `ask_user`/`plan_exit` exatamente uma vez sem reexecutar calls iniciadas. |

### Prompt, contexto e providers

| Capacidade | Resultado operacional |
|---|---|
| Manifesto e telemetria de cache | O prompt final tem manifesto estrutural e telemetria de cache/hit/miss por contributor, sem copiar conteúdo do prompt. |
| Coordenador de contexto | Compactação, contributors dinâmicos e uso de janela passaram por coordenação central. |
| Structured output de runs | Saídas estruturadas têm validação, correção e erros auditáveis sem misturar conteúdo livre com metadata. |
| Perfis de execução/cache | Perfis controlam cache explícito e parâmetros de execução por superfície/modelo quando suportado. |
| Baseline de reasoning | Reasoning preservado/serializado fica separado do conteúdo final e não contamina transcript lógico. |
| Negociação de structured output | Providers negociam capacidades nativas quando disponíveis, com fallback explícito. |
| Typed routing/fallback | Rotas tipadas evitam fallback indevido em erros permanentes e registram decisões estruturais de roteamento. |
| Budgeter model-aware | Orçamento de prompt deixou o modo shadow e materializa decisões de eviction/truncation por limites do modelo. |
| Instruções do projeto budgeted | Arquivos de instrução viram seções com prioridade, trust e budget, em vez de texto implícito ilimitado. |
| Dedupe exato/canônico | Contexto dinâmico duplicado é removido deterministicamente; losers ficam no manifesto sem copiar conteúdo. |
| Reserva de mídia | Attachments medem pressão de mídia antes da montagem final do budget. |
| Goldens de manifesto | Golden tests pinam ordem, prioridades e decisões do manifesto contra regressões silenciosas. |
| Budget central lazy/path-scoped | Instruções lazy e path-scoped obedecem budget central e especificidade nearest-first. |

### Protocolos, integrações e governança

| Capacidade | Resultado operacional |
|---|---|
| MCP capability matrix | Refresh persiste matriz sanitizada de capacidades, usa capabilities para pular discovery opcional não anunciado e invalida cache em list-change best-effort. |
| MCP resource templates | `resources/templates/list` tem cache separado dos resources concretos; `read_resource_template` valida variáveis escalares client-side com limites estruturais e nunca executa read após validação inválida. |
| MCP elicitation bridge | Servidores MCP pedem input estruturado pelo gate canônico de perguntas — form mode fail-closed, respostas sanitizadas sem persistência em auditoria, matriz completa de decline/cancel. |
| Observabilidade operacional | Endpoint admin `/api/v1/analytics/agentic` com contagens agregadas de runs/eventos/approvals/compactions/recovery/probes — nunca payload — mais [runbooks bilíngues](../runbooks/agentic-observability.md) dos 5 cenários operacionais. |
| Chaos/resume matrix | Matriz executável pinando exactly-once, append-only e ausência de zumbi nas fronteiras de morte do processo, com [documentação célula a célula](chaos-resume-matrix.md). |
| `event_monitor` shell | Primitiva scoped de monitor de eventos (fonte shell): dono por run/chat/user, deadline com teto, caps com marcador de descarte, kill coletivo no fim da run, fail-closed com sandbox ativa, feature flag off por padrão. |
| Envelope unificado completo | Todos os produtores de output declaram truncamento/erro no envelope estruturado — `debug_session` era o último produtor silencioso e agora declara cap de 4000 chars com contadores. |
| MCP roots/sampling policy | Roots (depreciado upstream em SEP-2577) e sampling nunca são anunciados — política de não-anúncio pinada end-to-end; `roots/list` não-conforme recebe method-not-found sem vazar filesystem. |
| ACP eventos canônicos | `question_asked` faz roundtrip via `session/request_permission` (seleção vira approve+message, cancel vira deny, texto livre degrada em nota honesta) e auto-aprovações viram nota de transparência; eventos machine-only seguem intencionalmente fora do wire v1. |
| Matriz de isolamento de subagents | Contexto, secrets, tools, runtime, workspace e limites herdados/não herdados têm política central explícita para fresh/fork/background/persistent/external/team. |
| Lifecycle de subagents | `subagent_manage` oferece `list`, `status`, `message`, `cancel` e `resume` com escopo owner/lineage/team, payloads estruturais e parking best-effort de filhos ativos em interrupção do pai. |
| ACP v1 | O relay stdio consome eventos canônicos já existentes e traduz aprovações/tool calls para `session/update`. |
| Segredos server-only | Credenciais sensíveis ficam no vault/broker server-side e não são expostas a clientes nem injetadas em processos do agente. |
| Gateways e automações | Slack/Teams/comandos, triggers externos, PR review/security review e inline comments operam por superfícies auditáveis. |
| Documentação bilíngue | Docs vivos pt-BR/en-US têm checker de paridade, links e staleness para reduzir drift operacional. |

## Pendente: nenhuma fatia central

Todas as fatias centrais dos blueprints arquiteturais foram implementadas e arquivadas. Resíduos conhecidos estão documentados como follow-ups nas SPECs arquivadas correspondentes (ex.: caps residuais de browser/variables no envelope).

## Deferido ou condicional

Estes itens não entram na contagem porque continuam fora do escopo aprovado atual ou exigem decisão de ameaça separada.

| Item | Estado |
|---|---|
| Sandbox lattice, modos, network/domain policy e command exclusions | Deferido; não reabrir sem aprovação explícita do owner. |
| Runtime-defined subagents | Condicional a threat review e política de isolamento. |
| Meta-orquestração | Condicional a threat review, envelope unificado e prova de controle de lifecycle. |

## Regra operacional de atualização

Toda fatia nova deve nascer como SPEC executável, seguir TDD quando houver mudança de comportamento, passar por PR verde e só então ser arquivada após validação pós-merge da `main`. Ao mergear uma fatia listada aqui, mova-a da tabela pendente para a seção implementada ou ajuste o escopo com a decisão registrada.

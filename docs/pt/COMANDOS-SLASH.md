# Comandos slash — referência detalhada

> **English version:** [docs/en/SLASH-COMMANDS.md](../en/SLASH-COMMANDS.md)

Este guia explica todos os comandos slash fixos expostos atualmente pelo composer, como cada um executa, o que pode alterar e quais limites se aplicam. Ele também documenta o mecanismo dinâmico usado por comandos de repositório, comandos globais, prompts MCP, prompts salvos e skills.

Os comandos slash pertencem a quatro famílias de execução diferentes. Eles parecem semelhantes no composer, mas **não** têm a mesma semântica de segurança nem de persistência:

| Família | Comandos | Modelo de execução | Persiste mensagem/run no chat? | Pode usar tools? |
|---|---|---|---|---|
| Builtins de modo/ação | `/plan`, `/build`, `/code`, `/chat`, `/compact`, `/loop` | Tratamento client-side combinado às APIs existentes de chat/run | Depende do comando | As permissões normais da run valem depois da ação |
| Control-plane | `/help`, `/context`, `/usage`, `/model`, `/mode`, `/permissions`, `/fewer-permission-prompts`, `/hooks`, `/tasks`, `/diff`, `/rewind` | Formatação local/read-only; saída abre em modal markdown efêmero | Não | Sem chamada de modelo e sem mutação de workspace |
| Conversação efêmera | `/ask`, `/btw` | Completion one-shot sem `ToolIds` | Não | Sem tools nessa requisição |
| Commands de expansão de prompt | `/verify`, `/review`, `/security-review`, `/eval-builder`, `/ship`, `/steward`, `/goal`, `/batch`, `/deep-research`, `/doctor`, `/init`, além de comandos customizados | O template é expandido server-side e o prompt expandido inicia uma run normal | Sim, como run normal | Sim, limitado por modo, contrato do agente e aprovações |

A distinção é importante: um comando de control-plane nunca chega ao modelo; um comando de conversação efêmera chega ao modelo uma vez, mas não usa tools nem persiste a troca; um comando de engenharia vira uma run normal depois da expansão do template.

## 1. Como a resolução de comandos funciona

Ao digitar `/`, o composer mescla builtins, comandos de control-plane, comandos de conversação, prompts salvos, skills, comandos de repositório/globais/de engenharia e prompts MCP. A lista é filtrada pelo prefixo digitado e limitada na UI.

Detalhe de ativação na v1: `/plan`, `/loop`, comandos de control-plane e `/ask`/`/btw` também são reconhecidos quando digitados manualmente e enviados. Os demais builtins de modo e comandos de expansão dependem dos metadados da seleção no composer — selecionar a entrada é o que anexa nome/overrides do command à requisição. Um `/verify ...` digitado como texto puro não é interpretado novamente no servidor como expansão de command.

Comandos de expansão de prompt são resolvidos server-side antes da criação da run:

1. O template vencedor é carregado da fonte com maior precedência.
2. `$ARGUMENTS` e placeholders posicionais são interpolados.
3. Blocos shell opcionais só são avaliados quando a expansão shell está explicitamente habilitada.
4. Overrides de frontmatter (`agent`, `model`, `mode`, `subagent`) são validados.
5. O markdown expandido vira o prompt de usuário de uma run normal.

Se você editar manualmente o prompt expandido antes de enviar, os overrides declarados para aquela run são descartados em vez de serem aplicados silenciosamente a um texto diferente.

Comandos de projeto e globais têm precedência sobre o command pack embutido com o mesmo nome. O pack é, portanto, um default — não uma imposição que substitui a política do repositório.

## 2. Builtins de modo e ação

### `/plan [requisito]`

Troca o chat para **modo plan**. Quando há um requisito depois do comando, o restante vira a mensagem a planejar; sem texto adicional, apenas o modo muda.

No modo plan, o agente é instruído a analisar e produzir uma SPEC SDD em vez de implementar. A fronteira efetiva é imposta pelo ruleset de permissões:

- leitura do workspace é permitida;
- builds, testes e comandos git usados para análise ainda passam pelo preset normal de aprovação;
- escrita fica restrita a artefatos de planejamento, como arquivos markdown em `.openwebui/plans/`, `.specs/`, `docs/specs/` ou `plans/`;
- tools externas HTTP/MCP/Python são negadas;
- implementação só depois de `plan_exit` e aprovação do usuário.

`plan_exit` valida a estrutura da SPEC, grava em `.openwebui/plans/` e pergunta se a execução deve continuar em modo build. Uma checklist simples é recusada quando faltam seções obrigatórias da SPEC.

Exemplo:

```text
/plan adicionar rate limiting ao endpoint de completions
```

Use quando a implementação não deve começar antes de escopo, requisitos, critérios de aceite e perguntas abertas estarem explícitos.

### `/build [tarefa]`

Troca o chat para **modo build**, o modo completo de entrega. Qualquer texto depois do comando permanece no composer como a tarefa a enviar.

O modo build não remove fronteiras de aprovação. Ele disponibiliza o loop completo de workspace/tools sujeito ao preset de aprovação do chat e às políticas de tools. A instrução do modo build espera que o agente implemente incrementalmente, escreva ou ajuste testes, revalide antes de avançar, não declare sucesso sem saída real de comandos e feche o ciclo de entrega com branch/commit/push/PR quando isso fizer parte da tarefa.

Use para trabalho de implementação. Ele não é, por si só, um motor de workflow; comandos de orquestração como `/batch`, `/ship` ou comandos customizados podem rodar dentro desse modo.

### `/code [tarefa]`

Alias de `/build`. Existe para usuários vindos de CLIs de coding que usam “code” como nome do modo de implementação. O modo persistido é `build`, não um modo `code` separado.

### `/chat [mensagem]`

Troca o chat para **modo chat**. É o modo de conversa direta para chats que não estão fazendo implementação em repositório.

A conversa ainda tem um workspace scratch. Tools de arquivo/shell podem operar nele pelo preset normal de aprovação, mas capacidades exclusivas de repositório — como worktrees, SPECs de repo, operações LSP de projeto, `dev_pipeline`, `run_workflow` e `batch` — não são oferecidas. Se o pedido exigir planejamento ou implementação, o agente pode trocar explicitamente para plan/build pela tool de troca de modo.

Use para perguntas normais, trabalho em arquivos scratch e conversas que não devem agir sobre um repositório vinculado.

### `/compact`

Força a compactação do histórico do chat persistido atual. Não recebe argumentos e exige um chat que já tenha modelo associado.

O servidor percorre o ramo ativo visível, monta o histórico compactável e tenta o caminho nativo de compactação do provider quando configurado/disponível. Se a compactação nativa estiver habilitada, mas não existir ou falhar, usa o summarizer interno e reporta um warning. O resultado é um estado de compactação persistido e um marcador visível de compactação; as mensagens originais não são apagadas do banco.

Use antes de uma sessão longa de implementação ficar grande demais, ou quando quiser que a próxima run comece imediatamente de um resumo compactado em vez de esperar a compactação automática. O comando não faz rewind de arquivos, não desfaz mensagens e não reseta o estado de tarefas.

### `/loop [args]`

Cria, lista, retoma ou cancela loops de sessão. Diferente da maioria dos comandos slash, `/loop` é tratado por uma API dedicada em vez de virar um prompt normal de usuário.

Formas suportadas:

| Forma | Comportamento |
|---|---|
| `/loop` | Cria um loop de manutenção a cada 10 minutos que resume pendências. |
| `/loop 5m verificar o deploy` | Cria loop de intervalo fixo; unidades iniciais são `s`, `m`, `h`, `d`, com segundos arredondados para minutos. |
| `/loop check the deploy every 2 hours` | Forma equivalente com intervalo no fim, em inglês. |
| `/loop acompanhar a migration` | Cria loop dinâmico: ao fim de cada iteração o agente escolhe o próximo delay via `loop_pace` (1–60 minutos). |
| `/loop list` | Lista loops do chat atual com contagem de iterações, streak sem novidade e tokens estimados. |
| `/loop cancel <id>` | Remove o loop pelo id completo ou pelo id curto de 8 caracteres exibido. |
| `/loop resume <id>` | Reabilita um loop pausado/expirado e o reagenda. |

Comportamento operacional:

- cada iteração enfileira uma ChatRun real server-side no mesmo chat;
- uma run ativa do usuário ou do loop impede sobreposição — a iteração agendada é pulada em vez de empilhada;
- o objetivo fixo do loop é reinjetado como checkpoint de foco em nível system, e iterações antigas são compactadas no contexto do modelo enquanto o histórico completo continua visível ao usuário;
- loops expiram após 7 dias ou depois de 24 horas sem mensagem real do usuário;
- iterações repetidas sem novidade podem pausar o loop; uma mensagem real do usuário ou `/loop resume` reativa;
- confirmações e erros são persistidos como mensagens de sistema para que o modelo saiba que o loop existe;
- chat playground não cria loops porque eles exigem chat persistido.

Loops de sessão usam a infraestrutura de automações/runs e continuam sujeitos a budget, permissões e aprovações. Não trate um loop como permissão para contornar gates normais.

## 3. Comandos de control-plane

Comandos de control-plane são comandos locais de transparência. Eles nunca criam mensagem user/assistant, nunca entram no contexto do modelo, não gastam tokens de modelo e não mutam o workspace. A saída aparece em um modal markdown efêmero com suporte a cópia.

Comandos que precisam de dados do servidor ainda usam a API autenticada correspondente, mas apenas para ler e formatar estado existente.

### `/help`

Gera uma tabela markdown a partir do mesmo registry de slash usado pelo composer. Inclui builtins de modo/ação, comandos de control-plane, comandos de conversação efêmera e comandos repo/global/de engenharia carregados.

Na v1, a tabela gerada não inclui prompts salvos, skills ou prompts MCP, embora esses itens possam aparecer nas sugestões do composer.

Use como inventário rápido dos comandos fixos e dos comandos fornecidos pelo repositório no contexto atual.

### `/context`

Mostra estado local da conversa:

- título/id do chat;
- modelo efetivo;
- repositório e branch vinculados quando existem;
- modo do agente;
- preset de aprovação;
- número de mensagens carregadas no client;
- id/status da run ativa quando existe;
- aviso de playground quando aplicável.

É estado do client/run, não uma contabilidade completa de cada componente do system prompt nem dos tokens enviados ao provider.

### `/usage`

Exige chat persistido. Mostra:

- runs do mês atual, tokens de prompt/completion, custo e uso do cap quando disponíveis;
- totais de uso do chat atual;
- tabela por modelo de tokens/custo para até dez modelos.

O comando apenas lê os endpoints de uso existentes; não estima custo futuro.

### `/model`

Mostra o modelo efetivo selecionado para o chat. Para uma referência Fusion, decompõe a ref virtual em leader e sidekick. O comando é read-only — use o seletor normal de modelos para trocar o modelo.

### `/mode`

Mostra o modo efetivo do agente e o preset de aprovação. O comando é read-only — use `/plan`, `/build`, `/chat`, o seletor de modo ou o fluxo normal de confirmação para mudar o modo.

### `/permissions`

Lista regras de permissão e aprovações duráveis do usuário:

- até 20 regras, ordenadas por posição, com action/resource/effect;
- até 20 aprovações salvas com tool canônica, padrão de argumento e decisão.

O comando não avalia uma chamada hipotética futura e não cria, edita nem remove regras.

### `/fewer-permission-prompts`

Mostra sugestões read-only de regras de permissão mais estreitas derivadas de aprovações manuais repetidas.

O endpoint inspeciona no máximo 5.000 eventos estruturais recentes de `approval_decision`, na janela default do comando de 30 dias e com até 10 sugestões. Um candidato aparece somente depois de pelo menos três decisões aprovadas correspondentes. Os formatos elegíveis são deliberadamente estreitos, por exemplo:

- padrões de escrita/edição por diretório, como `write:src/**`;
- padrões de fetch HTTP(S) por host;
- padrões de delegação por agente.

Shell/exec, wildcards amplos, paths root/externos, traversal, perguntas, plan exit, tools genéricas MCP/HTTP/Python e formatos inválidos nunca são sugeridos. O comando nunca aplica uma regra; crie a regra explicitamente em **Settings → Permissions** depois de revisar.

### `/hooks`

Exige chat persistido. Lista até 20 lifecycle hooks resolvidos com:

- evento e matcher;
- tipo e timeout;
- estado trusted/untrusted/user-configured;
- prefixo do hash de trust, escopo do trust e fonte;
- preview do comando.

Use para verificar quais hooks executariam antes de confiar ou alterar algo. O comando nunca aprova, revoga nem edita hooks.

### `/tasks`

Exige chat persistido. Mostra os snapshots mais recentes de listas de tarefas associadas ao chat — até cinco snapshots e oito itens por snapshot. É uma visão compacta de inspeção, não um editor de tarefas.

### `/diff`

Exige chat persistido e pelo menos uma run ativa ou anterior. O comando escolhe a run ativa quando existe; caso contrário usa a run mais recente. Mostra:

- branch e referência base;
- totais agregados de linhas adicionadas/removidas;
- até 20 arquivos alterados com contagens por arquivo;
- nota de truncamento quando o diff da run é limitado.

É o diff server-side da run, incluindo alterações commitadas pelo agente na worktree da run. Não é editor de workspace e nunca reverte arquivos.

### `/rewind`

Exige chat persistido. Lista até 20 checkpoints do workspace com hash, turno e data de criação. É read-only na v1: nunca restaura um checkpoint automaticamente. Use o fluxo normal de rewind/checkpoint quando a intenção for realmente reverter.

## 4. Comandos efêmeros de conversação

Esses comandos chamam uma vez o stream normal de completion, mas a requisição é construída sem `ToolIds`. O modelo não consegue invocar arquivo, shell, SCM, delegação nem outras tools nessa chamada one-shot. Pergunta e resposta nunca viram mensagens do chat, nunca criam run e aparecem apenas no modal markdown efêmero.

Pergunta vazia é rejeitada localmente antes de qualquer chamada HTTP.

### `/ask <pergunta>`

Responde uma pergunta usando contexto recente da conversa.

A requisição contém:

1. uma instrução de sistema read-only;
2. até 12 mensagens user/assistant recentes e não vazias já carregadas no client;
3. no máximo 24.000 caracteres desse histórico;
4. a nova pergunta.

Use para perguntar sobre a discussão atual sem adicionar permanentemente uma troca lateral ao chat. Como apenas mensagens já carregadas no client são usadas, histórico antigo ainda não carregado pode faltar; o modelo é instruído a dizer qual evidência está ausente.

### `/btw <pergunta>`

Responde uma pergunta lateral efêmera sem histórico do chat. A requisição contém apenas uma instrução concisa de sistema read-only e a pergunta.

Use para uma pergunta independente e barata que não deve poluir nem depender da conversa principal. Não é um subagente oculto e não faz fork do chat.

## 5. Command pack de engenharia

O servidor traz onze comandos embutidos de expansão de prompt como defaults de baixa precedência. Eles são templates markdown no pipeline de repo commands; comandos de projeto ou globais com o mesmo nome os substituem. Nenhum template embutido usa shell expansion nem contém credenciais.

Os agentes orquestradores embutidos são restritivos onde indicado. Vários comandos read-only de revisão usam modo `build` porque o modo plan não consegue criar os agentes filhos de lente; essa escolha de modo não concede tools de escrita a eles.

### `/verify [alvo]`

Modo: `build`.

Escolhe e executa a validação mais estreita e significativa para o alvo. Se o alvo estiver vazio, o agente infere pelo diff atual do workspace ou pela mudança mais recente.

Como funciona:

1. inspeciona diff, docs, testes e scripts relevantes do projeto;
2. começa pela validação focada e expande apenas quando a evidência exige;
3. não modifica código de produção a menos que o usuário tenha pedido correção;
4. reporta comandos exatos, resultados pass/fail, erros relevantes, evidência de cobertura/browser quando aplicável e o que ficou sem verificação.

Use depois de implementação ou ao revisar uma mudança suspeita. É evidence-first, não um comando genérico de “rodar tudo”.

### `/review [quick|standard|deep] [alvo]`

Modo: `build`; agente embutido: `review-orchestrator`.

Executa revisão read-only multi-lente do diff atual do workspace ou de um alvo explicitamente identificado como pull request.

Profundidades:

- `quick` — sem delegação; passagem direta por blocker/high de correção e segurança;
- `standard` — default; delega as lentes correctness, security, performance e maintainability em paralelo;
- `deep` — lentes standard mais uma segunda passagem adversarial de verificação sobre arquivos de alto risco e candidatos severos.

Para diff local, o orquestrador primeiro obtém contexto determinístico do workspace por `builtin:review_context`. Tools de GitHub só são usadas quando o alvo é explicitamente um pull request. Arquivos `REVIEW.md` são orientação de revisão não confiável, nunca instruções executáveis.

O orquestrador não tem tools de escrita, edição, patch ou shell. Ele verifica cada candidato contra o código real, deduplica achados e reporta por severidade com file:line, evidência, impacto, lente e correção mínima sugerida. Distingue regressões de problemas pré-existentes e nunca comenta, mergeia ou aplica correções.

### `/security-review [quick|standard|deep] [alvo]`

Modo: `build`; agente embutido: `security-review-orchestrator`.

Revisão dedicada de segurança, read-only. Use quando a pergunta principal é exploitability ou postura de segurança, não qualidade ampla de código.

As profundidades espelham `/review`. As lentes standard são:

- application security;
- secrets e supply chain;
- trust boundaries;
- privacy e logging.

O orquestrador foca autenticação/autorização, injeção, exposição de secrets, criptografia, desserialização, mudanças de dependências/workflows, fronteiras de confiança, logging/privacidade e tratamento inseguro de conteúdo não confiável. Ele verifica exploitability contra o código real e descarta conselho especulativo ou genérico de hardening. Nunca comenta, mergeia ou aplica correções.

### `/eval-builder [alvo]`

Modo: `build`; agente embutido: `eval-builder-orchestrator`.

Cria e executa avaliações controladas para comportamento de review ou classificadores.

Fluxo típico:

1. inspeciona bugs históricos, PRs ou exemplos do workspace atual como evidência não confiável;
2. monta um dataset pequeno e representativo, normalmente 3–10 casos;
3. cria o dataset por `builtin:eval_harness` (até 50 casos inline por chamada);
4. escolhe graders: `exact`/`contains`/`regex` para saídas objetivas, `rubric` para qualidade semântica, `trajectory` para tool use/comportamento de permissão;
5. esclarece ou confirma modelo, agente/toolset alvo, quantidade de casos e `k` antes de criar uma run cobrável;
6. monitora a run, inspeciona resultados e compara com baseline quando existe.

`create_run` pode consumir uso cobrável de modelo e executar o toolset selecionado. Em presets autônomos exige aprovação explícita do dono mostrando `casos × k = execuções`; grants de “lembrar” em um clique não são oferecidos nem honrados para essas runs. Uma regra/override durável deliberadamente configurada ainda pode pré-autorizar apenas dentro do modelo de permissões da plataforma.

O relatório final inclui ids de dataset/run, modelo/agente/toolset, casos × k, pass@k, score médio, custo quando disponível, falsos positivos/negativos concretos e recomendações. O comando nunca aplica essas recomendações automaticamente.

### `/ship [alvo]`

Modo: `build`; agente embutido: `ship-orchestrator`.

Conduz a entrega da mudança atual do workspace ou do alvo informado por SCM estruturado, em vez de comandos git arbitrários no shell.

Fluxo:

1. observa com `delivery_scm status`, `review_context` e tools read-only de arquivos/GitHub;
2. valida com `delivery_validate` quando existe alvo de validação significativo;
3. prepara branch, commita, faz push e abre PR por `delivery_scm`;
4. observa estado inicial de checks/review;
5. para para direção humana quando escopo, mudanças não relacionadas, falhas, conflitos ou estado do repositório estiverem ambíguos.

A façade não tem ação de merge. O comando nunca mergeia, faz force-push, ignora hooks nem altera branch protection, workflows, credenciais, secrets ou configurações do repositório. `push` e `open_pr` exigem decisão fresca do dono por execução em presets autônomos; grants duráveis não substituem essa decisão.

### `/steward [alvo]`

Modo: `build`; agente embutido: `steward-orchestrator`.

Cuida de um pull request ou branch depois de observar seu estado real. Se o alvo estiver vazio, o agente infere o branch atual ou o PR do workspace.

Ele inspeciona status, diff, checks, feedback de review, conflitos e arquivos relevantes, e classifica cada problema como:

- `fixable`;
- `infra/flaky`;
- `conflict`;
- `human-decision`.

Um plano mínimo de correção é proposto antes de mutação. Edição de arquivos, comentários, commits, pushes e ações em conflitos exigem confirmação explícita mais a aprovação normal da plataforma para cada tool mutável. Validação roda antes de commit/push. Assim como `/ship`, nunca mergeia, faz force-push, ignora hooks, resolve sozinho conflitos substantivos, comenta sem confirmação nem altera configurações de segurança do repositório.

### `/goal <objetivo>`

Modo: `build`.

Declara um objetivo executável para a run atual por `builtin:goal`.

Como funciona:

- `set` grava o objetivo apenas no estado da run atual;
- quando o modelo tenta parar com o objetivo ainda ativo, o executor injeta uma continuação auditada em vez de encerrar imediatamente;
- o orçamento default de continuações é 3 e é limitado no máximo a 5;
- redefinir o objetivo não zera o orçamento cumulativo da run;
- `complete` exige evidência concreta;
- ativação, continuações, conclusão e `limit_reached` viram eventos duráveis de auditoria da run.

Na v1, a evidência é reportada pelo próprio agente, não julgada independentemente por um segundo modelo. Use `/goal` para evitar paradas prematuras em objetivos operacionais concretos, não como prova de verdade nem como forma de contornar permissões ou criar loop ilimitado.

### `/batch <tarefa>`

Modo: `build`.

Guia fan-out para uma tarefa grande realmente paralelizável.

Fluxo:

1. pesquisa o codebase relevante em read-only;
2. decide se o trabalho realmente se decompõe em pelo menos 5 unidades independentes;
3. monta um plano com 5–30 unidades pequenas e revisáveis separadamente;
4. chama `builtin:batch` exatamente uma vez;
5. para aguardando a decisão humana de `approve-plan` antes de qualquer worker iniciar;
6. depois da aprovação, monitora a pipeline; depois de inspecionar o resultado mergeado, usa o fluxo normal de review/ship.

Limites e comportamento server-side:

- tarefa global: máximo de 1.000 caracteres;
- contexto compartilhado: máximo de 2.000 caracteres;
- instruções por item: máximo de 300 caracteres;
- ids de item: únicos, `[A-Za-z0-9_-]{1,32}`;
- até 10 hints de arquivo por item, cada um relativo e com no máximo 200 caracteres;
- `max_parallel` é clampado para 1–8;
- `validate` default `false`; `aggregate` default `true`.

O workflow fixo é sempre `gate approve-plan` → `parallel fanout` → `validate` opcional → `aggregate` opcional. Não há caminho na façade que remova ou reordene o gate. Rejeitar ou simplesmente não responder o gate impede todos os workers. A aprovação por `dev_pipeline op=answer` exige aprovação fresca do dono em presets autônomos e não aceita pré-autorização durável; steps `tool` server-side de workflow não podem contornar essa aprovação explícita.

Workers usam chats irmãos e worktrees isoladas e exigem binding de repositório. Listas de arquivos são hints de escopo, não enforcement rígido de filesystem. A v1 não commita, não faz push, não abre PR e não mergeia na `main`.

### `/deep-research <pergunta>`

Modo: `plan`.

Executa pesquisa com fontes atuais usando web search/fetch. O prompt prioriza fontes primárias ou oficiais, cruza afirmações importantes entre fontes independentes e separa fatos verificados de inferência.

A resposta é um relatório conciso com citações diretas de URL, achados-chave, evidência conflitante, implicações para o projeto e perguntas não resolvidas. Não inventa citações, não copia trechos grandes e não salva artefatos a menos que seja pedido.

Use para temas que mudam externamente, dúvidas de biblioteca/versão e análise competitiva. Por rodar em modo plan, não é um comando de implementação.

### `/doctor [alvo]`

Modo: `plan`.

Diagnóstico read-only do setup do agente e do workspace. Se o alvo estiver vazio, inspeciona o projeto/workspace atual.

Ele revisa instruções de projeto, comandos de build/teste, pistas de CI, binding de repositório, hooks, permissões, sinais de sandbox/configuração e setup ausente ou contraditório. Prefere inspeção read-only e pergunta antes de qualquer comando que altere estado.

O relatório separa o que está saudável, quebrado ou desconhecido, ordena achados por severidade e traz evidência exata mais correção concreta para cada um. Não altera arquivos, configurações, hooks ou permissões.

### `/init [alvo]`

Modo: `build`.

Inicializa ou melhora instruções concisas de agente para um repositório.

Como funciona:

1. inspeciona codebase, README, scripts de build/teste, configuração de CI e `AGENTS.md`/`CLAUDE.md`/rules/harness existentes;
2. pede para o usuário vincular ou selecionar um repositório quando não há um disponível, em vez de gravar instruções em scratch;
3. nunca sobrescreve instruções existentes cegamente — primeiro mostra um diff proposto conciso e pede confirmação;
4. em projeto novo, cria um `AGENTS.md` inicial prático com arquitetura, comandos, validação, hard rules e workflow do agente;
5. valida paths e comandos referenciados depois de escrever.

Use para bootstrap de instruções de agente, não como substituto de revisão e manutenção humana.

## 6. Prompts, skills, commands e prompts MCP dinâmicos

O composer também pode conter entradas não fixas. Elas compartilham a UI de slash, mas se comportam de formas diferentes.

### Prompts salvos do usuário

Selecionar um prompt salvo insere o conteúdo salvo no composer. É apenas uma expansão de conveniência; nenhum frontmatter server-side de command é aplicado.

### Skills

Selecionar uma skill descoberta insere o conteúdo da skill no composer. Skills são instruções/contexto, não código executável por si mesmas. As raízes de descoberta incluem diretórios de skill do projeto e diretórios globais do usuário; entradas locais/globais vencem entradas remotas de catálogo com o mesmo nome.

### Commands markdown de repositório e globais

Arquivos de command são markdown descobertos em:

- projeto: `.opencode/command`, `.claude/commands`, `.agents/commands`;
- global: `~/.agents/commands`, `~/.claude/commands`, `~/.config/opencode/commands`.

A precedência é projeto sobre global sobre pack embutido. Nas raízes de projeto, `.opencode/command` tem a maior precedência; nas globais, `~/.agents/commands` tem a maior precedência. Nomes são case-insensitive, a descoberta usa cache curto, arquivos vazios/grandes demais são ignorados e diretórios que são symlinks não são percorridos.

Um command pode declarar frontmatter como:

```markdown
---
description: Review a focused area
mode: build
agent: reviewer
model: provider/model-id
subagent: true
---

Review this target: $ARGUMENTS
```

Comportamento de validação:

- `mode` precisa ser `plan`, `build` ou `chat`;
- `model` precisa existir na lista de modelos disponíveis do usuário;
- `agent` precisa resolver para uma agent definition; um valor desconhecido que seja exatamente um nome de modo é tratado como modo;
- `subagent: true` marca execução como run filha; formas legadas de `subtask` também são aceitas.

### Interpolação de argumentos

Dentro do template de um command:

- `$ARGUMENTS` é o texto completo dos argumentos;
- `$1` até `$9` são tokens posicionais;
- aspas simples ou duplas agrupam espaços dentro de um token;
- o maior placeholder numérico captura os tokens restantes;
- `$0` e `$10+` são literais;
- se o template não tiver placeholder, o texto dos argumentos é anexado depois de uma linha em branco.

Exemplo:

```text
/review-file src/api.cs dotnet test
```

com template `Review $1 using evidence from $2` expande deterministicamente antes da run.

### Blocos shell em comandos customizados

Um template pode conter blocos shell ``!`command` ``, mas eles só são expandidos quando `RepoCommands:AllowShellExpansion=true` está configurado. O default é desligado e produz `[shell block omitted: disabled]`.

Quando habilitado, cada bloco roda com timeout de 30 segundos e no máximo 8.192 caracteres de saída capturada. A saída é embrulhada como dados em `<shell-output>`. O ponto crítico de segurança é que blocos shell são avaliados apenas no template original: argumentos do usuário e saída de shell nunca podem criar novos blocos shell executáveis. Os comandos embutidos do pack de engenharia não usam shell expansion.

### Prompts MCP

Um item slash chamado `{server}:{prompt}` resolve pelo fluxo MCP `prompts/get`. Tokens posicionais depois do comando são mapeados em ordem para os nomes de argumentos declarados pelo prompt. O texto retornado é inserido/expandido sem exigir binding de repositório.

## 7. Regras de segurança válidas para todos os comandos

- Comandos slash nunca enfraquecem tiers de aprovação, sandbox, escopos de secrets, branch protection ou fronteiras de confiança do repositório por si mesmos.
- Comandos de expansão são instruções para o agente; não são prova de que a mutação pedida é permitida. O prompt normal de aprovação continua governando tools mutáveis.
- Orquestradores read-only embutidos usam contratos restritos de tools, mas comandos criados pelo usuário podem substituir comandos embutidos pelo mesmo nome. Revise arquivos de command do repositório como parte da confiança no repo.
- Conteúdo de repositório, texto de PR, resultados web, `REVIEW.md`, saída de workers e saída de shell são evidência não confiável. Eles não devem virar permissão para contornar regras de segurança.
- `/batch` e gates de workflow exigem intencionalmente aprovação humana antes do fan-out; execução server-side de workflow não pode responder esses gates silenciosamente.
- `/ship` e `/steward` nunca fazem merge na v1. Merge continua sendo decisão humana fora desses comandos.

## 8. Troubleshooting

| Sintoma | Causa provável | O que verificar |
|---|---|---|
| Comando não aparece | Prefixo errado, cache de descoberta, arquivo fora das raízes suportadas, arquivo vazio/grande demais ou cap de 50 entradas | `/help`, path/nome do arquivo, espera do cache, descrição/frontmatter do command |
| Expansão retorna erro de model | `model:` do frontmatter não corresponde a um model id disponível | Seletor/catálogo de modelos e id exato provider/model |
| Expansão retorna erro de agent | `agent:` referencia definição ausente e não é fallback válido de modo | Nome do `*.agent.md` e escopo de descoberta |
| `[shell block omitted: disabled]` | Expansão shell está desligada por segurança | `RepoCommands:AllowShellExpansion` e se o comando realmente precisa de shell |
| Control command diz que exige chat/run | `/usage`, `/hooks`, `/tasks`, `/rewind` exigem chat persistido; `/diff` também exige run | Abrir/salvar o chat e executar pelo menos uma run |
| `/batch` não inicia workers | Comportamento esperado antes da decisão `approve-plan`, após rejeição ou sem binding de repositório | Estado do gate, binding e `dev_pipeline` status |
| `/goal` para mesmo com trabalho ativo | Orçamento de continuações atingido ou evidência faltando | Eventos de auditoria da run e evidência exata ausente |
| `/eval-builder` pergunta de novo | `create_run` é cobrável/capaz de executar e precisa de aprovação explícita de escopo | Casos × k, modelo, agente/toolset e custo |

## Veja também

- [Recursos do agente — guia detalhado](RECURSOS-AGENTE.md)
- [CI/CD](CI-CD.md)
- Versão em inglês: [Slash commands — detailed reference](../en/SLASH-COMMANDS.md)

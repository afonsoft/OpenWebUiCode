# SPEC — Matriz chaos/resume de runs agentic

Status: Implemented (merge #1138)
Criada: 2026-12-27

## Contexto e problema

O runtime agentic já implementa recovery estrutural por fatos duráveis
(SPECs arquivadas: run-state, recovery pré-execução, recovery de outputs,
approval gate recovery, compaction, run facts). Porém a cobertura de
chaos está dispersa: cada fatia testou o seu próprio restart. Não existe
uma matriz consolidada que prove, fronteira a fronteira, o que acontece
quando o processo morre em cada ponto do pipeline — e documente o
comportamento esperado de cada célula.

Esta fatia entrega a matriz chaos/resume executável: cenários de morte
do processo (simulada por abandono de executor + nova instância sobre a
mesma base, padrão já usado nos testes de recovery) em cada fronteira de
persistência, com asserção do comportamento de resume exigido.

## Escopo

Dentro:
1. Inventário das fronteiras de persistência do pipeline (já documentado
   nas SPECs de run facts): step boundary, pré-execução de tool,
   pós-resultado, gate aberto, compaction aplicada, output truncado.
2. Matriz executável em `tests/OpenWebUI.Api.Tests/ChaosResumeMatrixTests.cs`:
   para cada célula (fronteira × tipo de falha), o comportamento exigido —
   retomada exata, continuação honesta, ou falha terminal sem corrupção.
3. Invariantes transversais pinadas em todas as células:
   - nenhuma tool call executa duas vezes o mesmo efeito persistido;
   - nenhum evento durável é reescrito (append-only, seq monotônica);
   - a run nunca fica em estado `running` zumbi após resume — ou retoma
     ou transiciona para terminal com motivo;
   - approval gates abertos reaparecem exatamente uma vez após restart.
4. Documentação da matriz em `docs/{pt,en}/architecture/chaos-resume-matrix.md`.

Fora de escopo: kill real de processo em infra compartilhada (a simulação
por re-instanciação do executor sobre a mesma base é o mecanismo canônico
já validado nas SPECs de recovery); teams/worktrees distribuídos (fase
posterior, depende de out-of-process execution).

## Requisitos

- RF-001: cada fronteira de persistência tem pelo menos uma célula de teste
  com morte simulada e asserção do comportamento de resume.
- RF-002: as invariantes transversais são assertadas dentro de cada célula
  (não como teste separado abstrato).
- RF-003: células cujo comportamento exigido é falha terminal pinam que o
  motivo é honesto (erro estrutural, nunca silêncio ou alucinação de estado).
- RF-004: a documentação bilíngue lista cada célula com seu comportamento
  exigido e o teste que a pina.

## Critérios de aceite

- AC-1: suíte `ChaosResumeMatrixTests` verde cobrindo no mínimo as
  fronteiras: pré-step, pré-execução de tool, pós-tool-result, gate aberto,
  output truncado continuado.
- AC-2: zero dupla-execução observada em qualquer célula.
- AC-3: docs parity checker verde com a matriz documentada em pt/en.

## Tarefas

- [x] T1: SPEC e inventário das fronteiras.
- [x] T2: células red-first da matriz (testes que falham se o resume violar
  as invariantes).
- [x] T3: implementação mínima caso alguma célula exponha gap real de
  resume (espera-se que a maioria já passe pela cobertura das SPECs
  anteriores — gaps viram findings documentados).
- [x] T4: documentação bilíngue da matriz.
- [x] T5: validação completa e PR.

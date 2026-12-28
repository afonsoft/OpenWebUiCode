# Matriz chaos/resume de runs agentic


> 🇺🇸 [English version](../../en/architecture/chaos-resume-matrix.md)
Matriz executável de morte do processo em cada fronteira de persistência do
pipeline agentic. Cada célula é pinada por teste em
`tests/OpenWebUI.Api.Tests/ChaosResumeMatrixTests.cs` e carrega as
invariantes transversais: **exactly-once** de efeitos, **append-only** dos
eventos duráveis, **ausência de zumbi** (a run nunca permanece `running`
após o sweep — retoma para terminal ou falha com motivo estrutural).

A morte é simulada pelo mecanismo canônico já validado nas SPECs de
recovery: run semeada com dono inexistente e heartbeat velho +
re-instanciação do executor sobre a mesma base (sweep explícito de órfãs).

## Células

| # | Fronteira da morte | Comportamento exigido | Teste |
|---|---|---|---|
| 1 | Pós-resultado parcial (call irmã órfã) | Zero re-execução de efeito já persistido; órfã liquidada com resultado sintético `interrupted`; run conclui. | `Celula_MortePosResultadoParcial_ZeroReexecucao` |
| 2 | Pré-execução com aprovação durável | Exactly-once da execução aprovada (1 hit ao servidor, nunca 2); run conclui. | `Celula_MortePreExecucaoAprovada_ExactlyOnce` |
| 3 | Pré-execução com negação durável | Zero execução de efeito; resultado honesto de bloqueio; término `completed`. | `Celula_MortePreExecucaoNegada_ZeroExecucao` |
| 4 | Qualquer fronteira (invariante zumbi) | Run morta nunca permanece `running`/`queued` após sweep; transição terminal `run_state` com ator/razão estruturais. | `Celula_Zumbi_RunMortaNaoPermaneceRunning` |

## Invariantes transversais (assertadas dentro de cada célula)

1. **Append-only**: eventos semeados antes da morte permanecem
   byte-idênticos após o resume; seqs estritamente crescentes sem duplicata.
2. **Exactly-once**: nenhum efeito de tool persistido é re-executado;
   calls aprovadas executam exatamente uma vez; calls negadas nunca.
3. **Honestidade terminal**: o motivo do término é estrutural
   (`run_state` com `to`/`actor`/`reason`) — nunca silêncio ou estado
   inventado.

## Fora de escopo desta matriz

- Kill real de processo em infra compartilhada — a simulação por
  re-instanciação é o mecanismo canônico das SPECs de recovery.
- Teams/worktrees distribuídos — dependem de execução fora de processo,
  fase posterior.

Cobertura complementar existente: `RunRecoveryTests` (snapshot/orphans/
approval re-ask), `ApprovalGateRecoveryTests` (projeção conservadora de
gates), `TransportOutputRecoveryTests` (outputs de transporte).

# Agentic run chaos/resume matrix


> 🇧🇷 [Versão em português](../../pt/architecture/chaos-resume-matrix.md)
Executable matrix of process death at each persistence boundary of the
agentic pipeline. Every cell is pinned by a test in
`tests/OpenWebUI.Api.Tests/ChaosResumeMatrixTests.cs` and carries the
cross-cutting invariants: **exactly-once** effects, **append-only**
durable events, **no zombies** (a run never stays `running` after the
sweep — it resumes to a terminal state or fails with a structural reason).

Death is simulated by the canonical mechanism already validated in the
recovery SPECs: a run seeded with a nonexistent owner and a stale
heartbeat plus executor re-instantiation over the same database
(explicit orphan sweep).

## Cells

| # | Death boundary | Required behavior | Test |
|---|---|---|---|
| 1 | After partial result (orphan sibling call) | Zero re-execution of any persisted effect; the orphan is settled with a synthetic `interrupted` result; the run completes. | `Celula_MortePosResultadoParcial_ZeroReexecucao` |
| 2 | Pre-execution with durable approval | Exactly-once execution of the approved call (1 server hit, never 2); the run completes. | `Celula_MortePreExecucaoAprovada_ExactlyOnce` |
| 3 | Pre-execution with durable denial | Zero effect execution; honest denial result; `completed` terminal state. | `Celula_MortePreExecucaoNegada_ZeroExecucao` |
| 4 | Any boundary (zombie invariant) | A dead run never stays `running`/`queued` after the sweep; terminal `run_state` transition with structural actor/reason. | `Celula_Zumbi_RunMortaNaoPermaneceRunning` |

## Cross-cutting invariants (asserted inside every cell)

1. **Append-only**: events seeded before the death remain byte-identical
   after the resume; seqs strictly increasing with no duplicates.
2. **Exactly-once**: no persisted tool effect is re-executed; approved
   calls execute exactly once; denied calls never execute.
3. **Terminal honesty**: the termination reason is structural
   (`run_state` with `to`/`actor`/`reason`) — never silence or invented
   state.

## Out of scope for this matrix

- Real process kills on shared infrastructure — re-instantiation
  simulation is the canonical mechanism of the recovery SPECs.
- Distributed teams/worktrees — depend on out-of-process execution, a
  later phase.

Complementary existing coverage: `RunRecoveryTests` (snapshot/orphans/
approval re-ask), `ApprovalGateRecoveryTests` (conservative gate
projection), `TransportOutputRecoveryTests` (transport outputs).

# AI-Driven Development (ADD)

> 🇧🇷 [Versão em português](../pt/AI-DRIVEN-DEVELOPMENT.md)

## What it is

**ADD** is this repository's execution model: **AI agents execute the development lifecycle end to end** — context → plan → branch → implementation → tests → PR → feedback correction — while **humans direct and approve**.

Relationship with **SDD** (Spec-Driven Development):

- **SDD is the methodology** — SPECs in `.specs/` are the governing source of truth: they define *what* and *why* before any line of code.
- **ADD is the operating model** — *who* executes the SPEC is the agent. The SPEC is the contract; the agent is the executor.

In other words: the project uses **SDD for specification, ADD for execution** — the operational focus is the agent, not human labor.

## Roles

| Actor | Responsibility |
|---|---|
| **Human** | Writes/approves SPECs, reviews PRs, approves merges, defines direction and priority |
| **Agent** | Loads harness → execution plan → `feature/{Agent}-*` branch → code + tests → `build → test` → PR → responds to review |
| **CI (objective gates)** | Replaces repetitive manual verification: `Gate / CI` (admission-verdict), `pr-test-policy`, `env-drift`, `gitleaks`, coverage ratchet |

## ADD lifecycle

```
Approved SPEC (human)
  → agent reads SPEC + harness (CLAUDE.md, rules, memory)
  → plan → branch → implementation → tests
  → local gates (build, test, drift checks)
  → PR → CI gates (Gate/CI, test-policy, security-scan)
  → human review → merge (human)
  → SPEC archived in docs/specs/
```

## Where each piece lives

| Path | Role in ADD |
|---|---|
| `.specs/` | Active SPECs — the contract the agent executes (SDD side) |
| `docs/specs/` | Delivered SPECs (archive, decision history) |
| `CLAUDE.md` | Agent entry point — stack, commands, hard/soft rules |
| `.claude/` | Agent harness: `rules/`, `agents/`, `skills/`, `memory/`, `CONTEXT.md`, `RULES.md` |
| `.devin/` | `blueprint.yaml` (reproducible agent environment) + installed skills |
| `.github/` | Gates that make autonomous execution safe (workflows, ISSUE_TEMPLATE, dependabot) |
| `tests/` | Safety net — `pr-test-policy` requires tests when `src/*.cs` changes |

## Principles

1. **Humans direct, agents execute** — SPEC approval and merge are human gates; everything else belongs to the agent.
2. **The SPEC governs** — the agent does not improvise outside the approved scope; contract divergence is documented in the SPEC.
3. **Objective gates > manual review** — whatever CI can verify (tests, secrets, drift, coverage) it verifies; human review focuses on architecture and intent.
4. **Context as code** — the harness (`.claude/`, `CLAUDE.md`, memory) is versioned and evolves as part of the product; a new agent should be able to operate the repo by reading the harness alone.
5. **Full auditability** — agent-named branch (`feature/{Agent}-{YYYYMMDD}-{slug}`), commits with co-authorship, SPEC archived in `docs/specs/`.

## References

- [`.specs/`](../../.specs/) — active SPECs · [`docs/specs/`](../specs/) — delivered
- [`CLAUDE.md`](../../CLAUDE.md) — agent entry point and rules
- [`.claude/`](../../.claude/) — harness (rules, skills, memory)
- [`SYSTEM-OVERVIEW.md`](./SYSTEM-OVERVIEW.md) — system documentation

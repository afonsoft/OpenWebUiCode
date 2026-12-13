# Test Plan — Repository Wiki/Context v1

Source of truth: `.specs/SPEC-20261212-repo-wiki.md`.

## Scope

Covered:

- RF-001/RF-002/RF-003: prompt-time repository context chain, DeepWiki privacy, cache, timeout and public/private visibility rules.
- RF-004/RF-005/RF-007: organizational wiki persistence, pending suggestions, admin approval/rejection, lexical retrieval and prompt budgets.
- RF-006: persistent bootstrap markers, bounded source collection, model-role generation and pending-only output.
- RF-008: compact repository memory/wiki file index and removal of bulk memory injection.
- RF-009/RF-010/RF-011: repository-scoped automatic memories, `memory_learn`, retention and KnowledgeNotes filtering.
- RF-012/RF-013: `repo_wiki` builtin behavior/risk tiers and REST authorization/contracts.
- RF-014/RF-015: minimal `/customize/wiki` UI, admin feature toggles and master/deepwiki flags.

Explicitly out of scope for v1: embeddings/vector retrieval, backlinks, page hierarchy, revision diff/history UI, automatic publication, automatic promotion of personal memories into organizational wiki, automatic commits to `.agents/wiki`/`.claude/wiki`, and real external DeepWiki network calls in tests.

## Layer strategy

- Unit/integration (NUnit + EF Core SQLite): business rules, migrations-backed entities, retrieval, approval transaction, bootstrap service, feature flags, visibility helper and prompt contributors.
- API integration (`WebApplicationFactory`): authenticated user/admin endpoints, access control, duplicate pending conflict, refresh deduplication and feature-off behavior.
- Client validation: Blazor build plus CSS/accessibility/i18n drift guards.
- Exploratory/browser validation: `/customize/wiki` rendering and interaction after the automated gate; no real DeepWiki or paid provider dependency.

## Traceability matrix

| Requirement | Automated evidence |
| --- | --- |
| RF-001, RF-002, RF-003 | `RepoWikiContextTests`, `GitHubWorkspaceTests.RepoVisibility_*` |
| RF-004, RF-005, RF-007 | `RepoWikiTests` persistence/approval/validation/retrieval tests |
| RF-006 | `MaintenanceServicesTests.RepoWikiBootstrap_*` |
| RF-008 | `RepoWikiContextTests` file-index tests and `SkillDiscoveryTests.LoadProjectInstructions_HarnessSemDespejarMemorias` |
| RF-009 | `MaintenanceServicesTests` memsync scope/retention tests |
| RF-010 | `MaintenanceServicesTests.MemoryLearn_*` scoped/no-binding tests |
| RF-011 | `CustomizeEndpointsTests` and knowledge contributor tests |
| RF-012 | `RepoWikiTests.RepoWikiTool_*`, `BuiltinToolsTests.Risk_RepoWiki_*` |
| RF-013 | `RepoWikiEndpointsTests` |
| RF-014 | `CustomizePageTests.WikiTab_*`, Blazor build, client drift guards and browser validation |
| RF-015 | `RepoWikiContextTests.RepoContext_MasterDesligada_*`, `RepoWikiEndpointsTests` config/master-off tests |

## Risk-first cases

1. Private or unknown-visibility repository must never call external DeepWiki.
2. User prompt text must never be sent to DeepWiki.
3. Bootstrap suggestions must not become published pages automatically.
4. Personal memories must not be used automatically as organizational wiki sources.
5. Cross-repository memory/wiki retrieval must not leak content.
6. Master feature flag off must produce no external/LLM cost or prompt injection.
7. Invalid slugs/oversized inputs must be rejected explicitly.

## Validation commands

```bash
dotnet build OpenWebUI.slnx --configuration Release --no-restore
dotnet test OpenWebUI.slnx --configuration Release --collect:"XPlat Code Coverage" --settings coverlet.runsettings
python3 tools/check-css-classes.py
python3 tools/check-form-a11y.py
python3 tools/check-i18n-parity.py
python3 tools/check-spec-status.py
dotnet ef migrations has-pending-model-changes --project src/OpenWebUI.Infrastructure --startup-project src/OpenWebUI.Api
```

Coverage target: repository baseline gates (`.ci/coverage-baseline.txt`, `.ci/coverage-branch-baseline.txt`) and at least 80% line coverage where the project gate measures it.

## Execution evidence — 2026-12-13

- Release build: PASS, 0 warnings / 0 errors.
- API tests: PASS, 3698 passed / 8 skipped / 0 failed.
- Client tests: PASS, 185 passed / 0 failed.
- Combined: 3883 passed / 3891 total, 8 skipped, 0 failed.
- Coverage gate XML: 90.03% line, 78.01% branch (within the repository baseline tolerance documented in CI: 90.08/78.03 ±0.05).
- Drift guards: PASS (`check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py`, `check-spec-status.py`); env drift: PASS.
- EF migration validation: PASS (`has-pending-model-changes` reported no model drift).
- Browser validation of `/customize/wiki`: PASS for repository load, page open/content, approve, reject, empty pending state and moderation without a manually typed repo; no application error was shown after the final regression fix.
- Secret scan of added diff lines: PASS, no high-confidence secret material or exact environment secret values.

```text
VERIFICATION REPORT
==================

Build:     PASS
Types:     PASS (0 errors)
Lint:      PASS (0 warnings)
Tests:     PASS (3883/3891 passed, 8 skipped, 90.03% line / 78.01% branch coverage)
Security:  PASS (0 issues)
Diff:      65 files changed

Overall:   READY for PR

Issues to Fix:
1. Nenhum bloqueador.
```

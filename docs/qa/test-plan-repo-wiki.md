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

## Security review follow-up evidence — 2026-12-13

Scope: post-merge Devin Review findings on PR #874.

- Verified-binding provenance: red-first coverage showed unverified/custom `clone_url` bindings reaching wiki/DeepWiki paths; production now persists `WorkspaceRepoBinding.IsRepoVerified`, verifies only the canonical GitHub clone URL for the slug, treats custom sources as workspace-only evidence, and fails closed for legacy/custom bindings in access, prompt context, `repo_wiki` and bootstrap.
- Bootstrap provider isolation: red-first coverage showed the requester provider being selected for another user's checkout; production now resolves the `memory` role/model and provider completion as the owner of the workspace actually being read.
- Symlink/reparse-point traversal: red-first coverage exposed ancestor symlink escapes in the curated index and a root-symlink escape in repo orientation; production now rejects reparse points ancestor-wise in the index/bootstrap sources and refuses symlinked workspace roots in orientation.
- DeepWiki visibility freshness: red-first coverage showed a cache miss after a public→private transition reaching transport; production now revalidates GitHub visibility before any new external DeepWiki query and fails closed on error/timeout without propagating the internal timeout into the prompt pipeline.
- Additional validation coverage covers missing user identity/revalidation, invalid repository slugs, invalid/corrupted stored bindings, invalid `repo_wiki` input, refresh queueing and wiki non-publication.
- Shared-checkout push diversion: red-first coverage showed an inherited repository binding still allowing `scm_loop push` into a local attacker remote; production now fetches custom clone sources without re-recording the shared checkout `origin` and refuses bound pushes unless `origin` is the canonical GitHub clone URL for the effective binding's slug.

Final local validation for branch `fix/repo-wiki-review-security`:

- Release build: PASS, 0 warnings / 0 errors.
- API tests: PASS, 3721 passed / 8 skipped / 0 failed.
- Client tests: PASS, 185 passed / 0 failed.
- Combined: 3906 passed / 3914 total, 8 skipped, 0 failed.
- Coverage gate XML: 90.04% line, 78.08% branch. Effective CI gates are 90.04%/78.04% (baselines 90.09/78.09 with ±0.05 tolerance): PASS.
- Drift guards: PASS (`check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py`, `check-spec-status.py`); env drift: PASS; whitespace diff check: PASS.
- EF migration validation: PASS (`has-pending-model-changes` reported no model drift).
- Dependency vulnerability scan: PASS (`dotnet list OpenWebUI.slnx package --vulnerable --include-transitive`, no vulnerable packages in any project).
- Secret scan of added diff lines: PASS, no high-confidence secret material or exact environment secret values.

```text
VERIFICATION REPORT
==================

Build:     PASS
Types:     PASS (0 errors)
Lint:      PASS (0 warnings)
Tests:     PASS (3906/3914 passed, 8 skipped, 90.04% line / 78.08% branch coverage)
Security:  PASS (0 issues)
Diff:      21 files changed

Overall:   READY for PR

Issues to Fix:
1. Nenhum bloqueador.
```

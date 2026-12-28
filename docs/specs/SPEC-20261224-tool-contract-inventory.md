# SPEC-20261224-tool-contract-inventory

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `tool-contract-inventory` |
| Type | `Infra / Refactor` |
| Stack | `.NET 10 / ASP.NET Core / NUnit` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798123600-tool-contract-inventory` |
| Ticket | `spec-01-unified-tool-runtime` RF-005/RF-013; `spec-05` Phase 1 deliverable 9 |
| Status | `Done` |

## 1. User Story

**As a** maintainer of the OpenWebUiCode agent runtime
**I want** one executable contract inventory covering every registered builtin tool
**So that** schema drift, invalid provider-facing metadata, inconsistent approval tiers, and missing runtime contract coverage are caught before tools are exposed to models.

**Problem context:**
`spec-01-unified-tool-runtime` RF-013 requires a contract test that enumerates every registered builtin tool and asserts schema validity, tier presence, output policy presence, and error taxonomy coverage. The runtime already has central argument validation, output bounding, error taxonomy, and synthetic provider specs, but there is no single inventory proving that every production-registered builtin participates correctly. Individual tools are registered through ASP.NET Core DI, so a partial hand-written list would drift.

This slice is intentionally small: it proves the existing contract surface and minimally repairs metadata/schema drift it exposes. It does not redesign the tool runtime or migrate tools to a new result type.

## 2. Scope

**In scope:**

- Production-DI inventory of all enabled `IBuiltinChatTool` implementations.
- Contract assertions for unique stable names, provider-safe synthetic function names, nonempty descriptions, parseable object schemas, and coherent `required`/`properties` shape.
- Contract assertions for declared approval tier, `RequiresApproval` consistency, synthetic spec round-trip through `BuiltinToolRegistry.ToSyntheticTool`, and `ToolApprovalPolicy` tier resolution.
- Contract assertions that schemas remain locally validatable by the existing `ToolSchemaValidator` subset and that malformed schemas do not silently bypass validation.
- Contract assertions that the central output-policy/error-taxonomy path is available for builtins without changing output text, caps, handles, or per-tool behavior.
- Minimal production metadata/schema corrections only when the inventory exposes contract drift.
- Focused NUnit coverage and bilingual operational documentation if user/operator-facing contract expectations change.

**Out of scope:**

- Full `AgentToolResult` migration or replacement of `BuiltinToolResult`.
- Changing tool behavior, approval decisions, output caps, recovery handles, provider protocols, UI, migrations, workflows/CI, environment variables, sandbox/outposts/remote execution, PTY streaming, or public REST endpoints.
- Executing every tool with real side effects or external services.
- Canonical execution context fields beyond the already delivered invocation identity.
- MCP/HTTP/Python transport schema inventory beyond verifying the builtin-specific boundary.

## 3. Technical Context

**Where the change happens:**

- `tests/OpenWebUI.Api.Tests/` — production-DI contract inventory tests.
- `src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolRegistry.cs` — synthetic spec round-trip under test.
- `src/OpenWebUI.Infrastructure/ChatTools/ToolApprovalPolicy.cs` — tier resolution under test.
- `src/OpenWebUI.Infrastructure/ChatTools/ToolSchemaValidator.cs` and `ToolArgumentSchemaGate.cs` — validation boundary under test.
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs` — central output/error boundary under test.
- Individual `src/OpenWebUI.Infrastructure/ChatTools/Tools/*.cs` only for minimal schema/metadata drift fixes exposed by the inventory.

**Files to read before implementing:**

- `docs/sdd/specs/spec-01-unified-tool-runtime.md` RF-005/RF-013
- `docs/specs/SPEC-20261223-tool-arguments-schema-validation.md`
- `docs/specs/SPEC-20261223-tool-error-taxonomy.md`
- `docs/specs/SPEC-20261224-output-handle-ownership.md`
- `src/OpenWebUI.Api/Program.cs` builtin DI registrations
- `src/OpenWebUI.Infrastructure/ChatTools/IBuiltinChatTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolRegistry.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolApprovalPolicy.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ToolSchemaValidator.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- existing WebApplicationFactory test infrastructure in `tests/OpenWebUI.Api.Tests/TestInfra.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261224-tool-contract-inventory.md
tests/OpenWebUI.Api.Tests/ToolContractInventoryTests.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/*.cs       # only if inventory exposes drift
docs/pt/ADE-HARNESS.md                                  # only if operator contract docs are incomplete
docs/en/ADE-HARNESS.md                                  # only if operator contract docs are incomplete
```

## 4. Requirements

### RF-001 — Production inventory

- **Description:** the contract suite enumerates the actual production DI registrations, not a hand-maintained partial list.
- **Rules:** inventory uses the application service provider or an equivalent production registration source; at least one builtin is present; names are unique case-insensitively; disabled built-ins are not required to appear; test failure messages name every offending tool.
- **Input → Output:** production service registrations → complete active builtin inventory.

### RF-002 — Provider-facing schema contract

- **Description:** every builtin exposes valid provider-facing metadata.
- **Rules:** `Name` is nonempty lowercase snake_case compatible with OpenAI function names after the `builtin_` prefix; `Description` is nonempty and bounded; `ParametersJson` parses as a JSON object; when `type` is present it is `object`; `properties` when present is an object; every `required` entry is a string; synthetic specs parse and preserve `type=function`, `function.name`, description, and parameters.
- **Input → Output:** registered builtin → valid synthetic provider tool spec.

### RF-003 — Approval tier contract

- **Description:** every builtin has explicit coherent approval metadata.
- **Rules:** tier is one of the defined enum values; `RequiresApproval` is false exactly for `ApprovalTier.Read` and true otherwise; a synthetic registry tool resolves through `ToolApprovalPolicy.TierOf` to the declared tier; unknown/unregistered names still fall back fail-closed to `Exec`; `SafeInParallel` remains declarative and is not used as evidence of read-only behavior.
- **Input → Output:** builtin metadata → deterministic approval tier and mutability classification.

### RF-004 — Local schema validation coverage

- **Description:** builtin schemas are inside the locally supported validation subset or explicitly diagnosed.
- **Rules:** schema malformedness is not allowed to silently disable validation; for each builtin, a schema-structure probe verifies the validator can consume the parameters object; unsupported-but-well-formed JSON Schema features may remain only when the existing validator intentionally ignores them, and the inventory documents that limitation without executing the tool; `{}` is not fabricated as valid input for tools with required fields.
- **Input → Output:** builtin schema → validation coverage classification (`validated` or explicitly unsupported).

### RF-005 — Central output/error contract coverage

- **Description:** the inventory proves builtins execute behind the centralized output/error boundary without executing side-effecting tools.
- **Rules:** production DI can construct `ToolExecutor` with the output-policy service when available; a controlled fake builtin proves large output is bounded with structured metadata and an error code is projected using safe taxonomy shape; the test does not weaken existing per-tool accounting or caps.
- **Input → Output:** controlled builtin execution → bounded output/error metadata proving the shared boundary.

### RF-006 — Drift repair boundary

- **Description:** contract failures are fixed at the narrowest responsible layer.
- **Rules:** malformed JSON schemas, wrong required shapes, missing descriptions, or incorrect synthetic metadata are repaired minimally; behavior-changing fixes are out of scope and must become a follow-up SPEC rather than being hidden in this inventory slice.
- **Input → Output:** exposed drift → minimal metadata/schema correction or explicit follow-up.

## 5. API Contract

No public REST endpoint or SSE event contract changes. Internal synthetic tool specs must retain the existing shape:

```json
{
  "type": "function",
  "function": {
    "name": "builtin_file_read",
    "description": "Read a file...",
    "parameters": {
      "type": "object",
      "properties": {}
    }
  }
}
```

## 6. Acceptance Criteria

- [x] **Given** the production application service provider **when** builtins are enumerated **then** the inventory is nonempty and every active builtin name is unique.
- [x] **Given** every active builtin **when** its synthetic provider spec is generated **then** the spec parses, has a provider-safe function name, nonempty bounded description, and parseable object parameters.
- [x] **Given** every active builtin **when** approval metadata is inspected **then** declared tier, `RequiresApproval`, and `ToolApprovalPolicy.TierOf` agree.
- [x] **Given** a builtin with required fields **when** `{}` is validated **then** the existing schema gate rejects it without executing the tool.
- [x] **Given** a malformed schema fixture **when** the inventory validation helper probes it **then** the fixture is classified as invalid rather than silently validated.
- [x] **Given** a controlled fake builtin returning oversized output **when** executed through `ToolExecutor` with owner scope **then** central output bounding produces truthful truncation/handle metadata.
- [x] **Given** a controlled fake builtin returning a structured error code **when** executed through `ToolExecutor` **then** the projected error metadata is safe, bounded, and contains no free-form secrets/arguments/output.
- [x] **Given** real production inventory drift **when** found **then** either the minimal metadata/schema fix is included or the behavior-changing item is documented as out of scope.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| duplicate builtin names | two registrations with same name | inventory failure naming both |
| schema without properties | valid empty object schema | accepted when structurally valid |
| required field absent from properties | schema drift | reported as contract violation or explicitly tolerated by validator subset |
| disabled builtin | `BuiltinTools:Disabled` configured | excluded from active inventory but does not break registry construction |
| side-effecting production tool | inventory run | never executed; metadata only |

## 7. Task Plan

- [x] **T1 — Red inventory tests:** add failing production-DI contract inventory tests for names/specs/tiers/schema coverage.
- [x] **T2 — Minimal drift fixes:** repair only contract metadata/schema violations exposed by the red inventory.
- [x] **T3 — Boundary tests:** add controlled fake-tool coverage for schema rejection, output bounding, and safe error metadata.
- [x] **T4 — Documentation:** update pt-BR/en-US operational docs if the contract inventory changes operator-visible guarantees.
- [x] **T5 — Validation/PR:** Release `--no-incremental` build, focused/regression tests, guards, QA review, PR, CI/Qodana/review, green merge, post-merge validation and archival.

**7.1 Validation strategy:**

- NUnit contract tests using production DI where practical.
- Controlled fake builtins for side-effect-free runtime-boundary proof.
- Existing executor/schema/output/error regressions must remain green.
- `check-spec-status` and `check-docs-parity` green.
- No new dependencies, migrations, workflows or environment variables.

## 8. Organization Guardrails

- Never commit directly to `main`; use branch + PR.
- Do not modify `.github/workflows/`.
- Do not commit secrets, `.env` or SQLite databases.
- Comments and test names in pt-BR; code/commits in English; operational documentation in pt-BR/en-US.
- No suppressions, NOSONAR, pragmas or `ExcludeFromCodeCoverage`.
- Do not expand scope to sandbox/outposts/remote execution, full canonical execution context, full `AgentToolResult` migration, UI, PTY streaming, provider protocol changes or public endpoints.
- Do not execute production side-effecting tools merely to satisfy inventory coverage.

## 9. Definition of Done

- [x] RF-001 through RF-006 implemented.
- [x] Acceptance criteria covered by passing tests.
- [x] Edge cases handled or explicitly documented.
- [x] Release `--no-incremental` build and focused/regression tests green.
- [x] `check-spec-status` and `check-docs-parity` green.
- [x] No tool behavior, approval/risk, output cap/handle, sandbox, UI, workflow, env var or migration change outside scope.
- [x] Inventory failures name offending tools and do not rely on a hand-maintained partial list.
- [x] PR merged only when green; post-merge main validated before archival.

**Next action after DoD is complete:** choose the remaining Phase 1 seam: explicit run-state instrumentation, normalized stream parser contract, or cancellation terminal-outcome hardening.

## Open Questions / Pending Ambiguity

- None for this slice.

## Delivered

- Implementation delivered in `main` by [PR #1076](https://github.com/afonsoft/OpenWebUiCode/pull/1076), squash merge `88021630` (`feat: add builtin tool contract inventory`). The PR was merged externally before the final CI gates completed.
- The inventory exposed one real production metadata drift: the provider-facing `run_workflow` description exceeded the bounded 1024-character contract. The implementation shortened only that description; detailed semantics remain in `ParametersJson`.
- Post-merge validation of `88021630` found three new Qodana findings in the inventory/boundary tests. Test-only fix-forward [PR #1077](https://github.com/afonsoft/OpenWebUiCode/pull/1077), squash merge `27766ce` (`fix: clean contract inventory qodana findings`), removed them without suppressions.
- Post-merge NUnit validation then exposed cross-fixture contamination: the inventory fixture kept process-wide `DATA_ROOT`/connection-string state visible while other fixtures ran, producing 31 failures in unrelated workspace/worktree/tool-output tests. Test-only fix-forward [PR #1078](https://github.com/afonsoft/OpenWebUiCode/pull/1078), squash merge `aa275194` (`fix: isolate contract inventory host state`), isolated the host content root, pre-migrated a unique SQLite database, eagerly initialized the factory once, and restored startup environment state immediately.
- Implementation validation before #1076: Release `--no-incremental` build clean; focused/regression tests 31/31 green; documentation/SPEC/client/environment guards green. Final #1078 validation: Release `--no-incremental` build clean; focused tests 8/8 green; cross-fixture regression 115/115 green during isolation validation.
- Final PR validation before merging #1078: 24 checks passing, 0 failures, 2 skipped, including Qodana, SonarQube, CodeQL and `Tests + Coverage Gate (NUnit)`.
- Post-merge validation of integrated `main` commit `aa275194`: 26 checks passing, 0 failures, 1 skipped, including `Tests + Coverage Gate (NUnit)`, Qodana, SonarQube, CodeQL, Docker and security scans.
- Independent child-session review and manual Devin Review were unavailable because the organization quota/billing was exhausted; the final merge proceeded under the user's explicit green-merge authorization after all required checks were green.

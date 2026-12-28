# SPEC-20261227-mcp-roots-policy

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `mcp-roots-policy` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `devin/1798348900-mcp-roots-policy` |
| Ticket | `roadmap phase 3 / spec-04 RF-010` |
| Status | `Implemented` (merge #1135) |

## 1. User Story

**As a** maintainer of the MCP integration
**I want** an explicit, enforced policy for MCP roots and sampling client capabilities
**So that** MCP servers can never trick the client into exposing filesystem access or unlimited LLM spend — and so that the policy is pinned by regression tests instead of implied by absence of code.

**Problem context:**

`spec-04` RF-010 requires explicit roots/sampling policy. During implementation the SDK diagnostic MCP9005 revealed that **roots was deprecated in MCP specification 2026-07-28 (SEP-2577)** and may be removed in a future version. Implementing a deprecated capability would add attack surface with no future benefit; the correct fulfillment of RF-010's intent is therefore the inverse of the original draft: **roots is never advertised or served**, regression-pinned and documented. Sampling likewise remains never-advertised/never-handled; enabling it requires admin/user opt-in, cost ceilings, model restrictions and its own threat review (out of scope).

## 2. Scope

**In scope:**

- Explicit never-advertise/never-serve policy for `roots` and `sampling`, including on run-mediated connections that carry the elicitation bridge (the maximum-capability scenario).
- stdio end-to-end proof: if a server sends `roots/list` despite the missing capability, the client answers method-not-found — never filesystem data.
- Bilingual docs stating the deprecation rationale (SEP-2577) and the conditions any future reintroduction would require.

**Out of scope:**

- Implementing roots or sampling handlers/capabilities.
- Any workspace-path plumbing for MCP (`McpRunScope` refactor dropped as unnecessary once roots is not implemented).

## 3. Requirements

### RF-001: Never advertised

- Neither `roots` nor `sampling` appears in initialize capabilities — with or without run scope/bridge. Elicitation advertisement is unaffected.

### RF-002: Never served

- A non-compliant server sending `roots/list` anyway receives a method-not-found error; no `file://` URI or host path ever leaves the client.

### RF-003: Documented rationale

- Docs pt-BR/en-US record: roots deprecated upstream (spec 2026-07-28, SEP-2577); sampling gated on opt-in/cost ceilings/model restrictions/threat review.

## 4. Acceptance Criteria

- [x] stdio end-to-end: capabilities never include roots/sampling (no-scope and bridge scenarios).
- [x] non-compliant roots/list → error response without filesystem data.
- [x] all elicitation tests keep passing unchanged.
- [ ] docs pt/en updated; CI/Qodana/review green; post-merge validated; archived.

## 5. Task Plan

- [x] T1 stdio fake extension: server probes `roots/list` after initialize; capture.
- [x] T2 policy regression tests (3 tests).
- [x] T3 green + MCP regression (175/175).
- [x] T4 docs pt/en.
- [ ] T5 validation, PR, merge-green, post-merge validation, archival.

## 6. Organization Guardrails / DoD

- As in the parent blueprint: no direct main commits, no secrets, tests mandatory, pt/en parity.

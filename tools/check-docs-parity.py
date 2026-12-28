#!/usr/bin/env python3
"""Drift guard for the bilingual documentation structure.

Validates the living pt-BR/en-US documentation pairs, reciprocal language
links, heading-count parity, required architecture Mermaid source pairs, simple
internal Markdown links, endpoint inventory coverage in the API references, and
a small configured set of known-stale statements. Historical point-in-time
reports are intentionally not required to be bilingual.

Uso: python3 tools/check-docs-parity.py [--warn-only]  (exit 0 = OK, 1 = drift, 2 = uso inválido)
"""

from __future__ import annotations

import argparse
import os
import re
import sys
from pathlib import Path

from spec_status_inventory import (
    build_inventory,
    build_sdd_blueprint_inventory,
)

ROOT = Path(__file__).resolve().parent.parent
DOCS = ROOT / "docs"
PT = DOCS / "pt"
EN = DOCS / "en"
ENDPOINTS = ROOT / "src" / "OpenWebUI.Api" / "Endpoints"

# Required living pairs. File names may differ when the document title itself
# is translated; both entries are still the same operational document.
REQUIRED_PAIRS: tuple[tuple[str, str], ...] = (
    ("SYSTEM-OVERVIEW.md", "SYSTEM-OVERVIEW.md"),
    ("features.md", "features.md"),
    ("api.md", "api.md"),
    ("technologies.md", "technologies.md"),
    ("packages.md", "packages.md"),
    ("plugins.md", "plugins.md"),
    ("MIGRACAO-DOTNET.md", "DOTNET-MIGRATION.md"),
    ("AI-DRIVEN-DEVELOPMENT.md", "AI-DRIVEN-DEVELOPMENT.md"),
    ("CI-CD.md", "CI-CD.md"),
    ("DEPLOY-DOCKER.md", "DEPLOY-DOCKER.md"),
    ("RECURSOS-AGENTE.md", "AGENT-FEATURES.md"),
    ("ADE-HARNESS.md", "ADE-HARNESS.md"),
    ("COMANDOS-SLASH.md", "SLASH-COMMANDS.md"),
    ("PROMPT-VARIANTS.md", "PROMPT-VARIANTS.md"),
    ("architecture/README.md", "architecture/README.md"),
    ("architecture/architecture.md", "architecture/architecture.md"),
    ("architecture/AD-0001-clean-architecture.md", "architecture/AD-0001-clean-architecture.md"),
    ("architecture/AD-0002-sqlite-ef-migrations.md", "architecture/AD-0002-sqlite-ef-migrations.md"),
    ("architecture/AD-0003-server-held-secrets.md", "architecture/AD-0003-server-held-secrets.md"),
    ("architecture/AD-0004-realtime-signalr.md", "architecture/AD-0004-realtime-signalr.md"),
    ("architecture/AD-0005-client-side-media-exec.md", "architecture/AD-0005-client-side-media-exec.md"),
    ("architecture/AD-0006-run-failure-visibility.md", "architecture/AD-0006-run-failure-visibility.md"),
    ("architecture/implementation-status.md", "architecture/implementation-status.md"),
    ("architecture/chaos-resume-matrix.md", "architecture/chaos-resume-matrix.md"),
    ("runbooks/agentic-observability.md", "runbooks/agentic-observability.md"),
    ("ANALISE-AGENTES-CODING-20261128.md", "ANALYSIS-CODING-AGENTS-20261128.md"),
)

REQUIRED_MERMAID: tuple[str, ...] = (
    "openwebui_flow_ci-pipeline.mmd",
    "openwebui_flow_client-boot.mmd",
    "openwebui_flow_deploy.mmd",
    "openwebui_flow_system-overview.mmd",
    "openwebui_sequence_chat-rag-tools.mmd",
)

LINK_RE = re.compile(r"!?\[[^\]]*\]\(([^)]+)\)")
HEADING_RE = re.compile(r"^#{1,6}\s", re.MULTILINE)
SPEC_REF_RE = re.compile(r"\bSPEC-\d{8}(?:-[A-Za-z0-9]+)*\b")
SDD_REF_RE = re.compile(r"\b(?:SPEC-SDD-\d+|spec-\d{2})\b", re.IGNORECASE)
PENDING_RE = re.compile(
    r"pendente|pending|roadmap|planejad[oa]|planned|parcial|partial|"
    r"em\s+spec\s+aprovada|approved\s+spec",
    re.IGNORECASE,
)
PENDING_SECTION_RE = re.compile(
    r"pendente|pending|roadmap|planejad[oa]|planned|parcial|partial",
    re.IGNORECASE,
)
DELIVERED_RE = re.compile(
    r"entregue|implementad[oa]|implemented|delivered|shipped|arquivad[oa]|archived",
    re.IGNORECASE,
)
SDD_APPROVED_RE = re.compile(
    r"approved|aprovad[oa]|executable|executável|executavel|"
    r"ready\s+for\s+implementation|pront[ao]\s+para\s+implementação",
    re.IGNORECASE,
)
SDD_IMPLEMENTATION_RE = re.compile(
    r"implementation|implementação|implementacao|roadmap",
    re.IGNORECASE,
)
SDD_DRAFT_GUARD_RE = re.compile(r"draft|rascunho|blueprint", re.IGNORECASE)
NEGATION_RE = re.compile(r"\b(?:not|non|não|nao)\b", re.IGNORECASE)

# Historical/generated zones are intentionally outside the living-product scan.
# The scan itself is the canonical REQUIRED_PAIRS list; these documented zones
# explain why point-in-time or lifecycle-owned files are not added to it.
STALENESS_EXCLUDED_ZONES = {
    "docs/specs/": "terminal SPECs are historical delivery records, not living product documentation",
    "docs/sdd/specs/": "architectural blueprints have their own Draft lifecycle outside executable .specs",
    "docs/qa/": "dated point-in-time reports may describe the roadmap as it existed then",
    "docs/perf/": "dated performance reports may describe the roadmap as it existed then",
}

# High-confidence stale claims that should not return to the living docs.
# Keep this list deliberately small; point-in-time/historical reports are not
# scanned here.
STALE_MARKERS: tuple[tuple[re.Pattern[str], str], ...] = tuple(
    (re.compile(pattern, re.IGNORECASE | re.DOTALL), description)
    for pattern, description in (
        (r"\b(?:35|41|50)\+?\s+(?:grupos de endpoints|endpoint groups)\b", "stale endpoint count"),
        (r"(?:vault de secrets|secrets vault).{0,120}(?:pendente|pending)", "secrets vault marked pending"),
        (r"(?:PR review automatizado|automated PR review).{0,120}(?:pendente|pending)", "automated PR review marked pending"),
        (r"messaging gateway.{0,120}(?:planejado|planned|pending)", "messaging gateway marked pending"),
    )
)


def rel(path: Path) -> str:
    return str(path.relative_to(ROOT))


def markdown_target(raw: str) -> str:
    target = raw.strip()
    if target.startswith("<") and ">" in target:
        return target[1 : target.index(">")]
    return target.split()[0] if target.split() else ""


def validate_pairs(problems: list[str]) -> list[Path]:
    canonical: list[Path] = []
    for pt_name, en_name in REQUIRED_PAIRS:
        pt = PT / pt_name
        en = EN / en_name
        canonical.extend((pt, en))
        if not pt.exists():
            problems.append(f"{rel(pt)}: required pt-BR document is missing")
            continue
        if not en.exists():
            problems.append(f"{rel(en)}: required en-US document is missing")
            continue

        pt_text = pt.read_text(encoding="utf-8")
        en_text = en.read_text(encoding="utf-8")
        pt_link = os.path.relpath(en, start=pt.parent)
        en_link = os.path.relpath(pt, start=en.parent)
        if pt_link not in pt_text[:2000]:
            problems.append(f"{rel(pt)}: missing reciprocal link to {pt_link}")
        if en_link not in en_text[:2000]:
            problems.append(f"{rel(en)}: missing reciprocal link to {en_link}")

        pt_headings = len(HEADING_RE.findall(pt_text))
        en_headings = len(HEADING_RE.findall(en_text))
        if pt_headings != en_headings:
            problems.append(
                f"{rel(pt)} / {rel(en)}: heading count drift "
                f"({pt_headings} != {en_headings})"
            )
    return canonical


def line_numbered_rel(path: Path, root: Path, line_number: int) -> str:
    try:
        base = str(path.relative_to(root))
    except ValueError:
        base = str(path)
    return f"{base}:{line_number}"


def is_stale_pending_reference(line: str, section: str) -> bool:
    if DELIVERED_RE.search(line):
        return False
    return bool(PENDING_RE.search(line) or PENDING_SECTION_RE.search(section))


def is_excluded_from_staleness_scan(path: Path, root: Path) -> bool:
    try:
        normalized = path.relative_to(root).as_posix()
    except ValueError:
        normalized = path.as_posix()
    return any(normalized.startswith(prefix) for prefix in STALENESS_EXCLUDED_ZONES)


def scan_spec_staleness(root: Path, scan_paths: list[Path]) -> tuple[list[str], list[str]]:
    """Scan living docs for high-confidence stale references to terminal SPECs."""
    strict: list[str] = []
    warnings: list[str] = []
    # Missing Status headers remain the responsibility of check-spec-status.py;
    # duplicate active/archive names are repeated here because they make the
    # terminality inventory ambiguous even when the docs checker runs alone.
    inventory, inventory_problems = build_inventory(root)
    blueprints = build_sdd_blueprint_inventory(root)
    strict.extend(inventory_problems)

    for path in scan_paths:
        if (
            not path.exists()
            or path.suffix != ".md"
            or is_excluded_from_staleness_scan(path, root)
        ):
            continue
        section = ""
        for line_number, line in enumerate(
            path.read_text(encoding="utf-8").splitlines(), start=1
        ):
            if HEADING_RE.match(line):
                section = line.strip()

            for match in SPEC_REF_RE.finditer(line):
                spec_id = match.group(0)
                record = inventory.get(spec_id)
                if record is None or not record.terminal:
                    continue
                if is_stale_pending_reference(line, section):
                    strict.append(
                        f"{line_numbered_rel(path, root, line_number)}: "
                        f"{spec_id} has terminal status `{record.status}` "
                        "but is referenced as pending/roadmap/planned"
                    )

            for match in SDD_REF_RE.finditer(line):
                reference = match.group(0).lower()
                blueprint = next(
                    (
                        item
                        for item in blueprints.values()
                        if reference in item.aliases
                    ),
                    None,
                )
                if blueprint is None or not blueprint.draft:
                    continue
                location = line_numbered_rel(path, root, line_number)
                if SDD_APPROVED_RE.search(line) and not NEGATION_RE.search(line):
                    strict.append(
                        f"{location}: {blueprint.blueprint_id} is Draft "
                        "but is referenced as approved/executable"
                    )
                elif (
                    SDD_IMPLEMENTATION_RE.search(line)
                    and not SDD_DRAFT_GUARD_RE.search(line)
                ):
                    warnings.append(
                        f"{location}: {blueprint.blueprint_id} is Draft; "
                        "implementation wording is ambiguous"
                    )
    return strict, warnings


def validate_mermaid_pairs(problems: list[str]) -> int:
    checked = 0
    for name in REQUIRED_MERMAID:
        pt = PT / "architecture" / name
        en = EN / "architecture" / name
        checked += 1
        if not pt.exists():
            problems.append(f"{rel(pt)}: required pt-BR Mermaid source is missing")
            continue
        if not en.exists():
            problems.append(f"{rel(en)}: required en-US Mermaid source is missing")
            continue
        pt_kind = pt.read_text(encoding="utf-8").lstrip().split(None, 1)[0]
        en_kind = en.read_text(encoding="utf-8").lstrip().split(None, 1)[0]
        if pt_kind != en_kind:
            problems.append(f"{rel(pt)} / {rel(en)}: Mermaid diagram kind drift ({pt_kind} != {en_kind})")
    return checked


def validate_internal_links(problems: list[str]) -> int:
    checked = 0
    for path in sorted(DOCS.rglob("*.md")):
        text = path.read_text(encoding="utf-8")
        for match in LINK_RE.finditer(text):
            raw = match.group(1)
            target = markdown_target(raw).split("#", 1)[0]
            if not target or target.startswith("#") or target.startswith("/"):
                continue
            if "://" in target or target.startswith(("mailto:", "tel:")):
                continue
            checked += 1
            if not (path.parent / target).resolve().exists():
                problems.append(f"{rel(path)}: broken internal link `{target}`")
    return checked


def validate_endpoint_inventory(problems: list[str]) -> int:
    api_texts = {
        "pt": (PT / "api.md").read_text(encoding="utf-8"),
        "en": (EN / "api.md").read_text(encoding="utf-8"),
    }
    endpoint_names = sorted(p.stem for p in ENDPOINTS.glob("*Endpoints.cs"))
    for name in endpoint_names:
        boundary = re.compile(rf"(?<![A-Za-z0-9_]){re.escape(name)}(?![A-Za-z0-9_])")
        for lang, text in api_texts.items():
            if not boundary.search(text):
                problems.append(f"docs/{lang}/api.md: endpoint group `{name}` is undocumented")
    return len(endpoint_names)


def validate_stale_markers(paths: list[Path], problems: list[str]) -> None:
    for path in paths:
        if not path.exists():
            continue
        text = path.read_text(encoding="utf-8")
        for pattern, description in STALE_MARKERS:
            match = pattern.search(text)
            if match:
                line = text.count("\n", 0, match.start()) + 1
                problems.append(f"{rel(path)}:{line}: stale marker — {description}")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--warn-only",
        action="store_true",
        help="also report lower-confidence SPEC staleness heuristics as warnings",
    )
    args = parser.parse_args(argv)

    problems: list[str] = []
    canonical = validate_pairs(problems)
    mermaid_count = validate_mermaid_pairs(problems)
    link_count = validate_internal_links(problems)
    endpoint_count = validate_endpoint_inventory(problems)
    validate_stale_markers(canonical, problems)
    spec_strict, spec_warnings = scan_spec_staleness(ROOT, canonical)
    problems.extend(spec_strict)
    visible_warnings = spec_warnings if args.warn_only else []

    if visible_warnings:
        print("Documentation staleness warnings:")
        for warning in visible_warnings:
            print(f"  WARN {warning}")

    if problems:
        print("Documentation parity drift:")
        for problem in problems:
            print(f"  FAIL {problem}")
        return 1

    print(
        "OK: "
        f"{len(REQUIRED_PAIRS)} bilingual pairs, "
        f"{mermaid_count} Mermaid pairs, "
        f"{link_count} internal links, "
        f"{endpoint_count} endpoint groups documented, "
        f"{len(visible_warnings)} SPEC staleness warnings, "
        "no configured stale markers"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())

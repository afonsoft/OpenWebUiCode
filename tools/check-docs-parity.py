#!/usr/bin/env python3
"""Drift guard for the bilingual documentation structure.

Validates the living pt-BR/en-US documentation pairs, reciprocal language
links, heading-count parity, required architecture Mermaid source pairs, simple
internal Markdown links, endpoint inventory coverage in the API references, and
a small configured set of known-stale statements. Historical point-in-time
reports are intentionally not required to be bilingual.

Uso: python3 tools/check-docs-parity.py  (exit 0 = OK, 1 = drift)
"""

from __future__ import annotations

import os
import re
import sys
from pathlib import Path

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


def main() -> int:
    problems: list[str] = []
    canonical = validate_pairs(problems)
    mermaid_count = validate_mermaid_pairs(problems)
    link_count = validate_internal_links(problems)
    endpoint_count = validate_endpoint_inventory(problems)
    validate_stale_markers(canonical, problems)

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
        "no configured stale markers"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())

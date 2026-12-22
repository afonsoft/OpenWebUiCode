#!/usr/bin/env python3
"""Shared helpers for reading executable SPEC status inventory."""

from __future__ import annotations

import re
from dataclasses import dataclass
from pathlib import Path

STATUS_RE = (
    # python:S8786 — [^|]+ greedy bounded por '|' é linear; backticks
    # saem no .strip() do read_status.
    re.compile(r"\|[ \t]*Status[ \t]*\|[ \t]*([^|]+)[ \t]*\|"),
    re.compile(r"^[ \t]*Status[ \t]*:[ \t]*([^\n]+)", re.M),
    re.compile(r"\*\*Status\*\*[ \t]*:[ \t]*([^\n]+)"),
)
TERMINAL = ("completed", "done", "implemented", "merged", "delivered")
SPEC_GLOB = "SPEC-*.md"
SDD_GLOB = "spec-*.md"


@dataclass(frozen=True)
class SpecRecord:
    spec_id: str
    path: Path
    location: str
    status: str | None

    @property
    def terminal(self) -> bool:
        return self.status is not None and is_terminal(self.status)


@dataclass(frozen=True)
class SddBlueprintRecord:
    blueprint_id: str
    path: Path
    status: str | None
    aliases: frozenset[str]

    @property
    def draft(self) -> bool:
        return self.status is not None and self.status.lower() == "draft"


def read_status_text(text: str) -> str | None:
    for pattern in STATUS_RE:
        match = pattern.search(text)
        if match:
            return match.group(1).strip().strip("`").strip("*").strip()
    return None


def read_status(path: Path) -> str | None:
    return read_status_text(path.read_text(encoding="utf-8"))


def is_terminal(status: str) -> bool:
    normalized = status.lower()
    return normalized.split("(")[0].strip() in TERMINAL or any(
        normalized.startswith(terminal) for terminal in TERMINAL
    )


def build_inventory(root: Path) -> tuple[dict[str, SpecRecord], list[str]]:
    inventory: dict[str, SpecRecord] = {}
    problems: list[str] = []
    for location, directory in (
        ("active", root / ".specs"),
        ("archived", root / "docs" / "specs"),
    ):
        if not directory.exists():
            continue
        for path in sorted(directory.glob(SPEC_GLOB)):
            spec_id = path.stem
            record = SpecRecord(spec_id, path, location, read_status(path))
            if spec_id in inventory:
                first = inventory[spec_id]
                first_path = (
                    first.path.relative_to(root)
                    if first.path.is_relative_to(root)
                    else first.path
                )
                path_display = (
                    path.relative_to(root) if path.is_relative_to(root) else path
                )
                problems.append(
                    f"{spec_id}: duplicate SPEC inventory entries "
                    f"({first.location}:{first_path}, {location}:{path_display})"
                )
                continue
            inventory[spec_id] = record
    return inventory, problems


def build_sdd_blueprint_inventory(root: Path) -> dict[str, SddBlueprintRecord]:
    inventory: dict[str, SddBlueprintRecord] = {}
    directory = root / "docs" / "sdd" / "specs"
    if not directory.exists():
        return inventory
    for path in sorted(directory.glob(SDD_GLOB)):
        text = path.read_text(encoding="utf-8")
        title_match = re.search(r"^#\s+(SPEC-SDD-\d+)\b", text, re.MULTILINE | re.IGNORECASE)
        blueprint_id = title_match.group(1).upper() if title_match else path.stem
        aliases = {path.stem.lower(), blueprint_id.lower()}
        short_match = re.match(r"(spec-\d+)", path.stem, re.IGNORECASE)
        if short_match:
            aliases.add(short_match.group(1).lower())
        inventory[blueprint_id.upper()] = SddBlueprintRecord(
            blueprint_id.upper(),
            path,
            read_status_text(text),
            frozenset(aliases),
        )
    return inventory

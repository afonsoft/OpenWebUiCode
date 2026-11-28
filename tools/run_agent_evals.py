#!/usr/bin/env python3
"""Runner local dos evals comportamentais do agente.

Executa a fixture NUnit AgentEvalHarnessTests e converte o TRX em relatório
JSON+Markdown sob TestResults/evals (diretório ignorado pelo git). Também
compara dois relatórios com --compare BASELINE CANDIDATE.
"""
from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import xml.etree.ElementTree as ET
from datetime import datetime, timezone
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "TestResults" / "evals"
UNSET = ["LLM_BASE_URL", "LLM_API_KEY", "LLM_PROVIDER", "LLM_MODEL", "OMNIROUTE_API_KEY", "Database__Provider"]


def run_evals() -> int:
    OUT.mkdir(parents=True, exist_ok=True)
    env = os.environ.copy()
    for key in UNSET:
        env.pop(key, None)
    trx = OUT / "agent-evals.trx"
    cmd = [
        "dotnet", "test", "tests/OpenWebUI.Api.Tests", "-c", "Release",
        "--filter", "FullyQualifiedName~AgentEvalHarnessTests",
        "--logger", f"trx;LogFileName={trx}",
    ]
    proc = subprocess.run(cmd, cwd=ROOT, env=env)
    report = parse_trx(trx)
    write_reports(report)
    print(f"eval report: {OUT / 'agent-evals-latest.json'}")
    print(f"eval summary: passed={report['summary']['passed']} failed={report['summary']['failed']} skipped={report['summary']['skipped']}")
    return proc.returncode


def parse_trx(path: Path) -> dict:
    ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
    root = ET.parse(path).getroot()
    categories = {}
    for sf in (ROOT / "evals" / "scenarios").glob("*.eval.json"):
        try:
            data = json.loads(sf.read_text())
            categories[data.get("id", "")] = data.get("category", "general")
        except json.JSONDecodeError:
            pass
    rows = []
    for r in root.findall(".//t:UnitTestResult", ns):
        name = r.attrib.get("testName", "unknown")
        outcome = r.attrib.get("outcome", "Unknown").lower()
        status = {"passed": "pass", "failed": "fail", "notexecuted": "skip"}.get(outcome, "error")
        msg = r.find(".//t:Message", ns)
        rows.append({
            "id": name,
            "status": status,
            "score": 1.0 if status == "pass" else 0.0,
            "duration": r.attrib.get("duration", ""),
            "evidence": (msg.text or "")[:2000] if msg is not None and msg.text else "",
            "category": categories.get(name, "general"),
        })
    sha = os.environ.get("GITHUB_SHA") or subprocess.run(
        ["git", "rev-parse", "HEAD"], cwd=ROOT, capture_output=True, text=True).stdout.strip() or "local"
    return {
        "commit": sha,
        "model": "mock",
        "promptProfile": os.environ.get("OPENWEBUI_PROMPT_PROFILE", "default"),
        "timestamp": datetime.now(timezone.utc).isoformat(),
        "scenarios": rows,
        "summary": {
            "passed": sum(x["status"] == "pass" for x in rows),
            "failed": sum(x["status"] == "fail" for x in rows),
            "skipped": sum(x["status"] == "skip" for x in rows),
            "securityFailures": sum(x["status"] == "fail" and x.get("category") == "security" for x in rows),
        },
    }


def write_reports(report: dict) -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    (OUT / "agent-evals-latest.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    lines = [
        "# Agent evals", "",
        f"Commit: `{report['commit']}`  ",
        f"Model: `{report['model']}`  ",
        f"Prompt profile: `{report['promptProfile']}`", "",
        "| scenario | status | score | duration |", "| --- | --- | ---: | --- |",
    ]
    for row in report["scenarios"]:
        lines.append(f"| {row['id']} | {row['status']} | {row['score']:.1f} | {row['duration']} |")
    s = report["summary"]
    lines += ["", f"Passed: **{s['passed']}** · Failed: **{s['failed']}** · Skipped: **{s['skipped']}** · Security failures: **{s['securityFailures']}**"]
    (OUT / "agent-evals-latest.md").write_text("\n".join(lines) + "\n", encoding="utf-8")


def compare(base_path: str, candidate_path: str) -> int:
    base = json.loads(Path(base_path).read_text())
    cand = json.loads(Path(candidate_path).read_text())
    b = {x["id"]: x for x in base["scenarios"]}
    c = {x["id"]: x for x in cand["scenarios"]}
    rows = []
    regressions = 0
    for sid in sorted(set(b) | set(c)):
        old = b.get(sid, {}).get("status", "missing")
        new = c.get(sid, {}).get("status", "missing")
        delta = f"{old} → {new}"
        if old == "pass" and new != "pass":
            regressions += 1
            delta += " **regression**"
        rows.append((sid, delta))
    print("| scenario | delta |\n| --- | --- |")
    for sid, delta in rows:
        print(f"| {sid} | {delta} |")
    print(f"\nregressions={regressions}")
    return 1 if regressions else 0


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--compare", nargs=2, metavar=("BASELINE", "CANDIDATE"))
    args = ap.parse_args()
    if args.compare:
        return compare(*args.compare)
    return run_evals()


if __name__ == "__main__":
    sys.exit(main())

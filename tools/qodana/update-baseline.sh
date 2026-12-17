#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "usage: $0 <qodana.sarif.json|qodana-report-directory>" >&2
  exit 2
fi

input=$1
if [[ -d "$input" ]]; then
  input="$input/qodana.sarif.json"
fi

if [[ ! -s "$input" ]]; then
  echo "error: SARIF report not found or empty: $input" >&2
  exit 2
fi

python3 - "$input" <<'PY'
import collections
import json
import sys

path = sys.argv[1]
try:
    with open(path, encoding="utf-8") as handle:
        report = json.load(handle)
except (OSError, json.JSONDecodeError) as exc:
    raise SystemExit(f"error: invalid SARIF JSON: {exc}")

runs = report.get("runs")
if not isinstance(runs, list) or len(runs) != 1:
    raise SystemExit("error: expected a SARIF report with exactly one run")

results = runs[0].get("results")
if not isinstance(results, list) or not results:
    raise SystemExit("error: baseline report has no results")

missing_fingerprints = sum(1 for result in results if not result.get("partialFingerprints"))
if missing_fingerprints:
    raise SystemExit(
        f"error: {missing_fingerprints} result(s) lack partialFingerprints; "
        "the baseline would not match future scans reliably"
    )

levels = collections.Counter(result.get("level", "unknown") for result in results)
revision = ""
provenance = runs[0].get("versionControlProvenance") or []
if provenance:
    revision = provenance[0].get("revisionId", "")
summary = ", ".join(f"{count} {level}" for level, count in sorted(levels.items()))
print(f"validated {len(results)} baseline problems ({summary})" + (f" at {revision}" if revision else ""))
PY

repo_root=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
output="$repo_root/.qodana/baseline.sarif.json"
tmp="$output.tmp"
mkdir -p "$(dirname "$output")"
cp "$input" "$tmp"
mv "$tmp" "$output"
echo "wrote $output"

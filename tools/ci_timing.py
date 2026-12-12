#!/usr/bin/env python3
# SPDX-License-Identifier: Apache-2.0
"""Check the macOS Release steps and summarize the test reports in GitHub Actions."""

import html
import json
import os
import subprocess
import time
import xml.etree.ElementTree as ET
from collections import Counter, defaultdict
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime
from pathlib import Path
from statistics import median


# Seconds per step. Change these only in review, never from the rolling median.
BUDGETS = {
    "Restore (locked)": 45,
    "Build": 210,
    "Test (non-E2E)": 120,
    "Test (E2E)": 15,
    "Test (golden-image)": 20,
}
WINDOW = 10


def actions(path):
    endpoint = f"repos/{os.environ['GITHUB_REPOSITORY']}/actions/{path}"
    return json.loads(subprocess.check_output(["gh", "api", endpoint], timeout=20))


def stage_times(run_id):
    jobs = actions(f"runs/{run_id}/jobs")["jobs"]
    job = next((j for j in jobs if j["name"] == os.environ["BUILD_JOB"]), None)
    if not job:
        return {}

    durations = {}
    for step in job["steps"]:
        if step["name"] in BUDGETS and step["conclusion"] == "success" and step["completed_at"]:
            start = datetime.fromisoformat(step["started_at"].replace("Z", "+00:00"))
            end = datetime.fromisoformat(step["completed_at"].replace("Z", "+00:00"))
            durations[step["name"]] = (end - start).total_seconds()
    return durations


def history():
    # A successful job in a failed workflow must not contribute a sample.
    runs = actions(f"workflows/ci.yml/runs?branch=main&event=push&status=success&per_page={WINDOW + 1}")
    ids = [r["id"] for r in runs["workflow_runs"] if str(r["id"]) != os.environ["GITHUB_RUN_ID"]]
    with ThreadPoolExecutor(max_workers=4) as pool:
        return [sample for sample in pool.map(stage_times, ids) if sample.keys() == BUDGETS.keys()][:WINDOW]


def check_budgets(summary, current, samples):
    enforce = len(samples) == WINDOW
    mode = "Enforcing budgets" if enforce else "Calibration: warnings only"
    print(f"## CI time · {mode} ({len(samples)}/{WINDOW} prior successful main runs)\n", file=summary)
    print("| Stage | Time | Budget | Main median | Status |\n|---|---:|---:|---:|---|", file=summary)
    failed = False
    for stage, limit in BUDGETS.items():
        if stage not in current:
            print(f"| {stage} | – | {limit}s | – | Incomplete |", file=summary)
            continue

        seconds = current[stage]
        baseline = median(s[stage] for s in samples) if samples else None
        typical = f"{baseline:g}s" if baseline is not None else "–"
        alerts = []
        if seconds > limit:
            alerts.append(f"Over {limit}s budget")
        elif seconds >= 0.90 * limit:
            alerts.append(f"{seconds / limit:.0%} of budget")
        if enforce and baseline and seconds * 100 >= baseline * 115:
            alerts.append(f"{seconds / baseline - 1:+.0%} vs main")

        status = "; ".join(alerts) or "OK"
        if alerts:
            over = enforce and seconds > limit
            failed |= over
            level = "error" if over else "warning"
            print(f"::{level}::{stage} took {seconds:g}s. {status}")
        print(f"| {stage} | {seconds:g}s | {limit}s | {typical} | {status} |", file=summary)
    return failed


def test_summary(summary, tests):
    counts = defaultdict(Counter)
    spans = defaultdict(list)
    slowest = []
    for path in tests.glob("Starling.*/TestResults/**/test.trx"):
        project = path.relative_to(tests).parts[0]
        root = ET.parse(path).getroot()
        # The Engine hosts overlap, so their summed durations overstate wall time.
        times = root.find("{*}Times")
        spans[project].extend(datetime.fromisoformat(times.attrib[key]) for key in ("start", "finish"))
        for result in root.find("{*}Results"):
            counts[project][result.attrib["outcome"]] += 1
            hours, minutes, seconds = result.get("duration", "0:0:0").split(":")
            elapsed = int(hours) * 3600 + int(minutes) * 60 + float(seconds)
            slowest.append((elapsed, project, result.attrib["testName"]))

    if not counts:
        print("::warning::No test.trx results found")
        return

    totals = sum(counts.values(), Counter())
    print(f"\n## {sum(totals.values()):,} tests · {totals['Passed']:,} passed · "
          f"{totals['Failed']:,} failed · {totals['NotExecuted']:,} skipped\n", file=summary)
    print("| Project | Wall time | Tests | Skipped |\n|---|---:|---:|---:|", file=summary)
    durations = {p: (max(t) - min(t)).total_seconds() for p, t in spans.items()}
    for project in sorted(counts, key=durations.get, reverse=True):
        count = counts[project]
        print(f"| {project} | {durations[project]:.1f}s | {sum(count.values()):,} | {count['NotExecuted']} |", file=summary)

    print("\n### 20 slowest tests\n\n| Time | Project | Test |\n|---:|---|---|", file=summary)
    for seconds, project, name in sorted(slowest, reverse=True)[:20]:
        name = html.escape(" ".join(name.split())[:180]).replace("|", "&#124;")
        print(f"| {seconds:.2f}s | {project} | <code>{name}</code> |", file=summary)


def main():
    with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as summary:
        if os.environ["BUILD_STATUS"] != "success":
            test_summary(summary, Path("tests"))
            return 0

        try:
            samples = history()
            # The Actions API can lag the runner after a step completes.
            for delay in (0, 2, 4):
                time.sleep(delay)
                current = stage_times(os.environ["GITHUB_RUN_ID"])
                if current.keys() == BUDGETS.keys():
                    break
        except subprocess.SubprocessError:
            print("::warning::GitHub Actions timing data unavailable. Budgets were not checked.")
            print("## CI time · GitHub Actions timing data unavailable", file=summary)
            failed = False
        else:
            failed = check_budgets(summary, current, samples)
            if current.keys() != BUDGETS.keys():
                print("::warning::Missing completed CI stages. Check the step names and results.")
        test_summary(summary, Path("tests"))
        return int(failed)


if __name__ == "__main__":
    raise SystemExit(main())

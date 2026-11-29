#!/usr/bin/env python3
"""Узкие регрессии Swift на одноразовом стенде CI: исходный коммит и Git-история не меняются."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import signal
import subprocess


def replace_once(source, before, after):
    if source.count(before) != 1:
        raise ValueError(f"Expected one mutation anchor, found {source.count(before)}: {before}")
    return source.replace(before, after, 1)


def changes(root):
    meter = "ios/Core/Sources/PrivateGatewayCore/Xray/LatencyMeter.swift"
    store = "ios/Core/Sources/PrivateGatewayCore/Storage/ServerStore.swift"
    active = "ios/App/Sources/Model/ActiveLatencyMeter.swift"
    history = "ios/Core/Sources/PrivateGatewayCore/Inspect/ReportParts.swift"
    clock = "ios/Core/Sources/PrivateGatewayCore/Inspect/ReportStateClock.swift"
    originals = {name: (root / name).read_text() for name in (meter, store, active, history, clock)}
    core = originals[meter]
    if core.count("!Task.isCancelled, ") < 4:
        raise ValueError("The expected manual cancellation checks are missing")
    guard = "guard !Task.isCancelled, current == generation else { return }"
    return originals, [
        ("manual-cancel", "core", meter, core.replace("!Task.isCancelled, ", ""), None),
        ("queued-store-cancel", "core", store, replace_once(originals[store],
         "        guard !Task.isCancelled else { return }\n", ""), None),
        ("mixed-problem-history", "core", history, replace_once(originals[history],
         "return ProblemHistory(current: problems(current), previous: problems(previous), split: true)",
         "return ProblemHistory(current: problems(entries), previous: problems(previous), split: true)"), None),
        ("future-state-boundary", "core", clock, replace_once(originals[clock],
         "let since, since <= now else { return nil }", "let since else { return nil }"), None),
        ("live-cancel", "app", active, replace_once(originals[active], guard,
         "guard current == generation else { return }"), "testCancellationDuringAnUncooperativeProbeDropsItsLateAnswer"),
        ("live-generation", "app", active, replace_once(originals[active], guard,
         "guard !Task.isCancelled else { return }"), "testOldSessionCannotPublishAfterANewSessionHasAnswered"),
        ("live-context", "app", active, replace_once(originals[active],
         "context != nil && context == publishedContext ? milliseconds : nil", "milliseconds"),
         "testOldSessionCannotPublishAfterANewSessionHasAnswered"),
    ]


def run(command, root, log, timeout):
    with log.open("w") as output:
        process = subprocess.Popen(command, cwd=root, stdout=output, stderr=subprocess.STDOUT, start_new_session=True)
        try:
            return process.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            # Завершается только группа дочернего процесса, созданная этим драйвером.
            os.killpg(process.pid, signal.SIGTERM)
            try:
                process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                os.killpg(process.pid, signal.SIGKILL)
                process.wait()
            raise RuntimeError(f"Timed out; not a mutation detection: {log}")


def counts(kind, root, log, result):
    if kind == "core":
        text = log.read_text()
        samples = re.findall(r"Executed (\d+) tests?, with (\d+) failures?", text)
        if not samples:
            raise RuntimeError(f"No executed Swift tests; compilation failure does not count: {log}")
        total, failed = map(int, samples[-1])
        return {"total": total, "failed": failed, "passed": total - failed, "skipped": 0,
                "assertion_failure": bool(re.search(r"XCTAssert[^\n]*failed", text))}
    raw = subprocess.check_output([
        "xcrun", "xcresulttool", "get", "test-results", "summary", "--path", str(result), "--compact"
    ], cwd=root, text=True)
    summary = json.loads(raw)
    assertion = False
    if summary.get("failedTests", 0):
        tree = json.loads(subprocess.check_output([
            "xcrun", "xcresulttool", "get", "test-results", "tests", "--path", str(result), "--compact"
        ], cwd=root, text=True))

        def assertions(node):
            if not isinstance(node, dict):
                return False
            if node.get("nodeType") == "Failure Message" and re.search(r"XCTAssert[^\n]*failed", node.get("name", "")):
                return True
            return any(assertions(child) for child in node.get("children", []))

        assertion = any(assertions(node) for node in tree.get("testNodes", []))
    return {"total": summary.get("totalTestCount", 0), "failed": summary.get("failedTests", 0),
            "passed": summary.get("passedTests", 0), "skipped": summary.get("skippedTests", 0), "assertion_failure": assertion}


def device(root):
    raw = subprocess.check_output(["xcrun", "simctl", "list", "devices", "available", "--json"], cwd=root, text=True)
    available = json.loads(raw)["devices"]
    runtimes = sorted((name for name in available if ".iOS-" in name),
                      key=lambda name: [int(v) for v in name.rsplit("iOS-", 1)[1].split("-") if v.isdigit()], reverse=True)
    for runtime in runtimes:
        for item in available[runtime]:
            if item.get("isAvailable", True) and item["name"].startswith("iPhone"):
                return item["udid"]
    raise RuntimeError("No available iPhone simulator")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", type=Path, default=Path.cwd())
    parser.add_argument("--suite", choices=("core", "app", "all"), default="all")
    parser.add_argument("--expected-source")
    parser.add_argument("--output", type=Path)
    parser.add_argument("--plan-only", action="store_true")
    args = parser.parse_args()
    root = args.root.resolve()
    originals, mutations = changes(root)
    mutations = [item for item in mutations if args.suite in ("all", item[1])]
    if args.plan_only:
        print(json.dumps([{"mutation": name, "suite": suite, "file": path, "test": test,
                           "mutated_sha256": hashlib.sha256(text.encode()).hexdigest()}
                          for name, suite, path, text, test in mutations], indent=2))
        return
    if not args.expected_source or not re.fullmatch(r"[0-9a-f]{40}", args.expected_source):
        raise RuntimeError("--expected-source must be the full tested commit SHA")
    actual = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
    if actual != args.expected_source:
        raise RuntimeError(f"Checkout is {actual}, expected {args.expected_source}")
    dirty = subprocess.check_output(["git", "status", "--porcelain", "--", "ios", "shared"], cwd=root, text=True)
    if dirty:
        raise RuntimeError("Use a clean disposable checkout; iOS/shared already has changes")
    output = (args.output or root / "artifacts/ios-update-mutations").resolve()
    output.mkdir(parents=True, exist_ok=False)
    simulator = None
    if args.suite in ("all", "app"):
        subprocess.run(["bash", "scripts/ios-project.sh"], cwd=root, check=True)
        simulator = device(root)
    evidence = {"source": actual, "runs": []}

    def check(name, suite, test=None, expect_failure=False):
        log = output / f"{name}.log"
        result = output / f"{name}.xcresult"
        if suite == "core":
            command = ["swift", "test", "--package-path", "ios/Core", "--filter", "LatencyMeterTests|ReportPartsTests|ReportStateClockTests"]
        else:
            selected = [f"PrivateGatewayTests/ActiveLatencyTests/{test}"] if test else ["PrivateGatewayTests/ActiveLatencyTests"]
            command = ["xcodebuild", "-quiet", "test", "-project", "ios/PrivateGateway.xcodeproj", "-scheme", "PrivateGateway",
                       "-destination", f"id={simulator}", "-skipPackagePluginValidation", "-resultBundlePath", str(result),
                       "-derivedDataPath", str(output / "DerivedData"), "-parallel-testing-enabled", "NO"]
            command += [f"-only-testing:{item}" for item in selected] + ["CODE_SIGNING_ALLOWED=NO"]
        code = run(command, root, log, timeout=900)
        summary = counts(suite, root, log, result)
        if summary["total"] <= 0 or summary["skipped"]:
            raise RuntimeError(f"Missing or skipped target tests: {name}: {summary}")
        accepted = (code != 0 and summary["failed"] > 0 and summary["assertion_failure"]) if expect_failure else (code == 0 and summary["failed"] == 0)
        evidence["runs"].append({"name": name, "suite": suite, "exit": code, "expected_failure": expect_failure,
                                 "accepted": accepted, **summary})
        (output / "proof.json").write_text(json.dumps(evidence, indent=2) + "\n")
        print(json.dumps(evidence["runs"][-1]), flush=True)
        if not accepted:
            raise RuntimeError(f"Wrong result for {name}; see {log}")

    suites = [name for name in ("core", "app") if args.suite in ("all", name)]
    for suite in suites:
        check("baseline-" + suite, suite)
    try:
        for name, suite, path, changed, test in mutations:
            file = root / path
            try:
                file.write_text(changed)
                check(name, suite, test, expect_failure=True)
            finally:
                file.write_text(originals[path])
                os.utime(file, None)
        for suite in suites:
            check("restored-" + suite, suite)
    finally:
        for path, original in originals.items():
            if (root / path).read_text() != original:
                (root / path).write_text(original)
                os.utime(root / path, None)
    subprocess.run(["git", "diff", "--exit-code", "--", "ios", "shared"], cwd=root, check=True)


if __name__ == "__main__":
    main()

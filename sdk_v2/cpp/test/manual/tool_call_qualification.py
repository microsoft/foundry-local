#!/usr/bin/env python3
"""Produce a versioned tool-calling qualification for one model and backend.

The runner composes, rather than replaces, the real-model protocol gate and the
real GitHub Copilot CLI coding-agent gate. Raw child artifacts stay in their
existing private directories. The top-level qualification contains fixed check
names, environment and artifact fingerprints, and links to local child runs.

Pass --genai-report to add the direct ORT GenAI layer produced by
benchmark/python/toolcalling/benchmark_toolcalling.py. Without it, the verdict
is explicitly scoped to Foundry HTTP and coding-agent behavior.
"""

from __future__ import annotations

import argparse
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import platform
import signal
import subprocess
import sys
import tempfile
import time
from urllib.parse import urlsplit
import uuid

from coding_agent_gate import ProcessTree, write_json
from tool_call_gate import cases as protocol_cases


SCRIPT_DIR = Path(__file__).resolve().parent
CPP_ROOT = SCRIPT_DIR.parents[1]
QUALIFICATION_ROOT = CPP_ROOT / "build" / "coding-agent-gate"
PROTOCOL_GATE = SCRIPT_DIR / "tool_call_gate.py"
CODING_GATE = SCRIPT_DIR / "coding_agent_gate.py"
FORMAT_VERSION = "foundry-tool-calling-qualification/v2"
GENAI_CASES_SHA256 = "02bf22f1b08610e89bb462b82aeeed32acbef552c42a37625bdb553bad905c3a"
GENAI_BENCHMARK_SHA256 = "2d5d59a992a60dbec87c93a147bccaf3eeef1f377de3cdd4a3311dee78e81603"
GENAI_BENCHMARK_COMMIT = "c64974d08ea719476964097d6196142073b00fe0"


def read_json(path: Path) -> dict:
    value = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(value, dict):
        raise ValueError(f"{path.name} must contain a JSON object")
    return value


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def command_output(command: list[str]) -> str | None:
    try:
        result = subprocess.run(command, check=True, capture_output=True, text=True, timeout=15)
    except (OSError, subprocess.SubprocessError):
        return None
    return result.stdout.strip() or None


def environment_fingerprint(backend: str, artifacts: list[Path]) -> dict:
    gpu = command_output([
        "nvidia-smi",
        "--query-gpu=name,compute_cap,driver_version,memory.total",
        "--format=csv,noheader",
    ])
    commit = command_output(["git", "-C", str(CPP_ROOT), "rev-parse", "HEAD"])
    dirty = command_output(["git", "-C", str(CPP_ROOT), "status", "--porcelain", "--untracked-files=all"])
    diff = subprocess.run(
        ["git", "-C", str(CPP_ROOT), "diff", "--binary", "HEAD", "--"],
        check=True, capture_output=True,
    ).stdout
    return {
        "backend": backend,
        "backend_source": "operator_request",
        "runtime_identity_verified": False,
        "artifact_binding_verified": False,
        "platform": platform.platform(),
        "python": platform.python_version(),
        "repository_commit": commit,
        "working_tree_dirty": bool(dirty),
        "working_tree_status": dirty,
        "working_tree_diff_sha256": hashlib.sha256(diff).hexdigest(),
        "working_tree_diff_includes_untracked": False,
        "gpu_inventory": gpu.splitlines() if gpu else [],
        "artifacts": [
            {"name": path.name, "size_bytes": path.stat().st_size, "sha256": sha256(path)}
            for path in artifacts
        ],
    }


def assess_genai_report(report: dict, model_id: str, backend: str, minimum_percent: float,
                        case_names: list[str], runner: str) -> dict:
    rows = report.get("results")
    names = [row.get("name") for row in rows] if isinstance(rows, list) and all(
        isinstance(row, dict) for row in rows
    ) else []
    successes = sum(row.get("end_to_end_correct") is True for row in rows) if names else 0
    percentage = round(100 * successes / len(case_names), 2) if case_names else None
    checks = {
        "end_to_end_mode": report.get("mode") == "end_to_end",
        "expected_model": report.get("model_id") == model_id,
        "expected_backend": report.get("execution_provider") == backend,
        "expected_runner": report.get("runner") == runner,
        "cases_present": type(report.get("cases")) is int and report["cases"] > 0,
        "all_case_results_present": (
            isinstance(report.get("results"), list)
            and report.get("cases") == len(report["results"])
        ),
        "expected_case_identities": names == case_names,
        "complete_case_verdicts": bool(names) and all(type(row.get("end_to_end_correct")) is bool for row in rows),
        "consistent_end_to_end_accuracy": percentage == report.get("end_to_end_correct_percent"),
        "minimum_end_to_end_accuracy": (
            isinstance(report.get("end_to_end_correct_percent"), (int, float))
            and report["end_to_end_correct_percent"] >= minimum_percent
        ),
    }
    return {
        "qualified": all(checks.values()),
        "checks": checks,
        "cases": report.get("cases"),
        "end_to_end_correct_percent": report.get("end_to_end_correct_percent"),
        "minimum_percent": minimum_percent,
        "model_id": report.get("model_id"),
        "runner": report.get("runner"),
    }


def retain_genai_report(source: Path, run: Path) -> tuple[dict, dict]:
    retained = run / "genai-report.json"
    retained.write_bytes(source.read_bytes())
    return read_json(retained), {
        "artifact": relative(retained, run),
        "size_bytes": retained.stat().st_size,
        "sha256": sha256(retained),
    }


def request_stop(process: subprocess.Popen) -> None:
    if process.poll() is not None:
        return
    try:
        if os.name == "nt":
            process.send_signal(signal.CTRL_BREAK_EVENT)
        else:
            process.terminate()
    except OSError:
        if process.poll() is None:
            process.terminate()


def run_command(command: list[str], stdout_path: Path, timeout: int) -> int:
    tree = ProcessTree()
    registry = tempfile.TemporaryDirectory(prefix="owned-processes-", dir=stdout_path.parent)
    environment = dict(os.environ, FOUNDRY_GATE_PROCESS_TREE_DIR=registry.name)
    try:
        with stdout_path.open("w", encoding="utf-8") as output:
            process = tree.start(command, stdout_path.parent, environment, output, subprocess.STDOUT)
            try:
                return process.wait(timeout=timeout)
            except subprocess.TimeoutExpired:
                request_stop(process)
                try:
                    process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    pass
                raise
    finally:
        try:
            tree.close()
        finally:
            try:
                if os.name != "nt":
                    for entry in Path(registry.name).iterdir():
                        try:
                            os.killpg(int(entry.name), signal.SIGKILL)
                        except ProcessLookupError:
                            pass
            finally:
                registry.cleanup()


def child_outcome(command: list[str], log: Path, timeout: int) -> dict:
    try:
        return {"exit_code": run_command(command, log, timeout), "timed_out": False, "failure": None}
    except subprocess.TimeoutExpired:
        return {"exit_code": None, "timed_out": True, "failure": "TimeoutExpired"}
    except OSError as error:
        log.with_suffix(".error.txt").write_text(str(error), encoding="utf-8")
        return {"exit_code": None, "timed_out": False, "failure": type(error).__name__}


def protocol_timeout(args: argparse.Namespace) -> int:
    if args.protocol_timeout_seconds is not None:
        return args.protocol_timeout_seconds
    # Every current case makes at most two sequential requests in each streaming mode.
    return len(list(protocol_cases())) * 2 * 2 * args.request_timeout_seconds + 60


def relative(path: Path, root: Path) -> str:
    return str(path.relative_to(root)).replace(os.sep, "/")


def run_protocol_gate(args: argparse.Namespace, run: Path, repetition: int) -> dict:
    output = run / f"protocol-{repetition:02d}"
    command = [
        sys.executable,
        str(PROTOCOL_GATE),
        "--endpoint",
        args.endpoint,
        "--model",
        args.model,
        "--output-dir",
        str(output),
        "--timeout-seconds",
        str(args.request_timeout_seconds),
    ]
    log = run / f"protocol-{repetition:02d}.log"
    outcome = child_outcome(command, log, protocol_timeout(args))
    summary = read_json(output / "summary.json") if (output / "summary.json").is_file() else {}
    return {
        **outcome,
        "qualified": (
            outcome["exit_code"] == 0 and summary.get("qualified") is True and summary.get("completed") is True
        ),
        "log": relative(log, run),
        "wall_timeout_seconds": protocol_timeout(args),
        "completed": summary.get("completed", False),
        "artifact": relative(output, run),
        "cases": len(summary.get("results", [])),
        "checks": [
            {"case": item["case"], "stream": item["stream"], "passed": item["passed"]}
            for item in summary.get("results", [])
        ],
    }


def run_coding_gate(args: argparse.Namespace, run: Path, repetition: int, profile: str) -> dict:
    parent = run / "coding"
    parent.mkdir(exist_ok=True)
    before = {path for path in parent.glob("run-*") if path.is_dir()}
    command = [
        sys.executable,
        str(CODING_GATE),
        "--endpoint",
        args.endpoint,
        "--model",
        args.model,
        "--output-dir",
        str(parent),
        "--schema-profile",
        profile,
        "--timeout-seconds",
        str(args.run_timeout_seconds),
        "--max-requests",
        str(args.max_requests),
        "--max-prompt-tokens",
        str(args.max_prompt_tokens),
        "--max-output-tokens",
        str(args.max_output_tokens),
    ]
    if args.copilot:
        command.extend(["--copilot", str(args.copilot)])
    log = run / f"coding-{repetition:02d}-{profile}.log"
    outcome = child_outcome(command, log, args.run_timeout_seconds + 60)
    created = {path for path in parent.glob("run-*") if path.is_dir()} - before
    child = created.pop() if len(created) == 1 else None
    summary_path = child / "summary.json" if child else None
    summary = read_json(summary_path) if summary_path and summary_path.is_file() else {}
    if not outcome["failure"] and not summary:
        outcome["failure"] = "missing_child_summary"
    return {
        **outcome,
        "qualified": outcome["exit_code"] == 0 and summary.get("qualified") is True,
        "profile": profile,
        "artifact": relative(child, run) if child else None,
        "log": relative(log, run),
        "http_requests": summary.get("http_requests"),
        "provider_error_events": summary.get("provider_error_events"),
        "checks": summary.get("checks", {}),
        "failure": outcome["failure"] or summary.get("failure"),
        "request_limit_reached": summary.get("request_limit_reached"),
        "http_status_counts": summary.get("http_status_counts", {}),
    }


def self_test() -> int:
    import unittest
    import tool_call_qualification_test

    suite = unittest.defaultTestLoader.loadTestsFromModule(tool_call_qualification_test)
    result = unittest.TextTestRunner(verbosity=2).run(suite)
    print(json.dumps({"self_test_passed": result.wasSuccessful(), "endpoint_qualification_performed": False,
                      "tests_run": result.testsRun}, indent=2))
    return 0 if result.wasSuccessful() else 1


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--endpoint", help="Loopback OpenAI-compatible base URL, including /v1")
    parser.add_argument("--model", help="Exact Foundry wire model ID")
    parser.add_argument("--backend", choices=["cuda", "cpu", "webgpu"], help="Required operator-requested backend")
    parser.add_argument("--output-dir", type=Path)
    parser.add_argument("--genai-report", type=Path)
    parser.add_argument("--genai-cases", type=Path, help="Reviewed full benchmark case file")
    parser.add_argument("--genai-benchmark", type=Path, help="Reviewed benchmark_toolcalling.py source")
    parser.add_argument("--genai-runner", choices=["engine", "generator"])
    parser.add_argument("--logical-model-id", help="identity that must match the direct GenAI report")
    parser.add_argument("--genai-min-percent", type=float, default=100.0)
    parser.add_argument("--repetitions", type=int, default=1)
    parser.add_argument(
        "--schema-profile",
        action="append",
        choices=["native", "minlength", "oneof"],
        dest="schema_profiles",
        help="Coding-agent schema profile; repeat to require multiple profiles (default: native)",
    )
    parser.add_argument("--artifact", action="append", type=Path, default=[], help="Binary or model file to fingerprint")
    parser.add_argument("--copilot", type=Path)
    parser.add_argument("--request-timeout-seconds", type=int, default=120)
    parser.add_argument("--run-timeout-seconds", type=int, default=600)
    parser.add_argument("--protocol-timeout-seconds", type=int, help="Suite wall limit; default covers all request budgets")
    parser.add_argument("--max-requests", type=int, default=24)
    parser.add_argument("--max-prompt-tokens", type=int, default=32768)
    parser.add_argument("--max-output-tokens", type=int, default=8192)
    parser.add_argument("--self-test", action="store_true")
    args = parser.parse_args()
    if args.self_test:
        return args
    if not args.endpoint or not args.model or not args.backend or args.output_dir is None:
        parser.error("--endpoint, --model, --backend, and --output-dir are required unless --self-test is selected")
    target = urlsplit(args.endpoint)
    try:
        local = target.hostname == "localhost" or ipaddress.ip_address(target.hostname or "").is_loopback
        port = target.port
    except ValueError:
        parser.error("--endpoint must be an unauthenticated loopback HTTP(S) API base URL")
    if (
        target.scheme not in {"http", "https"}
        or not local
        or target.username
        or target.password
        or target.query
        or target.fragment
        or (port is not None and not 1 <= port <= 65535)
    ):
        parser.error("--endpoint must be an unauthenticated loopback HTTP(S) API base URL")
    if not args.model.strip() or args.model.lower() == "auto" or any(ord(char) < 32 for char in args.model):
        parser.error("--model must be an explicit local model ID")
    args.output_dir = args.output_dir.expanduser().resolve()
    if not args.output_dir.is_relative_to(QUALIFICATION_ROOT.resolve()):
        parser.error("--output-dir must be beneath sdk_v2/cpp/build/coding-agent-gate")
    if args.repetitions <= 0:
        parser.error("--repetitions must be positive")
    if args.protocol_timeout_seconds is not None and args.protocol_timeout_seconds <= 0:
        parser.error("--protocol-timeout-seconds must be positive")
    if not 0 <= args.genai_min_percent <= 100:
        parser.error("--genai-min-percent must be between 0 and 100")
    if min(
        args.request_timeout_seconds,
        args.run_timeout_seconds,
        args.max_requests,
        args.max_prompt_tokens,
        args.max_output_tokens,
    ) <= 0:
        parser.error("timeouts, request limits, and token limits must be positive")
    args.schema_profiles = args.schema_profiles or ["native"]
    if len(set(args.schema_profiles)) != len(args.schema_profiles):
        parser.error("--schema-profile values must be unique")
    args.artifact = [path.expanduser().resolve(strict=True) for path in args.artifact]
    if any(not path.is_file() for path in args.artifact):
        parser.error("--artifact values must be files")
    if args.genai_report:
        args.genai_report = args.genai_report.expanduser().resolve(strict=True)
        if not args.logical_model_id or not args.logical_model_id.strip():
            parser.error("--logical-model-id is required with --genai-report")
        if not args.genai_cases or not args.genai_benchmark or not args.genai_runner:
            parser.error("--genai-cases, --genai-benchmark and --genai-runner are required with --genai-report")
        args.genai_cases = args.genai_cases.expanduser().resolve(strict=True)
        args.genai_benchmark = args.genai_benchmark.expanduser().resolve(strict=True)
    elif any((args.logical_model_id, args.genai_cases, args.genai_benchmark, args.genai_runner)):
        parser.error("direct GenAI options require --genai-report")
    if args.copilot:
        args.copilot = args.copilot.expanduser().resolve(strict=True)
    return args


def qualify(args: argparse.Namespace, run: Path) -> dict:
    result = {
        "format": FORMAT_VERSION,
        "contract_status": "experimental",
        "qualified": False,
        "scope": "cross-stack" if args.genai_report else "foundry",
        "model": args.model,
        "logical_model_id": args.logical_model_id,
        "environment": environment_fingerprint(args.backend, args.artifact),
        "requirements": {
            "repetitions": args.repetitions,
            "schema_profiles": args.schema_profiles,
            "genai_min_percent": args.genai_min_percent if args.genai_report else None,
            "request_timeout_seconds": args.request_timeout_seconds,
            "run_timeout_seconds": args.run_timeout_seconds,
            "protocol_timeout_seconds": protocol_timeout(args),
            "max_requests": args.max_requests,
            "max_prompt_tokens": args.max_prompt_tokens,
            "max_output_tokens": args.max_output_tokens,
        },
        "genai": None,
        "runs": [],
        "failure": None,
    }
    def save():
        write_json(run / "qualification.json", result)

    save()
    try:
        if args.genai_report:
            report, evidence = retain_genai_report(args.genai_report, run)
            source_evidence = []
            for path, expected, name in (
                (args.genai_cases, GENAI_CASES_SHA256, "genai-cases.json"),
                (args.genai_benchmark, GENAI_BENCHMARK_SHA256, "genai-benchmark.py"),
            ):
                retained = run / name
                retained.write_bytes(path.read_bytes())
                digest = sha256(retained)
                if digest != expected:
                    raise ValueError("unreviewed_direct_genai_inputs")
                source_evidence.append({"artifact": name, "sha256": digest})
            case_names = [case["name"] for case in read_json(run / "genai-cases.json")["cases"]]
            result["genai"] = assess_genai_report(
                report, args.logical_model_id, args.backend, args.genai_min_percent, case_names, args.genai_runner
            )
            result["genai"]["evidence"] = evidence
            result["genai"]["provenance"] = {
                "benchmark_commit": GENAI_BENCHMARK_COMMIT,
                "reviewed_inputs": source_evidence,
                "source": "operator_supplied",
                "execution_provenance_verified": False,
            }
            save()
            if not result["genai"]["qualified"]:
                raise ValueError("direct_genai_report_failed_preflight")
        for repetition in range(1, args.repetitions + 1):
            entry = {
                "repetition": repetition,
                "protocol": None,
                "coding": [],
                "qualified": False,
            }
            result["runs"].append(entry)
            save()
            entry["protocol"] = run_protocol_gate(args, run, repetition)
            save()
            for profile in args.schema_profiles:
                entry["coding"].append(run_coding_gate(args, run, repetition, profile))
                save()
            entry["qualified"] = entry["protocol"]["qualified"] and all(
                item["qualified"] for item in entry["coding"]
            )
            save()
        result["qualified"] = (
            all(item["qualified"] for item in result["runs"])
            and (result["genai"] is None or result["genai"]["qualified"])
        )
        if not result["qualified"]:
            result["failure"] = "qualification_checks_failed"
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        result["failure"] = type(error).__name__
        (run / "failure-detail.txt").write_text(str(error), encoding="utf-8")
    result["completed_at_epoch_seconds"] = int(time.time())
    save()
    return result


def main() -> int:
    args = parse_args()
    if args.self_test:
        return self_test()
    run = args.output_dir / ("qualification-" + time.strftime("%Y%m%d-%H%M%S") + "-" + uuid.uuid4().hex[:8])
    run.mkdir(parents=True)
    result = qualify(args, run)
    print(json.dumps({**result, "runs": [
        {
            "repetition": item["repetition"],
            "qualified": item["qualified"],
            "protocol": item["protocol"]["qualified"] if item["protocol"] else None,
            "coding": {run["profile"]: run["qualified"] for run in item["coding"]},
        }
        for item in result["runs"]
    ]}, indent=2))
    return 0 if result["qualified"] else 1


if __name__ == "__main__":
    raise SystemExit(main())

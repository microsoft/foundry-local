# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.
"""Offline qualification regressions; no model, server, or Copilot installation required."""

import argparse
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import time
import unittest
from unittest.mock import Mock, patch

import coding_agent_gate as coding
import tool_call_gate as protocol
import tool_call_qualification as qualification


class QualificationTest(unittest.TestCase):
    def setUp(self):
        qualification.QUALIFICATION_ROOT.mkdir(parents=True, exist_ok=True)
        directory = tempfile.TemporaryDirectory(dir=qualification.QUALIFICATION_ROOT)
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.args = argparse.Namespace(
            model="offline-model", backend="cpu", artifact=[], genai_report=None, logical_model_id=None,
            genai_cases=None, genai_benchmark=None, genai_runner=None,
            repetitions=1, schema_profiles=["native", "minlength"], genai_min_percent=100,
            request_timeout_seconds=120, run_timeout_seconds=600, protocol_timeout_seconds=None,
            max_requests=24, max_prompt_tokens=32768, max_output_tokens=8192,
            endpoint="http://127.0.0.1:5273/v1", copilot=None,
        )
        self.report = {
            "mode": "end_to_end", "model_id": "offline-model", "execution_provider": "cpu",
            "runner": "engine", "cases": 2, "end_to_end_correct_percent": 100.0,
            "results": [{"name": name, "end_to_end_correct": True} for name in ("first", "second")],
        }

    def assess(self, report):
        return qualification.assess_genai_report(report, "offline-model", "cpu", 100, ["first", "second"], "engine")

    def test_rejects_reduced_duplicate_wrong_runner_and_inconsistent_reports(self):
        self.assertTrue(self.assess(self.report)["qualified"])
        variants = [
            dict(self.report, model_id="other"), dict(self.report, execution_provider="cuda"),
            dict(self.report, runner="generator"), dict(self.report, mode="tool_call"),
            dict(self.report, cases=1, results=self.report["results"][:1]),
            dict(self.report, results=[self.report["results"][0]] * 2),
            dict(self.report, results=self.report["results"][::-1]),
            dict(self.report, end_to_end_correct_percent=99.9),
            dict(self.report, results=[{"name": name} for name in ("first", "second")]),
            dict(self.report, results=[{"name": name, "end_to_end_correct": False} for name in ("first", "second")]),
        ]
        for report in variants:
            with self.subTest(report=report):
                self.assertFalse(self.assess(report)["qualified"])

    def test_retains_exact_direct_report_and_fingerprint(self):
        source = self.root / "source.json"
        payload = json.dumps(self.report).encode()
        source.write_bytes(payload)
        report, evidence = qualification.retain_genai_report(source, self.root)
        self.assertEqual(report, self.report)
        self.assertEqual((self.root / evidence["artifact"]).read_bytes(), payload)
        self.assertEqual(evidence["sha256"], coding.digest(payload))
        self.assertEqual(evidence["size_bytes"], len(payload))

    def test_direct_report_rejected_before_inference(self):
        self.args.genai_report = self.root / "source.json"
        coding.write_json(self.args.genai_report, dict(self.report, model_id="other"))
        self.args.genai_cases = self.root / "cases.json"
        coding.write_json(self.args.genai_cases, {"cases": [{"name": "first"}, {"name": "second"}]})
        self.args.genai_benchmark = self.root / "benchmark.py"
        self.args.genai_benchmark.write_text("# offline fixture\n", encoding="utf-8")
        self.args.genai_runner = "engine"
        self.args.logical_model_id = "offline-model"
        with patch.object(qualification, "environment_fingerprint", return_value={}), \
                patch.object(qualification, "GENAI_CASES_SHA256", qualification.sha256(self.args.genai_cases)), \
                patch.object(qualification, "GENAI_BENCHMARK_SHA256", qualification.sha256(self.args.genai_benchmark)), \
                patch.object(qualification, "run_protocol_gate") as protocol_gate, \
                patch.object(qualification, "run_coding_gate") as coding_gate:
            result = qualification.qualify(self.args, self.root)
        self.assertFalse(result["qualified"])
        self.assertFalse(result["genai"]["checks"]["expected_model"])
        protocol_gate.assert_not_called()
        coding_gate.assert_not_called()
        self.assertEqual(len(result["genai"]["provenance"]["reviewed_inputs"]), 2)

    def test_unreviewed_direct_inputs_rejected_before_inference(self):
        self.args.genai_report = self.root / "source.json"
        coding.write_json(self.args.genai_report, self.report)
        self.args.genai_cases = self.root / "reduced-cases.json"
        coding.write_json(self.args.genai_cases, {"cases": [{"name": "first"}]})
        with patch.object(qualification, "environment_fingerprint", return_value={}), \
                patch.object(qualification, "run_protocol_gate") as gate:
            result = qualification.qualify(self.args, self.root)
        self.assertFalse(result["qualified"])
        gate.assert_not_called()
        self.assertIn("unreviewed_direct_genai_inputs", (self.root / "failure-detail.txt").read_text())

    def test_partial_coding_failure_retains_prior_results(self):
        with patch.object(qualification, "environment_fingerprint", return_value={}), \
                patch.object(qualification, "run_protocol_gate", return_value={"qualified": True}), \
                patch.object(qualification, "run_coding_gate", side_effect=[
                    {"qualified": True, "profile": "native", "artifact": "coding/native"},
                    subprocess.TimeoutExpired("owned-helper", 1),
                ]):
            qualification.qualify(self.args, self.root)
        saved = qualification.read_json(self.root / "qualification.json")
        self.assertFalse(saved["qualified"])
        self.assertTrue(saved["runs"][0]["protocol"]["qualified"])
        self.assertEqual(saved["runs"][0]["coding"][0]["artifact"], "coding/native")
        self.assertEqual(saved["requirements"]["max_requests"], 24)

    def test_coding_exit_and_timeout_without_child_keep_diagnostics(self):
        for outcome in (3, subprocess.TimeoutExpired("offline", 1)):
            with self.subTest(outcome=outcome), patch.object(
                qualification, "run_command", side_effect=[outcome]
            ):
                result = qualification.run_coding_gate(self.args, self.root, 1, "native")
            self.assertFalse(result["qualified"])
            self.assertIsNone(result["artifact"])
            self.assertEqual(result["log"], "coding-01-native.log")
            self.assertEqual(result["timed_out"], isinstance(outcome, subprocess.TimeoutExpired))
            self.assertEqual(result["exit_code"], None if result["timed_out"] else 3)
            self.assertEqual(result["failure"], "TimeoutExpired" if result["timed_out"] else "missing_child_summary")

    def test_protocol_timeout_keeps_completed_cases_and_uses_suite_budget(self):
        output = self.root / "protocol-01"
        output.mkdir()
        checks = [{"case": "parallel_calls", "stream": True, "passed": False}]
        coding.write_json(output / "summary.json", {"qualified": False, "completed": False, "results": checks})
        with patch.object(qualification, "run_command", side_effect=subprocess.TimeoutExpired("offline", 1)) as run:
            result = qualification.run_protocol_gate(self.args, self.root, 1)
        self.assertGreater(run.call_args.args[2], self.args.run_timeout_seconds)
        self.assertEqual(result["checks"], checks)
        self.assertFalse(result["qualified"])
        self.assertTrue(result["timed_out"])
        self.args.protocol_timeout_seconds = 42
        self.assertEqual(qualification.protocol_timeout(self.args), 42)

    def test_zero_provider_errors_dont_hide_strict_coding_failure(self):
        summary = {
            "qualified": False, "checks": {"exact_edit": False, "tests_pass": True},
            "failure": "qualification_checks_failed", "http_requests": 25, "provider_error_events": 0,
            "request_limit_reached": True,
        }

        def fake_child(command, log, timeout):
            output = Path(command[command.index("--output-dir") + 1]) / "run-offline"
            output.mkdir()
            coding.write_json(output / "summary.json", summary)
            return 1

        with patch.object(qualification, "run_command", side_effect=fake_child):
            result = qualification.run_coding_gate(self.args, self.root, 1, "native")
        self.assertFalse(result["qualified"])
        self.assertEqual(result["checks"], summary["checks"])
        self.assertTrue(result["request_limit_reached"])
        self.assertEqual(result["provider_error_events"], 0)

    def test_protocol_persists_first_result_when_next_case_is_interrupted(self):
        request = {"messages": [], "tools": []}
        message = {"tool_calls": [{"id": "call", "type": "function",
                                  "function": {"name": "lookup", "arguments": '{"city":"Paris"}'}}]}
        output = self.root / "protocol"
        argv = ["gate", "--endpoint", "http://127.0.0.1:1/v1", "--model", "offline", "--output-dir", str(output)]
        with patch.object(sys, "argv", argv), \
                patch.object(protocol, "cases", return_value=[("offline", request, [{"city": "Paris"}], None)]), \
                patch.object(protocol, "complete", side_effect=[(message, {}), KeyboardInterrupt]):
            with self.assertRaises(KeyboardInterrupt):
                protocol.main()
        saved = qualification.read_json(output / "summary.json")
        self.assertFalse(saved["completed"])
        self.assertFalse(saved["qualified"])
        self.assertEqual(len(saved["results"]), 1)
        self.assertTrue(saved["results"][0]["passed"])

    def test_atomic_save_preserves_previous_record_when_replace_fails(self):
        path = self.root / "qualification.json"
        coding.write_json(path, {"prior": True})
        with patch.object(Path, "replace", side_effect=OSError("interrupted")):
            with self.assertRaises(OSError):
                coding.write_json(path, {"prior": False})
        self.assertEqual(qualification.read_json(path), {"prior": True})
        self.assertFalse(list(self.root.glob("*.tmp")))

    def test_backend_required_and_all_loopback_forms_accepted(self):
        base = ["qualification", "--model", "offline", "--output-dir", str(self.root)]
        for host in ("localhost", "127.0.0.1", "[::1]"):
            argv = base + ["--endpoint", f"http://{host}:5273/v1"]
            with patch.object(sys, "argv", argv + ["--backend", "cpu"]):
                self.assertEqual(qualification.parse_args().backend, "cpu")
            with patch.object(sys, "argv", argv), self.assertRaises(SystemExit):
                qualification.parse_args()

    def test_windows_console_signal_failure_falls_back_to_terminate(self):
        process = Mock()
        process.poll.return_value = None
        process.send_signal.side_effect = OSError("no console")
        with patch.object(qualification.os, "name", "nt"), \
                patch.object(signal, "CTRL_BREAK_EVENT", 1, create=True):
            qualification.request_stop(process)
        process.terminate.assert_called_once()

    def test_fingerprint_records_dirty_diff_without_claiming_artifact_binding(self):
        artifact = self.root / "binary"
        artifact.write_bytes(b"binary")
        with patch.object(qualification, "command_output", side_effect=[None, "commit", " M source.py"]), \
                patch.object(qualification.platform, "platform", return_value="offline-platform"), \
                patch.object(qualification.subprocess, "run", return_value=Mock(stdout=b"diff")):
            result = qualification.environment_fingerprint("cpu", [artifact])
        self.assertTrue(result["working_tree_dirty"])
        self.assertEqual(result["working_tree_diff_sha256"], coding.digest(b"diff"))
        self.assertFalse(result["artifact_binding_verified"])

    def test_timeout_waits_for_ready_helper_and_reaps_owned_child(self):
        ready = self.root / "ready"
        helper = (
            "import pathlib,signal,subprocess,sys,time\n"
            "child=subprocess.Popen([sys.executable,'-c','import time;time.sleep(60)'])\n"
            "def stop(*unused):\n"
            " child.terminate();child.wait();sys.exit(0)\n"
            "signal.signal(signal.SIGTERM,stop)\n"
            "if hasattr(signal,'SIGBREAK'):signal.signal(signal.SIGBREAK,stop)\n"
            f"pathlib.Path({str(ready)!r}).write_text(str(child.pid))\n"
            "time.sleep(60)\n"
        )
        start = coding.ProcessTree.start

        def start_ready(tree, *args, **kwargs):
            process = start(tree, *args, **kwargs)
            deadline = time.monotonic() + 30
            while not ready.exists() and process.poll() is None and time.monotonic() < deadline:
                time.sleep(0.02)
            self.assertTrue(ready.exists(), "helper failed to become ready within 30 seconds")
            return process

        with patch.object(coding.ProcessTree, "start", start_ready):
            with self.assertRaises(subprocess.TimeoutExpired):
                qualification.run_command([sys.executable, "-c", helper], self.root / "timeout.log", 0.1)
        self.assertTrue(ready.exists())
        if os.name != "nt":
            with self.assertRaises(ProcessLookupError):
                os.kill(int(ready.read_text()), 0)

    def test_async_descendants_cannot_mutate_workspace_during_verification(self):
        marker = self.root / "late-write"
        descendant = f"import pathlib,time;time.sleep(0.5);pathlib.Path({str(marker)!r}).write_text('late')"
        parent = (
            f"import subprocess,sys;subprocess.Popen([sys.executable,'-c',{descendant!r}]);"
            "sys.exit(0)"
        )
        # Exercise the outer orchestrator as well as the inner coding-client tree.
        helper = (
            "import os,pathlib,sys,time\n"
            f"sys.path.insert(0,{str(qualification.SCRIPT_DIR)!r})\n"
            "from coding_agent_gate import run_process\n"
            f"run_process([sys.executable,'-c',{parent!r}],pathlib.Path({str(self.root)!r}),"
            f"dict(os.environ),pathlib.Path({str(self.root / 'client')!r}),time.monotonic()+10)\n"
            "time.sleep(1)\n"
            f"sys.exit(2 if pathlib.Path({str(marker)!r}).exists() else 0)\n"
        )
        self.assertEqual(qualification.run_command(
            [sys.executable, "-c", helper], self.root / "async.log", 20), 0)
        self.assertFalse(marker.exists())

    def test_outer_hard_timeout_stops_nested_isolated_client(self):
        ready = self.root / "ready"
        marker = self.root / "late-write"
        client = (
            f"import pathlib,time;pathlib.Path({str(ready)!r}).touch();"
            f"time.sleep(6.5);pathlib.Path({str(marker)!r}).touch()"
        )
        helper = (
            "import os,pathlib,signal,sys,time\n"
            f"sys.path.insert(0,{str(qualification.SCRIPT_DIR)!r})\n"
            "from coding_agent_gate import run_process\n"
            "signal.signal(signal.SIGTERM,signal.SIG_IGN)\n"
            "if hasattr(signal,'SIGBREAK'):signal.signal(signal.SIGBREAK,signal.SIG_IGN)\n"
            f"run_process([sys.executable,'-c',{client!r}],pathlib.Path({str(self.root)!r}),"
            f"dict(os.environ),pathlib.Path({str(self.root / 'client')!r}),time.monotonic()+20)\n"
        )
        start = coding.ProcessTree.start

        def start_ready(tree, *args, **kwargs):
            process = start(tree, *args, **kwargs)
            deadline = time.monotonic() + 30
            while not ready.exists() and process.poll() is None and time.monotonic() < deadline:
                time.sleep(0.02)
            self.assertTrue(ready.exists(), "nested client failed to become ready within 30 seconds")
            return process

        with patch.object(coding.ProcessTree, "start", start_ready):
            with self.assertRaises(subprocess.TimeoutExpired):
                qualification.run_command([sys.executable, "-c", helper], self.root / "timeout.log", 0.1)
        time.sleep(2)
        self.assertFalse(marker.exists())


if __name__ == "__main__":
    unittest.main()

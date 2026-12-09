import importlib.util
import hashlib
import json
import os
import sys
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch
from types import SimpleNamespace

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import cloud_diagnostics as cloud
import release_update
import server


class CloudDiagnosticsTests(unittest.TestCase):
    def test_only_operational_lines_are_allowed(self):
        prefix = "2026-12-09T12:30:00+08:00 "
        self.assertIsNotNone(cloud.safe_line(prefix + "verify-and-reply: InvalidOperationException (MoveNext)"))
        self.assertIsNotNone(cloud.safe_line(prefix + "verify-and-group: InvalidOperationException button-chat-info-hit-test-failed (ClickVisibleButton)"))
        self.assertIsNone(cloud.safe_line(prefix + "Message from Peter: secret"))
        self.assertIsNone(cloud.safe_line(prefix + "Contact lookup: 私人姓名"))
        self.assertIsNone(cloud.safe_line("not a timestamp"))
        self.assertIsNotNone(cloud.safe_line(prefix + "Inbox stage: queued-reply."))
        self.assertIsNotNone(cloud.safe_line(prefix + "Worker stage: account-verified."))
        self.assertIsNotNone(cloud.safe_line(prefix + "Group rename recovery: claimed recorded group."))
        self.assertIsNotNone(cloud.safe_line(prefix + "group-rename-recovery: InvalidOperationException (MoveNext)"))
        self.assertIsNone(cloud.safe_line(prefix + "Group rename recovery: private customer data."))

    def test_group_diagnostics_upload_without_names_or_message_content(self):
        prefix = "2026-12-09T12:30:00+08:00 "
        events = ["customer-check-started", "customer-check-completed", "message-check-completed",
                  "plan-ready", "creation-started", "creation-failed-adviser-match-not-found",
                  "creation-failed-adviser-match-ambiguous", "members-check-completed",
                  "welcome-confirmed", "rename-completed", "failed-prepare",
                  "failure-reason-button-chat-info-hit-test-failed", "failure-reason-no-clickable-point",
                  "failure-type-NullReferenceException", "failure-base-type-COMException",
                  "failure-hr-80070005", "failure-site-activate-button", "failure-click-step-hit-test",
                  "failure-click-action-chat-info-retry", "failure-point-window-same-window",
                  "failure-foreground-window-other-process", "chat-info-verified-fallback",
                  "member-picker-verified-fallback", "button-verification-chat-info-ancestor-clipped-widget",
                  "button-verification-chat-info-overlap-button-other", "button-recheck-member-child-dialog",
                  "button-verification-chat-info-overlap-pane-other-class-123456abcdef-parent-view-parentclass-fedcba654321-partial"]
        lines = [prefix + f"Worker stage: group-{event} event=1a2b3c4d5e6f elapsed_ms=1234."
                 for event in events]
        with TemporaryDirectory() as directory:
            data = Path(directory)
            (data / "automation-worker.log").write_text("\n".join(lines) + "\n", encoding="utf-8")
            with patch.object(cloud, "post", return_value={"ok": True}) as send:
                cloud.upload_once(data, "token", "device", "https://example.invalid")
            self.assertEqual(send.call_args.args[1]["lines"], lines)
            self.assertTrue(all(cloud.safe_line(line) for line in lines))

    def test_detailed_events_never_include_message_or_unvalidated_fields(self):
        with TemporaryDirectory() as directory, patch.object(server, "DATA", Path(directory)):
            data = Path(directory)
            (data / "cloud-diagnostics-enabled").touch()
            identifier = "a" * 64
            server.app_diagnostic("model-first-finished", elapsed_ms=1780, version="0.1.76", event_id=identifier)
            server.app_diagnostic("model-first-finished", elapsed_ms="private text", version="secret token", event_id="private text")
            server.app_diagnostic("private customer message")
            lines = (data / "automation-app.log").read_text(encoding="ascii").splitlines()
            self.assertEqual(len(lines), 2)
            self.assertIn("elapsed_ms=1780 version=0.1.76", lines[0])
            self.assertIn("event=" + hashlib.sha256(identifier.encode()).hexdigest()[:12], lines[0])
            self.assertNotIn(identifier, lines[0])
            self.assertNotIn("event=", lines[1])
            self.assertNotIn("private", " ".join(lines))
            self.assertNotIn("secret", " ".join(lines))
            self.assertTrue(all(cloud.safe_line(line) for line in lines))

    def test_model_diagnostics_record_stages_without_content(self):
        config = {"instruction": "", "mimicTone": True, "historyProfile": "", "tone": ""}
        with TemporaryDirectory() as directory, patch.object(server, "DATA", Path(directory)):
            data = Path(directory)
            (data / "cloud-diagnostics-enabled").touch()
            with patch.object(server, "request_model", side_effect=["<lookup>private query</lookup>", "正常回复"]) as model, \
                 patch.object(server, "relevant_sections", return_value=[]):
                result, _, _ = server.model_reply(config, "私人来信", [], False)
            self.assertEqual(result, "正常回复")
            prompt = model.call_args_list[0].args[1][0]["content"]
            self.assertIn("不要无故道歉", prompt)
            self.assertIn("依据当前对话、资料和通用知识回答", prompt)
            lines = (data / "automation-app.log").read_text(encoding="ascii")
            for event in ("model-first-started", "model-first-finished", "model-search-requested",
                          "model-search-empty", "model-rewrite-started", "model-rewrite-finished",
                          "model-answer-rewrite"):
                self.assertIn(event, lines)
            self.assertIn("elapsed_ms=", lines)
            self.assertNotIn("private", lines)
            self.assertTrue(all(cloud.safe_line(line) for line in lines.splitlines()))

    def test_reply_delay_question_uses_personal_context_without_inventing_excuses(self):
        config = {"instruction": "", "mimicTone": True, "historyProfile": "", "tone": ""}
        with patch.object(server, "request_model", return_value="抱歉，回晚了。") as model, \
             patch.object(server, "app_diagnostic"):
            answer, _, _ = server.model_reply(config, "为什么回复这么慢？", [], False)
        self.assertEqual(answer, "抱歉，回晚了。")
        prompt = model.call_args.args[1][0]["content"]
        self.assertIn("不要说‘我不知道自己为什么回复慢’", prompt)
        self.assertIn("没有可靠依据时不要编造", prompt)
        self.assertIn("若还有其他问题，继续回答", prompt)

    def test_app_and_worker_logs_have_independent_cursors(self):
        with TemporaryDirectory() as directory:
            data = Path(directory)
            prefix = "2026-12-09T12:30:00+08:00 "
            (data / "automation-worker.log").write_text(prefix + "Worker stage: account-verified.\n", encoding="utf-8")
            (data / "automation-app.log").write_text(prefix + "Inbox stage: queued-reply.\n", encoding="utf-8")
            with patch.object(cloud, "post", return_value={"ok": True}) as send:
                cloud.upload_once(data, "token", "device", "https://example.invalid")
                cloud.upload_once(data, "token", "device", "https://example.invalid", source="app")
                cloud.upload_once(data, "token", "device", "https://example.invalid")
                cloud.upload_once(data, "token", "device", "https://example.invalid", source="app")
                self.assertEqual(send.call_count, 2)
                self.assertIn("Worker stage:", send.call_args_list[0].args[1]["lines"][0])
                self.assertIn("Inbox stage:", send.call_args_list[1].args[1]["lines"][0])

    def test_failed_upload_keeps_the_cursor_and_success_advances_it(self):
        with TemporaryDirectory() as directory:
            data = Path(directory)
            line = "2026-12-09T12:30:00+08:00 Contact lookup: conversation not found.\n"
            (data / "automation-worker.log").write_text(line + "private message\n", encoding="utf-8")
            with patch.object(cloud, "post", side_effect=OSError("offline")):
                with self.assertRaises(OSError):
                    cloud.upload_once(data, "test-token", "test-device", "https://example.invalid")
            self.assertFalse((data / "cloud-diagnostics-cursor.json").exists())
            with patch.object(cloud, "post", return_value={"ok": True}) as send:
                cloud.upload_once(data, "test-token", "test-device", "https://example.invalid")
                self.assertEqual(send.call_args.args[1]["lines"], [line.strip()])
                cloud.upload_once(data, "test-token", "test-device", "https://example.invalid")
                send.assert_called_once()

    @unittest.skipUnless(os.name == "nt", "Windows DPAPI")
    def test_device_secret_is_encrypted_and_persistent(self):
        with TemporaryDirectory() as directory:
            data = Path(directory)
            token, device = cloud.load_device(data)
            self.assertEqual(cloud.load_device(data), (token, device))
            self.assertNotIn(token, (data / "cloud-diagnostics-device.json").read_text())
            self.assertEqual((data / "cloud-diagnostics-id.txt").read_text().strip(), device)

    def test_existing_updater_manifest_is_unchanged_and_module_is_packaged(self):
        self.assertEqual(len(release_update.FILES), 5)
        packed = release_update.packaged_server(Path(__file__).resolve().parents[1])
        compile(packed, "server.py", "exec")
        self.assertIn("class Blob(ctypes.Structure)", packed)

    def test_sink_requires_approved_device_and_rejects_message_content(self):
        class Devices:
            enabled = False
            def get_item(self, **kwargs):
                return {"Item": {"enabled": {"BOOL": True}}} if self.enabled else {}

        class Logs:
            exceptions = SimpleNamespace(ResourceAlreadyExistsException=type("AlreadyExists", (Exception,), {}))
            def __init__(self): self.events = []
            def create_log_stream(self, **kwargs): pass
            def put_log_events(self, **kwargs): self.events.extend(kwargs["logEvents"])

        devices, logs = Devices(), Logs()
        fake_boto = SimpleNamespace(client=lambda name: devices if name == "dynamodb" else logs)
        spec = importlib.util.spec_from_file_location("test_diagnostic_lambda",
                Path(__file__).resolve().parents[1] / "infrastructure" / "diagnostic_lambda.py")
        module = importlib.util.module_from_spec(spec)
        with patch.dict(sys.modules, {"boto3": fake_boto}), patch.dict(os.environ, {"DEVICE_TABLE": "test", "LOG_GROUP": "test"}):
            spec.loader.exec_module(module)
            token = "a" * 64
            device = hashlib.sha256(token.encode()).hexdigest()
            def send(payload, bearer=token):
                event = {"body": json.dumps(payload), "headers": {"authorization": "Bearer " + bearer}}
                return module.handler(event, None)
            line = "2026-12-09T12:30:00+08:00 Contact lookup: conversation not found."
            timing = "2026-12-09T12:30:00+08:00 Inbox stage: model-first-finished elapsed_ms=1780."
            group = "2026-12-09T12:30:00+08:00 Worker stage: group-creation-failed-adviser-match-not-found event=1a2b3c4d5e6f elapsed_ms=1234."
            payload = {"action": "upload", "device": device, "lines": [line, timing, group]}
            self.assertEqual(send(payload)["statusCode"], 403)
            devices.enabled = True
            self.assertEqual(send(payload, "b" * 64)["statusCode"], 403)
            self.assertEqual(send(payload | {"lines": ["2026-12-09T12:30:00+08:00 Message: hello"]})["statusCode"], 400)
            self.assertEqual(send(payload)["statusCode"], 200)
            self.assertEqual([event["message"] for event in logs.events], [line, timing, group])


if __name__ == "__main__":
    unittest.main()

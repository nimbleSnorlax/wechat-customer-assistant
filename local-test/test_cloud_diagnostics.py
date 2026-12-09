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


class CloudDiagnosticsTests(unittest.TestCase):
    def test_only_operational_lines_are_allowed(self):
        prefix = "2026-12-09T12:30:00+08:00 "
        self.assertIsNotNone(cloud.safe_line(prefix + "verify-and-reply: InvalidOperationException (MoveNext)"))
        self.assertIsNone(cloud.safe_line(prefix + "Message from Peter: secret"))
        self.assertIsNone(cloud.safe_line(prefix + "Contact lookup: 私人姓名"))
        self.assertIsNone(cloud.safe_line("not a timestamp"))
        self.assertIsNotNone(cloud.safe_line(prefix + "Inbox stage: queued-reply."))
        self.assertIsNotNone(cloud.safe_line(prefix + "Worker stage: account-verified."))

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
            payload = {"action": "upload", "device": device, "lines": [line]}
            self.assertEqual(send(payload)["statusCode"], 403)
            devices.enabled = True
            self.assertEqual(send(payload, "b" * 64)["statusCode"], 403)
            self.assertEqual(send(payload | {"lines": ["2026-12-09T12:30:00+08:00 Message: hello"]})["statusCode"], 400)
            self.assertEqual(send(payload)["statusCode"], 200)
            self.assertEqual([event["message"] for event in logs.events], [line])


if __name__ == "__main__":
    unittest.main()

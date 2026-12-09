import hashlib
import json
import ssl
import subprocess
import sys
import time
import unittest
import urllib.error
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Event, Lock
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import server


class HistoryReaderTests(unittest.TestCase):
    def test_slow_style_reader_does_not_block_background_reader(self):
        started = Event()
        release = Event()
        caches = []

        def run_local(command, timeout, input_text=None):
            if input_text is None:
                stdout = "[]"
            else:
                selection = json.loads(input_text)
                self.assertEqual(selection["mode"], "style")
                cache = Path(selection["historyCache"])
                self.assertTrue(cache.is_dir())
                caches.append(cache)
                started.set()
                self.assertTrue(release.wait(5))
                stdout = '{"chatSamples": [["sample"]], "partial": false}'
            return subprocess.CompletedProcess(command, 0, stdout)

        source = {"historyAvailable": True, "profile": "fixture-owner"}
        with (patch.multiple(server, CLI=Path(__file__), CLI_LOCK=Lock()),
              patch.object(server, "history_source", return_value=source),
              patch.object(server, "active_reader_config", return_value=Path("fixture.json")),
              patch.object(server, "run_local", side_effect=run_local), ThreadPoolExecutor() as pool):
            analysis = pool.submit(server.read_style_samples, ["fixture-customer"], 7)
            try:
                self.assertTrue(started.wait(3))
                reception = pool.submit(server.wechat_cli, "sessions", timeout=1)
                self.assertEqual(reception.result(timeout=2), [])
                self.assertFalse(analysis.done())
            finally:
                release.set()
            self.assertEqual(analysis.result(timeout=2)["chatSamples"], [["sample"]])
        self.assertFalse(caches[0].exists())

    def test_receive_retry_status_returns_to_background_or_expires(self):
        with patch.multiple(server, AUTOMATION_STATUS={}, AUTOMATION_PAUSED=Event()):
            for kind in ("reply", "group"):
                server.report_automation_status({"kind": kind, "state": "receive_retrying"})
            self.assertEqual(server.read_automation_status(), {
                "paused": False, "reply": "receive_retrying", "group": "receive_retrying",
            })
            with patch.object(server.time, "monotonic", return_value=time.monotonic() + 31):
                self.assertEqual(server.read_automation_status(), {"paused": False, "reply": "offline", "group": "offline"})
            for kind in ("reply", "group"):
                server.report_automation_status({"kind": kind, "state": "background"})
            self.assertEqual(server.read_automation_status(), {
                "paused": False, "reply": "background", "group": "background",
            })

    def test_history_tone_does_not_restart_receiver_and_existing_replies_can_resume(self):
        owner = "fixture-owner"
        customer = "fixture-customer"
        text = "fixture message"
        stamp = int(time.time()) - 20
        text_hash = hashlib.sha256(text.encode()).hexdigest()
        event = hashlib.sha256(f"background\n{customer}\n{stamp}\n{text_hash}".encode()).hexdigest()
        session = {"username": customer, "is_group": False, "timestamp": stamp, "last_message": text, "msg_type": "文本"}
        verified = {customer: {"timestamp": stamp, "text": text}}
        failed = server.AppError("Read failed", 503)
        with TemporaryDirectory() as directory:
            account = {"directory": Path(directory), "source": {"profile": owner, "historyAvailable": True}}
            with (patch.multiple(server, ACTIVE_ACCOUNT=account, CLI=Path(__file__), AUTOMATION_PAUSED=Event(),
                                 BACKGROUND_INBOX={"revision": None}),
                  patch.object(server, "reader_files_current", return_value=True),
                  patch.object(server, "background_sessions", return_value=[session]),
                  patch.object(server, "read_background_texts", side_effect=[failed, verified])):
                server.init_database()
                with closing(server.database()) as db, db:
                    reply = {"enabled": True, "targets": [{"id": customer, "name": "Test customer"}],
                             "historyProfile": "Previous learned tone"}
                    db.execute("INSERT INTO settings VALUES ('reply', ?)", (json.dumps(reply),))
                settings = server.read_settings()
                legacy = server.automation_revision(settings, legacy=True)
                current = server.automation_revision(settings)
                self.assertNotEqual(legacy, current)
                with closing(server.database()) as db, db:
                    db.execute("INSERT INTO reply_jobs (id, recipient, text, state, revision) VALUES (?, ?, ?, 'ready', ?)",
                               (event, "Test customer", "Test reply", legacy))
                    db.execute("INSERT INTO reply_holds VALUES (?, ?, ?, ?, ?, ?)",
                               ("held-fixture", owner, customer, customer, legacy, text_hash))

                with self.assertRaisesRegex(server.AppError, "Read failed"):
                    server.collect_background_messages(server.BACKGROUND_INBOX)
                server.collect_background_messages(server.BACKGROUND_INBOX)
                found = server.next_background_message(current)
                self.assertEqual(found["eventId"], event)
                with closing(server.database()) as db:
                    for table in ("reply_jobs", "reply_holds"):
                        self.assertEqual(db.execute(f"SELECT revision FROM {table}").fetchone()[0], current)
                server.save_history_tone(tone="New learned tone")
                self.assertEqual(server.automation_revision(server.read_settings()), current)
                settings["reply"]["enabled"] = False
                self.assertNotEqual(server.automation_revision(settings), current)


class HistoryModelTests(unittest.TestCase):
    @staticmethod
    def failure(cause):
        error = server.AppError("Model request failed", 502)
        error.__cause__ = cause
        return error

    def test_connection_drop_and_rate_limit_recover_in_the_same_batch(self):
        failed = self.failure(ConnectionResetError())
        limited = self.failure(urllib.error.HTTPError("", 429, "", {"Retry-After": "7"}, None))
        wait_to_retry = Mock()
        with patch.object(server, "request_model", side_effect=[failed, limited, "valid reply"]) as request:
            self.assertEqual(server.request_history_model({}, [], wait_to_retry=wait_to_retry), "valid reply")
            self.assertEqual(request.call_count, 3)
        self.assertEqual([call.args[0] for call in wait_to_retry.call_args_list], [2, 7])

    def test_nontransient_failures_and_long_retry_after_stop_immediately(self):
        for cause in (urllib.error.HTTPError("", 401, "", {}, None),
                      urllib.error.URLError(ssl.SSLCertVerificationError()),
                      urllib.error.HTTPError("", 429, "", {"Retry-After": "60"}, None)):
            with self.subTest(cause=cause):
                wait_to_retry = Mock()
                with patch.object(server, "request_model", side_effect=self.failure(cause)) as request:
                    with self.assertRaises(server.AppError):
                        server.request_history_model({}, [], wait_to_retry=wait_to_retry)
                    request.assert_called_once()
                wait_to_retry.assert_not_called()

    def test_retries_are_bounded_and_stop_when_cancelled(self):
        failed = self.failure(TimeoutError())
        with patch.object(server, "request_model", side_effect=failed) as request:
            with self.assertRaisesRegex(server.AppError, "已自动重试 2 次"):
                server.request_history_model({}, [], wait_to_retry=Mock())
            self.assertEqual(request.call_count, 3)
        with patch.object(server, "request_model", side_effect=failed) as request:
            with self.assertRaises(InterruptedError):
                server.request_history_model({}, [], wait_to_retry=Mock(side_effect=InterruptedError))
            request.assert_called_once()


if __name__ == "__main__":
    unittest.main()

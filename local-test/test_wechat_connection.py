import subprocess
import sys
import unittest
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from threading import Event, Lock, Thread
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import server


class WeChatConnectionTests(unittest.TestCase):
    def setUp(self):
        self.account = {"key": "fixture-account", "source": {"name": "Test WeChat", "profile": "fixture"},
                        "processId": 41}
        self.initial = {"windows": 1, "processId": 41, "windowHandle": 82, "connectionChecking": False}
        self.enterContext(patch.multiple(
            server, ACTIVE_ACCOUNT=self.account, STATUS_CACHE=(100, self.initial), STATUS_LAST_CONFIRMED=100,
            READER_SETUP={"state": "ready", "pid": 41, "generation": "fixture", "retryAt": 0},
            STATUS_LOCK=Lock(), STATUS_PROBE_LOCK=Lock(), BACKGROUND_LOCK=Lock(), AUTOMATION_LOCK=Lock(),
            SDK_CHILD=None, BACKGROUND_INBOX={}, AUTOMATION_STATUS={}, GROUP_WORKER_TOKEN="fixture-token",
            AUTOMATION_PAUSED=Event(), WORKBENCH_EXIT=Event(),
        ))
        self.enterContext(patch.object(server, "reader_files_current", return_value=True))
        self.worker_setup = self.enterContext(patch.object(server.threading, "Thread"))

    def test_short_misses_preserve_the_account_and_worker(self):
        missing = {"windows": 0, "clientProcessIds": [41]}
        for now in (108, 111):
            server.apply_wechat_probe(missing, now, False)
            self.assertTrue(server.STATUS_CACHE[1]["connectionChecking"])
            self.assertIs(server.ACTIVE_ACCOUNT, self.account)
        server.apply_wechat_probe(self.initial, 114, False)
        self.assertFalse(server.STATUS_CACHE[1]["connectionChecking"])
        self.assertEqual(server.GROUP_WORKER_TOKEN, "fixture-token")
        self.worker_setup.assert_not_called()

    def test_same_hidden_window_preserves_connection_over_multiple_checks(self):
        hidden = {"windows": 0, "clientProcessIds": [41],
                  "inactiveMainWindows": [{"processId": 41, "windowHandle": 82}]}
        for now in range(108, 180, 8):
            server.apply_wechat_probe(hidden, now, False)
            self.assertTrue(server.STATUS_CACHE[1]["windowInBackground"])
            self.assertFalse(server.STATUS_CACHE[1]["connectionChecking"])
            self.assertIs(server.ACTIVE_ACCOUNT, self.account)
        self.worker_setup.assert_not_called()

    def test_hidden_window_for_another_handle_does_not_extend_the_connection(self):
        hidden = {"windows": 0, "clientProcessIds": [41],
                  "inactiveMainWindows": [{"processId": 41, "windowHandle": 99}]}
        for now in (108, 111, 114):
            server.apply_wechat_probe(hidden, now, False)
        self.assertIsNone(server.ACTIVE_ACCOUNT)
        self.assertEqual(server.STATUS_CACHE[1]["windows"], 0)

    def test_closed_process_disconnects_immediately(self):
        server.apply_wechat_probe({"windows": 0, "clientProcessIds": [63]}, 108, False)
        self.assertIsNone(server.ACTIVE_ACCOUNT)
        self.assertNotEqual(server.GROUP_WORKER_TOKEN, "fixture-token")
        self.worker_setup.assert_not_called()

    def test_multiple_signed_in_clients_clear_the_binding(self):
        server.apply_wechat_probe({"windows": 2, "clientProcessIds": [41, 63]}, 108, False)
        self.assertIsNone(server.ACTIVE_ACCOUNT)
        self.assertEqual(server.STATUS_CACHE[1]["windows"], 2)
        self.worker_setup.assert_not_called()

    def test_window_replacement_in_same_process_requires_account_verification(self):
        server.apply_wechat_probe(self.initial | {"windowHandle": 99}, 108, False)
        self.assertIsNone(server.ACTIVE_ACCOUNT)
        self.assertEqual(server.READER_SETUP["state"], "preparing")
        self.assertEqual(self.worker_setup.call_args.kwargs["args"][0], 41)

    def test_forced_identify_keeps_the_verified_account_while_it_rechecks(self):
        server.apply_wechat_probe(self.initial, 108, True)
        self.assertIs(server.ACTIVE_ACCOUNT, self.account)
        self.assertEqual(server.READER_SETUP["state"], "preparing")
        self.assertEqual(server.GROUP_WORKER_TOKEN, "fixture-token")
        server.apply_wechat_probe(self.initial, 112, True)
        self.worker_setup.assert_called_once()

    def test_slow_probe_does_not_block_another_status_request(self):
        started = Event()
        release = Event()

        def slow_probe(*_):
            started.set()
            if not release.wait(5):
                raise subprocess.TimeoutExpired("fixture", 5)
            return self.initial

        with (patch.multiple(server, SDK=Path(__file__), DOTNET=Path(__file__)),
              patch.object(server, "sdk_response", side_effect=slow_probe) as probe,
              patch.object(server.threading, "Thread", Thread),
              ThreadPoolExecutor() as executor):
            first = executor.submit(server.read_account)
            try:
                self.assertTrue(started.wait(3))
                cached = executor.submit(server.read_account).result(timeout=2)
                self.assertEqual(cached["accountKey"], "fixture-account")
                self.assertFalse(first.done())
            finally:
                release.set()
            first.result(timeout=3)
        probe.assert_called_once()


if __name__ == "__main__":
    unittest.main()

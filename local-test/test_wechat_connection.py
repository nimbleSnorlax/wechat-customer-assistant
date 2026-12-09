import subprocess
import sys
import unittest
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Event, Lock, Thread
from unittest.mock import Mock, patch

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
            SDK_CHILD=None, BACKGROUND_INBOX={}, BACKGROUND_RECOVERY=None, AUTOMATION_STATUS={}, GROUP_WORKER_TOKEN="fixture-token",
            AUTOMATION_PAUSED=Event(), WORKBENCH_EXIT=Event(), UIA_ACTIVATION_RETRY_AT=0.0,
            SDK_WINDOW_LOCK=Lock(),
        ))
        self.enterContext(patch.object(server, "reader_files_current", return_value=True))
        self.worker_setup = self.enterContext(patch.object(server.threading, "Thread"))

    def test_unreadable_single_window_is_activated_then_verified(self):
        missing = {"windows": 0, "clientProcessIds": [41], "accessibilityCandidates": [41]}
        with (patch.multiple(server, SDK=Path(__file__), DOTNET=Path(__file__)),
              patch.object(server.time, "monotonic", return_value=200),
              patch.object(server, "sdk_response", side_effect=[missing, {"state": "ACTIVATION_WRITTEN"}, self.initial]) as probe):
            result = server.read_account(force=True)
        self.assertEqual(result["windows"], 1)
        self.assertEqual(probe.call_args_list[1].args, (("--activate-uia", "41"), 90))
        self.assertEqual(probe.call_count, 3)

    def test_ambiguous_or_paused_candidates_are_not_activated(self):
        for candidates, paused in (([41, 63], False), ([41], True)):
            if paused:
                server.AUTOMATION_PAUSED.set()
            missing = {"windows": 0, "clientProcessIds": [41], "accessibilityCandidates": candidates}
            with (patch.multiple(server, SDK=Path(__file__), DOTNET=Path(__file__)),
                  patch.object(server, "sdk_response", return_value=missing) as probe):
                server.read_account(force=True)
            probe.assert_called_once()

    def test_failed_activation_is_rate_limited_and_never_assumed_connected(self):
        missing = {"windows": 0, "clientProcessIds": [41], "accessibilityCandidates": [41]}
        with (patch.multiple(server, SDK=Path(__file__), DOTNET=Path(__file__)),
              patch.object(server.time, "monotonic", return_value=200),
              patch.object(server, "sdk_response", side_effect=[missing, ValueError("failed"), missing]) as probe):
            server.read_account(force=True)
            server.read_account(force=True)
        self.assertEqual(probe.call_count, 3)
        self.assertTrue(server.STATUS_CACHE[1]["connectionChecking"])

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

    def test_shared_worker_heartbeat_is_reported_together(self):
        request = {"kinds": ["reply", "group"], "state": "wechat_checking"}
        self.assertEqual(server.report_automation_status(request), request)
        self.assertEqual(server.AUTOMATION_STATUS["reply"], server.AUTOMATION_STATUS["group"])
        with self.assertRaises(server.AppError):
            server.report_automation_status({"kinds": ["reply", "invalid"], "state": "error"})
        self.assertEqual(server.read_automation_status(), {
            "paused": False, "reply": "wechat_checking", "group": "wechat_checking",
        })

    def test_idle_feature_shares_only_live_worker_progress(self):
        server.AUTOMATION_STATUS.update(reply=("replying", 190), group=("background", 100))
        with patch.object(server.time, "monotonic", return_value=200):
            self.assertEqual(server.read_automation_status()["group"], "background")
            server.AUTOMATION_STATUS["group"] = ("error", 100)
            self.assertEqual(server.read_automation_status()["group"], "error")
            server.AUTOMATION_STATUS["group"] = ("background", 100)
        with patch.object(server.time, "monotonic", return_value=321):
            self.assertEqual(server.read_automation_status(), {
                "paused": False, "reply": "offline", "group": "offline",
            })

    def test_reply_dispatch_resets_idle_group_without_hiding_failure(self):
        for previous in ("starting", "wechat_checking", "analyzing", "background"):
            server.AUTOMATION_STATUS["group"] = (previous, 100)
            with patch.object(server.time, "monotonic", return_value=200):
                server.finish_group_idle_status()
                self.assertEqual(server.AUTOMATION_STATUS["group"], ("background", 200))
        for previous in ("error", "disconnected", "grouping", "stopped"):
            server.AUTOMATION_STATUS["group"] = (previous, 100)
            server.finish_group_idle_status()
            self.assertEqual(server.AUTOMATION_STATUS["group"], (previous, 100))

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

    def test_same_process_in_tray_preserves_connection_and_rechecks_new_window(self):
        hidden = {"windows": 0, "clientProcessIds": [41, 63], "inactiveMainWindows": [], "trayOnlyProcessIds": [41]}
        for now in (108, 116, 124, 180):
            server.apply_wechat_probe(hidden, now, False)
            self.assertIs(server.ACTIVE_ACCOUNT, self.account)
            self.assertTrue(server.STATUS_CACHE[1]["windowInBackground"])
            self.assertFalse(server.STATUS_CACHE[1]["connectionChecking"])
        self.worker_setup.assert_not_called()
        server.apply_wechat_probe(self.initial | {"windowHandle": 99}, 188, False)
        self.assertIsNone(server.ACTIVE_ACCOUNT)
        self.assertEqual(server.READER_SETUP["state"], "preparing")

    def test_multiple_tray_clients_do_not_extend_the_binding(self):
        hidden = {"windows": 0, "clientProcessIds": [41, 63], "inactiveMainWindows": [], "trayOnlyProcessIds": [41, 63]}
        for now in (108, 116, 124):
            server.apply_wechat_probe(hidden, now, False)
        self.assertIsNone(server.ACTIVE_ACCOUNT)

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

    def test_receiver_supervisor_keeps_running_after_a_probe_error(self):
        stop = Mock()
        stop.wait.side_effect = [False, False, True]
        disabled = {"ready": False, "replyEnabled": False, "groupEnabled": False}
        with (patch.object(server, "prepare_managed_bridge", return_value=True),
              patch.object(server, "read_account", side_effect=[OSError("Probe interrupted"), None]) as probe,
              patch.object(server, "group_runtime", return_value=disabled) as config):
            server.monitor_group_worker(stop, 1)
        self.assertEqual(probe.call_count, 2)
        config.assert_called_once()

    def test_receiver_supervisor_does_not_wait_for_the_moments_window_lock(self):
        stop = Mock()
        stop.wait.side_effect = [False, False, True]
        lease = Mock()
        lease.acquire.return_value = False
        ready = {"ready": True, "replyEnabled": True, "groupEnabled": True, "replyReady": True, "groupReady": True}
        with (patch.multiple(server, SDK=Path(__file__), DOTNET=Path(__file__), SDK_WINDOW_LOCK=lease,
                             MOMENTS_DESKTOP_REQUESTED=Event()),
              patch.object(server, "prepare_managed_bridge", return_value=True),
              patch.object(server, "read_account") as probe,
              patch.object(server, "group_runtime", return_value=ready),
              patch.object(server, "start_local_process") as start):
            server.monitor_group_worker(stop, 1)
        self.assertEqual(probe.call_count, 2)
        self.assertEqual(lease.acquire.call_count, 2)
        self.assertTrue(all(call.kwargs == {"blocking": False} for call in lease.acquire.call_args_list))
        start.assert_not_called()

    def test_receiver_supervisor_stops_a_worker_that_has_stalled(self):
        stop = Mock()
        stop.is_set.return_value = False
        ticks = iter((100.0, 100.0 + server.AUTOMATION_STALL_SECONDS + 1, None))
        clock = 0.0

        def wait(_):
            nonlocal clock
            tick = next(ticks)
            if tick is None:
                return True
            clock = tick
            return False

        stop.wait.side_effect = wait
        child = Mock()
        child.poll.return_value = None
        ready = {"ready": True, "replyEnabled": True, "groupEnabled": False, "replyReady": True, "groupReady": False}
        with (patch.multiple(server, SDK=Path(__file__), DOTNET=Path(__file__), MOMENTS_DESKTOP_REQUESTED=Event()),
              patch.object(server, "prepare_managed_bridge", return_value=True), patch.object(server, "read_account"),
              patch.object(server, "group_runtime", return_value=ready),
              patch.object(server.time, "monotonic", side_effect=lambda: clock),
              patch.object(server, "start_local_process", return_value=child) as start):
            server.monitor_group_worker(stop, 1)
        start.assert_called_once()
        child.terminate.assert_called_once()

    def test_bridge_download_keeps_the_bundled_connection_probe_available(self):
        home = Path(self.enterContext(TemporaryDirectory()))
        bundled = home / ".run" / "sdk"
        bundled.mkdir(parents=True)
        old_bridge = bundled / "WeChatBridge.dll"
        old_bridge.touch()
        attempts = 0

        def install(_repository, _bundled, _target):
            nonlocal attempts
            attempts += 1
            self.assertEqual(server.SDK, old_bridge)
            if attempts == 1:
                raise server.release_update.UpdateError("Temporary download problem")

        stop = Mock()
        stop.is_set.return_value = False
        with (patch.multiple(server, APP_HOME=home, ROOT=home / "updated", MANAGED_UPDATE=True, SDK=old_bridge),
              patch.object(server.release_update, "bridge_ready", return_value=False),
              patch.object(server.release_update, "configured_repository", return_value="test/repo"),
              patch.object(server.release_update, "install_bridge", side_effect=install),
              patch.object(server, "read_settings", return_value={"reply": {"enabled": False}, "group": {"enabled": False}})):
            self.assertTrue(server.prepare_managed_bridge(stop))
            self.assertEqual(server.SDK.parent.name, server.release_update.BRIDGE_VERSION)
        self.assertEqual(attempts, 2)

    def test_update_waits_for_managed_bridge_before_displaying_installed(self):
        home = Path(self.enterContext(TemporaryDirectory()))
        bundled = home / ".run" / "sdk"
        bundled.mkdir(parents=True)
        old = bundled / "WeChatBridge.dll"
        new = home / "new-bridge.dll"
        old.touch()
        new.touch()
        server.release_update.write_json(server.release_update.update_dir(home) / "result.json",
                                         {"state": "installed", "version": server.APP_VERSION})
        with (patch.multiple(server, APP_HOME=home, ROOT=home / "updated", MANAGED_UPDATE=True,
                             SDK=old, DOTNET=Path(sys.executable)),
              patch.object(server.release_update, "bridge_ready", return_value=False)):
            self.assertEqual(server.update_status()["result"]["state"], "component_pending")
            with patch.object(server, "SDK", new):
                self.assertEqual(server.update_status()["result"]["state"], "installed")


if __name__ == "__main__":
    unittest.main()

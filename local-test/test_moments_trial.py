import base64
import hashlib
import json
import subprocess
import sys
import tempfile
import time
import unittest
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta
from pathlib import Path
from threading import Barrier, Event, Lock
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import server
from server import MomentMessage as Message, MomentsDeliveryBlocked, MomentsLedger, analysis_prompt


def action(through, text=None, media=None):
    if text is None:
        return {"through": through, "action": "skip"}
    return {"through": through, "action": "post", "textIds": text, "mediaIds": media}


def answer(*segments):
    return json.dumps({"segments": segments})


def source(path):
    def asset(name, sample):
        file = path / name
        file.write_bytes(sample)
        return file

    sea_image = b"synthetic image of the waterfront showroom"
    sea_video = b"synthetic video of the waterfront showroom"
    return [
        Message(1, "小林", "09:00", "text", "海边样板间今天开放，欢迎预约参观。"),
        Message(2, "小林", "09:01", "image", file=asset("a.jpg", sea_image), description="海边样板间客厅照片"),
        Message(3, "小刘", "09:02", "text", "午饭你想点什么？"),
        Message(4, "小林", "09:03", "video", file=asset("a.mp4", sea_video), description="海边样板间实拍走一圈"),
        Message(5, "小林", "09:04", "image", file=asset("before.jpg", b"yard before"), description="旧院子改造前"),
        Message(6, "小林", "09:05", "text", "旧院子翻新完成，一起看看前后对比。"),
        Message(7, "小林", "09:06", "image", file=asset("after.jpg", b"yard after"), description="旧院子改造完工照"),
        Message(8, "小刘", "09:10", "text", "收到，我去开会了。"),
        Message(9, "小林", "09:20", "text", "车库套房完工，跟着镜头看看进门后的变化。"),
        Message(10, "小林", "次日 10:00", "video", file=asset("garage.mp4", b"garage video"), description="昨天文案对应的车库套房实拍"),
        Message(11, "小林", "次日 10:10", "text", "海边样板间今天开放，欢迎预约参观。"),
        Message(12, "小林", "次日 10:11", "video", file=asset("renamed.mp4", sea_video), description="海边样板间实拍走一圈"),
        Message(13, "小林", "次日 10:12", "image", file=asset("renamed.jpg", sea_image), description="海边样板间客厅照片"),
    ]


class MomentsLedgerTests(unittest.TestCase):
    stream = "test-account/test-group"

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.path = Path(directory.name)
        self.db = self.path / "state.sqlite3"
        self.trial = MomentsLedger(self.db)
        self.messages = source(self.path)

    def test_restart_only_reads_after_cursor_and_deduplicates_reposted_media(self):
        reads = []
        deliveries = []
        visible = self.messages[:9]

        def read_after(cursor):
            reads.append(cursor)
            return [item for item in visible if item.position > cursor]

        def publish(post, _):
            deliveries.append(post.source_positions)
            return f"test-{post.through}"

        first = self.trial.run(self.stream, read_after,
                               lambda _: answer(action(4, [1], [2, 4]), action(7, [6], [5, 7]), action(8)), publish)
        self.assertEqual((first["cursor"], first["published"], first["duplicates"], first["state"]),
                         (8, [4, 7], 0, "waiting"))
        visible = self.messages
        second = MomentsLedger(self.db).run(self.stream, read_after,
                                            lambda _: answer(action(2, [1], [2]), action(5, [3], [4, 5])), publish)
        self.assertEqual((second["cursor"], second["published"], second["duplicates"], second["state"]),
                         (13, [10], 1, "done"))
        third = MomentsLedger(self.db).run(self.stream, read_after, self.unexpected, self.unexpected)
        self.assertEqual((third["cursor"], third["published"], third["duplicates"], third["state"]),
                         (13, [], 0, "idle"))
        self.assertEqual(reads, [0, 8, 13])
        self.assertEqual(deliveries, [(1, 2, 4), (5, 6, 7), (9, 10)])
        self.assertEqual([item["receipt"] for item in self.trial.confirmed(self.stream)], ["test-4", "test-7", "test-10"])

    def test_unconfirmed_delivery_is_reconciled_before_resume(self):
        deliveries = []

        def lose_receipt(post, _):
            deliveries.append(post.through)
            raise TimeoutError("模拟发布已执行但没有收到回执")

        response = answer(action(4, [1], [2, 4]), action(7, [6], [5, 7]), action(8))
        first = self.trial.run(self.stream, lambda _: self.messages[:8], lambda _: response, lose_receipt)
        self.assertEqual((first["state"], first["cursor"], first["pending"]), ("unconfirmed", 0, 4))
        after_restart = MomentsLedger(self.db)
        second = after_restart.run(self.stream, self.unexpected, self.unexpected, self.unexpected)
        self.assertEqual((second["state"], second["cursor"], second["pending"]), ("unconfirmed", 0, 4))
        self.assertEqual(deliveries, [4])
        after_restart.confirm(self.stream, 4, "verified-test-4")
        self.assertEqual(after_restart.confirmed(self.stream)[0]["messages"], [1, 2, 4])
        third = after_restart.run(self.stream, lambda cursor: self.messages[cursor:8],
                                  lambda _: answer(action(3, [2], [1, 3]), action(4)),
                                  lambda post, _: f"test-{post.through}")
        self.assertEqual(third["cursor"], 8)
        self.assertEqual(third["published"], [7])

    def test_same_caption_with_different_media_is_a_new_post(self):
        caption, original_photo = self.messages[:2]
        updated_photo = self.messages[4]
        later = [
            Message(3, caption.sender, "10:00", "text", caption.text),
            Message(4, updated_photo.sender, "10:01", "image", file=updated_photo.file),
        ]
        result = self.trial.run(self.stream, lambda _: [caption, original_photo, *later],
                                lambda _: answer(action(2, [1], [2]), action(4, [3], [4])),
                                lambda post, _: f"test-{post.through}")
        self.assertEqual(result["published"], [2, 4])
        self.assertEqual(result["duplicates"], 0)

    def test_context_separates_photo_only_and_video_only_posts(self):
        messages = [
            Message(1, "小林", "10:00", "image", file=self.messages[4].file, description="开放日入口照片"),
            Message(2, "小林", "10:01", "image", file=self.messages[6].file, description="开放日现场照片"),
            Message(3, "小林", "10:02", "text", "前两张是开放日照片，直接发图就行。"),
            Message(4, "小林", "10:03", "text", "下面的车库短片是另一套，视频里有字幕。"),
            Message(5, "小林", "10:04", "video", file=self.messages[9].file, description="车库套房改造实拍"),
            Message(6, "小刘", "10:05", "text", "对，车库这条单独发视频。"),
            Message(7, "小林", "10:06", "image", file=self.messages[1].file),
        ]
        sent = []

        def publish(post, _):
            sent.append((post.text, post.source_positions, tuple(item.kind for item in post.media)))
            return f"test-{post.through}"

        result = self.trial.run(self.stream, lambda _: messages,
                                lambda _: answer(action(3, [], [1, 2]), action(6, [], [5])), publish)
        self.assertEqual((result["cursor"], result["published"], result["duplicates"], result["state"]),
                         (6, [3, 6], 0, "waiting"))
        self.assertEqual(sent, [("", (1, 2), ("image", "image")), ("", (5,), ("video",))])

    def test_reposted_video_without_caption_is_deduplicated_after_restart(self):
        video = self.messages[3].file
        copy = self.messages[11].file
        first = self.trial.run(self.stream, lambda _: [Message(1, "小林", "10:00", "video", file=video)],
                               lambda _: answer(action(1, [], [1])), lambda *_: "test-1")
        self.assertEqual(first["published"], [1])

        def read_after(cursor):
            self.assertEqual(cursor, 1)
            return [Message(2, "小林", "次日 10:00", "video", file=copy)]

        second = MomentsLedger(self.db).run(self.stream, read_after,
                                            lambda _: answer(action(1, [], [1])), self.unexpected)
        self.assertEqual((second["cursor"], second["published"], second["duplicates"], second["state"]),
                         (2, [], 1, "done"))

    def test_missing_material_never_moves_past_the_post(self):
        self.messages[3].file.unlink()
        result = self.trial.run(self.stream, lambda _: self.messages[:4],
                                lambda _: answer(action(4, [1], [2, 4])), self.unexpected)
        self.assertEqual(result["state"], "material_missing")
        self.assertEqual(result["cursor"], 0)
        self.assertFalse(self.trial.confirmed(self.stream))

    def test_groups_share_a_daily_limit_and_do_not_repost_the_same_material(self):
        first_group = [Message(1, "成员 1", "10:00", "image", file=self.messages[1].file)]
        second_group = [Message(1, "成员 1", "10:00", "image", file=self.messages[4].file)]
        analyze = lambda _: answer(action(1, [], [1]))
        publish = lambda *_: "test-receipt"
        first = self.trial.run("group-a", lambda _: first_group, analyze, publish, daily=("account", "day-1", 1))
        capped = self.trial.run("group-b", lambda _: second_group, analyze, self.unexpected,
                                daily=("account", "day-1", 1))
        self.assertEqual(first["published"], [1])
        self.assertEqual((capped["state"], capped["cursor"]), ("daily_limit", 0))
        retry = self.trial.run("group-b", lambda _: second_group, analyze, publish, daily=("account", "day-2", 1))
        duplicate = self.trial.run("group-c", lambda _: first_group, analyze, self.unexpected,
                                    daily=("account", "day-2", 1))
        self.assertEqual(retry["published"], [1])
        self.assertEqual((duplicate["cursor"], duplicate["duplicates"]), (1, 1))

    def test_invalid_model_result_is_rejected_before_any_publish(self):
        for response in (
            answer(action(4, [1, 99], [2, 4])),
            answer(action(4, [1], [2])),
            answer(action(4, [], [])),
            answer({"through": 4, "action": "post", "mediaIds": [2, 4]}),
            answer(action(4, [1], [2, 4]), action(7)),
            answer(action(4, [1], [2, 4]), action(4)),
        ):
            with self.subTest(response=response), self.assertRaises(ValueError):
                self.trial.run(self.stream, lambda _: self.messages[:8], lambda _: response, self.unexpected)
        self.assertFalse(self.trial.confirmed(self.stream))

    def test_retry_after_invalid_grouping_publishes_only_the_verified_plan(self):
        messages = self.messages[:2]
        analyze = unittest.mock.Mock(side_effect=[answer(action(2, [1], [])), answer(action(2, [1], [2]))])
        publish = unittest.mock.Mock(return_value="sns-verified")
        result = self.trial.run(self.stream, lambda _: messages, analyze, publish, retry_invalid_plan=True)
        self.assertEqual(result["published"], [2])
        self.assertEqual(analyze.call_count, 2)
        publish.assert_called_once()

    def test_two_runs_cannot_publish_the_same_batch_concurrently(self):
        analyzed = Barrier(2, timeout=5)
        sent = []

        def analyze(_):
            analyzed.wait()
            return answer(action(4, [1], [2, 4]))

        def publish(post, _):
            sent.append(post.through)
            return "test-4"

        def run():
            return self.trial.run(self.stream, lambda _: self.messages[:4], analyze, publish)

        with ThreadPoolExecutor(max_workers=2) as pool:
            outcomes = [future.result() for future in (pool.submit(run), pool.submit(run))]
        self.assertEqual(sent, [4])
        self.assertCountEqual((item["state"] for item in outcomes), ["done", "changed"])

    def test_model_receives_message_metadata_without_paths(self):
        data = json.loads(analysis_prompt(self.messages[:4])[1]["content"])
        self.assertEqual([item["id"] for item in data], [1, 2, 3, 4])
        self.assertEqual(data[-1]["mediaDescription"], "海边样板间实拍走一圈")
        self.assertNotIn("file", data[-1])
        self.assertNotIn("a.mp4", json.dumps(data))

    def test_known_block_before_click_can_retry_but_unknown_post_must_reconcile(self):
        media = self.messages[1].file
        messages = [Message(1, "成员 1", "10:00", "image", file=media)]
        analyze = lambda _: answer(action(1, [], [1]))
        data = {"caption": "", "photos": 1, "videos": 0, "files": [str(media)], "visibility": "private"}

        def blocked(*_):
            raise MomentsDeliveryBlocked("窗口忙")

        options = {"daily": ("account", "day", 1), "describe_submission": lambda _: data}
        first = self.trial.run(self.stream, lambda _: messages, analyze, blocked, **options)
        self.assertEqual(first["state"], "blocked")
        self.assertEqual(self.trial.pending_paths(self.stream), [])
        submitted = self.trial.run(self.stream, lambda _: messages, analyze, lambda *_: "", **options)
        self.assertEqual(submitted["state"], "unconfirmed")
        self.assertEqual(self.trial.pending_paths(self.stream), [str(media)])
        recovered = MomentsLedger(self.db).run(
            self.stream, lambda cursor: messages[cursor:], self.unexpected, self.unexpected,
            reconcile=lambda pending: "sns-verified" if pending == data else ""
        )
        self.assertEqual(recovered["published"], [1])
        self.assertEqual(recovered["cursor"], 1)
        self.assertEqual(recovered["publications"], [{"caption": "", "photos": 1, "videos": 0, "visibility": "private"}])

    def unexpected(self, *_):
        self.fail("此步骤不应触发。")


class MomentsExecutionTests(unittest.TestCase):
    def test_video_is_read_from_cache_after_desktop_download(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        path = Path(directory.name)
        server.init_database(path)
        account = {"directory": path}
        group = {"id": "video@chatroom", "name": "短片"}
        message = {"id": 1, "kind": "video", "sender": "成员 1", "time": "10:00", "text": "",
                   "reference": [1, 2, 3, ["0" * 32]]}
        material_reads = []

        def read_fixture(_owner, mode, _failure, **options):
            if mode == "moments-messages":
                return {"messages": [] if options["after"] else [message]}
            self.assertEqual(mode, "moments-materials")
            material_reads.append(options["items"])
            if len(material_reads) == 1:
                return {"files": [None], "missing": "等待视频同步。"}
            material = Path(options["output"]) / "00.mp4"
            material.write_bytes(b"synced video")
            return {"files": [str(material)]}

        settings = {"dailyLimit": 1, "visibility": "private", "startDate": "2026-11-30"}
        ledger = MomentsLedger(path / "workspace.sqlite3")
        with (patch.object(server, "ACTIVE_ACCOUNT", account),
              patch.object(server, "read_local_directory", side_effect=read_fixture),
              patch.object(server, "export_moments_files", return_value=[None]) as export,
              patch.object(server, "prepare_moments_video", side_effect=lambda file: file),
              patch.object(server, "request_model", return_value=answer(action(1, [], [1]))),
              patch.object(server, "publish_moments_post", return_value="sns-verified") as publish):
            result = server.process_moments_group(group, "owner", {"model": "dp-f"}, settings, ledger)
        self.assertEqual(material_reads, [[{"kind": "video", "reference": message["reference"]}]] * 2)
        self.assertEqual(result["publications"], [{"caption": "", "photos": 0, "videos": 1, "visibility": "private"}])
        self.assertEqual(ledger.position(group["id"]), 1)
        export.assert_called_once()
        publish.assert_called_once()

    def test_settings_named_groups_and_daily_run_share_the_operation_log(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        path = Path(directory.name)
        server.init_database(path)
        account = {"directory": path}
        groups = [{"id": "a@chatroom", "name": "开放日"}, {"id": "b@chatroom", "name": "案例"}]
        model = {"reply": {"baseUrl": "http://127.0.0.1:8317/v1", "model": "dp-f"}}
        messages = {"messages": [{"id": 1, "kind": "image", "sender": "成员 1", "time": "10:00", "text": ""}]}

        def read_fixture(_owner, mode, _failure, **options):
            if mode == "moments-messages":
                return messages if not options["after"] else {"messages": []}
            self.assertEqual(mode, "moments-materials")
            material = Path(options["output"]) / "00.png"
            material.write_bytes(b"same image in both groups")
            return {"files": [str(material)]}

        def wait_for_task():
            deadline = time.monotonic() + 3
            while server.MOMENTS_RUN_LOCK.locked() and time.monotonic() < deadline:
                time.sleep(0.01)
            self.assertFalse(server.MOMENTS_RUN_LOCK.locked())

        with (patch.object(server, "ACTIVE_ACCOUNT", account),
              patch.object(server, "history_profile", return_value="test"),
              patch.object(server, "moments_groups", return_value=groups),
              patch.object(server, "read_settings", return_value=model),
              patch.object(server, "read_local_directory", side_effect=read_fixture),
              patch.object(server, "publish_moments_post", return_value="sns-verified") as publish,
              patch.object(server, "request_model", return_value=answer(action(1, [], [1]))) as analyze):
            settings = server.save_moments_settings({
                "dailyLimit": 1, "groupIds": ["a@chatroom"], "groupNames": ["案例", "待添加群"],
                "scheduleEnabled": True, "scheduleTime": "10:20", "visibility": "private",
            })
            self.assertEqual(settings["groups"], [*groups, {"id": None, "name": "待添加群"}])
            server.maybe_schedule_moments(datetime(2026, 11, 30, 10, 19))
            self.assertFalse(server.operation_records("moments", "")["items"])
            with patch.object(server, "STATUS_CACHE", (0, {"connectionChecking": True})):
                server.maybe_schedule_moments(datetime(2026, 11, 30, 10, 20))
            self.assertFalse(server.operation_records("moments", "")["items"])
            server.maybe_schedule_moments(datetime(2026, 11, 30, 10, 22))
            wait_for_task()
            server.maybe_schedule_moments(datetime(2026, 11, 30, 10, 22, 30))
            wait_for_task()
            self.assertEqual(len(server.operation_records("moments", "")["items"]), 1)
            server.start_moments_run()
            wait_for_task()
            records = server.operation_records("moments", "")["items"]
            self.assertEqual([(row["trigger"], row["state"], row["model"], row["published"]) for row in records],
                             [("manual", "empty", "dp-f", 0), ("scheduled", "published", "dp-f", 1)])
            self.assertTrue(records[0]["groups"][-1]["error"])
            self.assertEqual(records[1]["groups"][1]["duplicates"], 1)
            self.assertEqual(analyze.call_count, 2)
            publish.assert_called_once()


class MomentsLikeTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        path = Path(directory.name)
        server.init_database(path)
        self.enterContext(patch.object(server, "ACTIVE_ACCOUNT", {"directory": path}))
        self.enterContext(patch.object(server, "history_profile", return_value="owner"))
        self.enterContext(patch.object(server, "read_settings",
                                       return_value={"reply": {"baseUrl": "http://127.0.0.1", "model": "dp-f"}}))
        self.posts = ["甲 今天顺利毕业", "乙 亲人离世，心情很沉重", "丙 新作品通过验收"]
        entries = "".join("entry:" + base64.b64encode(post.encode()).decode() + "\n" for post in self.posts)
        self.scan = subprocess.CompletedProcess([], 0, entries + "scan-complete\n", "")
        self.model = self.enterContext(patch.object(server, "request_model", return_value=json.dumps({
            "approve": [{"id": 1, "evidence": "顺利毕业"}, {"id": 3, "evidence": "通过验收"}],
        })))

    def save(self, daily_limit=3, scheduled=False):
        self.assertFalse(server.moments_like_settings()["scheduleEnabled"])
        return server.save_moments_like_settings({"reviewPrompt": "只赞值得祝贺的进展。", "dailyLimit": daily_limit,
                                                 "scheduleEnabled": scheduled, "scheduleTime": "09:30"})

    def wait_for_records(self):
        deadline = time.monotonic() + 3
        while server.MOMENTS_LIKE_RUN_LOCK.locked() and time.monotonic() < deadline:
            time.sleep(0.01)
        self.assertFalse(server.MOMENTS_LIKE_RUN_LOCK.locked())
        return server.operation_records("moments", "")["items"]

    def test_manual_and_scheduled_likes_share_daily_limit_and_log(self):
        self.save(scheduled=True)
        scheduled_time = datetime.now().replace(hour=9, minute=30, second=0, microsecond=0)
        manual = subprocess.CompletedProcess([], 0, "likes:5:2:2:2\n", "")
        scheduled = subprocess.CompletedProcess([], 0, "likes:3:2:1:1\n", "")
        with patch.object(server, "run_moments_desktop", side_effect=[self.scan, manual, self.scan, scheduled]) as desktop:
            server.start_moments_like_run()
            self.assertEqual(self.wait_for_records()[0]["alreadyLiked"], 2)
            server.maybe_schedule_moments(scheduled_time)
            self.wait_for_records()
            server.maybe_schedule_moments(scheduled_time)
            server.start_moments_like_run()
            rows = self.wait_for_records()
        self.assertEqual([(entry["action"], entry["trigger"], entry["state"], entry["liked"]) for entry in rows],
                         [("like", "manual", "daily_limit", 0), ("like", "scheduled", "liked", 1),
                          ("like", "manual", "liked", 2)])
        self.assertEqual([call.args[1:3] for call in desktop.call_args_list[::2]],
                         [("scan-likes", ["1", "30"])] * 2)
        self.assertEqual([call.args[2][:2] for call in desktop.call_args_list[1::2]], [["3", "30"], ["1", "30"]])
        self.assertEqual(desktop.call_args.args[2][2:],
                         [hashlib.sha256(self.posts[index].encode()).hexdigest() for index in (0, 2)])
        review = json.loads(self.model.call_args.args[1][1]["content"])
        self.assertEqual(review["筛选规则"], "只赞值得祝贺的进展。")
        self.assertEqual(rows[1]["approved"], 2)

    def test_unconfirmed_like_consumes_daily_allowance(self):
        self.save(daily_limit=1)
        with patch.object(server, "run_moments_desktop", side_effect=[self.scan, None]) as desktop:
            server.start_moments_like_run()
            row = self.wait_for_records()[0]
            self.assertEqual((row["state"], row["liked"], row["attempts"]), ("unconfirmed", 0, 1))
            server.start_moments_like_run()
            self.assertEqual(self.wait_for_records()[0]["state"], "daily_limit")
        self.assertEqual(desktop.call_count, 2)

    def test_partial_native_like_receipt_survives_an_interrupted_run(self):
        self.save()
        first_key = hashlib.sha256(self.posts[0].encode()).hexdigest()
        partial = subprocess.CompletedProcess([], 1,
            f"liked-key:{first_key}\nliked-detail|{first_key}|2026-12-04T10:00:00Z\n", "interrupted")
        with patch.object(server, "run_moments_desktop", side_effect=[self.scan, partial]):
            server.start_moments_like_run()
            row = self.wait_for_records()[0]
        self.assertEqual((row["state"], row["liked"], row["attempts"]), ("unconfirmed", 1, 3))
        self.assertEqual(server.recorded_moments_like_keys([first_key]), {first_key})

    def test_scheduled_likes_can_run_after_connection_recovers(self):
        self.save(scheduled=True)
        scheduled_time = datetime.now().replace(hour=9, minute=30, second=0, microsecond=0)
        confirmed = subprocess.CompletedProcess([], 0, "likes:3:1:1:1\n", "")
        with patch.object(server, "run_moments_desktop", side_effect=[self.scan, confirmed]) as desktop:
            with patch.object(server, "STATUS_CACHE", (0, {"connectionChecking": True})):
                server.maybe_schedule_moments(scheduled_time)
            desktop.assert_not_called()
            server.maybe_schedule_moments(scheduled_time + timedelta(minutes=2))
            self.assertEqual(self.wait_for_records()[0]["state"], "liked")
            server.maybe_schedule_moments(scheduled_time + timedelta(minutes=3))
            self.assertEqual(len(self.wait_for_records()), 1)

    def test_scheduled_moments_catch_up_and_retry_confirmed_pre_click_failure(self):
        self.save(scheduled=True)
        due = datetime.now().replace(hour=9, minute=30, second=0, microsecond=0)
        recovered = due + timedelta(minutes=15)
        settings = {"groups": [{"id": "source@chatroom", "name": "Source"}], "visibility": "public",
                    "scheduleEnabled": True, "scheduleTime": "09:30", "dailyLimit": 1}
        tasks = (server.MOMENTS_RUN_LOCK, server.MOMENTS_LIKE_RUN_LOCK)

        def wait_for_tasks():
            deadline = time.monotonic() + 3
            while any(task.locked() for task in tasks) and time.monotonic() < deadline:
                time.sleep(0.01)
            self.assertFalse(any(task.locked() for task in tasks))
            return server.operation_records("moments", "")["items"]

        with (patch.object(server, "moments_settings", return_value=settings),
              patch.object(server, "process_moments_group", side_effect=[
                  {"state": "blocked", "candidates": 1, "published": []},
                  {"state": "published", "candidates": 1, "published": ["fixture"]},
              ]) as publish,
              patch.object(server, "scan_moments_like_posts", side_effect=[
                  server.MomentsDeliveryBlocked("WeChat window unavailable"), [],
              ]) as scan):
            with patch.object(server, "STATUS_CACHE", (0, {"connectionChecking": True})):
                server.maybe_schedule_moments(due)
            self.assertEqual(wait_for_tasks(), [])
            with patch.object(server, "moments_timestamp", return_value=recovered.astimezone().isoformat()):
                server.maybe_schedule_moments(recovered)
                self.assertEqual([entry["state"] for entry in wait_for_tasks()], ["blocked", "blocked"])
            server.maybe_schedule_moments(recovered + timedelta(seconds=5))
            self.assertEqual(len(wait_for_tasks()), 2)
            server.maybe_schedule_moments(recovered + timedelta(seconds=server.MOMENTS_SCHEDULE_RETRY_SECONDS + 1))
            self.assertEqual(sorted(entry["state"] for entry in wait_for_tasks()),
                             ["blocked", "blocked", "empty", "published"])
            server.maybe_schedule_moments(recovered + timedelta(hours=1))
            self.assertEqual(len(wait_for_tasks()), 4)
            self.assertEqual((publish.call_count, scan.call_count), (2, 2))

    def test_invalid_review_cannot_send_likes(self):
        self.save()
        self.model.return_value = '{"approve":[{"id":99,"evidence":"不属于本轮"}]}'
        with patch.object(server, "run_moments_desktop", return_value=self.scan) as desktop:
            server.start_moments_like_run()
            row = self.wait_for_records()[0]
        self.assertEqual((row["state"], row["liked"], row["attempts"]), ("failed", 0, 0))
        self.assertEqual(desktop.call_args.args[1], "scan-likes")

    def test_confirmed_like_remains_successful_if_menu_cleanup_fails(self):
        self.save(daily_limit=1)
        confirmed = subprocess.CompletedProcess([], 0, "blocked:like_cleanup\nlikes:3:0:1:1\n", "")
        with patch.object(server, "run_moments_desktop", side_effect=[self.scan, confirmed]):
            server.start_moments_like_run()
            row = self.wait_for_records()[0]
        self.assertEqual((row["state"], row["liked"], row["attempts"]), ("liked", 1, 1))
        self.assertIn("菜单关闭未确认", row["message"])

    def test_recorded_like_is_skipped_before_review_on_later_run(self):
        self.save()
        first_key = hashlib.sha256(self.posts[0].encode()).hexdigest()
        second_key = hashlib.sha256(self.posts[2].encode()).hexdigest()
        receipt = subprocess.CompletedProcess([], 0,
            f"liked-key:{first_key}\nliked-key:{second_key}\nlikes:3:1:1:1\n", "")
        with patch.object(server, "run_moments_desktop", side_effect=[self.scan, receipt, self.scan]) as desktop:
            server.start_moments_like_run()
            self.assertEqual(self.wait_for_records()[0]["liked"], 1)
            self.model.return_value = '{"approve":[]}'
            server.start_moments_like_run()
            row = self.wait_for_records()[0]
        self.assertEqual((row["state"], row["skippedRecorded"], row["reviewed"]), ("empty", 2, 1))
        self.assertEqual([call.args[1] for call in desktop.call_args_list], ["scan-likes", "like", "scan-likes"])
        review = json.loads(self.model.call_args.args[1][1]["content"])
        self.assertEqual([entry["描述"] for entry in review["动态"]], [self.posts[1]])

    def test_only_confirmed_new_likes_get_per_post_details(self):
        self.save()
        first_key = hashlib.sha256(self.posts[0].encode()).hexdigest()
        skipped_key = hashlib.sha256(self.posts[2].encode()).hexdigest()
        author = base64.b64encode("甲".encode()).decode()
        receipt = subprocess.CompletedProcess([], 0,
            f"liked-key:{skipped_key}\nliked-key:{first_key}\n"
            f"liked-detail|{first_key}|2026-12-01T13:28:02.7163981Z\n"
            f"liked-author|{first_key}|{author}\nlikes:3:1:1:1\n", "")
        with patch.object(server, "run_moments_desktop", side_effect=[self.scan, receipt]):
            server.start_moments_like_run()
            row = self.wait_for_records()[0]
        self.assertEqual(row["likes"], [{"author": "甲", "content": "今天顺利毕业",
                                         "likedAt": "2026-12-01T13:28:02+00:00"}])


class WeChatWindowSetupTests(unittest.TestCase):
    def test_existing_client_without_verified_window_does_not_use_legacy_launcher(self):
        for response in ({"state": "already_running", "opened": False}, {"windows": 0}):
            with self.subTest(response=response), patch.object(server, "sdk_response", return_value=response) as sdk:
                with self.assertRaisesRegex(server.AppError, "原来的.*窗口"):
                    server.open_wechat_for_setup()
                sdk.assert_called_once_with(("--open-wechat-safely",), 14)

    def test_recognized_window_and_old_bridge_status_are_accepted(self):
        for response in ({"state": "restored", "opened": True}, {"windows": 1}):
            with self.subTest(response=response), patch.object(server, "sdk_response", return_value=response):
                self.assertEqual(server.open_wechat_for_setup(), {"opened": True})

    def test_setup_does_not_take_over_window_while_another_task_uses_it(self):
        with server.SDK_WINDOW_LOCK, patch.object(server, "sdk_response") as sdk:
            with self.assertRaisesRegex(server.AppError, "正在执行其他操作"):
                server.open_wechat_for_setup()
        sdk.assert_not_called()

    def test_moments_can_restore_the_same_minimized_window(self):
        account = {"processId": 44}
        main = {"processId": 44, "windowHandle": 82}
        hidden = {"windows": 0, "inactiveMainWindows": [main]}
        with (patch.multiple(server, ACTIVE_ACCOUNT=account, STATUS_CACHE=(0, main), SDK_CHILD=None,
                             AUTOMATION_PAUSED=Event(), WORKBENCH_EXIT=Event(), MOMENTS_DESKTOP_REQUESTED=Event()),
              patch.object(server, "history_profile", return_value="test"),
              patch.object(server, "history_source", return_value={"name": "Fixture owner"}),
              patch.object(server, "moments_desktop_program", return_value="test.exe"),
              patch.object(server, "sdk_response", return_value=hidden),
              patch.object(server, "run_local", return_value=subprocess.CompletedProcess([], 0, "", "")) as native):
            for mode in ("private", "export", "scan-likes", "like"):
                server.run_moments_desktop("test", mode, [], 5)
                self.assertEqual(native.call_args.args[0], ["test.exe", "44", mode, "Fixture owner", "82"])
                self.assertEqual(native.call_args.kwargs["keep_timeout_output"], mode == "like")

    def test_moments_does_not_restore_an_unverified_window(self):
        account = {"processId": 44}
        main = {"processId": 44, "windowHandle": 82}
        replacement = {"processId": 44, "windowHandle": 93}
        hidden = {"windows": 0, "inactiveMainWindows": [replacement]}
        with (patch.multiple(server, ACTIVE_ACCOUNT=account, STATUS_CACHE=(0, main), SDK_CHILD=None,
                             AUTOMATION_PAUSED=Event(), WORKBENCH_EXIT=Event(), MOMENTS_DESKTOP_REQUESTED=Event()),
              patch.object(server, "history_profile", return_value="test"),
              patch.object(server, "moments_desktop_program"),
              patch.object(server, "sdk_response", return_value=hidden),
              patch.object(server, "run_local") as native):
            with self.assertRaises(MomentsDeliveryBlocked):
                server.run_moments_desktop("test", "like", [], 5)
        native.assert_not_called()

    def test_moments_uses_shared_tray_recovery_and_checks_window_before_running(self):
        account = {"processId": 44}
        main = {"processId": 44, "windowHandle": 82}
        hidden = {"windows": 0, "trayOnlyProcessIds": [44]}
        for restored, new_handle in ((False, 82), (True, 93), (True, 82)):
            with (self.subTest(restored=restored, new_handle=new_handle),
                  patch.multiple(server, ACTIVE_ACCOUNT=account, STATUS_CACHE=(0, main), SDK_CHILD=None,
                                 AUTOMATION_PAUSED=Event(), WORKBENCH_EXIT=Event(), MOMENTS_DESKTOP_REQUESTED=Event()),
                  patch.object(server, "history_profile", return_value="test"),
                  patch.object(server, "history_source", return_value={"name": "Fixture owner"}),
                  patch.object(server, "moments_desktop_program", return_value="test.exe"),
                  patch.object(server, "sdk_response", side_effect=[
                      hidden, {"restored": restored}, main | {"windows": 1, "windowHandle": new_handle},
                  ]) as bridge,
                  patch.object(server, "run_local", return_value=subprocess.CompletedProcess([], 0, "", "")) as native):
                if restored and new_handle == 82:
                    server.run_moments_desktop("test", "scan-likes", [], 5)
                    native.assert_called_once()
                else:
                    with self.assertRaises(MomentsDeliveryBlocked):
                        server.run_moments_desktop("test", "scan-likes", [], 5)
                    native.assert_not_called()
                self.assertEqual(bridge.call_args_list[1].args, (("--restore-wechat-window", "44", "82"), 14))

    def test_moments_waits_for_an_inflight_operation_to_finish(self):
        clock = 0.0

        def wait(seconds):
            nonlocal clock
            clock += seconds

        class Child:
            def poll(self):
                return None if clock < 25 else 0

        with (patch.multiple(server, SDK_CHILD=Child(), SDK_WINDOW_LOCK=Lock(), MOMENTS_DESKTOP_REQUESTED=Event(),
                             AUTOMATION_PAUSED=Event(), WORKBENCH_EXIT=Event()),
              patch.object(server.time, "monotonic", side_effect=lambda: clock),
              patch.object(server.time, "sleep", side_effect=wait)):
            with server.moments_desktop():
                self.assertGreaterEqual(clock, 25)
                self.assertTrue(server.MOMENTS_DESKTOP_REQUESTED.is_set())
            self.assertFalse(server.MOMENTS_DESKTOP_REQUESTED.is_set())


if __name__ == "__main__":
    unittest.main()

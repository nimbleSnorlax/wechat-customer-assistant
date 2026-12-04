import json
import sys
import time
import unittest
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Event, Lock
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import server


class BackgroundQueueTests(unittest.TestCase):
    owner = "fixture-owner"
    people = ("fixture-a", "fixture-b", "fixture-c", "fixture-d", "fixture-e", "fixture-f", "fixture-g", "fixture-h")

    def setUp(self):
        directory = self.enterContext(TemporaryDirectory())
        account = {"directory": Path(directory), "source": {"profile": self.owner, "historyAvailable": True}}
        self.inbox = {"revision": None, "started": 0, "seen": {}, "pending": {}}
        self.enterContext(patch.multiple(
            server, ACTIVE_ACCOUNT=account, CLI=Path(__file__), BACKGROUND_INBOX=self.inbox,
            AUTOMATION_PAUSED=Event(), MOMENTS_DESKTOP_REQUESTED=Event(), WORKBENCH_EXIT=Event(),
            AUTOMATION_STATUS={}, REPLY_LOOKUPS=set(), BACKGROUND_LOCK=Lock(),
            BACKGROUND_SCAN_LOCK=Lock(), BACKGROUND_DISPATCH_LOCK=Lock(),
        ))
        self.enterContext(patch.object(server, "reader_files_current", return_value=True))
        self.enterContext(patch.object(server, "history_private_contact", side_effect=self.contact))
        self.sessions = []
        self.messages = {}
        self.enterContext(patch.object(server, "wechat_cli", side_effect=lambda *args, **kwargs: self.sessions))
        self.enterContext(patch.object(server, "read_background_texts", side_effect=self.verified_messages))
        self.model_reply = self.enterContext(patch.object(server, "model_reply", return_value=("Test answer", [], None)))
        self.classify = self.enterContext(patch.object(server, "classify_group_request", return_value={"eligible": True}))
        self.stamp = int(time.time())
        server.init_database()

    @staticmethod
    def contact(identifier):
        return {"id": identifier, "name": identifier, "alias": identifier}

    def configure(self, *, reply="fixed", group=False):
        reply = {"enabled": bool(reply), "mode": reply or "fixed", "model": "fixture-model",
                 "baseUrl": "http://127.0.0.1:8765/v1", "targets": [self.contact(chat) for chat in self.people]}
        group = {"enabled": group, "adviser": {"id": "fixture-adviser", "name": "Adviser"}}
        with closing(server.database()) as db, db:
            db.executemany("INSERT INTO settings VALUES (?, ?)",
                           [("reply", json.dumps(reply)), ("group", json.dumps(group))])
        self.revision = server.automation_revision(server.read_settings())

    def verified_messages(self, owner, chats, context_chats, context_limit):
        return {chat: self.messages[chat] for chat in chats if chat in self.messages}

    def receive(self, chat, text, seconds=1, *, context=None):
        timestamp = self.stamp + seconds
        self.sessions = [{"username": chat, "last_message": text, "timestamp": timestamp,
                          "msg_type": "文本", "is_group": False},
                         *(row for row in self.sessions if row["username"] != chat)]
        self.messages[chat] = {"timestamp": timestamp, "text": text, "context": context or []}

    def scan(self):
        server.collect_background_messages(self.inbox)

    def next(self):
        return server.next_background_message(self.revision)

    def ack(self, item):
        return server.update_background_message({"eventId": item["eventId"], "customerId": item["customerId"]})

    def focus(self, item):
        return server.update_background_message(item | {"revision": self.revision}, request_focus=True)["allowed"]

    def reply_plan(self, item):
        return server.build_reply_plan(item | {"revision": self.revision, "customerId": item["replyCustomerId"]})

    def test_idle_and_source_scanning_do_not_call_models(self):
        self.configure(reply=None, group=True)
        self.receive(self.people[0], "From before automation started", seconds=-5)
        self.scan()
        self.scan()
        self.assertIsNone(self.next())
        self.classify.assert_not_called()
        self.model_reply.assert_not_called()
        self.receive(self.people[1], "A verified new group request")
        self.scan()
        self.classify.assert_not_called()
        self.assertEqual(self.next()["customerId"], self.people[1])
        self.assertEqual(self.next()["customerId"], self.people[1])
        self.classify.assert_called_once()

    def test_multiple_customers_remain_queued_while_moments_uses_wechat(self):
        self.configure()
        self.scan()
        server.MOMENTS_DESKTOP_REQUESTED.set()
        for index, chat in reversed(list(enumerate(self.people, 1))):
            self.receive(chat, f"New message {index}", seconds=index)
        self.scan()
        self.scan()
        self.assertIsNone(self.next())
        self.assertEqual(server.read_automation_status()["reply"], "desktop_busy")
        self.assertEqual(len(self.inbox["pending"]), 8)
        server.MOMENTS_DESKTOP_REQUESTED.clear()
        for chat in self.people:
            item = self.next()
            self.assertEqual(item["customerId"], chat)
            self.assertIsNotNone(self.reply_plan(item)["plan"])
            self.ack(item)
        self.assertIsNone(self.next())
        self.model_reply.assert_not_called()
        self.classify.assert_not_called()

    def test_pending_message_can_try_to_focus_again_without_interrupting_moments(self):
        self.configure()
        self.scan()
        first, second = self.people[:2]
        self.receive(first, "One pending message", seconds=1)
        self.scan()
        item = self.next()
        self.receive(second, "Another pending message", seconds=2)
        self.scan()
        earliest_retry = 100 + server.BACKGROUND_FOCUS_RETRY_DELAY
        with patch.object(server.time, "monotonic", return_value=100):
            self.assertTrue(self.focus(item))
            self.assertFalse(self.focus(item))
            self.assertFalse(self.focus(self.next()))
        self.assertEqual(self.next()["customerId"], second)
        self.ack(self.next())
        with patch.object(server.time, "monotonic", return_value=earliest_retry):
            server.MOMENTS_DESKTOP_REQUESTED.set()
            self.assertFalse(self.focus(item))
            server.MOMENTS_DESKTOP_REQUESTED.clear()
            self.assertEqual(self.next()["customerId"], first)
            self.assertTrue(self.focus(item))
            self.assertFalse(self.focus(item))

    def test_contact_verification_delay_only_applies_to_the_matching_message(self):
        self.configure()
        self.scan()
        first, second = self.people[:2]
        self.receive(first, "Contact temporarily unavailable", seconds=1)
        self.receive(second, "Independent conversation", seconds=2)
        self.scan()
        failed = self.next()
        with patch.object(server.time, "monotonic", return_value=100):
            server.update_background_message(failed | {"revision": self.revision}, defer=True)
            self.assertEqual(self.next()["customerId"], second)
            self.ack(self.next())
            self.assertIsNone(self.next())
        with patch.object(server.time, "monotonic", return_value=100 + server.BACKGROUND_DESKTOP_RETRY_DELAY):
            self.assertEqual(self.next()["eventId"], failed["eventId"])
            self.receive(first, "Newer message", seconds=3)
            self.scan()
            server.update_background_message(failed | {"revision": self.revision}, defer=True)
            self.assertEqual(self.next()["message"], "Newer message")

    def test_while_group_model_is_busy_new_messages_replace_only_their_own_chat(self):
        self.configure(group=True)
        self.scan()
        first, second = self.people[:2]
        self.receive(first, "Original request", seconds=1)
        self.scan()
        old = self.inbox["pending"][first].copy()
        started, release = Event(), Event()

        def classify(*_):
            started.set()
            self.assertTrue(release.wait(5))
            return {"eligible": True}

        with ThreadPoolExecutor() as pool:
            self.classify.side_effect = classify
            deciding = pool.submit(self.next)
            try:
                self.assertTrue(started.wait(3))
                self.receive(second, "Different customer", seconds=2)
                self.receive(first, "Latest request", seconds=3)
                pool.submit(self.scan).result(timeout=2)
                self.ack(old)
                self.assertEqual(self.inbox["pending"][first]["message"], "Latest request")
                self.assertIn(second, self.inbox["pending"])
            finally:
                release.set()
            self.assertIsNone(deciding.result(timeout=2))
        self.classify.side_effect = None
        current = self.next()
        self.assertEqual(current["customerId"], second)
        self.ack(current)
        self.assertEqual(self.next()["message"], "Latest request")

    def test_new_message_during_reply_generation_discards_the_old_answer(self):
        self.configure(reply="model")
        self.scan()
        first, second = self.people[:2]
        self.receive(first, "First question", seconds=1)
        self.scan()
        old = self.next()
        started, release = Event(), Event()

        def draft(*args, **kwargs):
            started.set()
            self.assertTrue(release.wait(5))
            return "Drafted old answer", [], None

        earlier = [{"role": "customer", "text": "First question", "daysBefore": 0}]
        with ThreadPoolExecutor() as pool:
            self.model_reply.side_effect = draft
            generating = pool.submit(self.reply_plan, old)
            try:
                self.assertTrue(started.wait(3))
                self.receive(second, "New customer question", seconds=2)
                self.receive(first, "Additional detail", seconds=3, context=earlier)
                pool.submit(self.scan).result(timeout=2)
            finally:
                release.set()
            self.assertEqual(generating.result(timeout=2), {"plan": None})
        self.ack(old)
        self.model_reply.side_effect = None
        current = self.next()
        self.assertEqual(current["customerId"], second)
        self.ack(current)
        current = self.next()
        self.assertEqual(current["message"], "Additional detail")
        self.assertIsNotNone(self.reply_plan(current)["plan"])
        self.assertEqual(self.model_reply.call_args.kwargs["conversation"], earlier)
        self.ack(current)
        self.assertIsNone(self.next())

    def test_ready_reply_cannot_start_after_a_newer_message_enters_the_queue(self):
        self.configure()
        self.scan()
        chat = self.people[0]
        self.receive(chat, "First question", seconds=1)
        self.scan()
        old = self.next()
        plan = self.reply_plan(old)["plan"]
        self.receive(chat, "More details", seconds=2)
        self.scan()
        self.assertEqual(server.begin_reply_delivery({"id": plan["id"], "revision": self.revision}), {"allowed": False})
        self.assertEqual(self.next()["message"], "More details")

    def test_confirming_a_send_does_not_remove_new_messages_from_the_queue(self):
        self.configure()
        self.scan()
        first, second = self.people[:2]
        self.receive(first, "First message", seconds=1)
        self.scan()
        old = self.next()
        plan = self.reply_plan(old)["plan"]
        self.assertTrue(server.begin_reply_delivery({"id": plan["id"], "revision": self.revision})["allowed"])
        self.receive(second, "Message during send", seconds=2)
        self.receive(first, "Follow-up during send", seconds=3)
        self.scan()
        with patch.object(server, "save_operation_record") as record:
            server.finish_reply_plan({"id": plan["id"], "state": "sent"})
            record.assert_called_once()
        self.ack(old)
        with closing(server.database()) as db:
            self.assertEqual(db.execute("SELECT state FROM reply_jobs WHERE id=?", (plan["id"],)).fetchone()[0], "sent")
        current = self.next()
        self.assertEqual(current["customerId"], second)
        self.ack(current)
        self.assertEqual(self.next()["message"], "Follow-up during send")

    def test_slow_model_failure_does_not_keep_the_next_customer_waiting(self):
        self.configure(reply="model")
        self.scan()
        first, second = self.people[:2]
        self.receive(first, "First question", seconds=1)
        self.receive(second, "Second question", seconds=2)
        self.scan()
        failed = server.AppError("Model timed out", 502)
        failed.__cause__ = TimeoutError()
        item = self.next()
        self.assertEqual(item["customerId"], first)
        self.model_reply.side_effect = failed
        self.assertEqual(self.reply_plan(item), {"plan": None, "retry": True})
        self.assertEqual(self.next()["customerId"], second)
        self.assertIn(first, self.inbox["pending"])


if __name__ == "__main__":
    unittest.main()

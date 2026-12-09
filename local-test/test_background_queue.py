import json
import sys
import time
import unittest
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Event, Lock
from types import SimpleNamespace
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import server


class BackgroundQueueTests(unittest.TestCase):
    owner = "fixture-owner"
    people = ("fixture-a", "fixture-b", "fixture-c", "fixture-d", "fixture-e", "fixture-f", "fixture-g", "fixture-h")

    def test_reinvite_welcome_requires_verified_members_and_is_reserved_once(self):
        self.configure(group=True)
        item = {"groupReinvite": {"receipt": "receipt", "groupId": "10@chatroom", "groupName": "Group"},
                "groupAdviser": {"id": "adviser"}}
        payload = {"id": "receipt", "groupId": "10@chatroom", "customerId": "customer",
                   "eventId": "event", "revision": self.revision}
        with closing(server.database()) as db, db:
            db.execute("INSERT INTO group_invitations VALUES (?,?,?,?,?)",
                       ("10@chatroom", "customer", "event", "completed", ""))
        identity = {"status": "present", "membersVerified": True, "groupNameUnique": True, "groupName": "Group"}
        with patch.object(server, "pending_group", return_value=item), \
             patch.object(server, "request_account", return_value=self.account), \
             patch.object(server, "read_group_identity", return_value=identity) as read:
            read.return_value = identity | {"membersVerified": False}
            self.assertFalse(server.begin_reinvite_welcome(payload)["allowed"])
            read.return_value = identity | {"groupNameUnique": False}
            self.assertFalse(server.begin_reinvite_welcome(payload)["allowed"])
            read.return_value = identity
            self.assertTrue(server.begin_reinvite_welcome(payload)["allowed"])
            self.assertFalse(server.begin_reinvite_welcome(payload)["allowed"])
            self.assertTrue(server.finish_reinvite_welcome(payload | {"state": "sent"})["ok"])
            self.assertFalse(server.finish_reinvite_welcome(payload | {"state": "sent"})["ok"])
        with closing(server.database()) as db:
            self.assertEqual(db.execute("SELECT state FROM group_invitation_welcomes").fetchone()[0], "sent")

    def setUp(self):
        directory = self.enterContext(TemporaryDirectory())
        self.account = {"key": "fixture-account", "directory": Path(directory),
                        "source": {"profile": self.owner, "historyAvailable": True}}
        self.inbox = {"revision": None, "started": 0, "seen": {}, "pending": {}}
        self.enterContext(patch.multiple(
            server, ACTIVE_ACCOUNT=self.account, CLI=Path(__file__), BACKGROUND_INBOX=self.inbox, BACKGROUND_RECOVERY=None,
            STATUS_CACHE=(0, {"connectionChecking": False}), SDK_CHILD=None, GROUP_WORKER_TOKEN="fixture-worker",
            AUTOMATION_PAUSED=Event(), MOMENTS_DESKTOP_REQUESTED=Event(), WORKBENCH_EXIT=Event(),
            AUTOMATION_STATUS={}, REPLY_LOOKUPS=set(), BACKGROUND_LOCK=Lock(),
            BACKGROUND_SCAN_LOCK=Lock(), BACKGROUND_DISPATCH_LOCK=Lock(), BACKGROUND_GROUP_VERIFY_LOCK=Lock(),
        ))
        self.enterContext(patch.object(server, "reader_files_current", return_value=True))
        self.enterContext(patch.object(server, "history_private_contact", side_effect=self.contact))
        self.sessions = []
        self.messages = {}
        self.enterContext(patch.object(server, "wechat_cli", side_effect=lambda *args, **kwargs: self.sessions))
        self.enterContext(patch.object(server, "background_sessions", side_effect=lambda *_: self.sessions))
        self.enterContext(patch.object(server, "read_background_texts", side_effect=self.verified_messages))
        self.enterContext(patch.object(server, "read_group_identity", return_value={"status": "unavailable"}))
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

    def verified_messages(self, owner, chats, context_chats=(), context_limit=20):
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

    def group_next(self):
        deadline = time.monotonic() + 3
        while time.monotonic() < deadline:
            item = self.next()
            if item is not None:
                return item
            Event().wait(0.01)
        self.fail("Group judgment did not finish")

    def ack(self, item):
        return server.update_background_message({"eventId": item["eventId"], "customerId": item["customerId"]})

    def focus(self, item):
        return server.update_background_message(item | {"revision": self.revision}, request_focus=True)["allowed"]

    def reply_plan(self, item):
        return server.build_reply_plan(item | {"revision": self.revision, "customerId": item["replyCustomerId"]})

    def test_group_enabled_without_classifier_does_not_bypass_group_decision(self):
        self.configure(group=True)
        settings = server.read_settings()
        settings["reply"]["model"] = ""
        reply_ready, group_ready = server.automation_readiness(
            settings["reply"], settings["group"], settings["reply"]["targets"], {})
        self.assertFalse(reply_ready)
        self.assertFalse(group_ready)

    def test_idle_and_source_scanning_do_not_call_models(self):
        self.configure(group=True)
        self.receive(self.people[0], "From before automation started", seconds=-5)
        self.scan()
        self.scan()
        self.assertIsNone(self.next())
        self.classify.assert_not_called()
        self.model_reply.assert_not_called()
        self.receive(self.people[1], "A verified new group request")
        self.scan()
        self.classify.assert_not_called()
        self.assertEqual(self.group_next()["customerId"], self.people[1])
        self.assertEqual(self.next()["customerId"], self.people[1])
        self.classify.assert_called_once()

    def test_reply_only_dispatch_clears_stale_group_analysis(self):
        self.configure(group=True)
        self.scan()
        self.receive(self.people[0], "A normal greeting")
        self.scan()
        item = self.inbox["pending"][self.people[0]]
        self.assertIsNotNone(item["groupCustomerId"])
        item["groupEligible"] = False
        server.report_automation_status({"kind": "group", "state": "analyzing"})
        result = self.next()
        self.assertIsNone(result["groupCustomerId"])
        self.assertEqual(server.read_automation_status()["group"], "background")

    def test_app_diagnostics_accept_only_fixed_events(self):
        with TemporaryDirectory() as directory, patch.object(server, "DATA", Path(directory)):
            data = Path(directory)
            (data / "cloud-diagnostics-enabled").touch()
            server.app_diagnostic("queued-reply")
            server.app_diagnostic("private message from Peter")
            text = (data / "automation-app.log").read_text(encoding="ascii")
            self.assertIn("Inbox stage: queued-reply.", text)
            self.assertNotIn("Peter", text)

    def test_reply_only_ignores_unconfigured_conversation(self):
        self.configure()
        self.scan()
        self.receive("fixture-outside-scope", "Do not open this conversation")
        self.receive(self.people[0], "Configured conversation", seconds=2)
        self.scan()
        self.assertNotIn("fixture-outside-scope", self.inbox["pending"])
        self.assertEqual(self.next()["customerId"], self.people[0])

    def test_group_automation_uses_reply_contact_scope(self):
        self.configure(group=True)
        self.scan()
        self.receive("fixture-outside-scope", "Please create a group", seconds=1)
        self.receive(self.people[0], "Please create a group", seconds=2)
        self.scan()
        self.assertNotIn("fixture-outside-scope", self.inbox["pending"])
        item = self.group_next()
        self.assertEqual(item["groupCustomerId"], self.people[0])
        self.assertEqual(item["replyCustomerId"], self.people[0])

    def test_disabled_auto_reply_cannot_trigger_group(self):
        self.configure(reply=None, group=True)
        self.scan()
        self.receive(self.people[0], "Please create a group")
        self.scan()
        self.assertIsNone(self.next())
        self.classify.assert_not_called()

    def test_sender_fallback_rechecks_the_latest_source_and_queued_event(self):
        self.configure()
        self.scan()
        chat = self.people[0]
        self.receive(chat, "Incoming message")
        self.scan()
        item = self.next()
        self.assertEqual(server.verify_background_anchor(item), {"matches": True, "reason": "verified"})
        original = self.messages[chat].copy()
        self.messages[chat]["text"] = ""  # The source reports a self-sent or unknown latest message.
        self.assertEqual(server.verify_background_anchor(item), {"matches": False, "reason": "source-changed"})
        self.messages[chat] = original
        def changed_during_read(*_):
            self.inbox["pending"][chat]["trailingImages"] = 1
            return {chat: original}
        with patch.object(server, "read_background_texts", side_effect=changed_during_read):
            self.assertEqual(server.verify_background_anchor(item), {"matches": False, "reason": "queue-changed"})
        self.inbox["pending"][chat]["trailingImages"] = 0
        self.receive(chat, "Newer message", seconds=2)
        self.assertFalse(server.verify_background_anchor(item)["matches"])
        self.scan()
        newer = self.next()
        self.assertFalse(server.verify_background_anchor(item)["matches"])
        self.assertTrue(server.verify_background_anchor(newer)["matches"])
        self.ack(newer)
        self.assertFalse(server.verify_background_anchor(newer)["matches"])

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
        self.assertEqual(self.next()["customerId"], first)
        with patch.object(server.time, "monotonic", return_value=earliest_retry):
            server.MOMENTS_DESKTOP_REQUESTED.set()
            self.assertFalse(self.focus(item))
            server.MOMENTS_DESKTOP_REQUESTED.clear()
            self.assertEqual(self.next()["customerId"], first)
            self.assertTrue(self.focus(item))
            self.assertFalse(self.focus(item))
        self.ack(item)
        self.assertEqual(self.next()["customerId"], second)

    def test_contact_verification_retry_keeps_the_current_conversation(self):
        self.configure()
        self.scan()
        first, second = self.people[:2]
        self.receive(first, "Contact temporarily unavailable", seconds=1)
        self.receive(second, "Independent conversation", seconds=2)
        self.scan()
        failed = self.next()
        with patch.object(server.time, "monotonic", return_value=100):
            server.update_background_message(failed | {"revision": self.revision}, defer=True)
            self.assertIsNone(self.next())
        with patch.object(server.time, "monotonic", return_value=100 + server.BACKGROUND_DESKTOP_RETRY_DELAY):
            self.assertEqual(self.next()["eventId"], failed["eventId"])
            self.receive(first, "Newer message", seconds=3)
            self.scan()
            server.update_background_message(failed | {"revision": self.revision}, defer=True)
            self.assertEqual(self.next()["message"], "Newer message")
            self.ack(self.next())
            self.assertEqual(self.next()["customerId"], second)

    def test_late_discovered_older_message_does_not_interrupt_current_customer(self):
        self.configure()
        self.scan()
        first, second = self.people[:2]
        self.receive(first, "Already being handled", seconds=2)
        self.scan()
        current = self.next()
        self.receive(second, "Older message discovered later", seconds=1)
        self.scan()
        self.assertEqual(self.next()["eventId"], current["eventId"])
        self.ack(current)
        self.assertEqual(self.next()["customerId"], second)

    def test_repeated_contact_failure_waits_without_blocking_other_conversations(self):
        self.configure()
        self.scan()
        first, second = self.people[:2]
        self.receive(first, "Cannot be verified", seconds=1)
        self.receive(second, "Waiting for a reply", seconds=2)
        self.scan()
        item = self.next()
        request = item | {"revision": self.revision, "kind": "group"}
        with patch.object(server.time, "monotonic", return_value=100):
            server.update_background_message(request, defer=True)
            self.assertIsNone(self.next())
        with patch.object(server.time, "monotonic", return_value=120):
            self.assertEqual(self.next()["eventId"], item["eventId"])
            server.update_background_message(request, defer=True)
            other = self.next()
            self.assertEqual(other["customerId"], second)
            self.ack(other)
            self.assertIsNone(self.next())
            self.assertIn(first, self.inbox["pending"])
        with patch.object(server.time, "monotonic", return_value=120 + server.BACKGROUND_CONVERSATION_COOLDOWN):
            self.assertEqual(self.next()["eventId"], item["eventId"])

    def test_account_verification_failure_does_not_move_to_other_conversation(self):
        self.configure()
        self.scan()
        first, second = self.people[:2]
        self.receive(first, "First", seconds=1)
        self.receive(second, "Second", seconds=2)
        self.scan()
        item = self.next()
        with patch.object(server.time, "monotonic", return_value=100):
            for _ in range(3):
                server.update_background_message(item | {"revision": self.revision, "kind": None}, defer=True)
            self.assertIsNone(self.next())
        with patch.object(server.time, "monotonic", return_value=120):
            self.assertEqual(self.next()["customerId"], first)

    def test_pending_retry_does_not_resume_another_held_conversation(self):
        self.configure(reply="model")
        self.scan()
        first = self.people[0]
        self.receive(first, "Still being handled")
        self.scan()
        item = self.next()
        with patch.object(server, "pending_held_reply") as held, patch.object(server.time, "monotonic", return_value=100):
            server.update_background_message(item | {"revision": self.revision}, defer=True)
            self.assertIsNone(self.next())
            held.assert_not_called()

    def test_verified_reconnection_restores_the_queue_and_reads_messages_during_the_gap(self):
        self.configure()
        self.scan()
        first, second = self.people[:2]
        self.receive(first, "Arrived before reconnect")
        self.scan()
        pending = self.next()
        server.change_active_account(None, retain_background=True)
        self.assertIsNone(self.next())
        self.receive(second, "Arrived while reconnecting", seconds=2)
        server.change_active_account(self.account | {"processId": 42})
        self.inbox = server.BACKGROUND_INBOX
        with self.assertRaisesRegex(server.AppError, "重新核对"):
            self.next()
        self.scan()
        self.assertEqual(self.next()["eventId"], pending["eventId"])
        self.ack(self.next())
        self.assertEqual(self.next()["customerId"], second)

    def test_recovery_does_not_transfer_to_another_account(self):
        self.configure()
        self.scan()
        self.receive(self.people[0], "Only belongs to the previous account")
        self.scan()
        self.assertTrue(self.inbox["pending"])
        server.change_active_account(None, retain_background=True)
        other = self.account | {"key": "other-account", "source": {"profile": "other-owner"}}
        server.change_active_account(other)
        self.assertFalse(server.BACKGROUND_INBOX["pending"])
        self.assertIsNone(server.BACKGROUND_RECOVERY)

    def test_unreadable_contacts_do_not_use_up_every_background_scan(self):
        self.configure(group=True)
        self.scan()
        for position, person in enumerate(self.people[:4], 1):
            self.receive(person, f"New request {position}", seconds=position)

        def contact(identifier):
            if identifier in self.people[:3]:
                raise server.AppError("Temporarily unavailable", 503)
            return self.contact(identifier)

        with patch.object(server, "history_private_contact", side_effect=contact):
            self.scan()
            self.scan()
        self.assertEqual(self.group_next()["customerId"], self.people[3])

    def test_reply_resolves_only_the_contact_for_the_current_message(self):
        self.configure()
        self.scan()
        self.receive(self.people[0], "Needs an answer")
        self.scan()
        item = self.next()

        def directory(*arguments):
            identifier = arguments[-1].removeprefix("--detail=")
            if identifier == self.people[1]:
                raise server.AppError("Old contact no longer exists", 409)
            return {"username": identifier, "alias": identifier, "is_group": False}

        with patch.object(server, "wechat_cli", side_effect=directory) as query:
            resolved = server.group_runtime(resolve=True, event_id=item["eventId"])
            self.assertEqual([contact["id"] for contact in resolved["replyTargets"]], [self.people[0]])
            self.assertEqual([call.args[-1] for call in query.call_args_list],
                             [f"--detail={self.owner}", f"--detail={self.people[0]}"])

    def test_group_preparation_can_resume_without_creating_twice(self):
        self.configure(group=True)
        self.scan()
        chat = self.people[0]
        self.receive(chat, "Customer explicitly asks for a group")
        self.scan()
        event = self.group_next() | {"revision": self.revision}
        plan = server.build_group_plan(event)["plan"]
        self.assertEqual(plan["groupName"], server.read_settings()["group"]["name"].replace("{客户}", chat))
        self.assertEqual(server.build_group_plan(event)["plan"], plan)
        request = event | {"id": plan["id"]}
        server.MOMENTS_DESKTOP_REQUESTED.set()
        self.assertFalse(server.begin_group_creation(request)["allowed"])
        server.MOMENTS_DESKTOP_REQUESTED.clear()
        self.assertTrue(server.begin_group_creation(request)["allowed"])
        self.assertFalse(server.begin_group_creation(request)["allowed"])
        self.assertIsNone(server.build_group_plan(event)["plan"])
        receipt = {"id": plan["id"], "completedAt": "2026-12-04T10:00:00+00:00"}
        server.finish_group_plan(receipt | {"state": "created", "members": ["Owner", "Customer", "Adviser"]})
        server.MOMENTS_DESKTOP_REQUESTED.set()
        self.assertFalse(server.group_runtime()["groupReady"])
        self.assertTrue(server.group_runtime()["groupMayFinish"])
        server.finish_group_plan(receipt | {"state": "welcomed"})
        server.finish_group_plan(receipt | {"state": "completed", "actualGroupName": plan["groupName"]})
        with closing(server.database()) as db:
            attempt = db.execute("SELECT customer_id, adviser_id, started_at, updated_at, state, actual_group_name "
                                 "FROM group_attempts WHERE receipt_id=?", (plan["id"],)).fetchone()
            self.assertEqual((attempt["customer_id"], attempt["adviser_id"], attempt["state"], attempt["actual_group_name"]),
                             (chat, "fixture-adviser", "completed", plan["groupName"]))
            self.assertTrue(attempt["started_at"] and attempt["updated_at"])
        log = server.operation_records("group", "")["items"]
        self.assertEqual([(record["groupName"], record["welcomeStatus"]) for record in log],
                         [(plan["groupName"], "completed")])

    def test_group_preconfirmation_failure_retains_attempt_and_can_retry(self):
        self.configure(group=True)
        self.scan()
        chat = self.people[0]
        self.receive(chat, "Create a group")
        self.scan()
        event = self.group_next() | {"revision": self.revision}
        plan = server.build_group_plan(event)["plan"]
        request = event | {"id": plan["id"]}
        self.assertTrue(server.begin_group_creation(request)["allowed"])
        server.finish_group_plan({"id": plan["id"], "state": "notStarted"})
        with closing(server.database()) as db:
            self.assertEqual(db.execute("SELECT state FROM group_attempts WHERE receipt_id=?", (plan["id"],)).fetchone()[0], "notStarted")
            self.assertFalse(server.existing_group_job(db, chat, event["formerGroupId"]))
        self.assertIsNotNone(server.build_group_plan(event)["plan"])
        self.assertTrue(server.begin_group_creation(request)["allowed"])
        server.finish_group_plan({"id": plan["id"], "state": "uncertain"})
        with closing(server.database()) as db:
            attempts = [row[0] for row in db.execute("SELECT state FROM group_attempts WHERE receipt_id=? ORDER BY id", (plan["id"],))]
            self.assertEqual(attempts, ["notStarted", "uncertain"])
            self.assertTrue(server.existing_group_job(db, chat, event["formerGroupId"]))

    def test_completed_group_records_a_new_candidate_but_never_as_certain(self):
        def reader(selection):
            if selection["mode"] == "group-snapshot":
                return {"status": "ready", "groupIds": ["old@chatroom"]}
            self.assertEqual(selection["baseline"], ["old@chatroom"])
            return {"status": "candidate", "groupId": "new@chatroom"}
        server.read_group_identity.side_effect = reader
        self.configure(group=True)
        self.scan()
        chat = self.people[0]
        self.receive(chat, "Create a group")
        self.scan()
        event = self.group_next() | {"revision": self.revision}
        plan = server.build_group_plan(event)["plan"]
        self.assertTrue(server.begin_group_creation(event | {"id": plan["id"]})["allowed"])
        receipt = {"id": plan["id"], "completedAt": "2026-12-04T10:00:00+00:00"}
        server.finish_group_plan(receipt | {"state": "created", "members": ["Owner", "Customer", "Adviser"]})
        server.finish_group_plan(receipt | {"state": "welcomed"})
        server.finish_group_plan(receipt | {"state": "completed", "actualGroupName": plan["groupName"]})
        deadline = time.monotonic() + 3
        while time.monotonic() < deadline:
            with closing(server.database()) as db:
                attempt = db.execute("SELECT baseline,identity_status,group_candidate FROM group_attempts "
                                     "WHERE receipt_id=?", (plan["id"],)).fetchone()
            if attempt["identity_status"]:
                break
            Event().wait(0.01)
        self.assertEqual(json.loads(attempt["baseline"]), ["old@chatroom"])
        self.assertEqual(attempt["identity_status"], "candidate")
        self.assertEqual(attempt["group_candidate"], "new@chatroom")

    def test_created_group_id_is_preserved_when_rename_fails(self):
        def reader(selection):
            if selection["mode"] == "group-snapshot":
                return {"status": "ready", "groupIds": ["old@chatroom"]}
            self.assertEqual(selection["groupName"], "Customer、Adviser")
            return {"status": "candidate", "groupId": "new@chatroom"}
        server.read_group_identity.side_effect = reader
        self.configure(group=True)
        self.scan()
        chat = self.people[0]
        self.receive(chat, "Create a group")
        self.scan()
        event = self.group_next() | {"revision": self.revision}
        plan = server.build_group_plan(event)["plan"]
        self.assertTrue(server.begin_group_creation(event | {"id": plan["id"]})["allowed"])
        receipt = {"id": plan["id"], "completedAt": "2026-12-04T10:00:00+00:00"}
        server.finish_group_plan(receipt | {"state": "created", "members": ["Owner", "Customer", "Adviser"],
                                            "actualGroupName": "Customer、Adviser"})
        server.finish_group_plan(receipt | {"state": "welcomed"})
        server.finish_group_plan(receipt | {"state": "renameFailed"})
        deadline = time.monotonic() + 3
        while time.monotonic() < deadline:
            with closing(server.database()) as db:
                attempt = db.execute("SELECT state, identity_status, group_candidate FROM group_attempts "
                                     "WHERE receipt_id=?", (plan["id"],)).fetchone()
            if attempt["identity_status"]:
                break
            Event().wait(0.01)
        self.assertEqual(tuple(attempt), ("renameFailed", "candidate", "new@chatroom"))

    def test_stale_capture_cannot_overwrite_candidate_after_group_name_changes(self):
        self.configure(group=True)
        self.scan()
        chat = self.people[0]
        self.receive(chat, "Create a group")
        self.scan()
        event = self.group_next() | {"revision": self.revision}
        plan = server.build_group_plan(event)["plan"]
        self.assertTrue(server.begin_group_creation(event | {"id": plan["id"]})["allowed"])
        receipt = {"id": plan["id"], "completedAt": "2026-12-04T10:00:00+00:00"}
        server.finish_group_plan(receipt | {"state": "created", "members": ["Owner", "Customer", "Adviser"]})
        server.finish_group_plan(receipt | {"state": "welcomed"})
        server.finish_group_plan(receipt | {"state": "completed", "actualGroupName": plan["groupName"]})
        with closing(server.database()) as db, db:
            row = db.execute("SELECT id FROM group_attempts WHERE receipt_id=?", (plan["id"],)).fetchone()
            db.execute("UPDATE group_attempts SET identity_status='candidate',group_candidate='correct@chatroom' "
                       "WHERE id=?", (row["id"],))
        server.read_group_identity.return_value = {"status": "candidate", "groupId": "stale@chatroom"}
        server.capture_group_id(row["id"], plan["id"], self.owner, chat, "fixture-adviser",
                                "obsolete name", [], event["eventId"])
        with closing(server.database()) as db:
            candidate = db.execute("SELECT group_candidate FROM group_attempts WHERE id=?", (row["id"],)).fetchone()[0]
        self.assertEqual(candidate, "correct@chatroom")

    def test_old_rename_failure_backfills_only_verified_creation_records(self):
        self.configure(group=True)
        with closing(server.database()) as db, db:
            for receipt, state, baseline in (("verified", "renameFailed", '["old@chatroom"]'),
                                             ("uncertain", "uncertain", '[]'),
                                             ("missing-baseline", "renameFailed", None)):
                db.execute("INSERT INTO group_jobs VALUES (?,?,?,?)", (receipt, receipt, "Project", state))
                db.execute("INSERT INTO group_attempts "
                           "(receipt_id,customer_id,adviser_id,started_at,updated_at,state,actual_group_name,baseline) "
                           "VALUES (?,?,?,'now','now',?,?,?)",
                           (receipt, receipt, "fixture-adviser", state, "Customer、Adviser", baseline))
        server.read_group_identity.return_value = {"status": "candidate", "groupId": "new@chatroom"}
        with patch.object(server, "history_profile", return_value=self.owner):
            server.backfill_failed_group_ids(self.account)
        with closing(server.database()) as db:
            rows = db.execute("SELECT receipt_id,identity_status,group_candidate FROM group_attempts ORDER BY id").fetchall()
        self.assertEqual([tuple(row) for row in rows], [("verified", "candidate", "new@chatroom"),
                                                        ("uncertain", None, None), ("missing-baseline", None, None)])
        server.read_group_identity.assert_called_once()
        selection = server.read_group_identity.call_args.args[0]
        self.assertEqual(selection["groupName"], "Customer、Adviser")
        self.assertEqual(selection["requestedName"], "Project")

    def test_rename_recovery_requires_configured_customer_and_unique_verified_recorded_group(self):
        self.configure(group=True)
        customer = self.people[0]
        with closing(server.database()) as db, db:
            db.execute("INSERT INTO group_jobs VALUES ('receipt', ?, 'New group name', 'renameFailed')", (customer,))
            db.execute("INSERT INTO group_attempts "
                       "(receipt_id,customer_id,adviser_id,started_at,updated_at,state,actual_group_name,"
                       "identity_status,group_candidate) VALUES ('receipt',?,'fixture-adviser','now','now',"
                       "'renameFailed','Old group name','candidate','100@chatroom')", (customer,))
        valid = {"status": "present", "membersVerified": True, "groupNameUnique": True, "groupName": "Old group name"}
        server.read_group_identity.return_value = valid
        result = server.group_rename_recovery_candidate(self.revision)
        self.assertEqual((result["id"], result["groupId"], result["currentName"], result["requestedName"]),
                         ("receipt", "100@chatroom", "Old group name", "New group name"))
        self.assertEqual(server.read_group_identity.call_args.args[0]["recordedName"], "Old group name")
        for invalid, reason in ((valid | {"membersVerified": False}, "rename-recovery-members-unverified"),
                                (valid | {"groupNameUnique": False}, "rename-recovery-name-ambiguous"),
                                (valid | {"groupName": "Unrelated group"}, "rename-recovery-name-changed"),
                                (valid | {"status": "unavailable"}, "rename-recovery-id-unavailable")):
            server.read_group_identity.return_value = invalid
            with patch.object(server, "app_diagnostic") as diagnostic:
                self.assertIsNone(server.group_rename_recovery_candidate(self.revision))
                diagnostic.assert_called_with(reason)
        server.read_group_identity.return_value = valid
        with closing(server.database()) as db, db:
            db.execute("UPDATE group_attempts SET customer_id='not-configured' WHERE receipt_id='receipt'")
        self.assertIsNone(server.group_rename_recovery_candidate(self.revision))
        self.assertIsNone(server.group_rename_recovery_candidate("outdated-revision"))

    def test_rename_recovery_claim_is_exclusive_and_restored_after_interruption(self):
        self.configure(group=True)
        customer = self.people[0]
        with closing(server.database()) as db, db:
            db.execute("INSERT INTO group_jobs VALUES ('receipt', ?, 'New group name', 'renameFailed')", (customer,))
            db.execute("INSERT INTO group_attempts "
                       "(receipt_id,customer_id,adviser_id,started_at,updated_at,state,actual_group_name,"
                       "identity_status,group_candidate) VALUES ('receipt',?,'fixture-adviser','now','now',"
                       "'renameFailed','Old group name','candidate','100@chatroom')", (customer,))
        server.read_group_identity.return_value = {"status": "present", "membersVerified": True,
                                                   "groupNameUnique": True, "groupName": "Old group name"}
        claimed = server.claim_group_rename_recovery(self.revision)
        self.assertEqual(claimed["id"], "receipt")
        self.assertTrue(server.verify_group_rename_recovery(claimed)["allowed"])
        self.assertFalse(server.verify_group_rename_recovery(claimed | {"groupId": "other@chatroom"})["allowed"])
        server.read_group_identity.return_value = {"status": "present", "membersVerified": False,
                                                   "groupNameUnique": True, "groupName": "Old group name"}
        self.assertFalse(server.verify_group_rename_recovery(claimed)["allowed"])
        server.read_group_identity.return_value = {"status": "present", "membersVerified": True,
                                                   "groupNameUnique": True, "groupName": "Old group name"}
        self.assertIsNone(server.claim_group_rename_recovery(self.revision))
        self.assertTrue(server.release_group_rename_recovery("receipt"))
        self.assertFalse(server.release_group_rename_recovery("receipt"))
        self.assertEqual(server.claim_group_rename_recovery(self.revision)["id"], "receipt")
        server.recover_interrupted_operations()
        with closing(server.database()) as db:
            state = db.execute("SELECT state FROM group_jobs WHERE id='receipt'").fetchone()[0]
        self.assertEqual(state, "renameFailed")
        claimed = server.claim_group_rename_recovery(self.revision)
        self.assertEqual(claimed["id"], "receipt")
        self.assertFalse(server.finish_group_rename_recovery(claimed | {"groupId": "other@chatroom"})["ok"])
        self.assertTrue(server.finish_group_rename_recovery(claimed)["ok"])
        self.assertFalse(server.finish_group_rename_recovery(claimed)["ok"])
        with closing(server.database()) as db:
            self.assertEqual(db.execute("SELECT state FROM group_jobs WHERE id='receipt'").fetchone()[0], "completed")

    def test_group_prepared_for_an_old_message_cannot_start(self):
        self.configure(group=True)
        self.scan()
        chat = self.people[0]
        self.receive(chat, "The first group request")
        self.scan()
        event = self.group_next() | {"revision": self.revision}
        plan = server.build_group_plan(event)["plan"]
        self.receive(chat, "Please use this newer detail", seconds=2)
        self.scan()
        self.assertFalse(server.begin_group_creation(event | {"id": plan["id"]})["allowed"])
        replacement = server.build_group_plan(self.group_next() | {"revision": self.revision})["plan"]
        self.assertNotEqual(replacement["id"], plan["id"])

    def test_workbench_restart_recovers_only_a_verified_unstarted_group(self):
        self.configure(group=True)
        self.scan()
        chat = self.people[0]
        self.receive(chat, "Verified before restart")
        self.scan()
        before = self.group_next() | {"revision": self.revision}
        plan = server.build_group_plan(before)["plan"]
        self.inbox = server.BACKGROUND_INBOX = {"revision": None, "started": 0, "seen": {}, "pending": {}}
        self.scan()
        resumed = self.next() | {"revision": self.revision}
        self.assertEqual(server.build_group_plan(resumed)["plan"], plan)
        self.classify.assert_called_once()

    def test_window_handoff_leaves_a_ready_reply_available(self):
        self.configure()
        self.scan()
        self.receive(self.people[0], "Waiting for the window")
        self.scan()
        item = self.next()
        plan = self.reply_plan(item)["plan"]
        server.MOMENTS_DESKTOP_REQUESTED.set()
        request = {"id": plan["id"], "revision": self.revision}
        self.assertFalse(server.begin_reply_delivery(request)["allowed"])
        server.MOMENTS_DESKTOP_REQUESTED.clear()
        self.assertEqual(self.reply_plan(self.next())["plan"], plan)
        self.assertTrue(server.begin_reply_delivery(request)["allowed"])

    def test_inflight_reply_finishes_before_moments_uses_desktop(self):
        self.configure()
        self.scan()
        self.receive(self.people[0], "Waiting for the window")
        self.scan()
        item = self.next()
        plan = self.reply_plan(item)["plan"]
        request = {"id": plan["id"], "revision": self.revision}
        exited, entered, release = Event(), Event(), Event()

        class Child:
            def poll(self):
                return 0 if exited.is_set() else None

        def moments():
            with server.moments_desktop():
                entered.set()
                self.assertTrue(release.wait(3))

        with patch.multiple(server, SDK_CHILD=Child(), SDK_WINDOW_LOCK=Lock()):
            with ThreadPoolExecutor() as pool:
                task = pool.submit(moments)
                try:
                    self.assertTrue(server.MOMENTS_DESKTOP_REQUESTED.wait(2))
                    self.assertFalse(entered.is_set())
                    self.assertTrue(server.begin_reply_delivery(request)["allowed"])
                    exited.set()
                    self.assertTrue(entered.wait(2))
                    self.assertFalse(server.begin_reply_delivery(request)["allowed"])
                finally:
                    exited.set()
                    release.set()
                task.result(timeout=3)

    def test_moments_handoff_rejects_a_different_pending_reply(self):
        self.configure()
        self.scan()
        self.receive(self.people[0], "First")
        self.receive(self.people[1], "Second")
        self.scan()
        first = self.next()
        second = next(item for item in self.inbox["pending"].values() if item["eventId"] != first["eventId"])
        second_plan = self.reply_plan(second)["plan"]
        self.assertNotEqual(first["eventId"], second["eventId"])

        class Child:
            def poll(self):
                return None

        with patch.object(server, "SDK_CHILD", Child()):
            server.MOMENTS_DESKTOP_REQUESTED.set()
            self.assertFalse(server.begin_reply_delivery({"id": second_plan["id"], "revision": self.revision})["allowed"])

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
        current = self.group_next()
        self.assertEqual(current["message"], "Latest request")
        self.ack(current)
        self.assertEqual(self.group_next()["customerId"], second)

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
        self.assertEqual(current["message"], "Additional detail")
        self.assertIsNotNone(self.reply_plan(current)["plan"])
        self.assertEqual(self.model_reply.call_args.kwargs["conversation"], earlier)
        self.ack(current)
        self.assertEqual(self.next()["customerId"], second)
        self.ack(self.next())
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
        self.assertEqual(current["message"], "Follow-up during send")
        self.ack(current)
        self.assertEqual(self.next()["customerId"], second)

    def test_model_retry_finishes_before_switching_customers(self):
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
        self.assertIsNone(self.next())
        self.assertIn(first, self.inbox["pending"])
        retry_at = self.inbox["pending"][first]["replyRetryAt"]
        with patch.object(server.time, "monotonic", return_value=retry_at):
            self.assertEqual(self.reply_plan(self.next()), {"plan": None, "retry": True})
            self.assertIsNone(self.next())
        retry_at = self.inbox["pending"][first]["replyRetryAt"]
        self.model_reply.side_effect = None
        with patch.object(server.time, "monotonic", return_value=retry_at):
            current = self.next()
            self.assertEqual(current["customerId"], first)
            self.assertIsNotNone(self.reply_plan(current)["plan"])
            self.ack(current)
            self.assertEqual(self.next()["customerId"], second)

    def test_pending_message_survives_restart_and_uses_new_settings(self):
        self.configure()
        self.scan()
        chat = self.people[0]
        self.receive(chat, "Awaiting reply")
        self.scan()
        self.inbox = server.BACKGROUND_INBOX = {"revision": None, "started": 0, "seen": {}, "pending": {}}
        self.scan()
        item = self.next()
        self.assertIsNotNone(self.reply_plan(item)["plan"])
        server.save_settings("reply", {"fixedText": "Updated reply"})
        self.revision = server.automation_revision(server.read_settings())
        self.scan()
        restored = self.next()
        self.assertEqual(restored["eventId"], item["eventId"])
        self.assertEqual(self.reply_plan(restored)["plan"]["text"], "Updated reply")
        self.ack(restored)
        self.inbox = server.BACKGROUND_INBOX = {"revision": None, "started": 0, "seen": {}, "pending": {}}
        self.scan()
        self.assertIsNone(self.next())

    def test_followup_image_preserves_verified_waiting_text(self):
        self.configure()
        self.scan()
        chat = self.people[0]
        self.receive(chat, "Can I get a quote?")
        self.scan()
        event = self.inbox["pending"][chat]["eventId"]
        self.sessions[0].update(timestamp=self.stamp + 2, msg_type="图片", last_message="[图片]")
        self.messages[chat].update(latestTimestamp=self.stamp + 2, trailingImages=1)
        self.scan()
        current = self.next()
        self.assertEqual((current["eventId"], current["trailingImages"]), (event, 1))
        self.assertIsNotNone(self.reply_plan(current)["plan"])

    def test_recent_group_activity_does_not_hide_private_message_after_first_page(self):
        self.configure()
        self.scan()
        chat = self.people[0]
        self.receive(chat, "After 200 newer group sessions")
        self.sessions[:0] = [{"username": f"{index}@chatroom", "is_group": True, "timestamp": self.stamp + 2}
                            for index in range(200)]
        self.scan()
        self.assertEqual(self.next()["customerId"], chat)

    def test_slow_group_judgment_keeps_customer_order(self):
        self.configure(group=True)
        self.scan()
        first, second = self.people[:2]
        self.receive(first, "First greeting")
        self.receive(second, "Second greeting", seconds=2)
        self.scan()
        started, release = Event(), Event()

        def classify(*args):
            started.set()
            if not release.wait(3):
                raise AssertionError("Fixture did not release the group classifier")
            return {"eligible": True}

        with patch.object(server, "BACKGROUND_GROUP_MODEL_LOCK", Lock()) as model_lock:
            self.classify.side_effect = classify
            try:
                self.assertIsNone(self.next())
                self.assertTrue(started.wait(2))
                deadline = self.inbox["pending"][first]["groupDeadline"]
                with patch.object(server.time, "monotonic", return_value=deadline):
                    self.assertIsNone(self.next())
                    self.assertNotIn("groupEligible", self.inbox["pending"][first])
                    self.assertIn(second, self.inbox["pending"])
            finally:
                release.set()
                finished = model_lock.acquire(timeout=2)
                if finished:
                    model_lock.release()
                self.assertTrue(finished)
        result = self.group_next()
        self.assertEqual(result["groupCustomerId"], first)
        self.ack(result)

    def test_failed_group_judgment_keeps_message_pending_instead_of_replying(self):
        self.configure(group=True)
        self.scan()
        customer = self.people[0]
        self.receive(customer, "Please arrange a group")
        self.scan()
        finished = Event()
        def fail(*_):
            try:
                raise server.AppError("classification unavailable", 502)
            finally:
                finished.set()
        self.classify.side_effect = fail
        self.assertIsNone(self.next())
        self.assertTrue(finished.wait(2))
        with server.BACKGROUND_GROUP_MODEL_LOCK:
            pass
        self.assertIsNone(self.next())
        self.assertNotIn("groupEligible", self.inbox["pending"][customer])
        self.assertGreater(self.inbox["pending"][customer]["groupRetryAt"], time.monotonic())
        self.model_reply.assert_not_called()

    def test_group_ineligible_dispatches_reply(self):
        self.configure(group=True)
        self.scan()
        self.classify.return_value = {"eligible": False}
        customer = self.people[0]
        self.receive(customer, "Hello")
        self.scan()
        item = self.group_next()
        self.assertIsNone(item["groupCustomerId"])
        self.assertEqual(item["replyCustomerId"], customer)

    def test_interrupted_send_and_group_leave_visible_records_without_automatic_repeat(self):
        self.configure()
        self.scan()
        customer = self.people[0]
        self.receive(customer, "Please reply")
        self.scan()
        item = self.next()
        receipt = self.reply_plan(item)["plan"]["id"]
        self.assertTrue(server.begin_reply_delivery({"id": receipt, "revision": self.revision})["allowed"])
        with closing(server.database()) as db, db:
            db.execute("INSERT INTO group_jobs VALUES ('fixture-group', ?, 'Expected name', 'creating')", (customer,))
        server.recover_interrupted_operations()
        self.inbox = server.BACKGROUND_INBOX = {"revision": None, "started": 0, "seen": {}, "pending": {}}
        self.scan()
        self.assertIsNone(self.next())
        self.assertEqual(server.operation_records("reply", "")["items"][0]["outcome"], "uncertain")
        group = server.operation_records("group", "")["items"][0]
        self.assertEqual(group["outcome"], "uncertain")
        with closing(server.database()) as db:
            self.assertTrue(server.existing_group_job(db, customer, customer))
        server.clear_unconfirmed_group(group["id"])
        self.assertEqual(server.operation_records("group", "")["items"][0]["outcome"], "notCreated")
        with closing(server.database()) as db:
            self.assertFalse(server.existing_group_job(db, customer, customer))

    def test_existing_creation_checks_saved_id_and_never_creates_on_missing_cache_entry(self):
        self.configure(group=True)
        self.scan()
        customer = self.people[0]
        with closing(server.database()) as db, db:
            db.execute("INSERT INTO group_jobs VALUES ('receipt', ?, 'Project', 'completed')", (customer,))
            db.execute("INSERT INTO group_attempts (receipt_id,customer_id,adviser_id,started_at,updated_at,state,"
                       "identity_status,group_candidate) VALUES ('receipt',?,'fixture-adviser','now','now',"
                       "'completed','candidate','100@chatroom')", (customer,))
        server.read_group_identity.return_value = {"status": "not-found"}
        self.receive(customer, "Please arrange a group")
        self.scan()
        item = self.inbox["pending"][customer]
        result = self.group_next()
        deadline = time.monotonic() + 3
        while not item.get("savedGroupIdCheck") and time.monotonic() < deadline:
            Event().wait(0.01)
        self.assertEqual(item.get("savedGroupIdCheck"), "not-found")
        server.read_group_identity.assert_called_with({"mode": "group-id-check", "owner": self.owner,
                                                      "groupId": "100@chatroom", "customer": customer,
                                                      "adviser": "fixture-adviser", "inviteCheck": True})
        self.assertFalse(item["groupEligible"])
        self.assertIsNone(result["groupCustomerId"])

    def test_group_handoff_requires_saved_id_and_verified_members(self):
        self.configure(reply="model", group=True)
        self.scan()
        customer = self.people[0]
        with closing(server.database()) as db, db:
            db.execute("INSERT INTO group_jobs VALUES ('receipt', ?, 'Project', 'completed')", (customer,))
            db.execute("INSERT INTO group_attempts (receipt_id,customer_id,adviser_id,started_at,updated_at,state,"
                       "identity_status,group_candidate) VALUES ('receipt',?,'fixture-adviser','now','now',"
                       "'completed','candidate','100@chatroom')", (customer,))
        server.read_group_identity.return_value = {"status": "present", "membersVerified": True}
        self.receive(customer, "How should I apply?")
        self.scan()
        item = self.group_next()
        self.assertIsNotNone(self.reply_plan(item)["plan"])
        self.assertTrue(self.model_reply.call_args.kwargs["group_confirmed"])
        self.assertTrue(any(call.args[0].get("customer") == customer and
                            call.args[0].get("adviser") == "fixture-adviser"
                            for call in server.read_group_identity.call_args_list))
        server.read_group_identity.return_value = {"status": "present", "membersVerified": False}
        self.assertFalse(server.confirmed_reply_group(customer, customer))
        server.read_group_identity.return_value = {"status": "not-found"}
        self.assertFalse(server.confirmed_reply_group(customer, customer))

    def test_left_customer_invites_recorded_group_once_and_confirms_members(self):
        self.configure(group=True)
        self.scan()
        customer = self.people[0]
        with closing(server.database()) as db, db:
            db.execute("INSERT INTO group_jobs VALUES ('receipt', ?, 'Project', 'completed')", (customer,))
            db.execute("INSERT INTO group_attempts (receipt_id,customer_id,adviser_id,started_at,updated_at,state,"
                       "identity_status,group_candidate) VALUES ('receipt',?,'fixture-adviser','now','now',"
                       "'completed','candidate','100@chatroom')", (customer,))
        server.read_group_identity.return_value = {
            "status": "present", "membersVerified": False,
            "members": {"owner": True, "customer": False, "adviser": True},
            "inviteSafe": True, "groupName": "Project", "customerName": customer, "customerAlias": customer}
        self.receive(customer, "Please arrange a group")
        self.scan()
        item = self.group_next()
        self.assertEqual(item["groupReinvite"]["groupId"], "100@chatroom")
        plan = server.build_group_plan(item | {"revision": self.revision})["plan"]
        self.assertEqual(plan["mode"], "reinvite")
        args = {"id": plan["id"], "groupId": plan["groupId"], "customerId": customer,
                "eventId": item["eventId"], "revision": self.revision}
        self.assertTrue(server.begin_group_invitation(args)["allowed"])
        self.assertFalse(server.begin_group_invitation(args)["allowed"])
        self.assertFalse(server.finish_group_invitation(args | {"state": "check"})["confirmed"])
        server.read_group_identity.return_value = {"status": "present", "membersVerified": True}
        self.assertTrue(server.finish_group_invitation(args | {"state": "check"})["confirmed"])
        with closing(server.database()) as db:
            self.assertEqual(db.execute("SELECT state FROM group_invitations").fetchone()[0], "completed")

    def test_ambiguous_group_never_invites_or_creates_again(self):
        self.configure(group=True)
        self.scan()
        customer = self.people[0]
        with closing(server.database()) as db, db:
            db.execute("INSERT INTO group_jobs VALUES ('receipt', ?, 'Project', 'completed')", (customer,))
            db.execute("INSERT INTO group_attempts (receipt_id,customer_id,adviser_id,started_at,updated_at,state,"
                       "identity_status,group_candidate) VALUES ('receipt',?,'fixture-adviser','now','now',"
                       "'completed','candidate','100@chatroom')", (customer,))
        server.read_group_identity.return_value = {
            "status": "present", "membersVerified": False, "inviteSafe": False,
            "members": {"owner": True, "customer": False, "adviser": True}}
        self.receive(customer, "Please arrange a group")
        self.scan()
        item = self.group_next()
        self.assertIsNone(item["groupCustomerId"])
        with closing(server.database()) as db:
            self.assertEqual(db.execute("SELECT count(*) FROM group_invitations").fetchone()[0], 0)

    def test_uncertain_group_preserves_queued_reply_and_blocks_repeat_group(self):
        self.configure()
        self.scan()
        customer = self.people[0]
        self.receive(customer, "A pending reply")
        self.scan()
        item = self.next()
        with closing(server.database()) as db, db:
            db.execute("INSERT INTO group_jobs VALUES ('fixture-group', ?, 'Expected name', 'creating')", (customer,))
        server.finish_group_plan({"id": "fixture-group", "state": "uncertain"})
        with closing(server.database()) as db:
            self.assertTrue(server.existing_group_job(db, customer, customer))
        plan = self.reply_plan(item)["plan"]
        self.assertIsNotNone(plan)
        self.assertTrue(server.begin_reply_delivery({"id": plan["id"], "revision": self.revision})["allowed"])

    def test_unconfirmed_group_allows_reply_without_creating_duplicate(self):
        self.configure(reply="model", group=True)
        self.scan()
        customer = self.people[0]
        with closing(server.database()) as db, db:
            db.execute("INSERT INTO group_jobs VALUES ('fixture-group', ?, 'Expected name', 'uncertain')", (customer,))
        self.receive(customer, "Please arrange a group")
        self.scan()
        with (patch.object(server, "active_reader_config", return_value=Path("fixture.json")),
              patch.object(server, "run_local", return_value=SimpleNamespace(returncode=0, stdout='{"status":"candidate"}'))):
            deadline = time.monotonic() + 3
            dispatched = None
            while dispatched is None and time.monotonic() < deadline:
                dispatched = self.next()
                Event().wait(0.01)
            self.assertIsNotNone(dispatched)
            self.assertIsNone(dispatched["groupCustomerId"])
            self.assertEqual(dispatched["replyCustomerId"], customer)
            self.assertFalse(self.inbox["pending"][customer]["groupEligible"])
            self.assertTrue(self.inbox["pending"][customer]["groupUnconfirmedReported"])
            with server.BACKGROUND_GROUP_VERIFY_LOCK:
                pass
            self.assertEqual(self.inbox["pending"][customer]["groupLookupStatus"], "candidate")
        with closing(server.database()) as db:
            self.assertEqual(db.execute("SELECT state FROM group_jobs WHERE id='fixture-group'").fetchone()[0], "uncertain")
        self.assertIsNotNone(self.reply_plan(dispatched)["plan"])
        self.assertTrue(self.model_reply.call_args.kwargs["group_unconfirmed"])
        self.assertFalse(self.model_reply.call_args.kwargs.get("group_confirmed", False))

    def test_partial_history_merge_keeps_old_cards_and_manual_edits(self):
        self.configure(reply="model")
        with closing(server.database()) as db, db:
            db.execute("INSERT INTO history_cards (id,owner,topic_key,title,content,triggers) VALUES "
                       "(1,?,'terms','Terms','Previous terms','[]'),(2,?,'shipping','Shipping','Old shipping','[]')",
                       (self.owner, self.owner))
            db.execute("INSERT INTO history_card_drafts VALUES (?,'terms','Terms','New generated terms','[]'),"
                       "(?,'hours','Hours','New hours','[]')", (self.owner, self.owner))
        server.edit_history_card(1, {"title": "Terms", "content": "Manual terms", "enabled": False})
        config = server.read_settings()["reply"]
        with (patch.multiple(server, HISTORY_LEARNING={}, HISTORY_LEARNING_CANCEL=Event(), HISTORY_LEARNING_LOCK=Lock()),
              patch.object(server, "notify_history_learning")):
            server.finish_history_learning(self.owner, config, {"state": "partial"}, "")
            with closing(server.database()) as db:
                cards = list(map(tuple, db.execute("SELECT topic_key,content,enabled FROM history_cards ORDER BY topic_key")))
            self.assertEqual(cards, [("hours", "New hours", 1), ("shipping", "Old shipping", 1),
                                     ("terms", "Manual terms", 0)])
            server.restore_history_library()
            with closing(server.database()) as db:
                self.assertEqual(db.execute("SELECT count(*) FROM history_cards").fetchone()[0], 2)


if __name__ == "__main__":
    unittest.main()

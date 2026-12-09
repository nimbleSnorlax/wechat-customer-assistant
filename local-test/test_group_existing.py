import ast
import re
import sqlite3
import unittest
from pathlib import Path


def load_matcher(name="matching_private_groups"):
    source = (Path(__file__).resolve().parents[1] / "style_history.py").read_text(encoding="utf-8")
    function = next(node for node in ast.parse(source).body if isinstance(node, ast.FunctionDef)
                    and node.name == name)
    namespace = {"re": re}
    helpers = [node for node in ast.parse(source).body if isinstance(node, ast.FunctionDef)
               and node.name == "unnamed_group_title_is_unique"]
    exec(compile(ast.Module(body=helpers + [function], type_ignores=[]), "style_history.py", "exec"), namespace)
    return namespace[function.name]


class ExistingGroupTests(unittest.TestCase):
    def setUp(self):
        self.db = sqlite3.connect(":memory:")
        self.db.executescript("""
            CREATE TABLE contact(id INTEGER PRIMARY KEY, username TEXT, alias TEXT, remark TEXT,
                                 nick_name TEXT, delete_flag INTEGER);
            CREATE TABLE chat_room(id INTEGER, username TEXT);
            CREATE TABLE chatroom_member(room_id INTEGER, member_id INTEGER);
            INSERT INTO contact VALUES (1,'owner','owner_alias','','Owner',0),
                (2,'customer','customer_alias','','Customer',0),
                (3,'adviser','adviser_alias','','Adviser',0),
                (4,'other','other_alias','','Other',0);
        """)
        self.match = load_matcher()
        self.identity = load_matcher("recorded_group_identity")
        self.exists = load_matcher("recorded_group_exists")

    def tearDown(self):
        self.db.close()

    def add_group(self, number, members):
        name = f"{number}@chatroom"
        self.db.execute("INSERT INTO contact VALUES (?,?,?,'',?,0)", (number, name, '', 'Group'))
        self.db.execute("INSERT INTO chat_room VALUES (?,?)", (number, name))
        self.db.executemany("INSERT INTO chatroom_member VALUES (?,?)", [(number, person) for person in members])

    def test_exact_identities_find_group_without_reading_messages(self):
        self.add_group(10, [1, 2, 3])
        self.add_group(11, [1, 2, 4])
        statements = []
        self.db.set_trace_callback(statements.append)
        result = self.match(self.db, "owner", "customer", "uia:owner_alias:adviser_alias")
        self.assertEqual(result["status"], "candidate")
        self.assertEqual(result["groupId"], "10@chatroom")
        self.assertFalse(any("message" in statement.lower() for statement in statements))

    def test_no_match_is_not_proof_that_group_was_never_created(self):
        self.add_group(10, [1, 2, 4])
        self.assertEqual(self.match(self.db, "owner", "customer", "adviser")["status"], "not-found")

    def test_multiple_matching_groups_are_ambiguous(self):
        self.add_group(10, [1, 2, 3])
        self.add_group(11, [1, 2, 3])
        self.assertEqual(self.match(self.db, "owner", "customer", "adviser")["status"], "ambiguous")

    def test_ambiguous_contact_identity_cannot_match(self):
        self.db.execute("UPDATE contact SET alias='adviser_alias' WHERE id=4")
        self.add_group(10, [1, 2, 3])
        self.assertEqual(self.match(self.db, "owner", "customer", "uia:owner_alias:adviser_alias")["status"], "unavailable")

    def test_group_with_extra_member_still_contains_all_three_people(self):
        self.add_group(10, [1, 2, 3, 4])
        result = self.match(self.db, "owner", "customer", "adviser")
        self.assertEqual(result["status"], "candidate")
        self.assertEqual(result["memberCount"], 4)

    def test_completed_receipt_and_new_group_record_identity_without_suffix(self):
        self.add_group(10, [1, 2, 3])
        receipt = "abcdef" + "0" * 26
        self.db.execute("UPDATE contact SET nick_name='Project' WHERE id=10")
        self.assertEqual(self.identity(self.db, "owner", "customer", "adviser", receipt,
                                       "Project", "completed", []),
                         {"status": "candidate", "groupId": "10@chatroom"})
        self.assertEqual(self.identity(self.db, "owner", "customer", "adviser", receipt,
                                       "Project", "completed", ["10@chatroom"])["status"], "preexisting")
        self.assertEqual(self.identity(self.db, "owner", "customer", "adviser", receipt,
                                       "Project", "completed", None)["status"], "unavailable")

    def test_member_overlap_or_unfinished_attempt_cannot_identify_group(self):
        self.add_group(10, [1, 2, 3])
        receipt = "abcdef" + "0" * 26
        self.db.execute("UPDATE contact SET nick_name='Project' WHERE id=10")
        for state, name in (("uncertain", "Project"), ("renameFailed", "Project"),
                            ("completed", "Different project")):
            self.assertEqual(self.identity(self.db, "owner", "customer", "adviser", receipt, name, state, [])["status"],
                             "unavailable")

    def test_missing_identity_and_group_cache_fail_with_specific_safe_reasons(self):
        receipt = "abcdef" + "0" * 26
        self.assertEqual(self.identity(self.db, "owner", "missing", "adviser", receipt,
                                       "Project", "completed", [])["reason"], "customer-identity")
        self.assertEqual(self.identity(self.db, "owner", "customer", "adviser", receipt,
                                       "Project", "completed", [])["reason"], "name-not-cached")
        self.add_group(10, [1, 2, 4])
        self.db.execute("UPDATE contact SET nick_name='Project' WHERE id=10")
        self.assertEqual(self.identity(self.db, "owner", "customer", "adviser", receipt,
                                       "Project", "completed", [])["reason"], "members-not-matched")
        # A similar or unrelated group remains ineligible; the reason never includes identifiers.
        self.assertEqual(self.identity(self.db, "owner", "customer", "adviser", receipt,
                                       "Project", "completed", [])["status"], "unavailable")

    def test_identical_named_groups_with_same_members_are_ambiguous(self):
        self.add_group(10, [1, 2, 3])
        self.add_group(11, [1, 2, 3])
        self.db.execute("UPDATE contact SET nick_name='Project' WHERE id IN (10,11)")
        result = self.identity(self.db, "owner", "customer", "adviser", "abcdef" + "0" * 26,
                               "Project", "completed", [])
        self.assertEqual(result["status"], "ambiguous")

    def test_unnamed_created_group_requires_snapshot_and_unique_default_title(self):
        self.add_group(10, [1, 2, 3])
        self.db.execute("UPDATE contact SET nick_name='' WHERE id=10")
        receipt = "abcdef" + "0" * 26
        title = "Adviser、Customer"
        result = self.identity(self.db, "owner", "customer", "adviser", receipt, title, "completed", [])
        self.assertEqual(result, {"status": "candidate", "groupId": "10@chatroom"})
        check = self.exists(self.db, "10@chatroom", "owner", "customer", "adviser", True, title)
        self.assertTrue(check["membersVerified"])
        self.assertTrue(check["groupNameUnique"])
        self.assertEqual(check["groupName"], title)
        self.assertEqual(self.identity(self.db, "owner", "customer", "adviser", receipt, title,
                                       "completed", ["10@chatroom"])["status"], "unavailable")
        self.assertFalse(self.exists(self.db, "10@chatroom", "owner", "customer", "adviser", True,
                                     "Unrelated title")["groupNameUnique"])

    def test_unnamed_group_recovery_fails_closed_for_ambiguity(self):
        self.add_group(10, [1, 2, 3])
        self.db.execute("UPDATE contact SET nick_name='' WHERE id=10")
        receipt = "abcdef" + "0" * 26
        title = "Adviser、Customer"
        self.add_group(11, [1, 2, 3])
        self.db.execute("UPDATE contact SET nick_name='' WHERE id=11")
        self.assertEqual(self.identity(self.db, "owner", "customer", "adviser", receipt, title,
                                       "completed", [])['status'], 'ambiguous')
        # Even an older unnamed group would make a search by the default title unsafe.
        self.assertEqual(self.identity(self.db, "owner", "customer", "adviser", receipt, title,
                                       "completed", ["11@chatroom"])['status'], 'unavailable')
        self.assertFalse(self.exists(self.db, "10@chatroom", "owner", "customer", "adviser", True,
                                     title)['groupNameUnique'])
        self.db.execute("DELETE FROM chatroom_member WHERE room_id=11")
        self.db.execute("UPDATE contact SET nick_name='Customer' WHERE id=4")
        # A same-named contact outside the candidate group is not by itself a
        # competing group, but one using that name must make recovery stop.
        self.assertEqual(self.identity(self.db, "owner", "customer", "adviser", receipt, title,
                                       "completed", [])['status'], 'candidate')
        self.db.executemany("INSERT INTO chatroom_member VALUES (?,?)", [(11, 1), (11, 3), (11, 4)])
        self.assertEqual(self.identity(self.db, "owner", "customer", "adviser", receipt, title,
                                       "completed", [])['status'], 'unavailable')
        self.assertFalse(self.exists(self.db, "10@chatroom", "owner", "customer", "adviser", True,
                                     title)['groupNameUnique'])

    def test_unnamed_group_recovery_rejects_extra_members_and_explicit_title_collision(self):
        receipt = "abcdef" + "0" * 26
        title = "Adviser、Customer"
        self.add_group(10, [1, 2, 3, 4])
        self.db.execute("UPDATE contact SET nick_name='' WHERE id=10")
        self.assertEqual(self.identity(self.db, "owner", "customer", "adviser", receipt, title,
                                       "completed", [])['status'], 'unavailable')
        self.db.execute("DELETE FROM chatroom_member WHERE room_id=10 AND member_id=4")
        self.add_group(11, [1, 2, 4])
        self.db.execute("UPDATE contact SET nick_name=? WHERE id=11", (title,))
        self.assertEqual(self.identity(self.db, "owner", "customer", "adviser", receipt, title,
                                       "completed", [])['status'], 'unavailable')

    def test_old_group_with_same_name_does_not_hide_the_new_candidate(self):
        self.add_group(10, [1, 2, 3])
        self.add_group(11, [1, 2, 3])
        self.db.execute("UPDATE contact SET nick_name='Project' WHERE id IN (10,11)")
        result = self.identity(self.db, "owner", "customer", "adviser", "abcdef" + "0" * 26,
                               "Project", "completed", ["10@chatroom"])
        self.assertEqual(result, {"status": "candidate", "groupId": "11@chatroom"})

    def test_group_renamed_before_receipt_is_recorded_can_still_be_identified(self):
        self.add_group(10, [1, 2, 3])
        self.db.execute("UPDATE contact SET nick_name='Requested name' WHERE id=10")
        receipt = "abcdef" + "0" * 26
        result = self.identity(self.db, "owner", "customer", "adviser", receipt,
                               "Original name", "completed", [], "Requested name")
        self.assertEqual(result, {"status": "candidate", "groupId": "10@chatroom"})
        self.assertEqual(self.identity(self.db, "owner", "customer", "adviser", receipt,
                                       "Original name", "completed", ["10@chatroom"],
                                       "Requested name")["status"], "preexisting")
        self.add_group(11, [1, 2, 3])
        self.db.execute("UPDATE contact SET nick_name='Original name' WHERE id=11")
        self.assertEqual(self.identity(self.db, "owner", "customer", "adviser", receipt,
                                       "Original name", "completed", [],
                                       "Requested name")["status"], "ambiguous")

    def test_saved_group_id_is_checked_directly_not_by_members_or_name(self):
        self.add_group(10, [1, 2, 3])
        self.add_group(11, [1, 2, 3])
        self.assertEqual(self.exists(self.db, "10@chatroom")["status"], "present")
        self.assertEqual(self.exists(self.db, "12@chatroom")["status"], "not-found")
        self.assertEqual(self.exists(self.db, "invalid")["status"], "unavailable")
        self.db.execute("UPDATE contact SET delete_flag=1 WHERE id=10")
        self.assertEqual(self.exists(self.db, "10@chatroom")["status"], "not-found")

    def test_saved_id_checks_the_recorded_customer_and_adviser(self):
        self.add_group(10, [1, 2, 3])
        self.add_group(11, [1, 2, 4])
        self.assertEqual(self.exists(self.db, "10@chatroom", "owner", "customer", "adviser"),
                         {"status": "present", "membersVerified": True,
                          "members": {"owner": True, "customer": True, "adviser": True}})
        self.assertEqual(self.exists(self.db, "11@chatroom", "owner", "customer", "adviser"),
                         {"status": "present", "membersVerified": False,
                          "members": {"owner": True, "customer": True, "adviser": False}})
        self.assertEqual(self.exists(self.db, "10@chatroom", "owner", "missing", "adviser")["status"], "unavailable")
        self.db.execute("DELETE FROM chat_room WHERE username='10@chatroom'")
        self.assertEqual(self.exists(self.db, "10@chatroom", "owner", "customer", "adviser")["status"], "unavailable")

    def test_customer_who_left_is_distinguished_from_missing_adviser(self):
        self.add_group(10, [1, 3])
        result = self.exists(self.db, "10@chatroom", "owner", "customer", "adviser")
        self.assertEqual(result["members"], {"owner": True, "customer": False, "adviser": True})
        self.assertFalse(result["membersVerified"])

    def test_invitation_requires_unique_group_and_customer_names(self):
        self.add_group(10, [1, 3])
        result = self.exists(self.db, "10@chatroom", "owner", "customer", "adviser", True)
        self.assertTrue(result["inviteSafe"])
        self.assertEqual(result["customerName"], "Customer")
        self.add_group(11, [1, 3])
        self.assertFalse(self.exists(self.db, "10@chatroom", "owner", "customer", "adviser", True)["inviteSafe"])
        self.db.execute("UPDATE contact SET nick_name='Other group' WHERE id=11")
        self.db.execute("UPDATE contact SET alias='customer_alias' WHERE id=4")
        self.assertFalse(self.exists(self.db, "10@chatroom", "owner", "customer", "adviser", True)["inviteSafe"])


if __name__ == "__main__":
    unittest.main()

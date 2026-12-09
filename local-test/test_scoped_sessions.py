import ast
import re
import sqlite3
import unittest
from pathlib import Path


def load_scoped_reader():
    source = (Path(__file__).resolve().parents[1] / "style_history.py").read_text(encoding="utf-8")
    module = ast.parse(source)
    function = next(node for node in module.body if isinstance(node, ast.FunctionDef)
                    and node.name == "scoped_background_sessions")
    namespace = {"re": re, "SYSTEM_CONTACTS": {"filehelper"},
                 "format_msg_type": lambda value: value, "decompress_content": lambda value, _: value.decode()}
    exec(compile(ast.Module(body=[function], type_ignores=[]), "style_history.py", "exec"), namespace)
    return namespace[function.name]


class ScopedSessionsTests(unittest.TestCase):
    def setUp(self):
        self.contacts = sqlite3.connect(":memory:")
        self.sessions = sqlite3.connect(":memory:")
        self.contacts.execute("CREATE TABLE contact (username TEXT, alias TEXT, nick_name TEXT, remark TEXT)")
        self.sessions.execute("CREATE TABLE SessionTable (username TEXT, summary TEXT, last_timestamp INTEGER, last_msg_type TEXT)")
        self.contacts.executemany("INSERT INTO contact VALUES (?, ?, ?, ?)", [
            ("wxid_configured", "configured_alias", "Configured", ""),
            ("wxid_other", "other_alias", "Other", ""),
            ("wxid_duplicate_1", "duplicate", "One", ""),
            ("wxid_duplicate_2", "duplicate", "Two", ""),
        ])
        self.sessions.executemany("INSERT INTO SessionTable VALUES (?, ?, ?, ?)", [
            ("wxid_configured", "configured message", 20, "文本"),
            ("wxid_other", "private unread message", 30, "文本"),
            ("wxid_duplicate_1", "ambiguous message", 40, "文本"),
            ("wxid_duplicate_2", "ambiguous message", 41, "文本"),
        ])
        self.reader = load_scoped_reader()

    def tearDown(self):
        self.contacts.close()
        self.sessions.close()

    def test_only_selected_contact_summaries_are_queried(self):
        statements = []
        self.sessions.set_trace_callback(statements.append)
        result = self.reader(self.contacts, self.sessions, [{"id": "uia:owner:configured_alias"}])
        self.assertEqual([row["username"] for row in result], ["wxid_configured"])
        self.assertNotIn("private unread message", str(result))
        queries = [query for query in statements if "summary" in query.lower()]
        self.assertEqual(len(queries), 1)
        self.assertIn("WHERE username IN", queries[0])
        self.assertNotIn("wxid_other", queries[0])

    def test_ambiguous_alias_does_not_select_either_contact(self):
        result = self.reader(self.contacts, self.sessions, [{"id": "uia:owner:duplicate"}])
        self.assertEqual(result, [])

    def test_setup_selects_only_a_uniquely_named_contact(self):
        result = self.reader(self.contacts, self.sessions, [], "Configured")
        self.assertEqual([row["username"] for row in result], ["wxid_configured"])
        self.contacts.execute("UPDATE contact SET nick_name='Configured' WHERE username='wxid_other'")
        self.assertEqual(self.reader(self.contacts, self.sessions, [], "Configured"), [])


if __name__ == "__main__":
    unittest.main()

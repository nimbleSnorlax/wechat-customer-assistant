import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import server


class KnowledgePickerTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.account = {"directory": self.root / "workspace", "key": "test-account"}
        self.enterContext(patch.object(server, "ACTIVE_ACCOUNT", self.account))
        self.enterContext(patch.object(server, "KNOWLEDGE_PICKS", {}))
        server.init_database()

    def add_file(self, name, content):
        path = self.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(content)
        return path

    def pick(self, paths, *, folder=False, kind="document"):
        with patch.object(server, "choose_knowledge_paths", return_value=(folder, paths)):
            return server.pick_knowledge_files(kind)

    def test_folder_selection_filters_files_and_imports_nested_documents_on_confirmation(self):
        self.add_file("handbook/overview.txt", b"Overview")
        self.add_file("handbook/guides/topics.MD", b"# Topics")
        self.add_file("handbook/photo.png", b"not a document")
        self.add_file("handbook/empty.txt", b"")
        oversized = self.add_file("handbook/oversized.txt", b"")
        with oversized.open("wb") as stream:
            stream.truncate(server.MAX_FILE + 1)

        picked = self.pick([self.root / "handbook"], folder=True)
        self.assertEqual(picked["folder"], "handbook")
        self.assertEqual(picked["files"], ["overview.txt", "topics.MD"])
        self.assertEqual(picked["skipped"], 3)
        self.assertEqual(server.documents(), [])

        first = server.import_picked_knowledge_file({"ticket": picked["ticket"], "index": 1})
        replay = server.import_picked_knowledge_file({"ticket": picked["ticket"], "index": 1})
        self.assertEqual(first["id"], replay["id"])
        self.assertEqual([row["name"] for row in server.documents()], ["topics.MD"])

    def test_selection_rejects_another_account_and_changed_files(self):
        path = self.add_file("guide.txt", b"Original guide")
        picked = self.pick([path])
        self.assertNotIn(str(path), str(picked))
        selection = {"ticket": picked["ticket"], "index": 0}

        with patch.object(server, "ACTIVE_ACCOUNT", {"key": "another-account"}):
            with self.assertRaisesRegex(server.AppError, "文件选择已失效"):
                server.import_picked_knowledge_file(selection)

        path.write_bytes(b"A revised guide with a different size")
        with self.assertRaisesRegex(server.AppError, "所选文件已修改"):
            server.import_picked_knowledge_file(selection)
        self.assertEqual(server.documents(), [])

    def test_cancel_leaves_existing_selection_available(self):
        first = self.add_file("first.txt", b"First document")
        second = self.add_file("second.md", b"# Second document")
        picked = self.pick([first, second])
        self.assertEqual(picked["files"], ["first.txt", "second.md"])
        self.assertEqual(self.pick([]), {"cancelled": True})
        for index in (0, 1):
            server.import_picked_knowledge_file({"ticket": picked["ticket"], "index": index})
        self.assertEqual({row["name"] for row in server.documents()}, {"first.txt", "second.md"})


if __name__ == "__main__":
    unittest.main()

import sys
import sqlite3
import tempfile
from contextlib import closing
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import server


class ServiceReplyTests(unittest.TestCase):
    def test_uncertain_invitation_is_resolved_only_after_recorded_members_are_confirmed(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / 'state.sqlite3'
            def db():
                connection = sqlite3.connect(path)
                connection.row_factory = sqlite3.Row
                return connection
            with closing(db()) as connection, connection:
                connection.executescript("""
                    CREATE TABLE group_attempts (receipt_id TEXT, state TEXT, identity_status TEXT,
                        group_candidate TEXT, customer_id TEXT, adviser_id TEXT, id INTEGER);
                    CREATE TABLE group_invitations (group_id TEXT, customer_id TEXT, state TEXT, updated_at TEXT);
                    INSERT INTO group_attempts VALUES ('receipt','completed','candidate','10@chatroom','customer','adviser',1);
                    INSERT INTO group_invitations VALUES ('10@chatroom','customer','uncertain','');
                """)
            with patch.object(server, 'database', side_effect=db), \
                 patch.object(server, 'existing_group_job', return_value={'id': 'receipt', 'state': 'completed'}), \
                 patch.object(server, 'history_profile', return_value='owner'), \
                 patch.object(server, 'app_diagnostic'), \
                 patch.object(server, 'read_group_identity', return_value={'status': 'present', 'membersVerified': False}):
                self.assertFalse(server.confirmed_reply_group('chat', ''))
                with closing(db()) as connection:
                    self.assertEqual(connection.execute('SELECT state FROM group_invitations').fetchone()[0], 'uncertain')
            with patch.object(server, 'database', side_effect=db), \
                 patch.object(server, 'existing_group_job', return_value={'id': 'receipt', 'state': 'completed'}), \
                 patch.object(server, 'history_profile', return_value='owner'), \
                 patch.object(server, 'app_diagnostic'), \
                 patch.object(server, 'read_group_identity', return_value={'status': 'present', 'membersVerified': True}):
                self.assertTrue(server.confirmed_reply_group('chat', ''))
                with closing(db()) as connection:
                    self.assertEqual(connection.execute('SELECT state FROM group_invitations').fetchone()[0], 'completed')

    def test_unsubstantiated_refusal_is_not_accepted(self):
        answer = "ADU我这边查不到办理方式，这个帮不上你。"
        self.assertIsNone(server.usable_model_reply(answer, [], False))
        self.assertEqual(server.usable_model_reply(answer, [{"text": "明确不提供此项服务"}], False), answer)
        self.assertEqual(server.usable_model_reply(answer, [], False, custom_rules=True), answer)
        self.assertEqual(server.usable_model_reply("ADU 一般可以办理，具体要看当地规定。", [], False),
                         "ADU 一般可以办理，具体要看当地规定。")
        self.assertIsNone(server.usable_model_reply("我们没有这项业务。", [], False))
        self.assertEqual(server.usable_model_reply("我们没有这项业务。", [{"text": "不提供此服务"}], False),
                         "我们没有这项业务。")
        self.assertIsNone(server.usable_model_reply("我不太了解 ADU。", [], False))
        self.assertEqual(server.usable_model_reply("具体价格我还不清楚，要看项目情况。", [], False),
                         "具体价格我还不清楚，要看项目情况。")

    def test_general_answer_and_a_relevant_question_are_allowed_without_documents(self):
        answer = "ADU 一般是住宅用地上的附属住房，具体要求要看当地规定。你是在哪个城市？"
        self.assertEqual(server.usable_model_reply(answer, [], False), answer)
        config = {"instruction": "", "mimicTone": False, "tone": "自然"}
        with patch.object(server, "request_model", return_value=answer) as model, \
             patch.object(server, "app_diagnostic"):
            result, refs, image = server.model_reply(config, "ADU 是什么？", [], preview=False)
        self.assertEqual(result, answer)
        self.assertEqual(refs, [])
        self.assertIsNone(image)
        prompt = model.call_args.args[1][0]["content"]
        self.assertIn("通用知识", prompt)
        self.assertIn("不把模型知识当作实时查询结果", prompt)

    def test_failed_rewrites_acknowledge_request_without_inventing_service_details(self):
        config = {"instruction": "", "mimicTone": False, "tone": "自然"}
        with patch.object(server, "request_model", return_value="这个帮不上你。"), \
             patch.object(server, "app_diagnostic"):
            answer, refs, image = server.model_reply(config, "我要办理ADU", [], preview=False)
        self.assertEqual(answer, "好的，收到。")
        self.assertEqual(refs, [])
        self.assertIsNone(image)

    def test_confirmed_group_allows_and_requests_natural_adviser_handoff(self):
        answer = "ADU 需要结合当地规定，具体情况可以在之前的群里咨询对应顾问。"
        config = {"instruction": "", "mimicTone": False, "tone": "自然"}
        with patch.object(server, "request_model", return_value=answer) as model, \
             patch.object(server, "app_diagnostic"):
            result, _, _ = server.model_reply(config, "我想办理 ADU", [], preview=False, group_confirmed=True)
        self.assertEqual(result, answer)
        prompt = model.call_args.args[1][0]["content"]
        self.assertIn("群里向对应顾问咨询", prompt)
        self.assertIn("普通问候和闲聊不必提群", prompt)
        self.assertIsNone(server.usable_model_reply("请咨询顾问。", [], False))
        self.assertEqual(server.usable_model_reply("请在群里咨询顾问。", [], False, group_confirmed=True),
                         "请在群里咨询顾问。")

    def test_unsuccessful_invitation_is_not_presented_as_completed(self):
        config = {"instruction": "", "mimicTone": False, "tone": "自然"}
        answer = "这次暂时没能拉群成功，我们先在这里沟通。"
        with patch.object(server, "request_model", return_value=answer) as model, \
             patch.object(server, "app_diagnostic"):
            result, _, _ = server.model_reply(config, "请拉我进群", [], preview=False, group_invite_failed=True)
        self.assertEqual(result, answer)
        self.assertIn("本次邀请没有确认完成", model.call_args.args[1][0]["content"])
        self.assertIn("还没确认你进群", server.qualify_failed_group_invitation("可以先说说项目情况。"))
        self.assertNotIn("建好了", server.qualify_failed_group_invitation("群已经建好了，请在群里咨询。"))
        self.assertEqual(server.qualify_failed_group_invitation(answer), answer)


if __name__ == "__main__":
    unittest.main()

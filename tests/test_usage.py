"""Offline rollout fixtures only. Never read the signed-in user's Codex home."""
import contextlib
import importlib.util
import json
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


ROOT = Path(__file__).resolve().parent


def event(kind, **fields):
    return dict(type="event_msg", timestamp="2026-01-02T03:04:05.000Z",
                payload=dict(type=kind, **fields))


def usage(total=120, delta=17, rates=None):
    return event("token_count", rate_limits=rates, info={
        "total_token_usage": dict(total_tokens=total, input_tokens=total-20,
                                  cached_input_tokens=70, output_tokens=20, reasoning_output_tokens=9),
        "last_token_usage": dict(total_tokens=delta)})


class Inventory(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="usage offline ", dir=ROOT)
        self.addCleanup(tmp.cleanup)
        self.home = Path(tmp.name) / ".codex"
        hooks = self.home / "hooks"
        hooks.mkdir(parents=True)
        self.helper = hooks / "ralph-helper.py"
        shutil.copyfile(ROOT.parent / "hooks" / self.helper.name, self.helper)
        spec = importlib.util.spec_from_file_location("isolated_inventory", self.helper)
        self.m = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(self.m)
        self.trace = self.home / "fixture.jsonl"
        self.start = event("task_started", turn_id="synthetic-turn")
        self.done = event("task_complete", turn_id="synthetic-turn", last_agent_message="synthetic body")
        self.progress = event("item_completed", turn_id="synthetic-turn",
                              item={"type": "CommandExecution", "status": "completed", "exit_code": 0})
        self.cache = {}

    def write(self, *events, append=False):
        with self.trace.open("ab" if append else "wb") as f:
            for item in events:
                f.write(json.dumps(item, ensure_ascii=False).encode() + b"\n")

    def read(self, phrase=""):
        return self.m.inspect_rollout_tail(self.trace, phrase, self.cache)

    def test_cumulative_not_added_and_missing_is_unknown(self):
        self.write(self.start, usage(111), usage(), usage(), event("token_count", info=None), self.done)
        r = self.read()
        self.assertEqual([r[k] for k in ("totalTokens", "inputTokens", "cachedInputTokens", "outputTokens",
                                        "reasoningOutputTokens", "lastTokens")], [120, 100, 70, 20, 9, 17])
        self.assertEqual(r, self.read())
        self.write(self.start, event("token_count", info=dict(last_token_usage=dict(total_tokens=12))))
        r = self.read()
        self.assertIsNone(r["totalTokens"])
        self.assertEqual(r["lastTokens"], 12)
        self.assertIsNone(self.m.inspect_rollout_tail(None)["inputTokens"])

    def test_confirmed_quota_only_and_reset_units(self):
        rates = dict(primary={"used_percent": 100, "resets_at": 1810000000},
                     secondary={"used_percent": 100, "resets_at": 1810000123456})
        self.write(self.start, usage(rates=rates), self.done)
        self.assertFalse(self.read()["quotaLimited"])
        self.write(self.start, event("error", code="rate_limit_exceeded", message="HTTP 429"))
        self.assertEqual(self.read()["status"], "error")
        self.write(self.start, usage(rates=rates), event("error", codex_error_info="usage_limit_exceeded"), self.done)
        limited = self.read()
        self.assertEqual((limited["status"], limited["quotaLimited"], limited["quotaResetAt"]),
                         ("limited", True, 1810000123456))
        self.assertEqual(limited, self.read())
        self.write(self.start, event("error", error={"code": "usage_limit_reached", "resets_at": 1810000000}))
        self.assertEqual(self.read()["quotaResetAt"], 1810000000000)
        err = json.dumps({"error": {"type": "usage_limit_reached", "resets_in_seconds": 90}})
        self.write(self.start, event("error", message=err))
        self.assertEqual(self.read()["quotaResetAt"], self.m.epoch_ms(self.start["timestamp"]) + 90000)
        self.write(self.start, event("error", codex_error_info="usage_limit_exceeded"))
        self.assertEqual(self.read()["quotaResetAt"], 0)
        self.write(event("turn_aborted", turn_id="synthetic-turn", reason="interrupted"), self.done, append=True)
        self.assertEqual(self.read()["status"], "aborted")
        self.assertFalse(self.read()["quotaLimited"])
        self.write(event("task_started", turn_id="next"), append=True)
        self.assertEqual(self.read()["status"], "running")
        self.assertEqual(self.read()["quotaResetAt"], 0)

    def test_only_real_work_marks_progress(self):
        self.write(self.start, usage(), event("function_call"), event("item_completed", item={"type": "Reasoning"}),
                   event("item_completed", item={"type": "CommandExecution", "exit_code": 1}),
                   event("exec_approval_request"))
        self.assertFalse(self.read()["hasProgress"])
        self.assertTrue(self.read()["approvalRequired"])
        self.write(self.progress, self.done, append=True)
        r = self.read()
        self.assertTrue(r["hasProgress"])
        self.assertGreater(r["lastProgressAt"], 0)
        self.assertFalse(r["approvalRequired"])
        self.assertEqual(r, self.read())
        self.write(event("task_started", turn_id="next"), self.progress, self.done, append=True)
        self.assertEqual(self.read()["status"], "running")
        self.assertFalse(self.read()["hasProgress"])
        self.assertEqual(self.read()["lastTurnId"], "next")

    def test_large_append_truncation_and_no_private_cache(self):
        self.write(self.start, usage(), self.progress, event("note", text="a"*3_000_000),
                   event("task_complete", turn_id="synthetic-turn", last_agent_message="中"*1700+"END"+"文"*1700))
        r = self.read("END")
        self.assertTrue(r["stopPhraseHit"])
        self.assertTrue(r["hasProgress"])
        self.assertEqual(len(r["messageDigest"]), 64)
        self.assertEqual(r["totalTokens"], 120)
        with patch.object(self.m, "recent_records", side_effect=AssertionError("history rescanned")):
            self.assertEqual(self.read("END"), r)
            self.assertFalse(self.read("different")["stopPhraseHit"])
            self.write(event("task_started", turn_id="next"), usage(220), append=True)
            self.assertEqual(self.read()["totalTokens"], 220)
            self.assertEqual(self.read()["status"], "running")
            self.assertFalse(self.read()["hasProgress"])
        self.m.save_index(self.cache)
        contents = self.m.CACHE_FILE.read_text(encoding="utf8")
        for marker in ("fixture.jsonl", "synthetic-turn", "END", "next", "lastAssistantMessage"):
            self.assertNotIn(marker, contents)
        self.write(self.start, self.done)
        self.assertEqual(self.read()["status"], "idle")
        self.assertIsNone(self.read()["totalTokens"])
        with self.trace.open("ab") as stream:
            stream.write(b'{"payload":{"type":"task_')
        self.assertEqual(self.read()["status"], "unknown")
        with self.trace.open("ab") as stream:
            stream.write(b'started","turn_id":"new"}}\n')
        self.assertEqual(self.read()["lastTurnId"], "new")

    def test_list_tail_watch_and_pauses(self):
        with contextlib.closing(sqlite3.connect(self.home / "state_6.sqlite")) as db:
            db.execute("CREATE TABLE threads(id TEXT,title TEXT,rollout_path TEXT,updated_at INTEGER,tokens_used INTEGER)")
            db.executemany("INSERT INTO threads VALUES(?,?,?,?,?)", [
                ("A", "test", self.trace.name, 1, 7), ("other", "test", None, 2, 400)])
            db.commit()
        self.m.CONFIG_FILE.write_text(json.dumps({"threads": {"A": {"enabled": True}}}), encoding="utf8")
        self.m.STATE_FILE.write_text(json.dumps({"sessions": {"A": {"pauseReason": "stalled", "pauseAt": 123,
                                          "pauseUntil": 456, "stallCount": 3, "resumeKey": "key"}}}), encoding="utf8")
        self.write(self.start, usage(), self.done)
        def call(*args):
            return json.loads(subprocess.check_output([sys.executable, "-I", "-B", self.helper, *args],
                                                      cwd=self.home, timeout=6, encoding="utf8"))
        rows = call("list", "1")["threads"]
        self.assertEqual([r["totalTokens"] for r in rows], [400, 120])
        self.assertEqual(call("tail", "A")["pauseReason"], "stalled")
        watched = call("watch")["threads"]
        self.assertEqual([r["id"] for r in watched], ["A"])
        self.assertEqual(watched[0]["stallCount"], 3)
        self.assertNotIn("rolloutPath", watched[0])


if __name__ == "__main__":
    unittest.main(verbosity=2)

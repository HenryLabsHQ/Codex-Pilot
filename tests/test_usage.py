"""Offline rollout fixtures only. Never read the signed-in user's Codex home."""
import contextlib
from datetime import datetime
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

    def test_sleep_resume_cache(self):
        def tool(kind, **args):
            return dict(type="response_item",timestamp=self.start["timestamp"],payload=dict(type=kind,call_id="s",**args))
        self.write(self.start, tool("function_call",name="clock__sleep",arguments=json.dumps(dict(duration_ms=60000))))
        r = self.read()
        self.assertGreater(r["lastActivityAt"],0)
        self.assertEqual(r["sleepUntil"],r["lastActivityAt"]+60000)
        self.assertEqual(self.read(),r)
        self.write(tool("function_call_output",output="ok"),append=True)
        self.assertEqual(self.read()["sleepUntil"],0)

    def test_native_connection_errors_are_terminal_and_separate_from_quota(self):
        for status in (408, 500, 502, 503, 504, 524, 400, 401, 403, 409, 429):
            with self.subTest(status=status):
                err = dict(message="unexpected status %d Service Unavailable" % status,
                           codex_error_info={"http_connection_failed": {"http_status_code": status}})
                self.write(self.start, event("task_complete", turn_id="synthetic-turn", error=err))
                r = self.read()
                self.assertEqual(r["errorStatus"], status)
                self.assertEqual(r["networkError"], status in (408, 500, 502, 503, 504, 524))
                self.assertFalse(r["quotaLimited"])
                self.assertEqual(r, self.read())
        self.write(self.start, event("task_complete", turn_id="synthetic-turn", error={
            "codexErrorInfo": {"responseStreamDisconnected": {"httpStatusCode": None}}}))
        self.assertTrue(self.read()["networkError"])
        self.write(event("turn_aborted", turn_id="synthetic-turn"), append=True)
        self.assertFalse(self.read()["networkError"])
        self.assertEqual(self.read()["status"], "aborted")
        self.write(self.start, event("error", message="connection refused"))
        self.assertFalse(self.read()["networkError"])
        self.write(self.start, event("task_complete", turn_id="synthetic-turn",
                                    last_agent_message="unexpected status 503"))
        self.assertFalse(self.read()["networkError"])
        self.write(self.start, event("task_complete", turn_id="synthetic-turn",
                                    error={"message":"HTTP 503", "codex_error_info":"usage_limit_exceeded"}))
        self.assertTrue(self.read()["quotaLimited"])
        self.assertFalse(self.read()["networkError"])
        self.write(self.start, event("request_user_input"), event("task_complete", turn_id="synthetic-turn",
                                     error={"message":"HTTP 503 service unavailable"}))
        self.assertTrue(self.read()["approvalRequired"])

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

    def test_provider_reset_text_and_empty_final_snapshot(self):
        def ms(hour, minute, second=0):
            return int(datetime(2026, 1, 2, hour, minute, second).timestamp()) * 1000
        stamp = datetime(2026, 1, 2, 2, 12, 15).astimezone().isoformat()
        clock = "You’ve hit your usage limit. Try again at 6:25 AM."
        full = usage(rates=dict(primary=dict(used_percent=100, resets_at=ms(9, 31, 23)//1000)))
        empty = usage(rates=dict(limit_id="premium", primary=None, secondary=None))
        def failure(message):
            return dict(event("task_complete", turn_id="synthetic-turn", error=dict(message=message)),
                        timestamp=stamp)
        self.write(self.start, full, empty, failure("You’ve hit your usage limit. Try again later."))
        self.assertEqual(self.read()["quotaResetAt"], ms(9, 31, 23))
        # The old index discarded the last useful limits record. Simulate an upgrade.
        index = next(iter(self.cache.values()))
        index.pop("revision")
        index["offsets"].pop("limits")
        self.assertEqual(self.read()["quotaResetAt"], ms(9, 31, 23))
        self.assertEqual(self.read()["quotaResetAt"], ms(9, 31, 23))
        self.write(self.start, full, empty, failure("You’ve hit your usage limit. Upgrade or try again at 9:31 AM."))
        self.assertEqual(self.read()["quotaResetAt"], ms(9, 31, 23))
        self.write(self.start, full, empty, failure(clock))
        self.assertEqual(self.read()["quotaResetAt"], ms(6, 26))
        self.write(self.start, full, usage(rates=dict(primary=dict(used_percent=99))), empty,
                   failure("You’ve hit your usage limit. Try again later."))
        self.assertEqual(self.read()["quotaResetAt"], 0)
        self.write(self.start, empty, failure(clock))
        self.assertEqual(self.read()["quotaResetAt"], ms(6, 26))
        self.write(event("task_started", turn_id="other"), event("error", code="usage_limit_reached"), append=True)
        self.assertEqual(self.read()["quotaResetAt"], 0)

    def test_retry_clock_dates_and_negative_cases(self):
        check = self.m.quota_error
        stamp = datetime(2026, 1, 2, 3, 44, 0).astimezone().isoformat()
        def at(day, h, m):
            return int(datetime(2026, 1, day, h, m).timestamp()) * 1000
        for msg, expected in [
            ("Try again at 12:01 PM.", at(2, 12, 2)),
            ("Try again at Jan 3rd, 2026 12:01 AM.", at(3, 0, 2)),
            ("Try again at Jan 3rd, 2026 11:59 PM.", at(4, 0, 0)),
            ("Try again at 6:25\u202fAM.", at(2, 6, 26)),
            ("Try again at 13:17 AM.", 0), ("Try again at 2:05 AM.", 0),
            ("Try again later.", 0), ("Try again at 8:15 AM UTC.", 0),
            ("请于 08:17 后重试。", at(2, 8, 18))]:
            self.assertEqual(check(dict(code="usage_limit_reached", message=msg), stamp)[1], expected, msg)
        self.assertEqual(check(dict(message="你已达到使用上限。请稍后再试"), stamp), ("usage_limit", 0))
        self.assertEqual(check(dict(code="rate_limit_exceeded", message="429 Try again at 7:12 AM."), stamp), ("", 0))
        self.assertEqual(check(dict(code="usage_limit_exceeded", message="Try again at 7:12 AM."), "")[1], 0)
        self.assertEqual(check(dict(code="usage_limit_exceeded", message="Try again at 7:12 AM.",
                                    resets_at=at(2, 9, 0)), stamp)[1], at(2, 9, 0))
        self.write(self.start, event("task_complete", turn_id="synthetic-turn",
                                    last_agent_message="You’ve hit your usage limit. Try again at 7:12 AM."))
        self.assertFalse(self.read()["quotaLimited"])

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

    def test_preflight_checks_queue_state_duplicates_and_groups_without_prompts(self):
        with contextlib.closing(sqlite3.connect(self.home / "state_6.sqlite")) as db:
            db.execute("CREATE TABLE threads(id TEXT,name TEXT,rollout_path TEXT,updated_at INTEGER)")
            db.executemany("INSERT INTO threads VALUES(?,?,?,?)", [
                ("A","Same title",self.trace.name,2),("B","Same title",self.trace.name,1),("C","Recent",None,3)])
            db.commit()
        self.m.CONFIG_FILE.write_text(json.dumps({"threads":{"A":{"enabled":True},"B":{"group":"Older"}}}))
        self.write(self.start,self.done)
        report = self.m.preflight()
        self.assertTrue(report["queue"] and report["inventory"] and report["state"])
        self.assertEqual((report["found"],report["selected"],report["duplicate"]),(1,1,1))
        self.assertNotIn("Same title",json.dumps(report))
        self.assertNotIn("synthetic body",json.dumps(report))
        self.assertEqual({r["id"] for r in self.m.list_threads(1)},{"A","B","C"})
        watch = self.m.list_threads(watch=True,track=True)
        self.assertEqual([r["id"] for r in watch],["A"])
        self.assertEqual(Path(watch[0]["watchFile"]),self.trace)
        self.m.STATE_FILE.write_text("corrupt",encoding="utf8")
        (self.home/"queue_1.sqlite").write_text("corrupt",encoding="utf8")
        report = self.m.preflight()
        self.assertFalse(report["queue"] or report["state"])

    def test_probe_only_connects_to_the_active_loopback_provider(self):
        path = self.home/"config.toml"
        def setup(address):
            path.write_text('model_provider="active"\n[model_providers.inactive]\nbase_url="http://127.0.0.1:99"\n'
                            '[model_providers.active]\nbase_url="'+address+'"\n',encoding="utf8")
        with patch("socket.create_connection") as tcp:
            for host in ("example.org","localhost.example.org","127.0.0.1@192.0.2.1","10.0.0.2"):
                setup("http://"+host+":4230/v1")
                self.assertEqual(self.m.transport_status(),"system")
            tcp.assert_not_called()
            setup("http://localhost:4230/v1?ignored=value")
            self.assertEqual(self.m.transport_status(),"listening")
            tcp.assert_called_once_with(("127.0.0.1",4230),timeout=.7)
            tcp.side_effect = OSError()
            self.assertEqual(self.m.transport_status(),"offline")
            setup("https://[::1]/v1")
            self.assertEqual(self.m.local_endpoint(),("::1",443))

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

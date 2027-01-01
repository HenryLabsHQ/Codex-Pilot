import concurrent.futures
import contextlib
from datetime import datetime
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import time
import unittest

ROOT = Path(__file__).resolve().parent
NODE = shutil.which("node")
PYTHON = str(Path(sys.executable).resolve())
FILE = "ralph-loop-config.json"


class Hooks(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="offline test ", dir=ROOT)
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.home = self.root / ".codex"
        self.hooks = self.home / "hooks"
        self.hooks.mkdir(parents=True)
        for name in ("ralph-queue-relay.mjs", "ralph-stop-hook.mjs", "ralph-daemon.mjs", "ralph-helper.py"):
            shutil.copyfile(ROOT.parent / "hooks" / name, self.hooks / name)
        self.cfg = dict(enabled=True, runId="first", defaultPrompt="abc", mode="hybrid", delaySeconds=0,
                        minTurnSeconds=0, maxInlineBlocks=3, threads={"A": dict(enabled=True, maxLoops=0)},
                        codexExe=PYTHON)
        self.save()
        with contextlib.closing(sqlite3.connect(self.home / "state_5.sqlite")) as con:
            con.execute("CREATE TABLE threads(id TEXT PRIMARY KEY,title TEXT,rollout_path TEXT,updated_at INTEGER,archived INTEGER)")
            for thread in ["A", "B"] + [str(i) for i in range(7)]:
                con.execute("INSERT INTO threads VALUES(?,?,?,?,?)", (thread, "test", thread+".jsonl", 1, 0))
                (self.home / (thread + ".jsonl")).write_text(json.dumps(dict(payload=dict(type="task_started", turn_id="t1"))))
            con.commit()
        self.env = {k:v for k,v in os.environ.items() if k.upper() in ("SYSTEMROOT", "WINDIR", "COMSPEC", "PATHEXT")}
        self.env.update(USERPROFILE=str(self.root), LOCALAPPDATA=str(self.root), HOME=str(self.root),
                        CODEX_HOME=str(self.home), PYTHONUTF8="1", PYTHONDONTWRITEBYTECODE="1",
                        PATH=os.pathsep.join((str(Path(PYTHON).parent), str(Path(NODE).parent))))
        # sys.executable receives the queue argument as a filename. It runs this
        # local stub only; no real CLI appears on the child processes' PATH.
        (self.root / "queue").write_text(
            "from pathlib import Path\nimport json,sys\n"
            "with open('calls.jsonl','a',encoding='utf8') as f: f.write(json.dumps(sys.argv[1:])+'\\n')\n"
            "sys.exit(1 if Path('fail').exists() else 0)\n", encoding="utf8")
        self.opts = dict(cwd=self.root, env=self.env, encoding="utf8",
                         creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))

    def save(self):
        file = self.home / FILE
        tmp = self.home / "config.new"
        tmp.write_text(json.dumps(self.cfg), encoding="utf-8-sig")
        tmp.replace(file)

    def hook(self, tid="A", turn="t1", msg="OK", active=False, sync=True):
        if sync and turn != "t1":
            self.trace([dict(type="task_started", turn_id=turn)], tid)

        payload = dict(session_id=tid, turn_id=turn, last_assistant_message=msg, stop_hook_active=active)
        proc = subprocess.run([NODE, self.hooks / "ralph-stop-hook.mjs"], input=json.dumps(payload),
                              capture_output=True, timeout=8, check=True, **self.opts)
        return json.loads(proc.stdout)

    def trace(self, events, tid="A"):
        file = self.home / (tid+".jsonl")
        file.write_text("".join(json.dumps(dict(payload=event)) + "\n" for event in events), encoding="utf8")

    def state(self, tid="A"):
        file = self.hooks / "ralph-state.json"
        if not file.exists():
            return {}
        return json.loads(file.read_text(encoding="utf8"))["sessions"].get(tid, {})

    def calls(self):
        p = self.root / "calls.jsonl"
        return [json.loads(line) for line in p.read_text(encoding="utf8").splitlines()] if p.exists() else []

    def wait(self, condition, seconds=7):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            if condition():
                return
            time.sleep(.08)
        self.fail("Timed out waiting for offline fixture")

    def test_parallel_hooks_and_inline_limit(self):
        self.cfg["threads"].update({str(i):dict(enabled=True) for i in range(7)})
        self.cfg["threads"]["A"]["maxLoops"] = 2
        self.save()
        with concurrent.futures.ThreadPoolExecutor(11) as pool:
            results = list(pool.map(self.hook, ["A"]*4 + [str(i) for i in range(7)]))
        self.assertEqual(sum(r.get("decision") == "block" for r in results), 8)
        self.assertTrue(all(self.state(str(i))["count"] == 1 for i in range(7)))
        self.assertEqual(self.hook(msg="second", active=True)["decision"], "block")
        self.assertEqual(self.hook(turn="t2"), {})
        self.assertEqual(self.state()["count"], 2)
        self.assertEqual(self.calls(), [])

    def test_relay_success_failure_cancel(self):
        self.cfg["mode"] = "queue_relay"
        self.save()
        self.assertEqual(self.hook(), {})
        self.assertEqual(self.hook(), {})
        self.assertEqual(self.state()["count"], 0)
        self.trace([dict(type="task_complete", turn_id="t1", last_agent_message="OK")])
        self.cfg["defaultPrompt"] = "new value"
        self.save()
        self.wait(lambda: self.state().get("count") == 1)
        self.assertEqual(self.calls(), [["--thread","A","--message","new value","--resume"]])
        (self.root / "fail").touch()
        self.assertEqual(self.hook(turn="t2"), {})
        self.trace([dict(type="task_complete", turn_id="t2", last_agent_message="OK")])
        self.wait(lambda: not self.state().get("pending"))
        self.assertEqual(self.state()["count"], 1)
        self.assertEqual(self.state()["lastAction"], "queue_failed")
        self.assertEqual(self.hook(turn="t3", msg="new run"), {})
        self.cfg["runId"] = "other"
        self.save()
        self.wait(lambda: not self.state().get("pending"))
        self.assertEqual(self.hook(turn="t4", msg="other run"), {})
        (self.home / FILE).write_text("broken", encoding="utf8")
        self.wait(lambda: not self.state().get("pending"))
        self.assertEqual(len(self.calls()), 2)
        time.sleep(.2)

    def test_wait_cancel_disable_and_max(self):
        self.cfg.update(delaySeconds=1)
        self.save()
        with concurrent.futures.ThreadPoolExecutor() as pool:
            running = pool.submit(self.hook)
            self.wait(lambda: self.state().get("pending"))
            self.cfg["enabled"] = False
            self.save()
            self.assertEqual(running.result(), {})
        self.assertEqual(self.state().get("count"), 0)
        self.cfg.update(enabled=True, delaySeconds=0)
        self.save()
        self.assertEqual(self.hook()["decision"], "block")
        self.cfg.update(delaySeconds=1)
        self.save()
        with concurrent.futures.ThreadPoolExecutor() as pool:
            running = pool.submit(self.hook, "A", "t2")
            self.wait(lambda: self.state().get("pending"))
            self.cfg["threads"]["A"]["maxLoops"] = 1
            self.save()
            self.assertEqual(running.result(), {})
        self.assertEqual(self.state()["count"], 1)
        self.assertEqual(self.calls(), [])

    def test_stop_phrase_and_corrupt_state(self):
        self.cfg["stopPhrase"] = "stop-now"
        self.save()
        self.assertEqual(self.hook(msg="end stop-now"), {})
        self.assertEqual(self.state().get("count"), 0)
        path = self.hooks / "ralph-state.json"
        path.write_text("broken", encoding="utf8")
        self.assertEqual(self.hook(turn="t2"), {})
        self.assertEqual(path.read_text(encoding="utf8"), "broken")
        self.assertEqual(self.calls(), [])

    def seed_db(self):
        with contextlib.closing(sqlite3.connect(self.home / "state_6.sqlite")) as con:
            con.execute("CREATE TABLE threads(id TEXT PRIMARY KEY,title TEXT,rollout_path TEXT,updated_at INTEGER,archived INTEGER)")
            for i in range(85):
                con.execute("INSERT INTO threads VALUES(?,?,?,?,?)", (str(i),"test",None,100+i,0))
            con.execute("INSERT INTO threads VALUES('A','A','trace.jsonl',1,0)")
            con.execute("INSERT INTO threads VALUES('X','hidden',NULL,0,1)")
            con.commit()
        self.write_trace("task_complete", "ok")

    def write_trace(self, kind, text):
        objs = [dict(type="task_started", turn_id="t1"), dict(type=kind,turn_id="t1",last_agent_message=text)]
        (self.home / "trace.jsonl").write_text(
            "".join(json.dumps(dict(payload=p)) + "\n" for p in objs),encoding="utf8")

    def helper(self, *args):
        return json.loads(subprocess.check_output([PYTHON, self.hooks/"ralph-helper.py",*args], timeout=5, **self.opts))

    def test_older_selections_and_abort(self):
        self.seed_db()
        self.cfg["stopPhrase"] = "finish"
        self.cfg["threads"]["X"] = dict(enabled=True)
        self.save()
        self.write_trace("task_complete","x"*400+"finish")
        rows = self.helper("list","40")["threads"]
        self.assertEqual(len(rows),41)
        self.assertEqual(rows[-1]["id"],"A")
        self.assertTrue(rows[-1]["stopPhraseHit"])
        self.assertEqual(self.helper("tail","1")["id"],"1")
        self.write_trace("turn_aborted","")
        self.assertEqual(self.helper("tail","A")["status"], "aborted")
        (self.home / "trace.jsonl").write_text(json.dumps(dict(payload=dict(type="task_started",turn_id="t2"))))
        os.utime(self.home / "trace.jsonl", (1,1))
        self.assertEqual(self.helper("tail","A")["status"], "running")
        with contextlib.closing(sqlite3.connect(self.home / "queue_1.sqlite")) as con:
            con.execute("CREATE TABLE queued_items(thread_id TEXT)")
            con.execute("INSERT INTO queued_items VALUES('A')")
            con.commit()
        self.assertTrue(self.helper("tail","A")["queued"])

    def test_terminal_and_uncertain_replies(self):
        for index, message in enumerate(("任务已全部完成。", "All tasks are complete!", "Tarea completada.",
                                         "作業が完了しました。", "Всё готово!", "تم إنجاز المهمة.")):
            self.assertEqual(self.hook(turn="done"+str(index), msg=message), {})
            self.assertEqual(self.state()["pauseReason"], "completed")
        for index, message in enumerate(("请确认下一步", "I need your approval.", "Veuillez confirmer cette opération.")):
            self.assertEqual(self.hook(turn="ask"+str(index), msg=message), {})
            self.assertEqual(self.state()["pauseReason"], "needs_input")
        for index, msg in enumerate(("第一步已完成，接下来处理第二步。", "The task is not complete.", "All done. Next step: verify.")):
            self.assertEqual(self.hook(turn="go"+str(index), msg=msg)["decision"], "block")
        self.cfg["autoComplete"] = False
        self.save()
        self.assertEqual(self.hook(turn="go4", msg="全部完成。")["decision"], "block")
        self.assertEqual(self.calls(), [])

    def test_stall_and_resume_are_per_thread(self):
        for i in (1,2):
            result = self.hook(turn="s"+str(i), msg="第%d轮，仍无进展，等待资源。" % i)
            self.assertEqual(result["decision"], "block")
        self.assertEqual(self.hook(turn="s3", msg="第3轮，暂无进展，等资源。"), {})
        self.assertEqual(self.state()["pauseReason"], "stalled")
        self.assertEqual(self.state()["stallCount"], 3)
        self.cfg["threads"]["B"] = dict(enabled=True)
        self.save()
        self.assertEqual(self.hook("B", msg="new thread")["decision"], "block")
        self.assertEqual(self.hook(turn="s3", msg="unchanged"), {})
        self.cfg["threads"]["A"]["resumeKey"] = "manual-1"
        self.save()
        self.assertEqual(self.hook(turn="s3", msg="unchanged")["decision"], "block")
        self.assertFalse(self.state()["pauseReason"])
        self.assertEqual(self.hook(turn="s3", msg="unchanged"), {})
        self.assertNotIn("暂无进展", (self.hooks/"ralph-state.json").read_text(encoding="utf8"))

    def test_similar_replies_and_progress(self):
        for i in (1,2,3):
            msg = "Attempt #%d. Waiting for the same operation to return a result." % i
            result = self.hook(turn="p"+str(i), msg=msg)
            self.assertEqual(bool(result), i != 3)
        self.assertEqual(self.state()["pauseReason"], "stalled")
        for i in range(4):
            turn = "work"+str(i)
            self.trace([dict(type="task_started",turn_id=turn),
                        dict(type="exec_command_end",turn_id=turn,exit_code=0,success=True)])
            self.assertEqual(self.hook(turn=turn,msg="matching status",sync=False)["decision"],"block")
            self.assertEqual(self.state()["stallCount"],0)

    def test_abort_stale_and_unreadable(self):
        self.trace([dict(type="turn_aborted",turn_id="t1")])
        self.assertEqual(self.hook(), {})
        self.assertEqual(self.state()["pauseReason"], "interrupted")
        self.assertEqual(self.hook(turn="old",sync=False), {})
        self.trace([dict(type="task_started",turn_id="now")])
        self.assertEqual(self.hook(), {})
        self.trace([dict(type="task_started",turn_id="t1"),dict(type="request_user_input",turn_id="t1")])
        self.assertEqual(self.hook(), {})
        self.assertEqual(self.state()["pauseReason"], "needs_input")
        self.trace([])
        self.assertEqual(self.hook(), {})
        self.assertEqual(self.calls(), [])

    def test_abort_while_waiting(self):
        self.cfg["delaySeconds"] = 1
        self.save()
        with concurrent.futures.ThreadPoolExecutor() as pool:
            running = pool.submit(self.hook)
            self.wait(lambda: self.state().get("pending"))
            self.trace([dict(type="turn_aborted",turn_id="t1")])
            self.assertEqual(running.result(), {})
        self.assertEqual(self.state()["pauseReason"], "interrupted")
        self.assertEqual(self.state().get("count"),0)

    def test_quota_wait_and_recover_once(self):
        reset_at = int(time.time()) + 4
        self.trace([dict(type="task_started",turn_id="t1"),
                    dict(type="error",turn_id="t1",codex_error_info="usage_limit_exceeded",resets_at=reset_at)])
        self.assertEqual(self.hook(), {})
        self.assertEqual(self.state()["pauseReason"],"quota")
        self.assertEqual(self.state()["pauseUntil"], reset_at * 1000)
        self.cfg["threads"]["A"]["resumeKey"] = "early"
        self.save()
        self.assertEqual(self.hook(), {})
        self.assertEqual(self.calls(), [])
        daemon = subprocess.Popen([NODE,self.hooks/"ralph-daemon.mjs"], **self.opts)
        try:
            self.wait(lambda: self.state().get("count") == 1, seconds=16)
            self.assertGreaterEqual(time.time(), reset_at)
            self.assertEqual(self.calls(), [["--thread","A","--message","abc","--resume"]])
            self.assertFalse(self.state().get("pauseReason"))
            self.assertEqual(self.hook(), {})
            self.assertFalse(self.state().get("pauseReason"))
            self.assertEqual(len(self.calls()),1)
        finally:
            self.cfg.update(enabled=False)
            self.save()
            daemon.wait(timeout=6)

    def test_existing_unknown_proxy_pauses_recover_once_per_thread(self):
        # Simulate sessions that were already paused before the helper upgrade.
        self.cfg["threads"].update({k:dict(enabled=True, maxLoops=0) for k in ("B", "0")})
        self.save()
        stamp = datetime(2023, 1, 5, 3, 40).astimezone().isoformat()
        sessions = {}
        for i, tid in enumerate(("A", "B", "0")):
            sessions[tid] = dict(pauseReason="quota", pauseTurn="t1", pauseUntil=0, resumeKey="", count=0)
            events = [dict(type="task_started", turn_id="t1"),
                      dict(type="token_count", rate_limits=dict(primary=dict(
                           used_percent=99 if i==1 else 100,
                           resets_at=int(datetime(2023, 1, 5, 9, 31, 23).timestamp())))),
                      dict(type="token_count", rate_limits=dict(primary=None, secondary=None)),
                      dict(type="task_complete", turn_id="t1", error={
                           "codex_error_info":"usage_limit_exceeded",
                           "message":"You’ve hit your usage limit. Try again at " +
                                     ("9:31 AM." if i==0 else "6:25 AM.")})]
            (self.home / (tid+".jsonl")).write_text("".join(
                json.dumps(dict(timestamp=stamp, type="event_msg", payload=e))+"\n" for e in events),encoding="utf8")
        (self.hooks/"ralph-state.json").write_text(json.dumps(dict(sessions=sessions)),encoding="utf8")
        daemon = subprocess.Popen([NODE,self.hooks/"ralph-daemon.mjs"], **self.opts)
        try:
            self.wait(lambda: all(self.state(t).get("count")==1 for t in sessions), seconds=24)
            for tid in sessions:
                self.assertFalse(self.state(tid).get("pauseReason"))
                self.assertEqual(self.hook(tid, sync=False), {})
            self.assertCountEqual(self.calls(), [["--thread", tid, "--message", "abc", "--resume"] for tid in sessions])
        finally:
            self.cfg["enabled"] = False
            self.save()
            daemon.wait(timeout=7)

    def test_unknown_quota_and_generic_error(self):
        self.trace([dict(type="task_started",turn_id="t1"),
                    dict(type="error",turn_id="t1",codex_error_info="usage_limit_exceeded")])
        self.assertEqual(self.hook(), {})
        self.assertEqual(self.state()["pauseReason"], "quota")
        self.assertEqual(self.state()["pauseUntil"],0)
        self.trace([dict(type="task_started",turn_id="t2"),dict(type="error",turn_id="t2",message="429")])
        self.assertEqual(self.hook(turn="t2",sync=False), {})
        self.assertEqual(self.state().get("count"), 0)
        self.assertEqual(self.calls(), [])

    def native_step(self, result=0, change="", expected=0, route="healthy"):
        # Exercise the production decision and re-read. Never open a real desktop.
        source = """
            import {pathToFileURL} from 'node:url';
            import fs from 'node:fs';
            const m = await import(pathToFileURL(process.argv[1]).href);
            const row=m.tail("A"), cfg=m.readConfig();
            if (process.argv[3]==="abort")
              fs.appendFileSync(".codex/A.jsonl",JSON.stringify({payload:{type:"turn_aborted",turn_id:row.lastTurnId}})+"\\n");
            if (process.argv[3]==="stop") m.atomicJSON(".codex/ralph-loop-config.json",{...cfg,enabled:false});
            if (process.argv[3]==="unknown") row.queueUnknown=true;
            m.observeNetworkResult("A",row,cfg.runId);
            let calls=0;
            m.recoverNetwork("A",row,cfg.runId, token=>{
              const pending=m.readState().sessions.A.nativePending;
              if (pending.token!==token || pending.turn!==row.lastTurnId) throw new Error("permit");
              calls++;
              return Number(process.argv[2]);
            }, () => process.argv[4]);
            console.log(calls);
        """
        r = subprocess.run([NODE, "--input-type=module", "--eval", source, self.hooks/"ralph-queue-relay.mjs",
                           str(result), change, route], capture_output=True, check=True, timeout=7, **self.opts)
        self.assertEqual(int(r.stdout), expected)
        self.assertEqual(self.calls(), [])

    def make_failure(self, turn="n1"):
        self.trace([dict(type="task_started",turn_id=turn),
                    dict(type="task_complete",turn_id=turn,error={"message":"unexpected status 503 Service Unavailable",
                    "codex_error_info":{"http_connection_failed":{"http_status_code":503}}})])

    def due_now(self):
        path = self.hooks/"ralph-state.json"
        s = json.loads(path.read_text(encoding="utf8"))
        s["sessions"]["A"]["pauseUntil"] = 1
        path.write_text(json.dumps(s), encoding="utf8")

    def test_native_only_click_once_then_wait_for_a_new_turn(self):
        self.make_failure()
        self.native_step()
        self.assertEqual(self.state()["pauseReason"],"network_wait")
        self.assertEqual(self.hook(turn="n1", sync=False), {})
        self.dispatch_now()
        self.assertFalse(self.calls())
        self.due_now()
        self.native_step(expected=1)
        self.assertEqual(self.state()["pauseReason"], "network_starting")
        self.native_step()
        self.due_now()
        self.native_step()
        self.assertEqual(self.state()["pauseReason"], "network_unconfirmed")
        self.native_step()
        self.trace([dict(type="task_started",turn_id="new")])
        self.native_step()
        self.assertFalse(self.state().get("pauseReason"))
        self.assertIn("NETWORK_RESUMED", (self.hooks/"ralph-loop.log").read_text())
        self.assertEqual(self.state()["count"],0)

    def test_native_ambiguous_delivery_across_restart(self):
        self.make_failure()
        self.native_step()
        self.due_now()
        self.native_step(result=-1,expected=1)
        self.assertEqual(self.state()["pauseReason"], "network_unconfirmed")
        self.cfg["runId"]="second"
        self.save()
        self.native_step()
        self.cfg["threads"]["A"].update(resumeKey="explicit",resumeErrorTurn="n1")
        self.save()
        self.native_step(expected=1)
        self.native_step()
        self.assertEqual(self.state()["pauseReason"], "network_starting")

    def test_native_permit_rechecks_owner_title_turn_and_queue(self):
        import uuid
        token = str(uuid.uuid4())
        self.make_failure()
        self.cfg["ownerPid"]=1234
        self.save()
        (self.hooks/"ralph-daemon.pid").write_text(json.dumps(dict(parentPid=1234,pid=5678,runId="first")))
        ticket=dict(token=token,turn="n1",stamp="",key="",pid=5678,run="first",expires=int(time.time()*1000)+30000)
        (self.hooks/"ralph-state.json").write_text(json.dumps(dict(sessions=dict(A=dict(nativePending=ticket)))))
        self.assertEqual(self.helper("native-target",token),{})  # ambiguous title
        with contextlib.closing(sqlite3.connect(self.home/"state_5.sqlite")) as db:
            db.execute("UPDATE threads SET title='Unique' WHERE id='A'")
            db.commit()
        self.assertEqual(self.helper("native-target",token)["name"],"Unique")
        self.assertEqual(self.helper("native-target",str(uuid.uuid4())),{})
        with contextlib.closing(sqlite3.connect(self.home/"queue_1.sqlite")) as db:
            db.execute("CREATE TABLE queued_items(thread_id TEXT)")
            db.execute("INSERT INTO queued_items VALUES('A')")
            db.commit()
            self.assertEqual(self.helper("native-target",token),{})
            db.execute("DELETE FROM queued_items")
            db.commit()
        self.make_failure("n2")
        self.assertEqual(self.helper("native-target",token),{})
        self.make_failure()
        self.cfg["enabled"]=False
        self.save()
        self.assertEqual(self.helper("native-target",token),{})

    def test_native_preflight_and_cancel(self):
        self.make_failure()
        self.native_step()
        self.due_now()
        self.native_step(change="unknown")
        self.native_step(result=13,expected=1)
        self.assertEqual(self.state()["pauseReason"],"network_button")
        self.assertFalse(self.state().get("networkAttempts"))
        self.due_now()
        self.native_step(change="abort")
        self.assertFalse(self.state().get("nativePending"))
        self.make_failure("n2")
        self.native_step()
        self.due_now()
        self.native_step(change="stop")

    def test_native_backoff_manual_restart_and_disabled_preference(self):
        self.make_failure()
        prefs = self.home/"pilot-settings.json"
        prefs.write_text('{"networkRecovery":false}')
        self.native_step()
        self.assertEqual(self.state(),{})
        prefs.write_text('{"networkRecovery":true}')
        for i,seconds in enumerate((5,30,120)):
            self.make_failure("n"+str(i))
            self.native_step()
            self.assertEqual(self.state()["pauseReason"],"network_wait")
            self.assertGreaterEqual(self.state()["pauseUntil"] - int(1000*time.time()),seconds*1000-1500)
            self.due_now()
            self.native_step(expected=1)
        self.make_failure("n3")
        self.native_step()
        self.assertEqual(self.state()["pauseReason"], "network_check")
        self.assertGreater(self.state()["pauseUntil"]-int(1000*time.time()), 295000)
        self.cfg["threads"]["A"].update(resumeKey="new-key",resumeErrorTurn="other-turn")
        self.save()
        self.native_step()
        self.cfg["threads"]["A"]["resumeErrorTurn"]="n3"
        self.save()
        self.native_step(expected=1)
        self.assertEqual(self.state()["networkAttempts"],1)

    def test_slow_checks_wait_offline_then_resume_without_a_message(self):
        self.make_failure()
        self.native_step()
        self.due_now()
        self.native_step(route="offline")
        self.assertEqual(self.state()["pauseReason"], "network_offline")
        self.assertFalse(self.state().get("networkAttempts"))
        self.due_now()
        self.native_step(route="listening",expected=1)
        for i in (2,3):
            self.make_failure("n"+str(i))
            self.native_step()
            self.due_now()
            self.native_step(expected=1)
        self.make_failure("n4")
        self.native_step()
        for route in ("offline", "failed", "unknown", "system", "listening"):
            self.due_now()
            self.native_step(route=route)
            self.assertEqual(self.state()["networkAttempts"],3)
            self.assertEqual(self.state()["pauseReason"],"network_check")
        self.due_now()
        self.native_step(route="healthy",expected=1)
        self.assertEqual(self.state()["networkAttempts"],4)
        self.native_step()
        self.assertFalse(self.calls())

    def test_recovery_only_ignores_normal_turns_manual_stops_and_unverified_limits(self):
        self.cfg.update(recoveryOnly=True)
        self.save()
        self.assertEqual(self.hook(msg="I still have more work"), {})
        self.trace([dict(type="task_complete",turn_id="t1",last_agent_message="More to do")])
        self.dispatch_now()
        self.assertFalse(self.calls())
        self.trace([dict(type="task_started",turn_id="t2"),dict(type="turn_aborted",turn_id="t2")])
        self.dispatch_now()
        self.native_step()
        self.assertEqual(self.state()["pauseReason"],"interrupted")
        self.trace([dict(type="task_started",turn_id="t3"),
                    dict(type="task_complete",turn_id="t3",error={"codex_error_info":"usage_limit_exceeded"})])
        self.dispatch_now()
        self.native_step()
        self.assertEqual(self.state()["pauseReason"],"quota")
        self.assertFalse(self.helper("tail","A")["nativeQuota"])
        self.make_failure("n4")
        self.native_step()
        self.due_now()
        self.native_step(expected=1)

    def test_recovery_only_verified_quota_requires_native_continue(self):
        self.cfg.update(recoveryOnly=True)
        self.save()
        db, now = self.proxy_fixture()
        self.dispatch_now()
        self.assertEqual(self.state()["pauseReason"],"quota")
        self.assertFalse(self.helper("tail","A")["nativeQuota"])
        with contextlib.closing(sqlite3.connect(db)) as con:
            for i in (1,2):
                con.execute("INSERT INTO request_logs VALUES(?,?,'key','instance','model','text',200,'',1)",
                            (str(i),now-22000+i))
            con.commit()
        self.assertTrue(self.helper("tail","A")["nativeQuota"])
        self.dispatch_now()
        self.native_step()
        self.assertEqual(self.state()["pauseReason"],"network_wait")
        self.due_now()
        self.native_step(expected=1)
        self.native_step()
        self.assertFalse(self.calls())

        self.cfg.update(recoveryOnly=False)
        self.save()
        self.dispatch_now()
        self.assertFalse(self.calls(), "A mode change replayed an uncertain native quota retry")

    def test_recovery_only_honors_disabled_native_actions_on_reset(self):
        self.cfg.update(recoveryOnly=True)
        self.save()
        self.trace([dict(type="task_started",turn_id="t1"),
                    dict(type="task_complete",turn_id="t1",
                         error={"code":"usage_limit_exceeded","resets_at":int(time.time())-60})])
        prefs=self.home/"pilot-settings.json"
        prefs.write_text('{"networkRecovery":false}')
        self.assertFalse(self.helper("tail","A")["nativeQuota"])
        self.dispatch_now()
        self.native_step()
        self.assertFalse(self.calls())
        prefs.write_text('{"networkRecovery":true}')
        self.assertTrue(self.helper("tail","A")["nativeQuota"])
        self.native_step()
        self.due_now()
        self.native_step(expected=1)
        self.due_now()
        self.native_step()
        self.assertEqual(self.state()["pauseReason"],"network_unconfirmed")
        self.cfg.update(recoveryOnly=False)
        self.save()
        self.dispatch_now()
        self.assertFalse(self.calls())

    def test_recovery_only_cancels_pending_template_after_mode_change(self):
        self.cfg.update(mode="queue_relay",delaySeconds=2)
        self.save()
        self.assertEqual(self.hook(),{})
        self.assertTrue(self.state().get("pending"))
        self.cfg.update(recoveryOnly=True)
        self.save()
        self.trace([dict(type="task_complete",turn_id="t1",last_agent_message="unfinished")])
        self.wait(lambda:not self.state().get("pending"))
        self.assertFalse(self.calls())

    def dispatch_now(self):
        # Skip polling delays in this focused test. Production decision, state,
        # helper and transport code are used unchanged, against the fixture.
        source = """
            import {pathToFileURL} from 'node:url';
            const m = await import(pathToFileURL(process.argv[1]).href);
            const row = m.tail("A"), cfg = m.readConfig();
            if (m.observe("A", row, cfg.runId)) {
                const p = m.reserve("A", row.lastTurnId, row.lastAssistantMessage || "",
                    false, "daemon", cfg.runId, {wait:0,streak:0}, row);
                if (p) m.dispatch("A",p.token,"daemon");
            }
        """
        subprocess.run([NODE, "--input-type=module", "--eval", source, self.hooks/"ralph-queue-relay.mjs"],
                       check=True, timeout=6, **self.opts)

    def proxy_fixture(self, rejection=False):
        now = int(time.time() * 1000)
        db = self.root / ".cockpit_tools" / "codex_local_access_logs.sqlite"
        db.parent.mkdir()
        when = now - 180000
        stamp = datetime.fromtimestamp(when / 1000).astimezone().isoformat()
        events = [dict(type="task_started", turn_id="t1"), dict(type="task_complete", turn_id="t1",
                  error={"codex_error_info":"usage_limit_exceeded","resets_at":now+3600000})]
        (self.home / "A.jsonl").write_text("".join(json.dumps(dict(timestamp=stamp,payload=event))
                                         + "\n" for event in events), encoding="utf8")
        with contextlib.closing(sqlite3.connect(db)) as con:
            schema = """(request_id text, timestamp integer, api_key_id text, client_instance_id text,
                         requested_model text, request_kind text, http_status integer, error_category text"""
            con.execute("CREATE TABLE request_logs " + schema + ",success integer)")
            con.execute("CREATE TABLE request_log_rejections " + schema + ")")
            con.execute("CREATE TABLE request_diagnostics(request_id text, client_thread_id text)")
            con.execute("INSERT INTO request_diagnostics VALUES('failure','A')")
            table = "request_log_rejections" if rejection else "request_logs"
            con.execute("INSERT INTO " + table + " VALUES ('failure',?,'key','instance','model','text',"
                        "429,'usage_limit_reached'" + (")" if rejection else ",0)"), (when,))
            con.commit()
        return db, now

    def test_proxy_recovery_matches_route_and_retries_only_once(self):
        db, now = self.proxy_fixture()
        self.dispatch_now()
        self.assertEqual(self.state()["pauseReason"], "quota")
        def success(identifier, time_ms, key="key", model="model", instance="instance"):
            with contextlib.closing(sqlite3.connect(db)) as con:
                con.execute("INSERT INTO request_logs VALUES(?,?,?,?,?,'text',200,'',1)",
                            (identifier, time_ms, key, instance, model))
                con.commit()
        success("too-early", now-177000)
        success("wrong-key", now-54000, key="other")
        success("wrong-model", now-53000, model="other")
        success("wrong-instance", now-52000, instance="other")
        success("ok", now-51000)
        self.dispatch_now()
        self.assertFalse(self.calls())
        success("ok2", now-32000)
        with contextlib.closing(sqlite3.connect(db)) as con:
            con.execute("INSERT INTO request_log_rejections VALUES('again',?,'key','instance','model',"
                        "'text',429,'usage_limit_reached')", (now-31000,))
            con.commit()
        self.dispatch_now()
        self.assertFalse(self.calls())
        success("ok3", now-22000)
        success("ok4", now-12000)
        settings = self.home/"pilot-settings.json"
        settings.write_text('{"proxyRecovery":false}')
        self.dispatch_now()
        self.assertFalse(self.calls())
        settings.write_text('{"proxyRecovery":true}')
        self.assertTrue(self.helper("tail","A")["proxyRecovered"])
        self.dispatch_now()
        self.dispatch_now()
        self.assertEqual(self.calls(), [["--thread","A","--message","abc","--resume"]])
        self.assertIn("recovery=proxy",(self.hooks/"ralph-loop.log").read_text(encoding="utf8"))
        trace = self.home / "A.jsonl"
        trace.write_text(trace.read_text().replace("t1","t2"))
        self.dispatch_now()
        self.assertEqual(self.state()["pauseReason"],"quota")
        self.assertEqual(len(self.calls()),1)

    def test_proxy_rejection_and_missing_or_outdated_evidence(self):
        db, now = self.proxy_fixture(True)
        with contextlib.closing(sqlite3.connect(db)) as con:
            for i in (1,2):
                con.execute("INSERT INTO request_logs VALUES(?,?,'key','instance','model','text',200,'',1)",
                            (str(i),now-140000+i))
            con.commit()
            self.assertFalse(self.helper("tail","A").get("proxyRecovered"))
            con.execute("UPDATE request_logs SET timestamp=timestamp+100000")
            con.commit()
            self.assertTrue(self.helper("tail","A")["proxyRecovered"])
            con.execute("UPDATE request_diagnostics SET client_thread_id='B'")
            con.commit()
            self.assertFalse(self.helper("tail","A").get("proxyRecovered"))
            con.execute("DROP TABLE request_diagnostics")
            con.commit()
        self.dispatch_now()
        self.assertFalse(self.calls())
        self.assertEqual(self.state()["pauseReason"],"quota")

    def test_proxy_requires_real_progress_before_another_early_retry(self):
        db, now = self.proxy_fixture()
        state = {"sessions":{"A":{"proxyRetried":True, "lastStopAt":now-600000, "count":1}}}
        (self.hooks/"ralph-state.json").write_text(json.dumps(state))
        with contextlib.closing(sqlite3.connect(db)) as con:
            for i in (1,2):
                con.execute("INSERT INTO request_logs VALUES(?,?,'key','instance','model','text',200,'',1)",
                            (str(i),now-22000+i))
            con.commit()
            self.assertFalse(self.helper("tail","A").get("proxyRecovered"))
            con.execute("INSERT INTO request_logs VALUES('other',?,'key','instance','model','text',200,'',1)",
                        (now-340000,))
            con.execute("INSERT INTO request_diagnostics VALUES('other','B')")
            con.commit()
            self.assertFalse(self.helper("tail","A").get("proxyRecovered"))
            con.execute("UPDATE request_diagnostics SET client_thread_id='A' WHERE request_id='other'")
            con.commit()
            self.assertTrue(self.helper("tail","A").get("proxyRecovered"))
        self.dispatch_now()
        self.dispatch_now()
        self.assertEqual(len(self.calls()),1)

    def test_known_reset_confirmation_is_turn_and_deadline_bound(self):
        reset = int(time.time()) + 3600
        self.trace([dict(type="task_started",turn_id="t1"),
                    dict(type="error",turn_id="t1",codex_error_info="usage_limit_exceeded",resets_at=reset)])
        self.dispatch_now()
        for tid,until in (("old",reset),("t1",reset-1),("t1",reset)):
            self.cfg["threads"]["A"].update(resumeKey="approved-"+tid+str(until),
                                            confirmQuotaTurn=tid,confirmQuotaUntil=until*1000)
            self.save()
            self.dispatch_now()
            if tid!="t1" or until!=reset:
                self.assertFalse(self.calls())
        self.dispatch_now()
        self.assertEqual(self.calls(), [["--thread","A","--message","abc","--resume"]])

    def test_manual_resume_unknown_reset_and_completed(self):
        self.trace([dict(type="task_started",turn_id="t1"),
                    dict(type="error",turn_id="t1",codex_error_info="usage_limit_exceeded")])
        self.dispatch_now()
        self.dispatch_now()
        self.assertEqual(self.calls(), [])
        self.assertEqual(self.state()["pauseReason"],"quota")
        self.cfg["threads"]["A"]["resumeKey"] = "approve-reset"
        self.save()
        self.dispatch_now()
        self.dispatch_now()
        self.assertEqual(len(self.calls()),1)
        self.assertEqual(self.calls()[-1][-1],"--resume")
        self.trace([dict(type="task_complete",turn_id="t2",last_agent_message="All done.")])
        self.dispatch_now()
        self.assertEqual(self.state()["pauseReason"],"completed")
        self.cfg["threads"]["A"]["resumeKey"] = "approve-reopen"
        self.save()
        self.dispatch_now()
        self.dispatch_now()
        self.assertEqual(len(self.calls()),2)
        self.assertEqual(self.state()["count"],2)
        self.assertEqual(self.calls()[-1][-1],"--resume")
        self.assertFalse(self.state().get("pauseReason"))

    def test_manual_recovery_is_not_replayed_when_reset_becomes_readable(self):
        self.trace([dict(type="task_started",turn_id="t1"),
                    dict(type="error",turn_id="t1",codex_error_info="usage_limit_exceeded")])
        self.dispatch_now()
        self.cfg["threads"]["A"]["resumeKey"] = "already-approved"
        self.save()
        self.dispatch_now()
        self.assertEqual(len(self.calls()), 1)
        # An old manual resume was successful, but the next turn has yet to
        # appear. Resolving the timestamp on upgrade must not trigger a replay.
        self.trace([dict(type="task_started",turn_id="t1"),
                    dict(type="error",turn_id="t1",codex_error_info="usage_limit_exceeded",
                         resets_at=1609459200)])
        self.dispatch_now()
        self.assertEqual(len(self.calls()), 1)
        self.assertEqual(self.state()["count"], 1)
        # Also cover a pre-upgrade state file, which had no recoveredTurn.
        statefile = self.hooks / "ralph-state.json"
        snapshot = json.loads(statefile.read_text(encoding="utf8"))
        snapshot["sessions"]["A"].pop("recoveredTurn", None)
        statefile.write_text(json.dumps(snapshot), encoding="utf8")
        self.dispatch_now()
        self.assertEqual(len(self.calls()), 1)
        self.trace([dict(type="task_started",turn_id="t2"),
                    dict(type="error",turn_id="t2",codex_error_info="usage_limit_exceeded",
                         resets_at=1609459500)])
        self.dispatch_now()
        self.assertEqual(len(self.calls()), 2)

    def test_cli_failure_pauses_no_automatic_retry(self):
        self.trace([dict(type="task_complete",turn_id="t1",last_agent_message="work")])
        (self.root/"fail").touch()
        self.dispatch_now()
        self.dispatch_now()
        self.assertEqual(self.state()["pauseReason"],"queue_failed")
        self.assertEqual(self.state().get("count"),0)
        self.assertEqual(len(self.calls()),1)
        self.cfg["threads"]["A"]["resumeKey"] = "try-again"
        self.save()
        (self.root/"fail").unlink()
        self.dispatch_now()
        self.assertEqual(self.state()["count"],1)
        self.assertEqual(len(self.calls()),2)

    def test_cli_quotas_require_evidence(self):
        self.trace([dict(type="task_complete",turn_id="t1",last_agent_message="work")])
        code = "import json, sys\nprint(json.dumps({'error': {'type':'usage_limit_reached'}}),file=sys.stderr)\nsys.exit(1)\n"
        (self.root/"queue").write_text(code,encoding="utf8")
        self.dispatch_now()
        self.assertEqual(self.state()["pauseReason"],"quota")
        self.assertEqual(self.state()["pauseUntil"],0)
        self.assertEqual(self.state()["count"],0)

    def test_guard_owner_exit_disarms_hook_and_pending_relay(self):
        # Simulate an abruptly terminated desktop owner. It starts an actual
        # monitor against this isolated database and the Python queue stub.
        self.cfg.update(enabled=False, ownerPid=0, mode="queue_relay", delaySeconds=5)
        self.save()
        owner_code = (
            "import os,subprocess,sys,time\n"
            "subprocess.Popen([sys.argv[1],sys.argv[2],'--parent-pid',str(os.getpid())],"
            "stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,"
            "creationflags=getattr(subprocess,'CREATE_NO_WINDOW',0))\n"
            "time.sleep(30)\n"
        )
        app = subprocess.Popen([PYTHON, "-c", owner_code, NODE, self.hooks/"ralph-daemon.mjs"], **self.opts)
        pidfile = self.hooks / "ralph-daemon.pid"
        try:
            self.wait(pidfile.exists)
            self.assertEqual(json.loads(pidfile.read_text())["parentPid"], app.pid)
            self.cfg.update(enabled=True, ownerPid=app.pid, runId="managed-run")
            self.save()
            self.wait(lambda: json.loads(pidfile.read_text()).get("runId") == "managed-run")
            self.assertEqual(self.hook(), {})
            self.assertEqual(self.state()["pending"]["kind"], "relay")
            self.trace([dict(type="task_complete",turn_id="t1",last_agent_message="OK")])
        finally:
            if app.poll() is None:
                app.terminate()
            app.wait(timeout=5)
        self.wait(lambda: not pidfile.exists() and not self.state().get("pending"))
        self.assertTrue(self.cfg["enabled"])
        self.assertEqual(self.hook(turn="t2"), {})
        self.assertNotIn("pending", self.state())
        self.assertEqual(self.state()["count"],0)
        self.assertEqual(self.calls(),[])
        time.sleep(.2)

    def test_guard_rejects_unrelated_registration(self):
        self.cfg.update(enabled=True, ownerPid=os.getpid(), runId="new")
        self.save()
        pidfile = self.hooks / "ralph-daemon.pid"
        self.assertEqual(self.hook(), {})
        for owner, run in [(os.getpid(),"old"), (0,"new")]:
            pidfile.write_text(json.dumps(dict(pid=os.getpid(),parentPid=owner,runId=run)))
            self.assertEqual(self.hook(), {})
        self.assertEqual(self.state(),{})
        self.assertEqual(self.calls(),[])

    def queued_item(self, text="abc", age=18000):
        now = int(time.time()*1000) - age
        payload = dict(UserInput=dict(content=[dict(type="text", text=text, text_elements=[])], client_id="local-id"))
        with contextlib.closing(sqlite3.connect(self.home/"queue_1.sqlite")) as db:
            db.execute("CREATE TABLE IF NOT EXISTS queued_items(thread_id TEXT,id TEXT,payload_json TEXT,"
                       "created_at_ms INTEGER,updated_at_ms INTEGER)")
            db.execute("INSERT INTO queued_items VALUES('A','original',?,?,?)", (json.dumps(payload),now,now))
            db.commit()
        return now

    def submit_queue(self, age=18000):
        self.trace([dict(type="task_complete", turn_id="t1", last_agent_message="work")])
        (self.root/"queue").write_text((self.root/"queue").read_text().replace("sys.exit(",
            "print('warning: queued but resume failed',file=sys.stderr)\nsys.exit("))
        self.dispatch_now()
        self.assertEqual(self.calls(), [["--thread","A","--message","abc","--resume"]])
        s=self.state()
        self.assertNotIn("abc",s["queueTicket"].values())
        at=self.queued_item(age=age)
        s["queueTicket"].update(sentAt=at-30,acceptedAt=at+5)
        s["lastStopAt"]=at+5
        self.write_session(s)

    def write_session(self, session):
        (self.hooks/"ralph-state.json").write_text(json.dumps(dict(sessions=dict(A=session))))

    def queue_step(self, expected="", result=0, change=""):
        source = """
            import {pathToFileURL} from 'node:url';
            import fs from 'node:fs';
            const m = await import(pathToFileURL(process.argv[1]).href);
            const row=m.tail("A"), cfg=m.readConfig();
            m.observeQueue("A",row,cfg.runId);
            if (process.argv[3]==="abort")
              fs.appendFileSync(".codex/A.jsonl",JSON.stringify({payload:{type:"turn_aborted",turn_id:row.lastTurnId}})+"\\n");
            if (process.argv[3]==="stop") m.atomicJSON(".codex/ralph-loop-config.json",{...cfg,enabled:false});
            const calls=[];
            m.wakeQueued("A",row,cfg.runId,token=>{
              const p=m.readState().sessions.A.queuePending;
              if (p.token!==token || p.turn!==row.lastTurnId || p.queueKey!==row.queueKey) throw Error("bad permit");
              calls.push(p.action);
              return Number(process.argv[2]);
            });
            console.log(JSON.stringify(calls));
        """
        r=subprocess.run([NODE,"--input-type=module","--eval",source,self.hooks/"ralph-queue-relay.mjs",
                          str(result),change],capture_output=True,check=True,timeout=7,**self.opts)
        self.assertEqual(json.loads(r.stdout), [expected] if expected else [])

    def test_queue_warning_never_counts_as_start_or_resends(self):
        self.submit_queue()
        row=self.helper("tail","A")
        self.assertTrue(row["queueOwned"])
        self.assertNotIn("local-id",json.dumps(row))
        self.assertEqual(row["queueCount"],1)
        self.queue_step("visit")
        self.queue_step()
        self.dispatch_now()
        self.assertEqual(len(self.calls()),1)
        log=self.hooks/"ralph-loop.log"
        self.assertNotIn("QUEUE_STARTED",log.read_text())
        self.trace([dict(type="task_started",turn_id="t2")])
        with contextlib.closing(sqlite3.connect(self.home/"queue_1.sqlite")) as db:
            db.execute("DELETE FROM queued_items")
            db.commit()
        self.queue_step()
        self.queue_step()
        self.assertEqual(log.read_text().count("QUEUE_STARTED"),1)
        self.assertNotIn("queueTicket",self.state())

    def test_upgrade_checks_old_acceptance_and_both_prompt_and_reply(self):
        self.submit_queue()
        s=self.state()
        del s["queueTicket"]
        self.write_session(s)
        self.assertTrue(self.helper("tail","A")["queueLegacy"])
        self.cfg["defaultPrompt"]="changed"
        self.save()
        self.assertFalse(self.helper("tail","A")["queueOwned"])
        self.cfg["defaultPrompt"]="abc"
        self.save()
        self.trace([dict(type="task_complete",turn_id="t1",last_agent_message="other")])
        self.assertFalse(self.helper("tail","A")["queueOwned"])
        self.trace([dict(type="task_complete",turn_id="t1",last_agent_message="work")])
        self.queue_step("visit")
        self.queue_step()
        self.assertEqual(len(self.calls()),1)

    def test_queue_edited_replaced_multiple_expired_and_foreign_are_left_alone(self):
        self.submit_queue()
        self.queue_step("visit",11)
        self.queue_step()
        with contextlib.closing(sqlite3.connect(self.home/"queue_1.sqlite")) as db:
            for sql in ("UPDATE queued_items SET updated_at_ms=updated_at_ms+1",
                        "UPDATE queued_items SET payload_json=replace(payload_json,'abc','xyz')",
                        "UPDATE queued_items SET id='replacement'",
                        "UPDATE queued_items SET created_at_ms=1,updated_at_ms=1",
                        "INSERT INTO queued_items SELECT * FROM queued_items"):
                db.execute(sql)
                db.commit()
                self.assertFalse(self.helper("tail","A")["queueOwned"],sql)
                self.queue_step()
                db.execute("DELETE FROM queued_items WHERE rowid>1")
                at=self.state()["lastStopAt"]-5
                db.execute("UPDATE queued_items SET updated_at_ms=?,created_at_ms=?,id='original',"
                           "payload_json=replace(payload_json,'xyz','abc')",(at,at))
                db.commit()
        self.write_session({})
        self.queue_step()
        self.assertFalse(self.helper("tail","A")["queueOwned"])

    def test_queue_ignores_recent_inactive_running_and_ambiguous_results(self):
        self.submit_queue(age=800)
        self.queue_step()
        s=self.state()
        s["queueTicket"]["sentAt"]-=18000
        s["queueTicket"]["acceptedAt"]-=18000
        s["queueTicket"].pop("key",None)
        s["lastStopAt"]-=18000
        self.write_session(s)
        with contextlib.closing(sqlite3.connect(self.home/"queue_1.sqlite")) as db:
            db.execute("UPDATE queued_items SET created_at_ms=created_at_ms-18000,updated_at_ms=updated_at_ms-18000")
            db.commit()
        self.cfg["recoveryOnly"]=True
        self.save()
        self.queue_step()
        self.cfg["recoveryOnly"]=False
        self.save()
        prefs=self.home/"pilot-settings.json"
        prefs.write_text('{"networkRecovery":false}')
        self.queue_step()
        prefs.write_text('{"networkRecovery":true}')
        self.queue_step("visit",-1)
        self.queue_step()
        self.trace([dict(type="task_started",turn_id="t1")])
        self.queue_step()
        self.assertEqual(len(self.calls()),1)

    def test_queue_aborted_during_wake_and_stop_cancel(self):
        self.submit_queue()
        self.queue_step(change="stop")
        self.save()
        self.queue_step(change="abort")
        self.queue_step()
        self.assertEqual(len(self.calls()),1)

    def test_interrupted_queue_requires_fresh_consent_exact_item_and_run(self):
        self.trace([dict(type="turn_aborted",turn_id="t1")])
        self.queued_item()
        self.dispatch_now()
        self.queue_step()
        t=self.cfg["threads"]["A"]
        key=self.helper("tail","A")["queueKey"]
        t.update(resumeKey="k",resumeInterruptedTurn="t1",resumeRun="old",resumeQueueKey=key,
                 resumeUntil=int(time.time()*1000)+40000)
        self.save()
        self.queue_step()
        t.update(resumeRun="first",resumeQueueKey="other")
        self.save()
        self.queue_step()
        t.update(resumeQueueKey=key,resumeUntil=1)
        self.save()
        self.queue_step()
        t.update(resumeUntil=int(time.time()*1000)+40000)
        self.save()
        self.queue_step("resumeQueue")
        self.queue_step()
        self.assertFalse(self.calls())

    def test_interruption_without_queue_never_adds_a_message(self):
        self.trace([dict(type="turn_aborted",turn_id="t1")])
        self.dispatch_now()
        self.queue_step()
        self.cfg["threads"]["A"].update(resumeKey="k",resumeInterruptedTurn="t1",resumeRun="first",
            resumeQueueKey="",resumeUntil=int(time.time()*1000)+40000)
        self.save()
        self.queue_step("resumeTurn",20)
        self.queue_step()
        self.assertFalse(self.calls())

    def test_queue_permit_is_revoked_on_edit_mode_change_and_duplicate_title(self):
        import uuid
        self.submit_queue()
        token=str(uuid.uuid4())
        self.cfg["ownerPid"]=1234
        self.save()
        (self.hooks/"ralph-daemon.pid").write_text(json.dumps(dict(parentPid=1234,pid=5678,runId="first")))
        s=self.state()
        s["queuePending"]=dict(token=token,turn="t1",stamp="",key="",pid=5678,run="first",
            expires=int(time.time()*1000)+30000,queueKey=self.helper("tail","A")["queueKey"],action="visit")
        self.write_session(s)
        self.assertEqual(self.helper("native-target",token),{})
        with contextlib.closing(sqlite3.connect(self.home/"state_5.sqlite")) as db:
            db.execute("UPDATE threads SET title='Unique' WHERE id='A'")
            db.commit()
        self.assertEqual(self.helper("native-target",token)["action"],"visit")
        self.cfg["recoveryOnly"]=True
        self.save()
        self.assertEqual(self.helper("native-target",token),{})
        self.cfg["recoveryOnly"]=False
        self.save()
        with contextlib.closing(sqlite3.connect(self.home/"queue_1.sqlite")) as db:
            db.execute("UPDATE queued_items SET updated_at_ms=updated_at_ms+1")
            db.commit()
        self.assertEqual(self.helper("native-target",token),{})

    def pause_request(self, automatic=True, turn="lost"):
        import uuid
        row = self.helper("tail", "A")
        req = dict(key=uuid.uuid4().hex, run=self.cfg["runId"], turn=turn, status=row["status"],
                   stamp=row["lastEventTime"], activity=row["lastActivityAt"], queueKey=row["queueKey"],
                   until=int(time.time()*1000)+90000, automatic=automatic)
        self.cfg["threads"]["A"]["pauseRequest"] = req
        self.save()
        return req

    def unfinished(self, extra=None):
        stamp = int(time.time()*1000)-60000
        events = [dict(timestamp=stamp, payload=dict(type="task_started", turn_id="lost"))]
        if extra:
            events.append(dict(timestamp=stamp+2000, payload=extra))
        (self.home/"A.jsonl").write_text("".join(json.dumps(e)+"\n" for e in events))

    def test_pause_check_opt_in_no_replay_or_saved_prompt(self):
        self.unfinished()
        self.pause_request()
        self.queue_step()  # Off by default.
        self.cfg.update(forceContinue=True, recoveryOnly=True)
        self.save()
        self.queue_step("checkTurn")
        self.queue_step()
        self.assertEqual(self.helper("tail","A")["queueWakeState"],"waiting")
        self.pause_request(False)
        self.queue_step()  # A new key cannot replay an unconfirmed click.
        self.assertFalse(self.calls())
        self.trace([dict(type="task_started", turn_id="next")])
        self.queue_step()
        self.assertNotIn("queueWake",self.state())
        self.assertEqual((self.hooks/"ralph-loop.log").read_text().count("PAUSE_RESUMED"),1)

    def test_manual_pause_probe_no_opt_in_and_changed_authority(self):
        self.unfinished()
        req=self.pause_request(False)
        for key, invalid in (("stamp","stale"),("run","wrong"),("turn","next"),("activity",1),
                             ("status","aborted"),("queueKey","wrong"),("until",1),("automatic",1)):
            old=req[key]
            req[key]=invalid
            self.save()
            self.queue_step()
            req[key]=old
        self.cfg["threads"]["A"]["enabled"]=False
        self.save()
        self.queue_step()
        self.cfg["threads"]["A"]["enabled"]=True
        self.save()
        self.queue_step("checkTurn",11)
        self.queue_step()
        self.pause_request(False)
        self.queue_step("checkTurn",20)
        self.pause_request(False)
        self.queue_step()
        self.assertFalse(self.calls())

    def test_pause_probe_skips_sleep_approval_limits_queue_and_interrupt(self):
        self.cfg.update(forceContinue=True)
        for event in (dict(type="function_call",name="clock.sleep",arguments='{"duration_ms":900000}'),
                      dict(type="approval_request"), dict(type="request_user_input"),
                      dict(type="task_complete",turn_id="lost",last_agent_message="done"),
                      dict(type="usage_limit_reached",turn_id="lost")):
            self.unfinished(event)
            self.pause_request()
            self.queue_step()
        self.unfinished()
        self.write_session(dict(count=1))
        self.cfg["threads"]["A"]["maxLoops"]=1
        self.pause_request()
        self.queue_step()
        self.cfg["threads"]["A"]["maxLoops"]=0
        self.queued_item("untouched")
        self.pause_request()
        self.queue_step()
        self.unfinished(dict(type="turn_aborted",turn_id="lost"))
        self.dispatch_now()
        self.pause_request()
        self.queue_step()
        self.cfg["forceInterrupted"]=True
        self.save()
        self.queue_step("checkQueue")
        self.queue_step()
        self.assertFalse(self.calls())

    def test_pause_permit_rechecks_live_approval_activity_opt_in_and_owner(self):
        import uuid
        self.unfinished()
        self.cfg.update(forceContinue=True,ownerPid=1234)
        req=self.pause_request()
        token=str(uuid.uuid4())
        with contextlib.closing(sqlite3.connect(self.home/"state_5.sqlite")) as db:
            db.execute("UPDATE threads SET title='Unique' WHERE id='A'")
            db.commit()
        (self.hooks/"ralph-daemon.pid").write_text(json.dumps(dict(parentPid=1234,pid=5678,runId="first")))
        wake=dict(turn="lost",key="",checkId=req["key"],status="checking")
        ticket=dict(token=token,turn="lost",key="",stamp=req["stamp"],activity=req["activity"],queueKey="",
                    checkId=req["key"],pid=5678,run="first",action="checkTurn",expires=int(time.time()*1000)+30000)
        self.write_session(dict(queuePending=ticket,queueWake=wake))
        self.assertEqual(self.helper("native-target",token)["action"],"checkTurn")
        for key,value in (("forceContinue",False),("enabled",False),("runId","new"),("ownerPid",8)):
            old=self.cfg[key]
            self.cfg[key]=value
            self.save()
            self.assertEqual(self.helper("native-target",token),{})
            self.cfg[key]=old
        self.save()
        for event in ("approval_request","agent_message","turn_aborted"):
            with (self.home/"A.jsonl").open("a") as f:
                f.write(json.dumps(dict(timestamp=int(time.time()*1000),payload=dict(type=event,turn_id="lost")))+"\n")
            self.assertEqual(self.helper("native-target",token),{})

    def test_hyphen_prompt_is_one_cli_value(self):
        self.cfg["defaultPrompt"] = "- first item\n- second item"
        self.save()
        self.trace([dict(type="task_complete",turn_id="t1",last_agent_message="work")])
        self.dispatch_now()
        self.assertEqual(self.calls(), [["--thread","A","--message="+self.cfg["defaultPrompt"],"--resume"]])

    def test_daemon_pid_and_double_dispatch(self):
        self.seed_db()
        self.cfg.update(enabled=False)
        self.save()
        launch = [NODE,self.hooks/"ralph-daemon.mjs"]
        daemon = subprocess.Popen(launch, **self.opts)
        try:
            pidfile = self.hooks / "ralph-daemon.pid"
            self.wait(pidfile.exists)
            self.assertEqual(json.loads(pidfile.read_text())["pid"], daemon.pid)
            subprocess.run(launch, timeout=4, check=True, **self.opts)
            self.cfg.update(enabled=True)
            self.save()
            self.wait(lambda: self.state().get("count") == 1, seconds=14)
            self.assertEqual(self.hook(), {})
            self.assertEqual(len(self.calls()), 1)
            self.assertEqual(self.calls()[0], ["--thread","A","--message","abc","--resume"])
            self.cfg.update(enabled=False)
            self.save()
            self.assertEqual(daemon.wait(timeout=5),0)
            self.assertFalse(pidfile.exists())
        finally:
            if daemon.poll() is None:
                daemon.terminate()
                daemon.wait(timeout=5)


if __name__ == "__main__":
    unittest.main(verbosity=2)

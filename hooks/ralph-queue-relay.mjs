// Shared state and queue transport for the Stop hook and fallback daemon.
// Importing this file as a module never runs a queue command.
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { randomUUID, createHash } from "node:crypto";
import { spawnSync } from "node:child_process";

export const relayFile = fileURLToPath(import.meta.url);
export const hooks = path.dirname(relayFile);
const home = path.dirname(hooks);
// The installed Stop hook, daemon and detached relay all run with the same
// private node.exe. A source checkout retains its ordinary developer fallback.
const execDir = path.dirname(process.execPath);
export const python = path.basename(execDir).toLowerCase() === "runtime" &&
  path.basename(path.dirname(execDir)).toLowerCase() === "codexpilot"
  ? path.join(execDir, "python.exe") : "python";
const configFile = path.join(home, "ralph-loop-config.json");
const stateFile = path.join(hooks, "ralph-state.json");
const logFile = path.join(hooks, "ralph-loop.log");
export const pidFile = path.join(hooks, "ralph-daemon.pid");
export const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const pause = new Int32Array(new SharedArrayBuffer(4));

export function log(event, id = "", detail = "") {
  try {
    const stamp = new Date().toLocaleString("sv-SE", { hour12: false });
    const label = id ? digest(id).slice(0, 12) : "";
    const line = "[" + stamp + "] " + event + (label ? " session=" + label : "") + " " + detail + "\n";
    if (fs.existsSync(logFile) && fs.statSync(logFile).size > 262144) {
      try { fs.renameSync(logFile, logFile + ".1"); } catch {}
    }
    fs.appendFileSync(logFile, line, "utf8");
  } catch {}
}

function readJSON(file) {
  return JSON.parse(fs.readFileSync(file, "utf8").replace(/^\uFEFF/, ""));
}
export function readConfig() {
  try { return readJSON(configFile); } catch { return null; }
}
export function readPid() {
  try { return readJSON(pidFile); } catch { return null; }
}
export function processAlive(pid, includeInaccessible = false) {
  if (!Number.isSafeInteger(pid) || pid <= 0 || pid > 0x7fffffff) return false;
  try { process.kill(pid, 0); return true; }
  catch (error) { return includeInaccessible && error.code === "EPERM"; }
}
function ownerAlive(cfg) {
  // Older configurations have no owner. For a desktop-managed run, both
  // processes and this run's registration have to agree, including during
  // detached relay waits and Stop hooks outside the monitor process.
  if (cfg.ownerPid == null || cfg.ownerPid === 0) return true;
  const pid = readPid();
  return !!cfg.runId && pid?.parentPid === cfg.ownerPid && pid.runId === cfg.runId
    && processAlive(cfg.ownerPid) && processAlive(pid.pid);
}
export function enabled(cfg, id, runId) {
  return !!id && cfg?.enabled === true && Object.hasOwn(cfg.threads || {}, id)
    && cfg.threads[id]?.enabled === true && (runId === undefined || (cfg.runId || "") === runId)
    && ownerAlive(cfg);
}
export function atomicJSON(file, value) {
  const tmp = file + "." + randomUUID() + ".tmp";
  try {
    fs.writeFileSync(tmp, JSON.stringify(value, null, 2), { encoding: "utf8", flag: "wx" });
    fs.renameSync(tmp, file);
  } finally {
    try { fs.unlinkSync(tmp); } catch {}
  }
}

// Only the short read / modify / replace step is serialized. Waiting and
// running an external command never hold the lock. Reap a crashed writer's
// unique marker, never a different process's newly acquired lock.
export function locked(fn) {
  const dir = stateFile + ".lock";
  const marker = path.join(dir, randomUUID());
  const until = Date.now() + 2500;
  while (true) {
    try {
      fs.mkdirSync(dir);
      try { fs.writeFileSync(marker, String(process.pid), { flag: "wx" }); }
      catch (err) { try { fs.rmdirSync(dir); } catch {} throw err; }
      break;
    } catch (err) {
      if (err.code !== "EEXIST" || Date.now() > until) throw err;
      try {
        const entries = fs.readdirSync(dir);
        const stale = Date.now() - fs.statSync(dir).mtimeMs > 15000;
        if (entries.length === 1 && /^[a-f0-9-]{36}$/i.test(entries[0])) {
          const prior = path.join(dir, entries[0]);
          const owner = fs.readFileSync(prior, "utf8");
          const known = /^[1-9]\d{0,9}$/.test(owner) && Number(owner) <= 0x7fffffff;
          // An interrupted writer may have died between registration and
          // releasing this marker. Never reclaim a live writer's lock.
          if (known ? !processAlive(Number(owner), true) : stale) {
            fs.unlinkSync(prior);
            fs.rmdirSync(dir);
          }
        } else if (!entries.length && stale) fs.rmdirSync(dir);
      } catch {}
      Atomics.wait(pause, 0, 0, 15);
    }
  }
  try { return fn(); }
  finally {
    try { fs.unlinkSync(marker); fs.rmdirSync(dir); } catch {}
  }
}

export function readState() {
  let state;
  try { state = readJSON(stateFile); }
  catch (e) {
    if (e.code === "ENOENT") return { sessions: {} };
    throw e; // Never reset a corrupt counter and silently bypass maxLoops.
  }
  if (!state?.sessions || typeof state.sessions !== "object" || Array.isArray(state.sessions)) {
    throw new Error("Invalid state");
  }
  return state;
}
function update(id, fn) {
  if (!id || id === "__proto__" || id === "constructor" || id === "prototype") return null;
  return locked(() => {
    const state = readState();
    const s = Object.hasOwn(state.sessions, id) ? state.sessions[id] : { count: 0 };
    const result = fn(s);
    if (result === undefined) return null;
    state.sessions[id] = s;
    atomicJSON(stateFile, state);
    return result;
  });
}

function digest(value) {
  return createHash("sha256").update(String(value)).digest("hex");
}
function phrase(cfg, id) {
  return String(cfg.threads[id].stopPhrase || cfg.stopPhrase || "").trim();
}
function limited(s, thread) {
  const max = Number(thread.maxLoops ?? 0);
  const count = Number(s.count ?? 0);
  return !Number.isSafeInteger(max) || max < 0 || !Number.isSafeInteger(count)
    || count < 0 || (max > 0 && count >= max);
}
function bounded(value, fallback, min, max) {
  const n = Number(value ?? fallback);
  return Number.isFinite(n) ? Math.max(min, Math.min(max, n)) : fallback;
}
export function delay(cfg, s, standby = false) {
  const elapsed = (Date.now() - (s.lastStopAt || 0)) / 1000;
  const fast = !standby && elapsed < bounded(cfg.minTurnSeconds, 25, 0, 300);
  const streak = fast ? Math.min(5, (Number(s.fastStreak) || 0) + 1) : 0;
  const base = bounded(cfg.delaySeconds, 4, 0, 600);
  const wait = standby ? bounded(cfg.cruiseSleepSeconds, 900, 1, 86400)
    : Math.max(base, [0, 15, 30, 60, 90, 90][streak]);
  return { wait, streak };
}

// Keep decisions local and explainable. Only stable terminal wording counts;
// a completion of a subtask, future tense or open next step is insufficient.
function wording(message) {
  const plain = String(message || "").normalize("NFKC").replace(/```[\s\S]*?```/g, " ")
    .replace(/^[ \t]*>.*$/gm, "").replace(/[*_＃#]/g, "").trim().toLowerCase();
  const tail = plain.slice(-1000).replace(/[.。!！\s]+$/u, "");
  const input = /(?:请(?:你|您)?(?:先|提供|确认|选择|授权|输入|上传|登录|扫码|补充|回复|决定|批准|告诉我)|需要(?:你|您|用户)(?:先|提供|确认|选择|授权|输入|上传|登录|扫码|补充|回复|决定|批准)|等待(?:你|您|用户)(?:的)?(?:确认|输入|授权|回复|选择|登录|批准)|(?:是否|要不要|可以)继续[?？]|(?:could|can|would) you (?:please )?(?:provide|confirm|approve|choose|sign in|upload|clarify)|(?:i need (?:you to|your (?:input|approval|permission|confirmation))|waiting for (?:your|user) (?:input|approval|confirmation)|please (?:confirm|approve|provide|choose|sign in|upload|clarify))|(?:请|待)用户操作|(?:確認|入力|承認)してください|(?:necesito (?:tu|su) (?:confirmación|autorización)|por favor,? (?:confirma|elige|proporciona))|(?:veuillez|merci de) (?:confirmer|choisir|fournir)|bitte (?:bestätigen|wählen)|(?:подтвердите|требуется подтверждение)|يرجى (?:تأكيد|اختيار|تقديم))/iu;
  if (input.test(tail) && !/(?:无需(?:你|您|用户)|不需要(?:你|您|用户)|no (?:user )?(?:input|approval) (?:is )?required)/iu.test(tail)) return "needs_input";
  const open = /(?:未完成|还(?:没|需|剩|有)|尚未|待完成|接下来|下一步|正在|继续(?:处理|执行|推进|尝试)|进行中|暂时|仍(?:需|在|有)|部分完成|以后再|剩余|未解决|无法完成|未能完成|剩下|待处理|\b(?:not|never|still|remaining|pending|in progress|next steps?|partially|incomplete|ongoing|blocked|to do|todo|continue|will (?:finish|complete))\b|ません|未完了|sin terminar|pendiente|en cours|noch offen|не заверш)/iu;
  if (open.test(tail)) return "";
  const end = /(?:^|[\n。.!！:：]\s*)(?:已(?:经)?(?:全部|完全)?(?:完成|搞定|处理完毕|办妥|修复完毕)|(?:全部|所有)(?:任务|工作|事项|要求)?(?:均|都)?已?(?:完成|处理完毕|做完)|(?:任务|工作|本次任务|您的请求|你的请求)(?:已经|已)?(?:全部|完全)?(?:完成|结束)|(?:all (?:requested )?(?:tasks|work|steps) (?:are |have been )?(?:done|complete|completed|finished)|(?:the )?(?:task|request|work) (?:is |has been )?(?:complete|completed|done|finished)|all done|done|no further action (?:is )?required)|(?:すべての)?(?:作業|タスク)(?:が|は)?完了しました|(?:tarea|trabajo) (?:completad[ao]|terminad[ao])|(?:tâche terminée|travail terminé|tout est terminé)|(?:aufgabe abgeschlossen|alles erledigt)|(?:задача выполнена|всё готово)|(?:تم إنجاز المهمة|اكتملت المهمة)|(?:작업이 완료되었습니다|모두 완료했습니다))$/iu;
  const clear = /^(?:(?:本次|全部|所有)(?:任务|工作|要求|事项)(?:均|都)?已(?:全部)?完成|任务已全部完成|all (?:requested )?(?:tasks|work) (?:are |have been )?(?:done|complete|completed|finished))[。.!！,\n，:：\s]/iu;
  return end.test(tail) || clear.test(plain) ? "completed" : "";
}

// Keep a short non-reversible similarity sketch, not replies or snippets.
// Round labels and clock times can change even when no work was performed.
function signature(message) {
  const clean = String(message || "").normalize("NFKC").toLowerCase()
    .replace(/\b\d{1,2}:\d{2}(?::\d{2})?\b/g, " ")
    .replace(/第\s*\d+\s*[轮次]|(?:attempt|round|retry|try)\s*#?\s*\d+/giu, " ")
    .replace(/[\p{P}\p{Z}\s]+/gu, "").slice(-3000);
  const bins = Array(64).fill(0);
  for (let i = 0; i < clean.length; i += 2) {
    const hash = createHash("sha256").update(clean.slice(i, i + 4)).digest();
    for (let j = 0; j < bins.length; j++) bins[j] += (hash[j >> 3] & (1 << (j & 7))) ? 1 : -1;
  }
  return { sketch: bins.map(n => n > 0 ? "1" : "0").join(""), size: clean.length,
    stalled: /(?:没有(?:任何|新的?)?进展|暂无进展|仍无进展|毫无进展|原地踏步|无新进展|依然卡住|仍然卡住|no (?:new |further )?progress|still stuck|no changes? (?:made|yet)|sin avances|aucun progrès|進展なし|нет прогресса|kein fortschritt)/iu.test(String(message || "")) };
}

function assessProgress(s, row, observation, message) {
  if (s.observation === observation) return;
  s.observation = observation;
  const last = s.similarity;
  const next = signature(message);
  const distance = last ? [...next.sketch].filter((x, i) => x !== last.sketch[i]).length : 64;
  const close = last && (distance === 0 || (next.size >= 16 && distance <= 10
    && Math.min(last.size, next.size) >= .75 * Math.max(last.size, next.size)));
  const advanced = row.hasProgress === true && (!row.lastProgressAt || Number(row.lastProgressAt) > (s.progressAt || 0));
  s.progressAt = Math.max(Number(row.lastProgressAt || 0), Number(s.progressAt || 0));
  if (advanced) {
    s.similarity = null;
    s.stallCount = s.similarCount = 0;
    return;
  }
  s.similarCount = close || (last?.stalled && next.stalled) ? (s.similarCount || 0) + 1 : 1;
  s.stallCount = s.similarCount > 1 || next.stalled ? s.similarCount : 0;
  s.similarity = next;
}

function clearPause(s) {
  s.pauseReason = "";
  s.pauseAt = s.pauseUntil = 0;
  delete s.pauseTurn;
  delete s.quotaKey;
  delete s.cliQuota;
}
function setPause(s, id, reason, turn, key, until = 0, quotaKey = "") {
  if (s.pauseReason === reason && s.pauseTurn === turn && s.pauseUntil === until && !s.pending) return;
  if (s.pending?.sending && s.pending.expires > Date.now()) return;
  delete s.pending;
  s.pauseReason = reason;
  s.pauseAt = Date.now();
  s.pauseUntil = until;
  s.pauseTurn = turn;
  s.resumeKey = key;
  s.lastAction = reason;
  if (quotaKey) s.quotaKey = quotaKey;
  log("PAUSE_" + reason.toUpperCase(), id);
  return null;
}

export function tail(id) {
  const res = spawnSync(python, ["-I", "-B", path.join(hooks, "ralph-helper.py"), "tail", id], {
    windowsHide: true, encoding: "utf8", timeout: 5000, maxBuffer: 2 * 1024 * 1024,
  });
  if (res.status !== 0 || !res.stdout) return null;
  try {
    const row = JSON.parse(res.stdout);
    return row?.id === id ? row : null;
  } catch { return null; }
}

// Queue acceptance is not proof of execution. Observe activity independently
// of the send counter, including when the CLI succeeds with a resume warning.
export function observeQueue(id, row, run) {
  if (!row?.lastTurnId || row.status === "unknown" || row.queueUnknown) return;
  update(id, s => {
    const cfg = readConfig();
    if (!enabled(cfg, id, run)) return;
    const receipt = s.queueTicket;
    let changed = false;
    if (!receipt && row.queueLegacy && row.queueOwned && row.queueKey && !cfg.recoveryOnly &&
        row.networkRecovery && s.lastTurnId === row.lastTurnId && s.lastStopAt === row.lastStopAt) {
      const t = cfg.threads[id];
      const prompt = (!t.useDefaultPrompt && String(t.prompt || "").trim()) || String(cfg.defaultPrompt || "").trim();
      if (prompt) {
        s.queueTicket = {turn:row.lastTurnId, sentAt:row.queueSince, acceptedAt:s.lastStopAt,
          key:row.queueKey, digest:digest(prompt)};
        changed = true;
      }
    }
    if (s.queuePending && s.queuePending.expires <= Date.now()) {
      // The UI helper could have been interrupted just after invoking a control.
      delete s.queuePending;
      if (s.queueWake?.status === "checking") s.queueWake.status = "uncertain";
      changed = true;
    }
    if (s.queueWake && s.queueWake.turn !== row.lastTurnId) {
      if (s.queueWake.manual && ["waiting","uncertain"].includes(s.queueWake.status) &&
          ["running","idle"].includes(row.status))
        log(s.queueWake.checkId ? "PAUSE_RESUMED" : "INTERRUPT_RESUMED", id);
      delete s.queueWake;
      changed = true;
    }
    if (receipt && receipt.turn !== row.lastTurnId) {
      log(!row.queued && ["running","idle"].includes(row.status) ? "QUEUE_STARTED" : "QUEUE_CHANGED", id);
      delete s.queueTicket;
      changed = true;
    } else if (receipt) {
      if (row.queueOwned && row.queueKey && !receipt.key) {
        receipt.key = row.queueKey;
        changed = true;
      }
      if (!receipt.warned && Date.now() - receipt.acceptedAt >= 45000) {
        receipt.warned = true;
        log(row.queued ? "QUEUE_WAITING" : "QUEUE_UNCONFIRMED", id);
        changed = true;
      }
    }
    if (changed) return null;
  });
}

// A request from the read-only sidebar scan is not a normal resumeKey. It
// cannot release a completion/limit, reserve a follow-up, or authorize a send.
function pauseAction(row, s, cfg, id, run, now) {
  const t = cfg.threads[id], p = t.pauseRequest, w = s.queueWake;
  if (!p || !run || !/^[a-f0-9]{32}$/.test(p.key || "") || p.run !== run ||
      p.turn !== row.lastTurnId || p.stamp !== row.lastEventTime || p.status !== row.status ||
      p.activity !== row.lastActivityAt || p.queueKey !== (row.queueKey || "") ||
      !Number.isSafeInteger(p.until) || p.until <= now || p.until > now + 120000 ||
      typeof p.automatic !== "boolean" || (p.automatic && cfg.forceContinue !== true) ||
      row.queueUnconfirmed || row.sleepUntil > now || limited(s,t) || s.pending || s.nativePending ||
      s.networkClicked === p.turn || w?.checkId === p.key ||
      (w?.turn === p.turn && ["checking","waiting","uncertain"].includes(w.status))) return "";
  if (row.status === "running") {
    if (row.lastEventType !== "task_started" || !p.activity || p.activity > now || s.pauseReason ||
        (p.automatic && now - p.activity < 3000)) return "";
  } else if (row.status !== "aborted" || row.lastEventType !== "turn_aborted" ||
      s.pauseReason !== "interrupted" || s.pauseTurn !== p.turn ||
      (p.automatic && cfg.forceInterrupted !== true)) return "";
  if (row.queued) {
    if (!row.queueKey || row.queueCount !== 1 || (p.automatic && cfg.forceInterrupted !== true && !row.queueOwned)) return "";
    return "checkQueue";
  }
  return !row.queueKey && !row.queueCount ? "checkTurn" : "";
}

function queueAction(row, s, cfg, id, run, now) {
  if (!row?.lastTurnId || row.id !== id || row.queueUnknown || row.approvalRequired ||
      row.stopPhraseHit || row.quotaLimited || !enabled(cfg, id, run) ||
      s.pending?.sending || s.nativePending?.expires > now || s.queuePending?.expires > now) return "";
  const t = cfg.threads[id];
  const check = pauseAction(row, s, cfg, id, run, now);
  if (check) return check;
  if (s.queueWake?.turn === row.lastTurnId && s.queueWake.checkId &&
      ["checking","waiting","uncertain"].includes(s.queueWake.status)) return "";
  if (row.status === "aborted" && row.lastEventType === "turn_aborted" &&
      s.pauseReason === "interrupted" && s.pauseTurn === row.lastTurnId &&
      t.resumeKey && t.resumeKey !== s.resumeKey && t.resumeInterruptedTurn === row.lastTurnId &&
      t.resumeRun === run && Number.isSafeInteger(t.resumeUntil) && t.resumeUntil > now &&
      t.resumeUntil <= now + 60000 && t.resumeQueueKey === row.queueKey && !limited(s, t)) {
    if (!row.queued && !row.queueKey) return "resumeTurn";
    if (row.queueCount === 1 && row.queueKey && row.queued) return "resumeQueue";
  }
  const ticket = s.queueTicket;
  if (row.status !== "idle" || row.lastEventType !== "task_complete" || !row.queued ||
      !row.queueOwned || !row.queueKey || row.queueCount !== 1 || !row.networkRecovery ||
      cfg.recoveryOnly || s.pauseReason || !ticket || ticket.turn !== row.lastTurnId ||
      ticket.key !== row.queueKey || now - row.queueSince < 12000 || now - row.queueSince >= 21600000)
    return "";
  const prev = s.queueWake;
  if (prev?.key === row.queueKey && (prev.done || prev.nextAt > now)) return "";
  return "visit";
}

// A visit only opens a previously submitted item. Continue needs a separate
// one-use request: explicit confirmation or an opted-in desktop check.
export function wakeQueued(id, row, run, execute) {
  const ticket = update(id, s => {
    const cfg = readConfig(), now = Date.now();
    const action = queueAction(row, s, cfg, id, run, now);
    if (!action) return;
    const key = cfg.threads[id].resumeKey || "", manual = action !== "visit";
    const checkId = action === "checkTurn" || action === "checkQueue" ? cfg.threads[id].pauseRequest.key : "";
    if (manual && !checkId) s.resumeKey = key;
    const attempts = s.queueWake?.key === row.queueKey ? s.queueWake.attempts || 0 : 0;
    s.queueWake = { turn:row.lastTurnId, key:row.queueKey, manual, checkId, attempts:attempts+1,
      done:true, status:"checking", at:now };
    s.queuePending = { token:randomUUID(), action, turn:row.lastTurnId, stamp:row.lastEventTime,
      run, key, queueKey:row.queueKey, checkId, activity:row.lastActivityAt, expires:now+30000, pid:process.pid };
    return s.queuePending;
  });
  if (!ticket) return false;
  let result = 14;
  const fresh = tail(id);
  if (fresh && fresh.status === row.status && fresh.lastTurnId === ticket.turn &&
      fresh.lastEventTime === ticket.stamp && fresh.queueKey === ticket.queueKey &&
      fresh.queued === row.queued && !fresh.queueUnknown && !fresh.approvalRequired &&
      !fresh.stopPhraseHit && !fresh.quotaLimited && enabled(readConfig(), id, run) &&
      (!ticket.checkId || (fresh.lastActivityAt === ticket.activity && fresh.sleepUntil <= Date.now() &&
        readConfig()?.threads?.[id]?.pauseRequest?.key === ticket.checkId)) &&
      (ticket.action !== "visit" || (fresh.queueOwned && fresh.networkRecovery && !fresh.recoveryOnly))) {
    try { result = execute(ticket.token); } catch { result = -1; }
  }
  update(id, s => {
    if (s.queuePending?.token !== ticket.token) return;
    delete s.queuePending;
    const wake = s.queueWake;
    if (!wake || wake.turn !== ticket.turn || wake.key !== ticket.queueKey) return null;
    const beforeClick = {10:"window",11:"busy",12:"title",13:"button",14:"changed",15:"offline",17:"active"}[result];
    wake.status = beforeClick || (result === 0 ? "waiting" : "uncertain");
    if (beforeClick && !wake.manual) {
      wake.done = false;
      wake.nextAt = Date.now() + (wake.attempts > 3 ? 120000 : result === 11 ? 15000 : 45000);
    }
    if (wake.checkId)
      log(beforeClick ? "RESUME_SKIPPED" : result === 0 ? "RESUME_REQUESTED" : "RESUME_UNCONFIRMED", id, "code=" + result);
    else if (wake.manual || !beforeClick || wake.attempts === 1)
      log(beforeClick ? "QUEUE_BLOCKED" : result !== 0 ? "QUEUE_UNCONFIRMED" :
        wake.manual ? "INTERRUPT_REQUESTED" : "QUEUE_VISITED", id, "code=" + result);
    return null;
  });
  return true;
}

// A failed turn has its own Continue button in Codex. Never enqueue text for it.
// Use a one-use permit bound to the daemon, guard run, thread and exact terminal event.
function probeRoute(id) {
  const r = spawnSync(python, ["-I", "-B", path.join(hooks,"ralph-helper.py"), "probe", id],
    { windowsHide:true, encoding:"utf8", timeout:3500, maxBuffer:4096 });
  return r.status === 0 ? r.stdout.trim() : "unknown";
}
export function recoverNetwork(id, row, run, execute, probe = probeRoute) {
  const quota = row?.nativeQuota === true && row.status === "limited";
  if (!row?.lastTurnId || (!quota && (row.status !== "error" || !row.networkError))) return false;
  const turn = row.lastTurnId, now = Date.now();
  const ticket = update(id, s => {
    const cfg = readConfig();
    if (!enabled(cfg, id, run)) return;
    const t = cfg.threads[id], key = String(t.resumeKey || "");
    const previous = s.pauseTurn === turn && s.networkRun === run;
    const manual = s.pauseTurn === turn && s.pauseReason?.startsWith("network_") &&
      key && key !== s.resumeKey && t.resumeErrorTurn === turn;
    const pause = (why, until = 0) => setPause(s, id, why, turn, key, until);
    if (s.pending?.sending && s.pending.expires > now) return;
    if (s.pending?.sending && s.pending.turn === turn) return pause("queue_failed");
    if (s.pauseTurn === turn && ((!quota && s.pauseReason === "quota") || ["interrupted","completed","stalled","queue_failed",
        "stop_phrase","needs_input"].includes(s.pauseReason))) return;
    if (row.stopPhraseHit) return pause("stop_phrase");
    if (limited(s, t)) return pause("max_loops");
    if (row.approvalRequired) return pause("needs_input");
    if (row.queued || row.queueUnknown || (quota ? !cfg.recoveryOnly || !row.quotaLimited :
        row.quotaLimited || !row.networkRecovery)) return;
    if (quota && (s.recoveredTurn === turn || s.cliQuota)) return;
    if (s.nativePending?.expires > now) return;
    if (s.nativePending) {
      // A lost reply is ambiguous. It may have landed just before the helper went away.
      s.networkClicked = s.nativePending.turn;
      delete s.nativePending;
      if (s.networkClicked === turn) return pause("network_unconfirmed");
    }
    if (!manual && s.networkClicked === turn) {
      if (s.pauseReason === "network_starting" && now < s.pauseUntil) return;
      return pause("network_unconfirmed");
    }
    if (!previous && !manual) {
      if (s.networkRun !== run || (row.hasProgress && row.lastProgressAt > (s.networkClickAt || 0)))
        s.networkAttempts = 0;
      s.networkRun = run;
      // Once quick retries are spent, keep monitoring without rapid model calls.
      if (s.networkAttempts >= 3) return pause("network_check", now + 300000);
      const wait = Math.max([5,30,120][s.networkAttempts || 0], bounded(cfg.delaySeconds, 4, 0, 600));
      return pause("network_wait", now + wait * 1000);
    }
    if (!manual && now < s.pauseUntil && !(quota && s.pauseReason === "quota")) return;
    if (manual) {
      s.networkRun = run;
      s.networkAttempts = 0;
    }
    s.nativePending = { token: randomUUID(), turn, stamp: row.lastEventTime, run, key, quota,
      slow: s.networkAttempts >= 3, attempts: s.networkAttempts || 0, lastClick: s.networkClickAt || 0,
      expires: now + 32000, pid: process.pid };
    return s.nativePending;
  });
  if (!ticket) return false;
  let result = 14, ready = true;
  const route = probe(id);
  if (ticket.slow) {
    // Local reachability alone cannot establish upstream health. Without fresh successful
    // traffic allow a single native trial, then space trials 10, 20, and up to 30 min apart.
    const cooldown = Math.min(1800000, 300000 * 2 ** Math.min(3, ticket.attempts-3));
    ready = route === "healthy" || (["system","listening"].includes(route) && Date.now()-ticket.lastClick >= cooldown);
    if (!ready) result = 16;
  } else if (route === "offline" || route === "unknown") {
    // A known local service is down, or the probe itself failed. Do not touch
    // the desktop. Retry this cheap check without spending a native attempt.
    ready = false;
    result = 15;
  }
  const fresh = ready ? tail(id) : null;
  if (fresh && (quota ? fresh.nativeQuota && fresh.status === "limited" && fresh.quotaLimited :
      fresh.networkError && fresh.networkRecovery && fresh.status === "error" && !fresh.quotaLimited) && fresh.lastTurnId === turn &&
      fresh.lastEventTime === ticket.stamp && !fresh.queued && !fresh.queueUnknown && !fresh.stopPhraseHit &&
      !fresh.approvalRequired && enabled(readConfig(), id, run)) {
    try { result = execute(ticket.token); } catch { result = -1; }
  }
  update(id, s => {
    if (s.nativePending?.token !== ticket.token) return;
    delete s.nativePending;
    const after = Date.now();
    const wait = {10:"network_window",11:"network_busy",12:"network_title",
      13:"network_button",14:"network_changed",15:"network_offline",16:"network_check"}[result];
    if (wait) {
      // These outcomes are guaranteed pre-click. Recheck later without using a retry.
      const later = after + (result === 16 || (ticket.slow && result === 15) ? 300000 :
        result === 11 ? 7000 : result === 15 ? 30000 : 45000);
      if (s.pauseReason === wait && s.pauseTurn === turn) {
        s.pauseUntil = later;
        s.resumeKey = ticket.key;
      } else setPause(s, id, wait, turn, ticket.key, later);
    } else {
      s.networkClicked = turn;
      if (quota) {
        s.networkQuota = turn;
        if (row.proxyRecovered && (!row.quotaResetAt || row.quotaResetAt > after)) {
          s.proxyRetried = true;
          s.lastStopAt = after;
        }
        log("QUOTA_NATIVE_RETRY", id);
      }
      s.networkClickAt = after;
      s.networkAttempts = (s.networkAttempts || 0) + 1;
      setPause(s, id, result === 0 ? "network_starting" : "network_unconfirmed",
        turn, ticket.key, result === 0 ? after + 30000 : 0);
    }
    return null;
  });
  return true;
}

export function observeNetworkResult(id, row, run) {
  if (!row?.lastTurnId || !["running","idle","limited","error","aborted"].includes(row.status)) return;
  update(id, s => {
    if (!enabled(readConfig(), id, run) || !s.networkClicked) return;
    if (s.networkClicked === row.lastTurnId) {
      if (s.pauseReason === "network_starting" && Date.now() >= s.pauseUntil)
        return setPause(s,id,"network_unconfirmed",row.lastTurnId,s.resumeKey);
      return;
    }
    const quota = s.networkQuota === s.networkClicked;
    delete s.networkQuota;
    if (s.pauseTurn === s.networkClicked && s.pauseReason?.startsWith("network_")) clearPause(s);
    delete s.networkClicked;
    if (row.status === "idle") s.networkAttempts = 0;
    log(row.status === "error" ? "NETWORK_FAILED_AGAIN" :
      ["running","idle"].includes(row.status) ? (quota ? "QUOTA_NATIVE_RESUMED" : "NETWORK_RESUMED") : "NETWORK_CHANGED", id);
    return null;
  });
}

function check(s, cfg, id, row, turn, message, source) {
  const t = cfg.threads[id];
  const key = String(t.resumeKey || "");
  const previous = s.pauseReason && s.pauseTurn === turn;
  const manual = !!previous && !!key && key !== (s.resumeKey || "");
  const stop = phrase(cfg, id);
  const until = Number(row.quotaResetAt || 0);
  const reset = Number.isSafeInteger(until) && until >= 1000000000000 ? until : 0;
  const quotaKey = digest(turn + "|" + reset);
  const pause = (reason, when = 0, quota = "") => ({ reason, when, quota, key });
  if (!row.id || !turn || row.lastTurnId !== turn) return { skip: true };
  if (row.status === "aborted") return pause("interrupted");
  if (s.networkClicked === turn || s.nativePending?.turn === turn) return { skip:true };
  if (cfg.recoveryOnly === true) {
    if (row.approvalRequired) return pause("needs_input");
    if (row.quotaLimited && !row.nativeQuota) return pause("quota", reset, quotaKey);
    return { skip:true };
  }
  if (row.status === "error" && row.networkError) return { skip: true };
  // The parent may have exited after handing a command to the CLI and
  // before the result was persisted. Do not blindly replay an uncertain send.
  if (s.pending?.sending && s.pending.turn === turn && s.pending.expires <= Date.now())
    return pause("queue_failed");
  if (row.stopPhraseHit || (stop && message.includes(stop))) return pause("stop_phrase");
  if (limited(s, t)) return pause("max_loops");
  if (row.approvalRequired === true) return pause("needs_input");
  if (row.queued || row.queueUnknown || row.status === "unknown") return { skip: true };
  const hookRunning = source === "hook" && row.status === "running";
  if (row.status === "running" && !hookRunning) return { skip: true };
  if (previous && s.pauseReason === "queue_failed" && !manual) return pause("queue_failed");
  if (row.quotaLimited === true || (previous && s.pauseReason === "quota")) {
    const observed = row.quotaLimited === true && !(previous && s.cliQuota);
    const deadline = Math.max(observed ? reset : 0,
      previous && s.pauseReason === "quota" ? Number(s.pauseUntil || 0) : 0);
    const occurrence = observed ? quotaKey : s.quotaKey;
    if (occurrence && s.recoveredQuota === occurrence) return { skip: true };
    // Re-reading the same rejected turn after an upgrade can reveal a reset
    // timestamp that was once unknown. It is still the same recovery, even
    // when the original (turn | 0) fingerprint differs from the new one.
    if (!previous && s.lastTurnId === turn &&
        (s.recoveredTurn === turn || s.recoveredQuota === digest(turn + "|0"))) return { skip: true };
    // Only a confirmation tied to this exact turn can move a known reset
    // forward. A normal resume key, or one from another turn, cannot.
    const confirmed = manual && t.confirmQuotaTurn === turn && t.confirmQuotaUntil === deadline;
    const early = !deadline || deadline > Date.now();
    const proxy = early && observed && row.proxyRecovered === true;
    if (early && !proxy && !confirmed && (deadline || !manual))
      return pause("quota", deadline, occurrence);
    if (source === "hook" || row.status === "running") return { skip: true };
    return { recover: true, quotaKey: occurrence, manual, key, early, proxy: proxy && !manual };
  }
  if (!hookRunning && (row.status !== "idle" || row.lastEventType !== "task_complete")) return { skip: true };
  // A successful manual retry may leave the previous terminal record visible
  // until Codex writes task_started. Do not re-apply its pause on every poll.
  if (!previous && s.lastTurnId === turn && s.event === digest(message)) return { skip: true };
  if (previous && !manual && ["completed","stalled","needs_input","queue_failed"].includes(s.pauseReason)) {
    return pause(s.pauseReason);
  }
  if (!manual) {
    const label = wording(message);
    if (label === "needs_input" || (label === "completed" && cfg.autoComplete !== false)) return pause(label);
  }
  return { key, manual };
}

// Evaluate hard stops immediately, even during the daemon's grace period.
// Only reserve() advances the repetition counter, once per new observation.
export function observe(id, row, runId) {
  if (!row?.lastTurnId) return false;
  const turn = row.lastTurnId;
  const preview = readConfig();
  if (!enabled(preview, id, runId)) return false;
  const before = readState().sessions[id] || {};
  const reason = check(before, preview, id, row, turn, row.lastAssistantMessage || "", "daemon");
  const newTurn = before.pauseReason && before.pauseTurn !== turn;
  if (reason.reason === before.pauseReason && before.pauseTurn === turn
      && (reason.when || 0) === before.pauseUntil && !before.pending && !reason.manual) return false;
  if (reason.reason || newTurn) {
    update(id, s => {
      const cfg = readConfig();
      if (!enabled(cfg, id, runId)) return;
      const decision = check(s, cfg, id, row, turn, row.lastAssistantMessage || "", "daemon");
      if (decision.reason) return setPause(s, id, decision.reason, turn, decision.key, decision.when, decision.quota);
      if (s.pauseReason && s.pauseTurn !== turn) {
        clearPause(s);
        s.similarity = null;
        s.similarCount = s.stallCount = 0;
        return null;
      }
    });
  }
  return !(reason.reason || reason.skip || (before.lastTurnId === turn && !reason.manual && !reason.recover));
}

export function reserve(id, turn, message, active, source, runId, observed, row) {
  if (!row || !turn || row.lastTurnId !== turn) return null;
  return update(id, s => {
    const cfg = readConfig();
    if (!enabled(cfg, id, runId)) return;
    const gate = check(s, cfg, id, row, turn, message, source);
    if (gate.reason) return setPause(s, id, gate.reason, turn, gate.key, gate.when, gate.quota);
    if (gate.skip) return;
    const event = digest(message);
    const sameTurn = s.lastTurnId === turn;
    const previousBlock = String(s.lastAction || "").startsWith("stop_block");
    const followup = source === "hook" && active && previousBlock && s.event !== event;
    if (s.pending?.sending && s.pending.expires > Date.now()) return;
    if (s.pending && s.pending.expires > Date.now() && s.pending.runId === runId) {
      if (s.pending.sending || source !== "hook" || turn === s.pending.turn) return;
    }
    if (sameTurn && !followup && !gate.manual && !gate.recover) return;
    // Keep a live quota pause until the last evidence check at dispatch.
    // In particular, do not discard a CLI deadline or a one-shot confirmation.
    if (s.pauseReason && (s.pauseTurn !== turn || (!gate.recover && gate.manual))) {
      clearPause(s);
      s.similarity = null;
      s.stallCount = s.similarCount = 0;
    }
    const observation = digest(turn + "|" + event);
    if (!gate.manual && !gate.recover) {
      assessProgress(s, row, observation, message);
      if (s.stallCount >= Math.floor(bounded(cfg.stallLimit, 3, 2, 100))) {
        return setPause(s, id, "stalled", turn, gate.key);
      }
    }
    const { wait, streak } = observed || delay(cfg, s, message.includes("[巡航待机]"));
    const inline = active && previousBlock && sameTurn ? (s.activeBlockStreak || 0) : 0;
    const useRelay = cfg.mode === "queue_relay" || wait > 65 ||
      (cfg.mode !== "stop_block" && inline >= bounded(cfg.maxInlineBlocks, 3, 0, 1000));
    const kind = source === "daemon" ? "daemon" : useRelay ? "relay" : "inline";
    const milliseconds = kind === "daemon" ? 0 : Math.max(kind === "relay" ? 3000 : 0, wait * 1000);
    s.pending = { token: randomUUID(), runId, turn, event, stop: digest(phrase(cfg, id)), kind, streak, inline,
      due: Date.now() + milliseconds, expires: Date.now() + milliseconds + 30000,
      manual: !!gate.manual, resumeKey: gate.key, recover: !!gate.recover, quotaKey: gate.quotaKey || "",
      early: !!gate.early, proxy: !!gate.proxy };
    return s.pending;
  });
}
export function cancel(id, token) {
  update(id, s => {
    if (s.pending?.token !== token) return;
    delete s.pending;
    return null;
  });
}

export async function waitForSlot(id, token) {
  while (true) {
    const p = readState().sessions[id]?.pending;
    if (!p || p.token !== token || p.sending) return false;
    if (!enabled(readConfig(), id, p.runId) || p.expires <= Date.now()) {
      cancel(id, token);
      log("CANCELLED", id);
      return false;
    }
    if (p.due <= Date.now()) return true;
    await sleep(Math.min(500, Math.max(1, p.due - Date.now())));
  }
}

function resolveExe(cfg) {
  if (cfg.codexExe && path.isAbsolute(cfg.codexExe) && fs.existsSync(cfg.codexExe)) return cfg.codexExe;
  if (process.platform !== "win32") return "codex";
  const local = process.env.LOCALAPPDATA || path.join(os.homedir(), "AppData", "Local");
  const root = path.join(local, "OpenAI", "Codex", "bin");
  try {
    const bins = fs.readdirSync(root).map(d => path.join(root, d, "codex.exe"))
      .filter(exe => fs.existsSync(exe)).sort((a, b) => fs.statSync(b).mtimeMs - fs.statSync(a).mtimeMs);
    if (bins.length) return bins[0];
  } catch {}
  return "codex.exe";
}

function success(s, p, receipt) {
  clearPause(s);
  // An immediately rejected retry can have a new Codex turn ID. Never
  // repeatedly retry it based on the very same proxy traffic.
  if (p.early) s.proxyRetried = true;
  else delete s.proxyRetried;
  s.resumeKey = p.resumeKey;
  if (p.recover) {
    s.similarity = null;
    s.stallCount = s.similarCount = 0;
    s.recoveredQuota = p.quotaKey;
    s.recoveredTurn = p.turn;
  }
  s.count = Number(s.count || 0) + 1;
  s.lastStopAt = Date.now();
  if (receipt) s.queueTicket = { ...receipt, turn:p.turn, acceptedAt:s.lastStopAt };
  else delete s.queueTicket;
  delete s.queueWake;
  s.lastTurnId = p.turn;
  s.event = p.event;
  s.fastStreak = p.streak;
  s.activeBlockStreak = p.kind === "inline" ? p.inline + 1 : 0;
  s.lastAction = p.kind === "inline" ? "stop_block" : p.kind === "relay" ? "queue_relay" : "queue_sent";
  delete s.retryAt;
  delete s.retryTurn;
  delete s.pending;
}

function cliQuota(stderr, stdout) {
  for (const text of [stderr, stdout]) {
    if (!text) continue;
    for (const line of String(text).split(/\r?\n/u)) {
      try {
        const body = JSON.parse(line);
        const err = body?.error || body;
        if (![err?.type, err?.code, err?.codex_error_info].some(x =>
          ["usage_limit_reached", "usage_limit_exceeded", "spend_limit_reached", "gatewaySpendLimitExceeded"].includes(x))) continue;
        const epoch = Number(err.resets_at || err.reset_at || 0);
        return Number.isSafeInteger(epoch) && epoch >= 1000000000 ? (epoch < 1e12 ? epoch * 1000 : epoch) : 0;
      } catch {}
    }
  }
  return null;
}

export function dispatch(id, token, kind) {
  // Re-read local evidence after the wait. A newer user turn, abort, queued
  // message or failure to inspect the session cancels this reservation.
  const row = tail(id);
  const job = update(id, s => {
    const p = s.pending;
    if (!p || p.token !== token || p.kind !== kind || p.sending || p.due > Date.now()) return;
    const cfg = readConfig();
    if (!enabled(cfg, id, p.runId) || cfg.recoveryOnly === true || p.expires <= Date.now() || digest(phrase(cfg, id)) !== p.stop
        || !row || row.lastTurnId !== p.turn || String(cfg.threads[id].resumeKey || "") !== p.resumeKey) {
      delete s.pending;
      return null;
    }
    const gate = check(s, cfg, id, row, p.turn, row.lastAssistantMessage || "", kind === "inline" ? "hook" : "daemon");
    const bypass = p.manual && !row.approvalRequired && ["completed","needs_input","stalled"].includes(gate.reason);
    if (gate.reason && !bypass)
      return setPause(s, id, gate.reason, p.turn, gate.key, gate.when, gate.quota);
    if (gate.skip || !!gate.recover !== p.recover || (p.recover && gate.quotaKey !== p.quotaKey)) {
      delete s.pending;
      return null;
    }
    const t = cfg.threads[id];
    const custom = !t.useDefaultPrompt && String(t.prompt || "").trim();
    const prompt = custom || String(cfg.defaultPrompt || "").trim();
    if (!prompt) return setPause(s, id, "queue_failed", p.turn, p.resumeKey);
    if (kind === "inline") success(s, p);
    else { p.sending = true; p.expires = Date.now() + 90000; }
    return { prompt, cfg, runId: p.runId,
      proxy: gate.proxy, confirmed: gate.manual && gate.recover, reset: gate.recover, manual: gate.manual };
  });
  if (!job) return null;
  if (kind === "inline") {
    log("BLOCK_CONTINUE", id);
    return { decision: "block", reason: job.prompt };
  }
  const exe = resolveExe(job.cfg);
  const args = ["queue", "--thread", id];
  if (job.prompt.startsWith("-")) args.push("--message=" + job.prompt);
  else args.push("--message", job.prompt);
  args.push("--resume");
  const live = readConfig();
  if (!enabled(live, id, job.runId) || live.recoveryOnly === true) { cancel(id, token); return null; }
  const sentAt = Date.now();
  const res = spawnSync(exe, args, { windowsHide: true, timeout: 60000, encoding: "utf8",
    stdio: ["ignore", "pipe", "pipe"], maxBuffer: 1024 * 1024 });
  const ok = res.status === 0 && !res.error;
  update(id, s => {
    const p = s.pending;
    if (!p || p.token !== token) return;
    if (ok) success(s, p, { sentAt, digest:digest(job.prompt) });
    else {
      delete s.pending;
      const until = cliQuota(res.stderr, res.stdout);
      // A failed or ambiguous call never consumes a round or retries on a timer.
      if (until !== null) {
        const next = until > Date.now() ? until : 0;
        const result = setPause(s, id, "quota", p.turn, p.resumeKey, next, digest(p.turn + "|cli|" + next));
        s.cliQuota = true;
        return result;
      }
      return setPause(s, id, "queue_failed", p.turn, p.resumeKey);
    }
    return null;
  });
  log(ok ? "QUEUE_CONTINUE" : "QUEUE_FAILED", id, "code=" + (res.error?.code || res.status) +
      (job.proxy ? " recovery=proxy" : job.confirmed ? " recovery=confirmed" :
        job.reset ? " recovery=reset" : job.manual ? " recovery=manual" : ""));
  return null;
}

if (process.argv[1] && path.resolve(process.argv[1]) === relayFile) {
  const [id, token] = process.argv.slice(2);
  try {
    if (id && token && await waitForSlot(id, token)) dispatch(id, token, "relay");
  } catch { log("RELAY_ERROR", id); process.exitCode = 1; }
}

import fs from "node:fs";
import path from "node:path";
import { spawnSync } from "node:child_process";
import {
  atomicJSON, delay, dispatch, hooks, python, locked, log, pidFile, readConfig,
  readPid, readState, reserve, observe, processAlive, recoverNetwork, observeNetworkResult, observeQueue, wakeQueued,
} from "./ralph-queue-relay.mjs";

const helper = path.join(hooks, "ralph-helper.py");
const idle = new Map();
const startedAt = Date.now();
let activeRun;
let lastFailure = 0;
let lastHealth = 0;
let healthCode = "";
let failures = 0;
let stage = "startup";
const healthFile = path.join(hooks, "ralph-health.json");

function health(code) {
  const now = Date.now();
  if (code === healthCode && now - lastHealth < 15000) return;
  try {
    if (readPid()?.pid !== process.pid) return;
    atomicJSON(healthFile, {pid:process.pid, at:now, code, failures});
    healthCode = code;
    lastHealth = now;
  } catch { /* Status reporting must not interrupt monitoring. */ }
}

const parentArg = process.argv.indexOf("--parent-pid", 2);
const parentPid = parentArg < 0 ? 0 : Number(process.argv[parentArg + 1]);
const desktop = process.env.CODEX_PILOT_DESKTOP;
function nativeContinue(token) {
  if (!parentPid || !desktop || !path.isAbsolute(desktop)) return 10;
  const result = spawnSync(desktop, ["--native-continue", token],
    { windowsHide:true, stdio:"ignore", timeout:18000 });
  return result.error || result.status == null ? -1 : result.status;
}
if (parentArg >= 0 && (parentPid !== process.ppid || !processAlive(parentPid))) process.exit(1);

function claim() {
  return locked(() => {
    const owner = readPid();
    if (owner?.pid !== process.pid && processAlive(owner?.pid, true)) return false;
    atomicJSON(pidFile, { pid: process.pid, parentPid, startedAt: new Date().toISOString() });
    return true;
  });
}

function stop() {
  try {
    locked(() => { if (readPid()?.pid === process.pid) fs.unlinkSync(pidFile); });
  } catch {}
  log("DAEMON_STOPPED");
  process.exit(0);
}

// Cache only the selected snapshot in memory. Re-stat every tick, and refresh
// periodically even on a quiet disk. Dispatch still performs a fresh tail read.
const home = path.dirname(hooks);
let cached = null, nextTrial = 0;
function signature(files) {
  try {
    const db = fs.readdirSync(home).filter(n => /^(?:state|queue)_\d+\.sqlite(?:-wal)?$/.test(n))
      .sort().map(n => path.join(home,n));
    return [path.join(home,"ralph-loop-config.json"), path.join(home,"pilot-settings.json"),
      path.join(hooks,"ralph-state.json"), ...db, ...files].map(file => {
      if (!file) return "";
      const f = fs.statSync(file,{throwIfNoEntry:false,bigint:true});
      return f ? file+"|"+f.size+"|"+f.mtimeNs : "-";
    }).join("\n");
  } catch { return ""; }
}
function snapshot() {
  const now = Date.now();
  if (cached && now >= cached.at && now - cached.at < cached.ttl && cached.key &&
      signature(cached.files) === cached.key) return cached.rows;
  const before = signature([]);
  const res = spawnSync(python, ["-I", "-B", helper, "watch", "--track"], {
    windowsHide: true, encoding: "utf8", timeout: 15000, maxBuffer: 8 * 1024 * 1024,
  });
  if (res.status !== 0 || !res.stdout) {
    stage = res.error?.code === "ETIMEDOUT" ? "timeout" :
      res.error?.code === "ENOENT" ? "python" : "inventory";
    throw new Error("Helper unavailable");
  }
  stage = "format";
  const rows = JSON.parse(res.stdout).threads;
  if (!Array.isArray(rows)) throw new Error("Invalid snapshot");
  const files = rows.map(r=>r.watchFile);
  const ttl = rows.some(r=>r.quotaLimited || r.queueUnknown || r.status === "unknown") ? 9000 : 30000;
  const key = signature(files);
  // A write between reading a rollout and computing the fingerprint must not
  // freeze a stale snapshot for the next 30 seconds.
  const stable = files.every(file => file && fs.statSync(file,{throwIfNoEntry:false})?.mtimeMs < now);
  cached = rows.length > 0 && stable && before && before === signature([]) ?
    { rows, at:now, ttl, key, files } : null;
  return rows;
}

function tick() {
  stage = "owner";
  if (readPid()?.pid !== process.pid || (parentPid && !processAlive(parentPid))) return stop();
  const cfg = readConfig();
  if (cfg?.enabled !== true) {
    idle.clear();
    // The desktop app waits for a PID before enabling the first run.
    if (activeRun !== undefined || Date.now() - startedAt > 15000) stop();
    return;
  }
  const run = cfg.runId || "";
  if ((cfg.ownerPid ?? 0) !== parentPid || (parentPid && !run)) return stop();
  if (activeRun !== undefined && activeRun !== run) return stop();
  if (activeRun === undefined && parentPid) {
    const registered = locked(() => {
      const pid = readPid();
      if (pid?.pid !== process.pid || pid.parentPid !== parentPid) return false;
      atomicJSON(pidFile, { ...pid, runId: run });
      return true;
    });
    if (!registered) return stop();
  }
  activeRun = run;
  const ids = Object.keys(cfg.threads || {}).filter(id => cfg.threads[id]?.enabled === true);
  const selected = new Set(ids);
  for (const id of idle.keys()) if (!selected.has(id)) idle.delete(id);
  if (!ids.length) return;
  stage = "inventory";
  const byId = new Map(snapshot().map(row => [row.id, row]));
  stage = "state";
  const state = readState();
  stage = "queue";
  for (const id of ids) {
    const row = byId.get(id);
    const turn = row?.lastTurnId;
    const s = state.sessions[id] || {};
    const nowMs = Date.now();
    const receipt = s.queueTicket;
    if (row?.queueLegacy || s.queuePending?.expires <= nowMs ||
        (s.queueWake && s.queueWake.turn !== turn) || (receipt && (receipt.turn !== turn ||
        (!receipt.key && row?.queueOwned) || (!receipt.warned && nowMs - receipt.acceptedAt >= 45000))))
      observeQueue(id, row, run);
    const check = cfg.threads[id].pauseRequest;
    if (row && (row.status === "running" || row.status === "aborted") &&
        check?.run === run && check.turn === turn && check.until > nowMs &&
        check.key !== s.queueWake?.checkId && wakeQueued(id, row, run, nativeContinue)) {
      idle.delete(id);
      cached = null;
      break;
    }
    if (row && (row.queued || row.status === "aborted")) {
      idle.delete(id);
      const visit = row.queueOwned && !cfg.recoveryOnly && row.networkRecovery && nowMs - row.queueSince >= 12000 &&
        (s.queueWake?.key !== row.queueKey || (!s.queueWake.done && s.queueWake.nextAt <= nowMs));
      const request = row.status === "aborted" && cfg.threads[id].resumeInterruptedTurn === turn &&
        cfg.threads[id].resumeKey !== s.resumeKey && cfg.threads[id].resumeUntil > nowMs;
      if ((visit || request) &&
          wakeQueued(id, row, run, nativeContinue)) {
        cached = null;
        break;
      }
      // Keep the existing interruption visible. An enqueued final allowed
      // round must not be masked by the max-loops stop for the following one.
      if (row.status === "aborted" || row.approvalRequired || row.stopPhraseHit) observe(id, row, run);
      continue;
    }
    if (s.networkClicked && s.networkClicked !== turn) observeNetworkResult(id, row, run);
    if (row?.quotaLimited && s.networkClicked === turn && !row.nativeQuota) {
      // Never let a mode switch or expired proxy evidence turn an ambiguous
      // native click into a second retry through the message queue.
      if (s.pauseReason === "network_starting" && Date.now() >= s.pauseUntil)
        observeNetworkResult(id, row, run);
      idle.delete(id);
      continue;
    }
    if ((row?.networkError && row.status === "error") || (cfg.recoveryOnly && row?.nativeQuota)) {
      idle.delete(id);
      const slow = s.networkAttempts >= 3 && s.networkRun === run;
      const same = s.pauseTurn === turn && s.networkRun === run &&
        (cfg.threads[id].resumeKey || "") === (s.resumeKey || "");
      if (same && s.pauseReason?.startsWith("network_") &&
          (s.pauseUntil > Date.now() || s.pauseReason === "network_unconfirmed")) continue;
      if (slow && Date.now() < nextTrial && same) continue;
      if (recoverNetwork(id, row, run, nativeContinue)) {
        if (slow) nextTrial = Date.now()+20000;
        cached = null;
        break;
      }
      continue;
    }
    if (cfg.recoveryOnly && row && !s.pauseReason && !s.pending &&
        (row.status === "idle" || row.status === "running") && !row.approvalRequired && !row.quotaLimited) {
      idle.delete(id);
      continue;
    }
    // The same decision rules govern the native hook and the fallback daemon.
    if (!row || !observe(id, row, run)
        || (s.pending?.runId === run && s.pending.expires > Date.now())) {
      idle.delete(id);
      continue;
    }

    const now = Date.now();
    const info = delay(cfg, s, row.standby === true);
    info.wait = Math.max(5, info.wait);
    const prior = idle.get(id);
    if (!prior || prior.turn !== turn || prior.wait !== info.wait) {
      idle.set(id, { turn, since: now, ...info });
      continue;
    }
    if (now - prior.since < prior.wait * 1000) continue;
    idle.delete(id);
    const plan = reserve(id, turn, row.lastAssistantMessage || "", false, "daemon", run, prior, row);
    if (plan) {
      dispatch(id, plan.token, "daemon");
      cached = null;
      // A slow command can invalidate the rest of this snapshot.
      break;
    }
  }
}

if (!claim()) process.exit(0);
log("DAEMON_STARTED");
process.on("SIGTERM", stop);
process.on("SIGINT", stop);
if (parentPid) setInterval(() => {
  if (!processAlive(parentPid)) stop();
  else if (activeRun === undefined && readConfig()?.enabled === true) poll();
}, 500);
function poll() {
  try {
    tick();
    if (failures > 0) log("DAEMON_CHECK_RECOVERED");
    failures = 0;
    health("ok");
  }
  catch {
    idle.clear();
    cached = null;
    failures++;
    health(stage);
    if (Date.now() - lastFailure > 30000) {
      log("DAEMON_CHECK_FAILED", "", "stage=" + stage);
      lastFailure = Date.now();
    }
  }
}
poll();
setInterval(poll, 3000);

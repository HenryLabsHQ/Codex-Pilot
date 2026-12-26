import fs from "node:fs";
import path from "node:path";
import { spawnSync } from "node:child_process";
import {
  atomicJSON, delay, dispatch, hooks, locked, log, pidFile, readConfig,
  readPid, readState, reserve, observe, processAlive,
} from "./ralph-queue-relay.mjs";

const helper = path.join(hooks, "ralph-helper.py");
const idle = new Map();
const startedAt = Date.now();
let activeRun;
let lastFailure = 0;

const parentArg = process.argv.indexOf("--parent-pid", 2);
const parentPid = parentArg < 0 ? 0 : Number(process.argv[parentArg + 1]);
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

function snapshot() {
  const res = spawnSync("python", [helper, "watch"], {
    windowsHide: true, encoding: "utf8", timeout: 15000, maxBuffer: 8 * 1024 * 1024,
  });
  if (res.status !== 0 || !res.stdout) throw new Error("Helper unavailable");
  const rows = JSON.parse(res.stdout).threads;
  if (!Array.isArray(rows)) throw new Error("Invalid snapshot");
  return rows;
}

function tick() {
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
  const byId = new Map(snapshot().map(row => [row.id, row]));
  const state = readState();
  for (const id of ids) {
    const row = byId.get(id);
    const turn = row?.lastTurnId;
    const s = state.sessions[id] || {};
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
  try { tick(); }
  catch {
    idle.clear();
    if (Date.now() - lastFailure > 30000) {
      log("DAEMON_CHECK_FAILED");
      lastFailure = Date.now();
    }
  }
}
poll();
setInterval(poll, 3000);

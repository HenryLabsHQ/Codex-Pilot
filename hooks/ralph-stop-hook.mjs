import { spawn } from "node:child_process";
import { cancel, dispatch, enabled, log, readConfig, relayFile, reserve, tail, waitForSlot } from "./ralph-queue-relay.mjs";

async function main() {
  const chunks = [];
  for await (const chunk of process.stdin) chunks.push(chunk);
  const raw = Buffer.concat(chunks).toString("utf8").replace(/^\uFEFF/, "").trim();
  const payload = JSON.parse(raw || "{}");
  const id = String(payload?.session_id || "").trim();
  const cfg = readConfig();
  if (!enabled(cfg, id) || cfg.recoveryOnly === true) return null;
  const row = tail(id);
  if (!row) return null;
  const turn = String(payload.turn_id || row.lastTurnId || "");
  const message = String(payload.last_assistant_message || row.lastAssistantMessage || "");
  const plan = reserve(id, turn, message, !!payload.stop_hook_active, "hook", cfg.runId || "", null, row);
  if (!plan) return null;
  if (plan.kind === "inline") {
    if (await waitForSlot(id, plan.token)) return dispatch(id, plan.token, "inline");
    return null;
  }

  // Keep prompts out of relay arguments. The new process reloads the current
  // settings and can only dispatch the already-reserved token.
  try {
    const child = spawn(process.execPath, [relayFile, id, plan.token], {
      detached: true, stdio: "ignore", windowsHide: true,
    });
    await new Promise((resolve, reject) => {
      child.once("spawn", resolve);
      child.once("error", reject);
    });
    child.unref();
    log("RELAY_WAIT", id);
  } catch {
    cancel(id, plan.token);
    log("RELAY_START_FAILED", id);
  }
  return null;
}

let result;
try { result = await main(); }
catch { log("HOOK_ERROR"); }
process.stdout.write(JSON.stringify(result || {}) + "\n");

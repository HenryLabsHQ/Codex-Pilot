"""Read-only Codex inventory. Only our private, disposable offset index is written."""
import hashlib
import json
import os
import re
import sqlite3
import sys
import tempfile
import time
from contextlib import closing
from datetime import datetime
from pathlib import Path

CODEX_HOME = Path(__file__).resolve().parent.parent
INDEX_FILE = CODEX_HOME / "session_index.jsonl"
CONFIG_FILE = CODEX_HOME / "ralph-loop-config.json"
STATE_FILE = CODEX_HOME / "hooks" / "ralph-state.json"
CACHE_FILE = CODEX_HOME / "hooks" / ".ralph-tail-cache-v1.json"
# Old indexes can point at an empty limits record instead of the useful one.
INDEX_REVISION = 4
MAX_SCAN = 8 * 1024 * 1024
MAX_LINE = 2 * 1024 * 1024
TOKEN_FIELDS = {"total_tokens": "totalTokens", "input_tokens": "inputTokens",
                "cached_input_tokens": "cachedInputTokens", "output_tokens": "outputTokens",
                "reasoning_output_tokens": "reasoningOutputTokens"}


def database(prefix):
    choices = []
    for item in CODEX_HOME.glob(prefix + "_*.sqlite"):
        version = item.stem[len(prefix) + 1:]
        if version.isdigit() and item.is_file():
            choices.append((int(version), item))
    return max(choices)[1] if choices else None


def connect_readonly(file):
    return sqlite3.connect(file.as_uri() + "?mode=ro", uri=True, timeout=2)


def read_json(file):
    try:
        with file.open(encoding="utf-8-sig") as stream:
            data = json.load(stream)
            return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


def load_index_names():
    names = {}
    try:
        with INDEX_FILE.open(encoding="utf-8-sig") as stream:
            for line in stream:
                try:
                    obj = json.loads(line)
                    if isinstance(obj, dict) and obj.get("id") and obj.get("thread_name"):
                        names[obj["id"]] = obj["thread_name"]
                except ValueError:
                    continue
    except (OSError, UnicodeError):
        pass
    return names


def turn_id(payload):
    attr = payload.get("turn_attribution")
    attr = attr if isinstance(attr, dict) else {}
    return str(payload.get("turn_id") or payload.get("root_turn_id")
               or attr.get("turn_id") or attr.get("root_turn_id") or "")


def as_dict(value):
    return value if isinstance(value, dict) else {}


def count(value):
    return value if type(value) is int and 0 <= value <= 2**63 - 1 else None


def epoch_ms(value):
    try:
        if isinstance(value, str) and not value.isdecimal():
            t = datetime.fromisoformat(value.replace("Z", "+00:00"))
            if t.tzinfo is None:
                return 0
            value = t.timestamp()
        if isinstance(value, bool):
            return 0
        value = int(value) if isinstance(value, str) else value
        n = int(value if value >= 100_000_000_000 else value * 1000)
        return n if 0 < n < 253402300800000 else 0
    except (ValueError, OverflowError, TypeError, OSError):
        return 0


def tokens(snapshot):
    # Cached input and reasoning output are subsets, not additional charges.
    result = {name: count(snapshot.get(key)) for key, name in TOKEN_FIELDS.items()}
    if result["totalTokens"] is None and None not in (result["inputTokens"], result["outputTokens"]):
        result["totalTokens"] = count(result["inputTokens"] + result["outputTokens"])
    return result


def exhausted_reset(rates):
    exhausted = []
    for key in ("primary", "secondary"):
        window = as_dict(rates.get(key))
        pct = window.get("used_percent")
        if type(pct) in (float, int) and pct >= 100:
            exhausted.append(epoch_ms(window.get("resets_at")))
    # If both windows are exhausted, neither can be ignored.
    return max(exhausted) if exhausted and all(exhausted) else 0


MONTHS = "jan feb mar apr may jun jul aug sep oct nov dec".split()
RETRY_CLOCK = re.compile(
    r"\btry again at\s+(?:(?P<mon>[a-z]{3})\s+(?P<day>\d{1,2})(?:st|nd|rd|th)?,"
    r"\s+(?P<year>\d{4})\s+)?(?P<hour>\d{1,2}):(?P<minute>\d{2})\s*(?P<ampm>am|pm)\b"
    r"[.。!！]?\s*$", re.I)
RETRY_CLOCK_ZH = re.compile(
    r"(?:请(?:在|于)|可(?:在|于)|重试时间[：:])\s*(?P<hour>\d{1,2})[:：](?P<minute>\d{2})"
    r"\s*(?:之?后)?\s*(?:再试|重试|再次尝试)")


def message_reset(messages, observed_at, window_reset=0):
    """Decode Codex's local clock on the error date, never on the polling date.

    The client drops seconds in the displayed retry time. Use precise telemetry
    for that minute when present, otherwise wait until the minute has ended.
    Only call this for an actual quota error, never ordinary conversation text.
    """
    if not observed_at:
        return 0
    candidates = set()
    for message in messages:
        for pattern in (RETRY_CLOCK, RETRY_CLOCK_ZH):
            for match in pattern.finditer(message[-1024:]):
                try:
                    fields = match.groupdict()
                    event = datetime.fromtimestamp(observed_at / 1000)
                    year, month, day = event.year, event.month, event.day
                    if fields.get("mon"):
                        year, day = int(fields["year"]), int(fields["day"])
                        month = MONTHS.index(fields["mon"].lower()) + 1
                    hour, minute = int(fields["hour"]), int(fields["minute"])
                    if fields.get("ampm"):
                        if not 1 <= hour <= 12:
                            continue
                        hour = hour % 12 + (12 if fields["ampm"].lower() == "pm" else 0)
                    local = datetime(year, month, day, hour, minute)
                    # Skip nonexistent clock times. In a repeated hour, wait for
                    # the later occurrence to avoid a premature retry.
                    stamps = [int(local.replace(fold=fold).timestamp()) for fold in (0, 1)]
                    start = max(s for s in stamps if datetime.fromtimestamp(s) == local) * 1000
                    end = start + 60000
                    if observed_at < end <= observed_at + 366 * 86400000:
                        candidates.add(window_reset if max(observed_at, start) <= window_reset < end else end)
                except (ValueError, OSError, OverflowError):
                    continue
    return next(iter(candidates)) if len(candidates) == 1 else 0


def quota_error(payload, stamp, window_reset=0):
    """Only explicit errors qualify. A 429, a chat message or a full gauge alone does not."""
    parts = [payload]
    codes, messages, resets = [], [], []
    observed_at = epoch_ms(stamp)
    for part in parts:
        for key in ("code", "type", "error_code", "codex_error_info", "codexErrorInfo", "error", "details", "data"):
            value = part.get(key)
            if isinstance(value, dict) and len(parts) < 12:
                parts.append(value)
                if key in ("codex_error_info", "codexErrorInfo"):
                    codes.extend(value.keys())
                    parts.extend(v for v in list(value.values())[:2] if isinstance(v, dict))
            elif isinstance(value, str):
                codes.append(value)
        if isinstance(part.get("message"), str):
            text = part["message"].strip()
            messages.append(text)
            # Some CLI releases wrap the provider error as a JSON string.
            if len(parts) < 12 and text.startswith("{") and len(text) < 65536:
                try:
                    parts.append(as_dict(json.loads(text)))
                except (ValueError, RecursionError):
                    pass
        for key in ("resets_at", "reset_at", "resetsAt", "resetAt", "reset_at_ms", "resets_at_ms"):
            resets.append(epoch_ms(part.get(key)))
        seconds = count(part.get("resets_in_seconds"))
        if observed_at and seconds and seconds <= 366 * 86400:
            resets.append(observed_at + seconds * 1000)
        resets.append(exhausted_reset(as_dict(part.get("rate_limits"))))
    normalized = {re.sub("[_-]", "", s.lower()) for s in codes}
    known = normalized & {"usagelimitexceeded", "usagelimitreached", "usagelimit", "quotaexceeded",
                          "insufficientquota", "usagequotaexceeded", "creditsexhausted", "creditbalanceexhausted"}
    if known or any(re.search(r"\b(?:you(?:['’]ve| have) hit your usage limit|usage limit (?:reached|exceeded)|"
                              r"exceeded your current quota)\b|(?:已达到|已超出)(?:你的|您的)?(?:用量|使用量|使用)上限",
                              m, re.I) for m in messages):
        # A proxy may report a pool reset earlier than the last individual
        # account's window. The error describes the rejected request itself.
        return "usage_limit", max(resets, default=0) or message_reset(messages, observed_at, window_reset)
    return "", 0


def transient_error(payload):
    """Classify only terminal provider errors. A chat mentioning 503 is never evidence."""
    err = payload.get("error")
    body = as_dict(err) or payload
    info = body.get("codex_error_info") or body.get("codexErrorInfo") or body.get("code")
    details = next(iter(info.values()), None) if isinstance(info, dict) else None
    tag = next(iter(info), "") if isinstance(info, dict) else info
    kind = re.sub(r"[_-]", "", str(tag or "").lower())
    message = str(body.get("message") or (err if isinstance(err, str) else ""))[:4096]
    status = 0
    for obj in (as_dict(details), body, payload):
        raw = obj.get("http_status_code") or obj.get("httpStatusCode") or obj.get("status_code")
        if re.fullmatch("[1-5][0-9]{2}", str(raw)):
            status = int(raw)
            break
    if not status:
        match = re.search(r"\b(?:unexpected status|http(?: status)?|status code)[: ]+([1-5]\d\d)\b", message, re.I)
        if match:
            status = int(match.group(1))
    network = {"httpconnectionfailed", "responsestreamconnectionfailed", "responsestreamdisconnected",
               "responsetoomanyfailedattempts", "serveroverloaded", "internalservererror",
               "econnreset", "etimedout", "econnrefused", "epipe", "enetunreach", "eaiagain"}
    allowed = not kind or kind in network or kind in ("other", "servererror", "serviceunavailable")
    # Never retry auth, quota, policy, cancellation or malformed requests as network failures.
    denied = re.search(r"\b(?:unauthorized|forbidden|quota|rate limit|usage limit|billing|invalid api key|"
                       r"cancelled|canceled|aborted|permission denied|context window|approval required)\b"
                       r"|额度|使用上限|权限不足|已取消|手动停止|需要审批", message, re.I)
    if not allowed or denied or body.get("retryable") is False:
        return False, status
    if status:
        return status in (408, 500, 502, 503, 504, 520, 521, 522, 523, 524), status
    return (kind in network or bool(re.search(
        r"\b(?:stream disconnected before completion|error sending request for url|connection (?:was )?"
        r"(?:reset|closed|refused|timed out)|request timed out|network is unreachable|dns error|"
        r"econnreset|etimedout|broken pipe|service unavailable|gateway timeout|server overloaded)\b"
        r"|网络(?:连接)?(?:中断|超时|异常)|连接(?:超时|已重置)|代理或网络有关", message, re.I))), 0


def progress(payload):
    kind = payload.get("type")
    item = as_dict(payload.get("item")) if kind == "item_completed" else payload
    key = str(item.get("type", "")).replace("_", "").lower()
    if key not in {"commandexecution", "filechange", "mcptoolcall", "websearch", "imageview",
                   "functioncalloutput", "customtoolcalloutput", "execcommandend", "patchapplyend",
                   "mcptoolcallend", "websearchend", "dynamictoolcalloutput"}:
        return False
    if item.get("success") is False or item.get("error") or item.get("exit_code") not in (None, 0):
        return False
    if str(item.get("status") or "").lower() in ("failed", "declined", "cancelled", "canceled", "error", "in_progress"):
        return False
    if key.endswith("output"):
        output = item.get("output")
        if not output or as_dict(output).get("error") or as_dict(output).get("success") is False:
            return False
        if isinstance(output, str) and re.search(r'^(?:error:|failed:)|"exit_code"\s*:\s*[1-9]', output[:512], re.I):
            return False
    return True


def empty_turn():
    return dict(status="unknown", lastTurnId="", lastEventType="", lastEventTime="",
                lastActivityAt=0, sleepUntil=0, networkError=False, errorStatus=0,
                lastAssistantMessage="", stopPhraseHit=False, standby=False, messageDigest="",
                hasProgress=False, lastProgressAt=0, approvalRequired=False,
                quotaLimited=False, quotaReason="", quotaResetAt=0)


def summarize(records, phrase):
    result = dict(empty_turn(), **tokens({}), lastTokens=None)
    offsets = {}
    window_reset = 0
    current = ""
    sleeping = None
    for pos, obj in records:
        payload = as_dict(obj.get("payload"))
        kind = payload.get("type")
        if not isinstance(kind, str):
            continue
        tid = turn_id(payload)
        stamp = str(obj.get("timestamp") or "")
        if result["status"] == "running" and (not tid or not current or tid == current):
            at = epoch_ms(stamp)
            if at and at >= result["lastActivityAt"] and kind not in ("token_count", "turn_context"):
                result["lastActivityAt"] = at
                offsets["activity"] = pos
            if kind == "function_call" and payload.get("name") in ("sleep", "clock.sleep", "clock__sleep"):
                args = payload.get("arguments")
                try:
                    if isinstance(args, str) and len(args) < 4096:
                        args = json.loads(args)
                    ms = count(as_dict(args).get("duration_ms"))
                    if at and ms and ms <= 43200000:
                        sleeping = payload.get("call_id") or ""
                        result["sleepUntil"] = at + ms
                        offsets["sleep"] = pos
                except (ValueError, RecursionError):
                    pass
            elif sleeping is not None and (
                    (kind == "function_call_output" and (payload.get("call_id") or "") == sleeping)
                    or kind in ("user_message", "agent_message")):
                sleeping = None
                result["sleepUntil"] = 0
                offsets.pop("sleep", None)
        if kind == "token_count":
            info = as_dict(payload.get("info"))
            cumulative = tokens(as_dict(info.get("total_token_usage")))
            if cumulative["totalTokens"] is not None:
                result.update(cumulative)
                offsets["usage"] = pos
            last = tokens(as_dict(info.get("last_token_usage")))["totalTokens"]
            if last is not None:
                result["lastTokens"] = last
                offsets["delta"] = pos
            rates = as_dict(payload.get("rate_limits"))
            # A final token_count often has primary=null and secondary=null.
            # Keep the previous usable record for this turn, including its
            # offset for incremental reads. A real non-full sample supersedes it.
            if (not tid or not current or tid == current) and any(
                    type(as_dict(rates.get(k)).get("used_percent")) in (int, float)
                    for k in ("primary", "secondary")):
                window_reset = exhausted_reset(rates)
                offsets["limits"] = pos
                if result["quotaLimited"] and not result["quotaResetAt"]:
                    result["quotaResetAt"] = window_reset
            continue
        user = kind == "user_message" or kind == "message" and payload.get("role") == "user"
        if kind == "task_started" or (user and result["status"] != "running"):
            current = tid
            result.update(empty_turn())
            sleeping = None
            result.update(status="running", lastTurnId=tid, lastEventTime=stamp, lastEventType=kind,
                          lastActivityAt=epoch_ms(stamp))
            offsets = {k: v for k, v in offsets.items() if k in ("usage", "delta")}
            offsets["start"] = pos
            window_reset = 0
            continue
        if current and tid and current != tid:
            continue
        if result["status"] == "aborted":
            continue
        if not current and tid:
            current = tid
        if kind == "turn_aborted":
            result.update(status="aborted", lastTurnId=current, lastEventTime=stamp, lastEventType=kind,
                          quotaLimited=False, quotaReason="", quotaResetAt=0, approvalRequired=False,
                          lastAssistantMessage="", messageDigest="", stopPhraseHit=False, standby=False,
                          networkError=False, errorStatus=0)
            offsets["terminal"] = pos
        elif kind in ("error", "turn_failed", "task_failed", "usage_limit_reached", "usage_limit_exceeded") or (
                kind == "task_complete" and (payload.get("error") or payload.get("status") == "failed")):
            reason, reset = quota_error(payload, stamp, window_reset)
            transient, status = transient_error(payload) if not reason else (False, 0)
            # An intermediate stream error may still be retried by Codex itself.
            terminal = kind in ("task_complete", "turn_failed", "task_failed")
            final = str(payload.get("last_agent_message") or payload.get("last_assistant_message") or "")
            result.update(status="limited" if reason else "error", lastTurnId=current, lastEventTime=stamp,
                          lastEventType=kind, quotaLimited=bool(reason), quotaReason=reason,
                          quotaResetAt=(reset or window_reset) if reason else 0,
                          networkError=terminal and transient and not payload.get("will_retry"), errorStatus=status,
                          lastAssistantMessage="", messageDigest="", stopPhraseHit=bool(phrase and phrase in final), standby=False)
            offsets["terminal"] = pos
        elif kind == "task_complete" and tid and result["status"] not in ("limited", "error"):
            message = str(payload.get("last_agent_message") or payload.get("last_assistant_message") or "")
            snippet = message if len(message) <= 3000 else message[:1499] + "…" + message[-1500:]
            result.update(status="idle", lastTurnId=tid, lastEventTime=stamp, lastEventType=kind,
                          lastAssistantMessage=snippet, stopPhraseHit=bool(phrase and phrase in message),
                          standby="[巡航待机]" in message, approvalRequired=False,
                          messageDigest=hashlib.sha256(message.encode("utf-8", "replace")).hexdigest() if message else "")
            offsets["terminal"] = pos
        elif result["status"] in ("running", "unknown"):
            if kind in ("exec_approval_request", "apply_patch_approval_request", "request_user_input",
                        "request_permissions", "approval_request"):
                result["approvalRequired"] = True
                offsets["approval"] = pos
            else:
                advanced = progress(payload)
                if advanced or kind in ("approval_resolved", "user_input_response", "permissions_response"):
                    result["approvalRequired"] = False
                    offsets.pop("approval", None)
                if advanced:
                    result.update(hasProgress=True, lastProgressAt=epoch_ms(payload.get("completed_at_ms") or stamp))
                    offsets["progress"] = pos
    if result["status"] != "running":
        result["sleepUntil"] = 0
        offsets.pop("sleep", None)
    return result, offsets


def decode_line(line):
    if len(line) > MAX_LINE:
        return {}
    try:
        obj = as_dict(json.loads(line))
        return obj if obj.get("type") in (None, "event_msg", "response_item") else {}
    except (ValueError, UnicodeError, RecursionError):
        return {}


def fingerprint(stream, size):
    # Includes the old end so a truncate + rewrite is not mistaken for an append.
    stream.seek(0)
    head = stream.read(min(size, 192))
    stream.seek(max(0, size - 192))
    return hashlib.blake2s(head + stream.read(min(size, 192)), digest_size=12).hexdigest()


def recent_records(stream, size):
    """Scan backward in blocks until we have the latest turn AND cumulative snapshot."""
    end, prefix = size, b""
    minimum = max(0, size - MAX_SCAN)
    records = []
    found_start = found_usage = False
    while end > minimum:
        begin = max(minimum, end - 65536)
        stream.seek(begin)
        block = stream.read(end - begin)
        # Avoid repeatedly joining megabytes of one image/tool result across blocks.
        if len(prefix) > MAX_LINE:
            split = block.rfind(b"\n")
            if split < 0:
                end = begin
                continue
            block = block[:split + 1]
            prefix = b""
        data = block + prefix
        lines = data.split(b"\n")
        prefix = lines.pop(0) if begin else b""
        offset = begin + len(data) + 1
        for raw in reversed(lines):
            offset -= len(raw) + 1
            obj = decode_line(raw) if raw else {}
            p = as_dict(obj.get("payload"))
            kind = p.get("type")
            if not kind:
                continue
            if kind == "task_started":
                found_start = True
            if kind == "token_count" and as_dict(as_dict(p.get("info")).get("total_token_usage")):
                found_usage = True
            records.append((offset, obj))
            if found_start and found_usage:
                return reversed(records)
        end = begin
    return reversed(records)


def read_records(stream, size, stat, old):
    previous = count(old.get("size"))
    marks = as_dict(old.get("offsets"))
    if (old.get("revision") == INDEX_REVISION and previous is not None and previous <= size and size - previous <= MAX_SCAN
            and (size != previous or old.get("mtime") == stat.st_mtime_ns)
            and len(marks) <= 12 and all(count(x) is not None and x < previous for x in marks.values())
            and fingerprint(stream, previous) == old.get("signature")):
        records = []
        for pos in sorted(set(marks.values())):
            stream.seek(pos)
            obj = decode_line(stream.readline(MAX_LINE + 1))
            if not obj:
                return recent_records(stream, size)
            records.append((pos, obj))
        stream.seek(previous)
        while stream.tell() < size:
            pos = stream.tell()
            line = stream.readline(size - pos)
            obj = decode_line(line)
            if obj:
                records.append((pos, obj))
        return records
    return recent_records(stream, size)


def inspect_rollout_tail(rollout, stop_phrase="", cache=None):
    result = dict(empty_turn(), **tokens({}), lastTokens=None, sizeMB=0.0)
    if not rollout:
        return result
    try:
        file = Path(rollout)
        if not file.is_absolute():
            file = CODEX_HOME / file
        with file.open("rb") as stream:
            stat = os.fstat(stream.fileno())
            size = stat.st_size
            key = hashlib.blake2s(os.fsencode(file) + str(stat.st_ino).encode(), digest_size=16).hexdigest()
            previous = as_dict(cache.get(key)) if cache is not None else {}
            result, marks = summarize(read_records(stream, size, stat, previous), stop_phrase)
            result["sizeMB"] = round(size / 1048576, 2)
            stream.seek(max(0, size - 1))
            if stream.read(1) == b"\n":
                if cache is not None:
                    cache[key] = dict(revision=INDEX_REVISION, size=size, mtime=stat.st_mtime_ns, offsets=marks,
                                      signature=fingerprint(stream, size))
            else:
                if cache is not None:
                    cache.pop(key, None)
                # Never dispatch from an old completion while a new record is half-written.
                stream.seek(max(0, size - MAX_LINE))
                last = stream.read(min(size, MAX_LINE)).rsplit(b"\n", 1)[-1]
                if last.strip():
                    try:
                        json.loads(last)
                    except (ValueError, UnicodeError, RecursionError):
                        result.update(empty_turn())
    except (OSError, ValueError, TypeError):
        pass
    return result


def save_index(cache):
    # Contains only hashed file keys, offsets, sizes, timestamps and fingerprints.
    # Concurrent readers can race to replace it; a missed update costs only a rescan.
    temp = None
    try:
        with tempfile.NamedTemporaryFile(dir=CACHE_FILE.parent, delete=False, mode="w", encoding="utf8") as out:
            temp = Path(out.name)
            json.dump(dict(list(cache.items())[-512:]), out, separators=(",", ":"))
        temp.replace(CACHE_FILE)
    except OSError:
        pass
    finally:
        if temp:
            try:
                temp.unlink(missing_ok=True)
            except OSError:
                pass


def queue_snapshot(selected):
    """Read one consistent, read-only snapshot. Never return a queued message or its client ID."""
    db = database("queue")
    if not db:
        return {}, False
    try:
        with closing(connect_readonly(db)) as conn:
            conn.execute("BEGIN")
            result = {tid: dict(queueCount=n) for tid, n in conn.execute(
                "SELECT thread_id, COUNT(*) FROM queued_items GROUP BY thread_id") if tid}
            cols = {r[1] for r in conn.execute("PRAGMA table_info(queued_items)")}
            if not {"id", "payload_json", "created_at_ms", "updated_at_ms"} <= cols:
                return result, False  # Older CLI. Still block duplicate sends.
            for tid in selected & result.keys():
                if result[tid]["queueCount"] != 1:
                    continue
                item = conn.execute("SELECT id,created_at_ms,updated_at_ms,payload_json FROM queued_items "
                                    "WHERE thread_id=? AND length(payload_json)<=?", (tid, MAX_LINE)).fetchone()
                if not item:
                    continue
                uid, created, updated, body = item
                if not uid or not count(created) or created != updated or not isinstance(body, str):
                    continue
                try:
                    payload = as_dict(json.loads(body))
                    entry = as_dict(payload.get("UserInput"))
                    parts = entry.get("content")
                    if (set(payload) != {"UserInput"} or not entry.get("client_id") or
                            not isinstance(parts, list) or len(parts) != 1):
                        continue
                    part = as_dict(parts[0])
                    text = part.get("text")
                    if (part.get("type") != "text" or part.get("text_elements") or
                            not isinstance(text, str) or not text.strip()):
                        continue
                    identity = json.dumps([tid, uid, created, body], ensure_ascii=True)
                    result[tid].update(queueSince=created, queueKey=hashlib.sha256(identity.encode()).hexdigest(),
                                       digest=hashlib.sha256(text.encode()).hexdigest())
                except (TypeError, ValueError, UnicodeError, RecursionError):
                    continue
            return result, False
    except sqlite3.Error:
        return {}, True


def get_queued_threads():
    items, unknown = queue_snapshot(set())
    return set(items), unknown


def queue_status(item, state, tail, now, thread, cfg):
    receipt = as_dict(state.get("queueTicket"))
    created, key = item.get("queueSince", 0), item.get("queueKey", "")
    sent = count(receipt.get("sentAt")) or 0
    accepted = count(receipt.get("acceptedAt")) or 0
    same = bool(receipt and receipt.get("turn") == tail["lastTurnId"] and
                state.get("lastTurnId") == tail["lastTurnId"] and accepted == tail["lastStopAt"])
    owned = bool(same and key and receipt.get("digest") == item.get("digest") and
                 sent > 0 and sent <= created <= accepted <= now and accepted - sent <= 65000 and
                 now - created < 6 * 3600000 and (not receipt.get("key") or receipt["key"] == key))
    # Beta 6 kept the previous reply digest and acceptance time but no queue ID.
    # Bind only a single unedited item from that send, and only with the same saved prompt.
    old = False
    if (not receipt and key and state.get("lastAction") in ("queue_sent", "queue_relay")
            and state.get("lastTurnId") == tail["lastTurnId"] and tail["status"] == "idle"
            and not state.get("pauseReason") and 0 < created <= tail["lastStopAt"] <= now
            and tail["lastStopAt"] - created <= 500 and now - created < 21600000):
        prompt = "" if thread.get("useDefaultPrompt") else str(thread.get("prompt") or "").strip()
        prompt = prompt or str(cfg.get("defaultPrompt") or "").strip()
        old = bool(prompt and hashlib.sha256(prompt.encode("utf8", "replace")).hexdigest() == item.get("digest")
                   and hashlib.sha256(tail["lastAssistantMessage"].encode("utf8", "replace")).hexdigest()
                   == state.get("event"))
    wake = as_dict(state.get("queueWake"))
    matching = wake.get("turn") == tail["lastTurnId"] and wake.get("key") == key
    check = wake.get("checkId") if matching else ""
    return dict(queueKey=key, queueCount=item.get("queueCount", 0), queueSince=created,
                queueOwned=owned or old, queueLegacy=old,
                queueUnconfirmed=bool(same and not item and now - accepted >= 45000),
                pauseCheckKey=check or "", pauseCheckAt=(count(wake.get("at")) or 0) if check else 0,
                queueWakeState=wake.get("status", "") if matching else "")


def thread_records(limit, selected, only):
    db = database("state")
    if not db:
        return []
    with closing(connect_readonly(db)) as conn:
        cols = {r[1] for r in conn.execute("PRAGMA table_info(threads)")}
        if not {"id", "rollout_path"}.issubset(cols):
            raise RuntimeError("Unsupported threads table")
        fields = ["id", "name", "title", "rollout_path", "updated_at", "cwd", "tokens_used"]
        expressions = [col if col in cols else "NULL" for col in fields]
        if "updated_at" not in cols and "updated_at_ms" in cols:
            expressions[4] = "updated_at_ms / 1000"
        sql = "SELECT " + ", ".join(expressions) + " FROM threads WHERE "
        sql += "archived = 0" if "archived" in cols else "1"
        if only is not None:
            return conn.execute(sql + " AND id = ?", (only,)).fetchall()
        rows = conn.execute(sql + " ORDER BY 5 DESC, id LIMIT ?", (limit,)).fetchall()
        extra = sorted(selected.difference(r[0] for r in rows))
        for i in range(0, len(extra), 400):
            ids = extra[i:i + 400]
            query = sql + " AND id IN (" + ",".join("?" for _ in ids) + ") ORDER BY 5 DESC, id"
            rows.extend(conn.execute(query, ids).fetchall())
        return rows


def proxy_recovered(tid, event_ms, now, retried_at=0):
    """Correlate an explicit quota failure with fresh successes on its exact route.

    The diagnostic database is optional. Never read request bodies, keys or
    profile files. Opaque route identifiers are compared inside SQLite only.
    """
    db = CODEX_HOME.parent / ".cockpit_tools" / "codex_local_access_logs.sqlite"
    if not event_ms or not 30000 <= now - event_ms <= 86400000:
        return False
    if retried_at and event_ms - retried_at < 60000:
        return False
    # A refusal can come from the upstream or directly from the local pool.
    # Restrict both joins by timestamp, not by scanning all thread diagnostics.
    sql = """
    WITH failed AS (
        SELECT r.timestamp, r.api_key_id, r.client_instance_id, r.requested_model, r.request_kind
          FROM request_logs r JOIN request_diagnostics d USING (request_id)
         WHERE r.timestamp BETWEEN :lo AND :hi AND d.client_thread_id=:tid
           AND r.http_status=429 AND r.error_category IN ('usage_limit_reached','usage_limit_exceeded')
        UNION ALL
        SELECT r.timestamp, r.api_key_id, r.client_instance_id, r.requested_model, r.request_kind
          FROM request_log_rejections r JOIN request_diagnostics d USING (request_id)
         WHERE r.timestamp BETWEEN :lo AND :hi AND d.client_thread_id=:tid
           AND r.http_status=429 AND r.error_category IN ('usage_limit_reached','usage_limit_exceeded')
    ), route AS (
        SELECT * FROM failed WHERE api_key_id<>'' AND requested_model<>'' AND client_instance_id<>''
          AND request_kind='text' ORDER BY abs(timestamp-:event) LIMIT 1
    ), recent AS (
        SELECT r.timestamp, r.request_id, r.success, r.http_status
          FROM route f JOIN request_logs r USING(api_key_id,client_instance_id,requested_model,request_kind)
         WHERE r.timestamp BETWEEN :since AND :now
        UNION ALL
        SELECT r.timestamp, r.request_id, 0, r.http_status
          FROM route f JOIN request_log_rejections r USING(api_key_id,client_instance_id,requested_model,request_kind)
         WHERE r.timestamp BETWEEN :since AND :now
    ), last_two AS (
        SELECT * FROM recent ORDER BY timestamp DESC, success ASC LIMIT 2
    )
    SELECT count(DISTINCT request_id)=2 AND min(success)=1 AND min(http_status)=200
           AND max(http_status)=200 AND max(timestamp)>=:fresh
           AND (:retried=0 OR EXISTS (
               SELECT 1 FROM route f JOIN request_logs r USING(api_key_id,client_instance_id,requested_model,request_kind)
                 JOIN request_diagnostics d ON d.request_id=r.request_id
                WHERE d.client_thread_id=:tid AND r.success=1 AND r.http_status=200
                  AND r.timestamp BETWEEN :retried AND :lo
           )) FROM last_two
    """
    try:
        if not db.is_file():
            return False
        with closing(sqlite3.connect(db.as_uri() + "?mode=ro", uri=True, timeout=0.08)) as conn:
            conn.execute("PRAGMA query_only=ON")
            conn.execute("PRAGMA trusted_schema=OFF")
            stop = time.monotonic() + .12
            conn.set_progress_handler(lambda: time.monotonic() > stop, 1000)
            return bool(conn.execute(sql, dict(tid=tid, event=event_ms, lo=event_ms-10000,
                        hi=event_ms+3000, since=max(event_ms+30000, now-300000),
                        now=now, fresh=now-120000, retried=retried_at)).fetchone()[0])
    except (OSError, sqlite3.Error, ValueError):
        return False


def local_endpoint():
    """Only inspect the active provider's loopback address. Never return credentials."""
    from urllib.parse import urlsplit
    try:
        raw = (CODEX_HOME / "config.toml").read_text(encoding="utf-8-sig")
        try:
            import tomllib
            parsed = tomllib.loads(raw)
            provider = as_dict(parsed.get("model_providers")).get(parsed.get("model_provider"))
            address = as_dict(provider).get("base_url")
        except ImportError:  # Python 3.9/3.10: accept only simple quoted values.
            top = re.split(r"(?m)^\s*\[", raw, maxsplit=1)[0]
            key = re.search(r"""(?m)^\s*model_provider\s*=\s*["']([\w.-]+)["']""", top)
            if not key:
                return None
            part = re.search(r"""(?m)^\s*\[model_providers\.["']?""" + re.escape(key[1]) +
                             r"""["']?\]\s*$([^[]*)""", raw)
            base = part and re.search(r"""(?m)^\s*base_url\s*=\s*["']([^"']+)["']""", part[1])
            address = base and base[1]
        if not isinstance(address, str):
            return None
        url = urlsplit(address)
        if url.scheme not in ("http", "https") or url.hostname not in ("127.0.0.1", "localhost", "::1"):
            return None
        return ("127.0.0.1" if url.hostname == "localhost" else url.hostname,
                url.port or (443 if url.scheme == "https" else 80))
    except (OSError, TypeError, ValueError, UnicodeError):
        return None


def transport_status():
    endpoint = local_endpoint()
    if not endpoint:
        return "system"
    import socket
    try:
        with socket.create_connection(endpoint, timeout=.7):
            return "listening"
    except OSError:
        return "offline"


def route_status(tid, now):
    """Recent real traffic, matched inside the local DB. Do not generate a model request."""
    path = CODEX_HOME.parent / ".cockpit_tools" / "codex_local_access_logs.sqlite"
    if not path.is_file():
        return "unknown"
    try:
        with closing(connect_readonly(path)) as conn:
            conn.execute("PRAGMA query_only=ON")
            conn.execute("PRAGMA trusted_schema=OFF")
            conn.execute("PRAGMA busy_timeout=80")
            end = time.monotonic() + .15
            conn.set_progress_handler(lambda: time.monotonic() > end, 1000)
            recent = conn.execute("""
                WITH route AS (
                  SELECT api_key_id,client_instance_id,requested_model,request_kind
                  FROM request_logs JOIN request_diagnostics USING(request_id)
                  WHERE client_thread_id=? AND request_kind='text' AND api_key_id<>''
                    AND client_instance_id<>'' AND requested_model<>'' AND timestamp BETWEEN ? AND ?
                  ORDER BY timestamp DESC LIMIT 1
                )
                SELECT r.success,r.http_status,r.timestamp FROM route f JOIN request_logs r
                    USING(api_key_id,client_instance_id,requested_model,request_kind)
                WHERE r.timestamp BETWEEN ? AND ? ORDER BY r.timestamp DESC, r.success LIMIT 2
                """, (tid, now-7*86400000, now, now-300000, now)).fetchall()
            if recent and recent[0][0] == 0 and recent[0][1] in (401,403,408,429,500,502,503,504):
                return "failed"
            if len(recent) == 2 and all(ok and code == 200 for ok, code, _ in recent):
                return "healthy"
    except (OSError, sqlite3.Error):
        pass
    return "unknown"


def service_check(tid):
    status = transport_status()
    if status == "listening" and read_json(CODEX_HOME / "pilot-settings.json").get("proxyRecovery", True):
        route = route_status(tid, int(time.time()*1000))
        if route in ("healthy", "failed"):
            return route
    return status


def preflight():
    cfg = read_json(CONFIG_FILE)
    selected = {k for k, t in as_dict(cfg.get("threads")).items() if as_dict(t).get("enabled") is True}
    report = dict(python=sys.version_info >= (3,9), inventory=False, queue=False, selected=len(selected),
                  found=0, errors=0, interrupted=0, blocked=0, duplicate=0, transport=transport_status(),
                  state=not STATE_FILE.exists() or isinstance(read_json(STATE_FILE).get("sessions"), dict))
    try:
        items = list_threads(watch=True)
        report["found"] = len(items)
        report["inventory"] = bool(items and any(x["status"] != "unknown" for x in items))
        report["queue"] = not any(x["queueUnknown"] for x in items) if items else not get_queued_threads()[1]
        report["errors"] = sum(x["networkError"] for x in items)
        report["interrupted"] = sum(x["status"] == "aborted" for x in items)
        report["blocked"] = sum(x["queued"] or x["approvalRequired"] for x in items)
        if selected and items:
            names = load_index_names()
            with closing(connect_readonly(database("state"))) as conn:
                cols = {r[1] for r in conn.execute("PRAGMA table_info(threads)")}
                fields = ", ".join(k if k in cols else "NULL" for k in ("name","title"))
                query = "SELECT id, " + fields + " FROM threads" + (" WHERE archived=0" if "archived" in cols else "")
                titles, owners = {}, {}
                for k, name, title in conn.execute(query):
                    if k in selected:
                        titles[k] = str(names.get(k) or name or title or "").strip().casefold()
                    for value in (names.get(k), name, title):
                        if value:
                            owners.setdefault(str(value).strip().casefold(), set()).add(k)
                report["duplicate"] = sum(not title or len(owners.get(title, ())) > 1 for title in titles.values())
    except (OSError, ValueError, RuntimeError, sqlite3.Error):
        report["inventory"] = False
    return report


def list_threads(limit=40, only=None, watch=False, track=False):
    cfg = read_json(CONFIG_FILE)
    threads = as_dict(cfg.get("threads"))
    selected = {k for k, v in threads.items() if isinstance(v, dict) and v.get("enabled") is True}
    include = selected if watch else selected | {k for k, v in threads.items() if as_dict(v).get("group")}
    records = thread_records(0 if watch else limit, include, only)
    if not records:
        return []
    names = {} if watch or only is not None else load_index_names()
    sessions = as_dict(read_json(STATE_FILE).get("sessions"))
    queued, unknown = queue_snapshot(selected if only is None else {only} & selected)
    prefs_path = CODEX_HOME / "pilot-settings.json"
    prefs = read_json(prefs_path)
    proxy = not prefs_path.exists() or prefs.get("proxyRecovery") is True
    now = int(time.time() * 1000)
    rows = []
    cache = read_json(CACHE_FILE)
    before = cache.copy()
    for tid, name, title, rollout, updated, cwd, db_tokens in records:
        thread = as_dict(threads.get(tid))
        state = as_dict(sessions.get(tid))
        display = str(names.get(tid) or name or "").strip()
        if not display:
            text = str(title or "").replace("\\n", " ").replace("\n", " ").strip()
            display = text[:38] + ("..." if len(text) > 38 else "") if text else tid[:12]
        phrase = str(thread.get("stopPhrase") or cfg.get("stopPhrase") or "").strip()
        tail = inspect_rollout_tail(rollout, phrase, cache)
        tail["networkRecovery"] = (not prefs_path.exists() or bool(prefs)) and prefs.get("networkRecovery", True) is True
        tail["networkAttempts"] = count(state.get("networkAttempts")) or 0
        tail["recoveryOnly"] = cfg.get("recoveryOnly") is True
        if str(state.get("pauseReason", "")).startswith("network_") and (
                state.get("pauseTurn") != tail["lastTurnId"] or not cfg.get("enabled") or tid not in selected):
            state = dict(state, pauseReason="", pauseUntil=0, pauseAt=0)
        if tail["status"] == "running" and not tail["lastActivityAt"] and 0 < tail.get("sizeMB", 0):
            tail["lastActivityAt"] = epoch_ms(updated)
        tail["lastStopAt"] = count(state.get("lastStopAt")) or 0
        tail.update(queue_status(queued.get(tid, {}), state, tail, now, thread, cfg))
        if (proxy and tid in selected and cfg.get("enabled") is True and tail.get("quotaLimited")
                and tail.get("quotaReason") == "usage_limit" and not state.get("cliQuota")
                and not unknown and tid not in queued
                and not tail.get("approvalRequired") and (not tail.get("quotaResetAt")
                or tail["quotaResetAt"] > now)):
            retried_at = count(state.get("lastStopAt")) if state.get("proxyRetried") else 0
            if retried_at is not None:
                tail["proxyRecovered"] = proxy_recovered(tid, epoch_ms(tail.get("lastEventTime")), now, retried_at)
        held = 0
        if state.get("pauseReason") == "quota" and state.get("pauseTurn") == tail["lastTurnId"]:
            held = count(state.get("pauseUntil")) or 0
        deadline = max(tail["quotaResetAt"], held)
        tail["nativeQuota"] = bool(tail["recoveryOnly"] and tail["networkRecovery"] and tail["quotaLimited"] and
                                   (tail.get("proxyRecovered") or 0 < deadline <= now))
        if tail["totalTokens"] is None and count(db_tokens):
            tail["totalTokens"] = db_tokens
        try:
            stamp = int(updated or 0)
            if stamp > 10**11:
                stamp //= 1000
            display_time = datetime.fromtimestamp(stamp).strftime("%m-%d %H:%M") if stamp else ""
        except (TypeError, ValueError, OverflowError, OSError):
            stamp, display_time = 0, ""
        rows.append(dict(tail, id=tid, name=display, rolloutPath=rollout or "", cwd=cwd or "",
                         updatedAt=stamp, updatedStr=display_time, enabled=tid in selected,
                         queued=tid in queued, queueUnknown=unknown,
                         loopCount=int(state.get("count") or 0), lastAction=str(state.get("lastAction") or ""),
                         fastStreak=int(state.get("fastStreak") or 0),
                         pauseReason=str(state.get("pauseReason") or ""), pauseUntil=count(state.get("pauseUntil")) or 0,
                         pauseAt=count(state.get("pauseAt")) or 0, stallCount=count(state.get("stallCount")) or 0,
                         resumeKey=str(state.get("resumeKey") or "")))
        if watch:
            for key in ("name", "rolloutPath", "cwd"):
                rows[-1].pop(key, None)
            if track:
                rows[-1]["watchFile"] = str(CODEX_HOME / rollout) if rollout else ""
    if cache != before:
        save_index(cache)
    return rows


def valid_pause_check(cfg, thread, state, row, pending):
    """Recheck both authority and activity every time the UI helper asks, including just before Invoke."""
    now = int(time.time() * 1000)
    p = as_dict(thread.get("pauseRequest"))
    wake = as_dict(state.get("queueWake"))
    automatic = p.get("automatic")
    if (not re.fullmatch(r"[a-f0-9]{32}", str(p.get("key", ""))) or
            p.get("key") != pending.get("checkId") or p.get("key") != wake.get("checkId") or
            wake.get("status") != "checking" or wake.get("turn") != row["lastTurnId"] or
            p.get("run") != cfg["runId"] or p.get("turn") != row["lastTurnId"] or
            p.get("status") != row["status"] or p.get("stamp") != row["lastEventTime"] or
            p.get("activity") != row["lastActivityAt"] or pending.get("activity") != row["lastActivityAt"] or
            p.get("queueKey") != row["queueKey"] or pending.get("queueKey") != row["queueKey"] or
            not now < (count(p.get("until")) or 0) <= now + 120000 or type(automatic) is not bool or
            (automatic and cfg.get("forceContinue") is not True) or row["sleepUntil"] > now or
            row["queueUnconfirmed"] or state.get("pending") or state.get("nativePending") or
            state.get("networkClicked") == row["lastTurnId"]):
        return False
    if row["status"] == "running":
        if (row["lastEventType"] != "task_started" or row["pauseReason"] or
                not 0 < row["lastActivityAt"] <= now - (3000 if automatic else 0)):
            return False
    elif (row["status"] != "aborted" or row["lastEventType"] != "turn_aborted" or
          row["pauseReason"] != "interrupted" or state.get("pauseTurn") != row["lastTurnId"] or
          (automatic and cfg.get("forceInterrupted") is not True)):
        return False
    if pending["action"] == "checkQueue":
        return bool(row["queued"] and row["queueKey"] and row["queueCount"] == 1 and
                    (not automatic or cfg.get("forceInterrupted") is True or row["queueOwned"]))
    return not row["queued"] and not row["queueCount"] and not row["queueKey"]


def native_target(token):
    """Issue a short-lived UI permit only for the exact turn and action reserved by this guard."""
    if not re.fullmatch(r"[a-f0-9-]{36}", token):
        return {}
    cfg = read_json(CONFIG_FILE)
    daemon = read_json(STATE_FILE.parent / "ralph-daemon.pid")
    if (cfg.get("enabled") is not True or not cfg.get("runId") or not cfg.get("ownerPid")
            or cfg["runId"] != daemon.get("runId") or cfg["ownerPid"] != daemon.get("parentPid")):
        return {}
    for tid, state in as_dict(read_json(STATE_FILE).get("sessions")).items():
        pending = as_dict(as_dict(state).get("nativePending"))
        if pending.get("token") != token:
            pending = as_dict(as_dict(state).get("queuePending"))
        if pending.get("token") != token:
            continue
        thread = as_dict(as_dict(cfg.get("threads")).get(tid))
        if (pending.get("run") != cfg["runId"] or pending.get("pid") != daemon.get("pid")
                or (count(pending.get("expires")) or 0) <= time.time() * 1000
                or thread.get("enabled") is not True or (thread.get("resumeKey") or "") != pending.get("key")):
            return {}
        rows = list_threads(only=tid)
        if len(rows) != 1:
            return {}
        row = rows[0]
        limit = thread.get("maxLoops") or 0
        quota = bool(pending.get("quota") and row["nativeQuota"] and row["status"] == "limited")
        action = pending.get("action", "network")
        if (row["lastTurnId"] != pending.get("turn") or row["lastEventTime"] != pending.get("stamp")
                or row["queueUnknown"] or row["approvalRequired"] or row["stopPhraseHit"]
                or (row["quotaLimited"] and not quota)):
            return {}
        if action in ("checkTurn", "checkQueue"):
            if ((limit and row["loopCount"] >= limit) or row["quotaLimited"] or
                    not valid_pause_check(cfg, thread, state, row, pending)):
                return {}
        elif action == "visit":
            if (not row["queueOwned"] or row["queueKey"] != pending.get("queueKey") or
                    row["status"] != "idle" or row["lastEventType"] != "task_complete" or
                    row["pauseReason"] or row["recoveryOnly"] or not row["networkRecovery"] or
                    not 12000 <= time.time() * 1000 - row["queueSince"] < 6 * 3600000):
                return {}
        elif action in ("resumeQueue", "resumeTurn"):
            if (row["status"] != "aborted" or row["lastEventType"] != "turn_aborted" or
                    row["pauseReason"] != "interrupted" or not pending.get("key") or
                    thread.get("resumeInterruptedTurn") != row["lastTurnId"] or
                    thread.get("resumeRun") != cfg["runId"] or thread.get("resumeQueueKey") != row["queueKey"] or
                    pending.get("queueKey") != row["queueKey"] or (action == "resumeQueue") != row["queued"] or
                    (row["queued"] and (not row["queueKey"] or row["queueCount"] != 1)) or
                    (count(thread.get("resumeUntil")) or 0) <= time.time() * 1000 or
                    (limit and row["loopCount"] >= limit)):
                return {}
        elif (action != "network" or row["queued"] or bool(pending.get("quota")) != quota
              or (not quota and (row["status"] != "error" or not row["networkError"] or not row["networkRecovery"]))
              or (limit and row["loopCount"] >= limit)):
            return {}
        names = load_index_names()
        title = str(names.get(tid) or row["name"]).strip()
        if not title or title == tid[:12] or len(title) > 240:
            return {}
        # The accessibility tree identifies a conversation by its title. Never guess on duplicates.
        with closing(connect_readonly(database("state"))) as conn:
            cols = {c[1] for c in conn.execute("PRAGMA table_info(threads)")}
            fields = ", ".join(k if k in cols else "NULL" for k in ("name","title"))
            query = "SELECT id, " + fields + " FROM threads"
            if "archived" in cols:
                query += " WHERE archived=0"
            for other, name, fallback in conn.execute(query):
                if other != tid and any(str(v or "").strip().casefold() == title.casefold()
                                        for v in (name, names.get(other), fallback)):
                    return {}
        return dict(name=title, id=tid, turn=pending["turn"], action=action, code=-1 if quota else row["errorStatus"],
                    owner=cfg["ownerPid"], daemon=daemon["pid"])
    return {}


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    cmd = sys.argv[1] if len(sys.argv) > 1 else "list"
    if cmd == "list":
        limit = max(1, int(sys.argv[2])) if len(sys.argv) > 2 else 40
        print(json.dumps({"threads": list_threads(limit)}, ensure_ascii=False))
    elif cmd == "watch":
        print(json.dumps({"threads": list_threads(watch=True, track="--track" in sys.argv[2:])}, ensure_ascii=False))
    elif cmd == "preflight":
        print(json.dumps(preflight()))
    elif cmd == "probe" and len(sys.argv) == 3:
        print(service_check(sys.argv[2]))
    elif cmd == "native-target" and len(sys.argv) == 3:
        print(json.dumps(native_target(sys.argv[2]), ensure_ascii=False))
    elif cmd == "tail" and len(sys.argv) > 2:
        rows = list_threads(only=sys.argv[2])
        print(json.dumps(rows[0] if rows else {}, ensure_ascii=False))
    else:
        raise SystemExit(2)

"""Install only the controller's local files. No network, launch, or hook trust changes."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import sys
import tempfile
from uuid import uuid4
from datetime import datetime

ROOT = Path(__file__).resolve().parent
MANIFEST = "hooks/.ralph-controller-files.json"
# Recognize the earlier standalone release without overwriting unrelated same-name files.
LEGACY = {
    "ralph-daemon.mjs": "d6a6e579de01a14b9de60ee9009563c7084656d0ece2295cf039219a1926136e",
    "ralph-helper.py": "eed9e4b60b8a8169c512184b579f70b8c49758ffff237a1ca0557d489f62c8d9",
    "ralph-queue-relay.mjs": "99590953b5cb0d4b5903a89d8c856a429a79daec05a0db5e2167e4c285399fc9",
    "ralph-stop-hook.mjs": "927dd3b15a433baa5afb9569b24f36c291edec0a0136e9d522075adc23245c75",
}
# The last standalone WPF release predates the single-file installer. Some
# installations used its scripts directly, without the ownership manifest.
LEGACY_WPF = {
    "ralph-daemon.mjs": "79582797359d4e620386468b04f61be788bfbfc0a3b3bd56b95fec98c2dcfd80",
    "ralph-helper.py": "121a1ed6319d8158b0a9bb485360fbb35f1802233d910f60cfbd697cc6c64a4e",
    "ralph-queue-relay.mjs": "37a7dc2006ac2bd78d6887bb850d587cf4c8b721106ed5b553869d0df98341d9",
    "ralph-stop-hook.mjs": "4091143402fa5b060e49683ba5a384e61151f0a1b06f1e7fe1b713e8de382095",
}


def check_path(path):
    try:
        attributes = path.lstat().st_file_attributes
    except FileNotFoundError:
        return
    if attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        raise ValueError(f"Refusing to overwrite a redirected path: {path}")


def read_file(path):
    check_path(path)
    try:
        return path.read_bytes()
    except FileNotFoundError:
        return None


def unique_keys(pairs):
    result = dict(pairs)
    if len(result) != len(pairs):
        raise ValueError("duplicate JSON key")
    return result


def load_object(raw, name):
    if raw is None:
        return {}
    try:
        value = json.loads(raw.decode("utf-8-sig"), object_pairs_hook=unique_keys)
        if not isinstance(value, dict):
            raise ValueError("object required")
        return value
    except ValueError as exc:
        raise ValueError(f"Invalid UTF-8 JSON object in {name}. No changes made.") from exc


def encode(value):
    return (json.dumps(value, ensure_ascii=False, indent=2, allow_nan=False) + "\n").encode()


def is_ours(handler, script):
    if not isinstance(handler, dict):
        raise ValueError("Invalid handler in hooks.Stop.")
    command = handler.get("commandWindows", handler.get("command"))
    if handler.get("type") != "command" or not isinstance(command, str):
        return False
    match = re.fullmatch(r'\s*(?:"([^"]+)"|(\S+))\s+(?:"([^"]+)"|(\S+))\s*', command)
    if not match:
        return False
    exe, target = match[1] or match[2], match[3] or match[4]
    return Path(exe).name.lower() in ("node", "node.exe") and Path(target) == script


def add_stop(doc, script):
    hooks = doc.setdefault("hooks", {})
    if not isinstance(hooks, dict) or not isinstance(hooks.setdefault("Stop", []), list):
        raise ValueError("Invalid hooks or hooks.Stop. No changes made.")
    found = False
    for group in hooks["Stop"]:
        if not isinstance(group, dict) or not isinstance(group.get("hooks"), list):
            raise ValueError("Invalid Stop hook group. No changes made.")
        for handler in group["hooks"]:
            if is_ours(handler, script):
                found = True
    if not found:
        hooks["Stop"].append({"hooks": [{
            "type": "command", "command": f'node "{script.as_posix()}"', "timeout": 90,
            "statusMessage": "Codex 永动控制台",
        }]})
    return not found


def plan(home):
    check_path(home)
    check_path(home / "hooks")
    changes = {}
    config = "ralph-loop-config.json"
    raw = read_file(home / config)
    settings = load_object(raw, config)
    if raw is None:
        import ctypes
        default = "zh" if ctypes.windll.kernel32.GetUserDefaultUILanguage() & 1023 == 4 else "en"
        chinese = os.environ.get("PILOT_LANG", default) == "zh"
        prompt = ("继续处理尚未完成的工作，完成后说明结果。" if chinese else
                  "Continue the unfinished work. Summarize the result when it is complete.")
        settings = dict(mode="hybrid", delaySeconds=4, minTurnSeconds=25, maxInlineBlocks=3,
                        defaultPrompt=prompt, stopPhrase="", codexExe="", threads={},
                        autoComplete=True, stallLimit=3,
                        presets=[{"name": "继续工作" if chinese else "Continue working", "prompt": prompt}])
    if settings.get("enabled") is not False:
        settings["enabled"] = False
        changes[config] = (raw, encode(settings))

    manifest = read_file(home / MANIFEST)
    previous = load_object(manifest, MANIFEST)
    current = {}
    for name, legacy in LEGACY.items():
        rel = "hooks/" + name
        data = read_file(ROOT / rel)
        if not data:
            raise ValueError(f"Missing or empty source: {rel}")
        current[name] = hashlib.sha256(data).hexdigest()
        old = read_file(home / rel)
        if old == data:
            continue
        if old is not None and hashlib.sha256(old).hexdigest() not in (legacy, LEGACY_WPF[name], previous.get(name)):
            raise ValueError(f"Local changes or another tool owns {rel}. No changes made.")
        changes[rel] = (old, data)
    if previous != current:
        changes[MANIFEST] = (manifest, encode(current))

    raw = read_file(home / "hooks.json")
    doc = load_object(raw, "hooks.json")
    if add_stop(doc, home / "hooks/ralph-stop-hook.mjs"):
        changes["hooks.json"] = (raw, encode(doc))
    return changes


def atomic_write(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as output:
        tmp = Path(output.name)
        try:
            output.write(data)
            output.close()
            os.replace(tmp, path)
        finally:
            output.close()
            tmp.unlink(missing_ok=True)


def apply(home, changes):
    backups = home / "ralph-backups"
    check_path(backups)
    folder = backups / (datetime.now().strftime("%Y%m%d-%H%M%S-") + uuid4().hex[:8])
    for rel, (old, _) in changes.items():
        if old is not None:
            atomic_write(folder / rel, old)
    if folder.exists():
        print("Backup:", folder)
    written = []
    try:
        for rel, (old, new) in changes.items():
            if read_file(home / rel) != old:
                raise ValueError(f"{rel} changed during installation. Close the controller and retry.")
            atomic_write(home / rel, new)
            written.append(rel)
    except BaseException:
        for rel in reversed(written):
            old, new = changes[rel]
            target = home / rel
            try:
                if read_file(target) != new:
                    raise ValueError("file changed after the write")
                if old is None:
                    target.unlink()
                else:
                    atomic_write(target, old)
            except (OSError, ValueError):
                print("Review this file before retrying:", target, file=sys.stderr)
        raise


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--preview", action="store_true")
    args = parser.parse_args()
    if os.name != "nt" or sys.version_info < (3, 9):
        raise ValueError("Requires Windows and Python 3.9 or later.")
    profile = Path(os.environ.get("USERPROFILE", ""))
    if not profile.is_absolute() or not profile.is_dir():
        raise ValueError("Missing or invalid USERPROFILE.")
    home = profile / ".codex"
    if os.environ.get("CODEX_HOME") and Path(os.environ["CODEX_HOME"]) != home:
        raise ValueError("This version requires the default %USERPROFILE%\\.codex directory.")
    changes = plan(home)
    if not changes:
        print("Already installed. Guard is paused.")
        return
    for rel in changes:
        print("Update:" if changes[rel][0] is not None else "Create:", rel)
    if args.preview:
        print("Preview only. No files changed.")
        return
    apply(home, changes)
    print("Installed. Guard is paused. Review the Stop hook in Codex before use.")


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError) as error:
        print("Error:", error, file=sys.stderr)
        sys.exit(1)

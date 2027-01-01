"""Per-user Codex Pilot installation and removal. No downloads or hook trust changes."""
import contextlib
import ctypes
from ctypes import wintypes
from datetime import datetime
import hashlib
import os
from pathlib import Path
import sys
import uuid
import winreg

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT))
import install_hooks as hooks

PRODUCT = "Codex Pilot"
EXE = "Codex永动控制台.exe"
METADATA = "pilot-install.json"
RUNTIME = """python.exe pythonw.exe python314.dll python3.dll vcruntime140.dll vcruntime140_1.dll LICENSE.txt
pyexpat.pyd select.pyd unicodedata.pyd winsound.pyd _asyncio.pyd _bz2.pyd _ctypes.pyd _decimal.pyd
_elementtree.pyd _hashlib.pyd _lzma.pyd _multiprocessing.pyd _overlapped.pyd _queue.pyd _remote_debugging.pyd
_socket.pyd _sqlite3.pyd _ssl.pyd _uuid.pyd _wmi.pyd _zoneinfo.pyd _zstd.pyd libcrypto-3.dll libffi-8.dll libssl-3.dll
libtommath.dll sqlite3.dll python314.zip python314._pth python.cat node.exe NODE-LICENSE.txt""".split()
PROGRAMS = (EXE, "pilot_deploy.py", "install_hooks.py", *("runtime/" + n for n in RUNTIME))
REG_KEY = r"Software\Microsoft\Windows\CurrentVersion\Uninstall\CodexPilot"
HOOK_FILES = ("hooks.json", hooks.MANIFEST, *("hooks/" + n for n in hooks.LEGACY))
ZH = os.environ.get("PILOT_LANG", "zh" if ctypes.windll.kernel32.GetUserDefaultUILanguage() & 1023 == 4 else "en") == "zh"


def say(zh, en):
    return zh if ZH else en


def sha(data):
    return hashlib.sha256(data).hexdigest() if data is not None else None


def folder(number):
    buf = ctypes.create_unicode_buffer(260)
    if ctypes.windll.shell32.SHGetFolderPathW(None, number, None, 0, buf) != 0 or not buf.value:
        raise ValueError(say("读取 Windows 用户目录失败。", "Windows profile folder unavailable."))
    return Path(buf.value)


def locations():
    home = folder(40) / ".codex"
    local = folder(28)
    if os.getenv("CODEX_HOME") and Path(os.environ["CODEX_HOME"]) != home:
        raise ValueError(say("当前仅支持默认的 .codex 目录。", "Only the default .codex folder is supported."))
    return home, local / "Programs" / "CodexPilot", folder(16) / "Codex Pilot.lnk"


@contextlib.contextmanager
def exclusive(home):
    api = ctypes.WinDLL("kernel32", use_last_error=True)
    api.CreateMutexW.argtypes = [wintypes.LPVOID, wintypes.BOOL, wintypes.LPCWSTR]
    api.CreateMutexW.restype = wintypes.HANDLE
    api.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    api.OpenProcess.restype = wintypes.HANDLE
    api.CloseHandle.argtypes = [wintypes.HANDLE]
    api.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
    handle = api.CreateMutexW(None, False, r"Local\CodexRalphController_ManualGuard")
    exists = ctypes.get_last_error() == 183
    warning = say("请先停止守护并退出旧版控制台，再重试。", "Stop the guard and exit the running controller before retrying.")
    try:
        if not handle or exists:
            raise ValueError(warning)
        pidfile = hooks.read_file(home / "hooks/ralph-daemon.pid")
        if pidfile:
            pid = hooks.load_object(pidfile, "ralph-daemon.pid").get("pid")
            if isinstance(pid, int) and 0 < pid <= 0xffffffff:
                process = api.OpenProcess(0x100000, False, pid)
                if process:
                    try:
                        if api.WaitForSingleObject(process, 0) != 0:
                            raise ValueError(warning)
                    finally:
                        api.CloseHandle(process)
                elif ctypes.get_last_error() != 87:
                    raise ValueError(warning)
        yield
    finally:
        if handle:
            api.CloseHandle(handle)


def registry_values(app):
    return {"DisplayName": PRODUCT, "DisplayIcon": str(app / EXE), "InstallLocation": str(app),
            "DisplayVersion": "2.1.0-beta.9",
            "UninstallString": f'"{app / EXE}" --uninstall',
            "NoModify": 1, "NoRepair": 1}


def read_registry():
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, REG_KEY) as key:
            return dict((name, value) for name, value, _ in
                        (winreg.EnumValue(key, i) for i in range(winreg.QueryInfoKey(key)[1])))
    except FileNotFoundError:
        return {}


def update_registry(new, old):
    if new == old:
        return
    if new:
        with winreg.CreateKey(winreg.HKEY_CURRENT_USER, REG_KEY) as key:
            for name, value in new.items():
                winreg.SetValueEx(key, name, 0, winreg.REG_DWORD if isinstance(value, int) else winreg.REG_SZ, value)
    else:
        try:
            winreg.DeleteKey(winreg.HKEY_CURRENT_USER, REG_KEY)
        except FileNotFoundError:
            pass


def installed(meta):
    if meta is None:
        return {}
    result = hooks.load_object(meta, METADATA)
    if result.get("product") != PRODUCT or not isinstance(result.get("files"), dict):
        raise ValueError(say("安装记录不属于 Codex Pilot。", "The install record does not belong to Codex Pilot."))
    return result


def original_files(home, previous, changes):
    # Carry the original state across upgrades, even when no changes are needed.
    if previous:
        return previous["originals"], previous["addedStop"] or "hooks.json" in changes
    import base64
    originals = {}
    for rel in HOOK_FILES:
        if rel == "hooks.json":
            continue
        original = hooks.read_file(home / rel)
        if original is not None:
            originals[rel] = base64.b64encode(original).decode("ascii")
    return originals, "hooks.json" in changes


def private_command(home, app):
    node = app / "runtime" / "node.exe"
    script = home / "hooks/ralph-stop-hook.mjs"
    if any(token in str(node) + str(script) for token in ('%', '\n', '\r', '"')):
        raise ValueError("Unsupported shell characters in the Windows profile path.")
    return f'"{node.as_posix()}" "{script.as_posix()}"'


def bind_stop(home, app, previous, changes):
    # Migrate only the exact two-argument Pilot hook. Track a pre-existing
    # command separately so it can be restored without replacing other hooks.
    key = "hooks.json"
    path = home / key
    old = hooks.read_file(path)
    doc = hooks.load_object(changes[key][1] if key in changes else old, key)
    script = home / "hooks/ralph-stop-hook.mjs"
    items = [h for group in doc["hooks"]["Stop"] for h in group["hooks"] if hooks.is_ours(h, script)]
    if len(items) != 1:
        raise ValueError(say("检测到重复的 Pilot 钩子，请先检查配置。", "Check for duplicate Pilot hooks."))
    item = items[0]
    field = "commandWindows" if "commandWindows" in item else "command"
    desired = private_command(home, app)
    saved = previous.get("originalStop")
    if item[field] != desired:
        # A custom absolute Node command is a user choice. Preserve it.
        if item[field].split(maxsplit=1)[0].strip('"').lower() not in ("node", "node.exe"):
            return saved
        if not previous.get("addedStop") and key not in changes and not saved:
            saved = {"field": field, "command": item[field]}
        item[field] = desired
        changes[key] = old, hooks.encode(doc)
    return saved


def install_plan(home, app, link, previous):
    changes = hooks.plan(home)
    originals, added = original_files(home, previous, changes)
    saved = bind_stop(home, app, previous, changes)
    plan = {home / rel: pair for rel, pair in changes.items()}
    new = {"product": PRODUCT, "files": {}, "originals": originals, "addedStop": added}
    if saved:
        new["originalStop"] = saved
    for name in (*PROGRAMS, link.name):
        dest = link if name == link.name else app / name
        old = hooks.read_file(dest)
        data = hooks.read_file(ROOT / name)
        if not data:
            raise ValueError("Missing installer resource: " + name)
        if dest == link and old is not None and name in previous.get("files", {}):
            # Explorer may refresh link metadata after first launch. Never
            # replace an existing upgrade shortcut or claim another user's edits.
            new["files"][name] = previous["files"][name]
            continue
        if old is not None and previous.get("files", {}).get(name) != sha(old):
            raise ValueError(say("发现重名或本地改动的文件，请先移走它。", "Move the existing or modified file before retrying.") + "\n" + str(dest))
        if old != data:
            plan[dest] = old, data
        new["files"][name] = sha(data)
    for rel in HOOK_FILES:
        if rel != "hooks.json":
            new["files"][rel] = sha(changes[rel][1] if rel in changes else hooks.read_file(home / rel))
    marker = app / METADATA
    raw = hooks.read_file(marker)
    if raw != hooks.encode(new):
        plan[marker] = raw, hooks.encode(new)
    return plan


def remove_stop(doc, script):
    groups = doc.get("hooks", {}).get("Stop", [])
    if not isinstance(groups, list):
        raise ValueError("Invalid hooks.Stop")
    # Remove a single matching handler and leave other commands in the group.
    for group in reversed(groups):
        if not isinstance(group, dict) or not isinstance(group.get("hooks"), list):
            raise ValueError("Invalid Stop handler")
        for item in group["hooks"]:
            if hooks.is_ours(item, script) and item.get("statusMessage") == "Codex 永动控制台":
                group["hooks"].remove(item)
                if not group["hooks"] and set(group) == {"hooks"}:
                    groups.remove(group)
                return True
    return False


def remove_plan(home, app, link, previous):
    import base64
    if not previous:
        raise ValueError(say("没有找到安装记录，未改动任何文件。", "No install record. Files were left untouched."))
    plan = {}
    # An abnormal exit can leave the Stop hook enabled after a crash. Preserve
    # every setting and pause only that flag before restoring legacy scripts.
    settings_path = home / "ralph-loop-config.json"
    raw = hooks.read_file(settings_path)
    settings = hooks.load_object(raw, settings_path.name)
    if settings.get("enabled") is True:
        settings["enabled"] = False
        plan[settings_path] = raw, hooks.encode(settings)
    if previous.get("originalStop"):
        saved = previous["originalStop"]
        field = saved.get("field")
        script = home / "hooks/ralph-stop-hook.mjs"
        raw = hooks.read_file(home / "hooks.json")
        doc = hooks.load_object(raw, "hooks.json")
        if field in ("command", "commandWindows") and hooks.is_ours({"type": "command", "command": saved.get("command")}, script):
            for group in doc.get("hooks", {}).get("Stop", []):
                for item in group.get("hooks", []):
                    if item.get(field) == private_command(home, app):
                        item[field] = saved["command"]
                        plan[home / "hooks.json"] = raw, hooks.encode(doc)
    elif previous.get("addedStop"):
        raw = hooks.read_file(home / "hooks.json")
        doc = hooks.load_object(raw, "hooks.json")
        if remove_stop(doc, home / "hooks/ralph-stop-hook.mjs"):
            plan[home / "hooks.json"] = raw, hooks.encode(doc)
    # Never use file paths from metadata. Only touch exact known files whose
    # content still matches what this installation wrote.
    for rel in (*HOOK_FILES, *PROGRAMS, link.name):
        if rel == "hooks.json":
            continue
        path = link if rel == link.name else (home if rel in HOOK_FILES else app) / rel
        old = hooks.read_file(path)
        if old is None or sha(old) != previous["files"].get(rel):
            continue
        original = previous["originals"].get(rel) if rel in HOOK_FILES else None
        data = base64.b64decode(original, validate=True) if original is not None else None
        if old != data:
            plan[path] = old, data
    plan[app / METADATA] = hooks.read_file(app / METADATA), None
    return plan


def write(path, data):
    if data is None:
        path.unlink()
    else:
        hooks.atomic_write(path, data)


def transact(home, app, link, removing):
    for directory in (home, home / "hooks", home / "ralph-backups", app.parent, app, app / "runtime"):
        hooks.check_path(directory)
    old_reg = read_registry()
    previous = installed(hooks.read_file(app / METADATA))
    if old_reg and (not previous or old_reg.get("InstallLocation") != str(app)):
        raise ValueError(say("安装登记冲突，未覆盖其他程序。", "Another product owns this installation entry."))
    plan = (remove_plan if removing else install_plan)(home, app, link, previous)
    new_reg = {} if removing else registry_values(app)
    folder = home / "ralph-backups" / (datetime.now().strftime("%Y%m%d-%H%M%S-") + uuid.uuid4().hex[:8])
    if not removing:
        for target, (old, _) in plan.items():
            if old is not None:
                name = target.relative_to(home) if home in target.parents else Path("CodexPilot") / (target.relative_to(app) if app in target.parents else target.name)
                hooks.atomic_write(folder / name, old)
    written = []
    try:
        for target, (old, data) in plan.items():
            if hooks.read_file(target) != old:
                raise ValueError(say("安装期间文件有变动，请重试。", "A file changed during installation. Retry."))
            write(target, data)
            written.append(target)
        try:
            update_registry(new_reg, old_reg)
        except BaseException:
            update_registry(old_reg, new_reg)
            raise
    except BaseException:
        for target in reversed(written):
            old, data = plan[target]
            if hooks.read_file(target) == data:
                write(target, old)
        raise
    if removing:
        with contextlib.suppress(OSError):
            (app / "runtime").rmdir()
        with contextlib.suppress(OSError):
            app.rmdir()  # only when empty


def execute(removing):
    if sys.version_info < (3, 9):
        raise ValueError(say("需要 Python 3.9 或更高版本。", "Python 3.9 or newer is required."))
    home, app, link = locations()
    with exclusive(home):
        transact(home, app, link, removing)
        if removing:
            # Remove only our exact per-user startup entry, never another command.
            with contextlib.suppress(OSError):
                with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Software\Microsoft\Windows\CurrentVersion\Run",
                                    0, winreg.KEY_QUERY_VALUE | winreg.KEY_SET_VALUE) as key:
                    if winreg.QueryValueEx(key, "CodexPilot")[0] == f'"{app / EXE}" --startup':
                        winreg.DeleteValue(key, "CodexPilot")


def main():
    mode = sys.argv[1] if len(sys.argv) == 2 else ""
    standalone = mode == "--uninstall"
    if mode not in ("--install", "--remove", "--uninstall"):
        return 2
    message = ctypes.windll.user32.MessageBoxW
    if standalone:
        question = say("卸载 Codex Pilot？会保留对话、模板和配置。", "Remove Codex Pilot? Conversations, presets and settings will be kept.")
        if message(None, question, PRODUCT, 0x124) != 6:
            return 0
    try:
        execute(mode != "--install")
    except Exception as exc:
        if standalone:
            message(None, str(exc), PRODUCT, 0x10)
        else:
            sys.stderr.reconfigure(encoding="utf-8")
            print(str(exc), file=sys.stderr)
        return 1
    if standalone:
        message(None, say("已卸载，配置和模板已保留。", "Uninstalled. Settings and presets were kept."), PRODUCT, 0x40)
    return 0


if __name__ == "__main__":
    sys.exit(main())

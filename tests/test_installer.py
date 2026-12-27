"""Offline setup tests. Run with python -I -B tests/test_installer.py.

All files live under a fresh directory inside dist/. The deployment module
receives an in-memory registry substitute before it is imported. No installer,
application, CLI, browser, package manager or real shortcut is launched.
"""
import importlib.util
import json
import os
from pathlib import Path
import shutil
import stat
import sys
import tempfile
import types
import unittest
from unittest.mock import patch


ROOT = Path(__file__).resolve().parents[1]


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def forbidden(*args, **kwargs):
    raise AssertionError("The test attempted to resolve a real profile or registry.")


def put_json(path, obj):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(obj, ensure_ascii=False), encoding="utf-8")


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def files(folder):
    return {p.relative_to(folder): p.read_bytes() for p in folder.rglob("*") if p.is_file()}


@unittest.skipUnless(os.name == "nt", "Windows installer")
class InstallerTests(unittest.TestCase):
    def setUp(self):
        dist = ROOT / "dist"
        dist.mkdir(exist_ok=True)
        self.assertFalse(dist.lstat().st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT)
        temp = tempfile.TemporaryDirectory(prefix="installer-test-", dir=dist)
        self.addCleanup(temp.cleanup)
        sandbox = Path(temp.name)
        self.assertEqual(sandbox.resolve().parent, dist.resolve())
        self.profile = sandbox / "test-user"
        self.home = self.profile / ".codex"
        self.app = self.profile / "local" / "Programs" / "CodexPilot"
        self.link = self.profile / "desktop" / "Codex Pilot.lnk"
        self.config = self.home / "ralph-loop-config.json"
        self.hooks_file = self.home / "hooks.json"
        self.stage = sandbox / "embedded"
        (self.stage / "hooks").mkdir(parents=True)
        shutil.copyfile(ROOT / "install_hooks.py", self.stage / "install_hooks.py")
        shutil.copyfile(ROOT / "installer" / "pilot_deploy.py", self.stage / "pilot_deploy.py")
        helper = load("fixture_hooks", self.stage / "install_hooks.py")
        for name in helper.LEGACY:
            shutil.copyfile(ROOT / "hooks" / name, self.stage / "hooks" / name)
        fake_registry = types.ModuleType("winreg")
        fake_registry.__getattr__ = forbidden
        with patch.dict(sys.modules, {"install_hooks": helper, "winreg": fake_registry}), patch.object(sys, "path", sys.path[:]):
            self.deploy = load("fixture_installer", self.stage / "pilot_deploy.py")
        self.assertIs(self.deploy.winreg, fake_registry)
        self.deploy.folder = self.deploy.locations = self.deploy.exclusive = forbidden
        self.registry = {}
        self.deploy.read_registry = lambda: dict(self.registry)
        self.deploy.update_registry = self.store_registry
        (self.stage / self.deploy.EXE).write_bytes(b"test-only executable placeholder")
        (self.stage / self.link.name).write_bytes(b"test-only shortcut placeholder")
        self.original = {
            "enabled": True, "defaultPrompt": "保留这一行\nsecond line",
            "threads": {"fixture": {"enabled": True, "maxLoops": 7}},
            "presets": [{"name": "template", "prompt": "fixture body"}],
        }
        self.other_hooks = {"hooks": {
            "Stop": [{"hooks": [{"type": "command", "command": "other-tool.exe"}]}],
            "PreToolUse": [{"hooks": [{"type": "command", "command": "another-tool.exe"}]}],
        }}

    def store_registry(self, new, old):
        self.registry.clear()
        self.registry.update(new)

    def deploy_files(self, remove=False):
        self.deploy.transact(self.home, self.app, self.link, remove)

    def test_fresh_install_repeat_and_selective_uninstall(self):
        self.deploy_files()
        self.deploy_files()
        self.assertEqual(len(read_json(self.hooks_file)["hooks"]["Stop"]), 1)
        self.assertFalse(read_json(self.config)["enabled"])
        self.assertEqual(self.registry["InstallLocation"], str(self.app))
        self.assertTrue(self.link.is_file())
        self.assertFalse((self.home / "hooks" / "ralph-daemon.pid").exists())
        unrelated = self.app / "mine.txt"
        unrelated.write_bytes(b"keep")
        changed = self.home / "hooks" / "ralph-helper.py"
        changed.write_bytes(b"locally edited")
        config = self.config.read_bytes()
        self.deploy_files(remove=True)
        self.assertFalse((self.app / self.deploy.EXE).exists())
        self.assertFalse(self.link.exists())
        self.assertFalse(self.registry)
        self.assertEqual(unrelated.read_bytes(), b"keep")
        self.assertEqual(changed.read_bytes(), b"locally edited")
        self.assertEqual(self.config.read_bytes(), config)
        self.assertEqual(read_json(self.hooks_file)["hooks"]["Stop"], [])

    def test_update_keeps_customized_shortcut_and_pilot_preferences(self):
        self.deploy_files()
        prefs = self.home / "pilot-settings.json"
        prefs.write_bytes(b'{"autoCheck":false,"proxyRecovery":false}')
        self.link.write_bytes(b"custom desktop link")
        (self.stage / self.deploy.EXE).write_bytes(b"updated")
        self.deploy_files()
        self.assertEqual((self.app / self.deploy.EXE).read_bytes(), b"updated")
        self.assertEqual(self.link.read_bytes(), b"custom desktop link")
        self.deploy_files(remove=True)
        self.assertEqual(self.link.read_bytes(), b"custom desktop link")
        self.assertEqual(prefs.read_bytes(), b'{"autoCheck":false,"proxyRecovery":false}')

    def test_backup_upgrade_and_restore_other_handlers(self):
        put_json(self.config, self.original)
        put_json(self.hooks_file, self.other_hooks)
        self.deploy_files()
        self.assertEqual(read_json(self.config), dict(self.original, enabled=False))
        backups = list((self.home / "ralph-backups").glob("*/ralph-loop-config.json"))
        self.assertEqual(len(backups), 1)
        self.assertEqual(read_json(backups[0]), self.original)
        before = (self.app / self.deploy.EXE).read_bytes()
        (self.stage / self.deploy.EXE).write_bytes(b"new version")
        self.deploy_files()
        self.assertEqual((self.app / self.deploy.EXE).read_bytes(), b"new version")
        self.assertTrue(any(p.read_bytes() == before for p in
                            (self.home / "ralph-backups").glob("*/CodexPilot/" + self.deploy.EXE)))
        self.deploy_files(remove=True)
        self.assertEqual(read_json(self.hooks_file), self.other_hooks)
        self.assertEqual(read_json(self.config), dict(self.original, enabled=False))

    def test_foreign_name_conflicts_never_overwrite(self):
        for path in (self.link, self.app / self.deploy.EXE, self.home / "hooks" / "ralph-daemon.mjs"):
            with self.subTest(file=path.name):
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b"unrelated")
                before = files(self.profile)
                with self.assertRaises(ValueError):
                    self.deploy_files()
                self.assertEqual(files(self.profile), before)
                self.assertFalse(self.registry)
                path.unlink()

    def test_registration_failure_rolls_back(self):
        put_json(self.config, self.original)
        put_json(self.hooks_file, self.other_hooks)

        def fail_once(new, old):
            self.store_registry(new, old)
            if new:
                raise OSError("simulated registration failure")

        self.deploy.update_registry = fail_once
        with self.assertRaises(OSError):
            self.deploy_files()
        self.assertEqual(read_json(self.config), self.original)
        self.assertEqual(read_json(self.hooks_file), self.other_hooks)
        self.assertFalse(self.registry)
        self.assertFalse(self.link.exists())
        self.assertFalse((self.app / self.deploy.METADATA).exists())
        self.assertFalse((self.app / self.deploy.EXE).exists())
        self.assertFalse((self.home / "hooks" / "ralph-helper.py").exists())

    def test_keeps_preexisting_standalone_hooks(self):
        helpers = self.deploy.hooks
        helpers.apply(self.home, helpers.plan(self.home))
        before = files(self.home)
        self.deploy_files()
        self.deploy_files(remove=True)
        self.assertEqual(files(self.home), before)

    def test_invalid_config_is_not_reset(self):
        self.home.mkdir(parents=True)
        self.config.write_bytes(b'{"enabled":true,"enabled":false}')
        before = files(self.profile)
        with self.assertRaises(ValueError):
            self.deploy_files()
        self.assertEqual(files(self.profile), before)
        self.assertFalse(self.registry)


if __name__ == "__main__":
    unittest.main(verbosity=2)

"""Exercise portal negotiation with a fake portal and real Linux token files."""
import importlib.util
import os
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
from unittest.mock import MagicMock, patch
import unittest

source = Path(__file__).resolve().parents[2] / "Desktop.Linux/Wayland/portal.py"
fake_modules = {name: MagicMock() for name in ("dbus", "dbus.mainloop", "dbus.mainloop.glib",
                                               "gi", "gi.repository")}
with patch.dict(sys.modules, fake_modules):
    spec = importlib.util.spec_from_file_location("portal", source)
    p = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(p)
p.dbus.UInt32 = int
p.dbus.ObjectPath = str


class StopAfterGrant(Exception):
    pass


class RestoreTests(unittest.TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        env = patch.dict(os.environ, {"XDG_STATE_HOME": tmp.name})
        env.start()
        self.addCleanup(env.stop)

    def connect(self, token, *, scope="a", devices=3, version=4, denied=False):
        d = p.Desktop.__new__(p.Desktop)
        d.portal, d.bus, d.cast, d.remote = [MagicMock() for _ in range(4)]
        props = MagicMock()
        props.Get.side_effect = lambda _iface, key: devices if key == "AvailableDeviceTypes" else version
        calls = {}
        def request(method, *args, **options):
            if method in (d.cast.CreateSession, d.remote.CreateSession):
                return {"session_handle": "/s"}
            if method in (d.cast.Start, d.remote.Start):
                if denied:
                    raise PermissionError()
                return {"streams": [(1, {})], "restore_token": token}
            calls["cast" if method == d.cast.SelectSources else "remote"] = options
        d.request = request
        d.cast.OpenPipeWireRemote.side_effect = StopAfterGrant()
        with patch.object(p.dbus, "Interface", return_value=props), patch.object(sys, "argv", ["-c", scope]):
            with self.assertRaises(PermissionError if denied else StopAfterGrant):
                d.start()
        return calls

    def test_reconnect_rotation_revocation_and_privacy(self):
        first = self.connect("grant1")
        self.assertEqual(first["remote"]["persist_mode"], 2)
        self.assertNotIn("persist_mode", first["cast"])
        self.assertNotIn("restore_token", first["remote"])
        path, = Path(os.environ["XDG_STATE_HOME"]).rglob("*.token")
        self.assertEqual(path.stat().st_mode & 0o777, 0o600)
        self.assertEqual(self.connect("grant2")["remote"]["restore_token"], "grant1")
        self.assertEqual(self.connect(None)["remote"]["restore_token"], "grant2")
        self.assertNotIn("restore_token", self.connect("next")["remote"])

    def test_attended_older_portals_and_cross_organization(self):
        self.connect("grant1")
        self.assertNotIn("persist_mode", self.connect(None, scope="")["remote"])
        self.assertNotIn("persist_mode", self.connect(None, version=1)["remote"])
        self.assertNotIn("restore_token", self.connect("other", scope="b")["remote"])
        self.assertEqual(self.connect("again")["remote"]["restore_token"], "grant1")

    def test_cast_only_and_denial(self):
        self.connect("rd")
        cast = self.connect("cast", devices=0)["cast"]
        self.assertNotIn("restore_token", cast)
        self.assertEqual(cast["persist_mode"], 2)
        self.assertEqual(self.connect("cast2", devices=0)["cast"]["restore_token"], "cast")
        self.connect(None, denied=True)
        self.assertNotIn("restore_token", self.connect(None)["remote"])

    def test_concurrent_request_leaves_first_grant_intact(self):
        with p.remembered_grant("a", "RemoteDesktop") as path:
            p.save_token(path, "first")
            self.assertNotIn("persist_mode", self.connect("second")["remote"])
            self.assertEqual(p.take_token(path), "first")

if __name__ == "__main__":
    unittest.main()

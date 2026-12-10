"""Bridge a single viewer to its local user's desktop portal and PipeWire stream."""
from contextlib import contextmanager
import fcntl
import hashlib
import os
from pathlib import Path
import stat
import tempfile
import json
import struct
import sys
import threading
import time
import uuid

import dbus
from dbus.mainloop.glib import DBusGMainLoop
import gi
gi.require_version("Gst", "1.0")
gi.require_version("GstVideo", "1.0")
from gi.repository import GLib, Gst, GstVideo

NAME = "org.freedesktop.portal.Desktop"
ROOT = "/org/freedesktop/portal/desktop"
PREFIX = "org.freedesktop.portal."

CMD_MOVE = "move"
CMD_BUTTON = "button"
CMD_WHEEL = "wheel"
CMD_KEY = "key"
CMD_RELEASE = "release"


def write_frame(sample, output):
    caps = sample.get_caps()
    info = GstVideo.VideoInfo.new_from_caps(caps)
    buffer = sample.get_buffer()
    meta = GstVideo.buffer_get_video_meta(buffer)
    stride = meta.stride[0] if meta else info.stride[0]
    offset = meta.offset[0] if meta else info.offset[0]
    row = info.width * 4
    pixels = buffer.extract_dup(offset, (info.height - 1) * stride + row)
    if stride != row:
        pixels = b"".join(pixels[y * stride:y * stride + row] for y in range(info.height))
    if len(pixels) != row * info.height:
        raise ValueError("Incomplete PipeWire frame")
    output.write(struct.pack("<II", info.width, info.height))
    output.write(pixels)
    return info.width, info.height



@contextmanager
def remembered_grant(scope, kind):
    """Serialize single-use tokens only during selection and authorization."""
    if not scope:
        yield None
        return
    lock = None
    token_file = None
    try:
        root = Path(os.environ.get("XDG_STATE_HOME") or (Path.home() / ".local/state"))
        folder = root / "remotely" / "portal"
        folder.mkdir(parents=True, mode=0o700, exist_ok=True)
        info = folder.lstat()
        if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
            raise OSError("private state directory required")
        key = hashlib.sha256((scope + ":" + kind).encode()).hexdigest()
        lock = os.fdopen(os.open(folder / (key + ".lock"),
                                 os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW, 0o600), "r+")
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        token_file = folder / (key + ".token")
    except OSError:
        print("Shared grant unavailable; requesting consent for this session.", file=sys.stderr)
    try:
        yield token_file
    finally:
        if lock:
            lock.close()


def take_token(path):
    try:
        with path.open(encoding="utf-8") as reader:
            token = reader.read(4097)
        path.unlink()
        return token if 0 < len(token) <= 4096 else None
    except FileNotFoundError:
        return None


def save_token(path, token):
    if not token:
        print("Portal did not issue a reusable grant.", file=sys.stderr)
        return
    with tempfile.NamedTemporaryFile(mode="w", dir=path.parent, delete=False, encoding="utf-8") as out:
        try:
            out.write(str(token))
            out.flush()
            os.replace(out.name, path)
        finally:
            Path(out.name).unlink(missing_ok=True)
    print("Wayland sharing grant saved.", file=sys.stderr)

class Desktop:
    def __init__(self):
        self.bus = dbus.SessionBus()
        self.portal = self.bus.get_object(NAME, ROOT)
        self.cast = dbus.Interface(self.portal, PREFIX + "ScreenCast")
        self.remote = dbus.Interface(self.portal, PREFIX + "RemoteDesktop")
        self.session = None
        self.devices = 0
        self.size = None
        self.pixel_size = None
        # Mutter's absolute pointer API uses stream pixels and applies the monitor scale itself.
        self.mutter_coordinates = self.bus.name_has_owner("org.gnome.Mutter.ScreenCast")
        self.pressed = set()
        self.pipeline = None
        self.loop = GLib.MainLoop()
        self.request_loop = None
        self.closed = False

    def request(self, method, *args, **options):
        # Subscribe before issuing the request: the response can arrive immediately.
        token = "remotely" + uuid.uuid4().hex
        sender = self.bus.get_unique_name()[1:].replace(".", "_")
        path = f"{ROOT}/request/{sender}/{token}"
        result = []
        loop = self.request_loop = GLib.MainLoop()

        def response(code, values):
            result.append((code, values))
            loop.quit()

        signal = self.bus.add_signal_receiver(response, "Response", PREFIX + "Request",
                                              bus_name=NAME, path=path)
        try:
            method(*args, dict(options, handle_token=token))
            loop.run()
        finally:
            signal.remove()
            self.request_loop = None
        if self.closed:
            raise RuntimeError("Desktop sharing ended during authorization")
        code, values = result[0]
        if code:
            raise RuntimeError(f"Desktop portal request ended with code {code}")
        return values

    def start(self):
        # Watch the pipe even while a portal dialog is open and the main loop is nested.
        GLib.io_add_watch(0, GLib.IO_HUP | GLib.IO_ERR,
                          lambda *_: self.stop("Viewer disconnected"))
        props = dbus.Interface(self.portal, "org.freedesktop.DBus.Properties")
        try:
            available = int(props.Get(PREFIX + "RemoteDesktop", "AvailableDeviceTypes")) & 3
        except dbus.DBusException as error:
            if error.get_dbus_name() not in (
                "org.freedesktop.DBus.Error.InvalidArgs", "org.freedesktop.DBus.Error.UnknownInterface",
                "org.freedesktop.DBus.Error.UnknownProperty"):
                raise
            available = 0
        interface = self.remote if available else self.cast
        created = self.request(interface.CreateSession, session_handle_token="s" + uuid.uuid4().hex)
        self.session = dbus.ObjectPath(created["session_handle"])
        self.bus.add_signal_receiver(lambda *args: self.stop("Desktop sharing ended"),
                                     "Closed", PREFIX + "Session", bus_name=NAME, path=self.session)
        kind = "RemoteDesktop" if available else "ScreenCast"
        scope = sys.argv[1] if len(sys.argv) == 2 else ""
        if scope:
            try:
                version = int(props.Get(PREFIX + kind, "version"))
            except dbus.DBusException:
                version = 0
            if version < (2 if available else 4):
                print(kind + " does not support persistent grants.", file=sys.stderr)
                scope = ""
        with remembered_grant(scope, kind) as path:
            options = {}
            if path is not None:
                try:
                    previous = take_token(path)
                    options["persist_mode"] = dbus.UInt32(2)
                    if previous:
                        options["restore_token"] = previous
                except OSError:
                    path = None
                    print("Cannot read saved grant; using interactive sharing.", file=sys.stderr)
            if available:
                self.request(self.remote.SelectDevices, self.session, types=dbus.UInt32(available), **options)
            self.request(self.cast.SelectSources, self.session, types=dbus.UInt32(1), multiple=False,
                         **({} if available else options))
            grant = self.request(interface.Start, self.session, "")
            streams = grant.get("streams")
            if not streams:
                raise RuntimeError(
                    "The desktop portal returned no shared screen. Reconnect and select a monitor "
                    "in the desktop sharing dialog."
                )
            self.node, stream = streams[0]
            if path is not None:
                try:
                    save_token(path, grant.get("restore_token"))
                except OSError:
                    print("Cannot save grant; next connection may ask again.", file=sys.stderr)
        self.devices = int(grant.get("devices", 0))
        self.size = stream.get("size")
        remote_fd = self.cast.OpenPipeWireRemote(self.session, {}).take()
        self.pipeline = Gst.parse_launch(
            f"pipewiresrc fd={remote_fd} path={int(self.node)} ! videoconvert ! "
            "video/x-raw,format=BGRx ! appsink name=frames max-buffers=1 drop=true sync=false")
        bus = self.pipeline.get_bus()
        bus.add_signal_watch()
        bus.connect("message::error", lambda _, msg: self.stop(str(msg.parse_error()[0]), fatal=True))
        bus.connect("message::eos", lambda *_: self.stop("PipeWire stream ended"))
        self.pipeline.set_state(Gst.State.PLAYING)
        threading.Thread(target=self.write_frames, daemon=True).start()
        threading.Thread(target=self.read_commands, daemon=True).start()
        self.loop.run()

    def stop(self, reason, fatal=False):
        print(("ERROR: " if fatal else "") + reason, file=sys.stderr, flush=True)
        self.closed = True
        if self.request_loop:
            self.request_loop.quit()
        self.loop.quit()
        return False

    def write_frames(self):
        # stdout: little-endian width, height, then tightly packed BGRx rows.
        sink = self.pipeline.get_by_name("frames")
        output = sys.stdout.buffer
        try:
            while True:
                sample = sink.emit("try-pull-sample", 200 * Gst.MSECOND)
                if sample is None:
                    output.write(struct.pack("<II", 0, 0))
                else:
                    pixels = write_frame(sample, output)
                    if pixels != self.pixel_size:
                        self.pixel_size = pixels
                        print(f"Pointer geometry: frame={pixels}, portal={self.size}, "
                              f"mutter={self.mutter_coordinates}", file=sys.stderr, flush=True)
                output.flush()
                time.sleep(1 / 30)
        except Exception as error:
            GLib.idle_add(self.stop, str(error), True)

    def read_commands(self):
        try:
            for line in sys.stdin:
                GLib.idle_add(self.input, json.loads(line))
        finally:
            GLib.idle_add(self.stop, "Viewer disconnected")

    def input(self, command):
        kind, *args = command
        prefix = (self.session, {})
        if kind == CMD_MOVE and self.devices & 2:
            dimensions = self.pixel_size if self.mutter_coordinates else (self.size or self.pixel_size)
            if not dimensions:
                return
            width, height = dimensions
            self.remote.NotifyPointerMotionAbsolute(*prefix, self.node,
                                                    args[0] * (width - 1), args[1] * (height - 1))
        elif kind == CMD_BUTTON and self.devices & 2:
            self.remote.NotifyPointerButton(*prefix, *args)
        elif kind == CMD_WHEEL and self.devices & 2:
            self.remote.NotifyPointerAxisDiscrete(*prefix, 0, args[0])
        elif kind == CMD_KEY and self.devices & 1:
            symbol, down = args
            self.remote.NotifyKeyboardKeysym(*prefix, symbol, down)
            if down:
                self.pressed.add(symbol)
            else:
                self.pressed.discard(symbol)
        elif kind == CMD_RELEASE and self.devices & 1:
            for symbol in self.pressed:
                self.remote.NotifyKeyboardKeysym(*prefix, symbol, 0)
            self.pressed.clear()
        return False

    def close(self):
        if self.pipeline:
            self.pipeline.set_state(Gst.State.NULL)
        if self.session:
            self.bus.get_object(NAME, self.session).Close(dbus_interface=PREFIX + "Session")


if __name__ == "__main__":
    DBusGMainLoop(set_as_default=True)
    Gst.init(None)
    desktop = Desktop()
    try:
        desktop.start()
    except Exception as error:
        print(f"ERROR: {type(error).__name__}: {error}", file=sys.stderr, flush=True)
        raise SystemExit(1) from error
    finally:
        desktop.close()

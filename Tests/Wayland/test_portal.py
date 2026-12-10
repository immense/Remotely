"""Run with dbus-run-session -- /usr/bin/python3 Tests/Wayland/test_portal.py on a Linux client."""
import io
import os
import dbus
from dbus.mainloop.glib import DBusGMainLoop
from pathlib import Path
import struct
import sys
import unittest
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "Desktop.Linux" / "Wayland"))
from portal import Desktop, Gst, GstVideo, PREFIX, ROOT, write_frame


class PortalTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        Gst.init(None)

    def test_padded_frame_with_offset(self):
        data = b"head" + b"12345678" + b"pad!" + b"abcdefgh"
        buf = Gst.Buffer.new_wrapped(data)
        GstVideo.buffer_add_video_meta_full(buf, GstVideo.VideoFrameFlags.NONE,
                                            GstVideo.VideoFormat.BGRX, 2, 2, 1,
                                            [4, 0, 0, 0], [12, 0, 0, 0])
        caps = Gst.Caps.from_string("video/x-raw,format=BGRx,width=2,height=2,framerate=30/1")
        output = io.BytesIO()
        write_frame(Gst.Sample.new(buf, caps, None, None), output)
        self.assertEqual(output.getvalue(), struct.pack("<II", 2, 2) + b"12345678abcdefgh")

    def test_gstreamer_pipeline(self):
        pipeline = Gst.parse_launch("videotestsrc num-buffers=1 pattern=red ! videoconvert ! "
                                    "video/x-raw,format=BGRx,width=3,height=2 ! appsink name=sink")
        try:
            pipeline.set_state(Gst.State.PLAYING)
            sample = pipeline.get_by_name("sink").emit("try-pull-sample", Gst.SECOND)
            output = io.BytesIO()
            self.assertEqual(write_frame(sample, output), (3, 2))
            self.assertEqual(len(output.getvalue()), 8 + 3 * 2 * 4)
            self.assertEqual(output.getvalue()[8:11], bytes([0, 0, 255]))
        finally:
            pipeline.set_state(Gst.State.NULL)

    @unittest.skipUnless(os.environ.get("DBUS_SESSION_BUS_ADDRESS"), "run under dbus-run-session")
    def test_immediate_portal_response_and_denial(self):
        # Use two private connections so no real desktop portal is needed.
        DBusGMainLoop(set_as_default=True)
        desktop = Desktop.__new__(Desktop)
        desktop.bus = dbus.SessionBus(private=True)
        desktop.closed = False
        sender = dbus.SessionBus(private=True)
        prefix = desktop.bus.get_unique_name()[1:].replace(".", "_")

        def respond(code, options):
            path = f"{ROOT}/request/{prefix}/{options['handle_token']}"
            signal = dbus.lowlevel.SignalMessage(path, PREFIX + "Request", "Response")
            signal.append(code, {"devices": dbus.UInt32(3)}, signature="ua{sv}")
            sender.send_message(signal)
            sender.flush()

        try:
            with patch("portal.NAME", sender.get_unique_name()):
                self.assertEqual(desktop.request(respond, 0)["devices"], 3)
                with self.assertRaisesRegex(RuntimeError, "code 1"):
                    desktop.request(respond, 1)
        finally:
            sender.close()
            desktop.bus.close()

    def test_grants_and_scaled_coordinates(self):
        desktop = Desktop.__new__(Desktop)
        desktop.session, desktop.node = "/session", 42
        desktop.size, desktop.pixel_size = (800, 600), (1600, 1200)
        desktop.mutter_coordinates = False
        desktop.remote, desktop.pressed = Mock(), set()
        desktop.devices = 0
        desktop.input(["move", 1, 1])
        desktop.input(["key", 65, 1])
        self.assertEqual(desktop.remote.mock_calls, [])
        desktop.devices = 2
        desktop.input(["move", 1, 1])
        desktop.remote.NotifyPointerMotionAbsolute.assert_called_once_with("/session", {}, 42, 799, 599)
        desktop.input(["key", 65, 1])
        desktop.remote.NotifyKeyboardKeysym.assert_not_called()
        desktop.devices = 1
        desktop.input(["key", 65, 1])
        desktop.input(["release"])
        desktop.remote.NotifyKeyboardKeysym.assert_called_with("/session", {}, 65, 0)


if __name__ == "__main__":
    unittest.main()

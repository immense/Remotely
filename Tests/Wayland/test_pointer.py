import unittest
from unittest.mock import Mock
from test_restore import p


class PointerTests(unittest.TestCase):
    def test_coordinate_spaces(self):
        d = p.Desktop.__new__(p.Desktop)
        d.remote = Mock()
        d.devices = 2
        d.node, d.session = 42, "/session"
        for mutter, logical, frame, position, expected in [
            (True, (1920,1080), (3840,2160), (.5,.5), (1919.5,1079.5)),
            (True, (1920,1080), (3840,2160), (1,1), (3839,2159)),
            (True, (1920,1080), (1920,1080), (1,1), (1919,1079)),
            (True, (1920,1080), None, (.5,.5), None),
            (False, (1920,1080), (3840,2160), (1,1), (1919,1079)),
            (False, None, (1280,720), (1,1), (1279,719)),
        ]:
            with self.subTest(mutter=mutter, frame=frame, position=position):
                d.mutter_coordinates, d.size, d.pixel_size = mutter, logical, frame
                d.remote.reset_mock()
                d.input(["move", *position])
                if expected is None:
                    d.remote.NotifyPointerMotionAbsolute.assert_not_called()
                else:
                    d.remote.NotifyPointerMotionAbsolute.assert_called_once_with("/session", {}, 42, *expected)


if __name__ == "__main__":
    unittest.main()

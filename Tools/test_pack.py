"""Package-safety regression tests. All data below is synthetic."""
import tempfile
import unittest
from pathlib import Path
import pack


class PackageSafetyTests(unittest.TestCase):
    def test_local_files_excluded(self):
        for name in ("secrets.h", "Secrets.local.h", ".env", "old.zip", "private.key"):
            self.assertTrue(pack.is_excluded(name), name)
        self.assertFalse(pack.is_excluded("secrets.h.example"))

    def verify_archive(self, payload, required=("LICENSE",), should_pass=False):
        with tempfile.TemporaryDirectory() as folder:
            target = Path(folder) / "test.zip"
            target.write_bytes(b"synthetic")
            contents = {"LICENSE": b"MIT", "sample.ino": payload}
            if should_pass:
                pack.verify(str(target), contents, required)
                self.assertTrue(target.exists())
            else:
                with self.assertRaises(SystemExit):
                    pack.verify(str(target), contents, required)
                self.assertFalse(target.exists())

    def test_placeholders_allowed(self):
        self.verify_archive(b'device.begin("YOUR_SSID", "YOUR_PASSWORD");', should_pass=True)

    def test_literal_ssid_rejected(self):
        self.verify_archive(b'device.begin("DUMMY_TEST_SSID", "YOUR_PASSWORD");')

    def test_literal_password_rejected(self):
        self.verify_archive(b'device.begin("YOUR_SSID", "DUMMY_TEST_PASSWORD");')

    def test_literal_wifi_macro_rejected(self):
        self.verify_archive(b'#define WIFI_PASS "DUMMY_TEST_MACRO"')

    def test_missing_license_rejected(self):
        self.verify_archive(b'', required=("absent-license",))


if __name__ == "__main__":
    unittest.main()

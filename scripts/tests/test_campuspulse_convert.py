"""Tests of deploy/pi/campuspulse-convert.py, the Pi's document converter (CampusPulse-ro/api#86), with a stand-in for
LibreOffice: the protocol (greeting, version, refusals), the PDF, LibreOffice's failures and the time limit.

Run: python3 -m unittest discover -s scripts/tests -v
"""

import importlib.util
import io
import os
import pathlib
import stat
import sys
import tempfile
import time
import unittest
from unittest import mock

HERE = pathlib.Path(__file__).resolve().parent
SCRIPT = HERE.parent.parent / "deploy" / "pi" / "campuspulse-convert.py"
_spec = importlib.util.spec_from_file_location("campuspulse_convert", SCRIPT)
convert = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(convert)

# A stand-in for soffice: does what the file "mode" beside it says. ok writes the PDF (with the profile's settings in it,
# so a test can read them), load exits 0 without one, crash exits 1, hang starts a child and waits (the time limit's).
FAKE_SOFFICE = """#!/bin/sh
here=$(dirname "$0")
prev=""
for a; do
  [ "$prev" = "--outdir" ] && outdir=$a
  case $a in -env:UserInstallation=file://*) profile=${a#-env:UserInstallation=file://};; esac
  prev=$a
  source=$a
done
case $(cat "$here/mode") in
  ok) name=$(basename "$source"); { printf '%%PDF-1.4\\n'; cat "$profile/user/registrymodifications.xcu"; } > "$outdir/${name%.*}.pdf";;
  load) exit 0;;
  crash) exit 1;;
  hang) sleep 30 & echo $! > "$here/child"; wait;;
esac
"""


class ConverterTests(unittest.TestCase):
    def setUp(self):
        self.program = tempfile.mkdtemp(prefix="cp-convert-test-")
        soffice = os.path.join(self.program, "soffice")
        with open(soffice, "w", encoding="utf-8") as script:
            script.write(FAKE_SOFFICE)
        os.chmod(soffice, stat.S_IRWXU)
        with open(os.path.join(self.program, "soffice.bin"), "wb"):
            pass
        with open(os.path.join(self.program, "versionrc"), "w", encoding="utf-8") as rc:
            rc.write("[Version]\nbuildid=680 (Build:1)\n")
        patches = [mock.patch.object(convert, "PROGRAM", self.program), mock.patch.object(convert, "TIMEOUT_SECONDS", 1)]
        for patch in patches:
            patch.start()
            self.addCleanup(patch.stop)

    def tearDown(self):
        for name in os.listdir(self.program):
            os.remove(os.path.join(self.program, name))
        os.rmdir(self.program)

    def mode(self, mode):
        with open(os.path.join(self.program, "mode"), "w", encoding="utf-8") as file:
            file.write(mode)

    def run_once(self, request):
        """One connection, as systemd gives it: the request on stdin, the answer from stdout."""
        answer = io.BytesIO()
        stdin, stdout = io.TextIOWrapper(io.BytesIO(request)), io.TextIOWrapper(answer)
        with mock.patch.object(sys, "stdin", stdin), mock.patch.object(sys, "stdout", stdout), \
                mock.patch.object(sys, "stderr", io.StringIO()):
            convert.main()
        return answer.getvalue()

    def test_it_greets_then_names_its_version(self):
        greeting, version, rest = self.run_once(b"VERSION\n").split(b"\n")
        self.assertEqual(b"READY", greeting)
        self.assertRegex(version.decode(), r"^VERSION 680\(Build:1\)/\d+/[0-9a-f]{8}$")
        self.assertEqual(b"", rest)

    def test_a_part_added_to_libreoffice_changes_its_version(self):
        before = self.run_once(b"VERSION\n")
        with open(os.path.join(self.program, "libswlo.so"), "wb"):
            pass  # Writer installed
        self.assertNotEqual(before, self.run_once(b"VERSION\n"))

    def test_what_it_doesnt_take_is_refused_before_libreoffice_runs(self):
        self.mode("crash")
        for request, refusal in [(b"HELLO\n", b"header"), (b"CONVERT exe 3\nabc", b"type"), (b"CONVERT docx 0\n", b"size"),
                                 (b"CONVERT docx 67108865\n", b"size"), (b"CONVERT docx 10\nabc", b"short"),
                                 (b"CONVERT docx ten\n", b"header")]:
            with self.subTest(request=request):
                self.assertEqual(b"READY\nREFUSED " + refusal + b"\n", self.run_once(request))

    def test_a_file_comes_back_as_its_pdf_converted_with_macros_off(self):
        self.mode("ok")
        answer = self.run_once(b"CONVERT pptx 9\nPK slides")
        greeting, header, pdf = answer.split(b"\n", 2)
        self.assertEqual(b"READY", greeting)
        ok, size, version = header.decode().split(" ")
        self.assertEqual(("OK", len(pdf)), (ok, int(size)))
        self.assertTrue(version.startswith("680(Build:1)/"))
        self.assertTrue(pdf.startswith(b"%PDF-1.4\n"))
        self.assertIn(b'<prop oor:name="DisableMacrosExecution" oor:op="fuse"><value>true</value></prop>', pdf)
        self.assertIn(b'<prop oor:name="MacroSecurityLevel" oor:op="fuse"><value>3</value></prop>', pdf)

    def test_libreoffice_failing_says_how(self):
        for mode, reason in [("load", b"load"), ("crash", b"crash")]:
            with self.subTest(mode=mode):
                self.mode(mode)
                self.assertRegex(self.run_once(b"CONVERT docx 4\nPK..").decode(), r"^READY\nFAILED " + reason.decode() + r" \S+\n$")

    def test_libreoffice_missing_is_a_failure_not_a_traceback(self):
        os.remove(os.path.join(self.program, "soffice"))
        self.assertRegex(self.run_once(b"CONVERT docx 4\nPK..").decode(), r"^READY\nFAILED crash \S+\n$")

    def test_past_its_time_libreoffice_is_killed_with_everything_it_started(self):
        self.mode("hang")
        started = time.monotonic()
        self.assertRegex(self.run_once(b"CONVERT docx 4\nPK..").decode(), r"^READY\nFAILED timeout \S+\n$")
        self.assertLess(time.monotonic() - started, 10)
        with open(os.path.join(self.program, "child"), encoding="utf-8") as file:
            child = int(file.read())
        os.remove(os.path.join(self.program, "child"))
        deadline = time.monotonic() + 5
        while time.monotonic() < deadline:
            try:
                with open(f"/proc/{child}/stat", encoding="utf-8") as proc:
                    if proc.read().rsplit(")", 1)[1].split()[0] == "Z":
                        break  # killed, not yet reaped
            except FileNotFoundError:
                break
            time.sleep(0.05)
        else:
            self.fail("the child LibreOffice started outlived the time limit")


if __name__ == "__main__":
    unittest.main()

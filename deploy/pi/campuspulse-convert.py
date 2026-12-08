#!/usr/bin/python3 -I
"""CampusPulse's document converter (CampusPulse-ro/api#86): one office file in, its PDF out, with LibreOffice headless.

Started by systemd for one connection at a time (campuspulse-convert.socket, Accept=yes, MaxConnections=1, on
127.0.0.1:5096 only; campuspulse-convert@.service runs this with the connection as stdin and stdout), sandboxed there: a
throwaway user, no network, the file system read-only but for its own /tmp, private data hidden, memory and CPU capped, a
hard time limit. Each conversion gets a fresh LibreOffice profile with macros off, which goes with the instance.

The converter speaks first; then each side sends a header line and raw bytes:

  greeting  READY\\n                                           as soon as it runs: a connection systemd turns away
                                                               (another conversion runs) closes without it: "busy"
  request   CONVERT <type> <bytes>\\n <bytes of the file>      type: one of TYPES (the file's extension)
            VERSION\\n
  answer    OK <bytes> <version>\\n <bytes of the PDF>
            FAILED <reason> <version>\\n                         reason: load (LibreOffice couldn't open or export it),
                                                                 timeout, crash
            REFUSED <reason>\\n                                  reason: header, type, size, short (fewer bytes than said)
            VERSION <version>\\n

<version> names the LibreOffice build and its installed parts (it changes when a package is upgraded or added), so the API
can retry a failure once LibreOffice changed. Nothing is logged but the outcome, the type, the sizes and the time taken
(never the content).
"""
import hashlib
import os
import signal
import subprocess
import sys
import tempfile
import time

MAX_BYTES = 64 * 1024 * 1024
TIMEOUT_SECONDS = 60
TYPES = {"doc", "docx", "odt", "rtf", "ppt", "pptx", "odp", "xls", "xlsx", "ods"}
PROGRAM = "/usr/lib/libreoffice/program"

# The fresh profile's settings: no macros at all, whatever a document carries.
PROFILE = """<?xml version="1.0" encoding="UTF-8"?>
<oor:items xmlns:oor="http://openoffice.org/2001/registry" xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
<item oor:path="/org.openoffice.Office.Common/Security/Scripting"><prop oor:name="MacroSecurityLevel" oor:op="fuse"><value>3</value></prop></item>
<item oor:path="/org.openoffice.Office.Common/Security/Scripting"><prop oor:name="DisableMacrosExecution" oor:op="fuse"><value>true</value></prop></item>
</oor:items>
"""


def version():
    """The LibreOffice build: its build id, when its binary was installed, and which of its parts are (installing Writer or
    Calc adds libraries, so files that failed without them are tried again)."""
    build = "unknown"
    try:
        with open(os.path.join(PROGRAM, "versionrc"), encoding="utf-8", errors="replace") as rc:
            for line in rc:
                key, _, value = line.partition("=")
                if key.strip() == "buildid":
                    build = value.strip().replace(" ", "")
        parts = hashlib.sha256("\n".join(sorted(os.listdir(PROGRAM))).encode()).hexdigest()[:8]
        return f"{build}/{int(os.stat(os.path.join(PROGRAM, 'soffice.bin')).st_mtime)}/{parts}"
    except OSError:
        return build


def log(*parts):
    print("campuspulse-convert:", *parts, file=sys.stderr, flush=True)


def answer(out, line, body=None):
    out.write(line.encode("ascii") + b"\n")
    if body is not None:
        with open(body, "rb") as pdf:
            while chunk := pdf.read(1 << 16):
                out.write(chunk)
    out.flush()


def convert(work, source):
    """Runs LibreOffice on the file in its own process group, killed whole at the time limit."""
    profile = os.path.join(work, "profile")
    os.makedirs(os.path.join(profile, "user"))
    with open(os.path.join(profile, "user", "registrymodifications.xcu"), "w", encoding="utf-8") as xcu:
        xcu.write(PROFILE)
    output = os.path.join(work, "out")
    os.makedirs(output)
    command = [os.path.join(PROGRAM, "soffice"), "--headless", "--invisible", "--nologo", "--nodefault", "--nofirststartwizard",
               "--nolockcheck", "--norestore", f"-env:UserInstallation=file://{profile}", "--convert-to", "pdf", "--outdir", output, source]
    environment = {"HOME": work, "PATH": "/usr/bin:/bin", "LANG": "C.UTF-8", "TMPDIR": work}
    try:
        process = subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                   env=environment, cwd=work, start_new_session=True)
    except OSError:
        return "crash", None  # LibreOffice isn't installed (its version says "unknown" until it is)
    try:
        code = process.wait(timeout=TIMEOUT_SECONDS)
    except subprocess.TimeoutExpired:
        os.killpg(process.pid, signal.SIGKILL)
        process.wait()
        return "timeout", None
    pdf = os.path.join(output, os.path.splitext(os.path.basename(source))[0] + ".pdf")
    if os.path.isfile(pdf) and os.path.getsize(pdf) > 0:
        return "ok", pdf
    return ("load" if code == 0 else "crash"), None


def main():
    stdin, stdout = sys.stdin.buffer, sys.stdout.buffer
    answer(stdout, "READY")
    header = stdin.readline(200).decode("ascii", "replace").strip().split(" ")
    if header == ["VERSION"]:
        answer(stdout, f"VERSION {version()}")
        return
    if len(header) != 3 or header[0] != "CONVERT" or not header[2].isdigit():
        answer(stdout, "REFUSED header")
        return
    kind, size = header[1].lower(), int(header[2])
    if kind not in TYPES:
        answer(stdout, "REFUSED type")
        return
    if size < 1 or size > MAX_BYTES:
        answer(stdout, "REFUSED size")
        return
    started = time.monotonic()
    with tempfile.TemporaryDirectory(prefix="convert-") as work:
        source = os.path.join(work, "source." + kind)
        left = size
        with open(source, "wb") as file:
            while left > 0:
                chunk = stdin.read(min(left, 1 << 16))
                if not chunk:
                    answer(stdout, "REFUSED short")
                    return
                file.write(chunk)
                left -= len(chunk)
        outcome, pdf = convert(work, source)
        took = time.monotonic() - started
        if pdf is None:
            log(f"{kind} {size} B: failed ({outcome}) in {took:.1f} s")
            answer(stdout, f"FAILED {outcome} {version()}")
            return
        log(f"{kind} {size} B: pdf {os.path.getsize(pdf)} B in {took:.1f} s")
        answer(stdout, f"OK {os.path.getsize(pdf)} {version()}", pdf)


if __name__ == "__main__":
    main()

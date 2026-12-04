#!/usr/bin/env python3
"""PTY loopback for the MeshCore companion handshake and one pulled message.

No radio. Opens a pty, points OMNICOM_MC_SERIAL at the slave, and checks that
omnicom sends APP_START, accepts a fake SELF_INFO, pulls one contact message,
and stops on no-more.
"""

import os
import pty
import select
import signal
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BIN = os.path.join(ROOT, "build", "omnicom")
TIMEOUT = 8.0
QUIET = 0.4

# 0x3C, le16 length 15, opcode 0x01, seven zero bytes, "omnicom".
APP_START = bytes.fromhex("3c0f000100000000000000") + b"omnicom"
SYNC = bytes.fromhex("3c01000a")


def frame(payload: bytes) -> bytes:
    n = len(payload)
    if n == 0 or n > 176:
        raise ValueError(f"bad payload length {n}")
    return bytes([0x3E, n & 0xFF, (n >> 8) & 0xFF]) + payload


def self_info(name: bytes) -> bytes:
    payload = bytearray(58 + len(name))
    payload[0] = 0x05
    payload[58:] = name
    return frame(bytes(payload))


def contact(text: bytes) -> bytes:
    # 0x07, 6-byte pubkey prefix, path len, txt_type 0, timestamp, then text.
    payload = bytearray(13 + len(text))
    payload[0] = 0x07
    payload[13:] = text
    return frame(bytes(payload))


def count_sub(buf: bytes | bytearray, needle: bytes) -> int:
    n = 0
    i = 0
    while True:
        j = buf.find(needle, i)
        if j < 0:
            return n
        n += 1
        i = j + len(needle)


def write_all(fd: int, data: bytes) -> None:
    view = memoryview(data)
    while view:
        try:
            n = os.write(fd, view)
        except BlockingIOError:
            select.select([], [fd], [], 1.0)
            continue
        if n <= 0:
            raise OSError("pty write failed")
        view = view[n:]


def main() -> int:
    if not os.path.isfile(BIN):
        print(f"FAIL: missing {BIN}", file=sys.stderr)
        return 1

    master, slave = pty.openpty()
    slave_name = os.ttyname(slave)
    # The child must be the only slave opener. A leftover parent slave fd makes
    # the child's nonblocking read return 0, which the host treats as hangup.
    # Master reads before the child opens return EIO; that is "not open yet".
    os.close(slave)
    slave = -1
    os.set_blocking(master, False)

    env = os.environ.copy()
    env["OMNICOM_ROOT"] = ROOT
    env["OMNICOM_MC_SERIAL"] = slave_name
    env["OMNICOM_MC_TRACE"] = "1"

    proc = subprocess.Popen(
        [BIN],
        cwd=ROOT,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        env=env,
    )
    assert proc.stdout is not None
    out_fd = proc.stdout.fileno()
    os.set_blocking(out_fd, False)

    serial = bytearray()
    out = bytearray()
    phase = "app"
    quiet_until = 0.0
    deadline = time.monotonic() + TIMEOUT
    fail = None

    def dump() -> None:
        text = out.decode("utf-8", "replace")
        print(f"phase={phase}", file=sys.stderr)
        print("--- stdout ---", file=sys.stderr)
        print(text, file=sys.stderr)
        print("--- serial ---", file=sys.stderr)
        print(serial.hex(), file=sys.stderr)

    try:
        while time.monotonic() < deadline:
            if proc.poll() is not None:
                fail = f"omnicom exited {proc.returncode} during {phase}"
                break
            readable, _, _ = select.select([master, out_fd], [], [], 0.05)
            if master in readable:
                try:
                    chunk = os.read(master, 4096)
                except BlockingIOError:
                    chunk = b""
                except OSError as exc:
                    if exc.errno != 5:
                        raise
                    chunk = b""
                if chunk:
                    serial.extend(chunk)
            if out_fd in readable:
                try:
                    chunk = os.read(out_fd, 4096)
                except BlockingIOError:
                    chunk = b""
                if chunk:
                    out.extend(chunk)

            text = out.decode("utf-8", "replace")
            if any(
                bad in text
                for bad in (
                    "[mc] err",
                    "[mc] serial open failed",
                    "[mc] app-start write failed",
                    "[mc] sync write failed",
                    "[mc] frame too long",
                )
            ):
                fail = "error line on the feed"
                break

            if phase == "app" and APP_START in serial:
                write_all(master, self_info(b"pty-node"))
                phase = "up"
            elif phase == "up" and "[mc] up pty-node" in text:
                write_all(master, frame(b"\x83"))
                phase = "sync1"
            elif phase == "sync1" and count_sub(serial, SYNC) >= 1:
                write_all(master, contact(b"hello-pty"))
                phase = "msg"
            elif (
                phase == "msg"
                and "[mc] msg hello-pty" in text
                and "omnicom: stream MC hello-pty" in text
                and count_sub(serial, SYNC) >= 2
            ):
                write_all(master, frame(b"\x0a"))
                phase = "quiet"
                quiet_until = time.monotonic() + QUIET
            elif phase == "quiet":
                syncs = count_sub(serial, SYNC)
                if syncs > 2:
                    fail = f"third sync (count={syncs})"
                    break
                if time.monotonic() >= quiet_until:
                    phase = "done"
                    break
        else:
            fail = f"timeout in phase {phase} syncs={count_sub(serial, SYNC)}"
    except Exception as exc:
        fail = f"{type(exc).__name__}: {exc}"
    finally:
        if proc.poll() is None:
            proc.send_signal(signal.SIGKILL)
            try:
                proc.wait(timeout=2)
            except subprocess.TimeoutExpired:
                pass
        os.close(master)
        if slave >= 0:
            os.close(slave)

    if fail or phase != "done":
        print(f"FAIL: {fail or phase}", file=sys.stderr)
        dump()
        return 1
    if "[mc] err" in out.decode("utf-8", "replace"):
        print("FAIL: err after quiet", file=sys.stderr)
        dump()
        return 1
    print("mc-pty-check ok")
    return 0


if __name__ == "__main__":
    sys.exit(main())

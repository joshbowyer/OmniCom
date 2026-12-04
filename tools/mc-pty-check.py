#!/usr/bin/env python3
"""PTY loopback for the MeshCore companion handshake, one pulled message, and
one public-channel send.

No radio. The receive test points OMNICOM_MC_SERIAL at a slave and checks
APP_START, a fake SELF_INFO, one contact message, and stop on no-more. The
send test uses a second pty as the UI and checks one channel-text frame.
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


def receive_check() -> int:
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
    env["CLANKFORTH_STRICT"] = "1"   # a stack-effect warning is an error here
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
    return 0


def send_check() -> int:
    radio_m, radio_s = pty.openpty()
    radio_name = os.ttyname(radio_s)
    os.close(radio_s)
    radio_s = -1
    os.set_blocking(radio_m, False)

    env = os.environ.copy()
    env["OMNICOM_ROOT"] = ROOT
    env["OMNICOM_MC_SERIAL"] = radio_name
    env["OMNICOM_MC_TRACE"] = "1"
    env.pop("OMNICOM_MT_SERIAL", None)
    env.pop("OMNICOM_MT_TCP", None)
    env.pop("OMNICOM_MT_TRACE", None)

    # The terminal is the program's own now, and on Linux that is /dev/tty: the
    # controlling terminal. A pty given as stdin is not one, so the child is
    # forked with the pty as its controlling terminal (pty.fork does that).
    pid, ui_m = pty.fork()
    if pid == 0:
        os.chdir(ROOT)
        try:
            os.execve(BIN, [BIN], env)
        finally:
            os._exit(127)
    os.set_blocking(ui_m, False)

    class Proc:
        """Just enough of Popen for this check: the pid and its status."""

        def poll(self):
            try:
                done, _ = os.waitpid(pid, os.WNOHANG)
            except ChildProcessError:
                return 0
            return done if done else None

        def send_signal(self, sig):
            try:
                os.kill(pid, sig)
            except ProcessLookupError:
                pass

        def wait(self, timeout=None):
            try:
                os.waitpid(pid, 0)
            except ChildProcessError:
                pass

    proc = Proc()

    serial = bytearray()
    out = bytearray()
    # The text carries the characters that are also commands (q, h, g, r, ?, a
    # digit): the commands are on control keys now, so every one of them must
    # reach the wire. It used to type "yo", which hid that.
    draft = b"qhgG1234? quick brown fox"
    want = b"\x3c" + (7 + len(draft)).to_bytes(2, "little") + b"\x03" + b"\x00" * 6 + draft
    armed = False
    acked = False
    deadline = time.monotonic() + TIMEOUT
    fail = None
    ok = False

    def dump() -> None:
        text = out.decode("utf-8", "replace")
        print("--- ui ---", file=sys.stderr)
        print(text, file=sys.stderr)
        print("--- serial ---", file=sys.stderr)
        print(serial.hex(), file=sys.stderr)

    def read_fd(fd: int, buf: bytearray) -> None:
        try:
            chunk = os.read(fd, 4096)
        except BlockingIOError:
            return
        except OSError as exc:
            if exc.errno != 5:
                raise
            return
        if chunk:
            buf.extend(chunk)

    try:
        while time.monotonic() < deadline:
            if proc.poll() is not None:
                fail = f"omnicom exited {proc.returncode}"
                break
            readable, _, _ = select.select([radio_m, ui_m], [], [], 0.05)
            if radio_m in readable:
                read_fd(radio_m, serial)
            if ui_m in readable:
                read_fd(ui_m, out)
            text = out.decode("utf-8", "replace")
            if any(
                bad in text
                for bad in ("[mc] send failed", "[mc] err", "send not wired")
            ):
                fail = "send rejected"
                break
            if not armed:
                if APP_START in serial and b"OmniCom" in out:
                    write_all(ui_m, draft + b"\r")
                    armed = True
                continue
            if want in serial and not acked:
                write_all(radio_m, bytes.fromhex("3e010000"))
                acked = True
            if want in serial and b"[mc] sent" in out:
                ok = True
                break
        else:
            fail = "timeout" if armed else "timeout waiting for ui"
    except Exception as exc:
        fail = f"{type(exc).__name__}: {exc}"
    finally:
        if proc.poll() is None:
            proc.send_signal(signal.SIGKILL)
            try:
                proc.wait(timeout=2)
            except subprocess.TimeoutExpired:
                pass
        os.close(radio_m)
        os.close(ui_m)

    if not ok:
        print(f"FAIL: send {fail or 'not sent'}", file=sys.stderr)
        dump()
        return 1
    return 0


def send_timeout_check() -> int:
    """The radio takes the frame and never answers: the send must give up."""
    radio_m, radio_s = pty.openpty()
    try:
        radio_name = os.ttyname(radio_s)
    finally:
        os.close(radio_s)
    radio_s = -1
    os.set_blocking(radio_m, False)

    env = os.environ.copy()
    env["OMNICOM_ROOT"] = ROOT
    env["OMNICOM_MC_SERIAL"] = radio_name
    env["OMNICOM_MC_TRACE"] = "1"
    env.pop("OMNICOM_MT_SERIAL", None)
    env.pop("OMNICOM_MT_TCP", None)
    env.pop("OMNICOM_MT_TRACE", None)

    # The terminal is the program's own now, and on Linux that is /dev/tty: the
    # controlling terminal. A pty given as stdin is not one, so the child is
    # forked with the pty as its controlling terminal (pty.fork does that).
    pid, ui_m = pty.fork()
    if pid == 0:
        os.chdir(ROOT)
        try:
            os.execve(BIN, [BIN], env)
        finally:
            os._exit(127)
    os.set_blocking(ui_m, False)

    class Proc:
        """Just enough of Popen for this check: the pid and its status."""

        def poll(self):
            try:
                done, _ = os.waitpid(pid, os.WNOHANG)
            except ChildProcessError:
                return 0
            return done if done else None

        def send_signal(self, sig):
            try:
                os.kill(pid, sig)
            except ProcessLookupError:
                pass

        def wait(self, timeout=None):
            try:
                os.waitpid(pid, 0)
            except ChildProcessError:
                pass

    proc = Proc()

    serial = bytearray()
    out = bytearray()
    draft = b"never-answered"
    want = b"\x3c" + (7 + len(draft)).to_bytes(2, "little") + b"\x03" + b"\x00" * 6 + draft
    armed = False
    # the send gives up after ten seconds: the check waits it out
    deadline = time.monotonic() + TIMEOUT + 12
    fail = None
    ok = False

    def read_fd(fd: int, buf: bytearray) -> None:
        try:
            chunk = os.read(fd, 4096)
        except BlockingIOError:
            return
        except OSError as exc:
            if exc.errno != 5:
                raise
            return
        if chunk:
            buf.extend(chunk)

    try:
        while time.monotonic() < deadline:
            if proc.poll() is not None:
                fail = f"omnicom exited {proc.returncode}"
                break
            readable, _, _ = select.select([radio_m, ui_m], [], [], 0.05)
            if radio_m in readable:
                read_fd(radio_m, serial)
            if ui_m in readable:
                read_fd(ui_m, out)
            text = out.decode("utf-8", "replace")
            if "[mc] send timed out" in text:
                ok = True
                break
            if "[mc] sent" in text:
                fail = "the send was reported as sent without an answer"
                break
            if not armed and APP_START in serial and b"OmniCom" in out:
                write_all(ui_m, draft + b"\r")
                armed = True
    except Exception as exc:  # noqa: BLE001 - the check reports it
        fail = f"{type(exc).__name__}: {exc}"
    finally:
        if proc.poll() is None:
            proc.send_signal(signal.SIGKILL)
            try:
                proc.wait(timeout=2)
            except subprocess.TimeoutExpired:
                pass
        os.close(radio_m)
        os.close(ui_m)

    if not ok:
        print(f"FAIL: send timeout: {fail or 'no timeout'}", file=sys.stderr)
        print("--- ui ---", file=sys.stderr)
        print(out.decode("utf-8", "replace"), file=sys.stderr)
        return 1
    return 0


def main() -> int:
    if not os.path.isfile(BIN):
        print(f"FAIL: missing {BIN}", file=sys.stderr)
        return 1
    if receive_check() != 0:
        return 1
    if send_check() != 0:
        return 1
    if send_timeout_check() != 0:
        return 1
    print("mc-pty-check ok")
    return 0


if __name__ == "__main__":
    sys.exit(main())

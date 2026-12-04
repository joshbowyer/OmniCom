#!/usr/bin/env python3
"""Loopback proofs for the Meshtastic actor: a PTY serial device and a TCP device.

No radio. OMNICOM_MT_SERIAL points at a pty slave, OMNICOM_MT_TCP at a local
listener. Both are answered the way a Meshtastic device answers: the actor's
want-config handshake is read, then a FromRadio my_info and a config_complete
are sent, and the actor's lines are checked.
"""

import os
import pty
import select
import signal
import socket
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BIN = os.path.join(ROOT, "build", "omnicom")
TIMEOUT = 8.0

# What the actor writes: 32 wake bytes (0xc3) then the want-config frame
# (magic 94 c3, length 2 big-endian, payload 18 01).
WAKE = bytes([0xC3]) * 32
WANT_CONFIG = bytes.fromhex("94c300021801")
HANDSHAKE = WAKE + WANT_CONFIG

# FromRadio: field 3 (my_info) with field 1 (my_node_num) = 1
FRAME_NODE = bytes.fromhex("94c300041a020801")
# FromRadio: field 7 (config_complete_id) = 1
FRAME_CONFIG = bytes.fromhex("94c300023801")
# FromRadio packet: MeshPacket decoded Data, portnum 1, payload hello-mt
FRAME_TEXT = bytes.fromhex(
    "94c3001a12180d0100000015ffffffff220c0801120868656c6c6f2d6d74"
)

NOISE = b"log\n"  # a device's log text: not an error, the framer skips it

BAD = (
    "[mt] serial open failed",
    "[mt] write failed",
    "[mt] frame too long",
    "[mt] tcp connect failed",
    "[mt] bad tcp target",
    "keeps its work in",
)


def child_env(**extra):
    env = os.environ.copy()
    env["OMNICOM_ROOT"] = ROOT
    env["CLANKFORTH_STRICT"] = "1"   # a stack-effect warning is an error here
    env["OMNICOM_MT_TRACE"] = "1"
    for name in ("OMNICOM_MT_SERIAL", "OMNICOM_MT_TCP", "OMNICOM_MC_SERIAL", "OMNICOM_MC_TRACE"):
        env.pop(name, None)
    env.update(extra)
    return env


def start(env):
    proc = subprocess.Popen(
        [BIN],
        cwd=ROOT,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        env=env,
    )
    assert proc.stdout is not None
    os.set_blocking(proc.stdout.fileno(), False)
    return proc


def stop(proc):
    if proc.poll() is None:
        proc.send_signal(signal.SIGKILL)
        try:
            proc.wait(timeout=2)
        except subprocess.TimeoutExpired:
            pass


def read_out(proc, out):
    try:
        chunk = os.read(proc.stdout.fileno(), 4096)
    except BlockingIOError:
        return
    if chunk:
        out.extend(chunk)


def write_all(fd, data):
    view = memoryview(data)
    while view:
        try:
            n = os.write(fd, view)
        except BlockingIOError:
            select.select([], [fd], [], 1.0)
            continue
        if n <= 0:
            raise OSError("write failed")
        view = view[n:]


def verdict(fail, text, need):
    if fail is None:
        for want in need:
            if want not in text:
                fail = f"missing {want!r}"
                break
    if fail is None:
        for bad in BAD:
            if bad in text:
                fail = f"error line {bad!r}"
                break
    return fail


def check_serial():
    master, slave = pty.openpty()
    slave_name = os.ttyname(slave)
    # The child must be the only slave opener. A leftover parent slave fd makes
    # the child's nonblocking read return 0, which the host treats as hangup.
    os.close(slave)
    os.set_blocking(master, False)

    proc = start(child_env(OMNICOM_MT_SERIAL=slave_name))
    out = bytearray()
    serial = bytearray()
    deadline = time.monotonic() + TIMEOUT
    sent = False
    fail = None
    try:
        while time.monotonic() < deadline:
            if proc.poll() is not None:
                fail = f"omnicom exited {proc.returncode}"
                break
            assert proc.stdout is not None
            out_fd = proc.stdout.fileno()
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
                read_out(proc, out)
            text = out.decode("utf-8", "replace")
            if not sent and WANT_CONFIG in serial:
                write_all(master, NOISE + FRAME_NODE + FRAME_CONFIG + FRAME_TEXT)
                sent = True
            if any(bad in text for bad in BAD):
                fail = "error line on the feed"
                break
            if (
                sent
                and "[mt] node 1" in text
                and "[mt] config complete" in text
                and "omnicom: stream MT hello-mt" in text
            ):
                break
        else:
            fail = "timeout"
    except Exception as exc:  # noqa: BLE001 - the check reports it
        fail = f"{type(exc).__name__}: {exc}"
    finally:
        stop(proc)
        os.close(master)

    text = out.decode("utf-8", "replace")
    fail = verdict(
        fail,
        text,
        ("[mt] serial open", "[mt] node 1", "[mt] config complete", "omnicom: stream MT hello-mt"),
    )
    return fail, text, serial.hex()


def check_tcp():
    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(("127.0.0.1", 0))
    srv.listen(1)
    port = srv.getsockname()[1]

    proc = start(child_env(OMNICOM_MT_TCP=f"127.0.0.1:{port}"))
    out = bytearray()
    wire = bytearray()
    deadline = time.monotonic() + TIMEOUT
    conn = None
    sent = False
    fail = None
    try:
        srv.settimeout(TIMEOUT)
        conn, _ = srv.accept()
        conn.setblocking(False)
        while time.monotonic() < deadline:
            if proc.poll() is not None:
                fail = f"omnicom exited {proc.returncode}"
                break
            assert proc.stdout is not None
            out_fd = proc.stdout.fileno()
            readable, _, _ = select.select([conn, out_fd], [], [], 0.05)
            if conn in readable:
                try:
                    chunk = conn.recv(4096)
                except BlockingIOError:
                    chunk = b""
                if chunk:
                    wire.extend(chunk)
            if out_fd in readable:
                read_out(proc, out)
            text = out.decode("utf-8", "replace")
            if not sent and WANT_CONFIG in wire:
                conn.setblocking(True)
                conn.sendall(NOISE + FRAME_NODE + FRAME_CONFIG + FRAME_TEXT)
                conn.setblocking(False)
                sent = True
            if any(bad in text for bad in BAD):
                fail = "error line on the feed"
                break
            if (
                sent
                and "[mt] node 1" in text
                and "[mt] config complete" in text
                and "omnicom: stream MT hello-mt" in text
            ):
                break
        else:
            fail = "timeout"
    except Exception as exc:  # noqa: BLE001 - the check reports it
        fail = f"{type(exc).__name__}: {exc}"
    finally:
        stop(proc)
        if conn is not None:
            conn.close()
        srv.close()

    text = out.decode("utf-8", "replace")
    fail = verdict(
        fail,
        text,
        ("[mt] tcp open", "[mt] node 1", "[mt] config complete", "omnicom: stream MT hello-mt"),
    )
    return fail, text, wire.hex()


# The first send: text "yo", channel 0 omitted (the primary channel). The
# packet id is left open: the radio drops an id it has seen, so the actor
# picks a fresh one each time, the way the reference client does.
YO_PREFIX = bytes.fromhex("94c300160a1415ffffffff220608011202796f35")
YO_SUFFIX = bytes.fromhex("5846")


def yo_frame_in(data: bytes) -> bool:
    """The send frame, wherever the id is: the prefix, four id bytes, the suffix."""
    i = data.find(YO_PREFIX)
    if i < 0:
        return False
    rest = data[i + len(YO_PREFIX):]
    return len(rest) >= 6 and rest[4:6] == YO_SUFFIX and any(rest[:4])


def send_check():
    """UI pty types Ctrl-2 then yo. The radio pty must see that one ToRadio frame."""
    radio_m, radio_s = pty.openpty()
    try:
        radio_name = os.ttyname(radio_s)
    finally:
        os.close(radio_s)
    os.set_blocking(radio_m, False)

    env = child_env(OMNICOM_MT_SERIAL=radio_name)
    pid, ui_m = pty.fork()
    if pid == 0:
        os.chdir(ROOT)
        try:
            os.execve(BIN, [BIN], env)
        finally:
            os._exit(127)
    os.set_blocking(ui_m, False)

    class Proc:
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
    armed = False
    deadline = time.monotonic() + TIMEOUT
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
                fail = "omnicom exited"
                break
            readable, _, _ = select.select([radio_m, ui_m], [], [], 0.05)
            if radio_m in readable:
                read_fd(radio_m, serial)
            if ui_m in readable:
                read_fd(ui_m, out)
            text = out.decode("utf-8", "replace")
            if any(bad in text for bad in ("[mt] send failed", "send not wired")):
                fail = "send rejected"
                break
            if not armed:
                if WANT_CONFIG in serial and b"OmniCom" in out:
                    write_all(ui_m, b"\x02yo\r")
                    armed = True
                continue
            if yo_frame_in(serial) and b"[mt] sent" in out:
                ok = True
                break
        else:
            fail = "timeout" if armed else "timeout waiting for ui"
    except Exception as exc:  # noqa: BLE001 - the check reports it
        fail = f"{type(exc).__name__}: {exc}"
    finally:
        stop(proc)
        os.close(radio_m)
        os.close(ui_m)

    text = out.decode("utf-8", "replace")
    if not ok and fail is None:
        fail = "not sent"
    return fail, text, serial.hex()


def main() -> int:
    if not os.path.isfile(BIN):
        print(f"FAIL: missing {BIN}", file=sys.stderr)
        return 1

    failed = False
    for name, check in (("serial", check_serial), ("tcp", check_tcp), ("send", send_check)):
        fail, text, wire = check()
        if fail:
            failed = True
            print(f"FAIL: {name}: {fail}", file=sys.stderr)
            print("--- stdout ---", file=sys.stderr)
            print(text, file=sys.stderr)
            print("--- device ---", file=sys.stderr)
            print(wire, file=sys.stderr)
    if failed:
        return 1
    print("mt-check ok")
    return 0


if __name__ == "__main__":
    sys.exit(main())

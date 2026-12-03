# MeshCore companion hardware handoff

Local proof is done. No radio was attached on the build machine. Run this on the machine that has the companion plugged in.

This slice opens one serial port, sends one app-start, accepts self-info, and pulls queued text until no-more. It does not send, set channels, or talk to Meshtastic.

## What already passed

From `/home/josh/OmniCom`, with `OMNICOM_MC_SERIAL` unset:

```
env -u OMNICOM_MC_SERIAL -u OMNICOM_MC_TRACE ./build/omnicom --smoke
```

Printed `omnicom: smoke ok (errors=0)`.

```
python3 tools/mc-pty-check.py
```

Printed `mc-pty-check ok`. The fake node was `pty-node`. The pulled contact text was `hello-pty`. The host stopped after no-more.

## Rebuild first

`host/serial.c` used to treat a 0-byte `read()` as hangup. With `VMIN=0`, a tty read returns 0 when nothing is waiting. That closed the port immediately after open, on a pty and on a real radio. The poll now waits until `poll` says the fd is readable, and only then treats a 0-byte read as peer close.

`host/serial.c` also read the device path as a raw pointer. ClankForth names objects by **reference**, not address, and `getenv` hands back a reference - so opening any port faulted on `memcpy` from a tagged cell. The script now asks for `s-bytes` before calling `serial-open`, which is ClankForth's own rule for a host prim that reads text (`docs/hosts.md`: a host's prim asks the script for the bytes).

Do not test an older binary.

```
cd /home/josh/OmniCom
cmake --build build -j
env -u OMNICOM_MC_SERIAL -u OMNICOM_MC_TRACE ./build/omnicom --smoke
```

Expect `omnicom: smoke ok (errors=0)` before plugging the radio into the test.

## Device

- MeshCore companion firmware, not repeater-only firmware.
- USB serial, 115200 8N1. The host sets raw termios itself. Do not pre-configure the port with `stty`.
- Usual node is `/dev/ttyUSB0` or `/dev/ttyACM0`. Use the real path.
- The user running the process needs access to that device (often group `dialout`).

## Run

Stdin must not be a tty, or the TUI swallows the trace. There is no quit key in this mode. Kill the process after the lines appear.

```
cd /home/josh/OmniCom
OMNICOM_MC_SERIAL=/dev/ttyUSB0 OMNICOM_MC_TRACE=1 ./build/omnicom </dev/null
```

Replace `/dev/ttyUSB0` with the real node.

## Expected host bytes

First bytes on the wire, 18 bytes, no checksum:

```
3e 0f 00 01 00 00 00 00 00 00 00 6f 6d 6e 69 63 6f 6d
```

That is `>` , little-endian length 15, opcode `0x01`, seven zero bytes, then `omnicom`.

After a messages-waiting push (`<` , length 1, payload `0x83`), the host writes 4 bytes:

```
3e 01 00 0a
```

That is `CMD_SYNC_NEXT_MESSAGE`. It pulls until the device answers with a 1-byte `0x0a` (no more messages). It does not send another sync after that.

## Success

Handshake success:

- `[mc] serial open`
- `[mc] up <node name>`
- MeshCore status goes up

An empty queue stops there. That is not a failure. This slice does not send `CMD_DEVICE_QUERY`, so a normal companion replies with standard contact `0x07` / channel `0x08`, not the V3 forms. Both are parsed if they show up.

Message success, only if something is queued or arrives while it is running:

- host writes `3e 01 00 0a`
- feed shows `[mc] msg <text>`
- more than one queued text can appear
- no further sync after no-more

## Failure

Any of these:

- `[mc] serial open failed`
- `[mc] app-start write failed`
- `[mc] sync write failed`
- `[mc] err <type>`
- `[mc] frame too long`
- `[mc] serial closed` immediately after `[mc] serial open`
- a waiting push with no following `3e 01 00 0a`

`[mc] serial closed` later, after the cable is unplugged, is a real hangup and is fine.

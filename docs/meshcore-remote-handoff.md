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

`host/serial.c` also read the device path as a raw pointer. ClankForth names objects by **reference**, not address, and `getenv` hands back a reference - so opening any port faulted on `memcpy` from a tagged cell. The script now asks for `s-bytes` before calling `serial-open`, which is ClankForth's own rule for a host prim that reads text (`docs/hosts.md`: a host's prim asks the script for the bytes). That needs ClankForth 0.9.0 or newer; older cores have no `s-bytes` and the host will not build against them.

Do not test an older binary.

```
cd /home/josh/OmniCom
cmake --build build -j
env -u OMNICOM_MC_SERIAL -u OMNICOM_MC_TRACE ./build/omnicom --smoke
```

Expect `omnicom: smoke ok (errors=0)` before plugging the radio into the test.

## Device

- MeshCore companion firmware, not repeater-only firmware.
- **The USB companion build, not the BLE one.** For the T1000-E that is
  `t1000e_companion_radio_usb` (it is the only T1000-E build with
  `-D ENABLE_USB_INTERFACE`, the flag that binds the CDC to the companion
  protocol). `t1000e_companion_radio_ble` leaves the CDC unbound: the device
  enumerates and never says a word. `t1000e_repeater` puts a text CLI on the
  CDC instead, which echoes what you type - a good tell for which build is on.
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

The frame prefix is direction-dependent, and the two directions are **not** symmetric:

| direction | prefix |
|-----------|--------|
| host to device | `<` = `0x3c` |
| device to host | `>` = `0x3e` |

This is the firmware's own convention (`src/helpers/ArduinoSerialInterface.cpp`: `writeFrame` emits `>`, `checkRecvFrame` hunts `<`), and the reference client matches it (`meshcore_py/serial_cx.py`). Getting this backwards is silent: the device parses nothing and replies to nothing.

First bytes on the wire, 18 bytes, no checksum:

```
3c 0f 00 01 00 00 00 00 00 00 00 6f 6d 6e 69 63 6f 6d
```

That is `<` , little-endian length 15, opcode `0x01`, seven zero bytes, then `omnicom`. The firmware wants at least 8 bytes and reads the app name from offset 8; bytes 1..7 are reserved (the version byte is not checked).

After a messages-waiting push (`>` , length 1, payload `0x83`), the host writes 4 bytes:

```
3c 01 00 0a
```

That is `CMD_SYNC_NEXT_MESSAGE`. It pulls until the device answers with a 1-byte `0x0a` (no more messages). It does not send another sync after that.

The self-info reply is one frame: `>` , little-endian length, payload type `0x05`, then a 58-byte header, then the node name. The name is at offset 58 of the payload.

A message frame starts with its type, then a header, then the text. Where the text starts, from the firmware's own frame building (`examples/companion_radio/MyMesh.cpp`):

| type | what | text at |
|------|------|---------|
| `0x07` | contact message | 13, or 17 when signed |
| `0x08` | channel message | 8 |
| `0x10` | contact message, V3 | 16, or 20 when signed |
| `0x11` | channel message, V3 | 11 |

The V3 forms carry four extra bytes at the front (the type, the SNR and two reserved), which is where their four extra come from. A signed message carries a four-byte signature before the text.

## Success

Handshake success:

- `[mc] serial open`
- `[mc] up <node name>`
- MeshCore status goes up

An empty queue stops there. That is not a failure. This slice does not send `CMD_DEVICE_QUERY`, so a normal companion replies with standard contact `0x07` / channel `0x08`, not the V3 forms. Both are parsed if they show up.

Message success, only if something is queued or arrives while it is running:

- host writes `3c 01 00 0a`
- feed shows `[mc] msg <text>`
- more than one queued text can appear
- no further sync after no-more

The device pushes the waiting tickle (`0x83`) when it queues a message and the serial link is up, so this needs a peer node that can reach the radio. **A channel message needs no contact** - only a shared channel - so two radios can be made to talk without setting anything up. A *direct* message does need the sender in the receiver's contacts.

The sender's CLI prefixes a channel message with its own name (`<sender>: <text>`), and that prefix is part of the text on the wire, so it shows up in `[mc] msg` too. It is not the host adding it.

Proven with two radios on one desk - a Seeed T1000-E on `/dev/ttyACM0` as the receiver and a Heltec V3 on `/dev/ttyUSB0` as the sender. Either one can be the sender; they reach each other easily:

```
[mc] serial open
[mc] up Test
[mc] msg Zyn: hello-from-zyn
```

with `public hello-from-zyn` sent from the other radio's CLI. A freshly flashed radio has no contacts and its queue stays empty, so without a peer the handshake is all that gets exercised.

A peer has to be within radio range. A pair on one desk is enough; the pair here sits far from the nearest mesh, so the radios reach each other but not much else - that is distance, not a weak transmitter.

## Failure

Any of these:

- `[mc] serial open failed`
- `[mc] app-start write failed`
- `[mc] sync write failed`
- `[mc] err <type>`
- `[mc] frame too long`
- `[mc] serial closed` immediately after `[mc] serial open`
- a waiting push with no following `3c 01 00 0a`

`[mc] serial closed` later, after the cable is unplugged, is a real hangup and is fine.

A device that opens the port but never answers anything is not a host bug: check which firmware build is on it first (see Device).

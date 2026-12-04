# Meshtastic companion hardware handoff

Local proof is done. The build machine had no radio attached; this was then run on the machine with the Station G3 plugged in.

This slice opens one serial port (or one TCP connection), sends one want-config handshake, and reads two things back: the node number and the config-complete marker. It does not send messages, read packets, or touch channels.

## What already passed

From `/home/josh/OmniCom`, with no device set:

```
env -u OMNICOM_MT_SERIAL -u OMNICOM_MT_TCP -u OMNICOM_MT_TRACE ./build/omnicom --smoke
```

Printed `omnicom: smoke ok (errors=0)`, with no warnings.

```
python3 tools/mt-check.py
```

Printed `mt-check ok`. It answers the actor over a pty and over a TCP listener: the fake node was 1 (`[mt] node 1`), the config-complete marker arrived, and the host stopped after it.

Then on a real radio, a Seeed Station G3 on `/dev/ttyACM0`:

```
[mt] serial open
[mt] node 2903150001
[mt] config complete
```

`2903150001` is `!ad0a8db1`, the same node the official client reports.

## Rebuild first

`host/serial.c` used to treat a 0-byte `read()` as hangup. With `VMIN=0`, a tty read returns 0 when nothing is waiting. That closed the port immediately after open, on a pty and on a real radio. The poll now waits until `poll` says the fd is readable, and only then treats a 0-byte read as peer close.

`host/serial.c` also read the device path as a raw pointer. ClankForth names objects by **reference**, not address, and `getenv` hands back a reference - so opening any port faulted on `memcpy` from a tagged cell. The script now asks for `s-bytes` before calling `serial-open`, which is ClankForth's own rule for a host prim that reads text (`docs/hosts.md`: a host's prim asks the script for the bytes). That needs ClankForth 0.9.0 or newer; older cores have no `s-bytes` and the host will not build against them.

Do not test an older binary.

```
cd /home/josh/OmniCom
cmake --build build -j
env -u OMNICOM_MT_SERIAL -u OMNICOM_MT_TCP -u OMNICOM_MT_TRACE ./build/omnicom --smoke
```

Expect `omnicom: smoke ok (errors=0)` before plugging the radio into the test.

## Device

- Meshtastic firmware. The Station G3 runs the `station-g3` build (ESP32-S3); 2.8.2 is what this was proved against.
- USB serial, 115200 8N1. The host sets raw termios itself. Do not pre-configure the port with `stty`.
- Usual node is `/dev/ttyUSB0` or `/dev/ttyACM0`. Use the real path.
- The user running the process needs access to that device (often group `dialout`).
- **The USB product string stays "USB JTAG/serial debug unit".** Meshtastic does not claim the USB descriptors on the S3, so the hardware's own names show. That is normal, not a failed flash - and it is not a sign that the port is wrong.
- **The port carries the console as well as the API.** Meshtastic's debug output goes to the same CDC: the boot log (`[GPS] Trying $PMTK605*31...`, `Set GPS Baud to 38400`) arrives on the same bytes as the protobuf frames. The framer skips text, but anyone reading the raw bytes has to expect it.

## Run

Stdin must not be a tty, or the TUI swallows the trace. There is no quit key in this mode. Kill the process after the lines appear.

```
cd /home/josh/OmniCom
OMNICOM_MT_SERIAL=/dev/ttyACM0 OMNICOM_MT_TRACE=1 ./build/omnicom </dev/null
```

Replace `/dev/ttyACM0` with the real node. `OMNICOM_MT_SERIAL` wins if both are set.

Over TCP instead: `OMNICOM_MT_TCP=host` or `host:port`, port 4403 by default. The connection is not blocking - it is made as the loop runs, and the actor is told when it is open.

## Expected host bytes

38 bytes, no checksum: 32 wake bytes, then the want-config frame.

```
c3 c3 c3 c3 c3 c3 c3 c3 c3 c3 c3 c3 c3 c3 c3 c3
c3 c3 c3 c3 c3 c3 c3 c3 c3 c3 c3 c3 c3 c3 c3 c3
94 c3 00 02 18 01
```

The 32 bytes of `0xc3` are the wake: the reference client sends them to wake a sleeping device and to force its reader to resync.

The frame is `94 c3` then a **big-endian** 2-byte length then the payload: length 2, payload `18 01` - ToRadio field 3 (`want_config_id`) = 1.

The length is big-endian here. The MeshCore link is little-endian, and its frame prefix is direction-dependent. Do not carry either habit across.

## Expected device bytes

One frame per reply: `94 c3`, a big-endian 2-byte length, then a FromRadio protobuf. Lengths over 512 are dropped.

The two fields this slice reads:

- FromRadio field 3, `my_info` - a length-delimited MyNodeInfo. Its field 1 is `my_node_num`. That is the node number.
- FromRadio field 7, `config_complete_id` - a varint. The actor reports it when it is 1, the id it asked for.

Both are in the reference protobuf (`meshtastic.protobuf.mesh_pb2`).

## Success

- `[mt] serial open` (or `[mt] tcp open`)
- `[mt] node <node number>`
- `[mt] config complete`
- the Meshtastic tile goes up

## Failure

Any of these:

- `[mt] serial open failed`
- `[mt] write failed`
- `[mt] tcp connect failed`
- `[mt] bad tcp target`
- `[mt] frame too long`
- `[mt] serial closed` immediately after `[mt] serial open`
- a serial open with no `[mt] node` after it

`[mt] serial closed` later, after the cable is unplugged, is a real hangup and is fine.

A device that opens the port but never answers is not a host bug: check the firmware and the port first (see Device).

## Not done yet

- **Packets are not read.** FromRadio field 2 (`packet`) is skipped whole; only `my_info` is walked. No text messages, no telemetry, no node list.
- **The TCP write path has no catch.** `net-write` raises when it fails and nothing is around it, so a peer that dies mid-handshake aborts the actor. The serial path checks its write's length instead.
- **Two fields are read, the rest skipped.** The protobuf walk knows the wire types and skips by length; it does not decode anything else.

## Reference

The framing is the official client's, in `meshtastic/stream_interface.py`: `START1 = 0x94`, `START2 = 0xC3`, a big-endian length in the header, `MAX_TO_FROM_RADIO_SIZE = 512`, and 32 `0xC3` bytes as the wake. Checking against it is quicker than reading the firmware.

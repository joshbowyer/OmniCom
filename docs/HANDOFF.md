# Handoff: where OmniCom is, and what is left

For whoever picks this up next. It is written for an agent as much as for a
person: the state, what moved under everyone's feet, and the gaps in the order
worth doing them.

The hardware handoffs are separate: `meshcore-remote-handoff.md` and
`meshtastic-remote-handoff.md` are about running against a real radio.

## What works now

```
env -u OMNICOM_MC_SERIAL -u OMNICOM_MC_TRACE -u OMNICOM_MT_SERIAL -u OMNICOM_MT_TCP \
    -u OMNICOM_MT_TRACE ./build/omnicom --smoke     # omnicom: smoke ok (errors=0)
python3 tools/mc-pty-check.py                       # mc-pty-check ok
python3 tools/mt-check.py                           # mt-check ok
```

Both checks run with `CLANKFORTH_STRICT=1`, so a stack-effect warning is an
error. The build has no warnings at all.

Against real radios it has been proved both ways: the T1000-E receives a
message sent by the Heltec V3 over LoRa, and sends one back.

## What moved under everyone's feet

ClankForth grew a layer that was this project's own job: **devices on the
loop** (a serial port, the terminal, a program) and **`forth.h`'s host words**.
The project's C host was reimplementing it.

- **The serial port is ClankForth's.** `serial-open` is a connection of the net
  vocabulary: its bytes come as `net-received`, its end as `net-closed`.
  `host/serial.c` and `host/serial.h` are gone, and so are the
  `serial-received` / `serial-closed` messages and the host's own
  `serial-port-*` words.
- **The terminal is ClankForth's.** `terminal-open`, its size as
  `terminal-size`, a resize as `terminal-resized`. `host/tty.c` and
  `host/tty.h` are gone, and so is the `omnicom.host` vocabulary: **the host
  has no words of its own any more.** `host/` is just the loop.
- **Both protocol actors read their device the same way now**, through
  `net-received` / `net-consume` / `net-write`, whatever it is - a serial port
  or a socket.

Two things to know before touching the tests or the UI:

- **The terminal is the program's own**: on Linux that is `/dev/tty`, the
  *controlling* terminal. A pty handed over as stdin is not one, so a child
  that should have a terminal has to be forked with the pty as its
  controlling terminal (`pty.fork`). `tools/mc-pty-check.py` does this for the
  check that drives the UI.
- **The UI's paint goes to the terminal**, not to stdout. `omnicom > file` will
  not capture the screen. It is a TUI that owns the terminal now.

## The gaps, in the order worth doing them

### 1. The UI still runs on frames, so it is not a script yet

This is the last thing between OmniCom and **no C host at all**: it could be a
script for the `clankforth` tool, with the tool's `serve` doing the loop.

But `serve` runs rounds, and under rounds **`tick` is never sent** - and the
UI redraws on `tick` (`fs/omnicom/omnicom.fs`, `on tick`). So the UI has to
redraw *when something changed*, as the message that changed it is handled.
That is ClankForth's own rule (`CLAUDE.md`: "rounds, not frames ... redraw
when something changed").

It touches the UI's structure, so it is worth doing with the UI's author.

### 2. The Meshtastic actor reads protobuf by hand

`fs/meshtastic/meshtastic.fs` walks the wire format itself: about 230 lines, and
**27 of the actor's 42 state fields are a walk's scratch** (`mt-vp`, `mt-dp`,
`mt-pp`, ...). ClankForth has `pb-decode` for exactly this - "read without
~30 fields of a loop's scratch", as its changelog says. `pb-decode` gives a
message as a map of field number to value; a message within is a length's
bytes, decoded again.

The same file's `mt-varint` is the hand-rolled one underneath.

### 3. A send is not confirmed by the radio

`[mc] sent` means the frame was written to the port, not that the radio
accepted it. The radio does answer (`writeOKFrame`, a `RESP_CODE_OK` frame),
but the framer ignores type 0, and an error frame surfaces as `[mc] err N`
with nothing tying it to the send that caused it.

### 4. Smaller things

- The timestamp in a channel text is 0. The reference client sends the host's
  clock. It is accepted on the public channel, and the firmware overrides the
  clock for *direct* messages only, so this is a divergence rather than a
  failure. Peers' replay windows would see the epoch.
- The UI's feed is a fixed ring of bytes in the actor's state. ClankForth's
  rule: "a feed, a log, a history: a list of strings, not a fixed ring of
  bytes in the state".
- The scripts build text with `$clear $+ $@` in about 34 places. ClankForth
  says to use `[: ... ;] build` or `"{} of {}" format`. Note that the `$`
  buffer is **per task** (see below), so this is tidiness rather than a bug.
- The Meshtastic actor reads only portnum 1 (a direct text). A channel text
  (portnum 3) is dropped.

## The gotchas that are not visible in the code

- **The MeshCore frame prefix is direction-dependent**, and the two directions
  are not symmetric: host to device is `<` (0x3c), device to host is `>`
  (0x3e). It is the firmware's own convention (`vendor/meshcore/src/helpers/ArduinoSerialInterface.cpp`:
  `writeFrame` emits `>`, `checkRecvFrame` hunts `<`), and the reference client
  matches it (`meshcore_py/serial_cx.py`). Getting it backwards is silent: the
  device parses nothing and answers nothing. OmniCom had it backwards for a
  while, and the pty check had the same swap, so the check agreed with the
  host and hid it.
- **Where a MeshCore message's text starts**, from the firmware's own frame
  building (`vendor/meshcore/examples/companion_radio/MyMesh.cpp`):

  | type | what | text at |
  |------|------|---------|
  | `0x07` | contact message | 13, or 17 when signed |
  | `0x08` | channel message | 8 |
  | `0x10` | contact message, V3 | 16, or 20 when signed |
  | `0x11` | channel message, V3 | 11 |

- **A command key must not be a printable letter.** The UI had `q`, `r`, `h`,
  `g`, `G`, `?` and `1`-`4` as commands, and they were eaten before the
  compose handler saw them: "hello-from-omnicom" was sent as
  "ello-fom-omnicom". They are on control keys now (`Ctrl-Q`, `Ctrl-R`,
  `Ctrl-G`, `Ctrl-1..4`); `Ctrl-L` and Home/End already did what `r` and
  `g`/`G` did. The check types text with those characters in it, so this
  cannot pass again - keep it that way.
- **The pty check is the one that catches the receive path**, and it is a
  pty, not a radio: it is the serial path through the net device, so it
  proves the device handling without a radio.

## The radios on this machine

| radio | port | node | firmware |
|-------|------|------|----------|
| Seeed T1000-E (nRF52840) | `/dev/ttyACM0` | `Test` | MeshCore v1.19.0-a292187, `companion_radio_usb` |
| Heltec V3 (ESP32) | `/dev/ttyUSB0` | `Zyn` | MeshCore v1.19.0-a292187 |

They reach each other on the desk. They do not reach the nearest mesh - that
is distance, not a weak transmitter.

A Station G3 (nRF52840) running Meshtastic 2.8.2.d5f1619 was flashed and
proved too - that is the target for the Meshtastic actor. It is unplugged at
the moment; its package is in `vendor/meshtastic-firmware/`.

To flash a MeshCore firmware onto a T1000-E:

```
pip install adafruit-nrfutil
adafruit-nrfutil --verbose dfu serial --package <zip> -p /dev/ttyACM0 \
    -b 115200 --singlebank --touch 1200
```

The package is in `vendor/meshcore-firmware/`; the source is cloned at
`vendor/meshcore/`. Both are gitignored.

## Two things about ClankForth itself

- **`docs/host-notes.md` is in the ClankForth repository** and this project
  carries a copy as `CLAUDE.md`. It is the notes for a program built on
  ClankForth, and it is worth reading before writing Forth here: it names
  several things this project was doing the other way (state fields as
  scratch, `$clear $+ $@`, a fixed ring for a feed, frames instead of rounds).
- **One of its statements is out of date.** It says the `$clear $+ $@` buffer
  is "a shared buffer ... which every actor shares". It has been **per task
  since ClankForth 0.6.0** (2026-11-24): the buffer belongs to the task, and
  an actor's handlers run in their own. Proved by yielding between writing
  and reading it in two actors: each read back its own text. The advice to
  use `build`/`format` still stands; the reason does not. It is worth telling
  upstream - that file is new and everyone building on ClankForth will read it.

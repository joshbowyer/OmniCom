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

Against real radios it has been proved both ways:

- **MeshCore**: the T1000-E receives a message sent by a Heltec V3 over LoRa,
  and sends one back.
- **Meshtastic**: the T1000-E decodes a message sent by a Station G3 - plain
  ascii, the letters that are also commands, punctuation, eighty characters
  and UTF-8 all byte-exact - and the TUI shows it in the transcript.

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

## Closed since this was written

- **The UI runs on frames.** It now redraws when something changes, as the
  message that changed it is handled, so it works under `serve`.
- **The Meshtastic actor reads protobuf by hand.** It uses `pb-decode` now:
  the hand-rolled walker and its scratch fields are gone.
- **Meshtastic can send.** The focused draft goes out as a channel text.
- **A MeshCore send is counted as sent only after the radio says so**
  (`PACKET_OK`), so `[mc] sent` means the radio took it.

All are proved against real radios - see below.

## The gaps, in the order worth doing them

### 1. A hung radio leaves the draft

`[mc] sent` means a `PACKET_OK` (`writeOKFrame`, type 0) arrived while a send
was outstanding. A `PACKET_OK` that is not answering a send, such as the one
after app-start, does not clear the draft. An error while a send is
outstanding keeps `[mc] err N` and keeps the draft. There is no timeout yet:
a radio that never answers leaves the draft until an error frame, or until a
later slice adds one.

### 2. Smaller things

- The timestamp in a channel text is 0. The reference client sends the host's
  clock. It is accepted on the public channel, and the firmware overrides the
  clock for *direct* messages only, so this is a divergence rather than a
  failure. Peers' replay windows would see the epoch.
- The UI's feed is a fixed ring of bytes in the actor's state. ClankForth's
  rule: "a feed, a log, a history: a list of strings, not a fixed ring of
  bytes in the state". The per-stream transcripts are the same shape.
- The scripts build text with `$clear $+ $@` in about 34 places. ClankForth
  says to use `[: ... ;] build` or `"{} of {}" format`. Note that the `$`
  buffer is **per task** (see below), so this is tidiness rather than a bug.
- The Meshtastic actor reads only portnum 1 (`TEXT_MESSAGE_APP`), which is
  both a direct text and a channel text. Other portnums - a position, a node
  info - are ignored.

## The gotchas that are not visible in the code

- **The Meshtastic radio drops a packet whose id it has seen.** A plain
  counter is not enough: the counter starts again at 1 on every start, and
  the radio still remembers the last run's ids, so the sends are discarded
  silently - the radio transmits nothing and says nothing. The id has to be
  fresh each time. The reference client mixes a counter in the low ten bits
  with twenty-two random bits above, so a restart cannot reuse them; that is
  what `mt-next-id` does now. The symptom is easy to miss: the frame on the
  wire is right, the write succeeds, and nothing arrives.
- **A text is bytes, not characters.** The compose box takes bytes, so a
  UTF-8 letter arrives as bytes over 127. Taking only 32..127 left
  "ünïcödé" as "ncd" - and the message went out that way.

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
| Seeed T1000-E (nRF52840) | `/dev/ttyACM0` | 4032702800 | Meshtastic 2.8.2.d5f1619 |
| Station G3 (nRF52840) | `/dev/ttyACM1` | 2903150001 | Meshtastic 2.8.2.d5f1619 |

Both are on Meshtastic now. They reach each other on the desk; they do not
reach the nearest mesh - that is distance, not a weak transmitter.

A channel message needs no contact, only the default channel both are on, so
one radio can send to the other with nothing set up:

```
meshtastic --port /dev/ttyACM1 --ch-index 0 --sendtext "hello"
```

That is how the Meshtastic decode was proved: plain ascii, the letters that
are also commands, punctuation, an eighty character message and UTF-8 (accented
latin, a tick, CJK) all came through byte-exact; a burst of five in a row all
arrived; and a message over the 160 byte cap is cut to the cap without an
error.

The MeshCore pair - the T1000-E and a Heltec V3 on `/dev/ttyUSB0` - is what
the MeshCore handoff describes, and the pty check covers that path without
hardware.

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
  scratch, `$clear $+ $@`, a fixed ring for a feed).
- **One of its statements is out of date.** It says the `$clear $+ $@` buffer
  is "a shared buffer ... which every actor shares". It has been **per task
  since ClankForth 0.6.0** (2026-11-24): the buffer belongs to the task, and
  an actor's handlers run in their own. Proved by yielding between writing
  and reading it in two actors: each read back its own text. The advice to
  use `build`/`format` still stands; the reason does not. It is worth telling
  upstream - that file is new and everyone building on ClankForth will read it.

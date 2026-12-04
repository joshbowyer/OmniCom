# Notes for a program built on ClankForth

For a program of your own that runs ClankForth: copy this file into its repository - as its `CLAUDE.md` or
`AGENTS.md`, or beside them - so that whoever writes its Forth (a person, or a model) writes it as the language means
it to be written. ClankForth's own CLAUDE.md is for ClankForth's repository; this is the part of it a program on top
needs, and what we have seen programs on top get wrong. Read README.md, then docs/forth.md (the language) and
docs/actors.md (actors); docs/net.md for sockets, timers and devices; docs/hosts.md if the program embeds it in C.

## First: does it need a host at all?

Most programs need none: a script run by the `clankforth` tool, its loop `serve`. The tool gives sockets, timers,
files, other programs, a serial port and the terminal:

- a serial device (a radio, a board): `serial-open ( path n baud -- conn )` - its bytes come to the actor as
  `net-received`, `net-write` sends, `net-closed` when it is unplugged;
- a screen in a terminal: `terminal-open ( -- conn )` - raw, each key's bytes as they come, `terminal-resized`,
  `terminal-size`, put back as the program ends;
- a tool the program supervises: `program-open ( command n -- conn )` - its output read, its input written, its end
  `program-ended ( conn status -- )`;
- a protocol's frames: `protobuf` (Meshtastic's), `be> le>` (a length in a frame), `json`, `base64`, `checksums`.

`examples/serial-console.fs` is all three in 90 lines. Write a host in C only for what the system can't reach
(a board's GPIO pins, a game engine's world) - and then see "If it does" below.

## The loop: rounds, not frames

`serve` runs what can run, then waits for what comes (a socket, a device, a timer, a message). A handler that wants
time to pass waits by the clock: `after ( ms -- timer )` (then `timer-fired`), `sleep-ms`, `await-within-ms`. Don't
build a frame loop (`tick` every 16 ms) to redraw or poll: redraw when something changed, as the message that
changed it is handled; poll nothing - what comes is told. The `frames` vocabulary is for a game's host whose own
loop runs frames.

## Actors

- One actor per thing that has its own state and its own events: a device, a connection, a screen. It owns its
  device's connection; what others need, they are sent.
- An actor's state is `state: ... end-state` fields - its own across handlers. **Not scratch**: a value used within
  one word is a local (`{: a b | c -- :}`, `to c`), never a state field set and read back (`mt-vp !` ... `mt-vp @`).
  Locals are faster, and say what is the word's.
- **Never a plain `variable`** for a handler's work: every actor on the node shares it, and a handler is preempted
  (a slice of steps, then another actor's turn) between any two words. Use locals, the actor's state, or
  `shared-variable` for what is meant to be shared.
- What is sent is a copy, the receiver's own: send a string or bytes, never an address of a buffer (it is reused or
  freed while the receiver reads it).

## Text and bytes

- Text is a string object (`" text"`: one cell) or `addr len` (`s" text"`); every text word takes `addr len`, and a
  string gives it with `string`. Bytes that grow: `<bytes>`, `b-push`, `b-append`, `b-data`.
- Build text with `[: ... %s ... %n ... ;] build` or `"{} of {}" format` - not a shared buffer appended to (`$clear
  $+ $@`), which every actor shares.
- **No `c@` loop over text or what came on a connection**: `each map filter reduce find` take strings, bytes, lists
  and slices; `net-view ( conn -- slice )` gives what came as a sequence. `s-find`, `s-split`, `split1`, `s-slice`,
  `s-starts?` cut text. A frame's fields: `be>` / `le>` for numbers, `subseq` for bytes, `pb-decode` for protobuf.
- A feed, a log, a history: a list of strings (`push`, `nth`, `length`), not a fixed ring of bytes in the state.

## Memory: regions

What a handler makes is freed when it ends. What must outlive it is rescued into the actor's state: `rescue-actor
field !` (and what the state no longer names is let go). At load time, `rescue-all` keeps a thing for the program.
`.objects` shows what is alive; a test that makes objects checks `objects` comes back where it was.

## Words and errors

- Every word has a stack comment, and `;` checks the code against it: write the comment first, and believe the
  warning (`CLANKFORTH_STRICT=1` makes it an error - run tests that way).
- Short words; a comment that says why. `abort" text"`, `throw`, `[: ... ;] catch` (then `error-message`).
- Tests: `USING: tester ;` and `T{ ... -> ... }T`, a file per vocabulary.

## If it does need a host (C)

- Build against `forth.h` (and `actors.h`): a `Forth` is a handle; nothing in `forth_internal.h` is yours.
- Your words: `forth_host_words(f, "myapp.host", words, n)` - a vocabulary of your own, each word with its stack
  effect. A word that takes text takes `addr len` with `forth_pop_text` (a string's reference or an address, both
  checked); one that gives text gives a string with `forth_push_text`; memory the script gave, `forth_memory`.
- Tell an actor what happened with `forth_actor_send` - bytes as `forth_message_bytes(f, buf, n)`, the receiver's
  own: never the address of your buffer.
- Prefer the tool's loop to your own: if your host only adds words, run `forth_tool_main(argc, argv, bind)` and let
  the scripts `serve`. A host with a loop of its own waits in `forth_net_poll(f, ms)` and runs `forth_round(f)`
  (docs/hosts.md); a device of its own goes to the loop as one of the net vocabulary's, not polled beside it.
- CHANGELOG.md says, for each version, what a host must change; docs/hosts.md says how.

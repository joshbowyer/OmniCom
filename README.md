# OmniCom

Operator shell for multi-network radio comms — Meshtastic, MeshCore, Reticulum, JS8Call — driven by a ClankForth actor host.

**Not** a second Reticulum or a unified mesh crypto stack. One omnibus feed, isolated per-network actors, managed optional runtimes under this tree.

## Status

Phase 0 scaffold: C host with `tty-*` prims, feed-first TUI, MeshCore and Meshtastic actors.
The serial ports are ClankForth's own now: `serial-open` is a connection of the net vocabulary.

## Requirements

- 64-bit Linux (x86_64 or ARM64)
- CMake ≥ 3.20, a C11 compiler
- [ClankForth](https://github.com/arnautdaniel/clankforth) sibling checkout at `../clankforth` (or `-DCLANKFORTH_DIR=...`)
- ClankForth 0.9.0 or newer: it names objects by reference, and the host prims here read text the way it expects

## Build

```bash
cmake -S . -B build
cmake --build build
./build/omnicom --smoke    # load scripts, a few frames, exit
./build/omnicom            # feed+tiles TUI (q to quit)
```

`OMNICOM_ROOT` overrides project root discovery (defaults: cwd or parent of `build/`).

## Layout

| path | role |
|------|------|
| `host/` | C main loop, tty prims (the serial ports are ClankForth's) |
| `fs/` | Forth app (UI, protocol actors) |
| `data/` | isolated config/logs/cache (never touches `~/.reticulum` etc.) |
| `vendor/` | cloned protocol references (MeshCore, Meshtastic, RNS, NomadNet, JS8-Tactical) |
| `runtimes/` | future managed venvs / pinned tools |
| `docs/ARCHITECTURE.md` | product + phase plan |

## Doctrine

- Feed-first TUI; network tiles for status; tabs later for per-net + global settings
- Do in Forth: actors, config, framers, TUI state, commands
- Do in C host: serial/tty on the poll loop; optional process bridges
- Attach existing stacks where a full rewrite is unrealistic (RNS, JS8Call TCP)
- Discovery order for tools: config path → managed runtime → system (opt-in)

## License

TBD (pre-repo scaffold).

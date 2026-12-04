# OmniCom architecture

## Product

OmniCom is an **operator shell + runtime supervisor**, not a new mesh network.

- Unified chronological **omnibus feed** (tagged by network)
- **Network tiles/panes** for link status
- **Isolated actors** per protocol/device — no shared cross-protocol routing or crypto
- **Managed runtimes** under `runtimes/` and configs under `data/` or `~/.omnicom` — never hijack `~/.reticulum`, NomadNet dirs, etc.
- **JS8 pane** UX inspired by [JS8-Tactical](https://github.com/s2underground/JS8-Tactical) (ops north star); attach via JS8Call-family TCP API, do not embed the Android APK

Side-by-side radios need separate hardware.

## Process shape

```
┌─────────────────────────────────────────────┐
│  C host (omnicom)                           │
│  serial poll + tty poll + forth_net_poll     │
│  + actor frames (~16ms)                     │
└───────────────┬─────────────────────────────┘
                │ prims: tty-* (serial is ClankForth's)
                ▼
┌─────────────────────────────────────────────┐
│  Forth actors                               │
│  ui ── feed + tiles + keys                  │
│  meshcore / meshtastic / rns / js8 …        │
│  (each owns its device or child process)    │
└─────────────────────────────────────────────┘
```

ClankForth has no public FD-register on net poll. The host **owns** the combined loop.

## Message bus (app-level)

Declared in Forth; C looks up kinds after scripts load:

| kind | args | source |
|------|------|--------|
| `tty-key` | byte | host tty poll → UI owner |
| `net-received` | conn | the net vocabulary's: the serial port and the socket |
| `net-closed` | conn | the net vocabulary's |
| `feed-line` | addr len tag | any net actor → UI |
| `net-status` | net status | any net actor → UI |

No shared crypto or routing across nets.

## Phases

| # | goal |
|---|------|
| 0 | Host serial+tty, empty feed/tiles UI, MeshCore actor stub |
| 1 | MeshCore companion serial framing |
| 2 | Meshtastic protobuf subset over serial/TCP |
| 3 | Reticulum via existing stack (TCP/Local), managed runtime |
| 4 | JS8Call TCP attach + GhostNet-shaped pane |
| 5 | Runtime supervisor (start/stop managed tools, health) |
| 6 | Polish: settings tabs, discovery, packaging |

## Vendor trees

Under `vendor/` for reference and future bridges only — not linked into the Phase 0 binary:

- `meshcore`, `meshtastic-python`, `meshtastic-protobufs`, `reticulum`, `nomadnet`, `JS8-Tactical`

## Forth vs C

| Forth | C host |
|-------|--------|
| UI state, feed, commands | termios serial + raw tty |
| Protocol framers / actors | poll loop + `forth_net_poll` |
| Config load | optional later: spawn bridges |

## ClankForth embed notes

- `add_subdirectory(../clankforth)` → static `clankforth`, includes `src/`
- Headers: `forth.h`, `actors.h`
- Bind: `forth_actors` → `forth_system` → `forth_net` → host prims in vocab `omnicom.host`
- Frame cadence uses public APIs only (`forth_run_tasks`, `forth_actors_frame`, `forth_actors_go_on`, `forth_actors_runnable`, `forth_net_poll`) — not internal `forth_loop_step`

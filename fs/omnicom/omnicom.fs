\ OmniCom UI — four streams, one focused transcript, compose bound to focus.
\ Layout: header | 4 tiles | stream+dest | transcript | compose | footer.
IN: omnicom
USING: actors system net ;

message serial-received ( id addr len -- )
message serial-closed ( id -- )
message feed-line ( addr len -- )
message net-status ( net status -- )
message stream-line ( addr len net -- )  \ chat ingress; status uses feed-line
message mc-send ( text -- )
message mt-send ( text -- )
message send-result ( net ok -- )

\ ---- layout / state -------------------------------------------------------
\ network slot ids (match net-status first arg)
0 constant NET-MC
1 constant NET-MT
2 constant NET-RNS
3 constant NET-JS8
4 constant NET-COUNT
32 constant NET-FEED-MAX   \ per-stream transcript cap (bounded)
0 constant ST-OFF         \ not in build yet
1 constant ST-STUB        \ actor up, no device
2 constant ST-DOWN        \ configured, link down
3 constant ST-UP          \ link up
4 constant ST-ERR

\ feed ring: FEED-MAX lines of LINE-MAX bytes each
128 constant FEED-MAX
160 constant LINE-MAX

\ UI actor state. Field names match the old variables so rows @ / cells net-st + keep working.
\ Cell fields first so the arrays stay aligned. Not shared: each handler must see its own screen.
state: ui-state
    cell field rows
    cell field cols
    cell field ui-ready
    cell field ui-conn          \ the terminal's connection (-1 none)
    cell field ui-count         \ the bytes taken from the terminal
    cell field dirty
    cell field help-on          \ 1 = show help overlay hint in footer
    cell field feed-count       \ how many lines stored (cap FEED-MAX)
    cell field feed-head        \ next write index
    cell field feed-scroll      \ lines up from bottom (0 = pinned to latest)
    cell field esc-state        \ 0 normal, 1 saw ESC, 2 saw ESC[, 5/6 page CSI
    cell field focused      \ current net 0..3
    NET-COUNT cells field unread
    NET-COUNT cells field draft-len
    NET-COUNT cells field net-feed-count
    NET-COUNT cells field net-feed-head
    NET-COUNT cells field net-feed-scroll
    NET-COUNT cells field net-st
    FEED-MAX cells field feed-len
    FEED-MAX LINE-MAX * field feed-buf
    NET-COUNT LINE-MAX * field draft-buf
    NET-COUNT NET-FEED-MAX * cells field net-feed-len
    NET-COUNT NET-FEED-MAX * LINE-MAX * field net-feed-buf
    1 field hch
end-state

: net-st@ ( i -- n )  cells net-st + @ ;
: net-st! ( n i -- )  cells net-st + ! ;

\ ---- tty helpers ----------------------------------------------------------
: tw ( addr len -- )  ui-conn @ net-write ;

: cls ( -- )  s\" \x1b[2J\x1b[H" tw ;
: hide-cursor ( -- )  s\" \x1b[?25l" tw ;
: show-cursor ( -- )  s\" \x1b[?25h" tw ;
: alt-on ( -- )  s\" \x1b[?1049h" tw ;
: alt-off ( -- )  s\" \x1b[?1049l" tw ;
: reset-attr ( -- )  s\" \x1b[0m" tw ;
: bold ( -- )  s\" \x1b[1m" tw ;
: dim ( -- )  s\" \x1b[2m" tw ;
: rev-vid ( -- )  s\" \x1b[7m" tw ;
: cyan ( -- )  s\" \x1b[36m" tw ;
: green ( -- )  s\" \x1b[32m" tw ;
: yellow ( -- )  s\" \x1b[33m" tw ;
: red ( -- )  s\" \x1b[31m" tw ;
: blue ( -- )  s\" \x1b[34m" tw ;
: magenta ( -- )  s\" \x1b[35m" tw ;

: goto ( r c -- )
    {: r c :}
    s\" \x1b[" tw  r n>str tw  s\" ;" tw  c n>str tw  s\" H" tw ;

\ clear from cursor to end of line
: el ( -- )  s\" \x1b[K" tw ;

\ write at most n chars of addr len, then pad/truncate to width w
: put-field ( addr len w -- )
    {: a n w :}
    n w min {: m :}
    a m tw
    w m - 0 max 0 ?do  s"  " tw  loop ;

: hline ( ch w -- )
    {: ch w :}
    ch hch c!
    w 0 max 0 ?do  hch 1 tw  loop ;

\ ---- feed ring ------------------------------------------------------------
: feed-slot ( i -- addr )  LINE-MAX * feed-buf + ;
: feed-len@ ( i -- n )  cells feed-len + @ ;
: feed-len! ( n i -- )  cells feed-len + ! ;

\ logical line i (0 = oldest stored) -> ring index
: feed-idx ( i -- ring )
    feed-count @ FEED-MAX < if  exit  then
    feed-head @ + FEED-MAX mod ;

: feed-clear ( -- )
    0 feed-count !  0 feed-head !  0 feed-scroll ! ;

: feed-push ( addr len -- )
    {: a n :}
    n 0 max LINE-MAX min {: m :}
    feed-head @ {: i :}
    a  i feed-slot  m  move
    m i feed-len!
    i 1+ FEED-MAX mod feed-head !
    feed-count @ FEED-MAX < if  1 feed-count +!  then
    \ if pinned to bottom, stay; if scrolled, keep view (no auto jump)
    feed-scroll @ 0= if  0 feed-scroll !  then
    -1 dirty ! ;

: feed-line-at ( logical -- addr len )
    {: i :}
    i feed-idx {: r :}
    r feed-slot  r feed-len@ ;

\ ---- network labels -------------------------------------------------------
: net-name ( i -- addr len )
    dup NET-MC  = if  drop  s" MeshCore"  exit  then
    dup NET-MT  = if  drop  s" Meshtastic"  exit  then
    dup NET-RNS = if  drop  s" Reticulum"  exit  then
    dup NET-JS8 = if  drop  s" JS8"  exit  then
    drop s" ?" ;

: net-tag ( i -- addr len )
    dup NET-MC  = if  drop  s" MC"  exit  then
    dup NET-MT  = if  drop  s" MT"  exit  then
    dup NET-RNS = if  drop  s" RNS"  exit  then
    dup NET-JS8 = if  drop  s" JS8"  exit  then
    drop s" ?" ;

: st-name ( st -- addr len )
    dup ST-OFF  = if  drop  s" --"  exit  then
    dup ST-STUB = if  drop  s" stub"  exit  then
    dup ST-DOWN = if  drop  s" down"  exit  then
    dup ST-UP   = if  drop  s" up"  exit  then
    dup ST-ERR  = if  drop  s" err"  exit  then
    drop s" ?" ;

: st-color ( st -- )
    dup ST-UP   = if  drop green  exit  then
    dup ST-STUB = if  drop yellow  exit  then
    dup ST-DOWN = if  drop red  exit  then
    dup ST-ERR  = if  drop red  exit  then
    drop dim ;

\ ---- per-net feed ring (bounded, separate from status feed) -------------
: net-feed-slot ( net i -- addr )
    {: n i :}  i LINE-MAX *  n NET-FEED-MAX * LINE-MAX * +  net-feed-buf + ;
: net-feed-len@ ( net i -- n )  {: n i :}  i cells  n NET-FEED-MAX * cells + net-feed-len + @ ;
: net-feed-len! ( n net i -- )  {: n0 net i :}  i cells  net NET-FEED-MAX * cells + net-feed-len + n0 swap ! ;
: net-feed-count@ ( net -- n )  cells net-feed-count + @ ;
: net-feed-count! ( n net -- )  cells net-feed-count + ! ;
: net-feed-head@ ( net -- n )  cells net-feed-head + @ ;
: net-feed-head! ( n net -- )  cells net-feed-head + ! ;
: net-feed-scroll@ ( net -- n )  cells net-feed-scroll + @ ;
: net-feed-scroll! ( n net -- )  cells net-feed-scroll + ! ;
: unread@ ( net -- n )  cells unread + @ ;
: unread! ( n net -- )  cells unread + ! ;
: draft-len@ ( net -- n )  cells draft-len + @ ;
: draft-len! ( n net -- )  cells draft-len + ! ;
: draft-addr ( net -- addr )  LINE-MAX * draft-buf + ;

: net-feed-clear ( net -- )
    {: n :}  0 n net-feed-count!  0 n net-feed-head!  0 n net-feed-scroll! ;

: net-feed-push ( addr len net -- )
    {: a n0 net :}
    n0 0 max LINE-MAX min {: m :}
    net net-feed-head@ {: i :}
    a  net i net-feed-slot  m  move
    m net i net-feed-len!
    i 1+ NET-FEED-MAX mod net net-feed-head!
    net net-feed-count@ NET-FEED-MAX < if
        net net-feed-count@ 1+ net net-feed-count!
    then
    net net-feed-scroll@ 0= if  0 net net-feed-scroll!  then
    -1 dirty ! ;

: net-feed-idx ( net logical -- ring )
    {: net i :}
    net net-feed-count@ NET-FEED-MAX < if
        i
    else
        i net net-feed-head@ + NET-FEED-MAX mod
    then ;

: net-feed-line-at ( net logical -- addr len )
    {: net i :}
    net i net-feed-idx {: r :}
    net r net-feed-slot  net r net-feed-len@ ;

\ ---- geometry / per-net transcript rows -----------------------------------
: feed-top ( -- r )  7 ;
: feed-bot ( -- r )  rows @ 3 - ;
: feed-rows ( -- n )  feed-bot feed-top - 1+  1 max ;
: footer-row ( -- r )  rows @ ;
: compose-row ( -- r )  rows @ 2 - ;
: status-row ( -- r )  6 ;

: fit-size ( r c -- r' c' )  40 max swap  8 max swap ;

: measure ( -- )  terminal-size fit-size  cols ! rows ! ;

\ ---- drawing --------------------------------------------------------------
: draw-header ( -- )
    1 1 goto rev-vid bold
    $clear  s" OmniCom  0.0.1" $+  $@ cols @ 1- put-field
    reset-attr el ;

: tile-w ( -- w )  cols @ NET-COUNT /  1 max ;

: tile-text ( net w -- addr len )
    {: net w :}
    $clear  net net-tag $+  s"  " $+  net net-st@ st-name $+
    w 14 > if  s"  " $+  net net-name $+  then  $@ ;

: draw-tile ( net col w -- )
    {: net col w :}
    3 col goto
    net net-st@ st-color
    net focused @ = if  rev-vid  then
    net w tile-text w put-field
    reset-attr
    net focused @ <>  w 4 >=  and if
        net unread@ {: u :}
        u 0> if
            3  col w + 2 -  goto yellow
            u 99 min n>str 2 put-field
            reset-attr
        then
    then ;

: draw-tiles ( -- )
    tile-w {: twid :}
    NET-COUNT 0 ?do
        i  i twid * 1+  twid draw-tile
    loop
    3  NET-COUNT twid * 1+  goto el
    4 1 goto dim  cols @ 1- 0 max 0 ?do s" -" tw loop  reset-attr el ;

: dest-name ( net -- addr len )
    dup NET-MC  = if  drop s" no contact" exit then
    dup NET-MT  = if  drop s" primary channel" exit then
    dup NET-RNS = if  drop s" not connected" exit then
    dup NET-JS8 = if  drop s" not connected" exit then
    drop s" ?" ;

: draw-dest-line ( -- )
    5 1 goto dim
    $clear
    focused @ net-name $+
    s"  -> " $+
    focused @ dest-name $+
    $@ cols @ 1- put-field
    reset-attr el ;

: draw-status-strip ( -- )
    status-row 1 goto cyan
    feed-count @ 0> if
        feed-count @ 1- feed-line-at  cols @ 1- put-field
    else
        el
    then
    reset-attr ;

: draw-transcript ( -- )
    feed-rows {: fr :}  focused @ {: fnet :}
    fnet net-feed-count@ {: fc :}
    fc fr min {: shown :}
    fc fnet net-feed-scroll@ - 0 max {: end :}
    end shown - 0 max {: start :}
    fr 0 ?do
        feed-top i + 1 goto
        start i + {: li :}
        li end < li fc < and if
            fnet li net-feed-line-at cols @ 1- put-field
        else el then
    loop ;

: draw-compose ( -- )
    compose-row 1 goto
    $clear
    focused @ net-tag $+
    s" > " $+
    focused @ draft-addr  focused @ draft-len@  $+
    $@ cols @ 1- put-field
    reset-attr el ;

: draw-footer ( -- )
    footer-row 1 goto rev-vid
    $clear
    help-on @ if
        s"  C-1..4 focus  arrows scroll  PgUp/PgDn page  Home/End  C-l redraw  C-q quit" $+
    else
        s"  C-q quit  C-g help  C-1..4 focus" $+
    then
    $@ cols @ 1- put-field  reset-attr el ;

: draw-screen ( -- )
    measure
    hide-cursor
    draw-header
    draw-tiles
    draw-dest-line
    draw-status-strip
    draw-transcript
    draw-compose
    draw-footer
    0 dirty ! ;

\ Redraw as the message that changed the screen is handled. No tick.
: paint ( -- )
    ui-ready @ 0= if exit then
    dirty @ 0= if exit then
    draw-screen ;

\ ---- seed / API ------------------------------------------------------------
: ui-feed ( addr len -- )  feed-push ;

: ui-net! ( status net -- )  net-st!  -1 dirty !  paint ;

: seed-nets ( -- )
    ST-STUB NET-MC  net-st!
    ST-OFF  NET-MT  net-st!
    ST-OFF  NET-RNS net-st!
    ST-OFF  NET-JS8 net-st! ;

: seed-feed ( -- )
    feed-clear
    s" [sys] MeshCore and Meshtastic can connect; Reticulum and JS8 are off" feed-push ;

\ ---- input ----------------------------------------------------------------
: quit-ui ( -- )  show-cursor alt-off reset-attr bye ;

: focused-scroll-up ( -- )
    focused @ {: f :}
    f net-feed-count@ feed-rows - 0 max {: maxsc :}
    f net-feed-scroll@ 1+ maxsc min f net-feed-scroll!
    -1 dirty ! ;

: focused-scroll-down ( -- )
    focused @ net-feed-scroll@ 1- 0 max focused @ net-feed-scroll!
    -1 dirty ! ;

: focused-scroll-top ( -- )
    focused @ net-feed-count@ feed-rows - 0 max focused @ net-feed-scroll!
    -1 dirty ! ;

: focused-scroll-bot ( -- )
    0 focused @ net-feed-scroll!  -1 dirty ! ;

: focused-page-up ( -- )
    focused @ {: f :}
    f net-feed-count@ feed-rows - 0 max {: maxsc :}
    f net-feed-scroll@ feed-rows + maxsc min f net-feed-scroll!
    -1 dirty ! ;

: focused-page-down ( -- )
    focused @ {: f :}
    f net-feed-scroll@ feed-rows - 0 max f net-feed-scroll!
    -1 dirty ! ;

: switch-focus ( newnet -- )
    0 max NET-COUNT 1- min {: n :}
    n focused !
    0 n unread!
    -1 dirty ! ;

: handle-compose-char ( b -- )
    {: b :}
    focused @ {: f :}
    b 8 = b 127 = or if
        f draft-len@ 0> if
            f draft-len@ 1- f draft-len!
        then
        -1 dirty !
        exit
    then
    \ every byte a message can hold, not just the ASCII ones: a UTF-8 letter
    \ arrives as bytes over 127, and dropping them left "ünïcödé" as "ncd"
    b 32 256 within if
        f draft-len@ LINE-MAX 1- < if
            b  f draft-addr f draft-len@ +  c!
            f draft-len@ 1+ f draft-len!
        then
        -1 dirty !
    then ;

shared-variable mc-actor
-1 mc-actor !
shared-variable mt-actor
-1 mt-actor !

\ The commands are on control keys, so every printable character can be typed:
\ a letter that is also a command (q, h, g, r, ?, a digit) went into the
\ command, not the draft. Ctrl-Q quits, Ctrl-R redraws, Ctrl-G is the help,
\ Ctrl-1..4 pick the stream; the arrows, Home/End and PgUp/PgDn scroll.
: handle-key ( byte -- )
    {: b :}
    esc-state @ 0= if
        b 27 = if 1 esc-state ! exit then
        b 17 = if quit-ui exit then                        \ Ctrl-Q
        b 18 = if -1 dirty ! exit then                     \ Ctrl-R
        b 7 = if help-on @ 0= help-on ! -1 dirty ! exit then \ Ctrl-G
        b 1 = if 0 switch-focus exit then                  \ Ctrl-1
        b 2 = if 1 switch-focus exit then
        b 3 = if 2 switch-focus exit then
        b 4 = if 3 switch-focus exit then
        b 12 = if -1 dirty ! exit then                     \ Ctrl-L
        b 3 = if quit-ui exit then                         \ Ctrl-C
        b 10 = b 13 = or if
            focused @ NET-MC = if
                focused @ draft-len@ 0= if exit then
                mc-actor @ 0< if
                    s" [mc] send failed" feed-push
                    exit
                then
                focused @ draft-addr focused @ draft-len@ >string drop
                mc-actor @ send mc-send
                exit
            then
            focused @ NET-MT = if
                focused @ draft-len@ 0= if exit then
                mt-actor @ 0< if
                    s" [mt] send failed" feed-push
                    exit
                then
                focused @ draft-addr focused @ draft-len@ >string drop
                mt-actor @ send mt-send
                exit
            then
            s" [sys] send not wired" feed-push
            exit
        then
        b 8 = b 127 = or  b 32 256 within  or if
            b handle-compose-char exit
        then
        exit
    then
    esc-state @ 1 = if
        b [char] [ = if 2 esc-state ! else 0 esc-state ! then
        exit
    then
    esc-state @ 2 = if
        b [char] 5 = if 5 esc-state ! exit then
        b [char] 6 = if 6 esc-state ! exit then
        0 esc-state !
        b [char] A = if focused-scroll-up exit then
        b [char] B = if focused-scroll-down exit then
        b [char] H = if focused-scroll-top exit then
        b [char] F = if focused-scroll-bot exit then
        b [char] C = if focused @ 1+ switch-focus exit then
        b [char] D = if focused @ 1- switch-focus exit then
        exit
    then
    b [char] ~ = if
        esc-state @ 5 = if focused-page-up else focused-page-down then
    then
    0 esc-state ! ;

\ the terminal's bytes: each key as it comes
: ui-keys ( addr len -- )
    0 ?do dup c@ handle-key 1+ loop drop ;

\ ---- ui actor -------------------------------------------------------------
behaviour ui
  on spawned ( -- )
      0 ui-ready !
      0 help-on !
      0 esc-state !
      0 focused !
      NET-COUNT 0 do  0 i unread!  0 i draft-len!  i net-feed-clear  loop
      feed-clear
      seed-nets
      seed-feed
      -1 dirty !
      terminal? if
          terminal-open ui-conn !
          alt-on
          -1 ui-ready !
          draw-screen
      else
          s" omnicom: ui up (no tty / smoke)" type cr
          s" omnicom: feed lines=" type feed-count @ . cr
      then ;

  \ the terminal's bytes: each key as it comes
  on net-received ( conn -- )
      dup ui-conn @ <> if  drop exit  then
      dup net-input
      dup ui-count !
      ui-keys
      ui-count @ swap net-consume
      paint ;

  on terminal-resized ( conn -- )  drop -1 dirty ! paint ;

  on feed-line ( addr len -- )  feed-push paint ;

  on stream-line ( addr len net -- )
      {: a n net :}
      net 0< net NET-COUNT >= or if exit then
      a n net net-feed-push
      net focused @ <> if  net unread@ 1+ net unread!  then
      -1 dirty !
      ui-ready @ 0= if
          s" omnicom: stream " type
          net net-tag type
          s"  " type
          a n type
          cr
      then
      paint ;

  on net-status ( net status -- )
      {: net st :}
      net 0< net NET-COUNT >= or if exit then
      st net net-st!
      -1 dirty !
      paint ;

  on send-result ( net ok -- )
      {: net ok :}
      net dup NET-MC = swap NET-MT = or 0= if exit then
      ok 1 = if
          0 net draft-len!
          -1 dirty !
      then
      paint ;

  on killed ( -- )
      ui-ready @ if  show-cursor alt-off reset-attr  then ;
end-behaviour

shared-variable ui-id
-1 ui-id !

: omnicom-start ( -- )
    ui ui-state s" ui" spawn ui-id !
    ui-id @ 0< if s" omnicom: failed to spawn ui" type cr then ;

: ui-actor ( -- id )  ui-id @ ;

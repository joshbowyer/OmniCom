\ OmniCom UI — feed-first operator shell (Phase 0 empty but real).
\ Layout: header | network tiles | feed | footer. Host owns termios; we paint ANSI.
IN: omnicom
USING: actors system omnicom.host frames ;

message tty-key ( byte -- )
message serial-received ( id addr len -- )
message serial-closed ( id -- )
message feed-line ( addr len -- )
message net-status ( net status -- )

\ ---- layout / state -------------------------------------------------------
\ network slot ids (match net-status first arg)
0 constant NET-MC
1 constant NET-MT
2 constant NET-RNS
3 constant NET-JS8
4 constant NET-COUNT

\ status codes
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
    cell field dirty
    cell field help-on          \ 1 = show help overlay hint in footer
    cell field feed-count       \ how many lines stored (cap FEED-MAX)
    cell field feed-head        \ next write index
    cell field feed-scroll      \ lines up from bottom (0 = pinned to latest)
    cell field esc-state        \ 0 normal, 1 saw ESC, 2 saw ESC[
    cell field prev-rows
    cell field prev-cols
    NET-COUNT cells field net-st
    FEED-MAX cells field feed-len
    FEED-MAX LINE-MAX * field feed-buf
    1 field hch
end-state

: net-st@ ( i -- n )  cells net-st + @ ;
: net-st! ( n i -- )  cells net-st + ! ;

\ ---- tty helpers ----------------------------------------------------------
: tw ( addr len -- )  tty-write ;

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

\ ---- geometry -------------------------------------------------------------
\ row 1: header
\ row 2: blank
\ row 3: tiles
\ row 4: separator
\ row 5..rows-2: feed
\ row rows-1: blank sep
\ row rows: footer

: feed-top ( -- r )  5 ;
: feed-bot ( -- r )  rows @ 2 - ;
: feed-rows ( -- n )  feed-bot feed-top - 1+  1 max ;
: footer-row ( -- r )  rows @ ;

\ tty-size leaves ( rows cols ). Clamp once; both measure and maybe-resize use this.
: fit-size ( r c -- r' c' )
    40 max swap
    8 max swap ;

: measure ( -- )
    tty-size fit-size
    cols ! rows ! ;

\ ---- drawing --------------------------------------------------------------
: draw-header ( -- )
    1 1 goto rev-vid bold
    $clear
    s" OmniCom  0.0.1  operator shell" $+
    $@ cols @ 1- put-field
    reset-attr
    el ;

\ one tile is exactly w columns. Names only when the tile is wide enough.
: tile-w ( -- w )  cols @ NET-COUNT /  1 max ;

: tile-text ( net w -- addr len )
    {: net w :}
    $clear
    net net-tag $+
    s"  " $+
    net net-st@ st-name $+
    w 14 > if
        s"  " $+
        net net-name $+
    then
    $@ ;

: draw-tile ( net col w -- )
    {: net col w :}
    3 col goto
    net net-st@ st-color
    net w tile-text w put-field
    reset-attr ;

: draw-tiles ( -- )
    tile-w {: twid :}
    NET-COUNT 0 ?do
        i  i twid * 1+  twid draw-tile
    loop
    3  NET-COUNT twid * 1+  goto el
    4 1 goto dim
    cols @ 1- 0 max 0 ?do  s" -" tw  loop
    reset-attr el ;

\ visible window into feed
: draw-feed ( -- )
    feed-rows {: fr :}
    feed-count @ {: fc :}
    fc fr min {: shown :}
    \ bottom-aligned: last `shown` lines, shifted by scroll
    fc feed-scroll @ - 0 max  {: end :}   \ exclusive end logical index
    end shown - 0 max  {: start :}
    fr 0 ?do
        feed-top i +  1 goto
        start i +  {: li :}
        li end <  li fc < and if
            li feed-line-at
            \ color tag prefix [xx]
            over c@ [char] [ = if  cyan  then
            cols @ 1- put-field
            reset-attr
        else
            el
        then
    loop ;

: footer-text ( -- addr len )
    $clear
    help-on @ if
        s"  j/k scroll  g/G top/bot  r redraw  h help  q quit" $+
    else
        s"  feed " $+
        feed-count @ n>str $+
        s"  lines" $+
        feed-scroll @ 0> if
            s"  +" $+  feed-scroll @ n>str $+
        then
        s"   |  q quit  h help  j/k scroll  r redraw" $+
    then
    $@ ;

: draw-footer ( -- )
    footer-row 1 goto rev-vid
    footer-text cols @ 1- put-field
    reset-attr
    el ;

: draw-screen ( -- )
    measure
    rows @ prev-rows !  cols @ prev-cols !
    hide-cursor
    draw-header
    draw-tiles
    draw-feed
    draw-footer
    0 dirty ! ;

: maybe-resize ( -- )
    tty-size fit-size {: r c :}
    r prev-rows @ =  c prev-cols @ = and if  exit  then
    r rows !  c cols !
    -1 dirty ! ;

\ ---- seed / public API for other actors -----------------------------------
: ui-feed ( addr len -- )  feed-push ;

: ui-net! ( status net -- )  net-st!  -1 dirty ! ;

: seed-feed ( -- )
    feed-clear
    s" [sys] OmniCom phase 0 - empty operator shell" feed-push
    s" [sys] networks: MC=stub  MT=off  RNS=off  JS8=off" feed-push
    s" [sys] no radios attached; serial/tty host ready" feed-push
    s" [sys] keys: j/k scroll, g/G top/bottom, h help, r redraw, q quit" feed-push ;

: seed-nets ( -- )
    ST-STUB NET-MC  net-st!
    ST-OFF  NET-MT  net-st!
    ST-OFF  NET-RNS net-st!
    ST-OFF  NET-JS8 net-st! ;

\ ---- input ----------------------------------------------------------------
: quit-ui ( -- )
    show-cursor alt-off reset-attr tty-restore bye ;

: scroll-up ( -- )
    feed-count @ feed-rows - 0 max {: maxsc :}
    feed-scroll @ 1+ maxsc min feed-scroll !
    -1 dirty ! ;

: scroll-down ( -- )
    feed-scroll @ 1- 0 max feed-scroll !
    -1 dirty ! ;

: scroll-top ( -- )
    feed-count @ feed-rows - 0 max feed-scroll !
    -1 dirty ! ;

: scroll-bot ( -- )
    0 feed-scroll !  -1 dirty ! ;

: handle-key ( byte -- )
    {: b :}
    esc-state @ 0= if
        b 27 = if  1 esc-state !  exit  then
        b [char] q =  b [char] Q = or if  quit-ui  exit  then
        b [char] r =  b 12 = or if  -1 dirty !  exit  then   \ r or ^L
        b [char] h =  b [char] ? = or if  help-on @ 0= help-on !  -1 dirty !  exit  then
        b [char] j = if  scroll-down  exit  then
        b [char] k = if  scroll-up  exit  then
        b [char] g = if  scroll-top  exit  then
        b [char] G = if  scroll-bot  exit  then
        b 3 = if  quit-ui  exit  then   \ ^C
        exit
    then
    esc-state @ 1 = if
        b [char] [ = if  2 esc-state !  else  0 esc-state !  then
        exit
    then
    \ esc-state = 2 : CSI final (arrows)
    0 esc-state !
    b [char] A = if  scroll-up  exit  then     \ up
    b [char] B = if  scroll-down  exit  then   \ down
    b [char] H = if  scroll-top  exit  then    \ home
    b [char] F = if  scroll-bot  exit  then    \ end
    ;

\ ---- ui actor -------------------------------------------------------------
behaviour ui
  on spawned ( -- )
      0 ui-ready !
      0 help-on !
      0 esc-state !
      0 prev-rows !
      0 prev-cols !
      seed-nets
      seed-feed
      -1 dirty !
      tty-isatty if
          tty-raw drop
          self tty-owner!
          alt-on
          self subscribe tick
          -1 ui-ready !
          draw-screen
      else
          self subscribe tick
          s" omnicom: ui up (no tty / smoke)" type cr
          s" omnicom: feed lines=" type feed-count @ . cr
      then ;

  on tick ( -- )
      ui-ready @ 0= if  exit  then
      maybe-resize
      dirty @ if  draw-screen  then ;

  on tty-key ( byte -- )
      handle-key ;

  on feed-line ( addr len -- )
      feed-push ;

  on net-status ( net status -- )
      {: net st :}
      net 0< net NET-COUNT >= or if  exit  then
      st net net-st!
      -1 dirty ! ;

  on killed ( -- )
      show-cursor alt-off reset-attr tty-restore ;
end-behaviour

shared-variable ui-id
-1 ui-id !

: omnicom-start ( -- )
    ui ui-state s" ui" spawn ui-id !
    ui-id @ 0< if
        s" omnicom: failed to spawn ui" type cr
    then ;

\ other actors: s" text"  ui-id @ send feed-line
: ui-actor ( -- id )  ui-id @ ;

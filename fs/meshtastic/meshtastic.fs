\ Meshtastic companion transport — Phase 2 first slice.
\ One want-config handshake, one FromRadio reply read. No firmware, no protobuf
\ library: the frame's fields are walked by hand, and only my_info's node number
\ and config_complete are read. With no device: a stub, so --smoke stays green.
IN: meshtastic
USING: actors system omnicom.host omnicom net ;

\ The framer's phases: 0 hunt 0x94, 1 expect 0xC3, 2 len hi, 3 len lo, 4 body.
\ The link: 0 none, 1 serial, 2 tcp.
state: mt-state
    cell field mt-id           \ the serial id (-1 none: slot 0 is a valid one)
    cell field mt-conn         \ the connection's handle (0 can be one)
    cell field mt-has-conn     \ 1 while mt-conn is ours
    cell field mt-phase
    cell field mt-need
    cell field mt-fill
    cell field mt-link
    cell field mt-hostlen      \ the host's bytes in mt-host
    cell field mt-tlen         \ the whole target's bytes
    cell field mt-port
    cell field mt-ci           \ the target's last colon: its place
    cell field mt-pi           \ the port's digits: the place
    cell field mt-pv           \ ... the value
    cell field mt-pc           \ ... the byte
    cell field mt-scan         \ the scan for the colon: the place
    cell field mt-lastc        \ ... the last colon
    cell field mt-vp           \ a varint: the place
    cell field mt-vv           \ ... the value
    cell field mt-vs           \ ... the shift
    cell field mt-vc           \ ... the byte
    cell field mt-tag          \ a field's tag
    cell field mt-val          \ a varint field's value
    cell field mt-len          \ a length-delimited field's length
    cell field mt-p            \ the frame's walk: the place
    cell field mt-e            \ ... the end
    cell field mt-q            \ my_info's walk: the place
    cell field mt-f            \ ... the end
    cell field mt-slen         \ ... its length
    cell field mt-itag         \ my_info's tag
    cell field mt-ival         \ ... a varint's value
    cell field mt-ilen         \ ... a length
    cell field mt-count        \ the bytes taken from the net buffer
    cell field mt-bad          \ 1: the frame is dropped
    512 field mt-rx
    96 field mt-line
    128 field mt-host
end-state

\ ---- the feed and the status ------------------------------------------------
\ OMNICOM_MT_TRACE set: also print the line. Unset must not print.
: mt-feed ( addr len -- )
    s" OMNICOM_MT_TRACE" getenv if
        2drop
        2dup type cr
    then
    ui-actor send feed-line ;

: mt-status ( status -- )
    NET-MT swap ui-actor send net-status ;

: mt-stub ( -- )
    NET-MT ST-STUB ui-actor send net-status
    s" [mt] meshtastic actor online (no device)" mt-feed ;

\ copy the task's buffer into our own line before it is sent: the task's is reused
: mt-emit ( -- )
    $@
    dup 95 > if  drop 95  then
    >r
    mt-line r@ move
    mt-line r> mt-feed ;

\ ---- the handshake -----------------------------------------------------------
\ 32 bytes of 0xC3 (the Python client's wake) then the want-config frame:
\ magic 94 C3, length 2 (big-endian), payload 18 01 (ToRadio field 3, id 1).
: mt-handshake-bytes ( -- addr len )
    s\" \xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\xc3\x94\xc3\x00\x02\x18\x01" ;

: mt-handshake ( -- )
    mt-link @ 1 = if
        mt-id @ mt-handshake-bytes serial-write
        38 = if  exit  then
        mt-id @ 0< 0= if  mt-id @ serial-close  then
        -1 mt-id !
        0 mt-link !
        ST-ERR mt-status
        s" [mt] write failed" mt-feed
        exit
    then
    mt-link @ 2 = if
        mt-handshake-bytes mt-conn @ net-write
    then ;

\ ---- serial ------------------------------------------------------------------
\ slot 0 is a valid serial id, so an unset id is -1, never 0
: mt-try-serial ( path n -- )
    dup 0= if
        2drop
        exit
    then
    s-bytes            \ the path by its bytes' address: the host prim reads memory
    115200 serial-open
    dup 0< if
        drop
        -1 mt-id !
        ST-ERR mt-status
        s" [mt] serial open failed" mt-feed
        exit
    then
    mt-id !
    mt-id @ self serial-owner!
    1 mt-link !
    ST-DOWN mt-status
    s" [mt] serial open" mt-feed
    mt-handshake ;

\ ---- tcp ---------------------------------------------------------------------
\ the target: host or host:port. The last colon splits it. No IPv6.
: mt-scan-colon ( -- )
    0 mt-scan !
    -1 mt-lastc !
    begin
        mt-scan @ mt-tlen @ >= if  exit  then
        mt-host mt-scan @ + c@ 58 = if  mt-scan @ mt-lastc !  then
        1 mt-scan +!
    again ;

: mt-parse-port ( start -- n )    \ digits from start to the end; -1 if not a number
    mt-pi !
    0 mt-pv !
    begin
        mt-pi @ mt-tlen @ < if
            mt-host mt-pi @ + c@ mt-pc !
            mt-pc @ 48 < mt-pc @ 57 > or if  -1 exit  then
            mt-pv @ 10 * mt-pc @ 48 - + mt-pv !
            mt-pv @ 65535 > if  -1 exit  then
            1 mt-pi +!
        else
            mt-pv @ exit
        then
    again ;

: mt-bad-target ( -- )
    ST-ERR mt-status
    s" [mt] bad tcp target" mt-feed ;

\ connect is not blocking: the connection is made as the loop runs, and this actor
\ owns it. Its failure is an error raised, not a value: it is caught here.
: mt-connect ( -- conn )
    mt-host mt-hostlen @ mt-port @ connect ;

: mt-tcp-connect ( -- )
    ['] mt-connect catch if
        ST-ERR mt-status
        s" [mt] tcp connect failed" mt-feed
        exit
    then
    mt-conn !
    1 mt-has-conn !
    2 mt-link !
    ST-DOWN mt-status ;

: mt-tcp-start ( s n -- )
    s-bytes
    dup 120 > if  2drop mt-bad-target exit  then
    dup mt-tlen !
    mt-host swap move
    mt-scan-colon
    mt-lastc @ mt-ci !
    mt-ci @ 0< if
        4403 mt-port !
        mt-tlen @ mt-hostlen !
    else
        mt-ci @ 1+ mt-parse-port mt-port !
        mt-ci @ mt-hostlen !
    then
    mt-port @ 1 < mt-port @ 65535 > or if  mt-bad-target exit  then
    mt-tcp-connect ;

\ ---- the framer --------------------------------------------------------------
: mt-reset ( -- )
    0 mt-phase !
    0 mt-need !
    0 mt-fill !
    0 mt-bad ! ;

: mt-hunt ( c -- )
    148 = if  1 mt-phase !  then ;

\ a stray byte (a device's log text, the wake bytes) is not an error
: mt-magic ( c -- )
    dup 195 = if  drop  2 mt-phase ! exit  then
    148 = if  exit  then
    0 mt-phase ! ;

: mt-len-hi ( c -- )
    mt-need !
    3 mt-phase ! ;

: mt-len-lo ( c -- )
    mt-need @ 8 lshift +
    dup 0= if
        drop
        mt-reset
        exit
    then
    dup 512 > if
        drop
        mt-reset
        ST-ERR mt-status
        s" [mt] frame too long" mt-feed
        exit
    then
    mt-need !
    0 mt-fill !
    4 mt-phase ! ;

\ ---- the protobuf subset -----------------------------------------------------
\ A varint: five bytes at most, seven bits each. The place in mt-vp, the value
\ in mt-vv. A varint that doesn't finish drops the frame.
: mt-varint ( addr end -- addr' value true | addr' false )
    {: a e :}
    a e >= if  a 0 false exit  then
    a mt-vp !
    0 mt-vv !
    0 mt-vs !
    begin
        mt-vp @ e >= if  mt-vp @ 0 false exit  then
        mt-vp @ c@ mt-vc !
        mt-vc @ 127 and mt-vs @ lshift mt-vv @ or mt-vv !
        mt-vs @ 7 + mt-vs !
        1 mt-vp +!
        mt-vc @ 128 and if
            mt-vs @ 35 >= if  mt-vp @ 0 false exit  then
        else
            mt-vp @ mt-vv @ true exit
        then
    again ;

: mt-bad-frame ( -- )    \ the frame is dropped: no error line
    mt-reset
    1 mt-bad ! ;

: mt-node ( n -- )
    ST-UP mt-status
    $clear
    s" [mt] node " $+
    n>str $+
    mt-emit ;

\ my_info: one level down. Field 1 (my_node_num) is read, the rest is skipped.
: mt-iw0 ( -- )
    mt-q @ mt-f @ mt-varint
    0= if  2drop mt-bad-frame exit  then
    mt-ival ! mt-q !
    mt-itag @ 3 rshift 1 = if
        mt-ival @ mt-node
    then ;

: mt-iw2 ( -- )
    mt-q @ mt-f @ mt-varint
    0= if  2drop mt-bad-frame exit  then
    mt-ilen ! mt-q !
    mt-q @ mt-ilen @ + mt-f @ > if  mt-bad-frame exit  then
    mt-q @ mt-ilen @ + mt-q ! ;

: mt-iw8 ( -- )
    mt-q @ 8 + mt-f @ > if  mt-bad-frame exit  then
    mt-q @ 8 + mt-q ! ;

: mt-iw4 ( -- )
    mt-q @ 4 + mt-f @ > if  mt-bad-frame exit  then
    mt-q @ 4 + mt-q ! ;

: mt-walk-info ( addr len -- )
    swap mt-q !
    dup mt-slen !
    drop
    mt-q @ mt-slen @ + mt-f !
    begin
        mt-bad @ if  exit  then
        mt-q @ mt-f @ >= if  exit  then
        mt-q @ mt-f @ mt-varint
        0= if  2drop mt-bad-frame exit  then
        mt-itag ! mt-q !
        mt-itag @ 7 and
        dup 0 = if  drop mt-iw0  else
        dup 2 = if  drop mt-iw2  else
        dup 1 = if  drop mt-iw8  else
        dup 5 = if  drop mt-iw4  else
        drop mt-bad-frame
        then then then then
    again ;

\ a varint field of the frame
: mt-w0 ( -- )
    mt-p @ mt-e @ mt-varint
    0= if  2drop mt-bad-frame exit  then
    mt-val ! mt-p !
    mt-tag @ 3 rshift 7 = if      \ config_complete_id
        mt-val @ 1 = if
            s" [mt] config complete" mt-feed
        then
    then ;

\ a length-delimited field of the frame: my_info is walked, the rest is skipped
: mt-w2 ( -- )
    mt-p @ mt-e @ mt-varint
    0= if  2drop mt-bad-frame exit  then
    mt-len ! mt-p !
    mt-p @ mt-len @ + mt-e @ > if  mt-bad-frame exit  then
    mt-tag @ 3 rshift 3 = if
        mt-p @ mt-len @ mt-walk-info
    then
    mt-p @ mt-len @ + mt-p ! ;

: mt-w8 ( -- )    \ a fixed 64-bit field
    mt-p @ 8 + mt-e @ > if  mt-bad-frame exit  then
    mt-p @ 8 + mt-p ! ;

: mt-w4 ( -- )    \ a fixed 32-bit field
    mt-p @ 4 + mt-e @ > if  mt-bad-frame exit  then
    mt-p @ 4 + mt-p ! ;

: mt-walk ( -- )
    mt-rx mt-p !
    mt-rx mt-need @ + mt-e !
    begin
        mt-bad @ if  exit  then
        mt-p @ mt-e @ >= if  exit  then
        mt-p @ mt-e @ mt-varint
        0= if  2drop mt-bad-frame exit  then
        mt-tag ! mt-p !
        mt-tag @ 7 and
        dup 0 = if  drop mt-w0  else
        dup 2 = if  drop mt-w2  else
        dup 1 = if  drop mt-w8  else
        dup 5 = if  drop mt-w4  else
        drop mt-bad-frame
        then then then then
    again ;

: mt-frame ( -- )
    mt-walk ;

\ the body: into mt-rx, and the frame read when it is whole
: mt-body ( c -- )
    mt-rx mt-fill @ + c!
    1 mt-fill +!
    mt-fill @ mt-need @ = if
        mt-frame
        mt-reset
    then ;

: mt-byte ( c -- )
    mt-phase @ 0 = if  mt-hunt exit  then
    mt-phase @ 1 = if  mt-magic exit  then
    mt-phase @ 2 = if  mt-len-hi exit  then
    mt-phase @ 3 = if  mt-len-lo exit  then
    mt-phase @ 4 = if  mt-body exit  then
    drop ;

\ walk the host buffer now: it is reused on the next poll
: mt-eat ( addr len -- )
    over + swap
    begin
        2dup >
    while
        dup c@ mt-byte
        1+
    repeat
    2drop ;

\ ---- the actor ---------------------------------------------------------------
: mt-close-serial ( -- )
    mt-id @ 0< 0= if  mt-id @ serial-close  then
    -1 mt-id ! ;

: mt-try-env ( -- )
    s" OMNICOM_MT_SERIAL" getenv if
        dup 0<> if  mt-try-serial exit  then
        2drop
    then
    s" OMNICOM_MT_TCP" getenv if
        dup 0<> if  mt-tcp-start exit  then
        2drop
    then
    mt-stub ;

behaviour meshtastic-node
  on spawned ( -- )
      -1 mt-id !
      0 mt-has-conn !
      0 mt-link !
      mt-reset
      s" OMNICOM_MT_SERIAL" getenv if
          dup 0<> if  mt-try-serial else 2drop then
      else
          s" OMNICOM_MT_TCP" getenv if
              dup 0<> if  mt-tcp-start else 2drop then
          else
              mt-stub
          then
      then ;

  on serial-received ( id addr len -- )
      rot
      mt-id @ <> if  2drop exit  then
      mt-eat ;

  on serial-closed ( id -- )
      mt-id @ <> if  exit  then
      -1 mt-id !
      0 mt-link !
      ST-DOWN mt-status
      s" [mt] serial closed" mt-feed ;

  on net-connected ( conn -- )
      mt-has-conn @ 0= if  drop exit  then
      mt-conn @ <> if  exit  then
      s" [mt] tcp open" mt-feed
      mt-handshake ;

  on net-received ( conn -- )
      mt-has-conn @ 0= if  drop exit  then
      dup mt-conn @ <> if  drop exit  then
      dup net-input
      dup mt-count !
      mt-eat
      mt-count @ swap net-consume ;

  on net-closed ( conn -- )
      mt-has-conn @ 0= if  drop exit  then
      mt-conn @ <> if  exit  then
      0 mt-has-conn !
      0 mt-link !
      ST-DOWN mt-status
      s" [mt] tcp closed" mt-feed ;

  on killed ( -- )
      mt-close-serial
      mt-has-conn @ if  mt-conn @ net-close  then
      0 mt-has-conn ! ;
end-behaviour

: meshtastic-start ( -- )
    meshtastic-node mt-state s" meshtastic" spawn drop ;

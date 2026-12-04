\ Meshtastic companion transport — Phase 2 first slice.
\ One want-config handshake, one FromRadio reply read. No firmware. The frame's
\ fields are read with pb-decode: my_info's node number, config_complete_id,
\ and portnum 1 text. Channel text goes out the same way: portnum 1,
\ broadcast, no ack. With no device: a stub, so --smoke stays green.
IN: meshtastic
USING: actors system omnicom net protobuf ;

\ The framer's phases: 0 hunt 0x94, 1 expect 0xC3, 2 len hi, 3 len lo, 4 body.
\ The link: 0 none, 1 serial, 2 tcp.
state: mt-state
    cell field mt-conn         \ the connection: the serial port or the socket (-1 none)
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
    cell field mt-count        \ the bytes taken from the net buffer
    cell field mt-bad          \ 1: the frame is dropped
    cell field mt-pktid        \ last outbound packet id; 0 means none yet
    512 field mt-rx
    96 field mt-line
    128 field mt-host
    160 field mt-chat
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
    mt-handshake-bytes mt-conn @ net-write ;

\ ---- serial ------------------------------------------------------------------
\ slot 0 is a valid serial id, so an unset id is -1, never 0
: mt-try-serial ( path n -- )
    dup 0= if
        2drop
        exit
    then

    115200 serial-open
    mt-conn !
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
: mt-connect ( -- )
    mt-host mt-hostlen @ mt-port @ connect mt-conn ! ;

: mt-tcp-connect ( -- )
    ['] mt-connect catch if
        ST-ERR mt-status
        s" [mt] tcp connect failed" mt-feed
    else
        2 mt-link !
        ST-DOWN mt-status
    then ;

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

\ ---- the frame ---------------------------------------------------------------
\ FromRadio, read with pb-decode. Field 3 is my_info (the node number). Field 7
\ is config_complete_id. Field 2 is a MeshPacket; its field 4 is Data. Portnum
\ 1 with a payload is channel or direct text. A frame that is not whole is
\ dropped: no error line. The chat bytes are copied before the send: a send is
\ queued, and the string would be gone before the UI read it.

: mt-bad-frame ( -- )    \ the frame is dropped: no error line
    mt-reset
    1 mt-bad ! ;

: mt-node ( n -- )
    ST-UP mt-status
    $clear
    s" [mt] node " $+
    n>str $+
    mt-emit ;

\ portnum 1 text. Empty is ignored. At most 160 bytes, the chat field's size.
: mt-text ( s -- )
    string {: a n :}
    n 0= if exit then
    n 160 > if 160 to n then
    a mt-chat n move
    mt-chat n NET-MT ui-actor send stream-line ;

\ Data: field 1 portnum, field 2 payload. Anything but portnum 1 is ignored.
: mt-from-data ( m -- )
    {: m :}
    1 m at if
        1 = if
            2 m at if mt-text then
        then
    then ;

\ one FromRadio. A missing field is not an error.
: mt-from-radio ( m -- )
    {: m :}
    3 m at if
        string pb-decode {: info :}
        1 info at if mt-node then
    then
    7 m at if
        1 = if s" [mt] config complete" mt-feed then
    then
    2 m at if
        string pb-decode {: pkt :}
        4 pkt at if
            string pb-decode mt-from-data
        then
    then ;

: mt-frame ( -- )
    [: mt-rx mt-need @ pb-decode mt-from-radio ;] catch
    if mt-bad-frame then ;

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

\ A length under 128 is one byte. 128..16383 is two: the low 7 bits with the
\ continuation bit, then the rest. Text is capped at 160, so two bytes is enough.
: mt-push-var ( n b -- )
    {: n b :}
    n 127 u> if
        n 127 and 128 or b b-push
        n 7 rshift b b-push
    else
        n b b-push
    then ;

\ fixed32, little-endian. MeshPacket to and id are this, not a varint.
: mt-push-u32 ( u b -- )
    {: u b :}
    u 255 and b b-push
    u 8 rshift 255 and b b-push
    u 16 rshift 255 and b b-push
    u 24 rshift 255 and b b-push ;

\ Never 0: the radio drops an id of 0. First send is 1.
\ The radio also drops an id it has seen, so the id must not repeat: a plain
\ counter starts again at 1 on every start and the radio still remembers the
\ last run's ids. The reference client mixes a counter in the low ten bits
\ with twenty-two random bits above, so a restart cannot reuse them.
: mt-next-id ( -- u )
    mt-pktid @ 1+ $3FF and
    $400000 random 10 lshift
    or
    dup 0= if drop 1 then
    dup mt-pktid ! ;

\ ---- the actor ---------------------------------------------------------------
: mt-close-serial ( -- )
    mt-conn @ 0< 0= if  mt-conn @ net-close  then
    -1 mt-conn !
    0 mt-link ! ;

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
      -1 mt-conn !
      0 mt-link !
      0 mt-pktid !
      mt-reset
      mt-try-env ;

  \ the serial port and the socket are both the net vocabulary's now, so both
  \ come the same way: net-received with the bytes, net-closed at the end
  on net-connected ( conn -- )
      dup mt-conn @ <> if  drop exit  then
      drop
      s" [mt] tcp open" mt-feed
      mt-handshake ;

  on net-received ( conn -- )
      dup mt-conn @ <> if  drop exit  then
      dup net-input
      dup mt-count !
      mt-eat
      mt-count @ swap net-consume ;

  on net-closed ( conn -- )
      dup mt-conn @ <> if  drop exit  then
      drop
      mt-link @ 1 = if
          s" [mt] serial closed" mt-feed
      else
          s" [mt] tcp closed" mt-feed
      then
      -1 mt-conn !
      0 mt-link !
      ST-DOWN mt-status ;

  \ Channel text. The radio fills from and the hop limit. Frame dies with the handler.
  on mt-send ( text -- )
      string
      dup 160 > if drop 160 then
      {: a n :}
      <bytes> {: data :}
      8 data b-push
      1 data b-push
      18 data b-push
      n data mt-push-var
      a n data b-append
      <bytes> {: pkt :}
      21 pkt b-push
      255 pkt b-push
      255 pkt b-push
      255 pkt b-push
      255 pkt b-push
      34 pkt b-push
      data b-data nip pkt mt-push-var
      data b-data pkt b-append
      53 pkt b-push
      mt-next-id pkt mt-push-u32
      88 pkt b-push
      70 pkt b-push
      <bytes> {: radio :}
      10 radio b-push
      pkt b-data nip radio mt-push-var
      pkt b-data radio b-append
      <bytes> {: frame :}
      148 frame b-push
      195 frame b-push
      radio b-data nip
      dup 8 rshift 255 and frame b-push
      255 and frame b-push
      radio b-data frame b-append
      mt-conn @ 0< if
          ST-ERR mt-status
          s" [mt] send failed" mt-feed
          NET-MT 0 ui-actor send send-result
          exit
      then
      frame b-data mt-conn @ net-write
      s" [mt] sent" mt-feed
      NET-MT 1 ui-actor send send-result ;

  on killed ( -- )
      mt-close-serial ;
end-behaviour

: meshtastic-start ( -- )
    meshtastic-node mt-state s" meshtastic" spawn mt-actor ! ;

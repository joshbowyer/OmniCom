\ MeshCore companion transport — handshake plus one pulled message.
\ No device path: same stub as Phase 0, so --smoke stays green.
IN: meshcore
USING: actors system omnicom net ;

\ phases: 0 hunt '>', 1 len lo, 2 len hi, 3 body. Reset after each frame.
state: mc-state
    cell field mc-conn
    cell field mc-phase
    cell field mc-need
    cell field mc-fill
    cell field mc-wait
    cell field mc-count
    176 field mc-rx
    96 field mc-line
    160 field mc-chat
    cell field mc-pending
    cell field mc-timer         \ the timer that gives up on a send nobody answers
end-state

\ OMNICOM_MC_TRACE set: also print the line. Unset must not print.
: mc-feed ( addr len -- )
    s" OMNICOM_MC_TRACE" getenv if
        2drop
        2dup type cr
    then
    ui-actor send feed-line ;

: mc-status ( status -- )
    NET-MC swap ui-actor send net-status ;

: mc-stub ( -- )
    NET-MC ST-STUB ui-actor send net-status
    s" [mc] companion actor online (no serial device)" mc-feed ;

\ a connection's handle can be 0, so an unset one is -1, never 0
: mc-close ( -- )
    mc-conn @ 0< 0= if  mc-conn @ net-close  then
    -1 mc-conn ! ;

\ the write: net-write keeps the bytes till they can go, so the only thing to
\ check is that the connection is still there
: mc-conn-live? ( -- flag )
    mc-conn @ net-ended? 0= ;

: mc-write ( addr len -- )
    mc-conn-live? if
        mc-conn @ net-write
    else
        2drop
        mc-close
        ST-ERR mc-status
        s" [mc] write failed" mc-feed
    then ;

\ '<' le16(15) 0x01 + 7 zero bytes + "omnicom"
: mc-app-start ( -- )
    s\" \x3c\x0f\x00\x01\x00\x00\x00\x00\x00\x00\x00omnicom"
    mc-write ;

\ '<' le16(1) CMD_SYNC_NEXT_MESSAGE. One command at a time.
: mc-sync ( -- )
    mc-wait @ if  exit  then
    s\" \x3c\x01\x00\x0a"
    mc-write
    1 mc-wait ! ;

\ copy into actor state before send: $+ / n>str die with the handler
: mc-emit ( -- )
    $@
    dup 95 > if  drop 95  then
    >r
    mc-line r@ move
    mc-line r> mc-feed ;

: mc-up ( -- )
    ST-UP mc-status
    $clear
    s" [mc] up " $+
    mc-need @ 58 > if
        mc-rx 58 + c@ if
            mc-rx 58 +  mc-need @ 58 -  $+
        else
            s" self-info" $+
        then
    else
        s" self-info" $+
    then
    mc-emit ;

: mc-bad ( -- )
    ST-ERR mc-status
    $clear
    s" [mc] err " $+
    mc-rx c@ n>str $+
    mc-emit ;

\ text offset, or 0 if this type has no text. Do not c@ past a short frame.
: mc-text-off ( -- off )
    mc-rx c@ 7 = if
        mc-need @ 9 < if  13 exit  then
        mc-rx 8 + c@ 2 = if  17  else  13  then
        exit
    then
    mc-rx c@ 16 = if
        mc-need @ 12 < if  16 exit  then
        mc-rx 11 + c@ 2 = if  20  else  16  then
        exit
    then
    mc-rx c@ 8 = if  8 exit  then
    mc-rx c@ 17 = if  11 exit  then
    0 ;

: mc-chat-send ( -- )
    mc-text-off
    dup mc-need @ < 0= if drop exit then
    mc-need @ over -
    dup 160 > if drop 160 then
    dup 0= if 2drop exit then
    {: off n :}
    mc-rx off + mc-chat n move
    mc-chat n NET-MC ui-actor send stream-line ;

: mc-msg ( -- )
    mc-chat-send
    $clear
    s" [mc] msg " $+
    mc-text-off
    dup mc-need @ < if
        mc-rx over +
        mc-need @ rot -
        $+
    else
        drop
    then
    mc-emit ;

: mc-got-msg ( n -- )
    drop
    0 mc-wait !
    mc-msg
    mc-sync ;

\ 0 ok, 5 self-info, 131 waiting, 10 no-more, 1 err, 7/16/8/17 text. Else ignore.
\ A type-0 ok answers a send only while one is outstanding. App-start gets one too.
: mc-frame ( -- )
    mc-rx c@
    dup 0 = if
        drop
        mc-pending @ 0= if exit then
        0 mc-pending !
        mc-timer @ cancel-timer  0 mc-timer !
        s" [mc] sent" mc-feed
        NET-MC 1 ui-actor send send-result
        exit
    then
    dup 5 = if  drop mc-up exit  then
    dup 131 = if  drop mc-sync exit  then
    dup 10 = if  drop 0 mc-wait ! exit  then
    dup 1 = if
        drop
        mc-pending @ if
            0 mc-pending !
            mc-timer @ cancel-timer  0 mc-timer !
            NET-MC 0 ui-actor send send-result
        then
        mc-bad
        exit
    then
    dup 7 = if  mc-got-msg exit  then
    dup 16 = if  mc-got-msg exit  then
    dup 8 = if  mc-got-msg exit  then
    dup 17 = if  mc-got-msg exit  then
    drop ;

\ framer reset only. mc-wait stays until the matching reply.
: mc-reset ( -- )
    0 mc-phase !
    0 mc-need !
    0 mc-fill ! ;

: mc-hunt ( c -- )
    62 = if  1 mc-phase !  then ;

: mc-len-lo ( c -- )
    mc-need !
    2 mc-phase ! ;

: mc-len-hi ( c -- )
    8 lshift  mc-need @ +
    dup 0= if
        drop
        mc-reset
        exit
    then
    dup 176 > if
        drop
        mc-reset
        ST-ERR mc-status
        s" [mc] frame too long" mc-feed
        exit
    then
    mc-need !
    0 mc-fill !
    3 mc-phase ! ;

: mc-body ( c -- )
    mc-rx mc-fill @ + c!
    1 mc-fill +!
    mc-fill @ mc-need @ = if
        mc-frame
        mc-reset
    then ;

: mc-byte ( c -- )
    mc-phase @ 0 = if  mc-hunt exit  then
    mc-phase @ 1 = if  mc-len-lo exit  then
    mc-phase @ 2 = if  mc-len-hi exit  then
    mc-phase @ 3 = if  mc-body exit  then
    drop ;

\ walk the host buffer now; it is reused on the next poll
: mc-eat ( addr len -- )
    over + swap
    begin
        2dup >
    while
        dup c@ mc-byte
        1+
    repeat
    2drop ;

: mc-try-open ( path n -- )
    dup 0= if
        2drop
        mc-stub
        exit
    then

    115200 serial-open
    mc-conn !
    s" [mc] serial open" mc-feed
    mc-app-start ;

behaviour meshcore-companion
  on spawned ( -- )
      -1 mc-conn !
      0 mc-pending !
      0 mc-timer !
      mc-reset
      s" OMNICOM_MC_SERIAL" getenv if
          mc-try-open
      else
          mc-stub
      then ;

  \ the device's bytes come as the connection's: read them, walk them, take them
  on net-received ( conn -- )
      dup mc-conn @ <> if  drop exit  then
      dup net-input
      dup mc-count !
      mc-eat
      mc-count @ swap net-consume ;

  on net-closed ( conn -- )
      dup mc-conn @ <> if  drop exit  then
      drop
      -1 mc-conn !
      NET-MC ST-DOWN ui-actor send net-status
      s" [mc] serial closed" mc-feed ;

  \ Public channel text. Frame dies with the handler. Do not close the port on a short write.
  on mc-send ( text -- )
      string
      dup 133 > if drop 133 then
      {: a n :}
      <bytes> {: frame :}
      [char] < frame b-push
      n 7 + 255 and frame b-push
      0 frame b-push
      3 frame b-push
      0 frame b-push
      0 frame b-push
      0 frame b-push
      0 frame b-push
      0 frame b-push
      0 frame b-push
      a n frame b-append
      mc-conn @ 0< if
          ST-ERR mc-status
          s" [mc] send failed" mc-feed
          NET-MC 0 ui-actor send send-result
          exit
      then
      frame b-data mc-conn @ net-write
      1 mc-pending !
      10000 after mc-timer ! ;

  \ The radio did not answer the send. The draft stays: the text is not lost,
  \ but the operator is told the send did not happen.
  on timer-fired ( timer -- )
      dup mc-timer @ <> if  drop exit  then
      drop
      0 mc-timer !
      mc-pending @ 0= if exit then
      0 mc-pending !
      ST-ERR mc-status
      s" [mc] send timed out" mc-feed
      NET-MC 0 ui-actor send send-result ;

  on killed ( -- )
      mc-close ;
end-behaviour

: meshcore-start ( -- )
    meshcore-companion mc-state s" meshcore" spawn mc-actor ! ;

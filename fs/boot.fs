\ OmniCom boot — load vocabs, spawn UI + protocol stubs.
\ Host owns the loop (no serve).
USING: actors system omnicom meshcore meshtastic ;

\ Message kinds live in omnicom/meshcore vocabs (C host looks them up after load).

omnicom-start
meshcore-start
meshtastic-start

.( omnicom: boot ok) cr

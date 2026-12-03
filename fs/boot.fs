\ OmniCom boot — load vocabs, spawn UI + protocol stubs.
\ Host owns the loop (no serve).
USING: actors system omnicom meshcore ;

\ Message kinds live in omnicom/meshcore vocabs (C host looks them up after load).

omnicom-start
meshcore-start

.( omnicom: boot ok) cr

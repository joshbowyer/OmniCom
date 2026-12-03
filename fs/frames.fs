\ Compatibility shim for older ClankForth, which has no frames vocabulary.
\ Newer cores already define frames and its tick constants in C. This file
\ must not define tick, frame-end, or held-tick, or it would hide those.

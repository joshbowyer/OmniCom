/* Raw TTY / ANSI prims for OmniCom feed-first UI. */
#ifndef OMNICOM_TTY_H
#define OMNICOM_TTY_H

#include "actors.h"

void omnicom_tty_bind(Forth *f);
/* Drain stdin keys into ring; if owner set, send tty-key messages. */
int omnicom_tty_poll(Forth *f);
void omnicom_tty_shutdown(void);

#endif

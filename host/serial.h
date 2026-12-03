/* Serial/USB prims + host-side poll for OmniCom. */
#ifndef OMNICOM_SERIAL_H
#define OMNICOM_SERIAL_H

#include "actors.h"

#define OMNICOM_SERIAL_MAX 8
#define OMNICOM_SERIAL_BUF 4096

void omnicom_serial_bind(Forth *f);
/* Non-blocking read of open ports; queues serial-received to owner actors when data arrives. */
int omnicom_serial_poll(Forth *f);
void omnicom_serial_shutdown(void);

#endif

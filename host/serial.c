/* Host serial ports: termios open/read/write, polled outside ClankForth net. */
#include "serial.h"

#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <termios.h>
#include <unistd.h>

typedef struct {
    int fd;
    int owner; /* actor id, -1 none */
    speed_t speed;
    char path[256];
    unsigned char buf[OMNICOM_SERIAL_BUF];
} SerialPort;

static SerialPort sPorts[OMNICOM_SERIAL_MAX];
static int sKindReceived = -1; /* message serial-received ( id addr len -- ) */
static int sKindClosed = -1;   /* message serial-closed ( id -- ) */

static speed_t baud_to_speed(int baud) {
    switch (baud) {
    case 9600:
        return B9600;
    case 19200:
        return B19200;
    case 38400:
        return B38400;
    case 57600:
        return B57600;
    case 115200:
        return B115200;
    case 230400:
        return B230400;
    case 460800:
        return B460800;
    case 921600:
        return B921600;
    default:
        return B115200;
    }
}

static int alloc_slot(void) {
    int i;
    for (i = 0; i < OMNICOM_SERIAL_MAX; i++) {
        if (sPorts[i].fd < 0) {
            return i;
        }
    }
    return -1;
}

static int valid_id(Cell id) { return id >= 0 && id < OMNICOM_SERIAL_MAX && sPorts[id].fd >= 0; }

static void close_port(int id) {
    if (id < 0 || id >= OMNICOM_SERIAL_MAX) {
        return;
    }
    if (sPorts[id].fd >= 0) {
        close(sPorts[id].fd);
        sPorts[id].fd = -1;
    }
    sPorts[id].owner = -1;
    sPorts[id].path[0] = 0;
}

/* serial-open ( path-addr path-len baud -- id | -1 )
 * The path is its bytes' address, not a string's reference: the script asks
 * for `s-bytes` (ClankForth: a host's prim that reads text asks the script
 * for the bytes). */
static void p_serial_open(Forth *f, Word *w) {
    Cell baud = forth_pop(f);
    Cell len = forth_pop(f);
    Cell addr = forth_pop(f);
    char path[256];
    int slot, fd;
    struct termios tio;
    (void)w;

    if (len <= 0 || len >= (Cell)sizeof(path) || addr == 0) {
        forth_push(f, -1);
        return;
    }
    memcpy(path, (const void *)(uintptr_t)addr, (size_t)len);
    path[len] = 0;

    slot = alloc_slot();
    if (slot < 0) {
        forth_push(f, -1);
        return;
    }

    fd = open(path, O_RDWR | O_NOCTTY | O_NONBLOCK);
    if (fd < 0) {
        forth_push(f, -1);
        return;
    }
    if (tcgetattr(fd, &tio) != 0) {
        close(fd);
        forth_push(f, -1);
        return;
    }
    cfmakeraw(&tio);
    {
        speed_t sp = baud_to_speed((int)baud);
        cfsetispeed(&tio, sp);
        cfsetospeed(&tio, sp);
    }
    tio.c_cflag |= (CLOCAL | CREAD);
    tio.c_cc[VMIN] = 0;
    tio.c_cc[VTIME] = 0;
    if (tcsetattr(fd, TCSANOW, &tio) != 0) {
        close(fd);
        forth_push(f, -1);
        return;
    }

    sPorts[slot].fd = fd;
    sPorts[slot].owner = -1;
    sPorts[slot].speed = baud_to_speed((int)baud);
    snprintf(sPorts[slot].path, sizeof(sPorts[slot].path), "%s", path);
    forth_push(f, slot);
}

/* serial-close ( id -- ) */
static void p_serial_close(Forth *f, Word *w) {
    Cell id = forth_pop(f);
    (void)w;
    close_port((int)id);
}

/* serial-write ( id addr len -- n | -1 ) */
static void p_serial_write(Forth *f, Word *w) {
    Cell len = forth_pop(f);
    Cell addr = forth_pop(f);
    Cell id = forth_pop(f);
    ssize_t n;
    (void)w;

    if (!valid_id(id) || len < 0 || addr == 0) {
        forth_push(f, -1);
        return;
    }
    n = write(sPorts[id].fd, (const void *)(uintptr_t)addr, (size_t)len);
    if (n < 0) {
        if (errno == EAGAIN || errno == EWOULDBLOCK) {
            forth_push(f, 0);
        } else {
            forth_push(f, -1);
        }
        return;
    }
    forth_push(f, (Cell)n);
}

/* serial-read ( id addr len -- n | -1 )  non-blocking */
static void p_serial_read(Forth *f, Word *w) {
    Cell len = forth_pop(f);
    Cell addr = forth_pop(f);
    Cell id = forth_pop(f);
    ssize_t n;
    (void)w;

    if (!valid_id(id) || len < 0 || addr == 0) {
        forth_push(f, -1);
        return;
    }
    n = read(sPorts[id].fd, (void *)(uintptr_t)addr, (size_t)len);
    if (n < 0) {
        if (errno == EAGAIN || errno == EWOULDBLOCK) {
            forth_push(f, 0);
        } else {
            forth_push(f, -1);
        }
        return;
    }
    forth_push(f, (Cell)n);
}

/* serial-owner! ( id actor -- ) */
static void p_serial_owner(Forth *f, Word *w) {
    Cell actor = forth_pop(f);
    Cell id = forth_pop(f);
    (void)w;
    if (valid_id(id)) {
        sPorts[id].owner = (int)actor;
    }
}

/* serial-fd ( id -- fd | -1 ) */
static void p_serial_fd(Forth *f, Word *w) {
    Cell id = forth_pop(f);
    (void)w;
    forth_push(f, valid_id(id) ? sPorts[id].fd : -1);
}

void omnicom_serial_bind(Forth *f) {
    int i;
    Word *w;
    Vocab *was = forth_current(f);
    Vocab *v = forth_vocab(f, "omnicom.host");

    for (i = 0; i < OMNICOM_SERIAL_MAX; i++) {
        sPorts[i].fd = -1;
        sPorts[i].owner = -1;
        sPorts[i].path[0] = 0;
    }

    forth_set_current(f, v); /* scripts: USING: omnicom.host ; */
    v->state = VOCAB_LOADED;

    w = forth_prim(f, "serial-open", p_serial_open);
    forth_set_effect(f, w, "( path-bytes-addr path-len baud -- id )");
    w = forth_prim(f, "serial-close", p_serial_close);
    forth_set_effect(f, w, "( id -- )");
    w = forth_prim(f, "serial-write", p_serial_write);
    forth_set_effect(f, w, "( id addr len -- n )");
    w = forth_prim(f, "serial-read", p_serial_read);
    forth_set_effect(f, w, "( id addr len -- n )");
    w = forth_prim(f, "serial-owner!", p_serial_owner);
    forth_set_effect(f, w, "( id actor -- )");
    w = forth_prim(f, "serial-fd", p_serial_fd);
    forth_set_effect(f, w, "( id -- fd )");

    forth_set_current(f, was);
}

int omnicom_serial_poll(Forth *f) {
    int i, any = 0;

    if (sKindReceived < 0) {
        sKindReceived = forth_actor_kind(f, "serial-received");
    }
    if (sKindClosed < 0) {
        sKindClosed = forth_actor_kind(f, "serial-closed");
    }

    for (i = 0; i < OMNICOM_SERIAL_MAX; i++) {
        ssize_t n;
        if (sPorts[i].fd < 0) {
            continue;
        }
        /* VMIN=0 makes a tty read() return 0 when nothing is waiting.
           That is not a hangup. poll says idle vs readable; a readable
           fd that then returns 0 is the peer closing. */
        {
            struct pollfd pfd;
            pfd.fd = sPorts[i].fd;
            pfd.events = POLLIN;
            pfd.revents = 0;
            if (poll(&pfd, 1, 0) <= 0) {
                continue;
            }
            if ((pfd.revents & (POLLIN | POLLHUP | POLLERR | POLLNVAL)) == 0) {
                continue;
            }
        }
        n = read(sPorts[i].fd, sPorts[i].buf, sizeof(sPorts[i].buf));
        if (n > 0) {
            any = 1;
            if (sPorts[i].owner >= 0 && sKindReceived >= 0) {
                Cell args[3];
                args[0] = i;
                args[1] = (Cell)(uintptr_t)sPorts[i].buf;
                args[2] = (Cell)n;
                forth_actor_send(f, -1, sPorts[i].owner, sKindReceived, args, 3);
            }
        } else if (n == 0 || (errno != EAGAIN && errno != EWOULDBLOCK)) {
            int owner = sPorts[i].owner;
            close_port(i);
            any = 1;
            if (owner >= 0 && sKindClosed >= 0) {
                Cell args[1];
                args[0] = i;
                forth_actor_send(f, -1, owner, sKindClosed, args, 1);
            }
        }
    }
    return any;
}

void omnicom_serial_shutdown(void) {
    int i;
    for (i = 0; i < OMNICOM_SERIAL_MAX; i++) {
        close_port(i);
    }
}

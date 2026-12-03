/* Raw terminal I/O for feed-first TUI (ANSI from Forth; C owns termios). */
#include "tty.h"

#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <termios.h>
#include <unistd.h>

#define TTY_KEY_RING 256

static struct termios sSaved;
static int sRaw;
static int sIsTty;
static int sOwner = -1; /* actor receiving tty-key */
static int sKindKey = -1;
static unsigned char sRing[TTY_KEY_RING];
static int sRingLen;

/* Cooked stdin read() blocks. The UI actor is what enters raw mode, and it
 * cannot run until the host loop frames — so stdin must never block the loop. */
static void stdin_nonblock(void) {
    int flags = fcntl(STDIN_FILENO, F_GETFL, 0);
    if (flags >= 0) {
        (void)fcntl(STDIN_FILENO, F_SETFL, flags | O_NONBLOCK);
    }
}

static void restore_tty(void) {
    if (sRaw && sIsTty) {
        tcsetattr(STDIN_FILENO, TCSAFLUSH, &sSaved);
        /* show cursor, reset */
        const char *reset = "\033[?25h\033[0m";
        (void)write(STDOUT_FILENO, reset, strlen(reset));
        sRaw = 0;
    }
}

/* tty-raw ( -- flag ) enter raw mode; false if not a tty */
static void p_tty_raw(Forth *f, Word *w) {
    struct termios t;
    (void)w;
    sIsTty = isatty(STDIN_FILENO) && isatty(STDOUT_FILENO);
    if (!sIsTty) {
        forth_push(f, 0);
        return;
    }
    if (sRaw) {
        forth_push(f, -1);
        return;
    }
    if (tcgetattr(STDIN_FILENO, &sSaved) != 0) {
        forth_push(f, 0);
        return;
    }
    t = sSaved;
    cfmakeraw(&t);
    t.c_cc[VMIN] = 0;
    t.c_cc[VTIME] = 0;
    if (tcsetattr(STDIN_FILENO, TCSANOW, &t) != 0) {
        fprintf(stderr, "omnicom: tty-raw failed: %s\n", strerror(errno));
        forth_push(f, 0);
        return;
    }
    sRaw = 1;
    atexit(restore_tty);
    forth_push(f, -1);
}

/* tty-restore ( -- ) */
static void p_tty_restore(Forth *f, Word *w) {
    (void)f;
    (void)w;
    restore_tty();
}

/* tty-size ( -- rows cols ) */
static void p_tty_size(Forth *f, Word *w) {
    struct winsize ws;
    (void)w;
    if (ioctl(STDOUT_FILENO, TIOCGWINSZ, &ws) == 0 && ws.ws_row > 0 && ws.ws_col > 0) {
        forth_push(f, ws.ws_row);
        forth_push(f, ws.ws_col);
    } else {
        forth_push(f, 24);
        forth_push(f, 80);
    }
}

/* tty-write ( addr len -- ) */
static void p_tty_write(Forth *f, Word *w) {
    Cell len = forth_pop(f);
    Cell addr = forth_pop(f);
    (void)w;
    if (len > 0 && addr != 0) {
        (void)write(STDOUT_FILENO, (const void *)(uintptr_t)addr, (size_t)len);
    }
}

/* tty-read ( addr len -- n ) non-blocking keys into buffer */
static void p_tty_read(Forth *f, Word *w) {
    Cell len = forth_pop(f);
    Cell addr = forth_pop(f);
    ssize_t n;
    (void)w;
    if (len <= 0 || addr == 0) {
        forth_push(f, 0);
        return;
    }
    n = read(STDIN_FILENO, (void *)(uintptr_t)addr, (size_t)len);
    if (n < 0) {
        forth_push(f, 0);
        return;
    }
    forth_push(f, (Cell)n);
}

/* tty-owner! ( actor -- ) */
static void p_tty_owner(Forth *f, Word *w) {
    (void)w;
    sOwner = (int)forth_pop(f);
}

/* tty-isatty ( -- flag ) */
static void p_tty_isatty(Forth *f, Word *w) {
    (void)w;
    forth_push(f, (isatty(STDIN_FILENO) && isatty(STDOUT_FILENO)) ? -1 : 0);
}

void omnicom_tty_bind(Forth *f) {
    Word *w;
    Vocab *was = forth_current(f);
    Vocab *v = forth_vocab(f, "omnicom.host");

    sRaw = 0;
    sOwner = -1;
    sRingLen = 0;
    sKindKey = -1;
    stdin_nonblock();

    forth_set_current(f, v); /* scripts: USING: omnicom.host ; */
    v->state = VOCAB_LOADED;

    w = forth_prim(f, "tty-raw", p_tty_raw);
    forth_set_effect(f, w, "( -- flag )");
    w = forth_prim(f, "tty-restore", p_tty_restore);
    forth_set_effect(f, w, "( -- )");
    w = forth_prim(f, "tty-size", p_tty_size);
    forth_set_effect(f, w, "( -- rows cols )");
    w = forth_prim(f, "tty-write", p_tty_write);
    forth_set_effect(f, w, "( addr len -- )");
    w = forth_prim(f, "tty-read", p_tty_read);
    forth_set_effect(f, w, "( addr len -- n )");
    w = forth_prim(f, "tty-owner!", p_tty_owner);
    forth_set_effect(f, w, "( actor -- )");
    w = forth_prim(f, "tty-isatty", p_tty_isatty);
    forth_set_effect(f, w, "( -- flag )");

    forth_set_current(f, was);
}

int omnicom_tty_poll(Forth *f) {
    unsigned char tmp[64];
    ssize_t n;
    int any = 0;

    if (sKindKey < 0) {
        sKindKey = forth_actor_kind(f, "tty-key");
    }
    /* Leave kernel-buffered keys alone until the UI claims them. A cooked
     * read here deadlocks the first frame (spawned never runs, raw never set). */
    if (sOwner < 0) {
        return 0;
    }

    n = read(STDIN_FILENO, tmp, sizeof(tmp));
    if (n < 0) {
        return 0; /* EAGAIN / EWOULDBLOCK */
    }
    if (n > 0) {
        int i;
        any = 1;
        for (i = 0; i < (int)n; i++) {
            if (sRingLen < TTY_KEY_RING) {
                sRing[sRingLen++] = tmp[i];
            }
            if (sOwner >= 0 && sKindKey >= 0) {
                Cell args[1];
                args[0] = tmp[i];
                forth_actor_send(f, -1, sOwner, sKindKey, args, 1);
            }
        }
    }
    return any;
}

void omnicom_tty_shutdown(void) { restore_tty(); }

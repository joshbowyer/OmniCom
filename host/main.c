/* OmniCom host: ClankForth actors + serial/tty poll loop (not forth_tool_main).
 *
 *   omnicom              run UI loop (feed+tiles stub)
 *   omnicom --smoke      load scripts, a few frames, exit 0
 *   omnicom --version
 */
#include "actors.h"
#include "serial.h"
#include "tty.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>

FORTH_SANITIZER_DEFAULTS

#define DICTIONARY_MB_DEFAULT 16
#define FRAME_MS 16
#define SMOKE_FRAMES 8

static int sSmoke;
static int sExitStatus;
static char sRoot[1024]; /* OmniCom project root (fs/, data/) */

static long long now_ms(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (long long)ts.tv_sec * 1000 + ts.tv_nsec / 1000000;
}

static size_t dictionary_bytes(void) {
    const char *s = getenv("CLANKFORTH_DICTIONARY_MB");
    long mb = s != NULL ? strtol(s, NULL, 10) : 0;
    if (mb < 1 || mb > 4096) {
        mb = DICTIONARY_MB_DEFAULT;
    }
    return (size_t)mb << 20;
}

/* Resolve project root: OMNICom_ROOT, else dirname(argv0)/.. if running from build/, else cwd. */
static void resolve_root(const char *argv0) {
    const char *env = getenv("OMNICOM_ROOT");
    char cwd[1024];
    if (env != NULL && env[0]) {
        snprintf(sRoot, sizeof(sRoot), "%s", env);
        return;
    }
    if (getcwd(cwd, sizeof(cwd)) != NULL) {
        /* Prefer cwd if it has fs/omnicom */
        char probe[1100];
        snprintf(probe, sizeof(probe), "%s/fs/omnicom/omnicom.fs", cwd);
        if (access(probe, R_OK) == 0) {
            snprintf(sRoot, sizeof(sRoot), "%s", cwd);
            return;
        }
        snprintf(probe, sizeof(probe), "%s/../fs/omnicom/omnicom.fs", cwd);
        if (access(probe, R_OK) == 0) {
            /* running from build/ */
            snprintf(sRoot, sizeof(sRoot), "%s/..", cwd);
            /* normalize by getcwd after chdir? keep relative ok for add_root */
            char real[1024];
            if (realpath(sRoot, real) != NULL) {
                snprintf(sRoot, sizeof(sRoot), "%s", real);
            }
            return;
        }
    }
    (void)argv0;
    if (getcwd(sRoot, sizeof(sRoot)) == NULL) {
        snprintf(sRoot, sizeof(sRoot), ".");
    }
}

static void bind_host(Forth *f) {
    forth_actors(f, 0);
    forth_set_actors_max(f, FORTH_ACTOR_SLOTS_MAX);
    forth_system(f);
    forth_net(f);
    forth_set_slice(f, FORTH_SLICE_STEPS);
    omnicom_serial_bind(f);
    omnicom_tty_bind(f);
}

/* Public-API frame cadence mirroring serve/forth_loop_step without internal headers. */
static long host_loop_step(Forth *f, long long *next_frame) {
    long long t = now_ms();
    int runnable;

    if (*next_frame == 0 || t >= *next_frame) {
        forth_run_tasks(f);
        forth_actors_frame(f);
        *next_frame = now_ms() + FRAME_MS;
    } else {
        forth_actors_go_on(f);
    }
    runnable = forth_actors_runnable(f);
    if (runnable) {
        return 0; /* don't sleep while a sliced handler can continue */
    }
    t = now_ms();
    if (t >= *next_frame) {
        return 0;
    }
    return (long)(*next_frame - t);
}

static int load_scripts(Forth *f) {
    char fsroot[1100];
    char boot[1100];

    snprintf(fsroot, sizeof(fsroot), "%s/fs", sRoot);
    forth_add_root(f, fsroot);

    snprintf(boot, sizeof(boot), "%s/fs/boot.fs", sRoot);
    if (access(boot, R_OK) != 0) {
        fprintf(stderr, "omnicom: missing %s (OMNICOM_ROOT=%s)\n", boot, sRoot);
        return -1;
    }
    if (forth_include(f, boot) != 0) {
        fprintf(stderr, "omnicom: boot failed: %s\n", forth_last_error(f));
        return -1;
    }
    return 0;
}

static void run_loop(Forth *f) {
    long long next_frame = 0;
    int frames = 0;

    while (!forth_bye(f)) {
        int woke = 0;
        long wait_ms;

        /* Frame first so spawned can claim the tty before we read keys. */
        wait_ms = host_loop_step(f, &next_frame);
        woke |= omnicom_serial_poll(f);
        woke |= omnicom_tty_poll(f);
        /* Always give net a chance; 0 if we already have work or a frame is due. */
        if (woke || wait_ms <= 0) {
            forth_net_poll(f, 0);
        } else {
            forth_net_poll(f, wait_ms);
        }

        if (sSmoke) {
            frames++;
            if (frames >= SMOKE_FRAMES) {
                break;
            }
        }
    }
}

int main(int argc, char **argv) {
    Forth *f;
    int i;
    int script_args_at = -1;

    for (i = 1; i < argc; i++) {
        if (strcmp(argv[i], "--version") == 0) {
            printf("omnicom 0.0.1 (clankforth %s)\n", forth_version());
            return 0;
        }
        if (strcmp(argv[i], "--smoke") == 0) {
            sSmoke = 1;
        } else if (strcmp(argv[i], "--") == 0) {
            script_args_at = i + 1;
            break;
        }
    }

    resolve_root(argv[0]);

    f = forth_new(dictionary_bytes());
    bind_host(f);
    forth_set_node_setup(f, bind_host);
    forth_report_crashes(f);

    if (script_args_at >= 0) {
        forth_set_args(f, argc - script_args_at, argv + script_args_at);
    } else {
        forth_set_args(f, 0, NULL);
    }

    if (forth_prelude(f) != 0) {
        fprintf(stderr, "omnicom: prelude failed\n");
        forth_free(f);
        return 1;
    }

    if (load_scripts(f) != 0) {
        omnicom_serial_shutdown();
        omnicom_tty_shutdown();
        forth_free(f);
        return 1;
    }

    run_loop(f);

    omnicom_serial_shutdown();
    omnicom_tty_shutdown();
    {
        long errs = forth_errors(f);
        forth_free(f);
        if (sSmoke) {
            printf("omnicom: smoke ok (errors=%ld)\n", errs);
            return errs != 0 ? 1 : 0;
        }
        return sExitStatus != 0 ? sExitStatus : (errs != 0 ? 1 : 0);
    }
}

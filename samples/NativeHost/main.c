/* SPDX-License-Identifier: Apache-2.0 */
#include <arpa/inet.h>
#include <dlfcn.h>
#include <pthread.h>
#include <signal.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <time.h>
#include <unistd.h>

#include "../../src/Starling.Native/starling.h"

#define WIDTH 800
#define HEIGHT 600
#define CAPACITY ((size_t)WIDTH * HEIGHT * 4)

static struct {
    starling_session *(*create)(int32_t, int32_t);
    void (*destroy)(starling_session *);
    int32_t (*navigate)(starling_session *, const char *);
    int32_t (*click)(starling_session *, double, double);
    int32_t (*render)(starling_session *, uint8_t *, size_t, int32_t *, int32_t *);
    int32_t (*advance)(starling_session *);
    int32_t (*resize)(starling_session *, int32_t, int32_t);
    int32_t (*scroll)(starling_session *, double, double, double, double);
    int32_t (*pointer_move)(starling_session *, double, double);
    int32_t (*type_text)(starling_session *, const char *);
    int32_t (*press_key)(starling_session *, const char *);
    int32_t (*press_key_with_modifiers)(starling_session *, const char *, uint32_t);
    int32_t (*pointer_down)(starling_session *, double, double, int32_t, uint32_t);
    int32_t (*pointer_up)(starling_session *, double, double, int32_t, uint32_t);
    int32_t (*back)(starling_session *);
    int32_t (*forward)(starling_session *);
    int32_t (*reload)(starling_session *);
    void (*stop)(starling_session *);
    int32_t (*can_go_back)(starling_session *);
    int32_t (*can_go_forward)(starling_session *);
    int32_t (*url)(starling_session *, char *, size_t, size_t *);
    int32_t (*title)(starling_session *, char *, size_t, size_t *);
    const char *(*last_error)(void);
    int32_t (*set_device_scale)(starling_session *, double);
    int32_t (*frame_size)(starling_session *, int32_t *, int32_t *);
    int32_t (*needs_render)(starling_session *);
    int32_t (*session_error_code)(starling_session *);
    int32_t (*session_error)(starling_session *, char *, size_t, size_t *);
    int32_t (*cursor)(starling_session *, int32_t *);
} api;

static starling_session *s;
static uint8_t *first, *before, *after;
static int32_t w, h;
static const char *out_dir;
static int failures;

static double now_ms(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return ts.tv_sec * 1000.0 + ts.tv_nsec / 1e6;
}

static void check(int32_t status, const char *what) {
    if (status != 0) {
        fprintf(stderr, "%s: %s\n", what, api.last_error());
        exit(1);
    }
}

static void render_into(uint8_t *buffer) {
    check(api.render(s, buffer, CAPACITY, &w, &h), "render");
}

static int write_frame(const char *name, const uint8_t *rgba) {
    char path[512];
    snprintf(path, sizeof path, "%s/%s.rgba", out_dir, name);
    FILE *raw = fopen(path, "wb");
    if (!raw) { perror(path); return 1; }
    fwrite(rgba, 4, (size_t)w * h, raw);
    fclose(raw);

    snprintf(path, sizeof path, "%s/%s.ppm", out_dir, name);
    FILE *ppm = fopen(path, "wb");
    if (!ppm) { perror(path); return 1; }
    fprintf(ppm, "P6\n%d %d\n255\n", w, h);
    for (size_t i = 0; i < (size_t)w * h; i++) {
        fwrite(rgba + i * 4, 1, 3, ppm);
    }
    fclose(ppm);
    printf("wrote %s (%dx%d)\n", path, w, h);
    return 0;
}

/* Renders into `after`, reports the pixel at (x, y) against `before`, then keeps `after` as the new baseline. */
static void expect_pixel_change(const char *step, int x, int y) {
    render_into(after);
    size_t i = ((size_t)y * w + (size_t)x) * 4;
    int changed = memcmp(before + i, after + i, 3) != 0;
    printf("%-12s pixel (%d,%d): #%02x%02x%02x -> #%02x%02x%02x %s\n", step, x, y,
           before[i], before[i + 1], before[i + 2], after[i], after[i + 1], after[i + 2],
           changed ? "changed" : "UNCHANGED");
    failures += !changed;
    memcpy(before, after, CAPACITY);
}

/* Counts pixels that differ between `before` and a fresh render inside a rectangle. */
static void expect_region_change(const char *step, int x0, int y0, int x1, int y1) {
    render_into(after);
    int count = 0;
    for (int y = y0; y < y1; y++) {
        for (int x = x0; x < x1; x++) {
            size_t i = ((size_t)y * w + (size_t)x) * 4;
            count += memcmp(before + i, after + i, 3) != 0;
        }
    }
    printf("%-12s %d pixels changed in (%d,%d)-(%d,%d)%s\n", step, count, x0, y0, x1, y1,
           count ? "" : " UNCHANGED");
    failures += count == 0;
    memcpy(before, after, CAPACITY);
}

/* Sizes the buffer with a zero-capacity call, reads the text, and checks that it ends with `suffix`. */
static void expect_text(const char *step, int32_t (*read)(starling_session *, char *, size_t, size_t *),
                        const char *suffix) {
    size_t length = 0;
    if (read(s, NULL, 0, &length) != -1) {
        printf("%-12s zero-capacity call did not fail\n", step);
        failures++;
    }
    char *text = malloc(length + 1);
    check(read(s, text, length + 1, &length), step);
    size_t n = strlen(suffix);
    int ok = strlen(text) == length && length >= n && strcmp(text + length - n, suffix) == 0;
    printf("%-12s \"%s\"%s\n", step, text, ok ? "" : " WRONG");
    failures += !ok;
    free(text);
}

static void expect_flag(const char *step, int32_t value, int32_t expected) {
    printf("%-12s %d%s\n", step, value, value == expected ? "" : " WRONG");
    failures += value != expected;
}

static void expect_session_error(const char *step, int32_t status, int32_t code, const char *part);

/* Checks the dirty flag, device scale and frame size on the current page, which must be 640x480 and freshly rendered. */
static void expect_frame_pipeline(void) {
    expect_flag("needs_render", api.needs_render(s), 0);
    usleep(50 * 1000);
    check(api.advance(s), "advance");
    expect_flag("idle advance", api.needs_render(s), 0);
    check(api.scroll(s, 400, 300, 0, 50), "scroll");
    expect_flag("scrolled", api.needs_render(s), 1);
    int32_t short_w = 0, short_h = 0;
    int32_t status = api.render(s, after, 16, &short_w, &short_h);
    int ok = status == -1 && short_w == 640 && short_h == 480
             && api.session_error_code(s) == STARLING_ERROR_BUFFER_TOO_SMALL;
    printf("%-12s returned %d with %dx%d%s\n", "short render", status, short_w, short_h, ok ? "" : " WRONG");
    failures += !ok;
    expect_flag("still dirty", api.needs_render(s), 1);
    render_into(before);
    expect_flag("rendered", api.needs_render(s), 0);

    expect_session_error("scale 0", api.set_device_scale(s, 0), STARLING_ERROR_OTHER, "scale");
    check(api.set_device_scale(s, 2), "set_device_scale");
    expect_flag("scale dirty", api.needs_render(s), 1);
    int32_t fw = 0, fh = 0;
    check(api.frame_size(s, &fw, &fh), "frame_size");
    ok = fw == 1280 && fh == 960;
    printf("%-12s %dx%d%s\n", "frame_size", fw, fh, ok ? "" : " WRONG");
    failures += !ok;

    size_t capacity = (size_t)fw * fh * 4;
    uint8_t *scaled = malloc(capacity);
    int32_t sw = 0, sh = 0;
    check(api.render(s, scaled, capacity, &sw, &sh), "render at scale 2");
    /* Each 1x pixel at a cell centre should match the 2x pixel at twice its position, across the whole frame. */
    int matched = 0, sampled = 0;
    for (int y = 20; y < 480; y += 40) {
        for (int x = 20; x < 640; x += 40) {
            const uint8_t *a = before + ((size_t)y * 640 + x) * 4;
            const uint8_t *b = scaled + ((size_t)(2 * y) * sw + 2 * x) * 4;
            matched += abs(a[0] - b[0]) <= 8 && abs(a[1] - b[1]) <= 8 && abs(a[2] - b[2]) <= 8;
            sampled++;
        }
    }
    ok = sw == 1280 && sh == 960 && matched * 10 >= sampled * 9;
    printf("%-12s frame %dx%d, %d of %d samples match the 1x frame%s\n", "scale 2", sw, sh, matched, sampled,
           ok ? "" : " WRONG");
    failures += !ok;
    w = sw;
    h = sh;
    if (write_frame("native-scale2", scaled)) { exit(1); }
    free(scaled);

    check(api.set_device_scale(s, 1), "set_device_scale");
    check(api.frame_size(s, &fw, &fh), "frame_size");
    expect_flag("scale 1", fw == 640 && fh == 480, 1);
}

static void expect_code(const char *step, int32_t status, int32_t expected) {
    int32_t code = api.session_error_code(s);
    int ok = status == -1 && code == expected;
    printf("%-12s returned %d, code %d%s\n", step, status, code, ok ? "" : " WRONG");
    failures += !ok;
}

/* Reads the session's error text, sizing the buffer first, into a malloc'd string. */
static char *session_error_text(void) {
    size_t length = 0;
    api.session_error(s, NULL, 0, &length);
    char *text = malloc(length + 1);
    check(api.session_error(s, text, length + 1, &length), "session_error");
    return text;
}

/* A failed call must leave its own text on the session, not an earlier failure's. */
static void expect_session_error(const char *step, int32_t status, int32_t code, const char *part) {
    char *text = session_error_text();
    int ok = status == -1 && api.session_error_code(s) == code && strstr(text, part) != NULL;
    printf("%-12s returned %d, code %d, \"%s\"%s\n", step, status, api.session_error_code(s), text, ok ? "" : " WRONG");
    failures += !ok;
    free(text);
}

/* A navigation on a second thread and what it returned. */
struct load {
    starling_session *session;
    char url[64];
    int32_t status;
    char error[256];
    pthread_t thread;
};

static int listener;
static char local_url[64];

static void *run_load(void *arg) {
    struct load *load = arg;
    load->status = api.navigate(load->session, load->url);
    if (load->status != 0) {
        /* starling_last_error stays valid only until this thread's next failure. */
        snprintf(load->error, sizeof load->error, "%s", api.last_error());
    }
    return NULL;
}

/* Listens on a loopback socket that this thread answers by hand, and points local_url at it. */
static void listen_local(void) {
    listener = socket(AF_INET, SOCK_STREAM, 0);
    struct sockaddr_in addr = { .sin_family = AF_INET, .sin_addr.s_addr = htonl(INADDR_LOOPBACK) };
    socklen_t size = sizeof addr;
    if (listener < 0 || bind(listener, (struct sockaddr *)&addr, size) != 0 || listen(listener, 4) != 0
        || getsockname(listener, (struct sockaddr *)&addr, &size) != 0) {
        perror("listen");
        exit(1);
    }
    snprintf(local_url, sizeof local_url, "http://127.0.0.1:%d/", ntohs(addr.sin_port));
    signal(SIGPIPE, SIG_IGN);
}

/*
 * Starts a navigation of session to local_url on a second thread. Returns the connection once the whole request
 * has arrived. The engine registers a load for cancellation before it sends the request, so the load is then in
 * flight, and it stays in flight until the connection is answered or the load is cancelled.
 */
static int start_load(struct load *load, starling_session *session) {
    load->session = session;
    snprintf(load->url, sizeof load->url, "%s", local_url);
    load->status = 1;
    load->error[0] = 0;
    pthread_create(&load->thread, NULL, run_load, load);
    int conn = accept(listener, NULL, NULL);
    if (conn < 0) { perror("accept"); exit(1); }
    char request[8192];
    size_t used = 0;
    request[0] = 0;
    while (!strstr(request, "\r\n\r\n")) {
        ssize_t n = used + 1 < sizeof request ? read(conn, request + used, sizeof request - 1 - used) : -1;
        if (n <= 0) { fprintf(stderr, "read request: connection ended before the headers\n"); exit(1); }
        used += (size_t)n;
        request[used] = 0;
    }
    return conn;
}

/* Answers a request from start_load with a page titled "Served". */
static void respond(int conn) {
    static const char body[] = "<!doctype html><title>Served</title>";
    char response[256];
    int n = snprintf(response, sizeof response,
                     "HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: %zu\r\nConnection: close\r\n\r\n%s",
                     sizeof body - 1, body);
    for (int sent = 0; sent < n;) {
        ssize_t m = write(conn, response + sent, (size_t)(n - sent));
        if (m <= 0) { perror("write response"); exit(1); }
        sent += (int)m;
    }
    close(conn);
}

static int title_is(starling_session *session, const char *expected) {
    char text[64];
    size_t length = 0;
    return api.title(session, text, sizeof text, &length) == 0 && strcmp(text, expected) == 0;
}

/* Stop alone: a second thread blocks in a load of s that is never answered, and one stop from this thread ends it. */
static void expect_stop(void) {
    struct load load;
    alarm(60);
    int conn = start_load(&load, s);
    api.stop(s);
    pthread_join(load.thread, NULL);
    alarm(0);
    close(conn);
    printf("%-12s returned %d (%s)%s\n", "stop", load.status, load.error, load.status == -1 ? "" : " WRONG");
    failures += load.status != -1;
    expect_code("stop code", load.status, STARLING_ERROR_STOPPED);

    /* The worker thread read starling_last_error; this thread reads the session's copy of the same failure. */
    char *text = session_error_text();
    int same = strcmp(text, load.error) == 0;
    printf("%-12s \"%s\" %s the worker's error\n", "stop text", text, same ? "matches" : "DIFFERS FROM");
    failures += !same;
    free(text);
}

/*
 * No stop caller can release this load. The per-request watchdog expires before the HTTP client's request timeout,
 * so a timeout cannot pass as cancellation. Every other session has a committed page to free.
 */
static void expect_destroy_cancels(const char *url) {
    enum { ITERATIONS = 10 };
    int ended = 0, forgotten = 0;
    alarm(60);
    for (int i = 0; i < ITERATIONS; i++) {
        starling_session *session = api.create(320, 240);
        if (!session) { fprintf(stderr, "create: %s\n", api.last_error()); exit(1); }
        if (i % 2 == 0) {
            check(api.navigate(session, url), "navigate before destroy");
        }
        struct load load;
        alarm(10);
        int conn = start_load(&load, session);
        api.destroy(session);
        pthread_join(load.thread, NULL);
        alarm(60);
        close(conn);
        ended += load.status == -1;
        forgotten += api.session_error_code(session) == -1;
    }
    alarm(0);
    int ok = ended == ITERATIONS && forgotten == ITERATIONS;
    printf("%-12s %d of %d blocked loads ended, %d of %d handles report destroyed%s\n", "destroy", ended,
           ITERATIONS, forgotten, ITERATIONS, ok ? "" : " WRONG");
    failures += !ok;
}

static atomic_int stopping;
static atomic_long stops;

static void *stop_loop(void *session) {
    while (atomic_load(&stopping)) {
        api.stop(session);
        atomic_fetch_add(&stops, 1);
    }
    return NULL;
}

/* Waits until the stop loop has made `count` more calls. */
static void await_stops(long count) {
    long target = atomic_load(&stops) + count;
    while (atomic_load(&stops) < target) {}
}

/*
 * Late stop: stops that find no load of their session in flight must change nothing. A stop on an idle session must
 * not cancel its next load. Stops before, during and after destroy must not reach the session created next, whose
 * load is in flight while they run. Every load here is answered, so it returns 0 only if no stop cancelled it.
 */
static void expect_late_stop(void) {
    enum { ITERATIONS = 50 };
    alarm(120);
    struct load load;
    starling_session *old = api.create(320, 240);
    if (!old) { fprintf(stderr, "create: %s\n", api.last_error()); exit(1); }
    respond(start_load(&load, old));
    pthread_join(load.thread, NULL);
    check(load.status, "first served load");
    api.stop(old);
    respond(start_load(&load, old));
    pthread_join(load.thread, NULL);
    int ok = load.status == 0 && title_is(old, "Served");
    printf("%-12s next load returned %d (%s)%s\n", "idle stop", load.status, load.error, ok ? "" : " WRONG");
    failures += !ok;

    int served = 0, reused = 0;
    for (int i = 0; i < ITERATIONS; i++) {
        atomic_store(&stopping, 1);
        pthread_t thread;
        pthread_create(&thread, NULL, stop_loop, old);
        await_stops(10);
        api.destroy(old);
        starling_session *fresh = api.create(320, 240);
        if (!fresh) { fprintf(stderr, "create: %s\n", api.last_error()); exit(1); }
        reused += fresh == old;
        int conn = start_load(&load, fresh);
        await_stops(10);
        respond(conn);
        pthread_join(load.thread, NULL);
        atomic_store(&stopping, 0);
        pthread_join(thread, NULL);
        served += load.status == 0 && title_is(fresh, "Served");
        old = fresh;
    }
    api.destroy(old);
    alarm(0);
    ok = !reused && served == ITERATIONS;
    printf("%-12s %d sessions, %ld stops, %d reused handles, %d of %d next loads served%s\n", "late stop",
           ITERATIONS, atomic_load(&stops), reused, served, ITERATIONS, ok ? "" : " WRONG");
    failures += !ok;
}

/* Sizes a session before its first load, then checks that the first frame has that size. */
static void expect_resize_before_load(const char *url) {
    starling_session *session = api.create(WIDTH, HEIGHT);
    if (!session) { fprintf(stderr, "create: %s\n", api.last_error()); exit(1); }
    int32_t status = api.resize(session, 500, 300);
    int32_t fw = 0, fh = 0, rw = 0, rh = 0;
    check(api.frame_size(session, &fw, &fh), "frame_size before load");
    check(api.navigate(session, url), "navigate after resize");
    check(api.render(session, after, CAPACITY, &rw, &rh), "render after resize");
    int ok = status == 0 && fw == 500 && fh == 300 && rw == 500 && rh == 300;
    printf("%-12s returned %d, frame_size %dx%d, first frame %dx%d%s\n", "early resize", status, fw, fh, rw, rh,
           ok ? "" : " WRONG");
    failures += !ok;
    api.destroy(session);
}

#define LOAD(name) \
    if (!(*(void **)&api.name = dlsym(lib, "starling_" #name))) { \
        fprintf(stderr, "missing export starling_%s\n", #name); return 1; }

int main(int argc, char **argv) {
    if (argc != 4) {
        fprintf(stderr, "usage: %s <libStarling.Native.dylib> <url> <out-dir>\n", argv[0]);
        return 2;
    }
    out_dir = argv[3];
    double start = now_ms();

    void *lib = dlopen(argv[1], RTLD_NOW);
    if (!lib) { fprintf(stderr, "dlopen: %s\n", dlerror()); return 1; }
    if (!(*(void **)&api.create = dlsym(lib, "starling_session_create"))) { return 1; }
    if (!(*(void **)&api.destroy = dlsym(lib, "starling_session_destroy"))) { return 1; }
    LOAD(navigate) LOAD(click) LOAD(render) LOAD(advance) LOAD(resize)
    LOAD(scroll) LOAD(pointer_move) LOAD(type_text) LOAD(press_key) LOAD(last_error)
    LOAD(back) LOAD(forward) LOAD(reload) LOAD(stop) LOAD(can_go_back) LOAD(can_go_forward) LOAD(url) LOAD(title)
    LOAD(set_device_scale) LOAD(frame_size) LOAD(needs_render)
    LOAD(press_key_with_modifiers) LOAD(pointer_down) LOAD(pointer_up)
    LOAD(session_error_code) LOAD(session_error) LOAD(cursor)

    s = api.create(WIDTH, HEIGHT);
    if (!s) { fprintf(stderr, "create: %s\n", api.last_error()); return 1; }
    first = malloc(CAPACITY);
    before = malloc(CAPACITY);
    after = malloc(CAPACITY);

    char empty[1];
    size_t length = 1;
    int ok = api.url(s, empty, 1, &length) == 0 && length == 0 && empty[0] == 0
             && api.title(s, empty, 1, &length) == 0 && length == 0;
    printf("%-12s url and title empty before load%s\n", "no page", ok ? "" : " WRONG");
    failures += !ok;
    expect_flag("no error", api.session_error_code(s), STARLING_ERROR_NONE);
    expect_code("no page", api.type_text(s, "x"), STARLING_ERROR_NO_PAGE);
    int32_t cursor = -1;
    check(api.cursor(s, &cursor), "cursor before load");
    expect_flag("no cursor", cursor, STARLING_CURSOR_DEFAULT);

    check(api.navigate(s, argv[2]), "navigate");
    expect_code("no focus", api.type_text(s, "x"), STARLING_ERROR_NO_TEXT_FOCUS);
    expect_code("missing", api.navigate(s, "file:///nonexistent/starling-missing.html"), STARLING_ERROR_OTHER);
    render_into(before);
    printf("first frame after %.1f ms\n", now_ms() - start);
    if (write_frame("native", before)) { return 1; }
    memcpy(first, before, CAPACITY);

    expect_text("url", api.url, "/page.html");
    expect_flag("small buf", api.session_error_code(s), STARLING_ERROR_BUFFER_TOO_SMALL);
    expect_text("title", api.title, "Native host test");
    expect_flag("can_go_back", api.can_go_back(s), 0);
    check(api.pointer_move(s, 505, 386), "pointer_move link");
    check(api.cursor(s, &cursor), "cursor");
    expect_flag("link cursor", cursor, STARLING_CURSOR_POINTER);
    check(api.click(s, 505, 386), "click link");
    expect_text("url", api.url, "/page2.html");
    expect_text("title", api.title, "Second page");
    expect_flag("can_go_back", api.can_go_back(s), 1);

    check(api.back(s), "back");
    render_into(after);
    int same = memcmp(first, after, CAPACITY) == 0;
    printf("%-12s frame %s the first frame\n", "back", same ? "matches" : "DIFFERS FROM");
    failures += !same;
    expect_flag("can_go_fwd", api.can_go_forward(s), 1);
    check(api.forward(s), "forward");
    expect_text("forward", api.url, "/page2.html");
    check(api.reload(s), "reload");
    expect_text("reload", api.url, "/page2.html");
    check(api.back(s), "back");

    listen_local();
    expect_stop();
    expect_text("after stop", api.url, "/page.html");
    render_into(before);

    /* Each step below triggers one page handler or engine behaviour, then checks the frame. */
    check(api.click(s, 40, 290), "click");
    expect_pixel_change("click", 40, 290);

    check(api.pointer_move(s, 54, 408), "pointer_move");
    expect_pixel_change("pointer_move", 54, 408);

    check(api.press_key(s, "Enter"), "press_key");
    expect_pixel_change("press_key", 134, 408);

    check(api.click(s, 364, 399), "click input");
    render_into(before);
    check(api.type_text(s, "Hello"), "type_text");
    expect_region_change("type_text", 264, 378, 470, 420);

    /* The page writes the key of a keydown on #field into the title. */
    check(api.type_text(s, "\xc3\xa5"), "type_text composed");
    expect_text("typed key", api.title, "Typed key \xc3\xa5");

    usleep(300 * 1000);
    check(api.advance(s), "advance");
    expect_pixel_change("advance", 214, 408);
    if (write_frame("native-input", before)) { return 1; }

    /* The page writes what it saw into the title. Focus is in #field, which follows #toggle in tab order. */
    check(api.press_key_with_modifiers(s, "Tab", STARLING_MODIFIER_SHIFT), "press_key_with_modifiers");
    expect_text("shift+tab", api.title, "Tab shift to toggle");
    expect_session_error("bad modifier", api.press_key_with_modifiers(s, "Tab", 16), STARLING_ERROR_OTHER, "modifiers");

    check(api.pointer_down(s, 40, 400, STARLING_BUTTON_PRIMARY, 0), "pointer_down");
    check(api.pointer_move(s, 60, 420), "pointer_move held");
    check(api.pointer_up(s, 70, 425, STARLING_BUTTON_PRIMARY, STARLING_MODIFIER_SHIFT), "pointer_up");
    expect_text("drag", api.title, "Drag held 1, clicks 1, shift");
    expect_session_error("bad button", api.pointer_down(s, 40, 400, 3, 0), STARLING_ERROR_OTHER, "button");
    render_into(before);

    check(api.scroll(s, 400, 300, 0, 100), "scroll");
    expect_pixel_change("scroll", 54, 480);

    check(api.resize(s, 640, 480), "resize");
    render_into(after);
    printf("%-12s frame %dx%d %s\n", "resize", w, h, w == 640 && h == 480 ? "" : "WRONG SIZE");
    failures += !(w == 640 && h == 480);
    expect_frame_pipeline();

    api.destroy(s);
    expect_resize_before_load(argv[2]);
    expect_destroy_cancels(argv[2]);
    expect_late_stop();
    close(listener);
    free(first);
    free(before);
    free(after);
    if (failures) {
        fprintf(stderr, "%d check(s) failed\n", failures);
        return 1;
    }
    return 0;
}

/* SPDX-License-Identifier: Apache-2.0 */
#ifndef STARLING_H
#define STARLING_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/*
 * One live page. Calls block until the engine finishes. Use a session from one thread at a time,
 * except starling_stop, starling_session_error_code, starling_session_error, starling_mcp_set_token,
 * starling_mcp_set_anonymous and starling_mcp_status. Every int32_t call
 * returns 0, or -1 on failure with starling_last_error set, unless its comment says otherwise.
 */
typedef struct starling_session starling_session;

/* Viewport in CSS pixels. Returns NULL on failure. */
starling_session *starling_session_create(int32_t width, int32_t height);

/*
 * Cancels a navigate, back, forward or reload in flight, which then returns -1 with STARLING_ERROR_STOPPED,
 * waits for any active call, then frees the session. NULL and a destroyed session are ignored.
 */
void starling_session_destroy(starling_session *session);

/*
 * Loads an http, https or file URL (UTF-8). A page with scripts returns at its first frame; each starling_advance
 * and starling_run_tasks then runs up to 8 ms of the rest of its load: deferred and async scripts,
 * DOMContentLoaded, images, frames and the load event. A new load stops the rest of the current page's load.
 */
int32_t starling_navigate(starling_session *session, const char *url);

/* Loads the previous or next history entry, or reloads the current one. */
int32_t starling_back(starling_session *session);
int32_t starling_forward(starling_session *session);
int32_t starling_reload(starling_session *session);

/*
 * Stops the navigate, back, forward or reload in flight, as HTML "stop loading a navigable" does. Before the
 * load's first frame (starling_set_load_frame_callback), the load returns -1 with STARLING_ERROR_STOPPED and
 * the previous page stays loaded. After it, the shown page's load stops at its next step: its fetches are
 * cancelled, and it fires no DOMContentLoaded that had not fired, no load and no pageshow.
 * A stop after the first frame does not end a script that is running; starling_session_destroy does.
 * Does nothing when no load is in progress. Safe from any thread at any time, including during and after starling_session_destroy: a stop on a
 * session being destroyed or already destroyed does nothing. Session handles are never reused, so a late
 * stop cannot reach another session.
 */
void starling_stop(starling_session *session);

/* Returns 1 or 0, or -1 on failure. */
int32_t starling_can_go_back(starling_session *session);
int32_t starling_can_go_forward(starling_session *session);

/*
 * Returns 1 while the shown page has not fired load and its load has not stopped, else 0, or -1 on failure.
 * Each starling_advance and starling_run_tasks runs part of that load.
 */
int32_t starling_loading(starling_session *session);

/*
 * Write the current URL or document title as UTF-8 with a terminating NUL. Always write the byte count
 * without the NUL to length, so a call with capacity 0 sizes the buffer. Return -1 when capacity is too
 * small. Before the first load, both are the empty string.
 */
int32_t starling_url(starling_session *session, char *buffer, size_t capacity, size_t *length);
int32_t starling_title(starling_session *session, char *buffer, size_t capacity, size_t *length);

/* Clicks at viewport CSS pixel (x, y). */
int32_t starling_click(starling_session *session, double x, double y);

/*
 * One frame: runs the queued work that starling_run_tasks runs, then due timers, scroll events, one round of
 * animation frame callbacks and layout. Call it once per host frame, then starling_render if starling_needs_render
 * returns 1. Page time is wall-clock time since the last navigation.
 */
int32_t starling_advance(starling_session *session);

/*
 * Runs the work queued for the page now, without a frame: fetch, message, worker and image completions, the
 * promise jobs they start, inserted scripts that arrived, and up to 8 ms of the shown page's load. Runs no timers
 * or animation frame callbacks and does not lay the page out; render only after starling_advance. Call it when
 * the starling_set_work_queued_callback callback fired and the next frame is not yet due. Fails before the first
 * load.
 */
int32_t starling_run_tasks(starling_session *session);

/* Called when work is queued for the page. context is the value passed with the callback. */
typedef void (*starling_work_queued_callback)(void *context);

/*
 * Sets the callback that tells a host sleeping between frames that the page has work to run, or clears it when
 * callback is NULL. Another thread queued it, a call left it over, or the page's load can take its next step. It
 * runs on any engine thread, possibly while the engine holds a lock, and at most once between two session calls
 * that run page script. It must not call the session or block: set a flag and wake the host loop. Timers that come
 * due later do not call it; the host's frames run them. Once a call that clears or replaces the callback returns,
 * and once starling_session_destroy returns, the old callback does not run. Same thread rule as other calls.
 *
 * The host loop, with frame_interval the host's frame period:
 *
 *     deadline = now();
 *     for (;;) {
 *         wait until deadline, or until the callback set wake_flag;
 *         if (now() >= deadline) {
 *             deadline = now() + frame_interval;
 *             wake_flag = 0;
 *             apply input; starling_advance(session);
 *             if (starling_needs_render(session) == 1) starling_render(session, ...);
 *         } else {
 *             wake_flag = 0;
 *             starling_run_tasks(session);
 *         }
 *     }
 *
 * Clear the flag before the call, so work queued during the call wakes the loop again.
 */
int32_t starling_set_work_queued_callback(starling_session *session, starling_work_queued_callback callback,
                                          void *context);

/*
 * Changes the viewport to width x height CSS pixels. Before the first load it sets the viewport the first
 * page loads with. Fails when a side is not positive, or when the frame would exceed 2 GiB.
 */
int32_t starling_resize(starling_session *session, int32_t width, int32_t height);

/* Scrolls the scroll container under viewport point (x, y), or the page when none can scroll, by a CSS-pixel delta. */
int32_t starling_scroll(starling_session *session, double x, double y, double delta_x, double delta_y);

/* Moves the pointer to viewport point (x, y), dispatching mouseover, mouseout and mousemove. */
int32_t starling_pointer_move(starling_session *session, double x, double y);

/*
 * Types UTF-8 text one character (Unicode code point) at a time. Each character fires keydown with key set to
 * that character and no modifiers, on the focused element, or the body when none has focus. Unless keydown is
 * cancelled, it then inserts into a focused text control, which fires beforeinput and input. Then it fires keyup.
 * A character goes to the element focused before its keydown, even when a handler moves focus.
 * Fails with STARLING_ERROR_NO_TEXT_FOCUS when a character found no focused text control, after the key events
 * of every character have fired. A focused text control that cancels keydown or is read-only is not a failure.
 */
int32_t starling_type_text(starling_session *session, const char *text);

/* Presses a DOM key name such as "Enter" or "Backspace" (UTF-8) on the focused element, or the body. No modifiers. */
int32_t starling_press_key(starling_session *session, const char *key);

/* Modifier keys held during a key press or pointer button call. Combine them with |. */
#define STARLING_MODIFIER_SHIFT   UINT32_C(1)
#define STARLING_MODIFIER_CONTROL UINT32_C(2)
#define STARLING_MODIFIER_ALT     UINT32_C(4)
#define STARLING_MODIFIER_META    UINT32_C(8)

/* Pointer buttons, numbered as the DOM MouseEvent.button value. */
#define STARLING_BUTTON_PRIMARY   0
#define STARLING_BUTTON_MIDDLE    1
#define STARLING_BUTTON_SECONDARY 2

/*
 * Presses a DOM key name (UTF-8) on the focused element, or the body, with the modifiers held. keydown and
 * keyup carry shiftKey, ctrlKey, altKey and metaKey. Unless keydown is cancelled: Tab moves focus forward and
 * Shift+Tab backward, without Control, Alt or Meta; a one-character key inserts into a focused text control,
 * without Control, Alt or Meta. Fails on a NULL key or a modifier bit outside STARLING_MODIFIER_*. Same thread rule as every session call.
 */
int32_t starling_press_key_with_modifiers(starling_session *session, const char *key, uint32_t modifiers);

/*
 * The session clipboard, which Control or Meta with C, X or V and navigator.clipboard use. It lives in memory and
 * is never the operating system clipboard. To copy or cut, read the change count, press the key, and read the
 * text when the count changed. To paste, set the text from the system clipboard, then press the key.
 */

/* Writes a count that changes on every write to the session clipboard. */
int32_t starling_clipboard_change_count(starling_session *session, int64_t *count);

/*
 * Writes the clipboard's first text/plain item as starling_url writes the URL. Returns 1 when it wrote text, 0 with
 * length 0 when the clipboard holds no text/plain, and -1 on failure.
 */
int32_t starling_clipboard_text(starling_session *session, char *buffer, size_t capacity, size_t *length);

/* Replaces the clipboard with one UTF-8 text/plain item. NULL text empties the clipboard. */
int32_t starling_set_clipboard_text(starling_session *session, const char *text);

/*
 * Press and release a STARLING_BUTTON_* at viewport CSS pixel (x, y), with the modifiers held. Down dispatches
 * mousedown; a primary down also focuses a form control or tabindex element under the point. The button stays
 * held, and starling_pointer_move reports it in buttons, until up for the same button. Up dispatches mouseup,
 * then click when the button is primary and up lands on the element that received the primary down. A click
 * can follow a link, which loads before up returns; starling_stop does not cancel that load. Fail on an unknown
 * button or a modifier bit outside STARLING_MODIFIER_*. Same thread rule as every session call.
 * A primary press can start a text selection. Moving the pointer while the button is held extends it.
 */
int32_t starling_pointer_down(starling_session *session, double x, double y, int32_t button, uint32_t modifiers);
int32_t starling_pointer_up(starling_session *session, double x, double y, int32_t button, uint32_t modifiers);

/* Mouse cursors, one per CSS cursor keyword. An image cursor reports the keyword that ends its list. */
#define STARLING_CURSOR_DEFAULT       0
#define STARLING_CURSOR_NONE          1
#define STARLING_CURSOR_CONTEXT_MENU  2
#define STARLING_CURSOR_HELP          3
#define STARLING_CURSOR_POINTER       4
#define STARLING_CURSOR_PROGRESS      5
#define STARLING_CURSOR_WAIT          6
#define STARLING_CURSOR_CELL          7
#define STARLING_CURSOR_CROSSHAIR     8
#define STARLING_CURSOR_TEXT          9
#define STARLING_CURSOR_VERTICAL_TEXT 10
#define STARLING_CURSOR_ALIAS         11
#define STARLING_CURSOR_COPY          12
#define STARLING_CURSOR_MOVE          13
#define STARLING_CURSOR_NO_DROP       14
#define STARLING_CURSOR_NOT_ALLOWED   15
#define STARLING_CURSOR_GRAB          16
#define STARLING_CURSOR_GRABBING      17
#define STARLING_CURSOR_ALL_SCROLL    18
#define STARLING_CURSOR_COL_RESIZE    19
#define STARLING_CURSOR_ROW_RESIZE    20
#define STARLING_CURSOR_N_RESIZE      21
#define STARLING_CURSOR_E_RESIZE      22
#define STARLING_CURSOR_S_RESIZE      23
#define STARLING_CURSOR_W_RESIZE      24
#define STARLING_CURSOR_NE_RESIZE     25
#define STARLING_CURSOR_NW_RESIZE     26
#define STARLING_CURSOR_SE_RESIZE     27
#define STARLING_CURSOR_SW_RESIZE     28
#define STARLING_CURSOR_EW_RESIZE     29
#define STARLING_CURSOR_NS_RESIZE     30
#define STARLING_CURSOR_NESW_RESIZE   31
#define STARLING_CURSOR_NWSE_RESIZE   32
#define STARLING_CURSOR_ZOOM_IN       33
#define STARLING_CURSOR_ZOOM_OUT      34

/*
 * Writes the STARLING_CURSOR_* the page asks for at the last pointer position. A restyle under a still pointer
 * shows after starling_advance. It is STARLING_CURSOR_DEFAULT before the first load and after a load until the
 * next pointer call. Fails when cursor is NULL.
 */
int32_t starling_cursor(starling_session *session, int32_t *cursor);

/*
 * Paints the viewport into buffer as top-down, straight-alpha RGBA, width * 4 bytes per row.
 * Always writes width and height. Returns 0, or -1 when capacity is too small or paint fails.
 */
int32_t starling_render(starling_session *session, uint8_t *buffer, size_t capacity,
                        int32_t *width, int32_t *height);

/*
 * Frame pipeline. starling_render returns device pixels: the viewport's CSS size times the device scale,
 * each rounded up. Coordinates passed to input and resize calls stay in CSS pixels.
 */

/*
 * Sets device pixels per CSS pixel, for example 2.0 on a Retina display. Scripts read it as
 * window.devicePixelRatio. Works before the first load. Fails when scale is not finite and positive, or
 * when the frame would exceed 2 GiB, and then keeps the previous scale. Same thread rule as other calls.
 */
int32_t starling_set_device_scale(starling_session *session, double scale);

/*
 * Writes the width and height in device pixels that the next starling_render will produce, without laying
 * out or painting. Works before the first load. Returns 0, or -1 on failure with width and height unwritten.
 * Same thread rule as other calls.
 */
int32_t starling_frame_size(starling_session *session, int32_t *width, int32_t *height);

/*
 * Returns 1 when the next starling_render may differ from the last frame it returned, 0 when it would
 * return the same pixels, or -1 on failure. Navigation, resize, device scale, scroll, focus and hover
 * changes, DOM changes and running animations set it; a successful starling_render clears it.
 * Returns 0 before the first load. Cheaper than starling_render: it neither lays out nor paints.
 * Same thread rule as other calls.
 */
int32_t starling_needs_render(starling_session *session);

/*
 * Receives a frame of a load in flight: rgba holds height rows of width * 4 bytes, top-down, straight-alpha,
 * in device pixels, and is valid only during the call. context is the value passed with the callback.
 */
typedef void (*starling_load_frame_callback)(void *context, const uint8_t *rgba, int32_t width, int32_t height);

/*
 * Sets the callback that receives the first frame of each load that brings in a document with scripts, or
 * clears it when callback is NULL. A load started by navigate, back, forward, reload or the page, such as a
 * link click, calls it once render-blocking styles, fonts and parser-blocking scripts are done, before
 * deferred and async scripts, images and the load event. It runs on an engine thread while the call that
 * started the load still blocks, so it must not call the session except starling_stop. When the load then
 * fails, starling_needs_render returns 1 if a page stayed loaded. Same thread rule as other calls.
 */
int32_t starling_set_load_frame_callback(starling_session *session, starling_load_frame_callback callback,
                                         void *context);

/* UTF-8 text of this thread's last failure, or NULL. Valid until the next failure on this thread. */
const char *starling_last_error(void);

/* Why a session call failed, from starling_session_error_code. */
#define STARLING_ERROR_NONE 0             /* No call on this session has failed. */
#define STARLING_ERROR_OTHER 1            /* Any failure not listed below. */
#define STARLING_ERROR_STOPPED 2          /* starling_stop cancelled the load before its first frame. */
#define STARLING_ERROR_NO_PAGE 3          /* The call needs a page and none has loaded. */
#define STARLING_ERROR_NO_TEXT_FOCUS 4    /* starling_type_text sent its key events but found no focused text control. */
#define STARLING_ERROR_BUFFER_TOO_SMALL 5 /* The buffer passed to starling_url, starling_title, starling_clipboard_text or starling_render was too small. */

/*
 * Code of the last call on this session that returned -1. A later success does not clear it. Any later
 * failure replaces it, including a starling_url or starling_title call with capacity 0 that sizes a buffer.
 * Returns -1 when session is NULL or destroyed. Safe from any thread, even while another call on the
 * session blocks.
 */
int32_t starling_session_error_code(starling_session *session);

/*
 * Writes the UTF-8 text of the same failure as starling_url writes the URL. Before any failure it is the
 * empty string. Returns -1 when capacity is too small, or when session is NULL or destroyed. Safe from any
 * thread, even while another call on the session blocks. Its own failures set only starling_last_error, so
 * sizing the buffer with capacity 0 keeps the session's code and text.
 */
int32_t starling_session_error(starling_session *session, char *buffer, size_t capacity, size_t *length);

/*
 * Starts a Model Context Protocol (MCP) server that lets an agent drive this session's page: load http,
 * https and data URLs and about:blank, click, type, scroll, query and take screenshots. A client that drives
 * the page reads what it shows, including form values, and acts as the user on the sites the page is signed
 * in to. url (UTF-8) is an http URL on a loopback host with a path, such as http://127.0.0.1:3078/mcp. The
 * server speaks the Streamable HTTP transport without session state: the MCP-Session-Id it gives a client
 * only names that client in starling_mcp_status. It runs on the library's own threads, and
 * its calls take turns with the host's calls on the session, so keep calling starling_advance and
 * starling_render as before. A request is refused unless its Host header names the url's host and its Origin
 * header, when present, is a loopback origin. It is also refused with 401 unless it carries "Authorization:
 * Bearer <token>" (RFC 6750). token (UTF-8) is an RFC 6750 b64token: letters, digits, '-', '.', '_', '~',
 * '+' and '/', then any '='. Make it long and random, and give it to the agent. starling_stop also stops a
 * load that an agent started, and the agent's call then fails. Fails when the server is already running, the
 * url or the token is not as above, or the port is in use.
 */
int32_t starling_mcp_start(starling_session *session, const char *url, const char *token);

/*
 * Starts the server as starling_mcp_start does, but without a token: any process on the machine that can
 * reach the url can drive the page.
 */
int32_t starling_mcp_start_anonymous(starling_session *session, const char *url);

/*
 * Stops the MCP server and cancels its tool calls in flight. Does nothing when it is not running.
 * starling_session_destroy stops it too.
 */
int32_t starling_mcp_stop(starling_session *session);

/*
 * Change the clients the running server serves, from its next request on: those that send token, as
 * starling_mcp_start takes it, or any process, as starling_mcp_start_anonymous serves. A request in flight
 * keeps the access it passed. The clients, calls and refusals in starling_mcp_status stay. Fails when the
 * server is not running or the token is not a b64token. Safe from any thread, even while another call on
 * the session blocks. Failures set only starling_last_error.
 */
int32_t starling_mcp_set_token(starling_session *session, const char *token);
int32_t starling_mcp_set_anonymous(starling_session *session);

/*
 * Write the running server's status as UTF-8 JSON with a terminating NUL. Always write the byte count without
 * the NUL to length, so a call with capacity 0 sizes the buffer; the status can grow between two calls, so
 * size again after -1. It never holds the token. Times are Unix milliseconds, lists are newest first, and
 * each list has a fixed limit. Names and versions are what each client reported about itself:
 *   {"protocolVersion": "2025-11-25", "refused": 3,
 *    "clients": [{"name": "Claude Code", "version": "2.1.40", "calls": 38, "lastSeen": 1796793085123}],
 *    "activity": [{"time": 1796793085123, "kind": "call", "client": "Claude Code",
 *                  "tool": "browser_navigate", "summary": "https://example.com/", "failed": false, "ms": 312},
 *                 {"time": 1796793081000, "kind": "refusal", "userAgent": "curl/8.7.1", "reason": "noToken",
 *                  "count": 2}]}
 * name, version, client, summary and userAgent can be null. reason is "noToken" or "wrongToken". A summary
 * never holds typed text, keys or clipboard text. Fails when the server is not running. Safe from any thread, even while another call on the
 * session blocks. Failures set only starling_last_error.
 */
int32_t starling_mcp_status(starling_session *session, char *buffer, size_t capacity, size_t *length);

/*
 * Write the tools the MCP server serves, grouped by what they do, as UTF-8 JSON with a terminating NUL, sized
 * like starling_url: [{"group": "Navigate", "names": ["browser_navigate", "browser_back"]}, ...]. Every tool
 * is in one group. Needs no session or running server. Safe from any thread.
 */
int32_t starling_mcp_tools(char *buffer, size_t capacity, size_t *length);

/*
 * One instance of a core WebAssembly module that implements one world of starling:plugin@0.1.0. A module
 * of the ui world returns draw operations and Starling paints them. A module of the widgets world returns
 * widgets; Starling lays them out, paints them in its own look and tells the module which action a press
 * chose. Neither runs HTML, CSS or JavaScript. Use a plugin from one thread at a time. Failures set
 * starling_last_error only. After the module traps or returns data outside its contract, every call that
 * enters it fails; destroy the plugin and create a new one.
 */
typedef struct starling_plugin starling_plugin;

/*
 * Loads the module at wasm_path (UTF-8). Its exports name its world; a module that exports both worlds or
 * neither fails. Size in CSS pixels. Returns NULL on failure.
 */
starling_plugin *starling_plugin_create(const char *wasm_path, int32_t width, int32_t height);

/* NULL and a destroyed plugin are ignored. */
void starling_plugin_destroy(starling_plugin *plugin);

/* Size in CSS pixels. */
int32_t starling_plugin_resize(starling_plugin *plugin, int32_t width, int32_t height);

/* Device pixels per CSS pixel, as starling_set_device_scale. Starts at 1. */
int32_t starling_plugin_set_device_scale(starling_plugin *plugin, double scale);

/* Sends a pointer press at CSS pixel (x, y). */
int32_t starling_plugin_pointer_down(starling_plugin *plugin, double x, double y);

/*
 * Writes the address the module last asked the host to open, as starling_url writes the URL, then forgets
 * it. Writes the empty string when the module has asked for none since the last successful call. A call
 * that returns -1, including one with capacity 0 that sizes the buffer, keeps the request. The module
 * chooses the text: check it before opening it.
 */
int32_t starling_plugin_take_open_request(starling_plugin *plugin, char *buffer, size_t capacity, size_t *length);

/* Returns 1 when a render would differ from the last one, 0 when not, or -1 on failure. */
int32_t starling_plugin_needs_render(starling_plugin *plugin);

/* Writes the size starling_plugin_render will produce, in device pixels. */
int32_t starling_plugin_frame_size(starling_plugin *plugin, int32_t *width, int32_t *height);

/* Paints the module's draw operations or widgets, in the format of starling_render. */
int32_t starling_plugin_render(starling_plugin *plugin, uint8_t *buffer, size_t capacity, int32_t *width, int32_t *height);

#ifdef __cplusplus
}
#endif

#endif

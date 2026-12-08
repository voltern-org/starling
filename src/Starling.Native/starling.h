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
 * except starling_stop, starling_session_error_code and starling_session_error. Every int32_t call
 * returns 0, or -1 on failure with starling_last_error set, unless its comment says otherwise.
 */
typedef struct starling_session starling_session;

/* Viewport in CSS pixels. Returns NULL on failure. */
starling_session *starling_session_create(int32_t width, int32_t height);

/*
 * Cancels a navigate, back, forward or reload in flight as starling_stop does, waits for any active call,
 * then frees the session. NULL and a destroyed session are ignored.
 */
void starling_session_destroy(starling_session *session);

/* Loads an http, https or file URL (UTF-8). */
int32_t starling_navigate(starling_session *session, const char *url);

/* Loads the previous or next history entry, or reloads the current one. */
int32_t starling_back(starling_session *session);
int32_t starling_forward(starling_session *session);
int32_t starling_reload(starling_session *session);

/*
 * Cancels the navigate, back, forward or reload in flight, which then returns -1 with
 * STARLING_ERROR_STOPPED. Does nothing when none is in flight. The previous page stays loaded.
 * Safe from any thread at any time, including during and after starling_session_destroy: a stop on a
 * session being destroyed or already destroyed does nothing. Session handles are never reused, so a late
 * stop cannot reach another session.
 */
void starling_stop(starling_session *session);

/* Returns 1 or 0, or -1 on failure. */
int32_t starling_can_go_back(starling_session *session);
int32_t starling_can_go_forward(starling_session *session);

/*
 * Write the current URL or document title as UTF-8 with a terminating NUL. Always write the byte count
 * without the NUL to length, so a call with capacity 0 sizes the buffer. Return -1 when capacity is too
 * small. Before the first load, both are the empty string.
 */
int32_t starling_url(starling_session *session, char *buffer, size_t capacity, size_t *length);
int32_t starling_title(starling_session *session, char *buffer, size_t capacity, size_t *length);

/* Clicks at viewport CSS pixel (x, y). */
int32_t starling_click(starling_session *session, double x, double y);

/* Runs due timers, scroll events and animation frames. Page time is wall-clock time since the last navigation. */
int32_t starling_advance(starling_session *session);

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

/* UTF-8 text of this thread's last failure, or NULL. Valid until the next failure on this thread. */
const char *starling_last_error(void);

/* Why a session call failed, from starling_session_error_code. */
#define STARLING_ERROR_NONE 0             /* No call on this session has failed. */
#define STARLING_ERROR_OTHER 1            /* Any failure not listed below. */
#define STARLING_ERROR_STOPPED 2          /* starling_stop cancelled the load. */
#define STARLING_ERROR_NO_PAGE 3          /* The call needs a page and none has loaded. */
#define STARLING_ERROR_NO_TEXT_FOCUS 4    /* starling_type_text sent its key events but found no focused text control. */
#define STARLING_ERROR_BUFFER_TOO_SMALL 5 /* The buffer passed to starling_url, starling_title or starling_render was too small. */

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

#ifdef __cplusplus
}
#endif

#endif

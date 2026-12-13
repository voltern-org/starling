/* SPDX-License-Identifier: Apache-2.0 */
/*
 * JNI entry points for dev.starling.androidhost.StarlingNative. Each one makes the starling.h call of the same
 * name. Text crosses as UTF-8 byte arrays, because JNI strings use modified UTF-8.
 */
#include <jni.h>
#include <android/bitmap.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#include "starling.h"

#define NATIVE(type, name) JNIEXPORT type JNICALL Java_dev_starling_androidhost_StarlingNative_##name

/* The bitmap could not take the frame. Not a starling.h status, so the session holds no error for it. */
#define BITMAP_FAILED (-2)

static starling_session *session_of(jlong handle) {
    return (starling_session *)(intptr_t)handle;
}

/* A NUL-terminated copy that the caller frees. NULL when memory runs out. */
static char *copy_text(JNIEnv *env, jbyteArray utf8) {
    jsize length = (*env)->GetArrayLength(env, utf8);
    char *text = malloc((size_t)length + 1);
    if (text != NULL) {
        (*env)->GetByteArrayRegion(env, utf8, 0, length, (jbyte *)text);
        text[length] = '\0';
    }
    return text;
}

static jbyteArray to_bytes(JNIEnv *env, const char *text, size_t length) {
    jbyteArray bytes = (*env)->NewByteArray(env, (jsize)length);
    if (bytes != NULL) {
        (*env)->SetByteArrayRegion(env, bytes, 0, (jsize)length, (const jbyte *)text);
    }
    return bytes;
}

typedef int32_t (*text_reader)(starling_session *, char *, size_t, size_t *);

/* NULL when the engine call fails with a buffer that is large enough. */
static jbyteArray read_text(JNIEnv *env, jlong handle, text_reader read) {
    char small[1024];
    size_t length = 0;
    if (read(session_of(handle), small, sizeof small, &length) == 0) {
        return to_bytes(env, small, length);
    }
    /* A failed call still reports the length, so one larger buffer is enough. */
    if (length < sizeof small) {
        return NULL;
    }
    char *large = malloc(length + 1);
    jbyteArray bytes = NULL;
    if (large != NULL && read(session_of(handle), large, length + 1, &length) == 0) {
        bytes = to_bytes(env, large, length);
    }
    free(large);
    return bytes;
}

NATIVE(jlong, sessionCreate)(JNIEnv *env, jclass type, jint width, jint height) {
    return (jlong)(intptr_t)starling_session_create(width, height);
}

NATIVE(void, sessionDestroy)(JNIEnv *env, jclass type, jlong session) {
    starling_session_destroy(session_of(session));
}

NATIVE(jbyteArray, lastError)(JNIEnv *env, jclass type) {
    const char *text = starling_last_error();
    return text == NULL ? NULL : to_bytes(env, text, strlen(text));
}

NATIVE(jint, sessionErrorCode)(JNIEnv *env, jclass type, jlong session) {
    return starling_session_error_code(session_of(session));
}

NATIVE(jbyteArray, sessionError)(JNIEnv *env, jclass type, jlong session) {
    return read_text(env, session, starling_session_error);
}

NATIVE(jint, navigate)(JNIEnv *env, jclass type, jlong session, jbyteArray url) {
    char *text = copy_text(env, url);
    jint status = starling_navigate(session_of(session), text);
    free(text);
    return status;
}

NATIVE(jint, back)(JNIEnv *env, jclass type, jlong session) {
    return starling_back(session_of(session));
}

NATIVE(jint, forward)(JNIEnv *env, jclass type, jlong session) {
    return starling_forward(session_of(session));
}

NATIVE(jint, reload)(JNIEnv *env, jclass type, jlong session) {
    return starling_reload(session_of(session));
}

NATIVE(void, stop)(JNIEnv *env, jclass type, jlong session) {
    starling_stop(session_of(session));
}

NATIVE(jint, canGoBack)(JNIEnv *env, jclass type, jlong session) {
    return starling_can_go_back(session_of(session));
}

NATIVE(jint, canGoForward)(JNIEnv *env, jclass type, jlong session) {
    return starling_can_go_forward(session_of(session));
}

NATIVE(jint, loading)(JNIEnv *env, jclass type, jlong session) {
    return starling_loading(session_of(session));
}

NATIVE(jbyteArray, url)(JNIEnv *env, jclass type, jlong session) {
    return read_text(env, session, starling_url);
}

NATIVE(jbyteArray, title)(JNIEnv *env, jclass type, jlong session) {
    return read_text(env, session, starling_title);
}

NATIVE(jint, advance)(JNIEnv *env, jclass type, jlong session) {
    return starling_advance(session_of(session));
}

NATIVE(jint, resize)(JNIEnv *env, jclass type, jlong session, jint width, jint height) {
    return starling_resize(session_of(session), width, height);
}

NATIVE(jint, setDeviceScale)(JNIEnv *env, jclass type, jlong session, jdouble scale) {
    return starling_set_device_scale(session_of(session), scale);
}

NATIVE(jint, scroll)(JNIEnv *env, jclass type, jlong session, jdouble x, jdouble y, jdouble delta_x, jdouble delta_y) {
    return starling_scroll(session_of(session), x, y, delta_x, delta_y);
}

NATIVE(jint, pointerMove)(JNIEnv *env, jclass type, jlong session, jdouble x, jdouble y) {
    return starling_pointer_move(session_of(session), x, y);
}

NATIVE(jint, pointerDown)(JNIEnv *env, jclass type, jlong session, jdouble x, jdouble y) {
    return starling_pointer_down(session_of(session), x, y, STARLING_BUTTON_PRIMARY, 0);
}

NATIVE(jint, pointerUp)(JNIEnv *env, jclass type, jlong session, jdouble x, jdouble y) {
    return starling_pointer_up(session_of(session), x, y, STARLING_BUTTON_PRIMARY, 0);
}

NATIVE(jint, typeText)(JNIEnv *env, jclass type, jlong session, jbyteArray text) {
    char *copy = copy_text(env, text);
    jint status = starling_type_text(session_of(session), copy);
    free(copy);
    return status;
}

NATIVE(jint, pressKey)(JNIEnv *env, jclass type, jlong session, jbyteArray key, jint modifiers) {
    char *copy = copy_text(env, key);
    jint status = starling_press_key_with_modifiers(session_of(session), copy, (uint32_t)modifiers);
    free(copy);
    return status;
}

NATIVE(jint, needsRender)(JNIEnv *env, jclass type, jlong session) {
    return starling_needs_render(session_of(session));
}

/* Writes the width and height to size, an int[2]. */
NATIVE(jint, frameSize)(JNIEnv *env, jclass type, jlong session, jintArray size) {
    int32_t pair[2] = {0, 0};
    jint status = starling_frame_size(session_of(session), &pair[0], &pair[1]);
    if (status == 0) {
        (*env)->SetIntArrayRegion(env, size, 0, 2, (const jint *)pair);
    }
    return status;
}

/* Paints into an ARGB_8888 bitmap of the size starling_frame_size reports. */
NATIVE(jint, render)(JNIEnv *env, jclass type, jlong session, jobject bitmap) {
    AndroidBitmapInfo info;
    void *pixels = NULL;
    if (AndroidBitmap_getInfo(env, bitmap, &info) != ANDROID_BITMAP_RESULT_SUCCESS
        || info.format != ANDROID_BITMAP_FORMAT_RGBA_8888
        || info.stride != info.width * 4
        || AndroidBitmap_lockPixels(env, bitmap, &pixels) != ANDROID_BITMAP_RESULT_SUCCESS) {
        return BITMAP_FAILED;
    }

    int32_t width = 0;
    int32_t height = 0;
    size_t capacity = (size_t)info.stride * info.height;
    jint status = starling_render(session_of(session), pixels, capacity, &width, &height);
    if (status == 0 && ((uint32_t)width != info.width || (uint32_t)height != info.height)) {
        status = BITMAP_FAILED;
    }
    if (status == 0) {
        /* The engine paints straight alpha, and Android draws only premultiplied bitmaps. */
        uint8_t *pixel = pixels;
        for (uint8_t *end = pixel + capacity; pixel < end; pixel += 4) {
            uint32_t alpha = pixel[3];
            if (alpha != 255) {
                pixel[0] = (uint8_t)((pixel[0] * alpha + 127) / 255);
                pixel[1] = (uint8_t)((pixel[1] * alpha + 127) / 255);
                pixel[2] = (uint8_t)((pixel[2] * alpha + 127) / 255);
            }
        }
    }
    AndroidBitmap_unlockPixels(env, bitmap);
    return status;
}

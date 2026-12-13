// SPDX-License-Identifier: Apache-2.0
package dev.starling.androidhost

import android.graphics.Bitmap

/** One host event for the page. Points and sizes are in viewport CSS pixels, y down. */
sealed interface Input {
    /** An input that replaces the page, so its failure belongs in the window, not the log. */
    sealed interface Load : Input

    data class Navigate(val url: String) : Load
    data object Back : Load
    data object Forward : Load
    data object Reload : Load

    data class Resize(val width: Int, val height: Int) : Input

    /** Device pixels per CSS pixel. */
    data class DeviceScale(val scale: Double) : Input

    data class PointerMove(val x: Double, val y: Double) : Input
    data class PointerDown(val x: Double, val y: Double) : Input
    data class PointerUp(val x: Double, val y: Double) : Input

    /** Positive deltas move the content up and left, as DOM wheel deltas do. */
    data class Scroll(val x: Double, val y: Double, val deltaX: Double, val deltaY: Double) : Input

    data class Text(val text: String) : Input

    /** A DOM key name such as `Enter`, or one character, with [Modifier] bits held. */
    data class Key(val name: String, val modifiers: Int = 0) : Input
}

/** The STARLING_MODIFIER_* bits of starling.h. */
object Modifier {
    const val SHIFT = 1
    const val CONTROL = 2
    const val ALT = 4
    const val META = 8
}

data class PageState(
    /** Empty before the first load. */
    val url: String,
    val title: String,
    val canGoBack: Boolean,
    val canGoForward: Boolean,
    /** True until the shown page fires load or its load stops. Each step runs part of that load. */
    val loading: Boolean,
) {
    companion object {
        val NO_PAGE = PageState(url = "", title = "", canGoBack = false, canGoForward = false, loading = false)
    }
}

sealed interface LoadOutcome {
    data object Loaded : LoadOutcome
    data object Stopped : LoadOutcome
    data class Failed(val message: String) : LoadOutcome
}

class EngineException(val code: Code, message: String) : Exception(message) {
    enum class Code { STOPPED, NO_PAGE, NO_TEXT_FOCUS, OTHER }
}

class StepResult(
    /** Null when the frame on screen is still current. Premultiplied, in device pixels. */
    val frame: Bitmap?,
    /** Null when the engine could not report it. */
    val state: PageState?,
    /** The outcome of the last load in the step. Null when the step had no load. */
    val load: LoadOutcome?,
    val errors: List<String>,
)

/**
 * One Starling page. Every engine call blocks, so call [step] and [close] from one thread that is not the main
 * thread. [stop] is safe from any thread.
 */
class EngineSession(width: Int, height: Int) : AutoCloseable {
    private val handle = StarlingNative.sessionCreate(width, height)

    init {
        if (handle == 0L) {
            // No session exists to hold the failure, so the engine keeps it for this thread.
            throw EngineException(EngineException.Code.OTHER, failureText(StarlingNative.lastError()))
        }
    }

    /** Cancels the load in flight. */
    fun stop() = StarlingNative.stop(handle)

    override fun close() = StarlingNative.sessionDestroy(handle)

    /**
     * Applies the inputs in order, runs due page work and paints if the frame is stale. A failed input does not
     * stop the rest. The frame goes into [spare] when that bitmap has the frame's size.
     */
    fun step(inputs: List<Input>, spare: Bitmap?): StepResult {
        val errors = ArrayList<String>()
        var load: LoadOutcome? = null
        for (input in inputs) {
            val failure = if (apply(input) == 0) null else lastFailure()
            if (input is Input.Load) {
                load = when (failure?.code) {
                    null -> LoadOutcome.Loaded
                    EngineException.Code.STOPPED -> LoadOutcome.Stopped
                    else -> LoadOutcome.Failed(failure.message.orEmpty())
                }
            } else if (failure != null && !isRoutine(failure, input)) {
                // Name the kind of input only. Its text can be a password, and the log is not private.
                errors.add("${input::class.simpleName}: ${failure.message}")
            }
        }
        if (StarlingNative.advance(handle) != 0) {
            val failure = lastFailure()
            if (failure.code != EngineException.Code.NO_PAGE) {
                errors.add("advance: ${failure.message}")
            }
        }
        var state: PageState? = null
        var frame: Bitmap? = null
        try {
            state = readState()
            when (StarlingNative.needsRender(handle)) {
                0 -> {}
                1 -> frame = render(spare)
                else -> throw lastFailure()
            }
        } catch (failure: EngineException) {
            errors.add(failure.message.orEmpty())
        }
        return StepResult(frame, state, load, errors)
    }

    private fun apply(input: Input): Int = when (input) {
        is Input.Navigate -> StarlingNative.navigate(handle, input.url.toByteArray())
        Input.Back -> StarlingNative.back(handle)
        Input.Forward -> StarlingNative.forward(handle)
        Input.Reload -> StarlingNative.reload(handle)
        is Input.Resize -> StarlingNative.resize(handle, input.width, input.height)
        is Input.DeviceScale -> StarlingNative.setDeviceScale(handle, input.scale)
        is Input.PointerMove -> StarlingNative.pointerMove(handle, input.x, input.y)
        is Input.PointerDown -> StarlingNative.pointerDown(handle, input.x, input.y)
        is Input.PointerUp -> StarlingNative.pointerUp(handle, input.x, input.y)
        is Input.Scroll -> StarlingNative.scroll(handle, input.x, input.y, input.deltaX, input.deltaY)
        is Input.Text -> StarlingNative.typeText(handle, input.text.toByteArray())
        is Input.Key -> StarlingNative.pressKey(handle, input.name.toByteArray(), input.modifiers)
    }

    /** Whether a failed input is expected in normal use, so it stays out of the log. */
    private fun isRoutine(failure: EngineException, input: Input): Boolean = when {
        // The engine does not record a failed pointer up, so the code read after one is from an earlier call.
        input is Input.PointerUp -> false
        failure.code == EngineException.Code.NO_PAGE -> true
        else -> failure.code == EngineException.Code.NO_TEXT_FOCUS && input is Input.Text
    }

    private fun readState(): PageState {
        val back = StarlingNative.canGoBack(handle)
        val forward = StarlingNative.canGoForward(handle)
        val loading = StarlingNative.loading(handle)
        val url = StarlingNative.url(handle)
        val title = StarlingNative.title(handle)
        if (back < 0 || forward < 0 || loading < 0 || url == null || title == null) {
            throw lastFailure()
        }
        return PageState(url.toString(Charsets.UTF_8), title.toString(Charsets.UTF_8), back == 1, forward == 1, loading == 1)
    }

    private fun render(spare: Bitmap?): Bitmap {
        val size = IntArray(2)
        if (StarlingNative.frameSize(handle, size) != 0) {
            throw lastFailure()
        }
        val bitmap = spare?.takeIf { it.width == size[0] && it.height == size[1] }
            ?: Bitmap.createBitmap(size[0], size[1], Bitmap.Config.ARGB_8888)
        return when (StarlingNative.render(handle, bitmap)) {
            0 -> bitmap
            -1 -> throw lastFailure()
            else -> throw EngineException(EngineException.Code.OTHER, "render: the bitmap could not take the frame")
        }
    }

    /** The session's last failure. The next failed call replaces it, so read it straight after a call returns -1. */
    private fun lastFailure(): EngineException {
        val code = when (StarlingNative.sessionErrorCode(handle)) {
            2 -> EngineException.Code.STOPPED
            3 -> EngineException.Code.NO_PAGE
            4 -> EngineException.Code.NO_TEXT_FOCUS
            else -> EngineException.Code.OTHER
        }
        return EngineException(code, failureText(StarlingNative.sessionError(handle)))
    }

    private fun failureText(utf8: ByteArray?): String =
        utf8?.toString(Charsets.UTF_8)?.ifEmpty { null } ?: "unknown engine failure"
}

/** The starling.h calls of the same names, in starling_jni.c. Text is UTF-8. */
internal object StarlingNative {
    init {
        // Android calls JNI_OnLoad only for a library loaded by name. The engine's JNI_OnLoad gives .NET the
        // Java VM that its TLS code needs, so load the engine before the library that depends on it.
        System.loadLibrary("Starling.Native")
        System.loadLibrary("starling_jni")
    }

    @JvmStatic external fun sessionCreate(width: Int, height: Int): Long
    @JvmStatic external fun sessionDestroy(session: Long)
    @JvmStatic external fun lastError(): ByteArray?
    @JvmStatic external fun sessionErrorCode(session: Long): Int
    @JvmStatic external fun sessionError(session: Long): ByteArray?
    @JvmStatic external fun navigate(session: Long, url: ByteArray): Int
    @JvmStatic external fun back(session: Long): Int
    @JvmStatic external fun forward(session: Long): Int
    @JvmStatic external fun reload(session: Long): Int
    @JvmStatic external fun stop(session: Long)
    @JvmStatic external fun canGoBack(session: Long): Int
    @JvmStatic external fun canGoForward(session: Long): Int
    @JvmStatic external fun loading(session: Long): Int
    @JvmStatic external fun url(session: Long): ByteArray?
    @JvmStatic external fun title(session: Long): ByteArray?
    @JvmStatic external fun advance(session: Long): Int
    @JvmStatic external fun resize(session: Long, width: Int, height: Int): Int
    @JvmStatic external fun setDeviceScale(session: Long, scale: Double): Int
    @JvmStatic external fun scroll(session: Long, x: Double, y: Double, deltaX: Double, deltaY: Double): Int
    @JvmStatic external fun pointerMove(session: Long, x: Double, y: Double): Int
    @JvmStatic external fun pointerDown(session: Long, x: Double, y: Double): Int
    @JvmStatic external fun pointerUp(session: Long, x: Double, y: Double): Int
    @JvmStatic external fun typeText(session: Long, text: ByteArray): Int
    @JvmStatic external fun pressKey(session: Long, key: ByteArray, modifiers: Int): Int
    @JvmStatic external fun needsRender(session: Long): Int
    @JvmStatic external fun frameSize(session: Long, size: IntArray): Int
    @JvmStatic external fun render(session: Long, bitmap: Bitmap): Int
}

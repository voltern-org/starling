// SPDX-License-Identifier: Apache-2.0
package dev.starling.androidhost

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.os.Handler
import android.os.HandlerThread
import android.os.Looper
import android.os.SystemClock
import android.text.InputType
import android.util.Log
import android.view.GestureDetector
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.View
import android.view.inputmethod.BaseInputConnection
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputConnection
import android.widget.OverScroller
import kotlin.math.floor

sealed interface LoadStatus {
    data object Idle : LoadStatus
    data object Loading : LoadStatus
    data class Failed(val message: String) : LoadStatus
}

/** Shows one page and sends it touch and keyboard input. Call every method from the main thread. */
@SuppressLint("ViewConstructor")
class PageView(context: Context, private val session: EngineSession) : View(context) {
    var onLoadStatus: (LoadStatus) -> Unit = {}
    var onState: (PageState) -> Unit = {}

    private val main = Handler(Looper.getMainLooper())
    private val engineThread = HandlerThread("starling").apply { start() }
    private val engine = Handler(engineThread.looper)

    private val pending = ArrayList<Input>()
    private var running = false
    private var stepping = false
    private val tick = Runnable { step() }
    private var loadsInFlight = 0
    private var lastReport = ""
    // Starts equal to what the activity shows, so a failed first load leaves the typed address in place.
    private var lastState = PageState.NO_PAGE

    private var frame: Bitmap? = null
    // The frame that [frame] replaced. The render thread can still draw it until the next onDraw.
    private var retired: Bitmap? = null
    // A frame that left the screen, for the engine to paint the next one into.
    private var spare: Bitmap? = null

    /** Device pixels per CSS pixel. */
    private val scale = resources.displayMetrics.density.toDouble()
    private val scroller = OverScroller(context)
    private var flingX = 0.0
    private var flingY = 0.0
    private var flungX = 0
    private var flungY = 0

    init {
        isFocusable = true
        isFocusableInTouchMode = true
        enqueue(Input.DeviceScale(scale))
    }

    fun load(url: String) = startLoad(Input.Navigate(url))

    fun goBack() = startLoad(Input.Back)

    fun goForward() = startLoad(Input.Forward)

    fun reload() = startLoad(Input.Reload)

    fun stop() = session.stop()

    /** Runs the page: one engine call per frame until [pause]. */
    fun resume() {
        running = true
        main.removeCallbacks(tick)
        main.post(tick)
    }

    fun pause() {
        running = false
        main.removeCallbacks(tick)
    }

    /** Ends the session. The view takes no input after this. */
    fun close() {
        pause()
        scroller.forceFinished(true)
        // A load in flight holds the engine thread, so cancel it before the close that waits behind it.
        session.stop()
        engine.post { session.close() }
        engineThread.quitSafely()
    }

    private fun startLoad(input: Input.Load) {
        scroller.forceFinished(true)
        loadsInFlight += 1
        onLoadStatus(LoadStatus.Loading)
        enqueue(input)
    }

    /** Merges an input into the newest pending one of the same kind, so a burst costs one engine call. */
    private fun enqueue(input: Input) {
        val last = pending.lastOrNull()
        when {
            last is Input.PointerMove && input is Input.PointerMove -> pending[pending.lastIndex] = input
            last is Input.Resize && input is Input.Resize -> pending[pending.lastIndex] = input
            last is Input.Scroll && input is Input.Scroll -> pending[pending.lastIndex] =
                Input.Scroll(input.x, input.y, last.deltaX + input.deltaX, last.deltaY + input.deltaY)
            else -> pending.add(input)
        }
    }

    /**
     * One engine call runs at a time. Inputs that arrive during a slow step wait in [pending] and frames are
     * skipped, so nothing queues behind a blocking call.
     */
    private fun step() {
        if (!running || stepping) {
            return
        }
        val started = SystemClock.uptimeMillis()
        val inputs = ArrayList(pending)
        pending.clear()
        val target = spare
        spare = null
        stepping = true
        engine.post {
            val result = session.step(inputs, target)
            main.post {
                stepping = false
                show(result, inputs.count { it is Input.Load })
                if (running) {
                    main.postAtTime(tick, started + FRAME_MILLIS)
                }
            }
        }
    }

    private fun show(result: StepResult, loads: Int) {
        report(result.errors)
        finishLoads(loads, result.load)
        if (result.state != null && result.state != lastState) {
            lastState = result.state
            onState(result.state)
        }
        if (result.frame != null) {
            retired = frame
            frame = result.frame
            invalidate()
        }
    }

    /** A step that keeps failing the same way logs once. */
    private fun report(errors: List<String>) {
        val text = errors.joinToString("\n")
        if (text != lastReport && text.isNotEmpty()) {
            Log.w(TAG, text)
        }
        lastReport = text
    }

    private fun finishLoads(count: Int, outcome: LoadOutcome?) {
        loadsInFlight -= count
        if (loadsInFlight != 0 || outcome == null) {
            return
        }
        when (outcome) {
            LoadOutcome.Loaded, LoadOutcome.Stopped -> onLoadStatus(LoadStatus.Idle)
            is LoadOutcome.Failed -> onLoadStatus(LoadStatus.Failed(outcome.message))
        }
    }

    override fun onSizeChanged(width: Int, height: Int, oldWidth: Int, oldHeight: Int) {
        super.onSizeChanged(width, height, oldWidth, oldHeight)
        val cssWidth = floor(width / scale).toInt()
        val cssHeight = floor(height / scale).toInt()
        if (cssWidth > 0 && cssHeight > 0) {
            enqueue(Input.Resize(cssWidth, cssHeight))
        }
    }

    override fun onDraw(canvas: Canvas) {
        // A frame of the old size stays unscaled at the top left while the view resizes.
        frame?.let { canvas.drawBitmap(it, 0f, 0f, null) }
        retired?.let { spare = it }
        retired = null
    }

    // Touch

    private val gestures = GestureDetector(context, object : GestureDetector.SimpleOnGestureListener() {
        override fun onDown(event: MotionEvent): Boolean {
            scroller.forceFinished(true)
            return true
        }

        /** The engine takes mouse input, so a tap is a move, a press and a release at one point. */
        override fun onSingleTapUp(event: MotionEvent): Boolean {
            requestFocus()
            val x = event.x / scale
            val y = event.y / scale
            enqueue(Input.PointerMove(x, y))
            enqueue(Input.PointerDown(x, y))
            enqueue(Input.PointerUp(x, y))
            return true
        }

        /** The content follows the finger. The distances are DOM deltas: how far the scroll offset moves. */
        override fun onScroll(start: MotionEvent?, event: MotionEvent, distanceX: Float, distanceY: Float): Boolean {
            enqueue(Input.Scroll(event.x / scale, event.y / scale, distanceX / scale, distanceY / scale))
            return true
        }

        override fun onFling(start: MotionEvent?, event: MotionEvent, velocityX: Float, velocityY: Float): Boolean {
            flingX = event.x / scale
            flingY = event.y / scale
            flungX = 0
            flungY = 0
            scroller.fling(
                0, 0, -velocityX.toInt(), -velocityY.toInt(),
                Int.MIN_VALUE, Int.MAX_VALUE, Int.MIN_VALUE, Int.MAX_VALUE,
            )
            postOnAnimation(coast)
            return true
        }
    })

    /** Scrolls by what the platform's fling curve moved since the last display frame. */
    private val coast = object : Runnable {
        override fun run() {
            if (!scroller.computeScrollOffset()) {
                return
            }
            enqueue(Input.Scroll(flingX, flingY, (scroller.currX - flungX) / scale, (scroller.currY - flungY) / scale))
            flungX = scroller.currX
            flungY = scroller.currY
            postOnAnimation(this)
        }
    }

    @SuppressLint("ClickableViewAccessibility")
    override fun onTouchEvent(event: MotionEvent): Boolean = gestures.onTouchEvent(event)

    // Keyboard

    override fun onCheckIsTextEditor(): Boolean = true

    override fun onCreateInputConnection(attributes: EditorInfo): InputConnection {
        // The page's own script decides what a field holds, so the keyboard must not predict or correct text.
        attributes.inputType = InputType.TYPE_CLASS_TEXT or
            InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD or
            InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
        attributes.imeOptions = EditorInfo.IME_FLAG_NO_EXTRACT_UI or EditorInfo.IME_FLAG_NO_FULLSCREEN
        return object : BaseInputConnection(this, false) {
            override fun commitText(text: CharSequence, newCursorPosition: Int): Boolean {
                type(text)
                return true
            }

            // The engine does not report the text around the caret, so each deleted character is a Backspace.
            override fun deleteSurroundingText(beforeLength: Int, afterLength: Int): Boolean {
                repeat(beforeLength) { enqueue(Input.Key("Backspace")) }
                repeat(afterLength) { enqueue(Input.Key("Delete")) }
                return true
            }
        }
    }

    private fun type(text: CharSequence) {
        // The Enter key of a soft keyboard can commit a line feed.
        val run = StringBuilder()
        fun flush() {
            if (run.isNotEmpty()) {
                enqueue(Input.Text(run.toString()))
                run.clear()
            }
        }
        for (character in text) {
            when (character) {
                '\n', '\r' -> {
                    flush()
                    enqueue(Input.Key("Enter"))
                }
                '\t' -> {
                    flush()
                    enqueue(Input.Key("Tab"))
                }
                else -> run.append(character)
            }
        }
        flush()
    }

    override fun onKeyDown(keyCode: Int, event: KeyEvent): Boolean {
        val modifiers = modifiers(event)
        val name = KEY_NAMES[keyCode]
        val character = event.unicodeChar
        when {
            name != null -> enqueue(Input.Key(name, modifiers))
            character == 0 || Character.isISOControl(character) -> return super.onKeyDown(keyCode, event)
            // Shift is already part of the character.
            modifiers and Modifier.SHIFT.inv() == 0 -> enqueue(Input.Text(String(Character.toChars(character))))
            else -> {
                // The character without Control, Alt or Meta, as a DOM key value is.
                val plain = event.getUnicodeChar(event.metaState and (KeyEvent.META_SHIFT_MASK or KeyEvent.META_CAPS_LOCK_ON))
                enqueue(Input.Key(String(Character.toChars(if (plain != 0) plain else character)), modifiers))
            }
        }
        return true
    }

    private fun modifiers(event: KeyEvent): Int =
        (if (event.isShiftPressed) Modifier.SHIFT else 0) or
            (if (event.isCtrlPressed) Modifier.CONTROL else 0) or
            (if (event.isAltPressed) Modifier.ALT else 0) or
            (if (event.isMetaPressed) Modifier.META else 0)

    private companion object {
        const val TAG = "Starling"
        const val FRAME_MILLIS = 16L

        /** Android key codes with a DOM key name. */
        val KEY_NAMES = mapOf(
            KeyEvent.KEYCODE_ENTER to "Enter",
            KeyEvent.KEYCODE_NUMPAD_ENTER to "Enter",
            KeyEvent.KEYCODE_DEL to "Backspace",
            KeyEvent.KEYCODE_FORWARD_DEL to "Delete",
            KeyEvent.KEYCODE_TAB to "Tab",
            KeyEvent.KEYCODE_ESCAPE to "Escape",
            KeyEvent.KEYCODE_DPAD_LEFT to "ArrowLeft",
            KeyEvent.KEYCODE_DPAD_RIGHT to "ArrowRight",
            KeyEvent.KEYCODE_DPAD_UP to "ArrowUp",
            KeyEvent.KEYCODE_DPAD_DOWN to "ArrowDown",
            KeyEvent.KEYCODE_MOVE_HOME to "Home",
            KeyEvent.KEYCODE_MOVE_END to "End",
            KeyEvent.KEYCODE_PAGE_UP to "PageUp",
            KeyEvent.KEYCODE_PAGE_DOWN to "PageDown",
        )
    }
}

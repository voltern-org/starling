// SPDX-License-Identifier: Apache-2.0
package dev.starling.androidhost

import android.app.Activity
import android.os.Bundle
import android.text.InputType
import android.util.Log
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.view.WindowInsets
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.EditText
import android.widget.ImageButton
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView

class MainActivity : Activity() {
    private var page: PageView? = null
    private lateinit var address: EditText
    private lateinit var back: ImageButton
    private lateinit var forward: ImageButton
    private lateinit var reload: ImageButton
    private lateinit var progress: ProgressBar
    private lateinit var error: TextView

    private var state = PageState.NO_PAGE
    private var loading = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)

        val column = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        // Android 15 draws the app under the system bars and the keyboard. Earlier versions inset the window
        // themselves and pass no insets here. Either way the page ends at the keyboard, so the viewport is the
        // part of the page the user sees.
        column.setOnApplyWindowInsetsListener { view, insets ->
            val edges = insets.getInsets(
                WindowInsets.Type.systemBars() or WindowInsets.Type.displayCutout() or WindowInsets.Type.ime(),
            )
            view.setPadding(edges.left, edges.top, edges.right, edges.bottom)
            WindowInsets.CONSUMED
        }
        setContentView(column)

        val page = try {
            // The page view sends the real viewport and device scale before the first load.
            PageView(this, EngineSession(width = 360, height = 640))
        } catch (failure: EngineException) {
            Log.e("Starling", failure.message.orEmpty())
            column.addView(TextView(this).apply {
                text = failure.message
                gravity = Gravity.CENTER
            }, LinearLayout.LayoutParams(MATCH, 0, 1f))
            return
        }
        this.page = page

        back = button(R.drawable.ic_back, R.string.back) { page.goBack() }
        forward = button(R.drawable.ic_forward, R.string.forward) { page.goForward() }
        reload = button(R.drawable.ic_reload, R.string.reload) { reloadOrStop() }
        val keyboard = button(R.drawable.ic_keyboard, R.string.keyboard) {
            page.requestFocus()
            getSystemService(InputMethodManager::class.java).showSoftInput(page, 0)
        }

        address = EditText(this).apply {
            setHint(R.string.address)
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI
            imeOptions = EditorInfo.IME_ACTION_GO or EditorInfo.IME_FLAG_NO_EXTRACT_UI
            isSingleLine = true
            setSelectAllOnFocus(true)
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 16f)
            setOnEditorActionListener { _, action, _ ->
                val text = text.toString().trim()
                if (action == EditorInfo.IME_ACTION_GO && text.isNotEmpty()) {
                    open(text)
                }
                true
            }
            setOnFocusChangeListener { _, focused ->
                // An address the user left without opening gives way to the page's own.
                if (!focused && !loading && state.url.isNotEmpty()) {
                    setText(state.url)
                }
            }
        }

        val toolbar = LinearLayout(this).apply {
            gravity = Gravity.CENTER_VERTICAL
            addView(back)
            addView(forward)
            addView(address, LinearLayout.LayoutParams(0, WRAP, 1f))
            addView(reload)
            addView(keyboard)
        }

        progress = ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal).apply {
            isIndeterminate = true
            visibility = View.INVISIBLE
        }

        error = TextView(this).apply {
            setTextColor(getColor(android.R.color.holo_red_dark))
            setPadding(dp(12), dp(4), dp(12), dp(4))
            visibility = View.GONE
        }

        column.addView(toolbar, LinearLayout.LayoutParams(MATCH, WRAP))
        column.addView(progress, LinearLayout.LayoutParams(MATCH, dp(4)))
        column.addView(error, LinearLayout.LayoutParams(MATCH, WRAP))
        column.addView(page, LinearLayout.LayoutParams(MATCH, 0, 1f))

        page.onLoadStatus = ::show
        page.onState = {
            state = it
            showState()
        }
        showState()

        val url = intent.dataString
        if (url != null) {
            open(url)
        } else {
            address.requestFocus()
            window.insetsController?.show(WindowInsets.Type.ime())
        }
    }

    override fun onStart() {
        super.onStart()
        page?.resume()
    }

    override fun onStop() {
        page?.pause()
        super.onStop()
    }

    override fun onDestroy() {
        page?.close()
        super.onDestroy()
    }

    @Deprecated("Deprecated in Java")
    override fun onBackPressed() {
        val page = page
        if (page != null && state.canGoBack) {
            page.goBack()
        } else {
            @Suppress("DEPRECATION")
            super.onBackPressed()
        }
    }

    private fun open(text: String) {
        val page = page ?: return
        val url = toUrl(text)
        address.setText(url)
        getSystemService(InputMethodManager::class.java).hideSoftInputFromWindow(address.windowToken, 0)
        page.requestFocus()
        page.load(url)
    }

    private fun reloadOrStop() {
        if (pageLoading) {
            page?.stop()
        } else {
            page?.reload()
        }
    }

    private fun show(status: LoadStatus) {
        when (status) {
            LoadStatus.Idle -> {
                loading = false
                error.visibility = View.GONE
                // A stopped first load has no page to go back to, so the typed address stays.
                if (state.url.isNotEmpty() && !address.hasFocus()) {
                    address.setText(state.url)
                }
            }
            LoadStatus.Loading -> {
                loading = true
                error.visibility = View.GONE
            }
            is LoadStatus.Failed -> {
                loading = false
                error.text = status.message
                error.visibility = View.VISIBLE
            }
        }
        showLoadControls()
    }

    /** True while a load call runs or the shown page has not fired load. */
    private val pageLoading get() = loading || state.loading

    private fun showLoadControls() {
        progress.visibility = if (pageLoading) View.VISIBLE else View.INVISIBLE
        reload.setImageResource(if (pageLoading) R.drawable.ic_stop else R.drawable.ic_reload)
        reload.contentDescription = getString(if (pageLoading) R.string.stop else R.string.reload)
        enable(reload, pageLoading || state.url.isNotEmpty())
    }

    private fun showState() {
        enable(back, state.canGoBack)
        enable(forward, state.canGoForward)
        showLoadControls()
        // During a load the field keeps the address the user asked for.
        if (!loading && !address.hasFocus()) {
            address.setText(state.url)
        }
    }

    private fun button(icon: Int, label: Int, action: () -> Unit) = ImageButton(this).apply {
        setImageResource(icon)
        contentDescription = getString(label)
        val ripple = TypedValue()
        theme.resolveAttribute(android.R.attr.selectableItemBackgroundBorderless, ripple, true)
        setBackgroundResource(ripple.resourceId)
        layoutParams = LinearLayout.LayoutParams(dp(44), dp(48))
        setOnClickListener { action() }
    }

    private fun enable(button: ImageButton, enabled: Boolean) {
        button.isEnabled = enabled
        button.imageAlpha = if (enabled) 255 else 77
    }

    private fun dp(value: Int): Int = (value * resources.displayMetrics.density).toInt()

    private companion object {
        const val MATCH = LinearLayout.LayoutParams.MATCH_PARENT
        const val WRAP = LinearLayout.LayoutParams.WRAP_CONTENT

        /** Text without a scheme is taken as an https address. */
        fun toUrl(text: String): String {
            val lower = text.lowercase()
            return if (lower.startsWith("http://") || lower.startsWith("https://")) text else "https://$text"
        }
    }
}

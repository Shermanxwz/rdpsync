// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.scrcpy

import android.content.Context
import android.text.InputType
import android.view.KeyEvent
import android.view.View
import android.view.inputmethod.BaseInputConnection
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputConnection
import android.view.inputmethod.InputMethodManager
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.sizeIn
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.KeyboardReturn
import androidx.compose.material.icons.filled.ContentPaste
import androidx.compose.material.icons.filled.KeyboardHide
import androidx.compose.material.icons.filled.PhoneAndroid
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.rdp.sync.R

/**
 * Zero-dialog native Android IME bridge view.
 * Connects the controller phone's native soft keyboard (Gboard, Sogou, WeChat IME, voice input, Emoji)
 * directly to the remote Android device: every committed word/character, Backspace, and Enter streams
 * straight to `scrcpy-server` in real time with no secondary dialog or Send button.
 */
class ScrcpyDirectImeView(context: Context) : View(context) {
    var onCommitText: (String) -> Unit = {}
    var onComposingTextChanged: (String) -> Unit = {}
    var onDeleteBack: (Int) -> Unit = {}
    var onEnterAction: () -> Unit = {}

    var onDismissed: () -> Unit = {}
    private var composingText: String = ""
    private var armed = false
    private var generation = 0L

    init {
        isFocusable = false
        isFocusableInTouchMode = false
        importantForAutofill = IMPORTANT_FOR_AUTOFILL_NO_EXCLUDE_DESCENDANTS
    }

    private val defaultType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_MULTI_LINE or
        InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
    private var editorType = defaultType

    fun useEditorType(remote: Int?) {
        // Copy keyboard layout hints only. Never request the remote field's contents.
        val next = when ((remote ?: 0) and InputType.TYPE_MASK_CLASS) {
            InputType.TYPE_CLASS_NUMBER -> remote!! and (InputType.TYPE_MASK_CLASS or
                InputType.TYPE_MASK_VARIATION or InputType.TYPE_NUMBER_FLAG_DECIMAL or InputType.TYPE_NUMBER_FLAG_SIGNED)
            InputType.TYPE_CLASS_PHONE -> InputType.TYPE_CLASS_PHONE
            InputType.TYPE_CLASS_DATETIME -> remote!! and (InputType.TYPE_MASK_CLASS or InputType.TYPE_MASK_VARIATION)
            InputType.TYPE_CLASS_TEXT -> (remote!! and (InputType.TYPE_MASK_CLASS or
                InputType.TYPE_MASK_VARIATION or InputType.TYPE_TEXT_FLAG_MULTI_LINE or
                InputType.TYPE_TEXT_FLAG_CAP_SENTENCES or InputType.TYPE_TEXT_FLAG_CAP_WORDS)) or
                InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
            else -> defaultType
        }
        if (armed) {
            generation++
            composingText = ""
            onComposingTextChanged("")
        }
        editorType = next
        if (armed) context.getSystemService(InputMethodManager::class.java)?.restartInput(this)
    }

    override fun onCheckIsTextEditor(): Boolean = armed

    override fun onCreateInputConnection(outAttrs: EditorInfo): InputConnection? {
        if (!armed) return null
        val epoch = ++generation
        outAttrs.inputType = editorType
        outAttrs.imeOptions = EditorInfo.IME_FLAG_NO_EXTRACT_UI or
            EditorInfo.IME_FLAG_NO_FULLSCREEN or
            EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING or
            EditorInfo.IME_ACTION_NONE
        return object : BaseInputConnection(this, false) {
            private fun current() = armed && generation == epoch

            override fun closeConnection() {
                if (current()) {
                    generation++
                    composingText = ""
                    onComposingTextChanged("")
                }
                super.closeConnection()
            }

            override fun setComposingText(text: CharSequence?, newCursorPosition: Int): Boolean {
                if (!current()) return false
                composingText = text?.toString().orEmpty()
                onComposingTextChanged(composingText)
                return true
            }

            override fun finishComposingText(): Boolean {
                if (!current()) return false
                if (composingText.isNotEmpty()) {
                    val flush = composingText
                    composingText = ""
                    onComposingTextChanged("")
                    onCommitText(flush)
                }
                return true
            }

            override fun commitText(text: CharSequence?, newCursorPosition: Int): Boolean {
                if (!current()) return false
                composingText = ""
                onComposingTextChanged("")
                val str = text?.toString().orEmpty()
                if (str.isNotEmpty()) {
                    onCommitText(str)
                }
                return true
            }

            private fun deleteBack(count: Int, codePoints: Boolean): Boolean {
                if (!current()) return false
                if (count <= 0) return true
                if (composingText.isEmpty()) {
                    onDeleteBack(count.coerceAtMost(256))
                } else {
                    val end = composingText.length
                    var keep = if (codePoints) {
                        composingText.offsetByCodePoints(end, -minOf(count, composingText.codePointCount(0, end)))
                    } else (end - count).coerceAtLeast(0)
                    if (keep in 1 until end && composingText[keep].isLowSurrogate()) keep--
                    composingText = composingText.take(keep)
                    onComposingTextChanged(composingText)
                }
                return true
            }

            override fun deleteSurroundingText(beforeLength: Int, afterLength: Int) =
                deleteBack(beforeLength, codePoints = false)

            override fun deleteSurroundingTextInCodePoints(beforeLength: Int, afterLength: Int) =
                deleteBack(beforeLength, codePoints = true)

            override fun sendKeyEvent(event: KeyEvent): Boolean {
                if (!current()) return false
                when (event.keyCode) {
                    KeyEvent.KEYCODE_DEL -> {
                        if (event.action == KeyEvent.ACTION_DOWN) deleteBack(1, codePoints = true)
                        return true
                    }
                    KeyEvent.KEYCODE_ENTER, KeyEvent.KEYCODE_NUMPAD_ENTER -> {
                        if (event.action == KeyEvent.ACTION_DOWN) performEditorAction(EditorInfo.IME_ACTION_DONE)
                        return true
                    }
                }
                if (event.unicodeChar >= 32 && event.unicodeChar <= Character.MAX_CODE_POINT) {
                    if (event.action == KeyEvent.ACTION_DOWN) {
                        commitText(String(Character.toChars(event.unicodeChar)), 1)
                    }
                    return true
                }
                return super.sendKeyEvent(event)
            }

            override fun performEditorAction(editorAction: Int): Boolean {
                if (!current()) return false
                if (composingText.isNotEmpty()) {
                    val flush = composingText
                    composingText = ""
                    onComposingTextChanged("")
                    onCommitText(flush)
                }
                onEnterAction()
                return true
            }
        }
    }

    // A focused view is not necessarily the editor served by the IME yet.
    // A request may cross a window transition, including a return from a dialog.
    private var opening = false
    private var checks = 0
    private val showIme = object : Runnable {
        override fun run() {
            val editor = this@ScrcpyDirectImeView
            if (!opening || !isAttachedToWindow || !hasWindowFocus()) return
            val imm = context.getSystemService(InputMethodManager::class.java)
            if (hasFocus() && imm?.isActive(editor) == true) {
                opening = false
                // A view served while unarmed may still have a TYPE_NULL connection.
                imm.restartInput(editor)
                imm.showSoftInput(editor, 0)
            } else if (checks++ < 4) {
                // Give the input connection time to bind. Never poll an open keyboard.
                requestFocus()
                postDelayed(this, checks * 32L)
            } else {
                opening = false
                if (hasFocus()) imm?.showSoftInput(editor, 0)
            }
        }
    }

    private fun tryOpen() {
        removeCallbacks(showIme)
        if (!opening || !isAttachedToWindow || !hasWindowFocus()) return
        requestFocus()
        post(showIme)
    }

    override fun onWindowFocusChanged(hasWindowFocus: Boolean) {
        super.onWindowFocusChanged(hasWindowFocus)
        // Candidate windows and a second display can borrow focus mid-composition.
        // Never dismiss an open keyboard or replay an old show request on that signal.
        if (!hasWindowFocus) {
            removeCallbacks(showIme)
            opening = false
        } else tryOpen()
    }

    override fun onWindowVisibilityChanged(visibility: Int) {
        super.onWindowVisibilityChanged(visibility)
        if (visibility != VISIBLE && armed) {
            hideSoftKeyboard()
            onDismissed()
        }
    }

    override fun onDetachedFromWindow() {
        if (armed) hideSoftKeyboard()
        super.onDetachedFromWindow()
    }

    fun showSoftKeyboard() {
        armed = true
        isFocusableInTouchMode = true
        isFocusable = true
        checks = 0
        opening = true
        tryOpen()
    }

    fun hideSoftKeyboard() {
        if (!armed) return
        armed = false
        generation++
        opening = false
        removeCallbacks(showIme)
        composingText = ""
        onComposingTextChanged("")
        val imm = context.getSystemService(Context.INPUT_METHOD_SERVICE) as? InputMethodManager
        imm?.hideSoftInputFromWindow(windowToken, 0)
        isFocusableInTouchMode = false
        isFocusable = false
        clearFocus()
    }
}

/**
 * Fixed-height companion strip anchored flush above the local soft keyboard while typing.
 * Displays live composing preview + quick Paste, Enter, Switch-to-Remote-IME, and Hide pills.
 */
@Composable
fun ScrcpyDirectImeStrip(
    composingPreview: String,
    localImeTakeover: Boolean,
    onPasteClipboard: () -> Unit,
    onSendEnter: () -> Unit,
    onSwitchToRemoteIme: () -> Unit,
    onHideKeyboard: () -> Unit,
    modifier: Modifier = Modifier,
) {
    Surface(
        color = Color(0xF2121B1F),
        border = BorderStroke(0.75.dp, Color(0x387DDBC9)),
        shape = RoundedCornerShape(topStart = 14.dp, topEnd = 14.dp),
        modifier = modifier.fillMaxWidth(),
    ) {
        BoxWithConstraints {
            val labels = maxWidth.value >= 520 * LocalDensity.current.fontScale
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(horizontal = 8.dp, vertical = 4.dp),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(6.dp),
            ) {
                Box(
                    modifier = Modifier
                        .size(7.dp)
                        .clip(CircleShape)
                        .background(Color(0xFF7DDBC9)),
                )
                Text(
                    text = composingPreview.ifBlank { stringResource(R.string.scrcpy_ime_direct_active) },
                    style = MaterialTheme.typography.labelMedium,
                    fontWeight = if (composingPreview.isNotBlank()) FontWeight.Medium else FontWeight.Normal,
                    color = if (composingPreview.isNotBlank()) Color(0xFFEAF3F5) else Color(0xFF9AB4BA),
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f),
                )
                ImeStripChip(
                    icon = Icons.Default.ContentPaste,
                    label = stringResource(R.string.scrcpy_ime_paste),
                    showLabel = labels,
                    onClick = onPasteClipboard,
                )
                ImeStripChip(
                    icon = Icons.AutoMirrored.Filled.KeyboardReturn,
                    label = stringResource(R.string.scrcpy_ime_enter),
                    showLabel = labels,
                    onClick = onSendEnter,
                )
                if (localImeTakeover) {
                    ImeStripChip(
                        icon = Icons.Default.PhoneAndroid,
                        label = stringResource(R.string.scrcpy_ime_switch_remote),
                        showLabel = labels,
                        onClick = onSwitchToRemoteIme,
                    )
                }
                ImeStripChip(
                    icon = Icons.Default.KeyboardHide,
                    label = stringResource(R.string.scrcpy_ime_hide),
                    showLabel = false,
                    onClick = onHideKeyboard,
                )
            }
        }
    }
}

@Composable
private fun ImeStripChip(
    icon: ImageVector,
    label: String,
    showLabel: Boolean,
    onClick: () -> Unit,
) {
    Surface(
        shape = RoundedCornerShape(10.dp),
        color = Color(0x227DDBC9),
        modifier = Modifier
            .clip(RoundedCornerShape(10.dp))
            .clickable(onClick = onClick)
            .sizeIn(minWidth = 44.dp, minHeight = 44.dp),
    ) {
        Row(
            modifier = Modifier.padding(horizontal = 8.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(4.dp, Alignment.CenterHorizontally),
        ) {
            Icon(
                imageVector = icon,
                contentDescription = label,
                tint = Color(0xFF7DDBC9),
                modifier = Modifier.size(19.dp),
            )
            if (showLabel) {
                Text(
                    text = label,
                    style = MaterialTheme.typography.labelSmall,
                    color = Color(0xFFD8E6EA),
                    maxLines = 1,
                    softWrap = false,
                )
            }
        }
    }
}

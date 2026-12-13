// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

/** Original bounded VT100-style cell grid. No OSC content reaches UI, clipboard, or device APIs. */
internal class SshTerminalGrid(columns: Int, rows: Int) {
    private var columns = columns.also { require(it in 1..160) }
    private var rows = rows.also { require(it in 1..80) }
    private enum class State { TEXT, ESC, CSI, CSI_DISCARD, CONTROL_STRING, STRING_ESCAPE, CHARSET }
    private var state = State.TEXT
    private val csi = StringBuilder()
    private var high: Char? = null
    private var fg = 7
    private var bg = 0
    private var bright = false
    private var inverse = false
    private var cursorVisible = true
    private var autoWrap = true
    private var alternate = false
    private var normal = Page(this.columns, this.rows)
    private var alt = Page(this.columns, this.rows)
    private val scrollback = ArrayDeque<List<Cell>>(1024)
    private val page get() = if (alternate) alt else normal

    companion object {
        const val MAX_SCROLLBACK = 1200
    }

    internal data class Cell(val text: String = " ", val fg: Int = 7, val bg: Int = 0, val wideTail: Boolean = false)
    internal data class Frame(
        val lines: List<List<Cell>>,
        val cursorColumn: Int,
        val cursorRow: Int,
        val cursorVisible: Boolean,
        val scrollback: List<List<Cell>> = emptyList(),
    ) {
        val totalLines: Int get() = scrollback.size + lines.size

        fun lineAt(globalRow: Int): List<Cell>? = when {
            globalRow < 0 -> null
            globalRow < scrollback.size -> scrollback[globalRow]
            globalRow - scrollback.size < lines.size -> lines[globalRow - scrollback.size]
            else -> null
        }

        fun extractText(startRow: Int, startCol: Int, endRow: Int, endCol: Int): String {
            if (totalLines == 0) return ""
            val maxRow = totalLines - 1
            val aRow = startRow.coerceIn(0, maxRow)
            val bRow = endRow.coerceIn(0, maxRow)
            val r1: Int; val c1: Int; val r2: Int; val c2: Int
            if (aRow < bRow || (aRow == bRow && startCol <= endCol)) {
                r1 = aRow; c1 = startCol; r2 = bRow; c2 = endCol
            } else {
                r1 = bRow; c1 = endCol; r2 = aRow; c2 = startCol
            }
            val out = StringBuilder()
            for (r in r1..r2) {
                val rowCells = lineAt(r) ?: continue
                if (rowCells.isEmpty()) { if (r > r1) out.append('\n'); continue }
                val from = if (r == r1) c1.coerceIn(0, rowCells.lastIndex) else 0
                val to = if (r == r2) c2.coerceIn(0, rowCells.lastIndex) else rowCells.lastIndex
                val startIdx = if (from > 0 && rowCells[from].wideTail) from - 1 else from
                val lineBuf = StringBuilder()
                for (c in startIdx..to) if (!rowCells[c].wideTail) lineBuf.append(rowCells[c].text)
                if (r > r1) out.append('\n')
                out.append(lineBuf.toString().trimEnd(' '))
            }
            return out.toString()
        }

        fun allText(): String {
            if (totalLines == 0) return ""
            return (0 until totalLines).mapNotNull { lineAt(it) }
                .map { row -> buildString { row.forEach { if (!it.wideTail) append(it.text) } }.trimEnd(' ') }
                .dropLastWhile { it.isEmpty() }.joinToString("\n")
        }
    }
    private class Page(columns: Int, rows: Int) {
        var cells = Array(rows) { Array(columns) { Cell() } }
        var x = 0
        var y = 0
        var savedX = 0
        var savedY = 0
        var scrollTop = 0
        var scrollBottom = rows - 1
        var wrapPending = false
    }

    @Synchronized
    fun frame() = Frame(page.cells.map { it.toList() }, page.x, page.y, cursorVisible, if (alternate) emptyList() else scrollback.toList())

    @Synchronized
    fun clearScreen(clearScrollback: Boolean = false) {
        for (y in 0 until rows) erase(y, 0, columns - 1)
        move(0, 0)
        if (clearScrollback && !alternate) scrollback.clear()
    }

    @Synchronized
    fun resize(newColumns: Int, newRows: Int) {
        require(newColumns in 1..160 && newRows in 1..80)
        if (columns == newColumns && rows == newRows) return
        fun resized(from: Page): Page {
            val to = Page(newColumns, newRows)
            for (y in 0 until minOf(rows, newRows)) {
                for (x in 0 until minOf(columns, newColumns)) to.cells[y][x] = from.cells[y][x]
                val last = to.cells[y].last()
                if (!last.wideTail && isWide(last.text.codePointAt(0))) to.cells[y][newColumns - 1] = Cell()
            }
            to.x = from.x.coerceIn(0, newColumns - 1)
            to.y = from.y.coerceIn(0, newRows - 1)
            to.savedX = from.savedX.coerceIn(0, newColumns - 1)
            to.savedY = from.savedY.coerceIn(0, newRows - 1)
            return to
        }
        normal = resized(normal)
        alt = resized(alt)
        columns = newColumns
        rows = newRows
    }

    @Synchronized
    fun accept(buffer: CharArray, count: Int) {
        require(count in 0..buffer.size)
        for (i in 0 until count) {
            val ch = buffer[i]
            val pending = high
            if (pending != null) {
                high = null
                if (Character.isLowSurrogate(ch)) {
                    feed(Character.toCodePoint(pending, ch))
                    continue
                }
                feed(0xfffd)
            }
            if (Character.isHighSurrogate(ch)) high = ch
            else feed(if (Character.isLowSurrogate(ch)) 0xfffd else ch.code)
        }
    }

    private fun feed(code: Int) {
        if (state == State.CONTROL_STRING || state == State.STRING_ESCAPE) {
            state = when {
                code == 7 || code == 0x9c || (state == State.STRING_ESCAPE && code == 92) -> State.TEXT
                code == 27 -> State.STRING_ESCAPE
                else -> State.CONTROL_STRING
            }
            return
        }
        if (code == 27) { state = State.ESC; csi.clear(); return }
        if (code == 24 || code == 26) { state = State.TEXT; csi.clear(); return }
        if (code == 0x9b) { state = State.CSI; csi.clear(); return }
        if (code == 0x90 || code == 0x98 || code in 0x9d..0x9f) { state = State.CONTROL_STRING; return }
        when (state) {
            State.TEXT -> when (code) {
                8 -> move(page.x - 1, page.y)
                9 -> move((page.x / 8 + 1) * 8, page.y)
                10, 11, 12 -> lineFeed(false)
                13 -> move(0, page.y)
                in 0..31, in 127..159 -> Unit
                else -> write(code)
            }
            State.ESC -> {
                state = State.TEXT
                when (code.toChar()) {
                    '[' -> { csi.clear(); state = State.CSI }
                    ']', 'P', 'X', '^', '_' -> state = State.CONTROL_STRING
                    '(', ')', '*', '+', '#' -> state = State.CHARSET
                    '7' -> saveCursor()
                    '8' -> restoreCursor()
                    'D' -> lineFeed(false)
                    'E' -> lineFeed(true)
                    'M' -> reverseIndex()
                    'c' -> reset()
                }
            }
            State.CHARSET -> state = State.TEXT
            State.CSI, State.CSI_DISCARD -> {
                if (code in 0x40..0x7e) {
                    if (state == State.CSI) applyCsi(code.toChar(), csi.toString())
                    state = State.TEXT
                    csi.clear()
                } else if (state == State.CSI) {
                    if (code !in 0x20..0x3f || csi.length >= 64) state = State.CSI_DISCARD
                    else csi.append(code.toChar())
                }
            }
            else -> Unit
        }
    }

    private fun applyCsi(command: Char, input: String) {
        val privateMode = input.startsWith("?")
        val payload = input.removePrefix("?")
        if (payload.any { it !in "0123456789;" }) return
        // Private mode identifiers (e.g. 1049) are not movement counts.
        val args = payload.split(';').take(16).map { value ->
            if (value.isEmpty()) 0 else value.toIntOrNull()?.takeIf { it in 0..9999 } ?: return
        }
        fun count(i: Int = 0) = (args.getOrNull(i) ?: 0).coerceIn(1, 1000)
        val p = page
        if (privateMode) {
            if (command != 'h' && command != 'l') return
            val on = command == 'h'
            for (arg in args) when (arg) {
                7 -> autoWrap = on
                25 -> cursorVisible = on
                47, 1047, 1049 -> {
                    if (on && !alternate) { alt = Page(columns, rows); alternate = true }
                    if (!on) alternate = false
                }
            }
            return
        }
        when (command) {
            'A' -> move(p.x, p.y - count())
            'B', 'e' -> move(p.x, p.y + count())
            'C', 'a' -> move(p.x + count(), p.y)
            'D' -> move(p.x - count(), p.y)
            'E' -> move(0, p.y + count())
            'F' -> move(0, p.y - count())
            'G', '`' -> move(count() - 1, p.y)
            'd' -> move(p.x, count() - 1)
            'H', 'f' -> move(count(1) - 1, count() - 1)
            'J' -> when (args[0]) {
                0 -> { erase(p.y, p.x, columns - 1); for (y in p.y + 1 until rows) erase(y, 0, columns - 1) }
                1 -> { for (y in 0 until p.y) erase(y, 0, columns - 1); erase(p.y, 0, p.x) }
                2, 3 -> for (y in 0 until rows) erase(y, 0, columns - 1)
                else -> Unit
            }
            'K' -> when (args[0]) {
                0 -> erase(p.y, p.x, columns - 1)
                1 -> erase(p.y, 0, p.x)
                2 -> erase(p.y, 0, columns - 1)
                else -> Unit
            }
            'X' -> erase(p.y, p.x, minOf(columns - 1, p.x + count() - 1))
            'r' -> {
                val top = (count() - 1).coerceIn(0, rows - 1)
                val bottom = ((args.getOrNull(1) ?: 0).takeIf { it > 0 } ?: rows).coerceIn(1, rows) - 1
                if (top <= bottom) { p.scrollTop = top; p.scrollBottom = bottom; move(0, 0) }
            }
            's' -> saveCursor()
            'u' -> restoreCursor()
            'm' -> attributes(args)
        }
    }

    private fun attributes(args: List<Int>) {
        var cursor = 0
        while (cursor < args.size) {
            when (val attr = args[cursor++]) {
                0 -> { fg = 7; bg = 0; bright = false; inverse = false }
                1 -> bright = true
                22 -> bright = false
                7 -> inverse = true
                27 -> inverse = false
                in 30..37 -> fg = attr - 30
                in 40..47 -> bg = attr - 40
                in 90..97 -> fg = attr - 90 + 8
                in 100..107 -> bg = attr - 100 + 8
                39 -> fg = 7
                49 -> bg = 0
                38, 48 -> { // Skip unsupported indexed and RGB tuples, don't reinterpret colors as commands.
                    cursor += when (args.getOrNull(cursor)) { 5 -> 2; 2 -> 4; else -> 1 }
                }
            }
        }
    }

    private fun blank() = styled(" ")
    private fun styled(text: String): Cell {
        val color = if (bright && fg < 8) fg + 8 else fg
        return if (inverse) Cell(text, bg, color) else Cell(text, color, bg)
    }

    private fun write(code: Int) {
        if (code in 0x202a..0x202e || code in 0x2066..0x2069 || code == 0x200e || code == 0x200f) return
        val p = page
        val combining = when (Character.getType(code)) {
            Character.NON_SPACING_MARK.toInt(), Character.COMBINING_SPACING_MARK.toInt(),
            Character.ENCLOSING_MARK.toInt() -> true
            else -> false
        }
        if (combining) {
            var col = if (p.wrapPending) p.x else p.x - 1
            if (col >= 0 && p.cells[p.y][col].wideTail) col--
            if (col >= 0) {
                val cell = p.cells[p.y][col]
                if (cell.text.length < 16) p.cells[p.y][col] = cell.copy(text = cell.text + String(Character.toChars(code)))
            }
            return
        }
        var width = if (isWide(code) && columns >= 2) 2 else 1
        if (p.wrapPending || p.x + width > columns) {
            if (autoWrap) lineFeed(true)
            else if (p.x + width > columns) width = 1
        }
        erase(p.y, p.x, minOf(columns - 1, p.x + width - 1))
        val cell = styled(String(Character.toChars(code)))
        p.cells[p.y][p.x] = cell
        if (width == 2) p.cells[p.y][p.x + 1] = cell.copy(text = " ", wideTail = true)
        if (p.x + width >= columns) {
            p.x = columns - 1
            p.wrapPending = autoWrap
        } else p.x += width
    }

    private fun erase(y: Int, start: Int, end: Int) {
        val line = page.cells[y]
        var a = start
        var b = end
        if (line[a].wideTail && a > 0) a--
        if (b < columns - 1 && line[b + 1].wideTail) b++
        for (x in a..b) line[x] = blank()
    }

    private fun move(x: Int, y: Int) {
        page.x = x.coerceIn(0, columns - 1)
        page.y = y.coerceIn(0, rows - 1)
        page.wrapPending = false
    }

    private fun lineFeed(carriageReturn: Boolean) {
        val p = page
        p.wrapPending = false
        if (carriageReturn) p.x = 0
        if (p.y == p.scrollBottom) {
            if (!alternate && p.scrollTop == 0 && p.scrollBottom == rows - 1) {
                if (scrollback.size >= MAX_SCROLLBACK) scrollback.removeFirst()
                scrollback.addLast(p.cells[0].toList())
            }
            for (y in p.scrollTop until p.scrollBottom) p.cells[y] = p.cells[y + 1]
            p.cells[p.scrollBottom] = Array(columns) { blank() }
        } else p.y = (p.y + 1).coerceAtMost(rows - 1)
    }

    private fun reverseIndex() {
        val p = page
        p.wrapPending = false
        if (p.y == p.scrollTop) {
            for (y in p.scrollBottom downTo p.scrollTop + 1) p.cells[y] = p.cells[y - 1]
            p.cells[p.scrollTop] = Array(columns) { blank() }
        } else p.y = (p.y - 1).coerceAtLeast(0)
    }

    private fun saveCursor() { page.savedX = page.x; page.savedY = page.y }
    private fun restoreCursor() = move(page.savedX, page.savedY)
    private fun reset() {
        normal = Page(columns, rows)
        alt = Page(columns, rows)
        scrollback.clear()
        alternate = false
        cursorVisible = true
        autoWrap = true
        attributes(listOf(0))
    }

    // Conservative CJK cell widths; not a full Unicode grapheme or East Asian Width database.
    private fun isWide(c: Int) = c in 0x1100..0x115f || c in 0x2e80..0xa4cf ||
        c in 0xac00..0xd7a3 || c in 0xf900..0xfaff || c in 0xfe10..0xfe19 ||
        c in 0xff01..0xff60 || c in 0xffe0..0xffe6 || c in 0x20000..0x3fffd
}

internal fun mapTerminalKeyInput(text: String, ctrl: Boolean, alt: Boolean): String? {
    if (text.isEmpty()) return null
    val prefix = if (alt) "\u001b" else ""
    if (!ctrl) return prefix + text
    val ch = text.first()
    val mapped = when {
        ch == ' ' || ch == '@' -> '\u0000'
        ch == '/' || ch == '_' -> '\u001f'
        ch.uppercaseChar() in 'A'..'Z' -> (ch.uppercaseChar().code and 31).toChar()
        ch in '['..'^' -> (ch.code and 31).toChar()
        else -> return null
    }
    val tail = if (text.length > 1) text.substring(1) else ""
    return prefix + mapped.toString() + tail
}

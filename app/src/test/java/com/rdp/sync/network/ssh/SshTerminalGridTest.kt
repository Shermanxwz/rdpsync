// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import org.junit.Assert.*
import org.junit.Test

class SshTerminalGridTest {
    private fun SshTerminalGrid.put(text: String) = accept(text.toCharArray(), text.length)
    private fun SshTerminalGrid.line(row: Int) = frame().lines[row].joinToString("") { it.text }

    @Test fun carriageReturnCursorAndEraseChangeExistingCells() {
        val grid = SshTerminalGrid(8, 3)
        grid.put("abcdef\r")
        grid.put("xy\u001b[")
        grid.put("K")
        assertEquals("xy      ", grid.line(0))
        grid.put("\u001b[2;3HZ")
        assertEquals("  Z     ", grid.line(1))
    }

    @Test fun clipboardAndOtherRemoteControlStringsAreDropped() {
        val grid = SshTerminalGrid(16, 2)
        grid.put("A\u001b]52;c;not-visible")
        grid.put("\u001b\\B\u001bPignored\u001b\\C\u009dignored\u0007D")
        assertEquals("ABCD            ", grid.line(0))
    }

    @Test fun alternateScreenDoesNotOverwriteNormalScreen() {
        val grid = SshTerminalGrid(12, 3)
        grid.put("normal\u001b[?1049halternate")
        assertTrue(grid.line(0).startsWith("alternate"))
        grid.put("\u001b[?1049lX")
        assertTrue(grid.line(0).startsWith("normalX"))
        grid.put("\u001b[?99999999999hY")
        assertTrue(grid.line(0).startsWith("normalXY"))
    }

    @Test fun cjkOccupiesTwoColumnsAndStylesStayOnCells() {
        val grid = SshTerminalGrid(8, 2)
        grid.put("\u001b[31;1m中\u001b[0mx")
        val row = grid.frame().lines[0]
        assertEquals("中", row[0].text)
        assertEquals(9, row[0].fg)
        assertTrue(row[1].wideTail)
        assertEquals("x", row[2].text)
        assertEquals(7, row[2].fg)
    }

    @Test fun oversizedControlSequenceCannotLeakIntoDisplayOrGrowTheGrid() {
        val grid = SshTerminalGrid(8, 3)
        grid.put("\u001b[" + "1;".repeat(512) + "mZ")
        assertEquals("Z       ", grid.line(0))
        grid.resize(10, 4)
        assertEquals(4, grid.frame().lines.size)
        assertTrue(grid.frame().lines.all { it.size == 10 })
    }

    @Test fun scrollbackRetainsUpToCapAndExtractsMultilineSelection() {
        val grid = SshTerminalGrid(24, 4)
        for (i in 1..1300) {
            grid.put("line-$i\r\n")
        }
        val frame = grid.frame()
        assertEquals(1200, frame.scrollback.size)
        assertEquals(1204, frame.totalLines)
        val firstScrollback = checkNotNull(frame.lineAt(0)).joinToString("") { it.text }.trim()
        assertEquals("line-98", firstScrollback)
        val extracted = frame.extractText(startRow = 0, startCol = 0, endRow = 1, endCol = 6)
        assertEquals("line-98\nline-99", extracted)
        assertTrue(frame.allText().contains("line-1300"))

        grid.clearScreen(clearScrollback = true)
        val cleared = grid.frame()
        assertTrue(cleared.scrollback.isEmpty())
        assertTrue(cleared.lines.all { row -> row.all { it.text == " " } })
    }

    @Test fun mapTerminalKeyInputHandlesStickyCtrlAndAlt() {
        assertEquals("\u0003", mapTerminalKeyInput("c", ctrl = true, alt = false))
        assertEquals("\u0003", mapTerminalKeyInput("C", ctrl = true, alt = false))
        assertEquals("\u0004", mapTerminalKeyInput("d", ctrl = true, alt = false))
        assertEquals("\u000c", mapTerminalKeyInput("l", ctrl = true, alt = false))
        assertEquals("\u001a", mapTerminalKeyInput("z", ctrl = true, alt = false))
        assertEquals("\u001bx", mapTerminalKeyInput("x", ctrl = false, alt = true))
        assertEquals("\u001b\u0001", mapTerminalKeyInput("a", ctrl = true, alt = true))
        assertEquals("hello", mapTerminalKeyInput("hello", ctrl = false, alt = false))
    }
}

// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ScrcpyEditorFocusTest {
    @Test fun staleOrIncompleteEditorMetadataNeverJustifiesPanning() {
        listOf(
            "", "mInputShown=true", "mShowRequested=true", "inputType=0x1",
            "mShowRequested=true\ninputType=0x0\ninputType=0x1",
            "mInputShown=true\ninputType=0x80000",
            "mInputShown=true\ninputType=0xF",
            "mInputShown=false\nmShowRequested=false\ninputType=0x20001",
        ).forEach { assertFalse(it, ScrcpyEditorFocus.hasEditor(it)) }
    }

    @Test fun allowOnlyCurrentEditorOfAKnownClass() {
        for (editor in listOf("20001", "12", "3", "24")) {
            assertTrue(ScrcpyEditorFocus.hasEditor("mShowRequested=true\ninputType=0x" + editor))
            assertTrue(ScrcpyEditorFocus.hasEditor("mInputShown=true\ninputType=0x" + editor))
        }
    }
}

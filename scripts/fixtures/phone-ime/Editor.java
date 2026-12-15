// SPDX-License-Identifier: MIT
package org.rdpsync.fixture;

import android.app.Activity;
import android.os.Bundle;
import android.util.Log;
import android.view.WindowInsets;
import android.widget.EditText;

/** A disposable, full-screen editor. Only the emulator's own IME state is reported. */
public final class Editor extends Activity {
    @Override
    public void onCreate(Bundle savedState) {
        super.onCreate(savedState);
        EditText field = new EditText(this);
        field.setSingleLine();
        setContentView(field);
        field.requestFocus();
        // Pre-edge-to-edge decor can consume all insets before they reach
        // the EditText. Observe the actual root, not the child's dispatch.
        Log.i("MirrorTest", "created");
        field.post(new Runnable() {
            Boolean previous;
            @Override public void run() {
                if (isDestroyed()) return;
                WindowInsets state = field.getRootWindowInsets();
                if (state != null) {
                    boolean shown = state.isVisible(WindowInsets.Type.ime());
                    if (previous == null || previous != shown) {
                        Log.i("MirrorTest", "visible=" + shown);
                        previous = shown;
                    }
                }
                field.postDelayed(this, 25);
            }
        });
        field.setOnClickListener(v -> {
            Log.i("MirrorTest", "tap");
            getSystemService(android.view.inputmethod.InputMethodManager.class).showSoftInput(v, 0);
        });
        field.addTextChangedListener(new android.text.TextWatcher() {
            @Override public void beforeTextChanged(CharSequence s, int start, int count, int after) { }
            @Override public void onTextChanged(CharSequence s, int start, int before, int count) { }
            @Override public void afterTextChanged(android.text.Editable s) {
                if (s.length() > 0) Log.i("MirrorTest", "edited");
            }
        });
        field.requestApplyInsets();
    }

    @Override public void onDestroy() {
        Log.i("MirrorTest", "destroyed");
        super.onDestroy();
    }
}

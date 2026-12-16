// SPDX-License-Identifier: MIT
package org.rdpsync.fixture;

import android.app.Activity;
import android.os.Bundle;
import android.util.Log;
import android.view.WindowInsets;
import android.view.WindowManager;
import android.view.MotionEvent;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.ScrollView;
import android.widget.TextView;

/** A disposable editor with a narrow scrolling article for the adaptive video test. */
public final class Editor extends Activity {
    @Override
    public void onCreate(Bundle savedState) {
        super.onCreate(savedState);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        EditText field = new EditText(this);
        field.setSingleLine();
        field.setInputType(android.text.InputType.TYPE_CLASS_TEXT | android.text.InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS);
        setContentView(field);
        // Keep the center clear for editor taps. Consume real Android touch events
        // on the left and require content displacement, not merely a received UP.
        ScrollView article = new ScrollView(this) {
            private int start, completed;
            @Override public boolean onTouchEvent(MotionEvent event) {
                if (event.getActionMasked() == MotionEvent.ACTION_DOWN) start = getScrollY();
                boolean consumed = super.onTouchEvent(event);
                if (event.getActionMasked() == MotionEvent.ACTION_UP) {
                    int distance = getScrollY() - start;
                    if (distance > getHeight() / 6) {
                        Log.i("MirrorTest", "scroll=" + (++completed) + " dy=" + distance);
                    } else {
                        Log.i("MirrorTest", "short-swipe dy=" + distance);
                    }
                }
                return consumed;
            }
        };
        TextView rows = new TextView(this);
        StringBuilder content = new StringBuilder();
        for (int i = 1; i <= 400; i++) content.append("Row ").append(i).append('\n');
        rows.setText(content);
        article.addView(rows);
        addContentView(article, new FrameLayout.LayoutParams(getResources().getDisplayMetrics().widthPixels / 3,
                FrameLayout.LayoutParams.MATCH_PARENT, android.view.Gravity.LEFT));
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
        field.setOnClickListener(v -> Log.i("MirrorTest", "tap"));
        field.addTextChangedListener(new android.text.TextWatcher() {
            @Override public void beforeTextChanged(CharSequence s, int start, int count, int after) { }
            @Override public void onTextChanged(CharSequence s, int start, int before, int count) { }
            @Override public void afterTextChanged(android.text.Editable s) {
                if ("ab".contentEquals(s)) Log.i("MirrorTest", "ascii");
                if ("a".contentEquals(s)) Log.i("MirrorTest", "single");
                if ("a中文🙂".contentEquals(s)) Log.i("MirrorTest", "paste");
            }
        });
        field.requestApplyInsets();
    }

    @Override public void onWindowFocusChanged(boolean focused) {
        super.onWindowFocusChanged(focused);
        Log.i("MirrorTest", "focused=" + focused);
    }

    @Override public void onDestroy() {
        Log.i("MirrorTest", "destroyed");
        super.onDestroy();
    }
}

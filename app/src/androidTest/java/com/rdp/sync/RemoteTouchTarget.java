// SPDX-License-Identifier: MIT
package com.rdp.sync;

import android.app.Activity;
import android.content.Context;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.os.Bundle;
import android.util.Log;
import android.view.KeyEvent;
import android.view.MotionEvent;
import android.view.View;

/** Framework-only touch target in a separate test-APK process on a disposable virtual display. */
public final class RemoteTouchTarget extends Activity {
    private Target target;
    private boolean enterDown;
    private int enters;

    @Override protected void onCreate(Bundle saved) {
        super.onCreate(saved);
        String marker = getIntent().getStringExtra("editor");
        if (marker != null) {
            android.widget.FrameLayout frame = new android.widget.FrameLayout(this);
            frame.setFocusableInTouchMode(true);
            android.widget.EditText editor = new android.widget.EditText(this);
            editor.setSingleLine();
            editor.setInputType(android.text.InputType.TYPE_CLASS_NUMBER);
            editor.addTextChangedListener(new android.text.TextWatcher() {
                boolean complete;
                public void beforeTextChanged(CharSequence s, int start, int count, int after) {}
                public void onTextChanged(CharSequence s, int start, int before, int count) {}
                public void afterTextChanged(android.text.Editable text) {
                    if (complete && "123".contentEquals(text)) Log.i("RemotePhoneProof", "editor-ok-" + marker);
                    complete = "1234".contentEquals(text);
                }
            });
            // ActivityManager can report "Displayed" before WindowManager has
            // installed this virtual display's input channel. Signal actual focus.
            editor.getViewTreeObserver().addOnWindowFocusChangeListener(focused -> {
                if (focused) editor.postOnAnimation(() -> {
                    if (editor.hasWindowFocus() && editor.isShown()) {
                        Log.i("RemotePhoneProof", "editor-ready-" + marker);
                    }
                });
            });
            editor.setOnTouchListener((v, event) -> {
                if (event.getActionMasked() == android.view.MotionEvent.ACTION_UP) {
                    v.post(() -> {
                        if (v.hasFocus() && v.hasWindowFocus()) Log.i("RemotePhoneProof", "editor-tap-" + marker);
                    });
                }
                return false;
            });
            frame.addView(editor, new android.widget.FrameLayout.LayoutParams(
                    -1, -1, android.view.Gravity.CENTER));
            setContentView(frame);
            frame.requestFocus();
            return;
        }
        target = new Target(this);
        setContentView(target);
    }

    @Override public boolean dispatchKeyEvent(KeyEvent event) {
        if (target == null || event.getKeyCode() != KeyEvent.KEYCODE_ENTER) return super.dispatchKeyEvent(event);
        if (event.getAction() == KeyEvent.ACTION_DOWN) {
            enterDown = true;
        } else if (event.getAction() == KeyEvent.ACTION_UP && enterDown) {
            enterDown = false;
            target.color = ++enters % 2 == 1 ? Color.MAGENTA : Color.CYAN;
            target.invalidate();
            Log.i("RemotePhoneProof", "target enter #" + enters);
        }
        return true;
    }

    private static final class Target extends View {
        private final Paint brush = new Paint();
        private int color = Color.RED;
        private float startY;
        private float currentY;
        private int moves;
        private int finished;
        private int drawn;

        Target(Context context) {
            super(context);
            brush.setColor(Color.WHITE);
        }

        @Override protected void onDraw(Canvas canvas) {
            // A previous portrait buffer can stay visible after the resize header,
            // while Android is still recreating the activity and its input channel.
            canvas.drawColor(finished == 0 && getWidth() > getHeight() ? Color.CYAN : color);
            if (drawn != finished) {
                drawn = finished;
                Log.i("RemotePhoneProof", "target draw #" + drawn + " color=" + Integer.toHexString(color));
            }
            canvas.drawCircle(getWidth() * .2f, currentY, 22, brush);
        }

        @Override public boolean onTouchEvent(MotionEvent event) {
            currentY = event.getY();
            switch (event.getActionMasked()) {
                case MotionEvent.ACTION_DOWN:
                    Log.i("RemotePhoneProof", "target down #" + (finished + 1));
                    startY = currentY;
                    moves = 0;
                    break;
                case MotionEvent.ACTION_MOVE:
                    moves++;
                    break;
                case MotionEvent.ACTION_UP:
                    if (moves >= 2 && Math.abs(startY - currentY) > getHeight() * .25f) {
                        color = currentY < startY ? Color.GREEN : Color.BLUE;
                    } else if (Math.abs(startY - currentY) < 10) {
                        color = Color.RED;
                    }
                    Log.i("RemotePhoneProof", "target up #" + (++finished) + " moves=" + moves
                            + " color=" + Integer.toHexString(color));
                    break;
                case MotionEvent.ACTION_CANCEL:
                    color = Color.BLACK;
                    break;
                default:
                    break;
            }
            invalidate();
            return true;
        }
    }
}

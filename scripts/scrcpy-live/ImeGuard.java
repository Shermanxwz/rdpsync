// SPDX-License-Identifier: Apache-2.0
package com.genymobile.scrcpy.wrappers;

import android.os.Build;
import android.os.IBinder;
import android.os.SystemClock;
import android.view.WindowInsets;

import com.genymobile.scrcpy.util.Ln;

import java.lang.reflect.Method;

/** Session-local IME visibility. Never issue a Back key, change IMEs or read editor contents. */
public final class ImeGuard {
    private volatile boolean local;
    private volatile long lastInput;
    private Thread worker;
    private boolean unsupported;

    // A virtual display belongs to this session and goes away when capture stops.
    // A phone's default display always uses LOCAL regardless of setDisplayImePolicy.
    public synchronized void setLocal(boolean enabled, int displayId, boolean ownDisplay) {
        local = enabled;
        if (!enabled && worker != null) {
            worker.interrupt();
            worker = null;
        }
        if (ownDisplay) {
            if (displayId > 0 && Build.VERSION.SDK_INT >= 31) {
                try {
                    ServiceManager.getWindowManager().setDisplayImePolicy(displayId, enabled
                            ? WindowManager.DISPLAY_IME_POLICY_HIDE : WindowManager.DISPLAY_IME_POLICY_LOCAL);
                } catch (RuntimeException | LinkageError | AssertionError ignored) {
                    Ln.w("Display keyboard policy unavailable");
                }
            }
            return;
        }
        if (enabled && displayId == 0 && Build.VERSION.SDK_INT >= 35 && !unsupported) {
            lastInput = SystemClock.uptimeMillis();
            notifyAll();
            if (worker == null) {
                worker = new Thread(this::observe, "mirror-ime");
                worker.setDaemon(true);
                worker.start();
            }
        }
    }

    public synchronized void displayReady(int displayId) {
        if (local) setLocal(true, displayId, true);
    }

    public void input() {
        if (!local) return;
        long now = SystemClock.uptimeMillis();
        boolean idle = now - lastInput > 400;
        lastInput = now;
        if (idle) {
            synchronized (this) {
                notifyAll();
            }
        }
    }

    // Some input methods disregard the physical-keyboard preference. Android 15+
    // grants its ADB shell a targeted hide request. Check for an actually visible
    // IME on display 0 first, and only immediately after controller interaction.
    // No transaction numbers, remote dumps, network polls or OS settings changes.
    private void observe() {
        try {
            Object wm = ServiceManager.getService("window", "android.view.IWindowManager");
            Object im = ServiceManager.getService("input_method", "com.android.internal.view.IInputMethodManager");
            Class<?> iwm = Class.forName("android.view.IWindowManager");
            Class<?> stateClass = Class.forName("android.view.InsetsState");
            Object state = stateClass.getConstructor().newInstance();
            Method insets = iwm.getMethod("getWindowInsets", int.class, IBinder.class, stateClass);
            Method imeDisplay = iwm.getMethod("getImeDisplayId");
            Method visible = stateClass.getMethod("isSourceOrDefaultVisible", int.class, int.class);
            int id = Class.forName("android.view.InsetsSource").getField("ID_IME").getInt(null);
            Method hide = Class.forName("com.android.internal.view.IInputMethodManager")
                    .getMethod("hideSoftInputFromServerForTest");
            // Gboard may take more than a second to create its first view.
            // The tracker exposes a boolean, without text, labels or app names.
            Object tracker = null;
            Method pending = null;
            try {
                tracker = Class.forName("com.android.internal.view.IInputMethodManager")
                        .getMethod("getImeTrackerService").invoke(im);
                pending = Class.forName("com.android.internal.inputmethod.IImeTracker")
                        .getMethod("hasPendingImeVisibilityRequests");
            } catch (ReflectiveOperationException optional) {
                // Some ROMs only have the window visibility query.
            }
            boolean wasPending = false;
            int count = 0;
            long previous = 0;
            while (!Thread.currentThread().isInterrupted()) {
                synchronized (this) {
                    while (local && worker == Thread.currentThread() && SystemClock.uptimeMillis() - lastInput > 3000) {
                        wait();
                    }
                    if (!local || worker != Thread.currentThread()) return;
                }
                long now = SystemClock.uptimeMillis();
                boolean requested = false;
                if (tracker != null && pending != null) {
                    try {
                        requested = (boolean) pending.invoke(tracker);
                    } catch (ReflectiveOperationException unavailable) {
                        pending = null;
                    }
                }
                // Only the leading edge may pre-empt a cold keyboard. Later
                // probes need a visible window, not our own hide request.
                boolean opening = requested && !wasPending && now - previous > 350;
                wasPending = requested;
                boolean shown = false;
                if (!opening) {
                    insets.invoke(wm, 0, null, state);
                    shown = (boolean) visible.invoke(state, id, WindowInsets.Type.ime());
                }
                if (!shown && !requested) count = 0;
                if ((opening || shown) && count < 3 && now - previous > 220 && (int) imeDisplay.invoke(wm) == 0) {
                    synchronized (this) {
                        if (!local || worker != Thread.currentThread()) return;
                        hide.invoke(im);
                    }
                    count++;
                    previous = now;
                    Ln.d(opening ? "Dismissed pending mirrored IME" : "Dismissed visible mirrored IME");
                }
                Thread.sleep(now - lastInput <= 450 ? 25 : 120);
            }
        } catch (InterruptedException stopped) {
            Thread.currentThread().interrupt();
        } catch (ReflectiveOperationException | RuntimeException | LinkageError | AssertionError ignored) {
            synchronized (this) {
                if (worker == Thread.currentThread()) unsupported = true;
            }
            Ln.w("Optional mirrored IME visibility control unavailable");
        }
    }
}

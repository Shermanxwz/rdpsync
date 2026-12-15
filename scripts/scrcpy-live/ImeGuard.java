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
        if ((!enabled || ownDisplay || displayId != 0) && worker != null) {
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
        if (enabled && displayId == 0 && Build.VERSION.SDK_INT >= 30 && !unsupported) {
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

    // Read the actual IME inset on display 0. A hardware keyboard and a successful
    // preference write do not prove the IME honored the user's preference.
    private static final class Mirror {
        private final Object wm = ServiceManager.getService("window", "android.view.IWindowManager");
        private final Object state;
        private final Method insets;
        private final Method visible;
        private final int id;
        private final android.view.WindowManager.LayoutParams attrs;
        private final Method imeDisplay;
        private final Object hideService;
        private final Method hide;
        private final boolean byDisplay;
        private Object tracker;
        private Method pending;

        Mirror() throws ReflectiveOperationException {
            Class<?> iwm = Class.forName("android.view.IWindowManager");
            Class<?> stateClass = Class.forName("android.view.InsetsState");
            state = stateClass.getConstructor().newInstance();
            imeDisplay = Build.VERSION.SDK_INT >= 33 ? iwm.getMethod("getImeDisplayId") : null;
            if (Build.VERSION.SDK_INT >= 34) {
                attrs = null;
                insets = iwm.getMethod("getWindowInsets", int.class, IBinder.class, stateClass);
                visible = stateClass.getMethod("isSourceOrDefaultVisible", int.class, int.class);
                id = Class.forName("android.view.InsetsSource").getField("ID_IME").getInt(null);
            } else {
                attrs = new android.view.WindowManager.LayoutParams();
                insets = iwm.getMethod("getWindowInsets", attrs.getClass(), int.class, stateClass);
                visible = stateClass.getMethod("getSourceOrDefaultVisibility", int.class);
                id = stateClass.getField("ITYPE_IME").getInt(null);
            }

            // Android 11–14 expose the same targeted keyboard dismissal used by
            // SystemUI bubbles. The system checks the shell's own permissions.
            // On 15+ prefer the IME service and retain its cold-show tracker.
            if (Build.VERSION.SDK_INT >= 35) {
                String service = "com.android.internal.view.IInputMethodManager";
                Class<?> im = Class.forName(service);
                Method direct = null;
                try {
                    direct = im.getMethod("hideSoftInputFromServerForTest");
                } catch (NoSuchMethodException ignored) {
                    // A vendor may only expose the display-specific SystemUI method.
                }
                if (direct != null) {
                    hide = direct;
                    hideService = ServiceManager.getService("input_method", service);
                    byDisplay = false;
                    try {
                        tracker = im.getMethod("getImeTrackerService").invoke(hideService);
                        pending = Class.forName("com.android.internal.inputmethod.IImeTracker")
                                .getMethod("hasPendingImeVisibilityRequests");
                    } catch (ReflectiveOperationException ignored) {
                        // Visibility checks still work on ROMs without the tracker.
                    }
                    return;
                }
            }
            String service = "com.android.internal.statusbar.IStatusBarService";
            hideService = ServiceManager.getService("statusbar", service);
            byDisplay = Build.VERSION.SDK_INT >= 35;
            hide = Class.forName(service).getMethod("hideCurrentInputMethodForBubbles",
                    byDisplay ? new Class<?>[]{int.class} : new Class<?>[0]);
        }

        boolean pending() {
            if (tracker != null && pending != null) {
                try {
                    return (boolean) pending.invoke(tracker);
                } catch (ReflectiveOperationException ignored) {
                    pending = null;
                }
            }
            return false;
        }

        boolean shown() throws ReflectiveOperationException {
            if (attrs != null) {
                insets.invoke(wm, attrs, 0, state);
                return (boolean) visible.invoke(state, id);
            }
            insets.invoke(wm, 0, null, state);
            return (boolean) visible.invoke(state, id, WindowInsets.Type.ime());
        }

        boolean onMirror() throws ReflectiveOperationException {
            return imeDisplay == null || (int) imeDisplay.invoke(wm) == 0;
        }

        void dismiss() throws ReflectiveOperationException {
            if (byDisplay) hide.invoke(hideService, 0);
            else hide.invoke(hideService);
        }
    }

    // Bounded, device-local observation after controller interaction. No network
    // polling, input-method changes or work on the control/video reader threads.
    private void observe() {
        try {
            Mirror mirror = new Mirror();
            boolean wasPending = false;
            int count = 0;
            long previous = 0;
            while (!Thread.currentThread().isInterrupted()) {
                synchronized (this) {
                    while (local && worker == Thread.currentThread() && SystemClock.uptimeMillis() - lastInput > 3000) {
                        wait();
                        count = 0;
                        wasPending = false;
                    }
                    if (!local || worker != Thread.currentThread()) return;
                }
                long now = SystemClock.uptimeMillis();
                boolean requested = mirror.pending();
                // Only the leading edge may pre-empt a cold keyboard. Later
                // probes need a visible window, not our own hide request.
                boolean opening = requested && !wasPending && now - previous > 350;
                wasPending = requested;
                boolean shown = !opening && mirror.shown();
                if (!shown && !requested) count = 0;
                if ((opening || shown) && count < 3 && now - previous > 220 && mirror.onMirror()) {
                    synchronized (this) {
                        if (!local || worker != Thread.currentThread()) return;
                        mirror.dismiss();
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
